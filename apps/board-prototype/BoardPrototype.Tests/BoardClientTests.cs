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
    public void FilterBeforeLoadRendersTheLoadingPlaceholderAndKeepsTheFilter()
    {
        // Arrange
        var client = new BoardClient(new ScriptedSnapshotReadPort(), new ScriptedDetailReadPort());

        // Act
        BoardView view = client.SetFilter("alpha");

        // Assert
        Assert.Equal("Reading board…", view.StatusLine);
        Assert.True(view.HasFilter);
        Assert.Equal("alpha", view.FilterQuery);
        Assert.Empty(view.Columns);
        Assert.Null(view.Error);
    }

    // Test kind: collaboration test.
    [Fact]
    public void RefreshBeforeLoadDoesNotReadTheSnapshot()
    {
        // Arrange
        var snapshots = new ScriptedSnapshotReadPort();
        var client = new BoardClient(snapshots, new ScriptedDetailReadPort());

        // Act
        BoardView view = client.Refresh();

        // Assert
        Assert.Equal(0, snapshots.ReadCalls);
        Assert.Equal("Reading board…", view.StatusLine);
        Assert.Empty(view.Columns);
    }

    // Test kind: collaboration test.
    [Fact]
    public void OpenDetailBeforeLoadReportsAFailurePlaceholderInsteadOfThrowing()
    {
        // Arrange
        var details = new ScriptedDetailReadPort(new InvalidOperationException("task missing"));
        var client = new BoardClient(new ScriptedSnapshotReadPort(), details);

        // Act
        BoardView view = client.OpenDetail("sample-task-01");

        // Assert
        Assert.Equal(["sample-task-01"], details.TaskIds);
        Assert.Equal("Board read failed", view.StatusLine);
        Assert.Equal("board read failed: task missing", view.Error);
        Assert.Null(view.Detail);
    }

    // Test kind: collaboration test.
    [Fact]
    public void RefreshFailureWithoutASnapshotRendersARetryableErrorPlaceholder()
    {
        // Arrange
        var snapshots = new ScriptedSnapshotReadPort(
            new FleetException("board offline", "board_read_failed"),
            new FleetException("board still offline", "board_read_failed"));
        var client = new BoardClient(snapshots, new ScriptedDetailReadPort());
        _ = client.TryLoadInitial();

        // Act
        BoardView view = client.Refresh();

        // Assert
        Assert.Equal("Board read failed", view.StatusLine);
        Assert.Equal("board still offline", view.Error);
        Assert.Empty(view.Columns);
        Assert.Equal("board still offline", client.Error);
        Assert.Equal(2, snapshots.ReadCalls);
    }

    // Test kind: collaboration test.
    [Fact]
    public void RefreshAfterAnInitialFailureRecoversTheBoard()
    {
        // Arrange
        var snapshots = new ScriptedSnapshotReadPort(
            new InvalidOperationException("database locked"),
            Snapshot());
        var client = new BoardClient(snapshots, new ScriptedDetailReadPort());
        _ = client.TryLoadInitial();

        // Act
        BoardView view = client.Refresh();

        // Assert
        Assert.Null(view.Error);
        Assert.Equal(3, view.Columns.Sum(column => column.Count));
        Assert.Equal(2, snapshots.ReadCalls);
    }

    // Test kind: collaboration test.
    [Fact]
    public void ConcurrentInteractionsRemainConsistent()
    {
        // Arrange
        var snapshots = new RepeatingSnapshotReadPort(Snapshot());
        var client = new BoardClient(snapshots, new ScriptedDetailReadPort());
        _ = client.LoadInitial();
        var views = new System.Collections.Concurrent.ConcurrentBag<BoardView>();

        // Act
        Parallel.For(0, 64, index =>
        {
            views.Add((index % 3) switch
            {
                0 => client.SetFilter("alpha"),
                1 => client.Refresh(),
                _ => client.ChooseSort("doing", "priority"),
            });
        });

        // Assert
        Assert.Equal(64, views.Count);
        Assert.All(views, view => Assert.Equal(3, view.Columns.Count));
        Assert.Equal(22, snapshots.ReadCalls);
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

    // Test kind: collaboration test.
    [Fact]
    public void ConfigureLaunchStateAppliesFilterAndSortImmediatelyWithoutReading()
    {
        // Arrange
        var snapshots = new ScriptedSnapshotReadPort(Snapshot());
        var client = new BoardClient(snapshots, new ScriptedDetailReadPort());

        // Act
        BoardView view = client.ConfigureLaunchState("Alpha", "title", "asc", null);

        // Assert
        Assert.Equal(0, snapshots.ReadCalls);
        Assert.True(view.HasFilter);
        Assert.Equal("Alpha", view.FilterQuery);
        Assert.Equal("Sort: Title Asc ↑", view.SortSummary);
    }

    // Test kind: collaboration test.
    [Fact]
    public void ConfigureLaunchStateWithNoOptionsKeepsTheDefaultState()
    {
        // Arrange
        var snapshots = new ScriptedSnapshotReadPort(Snapshot());
        var client = new BoardClient(snapshots, new ScriptedDetailReadPort());

        // Act
        BoardView view = client.ConfigureLaunchState(null, null, null, null);

        // Assert
        Assert.Equal(0, snapshots.ReadCalls);
        Assert.False(view.HasFilter);
        Assert.Equal("Sort: Last changed Desc ↓", view.SortSummary);
        Assert.Null(view.Error);
    }

    // Test kind: collaboration test.
    [Fact]
    public void LoadInitialAppliesThePendingLaunchDetailAfterTheSnapshot()
    {
        // Arrange
        var details = new ScriptedDetailReadPort(Detail("sample-task-01", "Alpha detail"));
        var client = new BoardClient(new ScriptedSnapshotReadPort(Snapshot()), details);
        _ = client.ConfigureLaunchState(null, null, null, "sample-task-01");

        // Act
        BoardView view = client.LoadInitial();

        // Assert
        Assert.Equal(["sample-task-01"], details.TaskIds);
        Assert.Equal("sample-task-01", view.Detail!.Id);
        Assert.Equal("Alpha detail", view.Detail.Title);
        Assert.Null(view.Error);
    }

    // Test kind: collaboration test.
    [Fact]
    public void RefreshAfterAnInitialFailureAppliesTheLaunchFilterSortAndDetail()
    {
        // Arrange
        var snapshots = new ScriptedSnapshotReadPort(
            new InvalidOperationException("database locked"),
            Snapshot());
        var details = new ScriptedDetailReadPort(Detail("sample-task-01", "Alpha detail"));
        var client = new BoardClient(snapshots, details);
        _ = client.ConfigureLaunchState("Alpha", "title", "asc", "sample-task-01");
        _ = client.TryLoadInitial();

        // Act
        BoardView view = client.Refresh();

        // Assert
        Assert.Equal(2, snapshots.ReadCalls);
        Assert.Equal(["sample-task-01"], details.TaskIds);
        Assert.Equal("sample-task-01", view.Detail!.Id);
        Assert.True(view.HasFilter);
        Assert.Equal("Alpha", view.FilterQuery);
        Assert.Equal("Sort: Title Asc ↑", view.SortSummary);
        Assert.Null(view.Error);
    }

    // Test kind: collaboration test.
    [Fact]
    public void LoadInitialShowsAnErrorWhenThePendingLaunchDetailIsMissing()
    {
        // Arrange
        var details = new ScriptedDetailReadPort(
            new FleetException("unknown task missing", "unknown_task"));
        var client = new BoardClient(new ScriptedSnapshotReadPort(Snapshot()), details);
        _ = client.ConfigureLaunchState(null, null, null, "sample-task-01");

        // Act
        BoardView view = client.LoadInitial();

        // Assert
        Assert.Null(view.Detail);
        Assert.Equal("unknown task missing", view.Error);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void LoadInitialPropagatesOutOfMemoryFailureFromThePendingLaunchDetail()
    {
        // Arrange
        var details = new ScriptedDetailReadPort(NewOutOfMemoryException());
        var client = new BoardClient(new ScriptedSnapshotReadPort(Snapshot()), details);
        _ = client.ConfigureLaunchState(null, null, null, "sample-task-01");

        // Act
        Exception? exception = Record.Exception(() => client.LoadInitial());

        // Assert
        Assert.IsType<OutOfMemoryException>(exception);
        Assert.NotNull(client.Snapshot);
    }

    // Test kind: collaboration test.
    [Fact]
    public async Task SetFilterCompletesWhileTheInitialReadIsBlocked()
    {
        // Arrange
        var snapshots = new BlockingSnapshotReadPort(Snapshot());
        var client = new BoardClient(snapshots, new ScriptedDetailReadPort());
        Task<BoardView> loading = Task.Run(client.LoadInitial);
        Assert.True(snapshots.Entered.Wait(TimeSpan.FromSeconds(5)), "the initial read never started");
        try
        {
            // Act
            BoardView view = client.SetFilter("Alpha");

            // Assert
            Assert.True(view.HasFilter);
            Assert.Equal("Alpha", view.FilterQuery);
            Assert.False(loading.IsCompleted);
        }
        finally
        {
            snapshots.Release.Set();
            _ = await loading.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    // Test kind: collaboration test.
    [Fact]
    public async Task ChooseSharedSortCompletesWhileTheInitialReadIsBlocked()
    {
        // Arrange
        var snapshots = new BlockingSnapshotReadPort(Snapshot());
        var client = new BoardClient(snapshots, new ScriptedDetailReadPort());
        Task<BoardView> loading = Task.Run(client.LoadInitial);
        Assert.True(snapshots.Entered.Wait(TimeSpan.FromSeconds(5)), "the initial read never started");
        try
        {
            // Act
            BoardView view = client.ChooseSharedSort("title", "asc");

            // Assert
            Assert.Equal("Sort: Title Asc ↑", view.SortSummary);
            Assert.False(loading.IsCompleted);
        }
        finally
        {
            snapshots.Release.Set();
            _ = await loading.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    // Test kind: collaboration test.
    [Fact]
    public void ChooseSharedSortTopologicalOrdersFullSnapshotAndMakesNoWrites()
    {
        // Arrange
        var snapshots = new ScriptedSnapshotReadPort(TopologicalSnapshot());
        var details = new ScriptedDetailReadPort();
        BoardClient client = LoadedClient(snapshots: snapshots, details: details);

        // Act
        BoardView view = client.ChooseSharedSort("topological");

        // Assert
        Assert.Equal("Sort: Topological sort", view.SortSummary);
        Assert.Null(view.SortWarning);
        Assert.Equal(["sample-task-03", "sample-task-02"], view.Columns[1].Cards.Select(card => card.Id));
        Assert.Equal(["sample-task-01"], view.Columns[2].Cards.Select(card => card.Id));
        Assert.All(view.Columns, column =>
        {
            Assert.Equal("Topological sort", column.SortLabel);
            Assert.Equal(string.Empty, column.SortDirectionHint);
            Assert.False(column.CanFlipSort);
        });
        Assert.Equal(1, snapshots.ReadCalls);
        Assert.Empty(details.TaskIds);
    }

    // Test kind: collaboration test.
    [Fact]
    public void ChooseSharedSortTopologicalRejectsDescendingDirection()
    {
        // Arrange
        BoardClient client = LoadedClient();

        // Act
        Exception exception = Record.Exception(() => client.ChooseSharedSort("topological", "desc"));

        // Assert
        ArgumentException failure = Assert.IsType<ArgumentException>(exception);
        Assert.Contains("fixed", failure.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test.
    [Fact]
    public void FlipSortTopologicalLeavesTheOrderUnchanged()
    {
        // Arrange
        BoardClient client = LoadedClient(snapshots: new ScriptedSnapshotReadPort(TopologicalSnapshot()));
        _ = client.ChooseSharedSort("topological");

        // Act
        BoardView view = client.FlipSort("ready");

        // Assert
        Assert.Equal("Sort: Topological sort", view.SortSummary);
        Assert.Equal(["sample-task-03", "sample-task-02"], view.Columns[1].Cards.Select(card => card.Id));
    }

    // Test kind: collaboration test.
    [Fact]
    public void ChooseSharedSortSwitchesBackFromTopologicalToADirectionSort()
    {
        // Arrange
        var snapshots = new ScriptedSnapshotReadPort(TopologicalSnapshot());
        BoardClient client = LoadedClient(snapshots: snapshots);
        _ = client.ChooseSharedSort("topological");

        // Act
        BoardView view = client.ChooseSharedSort("priority", "desc");

        // Assert
        Assert.Equal("Sort: Priority Desc ↓", view.SortSummary);
        Assert.Null(view.SortWarning);
        Assert.Equal("Priority", view.Columns[1].SortLabel);
        Assert.Equal("Desc ↓", view.Columns[1].SortDirectionHint);
        Assert.True(view.Columns[1].CanFlipSort);
        Assert.Equal(1, snapshots.ReadCalls);
    }

    // Test kind: collaboration test.
    [Fact]
    public void TopologicalCycleWarningStaysVisibleWithReadError()
    {
        // Arrange
        var snapshots = new ScriptedSnapshotReadPort(
            TopologicalSnapshot(cycle: true),
            new FleetException("board offline", "board_read_failed"));
        BoardClient client = LoadedClient(snapshots: snapshots);
        _ = client.ChooseSharedSort("topological");

        // Act
        BoardView view = client.Refresh();

        // Assert
        Assert.Equal("board offline", view.Error);
        Assert.Equal(BoardSortModel.TopologicalCycleWarning, view.SortWarning);
        Assert.Equal(2, snapshots.ReadCalls);
    }

    private static BoardSnapshot TopologicalSnapshot(bool cycle = false) =>
        new(
            "/work/demo",
            "demo",
            "summary",
            [
                new BoardColumnSnapshot("doing", "DOING", []),
                new BoardColumnSnapshot(
                    "ready",
                    "READY",
                    [
                        Card(
                            "sample-task-02",
                            "Dependent",
                            priority: 100,
                            dependencies: cycle ? ["sample-task-03"] : ["sample-task-01"]),
                        Card(
                            "sample-task-03",
                            "Unrelated",
                            priority: 50,
                            dependencies: cycle ? ["sample-task-02"] : []),
                    ]),
                new BoardColumnSnapshot(
                    "archived",
                    "ARCHIVED",
                    [Card("sample-task-01", "Archived prerequisite", priority: 1)]),
            ]);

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
        string updatedAt,
        IReadOnlyList<string>? dependencies = null) =>
        new(
            id,
            title,
            "S",
            "standard",
            priority,
            0,
            1,
            dependencies ?? [],
            null,
            false,
            false,
            owner,
            [],
            "2026-01-01T08:00:00Z",
            updatedAt,
            null,
            null);

    private static BoardCardSnapshot Card(
        string id,
        string title,
        int priority,
        IReadOnlyList<string>? dependencies = null) =>
        Card(id, title, priority, "worker-a", "2026-01-01T12:00:00Z", dependencies);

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

    private sealed class RepeatingSnapshotReadPort(BoardSnapshot snapshot) : IBoardSnapshotReadPort
    {
        private int readCalls;

        public int ReadCalls => Volatile.Read(ref readCalls);

        public BoardSnapshot Read()
        {
            Interlocked.Increment(ref readCalls);
            return snapshot;
        }
    }

    private sealed class BlockingSnapshotReadPort(BoardSnapshot snapshot) : IBoardSnapshotReadPort
    {
        public ManualResetEventSlim Entered { get; } = new(false);

        public ManualResetEventSlim Release { get; } = new(false);

        public BoardSnapshot Read()
        {
            Entered.Set();
            if (!Release.Wait(TimeSpan.FromSeconds(10)))
            {
                throw new TimeoutException("the test did not release the blocked snapshot read");
            }

            return snapshot;
        }
    }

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
