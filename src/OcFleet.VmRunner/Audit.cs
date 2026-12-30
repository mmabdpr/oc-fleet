using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace OcFleet.VmRunner;

internal static partial class SecretRedactor
{
    [GeneratedRegex(@"(?i)\b(authorization|proxy-authorization)(\s*[=:]\s*)[^\r\n]*", RegexOptions.CultureInvariant)]
    private static partial Regex AuthorizationValue();

    [GeneratedRegex(@"(?i)\b(password|passwd|token|secret|api[_-]?key|credential)(\s*[=:]\s*)('[^']*'|""[^""]*""|[^\s'""]+)", RegexOptions.CultureInvariant)]
    private static partial Regex SecretAssignment();

    [GeneratedRegex(@"(?i)\bbearer\s+[^\s'""]+", RegexOptions.CultureInvariant)]
    private static partial Regex BearerToken();

    [GeneratedRegex(@"(://)[^/@\s]+@", RegexOptions.CultureInvariant)]
    private static partial Regex UrlUserInfo();

    public static string Redact(string value)
    {
        var redacted = AuthorizationValue().Replace(value, "$1$2[REDACTED]");
        redacted = SecretAssignment().Replace(redacted, "$1$2[REDACTED]");
        redacted = BearerToken().Replace(redacted, "Bearer [REDACTED]");
        return UrlUserInfo().Replace(redacted, "$1[REDACTED]@");
    }
}

internal static class RecoveryActions
{
    public const string Stop = "stop";
    public const string StopVerify = "stop-verify";
    public const string Delete = "delete";
    public const string AgentStop = "agent-stop";
    public const string AgentVerify = "agent-verify";
    public const string RunCleanup = "run-cleanup";
    public const string RunCleanupProbe = "run-cleanup-probe";
    public const string ActiveSkip = "run-active-skip";
}

internal sealed class RecoveryAuditLog(IAuditLog primary, IAuditLog recovery) : IAuditLog
{
    public void Append(AuditRecord record)
    {
        try
        {
            primary.Append(record);
        }
        catch (AuditFailedException) when (record.Action is RecoveryActions.Stop
            or RecoveryActions.StopVerify
            or RecoveryActions.Delete
            or RecoveryActions.AgentStop
            or RecoveryActions.RunCleanup
            or RecoveryActions.RunCleanupProbe)
        {
            recovery.Append(record);
        }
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

internal sealed class AuditingProcessPort(
    IProcessPort inner,
    IAuditLog audit,
    IClock clock,
    string runId,
    string vmName) : IProcessPort
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public ProcessResult Run(ProcessRequest request)
    {
        var action = ActionFor(request);
        var command = CommandFor(request);
        DateTimeOffset startedAt = AppendIntent(action, command);
        ProcessResult result;
        try
        {
            result = inner.Run(request);
        }
        catch (Exception failure)
        {
            AppendResult(
                action,
                command,
                new AuditResult(null, ElapsedSince(startedAt), null, failure.Message));
            throw;
        }

        string? failureText;
        if (result.TimedOut)
        {
            failureText = "command timed out";
        }
        else if (result.Succeeded)
        {
            failureText = null;
        }
        else
        {
            failureText = $"exit {result.ExitCode}";
        }
        AppendResult(
            action,
            command,
            new AuditResult(result.ExitCode, ElapsedSince(startedAt), FormatOutput(result, action), failureText),
            dispatchedOperation: true,
            processResult: result);
        return result;
    }

    public IProcessHandle Start(ProcessRequest request)
    {
        var action = ActionFor(request);
        var command = CommandFor(request);
        DateTimeOffset startedAt = AppendIntent(action, command);
        IProcessHandle handle;
        try
        {
            handle = inner.Start(request);
        }
        catch (Exception failure)
        {
            AppendResult(
                action,
                command,
                new AuditResult(null, ElapsedSince(startedAt), null, failure.Message));
            throw;
        }

        AppendResult(action, command, new AuditResult(null, ElapsedSince(startedAt), null, null), dispatchedOperation: true);
        return handle;
    }

    private static string ActionFor(ProcessRequest request) =>
        request.AuditAction
        ?? (request.Arguments.Count > 0 ? request.Arguments[0] : request.FileName);

    private static string CommandFor(ProcessRequest request) =>
        ShellQuote.Join(new[] { request.FileName }.Concat(request.Arguments));

    private static string? FormatOutput(ProcessResult result, string action)
    {
        if (IsArchiveAction(action))
        {
            var error = Render(result.StandardError);
            return error.Length == 0 ? null : error;
        }

        var stdout = Render(result.StandardOutput);
        var stderr = Render(result.StandardError);
        if (stdout.Length == 0 && stderr.Length == 0)
        {
            return null;
        }

        if (stdout.Length == 0)
        {
            return stderr;
        }

        if (stderr.Length == 0)
        {
            return stdout;
        }

        return stdout + Environment.NewLine + stderr;
    }

    private static bool IsArchiveAction(string action) =>
        action is "copy-in" or "copy-out";

    private static string Render(byte[] bytes)
    {
        if (bytes.Length == 0)
        {
            return string.Empty;
        }

        try
        {
            var text = StrictUtf8.GetString(bytes);
            return text.Contains('\0', StringComparison.Ordinal) ? $"[binary output: {bytes.Length} bytes]" : text;
        }
        catch (DecoderFallbackException)
        {
            return $"[binary output: {bytes.Length} bytes]";
        }
    }

    private DateTimeOffset AppendIntent(string action, string command)
    {
        DateTimeOffset now = clock.UtcNow;
        try
        {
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
        }
        catch (AuditFailedException error) when (action == "copy-in")
        {
            throw new AuditFailedException(error.Message, intentRejected: true);
        }

        return now;
    }

    private void AppendResult(
        string action,
        string command,
        AuditResult result,
        bool dispatchedOperation = false,
        ProcessResult? processResult = null)
    {
        try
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
                result.Failure is null ? null : SecretRedactor.Redact(result.Failure)));
        }
        catch (AuditFailedException error) when (dispatchedOperation)
        {
            throw new AuditFailedException(error.Message, dispatched: true, processResult);
        }
    }

    private long ElapsedSince(DateTimeOffset startedAt) =>
        Math.Max(0, (long)(clock.UtcNow - startedAt).TotalMilliseconds);

    private static string FormatTime(DateTimeOffset time) =>
        time.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
}
