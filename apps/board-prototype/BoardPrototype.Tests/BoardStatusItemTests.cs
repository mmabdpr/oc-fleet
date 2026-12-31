using System.Globalization;
using BoardPrototype.Core;
using OcFleet.Core;

namespace BoardPrototype.Tests;

/// <summary>
/// State-based unit tests for the platform-neutral menu bar status view model.
/// The presenter projects an already-read board snapshot and loop pause state
/// into the exact copy, counts, actions, and accessibility labels the native
/// adapter renders.
/// </summary>
public sealed class BoardStatusItemTests
{
    // Test kind: state-based unit test.
    [Fact]
    public void RunningPresentsFilledIndicatorCountsAndUnfilteredAccessibilitySummary()
    {
        // Arrange
        BoardSnapshot snapshot = Snapshot(
            Column("ready", 3),
            Column("doing", 2),
            Column("review", 2),
            Column("blocked", 1),
            Column("done", 4));
        var paused = new LoopPauseState();

        // Act
        BoardStatusItemView view = BoardStatusPresenter.Present(
            snapshot,
            error: null,
            paused,
            "/work/demo",
            lastGoodAt: null);

        // Assert
        Assert.Equal(BoardStatusItemState.Running, view.State);
        Assert.Equal(BoardStatusGlyph.FilledCircle, view.Glyph);
        Assert.Equal("Running", view.StatusLabel);
        Assert.Equal("Fleet status: Running. 3 ready, 2 in progress, 2 in review, 1 blocked. Opens Fleet popover.", view.AccessibleLabel);
        Assert.Equal("demo", view.WorkspaceName);
        Assert.Equal("/work/demo", view.WorkspacePath);
        Assert.Equal("Updated snapshot", view.UpdatedLabel);
        Assert.Equal(new BoardStatusCounts(3, 2, 2, 1), view.Counts);
        Assert.Equal("Fleet loop not paused · 12 tasks", view.Detail);
        Assert.Null(view.NoticeTitle);
        Assert.Null(view.NoticeText);
        Assert.Equal("Refresh", view.RefreshLabel);
        Assert.True(view.RefreshEnabled);
        Assert.False(view.RefreshBusy);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void EmptyBoardShowsRunningChipWithHollowIndicatorAndEmptyNotice()
    {
        // Arrange
        BoardSnapshot snapshot = Snapshot(
            Column("ready", 0),
            Column("doing", 0),
            Column("review", 0),
            Column("blocked", 0),
            Column("done", 0));

        // Act
        BoardStatusItemView view = BoardStatusPresenter.Present(
            snapshot,
            error: null,
            new LoopPauseState(),
            "/work/demo",
            lastGoodAt: null);

        // Assert
        Assert.Equal(BoardStatusItemState.Empty, view.State);
        Assert.Equal(BoardStatusGlyph.HollowRing, view.Glyph);
        Assert.Equal("Running", view.StatusLabel);
        Assert.Equal("Fleet status: Empty board. Opens Fleet popover.", view.AccessibleLabel);
        Assert.Equal(new BoardStatusCounts(0, 0, 0, 0), view.Counts);
        Assert.Equal("No tasks yet", view.NoticeTitle);
        Assert.Equal(
            "This workspace has no tasks on its board. Open the board to see the empty workspace.",
            view.NoticeText);
        Assert.Equal("Fleet loop not paused · 0 tasks", view.Detail);
        Assert.True(view.RefreshEnabled);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void PausedBoardShowsPausedIndicatorWithCountsAndResumesOnlyThroughTheBoard()
    {
        // Arrange
        BoardSnapshot snapshot = Snapshot(
            Column("ready", 3),
            Column("doing", 2),
            Column("review", 2),
            Column("blocked", 1));

        // Act
        BoardStatusItemView view = BoardStatusPresenter.Present(
            snapshot,
            error: null,
            new LoopPauseState { Paused = true, Reason = "maintenance", Source = null },
            "/work/demo",
            lastGoodAt: null);

        // Assert
        Assert.Equal(BoardStatusItemState.Paused, view.State);
        Assert.Equal(BoardStatusGlyph.TwoBars, view.Glyph);
        Assert.Equal("Paused", view.StatusLabel);
        Assert.Equal("Fleet status: Paused. Opens Fleet popover.", view.AccessibleLabel);
        Assert.Equal(new BoardStatusCounts(3, 2, 2, 1), view.Counts);
        Assert.Equal(
            "Fleet loop paused by user. No ticks run while paused.",
            view.Detail);
        Assert.True(view.RefreshEnabled);
        Assert.Null(view.NoticeTitle);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void LoadingBoardDisablesRefreshWhileKeepingOpenBoardAvailable()
    {
        // Arrange
        var paused = new LoopPauseState();

        // Act
        BoardStatusItemView view = BoardStatusPresenter.Present(
            snapshot: null,
            error: null,
            paused,
            "/work/demo",
            lastGoodAt: null);

        // Assert
        Assert.Equal(BoardStatusItemState.Loading, view.State);
        Assert.Equal(BoardStatusGlyph.Spinner, view.Glyph);
        Assert.Equal("Loading", view.StatusLabel);
        Assert.Equal("Fleet status: Loading board snapshot. Opens Fleet popover.", view.AccessibleLabel);
        Assert.Null(view.Counts);
        Assert.Equal("Reading board…", view.UpdatedLabel);
        Assert.Equal("Reading the latest board snapshot…", view.Detail);
        Assert.Null(view.NoticeTitle);
        Assert.Null(view.NoticeText);
        Assert.Equal("Refresh", view.RefreshLabel);
        Assert.False(view.RefreshEnabled);
        Assert.True(view.RefreshBusy);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ErrorWithLastGoodSnapshotKeepsCountsAndOffersRetry()
    {
        // Arrange
        BoardSnapshot snapshot = Snapshot(
            Column("ready", 3),
            Column("doing", 2),
            Column("review", 2),
            Column("blocked", 1));
        var lastGood = DateTimeOffset.Parse("2026-01-01T09:41:00Z", CultureInfo.InvariantCulture);
        string expectedLocal = lastGood.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture);

        // Act
        BoardStatusItemView view = BoardStatusPresenter.Present(
            snapshot,
            "board read failed: locked",
            new LoopPauseState { Paused = true },
            "/work/demo",
            lastGood);

        // Assert
        Assert.Equal(BoardStatusItemState.Error, view.State);
        Assert.Equal(BoardStatusGlyph.Exclamation, view.Glyph);
        Assert.Equal("Read error", view.StatusLabel);
        Assert.Equal("Fleet status: Board read failed. Opens Fleet popover.", view.AccessibleLabel);
        Assert.Equal($"Last good {expectedLocal}", view.UpdatedLabel);
        Assert.Equal(new BoardStatusCounts(3, 2, 2, 1), view.Counts);
        Assert.Equal("Board read failed", view.NoticeTitle);
        Assert.Equal(
            "Showing the last good snapshot. The board file could not be read.",
            view.NoticeText);
        Assert.Equal("Retry", view.RefreshLabel);
        Assert.True(view.RefreshEnabled);
        Assert.False(view.RefreshBusy);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ErrorWithSnapshotButNoTimestampUsesStableLastGoodCopy()
    {
        // Arrange
        BoardSnapshot snapshot = Snapshot(Column("ready", 1));

        // Act
        BoardStatusItemView view = BoardStatusPresenter.Present(
            snapshot,
            "board read failed",
            new LoopPauseState(),
            "/work/demo",
            lastGoodAt: null);

        // Assert
        Assert.Equal("Last good snapshot", view.UpdatedLabel);
        Assert.Equal(new BoardStatusCounts(1, 0, 0, 0), view.Counts);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ErrorWithoutSnapshotShowsNoCountsAndRetryExplanation()
    {
        // Arrange
        var paused = new LoopPauseState { Paused = true };

        // Act
        BoardStatusItemView view = BoardStatusPresenter.Present(
            snapshot: null,
            "board read failed: missing",
            paused,
            "/work/demo",
            lastGoodAt: null);

        // Assert
        Assert.Equal(BoardStatusItemState.Error, view.State);
        Assert.Equal(BoardStatusGlyph.Exclamation, view.Glyph);
        Assert.Equal("No snapshot", view.UpdatedLabel);
        Assert.Null(view.Counts);
        Assert.Equal("Board read failed", view.NoticeTitle);
        Assert.Equal(
            "No previous snapshot is available. The board file could not be read; check that the workspace is available, then retry.",
            view.NoticeText);
        Assert.Equal(
            "No counts are shown until a snapshot is read. No files were modified.",
            view.Detail);
        Assert.Equal("Retry", view.RefreshLabel);
        Assert.True(view.RefreshEnabled);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void RunningUsesLocalLastGoodTimeWhenProvided()
    {
        // Arrange
        BoardSnapshot snapshot = Snapshot(Column("ready", 1));
        var lastGood = DateTimeOffset.Parse("2026-01-01T09:41:00Z", CultureInfo.InvariantCulture);
        string expectedLocal = lastGood.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture);

        // Act
        BoardStatusItemView view = BoardStatusPresenter.Present(
            snapshot,
            error: null,
            new LoopPauseState(),
            "/work/demo",
            lastGood);

        // Assert
        Assert.Equal($"Updated {expectedLocal}", view.UpdatedLabel);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ScheduledPeakHourPauseNamesTheWindow()
    {
        // Arrange
        BoardSnapshot snapshot = Snapshot(Column("ready", 1));

        // Act
        BoardStatusItemView view = BoardStatusPresenter.Present(
            snapshot,
            error: null,
            new LoopPauseState { Paused = true, Source = FleetLoop.PeakHourSource, Window = "09:00-17:00" },
            "/work/demo",
            lastGoodAt: null);

        // Assert
        Assert.Equal(BoardStatusItemState.Paused, view.State);
        Assert.Equal(
            "Fleet loop paused for scheduled peak hours (09:00-17:00 UTC). No ticks run while paused.",
            view.Detail);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ScheduledPeakHourPauseWithoutWindowStillExplainsScheduledSource()
    {
        // Arrange
        BoardSnapshot snapshot = Snapshot(Column("ready", 1));

        // Act
        BoardStatusItemView view = BoardStatusPresenter.Present(
            snapshot,
            error: null,
            new LoopPauseState { Paused = true, Source = FleetLoop.PeakHourSource, Window = "  " },
            "/work/demo",
            lastGoodAt: null);

        // Assert
        Assert.Equal(
            "Fleet loop paused for scheduled peak hours. No ticks run while paused.",
            view.Detail);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void NoFleetOpenShowsFirstLaunchCopyAndOnlyOffersOpenBoard()
    {
        // Arrange
        var pause = new LoopPauseState { Paused = true };

        // Act
        BoardStatusItemView view = BoardStatusPresenter.Present(
            snapshot: null,
            error: null,
            pause,
            "/work/demo",
            lastGoodAt: null,
            workspaceOpen: false);

        // Assert
        Assert.Equal(BoardStatusItemState.NoFleetOpen, view.State);
        Assert.Equal(BoardStatusGlyph.Dot, view.Glyph);
        Assert.Equal("Fleet status: No Fleet open. Opens Fleet popover.", view.AccessibleLabel);
        Assert.Equal("No Fleet open", view.StatusLabel);
        Assert.Equal("Fleet", view.WorkspaceName);
        Assert.Equal("No workspace open", view.WorkspacePath);
        Assert.Equal("First launch", view.UpdatedLabel);
        Assert.Null(view.Counts);
        Assert.Equal("Status appears here after a workspace is open.", view.Detail);
        Assert.Equal("No Fleet open yet", view.NoticeTitle);
        Assert.Equal(
            "Restoring a Fleet, opening a workspace folder, and importing an archive are not available yet.",
            view.NoticeText);
        Assert.False(view.RefreshEnabled);
        Assert.False(view.RefreshBusy);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void PauseReadFailureKeepsTheRunningBoardAndReportsPauseUnavailable()
    {
        // Arrange
        BoardSnapshot snapshot = Snapshot(Column("ready", 2));

        // Act
        BoardStatusItemView view = BoardStatusPresenter.Present(
            snapshot,
            error: null,
            new LoopPauseState(),
            "/work/demo",
            lastGoodAt: null,
            pauseUnavailable: true);

        // Assert
        Assert.Equal(BoardStatusItemState.Running, view.State);
        Assert.Equal(new BoardStatusCounts(2, 0, 0, 0), view.Counts);
        Assert.Equal(
            "Fleet loop not paused · 2 tasks Pause state unavailable; check the pause marker.",
            view.Detail);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void PauseReadFailureOnAnEmptyBoardStillReportsPauseUnavailable()
    {
        // Arrange
        BoardSnapshot snapshot = Snapshot(Column("ready", 0));

        // Act
        BoardStatusItemView view = BoardStatusPresenter.Present(
            snapshot,
            error: null,
            new LoopPauseState { Paused = true },
            "/work/demo",
            lastGoodAt: null,
            pauseUnavailable: true);

        // Assert
        Assert.Equal(BoardStatusItemState.Empty, view.State);
        Assert.Equal(
            "Fleet loop not paused · 0 tasks Pause state unavailable; check the pause marker.",
            view.Detail);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void MissingColumnsCountAsZeroAndEmptyRootUsesFleetPlaceholder()
    {
        // Arrange
        BoardSnapshot snapshot = new(
            "/work/empty",
            "empty",
            "summary",
            [new BoardColumnSnapshot("done", "DONE", [Card("done-1")])]);

        // Act
        BoardStatusItemView view = BoardStatusPresenter.Present(
            snapshot,
            error: null,
            new LoopPauseState(),
            "/work/empty",
            lastGoodAt: null);

        // Assert
        Assert.Equal(new BoardStatusCounts(0, 0, 0, 0), view.Counts);
        Assert.Equal("Fleet loop not paused · 1 tasks", view.Detail);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void EmptyRootUsesFleetPlaceholder()
    {
        // Arrange
        var paused = new LoopPauseState();

        // Act
        BoardStatusItemView fallback = BoardStatusPresenter.Present(
            snapshot: null,
            error: "board read failed",
            paused,
            workspaceRoot: string.Empty,
            lastGoodAt: null);

        // Assert
        Assert.Equal("Fleet", fallback.WorkspaceName);
        Assert.Equal("No workspace open", fallback.WorkspacePath);
    }

    // Test kind: contract/guardrail test.
    [Fact]
    public void StatusActionsAreLimitedToOpenBoardAndRefresh()
    {
        // Arrange
        string[] expected = ["OpenBoard", "Refresh"];

        // Act
        string[] actual = Enum.GetNames<BoardStatusAction>();

        // Assert
        Assert.Equal(expected, actual);
    }

    private static BoardColumnSnapshot Column(string key, int count) =>
        new(key, key.ToUpperInvariant(), [.. Enumerable.Range(0, count).Select(index => Card($"{key}-{index}"))]);

    private static BoardCardSnapshot Card(string id) => new(
        id,
        "Task",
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
        null);

    private static BoardSnapshot Snapshot(params BoardColumnSnapshot[] columns) =>
        new("/work/demo", "demo", "summary", columns);
}
