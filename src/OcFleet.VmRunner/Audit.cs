using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace OcFleet.VmRunner;

internal sealed class SecretRedactor
{
    private static readonly Regex SecretAssignment = new(
        @"(?i)\b(password|passwd|token|secret|api[_-]?key|authorization|credential)(\s*[=:]\s*)('[^']*'|""[^""]*""|[^\s'""]+)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex BearerToken = new(
        @"(?i)\bbearer\s+[^\s'""]+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex UrlUserInfo = new(
        @"(://)[^/@\s]+@",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static string Redact(string value)
    {
        var redacted = SecretAssignment.Replace(value, "$1$2[REDACTED]");
        redacted = BearerToken.Replace(redacted, "Bearer [REDACTED]");
        return UrlUserInfo.Replace(redacted, "$1[REDACTED]@");
    }
}

internal sealed class JsonlAuditLog : IAuditLog
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string _path;

    public JsonlAuditLog(string path)
    {
        _path = Path.GetFullPath(path);
    }

    public void Append(AuditRecord record)
    {
        try
        {
            var directory = Path.GetDirectoryName(_path)!;
            Directory.CreateDirectory(directory);
            var line = JsonSerializer.Serialize(record, SerializerOptions) + "\n";
            using var stream = new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.Read);
            using var writer = new StreamWriter(stream, new UTF8Encoding(false));
            writer.Write(line);
            writer.Flush();
            stream.Flush(flushToDisk: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new AuditFailedException($"cannot append the local VM audit record: {error.Message}");
        }
    }
}

internal sealed class AuditingVmDriver(
    IVmDriver inner,
    IAuditLog audit,
    IClock clock,
    string runId,
    string vmName) : IVmDriver
{
    public void Check() =>
        RunVoid("check", $"prlctl --version", inner.Check);

    public void VerifyIsolation() =>
        RunVoid("isolation", $"prlctl list --info --json {vmName}", inner.VerifyIsolation);

    public void Start() =>
        RunVoid("start", $"prlctl start {vmName}", inner.Start);

    public void Stop() =>
        RunVoid("stop", $"prlctl stop {vmName}", inner.Stop);

    public ProcessResult Execute(ExecCommand command) =>
        Run(
            "exec",
            $"prlctl exec {vmName} {string.Join(' ', command.Arguments)}",
            () => inner.Execute(command),
            (result, startedAt) => new AuditResult(
                result.ExitCode,
                ElapsedSince(startedAt),
                CombineOutput(result),
                result.Succeeded ? null : (result.TimedOut ? "command timed out" : $"exit {result.ExitCode}")));

    public void CopyIn(string hostDirectory, string guestDirectory, IReadOnlyList<string> excludes) =>
        RunVoid("copy-in", $"prlctl copy-in {hostDirectory} -> {guestDirectory}", () => inner.CopyIn(hostDirectory, guestDirectory, excludes));

    public void CopyOut(string guestPath, string hostDirectory) =>
        RunVoid("copy-out", $"prlctl copy-out {guestPath} -> {hostDirectory}", () => inner.CopyOut(guestPath, hostDirectory));

    public bool PathExists(string guestPath) =>
        Run(
            "path-exists",
            $"prlctl path-exists {guestPath}",
            () => inner.PathExists(guestPath),
            (exists, startedAt) => new AuditResult(exists ? 0 : 1, ElapsedSince(startedAt), null, null));

    private void RunVoid(string action, string command, Action operation) =>
        Run(
            action,
            command,
            () =>
            {
                operation();
                return true;
            },
            (_, startedAt) => new AuditResult(0, ElapsedSince(startedAt), null, null));

    private T Run<T>(
        string action,
        string command,
        Func<T> operation,
        Func<T, DateTimeOffset, AuditResult> resultSelector)
    {
        var startedAt = AppendIntent(action, command);
        Exception? failure = null;
        T value = default!;
        try
        {
            value = operation();
        }
        catch (Exception error)
        {
            failure = error;
        }

        var result = failure is null
            ? resultSelector(value, startedAt)
            : new AuditResult(1, ElapsedSince(startedAt), null, SecretRedactor.Redact(failure.Message));
        AppendResult(action, command, startedAt, result);
        if (failure is not null)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }

        return value;
    }

    private DateTimeOffset AppendIntent(string action, string command)
    {
        var now = clock.UtcNow;
        audit.Append(new AuditRecord(
            FormatTime(now),
            runId,
            vmName,
            "intent",
            action,
            SecretRedactor.Redact(command),
            null,
            null,
            null,
            null));
        return now;
    }

    private void AppendResult(string action, string command, DateTimeOffset startedAt, AuditResult result)
    {
        audit.Append(new AuditRecord(
            FormatTime(clock.UtcNow),
            runId,
            vmName,
            "result",
            action,
            SecretRedactor.Redact(command),
            result.ExitCode,
            result.DurationMs,
            result.Output is null ? null : SecretRedactor.Redact(result.Output),
            result.Failure));
    }

    private long ElapsedSince(DateTimeOffset startedAt) =>
        Math.Max(0, (long)(clock.UtcNow - startedAt).TotalMilliseconds);

    private static string CombineOutput(ProcessResult result)
    {
        var stdout = result.StdOut;
        var stderr = result.StdErr;
        return stderr.Length == 0 ? stdout : stdout + (stdout.Length == 0 ? string.Empty : Environment.NewLine) + stderr;
    }

    private static string FormatTime(DateTimeOffset time) =>
        time.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
}
