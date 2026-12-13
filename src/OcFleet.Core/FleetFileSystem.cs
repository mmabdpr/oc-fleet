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

    /// <summary>Moves <paramref name="source"/> over <paramref name="destination"/>.</summary>
    void Move(string source, string destination);

    void DeleteFile(string path);

    void DeleteDirectory(string path, bool recursive);

    void CreateDirectory(string path);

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

    public void Move(string source, string destination) =>
        File.Move(source, destination, overwrite: true);

    public void DeleteFile(string path) => File.Delete(path);

    public void DeleteDirectory(string path, bool recursive) => Directory.Delete(path, recursive);

    public void CreateDirectory(string path) => Directory.CreateDirectory(path);

    public Stream OpenExclusive(string path) =>
        new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    public int ProcessId => Environment.ProcessId;

    public string NewLine => Environment.NewLine;

    public string HomeDirectory =>
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
}

/// <summary>
/// Narrow read port the config store needs; the real adapter delegates to the
/// shared filesystem port so config reads stay on the same boundary.
/// </summary>
internal interface IConfigFile
{
    bool Exists(string path);

    string ReadAllText(string path);
}

internal sealed class SystemConfigFile(IFleetFileSystem files) : IConfigFile
{
    public bool Exists(string path) => files.FileExists(path);

    public string ReadAllText(string path) => files.ReadAllText(path);
}

/// <summary>
/// Narrow filesystem port for the delivery book. It differs from
/// <see cref="IFleetFileSystem"/> only by exposing the process id used to name
/// the atomic temporary file, so the delivery store keeps its own small port.
/// </summary>
internal interface IDeliveryFileSystem
{
    bool Exists(string path);

    string ReadAllText(string path);

    void CreateDirectory(string directory);

    void WriteAllText(string path, string contents);

    void Move(string source, string destination);

    Stream OpenExclusive(string path);

    int ProcessId { get; }
}

internal sealed class SystemDeliveryFileSystem : IDeliveryFileSystem
{
    public static SystemDeliveryFileSystem Instance { get; } = new();

    public bool Exists(string path) => File.Exists(path);

    public string ReadAllText(string path) => File.ReadAllText(path);

    public void CreateDirectory(string directory) => Directory.CreateDirectory(directory);

    public void WriteAllText(string path, string contents) => File.WriteAllText(path, contents);

    public void Move(string source, string destination) =>
        File.Move(source, destination, overwrite: true);

    public Stream OpenExclusive(string path) =>
        new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    public int ProcessId => Environment.ProcessId;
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
