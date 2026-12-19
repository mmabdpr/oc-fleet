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
            await AppendGate.Task.WaitAsync(cancellationToken);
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

    public LogQueueAdmission TryEnqueue(LogEntry entry) => Admission;

    public LogBatch DequeueBatch(LogBatchLimits limits)
    {
        if (ClearCountOnDequeue)
        {
            Count = 0;
        }

        return Batch;
    }

    public LogQueueSnapshot Snapshot() => new(
        Count,
        0,
        Count,
        0,
        0,
        0,
        0,
        0);
}
