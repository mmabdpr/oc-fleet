using System.Globalization;
using OcFleet.Core;

namespace BoardPrototype.Core;

/// <summary>The high-level state shown by the menu bar status item.</summary>
public enum BoardStatusItemState
{
    Loading,
    Empty,
    Running,
    Paused,
    Error,
    NoFleetOpen,
}

/// <summary>The template-safe glyph category for the status item and popover.</summary>
public enum BoardStatusGlyph
{
    Spinner,
    HollowRing,
    FilledCircle,
    TwoBars,
    Exclamation,
    Dot,
}

/// <summary>The read-only or window actions the status item can raise.</summary>
public enum BoardStatusAction
{
    OpenBoard,
    Refresh,
}

/// <summary>The unfiltered board counts shown in the status popover.</summary>
public sealed record BoardStatusCounts(int Ready, int InProgress, int Review, int Blocked);

/// <summary>
/// Platform-neutral status item and popover view model. Text and state are
/// derived from the last board read and the loop pause projection; the native
/// adapter only renders this record and reports user actions.
/// </summary>
public sealed record BoardStatusItemView(
    BoardStatusItemState State,
    BoardStatusGlyph Glyph,
    string AccessibleLabel,
    string StatusLabel,
    string WorkspaceName,
    string WorkspacePath,
    string UpdatedLabel,
    BoardStatusCounts? Counts,
    string Detail,
    string? NoticeTitle,
    string? NoticeText,
    string RefreshLabel,
    bool RefreshEnabled,
    bool RefreshBusy);

/// <summary>Read-only port for the current loop pause projection.</summary>
public interface ILoopPauseReadPort
{
    LoopPauseState Read();
}

/// <summary>Owned status item boundary; the native adapter implements this port.</summary>
public interface IStatusItemPort : IDisposable
{
    bool IsInstalled { get; }

    bool TryInstall(Action<BoardStatusAction> onAction);

    void Show(BoardStatusItemView view);
}

/// <summary>Window actions the status item can route without touching board state.</summary>
public interface IBoardHostWindowPort
{
    void OpenBoard();
}

/// <summary>Reads the loop pause projection through the core loop's pure read.</summary>
internal sealed class FleetLoopPauseReadAdapter(FleetLoop loop) : ILoopPauseReadPort
{
    public LoopPauseState Read() => loop.PauseState();
}

/// <summary>Projects a board snapshot, read error, and pause state into the status view.</summary>
public static class BoardStatusPresenter
{
    private const string RunningDetailPrefix = "Fleet loop not paused · ";

    public static BoardStatusItemView Present(
        BoardSnapshot? snapshot,
        string? error,
        LoopPauseState pause,
        string workspaceRoot,
        DateTimeOffset? lastGoodAt,
        bool workspaceOpen = true,
        bool pauseUnavailable = false)
    {
        ArgumentNullException.ThrowIfNull(pause);
        ArgumentNullException.ThrowIfNull(workspaceRoot);

        if (!workspaceOpen)
        {
            return PresentNoFleet();
        }

        if (error is not null)
        {
            return PresentError(snapshot, workspaceRoot, lastGoodAt);
        }

        if (snapshot is null)
        {
            return PresentLoading(workspaceRoot);
        }

        BoardStatusCounts counts = CountsOf(snapshot);
        int totalTasks = snapshot.Columns.Sum(static column => column.Cards.Count);
        BoardStatusItemView view;
        if (pauseUnavailable)
        {
            view = totalTasks == 0
                ? PresentEmpty(snapshot, counts, lastGoodAt)
                : PresentRunning(snapshot, counts, totalTasks, lastGoodAt);
            return view with
            {
                Detail = $"{view.Detail} Pause state unavailable; check the pause marker.",
            };
        }

        if (pause.Paused)
        {
            return PresentPaused(snapshot, counts, pause, lastGoodAt);
        }

        return totalTasks == 0
            ? PresentEmpty(snapshot, counts, lastGoodAt)
            : PresentRunning(snapshot, counts, totalTasks, lastGoodAt);
    }

    private static BoardStatusItemView PresentRunning(
        BoardSnapshot snapshot,
        BoardStatusCounts counts,
        int totalTasks,
        DateTimeOffset? lastGoodAt) =>
        new(
            BoardStatusItemState.Running,
            BoardStatusGlyph.FilledCircle,
            $"Fleet status: Running. {counts.Ready} ready, {counts.InProgress} in progress, {counts.Review} in review, {counts.Blocked} blocked. Opens Fleet popover.",
            "Running",
            snapshot.Subject,
            snapshot.Root,
            UpdatedLabel(lastGoodAt),
            counts,
            $"{RunningDetailPrefix}{TasksLabel(totalTasks)}",
            null,
            null,
            "Refresh",
            true,
            false);

    private static BoardStatusItemView PresentEmpty(
        BoardSnapshot snapshot,
        BoardStatusCounts counts,
        DateTimeOffset? lastGoodAt) =>
        new(
            BoardStatusItemState.Empty,
            BoardStatusGlyph.HollowRing,
            "Fleet status: Empty board. Opens Fleet popover.",
            "Running",
            snapshot.Subject,
            snapshot.Root,
            UpdatedLabel(lastGoodAt),
            counts,
            $"{RunningDetailPrefix}{TasksLabel(0)}",
            "No tasks yet",
            "This workspace has no tasks on its board. Open the board to see the empty workspace.",
            "Refresh",
            true,
            false);

    private static BoardStatusItemView PresentPaused(
        BoardSnapshot snapshot,
        BoardStatusCounts counts,
        LoopPauseState pause,
        DateTimeOffset? lastGoodAt) =>
        new(
            BoardStatusItemState.Paused,
            BoardStatusGlyph.TwoBars,
            "Fleet status: Paused. Opens Fleet popover.",
            "Paused",
            snapshot.Subject,
            snapshot.Root,
            UpdatedLabel(lastGoodAt),
            counts,
            PauseDetail(pause),
            null,
            null,
            "Refresh",
            true,
            false);

    private static string PauseDetail(LoopPauseState pause)
    {
        if (!string.Equals(pause.Source, FleetLoop.PeakHourSource, StringComparison.Ordinal))
        {
            return "Fleet loop paused by user. No ticks run while paused.";
        }

        return string.IsNullOrWhiteSpace(pause.Window)
            ? "Fleet loop paused for scheduled peak hours. No ticks run while paused."
            : $"Fleet loop paused for scheduled peak hours ({pause.Window} UTC). No ticks run while paused.";
    }

    private static BoardStatusItemView PresentNoFleet() =>
        new(
            BoardStatusItemState.NoFleetOpen,
            BoardStatusGlyph.Dot,
            "Fleet status: No Fleet open. Opens Fleet popover.",
            "No Fleet open",
            "Fleet",
            "No workspace open",
            "First launch",
            null,
            "Status appears here after a workspace is open.",
            "No Fleet open yet",
            "Restoring a Fleet, opening a workspace folder, and importing an archive are not available yet.",
            "Refresh",
            false,
            false);

    private static BoardStatusItemView PresentLoading(string workspaceRoot)
    {
        (string name, string path) = WorkspaceFallback(workspaceRoot);
        return new BoardStatusItemView(
            BoardStatusItemState.Loading,
            BoardStatusGlyph.Spinner,
            "Fleet status: Loading board snapshot. Opens Fleet popover.",
            "Loading",
            name,
            path,
            "Reading board…",
            null,
            "Reading the latest board snapshot…",
            null,
            null,
            "Refresh",
            false,
            true);
    }

    private static BoardStatusItemView PresentError(
        BoardSnapshot? snapshot,
        string workspaceRoot,
        DateTimeOffset? lastGoodAt)
    {
        if (snapshot is null)
        {
            (string name, string path) = WorkspaceFallback(workspaceRoot);
            return new BoardStatusItemView(
                BoardStatusItemState.Error,
                BoardStatusGlyph.Exclamation,
                "Fleet status: Board read failed. Opens Fleet popover.",
                "Read error",
                name,
                path,
                "No snapshot",
                null,
                "No counts are shown until a snapshot is read. No files were modified.",
                "Board read failed",
                "No previous snapshot is available. The board file could not be read; check that the workspace is available, then retry.",
                "Retry",
                true,
                false);
        }

        string updated = lastGoodAt is { } good
            ? $"Last good {LocalTime(good)}"
            : "Last good snapshot";
        return new BoardStatusItemView(
            BoardStatusItemState.Error,
            BoardStatusGlyph.Exclamation,
            "Fleet status: Board read failed. Opens Fleet popover.",
            "Read error",
            snapshot.Subject,
            snapshot.Root,
            updated,
            CountsOf(snapshot),
            string.Empty,
            "Board read failed",
            "Showing the last good snapshot. The board file could not be read.",
            "Retry",
            true,
            false);
    }

    private static string TasksLabel(int count) =>
        string.Create(CultureInfo.InvariantCulture, $"{count} {(count == 1 ? "task" : "tasks")}");

    private static string UpdatedLabel(DateTimeOffset? lastGoodAt) =>
        lastGoodAt is { } good
            ? $"Updated {LocalTime(good)}"
            : "Updated snapshot";

    private static string LocalTime(DateTimeOffset value) =>
        value.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture);

    private static BoardStatusCounts CountsOf(BoardSnapshot snapshot) =>
        new(
            CountColumn(snapshot, "ready"),
            CountColumn(snapshot, "doing"),
            CountColumn(snapshot, "review"),
            CountColumn(snapshot, "blocked"));

    private static int CountColumn(BoardSnapshot snapshot, string key) =>
        snapshot.Columns.FirstOrDefault(column => string.Equals(column.Key, key, StringComparison.Ordinal))?.Cards.Count ?? 0;

    private static (string Name, string Path) WorkspaceFallback(string workspaceRoot)
    {
        string trimmed = workspaceRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string name = Path.GetFileName(trimmed);
        return string.IsNullOrEmpty(name) ? ("Fleet", "No workspace open") : (name, workspaceRoot);
    }
}
