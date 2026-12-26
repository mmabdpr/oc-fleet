using System.Collections.Concurrent;
using OcFleet.Core;

namespace OcFleet.Engine;

/// <summary>
/// Admission control for engine requests. Queries run beside each other and
/// beside a running command and never take a root lock; commands run one at a
/// time per root; restore and import run alone, with every other request
/// waiting for them and they waiting for every request in flight.
/// </summary>
internal interface IRootGate
{
    /// <summary>
    /// Runs a read-only request. The root lock is never taken. The one-time
    /// <paramref name="prepare"/> step (opening and upgrading the root's board)
    /// is the only part that goes through the root lock, once per root, so
    /// later reads can open the board without write access.
    /// </summary>
    Task<T> RunQueryAsync<T>(string root, string method, Action prepare, Func<T> work);

    /// <summary>Runs a command while holding the root lock.</summary>
    Task<T> RunCommandAsync<T>(string root, string method, Func<T> work);

    /// <summary>Runs a command that must be the only request in flight.</summary>
    Task<T> RunExclusiveAsync<T>(string root, string method, Func<T> work);
}

/// <summary>
/// The engine's <see cref="IRootGate"/>: one lock per root key plus an
/// engine-wide shared/exclusive gate. A request that cannot be admitted within
/// the busy wait fails with a <c>busy</c> error naming the method that is
/// running, so a caller sees what it is waiting behind.
/// </summary>
internal sealed class RootGate : IRootGate, IDisposable
{
    /// <summary>How long a request waits to be admitted before it is rejected as busy.</summary>
    internal static readonly TimeSpan DefaultBusyWait = TimeSpan.FromMinutes(2);

    /// <summary>The most requests that can be in flight at once.</summary>
    internal const int SharedPermits = 128;

    private readonly ConcurrentDictionary<string, RootState> roots;
    private readonly ConcurrentDictionary<long, string> active = new();
    private readonly SemaphoreSlim exclusiveTurn = new(1, 1);
    private readonly SemaphoreSlim shared = new(SharedPermits, SharedPermits);
    private readonly TimeSpan busyWait;
    private readonly TimeProvider time;
    private long sequence;

    internal RootGate(StringComparer comparer, TimeSpan busyWait, TimeProvider? time = null)
    {
        this.time = time ?? TimeProvider.System;
        roots = new ConcurrentDictionary<string, RootState>(comparer);
        this.busyWait = busyWait;
    }

    /// <summary>The methods currently running anywhere in the engine.</summary>
    internal IReadOnlyCollection<string> ActiveMethods => (IReadOnlyCollection<string>)active.Values;

    public async Task<T> RunQueryAsync<T>(string root, string method, Action prepare, Func<T> work)
    {
        await EnterSharedAsync().ConfigureAwait(false);
        var ticket = Track(method);
        try
        {
            RootState state = StateFor(root);
            if (!Volatile.Read(ref state.Prepared))
            {
                await PrepareAsync(state, prepare).ConfigureAwait(false);
            }

            return work();
        }
        finally
        {
            Untrack(ticket);
            shared.Release();
        }
    }

    public async Task<T> RunCommandAsync<T>(string root, string method, Func<T> work)
    {
        await EnterSharedAsync().ConfigureAwait(false);
        var ticket = Track(method);
        try
        {
            RootState state = StateFor(root);
            await AcquireRootAsync(state).ConfigureAwait(false);
            try
            {
                state.Running = method;
                return work();
            }
            finally
            {
                state.Running = string.Empty;
                state.Lock.Release();
            }
        }
        finally
        {
            Untrack(ticket);
            shared.Release();
        }
    }

    public async Task<T> RunExclusiveAsync<T>(string root, string method, Func<T> work)
    {
        // One deadline covers the turn and every permit, so admission is bounded
        // by the busy wait overall, not once per permit.
        using var deadline = new CancellationTokenSource(busyWait, time);
        if (!await TryWaitAsync(exclusiveTurn, deadline.Token).ConfigureAwait(false))
        {
            throw Busy(string.Join(", ", active.Values));
        }

        var ticket = Track(method);
        var held = 0;
        try
        {
            while (held < SharedPermits)
            {
                if (!await TryWaitAsync(shared, deadline.Token).ConfigureAwait(false))
                {
                    throw Busy(string.Join(", ", active.Where(pair => pair.Key != ticket).Select(pair => pair.Value)));
                }

                held++;
            }

            try
            {
                return work();
            }
            finally
            {
                // Restore or import may have replaced a board, so every root
                // prepares again before its next read.
                foreach (RootState state in roots.Values)
                {
                    Volatile.Write(ref state.Prepared, false);
                }
            }
        }
        finally
        {
            Untrack(ticket);
            if (held > 0)
            {
                shared.Release(held);
            }

            exclusiveTurn.Release();
        }
    }

    public void Dispose()
    {
        foreach (RootState state in roots.Values)
        {
            state.Dispose();
        }

        exclusiveTurn.Dispose();
        shared.Dispose();
    }

    private static async Task<bool> TryWaitAsync(SemaphoreSlim semaphore, CancellationToken token)
    {
        try
        {
            await semaphore.WaitAsync(token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private async Task EnterSharedAsync()
    {
        // One deadline on the injected clock covers the turn and the permit.
        // A waiting exclusive request holds the turn, so new requests queue
        // behind it instead of starving it.
        using var deadline = new CancellationTokenSource(busyWait, time);
        if (!await TryWaitAsync(exclusiveTurn, deadline.Token).ConfigureAwait(false))
        {
            throw Busy(string.Join(", ", active.Values));
        }

        exclusiveTurn.Release();
        if (!await TryWaitAsync(shared, deadline.Token).ConfigureAwait(false))
        {
            throw Busy(string.Join(", ", active.Values));
        }
    }

    private async Task AcquireRootAsync(RootState state)
    {
        using var deadline = new CancellationTokenSource(busyWait, time);
        if (!await TryWaitAsync(state.Lock, deadline.Token).ConfigureAwait(false))
        {
            throw Busy(state.Running);
        }
    }

    private async Task PrepareAsync(RootState state, Action prepare)
    {
        await AcquireRootAsync(state).ConfigureAwait(false);
        try
        {
            if (!state.Prepared)
            {
                state.Running = "prepare";
                prepare();
                Volatile.Write(ref state.Prepared, true);
            }
        }
        finally
        {
            state.Running = string.Empty;
            state.Lock.Release();
        }
    }

    private RootState StateFor(string root) => roots.GetOrAdd(root, static _ => new RootState());

    private long Track(string method)
    {
        var ticket = Interlocked.Increment(ref sequence);
        active[ticket] = method;
        return ticket;
    }

    private void Untrack(long ticket) => active.TryRemove(ticket, out _);

    private static FleetException Busy(string running) =>
        new($"engine busy running {running}", "busy");

    private sealed class RootState : IDisposable
    {
        internal readonly SemaphoreSlim Lock = new(1, 1);
        internal volatile string Running = string.Empty;
        internal bool Prepared;

        public void Dispose() => Lock.Dispose();
    }
}
