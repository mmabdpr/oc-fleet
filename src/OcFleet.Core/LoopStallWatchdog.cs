namespace OcFleet.Core;

/// <summary>The stable state names a loop stall snapshot reports.</summary>
public static class LoopStallStates
{
    /// <summary>The watchdog is turned off (<c>loop_stall_minutes</c> is 0).</summary>
    public const string Disabled = "disabled";

    /// <summary>Nothing is actionable, work is in flight, or the loop is not busy: no stall is possible.</summary>
    public const string Idle = "idle";

    /// <summary>Work is waiting, the loop is busy, and the silence has not reached the threshold.</summary>
    public const string Watching = "watching";

    /// <summary>Work is waiting but the host did not report tool activity, so the engine cannot judge.</summary>
    public const string Unknown = "unknown";

    /// <summary>Work is waiting and the busy loop has been silent for the threshold or longer.</summary>
    public const string Stalled = "stalled";
}

/// <summary>What the plugin saw of the loop session and the board at one poll.</summary>
/// <param name="NeedsTick">Whether the board reports work the loop should act on.</param>
/// <param name="InFlight">How many tasks have a worker or reviewer running.</param>
/// <param name="Paused">Whether the pause marker (manual or scheduled) is set.</param>
/// <param name="Session">The live loop session id, or null/blank when none is tracked.</param>
/// <param name="Busy">Whether the host marks the session busy; null when the host could not say.</param>
/// <param name="PendingForms">How many unanswered forms the session shows.</param>
/// <param name="LastActivity">When the session last produced tool activity; null when the host could not say.</param>
/// <param name="ClaimViolation">Whether the last tick ended with required claims and no claim attempt; the watchdog then nudges once before it restarts.</param>
public sealed record LoopStallObservation(
    bool NeedsTick,
    int InFlight,
    bool Paused,
    string? Session,
    bool? Busy,
    int PendingForms,
    DateTimeOffset? LastActivity,
    bool ClaimViolation = false);

/// <summary>A read-only view of the watchdog for status and doctor.</summary>
/// <param name="State">One of <see cref="LoopStallStates"/>.</param>
/// <param name="ThresholdMinutes">The configured silence threshold; 0 means disabled.</param>
/// <param name="ElapsedSeconds">How long the loop has been silent with work waiting; 0 when not watching.</param>
/// <param name="Session">The session being watched, when there is one.</param>
/// <param name="LastOutcome">The outcome of the last restart request (for example <c>restarted</c>), if any.</param>
public sealed record LoopStallSnapshot(
    string State,
    int ThresholdMinutes,
    double ElapsedSeconds,
    string? Session,
    string? LastOutcome)
{
    /// <summary>Whether the loop is currently judged stalled.</summary>
    public bool Stalled => string.Equals(State, LoopStallStates.Stalled, StringComparison.Ordinal);
}

/// <summary>One observation's verdict: whether to restart, plus the resulting snapshot.</summary>
/// <param name="Restart">True exactly once per stall (and again only after a full threshold of retry suppression).</param>
/// <param name="Session">The session the restart should replace, when <paramref name="Restart"/> is true.</param>
/// <param name="Nudge">True once per stall episode, instead of a restart, when a claim violation is recorded: the host should re-prompt the loop before the next due observation restarts it.</param>
/// <param name="Snapshot">The state after this observation.</param>
public sealed record LoopStallDecision(bool Restart, string? Session, LoopStallSnapshot Snapshot, bool Nudge = false);

/// <summary>
/// Detects a loop session that is marked busy but has produced no tool activity
/// while the board has work waiting and nothing running. It is the engine-side
/// safety net for a wedged turn that no tick can interrupt.
///
/// <see cref="Observe"/> and <see cref="RecordOutcome"/> are the commands;
/// <see cref="Snapshot"/> is the query and never changes state. Time comes only
/// from the injected clock. One instance serves one project root, so roots never
/// share stall timing.
/// </summary>
public sealed class LoopStallWatchdog(IClock clock)
{
    private readonly object _gate = new();
    private string? _session;
    private DateTimeOffset _since;
    private DateTimeOffset _silentFrom;
    private string _state = LoopStallStates.Idle;
    private DateTimeOffset? _lastRequest;
    private string? _lastOutcome;
    private bool _nudged;

    /// <summary>Record one poll and decide whether the loop must be restarted.</summary>
    /// <param name="observation">What the plugin saw.</param>
    /// <param name="thresholdMinutes">The configured threshold; 0 or less disables the watchdog.</param>
    public LoopStallDecision Observe(LoopStallObservation observation, int thresholdMinutes)
    {
        lock (_gate)
        {
            DateTimeOffset now = clock.UtcNow;
            var session = string.IsNullOrWhiteSpace(observation.Session) ? null : observation.Session.Trim();
            if (thresholdMinutes <= 0)
            {
                Reset(LoopStallStates.Disabled);
                return Decide(false, null, thresholdMinutes, now);
            }

            if (!IsActionable(observation, session))
            {
                Reset(LoopStallStates.Idle);
                return Decide(false, null, thresholdMinutes, now);
            }

            if (!string.Equals(_session, session, StringComparison.Ordinal))
            {
                // A new session generation starts a fresh timer and forgets the old retry history.
                _session = session;
                _since = now;
                _lastRequest = null;
                _lastOutcome = null;
                _nudged = false;
            }

            if (observation.Busy is null || observation.LastActivity is null)
            {
                // Without a host activity signal the engine cannot tell a slow turn from a wedged one.
                _state = LoopStallStates.Unknown;
                _silentFrom = _since;
                return Decide(false, null, thresholdMinutes, now);
            }

            return ObserveActivity(observation, session, thresholdMinutes, now);
        }
    }

    private static bool IsActionable(LoopStallObservation observation, string? session) =>
        observation is { NeedsTick: true, InFlight: 0, Paused: false, PendingForms: 0 }
        && session is not null
        && observation.Busy != false;

    private LoopStallDecision ObserveActivity(
        LoopStallObservation observation,
        string? session,
        int thresholdMinutes,
        DateTimeOffset now)
    {
        _silentFrom = observation.LastActivity!.Value > _since ? observation.LastActivity.Value : _since;
        var stalled = now - _silentFrom >= TimeSpan.FromMinutes(thresholdMinutes);
        _state = stalled ? LoopStallStates.Stalled : LoopStallStates.Watching;
        if (!stalled)
        {
            _nudged = false;
        }

        var due = IsDue(stalled, _lastRequest, now, thresholdMinutes);
        if (due)
        {
            _lastRequest = now;
        }

        if (due && observation.ClaimViolation && !_nudged)
        {
            _nudged = true;
            return Decide(false, null, thresholdMinutes, now, nudge: true);
        }

        return Decide(due, due ? session : null, thresholdMinutes, now);
    }

    private static bool IsDue(
        bool stalled,
        DateTimeOffset? lastRequest,
        DateTimeOffset now,
        int thresholdMinutes) =>
        stalled
        && (lastRequest is null || now - lastRequest.Value >= TimeSpan.FromMinutes(thresholdMinutes));

    /// <summary>Record how the last restart request ended.</summary>
    /// <param name="session">The session the request targeted; ignored when it is no longer the watched one.</param>
    /// <param name="outcome">A short stable word such as <c>restarted</c> or <c>failed</c>.</param>
    public void RecordOutcome(string session, string outcome)
    {
        lock (_gate)
        {
            if (string.Equals(_session, session, StringComparison.Ordinal))
            {
                _lastOutcome = outcome;
            }
        }
    }

    /// <summary>The current view. Pure read: it never advances timers or requests a restart.</summary>
    /// <param name="thresholdMinutes">The configured threshold; 0 or less reports disabled.</param>
    public LoopStallSnapshot Snapshot(int thresholdMinutes)
    {
        lock (_gate)
        {
            return thresholdMinutes <= 0
                ? new LoopStallSnapshot(LoopStallStates.Disabled, 0, 0, null, null)
                : Project(thresholdMinutes, clock.UtcNow);
        }
    }

    private void Reset(string state)
    {
        _state = state;
        _session = null;
        _lastRequest = null;
        _lastOutcome = null;
        _nudged = false;
    }

    private LoopStallDecision Decide(
        bool restart,
        string? session,
        int thresholdMinutes,
        DateTimeOffset now,
        bool nudge = false) =>
        new(
            restart,
            session,
            thresholdMinutes <= 0
                ? new LoopStallSnapshot(LoopStallStates.Disabled, 0, 0, null, null)
                : Project(thresholdMinutes, now),
            nudge);

    private LoopStallSnapshot Project(int thresholdMinutes, DateTimeOffset now)
    {
        var watching = _state is LoopStallStates.Watching or LoopStallStates.Stalled or LoopStallStates.Unknown;
        var elapsed = watching ? Math.Max(0, (now - _silentFrom).TotalSeconds) : 0;
        var stalled = _state == LoopStallStates.Stalled
                      || (_state == LoopStallStates.Watching && elapsed >= thresholdMinutes * 60.0);
        var state = stalled ? LoopStallStates.Stalled : _state;
        return new LoopStallSnapshot(
            state == LoopStallStates.Disabled ? LoopStallStates.Idle : state,
            thresholdMinutes,
            elapsed,
            watching ? _session : null,
            _lastOutcome);
    }
}
