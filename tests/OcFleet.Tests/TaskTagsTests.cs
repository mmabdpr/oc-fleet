using Microsoft.Data.Sqlite;
using OcFleet.Core;

namespace OcFleet.Tests;

/// <summary>
/// Task tags: state-based normalization and board behavior, plus the
/// external-boundary SQLite upgrade, reopen, import and restore paths against
/// real temp-file databases.
/// </summary>
public sealed class TaskTagsTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "oc-fleet-task-tags-" + Guid.NewGuid().ToString("N"));

    public TaskTagsTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    // ------------------------------------------------------------ normalization

    [Fact]
    public void NormalizeTagTrimsAndLowercases()
    {
        var tag = FleetValues.NormalizeTag("  Backend-API ");

        Assert.Equal("backend-api", tag);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("two words")]
    [InlineData("a,b")]
    [InlineData("tab\tchar")]
    [InlineData("a\u0001b")]
    public void NormalizeTagRejectsBlankAndMalformedTags(string? value)
    {
        var error = Assert.Throws<FleetException>(() => FleetValues.NormalizeTag(value));

        Assert.Equal("invalid_params", error.Code);
    }

    [Fact]
    public void NormalizeTagRejectsOverlongTags()
    {
        var error = Assert.Throws<FleetException>(
            () => FleetValues.NormalizeTag(new string('a', FleetValues.MaxTagLength + 1)));

        Assert.Equal("invalid_params", error.Code);
    }

    [Fact]
    public void NormalizeTagsDeduplicatesOrdinallyKeepingFirstSeenOrder()
    {
        var tags = FleetValues.NormalizeTags(["Beta", "alpha", "BETA", " alpha "]);

        Assert.Equal(["beta", "alpha"], tags);
    }

    [Fact]
    public void NormalizeTagsRejectsTheWholeListWhenOneTagIsBlank()
    {
        var error = Assert.Throws<FleetException>(() => FleetValues.NormalizeTags(["ok", " "]));

        Assert.Equal("invalid_params", error.Code);
    }

    [Fact]
    public void NormalizeTagsRejectsMoreThanTheMaximum()
    {
        var many = Enumerable.Range(0, FleetValues.MaxTagsPerTask + 1).Select(index => $"t{index}").ToArray();

        var error = Assert.Throws<FleetException>(() => FleetValues.NormalizeTags(many));

        Assert.Equal("invalid_params", error.Code);
    }

    // ------------------------------------------------------------ board behavior

    [Fact]
    public void AddWithoutTagsStoresAnEmptyList()
    {
        var board = OpenBoard();

        var added = board.AddTask(new AddTaskRequest { Title = "plain" });

        Assert.Empty(added.Tags);
        Assert.Empty(board.GetTask(added.Id).Tags);
    }

    [Fact]
    public void AddNormalizesAndPersistsTagsAcrossReopen()
    {
        var added = OpenBoard().AddTask(new AddTaskRequest { Title = "tagged", Tags = ["Web", "api", "WEB"] });

        var reopened = OpenBoard().GetTask(added.Id);

        Assert.Equal(["web", "api"], reopened.Tags);
    }

    [Fact]
    public void AddWithInvalidTagCreatesNothing()
    {
        var board = OpenBoard();

        var error = Assert.Throws<FleetException>(
            () => board.AddTask(new AddTaskRequest { Title = "bad", Tags = ["fine", ""] }));

        Assert.Equal("invalid_params", error.Code);
        Assert.Empty(board.ListTasks());
    }

    [Fact]
    public void RefineWithoutTagsLeavesThemUnchanged()
    {
        var board = OpenBoard();
        var id = board.AddTask(new AddTaskRequest { Title = "t", Tags = ["one"] }).Id;

        _ = board.UpdateTask(id, new UpdateTaskRequest { Title = "renamed" });

        Assert.Equal(["one"], board.GetTask(id).Tags);
    }

    [Fact]
    public void RefineWithTagsReplacesThemNormalized()
    {
        var board = OpenBoard();
        var id = board.AddTask(new AddTaskRequest { Title = "t", Tags = ["one"] }).Id;

        _ = board.UpdateTask(id, new UpdateTaskRequest { Tags = ["Two", "three"] });

        Assert.Equal(["two", "three"], board.GetTask(id).Tags);
    }

    [Fact]
    public void RefineWithEmptyListClearsTags()
    {
        var board = OpenBoard();
        var id = board.AddTask(new AddTaskRequest { Title = "t", Tags = ["one"] }).Id;

        _ = board.UpdateTask(id, new UpdateTaskRequest { Tags = [] });

        Assert.Empty(board.GetTask(id).Tags);
    }

    [Fact]
    public void RefineWithInvalidTagLeavesTheTaskUntouched()
    {
        var board = OpenBoard();
        var id = board.AddTask(new AddTaskRequest { Title = "t", Tags = ["one"] }).Id;

        var error = Assert.Throws<FleetException>(
            () => board.UpdateTask(id, new UpdateTaskRequest { Title = "changed", Tags = ["a b"] }));

        Assert.Equal("invalid_params", error.Code);
        var task = board.GetTask(id);
        Assert.Equal("t", task.Title);
        Assert.Equal(["one"], task.Tags);
    }

    [Theory]
    [InlineData(" WEB ", 0, 0, "a,c,e")]
    [InlineData("web", 1, 1, "c")]
    [InlineData("we", 0, 0, "")]
    public void ListFiltersByWholeNormalizedTagBeforePagination(string tag, int limit, int offset, string expected)
    {
        var board = OpenBoard();
        _ = board.AddTask(new AddTaskRequest { Title = "a", Tags = ["web"] });
        _ = board.AddTask(new AddTaskRequest { Title = "b", Tags = ["webapp"] });
        _ = board.AddTask(new AddTaskRequest { Title = "c", Tags = ["web", "api"] });
        _ = board.AddTask(new AddTaskRequest { Title = "d" });
        _ = board.AddTask(new AddTaskRequest { Title = "e", Tags = ["web"] });

        var titles = board.ListTasks(limit: limit == 0 ? null : limit, offset: offset == 0 ? null : offset, tag: tag)
            .Select(task => task.Title);

        Assert.Equal(expected, string.Join(",", titles));
    }

    [Fact]
    public void ListRejectsBlankTagFilter()
    {
        var board = OpenBoard();

        var error = Assert.Throws<FleetException>(() => board.ListTasks(tag: " "));

        Assert.Equal("invalid_params", error.Code);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("null")]
    public void MalformedStoredTagsReadAsEmpty(string? stored)
    {
        var tags = FleetMapping.ParseTags(stored);

        Assert.Empty(tags);
    }

    [Fact]
    public void StoredTagsReadBackAsTheirList()
    {
        var tags = FleetMapping.ParseTags("[\"x\"]");

        Assert.Equal(["x"], tags);
    }

    // ----------------------------------------------------- SQLite boundary

    [Fact]
    public void LegacyBoardGainsTheColumnOnOpenAndReadsEmptyTags()
    {
        var id = SeedLegacyBoard();

        var task = OpenBoard().GetTask(id);

        Assert.Empty(task.Tags);
        Assert.Equal(1, ColumnCount(BoardPath()));
        Assert.Equal("legacy", task.Title);
    }

    [Fact]
    public void RepeatedOpenOfAnUpgradedBoardKeepsOneColumn()
    {
        var id = SeedLegacyBoard();
        _ = OpenBoard();

        var task = OpenBoard().GetTask(id);

        Assert.Equal(1, ColumnCount(BoardPath()));
        Assert.Equal("legacy", task.Title);
    }

    [Fact]
    public void LegacyBoardAcceptsTagsAfterUpgradeAndKeepsThemOnReopen()
    {
        var id = SeedLegacyBoard();
        _ = OpenBoard().UpdateTask(id, new UpdateTaskRequest { Tags = ["Kept"] });

        var reopened = OpenBoard().GetTask(id);

        Assert.Equal(["kept"], reopened.Tags);
    }

    [Fact]
    public void ColumnUpgradeIsANoOpWithoutATasksTable()
    {
        var path = Path.Combine(_root, "empty.sqlite3");
        using var connection = Open(path);
        using var transaction = connection.BeginTransaction();

        TaskTagsColumn.Ensure(connection, transaction);
        transaction.Commit();

        Assert.Equal(0, ColumnCount(path));
    }

    [Fact]
    public void StagedLegacyBoardIsUpgradedByTheSharedMigration()
    {
        _ = SeedLegacyBoard();
        var staged = StageBoard();

        SqliteBoardImportTarget.MigrateStagedBoard(Path.GetDirectoryName(staged)!);

        Assert.Equal(1, ColumnCount(staged));
    }

    [Fact]
    public void StagedMigrationIsIdempotent()
    {
        _ = SeedLegacyBoard();
        var staged = StageBoard();
        SqliteBoardImportTarget.MigrateStagedBoard(Path.GetDirectoryName(staged)!);

        SqliteBoardImportTarget.MigrateStagedBoard(Path.GetDirectoryName(staged)!);

        Assert.Equal(1, ColumnCount(staged));
    }

    [Fact]
    public void ImportEntryPointUpgradesALegacySnapshotBeforeInstallingIt()
    {
        var id = SeedLegacyBoard();
        var staged = StageBoard();
        var plan = Plan(staged);
        var target = Path.Combine(_root, "import-target");
        var importer = new SqliteBoardImportTarget();

        importer.Apply(target, Path.GetDirectoryName(staged)!, plan);

        var installed = FleetRoot.BoardPath(target);
        Assert.Equal(1, ColumnCount(installed));
        Assert.Equal("legacy", ReadTitle(installed, id));
    }

    [Fact]
    public void RestoreEntryPointUpgradesALegacySnapshotBeforeSwappingItIn()
    {
        var id = SeedLegacyBoard();
        var staged = StageBoard();
        var plan = Plan(staged);
        var target = Path.Combine(_root, "restore-target");
        Directory.CreateDirectory(Path.Combine(target, FleetRoot.FleetDir));
        File.WriteAllText(FleetRoot.BoardPath(target), "old board");
        var restoreDirectory = Path.Combine(_root, "restore");
        var restorer = new SqliteBoardReplaceTarget(
            TestFiles.FileSystem,
            new FileBackupRestoreJournalStore(TestFiles.FileSystem, restoreDirectory, false),
            restoreDirectory,
            false,
            new SqliteBoardConnectionPool(),
            new SqliteBackupStagedBoardMigrator());

        restorer.ApplyReplace(target, Path.GetDirectoryName(staged)!, plan);

        var installed = FleetRoot.BoardPath(target);
        Assert.Equal(1, ColumnCount(installed));
        Assert.Equal("legacy", ReadTitle(installed, id));
    }

    [Fact]
    public void StagedTaggedBoardKeepsItsTagsThroughMigration()
    {
        var id = OpenBoard().AddTask(new AddTaskRequest { Title = "t", Tags = ["keep"] }).Id;
        SqliteConnection.ClearAllPools();
        var staging = Path.Combine(_root, "staging");
        Directory.CreateDirectory(staging);
        File.Copy(BoardPath(), Path.Combine(staging, FleetBackupFormat.BoardSnapshotPath));

        SqliteBoardImportTarget.MigrateStagedBoard(staging);

        using var connection = Open(Path.Combine(staging, FleetBackupFormat.BoardSnapshotPath));
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT tags_json FROM tasks WHERE id = $id";
        _ = command.Parameters.AddWithValue("$id", id);
        Assert.Equal("[\"keep\"]", command.ExecuteScalar());
    }

    // ------------------------------------------------------------- helpers

    // ------------------------------------------------------ needs-user-decision

    [Theory]
    [InlineData("needs user decision on schema", true)]
    [InlineData("Awaiting USER DECISION", true)]
    [InlineData("need a decision from the user", true)]
    [InlineData("merge conflict in a.cs", false)]
    [InlineData("retry limit reached", false)]
    [InlineData("   ", false)]
    [InlineData(null, false)]
    public void AsksForUserDecisionMatchesOnlyNarrowPhrases(string? reason, bool expected)
    {
        var asks = FleetValues.AsksForUserDecision(reason);

        Assert.Equal(expected, asks);
    }

    [Fact]
    public void BlockingForUserDecisionAddsTagAndKeepsOthers()
    {
        var board = OpenBoard();
        var id = board.AddTask(new AddTaskRequest { Title = "t", Tags = ["one"] }).Id;

        var blocked = board.BlockTask(id, "needs user decision: pick a store");

        Assert.Equal(["one", FleetValues.NeedsUserDecisionTag], blocked.Tags);
    }

    [Fact]
    public void BlockingForUserDecisionTwiceKeepsOneTag()
    {
        var board = OpenBoard();
        var id = board.AddTask(new AddTaskRequest { Title = "t" }).Id;
        _ = board.BlockTask(id, "needs user decision");

        var blocked = board.BlockTask(id, "awaiting user decision again");

        Assert.Equal([FleetValues.NeedsUserDecisionTag], blocked.Tags);
    }

    [Fact]
    public void BlockingForInternalReasonAddsNoTag()
    {
        var board = OpenBoard();
        var id = board.AddTask(new AddTaskRequest { Title = "t", Tags = ["one"] }).Id;

        var blocked = board.BlockTask(id, "retry limit reached");

        Assert.Equal(["one"], blocked.Tags);
    }

    [Fact]
    public void IntegrationBlockMentioningUserDecisionFileAddsNoTag()
    {
        var board = OpenBoard();
        var id = board.AddTask(new AddTaskRequest { Title = "t", Tags = ["one"] }).Id;
        using (var connection = Open(BoardPath()))
        {
            Exec(connection, $"UPDATE tasks SET status = 'done' WHERE id = '{id}'");
        }

        var blocked = board.BlockTask(id, "merge conflict: docs/user decision.md");

        Assert.Equal(["one"], blocked.Tags);
    }

    [Fact]
    public void BlockingForUserDecisionAtTagCapDoesNotThrowOrAddTag()
    {
        var board = OpenBoard();
        var tags = Enumerable.Range(0, FleetValues.MaxTagsPerTask).Select(i => $"t{i}").ToArray();
        var id = board.AddTask(new AddTaskRequest { Title = "t", Tags = tags }).Id;

        var blocked = board.BlockTask(id, "needs user decision");

        Assert.Equal(tags, blocked.Tags);
    }

    [Fact]
    public void UnblockClearsOnlyTheUserDecisionTag()
    {
        var board = OpenBoard();
        var id = board.AddTask(new AddTaskRequest { Title = "t", Tags = ["one"] }).Id;
        _ = board.BlockTask(id, "needs user decision");

        var unblocked = board.Unblock(id);

        Assert.Equal(["one"], unblocked.Tags);
    }

    [Fact]
    public void RetryClearsOnlyTheUserDecisionTag()
    {
        var board = OpenBoard();
        var id = board.AddTask(new AddTaskRequest { Title = "t", Tags = ["one"] }).Id;
        _ = board.BlockTask(id, "needs user decision");

        var retried = board.Retry(id);

        Assert.Equal(["one"], retried.Tags);
    }

    [Fact]
    public void RetryRemovesAUserAddedTagWithTheSameName()
    {
        var board = OpenBoard();
        var id = board.AddTask(new AddTaskRequest { Title = "t", Tags = [FleetValues.NeedsUserDecisionTag] }).Id;

        var retried = board.Retry(id);

        Assert.Empty(retried.Tags);
    }

    private FleetBoard OpenBoard()
    {
        new FleetConfig().Save(_root, TestFiles.FileSystem);
        var factory = new FleetDbContextFactory(_root, create: true);
        factory.EnsureCreated();
        using (var database = factory.Create())
        {
            if (database.GetMeta("next_task") is null)
            {
                database.SetMeta("next_task", "1");
                database.SetMeta("current_iteration", "1");
                database.SaveChanges();
            }
        }

        return TestBoards.Open(_root);
    }

    private string StageBoard()
    {
        var staging = Path.Combine(_root, "staging-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        var staged = Path.Combine(staging, FleetBackupFormat.BoardSnapshotPath);
        File.Copy(BoardPath(), staged);
        return staged;
    }

    private static BackupImportPlan Plan(string staged)
    {
        var bytes = File.ReadAllBytes(staged);
        var entry = new BackupArchiveEntry(FleetBackupFormat.BoardSnapshotPath, bytes);
        return new BackupImportPlan
        {
            Manifest = new BackupManifest
            {
                IncludesConfig = false,
                Entries =
                [
                    new BackupManifestEntry
                    {
                        Path = entry.Path,
                        ByteSize = bytes.LongLength,
                        Sha256 = AttachmentRules.ComputeSha256(bytes),
                    },
                ],
            },
            Entries = [entry],
        };
    }

    private static string ReadTitle(string path, string id)
    {
        using var connection = Open(path);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT title FROM tasks WHERE id = $id";
        _ = command.Parameters.AddWithValue("$id", id);
        return (string)command.ExecuteScalar()!;
    }

    private string BoardPath() => new FleetDbContextFactory(_root, create: true).DatabasePath;

    private string SeedLegacyBoard()
    {
        var id = OpenBoard().AddTask(new AddTaskRequest { Title = "legacy" }).Id;
        SqliteConnection.ClearAllPools();
        using (var connection = Open(BoardPath()))
        {
            Exec(connection, "ALTER TABLE tasks DROP COLUMN tags_json");
        }

        SqliteConnection.ClearAllPools();
        Assert.Equal(0, ColumnCount(BoardPath()));
        return id;
    }

    private static SqliteConnection Open(string path)
    {
        var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        return connection;
    }

    private static void Exec(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        _ = command.ExecuteNonQuery();
    }

    private static int ColumnCount(string path)
    {
        using var connection = Open(path);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM pragma_table_info('tasks') WHERE name = 'tags_json'";
        return Convert.ToInt32(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }
}
