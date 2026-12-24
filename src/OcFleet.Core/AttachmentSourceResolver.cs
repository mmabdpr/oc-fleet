using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace OcFleet.Core;

/// <summary>A file read from a task worktree, ready to become an attachment.</summary>
/// <param name="FileName">The file's base name, used when the caller supplies no name.</param>
/// <param name="Content">The file bytes.</param>
public sealed record AttachmentSource(string FileName, byte[] Content);

/// <summary>Why the attachment file system could not open a path.</summary>
public enum AttachmentOpenFailure
{
    /// <summary>The file, or one of its parent directories, does not exist.</summary>
    Missing,

    /// <summary>The path names a directory.</summary>
    Directory,

    /// <summary>Resolving the path followed a symbolic link loop.</summary>
    LinkLoop,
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

/// <summary>One opened file: a handle-derived location and bounded reads.</summary>
public interface IAttachmentSourceFile : IDisposable
{
    /// <summary>
    /// Canonical location of the open handle itself, not of the path used to
    /// open it. Empty when the platform cannot report it.
    /// </summary>
    string Location { get; }

    /// <summary>Reads up to <paramref name="buffer"/>.Length bytes; returns 0 at end of file.</summary>
    int Read(Span<byte> buffer);
}

/// <summary>Narrow read-only file system port used to resolve attachment sources.</summary>
public interface IAttachmentSourceFileSystem
{
    /// <summary>
    /// Canonical absolute path with every existing symbolic link replaced by
    /// its target. Throws <see cref="AttachmentOpenException"/> for a link loop.
    /// </summary>
    string RealPath(string path);

    /// <summary>Opens a file once for reading. Throws <see cref="AttachmentOpenException"/> for known failures.</summary>
    IAttachmentSourceFile Open(string path);
}

/// <summary>
/// Reads a file for attachment from inside a task worktree. The path may be
/// absolute or relative to the worktree. Symbolic links and <c>..</c> segments
/// are resolved before the containment check, the file is then opened exactly
/// once, and the location of the open handle is checked again before any byte
/// is read, so a path swapped in between cannot escape the worktree. At most
/// one byte more than the size cap is read, so file growth cannot bypass it.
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
            var root = files.RealPath(worktreeRoot);
            var prefix = Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar;
            var resolved = files.RealPath(Path.Combine(root, path));
            EnsureInside(resolved, prefix);

            using var file = files.Open(resolved);
            EnsureInside(file.Location, prefix);
            return new AttachmentSource(Path.GetFileName(resolved), ReadBounded(file));
        }
        catch (AttachmentOpenException failure)
        {
            throw Translate(failure.Failure);
        }
    }

    private static void EnsureInside(string location, string prefix)
    {
        if (!location.StartsWith(prefix, StringComparison.Ordinal))
        {
            throw new FleetException(
                "attachment path must stay inside the task worktree",
                "invalid_attachment_path");
        }
    }

    private static byte[] ReadBounded(IAttachmentSourceFile file)
    {
        var limit = AttachmentRules.MaxByteSize + 1L;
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
        AttachmentOpenFailure.Directory => new FleetException(
            "attachment path is a directory, not a file",
            "invalid_attachment_path"),
        AttachmentOpenFailure.LinkLoop => new FleetException(
            "attachment path contains a symbolic link loop",
            "invalid_attachment_path"),
        _ => new FleetException("attachment file does not exist", "attachment_source_missing"),
    };
}

/// <summary>Reports the canonical location of an open file handle.</summary>
public interface IHandleLocator
{
    /// <summary>The handle's canonical path, or an empty string when this locator cannot tell.</summary>
    string Locate(SafeFileHandle handle);
}

/// <summary>Linux locator: reads the descriptor link under a proc-style directory.</summary>
public sealed class ProcFdHandleLocator(string descriptorDirectory) : IHandleLocator
{
    public string Locate(SafeFileHandle handle) =>
        string.Concat(new FileInfo(Path.Combine(descriptorDirectory, handle.DangerousGetHandle().ToString(System.Globalization.CultureInfo.InvariantCulture))).LinkTarget);
}

/// <summary>Native call shape of <c>proc_pidfdinfo</c>: pid, descriptor, flavor, buffer, size, bytes written.</summary>
public delegate int ProcPidFdInfo(int pid, int descriptor, int flavor, byte[] buffer, int size);

/// <summary>
/// macOS locator: asks libproc for the vnode path of the descriptor. A missing
/// library or entry point means another platform, so the location is unknown.
/// </summary>
public sealed class VnodePathHandleLocator(ProcPidFdInfo query) : IHandleLocator
{
    private const int VnodePathInfoFlavor = 2;
    private const int PathOffset = 176;
    private const int InfoBytes = PathOffset + 1024;

    public string Locate(SafeFileHandle handle)
    {
        var buffer = new byte[InfoBytes];
        try
        {
            _ = query(Environment.ProcessId, (int)handle.DangerousGetHandle(), VnodePathInfoFlavor, buffer, buffer.Length);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return string.Empty;
        }

        return System.Text.Encoding.UTF8.GetString(buffer, PathOffset, buffer.Length - PathOffset).Split('\0')[0];
    }
}

/// <summary>Direct libproc import; a body-less declaration the locator invokes through <see cref="ProcPidFdInfo"/>.</summary>
internal static class LibProc
{
    [DllImport("libproc", EntryPoint = "proc_pidfdinfo")]
    internal static extern int ProcPidFdInfo(
        int pid,
        int descriptor,
        int flavor,
        [Out] byte[] buffer,
        int size);
}

/// <summary>
/// Host file system adapter. The first locator that knows the handle location
/// wins; when none does the location is empty and the resolver fails closed.
/// </summary>
public sealed class HostAttachmentFileSystem(IReadOnlyList<IHandleLocator> locators) : IAttachmentSourceFileSystem
{
    /// <summary>Most symbolic links followed while canonicalizing one path.</summary>
    internal const int MaxLinkHops = 40;

    public static HostAttachmentFileSystem CreateDefault() => new(
    [
        new ProcFdHandleLocator("/proc/self/fd"),
        new VnodePathHandleLocator(LibProc.ProcPidFdInfo),
    ]);

    public string RealPath(string path)
    {
        var hops = 0;
        return RealPath(path, ref hops);
    }

    public IAttachmentSourceFile Open(string path)
    {
        try
        {
            var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return new HostAttachmentFile(handle, Locate(handle));
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new AttachmentOpenException(AttachmentOpenFailure.Missing);
        }
        catch (UnauthorizedAccessException) when (Directory.Exists(path))
        {
            throw new AttachmentOpenException(AttachmentOpenFailure.Directory);
        }
        catch (IOException ex) when (IsLinkLoop(ex.HResult))
        {
            throw new AttachmentOpenException(AttachmentOpenFailure.LinkLoop);
        }
    }

    /// <summary>True for the errno (Unix) or Win32 code (Windows) reported when a link loop is followed.</summary>
    internal static bool IsLinkLoop(int hresult) =>
        hresult is 40 or 62 or unchecked((int)0x80070781);

    private string Locate(SafeFileHandle handle) =>
        locators.Select(locator => locator.Locate(handle)).FirstOrDefault(found => found.Length > 0, string.Empty);

    private static string RealPath(string path, ref int hops)
    {
        var full = Path.GetFullPath(path);
        var current = Path.GetPathRoot(full)!;
        var segments = full[current.Length..].Split(
            Path.DirectorySeparatorChar,
            StringSplitOptions.RemoveEmptyEntries);
        foreach (var segment in segments)
        {
            current = Path.Combine(current, segment);
            var entry = new FileInfo(current);
            if (entry.LinkTarget is not null)
            {
                if (++hops > MaxLinkHops)
                {
                    throw new AttachmentOpenException(AttachmentOpenFailure.LinkLoop);
                }

                current = RealPath(entry.ResolveLinkTarget(returnFinalTarget: false)!.FullName, ref hops);
            }
        }

        return current;
    }

    private sealed class HostAttachmentFile(SafeFileHandle handle, string location) : IAttachmentSourceFile
    {
        private long _offset;

        public string Location { get; } = location;

        public int Read(Span<byte> buffer)
        {
            var read = RandomAccess.Read(handle, buffer, _offset);
            _offset += read;
            return read;
        }

        public void Dispose() => handle.Dispose();
    }
}
