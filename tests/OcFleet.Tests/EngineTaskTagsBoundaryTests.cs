using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using OcFleet.Core;
using OcFleet.Engine;

namespace OcFleet.Tests;

/// <summary>
/// External-boundary integration tests for the engine's board lifecycle on a
/// legacy board that predates task tags: creating the engine upgrades the
/// schema, and the query methods that follow never write to the database.
/// </summary>
public sealed partial class EngineCoverageTests
{
    [Theory]
    [InlineData("list", "{\"tag\":true}")]
    [InlineData("add", "{\"title\":\"x\",\"tags\":\"x\"}")]
    [InlineData("refine", "{\"id\":\"T-0001\",\"tags\":null}")]
    [InlineData("tool", "{\"name\":\"fleet_list\",\"input\":{\"tag\":1}}")]
    [InlineData("tool", "{\"name\":\"fleet_add\",\"input\":{\"title\":\"x\",\"tags\":[1]}}")]
    [InlineData("list", "{\"tag\":\" \"}")]
    [InlineData("list", "{\"tag\":\"\"}")]
    [InlineData("list", "{\"tag\":\"a\\u0001b\"}")]
    [InlineData("list", "{\"tag\":\"a,b\"}")]
    [InlineData("add", "{\"title\":\"x\",\"tags\":[\" \"]}")]
    [InlineData("add", "{\"title\":\"x\",\"tags\":[\"a\\u0001b\"]}")]
    [InlineData("add", "{\"title\":\"x\",\"tags\":[\"a,b\"]}")]
    [InlineData("refine", "{\"id\":\"T-0001\",\"tags\":[\"ok\",\"\\t\"]}")]
    [InlineData("refine", "{\"id\":\"T-0001\",\"tags\":[\"a b\"]}")]
    [InlineData("tool", "{\"name\":\"fleet_list\",\"input\":{\"tag\":\"  \"}}")]
    [InlineData("tool", "{\"name\":\"fleet_add\",\"input\":{\"title\":\"x\",\"tags\":[\"a,b\"]}}")]
    [InlineData("tool", "{\"name\":\"fleet_refine\",\"input\":{\"id\":\"T-0001\",\"tags\":[\" \"]}}")]
    public void MalformedTagInputOnAColdLegacyBoardIsRejectedBeforeTheBoardOpens(string method, string parameters)
    {
        // Arrange
        using var harness = new Harness();
        _ = harness.Dispatch("add", "{\"title\":\"legacy\"}");
        var path = DropTagsColumn(harness);
        IEngine engine = harness.CreateEngine();
        using var document = JsonDocument.Parse(parameters);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => engine.Dispatch(method, document.RootElement));

        // Assert
        Assert.Equal("invalid_params", error.Code);
        Assert.Equal(0, TagsColumnCount(path));
    }

    [Fact]
    public void VerifyOnlyImportOnAColdLegacyBoardNeverOpensTheTarget()
    {
        // Arrange
        using var harness = new Harness();
        _ = harness.Dispatch("add", "{\"title\":\"legacy\"}");
        var path = DropTagsColumn(harness);
        var backup = new VerifyOnlyBackupPort();
        IEngine engine = harness.CreateEngine(backupPorts: _ => backup);
        using var document = JsonDocument.Parse("{\"archive\":\"/imports/a.zip\",\"verify_only\":true}");

        // Act
        _ = engine.Dispatch("import", document.RootElement);

        // Assert
        Assert.Equal(["/imports/a.zip"], backup.Verified);
        Assert.Equal(0, TagsColumnCount(path));
    }

    [Theory]
    [InlineData("list", "{}")]
    [InlineData("board_review_status", "{}")]
    [InlineData("board", "{}")]
    public void QueriesOnABoundBoardExecuteNoSchemaStatements(string method, string parameters)
    {
        // Arrange
        using var harness = new Harness();
        _ = harness.Dispatch("add", "{\"title\":\"legacy\"}");
        _ = harness.Dispatch("list", "{}");
        DropAttachmentsTable(harness);

        // Act
        _ = harness.Dispatch(method, parameters);

        // Assert
        Assert.Equal(0, AttachmentsTableCount(FleetRoot.BoardPath(harness.Root)));
    }

    [Fact]
    public void QueriesAfterInitExecuteNoSchemaStatements()
    {
        // Arrange
        using var harness = new Harness();
        _ = harness.Dispatch("init", "{\"force\":true}");
        DropAttachmentsTable(harness);

        // Act
        _ = harness.Dispatch("list", "{}");

        // Assert
        Assert.Equal(0, AttachmentsTableCount(FleetRoot.BoardPath(harness.Root)));
    }

    [Fact]
    public void FirstQueryOnAColdLegacyBoardUpgradesThroughTheBoardLifecycle()
    {
        // Arrange
        using var harness = new Harness();
        _ = harness.Dispatch("add", "{\"title\":\"legacy\"}");
        var path = DropTagsColumn(harness);
        IEngine engine = harness.CreateEngine();
        using var document = JsonDocument.Parse("{}");

        // Act
        _ = engine.Dispatch("list", document.RootElement);

        // Assert
        Assert.Equal(1, TagsColumnCount(path));
    }

    [Theory]
    [InlineData("status")]
    [InlineData("delivery_list")]
    [InlineData("context")]
    [InlineData("board_tasks")]
    [InlineData("stats")]
    [InlineData("board_review_status")]
    [InlineData("needs_tick")]
    [InlineData("loop_decision")]
    [InlineData("loop_tick")]
    [InlineData("sync_plan")]
    public void EveryBoardBackedQueryOnAColdLegacyBoardUpgradesOnlyThroughTheLifecycleBind(string method)
    {
        // Arrange
        using var harness = new Harness();
        _ = harness.Dispatch("add", "{\"title\":\"legacy\"}");
        var path = DropTagsColumn(harness);
        IEngine engine = harness.CreateEngine();
        using var document = JsonDocument.Parse("{}");

        // Act
        _ = engine.Dispatch(method, document.RootElement);

        // Assert
        Assert.Equal(1, TagsColumnCount(path));
    }

    [Fact]
    public void ReviewStatusReportsTheBoundBoardTaskPresence()
    {
        // Arrange
        using var harness = new Harness();
        _ = harness.Dispatch("add", "{\"title\":\"present\"}");

        // Act
        JsonElement status = Json(harness.Dispatch("board_review_status", "{}"));

        // Assert
        Assert.True(status.GetProperty("due").GetBoolean());
    }

    private sealed class VerifyOnlyBackupPort : IEngineBackupPort, IEngineBackupVerifyPort
    {
        public List<string> Verified { get; } = [];

        public ExportFleetResult Export(string archive, bool includeConfig) =>
            throw new NotSupportedException();

        public VerifyFleetResult Verify(string archive)
        {
            Verified.Add(archive);
            return new VerifyFleetResult
            {
                Archive = archive,
                Schema = FleetBackupFormat.Schema,
                Format = FleetBackupFormat.Format,
                Status = new BackupVerifyStatus { Manifest = "valid", Checksums = "valid", Attachments = "none" },
            };
        }
    }

    private static void DropAttachmentsTable(Harness harness)
    {
        SqliteConnection.ClearAllPools();
        harness.ClearBoardPool();
        using var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder
            {
                DataSource = FleetRoot.BoardPath(harness.Root),
                Pooling = false,
            }.ToString());
        connection.Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "DROP TABLE attachments";
        _ = command.ExecuteNonQuery();
    }

    private static int AttachmentsTableCount(string path)
    {
        SqliteConnection.ClearAllPools();
        using var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE name = 'attachments'";
        return Convert.ToInt32(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    [Theory]
    [InlineData("list")]
    [InlineData("show")]
    public void PublicResponsesReturnAnEmptyTagsArrayForUntaggedTasks(string method)
    {
        // Arrange
        using var harness = new Harness();
        _ = harness.Dispatch("add", "{\"title\":\"plain\"}");

        // Act
        JsonElement result = Json(harness.Dispatch(method, "{\"id\":\"T-0001\"}"));

        // Assert
        JsonElement task = method == "list" ? result[0] : result;
        Assert.Equal(JsonValueKind.Array, task.GetProperty("tags").ValueKind);
        Assert.Equal(0, task.GetProperty("tags").GetArrayLength());
    }

    [Theory]
    [InlineData("{\"title\":\"tagged\",\"tags\":[\"alpha\",\"beta\"]}", new[] { "alpha", "beta" })]
    [InlineData("{\"title\":\"plain\"}", new string[0])]
    public void BoardTasksResponseCarriesTheTagsAddedWithATask(string added, string[] expected)
    {
        // Arrange
        using var harness = new Harness();
        _ = harness.Dispatch("add", added);

        // Act
        JsonElement result = Json(harness.Dispatch("board_tasks", "{}"));

        // Assert
        Assert.True(result[0].TryGetProperty("tags", out JsonElement tags), "board_tasks omits tags");
        Assert.Equal(expected, tags.EnumerateArray().Select(static tag => tag.GetString()));
    }

    private const string DiscoveredExportPlan =
        "{\"provider\":\"github\",\"mode\":\"export\",\"export_new\":true,\"board\":{\"owner\":\"o\",\"repo\":\"r\"}}";

    [Fact]
    public void DiscoveredSyncPlanReadingLocalTasksOpensTheWritableBoardOnlyThroughTheBind()
    {
        // Arrange
        using var harness = new Harness();
        _ = harness.Dispatch("add", "{\"title\":\"legacy\"}");
        var path = DropTagsColumn(harness);
        var opens = new CountingBoardSource();
        IEngine engine = harness.CreateEngine(wrapBoards: opens.Wrap, processes: new GhScriptRunner());
        using var document = JsonDocument.Parse(DiscoveredExportPlan);

        // Act
        JsonElement plan = Json(engine.Dispatch("sync_plan", document.RootElement));

        // Assert
        Assert.Equal("export_new", plan.GetProperty("actions")[0].GetProperty("action").GetString());
        Assert.Equal(1, opens.Count);
        Assert.Equal(1, TagsColumnCount(path));
    }

    [Fact]
    public void SuccessfulNonWaitingTickOpensTheWritableBoardOnlyThroughTheBind()
    {
        // Arrange
        using var harness = new Harness();
        _ = harness.Dispatch("add", "{\"title\":\"legacy\"}");
        var path = DropTagsColumn(harness);
        var opens = new CountingBoardSource();
        IEngine engine = harness.CreateEngine(wrapBoards: opens.Wrap);
        using var document = JsonDocument.Parse("{\"success\":true}");

        // Act
        _ = engine.Dispatch("loop_tick", document.RootElement);

        // Assert
        Assert.Equal(1, opens.Count);
        Assert.Equal(1, TagsColumnCount(path));
    }

    [Theory]
    [InlineData("sync_plan", DiscoveredExportPlan)]
    [InlineData("loop_tick", "{\"success\":true}")]
    public void RoutesOnAnAlreadyBoundBoardExecuteNoSchemaStatements(string method, string parameters)
    {
        // Arrange
        using var harness = new Harness();
        _ = harness.Dispatch("add", "{\"title\":\"legacy\"}");
        IEngine engine = harness.CreateEngine(processes: new GhScriptRunner());
        using var warm = JsonDocument.Parse("{}");
        _ = engine.Dispatch("list", warm.RootElement);
        DropAttachmentsTable(harness);
        using var document = JsonDocument.Parse(parameters);

        // Act
        _ = engine.Dispatch(method, document.RootElement);

        // Assert
        Assert.Equal(0, AttachmentsTableCount(FleetRoot.BoardPath(harness.Root)));
    }

    [Theory]
    [InlineData("{\"success\":false,\"error\":\"boom\"}")]
    [InlineData("{\"success\":true,\"waiting_for_user\":true}")]
    public void BoardFreeTickReportsSucceedOnAnUninitializedRoot(string parameters)
    {
        // Arrange
        using var harness = new Harness();
        SqliteConnection.ClearAllPools();
        harness.ClearBoardPool();
        File.Delete(FleetRoot.BoardPath(harness.Root));
        var opens = new CountingBoardSource();
        IEngine engine = harness.CreateEngine(wrapBoards: opens.Wrap);
        using var document = JsonDocument.Parse(parameters);

        // Act
        JsonElement status = Json(engine.Dispatch("loop_tick", document.RootElement));

        // Assert
        Assert.Equal(0, opens.Count);
        Assert.Equal(JsonValueKind.Object, status.ValueKind);
    }

    [Fact]
    public void EnabledSyncNowDryRunThroughTheProductionPortOpensTheWritableBoardOnceOnAColdBoard()
    {
        // Arrange
        using var harness = new Harness();
        _ = harness.Dispatch("add", "{\"title\":\"legacy\"}");
        var path = DropTagsColumn(harness);
        var opens = new CountingBoardSource();
        IEngine engine = harness.CreateEngine(wrapBoards: opens.Wrap, processes: new GhScriptRunner());
        using var enable = JsonDocument.Parse("{\"provider\":\"github\",\"mode\":\"export\",\"export_new\":true,\"board\":{\"owner\":\"o\",\"repo\":\"r\"},\"confirmed\":true}");
        _ = engine.Dispatch("sync_enable", enable.RootElement);
        using var document = JsonDocument.Parse("{\"dry_run\":true}");

        // Act
        JsonElement run = Json(engine.Dispatch("sync_now", document.RootElement));

        // Assert
        Assert.Equal(JsonValueKind.Object, run.ValueKind);
        Assert.Equal(1, opens.Count);
        Assert.Equal(1, TagsColumnCount(path));
    }

    [Fact]
    public void DueBoardReviewOnAWarmBoardRunsNoSchemaStatements()
    {
        // Arrange
        using var harness = new Harness();
        _ = harness.Dispatch("add", "{\"title\":\"present\"}");
        IEngine engine = harness.CreateEngine();
        using var warm = JsonDocument.Parse("{}");
        _ = engine.Dispatch("list", warm.RootElement);
        DropAttachmentsTable(harness);
        using var document = JsonDocument.Parse("{}");

        // Act
        JsonElement review = Json(engine.Dispatch("board_review", document.RootElement));

        // Assert
        Assert.True(review.GetProperty("created").GetBoolean());
        Assert.Equal(0, AttachmentsTableCount(FleetRoot.BoardPath(harness.Root)));
    }

    [Fact]
    public void BoardReviewCompletionOnAColdLegacyBoardOpensNoWritableBoard()
    {
        // Arrange
        using var harness = new Harness();
        _ = harness.Dispatch("add", "{\"title\":\"legacy\"}");
        var path = DropTagsColumn(harness);
        var opens = new CountingBoardSource();
        IEngine engine = harness.CreateEngine(wrapBoards: opens.Wrap);
        using var document = JsonDocument.Parse("{}");

        // Act
        JsonElement status = Json(engine.Dispatch("board_review_complete", document.RootElement));

        // Assert
        Assert.NotNull(status.GetProperty("last_reviewed_at").GetString());
        Assert.Equal(0, opens.Count);
        Assert.Equal(0, TagsColumnCount(path));
    }

    private sealed class CountingBoardSource : IBoardSource
    {
        private IBoardSource? _inner;

        public int Count { get; private set; }

        public CountingBoardSource Wrap(IBoardSource inner)
        {
            _inner = inner;
            return this;
        }

        public FleetBoard Open(string root)
        {
            Count++;
            return _inner!.Open(root);
        }
    }

    /// <summary>Answers the GitHub CLI calls a discovered issues-fallback plan makes; other commands run for real.</summary>
    private sealed class GhScriptRunner : IProcessRunner
    {
        private readonly IProcessRunner _inner = TestProcesses.Runner();

        public ProcessResult Run(
            string fileName,
            IEnumerable<string> arguments,
            string workingDirectory,
            int timeoutMilliseconds = 120_000,
            IReadOnlyDictionary<string, string?>? environment = null,
            int maxOutputChars = 2_000_000)
        {
            var args = arguments.ToArray();
            if (fileName != "gh")
            {
                return _inner.Run(fileName, args, workingDirectory, timeoutMilliseconds, environment, maxOutputChars);
            }

            return args[0] == "project"
                ? new ProcessResult(0, "{\"projects\":[]}", string.Empty)
                : new ProcessResult(0, "[]", string.Empty);
        }

        public ProcessResult RunShell(
            string command,
            string workingDirectory,
            int timeoutMilliseconds = 120_000,
            IReadOnlyDictionary<string, string?>? environment = null) =>
            _inner.RunShell(command, workingDirectory, timeoutMilliseconds, environment);

        public string? Which(string command) => command == "gh" ? command : _inner.Which(command);
    }

    private static string DropTagsColumn(Harness harness)
    {
        SqliteConnection.ClearAllPools();
        harness.ClearBoardPool();
        var path = FleetRoot.BoardPath(harness.Root);
        using (var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
        {
            connection.Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = "ALTER TABLE tasks DROP COLUMN tags_json";
            _ = command.ExecuteNonQuery();
        }

        SqliteConnection.ClearAllPools();
        return path;
    }

    private static int TagsColumnCount(string path)
    {
        using var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM pragma_table_info('tasks') WHERE name = 'tags_json'";
        return Convert.ToInt32(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }
}
