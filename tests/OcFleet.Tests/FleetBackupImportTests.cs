using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using OcFleet.Core;

namespace OcFleet.Tests;

/// <summary>
/// State-based unit tests for import validation decisions (manifest, path,
/// checksum, schema, limits, and target emptiness), plus failure-injection
/// checks for the staged-board and import-target adapters.
/// </summary>
public sealed class FleetBackupImportTests
{
    // Test kind: state-based unit test.
    [Theory]
    [InlineData(false, false, false, true)]
    [InlineData(true, false, false, false)]
    [InlineData(false, true, false, false)]
    [InlineData(false, false, true, false)]
    public void TargetStateIsEmptyOnlyWhenNoPartExists(
        bool board,
        bool attachments,
        bool durable,
        bool expected)
    {
        // Arrange
        var state = new BackupImportTargetState
        {
            BoardExists = board,
            AttachmentsExist = attachments,
            DurableStateExists = durable,
        };

        // Act
        var empty = state.IsEmpty;

        // Assert
        Assert.Equal(expected, empty);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ValidateReturnsSortedPlanWithManifestMetadata()
    {
        // Arrange
        BackupArchiveEntry[] entries =
        [
            new("rules.json", "rules"u8.ToArray()),
            new("config.json", "{}"u8.ToArray()),
            new("attachments/T-0001/A-1", "attachment"u8.ToArray()),
            new("board.sqlite3", "board"u8.ToArray()),
        ];
        BackupArchiveContents contents = Contents(entries, includesConfig: true, warnings: ["note"]);
        var validator = new BackupArchiveValidator();

        // Act
        BackupImportPlan plan = validator.Validate(contents);

        // Assert
        Assert.Equal(1, plan.Manifest.Schema);
        Assert.Equal("oc-fleet-backup", plan.Manifest.Format);
        Assert.True(plan.Manifest.IncludesConfig);
        Assert.Equal(["note"], plan.Manifest.Warnings);
        Assert.Equal(
            ["attachments/T-0001/A-1", "board.sqlite3", "config.json", "rules.json"],
            plan.Entries.Select(entry => entry.Path));
        Assert.Equal(entries.Max(entry => entry.Content.LongLength), plan.Manifest.Entries.Max(entry => entry.ByteSize));
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ValidateAcceptsManifestWithoutOptionalConfigOrWarnings()
    {
        // Arrange
        BackupArchiveEntry[] entries =
        [
            new("board.sqlite3", "board"u8.ToArray()),
            new("rules.json", "rules"u8.ToArray()),
        ];
        var validator = new BackupArchiveValidator();

        // Act
        BackupImportPlan plan = validator.Validate(Contents(entries));

        // Assert
        Assert.False(plan.Manifest.IncludesConfig);
        Assert.Empty(plan.Manifest.Warnings);
        Assert.Equal(["board.sqlite3", "rules.json"], plan.Entries.Select(entry => entry.Path));
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ValidateRejectsNullContents()
    {
        // Arrange
        var validator = new BackupArchiveValidator();

        // Act
        FleetException error = Assert.Throws<FleetException>(() => validator.Validate(null!));

        // Assert
        Assert.Equal("invalid_backup_manifest", error.Code);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ValidateRejectsMissingManifestBytes()
    {
        // Arrange
        var validator = new BackupArchiveValidator();
        var contents = new BackupArchiveContents { ManifestBytes = [] };

        // Act
        FleetException error = Assert.Throws<FleetException>(() => validator.Validate(contents));

        // Assert
        Assert.Equal("invalid_backup_manifest", error.Code);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ValidateRejectsOversizedManifestBytes()
    {
        // Arrange
        BackupArchiveEntry[] entries = new[] { new BackupArchiveEntry("board.sqlite3", "board"u8.ToArray()) };
        BackupArchiveContents contents = Contents(entries);
        var validator = new BackupArchiveValidator(new BackupLimits { MaxManifestBytes = 4 });

        // Act
        FleetException error = Assert.Throws<FleetException>(() => validator.Validate(contents));

        // Assert
        Assert.Equal("backup_limit_exceeded", error.Code);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ValidateRejectsMalformedManifestJson()
    {
        // Arrange
        var validator = new BackupArchiveValidator();
        var contents = new BackupArchiveContents { ManifestBytes = "{broken"u8.ToArray() };

        // Act
        FleetException error = Assert.Throws<FleetException>(() => validator.Validate(contents));

        // Assert
        Assert.Equal("invalid_backup_manifest", error.Code);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("[]")]
    [InlineData("\"text\"")]
    public void ValidateRejectsNonObjectManifest(string json)
    {
        // Arrange
        var validator = new BackupArchiveValidator();
        var contents = new BackupArchiveContents { ManifestBytes = Encoding.UTF8.GetBytes(json) };

        // Act
        FleetException error = Assert.Throws<FleetException>(() => validator.Validate(contents));

        // Assert
        Assert.Equal("invalid_backup_manifest", error.Code);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ValidateRejectsDuplicateManifestProperties()
    {
        // Arrange
        var validator = new BackupArchiveValidator();
        BackupArchiveContents contents = RawManifest("{\"schema\":1,\"schema\":1}");

        // Act
        FleetException error = Assert.Throws<FleetException>(() => validator.Validate(contents));

        // Assert
        Assert.Equal("invalid_backup_manifest", error.Code);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ValidateRequiresManifestSchemaProperty()
    {
        // Arrange
        var validator = new BackupArchiveValidator();
        BackupArchiveContents contents = RawManifest("{\"format\":\"oc-fleet-backup\",\"includes_config\":false,\"warnings\":[],\"entries\":[]}");

        // Act
        FleetException error = Assert.Throws<FleetException>(() => validator.Validate(contents));

        // Assert
        Assert.Equal("invalid_backup_manifest", error.Code);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("\"1\"")]
    [InlineData("1.5")]
    [InlineData("true")]
    public void ValidateRejectsNonIntegerManifestSchema(string schema)
    {
        // Arrange
        var validator = new BackupArchiveValidator();
        BackupArchiveContents contents = RawManifest(ManifestJson(entries: "", schema: schema));

        // Act
        FleetException error = Assert.Throws<FleetException>(() => validator.Validate(contents));

        // Assert
        Assert.Equal("invalid_backup_manifest", error.Code);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ValidateRejectsUnsupportedManifestSchemaVersion()
    {
        // Arrange
        var validator = new BackupArchiveValidator();
        BackupArchiveContents contents = RawManifest(ManifestJson(entries: "", schema: "2"));

        // Act
        FleetException error = Assert.Throws<FleetException>(() => validator.Validate(contents));

        // Assert
        Assert.Equal("unsupported_backup_schema", error.Code);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ValidateRejectsUnknownManifestProperty()
    {
        // Arrange
        var validator = new BackupArchiveValidator();
        var json = ManifestJson(entries: "").Replace("{\"schema\"", "{\"extra\":1,\"schema\"", StringComparison.Ordinal);
        BackupArchiveContents contents = RawManifest(json);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => validator.Validate(contents));

        // Assert
        Assert.Equal("invalid_backup_manifest", error.Code);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ValidateRejectsMissingManifestProperty()
    {
        // Arrange
        var validator = new BackupArchiveValidator();
        var json = ManifestJson(entries: "").Replace(",\"format\":\"oc-fleet-backup\"", string.Empty, StringComparison.Ordinal);
        BackupArchiveContents contents = RawManifest(json);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => validator.Validate(contents));

        // Assert
        Assert.Equal("invalid_backup_manifest", error.Code);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ValidateRejectsUnknownManifestFormat()
    {
        // Arrange
        var validator = new BackupArchiveValidator();
        BackupArchiveContents contents = RawManifest(ManifestJson(entries: "", format: "\"other\""));

        // Act
        FleetException error = Assert.Throws<FleetException>(() => validator.Validate(contents));

        // Assert
        Assert.Equal("invalid_backup_manifest", error.Code);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ValidateRejectsNonStringManifestFormat()
    {
        // Arrange
        var validator = new BackupArchiveValidator();
        BackupArchiveContents contents = RawManifest(ManifestJson(entries: "", format: "1"));

        // Act
        FleetException error = Assert.Throws<FleetException>(() => validator.Validate(contents));

        // Assert
        Assert.Equal("invalid_backup_manifest", error.Code);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ValidateRejectsNonBooleanIncludesConfig()
    {
        // Arrange
        var validator = new BackupArchiveValidator();
        BackupArchiveContents contents = RawManifest(ManifestJson(entries: "", includesConfig: "\"false\""));

        // Act
        FleetException error = Assert.Throws<FleetException>(() => validator.Validate(contents));

        // Assert
        Assert.Equal("invalid_backup_manifest", error.Code);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ValidateRejectsNonArrayWarnings()
    {
        // Arrange
        var validator = new BackupArchiveValidator();
        BackupArchiveContents contents = RawManifest(ManifestJson(entries: "", warnings: "{}"));

        // Act
        FleetException error = Assert.Throws<FleetException>(() => validator.Validate(contents));

        // Assert
        Assert.Equal("invalid_backup_manifest", error.Code);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ValidateRejectsNonStringWarnings()
    {
        // Arrange
        var validator = new BackupArchiveValidator();
        BackupArchiveContents contents = RawManifest(ManifestJson(entries: "", warnings: "[1]"));

        // Act
        FleetException error = Assert.Throws<FleetException>(() => validator.Validate(contents));

        // Assert
        Assert.Equal("invalid_backup_manifest", error.Code);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ValidateRejectsNonArrayEntries()
    {
        // Arrange
        var validator = new BackupArchiveValidator();
        BackupArchiveContents contents = RawManifest(ManifestJsonRawEntries("{}"));

        // Act
        FleetException error = Assert.Throws<FleetException>(() => validator.Validate(contents));

        // Assert
        Assert.Equal("invalid_backup_manifest", error.Code);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ValidateRejectsNonObjectManifestEntry()
    {
        // Arrange
        var validator = new BackupArchiveValidator();
        BackupArchiveContents contents = RawManifest(ManifestJsonRawEntries("[1]"));

        // Act
        FleetException error = Assert.Throws<FleetException>(() => validator.Validate(contents));

        // Assert
        Assert.Equal("invalid_backup_manifest", error.Code);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ValidateRejectsDuplicateManifestEntryProperties()
    {
        // Arrange
        var validator = new BackupArchiveValidator();
        var entry = "{\"path\":\"board.sqlite3\",\"path\":\"board.sqlite3\",\"byte_size\":1,\"sha256\":\"" + new string('0', 64) + "\"}";
        BackupArchiveContents contents = RawManifest(ManifestJsonRawEntries($"[{entry}]"));

        // Act
        FleetException error = Assert.Throws<FleetException>(() => validator.Validate(contents));

        // Assert
        Assert.Equal("invalid_backup_manifest", error.Code);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ValidateRejectsUnknownManifestEntryProperty()
    {
        // Arrange
        var validator = new BackupArchiveValidator();
        var entry = "{\"path\":\"board.sqlite3\",\"byte_size\":1,\"sha256\":\"" + new string('0', 64) + "\",\"extra\":1}";
        BackupArchiveContents contents = RawManifest(ManifestJsonRawEntries($"[{entry}]"));

        // Act
        FleetException error = Assert.Throws<FleetException>(() => validator.Validate(contents));

        // Assert
        Assert.Equal("invalid_backup_manifest", error.Code);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ValidateRejectsMissingManifestEntryProperty()
    {
        // Arrange
        var validator = new BackupArchiveValidator();
        const string entry = "{\"path\":\"board.sqlite3\",\"byte_size\":1}";
        BackupArchiveContents contents = RawManifest(ManifestJsonRawEntries($"[{entry}]"));

        // Act
        FleetException error = Assert.Throws<FleetException>(() => validator.Validate(contents));

        // Assert
        Assert.Equal("invalid_backup_manifest", error.Code);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ValidateRejectsNonStringManifestEntryPath()
    {
        // Arrange
        var validator = new BackupArchiveValidator();
        var entry = "{\"path\":1,\"byte_size\":1,\"sha256\":\"" + new string('0', 64) + "\"}";
        BackupArchiveContents contents = RawManifest(ManifestJsonRawEntries($"[{entry}]"));

        // Act
        FleetException error = Assert.Throws<FleetException>(() => validator.Validate(contents));

        // Assert
        Assert.Equal("invalid_backup_manifest", error.Code);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("../escape")]
    [InlineData("/absolute")]
    [InlineData("backslash\\path")]
    [InlineData("unexpected.txt")]
    [InlineData("config.json")]
    public void ValidateRejectsDisallowedManifestEntryPath(string path)
    {
        // Arrange
        var validator = new BackupArchiveValidator();
        var entry = EntryJson(path, "x"u8.ToArray());
        BackupArchiveContents contents = RawManifest(ManifestJson(entries: entry));

        // Act
        FleetException error = Assert.Throws<FleetException>(() => validator.Validate(contents));

        // Assert
        Assert.Equal("invalid_backup_entry", error.Code);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ValidateRejectsDuplicateManifestEntryPath()
    {
        // Arrange
        var validator = new BackupArchiveValidator();
        var entry = EntryJson("board.sqlite3", "x"u8.ToArray());
        BackupArchiveContents contents = RawManifest(ManifestJson(entries: $"{entry},{entry}"));

        // Act
        FleetException error = Assert.Throws<FleetException>(() => validator.Validate(contents));

        // Assert
        Assert.Equal("invalid_backup_entry", error.Code);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ValidateRejectsNonIntegerByteSize()
    {
        // Arrange
        var validator = new BackupArchiveValidator();
        var entry = "{\"path\":\"board.sqlite3\",\"byte_size\":\"1\",\"sha256\":\"" + new string('0', 64) + "\"}";
        BackupArchiveContents contents = RawManifest(ManifestJsonRawEntries($"[{entry}]"));

        // Act
        FleetException error = Assert.Throws<FleetException>(() => validator.Validate(contents));

        // Assert
        Assert.Equal("invalid_backup_manifest", error.Code);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ValidateRejectsNegativeByteSize()
    {
        // Arrange
        var validator = new BackupArchiveValidator();
        var entry = "{\"path\":\"board.sqlite3\",\"byte_size\":-1,\"sha256\":\"" + new string('0', 64) + "\"}";
        BackupArchiveContents contents = RawManifest(ManifestJsonRawEntries($"[{entry}]"));

        // Act
        FleetException error = Assert.Throws<FleetException>(() => validator.Validate(contents));

        // Assert
        Assert.Equal("invalid_backup_manifest", error.Code);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("abc")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    public void ValidateRejectsInvalidSha256Format(string sha)
    {
        // Arrange
        var validator = new BackupArchiveValidator();
        var entry = "{\"path\":\"board.sqlite3\",\"byte_size\":1,\"sha256\":\"" + sha + "\"}";
        BackupArchiveContents contents = RawManifest(ManifestJsonRawEntries($"[{entry}]"));

        // Act
        FleetException error = Assert.Throws<FleetException>(() => validator.Validate(contents));

        // Assert
        Assert.Equal("invalid_backup_manifest", error.Code);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ValidateRejectsManifestAttachmentLargerThanTheAttachmentLimit()
    {
        // Arrange
        var validator = new BackupArchiveValidator();
        var entry = EntryJson(
            "attachments/T-0001/A-1",
            "x"u8.ToArray(),
            byteSize: AttachmentRules.MaxByteSize + 1L);
        BackupArchiveContents contents = RawManifest(ManifestJson(entries: entry));

        // Act
        FleetException error = Assert.Throws<FleetException>(() => validator.Validate(contents));

        // Assert
        Assert.Equal("backup_limit_exceeded", error.Code);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ValidateRejectsManifestWithoutBoardSnapshot()
    {
        // Arrange
        var validator = new BackupArchiveValidator();
        var entry = EntryJson("rules.json", "rules"u8.ToArray());
        BackupArchiveContents contents = RawManifest(ManifestJson(entries: entry));

        // Act
        FleetException error = Assert.Throws<FleetException>(() => validator.Validate(contents));

        // Assert
        Assert.Equal("invalid_backup_entry", error.Code);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ValidateRejectsManifestOverEntryCountLimit()
    {
        // Arrange
        BackupArchiveEntry[] entries = new[]
        {
            new BackupArchiveEntry("board.sqlite3", "board"u8.ToArray()),
            new BackupArchiveEntry("rules.json", "rules"u8.ToArray()),
        };
        var validator = new BackupArchiveValidator(new BackupLimits { MaxEntries = 1 });

        // Act
        FleetException error = Assert.Throws<FleetException>(() => validator.Validate(Contents(entries)));

        // Assert
        Assert.Equal("backup_limit_exceeded", error.Code);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ValidateRejectsArchiveEntryWithoutContent()
    {
        // Arrange
        var manifestEntry = EntryJson("board.sqlite3", "board"u8.ToArray());
        var contents = new BackupArchiveContents
        {
            ManifestBytes = RawManifest(ManifestJson(entries: manifestEntry)).ManifestBytes,
            Entries = [new BackupArchiveEntry("board.sqlite3", null!)],
        };
        var validator = new BackupArchiveValidator();

        // Act
        FleetException error = Assert.Throws<FleetException>(() => validator.Validate(contents));

        // Assert
        Assert.Equal("invalid_backup_entry", error.Code);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ValidateRejectsDuplicateArchiveEntries()
    {
        // Arrange
        var board = new BackupArchiveEntry("board.sqlite3", "board"u8.ToArray());
        BackupArchiveContents contents = Contents([board]);
        contents = contents with { Entries = [board, board] };
        var validator = new BackupArchiveValidator();

        // Act
        FleetException error = Assert.Throws<FleetException>(() => validator.Validate(contents));

        // Assert
        Assert.Equal("invalid_backup_entry", error.Code);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ValidateRejectsArchiveEntryWithDisallowedPath()
    {
        // Arrange
        var board = new BackupArchiveEntry("board.sqlite3", "board"u8.ToArray());
        BackupArchiveContents contents = Contents([board]);
        contents = contents with
        {
            Entries = [board, new BackupArchiveEntry("../escape", "x"u8.ToArray())],
        };
        var validator = new BackupArchiveValidator();

        // Act
        FleetException error = Assert.Throws<FleetException>(() => validator.Validate(contents));

        // Assert
        Assert.Equal("invalid_backup_entry", error.Code);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void BackupPathResolverCanonicalizesAnAllowedEntryUnderTheRoot()
    {
        // Arrange
        var root = Path.Combine(Path.GetTempPath(), "backup-resolver-root");
        var expected = Path.GetFullPath(Path.Combine(root, "attachments", "T-0001", "A-1"));

        // Act
        var resolved = BackupPathResolver.RequireContainedPath(root, "attachments/T-0001/A-1");

        // Assert
        Assert.Equal(expected, resolved);
    }

    // Test kind: state-based unit test. Regression guard for
    // archive entry confinement: traversal, absolute, and prefix-sibling paths
    // must be rejected before any file operation can use the resolved path.
    [Theory]
    [InlineData("../escape")]
    [InlineData("attachments/../../escape")]
    [InlineData("../backup-resolver-root-evil/file")]
    [InlineData("/absolute")]
    public void BackupPathResolverRejectsPathsOutsideTheDestinationRoot(string path)
    {
        // Arrange
        var root = Path.Combine(Path.GetTempPath(), "backup-resolver-root");

        // Act
        FleetException error = Assert.Throws<FleetException>(() => BackupPathResolver.RequireContainedPath(root, path));

        // Assert
        Assert.Equal("invalid_backup_entry", error.Code);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ValidateRejectsUnexpectedAllowedArchiveEntry()
    {
        // Arrange
        var board = new BackupArchiveEntry("board.sqlite3", "board"u8.ToArray());
        BackupArchiveContents contents = Contents([board]);
        contents = contents with
        {
            Entries = [board, new BackupArchiveEntry("sync/config.json", "{}"u8.ToArray())],
        };
        var validator = new BackupArchiveValidator();

        // Act
        FleetException error = Assert.Throws<FleetException>(() => validator.Validate(contents));

        // Assert
        Assert.Equal("invalid_backup_entry", error.Code);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ValidateRejectsMissingArchiveEntry()
    {
        // Arrange
        var board = new BackupArchiveEntry("board.sqlite3", "board"u8.ToArray());
        var rules = new BackupArchiveEntry("rules.json", "rules"u8.ToArray());
        BackupArchiveContents contents = Contents([board, rules]) with { Entries = [board] };
        var validator = new BackupArchiveValidator();

        // Act
        FleetException error = Assert.Throws<FleetException>(() => validator.Validate(contents));

        // Assert
        Assert.Equal("invalid_backup_entry", error.Code);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ValidateRejectsArchiveEntrySizeMismatch()
    {
        // Arrange
        var board = new BackupArchiveEntry("board.sqlite3", "abc"u8.ToArray());
        BackupArchiveContents contents = Contents([board]) with
        {
            Entries = [new BackupArchiveEntry("board.sqlite3", "abcd"u8.ToArray())],
        };
        var validator = new BackupArchiveValidator();

        // Act
        FleetException error = Assert.Throws<FleetException>(() => validator.Validate(contents));

        // Assert
        Assert.Equal("backup_size_mismatch", error.Code);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ValidateRejectsArchiveEntryChecksumMismatch()
    {
        // Arrange
        var board = new BackupArchiveEntry("board.sqlite3", "abc"u8.ToArray());
        BackupArchiveContents contents = Contents([board]) with
        {
            Entries = [new BackupArchiveEntry("board.sqlite3", "abd"u8.ToArray())],
        };
        var validator = new BackupArchiveValidator();

        // Act
        FleetException error = Assert.Throws<FleetException>(() => validator.Validate(contents));

        // Assert
        Assert.Equal("backup_checksum_mismatch", error.Code);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ValidateRejectsArchiveEntryOverSizeLimit()
    {
        // Arrange
        var board = new BackupArchiveEntry("board.sqlite3", "board"u8.ToArray());
        var validator = new BackupArchiveValidator(new BackupLimits { MaxEntryBytes = 2 });

        // Act
        FleetException error = Assert.Throws<FleetException>(() => validator.Validate(Contents([board])));

        // Assert
        Assert.Equal("backup_limit_exceeded", error.Code);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ValidateRejectsArchiveOverTotalSizeLimit()
    {
        // Arrange
        var board = new BackupArchiveEntry("board.sqlite3", "abc"u8.ToArray());
        var rules = new BackupArchiveEntry("rules.json", "def"u8.ToArray());
        var validator = new BackupArchiveValidator(new BackupLimits { MaxTotalBytes = 5 });

        // Act
        FleetException error = Assert.Throws<FleetException>(() => validator.Validate(Contents([board, rules])));

        // Assert
        Assert.Equal("backup_limit_exceeded", error.Code);
    }

    // Test kind: contract test at the real filesystem boundary for the import target adapter.
    [Theory]
    [InlineData("empty")]
    [InlineData("board")]
    [InlineData("empty-attachments")]
    [InlineData("attachments")]
    [InlineData("rules")]
    [InlineData("sync-config")]
    [InlineData("config")]
    public void InspectDetectsTargetStateWithoutModifyingIt(string fixture)
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = temp.Root;
        switch (fixture)
        {
            case "board":
                WriteFile(root, ".fleet/board.sqlite3", "board");
                break;
            case "empty-attachments":
                Directory.CreateDirectory(Path.Combine(root, ".fleet", "attachments"));
                break;
            case "attachments":
                WriteFile(root, ".fleet/attachments/T-0001/A-1", "bytes");
                break;
            case "rules":
                WriteFile(root, ".fleet/rules.json", "{}");
                break;
            case "sync-config":
                WriteFile(root, ".fleet/sync/config.json", "{}");
                break;
            case "config":
                WriteFile(root, ".fleet/config.json", "{}");
                break;
        }

        var before = HashTree(root);
        var target = new SqliteBoardImportTarget();

        // Act
        BackupImportTargetState state = target.Inspect(root);

        // Assert
        Assert.Equal(before, HashTree(root));
        Assert.Equal(fixture == "board", state.BoardExists);
        Assert.Equal(fixture == "attachments", state.AttachmentsExist);
        Assert.Equal(fixture is "rules" or "sync-config" or "config", state.DurableStateExists);
        Assert.Equal(fixture is "empty" or "empty-attachments", state.IsEmpty);
    }

    // Test kind: contract test at the real filesystem boundary for the import target adapter.
    [Fact]
    public void ApplyRejectsUnsafePlanEntryBeforeTouchingTarget()
    {
        // Arrange
        using var temp = new TempDirectory();
        var targetRoot = Path.Combine(temp.Root, "target");
        var staging = Path.Combine(temp.Root, "staging");
        Directory.CreateDirectory(targetRoot);
        Directory.CreateDirectory(staging);
        BackupImportPlan plan = Plan([new BackupArchiveEntry("../escape", "x"u8.ToArray())]);
        var target = new SqliteBoardImportTarget();

        // Act
        FleetException error = Assert.Throws<FleetException>(() => target.Apply(targetRoot, staging, plan));

        // Assert
        Assert.Equal("invalid_backup_entry", error.Code);
        Assert.False(Directory.Exists(Path.Combine(targetRoot, ".fleet")));
    }

    // Test kind: contract test at the real filesystem boundary for the import target adapter.
    [Fact]
    public void ApplyRejectsDuplicatePlanEntryBeforeTouchingTarget()
    {
        // Arrange
        using var temp = new TempDirectory();
        var targetRoot = Path.Combine(temp.Root, "target");
        var staging = Path.Combine(temp.Root, "staging");
        Directory.CreateDirectory(targetRoot);
        WriteFile(staging, "board.sqlite3", "not sqlite");
        var board = new BackupArchiveEntry("board.sqlite3", "not sqlite"u8.ToArray());
        BackupImportPlan plan = Plan([board, board]);
        var target = new SqliteBoardImportTarget();

        // Act
        FleetException error = Assert.Throws<FleetException>(() => target.Apply(targetRoot, staging, plan));

        // Assert
        Assert.Equal("invalid_backup_entry", error.Code);
        Assert.False(Directory.Exists(Path.Combine(targetRoot, ".fleet")));
    }

    // Test kind: contract test at the real filesystem boundary for the import target adapter.
    [Fact]
    public void ApplyRejectsMissingStagedEntryBeforeTouchingTarget()
    {
        // Arrange
        using var temp = new TempDirectory();
        var targetRoot = Path.Combine(temp.Root, "target");
        var staging = Path.Combine(temp.Root, "staging");
        Directory.CreateDirectory(targetRoot);
        Directory.CreateDirectory(staging);
        BackupImportPlan plan = Plan([new BackupArchiveEntry("board.sqlite3", "board"u8.ToArray())]);
        var target = new SqliteBoardImportTarget();

        // Act
        FleetException error = Assert.Throws<FleetException>(() => target.Apply(targetRoot, staging, plan));

        // Assert
        Assert.Equal("backup_import_failed", error.Code);
        Assert.False(Directory.Exists(Path.Combine(targetRoot, ".fleet")));
    }

    // Test kind: contract test at the real SQLite and filesystem boundary for the import target adapter.
    [Fact]
    public void ApplyWrapsMigrationFailureWithoutTouchingTarget()
    {
        // Arrange
        using var temp = new TempDirectory();
        var targetRoot = Path.Combine(temp.Root, "target");
        var staging = Path.Combine(temp.Root, "staging");
        Directory.CreateDirectory(targetRoot);
        WriteFile(staging, "board.sqlite3", "not a sqlite database");
        BackupImportPlan plan = Plan([new BackupArchiveEntry("board.sqlite3", "not a sqlite database"u8.ToArray())]);
        var target = new SqliteBoardImportTarget();

        // Act
        FleetException error = Assert.Throws<FleetException>(() => target.Apply(targetRoot, staging, plan));

        // Assert
        Assert.Equal("backup_import_failed", error.Code);
        Assert.False(Directory.Exists(Path.Combine(targetRoot, ".fleet")));
    }

    // Test kind: collaboration test through the filesystem port
    // regressing the import target Apply-time emptiness recheck.
    [Fact]
    public void ApplyRejectsANonEmptyTargetBeforeMigratingOrMoving()
    {
        // Arrange
        using var temp = new TempDirectory();
        var targetRoot = Path.Combine(temp.Root, "target");
        var staging = Path.Combine(temp.Root, "staging");
        Directory.CreateDirectory(targetRoot);
        var boardBytes = CreateMinimalBoardBytes();
        WriteBytes(staging, "board.sqlite3", boardBytes);
        WriteFile(staging, "rules.json", "new rules");
        WriteFile(targetRoot, ".fleet/board.sqlite3", "existing board");
        WriteFile(targetRoot, ".fleet/rules.json", "existing rules");
        BackupArchiveEntry[] entries =
        [
            new("board.sqlite3", boardBytes),
            new("rules.json", "new rules"u8.ToArray()),
        ];
        BackupImportPlan plan = Plan(entries);
        var beforeTarget = HashTree(targetRoot);
        var beforeStagingBoard = File.ReadAllBytes(Path.Combine(staging, "board.sqlite3"));
        var files = new FailingMoveFileSystem(new SystemBackupFileSystem(), int.MaxValue);
        var target = new SqliteBoardImportTarget(files);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => target.Apply(targetRoot, staging, plan));

        // Assert
        Assert.Equal("target_not_empty", error.Code);
        Assert.Equal(beforeTarget, HashTree(targetRoot));
        Assert.Equal(beforeStagingBoard, File.ReadAllBytes(Path.Combine(staging, "board.sqlite3")));
        Assert.Equal(0, files.MoveAttempts);
        Assert.False(Directory.Exists(Path.Combine(targetRoot, FleetRoot.FleetDir, AttachmentRules.DirectoryName)));
    }

    // Test kind: collaboration test with failure-injection filesystem port.
    [Fact]
    public void ApplyRollsBackMovedFilesAndCreatedDirectoriesWhenAMoveFails()
    {
        // Arrange
        using var temp = new TempDirectory();
        var targetRoot = Path.Combine(temp.Root, "target");
        var staging = Path.Combine(temp.Root, "staging");
        Directory.CreateDirectory(targetRoot);
        var boardBytes = CreateMinimalBoardBytes();
        WriteBytes(staging, "board.sqlite3", boardBytes);
        WriteFile(staging, "attachments/T-0001/A-1", "one");
        WriteFile(staging, "attachments/T-0001/A-2", "two");
        BackupArchiveEntry[] entries =
        [
            new("board.sqlite3", boardBytes),
            new("attachments/T-0001/A-1", "one"u8.ToArray()),
            new("attachments/T-0001/A-2", "two"u8.ToArray()),
        ];
        BackupImportPlan plan = Plan(entries);
        var files = new FailingMoveFileSystem(new SystemBackupFileSystem(), failOnMove: 3);
        var target = new SqliteBoardImportTarget(files);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => target.Apply(targetRoot, staging, plan));

        // Assert
        Assert.Equal("backup_import_failed", error.Code);
        Assert.False(Directory.Exists(Path.Combine(targetRoot, ".fleet")));
    }

    // Test kind: collaboration test with failure-injection filesystem port.
    [Fact]
    public void ApplyRollbackSwallowsCleanupErrorsWithoutMaskingTheMoveFailure()
    {
        // Arrange
        using var temp = new TempDirectory();
        var targetRoot = Path.Combine(temp.Root, "target");
        var staging = Path.Combine(temp.Root, "staging");
        Directory.CreateDirectory(targetRoot);
        var boardBytes = CreateMinimalBoardBytes();
        WriteBytes(staging, "board.sqlite3", boardBytes);
        WriteFile(staging, "attachments/T-0001/A-1", "one");
        WriteFile(staging, "attachments/T-0001/A-2", "two");
        BackupArchiveEntry[] entries =
        [
            new("board.sqlite3", boardBytes),
            new("attachments/T-0001/A-1", "one"u8.ToArray()),
            new("attachments/T-0001/A-2", "two"u8.ToArray()),
        ];
        BackupImportPlan plan = Plan(entries);
        var files = new FailingRollbackFileSystem(failOnMove: 3);
        var target = new SqliteBoardImportTarget(files);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => target.Apply(targetRoot, staging, plan));

        // Assert
        Assert.Equal("backup_import_failed", error.Code);
        Assert.Contains("injected move failure", error.Message, StringComparison.Ordinal);
        Assert.Equal(2, files.DeleteFileAttempts.Count);
        Assert.Equal(3, files.DeleteEmptyDirectoryAttempts.Count);
    }

    // Test kind: collaboration test with failure-injection filesystem port.
    [Fact]
    public void ApplyRejectsAForeignFileThatAppearsAtTheDestinationWithoutDeletingIt()
    {
        // Arrange
        using var temp = new TempDirectory();
        var targetRoot = Path.Combine(temp.Root, "target");
        var staging = Path.Combine(temp.Root, "staging");
        Directory.CreateDirectory(targetRoot);
        var boardBytes = CreateMinimalBoardBytes();
        WriteBytes(staging, "board.sqlite3", boardBytes);
        WriteFile(staging, "rules.json", "archived rules");
        BackupArchiveEntry[] entries =
        [
            new("board.sqlite3", boardBytes),
            new("rules.json", "archived rules"u8.ToArray()),
        ];
        BackupImportPlan plan = Plan(entries);
        var rulesDestination = FleetRoot.RulesPath(targetRoot);
        var foreignBytes = "concurrent foreign rules"u8.ToArray();
        var files = new SystemBackupFileSystem(
            (_, destination) =>
            {
                if (string.Equals(destination, rulesDestination, StringComparison.Ordinal))
                {
                    File.WriteAllBytes(destination, foreignBytes);
                }
            });
        var target = new SqliteBoardImportTarget(files);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => target.Apply(targetRoot, staging, plan));

        // Assert
        Assert.Equal("backup_import_failed", error.Code);
        Assert.Equal(foreignBytes, File.ReadAllBytes(rulesDestination));
        Assert.False(File.Exists(FleetRoot.BoardPath(targetRoot)));
    }

    // Test kind: collaboration test through the filesystem port.
    [Fact]
    public void ApplyRejectsAForeignDirectoryAtADestinationWithoutDeletingItsContents()
    {
        // Arrange
        using var temp = new TempDirectory();
        var targetRoot = Path.Combine(temp.Root, "target");
        var staging = Path.Combine(temp.Root, "staging");
        Directory.CreateDirectory(targetRoot);
        var rulesDestination = FleetRoot.RulesPath(targetRoot);
        Directory.CreateDirectory(rulesDestination);
        var foreignPath = Path.Combine(rulesDestination, "foreign.txt");
        var foreignBytes = "concurrent foreign file"u8.ToArray();
        File.WriteAllBytes(foreignPath, foreignBytes);
        var boardBytes = CreateMinimalBoardBytes();
        WriteBytes(staging, "board.sqlite3", boardBytes);
        WriteFile(staging, "rules.json", "archived rules");
        BackupArchiveEntry[] entries =
        [
            new("rules.json", "archived rules"u8.ToArray()),
            new("board.sqlite3", boardBytes),
        ];
        BackupImportPlan plan = Plan(entries);
        var target = new SqliteBoardImportTarget();

        // Act
        FleetException error = Assert.Throws<FleetException>(() => target.Apply(targetRoot, staging, plan));

        // Assert
        Assert.Equal("backup_import_failed", error.Code);
        Assert.Equal(foreignBytes, File.ReadAllBytes(foreignPath));
        Assert.True(Directory.Exists(rulesDestination));
        Assert.False(File.Exists(FleetRoot.BoardPath(targetRoot)));
    }

    // Test kind: collaboration test with failure-injection filesystem port.
    [Fact]
    public void ApplyRollbackDoesNotDeleteAConcurrentForeignFileInACreatedDirectory()
    {
        // Arrange
        using var temp = new TempDirectory();
        var targetRoot = Path.Combine(temp.Root, "target");
        var staging = Path.Combine(temp.Root, "staging");
        Directory.CreateDirectory(targetRoot);
        var boardBytes = CreateMinimalBoardBytes();
        WriteBytes(staging, "board.sqlite3", boardBytes);
        WriteFile(staging, "attachments/T-0001/A-1", "one");
        WriteFile(staging, "attachments/T-0001/A-2", "two");
        BackupArchiveEntry[] entries =
        [
            new("board.sqlite3", boardBytes),
            new("attachments/T-0001/A-1", "one"u8.ToArray()),
            new("attachments/T-0001/A-2", "two"u8.ToArray()),
        ];
        BackupImportPlan plan = Plan(entries);
        var attachmentDirectory = Path.Combine(
            targetRoot,
            FleetRoot.FleetDir,
            AttachmentRules.DirectoryName,
            "T-0001");
        var foreignPath = Path.Combine(attachmentDirectory, "foreign.txt");
        var foreignBytes = "foreign bytes"u8.ToArray();
        var files = new FailingMoveFileSystem(
            new SystemBackupFileSystem(),
            failOnMove: 3,
            beforeMove: (move, _, _) =>
            {
                if (move == 2)
                {
                    File.WriteAllBytes(foreignPath, foreignBytes);
                }
            });
        var target = new SqliteBoardImportTarget(files);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => target.Apply(targetRoot, staging, plan));

        // Assert
        Assert.Equal("backup_import_failed", error.Code);
        Assert.Equal(foreignBytes, File.ReadAllBytes(foreignPath));
        Assert.False(File.Exists(FleetRoot.BoardPath(targetRoot)));
        Assert.False(File.Exists(Path.Combine(attachmentDirectory, "A-1")));
    }

    private static BackupArchiveContents Contents(
        IReadOnlyList<BackupArchiveEntry> entries,
        bool includesConfig = false,
        IReadOnlyList<string>? warnings = null)
    {
        BackupManifest manifest = BuildManifest(entries, includesConfig, warnings);
        return new BackupArchiveContents
        {
            ManifestBytes = JsonSerializer.SerializeToUtf8Bytes(manifest, FleetJson.Options),
            Entries = entries,
        };
    }

    private static BackupManifest BuildManifest(
        IReadOnlyList<BackupArchiveEntry> entries,
        bool includesConfig = false,
        IReadOnlyList<string>? warnings = null) =>
        new()
        {
            Schema = FleetBackupFormat.Schema,
            Format = FleetBackupFormat.Format,
            IncludesConfig = includesConfig,
            Warnings = warnings ?? [],
            Entries = entries
                .Select(static entry => new BackupManifestEntry
                {
                    Path = entry.Path,
                    ByteSize = entry.Content.LongLength,
                    Sha256 = AttachmentRules.ComputeSha256(entry.Content),
                })
                .ToArray(),
        };

    private static BackupImportPlan Plan(IReadOnlyList<BackupArchiveEntry> entries)
    {
        BackupManifest manifest = BuildManifest(entries);
        return new BackupImportPlan { Manifest = manifest, Entries = entries };
    }

    private static BackupArchiveContents RawManifest(string json) =>
        new() { ManifestBytes = Encoding.UTF8.GetBytes(json) };

    private static string ManifestJson(
        string entries,
        string schema = "1",
        string format = "\"oc-fleet-backup\"",
        string includesConfig = "false",
        string warnings = "[]") =>
        $"{{\"schema\":{schema},\"format\":{format},\"includes_config\":{includesConfig},\"warnings\":{warnings},\"entries\":[{entries}]}}";

    private static string ManifestJsonRawEntries(string entriesJson) =>
        $"{{\"schema\":1,\"format\":\"oc-fleet-backup\",\"includes_config\":false,\"warnings\":[],\"entries\":{entriesJson}}}";

    private static string EntryJson(
        string path,
        byte[] content,
        long? byteSize = null,
        string? sha256 = null) =>
        $"{{\"path\":{JsonSerializer.Serialize(path)},\"byte_size\":{byteSize ?? content.LongLength},\"sha256\":\"{sha256 ?? AttachmentRules.ComputeSha256(content)}\"}}";

    private static byte[] CreateMinimalBoardBytes()
    {
        using var temp = new TempDirectory();
        new FleetDbContextFactory(temp.Root, create: true).EnsureCreated();
        SqliteConnection.ClearAllPools();
        return File.ReadAllBytes(FleetRoot.BoardPath(temp.Root));
    }

    private static void WriteFile(string root, string relativePath, string content) =>
        WriteBytes(root, relativePath, Encoding.UTF8.GetBytes(content));

    private static void WriteBytes(string root, string relativePath, byte[] content)
    {
        var path = Path.Combine(root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, content);
    }

    private static string[] HashTree(string directory)
    {
        if (!Directory.Exists(directory))
        {
            return [];
        }

        return Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
            .OrderBy(path => path, StringComparer.Ordinal)
            .Select(path =>
                $"{Path.GetRelativePath(directory, path)}:{Convert.ToHexString(File.ReadAllBytes(path))}")
            .ToArray();
    }

    private sealed class FailingMoveFileSystem(
        IBackupFileSystem inner,
        int failOnMove,
        Action<int, string, string>? beforeMove = null) : IBackupFileSystem
    {
        private int _moves;

        public int MoveAttempts => _moves;

        public bool FileExists(string path) => inner.FileExists(path);

        public bool DirectoryExists(string path) => inner.DirectoryExists(path);

        public string NewTemporaryPath(string prefix, string extension) => inner.NewTemporaryPath(prefix, extension);

        public byte[] ReadAllBytes(string path) => inner.ReadAllBytes(path);

        public void WriteAllBytes(string path, byte[] content) => inner.WriteAllBytes(path, content);

        public void DeleteFile(string path) => inner.DeleteFile(path);

        public void CreateDirectory(string path) => inner.CreateDirectory(path);

        public void CreatePrivateDirectory(string path) => inner.CreatePrivateDirectory(path);

        public void DeleteDirectory(string path) => inner.DeleteDirectory(path);

        public void DeleteEmptyDirectory(string path) => inner.DeleteEmptyDirectory(path);

        public void Move(string source, string destination)
        {
            _moves++;
            beforeMove?.Invoke(_moves, source, destination);
            if (_moves == failOnMove)
            {
                throw new IOException("injected move failure");
            }

            inner.Move(source, destination);
        }

        public IReadOnlyList<string> GetFileSystemEntries(string path) => inner.GetFileSystemEntries(path);
    }

    private sealed class FailingRollbackFileSystem(int failOnMove) : IBackupFileSystem
    {
        private readonly SystemBackupFileSystem _inner = new();
        private int _moves;

        public List<string> DeleteFileAttempts { get; } = [];

        public List<string> DeleteEmptyDirectoryAttempts { get; } = [];

        public bool FileExists(string path) => _inner.FileExists(path);

        public bool DirectoryExists(string path) => _inner.DirectoryExists(path);

        public string NewTemporaryPath(string prefix, string extension) => _inner.NewTemporaryPath(prefix, extension);

        public byte[] ReadAllBytes(string path) => _inner.ReadAllBytes(path);

        public void WriteAllBytes(string path, byte[] content) => _inner.WriteAllBytes(path, content);

        public void DeleteFile(string path)
        {
            DeleteFileAttempts.Add(path);
            throw new IOException("injected rollback file failure");
        }

        public void CreateDirectory(string path) => _inner.CreateDirectory(path);

        public void CreatePrivateDirectory(string path) => _inner.CreatePrivateDirectory(path);

        public void DeleteDirectory(string path) => throw new IOException("injected rollback directory failure");

        public void DeleteEmptyDirectory(string path)
        {
            DeleteEmptyDirectoryAttempts.Add(path);
            throw new IOException("injected rollback directory failure");
        }

        public void Move(string source, string destination)
        {
            _moves++;
            if (_moves == failOnMove)
            {
                throw new IOException("injected move failure");
            }

            _inner.Move(source, destination);
        }

        public IReadOnlyList<string> GetFileSystemEntries(string path) => _inner.GetFileSystemEntries(path);
    }

    private sealed class TempDirectory : IDisposable
    {
        public TempDirectory()
        {
            Root = Path.Combine(
                Path.GetTempPath(),
                "oc-fleet-backup-import-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
        }

        public string Root { get; }

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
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
}
