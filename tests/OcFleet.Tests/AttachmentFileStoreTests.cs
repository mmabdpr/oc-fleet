using OcFleet.Core;

namespace OcFleet.Tests;

/// <summary>
/// True external-boundary tests for the filesystem adapter: atomic writes, reads,
/// removals, containment, symlink rejection, and restart behavior against a real
/// temporary directory.
/// </summary>
public sealed class AttachmentFileStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "oc-fleet-attachment-store-" + Guid.NewGuid().ToString("N"));

    private readonly FileSystemAttachmentStore _store;

    public AttachmentFileStoreTests()
    {
        Directory.CreateDirectory(_root);
        _store = new FileSystemAttachmentStore(_root);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // Best effort cleanup.
        }
        catch (UnauthorizedAccessException)
        {
            // Best effort cleanup.
        }
    }

    [Fact]
    public void WriteStoresTheFileAtTheOpaqueAttachmentPath()
    {
        var bytes = "attachment bytes"u8.ToArray();

        _store.Write("T-0001", "A-one", bytes);

        var path = Path.Combine(_store.Root, "T-0001", "A-one");
        Assert.True(File.Exists(path));
        Assert.Equal(bytes, File.ReadAllBytes(path));
    }

    [Fact]
    public void WriteLeavesNoTemporaryFilesBehind()
    {
        _store.Write("T-0001", "A-one", "data"u8.ToArray());

        var files = Directory.GetFiles(Path.Combine(_store.Root, "T-0001"));

        Assert.Equal(["A-one"], files.Select(file => Path.GetFileName(file)!).ToArray());
    }

    [Fact]
    public void ReadReturnsBytesWrittenByTheStore()
    {
        var bytes = "round trip"u8.ToArray();
        _store.Write("T-0001", "A-one", bytes);

        var read = _store.Read("T-0001", "A-one");

        Assert.Equal(bytes, read);
    }

    [Fact]
    public void WriteReplacesExistingBytes()
    {
        _store.Write("T-0001", "A-one", "old"u8.ToArray());

        _store.Write("T-0001", "A-one", "new"u8.ToArray());

        Assert.Equal("new"u8.ToArray(), _store.Read("T-0001", "A-one"));
    }

    [Fact]
    public void ExistsIsTrueAfterWrite()
    {
        _store.Write("T-0001", "A-one", "data"u8.ToArray());

        Assert.True(_store.Exists("T-0001", "A-one"));
    }

    [Fact]
    public void ExistsIsFalseForAMissingFile()
    {
        Assert.False(_store.Exists("T-0001", "A-one"));
    }

    [Fact]
    public void ExistsIsFalseForASymlink()
    {
        var taskDirectory = CreateTaskDirectory("T-0001");
        var outside = Path.Combine(_root, "outside.txt");
        File.WriteAllText(outside, "outside");
        File.CreateSymbolicLink(Path.Combine(taskDirectory, "A-link"), outside);

        Assert.False(_store.Exists("T-0001", "A-link"));
    }

    [Fact]
    public void RemoveDeletesTheFileAndPrunesTheTaskDirectory()
    {
        _store.Write("T-0001", "A-one", "data"u8.ToArray());

        _store.Remove("T-0001", "A-one");

        Assert.False(File.Exists(Path.Combine(_store.Root, "T-0001", "A-one")));
        Assert.False(Directory.Exists(Path.Combine(_store.Root, "T-0001")));
    }

    [Fact]
    public void ReadMissingFileReturnsIntegrityError()
    {
        _store.Write("T-0001", "A-one", "data"u8.ToArray());

        var error = Assert.Throws<FleetException>(() => _store.Read("T-0001", "A-other"));

        Assert.Equal("attachment_integrity", error.Code);
    }

    [Fact]
    public void ReadMissingTaskDirectoryReturnsIntegrityError()
    {
        var error = Assert.Throws<FleetException>(() => _store.Read("T-0009", "A-one"));

        Assert.Equal("attachment_integrity", error.Code);
    }

    [Fact]
    public void RemoveMissingFileReturnsIntegrityError()
    {
        var error = Assert.Throws<FleetException>(() => _store.Remove("T-0001", "A-one"));

        Assert.Equal("attachment_integrity", error.Code);
    }

    [Fact]
    public void ReadDirectoryAtTheTargetReturnsIoError()
    {
        var taskDirectory = CreateTaskDirectory("T-0001");
        Directory.CreateDirectory(Path.Combine(taskDirectory, "A-one"));

        var error = Assert.Throws<FleetException>(() => _store.Read("T-0001", "A-one"));

        Assert.Equal("attachment_io", error.Code);
    }

    [Fact]
    public void RemoveDirectoryAtTheTargetReturnsIoError()
    {
        var taskDirectory = CreateTaskDirectory("T-0001");
        Directory.CreateDirectory(Path.Combine(taskDirectory, "A-one"));

        var error = Assert.Throws<FleetException>(() => _store.Remove("T-0001", "A-one"));

        Assert.Equal("attachment_io", error.Code);
    }

    [Fact]
    public void WriteRejectsATargetSymlink()
    {
        var taskDirectory = CreateTaskDirectory("T-0001");
        var outside = Path.Combine(_root, "outside.txt");
        File.WriteAllText(outside, "outside");
        File.CreateSymbolicLink(Path.Combine(taskDirectory, "A-one"), outside);

        var error = Assert.Throws<FleetException>(
            () => _store.Write("T-0001", "A-one", "data"u8.ToArray()));

        Assert.Equal("invalid_attachment_path", error.Code);
    }

    [Fact]
    public void WriteRejectsATaskDirectorySymlink()
    {
        Directory.CreateDirectory(_store.Root);
        var outside = Path.Combine(_root, "outside");
        Directory.CreateDirectory(outside);
        Directory.CreateSymbolicLink(
            Path.Combine(_store.Root, "T-0001"),
            outside);

        var error = Assert.Throws<FleetException>(
            () => _store.Write("T-0001", "A-one", "data"u8.ToArray()));

        Assert.Equal("invalid_attachment_path", error.Code);
    }

    [Fact]
    public void WriteRejectsARootSymlink()
    {
        var parent = Path.GetDirectoryName(_store.Root)!;
        Directory.CreateDirectory(parent);
        var outside = Path.Combine(_root, "outside-root");
        Directory.CreateDirectory(outside);
        Directory.CreateSymbolicLink(_store.Root, outside);

        var error = Assert.Throws<FleetException>(
            () => _store.Write("T-0001", "A-one", "data"u8.ToArray()));

        Assert.Equal("invalid_attachment_path", error.Code);
    }

    [Fact]
    public void WriteWrapsDirectoryCreationFailure()
    {
        Directory.CreateDirectory(_store.Root);
        File.WriteAllText(Path.Combine(_store.Root, "T-0001"), "not a directory");

        var error = Assert.Throws<FleetException>(
            () => _store.Write("T-0001", "A-one", "data"u8.ToArray()));

        Assert.Equal("attachment_io", error.Code);
    }

    [Fact]
    public void WriteWrapsAtomicRenameFailure()
    {
        var taskDirectory = CreateTaskDirectory("T-0001");
        Directory.CreateDirectory(Path.Combine(taskDirectory, "A-one"));

        var error = Assert.Throws<FleetException>(
            () => _store.Write("T-0001", "A-one", "data"u8.ToArray()));

        Assert.Equal("attachment_io", error.Code);
        Assert.Empty(Directory.GetFiles(taskDirectory));
    }

    [Fact]
    public void ReadRejectsASymlink()
    {
        var taskDirectory = CreateTaskDirectory("T-0001");
        var outside = Path.Combine(_root, "outside.txt");
        File.WriteAllText(outside, "outside");
        File.CreateSymbolicLink(Path.Combine(taskDirectory, "A-one"), outside);

        var error = Assert.Throws<FleetException>(() => _store.Read("T-0001", "A-one"));

        Assert.Equal("invalid_attachment_path", error.Code);
    }

    [Fact]
    public void RemoveRejectsASymlink()
    {
        var taskDirectory = CreateTaskDirectory("T-0001");
        var outside = Path.Combine(_root, "outside.txt");
        File.WriteAllText(outside, "outside");
        File.CreateSymbolicLink(Path.Combine(taskDirectory, "A-one"), outside);

        var error = Assert.Throws<FleetException>(() => _store.Remove("T-0001", "A-one"));

        Assert.Equal("invalid_attachment_path", error.Code);
    }

    [Theory]
    [InlineData("../escape", "A-one")]
    [InlineData("/absolute", "A-one")]
    [InlineData("T-0001", "../escape")]
    [InlineData("T-0001", "/absolute")]
    [InlineData("T-0001", "..")]
    [InlineData("T-0001", "")]
    public void WriteRejectsTraversalAndAbsoluteSegments(string taskId, string attachmentId)
    {
        var error = Assert.Throws<FleetException>(
            () => _store.Write(taskId, attachmentId, "data"u8.ToArray()));

        Assert.Equal("invalid_attachment_path", error.Code);
    }

    [Fact]
    public void ListFilesReturnsOnlyValidAttachmentFiles()
    {
        _store.Write("T-0001", "A-one", "one"u8.ToArray());
        var first = Path.Combine(_store.Root, "T-0001");
        File.WriteAllText(Path.Combine(first, ".A-one.tmp"), "temp");
        File.WriteAllText(Path.Combine(first, "notes.txt"), "notes");
        File.WriteAllText(Path.Combine(first, "A-"), "short");
        File.WriteAllText(Path.Combine(first, "A-bad_name"), "underscore");
        var outside = Path.Combine(_root, "outside.txt");
        File.WriteAllText(outside, "outside");
        File.CreateSymbolicLink(Path.Combine(first, "A-link"), outside);

        var second = CreateTaskDirectory("T-0002");
        File.WriteAllText(Path.Combine(second, "A-two"), "two");
        _ = CreateTaskDirectory("T-0003");
        _ = CreateTaskDirectory("bad\\name");

        var directory = CreateTaskDirectory("T-0004");
        Directory.CreateDirectory(Path.Combine(directory, "A-hidden"));
        var outsideDirectory = Path.Combine(_root, "outside-directory");
        Directory.CreateDirectory(outsideDirectory);
        File.WriteAllText(Path.Combine(outsideDirectory, "A-hidden"), "hidden");
        Directory.CreateSymbolicLink(
            Path.Combine(_store.Root, "T-9999"),
            outsideDirectory);

        var files = _store.ListFiles();

        Assert.Equal(
            [("T-0001", "A-one"), ("T-0002", "A-two")],
            files.Select(file => (file.TaskId, file.AttachmentId)).ToArray());
    }

    [Fact]
    public void ListTaskDirectoriesReturnsOnlySafeDirectories()
    {
        _ = CreateTaskDirectory("T-0002");
        _ = CreateTaskDirectory("T-0001");
        _ = CreateTaskDirectory("bad\\name");
        var outside = Path.Combine(_root, "outside");
        Directory.CreateDirectory(outside);
        Directory.CreateSymbolicLink(Path.Combine(_store.Root, "T-0003"), outside);

        var directories = _store.ListTaskDirectories();

        Assert.Equal(["T-0001", "T-0002"], directories);
    }

    [Fact]
    public void ListFilesReturnsEmptyWhenTheRootIsMissing()
    {
        Assert.Empty(_store.ListFiles());
    }

    [Fact]
    public void ListTaskDirectoriesReturnsEmptyWhenTheRootIsMissing()
    {
        Assert.Empty(_store.ListTaskDirectories());
    }

    [Fact]
    public void ListFilesRejectsARootSymlink()
    {
        var parent = Path.GetDirectoryName(_store.Root)!;
        Directory.CreateDirectory(parent);
        var outside = Path.Combine(_root, "outside-root");
        Directory.CreateDirectory(outside);
        Directory.CreateSymbolicLink(_store.Root, outside);

        var error = Assert.Throws<FleetException>(() => _store.ListFiles());

        Assert.Equal("invalid_attachment_path", error.Code);
    }

    [Fact]
    public void ListTaskDirectoriesRejectsARootSymlink()
    {
        var parent = Path.GetDirectoryName(_store.Root)!;
        Directory.CreateDirectory(parent);
        var outside = Path.Combine(_root, "outside-root");
        Directory.CreateDirectory(outside);
        Directory.CreateSymbolicLink(_store.Root, outside);

        var error = Assert.Throws<FleetException>(() => _store.ListTaskDirectories());

        Assert.Equal("invalid_attachment_path", error.Code);
    }

    [Fact]
    public void PruneEmptyTaskDirectoryReturnsFalseWhenMissing()
    {
        Assert.False(_store.PruneEmptyTaskDirectory("T-0001"));
    }

    [Fact]
    public void PruneEmptyTaskDirectoryReturnsFalseWhenNotEmpty()
    {
        _store.Write("T-0001", "A-one", "data"u8.ToArray());

        Assert.False(_store.PruneEmptyTaskDirectory("T-0001"));
    }

    [Fact]
    public void PruneEmptyTaskDirectoryReturnsTrueWhenEmpty()
    {
        _ = CreateTaskDirectory("T-0001");

        Assert.True(_store.PruneEmptyTaskDirectory("T-0001"));
        Assert.False(Directory.Exists(Path.Combine(_store.Root, "T-0001")));
    }

    [Fact]
    public void PruneEmptyTaskDirectoryReturnsFalseForASymlink()
    {
        Directory.CreateDirectory(_store.Root);
        var outside = Path.Combine(_root, "outside");
        Directory.CreateDirectory(outside);
        Directory.CreateSymbolicLink(Path.Combine(_store.Root, "T-0001"), outside);

        Assert.False(_store.PruneEmptyTaskDirectory("T-0001"));
    }

    [Fact]
    public void RestartedStoreReadsPreviouslyWrittenBytes()
    {
        var bytes = "restart"u8.ToArray();
        _store.Write("T-0001", "A-one", bytes);
        var restarted = new FileSystemAttachmentStore(_root);

        Assert.Equal(bytes, restarted.Read("T-0001", "A-one"));
    }

    private string CreateTaskDirectory(string taskId)
    {
        var path = Path.Combine(_store.Root, taskId);
        Directory.CreateDirectory(path);
        return path;
    }
}
