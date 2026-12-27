using BoardPrototype.Core;
using Microsoft.Data.Sqlite;
using OcFleet.Core;

namespace BoardPrototype.Tests;

/// <summary>
/// Contract tests for the read-only composition root. They assemble the real
/// SQLite board source, query handler, adapters, and client, then assert the
/// view semantics, detail semantics, explicit schema dependency, and that
/// loading a current-schema board leaves every file byte-identical.
/// </summary>
public sealed class BoardReadCompositionContractTests
{
    // Test kind: contract test.
    [Fact]
    public void LoadProjectsTheFixtureBoardThroughTheRealCompositionRoot()
    {
        // Arrange
        using var temp = new TestBoardRoot();
        temp.SeedWithFixture();

        // Act
        BoardView view = BoardReadComposition.Create(temp.Root).Client.LoadInitial();

        // Assert
        Assert.Equal(Path.GetFileName(temp.Root), view.BoardName);
        Assert.Equal(8, view.Columns.Count);
        Assert.Equal(10, view.Columns.Sum(column => column.Count));
        Assert.Equal(
            ["doing", "ready", "review", "blocked", "backlog", "done", "cancelled", "archived"],
            view.Columns.Select(column => column.AccentKey));
        Assert.Equal([0, 0], view.Columns.Skip(6).Select(column => column.Count));
        Assert.Contains(
            view.Columns.SelectMany(column => column.Cards),
            card => card.Id == "example-task-01");
        Assert.All(
            view.Columns.SelectMany(column => column.Cards),
            card => Assert.StartsWith("example-task-", card.Id, StringComparison.Ordinal));
    }

    // Test kind: contract test.
    [Fact]
    public void LoadLeavesTheRealBoardDirectoryByteIdentical()
    {
        // Arrange
        using var temp = new TestBoardRoot();
        temp.SeedWithFixture();
        var before = temp.DirectorySnapshot();

        // Act
        BoardView view = BoardReadComposition.Create(temp.Root).Client.LoadInitial();

        // Assert
        Assert.Equal(10, view.Columns.Sum(column => column.Count));
        Assert.Equal(before, temp.DirectorySnapshot());
    }

    // Test kind: contract test.
    [Fact]
    public void OpenDetailProjectsTheFixtureTaskAndLeavesFilesByteIdentical()
    {
        // Arrange
        using var temp = new TestBoardRoot();
        temp.SeedWithFixture();
        BoardClient client = BoardReadComposition.Create(temp.Root).Client;
        _ = client.LoadInitial();
        var before = temp.DirectorySnapshot();

        // Act
        BoardView view = client.OpenDetail("example-task-05");

        // Assert
        Assert.Equal("example-task-05", view.Detail!.Id);
        Assert.Equal("review", view.Detail.Status);
        Assert.Contains(view.Detail.Sections, section => section.Key == "reviews");
        Assert.Equal(before, temp.DirectorySnapshot());
    }

    // Test kind: contract test.
    [Fact]
    public void CreateOnEmptyRootThrowsWithoutCreatingBoardFiles()
    {
        // Arrange
        using var temp = new TestBoardRoot();
        var before = temp.DirectorySnapshot();

        // Act
        Exception exception = Record.Exception(() => BoardReadComposition.Create(temp.Root));

        // Assert
        FleetException failure = Assert.IsType<FleetException>(exception);
        Assert.Contains("no fleet board", failure.Message, StringComparison.Ordinal);
        Assert.Equal(before, temp.DirectorySnapshot());
    }

    // Test kind: contract test.
    [Fact]
    public void RefreshAfterTheBoardFileDisappearsKeepsTheLastGoodViewAndDoesNotRecreateIt()
    {
        // Arrange
        using var temp = new TestBoardRoot();
        temp.SeedWithFixture();
        BoardClient client = BoardReadComposition.Create(temp.Root).Client;
        _ = client.LoadInitial();
        var boardPath = FleetRoot.BoardPath(temp.Root);
        File.Delete(boardPath);

        // Act
        BoardView view = client.Refresh();

        // Assert
        Assert.Contains("no fleet board", view.Error, StringComparison.Ordinal);
        Assert.Equal(10, view.Columns.Sum(column => column.Count));
        Assert.False(File.Exists(boardPath));
    }

    // Test kind: contract test.
    [Fact]
    public void DetailReadAfterTheBoardFileDisappearsFailsWithoutRecreatingIt()
    {
        // Arrange
        using var temp = new TestBoardRoot();
        temp.SeedWithFixture();
        BoardClient client = BoardReadComposition.Create(temp.Root).Client;
        _ = client.LoadInitial();
        var boardPath = FleetRoot.BoardPath(temp.Root);
        File.Delete(boardPath);

        // Act
        BoardView view = client.OpenDetail("example-task-05");

        // Assert
        Assert.Null(view.Detail);
        Assert.Contains("no fleet board", view.Error, StringComparison.Ordinal);
        Assert.False(File.Exists(boardPath));
    }

    // Test kind: contract test.
    [Fact]
    public void CreateOnAnOlderSchemaReconcilesTheExplicitCoreSchemaDependency()
    {
        // Arrange
        using var temp = new TestBoardRoot();
        temp.SeedWithFixture();
        using (var connection = new SqliteConnection($"Data Source={FleetRoot.BoardPath(temp.Root)}"))
        {
            connection.Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = "DROP TABLE \"attachments\"; DROP INDEX IF EXISTS \"idx_attachments_task\";";
            command.ExecuteNonQuery();
        }

        // Act
        BoardView view = BoardReadComposition.Create(temp.Root).Client.LoadInitial();

        // Assert
        Assert.Equal(10, view.Columns.Sum(column => column.Count));
        using (var connection = new SqliteConnection($"Data Source={FleetRoot.BoardPath(temp.Root)}"))
        {
            connection.Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'attachments';";
            Assert.Equal(1L, Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture));
        }
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void CreateRejectsNullRoot()
    {
        // Arrange
        const string root = null!;

        // Act
        Exception exception = Record.Exception(() => BoardReadComposition.Create(root));

        // Assert
        Assert.IsType<ArgumentNullException>(exception);
    }
}
