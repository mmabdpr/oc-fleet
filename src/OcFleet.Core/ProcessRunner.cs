using System.Buffers;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;

namespace OcFleet.Core;

public readonly record struct ProcessResult(
    int ExitCode,
    string StdOut,
    string StdErr,
    bool TimedOut = false,
    bool OutputIncomplete = false,
    bool OutputCaptureStopped = true)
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
    internal const int ReaderCancelWaitMilliseconds = 250;
    private const int CompleteDrainWaitMilliseconds =
        DrainWaitMilliseconds - ReaderCancelWaitMilliseconds;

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
        IProcessSession? process = null;
        Task? pendingTermination = null;
        try
        {
            process = starter.Create(startInfo);
            if (!process.Start())
            {
                throw new FleetException($"cannot start {fileName}", "process_failed");
            }

            var stdout = new CappedOutputCapture(process.Output, maxOutputChars);
            var stderr = new CappedOutputCapture(process.Error, maxOutputChars);
            using var stdoutDisposal = stdout;
            using var stderrDisposal = stderr;
            var exited = process.WaitForExit(timeoutMilliseconds);
            if (!exited)
            {
                pendingTermination = TerminateTimedOutProcess(process);
                var timedOutDrain = Drain(stdout, stderr);
                return new ProcessResult(
                    -1,
                    timedOutDrain.StdOut,
                    timedOutDrain.StdErr,
                    TimedOut: true,
                    OutputIncomplete: timedOutDrain.Incomplete,
                    OutputCaptureStopped: timedOutDrain.CaptureStopped);
            }

            var completedDrain = Drain(stdout, stderr);
            return completedDrain.Incomplete
                ? new ProcessResult(
                    -1,
                    completedDrain.StdOut,
                    completedDrain.StdErr,
                    OutputIncomplete: true,
                    OutputCaptureStopped: completedDrain.CaptureStopped)
                : new ProcessResult(process.ExitCode, completedDrain.StdOut, completedDrain.StdErr);
        }
        catch (Exception exception) when (exception is not FleetException)
        {
            throw new FleetException($"cannot run {fileName}: {exception.Message}", "process_failed");
        }
        finally
        {
            if (process is not null)
            {
                ReleaseProcess(process, pendingTermination);
            }
        }
    }

    private static Task TerminateTimedOutProcess(IProcessSession process)
    {
        var started = Stopwatch.GetTimestamp();
        // Termination must start even while the caller's thread pool is
        // saturated with synchronous process waits.
        var termination = Task.Factory.StartNew(
            process.Kill,
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
        try
        {
            if (!termination.Wait(CleanupWaitMilliseconds))
            {
                return termination;
            }
        }
        catch (AggregateException exception) when (exception.InnerException is not OutOfMemoryException)
        {
            // Termination failure must not replace the timeout or discard
            // partial output that was already captured.
            _ = exception;
        }

        var elapsed = (int)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        var remaining = Math.Max(0, CleanupWaitMilliseconds - elapsed);
        process.WaitForExit(remaining);
        return Task.CompletedTask;
    }

    private static void ReleaseProcess(IProcessSession process, Task? pendingTermination)
    {
        if (pendingTermination is null)
        {
            process.Dispose();
            return;
        }

        _ = pendingTermination.ContinueWith(
            static (task, state) =>
            {
                _ = task.Exception;
                ((IProcessSession)state!).Dispose();
            },
            process,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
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

    private static (string StdOut, string StdErr, bool Incomplete, bool CaptureStopped) Drain(
        CappedOutputCapture stdout,
        CappedOutputCapture stderr)
    {
        var started = Stopwatch.GetTimestamp();
        var stdoutJoined = stdout.Join(CompleteDrainWaitMilliseconds);
        var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        var remaining = (int)Math.Max(0, CompleteDrainWaitMilliseconds - elapsed);
        var stderrJoined = stderr.Join(remaining);
        var completedDrain = stdoutJoined && stderrJoined && stdout.Completed && stderr.Completed;
        if (completedDrain)
        {
            return (stdout.Snapshot(), stderr.Snapshot(), false, true);
        }

        stdout.Cancel();
        stderr.Cancel();
        var cancelWait = (int)Math.Max(
            0,
            DrainWaitMilliseconds - Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        var cancelStarted = Stopwatch.GetTimestamp();
        var stdoutTerminated = stdout.Join(cancelWait);
        var cancelElapsed = Stopwatch.GetElapsedTime(cancelStarted).TotalMilliseconds;
        var stderrTerminated = stderr.Join((int)Math.Max(0, cancelWait - cancelElapsed));
        var captureStopped = stdoutTerminated && stderrTerminated;
        return (stdout.Snapshot(), stderr.Snapshot(), true, captureStopped);
    }

    private sealed class CappedOutputCapture : IDisposable
    {
        private const string TruncatedSuffix = "\n… output truncated";
        private readonly StreamReader _reader;
        private readonly int _maxChars;
        private readonly StringBuilder _builder;
        private readonly object _gate = new();
        private readonly CancellationTokenSource _cancellationSource = new();
        private readonly CancellationToken _cancellation;
        private readonly TaskCompletionSource<bool> _readCompleted =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool _truncated;
        private bool _completed;
        private int _closed;

        public CappedOutputCapture(StreamReader reader, int maxChars)
        {
            _reader = reader;
            _maxChars = maxChars;
            _builder = new StringBuilder(Math.Min(maxChars, 16 * 1024));
            _cancellation = _cancellationSource.Token;
            // Each capture owns a dedicated worker thread. Synchronous process
            // callers can occupy every thread-pool worker while they wait, so
            // capture loops must not depend on pool scheduling to make progress.
            var thread = new Thread(Capture)
            {
                IsBackground = true,
                Name = "oc-fleet-process-capture",
            };
            thread.Start();
        }

        public bool Completed
        {
            get
            {
                lock (_gate)
                {
                    return _completed;
                }
            }
        }

        public bool Join(int milliseconds) => _readCompleted.Task.Wait(Math.Max(0, milliseconds));

        public void Cancel()
        {
            if (Interlocked.Exchange(ref _closed, 1) == 0)
            {
                _cancellationSource.Cancel();
                _reader.Dispose();
            }
        }

        public void Dispose()
        {
            Cancel();
            _cancellationSource.Dispose();
        }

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
                    var read = _reader
                        .ReadAsync(buffer.AsMemory(0, buffer.Length), _cancellation)
                        .AsTask()
                        .GetAwaiter()
                        .GetResult();
                    if (read == 0)
                    {
                        lock (_gate)
                        {
                            _completed = true;
                        }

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
                // A pipe may close, be cancelled, or fail during cleanup; keep captured output.
                _ = exception;
            }
            finally
            {
                ArrayPool<char>.Shared.Return(buffer);
                _readCompleted.TrySetResult(true);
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

internal sealed class SystemProcessSession : IProcessSession
{
    private readonly Process _process;
    private readonly bool _windows;
    private StreamReader? _output;
    private StreamReader? _error;
    private PipeReaderLease? _outputLease;
    private PipeReaderLease? _errorLease;
    private int _disposed;

    public SystemProcessSession(Process process)
        : this(process, OperatingSystem.IsWindows())
    {
    }

    internal SystemProcessSession(Process process, bool windows)
    {
        _process = process;
        _windows = windows;
    }

    public bool Start() => _process.Start();

    public StreamReader Output => _output ??= OwnOutput();

    public StreamReader Error => _error ??= OwnError();

    public bool WaitForExit(int milliseconds) => _process.WaitForExit(milliseconds);

    public int ExitCode => _process.ExitCode;

    public void Kill() => _process.Kill(entireProcessTree: true);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        // Accessing Process.StandardOutput/StandardError transfers ownership of
        // those StreamReaders to us; disposing Process alone does not close them.
        // Dispose the wrappers and leases here so repeated commands do not leak
        // pipe descriptors, while the lease keeps a raw handle open until any
        // in-flight native read releases its reference.
        _output?.Dispose();
        _error?.Dispose();
        _outputLease?.Dispose();
        _errorLease?.Dispose();
        _process.Dispose();
    }

    private StreamReader OwnOutput() =>
        CreateReader(_process.StandardOutput, out _outputLease);

    private StreamReader OwnError() =>
        CreateReader(_process.StandardError, out _errorLease);

    private StreamReader CreateReader(StreamReader reader, out PipeReaderLease? lease)
    {
        if (_windows)
        {
            lease = null;
            return reader;
        }

        // .NET's Unix process pipe readers block inside a synchronous FileStream
        // read and disposing the StreamReader does not interrupt that syscall
        // while an inherited writer keeps the pipe open. Poll the descriptor and
        // read through an interruptible stream so cancellation is bounded.
        lease = new PipeReaderLease(reader);
        return new StreamReader(
            new UnixPipeReadStream(
                UnixPipeReadStream.GetDescriptor(reader.BaseStream),
                new UnixPipeSystem(),
                lease),
            reader.CurrentEncoding,
            detectEncodingFromByteOrderMarks: true,
            bufferSize: 1024,
            leaveOpen: false);
    }
}

internal sealed class PipeReaderLease(StreamReader reader)
{
    private int _references = 1;

    public void AddReference() => Interlocked.Increment(ref _references);

    public void Dispose()
    {
        if (Interlocked.Decrement(ref _references) == 0)
        {
            reader.Dispose();
        }
    }
}

internal interface IPipeSystem
{
    int Poll(int fileDescriptor, out int error);

    int Read(int fileDescriptor, byte[] buffer, int offset, int count, out int error);
}

internal sealed class UnixPipeSystem : IPipeSystem
{
    private const short PollIn = 0x0001;
    private const int PollTimeoutMilliseconds = 20;

    public int Poll(int fileDescriptor, out int error)
    {
        var descriptor = new PollFileDescriptor
        {
            FileDescriptor = fileDescriptor,
            Events = PollIn,
        };
        var result = NativePoll(ref descriptor, 1, PollTimeoutMilliseconds);
        error = Marshal.GetLastPInvokeError();
        return result;
    }

    public int Read(int fileDescriptor, byte[] buffer, int offset, int count, out int error)
    {
        var pinned = GCHandle.Alloc(buffer, GCHandleType.Pinned);
        try
        {
            var result = NativeRead(
                fileDescriptor,
                IntPtr.Add(pinned.AddrOfPinnedObject(), offset),
                (nuint)count);
            error = Marshal.GetLastPInvokeError();
            return checked((int)result);
        }
        finally
        {
            pinned.Free();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PollFileDescriptor
    {
        public int FileDescriptor;
        public short Events;
        public short Revents;
    }

    [DllImport("libc", EntryPoint = "poll", SetLastError = true)]
    private static extern int NativePoll(ref PollFileDescriptor descriptors, nuint count, int timeout);

    [DllImport("libc", EntryPoint = "read", SetLastError = true)]
    private static extern nint NativeRead(int fileDescriptor, IntPtr buffer, nuint count);
}

internal sealed class UnixPipeReadStream : Stream
{
    private const int Interrupted = 4;
    private const int MaxReadBuffer = 64 * 1024;
    private readonly int _fileDescriptor;
    private readonly IPipeSystem _system;
    private readonly PipeReaderLease? _lease;
    private volatile bool _disposed;
    private int _activeReads;
    private int _leaseReleased;

    public UnixPipeReadStream(int fileDescriptor, IPipeSystem system)
        : this(fileDescriptor, system, null)
    {
    }

    internal UnixPipeReadStream(int fileDescriptor, IPipeSystem system, PipeReaderLease? lease)
    {
        _fileDescriptor = fileDescriptor;
        _system = system;
        _lease = lease;
        lease?.AddReference();
    }

    internal static int GetDescriptor(Stream stream) => stream switch
    {
        FileStream file => file.SafeFileHandle.DangerousGetHandle().ToInt32(),
        PipeStream pipe => pipe.SafePipeHandle.DangerousGetHandle().ToInt32(),
        _ => throw new NotSupportedException(
            $"unsupported process pipe stream: {stream.GetType().FullName}"),
    };

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush() => throw new NotSupportedException();

    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None)
            .AsTask()
            .GetAwaiter()
            .GetResult();

    public override ValueTask<int> ReadAsync(
        Memory<byte> buffer,
        CancellationToken cancellationToken = default)
    {
        if (buffer.Length == 0)
        {
            return ValueTask.FromResult(0);
        }

        var requested = Math.Min(buffer.Length, MaxReadBuffer);
        var scratch = ArrayPool<byte>.Shared.Rent(requested);
        Interlocked.Increment(ref _activeReads);
        try
        {
            while (true)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                cancellationToken.ThrowIfCancellationRequested();
                var ready = _system.Poll(_fileDescriptor, out var pollError);
                if (ready < 0)
                {
                    if (pollError == Interrupted)
                    {
                        continue;
                    }

                    throw new IOException($"process pipe poll failed (errno {pollError})");
                }

                if (ready == 0)
                {
                    continue;
                }

                var read = _system.Read(_fileDescriptor, scratch, 0, requested, out var readError);
                if (read > 0)
                {
                    var count = Math.Min(read, buffer.Length);
                    scratch.AsSpan(0, count).CopyTo(buffer.Span);
                    return ValueTask.FromResult(count);
                }

                if (read == 0)
                {
                    return ValueTask.FromResult(0);
                }

                if (readError == Interrupted)
                {
                    continue;
                }

                throw new IOException($"process pipe read failed (errno {readError})");
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(scratch);
            Interlocked.Decrement(ref _activeReads);
            ReleaseLeaseIfIdle();
        }
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        _disposed = true;
        ReleaseLeaseIfIdle();
        base.Dispose(disposing);
    }

    private void ReleaseLeaseIfIdle()
    {
        if (!_disposed || Volatile.Read(ref _activeReads) != 0)
        {
            return;
        }

        if (Interlocked.Exchange(ref _leaseReleased, 1) == 0)
        {
            _lease?.Dispose();
        }
    }
}
