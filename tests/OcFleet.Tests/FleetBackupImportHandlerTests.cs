using System.Reflection;
using OcFleet.Core;

namespace OcFleet.Tests;

/// <summary>
/// Collaboration coverage for the import command. The handler is driven through
/// narrow recording ports so call order, lock release, staging cleanup, and the
/// no-target-writes-before-validation guardrail are explicit.
/// </summary>
public sealed class FleetBackupImportHandlerTests
{
    // Test kind: collaboration test.
    [Fact]
    public void ExecuteRunsTheImportPipelineInOrderAndReleasesTheLock()
    {
        // Arrange
        var log = new List<string>();
        var reader = new RecordingArchiveReader(log, ValidContents());
        var target = new RecordingImportTarget(log);
        var lockPort = new RecordingBackupLock(log);
        var staged = new RecordingStagedBoardValidator(log);
        var handler = new ImportFleetHandler(
            reader,
            new BackupArchiveValidator(),
            staged,
            target,
            lockPort);
        var query = new ImportFleetQuery { Root = "/repo" };

        // Act
        ImportFleetResult result = handler.Execute("/exports/fleet.zip", query);

        // Assert
        Assert.Equal(
            ["acquire", "inspect", "read", "extract", "validate_staged", "apply", "cleanup", "release"],
            log);
        Assert.Equal("/repo", Assert.Single(lockPort.Acquired));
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
        Assert.Equal(["rules.json", "board.sqlite3"], result.Entries.Select(entry => entry.Path));
    }

    // Test kind: collaboration test. Guardrail for the CQRS
    // declaration: validation failure performs zero target writes through the
    // write port and leaves the target bytes untouched.
    [Fact]
    public void FailedValidationLeavesTheTargetUntouchedThroughTheWritePort()
    {
        // Arrange
        var log = new List<string>();
        BackupArchiveContents invalid = ValidContents();
        BackupArchiveEntry original = invalid.Entries[0];
        BackupArchiveEntry[] invalidEntries = invalid.Entries.ToArray();
        invalidEntries[0] = new BackupArchiveEntry(
            original.Path,
            original.Content.Concat([(byte)'x']).ToArray());
        invalid = invalid with { Entries = invalidEntries };
        var reader = new RecordingArchiveReader(log, invalid);
        var target = new RecordingImportTarget(log);
        target.Bytes["rules"] = "original";
        var lockPort = new RecordingBackupLock(log);
        var handler = new ImportFleetHandler(
            reader,
            new BackupArchiveValidator(),
            new RecordingStagedBoardValidator(log),
            target,
            lockPort);

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => handler.Execute("/exports/fleet.zip", new ImportFleetQuery { Root = "/repo" }));

        // Assert
        Assert.Equal("backup_size_mismatch", error.Code);
        Assert.Equal(["acquire", "inspect", "read", "cleanup", "release"], log);
        Assert.Empty(target.Applied);
        Assert.Equal("original", Assert.Single(target.Bytes).Value);
        Assert.Equal([FleetRoot.BackupStagingPath("/repo")], reader.CleanupCalls);
        Assert.Equal(1, lockPort.Released);
    }

    // Test kind: collaboration test.
    [Fact]
    public void StagedBoardValidationFailureNeverAppliesAndCleansStaging()
    {
        // Arrange
        var log = new List<string>();
        var reader = new RecordingArchiveReader(log, ValidContents());
        var target = new RecordingImportTarget(log);
        var staged = new RecordingStagedBoardValidator(log)
        {
            Failure = new FleetException("board invalid", "invalid_backup_board"),
        };
        var lockPort = new RecordingBackupLock(log);
        var handler = new ImportFleetHandler(reader, new BackupArchiveValidator(), staged, target, lockPort);

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => handler.Execute("/exports/fleet.zip", new ImportFleetQuery { Root = "/repo" }));

        // Assert
        Assert.Equal("invalid_backup_board", error.Code);
        Assert.Equal(
            ["acquire", "inspect", "read", "extract", "validate_staged", "cleanup", "release"],
            log);
        Assert.Empty(target.Applied);
        Assert.Equal([FleetRoot.BackupStagingPath("/repo")], reader.CleanupCalls);
        Assert.Equal(1, lockPort.Released);
    }

    // Test kind: collaboration test.
    [Fact]
    public void ReadFailureCleansStagingAndReleasesTheLock()
    {
        // Arrange
        var log = new List<string>();
        var reader = new RecordingArchiveReader(log, ValidContents())
        {
            ReadFailure = new FleetException("archive unreadable", "backup_read_failed"),
        };
        var target = new RecordingImportTarget(log);
        var lockPort = new RecordingBackupLock(log);
        var handler = new ImportFleetHandler(
            reader,
            new BackupArchiveValidator(),
            new RecordingStagedBoardValidator(log),
            target,
            lockPort);

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => handler.Execute("/exports/fleet.zip", new ImportFleetQuery { Root = "/repo" }));

        // Assert
        Assert.Equal("backup_read_failed", error.Code);
        Assert.Equal(["acquire", "inspect", "read", "cleanup", "release"], log);
        Assert.Empty(target.Applied);
        Assert.Equal(1, lockPort.Released);
    }

    // Test kind: collaboration test.
    [Fact]
    public void ExtractFailureCleansStagingAndNeverApplies()
    {
        // Arrange
        var log = new List<string>();
        var reader = new RecordingArchiveReader(log, ValidContents())
        {
            ExtractFailure = new FleetException("cannot extract", "backup_extract_failed"),
        };
        var target = new RecordingImportTarget(log);
        var lockPort = new RecordingBackupLock(log);
        var handler = new ImportFleetHandler(
            reader,
            new BackupArchiveValidator(),
            new RecordingStagedBoardValidator(log),
            target,
            lockPort);

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => handler.Execute("/exports/fleet.zip", new ImportFleetQuery { Root = "/repo" }));

        // Assert
        Assert.Equal("backup_extract_failed", error.Code);
        Assert.Equal(["acquire", "inspect", "read", "extract", "cleanup", "release"], log);
        Assert.Empty(target.Applied);
        Assert.Equal(1, lockPort.Released);
    }

    // Test kind: collaboration test.
    [Fact]
    public void ApplyFailureStillCleansStagingAndReleasesTheLock()
    {
        // Arrange
        var log = new List<string>();
        var reader = new RecordingArchiveReader(log, ValidContents());
        var target = new RecordingImportTarget(log)
        {
            ApplyFailure = new FleetException("cannot apply", "backup_import_failed"),
        };
        var lockPort = new RecordingBackupLock(log);
        var handler = new ImportFleetHandler(
            reader,
            new BackupArchiveValidator(),
            new RecordingStagedBoardValidator(log),
            target,
            lockPort);

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => handler.Execute("/exports/fleet.zip", new ImportFleetQuery { Root = "/repo" }));

        // Assert
        Assert.Equal("backup_import_failed", error.Code);
        Assert.Equal(
            ["acquire", "inspect", "read", "extract", "validate_staged", "apply", "cleanup", "release"],
            log);
        Assert.Equal([FleetRoot.BackupStagingPath("/repo")], reader.CleanupCalls);
        Assert.Equal(1, lockPort.Released);
    }

    // Test kind: collaboration test.
    [Fact]
    public void CleanupFailureAfterSuccessfulApplyStillReturnsTheResult()
    {
        // Arrange
        var log = new List<string>();
        var reader = new RecordingArchiveReader(log, ValidContents())
        {
            CleanupFailure = new IOException("injected cleanup failure"),
        };
        var target = new RecordingImportTarget(log);
        var lockPort = new RecordingBackupLock(log);
        var handler = new ImportFleetHandler(
            reader,
            new BackupArchiveValidator(),
            new RecordingStagedBoardValidator(log),
            target,
            lockPort);

        // Act
        ImportFleetResult result = handler.Execute("/exports/fleet.zip", new ImportFleetQuery { Root = "/repo" });

        // Assert
        Assert.Equal("/exports/fleet.zip", result.Archive);
        Assert.Equal(
            ["acquire", "inspect", "read", "extract", "validate_staged", "apply", "cleanup", "release"],
            log);
        Assert.Single(target.Applied);
        Assert.Equal(1, lockPort.Released);
    }

    // Test kind: collaboration test.
    [Fact]
    public void CleanupFailureDoesNotMaskTheApplyFailure()
    {
        // Arrange
        var log = new List<string>();
        var reader = new RecordingArchiveReader(log, ValidContents())
        {
            CleanupFailure = new IOException("injected cleanup failure"),
        };
        var target = new RecordingImportTarget(log)
        {
            ApplyFailure = new FleetException("cannot apply", "backup_import_failed"),
        };
        var lockPort = new RecordingBackupLock(log);
        var handler = new ImportFleetHandler(
            reader,
            new BackupArchiveValidator(),
            new RecordingStagedBoardValidator(log),
            target,
            lockPort);

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => handler.Execute("/exports/fleet.zip", new ImportFleetQuery { Root = "/repo" }));

        // Assert
        Assert.Equal("backup_import_failed", error.Code);
        Assert.Equal(
            ["acquire", "inspect", "read", "extract", "validate_staged", "apply", "cleanup", "release"],
            log);
        Assert.Equal(1, lockPort.Released);
    }

    // Test kind: collaboration test.
    [Fact]
    public void NonEmptyTargetIsRefusedBeforeReadingTheArchive()
    {
        // Arrange
        var log = new List<string>();
        var reader = new RecordingArchiveReader(log, ValidContents());
        var target = new RecordingImportTarget(log)
        {
            State = new BackupImportTargetState { BoardExists = true },
        };
        var lockPort = new RecordingBackupLock(log);
        var handler = new ImportFleetHandler(
            reader,
            new BackupArchiveValidator(),
            new RecordingStagedBoardValidator(log),
            target,
            lockPort);

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => handler.Execute("/exports/fleet.zip", new ImportFleetQuery { Root = "/repo" }));

        // Assert
        Assert.Equal("target_not_empty", error.Code);
        Assert.Equal(["acquire", "inspect", "release"], log);
        Assert.Empty(reader.Reads);
        Assert.Empty(reader.CleanupCalls);
        Assert.Empty(target.Applied);
        Assert.Equal(1, lockPort.Released);
    }

    // Test kind: collaboration test.
    [Fact]
    public void ExecuteRejectsABlankRootBeforeAcquiringTheLock()
    {
        // Arrange
        var log = new List<string>();
        var reader = new RecordingArchiveReader(log, ValidContents());
        var target = new RecordingImportTarget(log);
        var lockPort = new RecordingBackupLock(log);
        var handler = new ImportFleetHandler(
            reader,
            new BackupArchiveValidator(),
            new RecordingStagedBoardValidator(log),
            target,
            lockPort);

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => handler.Execute("/exports/fleet.zip", new ImportFleetQuery { Root = "  " }));

        // Assert
        Assert.Equal("invalid_params", error.Code);
        Assert.Empty(log);
        Assert.Empty(target.Applied);
    }

    // Test kind: collaboration test.
    [Fact]
    public void WrapperRejectsABlankArchiveBeforeRunningTheHandler()
    {
        // Arrange
        var log = new List<string>();
        var reader = new RecordingArchiveReader(log, ValidContents());
        var target = new RecordingImportTarget(log);
        var lockPort = new RecordingBackupLock(log);
        var handler = new ImportFleetHandler(
            reader,
            new BackupArchiveValidator(),
            new RecordingStagedBoardValidator(log),
            target,
            lockPort);

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => FleetBackupImport.Execute("  ", new ImportFleetQuery { Root = "/repo" }, handler));

        // Assert
        Assert.Equal("invalid_params", error.Code);
        Assert.Empty(log);
        Assert.Empty(target.Applied);
    }

    // Test kind: state-based unit test pinning the command boundary.
    [Fact]
    public void CommandHandlerDependsOnWritePortsAndReadOnlyCollaborators()
    {
        // Arrange
        ConstructorInfo constructor = typeof(ImportFleetHandler).GetConstructors().Single();

        // Act
        Type[] dependencies = constructor.GetParameters().Select(parameter => parameter.ParameterType).ToArray();

        // Assert
        Assert.Equal(
            [
                typeof(IBackupArchiveReader),
                typeof(BackupArchiveValidator),
                typeof(IBackupStagedBoardValidator),
                typeof(IBoardImportTarget),
                typeof(IBackupLock),
            ],
            dependencies);
        Assert.Contains(typeof(IBoardImportTarget), dependencies);
        Assert.Contains(typeof(IBackupLock), dependencies);
        Assert.DoesNotContain(dependencies, dependency => dependency == typeof(SqliteBoardImportTarget));
    }

    private static BackupArchiveContents ValidContents()
    {
        BackupArchiveEntry[] entries =
        [
            new("rules.json", "rules"u8.ToArray()),
            new("board.sqlite3", "board"u8.ToArray()),
        ];
        var manifest = new BackupManifest
        {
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
            ManifestBytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(manifest, FleetJson.Options),
            Entries = entries,
        };
    }

    private sealed class RecordingArchiveReader(List<string> log, BackupArchiveContents contents) : IBackupArchiveReader
    {
        public List<string> Reads { get; } = [];

        public List<string> ExtractStaging { get; } = [];

        public List<string> CleanupCalls { get; } = [];

        public FleetException? ReadFailure { get; init; }

        public FleetException? ExtractFailure { get; init; }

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
            log.Add("extract");
            ExtractStaging.Add(stagingRoot);
            if (ExtractFailure is not null)
            {
                throw ExtractFailure;
            }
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

    private sealed class RecordingStagedBoardValidator(List<string> log) : IBackupStagedBoardValidator
    {
        public List<string> StagingRoots { get; } = [];

        public FleetException? Failure { get; init; }

        public void Validate(string stagingRoot, BackupImportPlan plan)
        {
            log.Add("validate_staged");
            StagingRoots.Add(stagingRoot);
            if (Failure is not null)
            {
                throw Failure;
            }
        }
    }

    private sealed class RecordingImportTarget(List<string> log) : IBoardImportTarget
    {
        public BackupImportTargetState State { get; init; } = new();

        public Dictionary<string, string> Bytes { get; } = [with(StringComparer.Ordinal)];

        public List<(string Root, string StagingRoot, BackupImportPlan Plan)> Applied { get; } = [];

        public FleetException? ApplyFailure { get; init; }

        public BackupImportTargetState Inspect(string root)
        {
            log.Add("inspect");
            return State;
        }

        public void Apply(string root, string stagingRoot, BackupImportPlan plan)
        {
            log.Add("apply");
            Applied.Add((root, stagingRoot, plan));
            if (ApplyFailure is not null)
            {
                throw ApplyFailure;
            }
        }
    }

    private sealed class RecordingBackupLock(List<string> log) : IBackupLock
    {
        public List<string> Acquired { get; } = [];

        public int Released { get; private set; }

        public IDisposable Acquire(string root)
        {
            log.Add("acquire");
            Acquired.Add(root);
            return new Release(log, () => Released++);
        }

        private sealed class Release(List<string> log, Action onDispose) : IDisposable
        {
            private bool _disposed;

            public void Dispose()
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                log.Add("release");
                onDispose();
            }
        }

    }
}
