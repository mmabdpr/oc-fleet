using OcFleet.Core;
using OcFleet.Core.Logging;

namespace OcFleet.Diagnostics;

/// <summary>
/// Bounded, non-blocking producer pipeline. <see cref="TryEmit"/> validates,
/// redacts, sizes, and enqueues without waiting on the queue or the sink. One
/// pump drains batches, assigns the wire sequence in dispatch order, and keeps
/// at most one batch in flight. Sink failures are retried with a fixed budget,
/// then the batch is dropped and counted; the caller never observes sink I/O.
/// </summary>
public sealed class LogPipeline : ILogWrite, IAsyncDisposable
{
    private readonly ILogSink sink;
    private readonly ILogQueue queue;
    private readonly LogCatalog catalog;
    private readonly ILogRedactor redactor;
    private readonly IClock clock;
    private readonly LogPipelineOptions options;
    private readonly LogDropCounters drops = new();
    private readonly CoalescedSignal signal = new();
    private readonly CancellationTokenSource abort = new();
    private readonly object flushGate = new();
    private readonly TaskCompletionSource disposeCompletion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task pump;
    private TaskCompletionSource? flushWaiter;
    private long flushNormalBoundary;
    private long flushReservedBoundary;
    private long flushedNormal;
    private long flushedReserved;
    private long settledNormal;
    private long settledReserved;
    private long sequence;
    private long accepted;
    private long batches;
    private long sinkFailures;
    private int minimumLevel;
    private int stopping;
    private int disposing;
    private int pumpCompleted;

    public LogPipeline(
        ILogSink sink,
        ILogQueue queue,
        LogCatalog catalog,
        ILogRedactor redactor,
        IClock clock,
        LogPipelineOptions options)
    {
        this.sink = sink ?? throw new ArgumentNullException(nameof(sink));
        this.queue = queue ?? throw new ArgumentNullException(nameof(queue));
        this.catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        this.redactor = redactor ?? throw new ArgumentNullException(nameof(redactor));
        this.clock = clock ?? throw new ArgumentNullException(nameof(clock));
        this.options = options ?? throw new ArgumentNullException(nameof(options));
        options.Validate();
        minimumLevel = (int)options.MinimumLevel;
        pump = Task.Run(PumpAsync);
    }

    /// <summary>Volatile minimum level used by cheap producer-side gating.</summary>
    public LogLevel MinimumLevel
    {
        get => (LogLevel)Volatile.Read(ref minimumLevel);
        set
        {
            if (!Enum.IsDefined(value))
            {
                throw new ArgumentOutOfRangeException(nameof(value));
            }

            Volatile.Write(ref minimumLevel, (int)value);
        }
    }

    /// <summary>Coalesced flush waiters are never more than one object.</summary>
    public int PendingFlushWaiters => Volatile.Read(ref flushWaiter) is null ? 0 : 1;

    public LogPipelineStats Stats()
    {
        var telemetry = drops.Snapshot();
        return new LogPipelineStats(
            Interlocked.Read(ref accepted),
            telemetry.TotalFiltered,
            telemetry.TotalDropped,
            Interlocked.Read(ref batches),
            Interlocked.Read(ref sinkFailures),
            queue.Snapshot(),
            telemetry);
    }

    public bool IsEnabled(LogLevel level) => (int)level >= Volatile.Read(ref minimumLevel);

    public LogAdmission TryEmit(
        LogEventSpec spec,
        OperationContext context,
        LogFields? fields = null)
    {
        if (spec is null || context is null)
        {
            drops.Filtered(LogLevel.Debug, LogDropReason.InvalidEvent);
            return LogAdmission.Filtered;
        }

        if (!IsEnabled(spec.Level))
        {
            drops.Filtered(spec.Level, LogDropReason.BelowMinimumLevel);
            return LogAdmission.Filtered;
        }

        if (Volatile.Read(ref stopping) != 0)
        {
            drops.Dropped(spec.Level, LogDropReason.Stopped);
            return LogAdmission.Dropped;
        }

        if (queue.IsSaturated)
        {
            drops.Dropped(spec.Level, LogDropReason.QueueFull);
            return LogAdmission.Dropped;
        }

        if (!catalog.TryGet(spec.EventCode, out var definition))
        {
            drops.Filtered(spec.Level, LogDropReason.InvalidEvent);
            return LogAdmission.Filtered;
        }

        var candidateFields = fields ?? spec.Fields;
        if (!definition.AcceptsFields(candidateFields)
            || !ErrorAllowed(definition, spec.ErrorCode))
        {
            drops.Filtered(spec.Level, LogDropReason.InvalidEvent);
            return LogAdmission.Filtered;
        }

        try
        {
            var safeFields = redactor.Sanitize(candidateFields);
            var record = BuildRecord(spec, definition, context, safeFields);
            var wireBytes = LogRecordSizing.WireBytes(record);
            if (wireBytes > LogLimits.RecordMaxBytes
                && LogRecordJson.Measure(record) + LogLimits.RecordSequenceReserveBytes
                    > LogLimits.RecordMaxBytes)
            {
                drops.Filtered(spec.Level, LogDropReason.InvalidRecord);
                return LogAdmission.Filtered;
            }

            return Enqueue(record, wireBytes, LogRecordSizing.RetainedBytes(record));
        }
        catch (Exception)
        {
            // A producer emission is never allowed to affect the caller. A
            // redaction or serialization failure fails closed as a filtered,
            // schema-invalid record instead of escaping ILogWrite.TryEmit.
            drops.Filtered(spec.Level, LogDropReason.InvalidRecord);
            return LogAdmission.Filtered;
        }
    }

    private LogRecord BuildRecord(
        LogEventSpec spec,
        LogEventDefinition definition,
        OperationContext context,
        LogFields safeFields)
    {
        return new LogRecord
        {
            Timestamp = clock.UtcNow,
            Sequence = 0,
            Instance = options.Instance,
            Process = options.Process,
            Build = options.Build,
            Level = spec.Level,
            Subsystem = definition.Subsystem,
            Event = spec.EventCode,
            Outcome = spec.Outcome,
            DurationMicroseconds = spec.DurationMicroseconds,
            Attempt = spec.Attempt,
            ErrorCode = spec.ErrorCode,
            CorrelationId = context.CorrelationId,
            SpanId = context.SpanId,
            ParentSpanId = context.ParentSpanId,
            WorkspaceRef = context.WorkspaceRef,
            TaskRef = context.TaskRef,
            SessionRef = context.SessionRef,
            Attributes = safeFields,
        };
    }

    /// <summary>
    /// Waits until every record admitted before the call has been handed to the
    /// sink (or permanently dropped by the sink-failure budget) and a sink
    /// flush completed after that point. Concurrent callers coalesce onto one
    /// waiter and the pump flushes as soon as the captured admission boundaries
    /// are settled, so continuous traffic cannot starve a flush.
    /// </summary>
    public async Task FlushAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var snapshot = queue.Snapshot();
        TaskCompletionSource? waiter = null;
        var waitForPump = false;
        lock (flushGate)
        {
            if (Volatile.Read(ref pumpCompleted) != 0)
            {
                waitForPump = true;
            }
            else if (!IsFlushed(snapshot.NormalAdmitted, snapshot.ReservedAdmitted))
            {
                flushNormalBoundary = Math.Max(flushNormalBoundary, snapshot.NormalAdmitted);
                flushReservedBoundary = Math.Max(flushReservedBoundary, snapshot.ReservedAdmitted);
                waiter = flushWaiter ??= new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        if (waitForPump)
        {
            await pump.WaitAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        if (waiter is null)
        {
            return;
        }

        signal.Pulse();
        await waiter.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposing, 1) != 0)
        {
            await disposeCompletion.Task.ConfigureAwait(false);
            return;
        }

        try
        {
            await DisposeCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            disposeCompletion.TrySetResult();
        }
    }

    private async Task DisposeCoreAsync()
    {
        Volatile.Write(ref stopping, 1);
        queue.Close();
        signal.Pulse();
        using var deadline = new CancellationTokenSource(options.DrainTimeout);
        var drained = false;
        try
        {
            await pump.WaitAsync(deadline.Token).ConfigureAwait(false);
            drained = true;
        }
        catch (OperationCanceledException)
        {
            // The one shutdown deadline elapsed; the pump may still be inside a
            // sink call that ignores cancellation, so never await it again.
        }

        if (!drained)
        {
            abort.Cancel();
            AbandonRemaining();
        }

        try
        {
            await sink.FlushAsync(deadline.Token)
                .AsTask()
                .WaitAsync(deadline.Token)
                .ConfigureAwait(false);
        }
        catch (Exception)
        {
            Interlocked.Increment(ref sinkFailures);
        }

        CompleteFlushWaiters();
        if (drained)
        {
            abort.Dispose();
        }
    }

    private LogAdmission Enqueue(LogRecord record, int wireBytes, int retainedBytes)
    {
        var admission = queue.TryEnqueue(new LogEntry(record, wireBytes, retainedBytes));
        switch (admission)
        {
            case LogQueueAdmission.Accepted:
                Interlocked.Increment(ref accepted);
                signal.Pulse();
                return LogAdmission.Accepted;
            case LogQueueAdmission.Full:
                drops.Dropped(record.Level, LogDropReason.QueueFull);
                return LogAdmission.Dropped;
            case LogQueueAdmission.Contention:
                drops.Dropped(record.Level, LogDropReason.QueueContention);
                return LogAdmission.Dropped;
            case LogQueueAdmission.Closed:
                drops.Dropped(record.Level, LogDropReason.Stopped);
                return LogAdmission.Dropped;
            default:
                drops.Dropped(record.Level, LogDropReason.QueueFull);
                return LogAdmission.Dropped;
        }
    }

    private static bool ErrorAllowed(LogEventDefinition definition, string? errorCode)
    {
        return errorCode is null || definition.AllowedErrors.Contains(errorCode);
    }

    private async Task PumpAsync()
    {
        try
        {
            while (true)
            {
                if (await FlushIfDueAsync(abort.Token).ConfigureAwait(false))
                {
                    continue;
                }

                var snapshot = queue.Snapshot();
                if (snapshot.Count > 0)
                {
                    var batch = queue.DequeueBatch(
                        new LogBatchLimits(options.BatchMaxRecords, options.BatchMaxPayloadBytes));
                    if (!batch.Records.IsEmpty)
                    {
                        await ProcessBatchAsync(batch).ConfigureAwait(false);
                        Interlocked.Increment(ref batches);
                    }

                    await FlushIfDueAsync(abort.Token).ConfigureAwait(false);
                    continue;
                }

                if (Volatile.Read(ref stopping) != 0 && snapshot.Closed)
                {
                    break;
                }

                await signal.WaitAsync(abort.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Disposal cancels the abort token to unwind a stalled sink.
        }
        finally
        {
            Volatile.Write(ref pumpCompleted, 1);
            CompleteFlushWaiters();
        }
    }

    private async Task ProcessBatchAsync(LogBatch batch)
    {
        var assigned = AssignSequence(batch);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await sink.AppendBatchAsync(assigned.Records, abort.Token).ConfigureAwait(false);
                Settle(assigned);
                return;
            }
            catch (Exception)
            {
                Interlocked.Increment(ref sinkFailures);
                if (abort.IsCancellationRequested)
                {
                    throw new OperationCanceledException(abort.Token);
                }

                if (attempt >= options.SinkRetryAttempts)
                {
                    DropBatch(assigned);
                    Settle(assigned);
                    return;
                }

                await Task.Delay(options.SinkRetryDelay, abort.Token).ConfigureAwait(false);
            }
        }
    }

    private LogBatch AssignSequence(LogBatch batch)
    {
        var records = new LogRecord[batch.Records.Length];
        for (var index = 0; index < records.Length; index++)
        {
            records[index] = batch.Records.Span[index] with
            {
                Sequence = Interlocked.Increment(ref sequence),
            };
        }

        return batch with { Records = records };
    }

    private void Settle(LogBatch batch)
    {
        queue.Settle(batch);
        var normal = Math.Max(Volatile.Read(ref settledNormal), batch.NormalSettledThrough);
        var reserved = Math.Max(Volatile.Read(ref settledReserved), batch.ReservedSettledThrough);
        Volatile.Write(ref settledNormal, normal);
        Volatile.Write(ref settledReserved, reserved);
    }

    private void DropBatch(LogBatch batch)
    {
        foreach (var record in batch.Records.Span)
        {
            drops.Dropped(record.Level, LogDropReason.SinkFailure);
        }
    }

    private async Task<bool> FlushIfDueAsync(CancellationToken cancellationToken)
    {
        lock (flushGate)
        {
            if (flushWaiter is null || !IsSettled(flushNormalBoundary, flushReservedBoundary))
            {
                return false;
            }
        }

        try
        {
            await sink.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception)
        {
            Interlocked.Increment(ref sinkFailures);
        }

        lock (flushGate)
        {
            flushedNormal = Volatile.Read(ref settledNormal);
            flushedReserved = Volatile.Read(ref settledReserved);
            if (IsFlushed(flushNormalBoundary, flushReservedBoundary))
            {
                var completed = flushWaiter;
                flushWaiter = null;
                Complete(completed);
            }
        }

        return true;
    }

    private bool IsSettled(long normalBoundary, long reservedBoundary) =>
        Volatile.Read(ref settledNormal) >= normalBoundary
        && Volatile.Read(ref settledReserved) >= reservedBoundary;

    private bool IsFlushed(long normalBoundary, long reservedBoundary) =>
        Volatile.Read(ref flushedNormal) >= normalBoundary
        && Volatile.Read(ref flushedReserved) >= reservedBoundary;

    private void AbandonRemaining()
    {
        var remainder = queue.DrainRemaining();
        foreach (var level in remainder.Levels)
        {
            drops.Dropped(level, LogDropReason.ShutdownAbandoned);
        }
    }

    private void CompleteFlushWaiters()
    {
        lock (flushGate)
        {
            var waiter = flushWaiter;
            flushWaiter = null;
            Complete(waiter);
        }
    }

    private static void Complete(TaskCompletionSource? waiter) => waiter?.TrySetResult();
}
