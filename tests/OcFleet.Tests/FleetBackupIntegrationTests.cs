using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using OcFleet.Core;
using OcFleet.Engine;
using TaskStatus = OcFleet.Core.TaskStatus;

namespace OcFleet.Tests;

/// <summary>
/// True external-boundary integration coverage for the backup export, import,
/// and restore paths. These tests compose the real SQLite snapshot, zip archive
/// writer, filesystem, and attachment store against temporary repositories and
/// inspect the resulting archive and snapshot bytes at the boundary.
/// </summary>
public sealed class FleetBackupIntegrationTests
{
    private static readonly SqliteBoardConnectionPool BoardPool = new();

    // Test kind: true external-boundary integration test.
    [Fact]
    public void ExportProducesPortableArchiveWithManifestChecksumsAndDurableState()
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = temp.Root;
        FleetBoard board = CreateBoard(root);
        FleetTask task = board.AddTask(new AddTaskRequest
        {
            Title = "Portable task",
            Acceptance = "exported",
            Ready = true,
            Touches = ["src/App.cs"],
        });
        FleetTask second = board.AddTask(new AddTaskRequest
        {
            Title = "Second task",
            Acceptance = "archived",
            Ready = true,
        });
        _ = board.AddAssumption("Keep exports read-only", "query boundary", task.Id, true, "fleet");
        FleetAttachment attachment = board.AddAttachment(new AddAttachmentRequest
        {
            TaskId = task.Id,
            FileName = "note.txt",
            MediaType = "text/plain",
            Content = "attachment bytes"u8.ToArray(),
        });

        IClock clock = TestClocks.Real();
        IFleetFileSystem files = TestFiles.FileSystem;
        _ = new FleetRules(root, clock, files).Add("Backup rule", "Keep exports portable.");
        _ = new FleetRuleReviews(root, clock, files).MarkReviewed();
        _ = new FleetBoardReviews(root, clock, TestBoards.Source(new SystemGitProbe()), files).SetTask(task.Id);
        _ = new FleetPostmortems(root, clock, files).Add(new PostmortemInput
        {
            Title = "Portable export",
            RootCause = "raw copy",
            Resolution = "consistent snapshot",
        });
        _ = new FleetArchives(root, clock, files).Archive(
            second.Id,
            TaskStatus.Cancelled,
            "completed export coverage",
            "fleet");
        _ = new FleetDeliveries(root, clock, files).Save(new DeliveryRecord
        {
            TaskId = task.Id,
            Branch = "feature/portable-export",
        });
        var sync = new FleetSyncStore(root, clock, files);
        sync.SaveConfig(new FleetSyncConfig { Enabled = true, Provider = "github" });
        sync.SaveLinks(new SyncLinkBook());
        sync.SaveState(new SyncState { LastResult = "ok" });
        sync.AppendEvent(new SyncEvent { At = "2026-01-01T00:00:00Z", Kind = "exported" });
        new FleetConfig { BaseBranch = "main", OpencodeBin = "/workspace/tools/opencode" }.Save(root, files);

        const string owner = "worker-owner";
        const string ownerSession = "ses_owner";
        const string reviewSession = "ses_review";
        const string verifySession = "ses_verify";
        var worktree = Path.Combine(root, ".fleet", "worktrees", task.Id);
        using (FleetDbContext database = new FleetDbContextFactory(root).Create())
        {
            TaskEntity entity = database.Tasks.Single(item => item.Id == task.Id);
            entity.Owner = owner;
            entity.OwnerSession = ownerSession;
            entity.LeaseUntil = "2026-01-01T01:00:00Z";
            entity.Worktree = worktree;
            entity.Branch = $"fleet/{task.Id}";
            entity.Status = TaskStatus.Review;
            database.Reviews.Add(new ReviewEntity
            {
                TaskId = task.Id,
                At = "2026-01-01T00:00:00Z",
                ModelFamily = "primary",
                ModelId = "reviewer-model",
                Verdict = ReviewVerdict.Approve,
                Summary = "ok",
                Findings = string.Empty,
                Session = reviewSession,
                HeadSha = "abc123",
            });
            database.Verifications.Add(new VerificationEntity
            {
                TaskId = task.Id,
                At = "2026-01-01T00:00:00Z",
                Status = VerificationStatus.Pass,
                Evidence = "tests",
                Session = verifySession,
                HeadSha = "abc123",
            });
            database.LogEvent(clock, task.Id, "rich", "fleet", new
            {
                keep = "visible",
                session = reviewSession,
                lease_until = "2026-01-01T01:00:00Z",
                worktree,
                nested = new { owner, okay = true },
                list = new object[]
                {
                    new { session_id = verifySession, note = "kept" },
                    "plain",
                },
            });
            database.LogEvent(clock, task.Id, "sensitive_actor", ownerSession, new { ok = true });
            database.LogEvent(clock, task.Id, "owner_actor", owner, new { ok = true });
            database.LogEvent(clock, task.Id, "no_actor", null, null);
            _ = database.SaveChanges();
        }

        using (var connection = new SqliteConnection($"Data Source={FleetRoot.BoardPath(root)};Pooling=False"))
        {
            connection.Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText =
                """
                INSERT INTO events (task_id, at, kind, actor, data)
                VALUES ($task, '2026-01-01T00:00:00Z', 'invalid_json', 'fleet', '{broken');
                INSERT INTO events (task_id, at, kind, actor, data)
                VALUES ($task, '2026-01-01T00:00:00Z', 'array_json', 'fleet', '["x"]');
                INSERT INTO events (task_id, at, kind, actor, data)
                VALUES (NULL, '2026-01-01T00:00:00Z', 'null_actor', NULL, '{}');
                """;
            command.Parameters.AddWithValue("$task", task.Id);
            _ = command.ExecuteNonQuery();
        }

        WriteFile(root, ".fleet/worktrees/T-0001/marker.txt", "worktree");
        WriteFile(root, ".fleet/integration/marker.txt", "integration");
        WriteFile(root, ".fleet/loop/state.json", "{}");
        WriteFile(root, ".fleet/loop/paused", "maintenance");
        WriteFile(root, ".fleet/loop/ticker.json", "{}");
        WriteFile(root, ".fleet/cache/repo.json", "{}");
        WriteFile(root, ".fleet/logs/loading.jsonl", "{}\n");
        WriteFile(root, ".fleet/artifacts/output.txt", "artifact");
        WriteFile(root, ".fleet/rules.lock", string.Empty);
        WriteFile(root, ".fleet/deliveries.lock", string.Empty);
        WriteFile(root, ".fleet/sync/sync.lock", string.Empty);
        WriteFile(root, ".fleet/fleet.sock", "socket");

        ClearBoardPool(FleetRoot.BoardPath(root));
        var before = HashTree(Path.Combine(root, FleetRoot.FleetDir));
        var archive = Path.Combine(root, "exports", "fleet.zip");
        ExportFleetHandler handler = CreateHandler();

        // Act
        ExportFleetResult result = FleetBackupExport.Execute(
            archive,
            new ExportFleetQuery { Root = root },
            handler,
            new ZipBackupArchive());

        // Assert
        Assert.Equal(archive, result.Archive);
        Assert.Equal(FleetBackupFormat.Schema, result.Schema);
        Assert.Equal(FleetBackupFormat.Format, result.Format);
        Assert.False(result.IncludesConfig);
        Assert.Empty(result.Warnings);
        ClearBoardPool(FleetRoot.BoardPath(root));
        Assert.Equal(
            before,
            HashTree(Path.Combine(root, FleetRoot.FleetDir)));

        using (var source = new SqliteConnection(
                   $"Data Source={FleetRoot.BoardPath(root)};Mode=ReadOnly;Pooling=False"))
        {
            source.Open();
            Assert.Equal(owner, Scalar(source, "SELECT owner FROM tasks WHERE id = $id", ("$id", task.Id)));
            Assert.Equal(ownerSession, Scalar(source, "SELECT owner_session FROM tasks WHERE id = $id", ("$id", task.Id)));
            Assert.Equal(worktree, Scalar(source, "SELECT worktree FROM tasks WHERE id = $id", ("$id", task.Id)));
            Assert.Equal(reviewSession, Scalar(source, "SELECT session FROM reviews"));
            Assert.Equal(verifySession, Scalar(source, "SELECT session FROM verifications"));
            Assert.Contains("session", (string)Scalar(source, "SELECT data FROM events WHERE kind = 'rich'")!, StringComparison.Ordinal);
        }

        using ZipArchive archiveFile = ZipFile.OpenRead(archive);
        var names = archiveFile.Entries.Select(entry => entry.FullName).ToArray();
        Assert.Equal(FleetBackupFormat.ManifestPath, names[0]);
        var expectedPayload = new[]
        {
            FleetRoot.PostmortemsMarkdownName,
            FleetRoot.RulesMarkdownName,
            $"attachments/{task.Id}/{attachment.Id}",
            FleetRoot.BoardReviewsName,
            FleetBackupFormat.BoardSnapshotPath,
            FleetRoot.DeliveriesName,
            FleetRoot.PostmortemsName,
            FleetRoot.RuleReviewsName,
            FleetRoot.RulesName,
            FleetRoot.ArchivesName,
            "sync/config.json",
            "sync/events.jsonl",
            "sync/links.json",
            "sync/state.json",
        }.OrderBy(path => path, StringComparer.Ordinal).ToArray();
        Assert.Equal(expectedPayload, names.Skip(1).ToArray());
        Assert.DoesNotContain("config.json", names);
        Assert.DoesNotContain(names, name =>
            name.Contains("worktrees", StringComparison.Ordinal)
            || name.Contains("integration", StringComparison.Ordinal)
            || name.Contains("loop", StringComparison.Ordinal)
            || name.Contains("cache", StringComparison.Ordinal)
            || name.Contains("logs", StringComparison.Ordinal)
            || name.Contains("artifacts", StringComparison.Ordinal)
            || name.EndsWith(".lock", StringComparison.Ordinal)
            || name.EndsWith(".sock", StringComparison.Ordinal));

        var manifestBytes = ReadEntry(archiveFile, FleetBackupFormat.ManifestPath);
        using var manifestDocument = JsonDocument.Parse(manifestBytes);
        JsonElement manifestRoot = manifestDocument.RootElement;
        Assert.Equal(FleetBackupFormat.Schema, manifestRoot.GetProperty("schema").GetInt32());
        Assert.Equal(FleetBackupFormat.Format, manifestRoot.GetProperty("format").GetString());
        Assert.False(manifestRoot.GetProperty("includes_config").GetBoolean());
        Assert.Empty(manifestRoot.GetProperty("warnings").EnumerateArray());
        JsonElement[] manifestEntries = manifestRoot.GetProperty("entries").EnumerateArray().ToArray();
        Assert.Equal(expectedPayload, manifestEntries.Select(entry => entry.GetProperty("path").GetString()!).ToArray());
        foreach (JsonElement manifestEntry in manifestEntries)
        {
            var path = manifestEntry.GetProperty("path").GetString()!;
            var bytes = ReadEntry(archiveFile, path);
            Assert.Equal(bytes.LongLength, manifestEntry.GetProperty("byte_size").GetInt64());
            Assert.Equal(AttachmentRules.ComputeSha256(bytes), manifestEntry.GetProperty("sha256").GetString());
        }

        var snapshotBytes = ReadEntry(archiveFile, FleetBackupFormat.BoardSnapshotPath);
        var snapshotText = Encoding.UTF8.GetString(snapshotBytes);
        Assert.DoesNotContain(owner, snapshotText, StringComparison.Ordinal);
        Assert.DoesNotContain(ownerSession, snapshotText, StringComparison.Ordinal);
        Assert.DoesNotContain(reviewSession, snapshotText, StringComparison.Ordinal);
        Assert.DoesNotContain(verifySession, snapshotText, StringComparison.Ordinal);
        Assert.DoesNotContain(worktree, snapshotText, StringComparison.Ordinal);
        using var snapshot = SnapshotDatabase.Open(snapshotBytes);
        Assert.Equal(2L, Scalar(snapshot.Connection, "SELECT COUNT(*) FROM tasks"));
        Assert.Equal(1L, Scalar(snapshot.Connection, "SELECT COUNT(*) FROM assumptions"));
        Assert.Equal(1L, Scalar(snapshot.Connection, "SELECT COUNT(*) FROM reviews"));
        Assert.Equal(1L, Scalar(snapshot.Connection, "SELECT COUNT(*) FROM verifications"));
        Assert.Equal(1L, Scalar(snapshot.Connection, "SELECT COUNT(*) FROM attachments"));
        Assert.True((long)Scalar(snapshot.Connection, "SELECT COUNT(*) FROM events")! >= 5);
        Assert.Equal("Portable task", Scalar(snapshot.Connection, "SELECT title FROM tasks WHERE id = $id", ("$id", task.Id)));
        Assert.Equal(DBNull.Value, Scalar(snapshot.Connection, "SELECT owner FROM tasks WHERE id = $id", ("$id", task.Id)));
        Assert.Equal(DBNull.Value, Scalar(snapshot.Connection, "SELECT owner_session FROM tasks WHERE id = $id", ("$id", task.Id)));
        Assert.Equal(DBNull.Value, Scalar(snapshot.Connection, "SELECT lease_until FROM tasks WHERE id = $id", ("$id", task.Id)));
        Assert.Equal(DBNull.Value, Scalar(snapshot.Connection, "SELECT worktree FROM tasks WHERE id = $id", ("$id", task.Id)));
        Assert.Equal($"fleet/{task.Id}", Scalar(snapshot.Connection, "SELECT branch FROM tasks WHERE id = $id", ("$id", task.Id)));
        Assert.Equal(DBNull.Value, Scalar(snapshot.Connection, "SELECT session FROM reviews"));
        Assert.Equal(DBNull.Value, Scalar(snapshot.Connection, "SELECT session FROM verifications"));

        (object Actor, string? Data) rich = EventRow(snapshot.Connection, "rich");
        Assert.Equal("fleet", rich.Actor);
        using var richData = JsonDocument.Parse(rich.Data!);
        JsonElement richRoot = richData.RootElement;
        Assert.Equal("visible", richRoot.GetProperty("keep").GetString());
        Assert.False(richRoot.TryGetProperty("session", out _));
        Assert.False(richRoot.TryGetProperty("lease_until", out _));
        Assert.False(richRoot.TryGetProperty("worktree", out _));
        Assert.True(richRoot.GetProperty("nested").GetProperty("okay").GetBoolean());
        Assert.False(richRoot.GetProperty("nested").TryGetProperty("owner", out _));
        Assert.Equal("kept", richRoot.GetProperty("list")[0].GetProperty("note").GetString());
        Assert.False(richRoot.GetProperty("list")[0].TryGetProperty("session_id", out _));
        Assert.Equal("plain", richRoot.GetProperty("list")[1].GetString());
        Assert.Equal(DBNull.Value, EventRow(snapshot.Connection, "sensitive_actor").Actor);
        Assert.Equal(DBNull.Value, EventRow(snapshot.Connection, "owner_actor").Actor);
        Assert.Equal(DBNull.Value, EventRow(snapshot.Connection, "no_actor").Actor);
        Assert.Equal(DBNull.Value, EventRow(snapshot.Connection, "null_actor").Actor);
        Assert.Equal("{}", EventRow(snapshot.Connection, "invalid_json").Data);
        Assert.Equal("{}", EventRow(snapshot.Connection, "array_json").Data);
        Assert.Equal("{}", EventRow(snapshot.Connection, "null_actor").Data);
    }

    // Test kind: true external-boundary integration test.
    [Fact]
    public void ExportIncludesConfigOnlyWhenExplicitlyRequestedAndWarns()
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = temp.Root;
        _ = CreateBoard(root);
        _ = new FleetRules(root, TestClocks.Real(), TestFiles.FileSystem).Add("Rule", "Text");
        IFleetFileSystem files = TestFiles.FileSystem;
        new FleetConfig { BaseBranch = "main", OpencodeBin = "/workspace/tools/opencode" }.Save(root, files);
        var archive = Path.Combine(root, "exports", "configured.zip");
        ExportFleetHandler handler = CreateHandler();
        ClearBoardPool(FleetRoot.BoardPath(root));

        // Act
        ExportFleetResult result = FleetBackupExport.Execute(
            archive,
            new ExportFleetQuery { Root = root, IncludeConfig = true },
            handler,
            new ZipBackupArchive());

        // Assert
        Assert.True(result.IncludesConfig);
        Assert.Equal([FleetBackupFormat.ConfigWarning], result.Warnings);
        using ZipArchive archiveFile = ZipFile.OpenRead(archive);
        ZipArchiveEntry entry = Assert.Single(archiveFile.Entries, item => item.FullName == "config.json");
        var bytes = ReadEntry(entry);
        Assert.Equal(File.ReadAllBytes(FleetRoot.ConfigPath(root)), bytes);
        using var manifestDocument = JsonDocument.Parse(ReadEntry(archiveFile, FleetBackupFormat.ManifestPath));
        Assert.True(manifestDocument.RootElement.GetProperty("includes_config").GetBoolean());
        Assert.Equal(
            FleetBackupFormat.ConfigWarning,
            manifestDocument.RootElement.GetProperty("warnings")[0].GetString());
        Assert.Contains(
            manifestDocument.RootElement.GetProperty("entries").EnumerateArray(),
            item => item.GetProperty("path").GetString() == "config.json");
    }

    // Test kind: true external-boundary integration test.
    [Fact]
    public void BackupSourceSkipsMissingDurableFilesAndNeverReadsExcludedState()
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = temp.Root;
        WriteFile(root, ".fleet/config.json", "{}");
        WriteFile(root, ".fleet/worktrees/T-0001/marker.txt", "worktree");
        WriteFile(root, ".fleet/integration/marker.txt", "integration");
        WriteFile(root, ".fleet/loop/state.json", "{}");
        WriteFile(root, ".fleet/cache/cache.json", "{}");
        WriteFile(root, ".fleet/logs/log.jsonl", "{}\n");
        WriteFile(root, ".fleet/rules.lock", string.Empty);
        var source = new FleetBackupSource();

        // Act
        IReadOnlyList<BackupArchiveEntry> entries = source.ReadDurableState(root, includeConfig: false);

        // Assert
        Assert.Empty(entries);
    }

    // Test kind: true external-boundary integration test.
    [Fact]
    public void BoardReadAllAttachmentEntriesReturnsVerifiedBytesInStableOrder()
    {
        // Arrange
        using var temp = new TempDirectory();
        FleetBoard board = CreateBoard(temp.Root);
        FleetTask first = board.AddTask(new AddTaskRequest { Title = "First" });
        FleetTask second = board.AddTask(new AddTaskRequest { Title = "Second" });
        var secondBytes = "second attachment"u8.ToArray();
        var firstBytes = "first attachment"u8.ToArray();
        FleetAttachment secondAttachment = board.AddAttachment(new AddAttachmentRequest
        {
            TaskId = second.Id,
            FileName = "second.txt",
            MediaType = "text/plain",
            Content = secondBytes,
        });
        FleetAttachment firstAttachment = board.AddAttachment(new AddAttachmentRequest
        {
            TaskId = first.Id,
            FileName = "first.txt",
            MediaType = "text/plain",
            Content = firstBytes,
        });

        // Act
        IReadOnlyList<BackupArchiveEntry> entries = board.ReadAllAttachmentEntries();

        // Assert
        Assert.Equal(
            new[]
            {
                $"attachments/{first.Id}/{firstAttachment.Id}",
                $"attachments/{second.Id}/{secondAttachment.Id}",
            },
            entries.Select(entry => entry.Path));
        Assert.Equal(firstBytes, entries[0].Content);
        Assert.Equal(secondBytes, entries[1].Content);
    }

    // Test kind: true external-boundary integration test.
    [Fact]
    public void BoardReadAllAttachmentEntriesReturnsEmptyWhenThereAreNoAttachments()
    {
        // Arrange
        using var temp = new TempDirectory();
        FleetBoard board = CreateBoard(temp.Root);
        _ = board.AddTask(new AddTaskRequest { Title = "Empty" });

        // Act
        IReadOnlyList<BackupArchiveEntry> entries = board.ReadAllAttachmentEntries();

        // Assert
        Assert.Empty(entries);
    }

    // Test kind: true external-boundary integration test.
    [Fact]
    public void ExportFailsWithoutWritingAnArchiveWhenAttachmentDataIsMissing()
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = temp.Root;
        FleetBoard board = CreateBoard(root);
        FleetTask task = board.AddTask(new AddTaskRequest { Title = "Missing attachment" });
        FleetAttachment attachment = board.AddAttachment(new AddAttachmentRequest
        {
            TaskId = task.Id,
            FileName = "missing.txt",
            MediaType = "text/plain",
            Content = "missing bytes"u8.ToArray(),
        });
        ClearBoardPool(FleetRoot.BoardPath(root));
        File.Delete(Path.Combine(root, attachment.StoragePath));
        var before = HashTree(Path.Combine(root, FleetRoot.FleetDir));
        var archive = Path.Combine(root, "missing.zip");
        ExportFleetHandler handler = CreateHandler();

        // Act
        FleetException error = Assert.Throws<FleetException>(() => FleetBackupExport.Execute(
            archive,
            new ExportFleetQuery { Root = root },
            handler,
            new ZipBackupArchive()));

        // Assert
        Assert.Equal("attachment_integrity", error.Code);
        Assert.False(File.Exists(archive));
        Assert.Equal(before, HashTree(Path.Combine(root, FleetRoot.FleetDir)));
    }

    // Test kind: true external-boundary integration test.
    [Fact]
    public void ExportFailsWithoutWritingAnArchiveWhenAttachmentBytesAreCorrupt()
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = temp.Root;
        FleetBoard board = CreateBoard(root);
        FleetTask task = board.AddTask(new AddTaskRequest { Title = "Corrupt attachment" });
        FleetAttachment attachment = board.AddAttachment(new AddAttachmentRequest
        {
            TaskId = task.Id,
            FileName = "corrupt.txt",
            MediaType = "text/plain",
            Content = "attachment bytes"u8.ToArray(),
        });
        ClearBoardPool(FleetRoot.BoardPath(root));
        File.WriteAllBytes(Path.Combine(root, attachment.StoragePath), "tampered bytes!!"u8.ToArray());
        var before = HashTree(Path.Combine(root, FleetRoot.FleetDir));
        var archive = Path.Combine(root, "corrupt.zip");
        ExportFleetHandler handler = CreateHandler();

        // Act
        FleetException error = Assert.Throws<FleetException>(() => FleetBackupExport.Execute(
            archive,
            new ExportFleetQuery { Root = root },
            handler,
            new ZipBackupArchive()));

        // Assert
        Assert.Equal("attachment_integrity", error.Code);
        Assert.False(File.Exists(archive));
        Assert.Equal(before, HashTree(Path.Combine(root, FleetRoot.FleetDir)));
    }

    // Test kind: true external-boundary integration test.
    [Fact]
    public void ZipArchiveIsDeterministicAndReplacesTheDestinationAtomically()
    {
        // Arrange
        using var temp = new TempDirectory();
        var destination = Path.Combine(temp.Root, "exports", "fleet.zip");
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        File.WriteAllText(destination, "stale archive");
        ExportFleetPlan plan = BackupArchivePlan.Create(
            [
                new BackupArchiveEntry("rules.json", "rules"u8.ToArray()),
                new BackupArchiveEntry("board.sqlite3", "board"u8.ToArray()),
                new BackupArchiveEntry("attachments/T-0001/A-abc123", "bytes"u8.ToArray()),
            ],
            includesConfig: false,
            warnings: []);
        var writer = new ZipBackupArchive();
        writer.Write(destination, plan);
        var baseline = File.ReadAllBytes(destination);

        // Act
        writer.Write(destination, plan);
        var second = File.ReadAllBytes(destination);

        // Assert
        Assert.Equal(baseline, second);
        Assert.Equal(baseline, File.ReadAllBytes(destination));
        Assert.Empty(Directory.EnumerateFiles(Path.GetDirectoryName(destination)!, "*.tmp-*"));
        using ZipArchive archiveFile = ZipFile.OpenRead(destination);
        Assert.Equal(
            ["manifest.json", "attachments/T-0001/A-abc123", "board.sqlite3", "rules.json"],
            archiveFile.Entries.Select(entry => entry.FullName));
        Assert.All(
            archiveFile.Entries,
            entry => Assert.Equal(new DateTime(1980, 1, 1, 0, 0, 0, DateTimeKind.Unspecified), entry.LastWriteTime.DateTime));
    }

    // Test kind: true external-boundary integration test.
    [Fact]
    public void ZipArchiveRejectsABlankDestination()
    {
        // Arrange
        ExportFleetPlan plan = BackupArchivePlan.Create(
            [new BackupArchiveEntry("rules.json", "rules"u8.ToArray())],
            includesConfig: false,
            warnings: []);
        var writer = new ZipBackupArchive();

        // Act
        FleetException error = Assert.Throws<FleetException>(() => writer.Write("  ", plan));

        // Assert
        Assert.Equal("invalid_params", error.Code);
    }

    // Test kind: true external-boundary integration test.
    [Fact]
    public void ZipArchiveCleansUpTheTemporaryFileWhenTheDestinationCannotBeReplaced()
    {
        // Arrange
        using var temp = new TempDirectory();
        var destination = Path.Combine(temp.Root, "occupied");
        Directory.CreateDirectory(destination);
        ExportFleetPlan plan = BackupArchivePlan.Create(
            [new BackupArchiveEntry("rules.json", "rules"u8.ToArray())],
            includesConfig: false,
            warnings: []);
        var writer = new ZipBackupArchive();

        // Act
        FleetException error = Assert.Throws<FleetException>(() => writer.Write(destination, plan));

        // Assert
        Assert.Equal("backup_write_failed", error.Code);
        Assert.True(Directory.Exists(destination));
        Assert.Empty(Directory.EnumerateFiles(temp.Root, "occupied.tmp-*"));
    }

    // Test kind: true external-boundary integration test.
    [Fact]
    public void ZipArchiveReportsFailureWhenTheTemporaryFileCannotBeCreated()
    {
        // Arrange
        using var temp = new TempDirectory();
        var blocker = Path.Combine(temp.Root, "blocker");
        File.WriteAllText(blocker, "file");
        var destination = Path.Combine(blocker, "out.zip");
        ExportFleetPlan plan = BackupArchivePlan.Create(
            [new BackupArchiveEntry("rules.json", "rules"u8.ToArray())],
            includesConfig: false,
            warnings: []);
        var writer = new ZipBackupArchive();

        // Act
        FleetException error = Assert.Throws<FleetException>(() => writer.Write(destination, plan));

        // Assert
        Assert.Equal("backup_write_failed", error.Code);
        Assert.Equal("file", File.ReadAllText(blocker));
        Assert.False(File.Exists(destination));
    }

    // Test kind: true external-boundary integration test.
    [Fact]
    public void SnapshotPortRejectsAMissingBoard()
    {
        // Arrange
        using var temp = new TempDirectory();
        var port = new SqliteBoardSnapshotPort();

        // Act
        FleetException error = Assert.Throws<FleetException>(() => port.Capture(temp.Root));

        // Assert
        Assert.Equal("not_initialized", error.Code);
    }

    // Test kind: true external-boundary integration test.
    [Fact]
    public void SnapshotPortWrapsCorruptDatabaseErrors()
    {
        // Arrange
        using var temp = new TempDirectory();
        WriteFile(temp.Root, ".fleet/board.sqlite3", "not a sqlite database");
        var port = new SqliteBoardSnapshotPort();

        // Act
        FleetException error = Assert.Throws<FleetException>(() => port.Capture(temp.Root));

        // Assert
        Assert.Equal("backup_snapshot_failed", error.Code);
    }

    // Test kind: true external-boundary integration test.
    [Fact]
    public void SnapshotPortReadsThePlainDatabaseWhenAnEmptyWriteAheadLogFileExists()
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = temp.Root;
        _ = CreateBoard(root).AddTask(new AddTaskRequest { Title = "Empty wal" });
        var databasePath = FleetRoot.BoardPath(root);
        BoardPool.Clear(root);
        var emptyWal = databasePath + "-wal";
        File.WriteAllBytes(emptyWal, []);
        BoardPool.Clear(root);
        var before = HashTree(Path.Combine(root, FleetRoot.FleetDir));

        // Act
        var snapshotBytes = new SqliteBoardSnapshotPort().Capture(root);

        // Assert
        using var snapshot = BoardSnapshotFixture.Open(snapshotBytes);
        Assert.Equal(1L, snapshot.TaskCount);
        Assert.True(File.Exists(emptyWal));
        Assert.Equal(0L, new FileInfo(emptyWal).Length);
        Assert.Equal(before, HashTree(Path.Combine(root, FleetRoot.FleetDir)));
    }

    // Test kind: true external-boundary integration test.
    [Fact]
    public void SnapshotPortCapturesUncheckpointedWriteAheadLogState()
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = temp.Root;
        _ = CreateBoard(root).AddTask(new AddTaskRequest { Title = "Wal task" });
        BoardPool.Clear(root);
        using var writer = new BoardWalFixture(root, "wal_marker", "from-wal");

        // Act
        var snapshotBytes = new SqliteBoardSnapshotPort().Capture(root);

        // Assert
        using var snapshot = BoardSnapshotFixture.Open(snapshotBytes);
        Assert.Equal("from-wal", snapshot.ReadMetaValue("wal_marker"));
    }

    // Test kind: true external-boundary integration test.
    [Fact]
    public void SnapshotPortRetriesWhileAConcurrentWriterHoldsADatabaseLock()
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = temp.Root;
        FleetBoard board = CreateBoard(root);
        FleetTask task = board.AddTask(new AddTaskRequest
        {
            Title = "Committed task",
            Acceptance = "captured while contended",
            Ready = true,
        });
        BoardPool.Clear(root);
        var fixture = new BoardLockFixture(root);
        var before = HashTree(Path.Combine(root, FleetRoot.FleetDir));
        using IBoardLockLease blocker = fixture.AcquireExclusive();
        var clock = new LockReleasingClock(blocker.Release);
        var port = new SqliteBoardSnapshotPort(new SystemBackupFileSystem(), clock, busyTimeoutSeconds: 0);

        // Act
        var snapshotBytes = port.Capture(root);

        // Assert
        Assert.Equal([TimeSpan.FromMilliseconds(25)], clock.Sleeps);
        using var snapshot = BoardSnapshotFixture.Open(snapshotBytes);
        BoardSnapshotFixture.SnapshotTask committed = snapshot.ReadTask(task.Id);
        Assert.Equal(task.Id, committed.Id);
        Assert.Equal("Committed task", committed.Title);
        Assert.Equal(before, HashTree(Path.Combine(root, FleetRoot.FleetDir)));
    }

    // Test kind: true external-boundary integration test.
    [Fact]
    public void SnapshotPortMapsExhaustedBusyRetriesAndDeletesEveryTemporaryCopy()
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = temp.Root;
        _ = CreateBoard(root).AddTask(new AddTaskRequest { Title = "Always locked" });
        BoardPool.Clear(root);
        using IBoardLockLease blocker = new BoardLockFixture(root).AcquireExclusive();
        TestClock clock = TestClocks.Fixed("2026-01-02T03:04:05Z");
        var files = new TrackingBackupFileSystem();
        var port = new SqliteBoardSnapshotPort(files, clock, busyTimeoutSeconds: 0);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => port.Capture(root));

        // Assert
        Assert.Equal("backup_snapshot_failed", error.Code);
        Assert.StartsWith("cannot snapshot board:", error.Message, StringComparison.Ordinal);
        Assert.Equal(7, clock.Sleeps.Count);
        Assert.Equal(8, files.TemporaryPaths.Count);
        Assert.Equal(files.TemporaryPaths, files.DeletedPaths);
        Assert.All(files.TemporaryPaths, path => Assert.False(File.Exists(path)));
    }

    // Test kind: true external-boundary integration test.
    [Fact]
    public void SnapshotPortWaitsPastTheRetryBackoffWindowForAConcurrentWriter()
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = temp.Root;
        FleetBoard board = CreateBoard(root);
        FleetTask task = board.AddTask(new AddTaskRequest
        {
            Title = "Committed task",
            Acceptance = "captured after long contention",
            Ready = true,
        });
        BoardPool.Clear(root);
        var fixture = new BoardLockFixture(root);
        var before = HashTree(Path.Combine(root, FleetRoot.FleetDir));
        using IBoardLockLease blocker = fixture.AcquireExclusive();
        var clock = new AdvancingLockClock(blocker.Release, TimeSpan.FromSeconds(5));
        var port = new SqliteBoardSnapshotPort(
            new SystemBackupFileSystem(),
            clock,
            busyTimeoutSeconds: 30,
            clock);

        // Act
        var snapshotBytes = port.Capture(root);

        // Assert
        Assert.True(clock.Elapsed >= TimeSpan.FromSeconds(5));
        using var snapshot = BoardSnapshotFixture.Open(snapshotBytes);
        BoardSnapshotFixture.SnapshotTask committed = snapshot.ReadTask(task.Id);
        Assert.Equal(task.Id, committed.Id);
        Assert.Equal("Committed task", committed.Title);
        Assert.Equal(before, HashTree(Path.Combine(root, FleetRoot.FleetDir)));
    }

    // Test kind: true external-boundary integration test.
    [Fact]
    public void SnapshotPortBoundsTheBackupWaitWhenTheLockNeverReleases()
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = temp.Root;
        _ = CreateBoard(root).AddTask(new AddTaskRequest { Title = "Always locked" });
        BoardPool.Clear(root);
        using IBoardLockLease blocker = new BoardLockFixture(root).AcquireExclusive();
        var clock = new AdvancingClock();
        var files = new TrackingBackupFileSystem();
        var port = new SqliteBoardSnapshotPort(files, clock, busyTimeoutSeconds: 1, clock);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => port.Capture(root));

        // Assert
        Assert.Equal("backup_snapshot_failed", error.Code);
        Assert.StartsWith("cannot snapshot board:", error.Message, StringComparison.Ordinal);
        Assert.InRange(clock.Elapsed, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2));
        Assert.Single(files.TemporaryPaths);
        Assert.Equal(files.TemporaryPaths, files.DeletedPaths);
        Assert.All(files.TemporaryPaths, path => Assert.False(File.Exists(path)));
    }

    // Test kind: true external-boundary integration test.
    [Fact]
    public void SnapshotPortStopsAtTheMonotonicDeadlineWhenALockReleasesAfterAnOverrun()
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = temp.Root;
        _ = CreateBoard(root).AddTask(new AddTaskRequest { Title = "Released after deadline" });
        BoardPool.Clear(root);
        using IBoardLockLease blocker = new BoardLockFixture(root).AcquireExclusive();
        var clock = new OverrunningLockClock(
            blocker.Release,
            overrun: TimeSpan.FromSeconds(2),
            wallStep: TimeSpan.FromSeconds(-10));
        var files = new TrackingBackupFileSystem();
        var port = new SqliteBoardSnapshotPort(files, clock, busyTimeoutSeconds: 1, clock);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => port.Capture(root));

        // Assert
        Assert.Equal("backup_snapshot_failed", error.Code);
        Assert.StartsWith("cannot snapshot board:", error.Message, StringComparison.Ordinal);
        Assert.Contains("1s timeout", error.Message, StringComparison.Ordinal);
        Assert.Equal([TimeSpan.FromMilliseconds(25)], clock.Sleeps);
        Assert.True(clock.Elapsed >= TimeSpan.FromSeconds(1));
        Assert.Single(files.TemporaryPaths);
        Assert.Equal(files.TemporaryPaths, files.DeletedPaths);
        Assert.All(files.TemporaryPaths, path => Assert.False(File.Exists(path)));
    }

    // Test kind: collaboration test.
    [Fact]
    public void SnapshotPortRejectsAnExpiredFirstAttemptAsATimeoutAndDeletesTheTemporaryCopy()
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = temp.Root;
        _ = CreateBoard(root).AddTask(new AddTaskRequest { Title = "Unlocked board" });
        var clock = new PausedPastDeadlineClock(TimeSpan.FromSeconds(2));
        var files = new TrackingBackupFileSystem();
        var port = new SqliteBoardSnapshotPort(files, clock, busyTimeoutSeconds: 1, clock);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => port.Capture(root));

        // Assert
        Assert.Equal("backup_snapshot_failed", error.Code);
        Assert.Contains("timed out before the first attempt", error.Message, StringComparison.Ordinal);
        Assert.Contains("1s timeout", error.Message, StringComparison.Ordinal);
        Assert.Empty(clock.Sleeps);
        Assert.Single(files.TemporaryPaths);
        Assert.Equal(files.TemporaryPaths, files.DeletedPaths);
        Assert.All(files.TemporaryPaths, path => Assert.False(File.Exists(path)));
    }

    // Test kind: true external-boundary integration test.
    [Fact]
    public void ExportClearsHistoricalOwnerActorsWhenTaskOwnersWereCleared()
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = temp.Root;
        FleetBoard board = CreateBoard(root);
        FleetTask task = board.AddTask(new AddTaskRequest
        {
            Title = "Cleared owner",
            Acceptance = "history preserved",
        });
        const string formerOwner = "former-owner";
        const string formerSession = "ses_former";
        using (FleetDbContext database = new FleetDbContextFactory(root).Create())
        {
            TaskEntity entity = database.Tasks.Single(item => item.Id == task.Id);
            entity.Owner = formerOwner;
            entity.OwnerSession = formerSession;
            _ = database.SaveChanges();
            entity.Owner = null;
            entity.OwnerSession = null;
            IClock clock = TestClocks.Real();
            database.LogEvent(clock, task.Id, "promoted", formerOwner, new { from = "backlog", priority = 1 });
            database.LogEvent(clock, task.Id, "claimed", formerOwner, new { session = formerSession });
            database.LogEvent(clock, task.Id, "worktree_ready", formerOwner, new { branch = "fleet/example" });
            database.LogEvent(clock, task.Id, "updated", formerOwner, new { note = "historical" });
            _ = database.SaveChanges();
        }

        var archive = Path.Combine(root, "exports", "cleared-owner.zip");
        ExportFleetHandler handler = CreateHandler();
        ClearBoardPool(FleetRoot.BoardPath(root));

        // Act
        _ = FleetBackupExport.Execute(
            archive,
            new ExportFleetQuery { Root = root },
            handler,
            new ZipBackupArchive());

        // Assert
        using ZipArchive archiveFile = ZipFile.OpenRead(archive);
        var snapshotBytes = ReadEntry(archiveFile, FleetBackupFormat.BoardSnapshotPath);
        var snapshotText = Encoding.UTF8.GetString(snapshotBytes);
        Assert.DoesNotContain(formerOwner, snapshotText, StringComparison.Ordinal);
        Assert.DoesNotContain(formerSession, snapshotText, StringComparison.Ordinal);
        using var snapshot = SnapshotDatabase.Open(snapshotBytes);
        Assert.Equal(DBNull.Value, Scalar(snapshot.Connection, "SELECT owner FROM tasks WHERE id = $id", ("$id", task.Id)));
        Assert.Equal(DBNull.Value, EventRow(snapshot.Connection, "promoted").Actor);
        Assert.Equal(DBNull.Value, EventRow(snapshot.Connection, "claimed").Actor);
        Assert.Equal(DBNull.Value, EventRow(snapshot.Connection, "worktree_ready").Actor);
        Assert.Equal(DBNull.Value, EventRow(snapshot.Connection, "updated").Actor);
    }

    // Test kind: true external-boundary integration test.
    [Fact]
    public void AttachmentReaderReadsAttachmentRowsFromTheCapturedSnapshot()
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = temp.Root;
        FleetBoard board = CreateBoard(root);
        FleetTask task = board.AddTask(new AddTaskRequest { Title = "Snapshot attachments" });
        var firstBytes = "first attachment"u8.ToArray();
        FleetAttachment first = board.AddAttachment(new AddAttachmentRequest
        {
            TaskId = task.Id,
            FileName = "first.txt",
            MediaType = "text/plain",
            Content = firstBytes,
        });
        var snapshotBytes = new SqliteBoardSnapshotPort().Capture(root);
        _ = board.AddAttachment(new AddAttachmentRequest
        {
            TaskId = task.Id,
            FileName = "second.txt",
            MediaType = "text/plain",
            Content = "second attachment"u8.ToArray(),
        });
        var reader = new SqliteBackupAttachmentReader();

        // Act
        IReadOnlyList<BackupArchiveEntry> entries = reader.ReadAll(root, snapshotBytes);

        // Assert
        Assert.Equal(2, board.ListAttachments(task.Id).Count);
        BackupArchiveEntry entry = Assert.Single(entries);
        Assert.Equal($"attachments/{task.Id}/{first.Id}", entry.Path);
        Assert.Equal(firstBytes, entry.Content);
    }

    // Test kind: true external-boundary integration test.
    [Fact]
    public void BackupSourcePreservesExactDurableFileBytes()
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = temp.Root;
        var rulesPath = FleetRoot.RulesPath(root);
        Directory.CreateDirectory(Path.GetDirectoryName(rulesPath)!);
        var bytes = new byte[] { 0xEF, 0xBB, 0xBF, (byte)'{', (byte)'}' };
        File.WriteAllBytes(rulesPath, bytes);
        var source = new FleetBackupSource();

        // Act
        IReadOnlyList<BackupArchiveEntry> entries = source.ReadDurableState(root, includeConfig: false);

        // Assert
        BackupArchiveEntry entry = Assert.Single(entries);
        Assert.Equal(FleetRoot.RulesName, entry.Path);
        Assert.Equal(bytes, entry.Content);
    }

    // Test kind: true external-boundary integration test.
    [Fact]
    public void ImportRestoresAllDurableStateAndResetsActiveClaimsIntoAnEmptyRoot()
    {
        // Arrange
        using var temp = new TempDirectory();
        var sourceRoot = Path.Combine(temp.Root, "source");
        Directory.CreateDirectory(sourceRoot);
        FleetBoard board = CreateBoard(sourceRoot);
        FleetTask active = board.AddTask(new AddTaskRequest
        {
            Title = "Active claim",
            Acceptance = "imported",
            Ready = true,
            Touches = ["src/App.cs"],
        });
        FleetTask done = board.AddTask(new AddTaskRequest
        {
            Title = "Completed work",
            Acceptance = "verified",
            Ready = true,
        });
        FleetTask archived = board.AddTask(new AddTaskRequest
        {
            Title = "Archived work",
            Acceptance = "cancelled",
            Ready = true,
        });
        _ = board.AddAssumption("Keep import validation read-only", "boundary", active.Id, true, "fleet");
        var activeAttachmentBytes = "active attachment"u8.ToArray();
        FleetAttachment activeAttachment = board.AddAttachment(new AddAttachmentRequest
        {
            TaskId = active.Id,
            FileName = "active.txt",
            MediaType = "text/plain",
            Content = activeAttachmentBytes,
        });
        var doneAttachmentBytes = "done attachment"u8.ToArray();
        FleetAttachment doneAttachment = board.AddAttachment(new AddAttachmentRequest
        {
            TaskId = done.Id,
            FileName = "done.txt",
            MediaType = "text/plain",
            Content = doneAttachmentBytes,
        });
        IClock clock = TestClocks.Real();
        IFleetFileSystem files = TestFiles.FileSystem;
        ProjectRule rule = new FleetRules(sourceRoot, clock, files).Add("Import rule", "Restore durable state exactly.");
        _ = new FleetRuleReviews(sourceRoot, clock, files).MarkReviewed();
        _ = new FleetBoardReviews(sourceRoot, clock, TestBoards.Source(new SystemGitProbe()), files).SetTask(active.Id);
        Postmortem postmortem = new FleetPostmortems(sourceRoot, clock, files).Add(new PostmortemInput
        {
            Title = "Import postmortem",
            RootCause = "missing validation",
            Resolution = "strict preflight",
            RuleIds = [rule.Id],
        });
        _ = new FleetArchives(sourceRoot, clock, files).Archive(
            archived.Id,
            TaskStatus.Cancelled,
            "completed export coverage",
            "fleet");
        _ = new FleetDeliveries(sourceRoot, clock, files).Save(new DeliveryRecord
        {
            TaskId = done.Id,
            Branch = $"fleet/{done.Id}",
        });
        var sync = new FleetSyncStore(sourceRoot, clock, files);
        sync.SaveConfig(new FleetSyncConfig { Enabled = true, Provider = "github" });
        sync.SaveLinks(new SyncLinkBook());
        sync.SaveState(new SyncState { LastResult = "ok" });
        sync.AppendEvent(new SyncEvent { At = "2026-01-01T00:00:00Z", Kind = "imported" });
        new FleetConfig { BaseBranch = "main", OpencodeBin = "/workspace/tools/opencode" }.Save(sourceRoot, files);

        const string owner = "worker-owner";
        const string ownerSession = "ses_owner";
        const string reviewSession = "ses_review";
        const string verifySession = "ses_verify";
        var worktree = Path.Combine(sourceRoot, ".fleet", "worktrees", active.Id);
        using (FleetDbContext database = new FleetDbContextFactory(sourceRoot).Create())
        {
            TaskEntity activeEntity = database.Tasks.Single(item => item.Id == active.Id);
            activeEntity.Status = TaskStatus.Doing;
            activeEntity.Owner = owner;
            activeEntity.OwnerSession = ownerSession;
            activeEntity.LeaseUntil = "2026-01-01T01:00:00Z";
            activeEntity.Worktree = worktree;
            activeEntity.Branch = $"fleet/{active.Id}";
            activeEntity.Attempts = 2;
            TaskEntity doneEntity = database.Tasks.Single(item => item.Id == done.Id);
            doneEntity.Status = TaskStatus.Done;
            doneEntity.CompletedAt = "2026-01-01T02:00:00Z";
            doneEntity.Branch = $"fleet/{done.Id}";
            doneEntity.HeadSha = "abc123";
            database.Reviews.Add(new ReviewEntity
            {
                TaskId = done.Id,
                At = "2026-01-01T00:00:00Z",
                ModelFamily = "primary",
                ModelId = "reviewer-model",
                Verdict = ReviewVerdict.Approve,
                Summary = "looks good",
                Findings = "none",
                Session = reviewSession,
                HeadSha = "abc123",
            });
            database.Verifications.Add(new VerificationEntity
            {
                TaskId = done.Id,
                At = "2026-01-01T00:00:00Z",
                Status = VerificationStatus.Pass,
                Evidence = "tests pass",
                Session = verifySession,
                HeadSha = "abc123",
            });
            database.LogEvent(clock, active.Id, "note", "fleet", new { keep = "visible" });
            _ = database.SaveChanges();
        }

        var archive = Path.Combine(temp.Root, "exports", "fleet.zip");
        ClearBoardPool(FleetRoot.BoardPath(sourceRoot));
        ExportFleetResult exportResult = FleetBackupExport.Execute(
            archive,
            new ExportFleetQuery { Root = sourceRoot, IncludeConfig = true },
            CreateHandler(),
            new ZipBackupArchive());
        var expectedFiles = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var name in FleetBackupFormat.DurableFiles.Append(FleetRoot.ConfigName))
        {
            var sourcePath = Path.Combine(sourceRoot, FleetRoot.FleetDir, name.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(sourcePath))
            {
                expectedFiles[name] = File.ReadAllBytes(sourcePath);
            }
        }

        byte[] snapshotBytes;
        using (ZipArchive archiveFile = ZipFile.OpenRead(archive))
        {
            snapshotBytes = ReadEntry(archiveFile, FleetBackupFormat.BoardSnapshotPath);
        }

        using var snapshot = SnapshotDatabase.Open(snapshotBytes);
        var snapshotEventCount = (long)Scalar(snapshot.Connection, "SELECT COUNT(*) FROM events")!;
        var targetRoot = Path.Combine(temp.Root, "target");
        Directory.CreateDirectory(targetRoot);

        // Act
        ImportFleetResult result = ExecuteImport(archive, targetRoot);

        // Assert
        Assert.Equal(archive, result.Archive);
        Assert.Equal(FleetBackupFormat.Schema, result.Schema);
        Assert.Equal(FleetBackupFormat.Format, result.Format);
        Assert.True(result.IncludesConfig);
        Assert.Equal([FleetBackupFormat.ConfigWarning], result.Warnings);
        Assert.Equal(exportResult.Entries.Select(entry => entry.Path), result.Entries.Select(entry => entry.Path));
        Assert.False(Directory.Exists(FleetRoot.BackupStagingPath(targetRoot)));
        var lockPath = FleetRoot.BackupLockPath(
            targetRoot,
            Path.Combine(Path.GetDirectoryName(targetRoot)!, "backup-locks"));
        Assert.True(File.Exists(lockPath));
        Assert.False(lockPath.StartsWith(targetRoot, StringComparison.Ordinal));
        Assert.False(File.Exists(Path.Combine(FleetRoot.FleetDirPath(targetRoot), "backup.lock")));
        foreach (var name in FleetBackupFormat.DurableFiles.Append(FleetRoot.ConfigName))
        {
            var targetPath = Path.Combine(targetRoot, FleetRoot.FleetDir, name.Replace('/', Path.DirectorySeparatorChar));
            if (expectedFiles.TryGetValue(name, out var expected))
            {
                Assert.Equal(expected, File.ReadAllBytes(targetPath));
            }
            else
            {
                Assert.False(File.Exists(targetPath));
            }
        }

        FleetBoard imported = TestBoards.Open(targetRoot);
        FleetTask importedActive = imported.GetTask(active.Id, includeReviews: true, includeAttachments: true);
        Assert.Equal(TaskStatus.Ready, importedActive.Status);
        Assert.Null(importedActive.Owner);
        Assert.Null(importedActive.OwnerSession);
        Assert.Null(importedActive.LeaseUntil);
        Assert.Null(importedActive.Worktree);
        Assert.Equal($"fleet/{active.Id}", importedActive.Branch);
        Assert.Equal(2, importedActive.Attempts);
        Assert.Equal("Active claim", importedActive.Title);

        FleetTask importedDone = imported.GetTask(done.Id, includeReviews: true, includeAttachments: true);
        Assert.Equal(TaskStatus.Done, importedDone.Status);
        Assert.Equal("abc123", importedDone.HeadSha);
        Assert.Equal("2026-01-01T02:00:00Z", importedDone.CompletedAt);
        Assert.Equal($"fleet/{done.Id}", importedDone.Branch);
        ReviewRecord review = Assert.Single(importedDone.Reviews!);
        Assert.Equal(ReviewVerdict.Approve, review.Verdict);
        Assert.Equal("looks good", review.Summary);
        Assert.Equal("none", review.Findings);
        Assert.Null(review.Session);
        VerificationRecord verification = Assert.Single(importedDone.Verifications!);
        Assert.Equal(VerificationStatus.Pass, verification.Status);
        Assert.Equal("tests pass", verification.Evidence);
        Assert.Null(verification.Session);
        Assert.Equal(TaskStatus.Ready, imported.GetTask(archived.Id).Status);
        Assert.DoesNotContain(imported.ListTasks(includeArchived: false), item => item.Id == archived.Id);
        Assert.Contains(imported.ListTasks(includeArchived: true), item => item.Id == archived.Id);

        IReadOnlyList<AssumptionRecord> assumptions = imported.ListAssumptions();
        Assert.Contains(assumptions, item => item.Text == "Keep import validation read-only" && item.TaskId == active.Id);
        Assert.Equal("Import postmortem", Assert.Single(new FleetPostmortems(targetRoot, clock, files).List()).Title);
        Assert.Equal("Restore durable state exactly.", Assert.Single(new FleetRules(targetRoot, clock, files).List()).Text);
        Assert.Equal(postmortem.Id, new FleetPostmortems(targetRoot, clock, files).Get(postmortem.Id).Id);
        Assert.Equal(rule.Id, new FleetRules(targetRoot, clock, files).Get(rule.Id).Id);
        DeliveryRecord delivery = imported.GetTask(done.Id).Delivery!;
        Assert.Equal(done.Id, delivery.TaskId);
        Assert.Equal($"fleet/{done.Id}", delivery.Branch);

        using (var connection = new SqliteConnection($"Data Source={FleetRoot.BoardPath(targetRoot)};Mode=ReadOnly;Pooling=False"))
        {
            connection.Open();
            Assert.Equal(snapshotEventCount, (long)Scalar(connection, "SELECT COUNT(*) FROM events")!);
            Assert.Equal(
                "visible",
                JsonElement.Parse((string)Scalar(
                    connection,
                    "SELECT data FROM events WHERE kind = 'note'")!).GetProperty("keep").GetString());
            Assert.Equal(
                $".fleet/attachments/{active.Id}/{activeAttachment.Id}",
                Scalar(connection, "SELECT storage_path FROM attachments WHERE id = $id", ("$id", activeAttachment.Id)));
            Assert.Equal(
                activeAttachmentBytes.LongLength,
                (long)Scalar(connection, "SELECT byte_size FROM attachments WHERE id = $id", ("$id", activeAttachment.Id))!);
            Assert.Equal(
                AttachmentRules.ComputeSha256(activeAttachmentBytes),
                Scalar(connection, "SELECT sha256 FROM attachments WHERE id = $id", ("$id", activeAttachment.Id)));
            Assert.Equal(
                doneAttachmentBytes.LongLength,
                (long)Scalar(connection, "SELECT byte_size FROM attachments WHERE id = $id", ("$id", doneAttachment.Id))!);
        }

        Assert.Equal(activeAttachmentBytes, imported.OpenAttachment(active.Id, activeAttachment.Id));
        Assert.Equal(doneAttachmentBytes, imported.OpenAttachment(done.Id, doneAttachment.Id));
        IReadOnlyList<FleetAttachment> stored = imported.ListAttachments(active.Id);
        FleetAttachment storedAttachment = Assert.Single(stored);
        Assert.Equal(activeAttachment.Id, storedAttachment.Id);
        Assert.Equal(AttachmentRules.StoragePath(active.Id, activeAttachment.Id), storedAttachment.StoragePath);
        Assert.Equal(activeAttachmentBytes, File.ReadAllBytes(Path.Combine(targetRoot, storedAttachment.StoragePath)));
    }

    // Test kind: true external-boundary integration test.
    [Fact]
    public void ImportMigratesLegacyBoardSchemaAndWritesCurrentSchemaMarker()
    {
        // Arrange
        using var temp = new TempDirectory();
        var sourceRoot = Path.Combine(temp.Root, "source");
        Directory.CreateDirectory(sourceRoot);
        FleetBoard board = CreateBoard(sourceRoot);
        FleetTask task = board.AddTask(new AddTaskRequest { Title = "Legacy task", Acceptance = "kept", Ready = true });
        using (FleetDbContext database = new FleetDbContextFactory(sourceRoot).Create())
        {
            TaskEntity entity = database.Tasks.Single(item => item.Id == task.Id);
            entity.Status = TaskStatus.Doing;
            entity.Owner = "legacy-owner";
            entity.OwnerSession = "ses_legacy";
            entity.LeaseUntil = "2026-01-01T01:00:00Z";
            entity.Worktree = "/workspace/legacy-worktree";
            entity.Branch = $"fleet/{task.Id}";
            entity.Attempts = 3;
            database.Reviews.Add(new ReviewEntity
            {
                TaskId = task.Id,
                At = "2026-01-01T00:00:00Z",
                ModelFamily = "primary",
                Verdict = ReviewVerdict.Approve,
                Summary = "legacy review",
                Findings = "kept",
                Session = "ses_review",
                HeadSha = "abc123",
            });
            database.Verifications.Add(new VerificationEntity
            {
                TaskId = task.Id,
                At = "2026-01-01T00:00:00Z",
                Status = VerificationStatus.Pass,
                Evidence = "legacy evidence",
                Session = "ses_verify",
                HeadSha = "abc123",
            });
            _ = database.SaveChanges();
        }

        ClearBoardPool(FleetRoot.BoardPath(sourceRoot));
        var archive = Path.Combine(temp.Root, "legacy.zip");
        var sourceDatabase = Path.Combine(temp.Root, "legacy.sqlite3");
        File.Copy(FleetRoot.BoardPath(sourceRoot), sourceDatabase);
        ExecuteSql(sourceDatabase, "DROP TABLE IF EXISTS attachments; DELETE FROM meta WHERE key = 'schema'");
        var boardBytes = File.ReadAllBytes(sourceDatabase);
        ExportFleetPlan plan = BackupArchivePlan.Create(
            [new BackupArchiveEntry(FleetBackupFormat.BoardSnapshotPath, boardBytes)],
            includesConfig: false,
            warnings: []);
        new ZipBackupArchive().Write(archive, plan);
        var targetRoot = Path.Combine(temp.Root, "target");
        Directory.CreateDirectory(targetRoot);

        // Act
        ImportFleetResult result = ExecuteImport(archive, targetRoot);

        // Assert
        Assert.Equal(FleetBackupFormat.Schema, result.Schema);
        FleetBoard imported = TestBoards.Open(targetRoot);
        FleetTask importedTask = Assert.Single(imported.ListTasks(), item => item.Id == task.Id);
        Assert.Equal("Legacy task", importedTask.Title);
        Assert.Equal(TaskStatus.Ready, importedTask.Status);
        Assert.Null(importedTask.Owner);
        Assert.Null(importedTask.OwnerSession);
        Assert.Null(importedTask.LeaseUntil);
        Assert.Null(importedTask.Worktree);
        Assert.Equal($"fleet/{task.Id}", importedTask.Branch);
        Assert.Equal(3, importedTask.Attempts);
        FleetTask detail = imported.GetTask(task.Id, includeReviews: true, includeAttachments: true);
        ReviewRecord review = Assert.Single(detail.Reviews!);
        Assert.Equal("legacy review", review.Summary);
        Assert.Null(review.Session);
        VerificationRecord verification = Assert.Single(detail.Verifications!);
        Assert.Equal("legacy evidence", verification.Evidence);
        Assert.Null(verification.Session);
        using var connection = new SqliteConnection($"Data Source={FleetRoot.BoardPath(targetRoot)};Mode=ReadOnly;Pooling=False");
        connection.Open();
        Assert.Equal("1", Scalar(connection, "SELECT value FROM meta WHERE key = 'schema'"));
        Assert.Equal(
            1L,
            (long)Scalar(connection, "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'attachments'")!);
        Assert.True((long)Scalar(connection, "SELECT COUNT(*) FROM events")! > 0);
    }

    // Test kind: true external-boundary integration test.
    [Theory]
    [InlineData("tampered", "backup_checksum_mismatch")]
    [InlineData("missing", "invalid_backup_entry")]
    [InlineData("traversal", "invalid_backup_entry")]
    [InlineData("absolute", "invalid_backup_entry")]
    [InlineData("symlink", "invalid_backup_entry")]
    [InlineData("duplicate", "invalid_backup_entry")]
    [InlineData("unexpected", "invalid_backup_entry")]
    [InlineData("unsupported-schema", "unsupported_backup_schema")]
    [InlineData("partial", "backup_read_failed")]
    public void RejectedArchivesLeaveNoPartialTargetState(string caseName, string expectedCode)
    {
        // Arrange
        using var temp = new TempDirectory();
        var archive = CreateRejectedArchive(temp, caseName);
        var targetRoot = Path.Combine(temp.Root, "target");
        Directory.CreateDirectory(targetRoot);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => ExecuteImport(archive, targetRoot));

        // Assert
        Assert.Equal(expectedCode, error.Code);
        var lockPath = FleetRoot.BackupLockPath(
            targetRoot,
            Path.Combine(Path.GetDirectoryName(targetRoot)!, "backup-locks"));
        Assert.True(File.Exists(lockPath));
        Assert.False(lockPath.StartsWith(targetRoot, StringComparison.Ordinal));
        Assert.False(File.Exists(FleetRoot.BoardPath(targetRoot)));
        Assert.False(Directory.Exists(Path.Combine(targetRoot, FleetRoot.FleetDir, AttachmentRules.DirectoryName)));
        Assert.False(Directory.Exists(FleetRoot.BackupStagingPath(targetRoot)));
        Assert.False(File.Exists(Path.Combine(FleetRoot.FleetDirPath(targetRoot), "backup.lock")));
        Assert.False(Directory.Exists(FleetRoot.FleetDirPath(targetRoot)));
        Assert.Empty(Directory.EnumerateFileSystemEntries(targetRoot, "*", SearchOption.AllDirectories));
    }

    // Test kind: true external-boundary integration test.
    [Fact]
    public void ImportRejectsAFutureBoardSchemaWithoutTouchingTheTarget()
    {
        // Arrange
        using var temp = new TempDirectory();
        var validArchive = CreateValidArchive(temp.Root);
        List<(string Name, byte[] Content, int Attributes)> entries = ReadArchiveEntries(validArchive);
        var boardBytes = entries.Single(entry => entry.Name == FleetBackupFormat.BoardSnapshotPath).Content;
        var database = Path.Combine(temp.Root, "future.sqlite3");
        File.WriteAllBytes(database, boardBytes);
        ExecuteSql(
            database,
            "INSERT INTO meta (key, value) VALUES ('schema', '999') ON CONFLICT(key) DO UPDATE SET value = excluded.value");
        BackupArchiveEntry[] rebuilt = entries
            .Where(entry => entry.Name != FleetBackupFormat.ManifestPath)
            .Select(entry => entry.Name == FleetBackupFormat.BoardSnapshotPath
                ? new BackupArchiveEntry(entry.Name, File.ReadAllBytes(database))
                : new BackupArchiveEntry(entry.Name, entry.Content))
            .ToArray();
        var archive = Path.Combine(temp.Root, "future.zip");
        new ZipBackupArchive().Write(
            archive,
            BackupArchivePlan.Create(rebuilt, includesConfig: false, warnings: []));
        var targetRoot = Path.Combine(temp.Root, "target");
        Directory.CreateDirectory(targetRoot);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => ExecuteImport(archive, targetRoot));

        // Assert
        Assert.Equal("unsupported_board_schema", error.Code);
        Assert.False(File.Exists(FleetRoot.BoardPath(targetRoot)));
        Assert.False(Directory.Exists(Path.Combine(targetRoot, FleetRoot.FleetDir, AttachmentRules.DirectoryName)));
        Assert.False(File.Exists(Path.Combine(FleetRoot.FleetDirPath(targetRoot), "backup.lock")));
        Assert.False(Directory.Exists(FleetRoot.FleetDirPath(targetRoot)));
    }

    // Test kind: true external-boundary integration test.
    [Theory]
    [InlineData("board")]
    [InlineData("rules")]
    [InlineData("postmortems")]
    [InlineData("attachments")]
    [InlineData("config")]
    public void ExistingTargetIsRefusedWithoutChangingItsBytes(string fixture)
    {
        // Arrange
        using var temp = new TempDirectory();
        var archive = CreateValidArchive(temp.Root);
        var targetRoot = Path.Combine(temp.Root, "target");
        Directory.CreateDirectory(targetRoot);
        switch (fixture)
        {
            case "board":
                WriteFile(targetRoot, ".fleet/board.sqlite3", "existing board");
                break;
            case "rules":
                WriteFile(targetRoot, ".fleet/rules.json", "existing rules");
                break;
            case "postmortems":
                WriteFile(targetRoot, ".fleet/postmortems.json", "existing postmortems");
                break;
            case "attachments":
                WriteFile(targetRoot, ".fleet/attachments/T-0001/A-1", "existing attachment");
                break;
            case "config":
                WriteFile(targetRoot, ".fleet/config.json", "{}");
                break;
        }

        var before = HashTree(targetRoot);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => ExecuteImport(archive, targetRoot));

        // Assert
        Assert.Equal("target_not_empty", error.Code);
        Assert.Equal(before, HashTree(targetRoot));
        Assert.False(File.Exists(Path.Combine(FleetRoot.FleetDirPath(targetRoot), "backup.lock")));
        Assert.False(Directory.Exists(FleetRoot.BackupStagingPath(targetRoot)));
    }

    // Test kind: true external-boundary integration test.
    [Fact]
    public void ImportRejectsAMismatchedStagedAttachmentRowWithoutTouchingTheTarget()
    {
        // Arrange
        using var temp = new TempDirectory();
        var sourceRoot = Path.Combine(temp.Root, "source");
        Directory.CreateDirectory(sourceRoot);
        FleetBoard board = CreateBoard(sourceRoot);
        FleetTask task = board.AddTask(new AddTaskRequest { Title = "Attachment task" });
        _ = board.AddAttachment(new AddAttachmentRequest
        {
            TaskId = task.Id,
            FileName = "note.txt",
            MediaType = "text/plain",
            Content = "attachment bytes"u8.ToArray(),
        });
        var exportArchive = Path.Combine(temp.Root, "export.zip");
        ClearBoardPool(FleetRoot.BoardPath(sourceRoot));
        _ = FleetBackupExport.Execute(
            exportArchive,
            new ExportFleetQuery { Root = sourceRoot },
            CreateHandler(),
            new ZipBackupArchive());
        List<(string Name, byte[] Content, int Attributes)> entries = ReadArchiveEntries(exportArchive);
        var boardBytes = entries.Single(entry => entry.Name == FleetBackupFormat.BoardSnapshotPath).Content;
        var database = Path.Combine(temp.Root, "tampered.sqlite3");
        File.WriteAllBytes(database, boardBytes);
        ExecuteSql(database, "UPDATE attachments SET storage_path = '.fleet/attachments/wrong/A-1'");
        BackupArchiveEntry[] rebuilt = entries
            .Where(entry => entry.Name != FleetBackupFormat.ManifestPath)
            .Select(entry => entry.Name == FleetBackupFormat.BoardSnapshotPath
                ? new BackupArchiveEntry(entry.Name, File.ReadAllBytes(database))
                : new BackupArchiveEntry(entry.Name, entry.Content))
            .ToArray();
        var archive = Path.Combine(temp.Root, "tampered.zip");
        new ZipBackupArchive().Write(
            archive,
            BackupArchivePlan.Create(rebuilt, includesConfig: false, warnings: []));
        var targetRoot = Path.Combine(temp.Root, "target");
        Directory.CreateDirectory(targetRoot);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => ExecuteImport(archive, targetRoot));

        // Assert
        Assert.Equal("invalid_backup_attachment", error.Code);
        Assert.False(File.Exists(FleetRoot.BoardPath(targetRoot)));
        Assert.False(Directory.Exists(Path.Combine(targetRoot, FleetRoot.FleetDir, AttachmentRules.DirectoryName)));
        Assert.False(File.Exists(Path.Combine(FleetRoot.FleetDirPath(targetRoot), "backup.lock")));
        Assert.False(Directory.Exists(FleetRoot.FleetDirPath(targetRoot)));
    }

    // Test kind: true external-boundary integration test.
    [Fact]
    public void ImportRejectsAConcurrentImportWhileTheBackupLockIsHeld()
    {
        // Arrange
        using var temp = new TempDirectory();
        var archive = CreateValidArchive(temp.Root);
        var targetRoot = Path.Combine(temp.Root, "target");
        Directory.CreateDirectory(targetRoot);
        var lockDirectory = Path.Combine(temp.Root, "backup-locks");
        var lockPort = new FileBackupLock(TestFiles.FileSystem, lockDirectory);
        using IDisposable held = lockPort.Acquire(targetRoot);
        var lockPath = FleetRoot.BackupLockPath(targetRoot, lockDirectory);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => ExecuteImport(archive, targetRoot, lockDirectory));

        // Assert
        Assert.Equal("backup_locked", error.Code);
        Assert.True(File.Exists(lockPath));
        Assert.False(lockPath.StartsWith(targetRoot, StringComparison.Ordinal));
        Assert.False(Directory.Exists(FleetRoot.FleetDirPath(targetRoot)));
        Assert.False(Directory.Exists(FleetRoot.BackupStagingPath(targetRoot)));
        Assert.Empty(Directory.EnumerateFileSystemEntries(targetRoot));
    }

    // Test kind: true external-boundary integration test at the engine composition root.
    [Fact]
    public void ImportPortWiresTheInjectedFileSystemThroughEveryBackupAdapter()
    {
        // Arrange
        using var temp = new TempDirectory();
        var archive = CreateValidArchive(temp.Root);
        var targetRoot = Path.Combine(temp.Root, "target");
        Directory.CreateDirectory(targetRoot);
        var files = new RecordingFileSystem();
        var stagingBoard = Path.Combine(
            FleetRoot.BackupStagingPath(targetRoot),
            FleetBackupFormat.BoardSnapshotPath);
        IEngineImportPort port = OcFleet.Engine.FleetEngineFactory.CreateImportPort(targetRoot, files);

        // Act
        _ = port.Import(archive);

        // Assert
        Assert.Contains($"write-bytes:{stagingBoard}", files.Calls);
        Assert.Contains($"exists:{stagingBoard}", files.Calls);
        Assert.Contains(
            files.Calls,
            call => call.StartsWith("move-new:", StringComparison.Ordinal)
                    && call.EndsWith($"->{FleetRoot.BoardPath(targetRoot)}", StringComparison.Ordinal));
        Assert.Contains(files.Calls, call => call.StartsWith("lock:", StringComparison.Ordinal));
        Assert.True(File.Exists(FleetRoot.BoardPath(targetRoot)));
    }

    // Test kind: true external-boundary integration test.
    [Fact]
    public void ReplaceRestoreThroughEngineSwapsDurableStateAndPreservesLocalFiles()
    {
        // Arrange
        using var temp = new TempDirectory();
        var sourceRoot = Path.Combine(temp.Root, "source");
        Directory.CreateDirectory(sourceRoot);
        FleetBoard sourceBoard = CreateBoard(sourceRoot);
        FleetTask sourceTask = sourceBoard.AddTask(new AddTaskRequest
        {
            Title = "Replacement task",
            Acceptance = "replaced",
            Ready = true,
        });
        FleetAttachment sourceAttachment = sourceBoard.AddAttachment(new AddAttachmentRequest
        {
            TaskId = sourceTask.Id,
            FileName = "new.txt",
            MediaType = "text/plain",
            Content = "new attachment"u8.ToArray(),
        });
        _ = new FleetRules(sourceRoot, TestClocks.Real(), TestFiles.FileSystem)
            .Add("Replacement rule", "Replacement rule text.");
        var archive = Path.Combine(temp.Root, "replace.zip");
        ClearBoardPool(FleetRoot.BoardPath(sourceRoot));
        _ = FleetBackupExport.Execute(
            archive,
            new ExportFleetQuery { Root = sourceRoot },
            CreateHandler(),
            new ZipBackupArchive());

        var targetRoot = Path.Combine(temp.Root, "target");
        Directory.CreateDirectory(targetRoot);
        FleetBoard targetBoard = CreateBoard(targetRoot);
        FleetTask oldTask = targetBoard.AddTask(new AddTaskRequest
        {
            Title = "Old task",
            Acceptance = "old",
            Ready = true,
        });
        FleetAttachment oldAttachment = targetBoard.AddAttachment(new AddAttachmentRequest
        {
            TaskId = oldTask.Id,
            FileName = "old.txt",
            MediaType = "text/plain",
            Content = "old attachment"u8.ToArray(),
        });
        _ = new FleetRules(targetRoot, TestClocks.Real(), TestFiles.FileSystem)
            .Add("Old rule", "Old rule text.");
        WriteFile(targetRoot, ".fleet/RULES.md", "old rules markdown");
        WriteFile(targetRoot, ".fleet/config.json", """{"local":true}""");
        WriteFile(targetRoot, ".fleet/sync/config.json", """{"sync":"local"}""");
        WriteFile(targetRoot, ".fleet/loop/state.json", """{"paused":true}""");
        using EngineHost host = OcFleet.Engine.Composition.CreateHost();
        IEngine engine = host.Factory.Create(targetRoot);
        using var parameters = JsonDocument.Parse(JsonSerializer.Serialize(new { archive, replace = true }));

        // Act
        var result = JsonElement.Parse(JsonSerializer.Serialize(
            engine.Dispatch("import", parameters.RootElement),
            FleetJson.Options));

        // Assert
        Assert.Equal(archive, result.GetProperty("archive").GetString());
        Assert.Equal(FleetBackupFormat.Schema, result.GetProperty("schema").GetInt32());
        FleetBoard restored = TestBoards.Open(targetRoot);
        Assert.Contains(restored.ListTasks(), task => task.Id == sourceTask.Id && task.Title == "Replacement task");
        Assert.DoesNotContain(restored.ListTasks(), task => task.Title == "Old task");
        Assert.Equal("Replacement rule", Assert.Single(new FleetRules(targetRoot, TestClocks.Real(), TestFiles.FileSystem).List()).Title);
        Assert.Contains("Replacement rule", File.ReadAllText(FleetRoot.RulesMarkdownPath(targetRoot)), StringComparison.Ordinal);
        Assert.Equal("""{"local":true}""", File.ReadAllText(FleetRoot.ConfigPath(targetRoot)));
        Assert.Equal("""{"sync":"local"}""", File.ReadAllText(FleetRoot.SyncConfigPath(targetRoot)));
        Assert.Equal("""{"paused":true}""", File.ReadAllText(FleetRoot.LoopStatePath(targetRoot)));
        Assert.False(File.Exists(Path.Combine(targetRoot, AttachmentRules.StoragePath(oldTask.Id, oldAttachment.Id))));
        Assert.Equal(
            "new attachment"u8.ToArray(),
            File.ReadAllBytes(Path.Combine(targetRoot, AttachmentRules.StoragePath(sourceTask.Id, sourceAttachment.Id))));
        using (var connection = new SqliteConnection($"Data Source={FleetRoot.BoardPath(targetRoot)};Mode=ReadOnly;Pooling=False"))
        {
            connection.Open();
            Assert.Equal(
                AttachmentRules.StoragePath(sourceTask.Id, sourceAttachment.Id),
                Scalar(connection, "SELECT storage_path FROM attachments WHERE id = $id", ("$id", sourceAttachment.Id)));
        }

        Assert.False(File.Exists(FleetRoot.BackupRestoreJournalPath(targetRoot)));
        Assert.False(Directory.Exists(FleetRoot.BackupRollbackPath(targetRoot)));
        Assert.False(Directory.Exists(FleetRoot.BackupRestoreDirectory(targetRoot)));
        Assert.False(Directory.Exists(FleetRoot.BackupStagingPath(targetRoot)));
    }

    // Test kind: true external-boundary integration test.
    [Fact]
    public void ReplaceRestoreReplacesConfigAndSyncWhenTheArchiveIncludesThem()
    {
        // Arrange
        using var temp = new TempDirectory();
        var sourceRoot = Path.Combine(temp.Root, "source");
        Directory.CreateDirectory(sourceRoot);
        _ = CreateBoard(sourceRoot);
        WriteFile(sourceRoot, ".fleet/config.json", """{"source":true}""");
        WriteFile(sourceRoot, ".fleet/sync/config.json", """{"sync":"source"}""");
        var archive = Path.Combine(temp.Root, "with-config.zip");
        ClearBoardPool(FleetRoot.BoardPath(sourceRoot));
        _ = FleetBackupExport.Execute(
            archive,
            new ExportFleetQuery { Root = sourceRoot, IncludeConfig = true },
            CreateHandler(),
            new ZipBackupArchive());

        var targetRoot = Path.Combine(temp.Root, "target");
        Directory.CreateDirectory(targetRoot);
        _ = CreateBoard(targetRoot);
        WriteFile(targetRoot, ".fleet/config.json", """{"target":true}""");
        WriteFile(targetRoot, ".fleet/sync/config.json", """{"sync":"target"}""");
        IEngineImportPort port = OcFleet.Engine.FleetEngineFactory.CreateImportPort(targetRoot, TestFiles.FileSystem);

        // Act
        ImportFleetResult result = port.Import(archive, replace: true);

        // Assert
        Assert.True(result.IncludesConfig);
        Assert.Equal([FleetBackupFormat.ConfigWarning], result.Warnings);
        Assert.Equal("""{"source":true}""", File.ReadAllText(FleetRoot.ConfigPath(targetRoot)));
        Assert.Equal("""{"sync":"source"}""", File.ReadAllText(FleetRoot.SyncConfigPath(targetRoot)));
    }

    // Test kind: true external-boundary integration test.
    [Fact]
    public void ConcurrentReplaceRestoreIsRejectedWithBackupLocked()
    {
        // Arrange
        using var temp = new TempDirectory();
        var archive = CreateValidArchive(temp.Root);
        var targetRoot = Path.Combine(temp.Root, "target");
        Directory.CreateDirectory(targetRoot);
        _ = CreateBoard(targetRoot);
        WriteFile(targetRoot, ".fleet/rules.json", "old rules");
        ClearBoardPool(FleetRoot.BoardPath(targetRoot));
        var before = HashTree(targetRoot);
        IFleetFileSystem files = TestFiles.FileSystem;
        using IDisposable held = new FileBackupLock(files).Acquire(targetRoot);
        IEngineImportPort port = OcFleet.Engine.FleetEngineFactory.CreateImportPort(targetRoot, files);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => port.Import(archive, replace: true));

        // Assert
        Assert.Equal("backup_locked", error.Code);
        Assert.Equal(before, HashTree(targetRoot));
        Assert.False(Directory.Exists(FleetRoot.BackupStagingPath(targetRoot)));
    }

    // Test kind: true external-boundary integration test.
    [Fact]
    public void ConcurrentExportIsRejectedWithBackupLocked()
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = Path.Combine(temp.Root, "target");
        Directory.CreateDirectory(root);
        var archive = Path.Combine(temp.Root, "blocked.zip");
        IFleetFileSystem files = TestFiles.FileSystem;
        using IDisposable held = new FileBackupLock(files).Acquire(root);
        IEngineBackupPort port = OcFleet.Engine.FleetEngineFactory.CreateBackupPort(root, files);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => port.Export(archive, includeConfig: false));

        // Assert
        Assert.Equal("backup_locked", error.Code);
        Assert.False(File.Exists(archive));
    }

    // Test kind: true external-boundary integration failure-injection test.
    [Fact]
    public void ReplaceRestoreSwapFailureRollsBackBothDatabaseAndAttachments()
    {
        // Arrange
        using var temp = new TempDirectory();
        var archive = CreateReplaceArchiveWithAttachment(temp.Root);
        var targetRoot = Path.Combine(temp.Root, "target");
        Directory.CreateDirectory(targetRoot);
        FleetBoard targetBoard = CreateBoard(targetRoot);
        FleetTask oldTask = targetBoard.AddTask(new AddTaskRequest { Title = "Old board task", Acceptance = "old", Ready = true });
        FleetAttachment oldAttachment = targetBoard.AddAttachment(new AddAttachmentRequest
        {
            TaskId = oldTask.Id,
            FileName = "old.txt",
            MediaType = "text/plain",
            Content = "old attachment"u8.ToArray(),
        });
        WriteFile(targetRoot, ".fleet/config.json", """{"local":true}""");
        ClearBoardPool(FleetRoot.BoardPath(targetRoot));
        var oldBoardBytes = File.ReadAllBytes(FleetRoot.BoardPath(targetRoot));
        var oldAttachmentPath = Path.Combine(targetRoot, AttachmentRules.StoragePath(oldTask.Id, oldAttachment.Id));
        var oldAttachmentBytes = File.ReadAllBytes(oldAttachmentPath);
        var restoreDirectory = Path.Combine(temp.Root, "restore");
        var rulesPath = FleetRoot.RulesPath(targetRoot);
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
        var validator = new SqliteBackupStagedBoardValidator(files);
        var store = new FileBackupRestoreJournalStore(files, restoreDirectory, false);
        var target = new SqliteBoardReplaceTarget(files, store, validator, restoreDirectory, false, BoardPool, new SqliteBackupStagedBoardMigrator());
        var handler = new RestoreFleetHandler(
            new ZipBackupArchiveReader(files),
            new BackupArchiveValidator(),
            validator,
            target,
            new FileBackupLock(files));

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => FleetBackupRestore.Execute(archive, new RestoreFleetQuery { Root = targetRoot, Replace = true }, handler));

        // Assert
        Assert.Equal("restore_failed", error.Code);
        Assert.Equal(oldBoardBytes, File.ReadAllBytes(FleetRoot.BoardPath(targetRoot)));
        Assert.Equal(oldAttachmentBytes, File.ReadAllBytes(oldAttachmentPath));
        FleetBoard restored = TestBoards.Open(targetRoot);
        Assert.Equal("Old board task", restored.GetTask(oldTask.Id).Title);
        Assert.Equal("old attachment"u8.ToArray(), restored.OpenAttachment(oldTask.Id, oldAttachment.Id));
        Assert.Equal("""{"local":true}""", File.ReadAllText(FleetRoot.ConfigPath(targetRoot)));
        Assert.False(File.Exists(FleetRoot.BackupRestoreJournalPath(targetRoot, restoreDirectory, false)));
        Assert.False(Directory.Exists(FleetRoot.BackupRollbackPath(targetRoot, restoreDirectory, false)));
        Assert.False(Directory.Exists(FleetRoot.BackupStagingPath(targetRoot)));
    }

    // Test kind: true external-boundary integration failure-injection test.
    [Fact]
    public void ReplaceRestorePostVerifyFailureRollsBackDatabaseAndAttachments()
    {
        // Arrange
        using var temp = new TempDirectory();
        var archive = CreateReplaceArchiveWithAttachment(temp.Root);
        var targetRoot = Path.Combine(temp.Root, "target");
        Directory.CreateDirectory(targetRoot);
        FleetBoard targetBoard = CreateBoard(targetRoot);
        FleetTask oldTask = targetBoard.AddTask(new AddTaskRequest { Title = "Old board task", Acceptance = "old", Ready = true });
        FleetAttachment oldAttachment = targetBoard.AddAttachment(new AddAttachmentRequest
        {
            TaskId = oldTask.Id,
            FileName = "old.txt",
            MediaType = "text/plain",
            Content = "old attachment"u8.ToArray(),
        });
        ClearBoardPool(FleetRoot.BoardPath(targetRoot));
        var oldBoardBytes = File.ReadAllBytes(FleetRoot.BoardPath(targetRoot));
        var oldAttachmentPath = Path.Combine(targetRoot, AttachmentRules.StoragePath(oldTask.Id, oldAttachment.Id));
        var oldAttachmentBytes = File.ReadAllBytes(oldAttachmentPath);
        var restoreDirectory = Path.Combine(temp.Root, "restore");
        IFleetFileSystem files = TestFiles.FileSystem;
        var validator = new ScriptedStagedBoardValidator
        {
            Failure = (call, _, _) => call == 2
                ? new FleetException("installed board failed verification", "invalid_backup_board")
                : null,
        };
        var store = new FileBackupRestoreJournalStore(files, restoreDirectory, false);
        var target = new SqliteBoardReplaceTarget(files, store, validator, restoreDirectory, false, BoardPool, new SqliteBackupStagedBoardMigrator());
        var handler = new RestoreFleetHandler(
            new ZipBackupArchiveReader(files),
            new BackupArchiveValidator(),
            validator,
            target,
            new FileBackupLock(files));

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => FleetBackupRestore.Execute(archive, new RestoreFleetQuery { Root = targetRoot, Replace = true }, handler));

        // Assert
        Assert.Equal("restore_failed", error.Code);
        Assert.Equal(oldBoardBytes, File.ReadAllBytes(FleetRoot.BoardPath(targetRoot)));
        Assert.Equal(oldAttachmentBytes, File.ReadAllBytes(oldAttachmentPath));
        FleetBoard restored = TestBoards.Open(targetRoot);
        Assert.Equal("Old board task", restored.GetTask(oldTask.Id).Title);
        Assert.Equal("old attachment"u8.ToArray(), restored.OpenAttachment(oldTask.Id, oldAttachment.Id));
        Assert.False(File.Exists(FleetRoot.BackupRestoreJournalPath(targetRoot, restoreDirectory, false)));
        Assert.False(Directory.Exists(FleetRoot.BackupRollbackPath(targetRoot, restoreDirectory, false)));
        Assert.False(Directory.Exists(FleetRoot.BackupStagingPath(targetRoot)));
    }

    // Test kind: true external-boundary integration test.
    [Fact]
    public void ReplaceRestoreSucceedsWhenDirectoryRenamesFailAcrossVolumes()
    {
        // Arrange
        using var temp = new TempDirectory();
        var archive = CreateReplaceArchiveWithAttachment(temp.Root);
        var targetRoot = Path.Combine(temp.Root, "target");
        Directory.CreateDirectory(targetRoot);
        FleetBoard targetBoard = CreateBoard(targetRoot);
        FleetTask oldTask = targetBoard.AddTask(new AddTaskRequest { Title = "Old board task", Acceptance = "old", Ready = true });
        FleetAttachment oldAttachment = targetBoard.AddAttachment(new AddAttachmentRequest
        {
            TaskId = oldTask.Id,
            FileName = "old.txt",
            MediaType = "text/plain",
            Content = "old attachment"u8.ToArray(),
        });
        WriteFile(targetRoot, ".fleet/config.json", """{"local":true}""");
        ClearBoardPool(FleetRoot.BoardPath(targetRoot));
        var oldAttachmentPath = Path.Combine(targetRoot, AttachmentRules.StoragePath(oldTask.Id, oldAttachment.Id));
        var restoreDirectory = Path.Combine(temp.Root, "restore");
        var files = new SystemFleetFileSystem(
            static (_, _) => throw new IOException("cross-device link"));
        var validator = new SqliteBackupStagedBoardValidator(files);
        var store = new FileBackupRestoreJournalStore(files, restoreDirectory, false);
        var target = new SqliteBoardReplaceTarget(files, store, validator, restoreDirectory, false, BoardPool, new SqliteBackupStagedBoardMigrator());
        var handler = new RestoreFleetHandler(
            new ZipBackupArchiveReader(files),
            new BackupArchiveValidator(),
            validator,
            target,
            new FileBackupLock(files));

        // Act
        ImportFleetResult result = FleetBackupRestore.Execute(
            archive,
            new RestoreFleetQuery { Root = targetRoot, Replace = true },
            handler);

        // Assert
        Assert.Equal(archive, result.Archive);
        FleetBoard restored = TestBoards.Open(targetRoot);
        FleetTask replacement = Assert.Single(restored.ListTasks(), task => task.Title == "Replacement board task");
        Assert.DoesNotContain(restored.ListTasks(), task => task.Title == "Old board task");
        Assert.Equal("Replacement board task", restored.GetTask(replacement.Id).Title);
        var installedAttachments = Directory.GetFiles(
            Path.Combine(targetRoot, FleetRoot.FleetDir, AttachmentRules.DirectoryName),
            "*",
            SearchOption.AllDirectories);
        var installedAttachment = Assert.Single(installedAttachments);
        Assert.Equal("new attachment"u8.ToArray(), File.ReadAllBytes(installedAttachment));
        Assert.False(File.Exists(oldAttachmentPath));
        Assert.Equal("""{"local":true}""", File.ReadAllText(FleetRoot.ConfigPath(targetRoot)));
        Assert.False(File.Exists(FleetRoot.BackupRestoreJournalPath(targetRoot, restoreDirectory, false)));
        Assert.False(Directory.Exists(FleetRoot.BackupRollbackPath(targetRoot, restoreDirectory, false)));
        Assert.False(Directory.Exists(FleetRoot.BackupStagingPath(targetRoot)));
    }

    // Test kind: true external-boundary integration failure-injection test.
    [Fact]
    public void ReplaceRestoreRollbackWorksWhenDirectoryRenamesFailAcrossVolumes()
    {
        // Arrange
        using var temp = new TempDirectory();
        var archive = CreateReplaceArchiveWithAttachment(temp.Root);
        var targetRoot = Path.Combine(temp.Root, "target");
        Directory.CreateDirectory(targetRoot);
        FleetBoard targetBoard = CreateBoard(targetRoot);
        FleetTask oldTask = targetBoard.AddTask(new AddTaskRequest { Title = "Old board task", Acceptance = "old", Ready = true });
        FleetAttachment oldAttachment = targetBoard.AddAttachment(new AddAttachmentRequest
        {
            TaskId = oldTask.Id,
            FileName = "old.txt",
            MediaType = "text/plain",
            Content = "old attachment"u8.ToArray(),
        });
        WriteFile(targetRoot, ".fleet/config.json", """{"local":true}""");
        ClearBoardPool(FleetRoot.BoardPath(targetRoot));
        var oldBoardBytes = File.ReadAllBytes(FleetRoot.BoardPath(targetRoot));
        var oldAttachmentPath = Path.Combine(targetRoot, AttachmentRules.StoragePath(oldTask.Id, oldAttachment.Id));
        var oldAttachmentBytes = File.ReadAllBytes(oldAttachmentPath);
        var restoreDirectory = Path.Combine(temp.Root, "restore");
        var files = new SystemFleetFileSystem(
            static (_, _) => throw new IOException("cross-device link"));
        var validator = new ScriptedStagedBoardValidator
        {
            Failure = (call, _, _) => call == 2
                ? new FleetException("installed board failed verification", "invalid_backup_board")
                : null,
        };
        var store = new FileBackupRestoreJournalStore(files, restoreDirectory, false);
        var target = new SqliteBoardReplaceTarget(files, store, validator, restoreDirectory, false, BoardPool, new SqliteBackupStagedBoardMigrator());
        var handler = new RestoreFleetHandler(
            new ZipBackupArchiveReader(files),
            new BackupArchiveValidator(),
            validator,
            target,
            new FileBackupLock(files));

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => FleetBackupRestore.Execute(
                archive,
                new RestoreFleetQuery { Root = targetRoot, Replace = true },
                handler));

        // Assert
        Assert.Equal("restore_failed", error.Code);
        Assert.Equal(oldBoardBytes, File.ReadAllBytes(FleetRoot.BoardPath(targetRoot)));
        Assert.Equal(oldAttachmentBytes, File.ReadAllBytes(oldAttachmentPath));
        FleetBoard restored = TestBoards.Open(targetRoot);
        Assert.Equal("Old board task", restored.GetTask(oldTask.Id).Title);
        Assert.Equal("old attachment"u8.ToArray(), restored.OpenAttachment(oldTask.Id, oldAttachment.Id));
        Assert.Equal("""{"local":true}""", File.ReadAllText(FleetRoot.ConfigPath(targetRoot)));
        Assert.False(File.Exists(FleetRoot.BackupRestoreJournalPath(targetRoot, restoreDirectory, false)));
        Assert.False(Directory.Exists(FleetRoot.BackupRollbackPath(targetRoot, restoreDirectory, false)));
        Assert.False(Directory.Exists(FleetRoot.BackupStagingPath(targetRoot)));
    }

    // Test kind: true external-boundary integration test.
    [Fact]
    public void PlainImportRecoversInterruptedReplaceUnderTheLockThenRefusesNonEmptyTarget()
    {
        // Arrange
        using var temp = new TempDirectory();
        var targetRoot = Path.Combine(temp.Root, "target");
        var newRoot = Path.Combine(temp.Root, "new");
        Directory.CreateDirectory(targetRoot);
        Directory.CreateDirectory(newRoot);
        FleetBoard targetBoard = CreateBoard(targetRoot);
        FleetTask oldTask = targetBoard.AddTask(new AddTaskRequest { Title = "Old board task", Acceptance = "old", Ready = true });
        FleetAttachment oldAttachment = targetBoard.AddAttachment(new AddAttachmentRequest
        {
            TaskId = oldTask.Id,
            FileName = "old.txt",
            MediaType = "text/plain",
            Content = "old attachment"u8.ToArray(),
        });
        _ = new FleetRules(targetRoot, TestClocks.Real(), TestFiles.FileSystem).Add("Old rule", "Old rule text.");
        WriteFile(targetRoot, ".fleet/config.json", """{"local":true}""");

        FleetBoard newBoard = CreateBoard(newRoot);
        FleetTask newTask = newBoard.AddTask(new AddTaskRequest { Title = "New board task", Acceptance = "new", Ready = true });
        FleetAttachment newAttachment = newBoard.AddAttachment(new AddAttachmentRequest
        {
            TaskId = newTask.Id,
            FileName = "new.txt",
            MediaType = "text/plain",
            Content = "new attachment"u8.ToArray(),
        });
        _ = new FleetRules(newRoot, TestClocks.Real(), TestFiles.FileSystem).Add("New rule", "New rule text.");

        ClearBoardPool(FleetRoot.BoardPath(targetRoot));
        var oldBoardBytes = File.ReadAllBytes(FleetRoot.BoardPath(targetRoot));
        var oldAttachmentPath = Path.Combine(targetRoot, AttachmentRules.StoragePath(oldTask.Id, oldAttachment.Id));
        var oldAttachmentBytes = File.ReadAllBytes(oldAttachmentPath);
        var oldRules = File.ReadAllBytes(FleetRoot.RulesPath(targetRoot));
        var restoreDirectory = Path.Combine(temp.Root, "restore");
        var rollbackPath = FleetRoot.BackupRollbackPath(targetRoot, restoreDirectory, false);
        Directory.CreateDirectory(rollbackPath);
        File.Move(FleetRoot.BoardPath(targetRoot), Path.Combine(rollbackPath, FleetBackupFormat.BoardSnapshotPath));
        Directory.Move(
            Path.Combine(FleetRoot.FleetDirPath(targetRoot), AttachmentRules.DirectoryName),
            Path.Combine(rollbackPath, AttachmentRules.DirectoryName));
        File.Move(FleetRoot.RulesPath(targetRoot), Path.Combine(rollbackPath, FleetRoot.RulesName));
        ClearBoardPool(FleetRoot.BoardPath(newRoot));
        File.Copy(FleetRoot.BoardPath(newRoot), FleetRoot.BoardPath(targetRoot));
        CopyDirectory(
            Path.Combine(FleetRoot.FleetDirPath(newRoot), AttachmentRules.DirectoryName),
            Path.Combine(FleetRoot.FleetDirPath(targetRoot), AttachmentRules.DirectoryName));
        File.Copy(FleetRoot.RulesPath(newRoot), FleetRoot.RulesPath(targetRoot));
        IFleetFileSystem files = TestFiles.FileSystem;
        var store = new FileBackupRestoreJournalStore(files, restoreDirectory, false);
        store.Write(targetRoot, new BackupRestoreJournal
        {
            Phase = RestorePhase.Installed,
            Paths = ["attachments", "board.sqlite3", "rules.json"],
        });
        var archive = CreateReplaceArchiveWithAttachment(temp.Root);
        var validator = new SqliteBackupStagedBoardValidator(files);
        var replaceTarget = new SqliteBoardReplaceTarget(files, store, validator, restoreDirectory, false, BoardPool, new SqliteBackupStagedBoardMigrator());
        var importTarget = new SqliteBoardImportTarget(files, replaceTarget);
        var handler = new ImportFleetHandler(
            new ZipBackupArchiveReader(files),
            new BackupArchiveValidator(),
            validator,
            importTarget,
            new FileBackupLock(files, Path.Combine(temp.Root, "backup-locks")));

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => FleetBackupImport.Execute(archive, new ImportFleetQuery { Root = targetRoot }, handler));

        // Assert
        Assert.Equal("target_not_empty", error.Code);
        Assert.Equal(oldBoardBytes, File.ReadAllBytes(FleetRoot.BoardPath(targetRoot)));
        Assert.Equal(oldAttachmentBytes, File.ReadAllBytes(oldAttachmentPath));
        Assert.Equal(oldRules, File.ReadAllBytes(FleetRoot.RulesPath(targetRoot)));
        Assert.False(File.Exists(Path.Combine(targetRoot, AttachmentRules.StoragePath(newTask.Id, newAttachment.Id))));
        Assert.Equal("""{"local":true}""", File.ReadAllText(FleetRoot.ConfigPath(targetRoot)));
        Assert.False(File.Exists(FleetRoot.BackupRestoreJournalPath(targetRoot, restoreDirectory, false)));
        Assert.False(Directory.Exists(rollbackPath));
        Assert.False(Directory.Exists(FleetRoot.BackupStagingPath(targetRoot)));
    }

    // Test kind: true external-boundary integration test.
    [Fact]
    public void ExportRefusesWhileAnInterruptedRestoreJournalIsPending()
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = Path.Combine(temp.Root, "target");
        Directory.CreateDirectory(root);
        _ = CreateBoard(root);
        var archive = Path.Combine(temp.Root, "blocked.zip");
        IFleetFileSystem files = TestFiles.FileSystem;
        var store = new FileBackupRestoreJournalStore(files);
        store.Write(root, new BackupRestoreJournal
        {
            Phase = RestorePhase.Installed,
            Paths = ["board.sqlite3"],
        });
        IEngineBackupPort port = OcFleet.Engine.FleetEngineFactory.CreateBackupPort(root, files);

        FleetException error;
        try
        {
            // Act
            error = Assert.Throws<FleetException>(() => port.Export(archive, includeConfig: false));
        }
        finally
        {
            store.Delete(root);
        }

        // Assert
        Assert.Equal("restore_failed", error.Code);
        Assert.False(File.Exists(archive));
        Assert.True(File.Exists(FleetRoot.BoardPath(root)));
    }

    // Test kind: true external-boundary integration test.
    [Fact]
    public void InterruptedReplaceRestoreIsRecoveredAndStaleStagingIsCleaned()
    {
        // Arrange
        using var temp = new TempDirectory();
        var targetRoot = Path.Combine(temp.Root, "target");
        var newRoot = Path.Combine(temp.Root, "new");
        Directory.CreateDirectory(targetRoot);
        Directory.CreateDirectory(newRoot);
        FleetBoard targetBoard = CreateBoard(targetRoot);
        FleetTask oldTask = targetBoard.AddTask(new AddTaskRequest { Title = "Old board task", Acceptance = "old", Ready = true });
        FleetAttachment oldAttachment = targetBoard.AddAttachment(new AddAttachmentRequest
        {
            TaskId = oldTask.Id,
            FileName = "old.txt",
            MediaType = "text/plain",
            Content = "old attachment"u8.ToArray(),
        });
        _ = new FleetRules(targetRoot, TestClocks.Real(), TestFiles.FileSystem).Add("Old rule", "Old rule text.");
        WriteFile(targetRoot, ".fleet/config.json", """{"local":true}""");

        FleetBoard newBoard = CreateBoard(newRoot);
        FleetTask newTask = newBoard.AddTask(new AddTaskRequest { Title = "New board task", Acceptance = "new", Ready = true });
        FleetAttachment newAttachment = newBoard.AddAttachment(new AddAttachmentRequest
        {
            TaskId = newTask.Id,
            FileName = "new.txt",
            MediaType = "text/plain",
            Content = "new attachment"u8.ToArray(),
        });
        _ = new FleetRules(newRoot, TestClocks.Real(), TestFiles.FileSystem).Add("New rule", "New rule text.");

        ClearBoardPool(FleetRoot.BoardPath(targetRoot));
        var oldBoardBytes = File.ReadAllBytes(FleetRoot.BoardPath(targetRoot));
        var oldAttachmentPath = Path.Combine(targetRoot, AttachmentRules.StoragePath(oldTask.Id, oldAttachment.Id));
        var oldAttachmentBytes = File.ReadAllBytes(oldAttachmentPath);
        var oldRules = File.ReadAllBytes(FleetRoot.RulesPath(targetRoot));
        var restoreDirectory = Path.Combine(temp.Root, "restore");
        var rollbackPath = FleetRoot.BackupRollbackPath(targetRoot, restoreDirectory, false);
        Directory.CreateDirectory(rollbackPath);
        File.Move(FleetRoot.BoardPath(targetRoot), Path.Combine(rollbackPath, FleetBackupFormat.BoardSnapshotPath));
        Directory.Move(
            Path.Combine(FleetRoot.FleetDirPath(targetRoot), AttachmentRules.DirectoryName),
            Path.Combine(rollbackPath, AttachmentRules.DirectoryName));
        File.Move(FleetRoot.RulesPath(targetRoot), Path.Combine(rollbackPath, FleetRoot.RulesName));
        ClearBoardPool(FleetRoot.BoardPath(newRoot));
        File.Copy(FleetRoot.BoardPath(newRoot), FleetRoot.BoardPath(targetRoot));
        CopyDirectory(
            Path.Combine(FleetRoot.FleetDirPath(newRoot), AttachmentRules.DirectoryName),
            Path.Combine(FleetRoot.FleetDirPath(targetRoot), AttachmentRules.DirectoryName));
        File.Copy(FleetRoot.RulesPath(newRoot), FleetRoot.RulesPath(targetRoot));
        IFleetFileSystem files = TestFiles.FileSystem;
        var store = new FileBackupRestoreJournalStore(files, restoreDirectory, false);
        store.Write(targetRoot, new BackupRestoreJournal
        {
            Phase = RestorePhase.Installed,
            Paths = ["attachments", "board.sqlite3", "rules.json"],
        });
        var staging = FleetRoot.BackupStagingPath(targetRoot);
        Directory.CreateDirectory(staging);
        File.WriteAllText(Path.Combine(staging, "stale.txt"), "stale");
        var corruptArchive = Path.Combine(temp.Root, "corrupt.zip");
        File.WriteAllText(corruptArchive, "not a zip archive");
        var validator = new SqliteBackupStagedBoardValidator(files);
        var target = new SqliteBoardReplaceTarget(files, store, validator, restoreDirectory, false, BoardPool, new SqliteBackupStagedBoardMigrator());
        var handler = new RestoreFleetHandler(
            new ZipBackupArchiveReader(files),
            new BackupArchiveValidator(),
            validator,
            target,
            new FileBackupLock(files));

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => FleetBackupRestore.Execute(
                corruptArchive,
                new RestoreFleetQuery { Root = targetRoot, Replace = true },
                handler));

        // Assert
        Assert.Equal("backup_read_failed", error.Code);
        Assert.Equal(oldBoardBytes, File.ReadAllBytes(FleetRoot.BoardPath(targetRoot)));
        Assert.Equal(oldAttachmentBytes, File.ReadAllBytes(oldAttachmentPath));
        Assert.Equal(oldRules, File.ReadAllBytes(FleetRoot.RulesPath(targetRoot)));
        Assert.False(File.Exists(Path.Combine(targetRoot, AttachmentRules.StoragePath(newTask.Id, newAttachment.Id))));
        Assert.Equal("""{"local":true}""", File.ReadAllText(FleetRoot.ConfigPath(targetRoot)));
        Assert.False(File.Exists(FleetRoot.BackupRestoreJournalPath(targetRoot, restoreDirectory, false)));
        Assert.False(Directory.Exists(rollbackPath));
        Assert.False(Directory.Exists(staging));
    }

    private static ImportFleetResult ExecuteImport(string archive, string root, string? lockDirectory = null)
    {
        var resolvedLockDirectory = lockDirectory
                                   ?? Path.Combine(Path.GetDirectoryName(root)!, "backup-locks");
        IFleetFileSystem files = TestFiles.FileSystem;
        var handler = new ImportFleetHandler(
            new ZipBackupArchiveReader(files),
            new BackupArchiveValidator(),
            new SqliteBackupStagedBoardValidator(files),
            new SqliteBoardImportTarget(files),
            new FileBackupLock(files, resolvedLockDirectory));
        return FleetBackupImport.Execute(archive, new ImportFleetQuery { Root = root }, handler);
    }

    private static string CreateValidArchive(string directory)
    {
        var sourceRoot = Path.Combine(directory, "source-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(sourceRoot);
        FleetBoard board = CreateBoard(sourceRoot);
        _ = board.AddTask(new AddTaskRequest { Title = "Base task", Acceptance = "base", Ready = true });
        _ = new FleetRules(sourceRoot, TestClocks.Real(), TestFiles.FileSystem).Add("Base rule", "Base rule text.");
        ClearBoardPool(FleetRoot.BoardPath(sourceRoot));
        var archive = Path.Combine(directory, "valid-" + Guid.NewGuid().ToString("N") + ".zip");
        _ = FleetBackupExport.Execute(
            archive,
            new ExportFleetQuery { Root = sourceRoot },
            CreateHandler(),
            new ZipBackupArchive());
        return archive;
    }

    private static void ClearBoardPool(string boardPath)
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = boardPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            DefaultTimeout = 30,
            Pooling = true,
        }.ToString();
        using var connection = new SqliteConnection(connectionString);
        SqliteConnection.ClearPool(connection);
    }

    private static string CreateReplaceArchiveWithAttachment(string directory)
    {
        var sourceRoot = Path.Combine(directory, "replace-source-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(sourceRoot);
        FleetBoard board = CreateBoard(sourceRoot);
        FleetTask task = board.AddTask(new AddTaskRequest { Title = "Replacement board task", Acceptance = "replacement", Ready = true });
        _ = board.AddAttachment(new AddAttachmentRequest
        {
            TaskId = task.Id,
            FileName = "new.txt",
            MediaType = "text/plain",
            Content = "new attachment"u8.ToArray(),
        });
        _ = new FleetRules(sourceRoot, TestClocks.Real(), TestFiles.FileSystem).Add("Replacement rule", "Replacement rule text.");
        ClearBoardPool(FleetRoot.BoardPath(sourceRoot));
        var archive = Path.Combine(directory, "replace-" + Guid.NewGuid().ToString("N") + ".zip");
        _ = FleetBackupExport.Execute(
            archive,
            new ExportFleetQuery { Root = sourceRoot },
            CreateHandler(),
            new ZipBackupArchive());
        return archive;
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
        {
            Directory.CreateDirectory(Path.Combine(destination, Path.GetRelativePath(source, directory)));
        }

        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(destination, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
    }

    private static string CreateRejectedArchive(TempDirectory temp, string caseName)
    {
        var valid = CreateValidArchive(temp.Root);
        List<(string Name, byte[] Content, int Attributes)> entries = ReadArchiveEntries(valid);
        var archive = Path.Combine(temp.Root, caseName + ".zip");
        switch (caseName)
        {
            case "tampered":
                {
                    var index = entries.FindIndex(entry => entry.Name == "rules.json");
                    var original = entries[index].Content;
                    var changed = original.ToArray();
                    changed[0] = changed[0] == (byte)'{' ? (byte)'[' : (byte)'{';
                    entries[index] = (entries[index].Name, changed, 0);
                    WriteZipEntries(archive, entries);
                    return archive;
                }
            case "missing":
                entries.RemoveAll(entry => entry.Name == "rules.json");
                WriteZipEntries(archive, entries);
                return archive;
            case "traversal":
                entries.Add(("../evil.txt", "evil"u8.ToArray(), 0));
                WriteZipEntries(archive, entries);
                return archive;
            case "absolute":
                entries.Add(("/evil.txt", "evil"u8.ToArray(), 0));
                WriteZipEntries(archive, entries);
                return archive;
            case "symlink":
                entries.Add(("link", "target"u8.ToArray(), unchecked((int)(0xA000u << 16))));
                WriteZipEntries(archive, entries);
                return archive;
        }

        return CreateRejectedArchiveRemaining(valid, entries, archive, caseName);
    }

    private static string CreateRejectedArchiveRemaining(
        string valid,
        List<(string Name, byte[] Content, int Attributes)> entries,
        string archive,
        string caseName)
    {
        switch (caseName)
        {
            case "duplicate":
                {
                    (string Name, byte[] Content, int Attributes) existing = entries.First(entry => entry.Name == "rules.json");
                    entries.Add(existing);
                    WriteZipEntries(archive, entries);
                    return archive;
                }
            case "unexpected":
                entries.Add(("unexpected.txt", "extra"u8.ToArray(), 0));
                WriteZipEntries(archive, entries);
                return archive;
            case "unsupported-schema":
                {
                    var manifestIndex = entries.FindIndex(entry => entry.Name == FleetBackupFormat.ManifestPath);
                    JsonNode node = JsonNode.Parse(entries[manifestIndex].Content)!;
                    node["schema"] = 2;
                    var manifest = JsonSerializer.SerializeToUtf8Bytes(node, FleetJson.Options);
                    entries[manifestIndex] = (FleetBackupFormat.ManifestPath, manifest, 0);
                    WriteZipEntries(archive, entries);
                    return archive;
                }
            case "partial":
                {
                    var bytes = File.ReadAllBytes(valid);
                    File.WriteAllBytes(archive, bytes[..(bytes.Length / 2)]);
                    return archive;
                }
            default:
                throw new InvalidOperationException($"unknown rejection case {caseName}");
        }
    }

    private static List<(string Name, byte[] Content, int Attributes)> ReadArchiveEntries(string archive)
    {
        using FileStream stream = File.OpenRead(archive);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
        return zip.Entries
            .Select(entry => (entry.FullName, ReadEntry(entry), entry.ExternalAttributes))
            .ToList();
    }

    private static void WriteZipEntries(
        string path,
        IReadOnlyList<(string Name, byte[] Content, int Attributes)> entries)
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

    private static void ExecuteSql(string path, string sql)
    {
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        _ = command.ExecuteNonQuery();
    }

    private static ExportFleetHandler CreateHandler() =>
        new(
            new FleetBackupSource(),
            new SqliteBoardSnapshotPort(),
            new SqliteBackupAttachmentReader());

    private static FleetBoard CreateBoard(string root)
    {
        new FleetDbContextFactory(root, create: true).EnsureCreated();
        return TestBoards.Open(root);
    }

    private static byte[] ReadEntry(ZipArchive archive, string path)
    {
        ZipArchiveEntry entry = archive.GetEntry(path)
                    ?? throw new InvalidOperationException($"missing archive entry {path}");
        using Stream input = entry.Open();
        using var output = new MemoryStream();
        input.CopyTo(output);
        return output.ToArray();
    }

    private static byte[] ReadEntry(ZipArchiveEntry entry)
    {
        using Stream input = entry.Open();
        using var output = new MemoryStream();
        input.CopyTo(output);
        return output.ToArray();
    }

    private static string[] HashTree(string directory) =>
        Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
            .Where(path => Path.GetFileName(path) is not ("board.sqlite3-shm" or "board.sqlite3-wal"))
            .OrderBy(path => path, StringComparer.Ordinal)
            .Select(path =>
                $"{Path.GetRelativePath(directory, path).Replace('\\', '/')}:{Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)))}")
            .ToArray();

    private static void WriteFile(string root, string relativePath, string content)
    {
        var path = Path.Combine(root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private static object Scalar(
        SqliteConnection connection,
        string sql,
        params (string Name, object Value)[] parameters)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        foreach ((string Name, object Value) parameter in parameters)
        {
            command.Parameters.AddWithValue(parameter.Name, parameter.Value);
        }

        return command.ExecuteScalar()!;
    }

    private static (object Actor, string? Data) EventRow(SqliteConnection connection, string kind)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT actor, data FROM events WHERE kind = $kind ORDER BY id DESC LIMIT 1";
        command.Parameters.AddWithValue("$kind", kind);
        using SqliteDataReader reader = command.ExecuteReader();
        Assert.True(reader.Read());
        return (reader.GetValue(0), reader.IsDBNull(1) ? null : reader.GetString(1));
    }

    private sealed class SnapshotDatabase : IDisposable
    {
        private readonly string _directory;

        private SnapshotDatabase(string directory, SqliteConnection connection)
        {
            _directory = directory;
            Connection = connection;
        }

        public SqliteConnection Connection { get; }

        public static SnapshotDatabase Open(byte[] snapshotBytes)
        {
            var directory = Path.Combine(
                Path.GetTempPath(),
                "oc-fleet-snapshot-inspect-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, "snapshot.sqlite3");
            File.WriteAllBytes(path, snapshotBytes);
            var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
            connection.Open();
            return new SnapshotDatabase(directory, connection);
        }

        public void Dispose()
        {
            Connection.Dispose();
            try
            {
                Directory.Delete(_directory, recursive: true);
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

    private sealed class TempDirectory : IDisposable
    {
        public TempDirectory()
        {
            Root = Path.Combine(
                Path.GetTempPath(),
                "oc-fleet-backup-integration-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
        }

        public string Root { get; }

        public void Dispose()
        {
            ClearBoardPool(FleetRoot.BoardPath(Root));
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

    private sealed class LockReleasingClock(Action release) : IClock
    {
        public DateTimeOffset UtcNow => DateTimeOffset.UnixEpoch;

        public List<TimeSpan> Sleeps { get; } = [];

        public void Sleep(TimeSpan duration)
        {
            Sleeps.Add(duration);
            release();
        }
    }

    private sealed class AdvancingClock : IClock, IMonotonicClock
    {
        private TimeSpan _elapsed;

        public DateTimeOffset UtcNow => DateTimeOffset.UnixEpoch + _elapsed;

        public TimeSpan Elapsed => _elapsed;

        public void Sleep(TimeSpan duration) => _elapsed += duration;
    }

    private sealed class AdvancingLockClock(Action release, TimeSpan releaseAfter) : IClock, IMonotonicClock
    {
        private readonly AdvancingClock _clock = new();
        private bool _released;

        public DateTimeOffset UtcNow => _clock.UtcNow;

        public TimeSpan Elapsed => _clock.Elapsed;

        public void Sleep(TimeSpan duration)
        {
            _clock.Sleep(duration);
            if (!_released && _clock.Elapsed >= releaseAfter)
            {
                _released = true;
                release();
            }
        }
    }

    private sealed class OverrunningLockClock(Action release, TimeSpan overrun, TimeSpan wallStep)
        : IClock, IMonotonicClock
    {
        private DateTimeOffset _wall = DateTimeOffset.UnixEpoch;
        private bool _released;

        public DateTimeOffset UtcNow => _wall;

        public TimeSpan Elapsed { get; private set; }

        public List<TimeSpan> Sleeps { get; } = [];

        public void Sleep(TimeSpan duration)
        {
            Sleeps.Add(duration);
            Elapsed += overrun;
            _wall += wallStep;
            if (!_released)
            {
                _released = true;
                release();
            }
        }
    }

    private sealed class PausedPastDeadlineClock(TimeSpan pausedElapsed) : IClock, IMonotonicClock
    {
        private int _elapsedReads;

        public DateTimeOffset UtcNow => DateTimeOffset.UnixEpoch;

        public List<TimeSpan> Sleeps { get; } = [];

        public TimeSpan Elapsed => _elapsedReads++ == 0 ? TimeSpan.Zero : pausedElapsed;

        public void Sleep(TimeSpan duration) => Sleeps.Add(duration);
    }

    private sealed class TrackingBackupFileSystem : IBackupFileSystem
    {
        private readonly SystemBackupFileSystem _inner = new();

        public List<string> TemporaryPaths { get; } = [];

        public List<string> DeletedPaths { get; } = [];

        public bool FileExists(string path) => _inner.FileExists(path);

        public bool DirectoryExists(string path) => _inner.DirectoryExists(path);

        public string NewTemporaryPath(string prefix, string extension)
        {
            var path = _inner.NewTemporaryPath(prefix, extension);
            TemporaryPaths.Add(path);
            return path;
        }

        public byte[] ReadAllBytes(string path) => _inner.ReadAllBytes(path);

        public void WriteAllBytes(string path, byte[] content) => _inner.WriteAllBytes(path, content);

        public void DeleteFile(string path)
        {
            DeletedPaths.Add(path);
            _inner.DeleteFile(path);
        }

        public void CreateDirectory(string path) => _inner.CreateDirectory(path);

        public void CreatePrivateDirectory(string path) => _inner.CreatePrivateDirectory(path);

        public void DeleteDirectory(string path) => _inner.DeleteDirectory(path);

        public void DeleteEmptyDirectory(string path) => _inner.DeleteEmptyDirectory(path);

        public void Move(string source, string destination) => _inner.Move(source, destination);

        public IReadOnlyList<string> GetFileSystemEntries(string path) => _inner.GetFileSystemEntries(path);
    }
}
