namespace OcFleet.Core;

/// <summary>The outcome of arbitrating a request to restart the loop session.</summary>
public enum LoopRestartOutcome
{
    /// <summary>The caller's session is still the live one: replace it with a fresh session.</summary>
    NeedsSession,

    /// <summary>Another restart already replaced the session the caller saw: do nothing.</summary>
    AlreadyReplaced,

    /// <summary>There is no live loop session to restart; the next tick starts one.</summary>
    NoSession,
}

/// <summary>The engine's verdict for one restart request.</summary>
/// <param name="Outcome">What the caller must do.</param>
/// <param name="Session">The live session id the verdict was reached against, when there is one.</param>
/// <param name="Paused">Whether the pause marker is set; restart never changes it.</param>
public sealed record LoopRestartPlan(LoopRestartOutcome Outcome, string? Session, bool Paused)
{
    /// <summary>The stable wire name of <see cref="Outcome"/>.</summary>
    public string Action => Outcome switch
    {
        LoopRestartOutcome.NeedsSession => "needs_session",
        LoopRestartOutcome.AlreadyReplaced => "already_replaced",
        _ => "no_session",
    };
}

/// <summary>
/// Pure compare-and-swap arbitration for restarting the loop session. The
/// caller passes the live session id it observed (<c>current</c>) and the id it
/// expects to replace (<c>expected</c>); only a request whose expectation still
/// matches may proceed, so concurrent restarts yield exactly one replacement.
/// It reads no state and never touches the board, leases, workers, or the
/// pause marker.
/// </summary>
public static class LoopRestartArbiter
{
    /// <summary>Decide whether a restart may proceed.</summary>
    /// <param name="current">The live loop session id, or null/blank when none is tracked.</param>
    /// <param name="expected">The session id the caller intends to replace, or null/blank to accept the live one.</param>
    /// <param name="paused">The pause marker state, passed through unchanged.</param>
    public static LoopRestartPlan Decide(string? current, string? expected, bool paused)
    {
        var live = string.IsNullOrWhiteSpace(current) ? null : current.Trim();
        if (live is null)
        {
            return new LoopRestartPlan(LoopRestartOutcome.NoSession, null, paused);
        }

        var token = string.IsNullOrWhiteSpace(expected) ? null : expected.Trim();
        return token is not null && !string.Equals(token, live, StringComparison.Ordinal)
            ? new LoopRestartPlan(LoopRestartOutcome.AlreadyReplaced, live, paused)
            : new LoopRestartPlan(LoopRestartOutcome.NeedsSession, live, paused);
    }
}
