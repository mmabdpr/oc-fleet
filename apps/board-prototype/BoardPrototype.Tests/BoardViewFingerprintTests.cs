using BoardPrototype.Core;

namespace BoardPrototype.Tests;

/// <summary>
/// State-based unit tests for the deterministic view fingerprint used to skip
/// unchanged control-tree rebuilds.
/// </summary>
public sealed class BoardViewFingerprintTests
{
    // Test kind: state-based unit/microtest.
    [Fact]
    public void ComputeIsStableForEqualViews()
    {
        // Arrange
        var snapshot = new BoardSnapshot(
            "/work/demo",
            "demo",
            "summary",
            [
                new BoardColumnSnapshot(
                    "doing",
                    "DOING",
                    [
                        new BoardCardSnapshot(
                            "sample-task-01",
                            "Ship",
                            "S",
                            "standard",
                            10,
                            0,
                            1,
                            [],
                            null,
                            false,
                            false,
                            null,
                            [],
                            "2026-01-01T08:00:00Z",
                            "2026-01-01T12:00:00Z",
                            null,
                            null),
                    ]),
            ]);
        var firstPrint = BoardViewFingerprint.Compute(BoardViewBuilder.Build(snapshot));
        BoardView second = BoardViewBuilder.Build(snapshot);

        // Act
        var secondPrint = BoardViewFingerprint.Compute(second);

        // Assert
        Assert.Equal(firstPrint, secondPrint);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void ComputeChangesWhenVisibleViewStateChanges()
    {
        // Arrange
        var snapshot = new BoardSnapshot("/work/demo", "demo", "summary", []);
        var firstPrint = BoardViewFingerprint.Compute(BoardViewBuilder.Build(snapshot));
        BoardView second = BoardViewBuilder.Build(snapshot, BoardSortModel.Default(), "filter", null, null);

        // Act
        var secondPrint = BoardViewFingerprint.Compute(second);

        // Assert
        Assert.NotEqual(firstPrint, secondPrint);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void ComputeRejectsNullView()
    {
        // Arrange
        BoardView view = null!;

        // Act
        Exception exception = Record.Exception(() => BoardViewFingerprint.Compute(view));

        // Assert
        Assert.IsType<ArgumentNullException>(exception);
    }
}
