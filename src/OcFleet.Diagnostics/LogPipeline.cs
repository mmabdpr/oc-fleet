using System.Diagnostics;
using OcFleet.Core;
using OcFleet.Core.Logging;

namespace OcFleet.Diagnostics;

/// <summary>
/// Bounded, non-blocking producer pipeline. <see cref="TryEmit"/> validates,
/// redacts, sizes, and enqueues without waiting on the queue or the sink. One
/// pump is the sole caller of the sink: it drains batches, assigns the wire
/// sequence in dispatch order, keeps at most one batch in flight, and performs
/// every flush, including the final shutdown flush, inside the one shutdown
/// deadline. Sink failures are retried inside an elapsed-time budget, then the
/// batch is dropped and counted; the caller never observes sink I/O.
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
    private FlushGeneration? activeFlush;
    private FlushGeneration? nextFlush;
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
    private int shutdownTimedOut;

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

    /// <summary>
    /// Flush generations are bounded: one active generation and at most one
    /// queued successor, so later callers can never extend an earlier boundary
    /// or attach an unbounded set of continuations.
    /// </summary>
    public int PendingFlushWaiters
    {
        get
        {
            lock (flushGate)
            {
                return (activeFlush is null ? 0 : 1) + (nextFlush is null ? 0 : 1);
            }
        }
    }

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
            || !ErrorAllowed(definition, spec.ErrorCode)
            || !definition.AllowsOutcome(spec.Outcome))
        {
            drops.Filtered(spec.Level, LogDropReason.InvalidEvent);
            return LogAdmission.Filtered;
        }

        try
        {
            var safeFields = redactor.Sanitize(candidateFields);
            if (!definition.AcceptsFields(safeFields))
            {
                // The redacted record is revalidated against the same typed field
                // rules the collector applies. A value a redactor removes from a
                // closed domain never reaches the sink as a schema-invalid record.
                drops.Filtered(spec.Level, LogDropReason.InvalidRecord);
                return LogAdmission.Filtered;
            }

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
    /// sink (or permanently dropped by the sink-failure or retry-timeout
    /// budget). The captured boundaries are frozen on first use; later callers
    /// join the active generation or the single bounded successor and never
    /// extend an earlier caller's boundary.
    /// </summary>
    public async Task FlushAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var snapshot = queue.Snapshot();
        var normalBoundary = snapshot.NormalAdmitted;
        var reservedBoundary = snapshot.ReservedAdmitted;
        while (true)
        {
            Task waitTask;
            var waitForPump = false;
            lock (flushGate)
            {
                if (Volatile.Read(ref pumpCompleted) != 0)
                {
                    waitTask = pump;
                    waitForPump = true;
                }
                else if (IsFlushed(normalBoundary, reservedBoundary))
                {
                    return;
                }
                else if (Volatile.Read(ref shutdownTimedOut) != 0)
                {
                    throw new LogFlushException(
                        "the logging pipeline shut down before the flush boundary was reached");
                }
                else if (activeFlush is null)
                {
                    activeFlush = new FlushGeneration(normalBoundary, reservedBoundary);
                    signal.Pulse();
                    waitTask = activeFlush.Completion.Task;
                }
                else if (normalBoundary <= activeFlush.NormalBoundary
                    && reservedBoundary <= activeFlush.ReservedBoundary)
                {
                    waitTask = activeFlush.Completion.Task;
                }
                else if (nextFlush is null)
                {
                    nextFlush = new FlushGeneration(normalBoundary, reservedBoundary);
                    signal.Pulse();
                    waitTask = nextFlush.Completion.Task;
                }
                else
                {
                    waitTask = nextFlush.Completion.Task;
                }
            }

            if (waitForPump)
            {
                await pump.WaitAsync(cancellationToken).ConfigureAwait(false);
                return;
            }

            await waitTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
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
            Volatile.Write(ref shutdownTimedOut, 1);
        }

        if (drained)
        {
            abort.Dispose();
            return;
        }

        // The one shutdown deadline elapsed. The pump may still be inside a sink
        // call that ignores cancellation, so it is never awaited again. Queued
        // records are abandoned; the in-flight batch stays owned by the pump and
        // may still be delivered, so it is never also counted as abandoned.
        Interlocked.Increment(ref sinkFailures);
        FailFlushWaiters(new LogFlushException(
            "the logging pipeline shut down before the flush boundary was reached"));
        AbandonRemaining();
        RequestAbort();
    }

    /// <summary>
    /// Requests cancellation without synchronously waiting for callbacks a sink
    /// may have registered on the token. The source is disposed only after the
    /// asynchronous cancellation completes.
    /// </summary>
    private void RequestAbort()
    {
        _ = abort.CancelAsync().ContinueWith(
            static (completed, state) =>
            {
                _ = completed.Exception;
                ((CancellationTokenSource)state!).Dispose();
            },
            abort,
            CancellationToken.None,
            TaskContinuationOptions.None,
            TaskScheduler.Default);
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
                if (await FlushDueAsync(abort.Token).ConfigureAwait(false))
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

                    continue;
                }

                if (Volatile.Read(ref stopping) != 0 && snapshot.Closed)
                {
                    await FinalFlushAsync(abort.Token).ConfigureAwait(false);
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
            FailFlushWaiters(new LogFlushException(
                "the logging pipeline stopped before the flush boundary was reached"));
        }
    }

    private async Task ProcessBatchAsync(LogBatch batch)
    {
        var assigned = AssignSequence(batch);
        var started = Stopwatch.GetTimestamp();
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await sink.AppendBatchAsync(assigned.Records, abort.Token).ConfigureAwait(false);
                Settle(assigned);
                return;
            }
            catch (OperationCanceledException) when (abort.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                Interlocked.Increment(ref sinkFailures);
                if (attempt >= options.SinkRetryAttempts)
                {
                    DropIfSettled(assigned, LogDropReason.SinkFailure);
                    return;
                }

                // The budget covers the whole batch: time spent inside the sink
                // call counts, not just the configured delays, and a second write
                // never starts while the first one is still active.
                var elapsed = Stopwatch.GetElapsedTime(started);
                if (elapsed + options.SinkRetryDelay >= options.SinkRetryBudget)
                {
                    DropIfSettled(assigned, LogDropReason.SinkTimeout);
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

    private bool Settle(LogBatch batch)
    {
        if (!queue.Settle(batch))
        {
            return false;
        }

        var normal = Math.Max(Volatile.Read(ref settledNormal), batch.NormalSettledThrough);
        var reserved = Math.Max(Volatile.Read(ref settledReserved), batch.ReservedSettledThrough);
        Volatile.Write(ref settledNormal, normal);
        Volatile.Write(ref settledReserved, reserved);
        return true;
    }

    private void DropIfSettled(LogBatch batch, LogDropReason reason)
    {
        if (!Settle(batch))
        {
            return;
        }

        foreach (var record in batch.Records.Span)
        {
            drops.Dropped(record.Level, reason);
        }
    }

    private async Task<bool> FlushDueAsync(CancellationToken cancellationToken)
    {
        FlushGeneration due;
        lock (flushGate)
        {
            if (activeFlush is null
                || !IsSettled(activeFlush.NormalBoundary, activeFlush.ReservedBoundary))
            {
                return false;
            }

            due = activeFlush;
        }

        Exception? failure = null;
        try
        {
            await sink.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            Interlocked.Increment(ref sinkFailures);
            failure = exception;
        }

        lock (flushGate)
        {
            if (ReferenceEquals(activeFlush, due))
            {
                activeFlush = null;
            }

            if (failure is null)
            {
                // Only a successful flush advances the durable watermark. A failed
                // flush leaves the same boundary pending, so a later caller
                // retries the sink instead of silently skipping it.
                flushedNormal = Volatile.Read(ref settledNormal);
                flushedReserved = Volatile.Read(ref settledReserved);
            }

            SettleGeneration(due, failure);
            PromoteNext();
        }

        return true;
    }

    private async Task FinalFlushAsync(CancellationToken cancellationToken)
    {
        Exception? failure = null;
        try
        {
            await sink.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            Interlocked.Increment(ref sinkFailures);
            failure = exception;
        }

        lock (flushGate)
        {
            if (failure is null)
            {
                flushedNormal = Volatile.Read(ref settledNormal);
                flushedReserved = Volatile.Read(ref settledReserved);
            }

            SettleGeneration(activeFlush, failure);
            activeFlush = null;
            SettleGeneration(nextFlush, failure);
            nextFlush = null;
        }
    }

    private void PromoteNext()
    {
        if (nextFlush is null)
        {
            return;
        }

        activeFlush = nextFlush;
        nextFlush = null;
    }

    private static void SettleGeneration(FlushGeneration? generation, Exception? failure)
    {
        if (generation is null)
        {
            return;
        }

        if (failure is null)
        {
            generation.Completion.TrySetResult();
        }
        else
        {
            generation.Completion.TrySetException(new LogFlushException(
                "the log sink flush failed",
                failure));
        }
    }

    private void FailFlushWaiters(LogFlushException exception)
    {
        lock (flushGate)
        {
            var active = activeFlush;
            activeFlush = null;
            var next = nextFlush;
            nextFlush = null;
            active?.Completion.TrySetException(exception);
            next?.Completion.TrySetException(exception);
        }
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

    private sealed class FlushGeneration
    {
        public FlushGeneration(long normalBoundary, long reservedBoundary)
        {
            NormalBoundary = normalBoundary;
            ReservedBoundary = reservedBoundary;
            Completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public long NormalBoundary { get; }

        public long ReservedBoundary { get; }

        public TaskCompletionSource Completion { get; }
    }
}
