using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using OcFleet.Cli;
using OcFleet.Core;
using OcFleet.Engine;

namespace OcFleet.Tests;

/// <summary>
/// Contract coverage for the portable archive format and the source-boundary
/// guardrails. Manifest keys, schema version, durable-state allowlist, and the
/// adapter construction boundary are pinned as stable contracts that the backup
/// and restore flows depend on.
/// </summary>
public sealed class FleetBackupContractTests
{
    // Test kind: contract format test.
    [Fact]
    public void ManifestUsesTheStableSchemaVersionAndSnakeCaseFields()
    {
        // Arrange
        BackupArchiveEntry[] entries =
        [
            new("rules.json", "rules"u8.ToArray()),
            new("board.sqlite3", "board"u8.ToArray()),
        ];

        // Act
        ExportFleetPlan plan = BackupArchivePlan.Create(entries, includesConfig: false, warnings: []);
        using var document = JsonDocument.Parse(plan.ManifestBytes);

        // Assert
        Assert.Equal(1, FleetBackupFormat.Schema);
        Assert.Equal("oc-fleet-backup", FleetBackupFormat.Format);
        Assert.Equal("manifest.json", FleetBackupFormat.ManifestPath);
        Assert.Equal(
            ["schema", "format", "includes_config", "warnings", "entries"],
            document.RootElement.EnumerateObject().Select(property => property.Name));
        Assert.Equal(
            ["path", "byte_size", "sha256"],
            document.RootElement.GetProperty("entries")[0].EnumerateObject().Select(property => property.Name));
        Assert.Equal(
            ["board.sqlite3", "rules.json"],
            plan.Manifest.Entries.Select(entry => entry.Path));
    }

    // Test kind: contract format test.
    [Fact]
    public void DurableStateAllowlistCoversEveryRequiredStateArtifact()
    {
        // Arrange
        var expected = new[]
        {
            "rules.json",
            "RULES.md",
            "rules-review.json",
            "board-review.json",
            "archives.json",
            "deliveries.json",
            "postmortems.json",
            "POSTMORTEMS.md",
            "glossary.json",
            "sync/config.json",
            "sync/links.json",
            "sync/events.jsonl",
            "sync/state.json",
        };

        // Act
        IReadOnlyList<string> actual = FleetBackupFormat.DurableFiles;

        // Assert
        Assert.Equal(expected, actual);
        Assert.DoesNotContain(actual, path =>
            path.Contains("worktrees", StringComparison.Ordinal)
            || path.Contains("integration", StringComparison.Ordinal)
            || path.Contains("loop/", StringComparison.Ordinal)
            || path.Contains("cache", StringComparison.Ordinal)
            || path.Contains("logs", StringComparison.Ordinal)
            || path.EndsWith(".lock", StringComparison.Ordinal));
    }

    // Test kind: state-based unit test source guard.
    [Fact]
    public void PlannerAndHandlerSourceContainNoDirectIoOrCompression()
    {
        // Arrange
        var source = ReadSource("src/OcFleet.Core/FleetBackups.cs");
        var forbidden = new[]
        {
            "System.IO",
            "ZipArchive",
            "CompressionLevel",
            "File.",
            "Directory.",
            "FileStream",
            "Path.",
        };

        // Act
        var violations = forbidden
            .Where(token => source.Contains(token, StringComparison.Ordinal))
            .ToArray();

        // Assert
        Assert.Empty(violations);
    }

    // Test kind: state-based unit test source guard.
    [Fact]
    public void SnapshotAdapterSourceContainsNoDirectFileIo()
    {
        // Arrange
        var source = ReadSource("src/OcFleet.Core/BoardStore.cs");
        var forbidden = new[]
        {
            "System.IO.Compression",
            "ZipArchive",
            "File.",
            "Directory.",
            "FileStream",
            "FileInfo",
            "DirectoryInfo",
            "Path.GetTempPath",
        };

        // Act
        var violations = forbidden
            .Where(token => source.Contains(token, StringComparison.Ordinal))
            .ToArray();

        // Assert
        Assert.Empty(violations);
    }

    // Test kind: state-based unit test source guard.
    [Fact]
    public void CompressionApiIsConfinedToTheBackupArchiveAdapter()
    {
        // Arrange
        var files = ProductionSources();

        // Act
        var owners = files
            .Where(path =>
            {
                var source = File.ReadAllText(path);
                return source.Contains("System.IO.Compression", StringComparison.Ordinal)
                       || source.Contains("ZipArchive", StringComparison.Ordinal);
            })
            .Select(RelativePath)
            .Order(StringComparer.Ordinal)
            .ToArray();

        // Assert
        Assert.Equal(
            [
                "src/OcFleet.Core/FleetBackupArchive.cs",
                "src/OcFleet.VmRunner/Archive.cs",
                "src/OcFleet.VmRunner/BoardPackage.cs",
                "src/OcFleet.VmRunner/BoardShared.cs",
            ],
            owners);
    }

    // Test kind: state-based unit test source guard.
    [Fact]
    public void BackupAdaptersAreConstructedOnlyAtTheCompositionRoots()
    {
        // Arrange
        var files = ProductionSources();
        var constructorTokens = new[]
        {
            "new FleetBackupSource(",
            "new SqliteBoardSnapshotPort(",
            "new SqliteBackupAttachmentReader(",
            "new ZipBackupArchive(",
            "new ZipBackupArchiveReader(",
            "new BackupArchiveValidator(",
            "new SqliteBackupStagedBoardValidator(",
            "new SqliteBoardImportTarget(",
            "new SqliteBoardReplaceTarget(",
            "new FileBackupLock(",
        };

        // Act
        var owners = files
            .Where(path =>
            {
                var source = File.ReadAllText(path);
                return Array.Exists(
                    constructorTokens,
                    token => source.Contains(token, StringComparison.Ordinal));
            })
            .Select(RelativePath)
            .ToArray();

        // Assert
        string[] expected =
        [
            "src/OcFleet.Cli/Composition.cs",
            "src/OcFleet.Engine/Program.cs",
        ];
        Assert.Equal(
            OwnerPathsInStableOrder(expected),
            OwnerPathsInStableOrder(owners));
    }

    // Test kind: state-based unit test for the order-independent composition-root comparison.
    [Fact]
    public void CompositionRootOwnerComparisonIgnoresFileEnumerationOrder()
    {
        // Arrange
        string[] expected =
        [
            "src/OcFleet.Cli/Composition.cs",
            "src/OcFleet.Engine/Program.cs",
        ];
        string[] reversed = [.. expected.Reverse()];

        // Act
        var actual = OwnerPathsInStableOrder(reversed);

        // Assert
        Assert.Equal(expected, actual);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void VerifyHandlerRejectsBlankArchiveBeforeReading()
    {
        // Arrange
        var reader = new StubArchiveReader(VerifyContents());
        var handler = new VerifyFleetHandler(reader, new BackupArchiveValidator());
        var query = new VerifyFleetQuery { Archive = "  " };

        // Act
        FleetException error = Assert.Throws<FleetException>(() => handler.Execute(query));

        // Assert
        Assert.Equal("invalid_params", error.Code);
        Assert.Empty(reader.Reads);
        Assert.Empty(reader.ExtractCalls);
        Assert.Empty(reader.CleanupCalls);
    }

    // Test kind: collaboration test for the read-only verify query.
    [Fact]
    public void VerifyHandlerReportsManifestChecksumAndAttachmentStatusWithoutExtracting()
    {
        // Arrange
        var reader = new StubArchiveReader(VerifyContents(attachment: true, config: true));
        var handler = new VerifyFleetHandler(reader, new BackupArchiveValidator());
        var query = new VerifyFleetQuery { Archive = "/archives/fleet.zip" };

        // Act
        VerifyFleetResult result = handler.Execute(query);

        // Assert
        Assert.Equal("/archives/fleet.zip", result.Archive);
        Assert.Equal(FleetBackupFormat.Schema, result.Schema);
        Assert.Equal(FleetBackupFormat.Format, result.Format);
        Assert.True(result.IncludesConfig);
        Assert.Equal([FleetBackupFormat.ConfigWarning], result.Warnings);
        Assert.Equal("valid", result.Status.Manifest);
        Assert.Equal("valid", result.Status.Checksums);
        Assert.Equal("valid", result.Status.Attachments);
        Assert.Equal(4, result.EntryCount);
        Assert.Equal(["attachments/T-0001/A-1"], result.Attachments);
        Assert.Equal(["/archives/fleet.zip"], reader.Reads);
        Assert.Empty(reader.ExtractCalls);
        Assert.Empty(reader.CleanupCalls);
    }

    // Test kind: state-based unit test for verify status mapping.
    [Fact]
    public void VerifyHandlerReportsNoneWhenTheArchiveHasNoAttachments()
    {
        // Arrange
        var reader = new StubArchiveReader(VerifyContents());
        var handler = new VerifyFleetHandler(reader, new BackupArchiveValidator());
        var query = new VerifyFleetQuery { Archive = "/archives/fleet.zip" };

        // Act
        VerifyFleetResult result = handler.Execute(query);

        // Assert
        Assert.Equal("none", result.Status.Attachments);
        Assert.Empty(result.Attachments);
        Assert.Empty(result.Warnings);
        Assert.Equal(["board.sqlite3", "rules.json"], result.Entries.Select(entry => entry.Path));
    }

    // Test kind: contract test for stable corrupt-bundle errors.
    [Fact]
    public void VerifyHandlerMapsCorruptChecksumsToAStableErrorWithoutExtracting()
    {
        // Arrange
        BackupArchiveContents contents = VerifyContents();
        BackupArchiveEntry[] entries = contents.Entries.ToArray();
        var rules = Array.FindIndex(entries, entry => entry.Path == "rules.json");
        entries[rules] = entries[rules] with { Content = "RULEZ"u8.ToArray() };
        var reader = new StubArchiveReader(contents with { Entries = entries });
        var handler = new VerifyFleetHandler(reader, new BackupArchiveValidator());
        var query = new VerifyFleetQuery { Archive = "/archives/corrupt.zip" };

        // Act
        FleetException error = Assert.Throws<FleetException>(() => handler.Execute(query));

        // Assert
        Assert.Equal("backup_checksum_mismatch", error.Code);
        Assert.Empty(reader.ExtractCalls);
        Assert.Empty(reader.CleanupCalls);
    }

    // Test kind: contract test for stable format-version errors.
    [Fact]
    public void VerifyHandlerMapsUnsupportedSchemasToAStableError()
    {
        // Arrange
        BackupArchiveContents contents = VerifyContents() with
        {
            ManifestBytes = Encoding.UTF8.GetBytes(
                "{\"schema\":9,\"format\":\"oc-fleet-backup\",\"includes_config\":false,"
                + "\"warnings\":[],\"entries\":[]}"),
        };
        var reader = new StubArchiveReader(contents);
        var handler = new VerifyFleetHandler(reader, new BackupArchiveValidator());
        var query = new VerifyFleetQuery { Archive = "/archives/newer.zip" };

        // Act
        FleetException error = Assert.Throws<FleetException>(() => handler.Execute(query));

        // Assert
        Assert.Equal("unsupported_backup_schema", error.Code);
        Assert.Empty(reader.ExtractCalls);
        Assert.Empty(reader.CleanupCalls);
    }

    // Test kind: contract test for archive read failure mapping.
    [Fact]
    public void VerifyHandlerPropagatesArchiveReadFailuresWithoutExtracting()
    {
        // Arrange
        var reader = new StubArchiveReader(VerifyContents())
        {
            ReadFailure = new FleetException("archive is not a readable zip", "backup_read_failed"),
        };
        var handler = new VerifyFleetHandler(reader, new BackupArchiveValidator());
        var query = new VerifyFleetQuery { Archive = "/archives/broken.zip" };

        // Act
        FleetException error = Assert.Throws<FleetException>(() => handler.Execute(query));

        // Assert
        Assert.Equal("backup_read_failed", error.Code);
        Assert.Empty(reader.ExtractCalls);
        Assert.Empty(reader.CleanupCalls);
    }

    // Test kind: contract test for verify over a real archive.
    [Fact]
    public void VerifyWrapperReportsARealArchiveWithoutModifyingTheTarget()
    {
        // Arrange
        using var temp = new TempDirectory();
        var archive = WriteValidArchive(temp);
        var target = Path.Combine(temp.Root, "target");
        Directory.CreateDirectory(target);
        var marker = Path.Combine(target, "local.txt");
        File.WriteAllText(marker, "keep");
        var handler = new VerifyFleetHandler(new ZipBackupArchiveReader(), new BackupArchiveValidator());

        // Act
        VerifyFleetResult result = FleetBackupVerify.Execute(archive, handler);

        // Assert
        Assert.Equal(archive, result.Archive);
        Assert.Equal(FleetBackupFormat.Schema, result.Schema);
        Assert.Equal(FleetBackupFormat.Format, result.Format);
        Assert.Equal("valid", result.Status.Manifest);
        Assert.Equal("valid", result.Status.Checksums);
        Assert.Equal("none", result.Status.Attachments);
        Assert.Equal(["board.sqlite3", "rules.json"], result.Entries.Select(entry => entry.Path));
        Assert.Equal("keep", File.ReadAllText(marker));
        Assert.Equal(
            ["local.txt"],
            Directory.GetFileSystemEntries(target).Select(path => Path.GetFileName(path)!).ToArray());
    }

    // Test kind: collaboration test pinning CLI export dispatch.
    [Fact]
    public void CliBackupQueryAdapterExportDelegatesToTheExportHandler()
    {
        // Arrange
        var source = new StubBackupSource();
        var snapshot = new StubSnapshotPort();
        var attachments = new StubAttachmentReader();
        var writer = new StubArchiveWriter();
        var locks = new StubLock();
        var journal = new StubJournal();
        var adapter = new FleetBackupQueryAdapter(
            new ExportFleetHandler(source, snapshot, attachments),
            new VerifyFleetHandler(new StubArchiveReader(VerifyContents()), new BackupArchiveValidator()),
            writer,
            locks,
            journal);

        // Act
        ExportFleetResult result = adapter.Export("/repo", "/exports/archive.zip", includeConfig: false);

        // Assert
        Assert.Equal("/exports/archive.zip", result.Archive);
        Assert.Equal(FleetBackupFormat.Schema, result.Schema);
        Assert.Equal([("/repo", false)], source.Calls);
        Assert.Equal(["/repo"], snapshot.Calls);
        Assert.Equal(["/repo"], attachments.Calls);
        Assert.Equal("/exports/archive.zip", Assert.Single(writer.Calls).Destination);
        Assert.Equal(["/repo"], locks.Acquired);
        Assert.Equal(1, locks.Released);
        Assert.Equal(["/repo"], journal.ReadCalls);
    }

    // Test kind: contract test proving CLI verify performs no writes.
    [Fact]
    public void CliBackupQueryAdapterVerifyDelegatesWithoutWriterOrLock()
    {
        // Arrange
        var reader = new StubArchiveReader(VerifyContents(attachment: true));
        var writer = new StubArchiveWriter();
        var locks = new StubLock();
        var journal = new StubJournal();
        var adapter = new FleetBackupQueryAdapter(
            new ExportFleetHandler(new StubBackupSource(), new StubSnapshotPort(), new StubAttachmentReader()),
            new VerifyFleetHandler(reader, new BackupArchiveValidator()),
            writer,
            locks,
            journal);

        // Act
        VerifyFleetResult result = adapter.Verify("/exports/archive.zip");

        // Assert
        Assert.Equal("valid", result.Status.Attachments);
        Assert.Equal(["attachments/T-0001/A-1"], result.Attachments);
        Assert.Equal(["/exports/archive.zip"], reader.Reads);
        Assert.Empty(reader.ExtractCalls);
        Assert.Empty(reader.CleanupCalls);
        Assert.Empty(writer.Calls);
        Assert.Empty(locks.Acquired);
        Assert.Empty(journal.ReadCalls);
    }

    // Test kind: collaboration test pinning CLI import dispatch.
    [Fact]
    public void CliBackupCommandAdapterImportDelegatesToTheImportHandler()
    {
        // Arrange
        var reader = new StubArchiveReader(VerifyContents());
        var staged = new StubStagedBoardValidator();
        var target = new StubImportTarget();
        var locks = new StubLock();
        var adapter = new FleetBackupCommandAdapter(
            new ImportFleetHandler(reader, new BackupArchiveValidator(), staged, target, locks),
            new RestoreFleetHandler(
                reader,
                new BackupArchiveValidator(),
                staged,
                new StubReplaceTarget(),
                new StubLock()));

        // Act
        ImportFleetResult result = adapter.Import("/repo", "/imports/archive.zip");

        // Assert
        Assert.Equal("/imports/archive.zip", result.Archive);
        Assert.Equal(["/imports/archive.zip"], reader.Reads);
        Assert.Equal([FleetRoot.BackupStagingPath("/repo")], staged.StagingRoots);
        Assert.Equal("/repo", Assert.Single(target.Applied).Root);
        Assert.Equal(["/repo"], locks.Acquired);
        Assert.Equal(1, locks.Released);
    }

    // Test kind: contract test pinning CLI replace dispatch.
    [Fact]
    public void CliBackupCommandAdapterReplaceDelegatesToTheRestoreHandlerWithReplaceEnabled()
    {
        // Arrange
        var reader = new StubArchiveReader(VerifyContents());
        var staged = new StubStagedBoardValidator();
        var replaceTarget = new StubReplaceTarget
        {
            State = new BackupImportTargetState { BoardExists = true, DurableStateExists = true },
        };
        var locks = new StubLock();
        var adapter = new FleetBackupCommandAdapter(
            new ImportFleetHandler(reader, new BackupArchiveValidator(), staged, new StubImportTarget(), new StubLock()),
            new RestoreFleetHandler(reader, new BackupArchiveValidator(), staged, replaceTarget, locks));

        // Act
        ImportFleetResult result = adapter.Replace("/repo", "/imports/archive.zip");

        // Assert
        Assert.Equal("/imports/archive.zip", result.Archive);
        Assert.Equal(["/repo"], replaceTarget.Recovered);
        Assert.Equal(["/repo"], replaceTarget.Inspected);
        Assert.Equal("/repo", Assert.Single(replaceTarget.Applied).Root);
        Assert.Equal(["/repo"], locks.Acquired);
        Assert.Equal(1, locks.Released);
    }

    // Test kind: collaboration test for engine backup verification.
    [Fact]
    public void EngineBackupPortVerifyFailsStablyWhenNoVerifierIsConfigured()
    {
        // Arrange
        var port = new FleetBackupPort(
            new ExportFleetHandler(new StubBackupSource(), new StubSnapshotPort(), new StubAttachmentReader()),
            new StubArchiveWriter(),
            "/repo");

        // Act
        FleetException error = Assert.Throws<FleetException>(() => port.Verify("/archives/archive.zip"));

        // Assert
        Assert.Equal("backup_unavailable", error.Code);
    }

    // Test kind: collaboration test for engine backup verification.
    [Fact]
    public void EngineBackupPortVerifyDelegatesToTheConfiguredVerifyHandler()
    {
        // Arrange
        var reader = new StubArchiveReader(VerifyContents(attachment: true));
        var port = new FleetBackupPort(
            new ExportFleetHandler(new StubBackupSource(), new StubSnapshotPort(), new StubAttachmentReader()),
            new StubArchiveWriter(),
            "/repo",
            verify: new VerifyFleetHandler(reader, new BackupArchiveValidator()));

        // Act
        VerifyFleetResult result = port.Verify("/archives/archive.zip");

        // Assert
        Assert.Equal("valid", result.Status.Manifest);
        Assert.Equal(["attachments/T-0001/A-1"], result.Attachments);
        Assert.Equal(["/archives/archive.zip"], reader.Reads);
        Assert.Empty(reader.ExtractCalls);
        Assert.Empty(reader.CleanupCalls);
    }

    // Test kind: true external-boundary integration test at the engine composition root.
    [Fact]
    public void EngineVerifyOnlyReportsStatusWithoutWritingToTheTarget()
    {
        // Arrange
        using var temp = new TempDirectory();
        var target = Path.Combine(temp.Root, "target");
        Directory.CreateDirectory(target);
        var archive = WriteValidArchive(temp, attachment: true);
        IEngine engine = CreateBackupEngine(target);
        using var parameters = JsonDocument.Parse(
            JsonSerializer.Serialize(new { archive, verify_only = true }));

        // Act
        var result = engine.Dispatch("import", parameters.RootElement);
        var json = JsonElement.Parse(JsonSerializer.Serialize(result, FleetJson.Options));

        // Assert
        Assert.Equal("valid", json.GetProperty("status").GetProperty("manifest").GetString());
        Assert.Equal("valid", json.GetProperty("status").GetProperty("checksums").GetString());
        Assert.Equal("valid", json.GetProperty("status").GetProperty("attachments").GetString());
        Assert.Equal(
            ["attachments/T-0001/A-1"],
            json.GetProperty("attachments").EnumerateArray().Select(item => item.GetString()!).ToArray());
        Assert.Empty(Directory.GetFileSystemEntries(target));
    }

    // Test kind: collaboration test for missing engine verifier.
    [Fact]
    public void EngineVerifyOnlyFailsStablyWithoutAVerifyCapableBackupPort()
    {
        // Arrange
        using var temp = new TempDirectory();
        var target = Path.Combine(temp.Root, "target");
        Directory.CreateDirectory(target);
        var backup = new StubExportOnlyBackupPort();
        var import = new StubEngineImportPort();
        IEngine engine = CreateBackupEngine(target, backup, import);
        using var parameters = JsonDocument.Parse("""{"archive":"/imports/archive.zip","verify_only":true}""");

        // Act
        FleetException error = Assert.Throws<FleetException>(() => engine.Dispatch("import", parameters.RootElement));

        // Assert
        Assert.Equal("backup_unavailable", error.Code);
        Assert.Empty(import.Calls);
        Assert.Empty(backup.Calls);
    }

    // Test kind: contract test pinning the engine tool verify schema.
    [Fact]
    public void EngineToolVerifyOnlyRoutesThroughTheGenericToolPipeline()
    {
        // Arrange
        using var temp = new TempDirectory();
        var target = Path.Combine(temp.Root, "target");
        Directory.CreateDirectory(target);
        var archive = WriteValidArchive(temp);
        IEngine engine = CreateBackupEngine(target);
        using var parameters = JsonDocument.Parse(
            JsonSerializer.Serialize(new
            {
                name = "fleet_import",
                session = "ses_verify",
                input = new { archive, verify_only = true },
            }));

        // Act
        var result = engine.Dispatch("tool", parameters.RootElement);
        var json = JsonElement.Parse(JsonSerializer.Serialize(result, FleetJson.Options));
        using var content = JsonDocument.Parse(json.GetProperty("content").GetString()!);

        // Assert
        Assert.Equal("valid", content.RootElement.GetProperty("status").GetProperty("manifest").GetString());
        Assert.Equal("valid", content.RootElement.GetProperty("status").GetProperty("checksums").GetString());
        Assert.Equal("none", content.RootElement.GetProperty("status").GetProperty("attachments").GetString());
        Assert.Empty(Directory.GetFileSystemEntries(target));
    }

    // Test kind: contract test for the archive reader adapter.
    [Fact]
    public void ArchiveReaderReadsManifestAndPayloadEntriesFromARealArchive()
    {
        // Arrange
        using var temp = new TempDirectory();
        BackupArchiveEntry[] entries =
        [
            new("rules.json", "rules"u8.ToArray()),
            new("board.sqlite3", "board"u8.ToArray()),
        ];
        ExportFleetPlan plan = BackupArchivePlan.Create(entries, includesConfig: false, warnings: []);
        var archive = Path.Combine(temp.Root, "fleet.zip");
        new ZipBackupArchive().Write(archive, plan);
        var reader = new ZipBackupArchiveReader();

        // Act
        BackupArchiveContents contents = reader.Read(archive);

        // Assert
        Assert.Equal(plan.ManifestBytes, contents.ManifestBytes);
        Assert.Equal(["board.sqlite3", "rules.json"], contents.Entries.Select(entry => entry.Path));
        Assert.Equal("board"u8.ToArray(), contents.Entries[0].Content);
    }

    // Test kind: contract test for the archive reader extractor.
    [Fact]
    public void ArchiveReaderExtractsPlannedEntriesUnderTheStagingRoot()
    {
        // Arrange
        using var temp = new TempDirectory();
        var staging = Path.Combine(temp.Root, "staging");
        ExportFleetPlan exportPlan = BackupArchivePlan.Create(
            [
                new BackupArchiveEntry("board.sqlite3", "board"u8.ToArray()),
                new BackupArchiveEntry("attachments/T-0001/A-1", "bytes"u8.ToArray()),
            ],
            includesConfig: false,
            warnings: []);
        var plan = new BackupImportPlan
        {
            Manifest = exportPlan.Manifest,
            Entries = exportPlan.Entries,
        };
        var reader = new ZipBackupArchiveReader();

        // Act
        reader.Extract(plan, staging);

        // Assert
        Assert.Equal("board", File.ReadAllText(Path.Combine(staging, "board.sqlite3")));
        Assert.Equal("bytes", File.ReadAllText(Path.Combine(staging, "attachments", "T-0001", "A-1")));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                File.GetUnixFileMode(staging));
        }
    }

    // Test kind: contract test at the real filesystem boundary for the archive extractor.
    [Fact]
    public void ArchiveReaderExtractRestrictsTheStagingParentDirectoryToTheOwner()
    {
        // Arrange
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var temp = new TempDirectory();
        var parent = Path.Combine(temp.Root, "staging-parent");
        var staging = Path.Combine(parent, "staging");
        ExportFleetPlan exportPlan = BackupArchivePlan.Create(
            [new BackupArchiveEntry("board.sqlite3", "board"u8.ToArray())],
            includesConfig: false,
            warnings: []);
        var plan = new BackupImportPlan
        {
            Manifest = exportPlan.Manifest,
            Entries = exportPlan.Entries,
        };
        var reader = new ZipBackupArchiveReader();

        // Act
        reader.Extract(plan, staging);

        // Assert
        const UnixFileMode expected = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        Assert.Equal(expected, File.GetUnixFileMode(parent));
        Assert.Equal(expected, File.GetUnixFileMode(staging));
    }

    // Test kind: collaboration test between the extractor and its
    // filesystem port. Extraction must route all staging work through the port.
    [Fact]
    public void ArchiveReaderExtractRoutesStagingWorkThroughTheInjectedPort()
    {
        // Arrange
        using var temp = new TempDirectory();
        var staging = Path.Combine(temp.Root, "staging");
        Directory.CreateDirectory(staging);
        var files = new RecordingBackupFileSystem();
        ExportFleetPlan exportPlan = BackupArchivePlan.Create(
            [
                new BackupArchiveEntry("board.sqlite3", "board"u8.ToArray()),
                new BackupArchiveEntry("attachments/T-0001/A-1", "bytes"u8.ToArray()),
            ],
            includesConfig: false,
            warnings: []);
        var plan = new BackupImportPlan
        {
            Manifest = exportPlan.Manifest,
            Entries = exportPlan.Entries,
        };
        var reader = new ZipBackupArchiveReader(new BackupLimits(), files);

        // Act
        reader.Extract(plan, staging);

        // Assert
        Assert.Contains($"directory-exists:{staging}", files.Calls);
        Assert.Contains($"delete-directory:{staging}", files.Calls);
        Assert.Contains($"create-private-directory:{Path.GetDirectoryName(staging)!}", files.Calls);
        Assert.Contains($"create-private-directory:{staging}", files.Calls);
        Assert.Contains(
            $"create-directory:{Path.GetDirectoryName(Path.Combine(staging, "board.sqlite3"))!}",
            files.Calls);
        Assert.Contains($"write-bytes:{Path.Combine(staging, "board.sqlite3")}", files.Calls);
        Assert.Contains(
            $"write-bytes:{Path.Combine(staging, "attachments", "T-0001", "A-1")}",
            files.Calls);
    }

    // Test kind: contract test for the archive reader cleanup.
    [Fact]
    public void ArchiveReaderCleanupRemovesTheStagingTreeAndIgnoresMissingTrees()
    {
        // Arrange
        using var temp = new TempDirectory();
        var staging = Path.Combine(temp.Root, "staging");
        Directory.CreateDirectory(Path.Combine(staging, "nested"));
        File.WriteAllText(Path.Combine(staging, "nested", "file.txt"), "x");
        var reader = new ZipBackupArchiveReader();

        // Act
        reader.CleanupStaging(staging);

        // Assert
        Assert.False(Directory.Exists(staging));
    }

    // Test kind: contract test for the archive reader cleanup.
    [Fact]
    public void ArchiveReaderCleanupAcceptsAnAbsentStagingTree()
    {
        // Arrange
        using var temp = new TempDirectory();
        var staging = Path.Combine(temp.Root, "missing");
        var reader = new ZipBackupArchiveReader();

        // Act
        Exception exception = Record.Exception(() => reader.CleanupStaging(staging));

        // Assert
        Assert.Null(exception);
    }

    // Test kind: contract test for the archive reader cleanup.
    [Fact]
    public void ArchiveReaderCleanupWrapsDeletionFailures()
    {
        // Arrange
        using var temp = new TempDirectory();
        var staging = Path.Combine(temp.Root, "staging");
        Directory.CreateDirectory(staging);
        var reader = new ZipBackupArchiveReader(new BackupLimits(), new FailingCleanupFileSystem());

        // Act
        FleetException error = Assert.Throws<FleetException>(() => reader.CleanupStaging(staging));

        // Assert
        Assert.Equal("backup_cleanup_failed", error.Code);
        Assert.Contains("injected cleanup failure", error.Message, StringComparison.Ordinal);
    }

    // Test kind: contract test for the archive reader cleanup.
    [Fact]
    public void ArchiveReaderExtractPreservesTheOriginalFailureWhenCleanupFails()
    {
        // Arrange
        using var temp = new TempDirectory();
        var staging = Path.Combine(temp.Root, "staging");
        var plan = new BackupImportPlan
        {
            Manifest = new BackupManifest(),
            Entries = [new BackupArchiveEntry("../escape", "x"u8.ToArray())],
        };
        var reader = new ZipBackupArchiveReader(new BackupLimits(), new FailingCleanupFileSystem());

        // Act
        FleetException error = Assert.Throws<FleetException>(() => reader.Extract(plan, staging));

        // Assert
        Assert.Equal("invalid_backup_entry", error.Code);
    }

    // Test kind: contract test for the archive reader adapter.
    [Fact]
    public void ArchiveReaderRejectsABlankArchivePath()
    {
        // Arrange
        var reader = new ZipBackupArchiveReader();

        // Act
        FleetException error = Assert.Throws<FleetException>(() => reader.Read("  "));

        // Assert
        Assert.Equal("invalid_params", error.Code);
    }

    // Test kind: contract test for the archive reader adapter.
    [Fact]
    public void ArchiveReaderRejectsABlankStagingRoot()
    {
        // Arrange
        var reader = new ZipBackupArchiveReader();
        ExportFleetPlan exportPlan = BackupArchivePlan.Create(
            [new BackupArchiveEntry("board.sqlite3", "board"u8.ToArray())],
            includesConfig: false,
            warnings: []);
        var plan = new BackupImportPlan { Manifest = exportPlan.Manifest, Entries = exportPlan.Entries };

        // Act
        FleetException error = Assert.Throws<FleetException>(() => reader.Extract(plan, "  "));

        // Assert
        Assert.Equal("invalid_params", error.Code);
    }

    // Test kind: contract test for the archive reader adapter.
    [Fact]
    public void ArchiveReaderCleanupRejectsABlankStagingRoot()
    {
        // Arrange
        var reader = new ZipBackupArchiveReader();

        // Act
        FleetException error = Assert.Throws<FleetException>(() => reader.CleanupStaging("  "));

        // Assert
        Assert.Equal("invalid_params", error.Code);
    }

    // Test kind: contract test for the archive reader adapter.
    [Fact]
    public void ArchiveReaderWrapsNonZipFilesAsReadFailures()
    {
        // Arrange
        using var temp = new TempDirectory();
        var archive = Path.Combine(temp.Root, "not.zip");
        File.WriteAllText(archive, "not a zip file");
        var reader = new ZipBackupArchiveReader();

        // Act
        FleetException error = Assert.Throws<FleetException>(() => reader.Read(archive));

        // Assert
        Assert.Equal("backup_read_failed", error.Code);
    }

    // Test kind: contract test for the archive reader adapter.
    [Fact]
    public void ArchiveReaderRejectsAnArchiveWithoutManifest()
    {
        // Arrange
        using var temp = new TempDirectory();
        var archive = Path.Combine(temp.Root, "missing-manifest.zip");
        WriteZip(archive, ("rules.json", "rules"u8.ToArray(), 0));
        var reader = new ZipBackupArchiveReader();

        // Act
        FleetException error = Assert.Throws<FleetException>(() => reader.Read(archive));

        // Assert
        Assert.Equal("invalid_backup_manifest", error.Code);
    }

    // Test kind: contract test for the archive reader adapter.
    [Theory]
    [InlineData("path")]
    [InlineData("directory")]
    [InlineData("symlink")]
    public void ArchiveReaderRejectsUnsafeArchiveEntries(string kind)
    {
        // Arrange
        using var temp = new TempDirectory();
        var archive = Path.Combine(temp.Root, $"{kind}.zip");
        if (kind == "path")
        {
            WriteZip(archive, ("../escape.txt", "x"u8.ToArray(), 0));
        }
        else if (kind == "directory")
        {
            WriteZip(archive, ("folder", "x"u8.ToArray(), 0x4000 << 16));
        }
        else
        {
            WriteZip(archive, ("link", "target"u8.ToArray(), unchecked((int)(0xA000u << 16))));
        }

        var reader = new ZipBackupArchiveReader();

        // Act
        FleetException error = Assert.Throws<FleetException>(() => reader.Read(archive));

        // Assert
        Assert.Equal("invalid_backup_entry", error.Code);
    }

    // Test kind: contract test for the archive reader adapter.
    [Fact]
    public void ArchiveReaderRejectsDuplicateZipEntryNames()
    {
        // Arrange
        using var temp = new TempDirectory();
        var archive = Path.Combine(temp.Root, "duplicate.zip");
        using (FileStream stream = File.Create(archive))
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
        {
            WriteEntry(zip, "rules.json", "one"u8.ToArray());
            WriteEntry(zip, "rules.json", "two"u8.ToArray());
        }

        var reader = new ZipBackupArchiveReader();

        // Act
        FleetException error = Assert.Throws<FleetException>(() => reader.Read(archive));

        // Assert
        Assert.Equal("invalid_backup_entry", error.Code);
    }

    // Test kind: contract test for the archive reader adapter.
    [Fact]
    public void ArchiveReaderRejectsTooManyZipEntries()
    {
        // Arrange
        using var temp = new TempDirectory();
        var archive = Path.Combine(temp.Root, "many.zip");
        WriteZip(
            archive,
            ("manifest.json", "{}"u8.ToArray(), 0),
            ("rules.json", "a"u8.ToArray(), 0),
            ("RULES.md", "b"u8.ToArray(), 0));
        var reader = new ZipBackupArchiveReader(new BackupLimits { MaxEntries = 1 });

        // Act
        FleetException error = Assert.Throws<FleetException>(() => reader.Read(archive));

        // Assert
        Assert.Equal("backup_limit_exceeded", error.Code);
    }

    // Test kind: state-based unit test for the archive reader's bounded copy.
    [Fact]
    public void ArchiveReaderAbortsWhenAStreamExceedsTheEntryByteLimit()
    {
        // Arrange
        using var source = new MemoryStream("abcdefgh"u8.ToArray());

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => ZipBackupArchiveReader.ReadEntry(source, "rules.json", 4));

        // Assert
        Assert.Equal("backup_limit_exceeded", error.Code);
        Assert.Contains("rules.json", error.Message, StringComparison.Ordinal);
    }

    // Test kind: contract test for the archive reader adapter.
    [Fact]
    public void ArchiveReaderRejectsAnOversizedZipEntry()
    {
        // Arrange
        using var temp = new TempDirectory();
        var archive = Path.Combine(temp.Root, "large.zip");
        WriteZip(archive, ("rules.json", "abc"u8.ToArray(), 0));
        var reader = new ZipBackupArchiveReader(new BackupLimits { MaxEntryBytes = 2 });

        // Act
        FleetException error = Assert.Throws<FleetException>(() => reader.Read(archive));

        // Assert
        Assert.Equal("backup_limit_exceeded", error.Code);
    }

    // Test kind: contract test for the archive reader adapter.
    [Fact]
    public void ArchiveReaderRejectsATotalSizeOverflow()
    {
        // Arrange
        using var temp = new TempDirectory();
        var archive = Path.Combine(temp.Root, "total.zip");
        WriteZip(
            archive,
            ("rules.json", "ab"u8.ToArray(), 0),
            ("RULES.md", "cd"u8.ToArray(), 0));
        var reader = new ZipBackupArchiveReader(
            new BackupLimits { MaxEntryBytes = 10, MaxTotalBytes = 3 });

        // Act
        FleetException error = Assert.Throws<FleetException>(() => reader.Read(archive));

        // Assert
        Assert.Equal("backup_limit_exceeded", error.Code);
    }

    // Test kind: contract test for the archive reader extractor.
    [Fact]
    public void ArchiveReaderExtractReplacesAnExistingStaleStagingTree()
    {
        // Arrange
        using var temp = new TempDirectory();
        var staging = Path.Combine(temp.Root, "staging");
        Directory.CreateDirectory(staging);
        File.WriteAllText(Path.Combine(staging, "stale.txt"), "stale");
        ExportFleetPlan exportPlan = BackupArchivePlan.Create(
            [new BackupArchiveEntry("board.sqlite3", "board"u8.ToArray())],
            includesConfig: false,
            warnings: []);
        var plan = new BackupImportPlan { Manifest = exportPlan.Manifest, Entries = exportPlan.Entries };
        var reader = new ZipBackupArchiveReader();

        // Act
        reader.Extract(plan, staging);

        // Assert
        Assert.False(File.Exists(Path.Combine(staging, "stale.txt")));
        Assert.Equal("board", File.ReadAllText(Path.Combine(staging, "board.sqlite3")));
    }

    // Test kind: contract test for the archive reader extractor.
    [Fact]
    public void ArchiveReaderExtractRejectsAnUnsafePlanEntryAndCleansStaging()
    {
        // Arrange
        using var temp = new TempDirectory();
        var staging = Path.Combine(temp.Root, "staging");
        var plan = new BackupImportPlan
        {
            Manifest = new BackupManifest(),
            Entries = [new BackupArchiveEntry("../escape", "x"u8.ToArray())],
        };
        var reader = new ZipBackupArchiveReader();

        // Act
        FleetException error = Assert.Throws<FleetException>(() => reader.Extract(plan, staging));

        // Assert
        Assert.Equal("invalid_backup_entry", error.Code);
        Assert.False(Directory.Exists(staging));
    }

    // Test kind: contract test for the archive extractor adapter.
    [Fact]
    public void ArchiveReaderExtractRejectsDuplicatePlanEntries()
    {
        // Arrange
        using var temp = new TempDirectory();
        var staging = Path.Combine(temp.Root, "staging");
        var entry = new BackupArchiveEntry("rules.json", "x"u8.ToArray());
        var plan = new BackupImportPlan
        {
            Manifest = new BackupManifest(),
            Entries = [entry, entry],
        };
        var reader = new ZipBackupArchiveReader();

        // Act
        FleetException error = Assert.Throws<FleetException>(() => reader.Extract(plan, staging));

        // Assert
        Assert.Equal("invalid_backup_entry", error.Code);
        Assert.False(Directory.Exists(staging));
    }

    // Test kind: contract test for the archive extractor adapter.
    [Fact]
    public void ArchiveReaderExtractRejectsAnEntryWithoutContent()
    {
        // Arrange
        using var temp = new TempDirectory();
        var staging = Path.Combine(temp.Root, "staging");
        var plan = new BackupImportPlan
        {
            Manifest = new BackupManifest(),
            Entries = [new BackupArchiveEntry("rules.json", null!)],
        };
        var reader = new ZipBackupArchiveReader();

        // Act
        FleetException error = Assert.Throws<FleetException>(() => reader.Extract(plan, staging));

        // Assert
        Assert.Equal("invalid_backup_entry", error.Code);
        Assert.False(Directory.Exists(staging));
    }

    // Test kind: contract test for the archive extractor adapter.
    [Fact]
    public void ArchiveReaderExtractWrapsIoFailuresAndCleansUp()
    {
        // Arrange
        using var temp = new TempDirectory();
        var stagingFile = Path.Combine(temp.Root, "staging-file");
        File.WriteAllText(stagingFile, "occupied");
        ExportFleetPlan exportPlan = BackupArchivePlan.Create(
            [new BackupArchiveEntry("board.sqlite3", "board"u8.ToArray())],
            includesConfig: false,
            warnings: []);
        var plan = new BackupImportPlan { Manifest = exportPlan.Manifest, Entries = exportPlan.Entries };
        var reader = new ZipBackupArchiveReader();

        // Act
        FleetException error = Assert.Throws<FleetException>(() => reader.Extract(plan, stagingFile));

        // Assert
        Assert.Equal("backup_extract_failed", error.Code);
        Assert.True(File.Exists(stagingFile));
    }

    // Test kind: contract test at the real filesystem boundary.
    [Fact]
    public void BackupFileSystemMoveFallsBackToCopyWhenRenameFails()
    {
        // Arrange
        using var temp = new TempDirectory();
        var source = Path.Combine(temp.Root, "source.bin");
        var destination = Path.Combine(temp.Root, "destination.bin");
        var bytes = Enumerable.Range(0, 10_000).Select(static value => (byte)(value % 251)).ToArray();
        File.WriteAllBytes(source, bytes);
        var files = new SystemBackupFileSystem(static (_, _) => throw new IOException("cross-device link"));

        // Act
        files.Move(source, destination);

        // Assert
        Assert.Equal(bytes, File.ReadAllBytes(destination));
        Assert.False(File.Exists(source));
    }

    // Test kind: contract test at the real filesystem boundary.
    [Fact]
    public void BackupFileSystemMoveRefusesToOverwriteAnExistingDestination()
    {
        // Arrange
        using var temp = new TempDirectory();
        var source = Path.Combine(temp.Root, "source.bin");
        var destination = Path.Combine(temp.Root, "destination.bin");
        File.WriteAllText(source, "new bytes");
        File.WriteAllText(destination, "existing bytes");
        var files = new SystemBackupFileSystem();

        // Act
        IOException error = Assert.ThrowsAny<IOException>(() => files.Move(source, destination));

        // Assert
        Assert.NotNull(error.Message);
        Assert.Equal("new bytes", File.ReadAllText(source));
        Assert.Equal("existing bytes", File.ReadAllText(destination));
    }

    // Test kind: contract test at the real filesystem boundary.
    [Fact]
    public void BackupFileSystemMoveFailurePreservesTheSourceAndSwallowsCleanupErrors()
    {
        // Arrange
        using var temp = new TempDirectory();
        var source = Path.Combine(temp.Root, "source.bin");
        var destination = Path.Combine(temp.Root, "missing", "destination.bin");
        var bytes = "source bytes"u8.ToArray();
        File.WriteAllBytes(source, bytes);
        var files = new SystemBackupFileSystem(
            static (_, _) => throw new IOException("cross-device link"),
            static _ => throw new InvalidOperationException("injected cleanup failure"));

        // Act
        Exception error = Assert.ThrowsAny<Exception>(() => files.Move(source, destination));

        // Assert
        Assert.IsNotType<InvalidOperationException>(error);
        Assert.DoesNotContain("injected cleanup failure", error.Message, StringComparison.Ordinal);
        Assert.Equal(bytes, File.ReadAllBytes(source));
        Assert.False(File.Exists(destination));
    }

    // Test kind: contract test at the real filesystem boundary.
    [Fact]
    public void BackupFileSystemMoveFailureLeavesNoPartialDestination()
    {
        // Arrange
        using var temp = new TempDirectory();
        var source = Path.Combine(temp.Root, "source.bin");
        var destination = Path.Combine(temp.Root, "missing", "destination.bin");
        var bytes = "source bytes"u8.ToArray();
        File.WriteAllBytes(source, bytes);
        var files = new SystemBackupFileSystem(static (_, _) => throw new IOException("cross-device link"));

        // Act
        DirectoryNotFoundException error = Assert.Throws<DirectoryNotFoundException>(() => files.Move(source, destination));

        // Assert
        Assert.Equal(bytes, File.ReadAllBytes(source));
        Assert.False(File.Exists(destination));
        Assert.NotNull(error.Message);
    }

    // Test kind: contract test at the real filesystem boundary.
    [Fact]
    public void BackupFileSystemMoveFallbackCleanupRemovesAPartialDestination()
    {
        // Arrange
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var temp = new TempDirectory();
        var sourceDirectory = Path.Combine(temp.Root, "source");
        var destinationDirectory = Path.Combine(temp.Root, "destination");
        Directory.CreateDirectory(sourceDirectory);
        Directory.CreateDirectory(destinationDirectory);
        var source = Path.Combine(sourceDirectory, "source.bin");
        var destination = Path.Combine(destinationDirectory, "destination.bin");
        var bytes = "source bytes"u8.ToArray();
        File.WriteAllBytes(source, bytes);
        var files = new SystemBackupFileSystem(static (_, _) => throw new IOException("cross-device link"));
        UnixFileMode originalMode = File.GetUnixFileMode(sourceDirectory);
        try
        {
            File.SetUnixFileMode(
                sourceDirectory,
                UnixFileMode.UserRead | UnixFileMode.UserExecute);

            // Act
            Exception error = Assert.ThrowsAny<Exception>(() => files.Move(source, destination));

            // Assert
            Assert.NotNull(error.Message);
            Assert.Equal(bytes, File.ReadAllBytes(source));
            Assert.False(File.Exists(destination));
        }
        finally
        {
            File.SetUnixFileMode(sourceDirectory, originalMode);
        }
    }

    // Test kind: contract test at the real SQLite staging boundary.
    [Fact]
    public void StagedBoardValidatorAcceptsAValidBoardAndMatchingAttachment()
    {
        // Arrange
        using var temp = new TempDirectory();
        var bytes = "attachment bytes"u8.ToArray();
        CreateStagingBoard(temp.Root);
        InsertAttachment(temp.Root, "T-0001", "A-1", bytes);
        WriteStagedBytes(temp.Root, "attachments/T-0001/A-1", bytes);
        BackupImportPlan plan = ImportPlan(AttachmentEntry("T-0001", "A-1", bytes));
        var validator = new SqliteBackupStagedBoardValidator();

        // Act
        Exception exception = Record.Exception(() => validator.Validate(temp.Root, plan));

        // Assert
        Assert.Null(exception);
    }

    // Test kind: contract test at the real SQLite staging boundary.
    [Fact]
    public void StagedBoardValidatorAcceptsALegacyBoardWithoutAttachmentsTable()
    {
        // Arrange
        using var temp = new TempDirectory();
        CreateStagingBoard(temp.Root);
        ExecuteSql(Path.Combine(temp.Root, "board.sqlite3"), "DROP TABLE attachments");
        var plan = new BackupImportPlan { Manifest = new BackupManifest(), Entries = [] };
        var validator = new SqliteBackupStagedBoardValidator();

        // Act
        Exception exception = Record.Exception(() => validator.Validate(temp.Root, plan));

        // Assert
        Assert.Null(exception);
    }

    // Test kind: contract test at the real SQLite staging boundary.
    [Fact]
    public void StagedBoardValidatorAcceptsLegacyMetaWithoutSchemaVersion()
    {
        // Arrange
        using var temp = new TempDirectory();
        CreateStagingBoard(temp.Root);
        ExecuteSql(Path.Combine(temp.Root, "board.sqlite3"), "DELETE FROM meta WHERE key = 'schema'");
        var plan = new BackupImportPlan { Manifest = new BackupManifest(), Entries = [] };
        var validator = new SqliteBackupStagedBoardValidator();

        // Act
        Exception exception = Record.Exception(() => validator.Validate(temp.Root, plan));

        // Assert
        Assert.Null(exception);
    }

    // Test kind: contract test at the real SQLite staging boundary.
    [Fact]
    public void StagedBoardValidatorAcceptsBlankSchemaMetaAsLegacy()
    {
        // Arrange
        using var temp = new TempDirectory();
        CreateStagingBoard(temp.Root);
        ExecuteSql(Path.Combine(temp.Root, "board.sqlite3"), "UPDATE meta SET value = '  ' WHERE key = 'schema'");
        var plan = new BackupImportPlan { Manifest = new BackupManifest(), Entries = [] };
        var validator = new SqliteBackupStagedBoardValidator();

        // Act
        Exception exception = Record.Exception(() => validator.Validate(temp.Root, plan));

        // Assert
        Assert.Null(exception);
    }

    // Test kind: contract test at the real SQLite staging boundary.
    [Fact]
    public void StagedBoardValidatorRejectsABlankStagingRoot()
    {
        // Arrange
        var validator = new SqliteBackupStagedBoardValidator();
        var plan = new BackupImportPlan { Manifest = new BackupManifest(), Entries = [] };

        // Act
        FleetException error = Assert.Throws<FleetException>(() => validator.Validate("  ", plan));

        // Assert
        Assert.Equal("invalid_params", error.Code);
    }

    // Test kind: contract test at the real SQLite staging boundary.
    [Fact]
    public void StagedBoardValidatorRejectsAMissingBoardFile()
    {
        // Arrange
        using var temp = new TempDirectory();
        var validator = new SqliteBackupStagedBoardValidator();
        var plan = new BackupImportPlan { Manifest = new BackupManifest(), Entries = [] };

        // Act
        FleetException error = Assert.Throws<FleetException>(() => validator.Validate(temp.Root, plan));

        // Assert
        Assert.Equal("invalid_backup_board", error.Code);
    }

    // Test kind: contract test at the real SQLite staging boundary.
    [Fact]
    public void StagedBoardValidatorRejectsCorruptSqliteFiles()
    {
        // Arrange
        using var temp = new TempDirectory();
        File.WriteAllText(Path.Combine(temp.Root, "board.sqlite3"), "not a database");
        var validator = new SqliteBackupStagedBoardValidator();
        var plan = new BackupImportPlan { Manifest = new BackupManifest(), Entries = [] };

        // Act
        FleetException error = Assert.Throws<FleetException>(() => validator.Validate(temp.Root, plan));

        // Assert
        Assert.Equal("invalid_backup_board", error.Code);
    }

    // Test kind: contract test at the real SQLite staging boundary.
    [Fact]
    public void StagedBoardValidatorRejectsCorruptedDatabasePages()
    {
        // Arrange
        using var temp = new TempDirectory();
        CreateStagingBoard(temp.Root);
        var boardPath = Path.Combine(temp.Root, "board.sqlite3");
        ExecuteSql(
            boardPath,
            "CREATE TABLE filler(x BLOB); WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 120) INSERT INTO filler SELECT zeroblob(1000) FROM n;");
        var page = Convert.ToInt32(Scalar(boardPath, "SELECT rootpage FROM sqlite_master WHERE name = 'filler'"), System.Globalization.CultureInfo.InvariantCulture);
        var bytes = File.ReadAllBytes(boardPath);
        var offset = ((page - 1) * 4096) + 10;
        for (var index = 0; index < 100; index++)
        {
            bytes[offset + index] = 0xFF;
        }

        File.WriteAllBytes(boardPath, bytes);
        var validator = new SqliteBackupStagedBoardValidator();
        var plan = new BackupImportPlan { Manifest = new BackupManifest(), Entries = [] };

        // Act
        FleetException error = Assert.Throws<FleetException>(() => validator.Validate(temp.Root, plan));

        // Assert
        Assert.Equal("invalid_backup_board", error.Code);
    }

    // Test kind: contract test at the real SQLite staging boundary.
    [Fact]
    public void StagedBoardValidatorRejectsAMissingRequiredTable()
    {
        // Arrange
        using var temp = new TempDirectory();
        CreateStagingBoard(temp.Root);
        ExecuteSql(Path.Combine(temp.Root, "board.sqlite3"), "DROP TABLE tasks");
        var validator = new SqliteBackupStagedBoardValidator();
        var plan = new BackupImportPlan { Manifest = new BackupManifest(), Entries = [] };

        // Act
        FleetException error = Assert.Throws<FleetException>(() => validator.Validate(temp.Root, plan));

        // Assert
        Assert.Equal("invalid_backup_board", error.Code);
    }

    // Test kind: contract test at the real SQLite staging boundary.
    [Fact]
    public void StagedBoardValidatorRejectsAFutureBoardSchemaVersion()
    {
        // Arrange
        using var temp = new TempDirectory();
        CreateStagingBoard(temp.Root);
        ExecuteSql(Path.Combine(temp.Root, "board.sqlite3"), "UPDATE meta SET value = '999' WHERE key = 'schema'");
        var validator = new SqliteBackupStagedBoardValidator();
        var plan = new BackupImportPlan { Manifest = new BackupManifest(), Entries = [] };

        // Act
        FleetException error = Assert.Throws<FleetException>(() => validator.Validate(temp.Root, plan));

        // Assert
        Assert.Equal("unsupported_board_schema", error.Code);
    }

    // Test kind: contract test at the real SQLite staging boundary.
    [Theory]
    [InlineData("not-a-number")]
    [InlineData("-1")]
    public void StagedBoardValidatorRejectsInvalidSchemaMetaValues(string value)
    {
        // Arrange
        using var temp = new TempDirectory();
        CreateStagingBoard(temp.Root);
        ExecuteSql(Path.Combine(temp.Root, "board.sqlite3"), $"UPDATE meta SET value = '{value}' WHERE key = 'schema'");
        var validator = new SqliteBackupStagedBoardValidator();
        var plan = new BackupImportPlan { Manifest = new BackupManifest(), Entries = [] };

        // Act
        FleetException error = Assert.Throws<FleetException>(() => validator.Validate(temp.Root, plan));

        // Assert
        Assert.Equal("invalid_backup_board", error.Code);
    }

    // Test kind: contract test at the real SQLite staging boundary.
    [Fact]
    public void StagedBoardValidatorRejectsAttachmentsOnALegacyBoardWithoutTheTable()
    {
        // Arrange
        using var temp = new TempDirectory();
        CreateStagingBoard(temp.Root);
        ExecuteSql(Path.Combine(temp.Root, "board.sqlite3"), "DROP TABLE attachments");
        BackupArchiveEntry entry = AttachmentEntry("T-0001", "A-1", "bytes"u8.ToArray());
        BackupImportPlan plan = ImportPlan(entry);
        var validator = new SqliteBackupStagedBoardValidator();

        // Act
        FleetException error = Assert.Throws<FleetException>(() => validator.Validate(temp.Root, plan));

        // Assert
        Assert.Equal("invalid_backup_attachment", error.Code);
    }

    // Test kind: contract test at the real SQLite staging boundary.
    [Fact]
    public void StagedBoardValidatorRejectsARowWithAnUnsafeTaskId()
    {
        // Arrange
        using var temp = new TempDirectory();
        CreateStagingBoard(temp.Root);
        InsertRawAttachment(temp.Root, "A-1", "../bad", ".fleet/attachments/../bad/A-1", 1, new string('0', 64));
        var validator = new SqliteBackupStagedBoardValidator();
        var plan = new BackupImportPlan { Manifest = new BackupManifest(), Entries = [] };

        // Act
        FleetException error = Assert.Throws<FleetException>(() => validator.Validate(temp.Root, plan));

        // Assert
        Assert.Equal("invalid_backup_attachment", error.Code);
    }

    // Test kind: contract test at the real SQLite staging boundary.
    [Fact]
    public void StagedBoardValidatorRejectsARowWithAnUnsafeAttachmentId()
    {
        // Arrange
        using var temp = new TempDirectory();
        CreateStagingBoard(temp.Root);
        InsertRawAttachment(temp.Root, "../bad", "T-0001", ".fleet/attachments/T-0001/A-1", 1, new string('0', 64));
        var validator = new SqliteBackupStagedBoardValidator();
        var plan = new BackupImportPlan { Manifest = new BackupManifest(), Entries = [] };

        // Act
        FleetException error = Assert.Throws<FleetException>(() => validator.Validate(temp.Root, plan));

        // Assert
        Assert.Equal("invalid_backup_attachment", error.Code);
    }

    // Test kind: contract test at the real SQLite staging boundary.
    [Fact]
    public void StagedBoardValidatorRejectsAnUnexpectedStoragePath()
    {
        // Arrange
        using var temp = new TempDirectory();
        var bytes = "bytes"u8.ToArray();
        CreateStagingBoard(temp.Root);
        InsertRawAttachment(temp.Root, "A-1", "T-0001", ".fleet/attachments/T-0001/other", bytes.LongLength, AttachmentRules.ComputeSha256(bytes));
        WriteStagedBytes(temp.Root, "attachments/T-0001/A-1", bytes);
        var validator = new SqliteBackupStagedBoardValidator();
        BackupImportPlan plan = ImportPlan(AttachmentEntry("T-0001", "A-1", bytes));

        // Act
        FleetException error = Assert.Throws<FleetException>(() => validator.Validate(temp.Root, plan));

        // Assert
        Assert.Equal("invalid_backup_attachment", error.Code);
    }

    // Test kind: contract test at the real SQLite staging boundary.
    [Fact]
    public void StagedBoardValidatorRejectsAttachmentRowWithoutArchiveEntry()
    {
        // Arrange
        using var temp = new TempDirectory();
        var bytes = "bytes"u8.ToArray();
        CreateStagingBoard(temp.Root);
        InsertAttachment(temp.Root, "T-0001", "A-1", bytes);
        var validator = new SqliteBackupStagedBoardValidator();
        var plan = new BackupImportPlan { Manifest = new BackupManifest(), Entries = [] };

        // Act
        FleetException error = Assert.Throws<FleetException>(() => validator.Validate(temp.Root, plan));

        // Assert
        Assert.Equal("invalid_backup_attachment", error.Code);
    }

    // Test kind: contract test at the real SQLite staging boundary.
    [Fact]
    public void StagedBoardValidatorRejectsAttachmentRowSizeMismatch()
    {
        // Arrange
        using var temp = new TempDirectory();
        var bytes = "bytes"u8.ToArray();
        CreateStagingBoard(temp.Root);
        InsertRawAttachment(temp.Root, "A-1", "T-0001", ".fleet/attachments/T-0001/A-1", bytes.LongLength + 1, AttachmentRules.ComputeSha256(bytes));
        WriteStagedBytes(temp.Root, "attachments/T-0001/A-1", bytes);
        var validator = new SqliteBackupStagedBoardValidator();
        BackupImportPlan plan = ImportPlan(AttachmentEntry("T-0001", "A-1", bytes));

        // Act
        FleetException error = Assert.Throws<FleetException>(() => validator.Validate(temp.Root, plan));

        // Assert
        Assert.Equal("invalid_backup_attachment", error.Code);
    }

    // Test kind: contract test at the real SQLite staging boundary.
    [Fact]
    public void StagedBoardValidatorRejectsAttachmentRowChecksumMismatch()
    {
        // Arrange
        using var temp = new TempDirectory();
        var bytes = "bytes"u8.ToArray();
        CreateStagingBoard(temp.Root);
        InsertRawAttachment(temp.Root, "A-1", "T-0001", ".fleet/attachments/T-0001/A-1", bytes.LongLength, new string('0', 64));
        WriteStagedBytes(temp.Root, "attachments/T-0001/A-1", bytes);
        var validator = new SqliteBackupStagedBoardValidator();
        BackupImportPlan plan = ImportPlan(AttachmentEntry("T-0001", "A-1", bytes));

        // Act
        FleetException error = Assert.Throws<FleetException>(() => validator.Validate(temp.Root, plan));

        // Assert
        Assert.Equal("invalid_backup_attachment", error.Code);
    }

    // Test kind: contract test at the real SQLite staging boundary.
    [Fact]
    public void StagedBoardValidatorRejectsMissingStagedAttachmentFile()
    {
        // Arrange
        using var temp = new TempDirectory();
        var bytes = "bytes"u8.ToArray();
        CreateStagingBoard(temp.Root);
        InsertAttachment(temp.Root, "T-0001", "A-1", bytes);
        var validator = new SqliteBackupStagedBoardValidator();
        BackupImportPlan plan = ImportPlan(AttachmentEntry("T-0001", "A-1", bytes));

        // Act
        FleetException error = Assert.Throws<FleetException>(() => validator.Validate(temp.Root, plan));

        // Assert
        Assert.Equal("invalid_backup_attachment", error.Code);
    }

    // Test kind: contract test at the real SQLite staging boundary.
    [Fact]
    public void StagedBoardValidatorRejectsStagedAttachmentByteMismatch()
    {
        // Arrange
        using var temp = new TempDirectory();
        var bytes = "bytes"u8.ToArray();
        CreateStagingBoard(temp.Root);
        InsertAttachment(temp.Root, "T-0001", "A-1", bytes);
        WriteStagedBytes(temp.Root, "attachments/T-0001/A-1", "other"u8.ToArray());
        var validator = new SqliteBackupStagedBoardValidator();
        BackupImportPlan plan = ImportPlan(AttachmentEntry("T-0001", "A-1", bytes));

        // Act
        FleetException error = Assert.Throws<FleetException>(() => validator.Validate(temp.Root, plan));

        // Assert
        Assert.Equal("invalid_backup_attachment", error.Code);
    }

    // Test kind: contract test at the real SQLite staging boundary.
    [Fact]
    public void StagedBoardValidatorRejectsArchiveAttachmentWithoutBoardRow()
    {
        // Arrange
        using var temp = new TempDirectory();
        var bytes = "bytes"u8.ToArray();
        CreateStagingBoard(temp.Root);
        WriteStagedBytes(temp.Root, "attachments/T-0001/A-1", bytes);
        var validator = new SqliteBackupStagedBoardValidator();
        BackupImportPlan plan = ImportPlan(AttachmentEntry("T-0001", "A-1", bytes));

        // Act
        FleetException error = Assert.Throws<FleetException>(() => validator.Validate(temp.Root, plan));

        // Assert
        Assert.Equal("invalid_backup_attachment", error.Code);
    }

    // Test kind: contract test at the real SQLite staging boundary.
    [Theory]
    [InlineData("id")]
    [InlineData("task_id")]
    [InlineData("byte_size")]
    [InlineData("sha256")]
    [InlineData("storage_path")]
    public void StagedBoardValidatorRejectsAttachmentRowsWithMissingRequiredFields(string field)
    {
        // Arrange
        using var temp = new TempDirectory();
        CreateStagingBoard(temp.Root);
        ReplaceAttachmentsTableWithNullableColumns(temp.Root);
        InsertAttachmentWithNullField(temp.Root, field);
        var validator = new SqliteBackupStagedBoardValidator();
        var plan = new BackupImportPlan { Manifest = new BackupManifest(), Entries = [] };

        // Act
        FleetException error = Assert.Throws<FleetException>(() => validator.Validate(temp.Root, plan));

        // Assert
        Assert.Equal("invalid_backup_attachment", error.Code);
    }

    // Test kind: contract test at the real SQLite staging boundary.
    [Fact]
    public void StagedBoardValidatorRejectsAttachmentRowsWithWrongFieldTypes()
    {
        // Arrange
        using var temp = new TempDirectory();
        CreateStagingBoard(temp.Root);
        ExecuteSql(
            Path.Combine(temp.Root, "board.sqlite3"),
            """
            DROP TABLE attachments;
            CREATE TABLE attachments (
                id INTEGER,
                task_id TEXT,
                original_file_name TEXT,
                display_name TEXT,
                media_type TEXT,
                byte_size INTEGER,
                sha256 TEXT,
                created_at TEXT,
                storage_path TEXT
            );
            INSERT INTO attachments (id, task_id, original_file_name, display_name, media_type, byte_size, sha256, created_at, storage_path)
            VALUES (7, 'T-0001', 'file.txt', 'file.txt', 'text/plain', 1, '0000000000000000000000000000000000000000000000000000000000000000', '2026-01-01T00:00:00Z', '.fleet/attachments/T-0001/7');
            """);
        var validator = new SqliteBackupStagedBoardValidator();
        var plan = new BackupImportPlan { Manifest = new BackupManifest(), Entries = [] };

        // Act
        FleetException error = Assert.Throws<FleetException>(() => validator.Validate(temp.Root, plan));

        // Assert
        Assert.Equal("invalid_backup_attachment", error.Code);
    }

    // Test kind: contract test at the real SQLite staging boundary.
    [Fact]
    public void StagedBoardValidatorRejectsARequiredTableMissingAColumn()
    {
        // Arrange
        using var temp = new TempDirectory();
        CreateStagingBoard(temp.Root);
        ExecuteSql(Path.Combine(temp.Root, "board.sqlite3"), "ALTER TABLE tasks DROP COLUMN body");
        var validator = new SqliteBackupStagedBoardValidator();
        var plan = new BackupImportPlan { Manifest = new BackupManifest(), Entries = [] };

        // Act
        FleetException error = Assert.Throws<FleetException>(() => validator.Validate(temp.Root, plan));

        // Assert
        Assert.Equal("invalid_backup_board", error.Code);
        Assert.Contains("missing column body", error.Message, StringComparison.Ordinal);
    }

    // Test kind: contract test at the real SQLite staging boundary.
    [Fact]
    public void StagedBoardValidatorRejectsAnAttachmentsTableMissingAColumn()
    {
        // Arrange
        using var temp = new TempDirectory();
        CreateStagingBoard(temp.Root);
        ExecuteSql(Path.Combine(temp.Root, "board.sqlite3"), "ALTER TABLE attachments DROP COLUMN media_type");
        var validator = new SqliteBackupStagedBoardValidator();
        var plan = new BackupImportPlan { Manifest = new BackupManifest(), Entries = [] };

        // Act
        FleetException error = Assert.Throws<FleetException>(() => validator.Validate(temp.Root, plan));

        // Assert
        Assert.Equal("invalid_backup_board", error.Code);
        Assert.Contains("missing column media_type", error.Message, StringComparison.Ordinal);
    }

    // Test kind: contract test for the backup lock adapter.
    [Fact]
    public void BackupLockWritesItsLockFileOutsideTheTargetRoot()
    {
        // Arrange
        using var temp = new TempDirectory();
        var targetRoot = Path.Combine(temp.Root, "target");
        Directory.CreateDirectory(targetRoot);
        var lockDirectory = Path.Combine(temp.Root, "locks");
        Directory.CreateDirectory(lockDirectory);
        var lockPort = new FileBackupLock(TestFiles.FileSystem, lockDirectory);
        var lockPath = FleetRoot.BackupLockPath(targetRoot, lockDirectory);

        // Act
        using IDisposable held = lockPort.Acquire(targetRoot);

        // Assert
        Assert.True(File.Exists(lockPath));
        Assert.False(lockPath.StartsWith(targetRoot, StringComparison.Ordinal));
        Assert.False(Directory.Exists(FleetRoot.FleetDirPath(targetRoot)));
        Assert.Empty(Directory.EnumerateFileSystemEntries(targetRoot));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                File.GetUnixFileMode(lockDirectory));
        }
    }

    // Test kind: contract test for the backup lock adapter.
    [Fact]
    public void BackupLockLeavesItsStableLockPathInPlaceAfterRelease()
    {
        // Arrange
        using var temp = new TempDirectory();
        var targetRoot = Path.Combine(temp.Root, "target");
        Directory.CreateDirectory(targetRoot);
        var lockDirectory = Path.Combine(temp.Root, "locks");
        var lockPort = new FileBackupLock(TestFiles.FileSystem, lockDirectory);
        var lockPath = FleetRoot.BackupLockPath(targetRoot, lockDirectory);
        IDisposable held = lockPort.Acquire(targetRoot);

        // Act
        held.Dispose();

        // Assert
        Assert.True(File.Exists(lockPath));
        Assert.False(Directory.Exists(FleetRoot.FleetDirPath(targetRoot)));
        Assert.Empty(Directory.EnumerateFileSystemEntries(targetRoot));
    }

    // Test kind: contract test for the backup lock adapter.
    [Fact]
    public void BackupLockKeepsAPreExistingFleetDirectoryOnDispose()
    {
        // Arrange
        using var temp = new TempDirectory();
        Directory.CreateDirectory(FleetRoot.FleetDirPath(temp.Root));
        var lockDirectory = Path.Combine(temp.Root, "locks");
        var lockPort = new FileBackupLock(TestFiles.FileSystem, lockDirectory);
        IDisposable held = lockPort.Acquire(temp.Root);

        // Act
        held.Dispose();

        // Assert
        Assert.True(Directory.Exists(FleetRoot.FleetDirPath(temp.Root)));
        Assert.True(File.Exists(FleetRoot.BackupLockPath(temp.Root, lockDirectory)));
        Assert.False(File.Exists(Path.Combine(FleetRoot.FleetDirPath(temp.Root), "backup.lock")));
    }

    // Test kind: contract test for the backup lock adapter.
    [Fact]
    public void BackupLockDisposeIsIdempotent()
    {
        // Arrange
        using var temp = new TempDirectory();
        var lockDirectory = Path.Combine(temp.Root, "locks");
        var lockPort = new FileBackupLock(TestFiles.FileSystem, lockDirectory);
        IDisposable held = lockPort.Acquire(temp.Root);
        held.Dispose();

        // Act
        Exception exception = Record.Exception(held.Dispose);

        // Assert
        Assert.Null(exception);
        Assert.True(File.Exists(FleetRoot.BackupLockPath(temp.Root, lockDirectory)));
    }

    // Test kind: contract test for the backup lock adapter.
    [Fact]
    public void BackupLockRejectsAConcurrentAcquisition()
    {
        // Arrange
        using var temp = new TempDirectory();
        var lockDirectory = Path.Combine(temp.Root, "locks");
        var lockPort = new FileBackupLock(TestFiles.FileSystem, lockDirectory);
        var lockPath = FleetRoot.BackupLockPath(temp.Root, lockDirectory);
        using IDisposable held = lockPort.Acquire(temp.Root);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => lockPort.Acquire(temp.Root));

        // Assert
        Assert.Equal("backup_locked", error.Code);
        Assert.True(File.Exists(lockPath));
    }

    // Test kind: contract test for the backup lock adapter.
    [Fact]
    public void BackupLockIsAcquiredAgainAtTheSameStablePathAfterDispose()
    {
        // Arrange
        using var temp = new TempDirectory();
        var lockDirectory = Path.Combine(temp.Root, "locks");
        var lockPort = new FileBackupLock(TestFiles.FileSystem, lockDirectory);
        var lockPath = FleetRoot.BackupLockPath(temp.Root, lockDirectory);
        lockPort.Acquire(temp.Root).Dispose();

        // Act
        using IDisposable reacquired = lockPort.Acquire(temp.Root);

        // Assert
        Assert.NotNull(reacquired);
        Assert.True(File.Exists(lockPath));
        Assert.Equal(lockPath, FleetRoot.BackupLockPath(temp.Root, lockDirectory));
    }

    // Test kind: contract test for the backup lock adapter.
    [Fact]
    public void BackupLockRemainsExclusiveAfterReleaseAndReacquisition()
    {
        // Arrange
        using var temp = new TempDirectory();
        var lockDirectory = Path.Combine(temp.Root, "locks");
        var lockPort = new FileBackupLock(TestFiles.FileSystem, lockDirectory);
        IDisposable first = lockPort.Acquire(temp.Root);
        first.Dispose();
        using IDisposable reacquired = lockPort.Acquire(temp.Root);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => lockPort.Acquire(temp.Root));

        // Assert
        Assert.Equal("backup_locked", error.Code);
        Assert.True(File.Exists(FleetRoot.BackupLockPath(temp.Root, lockDirectory)));
    }

    // Test kind: contract test for the backup lock adapter.
    [Fact]
    public void BackupLockCanonicalizesEquivalentRootPaths()
    {
        // Arrange
        using var temp = new TempDirectory();
        var targetRoot = Path.Combine(temp.Root, "target");
        Directory.CreateDirectory(targetRoot);
        var lockDirectory = Path.Combine(temp.Root, "locks");
        var lockPort = new FileBackupLock(TestFiles.FileSystem, lockDirectory);
        using IDisposable held = lockPort.Acquire(targetRoot + Path.DirectorySeparatorChar);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => lockPort.Acquire(targetRoot));

        // Assert
        Assert.Equal("backup_locked", error.Code);
    }

    // Test kind: contract test for the backup lock adapter.
    [Fact]
    public void BackupLockTreatsASymlinkAliasAsTheSameRoot()
    {
        // Arrange
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var temp = new TempDirectory();
        var targetRoot = Path.Combine(temp.Root, "target");
        Directory.CreateDirectory(targetRoot);
        var alias = Path.Combine(temp.Root, "alias");
        Directory.CreateSymbolicLink(alias, targetRoot);
        var lockDirectory = Path.Combine(temp.Root, "locks");
        var lockPort = new FileBackupLock(TestFiles.FileSystem, lockDirectory);
        using IDisposable held = lockPort.Acquire(targetRoot);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => lockPort.Acquire(alias));

        // Assert
        Assert.Equal("backup_locked", error.Code);
    }

    // Test kind: contract test for the backup lock adapter.
    [Fact]
    public void BackupLockTreatsACaseAliasAsTheSameRootOnCaseInsensitivePlatforms()
    {
        // Arrange
        if (!FleetRoot.CaseInsensitivePaths)
        {
            return;
        }

        using var temp = new TempDirectory();
        var targetRoot = Path.Combine(temp.Root, "target");
        Directory.CreateDirectory(targetRoot);
        var lockDirectory = Path.Combine(temp.Root, "locks");
        var lockPort = new FileBackupLock(TestFiles.FileSystem, lockDirectory);
        using IDisposable held = lockPort.Acquire(targetRoot);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => lockPort.Acquire(targetRoot.ToUpperInvariant()));

        // Assert
        Assert.Equal("backup_locked", error.Code);
    }

    // Test kind: state-based unit test for the backup path helpers.
    [Fact]
    public void BackupStagingPathResolvesSymlinkAliases()
    {
        // Arrange
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var temp = new TempDirectory();
        var targetRoot = Path.Combine(temp.Root, "target");
        Directory.CreateDirectory(targetRoot);
        var alias = Path.Combine(temp.Root, "alias");
        Directory.CreateSymbolicLink(alias, targetRoot);
        var canonical = FleetRoot.BackupStagingPath(targetRoot);

        // Act
        var viaAlias = FleetRoot.BackupStagingPath(alias);

        // Assert
        Assert.Equal(canonical, viaAlias);
    }

    // Test kind: state-based unit test for the ownership helper.
    [Fact]
    public void RestrictDirectoryToOwnerSkipsUnixModeChangesWhenRequested()
    {
        // Arrange
        using var temp = new TempDirectory();
        var directory = Path.Combine(temp.Root, "owned");
        Directory.CreateDirectory(directory);

        // Act
        Exception exception = Record.Exception(() => FleetRoot.RestrictDirectoryToOwner(directory, windows: true));

        // Assert
        Assert.Null(exception);
        Assert.True(Directory.Exists(directory));
    }

    // Test kind: state-based unit test for the backup path helpers.
    [Fact]
    public void BackupLockPathMatchesCasingWhenCaseInsensitive()
    {
        // Arrange
        using var temp = new TempDirectory();
        var targetRoot = Path.Combine(temp.Root, "target");
        var lockDirectory = Path.Combine(temp.Root, "locks");
        var expected = FleetRoot.BackupLockPath(targetRoot, lockDirectory, caseInsensitive: true);

        // Act
        var actual = FleetRoot.BackupLockPath(targetRoot.ToUpperInvariant(), lockDirectory, caseInsensitive: true);

        // Assert
        Assert.Equal(expected, actual);
    }

    // Test kind: state-based unit test for the backup path helpers.
    [Fact]
    public void BackupLockPathPreservesCaseWhenCaseSensitive()
    {
        // Arrange
        using var temp = new TempDirectory();
        var targetRoot = Path.Combine(temp.Root, "target");
        var lockDirectory = Path.Combine(temp.Root, "locks");
        var original = FleetRoot.BackupLockPath(targetRoot, lockDirectory, caseInsensitive: false);

        // Act
        var upper = FleetRoot.BackupLockPath(targetRoot.ToUpperInvariant(), lockDirectory, caseInsensitive: false);

        // Assert
        Assert.NotEqual(original, upper);
    }

    // Test kind: state-based unit test for the staging path helper.
    [Fact]
    public void BackupStagingPathLivesOutsideTheTargetRoot()
    {
        // Arrange
        using var temp = new TempDirectory();
        var targetRoot = Path.Combine(temp.Root, "target");

        // Act
        var staging = FleetRoot.BackupStagingPath(targetRoot);

        // Assert
        Assert.False(staging.StartsWith(targetRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal));
        Assert.StartsWith(FleetRoot.BackupStagingDirectory, staging, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test for the default lock path helper.
    [Fact]
    public void DefaultBackupLockPathLivesOutsideTheTargetRoot()
    {
        // Arrange
        using var temp = new TempDirectory();
        var targetRoot = Path.Combine(temp.Root, "target");

        // Act
        var lockPath = FleetRoot.BackupLockPath(targetRoot);

        // Assert
        Assert.False(lockPath.StartsWith(targetRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal));
        Assert.StartsWith(FleetRoot.BackupLockDirectory, lockPath, StringComparison.Ordinal);
    }

    private static BackupImportPlan ImportPlan(params BackupArchiveEntry[] entries) =>
        new()
        {
            Manifest = new BackupManifest
            {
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

    private static BackupArchiveEntry AttachmentEntry(string taskId, string attachmentId, byte[] content) =>
        new(BackupPaths.AttachmentEntryPath(taskId, attachmentId), content);

    private static void CreateStagingBoard(string stagingRoot)
    {
        var boardRoot = Path.Combine(stagingRoot, "board-root");
        new FleetDbContextFactory(boardRoot, create: true).EnsureCreated();
        SqliteConnection.ClearAllPools();
        var boardPath = Path.Combine(stagingRoot, "board.sqlite3");
        File.Copy(FleetRoot.BoardPath(boardRoot), boardPath);
        ExecuteSql(boardPath, "INSERT INTO meta (key, value) VALUES ('schema', '1')");
    }

    private static void InsertAttachment(string stagingRoot, string taskId, string attachmentId, byte[] bytes) =>
        InsertRawAttachment(
            stagingRoot,
            attachmentId,
            taskId,
            AttachmentRules.StoragePath(taskId, attachmentId),
            bytes.LongLength,
            AttachmentRules.ComputeSha256(bytes));

    private static void InsertRawAttachment(
        string stagingRoot,
        string attachmentId,
        string taskId,
        string storagePath,
        long byteSize,
        string sha256)
    {
        var path = Path.Combine(stagingRoot, "board.sqlite3");
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO attachments (id, task_id, original_file_name, display_name, media_type, byte_size, sha256, created_at, storage_path)
            VALUES ($id, $task_id, 'file.txt', 'file.txt', 'text/plain', $byte_size, $sha256, '2026-01-01T00:00:00Z', $storage_path)
            """;
        command.Parameters.AddWithValue("$id", attachmentId);
        command.Parameters.AddWithValue("$task_id", taskId);
        command.Parameters.AddWithValue("$byte_size", byteSize);
        command.Parameters.AddWithValue("$sha256", sha256);
        command.Parameters.AddWithValue("$storage_path", storagePath);
        _ = command.ExecuteNonQuery();
    }

    private static void ExecuteSql(string path, string sql)
    {
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        _ = command.ExecuteNonQuery();
    }

    private static object Scalar(string path, string sql)
    {
        using var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        connection.Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar()!;
    }

    private static void WriteStagedBytes(string root, string relativePath, byte[] bytes)
    {
        var path = Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
    }

    private static void ReplaceAttachmentsTableWithNullableColumns(string stagingRoot)
    {
        ExecuteSql(
            Path.Combine(stagingRoot, "board.sqlite3"),
            """
            DROP TABLE attachments;
            CREATE TABLE attachments (
                id TEXT,
                task_id TEXT,
                original_file_name TEXT,
                display_name TEXT,
                media_type TEXT,
                byte_size INTEGER,
                sha256 TEXT,
                created_at TEXT,
                storage_path TEXT
            )
            """);
    }

    private static void InsertAttachmentWithNullField(string stagingRoot, string field)
    {
        var bytes = "bytes"u8.ToArray();
        var path = Path.Combine(stagingRoot, "board.sqlite3");
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO attachments (id, task_id, original_file_name, display_name, media_type, byte_size, sha256, created_at, storage_path)
            VALUES ($id, $task_id, 'file.txt', 'file.txt', 'text/plain', $byte_size, $sha256, '2026-01-01T00:00:00Z', $storage_path)
            """;
        command.Parameters.AddWithValue("$id", field == "id" ? DBNull.Value : "A-1");
        command.Parameters.AddWithValue("$task_id", field == "task_id" ? DBNull.Value : "T-0001");
        command.Parameters.AddWithValue("$byte_size", field == "byte_size" ? DBNull.Value : bytes.LongLength);
        command.Parameters.AddWithValue("$sha256", field == "sha256" ? DBNull.Value : AttachmentRules.ComputeSha256(bytes));
        command.Parameters.AddWithValue(
            "$storage_path",
            field == "storage_path" ? DBNull.Value : AttachmentRules.StoragePath("T-0001", "A-1"));
        _ = command.ExecuteNonQuery();
    }

    private static void WriteZip(string path, params (string Name, byte[] Content, int Attributes)[] entries)
    {
        using FileStream stream = File.Create(path);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Create);
        foreach ((string Name, byte[] Content, int Attributes) entry in entries)
        {
            ZipArchiveEntry archiveEntry = zip.CreateEntry(entry.Name);
            archiveEntry.ExternalAttributes = entry.Attributes;
            using Stream output = archiveEntry.Open();
            output.Write(entry.Content, 0, entry.Content.Length);
        }
    }

    private static void WriteEntry(ZipArchive archive, string name, byte[] content)
    {
        ZipArchiveEntry entry = archive.CreateEntry(name);
        using Stream output = entry.Open();
        output.Write(content, 0, content.Length);
    }

    private sealed class RecordingBackupFileSystem : IBackupFileSystem
    {
        private readonly SystemBackupFileSystem _inner = new();

        public List<string> Calls { get; } = [];

        public bool FileExists(string path)
        {
            Calls.Add($"file-exists:{path}");
            return _inner.FileExists(path);
        }

        public bool DirectoryExists(string path)
        {
            Calls.Add($"directory-exists:{path}");
            return _inner.DirectoryExists(path);
        }

        public string NewTemporaryPath(string prefix, string extension)
        {
            Calls.Add($"temporary:{prefix}:{extension}");
            return _inner.NewTemporaryPath(prefix, extension);
        }

        public byte[] ReadAllBytes(string path)
        {
            Calls.Add($"read-bytes:{path}");
            return _inner.ReadAllBytes(path);
        }

        public void WriteAllBytes(string path, byte[] content)
        {
            Calls.Add($"write-bytes:{path}");
            _inner.WriteAllBytes(path, content);
        }

        public void DeleteFile(string path)
        {
            Calls.Add($"delete-file:{path}");
            _inner.DeleteFile(path);
        }

        public void CreateDirectory(string path)
        {
            Calls.Add($"create-directory:{path}");
            _inner.CreateDirectory(path);
        }

        public void CreatePrivateDirectory(string path)
        {
            Calls.Add($"create-private-directory:{path}");
            _inner.CreatePrivateDirectory(path);
        }

        public void DeleteDirectory(string path)
        {
            Calls.Add($"delete-directory:{path}");
            _inner.DeleteDirectory(path);
        }

        public void DeleteEmptyDirectory(string path)
        {
            Calls.Add($"delete-empty-directory:{path}");
            _inner.DeleteEmptyDirectory(path);
        }

        public void Move(string source, string destination)
        {
            Calls.Add($"move:{source}->{destination}");
            _inner.Move(source, destination);
        }

        public IReadOnlyList<string> GetFileSystemEntries(string path)
        {
            Calls.Add($"entries:{path}");
            return _inner.GetFileSystemEntries(path);
        }
    }

    private sealed class FailingCleanupFileSystem : IBackupFileSystem
    {
        private readonly SystemBackupFileSystem _inner = new();

        public bool FileExists(string path) => _inner.FileExists(path);

        public bool DirectoryExists(string path) => _inner.DirectoryExists(path);

        public string NewTemporaryPath(string prefix, string extension) => _inner.NewTemporaryPath(prefix, extension);

        public byte[] ReadAllBytes(string path) => _inner.ReadAllBytes(path);

        public void WriteAllBytes(string path, byte[] content) => _inner.WriteAllBytes(path, content);

        public void DeleteFile(string path) => _inner.DeleteFile(path);

        public void CreateDirectory(string path) => _inner.CreateDirectory(path);

        public void CreatePrivateDirectory(string path) => _inner.CreatePrivateDirectory(path);

        public void DeleteDirectory(string path) => throw new IOException("injected cleanup failure");

        public void DeleteEmptyDirectory(string path) => throw new IOException("injected cleanup failure");

        public void Move(string source, string destination) => _inner.Move(source, destination);

        public IReadOnlyList<string> GetFileSystemEntries(string path) => _inner.GetFileSystemEntries(path);
    }

    private static BackupArchiveContents VerifyContents(bool attachment = false, bool config = false)
    {
        var entries = new List<BackupArchiveEntry>
        {
            new("board.sqlite3", "board"u8.ToArray()),
            new("rules.json", "rules"u8.ToArray()),
        };
        if (attachment)
        {
            entries.Add(new("attachments/T-0001/A-1", "file"u8.ToArray()));
        }

        if (config)
        {
            entries.Add(new("config.json", "{}"u8.ToArray()));
        }

        var manifest = new BackupManifest
        {
            IncludesConfig = config,
            Warnings = config ? [FleetBackupFormat.ConfigWarning] : [],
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

    private static string WriteValidArchive(TempDirectory temp, bool attachment = false)
    {
        var entries = new List<BackupArchiveEntry>
        {
            new("board.sqlite3", "board"u8.ToArray()),
            new("rules.json", "rules"u8.ToArray()),
        };
        if (attachment)
        {
            entries.Add(new("attachments/T-0001/A-1", "file"u8.ToArray()));
        }

        ExportFleetPlan plan = BackupArchivePlan.Create(entries, includesConfig: false, warnings: []);
        var archive = Path.Combine(temp.Root, "archive-" + Guid.NewGuid().ToString("N") + ".zip");
        new ZipBackupArchive().Write(archive, plan);
        return archive;
    }

    private static IEngine CreateBackupEngine(
        string root,
        IEngineBackupPort? backup = null,
        IEngineImportPort? import = null)
    {
        var git = new SystemGitProbe();
        IProcessRunner runner = TestProcesses.Runner();
        var clock = new SystemClock();
        IEngineBackupPort backupPort = backup ?? FleetEngineFactory.CreateBackupPort(root, TestFiles.FileSystem);
        IEngineImportPort importPort = import ?? FleetEngineFactory.CreateImportPort(root, TestFiles.FileSystem);
        var factory = new FleetEngineFactory(
            new FleetRootPaths(TestFiles.FileSystem),
            new FleetGitRunner(git),
            new SystemEngineProcesses(runner),
            new SystemEngineEnvironment(),
            new FleetCapacityProbe(git, TestFiles.FileSystem, clock),
            new FleetConfigLoader(TestFiles.FileSystem),
            clock,
            new SqliteBoardSource(
                git,
                runner,
                new SystemDeliveryProcess(runner, git),
                TestFiles.FileSystem,
                clock),
            new SqliteBoardStoreFactory(),
            new SqliteBoardProbe(TestFiles.FileSystem),
            git,
            git,
            runner,
            TestFiles.FileSystem,
            _ => backupPort,
            _ => importPort);
        return factory.Create(root);
    }

    private sealed class StubBackupSource : IBackupSource
    {
        public List<(string Root, bool IncludeConfig)> Calls { get; } = [];

        public IReadOnlyList<BackupArchiveEntry> ReadDurableState(string root, bool includeConfig)
        {
            Calls.Add((root, includeConfig));
            return [new BackupArchiveEntry("rules.json", "rules"u8.ToArray())];
        }
    }

    private sealed class StubSnapshotPort : IBoardSnapshotPort
    {
        public List<string> Calls { get; } = [];

        public byte[] Capture(string root)
        {
            Calls.Add(root);
            return "board"u8.ToArray();
        }
    }

    private sealed class StubAttachmentReader : IBackupAttachmentReader
    {
        public List<string> Calls { get; } = [];

        public IReadOnlyList<BackupArchiveEntry> ReadAll(string root, byte[] snapshot)
        {
            _ = snapshot;
            Calls.Add(root);
            return [];
        }
    }

    private sealed class StubArchiveWriter : IBackupArchiveWriter
    {
        public List<(string Destination, ExportFleetPlan Plan)> Calls { get; } = [];

        public void Write(string destination, ExportFleetPlan plan) => Calls.Add((destination, plan));
    }

    private sealed class StubLock : IBackupLock
    {
        public List<string> Acquired { get; } = [];

        public int Released { get; private set; }

        public IDisposable Acquire(string root)
        {
            Acquired.Add(root);
            return new Release(() => Released++);
        }

        private sealed class Release(Action onDispose) : IDisposable
        {
            public void Dispose() => onDispose();
        }
    }

    private sealed class StubJournal : IBackupRestoreJournalStore
    {
        public List<string> ReadCalls { get; } = [];

        public BackupRestoreJournal? Read(string root)
        {
            ReadCalls.Add(root);
            return null;
        }

        public void Write(string root, BackupRestoreJournal journal) => throw new NotSupportedException();

        public void Delete(string root) => throw new NotSupportedException();
    }

    private sealed class StubArchiveReader(BackupArchiveContents contents) : IBackupArchiveReader
    {
        public List<string> Reads { get; } = [];

        public List<string> ExtractCalls { get; } = [];

        public List<string> CleanupCalls { get; } = [];

        public FleetException? ReadFailure { get; init; }

        public BackupArchiveContents Read(string archive)
        {
            Reads.Add(archive);
            if (ReadFailure is not null)
            {
                throw ReadFailure;
            }

            return contents;
        }

        public void Extract(BackupImportPlan plan, string stagingRoot)
        {
            _ = plan;
            ExtractCalls.Add(stagingRoot);
        }

        public void CleanupStaging(string stagingRoot) => CleanupCalls.Add(stagingRoot);
    }

    private sealed class StubStagedBoardValidator : IBackupStagedBoardValidator
    {
        public List<string> StagingRoots { get; } = [];

        public void Validate(string stagingRoot, BackupImportPlan plan)
        {
            _ = plan;
            StagingRoots.Add(stagingRoot);
        }
    }

    private sealed class StubImportTarget : IBoardImportTarget
    {
        public List<string> Inspected { get; } = [];

        public List<(string Root, string StagingRoot, BackupImportPlan Plan)> Applied { get; } = [];

        public BackupImportTargetState State { get; init; } = new();

        public BackupImportTargetState Inspect(string root)
        {
            Inspected.Add(root);
            return State;
        }

        public void Apply(string root, string stagingRoot, BackupImportPlan plan) =>
            Applied.Add((root, stagingRoot, plan));
    }

    private sealed class StubReplaceTarget : IBoardReplaceTarget
    {
        public List<string> Recovered { get; } = [];

        public List<string> Inspected { get; } = [];

        public List<(string Root, string StagingRoot, BackupImportPlan Plan)> Applied { get; } = [];

        public BackupImportTargetState State { get; init; } = new();

        public BackupImportTargetState Inspect(string root)
        {
            Inspected.Add(root);
            return State;
        }

        public void RecoverInterruptedRestore(string root) => Recovered.Add(root);

        public void ApplyReplace(string root, string stagingRoot, BackupImportPlan plan) =>
            Applied.Add((root, stagingRoot, plan));
    }

    private sealed class StubExportOnlyBackupPort : IEngineBackupPort
    {
        public List<(string Archive, bool IncludeConfig)> Calls { get; } = [];

        public ExportFleetResult Export(string archive, bool includeConfig)
        {
            Calls.Add((archive, includeConfig));
            return new ExportFleetResult
            {
                Archive = archive,
                Schema = FleetBackupFormat.Schema,
                Format = FleetBackupFormat.Format,
                IncludesConfig = includeConfig,
                Entries = [],
            };
        }
    }

    private sealed class StubEngineImportPort : IEngineImportPort
    {
        public List<string> Calls { get; } = [];

        public ImportFleetResult Import(string archive, bool replace = false)
        {
            Calls.Add(archive);
            return new ImportFleetResult
            {
                Archive = archive,
                Schema = FleetBackupFormat.Schema,
                Format = FleetBackupFormat.Format,
                Entries = [],
            };
        }
    }

    private sealed class TempDirectory : IDisposable
    {
        public TempDirectory()
        {
            Root = Path.Combine(
                Path.GetTempPath(),
                "oc-fleet-backup-contract-" + Guid.NewGuid().ToString("N"));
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

    private static string[] ProductionSources()
    {
        var root = RepositoryRoot();
        var sources = Path.Combine(root, "src");
        return Directory.EnumerateFiles(sources, "*.cs", SearchOption.AllDirectories)
            .Where(path =>
            {
                var relative = RelativePath(path);
                return !relative.Contains("/obj/", StringComparison.Ordinal)
                       && !relative.Contains("/bin/", StringComparison.Ordinal);
            })
            .ToArray();
    }

    private static string[] OwnerPathsInStableOrder(IEnumerable<string> owners) =>
        owners.Order(StringComparer.Ordinal).ToArray();

    private static string ReadSource(string relativePath) =>
        File.ReadAllText(Path.Combine(RepositoryRoot(), relativePath));

    private static string RelativePath(string path) =>
        Path.GetRelativePath(RepositoryRoot(), path).Replace('\\', '/');

    private static string RepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory);
             directory is not null;
             directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "OcFleet.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException(
            $"Could not find OcFleet.slnx above {AppContext.BaseDirectory}.");
    }
}
