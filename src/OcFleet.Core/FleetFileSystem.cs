using System.Text;

namespace OcFleet.Core;

/// <summary>
/// Narrow port over the local filesystem boundary for file-backed fleet state:
/// archives, rules, review markers, post-mortems, sync state, the ticker lease,
/// the loop marker, capacity cache, and initialization. Stores depend on this
/// port so collaboration tests can record calls and the real adapter is tested
/// once at the boundary.
/// </summary>
public interface IFleetFileSystem
{
    bool FileExists(string path);

    bool DirectoryExists(string path);

    string ReadAllText(string path);

    string ReadAllText(string path, Encoding encoding);

    /// <summary>Length in bytes of an existing file.</summary>
    long GetFileLength(string path);

    void WriteAllText(string path, string contents);

    void WriteAllText(string path, string contents, Encoding encoding);

    void AppendAllText(string path, string contents, Encoding encoding);

    /// <summary>Reads all bytes from an existing file.</summary>
    byte[] ReadAllBytes(string path);

    /// <summary>
    /// Reads all bytes from an existing file while allowing concurrent writers
    /// and deletes, for snapshotting live SQLite database and WAL files.
    /// </summary>
    byte[] ReadAllBytesShared(string path);

    /// <summary>Writes bytes to a file, creating or replacing it.</summary>
    void WriteAllBytes(string path, byte[] content);

    /// <summary>Moves <paramref name="source"/> over <paramref name="destination"/>.</summary>
    void Move(string source, string destination);

    /// <summary>Moves <paramref name="source"/> without overwriting an existing destination.</summary>
    void MoveWithoutOverwrite(string source, string destination);

    /// <summary>Moves a directory without overwriting an existing destination.</summary>
    void MoveDirectory(string source, string destination);

    void DeleteFile(string path);

    void DeleteDirectory(string path, bool recursive);

    void CreateDirectory(string path);

    /// <summary>Returns a unique scratch path under the temporary directory.</summary>
    string NewTemporaryPath(string prefix, string extension);

    /// <summary>Lists file and directory entries directly inside a directory.</summary>
    IReadOnlyList<string> GetFileSystemEntries(string path);

    /// <summary>
    /// Creates a directory and restricts it to the current user on Unix. Used
    /// for private lock and staging directories outside the target root.
    /// </summary>
    void CreatePrivateDirectory(string path);

    /// <summary>
    /// Opens an exclusive lock file, creating it when absent. Callers translate
    /// the thrown <see cref="IOException"/> into their own retry or lock error.
    /// </summary>
    Stream OpenExclusive(string path);

    /// <summary>Process id used to build crash-safe temporary file names.</summary>
    int ProcessId { get; }

    /// <summary>Platform newline used in generated text files.</summary>
    string NewLine { get; }

    /// <summary>User profile directory used to locate local tooling.</summary>
    string HomeDirectory { get; }
}

/// <summary>
/// Real filesystem adapter. Each composition root constructs this once and
/// hands the same instance to every Core store that owns file-backed state.
/// </summary>
public sealed class SystemFleetFileSystem : IFleetFileSystem
{
    private readonly Action<string, string>? _beforeMoveDirectory;
    private readonly Action<string>? _beforePartialMoveDelete;
    private readonly Action<string, string>? _beforeCopyFile;

    public SystemFleetFileSystem()
        : this(null, null, null)
    {
    }

    internal SystemFleetFileSystem(
        Action<string, string>? beforeMoveDirectory,
        Action<string>? beforePartialMoveDelete = null,
        Action<string, string>? beforeCopyFile = null)
    {
        _beforeMoveDirectory = beforeMoveDirectory;
        _beforePartialMoveDelete = beforePartialMoveDelete;
        _beforeCopyFile = beforeCopyFile;
    }

    public bool FileExists(string path) => File.Exists(path);

    public bool DirectoryExists(string path) => Directory.Exists(path);

    public string ReadAllText(string path) => File.ReadAllText(path);

    public string ReadAllText(string path, Encoding encoding) => File.ReadAllText(path, encoding);

    public long GetFileLength(string path) => new FileInfo(path).Length;

    public void WriteAllText(string path, string contents) => File.WriteAllText(path, contents);

    public void WriteAllText(string path, string contents, Encoding encoding) =>
        File.WriteAllText(path, contents, encoding);

    public void AppendAllText(string path, string contents, Encoding encoding) =>
        File.AppendAllText(path, contents, encoding);

    public byte[] ReadAllBytes(string path) => File.ReadAllBytes(path);

    public byte[] ReadAllBytesShared(string path)
    {
        using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    public void WriteAllBytes(string path, byte[] content) => File.WriteAllBytes(path, content);

    public void Move(string source, string destination) =>
        File.Move(source, destination, overwrite: true);

    public void MoveWithoutOverwrite(string source, string destination) =>
        File.Move(source, destination, overwrite: false);

    public void MoveDirectory(string source, string destination)
    {
        try
        {
            _beforeMoveDirectory?.Invoke(source, destination);
            Directory.Move(source, destination);
        }
        catch (IOException) when (!Directory.Exists(destination) && !File.Exists(destination))
        {
            CopyAndDeleteDirectory(source, destination);
        }
    }

    public void DeleteFile(string path) => File.Delete(path);

    public void DeleteDirectory(string path, bool recursive) => Directory.Delete(path, recursive);

    public void CreateDirectory(string path) => Directory.CreateDirectory(path);

    public string NewTemporaryPath(string prefix, string extension) =>
        Path.Combine(Path.GetTempPath(), $"{prefix}{Guid.NewGuid():N}{extension}");

    public IReadOnlyList<string> GetFileSystemEntries(string path) =>
        Directory.GetFileSystemEntries(path);

    public void CreatePrivateDirectory(string path)
    {
        Directory.CreateDirectory(path);
        FleetRoot.RestrictDirectoryToOwner(path, OperatingSystem.IsWindows());
    }

    public Stream OpenExclusive(string path) =>
        new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    public int ProcessId => Environment.ProcessId;

    public string NewLine => Environment.NewLine;

    public string HomeDirectory =>
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    private void CopyAndDeleteDirectory(string source, string destination)
    {
        // Copy into a sibling temporary directory on the destination volume and
        // rename only after the copy is complete. Recovery can then never mistake
        // a partial copy for a complete backup or restored directory.
        var partial = $"{destination}.partial-{Guid.NewGuid():N}";
        try
        {
            Directory.CreateDirectory(partial);
            CopyDirectoryContents(source, partial);
            Directory.Move(partial, destination);
            Directory.Delete(source, recursive: true);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            TryDeletePartialDirectory(partial);
            throw;
        }
    }

    private void CopyDirectoryContents(string source, string destination)
    {
        foreach (var file in Directory.GetFiles(source))
        {
            var target = Path.Combine(destination, Path.GetFileName(file));
            _beforeCopyFile?.Invoke(file, target);
            File.Copy(file, target, overwrite: false);
        }

        foreach (var directory in Directory.GetDirectories(source))
        {
            var target = Path.Combine(destination, Path.GetFileName(directory));
            Directory.CreateDirectory(target);
            CopyDirectoryContents(directory, target);
        }
    }

    private void TryDeletePartialDirectory(string partial)
    {
        try
        {
            _beforePartialMoveDelete?.Invoke(partial);
            Directory.Delete(partial, recursive: true);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Preserve the original directory move failure when cleanup also fails.
        }
    }
}

/// <summary>
/// Reads optional marker files without a check-then-read race. Missing files
/// and missing parent directories are both absent values, not errors.
/// </summary>
internal static class OptionalReads
{
    public static string? ReadAllText(IFleetFileSystem files, string path)
    {
        try
        {
            return files.ReadAllText(path);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
    }
}

/// <summary>
/// Narrow filesystem port for attachment bytes. The abstraction differs from
/// <see cref="IFleetFileSystem"/> because attachment reads need byte access,
/// metadata, atomic create-new writes, directory enumeration, and symlink
/// inspection to keep hostile paths contained.
/// </summary>
internal interface IAttachmentFileSystem
{
    bool FileExists(string path);

    bool DirectoryExists(string path);

    long GetFileLength(string path);

    byte[] ReadAllBytes(string path);

    /// <summary>
    /// Creates a new file that fails when the path already exists, writes are
    /// flushed to disk, and the file is private to the caller while open.
    /// </summary>
    FileStream CreateNew(string path);

    void Move(string source, string destination);

    void DeleteFile(string path);

    void CreateDirectory(string path);

    void DeleteDirectory(string path);

    IReadOnlyList<string> GetDirectories(string path);

    IReadOnlyList<string> GetFiles(string path);

    IReadOnlyList<string> GetFileSystemEntries(string path);

    bool IsFileSymbolicLink(string path);

    bool IsDirectorySymbolicLink(string path);

    DateTime GetLastWriteTimeUtc(string path);
}

internal sealed class SystemAttachmentFileSystem : IAttachmentFileSystem
{
    public bool FileExists(string path) => File.Exists(path);

    public bool DirectoryExists(string path) => Directory.Exists(path);

    public long GetFileLength(string path) => new FileInfo(path).Length;

    public byte[] ReadAllBytes(string path) => File.ReadAllBytes(path);

    public FileStream CreateNew(string path) =>
        new(
            path,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 81920,
            FileOptions.WriteThrough);

    public void Move(string source, string destination) =>
        File.Move(source, destination, overwrite: true);

    public void DeleteFile(string path) => File.Delete(path);

    public void CreateDirectory(string path) => Directory.CreateDirectory(path);

    public void DeleteDirectory(string path) => Directory.Delete(path);

    public IReadOnlyList<string> GetDirectories(string path) => Directory.GetDirectories(path);

    public IReadOnlyList<string> GetFiles(string path) => Directory.GetFiles(path);

    public IReadOnlyList<string> GetFileSystemEntries(string path) =>
        Directory.GetFileSystemEntries(path);

    public bool IsFileSymbolicLink(string path) => new FileInfo(path).LinkTarget is not null;

    public bool IsDirectorySymbolicLink(string path) => new DirectoryInfo(path).LinkTarget is not null;

    public DateTime GetLastWriteTimeUtc(string path) => File.GetLastWriteTimeUtc(path);
}

internal static class AttachmentStreamExtensions
{
    internal static void Flush(this Stream stream, bool flushToDisk) =>
        ((FileStream)stream).Flush(flushToDisk);
}
