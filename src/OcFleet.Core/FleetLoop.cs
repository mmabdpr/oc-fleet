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

    /// <summary>How many claims the last admitted tick was required to attempt (0 when none).</summary>
    public int RequiredClaims { get; init; }

    /// <summary>True once any claim attempt (claimed, no task, or error) happened since the last admitted tick.</summary>
    public bool ClaimAttempted { get; init; }

    /// <summary>The stable violation code when a tick ended with required claims and no attempt, else null.</summary>
    public string? ClaimViolation { get; init; }

    /// <summary>When the violation was recorded (Unix milliseconds), else null.</summary>
    public long? ClaimViolationAt { get; init; }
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

    /// <summary>
    /// <see cref="FleetLoop.ClaimNotAttempted"/> when the last tick ended with
    /// required claims and no claim attempt, else null.
    /// </summary>
    public string? ClaimViolation { get; init; }

    /// <summary>When the claim violation was recorded (UTC), or null.</summary>
    public string? ClaimViolationAt { get; init; }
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

/// <summary>
/// The board facts a loop evaluation needs, supplied by a caller that already
/// bound the board. The loop reads them and never opens the store itself.
/// </summary>
public interface ILoopBoardReads
{
    BoardStatus StatusSummary();

    bool HasTasks();
}

public sealed class FleetLoop
{
    public const int ContextLimit = 350_000;
    public const int NoProgressBackoffSeconds = 60;
    public const string PeakHourSource = "peak_hours";

    /// <summary>The stable violation code: a tick required claims and made no claim attempt.</summary>
    public const string ClaimNotAttempted = "claim_not_attempted";

    private const long BackoffMs = NoProgressBackoffSeconds * 1_000L;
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

    /// <summary>
    /// Creates a loop that has no board source: every board read must come
    /// from the caller through <see cref="ILoopBoardReads"/>, so the loop can
    /// never open the writable store on its own.
    /// </summary>
    public FleetLoop(string root, IClock clock, IFleetFileSystem files)
        : this(root, clock, new UnboundBoards(), new UnboundBoards(), files)
    {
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
        LoopPauseState manual = ManualPauseState();
        if (manual.Paused)
        {
            return manual;
        }

        (LoopPauseState? peak, var diagnostic) = PeakHourPause();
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
            LoopPauseState? state = JsonSerializer.Deserialize<LoopPauseState>(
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

        PeakHourDecision decision = schedule.Evaluate(_clock.UtcNow);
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

    private BoardStatus Status(bool force, LoopPauseState pause) =>
        Status(force, pause, new OpenedBoardReads(_root, _boards, _probe));

    public BoardStatus Status(bool force, ILoopBoardReads board) => Status(force, PauseState(), board);

    private BoardStatus Status(bool force, LoopPauseState pause, ILoopBoardReads board)
    {
        var paused = pause.Paused;
        BoardStatus status = board.StatusSummary();
        if (paused)
        {
            status = status with
            {
                Paused = true,
                PausedReason = pause.Reason,
                NeedsTick = force && status.NeedsTick,
                RequiredClaims = force ? status.RequiredClaims : 0,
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

        if (allowed && new FleetBoardReviews(_root, _clock, _boards, _probe, _files).Status(board.HasTasks()).Due)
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
        Decide(observation, pause, new OpenedBoardReads(_root, _boards, _probe));

    /// <summary>Decides from board reads the caller already bound.</summary>
    public LoopDecision Decide(LoopObservation observation, LoopPauseState pause, ILoopBoardReads board) =>
        DecideCore(observation, pause, board) with { ConfigDiagnostic = pause.ConfigDiagnostic };

    private LoopDecision DecideCore(LoopObservation observation, LoopPauseState pause, ILoopBoardReads board)
    {
        var paused = pause.Paused;
        BoardStatus status = Status(observation.Force, pause, board);
        var phase = Phase(observation);
        var now = Now();
        LoopState state = Load();

        if (paused && !observation.Force)
        {
            return PausedDecision(observation, pause, status, phase, state);
        }

        return ActiveDecision(observation, pause, status, phase, now, state);
    }

    private static LoopDecision PausedDecision(
        LoopObservation observation,
        LoopPauseState pause,
        BoardStatus status,
        string phase,
        LoopState state)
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
                pause.Paused,
                status,
                observation,
                phase,
                state);
        }

        return Decision("wait", PauseReason(pause), pause.Paused, status, observation, phase, state);
    }

    private LoopDecision ActiveDecision(
        LoopObservation observation,
        LoopPauseState pause,
        BoardStatus status,
        string phase,
        long now,
        LoopState state)
    {
        if (phase == "working")
        {
            return Decision(
                "wait",
                "loop session is already working",
                pause.Paused,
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
                pause.Paused,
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
                pause.Paused,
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
                pause.Paused,
                status,
                observation,
                phase,
                state);
        }

        return ContextDecision(observation, pause, status, phase, now, state);
    }

    private LoopDecision ContextDecision(
        LoopObservation observation,
        LoopPauseState pause,
        BoardStatus status,
        string phase,
        long now,
        LoopState state)
    {
        if (observation.ContextTokens is int tokens && tokens >= ContextLimit)
        {
            return ContextLimitDecision(observation, pause, status, phase, state, tokens);
        }

        return ProgressDecision(observation, pause, status, phase, now, state);
    }

    private static LoopDecision ContextLimitDecision(
        LoopObservation observation,
        LoopPauseState pause,
        BoardStatus status,
        string phase,
        LoopState state,
        int tokens)
    {
        if (observation.CompactionFailed)
        {
            return Decision(
                "rotate",
                $"full compaction failed at {tokens} context tokens",
                pause.Paused,
                status,
                observation,
                phase,
                state);
        }

        return Decision(
            "compact",
            $"loop context is {tokens} tokens; compacting before the next tick",
            pause.Paused,
            status,
            observation,
            phase,
            state);
    }

    private LoopDecision ProgressDecision(
        LoopObservation observation,
        LoopPauseState pause,
        BoardStatus status,
        string phase,
        long now,
        LoopState state)
    {
        var signature = Signature(status);
        if (!observation.Force
            && state.NextTickAt is long nextTickAt
            && nextTickAt > now
            && state.LastBoardSignature == signature)
        {
            return Decision(
                "wait",
                "no board progress since the last tick",
                pause.Paused,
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
                pause.Paused,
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
            RequiredClaims = status.RequiredClaims,
            ClaimAttempted = false,
            ClaimViolation = null,
            ClaimViolationAt = null,
        });
        return Decision(
            "tick",
            status.Reasons.Count > 0 ? string.Join("; ", status.Reasons) : "forced tick",
            pause.Paused,
            status,
            observation,
            phase,
            state);
    }

    public LoopStatusInfo RecordTick(bool success, bool waitingForUser, bool contextError, string? error) =>
        RecordTick(success, waitingForUser, contextError, error, new OpenedBoardReads(_root, _boards, _probe));

    /// <summary>Records a tick using board reads the caller already bound.</summary>
    public LoopStatusInfo RecordTick(
        bool success,
        bool waitingForUser,
        bool contextError,
        string? error,
        ILoopBoardReads board)
    {
        var now = Now();
        LoopState state = Load();
        LoopState next = state with
        {
            LastReason = error,
            ConsecutiveFailures = NextFailures(success, contextError, state.ConsecutiveFailures),
        };

        if (success)
        {
            next = next with { Ticks = state.Ticks + 1 };
            if (!waitingForUser)
            {
                var signature = Signature(Status(true, PauseState(), board));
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

        // The claim facts are re-read under the lock so an attempt recorded
        // while this tick was being evaluated is never overwritten.
        LoopState saved = Update(current => WithViolation(
            next with
            {
                RequiredClaims = current.RequiredClaims,
                ClaimAttempted = current.ClaimAttempted,
            },
            now));
        return StatusInfo(saved, PauseState());
    }

    private static int NextFailures(bool success, bool contextError, int consecutiveFailures)
    {
        if (success)
        {
            return 0;
        }

        return contextError ? 3 : consecutiveFailures + 1;
    }

    /// <summary>
    /// Command: record that a claim was attempted since the last admitted tick,
    /// whatever its result (task claimed, no eligible task, or an error). Any
    /// attempt satisfies the tick's claim requirement and clears a recorded
    /// violation. The read-modify-write runs inside the state lock.
    /// </summary>
    public void RecordClaimAttempt() =>
        Update(static current => current with
        {
            ClaimAttempted = true,
            ClaimViolation = null,
            ClaimViolationAt = null,
        });

    private static LoopState WithViolation(LoopState state, long now) =>
        state.RequiredClaims > 0 && !state.ClaimAttempted
            ? state with { ClaimViolation = ClaimNotAttempted, ClaimViolationAt = now }
            : state with { ClaimViolation = null, ClaimViolationAt = null };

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
            ClaimViolation = state.ClaimViolation,
            ClaimViolationAt = Iso(state.ClaimViolationAt),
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
        using Stream guard = Acquire();
        Write(state);
    }

    /// <summary>Reads, transforms, and writes the state as one step under the lock.</summary>
    private LoopState Update(Func<LoopState, LoopState> change)
    {
        _files.CreateDirectory(Path.GetDirectoryName(_path)!);
        using Stream guard = Acquire();
        LoopState next = change(Load());
        Write(next);
        return next;
    }

    private void Write(LoopState state)
    {
        var temporary = $"{_path}.{_files.ProcessId}.tmp";
        _files.WriteAllText(temporary, JsonSerializer.Serialize(state, FleetJson.Options));
        _files.Move(temporary, _path);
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

/// <summary>Reads board facts by opening the store; used only by callers with no bound board.</summary>
internal sealed class OpenedBoardReads(string root, IBoardSource boards, IBoardProbe probe) : ILoopBoardReads
{
    public BoardStatus StatusSummary() => boards.Open(root).StatusSummary();

    public bool HasTasks() => probe.HasBoard(root) && boards.Open(root).ListTasks(limit: 1).Count > 0;
}

/// <summary>Stands in for the board source of a loop whose callers always bind the board first.</summary>
internal sealed class UnboundBoards : IBoardSource, IBoardProbe
{
    public FleetBoard Open(string root) =>
        throw new FleetException("the loop has no board source; bind the board first", "board_not_bound");

    public bool HasBoard(string root) =>
        throw new FleetException("the loop has no board source; bind the board first", "board_not_bound");
}
