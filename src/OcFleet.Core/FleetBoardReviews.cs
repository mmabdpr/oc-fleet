using System.Globalization;
using System.Text.Json;

namespace OcFleet.Core;

public sealed record BoardReviewStatus
{
    public required bool Due { get; init; }
    public string? LastReviewedAt { get; init; }
    public string? NextReviewAt { get; init; }
    public required int IntervalDays { get; init; }
    public string? TaskId { get; init; }
}

public sealed record BoardReviewState
{
    public int Schema { get; init; } = 1;
    public string? LastReviewedAt { get; init; }
    public int IntervalDays { get; init; } = 7;
    public string? TaskId { get; init; }
}

public sealed class FleetBoardReviews
{
    private readonly string _root;
    private readonly string _path;
    private readonly string _lockPath;
    private readonly IClock _clock;
    private readonly IBoardSource _boards;
    private readonly IBoardProbe _probe;
    private readonly IFleetFileSystem _files;

    public FleetBoardReviews(
        string root,
        IClock clock,
        IBoardSource boards,
        IFleetFileSystem files)
        : this(root, clock, boards, new SqliteBoardProbe(files), files)
    {
    }

    /// <summary>
    /// For callers that always supply task presence themselves: any attempt to
    /// open the board throws instead of reopening the writable store.
    /// </summary>
    public FleetBoardReviews(string root, IClock clock, IFleetFileSystem files)
        : this(root, clock, new UnboundBoards(), new UnboundBoards(), files)
    {
    }

    public FleetBoardReviews(
        string root,
        IClock clock,
        IBoardSource boards,
        IBoardProbe probe,
        IFleetFileSystem files)
    {
        _root = root;
        _path = FleetRoot.BoardReviewsPath(root);
        _lockPath = Path.Combine(root, FleetRoot.FleetDir, "board-review.lock");
        _clock = clock;
        _boards = boards;
        _probe = probe;
        _files = files;
    }

    public BoardReviewState Load()
    {
        if (!_files.FileExists(_path))
        {
            return new BoardReviewState();
        }

        try
        {
            return JsonSerializer.Deserialize<BoardReviewState>(_files.ReadAllText(_path), FleetJson.Options)
                   ?? new BoardReviewState();
        }
        catch (JsonException)
        {
            throw new FleetException("board review state is not valid JSON", "invalid_board_reviews");
        }
    }

    public BoardReviewStatus Status() =>
        Status(_probe.HasBoard(_root) && _boards.Open(_root).ListTasks(limit: 1).Count > 0);

    /// <summary>
    /// Reports the review status for a caller that already knows whether the
    /// board has tasks, so a query never opens the writable store itself.
    /// </summary>
    public BoardReviewStatus Status(bool hasTasks)
    {
        BoardReviewState state = Load();
        var interval = state.IntervalDays <= 0 ? 7 : state.IntervalDays;
        if (!hasTasks)
        {
            return new BoardReviewStatus { Due = false, IntervalDays = interval, TaskId = state.TaskId };
        }

        DateTimeOffset? last = null;
        if (!string.IsNullOrWhiteSpace(state.LastReviewedAt)
            && DateTimeOffset.TryParse(
                state.LastReviewedAt,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out DateTimeOffset parsed))
        {
            last = parsed;
        }

        DateTimeOffset now = _clock.UtcNow;
        DateTimeOffset next = last?.AddDays(interval) ?? now;
        var due = now >= next;
        return new BoardReviewStatus
        {
            Due = due,
            LastReviewedAt = state.LastReviewedAt,
            NextReviewAt = next.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
            IntervalDays = interval,
            TaskId = state.TaskId,
        };
    }

    public BoardReviewStatus MarkReviewed(int? intervalDays = null) =>
        Update(Reviewed(intervalDays), Status);

    /// <summary>Marks the review done using task presence the caller already knows.</summary>
    public BoardReviewStatus MarkReviewed(int? intervalDays, bool hasTasks) =>
        Update(Reviewed(intervalDays), () => Status(hasTasks));

    public BoardReviewStatus SetTask(string taskId) =>
        Update(Linked(taskId), Status);

    /// <summary>Links the review task using task presence the caller already knows.</summary>
    public BoardReviewStatus SetTask(string taskId, bool hasTasks) =>
        Update(Linked(taskId), () => Status(hasTasks));

    private Func<BoardReviewState, BoardReviewState> Reviewed(int? intervalDays) =>
        state => state with
        {
            LastReviewedAt = FleetTime.Format(_clock.UtcNow),
            IntervalDays = intervalDays is > 0 ? intervalDays.Value : state.IntervalDays,
            TaskId = null,
        };

    private static Func<BoardReviewState, BoardReviewState> Linked(string taskId) =>
        state => state with { TaskId = string.IsNullOrWhiteSpace(taskId) ? null : taskId };

    private BoardReviewStatus Update(
        Func<BoardReviewState, BoardReviewState> change,
        Func<BoardReviewStatus> status)
    {
        _files.CreateDirectory(Path.GetDirectoryName(_path)!);
        using Stream guard = Acquire();
        BoardReviewState next = change(Load());
        var temp = $"{_path}.{_files.ProcessId}.tmp";
        _files.WriteAllText(temp, JsonSerializer.Serialize(next, FleetJson.Options));
        _files.Move(temp, _path);
        return status();
    }

    private Stream Acquire()
    {
        DateTimeOffset deadline = _clock.UtcNow.AddSeconds(3);
        while (true)
        {
            try
            {
                return _files.OpenExclusive(_lockPath);
            }
            catch (IOException) when (_clock.UtcNow < deadline)
            {
                _clock.Sleep(TimeSpan.FromMilliseconds(50));
            }
            catch (IOException)
            {
                throw new FleetException("board review state is locked", "board_review_locked");
            }
        }
    }
}
