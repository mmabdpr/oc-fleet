using System.Globalization;
using System.Text.Json;

namespace OcFleet.Core;

public sealed record LoopObservation
{
    public bool Force { get; init; }
    public int? ContextTokens { get; init; }
    public bool CompactionFailed { get; init; }
    public bool SessionExists { get; init; } = true;
    public long? SessionBusyAt { get; init; }
    public long? SessionIdleAt { get; init; }
    public int PendingForms { get; init; }
    public string? FormTitle { get; init; }
    public string? LastMessageType { get; init; }
    public string? LastMessageText { get; init; }
}

public sealed record LoopDecision
{
    public required string Action { get; init; }
    public required string Reason { get; init; }
    public required bool Paused { get; init; }
    public required bool NeedsTick { get; init; }
    public IReadOnlyList<string> Reasons { get; init; } = [];
    public int? ContextTokens { get; init; }
    public required int ContextLimit { get; init; }
    public string? NextTickAt { get; init; }
    public required string Phase { get; init; }

    /// <summary>Peak-hour schedule config failure that was skipped (admission fails open), or null.</summary>
    public string? ConfigDiagnostic { get; init; }
}

public sealed record LoopState
{
    public int Schema { get; init; } = 1;
    public int Ticks { get; init; }
    public long? LastTickAt { get; init; }
    public long? NextTickAt { get; init; }
    public string? LastBoardSignature { get; init; }
    public int ConsecutiveFailures { get; init; }
    public string? LastReason { get; init; }
}

public sealed record LoopStatusInfo
{
    public int Ticks { get; init; }
    public string? LastTickAt { get; init; }
    public string? NextTickAt { get; init; }
    public string? LastReason { get; init; }
    public int ConsecutiveFailures { get; init; }
    public int ContextLimit { get; init; }
    public int NoProgressBackoffSeconds { get; init; }
    public string? Phase { get; init; }
    public string? WaitingFor { get; init; }
    public bool Paused { get; init; }
    public string? PausedReason { get; init; }

    /// <summary>Why the peak-hour schedule could not be evaluated (admission fails open), or null.</summary>
    public string? ConfigDiagnostic { get; init; }
}

/// <summary>
/// The single durable pause marker for automatic ticks. The presence of the
/// marker is authoritative; the payload carries why the pause was requested so
/// status, the GUI, and the TUI can explain it.
/// </summary>
public sealed record LoopPauseState
{
    public bool Paused { get; init; }
    public string? Reason { get; init; }
    public string? PausedAt { get; init; }

    /// <summary>
    /// What produced the pause: null for the manual marker, or
    /// <c>peak_hours</c> for the derived scheduled pause.
    /// </summary>
    public string? Source { get; init; }

    /// <summary>The active UTC window (<c>HH:mm-HH:mm</c>) for a peak-hour pause.</summary>
    public string? Window { get; init; }

    /// <summary>
    /// Set when the config could not be read or validated, so the peak-hour
    /// schedule was skipped (fail open). Admission is never blocked by it.
    /// </summary>
    public string? ConfigDiagnostic { get; init; }

    /// <summary>
    /// True when the peak-hour schedule was evaluated for this snapshot. It is
    /// false when a manual marker short-circuited the read or the config could
    /// not be read, so no schedule state may be inferred from the snapshot.
    /// </summary>
    public bool ScheduleEvaluated { get; init; }
}

public sealed class FleetLoop
{
    public const int ContextLimit = 350_000;
    public const int NoProgressBackoffSeconds = 60;
    public const string PeakHourSource = "peak_hours";

    private static readonly long BackoffMs = NoProgressBackoffSeconds * 1_000L;
    private readonly string _root;
    private readonly IClock _clock;
    private readonly IFleetFileSystem _files;
    private readonly IBoardSource _boards;
    private readonly IBoardProbe _probe;
    private readonly string _path;
    private readonly string _lockPath;

    public FleetLoop(
        string root,
        IClock clock,
        IBoardSource boards,
        IFleetFileSystem files)
        : this(root, clock, boards, new SqliteBoardProbe(files), files)
    {
    }

    public FleetLoop(
        string root,
        IClock clock,
        IBoardSource boards,
        IBoardProbe probe,
        IFleetFileSystem files)
    {
        _root = root;
        _clock = clock;
        _files = files;
        _boards = boards;
        _probe = probe;
        _path = FleetRoot.LoopStatePath(root);
        _lockPath = Path.Combine(FleetRoot.LoopDir(root), "state.lock");
    }

    public bool Paused()
    {
        return PauseState().Paused;
    }

    /// <summary>
    /// The effective pause: the manual marker when present (always authoritative),
    /// otherwise a derived peak-hour pause. This is a pure read; it never writes
    /// or clears the marker.
    /// </summary>
    public LoopPauseState PauseState()
    {
        var manual = ManualPauseState();
        if (manual.Paused)
        {
            return manual;
        }

        var (peak, diagnostic) = PeakHourPause();
        return (peak ?? manual) with
        {
            ConfigDiagnostic = diagnostic,
            ScheduleEvaluated = diagnostic is null,
        };
    }

    /// <summary>The durable manual pause marker only, ignoring any schedule.</summary>
    public LoopPauseState ManualPauseState()
    {
        var path = FleetRoot.PausePath(_root);

        try
        {
            var state = JsonSerializer.Deserialize<LoopPauseState>(
                _files.ReadAllText(path),
                FleetJson.Options);
            return state is null
                ? new LoopPauseState { Paused = true }
                : state with { Paused = true };
        }
        catch (FileNotFoundException)
        {
            // The marker may be deleted by a concurrent resume between the
            // caller's look and this read: treat it as absent.
            return new LoopPauseState();
        }
        catch (DirectoryNotFoundException)
        {
            // No loop directory yet means no marker has ever been written.
            return new LoopPauseState();
        }
        catch (JsonException)
        {
            // A marker written by an older release (or any non-JSON content)
            // still means paused; only the reason is unavailable.
            return new LoopPauseState { Paused = true };
        }
    }

    private (LoopPauseState? Pause, string? Diagnostic) PeakHourPause()
    {
        PeakHourSchedule schedule;
        try
        {
            var path = Path.Combine(_root, FleetRoot.FleetDir, FleetRoot.ConfigName);
            schedule = FleetConfig.Load(_root, _files).PeakHours(path);
        }
        catch (FleetException exception)
        {
            // An unreadable or invalid config is reported by every config
            // consumer; the pause query must stay available, so it fails open
            // to the manual-only behavior.
            return (null, exception.Message);
        }

        var decision = schedule.Evaluate(_clock.UtcNow);
        return (
            decision.Active
                ? new LoopPauseState
                {
                    Paused = true,
                    Reason = decision.Reason(),
                    Source = PeakHourSource,
                    Window = decision.Window,
                }
                : null,
            null);
    }

    public bool Pause(string? reason = null)
    {
        var path = FleetRoot.PausePath(_root);
        _files.CreateDirectory(Path.GetDirectoryName(path)!);
        var state = new LoopPauseState
        {
            Paused = true,
            Reason = string.IsNullOrWhiteSpace(reason) ? "user requested" : reason.Trim(),
            PausedAt = _clock.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
        };
        _files.WriteAllText(path, JsonSerializer.Serialize(state, FleetJson.Options));
        return true;
    }

    public bool Resume()
    {
        _files.DeleteFile(FleetRoot.PausePath(_root));
        return true;
    }

    public BoardStatus Status(bool force = false) => Status(force, PauseState());

    private BoardStatus Status(bool force, LoopPauseState pause)
    {
        var paused = pause.Paused;
        var status = _boards.Open(_root).StatusSummary();
        if (paused)
        {
            status = status with
            {
                Paused = true,
                PausedReason = pause.Reason,
                NeedsTick = force && status.NeedsTick,
                Reasons = force ? status.Reasons : PauseReasons(pause),
            };
        }

        var allowed = force || !paused;
        if (allowed && new FleetRuleReviews(_root, _clock, _files).Status().Due)
        {
            status = status with
            {
                NeedsTick = true,
                Reasons = [.. status.Reasons, "project rules review due"],
            };
        }

        if (allowed && new FleetBoardReviews(_root, _clock, _boards, _probe, _files).Status().Due)
        {
            status = status with
            {
                NeedsTick = true,
                Reasons = [.. status.Reasons, "board review due"],
            };
        }

        return status;
    }

    public LoopDecision Decide(LoopObservation observation) => Decide(observation, PauseState());

    /// <summary>Decides using the pause snapshot the caller already observed.</summary>
    public LoopDecision Decide(LoopObservation observation, LoopPauseState pause) =>
        DecideCore(observation, pause) with { ConfigDiagnostic = pause.ConfigDiagnostic };

    private LoopDecision DecideCore(LoopObservation observation, LoopPauseState pause)
    {
        var paused = pause.Paused;
        var status = Status(observation.Force, pause);
        var phase = Phase(observation);
        var now = Now();
        var state = Load();

        if (paused && !observation.Force)
        {
            // Compaction is maintenance, not a tick: a paused idle loop still
            // gets its context bounded before the pause early return.
            if (phase == "idle"
                && observation.ContextTokens is int pausedTokens
                && pausedTokens >= ContextLimit)
            {
                return Decision(
                    "compact",
                    $"loop context is {pausedTokens} tokens; compacting while paused",
                    paused,
                    status,
                    observation,
                    phase,
                    state);
            }

            return Decision("wait", PauseReason(pause), paused, status, observation, phase, state);
        }

        if (phase == "working")
        {
            return Decision(
                "wait",
                "loop session is already working",
                paused,
                status,
                observation,
                phase,
                state);
        }

        if (phase == "waiting_for_user")
        {
            var detail = string.IsNullOrWhiteSpace(observation.FormTitle)
                ? string.Empty
                : $": {observation.FormTitle}";
            return Decision(
                "wait",
                $"loop session is waiting for user{detail}",
                paused,
                status,
                observation,
                phase,
                state);
        }

        if (!observation.Force && phase == "queued_tick")
        {
            return Decision(
                "wait",
                "a fleet tick is already queued",
                paused,
                status,
                observation,
                phase,
                state);
        }

        if (state.ConsecutiveFailures >= 3)
        {
            return Decision(
                "rotate",
                $"loop session failed {state.ConsecutiveFailures} consecutive ticks",
                paused,
                status,
                observation,
                phase,
                state);
        }

        if (observation.ContextTokens is int tokens && tokens >= ContextLimit)
        {
            if (observation.CompactionFailed)
            {
                return Decision(
                    "rotate",
                    $"full compaction failed at {tokens} context tokens",
                    paused,
                    status,
                    observation,
                    phase,
                    state);
            }

            return Decision(
                "compact",
                $"loop context is {tokens} tokens; compacting before the next tick",
                paused,
                status,
                observation,
                phase,
                state);
        }

        var signature = Signature(status);
        if (!observation.Force
            && state.NextTickAt is long nextTickAt
            && nextTickAt > now
            && state.LastBoardSignature == signature)
        {
            return Decision(
                "wait",
                "no board progress since the last tick",
                paused,
                status,
                observation,
                phase,
                state);
        }

        if (!observation.Force && !status.NeedsTick)
        {
            return Decision(
                "wait",
                "no actionable board work",
                paused,
                status,
                observation,
                phase,
                state);
        }

        Save(state with
        {
            LastTickAt = now,
            NextTickAt = null,
            LastBoardSignature = signature,
            LastReason = null,
        });
        return Decision(
            "tick",
            status.Reasons.Count > 0 ? string.Join("; ", status.Reasons) : "forced tick",
            paused,
            status,
            observation,
            phase,
            state);
    }

    public LoopStatusInfo RecordTick(bool success, bool waitingForUser, bool contextError, string? error)
    {
        var now = Now();
        var state = Load();
        var next = state with
        {
            LastReason = error,
            ConsecutiveFailures = success
                ? 0
                : contextError
                    ? 3
                    : state.ConsecutiveFailures + 1,
        };

        if (success)
        {
            next = next with { Ticks = state.Ticks + 1 };
            if (!waitingForUser)
            {
                var signature = Signature(Status(force: true));
                next = signature == state.LastBoardSignature
                    ? next with { NextTickAt = now + BackoffMs }
                    : next with { NextTickAt = null };
            }
            else
            {
                next = next with { NextTickAt = null };
            }
        }
        else
        {
            next = next with { NextTickAt = now + BackoffMs };
        }

        Save(next);
        return StatusInfo(next, PauseState());
    }

    public LoopStatusInfo StatusInfo()
    {
        return StatusInfo(Load(), PauseState());
    }

    public LoopStatusInfo StatusInfo(LoopObservation observation)
    {
        return StatusInfo(Load(), PauseState(), observation);
    }

    /// <summary>Reports status using the pause snapshot the caller already observed.</summary>
    public LoopStatusInfo StatusInfo(LoopObservation observation, LoopPauseState pause)
    {
        return StatusInfo(Load(), pause, observation);
    }

    public LoopStatusInfo Reset()
    {
        var next = new LoopState();
        Save(next);
        return StatusInfo(next, PauseState());
    }

    private static LoopStatusInfo StatusInfo(LoopState state, LoopPauseState pause, LoopObservation? observation = null)
    {
        return new LoopStatusInfo
        {
            Ticks = state.Ticks,
            LastTickAt = Iso(state.LastTickAt),
            NextTickAt = Iso(state.NextTickAt),
            LastReason = state.LastReason,
            ConsecutiveFailures = state.ConsecutiveFailures,
            ContextLimit = ContextLimit,
            NoProgressBackoffSeconds = NoProgressBackoffSeconds,
            Phase = observation is null ? null : Phase(observation),
            WaitingFor = observation?.PendingForms > 0 ? observation.FormTitle : null,
            Paused = pause.Paused,
            PausedReason = pause.Reason,
            ConfigDiagnostic = pause.ConfigDiagnostic,
        };
    }

    private static IReadOnlyList<string> PauseReasons(LoopPauseState pause)
    {
        return string.IsNullOrWhiteSpace(pause.Reason)
            ? ["paused"]
            : ["paused", $"pause reason: {pause.Reason}"];
    }

    private static string PauseReason(LoopPauseState pause)
    {
        return string.IsNullOrWhiteSpace(pause.Reason)
            ? "fleet auto-ticks are paused"
            : $"fleet auto-ticks are paused: {pause.Reason}";
    }

    private static LoopDecision Decision(
        string action,
        string reason,
        bool paused,
        BoardStatus status,
        LoopObservation observation,
        string phase,
        LoopState state) => new()
        {
            Action = action,
            Reason = reason,
            Paused = paused,
            NeedsTick = status.NeedsTick,
            Reasons = status.Reasons,
            ContextTokens = observation.ContextTokens,
            ContextLimit = ContextLimit,
            NextTickAt = Iso(state.NextTickAt),
            Phase = phase,
        };

    private static string Phase(LoopObservation observation)
    {
        if (observation.SessionBusyAt is long busy
            && (observation.SessionIdleAt is null || busy > observation.SessionIdleAt))
        {
            return "working";
        }

        if (observation.PendingForms > 0)
        {
            return "waiting_for_user";
        }

        if (string.Equals(observation.LastMessageType, "user", StringComparison.Ordinal)
            && string.Equals(
                observation.LastMessageText?.Trim(),
                "fleet tick",
                StringComparison.Ordinal))
        {
            return "queued_tick";
        }

        return "idle";
    }

    private static string Signature(BoardStatus status)
    {
        var stable = new
        {
            counts = status.Counts,
            wip = new
            {
                status.Wip.Doing,
                status.Wip.Max,
                status.Wip.Review,
                status.Wip.Load,
                status.Wip.MaxLoad,
                status.Wip.Mode,
            },
            needs_tick = status.NeedsTick,
            reasons = status.Reasons,
            in_flight = status.InFlight.Select(static task => new
            {
                task.Id,
                task.Owner,
                task.OwnerSession,
                task.Attempts,
                task.Worktree,
            }),
            reviews = status.ReviewsPending,
            ready = status.Ready,
            blocked = status.Blocked,
            done = status.DoneUnintegrated,
            expired = status.ExpiredLeases,
        };
        return JsonSerializer.Serialize(stable, FleetJson.Options);
    }

    private LoopState Load()
    {
        if (!_files.FileExists(_path))
        {
            return new LoopState();
        }

        try
        {
            return JsonSerializer.Deserialize<LoopState>(_files.ReadAllText(_path), FleetJson.Options)
                ?? new LoopState();
        }
        catch (JsonException)
        {
            return new LoopState();
        }
    }

    private void Save(LoopState state)
    {
        _files.CreateDirectory(Path.GetDirectoryName(_path)!);
        using var guard = Acquire();
        var temporary = $"{_path}.{_files.ProcessId}.tmp";
        _files.WriteAllText(temporary, JsonSerializer.Serialize(state, FleetJson.Options));
        _files.Move(temporary, _path);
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
                _clock.Sleep(TimeSpan.FromMilliseconds(50));
            }
            catch (IOException)
            {
                throw new FleetException("loop state is locked", "loop_state_locked");
            }
        }
    }

    private long Now() => _clock.UtcNow.ToUnixTimeMilliseconds();

    private static string? Iso(long? value) =>
        value is long timestamp
            ? DateTimeOffset.FromUnixTimeMilliseconds(timestamp)
                .ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)
            : null;
}
