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
    public void RefineReplacesTagsAndOmittedTagsLeaveThemUnchanged()
    {
        var board = OpenBoard();
        var id = board.AddTask(new AddTaskRequest { Title = "t", Tags = ["one"] }).Id;

        _ = board.UpdateTask(id, new UpdateTaskRequest { Title = "renamed" });
        var unchanged = board.GetTask(id).Tags;
        _ = board.UpdateTask(id, new UpdateTaskRequest { Tags = ["Two", "three"] });
        var replaced = board.GetTask(id).Tags;

        Assert.Equal(["one"], unchanged);
        Assert.Equal(["two", "three"], replaced);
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

    [Fact]
    public void ListFiltersByWholeNormalizedTagBeforePagination()
    {
        var board = OpenBoard();
        _ = board.AddTask(new AddTaskRequest { Title = "a", Tags = ["web"] });
        _ = board.AddTask(new AddTaskRequest { Title = "b", Tags = ["webapp"] });
        _ = board.AddTask(new AddTaskRequest { Title = "c", Tags = ["web", "api"] });
        _ = board.AddTask(new AddTaskRequest { Title = "d" });
        _ = board.AddTask(new AddTaskRequest { Title = "e", Tags = ["web"] });

        var all = board.ListTasks(tag: " WEB ").Select(task => task.Title).ToArray();
        var page = board.ListTasks(limit: 1, offset: 1, tag: "web").Select(task => task.Title).ToArray();
        var none = board.ListTasks(tag: "we");

        Assert.Equal(["a", "c", "e"], all);
        Assert.Equal(["c"], page);
        Assert.Empty(none);
    }

    [Fact]
    public void ListRejectsBlankTagFilter()
    {
        var board = OpenBoard();

        var error = Assert.Throws<FleetException>(() => board.ListTasks(tag: " "));

        Assert.Equal("invalid_params", error.Code);
    }

    [Fact]
    public void MalformedStoredTagsReadAsEmpty()
    {
        Assert.Empty(FleetMapping.ParseTags(null));
        Assert.Empty(FleetMapping.ParseTags(""));
        Assert.Empty(FleetMapping.ParseTags("not json"));
        Assert.Empty(FleetMapping.ParseTags("null"));
        Assert.Equal(["x"], FleetMapping.ParseTags("[\"x\"]"));
    }

    // ----------------------------------------------------- SQLite boundary

    [Fact]
    public void LegacyBoardGainsTheColumnOnOpenAndRepeatedOpenIsIdempotent()
    {
        var id = SeedLegacyBoard();

        var first = OpenBoard().GetTask(id);
        var second = OpenBoard().GetTask(id);

        Assert.Empty(first.Tags);
        Assert.Empty(second.Tags);
        Assert.Equal(1, ColumnCount(BoardPath()));
        Assert.Equal("legacy", second.Title);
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
    public void StagedLegacyBoardIsUpgradedForImportAndRestore()
    {
        var id = SeedLegacyBoard();
        var staging = Path.Combine(_root, "staging");
        Directory.CreateDirectory(staging);
        var staged = Path.Combine(staging, FleetBackupFormat.BoardSnapshotPath);
        File.Copy(BoardPath(), staged);

        SqliteBoardImportTarget.MigrateStagedBoard(staging);
        SqliteBoardImportTarget.MigrateStagedBoard(staging);

        Assert.Equal(1, ColumnCount(staged));
        Assert.NotNull(id);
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
