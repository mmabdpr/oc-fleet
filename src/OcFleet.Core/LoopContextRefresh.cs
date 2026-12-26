namespace OcFleet.Core;

/// <summary>The stable reason codes a loop context refresh decision reports.</summary>
public static class LoopRefreshReasons
{
    /// <summary>The context is neither old, large, nor out of step with the board; nothing to refresh.</summary>
    public const string Fresh = "fresh";

    /// <summary>At least one required fact could not be read, so the policy will not act.</summary>
    public const string UnknownField = "unknown_field";

    /// <summary>A worker owned by the loop session is still running.</summary>
    public const string WorkersInFlight = "workers_in_flight";

    /// <summary>A reviewer owned by the loop session is still running.</summary>
    public const string ReviewersInFlight = "reviewers_in_flight";

    /// <summary>An architect owned by the loop session is still running.</summary>
    public const string ArchitectsInFlight = "architects_in_flight";

    /// <summary>A delivery (push or pull request) is waiting to be completed.</summary>
    public const string DeliveryPending = "delivery_pending";

    /// <summary>A reviewed branch is waiting to be merged.</summary>
    public const string MergePending = "merge_pending";

    /// <summary>The loop session is in the middle of a tool call.</summary>
    public const string ToolInFlight = "tool_in_flight";

    /// <summary>The context is older than the configured age limit.</summary>
    public const string ContextAge = "context_age";

    /// <summary>The context is larger than the configured size limit.</summary>
    public const string ContextSize = "context_size";

    /// <summary>The set of blocked tasks changed since the context began.</summary>
    public const string BlockDisagreement = "block_disagreement";
}

/// <summary>The three outcomes of a refresh decision.</summary>
public enum LoopRefreshAction
{
    /// <summary>The context is still good; nothing is deferred.</summary>
    Keep,

    /// <summary>The context is stale but a safe point has not arrived yet.</summary>
    Defer,

    /// <summary>The context is stale and it is safe to replace the loop session now.</summary>
    Refresh,
}

/// <summary>
/// What is known about the loop context and the work it owns at one poll. Every
/// fact is nullable: <see langword="null"/> means the fact could not be read.
/// </summary>
/// <param name="ContextAge">How long the loop context has existed.</param>
/// <param name="ContextTokens">How many tokens the loop context holds.</param>
/// <param name="BlockDisagreement">Whether the blocked-task set changed since the context began.</param>
/// <param name="InFlightWorkers">Workers owned by the loop session that are running.</param>
/// <param name="InFlightReviewers">Reviewers owned by the loop session that are running.</param>
/// <param name="InFlightArchitects">Architects owned by the loop session that are running.</param>
/// <param name="PendingDeliveries">Deliveries waiting to be completed.</param>
/// <param name="PendingMerges">Reviewed branches waiting to be merged.</param>
/// <param name="ToolInFlight">Whether the loop session is mid tool call.</param>
public sealed record LoopContextFacts(
    TimeSpan? ContextAge,
    long? ContextTokens,
    bool? BlockDisagreement,
    int? InFlightWorkers,
    int? InFlightReviewers,
    int? InFlightArchitects,
    int? PendingDeliveries,
    int? PendingMerges,
    bool? ToolInFlight);

/// <summary>The limits beyond which a context counts as stale; zero or less disables that limit.</summary>
/// <param name="MaxAge">Maximum context age.</param>
/// <param name="MaxTokens">Maximum context size in tokens.</param>
public sealed record LoopRefreshThresholds(TimeSpan MaxAge, long MaxTokens);

/// <summary>One refresh decision with its stable reason.</summary>
/// <param name="Action">What to do.</param>
/// <param name="Reason">One of <see cref="LoopRefreshReasons"/>.</param>
public sealed record LoopRefreshDecision(LoopRefreshAction Action, string Reason);

/// <summary>
/// Decides whether a stale loop context may be replaced now. It is pure: no
/// clock, no I/O. Staleness is judged first; only a stale context is then held
/// to the safe-point checks. Any unreadable fact defers, so a misread can never
/// restart a loop that is doing work.
/// </summary>
public static class LoopContextRefreshPolicy
{
    /// <summary>Decide Keep, Defer, or Refresh for one set of facts.</summary>
    public static LoopRefreshDecision Decide(LoopContextFacts facts, LoopRefreshThresholds thresholds)
    {
        if (ReadStale(facts) is not { } stale)
        {
            return Defer(LoopRefreshReasons.UnknownField);
        }

        var staleReason = StaleReason(stale.Age, stale.Tokens, stale.Disagreement, thresholds);
        if (staleReason is null)
        {
            return new LoopRefreshDecision(LoopRefreshAction.Keep, LoopRefreshReasons.Fresh);
        }

        if (ReadBusy(facts) is not { } busy)
        {
            return Defer(LoopRefreshReasons.UnknownField);
        }

        var busyReason = BusyReason(
            busy.Workers,
            busy.Reviewers,
            busy.Architects,
            busy.Deliveries,
            busy.Merges,
            busy.Tool);
        return busyReason is null
            ? new LoopRefreshDecision(LoopRefreshAction.Refresh, staleReason)
            : Defer(busyReason);
    }

    private static (TimeSpan Age, long Tokens, bool Disagreement)? ReadStale(LoopContextFacts facts) =>
        facts.ContextAge is { } age
        && facts.ContextTokens is { } tokens
        && facts.BlockDisagreement is { } disagreement
            ? (age, tokens, disagreement)
            : null;

    private static (int Workers, int Reviewers, int Architects, int Deliveries, int Merges, bool Tool)? ReadBusy(
        LoopContextFacts facts) =>
        facts.InFlightWorkers is { } workers
        && facts.InFlightReviewers is { } reviewers
        && facts.InFlightArchitects is { } architects
        && facts.PendingDeliveries is { } deliveries
        && facts.PendingMerges is { } merges
        && facts.ToolInFlight is { } tool
            ? (workers, reviewers, architects, deliveries, merges, tool)
            : null;

    private static string? BusyReason(
        int workers,
        int reviewers,
        int architects,
        int deliveries,
        int merges,
        bool tool)
    {
        if (workers > 0)
        {
            return LoopRefreshReasons.WorkersInFlight;
        }

        if (reviewers > 0)
        {
            return LoopRefreshReasons.ReviewersInFlight;
        }

        if (architects > 0)
        {
            return LoopRefreshReasons.ArchitectsInFlight;
        }

        if (deliveries > 0)
        {
            return LoopRefreshReasons.DeliveryPending;
        }

        if (merges > 0)
        {
            return LoopRefreshReasons.MergePending;
        }

        return tool ? LoopRefreshReasons.ToolInFlight : null;
    }

    private static LoopRefreshDecision Defer(string reason) => new(LoopRefreshAction.Defer, reason);

    private static string? StaleReason(
        TimeSpan age,
        long tokens,
        bool disagreement,
        LoopRefreshThresholds thresholds)
    {
        if (thresholds.MaxAge > TimeSpan.Zero && age >= thresholds.MaxAge)
        {
            return LoopRefreshReasons.ContextAge;
        }

        if (thresholds.MaxTokens > 0 && tokens >= thresholds.MaxTokens)
        {
            return LoopRefreshReasons.ContextSize;
        }

        return disagreement ? LoopRefreshReasons.BlockDisagreement : null;
    }
}

/// <summary>A read-only view of the refresh deferral for status.</summary>
/// <param name="LastDeferralReason">The reason of the current deferral run; null when none.</param>
/// <param name="DeferredSince">When the current deferral run began; null when none.</param>
/// <param name="MaxDeferralExceeded">Whether the run outlasted the configured limit.</param>
public sealed record LoopRefreshSnapshot(string? LastDeferralReason, DateTimeOffset? DeferredSince, bool MaxDeferralExceeded);

/// <summary>
/// Remembers why a stale loop context has not been refreshed yet and for how
/// long, and tracks the blocked-task baseline of the watched session. Time
/// comes only from the injected clock. <see cref="Record"/> and
/// <see cref="BlockDisagreement"/> are the commands; <see cref="Snapshot"/> is
/// the query and never advances state.
/// </summary>
public sealed class LoopRefreshTracker(IClock clock)
{
    private readonly object _gate = new();
    private string? _reason;
    private DateTimeOffset? _since;
    private string? _session;
    private string _baseline = string.Empty;

    /// <summary>
    /// Whether the blocked-task set differs from the one seen when this session
    /// was first observed; null when there is no session to compare against.
    /// </summary>
    public bool? BlockDisagreement(string? session, IEnumerable<string> blockedIds)
    {
        if (string.IsNullOrWhiteSpace(session))
        {
            return null;
        }

        var signature = string.Join('\n', blockedIds.Order(StringComparer.Ordinal));
        lock (_gate)
        {
            if (!string.Equals(_session, session, StringComparison.Ordinal))
            {
                _session = session;
                _baseline = signature;
            }

            return !string.Equals(_baseline, signature, StringComparison.Ordinal);
        }
    }

    /// <summary>Record one decision: a Defer starts or continues a run; Keep and Refresh end it.</summary>
    public void Record(LoopRefreshDecision decision)
    {
        lock (_gate)
        {
            if (decision.Action != LoopRefreshAction.Defer)
            {
                _reason = null;
                _since = null;
                return;
            }

            _reason = decision.Reason;
            _since ??= clock.UtcNow;
        }
    }

    /// <summary>The current view. <paramref name="maxDeferralMinutes"/> of 0 or less never warns.</summary>
    public LoopRefreshSnapshot Snapshot(int maxDeferralMinutes)
    {
        lock (_gate)
        {
            var exceeded = maxDeferralMinutes > 0
                           && _since is { } since
                           && clock.UtcNow - since >= TimeSpan.FromMinutes(maxDeferralMinutes);
            return new LoopRefreshSnapshot(_reason, _since, exceeded);
        }
    }
}
