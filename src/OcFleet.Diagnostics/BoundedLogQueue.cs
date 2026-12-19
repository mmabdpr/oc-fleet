using OcFleet.Core.Logging;

namespace OcFleet.Diagnostics;

/// <summary>
/// Bounded producer FIFO. Every admission first checks the total record and
/// retained-byte caps, then trace through info records additionally check the
/// normal lane so warn through fatal can use the reserved share. Admission is a
/// bounded try: the caller drops on contention instead of waiting for the gate.
/// The byte budget charges a conservative retained-size bound, so a record that
/// serializes under the cap but retains many small values cannot overshoot the
/// accounted memory. A single FIFO preserves global admission order, which
/// keeps the dispatched sequence strictly increasing within and across batches.
/// </summary>
#pragma warning disable CA1711 // Queue is the domain term fixed by the logging contract.
public sealed class BoundedLogQueue : ILogQueue
#pragma warning restore CA1711
{
    private readonly LogQueueLimits limits;
    private readonly ILogQueueGate gate;
    private readonly Queue<QueueEntry> entries = new();
    private readonly long[] inFlightByLevel = new long[Enum.GetValues<LogLevel>().Length];
    private int normalCount;
    private int reservedCount;
    private int normalBytes;
    private int reservedBytes;
    private int inFlightCount;
    private int volatileCount;
    private int volatileBytes;
    private long accepted;
    private long fullDrops;
    private long contentionDrops;
    private long closedDrops;
    private long dequeued;
    private long normalAdmitted;
    private long reservedAdmitted;
    private long admissionOrdinal;
    private bool closed;
    private bool drained;

    public BoundedLogQueue(LogQueueLimits limits, ILogQueueGate gate)
    {
        this.limits = limits ?? throw new ArgumentNullException(nameof(limits));
        this.gate = gate ?? throw new ArgumentNullException(nameof(gate));
    }

    /// <summary>Lock-free saturation hint for the producer's cheap drop path.</summary>
    public bool IsSaturated =>
        Volatile.Read(ref volatileCount) >= limits.MaxRecords
        || Volatile.Read(ref volatileBytes) >= limits.MaxBytes;

    public LogQueueAdmission TryEnqueue(LogEntry entry)
    {
        if (entry.Record is null)
        {
            throw new ArgumentNullException(nameof(entry));
        }

        if (entry.WireBytes <= 0 || entry.RetainedBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(entry), "queue entries need positive wire and retained sizes");
        }

        if (!gate.TryEnter())
        {
            Interlocked.Increment(ref contentionDrops);
            return LogQueueAdmission.Contention;
        }

        try
        {
            if (closed)
            {
                closedDrops++;
                return LogQueueAdmission.Closed;
            }

            if (entries.Count >= limits.MaxRecords
                || normalBytes + reservedBytes + entry.RetainedBytes > limits.MaxBytes)
            {
                fullDrops++;
                return LogQueueAdmission.Full;
            }

            var reservedLane = entry.Record.Level >= LogLevel.Warn;
            if (reservedLane)
            {
                reservedCount++;
                reservedBytes += entry.RetainedBytes;
            }
            else
            {
                if (normalCount >= limits.NormalRecords
                    || normalBytes + entry.RetainedBytes > limits.NormalBytes)
                {
                    fullDrops++;
                    return LogQueueAdmission.Full;
                }

                normalCount++;
                normalBytes += entry.RetainedBytes;
            }

            admissionOrdinal++;
            if (reservedLane)
            {
                reservedAdmitted = admissionOrdinal;
            }
            else
            {
                normalAdmitted = admissionOrdinal;
            }
            entries.Enqueue(new QueueEntry(
                entry.Record,
                entry.WireBytes,
                entry.RetainedBytes,
                admissionOrdinal,
                reservedLane));
            accepted++;
            Volatile.Write(ref volatileCount, entries.Count);
            Volatile.Write(ref volatileBytes, normalBytes + reservedBytes);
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
            if (drained)
            {
                return LogBatch.Empty;
            }

            var records = new List<LogRecord>();
            var payloadBytes = 0;
            long normalSettledThrough = 0;
            long reservedSettledThrough = 0;
            while (entries.Count > 0 && records.Count < limits.MaxRecords)
            {
                var entry = entries.Peek();
                if (records.Count > 0 && payloadBytes + entry.WireBytes > limits.MaxPayloadBytes)
                {
                    break;
                }

                entries.Dequeue();
                ReleaseLane(entry);
                if (entry.Reserved)
                {
                    reservedSettledThrough = entry.Ordinal;
                }
                else
                {
                    normalSettledThrough = entry.Ordinal;
                }

                records.Add(entry.Record);
                payloadBytes += entry.WireBytes;
            }

            if (records.Count == 0)
            {
                return LogBatch.Empty;
            }

            foreach (var record in records)
            {
                inFlightByLevel[(int)record.Level]++;
            }

            inFlightCount += records.Count;
            dequeued += records.Count;
            Volatile.Write(ref volatileCount, entries.Count);
            Volatile.Write(ref volatileBytes, normalBytes + reservedBytes);
            return new LogBatch(
                records.ToArray(),
                payloadBytes,
                normalSettledThrough,
                reservedSettledThrough);
        }
        finally
        {
            gate.Release();
        }
    }

    public void Settle(LogBatch batch)
    {
        gate.Enter();
        try
        {
            if (drained || batch.Records.IsEmpty)
            {
                return;
            }

            foreach (var record in batch.Records.Span)
            {
                inFlightByLevel[(int)record.Level]--;
            }

            inFlightCount -= batch.Records.Length;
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
                entries.Count,
                normalBytes + reservedBytes,
                normalCount,
                reservedCount,
                accepted,
                fullDrops,
                contentionDrops,
                closedDrops,
                dequeued,
                normalAdmitted,
                reservedAdmitted,
                closed);
        }
        finally
        {
            gate.Release();
        }
    }

    public void Close()
    {
        gate.Enter();
        try
        {
            closed = true;
        }
        finally
        {
            gate.Release();
        }
    }

    public LogQueueRemainder DrainRemaining()
    {
        gate.Enter();
        try
        {
            closed = true;
            drained = true;
            var levels = new List<LogLevel>(entries.Count + inFlightCount);
            foreach (var entry in entries)
            {
                levels.Add(entry.Record.Level);
            }

            for (var level = 0; level < inFlightByLevel.Length; level++)
            {
                for (var count = 0L; count < inFlightByLevel[level]; count++)
                {
                    levels.Add((LogLevel)level);
                }

                inFlightByLevel[level] = 0;
            }

            entries.Clear();
            normalCount = 0;
            reservedCount = 0;
            normalBytes = 0;
            reservedBytes = 0;
            inFlightCount = 0;
            Volatile.Write(ref volatileCount, 0);
            Volatile.Write(ref volatileBytes, 0);
            return new LogQueueRemainder(levels);
        }
        finally
        {
            gate.Release();
        }
    }

    private void ReleaseLane(QueueEntry entry)
    {
        if (entry.Reserved)
        {
            reservedCount--;
            reservedBytes -= entry.RetainedBytes;
        }
        else
        {
            normalCount--;
            normalBytes -= entry.RetainedBytes;
        }
    }

    private readonly record struct QueueEntry(
        LogRecord Record,
        int WireBytes,
        int RetainedBytes,
        long Ordinal,
        bool Reserved);
}
