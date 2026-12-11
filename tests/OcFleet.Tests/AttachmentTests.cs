using Microsoft.Data.Sqlite;
using OcFleet.Core;

namespace OcFleet.Tests;

/// <summary>
/// State-based unit tests cover attachment metadata validation. Collaboration
/// tests drive board commands and queries through a narrow in-memory attachment
/// port, while the restart tests use the real board database and filesystem
/// adapter.
/// </summary>
public sealed class AttachmentTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "oc-fleet-attachments-" + Guid.NewGuid().ToString("N"));

    private readonly FleetBoard _board;
    private readonly FleetTask _task;

    public AttachmentTests()
    {
        Directory.CreateDirectory(_root);
        new FleetDbContextFactory(_root, create: true).EnsureCreated();
        _board = FleetBoard.Open(_root);
        _task = _board.AddTask(new AddTaskRequest { Title = "attachment host" });
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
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

    [Theory]
    [InlineData("../escape.txt")]
    [InlineData("..\\escape.txt")]
    [InlineData("/etc/passwd")]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData("a/b.txt")]
    [InlineData("a\0b.txt")]
    [InlineData("  ")]
    [InlineData(null)]
    public void ValidateFileNameRejectsTraversalAndSeparatorNames(string? fileName)
    {
        var error = Assert.Throws<FleetException>(() => AttachmentRules.ValidateFileName(fileName));

        Assert.Equal("invalid_attachment_name", error.Code);
    }

    [Fact]
    public void ValidateFileNameKeepsTheOriginalNameAsMetadata()
    {
        const string name = "Quarterly report (final).txt";

        var validated = AttachmentRules.ValidateFileName(name);

        Assert.Equal(name, validated);
    }

    [Theory]
    [InlineData("report\tfinal:2026?.txt", "report_final_2026_.txt")]
    [InlineData("  spaced.txt  ", "spaced.txt")]
    [InlineData("..", "attachment")]
    [InlineData("   ", "attachment")]
    public void BuildDisplayNameSanitizesUnsafeCharacters(string fileName, string expected)
    {
        var display = AttachmentRules.BuildDisplayName(fileName);

        Assert.Equal(expected, display);
    }

    [Theory]
    [InlineData("image/png", "image/png")]
    [InlineData(" IMAGE/PNG ", "image/png")]
    [InlineData("text/markdown", "text/markdown")]
    public void NormalizeMediaTypeAcceptsAllowedTypes(string mediaType, string expected)
    {
        var normalized = AttachmentRules.NormalizeMediaType(mediaType);

        Assert.Equal(expected, normalized);
    }

    [Theory]
    [InlineData("application/x-msdownload")]
    [InlineData("image/svg+xml")]
    [InlineData(" ")]
    [InlineData(null)]
    public void NormalizeMediaTypeRejectsUnknownTypes(string? mediaType)
    {
        var error = Assert.Throws<FleetException>(() => AttachmentRules.NormalizeMediaType(mediaType));

        Assert.Equal("invalid_attachment_type", error.Code);
    }

    [Fact]
    public void ValidateSizeAcceptsTheDocumentedLimit()
    {
        AttachmentRules.ValidateSize(AttachmentRules.MaxByteSize);
    }

    [Fact]
    public void ValidateSizeRejectsOversizeContent()
    {
        var error = Assert.Throws<FleetException>(
            () => AttachmentRules.ValidateSize(AttachmentRules.MaxByteSize + 1));

        Assert.Equal("attachment_too_large", error.Code);
    }

    [Fact]
    public void ValidateSizeRejectsNegativeContent()
    {
        var error = Assert.Throws<FleetException>(() => AttachmentRules.ValidateSize(-1));

        Assert.Equal("invalid_attachment_size", error.Code);
    }

    [Fact]
    public void AllowedMediaTypeNamesExposeTheDocumentedAllowList()
    {
        Assert.Contains("image/png", AttachmentRules.AllowedMediaTypeNames);
        Assert.Contains("text/plain", AttachmentRules.AllowedMediaTypeNames);
        Assert.DoesNotContain("application/x-msdownload", AttachmentRules.AllowedMediaTypeNames);
    }

    [Fact]
    public void ComputeSha256UsesStableHexDigest()
    {
        var digest = AttachmentRules.ComputeSha256("abc"u8.ToArray());

        Assert.Equal(
            "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad",
            digest);
    }

    [Fact]
    public void StoragePathUsesOpaqueAttachmentIds()
    {
        var path = AttachmentRules.StoragePath("T-0001", "A-abc");

        Assert.Equal(".fleet/attachments/T-0001/A-abc", path);
    }

    [Fact]
    public void EnsureContainedAcceptsPathsUnderTheRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "attachments-root");
        var path = Path.Combine(root, "T-0001", "A-abc");

        AttachmentRules.EnsureContained(root, path);
    }

    [Fact]
    public void EnsureContainedRejectsPathsOutsideTheRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "attachments-root");
        var path = Path.Combine(Path.GetTempPath(), "elsewhere", "A-abc");

        var error = Assert.Throws<FleetException>(
            () => AttachmentRules.EnsureContained(root, path));

        Assert.Equal("invalid_attachment_path", error.Code);
    }

    [Theory]
    [InlineData("../escape")]
    [InlineData("/escape")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData(" ")]
    [InlineData(null)]
    public void ValidateSegmentRejectsUnsafeTaskAndAttachmentIds(string? value)
    {
        var error = Assert.Throws<FleetException>(
            () => AttachmentRules.ValidateSegment(value, "task id"));

        Assert.Equal("invalid_attachment_path", error.Code);
    }

    [Fact]
    public void ValidateSegmentAcceptsPlainBoardIds()
    {
        var value = AttachmentRules.ValidateSegment("T-0001", "task id");

        Assert.Equal("T-0001", value);
    }

    [Theory]
    [InlineData("T-0001", false)]
    [InlineData("A-abc123", true)]
    [InlineData("A-", false)]
    [InlineData("A-bad_name", false)]
    [InlineData("bad", false)]
    [InlineData("", false)]
    public void IsAttachmentIdChecksTheOpaqueIdentifierShape(string value, bool expected)
    {
        var result = AttachmentRules.IsAttachmentId(value);

        Assert.Equal(expected, result);
    }

    [Fact]
    public void AddAttachmentWritesBytesAndPersistsMetadata()
    {
        var store = new RecordingAttachmentStore();
        var board = FleetBoard.Open(_root, store);
        var bytes = "hello attachment"u8.ToArray();

        var attachment = board.AddAttachment(Request(bytes, fileName: "note.txt"));

        Assert.Equal("note.txt", attachment.OriginalFileName);
        Assert.Equal("note.txt", attachment.DisplayName);
        Assert.Equal("text/plain", attachment.MediaType);
        Assert.Equal(bytes.LongLength, attachment.ByteSize);
        Assert.Equal(AttachmentRules.ComputeSha256(bytes), attachment.Sha256);
        Assert.Equal(AttachmentRules.StoragePath(_task.Id, attachment.Id), attachment.StoragePath);
        Assert.Equal(bytes, store.Files[(_task.Id, attachment.Id)]);
        Assert.Equal(attachment.Id, Assert.Single(board.ListAttachments(_task.Id)).Id);
    }

    [Fact]
    public void AddAttachmentStoresAnEmptyFileWithZeroBytes()
    {
        var attachment = _board.AddAttachment(Request([], fileName: "empty.txt"));

        Assert.Equal(0, attachment.ByteSize);
        Assert.Empty(_board.OpenAttachment(_task.Id, attachment.Id));
    }

    [Fact]
    public void AddAttachmentAllowsDuplicateFileNamesWithDistinctIds()
    {
        var store = new RecordingAttachmentStore();
        var board = FleetBoard.Open(_root, store);
        var first = board.AddAttachment(Request("one"u8.ToArray(), fileName: "same.txt"));

        var second = board.AddAttachment(Request("two"u8.ToArray(), fileName: "same.txt"));

        Assert.NotEqual(first.Id, second.Id);
        Assert.Equal("same.txt", second.OriginalFileName);
        Assert.Equal(2, board.ListAttachments(_task.Id).Count);
        Assert.Equal(2, store.Files.Count);
    }

    [Fact]
    public void AddAttachmentRejectsOversizeContentBeforeWriting()
    {
        var store = new RecordingAttachmentStore();
        var board = FleetBoard.Open(_root, store);

        var error = Assert.Throws<FleetException>(
            () => board.AddAttachment(Request(new byte[AttachmentRules.MaxByteSize + 1])));

        Assert.Equal("attachment_too_large", error.Code);
        Assert.Empty(store.Files);
    }

    [Fact]
    public void AddAttachmentRejectsInvalidMediaTypeBeforeWriting()
    {
        var store = new RecordingAttachmentStore();
        var board = FleetBoard.Open(_root, store);

        var error = Assert.Throws<FleetException>(
            () => board.AddAttachment(Request("data"u8.ToArray(), mediaType: "application/x-msdownload")));

        Assert.Equal("invalid_attachment_type", error.Code);
        Assert.Empty(store.Files);
    }

    [Fact]
    public void AddAttachmentRejectsTraversalFileNameBeforeWriting()
    {
        var store = new RecordingAttachmentStore();
        var board = FleetBoard.Open(_root, store);

        var error = Assert.Throws<FleetException>(
            () => board.AddAttachment(Request("data"u8.ToArray(), fileName: "../../escape.txt")));

        Assert.Equal("invalid_attachment_name", error.Code);
        Assert.Empty(store.Files);
    }

    [Fact]
    public void AddAttachmentRequiresContent()
    {
        var store = new RecordingAttachmentStore();
        var board = FleetBoard.Open(_root, store);

        var error = Assert.Throws<FleetException>(() => board.AddAttachment(new AddAttachmentRequest
        {
            TaskId = _task.Id,
            FileName = "note.txt",
            MediaType = "text/plain",
            Content = null!,
        }));

        Assert.Equal("invalid_attachment_content", error.Code);
        Assert.Empty(store.Files);
    }

    [Fact]
    public void AddAttachmentRequiresAKnownTask()
    {
        var store = new RecordingAttachmentStore();
        var board = FleetBoard.Open(_root, store);

        var error = Assert.Throws<FleetException>(
            () => board.AddAttachment(Request("data"u8.ToArray(), taskId: "T-9999")));

        Assert.Equal("unknown_task", error.Code);
        Assert.Empty(store.Files);
    }

    [Fact]
    public void ListAttachmentsRequiresAKnownTask()
    {
        var error = Assert.Throws<FleetException>(() => _board.ListAttachments("T-9999"));

        Assert.Equal("unknown_task", error.Code);
    }

    [Fact]
    public void OpenAttachmentReadsThroughTheReadPort()
    {
        var store = new RecordingAttachmentStore();
        var board = FleetBoard.Open(_root, store);
        var bytes = "open me"u8.ToArray();
        var attachment = board.AddAttachment(Request(bytes));

        var opened = board.OpenAttachment(_task.Id, attachment.Id);

        Assert.Equal(bytes, opened);
    }

    [Fact]
    public void OpenAttachmentReportsIntegrityWhenTheFileIsMissing()
    {
        var store = new RecordingAttachmentStore();
        var board = FleetBoard.Open(_root, store);
        var attachment = board.AddAttachment(Request("gone"u8.ToArray()));
        _ = store.Files.Remove((_task.Id, attachment.Id));

        var error = Assert.Throws<FleetException>(
            () => board.OpenAttachment(_task.Id, attachment.Id));

        Assert.Equal("attachment_integrity", error.Code);
        Assert.Single(board.ListAttachments(_task.Id));
    }

    [Fact]
    public void OpenAttachmentReportsIntegrityWhenTheSizeChanged()
    {
        var store = new RecordingAttachmentStore();
        var board = FleetBoard.Open(_root, store);
        var attachment = board.AddAttachment(Request("original"u8.ToArray()));
        store.Files[(_task.Id, attachment.Id)] = "short"u8.ToArray();

        var error = Assert.Throws<FleetException>(
            () => board.OpenAttachment(_task.Id, attachment.Id));

        Assert.Equal("attachment_integrity", error.Code);
    }

    [Fact]
    public void OpenAttachmentReportsIntegrityWhenTheDigestChanged()
    {
        var store = new RecordingAttachmentStore();
        var board = FleetBoard.Open(_root, store);
        var attachment = board.AddAttachment(Request("original"u8.ToArray()));
        store.Files[(_task.Id, attachment.Id)] = "tampered"u8.ToArray();

        var error = Assert.Throws<FleetException>(
            () => board.OpenAttachment(_task.Id, attachment.Id));

        Assert.Equal("attachment_integrity", error.Code);
    }

    [Fact]
    public void OpenAttachmentRejectsAnUnexpectedStoragePath()
    {
        var store = new RecordingAttachmentStore();
        var board = FleetBoard.Open(_root, store);
        var attachment = board.AddAttachment(Request("data"u8.ToArray()));
        using (var database = new FleetDbContextFactory(_root).Create())
        {
            var entity = database.Attachments.Single(item => item.Id == attachment.Id);
            entity.StoragePath = ".fleet/attachments/T-9999/" + attachment.Id;
            database.SaveChanges();
        }

        var error = Assert.Throws<FleetException>(
            () => board.OpenAttachment(_task.Id, attachment.Id));

        Assert.Equal("attachment_integrity", error.Code);
    }

    [Fact]
    public void OpenAttachmentRequiresAKnownAttachment()
    {
        var error = Assert.Throws<FleetException>(
            () => _board.OpenAttachment(_task.Id, "A-missing"));

        Assert.Equal("unknown_attachment", error.Code);
    }

    [Fact]
    public void RemoveAttachmentDeletesBytesAndMetadata()
    {
        var store = new RecordingAttachmentStore();
        var board = FleetBoard.Open(_root, store);
        var attachment = board.AddAttachment(Request("remove me"u8.ToArray()));

        board.RemoveAttachment(_task.Id, attachment.Id);

        Assert.Empty(board.ListAttachments(_task.Id));
        Assert.Empty(store.Files);
        Assert.Contains((_task.Id, attachment.Id), store.Removed);
    }

    [Fact]
    public void RemoveAttachmentReportsIntegrityWhenTheFileIsMissing()
    {
        var store = new RecordingAttachmentStore();
        var board = FleetBoard.Open(_root, store);
        var attachment = board.AddAttachment(Request("remove me"u8.ToArray()));
        _ = store.Files.Remove((_task.Id, attachment.Id));

        var error = Assert.Throws<FleetException>(
            () => board.RemoveAttachment(_task.Id, attachment.Id));

        Assert.Equal("attachment_integrity", error.Code);
        Assert.Single(board.ListAttachments(_task.Id));
    }

    [Fact]
    public void RemoveAttachmentRequiresAKnownTask()
    {
        var error = Assert.Throws<FleetException>(() => _board.RemoveAttachment("T-9999", "A-missing"));

        Assert.Equal("unknown_task", error.Code);
    }

    [Fact]
    public void RemoveAttachmentRequiresAKnownAttachment()
    {
        var error = Assert.Throws<FleetException>(() => _board.RemoveAttachment(_task.Id, "A-missing"));

        Assert.Equal("unknown_attachment", error.Code);
    }

    [Fact]
    public void CleanupAttachmentsRemovesOrphanFilesAndReportsMissingRecords()
    {
        var store = new RecordingAttachmentStore();
        var board = FleetBoard.Open(_root, store);
        var kept = board.AddAttachment(Request("keep"u8.ToArray(), fileName: "keep.txt"));
        var missing = board.AddAttachment(Request("missing"u8.ToArray(), fileName: "missing.txt"));
        _ = store.Files.Remove((_task.Id, missing.Id));
        store.Files[("T-9999", "A-orphan")] = "orphan"u8.ToArray();
        store.Directories.Add("T-9999");

        var result = board.CleanupAttachments();

        Assert.Equal(1, result.RemovedFiles);
        Assert.Equal(0, result.RemovedRecords);
        Assert.Contains(missing.Id, result.MissingFiles);
        Assert.True(store.Files.ContainsKey((_task.Id, kept.Id)));
        Assert.False(store.Files.ContainsKey(("T-9999", "A-orphan")));
    }

    [Fact]
    public void CleanupAttachmentsRemovesRecordsForDeletedTasks()
    {
        var store = new RecordingAttachmentStore();
        var board = FleetBoard.Open(_root, store);
        _ = board.AddAttachment(Request("orphan"u8.ToArray()));
        using (var database = new FleetDbContextFactory(_root).Create())
        {
            database.Tasks.Remove(database.Tasks.Single(task => task.Id == _task.Id));
            database.SaveChanges();
        }

        var result = board.CleanupAttachments();

        Assert.Equal(1, result.RemovedRecords);
        Assert.Equal(1, result.RemovedFiles);
        Assert.Empty(store.Files);
        using var check = new FleetDbContextFactory(_root).Create();
        Assert.Empty(check.Attachments);
        Assert.Null(check.Tasks.SingleOrDefault(task => task.Id == _task.Id));
    }

    [Fact]
    public void CleanupAttachmentsPrunesEmptyDirectories()
    {
        var store = new RecordingAttachmentStore();
        var board = FleetBoard.Open(_root, store);
        store.Directories.Add("T-8888");

        var result = board.CleanupAttachments();

        Assert.Equal(1, result.RemovedDirectories);
        Assert.Contains("T-8888", store.Pruned);
    }

    [Fact]
    public void ArchivingATaskKeepsItsAttachments()
    {
        var bytes = "archived bytes"u8.ToArray();
        var attachment = _board.AddAttachment(Request(bytes, fileName: "archived.txt"));
        _ = _board.CancelTask(_task.Id, "obsolete");

        _ = _board.ArchiveTask(_task.Id, "obsolete");

        var listed = Assert.Single(_board.ListAttachments(_task.Id));
        Assert.Equal(attachment.Id, listed.Id);
        Assert.Equal(bytes, _board.OpenAttachment(_task.Id, attachment.Id));
    }

    [Fact]
    public void AddedAttachmentAppearsAfterBoardRestart()
    {
        var attachment = _board.AddAttachment(Request("persist"u8.ToArray(), fileName: "persist.txt"));

        var reopened = FleetBoard.Open(_root);

        var listed = Assert.Single(reopened.ListAttachments(_task.Id));
        Assert.Equal(attachment.Id, listed.Id);
        Assert.Equal("persist.txt", listed.OriginalFileName);
    }

    [Fact]
    public void AddedAttachmentBytesOpenAfterBoardRestart()
    {
        var bytes = "persist bytes"u8.ToArray();
        var attachment = _board.AddAttachment(Request(bytes, fileName: "persist.txt"));

        var reopened = FleetBoard.Open(_root);

        Assert.Equal(bytes, reopened.OpenAttachment(_task.Id, attachment.Id));
    }

    [Fact]
    public void RemovedAttachmentStaysRemovedAfterBoardRestart()
    {
        var attachment = _board.AddAttachment(Request("temporary"u8.ToArray()));
        _board.RemoveAttachment(_task.Id, attachment.Id);

        var reopened = FleetBoard.Open(_root);

        Assert.Empty(reopened.ListAttachments(_task.Id));
    }

    private AddAttachmentRequest Request(
        byte[] content,
        string taskId = "",
        string fileName = "report.txt",
        string mediaType = "text/plain") => new()
        {
            TaskId = taskId.Length == 0 ? _task.Id : taskId,
            FileName = fileName,
            MediaType = mediaType,
            Content = content,
        };

    private sealed class RecordingAttachmentStore : IAttachmentFileStore
    {
        public Dictionary<(string TaskId, string AttachmentId), byte[]> Files { get; } = [];
        public List<(string TaskId, string AttachmentId)> Removed { get; } = [];
        public List<string> Pruned { get; } = [];
        public HashSet<string> Directories { get; } = new(StringComparer.Ordinal);

        public void Write(string taskId, string attachmentId, byte[] content)
        {
            Files[(taskId, attachmentId)] = content.ToArray();
            Directories.Add(taskId);
        }

        public byte[] Read(string taskId, string attachmentId)
        {
            if (!Files.TryGetValue((taskId, attachmentId), out var content))
            {
                throw new FleetException("attachment file is missing", "attachment_integrity");
            }

            return content;
        }

        public bool Exists(string taskId, string attachmentId) =>
            Files.ContainsKey((taskId, attachmentId));

        public void Remove(string taskId, string attachmentId)
        {
            if (!Files.Remove((taskId, attachmentId)))
            {
                throw new FleetException("attachment file is missing", "attachment_integrity");
            }

            Removed.Add((taskId, attachmentId));
        }

        public IReadOnlyList<AttachmentFileEntry> ListFiles() =>
            Files.Keys
                .Select(static key => new AttachmentFileEntry(key.TaskId, key.AttachmentId))
                .ToArray();

        public IReadOnlyList<string> ListTaskDirectories() =>
            Directories.Order(StringComparer.Ordinal).ToArray();

        public bool PruneEmptyTaskDirectory(string taskId)
        {
            if (Files.Keys.Any(key => key.TaskId == taskId))
            {
                return false;
            }

            Pruned.Add(taskId);
            return Directories.Remove(taskId);
        }
    }
}
