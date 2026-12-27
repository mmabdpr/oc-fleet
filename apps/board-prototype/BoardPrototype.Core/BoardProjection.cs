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
    private static readonly (string Key, string Label)[] ColumnOrder =
    [
        ("doing", "DOING"),
        ("ready", "READY"),
        ("review", "REVIEW"),
        ("blocked", "BLOCKED"),
        ("backlog", "BACKLOG"),
        ("done", "DONE"),
        ("cancelled", "CANCELLED"),
        ("archived", "ARCHIVED"),
    ];

    public static BoardSnapshot Create(BoardStatus status, IReadOnlyList<FleetTask> tasks)
    {
        ArgumentNullException.ThrowIfNull(status);
        ArgumentNullException.ThrowIfNull(tasks);

        BoardColumnSnapshot[] columns = ColumnOrder
            .Select(column => new BoardColumnSnapshot(
                column.Key,
                column.Label,
                tasks
                    .Where(task => string.Equals(LaneKey(task), column.Key, StringComparison.Ordinal))
                    .Select(Card)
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

    private static string LaneKey(FleetTask task) =>
        !string.IsNullOrWhiteSpace(task.ArchivedAt) ? "archived" : task.Status.ToDb();

    private static BoardCardSnapshot Card(FleetTask task) =>
        new(
            task.Id,
            task.Title,
            task.Size.ToDb(),
            task.Risk.ToDb(),
            task.Priority,
            task.Approvals,
            task.ReviewCount,
            task.Deps.ToArray(),
            task.Status == TaskStatus.Blocked ? task.BlockedReason : null,
            task.LeaseExpired,
            task.Status == TaskStatus.Done && string.IsNullOrWhiteSpace(task.IntegratedAt),
            task.Owner,
            task.Touches.ToArray(),
            task.CreatedAt,
            task.UpdatedAt,
            task.CompletedAt,
            task.StartedAt);
}

/// <summary>
/// Pure projection from a core task detail query result to the framework-neutral
/// detail snapshot. It keeps UI-facing fields only and never exposes provider or
/// model identifiers.
/// </summary>
public static class BoardDetailProjection
{
    public static BoardTaskDetailSnapshot Create(FleetTask task)
    {
        ArgumentNullException.ThrowIfNull(task);

        return new BoardTaskDetailSnapshot(
            task.Id,
            task.Title,
            task.Status.ToDb(),
            task.Size.ToDb(),
            task.Risk.ToDb(),
            task.Priority,
            task.ParentId,
            task.Owner,
            task.LeaseUntil,
            task.CreatedAt,
            task.UpdatedAt,
            task.CompletedAt,
            task.IntegratedAt,
            task.SyncReference,
            task.HeadSha,
            task.Branch,
            task.Touches.ToArray(),
            task.Attempts,
            task.BlockedReason,
            task.Acceptance,
            task.Checkpoint,
            task.Body,
            task.Deps.ToArray(),
            (task.Children ?? []).Select(child => new BoardTaskLinkSnapshot(
                child.Id,
                child.Title,
                child.Status.ToDb())).ToArray(),
            (task.Reviews ?? []).Select(review => new BoardReviewSnapshot(
                review.Verdict.ToDb(),
                review.ModelFamily,
                review.At,
                review.Summary,
                review.Findings)).ToArray(),
            (task.Verifications ?? []).Select(verification => new BoardVerificationSnapshot(
                verification.Status.ToDb(),
                verification.At,
                verification.Evidence)).ToArray(),
            (task.Attachments ?? []).Select(attachment => new BoardAttachmentSnapshot(
                attachment.DisplayName,
                attachment.MediaType,
                attachment.ByteSize,
                attachment.StoragePath)).ToArray(),
            (task.Events ?? [])
                .TakeLast(20)
                .Reverse()
                .Select(activity => new BoardActivitySnapshot(
                    activity.Kind,
                    activity.Actor,
                    activity.At,
                    activity.Data.ValueKind == System.Text.Json.JsonValueKind.Undefined
                        ? null
                        : activity.Data.GetRawText()))
                .ToArray(),
            task.Delivery is { } delivery
                ? new BoardDeliverySnapshot(
                    delivery.PullRequestNumber,
                    delivery.Url,
                    delivery.Branch,
                    delivery.ChecksState,
                    delivery.ChecksPassing,
                    delivery.ChecksTotal,
                    delivery.ReviewState,
                    delivery.Mergeable,
                    delivery.Merged)
                : null);
    }
}
