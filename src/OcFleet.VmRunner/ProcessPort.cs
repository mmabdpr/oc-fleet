using System.Buffers;
using System.ComponentModel;
using System.Diagnostics;
using System.Net.Sockets;

namespace OcFleet.VmRunner;

internal sealed class SystemProcessPort(
    Func<Process, Stream>? openStandardInput = null,
    Action<Process>? terminateProcessTree = null) : IProcessPort
{
    private readonly Func<Process, Stream> _openStandardInput =
        openStandardInput ?? (process => process.StandardInput.BaseStream);
    private readonly Action<Process> _terminateProcessTree =
        terminateProcessTree ?? (process => process.Kill(entireProcessTree: true));

    private const int UnixBrokenPipeErrorCode = 32;
    private const int WindowsBrokenPipeHResult = unchecked((int)0x8007006D);
    private const int WindowsPipeClosedHResult = unchecked((int)0x800700E8);

    public ProcessResult Run(ProcessRequest request)
    {
        using Process process = StartProcess(request, redirectInput: request.StandardInput is not null);
        var stopwatch = Stopwatch.StartNew();
        using var cancellation = new CancellationTokenSource();
        var stdoutBytes = new CapturedBytes();
        var stderrBytes = new CapturedBytes();
        Task output = DrainAsync(process.StandardOutput.BaseStream, stdoutBytes, cancellation.Token);
        Task error = DrainAsync(process.StandardError.BaseStream, stderrBytes, cancellation.Token);
        Task exit = process.WaitForExitAsync(cancellation.Token);
        Task input = Task.CompletedTask;
        if (request.StandardInput is { } standardInput)
        {
            input = WriteStandardInput(_openStandardInput(process), standardInput, cancellation.Token);
        }

        Task[] operations = [exit, input, output, error];
        var completed = WaitForCompletion(operations, RemainingMilliseconds(request, stopwatch));
        if (!completed)
        {
            cancellation.Cancel();
            if (!process.HasExited)
            {
                try
                {
                    _terminateProcessTree(process);
                }
                catch (AggregateException)
                {
                    // Termination failures are best effort; still reap within a bounded wait and return the timeout snapshot.
                }
                finally
                {
                    _ = process.WaitForExit(1_000);
                }
            }

            return new ProcessResult(
                124,
                stdoutBytes.Snapshot(),
                stderrBytes.Snapshot(),
                TimedOut: true);
        }

        exit.GetAwaiter().GetResult();
        input.GetAwaiter().GetResult();
        output.GetAwaiter().GetResult();
        error.GetAwaiter().GetResult();
        return new ProcessResult(process.ExitCode, stdoutBytes.Snapshot(), stderrBytes.Snapshot());
    }

    public IProcessHandle Start(ProcessRequest request)
    {
        Process process = StartProcess(request, redirectInput: request.StandardInput is not null);
        return new SystemProcessHandle(process);
    }

    private static int RemainingMilliseconds(ProcessRequest request, Stopwatch stopwatch) =>
        Math.Max(0, request.TimeoutMilliseconds - (int)stopwatch.ElapsedMilliseconds);

    private static bool WaitForCompletion(Task[] tasks, int timeoutMilliseconds)
    {
        try
        {
            return Task.WaitAll(tasks, timeoutMilliseconds);
        }
        catch (AggregateException)
        {
            return true;
        }
    }

    private static async Task DrainAsync(Stream stream, CapturedBytes captured, CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[81920];
        try
        {
            while (true)
            {
                int read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    return;
                }

                captured.Write(buffer.AsSpan(0, read));
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The deadline elapsed; captured bytes remain available for the timeout snapshot.
        }
    }

    private static async Task WriteStandardInput(Stream stream, byte[] input, CancellationToken cancellationToken)
    {
        try
        {
            await stream.WriteAsync(input.AsMemory(), cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The deadline elapsed and the pending delivery was cancelled.
        }
        catch (IOException error) when (IsBrokenPipe(error))
        {
            // The process closed its standard input or exited before delivery completed.
        }
        finally
        {
            try
            {
                await stream.DisposeAsync().ConfigureAwait(false);
            }
            catch (IOException error) when (IsBrokenPipe(error))
            {
                // The child already exited and broke the pipe before it could be closed.
            }
        }
    }

    private static bool IsBrokenPipe(IOException error) =>
        error.InnerException is SocketException { NativeErrorCode: UnixBrokenPipeErrorCode }
        || error.HResult is WindowsBrokenPipeHResult or WindowsPipeClosedHResult;

    private static Process StartProcess(ProcessRequest request, bool redirectInput)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = request.FileName,
            WorkingDirectory = request.WorkingDirectory,
            UseShellExecute = false,
            RedirectStandardInput = redirectInput,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var argument in request.Arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        if (request.ScrubGitEnvironment)
        {
            ScrubGit(startInfo.Environment);
        }

        if (request.Environment is not null)
        {
            foreach (KeyValuePair<string, string> pair in request.Environment)
            {
                startInfo.Environment[pair.Key] = pair.Value;
            }
        }

        try
        {
            return Process.Start(startInfo)!;
        }
        catch (Win32Exception error)
        {
            throw new ProcessUnavailableException($"cannot start process '{request.FileName}': {error.Message}");
        }
    }

    private static void ScrubGit(IDictionary<string, string?> environment)
    {
        foreach (var name in environment.Keys.Where(key => key.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToArray())
        {
            environment.Remove(name);
        }

        environment["GIT_CONFIG_NOSYSTEM"] = "1";
        environment["GIT_CONFIG_GLOBAL"] = "/dev/null";
        environment["GIT_NO_REPLACE_OBJECTS"] = "1";
        environment["GIT_TERMINAL_PROMPT"] = "0";
    }

    private sealed class CapturedBytes
    {
        private readonly Lock _gate = new();
        private readonly ArrayBufferWriter<byte> _buffer = new();

        public void Write(ReadOnlySpan<byte> bytes)
        {
            lock (_gate)
            {
                bytes.CopyTo(_buffer.GetSpan(bytes.Length));
                _buffer.Advance(bytes.Length);
            }
        }

        public byte[] Snapshot()
        {
            lock (_gate)
            {
                return _buffer.WrittenSpan.ToArray();
            }
        }
    }
}

internal sealed class SystemProcessHandle(Process process) : IProcessHandle
{
    public int Id => process.Id;

    public bool HasExited => process.HasExited;

    public int ExitCode => process.ExitCode;

    public string ReadStandardError() => process.StandardError.ReadToEnd();

    public bool WaitForExit(int timeoutMilliseconds) => process.WaitForExit(timeoutMilliseconds);

    public void Kill()
    {
        if (!process.HasExited)
        {
            process.Kill(entireProcessTree: true);
        }
    }

    public void Dispose() => process.Dispose();
}
