using System.Reflection;
using OcFleet.Core.Logging;
using OcFleet.Diagnostics;

namespace OcFleet.Tests;

/// <summary>Test kind: owned test double for contract and collaboration tests.</summary>
internal sealed class TestLogSink : ILogSink
{
    private readonly object sync = new();
    private readonly List<LogRecord> records = [];
    private int concurrentAppends;
    private int maxConcurrentAppends;

    public int AppendCalls;

    public int FlushCalls;

    public int FailAppends;

    public int FailFlushes;

    public bool IgnoreCancellation { get; set; }

    public Action? OnAppend { get; set; }

    public CancellationToken LastAppendToken { get; private set; }

    public int MaxConcurrentAppends => Volatile.Read(ref maxConcurrentAppends);

    public TaskCompletionSource AppendEntered { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource? AppendGate { get; set; }

    public TaskCompletionSource FlushEntered { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource FlushExited { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource? FlushGate { get; set; }

    public IReadOnlyList<LogRecord> Snapshot()
    {
        lock (sync)
        {
            return [.. records];
        }
    }

    public async ValueTask AppendBatchAsync(
        ReadOnlyMemory<LogRecord> records,
        CancellationToken cancellationToken)
    {
        var concurrent = Interlocked.Increment(ref concurrentAppends);
        UpdateMaxConcurrent(concurrent);
        try
        {
            Interlocked.Increment(ref AppendCalls);
            LastAppendToken = cancellationToken;
            OnAppend?.Invoke();
            AppendEntered.TrySetResult();
            if (AppendGate is not null)
            {
                if (IgnoreCancellation)
                {
                    await AppendGate.Task;
                }
                else
                {
                    await AppendGate.Task.WaitAsync(cancellationToken);
                }
            }

            if (FailAppends > 0)
            {
                FailAppends--;
                throw new IOException("synthetic sink failure");
            }

            lock (sync)
            {
                this.records.AddRange(records.ToArray());
            }
        }
        finally
        {
            Interlocked.Decrement(ref concurrentAppends);
        }
    }

    public async ValueTask FlushAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref FlushCalls);
        FlushEntered.TrySetResult();
        if (FlushGate is not null)
        {
            await FlushGate.Task;
        }

        try
        {
            if (FailFlushes > 0)
            {
                FailFlushes--;
                throw new IOException("synthetic flush failure");
            }
        }
        finally
        {
            FlushExited.TrySetResult();
        }
    }

    private void UpdateMaxConcurrent(int concurrent)
    {
        var current = Volatile.Read(ref maxConcurrentAppends);
        while (concurrent > current)
        {
            var observed = Interlocked.CompareExchange(
                ref maxConcurrentAppends,
                concurrent,
                current);
            if (observed == current)
            {
                return;
            }

            current = observed;
        }
    }
}

/// <summary>
/// Test kind: owned gate adapter. Pipeline behavior tests serialize admission
/// with the pump so a valid emission never races the production gate's
/// non-blocking contention drop; queue tests cover the real Monitor gate.
/// </summary>
internal sealed class SerializedLogQueueGate : ILogQueueGate
{
    private readonly object gate = new();

    public bool TryEnter()
    {
        Monitor.Enter(gate);
        return true;
    }

    public void Enter() => Monitor.Enter(gate);

    public void Release() => Monitor.Exit(gate);
}

/// <summary>Test kind: owned queue double for deterministic admission and empty-batch paths.</summary>
internal sealed class StubLogQueue : ILogBuffer
{
    public LogQueueAdmission Admission { get; set; } = LogQueueAdmission.Accepted;

    public int Count { get; set; }

    public bool ClearCountOnDequeue { get; set; }

    public LogBatch Batch { get; set; } = LogBatch.Empty;

    public bool SettlementAccepted { get; set; } = true;

    public Exception? SnapshotException { get; set; }

    public bool ThrowSnapshotOnce { get; set; }

    public ManualResetEventSlim? SnapshotEntered { get; init; }

    public ManualResetEventSlim? SnapshotGate { get; init; }

    private int snapshotCalls;

    public long NormalAdmitted { get; set; }

    public long ReservedAdmitted { get; set; }

    public bool Closed { get; private set; }

    public bool IsSaturated { get; set; }

    public List<LogBatch> Settled { get; } = [];

    public LogQueueRemainder Remainder { get; set; } = LogQueueRemainder.Empty;

    public LogQueueAdmission TryEnqueue(LogEntry entry) => Admission;

    public LogBatch DequeueBatch(LogBatchLimits limits, LogFlushBoundary boundary)
    {
        if (ClearCountOnDequeue)
        {
            Count = 0;
        }

        return Batch;
    }

    public bool Settle(LogBatch batch)
    {
        Settled.Add(batch);
        return SettlementAccepted;
    }

    public LogQueueSnapshot Snapshot()
    {
        var call = Interlocked.Increment(ref snapshotCalls);
        if (call == 1)
        {
            SnapshotEntered?.Set();
            SnapshotGate?.Wait();
        }

        if (ThrowSnapshotOnce)
        {
            if (call == 1 && SnapshotException is not null)
            {
                Exception? exception = SnapshotException;
                SnapshotException = null;
                throw exception;
            }
        }
        else if (SnapshotException is not null)
        {
            throw SnapshotException;
        }

        return new LogQueueSnapshot(
            Count,
        0,
        Count,
        0,
        0,
        0,
        0,
        0,
            0,
            NormalAdmitted,
            ReservedAdmitted,
            Closed);
    }

    public void Close() => Closed = true;

    public LogQueueRemainder DrainRemaining() => Remainder;
}

/// <summary>Test kind: owned redactor double that fails every sanitize call.</summary>
internal sealed class ThrowingRedactor : ILogRedactor
{
    public int Calls { get; private set; }

    public LogFields Sanitize(LogFields fields)
    {
        Calls++;
        throw new InvalidOperationException("synthetic redaction failure");
    }
}

/// <summary>Test kind: owned redactor double that counts calls and preserves fields.</summary>
internal sealed class CountingRedactor : ILogRedactor
{
    public int Calls { get; private set; }

    public LogFields Sanitize(LogFields fields)
    {
        Calls++;
        return fields;
    }
}

/// <summary>Test kind: owned redactor double that returns a runtime-invalid value.</summary>
internal sealed class PoisonRedactor : ILogRedactor
{
    public LogFields Sanitize(LogFields fields) =>
        LogFields.From(("count", InvalidLogValue.Value));
}

/// <summary>
/// Test kind: owned redactor double that maps one closed-domain value onto
/// another value the same catalog field accepts, proving sanitized output is
/// revalidated rather than assumed valid.
/// </summary>
internal sealed class MappingRedactor : ILogRedactor
{
    private readonly string from;
    private readonly string to;

    public MappingRedactor(string from, string to)
    {
        this.from = from;
        this.to = to;
    }

    public LogFields Sanitize(LogFields fields)
    {
        var values = new KeyValuePair<string, LogValue>[fields.Values.Count];
        var index = 0;
        foreach (KeyValuePair<string, LogValue> pair in fields.Values)
        {
            values[index++] = pair.Value is { Kind: LogValueKind.Text } value
                && string.Equals(value.Text, from, StringComparison.Ordinal)
                ? new KeyValuePair<string, LogValue>(pair.Key, LogValue.FromText(to))
                : pair;
        }

        return new LogFields(values);
    }
}

/// <summary>
/// Test kind: owned sink double that blocks synchronously inside FlushAsync
/// before it returns its ValueTask, used to prove disposal is bounded even when
/// a sink does not yield.
/// </summary>
internal sealed class SynchronousBlockingSink : ILogSink
{
    public ManualResetEventSlim Gate { get; } = new(initialState: false);

    public ManualResetEventSlim Entered { get; } = new(initialState: false);

    public int Flushes { get; private set; }

    public ValueTask AppendBatchAsync(
        ReadOnlyMemory<LogRecord> records,
        CancellationToken cancellationToken)
    {
        return ValueTask.CompletedTask;
    }

    public ValueTask FlushAsync(CancellationToken cancellationToken)
    {
        Flushes++;
        Entered.Set();
        Gate.Wait(CancellationToken.None);
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// Test kind: owned sink double whose flush waits for the caller's cancellation
/// token, so shutdown can prove it observes cancellation instead of waiting
/// forever for a stalled flush.
/// </summary>
internal sealed class CancellationAwareFlushSink : ILogSink
{
    public TaskCompletionSource FlushEntered { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource FlushCancelled { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ValueTask AppendBatchAsync(
        ReadOnlyMemory<LogRecord> records,
        CancellationToken cancellationToken)
    {
        return ValueTask.CompletedTask;
    }

    public async ValueTask FlushAsync(CancellationToken cancellationToken)
    {
        FlushEntered.TrySetResult();
        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            FlushCancelled.TrySetResult();
            throw;
        }
    }
}

/// <summary>
/// Test kind: owned sink double whose append waits for the caller's deadline
/// token, proving the pipeline passes a cancellable per-batch deadline to a
/// cooperative sink instead of only cancelling on shutdown.
/// </summary>
internal sealed class CancellationAwareAppendSink : ILogSink
{
    public TaskCompletionSource AppendEntered { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource AppendCancelled { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public int AppendCalls { get; private set; }

    public async ValueTask AppendBatchAsync(
        ReadOnlyMemory<LogRecord> records,
        CancellationToken cancellationToken)
    {
        AppendCalls++;
        AppendEntered.TrySetResult();
        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            AppendCancelled.TrySetResult();
            throw;
        }
    }

    public ValueTask FlushAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
}

internal static class InvalidLogValue
{
    private static readonly ConstructorInfo Constructor = typeof(LogValue).GetConstructor(
        BindingFlags.Instance | BindingFlags.NonPublic,
        binder: null,
        [typeof(LogValueKind), typeof(long), typeof(bool), typeof(string), typeof(IReadOnlyList<LogValue>)],
        modifiers: null)!;

    public static LogValue Value { get; } =
        (LogValue)Constructor.Invoke([(LogValueKind)99, 0L, false, null, null]);
}

/// <summary>
/// Test kind: owned deterministic time-source double. It advances only by the
/// requested retry delay, so elapsed-budget and attempt-cap tests never race a
/// wall clock. All members are safe to call from the pump and the test thread.
/// </summary>
internal sealed class ManualLogTimeSource : ILogTimeSource
{
    private long timestamp;

    public ManualLogTimeSource(long? startTimestamp = null)
    {
        timestamp = startTimestamp ?? 0;
    }

    public List<TimeSpan> Delays { get; } = [];

    public bool AdvanceOnDelay { get; set; } = true;

    public long GetTimestamp() => Interlocked.Read(ref timestamp);

    public TimeSpan GetElapsedTime(long startTimestamp) =>
        TimeSpan.FromTicks(GetTimestamp() - startTimestamp);

    public Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Delays.Add(delay);
        if (AdvanceOnDelay)
        {
            Interlocked.Add(ref timestamp, delay.Ticks);
        }

        return Task.CompletedTask;
    }

    public void Advance(TimeSpan duration) => Interlocked.Add(ref timestamp, duration.Ticks);
}

/// <summary>
/// Test kind: owned time-source double. The pipeline enters a retry delay that
/// never advances unless the linked token cancels, so deadline and shutdown
/// cancellation paths are deterministic and never race wall time.
/// </summary>
internal sealed class StalledLogTimeSource : ILogTimeSource
{
    public TaskCompletionSource DelayEntered { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource DelayCancelled { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public long GetTimestamp() => 0;

    public TimeSpan GetElapsedTime(long startTimestamp) => TimeSpan.Zero;

    public async Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        DelayEntered.TrySetResult();
        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            DelayCancelled.TrySetResult();
            throw;
        }
    }
}

/// <summary>
/// Test kind: owned clock double for the shutdown drain deadline. A timer it
/// creates fires only when the test calls <see cref="FireAll"/>, so a deadline
/// never races real elapsed time.
/// </summary>
internal sealed class ManualDrainTimeProvider : TimeProvider
{
    private readonly List<ManualTimer> timers = [];

    public override ITimer CreateTimer(
        TimerCallback callback,
        object? state,
        TimeSpan dueTime,
        TimeSpan period)
    {
        var timer = new ManualTimer(callback, state);
        lock (timers)
        {
            timers.Add(timer);
        }

        return timer;
    }

    public void FireAll()
    {
        ManualTimer[] snapshot;
        lock (timers)
        {
            snapshot = [.. timers];
        }

        foreach (ManualTimer timer in snapshot)
        {
            timer.Fire();
        }
    }

    private sealed class ManualTimer(TimerCallback callback, object? state) : ITimer
    {
        public bool Change(TimeSpan dueTime, TimeSpan period) => true;

        public void Dispose()
        {
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public void Fire() => callback(state);
    }
}
