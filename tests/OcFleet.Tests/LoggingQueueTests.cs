using OcFleet.Core.Logging;
using OcFleet.Diagnostics;

namespace OcFleet.Tests;

/// <summary>State-based unit tests for the bounded logging queue.</summary>
public sealed class LoggingQueueTests
{
    [Fact]
    public void QueueAdmitsNormalRecordsUntilNormalCapacity()
    {
        // Arrange
        var queue = CreateQueue(3, 1_000, 1, 100);
        var first = Entry(LogLevel.Info, 1, 100);
        var second = Entry(LogLevel.Info, 2, 100);

        // Act
        var admissions = new[] { queue.TryEnqueue(first), queue.TryEnqueue(second) };

        // Assert
        Assert.Equal([LogQueueAdmission.Accepted, LogQueueAdmission.Accepted], admissions);
        var snapshot = queue.Snapshot();
        Assert.Equal(2, snapshot.Count);
        Assert.Equal(200, snapshot.Bytes);
        Assert.Equal(2, snapshot.NormalCount);
        Assert.Equal(0, snapshot.ReservedCount);
        Assert.Equal(2, snapshot.Accepted);
        Assert.Equal(2, snapshot.NormalAdmitted);
        Assert.False(snapshot.Closed);
        Assert.False(queue.IsSaturated);
    }

    [Fact]
    public void QueueRejectsNormalRecordWhenNormalCountIsFull()
    {
        // Arrange
        var queue = CreateQueue(3, 1_000, 1, 100);
        queue.TryEnqueue(Entry(LogLevel.Info, 1, 100));
        queue.TryEnqueue(Entry(LogLevel.Info, 2, 100));

        // Act
        var admission = queue.TryEnqueue(Entry(LogLevel.Info, 3, 100));

        // Assert
        Assert.Equal(LogQueueAdmission.Full, admission);
        Assert.Equal(1, queue.Snapshot().FullDrops);
        Assert.Equal(2, queue.Snapshot().Count);
    }

    [Fact]
    public void QueueRejectsNormalRecordWhenNormalBytesAreFull()
    {
        // Arrange
        var queue = CreateQueue(4, 1_000, 1, 100);
        queue.TryEnqueue(Entry(LogLevel.Info, 1, 850));

        // Act
        var admission = queue.TryEnqueue(Entry(LogLevel.Info, 2, 60));

        // Assert
        Assert.Equal(LogQueueAdmission.Full, admission);
        Assert.Equal(850, queue.Snapshot().Bytes);
        Assert.Equal(1, queue.Snapshot().FullDrops);
    }

    [Fact]
    public void QueueRejectsNormalRecordWhenReservedRecordsFillTheTotal()
    {
        // Arrange
        var queue = CreateQueue(2, 1_000, 1, 100);
        queue.TryEnqueue(Entry(LogLevel.Info, 1, 10));
        queue.TryEnqueue(Entry(LogLevel.Warn, 2, 10));

        // Act
        var admission = queue.TryEnqueue(Entry(LogLevel.Info, 3, 10));

        // Assert
        Assert.Equal(LogQueueAdmission.Full, admission);
        var snapshot = queue.Snapshot();
        Assert.Equal(1, snapshot.FullDrops);
        Assert.Equal(1, snapshot.NormalCount);
        Assert.Equal(1, snapshot.ReservedCount);
    }

    [Fact]
    public void QueueRejectsNormalRecordWhenReservedBytesFillTheTotal()
    {
        // Arrange
        var queue = CreateQueue(4, 100, 1, 20);
        queue.TryEnqueue(Entry(LogLevel.Warn, 1, 45));
        queue.TryEnqueue(Entry(LogLevel.Warn, 2, 45));

        // Act
        var admission = queue.TryEnqueue(Entry(LogLevel.Info, 3, 20));

        // Assert
        Assert.Equal(LogQueueAdmission.Full, admission);
        Assert.Equal(90, queue.Snapshot().Bytes);
        Assert.Equal(1, queue.Snapshot().FullDrops);
    }

    [Fact]
    public void QueueAdmitsHighSeverityIntoReservedCapacity()
    {
        // Arrange
        var queue = CreateQueue(2, 1_000, 1, 100);
        queue.TryEnqueue(Entry(LogLevel.Info, 1, 10));

        // Act
        var admission = queue.TryEnqueue(Entry(LogLevel.Warn, 2, 10));

        // Assert
        Assert.Equal(LogQueueAdmission.Accepted, admission);
        var snapshot = queue.Snapshot();
        Assert.Equal(1, snapshot.NormalCount);
        Assert.Equal(1, snapshot.ReservedCount);
        Assert.Equal(2, snapshot.Accepted);
        Assert.Equal(2, snapshot.ReservedAdmitted);
    }

    [Fact]
    public void QueueRejectsHighSeverityAtTheTotalRecordLimit()
    {
        // Arrange
        var queue = CreateQueue(2, 1_000, 1, 100);
        queue.TryEnqueue(Entry(LogLevel.Info, 1, 10));
        queue.TryEnqueue(Entry(LogLevel.Warn, 2, 10));

        // Act
        var admission = queue.TryEnqueue(Entry(LogLevel.Error, 3, 10));

        // Assert
        Assert.Equal(LogQueueAdmission.Full, admission);
        Assert.Equal(1, queue.Snapshot().FullDrops);
    }

    [Fact]
    public void QueueChargesRetainedBytesRatherThanWireBytes()
    {
        // Arrange
        var queue = CreateQueue(10, 300, 2, 100);
        queue.TryEnqueue(Entry(LogLevel.Warn, 1, wireBytes: 10, retainedBytes: 250));

        // Act
        var admission = queue.TryEnqueue(Entry(LogLevel.Warn, 2, wireBytes: 10, retainedBytes: 60));

        // Assert
        Assert.Equal(LogQueueAdmission.Full, admission);
        Assert.Equal(250, queue.Snapshot().Bytes);
    }

    [Fact]
    public void QueueRejectsAdmissionsAfterClose()
    {
        // Arrange
        var queue = CreateQueue(4, 1_000, 1, 100);
        queue.Close();

        // Act
        var admission = queue.TryEnqueue(Entry(LogLevel.Info, 1, 10));

        // Assert
        Assert.Equal(LogQueueAdmission.Closed, admission);
        var snapshot = queue.Snapshot();
        Assert.True(snapshot.Closed);
        Assert.Equal(1, snapshot.ClosedDrops);
        Assert.Equal(0, snapshot.Count);
    }

    [Fact]
    public void QueueIsSaturatedWhenTheByteCapIsReached()
    {
        // Arrange
        var queue = CreateQueue(4, 200, 1, 50);
        queue.TryEnqueue(Entry(LogLevel.Warn, 1, 100));
        queue.TryEnqueue(Entry(LogLevel.Warn, 2, 100));

        // Act
        var saturated = queue.IsSaturated;

        // Assert
        Assert.True(saturated);
    }

    [Fact]
    public void QueueRejectsAdmissionWhenTheByteCapIsReached()
    {
        // Arrange
        var queue = CreateQueue(4, 200, 1, 50);
        queue.TryEnqueue(Entry(LogLevel.Warn, 1, 100));
        queue.TryEnqueue(Entry(LogLevel.Warn, 2, 100));

        // Act
        var admission = queue.TryEnqueue(Entry(LogLevel.Warn, 3, 100));

        // Assert
        Assert.Equal(LogQueueAdmission.Full, admission);
    }

    [Fact]
    public void QueueIsSaturatedWhenTheRecordCapIsReached()
    {
        // Arrange
        var queue = CreateQueue(2, 1_000, 1, 100);
        queue.TryEnqueue(Entry(LogLevel.Info, 1, 10));
        queue.TryEnqueue(Entry(LogLevel.Warn, 2, 10));

        // Act
        var saturated = queue.IsSaturated;

        // Assert
        Assert.True(saturated);
    }

    [Fact]
    public void QueueDrainsReservedLaneFirstThenNormalAdmissionOrderAndReportsSettledOrdinals()
    {
        // Arrange
        var queue = CreateQueue(10, 10_000, 2, 100);
        queue.TryEnqueue(Entry(LogLevel.Info, 1, 100));
        queue.TryEnqueue(Entry(LogLevel.Warn, 2, 100));
        queue.TryEnqueue(Entry(LogLevel.Info, 3, 100));
        queue.TryEnqueue(Entry(LogLevel.Info, 4, 100));
        var limits = new LogBatchLimits(2, 250);

        // Act
        var batches = Drain(queue, limits, 3);

        // Assert
        Assert.Equal([2L, 1L], Sequences(batches[0]));
        Assert.Equal(200, batches[0].PayloadBytes);
        Assert.Equal(1L, batches[0].NormalSettledThrough);
        Assert.Equal(2L, batches[0].ReservedSettledThrough);
        Assert.Equal([3L, 4L], Sequences(batches[1]));
        Assert.Equal(4L, batches[1].NormalSettledThrough);
        Assert.Equal(0L, batches[1].ReservedSettledThrough);
        Assert.True(batches[2].Records.IsEmpty);
        Assert.Equal(4, queue.Snapshot().Dequeued);
        Assert.Equal(4L, queue.Snapshot().NormalAdmitted);
        Assert.Equal(2L, queue.Snapshot().ReservedAdmitted);
    }

    [Fact]
    public void QueueDrainsAnOversizedFirstRecordAndThenTheRemainder()
    {
        // Arrange
        var queue = CreateQueue(4, 10_000, 1, 100);
        queue.TryEnqueue(Entry(LogLevel.Info, 1, 300));
        queue.TryEnqueue(Entry(LogLevel.Info, 2, 100));
        var limits = new LogBatchLimits(10, 250);

        // Act
        var batches = Drain(queue, limits, 3);

        // Assert
        Assert.Equal([1L], Sequences(batches[0]));
        Assert.Equal(300, batches[0].PayloadBytes);
        Assert.Equal([2L], Sequences(batches[1]));
        Assert.True(batches[2].Records.IsEmpty);
    }

    [Fact]
    public void QueueSettlesAnOwnedBatchAndReleasesItsInFlightAccounting()
    {
        // Arrange
        var queue = CreateQueue(10, 10_000, 2, 100);
        queue.TryEnqueue(Entry(LogLevel.Info, 1, 100));
        queue.TryEnqueue(Entry(LogLevel.Warn, 2, 100));
        var batch = queue.DequeueBatch(new LogBatchLimits(10, 1_000), LogFlushBoundary.None);

        // Act
        var settled = queue.Settle(batch);

        // Assert
        Assert.True(settled);
        Assert.Equal(2, queue.Snapshot().Dequeued);
        Assert.Equal(0, queue.Snapshot().Count);
        Assert.False(queue.IsSaturated);
    }

    [Fact]
    public void QueueSettleRejectsAnEmptyBatch()
    {
        // Arrange
        var queue = CreateQueue(10, 10_000, 2, 100);

        // Act
        var settled = queue.Settle(LogBatch.Empty);

        // Assert
        Assert.False(settled);
    }

    [Fact]
    public void QueueDrainsRemainingSeparatesQueuedAndInFlightRecords()
    {
        // Arrange
        var queue = CreateQueue(10, 10_000, 2, 100);
        queue.TryEnqueue(Entry(LogLevel.Info, 1, 100));
        queue.TryEnqueue(Entry(LogLevel.Warn, 2, 100));
        queue.TryEnqueue(Entry(LogLevel.Error, 3, 100));
        _ = queue.DequeueBatch(new LogBatchLimits(1, 1_000), LogFlushBoundary.None);

        // Act
        var remainder = queue.DrainRemaining();

        // Assert
        Assert.Equal([LogLevel.Error, LogLevel.Info], remainder.Queued);
        Assert.Equal([LogLevel.Warn], remainder.InFlight);
    }

    [Fact]
    public void QueueSettleIsClaimedOnlyOnce()
    {
        // Arrange
        var queue = CreateQueue(10, 10_000, 2, 100);
        queue.TryEnqueue(Entry(LogLevel.Info, 1, 100));
        var batch = queue.DequeueBatch(new LogBatchLimits(1, 1_000), LogFlushBoundary.None);
        _ = queue.Settle(batch);

        // Act
        var secondSettlement = queue.Settle(batch);

        // Assert
        Assert.False(secondSettlement);
    }

    [Fact]
    public void QueueRespectsAFrozenFlushBoundaryUnderContinuingReservedTraffic()
    {
        // Arrange
        var queue = CreateQueue(16, 10_000, 4, 100);
        queue.TryEnqueue(Entry(LogLevel.Info, 1, 100));
        queue.TryEnqueue(Entry(LogLevel.Warn, 2, 100));
        var snapshot = queue.Snapshot();
        var boundary = new LogFlushBoundary(snapshot.NormalAdmitted, snapshot.ReservedAdmitted);
        for (var index = 3; index <= 8; index++)
        {
            queue.TryEnqueue(Entry(LogLevel.Fatal, index, 100));
        }

        var limits = new LogBatchLimits(2, 1_000);

        // Act
        var batches = Drain(queue, limits, 3, boundary);

        // Assert
        Assert.Equal([2L, 1L], Sequences(batches[0]));
        Assert.True(batches[1].Records.IsEmpty);
        Assert.True(batches[2].Records.IsEmpty);
        Assert.Equal(6, queue.Snapshot().Count);
        Assert.Equal(1L, batches[0].NormalSettledThrough);
        Assert.Equal(2L, batches[0].ReservedSettledThrough);
    }

    [Fact]
    public void QueueDrainsPostBoundaryReservedRecordsAfterTheFrozenBoundary()
    {
        // Arrange
        var queue = CreateQueue(16, 10_000, 4, 100);
        queue.TryEnqueue(Entry(LogLevel.Warn, 1, 100));
        var snapshot = queue.Snapshot();
        var boundary = new LogFlushBoundary(snapshot.NormalAdmitted, snapshot.ReservedAdmitted);
        queue.TryEnqueue(Entry(LogLevel.Fatal, 2, 100));
        queue.TryEnqueue(Entry(LogLevel.Info, 3, 100));
        _ = queue.DequeueBatch(new LogBatchLimits(10, 1_000), boundary);

        // Act
        var batch = queue.DequeueBatch(new LogBatchLimits(10, 1_000), LogFlushBoundary.None);

        // Assert
        Assert.Equal([2L, 3L], Sequences(batch));
    }

    [Fact]
    public void QueueDrainRemainingClearsOccupancy()
    {
        // Arrange
        var queue = CreateQueue(10, 10_000, 2, 100);
        queue.TryEnqueue(Entry(LogLevel.Info, 1, 100));
        queue.TryEnqueue(Entry(LogLevel.Warn, 2, 100));

        // Act
        _ = queue.DrainRemaining();

        // Assert
        var snapshot = queue.Snapshot();
        Assert.Equal(0, snapshot.Count);
        Assert.Equal(0, snapshot.Bytes);
        Assert.True(snapshot.Closed);
    }

    [Fact]
    public void QueueDequeueAfterDrainReturnsEmpty()
    {
        // Arrange
        var queue = CreateQueue(10, 10_000, 2, 100);
        queue.TryEnqueue(Entry(LogLevel.Info, 1, 100));
        _ = queue.DrainRemaining();

        // Act
        var batch = queue.DequeueBatch(new LogBatchLimits(10, 1_000), LogFlushBoundary.None);

        // Assert
        Assert.True(batch.Records.IsEmpty);
    }

    [Fact]
    public void QueueSettleAfterDrainLosesTheClaim()
    {
        // Arrange
        var queue = CreateQueue(10, 10_000, 2, 100);
        queue.TryEnqueue(Entry(LogLevel.Info, 1, 100));
        var inFlight = queue.DequeueBatch(new LogBatchLimits(1, 1_000), LogFlushBoundary.None);
        _ = queue.DrainRemaining();

        // Act
        var settled = queue.Settle(inFlight);

        // Assert
        Assert.False(settled);
    }

    [Fact]
    public void QueueDrainsTheReservedLaneBeforeABackloggedNormalLane()
    {
        // Arrange
        var queue = CreateQueue(10, 10_000, 2, 100);
        for (var index = 1; index <= 4; index++)
        {
            queue.TryEnqueue(Entry(LogLevel.Info, index, 100));
        }

        queue.TryEnqueue(Entry(LogLevel.Fatal, 5, 100));

        // Act
        var batch = queue.DequeueBatch(new LogBatchLimits(10, 1_000), LogFlushBoundary.None);

        // Assert
        Assert.Equal([5L, 1L, 2L, 3L, 4L], Sequences(batch));
    }

    [Fact]
    public void QueueContentionDropsWithoutEnteringTheGate()
    {
        // Arrange
        var gate = new TestQueueGate { AllowTryEnter = false };
        var queue = new BoundedLogQueue(new LogQueueLimits(4, 1_000, 1, 100), gate);

        // Act
        var admission = queue.TryEnqueue(Entry(LogLevel.Info, 1, 10));

        // Assert
        Assert.Equal(LogQueueAdmission.Contention, admission);
        Assert.Equal(1, queue.Snapshot().ContentionDrops);
        Assert.Equal(1, gate.Tries);
        Assert.Equal(1, gate.Enters);
        Assert.Equal(1, gate.Releases);
    }

    [Fact]
    public void QueueConstructorRejectsNullLimits()
    {
        // Arrange
        var gate = new TestQueueGate();

        // Act / Assert
        Assert.Throws<ArgumentNullException>(() => new BoundedLogQueue(null!, gate));
    }

    [Fact]
    public void QueueConstructorRejectsNullGate()
    {
        // Arrange
        var limits = new LogQueueLimits(4, 1_000, 1, 100);

        // Act / Assert
        Assert.Throws<ArgumentNullException>(() => new BoundedLogQueue(limits, null!));
    }

    [Fact]
    public void QueueRejectsNullRecord()
    {
        // Arrange
        var queue = CreateQueue(4, 1_000, 1, 100);

        // Act / Assert
        Assert.Throws<ArgumentNullException>(() => queue.TryEnqueue(new LogEntry(null!, 1, 1)));
    }

    [Fact]
    public void QueueRejectsNonPositiveWireBytes()
    {
        // Arrange
        var queue = CreateQueue(4, 1_000, 1, 100);
        var entry = Entry(LogLevel.Info, 1, 0);

        // Act / Assert
        Assert.Throws<ArgumentOutOfRangeException>(() => queue.TryEnqueue(entry));
    }

    [Fact]
    public void QueueRejectsNonPositiveRetainedBytes()
    {
        // Arrange
        var queue = CreateQueue(4, 1_000, 1, 100);
        var entry = new LogEntry(LoggingFixtures.Record(), 10, 0);

        // Act / Assert
        Assert.Throws<ArgumentOutOfRangeException>(() => queue.TryEnqueue(entry));
    }

    [Fact]
    public void MonitorGateSupportsExclusiveAndNonBlockingAdmission()
    {
        // Arrange
        var gate = new MonitorLogQueueGate();
        var entered = new ManualResetEventSlim();
        var release = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            gate.Enter();
            try
            {
                entered.Set();
                release.Wait();
            }
            finally
            {
                gate.Release();
            }
        });
        thread.Start();
        entered.Wait();

        // Act
        var held = gate.TryEnter();

        // Assert
        Assert.False(held);
        release.Set();
        thread.Join();
        gate.Enter();
        gate.Release();
    }

    private static BoundedLogQueue CreateQueue(
        int maxRecords,
        int maxBytes,
        int reservedRecords,
        int reservedBytes)
    {
        return new BoundedLogQueue(
            new LogQueueLimits(maxRecords, maxBytes, reservedRecords, reservedBytes),
            new TestQueueGate());
    }

    private static LogEntry Entry(
        LogLevel level,
        long sequence,
        int wireBytes = 100,
        int? retainedBytes = null)
    {
        var record = LoggingFixtures.Record() with
        {
            Level = level,
            Sequence = sequence,
            Attributes = LogFields.Empty,
        };
        return new LogEntry(record, wireBytes, retainedBytes ?? wireBytes);
    }

    private static LogBatch[] Drain(
        BoundedLogQueue queue,
        LogBatchLimits limits,
        int count,
        LogFlushBoundary? boundary = null)
    {
        var batches = new LogBatch[count];
        for (var index = 0; index < count; index++)
        {
            batches[index] = queue.DequeueBatch(limits, boundary ?? LogFlushBoundary.None);
        }

        return batches;
    }

    private static long[] Sequences(LogBatch batch) =>
        [.. batch.Records.Span.ToArray().Select(record => record.Sequence)];

    private sealed class TestQueueGate : ILogQueueGate
    {
        public bool AllowTryEnter { get; init; } = true;

        public int Tries;

        public int Enters;

        public int Releases;

        public bool TryEnter()
        {
            Tries++;
            return AllowTryEnter;
        }

        public void Enter() => Enters++;

        public void Release() => Releases++;
    }
}
