using OcFleet.Core.Logging;
using OcFleet.Diagnostics;

namespace OcFleet.Tests;

/// <summary>State-based unit and collaboration tests for owned queue adapters.</summary>
public sealed class LoggingQueueTests
{
    [Fact]
    public void QueueAdmitsNormalRecordsUntilNormalCapacity()
    {
        // Arrange
        var gate = new TestQueueGate();
        var queue = new BoundedLogQueue(new LogQueueLimits(3, 1_000, 1, 100), gate);
        var first = Entry(LogLevel.Info, 10, 1);
        var second = Entry(LogLevel.Debug, 10, 2);

        // Act
        var firstAdmission = queue.TryEnqueue(first);
        var secondAdmission = queue.TryEnqueue(second);

        // Assert
        Assert.Equal(LogQueueAdmission.Accepted, firstAdmission);
        Assert.Equal(LogQueueAdmission.Accepted, secondAdmission);
        var snapshot = queue.Snapshot();
        Assert.Equal(2, snapshot.Count);
        Assert.Equal(20, snapshot.Bytes);
        Assert.Equal(2, snapshot.NormalCount);
        Assert.Equal(0, snapshot.ReservedCount);
        Assert.Equal(2, snapshot.Accepted);
        Assert.Equal(2, gate.Tries);
    }

    [Fact]
    public void QueueRejectsNormalRecordsWhenNormalCountOrBytesAreFull()
    {
        // Arrange
        var countQueue = new BoundedLogQueue(
            new LogQueueLimits(2, 1_000, 1, 100),
            new TestQueueGate());
        var byteQueue = new BoundedLogQueue(
            new LogQueueLimits(3, 200, 1, 100),
            new TestQueueGate());

        // Act
        var countFirst = countQueue.TryEnqueue(Entry(LogLevel.Info, 10, 1));
        var countSecond = countQueue.TryEnqueue(Entry(LogLevel.Info, 10, 2));
        var byteFirst = byteQueue.TryEnqueue(Entry(LogLevel.Info, 60, 1));
        var byteSecond = byteQueue.TryEnqueue(Entry(LogLevel.Info, 60, 2));

        // Assert
        Assert.Equal(LogQueueAdmission.Accepted, countFirst);
        Assert.Equal(LogQueueAdmission.Full, countSecond);
        Assert.Equal(LogQueueAdmission.Accepted, byteFirst);
        Assert.Equal(LogQueueAdmission.Full, byteSecond);
        Assert.Equal(1, countQueue.Snapshot().FullDrops);
        Assert.Equal(1, byteQueue.Snapshot().FullDrops);
    }

    [Fact]
    public void QueueAdmitsHighSeverityIntoReservedCapacityAndRejectsAtTotalLimits()
    {
        // Arrange
        var countQueue = new BoundedLogQueue(
            new LogQueueLimits(2, 1_000, 1, 100),
            new TestQueueGate());
        var byteQueue = new BoundedLogQueue(
            new LogQueueLimits(4, 150, 1, 100),
            new TestQueueGate());

        // Act
        var countFirst = countQueue.TryEnqueue(Entry(LogLevel.Info, 10, 1));
        var countSecond = countQueue.TryEnqueue(Entry(LogLevel.Warn, 10, 2));
        var countThird = countQueue.TryEnqueue(Entry(LogLevel.Error, 10, 3));
        var byteFirst = byteQueue.TryEnqueue(Entry(LogLevel.Info, 40, 1));
        var byteSecond = byteQueue.TryEnqueue(Entry(LogLevel.Error, 80, 2));
        var byteThird = byteQueue.TryEnqueue(Entry(LogLevel.Fatal, 40, 3));

        // Assert
        Assert.Equal(LogQueueAdmission.Accepted, countFirst);
        Assert.Equal(LogQueueAdmission.Accepted, countSecond);
        Assert.Equal(LogQueueAdmission.Full, countThird);
        Assert.Equal(LogQueueAdmission.Accepted, byteFirst);
        Assert.Equal(LogQueueAdmission.Accepted, byteSecond);
        Assert.Equal(LogQueueAdmission.Full, byteThird);
        Assert.Equal(1, countQueue.Snapshot().ReservedCount);
        Assert.Equal(1, byteQueue.Snapshot().ReservedCount);
    }

    [Fact]
    public void QueueContentionDropsWithoutEnteringTheGate()
    {
        // Arrange
        var gate = new TestQueueGate { AllowTryEnter = false };
        var queue = new BoundedLogQueue(new LogQueueLimits(2, 100, 0, 0), gate);

        // Act
        var admission = queue.TryEnqueue(Entry(LogLevel.Info, 10, 1));

        // Assert
        Assert.Equal(LogQueueAdmission.Contention, admission);
        Assert.Equal(1, queue.Snapshot().ContentionDrops);
        Assert.Equal(1, gate.Enters);
        Assert.Equal(1, gate.Releases);
    }

    [Fact]
    public void DequeueDrainsReservedFirstAndRespectsRecordAndPayloadCaps()
    {
        // Arrange
        var queue = new BoundedLogQueue(new LogQueueLimits(10, 10_000, 2, 100), new TestQueueGate());
        queue.TryEnqueue(Entry(LogLevel.Info, 100, 1));
        queue.TryEnqueue(Entry(LogLevel.Warn, 100, 2));
        queue.TryEnqueue(Entry(LogLevel.Info, 100, 3));
        queue.TryEnqueue(Entry(LogLevel.Info, 100, 4));

        // Act
        var first = queue.DequeueBatch(new LogBatchLimits(2, 250));
        var second = queue.DequeueBatch(new LogBatchLimits(10, 250));
        var third = queue.DequeueBatch(new LogBatchLimits(10, 250));

        // Assert
        Assert.Equal([2L, 1L], first.Records.ToArray().Select(record => record.Sequence));
        Assert.Equal(200, first.PayloadBytes);
        Assert.Equal([3L, 4L], second.Records.ToArray().Select(record => record.Sequence));
        Assert.Equal(200, second.PayloadBytes);
        Assert.Same(LogBatch.Empty, third);
        Assert.Equal(4, queue.Snapshot().Dequeued);
    }

    [Fact]
    public void DequeueIncludesAnOversizedFirstRecordAndEmptyQueueReturnsEmpty()
    {
        // Arrange
        var queue = new BoundedLogQueue(new LogQueueLimits(4, 10_000, 1, 100), new TestQueueGate());
        queue.TryEnqueue(Entry(LogLevel.Info, 300, 1));
        queue.TryEnqueue(Entry(LogLevel.Info, 100, 2));

        // Act
        var batch = queue.DequeueBatch(new LogBatchLimits(10, 250));
        var second = queue.DequeueBatch(new LogBatchLimits(10, 250));
        var empty = queue.DequeueBatch(new LogBatchLimits(10, 250));

        // Assert
        Assert.Single(batch.Records.ToArray());
        Assert.Equal(300, batch.PayloadBytes);
        Assert.Single(second.Records.ToArray());
        Assert.Equal(2L, second.Records.Span[0].Sequence);
        Assert.Same(LogBatch.Empty, empty);
    }

    [Fact]
    public void QueueConstructorRejectsNullCollaborators()
    {
        // Arrange
        var limits = new LogQueueLimits(2, 100, 0, 0);
        var gate = new TestQueueGate();

        // Act / Assert
        Assert.Throws<ArgumentNullException>(() => new BoundedLogQueue(null!, gate));
        Assert.Throws<ArgumentNullException>(() => new BoundedLogQueue(limits, null!));
    }

    [Fact]
    public void MonitorGateSupportsExclusiveAndNonBlockingAdmission()
    {
        // Arrange
        var gate = new MonitorLogQueueGate();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var holder = new Thread(() =>
        {
            gate.Enter();
            entered.Set();
            release.Wait();
            gate.Release();
        });
        holder.Start();
        entered.Wait();

        // Act
        var otherThreadEntered = gate.TryEnter();
        release.Set();
        holder.Join();
        gate.Enter();
        gate.Release();

        // Assert
        Assert.False(otherThreadEntered);
    }

    private static LogEntry Entry(LogLevel level, int size, long sequence)
    {
        return new LogEntry(
            LoggingFixtures.Record() with { Level = level, Sequence = sequence },
            size);
    }

    private sealed class TestQueueGate : ILogQueueGate
    {
        public bool AllowTryEnter { get; init; } = true;

        public int Tries { get; private set; }

        public int Enters { get; private set; }

        public int Releases { get; private set; }

        public bool TryEnter()
        {
            Tries++;
            return AllowTryEnter;
        }

        public void Enter() => Enters++;

        public void Release() => Releases++;
    }
}
