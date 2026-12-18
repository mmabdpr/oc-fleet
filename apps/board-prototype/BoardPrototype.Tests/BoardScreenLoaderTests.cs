using BoardPrototype.Core;

namespace BoardPrototype.Tests;

/// <summary>
/// Collaboration tests for the screen loader. The loader collaborates only
/// with the owned snapshot read port; the test double is ours and records the
/// single read call.
/// </summary>
public sealed class BoardScreenLoaderTests
{
    // Test kind: collaboration test.
    [Fact]
    public void LoadReadsTheSnapshotOnceAndBuildsTheView()
    {
        // Arrange
        var snapshot = Snapshot();
        var port = new FixedSnapshotReadPort(snapshot);
        var loader = new BoardScreenLoader(port);

        // Act
        var view = loader.Load();

        // Assert
        Assert.Equal(1, port.Calls);
        Assert.Equal("Fleet board — demo", view.Heading);
        Assert.Equal("Doing 1/2 · Ready 0", view.StatusLine);
        Assert.Equal(["doing", "ready"], view.Columns.Select(column => column.AccentKey));
        Assert.Equal("sample-task-01", Assert.Single(view.Columns[0].Cards).Id);
    }

    // Test kind: collaboration test.
    [Fact]
    public void LoadPropagatesTheSnapshotReadFailure()
    {
        // Arrange
        var expected = new SnapshotReadFailureException("board is unavailable");
        var port = new FailingSnapshotReadPort(expected);
        var loader = new BoardScreenLoader(port);

        // Act
        var actual = Record.Exception(() => loader.Load());

        // Assert
        Assert.Same(expected, actual);
    }

    private static BoardSnapshot Snapshot() => new(
        "/work/demo",
        "demo",
        "Doing 1/2 · Ready 0",
        [
            new BoardColumnSnapshot(
                "doing",
                "DOING",
                [
                    new BoardCardSnapshot("sample-task-01", "Ship", "S", "standard", 10, 0, 1, [], null, false, false),
                ]),
            new BoardColumnSnapshot("ready", "READY", []),
        ]);

    private sealed class FixedSnapshotReadPort(BoardSnapshot snapshot) : IBoardSnapshotReadPort
    {
        public int Calls { get; private set; }

        public BoardSnapshot Read()
        {
            Calls++;
            return snapshot;
        }
    }

    private sealed class FailingSnapshotReadPort(SnapshotReadFailureException failure) : IBoardSnapshotReadPort
    {
        public BoardSnapshot Read() => throw failure;
    }

    private sealed class SnapshotReadFailureException(string message) : Exception(message);
}
