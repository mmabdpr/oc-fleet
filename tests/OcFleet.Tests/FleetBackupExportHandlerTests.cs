using System.Reflection;
using OcFleet.Core;

namespace OcFleet.Tests;

/// <summary>
/// Collaboration coverage for the read-only export query. The handler is driven
/// through narrow recording ports so these tests prove it calls every read port
/// once, never reaches a write port, and never writes an archive when planning
/// fails. The constructor guardrail pins the query boundary.
/// </summary>
public sealed class FleetBackupExportHandlerTests
{
    // Test kind: collaboration test.
    [Fact]
    public void ExecuteReadsAllPortsAndBuildsASortedPlan()
    {
        // Arrange
        var source = new RecordingBackupSource
        {
            Entries =
            [
                new BackupArchiveEntry("rules.json", "rules"u8.ToArray()),
                new BackupArchiveEntry("RULES.md", "# Rules"u8.ToArray()),
            ],
        };
        var snapshots = new RecordingSnapshotPort { Bytes = "snapshot"u8.ToArray() };
        var attachments = new RecordingAttachmentReader
        {
            Entries = [new BackupArchiveEntry("attachments/T-0001/A-abc123", "file"u8.ToArray())],
        };
        var handler = new ExportFleetHandler(source, snapshots, attachments);
        var query = new ExportFleetQuery { Root = "/repo" };

        // Act
        ExportFleetPlan plan = handler.Execute(query);

        // Assert
        Assert.Equal([("/repo", false)], source.Calls);
        Assert.Equal(["/repo"], snapshots.Calls);
        Assert.Equal(["/repo"], attachments.Calls.Select(call => call.Root));
        Assert.Equal(snapshots.Bytes, Assert.Single(attachments.Calls).Snapshot);
        Assert.Equal(
            ["RULES.md", "attachments/T-0001/A-abc123", "board.sqlite3", "rules.json"],
            plan.Entries.Select(entry => entry.Path));
        Assert.Equal(FleetBackupFormat.Schema, plan.Manifest.Schema);
        Assert.Equal(FleetBackupFormat.Format, plan.Manifest.Format);
        Assert.False(plan.Manifest.IncludesConfig);
        Assert.Empty(plan.Manifest.Warnings);
    }

    // Test kind: collaboration test.
    [Fact]
    public void ExecuteAddsTheConfigWarningOnlyWhenConfigIsExplicitlyRequested()
    {
        // Arrange
        var source = new RecordingBackupSource
        {
            Entries =
            [
                new BackupArchiveEntry("rules.json", "rules"u8.ToArray()),
                new BackupArchiveEntry("config.json", "{}"u8.ToArray()),
            ],
        };
        var handler = new ExportFleetHandler(
            source,
            new RecordingSnapshotPort(),
            new RecordingAttachmentReader());
        var query = new ExportFleetQuery { Root = "/repo", IncludeConfig = true };

        // Act
        ExportFleetPlan plan = handler.Execute(query);

        // Assert
        Assert.Equal([("/repo", true)], source.Calls);
        Assert.True(plan.Manifest.IncludesConfig);
        Assert.Equal([FleetBackupFormat.ConfigWarning], plan.Manifest.Warnings);
        Assert.Contains(plan.Manifest.Entries, entry => entry.Path == "config.json");
    }

    // Test kind: collaboration test.
    [Fact]
    public void ExecuteRejectsAConfigEntryWithoutAnExplicitRequest()
    {
        // Arrange
        var source = new RecordingBackupSource
        {
            Entries = [new BackupArchiveEntry("config.json", "{}"u8.ToArray())],
        };
        var handler = new ExportFleetHandler(
            source,
            new RecordingSnapshotPort(),
            new RecordingAttachmentReader());
        var query = new ExportFleetQuery { Root = "/repo" };

        // Act
        FleetException error = Assert.Throws<FleetException>(() => handler.Execute(query));

        // Assert
        Assert.Equal("invalid_backup_entry", error.Code);
    }

    // Test kind: collaboration test.
    [Fact]
    public void ExecuteRejectsABlankRootBeforeCallingReadPorts()
    {
        // Arrange
        var source = new RecordingBackupSource();
        var snapshots = new RecordingSnapshotPort();
        var attachments = new RecordingAttachmentReader();
        var handler = new ExportFleetHandler(source, snapshots, attachments);
        var query = new ExportFleetQuery { Root = "  " };

        // Act
        FleetException error = Assert.Throws<FleetException>(() => handler.Execute(query));

        // Assert
        Assert.Equal("invalid_params", error.Code);
        Assert.Empty(source.Calls);
        Assert.Empty(snapshots.Calls);
        Assert.Empty(attachments.Calls);
    }

    // Test kind: state-based unit test pinning the query boundary.
    [Fact]
    public void HandlerDependsOnlyOnReadPorts()
    {
        // Arrange
        ConstructorInfo constructor = Assert.Single(typeof(ExportFleetHandler).GetConstructors());

        // Act
        Type[] dependencies = constructor.GetParameters().Select(parameter => parameter.ParameterType).ToArray();

        // Assert
        Assert.Equal(
            [typeof(IBackupSource), typeof(IBoardSnapshotPort), typeof(IBackupAttachmentReader)],
            dependencies);
        Assert.DoesNotContain(dependencies, dependency => dependency.Name.Contains("Write", StringComparison.Ordinal));
        Assert.DoesNotContain(dependencies, dependency => dependency.Name.Contains("Command", StringComparison.Ordinal));
    }

    // Test kind: collaboration test.
    [Fact]
    public void HandlerDoesNotMutateSourceState()
    {
        // Arrange
        var source = new RecordingBackupSource
        {
            Entries = [new BackupArchiveEntry("rules.json", "rules"u8.ToArray())],
            State = new Dictionary<string, string>(StringComparer.Ordinal) { ["rules"] = "rules" },
        };
        var snapshots = new RecordingSnapshotPort();
        var attachments = new RecordingAttachmentReader();
        var handler = new ExportFleetHandler(source, snapshots, attachments);
        var query = new ExportFleetQuery { Root = "/repo" };

        // Act
        _ = handler.Execute(query);

        // Assert
        Assert.Equal("rules", Assert.Single(source.State).Value);
        Assert.Equal([("/repo", false)], source.Calls);
        Assert.Equal(["/repo"], snapshots.Calls);
        Assert.Equal(["/repo"], attachments.Calls.Select(call => call.Root));
        Assert.Equal(snapshots.Bytes, Assert.Single(attachments.Calls).Snapshot);
    }

    // Test kind: collaboration test.
    [Fact]
    public void ExecuteRejectsABlankArchiveBeforeRunningTheHandler()
    {
        // Arrange
        var source = new RecordingBackupSource();
        var snapshots = new RecordingSnapshotPort();
        var attachments = new RecordingAttachmentReader();
        var handler = new ExportFleetHandler(source, snapshots, attachments);
        var writer = new RecordingArchiveWriter();
        var query = new ExportFleetQuery { Root = "/repo" };

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => FleetBackupExport.Execute("  ", query, handler, writer));

        // Assert
        Assert.Equal("invalid_params", error.Code);
        Assert.Empty(source.Calls);
        Assert.Empty(snapshots.Calls);
        Assert.Empty(attachments.Calls);
        Assert.Empty(writer.Calls);
    }

    // Test kind: collaboration test.
    [Fact]
    public void ExecuteDelegatesThePlanToTheWriterAndReturnsTheManifestSummary()
    {
        // Arrange
        var source = new RecordingBackupSource
        {
            Entries =
            [
                new BackupArchiveEntry("rules.json", "rules"u8.ToArray()),
                new BackupArchiveEntry("config.json", "{}"u8.ToArray()),
            ],
        };
        var handler = new ExportFleetHandler(
            source,
            new RecordingSnapshotPort(),
            new RecordingAttachmentReader());
        var writer = new RecordingArchiveWriter();
        var query = new ExportFleetQuery { Root = "/repo", IncludeConfig = true };

        // Act
        ExportFleetResult result = FleetBackupExport.Execute("/exports/fleet.zip", query, handler, writer);

        // Assert
        (string Destination, ExportFleetPlan Plan) call = Assert.Single(writer.Calls);
        Assert.Equal("/exports/fleet.zip", call.Destination);
        Assert.Equal(result.Entries, call.Plan.Manifest.Entries);
        Assert.Equal("/exports/fleet.zip", result.Archive);
        Assert.Equal(FleetBackupFormat.Schema, result.Schema);
        Assert.Equal(FleetBackupFormat.Format, result.Format);
        Assert.True(result.IncludesConfig);
        Assert.Equal([FleetBackupFormat.ConfigWarning], result.Warnings);
        Assert.Equal(3, result.Entries.Count);
    }

    // Test kind: collaboration test.
    [Fact]
    public void ExecuteDoesNotWriteAnArchiveWhenReadPortsFail()
    {
        // Arrange
        var attachments = new RecordingAttachmentReader
        {
            Failure = new FleetException("attachment bytes are missing", "attachment_integrity"),
        };
        var handler = new ExportFleetHandler(
            new RecordingBackupSource(),
            new RecordingSnapshotPort(),
            attachments);
        var writer = new RecordingArchiveWriter();
        var query = new ExportFleetQuery { Root = "/repo" };

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => FleetBackupExport.Execute("/exports/fleet.zip", query, handler, writer));

        // Assert
        Assert.Equal("attachment_integrity", error.Code);
        Assert.Empty(writer.Calls);
    }

    private sealed class RecordingBackupSource : IBackupSource
    {
        public List<(string Root, bool IncludeConfig)> Calls { get; } = [];

        public IReadOnlyList<BackupArchiveEntry> Entries { get; init; } = [];

        public Dictionary<string, string> State { get; init; } = [with(StringComparer.Ordinal)];

        public IReadOnlyList<BackupArchiveEntry> ReadDurableState(string root, bool includeConfig)
        {
            Calls.Add((root, includeConfig));
            return Entries;
        }
    }

    private sealed class RecordingSnapshotPort : IBoardSnapshotPort
    {
        public List<string> Calls { get; } = [];

        public byte[] Bytes { get; init; } = "snapshot"u8.ToArray();

        public byte[] Capture(string root)
        {
            Calls.Add(root);
            return Bytes;
        }
    }

    private sealed class RecordingAttachmentReader : IBackupAttachmentReader
    {
        public List<(string Root, byte[] Snapshot)> Calls { get; } = [];

        public IReadOnlyList<BackupArchiveEntry> Entries { get; init; } = [];

        public FleetException? Failure { get; init; }

        public IReadOnlyList<BackupArchiveEntry> ReadAll(string root, byte[] snapshot)
        {
            Calls.Add((root, snapshot));
            if (Failure is not null)
            {
                throw Failure;
            }

            return Entries;
        }
    }

    private sealed class RecordingArchiveWriter : IBackupArchiveWriter
    {
        public List<(string Destination, ExportFleetPlan Plan)> Calls { get; } = [];

        public void Write(string destination, ExportFleetPlan plan) =>
            Calls.Add((destination, plan));
    }
}
