using System.Globalization;
using System.Runtime.InteropServices;

namespace OcFleet.VmRunner.ReapProbe;

internal enum ProcessMetadataState
{
    Available,
    Gone,
    Error,
}

internal readonly record struct ProcessMetadataRead(ProcessMetadataState State, byte[]? Data)
{
    public static ProcessMetadataRead Available(byte[] data) => new(ProcessMetadataState.Available, data);

    public static ProcessMetadataRead Gone() => new(ProcessMetadataState.Gone, null);

    public static ProcessMetadataRead Error() => new(ProcessMetadataState.Error, null);
}

internal interface IProcessMetadataAdapter
{
    ProcessMetadataRead ReadEnvironment(int pid);

    ProcessMetadataRead ReadArguments(int pid);
}

internal interface IProcFileSystem
{
    void VerifyDirectory(string path);

    byte[] ReadFile(string path);
}

internal sealed class RealProcFileSystem : IProcFileSystem
{
    public void VerifyDirectory(string path) => _ = Directory.GetFileSystemEntries(path);

    public byte[] ReadFile(string path) => File.ReadAllBytes(path);
}

internal sealed class LinuxProcMetadata(string procRoot, IProcFileSystem? fileSystem = null) : IProcessMetadataAdapter
{
    private readonly IProcFileSystem _fileSystem = fileSystem ?? new RealProcFileSystem();

    public ProcessMetadataRead ReadEnvironment(int pid) => ReadMetadata(pid, "environ");

    public ProcessMetadataRead ReadArguments(int pid) => ReadMetadata(pid, "cmdline");

    private ProcessMetadataRead ReadMetadata(int pid, string name)
    {
        var pidDirectory = Path.Combine(procRoot, pid.ToString(CultureInfo.InvariantCulture));
        if (!DirectoryAvailable(pidDirectory, out ProcessMetadataRead missing))
        {
            return missing;
        }

        try
        {
            return ProcessMetadataRead.Available(_fileSystem.ReadFile(Path.Combine(pidDirectory, name)));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return DirectoryAvailable(pidDirectory, out ProcessMetadataRead afterFailure)
                ? ProcessMetadataRead.Error()
                : afterFailure;
        }
    }

    private bool DirectoryAvailable(string pidDirectory, out ProcessMetadataRead result)
    {
        try
        {
            _fileSystem.VerifyDirectory(pidDirectory);
            result = default;
            return true;
        }
        catch (DirectoryNotFoundException)
        {
            result = ProcessMetadataRead.Gone();
            return false;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            result = ProcessMetadataRead.Error();
            return false;
        }
    }
}

internal delegate int SysctlCall(
    int[] name,
    uint namelen,
    IntPtr oldp,
    ref IntPtr oldlenp,
    IntPtr newp,
    IntPtr newlen);

internal delegate int KillCall(int pid, int sig);

internal interface ISystemCalls
{
    int Sysctl(int[] name, uint namelen, IntPtr oldp, ref IntPtr oldlenp, IntPtr newp, IntPtr newlen);

    int Kill(int pid, int sig);

    int LastError();
}

internal sealed class LibcSystemCalls(
    SysctlCall? sysctl = null,
    KillCall? kill = null,
    Func<int>? lastError = null) : ISystemCalls
{
    private readonly SysctlCall _sysctl = sysctl ?? NativeSysctl;
    private readonly KillCall _kill = kill ?? NativeKill;
    private readonly Func<int> _lastError = lastError ?? Marshal.GetLastPInvokeError;

    public int Sysctl(int[] name, uint namelen, IntPtr oldp, ref IntPtr oldlenp, IntPtr newp, IntPtr newlen) =>
        _sysctl(name, namelen, oldp, ref oldlenp, newp, newlen);

    public int Kill(int pid, int sig) => _kill(pid, sig);

    public int LastError() => _lastError();

    [DllImport("libc", EntryPoint = "sysctl", SetLastError = true)]
    private static extern int NativeSysctl(
        int[] name,
        uint namelen,
        IntPtr oldp,
        ref IntPtr oldlenp,
        IntPtr newp,
        IntPtr newlen);

    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int NativeKill(int pid, int sig);
}

internal sealed class DarwinProcessMetadata(ISystemCalls? system = null) : IProcessMetadataAdapter
{
    private const int SysCtlKern = 1;
    private const int SysCtlKernProcArgs2 = 49;
    private const int ErrSrch = 3;

    private readonly ISystemCalls _system = system ?? new LibcSystemCalls();

    public ProcessMetadataRead ReadEnvironment(int pid) => ReadSection(pid, arguments: false);

    public ProcessMetadataRead ReadArguments(int pid) => ReadSection(pid, arguments: true);

    private ProcessMetadataRead ReadSection(int pid, bool arguments)
    {
        ProcessMetadataRead buffer = ReadProcessArguments(pid);
        if (buffer.State != ProcessMetadataState.Available)
        {
            return buffer;
        }

        if (!TryParseProcessArguments(buffer.Data!, out byte[] argumentBytes, out byte[] environmentBytes))
        {
            return ProcessMetadataRead.Error();
        }

        return ProcessMetadataRead.Available(arguments ? argumentBytes : environmentBytes);
    }

    private ProcessMetadataRead ReadProcessArguments(int pid)
    {
        int[] mib = [SysCtlKern, SysCtlKernProcArgs2, pid];
        IntPtr size = IntPtr.Zero;
        int result = _system.Sysctl(mib, 3, IntPtr.Zero, ref size, IntPtr.Zero, IntPtr.Zero);
        if (result != 0)
        {
            return FailureOrGone(pid);
        }

        long length = size.ToInt64();
        if (length <= 0 || length > int.MaxValue)
        {
            return FailureOrGone(pid);
        }

        IntPtr buffer = Marshal.AllocHGlobal((int)length);
        try
        {
            IntPtr requested = size;
            result = _system.Sysctl(mib, 3, buffer, ref requested, IntPtr.Zero, IntPtr.Zero);
            if (result != 0)
            {
                return FailureOrGone(pid);
            }

            long actual = requested.ToInt64();
            if (actual <= 0 || actual > length)
            {
                return FailureOrGone(pid);
            }

            byte[] data = new byte[actual];
            Marshal.Copy(buffer, data, 0, (int)actual);
            return ProcessMetadataRead.Available(data);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private ProcessMetadataRead FailureOrGone(int pid) =>
        ProcessExists(pid) ? ProcessMetadataRead.Error() : ProcessMetadataRead.Gone();

    private bool ProcessExists(int pid)
    {
        if (pid <= 0)
        {
            return false;
        }

        if (_system.Kill(pid, 0) == 0)
        {
            return true;
        }

        return _system.LastError() != ErrSrch;
    }

    internal static bool TryParseProcessArguments(byte[] buffer, out byte[] arguments, out byte[] environment)
    {
        arguments = [];
        environment = [];
        if (buffer.Length < 4)
        {
            return false;
        }

        int argc = BitConverter.ToInt32(buffer, 0);
        if (argc < 0)
        {
            return false;
        }

        int offset = 4;
        int terminator = Array.IndexOf(buffer, (byte)0, offset);
        if (terminator < 0)
        {
            return false;
        }

        offset = terminator + 1;
        while (offset < buffer.Length && buffer[offset] == 0)
        {
            offset++;
        }

        int argumentsStart = offset;
        for (int index = 0; index < argc; index++)
        {
            terminator = Array.IndexOf(buffer, (byte)0, offset);
            if (terminator < 0)
            {
                return false;
            }

            offset = terminator + 1;
        }

        int argumentsEnd = offset;
        int environmentOffset = offset;
        while (environmentOffset < buffer.Length)
        {
            terminator = Array.IndexOf(buffer, (byte)0, environmentOffset);
            if (terminator < 0)
            {
                return false;
            }

            environmentOffset = terminator + 1;
        }

        arguments = buffer[argumentsStart..argumentsEnd];
        environment = buffer[argumentsEnd..];
        return true;
    }
}
