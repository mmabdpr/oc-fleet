using System.Buffers;
using System.Diagnostics;
using System.Text;

namespace OcFleet.Core;

public readonly record struct ProcessResult(int ExitCode, string StdOut, string StdErr, bool TimedOut = false)
{
    public string Combined => string.IsNullOrWhiteSpace(StdErr) ? StdOut : StdOut + "\n" + StdErr;
}

/// <summary>
/// Narrow port over the operating system process boundary so board, quota, and
/// sync workflows can be exercised with a collaborating fake instead of
/// spawning a real executable.
/// </summary>
public interface IProcessRunner
{
    ProcessResult Run(
        string fileName,
        IEnumerable<string> arguments,
        string workingDirectory,
        int timeoutMilliseconds = 120_000,
        IReadOnlyDictionary<string, string?>? environment = null,
        int maxOutputChars = 2_000_000);

    ProcessResult RunShell(
        string command,
        string workingDirectory,
        int timeoutMilliseconds = 120_000,
        IReadOnlyDictionary<string, string?>? environment = null);

    string? Which(string command);
}

/// <summary>
/// Real process adapter. The composition roots construct this once and hand it
/// to every Core consumer that needs to run an external command.
/// </summary>
public sealed class SystemProcessRunner : IProcessRunner
{
    public ProcessResult Run(
        string fileName,
        IEnumerable<string> arguments,
        string workingDirectory,
        int timeoutMilliseconds = 120_000,
        IReadOnlyDictionary<string, string?>? environment = null,
        int maxOutputChars = 2_000_000) =>
        ProcessRunner.Run(
            fileName,
            arguments,
            workingDirectory,
            timeoutMilliseconds,
            environment,
            maxOutputChars);

    public ProcessResult RunShell(
        string command,
        string workingDirectory,
        int timeoutMilliseconds = 120_000,
        IReadOnlyDictionary<string, string?>? environment = null) =>
        ProcessRunner.RunShell(command, workingDirectory, timeoutMilliseconds, environment);

    public string? Which(string command) => ProcessRunner.Which(command);
}

public static class ProcessRunner
{
    internal const int CleanupWaitMilliseconds = 250;
    internal const int DrainWaitMilliseconds = 750;

    public static ProcessResult Run(
        string fileName,
        IEnumerable<string> arguments,
        string workingDirectory,
        int timeoutMilliseconds = 120_000,
        IReadOnlyDictionary<string, string?>? environment = null,
        int maxOutputChars = 2_000_000) =>
        Run(
            fileName,
            arguments,
            workingDirectory,
            timeoutMilliseconds,
            environment,
            maxOutputChars,
            new SystemProcessStarter());

    internal static ProcessResult Run(
        string fileName,
        IEnumerable<string> arguments,
        string workingDirectory,
        int timeoutMilliseconds,
        IReadOnlyDictionary<string, string?>? environment,
        int maxOutputChars,
        IProcessStarter starter)
    {
        var startInfo = CreateStartInfo(fileName, arguments, workingDirectory, environment);

        try
        {
            using var process = starter.Create(startInfo);
            if (!process.Start())
            {
                throw new FleetException($"cannot start {fileName}", "process_failed");
            }

            var stdout = new CappedOutputCapture(process.Output, maxOutputChars);
            var stderr = new CappedOutputCapture(process.Error, maxOutputChars);
            var exited = process.WaitForExit(timeoutMilliseconds);
            if (!exited)
            {
                try
                {
                    process.Kill();
                }
                catch (InvalidOperationException)
                {
                    // The process exited between the timeout check and the kill.
                }

                process.WaitForExit(CleanupWaitMilliseconds);
                var (timedOutStdOut, timedOutStdErr) = Drain(stdout, stderr);
                return new ProcessResult(-1, timedOutStdOut, timedOutStdErr, true);
            }

            var (stdOut, stdErr) = Drain(stdout, stderr);
            return new ProcessResult(process.ExitCode, stdOut, stdErr);
        }
        catch (Exception exception) when (exception is not FleetException)
        {
            throw new FleetException($"cannot run {fileName}: {exception.Message}", "process_failed");
        }
    }

    private static ProcessStartInfo CreateStartInfo(
        string fileName,
        IEnumerable<string> arguments,
        string workingDirectory,
        IReadOnlyDictionary<string, string?>? environment)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = workingDirectory,
            CreateNoWindow = true,
        };

        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        if (environment is not null)
        {
            foreach (var pair in environment)
            {
                startInfo.Environment[pair.Key] = pair.Value;
            }
        }

        return startInfo;
    }

    private static (string StdOut, string StdErr) Drain(
        CappedOutputCapture stdout,
        CappedOutputCapture stderr)
    {
        var started = Stopwatch.GetTimestamp();
        stdout.Join(DrainWaitMilliseconds);
        var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        var remaining = (int)Math.Max(0, DrainWaitMilliseconds - elapsed);
        stderr.Join(remaining);
        return (stdout.Snapshot(), stderr.Snapshot());
    }

    private sealed class CappedOutputCapture
    {
        private const string TruncatedSuffix = "\n… output truncated";
        private readonly StreamReader _reader;
        private readonly int _maxChars;
        private readonly StringBuilder _builder;
        private readonly object _gate = new();
        private readonly Thread _thread;
        private bool _truncated;

        public CappedOutputCapture(StreamReader reader, int maxChars)
        {
            _reader = reader;
            _maxChars = maxChars;
            _builder = new StringBuilder(Math.Min(maxChars, 16 * 1024));
            _thread = new Thread(Capture)
            {
                IsBackground = true,
            };
            _thread.Start();
        }

        public bool Join(int milliseconds) => _thread.Join(milliseconds);

        public string Snapshot()
        {
            lock (_gate)
            {
                var text = _builder.ToString();
                return _truncated ? text + TruncatedSuffix : text;
            }
        }

        private void Capture()
        {
            var buffer = ArrayPool<char>.Shared.Rent(16 * 1024);
            try
            {
                while (true)
                {
                    var read = _reader.Read(buffer, 0, buffer.Length);
                    if (read == 0)
                    {
                        break;
                    }

                    lock (_gate)
                    {
                        var remaining = Math.Max(0, _maxChars - _builder.Length);
                        var appended = Math.Min(read, remaining);
                        if (appended > 0)
                        {
                            _builder.Append(buffer, 0, appended);
                        }

                        if (read > appended)
                        {
                            _truncated = true;
                        }
                    }
                }
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // A pipe may close or fail during process cleanup; keep captured output.
                _ = exception;
            }
            finally
            {
                ArrayPool<char>.Shared.Return(buffer);
            }
        }
    }

    public static ProcessResult RunShell(
        string command,
        string workingDirectory,
        int timeoutMilliseconds = 120_000,
        IReadOnlyDictionary<string, string?>? environment = null) =>
        RunShell(
            command,
            workingDirectory,
            timeoutMilliseconds,
            environment,
            OperatingSystem.IsWindows(),
            new SystemProcessStarter());

    internal static ProcessResult RunShell(
        string command,
        string workingDirectory,
        int timeoutMilliseconds,
        IReadOnlyDictionary<string, string?>? environment,
        bool windows,
        IProcessStarter starter)
    {
        string fileName;
        string[] arguments;
        if (windows)
        {
            fileName = "cmd.exe";
            arguments = ["/c", command];
        }
        else
        {
            fileName = "/bin/sh";
            arguments = ["-c", command];
        }

        return Run(fileName, arguments, workingDirectory, timeoutMilliseconds, environment, 2_000_000, starter);
    }

    public static string? Which(string command) =>
        Which(command, Environment.GetEnvironmentVariable("PATH"), File.Exists);

    internal static string? Which(string command, string? path, Func<string, bool> fileExists)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return null;
        }

        if (Path.IsPathRooted(command))
        {
            return fileExists(command) ? command : null;
        }

        foreach (var directory in (path ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(directory, command);
            if (fileExists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }
}

public static class GitRunner
{
    public static GitResult Run(string root, params string[] arguments) =>
        Run(root, (IEnumerable<string>)arguments);

    public static GitResult Run(string root, IEnumerable<string> arguments, int timeoutMilliseconds = 120_000)
    {
        var process = ProcessRunner.Run("git", ["-C", root, .. arguments], root, timeoutMilliseconds);
        return new GitResult(process.ExitCode, process.StdOut.Trim(), process.StdErr.Trim());
    }

    public static string? Out(string root, IEnumerable<string> arguments, string? fallback = null)
    {
        var result = Run(root, arguments);
        return result.ExitCode == 0 ? result.StdOut : fallback;
    }

    public static string? Out(string root, string fallback, params string[] arguments) =>
        Out(root, arguments, fallback);

    public static GitResult Ensure(string root, params string[] arguments)
    {
        var result = Run(root, arguments);
        if (result.ExitCode != 0)
        {
            throw new FleetException(
                $"git {string.Join(' ', arguments)} failed: {result.Detail}",
                "git_failed");
        }

        return result;
    }

    public static void EnsureSuccess(GitResult result, string operation)
    {
        if (result.ExitCode != 0)
        {
            throw new FleetException($"git {operation} failed: {result.Detail}", "git_failed");
        }
    }

    public static bool IsInsideWorkTree(string root) =>
        Run(root, "rev-parse", "--is-inside-work-tree").ExitCode == 0;

    public static string? CurrentBranch(string root) =>
        Out(root, ["symbolic-ref", "--short", "HEAD"]);

    public static bool BranchExists(string root, string branch) =>
        Run(root, "rev-parse", "--verify", "--quiet", $"refs/heads/{branch}^{{commit}}").ExitCode == 0;

    public static bool RefExists(string root, string reference) =>
        Run(root, "rev-parse", "--verify", "--quiet", $"{reference}^{{commit}}").ExitCode == 0;

    public static PathListing ListPaths(string root, int sampleLimit = 0, int timeoutMilliseconds = 60_000) =>
        ListPaths(root, sampleLimit, timeoutMilliseconds, new SystemProcessStarter());

    internal static PathListing ListPaths(string root, int sampleLimit, int timeoutMilliseconds, IProcessStarter starter)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "git",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = root,
            CreateNoWindow = true,
        };
        startInfo.ArgumentList.Add("-C");
        startInfo.ArgumentList.Add(root);
        startInfo.ArgumentList.Add("ls-files");
        startInfo.ArgumentList.Add("-z");

        using var process = starter.Create(startInfo);
        if (!process.Start())
        {
            throw new FleetException("cannot start git ls-files", "process_failed");
        }

        var stderr = process.Error.ReadToEndAsync();
        var count = 0;
        var sample = sampleLimit > 0 ? new List<string>(Math.Min(sampleLimit, 256)) : null;
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        var path = ArrayPool<byte>.Shared.Rent(16 * 1024);
        var pathLength = 0;
        try
        {
            while (true)
            {
                var read = process.Output.BaseStream.Read(buffer);
                if (read == 0)
                {
                    break;
                }

                var remaining = buffer.AsSpan(0, read);
                while (!remaining.IsEmpty)
                {
                    var delimiter = remaining.IndexOf((byte)0);
                    if (delimiter < 0)
                    {
                        AppendPath(path, ref pathLength, remaining);
                        break;
                    }

                    AppendPath(path, ref pathLength, remaining[..delimiter]);
                    count++;
                    if (sample is not null && sample.Count < sampleLimit)
                    {
                        sample.Add(Encoding.UTF8.GetString(path, 0, pathLength));
                    }

                    pathLength = 0;
                    remaining = remaining[(delimiter + 1)..];
                }
            }

            if (pathLength > 0)
            {
                count++;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            ArrayPool<byte>.Shared.Return(path);
        }

        if (!process.WaitForExit(timeoutMilliseconds))
        {
            try
            {
                process.Kill();
            }
            catch (InvalidOperationException)
            {
                // The process exited between the timeout check and the kill.
            }

            throw new FleetException("git ls-files timed out", "process_failed");
        }

        if (process.ExitCode != 0)
        {
            throw new FleetException($"git ls-files failed: {stderr.GetAwaiter().GetResult()}", "git_failed");
        }

        return new PathListing(count, sample is null ? [] : [.. sample]);
    }

    private static void AppendPath(byte[] destination, ref int length, ReadOnlySpan<byte> value)
    {
        var available = destination.Length - length;
        if (available <= 0)
        {
            return;
        }

        var copy = Math.Min(available, value.Length);
        value[..copy].CopyTo(destination.AsSpan(length));
        length += copy;
    }
}

public readonly record struct GitResult(int ExitCode, string StdOut, string StdErr)
{
    public bool Ok => ExitCode == 0;
    public string Detail => string.IsNullOrWhiteSpace(StdErr) ? StdOut : StdErr;
}

/// <summary>
/// Narrow port over the git CLI so board operations can be exercised with a
/// collaborating fake at the git/worktree boundary instead of spawning git.
/// </summary>
public interface IGit
{
    GitResult Run(string root, params string[] arguments);

    string? Out(string root, IReadOnlyList<string> arguments, string? fallback = null);

    bool BranchExists(string root, string branch);

    bool RefExists(string root, string reference);

    string? CurrentBranch(string root);

    bool IsInsideWorkTree(string root);

    PathListing ListPaths(string root, int sampleLimit = 0, int timeoutMilliseconds = 60_000);
}

public readonly record struct PathListing(int Count, string[] Sample);

internal interface IProcessSession : IDisposable
{
    bool Start();

    StreamReader Output { get; }

    StreamReader Error { get; }

    bool WaitForExit(int milliseconds);

    int ExitCode { get; }

    void Kill();
}

internal interface IProcessStarter
{
    IProcessSession Create(ProcessStartInfo startInfo);
}

internal sealed class SystemProcessStarter : IProcessStarter
{
    public IProcessSession Create(ProcessStartInfo startInfo) =>
        new SystemProcessSession(new Process { StartInfo = startInfo });
}

internal sealed class SystemProcessSession(Process process) : IProcessSession
{
    public bool Start() => process.Start();

    public StreamReader Output => process.StandardOutput;

    public StreamReader Error => process.StandardError;

    public bool WaitForExit(int milliseconds) => process.WaitForExit(milliseconds);

    public int ExitCode => process.ExitCode;

    public void Kill() => process.Kill(entireProcessTree: true);

    public void Dispose() => process.Dispose();
}
