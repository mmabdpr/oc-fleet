using OcFleet.Core.Logging;
using OcFleet.Diagnostics;

namespace OcFleet.Tests;

/// <summary>Concurrency stress tests for admission, sequence uniqueness, and drop accounting.</summary>
public sealed class LoggingStressTests
{
    // Test kind: collaboration stress test.
    [Fact]
    public async Task ConcurrentProducersPreserveUniqueSequenceNumbers()
    {
        // Arrange
        var sink = new TestLogSink();
        await using LogPipeline pipeline = LoggingPipelineTests.CreatePipeline(sink);
        LogEventSpec spec = LoggingPipelineTests.FlushSpec();
        OperationContext context = LoggingFixtures.Context();

        // Act
        LogAdmission[][] admissions = await Task.WhenAll(
            Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
            {
                var results = new LogAdmission[50];
                for (var index = 0; index < results.Length; index++)
                {
                    results[index] = pipeline.TryEmit(spec, context);
                }

                return results;
            })));

        await pipeline.FlushAsync();

        // Assert
        var accepted = admissions
            .SelectMany(result => result)
            .Count(result => result == LogAdmission.Accepted);
        IReadOnlyList<LogRecord> records = sink.Snapshot();
        Assert.True(accepted > 0);
        Assert.Equal(accepted, records.Count);
        Assert.Equal(accepted, records.Select(record => record.Sequence).Distinct().Count());
    }

    // Test kind: collaboration stress test.
    [Fact]
    public async Task ContentionAccountsForEveryAttemptWithoutUnboundedGrowth()
    {
        // Arrange
        var sink = new TestLogSink
        {
            AppendGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        await using LogPipeline pipeline = LoggingPipelineTests.CreatePipeline(
            sink,
            LoggingPipelineTests.Options(drainTimeout: TimeSpan.FromSeconds(2)));
        LogEventSpec spec = LoggingPipelineTests.FlushSpec();
        OperationContext context = LoggingFixtures.Context();

        // Act
        LogAdmission[][] admissions = await Task.WhenAll(
            Enumerable.Range(0, 16).Select(_ => Task.Run(() =>
            {
                var results = new LogAdmission[100];
                for (var index = 0; index < results.Length; index++)
                {
                    results[index] = pipeline.TryEmit(spec, context);
                }

                return results;
            })));

        var accepted = admissions.SelectMany(result => result).Count(result => result == LogAdmission.Accepted);
        var dropped = admissions.SelectMany(result => result).Count(result => result == LogAdmission.Dropped);
        sink.AppendGate.TrySetResult();
        await pipeline.FlushAsync();
        LogPipelineStats stats = pipeline.Stats();

        // Assert
        Assert.Equal(1_600, accepted + dropped);
        Assert.Equal(accepted, stats.Accepted);
        Assert.Equal(dropped, stats.Dropped);
        Assert.Equal(
            1_600,
            stats.Accepted
            + stats.Drops.Dropped(LogDropReason.QueueFull)
            + stats.Drops.Dropped(LogDropReason.QueueContention));
        Assert.True(accepted <= LogLimits.ProducerQueueRecords + LogLimits.BatchMaxRecords);
        Assert.Equal(0, stats.Queue.Count);
    }

    // Test kind: collaboration stress test. The producer path must not wait
    // behind a stalled pump: if admission blocked on the sink, this act would
    // time out instead of finishing.
    [Fact]
    public async Task ProducerAdmissionDoesNotWaitBehindAStalledPump()
    {
        // Arrange
        var appendGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sink = new TestLogSink { AppendGate = appendGate };
        await using LogPipeline pipeline = LoggingPipelineTests.CreatePipeline(
            sink,
            LoggingPipelineTests.Options(drainTimeout: TimeSpan.FromSeconds(2)));
        LogEventSpec spec = LoggingPipelineTests.FlushSpec();
        OperationContext context = LoggingFixtures.Context();

        // Act
        LogAdmission[][] admissions = await Task.WhenAll(
            Enumerable.Range(0, 16).Select(_ => Task.Run(() =>
            {
                var results = new LogAdmission[100];
                for (var index = 0; index < results.Length; index++)
                {
                    results[index] = pipeline.TryEmit(spec, context);
                }

                return results;
            }))).WaitAsync(TimeSpan.FromSeconds(10));

        var accepted = admissions.SelectMany(result => result).Count(result => result == LogAdmission.Accepted);
        var dropped = admissions.SelectMany(result => result).Count(result => result == LogAdmission.Dropped);
        appendGate.TrySetResult();
        await pipeline.FlushAsync();

        // Assert
        Assert.Equal(1_600, accepted + dropped);
        Assert.True(
            accepted <= LogLimits.ProducerQueueRecords + LogLimits.BatchMaxRecords,
            $"accepted {accepted} records while the pump was stalled");
    }

    // Test kind: collaboration stress test. Sequence numbers are assigned by
    // the pump in dispatch order, not by admission, so mixed-severity concurrent
    // producers must still produce one contiguous monotonic wire sequence.
    [Fact]
    public async Task MixedSeverityConcurrentProducersDeliverAContiguousSequence()
    {
        // Arrange
        var sink = new TestLogSink();
        await using LogPipeline pipeline = LoggingPipelineTests.CreatePipeline(sink);
        OperationContext context = LoggingFixtures.Context();

        // Act
        LogAdmission[][] admissions = await Task.WhenAll(
            Enumerable.Range(0, 4).Select(worker => Task.Run(() =>
            {
                var results = new LogAdmission[50];
                for (var index = 0; index < results.Length; index++)
                {
                    LogLevel level = (index + worker) % 2 == 0 ? LogLevel.Info : LogLevel.Warn;
                    results[index] = pipeline.TryEmit(
                        LoggingPipelineTests.FlushSpec(level),
                        context);
                }

                return results;
            })));

        await pipeline.FlushAsync();

        // Assert
        var accepted = admissions.SelectMany(result => result).Count(result => result == LogAdmission.Accepted);
        var sequences = sink.Snapshot().Select(record => record.Sequence).ToArray();
        Assert.Equal(accepted, sequences.Length);
        Assert.Equal(
            Enumerable.Range(1, accepted).Select(sequence => (long)sequence).ToArray(),
            sequences);
    }

    // Test kind: collaboration stress test. The reserved lane drains before a
    // backlogged normal lane while wire sequence numbers stay assigned in
    // dispatch order, so a Fatal admitted last is delivered before the queued
    // lower-severity records without breaking monotonicity.
    [Fact]
    public async Task SeverityPriorityDrainsFatalFirstWhileWireSequenceStaysMonotonic()
    {
        // Arrange
        var sink = new TestLogSink
        {
            AppendGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        await using LogPipeline pipeline = LoggingPipelineTests.CreatePipeline(
            sink,
            LoggingPipelineTests.Options(drainTimeout: TimeSpan.FromSeconds(2)));
        OperationContext context = LoggingFixtures.Context();
        pipeline.TryEmit(LoggingPipelineTests.FlushSpec(LogLevel.Info), context);
        await sink.AppendEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Act
        var admissions = new LogAdmission[10];
        for (var index = 0; index < admissions.Length; index++)
        {
            admissions[index] = pipeline.TryEmit(
                LoggingPipelineTests.FlushSpec(LogLevel.Info),
                context);
        }

        LogAdmission fatal = pipeline.TryEmit(LoggingPipelineTests.FlushSpec(LogLevel.Fatal), context);
        sink.AppendGate.TrySetResult();
        await pipeline.FlushAsync();

        // Assert
        Assert.All(admissions, admission => Assert.Equal(LogAdmission.Accepted, admission));
        Assert.Equal(LogAdmission.Accepted, fatal);
        IReadOnlyList<LogRecord> records = sink.Snapshot();
        Assert.Equal(12, records.Count);
        Assert.Equal(LogLevel.Fatal, records[1].Level);
        Assert.Equal(LogLevel.Info, records[0].Level);
        Assert.Equal(
            Enumerable.Range(1, records.Count).Select(sequence => (long)sequence).ToArray(),
            records.Select(record => record.Sequence).ToArray());
    }
}
