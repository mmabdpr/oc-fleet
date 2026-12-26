using System.Text.Json;
using OcFleet.Core;

namespace OcFleet.Tests;

/// <summary>
/// Collaboration coverage for the replace restore command. The handler is
/// driven through recording ports so lock scope, recovery-before-guard order,
/// cleanup, and failure propagation are explicit.
/// </summary>
public sealed class FleetBackupRestoreHandlerTests
{
    // Test kind: collaboration test.
    [Fact]
    public void ExecuteRunsReplacePipelineInOrderAndReleasesLock()
    {
        // Arrange
        var log = new List<string>();
        var reader = new RecordingRestoreArchiveReader(log, ValidContents());
        var target = new RecordingReplaceTarget(log)
        {
            State = new BackupImportTargetState { BoardExists = true, DurableStateExists = true },
        };
        var lockPort = new RecordingRestoreLock(log);
        var staged = new RecordingRestoreStagedBoardValidator(log);
        var handler = new RestoreFleetHandler(reader, new BackupArchiveValidator(), staged, target, lockPort);
        var query = new RestoreFleetQuery { Root = "/repo", Replace = true };

        // Act
        ImportFleetResult result = handler.Execute("/exports/fleet.zip", query);

        // Assert
        Assert.Equal(
            ["acquire", "recover", "inspect", "read", "extract", "validate_staged", "apply_replace", "cleanup", "release"],
            log);
        Assert.Equal("/repo", Assert.Single(lockPort.Acquired));
        Assert.Equal(1, lockPort.Released);
        Assert.Equal(["/repo"], target.Recovered);
        Assert.Equal(["/repo"], target.Inspected);
        Assert.Equal(["read:/exports/fleet.zip"], reader.Reads);
        Assert.Equal(FleetRoot.BackupStagingPath("/repo"), reader.ExtractStaging[0]);
        Assert.Equal(FleetRoot.BackupStagingPath("/repo"), staged.StagingRoots[0]);
        (string Root, string StagingRoot, BackupImportPlan Plan) apply = Assert.Single(target.Applied);
        Assert.Equal("/repo", apply.Root);
        Assert.Equal(FleetRoot.BackupStagingPath("/repo"), apply.StagingRoot);
        Assert.Equal(["board.sqlite3", "rules.json"], apply.Plan.Entries.Select(entry => entry.Path));
        Assert.Equal([FleetRoot.BackupStagingPath("/repo")], reader.CleanupCalls);
        Assert.Equal("/exports/fleet.zip", result.Archive);
        Assert.Equal(FleetBackupFormat.Schema, result.Schema);
        Assert.Equal(FleetBackupFormat.Format, result.Format);
        Assert.False(result.IncludesConfig);
        Assert.Empty(result.Warnings);
        Assert.Equal(["board.sqlite3", "rules.json"], result.Entries.Select(entry => entry.Path));
    }

    // Test kind: collaboration test.
    [Fact]
    public void NonEmptyTargetWithoutReplaceIsRejectedBeforeReadingArchive()
    {
        // Arrange
        var log = new List<string>();
        var reader = new RecordingRestoreArchiveReader(log, ValidContents());
        var target = new RecordingReplaceTarget(log)
        {
            State = new BackupImportTargetState { BoardExists = true },
        };
        var lockPort = new RecordingRestoreLock(log);
        var handler = new RestoreFleetHandler(
            reader,
            new BackupArchiveValidator(),
            new RecordingRestoreStagedBoardValidator(log),
            target,
            lockPort);

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => handler.Execute("/exports/fleet.zip", new RestoreFleetQuery { Root = "/repo" }));

        // Assert
        Assert.Equal("target_not_empty", error.Code);
        Assert.Equal(["acquire", "recover", "inspect", "release"], log);
        Assert.Empty(reader.Reads);
        Assert.Empty(target.Applied);
        Assert.Equal(1, lockPort.Released);
    }

    // Test kind: collaboration test.
    [Fact]
    public void EmptyTargetIsAcceptedWithoutReplace()
    {
        // Arrange
        var log = new List<string>();
        var reader = new RecordingRestoreArchiveReader(log, ValidContents());
        var target = new RecordingReplaceTarget(log);
        var lockPort = new RecordingRestoreLock(log);
        var handler = new RestoreFleetHandler(
            reader,
            new BackupArchiveValidator(),
            new RecordingRestoreStagedBoardValidator(log),
            target,
            lockPort);

        // Act
        ImportFleetResult result = handler.Execute(
            "/exports/fleet.zip",
            new RestoreFleetQuery { Root = "/repo", Replace = false });

        // Assert
        Assert.Equal("/exports/fleet.zip", result.Archive);
        Assert.Equal(["acquire", "recover", "inspect", "read", "extract", "validate_staged", "apply_replace", "cleanup", "release"], log);
    }

    // Test kind: collaboration test.
    [Fact]
    public void BlankRootIsRejectedBeforeAcquiringTheLock()
    {
        // Arrange
        var log = new List<string>();
        var reader = new RecordingRestoreArchiveReader(log, ValidContents());
        var target = new RecordingReplaceTarget(log);
        var lockPort = new RecordingRestoreLock(log);
        var handler = new RestoreFleetHandler(
            reader,
            new BackupArchiveValidator(),
            new RecordingRestoreStagedBoardValidator(log),
            target,
            lockPort);

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => handler.Execute("/exports/fleet.zip", new RestoreFleetQuery { Root = "  ", Replace = true }));

        // Assert
        Assert.Equal("invalid_params", error.Code);
        Assert.Empty(lockPort.Acquired);
        Assert.Empty(reader.Reads);
    }

    // Test kind: collaboration test.
    [Fact]
    public void ReadFailureCleansStagingAndReleasesTheLock()
    {
        // Arrange
        var log = new List<string>();
        var reader = new RecordingRestoreArchiveReader(log, ValidContents())
        {
            ReadFailure = new FleetException("archive unreadable", "backup_read_failed"),
        };
        var target = new RecordingReplaceTarget(log);
        var lockPort = new RecordingRestoreLock(log);
        var handler = new RestoreFleetHandler(
            reader,
            new BackupArchiveValidator(),
            new RecordingRestoreStagedBoardValidator(log),
            target,
            lockPort);

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => handler.Execute("/exports/fleet.zip", new RestoreFleetQuery { Root = "/repo", Replace = true }));

        // Assert
        Assert.Equal("backup_read_failed", error.Code);
        Assert.Equal(["acquire", "recover", "inspect", "read", "cleanup", "release"], log);
        Assert.Empty(target.Applied);
        Assert.Equal(1, lockPort.Released);
    }

    // Test kind: collaboration test.
    [Fact]
    public void StagedValidationFailureNeverAppliesAndCleansStaging()
    {
        // Arrange
        var log = new List<string>();
        var reader = new RecordingRestoreArchiveReader(log, ValidContents());
        var target = new RecordingReplaceTarget(log);
        var staged = new RecordingRestoreStagedBoardValidator(log)
        {
            Failure = new FleetException("board invalid", "invalid_backup_board"),
        };
        var lockPort = new RecordingRestoreLock(log);
        var handler = new RestoreFleetHandler(reader, new BackupArchiveValidator(), staged, target, lockPort);

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => handler.Execute("/exports/fleet.zip", new RestoreFleetQuery { Root = "/repo", Replace = true }));

        // Assert
        Assert.Equal("invalid_backup_board", error.Code);
        Assert.Equal(
            ["acquire", "recover", "inspect", "read", "extract", "validate_staged", "cleanup", "release"],
            log);
        Assert.Empty(target.Applied);
        Assert.Equal([FleetRoot.BackupStagingPath("/repo")], reader.CleanupCalls);
        Assert.Equal(1, lockPort.Released);
    }

    // Test kind: collaboration test.
    [Fact]
    public void ApplyFailureStillCleansStagingAndReleasesTheLock()
    {
        // Arrange
        var log = new List<string>();
        var reader = new RecordingRestoreArchiveReader(log, ValidContents());
        var target = new RecordingReplaceTarget(log)
        {
            ApplyFailure = new FleetException("cannot replace", "restore_failed"),
        };
        var lockPort = new RecordingRestoreLock(log);
        var handler = new RestoreFleetHandler(
            reader,
            new BackupArchiveValidator(),
            new RecordingRestoreStagedBoardValidator(log),
            target,
            lockPort);

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => handler.Execute("/exports/fleet.zip", new RestoreFleetQuery { Root = "/repo", Replace = true }));

        // Assert
        Assert.Equal("restore_failed", error.Code);
        Assert.Equal(
            ["acquire", "recover", "inspect", "read", "extract", "validate_staged", "apply_replace", "cleanup", "release"],
            log);
        Assert.Equal([FleetRoot.BackupStagingPath("/repo")], reader.CleanupCalls);
        Assert.Equal(1, lockPort.Released);
    }

    // Test kind: collaboration test.
    [Fact]
    public void CleanupFailureAfterSuccessfulReplaceStillReturnsTheResult()
    {
        // Arrange
        var log = new List<string>();
        var reader = new RecordingRestoreArchiveReader(log, ValidContents())
        {
            CleanupFailure = new IOException("injected cleanup failure"),
        };
        var target = new RecordingReplaceTarget(log);
        var lockPort = new RecordingRestoreLock(log);
        var handler = new RestoreFleetHandler(
            reader,
            new BackupArchiveValidator(),
            new RecordingRestoreStagedBoardValidator(log),
            target,
            lockPort);

        // Act
        ImportFleetResult result = handler.Execute("/exports/fleet.zip", new RestoreFleetQuery { Root = "/repo", Replace = true });

        // Assert
        Assert.Equal("/exports/fleet.zip", result.Archive);
        Assert.Equal(
            ["acquire", "recover", "inspect", "read", "extract", "validate_staged", "apply_replace", "cleanup", "release"],
            log);
        Assert.Equal(1, lockPort.Released);
    }

    // Test kind: collaboration test.
    [Fact]
    public void ExecuteWrapperRejectsBlankArchiveBeforeRunningTheHandler()
    {
        // Arrange
        var log = new List<string>();
        var reader = new RecordingRestoreArchiveReader(log, ValidContents());
        var target = new RecordingReplaceTarget(log);
        var lockPort = new RecordingRestoreLock(log);
        var handler = new RestoreFleetHandler(
            reader,
            new BackupArchiveValidator(),
            new RecordingRestoreStagedBoardValidator(log),
            target,
            lockPort);

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => FleetBackupRestore.Execute("  ", new RestoreFleetQuery { Root = "/repo", Replace = true }, handler));

        // Assert
        Assert.Equal("invalid_params", error.Code);
        Assert.Empty(lockPort.Acquired);
        Assert.Empty(reader.Reads);
    }

    // Test kind: collaboration test.
    [Fact]
    public void ExecuteWrapperDelegatesToTheHandler()
    {
        // Arrange
        var log = new List<string>();
        var reader = new RecordingRestoreArchiveReader(log, ValidContents());
        var target = new RecordingReplaceTarget(log);
        var lockPort = new RecordingRestoreLock(log);
        var handler = new RestoreFleetHandler(
            reader,
            new BackupArchiveValidator(),
            new RecordingRestoreStagedBoardValidator(log),
            target,
            lockPort);

        // Act
        ImportFleetResult result = FleetBackupRestore.Execute(
            "/exports/fleet.zip",
            new RestoreFleetQuery { Root = "/repo", Replace = true },
            handler);

        // Assert
        Assert.Equal("/exports/fleet.zip", result.Archive);
        Assert.Equal(1, lockPort.Released);
    }

    // Test kind: collaboration test for plain import recovery.
    [Fact]
    public void ImportRunsInterruptedRestoreRecoveryUnderTheLockBeforeInspection()
    {
        // Arrange
        var log = new List<string>();
        var reader = new RecordingRestoreArchiveReader(log, ValidContents());
        var target = new RecordingRecoveringImportTarget(log);
        var lockPort = new RecordingRestoreLock(log);
        var handler = new ImportFleetHandler(
            reader,
            new BackupArchiveValidator(),
            new RecordingRestoreStagedBoardValidator(log),
            target,
            lockPort);

        // Act
        ImportFleetResult result = handler.Execute("/exports/fleet.zip", new ImportFleetQuery { Root = "/repo" });

        // Assert
        Assert.Equal(
            ["acquire", "recover", "inspect", "read", "extract", "validate_staged", "apply", "cleanup", "release"],
            log);
        Assert.Equal(["/repo"], target.Recovered);
        Assert.Equal(["/repo"], target.Inspected);
        Assert.Equal("/exports/fleet.zip", result.Archive);
        Assert.Equal(1, lockPort.Released);
    }

    // Test kind: collaboration test for plain import recovery failure.
    [Fact]
    public void ImportRecoveryFailureReleasesTheLockBeforeReadingTheArchive()
    {
        // Arrange
        var log = new List<string>();
        var reader = new RecordingRestoreArchiveReader(log, ValidContents());
        var target = new RecordingRecoveringImportTarget(log)
        {
            RecoverFailure = new FleetException("cannot recover", "restore_failed"),
        };
        var lockPort = new RecordingRestoreLock(log);
        var handler = new ImportFleetHandler(
            reader,
            new BackupArchiveValidator(),
            new RecordingRestoreStagedBoardValidator(log),
            target,
            lockPort);

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => handler.Execute("/exports/fleet.zip", new ImportFleetQuery { Root = "/repo" }));

        // Assert
        Assert.Equal("restore_failed", error.Code);
        Assert.Equal(["acquire", "recover", "release"], log);
        Assert.Empty(target.Inspected);
        Assert.Empty(target.Applied);
        Assert.Empty(reader.Reads);
        Assert.Equal(1, lockPort.Released);
    }

    private static BackupArchiveContents ValidContents()
    {
        BackupArchiveEntry[] entries =
        [
            new("board.sqlite3", "board"u8.ToArray()),
            new("rules.json", "rules"u8.ToArray()),
        ];
        var manifest = new BackupManifest
        {
            Schema = FleetBackupFormat.Schema,
            Format = FleetBackupFormat.Format,
            IncludesConfig = false,
            Warnings = [],
            Entries = entries
                .Select(static entry => new BackupManifestEntry
                {
                    Path = entry.Path,
                    ByteSize = entry.Content.LongLength,
                    Sha256 = AttachmentRules.ComputeSha256(entry.Content),
                })
                .ToArray(),
        };
        return new BackupArchiveContents
        {
            ManifestBytes = JsonSerializer.SerializeToUtf8Bytes(manifest, FleetJson.Options),
            Entries = entries,
        };
    }

    private sealed class RecordingRestoreArchiveReader(
        List<string> log,
        BackupArchiveContents contents) : IBackupArchiveReader
    {
        public List<string> Reads { get; } = [];

        public List<string> ExtractStaging { get; } = [];

        public List<string> CleanupCalls { get; } = [];

        public Exception? ReadFailure { get; init; }

        public Exception? CleanupFailure { get; init; }

        public BackupArchiveContents Read(string archive)
        {
            log.Add("read");
            Reads.Add($"read:{archive}");
            if (ReadFailure is not null)
            {
                throw ReadFailure;
            }

            return contents;
        }

        public void Extract(BackupImportPlan plan, string stagingRoot)
        {
            _ = plan;
            log.Add("extract");
            ExtractStaging.Add(stagingRoot);
        }

        public void CleanupStaging(string stagingRoot)
        {
            log.Add("cleanup");
            CleanupCalls.Add(stagingRoot);
            if (CleanupFailure is not null)
            {
                throw CleanupFailure;
            }
        }
    }

    private sealed class RecordingReplaceTarget(List<string> log) : IBoardReplaceTarget
    {
        public List<string> Recovered { get; } = [];

        public List<string> Inspected { get; } = [];

        public List<(string Root, string StagingRoot, BackupImportPlan Plan)> Applied { get; } = [];

        public BackupImportTargetState State { get; init; } = new();

        public Exception? ApplyFailure { get; init; }

        public BackupImportTargetState Inspect(string root)
        {
            log.Add("inspect");
            Inspected.Add(root);
            return State;
        }

        public void RecoverInterruptedRestore(string root)
        {
            log.Add("recover");
            Recovered.Add(root);
        }

        public void ApplyReplace(string root, string stagingRoot, BackupImportPlan plan)
        {
            log.Add("apply_replace");
            Applied.Add((root, stagingRoot, plan));
            if (ApplyFailure is not null)
            {
                throw ApplyFailure;
            }
        }
    }

    private sealed class RecordingRecoveringImportTarget(List<string> log) : IBoardImportTarget, IBackupRestoreRecovery
    {
        public List<string> Recovered { get; } = [];

        public List<string> Inspected { get; } = [];

        public List<(string Root, string StagingRoot, BackupImportPlan Plan)> Applied { get; } = [];

        public BackupImportTargetState State { get; init; } = new();

        public Exception? RecoverFailure { get; init; }

        public BackupImportTargetState Inspect(string root)
        {
            log.Add("inspect");
            Inspected.Add(root);
            return State;
        }

        public void RecoverInterruptedRestore(string root)
        {
            log.Add("recover");
            Recovered.Add(root);
            if (RecoverFailure is not null)
            {
                throw RecoverFailure;
            }
        }

        public void Apply(string root, string stagingRoot, BackupImportPlan plan)
        {
            log.Add("apply");
            Applied.Add((root, stagingRoot, plan));
        }
    }

    private sealed class RecordingRestoreStagedBoardValidator(List<string> log) : IBackupStagedBoardValidator
    {
        public List<string> StagingRoots { get; } = [];

        public Exception? Failure { get; init; }

        public void Validate(string stagingRoot, BackupImportPlan plan)
        {
            _ = plan;
            log.Add("validate_staged");
            StagingRoots.Add(stagingRoot);
            if (Failure is not null)
            {
                throw Failure;
            }
        }
    }

    private sealed class RecordingRestoreLock(List<string> log) : IBackupLock
    {
        public List<string> Acquired { get; } = [];

        public int Released { get; private set; }

        public IDisposable Acquire(string root)
        {
            log.Add("acquire");
            Acquired.Add(root);
            return new Held(this, log);
        }

        private sealed class Held(RecordingRestoreLock owner, List<string> log) : IDisposable
        {
            public void Dispose()
            {
                owner.Released++;
                log.Add("release");
            }
        }
    }
}
