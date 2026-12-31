using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using OcFleet.Core;
using OcFleet.Engine;

namespace OcFleet.Tests;

/// <summary>
/// Contract tests of stored run receipts over the real board database, attachment files, and
/// backup archives, plus state-based unit tests of the single-artifact verification.
/// </summary>
public sealed class VmEvidenceTests : IDisposable
{
    private const string Head = "0123456789abcdef0123456789abcdef01234567";
    private const string OtherHead = "1123456789abcdef0123456789abcdef01234567";
    private const string Artifact = "after-panel.png";
    private const string Rows = "SELECT COUNT(*) FROM attachment_vm_receipts";
    private const string CanonicalReceiptSchema =
        """CREATE TABLE "attachment_vm_receipts" ( "attachment_id" TEXT NOT NULL PRIMARY KEY, "task_id" TEXT NOT NULL, "artifact_name" TEXT NOT NULL, "head_sha" TEXT NOT NULL, "receipt" BLOB NOT NULL, "signature" BLOB NOT NULL, "selection" BLOB NOT NULL )""";

    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1];
    private static readonly byte[] Png2 = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 2];

    private static readonly Dictionary<string, string> TamperingStatements = new(StringComparer.Ordinal)
    {
        ["signature"] = "UPDATE attachment_vm_receipts SET signature = x'3006020101020101'",
        ["head"] = $"UPDATE attachment_vm_receipts SET head_sha = '{OtherHead}'",
        ["orphan"] = "UPDATE attachment_vm_receipts SET attachment_id = 'gone'",
        ["missing-task"] = "DELETE FROM tasks",
        ["unsafe-task"] = "UPDATE attachment_vm_receipts SET task_id = '..'",
        ["unsafe-id"] = "UPDATE attachment_vm_receipts SET attachment_id = '..'",
        ["attachment_id"] = "UPDATE attachment_vm_receipts SET attachment_id = x'00'",
        ["task_id"] = "UPDATE attachment_vm_receipts SET task_id = x'00'",
        ["artifact_name"] = "UPDATE attachment_vm_receipts SET artifact_name = x'00'",
        ["head_sha"] = "UPDATE attachment_vm_receipts SET head_sha = x'00'",
        ["receipt"] = "UPDATE attachment_vm_receipts SET receipt = 'text'",
        ["signature-type"] = "UPDATE attachment_vm_receipts SET signature = 'text'",
        ["selection"] = "UPDATE attachment_vm_receipts SET selection = 'text'",
        ["renamed-case"] = "ALTER TABLE attachment_vm_receipts RENAME TO moved; "
            + "ALTER TABLE moved RENAME TO Attachment_VM_Receipts; UPDATE Attachment_VM_Receipts SET head_sha = 'x'",
        ["view"] = "ALTER TABLE attachment_vm_receipts RENAME TO hidden; "
            + "CREATE VIEW attachment_vm_receipts AS SELECT * FROM hidden",
        ["attachments-view"] = "ALTER TABLE attachments RENAME TO hidden; CREATE VIEW Attachments AS SELECT * FROM hidden",
        ["trigger"] = "CREATE TRIGGER planted AFTER UPDATE ON meta BEGIN "
            + "UPDATE attachment_vm_receipts SET head_sha = 'x'; END",
        ["receipt-missing-column"] = "ALTER TABLE attachment_vm_receipts DROP COLUMN selection",
        ["receipt-no-primary-key"] = RecreateReceiptTable(
            "\"attachment_id\" TEXT NOT NULL",
            "\"task_id\" TEXT NOT NULL",
            "\"receipt\" BLOB NOT NULL",
            string.Empty),
        ["receipt-nullable"] = RecreateReceiptTable(
            "\"attachment_id\" TEXT NOT NULL PRIMARY KEY",
            "\"task_id\" TEXT",
            "\"receipt\" BLOB NOT NULL",
            string.Empty),
        ["receipt-wrong-type"] = RecreateReceiptTable(
            "\"attachment_id\" TEXT NOT NULL PRIMARY KEY",
            "\"task_id\" INTEGER NOT NULL",
            "\"receipt\" BLOB NOT NULL",
            string.Empty),
        ["receipt-wrong-key"] = RecreateReceiptTable(
            "\"attachment_id\" TEXT NOT NULL",
            "\"task_id\" TEXT NOT NULL PRIMARY KEY",
            "\"receipt\" BLOB NOT NULL",
            string.Empty),
        ["receipt-composite-key"] = RecreateReceiptTable(
            "\"attachment_id\" TEXT NOT NULL",
            "\"task_id\" TEXT NOT NULL",
            "\"receipt\" BLOB NOT NULL",
            ", PRIMARY KEY (\"attachment_id\", \"task_id\")"),
        ["receipt-extra-column"] = RecreateReceiptTable(
            "\"attachment_id\" TEXT NOT NULL PRIMARY KEY",
            "\"task_id\" TEXT NOT NULL",
            "\"receipt\" BLOB NOT NULL",
            ",\n    \"extra\" TEXT NOT NULL DEFAULT ''"),
        ["receipt-check"] = RecreateReceiptTable(
            "\"attachment_id\" TEXT NOT NULL PRIMARY KEY",
            "\"task_id\" TEXT NOT NULL",
            "\"receipt\" BLOB NOT NULL",
            ",\n    CHECK (\"task_id\" <> 'forbidden')"),
        ["receipt-unique"] = RecreateReceiptTable(
            "\"attachment_id\" TEXT NOT NULL PRIMARY KEY",
            "\"task_id\" TEXT NOT NULL",
            "\"receipt\" BLOB NOT NULL",
            ",\n    UNIQUE (\"task_id\")"),
        ["receipt-index"] = "CREATE UNIQUE INDEX receipt_task ON attachment_vm_receipts(task_id)",
        ["receipt-generated"] = "ALTER TABLE attachment_vm_receipts "
            + "ADD COLUMN extra TEXT GENERATED ALWAYS AS (\"task_id\") VIRTUAL",
    };

    private static string RecreateReceiptTable(
        string attachmentId,
        string taskId,
        string receipt,
        string suffix) =>
        $"""
        CREATE TABLE receipt_copy (
            {attachmentId},
            {taskId},
            "artifact_name" TEXT NOT NULL,
            "head_sha" TEXT NOT NULL,
            {receipt},
            "signature" BLOB NOT NULL,
            "selection" BLOB NOT NULL{suffix}
        );
        INSERT INTO receipt_copy
            (attachment_id, task_id, artifact_name, head_sha, receipt, signature, selection)
        SELECT attachment_id, task_id, artifact_name, head_sha, receipt, signature, selection
        FROM attachment_vm_receipts;
        DROP TABLE attachment_vm_receipts;
        ALTER TABLE receipt_copy RENAME TO attachment_vm_receipts
        """;

    private readonly string _temp = Path.Combine(Path.GetTempPath(), "oc-fleet-evidence-" + Guid.NewGuid().ToString("N"));
    private readonly string _root;
    private readonly Signer _signer = new();
    private readonly FleetBoard _board;
    private readonly FleetTask _task;
    private readonly FleetAttachment _attachment;

    public VmEvidenceTests()
    {
        _root = NewRoot("source");
        new FleetDbContextFactory(_root, create: true).EnsureCreated();
        _board = Open(_root, _signer);
        _task = _board.AddTask(new AddTaskRequest { Title = "host" });
        Execute($"UPDATE tasks SET head_sha = '{Head}'");
        _attachment = _board.AddAttachment(Image(_task.Id));
    }

    public void Dispose()
    {
        _signer.Dispose();
        SqliteConnection.ClearAllPools();
        Directory.Delete(_temp, recursive: true);
    }

    [Fact]
    public void RemovingAnAttachmentLeavesNoReceiptRow()
    {
        // Arrange
        _board.SaveVmReceipt(Request());

        // Act
        _board.RemoveAttachment(_task.Id, _attachment.Id);

        // Assert
        Assert.Equal(0L, Scalar(Rows));
    }

    [Fact]
    public void RemovingAnAttachmentFromABoardWithoutTheReceiptTableCreatesIt()
    {
        // Arrange: an existing board that predates the receipt table.
        Execute("DROP TABLE attachment_vm_receipts");

        // Act
        _board.RemoveAttachment(_task.Id, _attachment.Id);

        // Assert
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM attachments"));
        Assert.Equal(0L, Scalar(Rows));
        Assert.Equal(CanonicalReceiptSchema, StoredReceiptSchema(_root));
    }

    [Fact]
    public void AFailedByteWriteLeavesNoReceiptRow()
    {
        // Arrange
        var store = new FailingWrite(_root, id => Execute(
            $"INSERT INTO attachment_vm_receipts VALUES ('{id}', 't', 'a', 'h', x'01', x'01', x'01')"));
        FleetBoard board = TestBoards.Open(_root, store);

        // Act
        Exception? error = Record.Exception(() => board.AddAttachment(Image(_task.Id)));

        // Assert
        Assert.IsType<IOException>(error);
        Assert.Equal(0L, Scalar(Rows));
    }

    [Fact]
    public void AFailedByteWriteWithoutTheReceiptTableRollsBackAndKeepsTheOriginalError()
    {
        // Arrange: an existing board without the receipt table and a writer that fails.
        Execute("DROP TABLE attachment_vm_receipts");
        var store = new FailingWrite(_root, _ => { });
        FleetBoard board = TestBoards.Open(_root, store);

        // Act
        Exception? error = Record.Exception(() => board.AddAttachment(Image(_task.Id)));

        // Assert
        IOException failure = Assert.IsType<IOException>(error);
        Assert.Equal("write failed", failure.Message);
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM attachments"));
        Assert.Equal(0L, Scalar(Rows));
        Assert.Equal(CanonicalReceiptSchema, StoredReceiptSchema(_root));
    }

    [Fact]
    public void CleanupWithNoOrphansCreatesAMissingReceiptTable()
    {
        // Arrange: an existing board with a live attachment and no receipt table.
        Execute("DROP TABLE attachment_vm_receipts");

        // Act
        AttachmentCleanupResult result = _board.CleanupAttachments();

        // Assert
        Assert.Equal(0, result.RemovedRecords);
        Assert.Equal(0L, Scalar(Rows));
        Assert.Equal(CanonicalReceiptSchema, StoredReceiptSchema(_root));
    }

    [Fact]
    public void CleanupDropsTheReceiptOfAnOrphanedAttachment()
    {
        // Arrange
        _board.SaveVmReceipt(Request());
        Execute("DELETE FROM tasks");

        // Act
        AttachmentCleanupResult result = _board.CleanupAttachments();

        // Assert
        Assert.Equal(1, result.RemovedRecords);
        Assert.Equal(0L, Scalar(Rows));
    }

    [Fact]
    public void CleanupDropsAReceiptThatHasNoAttachment()
    {
        // Arrange
        _board.SaveVmReceipt(Request());
        Execute("DELETE FROM attachments");

        // Act
        _ = _board.CleanupAttachments();

        // Assert
        Assert.Equal(0L, Scalar(Rows));
    }

    [Fact]
    public void AFailedRemovalKeepsTheAttachmentAndItsReceipt()
    {
        // Arrange: fail the attachment delete after the receipt delete has already run.
        _board.SaveVmReceipt(Request());
        Execute("CREATE TRIGGER keep BEFORE DELETE ON attachments "
            + "WHEN NOT EXISTS (SELECT 1 FROM attachment_vm_receipts WHERE attachment_id = OLD.id) "
            + "BEGIN SELECT RAISE(ABORT, 'kept'); END");

        // Act
        Exception? error = Record.Exception(() => _board.RemoveAttachment(_task.Id, _attachment.Id));

        // Assert
        Assert.NotNull(error);
        Assert.Equal((1L, 1L), ((long)Scalar(Rows)!, (long)Scalar("SELECT COUNT(*) FROM attachments")!));
    }

    [Fact]
    public void AFailedCleanupKeepsTheOrphanedAttachmentAndItsReceipt()
    {
        // Arrange
        _board.SaveVmReceipt(Request());
        Execute("DELETE FROM tasks");
        Execute("CREATE TRIGGER keep BEFORE DELETE ON attachment_vm_receipts BEGIN SELECT RAISE(ABORT, 'kept'); END");

        // Act
        Exception? error = Record.Exception(() => _board.CleanupAttachments());

        // Assert
        Assert.NotNull(error);
        Assert.Equal((1L, 1L), ((long)Scalar(Rows)!, (long)Scalar("SELECT COUNT(*) FROM attachments")!));
    }

    [Fact]
    public void AFailedRollbackOfAByteWriteKeepsBothRows()
    {
        // Arrange: fail the attachment delete after the receipt delete has already run.
        Execute("CREATE TRIGGER keep BEFORE DELETE ON attachments "
            + "WHEN NOT EXISTS (SELECT 1 FROM attachment_vm_receipts WHERE attachment_id = OLD.id) "
            + "BEGIN SELECT RAISE(ABORT, 'kept'); END");
        var store = new FailingWrite(_root, id => Execute(
            $"INSERT INTO attachment_vm_receipts VALUES ('{id}', 't', 'a', 'h', x'01', x'01', x'01')"));
        FleetBoard board = TestBoards.Open(_root, store);

        // Act
        Exception? error = Record.Exception(() => board.AddAttachment(Image(_task.Id)));

        // Assert
        Assert.NotNull(error);
        Assert.Equal((1L, 2L), ((long)Scalar(Rows)!, (long)Scalar("SELECT COUNT(*) FROM attachments")!));
    }

    [Fact]
    public void ImportMigrationFiresNoForeignKeyAction()
    {
        // Arrange: the migration rewrites the schema value, which a cascading key would copy.
        Execute(
            """
            INSERT OR REPLACE INTO meta (key, value) VALUES ('schema', '0');
            CREATE UNIQUE INDEX meta_values ON meta(value);
            CREATE TABLE follower (value TEXT REFERENCES meta(value) ON UPDATE CASCADE);
            INSERT INTO follower VALUES ('0')
            """);
        var archive = Export();
        var target = NewTarget(replace: false);

        // Act
        _ = Import(archive, target, replace: false, _signer);

        // Assert
        Assert.Equal("0", Scalar("SELECT value FROM follower", target));
    }

    [Fact]
    public void OpeningABoardWithoutTheReceiptTableLeavesItAbsent()
    {
        // Arrange
        Execute("DROP TABLE attachment_vm_receipts");

        // Act
        _ = new SqliteBoardStore(_root);

        // Assert
        Assert.Equal(
            0L,
            Scalar("SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'attachment_vm_receipts'"));
    }

    [Fact]
    public void CreatingANewBoardIncludesTheReceiptTable()
    {
        // Arrange
        var root = NewRoot("fresh");
        var factory = new FleetDbContextFactory(root, create: true);

        // Act
        factory.EnsureCreated();

        // Assert
        Assert.Equal(
            "attachment_id,task_id,artifact_name,head_sha,receipt,signature,selection",
            Scalar("SELECT group_concat(name) FROM pragma_table_info('attachment_vm_receipts')", root));
    }

    [Fact]
    public void TheReceiptTableIsNotPartOfTheCompiledModel()
    {
        // Arrange
        using FleetDbContext database = new FleetDbContextFactory(_root).Create();

        // Act
        var tables = database.Model.GetEntityTypes().Select(entity => entity.GetTableName()).ToArray();

        // Assert
        Assert.DoesNotContain("attachment_vm_receipts", tables);
    }

    [Fact]
    public void SavingStoresTheSignedDocumentsUnchanged()
    {
        // Arrange
        SaveVmReceiptRequest request = Request();

        // Act
        _board.SaveVmReceipt(request);

        // Assert
        Assert.Equal(Documents(request), StoredDocuments(_root));
    }

    [Fact]
    public void SavingAReceiptOnABoardWithoutTheReceiptTableCreatesTheCanonicalTable()
    {
        // Arrange: an existing board that predates the receipt table.
        Execute("DROP TABLE attachment_vm_receipts");
        SaveVmReceiptRequest request = Request();

        // Act
        _board.SaveVmReceipt(request);

        // Assert
        Assert.Equal(Documents(request), StoredDocuments(_root));
        Assert.Equal(CanonicalReceiptSchema, StoredReceiptSchema(_root));
    }

    [Fact]
    public void SavingAgainReplacesThePreviousReceipt()
    {
        // Arrange
        _board.SaveVmReceipt(Request());
        SaveVmReceiptRequest replacement = Request();

        // Act
        _board.SaveVmReceipt(replacement);

        // Assert
        Assert.Equal(Documents(replacement), StoredDocuments(_root));
    }

    [Theory]
    [InlineData("task", "vm_receipt_binding")]
    [InlineData("stale-head", "vm_receipt_binding")]
    [InlineData("bytes", "vm_receipt_digest")]
    [InlineData("artifact", "vm_receipt_name")]
    [InlineData("pin", "vm_receipt_pin")]
    [InlineData("no-head", "vm_receipt_binding")]
    public void ARejectedSaveKeepsThePreviousReceipt(string fault, string code)
    {
        // Arrange
        SaveVmReceiptRequest previous = Request();
        _board.SaveVmReceipt(previous);
        SaveVmReceiptRequest request = fault switch
        {
            "task" => Request(receipt => receipt with { TaskId = "T-9999" }),
            "stale-head" => Request(receipt => receipt with { HeadSha = OtherHead }),
            "bytes" => Request(receipt => receipt with { Files = [new VmReceiptFile(Artifact, 1, "00")] }),
            "artifact" => Request() with { ArtifactName = "before-panel.png" },
            _ => Request(),
        };
        if (fault == "no-head")
        {
            Execute("UPDATE tasks SET head_sha = NULL");
        }

        FleetBoard board = fault == "pin" ? TestBoards.Open(_root) : _board;

        // Act
        FleetException error = Assert.Throws<FleetException>(() => board.SaveVmReceipt(request));

        // Assert
        Assert.Equal(code, error.Code);
        Assert.Equal(Documents(previous), StoredDocuments(_root));
    }

    [Theory]
    [InlineData("list")]
    [InlineData("get")]
    [InlineData("open")]
    [InlineData("entries")]
    public void ReadingAttachmentsNeverWrites(string read)
    {
        // Arrange
        _board.SaveVmReceipt(Request());
        var store = new RecordingAttachmentStore(new FileSystemAttachmentStore(_root));
        FleetBoard board = Open(_root, _signer, store);
        using SqliteConnection observer = Connect(_root);
        var before = Version(observer);
        Action act = read switch
        {
            "list" => () => board.ListAttachments(_task.Id),
            "get" => () => board.GetAttachment(_task.Id, _attachment.Id),
            "open" => () => board.OpenAttachment(_task.Id, _attachment.Id),
            _ => () => board.ReadAllAttachmentEntries(),
        };

        // Act
        act();

        // Assert
        Assert.Empty(store.WriterCalls);
        Assert.Equal(before, Version(observer));
    }

    [Fact]
    public void TheRecorderCatchesAWriterCallThatLeavesTheDatabaseVersionUnchanged()
    {
        // Arrange
        _board.SaveVmReceipt(Request());
        var store = new RecordingAttachmentStore(new FileSystemAttachmentStore(_root));
        store.OnRead = () =>
        {
            _ = store.ListFiles();
        };
        FleetBoard board = Open(_root, _signer, store);
        using SqliteConnection observer = Connect(_root);
        var before = Version(observer);

        // Act
        _ = board.OpenAttachment(_task.Id, _attachment.Id);

        // Assert
        Assert.Equal(["ListFiles"], store.WriterCalls);
        Assert.Equal(before, Version(observer));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ASignedReceiptSurvivesExportAndImport(bool replace)
    {
        // Arrange
        _board.SaveVmReceipt(Request());
        string[][] source = RestorableState(_root);
        var archive = Export();
        var target = NewTarget(replace);

        // Act
        _ = Import(archive, target, replace, _signer);

        // Assert
        string[][] restored = RestorableState(target);
        Assert.Equal(Assert.Single(source), Assert.Single(restored));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FirstExportFromABoardWithoutTheReceiptTableRoundTrips(bool replace)
    {
        // Arrange: a board from before run receipts keeps its live schema; export fills the snapshot.
        Execute("DROP TABLE attachment_vm_receipts");
        SqliteConnection.ClearAllPools();
        string[] source = Snapshot(_root);
        var archive = Export();
        var target = NewTarget(replace);

        // Act
        _ = Import(archive, target, replace, _signer);

        // Assert
        Assert.Equal(source, Snapshot(_root));
        Assert.Equal(
            0L,
            Scalar("SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'attachment_vm_receipts'"));
        Assert.Equal(
            1L,
            Scalar(
                "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'attachment_vm_receipts'",
                target));
        Assert.Equal(0L, Scalar(Rows, target));
        Assert.Equal(Png, File.ReadAllBytes(Path.Combine(target, _attachment.StoragePath)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ABackupWithoutTheReceiptTableIsRejectedBeforeTheTargetChanges(bool replace)
    {
        // Arrange: a hand-built archive whose snapshot lacks the receipt table.
        var archive = ExportWithSnapshot(path => ExecuteDatabase(path, "DROP TABLE attachment_vm_receipts"));
        var target = NewTarget(replace);
        var before = Snapshot(target);

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => Import(archive, target, replace, _signer));

        // Assert
        Assert.Equal("invalid_backup_board", error.Code);
        Assert.Equal(before, Snapshot(target));
    }

    public static TheoryData<string, string, bool> Tampering()
    {
        var data = new TheoryData<string, string, bool>();
        (string Fault, string Code)[] faults =
        [
            ("bytes", "vm_receipt_digest"),
            ("signature", "vm_receipt_signature"),
            ("task", "vm_receipt_binding"),
            ("head", "vm_receipt_binding"),
            ("pin", "vm_receipt_pin"),
            ("orphan", "invalid_backup_attachment"),
            ("missing-task", "invalid_backup_attachment"),
            ("unsafe-task", "invalid_backup_attachment"),
            ("unsafe-id", "invalid_backup_attachment"),
            ("attachment_id", "invalid_backup_attachment"),
            ("task_id", "invalid_backup_attachment"),
            ("artifact_name", "invalid_backup_attachment"),
            ("head_sha", "invalid_backup_attachment"),
            ("receipt", "invalid_backup_attachment"),
            ("signature-type", "invalid_backup_attachment"),
            ("selection", "invalid_backup_attachment"),
            ("renamed-case", "vm_receipt_binding"),
            ("view", "invalid_backup_board"),
            ("attachments-view", "invalid_backup_board"),
            ("trigger", "invalid_backup_board"),
            ("receipt-missing-column", "invalid_backup_board"),
            ("receipt-no-primary-key", "invalid_backup_board"),
            ("receipt-nullable", "invalid_backup_board"),
            ("receipt-wrong-type", "invalid_backup_board"),
            ("receipt-wrong-key", "invalid_backup_board"),
            ("receipt-composite-key", "invalid_backup_board"),
            ("receipt-extra-column", "invalid_backup_board"),
            ("receipt-check", "invalid_backup_board"),
            ("receipt-unique", "invalid_backup_board"),
            ("receipt-index", "invalid_backup_board"),
            ("receipt-generated", "invalid_backup_board"),
        ];
        foreach ((string Fault, string Code) in faults)
        {
            data.Add(Fault, Code, false);
            data.Add(Fault, Code, true);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Tampering))]
    public void ATamperedBackupIsRejectedBeforeTheTargetChanges(string fault, string code, bool replace)
    {
        // Arrange
        _board.SaveVmReceipt(Request());
        Tamper(fault);
        var archive = Export();
        var target = NewTarget(replace);
        var before = Snapshot(target);

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => Import(archive, target, replace, fault == "pin" ? null : _signer));

        // Assert
        Assert.Equal(code, error.Code);
        Assert.Equal(before, Snapshot(target));
    }

    [Fact]
    public void AVerifiedReceiptNamesItsTaskHeadAndFiles()
    {
        // Arrange
        SaveVmReceiptRequest request = Request();

        // Act
        VmReceipt receipt = VmReceiptContract.Verify(
            request.Receipt, request.Signature, request.Selection, _signer.ReadPublicPem()!);

        // Assert
        Assert.Equal((_task.Id, Head, Artifact), (receipt.TaskId, receipt.HeadSha, Assert.Single(receipt.Files).Name));
    }

    [Theory]
    [InlineData("signature", "vm_receipt_signature")]
    [InlineData("selection", "vm_receipt_selection")]
    [InlineData("schema", "vm_receipt_schema")]
    [InlineData("pin", "vm_receipt_pin")]
    [InlineData("files", "vm_receipt_files")]
    [InlineData("name", "vm_receipt_name")]
    [InlineData("oversize", "vm_receipt_size")]
    [InlineData("empty", "vm_receipt_size")]
    public void AnUnverifiableDocumentSetIsRejected(string fault, string code)
    {
        // Arrange
        SaveVmReceiptRequest request = fault switch
        {
            "schema" => Request(receipt => receipt with { Version = 1 }),
            "files" => Request(receipt => receipt with { Files = [] }),
            "name" => Request(receipt => receipt with { Files = [new VmReceiptFile("../x.png", 1, "00")] }),
            _ => Request(),
        };
        var signature = fault == "signature" ? Request().Receipt[..64] : request.Signature;
        var selection = fault switch
        {
            "selection" => Encoding.UTF8.GetBytes("{}"),
            "oversize" => new byte[VmReceiptContract.MaxDocumentBytes + 1],
            "empty" => [],
            _ => request.Selection,
        };
        var pin = fault == "pin" ? string.Empty : _signer.ReadPublicPem()!;

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => VmReceiptContract.Verify(request.Receipt, signature, selection, pin));

        // Assert
        Assert.Equal(code, error.Code);
    }

    [Fact]
    public void AnArtifactThatIsNotAPngIsRejected()
    {
        // Arrange
        byte[] content = [1, 2, 3];
        SaveVmReceiptRequest request = Request(receipt => receipt with
        {
            Files = [new VmReceiptFile(Artifact, content.Length, VmReceiptContract.Digest(content))],
        });
        VmReceipt receipt = VmReceiptContract.Verify(
            request.Receipt, request.Signature, request.Selection, _signer.ReadPublicPem()!);

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => VmReceiptContract.RequireArtifact(receipt, Artifact, content));

        // Assert
        Assert.Equal("vm_receipt_content", error.Code);
    }

    // Test kind: contract test of the read-only receipt preflight over a real SQLite board.
    [Fact]
    public void APreflightQueryReturnsHeadAndAttachmentMetadata()
    {
        // Arrange
        var query = new SqliteReceiptPreflightQuery(FleetRoot.BoardPath(_root));

        // Act
        ReceiptPreflightResult result = query.Query(_task.Id);

        // Assert
        Assert.Equal((Head, true, (string?)null), (result.HeadSha, result.ReceiptTablePresent, result.ErrorCode));
        Assert.Equal(_attachment, Assert.Single(result.Attachments));
    }

    // Test kind: contract test of the preflight result on a board without the receipt table.
    [Fact]
    public void APreflightQueryReportsLegacyBoardsWithoutChangingTheSchema()
    {
        // Arrange
        Execute("DROP TABLE attachment_vm_receipts");
        var query = new SqliteReceiptPreflightQuery(FleetRoot.BoardPath(_root));
        var before = SchemaDump(_root);

        // Act
        ReceiptPreflightResult result = query.Query(_task.Id);

        // Assert
        Assert.Equal((Head, false, "vm_receipt_upgrade_required"), (result.HeadSha, result.ReceiptTablePresent, result.ErrorCode));
        Assert.Equal(_attachment, Assert.Single(result.Attachments));
        Assert.Equal(before, SchemaDump(_root));
    }

    // Test kind: contract test of a preflight on a board without the attachments table.
    [Fact]
    public void APreflightQueryTreatsAMissingAttachmentsTableAsEmpty()
    {
        // Arrange
        Execute("ALTER TABLE attachments RENAME TO hidden_attachments");
        var query = new SqliteReceiptPreflightQuery(FleetRoot.BoardPath(_root));
        var before = SchemaDump(_root);

        // Act
        ReceiptPreflightResult result = query.Query(_task.Id);

        // Assert
        Assert.Equal((Head, true, (string?)null), (result.HeadSha, result.ReceiptTablePresent, result.ErrorCode));
        Assert.Empty(result.Attachments);
        Assert.Equal(before, SchemaDump(_root));
    }

    // Test kind: contract test of a task without a submitted head.
    [Fact]
    public void APreflightQueryReturnsANullHeadWhenTheTaskHasNone()
    {
        // Arrange
        Execute("UPDATE tasks SET head_sha = NULL");
        var query = new SqliteReceiptPreflightQuery(FleetRoot.BoardPath(_root));

        // Act
        ReceiptPreflightResult result = query.Query(_task.Id);

        // Assert
        Assert.Null(result.HeadSha);
        Assert.True(result.ReceiptTablePresent);
    }

    // Test kind: contract test of preflight task validation.
    [Theory]
    [InlineData("T-9999", "unknown_task")]
    [InlineData("../bad", "invalid_attachment_path")]
    public void APreflightRejectsAnUnknownOrUnsafeTask(string taskId, string code)
    {
        // Arrange
        var query = new SqliteReceiptPreflightQuery(FleetRoot.BoardPath(_root));

        // Act
        FleetException error = Assert.Throws<FleetException>(() => query.Query(taskId));

        // Assert
        Assert.Equal(code, error.Code);
    }

    // Test kind: contract test of the shared receipt reader over the real filesystem.
    [Fact]
    public void AReceiptReaderOpensItsReceiptDirectoryByIdentifier()
    {
        // Arrange
        var workspace = Path.Combine(_temp, "reader-workspace");
        Directory.CreateDirectory(workspace);
        var root = Path.Combine(_temp, "reader-root");
        var id = "Run_1-" + new string('a', 58);
        var directory = WriteReceiptAt(Path.Combine(root, id, "receipt"), _task.Id, Head, [(Artifact, Png)]);
        var reader = new DirectoryVmReceiptReader(root, [workspace]);

        // Act
        IVmReceiptFiles files = reader.Open(id);

        // Assert
        Assert.Equal(Png, files.Read("files/" + Artifact, VmReceiptContract.MaxFileBytes));
        Assert.Equal(
            File.ReadAllBytes(Path.Combine(directory, VmReceiptContract.ReceiptFileName)),
            files.Read(VmReceiptContract.ReceiptFileName, VmReceiptContract.MaxDocumentBytes));
    }

    // Test kind: contract test of unsafe receipt identifiers.
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("../x")]
    [InlineData("a/b")]
    [InlineData("a b")]
    public void AReceiptReaderRejectsAnUnsafeIdentifier(string? receiptId)
    {
        // Arrange
        var reader = new DirectoryVmReceiptReader(Path.Combine(_temp, "receipts"), []);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => reader.Open(receiptId!));

        // Assert
        Assert.Equal("vm_receipt_unsafe_entry", error.Code);
    }

    // Test kind: contract test of the receipt identifier length limit.
    [Fact]
    public void AReceiptReaderRejectsAnOverlongIdentifier()
    {
        // Arrange
        var reader = new DirectoryVmReceiptReader(Path.Combine(_temp, "receipts"), []);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => reader.Open(new string('a', 65)));

        // Assert
        Assert.Equal("vm_receipt_unsafe_entry", error.Code);
    }

    // Test kind: contract test of receipt root containment against workspaces.
    [Theory]
    [InlineData("equal")]
    [InlineData("nested")]
    public void AReceiptRootInsideAWorkspaceIsRejected(string placement)
    {
        // Arrange
        var workspace = Path.Combine(_temp, "reader-workspace");
        Directory.CreateDirectory(workspace);
        var root = placement == "equal" ? workspace : Path.Combine(workspace, "receipts");
        var reader = new DirectoryVmReceiptReader(root, [workspace]);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => reader.Open("run-1"));

        // Assert
        Assert.Equal("vm_receipt_unsafe_entry", error.Code);
    }

    // Test kind: contract test of receipt root containment after resolving a link.
    [Fact]
    public void AReceiptRootLinkedIntoAWorkspaceIsRejected()
    {
        // Arrange
        var workspace = Path.Combine(_temp, "reader-workspace");
        Directory.CreateDirectory(workspace);
        var link = Path.Combine(_temp, "linked-receipt-root");
        Directory.CreateSymbolicLink(link, workspace);
        var reader = new DirectoryVmReceiptReader(link, [workspace]);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => reader.Open("run-1"));

        // Assert
        Assert.Equal("vm_receipt_unsafe_entry", error.Code);
    }

    // Test kind: contract test of receipt path containment against escaping links.
    [Theory]
    [InlineData("run-directory")]
    [InlineData("receipt-directory")]
    public void AReceiptLinkEscapingItsRootIsRejected(string linkedPart)
    {
        // Arrange
        var root = Path.Combine(_temp, "reader-root");
        Directory.CreateDirectory(root);
        var outside = Path.Combine(_temp, "outside-receipt");
        Directory.CreateDirectory(Path.Combine(outside, VmReceiptContract.FilesDirectoryName));
        const string id = "run-1";
        if (linkedPart == "run-directory")
        {
            Directory.CreateSymbolicLink(Path.Combine(root, id), outside);
        }
        else
        {
            var idDirectory = Path.Combine(root, id);
            Directory.CreateDirectory(idDirectory);
            Directory.CreateSymbolicLink(Path.Combine(idDirectory, "receipt"), Path.Combine(outside, "receipt"));
        }

        var reader = new DirectoryVmReceiptReader(root, []);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => reader.Open(id));

        // Assert
        Assert.Equal("vm_receipt_unsafe_entry", error.Code);
    }

    // Test kind: contract test of the moved receipt directory adapter.
    [Fact]
    public void AReceiptDirectoryListsFilesDirectoriesAndLinks()
    {
        // Arrange
        var directory = Path.Combine(_temp, "listed-receipt");
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "top.txt"), "abc");
        Directory.CreateDirectory(Path.Combine(directory, "empty"));
        var linkedTarget = Path.Combine(_temp, "linked-target.txt");
        File.WriteAllText(linkedTarget, "target");
        File.CreateSymbolicLink(Path.Combine(directory, "linked.txt"), linkedTarget);
        Directory.CreateDirectory(Path.Combine(directory, VmReceiptContract.FilesDirectoryName));
        File.WriteAllBytes(Path.Combine(directory, VmReceiptContract.FilesDirectoryName, Artifact), Png);
        var files = new DirectoryReceiptFiles(directory);

        // Act
        IReadOnlyList<VmReceiptEntry> entries = files.List();

        // Assert
        Assert.Contains(new VmReceiptEntry("top.txt", VmReceiptEntryKind.File, 3), entries);
        Assert.Contains(new VmReceiptEntry("empty", VmReceiptEntryKind.Directory, 0), entries);
        Assert.Contains(new VmReceiptEntry("linked.txt", VmReceiptEntryKind.Other, 0), entries);
        Assert.Contains(new VmReceiptEntry(VmReceiptContract.FilesDirectoryName, VmReceiptEntryKind.Directory, 0), entries);
        Assert.Contains(
            new VmReceiptEntry(
                VmReceiptContract.FilesDirectoryName + "/" + Artifact,
                VmReceiptEntryKind.File,
                Png.LongLength),
            entries);
    }

    // Test kind: contract test of the receipt directory adapter without a files subdirectory.
    [Fact]
    public void AReceiptDirectoryWithoutFilesStillListsTopLevel()
    {
        // Arrange
        var directory = Path.Combine(_temp, "plain-receipt");
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "receipt.json"), "{}");
        var files = new DirectoryReceiptFiles(directory);

        // Act
        IReadOnlyList<VmReceiptEntry> entries = files.List();

        // Assert
        Assert.Equal([new VmReceiptEntry("receipt.json", VmReceiptEntryKind.File, 2)], entries);
    }

    // Test kind: contract test rejecting a receipt directory that is itself a link.
    [Fact]
    public void AReceiptDirectoryItselfMustNotBeALink()
    {
        // Arrange
        var real = Path.Combine(_temp, "real-receipt");
        Directory.CreateDirectory(real);
        var link = Path.Combine(_temp, "linked-receipt");
        Directory.CreateSymbolicLink(link, real);
        var files = new DirectoryReceiptFiles(link);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => files.List());

        // Assert
        Assert.Equal("vm_receipt_unsafe_entry", error.Code);
    }

    // Test kind: contract test rejecting an overcrowded receipt directory.
    [Fact]
    public void AnOvercrowdedReceiptDirectoryIsRejected()
    {
        // Arrange
        var directory = Path.Combine(_temp, "overcrowded-receipt");
        Directory.CreateDirectory(directory);
        foreach (var index in Enumerable.Range(0, VmReceiptContract.MaxFiles + 9))
        {
            File.WriteAllText(Path.Combine(directory, $"extra-{index}"), "x");
        }

        var files = new DirectoryReceiptFiles(directory);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => files.List());

        // Assert
        Assert.Equal("vm_receipt_unexpected", error.Code);
    }

    // Test kind: contract test of missing receipt files.
    [Theory]
    [InlineData("absent.json")]
    [InlineData("missing/child.json")]
    public void AnAbsentReceiptFileIsReportedAsMissing(string path)
    {
        // Arrange
        var directory = Path.Combine(_temp, "empty-receipt");
        Directory.CreateDirectory(directory);
        var files = new DirectoryReceiptFiles(directory);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => files.Read(path, 8));

        // Assert
        Assert.Equal("vm_receipt_missing", error.Code);
    }

    // Test kind: true external-boundary integration test of unreadable receipt files.
    [Fact]
    public void AnUnreadableReceiptFileIsReportedAsIo()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        var directory = Path.Combine(_temp, "unreadable-receipt");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "receipt.json");
        File.WriteAllText(path, "x");
        File.SetUnixFileMode(path, UnixFileMode.None);
        var files = new DirectoryReceiptFiles(directory);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => files.Read("receipt.json", 8));

        // Assert
        Assert.Equal("vm_receipt_io", error.Code);
    }

    // Test kind: state-based unit test of the bounded file reader.
    [Fact]
    public void BoundedFileReadsAFileWithinItsLimit()
    {
        // Arrange
        var path = Path.Combine(_temp, "bounded.txt");
        File.WriteAllText(path, "abc");

        // Act
        byte[] content = BoundedFile.Read(path, 3);

        // Assert
        Assert.Equal("abc"u8.ToArray(), content);
    }

    // Test kind: state-based unit test of bounded file size limits.
    [Theory]
    [InlineData("")]
    [InlineData("123456789")]
    public void BoundedFileRejectsAnEmptyOrOverlongFile(string content)
    {
        // Arrange
        var path = Path.Combine(_temp, "bounded-rejected.txt");
        File.WriteAllText(path, content);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => BoundedFile.Read(path, 8));

        // Assert
        Assert.Equal("vm_receipt_size", error.Code);
    }

    // Test kind: true external-boundary integration test of canonical path resolution.
    [Fact]
    public void CanonicalPathResolvesSymbolicLinks()
    {
        // Arrange
        var real = Path.Combine(_temp, "canonical-real");
        Directory.CreateDirectory(real);
        var link = Path.Combine(_temp, "canonical-link");
        Directory.CreateSymbolicLink(link, real);

        // Act
        var resolved = CanonicalPath.Resolve(Path.Combine(link, "child"));

        // Assert
        Assert.Equal("canonical-real", Path.GetFileName(Path.GetDirectoryName(resolved)));
        Assert.Equal("child", Path.GetFileName(resolved));
        Assert.DoesNotContain("canonical-link", resolved, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test of canonical path containment.
    [Theory]
    [InlineData("equal", true)]
    [InlineData("child", true)]
    [InlineData("sibling", false)]
    public void CanonicalPathChecksDirectoryContainment(string placement, bool expected)
    {
        // Arrange
        var root = Path.Combine(_temp, "canonical-root");
        Directory.CreateDirectory(root);
        var candidate = placement switch
        {
            "equal" => root,
            "child" => Path.Combine(root, "child"),
            _ => root + "-sibling",
        };

        // Act
        var actual = CanonicalPath.IsWithin(candidate, root);

        // Assert
        Assert.Equal(expected, actual);
    }

    // Test kind: contract test of the file-backed verifier pin.
    [Fact]
    public void AFilePinOutsideItsForbiddenDirectoriesReadsItsPem()
    {
        // Arrange
        var workspace = Path.Combine(_temp, "pin-workspace");
        Directory.CreateDirectory(workspace);
        var path = Path.Combine(_temp, "outside.pin");
        File.WriteAllText(path, _signer.ReadPublicPem()!);
        var pin = new FileVmReceiptPin(path, [workspace]);

        // Act
        var pem = pin.ReadPublicPem();

        // Assert
        Assert.Equal(_signer.ReadPublicPem(), pem);
    }

    // Test kind: contract test rejecting a pin inside a forbidden directory.
    [Fact]
    public void AFilePinInsideAForbiddenDirectoryIsRejected()
    {
        // Arrange
        var workspace = Path.Combine(_temp, "pin-workspace");
        Directory.CreateDirectory(workspace);
        var path = Path.Combine(workspace, "pin.pem");
        File.WriteAllText(path, _signer.ReadPublicPem()!);
        var pin = new FileVmReceiptPin(path, [workspace]);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => pin.ReadPublicPem());

        // Assert
        Assert.Equal("vm_receipt_pin", error.Code);
    }

    // Test kind: contract test rejecting a missing pin file.
    [Fact]
    public void AnAbsentFilePinIsRejectedAsAPinError()
    {
        // Arrange
        var pin = new FileVmReceiptPin(Path.Combine(_temp, "missing.pin"), []);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => pin.ReadPublicPem());

        // Assert
        Assert.Equal("vm_receipt_pin", error.Code);
    }

    // Test kind: contract test rejecting a pin linked into a forbidden directory.
    [Fact]
    public void AFilePinLinkedIntoAForbiddenDirectoryIsRejected()
    {
        // Arrange
        var workspace = Path.Combine(_temp, "pin-workspace");
        Directory.CreateDirectory(workspace);
        var inside = Path.Combine(workspace, "real.pem");
        File.WriteAllText(inside, _signer.ReadPublicPem()!);
        var link = Path.Combine(_temp, "linked.pin");
        File.CreateSymbolicLink(link, inside);
        var pin = new FileVmReceiptPin(link, [workspace]);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => pin.ReadPublicPem());

        // Assert
        Assert.Equal("vm_receipt_pin", error.Code);
    }

    // Test kind: real-SQLite contract test of receipt ingress and atomic attachment rows.
    [Fact]
    public void AValidIngressStoresEveryPngWithItsReceiptRow()
    {
        // Arrange
        var directory = WriteReceipt("ingress-valid", artifacts: [(Artifact, Png), ("before-panel.png", Png2)]);
        var files = new DirectoryReceiptFiles(directory);
        var expectedDocuments = new[]
        {
            Convert.ToHexString(File.ReadAllBytes(Path.Combine(directory, VmReceiptContract.ReceiptFileName))),
            Convert.ToHexString(File.ReadAllBytes(Path.Combine(directory, VmReceiptContract.SignatureFileName))),
            Convert.ToHexString(File.ReadAllBytes(Path.Combine(directory, VmReceiptContract.SelectionFileName))),
        };

        // Act
        IReadOnlyList<FleetAttachment> added = _board.AddReceiptAttachments(_task.Id, files);

        // Assert
        Assert.Equal([Artifact, "before-panel.png"], added.Select(attachment => attachment.OriginalFileName).ToArray());
        Assert.Equal(Png, _board.OpenAttachment(_task.Id, added[0].Id));
        Assert.Equal(Png2, _board.OpenAttachment(_task.Id, added[1].Id));
        Assert.All(added, attachment =>
        {
            Assert.Equal((_task.Id, "image/png"), (attachment.TaskId, attachment.MediaType));
            Assert.True(File.Exists(Path.Combine(_root, attachment.StoragePath)));
        });
        Assert.Equal(3L, Scalar("SELECT COUNT(*) FROM attachments"));
        Assert.Equal(2L, Scalar(Rows));
        string[][] rows = ReceiptRowValues(_root);
        Assert.Equal(2, rows.Length);
        Assert.All(rows, row =>
        {
            Assert.Equal((_task.Id, Head), (row[1], row[3]));
            Assert.Equal(expectedDocuments, row[4..7]);
        });
        Assert.Equal(added.Select(attachment => attachment.Id).Order(), rows.Select(row => row[0]).Order());
        Assert.Equal([Artifact, "before-panel.png"], rows.Select(row => row[2]).Order());
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM events WHERE kind = 'vm_receipt_ingested'"));
    }

    // Test kind: real-SQLite contract test of ingress on a legacy board.
    [Fact]
    public void IngressOnALegacyBoardLeavesNoRowsOrSchemaChanges()
    {
        // Arrange
        Execute("DROP TABLE attachment_vm_receipts");
        var before = SchemaDump(_root);
        var directory = WriteReceipt("ingress-legacy");

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => _board.AddReceiptAttachments(_task.Id, new DirectoryReceiptFiles(directory)));

        // Assert
        Assert.Equal("vm_receipt_upgrade_required", error.Code);
        Assert.Equal(before, SchemaDump(_root));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM attachments"));
        Assert.Equal(
            0L,
            Scalar("SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'attachment_vm_receipts'"));
    }

    // Test kind: collaboration test proving pre-rejected ingress never starts a write context.
    [Theory]
    [InlineData("wrong-task", "vm_receipt_binding")]
    [InlineData("wrong-head", "vm_receipt_binding")]
    [InlineData("no-head", "vm_receipt_binding")]
    [InlineData("signature", "vm_receipt_signature")]
    [InlineData("pin", "vm_receipt_pin")]
    [InlineData("unsafe-task", "invalid_attachment_path")]
    public void APreRejectedIngressCreatesNoWriteContextAndLeavesTheSchemaUnchanged(string fault, string code)
    {
        // Arrange
        if (fault == "no-head")
        {
            Execute("UPDATE tasks SET head_sha = NULL");
        }

        var directory = fault switch
        {
            "wrong-task" => WriteReceipt("pre-wrong-task", taskId: "T-9999"),
            "wrong-head" => WriteReceipt("pre-wrong-head", head: OtherHead),
            "signature" => WriteReceipt("pre-signature", sign: receipt =>
            {
                byte[] signature = _signer.Sign(receipt);
                signature[^1] ^= 0xff;
                return signature;
            }),
            _ => WriteReceipt("pre-" + fault),
        };
        var store = new RecordingBoardStore(new SqliteBoardStore(_root));
        IVmReceiptPin pin = fault == "pin" ? new AbsentVmReceiptPin() : _signer;
        FleetBoard board = Open(_root, pin, store: store);
        var taskId = fault == "unsafe-task" ? "../" + _task.Id : _task.Id;
        var before = SchemaDump(_root);

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => board.AddReceiptAttachments(taskId, new DirectoryReceiptFiles(directory)));

        // Assert
        Assert.Equal(code, error.Code);
        Assert.Equal(0, store.CreateCalls);
        Assert.Equal(0L, Scalar(Rows));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM attachments"));
        Assert.Equal(before, SchemaDump(_root));
    }

    // Test kind: collaboration guardrail test proving legacy preflight never creates a write context.
    [Fact]
    public void ALegacyIngressPreflightsWithoutCreatingAWriteContext()
    {
        // Arrange
        Execute("DROP TABLE attachment_vm_receipts");
        var directory = WriteReceipt("guard-legacy");
        var store = new RecordingBoardStore(new SqliteBoardStore(_root));
        FleetBoard board = Open(_root, _signer, store: store);
        var before = SchemaDump(_root);

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => board.AddReceiptAttachments(_task.Id, new DirectoryReceiptFiles(directory)));

        // Assert
        Assert.Equal("vm_receipt_upgrade_required", error.Code);
        Assert.Equal(0, store.CreateCalls);
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM attachments"));
        Assert.Equal(before, SchemaDump(_root));
    }

    // Test kind: contract test of the default unwired board source failing closed.
    [Fact]
    public void ADefaultBoardSourceRejectsReceiptIngress()
    {
        // Arrange
        var directory = WriteReceipt("source-default");
        FleetBoard board = TestBoards.Source(new SystemGitProbe()).Open(_root);

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => board.AddReceiptAttachments(_task.Id, new DirectoryReceiptFiles(directory)));

        // Assert
        Assert.Equal("vm_receipt_pin", error.Code);
        Assert.Equal(0L, Scalar(Rows));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM attachments"));
    }

    // Test kind: contract test of a board source configured with a pin.
    [Fact]
    public void ABoardSourceWithASuppliedPinAcceptsReceiptIngress()
    {
        // Arrange
        var directory = WriteReceipt("source-pin");
        var processes = new SystemProcessRunner();
        var source = new SqliteBoardSource(
            new SystemGitProbe(),
            processes,
            new SystemDeliveryProcess(processes, new SystemGitProbe()),
            TestFiles.FileSystem,
            TestClocks.Real(),
            receiptPin: _signer);
        FleetBoard board = source.Open(_root);

        // Act
        IReadOnlyList<FleetAttachment> added = board.AddReceiptAttachments(
            _task.Id,
            new DirectoryReceiptFiles(directory));

        // Assert
        Assert.Single(added);
        Assert.Equal(1L, Scalar(Rows));
    }

    // Test kind: contract test of a read-only board source retaining its supplied pin.
    [Fact]
    public void AReaderBoardSourceWithoutSchemaUpgradeKeepsItsSuppliedPin()
    {
        // Arrange
        var directory = WriteReceipt("source-readonly-pin");
        var processes = new SystemProcessRunner();
        var source = new SqliteBoardSource(
            new SystemGitProbe(),
            processes,
            new SystemDeliveryProcess(processes, new SystemGitProbe()),
            TestFiles.FileSystem,
            TestClocks.Real(),
            receiptPin: _signer);
        FleetBoard board = source.WithoutSchemaUpgrade().Open(_root);

        // Act
        IReadOnlyList<FleetAttachment> added = board.AddReceiptAttachments(
            _task.Id,
            new DirectoryReceiptFiles(directory));

        // Assert
        Assert.Single(added);
        Assert.Equal(1L, Scalar(Rows));
    }

    // Test kind: collaboration test of a head change between preflight and the write transaction.
    [Fact]
    public void AHeadChangedAfterPreflightRollsBackIngress()
    {
        // Arrange
        var directory = WriteReceipt("after-preflight-head");
        var preflight = new AfterPreflightQuery(
            new SqliteReceiptPreflightQuery(FleetRoot.BoardPath(_root)),
            () => Execute("UPDATE tasks SET head_sha = NULL"));
        FleetBoard board = Open(_root, _signer, preflight: preflight);

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => board.AddReceiptAttachments(_task.Id, new DirectoryReceiptFiles(directory)));

        // Assert
        Assert.Equal("vm_receipt_binding", error.Code);
        Assert.Equal(0L, Scalar(Rows));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM attachments"));
        Assert.Equal([_attachment.Id], StoredFileIds(_task.Id));
    }

    // Test kind: collaboration test of a pin change between preflight and the write transaction.
    [Fact]
    public void APinChangedAfterPreflightRollsBackIngress()
    {
        // Arrange
        var directory = WriteReceipt("after-preflight-pin");
        var pin = new SequencePin(_signer.ReadPublicPem()!, string.Empty);
        FleetBoard board = Open(_root, pin);

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => board.AddReceiptAttachments(_task.Id, new DirectoryReceiptFiles(directory)));

        // Assert
        Assert.Equal("vm_receipt_pin", error.Code);
        Assert.True(pin.Calls >= 2);
        Assert.Equal(0L, Scalar(Rows));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM attachments"));
        Assert.Equal([_attachment.Id], StoredFileIds(_task.Id));
    }

    // Test kind: collaboration test of the table recheck inside the write transaction.
    [Fact]
    public void AReceiptTableRemovedAfterPreflightRejectsIngressWithoutRecreatingIt()
    {
        // Arrange
        var directory = WriteReceipt("after-preflight-table");
        var preflight = new AfterPreflightQuery(
            new SqliteReceiptPreflightQuery(FleetRoot.BoardPath(_root)),
            () => Execute("DROP TABLE attachment_vm_receipts"));
        FleetBoard board = Open(_root, _signer, preflight: preflight);

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => board.AddReceiptAttachments(_task.Id, new DirectoryReceiptFiles(directory)));

        // Assert
        Assert.Equal("vm_receipt_upgrade_required", error.Code);
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM attachments"));
        Assert.Equal(
            0L,
            Scalar("SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'attachment_vm_receipts'"));
    }

    // Test kind: collaboration test of compensating a failed later byte write.
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void ALaterByteWriteFailureRemovesAllRowsAndWrittenFiles(int failOn)
    {
        // Arrange
        var directory = WriteReceipt(
            "write-failure-" + failOn,
            artifacts: [(Artifact, Png), ("before-panel.png", Png2)]);
        var store = new FailingLaterWrite(new FileSystemAttachmentStore(_root), failOn);
        FleetBoard board = Open(_root, _signer, store);

        // Act
        IOException error = Assert.Throws<IOException>(
            () => board.AddReceiptAttachments(_task.Id, new DirectoryReceiptFiles(directory)));

        // Assert
        Assert.Equal("write failed", error.Message);
        Assert.Equal(0L, Scalar(Rows));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM attachments"));
        Assert.Equal([_attachment.Id], StoredFileIds(_task.Id));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM events WHERE kind = 'vm_receipt_write_failed'"));
    }

    // Test kind: state-based unit test proving snapshots are taken once and remain authoritative.
    [Fact]
    public void SourceChangesAfterVerificationCannotAlterStoredBytes()
    {
        // Arrange
        var directory = WriteReceipt("source-changes");
        var artifactPath = Path.Combine(directory, VmReceiptContract.FilesDirectoryName, Artifact);
        byte[] tampered = [.. Png[..^1], 7];
        var files = new MutatingReceiptFiles(
            new DirectoryReceiptFiles(directory),
            () => File.WriteAllBytes(artifactPath, tampered));

        // Act
        IReadOnlyList<FleetAttachment> added = _board.AddReceiptAttachments(_task.Id, files);

        // Assert
        FleetAttachment stored = Assert.Single(added);
        Assert.Equal(Png, _board.OpenAttachment(_task.Id, stored.Id));
        Assert.Equal(tampered, File.ReadAllBytes(artifactPath));
        Assert.Equal(1, files.ListCalls);
        Assert.Equal(1, files.ReadCalls["files/" + Artifact]);
        Assert.All(files.ReadCalls.Values, count => Assert.Equal(1, count));
        Assert.Equal(1L, Scalar(Rows));
    }

    // Test kind: contract test of the configured receipt source over the real filesystem.
    [Fact]
    public void ReceiptIngressSourceOpensReceiptForTask()
    {
        // Arrange
        var receiptRoot = Path.Combine(_temp, "direct-receipts");
        var pin = WritePinFile(Path.Combine(_temp, "direct-pin.pem"));
        const string receiptId = "direct-run";
        var directory = WriteReceiptAt(
            Path.Combine(receiptRoot, receiptId, "receipt"),
            _task.Id,
            Head,
            [(Artifact, Png)]);
        var work = Path.Combine(_temp, "direct-work");
        Directory.CreateDirectory(work);
        var variables = new Dictionary<string, string?>
        {
            [VmReceiptIngressSource.RootVariable] = receiptRoot,
            [VmReceiptIngressSource.PinVariable] = pin,
        };
        var source = VmReceiptIngressSource.FromEnvironment(
            name => variables.GetValueOrDefault(name),
            work);

        // Act
        IVmReceiptFiles files = source.OpenForTask(
            _task.Id,
            _root,
            task => Path.Combine(_root, ".fleet", "worktrees", task),
            receiptId);

        // Assert
        Assert.Equal(Png, files.Read("files/" + Artifact, VmReceiptContract.MaxFileBytes));
        Assert.Equal(
            File.ReadAllBytes(Path.Combine(directory, VmReceiptContract.ReceiptFileName)),
            files.Read(VmReceiptContract.ReceiptFileName, VmReceiptContract.MaxDocumentBytes));
    }

    // Test kind: contract test of the configured pin source over the real filesystem.
    [Fact]
    public void ReceiptIngressSourceReadsConfiguredPin()
    {
        // Arrange
        var pin = WritePinFile(Path.Combine(_temp, "configured-pin.pem"));
        var source = new VmReceiptIngressSource(Path.Combine(_temp, "receipts"), pin);

        // Act
        var pem = source.ReadPublicPem();

        // Assert
        Assert.Equal(_signer.ReadPublicPem(), pem);
    }

    // Test kind: state-based unit test of the configured receipt source.
    [Theory]
    [InlineData(null, "/abs/pin.pem")]
    [InlineData("   ", "/abs/pin.pem")]
    [InlineData("/abs/receipts", null)]
    [InlineData("/abs/receipts", "   ")]
    [InlineData("relative/receipts", "/abs/pin.pem")]
    [InlineData("/abs/receipts", "relative/pin.pem")]
    public void ReceiptIngressSourceRejectsIncompleteOrRelativeConfiguration(string? root, string? pin)
    {
        // Arrange
        var source = new VmReceiptIngressSource(root, pin);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => source.ReadPublicPem());

        // Assert
        Assert.Equal("vm_receipt_pin", error.Code);
    }

    // Test kind: state-based unit test of the configured receipt source.
    [Fact]
    public void ReceiptIngressSourceOpenRejectsUnsafeTaskBeforeResolvingItsWorktree()
    {
        // Arrange
        var source = new VmReceiptIngressSource(Path.Combine(_temp, "receipts"), Path.Combine(_temp, "pin.pem"));

        // Act
        FleetException error = Assert.Throws<FleetException>(() => source.OpenForTask(
            "../bad",
            _root,
            _ => throw new InvalidOperationException("worktree must not resolve"),
            "run-1"));

        // Assert
        Assert.Equal("invalid_attachment_path", error.Code);
    }

    // Test kind: contract test of the pin path check over the real filesystem.
    [Fact]
    public void ReceiptIngressSourcePinForRejectsPinInsideBoardRoot()
    {
        // Arrange
        var receiptRoot = Path.Combine(_temp, "receipts");
        var pin = WritePinFile(Path.Combine(_root, "source-pin.pem"));
        var source = new VmReceiptIngressSource(receiptRoot, pin);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => source.PinFor(_root).ReadPublicPem());

        // Assert
        Assert.Equal("vm_receipt_pin", error.Code);
    }

    // Test kind: contract test of explicit workspace containment for receipt roots.
    [Fact]
    public void ReceiptIngressSourceRejectsRootInsideExplicitWorkspace()
    {
        // Arrange
        var workspace = Path.Combine(_temp, "explicit-workspace");
        var receiptRoot = Path.Combine(workspace, "receipts");
        var pin = WritePinFile(Path.Combine(_temp, "explicit-pin.pem"));
        _ = WriteReceiptAt(
            Path.Combine(receiptRoot, "run-1", "receipt"),
            _task.Id,
            Head,
            [(Artifact, Png)]);
        var source = new VmReceiptIngressSource(receiptRoot, pin, [workspace]);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => source.Open("run-1", _root, Path.Combine(_root, "worktree")));

        // Assert
        Assert.Equal("vm_receipt_unsafe_entry", error.Code);
    }

    // Test kind: contract test through the Engine tool route and real ingress adapters.
    [Fact]
    public void EngineToolAttachFileWithReceiptIdReturnsEveryListedAttachment()
    {
        // Arrange
        var receiptRoot = Path.Combine(_temp, "receipts");
        var pin = WritePinFile(Path.Combine(_temp, "engine-valid-pin.pem"));
        const string receiptId = "engine-valid";
        _ = WriteReceiptAt(
            Path.Combine(receiptRoot, receiptId, "receipt"),
            _task.Id,
            Head,
            [(Artifact, Png), ("before-panel.png", Png2)]);
        var source = new VmReceiptIngressSource(receiptRoot, pin);
        FleetEngine engine = CreateEngine(source);
        JsonElement parameters = JsonElement.Parse(JsonSerializer.Serialize(new
        {
            name = "fleet_attach_file",
            session = "ses_worker",
            input = new { id = _task.Id, receipt_id = receiptId },
        }));

        // Act
        object result = engine.Dispatch("tool", parameters);

        // Assert
        using JsonDocument outer = JsonDocument.Parse(JsonSerializer.Serialize(result));
        using JsonDocument attachments = JsonDocument.Parse(outer.RootElement.GetProperty("content").GetString()!);
        Assert.Equal(
            [Artifact, "before-panel.png"],
            attachments.RootElement.EnumerateArray()
                .Select(item => item.GetProperty("original_file_name").GetString()!)
                .ToArray());
        Assert.Equal(2L, Scalar(Rows));
        Assert.Equal(3L, Scalar("SELECT COUNT(*) FROM attachments"));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM events WHERE kind = 'vm_receipt_ingested'"));
        Assert.Equal(Png, File.ReadAllBytes(Path.Combine(_root, attachments.RootElement[0].GetProperty("storage_path").GetString()!)));
        Assert.Equal(Png2, File.ReadAllBytes(Path.Combine(_root, attachments.RootElement[1].GetProperty("storage_path").GetString()!)));
    }

    // Test kind: true external-boundary integration test of raw receipt property validation through the Engine route and SQLite board.
    [Theory]
    [InlineData("""{"id":"TASK","receipt_id":null}""")]
    [InlineData("""{"id":"TASK","receipt_id":""}""")]
    [InlineData("""{"id":"TASK","receipt_id":"   "}""")]
    [InlineData("""{"receipt_id":"validation"}""")]
    [InlineData("""{"receipt_id":"validation","extra":"x"}""")]
    [InlineData("""{"id":null,"receipt_id":"validation"}""")]
    [InlineData("""{"id":7,"receipt_id":"validation"}""")]
    [InlineData("""{"id":"","receipt_id":"validation"}""")]
    [InlineData("""{"id":"   ","receipt_id":"validation"}""")]
    [InlineData("""{"id":"TASK","receipt_id":7}""")]
    [InlineData("""{"id":"TASK","receipt_id":false}""")]
    [InlineData("""{"id":"TASK","receipt_id":"validation","media_type":"image/png"}""")]
    [InlineData("""{"id":"TASK","receipt_id":"validation","file_name":"x.png"}""")]
    [InlineData("""{"id":"TASK","receipt_id":"validation","label":"x"}""")]
    [InlineData("""{"id":"TASK","receipt_id":"validation","path":"x.png"}""")]
    [InlineData("""{"id":"TASK","receipt_id":"validation","content":"aGk="}""")]
    [InlineData("""{"id":"TASK","receipt_id":"validation","session":"ses"}""")]
    [InlineData("""{"id":"TASK","receipt_id":"validation","extra":null}""")]
    [InlineData("""{"id":"TASK","id":"TASK","receipt_id":"validation"}""")]
    [InlineData("""{"id":"TASK","receipt_id":"validation","receipt_id":"validation"}""")]
    [InlineData("""{"id":"TASK","receipt_id":null,"receipt_id":"validation"}""")]
    [InlineData("""[]""")]
    public void EngineAttachFileRejectsMalformedReceiptProperties(string json)
    {
        // Arrange
        var receiptRoot = Path.Combine(_temp, "receipts");
        var pin = WritePinFile(Path.Combine(_temp, "validation-pin.pem"));
        _ = WriteReceiptAt(
            Path.Combine(receiptRoot, "validation", "receipt"),
            _task.Id,
            Head,
            [(Artifact, Png)]);
        FleetEngine engine = CreateEngine(new VmReceiptIngressSource(receiptRoot, pin));
        JsonElement parameters = JsonElement.Parse(
            json.Replace("TASK", _task.Id, StringComparison.Ordinal));

        // Act
        FleetException error = Assert.Throws<FleetException>(() => engine.Dispatch("attach_file", parameters));

        // Assert
        Assert.Equal("invalid_params", error.Code);
        Assert.Equal(0L, Scalar(Rows));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM attachments"));
        Assert.Equal([_attachment.Id], StoredFileIds(_task.Id));
    }

    // Test kind: true external-boundary integration test of raw JSON property enumeration in the Engine tool route and SQLite board.
    [Theory]
    [InlineData("""{"id":"TASK","id":"TASK","receipt_id":"validation"}""")]
    [InlineData("""{"id":"TASK","receipt_id":"validation","receipt_id":"validation"}""")]
    public void EngineToolRejectsDuplicateReceiptPropertyBeforeMerge(string input)
    {
        // Arrange
        var receiptRoot = Path.Combine(_temp, "receipts");
        var pin = WritePinFile(Path.Combine(_temp, "tool-pin.pem"));
        _ = WriteReceiptAt(
            Path.Combine(receiptRoot, "validation", "receipt"),
            _task.Id,
            Head,
            [(Artifact, Png)]);
        FleetEngine engine = CreateEngine(new VmReceiptIngressSource(receiptRoot, pin));
        var parameters = JsonElement.Parse(
            "{\"name\":\"fleet_attach_file\",\"session\":\"ses_worker\",\"input\":"
            + input.Replace("TASK", _task.Id, StringComparison.Ordinal)
            + "}");

        // Act
        FleetException error = Assert.Throws<FleetException>(() => engine.Dispatch("tool", parameters));

        // Assert
        Assert.Equal("invalid_params", error.Code);
        Assert.Equal(0L, Scalar(Rows));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM attachments"));
    }

    // Test kind: true external-boundary integration test of signed receipt document verification through the Engine route and receipt files.
    [Theory]
    [InlineData("bytes", "vm_receipt_digest")]
    [InlineData("signature", "vm_receipt_signature")]
    [InlineData("forged", "vm_receipt_signature")]
    [InlineData("artifact-name", "vm_receipt_name")]
    [InlineData("invalid-pin", "vm_receipt_pin")]
    public void EngineAttachFileRejectsInvalidReceiptDocuments(string fault, string code)
    {
        // Arrange
        (IVmReceiptIngressSource source, string receiptId) = ArrangeReceiptDocumentFault(fault);
        FleetEngine engine = CreateEngine(source);

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => engine.Dispatch("attach_file", AttachReceiptParameters(receiptId)));

        // Assert
        Assert.Equal(code, error.Code);
        Assert.Equal(0L, Scalar(Rows));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM attachments"));
        Assert.Equal([_attachment.Id], StoredFileIds(_task.Id));
    }

    // Test kind: true external-boundary integration test of receipt task and head binding through the Engine route and SQLite board.
    [Theory]
    [InlineData("missing", "vm_receipt_missing")]
    [InlineData("wrong-task", "vm_receipt_binding")]
    [InlineData("wrong-head", "vm_receipt_binding")]
    [InlineData("missing-head", "vm_receipt_binding")]
    public void EngineAttachFileRejectsMismatchedOrMissingReceipt(string fault, string code)
    {
        // Arrange
        (IVmReceiptIngressSource source, string receiptId) = ArrangeReceiptBindingFault(fault);
        FleetEngine engine = CreateEngine(source);

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => engine.Dispatch("attach_file", AttachReceiptParameters(receiptId)));

        // Assert
        Assert.Equal(code, error.Code);
        Assert.Equal(0L, Scalar(Rows));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM attachments"));
        Assert.Equal([_attachment.Id], StoredFileIds(_task.Id));
    }

    // Test kind: true external-boundary integration test of receipt identifier and task validation through the Engine route and receipt files.
    [Theory]
    [InlineData("TASK", "../run", "vm_receipt_unsafe_entry")]
    [InlineData("TASK", "run/sub", "vm_receipt_unsafe_entry")]
    [InlineData("../TASK", "run", "invalid_attachment_path")]
    public void EngineAttachFileRejectsUnsafeReceiptIdentifierOrTask(string taskId, string receiptId, string code)
    {
        // Arrange
        var receiptRoot = Path.Combine(_temp, "receipts");
        var pin = WritePinFile(Path.Combine(_temp, "unsafe-pin.pem"));
        _ = WriteReceiptAt(
            Path.Combine(receiptRoot, "run", "receipt"),
            _task.Id,
            Head,
            [(Artifact, Png)]);
        FleetEngine engine = CreateEngine(new VmReceiptIngressSource(receiptRoot, pin));
        var parameters = JsonElement.Parse(
            "{\"id\":\""
            + taskId.Replace("TASK", _task.Id, StringComparison.Ordinal)
            + "\",\"receipt_id\":\""
            + receiptId
            + "\"}");

        // Act
        FleetException error = Assert.Throws<FleetException>(() => engine.Dispatch("attach_file", parameters));

        // Assert
        Assert.Equal(code, error.Code);
        Assert.Equal(0L, Scalar(Rows));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM attachments"));
        Assert.Equal([_attachment.Id], StoredFileIds(_task.Id));
    }

    // Test kind: true external-boundary integration test of environment fail-closed behavior through the Engine route and receipt files.
    [Theory]
    [InlineData(false, true, false, false)]
    [InlineData(false, false, false, false)]
    [InlineData(true, false, false, false)]
    [InlineData(true, true, true, false)]
    [InlineData(true, true, false, true)]
    public void EngineAttachFileFailsClosedWhenReceiptEnvironmentIsIncompleteOrRelative(
        bool hasRoot,
        bool hasPin,
        bool relativeRoot,
        bool relativePin)
    {
        // Arrange
        var receiptRoot = Path.Combine(_temp, "receipts");
        var pin = WritePinFile(Path.Combine(_temp, "env-real-pin.pem"));
        _ = WriteReceiptAt(
            Path.Combine(receiptRoot, "env-run", "receipt"),
            _task.Id,
            Head,
            [(Artifact, Png)]);
        var variables = new Dictionary<string, string?>();
        if (hasRoot)
        {
            variables[VmReceiptIngressSource.RootVariable] = relativeRoot ? "receipts" : receiptRoot;
        }

        if (hasPin)
        {
            variables[VmReceiptIngressSource.PinVariable] = relativePin ? "env-real-pin.pem" : pin;
        }

        var source = VmReceiptIngressSource.FromEnvironment(
            name => variables.GetValueOrDefault(name),
            Path.Combine(_temp, "env-work"));
        FleetEngine engine = CreateEngine(source);

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => engine.Dispatch("attach_file", AttachReceiptParameters("env-run")));

        // Assert
        Assert.Equal("vm_receipt_pin", error.Code);
        Assert.Equal(0L, Scalar(Rows));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM attachments"));
        Assert.Equal([_attachment.Id], StoredFileIds(_task.Id));
    }

    // Test kind: contract test of pin and receipt-root workspace containment.
    [Theory]
    [InlineData("pin-root", "vm_receipt_pin")]
    [InlineData("pin-worktree", "vm_receipt_pin")]
    [InlineData("root-root", "vm_receipt_unsafe_entry")]
    [InlineData("root-worktree", "vm_receipt_unsafe_entry")]
    [InlineData("pin-linked-worktree", "vm_receipt_pin")]
    [InlineData("root-linked-worktree", "vm_receipt_unsafe_entry")]
    public void EngineAttachFileRejectsPinOrRootInWorkspace(string placement, string code)
    {
        // Arrange
        (IVmReceiptIngressSource source, string receiptId) = ArrangeReceiptWorkspaceFault(placement);
        FleetEngine engine = CreateEngine(source);

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => engine.Dispatch("attach_file", AttachReceiptParameters(receiptId)));

        // Assert
        Assert.Equal(code, error.Code);
        Assert.Equal(0L, Scalar(Rows));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM attachments"));
        Assert.Equal([_attachment.Id], StoredFileIds(_task.Id));
    }

    // Test kind: collaboration guardrail test of legacy board ingress through the Engine route.
    [Fact]
    public void EngineAttachFileOnLegacyBoardRejectsWithoutChangingSchemaOrRows()
    {
        // Arrange
        Execute("DROP TABLE attachment_vm_receipts");
        Execute("ALTER TABLE tasks DROP COLUMN tags_json");
        var before = SchemaDump(_root);
        var receiptRoot = Path.Combine(_temp, "receipts");
        var pin = WritePinFile(Path.Combine(_temp, "legacy-pin.pem"));
        _ = WriteReceiptAt(
            Path.Combine(receiptRoot, "legacy-run", "receipt"),
            _task.Id,
            Head,
            [(Artifact, Png)]);
        FleetEngine engine = CreateEngine(new VmReceiptIngressSource(receiptRoot, pin));

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => engine.Dispatch("attach_file", AttachReceiptParameters("legacy-run")));

        // Assert
        Assert.Equal("vm_receipt_upgrade_required", error.Code);
        Assert.Equal(before, SchemaDump(_root));
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'attachment_vm_receipts'"));
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM pragma_table_info('tasks') WHERE name = 'tags_json'"));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM attachments"));
        Assert.Equal([_attachment.Id], StoredFileIds(_task.Id));
    }

    // Test kind: collaboration guardrail test of malformed receipt input on a cold legacy board.
    [Fact]
    public void EngineAttachFileRejectsMalformedReceiptOnColdLegacyBoardWithoutUpgrading()
    {
        // Arrange
        Execute("DROP TABLE attachment_vm_receipts");
        Execute("ALTER TABLE tasks DROP COLUMN tags_json");
        var before = SchemaDump(_root);
        var receiptRoot = Path.Combine(_temp, "receipts");
        var pin = WritePinFile(Path.Combine(_temp, "cold-legacy-pin.pem"));
        _ = WriteReceiptAt(
            Path.Combine(receiptRoot, "cold-legacy", "receipt"),
            _task.Id,
            Head,
            [(Artifact, Png)]);
        FleetEngine engine = CreateEngine(new VmReceiptIngressSource(receiptRoot, pin));
        var parameters = JsonElement.Parse(
            JsonSerializer.Serialize(new { id = _task.Id, receipt_id = "cold-legacy", extra = "x" }));

        // Act
        FleetException error = Assert.Throws<FleetException>(() => engine.Dispatch("attach_file", parameters));

        // Assert
        Assert.Equal("invalid_params", error.Code);
        Assert.Equal(before, SchemaDump(_root));
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'attachment_vm_receipts'"));
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM pragma_table_info('tasks') WHERE name = 'tags_json'"));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM attachments"));
    }

    // Test kind: true external-boundary integration test of receipt ingress on an uninitialized root.
    [Fact]
    public void EngineAttachFileWithReceiptIdRejectsUninitializedRoot()
    {
        // Arrange
        var root = NewRoot("uninitialized");
        var receiptRoot = Path.Combine(_temp, "receipts");
        var pin = WritePinFile(Path.Combine(_temp, "uninitialized-pin.pem"));
        _ = WriteReceiptAt(
            Path.Combine(receiptRoot, "uninitialized-run", "receipt"),
            _task.Id,
            Head,
            [(Artifact, Png)]);
        FleetEngine engine = CreateEngineAt(root, new VmReceiptIngressSource(receiptRoot, pin));
        var parameters = JsonElement.Parse(
            JsonSerializer.Serialize(new { id = _task.Id, receipt_id = "uninitialized-run" }));

        // Act
        FleetException error = Assert.Throws<FleetException>(() => engine.Dispatch("attach_file", parameters));

        // Assert
        Assert.Equal("not_initialized", error.Code);
        Assert.False(Directory.Exists(FleetRoot.FleetDirPath(root)));
    }

    // Test kind: state-based unit test of the Engine receipt ingress guard.
    [Fact]
    public void EngineAttachReceiptFailsClosedWithoutAnIngressBoard()
    {
        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => FleetEngine.AttachReceipt(null!, _task.Id, "run-1"));

        // Assert
        Assert.Equal("vm_receipt_pin", error.Code);
    }

    // Test kind: collaboration test of the Engine receipt command handler routing.
    [Fact]
    public void EngineReceiptCommandHandlerDelegatesOnceToNamedWritePort()
    {
        // Arrange
        var port = new RecordingEngineReceiptWritePort(_board);
        var handler = new OcFleet.Engine.BoardTaskCommandHandler(port);
        var files = new SentinelReceiptFiles();

        // Act
        IReadOnlyList<FleetAttachment> result = handler.AddReceiptAttachments(_task.Id, files, "verifier");

        // Assert
        Assert.Same(port.Result, result);
        var call = Assert.Single(port.Calls);
        Assert.Equal(_task.Id, call.TaskId);
        Assert.Same(files, call.Files);
        Assert.Equal("verifier", call.Actor);
        Assert.Equal(0L, Scalar(Rows));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM attachments"));
    }

    // Test kind: collaboration test of the CLI receipt command handler routing.
    [Fact]
    public void CliReceiptCommandHandlerDelegatesOnceToNamedWritePort()
    {
        // Arrange
        var port = new RecordingCliReceiptWritePort(_board);
        var handler = new OcFleet.Cli.BoardTaskCommandHandler(port);
        var files = new SentinelReceiptFiles();

        // Act
        IReadOnlyList<FleetAttachment> result = handler.AddReceiptAttachments(_task.Id, files, "verifier");

        // Assert
        Assert.Same(port.Result, result);
        var call = Assert.Single(port.Calls);
        Assert.Equal(_task.Id, call.TaskId);
        Assert.Same(files, call.Files);
        Assert.Equal("verifier", call.Actor);
        Assert.Equal(0L, Scalar(Rows));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM attachments"));
    }

    // Test kind: collaboration guardrail proving the Engine adapter routes receipt
    // ingress through the command handler's named write port and not directly to the board.
    [Fact]
    public void EngineAdapterAttachReceiptRoutesThroughCommandHandler()
    {
        // Arrange
        var port = new RecordingEngineReceiptWritePort(_board);
        var files = new SentinelReceiptFiles();
        var ingress = new RecordingReceiptIngressSource(files);
        var adapter = new OcFleet.Engine.FleetBoardAdapter(
            _board,
            new BoardQueryHandler(new FleetBoardReadAdapter(_board)),
            new BoardCommandHandler(new FleetBoardWriteAdapter(_board)),
            new DeliveryCommandHandler(_board),
            new DeliveryQueryHandler(new FleetDeliveries(_root, TestClocks.Real(), TestFiles.FileSystem)),
            new OcFleet.Engine.BoardTaskCommandHandler(port),
            new OcFleet.Engine.BoardDetailQueryHandler(new OcFleet.Engine.FleetBoardDetailReadAdapter(_board)),
            ingress);

        // Act
        IReadOnlyList<FleetAttachment> result = adapter.AttachReceipt(_task.Id, "run-1", "verifier");

        // Assert
        Assert.Same(port.Result, result);
        var call = Assert.Single(port.Calls);
        Assert.Equal(_task.Id, call.TaskId);
        Assert.Same(files, call.Files);
        Assert.Equal("verifier", call.Actor);
        Assert.Equal(
            (_task.Id, _root, _board.WorktreePath(_task.Id), "run-1"),
            Assert.Single(ingress.Opens));
        Assert.Equal(0L, Scalar(Rows));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM attachments"));
    }

    // Test kind: collaboration guardrail proving the CLI adapter routes receipt
    // ingress through the command handler's named write port and not directly to the board.
    [Fact]
    public void CliAdapterAttachReceiptRoutesThroughCommandHandler()
    {
        // Arrange
        var port = new RecordingCliReceiptWritePort(_board);
        var files = new SentinelReceiptFiles();
        var ingress = new RecordingReceiptIngressSource(files);
        var adapter = new OcFleet.Cli.FleetBoardAdapter(
            _board,
            new BoardQueryHandler(new FleetBoardReadAdapter(_board)),
            new BoardCommandHandler(new FleetBoardWriteAdapter(_board)),
            new OcFleet.Cli.BoardTaskCommandHandler(port),
            new OcFleet.Cli.BoardMetricsQueryHandler(new OcFleet.Cli.FleetBoardMetricsReadAdapter(_board)),
            ingress);

        // Act
        IReadOnlyList<FleetAttachment> result = adapter.AttachReceipt(_task.Id, "run-1", "verifier");

        // Assert
        Assert.Same(port.Result, result);
        var call = Assert.Single(port.Calls);
        Assert.Equal(_task.Id, call.TaskId);
        Assert.Same(files, call.Files);
        Assert.Equal("verifier", call.Actor);
        Assert.Equal(
            (_task.Id, _root, _board.WorktreePath(_task.Id), "run-1"),
            Assert.Single(ingress.Opens));
        Assert.Equal(0L, Scalar(Rows));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM attachments"));
    }

    // Test kind: state-based unit test of the Engine receipt command handler port guard.
    [Fact]
    public void EngineReceiptCommandHandlerFailsClosedWithoutNamedWritePort()
    {
        // Arrange
        var parser = new OcFleet.Engine.BoardTaskCommandHandler(null!);
        var files = new DirectoryReceiptFiles(WriteReceipt("engine-handler"));

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => parser.AddReceiptAttachments(_task.Id, files));

        // Assert
        Assert.Equal("vm_receipt_pin", error.Code);
    }

    // Test kind: state-based unit test of the CLI receipt command handler port guard.
    [Fact]
    public void CliReceiptCommandHandlerFailsClosedWithoutNamedWritePort()
    {
        // Arrange
        var parser = new OcFleet.Cli.BoardTaskCommandHandler(null!);
        var files = new DirectoryReceiptFiles(WriteReceipt("cli-handler"));

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => parser.AddReceiptAttachments(_task.Id, files));

        // Assert
        Assert.Equal("vm_receipt_pin", error.Code);
    }

    // Test kind: contract test of the CLI receipt board source with an injected receipt source.
    [Fact]
    public void CliBoardSourceWithReceiptIngressIngestsSignedReceipt()
    {
        // Arrange
        var receiptRoot = Path.Combine(_temp, "receipts");
        var pin = WritePinFile(Path.Combine(_temp, "cli-source-pin.pem"));
        const string receiptId = "cli-source";
        _ = WriteReceiptAt(
            Path.Combine(receiptRoot, receiptId, "receipt"),
            _task.Id,
            Head,
            [(Artifact, Png)]);
        var source = new VmReceiptIngressSource(receiptRoot, pin);
        var git = new SystemGitProbe();
        var processes = new SystemProcessRunner();
        var boards = new SqliteBoardSource(
            git,
            processes,
            new SystemDeliveryProcess(processes, git),
            TestFiles.FileSystem,
            TestClocks.Real(),
            receiptPin: source);
        var boardSource = new OcFleet.Cli.FleetBoardSource(
            new FixedRootLocator(_root),
            boards,
            git,
            processes,
            TestFiles.FileSystem,
            source);
        var console = new TestCliConsole();
        var host = new OcFleet.Cli.CliHost(
            console,
            null!,
            null!,
            boardSource,
            null!,
            null!,
            null!,
            null!,
            null!);

        // Act
        var code = host.Run(["attach-receipt", _task.Id, "--receipt", receiptId, "--json"]);

        // Assert
        Assert.Equal(0, code);
        using JsonDocument output = JsonDocument.Parse(console.Output);
        Assert.Equal(Artifact, Assert.Single(output.RootElement.EnumerateArray()).GetProperty("original_file_name").GetString());
        Assert.Equal(1L, Scalar(Rows));
        Assert.Equal(2L, Scalar("SELECT COUNT(*) FROM attachments"));
    }

    // Test kind: state-based unit test of the CLI receipt command guard.
    [Fact]
    public void CliAttachReceiptFailsClosedWithoutReceiptCapableBoard()
    {
        // Arrange
        var console = new TestCliConsole();
        var host = new OcFleet.Cli.CliHost(
            console,
            null!,
            null!,
            new NullBoardSource(),
            null!,
            null!,
            null!,
            null!,
            null!);

        // Act
        var code = host.Run(["attach-receipt", _task.Id, "--receipt", "run-1", "--json"]);

        // Assert
        Assert.Equal(1, code);
        using JsonDocument output = JsonDocument.Parse(console.Output);
        Assert.Equal("vm_receipt_pin", output.RootElement.GetProperty("code").GetString());
    }

    // Test kind: collaboration guardrail test that invalid attach-receipt arguments never open or upgrade a board.
    [Theory]
    [InlineData("missing-receipt", "usage")]
    [InlineData("missing-receipt-before-json", "usage")]
    [InlineData("blank-receipt", "usage")]
    [InlineData("repeated-receipt", "usage")]
    [InlineData("missing-task", "usage")]
    [InlineData("extra-positional", "usage")]
    [InlineData("extra-option", "usage")]
    [InlineData("duplicate-root", "usage")]
    [InlineData("blank-root", "usage")]
    [InlineData("missing-root-value", "usage")]
    [InlineData("json-with-value", "usage")]
    [InlineData("duplicate-json", "usage")]
    [InlineData("unsafe-task", "invalid_attachment_path")]
    [InlineData("unsafe-receipt", "vm_receipt_unsafe_entry")]
    public void CliAttachReceiptRejectsInvalidArgumentsBeforeOpeningOrUpgradingBoard(
        string kind,
        string expectedCode)
    {
        // Arrange
        Execute("DROP TABLE attachment_vm_receipts");
        Execute("ALTER TABLE tasks DROP COLUMN tags_json");
        var before = SchemaDump(_root);
        string[] args = kind switch
        {
            "missing-receipt" => ["attach-receipt", _task.Id, "--json"],
            "missing-receipt-before-json" => ["attach-receipt", _task.Id, "--receipt", "--json"],
            "blank-receipt" => ["attach-receipt", _task.Id, "--receipt=", "--json"],
            "repeated-receipt" => ["attach-receipt", _task.Id, "--receipt", "run-a", "--receipt", "run-b", "--json"],
            "missing-task" => ["attach-receipt", "--receipt", "run-a", "--json"],
            "extra-positional" => ["attach-receipt", _task.Id, "extra", "--receipt", "run-a", "--json"],
            "extra-option" => ["attach-receipt", _task.Id, "--receipt", "run-a", "--force", "--json"],
            "duplicate-root" => ["attach-receipt", _task.Id, "--receipt", "run-a", "--root", _root, "--root", _root, "--json"],
            "blank-root" => ["attach-receipt", _task.Id, "--receipt", "run-a", "--root=", "--json"],
            "missing-root-value" => ["attach-receipt", _task.Id, "--receipt", "run-a", "--root", "--json"],
            "json-with-value" => ["attach-receipt", _task.Id, "--receipt", "run-a", "--json=true", "--json"],
            "duplicate-json" => ["attach-receipt", _task.Id, "--receipt", "run-a", "--json", "--json"],
            "unsafe-task" => ["attach-receipt", "../bad", "--receipt", "run-a", "--json"],
            "unsafe-receipt" => ["attach-receipt", _task.Id, "--receipt", "../bad", "--json"],
            _ => throw new InvalidOperationException($"unknown kind {kind}"),
        };
        var source = new FailingReceiptBoardSource();
        var console = new TestCliConsole();
        var host = CreateCliHost(source, console);

        // Act
        var code = host.Run(args);

        // Assert
        Assert.Equal(1, code);
        using JsonDocument output = JsonDocument.Parse(console.Output);
        Assert.Equal(expectedCode, output.RootElement.GetProperty("code").GetString());
        Assert.Empty(source.OpenCalls);
        Assert.Empty(source.OpenReceiptCalls);
        Assert.Equal(before, SchemaDump(_root));
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'attachment_vm_receipts'"));
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM pragma_table_info('tasks') WHERE name = 'tags_json'"));
    }

    // Test kind: collaboration guardrail test of legacy board ingress through the CLI attach-receipt verb.
    [Fact]
    public void CliAttachReceiptOnLegacyBoardRejectsWithoutChangingSchemaOrRows()
    {
        // Arrange
        Execute("DROP TABLE attachment_vm_receipts");
        Execute("ALTER TABLE tasks DROP COLUMN tags_json");
        var before = SchemaDump(_root);
        const string receiptId = "cli-legacy";
        var receiptRoot = Path.Combine(_temp, "receipts");
        var pin = WritePinFile(Path.Combine(_temp, "cli-legacy-pin.pem"));
        _ = WriteReceiptAt(
            Path.Combine(receiptRoot, receiptId, "receipt"),
            _task.Id,
            Head,
            [(Artifact, Png)]);
        var source = new VmReceiptIngressSource(receiptRoot, pin);
        var git = new SystemGitProbe();
        var processes = new SystemProcessRunner();
        var boards = new SqliteBoardSource(
            git,
            processes,
            new SystemDeliveryProcess(processes, git),
            TestFiles.FileSystem,
            TestClocks.Real(),
            receiptPin: source);
        var boardSource = new OcFleet.Cli.FleetBoardSource(
            new FixedRootLocator(_root),
            boards,
            git,
            processes,
            TestFiles.FileSystem,
            source);
        var console = new TestCliConsole();
        var host = CreateCliHost(boardSource, console);

        // Act
        var code = host.Run(["attach-receipt", _task.Id, "--receipt", receiptId, "--json"]);

        // Assert
        Assert.Equal(1, code);
        using JsonDocument output = JsonDocument.Parse(console.Output);
        Assert.Equal("vm_receipt_upgrade_required", output.RootElement.GetProperty("code").GetString());
        Assert.Equal(before, SchemaDump(_root));
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM pragma_table_info('tasks') WHERE name = 'tags_json'"));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM attachments"));
    }

    // Test kind: contract test of the CLI receipt board source with a non-SQLite board source wrapper.
    [Fact]
    public void CliReceiptBoardSourceFallsBackToSuppliedSourceWhenNotSqlite()
    {
        // Arrange
        const string receiptId = "wrapper-run";
        var receiptRoot = Path.Combine(_temp, "receipts");
        var pin = WritePinFile(Path.Combine(_temp, "wrapper-pin.pem"));
        _ = WriteReceiptAt(
            Path.Combine(receiptRoot, receiptId, "receipt"),
            _task.Id,
            Head,
            [(Artifact, Png)]);
        var source = new VmReceiptIngressSource(receiptRoot, pin);
        var git = new SystemGitProbe();
        var processes = new SystemProcessRunner();
        var sqlite = new SqliteBoardSource(
            git,
            processes,
            new SystemDeliveryProcess(processes, git),
            TestFiles.FileSystem,
            TestClocks.Real(),
            receiptPin: source);
        var boardSource = new OcFleet.Cli.FleetBoardSource(
            new FixedRootLocator(_root),
            new WrappingBoardSource(sqlite),
            git,
            processes,
            TestFiles.FileSystem,
            source);

        // Act
        IReadOnlyList<FleetAttachment> attachments = boardSource.OpenReceipt(null).AttachReceipt(_task.Id, receiptId);

        // Assert
        Assert.Equal(Artifact, Assert.Single(attachments).OriginalFileName);
    }

    // Test kind: true external-boundary integration test of Engine import-port pin wiring.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EngineImportPortWithPinRestoresReceiptBearingBackup(bool replace)
    {
        // Arrange
        _board.SaveVmReceipt(Request());
        var archive = Export();
        var target = NewTarget(replace);
        IEngineImportPort port = FleetEngineFactory.CreateImportPort(target, TestFiles.FileSystem, _signer);

        // Act
        _ = port.Import(archive, replace);

        // Assert
        Assert.Equal(1L, Scalar(Rows, target));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM tasks", target));
    }

    // Test kind: true external-boundary integration test of Engine import-port pin rejection.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EngineImportPortWithoutPinRejectsReceiptBearingBackup(bool replace)
    {
        // Arrange
        _board.SaveVmReceipt(Request());
        var archive = Export();
        var target = NewTarget(replace);
        var before = Snapshot(target);
        IEngineImportPort port = FleetEngineFactory.CreateImportPort(target, TestFiles.FileSystem);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => port.Import(archive, replace));

        // Assert
        Assert.Equal("vm_receipt_pin", error.Code);
        Assert.Equal(before, Snapshot(target));
    }

    // Test kind: true external-boundary integration test of CLI import pin wiring.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CliImportWithEnvironmentPinRestoresReceiptBearingBackup(bool replace)
    {
        // Arrange
        _board.SaveVmReceipt(Request());
        var archive = Export();
        var target = NewTarget(replace);
        Directory.CreateDirectory(Path.Combine(_temp, "receipts"));
        var pin = Path.Combine(_temp, "cli-import-pin.pem");
        await File.WriteAllTextAsync(pin, _signer.ReadPublicPem()!);
        var home = Path.Combine(_temp, "cli-import-home");
        Directory.CreateDirectory(home);
        var work = Path.Combine(_temp, "cli-import-work");
        Directory.CreateDirectory(work);
        var arguments = new List<string> { "import", archive, "--root", target, "--json" };
        if (replace)
        {
            arguments.Add("--replace");
        }

        ProcessStartInfo start = ShippedProcessInfo(
            work,
            home,
            "OcFleet.Cli",
            "fleetctl.dll",
            [Path.Combine(_temp, "receipts"), pin],
            [.. arguments]);

        // Act
        (var code, _, var error) = await RunShippedCli(start);

        // Assert
        Assert.True(code == 0, $"fleetctl import exited {code}: {error}");
        Assert.Equal(1L, Scalar(Rows, target));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM tasks", target));
    }

    // Test kind: true external-boundary integration test of CLI import pin rejection.
    [Fact]
    public async Task CliImportWithoutEnvironmentPinRejectsReceiptBearingBackup()
    {
        // Arrange
        _board.SaveVmReceipt(Request());
        var archive = Export();
        var target = NewTarget(replace: false);
        var before = Snapshot(target);
        var home = Path.Combine(_temp, "cli-missing-home");
        Directory.CreateDirectory(home);
        var work = Path.Combine(_temp, "cli-missing-work");
        Directory.CreateDirectory(work);
        ProcessStartInfo start = ShippedProcessInfo(
            work,
            home,
            "OcFleet.Cli",
            "fleetctl.dll",
            null,
            "import",
            archive,
            "--root",
            target,
            "--json");

        // Act
        (var code, var output, _) = await RunShippedCli(start);

        // Assert
        Assert.Equal(1, code);
        using JsonDocument failure = JsonDocument.Parse(output);
        Assert.Equal("vm_receipt_pin", failure.RootElement.GetProperty("code").GetString());
        Assert.Equal(before, Snapshot(target));
    }

    // Test kind: true external-boundary integration test of CLI import/replace pin scoping to the target root.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CliImportWithPinInsideTargetRootRejectsReceiptBearingBackup(bool replace)
    {
        // Arrange
        _board.SaveVmReceipt(Request());
        var archive = Export();
        var target = NewTarget(replace);
        var before = Snapshot(target);
        Directory.CreateDirectory(Path.Combine(_temp, "receipts"));
        var pin = WritePinFile(Path.Combine(target, "target-pin.pem"));
        var home = Path.Combine(_temp, "cli-target-pin-home");
        Directory.CreateDirectory(home);
        var work = Path.Combine(_temp, "cli-target-pin-work");
        Directory.CreateDirectory(work);
        var arguments = new List<string> { "import", archive, "--root", target, "--json" };
        if (replace)
        {
            arguments.Add("--replace");
        }

        ProcessStartInfo start = ShippedProcessInfo(
            work,
            home,
            "OcFleet.Cli",
            "fleetctl.dll",
            [Path.Combine(_temp, "receipts"), pin],
            [.. arguments]);

        // Act
        (var code, var output, _) = await RunShippedCli(start);

        // Assert
        Assert.Equal(1, code);
        using JsonDocument failure = JsonDocument.Parse(output);
        Assert.Equal("vm_receipt_pin", failure.RootElement.GetProperty("code").GetString());
        Assert.Equal(before, Snapshot(target));
    }

    private static async Task<(int Code, string Output, string Error)> RunShippedCli(ProcessStartInfo start)
    {
        using Process process = Process.Start(start) ?? throw new InvalidOperationException("could not start fleetctl");
        Task<string> output = process.StandardOutput.ReadToEndAsync();
        Task<string> error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
        return (process.ExitCode, await output, await error);
    }

    // Test kind: true external-boundary integration test through the shipped Engine
    // tool route, real SQLite board, receipt files, and environment-injected pin.
    [Fact]
    public async Task EngineToolAttachFileWithReceiptIdStoresEveryListedPng()
    {
        // Arrange
        const string receiptId = "engine-run";
        var directory = WriteReceiptAt(
            Path.Combine(_temp, "receipts", receiptId, "receipt"),
            _task.Id,
            Head,
            [(Artifact, Png), ("before-panel.png", Png2)]);
        var pin = Path.Combine(_temp, "engine-pin.pem");
        await File.WriteAllTextAsync(pin, _signer.ReadPublicPem()!);
        var home = Path.Combine(_temp, "engine-home");
        Directory.CreateDirectory(home);
        var work = Path.Combine(_temp, "engine-work");
        Directory.CreateDirectory(work);
        (Process process, Task<string> stderr) = StartShippedEngine(work, home, Path.Combine(_temp, "receipts"), pin);
        try
        {
            var request = new Dictionary<string, object?>
            {
                ["id"] = "receipt",
                ["method"] = "tool",
                ["params"] = new
                {
                    root = _root,
                    name = "fleet_attach_file",
                    input = new { id = _task.Id, receipt_id = receiptId },
                    session = "ses_worker",
                },
            };

            // Act
            (var line, var exitCode, var childError) = await SendShippedEngineRequest(
                process,
                stderr,
                JsonSerializer.Serialize(request));

            // Assert
            Assert.True(exitCode == 0, $"engine exited {exitCode}: {childError}");
            Assert.False(string.IsNullOrWhiteSpace(line), "engine returned no response");
            using JsonDocument responseDocument = JsonDocument.Parse(line!);
            JsonElement response = responseDocument.RootElement.Clone();
            var failure = response.TryGetProperty("error", out JsonElement error) ? error.GetRawText() : string.Empty;
            Assert.True(failure.Length == 0, $"expected receipt ingress success but Engine returned {failure}");
            var tool = response.GetProperty("result");
            using JsonDocument attachmentDocument = JsonDocument.Parse(tool.GetProperty("content").GetString()!);
            JsonElement attachments = attachmentDocument.RootElement.Clone();
            Assert.Equal(
                [Artifact, "before-panel.png"],
                attachments.EnumerateArray()
                    .Select(item => item.GetProperty("original_file_name").GetString()!)
                    .ToArray());
            Assert.All(attachments.EnumerateArray(), item => Assert.Equal("image/png", item.GetProperty("media_type").GetString()));
            Assert.Equal(Png, await File.ReadAllBytesAsync(Path.Combine(_root, attachments[0].GetProperty("storage_path").GetString()!)));
            Assert.Equal(Png2, await File.ReadAllBytesAsync(Path.Combine(_root, attachments[1].GetProperty("storage_path").GetString()!)));
            Assert.Equal(2L, Scalar(Rows));
            Assert.Equal(3L, Scalar("SELECT COUNT(*) FROM attachments"));
            Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM events WHERE kind = 'vm_receipt_ingested'"));
            Assert.True(Directory.Exists(Path.GetDirectoryName(directory)));
        }
        finally
        {
            CleanupShippedProcess(process);
        }
    }

    // Test kind: true external-boundary integration test through the shipped Engine
    // running with both its working directory and HOME under the receipt root and pin.
    [Fact]
    public async Task EngineToolAttachFileWithReceiptIdAllowsPinAndRootUnderHomeWorkingDirectory()
    {
        // Arrange
        Execute("DROP TABLE attachment_vm_receipts");
        var home = Path.Combine(_temp, "engine-home-cwd");
        Directory.CreateDirectory(home);
        var boardRoot = Path.Combine(home, "board");
        var worktree = Path.Combine(home, "worktree");
        new FleetDbContextFactory(boardRoot, create: true).EnsureCreated();
        FleetBoard localBoard = TestBoards.Open(boardRoot);
        FleetTask homeTask = localBoard.AddTask(new AddTaskRequest { Title = "home task" });
        ExecuteDatabase(FleetRoot.BoardPath(boardRoot), $"UPDATE tasks SET head_sha = '{Head}'");
        const string receiptId = "engine-home-run";
        var receiptRoot = Path.Combine(worktree, "receipts");
        var pin = Path.Combine(worktree, "pin.pem");
        _ = WriteReceiptAt(
            Path.Combine(receiptRoot, receiptId, "receipt"),
            homeTask.Id,
            Head,
            [(Artifact, Png)]);
        await File.WriteAllTextAsync(pin, _signer.ReadPublicPem()!);
        (Process process, Task<string> stderr) = StartShippedEngine(home, home, receiptRoot, pin);
        try
        {
            var request = new Dictionary<string, object?>
            {
                ["id"] = "home-receipt",
                ["method"] = "tool",
                ["params"] = new
                {
                    root = boardRoot,
                    name = "fleet_attach_file",
                    input = new { id = homeTask.Id, receipt_id = receiptId },
                },
            };

            // Act
            (var line, var exitCode, var childError) = await SendShippedEngineRequest(
                process,
                stderr,
                JsonSerializer.Serialize(request));

            // Assert
            Assert.True(exitCode == 0, $"engine exited {exitCode}: {childError}");
            using JsonDocument response = JsonDocument.Parse(line!);
            Assert.False(response.RootElement.TryGetProperty("error", out _), line);
            Assert.Equal(1L, Scalar(Rows, boardRoot));
            Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM attachments", boardRoot));
        }
        finally
        {
            CleanupShippedProcess(process);
        }
    }

    // Test kind: true external-boundary integration test through the shipped CLI
    // attach-receipt verb, real SQLite board, receipt files, and environment pin.
    [Fact]
    public async Task CliAttachReceiptWithReceiptIdStoresEveryListedPng()
    {
        // Arrange
        const string receiptId = "cli-run";
        _ = WriteReceiptAt(
            Path.Combine(_temp, "receipts", receiptId, "receipt"),
            _task.Id,
            Head,
            [(Artifact, Png), ("before-panel.png", Png2)]);
        var pin = Path.Combine(_temp, "cli-pin.pem");
        await File.WriteAllTextAsync(pin, _signer.ReadPublicPem()!);
        var home = Path.Combine(_temp, "cli-home");
        Directory.CreateDirectory(home);
        var work = Path.Combine(_temp, "cli-work");
        Directory.CreateDirectory(work);
        ProcessStartInfo start = ShippedProcessInfo(
            work,
            home,
            "OcFleet.Cli",
            "fleetctl.dll",
            [Path.Combine(_temp, "receipts"), pin],
            "attach-receipt",
            _task.Id,
            "--receipt",
            receiptId,
            "--root",
            _root,
            "--json");

        // Act
        (var code, var stdout, var stderr) = await RunShippedCli(start);

        // Assert
        Assert.True(code == 0, $"fleetctl exited {code}: {stderr}");
        using JsonDocument attachmentDocument = JsonDocument.Parse(stdout);
        JsonElement attachments = attachmentDocument.RootElement.Clone();
        Assert.Equal(
            [Artifact, "before-panel.png"],
            attachments.EnumerateArray()
                .Select(item => item.GetProperty("original_file_name").GetString()!)
                .ToArray());
        Assert.All(attachments.EnumerateArray(), item => Assert.Equal("image/png", item.GetProperty("media_type").GetString()));
        Assert.Equal(2L, Scalar(Rows));
        Assert.Equal(3L, Scalar("SELECT COUNT(*) FROM attachments"));
    }

    private static (Process Process, Task<string> Stderr) StartShippedEngine(
        string workDirectory,
        string home,
        string receiptRoot,
        string pin)
    {
        ProcessStartInfo start = ShippedProcessInfo(
            workDirectory,
            home,
            "OcFleet.Engine",
            "oc-fleet-engine.dll",
            [receiptRoot, pin]);
        Process process = Process.Start(start) ?? throw new InvalidOperationException("could not start oc-fleet-engine");
        return (process, process.StandardError.ReadToEndAsync());
    }

    private static ProcessStartInfo ShippedProcessInfo(
        string workDirectory,
        string home,
        string project,
        string assembly,
        string[]? receiptEnvironment,
        params string[] arguments)
    {
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = workDirectory,
        };
        start.Environment["HOME"] = home;
        start.Environment["XDG_STATE_HOME"] = Path.Combine(home, "state");
        start.Environment.Remove("OC_FLEET_VM_RECEIPT_ROOT");
        start.Environment.Remove("OC_FLEET_VM_RECEIPT_PIN");
        if (receiptEnvironment is not null)
        {
            start.Environment["OC_FLEET_VM_RECEIPT_ROOT"] = receiptEnvironment[0];
            start.Environment["OC_FLEET_VM_RECEIPT_PIN"] = receiptEnvironment[1];
        }

        start.ArgumentList.Add(AssemblyPath(project, assembly));
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        return start;
    }

    private static string AssemblyPath(string project, string assembly)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "OcFleet.slnx")))
        {
            directory = directory.Parent;
        }

        if (directory is null)
        {
            throw new InvalidOperationException("could not locate OcFleet.slnx");
        }

        var output = new DirectoryInfo(AppContext.BaseDirectory);
        var configuration = output.Parent?.Name ?? "Release";
        var framework = output.Name;
        var path = Path.Combine(directory.FullName, "src", project, "bin", configuration, framework, assembly);
        return File.Exists(path)
            ? path
            : throw new InvalidOperationException($"{assembly} is not built at {path}");
    }

    private static async Task<(string? Line, int ExitCode, string Error)> SendShippedEngineRequest(
        Process process,
        Task<string> stderr,
        string request)
    {
        await process.StandardInput.WriteLineAsync(request);
        await process.StandardInput.FlushAsync();
        var line = await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(60));
        (var exitCode, var error) = await StopShippedProcess(process, stderr);
        return (line, exitCode, error);
    }

    private static async Task<(int ExitCode, string Error)> StopShippedProcess(Process process, Task<string> stderr)
    {
        try
        {
            process.StandardInput.Close();
        }
        catch (InvalidOperationException)
        {
            // The child already closed its input.
        }

        if (!process.WaitForExit(10_000))
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
        }

        var error = await stderr;
        return (process.ExitCode, error);
    }

    private static void CleanupShippedProcess(Process process)
    {
        if (!process.HasExited)
        {
            process.Kill(entireProcessTree: true);
            _ = process.WaitForExit(10_000);
        }

        process.Dispose();
    }

    private FleetEngine CreateEngine(IVmReceiptIngressSource? receiptIngress) =>
        CreateEngineAt(_root, receiptIngress);

    private static FleetEngine CreateEngineAt(string root, IVmReceiptIngressSource? receiptIngress)
    {
        var git = new SystemGitProbe();
        var processes = new SystemProcessRunner();
        IClock clock = TestClocks.Real();
        var boards = new SqliteBoardSource(
            git,
            processes,
            new SystemDeliveryProcess(processes, git),
            TestFiles.FileSystem,
            clock,
            receiptPin: receiptIngress);
        var factory = new FleetEngineFactory(
            new FleetRootPaths(TestFiles.FileSystem),
            new FleetGitRunner(git),
            new SystemEngineProcesses(processes),
            new SystemEngineEnvironment(),
            new FleetCapacityProbe(git, TestFiles.FileSystem, clock),
            new FleetConfigLoader(TestFiles.FileSystem),
            clock,
            boards,
            new SqliteBoardStoreFactory(),
            new SqliteBoardProbe(TestFiles.FileSystem),
            git,
            git,
            processes,
            TestFiles.FileSystem,
            receiptIngress: receiptIngress);
        return (FleetEngine)factory.Create(root);
    }

    private static OcFleet.Cli.CliHost CreateCliHost(
        OcFleet.Cli.IBoardSource boardSource,
        TestCliConsole console) =>
        new(
            console,
            null!,
            null!,
            boardSource,
            null!,
            null!,
            null!,
            null!,
            null!);

    // Test kind: contract test of checkout exclusion for both receipt root and pin.
    [Fact]
    public void FromEnvironmentRejectsReceiptRootInsideCheckout()
    {
        // Arrange
        var checkout = Path.Combine(_temp, "checkout-root");
        var receiptRoot = Path.Combine(checkout, "receipts");
        var pin = WritePinFile(Path.Combine(_temp, "checkout-root-pin.pem"));
        _ = WriteReceiptAt(
            Path.Combine(receiptRoot, "run-1", "receipt"),
            _task.Id,
            Head,
            [(Artifact, Png)]);
        var variables = new Dictionary<string, string?>
        {
            [VmReceiptIngressSource.RootVariable] = receiptRoot,
            [VmReceiptIngressSource.PinVariable] = pin,
        };
        var source = VmReceiptIngressSource.FromEnvironment(
            name => variables.GetValueOrDefault(name),
            checkout);

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => source.Open("run-1", _root, Path.Combine(_root, "worktree")));

        // Assert
        Assert.Equal("vm_receipt_unsafe_entry", error.Code);
    }

    // Test kind: contract test of checkout exclusion disabled when no checkout is supplied.
    [Fact]
    public void FromEnvironmentWithoutCheckoutAllowsRootAndPin()
    {
        // Arrange
        var receiptRoot = Path.Combine(_temp, "receipts");
        var pin = WritePinFile(Path.Combine(_temp, "no-checkout-pin.pem"));
        _ = WriteReceiptAt(
            Path.Combine(receiptRoot, "run-1", "receipt"),
            _task.Id,
            Head,
            [(Artifact, Png)]);
        var variables = new Dictionary<string, string?>
        {
            [VmReceiptIngressSource.RootVariable] = receiptRoot,
            [VmReceiptIngressSource.PinVariable] = pin,
        };
        var source = VmReceiptIngressSource.FromEnvironment(
            name => variables.GetValueOrDefault(name),
            null);

        // Act
        IVmReceiptFiles files = source.Open("run-1", _root, Path.Combine(_root, "worktree"));

        // Assert
        Assert.Equal(Png, files.Read("files/" + Artifact, VmReceiptContract.MaxFileBytes));
    }

    // Test kind: contract test of the CLI root-scoped backup command adapter wiring.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CliCreateBackupCommandsRoutesImportAndReplaceThroughScopedPin(bool replace)
    {
        // Arrange
        _board.SaveVmReceipt(Request());
        var archive = Export();
        var target = NewTarget(replace);
        Directory.CreateDirectory(Path.Combine(_temp, "receipts"));
        var pin = WritePinFile(Path.Combine(target, "scoped-pin.pem"));
        var receiptIngress = new VmReceiptIngressSource(Path.Combine(_temp, "receipts"), pin);
        var files = new SystemFleetFileSystem();
        OcFleet.Cli.IBackupCommandPort commands = OcFleet.Cli.Composition.CreateBackupCommands(
            target,
            files,
            receiptIngress,
            new ZipBackupArchiveReader(),
            new BackupArchiveValidator(),
            new FileBackupLock(files),
            new FileBackupRestoreJournalStore(files),
            new SqliteBoardConnectionPool());

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () =>
            {
                _ = replace ? commands.Replace(target, archive) : commands.Import(target, archive);
            });

        // Assert
        Assert.Equal("vm_receipt_pin", error.Code);
    }

    // Test kind: contract test of the root-scoped backup command adapter import forwarding.
    [Fact]
    public void RootScopedBackupCommandAdapterForwardsImportToTheResolvedRoot()
    {
        // Arrange
        var port = new RecordingBackupCommandPort();
        List<string> roots = [];
        var adapter = new OcFleet.Cli.RootScopedBackupCommandAdapter(root =>
        {
            roots.Add(root);
            return port;
        });

        // Act
        ImportFleetResult result = adapter.Import("/target", "archive.zip");

        // Assert
        Assert.Equal("/target", Assert.Single(roots));
        Assert.Equal(("import", "/target", "archive.zip"), Assert.Single(port.Calls));
        Assert.Equal("archive.zip", result.Archive);
    }

    // Test kind: contract test of the root-scoped backup command adapter replace forwarding.
    [Fact]
    public void RootScopedBackupCommandAdapterForwardsReplaceToTheResolvedRoot()
    {
        // Arrange
        var port = new RecordingBackupCommandPort();
        List<string> roots = [];
        var adapter = new OcFleet.Cli.RootScopedBackupCommandAdapter(root =>
        {
            roots.Add(root);
            return port;
        });

        // Act
        ImportFleetResult result = adapter.Replace("/target", "archive.zip");

        // Assert
        Assert.Equal("/target", Assert.Single(roots));
        Assert.Equal(("replace", "/target", "archive.zip"), Assert.Single(port.Calls));
        Assert.Equal("archive.zip", result.Archive);
    }

    // Test kind: contract test of checkout exclusion for the pin.
    [Fact]
    public void FromEnvironmentRejectsPinInsideCheckout()
    {
        // Arrange
        var checkout = Path.Combine(_temp, "checkout-pin");
        var receiptRoot = Path.Combine(_temp, "receipts");
        var pin = WritePinFile(Path.Combine(checkout, "pin.pem"));
        _ = WriteReceiptAt(
            Path.Combine(receiptRoot, "run-1", "receipt"),
            _task.Id,
            Head,
            [(Artifact, Png)]);
        var variables = new Dictionary<string, string?>
        {
            [VmReceiptIngressSource.RootVariable] = receiptRoot,
            [VmReceiptIngressSource.PinVariable] = pin,
        };
        var source = VmReceiptIngressSource.FromEnvironment(
            name => variables.GetValueOrDefault(name),
            checkout);

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => source.Open("run-1", _root, Path.Combine(_root, "worktree")));

        // Assert
        Assert.Equal("vm_receipt_pin", error.Code);
    }

    // Test kind: state-based unit test of Engine receipt checkout selection.
    [Theory]
    [InlineData("home", true, false)]
    [InlineData("non-checkout", false, false)]
    [InlineData("checkout", true, true)]
    public void EngineReceiptCheckoutSelectsOnlyRealNonHomeCheckouts(
        string location,
        bool insideWorkTree,
        bool expectedCheckout)
    {
        // Arrange
        var home = Path.Combine(_temp, "engine-home");
        var work = Path.Combine(_temp, "engine-work");
        Directory.CreateDirectory(home);
        Directory.CreateDirectory(work);
        var current = location == "home" ? home : work;
        var probe = new FixedGitProbe(insideWorkTree);

        // Act
        string? checkout = OcFleet.Engine.Composition.ReceiptCheckout(probe, current, home);

        // Assert
        Assert.Equal(expectedCheckout ? work : null, checkout);
    }

    // Test kind: state-based unit test of CLI receipt checkout selection.
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void CliReceiptCheckoutSelectsOnlyRealCheckouts(bool insideWorkTree, bool expectedCheckout)
    {
        // Arrange
        var work = Path.Combine(_temp, "cli-checkout");
        Directory.CreateDirectory(work);

        // Act
        string? checkout = OcFleet.Cli.Composition.ReceiptCheckout(
            new FixedGitProbe(insideWorkTree),
            work);

        // Assert
        Assert.Equal(expectedCheckout ? work : null, checkout);
    }

    private JsonElement AttachReceiptParameters(string receiptId) =>
        JsonElement.Parse(JsonSerializer.Serialize(new { id = _task.Id, receipt_id = receiptId }));

    private string WritePinFile(string path, string? pem = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, pem ?? _signer.ReadPublicPem()!);
        return path;
    }

    private (IVmReceiptIngressSource Source, string ReceiptId) ArrangeReceiptDocumentFault(string fault)
    {
        var receiptRoot = Path.Combine(_temp, "receipts");
        var pin = WritePinFile(Path.Combine(_temp, "documents-pin.pem"));
        const string receiptId = "document-run";
        var directory = Path.Combine(receiptRoot, receiptId, "receipt");
        switch (fault)
        {
            case "bytes":
                _ = WriteReceiptAt(directory, _task.Id, Head, [(Artifact, Png)]);
                File.WriteAllBytes(
                    Path.Combine(directory, VmReceiptContract.FilesDirectoryName, Artifact),
                    [.. Png[..^1], 7]);
                break;
            case "signature":
                _ = WriteReceiptAt(directory, _task.Id, Head, [(Artifact, Png)], content =>
                {
                    byte[] signature = _signer.Sign(content);
                    signature[^1] ^= 0xff;
                    return signature;
                });
                break;
            case "forged":
                _ = WriteReceiptAt(directory, _task.Id, Head, [(Artifact, Png)], content =>
                {
                    using var other = new Signer();
                    return other.Sign(content);
                });
                break;
            case "artifact-name":
                _ = WriteReceiptAt(directory, _task.Id, Head, [("panel.png", Png)]);
                break;
            case "invalid-pin":
                _ = WriteReceiptAt(directory, _task.Id, Head, [(Artifact, Png)]);
                pin = WritePinFile(pin, "not a public key");
                break;
            default:
                throw new InvalidOperationException($"unknown fault {fault}");
        }

        return (new VmReceiptIngressSource(receiptRoot, pin), receiptId);
    }

    private (IVmReceiptIngressSource Source, string ReceiptId) ArrangeReceiptBindingFault(string fault)
    {
        var receiptRoot = Path.Combine(_temp, "receipts");
        var pin = WritePinFile(Path.Combine(_temp, "binding-pin.pem"));
        const string receiptId = "binding-run";
        var directory = Path.Combine(receiptRoot, receiptId, "receipt");
        switch (fault)
        {
            case "missing":
                break;
            case "wrong-task":
                _ = WriteReceiptAt(directory, "T-9999", Head, [(Artifact, Png)]);
                break;
            case "wrong-head":
                _ = WriteReceiptAt(directory, _task.Id, OtherHead, [(Artifact, Png)]);
                break;
            case "missing-head":
                _ = WriteReceiptAt(directory, _task.Id, Head, [(Artifact, Png)]);
                Execute("UPDATE tasks SET head_sha = NULL");
                break;
            default:
                throw new InvalidOperationException($"unknown fault {fault}");
        }

        return (new VmReceiptIngressSource(receiptRoot, pin), receiptId);
    }

    private (IVmReceiptIngressSource Source, string ReceiptId) ArrangeReceiptWorkspaceFault(string placement)
    {
        var receiptRoot = Path.Combine(_temp, "receipts");
        var pin = WritePinFile(Path.Combine(_temp, "placement-pin.pem"));
        const string receiptId = "placement-run";
        var worktree = Path.Combine(_root, ".fleet", "worktrees", _task.Id);
        switch (placement)
        {
            case "pin-root":
                pin = WritePinFile(Path.Combine(_root, "pin.pem"));
                break;
            case "pin-worktree":
                pin = WritePinFile(Path.Combine(worktree, "pin.pem"));
                break;
            case "root-root":
                receiptRoot = Path.Combine(_root, "receipts");
                break;
            case "root-worktree":
                receiptRoot = Path.Combine(worktree, "receipts");
                break;
            case "pin-linked-worktree":
            case "root-linked-worktree":
                var realWorktrees = Path.Combine(_temp, "real-worktrees");
                Directory.CreateDirectory(realWorktrees);
                var link = Path.Combine(_root, ".fleet", "worktrees");
                Directory.CreateDirectory(Path.GetDirectoryName(link)!);
                Directory.CreateSymbolicLink(link, realWorktrees);
                if (placement == "pin-linked-worktree")
                {
                    pin = WritePinFile(Path.Combine(realWorktrees, _task.Id, "pin.pem"));
                }
                else
                {
                    receiptRoot = Path.Combine(realWorktrees, _task.Id, "receipts");
                }

                break;
            default:
                throw new InvalidOperationException($"unknown placement {placement}");
        }

        _ = WriteReceiptAt(
            Path.Combine(receiptRoot, receiptId, "receipt"),
            _task.Id,
            Head,
            [(Artifact, Png)]);
        return (new VmReceiptIngressSource(receiptRoot, pin), receiptId);
    }

    private string WriteReceipt(
        string name,
        string? taskId = null,
        string? head = null,
        IReadOnlyList<(string Name, byte[] Content)>? artifacts = null,
        Func<byte[], byte[]>? sign = null) =>
        WriteReceiptAt(
            Path.Combine(_temp, "receipts", name, "receipt"),
            taskId ?? _task.Id,
            head ?? Head,
            artifacts ?? [(Artifact, Png)],
            sign);

    private string WriteReceiptAt(
        string directory,
        string taskId,
        string head,
        IReadOnlyList<(string Name, byte[] Content)> artifacts,
        Func<byte[], byte[]>? sign = null)
    {
        var filesDirectory = Path.Combine(directory, VmReceiptContract.FilesDirectoryName);
        Directory.CreateDirectory(filesDirectory);
        foreach ((string name, byte[] content) in artifacts)
        {
            File.WriteAllBytes(Path.Combine(filesDirectory, name), content);
        }

        var selection = VmReceiptContract.Encode(new VmRunSelection(
            VmReceiptContract.SelectionSchema, 1, "run-1", "tart", "ui-base", "selected-vm", ["selected-vm"]));
        var receipt = new VmReceipt(
            VmReceiptContract.ReceiptSchema,
            VmReceiptContract.ReceiptVersion,
            "run-1",
            "e2e",
            "selected-vm",
            new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero),
            true,
            VmReceiptContract.Digest(selection),
            [.. artifacts.Select(file => new VmReceiptFile(
                file.Name,
                file.Content.LongLength,
                VmReceiptContract.Digest(file.Content)))],
            taskId,
            head);
        var encoded = VmReceiptContract.Encode(receipt);
        File.WriteAllBytes(Path.Combine(directory, VmReceiptContract.SelectionFileName), selection);
        File.WriteAllBytes(Path.Combine(directory, VmReceiptContract.ReceiptFileName), encoded);
        File.WriteAllBytes(
            Path.Combine(directory, VmReceiptContract.SignatureFileName),
            sign is null ? _signer.Sign(encoded) : sign(encoded));
        return directory;
    }

    private static string SchemaDump(string root)
    {
        using SqliteConnection connection = Connect(root);
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText =
            "SELECT type || ':' || name || ':' || coalesce(sql, '') FROM sqlite_master ORDER BY type, name";
        using SqliteDataReader reader = command.ExecuteReader();
        var rows = new List<string>();
        while (reader.Read())
        {
            rows.Add(reader.GetString(0));
        }

        return string.Join('\n', rows);
    }

    private static string[][] ReceiptRowValues(string root)
    {
        using SqliteConnection connection = Connect(root);
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText =
            "SELECT attachment_id, task_id, artifact_name, head_sha, hex(receipt), hex(signature), hex(selection) "
            + "FROM attachment_vm_receipts ORDER BY attachment_id";
        using SqliteDataReader reader = command.ExecuteReader();
        var rows = new List<string[]>();
        while (reader.Read())
        {
            rows.Add([.. Enumerable.Range(0, 7).Select(index => reader.GetString(index))]);
        }

        return [.. rows];
    }

    private string[] StoredFileIds(string taskId)
    {
        var directory = Path.Combine(_root, ".fleet", AttachmentRules.DirectoryName, taskId);
        return !Directory.Exists(directory)
            ? []
            : [.. Directory.GetFiles(directory)
                .Select(path => Path.GetFileName(path)!)
                .Order(StringComparer.Ordinal)];
    }

    private SaveVmReceiptRequest Request(Func<VmReceipt, VmReceipt>? change = null)
    {
        var selection = VmReceiptContract.Encode(new VmRunSelection(
            VmReceiptContract.SelectionSchema, 1, "run-1", "tart", "ui-base", "selected-vm", ["selected-vm"]));
        var receipt = new VmReceipt(
            VmReceiptContract.ReceiptSchema,
            VmReceiptContract.ReceiptVersion,
            "run-1",
            "e2e",
            "selected-vm",
            new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero),
            true,
            VmReceiptContract.Digest(selection),
            [new VmReceiptFile(Artifact, Png.Length, VmReceiptContract.Digest(Png))],
            _task.Id,
            Head);
        var encoded = VmReceiptContract.Encode(change is null ? receipt : change(receipt));
        return new SaveVmReceiptRequest
        {
            TaskId = _task.Id,
            AttachmentId = _attachment.Id,
            ArtifactName = Artifact,
            Receipt = encoded,
            Signature = _signer.Sign(encoded),
            Selection = selection,
        };
    }

    private void Tamper(string fault)
    {
        if (TamperingStatements.TryGetValue(fault, out var statement))
        {
            Execute(statement);
        }
        else if (fault == "bytes")
        {
            byte[] altered = [.. Png[..^1], 2];
            File.WriteAllBytes(Path.Combine(_root, _attachment.StoragePath), altered);
            Execute($"UPDATE attachments SET sha256 = '{AttachmentRules.ComputeSha256(altered)}'");
        }
        else if (fault == "task")
        {
            SaveVmReceiptRequest other = Request(receipt => receipt with { TaskId = "T-9999" });
            Execute(
                "UPDATE attachment_vm_receipts SET receipt = $receipt, signature = $signature",
                ("$receipt", other.Receipt),
                ("$signature", other.Signature));
        }

        // A missing pin needs no change to the backup.
    }

    private string NewRoot(string name)
    {
        var root = Path.Combine(_temp, name);
        Directory.CreateDirectory(root);
        return root;
    }

    /// <summary>An empty root for an import, or a populated one for a replacement.</summary>
    private string NewTarget(bool replace)
    {
        var root = NewRoot("target");
        if (replace)
        {
            new FleetDbContextFactory(root, create: true).EnsureCreated();
            FleetBoard board = TestBoards.Open(root);
            _ = board.AddAttachment(Image(board.AddTask(new AddTaskRequest { Title = "kept" }).Id));
            SqliteConnection.ClearAllPools();
        }

        return root;
    }

    private string Export()
    {
        var archive = Path.Combine(_temp, "backup.zip");
        _ = FleetBackupExport.Execute(
            archive,
            new ExportFleetQuery { Root = _root },
            new ExportFleetHandler(new FleetBackupSource(), new SqliteBoardSnapshotPort(), new SqliteBackupAttachmentReader()),
            new ZipBackupArchive());
        return archive;
    }

    /// <summary>Rewrites a real export after mutating its private board snapshot.</summary>
    private string ExportWithSnapshot(Action<string> mutateBoard)
    {
        var archive = Export();
        BackupArchiveContents contents = new ZipBackupArchiveReader().Read(archive);
        BackupArchiveEntry board = contents.Entries.First(
            entry => entry.Path == FleetBackupFormat.BoardSnapshotPath);
        var snapshotPath = Path.Combine(_temp, "archive-board.sqlite3");
        File.WriteAllBytes(snapshotPath, board.Content);
        mutateBoard(snapshotPath);
        BackupArchiveEntry[] entries = contents.Entries
            .Select(entry => entry.Path == FleetBackupFormat.BoardSnapshotPath
                ? entry with { Content = File.ReadAllBytes(snapshotPath) }
                : entry)
            .ToArray();
        ExportFleetPlan plan = BackupArchivePlan.Create(entries, includesConfig: false, warnings: []);
        var rewritten = Path.Combine(_temp, "rewritten.zip");
        new ZipBackupArchive().Write(rewritten, plan);
        return rewritten;
    }

    private ImportFleetResult Import(string archive, string target, bool replace, IVmReceiptPin? pin)
    {
        IFleetFileSystem files = TestFiles.FileSystem;
        var staged = pin is null
            ? new SqliteBackupStagedBoardValidator(files)
            : new SqliteBackupStagedBoardValidator(files, pin);
        var restoreDirectory = Path.Combine(_temp, "restore");
        var replaceTarget = new SqliteBoardReplaceTarget(
            files,
            new FileBackupRestoreJournalStore(files, restoreDirectory, false),
            staged,
            restoreDirectory,
            false,
            new SqliteBoardConnectionPool(),
            new SqliteBackupStagedBoardMigrator());
        var reader = new ZipBackupArchiveReader(files);
        var locks = new FileBackupLock(files);
        return replace
            ? FleetBackupRestore.Execute(
                archive,
                new RestoreFleetQuery { Root = target, Replace = true },
                new RestoreFleetHandler(reader, new BackupArchiveValidator(), staged, replaceTarget, locks))
            : FleetBackupImport.Execute(
                archive,
                new ImportFleetQuery { Root = target },
                new ImportFleetHandler(
                    reader,
                    new BackupArchiveValidator(),
                    staged,
                    new SqliteBoardImportTarget(files, replaceTarget),
                    locks));
    }

    /// <summary>Every column of each receipt row and its attachment row, plus the attached bytes.</summary>
    private static string[][] RestorableState(string root)
    {
        using SqliteConnection connection = Connect(root);
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT r.attachment_id, r.task_id, r.artifact_name, r.head_sha, hex(r.receipt), hex(r.signature),
                hex(r.selection), a.original_file_name, a.display_name, a.media_type, a.byte_size, a.sha256,
                a.created_at, a.storage_path
            FROM attachment_vm_receipts r JOIN attachments a ON a.id = r.attachment_id
            ORDER BY r.attachment_id
            """;
        using SqliteDataReader reader = command.ExecuteReader();
        var rows = new List<string[]>();
        while (reader.Read())
        {
            var values = Enumerable.Range(0, reader.FieldCount)
                .Select(index => Convert.ToString(reader.GetValue(index), CultureInfo.InvariantCulture)!)
                .ToList();
            values.Add(Convert.ToHexString(File.ReadAllBytes(Path.Combine(root, reader.GetString(13)))));
            rows.Add([.. values]);
        }

        return [.. rows];
    }

    /// <summary>
    /// The hash of the board database and of every attachment file, which a rejected import must
    /// leave alone. It is empty for a root that has neither.
    /// </summary>
    private static string[] Snapshot(string root)
    {
        SqliteConnection.ClearAllPools();
        var fleet = FleetRoot.FleetDirPath(root);
        var attachments = Path.Combine(fleet, AttachmentRules.DirectoryName);
        IEnumerable<string> files = Directory.Exists(attachments)
            ? Directory.EnumerateFiles(attachments, "*", SearchOption.AllDirectories)
            : [];
        return
        [
            .. files.Append(FleetRoot.BoardPath(root))
                .Where(File.Exists)
                .Order(StringComparer.Ordinal)
                .Select(path => $"{Path.GetRelativePath(root, path)} {Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)))}"),
        ];
    }

    private static AddAttachmentRequest Image(string taskId) => new()
    {
        TaskId = taskId,
        FileName = Artifact,
        MediaType = "image/png",
        Content = Png,
    };

    private static FleetBoard Open(
        string root,
        IVmReceiptPin pin,
        IAttachmentFileStore? attachments = null,
        IReceiptPreflightQuery? preflight = null,
        IBoardStore? store = null)
    {
        IClock clock = TestClocks.Real();
        var processes = new SystemProcessRunner();
        var deliveries = new FleetDeliveries(root, clock, TestFiles.FileSystem);
        return new(
            root,
            store ?? new SqliteBoardStore(root),
            clock,
            FleetConfig.Load(root, TestFiles.FileSystem),
            attachments ?? new FileSystemAttachmentStore(root),
            new SystemDeliveryProcess(processes, new SystemGitProbe()),
            processes,
            new DeliveryQueryHandler(deliveries),
            new DeliveryStateCommandHandler(deliveries),
            new SystemGitProbe(),
            TestFiles.FileSystem,
            pin,
            preflight);
    }

    private string StoredReceiptSchema(string root) =>
        string.Join(
            ' ',
            ((string)Scalar(
                "SELECT sql FROM sqlite_master WHERE type = 'table' AND name = 'attachment_vm_receipts'",
                root)!).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static string[] Documents(SaveVmReceiptRequest request) =>
    [
        Convert.ToHexString(request.Receipt),
        Convert.ToHexString(request.Signature),
        Convert.ToHexString(request.Selection),
    ];

    private static string[] StoredDocuments(string root)
    {
        using SqliteConnection connection = Connect(root);
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT hex(receipt), hex(signature), hex(selection) FROM attachment_vm_receipts";
        using SqliteDataReader reader = command.ExecuteReader();
        Assert.True(reader.Read());
        return [reader.GetString(0), reader.GetString(1), reader.GetString(2)];
    }

    private static SqliteConnection Connect(string root)
    {
        var connection = new SqliteConnection($"Data Source={FleetRoot.BoardPath(root)};Pooling=False");
        connection.Open();
        return connection;
    }

    private static void ExecuteDatabase(string path, string sql)
    {
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        _ = command.ExecuteNonQuery();
    }

    private static object? Version(SqliteConnection connection)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "PRAGMA data_version";
        return command.ExecuteScalar();
    }

    private void Execute(string sql, params (string Name, object Value)[] parameters)
    {
        using SqliteConnection connection = Connect(_root);
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        foreach ((string Name, object Value) in parameters)
        {
            _ = command.Parameters.AddWithValue(Name, Value);
        }

        _ = command.ExecuteNonQuery();
    }

    private object? Scalar(string sql, string? root = null)
    {
        using SqliteConnection connection = Connect(root ?? _root);
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    private sealed class RecordingEngineReceiptWritePort(FleetBoard board) :
        OcFleet.Engine.IBoardTaskCommandPort,
        IReceiptAttachmentWritePort
    {
        private readonly OcFleet.Engine.FleetBoardTaskCommandAdapter _inner = new(board);

        public List<(string TaskId, IVmReceiptFiles Files, string Actor)> Calls { get; } = [];

        public IReadOnlyList<FleetAttachment> Result { get; } = [];

        public IReadOnlyList<FleetAttachment> AddReceiptAttachments(
            string taskId,
            IVmReceiptFiles files,
            string actor = "fleet")
        {
            Calls.Add((taskId, files, actor));
            return Result;
        }

        public FleetTask AddDependency(string id, string dependsOn) => _inner.AddDependency(id, dependsOn);

        public FleetTask AttachSession(string id, string session) => _inner.AttachSession(id, session);

        public FleetAttachment AddAttachment(AddAttachmentRequest request) => _inner.AddAttachment(request);

        public void RemoveAttachment(string id, string attachmentId, string actor) =>
            _inner.RemoveAttachment(id, attachmentId, actor);

        public FleetTask Heartbeat(string id, int? minutes) => _inner.Heartbeat(id, minutes);

        public FleetTask RecordTdd(string id, TddRecordRequest request) => _inner.RecordTdd(id, request);

        public FleetTask WaitForQuota(string id, string role, string stage, string reason, string actor) =>
            _inner.WaitForQuota(id, role, stage, reason, actor);

        public FleetTask ResumeFromQuota(string id, string actor) => _inner.ResumeFromQuota(id, actor);

        public FleetTask Checkpoint(string id, string note, string next, string actor, bool extendLease) =>
            _inner.Checkpoint(id, note, next, actor, extendLease);

        public FleetTask Handoff(string id, string note, string next) => _inner.Handoff(id, note, next);

        public FleetTask RecordReview(
            string id,
            string family,
            ReviewVerdict verdict,
            string? model,
            string summary,
            string findings,
            string? session) =>
            _inner.RecordReview(id, family, verdict, model, summary, findings, session);

        public FleetTask RecordVerification(
            string id,
            VerificationStatus status,
            string evidence,
            string? session) =>
            _inner.RecordVerification(id, status, evidence, session);

        public IntegrationResult Integrate(
            IReadOnlyList<string>? tasks,
            bool auto,
            string? test,
            bool? promote,
            bool createConflictTasks,
            string actor) =>
            _inner.Integrate(tasks, auto, test, promote, createConflictTasks, actor);

        public GcResult GarbageCollect(bool force, bool dryRun, string actor) =>
            _inner.GarbageCollect(force, dryRun, actor);

        public FleetTask CancelTask(string id, string reason, string actor) =>
            _inner.CancelTask(id, reason, actor);

        public FleetTask Unblock(string id, string actor) => _inner.Unblock(id, actor);

        public FleetTask Retry(string id, string actor) => _inner.Retry(id, actor);

        public IReadOnlyList<RecoveredTask> Recover(string actor) => _inner.Recover(actor);

        public IReadOnlyList<RecoveredTask> RecoverDeadOwners(ISessionLiveness liveness, string actor) =>
            _inner.RecoverDeadOwners(liveness, actor);

        public AssumptionRecord AddAssumption(
            string text,
            string why,
            string? taskId,
            bool reversible,
            string actor) =>
            _inner.AddAssumption(text, why, taskId, reversible, actor);

        public FleetTask RestoreTask(string id, string actor) => _inner.RestoreTask(id, actor);
    }

    private sealed class RecordingCliReceiptWritePort(FleetBoard board) :
        OcFleet.Cli.IBoardTaskCommandPort,
        IReceiptAttachmentWritePort
    {
        private readonly OcFleet.Cli.FleetBoardTaskCommandAdapter _inner = new(board);

        public List<(string TaskId, IVmReceiptFiles Files, string Actor)> Calls { get; } = [];

        public IReadOnlyList<FleetAttachment> Result { get; } = [];

        public IReadOnlyList<FleetAttachment> AddReceiptAttachments(
            string taskId,
            IVmReceiptFiles files,
            string actor = "fleet")
        {
            Calls.Add((taskId, files, actor));
            return Result;
        }

        public FleetTask AddDependency(string id, string dependsOn) => _inner.AddDependency(id, dependsOn);

        public FleetTask AttachSession(string id, string session) => _inner.AttachSession(id, session);

        public FleetTask Heartbeat(string id, int? minutes) => _inner.Heartbeat(id, minutes);

        public FleetTask Checkpoint(string id, string note, string next, bool extendLease) =>
            _inner.Checkpoint(id, note, next, extendLease);

        public FleetTask Handoff(string id, string note, string next) => _inner.Handoff(id, note, next);

        public FleetTask RecordReview(
            string id,
            string family,
            ReviewVerdict verdict,
            string? model,
            string summary,
            string findings,
            string? session) =>
            _inner.RecordReview(id, family, verdict, model, summary, findings, session);

        public FleetTask RecordVerification(
            string id,
            VerificationStatus status,
            string evidence,
            string? session) =>
            _inner.RecordVerification(id, status, evidence, session);

        public IntegrationResult Integrate(
            IReadOnlyList<string>? tasks,
            bool auto,
            string? test,
            bool? promote,
            bool createConflictTasks) =>
            _inner.Integrate(tasks, auto, test, promote, createConflictTasks);

        public GcResult GarbageCollect(bool force, bool dryRun) => _inner.GarbageCollect(force, dryRun);

        public FleetTask Unblock(string id) => _inner.Unblock(id);

        public FleetTask Retry(string id) => _inner.Retry(id);

        public IReadOnlyList<RecoveredTask> Recover() => _inner.Recover();

        public AssumptionRecord AddAssumption(string text, string why, string? taskId, bool reversible) =>
            _inner.AddAssumption(text, why, taskId, reversible);
    }

    private sealed class RecordingReceiptIngressSource(IVmReceiptFiles files) : IVmReceiptIngressSource
    {
        public List<(string TaskId, string BoardRoot, string WorktreeDirectory, string ReceiptId)> Opens { get; } = [];

        public IVmReceiptFiles OpenForTask(
            string taskId,
            string boardRoot,
            Func<string, string> worktreePath,
            string receiptId)
        {
            Opens.Add((taskId, boardRoot, worktreePath(taskId), receiptId));
            return files;
        }

        IVmReceiptFiles IVmReceiptIngressSource.Open(
            string receiptId,
            string boardRoot,
            string worktreeDirectory) => files;

        public IVmReceiptPin PinFor(params string[] forbiddenDirectories) => this;

        public string? ReadPublicPem() => null;
    }

    private sealed class SentinelReceiptFiles : IVmReceiptFiles
    {
        public IReadOnlyList<VmReceiptEntry> List() => [];

        public byte[] Read(string path, int maxBytes) => [];
    }

    private sealed class RecordingBoardStore(IBoardStore inner) : IBoardStore
    {
        public int CreateCalls { get; private set; }

        public string DatabasePath => inner.DatabasePath;

        public FleetDbContext Create()
        {
            CreateCalls++;
            return inner.Create();
        }

        public void EnsureCreated() => inner.EnsureCreated();
    }

    private sealed class AfterPreflightQuery(IReceiptPreflightQuery inner, Action after) : IReceiptPreflightQuery
    {
        public ReceiptPreflightResult Query(string taskId)
        {
            ReceiptPreflightResult result = inner.Query(taskId);
            after();
            return result;
        }
    }

    private sealed class SequencePin(params string?[] values) : IVmReceiptPin
    {
        private int _calls;

        public int Calls => _calls;

        public string? ReadPublicPem()
        {
            var index = Math.Min(_calls, values.Length - 1);
            _calls++;
            return values[index];
        }
    }

    private sealed class MutatingReceiptFiles(IVmReceiptFiles inner, Action afterArtifactRead) : IVmReceiptFiles
    {
        private readonly Dictionary<string, int> _readCalls = new(StringComparer.Ordinal);

        public int ListCalls { get; private set; }

        public IReadOnlyDictionary<string, int> ReadCalls => _readCalls;

        public IReadOnlyList<VmReceiptEntry> List()
        {
            ListCalls++;
            return inner.List();
        }

        public byte[] Read(string path, int maxBytes)
        {
            _readCalls[path] = _readCalls.GetValueOrDefault(path) + 1;
            byte[] content = inner.Read(path, maxBytes);
            if (path == "files/" + Artifact)
            {
                afterArtifactRead();
            }

            return content;
        }
    }

    private sealed class FailingLaterWrite(IAttachmentFileStore inner, int failOn) : IAttachmentFileStore
    {
        private int _writes;

        public void Write(string taskId, string attachmentId, byte[] content)
        {
            _writes++;
            if (_writes == failOn)
            {
                throw new IOException("write failed");
            }

            inner.Write(taskId, attachmentId, content);
        }

        public byte[] Read(string taskId, string attachmentId) => inner.Read(taskId, attachmentId);

        public bool Exists(string taskId, string attachmentId) => inner.Exists(taskId, attachmentId);

        public void Remove(string taskId, string attachmentId) => inner.Remove(taskId, attachmentId);

        public IReadOnlyList<AttachmentFileEntry> ListFiles() => inner.ListFiles();

        public IReadOnlyList<string> ListTaskDirectories() => inner.ListTaskDirectories();

        public bool PruneEmptyTaskDirectory(string taskId) => inner.PruneEmptyTaskDirectory(taskId);

        public int RemoveStaleTemporaryFiles(DateTimeOffset olderThan) => inner.RemoveStaleTemporaryFiles(olderThan);
    }

    private sealed class Signer : IVmReceiptPin, IDisposable
    {
        private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        public string? ReadPublicPem() => _key.ExportSubjectPublicKeyInfoPem();

        public byte[] Sign(byte[] content) =>
            _key.SignData(content, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);

        public void Dispose() => _key.Dispose();
    }

    /// <summary>An attachment store whose byte write fails after a caller-supplied step.</summary>
    private sealed class FailingWrite(string root, Action<string> before) : IAttachmentFileStore
    {
        private readonly FileSystemAttachmentStore _inner = new(root);

        public void Write(string taskId, string attachmentId, byte[] content)
        {
            before(attachmentId);
            throw new IOException("write failed");
        }

        public byte[] Read(string taskId, string attachmentId) => _inner.Read(taskId, attachmentId);

        public bool Exists(string taskId, string attachmentId) => _inner.Exists(taskId, attachmentId);

        public void Remove(string taskId, string attachmentId) => _inner.Remove(taskId, attachmentId);

        public IReadOnlyList<AttachmentFileEntry> ListFiles() => _inner.ListFiles();

        public IReadOnlyList<string> ListTaskDirectories() => _inner.ListTaskDirectories();

        public bool PruneEmptyTaskDirectory(string taskId) => _inner.PruneEmptyTaskDirectory(taskId);

        public int RemoveStaleTemporaryFiles(DateTimeOffset olderThan) => _inner.RemoveStaleTemporaryFiles(olderThan);
    }

    /// <summary>An attachment store that delegates to a real store and records every write-port call.</summary>
    private sealed class RecordingAttachmentStore(IAttachmentFileStore inner) : IAttachmentFileStore
    {
        private readonly List<string> _writerCalls = [];

        public Action? OnRead { get; set; }

        public IReadOnlyList<string> WriterCalls => _writerCalls;

        public byte[] Read(string taskId, string attachmentId)
        {
            OnRead?.Invoke();
            return inner.Read(taskId, attachmentId);
        }

        public bool Exists(string taskId, string attachmentId) => inner.Exists(taskId, attachmentId);

        public void Write(string taskId, string attachmentId, byte[] content)
        {
            _writerCalls.Add(nameof(Write));
            inner.Write(taskId, attachmentId, content);
        }

        public void Remove(string taskId, string attachmentId)
        {
            _writerCalls.Add(nameof(Remove));
            inner.Remove(taskId, attachmentId);
        }

        public IReadOnlyList<AttachmentFileEntry> ListFiles()
        {
            _writerCalls.Add(nameof(ListFiles));
            return inner.ListFiles();
        }

        public IReadOnlyList<string> ListTaskDirectories()
        {
            _writerCalls.Add(nameof(ListTaskDirectories));
            return inner.ListTaskDirectories();
        }

        public bool PruneEmptyTaskDirectory(string taskId)
        {
            _writerCalls.Add(nameof(PruneEmptyTaskDirectory));
            return inner.PruneEmptyTaskDirectory(taskId);
        }

        public int RemoveStaleTemporaryFiles(DateTimeOffset olderThan)
        {
            _writerCalls.Add(nameof(RemoveStaleTemporaryFiles));
            return inner.RemoveStaleTemporaryFiles(olderThan);
        }
    }

    private sealed class RecordingBackupCommandPort : OcFleet.Cli.IBackupCommandPort
    {
        public List<(string Action, string Root, string Archive)> Calls { get; } = [];

        public ImportFleetResult Import(string root, string archive)
        {
            Calls.Add(("import", root, archive));
            return Result(archive);
        }

        public ImportFleetResult Replace(string root, string archive)
        {
            Calls.Add(("replace", root, archive));
            return Result(archive);
        }

        private static ImportFleetResult Result(string archive) => new()
        {
            Archive = archive,
            Schema = FleetBackupFormat.Schema,
            Format = FleetBackupFormat.Format,
        };
    }

    private sealed class FixedRootLocator(string root) : OcFleet.Cli.IRootLocator
    {
        public string Find(string? explicitRoot) => root;
    }

    private sealed class WrappingBoardSource(OcFleet.Core.IBoardSource inner) : OcFleet.Core.IBoardSource
    {
        FleetBoard OcFleet.Core.IBoardSource.Open(string root) => inner.Open(root);
    }

    private sealed class FixedGitProbe(bool insideWorkTree) : IGitProbe
    {
        public string? Out(string root, IReadOnlyList<string> arguments) => null;

        public bool IsInsideWorkTree(string root) => insideWorkTree;

        public string? CurrentBranch(string root) => null;
    }

    private sealed class TestCliConsole : OcFleet.Cli.ICliConsole
    {
        private readonly StringBuilder _output = new();
        private readonly StringBuilder _error = new();

        public string Output => _output.ToString();

        public void WriteLine(string text) => _output.AppendLine(text);

        public void WriteErrorLine(string text) => _error.AppendLine(text);
    }
}

internal sealed class NullBoardSource : OcFleet.Cli.IBoardSource
{
    public OcFleet.Cli.IBoard Open(string? explicitRoot) => null!;
}

internal sealed class FailingReceiptBoardSource : OcFleet.Cli.IBoardSource, OcFleet.Cli.IReceiptBoardSource
{
    public List<string?> OpenCalls { get; } = [];

    public List<string?> OpenReceiptCalls { get; } = [];

    public OcFleet.Cli.IBoard Open(string? explicitRoot)
    {
        OpenCalls.Add(explicitRoot);
        throw new InvalidOperationException("board must not open for rejected arguments");
    }

    public OcFleet.Cli.IBoardReceiptIngress OpenReceipt(string? explicitRoot)
    {
        OpenReceiptCalls.Add(explicitRoot);
        throw new InvalidOperationException("receipt board must not open for rejected arguments");
    }
}
