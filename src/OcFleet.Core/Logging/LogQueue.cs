namespace OcFleet.Core.Logging;

/// <summary>
/// Immutable queue item. Wire bytes are the serialized payload plus the reserved
/// sequence width used for batch budgeting; retained bytes are a conservative
/// upper bound on the live object graph so queue memory accounting cannot be
/// fooled by records that serialize small but retain many separately allocated
/// values.
/// </summary>
public readonly record struct LogEntry(LogRecord Record, int WireBytes, int RetainedBytes);

/// <summary>
/// Batch drained from a bounded queue, already within the batch caps. The
/// settled-through values are the highest per-lane admission ordinals contained
/// in the batch, which lets the pump prove a flush barrier after the batch is
/// handed to the sink or dropped.
/// </summary>
public sealed record LogBatch(
    ReadOnlyMemory<LogRecord> Records,
    int PayloadBytes,
    long NormalSettledThrough,
    long ReservedSettledThrough)
{
    public static LogBatch Empty { get; } = new(ReadOnlyMemory<LogRecord>.Empty, 0, 0, 0);
}

/// <summary>Record and byte caps applied while one batch is drained.</summary>
public readonly record struct LogBatchLimits(int MaxRecords, int MaxPayloadBytes)
{
    public static LogBatchLimits Default { get; } = new(
        LogLimits.BatchMaxRecords,
        LogLimits.PayloadMaxBytes);
}

/// <summary>Capacity policy for one bounded FIFO.</summary>
public sealed record LogQueueLimits
{
    public LogQueueLimits(int maxRecords, int maxBytes, int reservedRecords, int reservedBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxRecords);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);

        if (reservedRecords < 0 || reservedRecords >= maxRecords)
        {
            throw new ArgumentOutOfRangeException(nameof(reservedRecords));
        }

        if (reservedBytes < 0 || reservedBytes >= maxBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(reservedBytes));
        }

        MaxRecords = maxRecords;
        MaxBytes = maxBytes;
        ReservedRecords = reservedRecords;
        ReservedBytes = reservedBytes;
    }

    public int MaxRecords { get; }

    public int MaxBytes { get; }

    public int ReservedRecords { get; }

    public int ReservedBytes { get; }

    /// <summary>Capacity available to trace through info records.</summary>
    public int NormalRecords => MaxRecords - ReservedRecords;

    /// <summary>Byte capacity available to trace through info records.</summary>
    public int NormalBytes => MaxBytes - ReservedBytes;

    public static LogQueueLimits Producer { get; } = new(
        LogLimits.ProducerQueueRecords,
        LogLimits.ProducerQueueBytes,
        LogLimits.ProducerReservedRecords,
        LogLimits.ProducerReservedBytes);

    public static LogQueueLimits Collector { get; } = new(
        LogLimits.CollectorQueueRecords,
        LogLimits.CollectorQueueBytes,
        LogLimits.CollectorReservedRecords,
        LogLimits.CollectorReservedBytes);
}

/// <summary>Point-in-time queue accounting.</summary>
public sealed record LogQueueSnapshot(
    int Count,
    int Bytes,
    int NormalCount,
    int ReservedCount,
    long Accepted,
    long FullDrops,
    long ContentionDrops,
    long ClosedDrops,
    long Dequeued,
    long NormalAdmitted,
    long ReservedAdmitted,
    bool Closed);

/// <summary>
/// Everything a closing queue still owns: queued records plus the one batch a
/// consumer may have drained but not settled. Levels are enough to account the
/// records as dropped without retaining their payloads during shutdown.
/// </summary>
public sealed record LogQueueRemainder(IReadOnlyList<LogLevel> Levels)
{
    public static LogQueueRemainder Empty { get; } = new(Array.Empty<LogLevel>());
}

/// <summary>Non-blocking admission into a bounded queue.</summary>
#pragma warning disable CA1711 // Queue is the domain term fixed by the logging contract.
public interface ILogQueue
#pragma warning restore CA1711
{
    /// <summary>
    /// Lock-free saturation hint for the producer's cheap drop path. A false
    /// result never guarantees admission; the gated enqueue still checks the
    /// total and lane budgets.
    /// </summary>
    bool IsSaturated { get; }

    LogQueueAdmission TryEnqueue(LogEntry entry);

    LogBatch DequeueBatch(LogBatchLimits limits);

    /// <summary>
    /// Releases the capacity and accounting for a batch whose append succeeded
    /// or was permanently dropped. A batch drained by a consumer counts as
    /// in-flight until it is settled.
    /// </summary>
    void Settle(LogBatch batch);

    LogQueueSnapshot Snapshot();

    /// <summary>Stops further admissions. Records already queued stay queued.</summary>
    void Close();

    /// <summary>
    /// Drains every queued and in-flight record after the shutdown cutoff. The
    /// queue remains closed; later settlements are ignored.
    /// </summary>
    LogQueueRemainder DrainRemaining();
}
