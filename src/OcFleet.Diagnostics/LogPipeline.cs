using System.Collections.Concurrent;
using System.Threading.Channels;
using OcFleet.Core;
using OcFleet.Core.Logging;

namespace OcFleet.Diagnostics;

/// <summary>
/// Bounded, non-blocking producer pipeline. <see cref="TryEmit"/> validates,
/// redacts, sizes, and enqueues without waiting on the queue or the sink. One
/// pump drains batches to the configured sink and keeps at most one batch in
/// flight. Sink failures are retried with a fixed budget, then the batch is
/// dropped and counted; the caller never observes sink I/O.
/// </summary>
public sealed class LogPipeline : ILogWrite, IAsyncDisposable
{
    private readonly ILogSink sink;
    private readonly ILogQueue queue;
    private readonly LogCatalog catalog;
    private readonly FleetRedactor redactor;
    private readonly IClock clock;
    private readonly LogPipelineOptions options;
    private readonly LogDropCounters drops = new();
    private readonly ConcurrentQueue<TaskCompletionSource> flushWaiters = new();
    private readonly PumpSignal signal = new();
    private readonly CancellationTokenSource abort = new();
    private readonly object flushGate = new();
    private readonly Task pump;
    private long sequence;
    private long accepted;
    private long batches;
    private long sinkFailures;
    private int minimumLevel;
    private int stopping;
    private int disposed;
    private bool pumpCompleted;

    public LogPipeline(
        ILogSink sink,
        ILogQueue queue,
        LogCatalog catalog,
        FleetRedactor redactor,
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

        if (!catalog.TryGet(spec.EventCode, out var definition))
        {
            drops.Filtered(spec.Level, LogDropReason.InvalidEvent);
            return LogAdmission.Filtered;
        }

        var candidateFields = fields ?? spec.Fields;
        if (!FieldsAllowed(definition, candidateFields)
            || !ErrorAllowed(definition, spec.ErrorCode))
        {
            drops.Filtered(spec.Level, LogDropReason.InvalidEvent);
            return LogAdmission.Filtered;
        }

        var safeFields = redactor.Sanitize(candidateFields);
        var record = new LogRecord
        {
            Timestamp = clock.UtcNow,
            Sequence = Interlocked.Increment(ref sequence),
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
        var size = LogRecordJson.Measure(record);
        if (size > LogLimits.RecordMaxBytes)
        {
            drops.Filtered(spec.Level, LogDropReason.InvalidRecord);
            return LogAdmission.Filtered;
        }

        return Enqueue(record, size);
    }

    /// <summary>
    /// Waits until every record accepted before the call is drained and the
    /// sink flush completes. A stopped pipeline waits for the pump instead.
    /// </summary>
    public async Task FlushAsync(CancellationToken cancellationToken = default)
    {
        TaskCompletionSource? waiter = null;
        lock (flushGate)
        {
            if (!pumpCompleted)
            {
                waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                flushWaiters.Enqueue(waiter);
            }
        }

        signal.Pulse();
        if (waiter is null)
        {
            await pump.WaitAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        await waiter.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        Volatile.Write(ref stopping, 1);
        signal.Pulse();
        using var timeout = new CancellationTokenSource(options.DrainTimeout);
        try
        {
            await pump.WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            abort.Cancel();
            await pump.ConfigureAwait(false);
        }

        try
        {
            using var flushTimeout = new CancellationTokenSource(options.DrainTimeout);
            await sink.FlushAsync(flushTimeout.Token)
                .AsTask()
                .WaitAsync(flushTimeout.Token)
                .ConfigureAwait(false);
        }
        catch (Exception)
        {
            Interlocked.Increment(ref sinkFailures);
        }

        abort.Dispose();
    }

    private LogAdmission Enqueue(LogRecord record, int size)
    {
        var admission = queue.TryEnqueue(new LogEntry(record, size));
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
            default:
                drops.Dropped(record.Level, LogDropReason.QueueFull);
                return LogAdmission.Dropped;
        }
    }

    private static bool FieldsAllowed(LogEventDefinition definition, LogFields fields)
    {
        foreach (var key in fields.Values.Keys)
        {
            if (!definition.AllowedFields.Contains(key))
            {
                return false;
            }
        }

        return true;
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
                await FlushIdleAsync().ConfigureAwait(false);
                if (queue.Snapshot().Count == 0)
                {
                    if (Volatile.Read(ref stopping) != 0)
                    {
                        break;
                    }

                    await signal.WaitAsync(abort.Token).ConfigureAwait(false);
                    continue;
                }

                var batch = queue.DequeueBatch(
                    new LogBatchLimits(options.BatchMaxRecords, options.BatchMaxPayloadBytes));
                if (batch.Records.IsEmpty)
                {
                    continue;
                }

                await WriteBatchAsync(batch).ConfigureAwait(false);
                Interlocked.Increment(ref batches);
            }
        }
        catch (OperationCanceledException)
        {
            // Disposal cancels the abort token to unwind a stalled sink.
        }
        finally
        {
            lock (flushGate)
            {
                pumpCompleted = true;
            }

            CompleteFlushWaiters();
        }
    }

    private async Task FlushIdleAsync()
    {
        if (queue.Snapshot().Count != 0 || flushWaiters.IsEmpty)
        {
            return;
        }

        try
        {
            await sink.FlushAsync(abort.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            Interlocked.Increment(ref sinkFailures);
        }

        CompleteFlushWaiters();
    }

    private async Task WriteBatchAsync(LogBatch batch)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await sink.AppendBatchAsync(batch.Records, abort.Token).ConfigureAwait(false);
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
                    DropBatch(batch);
                    return;
                }

                await Task.Delay(options.SinkRetryDelay, abort.Token).ConfigureAwait(false);
            }
        }
    }

    private void DropBatch(LogBatch batch)
    {
        foreach (var record in batch.Records.Span)
        {
            drops.Dropped(record.Level, LogDropReason.SinkFailure);
        }
    }

    private void CompleteFlushWaiters()
    {
        lock (flushGate)
        {
            while (flushWaiters.TryDequeue(out var waiter))
            {
                waiter.TrySetResult();
            }
        }
    }

    private sealed class PumpSignal
    {
        private readonly Channel<bool> channel = Channel.CreateBounded<bool>(
            new BoundedChannelOptions(1)
            {
                FullMode = BoundedChannelFullMode.DropWrite,
            });

        public void Pulse() => channel.Writer.TryWrite(true);

        public async ValueTask WaitAsync(CancellationToken cancellationToken)
        {
            await channel.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false);
            while (channel.Reader.TryRead(out _))
            {
                // Drain coalesced pulses; the queue itself holds the records.
            }
        }
    }
}
