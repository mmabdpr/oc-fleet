using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using OcFleet.Core;

namespace OcFleet.Tests;

/// <summary>
/// External-boundary integration tests for the engine's board lifecycle on a
/// legacy board that predates task tags: creating the engine upgrades the
/// schema, and the query methods that follow never write to the database.
/// </summary>
public sealed partial class EngineCoverageTests
{
    [Fact]
    public void CreatingTheEngineUpgradesALegacyBoardBeforeAnyRequest()
    {
        // Arrange
        using var harness = new Harness();
        _ = harness.Dispatch("add", "{\"title\":\"legacy\"}");
        var path = DropTagsColumn(harness);

        // Act
        _ = harness.CreateEngine();

        // Assert
        Assert.Equal(1, TagsColumnCount(path));
    }

    [Theory]
    [InlineData("list", "{}")]
    [InlineData("show", "{\"id\":\"T-0001\"}")]
    public void QueriesOnAnOpenedLegacyBoardNeverWriteTheDatabase(string method, string parameters)
    {
        // Arrange
        using var harness = new Harness();
        _ = harness.Dispatch("add", "{\"title\":\"legacy\"}");
        var path = DropTagsColumn(harness);
        var engine = harness.CreateEngine();
        SqliteConnection.ClearAllPools();
        var before = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
        using var document = JsonDocument.Parse(parameters);

        // Act
        var result = engine.Dispatch(method, document.RootElement);

        // Assert
        SqliteConnection.ClearAllPools();
        Assert.Equal(before, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))));
        Assert.NotNull(result);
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
