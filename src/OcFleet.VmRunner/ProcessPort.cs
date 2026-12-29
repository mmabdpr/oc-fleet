using System.ComponentModel;
using System.Diagnostics;
using System.Net.Sockets;

namespace OcFleet.VmRunner;

internal sealed class SystemProcessPort(Func<Process, Stream>? openStandardInput = null) : IProcessPort
{
    private readonly Func<Process, Stream> _openStandardInput =
        openStandardInput ?? (process => process.StandardInput.BaseStream);

    public ProcessResult Run(ProcessRequest request)
    {
        using Process process = StartProcess(request, redirectInput: request.StandardInput is not null);
        Task<byte[]> output = ReadAllBytesAsync(process.StandardOutput.BaseStream);
        Task<byte[]> error = ReadAllBytesAsync(process.StandardError.BaseStream);
        var stopwatch = Stopwatch.StartNew();
        using var inputCancellation = new CancellationTokenSource();
        Task input = Task.CompletedTask;
        if (request.StandardInput is { } standardInput)
        {
            input = WriteStandardInput(_openStandardInput(process), standardInput, inputCancellation.Token);
        }

        var timedOut = !process.WaitForExit(RemainingMilliseconds(request, stopwatch));
        if (!timedOut)
        {
            timedOut = !WaitForCompletion(input, RemainingMilliseconds(request, stopwatch));
        }

        if (timedOut)
        {
            inputCancellation.Cancel();
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit();
            }
        }

        input.GetAwaiter().GetResult();
        var stdout = output.GetAwaiter().GetResult();
        var stderr = error.GetAwaiter().GetResult();
        return new ProcessResult(
            timedOut ? 124 : process.ExitCode,
            stdout,
            stderr,
            timedOut);
    }

    public IProcessHandle Start(ProcessRequest request)
    {
        Process process = StartProcess(request, redirectInput: request.StandardInput is not null);
        return new SystemProcessHandle(process);
    }

    private static int RemainingMilliseconds(ProcessRequest request, Stopwatch stopwatch) =>
        Math.Max(0, request.TimeoutMilliseconds - (int)stopwatch.ElapsedMilliseconds);

    private static bool WaitForCompletion(Task task, int timeoutMilliseconds)
    {
        try
        {
            return task.Wait(timeoutMilliseconds);
        }
        catch (AggregateException)
        {
            return true;
        }
    }

    private static async Task<byte[]> ReadAllBytesAsync(Stream stream)
    {
        await using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer);
        return buffer.ToArray();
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
        error.InnerException is SocketException { NativeErrorCode: 32 or 109 };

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
