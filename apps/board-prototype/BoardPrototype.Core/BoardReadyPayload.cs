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
    int Pid,
    string ReadyAt,
    string? Screenshot)
{
    public static BoardReadyPayload Create(
        BoardView view,
        int processId,
        DateTimeOffset readyAt,
        string? screenshotPath)
    {
        ArgumentNullException.ThrowIfNull(view);

        return new BoardReadyPayload(
            view.BoardName,
            view.Columns.Count,
            view.Columns.Sum(static column => column.Count),
            processId,
            readyAt.ToString("O", CultureInfo.InvariantCulture),
            screenshotPath is null ? null : Path.GetFileName(screenshotPath));
    }

    public string ToJson() =>
        JsonSerializer.Serialize(new
        {
            board = Board,
            columns = Columns,
            cards = Cards,
            pid = Pid,
            readyAt = ReadyAt,
            screenshot = Screenshot,
        });
}
