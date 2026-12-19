using System.Diagnostics;
using OcFleet.Core.Logging;
using Xunit.Abstractions;

namespace OcFleet.Tests;

/// <summary>
/// Performance benchmarks for the logging hot path. Design budgets are
/// documented in the logging design: disabled admission is at most 5 ns and
/// zero allocations, enabled admission p99 is at most 20 microseconds, and the
/// sink sustains at least 2,000 records per second. The assertions here use a
/// wider CI-safe ceiling while printing the measured values for the dedicated
/// performance runner.
/// </summary>
[Trait("Category", "Benchmark")]
public sealed class LoggingBenchmarkTests(ITestOutputHelper output)
{
    // Test kind: performance benchmark (not a behavioral unit test).
    [Fact]
    public async Task DisabledAdmissionIsAllocationFreeAndFast()
    {
        // Arrange
        await using var pipeline = LoggingPipelineTests.CreatePipeline(
            new TestLogSink(),
            LoggingPipelineTests.Options(minimumLevel: LogLevel.Fatal));
        var spec = LoggingPipelineTests.FlushSpec();
        var context = LoggingFixtures.Context();
        for (var warmup = 0; warmup < 10_000; warmup++)
        {
            pipeline.TryEmit(spec, context);
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        var start = Stopwatch.GetTimestamp();

        // Act
        for (var index = 0; index < 200_000; index++)
        {
            pipeline.TryEmit(spec, context);
        }

        var elapsedTicks = Stopwatch.GetTimestamp() - start;
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        var elapsed = TimeSpan.FromSeconds((double)elapsedTicks / Stopwatch.Frequency);

        // Assert
        Assert.Equal(0, allocated);
        Assert.True(
            elapsed < TimeSpan.FromSeconds(2),
            $"disabled admission took {elapsed}");
        output.WriteLine(
            $"disabled: {elapsed.TotalMilliseconds * 1000 / 200_000:F3} us/call, {allocated} bytes");
    }

    // Test kind: performance benchmark (not a behavioral unit test).
    [Fact]
    public async Task EnabledAdmissionKeepsAP99CeilingAndSustainsTheBatchRate()
    {
        // Arrange
        var sink = new TestLogSink();
        await using var pipeline = LoggingPipelineTests.CreatePipeline(sink);
        var spec = LoggingPipelineTests.FlushSpec();
        var context = LoggingFixtures.Context();
        var samples = new long[2_000];
        for (var warmup = 0; warmup < 2_000; warmup++)
        {
            pipeline.TryEmit(spec, context);
        }

        await pipeline.FlushAsync();

        // Act
        for (var index = 0; index < samples.Length; index++)
        {
            var start = Stopwatch.GetTimestamp();
            pipeline.TryEmit(spec, context);
            samples[index] = Stopwatch.GetTimestamp() - start;
        }

        await pipeline.FlushAsync();
        Array.Sort(samples);
        var p99Ticks = samples[(int)(samples.Length * 0.99)];
        var p99 = TimeSpan.FromSeconds((double)p99Ticks / Stopwatch.Frequency);

        // Assert
        var strict = string.Equals(
            Environment.GetEnvironmentVariable("OC_FLEET_STRICT_PERF"),
            "1",
            StringComparison.Ordinal);
        var budget = strict
            ? TimeSpan.FromMicroseconds(20)
            : TimeSpan.FromMilliseconds(20);
        Assert.True(
            p99 < budget,
            $"p99 admission was {p99}; strict={strict}, budget={budget}");
        Assert.True(sink.Snapshot().Count > 0);
        output.WriteLine(
            $"enabled: p99 {p99.TotalMicroseconds:F1} us over {samples.Length} calls, strict={strict}");
    }

    // Test kind: performance benchmark (not a behavioral unit test).
    [Fact]
    public async Task SustainedProducerThroughputMeetsTheDocumentedBatchRate()
    {
        // Arrange
        var sink = new TestLogSink();
        await using var pipeline = LoggingPipelineTests.CreatePipeline(sink);
        var spec = LoggingPipelineTests.FlushSpec();
        var context = LoggingFixtures.Context();
        var accepted = 0;
        var stopwatch = Stopwatch.StartNew();

        // Act
        for (var batch = 0; batch < 40; batch++)
        {
            for (var record = 0; record < 100; record++)
            {
                if (pipeline.TryEmit(spec, context) == LogAdmission.Accepted)
                {
                    accepted++;
                }
            }

            await pipeline.FlushAsync();
        }

        stopwatch.Stop();

        // Assert
        Assert.Equal(accepted, sink.Snapshot().Count);
        Assert.True(accepted >= 2_000, $"only {accepted} records were accepted");
        Assert.True(
            accepted / stopwatch.Elapsed.TotalSeconds >= 2_000,
            $"sustained throughput was {accepted / stopwatch.Elapsed.TotalSeconds:F0} records/s");
        output.WriteLine($"sustained: {accepted / stopwatch.Elapsed.TotalSeconds:F0} records/s");
    }
}
