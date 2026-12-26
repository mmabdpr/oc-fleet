using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace OcFleet.Core;

/// <summary>A file read from a task worktree, ready to become an attachment.</summary>
/// <param name="FileName">The file's base name, used when the caller supplies no name.</param>
/// <param name="Content">The file bytes.</param>
public sealed record AttachmentSource(string FileName, byte[] Content);

/// <summary>Why the attachment file system could not provide a source file.</summary>
public enum AttachmentOpenFailure
{
    /// <summary>The file, or one of its parent directories, does not exist.</summary>
    Missing,

    /// <summary>The path names a directory.</summary>
    Directory,

    /// <summary>The operating system confirmed a symbolic link loop.</summary>
    LinkLoop,

    /// <summary>Too many symbolic links were followed; a loop is likely but not confirmed.</summary>
    TooManyLinks,

    /// <summary>The path leaves the worktree, or containment could not be proven.</summary>
    Escapes,

    /// <summary>The entry is not a regular file.</summary>
    NotRegular,

    /// <summary>A link kept changing while it was being resolved.</summary>
    Changed,
}

/// <summary>
/// Raised by an <see cref="IAttachmentSourceFileSystem"/> for the confirmed failures
/// the resolver translates into stable error codes. Any other I/O failure
/// propagates unchanged.
/// </summary>
public sealed class AttachmentOpenException(AttachmentOpenFailure failure) : IOException(failure.ToString())
{
    public AttachmentOpenFailure Failure { get; } = failure;
}

/// <summary>A verified file inside the worktree, opened exactly once.</summary>
public interface IAttachmentSourceFile : IDisposable
{
    /// <summary>Base name of the file the path finally resolved to.</summary>
    string FileName { get; }

    /// <summary>Reads up to <paramref name="buffer"/>.Length bytes; returns 0 at end of file.</summary>
    int Read(Span<byte> buffer);
}

/// <summary>A held handle on the worktree directory; every open is made beneath it.</summary>
public interface IAttachmentRootAnchor : IDisposable
{
    /// <summary>
    /// Opens the file named by an absolute or root-relative path, confined to the
    /// anchored directory. Throws <see cref="AttachmentOpenException"/> for known failures.
    /// </summary>
    IAttachmentSourceFile OpenFile(string path);
}

/// <summary>Narrow read-only file system port used to resolve attachment sources.</summary>
public interface IAttachmentSourceFileSystem
{
    /// <summary>Acquires the trusted worktree directory and holds it until the anchor is disposed.</summary>
    IAttachmentRootAnchor Acquire(string worktreeRoot);
}

/// <summary>
/// Reads a file for attachment from inside a task worktree. The path may be
/// absolute or relative to the worktree. The file system port holds the worktree
/// directory open, resolves the path beneath it, and proves containment on the
/// open handle before any byte is read. At most one byte more than the size cap
/// is read, so file growth cannot bypass it.
/// </summary>
public sealed class AttachmentSourceResolver(IAttachmentSourceFileSystem files)
{
    private const int ChunkBytes = 81_920;

    public AttachmentSource Read(string worktreeRoot, string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new FleetException("attachment path is required", "invalid_attachment_path");
        }

        try
        {
            using IAttachmentRootAnchor anchor = files.Acquire(worktreeRoot);
            using IAttachmentSourceFile file = anchor.OpenFile(path);
            return new AttachmentSource(file.FileName, ReadBounded(file));
        }
        catch (AttachmentOpenException failure)
        {
            throw Translate(failure.Failure);
        }
    }

    private static byte[] ReadBounded(IAttachmentSourceFile file)
    {
        const long limit = AttachmentRules.MaxByteSize + 1L;
        using var content = new MemoryStream();
        var buffer = new byte[ChunkBytes];
        while (content.Length < limit)
        {
            var wanted = (int)Math.Min(buffer.Length, limit - content.Length);
            var read = file.Read(buffer.AsSpan(0, wanted));
            if (read == 0)
            {
                break;
            }

            content.Write(buffer, 0, read);
        }

        AttachmentRules.ValidateSize(content.Length);
        return content.ToArray();
    }

    private static FleetException Translate(AttachmentOpenFailure failure) => failure switch
    {
        AttachmentOpenFailure.Missing => new FleetException("attachment file does not exist", "attachment_source_missing"),
        AttachmentOpenFailure.Directory => Invalid("attachment path is a directory, not a file"),
        AttachmentOpenFailure.LinkLoop => Invalid("attachment path contains a symbolic link loop"),
        AttachmentOpenFailure.TooManyLinks => Invalid("attachment path follows too many symbolic links"),
        AttachmentOpenFailure.NotRegular => Invalid("attachment path is not a regular file"),
        AttachmentOpenFailure.Changed => Invalid("attachment path changed while it was being resolved"),
        _ => Invalid("attachment path must stay inside the task worktree"),
    };

    private static FleetException Invalid(string message) => new(message, "invalid_attachment_path");
}

/// <summary>Host platforms whose native error codes and handle locators differ.</summary>
public enum AttachmentPlatform
{
    Linux,
    MacOs,
    Windows,
}

/// <summary>Native error classification, keyed by platform because raw numbers collide.</summary>
internal static class NativeErrors
{
    internal const int NoEntry = 2;
    internal const int NotDirectory = 20;

    /// <summary>True when the code is the loop error of that platform: ELOOP (Linux 40, macOS 62) or ERROR_CANT_RESOLVE_FILENAME (Windows).</summary>
    internal static bool IsLinkLoop(AttachmentPlatform platform, int code) => platform switch
    {
        AttachmentPlatform.Linux => code == 40,
        AttachmentPlatform.MacOs => code == 62,
        _ => code is 1921 or unchecked((int)0x80070781),
    };
}

/// <summary>What opening one child of a held directory found.</summary>
internal enum ChildOutcome
{
    Opened,
    Link,
    Missing,
    NotDirectory,
    IsDirectory,
    NotRegular,
}

/// <summary>An open node (directory or file) with its live location and sequential reads.</summary>
internal interface IAnchorNode : IDisposable
{
    /// <summary>Canonical location of the open handle itself, queried now. Empty when unknown.</summary>
    string Location { get; }

    int Read(Span<byte> buffer);
}

internal readonly record struct ChildOpen(ChildOutcome Outcome, IAnchorNode? Node);

/// <summary>Platform operations the anchored walker is built on.</summary>
internal interface IAnchorOps
{
    StringComparison PathComparison { get; }

    /// <summary>Opens the trusted worktree directory, following links in its own path.</summary>
    IAnchorNode OpenRoot(string path);

    /// <summary>Opens one named child of a held directory without following a link.</summary>
    ChildOpen OpenChild(IAnchorNode directory, string name, bool wantDirectory);

    /// <summary>One lookup of a link's target text; null when the entry is not a link any more.</summary>
    string? ReadLink(IAnchorNode directory, string name);
}

/// <summary>Walks attachment paths beneath a held root and proves containment on the final handle.</summary>
internal sealed class AnchoredAttachmentFileSystem(IAnchorOps ops, int maxHops = 40, int maxChanges = 3) : IAttachmentSourceFileSystem
{
    public IAttachmentRootAnchor Acquire(string worktreeRoot) =>
        new Anchor(ops, ops.OpenRoot(worktreeRoot), Path.TrimEndingDirectorySeparator(Path.GetFullPath(worktreeRoot)), maxHops, maxChanges);

    private sealed class Anchor(IAnchorOps ops, IAnchorNode root, string givenRoot, int maxHops, int maxChanges) : IAttachmentRootAnchor
    {
        private static readonly char[] Separators = [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar];

        public IAttachmentSourceFile OpenFile(string path)
        {
            var pending = new LinkedList<string>(Split(Relative(path)));
            var held = new List<IAnchorNode> { root };
            var hops = 0;
            var changes = 0;
            try
            {
                while (pending.First is { } head)
                {
                    pending.RemoveFirst();
                    var name = head.Value;
                    if (name == ".")
                    {
                        continue;
                    }

                    if (name == "..")
                    {
                        Ascend(held);
                        continue;
                    }

                    var last = pending.Count == 0;
                    ChildOpen opened = ops.OpenChild(held[^1], name, wantDirectory: !last);
                    switch (opened.Outcome)
                    {
                        case ChildOutcome.Opened when !last:
                            held.Add(opened.Node!);
                            break;
                        case ChildOutcome.Opened:
                            return Verified(held[^1], opened.Node!, name);
                        case ChildOutcome.Link:
                            FollowLink(held, pending, name, ref hops, ref changes);
                            break;
                        default:
                            throw new AttachmentOpenException(Failure(opened.Outcome));
                    }
                }

                throw new AttachmentOpenException(AttachmentOpenFailure.Directory);
            }
            finally
            {
                ReleaseBelowRoot(held, 1);
            }
        }

        public void Dispose() => root.Dispose();

        private static AttachmentOpenFailure Failure(ChildOutcome outcome) => outcome switch
        {
            ChildOutcome.IsDirectory => AttachmentOpenFailure.Directory,
            ChildOutcome.NotRegular => AttachmentOpenFailure.NotRegular,
            _ => AttachmentOpenFailure.Missing,
        };

        private static void ReleaseBelowRoot(List<IAnchorNode> held, int keep)
        {
            for (var index = held.Count - 1; index >= keep; index--)
            {
                held[index].Dispose();
                held.RemoveAt(index);
            }
        }

        private static void Ascend(List<IAnchorNode> held)
        {
            if (held.Count == 1)
            {
                throw new AttachmentOpenException(AttachmentOpenFailure.Escapes);
            }

            ReleaseBelowRoot(held, held.Count - 1);
        }

        private static string[] Split(string path) => path.Split(Separators, StringSplitOptions.RemoveEmptyEntries);

        private void FollowLink(
            List<IAnchorNode> held,
            LinkedList<string> pending,
            string name,
            ref int hops,
            ref int changes)
        {
            if (++hops > maxHops)
            {
                throw new AttachmentOpenException(AttachmentOpenFailure.TooManyLinks);
            }

            Follow(held, pending, name, ref changes);
        }

        private void Follow(List<IAnchorNode> held, LinkedList<string> pending, string name, ref int changes)
        {
            var target = ops.ReadLink(held[^1], name);
            if (target is null)
            {
                if (++changes > maxChanges)
                {
                    throw new AttachmentOpenException(AttachmentOpenFailure.Changed);
                }

                pending.AddFirst(name);
                return;
            }

            var rooted = Path.IsPathRooted(target);
            if (rooted)
            {
                ReleaseBelowRoot(held, 1);
            }

            foreach (var part in Split(rooted ? Relative(target) : target).Reverse())
            {
                pending.AddFirst(part);
            }
        }

        /// <summary>Rebases an absolute path onto the anchor; a relative path is already beneath it.</summary>
        private string Relative(string path)
        {
            if (!Path.IsPathRooted(path))
            {
                return path;
            }

            foreach (var prefix in new[] { givenRoot, Path.TrimEndingDirectorySeparator(root.Location) })
            {
                if (prefix.Length > 0 && StripPrefix(path, prefix) is { } rest)
                {
                    return rest;
                }
            }

            throw new AttachmentOpenException(AttachmentOpenFailure.Escapes);
        }

        private string? StripPrefix(string path, string prefix) =>
            path.StartsWith(prefix, ops.PathComparison) && (path.Length == prefix.Length || Separators.Contains(path[prefix.Length]))
                ? path[prefix.Length..]
                : null;

        private bool IsBeneath(string location, string ancestor, bool allowEqual) =>
            ancestor.Length > 0
            && ((allowEqual && string.Equals(location, ancestor, ops.PathComparison))
                || location.StartsWith(Path.TrimEndingDirectorySeparator(ancestor) + Path.DirectorySeparatorChar, ops.PathComparison));

        private HeldFile Verified(IAnchorNode parent, IAnchorNode file, string name)
        {
            if (!IsBeneath(parent.Location, root.Location, allowEqual: true) || !IsBeneath(file.Location, parent.Location, allowEqual: false))
            {
                file.Dispose();
                throw new AttachmentOpenException(AttachmentOpenFailure.Escapes);
            }

            return new HeldFile(file, name);
        }
    }

    private sealed class HeldFile(IAnchorNode node, string name) : IAttachmentSourceFile
    {
        public string FileName { get; } = name;

        public int Read(Span<byte> buffer) => node.Read(buffer);

        public void Dispose() => node.Dispose();
    }
}

/// <summary>Reports the canonical location of an open file handle.</summary>
public interface IHandleLocator
{
    /// <summary>The handle's canonical path, or an empty string when this locator cannot tell.</summary>
    string Locate(SafeFileHandle handle);
}

/// <summary>Runs a native call with a ref-counted descriptor borrowed from a safe handle.</summary>
internal static class HandleReference
{
    internal static TResult WithDescriptor<TResult>(SafeFileHandle handle, Func<int, TResult> call)
    {
        SafeHandleMarshaller<SafeFileHandle>.ManagedToUnmanagedIn marshaller = default;
        marshaller.FromManaged(handle);
        try
        {
            return call((int)marshaller.ToUnmanaged());
        }
        finally
        {
            marshaller.Free();
        }
    }
}

/// <summary>Linux locator: reads the descriptor link under a proc-style directory.</summary>
public sealed class ProcFdHandleLocator(string descriptorDirectory) : IHandleLocator
{
    public string Locate(SafeFileHandle handle) =>
        HandleReference.WithDescriptor(
            handle,
            descriptor => new FileInfo(Path.Combine(
                descriptorDirectory,
                descriptor.ToString(System.Globalization.CultureInfo.InvariantCulture))).LinkTarget ?? string.Empty);
}

/// <summary>Native call shape of <c>proc_pidfdinfo</c>: pid, descriptor, flavor, buffer, size; returns the bytes written or a negative value.</summary>
public delegate int ProcPidFdInfo(int pid, int descriptor, int flavor, byte[] buffer, int size);

/// <summary>
/// macOS locator: asks libproc for the vnode path of the descriptor. A missing
/// library or entry point means another platform, so the location is unknown. A
/// result is accepted only when the call succeeded, covered the whole path field
/// and the path is NUL-terminated inside the bytes reported.
/// </summary>
public sealed class VnodePathHandleLocator(ProcPidFdInfo query) : IHandleLocator
{
    private const int VnodePathInfoFlavor = 2;
    private const int PathOffset = 176;
    private const int InfoBytes = PathOffset + 1024;

    public string Locate(SafeFileHandle handle)
    {
        var buffer = new byte[InfoBytes];
        int returned;
        try
        {
            returned = HandleReference.WithDescriptor(
                handle,
                descriptor => query(Environment.ProcessId, descriptor, VnodePathInfoFlavor, buffer, buffer.Length));
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return string.Empty;
        }

        Span<byte> field = buffer.AsSpan(PathOffset, Math.Max(0, Math.Min(returned, buffer.Length) - PathOffset));
        var end = field.IndexOf((byte)0);
        return end < 0 ? string.Empty : Encoding.UTF8.GetString(field[..end]);
    }
}

/// <summary>Native call shape of <c>GetFinalPathNameByHandleW</c>: handle, buffer, size in characters, flags; returns the length or 0.</summary>
public delegate int FinalPathQuery(SafeFileHandle handle, char[] buffer, int size, int flags);

/// <summary>Windows locator: the handle-derived final path, without the extended-length prefix.</summary>
public sealed class FinalPathHandleLocator(FinalPathQuery query) : IHandleLocator
{
    private const string ExtendedPrefix = @"\\?\";
    private const string ExtendedUncPrefix = @"\\?\UNC\";

    public string Locate(SafeFileHandle handle)
    {
        var buffer = new char[1024];
        var length = query(handle, buffer, buffer.Length, 0);
        if (length >= buffer.Length)
        {
            buffer = new char[length + 1];
            length = query(handle, buffer, buffer.Length, 0);
        }

        var path = length is > 0 && length < buffer.Length ? new string(buffer, 0, length) : string.Empty;
        if (path.StartsWith(ExtendedUncPrefix, StringComparison.Ordinal))
        {
            return @"\\" + path[ExtendedUncPrefix.Length..];
        }

        return path.StartsWith(ExtendedPrefix, StringComparison.Ordinal)
            ? path[ExtendedPrefix.Length..]
            : path;
    }
}

/// <summary>Native call shape of <c>CreateFileW</c>.</summary>
public delegate SafeFileHandle CreateFileCall(string path, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

/// <summary>Direct system imports; body-less declarations invoked through the delegate shapes above.</summary>
internal static partial class NativeCalls
{
    [LibraryImport("libproc", EntryPoint = "proc_pidfdinfo")]
    internal static partial int ProcPidFdInfo(
        int pid,
        int descriptor,
        int flavor,
        [Out] byte[] buffer,
        int size);

    [DllImport("libc", EntryPoint = "open", SetLastError = true, CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true)]
    internal static extern int Open(string path, int flags);

    [DllImport("libc", EntryPoint = "openat", SetLastError = true, CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true)]
    internal static extern int OpenAt(int directory, string name, int flags);

    [LibraryImport("kernel32", EntryPoint = "GetFinalPathNameByHandleW", StringMarshalling = StringMarshalling.Utf16)]
    internal static partial int GetFinalPathNameByHandle(
        SafeFileHandle handle,
        [Out] char[] buffer,
        int size,
        int flags);

    [LibraryImport("kernel32", EntryPoint = "CreateFileW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    internal static partial SafeFileHandle CreateFile(
        string path,
        uint access,
        uint share,
        IntPtr security,
        uint disposition,
        uint flags,
        IntPtr template);
}

/// <summary>An open handle with its live location, read sequentially at its own offset.</summary>
internal sealed class HandleNode : IAnchorNode
{
    private readonly IHandleLocator _locator;
    private long _offset;

    public HandleNode(SafeFileHandle handle, IHandleLocator locator)
    {
        Handle = handle;
        _locator = locator;
    }

    public HandleNode(int descriptor, IHandleLocator locator)
    {
        Handle = new SafeFileHandle(descriptor, ownsHandle: true);
        _locator = locator;
    }

    public SafeFileHandle Handle { get; }

    public string Location => _locator.Locate(Handle);

    public int Read(Span<byte> buffer)
    {
        var read = RandomAccess.Read(Handle, buffer, _offset);
        _offset += read;
        return read;
    }

    public void Dispose() => Handle.Dispose();

    /// <summary>Decides what an opened child is without reading it; disposes the node when it is not what was wanted.</summary>
    internal ChildOpen Classify(bool wantDirectory, Func<SafeFileHandle, long> lengthOf)
    {
        ChildOutcome outcome = ClassifyOutcome(wantDirectory, lengthOf);
        if (outcome == ChildOutcome.Opened)
        {
            return new ChildOpen(outcome, this);
        }

        Dispose();
        return new ChildOpen(outcome, null);
    }

    internal static ChildOpen ClassifyOwned(Func<HandleNode> create, Func<HandleNode, ChildOutcome> classify)
    {
        HandleNode? node = null;
        try
        {
            node = create();
            ChildOutcome outcome = classify(node);
            if (outcome != ChildOutcome.Opened)
            {
                return new ChildOpen(outcome, null);
            }

            var result = new ChildOpen(outcome, node);
            node = null;
            return result;
        }
        finally
        {
            node?.Dispose();
        }
    }

    internal ChildOutcome ClassifyOutcome(bool wantDirectory, Func<SafeFileHandle, long> lengthOf)
    {
        var isDirectory = Directory.Exists(Location);
        return (wantDirectory, isDirectory, IsSeekable(lengthOf)) switch
        {
            (true, true, _) => ChildOutcome.Opened,
            (true, false, _) => ChildOutcome.NotDirectory,
            (false, true, _) => ChildOutcome.IsDirectory,
            (false, false, false) => ChildOutcome.NotRegular,
            _ => ChildOutcome.Opened,
        };
    }

    private bool IsSeekable(Func<SafeFileHandle, long> lengthOf)
    {
        try
        {
            _ = lengthOf(Handle);
            return true;
        }
        catch (NotSupportedException)
        {
            return false;
        }
    }
}

/// <summary>Link lookups shared by the platform operations: one lookup per hop, by the held directory's live location.</summary>
internal sealed class LinkLookup(AttachmentPlatform platform, Func<string, string?> targetOf, Func<string, bool> exists)
{
    internal static LinkLookup Host(AttachmentPlatform platform) => new(
        platform,
        entry => new FileInfo(entry).LinkTarget,
        entry => (int)new FileInfo(entry).Attributes != -1);

    internal static string EntryPath(IAnchorNode directory, string name)
    {
        var location = directory.Location;
        return location.Length > 0
            ? Path.Combine(location, name)
            : throw new AttachmentOpenException(AttachmentOpenFailure.Escapes);
    }

    internal string? Read(IAnchorNode directory, string name)
    {
        var entry = EntryPath(directory, name);
        string? target;
        try
        {
            target = targetOf(entry);
        }
        catch (IOException ex) when (NativeErrors.IsLinkLoop(platform, ex.HResult))
        {
            throw new AttachmentOpenException(AttachmentOpenFailure.LinkLoop);
        }

        return target is null && !exists(entry)
            ? throw new AttachmentOpenException(AttachmentOpenFailure.Missing)
            : target;
    }
}

/// <summary>Open flag values, which differ by operating system and Linux architecture.</summary>
internal sealed record UnixOpenFlags(int Root, int Child)
{
    private const int ReadOnly = 0;

    internal static UnixOpenFlags For(AttachmentPlatform platform, Architecture architecture) => platform switch
    {
        AttachmentPlatform.MacOs => new(ReadOnly | 0x100000 | 0x1000000, ReadOnly | 0x100 | 0x1000000 | 0x4),
        _ when architecture is Architecture.Arm or Architecture.Arm64 =>
            new(ReadOnly | 0x4000 | 0x80000, ReadOnly | 0x8000 | 0x80000 | 0x800),
        _ => new(ReadOnly | 0x10000 | 0x80000, ReadOnly | 0x20000 | 0x80000 | 0x800),
    };
}

/// <summary>Native call shape of <c>open</c>; returns a descriptor or -1 with the error in the last P/Invoke error.</summary>
public delegate int OpenCall(string path, int flags);

/// <summary>Native call shape of <c>openat</c>.</summary>
public delegate int OpenAtCall(int directory, string name, int flags);

/// <summary>Unix operations: every child is opened with <c>openat</c> relative to a held descriptor and never follows a link.</summary>
internal sealed class UnixAnchorOps(
    AttachmentPlatform platform,
    UnixOpenFlags flags,
    OpenCall open,
    OpenAtCall openAt,
    IHandleLocator locator,
    Func<SafeFileHandle, long> lengthOf,
    LinkLookup links) : IAnchorOps
{
    public StringComparison PathComparison => StringComparison.Ordinal;

    public IAnchorNode OpenRoot(string path)
    {
        var descriptor = open(path, flags.Root);
        if (descriptor >= 0)
        {
            return new HandleNode(descriptor, locator);
        }

        var errno = Marshal.GetLastPInvokeError();
        throw errno switch
        {
            NativeErrors.NoEntry or NativeErrors.NotDirectory => new AttachmentOpenException(AttachmentOpenFailure.Missing),
            _ when NativeErrors.IsLinkLoop(platform, errno) => new AttachmentOpenException(AttachmentOpenFailure.LinkLoop),
            _ => new IOException($"open failed with error {errno}", errno),
        };
    }

    public ChildOpen OpenChild(IAnchorNode directory, string name, bool wantDirectory)
    {
        (int Descriptor, int Errno) attempt = HandleReference.WithDescriptor(
            ((HandleNode)directory).Handle,
            held => OpenChildDescriptor(held, name));
        if (attempt.Descriptor >= 0)
        {
            return HandleNode.ClassifyOwned(
                () => new HandleNode(attempt.Descriptor, locator),
                node => node.ClassifyOutcome(wantDirectory, lengthOf));
        }

        return attempt.Errno switch
        {
            NativeErrors.NoEntry or NativeErrors.NotDirectory => new ChildOpen(ChildOutcome.Missing, null),
            _ when NativeErrors.IsLinkLoop(platform, attempt.Errno) => new ChildOpen(ChildOutcome.Link, null),
            _ => throw new IOException($"openat failed with error {attempt.Errno}", attempt.Errno),
        };
    }

    private (int Descriptor, int Errno) OpenChildDescriptor(int directory, string name)
    {
        var descriptor = openAt(directory, name, flags.Child);
        return descriptor >= 0
            ? (descriptor, 0)
            : (descriptor, Marshal.GetLastPInvokeError());
    }

    public string? ReadLink(IAnchorNode directory, string name) => links.Read(directory, name);
}

/// <summary>
/// Windows operations: the worktree directory is held open and children are
/// opened beneath its live final path, with reparse points reported as links.
/// A swapped component can only land elsewhere, which the final handle location
/// check then rejects.
/// </summary>
internal sealed class WindowsAnchorOps(
    CreateFileCall createFile,
    IHandleLocator locator,
    Func<SafeFileHandle, long> lengthOf,
    LinkLookup links,
    Func<string, FileAttributes> attributesOf,
    Func<string, SafeFileHandle> openRead) : IAnchorOps
{
    private const uint ReadAccess = 0x80000000;
    private const uint ShareAll = 7;
    private const uint OpenExisting = 3;
    private const uint BackupSemantics = 0x02000000;

    public StringComparison PathComparison => StringComparison.OrdinalIgnoreCase;

    public IAnchorNode OpenRoot(string path)
    {
        HandleNode node = OpenDirectory(path);
        return Directory.Exists(node.Location)
            ? node
            : throw ReleaseNode(node, new AttachmentOpenException(AttachmentOpenFailure.Missing));
    }

    public ChildOpen OpenChild(IAnchorNode directory, string name, bool wantDirectory)
    {
        var entry = LinkLookup.EntryPath(directory, name);
        FileAttributes attributes;
        try
        {
            attributes = attributesOf(entry);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new ChildOpen(ChildOutcome.Missing, null);
        }

        if (attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            return new ChildOpen(ChildOutcome.Link, null);
        }

        var isDirectory = attributes.HasFlag(FileAttributes.Directory);
        return (wantDirectory, isDirectory) switch
        {
            (true, false) => new ChildOpen(ChildOutcome.NotDirectory, null),
            (false, true) => new ChildOpen(ChildOutcome.IsDirectory, null),
            (true, true) => OpenDirectoryChild(entry),
            _ => OpenFile(entry),
        };
    }

    public string? ReadLink(IAnchorNode directory, string name) => links.Read(directory, name);

    private static AttachmentOpenException ReleaseNode(HandleNode node, AttachmentOpenException failure)
    {
        node.Dispose();
        return failure;
    }

    private ChildOpen OpenDirectoryChild(string entry) =>
        HandleNode.ClassifyOwned(
            () => OpenDirectory(entry),
            static _ => ChildOutcome.Opened);

    private HandleNode OpenDirectory(string path)
    {
        SafeFileHandle handle = createFile(path, ReadAccess, ShareAll, IntPtr.Zero, OpenExisting, BackupSemantics, IntPtr.Zero);
        if (!handle.IsInvalid)
        {
            return new HandleNode(handle, locator);
        }

        var error = Marshal.GetLastPInvokeError();
        throw error switch
        {
            2 or 3 => new AttachmentOpenException(AttachmentOpenFailure.Missing),
            _ when NativeErrors.IsLinkLoop(AttachmentPlatform.Windows, error) => new AttachmentOpenException(AttachmentOpenFailure.LinkLoop),
            _ => new IOException($"CreateFile failed with error {error}", error),
        };
    }

    private ChildOpen OpenFile(string entry)
    {
        SafeFileHandle handle;
        try
        {
            handle = openRead(entry);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new ChildOpen(ChildOutcome.Missing, null);
        }
        catch (IOException ex) when (NativeErrors.IsLinkLoop(AttachmentPlatform.Windows, ex.HResult))
        {
            throw new AttachmentOpenException(AttachmentOpenFailure.LinkLoop);
        }

        return HandleNode.ClassifyOwned(
            () => new HandleNode(handle, locator),
            node => node.ClassifyOutcome(wantDirectory: false, lengthOf));
    }
}

/// <summary>Chooses and wires the platform adapter. This is the single place where host selection happens.</summary>
public static class HostAttachmentFileSystem
{
    /// <summary>Most symbolic links followed while resolving one path.</summary>
    public const int MaxLinkHops = 40;

    public static IAttachmentSourceFileSystem CreateDefault() => new AnchoredAttachmentFileSystem(CreateOps(), MaxLinkHops);

    internal static IAnchorOps CreateOps() => CreateOps(
        Detect(OperatingSystem.IsWindows(), OperatingSystem.IsMacOS()),
        RuntimeInformation.ProcessArchitecture);

    internal static IAnchorOps CreateOps(AttachmentPlatform platform, Architecture architecture)
    {
        Func<SafeFileHandle, long> lengthOf = RandomAccess.GetLength;
        return platform switch
        {
            AttachmentPlatform.Windows => new WindowsAnchorOps(
                NativeCalls.CreateFile,
                new FinalPathHandleLocator(NativeCalls.GetFinalPathNameByHandle),
                lengthOf,
                LinkLookup.Host(platform),
                File.GetAttributes,
                entry => File.OpenHandle(entry, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)),
            AttachmentPlatform.MacOs => new UnixAnchorOps(
                platform,
                UnixOpenFlags.For(platform, architecture),
                NativeCalls.Open,
                NativeCalls.OpenAt,
                new VnodePathHandleLocator(NativeCalls.ProcPidFdInfo),
                lengthOf,
                LinkLookup.Host(platform)),
            _ => new UnixAnchorOps(
                platform,
                UnixOpenFlags.For(platform, architecture),
                NativeCalls.Open,
                NativeCalls.OpenAt,
                new ProcFdHandleLocator("/proc/self/fd"),
                lengthOf,
                LinkLookup.Host(platform)),
        };
    }

    internal static AttachmentPlatform Detect(bool windows, bool macOs) => (windows, macOs) switch
    {
        (true, _) => AttachmentPlatform.Windows,
        (_, true) => AttachmentPlatform.MacOs,
        _ => AttachmentPlatform.Linux,
    };
}
