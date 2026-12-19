using OcFleet.Core.Logging;

namespace OcFleet.Diagnostics;

/// <summary>
/// Bounded producer queue. Every admission first checks the total record and
/// retained-byte caps, then trace through info records additionally check the
/// normal lane so warn through fatal can use the reserved share. Admission is a
/// bounded try: the caller drops on contention instead of waiting for the gate.
/// The byte budget charges a conservative retained-size bound, so a record that
/// serializes under the cap but retains many small values cannot overshoot the
/// accounted memory.
///
/// Queued records live in two lanes: warn through fatal in the reserved lane and
/// the rest in the normal lane. A drain takes the reserved lane first so a fatal
/// record admitted under saturation never waits behind an info backlog, while
/// the wire sequence is still assigned by the pump in dispatch order and stays
/// strictly increasing within and across batches.
/// </summary>
#pragma warning disable CA1711 // Queue is the domain term fixed by the logging contract.
public sealed class BoundedLogQueue : ILogQueue
#pragma warning restore CA1711
{
    private readonly LogQueueLimits limits;
    private readonly ILogQueueGate gate;
    private readonly Queue<QueueEntry> normalEntries = new();
    private readonly Queue<QueueEntry> reservedEntries = new();
    private readonly long[] inFlightByLevel = new long[Enum.GetValues<LogLevel>().Length];
    private int normalCount;
    private int reservedCount;
    private int normalBytes;
    private int reservedBytes;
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

    private int QueuedCount => normalEntries.Count + reservedEntries.Count;

    private int QueuedBytes => normalBytes + reservedBytes;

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

            if (QueuedCount >= limits.MaxRecords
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

            var queued = new QueueEntry(
                entry.Record,
                entry.WireBytes,
                entry.RetainedBytes,
                admissionOrdinal,
                reservedLane);
            if (reservedLane)
            {
                reservedEntries.Enqueue(queued);
            }
            else
            {
                normalEntries.Enqueue(queued);
            }

            accepted++;
            Volatile.Write(ref volatileCount, QueuedCount);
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
            var payloadBlocked = false;

            DrainLane(reservedEntries, reserved: true);
            if (!payloadBlocked)
            {
                DrainLane(normalEntries, reserved: false);
            }

            if (records.Count == 0)
            {
                return LogBatch.Empty;
            }

            foreach (var record in records)
            {
                inFlightByLevel[(int)record.Level]++;
            }

            dequeued += records.Count;
            Volatile.Write(ref volatileCount, QueuedCount);
            Volatile.Write(ref volatileBytes, normalBytes + reservedBytes);
            return new LogBatch(
                records.ToArray(),
                payloadBytes,
                normalSettledThrough,
                reservedSettledThrough);

            void DrainLane(Queue<QueueEntry> lane, bool reserved)
            {
                while (lane.Count > 0 && records.Count < limits.MaxRecords)
                {
                    var entry = lane.Peek();
                    if (records.Count > 0 && payloadBytes + entry.WireBytes > limits.MaxPayloadBytes)
                    {
                        payloadBlocked = true;
                        return;
                    }

                    lane.Dequeue();
                    ReleaseLane(entry);
                    if (reserved)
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
            }
        }
        finally
        {
            gate.Release();
        }
    }

    public bool Settle(LogBatch batch)
    {
        gate.Enter();
        try
        {
            if (drained || batch.Records.IsEmpty)
            {
                return false;
            }

            foreach (var record in batch.Records.Span)
            {
                inFlightByLevel[(int)record.Level]--;
            }

            return true;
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
                QueuedCount,
                QueuedBytes,
                normalEntries.Count,
                reservedEntries.Count,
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
            var levels = new List<LogLevel>(QueuedCount);
            foreach (var entry in reservedEntries)
            {
                levels.Add(entry.Record.Level);
            }

            foreach (var entry in normalEntries)
            {
                levels.Add(entry.Record.Level);
            }

            reservedEntries.Clear();
            normalEntries.Clear();
            normalCount = 0;
            reservedCount = 0;
            normalBytes = 0;
            reservedBytes = 0;
            Array.Clear(inFlightByLevel);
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
