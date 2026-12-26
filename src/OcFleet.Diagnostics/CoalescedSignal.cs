namespace OcFleet.Diagnostics;

/// <summary>
/// Coalescing wakeup used by the pump. Publishing a pulse is two
/// <see cref="Interlocked"/> exchanges plus an optional continuation; it never
/// acquires a monitor, channel lock, or semaphore that a blocked consumer could
/// hold. The consumer installs a source, then consumes a pending pulse, which
/// closes the install/pulse race without a lock. Pulses that arrive while the
/// consumer is running collapse into one pending wakeup.
/// </summary>
public sealed class CoalescedSignal
{
    private int pending;
    private TaskCompletionSource? waiter;

    public void Pulse()
    {
        Interlocked.Exchange(ref pending, 1);
        Interlocked.Exchange(ref waiter, null)?.TrySetResult();
    }

    public Task WaitAsync(CancellationToken cancellationToken)
    {
        var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource? existing = Interlocked.CompareExchange(ref waiter, source, null);
        if (existing is not null)
        {
            return existing.Task.WaitAsync(cancellationToken);
        }

        if (ConsumePending())
        {
            Interlocked.CompareExchange(ref waiter, null, source);
            source.TrySetResult();
        }

        return AwaitAndClearAsync(source, cancellationToken);
    }

    private async Task AwaitAndClearAsync(
        TaskCompletionSource source,
        CancellationToken cancellationToken)
    {
        try
        {
            await source.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.CompareExchange(ref waiter, null, source);
        }
    }

    private bool ConsumePending() => Interlocked.Exchange(ref pending, 0) != 0;
}
