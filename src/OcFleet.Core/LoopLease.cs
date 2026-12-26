namespace OcFleet.Core;

/// <summary>The outcome of arbitrating a request for the single loop-session lease.</summary>
public enum LoopLeaseOutcome
{
    /// <summary>The requester now holds the lease (a fresh grant, a renewal, or a dead-holder takeover).</summary>
    Granted,

    /// <summary>Another live owner holds the lease; the requester must not create a loop session.</summary>
    Held,

    /// <summary>The requester held the lease and gave it up.</summary>
    Released,

    /// <summary>The requester did not hold the lease, so a release changed nothing.</summary>
    NotHeld,
}

/// <summary>The current holder of the loop-session lease.</summary>
/// <param name="Owner">The opaque token of the owner that may create or replace the loop session.</param>
/// <param name="ExpiresAt">When the lease lapses if the owner never renews or releases it.</param>
public sealed record LoopLease(string Owner, DateTimeOffset ExpiresAt);

/// <summary>The verdict for one acquire or release request.</summary>
/// <param name="Outcome">What the requester must do.</param>
/// <param name="Lease">The lease after the request; null when nobody holds it.</param>
/// <param name="TookOver">True when a lapsed holder was displaced by this grant.</param>
public sealed record LoopLeaseDecision(LoopLeaseOutcome Outcome, LoopLease? Lease, bool TookOver)
{
    /// <summary>The stable wire name of <see cref="Outcome"/>.</summary>
    public string Action => Outcome switch
    {
        LoopLeaseOutcome.Granted => "granted",
        LoopLeaseOutcome.Held => "held",
        LoopLeaseOutcome.Released => "released",
        _ => "not_held",
    };
}

/// <summary>
/// Pure compare-and-swap arbitration for the single-owner loop-session lease.
/// Only the owner may create or replace the loop session, so concurrent tick
/// admission, restart, model recovery, and watchdog or refresh replacement
/// yield exactly one session creator. A holder that never released (a crashed
/// caller) loses the lease once it lapses. It reads no state and never touches
/// the board, workers, or the pause marker.
/// </summary>
public static class LoopLeaseArbiter
{
    /// <summary>Decide whether <paramref name="requester"/> may take the lease.</summary>
    /// <param name="current">The recorded lease, or null when none is held.</param>
    /// <param name="requester">The opaque owner token asking for the lease.</param>
    /// <param name="now">The current time.</param>
    /// <param name="ttl">How long a grant stays valid.</param>
    public static LoopLeaseDecision Acquire(LoopLease? current, string requester, DateTimeOffset now, TimeSpan ttl)
    {
        var owner = requester.Trim();
        var lapsed = current is not null && current.ExpiresAt <= now;
        if (current is not null && !lapsed && !string.Equals(current.Owner, owner, StringComparison.Ordinal))
        {
            return new LoopLeaseDecision(LoopLeaseOutcome.Held, current, false);
        }

        return new LoopLeaseDecision(
            LoopLeaseOutcome.Granted,
            new LoopLease(owner, now + ttl),
            lapsed && !string.Equals(current!.Owner, owner, StringComparison.Ordinal));
    }

    /// <summary>Decide the result of <paramref name="requester"/> giving up the lease.</summary>
    /// <param name="current">The recorded lease, or null when none is held.</param>
    /// <param name="requester">The opaque owner token releasing the lease.</param>
    public static LoopLeaseDecision Release(LoopLease? current, string requester) =>
        current is not null && string.Equals(current.Owner, requester.Trim(), StringComparison.Ordinal)
            ? new LoopLeaseDecision(LoopLeaseOutcome.Released, null, false)
            : new LoopLeaseDecision(LoopLeaseOutcome.NotHeld, current, false);
}

/// <summary>
/// The engine's per-project loop-session lease. It applies
/// <see cref="LoopLeaseArbiter"/> under a lock so two simultaneous acquires
/// produce one grant. <see cref="Status"/> is a query and never writes.
/// </summary>
public sealed class LoopLeaseTracker(IClock clock, TimeSpan ttl)
{
    private readonly object _gate = new();
    private LoopLease? _lease;

    /// <summary>Try to take (or renew) the lease for <paramref name="requester"/>.</summary>
    public LoopLeaseDecision Acquire(string requester)
    {
        lock (_gate)
        {
            LoopLeaseDecision decision = LoopLeaseArbiter.Acquire(_lease, requester, clock.UtcNow, ttl);
            _lease = decision.Lease;
            return decision;
        }
    }

    /// <summary>Give the lease up when <paramref name="requester"/> holds it.</summary>
    public LoopLeaseDecision Release(string requester)
    {
        lock (_gate)
        {
            LoopLeaseDecision decision = LoopLeaseArbiter.Release(_lease, requester);
            _lease = decision.Lease;
            return decision;
        }
    }

    /// <summary>The live lease, or null when nobody holds one or it lapsed. Never writes.</summary>
    public LoopLease? Status()
    {
        lock (_gate)
        {
            return _lease is not null && _lease.ExpiresAt > clock.UtcNow ? _lease : null;
        }
    }
}
