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
}
