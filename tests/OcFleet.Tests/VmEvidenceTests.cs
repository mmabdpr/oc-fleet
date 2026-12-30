using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using OcFleet.Core;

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

    private static FleetBoard Open(string root, IVmReceiptPin pin, IAttachmentFileStore? attachments = null)
    {
        IClock clock = TestClocks.Real();
        var processes = new SystemProcessRunner();
        var deliveries = new FleetDeliveries(root, clock, TestFiles.FileSystem);
        return new(
            root,
            new SqliteBoardStore(root),
            clock,
            FleetConfig.Load(root, TestFiles.FileSystem),
            attachments ?? new FileSystemAttachmentStore(root),
            new SystemDeliveryProcess(processes, new SystemGitProbe()),
            processes,
            new DeliveryQueryHandler(deliveries),
            new DeliveryStateCommandHandler(deliveries),
            new SystemGitProbe(),
            TestFiles.FileSystem,
            pin);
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
}
