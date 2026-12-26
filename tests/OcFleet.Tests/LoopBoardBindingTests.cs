using OcFleet.Core;

namespace OcFleet.Tests;

/// <summary>
/// Contract tests for a loop built without a board source: it must refuse to
/// open the store, so board facts can only come from a caller-bound board.
/// </summary>
public sealed class LoopBoardBindingTests
{
    // Test kind: state-based unit test.
    [Fact]
    public void UnboundBoardSourceRefusesToOpenTheStore()
    {
        // Arrange
        var boards = new UnboundBoards();

        // Act
        FleetException error = Assert.Throws<FleetException>(() => boards.Open("/root"));

        // Assert
        Assert.Equal("board_not_bound", error.Code);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void UnboundBoardProbeRefusesToProbe()
    {
        // Arrange
        var boards = new UnboundBoards();

        // Act
        FleetException error = Assert.Throws<FleetException>(() => boards.HasBoard("/root"));

        // Assert
        Assert.Equal("board_not_bound", error.Code);
    }

    // Test kind: collaboration test.
    [Fact]
    public void BoardlessLoopStatusWithoutBoundReadsFailsInsteadOfOpeningTheBoard()
    {
        // Arrange
        var loop = new FleetLoop(Path.Combine(Path.GetTempPath(), "oc-fleet-unbound-" + Guid.NewGuid().ToString("N")), TestClocks.Real(), TestFiles.FileSystem);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => loop.Status());

        // Assert
        Assert.Equal("board_not_bound", error.Code);
    }
}
