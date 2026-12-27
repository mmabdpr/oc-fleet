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
    private const int MaxPendingFlushGenerations = 4;

    private readonly ILogSink sink;
    private readonly ILogBuffer queue;
    private readonly LogCatalog catalog;
    private readonly ILogRedactor redactor;
    private readonly IClock clock;
    private readonly ILogTimeSource timeSource;
    private readonly LogPipelineOptions options;
    private readonly LogDropCounters drops = new();
    private readonly CoalescedSignal signal = new();
    private readonly CancellationTokenSource abort = new();
    private readonly Lock flushGate = new();
    private readonly Lock sinkGate = new();
    private readonly List<FlushGeneration> flushGenerations = [];
    private readonly TaskCompletionSource disposeCompletion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task pump;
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
    private bool sinkCallsClosed;
    private Exception? terminalFailure;

    public LogPipeline(
        ILogSink sink,
        ILogBuffer queue,
        LogCatalog catalog,
        ILogRedactor redactor,
        IClock clock,
        ILogTimeSource timeSource,
        LogPipelineOptions options)
    {
        this.sink = sink ?? throw new ArgumentNullException(nameof(sink));
        this.queue = queue ?? throw new ArgumentNullException(nameof(queue));
        this.catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        this.redactor = redactor ?? throw new ArgumentNullException(nameof(redactor));
        this.clock = clock ?? throw new ArgumentNullException(nameof(clock));
        this.timeSource = timeSource ?? throw new ArgumentNullException(nameof(timeSource));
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
    /// Number of frozen flush generations still waiting for a sink flush. Flush
    /// requests are bounded: a caller covered by an existing generation shares
    /// its task directly, and at most <see cref="MaxPendingFlushGenerations"/>
    /// distinct boundaries can be pending, so a stalled sink cannot retain an
    /// unbounded number of waiters or continuations.
    /// </summary>
    public int PendingFlushWaiters
    {
        get
        {
            lock (flushGate)
            {
                return flushGenerations.Count;
            }
        }
    }

    public LogPipelineStats Stats()
    {
        LogDropTelemetry telemetry = drops.Snapshot();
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
        if (RejectBeforeLookup(spec, context) is { } rejected)
        {
            return rejected;
        }

        if (!catalog.TryGet(spec!.EventCode, out LogEventDefinition definition))
        {
            drops.Filtered(spec.Level, LogDropReason.InvalidEvent);
            return LogAdmission.Filtered;
        }

        LogFields candidateFields = fields ?? spec.Fields;
        if (!IsEventValid(definition, spec, candidateFields))
        {
            drops.Filtered(spec.Level, LogDropReason.InvalidEvent);
            return LogAdmission.Filtered;
        }

        try
        {
            return EmitValidated(spec, definition, context!, candidateFields);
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

    private LogAdmission? RejectBeforeLookup(LogEventSpec spec, OperationContext context)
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

        return null;
    }

    private static bool IsEventValid(
        LogEventDefinition definition,
        LogEventSpec spec,
        LogFields candidateFields)
    {
        return definition.AcceptsFields(candidateFields)
            && ErrorAllowed(definition, spec.ErrorCode)
            && definition.AllowsOutcome(spec.Outcome);
    }

    private LogAdmission EmitValidated(
        LogEventSpec spec,
        LogEventDefinition definition,
        OperationContext context,
        LogFields candidateFields)
    {
        LogFields safeFields = redactor.Sanitize(candidateFields);
        if (!definition.AcceptsFields(safeFields))
        {
            // The redacted record is revalidated against the same typed field
            // rules the collector applies. A value a redactor removes from a
            // closed domain never reaches the sink as a schema-invalid record.
            drops.Filtered(spec.Level, LogDropReason.InvalidRecord);
            return LogAdmission.Filtered;
        }

        LogRecord record = BuildRecord(spec, definition, context, safeFields);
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
    /// budget). Each distinct boundary creates one frozen generation; callers
    /// whose boundary an existing generation covers share that generation's task
    /// directly, so a stalled sink does not create one async state machine per
    /// caller. At most <see cref="MaxPendingFlushGenerations"/> boundaries are
    /// pending; a further distinct boundary fails fast instead of growing an
    /// unbounded continuation set.
    /// </summary>
    public Task FlushAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        LogQueueSnapshot snapshot = queue.Snapshot();
        return PlanFlush(snapshot.NormalAdmitted, snapshot.ReservedAdmitted, cancellationToken);
    }

    private Task PlanFlush(long normalBoundary, long reservedBoundary, CancellationToken cancellationToken)
    {
        Task waitTask;
        lock (flushGate)
        {
            if (IsFlushed(normalBoundary, reservedBoundary))
            {
                return Task.CompletedTask;
            }

            if (Volatile.Read(ref shutdownTimedOut) != 0)
            {
                return Task.FromException(ShutdownFlushException());
            }

            if (Volatile.Read(ref pumpCompleted) != 0)
            {
                return Task.FromException(TerminalFlushException());
            }

            FlushGeneration? generation = null;
            foreach (FlushGeneration candidate in flushGenerations)
            {
                if (normalBoundary <= candidate.NormalBoundary
                    && reservedBoundary <= candidate.ReservedBoundary)
                {
                    generation = candidate;
                    break;
                }
            }

            if (generation is null)
            {
                if (flushGenerations.Count >= MaxPendingFlushGenerations)
                {
                    return Task.FromException(new LogFlushException(
                        "too many pending flush requests; the logging pipeline cannot freeze another boundary"));
                }

                generation = new FlushGeneration(normalBoundary, reservedBoundary);
                flushGenerations.Add(generation);
                signal.Pulse();
            }

            waitTask = generation.Completion.Task;
        }

        return cancellationToken.CanBeCanceled ? waitTask.WaitAsync(cancellationToken) : waitTask;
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
        using var deadline = new CancellationTokenSource(options.DrainTimeout, options.DrainTimeProvider);
        var drained = false;
        try
        {
            await pump.WaitAsync(deadline.Token).ConfigureAwait(false);
            drained = true;
        }
        catch (OperationCanceledException)
        {
            // The deadline won the race against the pump. A pump that faulted
            // while the wait was cancelled records its own failure in PumpAsync,
            // so the cutoff below never misreports a fault as a clean stop.
            drained = pump.IsCompletedSuccessfully;
        }
        catch (Exception)
        {
            // The pump failed before the drain deadline. It is no longer using
            // the token source, so dispose it before surfacing the failure.
            abort.Dispose();
            throw;
        }

        if (drained)
        {
            abort.Dispose();
            return;
        }

        // The one shutdown deadline elapsed. The pump may still be inside a sink
        // call that ignores cancellation, so it is never awaited again. Closing
        // the sink-call gate is the first cutoff action: a pump that has not yet
        // passed the gate can never begin another sink call, while the call that
        // is already in flight is counted as unknown exactly once below. Queued
        // records are abandoned; the in-flight batch's final disposition is
        // unknown at the cutoff and is counted as shutdown_in_flight.
        CloseSinkCalls();
        Volatile.Write(ref shutdownTimedOut, 1);
        Interlocked.Increment(ref sinkFailures);
        FailFlushWaiters(ShutdownFlushException());
        AbandonRemaining();
        RequestAbort();
    }

    /// <summary>
    /// Closes the sink-call gate. A pump that passes the gate before this call
    /// is an in-flight call at the cutoff; every later check fails, so the gate
    /// and the cutoff have one total order.
    /// </summary>
    private void CloseSinkCalls()
    {
        lock (sinkGate)
        {
            sinkCallsClosed = true;
        }
    }

    /// <summary>
    /// Gate every sink invocation. The check happens immediately before the call
    /// so a pump that observed an open gate is the call in flight at the cutoff,
    /// never a new call that starts after the shutdown has closed the sink path.
    /// </summary>
    private void ThrowIfSinkCallsClosed()
    {
        lock (sinkGate)
        {
            if (sinkCallsClosed)
            {
                throw new OperationCanceledException(
                    "the logging pipeline stopped before the next sink call");
            }
        }
    }

    private bool SinkCallsAreClosed()
    {
        lock (sinkGate)
        {
            return sinkCallsClosed;
        }
    }

    /// <summary>
    /// Requests cancellation without synchronously waiting for callbacks a sink
    /// may have registered on the token. The source is disposed only after the
    /// asynchronous cancellation and the pump both finish, so a late append that
    /// ignored cancellation can never observe a disposed token source.
    /// </summary>
    private void RequestAbort()
    {
        _ = FinishAbortAsync();
    }

    private async Task FinishAbortAsync()
    {
        // The single drain deadline already elapsed, so disposal has returned
        // and cannot surface a pump fault. PumpAsync records a terminal failure
        // before rethrowing, and this catch covers any future pump path that
        // faults without doing so: a later flush observes the real failure
        // instead of a clean shutdown. Cancellation callback failures are
        // suppressed because the sink is already outside the accepted window.
        await abort.CancelAsync().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        try
        {
            await pump.ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            RecordTerminalFailure(exception);
        }
        finally
        {
            abort.Dispose();
        }
    }

    private void RecordTerminalFailure(Exception exception)
    {
        lock (flushGate)
        {
            if (terminalFailure is null)
            {
                terminalFailure = exception;
            }
        }
    }

    private LogAdmission Enqueue(LogRecord record, int wireBytes, int retainedBytes)
    {
        LogQueueAdmission admission = queue.TryEnqueue(new LogEntry(record, wireBytes, retainedBytes));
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
                ThrowIfSinkCallsClosed();
                if (await FlushDueAsync(abort.Token).ConfigureAwait(false))
                {
                    continue;
                }

                LogQueueSnapshot snapshot = queue.Snapshot();
                if (snapshot.Count > 0)
                {
                    await ProcessDequeuedBatchAsync().ConfigureAwait(false);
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
        catch (Exception exception)
        {
            // Preserve a pump failure that raced the one shutdown deadline. The
            // fire-and-forget abort path cannot throw to the caller, so the
            // recorded failure is surfaced by the next flush instead of being
            // suppressed as a clean timeout.
            RecordTerminalFailure(exception);
            throw;
        }
        finally
        {
            Volatile.Write(ref pumpCompleted, 1);
            FailFlushWaiters(TerminalFlushException());
        }
    }

    private async Task ProcessDequeuedBatchAsync()
    {
        LogBatch batch = queue.DequeueBatch(
            new LogBatchLimits(options.BatchMaxRecords, options.BatchMaxPayloadBytes),
            CurrentFlushBoundary());
        if (!batch.Records.IsEmpty)
        {
            await ProcessBatchAsync(batch).ConfigureAwait(false);
            Interlocked.Increment(ref batches);
        }
    }

    private LogFlushBoundary CurrentFlushBoundary()
    {
        lock (flushGate)
        {
            return flushGenerations.Count == 0
                ? LogFlushBoundary.None
                : new LogFlushBoundary(
                    flushGenerations[0].NormalBoundary,
                    flushGenerations[0].ReservedBoundary);
        }
    }

    private async Task ProcessBatchAsync(LogBatch batch)
    {
        ThrowIfSinkCallsClosed();
        LogBatch assigned = AssignSequence(batch);
        var started = timeSource.GetTimestamp();
        var attempt = 1;
        while (true)
        {
            ThrowIfSinkCallsClosed();
            TimeSpan elapsed = timeSource.GetElapsedTime(started);
            if (elapsed >= options.SinkRetryBudget)
            {
                // Classify elapsed exhaustion before the attempt cap: a retry
                // that resumes after the monotonic deadline must never start
                // another append or be reported as a plain sink failure.
                DropIfSettled(batch, assigned, LogDropReason.SinkTimeout);
                return;
            }

            TimeSpan remaining = options.SinkRetryBudget - elapsed;
            using var deadline = new CancellationTokenSource();
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(abort.Token, deadline.Token);
            deadline.CancelAfter(remaining);

            ThrowIfSinkCallsClosed();
            try
            {
                await sink.AppendBatchAsync(assigned.Records, linked.Token).ConfigureAwait(false);
                Settle(batch);
                return;
            }
            catch (OperationCanceledException) when (abort.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                DropIfSettled(batch, assigned, LogDropReason.SinkTimeout);
                return;
            }
            catch (Exception)
            {
                if (SinkCallsAreClosed())
                {
                    throw new OperationCanceledException(
                        "the logging pipeline shut down while an append was in flight");
                }

                Interlocked.Increment(ref sinkFailures);
                elapsed = timeSource.GetElapsedTime(started);
                if (elapsed >= options.SinkRetryBudget)
                {
                    DropIfSettled(batch, assigned, LogDropReason.SinkTimeout);
                    return;
                }

                if (attempt >= options.SinkRetryAttempts)
                {
                    DropIfSettled(batch, assigned, LogDropReason.SinkFailure);
                    return;
                }

                TimeSpan delay = options.SinkRetryDelay;
                TimeSpan budgetRemaining = options.SinkRetryBudget - elapsed;
                if (delay > budgetRemaining)
                {
                    delay = budgetRemaining;
                }

                try
                {
                    await timeSource.DelayAsync(delay, linked.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (abort.IsCancellationRequested)
                {
                    throw;
                }
                catch (OperationCanceledException)
                {
                    DropIfSettled(batch, assigned, LogDropReason.SinkTimeout);
                    return;
                }
            }

            attempt++;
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

    private void DropIfSettled(LogBatch claim, LogBatch assigned, LogDropReason reason)
    {
        if (!Settle(claim))
        {
            return;
        }

        foreach (LogRecord record in assigned.Records.Span)
        {
            drops.Dropped(record.Level, reason);
        }
    }

    private async Task<bool> FlushDueAsync(CancellationToken cancellationToken)
    {
        FlushGeneration due;
        lock (flushGate)
        {
            if (flushGenerations.Count == 0
                || !IsSettled(
                    flushGenerations[0].NormalBoundary,
                    flushGenerations[0].ReservedBoundary))
            {
                return false;
            }

            due = flushGenerations[0];
        }

        ThrowIfSinkCallsClosed();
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
            if (!flushGenerations.Remove(due))
            {
                // Shutdown abandoned the generation while the sink call ran; its
                // waiters were already failed and the boundary is closed.
                return true;
            }

            if (failure is null)
            {
                // Only a successful flush advances the durable watermark. A failed
                // flush leaves the same boundary pending, so a later caller retries
                // the sink instead of silently skipping it.
                flushedNormal = Volatile.Read(ref settledNormal);
                flushedReserved = Volatile.Read(ref settledReserved);
                due.Completion.TrySetResult();
            }
            else
            {
                due.Completion.TrySetException(new LogFlushException(
                    "the log sink flush failed",
                    failure));
            }
        }

        return true;
    }

    private async Task FinalFlushAsync(CancellationToken cancellationToken)
    {
        ThrowIfSinkCallsClosed();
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
                foreach (FlushGeneration generation in flushGenerations)
                {
                    generation.Completion.TrySetResult();
                }
            }
            else
            {
                // Preserve the terminal sink failure so a later FlushAsync for an
                // uncovered boundary reports the real failure, even when no flush
                // waiter was alive to observe this final attempt.
                Volatile.Write(ref terminalFailure, failure);
                foreach (FlushGeneration generation in flushGenerations)
                {
                    generation.Completion.TrySetException(new LogFlushException(
                        "the log sink flush failed",
                        failure));
                }
            }

            flushGenerations.Clear();
        }
    }

    private void FailFlushWaiters(LogFlushException exception)
    {
        lock (flushGate)
        {
            foreach (FlushGeneration generation in flushGenerations)
            {
                generation.Completion.TrySetException(exception);
            }

            flushGenerations.Clear();
        }
    }

    private LogFlushException ShutdownFlushException()
    {
        Exception? failure = Volatile.Read(ref terminalFailure);
        return failure is null
            ? new LogFlushException("the logging pipeline shut down before the flush boundary was reached")
            : new LogFlushException(
                "the logging pipeline shut down before the flush boundary was reached",
                failure);
    }

    private LogFlushException TerminalFlushException()
    {
        Exception? failure = Volatile.Read(ref terminalFailure);
        return failure is null
            ? new LogFlushException("the logging pipeline stopped before the flush boundary was reached")
            : new LogFlushException(
                "the logging pipeline stopped before the flush boundary was reached",
                failure);
    }

    private bool IsSettled(long normalBoundary, long reservedBoundary) =>
        Volatile.Read(ref settledNormal) >= normalBoundary
        && Volatile.Read(ref settledReserved) >= reservedBoundary;

    private bool IsFlushed(long normalBoundary, long reservedBoundary) =>
        Volatile.Read(ref flushedNormal) >= normalBoundary
        && Volatile.Read(ref flushedReserved) >= reservedBoundary;

    private void AbandonRemaining()
    {
        LogQueueRemainder remainder = queue.DrainRemaining();
        foreach (LogLevel level in remainder.Queued)
        {
            drops.Dropped(level, LogDropReason.ShutdownAbandoned);
        }

        foreach (LogLevel level in remainder.InFlight)
        {
            drops.Dropped(level, LogDropReason.ShutdownInFlight);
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
