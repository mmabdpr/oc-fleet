using BoardPrototype.Core;

namespace BoardPrototype.Tests;

/// <summary>
/// Contract tests for the read-only composition root. They assemble the real
/// SQLite board source, query handler, snapshot adapter, loader, and view
/// builder, then assert the view semantics and that opening/loading the board
/// leaves every file in the board directory byte-identical.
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
        var view = BoardReadComposition.Create(temp.Root).Loader.Load();

        // Assert
        Assert.Equal(Path.GetFileName(temp.Root), view.BoardName);
        Assert.Equal(6, view.Columns.Count);
        Assert.Equal(10, view.Columns.Sum(column => column.Count));
        Assert.Equal(
            ["doing", "ready", "review", "blocked", "backlog", "done"],
            view.Columns.Select(column => column.AccentKey));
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
        var view = BoardReadComposition.Create(temp.Root).Loader.Load();

        // Assert
        Assert.Equal(10, view.Columns.Sum(column => column.Count));
        Assert.Equal(before, temp.DirectorySnapshot());
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void CreateRejectsNullRoot()
    {
        // Arrange
        string root = null!;

        // Act
        var exception = Record.Exception(() => BoardReadComposition.Create(root));

        // Assert
        Assert.IsType<ArgumentNullException>(exception);
    }
}
