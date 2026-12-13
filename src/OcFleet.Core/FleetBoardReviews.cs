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

    public FleetBoardReviews(string root, IBoardSource boards)
        : this(root, new SystemClock(), boards)
    {
    }

    public FleetBoardReviews(string root, IBoardSource boards, IBoardProbe probe)
        : this(root, new SystemClock(), boards, probe)
    {
    }

    internal FleetBoardReviews(string root, IClock clock, IBoardSource boards)
        : this(root, clock, boards, new SqliteBoardProbe())
    {
    }

    internal FleetBoardReviews(
        string root,
        IClock clock,
        IBoardSource boards,
        IBoardProbe probe)
    {
        _root = root;
        _path = FleetRoot.BoardReviewsPath(root);
        _lockPath = Path.Combine(root, FleetRoot.FleetDir, "board-review.lock");
        _clock = clock;
        _boards = boards;
        _probe = probe;
    }

    public BoardReviewState Load()
    {
        if (!File.Exists(_path))
        {
            return new BoardReviewState();
        }

        try
        {
            return JsonSerializer.Deserialize<BoardReviewState>(File.ReadAllText(_path), FleetJson.Options)
                   ?? new BoardReviewState();
        }
        catch (JsonException)
        {
            throw new FleetException("board review state is not valid JSON", "invalid_board_reviews");
        }
    }

    public BoardReviewStatus Status()
    {
        var state = Load();
        var interval = state.IntervalDays <= 0 ? 7 : state.IntervalDays;
        var hasTasks = _probe.HasBoard(_root)
                       && _boards.Open(_root).ListTasks(limit: 1).Count > 0;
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
                out var parsed))
        {
            last = parsed;
        }

        var now = _clock.UtcNow;
        var next = last?.AddDays(interval) ?? now;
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

    public BoardReviewStatus MarkReviewed(int? intervalDays = null)
    {
        return Update(state => state with
        {
            LastReviewedAt = FleetTime.Format(_clock.UtcNow),
            IntervalDays = intervalDays is > 0 ? intervalDays.Value : state.IntervalDays,
            TaskId = null,
        });
    }

    public BoardReviewStatus SetTask(string taskId)
    {
        return Update(state => state with { TaskId = string.IsNullOrWhiteSpace(taskId) ? null : taskId });
    }

    private BoardReviewStatus Update(Func<BoardReviewState, BoardReviewState> change)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        using var guard = Acquire();
        var next = change(Load());
        var temp = $"{_path}.{Environment.ProcessId}.tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(next, FleetJson.Options));
        File.Move(temp, _path, overwrite: true);
        return Status();
    }

    private FileStream Acquire()
    {
        var deadline = _clock.UtcNow.AddSeconds(3);
        while (true)
        {
            try
            {
                return new FileStream(_lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (_clock.UtcNow < deadline)
            {
                Thread.Sleep(50);
            }
            catch (IOException)
            {
                throw new FleetException("board review state is locked", "board_review_locked");
            }
        }
    }
}
