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
/// the rest in the normal lane. A drain normally takes the reserved lane first so
/// a fatal record admitted under saturation never waits behind an info backlog.
/// While a flush boundary is frozen, the drain only takes records admitted at or
/// below that boundary from each lane, still reserved lane first. New
/// high-severity traffic admitted after the flush request therefore cannot starve
/// a normal record that was already inside the boundary, while the wire sequence
/// is still assigned by the pump in dispatch order and stays strictly increasing
/// within and across batches.
/// </summary>
#pragma warning disable CA1711 // Queue is the domain term fixed by the logging contract.
public sealed class BoundedLogQueue : ILogQueue
#pragma warning restore CA1711
{
    private readonly LogQueueLimits limits;
    private readonly ILogQueueGate gate;
    private readonly Queue<QueueEntry> normalEntries = new();
    private readonly Queue<QueueEntry> reservedEntries = new();
    private readonly HashSet<LogBatch> inFlight = [with(ReferenceEqualityComparer.Instance)];
    private int normalCount;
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
        ValidateEntry(entry);

        if (!gate.TryEnter())
        {
            Interlocked.Increment(ref contentionDrops);
            return LogQueueAdmission.Contention;
        }

        try
        {
            return TryEnqueueLocked(entry);
        }
        finally
        {
            gate.Release();
        }
    }

    private static void ValidateEntry(LogEntry entry)
    {
        if (entry.Record is null)
        {
            throw new ArgumentNullException(nameof(entry));
        }

        if (entry.WireBytes <= 0 || entry.RetainedBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(entry), "queue entries need positive wire and retained sizes");
        }
    }

    private LogQueueAdmission TryEnqueueLocked(LogEntry entry)
    {
        if (closed)
        {
            closedDrops++;
            return LogQueueAdmission.Closed;
        }

        if (TotalCapacityExceeded(entry))
        {
            fullDrops++;
            return LogQueueAdmission.Full;
        }

        var reservedLane = entry.Record.Level >= LogLevel.Warn;
        if (!reservedLane && NormalCapacityExceeded(entry))
        {
            fullDrops++;
            return LogQueueAdmission.Full;
        }

        if (reservedLane)
        {
            reservedBytes += entry.RetainedBytes;
        }
        else
        {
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

    private bool TotalCapacityExceeded(LogEntry entry) =>
        QueuedCount >= limits.MaxRecords
        || normalBytes + reservedBytes + entry.RetainedBytes > limits.MaxBytes;

    private bool NormalCapacityExceeded(LogEntry entry) =>
        normalCount >= limits.NormalRecords
        || normalBytes + entry.RetainedBytes > limits.NormalBytes;

    public LogBatch DequeueBatch(LogBatchLimits limits, LogFlushBoundary boundary)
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

            payloadBytes = DrainLane(
                reservedEntries,
                boundary.ReservedOrdinal,
                records,
                ref reservedSettledThrough,
                ref payloadBlocked,
                limits,
                payloadBytes);
            if (!payloadBlocked)
            {
                payloadBytes = DrainLane(
                    normalEntries,
                    boundary.NormalOrdinal,
                    records,
                    ref normalSettledThrough,
                    ref payloadBlocked,
                    limits,
                    payloadBytes);
            }

            if (records.Count == 0)
            {
                return LogBatch.Empty;
            }

            dequeued += records.Count;
            Volatile.Write(ref volatileCount, QueuedCount);
            Volatile.Write(ref volatileBytes, normalBytes + reservedBytes);
            var batch = new LogBatch(
                records.ToArray(),
                payloadBytes,
                normalSettledThrough,
                reservedSettledThrough);
            inFlight.Add(batch);
            return batch;
        }
        finally
        {
            gate.Release();
        }
    }

    private int DrainLane(
        Queue<QueueEntry> lane,
        long boundaryOrdinal,
        List<LogRecord> records,
        ref long settledThrough,
        ref bool payloadBlocked,
        LogBatchLimits limits,
        int payloadBytes)
    {
        while (lane.Count > 0 && records.Count < limits.MaxRecords)
        {
            QueueEntry entry = lane.Peek();
            if (entry.Ordinal > boundaryOrdinal)
            {
                return payloadBytes;
            }

            // The first record of a lane is always admitted, even when
            // its conservative wire size alone exceeds
            // MaxPayloadBytes. A record is the smallest unit a sink can
            // receive, so refusing it here would silently strand an
            // accepted record; the batch can then exceed the payload cap
            // by at most that first record. Later records wait for the
            // next batch, which keeps every multi-record batch within
            // the cap.
            if (records.Count > 0 && payloadBytes + entry.WireBytes > limits.MaxPayloadBytes)
            {
                payloadBlocked = true;
                return payloadBytes;
            }

            lane.Dequeue();
            ReleaseLane(entry);
            settledThrough = entry.Ordinal;
            records.Add(entry.Record);
            payloadBytes += entry.WireBytes;
        }

        return payloadBytes;
    }

    public bool Settle(LogBatch batch)
    {
        gate.Enter();
        try
        {
            return !batch.Records.IsEmpty && inFlight.Remove(batch);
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
            var queuedLevels = new List<LogLevel>(QueuedCount);
            foreach (QueueEntry entry in reservedEntries)
            {
                queuedLevels.Add(entry.Record.Level);
            }

            foreach (QueueEntry entry in normalEntries)
            {
                queuedLevels.Add(entry.Record.Level);
            }

            var inFlightLevels = new List<LogLevel>();
            foreach (LogBatch batch in inFlight)
            {
                foreach (LogRecord record in batch.Records.Span)
                {
                    inFlightLevels.Add(record.Level);
                }
            }

            reservedEntries.Clear();
            normalEntries.Clear();
            normalCount = 0;
            normalBytes = 0;
            reservedBytes = 0;
            inFlight.Clear();
            Volatile.Write(ref volatileCount, 0);
            Volatile.Write(ref volatileBytes, 0);
            return new LogQueueRemainder(queuedLevels, inFlightLevels);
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
