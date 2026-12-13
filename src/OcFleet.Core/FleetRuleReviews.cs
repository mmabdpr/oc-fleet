using System.Globalization;
using System.Text.Json;

namespace OcFleet.Core;

public sealed record RuleReviewStatus
{
    public required bool Due { get; init; }
    public string? LastReviewedAt { get; init; }
    public string? NextReviewAt { get; init; }
    public required int IntervalDays { get; init; }
    public string? TaskId { get; init; }
}

public sealed record RuleReviewState
{
    public int Schema { get; init; } = 1;
    public string? LastReviewedAt { get; init; }
    public int IntervalDays { get; init; } = 30;
    public string? TaskId { get; init; }
}

public sealed class FleetRuleReviews
{
    private readonly string _root;
    private readonly string _path;
    private readonly string _lockPath;
    private readonly IClock _clock;
    private readonly IFleetFileSystem _files;

    public FleetRuleReviews(string root, IFleetFileSystem files)
        : this(root, new SystemClock(), files)
    {
    }

    internal FleetRuleReviews(string root, IClock clock, IFleetFileSystem files)
    {
        _root = root;
        _path = FleetRoot.RuleReviewsPath(root);
        _lockPath = Path.Combine(root, FleetRoot.FleetDir, "rules-review.lock");
        _clock = clock;
        _files = files;
    }

    public RuleReviewState Load()
    {
        if (!_files.FileExists(_path))
        {
            return new RuleReviewState();
        }

        try
        {
            return JsonSerializer.Deserialize<RuleReviewState>(_files.ReadAllText(_path), FleetJson.Options)
                ?? new RuleReviewState();
        }
        catch (JsonException)
        {
            throw new FleetException("rules review state is not valid JSON", "invalid_rule_reviews");
        }
    }

    public RuleReviewStatus Status()
    {
        var state = Load();
        var interval = state.IntervalDays <= 0 ? 30 : state.IntervalDays;
        var hasRules = new FleetRules(_root, _files).List(includeInactive: true).Count > 0;
        if (!hasRules)
        {
            return new RuleReviewStatus { Due = false, IntervalDays = interval, TaskId = state.TaskId };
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
        return new RuleReviewStatus
        {
            Due = due,
            LastReviewedAt = state.LastReviewedAt,
            NextReviewAt = next.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
            IntervalDays = interval,
            TaskId = state.TaskId,
        };
    }

    public RuleReviewStatus MarkReviewed(int? intervalDays = null)
    {
        return Update(state => state with
        {
            LastReviewedAt = FleetTime.Format(_clock.UtcNow),
            IntervalDays = intervalDays is > 0 ? intervalDays.Value : state.IntervalDays,
            TaskId = null,
        });
    }

    public RuleReviewStatus SetTask(string taskId)
    {
        return Update(state => state with { TaskId = string.IsNullOrWhiteSpace(taskId) ? null : taskId });
    }

    private RuleReviewStatus Update(Func<RuleReviewState, RuleReviewState> change)
    {
        _files.CreateDirectory(Path.GetDirectoryName(_path)!);
        using var guard = Acquire();
        var next = change(Load());
        var temp = $"{_path}.{_files.ProcessId}.tmp";
        _files.WriteAllText(temp, JsonSerializer.Serialize(next, FleetJson.Options));
        _files.Move(temp, _path);
        return Status();
    }

    private Stream Acquire()
    {
        var deadline = _clock.UtcNow.AddSeconds(3);
        while (true)
        {
            try
            {
                return _files.OpenExclusive(_lockPath);
            }
            catch (IOException) when (_clock.UtcNow < deadline)
            {
                Thread.Sleep(50);
            }
        }
    }
}
