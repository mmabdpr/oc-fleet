using OcFleet.Core.Logging;

namespace OcFleet.Diagnostics;

/// <summary>
/// Bounded producer FIFO. Trace through info records may use only the normal
/// capacity; warn through fatal records may also use the reserved slots and
/// bytes and are drained first. Admission is a bounded try: the caller drops
/// on contention instead of waiting for the gate.
/// </summary>
#pragma warning disable CA1711 // Queue is the domain term fixed by the logging contract.
public sealed class BoundedLogQueue : ILogQueue
#pragma warning restore CA1711
{
    private readonly LogQueueLimits limits;
    private readonly ILogQueueGate gate;
    private readonly Queue<LogEntry> normal = new();
    private readonly Queue<LogEntry> reserved = new();
    private int normalBytes;
    private int reservedBytes;
    private long accepted;
    private long fullDrops;
    private long contentionDrops;
    private long dequeued;

    public BoundedLogQueue(LogQueueLimits limits, ILogQueueGate gate)
    {
        this.limits = limits ?? throw new ArgumentNullException(nameof(limits));
        this.gate = gate ?? throw new ArgumentNullException(nameof(gate));
    }

    public LogQueueAdmission TryEnqueue(LogEntry entry)
    {
        if (!gate.TryEnter())
        {
            Interlocked.Increment(ref contentionDrops);
            return LogQueueAdmission.Contention;
        }

        try
        {
            if (entry.Record.Level >= LogLevel.Warn)
            {
                if (normal.Count + reserved.Count >= limits.MaxRecords
                    || normalBytes + reservedBytes + entry.SizeBytes > limits.MaxBytes)
                {
                    fullDrops++;
                    return LogQueueAdmission.Full;
                }

                reserved.Enqueue(entry);
                reservedBytes += entry.SizeBytes;
            }
            else
            {
                if (normal.Count >= limits.NormalRecords
                    || normalBytes + entry.SizeBytes > limits.NormalBytes)
                {
                    fullDrops++;
                    return LogQueueAdmission.Full;
                }

                normal.Enqueue(entry);
                normalBytes += entry.SizeBytes;
            }

            accepted++;
            return LogQueueAdmission.Accepted;
        }
        finally
        {
            gate.Release();
        }
    }

    public LogBatch DequeueBatch(LogBatchLimits limits)
    {
        gate.Enter();
        try
        {
            var records = new List<LogRecord>();
            var payloadBytes = 0;
            payloadBytes = Drain(reserved, records, payloadBytes, ref reservedBytes, limits);
            payloadBytes = Drain(normal, records, payloadBytes, ref normalBytes, limits);
            if (records.Count == 0)
            {
                return LogBatch.Empty;
            }

            Interlocked.Add(ref dequeued, records.Count);
            return new LogBatch(records.ToArray(), payloadBytes);
        }
        finally
        {
            gate.Release();
        }
    }

    public LogQueueSnapshot Snapshot()
    {
        gate.Enter();
        try
        {
            return new LogQueueSnapshot(
                normal.Count + reserved.Count,
                normalBytes + reservedBytes,
                normal.Count,
                reserved.Count,
                accepted,
                fullDrops,
                contentionDrops,
                dequeued);
        }
        finally
        {
            gate.Release();
        }
    }

    private static int Drain(
        Queue<LogEntry> source,
        List<LogRecord> records,
        int payloadBytes,
        ref int sourceBytes,
        LogBatchLimits limits)
    {
        while (source.Count > 0 && records.Count < limits.MaxRecords)
        {
            var entry = source.Peek();
            if (records.Count > 0 && payloadBytes + entry.SizeBytes > limits.MaxPayloadBytes)
            {
                break;
            }

            source.Dequeue();
            sourceBytes -= entry.SizeBytes;
            records.Add(entry.Record);
            payloadBytes += entry.SizeBytes;
        }

        return payloadBytes;
    }
}
