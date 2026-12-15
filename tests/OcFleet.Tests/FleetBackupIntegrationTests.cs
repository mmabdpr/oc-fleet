using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using OcFleet.Core;
using TaskStatus = OcFleet.Core.TaskStatus;

namespace OcFleet.Tests;

/// <summary>
/// True external-boundary integration coverage for the export slice. These
/// tests compose the real SQLite snapshot, zip archive writer, filesystem, and
/// attachment store against temporary repositories and inspect the resulting
/// archive and snapshot bytes at the boundary.
/// </summary>
public sealed class FleetBackupIntegrationTests
{
    // Boundary kind (R-0003): true external-boundary integration test.
    [Fact]
    public void ExportProducesPortableArchiveWithManifestChecksumsAndDurableState()
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = temp.Root;
        var board = CreateBoard(root);
        var task = board.AddTask(new AddTaskRequest
        {
            Title = "Portable task",
            Acceptance = "exported",
            Ready = true,
            Touches = ["src/App.cs"],
        });
        var second = board.AddTask(new AddTaskRequest
        {
            Title = "Second task",
            Acceptance = "archived",
            Ready = true,
        });
        _ = board.AddAssumption("Keep exports read-only", "query boundary", task.Id, true, "fleet");
        var attachment = board.AddAttachment(new AddAttachmentRequest
        {
            TaskId = task.Id,
            FileName = "note.txt",
            MediaType = "text/plain",
            Content = "attachment bytes"u8.ToArray(),
        });

        var clock = TestClocks.Real();
        var files = TestFiles.FileSystem;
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
        using (var database = new FleetDbContextFactory(root).Create())
        {
            var entity = database.Tasks.Single(item => item.Id == task.Id);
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
            using var command = connection.CreateCommand();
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

        SqliteConnection.ClearAllPools();
        var before = HashTree(Path.Combine(root, FleetRoot.FleetDir));
        var archive = Path.Combine(root, "exports", "fleet.zip");
        var handler = CreateHandler();

        // Act
        var result = FleetBackupExport.Execute(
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
        SqliteConnection.ClearAllPools();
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

        using var archiveFile = ZipFile.OpenRead(archive);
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
        var manifestRoot = manifestDocument.RootElement;
        Assert.Equal(FleetBackupFormat.Schema, manifestRoot.GetProperty("schema").GetInt32());
        Assert.Equal(FleetBackupFormat.Format, manifestRoot.GetProperty("format").GetString());
        Assert.False(manifestRoot.GetProperty("includes_config").GetBoolean());
        Assert.Empty(manifestRoot.GetProperty("warnings").EnumerateArray());
        var manifestEntries = manifestRoot.GetProperty("entries").EnumerateArray().ToArray();
        Assert.Equal(expectedPayload, manifestEntries.Select(entry => entry.GetProperty("path").GetString()!).ToArray());
        foreach (var manifestEntry in manifestEntries)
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

        var rich = EventRow(snapshot.Connection, "rich");
        Assert.Equal("fleet", rich.Actor);
        using var richData = JsonDocument.Parse(rich.Data!);
        var richRoot = richData.RootElement;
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

    // Boundary kind (R-0003): true external-boundary integration test.
    [Fact]
    public void ExportIncludesConfigOnlyWhenExplicitlyRequestedAndWarns()
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = temp.Root;
        _ = CreateBoard(root);
        _ = new FleetRules(root, TestClocks.Real(), TestFiles.FileSystem).Add("Rule", "Text");
        var files = TestFiles.FileSystem;
        new FleetConfig { BaseBranch = "main", OpencodeBin = "/workspace/tools/opencode" }.Save(root, files);
        var archive = Path.Combine(root, "exports", "configured.zip");
        var handler = CreateHandler();

        // Act
        var result = FleetBackupExport.Execute(
            archive,
            new ExportFleetQuery { Root = root, IncludeConfig = true },
            handler,
            new ZipBackupArchive());

        // Assert
        Assert.True(result.IncludesConfig);
        Assert.Equal([FleetBackupFormat.ConfigWarning], result.Warnings);
        using var archiveFile = ZipFile.OpenRead(archive);
        var entry = Assert.Single(archiveFile.Entries, item => item.FullName == "config.json");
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

    // Boundary kind (R-0003): true external-boundary integration test.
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
        var entries = source.ReadDurableState(root, includeConfig: false);

        // Assert
        Assert.Empty(entries);
    }

    // Boundary kind (R-0003): true external-boundary integration test.
    [Fact]
    public void BoardReadAllAttachmentEntriesReturnsVerifiedBytesInStableOrder()
    {
        // Arrange
        using var temp = new TempDirectory();
        var board = CreateBoard(temp.Root);
        var first = board.AddTask(new AddTaskRequest { Title = "First" });
        var second = board.AddTask(new AddTaskRequest { Title = "Second" });
        var secondBytes = "second attachment"u8.ToArray();
        var firstBytes = "first attachment"u8.ToArray();
        var secondAttachment = board.AddAttachment(new AddAttachmentRequest
        {
            TaskId = second.Id,
            FileName = "second.txt",
            MediaType = "text/plain",
            Content = secondBytes,
        });
        var firstAttachment = board.AddAttachment(new AddAttachmentRequest
        {
            TaskId = first.Id,
            FileName = "first.txt",
            MediaType = "text/plain",
            Content = firstBytes,
        });

        // Act
        var entries = board.ReadAllAttachmentEntries();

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

    // Boundary kind (R-0003): true external-boundary integration test.
    [Fact]
    public void BoardReadAllAttachmentEntriesReturnsEmptyWhenThereAreNoAttachments()
    {
        // Arrange
        using var temp = new TempDirectory();
        var board = CreateBoard(temp.Root);
        _ = board.AddTask(new AddTaskRequest { Title = "Empty" });

        // Act
        var entries = board.ReadAllAttachmentEntries();

        // Assert
        Assert.Empty(entries);
    }

    // Boundary kind (R-0003): true external-boundary integration test.
    [Fact]
    public void ExportFailsWithoutWritingAnArchiveWhenAttachmentDataIsMissing()
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = temp.Root;
        var board = CreateBoard(root);
        var task = board.AddTask(new AddTaskRequest { Title = "Missing attachment" });
        var attachment = board.AddAttachment(new AddAttachmentRequest
        {
            TaskId = task.Id,
            FileName = "missing.txt",
            MediaType = "text/plain",
            Content = "missing bytes"u8.ToArray(),
        });
        SqliteConnection.ClearAllPools();
        File.Delete(Path.Combine(root, attachment.StoragePath));
        var before = HashTree(Path.Combine(root, FleetRoot.FleetDir));
        var archive = Path.Combine(root, "missing.zip");
        var handler = CreateHandler();

        // Act
        var error = Assert.Throws<FleetException>(() => FleetBackupExport.Execute(
            archive,
            new ExportFleetQuery { Root = root },
            handler,
            new ZipBackupArchive()));

        // Assert
        Assert.Equal("attachment_integrity", error.Code);
        Assert.False(File.Exists(archive));
        Assert.Equal(before, HashTree(Path.Combine(root, FleetRoot.FleetDir)));
    }

    // Boundary kind (R-0003): true external-boundary integration test.
    [Fact]
    public void ExportFailsWithoutWritingAnArchiveWhenAttachmentBytesAreCorrupt()
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = temp.Root;
        var board = CreateBoard(root);
        var task = board.AddTask(new AddTaskRequest { Title = "Corrupt attachment" });
        var attachment = board.AddAttachment(new AddAttachmentRequest
        {
            TaskId = task.Id,
            FileName = "corrupt.txt",
            MediaType = "text/plain",
            Content = "attachment bytes"u8.ToArray(),
        });
        SqliteConnection.ClearAllPools();
        File.WriteAllBytes(Path.Combine(root, attachment.StoragePath), "tampered bytes!!"u8.ToArray());
        var before = HashTree(Path.Combine(root, FleetRoot.FleetDir));
        var archive = Path.Combine(root, "corrupt.zip");
        var handler = CreateHandler();

        // Act
        var error = Assert.Throws<FleetException>(() => FleetBackupExport.Execute(
            archive,
            new ExportFleetQuery { Root = root },
            handler,
            new ZipBackupArchive()));

        // Assert
        Assert.Equal("attachment_integrity", error.Code);
        Assert.False(File.Exists(archive));
        Assert.Equal(before, HashTree(Path.Combine(root, FleetRoot.FleetDir)));
    }

    // Boundary kind (R-0003): true external-boundary integration test.
    [Fact]
    public void ZipArchiveIsDeterministicAndReplacesTheDestinationAtomically()
    {
        // Arrange
        using var temp = new TempDirectory();
        var destination = Path.Combine(temp.Root, "exports", "fleet.zip");
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        File.WriteAllText(destination, "stale archive");
        var plan = BackupArchivePlan.Create(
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
        using var archiveFile = ZipFile.OpenRead(destination);
        Assert.Equal(
            ["manifest.json", "attachments/T-0001/A-abc123", "board.sqlite3", "rules.json"],
            archiveFile.Entries.Select(entry => entry.FullName));
        Assert.All(
            archiveFile.Entries,
            entry => Assert.Equal(new DateTime(1980, 1, 1, 0, 0, 0), entry.LastWriteTime.DateTime));
    }

    // Boundary kind (R-0003): true external-boundary integration test.
    [Fact]
    public void ZipArchiveRejectsABlankDestination()
    {
        // Arrange
        var plan = BackupArchivePlan.Create(
            [new BackupArchiveEntry("rules.json", "rules"u8.ToArray())],
            includesConfig: false,
            warnings: []);
        var writer = new ZipBackupArchive();

        // Act
        var error = Assert.Throws<FleetException>(() => writer.Write("  ", plan));

        // Assert
        Assert.Equal("invalid_params", error.Code);
    }

    // Boundary kind (R-0003): true external-boundary integration test.
    [Fact]
    public void ZipArchiveCleansUpTheTemporaryFileWhenTheDestinationCannotBeReplaced()
    {
        // Arrange
        using var temp = new TempDirectory();
        var destination = Path.Combine(temp.Root, "occupied");
        Directory.CreateDirectory(destination);
        var plan = BackupArchivePlan.Create(
            [new BackupArchiveEntry("rules.json", "rules"u8.ToArray())],
            includesConfig: false,
            warnings: []);
        var writer = new ZipBackupArchive();

        // Act
        var error = Assert.Throws<FleetException>(() => writer.Write(destination, plan));

        // Assert
        Assert.Equal("backup_write_failed", error.Code);
        Assert.True(Directory.Exists(destination));
        Assert.Empty(Directory.EnumerateFiles(temp.Root, "occupied.tmp-*"));
    }

    // Boundary kind (R-0003): true external-boundary integration test.
    [Fact]
    public void ZipArchiveReportsFailureWhenTheTemporaryFileCannotBeCreated()
    {
        // Arrange
        using var temp = new TempDirectory();
        var blocker = Path.Combine(temp.Root, "blocker");
        File.WriteAllText(blocker, "file");
        var destination = Path.Combine(blocker, "out.zip");
        var plan = BackupArchivePlan.Create(
            [new BackupArchiveEntry("rules.json", "rules"u8.ToArray())],
            includesConfig: false,
            warnings: []);
        var writer = new ZipBackupArchive();

        // Act
        var error = Assert.Throws<FleetException>(() => writer.Write(destination, plan));

        // Assert
        Assert.Equal("backup_write_failed", error.Code);
        Assert.Equal("file", File.ReadAllText(blocker));
        Assert.False(File.Exists(destination));
    }

    // Boundary kind (R-0003): true external-boundary integration test.
    [Fact]
    public void SnapshotPortRejectsAMissingBoard()
    {
        // Arrange
        using var temp = new TempDirectory();
        var port = new SqliteBoardSnapshotPort();

        // Act
        var error = Assert.Throws<FleetException>(() => port.Capture(temp.Root));

        // Assert
        Assert.Equal("not_initialized", error.Code);
    }

    // Boundary kind (R-0003): true external-boundary integration test.
    [Fact]
    public void SnapshotPortWrapsCorruptDatabaseErrors()
    {
        // Arrange
        using var temp = new TempDirectory();
        WriteFile(temp.Root, ".fleet/board.sqlite3", "not a sqlite database");
        var port = new SqliteBoardSnapshotPort();

        // Act
        var error = Assert.Throws<FleetException>(() => port.Capture(temp.Root));

        // Assert
        Assert.Equal("backup_snapshot_failed", error.Code);
    }

    // Boundary kind (R-0003): true external-boundary integration test.
    [Fact]
    public void SnapshotPortReadsThePlainDatabaseWhenAnEmptyWriteAheadLogFileExists()
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = temp.Root;
        _ = CreateBoard(root).AddTask(new AddTaskRequest { Title = "Empty wal" });
        SqliteConnection.ClearAllPools();
        var databasePath = FleetRoot.BoardPath(root);
        var emptyWal = databasePath + "-wal";
        File.WriteAllBytes(emptyWal, []);
        SqliteConnection.ClearAllPools();
        var before = HashTree(Path.Combine(root, FleetRoot.FleetDir));

        // Act
        var snapshotBytes = new SqliteBoardSnapshotPort().Capture(root);

        // Assert
        using var snapshot = SnapshotDatabase.Open(snapshotBytes);
        Assert.Equal(1L, Scalar(snapshot.Connection, "SELECT COUNT(*) FROM tasks"));
        Assert.True(File.Exists(emptyWal));
        Assert.Equal(0L, new FileInfo(emptyWal).Length);
        Assert.Equal(before, HashTree(Path.Combine(root, FleetRoot.FleetDir)));
    }

    // Boundary kind (R-0003): true external-boundary integration test.
    [Fact]
    public void SnapshotPortCapturesUncheckpointedWriteAheadLogState()
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = temp.Root;
        _ = CreateBoard(root).AddTask(new AddTaskRequest { Title = "Wal task" });
        SqliteConnection.ClearAllPools();
        var databasePath = FleetRoot.BoardPath(root);
        byte[] snapshotBytes;
        using (var writer = new SqliteConnection($"Data Source={databasePath};Pooling=False"))
        {
            writer.Open();
            using var command = writer.CreateCommand();
            command.CommandText =
                """
                PRAGMA journal_mode=WAL;
                PRAGMA wal_autocheckpoint=0;
                INSERT OR REPLACE INTO meta (key, value) VALUES ('wal_marker', 'from-wal');
                """;
            _ = command.ExecuteNonQuery();

            // Act
            snapshotBytes = new SqliteBoardSnapshotPort().Capture(root);
        }

        // Assert
        using var snapshot = SnapshotDatabase.Open(snapshotBytes);
        Assert.Equal("from-wal", Scalar(snapshot.Connection, "SELECT value FROM meta WHERE key = 'wal_marker'"));
    }

    // Boundary kind (R-0003): true external-boundary integration test.
    [Fact]
    public void ExportClearsHistoricalOwnerActorsWhenTaskOwnersWereCleared()
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = temp.Root;
        var board = CreateBoard(root);
        var task = board.AddTask(new AddTaskRequest
        {
            Title = "Cleared owner",
            Acceptance = "history preserved",
        });
        const string formerOwner = "former-owner";
        const string formerSession = "ses_former";
        using (var database = new FleetDbContextFactory(root).Create())
        {
            var entity = database.Tasks.Single(item => item.Id == task.Id);
            entity.Owner = formerOwner;
            entity.OwnerSession = formerSession;
            _ = database.SaveChanges();
            entity.Owner = null;
            entity.OwnerSession = null;
            var clock = TestClocks.Real();
            database.LogEvent(clock, task.Id, "promoted", formerOwner, new { from = "backlog", priority = 1 });
            database.LogEvent(clock, task.Id, "claimed", formerOwner, new { session = formerSession });
            database.LogEvent(clock, task.Id, "worktree_ready", formerOwner, new { branch = "fleet/example" });
            database.LogEvent(clock, task.Id, "updated", formerOwner, new { note = "historical" });
            _ = database.SaveChanges();
        }

        var archive = Path.Combine(root, "exports", "cleared-owner.zip");
        var handler = CreateHandler();

        // Act
        _ = FleetBackupExport.Execute(
            archive,
            new ExportFleetQuery { Root = root },
            handler,
            new ZipBackupArchive());

        // Assert
        using var archiveFile = ZipFile.OpenRead(archive);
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

    // Boundary kind (R-0003): true external-boundary integration test.
    [Fact]
    public void AttachmentReaderReadsAttachmentRowsFromTheCapturedSnapshot()
    {
        // Arrange
        using var temp = new TempDirectory();
        var root = temp.Root;
        var board = CreateBoard(root);
        var task = board.AddTask(new AddTaskRequest { Title = "Snapshot attachments" });
        var firstBytes = "first attachment"u8.ToArray();
        var first = board.AddAttachment(new AddAttachmentRequest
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
        var entries = reader.ReadAll(root, snapshotBytes);

        // Assert
        Assert.Equal(2, board.ListAttachments(task.Id).Count);
        var entry = Assert.Single(entries);
        Assert.Equal($"attachments/{task.Id}/{first.Id}", entry.Path);
        Assert.Equal(firstBytes, entry.Content);
    }

    // Boundary kind (R-0003): true external-boundary integration test.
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
        var entries = source.ReadDurableState(root, includeConfig: false);

        // Assert
        var entry = Assert.Single(entries);
        Assert.Equal(FleetRoot.RulesName, entry.Path);
        Assert.Equal(bytes, entry.Content);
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
        var entry = archive.GetEntry(path)
                    ?? throw new InvalidOperationException($"missing archive entry {path}");
        using var input = entry.Open();
        using var output = new MemoryStream();
        input.CopyTo(output);
        return output.ToArray();
    }

    private static byte[] ReadEntry(ZipArchiveEntry entry)
    {
        using var input = entry.Open();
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
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        return command.ExecuteScalar()!;
    }

    private static (object Actor, string? Data) EventRow(SqliteConnection connection, string kind)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT actor, data FROM events WHERE kind = $kind ORDER BY id DESC LIMIT 1";
        command.Parameters.AddWithValue("$kind", kind);
        using var reader = command.ExecuteReader();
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
            SqliteConnection.ClearAllPools();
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
