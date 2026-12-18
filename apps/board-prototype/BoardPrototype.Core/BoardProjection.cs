using System.Globalization;
using OcFleet.Core;
using TaskStatus = OcFleet.Core.TaskStatus;

namespace BoardPrototype.Core;

/// <summary>
/// Pure projection from the core board query read models to the immutable
/// snapshot consumed by any board host. Column order, card metadata, and the
/// summary line mirror the text and HTML board renderers.
/// </summary>
public static class BoardProjection
{
    private static readonly (TaskStatus Status, string Label)[] ColumnOrder =
    [
        (TaskStatus.Doing, "DOING"),
        (TaskStatus.Ready, "READY"),
        (TaskStatus.Review, "REVIEW"),
        (TaskStatus.Blocked, "BLOCKED"),
        (TaskStatus.Backlog, "BACKLOG"),
        (TaskStatus.Done, "DONE"),
    ];

    public static BoardSnapshot Create(BoardStatus status, IReadOnlyList<BoardTask> tasks)
    {
        ArgumentNullException.ThrowIfNull(status);
        ArgumentNullException.ThrowIfNull(tasks);

        var columns = ColumnOrder
            .Select(column => new BoardColumnSnapshot(
                column.Status.ToDb(),
                column.Label,
                tasks
                    .Where(task => task.Status == column.Status)
                    .Select(task => Card(task, column.Status))
                    .ToArray()))
            .ToArray();

        return new BoardSnapshot(
            status.Root,
            Subject(status.Root),
            Summary(status),
            columns);
    }

    public static string Summary(BoardStatus status)
    {
        ArgumentNullException.ThrowIfNull(status);

        return string.Create(
            CultureInfo.InvariantCulture,
            $"Doing {status.Wip.Doing}/{status.Wip.Max} · load {status.Wip.Load}/{status.Wip.MaxLoad} ({status.Wip.Mode}) · Ready {status.Counts.Ready} · Review {status.Counts.Review} · Blocked {status.Counts.Blocked} · Done {status.Counts.Done} ({status.DoneUnintegrated.Count} unmerged)");
    }

    public static string Subject(string root)
    {
        ArgumentNullException.ThrowIfNull(root);

        var trimmed = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var name = Path.GetFileName(trimmed);
        return string.IsNullOrWhiteSpace(name) ? root : name;
    }

    private static BoardCardSnapshot Card(BoardTask task, TaskStatus columnStatus) =>
        new(
            task.Id,
            task.Title,
            task.Size.ToDb(),
            task.Risk.ToDb(),
            task.Priority,
            task.Approvals,
            task.ReviewCount,
            task.Deps.ToArray(),
            columnStatus == TaskStatus.Blocked ? task.BlockedReason : null,
            task.LeaseExpired,
            columnStatus == TaskStatus.Done && task.IntegratedAt is null);
}
