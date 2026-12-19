using System.Reflection;
using OcFleet.Core.Logging;

namespace OcFleet.Tests;

/// <summary>Test kind: owned test double for contract and collaboration tests.</summary>
internal sealed class TestLogSink : ILogSink
{
    private readonly object sync = new();
    private readonly List<LogRecord> records = [];

    public int AppendCalls;

    public int FlushCalls;

    public int FailAppends;

    public int FailFlushes;

    public bool IgnoreCancellation { get; set; }

    public TaskCompletionSource AppendEntered { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource? AppendGate { get; set; }

    public TaskCompletionSource FlushEntered { get; } =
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
        ReadOnlyMemory<LogRecord> batch,
        CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref AppendCalls);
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
            records.AddRange(batch.ToArray());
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

        if (FailFlushes > 0)
        {
            FailFlushes--;
            throw new IOException("synthetic flush failure");
        }
    }
}

/// <summary>Test kind: owned queue double for deterministic admission and empty-batch paths.</summary>
internal sealed class StubLogQueue : ILogQueue
{
    public LogQueueAdmission Admission { get; set; } = LogQueueAdmission.Accepted;

    public int Count { get; set; }

    public bool ClearCountOnDequeue { get; set; }

    public LogBatch Batch { get; set; } = LogBatch.Empty;

    public long NormalAdmitted { get; set; }

    public long ReservedAdmitted { get; set; }

    public bool Closed { get; private set; }

    public bool IsSaturated { get; set; }

    public List<LogBatch> Settled { get; } = [];

    public LogQueueRemainder Remainder { get; set; } = LogQueueRemainder.Empty;

    public LogQueueAdmission TryEnqueue(LogEntry entry) => Admission;

    public LogBatch DequeueBatch(LogBatchLimits limits)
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
        return true;
    }

    public LogQueueSnapshot Snapshot() => new(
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
        foreach (var pair in fields.Values)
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
