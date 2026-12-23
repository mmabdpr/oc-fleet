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
        var engine = harness.CreateEngine();
        using var document = JsonDocument.Parse(parameters);

        // Act
        var error = Assert.Throws<FleetException>(() => engine.Dispatch(method, document.RootElement));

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
        var engine = harness.CreateEngine(backupPorts: _ => backup);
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
        var engine = harness.CreateEngine();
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
        var engine = harness.CreateEngine();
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
        var status = Json(harness.Dispatch("board_review_status", "{}"));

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
        using var command = connection.CreateCommand();
        command.CommandText = "DROP TABLE attachments";
        _ = command.ExecuteNonQuery();
    }

    private static int AttachmentsTableCount(string path)
    {
        SqliteConnection.ClearAllPools();
        using var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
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
        var result = Json(harness.Dispatch(method, "{\"id\":\"T-0001\"}"));

        // Assert
        var task = method == "list" ? result[0] : result;
        Assert.Equal(JsonValueKind.Array, task.GetProperty("tags").ValueKind);
        Assert.Equal(0, task.GetProperty("tags").GetArrayLength());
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
            using var command = connection.CreateCommand();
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
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM pragma_table_info('tasks') WHERE name = 'tags_json'";
        return Convert.ToInt32(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }
}
