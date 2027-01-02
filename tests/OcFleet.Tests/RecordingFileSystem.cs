using System.Text;
using OcFleet.Core;

namespace OcFleet.Tests;

/// <summary>
/// Collaboration double for <see cref="IFleetFileSystem"/>. It delegates to a
/// real adapter over a temporary directory and records every call so a test can
/// assert the store-to-port interaction it relies on.
/// </summary>
internal sealed class RecordingFileSystem : IFleetFileSystem
{
    private readonly IFleetFileSystem _inner;

    public RecordingFileSystem(IFleetFileSystem? inner = null)
    {
        _inner = inner ?? new SystemFleetFileSystem();
    }

    public List<string> Calls { get; } = [];

    /// <summary>Runs before the read is delegated, to simulate a racing delete.</summary>
    public Action<string>? BeforeReadAllText { get; init; }

    /// <summary>Supplies file text in memory instead of reading the delegate.</summary>
    public Func<string, string>? ReadAllTextOverride { get; init; }

    /// <summary>Records writes and directory creation without touching the delegate.</summary>
    public bool DiscardWrites { get; init; }

    public bool FileExists(string path)
    {
        Calls.Add($"exists:{path}");
        return _inner.FileExists(path);
    }

    public bool DirectoryExists(string path)
    {
        Calls.Add($"directory-exists:{path}");
        return _inner.DirectoryExists(path);
    }

    public string ReadAllText(string path)
    {
        Calls.Add($"read:{path}");
        BeforeReadAllText?.Invoke(path);
        return ReadAllTextOverride is { } supply ? supply(path) : _inner.ReadAllText(path);
    }

    public string ReadAllText(string path, Encoding encoding)
    {
        Calls.Add($"read:{path}");
        BeforeReadAllText?.Invoke(path);
        return _inner.ReadAllText(path, encoding);
    }

    public long GetFileLength(string path)
    {
        Calls.Add($"length:{path}");
        return _inner.GetFileLength(path);
    }

    public void WriteAllText(string path, string contents)
    {
        Calls.Add($"write:{path}");
        if (!DiscardWrites)
        {
            _inner.WriteAllText(path, contents);
        }

    }

    public void WriteAllText(string path, string contents, Encoding encoding)
    {
        Calls.Add($"write:{path}");
        if (!DiscardWrites)
        {
            _inner.WriteAllText(path, contents, encoding);
        }

    }

    public void AppendAllText(string path, string contents, Encoding encoding)
    {
        Calls.Add($"append:{path}");
        _inner.AppendAllText(path, contents, encoding);
    }

    public byte[] ReadAllBytes(string path)
    {
        Calls.Add($"read-bytes:{path}");
        return _inner.ReadAllBytes(path);
    }

    public byte[] ReadAllBytesShared(string path)
    {
        Calls.Add($"read-bytes-shared:{path}");
        return _inner.ReadAllBytesShared(path);
    }

    public void WriteAllBytes(string path, byte[] content)
    {
        Calls.Add($"write-bytes:{path}");
        _inner.WriteAllBytes(path, content);
    }

    public void Move(string source, string destination)
    {
        Calls.Add($"move:{source}->{destination}");
        _inner.Move(source, destination);
    }

    public void MoveWithoutOverwrite(string source, string destination)
    {
        Calls.Add($"move-new:{source}->{destination}");
        _inner.MoveWithoutOverwrite(source, destination);
    }

    public void MoveDirectory(string source, string destination)
    {
        Calls.Add($"move-directory:{source}->{destination}");
        _inner.MoveDirectory(source, destination);
    }

    public void DeleteFile(string path)
    {
        Calls.Add($"delete:{path}");
        _inner.DeleteFile(path);
    }

    public void DeleteDirectory(string path, bool recursive)
    {
        Calls.Add($"delete-directory:{path}");
        _inner.DeleteDirectory(path, recursive);
    }

    public void CreateDirectory(string path)
    {
        Calls.Add($"create-directory:{path}");
        if (!DiscardWrites)
        {
            _inner.CreateDirectory(path);
        }
    }

    public string NewTemporaryPath(string prefix, string extension)
    {
        Calls.Add($"temporary:{prefix}:{extension}");
        return _inner.NewTemporaryPath(prefix, extension);
    }

    public IReadOnlyList<string> GetFileSystemEntries(string path)
    {
        Calls.Add($"entries:{path}");
        return _inner.GetFileSystemEntries(path);
    }

    public void CreatePrivateDirectory(string path)
    {
        Calls.Add($"create-private-directory:{path}");
        _inner.CreatePrivateDirectory(path);
    }

    public Stream OpenExclusive(string path)
    {
        Calls.Add($"lock:{path}");
        return _inner.OpenExclusive(path);
    }

    public int ProcessId
    {
        get
        {
            Calls.Add("process-id");
            return _inner.ProcessId;
        }
    }

    public string NewLine => _inner.NewLine;

    public string HomeDirectory => _inner.HomeDirectory;
}
