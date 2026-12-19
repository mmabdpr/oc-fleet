using OcFleet.Core.Logging;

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
        await using var pipeline = LoggingPipelineTests.CreatePipeline(sink);
        var spec = LoggingPipelineTests.FlushSpec();
        var context = LoggingFixtures.Context();

        // Act
        var admissions = await Task.WhenAll(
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
        var records = sink.Snapshot();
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
        await using var pipeline = LoggingPipelineTests.CreatePipeline(
            sink,
            LoggingPipelineTests.Options(drainTimeout: TimeSpan.FromSeconds(2)));
        var spec = LoggingPipelineTests.FlushSpec();
        var context = LoggingFixtures.Context();

        // Act
        var admissions = await Task.WhenAll(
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
        var stats = pipeline.Stats();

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
}
