using System.Text.Json;
using OcFleet.Core;

namespace OcFleet.Tests;

/// <summary>
/// State-based unit coverage for the portable backup contract: path safety,
/// allowlist membership, manifest ordering, sizes, and checksums. These tests
/// exercise pure planning rules without touching the filesystem or a database.
/// </summary>
public sealed class FleetBackupTests
{
    // Boundary kind (R-0003): state-based unit test.
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("/absolute")]
    [InlineData("back\\slash")]
    [InlineData("nul\0byte")]
    [InlineData("empty//segment")]
    [InlineData("trailing/")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("a/./b")]
    [InlineData("a/../b")]
    [InlineData("colon:name")]
    [InlineData("line\nbreak")]
    public void RelativePathRulesRejectUnsafePaths(string? path)
    {
        // Arrange
        // The candidate path is supplied by the theory data.

        // Act
        var valid = BackupPaths.IsValidRelativePath(path);

        // Assert
        Assert.False(valid);
    }

    // Boundary kind (R-0003): state-based unit test.
    [Fact]
    public void RelativePathRulesRejectPathsOverTheMaximumLength()
    {
        // Arrange
        var path = new string('a', BackupPaths.MaxPathLength + 1);

        // Act
        var valid = BackupPaths.IsValidRelativePath(path);

        // Assert
        Assert.False(valid);
    }

    // Boundary kind (R-0003): state-based unit test.
    [Theory]
    [InlineData("boards/state.sqlite3")]
    [InlineData("rules.json")]
    [InlineData("sync/events.jsonl")]
    [InlineData("attachments/T-0001/A-abc123")]
    public void RelativePathRulesAcceptSafePaths(string path)
    {
        // Arrange
        // The safe path is supplied by the theory data.

        // Act
        var valid = BackupPaths.IsValidRelativePath(path);

        // Assert
        Assert.True(valid);
    }

    // Boundary kind (R-0003): state-based unit test.
    [Fact]
    public void RelativePathRulesAcceptTheMaximumLength()
    {
        // Arrange
        var path = new string('a', BackupPaths.MaxPathLength);

        // Act
        var valid = BackupPaths.IsValidRelativePath(path);

        // Assert
        Assert.True(valid);
    }

    // Boundary kind (R-0003): state-based unit test.
    [Theory]
    [InlineData("board.sqlite3", false, true)]
    [InlineData("rules.json", false, true)]
    [InlineData("rules.json", true, true)]
    [InlineData("sync/events.jsonl", false, true)]
    [InlineData("attachments/T-0001/A-abc123", false, true)]
    [InlineData("config.json", false, false)]
    [InlineData("config.json", true, true)]
    [InlineData("other.json", false, false)]
    [InlineData("../rules.json", false, false)]
    [InlineData("attachments/T-0001", false, false)]
    [InlineData("attachments/T-0001/A-abc123/extra", false, false)]
    public void AllowedEntryPathHonorsTheAllowlistAndConfigFlag(string path, bool includeConfig, bool expected)
    {
        // Arrange
        // The path and config flag are supplied by the theory data.

        // Act
        var allowed = BackupPaths.IsAllowedEntryPath(path, includeConfig);

        // Assert
        Assert.Equal(expected, allowed);
    }

    // Boundary kind (R-0003): state-based unit test.
    [Theory]
    [InlineData("rules.json", false)]
    [InlineData("attachments/T-0001", false)]
    [InlineData("attachments/T-0001/A-abc123/extra", false)]
    [InlineData("attachments/../A-abc123", false)]
    [InlineData("attachments/T-0001/..", false)]
    [InlineData("attachments/T-0001/A-abc123", true)]
    public void AttachmentEntryPathRequiresExactlyThreeSafeSegments(string path, bool expected)
    {
        // Arrange
        // The candidate archive path is supplied by the theory data.

        // Act
        var valid = BackupPaths.IsAttachmentEntryPath(path);

        // Assert
        Assert.Equal(expected, valid);
    }

    // Boundary kind (R-0003): state-based unit test.
    [Fact]
    public void AttachmentEntryPathBuildsTheRelativeArchivePath()
    {
        // Arrange
        const string taskId = "T-0001";
        const string attachmentId = "A-abc123";

        // Act
        var path = BackupPaths.AttachmentEntryPath(taskId, attachmentId);

        // Assert
        Assert.Equal("attachments/T-0001/A-abc123", path);
    }

    // Boundary kind (R-0003): state-based unit test.
    [Fact]
    public void PlanBuildsASortedManifestWithSizesAndChecksums()
    {
        // Arrange
        var snapshot = "snapshot"u8.ToArray();
        var rules = "rules"u8.ToArray();
        var attachment = "attachment"u8.ToArray();
        BackupArchiveEntry[] entries =
        [
            new("rules.json", rules),
            new("attachments/T-0001/A-abc123", attachment),
            new("board.sqlite3", snapshot),
        ];

        // Act
        var plan = BackupArchivePlan.Create(entries, includesConfig: false, warnings: []);

        // Assert
        Assert.Equal(
            ["attachments/T-0001/A-abc123", "board.sqlite3", "rules.json"],
            plan.Entries.Select(entry => entry.Path));
        Assert.Equal(FleetBackupFormat.Schema, plan.Manifest.Schema);
        Assert.Equal(FleetBackupFormat.Format, plan.Manifest.Format);
        Assert.False(plan.Manifest.IncludesConfig);
        Assert.Empty(plan.Manifest.Warnings);
        Assert.Collection(
            plan.Manifest.Entries,
            entry =>
            {
                Assert.Equal("attachments/T-0001/A-abc123", entry.Path);
                Assert.Equal(attachment.LongLength, entry.ByteSize);
                Assert.Equal(AttachmentRules.ComputeSha256(attachment), entry.Sha256);
            },
            entry =>
            {
                Assert.Equal("board.sqlite3", entry.Path);
                Assert.Equal(snapshot.LongLength, entry.ByteSize);
                Assert.Equal(AttachmentRules.ComputeSha256(snapshot), entry.Sha256);
            },
            entry =>
            {
                Assert.Equal("rules.json", entry.Path);
                Assert.Equal(rules.LongLength, entry.ByteSize);
                Assert.Equal(AttachmentRules.ComputeSha256(rules), entry.Sha256);
            });
        using var document = JsonDocument.Parse(plan.ManifestBytes);
        Assert.Equal(FleetBackupFormat.Schema, document.RootElement.GetProperty("schema").GetInt32());
        Assert.Equal(FleetBackupFormat.Format, document.RootElement.GetProperty("format").GetString());
        Assert.Equal(3, document.RootElement.GetProperty("entries").GetArrayLength());
    }

    // Boundary kind (R-0003): state-based unit test.
    [Fact]
    public void PlanCarriesTheConfigFlagAndWarning()
    {
        // Arrange
        BackupArchiveEntry[] entries =
        [
            new("rules.json", "rules"u8.ToArray()),
            new("config.json", "{}"u8.ToArray()),
        ];

        // Act
        var plan = BackupArchivePlan.Create(
            entries,
            includesConfig: true,
            warnings: [FleetBackupFormat.ConfigWarning]);

        // Assert
        Assert.True(plan.Manifest.IncludesConfig);
        Assert.Equal([FleetBackupFormat.ConfigWarning], plan.Manifest.Warnings);
        Assert.Equal(["config.json", "rules.json"], plan.Entries.Select(entry => entry.Path));
        using var document = JsonDocument.Parse(plan.ManifestBytes);
        Assert.True(document.RootElement.GetProperty("includes_config").GetBoolean());
        Assert.Equal(
            FleetBackupFormat.ConfigWarning,
            document.RootElement.GetProperty("warnings")[0].GetString());
    }

    // Boundary kind (R-0003): state-based unit test.
    [Theory]
    [InlineData("worktrees/T-0001")]
    [InlineData("../rules.json")]
    [InlineData("attachments/T-0001/A-abc123/extra")]
    [InlineData("config.json")]
    public void PlanRejectsEntriesThatAreNotAllowed(string path)
    {
        // Arrange
        BackupArchiveEntry[] entries = [new(path, "data"u8.ToArray())];

        // Act
        var error = Assert.Throws<FleetException>(
            () => BackupArchivePlan.Create(entries, includesConfig: false, warnings: []));

        // Assert
        Assert.Equal("invalid_backup_entry", error.Code);
    }

    // Boundary kind (R-0003): state-based unit test.
    [Fact]
    public void PlanRejectsAnEntryWithoutContent()
    {
        // Arrange
        BackupArchiveEntry[] entries = [new(FleetRoot.RulesName, null!)];

        // Act
        var error = Assert.Throws<FleetException>(
            () => BackupArchivePlan.Create(entries, includesConfig: false, warnings: []));

        // Assert
        Assert.Equal("invalid_backup_entry", error.Code);
    }

    // Boundary kind (R-0003): state-based unit test.
    [Fact]
    public void PlanRejectsDuplicateEntryPaths()
    {
        // Arrange
        BackupArchiveEntry[] entries =
        [
            new("rules.json", "one"u8.ToArray()),
            new("rules.json", "two"u8.ToArray()),
        ];

        // Act
        var error = Assert.Throws<FleetException>(
            () => BackupArchivePlan.Create(entries, includesConfig: false, warnings: []));

        // Assert
        Assert.Equal("invalid_backup_entry", error.Code);
    }
}
