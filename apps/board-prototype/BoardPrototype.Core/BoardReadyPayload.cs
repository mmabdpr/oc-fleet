using System.Globalization;
using System.Text.Json;

namespace BoardPrototype.Core;

/// <summary>
/// Ready signal written by the native host after its first rendered frame.
/// The runtime payload includes process identity and a timestamp; tracked
/// evidence normalizes those runtime details separately.
/// </summary>
public sealed record BoardReadyPayload(
    string Board,
    int Columns,
    int Cards,
    string? Filter,
    string? DetailTask,
    bool Sync,
    string? Error,
    int Pid,
    string ReadyAt,
    string? Screenshot,
    string? Status,
    string? StatusLabel,
    int? Ready,
    int? InProgress,
    int? Review,
    int? Blocked)
{
    public static BoardReadyPayload Create(
        BoardView view,
        int processId,
        DateTimeOffset readyAt,
        string? screenshotPath,
        BoardStatusItemView? status = null)
    {
        ArgumentNullException.ThrowIfNull(view);

        BoardStatusFields fields = ProjectStatus(status);
        return new BoardReadyPayload(
            view.BoardName,
            view.Columns.Count,
            view.Columns.Sum(static column => column.Count),
            view.HasFilter ? view.FilterQuery.Trim() : null,
            view.Detail?.Id,
            view.SyncEnabled,
            view.Error,
            processId,
            readyAt.ToString("O", CultureInfo.InvariantCulture),
            screenshotPath is null ? null : Path.GetFileName(screenshotPath),
            fields.Status,
            fields.StatusLabel,
            fields.Ready,
            fields.InProgress,
            fields.Review,
            fields.Blocked);
    }

    private static BoardStatusFields ProjectStatus(BoardStatusItemView? status)
    {
        if (status is null)
        {
            return default;
        }

        BoardStatusCounts? counts = status.Counts;
        return new BoardStatusFields(
            status.State.ToString().ToLowerInvariant(),
            status.StatusLabel,
            counts?.Ready,
            counts?.InProgress,
            counts?.Review,
            counts?.Blocked);
    }

    public string ToJson() =>
        JsonSerializer.Serialize(new
        {
            board = Board,
            columns = Columns,
            cards = Cards,
            filter = Filter,
            detail = DetailTask,
            sync = Sync,
            error = Error,
            pid = Pid,
            readyAt = ReadyAt,
            screenshot = Screenshot,
            status = Status,
            statusLabel = StatusLabel,
            ready = Ready,
            inProgress = InProgress,
            review = Review,
            blocked = Blocked,
        });

    private readonly record struct BoardStatusFields(
        string? Status,
        string? StatusLabel,
        int? Ready,
        int? InProgress,
        int? Review,
        int? Blocked);
}
