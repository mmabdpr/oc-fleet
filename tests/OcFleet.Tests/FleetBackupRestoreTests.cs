using System.Text;
using System.Text.Json;
using OcFleet.Core;

namespace OcFleet.Tests;

/// <summary>
/// State-based unit tests for restore decisions and failure-injection tests
/// for the filesystem-backed replace target adapter.
/// </summary>
public sealed class FleetBackupRestoreTests
{
    private static readonly SqliteBoardConnectionPool BoardPool = new();

    // Test kind: state-based unit test.
    [Theory]
    [InlineData(RestorePhase.Prepared, RestorePhase.Stashed)]
    [InlineData(RestorePhase.Prepared, RestorePhase.RolledBack)]
    [InlineData(RestorePhase.Stashed, RestorePhase.Installed)]
    [InlineData(RestorePhase.Stashed, RestorePhase.RolledBack)]
    [InlineData(RestorePhase.Installed, RestorePhase.Verified)]
    [InlineData(RestorePhase.Installed, RestorePhase.RolledBack)]
    [InlineData(RestorePhase.Verified, RestorePhase.Committed)]
    [InlineData(RestorePhase.Verified, RestorePhase.RolledBack)]
    public void RestoreJournalAllowsForwardAndRollbackTransitions(RestorePhase from, RestorePhase to)
    {
        // Arrange
        var journal = new BackupRestoreJournal { Phase = from, Paths = ["board.sqlite3"] };

        // Act
        BackupRestoreJournal advanced = journal.Advance(to);

        // Assert
        Assert.Equal(to, advanced.Phase);
        Assert.Equal(journal.Paths, advanced.Paths);
        Assert.Equal(journal.Schema, advanced.Schema);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData(RestorePhase.Prepared, RestorePhase.Installed)]
    [InlineData(RestorePhase.Prepared, RestorePhase.Committed)]
    [InlineData(RestorePhase.Stashed, RestorePhase.Verified)]
    [InlineData(RestorePhase.Installed, RestorePhase.Committed)]
    [InlineData(RestorePhase.Verified, RestorePhase.Stashed)]
    [InlineData(RestorePhase.Committed, RestorePhase.RolledBack)]
    [InlineData(RestorePhase.RolledBack, RestorePhase.Prepared)]
    public void RestoreJournalRejectsSkippedOrTerminalTransitions(RestorePhase from, RestorePhase to)
    {
        // Arrange
        var journal = new BackupRestoreJournal { Phase = from, Paths = ["board.sqlite3"] };

        // Act
        FleetException error = Assert.Throws<FleetException>(() => journal.Advance(to));

        // Assert
        Assert.Equal("restore_failed", error.Code);
        Assert.Contains("invalid restore transition", error.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData(RestorePhase.Prepared, "prepared")]
    [InlineData(RestorePhase.Stashed, "stashed")]
    [InlineData(RestorePhase.Installed, "installed")]
    [InlineData(RestorePhase.Verified, "verified")]
    [InlineData(RestorePhase.Committed, "committed")]
    [InlineData(RestorePhase.RolledBack, "rolled_back")]
    public void JournalCodecRoundTripsEveryPhaseAndWritesSnakeCase(RestorePhase phase, string code)
    {
        // Arrange
        var journal = new BackupRestoreJournal
        {
            Phase = phase,
            Paths =
            [
                "attachments",
                "board.sqlite3",
                "board.sqlite3-journal",
                "board.sqlite3-shm",
                "board.sqlite3-wal",
                "config.json",
                "rules.json",
            ],
            BackedUpPaths = ["attachments", "board.sqlite3", "rules.json"],
        };
        var json = BackupRestoreJournalCodec.Serialize(journal);

        // Act
        BackupRestoreJournal parsed = BackupRestoreJournalCodec.Parse(json);

        // Assert
        Assert.Contains($"\"phase\": \"{code}\"", json, StringComparison.Ordinal);
        Assert.Contains("\"backed_up\"", json, StringComparison.Ordinal);
        Assert.Equal(phase, parsed.Phase);
        Assert.Equal(journal.Paths, parsed.Paths);
        Assert.Equal(journal.BackedUpPaths, parsed.BackedUpPaths);
        Assert.Equal(BackupRestoreJournal.CurrentSchema, parsed.Schema);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void JournalCodecParsesLegacySchemaWithoutBackedUpPaths()
    {
        // Arrange
        const string json = """{"schema":1,"phase":"stashed","paths":["board.sqlite3"]}""";

        // Act
        BackupRestoreJournal parsed = BackupRestoreJournalCodec.Parse(json);

        // Assert
        Assert.Equal(RestorePhase.Stashed, parsed.Phase);
        Assert.Equal(["board.sqlite3"], parsed.Paths);
        Assert.Empty(parsed.BackedUpPaths);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void JournalCodecRejectsANullJournalOnSerialize()
    {
        // Arrange
        BackupRestoreJournal? journal = null;

        // Act
        FleetException error = Assert.Throws<FleetException>(() => BackupRestoreJournalCodec.Serialize(journal!));

        // Assert
        Assert.Equal("restore_failed", error.Code);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void JournalCodecRejectsAnUnknownPhaseOnSerialize()
    {
        // Arrange
        var journal = new BackupRestoreJournal { Phase = (RestorePhase)99, Paths = ["board.sqlite3"] };

        // Act
        FleetException error = Assert.Throws<FleetException>(() => BackupRestoreJournalCodec.Serialize(journal));

        // Assert
        Assert.Equal("restore_failed", error.Code);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""{"schema":1,"schema":1,"phase":"prepared","paths":["board.sqlite3"]}""")]
    [InlineData("""{"schema":1,"phase":"prepared","paths":["board.sqlite3"],"extra":true}""")]
    [InlineData("""{"schema":1,"phase":"prepared"}""")]
    [InlineData("""{"schema":"1","phase":"prepared","paths":["board.sqlite3"]}""")]
    [InlineData("""{"schema":1.5,"phase":"prepared","paths":["board.sqlite3"]}""")]
    [InlineData("""{"schema":2,"phase":"prepared","paths":["board.sqlite3"]}""")]
    [InlineData("""{"schema":1,"phase":1,"paths":["board.sqlite3"]}""")]
    [InlineData("""{"schema":1,"phase":"bogus","paths":["board.sqlite3"]}""")]
    [InlineData("""{"schema":1,"phase":"prepared","paths":{}}""")]
    [InlineData("""{"schema":1,"phase":"prepared","paths":[1]}""")]
    [InlineData("""{"schema":1,"phase":"prepared","paths":["../escape"]}""")]
    [InlineData("""{"schema":1,"phase":"prepared","paths":["loop/state.json"]}""")]
    [InlineData("""{"schema":1,"phase":"prepared","paths":["board.sqlite3","board.sqlite3"]}""")]
    [InlineData("""{"schema":1,"phase":"prepared","paths":[]}""")]
    [InlineData("""{"schema":1,"phase":"prepared","paths":["board.sqlite3"],"backed_up":{}}""")]
    [InlineData("""{"schema":1,"phase":"prepared","paths":["board.sqlite3"],"backed_up":[1]}""")]
    [InlineData("""{"schema":1,"phase":"prepared","paths":["board.sqlite3"],"backed_up":["../escape"]}""")]
    [InlineData("""{"schema":1,"phase":"prepared","paths":["board.sqlite3"],"backed_up":["board.sqlite3","board.sqlite3"]}""")]
    [InlineData("""{"schema":1,"phase":"prepared","paths":["board.sqlite3"],"backed_up":["rules.json"]}""")]
    public void JournalCodecRejectsMalformedJournalText(string json)
    {
        // Arrange
        var text = json;

        // Act
        FleetException error = Assert.Throws<FleetException>(() => BackupRestoreJournalCodec.Parse(text));

        // Assert
        Assert.Equal("restore_failed", error.Code);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void DefaultRestoreJournalPathLivesOnTheTargetVolumeBesideTheFleetDirectory()
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = Path.Combine(temp.Root, "target");

        // Act
        var journalPath = FleetRoot.BackupRestoreJournalPath(root);

        // Assert
        var restoreDirectory = FleetRoot.BackupRestoreDirectory(root);
        Assert.Equal(Path.Combine(root, FleetRoot.BackupRestoreDirectoryName), restoreDirectory);
        Assert.Equal(restoreDirectory, Path.GetDirectoryName(journalPath));
        Assert.Equal(Path.GetPathRoot(root), Path.GetPathRoot(journalPath));
        Assert.False(restoreDirectory.StartsWith(FleetRoot.FleetDirPath(root), StringComparison.Ordinal));
        Assert.EndsWith(".journal", journalPath, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void DefaultRestoreRollbackPathLivesOnTheTargetVolumeBesideTheFleetDirectory()
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = Path.Combine(temp.Root, "target");

        // Act
        var rollbackPath = FleetRoot.BackupRollbackPath(root);

        // Assert
        var restoreDirectory = FleetRoot.BackupRestoreDirectory(root);
        Assert.Equal(Path.Combine(root, FleetRoot.BackupRestoreDirectoryName), restoreDirectory);
        Assert.Equal(restoreDirectory, Path.GetDirectoryName(rollbackPath));
        Assert.Equal(Path.GetPathRoot(root), Path.GetPathRoot(rollbackPath));
        Assert.False(restoreDirectory.StartsWith(FleetRoot.FleetDirPath(root), StringComparison.Ordinal));
        Assert.EndsWith(".rollback", rollbackPath, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void CustomRestoreJournalPathUsesTheProvidedDirectory()
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = Path.Combine(temp.Root, "target");
        var restoreDirectory = Path.Combine(temp.Root, "restore");

        // Act
        var customJournal = FleetRoot.BackupRestoreJournalPath(root, restoreDirectory);

        // Assert
        Assert.StartsWith(restoreDirectory, customJournal, StringComparison.Ordinal);
        Assert.EndsWith(".journal", customJournal, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void CustomRestoreRollbackPathUsesTheProvidedDirectory()
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = Path.Combine(temp.Root, "target");
        var restoreDirectory = Path.Combine(temp.Root, "restore");

        // Act
        var customRollback = FleetRoot.BackupRollbackPath(root, restoreDirectory);

        // Assert
        Assert.StartsWith(restoreDirectory, customRollback, StringComparison.Ordinal);
        Assert.EndsWith(".rollback", customRollback, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void JournalStoreDefaultConstructorTreatsAMissingJournalAsAbsent()
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = Path.Combine(temp.Root, "target");
        var store = new FileBackupRestoreJournalStore(TestFiles.FileSystem);

        // Act
        BackupRestoreJournal? journal = store.Read(root);

        // Assert
        Assert.Null(journal);
    }

    // Test kind: contract test at the real filesystem boundary.
    [Fact]
    public void JournalStoreReturnsNullWhenTheJournalFileIsMissing()
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = Path.Combine(temp.Root, "target");
        var restoreDirectory = Path.Combine(temp.Root, "restore");
        Directory.CreateDirectory(restoreDirectory);
        var store = new FileBackupRestoreJournalStore(TestFiles.FileSystem, restoreDirectory);

        // Act
        BackupRestoreJournal? journal = store.Read(root);

        // Assert
        Assert.Null(journal);
    }

    // Test kind: contract test at the real filesystem boundary.
    [Fact]
    public void JournalStoreReturnsNullWhenTheRestoreDirectoryIsMissing()
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = Path.Combine(temp.Root, "target");
        var restoreDirectory = Path.Combine(temp.Root, "missing-restore");
        var store = new FileBackupRestoreJournalStore(TestFiles.FileSystem, restoreDirectory);

        // Act
        BackupRestoreJournal? journal = store.Read(root);

        // Assert
        Assert.Null(journal);
    }

    // Test kind: collaboration test with an injected missing-file race.
    [Fact]
    public void JournalStoreTreatsAFileNotFoundRaceAsAnAbsentJournal()
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = Path.Combine(temp.Root, "target");
        var restoreDirectory = Path.Combine(temp.Root, "restore");
        Directory.CreateDirectory(restoreDirectory);
        var journalPath = FleetRoot.BackupRestoreJournalPath(root, restoreDirectory);
        File.WriteAllText(journalPath, BackupRestoreJournalCodec.Serialize(
            new BackupRestoreJournal { Paths = ["board.sqlite3"] }));
        var files = new BackupTestFileSystem
        {
            BeforeReadAllText = _ => new FileNotFoundException("journal raced away"),
        };
        var store = new FileBackupRestoreJournalStore(files, restoreDirectory);

        // Act
        BackupRestoreJournal? journal = store.Read(root);

        // Assert
        Assert.Null(journal);
    }

    // Test kind: collaboration test with an injected missing-directory race.
    [Fact]
    public void JournalStoreTreatsADirectoryNotFoundRaceAsAnAbsentJournal()
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = Path.Combine(temp.Root, "target");
        var restoreDirectory = Path.Combine(temp.Root, "restore");
        Directory.CreateDirectory(restoreDirectory);
        var journalPath = FleetRoot.BackupRestoreJournalPath(root, restoreDirectory);
        File.WriteAllText(journalPath, BackupRestoreJournalCodec.Serialize(
            new BackupRestoreJournal { Paths = ["board.sqlite3"] }));
        var files = new BackupTestFileSystem
        {
            BeforeReadAllText = _ => new DirectoryNotFoundException("restore directory raced away"),
        };
        var store = new FileBackupRestoreJournalStore(files, restoreDirectory);

        // Act
        BackupRestoreJournal? journal = store.Read(root);

        // Assert
        Assert.Null(journal);
    }

    // Test kind: contract test at the real filesystem boundary.
    [Fact]
    public void JournalStoreWritesAndReadsJournalAndDeleteRemovesIt()
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = Path.Combine(temp.Root, "target");
        var restoreDirectory = Path.Combine(temp.Root, "restore");
        var store = new FileBackupRestoreJournalStore(TestFiles.FileSystem, restoreDirectory);
        var expected = new BackupRestoreJournal
        {
            Phase = RestorePhase.Stashed,
            Paths = ["attachments", "board.sqlite3", "rules.json"],
            BackedUpPaths = ["attachments", "board.sqlite3"],
        };
        store.Write(root, expected);

        // Act
        BackupRestoreJournal? journal = store.Read(root);

        // Assert
        Assert.NotNull(journal);
        Assert.Equal(expected.Phase, journal.Phase);
        Assert.Equal(expected.Paths, journal.Paths);
        Assert.Equal(expected.BackedUpPaths, journal.BackedUpPaths);
        var journalPath = FleetRoot.BackupRestoreJournalPath(root, restoreDirectory);
        Assert.True(File.Exists(journalPath));
    }

    // Test kind: contract test at the real filesystem boundary.
    [Fact]
    public void JournalStoreDeleteRemovesTheJournalMarker()
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = Path.Combine(temp.Root, "target");
        var restoreDirectory = Path.Combine(temp.Root, "restore");
        var store = new FileBackupRestoreJournalStore(TestFiles.FileSystem, restoreDirectory);
        store.Write(root, new BackupRestoreJournal { Paths = ["board.sqlite3"] });
        var journalPath = FleetRoot.BackupRestoreJournalPath(root, restoreDirectory);

        // Act
        store.Delete(root);

        // Assert
        Assert.False(File.Exists(journalPath));
    }

    // Test kind: contract test at the real filesystem boundary.
    [Fact]
    public void JournalStoreReadPropagatesInvalidJournalError()
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = Path.Combine(temp.Root, "target");
        var restoreDirectory = Path.Combine(temp.Root, "restore");
        Directory.CreateDirectory(restoreDirectory);
        var journalPath = FleetRoot.BackupRestoreJournalPath(root, restoreDirectory);
        File.WriteAllText(journalPath, "not json");
        var store = new FileBackupRestoreJournalStore(TestFiles.FileSystem, restoreDirectory);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => store.Read(root));

        // Assert
        Assert.Equal("restore_failed", error.Code);
    }

    // Test kind: collaboration test with an injected filesystem failure.
    [Fact]
    public void JournalStoreWrapsWriteFailureAndRemovesTheTemporaryFile()
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = Path.Combine(temp.Root, "target");
        var restoreDirectory = Path.Combine(temp.Root, "restore");
        var files = new BackupTestFileSystem
        {
            BeforeMove = (_, _) => new IOException("injected journal move failure"),
        };
        var store = new FileBackupRestoreJournalStore(files, restoreDirectory);

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => store.Write(root, new BackupRestoreJournal { Paths = ["board.sqlite3"] }));

        // Assert
        Assert.Equal("restore_failed", error.Code);
        Assert.Contains("injected journal move failure", error.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFileSystemEntries(restoreDirectory));
    }

    // Test kind: collaboration test with injected write and cleanup failures.
    [Fact]
    public void JournalStoreWritePreservesMoveFailureWhenTemporaryCleanupAlsoFails()
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = Path.Combine(temp.Root, "target");
        var restoreDirectory = Path.Combine(temp.Root, "restore");
        var files = new BackupTestFileSystem
        {
            BeforeMove = (_, _) => new IOException("injected journal move failure"),
            BeforeDeleteFile = path => path.Contains(".journal.tmp-", StringComparison.Ordinal)
                ? new IOException("injected temporary cleanup failure")
                : null,
        };
        var store = new FileBackupRestoreJournalStore(files, restoreDirectory);

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => store.Write(root, new BackupRestoreJournal { Paths = ["board.sqlite3"] }));

        // Assert
        Assert.Equal("restore_failed", error.Code);
        Assert.Contains("injected journal move failure", error.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test with an injected filesystem failure.
    [Fact]
    public void JournalStoreWrapsDeleteFailure()
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = Path.Combine(temp.Root, "target");
        var restoreDirectory = Path.Combine(temp.Root, "restore");
        var files = new BackupTestFileSystem
        {
            BeforeDeleteFile = _ => new IOException("injected journal delete failure"),
        };
        var store = new FileBackupRestoreJournalStore(files, restoreDirectory);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => store.Delete(root));

        // Assert
        Assert.Equal("restore_failed", error.Code);
        Assert.Contains("injected journal delete failure", error.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test for the locked export wrapper.
    [Fact]
    public void ExportWithLockAcquiresAndReleasesTheSharedLock()
    {
        // Arrange
        var log = new List<string>();
        var handler = new ExportFleetHandler(
            new EmptyBackupSource(),
            new FixedSnapshotPort(),
            new EmptyAttachmentReader());
        var writer = new RecordingPlanWriter();
        var lockPort = new RecordingExportLock(log);

        // Act
        ExportFleetResult result = FleetBackupExport.Execute(
            "/exports/fleet.zip",
            new ExportFleetQuery { Root = "/repo" },
            handler,
            writer,
            lockPort);

        // Assert
        Assert.Equal(["/exports/fleet.zip"], writer.Destinations);
        Assert.Equal(["/repo"], lockPort.Acquired);
        Assert.Equal(1, lockPort.Released);
        Assert.Equal("/exports/fleet.zip", result.Archive);
    }

    // Test kind: collaboration test for the locked export wrapper.
    [Fact]
    public void ExportWithLockRejectsBlankArchiveBeforeAcquiringTheLock()
    {
        // Arrange
        var log = new List<string>();
        var handler = new ExportFleetHandler(
            new EmptyBackupSource(),
            new FixedSnapshotPort(),
            new EmptyAttachmentReader());
        var writer = new RecordingPlanWriter();
        var lockPort = new RecordingExportLock(log);

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => FleetBackupExport.Execute(
                "  ",
                new ExportFleetQuery { Root = "/repo" },
                handler,
                writer,
                lockPort));

        // Assert
        Assert.Equal("invalid_params", error.Code);
        Assert.Empty(lockPort.Acquired);
        Assert.Empty(writer.Destinations);
    }

    // Test kind: collaboration test for the locked export journal guard.
    [Fact]
    public void ExportWithLockRefusesWhileAnInterruptedRestoreJournalIsPending()
    {
        // Arrange
        var log = new List<string>();
        var handler = new ExportFleetHandler(
            new EmptyBackupSource(),
            new FixedSnapshotPort(),
            new EmptyAttachmentReader());
        var writer = new RecordingPlanWriter();
        var lockPort = new RecordingExportLock(log);
        var journal = new RecordingExportJournalStore(
            log,
            new BackupRestoreJournal { Phase = RestorePhase.Installed, Paths = ["board.sqlite3"] });

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => FleetBackupExport.Execute(
                "/exports/fleet.zip",
                new ExportFleetQuery { Root = "/repo" },
                handler,
                writer,
                lockPort,
                journal));

        // Assert
        Assert.Equal("restore_failed", error.Code);
        Assert.Equal(["acquire:/repo", "read_journal", "release"], log);
        Assert.Equal(1, lockPort.Released);
        Assert.Empty(writer.Destinations);
    }

    // Test kind: collaboration test for the locked export journal guard.
    [Fact]
    public void ExportWithLockProceedsWhenNoRestoreJournalIsPending()
    {
        // Arrange
        var log = new List<string>();
        var handler = new ExportFleetHandler(
            new EmptyBackupSource(),
            new FixedSnapshotPort(),
            new EmptyAttachmentReader());
        var writer = new RecordingPlanWriter();
        var lockPort = new RecordingExportLock(log);
        var journal = new RecordingExportJournalStore(log, null);

        // Act
        ExportFleetResult result = FleetBackupExport.Execute(
            "/exports/fleet.zip",
            new ExportFleetQuery { Root = "/repo" },
            handler,
            writer,
            lockPort,
            journal);

        // Assert
        Assert.Equal("/exports/fleet.zip", result.Archive);
        Assert.Equal(["/exports/fleet.zip"], writer.Destinations);
        Assert.Equal(["acquire:/repo", "read_journal", "release"], log);
        Assert.Equal(1, lockPort.Released);
    }

    // Test kind: state-based unit test for the import target recovery port.
    [Fact]
    public void ImportTargetRecoveryWithoutARecoveryPortIsANoOp()
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = Path.Combine(temp.Root, "target");
        var target = new SqliteBoardImportTarget();

        // Act
        Exception exception = Record.Exception(() => target.RecoverInterruptedRestore(root));

        // Assert
        Assert.Null(exception);
    }

    // Test kind: state-based unit test for the target inspection.
    [Fact]
    public void ReplaceTargetInspectReportsAnEmptyRoot()
    {
        // Arrange
        using var temp = new TempDirectory();
        var emptyRoot = Path.Combine(temp.Root, "empty");
        Directory.CreateDirectory(emptyRoot);
        var target = new SqliteBoardReplaceTarget(BoardPool, new SqliteBackupStagedBoardMigrator());

        // Act
        BackupImportTargetState empty = target.Inspect(emptyRoot);

        // Assert
        Assert.True(empty.IsEmpty);
        Assert.False(empty.BoardExists);
        Assert.False(empty.AttachmentsExist);
        Assert.False(empty.DurableStateExists);
    }

    // Test kind: state-based unit test for the target inspection.
    [Fact]
    public void ReplaceTargetInspectReportsEveryPartWithoutModifyingTheRoot()
    {
        // Arrange
        using var temp = new TempDirectory();
        var populatedRoot = Path.Combine(temp.Root, "populated");
        WriteText(populatedRoot, ".fleet/board.sqlite3", "board");
        WriteText(populatedRoot, ".fleet/attachments/T-0001/A-1", "bytes");
        WriteText(populatedRoot, ".fleet/config.json", "{}");
        var target = new SqliteBoardReplaceTarget(BoardPool, new SqliteBackupStagedBoardMigrator());

        // Act
        BackupImportTargetState populated = target.Inspect(populatedRoot);

        // Assert
        Assert.True(populated.BoardExists);
        Assert.True(populated.AttachmentsExist);
        Assert.True(populated.DurableStateExists);
        Assert.False(populated.IsEmpty);
    }

    // Test kind: state-based unit test for target inspection branches.
    [Fact]
    public void ReplaceTargetInspectTreatsAnEmptyAttachmentsDirectoryAndDurableFileAsEmpty()
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = Path.Combine(temp.Root, "target");
        Directory.CreateDirectory(Path.Combine(root, FleetRoot.FleetDir, AttachmentRules.DirectoryName));
        WriteText(root, ".fleet/rules.json", "{}");
        var target = new SqliteBoardReplaceTarget(TestFiles.FileSystem, BoardPool, new SqliteBackupStagedBoardMigrator());

        // Act
        BackupImportTargetState state = target.Inspect(root);

        // Assert
        Assert.False(state.BoardExists);
        Assert.False(state.AttachmentsExist);
        Assert.True(state.DurableStateExists);
    }

    // Test kind: collaboration test with a failing journal store.
    [Fact]
    public void RecoverRethrowsJournalValidationFailure()
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = Path.Combine(temp.Root, "target");
        var journal = new StubJournalStore
        {
            ReadFailure = new FleetException("corrupt journal", "restore_failed"),
        };
        SqliteBoardReplaceTarget target = CreateTarget(TestFiles.FileSystem, journal, temp, root);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => target.RecoverInterruptedRestore(root));

        // Assert
        Assert.Equal("restore_failed", error.Code);
        Assert.Equal("corrupt journal", error.Message);
    }

    // Test kind: collaboration test with a failing journal store.
    [Fact]
    public void RecoverWrapsUnexpectedJournalReadFailure()
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = Path.Combine(temp.Root, "target");
        var journal = new StubJournalStore
        {
            ReadFailure = new IOException("injected journal read failure"),
        };
        SqliteBoardReplaceTarget target = CreateTarget(TestFiles.FileSystem, journal, temp, root);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => target.RecoverInterruptedRestore(root));

        // Assert
        Assert.Equal("restore_failed", error.Code);
        Assert.Contains("cannot read restore journal", error.Message, StringComparison.Ordinal);
    }

    // Test kind: contract test at the real filesystem boundary.
    [Fact]
    public void RecoverCleansAStaleRollbackTreeWhenNoJournalExists()
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = Path.Combine(temp.Root, "target");
        var restoreDirectory = Path.Combine(temp.Root, "restore");
        var rollbackPath = FleetRoot.BackupRollbackPath(root, restoreDirectory, false);
        WriteText(rollbackPath, "board.sqlite3", "stale");
        IFleetFileSystem files = TestFiles.FileSystem;
        SqliteBoardReplaceTarget target = CreateTarget(files, new FileBackupRestoreJournalStore(files, restoreDirectory, false), temp, root, restoreDirectory);

        // Act
        target.RecoverInterruptedRestore(root);

        // Assert
        Assert.False(Directory.Exists(rollbackPath));
        Assert.False(File.Exists(FleetRoot.BackupRestoreJournalPath(root, restoreDirectory, false)));
    }

    // Test kind: collaboration test with an injected delete failure.
    [Fact]
    public void RecoverMapsStaleRollbackCleanupFailureToRestoreFailed()
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = Path.Combine(temp.Root, "target");
        var restoreDirectory = Path.Combine(temp.Root, "restore");
        var rollbackPath = FleetRoot.BackupRollbackPath(root, restoreDirectory, false);
        Directory.CreateDirectory(rollbackPath);
        var files = new BackupTestFileSystem
        {
            BeforeDeleteDirectory = (path, _) => string.Equals(path, rollbackPath, StringComparison.Ordinal)
                ? new IOException("injected stale cleanup failure")
                : null,
        };
        SqliteBoardReplaceTarget target = CreateTarget(files, new FileBackupRestoreJournalStore(files, restoreDirectory, false), temp, root, restoreDirectory);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => target.RecoverInterruptedRestore(root));

        // Assert
        Assert.Equal("restore_failed", error.Code);
        Assert.Contains("cannot clean stale restore rollback", error.Message, StringComparison.Ordinal);
    }

    // Test kind: contract test at the real filesystem boundary.
    [Fact]
    public void RecoverFinishesCommittedJournalAndKeepsInstalledState()
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = Path.Combine(temp.Root, "target");
        var restoreDirectory = Path.Combine(temp.Root, "restore");
        WriteText(root, ".fleet/board.sqlite3", "installed board");
        var rollbackPath = FleetRoot.BackupRollbackPath(root, restoreDirectory, false);
        WriteText(rollbackPath, "board.sqlite3", "old board");
        IFleetFileSystem files = TestFiles.FileSystem;
        var store = new FileBackupRestoreJournalStore(files, restoreDirectory, false);
        store.Write(root, new BackupRestoreJournal
        {
            Phase = RestorePhase.Committed,
            Paths = ["board.sqlite3"],
        });
        SqliteBoardReplaceTarget target = CreateTarget(files, store, temp, root, restoreDirectory);

        // Act
        target.RecoverInterruptedRestore(root);

        // Assert
        Assert.Equal("installed board", File.ReadAllText(FleetRoot.BoardPath(root)));
        Assert.False(Directory.Exists(rollbackPath));
        Assert.False(File.Exists(FleetRoot.BackupRestoreJournalPath(root, restoreDirectory, false)));
    }

    // Test kind: contract test at the real filesystem boundary.
    [Fact]
    public void RecoverFinishesRolledBackJournalWithoutTouchingTargetState()
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = Path.Combine(temp.Root, "target");
        var restoreDirectory = Path.Combine(temp.Root, "restore");
        WriteText(root, ".fleet/board.sqlite3", "old board");
        IFleetFileSystem files = TestFiles.FileSystem;
        var store = new FileBackupRestoreJournalStore(files, restoreDirectory, false);
        store.Write(root, new BackupRestoreJournal
        {
            Phase = RestorePhase.RolledBack,
            Paths = ["board.sqlite3"],
        });
        SqliteBoardReplaceTarget target = CreateTarget(files, store, temp, root, restoreDirectory);

        // Act
        target.RecoverInterruptedRestore(root);

        // Assert
        Assert.Equal("old board", File.ReadAllText(FleetRoot.BoardPath(root)));
        Assert.False(File.Exists(FleetRoot.BackupRestoreJournalPath(root, restoreDirectory, false)));
    }

    // Test kind: contract test at the real filesystem boundary.
    [Fact]
    public void RecoverPreparedJournalRestoresBackupsAndLeavesUnbackedPaths()
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = Path.Combine(temp.Root, "target");
        var restoreDirectory = Path.Combine(temp.Root, "restore");
        WriteText(root, ".fleet/rules.json", "old rules");
        var rollbackPath = FleetRoot.BackupRollbackPath(root, restoreDirectory, false);
        WriteText(rollbackPath, "board.sqlite3", "old board");
        WriteText(rollbackPath, "attachments/T-0001/A-1", "old attachment");
        IFleetFileSystem files = TestFiles.FileSystem;
        var store = new FileBackupRestoreJournalStore(files, restoreDirectory, false);
        store.Write(root, new BackupRestoreJournal
        {
            Phase = RestorePhase.Prepared,
            Paths = ["attachments", "board.sqlite3", "rules.json"],
        });
        SqliteBoardReplaceTarget target = CreateTarget(files, store, temp, root, restoreDirectory);

        // Act
        target.RecoverInterruptedRestore(root);

        // Assert
        Assert.Equal("old board", File.ReadAllText(FleetRoot.BoardPath(root)));
        Assert.Equal(
            "old attachment",
            File.ReadAllText(Path.Combine(J(root, "attachments/T-0001/A-1"))));
        Assert.Equal("old rules", File.ReadAllText(FleetRoot.RulesPath(root)));
        Assert.False(Directory.Exists(rollbackPath));
        Assert.False(File.Exists(FleetRoot.BackupRestoreJournalPath(root, restoreDirectory, false)));
    }

    // Test kind: contract test at the real filesystem boundary.
    [Fact]
    public void RecoverStashedJournalReplacesInstalledStateAndRestoresBackups()
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = Path.Combine(temp.Root, "target");
        var restoreDirectory = Path.Combine(temp.Root, "restore");
        WriteText(root, ".fleet/board.sqlite3", "new board");
        WriteText(root, ".fleet/attachments/T-0002/A-2", "new attachment");
        WriteText(root, ".fleet/rules.json", "new rules");
        var rollbackPath = FleetRoot.BackupRollbackPath(root, restoreDirectory, false);
        WriteText(rollbackPath, "board.sqlite3", "old board");
        WriteText(rollbackPath, "attachments/T-0001/A-1", "old attachment");
        IFleetFileSystem files = TestFiles.FileSystem;
        var store = new FileBackupRestoreJournalStore(files, restoreDirectory, false);
        store.Write(root, new BackupRestoreJournal
        {
            Phase = RestorePhase.Stashed,
            Paths = ["attachments", "board.sqlite3", "RULES.md", "rules.json"],
        });
        SqliteBoardReplaceTarget target = CreateTarget(files, store, temp, root, restoreDirectory);

        // Act
        target.RecoverInterruptedRestore(root);

        // Assert
        Assert.Equal("old board", File.ReadAllText(FleetRoot.BoardPath(root)));
        Assert.Equal("old attachment", File.ReadAllText(J(root, "attachments/T-0001/A-1")));
        Assert.False(File.Exists(J(root, "attachments/T-0002/A-2")));
        Assert.False(File.Exists(FleetRoot.RulesPath(root)));
        Assert.False(File.Exists(FleetRoot.RulesMarkdownPath(root)));
        Assert.False(Directory.Exists(rollbackPath));
    }

    // Test kind: contract test at the real filesystem boundary.
    [Fact]
    public void RecoverStashedJournalCreatesMissingTargetParentsWhenRestoringBackup()
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = Path.Combine(temp.Root, "target");
        var restoreDirectory = Path.Combine(temp.Root, "restore");
        var rollbackPath = FleetRoot.BackupRollbackPath(root, restoreDirectory, false);
        WriteText(rollbackPath, "sync/config.json", "old sync");
        IFleetFileSystem files = TestFiles.FileSystem;
        var store = new FileBackupRestoreJournalStore(files, restoreDirectory, false);
        store.Write(root, new BackupRestoreJournal
        {
            Phase = RestorePhase.Stashed,
            Paths = ["sync/config.json"],
        });
        SqliteBoardReplaceTarget target = CreateTarget(files, store, temp, root, restoreDirectory);

        // Act
        target.RecoverInterruptedRestore(root);

        // Assert
        Assert.Equal("old sync", File.ReadAllText(FleetRoot.SyncConfigPath(root)));
        Assert.False(Directory.Exists(rollbackPath));
        Assert.False(File.Exists(FleetRoot.BackupRestoreJournalPath(root, restoreDirectory, false)));
    }

    // Test kind: collaboration test with a failing journal write.
    [Fact]
    public void RecoverWrapsRollbackJournalWriteFailure()
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = Path.Combine(temp.Root, "target");
        var journal = new StubJournalStore
        {
            Journal = new BackupRestoreJournal
            {
                Phase = RestorePhase.Prepared,
                Paths = ["board.sqlite3"],
            },
            WriteFailure = new IOException("injected rollback journal failure"),
        };
        SqliteBoardReplaceTarget target = CreateTarget(TestFiles.FileSystem, journal, temp, root);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => target.RecoverInterruptedRestore(root));

        // Assert
        Assert.Equal("restore_failed", error.Code);
        Assert.Contains("cannot recover interrupted restore", error.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test for the replace guard.
    [Fact]
    public void ApplyReplaceRejectsUnsafePlanEntryBeforeTouchingTarget()
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = Path.Combine(temp.Root, "target");
        var staging = Path.Combine(temp.Root, "staging");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(staging);
        BackupImportPlan plan = Plan(new BackupArchiveEntry("../escape", "x"u8.ToArray()));
        SqliteBoardReplaceTarget target = CreateTarget(TestFiles.FileSystem, temp, root);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => target.ApplyReplace(root, staging, plan));

        // Assert
        Assert.Equal("invalid_backup_entry", error.Code);
        Assert.False(Directory.Exists(FleetRoot.FleetDirPath(root)));
    }

    // Test kind: state-based unit test for plan validation.
    [Fact]
    public void ApplyReplaceRejectsDuplicatePlanEntryBeforeTouchingTarget()
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = Path.Combine(temp.Root, "target");
        var staging = Path.Combine(temp.Root, "staging");
        Directory.CreateDirectory(root);
        var board = new BackupArchiveEntry("board.sqlite3", "board"u8.ToArray());
        WriteBytes(staging, "board.sqlite3", "board"u8.ToArray());
        BackupImportPlan plan = Plan(board, board);
        SqliteBoardReplaceTarget target = CreateTarget(TestFiles.FileSystem, temp, root);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => target.ApplyReplace(root, staging, plan));

        // Assert
        Assert.Equal("invalid_backup_entry", error.Code);
        Assert.False(Directory.Exists(FleetRoot.FleetDirPath(root)));
    }

    // Test kind: state-based unit test for plan validation.
    [Fact]
    public void ApplyReplaceRejectsMissingStagedEntryBeforeTouchingTarget()
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = Path.Combine(temp.Root, "target");
        var staging = Path.Combine(temp.Root, "staging");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(staging);
        BackupImportPlan plan = Plan(new BackupArchiveEntry("board.sqlite3", "board"u8.ToArray()));
        SqliteBoardReplaceTarget target = CreateTarget(TestFiles.FileSystem, temp, root);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => target.ApplyReplace(root, staging, plan));

        // Assert
        Assert.Equal("restore_failed", error.Code);
        Assert.False(Directory.Exists(FleetRoot.FleetDirPath(root)));
    }

    // Test kind: contract test at the real SQLite boundary.
    [Fact]
    public void ApplyReplaceWrapsStagedBoardMigrationFailure()
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = Path.Combine(temp.Root, "target");
        var staging = Path.Combine(temp.Root, "staging");
        Directory.CreateDirectory(root);
        WriteBytes(staging, "board.sqlite3", "not a sqlite database"u8.ToArray());
        BackupImportPlan plan = Plan(new BackupArchiveEntry("board.sqlite3", "not a sqlite database"u8.ToArray()));
        SqliteBoardReplaceTarget target = CreateTarget(TestFiles.FileSystem, temp, root);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => target.ApplyReplace(root, staging, plan));

        // Assert
        Assert.Equal("restore_failed", error.Code);
        Assert.False(Directory.Exists(FleetRoot.FleetDirPath(root)));
    }

    // Test kind: collaboration test with a failing journal store.
    [Fact]
    public void ApplyReplaceWrapsInitialJournalWriteFailureWithoutTouchingTarget()
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = Path.Combine(temp.Root, "target");
        var staging = Path.Combine(temp.Root, "staging");
        WriteText(root, ".fleet/board.sqlite3", "old board");
        var boardBytes = CreateMinimalBoardBytes(temp.Root);
        WriteBytes(staging, "board.sqlite3", boardBytes);
        BackupImportPlan plan = Plan(new BackupArchiveEntry("board.sqlite3", boardBytes));
        var journal = new StubJournalStore
        {
            WriteFailure = new IOException("injected journal write failure"),
        };
        SqliteBoardReplaceTarget target = CreateTarget(TestFiles.FileSystem, journal, temp, root);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => target.ApplyReplace(root, staging, plan));

        // Assert
        Assert.Equal("restore_failed", error.Code);
        Assert.Equal("old board", File.ReadAllText(FleetRoot.BoardPath(root)));
    }

    // Test kind: contract test at the real SQLite and filesystem boundary.
    [Fact]
    public void ApplyReplaceSwapsManagedStateAndPreservesLocalFiles()
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = Path.Combine(temp.Root, "target");
        var staging = Path.Combine(temp.Root, "staging");
        WriteText(root, ".fleet/board.sqlite3", "old board");
        WriteText(root, ".fleet/attachments/T-0001/A-old", "old attachment");
        WriteText(root, ".fleet/rules.json", "old rules");
        WriteText(root, ".fleet/RULES.md", "old rules markdown");
        WriteText(root, ".fleet/config.json", "{\"local\":true}");
        WriteText(root, ".fleet/sync/config.json", "{\"sync\":\"local\"}");
        WriteText(root, ".fleet/loop/state.json", "{\"paused\":true}");
        WriteText(root, ".fleet/notes.txt", "local notes");
        var boardBytes = CreateMinimalBoardBytes(temp.Root);
        WriteBytes(staging, "board.sqlite3", boardBytes);
        WriteText(staging, "rules.json", "new rules");
        WriteText(staging, "attachments/T-0002/A-new", "new attachment");
        BackupImportPlan plan = Plan(
            new BackupArchiveEntry("board.sqlite3", boardBytes),
            new BackupArchiveEntry("rules.json", "new rules"u8.ToArray()),
            new BackupArchiveEntry("attachments/T-0002/A-new", "new attachment"u8.ToArray()));
        IFleetFileSystem files = TestFiles.FileSystem;
        var restoreDirectory = Path.Combine(temp.Root, "restore");
        var store = new FileBackupRestoreJournalStore(files, restoreDirectory, false);
        SqliteBoardReplaceTarget target = CreateTarget(files, store, temp, root, restoreDirectory);

        // Act
        target.ApplyReplace(root, staging, plan);

        // Assert
        Assert.True(File.Exists(FleetRoot.BoardPath(root)));
        Assert.True(new FileInfo(FleetRoot.BoardPath(root)).Length > 0);
        Assert.Equal("new rules", File.ReadAllText(FleetRoot.RulesPath(root)));
        Assert.Equal("new attachment", File.ReadAllText(J(root, "attachments/T-0002/A-new")));
        Assert.False(File.Exists(J(root, "attachments/T-0001/A-old")));
        Assert.False(File.Exists(FleetRoot.RulesMarkdownPath(root)));
        Assert.Equal("{\"local\":true}", File.ReadAllText(FleetRoot.ConfigPath(root)));
        Assert.Equal("{\"sync\":\"local\"}", File.ReadAllText(FleetRoot.SyncConfigPath(root)));
        Assert.Equal("{\"paused\":true}", File.ReadAllText(FleetRoot.LoopStatePath(root)));
        Assert.Equal("local notes", File.ReadAllText(J(root, "notes.txt")));
        Assert.False(Directory.Exists(FleetRoot.BackupRollbackPath(root, restoreDirectory, false)));
        Assert.False(File.Exists(FleetRoot.BackupRestoreJournalPath(root, restoreDirectory, false)));
    }

    // Test kind: collaboration test.
    [Fact]
    public void ApplyReplaceClearsTheInjectedBoardPoolForTheTargetRootAtEachSwapBoundary()
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = Path.Combine(temp.Root, "target");
        var staging = Path.Combine(temp.Root, "staging");
        WriteText(root, ".fleet/board.sqlite3", "old board");
        var boardBytes = CreateMinimalBoardBytes(temp.Root);
        WriteBytes(staging, "board.sqlite3", boardBytes);
        BackupImportPlan plan = Plan(new BackupArchiveEntry("board.sqlite3", boardBytes));
        var log = new List<string>();
        var pool = new RecordingBoardConnectionPool(log);
        var journal = new StubJournalStore { Log = log };
        var target = new SqliteBoardReplaceTarget(
            TestFiles.FileSystem,
            journal,
            new StubStagedBoardValidator(),
            Path.Combine(temp.Root, "restore"),
            false,
            pool,
            new RecordingStagedBoardMigrator(log));

        // Act
        target.ApplyReplace(root, staging, plan);

        // Assert
        Assert.Equal(
            [
                "migrate",
                "write:Prepared",
                "clear",
                "write:Stashed",
                "write:Installed",
                "write:Verified",
                "write:Committed",
                "clear",
            ],
            log);
        Assert.Equal([root, root], pool.Cleared);
    }

    // Test kind: collaboration test.
    [Fact]
    public void ApplyReplaceClearsTheInjectedBoardPoolForTheTargetRootBeforeRollingBack()
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = Path.Combine(temp.Root, "target");
        var staging = Path.Combine(temp.Root, "staging");
        WriteText(root, ".fleet/board.sqlite3", "old board");
        var boardBytes = CreateMinimalBoardBytes(temp.Root);
        WriteBytes(staging, "board.sqlite3", boardBytes);
        BackupImportPlan plan = Plan(new BackupArchiveEntry("board.sqlite3", boardBytes));
        var log = new List<string>();
        var pool = new RecordingBoardConnectionPool(log);
        var journal = new StubJournalStore { Log = log };
        var validator = new StubStagedBoardValidator
        {
            Failure = new FleetException("installed board invalid", "invalid_backup_board"),
        };
        var target = new SqliteBoardReplaceTarget(
            TestFiles.FileSystem,
            journal,
            validator,
            Path.Combine(temp.Root, "restore"),
            false,
            pool,
            new RecordingStagedBoardMigrator(log));

        // Act
        FleetException error = Assert.Throws<FleetException>(() => target.ApplyReplace(root, staging, plan));

        // Assert
        Assert.Equal("restore_failed", error.Code);
        Assert.Equal(
            [
                "migrate",
                "write:Prepared",
                "clear",
                "write:Stashed",
                "write:Installed",
                "clear",
                "write:RolledBack",
            ],
            log);
        Assert.Equal([root, root], pool.Cleared);
    }

    // Test kind: collaboration test.
    [Fact]
    public void RecoverInterruptedRestoreClearsTheInjectedBoardPoolForTheTargetRootBeforeRestoringBackups()
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = Path.Combine(temp.Root, "target");
        var restoreDirectory = Path.Combine(temp.Root, "restore");
        var rollbackPath = FleetRoot.BackupRollbackPath(root, restoreDirectory, false);
        WriteText(rollbackPath, "board.sqlite3", "old board");
        var log = new List<string>();
        var pool = new RecordingBoardConnectionPool(log);
        var journal = new StubJournalStore
        {
            Log = log,
            Journal = new BackupRestoreJournal
            {
                Phase = RestorePhase.Prepared,
                Paths = ["board.sqlite3"],
            },
        };
        var target = new SqliteBoardReplaceTarget(
            TestFiles.FileSystem,
            journal,
            new StubStagedBoardValidator(),
            restoreDirectory,
            false,
            pool,
            new SqliteBackupStagedBoardMigrator());

        // Act
        target.RecoverInterruptedRestore(root);

        // Assert
        Assert.Equal(["read", "clear", "write:RolledBack"], log);
        Assert.Equal([root], pool.Cleared);
    }

    // Test kind: contract test at the real SQLite and filesystem boundary.
    [Fact]
    public void ApplyReplaceValidatesTheStagedBoardThroughTheDefaultValidator()
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = Path.Combine(temp.Root, "target");
        var staging = Path.Combine(temp.Root, "staging");
        WriteText(root, ".fleet/board.sqlite3", "old board");
        var boardBytes = CreateMinimalBoardBytes(temp.Root);
        WriteBytes(staging, "board.sqlite3", boardBytes);
        WriteText(staging, "rules.json", "new rules");
        BackupImportPlan plan = Plan(
            new BackupArchiveEntry("board.sqlite3", boardBytes),
            new BackupArchiveEntry("rules.json", "new rules"u8.ToArray()));
        IFleetFileSystem files = TestFiles.FileSystem;
        var restoreDirectory = Path.Combine(temp.Root, "restore");
        var store = new FileBackupRestoreJournalStore(files, restoreDirectory, false);
        var target = new SqliteBoardReplaceTarget(files, store, restoreDirectory, false, BoardPool, new SqliteBackupStagedBoardMigrator());

        // Act
        target.ApplyReplace(root, staging, plan);

        // Assert
        Assert.True(new FileInfo(FleetRoot.BoardPath(root)).Length > 0);
        Assert.Equal("new rules", File.ReadAllText(FleetRoot.RulesPath(root)));
    }

    // Test kind: contract test at the real SQLite and filesystem boundary.
    [Fact]
    public void ApplyReplaceReplacesConfigAndSyncOnlyWhenArchiveIncludesThem()
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = Path.Combine(temp.Root, "target");
        var staging = Path.Combine(temp.Root, "staging");
        WriteText(root, ".fleet/config.json", "old config");
        WriteText(root, ".fleet/sync/config.json", "old sync");
        var boardBytes = CreateMinimalBoardBytes(temp.Root);
        WriteBytes(staging, "board.sqlite3", boardBytes);
        WriteText(staging, "config.json", "new config");
        WriteText(staging, "sync/config.json", "new sync");
        BackupArchiveEntry[] entries =
        [
            new("board.sqlite3", boardBytes),
            new("config.json", "new config"u8.ToArray()),
            new("sync/config.json", "new sync"u8.ToArray()),
        ];
        BackupImportPlan plan = Plan(entries, includesConfig: true);
        IFleetFileSystem files = TestFiles.FileSystem;
        var restoreDirectory = Path.Combine(temp.Root, "restore");
        var store = new FileBackupRestoreJournalStore(files, restoreDirectory, false);
        SqliteBoardReplaceTarget target = CreateTarget(files, store, temp, root, restoreDirectory);

        // Act
        target.ApplyReplace(root, staging, plan);

        // Assert
        Assert.Equal("new config", File.ReadAllText(FleetRoot.ConfigPath(root)));
        Assert.Equal("new sync", File.ReadAllText(FleetRoot.SyncConfigPath(root)));
        Assert.False(File.Exists(FleetRoot.BackupRestoreJournalPath(root, restoreDirectory, false)));
    }

    // Test kind: contract test at the real SQLite and filesystem boundary.
    [Fact]
    public void ApplyReplaceCreatesTheFleetDirectoryForAnEmptyTarget()
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = Path.Combine(temp.Root, "target");
        var staging = Path.Combine(temp.Root, "staging");
        Directory.CreateDirectory(root);
        var boardBytes = CreateMinimalBoardBytes(temp.Root);
        WriteBytes(staging, "board.sqlite3", boardBytes);
        BackupImportPlan plan = Plan(new BackupArchiveEntry("board.sqlite3", boardBytes));
        IFleetFileSystem files = TestFiles.FileSystem;
        var restoreDirectory = Path.Combine(temp.Root, "restore");
        var store = new FileBackupRestoreJournalStore(files, restoreDirectory, false);
        SqliteBoardReplaceTarget target = CreateTarget(files, store, temp, root, restoreDirectory);

        // Act
        target.ApplyReplace(root, staging, plan);

        // Assert
        Assert.True(File.Exists(FleetRoot.BoardPath(root)));
        Assert.True(new FileInfo(FleetRoot.BoardPath(root)).Length > 0);
        Assert.False(Directory.Exists(Path.Combine(FleetRoot.FleetDirPath(root), AttachmentRules.DirectoryName)));
    }

    // Test kind: collaboration failure-injection test at the filesystem boundary.
    [Fact]
    public void ApplyReplaceRollsBackDatabaseAndAttachmentsWhenASwapMoveFails()
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = Path.Combine(temp.Root, "target");
        var staging = Path.Combine(temp.Root, "staging");
        WriteText(root, ".fleet/board.sqlite3", "old board");
        WriteText(root, ".fleet/attachments/T-0001/A-old", "old attachment");
        WriteText(root, ".fleet/rules.json", "old rules");
        var boardBytes = CreateMinimalBoardBytes(temp.Root);
        WriteBytes(staging, "board.sqlite3", boardBytes);
        WriteText(staging, "rules.json", "new rules");
        WriteText(staging, "attachments/T-0002/A-new", "new attachment");
        BackupImportPlan plan = Plan(
            new BackupArchiveEntry("board.sqlite3", boardBytes),
            new BackupArchiveEntry("rules.json", "new rules"u8.ToArray()),
            new BackupArchiveEntry("attachments/T-0002/A-new", "new attachment"u8.ToArray()));
        var failed = false;
        var rulesPath = FleetRoot.RulesPath(root);
        var files = new BackupTestFileSystem
        {
            BeforeMoveWithoutOverwrite = (_, destination) =>
            {
                if (!failed && string.Equals(destination, rulesPath, StringComparison.Ordinal))
                {
                    failed = true;
                    return new IOException("injected swap failure");
                }

                return null;
            },
        };
        var restoreDirectory = Path.Combine(temp.Root, "restore");
        var store = new FileBackupRestoreJournalStore(files, restoreDirectory, false);
        SqliteBoardReplaceTarget target = CreateTarget(files, store, temp, root, restoreDirectory);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => target.ApplyReplace(root, staging, plan));

        // Assert
        Assert.Equal("restore_failed", error.Code);
        Assert.Equal("old board", File.ReadAllText(FleetRoot.BoardPath(root)));
        Assert.Equal("old attachment", File.ReadAllText(J(root, "attachments/T-0001/A-old")));
        Assert.False(File.Exists(J(root, "attachments/T-0002/A-new")));
        Assert.Equal("old rules", File.ReadAllText(FleetRoot.RulesPath(root)));
        Assert.False(Directory.Exists(FleetRoot.BackupRollbackPath(root, restoreDirectory, false)));
        Assert.False(File.Exists(FleetRoot.BackupRestoreJournalPath(root, restoreDirectory, false)));
    }

    // Test kind: collaboration failure-injection test at the filesystem boundary.
    [Fact]
    public void ApplyReplaceRollsBackDatabaseAndAttachmentsWhenPostVerifyFails()
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = Path.Combine(temp.Root, "target");
        var staging = Path.Combine(temp.Root, "staging");
        WriteText(root, ".fleet/board.sqlite3", "old board");
        WriteText(root, ".fleet/attachments/T-0001/A-old", "old attachment");
        var boardBytes = CreateMinimalBoardBytes(temp.Root);
        WriteBytes(staging, "board.sqlite3", boardBytes);
        WriteText(staging, "attachments/T-0002/A-new", "new attachment");
        BackupImportPlan plan = Plan(
            new BackupArchiveEntry("board.sqlite3", boardBytes),
            new BackupArchiveEntry("attachments/T-0002/A-new", "new attachment"u8.ToArray()));
        IFleetFileSystem files = TestFiles.FileSystem;
        var restoreDirectory = Path.Combine(temp.Root, "restore");
        var store = new FileBackupRestoreJournalStore(files, restoreDirectory, false);
        var validator = new StubStagedBoardValidator
        {
            Failure = new FleetException("installed board invalid", "invalid_backup_board"),
        };
        var target = new SqliteBoardReplaceTarget(files, store, validator, restoreDirectory, false, BoardPool, new SqliteBackupStagedBoardMigrator());

        // Act
        FleetException error = Assert.Throws<FleetException>(() => target.ApplyReplace(root, staging, plan));

        // Assert
        Assert.Equal("restore_failed", error.Code);
        Assert.Equal("old board", File.ReadAllText(FleetRoot.BoardPath(root)));
        Assert.Equal("old attachment", File.ReadAllText(J(root, "attachments/T-0001/A-old")));
        Assert.False(File.Exists(J(root, "attachments/T-0002/A-new")));
    }

    // Test kind: collaboration failure-injection test at the filesystem boundary.
    [Fact]
    public void ApplyReplaceRollsBackCreatedDirectoriesWhenAFailureOccursInAnEmptyTarget()
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = Path.Combine(temp.Root, "target");
        var staging = Path.Combine(temp.Root, "staging");
        Directory.CreateDirectory(root);
        var boardBytes = CreateMinimalBoardBytes(temp.Root);
        WriteBytes(staging, "board.sqlite3", boardBytes);
        WriteText(staging, "rules.json", "new rules");
        BackupImportPlan plan = Plan(
            new BackupArchiveEntry("board.sqlite3", boardBytes),
            new BackupArchiveEntry("rules.json", "new rules"u8.ToArray()));
        var rulesPath = FleetRoot.RulesPath(root);
        var failed = false;
        var files = new BackupTestFileSystem
        {
            BeforeMoveWithoutOverwrite = (_, destination) =>
            {
                if (!failed && string.Equals(destination, rulesPath, StringComparison.Ordinal))
                {
                    failed = true;
                    return new IOException("injected swap failure");
                }

                return null;
            },
        };
        var restoreDirectory = Path.Combine(temp.Root, "restore");
        var store = new FileBackupRestoreJournalStore(files, restoreDirectory, false);
        SqliteBoardReplaceTarget target = CreateTarget(files, store, temp, root, restoreDirectory);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => target.ApplyReplace(root, staging, plan));

        // Assert
        Assert.Equal("restore_failed", error.Code);
        Assert.False(Directory.Exists(FleetRoot.FleetDirPath(root)));
        Assert.False(Directory.Exists(FleetRoot.BackupRollbackPath(root, restoreDirectory, false)));
        Assert.False(File.Exists(FleetRoot.BackupRestoreJournalPath(root, restoreDirectory, false)));
    }

    // Test kind: collaboration failure-injection test at the filesystem boundary.
    [Fact]
    public void ApplyReplaceCleansCreatedDirectoriesAndSwallowsCleanupFailure()
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = Path.Combine(temp.Root, "target");
        var staging = Path.Combine(temp.Root, "staging");
        Directory.CreateDirectory(root);
        var boardBytes = CreateMinimalBoardBytes(temp.Root);
        WriteBytes(staging, "board.sqlite3", boardBytes);
        WriteText(staging, "rules.json", "new rules");
        WriteText(staging, "sync/config.json", "new sync");
        BackupImportPlan plan = Plan(
            new BackupArchiveEntry("board.sqlite3", boardBytes),
            new BackupArchiveEntry("rules.json", "new rules"u8.ToArray()),
            new BackupArchiveEntry("sync/config.json", "new sync"u8.ToArray()));
        var failed = false;
        var rulesPath = FleetRoot.RulesPath(root);
        var fleetDir = FleetRoot.FleetDirPath(root);
        var files = new BackupTestFileSystem
        {
            BeforeMoveWithoutOverwrite = (_, destination) =>
            {
                if (!failed && string.Equals(destination, rulesPath, StringComparison.Ordinal))
                {
                    failed = true;
                    return new IOException("injected swap failure");
                }

                return null;
            },
            BeforeDeleteDirectory = (path, recursive) =>
                !recursive && string.Equals(path, fleetDir, StringComparison.Ordinal)
                    ? new IOException("injected directory cleanup failure")
                    : null,
        };
        var restoreDirectory = Path.Combine(temp.Root, "restore");
        var store = new FileBackupRestoreJournalStore(files, restoreDirectory, false);
        SqliteBoardReplaceTarget target = CreateTarget(files, store, temp, root, restoreDirectory);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => target.ApplyReplace(root, staging, plan));

        // Assert
        Assert.Equal("restore_failed", error.Code);
        Assert.True(Directory.Exists(fleetDir));
        Assert.False(File.Exists(FleetRoot.BoardPath(root)));
    }

    // Test kind: collaboration failure-injection test at the filesystem boundary.
    [Fact]
    public void ApplyReplaceReportsRollbackFailureAndLeavesJournalForRecovery()
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = Path.Combine(temp.Root, "target");
        var staging = Path.Combine(temp.Root, "staging");
        WriteText(root, ".fleet/board.sqlite3", "old board");
        WriteText(root, ".fleet/rules.json", "old rules");
        var boardBytes = CreateMinimalBoardBytes(temp.Root);
        WriteBytes(staging, "board.sqlite3", boardBytes);
        WriteText(staging, "rules.json", "new rules");
        BackupImportPlan plan = Plan(
            new BackupArchiveEntry("board.sqlite3", boardBytes),
            new BackupArchiveEntry("rules.json", "new rules"u8.ToArray()));
        var rulesPath = FleetRoot.RulesPath(root);
        var installFailed = false;
        var rollbackFailed = false;
        var restoreDirectory = Path.Combine(temp.Root, "restore");
        var rollbackPath = FleetRoot.BackupRollbackPath(root, restoreDirectory, false);
        var files = new BackupTestFileSystem
        {
            BeforeMoveWithoutOverwrite = (source, destination) =>
            {
                if (!installFailed && string.Equals(destination, rulesPath, StringComparison.Ordinal))
                {
                    installFailed = true;
                    return new IOException("injected swap failure");
                }

                if (!rollbackFailed
                    && source.StartsWith(rollbackPath, StringComparison.Ordinal)
                    && string.Equals(destination, rulesPath, StringComparison.Ordinal))
                {
                    rollbackFailed = true;
                    return new IOException("injected rollback failure");
                }

                return null;
            },
        };
        var store = new FileBackupRestoreJournalStore(files, restoreDirectory, false);
        SqliteBoardReplaceTarget target = CreateTarget(files, store, temp, root, restoreDirectory);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => target.ApplyReplace(root, staging, plan));

        // Assert
        Assert.Equal("restore_failed", error.Code);
        Assert.Contains("rollback failed", error.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(FleetRoot.BackupRestoreJournalPath(root, restoreDirectory, false)));
        Assert.True(Directory.Exists(rollbackPath));
    }

    // Test kind: collaboration failure-injection test at the filesystem boundary.
    [Fact]
    public void RecoverAfterPartialRollbackRestoresRemainingBackupAndPreservesRestoredPaths()
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = Path.Combine(temp.Root, "target");
        WriteText(root, ".fleet/board.sqlite3", "old board");
        WriteText(root, ".fleet/attachments/T-0001/A-old", "old attachment");
        WriteText(root, ".fleet/postmortems.json", "old postmortems");
        var restoreDirectory = Path.Combine(temp.Root, "restore");
        var rollbackPath = FleetRoot.BackupRollbackPath(root, restoreDirectory, false);
        WriteText(rollbackPath, "rules.json", "old rules");
        IFleetFileSystem files = TestFiles.FileSystem;
        var store = new FileBackupRestoreJournalStore(files, restoreDirectory, false);
        store.Write(root, new BackupRestoreJournal
        {
            Phase = RestorePhase.Stashed,
            Paths = ["attachments", "board.sqlite3", "postmortems.json", "rules.json"],
            BackedUpPaths = ["attachments", "board.sqlite3", "postmortems.json", "rules.json"],
        });
        SqliteBoardReplaceTarget target = CreateTarget(files, store, temp, root, restoreDirectory);

        // Act
        target.RecoverInterruptedRestore(root);

        // Assert
        Assert.Equal("old board", File.ReadAllText(FleetRoot.BoardPath(root)));
        Assert.Equal("old attachment", File.ReadAllText(J(root, "attachments/T-0001/A-old")));
        Assert.Equal("old postmortems", File.ReadAllText(J(root, "postmortems.json")));
        Assert.Equal("old rules", File.ReadAllText(FleetRoot.RulesPath(root)));
        Assert.False(Directory.Exists(rollbackPath));
        Assert.False(File.Exists(FleetRoot.BackupRestoreJournalPath(root, restoreDirectory, false)));
    }

    // Test kind: contract test at the real filesystem boundary.
    [Fact]
    public void RecoverAfterPartialRollbackPreservesAllRestoredPathsWhenBackupsAreAlreadyConsumed()
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = Path.Combine(temp.Root, "target");
        WriteText(root, ".fleet/board.sqlite3", "old board");
        WriteText(root, ".fleet/attachments/T-0001/A-old", "old attachment");
        var restoreDirectory = Path.Combine(temp.Root, "restore");
        var rollbackPath = FleetRoot.BackupRollbackPath(root, restoreDirectory, false);
        Directory.CreateDirectory(rollbackPath);
        IFleetFileSystem files = TestFiles.FileSystem;
        var store = new FileBackupRestoreJournalStore(files, restoreDirectory, false);
        store.Write(root, new BackupRestoreJournal
        {
            Phase = RestorePhase.Stashed,
            Paths = ["attachments", "board.sqlite3"],
            BackedUpPaths = ["attachments", "board.sqlite3"],
        });
        SqliteBoardReplaceTarget target = CreateTarget(files, store, temp, root, restoreDirectory);

        // Act
        target.RecoverInterruptedRestore(root);

        // Assert
        Assert.Equal("old board", File.ReadAllText(FleetRoot.BoardPath(root)));
        Assert.Equal("old attachment", File.ReadAllText(J(root, "attachments/T-0001/A-old")));
        Assert.False(Directory.Exists(rollbackPath));
        Assert.False(File.Exists(FleetRoot.BackupRestoreJournalPath(root, restoreDirectory, false)));
    }

    // Test kind: contract test at the real filesystem boundary.
    [Fact]
    public void RecoverAfterInjectedRollbackFailureRestoresOriginalBoardAttachmentsAndDurableState()
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = Path.Combine(temp.Root, "target");
        var staging = Path.Combine(temp.Root, "staging");
        WriteText(root, ".fleet/board.sqlite3", "old board");
        WriteText(root, ".fleet/attachments/T-0001/A-old", "old attachment");
        WriteText(root, ".fleet/rules.json", "old rules");
        WriteText(root, ".fleet/postmortems.json", "old postmortems");
        var boardBytes = CreateMinimalBoardBytes(temp.Root);
        WriteBytes(staging, "board.sqlite3", boardBytes);
        WriteText(staging, "rules.json", "new rules");
        WriteText(staging, "attachments/T-0002/A-new", "new attachment");
        BackupImportPlan plan = Plan(
            new BackupArchiveEntry("board.sqlite3", boardBytes),
            new BackupArchiveEntry("rules.json", "new rules"u8.ToArray()),
            new BackupArchiveEntry("attachments/T-0002/A-new", "new attachment"u8.ToArray()));
        var rulesPath = FleetRoot.RulesPath(root);
        var installFailed = false;
        var rollbackFailed = false;
        var restoreDirectory = Path.Combine(temp.Root, "restore");
        var rollbackPath = FleetRoot.BackupRollbackPath(root, restoreDirectory, false);
        var files = new BackupTestFileSystem
        {
            BeforeMoveWithoutOverwrite = (source, destination) =>
            {
                if (!installFailed && string.Equals(destination, rulesPath, StringComparison.Ordinal))
                {
                    installFailed = true;
                    return new IOException("injected swap failure");
                }

                if (!rollbackFailed
                    && source.StartsWith(rollbackPath, StringComparison.Ordinal)
                    && string.Equals(destination, rulesPath, StringComparison.Ordinal))
                {
                    rollbackFailed = true;
                    return new IOException("injected rollback failure");
                }

                return null;
            },
        };
        var store = new FileBackupRestoreJournalStore(files, restoreDirectory, false);
        SqliteBoardReplaceTarget target = CreateTarget(files, store, temp, root, restoreDirectory);
        _ = Record.Exception(() => target.ApplyReplace(root, staging, plan));

        // Act
        target.RecoverInterruptedRestore(root);

        // Assert
        Assert.Equal("old board", File.ReadAllText(FleetRoot.BoardPath(root)));
        Assert.Equal("old attachment", File.ReadAllText(J(root, "attachments/T-0001/A-old")));
        Assert.Equal("old rules", File.ReadAllText(FleetRoot.RulesPath(root)));
        Assert.Equal("old postmortems", File.ReadAllText(J(root, "postmortems.json")));
        Assert.False(File.Exists(J(root, "attachments/T-0002/A-new")));
        Assert.False(Directory.Exists(rollbackPath));
        Assert.False(File.Exists(FleetRoot.BackupRestoreJournalPath(root, restoreDirectory, false)));
    }

    // Test kind: contract test at the real filesystem boundary.
    [Fact]
    public void RecoverWithoutJournalAndRestoreDirectoryIsANoOp()
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = Path.Combine(temp.Root, "target");
        Directory.CreateDirectory(root);
        var target = new SqliteBoardReplaceTarget(TestFiles.FileSystem, BoardPool, new SqliteBackupStagedBoardMigrator());

        // Act
        target.RecoverInterruptedRestore(root);

        // Assert
        Assert.False(Directory.Exists(FleetRoot.BackupRestoreDirectory(root)));
        Assert.False(Directory.Exists(FleetRoot.BackupRollbackPath(root)));
    }

    // Test kind: collaboration failure-injection test at the filesystem boundary.
    [Fact]
    public void ApplyReplaceSwallowsDefaultRestoreDirectoryCleanupFailure()
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = Path.Combine(temp.Root, "target");
        var staging = Path.Combine(temp.Root, "staging");
        Directory.CreateDirectory(root);
        var boardBytes = CreateMinimalBoardBytes(temp.Root);
        WriteBytes(staging, "board.sqlite3", boardBytes);
        BackupImportPlan plan = Plan(new BackupArchiveEntry("board.sqlite3", boardBytes));
        var restoreDirectory = FleetRoot.BackupRestoreDirectory(root);
        var files = new BackupTestFileSystem
        {
            BeforeDeleteDirectory = (path, recursive) =>
                recursive && string.Equals(path, restoreDirectory, StringComparison.Ordinal)
                    ? new IOException("injected restore directory cleanup failure")
                    : null,
        };
        var target = new SqliteBoardReplaceTarget(
            files,
            new FileBackupRestoreJournalStore(files),
            new StubStagedBoardValidator(),
            BoardPool,
            new SqliteBackupStagedBoardMigrator());

        // Act
        target.ApplyReplace(root, staging, plan);

        // Assert
        Assert.True(File.Exists(FleetRoot.BoardPath(root)));
        Assert.False(File.Exists(FleetRoot.BackupRestoreJournalPath(root)));
        Assert.True(Directory.Exists(restoreDirectory));
    }

    // Test kind: collaboration failure-injection test with a journal store.
    [Fact]
    public void ApplyReplaceSwallowsCommittedCleanupFailure()
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = Path.Combine(temp.Root, "target");
        var staging = Path.Combine(temp.Root, "staging");
        var boardBytes = CreateMinimalBoardBytes(temp.Root);
        WriteBytes(staging, "board.sqlite3", boardBytes);
        BackupImportPlan plan = Plan(new BackupArchiveEntry("board.sqlite3", boardBytes));
        IFleetFileSystem files = TestFiles.FileSystem;
        var restoreDirectory = Path.Combine(temp.Root, "restore");
        var inner = new FileBackupRestoreJournalStore(files, restoreDirectory, false);
        var journal = new StubJournalStore
        {
            Inner = inner,
            DeleteFailure = new IOException("injected committed cleanup failure"),
        };
        SqliteBoardReplaceTarget target = CreateTarget(files, journal, temp, root, restoreDirectory);

        // Act
        target.ApplyReplace(root, staging, plan);

        // Assert
        Assert.True(File.Exists(FleetRoot.BoardPath(root)));
        Assert.Equal(5, journal.Writes);
    }

    private static SqliteBoardReplaceTarget CreateTarget(
        IFleetFileSystem files,
        TempDirectory temp,
        string root)
    {
        var restoreDirectory = Path.Combine(temp.Root, "restore");
        return CreateTarget(files, temp, root, restoreDirectory);
    }

    private static SqliteBoardReplaceTarget CreateTarget(
        IFleetFileSystem files,
        TempDirectory temp,
        string root,
        string restoreDirectory)
    {
        var store = new FileBackupRestoreJournalStore(files, restoreDirectory, false);
        return CreateTarget(files, store, temp, root, restoreDirectory);
    }

    private static SqliteBoardReplaceTarget CreateTarget(
        IFleetFileSystem files,
        IBackupRestoreJournalStore journal,
        TempDirectory temp,
        string root,
        string? restoreDirectory = null)
    {
        _ = temp;
        _ = root;
        return new SqliteBoardReplaceTarget(
            files,
            journal,
            new StubStagedBoardValidator(),
            restoreDirectory ?? Path.Combine(Path.GetTempPath(), "oc-fleet-restore-unused"),
            false,
            BoardPool,
            new SqliteBackupStagedBoardMigrator());
    }

    private static BackupImportPlan Plan(params BackupArchiveEntry[] entries) =>
        Plan(entries, includesConfig: false);

    private static BackupImportPlan Plan(IReadOnlyList<BackupArchiveEntry> entries, bool includesConfig) =>
        new()
        {
            Manifest = new BackupManifest
            {
                IncludesConfig = includesConfig,
                Entries = entries
                    .Select(static entry => new BackupManifestEntry
                    {
                        Path = entry.Path,
                        ByteSize = entry.Content.LongLength,
                        Sha256 = AttachmentRules.ComputeSha256(entry.Content),
                    })
                    .ToArray(),
            },
            Entries = entries,
        };

    private static byte[] CreateMinimalBoardBytes(string directory)
    {
        var boardRoot = Path.Combine(directory, "minimal-board-" + Guid.NewGuid().ToString("N"));
        new FleetDbContextFactory(boardRoot, create: true).EnsureCreated();
        var boardPath = FleetRoot.BoardPath(boardRoot);
        BoardPool.Clear(boardRoot);
        return File.ReadAllBytes(boardPath);
    }

    private static void WriteText(string root, string relativePath, string content) =>
        WriteBytes(root, relativePath, Encoding.UTF8.GetBytes(content));

    private static void WriteBytes(string root, string relativePath, byte[] content)
    {
        var path = Path.Combine(root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, content);
    }

    private static string J(string root, string relativePath) =>
        Path.Combine(root, FleetRoot.FleetDir, relativePath.Replace('/', Path.DirectorySeparatorChar));

    private sealed class TempDirectory : IDisposable
    {
        public TempDirectory()
        {
            Root = Path.Combine(
                Path.GetTempPath(),
                "oc-fleet-backup-restore-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
        }

        public string Root { get; }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Root, recursive: true);
            }
            catch (IOException)
            {
                // A leftover temporary directory is harmless.
            }
            catch (UnauthorizedAccessException)
            {
                // A leftover temporary directory is harmless.
            }
        }
    }

    private sealed class RecordingBoardConnectionPool(List<string> log) : IBoardConnectionPool
    {
        public List<string> Cleared { get; } = [];

        public void Clear(string root)
        {
            Cleared.Add(root);
            log.Add("clear");
        }
    }

    private sealed class RecordingStagedBoardMigrator(List<string> log) : IBackupStagedBoardMigrator
    {
        public void Migrate(string stagingRoot) => log.Add("migrate");
    }

    private sealed class StubJournalStore : IBackupRestoreJournalStore
    {
        public FileBackupRestoreJournalStore? Inner { get; init; }

        public BackupRestoreJournal? Journal { get; set; }

        public List<string>? Log { get; init; }

        public Exception? ReadFailure { get; init; }

        public Exception? WriteFailure { get; init; }

        public Exception? DeleteFailure { get; init; }

        public int Writes { get; private set; }

        public BackupRestoreJournal? Read(string root)
        {
            Log?.Add("read");
            if (ReadFailure is not null)
            {
                throw ReadFailure;
            }

            return Inner is not null ? Inner.Read(root) : Journal;
        }

        public void Write(string root, BackupRestoreJournal journal)
        {
            Writes++;
            Log?.Add($"write:{journal.Phase}");
            if (WriteFailure is not null)
            {
                throw WriteFailure;
            }

            if (Inner is not null)
            {
                Inner.Write(root, journal);
                return;
            }

            Journal = journal;
        }

        public void Delete(string root)
        {
            if (DeleteFailure is not null)
            {
                throw DeleteFailure;
            }

            Inner?.Delete(root);
            Journal = null;
        }
    }

    private sealed class StubStagedBoardValidator : IBackupStagedBoardValidator
    {
        public Exception? Failure { get; init; }

        public void Validate(string stagingRoot, BackupImportPlan plan)
        {
            _ = stagingRoot;
            _ = plan;
            if (Failure is not null)
            {
                throw Failure;
            }
        }
    }

    private sealed class EmptyBackupSource : IBackupSource
    {
        public IReadOnlyList<BackupArchiveEntry> ReadDurableState(string root, bool includeConfig)
        {
            _ = root;
            _ = includeConfig;
            return [];
        }
    }

    private sealed class FixedSnapshotPort : IBoardSnapshotPort
    {
        public byte[] Capture(string root)
        {
            _ = root;
            return "snapshot"u8.ToArray();
        }
    }

    private sealed class EmptyAttachmentReader : IBackupAttachmentReader
    {
        public IReadOnlyList<BackupArchiveEntry> ReadAll(string root, byte[] snapshot)
        {
            _ = root;
            _ = snapshot;
            return [];
        }
    }

    private sealed class RecordingPlanWriter : IBackupArchiveWriter
    {
        public List<string> Destinations { get; } = [];

        public void Write(string destination, ExportFleetPlan plan)
        {
            _ = plan;
            Destinations.Add(destination);
        }
    }

    private sealed class RecordingExportJournalStore(
        List<string> log,
        BackupRestoreJournal? journal) : IBackupRestoreJournalStore
    {
        public BackupRestoreJournal? Read(string root)
        {
            _ = root;
            log.Add("read_journal");
            return journal;
        }

        public void Write(string root, BackupRestoreJournal journal)
        {
            _ = root;
            _ = journal;
            throw new NotSupportedException();
        }

        public void Delete(string root)
        {
            _ = root;
            throw new NotSupportedException();
        }
    }

    private sealed class RecordingExportLock(List<string> log) : IBackupLock
    {
        public List<string> Acquired { get; } = [];

        public int Released { get; private set; }

        public IDisposable Acquire(string root)
        {
            Acquired.Add(root);
            log.Add($"acquire:{root}");
            return new Held(this, log);
        }

        private sealed class Held(RecordingExportLock owner, List<string> log) : IDisposable
        {
            public void Dispose()
            {
                owner.Released++;
                log.Add("release");
            }
        }
    }
}

internal sealed class BackupTestFileSystem : IFleetFileSystem
{
    private readonly SystemFleetFileSystem _inner = new();

    public Func<string, string, Exception?>? BeforeMove { get; init; }

    public Func<string, string, Exception?>? BeforeMoveWithoutOverwrite { get; init; }

    public Func<string, string, Exception?>? BeforeMoveDirectory { get; init; }

    public Func<string, Exception?>? BeforeReadAllText { get; init; }

    public Func<string, Exception?>? BeforeWriteAllText { get; init; }

    public Func<string, Exception?>? BeforeDeleteFile { get; init; }

    public Func<string, bool, Exception?>? BeforeDeleteDirectory { get; init; }

    public bool FileExists(string path) => _inner.FileExists(path);

    public bool DirectoryExists(string path) => _inner.DirectoryExists(path);

    public string ReadAllText(string path)
    {
        Throw(BeforeReadAllText?.Invoke(path));
        return _inner.ReadAllText(path);
    }

    public string ReadAllText(string path, Encoding encoding)
    {
        Throw(BeforeReadAllText?.Invoke(path));
        return _inner.ReadAllText(path, encoding);
    }

    public long GetFileLength(string path) => _inner.GetFileLength(path);

    public void WriteAllText(string path, string contents)
    {
        Throw(BeforeWriteAllText?.Invoke(path));
        _inner.WriteAllText(path, contents);
    }

    public void WriteAllText(string path, string contents, Encoding encoding)
    {
        Throw(BeforeWriteAllText?.Invoke(path));
        _inner.WriteAllText(path, contents, encoding);
    }

    public void AppendAllText(string path, string contents, Encoding encoding) =>
        _inner.AppendAllText(path, contents, encoding);

    public byte[] ReadAllBytes(string path) => _inner.ReadAllBytes(path);

    public byte[] ReadAllBytesShared(string path) => _inner.ReadAllBytesShared(path);

    public void WriteAllBytes(string path, byte[] content) => _inner.WriteAllBytes(path, content);

    public void Move(string source, string destination)
    {
        Throw(BeforeMove?.Invoke(source, destination));
        _inner.Move(source, destination);
    }

    public void MoveWithoutOverwrite(string source, string destination)
    {
        Throw(BeforeMoveWithoutOverwrite?.Invoke(source, destination));
        _inner.MoveWithoutOverwrite(source, destination);
    }

    public void MoveDirectory(string source, string destination)
    {
        Throw(BeforeMoveDirectory?.Invoke(source, destination));
        _inner.MoveDirectory(source, destination);
    }

    public void DeleteFile(string path)
    {
        Throw(BeforeDeleteFile?.Invoke(path));
        _inner.DeleteFile(path);
    }

    public void DeleteDirectory(string path, bool recursive)
    {
        Throw(BeforeDeleteDirectory?.Invoke(path, recursive));
        _inner.DeleteDirectory(path, recursive);
    }

    public void CreateDirectory(string path) => _inner.CreateDirectory(path);

    public string NewTemporaryPath(string prefix, string extension) =>
        _inner.NewTemporaryPath(prefix, extension);

    public IReadOnlyList<string> GetFileSystemEntries(string path) =>
        _inner.GetFileSystemEntries(path);

    public void CreatePrivateDirectory(string path) => _inner.CreatePrivateDirectory(path);

    public Stream OpenExclusive(string path) => _inner.OpenExclusive(path);

    public int ProcessId => _inner.ProcessId;

    public string NewLine => _inner.NewLine;

    public string HomeDirectory => _inner.HomeDirectory;

    private static void Throw(Exception? exception)
    {
        if (exception is not null)
        {
            throw exception;
        }
    }
}

internal sealed class ScriptedStagedBoardValidator : IBackupStagedBoardValidator
{
    private int _calls;

    public Func<int, string, BackupImportPlan, Exception?>? Failure { get; init; }

    public void Validate(string stagingRoot, BackupImportPlan plan)
    {
        _calls++;
        Exception? exception = Failure?.Invoke(_calls, stagingRoot, plan);
        if (exception is not null)
        {
            throw exception;
        }
    }
}
