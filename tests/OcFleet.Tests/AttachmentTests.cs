using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using OcFleet.Core;

namespace OcFleet.Tests;

/// <summary>
/// State-based unit tests cover attachment metadata validation. Collaboration
/// tests drive board commands and queries through a narrow in-memory attachment
/// port, while the restart and schema-upgrade tests use the real board database
/// and filesystem adapter.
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
        _board = TestBoards.Open(_root);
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
        FleetException error = Assert.Throws<FleetException>(() => AttachmentRules.ValidateFileName(fileName));

        Assert.Equal("invalid_attachment_name", error.Code);
    }

    [Fact]
    public void ValidateFileNameKeepsTheOriginalNameAsMetadata()
    {
        const string name = "Quarterly report (final).txt";

        var validated = AttachmentRules.ValidateFileName(name);

        Assert.Equal(name, validated);
    }

    [Fact]
    public void ValidateFileNameAcceptsTheMaximumLength()
    {
        var name = new string('a', AttachmentRules.MaxFileNameLength);

        var validated = AttachmentRules.ValidateFileName(name);

        Assert.Equal(name, validated);
        Assert.Equal(255, AttachmentRules.MaxFileNameLength);
    }

    [Fact]
    public void ValidateFileNameRejectsNamesOverTheMaximumLength()
    {
        var name = new string('a', AttachmentRules.MaxFileNameLength + 1);

        FleetException error = Assert.Throws<FleetException>(() => AttachmentRules.ValidateFileName(name));

        Assert.Equal("invalid_attachment_name", error.Code);
    }

    [Theory]
    [InlineData("report\tfinal:2026?.txt", "report_final_2026_.txt")]
    [InlineData("a/b.txt", "a_b.txt")]
    [InlineData("  spaced.txt  ", "spaced.txt")]
    [InlineData(".", "attachment")]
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
    [InlineData("image/svg+xml", "image/svg+xml")]
    public void NormalizeMediaTypeAcceptsAllowedTypes(string mediaType, string expected)
    {
        var normalized = AttachmentRules.NormalizeMediaType(mediaType);

        Assert.Equal(expected, normalized);
    }

    [Theory]
    [InlineData("application/x-msdownload")]
    [InlineData(" ")]
    [InlineData(null)]
    public void NormalizeMediaTypeRejectsUnknownTypes(string? mediaType)
    {
        FleetException error = Assert.Throws<FleetException>(() => AttachmentRules.NormalizeMediaType(mediaType));

        Assert.Equal("invalid_attachment_type", error.Code);
    }

    [Fact]
    public void AddAttachmentAcceptsBeforeAndAfterSvgScreenshotsAsVisualEvidence()
    {
        FleetTask visual = _board.AddTask(new AddTaskRequest { Title = "visual host", Tags = ["visual"] });
        var bytes = System.Text.Encoding.UTF8.GetBytes(
            """<svg xmlns="http://www.w3.org/2000/svg" width="10" height="10"><text x="1" y="1" xml:space="preserve"> a </text></svg>""");

        FleetAttachment[] added = new[]
        {
            _board.AddAttachment(Request(bytes, visual.Id, "before.svg", "image/svg+xml")),
            _board.AddAttachment(Request(bytes, visual.Id, "after.svg", "image/svg+xml")),
        };

        Assert.All(added, attachment => Assert.Equal(bytes, _board.OpenAttachment(visual.Id, attachment.Id)));
        Assert.Empty(VisualEvidencePolicy.Check(visual, _board.ListAttachments(visual.Id)));
    }

    [Fact]
    public void AddAttachmentRejectsUnsafeSvgWithoutLeavingARecordOrFile()
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(
            """<svg xmlns="http://www.w3.org/2000/svg"><script>alert(1)</script></svg>""");

        FleetException error = Assert.Throws<FleetException>(
            () => _board.AddAttachment(Request(bytes, _task.Id, "before.svg", "image/svg+xml")));

        Assert.Equal("invalid_attachment_content", error.Code);
        Assert.Empty(_board.ListAttachments(_task.Id));
        Assert.False(Directory.Exists(Path.Combine(_root, FleetRoot.FleetDir, AttachmentRules.DirectoryName)));
    }

    [Fact]
    public void AddAttachmentReportsOversizeSvgAsTooLarge()
    {
        var bytes = new byte[AttachmentRules.MaxByteSize + 1];

        FleetException error = Assert.Throws<FleetException>(
            () => _board.AddAttachment(Request(bytes, _task.Id, "before.svg", "image/svg+xml")));

        Assert.Equal("attachment_too_large", error.Code);
    }

    [Fact]
    public void ValidateSizeAcceptsTheDocumentedLimit()
    {
        AttachmentRules.ValidateSize(AttachmentRules.MaxByteSize);

        Assert.Equal(10 * 1024 * 1024, AttachmentRules.MaxByteSize);
    }

    [Fact]
    public void ValidateSizeRejectsOversizeContent()
    {
        FleetException error = Assert.Throws<FleetException>(
            () => AttachmentRules.ValidateSize(AttachmentRules.MaxByteSize + 1));

        Assert.Equal("attachment_too_large", error.Code);
    }

    [Fact]
    public void ValidateSizeRejectsNegativeContent()
    {
        FleetException error = Assert.Throws<FleetException>(() => AttachmentRules.ValidateSize(-1));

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
    public void AllowedMediaTypeNamesReturnsAReadOnlyCopy()
    {
        var names = (ICollection<string>)AttachmentRules.AllowedMediaTypeNames;

        NotSupportedException error = Assert.Throws<NotSupportedException>(
            () => names.Add("application/x-msdownload"));

        Assert.NotEmpty(error.Message);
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

        Assert.StartsWith(
            Path.GetFullPath(root) + Path.DirectorySeparatorChar,
            Path.GetFullPath(path),
            StringComparison.Ordinal);
    }

    [Fact]
    public void EnsureContainedRejectsPathsOutsideTheRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "attachments-root");
        var path = Path.Combine(Path.GetTempPath(), "elsewhere", "A-abc");

        FleetException error = Assert.Throws<FleetException>(
            () => AttachmentRules.EnsureContained(root, path));

        Assert.Equal("invalid_attachment_path", error.Code);
    }

    [Theory]
    [InlineData("../escape")]
    [InlineData("/escape")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("a\0b")]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData(" ")]
    [InlineData(null)]
    public void ValidateSegmentRejectsUnsafeTaskAndAttachmentIds(string? value)
    {
        FleetException error = Assert.Throws<FleetException>(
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
    [InlineData("T-0001", true)]
    [InlineData("bad\\name", false)]
    [InlineData("a\0b", false)]
    [InlineData("../escape", false)]
    [InlineData("/escape", false)]
    [InlineData(".", false)]
    [InlineData("..", false)]
    [InlineData(" ", false)]
    [InlineData(null, false)]
    public void IsSafeSegmentChecksEveryGuard(string? value, bool expected)
    {
        var result = AttachmentRules.IsSafeSegment(value!);

        Assert.Equal(expected, result);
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
        FleetBoard board = TestBoards.Open(_root, store);
        var bytes = "hello attachment"u8.ToArray();

        FleetAttachment attachment = board.AddAttachment(Request(bytes, fileName: "note.txt"));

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
    public void AddAttachmentPersistsTheRecordBeforeWritingBytes()
    {
        var store = new RecordingAttachmentStore();
        FleetBoard board = TestBoards.Open(_root, store);
        var recordVisible = false;
        store.OnWrite = () =>
        {
            using FleetDbContext database = new FleetDbContextFactory(_root).Create();
            recordVisible = database.Attachments.AsNoTracking().Any(
                attachment => attachment.TaskId == _task.Id);
        };

        FleetAttachment attachment = board.AddAttachment(Request("ordered"u8.ToArray()));

        Assert.True(recordVisible);
        Assert.Equal(attachment.Id, Assert.Single(board.ListAttachments(_task.Id)).Id);
    }

    [Fact]
    public void AddAttachmentRemovesTheRecordWhenTheByteWriteFails()
    {
        var store = new RecordingAttachmentStore
        {
            WriteError = new FleetException("disk full", "attachment_io"),
        };
        FleetBoard board = TestBoards.Open(_root, store);

        FleetException error = Assert.Throws<FleetException>(
            () => board.AddAttachment(Request("fail"u8.ToArray())));

        Assert.Equal("attachment_io", error.Code);
        Assert.Empty(board.ListAttachments(_task.Id));
        Assert.Empty(store.Files);
    }

    [Fact]
    public void AddAttachmentStoresAnEmptyFileWithZeroBytes()
    {
        FleetAttachment attachment = _board.AddAttachment(Request([], fileName: "empty.txt"));

        Assert.Equal(0, attachment.ByteSize);
        Assert.Empty(_board.OpenAttachment(_task.Id, attachment.Id));
    }

    [Fact]
    public void AddAttachmentAllowsDuplicateFileNamesWithDistinctIds()
    {
        var store = new RecordingAttachmentStore();
        FleetBoard board = TestBoards.Open(_root, store);
        FleetAttachment first = board.AddAttachment(Request("one"u8.ToArray(), fileName: "same.txt"));

        FleetAttachment second = board.AddAttachment(Request("two"u8.ToArray(), fileName: "same.txt"));

        Assert.NotEqual(first.Id, second.Id);
        Assert.Equal("same.txt", second.OriginalFileName);
        Assert.Equal(2, board.ListAttachments(_task.Id).Count);
        Assert.Equal(2, store.Files.Count);
    }

    [Fact]
    public void AddAttachmentRejectsOversizeContentBeforeWriting()
    {
        var store = new RecordingAttachmentStore();
        FleetBoard board = TestBoards.Open(_root, store);

        FleetException error = Assert.Throws<FleetException>(
            () => board.AddAttachment(Request(new byte[AttachmentRules.MaxByteSize + 1])));

        Assert.Equal("attachment_too_large", error.Code);
        Assert.Empty(store.Files);
    }

    [Fact]
    public void AddAttachmentRejectsInvalidMediaTypeBeforeWriting()
    {
        var store = new RecordingAttachmentStore();
        FleetBoard board = TestBoards.Open(_root, store);

        FleetException error = Assert.Throws<FleetException>(
            () => board.AddAttachment(Request("data"u8.ToArray(), mediaType: "application/x-msdownload")));

        Assert.Equal("invalid_attachment_type", error.Code);
        Assert.Empty(store.Files);
    }

    [Fact]
    public void AddAttachmentRejectsTraversalFileNameBeforeWriting()
    {
        var store = new RecordingAttachmentStore();
        FleetBoard board = TestBoards.Open(_root, store);

        FleetException error = Assert.Throws<FleetException>(
            () => board.AddAttachment(Request("data"u8.ToArray(), fileName: "../../escape.txt")));

        Assert.Equal("invalid_attachment_name", error.Code);
        Assert.Empty(store.Files);
    }

    [Fact]
    public void AddAttachmentAcceptsTheMaximumFileNameAndDisplayNameLength()
    {
        var store = new RecordingAttachmentStore();
        FleetBoard board = TestBoards.Open(_root, store);
        var fileName = new string('a', AttachmentRules.MaxFileNameLength);

        FleetAttachment attachment = board.AddAttachment(Request("data"u8.ToArray(), fileName: fileName));

        Assert.Equal(fileName, attachment.OriginalFileName);
        Assert.Equal(AttachmentRules.MaxFileNameLength, attachment.DisplayName.Length);
    }

    [Fact]
    public void AddAttachmentRejectsOverlongFileNameBeforeWriting()
    {
        var store = new RecordingAttachmentStore();
        FleetBoard board = TestBoards.Open(_root, store);
        var fileName = new string('a', AttachmentRules.MaxFileNameLength + 1);

        FleetException error = Assert.Throws<FleetException>(
            () => board.AddAttachment(Request("data"u8.ToArray(), fileName: fileName)));

        Assert.Equal("invalid_attachment_name", error.Code);
        Assert.Empty(store.Files);
    }

    [Fact]
    public void AddAttachmentRequiresContent()
    {
        var store = new RecordingAttachmentStore();
        FleetBoard board = TestBoards.Open(_root, store);

        FleetException error = Assert.Throws<FleetException>(() => board.AddAttachment(new AddAttachmentRequest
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
        FleetBoard board = TestBoards.Open(_root, store);

        FleetException error = Assert.Throws<FleetException>(
            () => board.AddAttachment(Request("data"u8.ToArray(), taskId: "T-9999")));

        Assert.Equal("unknown_task", error.Code);
        Assert.Empty(store.Files);
    }

    [Fact]
    public void ListAttachmentsRequiresAKnownTask()
    {
        FleetException error = Assert.Throws<FleetException>(() => _board.ListAttachments("T-9999"));

        Assert.Equal("unknown_task", error.Code);
    }

    [Fact]
    public void OpenAttachmentReadsThroughTheReadPort()
    {
        var store = new RecordingAttachmentStore();
        FleetBoard board = TestBoards.Open(_root, store);
        var bytes = "open me"u8.ToArray();
        FleetAttachment attachment = board.AddAttachment(Request(bytes));

        var opened = board.OpenAttachment(_task.Id, attachment.Id);

        Assert.Equal(bytes, opened);
    }

    [Fact]
    public void OpenAttachmentReportsIntegrityWhenTheFileIsMissing()
    {
        var store = new RecordingAttachmentStore();
        FleetBoard board = TestBoards.Open(_root, store);
        FleetAttachment attachment = board.AddAttachment(Request("gone"u8.ToArray()));
        _ = store.Files.Remove((_task.Id, attachment.Id));

        FleetException error = Assert.Throws<FleetException>(
            () => board.OpenAttachment(_task.Id, attachment.Id));

        Assert.Equal("attachment_integrity", error.Code);
        Assert.Single(board.ListAttachments(_task.Id));
    }

    [Fact]
    public void OpenAttachmentReportsIntegrityWhenTheSizeChanged()
    {
        var store = new RecordingAttachmentStore();
        FleetBoard board = TestBoards.Open(_root, store);
        FleetAttachment attachment = board.AddAttachment(Request("original"u8.ToArray()));
        store.Files[(_task.Id, attachment.Id)] = "short"u8.ToArray();

        FleetException error = Assert.Throws<FleetException>(
            () => board.OpenAttachment(_task.Id, attachment.Id));

        Assert.Equal("attachment_integrity", error.Code);
    }

    [Fact]
    public void OpenAttachmentReportsIntegrityWhenTheDigestChanged()
    {
        var store = new RecordingAttachmentStore();
        FleetBoard board = TestBoards.Open(_root, store);
        FleetAttachment attachment = board.AddAttachment(Request("original"u8.ToArray()));
        store.Files[(_task.Id, attachment.Id)] = "tampered"u8.ToArray();

        FleetException error = Assert.Throws<FleetException>(
            () => board.OpenAttachment(_task.Id, attachment.Id));

        Assert.Equal("attachment_integrity", error.Code);
    }

    [Fact]
    public void OpenAttachmentRejectsAnUnexpectedStoragePath()
    {
        var store = new RecordingAttachmentStore();
        FleetBoard board = TestBoards.Open(_root, store);
        FleetAttachment attachment = board.AddAttachment(Request("data"u8.ToArray()));
        using (FleetDbContext database = new FleetDbContextFactory(_root).Create())
        {
            AttachmentEntity entity = database.Attachments.Single(item => item.Id == attachment.Id);
            entity.StoragePath = ".fleet/attachments/T-9999/" + attachment.Id;
            database.SaveChanges();
        }

        FleetException error = Assert.Throws<FleetException>(
            () => board.OpenAttachment(_task.Id, attachment.Id));

        Assert.Equal("attachment_integrity", error.Code);
    }

    [Fact]
    public void OpenAttachmentRequiresAKnownAttachment()
    {
        FleetException error = Assert.Throws<FleetException>(
            () => _board.OpenAttachment(_task.Id, "A-missing"));

        Assert.Equal("unknown_attachment", error.Code);
    }

    [Fact]
    public void RemoveAttachmentDeletesMetadataBeforeBytes()
    {
        var store = new RecordingAttachmentStore();
        FleetBoard board = TestBoards.Open(_root, store);
        FleetAttachment attachment = board.AddAttachment(Request("remove me"u8.ToArray()));
        var metadataPresentDuringRemove = true;
        store.OnRemove = () =>
        {
            using FleetDbContext database = new FleetDbContextFactory(_root).Create();
            metadataPresentDuringRemove = database.Attachments.AsNoTracking().Any(
                item => item.Id == attachment.Id);
        };

        board.RemoveAttachment(_task.Id, attachment.Id);

        Assert.False(metadataPresentDuringRemove);
        Assert.Empty(board.ListAttachments(_task.Id));
        Assert.Empty(store.Files);
        Assert.Contains((_task.Id, attachment.Id), store.Removed);
    }

    [Fact]
    public void RemoveAttachmentTreatsAlreadyMissingBytesAsRemoved()
    {
        var store = new RecordingAttachmentStore();
        FleetBoard board = TestBoards.Open(_root, store);
        FleetAttachment attachment = board.AddAttachment(Request("remove me"u8.ToArray()));
        _ = store.Files.Remove((_task.Id, attachment.Id));

        board.RemoveAttachment(_task.Id, attachment.Id);

        Assert.Empty(board.ListAttachments(_task.Id));
        Assert.Empty(store.Files);
    }

    [Fact]
    public void RemoveAttachmentSurfacesByteDeleteFailureAfterMetadataIsGone()
    {
        var store = new RecordingAttachmentStore();
        FleetBoard board = TestBoards.Open(_root, store);
        FleetAttachment attachment = board.AddAttachment(Request("remove me"u8.ToArray()));
        store.RemoveError = new FleetException("locked", "attachment_io");

        FleetException error = Assert.Throws<FleetException>(
            () => board.RemoveAttachment(_task.Id, attachment.Id));

        Assert.Equal("attachment_io", error.Code);
        Assert.Empty(board.ListAttachments(_task.Id));
        Assert.True(store.Files.ContainsKey((_task.Id, attachment.Id)));
    }

    [Fact]
    public void RemoveAttachmentDeletesARecordWithATamperedStoragePath()
    {
        var store = new RecordingAttachmentStore();
        FleetBoard board = TestBoards.Open(_root, store);
        FleetAttachment attachment = board.AddAttachment(Request("tampered"u8.ToArray()));
        using (FleetDbContext database = new FleetDbContextFactory(_root).Create())
        {
            AttachmentEntity record = database.Attachments.Single(item => item.Id == attachment.Id);
            record.StoragePath = $".fleet/attachments/T-9999/{attachment.Id}";
            database.SaveChanges();
        }

        board.RemoveAttachment(_task.Id, attachment.Id);

        Assert.Empty(board.ListAttachments(_task.Id));
        Assert.True(store.Files.ContainsKey((_task.Id, attachment.Id)));
        Assert.Empty(store.Removed);
    }

    [Fact]
    public void RemoveAttachmentRequiresAKnownTask()
    {
        FleetException error = Assert.Throws<FleetException>(() => _board.RemoveAttachment("T-9999", "A-missing"));

        Assert.Equal("unknown_task", error.Code);
    }

    [Fact]
    public void RemoveAttachmentRequiresAKnownAttachment()
    {
        FleetException error = Assert.Throws<FleetException>(() => _board.RemoveAttachment(_task.Id, "A-missing"));

        Assert.Equal("unknown_attachment", error.Code);
    }

    [Fact]
    public void CleanupAttachmentsRemovesOrphanFilesAndReportsMissingRecords()
    {
        var store = new RecordingAttachmentStore();
        FleetBoard board = TestBoards.Open(_root, store);
        FleetAttachment kept = board.AddAttachment(Request("keep"u8.ToArray(), fileName: "keep.txt"));
        FleetAttachment missing = board.AddAttachment(Request("missing"u8.ToArray(), fileName: "missing.txt"));
        _ = store.Files.Remove((_task.Id, missing.Id));
        store.Files[("T-9999", "A-orphan")] = "orphan"u8.ToArray();
        store.Directories.Add("T-9999");

        AttachmentCleanupResult result = board.CleanupAttachments();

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
        FleetBoard board = TestBoards.Open(_root, store);
        _ = board.AddAttachment(Request("orphan"u8.ToArray()));
        using (FleetDbContext database = new FleetDbContextFactory(_root).Create())
        {
            database.Tasks.Remove(database.Tasks.Single(task => task.Id == _task.Id));
            database.SaveChanges();
        }

        AttachmentCleanupResult result = board.CleanupAttachments();

        Assert.Equal(1, result.RemovedRecords);
        Assert.Equal(1, result.RemovedFiles);
        Assert.Empty(store.Files);
        using FleetDbContext check = new FleetDbContextFactory(_root).Create();
        Assert.Empty(check.Attachments);
        Assert.Null(check.Tasks.SingleOrDefault(task => task.Id == _task.Id));
    }

    [Fact]
    public void CleanupAttachmentsPrunesEmptyDirectories()
    {
        var store = new RecordingAttachmentStore();
        FleetBoard board = TestBoards.Open(_root, store);
        store.Directories.Add("T-8888");

        AttachmentCleanupResult result = board.CleanupAttachments();

        Assert.Equal(1, result.RemovedDirectories);
        Assert.Contains("T-8888", store.Pruned);
    }

    [Fact]
    public void CleanupAttachmentsDoesNotRemoveFilesFromAConcurrentAdd()
    {
        var store = new RecordingAttachmentStore();
        FleetBoard board = TestBoards.Open(_root, store);
        _ = board.AddAttachment(Request("seed"u8.ToArray(), fileName: "seed.txt"));
        store.OnListFiles = () =>
            _ = board.AddAttachment(Request("racing"u8.ToArray(), fileName: "racing.txt"));

        AttachmentCleanupResult result = board.CleanupAttachments();

        Assert.Equal(0, result.RemovedFiles);
        Assert.Equal(2, board.ListAttachments(_task.Id).Count);
        Assert.Equal(2, store.Files.Count);
    }

    [Fact]
    public void CleanupAttachmentsContinuesWhenAFileVanishes()
    {
        var store = new RecordingAttachmentStore();
        FleetBoard board = TestBoards.Open(_root, store);
        store.Files[("T-9999", "A-gone")] = "gone"u8.ToArray();
        store.Files[("T-9999", "A-keep")] = "keep"u8.ToArray();
        store.VanishingFiles.Add(("T-9999", "A-gone"));

        AttachmentCleanupResult result = board.CleanupAttachments();

        Assert.Equal(1, result.RemovedFiles);
        Assert.False(store.Files.ContainsKey(("T-9999", "A-gone")));
        Assert.False(store.Files.ContainsKey(("T-9999", "A-keep")));
    }

    [Fact]
    public void CleanupAttachmentsReportsAnUnsafeStoredFilePathAsMissing()
    {
        FleetAttachment attachment = _board.AddAttachment(Request("data"u8.ToArray()));
        var path = Path.Combine(
            _root,
            FleetRoot.FleetDir,
            AttachmentRules.DirectoryName,
            _task.Id,
            attachment.Id);
        File.Delete(path);
        var outside = Path.Combine(_root, "outside.txt");
        File.WriteAllText(outside, "outside");
        File.CreateSymbolicLink(path, outside);

        AttachmentCleanupResult result = _board.CleanupAttachments();

        Assert.Contains(attachment.Id, result.MissingFiles);
        Assert.Equal(0, result.RemovedFiles);
        Assert.Single(_board.ListAttachments(_task.Id));
    }

    [Fact]
    public void CleanupAttachmentsRemovesStaleTemporaryFiles()
    {
        var store = new RecordingAttachmentStore();
        FleetBoard board = TestBoards.Open(_root, store);
        _ = board.AddAttachment(Request("data"u8.ToArray()));
        store.StaleTemporaryFiles.Add(".A-one.abc.tmp");

        AttachmentCleanupResult result = board.CleanupAttachments();

        Assert.Equal(1, result.RemovedTemporaryFiles);
        Assert.Empty(store.StaleTemporaryFiles);
    }

    [Fact]
    public void ArchivingATaskKeepsItsAttachments()
    {
        var bytes = "archived bytes"u8.ToArray();
        FleetAttachment attachment = _board.AddAttachment(Request(bytes, fileName: "archived.txt"));
        _ = _board.CancelTask(_task.Id, "obsolete");

        _ = _board.ArchiveTask(_task.Id, "obsolete");

        FleetAttachment listed = Assert.Single(_board.ListAttachments(_task.Id));
        Assert.Equal(attachment.Id, listed.Id);
        Assert.Equal(bytes, _board.OpenAttachment(_task.Id, attachment.Id));
    }

    [Fact]
    public void AddedAttachmentAppearsAfterBoardRestart()
    {
        FleetAttachment attachment = _board.AddAttachment(Request("persist"u8.ToArray(), fileName: "persist.txt"));

        FleetBoard reopened = TestBoards.Open(_root);

        FleetAttachment listed = Assert.Single(reopened.ListAttachments(_task.Id));
        Assert.Equal(attachment.Id, listed.Id);
        Assert.Equal("persist.txt", listed.OriginalFileName);
    }

    [Fact]
    public void AddedAttachmentBytesOpenAfterBoardRestart()
    {
        var bytes = "persist bytes"u8.ToArray();
        FleetAttachment attachment = _board.AddAttachment(Request(bytes, fileName: "persist.txt"));

        FleetBoard reopened = TestBoards.Open(_root);

        Assert.Equal(bytes, reopened.OpenAttachment(_task.Id, attachment.Id));
    }

    [Fact]
    public void RemovedAttachmentStaysRemovedAfterBoardRestart()
    {
        FleetAttachment attachment = _board.AddAttachment(Request("temporary"u8.ToArray()));
        _board.RemoveAttachment(_task.Id, attachment.Id);

        FleetBoard reopened = TestBoards.Open(_root);

        Assert.Empty(reopened.ListAttachments(_task.Id));
    }

    [Fact]
    public void AddingToALegacyBoardUpgradesTheSchemaAndListsTheAttachment()
    {
        DropAttachmentSchema();
        FleetBoard upgraded = TestBoards.Open(_root);

        FleetAttachment attachment = upgraded.AddAttachment(Request("legacy"u8.ToArray(), fileName: "legacy.txt"));

        FleetAttachment listed = Assert.Single(upgraded.ListAttachments(_task.Id));
        Assert.Equal(attachment.Id, listed.Id);
        Assert.Equal("legacy.txt", listed.OriginalFileName);
    }

    [Fact]
    public void OpeningBytesFromALegacyBoardRoundTripsTheContent()
    {
        DropAttachmentSchema();
        FleetBoard upgraded = TestBoards.Open(_root);
        FleetAttachment attachment = upgraded.AddAttachment(Request("legacy bytes"u8.ToArray(), fileName: "legacy.txt"));

        var content = upgraded.OpenAttachment(_task.Id, attachment.Id);

        Assert.Equal("legacy bytes"u8.ToArray(), content);
    }

    [Fact]
    public void RemovingFromALegacyBoardDeletesTheRecord()
    {
        DropAttachmentSchema();
        FleetBoard upgraded = TestBoards.Open(_root);
        FleetAttachment attachment = upgraded.AddAttachment(Request("legacy remove"u8.ToArray(), fileName: "legacy.txt"));

        upgraded.RemoveAttachment(_task.Id, attachment.Id);

        Assert.Empty(upgraded.ListAttachments(_task.Id));
    }

    [Fact]
    public void OpeningALegacyBoardTwiceIsIdempotent()
    {
        DropAttachmentSchema();
        _ = TestBoards.Open(_root);

        _ = TestBoards.Open(_root);

        using FleetDbContext database = new FleetDbContextFactory(_root).Create();
        Assert.True(database.Database.CanConnect());
        Assert.Empty(database.Attachments);
        Assert.Equal(
            [
                "id",
                "task_id",
                "original_file_name",
                "display_name",
                "media_type",
                "byte_size",
                "sha256",
                "created_at",
                "storage_path",
            ],
            database.Database
                .SqlQueryRaw<string>("SELECT name AS \"Value\" FROM pragma_table_info('attachments') ORDER BY cid")
                .ToArray());
        Assert.Equal(
            ["idx_attachments_task"],
            database.Database
                .SqlQueryRaw<string>(
                    "SELECT name AS \"Value\" FROM pragma_index_list('attachments') WHERE name = 'idx_attachments_task'")
                .ToArray());
    }

    private void DropAttachmentSchema()
    {
        using FleetDbContext database = new FleetDbContextFactory(_root).Create();
        database.Database.ExecuteSqlRaw("DROP INDEX IF EXISTS idx_attachments_task");
        database.Database.ExecuteSqlRaw("DROP TABLE attachments");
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
        public HashSet<string> Directories { get; } = [with(StringComparer.Ordinal)];
        public HashSet<(string TaskId, string AttachmentId)> VanishingFiles { get; } = [];
        public List<string> StaleTemporaryFiles { get; } = [];
        public Action? OnWrite { get; set; }
        public Action? OnRemove { get; set; }
        public Action? OnListFiles { get; set; }
        public FleetException? WriteError { get; set; }
        public FleetException? RemoveError { get; set; }

        public void Write(string taskId, string attachmentId, byte[] content)
        {
            OnWrite?.Invoke();
            if (WriteError is not null)
            {
                throw WriteError;
            }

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
            OnRemove?.Invoke();
            if (VanishingFiles.Remove((taskId, attachmentId)))
            {
                _ = Files.Remove((taskId, attachmentId));
                throw new FleetException("attachment file is missing", "attachment_integrity");
            }

            if (RemoveError is not null)
            {
                throw RemoveError;
            }

            if (!Files.Remove((taskId, attachmentId)))
            {
                throw new FleetException("attachment file is missing", "attachment_integrity");
            }

            Removed.Add((taskId, attachmentId));
        }

        public IReadOnlyList<AttachmentFileEntry> ListFiles()
        {
            OnListFiles?.Invoke();
            return Files.Keys
                .Select(static key => new AttachmentFileEntry(key.TaskId, key.AttachmentId))
                .ToArray();
        }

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

        public int RemoveStaleTemporaryFiles(DateTimeOffset olderThan)
        {
            var removed = StaleTemporaryFiles.Count;
            StaleTemporaryFiles.Clear();
            return removed;
        }
    }
}
