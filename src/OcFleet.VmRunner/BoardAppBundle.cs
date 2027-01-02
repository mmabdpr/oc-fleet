using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using OcFleet.Core;

namespace OcFleet.VmRunner;

internal sealed record BoardAppOptions(
    string? Root,
    string? Identity = null,
    bool Install = false,
    string? InstallDirectory = null);

internal sealed record SigningIdentity(string Hash, string Name, string Team);

internal sealed record BoardAppVersion(string Numeric, string Full);

internal enum BoardInstallPlatform
{
    Windows,
    MacOs,
    Linux,
}

internal delegate int RenameExclusiveCall(string oldPath, string newPath, uint flags);

internal delegate int RenameAtExclusiveCall(
    int oldDirectory,
    string oldPath,
    int newDirectory,
    string newPath,
    uint flags);

internal delegate int MoveFileExCall(string existingPath, string newPath, uint flags);

internal delegate int UnlinkAtCall(int directory, string path, int flags);

/// <summary>Direct system imports for same-volume exclusive directory renames.</summary>
internal static partial class BoardInstallNativeCalls
{
    [LibraryImport("libc", EntryPoint = "renamex_np", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int RenameExclusiveMacOs(string oldPath, string newPath, uint flags);

    [LibraryImport("libc", EntryPoint = "renameat2", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int RenameNoReplaceLinux(
        int oldDirectory,
        string oldPath,
        int newDirectory,
        string newPath,
        uint flags);

    [LibraryImport("libc", EntryPoint = "renameatx_np", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int RenameAtExclusiveMacOs(
        int oldDirectory,
        string oldPath,
        int newDirectory,
        string newPath,
        uint flags);

    [LibraryImport("libc", EntryPoint = "fstatat", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    internal static unsafe partial int FstatAt(int directory, string path, byte* buffer, int flags);

    [LibraryImport("libc", EntryPoint = "fstatat$INODE64", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    internal static unsafe partial int FstatAtInode64(int directory, string path, byte* buffer, int flags);

    [LibraryImport("libc", EntryPoint = "unlinkat", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int UnlinkAt(int directory, string path, int flags);

    [LibraryImport("libc", EntryPoint = "fdopendir", SetLastError = true)]
    internal static partial IntPtr FdOpenDir(int descriptor);

    [LibraryImport("libc", EntryPoint = "fdopendir$INODE64", SetLastError = true)]
    internal static partial IntPtr FdOpenDirInode64(int descriptor);

    [LibraryImport("libc", EntryPoint = "readdir", SetLastError = true)]
    internal static partial IntPtr ReadDir(IntPtr directory);

    [LibraryImport("libc", EntryPoint = "readdir$INODE64", SetLastError = true)]
    internal static partial IntPtr ReadDirInode64(IntPtr directory);

    [LibraryImport("libc", EntryPoint = "closedir", SetLastError = true)]
    internal static partial int CloseDir(IntPtr directory);

    [LibraryImport("libc", EntryPoint = "dirfd", SetLastError = true)]
    internal static partial int DirFd(IntPtr directory);

    [LibraryImport("kernel32", EntryPoint = "MoveFileExW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    internal static partial int MoveFileEx(string existingPath, string newPath, uint flags);

    [LibraryImport("libc", EntryPoint = "lstat", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    internal static unsafe partial int Lstat(string path, byte* buffer);

    [LibraryImport("libc", EntryPoint = "lstat$INODE64", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    internal static unsafe partial int LstatInode64(string path, byte* buffer);

    [LibraryImport("libc", EntryPoint = "fstat", SetLastError = true)]
    internal static unsafe partial int Fstat(int descriptor, byte* buffer);

    [LibraryImport("libc", EntryPoint = "fstat$INODE64", SetLastError = true)]
    internal static unsafe partial int FstatInode64(int descriptor, byte* buffer);

    [LibraryImport("libc", EntryPoint = "open", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int Open(string path, int flags, uint mode);

    [LibraryImport("libc", EntryPoint = "openat", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int OpenAt(int directory, string path, int flags, uint mode);

    [LibraryImport("libc", EntryPoint = "flock", SetLastError = true)]
    internal static partial int Flock(int descriptor, int operation);

    [LibraryImport("libc", EntryPoint = "close", SetLastError = true)]
    internal static partial int Close(int descriptor);

    [LibraryImport("libc", EntryPoint = "fchmod", SetLastError = true)]
    internal static partial int Fchmod(int descriptor, uint mode);

    [LibraryImport("libc", EntryPoint = "geteuid")]
    internal static partial uint GetEuid();

    [LibraryImport("libc", EntryPoint = "mkdirat", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int MkdirAt(int directoryDescriptor, string path, uint mode);

    [LibraryImport("libc", EntryPoint = "read", SetLastError = true)]
    internal static unsafe partial nint Read(int descriptor, byte* buffer, nuint count);

    [LibraryImport("libc", EntryPoint = "write", SetLastError = true)]
    internal static unsafe partial nint Write(int descriptor, byte* buffer, nuint count);
}

internal unsafe delegate int FstatAtCall(int directory, string path, byte* buffer, int flags);

internal unsafe delegate int LstatCall(string path, byte* buffer);

internal unsafe delegate int FstatCall(int descriptor, byte* buffer);

internal delegate IntPtr FdOpenDirCall(int descriptor);

internal delegate IntPtr ReadDirCall(IntPtr directory);

/// <summary>
/// Selects the host libc stat and directory entry points. Intel macOS exposes
/// the 64-bit inode layouts through the SDK's $INODE64 symbols while arm64 macOS
/// and Linux use the unsuffixed symbols.
/// </summary>
internal sealed class BoardInstallUnixNative(
    bool usesInode64,
    FstatAtCall fstatAt,
    LstatCall lstat,
    FstatCall fstat,
    FdOpenDirCall fdOpenDir,
    ReadDirCall readDir)
{
    internal bool UsesInode64 { get; } = usesInode64;

    internal static unsafe BoardInstallUnixNative For(bool isMacOs, Architecture architecture) =>
        isMacOs && architecture == Architecture.X64
            ? new BoardInstallUnixNative(
                true,
                BoardInstallNativeCalls.FstatAtInode64,
                BoardInstallNativeCalls.LstatInode64,
                BoardInstallNativeCalls.FstatInode64,
                BoardInstallNativeCalls.FdOpenDirInode64,
                BoardInstallNativeCalls.ReadDirInode64)
            : new BoardInstallUnixNative(
                false,
                BoardInstallNativeCalls.FstatAt,
                BoardInstallNativeCalls.Lstat,
                BoardInstallNativeCalls.Fstat,
                BoardInstallNativeCalls.FdOpenDir,
                BoardInstallNativeCalls.ReadDir);

    internal static BoardInstallUnixNative Host { get; } =
        For(OperatingSystem.IsMacOS(), RuntimeInformation.ProcessArchitecture);

    internal unsafe int FstatAt(int directory, string path, byte* buffer, int flags) =>
        fstatAt(directory, path, buffer, flags);

    internal unsafe int Lstat(string path, byte* buffer) => lstat(path, buffer);

    internal unsafe int Fstat(int descriptor, byte* buffer) => fstat(descriptor, buffer);

    internal IntPtr FdOpenDir(int descriptor) => fdOpenDir(descriptor);

    internal IntPtr ReadDir(IntPtr directory) => readDir(directory);
}

internal readonly record struct UnixFileMetadata(
    string Identity,
    uint Mode,
    uint Owner,
    bool IsDirectory,
    bool IsRegularFile,
    bool IsSymbolicLink);

/// <summary>
/// Atomic exclusive directory renames. A destination occupant is reported as a
/// collision rather than replaced, and an unavailable native primitive fails
/// closed instead of falling back to a check-then-move sequence.
/// </summary>
internal sealed class BoardInstallRename(
    BoardInstallPlatform platform,
    RenameExclusiveCall renameExclusive,
    RenameAtExclusiveCall renameAtExclusive,
    MoveFileExCall moveFileEx,
    RenameAtExclusiveCall? renameAtExclusiveMacOs = null)
{
    private const uint RenameExcl = 4;
    private const uint RenameNoReplace = 1;
    private const int AtFdcwd = -2;
    private const int UnixExists = 17;
    private const int WindowsFileExists = 80;
    private const int WindowsAlreadyExists = 183;
    private readonly RenameAtExclusiveCall _renameAtExclusiveMacOs =
        renameAtExclusiveMacOs ?? BoardInstallNativeCalls.RenameAtExclusiveMacOs;

    public bool TryRename(string source, string destination) =>
        TryInvoke(() => Invoke(source, destination));

    public bool TryRenameAt(
        int sourceDirectory,
        string sourceName,
        int destinationDirectory,
        string destinationName,
        string source,
        string destination) =>
        TryInvoke(
            () => InvokeAt(
                sourceDirectory,
                sourceName,
                destinationDirectory,
                destinationName,
                source,
                destination));

    private bool TryInvoke(Func<int> call)
    {
        int error;
        try
        {
            error = call();
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            throw new IOException($"exclusive directory rename is not supported: {exception.Message}", exception);
        }

        if (error == 0)
        {
            return true;
        }

        if (IsAlreadyExists(error))
        {
            return false;
        }

        throw new IOException($"exclusive directory rename failed with error {error}");
    }

    private int Invoke(string source, string destination) => platform switch
    {
        BoardInstallPlatform.Windows => moveFileEx(source, destination, 0) != 0 ? 0 : Marshal.GetLastPInvokeError(),
        BoardInstallPlatform.MacOs => renameExclusive(source, destination, RenameExcl) == 0 ? 0 : Marshal.GetLastPInvokeError(),
        _ => renameAtExclusive(AtFdcwd, source, AtFdcwd, destination, RenameNoReplace) == 0
            ? 0
            : Marshal.GetLastPInvokeError(),
    };

    private int InvokeAt(
        int sourceDirectory,
        string sourceName,
        int destinationDirectory,
        string destinationName,
        string source,
        string destination) => platform switch
        {
            BoardInstallPlatform.Windows => moveFileEx(source, destination, 0) != 0 ? 0 : Marshal.GetLastPInvokeError(),
            BoardInstallPlatform.MacOs => _renameAtExclusiveMacOs(
                sourceDirectory,
                sourceName,
                destinationDirectory,
                destinationName,
                RenameExcl) == 0
                ? 0
                : Marshal.GetLastPInvokeError(),
            _ => renameAtExclusive(
                sourceDirectory,
                sourceName,
                destinationDirectory,
                destinationName,
                RenameNoReplace) == 0
                ? 0
                : Marshal.GetLastPInvokeError(),
        };

    private bool IsAlreadyExists(int error) => platform switch
    {
        BoardInstallPlatform.Windows => error is WindowsFileExists or WindowsAlreadyExists,
        _ => error == UnixExists,
    };
}

internal sealed class BoardMoveVerificationException(string message, Exception innerException)
    : IOException(message, innerException);

/// <summary>Owned filesystem and interprocess-lock boundary for app installation.</summary>
internal interface IBoardInstallFileSystem
{
    bool FileExists(string path);

    bool DirectoryExists(string path);

    bool IsSymbolicLink(string path);

    string Canonicalize(string path);

    void CreateDirectory(string path);

    /// <summary>
    /// Creates a directory under a verified parent identity and returns the
    /// identity of the created or existing child observed through that parent.
    /// </summary>
    string CreateDirectory(string path, string expectedParentIdentity);

    void CreatePrivateDirectory(string path);

    /// <summary>
    /// Creates a private directory under a verified parent identity and returns
    /// the identity of the created child observed through that parent.
    /// </summary>
    string CreatePrivateDirectory(string path, string expectedParentIdentity);

    void DeleteDirectory(string path);

    /// <summary>Deletes a directory only after verifying its current identity.</summary>
    void DeleteDirectory(string path, string expectedIdentity);

    /// <summary>Deletes a directory through its verified parent and entry identities.</summary>
    void DeleteDirectory(
        string parentPath,
        string expectedParentIdentity,
        string name,
        string expectedIdentity);

    /// <summary>Removes an empty directory through its verified parent and entry identities.</summary>
    void DeleteEmptyDirectory(
        string parentPath,
        string expectedParentIdentity,
        string name,
        string expectedIdentity);

    string ReadAllText(string path);

    /// <summary>
    /// Reads a text file below a verified directory without following symbolic
    /// links in the subdirectory or file entry and requires a regular file.
    /// </summary>
    string ReadTextFileInSubdirectory(
        string directoryPath,
        string expectedDirectoryIdentity,
        string subdirectoryName,
        string fileName);

    /// <summary>
    /// Enumerates regular files below a verified directory without following
    /// symbolic links, reading each file's bytes and permission bits from the
    /// same opened descriptor and reporting its relative path.
    /// </summary>
    void ReadImportFiles(
        string directoryPath,
        string expectedDirectoryIdentity,
        Action<string, byte[], uint> onFile);

    void WriteAllText(string path, string contents);

    byte[] ReadAllBytes(string path);

    void WriteAllBytes(string path, byte[] contents);

    /// <summary>
    /// Exclusively creates a file inside a verified directory without following
    /// symbolic links at the directory or file entry, applying the requested
    /// permission bits through the opened descriptor. An occupied leaf is
    /// refused without modifying it.
    /// </summary>
    void WriteFileInDirectory(
        string directoryPath,
        string expectedDirectoryIdentity,
        string fileName,
        byte[] contents,
        uint mode);

    /// <summary>Returns the permission bits of an existing path without following links.</summary>
    uint GetFileMode(string path);

    IReadOnlyList<string> EnumerateFiles(string directory);

    string ComputeFileHash(string path);

    /// <summary>Returns a stable device and inode identity for an existing entry without following links.</summary>
    string GetDirectoryIdentity(string path);

    /// <summary>
    /// Returns an identity token for a path, including any missing trailing
    /// components, resolved from its deepest existing ancestor without following
    /// links in the missing tail.
    /// </summary>
    string GetPathIdentity(string path);

    bool TryMoveDirectoryExclusive(string source, string destination);

    /// <summary>Moves a directory only after verifying its current source identity.</summary>
    bool TryMoveDirectoryExclusive(string source, string destination, string expectedSourceIdentity);

    /// <summary>Moves a directory through verified parent handles and the expected source identity.</summary>
    bool TryMoveDirectoryExclusive(
        string sourceParentPath,
        string expectedSourceParentIdentity,
        string sourceName,
        string expectedSourceIdentity,
        string destinationParentPath,
        string expectedDestinationParentIdentity,
        string destinationName);

    /// <summary>
    /// Acquires an exclusive interprocess lock for the install parent identified
    /// by the directory at <paramref name="canonicalDestination"/>, independent of
    /// temporary-directory settings, and holds it until disposal.
    /// </summary>
    IDisposable AcquireLock(string canonicalDestination);
}

internal readonly record struct LockOpenFlags(
    int Create,
    int NoFollow,
    int Directory,
    int CloseOnExec,
    int WouldBlock,
    int Loop,
    int LockExclusive,
    int LockNonBlocking,
    int NonBlock);

/// <summary>Real filesystem adapter for app bundle build and installation.</summary>
internal sealed class SystemBoardInstallFileSystem : IBoardInstallFileSystem
{
    private const string LockDirectoryName = ".oc-fleet-board-app-locks";
    private const int LockRetryMilliseconds = 25;
    private const int OpenReadOnly = 0;
    private const int OpenWriteOnly = 1;
    private const int OpenReadWrite = 2;
    internal const uint DefaultFileMode = 420;
    internal const uint ExecutableBits = 0x49;
    private const uint PermissionBits = 0x1FF;
    private const uint LockFileMode = 384;
    private const int MissingEntry = 2;
    private const int AlreadyExists = 17;
    private const int NotDirectory = 20;
    private const uint WritableByGroupOrOther = 0x12;
    private const uint PublicDirectoryMode = 0x1FF;
    private const uint PrivateDirectoryMode = 0x1C0;

    private readonly BoardInstallPlatform _platform;
    private readonly BoardInstallRename _rename;
    private readonly string _lockRoot;
    private readonly Func<uint> _effectiveUid;
    private readonly UnlinkAtCall _unlinkAt;
    private readonly Action<string>? _beforeOpenFile;
    private readonly Action<string>? _afterOpenFile;
    private readonly ReadDirCall _readDir;

    public SystemBoardInstallFileSystem()
        : this(null, null, null)
    {
    }

    internal SystemBoardInstallFileSystem(
        BoardInstallPlatform? platform,
        BoardInstallRename? rename,
        string? lockRoot = null,
        Func<uint>? effectiveUid = null,
        UnlinkAtCall? unlinkAt = null,
        Action<string>? beforeOpenFile = null,
        Action<string>? afterOpenFile = null,
        ReadDirCall? readDir = null)
    {
        _platform = platform ?? DetectPlatform(OperatingSystem.IsWindows(), OperatingSystem.IsMacOS());
        _rename = rename ?? new BoardInstallRename(
            _platform,
            BoardInstallNativeCalls.RenameExclusiveMacOs,
            BoardInstallNativeCalls.RenameNoReplaceLinux,
            BoardInstallNativeCalls.MoveFileEx);
        _lockRoot = lockRoot ?? DefaultLockRoot(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        _effectiveUid = effectiveUid ?? (() => BoardInstallNativeCalls.GetEuid());
        _unlinkAt = unlinkAt ?? BoardInstallNativeCalls.UnlinkAt;
        _beforeOpenFile = beforeOpenFile;
        _afterOpenFile = afterOpenFile;
        _readDir = readDir ?? BoardInstallUnixNative.Host.ReadDir;
    }

    internal static BoardInstallPlatform DetectPlatform(bool windows, bool macOs)
    {
        if (windows)
        {
            return BoardInstallPlatform.Windows;
        }

        return macOs ? BoardInstallPlatform.MacOs : BoardInstallPlatform.Linux;
    }

    internal static LockOpenFlags GetLockOpenFlags(BoardInstallPlatform platform) =>
        platform == BoardInstallPlatform.MacOs
            ? new LockOpenFlags(
                Create: 0x200,
                NoFollow: 0x100,
                Directory: 0x100000,
                CloseOnExec: 0x1000000,
                WouldBlock: 35,
                Loop: 62,
                LockExclusive: 2,
                LockNonBlocking: 4,
                NonBlock: 4)
            : new LockOpenFlags(
                Create: 0x40,
                NoFollow: 0x20000,
                Directory: 0x10000,
                CloseOnExec: 0x80000,
                WouldBlock: 11,
                Loop: 40,
                LockExclusive: 2,
                LockNonBlocking: 4,
                NonBlock: 0x800);

    internal static bool IsLockContention(IOException error) =>
        error.HResult is 11 or 35 or unchecked((int)0x80070020) or unchecked((int)0x80070021);

    internal static int GetRemoveDirectoryFlag(BoardInstallPlatform platform) =>
        platform == BoardInstallPlatform.MacOs ? 0x80 : 0x200;

    internal static int GetNoFollowFlag(BoardInstallPlatform platform) =>
        platform == BoardInstallPlatform.MacOs ? 0x20 : 0x100;

    internal static int GetExclusiveFlag(BoardInstallPlatform platform) =>
        platform == BoardInstallPlatform.MacOs ? 0x800 : 0x80;

    internal static string ParseDirentName(ReadOnlySpan<byte> entry, BoardInstallPlatform platform)
    {
        var offset = platform == BoardInstallPlatform.MacOs ? 21 : 19;
        if (entry.Length <= offset)
        {
            throw new IOException("malformed directory entry");
        }

        var nameBytes = entry[offset..];
        var terminator = nameBytes.IndexOf((byte)0);
        if (terminator < 0)
        {
            throw new IOException("malformed directory entry");
        }

        return Encoding.UTF8.GetString(nameBytes[..terminator]);
    }

    internal static string DefaultLockRoot(string home)
    {
        if (string.IsNullOrWhiteSpace(home))
        {
            throw new IOException("cannot determine the per-user lock directory");
        }

        return Path.Combine(Path.GetFullPath(home), LockDirectoryName);
    }

    internal static string ParseUnixIdentity(ReadOnlySpan<byte> buffer, BoardInstallPlatform platform)
    {
        ulong device;
        ulong inode;
        if (platform == BoardInstallPlatform.MacOs)
        {
            device = BinaryPrimitives.ReadUInt32LittleEndian(buffer[..4]);
            inode = BinaryPrimitives.ReadUInt64LittleEndian(buffer[8..16]);
        }
        else
        {
            device = BinaryPrimitives.ReadUInt64LittleEndian(buffer[..8]);
            inode = BinaryPrimitives.ReadUInt64LittleEndian(buffer[8..16]);
        }

        return string.Create(CultureInfo.InvariantCulture, $"{device:x}:{inode:x}");
    }

    internal static UnixFileMetadata ParseUnixMetadata(
        ReadOnlySpan<byte> buffer,
        BoardInstallPlatform platform,
        Architecture architecture)
    {
        if (platform == BoardInstallPlatform.Windows)
        {
            throw new IOException("filesystem metadata is not supported on Windows");
        }

        uint mode;
        uint owner;
        if (platform == BoardInstallPlatform.MacOs)
        {
            mode = BinaryPrimitives.ReadUInt16LittleEndian(buffer[4..6]);
            owner = BinaryPrimitives.ReadUInt32LittleEndian(buffer[16..20]);
        }
        else if (architecture == Architecture.X64)
        {
            mode = BinaryPrimitives.ReadUInt32LittleEndian(buffer[24..28]);
            owner = BinaryPrimitives.ReadUInt32LittleEndian(buffer[28..32]);
        }
        else
        {
            mode = BinaryPrimitives.ReadUInt32LittleEndian(buffer[16..20]);
            owner = BinaryPrimitives.ReadUInt32LittleEndian(buffer[24..28]);
        }

        var type = mode & 0xF000u;
        return new UnixFileMetadata(
            ParseUnixIdentity(buffer, platform),
            mode,
            owner,
            type == 0x4000u,
            type == 0x8000u,
            type == 0xA000u);
    }

    internal static unsafe UnixFileMetadata ReadPathMetadata(
        string path,
        BoardInstallPlatform platform,
        Architecture architecture)
    {
        if (platform == BoardInstallPlatform.Windows)
        {
            throw new IOException("directory identity is not supported on Windows");
        }

        byte* buffer = stackalloc byte[512];
        if (BoardInstallUnixNative.Host.Lstat(path, buffer) != 0)
        {
            throw new IOException(
                $"cannot identify directory {path}: error {Marshal.GetLastPInvokeError()}");
        }

        return ParseUnixMetadata(new ReadOnlySpan<byte>(buffer, 512), platform, architecture);
    }

    internal static unsafe UnixFileMetadata ReadDescriptorMetadata(
        int descriptor,
        BoardInstallPlatform platform,
        Architecture architecture)
    {
        if (platform == BoardInstallPlatform.Windows)
        {
            throw new IOException("directory identity is not supported on Windows");
        }

        byte* buffer = stackalloc byte[512];
        if (BoardInstallUnixNative.Host.Fstat(descriptor, buffer) != 0)
        {
            throw new IOException(
                $"cannot identify file descriptor {descriptor}: error {Marshal.GetLastPInvokeError()}");
        }

        return ParseUnixMetadata(new ReadOnlySpan<byte>(buffer, 512), platform, architecture);
    }

    internal static string ReadDirectoryIdentity(string path, BoardInstallPlatform platform) =>
        ReadPathMetadata(path, platform, RuntimeInformation.ProcessArchitecture).Identity;

    internal static bool IsSafeLockRootMetadata(UnixFileMetadata metadata, uint effectiveUid) =>
        metadata.IsDirectory
        && metadata.Owner == effectiveUid
        && (metadata.Mode & WritableByGroupOrOther) == 0;

    internal static bool IsSafeLockRoot(UnixFileMetadata opened, UnixFileMetadata expected) =>
        opened.IsDirectory
        && string.Equals(opened.Identity, expected.Identity, StringComparison.Ordinal)
        && opened.Owner == expected.Owner
        && (opened.Mode & WritableByGroupOrOther) == 0;

    internal static void RequireSafeLockRoot(
        UnixFileMetadata opened,
        UnixFileMetadata expected,
        string path)
    {
        if (!IsSafeLockRoot(opened, expected))
        {
            throw new IOException($"lock directory {path} is not a safe directory");
        }
    }

    internal static bool IsSafeLockFile(UnixFileMetadata metadata, uint effectiveUid) =>
        metadata.IsRegularFile
        && metadata.Owner == effectiveUid
        && (metadata.Mode & WritableByGroupOrOther) == 0;

    internal static int OpenLockDirectoryDescriptor(string path, LockOpenFlags flags)
    {
        int descriptor = BoardInstallNativeCalls.Open(
            path,
            OpenReadOnly | flags.Directory | flags.NoFollow | flags.CloseOnExec,
            0);
        if (descriptor < 0)
        {
            throw new IOException(
                $"lock directory {path} is not a safe directory: error {Marshal.GetLastPInvokeError()}");
        }

        return descriptor;
    }

    internal static bool FlockSucceeded(
        int result,
        int error,
        LockOpenFlags flags,
        string path)
    {
        if (result == 0)
        {
            return true;
        }

        if (error == flags.WouldBlock)
        {
            return false;
        }

        throw new IOException($"cannot lock {path}: error {error}");
    }

    public bool FileExists(string path) => File.Exists(path);

    public bool DirectoryExists(string path) => Directory.Exists(path);

    public bool IsSymbolicLink(string path) => new FileInfo(path).LinkTarget is not null;

    public string Canonicalize(string path) => CanonicalPath.Resolve(path);

    public void CreateDirectory(string path) => Directory.CreateDirectory(path);

    public string CreateDirectory(string path, string expectedParentIdentity) =>
        CreateBoundDirectory(path, expectedParentIdentity, privateMode: false);

    public void CreatePrivateDirectory(string path)
    {
        Directory.CreateDirectory(path);
        if (OperatingSystem.IsWindows() || _platform == BoardInstallPlatform.Windows)
        {
            return;
        }

        File.SetUnixFileMode(
            path,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    public string CreatePrivateDirectory(string path, string expectedParentIdentity) =>
        CreateBoundDirectory(path, expectedParentIdentity, privateMode: true);

    private string CreateBoundDirectory(
        string path,
        string expectedParentIdentity,
        bool privateMode)
    {
        if (_platform == BoardInstallPlatform.Windows)
        {
            Directory.CreateDirectory(path);
            return string.Empty;
        }

        var parent = Path.GetDirectoryName(path)!;
        var name = Path.GetFileName(path);
        LockOpenFlags flags = GetLockOpenFlags(_platform);
        using var parentGuard = new DescriptorGuard(
            OpenBoundParentDirectory(parent, expectedParentIdentity, flags));
        uint mode = privateMode ? PrivateDirectoryMode : PublicDirectoryMode;
        if (BoardInstallNativeCalls.MkdirAt(parentGuard.Descriptor, name, mode) != 0)
        {
            int error = Marshal.GetLastPInvokeError();
            if (privateMode && error == AlreadyExists)
            {
                throw new IOException($"cannot create directory {path}: already exists");
            }

            if (error != AlreadyExists)
            {
                throw new IOException($"cannot create directory {path}: error {error}");
            }
        }

        return ReadChildMetadata(
            parentGuard.Descriptor,
            name,
            path,
            GetNoFollowFlag(_platform),
            _platform).Identity;
    }

    private int OpenBoundParentDirectory(
        string parent,
        string expectedIdentity,
        LockOpenFlags flags)
    {
        int descriptor = BoardInstallNativeCalls.Open(
            parent,
            OpenReadOnly | flags.Directory | flags.NoFollow | flags.CloseOnExec,
            0);
        if (descriptor < 0)
        {
            throw new IOException(
                $"directory {parent} is not a safe directory: error {Marshal.GetLastPInvokeError()}");
        }

        try
        {
            UnixFileMetadata metadata = ReadDescriptorMetadata(
                descriptor,
                _platform,
                RuntimeInformation.ProcessArchitecture);
            if (!metadata.IsDirectory
                || !string.Equals(metadata.Identity, expectedIdentity, StringComparison.Ordinal))
            {
                throw new IOException(
                    $"directory {parent} changed: expected identity {expectedIdentity}, found {metadata.Identity}");
            }

            return descriptor;
        }
        catch
        {
            CloseQuietly(descriptor);
            throw;
        }
    }

    public void DeleteDirectory(string path) => Directory.Delete(path, recursive: true);

    public void DeleteDirectory(string path, string expectedIdentity)
    {
        var parent = Path.GetDirectoryName(path)!;
        DeleteDirectory(
            parent,
            ReadDirectoryIdentity(parent, _platform),
            Path.GetFileName(path),
            expectedIdentity);
    }

    public void DeleteDirectory(
        string parentPath,
        string expectedParentIdentity,
        string name,
        string expectedIdentity)
    {
        if (_platform == BoardInstallPlatform.Windows)
        {
            throw new IOException("directory identity is not supported on Windows");
        }

        LockOpenFlags flags = GetLockOpenFlags(_platform);
        var path = Path.Combine(parentPath, name);
        using var parent = new DescriptorGuard(
            OpenBoundParentDirectory(parentPath, expectedParentIdentity, flags));
        int descriptor = OpenBoundChildDirectory(
            parent.Descriptor,
            name,
            path,
            "delete",
            expectedIdentity,
            flags);
        var closeDescriptor = true;
        var quarantineName = QuarantineName();
        var quarantinePath = Path.Combine(parentPath, quarantineName);
        QuarantineNamespace? quarantineNamespace = null;
        var movedIntoNamespace = false;
        try
        {
            QuarantineDirectory(
                parentPath,
                expectedParentIdentity,
                name,
                expectedIdentity,
                quarantineName,
                quarantinePath,
                path,
                "cannot remove directory");
            closeDescriptor = false;
            try
            {
                DeleteDirectoryDescriptor(descriptor, path, flags);
                quarantineNamespace = CreateQuarantineNamespace(
                    parent.Descriptor,
                    path,
                    "cannot remove directory");
                var entryPath = Path.Combine(quarantineNamespace.Path, quarantineName);
                if (!MoveEntryIntoQuarantineNamespace(
                        parent.Descriptor,
                        quarantineName,
                        quarantinePath,
                        expectedIdentity,
                        quarantineNamespace,
                        "cannot remove directory",
                        path,
                        entryPath,
                        ref movedIntoNamespace))
                {
                    throw new IOException(
                        $"cannot remove directory {path}: quarantine namespace destination {entryPath} is occupied");
                }

                if (_unlinkAt(
                        quarantineNamespace.Descriptor,
                        quarantineName,
                        GetRemoveDirectoryFlag(_platform)) != 0)
                {
                    throw new IOException(
                        $"cannot remove directory {path}: error {Marshal.GetLastPInvokeError()}");
                }
            }
            catch (IOException error)
            {
                throw HandleDirectoryQuarantineFailure(
                    quarantineNamespace,
                    movedIntoNamespace,
                    parent.Descriptor,
                    quarantineName,
                    quarantinePath,
                    name,
                    path,
                    expectedIdentity,
                    "cannot remove directory",
                    error);
            }
        }
        finally
        {
            quarantineNamespace?.Dispose();
            if (closeDescriptor)
            {
                CloseQuietly(descriptor);
            }
        }

        RemoveQuarantineNamespace(
            parent.Descriptor,
            quarantineNamespace!,
            path,
            "cannot remove directory");
    }

    public void DeleteEmptyDirectory(
        string parentPath,
        string expectedParentIdentity,
        string name,
        string expectedIdentity)
    {
        if (_platform == BoardInstallPlatform.Windows)
        {
            throw new IOException("directory identity is not supported on Windows");
        }

        LockOpenFlags flags = GetLockOpenFlags(_platform);
        var path = Path.Combine(parentPath, name);
        using var parent = new DescriptorGuard(
            OpenBoundParentDirectory(parentPath, expectedParentIdentity, flags));
        int descriptor = OpenBoundChildDirectory(
            parent.Descriptor,
            name,
            path,
            "delete",
            expectedIdentity,
            flags);
        var quarantineName = QuarantineName();
        var quarantinePath = Path.Combine(parentPath, quarantineName);
        QuarantineNamespace? quarantineNamespace = null;
        var movedIntoNamespace = false;
        try
        {
            QuarantineDirectory(
                parentPath,
                expectedParentIdentity,
                name,
                expectedIdentity,
                quarantineName,
                quarantinePath,
                path,
                "cannot remove empty directory");
            try
            {
                quarantineNamespace = CreateQuarantineNamespace(
                    parent.Descriptor,
                    path,
                    "cannot remove empty directory");
                var entryPath = Path.Combine(quarantineNamespace.Path, quarantineName);
                if (!MoveEntryIntoQuarantineNamespace(
                        parent.Descriptor,
                        quarantineName,
                        quarantinePath,
                        expectedIdentity,
                        quarantineNamespace,
                        "cannot remove empty directory",
                        path,
                        entryPath,
                        ref movedIntoNamespace))
                {
                    throw new IOException(
                        $"cannot remove empty directory {path}: quarantine namespace destination {entryPath} is occupied");
                }

                if (_unlinkAt(
                        quarantineNamespace.Descriptor,
                        quarantineName,
                        GetRemoveDirectoryFlag(_platform)) != 0)
                {
                    throw new IOException(
                        $"cannot remove empty directory {path}: error {Marshal.GetLastPInvokeError()}");
                }
            }
            catch (IOException error)
            {
                throw HandleDirectoryQuarantineFailure(
                    quarantineNamespace,
                    movedIntoNamespace,
                    parent.Descriptor,
                    quarantineName,
                    quarantinePath,
                    name,
                    path,
                    expectedIdentity,
                    "cannot remove empty directory",
                    error);
            }
        }
        finally
        {
            quarantineNamespace?.Dispose();
            CloseQuietly(descriptor);
        }

        RemoveQuarantineNamespace(
            parent.Descriptor,
            quarantineNamespace!,
            path,
            "cannot remove empty directory");
    }

    private static string QuarantineName() => ".oc-fleet-delete-" + Guid.NewGuid().ToString("N");

    private static string SiblingPath(string path, string name) =>
        Path.Combine(Path.GetDirectoryName(path)!, name);

    private void QuarantineDirectory(
        string parentPath,
        string expectedParentIdentity,
        string name,
        string expectedIdentity,
        string quarantineName,
        string quarantinePath,
        string path,
        string operation)
    {
        bool moved;
        try
        {
            moved = TryMoveDirectoryExclusive(
                parentPath,
                expectedParentIdentity,
                name,
                expectedIdentity,
                parentPath,
                expectedParentIdentity,
                quarantineName);
        }
        catch (IOException error)
        {
            throw new IOException($"{operation} {path}: {error.Message}", error);
        }

        if (!moved)
        {
            throw new IOException($"{operation} {path}: quarantine destination {quarantinePath} is occupied");
        }
    }

    internal void DeleteDirectoryDescriptor(int descriptor, string path, LockOpenFlags flags) =>
        DeleteDirectoryStream(descriptor, path, flags);

    private sealed class QuarantineNamespace(
        int descriptor,
        string name,
        string path,
        string identity) : IDisposable
    {
        public int Descriptor { get; } = descriptor;

        public string Name { get; } = name;

        public string Path { get; } = path;

        public string Identity { get; } = identity;

        public void Dispose() => CloseQuietly(Descriptor);
    }

    private QuarantineNamespace CreateQuarantineNamespace(
        int parentDescriptor,
        string path,
        string operation)
    {
        var name = QuarantineName();
        var namespacePath = SiblingPath(path, name);
        if (BoardInstallNativeCalls.MkdirAt(parentDescriptor, name, PrivateDirectoryMode) != 0)
        {
            throw new IOException(
                $"{operation} {path}: cannot create quarantine namespace {namespacePath}: error {Marshal.GetLastPInvokeError()}");
        }

        try
        {
            UnixFileMetadata metadata = ReadChildMetadata(
                parentDescriptor,
                name,
                namespacePath,
                GetNoFollowFlag(_platform),
                _platform);
            if (!IsSafeLockRootMetadata(metadata, _effectiveUid()))
            {
                throw new IOException(
                    $"{operation} {path}: quarantine namespace {namespacePath} is not a safe directory");
            }

            int descriptor = OpenBoundChildDirectory(
                parentDescriptor,
                name,
                namespacePath,
                "delete",
                metadata.Identity,
                GetLockOpenFlags(_platform));
            return new QuarantineNamespace(descriptor, name, namespacePath, metadata.Identity);
        }
        catch (IOException error)
        {
            throw new IOException(
                $"{error.Message}; quarantine namespace left at {namespacePath}",
                error);
        }
    }

    private bool MoveEntryIntoQuarantineNamespace(
        int sourceParentDescriptor,
        string sourceName,
        string sourcePath,
        string expectedIdentity,
        QuarantineNamespace quarantineNamespace,
        string operation,
        string originalPath,
        string entryPath,
        ref bool movedIntoNamespace)
    {
        bool moved;
        try
        {
            moved = _rename.TryRenameAt(
                sourceParentDescriptor,
                sourceName,
                quarantineNamespace.Descriptor,
                sourceName,
                sourcePath,
                entryPath);
        }
        catch (IOException error)
        {
            throw new IOException($"{operation} {originalPath}: {error.Message}", error);
        }

        if (!moved)
        {
            return false;
        }

        movedIntoNamespace = true;
        UnixFileMetadata movedMetadata;
        try
        {
            movedMetadata = ReadChildMetadata(
                quarantineNamespace.Descriptor,
                sourceName,
                entryPath,
                GetNoFollowFlag(_platform),
                _platform);
        }
        catch (IOException error)
        {
            throw new IOException(
                $"{operation} {originalPath}: cannot verify moved entry {entryPath}: {error.Message}; entry retained at {entryPath}",
                error);
        }

        if (!string.Equals(movedMetadata.Identity, expectedIdentity, StringComparison.Ordinal))
        {
            throw new IOException(
                $"{operation} {originalPath}: changed: expected identity {expectedIdentity}, found {movedMetadata.Identity}; entry retained at {entryPath}");
        }

        return true;
    }

    private IOException RestoreNamespaceQuarantine(
        QuarantineNamespace quarantineNamespace,
        string entryName,
        int parentDescriptor,
        string originalName,
        string originalPath,
        string expectedIdentity,
        IOException failure,
        string operation,
        out bool restored)
    {
        var entryPath = Path.Combine(quarantineNamespace.Path, entryName);
        bool moved;
        try
        {
            moved = TryMoveChildEntry(
                quarantineNamespace.Descriptor,
                entryName,
                entryPath,
                expectedIdentity,
                parentDescriptor,
                originalName,
                originalPath,
                operation);
        }
        catch (IOException error)
        {
            restored = false;
            return new IOException(
                $"{failure.Message}; failed to restore {originalPath}: {error.Message}; entry retained at {entryPath}",
                failure);
        }

        if (!moved)
        {
            restored = false;
            return new IOException(
                $"{failure.Message}; failed to restore {originalPath}: destination is occupied; entry retained at {entryPath}",
                failure);
        }

        restored = true;
        return failure;
    }

    private void RemoveQuarantineNamespace(
        int parentDescriptor,
        QuarantineNamespace quarantineNamespace,
        string path,
        string operation)
    {
        UnixFileMetadata metadata = ReadChildMetadata(
            parentDescriptor,
            quarantineNamespace.Name,
            quarantineNamespace.Path,
            GetNoFollowFlag(_platform),
            _platform);
        if (!string.Equals(metadata.Identity, quarantineNamespace.Identity, StringComparison.Ordinal))
        {
            throw new IOException(
                $"{operation} {path}: quarantine namespace {quarantineNamespace.Path} changed: expected identity {quarantineNamespace.Identity}, found {metadata.Identity}");
        }

        if (_unlinkAt(
                parentDescriptor,
                quarantineNamespace.Name,
                GetRemoveDirectoryFlag(_platform)) != 0)
        {
            throw new IOException(
                $"{operation} {path}: cannot remove quarantine namespace {quarantineNamespace.Path}: error {Marshal.GetLastPInvokeError()}");
        }
    }

    private IOException RemoveNamespaceOrAppend(
        int parentDescriptor,
        QuarantineNamespace quarantineNamespace,
        string path,
        string operation,
        IOException failure)
    {
        try
        {
            RemoveQuarantineNamespace(parentDescriptor, quarantineNamespace, path, operation);
            return failure;
        }
        catch (IOException cleanup)
        {
            return new IOException($"{failure.Message}; {cleanup.Message}", failure);
        }
    }

    private IOException HandleDirectoryQuarantineFailure(
        QuarantineNamespace? quarantineNamespace,
        bool movedIntoNamespace,
        int parentDescriptor,
        string quarantineName,
        string quarantinePath,
        string name,
        string path,
        string expectedIdentity,
        string operation,
        IOException error)
    {
        if (quarantineNamespace is not null)
        {
            if (movedIntoNamespace)
            {
                var failure = RestoreNamespaceQuarantine(
                    quarantineNamespace,
                    quarantineName,
                    parentDescriptor,
                    name,
                    path,
                    expectedIdentity,
                    error,
                    operation,
                    out var restored);
                return restored
                    ? RemoveNamespaceOrAppend(parentDescriptor, quarantineNamespace, path, operation, failure)
                    : failure;
            }

            error = RemoveNamespaceOrAppend(parentDescriptor, quarantineNamespace, path, operation, error);
        }

        return RestoreNestedQuarantine(
            parentDescriptor,
            quarantineName,
            quarantinePath,
            name,
            path,
            expectedIdentity,
            error);
    }

    internal void DeleteEntry(int parentDescriptor, string name, string path, LockOpenFlags flags)
    {
        int descriptor = BoardInstallNativeCalls.OpenAt(
            parentDescriptor,
            name,
            OpenReadOnly | flags.Directory | flags.NoFollow | flags.CloseOnExec,
            0);
        if (descriptor < 0)
        {
            int error = Marshal.GetLastPInvokeError();
            if (error == flags.Loop || error == NotDirectory)
            {
                DeleteFileEntry(parentDescriptor, name, path);
                return;
            }

            throw new IOException($"cannot open directory entry {path}: error {error}");
        }

        using var directory = new DescriptorGuard(descriptor);
        UnixFileMetadata metadata = ReadDescriptorMetadata(
            directory.Descriptor,
            _platform,
            RuntimeInformation.ProcessArchitecture);
        var quarantineName = QuarantineName();
        var quarantinePath = SiblingPath(path, quarantineName);
        if (!TryMoveChildEntry(
                parentDescriptor,
                name,
                path,
                metadata.Identity,
                parentDescriptor,
                quarantineName,
                quarantinePath,
                "cannot remove directory"))
        {
            throw new IOException(
                $"cannot remove directory {path}: quarantine destination {quarantinePath} is occupied");
        }

        int ownedDescriptor = directory.Detach();
        QuarantineNamespace? quarantineNamespace = null;
        var movedIntoNamespace = false;
        try
        {
            DeleteDirectoryStream(ownedDescriptor, path, flags);
            quarantineNamespace = CreateQuarantineNamespace(
                parentDescriptor,
                path,
                "cannot remove directory");
            var entryPath = Path.Combine(quarantineNamespace.Path, quarantineName);
            if (!MoveEntryIntoQuarantineNamespace(
                    parentDescriptor,
                    quarantineName,
                    quarantinePath,
                    metadata.Identity,
                    quarantineNamespace,
                    "cannot remove directory",
                    path,
                    entryPath,
                    ref movedIntoNamespace))
            {
                throw new IOException(
                    $"cannot remove directory {path}: quarantine namespace destination {entryPath} is occupied");
            }

            if (_unlinkAt(
                    quarantineNamespace.Descriptor,
                    quarantineName,
                    GetRemoveDirectoryFlag(_platform)) != 0)
            {
                throw new IOException(
                    $"cannot remove directory {path}: error {Marshal.GetLastPInvokeError()}");
            }
        }
        catch (IOException error)
        {
            throw HandleDirectoryQuarantineFailure(
                quarantineNamespace,
                movedIntoNamespace,
                parentDescriptor,
                quarantineName,
                quarantinePath,
                name,
                path,
                metadata.Identity,
                "cannot remove directory",
                error);
        }
        finally
        {
            quarantineNamespace?.Dispose();
        }

        RemoveQuarantineNamespace(
            parentDescriptor,
            quarantineNamespace!,
            path,
            "cannot remove directory");
    }

    private void DeleteFileEntry(int parentDescriptor, string name, string path)
    {
        UnixFileMetadata metadata = ReadChildMetadata(
            parentDescriptor,
            name,
            path,
            GetNoFollowFlag(_platform),
            _platform);
        var quarantineName = QuarantineName();
        var quarantinePath = SiblingPath(path, quarantineName);
        if (!TryMoveChildEntry(
                parentDescriptor,
                name,
                path,
                metadata.Identity,
                parentDescriptor,
                quarantineName,
                quarantinePath,
                "cannot remove file"))
        {
            throw new IOException(
                $"cannot remove file {path}: quarantine destination {quarantinePath} is occupied");
        }

        QuarantineNamespace? quarantineNamespace = null;
        var movedIntoNamespace = false;
        try
        {
            quarantineNamespace = CreateQuarantineNamespace(
                parentDescriptor,
                path,
                "cannot remove file");
            var entryPath = Path.Combine(quarantineNamespace.Path, quarantineName);
            if (!MoveEntryIntoQuarantineNamespace(
                    parentDescriptor,
                    quarantineName,
                    quarantinePath,
                    metadata.Identity,
                    quarantineNamespace,
                    "cannot remove file",
                    path,
                    entryPath,
                    ref movedIntoNamespace))
            {
                throw new IOException(
                    $"cannot remove file {path}: quarantine namespace destination {entryPath} is occupied");
            }

            if (_unlinkAt(quarantineNamespace.Descriptor, quarantineName, 0) != 0)
            {
                throw new IOException(
                    $"cannot remove file {path}: error {Marshal.GetLastPInvokeError()}; entry retained at {entryPath}");
            }
        }
        catch (IOException error)
        {
            if (quarantineNamespace is null)
            {
                throw new IOException(
                    $"{error.Message}; entry retained at {quarantinePath}",
                    error);
            }

            if (!movedIntoNamespace)
            {
                error = RemoveNamespaceOrAppend(
                    parentDescriptor,
                    quarantineNamespace,
                    path,
                    "cannot remove file",
                    error);
                throw new IOException(
                    $"{error.Message}; entry retained at {quarantinePath}",
                    error);
            }

            throw;
        }
        finally
        {
            quarantineNamespace?.Dispose();
        }

        RemoveQuarantineNamespace(
            parentDescriptor,
            quarantineNamespace!,
            path,
            "cannot remove file");
    }

    private bool TryMoveChildEntry(
        int sourceParentDescriptor,
        string sourceName,
        string sourcePath,
        string expectedSourceIdentity,
        int destinationParentDescriptor,
        string destinationName,
        string destinationPath,
        string operation)
    {
        bool moved;
        try
        {
            moved = _rename.TryRenameAt(
                sourceParentDescriptor,
                sourceName,
                destinationParentDescriptor,
                destinationName,
                sourcePath,
                destinationPath);
        }
        catch (IOException error)
        {
            throw new IOException($"{operation} {sourcePath}: {error.Message}", error);
        }

        if (!moved)
        {
            return false;
        }

        UnixFileMetadata movedMetadata;
        try
        {
            movedMetadata = ReadChildMetadata(
                destinationParentDescriptor,
                destinationName,
                destinationPath,
                GetNoFollowFlag(_platform),
                _platform);
        }
        catch (IOException error)
        {
            throw new IOException(
                $"{operation} {sourcePath}: cannot verify moved entry {destinationPath}: {error.Message}; entry retained at {destinationPath}",
                error);
        }

        if (!string.Equals(movedMetadata.Identity, expectedSourceIdentity, StringComparison.Ordinal))
        {
            var failure = new IOException(
                $"{operation} {sourcePath}: changed: expected identity {expectedSourceIdentity}, found {movedMetadata.Identity}");
            throw RestoreMovedChild(
                destinationParentDescriptor,
                destinationName,
                destinationPath,
                sourceParentDescriptor,
                sourceName,
                sourcePath,
                failure);
        }

        return true;
    }

    private IOException RestoreMovedChild(
        int movedParentDescriptor,
        string movedName,
        string movedPath,
        int originalParentDescriptor,
        string originalName,
        string originalPath,
        IOException failure)
    {
        bool restored;
        try
        {
            restored = _rename.TryRenameAt(
                movedParentDescriptor,
                movedName,
                originalParentDescriptor,
                originalName,
                movedPath,
                originalPath);
        }
        catch (IOException error)
        {
            return new IOException(
                $"{failure.Message}; failed to restore {originalPath}: {error.Message}; entry retained at {movedPath}",
                failure);
        }

        if (!restored)
        {
            return new IOException(
                $"{failure.Message}; failed to restore {originalPath}: destination is occupied; entry retained at {movedPath}",
                failure);
        }

        return failure;
    }

    private IOException RestoreNestedQuarantine(
        int parentDescriptor,
        string quarantineName,
        string quarantinePath,
        string name,
        string path,
        string expectedIdentity,
        IOException failure)
    {
        bool restored;
        try
        {
            restored = TryMoveChildEntry(
                parentDescriptor,
                quarantineName,
                quarantinePath,
                expectedIdentity,
                parentDescriptor,
                name,
                path,
                "cannot remove directory");
        }
        catch (IOException error)
        {
            return new IOException(
                $"{failure.Message}; failed to restore {path}: {error.Message}; entry retained at {quarantinePath}",
                failure);
        }

        if (!restored)
        {
            return new IOException(
                $"{failure.Message}; failed to restore {path}: destination is occupied; entry retained at {quarantinePath}",
                failure);
        }

        return failure;
    }

    internal static unsafe UnixFileMetadata ReadChildMetadata(
        int parentDescriptor,
        string name,
        string path,
        int flags,
        BoardInstallPlatform platform)
    {
        byte* buffer = stackalloc byte[512];
        if (BoardInstallUnixNative.Host.FstatAt(parentDescriptor, name, buffer, flags) != 0)
        {
            throw new IOException(
                $"cannot identify {path}: error {Marshal.GetLastPInvokeError()}");
        }

        return ParseUnixMetadata(new ReadOnlySpan<byte>(buffer, 512), platform, RuntimeInformation.ProcessArchitecture);
    }

    public string ReadAllText(string path) => File.ReadAllText(path);

    public string ReadTextFileInSubdirectory(
        string directoryPath,
        string expectedDirectoryIdentity,
        string subdirectoryName,
        string fileName)
    {
        if (_platform == BoardInstallPlatform.Windows)
        {
            throw new IOException("directory identity is not supported on Windows");
        }

        LockOpenFlags flags = GetLockOpenFlags(_platform);
        using var root = new DescriptorGuard(
            OpenBoundParentDirectory(directoryPath, expectedDirectoryIdentity, flags));
        var subdirectoryPath = Path.Combine(directoryPath, subdirectoryName);
        UnixFileMetadata subdirectoryMetadata = ReadChildMetadata(
            root.Descriptor,
            subdirectoryName,
            subdirectoryPath,
            GetNoFollowFlag(_platform),
            _platform);
        if (subdirectoryMetadata.IsSymbolicLink)
        {
            throw new IOException($"cannot read directory {subdirectoryPath}: symbolic link");
        }

        if (!subdirectoryMetadata.IsDirectory)
        {
            throw new IOException($"cannot read directory {subdirectoryPath}: not a directory");
        }

        int subdirectory = BoardInstallNativeCalls.OpenAt(
            root.Descriptor,
            subdirectoryName,
            OpenReadOnly | flags.Directory | flags.NoFollow | flags.CloseOnExec,
            0);
        if (subdirectory < 0)
        {
            throw new IOException(
                $"cannot read directory {subdirectoryPath}: error {Marshal.GetLastPInvokeError()}");
        }

        using var subdirectoryGuard = new DescriptorGuard(subdirectory);
        var filePath = Path.Combine(subdirectoryPath, fileName);
        UnixFileMetadata fileMetadata = ReadChildMetadata(
            subdirectoryGuard.Descriptor,
            fileName,
            filePath,
            GetNoFollowFlag(_platform),
            _platform);
        if (fileMetadata.IsSymbolicLink)
        {
            throw new IOException($"cannot read file {filePath}: symbolic link");
        }

        _beforeOpenFile?.Invoke(filePath);
        int file = BoardInstallNativeCalls.OpenAt(
            subdirectoryGuard.Descriptor,
            fileName,
            OpenReadOnly | flags.NoFollow | flags.CloseOnExec | flags.NonBlock,
            0);
        if (file < 0)
        {
            throw new IOException(
                $"cannot read file {filePath}: error {Marshal.GetLastPInvokeError()}");
        }

        using var fileGuard = new DescriptorGuard(file);
        UnixFileMetadata opened = ReadDescriptorMetadata(
            fileGuard.Descriptor,
            _platform,
            RuntimeInformation.ProcessArchitecture);
        if (!opened.IsRegularFile)
        {
            throw new IOException($"cannot read file {filePath}: not a regular file");
        }

        return ReadDescriptorText(fileGuard.Descriptor);
    }

    public void ReadImportFiles(
        string directoryPath,
        string expectedDirectoryIdentity,
        Action<string, byte[], uint> onFile)
    {
        if (_platform == BoardInstallPlatform.Windows)
        {
            throw new IOException("directory identity is not supported on Windows");
        }

        LockOpenFlags flags = GetLockOpenFlags(_platform);
        int descriptor = OpenBoundParentDirectory(directoryPath, expectedDirectoryIdentity, flags);
        ReadImportDirectory(descriptor, directoryPath, string.Empty, flags, onFile);
    }

    internal void ReadImportDirectoryDescriptor(
        int descriptor,
        string path,
        LockOpenFlags flags,
        Action<string, byte[], uint> onFile) =>
        ReadImportDirectory(descriptor, path, string.Empty, flags, onFile);

    private void ReadImportDirectory(
        int descriptor,
        string path,
        string relative,
        LockOpenFlags flags,
        Action<string, byte[], uint> onFile)
    {
        IntPtr stream = BoardInstallUnixNative.Host.FdOpenDir(descriptor);
        if (stream == IntPtr.Zero)
        {
            int error = Marshal.GetLastPInvokeError();
            CloseQuietly(descriptor);
            throw new IOException($"cannot read directory {path}: error {error}");
        }

        try
        {
            int directory = BoardInstallNativeCalls.DirFd(stream);
            var names = new List<string>();
            while (true)
            {
                IntPtr entry = ReadNextDirectoryEntry(stream, path);
                if (entry == IntPtr.Zero)
                {
                    break;
                }

                int recordLength = Marshal.ReadInt16(entry, 16);
                var buffer = new byte[recordLength];
                Marshal.Copy(entry, buffer, 0, recordLength);
                var name = ParseDirentName(buffer, _platform);
                if (name is "." or "..")
                {
                    continue;
                }

                names.Add(name);
            }

            names.Sort(StringComparer.Ordinal);
            foreach (var name in names)
            {
                var childRelative = relative.Length == 0 ? name : relative + "/" + name;
                ReadImportEntry(
                    directory,
                    name,
                    Path.Combine(path, name),
                    childRelative,
                    flags,
                    onFile);
            }
        }
        finally
        {
            _ = BoardInstallNativeCalls.CloseDir(stream);
        }
    }

    private IntPtr ReadNextDirectoryEntry(IntPtr stream, string path)
    {
        Marshal.SetLastPInvokeError(0);
        IntPtr entry = _readDir(stream);
        if (entry != IntPtr.Zero)
        {
            return entry;
        }

        int error = Marshal.GetLastPInvokeError();
        if (error != 0)
        {
            throw new IOException($"cannot read directory {path}: error {error}");
        }

        return IntPtr.Zero;
    }

    private void ReadImportEntry(
        int parentDescriptor,
        string name,
        string path,
        string relative,
        LockOpenFlags flags,
        Action<string, byte[], uint> onFile)
    {
        UnixFileMetadata metadata = ReadChildMetadata(
            parentDescriptor,
            name,
            path,
            GetNoFollowFlag(_platform),
            _platform);
        if (metadata.IsSymbolicLink)
        {
            throw new IOException($"cannot read published file {path}: symbolic link");
        }

        _beforeOpenFile?.Invoke(path);
        if (metadata.IsDirectory)
        {
            int child = BoardInstallNativeCalls.OpenAt(
                parentDescriptor,
                name,
                OpenReadOnly | flags.Directory | flags.NoFollow | flags.CloseOnExec,
                0);
            if (child < 0)
            {
                throw new IOException(
                    $"cannot read directory {path}: error {Marshal.GetLastPInvokeError()}");
            }

            ReadImportDirectory(child, path, relative, flags, onFile);
            return;
        }

        int descriptor = BoardInstallNativeCalls.OpenAt(
            parentDescriptor,
            name,
            OpenReadOnly | flags.NoFollow | flags.CloseOnExec | flags.NonBlock,
            0);
        if (descriptor < 0)
        {
            throw new IOException(
                $"cannot read published file {path}: error {Marshal.GetLastPInvokeError()}");
        }

        using var file = new DescriptorGuard(descriptor);
        _afterOpenFile?.Invoke(path);
        UnixFileMetadata opened = ReadDescriptorMetadata(
            file.Descriptor,
            _platform,
            RuntimeInformation.ProcessArchitecture);
        if (!opened.IsRegularFile)
        {
            throw new IOException($"cannot read published file {path}: not a regular file");
        }

        byte[] contents = ReadDescriptorBytes(file.Descriptor);
        onFile(relative, contents, opened.Mode & PermissionBits);
    }

    internal static unsafe byte[] ReadDescriptorBytes(int descriptor)
    {
        using var memory = new MemoryStream();
        byte* buffer = stackalloc byte[4096];
        while (true)
        {
            nint read = BoardInstallNativeCalls.Read(descriptor, buffer, 4096);
            if (read < 0)
            {
                throw new IOException(
                    $"cannot read file descriptor {descriptor}: error {Marshal.GetLastPInvokeError()}");
            }

            if (read == 0)
            {
                break;
            }

            memory.Write(new ReadOnlySpan<byte>(buffer, (int)read));
        }

        return memory.ToArray();
    }

    internal static string ReadDescriptorText(int descriptor)
    {
        using var memory = new MemoryStream(ReadDescriptorBytes(descriptor), writable: false);
        using var reader = new StreamReader(
            memory,
            Encoding.UTF8,
            detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    internal static unsafe void WriteDescriptor(int descriptor, ReadOnlySpan<byte> contents)
    {
        fixed (byte* pointer = contents)
        {
            var offset = 0;
            while (offset < contents.Length)
            {
                nint written = BoardInstallNativeCalls.Write(
                    descriptor,
                    pointer + offset,
                    (nuint)(contents.Length - offset));
                if (written <= 0)
                {
                    throw new IOException(
                        $"cannot write file descriptor {descriptor}: error {Marshal.GetLastPInvokeError()}");
                }

                offset += (int)written;
            }
        }
    }

    public void WriteAllText(string path, string contents) =>
        File.WriteAllText(path, contents, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

    public byte[] ReadAllBytes(string path) => File.ReadAllBytes(path);

    public void WriteAllBytes(string path, byte[] contents) => File.WriteAllBytes(path, contents);

    public void WriteFileInDirectory(
        string directoryPath,
        string expectedDirectoryIdentity,
        string fileName,
        byte[] contents,
        uint mode)
    {
        if (_platform == BoardInstallPlatform.Windows)
        {
            throw new IOException("directory identity is not supported on Windows");
        }

        LockOpenFlags flags = GetLockOpenFlags(_platform);
        using var directory = new DescriptorGuard(
            OpenBoundParentDirectory(directoryPath, expectedDirectoryIdentity, flags));
        var filePath = Path.Combine(directoryPath, fileName);
        int descriptor = BoardInstallNativeCalls.OpenAt(
            directory.Descriptor,
            fileName,
            OpenWriteOnly | flags.Create | GetExclusiveFlag(_platform) | flags.NoFollow | flags.CloseOnExec,
            DefaultFileMode);
        if (descriptor < 0)
        {
            int error = Marshal.GetLastPInvokeError();
            if (error == AlreadyExists)
            {
                UnixFileMetadata existing = ReadChildMetadata(
                    directory.Descriptor,
                    fileName,
                    filePath,
                    GetNoFollowFlag(_platform),
                    _platform);
                throw new IOException(
                    existing.IsSymbolicLink
                        ? $"cannot write file {filePath}: symbolic link"
                        : $"cannot write file {filePath}: already exists");
            }

            throw new IOException($"cannot write file {filePath}: error {error}");
        }

        using var file = new DescriptorGuard(descriptor);
        SetFileMode(file.Descriptor, mode, filePath);
        WriteDescriptor(file.Descriptor, contents);
    }

    public uint GetFileMode(string path) =>
        ReadPathMetadata(path, _platform, RuntimeInformation.ProcessArchitecture).Mode & PermissionBits;

    public IReadOnlyList<string> EnumerateFiles(string directory) =>
        Directory.GetFiles(directory, "*", SearchOption.AllDirectories);

    public string ComputeFileHash(string path)
    {
        using FileStream stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    public string GetDirectoryIdentity(string path) => ReadDirectoryIdentity(path, _platform);

    public string GetPathIdentity(string path)
    {
        var canonical = CanonicalPath.Resolve(Path.GetFullPath(path));
        var tail = new List<string>();
        var current = canonical;
        while (!EntryExists(current))
        {
            var parent = Path.GetDirectoryName(current)!;
            tail.Add(Path.GetFileName(current));
            current = parent;
        }

        tail.Reverse();
        var chain = new List<string>();
        var ancestor = current;
        while (true)
        {
            chain.Add(ReadDirectoryIdentity(ancestor, _platform));
            var parent = Path.GetDirectoryName(ancestor);
            if (parent is null)
            {
                break;
            }

            ancestor = parent;
        }

        chain.Reverse();
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{string.Join('/', chain)}|{string.Join('/', tail)}");
    }

    public bool TryMoveDirectoryExclusive(string source, string destination) =>
        _rename.TryRename(source, destination);

    public bool TryMoveDirectoryExclusive(
        string source,
        string destination,
        string expectedSourceIdentity)
    {
        var sourceParent = Path.GetDirectoryName(source)!;
        var destinationParent = Path.GetDirectoryName(destination)!;
        return TryMoveDirectoryExclusive(
            sourceParent,
            ReadDirectoryIdentity(sourceParent, _platform),
            Path.GetFileName(source),
            expectedSourceIdentity,
            destinationParent,
            ReadDirectoryIdentity(destinationParent, _platform),
            Path.GetFileName(destination));
    }

    public bool TryMoveDirectoryExclusive(
        string sourceParentPath,
        string expectedSourceParentIdentity,
        string sourceName,
        string expectedSourceIdentity,
        string destinationParentPath,
        string expectedDestinationParentIdentity,
        string destinationName)
    {
        if (_platform == BoardInstallPlatform.Windows)
        {
            throw new IOException("directory identity is not supported on Windows");
        }

        LockOpenFlags flags = GetLockOpenFlags(_platform);
        var sourcePath = Path.Combine(sourceParentPath, sourceName);
        var destinationPath = Path.Combine(destinationParentPath, destinationName);
        using var sourceParent = new DescriptorGuard(
            OpenBoundParentDirectory(sourceParentPath, expectedSourceParentIdentity, flags));
        using var destinationParent = new DescriptorGuard(
            OpenBoundParentDirectory(destinationParentPath, expectedDestinationParentIdentity, flags));
        int sourceDescriptor = BoardInstallNativeCalls.OpenAt(
            sourceParent.Descriptor,
            sourceName,
            OpenReadOnly | flags.Directory | flags.NoFollow | flags.CloseOnExec,
            0);
        if (sourceDescriptor < 0)
        {
            int error = Marshal.GetLastPInvokeError();
            if (error == flags.Loop || error == NotDirectory)
            {
                throw new IOException(
                    $"cannot move {sourcePath}: changed: expected a real directory");
            }

            throw new IOException($"cannot identify {sourcePath}: error {error}");
        }

        using var sourceEntry = new DescriptorGuard(sourceDescriptor);
        UnixFileMetadata metadata = ReadDescriptorMetadata(
            sourceEntry.Descriptor,
            _platform,
            RuntimeInformation.ProcessArchitecture);
        if (!string.Equals(metadata.Identity, expectedSourceIdentity, StringComparison.Ordinal))
        {
            throw new IOException(
                $"cannot move {sourcePath}: changed: expected identity {expectedSourceIdentity}, found {metadata.Identity}");
        }

        if (!_rename.TryRenameAt(
                sourceParent.Descriptor,
                sourceName,
                destinationParent.Descriptor,
                destinationName,
                sourcePath,
                destinationPath))
        {
            return false;
        }

        return VerifyMovedSourceEntry(
            destinationParent.Descriptor,
            destinationName,
            destinationPath,
            sourceParent.Descriptor,
            sourceName,
            sourcePath,
            expectedSourceIdentity);
    }

    private bool VerifyMovedSourceEntry(
        int movedParentDescriptor,
        string movedName,
        string movedPath,
        int originalParentDescriptor,
        string originalName,
        string originalPath,
        string expectedSourceIdentity)
    {
        UnixFileMetadata moved;
        try
        {
            moved = ReadChildMetadata(
                movedParentDescriptor,
                movedName,
                movedPath,
                GetNoFollowFlag(_platform),
                _platform);
        }
        catch (IOException error)
        {
            throw new BoardMoveVerificationException(
                $"cannot verify moved entry {movedPath}: {error.Message}",
                error);
        }

        if (moved.IsDirectory
            && string.Equals(moved.Identity, expectedSourceIdentity, StringComparison.Ordinal))
        {
            return true;
        }

        var failureMessage = moved.IsDirectory
            ? $"cannot move {originalPath}: changed: expected identity {expectedSourceIdentity}, found {moved.Identity}"
            : $"cannot move {originalPath}: changed: expected a real directory";
        bool restored;
        try
        {
            restored = _rename.TryRenameAt(
                movedParentDescriptor,
                movedName,
                originalParentDescriptor,
                originalName,
                movedPath,
                originalPath);
        }
        catch (IOException error)
        {
            throw new IOException(
                $"{failureMessage}; failed to restore: {error.Message}; entry retained at {movedPath}",
                error);
        }

        if (!restored)
        {
            throw new IOException(
                $"{failureMessage}; failed to restore: destination {originalPath} is occupied; entry retained at {movedPath}");
        }

        throw new IOException(failureMessage);
    }

    private void DeleteDirectoryStream(int descriptor, string path, LockOpenFlags flags)
    {
        IntPtr stream = BoardInstallUnixNative.Host.FdOpenDir(descriptor);
        if (stream == IntPtr.Zero)
        {
            int error = Marshal.GetLastPInvokeError();
            CloseQuietly(descriptor);
            throw new IOException($"cannot read directory {path}: error {error}");
        }

        try
        {
            DeleteDirectoryEntries(stream, path, flags);
        }
        finally
        {
            _ = BoardInstallNativeCalls.CloseDir(stream);
        }
    }

    private void DeleteDirectoryEntries(IntPtr stream, string path, LockOpenFlags flags)
    {
        int directory = BoardInstallNativeCalls.DirFd(stream);
        while (true)
        {
            IntPtr entry = BoardInstallUnixNative.Host.ReadDir(stream);
            if (entry == IntPtr.Zero)
            {
                break;
            }

            int recordLength = Marshal.ReadInt16(entry, 16);
            var buffer = new byte[recordLength];
            Marshal.Copy(entry, buffer, 0, recordLength);
            var name = ParseDirentName(buffer, _platform);
            if (name is "." or "..")
            {
                continue;
            }

            DeleteEntry(directory, name, Path.Combine(path, name), flags);
        }
    }

    private int OpenBoundChildDirectory(
        int parentDescriptor,
        string name,
        string path,
        string operation,
        string expectedIdentity,
        LockOpenFlags flags)
    {
        int descriptor = BoardInstallNativeCalls.OpenAt(
            parentDescriptor,
            name,
            OpenReadOnly | flags.Directory | flags.NoFollow | flags.CloseOnExec,
            0);
        if (descriptor < 0)
        {
            int error = Marshal.GetLastPInvokeError();
            if (error == flags.Loop || error == NotDirectory)
            {
                throw new IOException(
                    $"cannot {operation} {path}: changed: expected a real directory");
            }

            throw new IOException($"cannot {operation} {path}: error {error}");
        }

        try
        {
            UnixFileMetadata metadata = ReadDescriptorMetadata(
                descriptor,
                _platform,
                RuntimeInformation.ProcessArchitecture);
            if (!metadata.IsDirectory
                || !string.Equals(metadata.Identity, expectedIdentity, StringComparison.Ordinal))
            {
                throw new IOException(
                    $"cannot {operation} {path}: changed: expected identity {expectedIdentity}, found {metadata.Identity}");
            }

            return descriptor;
        }
        catch
        {
            CloseQuietly(descriptor);
            throw;
        }
    }

    internal IDisposable? TryAcquireLock(string directory)
    {
        if (_platform == BoardInstallPlatform.Windows)
        {
            throw new IOException("directory locks are not supported on Windows");
        }

        var canonicalDirectory = Canonicalize(directory);
        UnixFileMetadata targetMetadata = ReadPathMetadata(
            canonicalDirectory,
            _platform,
            RuntimeInformation.ProcessArchitecture);
        if (!targetMetadata.IsDirectory)
        {
            throw new IOException($"directory {directory} is not a safe directory");
        }

        UnixFileMetadata lockRootMetadata = EnsureLockRoot(_lockRoot);
        var key = Convert.ToHexStringLower(
            SHA256.HashData(Encoding.UTF8.GetBytes(targetMetadata.Identity)));
        var fileName = key + ".lock";
        var path = Path.Combine(_lockRoot, fileName);
        LockOpenFlags flags = GetLockOpenFlags(_platform);
        using var directoryGuard = new DescriptorGuard(OpenLockDirectoryDescriptor(_lockRoot, flags));
        UnixFileMetadata openedRoot = ReadDescriptorMetadata(
            directoryGuard.Descriptor,
            _platform,
            RuntimeInformation.ProcessArchitecture);
        RequireSafeLockRoot(openedRoot, lockRootMetadata, _lockRoot);
        using var lockGuard = new DescriptorGuard(
            OpenLockFile(directoryGuard.Descriptor, fileName, path, flags));
        if (!TryLockDescriptor(lockGuard.Descriptor, flags, path))
        {
            return null;
        }

        return new LockLease(lockGuard.Detach(), directoryGuard.Detach());
    }

    private int OpenLockFile(
        int directoryDescriptor,
        string fileName,
        string path,
        LockOpenFlags flags)
    {
        int descriptor = BoardInstallNativeCalls.OpenAt(
            directoryDescriptor,
            fileName,
            OpenReadWrite | flags.NoFollow | flags.CloseOnExec,
            0);
        if (descriptor < 0)
        {
            int error = Marshal.GetLastPInvokeError();
            if (error == flags.Loop)
            {
                throw new IOException($"lock file {path} is not a safe lock file: symbolic link");
            }

            if (error != MissingEntry)
            {
                throw new IOException($"cannot open lock file {path}: error {error}");
            }

            descriptor = BoardInstallNativeCalls.OpenAt(
                directoryDescriptor,
                fileName,
                OpenReadWrite | flags.Create | flags.NoFollow | flags.CloseOnExec,
                LockFileMode);
            if (descriptor < 0)
            {
                throw new IOException(
                    $"cannot open lock file {path}: error {Marshal.GetLastPInvokeError()}");
            }

            SetLockFileMode(descriptor, path);
        }

        try
        {
            UnixFileMetadata metadata = ReadDescriptorMetadata(
                descriptor,
                _platform,
                RuntimeInformation.ProcessArchitecture);
            if (!IsSafeLockFile(metadata, _effectiveUid()))
            {
                throw new IOException($"lock file {path} is not a safe lock file");
            }

            return descriptor;
        }
        catch
        {
            CloseQuietly(descriptor);
            throw;
        }
    }

    internal static void SetLockFileMode(int descriptor, string path)
    {
        if (BoardInstallNativeCalls.Fchmod(descriptor, LockFileMode) != 0)
        {
            throw new IOException(
                $"cannot set lock file permissions {path}: error {Marshal.GetLastPInvokeError()}");
        }
    }

    internal static void SetFileMode(int descriptor, uint mode, string path)
    {
        if (BoardInstallNativeCalls.Fchmod(descriptor, mode) != 0)
        {
            throw new IOException(
                $"cannot set file mode {path}: error {Marshal.GetLastPInvokeError()}");
        }
    }

    internal static bool TryLockDescriptor(int descriptor, LockOpenFlags flags, string path)
    {
        int result = BoardInstallNativeCalls.Flock(
            descriptor,
            flags.LockExclusive | flags.LockNonBlocking);
        int error = result == 0 ? 0 : Marshal.GetLastPInvokeError();
        return FlockSucceeded(result, error, flags, path);
    }

    public IDisposable AcquireLock(string canonicalDestination)
    {
        while (true)
        {
            IDisposable? lease = TryAcquireLock(canonicalDestination);
            if (lease is not null)
            {
                return lease;
            }

            Thread.Sleep(LockRetryMilliseconds);
        }
    }

    private bool EntryExists(string path) =>
        DirectoryExists(path) || FileExists(path) || IsSymbolicLink(path);

    private UnixFileMetadata EnsureLockRoot(string root)
    {
        if (IsSymbolicLink(root) || FileExists(root))
        {
            throw new IOException($"lock directory {root} is not a safe directory");
        }

        if (!DirectoryExists(root))
        {
            CreatePrivateDirectory(root);
        }

        UnixFileMetadata metadata = ReadPathMetadata(
            root,
            _platform,
            RuntimeInformation.ProcessArchitecture);
        if (!IsSafeLockRootMetadata(metadata, _effectiveUid()))
        {
            throw new IOException($"lock directory {root} is not a safe directory");
        }

        return metadata;
    }

    private static void CloseQuietly(int descriptor) => _ = BoardInstallNativeCalls.Close(descriptor);

    private sealed class LockLease(int lockDescriptor, int directoryDescriptor) : IDisposable
    {
        private int _lockDescriptor = lockDescriptor;
        private int _directoryDescriptor = directoryDescriptor;

        public void Dispose()
        {
            CloseQuietly(Interlocked.Exchange(ref _lockDescriptor, -1));
            CloseQuietly(Interlocked.Exchange(ref _directoryDescriptor, -1));
        }
    }

    private sealed class DescriptorGuard(int descriptor) : IDisposable
    {
        private int _descriptor = descriptor;

        public int Descriptor => _descriptor;

        public int Detach() => Interlocked.Exchange(ref _descriptor, -1);

        public void Dispose() => CloseQuietly(Interlocked.Exchange(ref _descriptor, -1));
    }
}

internal sealed partial class BoardAppBundle(
    string repoRoot,
    BoardCommandRunner commands,
    TextWriter output,
    bool isMacOs,
    IBoardProbe probe,
    IBoardInstallFileSystem files,
    string? hostRid = null,
    string defaultInstallDirectory = BoardAppBundle.DefaultInstallDirectory)
{
    internal const string AppBundleName = "BoardPrototype.app";
    internal const string BundleIdentifier = "dev.ocfleet.board";
    internal const string IconFileName = "AppIcon.icns";
    internal const string DefaultInstallDirectory = "/Applications";

    private const string SolutionPath = "apps/board-prototype/BoardPrototype.slnx";
    private const string AppProjectPath = "apps/board-prototype/BoardPrototype.Avalonia/BoardPrototype.Avalonia.csproj";
    private const string IconSourcePath = "apps/board-prototype/BoardPrototype.Avalonia/macos/AppIcon.icns";

    private readonly string _hostRid = hostRid ?? BoardMeasure.HostRid();
    private readonly string _defaultInstallDirectory = defaultInstallDirectory;

    private sealed record BoardBuildBinding(
        string Path,
        string ParentPath,
        string ParentIdentity,
        string DirectoryIdentity);

    private sealed record BoardInstallBinding(
        string Path,
        string ParentPath,
        string ParentIdentity,
        string? ExistingIdentity,
        string Location);

    private sealed record BoardBackupState(
        string Transaction,
        string TransactionIdentity,
        string Backup);

    private sealed record BoardBundleBinding(
        BoardBuildBinding Build,
        string Path,
        string BundleIdentity,
        string ContentsPath,
        string ContentsIdentity,
        string MacOSPath,
        string MacOSIdentity,
        string ResourcesPath,
        string ResourcesIdentity);

    [GeneratedRegex(@"^[0-9]+\.[0-9]+\.[0-9]+$", RegexOptions.CultureInvariant)]
    private static partial Regex NumericVersionPattern();

    [GeneratedRegex(@"^[+-]?(0x[0-9A-Fa-f]+|[0-9]+)$", RegexOptions.CultureInvariant)]
    private static partial Regex PlistIntegerPattern();

    [GeneratedRegex(@"^[+-]?([0-9]+(\.[0-9]*)?|\.[0-9]+)([eE][+-]?[0-9]+)?$", RegexOptions.CultureInvariant)]
    private static partial Regex PlistRealPattern();

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}Z$", RegexOptions.CultureInvariant)]
    private static partial Regex PlistDatePattern();

    [GeneratedRegex(@"^\d+\)\s+(?<hash>[0-9A-Fa-f]{40})\s+""(?<name>.+)""$", RegexOptions.CultureInvariant)]
    private static partial Regex IdentityLinePattern();

    [GeneratedRegex(@"(?:^|,\s*)OU=(?<team>[^,]+)", RegexOptions.CultureInvariant)]
    private static partial Regex CertificateTeamPattern();

    [GeneratedRegex(
        @"SHA-1 hash:\s*(?<hash>[0-9A-Fa-f]{40})\s*\r?\n-----BEGIN CERTIFICATE-----\r?\n(?<body>.*?)-----END CERTIFICATE-----",
        RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex CertificateBlockPattern();

    public int Run(BoardAppOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var root = ValidateRoot(options.Root);
        if (!isMacOs)
        {
            throw new BoardException("board app packaging is supported only on macOS");
        }

        var buildDirectory = PrivateBuildDirectory();
        var buildParent = Path.GetDirectoryName(buildDirectory)!;
        var buildParentIdentity = IdentifyPath(buildParent, "build parent directory");
        var buildLocation = IdentifyPath(buildDirectory, "build directory");
        string? installDirectory = null;
        BoardInstallBinding? installBinding = null;
        if (options.Install)
        {
            installDirectory = ResolveInstallDirectory(options.InstallDirectory);
            installBinding = PrepareInstallDestination(buildDirectory, buildLocation, installDirectory);
        }

        BoardBuildBinding buildBinding = PrepareBuildDirectory(
            buildDirectory,
            buildParent,
            buildParentIdentity,
            buildLocation);
        SigningIdentity identity = ResolveIdentity(options.Identity);
        BoardAppVersion version = ReadDefaultVersion();
        var bundlePath = Path.Combine(buildDirectory, AppBundleName);
        BoardBundleBinding bundle = BuildBundle(bundlePath, root, version, identity, buildBinding);
        if (options.Install)
        {
            var installedPath = Install(bundle, installDirectory!, installBinding!, identity);
            output.WriteLine($"installed {AppBundleName} at {installedPath}");
        }

        output.WriteLine($"built {AppBundleName} at {bundlePath}");
        return 0;
    }

    private string PrivateBuildDirectory() =>
        Path.GetFullPath(
            Path.Combine(
                repoRoot,
                "artifacts",
                "board-app",
                "build-" + Guid.NewGuid().ToString("N")));

    private BoardBuildBinding PrepareBuildDirectory(
        string buildDirectory,
        string parent,
        string parentIdentity,
        string buildLocation)
    {
        var directoryIdentity = EnsureDirectory(
            buildDirectory,
            "build directory",
            privateLeaf: true,
            expectedLocation: buildLocation);
        RequireCreatedPathLocation(parent, parentIdentity, "build parent directory");
        var actualParentIdentity = IdentifyPath(parent, "build parent directory");
        return new BoardBuildBinding(buildDirectory, parent, actualParentIdentity, directoryIdentity);
    }

    private string EnsureDirectory(
        string path,
        string description,
        bool privateLeaf,
        string expectedLocation)
    {
        if (files.IsSymbolicLink(path))
        {
            throw new BoardException($"refusing to use symbolic link {description} {path}");
        }

        RequirePathIdentity(path, expectedLocation, description);
        var (chain, tail) = SplitLocation(expectedLocation);
        var ancestorIdentity = chain[(chain.LastIndexOf('/') + 1)..];
        var currentPath = path;
        for (var index = 0; index < tail.Length; index++)
        {
            currentPath = ParentPathOrSelf(currentPath);
        }

        var actualAncestor = RequireIdentity(currentPath, description);
        if (!string.Equals(actualAncestor, ancestorIdentity, StringComparison.Ordinal))
        {
            throw new BoardException(
                $"{description} at {path} changed: expected identity {ancestorIdentity}, found {actualAncestor}");
        }

        var expectedParentIdentity = actualAncestor;
        for (var index = 0; index < tail.Length; index++)
        {
            var childPath = Path.Combine(currentPath, tail[index]);
            var isLeaf = index == tail.Length - 1;
            try
            {
                if (privateLeaf && isLeaf)
                {
                    expectedParentIdentity = files.CreatePrivateDirectory(childPath, expectedParentIdentity);
                }
                else
                {
                    expectedParentIdentity = files.CreateDirectory(childPath, expectedParentIdentity);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                throw new BoardException($"cannot create {description} {path}: {error.Message}");
            }

            if (files.IsSymbolicLink(childPath))
            {
                throw new BoardException($"refusing to use symbolic link {description} {childPath}");
            }

            currentPath = childPath;
        }

        if (!files.DirectoryExists(path))
        {
            throw new BoardException($"cannot create {description} {path}: path is not a directory");
        }

        return expectedParentIdentity;
    }

    private BoardInstallBinding PrepareInstallDestination(
        string buildDirectory,
        string buildLocation,
        string installDirectory)
    {
        if (files.IsSymbolicLink(installDirectory))
        {
            throw new BoardException($"refusing to install into symbolic link {installDirectory}");
        }

        string canonicalInstall;
        try
        {
            canonicalInstall = files.Canonicalize(installDirectory);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new BoardException($"cannot resolve install directory {installDirectory}: {error.Message}");
        }

        string canonicalBuild;
        try
        {
            canonicalBuild = files.Canonicalize(buildDirectory);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new BoardException($"cannot resolve build directory {buildDirectory}: {error.Message}");
        }

        ValidateSafePath(canonicalInstall, "install directory");
        ValidateSafePath(canonicalBuild, "build directory");
        var installIdentity = IdentifyPath(canonicalInstall, "install directory");
        if (PathIdentitiesOverlap(buildLocation, installIdentity))
        {
            throw new BoardException(
                $"board app build output {canonicalBuild} overlaps install directory {canonicalInstall}");
        }

        var parent = ParentPathOrSelf(canonicalInstall);
        var parentIdentity = IdentifyPath(parent, "install parent directory");
        string? existingIdentity = null;
        if (files.DirectoryExists(canonicalInstall))
        {
            existingIdentity = RequireIdentity(canonicalInstall, "install directory");
        }

        return new BoardInstallBinding(
            canonicalInstall,
            parent,
            parentIdentity,
            existingIdentity,
            installIdentity);
    }

    internal static string ParentPathOrSelf(string path) => Path.GetDirectoryName(path) ?? path;

    private void ValidateSafePath(string canonicalPath, string description)
    {
        if (files.IsSymbolicLink(canonicalPath))
        {
            throw new BoardException($"refusing to use symbolic link {description} {canonicalPath}");
        }
    }

    private string IdentifyPath(string path, string description)
    {
        try
        {
            return files.GetPathIdentity(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new BoardException($"cannot identify {description} {path}: {error.Message}");
        }
    }

    private void RequirePathIdentity(string path, string expected, string description)
    {
        var actual = IdentifyPath(path, description);
        if (!string.Equals(actual, expected, StringComparison.Ordinal))
        {
            throw new BoardException(
                $"{description} at {path} changed: expected identity {expected}, found {actual}");
        }
    }

    private void RequireCreatedPathLocation(string path, string expectedLocation, string description)
    {
        var (expectedChain, tail) = SplitLocation(expectedLocation);
        if (tail.Length == 0)
        {
            RequirePathIdentity(path, expectedLocation, description);
            return;
        }

        var ancestor = path;
        for (var index = 0; index < tail.Length; index++)
        {
            ancestor = ParentPathOrSelf(ancestor);
        }

        var actualLocation = IdentifyPath(ancestor, description);
        var actualChain = actualLocation[..actualLocation.IndexOf('|', StringComparison.Ordinal)];
        if (!string.Equals(actualChain, expectedChain, StringComparison.Ordinal))
        {
            throw new BoardException(
                $"{description} at {path} changed: expected identity {expectedChain}, found {actualChain}");
        }

        var current = path;
        for (var index = 0; index < tail.Length; index++)
        {
            if (files.IsSymbolicLink(current))
            {
                throw new BoardException(
                    $"{description} at {path} changed: symbolic link at {current}");
            }

            current = ParentPathOrSelf(current);
        }
    }

    internal static bool PathIdentitiesOverlap(string first, string second)
    {
        string[] firstParts = SplitLocationParts(first);
        string[] secondParts = SplitLocationParts(second);
        return IsComponentPrefix(firstParts, secondParts) || IsComponentPrefix(secondParts, firstParts);
    }

    private static string[] SplitLocationParts(string location)
    {
        var (chain, tail) = SplitLocation(location);
        return [.. chain.Split('/'), .. tail];
    }

    private static (string Chain, string[] Tail) SplitLocation(string location)
    {
        var separator = location.IndexOf('|', StringComparison.Ordinal);
        return (location[..separator], SplitIdentityTail(location[(separator + 1)..]));
    }

    private static string[] SplitIdentityTail(string tail) =>
        tail.Length == 0 ? [] : tail.Split('/');

    private static bool IsComponentPrefix(string[] candidate, string[] path)
    {
        if (candidate.Length > path.Length)
        {
            return false;
        }

        for (var index = 0; index < candidate.Length; index++)
        {
            if (!string.Equals(candidate[index], path[index], StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    internal static string ValidateNumericVersion(string version)
    {
        if (!NumericVersionPattern().IsMatch(version))
        {
            throw new BoardException($"invalid board app version '{version}'");
        }

        return version;
    }

    internal static string CreateInfoPlist(BoardAppVersion version) =>
        $$"""
          <?xml version="1.0" encoding="UTF-8"?>
          <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
          <plist version="1.0">
          <dict>
              <key>CFBundleDevelopmentRegion</key>
              <string>en</string>
              <key>CFBundleDisplayName</key>
              <string>Fleet Board</string>
              <key>CFBundleExecutable</key>
              <string>BoardPrototype</string>
              <key>CFBundleIconFile</key>
              <string>AppIcon</string>
              <key>CFBundleIdentifier</key>
              <string>{{BundleIdentifier}}</string>
              <key>CFBundleInfoDictionaryVersion</key>
              <string>6.0</string>
              <key>CFBundleName</key>
              <string>BoardPrototype</string>
              <key>CFBundlePackageType</key>
              <string>APPL</string>
              <key>CFBundleShortVersionString</key>
              <string>{{version.Numeric}}</string>
              <key>CFBundleVersion</key>
              <string>{{version.Numeric}}</string>
              <key>LSMinimumSystemVersion</key>
              <string>12.0</string>
              <key>NSHighResolutionCapable</key>
              <true/>
              <key>board-version</key>
              <string>{{version.Full}}</string>
          </dict>
          </plist>
          """;

    internal static bool IsValidIconHeader(ReadOnlySpan<byte> data)
    {
        if (!HasIconMagic(data))
        {
            return false;
        }

        var declaredLength = BinaryPrimitives.ReadUInt32BigEndian(data[4..8]);
        return declaredLength == (uint)data.Length && HasValidIconChunks(data);
    }

    private static bool HasIconMagic(ReadOnlySpan<byte> data) =>
        data.Length >= 8
        && data[0] == (byte)'i'
        && data[1] == (byte)'c'
        && data[2] == (byte)'n'
        && data[3] == (byte)'s';

    private static bool HasValidIconChunks(ReadOnlySpan<byte> data)
    {
        var offset = 8;
        while (offset < data.Length)
        {
            var remaining = data.Length - offset;
            if (remaining < 8)
            {
                return false;
            }

            var chunkLength = BinaryPrimitives.ReadUInt32BigEndian(data[(offset + 4)..(offset + 8)]);
            if (chunkLength < 8 || chunkLength > (uint)remaining)
            {
                return false;
            }

            offset += (int)chunkLength;
        }

        return true;
    }

    internal static IReadOnlyList<SigningIdentity> ParseDevelopmentIdentities(string output)
    {
        var matches = new List<SigningIdentity>();
        foreach (var line in output.Split(
                     '\n',
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            Match match = IdentityLinePattern().Match(line);
            if (!match.Success)
            {
                continue;
            }

            var name = match.Groups["name"].Value;
            if (!name.StartsWith("Apple Development", StringComparison.Ordinal))
            {
                continue;
            }

            matches.Add(new SigningIdentity(match.Groups["hash"].Value, name, string.Empty));
        }

        return matches;
    }

    internal static string? ReadHeaderValue(string output, string name)
    {
        var prefix = name + "=";
        foreach (var line in output.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith(prefix, StringComparison.Ordinal))
            {
                return trimmed[prefix.Length..];
            }
        }

        return null;
    }

    internal void SignBundle(string bundlePath, string macos, SigningIdentity identity)
    {
        var nested = files.EnumerateFiles(macos)
            .Select(path => (Path: path, Relative: Path.GetRelativePath(macos, path)))
            .Where(item => !string.Equals(item.Relative, "BoardPrototype", StringComparison.Ordinal))
            .OrderBy(item => item.Relative, StringComparer.Ordinal)
            .ToArray();
        foreach (var item in nested)
        {
            commands.Run(
                ["codesign", "--force", "--sign", identity.Hash, item.Path],
                repoRoot,
                label: $"sign {item.Relative}");
        }

        commands.Run(
            ["codesign", "--force", "--sign", identity.Hash, bundlePath],
            repoRoot,
            label: "sign board app bundle");
    }

    internal void VerifySignature(string bundlePath, SigningIdentity identity)
    {
        commands.Run(
            ["codesign", "--verify", "--deep", "--strict", bundlePath],
            repoRoot,
            label: "verify board app signature");
        ProcessResult details = commands.Run(
            ["codesign", "-d", "--verbose=4", bundlePath],
            repoRoot,
            label: "inspect board app signature");
        var text = $"{details.StdOut}\n{details.StdErr}";
        var authority = ReadHeaderValue(text, "Authority");
        if (!string.Equals(authority, identity.Name, StringComparison.Ordinal))
        {
            throw new BoardException(
                $"board app signature authority '{authority ?? "<missing>"}' does not match selected identity '{identity.Name}'");
        }

        var team = ReadHeaderValue(text, "TeamIdentifier");
        if (!string.Equals(team, identity.Team, StringComparison.Ordinal))
        {
            throw new BoardException(
                $"board app signature team '{team ?? "<missing>"}' does not match selected identity team '{identity.Team}'");
        }
    }

    internal void SignAndVerifyBundle(string bundlePath, string macos, SigningIdentity identity)
    {
        SignBundle(bundlePath, macos, identity);
        VerifySignature(bundlePath, identity);
    }

    private string ValidateRoot(string? root)
    {
        if (string.IsNullOrWhiteSpace(root))
        {
            throw new BoardException("board app --root must not be blank");
        }

        var trimmed = root.Trim();
        if (!Path.IsPathFullyQualified(trimmed))
        {
            throw new BoardException("board app --root must be an absolute path");
        }

        if (!files.DirectoryExists(trimmed))
        {
            throw new BoardException($"board app --root directory does not exist: {trimmed}");
        }

        var fullPath = Path.GetFullPath(trimmed);
        if (!probe.HasBoard(fullPath))
        {
            throw new BoardException($"board app --root is not an initialized fleet board: {fullPath}");
        }

        return fullPath;
    }

    private BoardAppVersion ReadDefaultVersion()
    {
        var packagePath = Path.Combine(repoRoot, "plugin", "package.json");
        string packageVersion;
        try
        {
            using JsonDocument document = JsonDocument.Parse(files.ReadAllText(packagePath));
            if (!document.RootElement.TryGetProperty("version", out JsonElement versionElement)
                || versionElement.ValueKind != JsonValueKind.String)
            {
                throw new BoardException($"{packagePath} must declare a string version");
            }

            packageVersion = ValidateNumericVersion(versionElement.GetString()!);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            throw new BoardException($"cannot read {packagePath}: {error.Message}");
        }

        ProcessResult commit = commands.Run(
            ["git", "rev-parse", "HEAD"],
            repoRoot,
            label: "read git commit hash");
        var hash = commit.StdOut.Trim();
        if (hash.Length == 0)
        {
            throw new BoardException("git rev-parse HEAD returned an empty commit hash");
        }

        return new BoardAppVersion(packageVersion, $"{packageVersion}+{hash}");
    }

    internal SigningIdentity ResolveIdentity(string? identity)
    {
        string? selector = null;
        if (identity is not null)
        {
            selector = identity.Trim();
            if (selector.Length == 0)
            {
                throw new BoardException("board app --identity must not be blank");
            }

            if (selector == "-")
            {
                throw new BoardException("board app refuses ad-hoc signing identity '-'");
            }
        }

        ProcessResult result = commands.Run(
            ["security", "find-identity", "-v", "-p", "codesigning"],
            repoRoot,
            label: "find signing identity");
        IReadOnlyList<SigningIdentity> matches = ParseDevelopmentIdentities(result.StdOut);
        SigningIdentity selected = selector is null ? SelectSoleIdentity(matches) : SelectIdentity(matches, selector);
        var team = ReadCertificateTeam(selected);
        if (team.Length == 0)
        {
            throw new BoardException(
                $"Apple Development signing identity '{selected.Name}' does not report a team identifier");
        }

        return selected with { Team = team };
    }

    private string ReadCertificateTeam(SigningIdentity identity)
    {
        ProcessResult result = commands.Run(
            ["security", "find-certificate", "-Z", "-a", "-c", identity.Name, "-p"],
            repoRoot,
            label: "read signing certificate");
        string pem = SelectCertificatePem(result.StdOut, identity.Hash, identity.Name);
        X509Certificate2 certificate;
        try
        {
            certificate = X509Certificate2.CreateFromPem(pem);
        }
        catch (CryptographicException error)
        {
            throw new BoardException(
                $"cannot parse signing certificate for '{identity.Name}': {error.Message}");
        }

        using (certificate)
        {
            Match match = CertificateTeamPattern().Match(certificate.Subject);
            return match.Success ? match.Groups["team"].Value : string.Empty;
        }
    }

    internal static string SelectCertificatePem(string output, string hash, string name)
    {
        Match[] matches = CertificateBlockPattern().Matches(output)
            .Where(match => string.Equals(
                match.Groups["hash"].Value,
                hash,
                StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (matches.Length == 0)
        {
            throw new BoardException(
                $"signing certificate for '{name}' with hash {hash} was not found");
        }

        if (matches.Length > 1)
        {
            throw new BoardException(
                $"signing certificate for '{name}' with hash {hash} is ambiguous");
        }

        return $"-----BEGIN CERTIFICATE-----\n{matches[0].Groups["body"].Value}-----END CERTIFICATE-----\n";
    }

    private static SigningIdentity SelectSoleIdentity(IReadOnlyList<SigningIdentity> matches)
    {
        if (matches.Count == 0)
        {
            throw new BoardException("no Apple Development signing identity is installed");
        }

        if (matches.Count > 1)
        {
            throw new BoardException("multiple Apple Development signing identities are installed; pass --identity");
        }

        return matches[0];
    }

    private static SigningIdentity SelectIdentity(IReadOnlyList<SigningIdentity> matches, string selector)
    {
        SigningIdentity[] selected = matches
            .Where(identity => string.Equals(identity.Hash, selector, StringComparison.OrdinalIgnoreCase)
                || string.Equals(identity.Name, selector, StringComparison.Ordinal))
            .ToArray();
        if (selected.Length == 0)
        {
            throw new BoardException($"Apple Development signing identity '{selector}' is not installed");
        }

        if (selected.Length > 1)
        {
            throw new BoardException($"Apple Development signing identity '{selector}' is ambiguous");
        }

        return selected[0];
    }

    private BoardBundleBinding BuildBundle(
        string bundlePath,
        string root,
        BoardAppVersion version,
        SigningIdentity identity,
        BoardBuildBinding binding)
    {
        VerifyBuildBinding(binding);

        var contents = Path.Combine(bundlePath, "Contents");
        var macos = Path.Combine(contents, "MacOS");
        var resources = Path.Combine(contents, "Resources");
        var bundleIdentity = CreateBoundDirectory(bundlePath, binding.DirectoryIdentity, "app bundle", false);
        var contentsIdentity = CreateBoundDirectory(contents, bundleIdentity, "bundle contents", false);
        var macosIdentity = CreateBoundDirectory(macos, contentsIdentity, "bundle MacOS directory", false);
        var resourcesIdentity = CreateBoundDirectory(resources, contentsIdentity, "bundle Resources directory", false);
        var bundle = new BoardBundleBinding(
            binding,
            bundlePath,
            bundleIdentity,
            contents,
            contentsIdentity,
            macos,
            macosIdentity,
            resources,
            resourcesIdentity);

        var scratch = Path.Combine(binding.Path, ".publish-" + Guid.NewGuid().ToString("N"));
        var scratchIdentity = CreateBoundDirectory(scratch, binding.DirectoryIdentity, "publish scratch", true);
        Publish(scratch);
        VerifyBuildBinding(binding);
        EnsureIdentity(scratch, scratchIdentity, "publish scratch");
        if (!files.FileExists(Path.Combine(scratch, "BoardPrototype")))
        {
            throw new BoardException("board app publish did not produce Contents/MacOS/BoardPrototype");
        }

        ImportPublishedFiles(scratch, scratchIdentity, bundle);
        VerifyBundleBinding(bundle);
        RemovePublishScratch(binding, scratch, scratchIdentity);

        WriteBundleMetadata(bundle, root, version);
        VerifyBundleBinding(bundle);
        SignAndVerifyBundle(bundlePath, macos, identity);
        return bundle;
    }

    private string CreateBoundDirectory(
        string path,
        string parentIdentity,
        string description,
        bool privateDirectory)
    {
        try
        {
            return privateDirectory
                ? files.CreatePrivateDirectory(path, parentIdentity)
                : files.CreateDirectory(path, parentIdentity);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new BoardException($"cannot create {description} {path}: {error.Message}");
        }
    }

    private void ImportPublishedFiles(
        string scratch,
        string scratchIdentity,
        BoardBundleBinding bundle)
    {
        var directoryIdentities = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [bundle.MacOSPath] = bundle.MacOSIdentity,
        };
        try
        {
            files.ReadImportFiles(
                scratch,
                scratchIdentity,
                (relative, contents, sourceMode) =>
                    ImportPublishedFile(relative, contents, sourceMode, bundle, directoryIdentities));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new BoardException($"cannot read published files from {scratch}: {error.Message}");
        }
    }

    private void ImportPublishedFile(
        string relative,
        byte[] contents,
        uint sourceMode,
        BoardBundleBinding bundle,
        Dictionary<string, string> directoryIdentities)
    {
        var destination = Path.Combine(bundle.MacOSPath, relative);
        var directory = Path.GetDirectoryName(destination)!;
        var pending = new Stack<string>();
        var ancestor = directory;
        while (!directoryIdentities.ContainsKey(ancestor))
        {
            pending.Push(ancestor);
            ancestor = Path.GetDirectoryName(ancestor)!;
        }

        var parentIdentity = directoryIdentities[ancestor];
        while (pending.Count > 0)
        {
            var path = pending.Pop();
            parentIdentity = CreateBoundDirectory(path, parentIdentity, "published directory", false);
            directoryIdentities[path] = parentIdentity;
        }

        var mode = SystemBoardInstallFileSystem.DefaultFileMode
            | (sourceMode & SystemBoardInstallFileSystem.ExecutableBits);
        WriteBoundFile(directory, directoryIdentities[directory], Path.GetFileName(destination), contents, mode);
    }

    private void WriteBoundFile(
        string directoryPath,
        string directoryIdentity,
        string fileName,
        byte[] contents,
        uint mode = SystemBoardInstallFileSystem.DefaultFileMode)
    {
        try
        {
            files.WriteFileInDirectory(directoryPath, directoryIdentity, fileName, contents, mode);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new BoardException($"cannot write {Path.Combine(directoryPath, fileName)}: {error.Message}");
        }
    }

    private void RemovePublishScratch(
        BoardBuildBinding binding,
        string scratch,
        string scratchIdentity)
    {
        try
        {
            files.DeleteDirectory(
                binding.Path,
                binding.DirectoryIdentity,
                Path.GetFileName(scratch),
                scratchIdentity);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new BoardException($"cannot remove publish scratch {scratch}: {error.Message}");
        }
    }

    private void WriteBundleMetadata(BoardBundleBinding bundle, string root, BoardAppVersion version)
    {
        var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        WriteBoundFile(
            bundle.ContentsPath,
            bundle.ContentsIdentity,
            "Info.plist",
            encoding.GetBytes(CreateInfoPlist(version)));
        CopyIcon(bundle.ResourcesPath, bundle.ResourcesIdentity);
        WriteBoundFile(
            bundle.ResourcesPath,
            bundle.ResourcesIdentity,
            "board-root",
            encoding.GetBytes(root + "\n"));
        WriteBoundFile(
            bundle.ResourcesPath,
            bundle.ResourcesIdentity,
            "board-version",
            encoding.GetBytes(version.Full + "\n"));
    }

    private void VerifyBuildBinding(BoardBuildBinding binding)
    {
        RequirePathIdentity(binding.ParentPath, binding.ParentIdentity, "build parent directory");
        EnsureIdentity(binding.Path, binding.DirectoryIdentity, "build directory");
    }

    private void VerifyBundleBinding(BoardBundleBinding binding)
    {
        VerifyBuildBinding(binding.Build);
        EnsureIdentity(binding.Path, binding.BundleIdentity, "app bundle");
        EnsureIdentity(binding.ContentsPath, binding.ContentsIdentity, "bundle contents");
        EnsureIdentity(binding.MacOSPath, binding.MacOSIdentity, "bundle MacOS directory");
        EnsureIdentity(binding.ResourcesPath, binding.ResourcesIdentity, "bundle Resources directory");
    }

    private void Publish(string macos)
    {
        var solution = Path.Combine(repoRoot, SolutionPath);
        var project = Path.Combine(repoRoot, AppProjectPath);
        commands.Run(
            ["dotnet", "restore", solution, "--locked-mode", "--nologo"],
            repoRoot,
            label: "restore board app solution");
        commands.Run(
            [
                "dotnet",
                "publish",
                project,
                "-c",
                "Release",
                "-r",
                _hostRid,
                "--self-contained",
                "true",
                "-o",
                macos,
                "--nologo",
                "-p:NuGetLockFilePath=obj/packages.lock.json",
                "-p:ContinuousIntegrationBuild=true",
                "-p:Deterministic=true",
            ],
            repoRoot,
            label: "publish board app");
    }

    private void CopyIcon(string resources, string resourcesIdentity)
    {
        var source = Path.Combine(repoRoot, IconSourcePath);
        byte[] icon;
        try
        {
            icon = files.ReadAllBytes(source);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new BoardException($"cannot read app icon {source}: {error.Message}");
        }

        if (!IsValidIconHeader(icon))
        {
            throw new BoardException($"app icon {source} is not a valid .icns file");
        }

        WriteBoundFile(resources, resourcesIdentity, IconFileName, icon);
    }

    private string Install(
        BoardBundleBinding bundle,
        string installDirectory,
        BoardInstallBinding binding,
        SigningIdentity identity)
    {
        var destinationIdentity = EnsureDirectory(
            installDirectory,
            "install directory",
            privateLeaf: false,
            expectedLocation: binding.Location);
        BoardInstallBinding bound = VerifyInstallDestination(binding, destinationIdentity);
        using IDisposable lease = AcquireInstallLock(bound.Path);
        return InstallLocked(bundle, bound, identity);
    }

    private BoardInstallBinding VerifyInstallDestination(
        BoardInstallBinding binding,
        string destinationIdentity)
    {
        RequireCreatedPathLocation(binding.ParentPath, binding.ParentIdentity, "install parent directory");
        var actualParentIdentity = IdentifyPath(binding.ParentPath, "install parent directory");
        string directoryIdentity;
        if (binding.ExistingIdentity is not null)
        {
            EnsureIdentity(binding.Path, binding.ExistingIdentity, "install directory");
            directoryIdentity = binding.ExistingIdentity;
        }
        else
        {
            EnsureIdentity(binding.Path, destinationIdentity, "install directory");
            directoryIdentity = destinationIdentity;
        }

        return new BoardInstallBinding(
            binding.Path,
            binding.ParentPath,
            actualParentIdentity,
            directoryIdentity,
            binding.Location);
    }

    private void VerifyInstallBinding(BoardInstallBinding binding)
    {
        RequirePathIdentity(binding.ParentPath, binding.ParentIdentity, "install parent directory");
        EnsureIdentity(binding.Path, binding.ExistingIdentity!, "install directory");
    }

    private IDisposable AcquireInstallLock(string canonicalDirectory)
    {
        try
        {
            return files.AcquireLock(canonicalDirectory);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new BoardException($"cannot lock install destination {canonicalDirectory}: {error.Message}");
        }
    }

    private string InstallLocked(
        BoardBundleBinding bundle,
        BoardInstallBinding binding,
        SigningIdentity identity)
    {
        VerifyInstallBinding(binding);
        VerifyBundleBinding(bundle);
        var directory = binding.Path;
        var target = Path.Combine(directory, AppBundleName);
        if (files.IsSymbolicLink(target))
        {
            throw new BoardException($"refusing to replace symbolic link {target}");
        }

        if (files.FileExists(target))
        {
            throw new BoardException($"refusing to replace non-bundle path {target}");
        }

        string? existingIdentity = null;
        if (files.DirectoryExists(target))
        {
            existingIdentity = BindExistingBundle(target);
        }

        var staging = Path.Combine(directory, $".{AppBundleName}.staging-{Guid.NewGuid():N}");
        string? stagingIdentity = null;
        try
        {
            VerifyBundleBinding(bundle);
            stagingIdentity = CreateStaging(staging, binding);
            VerifyBundleBinding(bundle);
            commands.Run(
                ["ditto", bundle.Path, staging],
                repoRoot,
                label: "copy board app to install staging");
            VerifySignature(staging, identity);
            VerifyBundleBinding(bundle);
            VerifyExactCopy(bundle.Path, staging);
            VerifyInstallBinding(binding);
            EnsureIdentity(staging, stagingIdentity, "install staging");
            if (existingIdentity is not null)
            {
                EnsureIdentity(target, existingIdentity, "existing bundle");
            }

            return Promote(staging, target, binding, stagingIdentity, existingIdentity);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            CleanupStagingAfterFailure(staging, stagingIdentity, binding, error);
            throw;
        }
    }

    private string BindExistingBundle(string target)
    {
        string before = RequireIdentity(target, "existing bundle");
        string identifier;
        try
        {
            identifier = ReadBundleIdentifier(target, before);
        }
        catch (BoardException)
        {
            string afterFailure = RequireIdentity(target, "existing bundle");
            if (!string.Equals(before, afterFailure, StringComparison.Ordinal))
            {
                throw new BoardException($"existing bundle at {target} changed while validating its identity");
            }

            throw;
        }

        string after = RequireIdentity(target, "existing bundle");
        if (!string.Equals(before, after, StringComparison.Ordinal))
        {
            throw new BoardException($"existing bundle at {target} changed while validating its identity");
        }

        if (!string.Equals(identifier, BundleIdentifier, StringComparison.Ordinal))
        {
            throw new BoardException(
                $"refusing to replace existing bundle at {target}: bundle identifier is not {BundleIdentifier}");
        }

        return after;
    }

    private string RequireIdentity(string path, string description)
    {
        try
        {
            return files.GetDirectoryIdentity(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new BoardException($"cannot identify {description} {path}: {error.Message}");
        }
    }

    private void EnsureIdentity(string path, string expected, string description)
    {
        var actual = RequireIdentity(path, description);
        if (!string.Equals(actual, expected, StringComparison.Ordinal))
        {
            throw new BoardException(
                $"{description} at {path} changed: expected identity {expected}, found {actual}");
        }
    }

    private string CreateStaging(string staging, BoardInstallBinding binding)
    {
        string createdIdentity;
        try
        {
            createdIdentity = files.CreatePrivateDirectory(staging, binding.ExistingIdentity!);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new BoardException($"cannot create install staging {staging}: {error.Message}");
        }

        VerifyInstallBinding(binding);
        if (files.IsSymbolicLink(staging))
        {
            throw new BoardException($"refusing to use symbolic link install staging {staging}");
        }

        EnsureIdentity(staging, createdIdentity, "install staging");
        return createdIdentity;
    }

    private void CleanupStagingAfterFailure(
        string staging,
        string? stagingIdentity,
        BoardInstallBinding binding,
        Exception failure)
    {
        if (!files.DirectoryExists(staging))
        {
            return;
        }

        if (stagingIdentity is null)
        {
            throw new BoardException(
                $"{failure.Message}; staging {staging} was not created by this install and was retained");
        }

        try
        {
            VerifyInstallBinding(binding);
            EnsureIdentity(staging, stagingIdentity, "install staging");
            files.DeleteDirectory(
                binding.Path,
                binding.ExistingIdentity!,
                Path.GetFileName(staging),
                stagingIdentity);
        }
        catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException or BoardException)
        {
            throw new BoardException(
                $"{failure.Message}; failed to remove staging {staging}: {cleanup.Message}");
        }
    }

    private void VerifyExactCopy(string source, string staging)
    {
        string[] sourceFiles = RelativeFiles(source);
        string[] stagedFiles = RelativeFiles(staging);
        if (!sourceFiles.SequenceEqual(stagedFiles, StringComparer.Ordinal))
        {
            throw new BoardException($"staged board app copy does not match {source}: file list differs");
        }

        foreach (var relative in sourceFiles)
        {
            var expected = files.ComputeFileHash(Path.Combine(source, relative));
            var actual = files.ComputeFileHash(Path.Combine(staging, relative));
            if (!string.Equals(expected, actual, StringComparison.Ordinal))
            {
                throw new BoardException($"staged board app copy does not match {source}: {relative} differs");
            }
        }
    }

    private string[] RelativeFiles(string directory) =>
        files.EnumerateFiles(directory)
            .Select(path => Path.GetRelativePath(directory, path))
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();

    private string Promote(
        string staging,
        string target,
        BoardInstallBinding binding,
        string stagingIdentity,
        string? existingIdentity)
    {
        BoardBackupState? backupState = null;
        if (existingIdentity is not null)
        {
            VerifyInstallBinding(binding);
            EnsureIdentity(target, existingIdentity, "existing bundle");
            backupState = MoveExistingToBackup(target, binding, existingIdentity);
        }

        bool promoted;
        try
        {
            VerifyInstallBinding(binding);
            EnsureIdentity(staging, stagingIdentity, "install staging");
            promoted = files.TryMoveDirectoryExclusive(
                binding.Path,
                binding.ExistingIdentity!,
                Path.GetFileName(staging),
                stagingIdentity,
                binding.Path,
                binding.ExistingIdentity!,
                AppBundleName);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            var failure = error as BoardException
                ?? new BoardException($"cannot replace {target}: {error.Message}");
            if (backupState is not null)
            {
                RestoreBackupAfterFailedPromotion(
                    failure,
                    target,
                    binding,
                    backupState,
                    existingIdentity!);
            }

            throw failure;
        }

        if (!promoted)
        {
            var collision = new BoardException($"cannot replace {target}: destination is occupied by another item");
            if (backupState is not null)
            {
                RestoreBackupAfterFailedPromotion(
                    collision,
                    target,
                    binding,
                    backupState,
                    existingIdentity!);
            }

            throw collision;
        }

        if (backupState is not null)
        {
            RemoveBackup(target, binding, backupState, existingIdentity!);
        }

        return target;
    }

    private BoardBackupState MoveExistingToBackup(
        string target,
        BoardInstallBinding binding,
        string existingIdentity)
    {
        var transaction = Path.Combine(
            binding.Path,
            $".{AppBundleName}.transaction-{Guid.NewGuid():N}");
        var transactionIdentity = CreateTransactionDirectory(transaction, binding);
        var backup = Path.Combine(transaction, AppBundleName);
        var state = new BoardBackupState(transaction, transactionIdentity, backup);
        var movedExisting = false;
        try
        {
            movedExisting = TryMoveToBackup(
                target,
                backup,
                binding,
                existingIdentity,
                transaction,
                transactionIdentity);
            try
            {
                VerifyInstallBinding(binding);
                EnsureIdentity(transaction, transactionIdentity, "transaction directory");
                EnsureIdentity(backup, existingIdentity, "backup");
                return state;
            }
            catch (Exception postMove) when (postMove is not OutOfMemoryException)
            {
                throw FailBackupVerification(
                    target,
                    binding,
                    state,
                    existingIdentity,
                    postMove.Message);
            }
        }
        catch (BoardMoveVerificationException verificationError)
        {
            throw FailBackupVerification(
                target,
                binding,
                state,
                existingIdentity,
                verificationError.Message);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (!movedExisting)
            {
                RemoveUnusedTransaction(transaction, transactionIdentity, binding, error);
            }

            throw;
        }
    }

    private BoardException FailBackupVerification(
        string target,
        BoardInstallBinding binding,
        BoardBackupState state,
        string existingIdentity,
        string detail)
    {
        var failure = new BoardException(
            $"cannot replace {target}: cannot verify backup after move: {detail}");
        RestoreBackupAfterFailedPromotion(
            failure,
            target,
            binding,
            state,
            existingIdentity);
        throw failure;
    }

    private void RemoveUnusedTransaction(
        string transaction,
        string transactionIdentity,
        BoardInstallBinding binding,
        Exception error)
    {
        try
        {
            DeleteTransactionDirectory(transaction, transactionIdentity, binding);
        }
        catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException or BoardException)
        {
            throw new BoardException(
                $"{error.Message}; failed to remove transaction directory {transaction}: {cleanup.Message}");
        }
    }

    private string CreateTransactionDirectory(string transaction, BoardInstallBinding binding)
    {
        string createdIdentity;
        try
        {
            createdIdentity = files.CreatePrivateDirectory(transaction, binding.ExistingIdentity!);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new BoardException($"cannot create install transaction {transaction}: {error.Message}");
        }

        VerifyInstallBinding(binding);
        if (files.IsSymbolicLink(transaction))
        {
            throw new BoardException($"refusing to use symbolic link install transaction {transaction}");
        }

        EnsureIdentity(transaction, createdIdentity, "install transaction");
        return createdIdentity;
    }

    private void DeleteTransactionDirectory(
        string transaction,
        string transactionIdentity,
        BoardInstallBinding binding)
    {
        VerifyInstallBinding(binding);
        EnsureIdentity(transaction, transactionIdentity, "transaction directory");
        files.DeleteEmptyDirectory(
            binding.Path,
            binding.ExistingIdentity!,
            Path.GetFileName(transaction),
            transactionIdentity);
    }

    private bool TryMoveToBackup(
        string target,
        string backup,
        BoardInstallBinding binding,
        string existingIdentity,
        string transaction,
        string transactionIdentity)
    {
        bool moved;
        try
        {
            VerifyInstallBinding(binding);
            EnsureIdentity(target, existingIdentity, "existing bundle");
            EnsureIdentity(transaction, transactionIdentity, "transaction directory");
            moved = files.TryMoveDirectoryExclusive(
                binding.Path,
                binding.ExistingIdentity!,
                AppBundleName,
                existingIdentity,
                transaction,
                transactionIdentity,
                AppBundleName);
        }
        catch (BoardMoveVerificationException)
        {
            throw;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            throw new BoardException($"cannot replace {target}: cannot move existing bundle to backup: {error.Message}");
        }

        if (!moved)
        {
            throw new BoardException($"cannot replace {target}: backup destination {backup} is occupied");
        }

        return true;
    }

    private void RemoveBackup(
        string target,
        BoardInstallBinding binding,
        BoardBackupState state,
        string existingIdentity)
    {
        try
        {
            VerifyInstallBinding(binding);
            EnsureIdentity(state.Transaction, state.TransactionIdentity, "transaction directory");
            EnsureIdentity(state.Backup, existingIdentity, "backup");
        }
        catch (BoardException error)
        {
            throw new BoardException($"installed {target} but {error.Message}; backup retained at {state.Backup}");
        }

        try
        {
            files.DeleteDirectory(
                state.Transaction,
                state.TransactionIdentity,
                AppBundleName,
                existingIdentity);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new BoardException($"installed {target} but cannot remove backup {state.Backup}: {error.Message}");
        }

        try
        {
            DeleteTransactionDirectory(state.Transaction, state.TransactionIdentity, binding);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or BoardException)
        {
            throw new BoardException(
                $"installed {target} but cannot remove transaction directory {state.Transaction}: {error.Message}");
        }
    }

    private void RestoreBackupAfterFailedPromotion(
        BoardException failure,
        string target,
        BoardInstallBinding binding,
        BoardBackupState state,
        string existingIdentity)
    {
        try
        {
            VerifyInstallBinding(binding);
            EnsureIdentity(state.Transaction, state.TransactionIdentity, "transaction directory");
            EnsureIdentity(state.Backup, existingIdentity, "backup");
        }
        catch (BoardException error)
        {
            throw new BoardException(
                $"{failure.Message}; {error.Message}; backup retained at {state.Backup}");
        }

        if (files.DirectoryExists(target) || files.FileExists(target) || files.IsSymbolicLink(target))
        {
            throw new BoardException(
                $"{failure.Message}; failed to restore the previous bundle: destination is occupied; backup retained at {state.Backup}");
        }

        bool restored;
        try
        {
            restored = files.TryMoveDirectoryExclusive(
                state.Transaction,
                state.TransactionIdentity,
                AppBundleName,
                existingIdentity,
                binding.Path,
                binding.ExistingIdentity!,
                AppBundleName);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            throw new BoardException(
                $"{failure.Message}; failed to restore the previous bundle: {error.Message}; backup retained at {state.Backup}");
        }

        if (!restored)
        {
            throw new BoardException(
                $"{failure.Message}; failed to restore the previous bundle: destination is occupied; backup retained at {state.Backup}");
        }

        try
        {
            DeleteTransactionDirectory(state.Transaction, state.TransactionIdentity, binding);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or BoardException)
        {
            throw new BoardException(
                $"{failure.Message}; restored the previous bundle but failed to remove transaction directory {state.Transaction}: {error.Message}");
        }
    }

    private string ReadBundleIdentifier(string bundlePath, string bundleIdentity)
    {
        var plistPath = Path.Combine(bundlePath, "Contents", "Info.plist");
        string contents;
        try
        {
            contents = files.ReadTextFileInSubdirectory(
                bundlePath,
                bundleIdentity,
                "Contents",
                "Info.plist");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new BoardException($"cannot read existing bundle Info.plist {plistPath}: {error.Message}");
        }

        return ExtractBundleIdentifier(plistPath, ParsePlist(plistPath, contents));
    }

    private static XDocument ParsePlist(string plistPath, string contents)
    {
        try
        {
            using var text = new StringReader(contents);
            using var reader = XmlReader.Create(
                text,
                new XmlReaderSettings
                {
                    DtdProcessing = DtdProcessing.Ignore,
                    XmlResolver = null,
                });
            return XDocument.Load(reader);
        }
        catch (XmlException error)
        {
            throw MalformedPlist(plistPath, error.Message);
        }
    }

    private static string ExtractBundleIdentifier(string plistPath, XDocument document)
    {
        XElement dictionary = RequirePlistDictionary(plistPath, document);
        var entries = new List<(string Key, XElement Value)>();
        ValidateDictionary(plistPath, dictionary, entries);
        foreach (var (key, value) in entries)
        {
            if (string.Equals(key, "CFBundleIdentifier", StringComparison.Ordinal))
            {
                return ReadIdentifier(plistPath, value);
            }
        }

        throw MalformedPlist(plistPath, "CFBundleIdentifier is missing");
    }

    private static XElement RequirePlistDictionary(string plistPath, XDocument document)
    {
        XElement root = document.Root!;
        if (!NameIs(root, "plist"))
        {
            throw MalformedPlist(plistPath, "root element must be plist");
        }

        EnsureNoSignificantText(plistPath, root, "plist");
        XElement[] children = root.Elements().ToArray();
        if (children.Length != 1 || !NameIs(children[0], "dict"))
        {
            throw MalformedPlist(plistPath, "plist must contain one dictionary");
        }

        return children[0];
    }

    private static void ValidateDictionary(
        string plistPath,
        XElement dictionary,
        List<(string Key, XElement Value)>? entries)
    {
        EnsureNoSignificantText(plistPath, dictionary, "dict");
        XElement[] children = dictionary.Elements().ToArray();
        if (children.Length % 2 != 0)
        {
            throw MalformedPlist(plistPath, "dictionary entries must be key/value pairs");
        }

        var keys = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < children.Length; index += 2)
        {
            XElement key = children[index];
            XElement value = children[index + 1];
            if (!NameIs(key, "key"))
            {
                throw MalformedPlist(plistPath, "dictionary entries must start with key");
            }

            EnsureNoChildElements(plistPath, key);
            var keyName = key.Value;
            if (!keys.Add(keyName))
            {
                throw MalformedPlist(plistPath, $"dictionary key '{keyName}' must be unique");
            }

            ValidatePlistValue(plistPath, value);
            entries?.Add((keyName, value));
        }
    }

    private static void ValidatePlistValue(string plistPath, XElement element)
    {
        if (!IsPlistValue(element))
        {
            throw MalformedPlist(plistPath, "dictionary value is not a plist value");
        }

        switch (element.Name.LocalName)
        {
            case "dict":
                ValidateDictionary(plistPath, element, entries: null);
                break;
            case "array":
                ValidatePlistArray(plistPath, element);
                break;
            case "true":
            case "false":
                EnsureNoChildElements(plistPath, element);
                EnsureNoSignificantText(plistPath, element, element.Name.LocalName);
                break;
            default:
                ValidatePlistScalar(plistPath, element);
                break;
        }
    }

    private static void ValidatePlistArray(string plistPath, XElement element)
    {
        EnsureNoSignificantText(plistPath, element, "array");
        foreach (XElement child in element.Elements())
        {
            ValidatePlistValue(plistPath, child);
        }
    }

    private static void ValidatePlistScalar(string plistPath, XElement element)
    {
        EnsureNoChildElements(plistPath, element);
        switch (element.Name.LocalName)
        {
            case "string":
                break;
            case "integer":
                if (!IsRepresentablePlistInteger(element.Value))
                {
                    throw MalformedPlist(plistPath, "integer value is invalid");
                }

                break;
            case "real":
                if (!PlistRealPattern().IsMatch(element.Value.Trim()))
                {
                    throw MalformedPlist(plistPath, "real value is invalid");
                }

                break;
            case "date":
                ValidatePlistDate(plistPath, element.Value.Trim());
                break;
            default:
                ValidatePlistData(plistPath, element.Value);
                break;
        }
    }

    private static bool IsRepresentablePlistInteger(string value)
    {
        var trimmed = value.Trim();
        if (!PlistIntegerPattern().IsMatch(trimmed))
        {
            return false;
        }

        var negative = trimmed.StartsWith('-');
        var unsigned = trimmed[0] is '+' or '-' ? trimmed[1..] : trimmed;
        if (unsigned.StartsWith("0x", StringComparison.Ordinal))
        {
            if (!ulong.TryParse(
                    unsigned[2..],
                    NumberStyles.AllowHexSpecifier,
                    CultureInfo.InvariantCulture,
                    out var magnitude))
            {
                return false;
            }

            return negative ? magnitude <= 0x8000000000000000UL : magnitude <= long.MaxValue;
        }

        return long.TryParse(
            trimmed,
            NumberStyles.AllowLeadingSign,
            CultureInfo.InvariantCulture,
            out _);
    }

    private static void ValidatePlistDate(string plistPath, string date)
    {
        if (!PlistDatePattern().IsMatch(date)
            || !DateTime.TryParseExact(
                date,
                "yyyy-MM-dd'T'HH:mm:ss'Z'",
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out _))
        {
            throw MalformedPlist(plistPath, "date value is invalid");
        }
    }

    private static void ValidatePlistData(string plistPath, string value)
    {
        var compact = string.Concat(value.Where(c => !char.IsWhiteSpace(c)));
        try
        {
            _ = Convert.FromBase64String(compact);
        }
        catch (FormatException)
        {
            throw MalformedPlist(plistPath, "data value is invalid");
        }
    }

    private static void EnsureNoSignificantText(string plistPath, XElement element, string description)
    {
        foreach (XNode node in element.Nodes())
        {
            if (node is XText text && !string.IsNullOrWhiteSpace(text.Value))
            {
                throw MalformedPlist(plistPath, $"{description} must not contain text");
            }
        }
    }

    private static void EnsureNoChildElements(string plistPath, XElement element)
    {
        if (element.Elements().Any())
        {
            throw MalformedPlist(
                plistPath,
                $"{element.Name.LocalName} must not contain child elements");
        }
    }

    private static string ReadIdentifier(string plistPath, XElement value)
    {
        if (!NameIs(value, "string"))
        {
            throw MalformedPlist(plistPath, "CFBundleIdentifier must be a string");
        }

        EnsureNoChildElements(plistPath, value);
        var identifier = value.Value;
        if (string.IsNullOrWhiteSpace(identifier))
        {
            throw MalformedPlist(plistPath, "CFBundleIdentifier must not be blank");
        }

        return identifier;
    }

    private static bool NameIs(XElement element, string name) =>
        element.Name == XName.Get(name);

    private static readonly HashSet<string> PlistValueNames = new(StringComparer.Ordinal)
    {
        "string",
        "integer",
        "real",
        "true",
        "false",
        "date",
        "data",
        "array",
        "dict",
    };

    private static bool IsPlistValue(XElement element) =>
        element.Name.Namespace == XNamespace.None
        && PlistValueNames.Contains(element.Name.LocalName);

    private static BoardException MalformedPlist(string path, string reason) =>
        new($"cannot read existing bundle Info.plist {path}: malformed plist: {reason}");

    private string ResolveInstallDirectory(string? installDirectory)
    {
        var directory = installDirectory ?? _defaultInstallDirectory;
        if (string.IsNullOrWhiteSpace(directory))
        {
            throw new BoardException("board app --install-dir must not be blank");
        }

        return Path.GetFullPath(directory.Trim());
    }
}
