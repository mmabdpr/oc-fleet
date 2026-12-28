using BoardPrototype.Core;
using OcFleet.Core;

namespace BoardPrototype.Tests;

/// <summary>
/// Collaboration tests for the owned read-only board client. The client
/// collaborates only with the two owned read ports; the scripted test doubles
/// belong to this test project.
/// </summary>
public sealed class BoardClientTests
{
    // Test kind: collaboration test.
    [Fact]
    public void LoadInitialReadsTheSnapshotOnceAndBuildsTheDefaultView()
    {
        // Arrange
        var snapshots = new ScriptedSnapshotReadPort(Snapshot());
        var details = new ScriptedDetailReadPort();
        var client = new BoardClient(snapshots, details);

        // Act
        BoardView view = client.LoadInitial();

        // Assert
        Assert.Equal(1, snapshots.ReadCalls);
        Assert.Equal("Fleet board — demo", view.Heading);
        Assert.Equal(3, view.Columns.Sum(column => column.Count));
        Assert.False(view.HasFilter);
        Assert.Null(view.Detail);
        Assert.Null(view.Error);
    }

    // Test kind: collaboration test.
    [Fact]
    public void LoadInitialPropagatesBoardReadFailure()
    {
        // Arrange
        var snapshots = new ScriptedSnapshotReadPort(
            new FleetException("board unavailable", "board_read_failed"));
        var details = new ScriptedDetailReadPort();
        var client = new BoardClient(snapshots, details);

        // Act
        Exception exception = Record.Exception(() => client.LoadInitial());

        // Assert
        FleetException failure = Assert.IsType<FleetException>(exception);
        Assert.Equal("board unavailable", failure.Message);
    }

    // Test kind: collaboration test.
    [Fact]
    public void LoadInitialMapsInfrastructureFailureToABoardReadFailure()
    {
        // Arrange
        var snapshots = new ScriptedSnapshotReadPort(new IOException("disk unavailable"));
        var details = new ScriptedDetailReadPort();
        var client = new BoardClient(snapshots, details);

        // Act
        Exception exception = Record.Exception(() => client.LoadInitial());

        // Assert
        FleetException failure = Assert.IsType<FleetException>(exception);
        Assert.Equal("board read failed: disk unavailable", failure.Message);
        Assert.Equal("board_read_failed", failure.Code);
    }

    // Test kind: collaboration test.
    [Fact]
    public void LoadInitialPropagatesOutOfMemoryFailure()
    {
        // Arrange
        Exception failure = NewOutOfMemoryException();
        var snapshots = new ScriptedSnapshotReadPort(failure);
        var details = new ScriptedDetailReadPort();
        var client = new BoardClient(snapshots, details);

        // Act
        Exception exception = Record.Exception(() => client.LoadInitial());

        // Assert
        Assert.Same(failure, exception);
    }

    // Test kind: collaboration test.
    [Fact]
    public void InteractionBeforeLoadFailsExplicitly()
    {
        // Arrange
        var client = new BoardClient(new ScriptedSnapshotReadPort(), new ScriptedDetailReadPort());

        // Act
        Exception exception = Record.Exception(() => client.SetFilter("alpha"));

        // Assert
        InvalidOperationException failure = Assert.IsType<InvalidOperationException>(exception);
        Assert.Contains("not been loaded", failure.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test.
    [Fact]
    public void SetFilterFiltersVisibleCardsWithoutChangingTheSnapshot()
    {
        // Arrange
        BoardClient client = LoadedClient();

        // Act
        BoardView view = client.SetFilter("alpha");

        // Assert
        Assert.True(view.HasFilter);
        Assert.Equal("alpha", view.FilterQuery);
        Assert.Equal(1, view.Columns[0].Count);
        Assert.Equal("sample-task-01", Assert.Single(view.Columns[0].Cards).Id);
        Assert.Equal(0, view.Columns[1].Count);
        Assert.Equal(0, view.Columns[2].Count);
    }

    // Test kind: collaboration test.
    [Fact]
    public void SetFilterNullClearsTheActiveFilter()
    {
        // Arrange
        BoardClient client = LoadedClient();
        _ = client.SetFilter("alpha");

        // Act
        BoardView view = client.SetFilter(null);

        // Assert
        Assert.False(view.HasFilter);
        Assert.Equal(string.Empty, view.FilterQuery);
        Assert.Equal(2, view.Columns[0].Count);
        Assert.Equal(1, view.Columns[1].Count);
        Assert.Equal(0, view.Columns[2].Count);
    }

    // Test kind: collaboration test.
    [Fact]
    public void ClearFilterResetsTheActiveFilter()
    {
        // Arrange
        BoardClient client = LoadedClient();
        _ = client.SetFilter("beta");

        // Act
        BoardView view = client.ClearFilter();

        // Assert
        Assert.False(view.HasFilter);
        Assert.Equal(string.Empty, view.FilterQuery);
        Assert.Equal(3, view.Columns.Sum(column => column.Count));
    }

    // Test kind: collaboration test.
    [Fact]
    public void ChooseSharedSortAppliesAChoiceAcrossAllColumns()
    {
        // Arrange
        BoardClient client = LoadedClient();

        // Act
        BoardView view = client.ChooseSharedSort("completed", "asc");

        // Assert
        Assert.True(view.SyncEnabled);
        Assert.Equal("Sort: Completed Asc ↑", view.SortSummary);
        Assert.Equal(["Sort In progress", "Sort Ready", "Sort Review"], view.Columns.Select(column => column.SortDialogTitle));
        Assert.All(view.Columns, column =>
        {
            Assert.Equal("Completed", column.SortLabel);
            Assert.Equal("Asc ↑", column.SortDirectionHint);
        });
    }

    // Test kind: collaboration test.
    [Fact]
    public void ChooseSharedSortDefaultClearsSorting()
    {
        // Arrange
        BoardClient client = LoadedClient();
        _ = client.ChooseSharedSort("priority", "asc");

        // Act
        BoardView view = client.ChooseSharedSort("default");

        // Assert
        Assert.Equal("Sort: Default order", view.SortSummary);
        Assert.All(view.Columns, column =>
        {
            Assert.Equal("Sort", column.SortLabel);
            Assert.Equal(string.Empty, column.SortDirectionHint);
        });
    }

    // Test kind: collaboration test.
    [Fact]
    public void ChooseSortAppliesTheSelectedSortAndDirection()
    {
        // Arrange
        BoardClient client = LoadedClient();

        // Act
        BoardView view = client.ChooseSort("doing", "priority", "asc");

        // Assert
        Assert.Equal("Sort: Priority Asc ↑", view.SortSummary);
        Assert.Equal(["sample-task-02", "sample-task-01"], view.Columns[0].Cards.Select(card => card.Id));
    }

    // Test kind: collaboration test.
    [Fact]
    public void ChooseSortDefaultRestoresOriginalOrder()
    {
        // Arrange
        BoardClient client = LoadedClient();
        _ = client.ChooseSort("doing", "priority");

        // Act
        BoardView view = client.ChooseSort("doing", "default");

        // Assert
        Assert.Equal("Sort: Default order", view.SortSummary);
        Assert.Equal(["sample-task-01", "sample-task-02"], view.Columns[0].Cards.Select(card => card.Id));
    }

    // Test kind: collaboration test.
    [Fact]
    public void ChooseSortWithoutDirectionUsesTheSharedDefaultDirection()
    {
        // Arrange
        BoardClient client = LoadedClient();

        // Act
        BoardView view = client.ChooseSort("doing", "title");

        // Assert
        Assert.Equal("Sort: Title Asc ↑", view.SortSummary);
        Assert.Equal(["sample-task-01", "sample-task-02"], view.Columns[0].Cards.Select(card => card.Id));
    }

    // Test kind: collaboration test.
    [Fact]
    public void FlipSortReversesTheActiveSort()
    {
        // Arrange
        BoardClient client = LoadedClient();

        // Act
        BoardView view = client.FlipSort("doing");

        // Assert
        Assert.Equal("Sort: Last changed Asc ↑", view.SortSummary);
        Assert.Equal(["sample-task-02", "sample-task-01"], view.Columns[0].Cards.Select(card => card.Id));
    }

    // Test kind: collaboration test.
    [Fact]
    public void ToggleSyncTurnsOffSharedSorting()
    {
        // Arrange
        BoardClient client = LoadedClient();

        // Act
        BoardView view = client.ToggleSync();

        // Assert
        Assert.False(view.SyncEnabled);
        Assert.Equal("Link sorts: off", view.SyncLabel);
    }

    // Test kind: collaboration test.
    [Fact]
    public void OpenDetailLoadsTheTaskDetailAndClearsErrors()
    {
        // Arrange
        var details = new ScriptedDetailReadPort(Detail("sample-task-01", "Alpha detail"));
        BoardClient client = LoadedClient(details: details);

        // Act
        BoardView view = client.OpenDetail("sample-task-01");

        // Assert
        Assert.Equal(["sample-task-01"], details.TaskIds);
        Assert.Equal("sample-task-01", view.Detail!.Id);
        Assert.Equal("Alpha detail", view.Detail.Title);
        Assert.Null(view.Error);
    }

    // Test kind: collaboration test.
    [Fact]
    public void OpenDetailFailureShowsErrorAndClearsAnyStaleDetail()
    {
        // Arrange
        var details = new ScriptedDetailReadPort(
            Detail("sample-task-01", "First detail"),
            new FleetException("unknown task missing", "unknown_task"));
        BoardClient client = LoadedClient(details: details);
        _ = client.OpenDetail("sample-task-01");

        // Act
        BoardView view = client.OpenDetail("sample-task-02");

        // Assert
        Assert.Null(view.Detail);
        Assert.Equal("unknown task missing", view.Error);
    }

    // Test kind: collaboration test.
    [Fact]
    public void OpenDetailMapsUnexpectedFailureToErrorAndClearsAnyStaleDetail()
    {
        // Arrange
        var details = new ScriptedDetailReadPort(
            Detail("sample-task-01", "First detail"),
            new UnexpectedDetailFailureException("detail renderer crashed"));
        BoardClient client = LoadedClient(details: details);
        _ = client.OpenDetail("sample-task-01");

        // Act
        BoardView view = client.OpenDetail("sample-task-02");

        // Assert
        Assert.Null(view.Detail);
        Assert.Equal("board read failed: detail renderer crashed", view.Error);
    }

    // Test kind: collaboration test.
    [Fact]
    public void OpenDetailPropagatesOutOfMemoryFailure()
    {
        // Arrange
        Exception failure = NewOutOfMemoryException();
        var details = new ScriptedDetailReadPort(failure);
        BoardClient client = LoadedClient(details: details);

        // Act
        Exception exception = Record.Exception(() => client.OpenDetail("sample-task-01"));

        // Assert
        Assert.Same(failure, exception);
    }

    // Test kind: collaboration test.
    [Fact]
    public void CloseDetailClearsTheSelectedDetail()
    {
        // Arrange
        BoardClient client = LoadedClient(details: new ScriptedDetailReadPort(Detail("sample-task-01", "Alpha detail")));
        _ = client.OpenDetail("sample-task-01");

        // Act
        BoardView view = client.CloseDetail();

        // Assert
        Assert.Null(view.Detail);
        Assert.Null(view.Error);
    }

    // Test kind: collaboration test.
    [Fact]
    public void RefreshReloadsSnapshotDetailAndClearsAPreviousError()
    {
        // Arrange
        var snapshots = new ScriptedSnapshotReadPort(
            Snapshot(),
            new FleetException("board offline", "board_read_failed"),
            Snapshot(title: "Updated alpha"));
        var details = new ScriptedDetailReadPort(
            Detail("sample-task-01", "Alpha detail"),
            Detail("sample-task-01", "Alpha refreshed detail"));
        var client = new BoardClient(snapshots, details);
        _ = client.LoadInitial();
        _ = client.OpenDetail("sample-task-01");
        _ = client.Refresh();

        // Act
        BoardView view = client.Refresh();

        // Assert
        Assert.Null(view.Error);
        Assert.Equal("Alpha refreshed detail", view.Detail!.Title);
        Assert.Equal("Updated alpha", view.Columns[0].Cards[0].Title);
        Assert.Equal(3, snapshots.ReadCalls);
    }

    // Test kind: collaboration test.
    [Fact]
    public void RefreshFailureKeepsTheLastGoodBoardAndShowsTheError()
    {
        // Arrange
        var snapshots = new ScriptedSnapshotReadPort(
            Snapshot(),
            new FleetException("board offline", "board_read_failed"));
        BoardClient client = LoadedClient(snapshots: snapshots);

        // Act
        BoardView view = client.Refresh();

        // Assert
        Assert.Equal("board offline", view.Error);
        Assert.Equal(3, view.Columns.Sum(column => column.Count));
        Assert.Equal(2, snapshots.ReadCalls);
    }

    // Test kind: collaboration test.
    [Fact]
    public void RefreshPropagatesOutOfMemoryDetailFailure()
    {
        // Arrange
        var failure = NewOutOfMemoryException();
        var snapshots = new ScriptedSnapshotReadPort(Snapshot(), Snapshot());
        var details = new ScriptedDetailReadPort(Detail("sample-task-01", "Alpha detail"), failure);
        var client = new BoardClient(snapshots, details);
        _ = client.LoadInitial();
        _ = client.OpenDetail("sample-task-01");

        // Act
        var exception = Record.Exception(() => client.Refresh());

        // Assert
        Assert.Same(failure, exception);
    }

    // Test kind: collaboration test.
    [Fact]
    public void RefreshSnapshotFailureKeepsTheSelectedDetailWithTheError()
    {
        // Arrange
        var snapshots = new ScriptedSnapshotReadPort(
            Snapshot(),
            new FleetException("board offline", "board_read_failed"));
        var details = new ScriptedDetailReadPort(Detail("sample-task-01", "Alpha detail"));
        var client = new BoardClient(snapshots, details);
        _ = client.LoadInitial();
        _ = client.OpenDetail("sample-task-01");

        // Act
        BoardView view = client.Refresh();

        // Assert
        Assert.Equal("Alpha detail", view.Detail!.Title);
        Assert.Equal("board offline", view.Error);
        Assert.Equal(3, view.Columns.Sum(column => column.Count));
    }

    // Test kind: collaboration test.
    [Fact]
    public void RefreshClearsDetailWhenTheSelectedTaskDisappears()
    {
        // Arrange
        var snapshots = new ScriptedSnapshotReadPort(
            Snapshot(),
            Snapshot(includeTask: false));
        var details = new ScriptedDetailReadPort(Detail("sample-task-01", "Alpha detail"));
        var client = new BoardClient(snapshots, details);
        _ = client.LoadInitial();
        _ = client.OpenDetail("sample-task-01");

        // Act
        BoardView view = client.Refresh();

        // Assert
        Assert.Null(view.Detail);
        Assert.Null(view.Error);
        Assert.Equal(1, view.Columns[0].Count);
    }

    // Test kind: collaboration test.
    [Fact]
    public void RefreshClearsStaleDetailWhenDetailReloadFails()
    {
        // Arrange
        var snapshots = new ScriptedSnapshotReadPort(
            Snapshot(),
            Snapshot(title: "Updated alpha"));
        var details = new ScriptedDetailReadPort(
            Detail("sample-task-01", "Alpha detail"),
            new FleetException("task metadata unavailable", "detail_read_failed"));
        var client = new BoardClient(snapshots, details);
        _ = client.LoadInitial();
        _ = client.OpenDetail("sample-task-01");

        // Act
        BoardView view = client.Refresh();

        // Assert
        Assert.Null(view.Detail);
        Assert.Equal("task metadata unavailable", view.Error);
        Assert.Equal("Updated alpha", view.Columns[0].Cards[0].Title);
    }

    // Test kind: collaboration test.
    [Fact]
    public void RefreshClearsStaleDetailWhenDetailReloadFailsWithInfrastructureError()
    {
        // Arrange
        var snapshots = new ScriptedSnapshotReadPort(
            Snapshot(),
            Snapshot(title: "Updated alpha"));
        var details = new ScriptedDetailReadPort(
            Detail("sample-task-01", "Alpha detail"),
            new IOException("detail file unavailable"));
        var client = new BoardClient(snapshots, details);
        _ = client.LoadInitial();
        _ = client.OpenDetail("sample-task-01");

        // Act
        BoardView view = client.Refresh();

        // Assert
        Assert.Null(view.Detail);
        Assert.Equal("board read failed: detail file unavailable", view.Error);
        Assert.Equal("Updated alpha", view.Columns[0].Cards[0].Title);
    }

    // Test kind: collaboration test.
    [Fact]
    public void RefreshMapsUnexpectedSnapshotFailureWhileKeepingTheLastGoodBoard()
    {
        // Arrange
        var failure = new UnexpectedSnapshotFailureException("snapshot parser crashed");
        var snapshots = new ScriptedSnapshotReadPort(Snapshot(), failure);
        BoardClient client = LoadedClient(snapshots: snapshots);

        // Act
        BoardView view = client.Refresh();

        // Assert
        Assert.Equal("board read failed: snapshot parser crashed", view.Error);
        Assert.Equal(3, view.Columns.Sum(column => column.Count));
    }

    // Test kind: collaboration test.
    [Fact]
    public void RefreshPropagatesOutOfMemorySnapshotFailure()
    {
        // Arrange
        Exception failure = NewOutOfMemoryException();
        var snapshots = new ScriptedSnapshotReadPort(Snapshot(), failure);
        BoardClient client = LoadedClient(snapshots: snapshots);

        // Act
        Exception exception = Record.Exception(() => client.Refresh());

        // Assert
        Assert.Same(failure, exception);
    }

    // Test kind: collaboration test.
    [Fact]
    public void ChooseSortOnATerminalLanePropagatesAcrossLinkedColumns()
    {
        // Arrange
        BoardClient client = LoadedClient(
            snapshots: new ScriptedSnapshotReadPort(TerminalSnapshot()));

        // Act
        BoardView view = client.ChooseSort("cancelled", "priority", "asc");

        // Assert
        Assert.True(view.SyncEnabled);
        Assert.Equal("Sort: Priority Asc ↑", view.SortSummary);
        Assert.All(view.Columns, column =>
        {
            Assert.Equal("Priority", column.SortLabel);
            Assert.Equal("Asc ↑", column.SortDirectionHint);
        });
        Assert.Equal(
            ["sample-task-06", "sample-task-07"],
            view.Columns[1].Cards.Select(card => card.Id));
        Assert.Equal(
            ["sample-task-09", "sample-task-08"],
            view.Columns[2].Cards.Select(card => card.Id));
    }

    // Test kind: collaboration test.
    [Fact]
    public void ChooseSortOnATerminalLaneStaysLocalWhenSortsAreUnlinked()
    {
        // Arrange
        BoardClient client = LoadedClient(
            snapshots: new ScriptedSnapshotReadPort(TerminalSnapshot()));
        _ = client.ToggleSync();

        // Act
        BoardView view = client.ChooseSort("archived", "title");

        // Assert
        Assert.False(view.SyncEnabled);
        Assert.Equal("Sort: Title Asc ↑", view.SortSummary);
        Assert.Equal("Last changed", view.Columns[0].SortLabel);
        Assert.Equal("Last changed", view.Columns[1].SortLabel);
        Assert.Equal("Title", view.Columns[2].SortLabel);
        Assert.Equal("Asc ↑", view.Columns[2].SortDirectionHint);
        Assert.Equal(
            ["sample-task-09", "sample-task-08"],
            view.Columns[2].Cards.Select(card => card.Id));
        Assert.Equal(
            ["sample-task-06", "sample-task-07"],
            view.Columns[1].Cards.Select(card => card.Id));
    }

    private static BoardClient LoadedClient(
        ScriptedSnapshotReadPort? snapshots = null,
        ScriptedDetailReadPort? details = null)
    {
        var client = new BoardClient(
            snapshots ?? new ScriptedSnapshotReadPort(Snapshot()),
            details ?? new ScriptedDetailReadPort());
        _ = client.LoadInitial();
        return client;
    }

    private static BoardSnapshot Snapshot(string title = "Alpha task", bool includeTask = true)
    {
        var doing = new List<BoardCardSnapshot>();
        if (includeTask)
        {
            doing.Add(Card("sample-task-01", title, priority: 20, owner: "worker-a", updatedAt: "2026-01-01T12:00:00Z"));
        }

        doing.Add(Card("sample-task-02", "Beta task", priority: 10, owner: "worker-b", updatedAt: "2026-01-01T09:00:00Z"));
        return new BoardSnapshot(
            "/work/demo",
            "demo",
            "summary",
            [
                new BoardColumnSnapshot("doing", "DOING", doing),
                new BoardColumnSnapshot("ready", "READY", [Card("sample-task-03", "Gamma task", priority: 30, owner: "worker-c", updatedAt: "2026-01-01T10:00:00Z")]),
                new BoardColumnSnapshot("review", "REVIEW", []),
            ]);
    }

    private static BoardSnapshot TerminalSnapshot() =>
        new(
            "/work/demo",
            "demo",
            "summary",
            [
                new BoardColumnSnapshot(
                    "doing",
                    "DOING",
                    [Card("sample-task-01", "Doing task", priority: 20, owner: "worker-a", updatedAt: "2026-01-01T12:00:00Z")]),
                new BoardColumnSnapshot(
                    "cancelled",
                    "CANCELLED",
                    [
                        Card("sample-task-06", "Cancelled first", priority: 10, owner: "worker-a", updatedAt: "2026-01-01T12:00:00Z"),
                        Card("sample-task-07", "Cancelled second", priority: 30, owner: "worker-b", updatedAt: "2026-01-01T11:00:00Z"),
                    ]),
                new BoardColumnSnapshot(
                    "archived",
                    "ARCHIVED",
                    [
                        Card("sample-task-08", "Archived beta", priority: 40, owner: "worker-a", updatedAt: "2026-01-01T10:00:00Z"),
                        Card("sample-task-09", "Archived alpha", priority: 5, owner: "worker-b", updatedAt: "2026-01-01T09:00:00Z"),
                    ]),
            ]);

    private static BoardCardSnapshot Card(
        string id,
        string title,
        int priority,
        string owner,
        string updatedAt) =>
        new(
            id,
            title,
            "S",
            "standard",
            priority,
            0,
            1,
            [],
            null,
            false,
            false,
            owner,
            [],
            "2026-01-01T08:00:00Z",
            updatedAt,
            null,
            null);

    private static BoardTaskDetailSnapshot Detail(string id, string title) =>
        new(
            id,
            title,
            "doing",
            "S",
            "standard",
            10,
            null,
            "worker-a",
            null,
            "2026-01-01T08:00:00Z",
            "2026-01-01T12:00:00Z",
            null,
            null,
            null,
            null,
            null,
            [],
            0,
            null,
            string.Empty,
            string.Empty,
            string.Empty,
            [],
            [],
            [],
            [],
            [],
            [],
            null);

    private sealed class ScriptedSnapshotReadPort(params object[] responses) : IBoardSnapshotReadPort
    {
        private readonly Queue<object> responses = new(responses);

        public int ReadCalls { get; private set; }

        public BoardSnapshot Read()
        {
            ReadCalls++;
            var response = responses.Dequeue();
            if (response is Exception exception)
            {
                throw exception;
            }

            return (BoardSnapshot)response;
        }
    }

    private sealed class ScriptedDetailReadPort(params object[] responses) : IBoardTaskDetailReadPort
    {
        private readonly Queue<object> responses = new(responses);

        public List<string> TaskIds { get; } = [];

        public BoardTaskDetailSnapshot Read(string taskId)
        {
            TaskIds.Add(taskId);
            var response = responses.Dequeue();
            if (response is Exception exception)
            {
                throw exception;
            }

            return (BoardTaskDetailSnapshot)response;
        }
    }

    private static Exception NewOutOfMemoryException() =>
        (OutOfMemoryException)Activator.CreateInstance(typeof(OutOfMemoryException), "memory exhausted")!;

    public sealed class UnexpectedDetailFailureException(string message) : Exception(message);

    public sealed class UnexpectedSnapshotFailureException(string message) : Exception(message);
}
