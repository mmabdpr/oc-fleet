namespace OcFleet.Core.Logging;

/// <summary>
/// Immutable queue item. The size is measured once when the record is
/// admitted so queue accounting and batch budgets agree without serializing a
/// record twice.
/// </summary>
public readonly record struct LogEntry(LogRecord Record, int SizeBytes);

/// <summary>Batch drained from a bounded queue, already within the batch caps.</summary>
public sealed record LogBatch(ReadOnlyMemory<LogRecord> Records, int PayloadBytes)
{
    public static LogBatch Empty { get; } = new(ReadOnlyMemory<LogRecord>.Empty, 0);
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
    long Dequeued);

/// <summary>Non-blocking admission into a bounded queue.</summary>
#pragma warning disable CA1711 // Queue is the domain term fixed by the logging contract.
public interface ILogQueue
#pragma warning restore CA1711
{
    LogQueueAdmission TryEnqueue(LogEntry entry);

    LogBatch DequeueBatch(LogBatchLimits limits);

    LogQueueSnapshot Snapshot();
}
