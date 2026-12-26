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
        ProcessStartInfo startInfo = CreateStartInfo(fileName, arguments, workingDirectory, environment);

        try
        {
            using IProcessSession process = starter.Create(startInfo);
            if (!process.Start())
            {
                throw new FleetException($"cannot start {fileName}", "process_failed");
            }

            Task<string> stdout = ReadCappedAsync(process.Output, maxOutputChars);
            Task<string> stderr = ReadCappedAsync(process.Error, maxOutputChars);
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

                process.WaitForExit(5_000);
                return new ProcessResult(-1, stdout.GetAwaiter().GetResult(), stderr.GetAwaiter().GetResult(), true);
            }

            return new ProcessResult(process.ExitCode, stdout.GetAwaiter().GetResult(), stderr.GetAwaiter().GetResult());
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
            foreach (KeyValuePair<string, string?> pair in environment)
            {
                startInfo.Environment[pair.Key] = pair.Value;
            }
        }

        return startInfo;
    }

    private static async Task<string> ReadCappedAsync(StreamReader reader, int maxChars)
    {
        var buffer = ArrayPool<char>.Shared.Rent(16 * 1024);
        var builder = new StringBuilder(Math.Min(maxChars, 16 * 1024));
        var truncated = false;
        try
        {
            while (true)
            {
                var read = await reader.ReadAsync(buffer).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                var remaining = maxChars - builder.Length;
                if (remaining > 0)
                {
                    builder.Append(buffer, 0, Math.Min(read, remaining));
                }
                else
                {
                    truncated = true;
                }
            }
        }
        finally
        {
            ArrayPool<char>.Shared.Return(buffer);
        }

        if (truncated)
        {
            builder.Append("\n… output truncated");
        }

        return builder.ToString();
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
        ProcessResult process = ProcessRunner.Run("git", ["-C", root, .. arguments], root, timeoutMilliseconds);
        return new GitResult(process.ExitCode, process.StdOut.Trim(), process.StdErr.Trim());
    }

    public static string? Out(string root, IEnumerable<string> arguments, string? fallback = null)
    {
        GitResult result = Run(root, arguments);
        return result.ExitCode == 0 ? result.StdOut : fallback;
    }

    public static string? Out(string root, string fallback, params string[] arguments) =>
        Out(root, arguments, fallback);

    public static GitResult Ensure(string root, params string[] arguments)
    {
        GitResult result = Run(root, arguments);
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

        using IProcessSession process = starter.Create(startInfo);
        if (!process.Start())
        {
            throw new FleetException("cannot start git ls-files", "process_failed");
        }

        Task<string> stderr = process.Error.ReadToEndAsync();
        var count = 0;
        List<string>? sample = sampleLimit > 0 ? [with(Math.Min(sampleLimit, 256))] : null;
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

                Span<byte> remaining = buffer.AsSpan(0, read);
                ConsumeListing(remaining, path, ref pathLength, ref count, sample, sampleLimit);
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

    private static void ConsumeListing(
        ReadOnlySpan<byte> remaining,
        byte[] path,
        ref int pathLength,
        ref int count,
        List<string>? sample,
        int sampleLimit)
    {
        while (!remaining.IsEmpty)
        {
            var delimiter = remaining.IndexOf((byte)0);
            if (delimiter < 0)
            {
                AppendPath(path, ref pathLength, remaining);
                return;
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
    public IProcessSession Create(ProcessStartInfo startInfo) => new SystemProcessSession(startInfo);
}

internal sealed class SystemProcessSession(ProcessStartInfo startInfo) : IProcessSession
{
    private readonly Process _process = new() { StartInfo = startInfo };

    public bool Start() => _process.Start();

    public StreamReader Output => _process.StandardOutput;

    public StreamReader Error => _process.StandardError;

    public bool WaitForExit(int milliseconds) => _process.WaitForExit(milliseconds);

    public int ExitCode => _process.ExitCode;

    public void Kill() => _process.Kill(entireProcessTree: true);

    public void Dispose() => _process.Dispose();
}
