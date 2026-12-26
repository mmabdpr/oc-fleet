using System.ComponentModel;
using System.Diagnostics;

namespace OcFleet.VmRunner;

internal sealed class SystemProcessPort : IProcessPort
{
    public ProcessResult Run(ProcessRequest request)
    {
        using Process process = StartProcess(request, redirectInput: request.StandardInput is not null);
        Task<byte[]> output = ReadAllBytesAsync(process.StandardOutput.BaseStream);
        Task<byte[]> error = ReadAllBytesAsync(process.StandardError.BaseStream);
        if (request.StandardInput is not null)
        {
            process.StandardInput.BaseStream.Write(request.StandardInput, 0, request.StandardInput.Length);
            process.StandardInput.BaseStream.Flush();
            process.StandardInput.Close();
        }

        var timedOut = !process.WaitForExit(request.TimeoutMilliseconds);
        if (timedOut)
        {
            process.Kill(entireProcessTree: true);
            process.WaitForExit();
        }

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

    private static async Task<byte[]> ReadAllBytesAsync(Stream stream)
    {
        await using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer);
        return buffer.ToArray();
    }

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
