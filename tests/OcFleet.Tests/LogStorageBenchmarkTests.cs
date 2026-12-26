using System.Diagnostics;
using OcFleet.Core.Logging;
using OcFleet.Diagnostics;
using OcFleet.Diagnostics.LogStorage;
using Xunit.Abstractions;

namespace OcFleet.Tests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class LogStorageBenchmarkSuite
{
    private LogStorageBenchmarkSuite()
    {
    }

    public const string Name = "LogStorageBenchmarks";
}

/// <summary>
/// Performance benchmarks for the segmented JSONL store. CI runs a smaller
/// fixture and relative ceilings; the dedicated performance runner sets
/// <c>OC_FLEET_STRICT_STORAGE_PERF=1</c> for the absolute 200 MiB matrix:
/// append throughput at least 2,000 records/s, selective query p95 at most
/// 150 ms, first page at most 500 ms, commit visibility p95 at most 250 ms,
/// and bounded store bytes.
/// </summary>
[Collection(LogStorageBenchmarkSuite.Name)]
[Trait("Category", "Benchmark")]
public sealed class LogStorageBenchmarkTests(ITestOutputHelper output)
{
    private static bool Strict => string.Equals(
        Environment.GetEnvironmentVariable("OC_FLEET_STRICT_STORAGE_PERF"),
        "1",
        StringComparison.Ordinal);

    // Test kind: performance benchmark (not a behavioral unit test).
    [Fact]
    public async Task AppendThroughputMeetsTheDocumentedRate()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new LogStoreLayout(root);
        LogCatalog catalog = LogStorageFixtures.Catalog();
        var sink = new JsonlSegmentSink(
            clock,
            layout,
            catalog,
            new FleetRedactor(),
            policy: LogRetentionPolicy.Default);
        LogRecord[] records = Enumerable.Range(1, 4_096)
            .Select(sequence => LogStorageFixtures.Record(sequence))
            .ToArray();
        const int batchRecords = LogLimits.BatchMaxRecords;
        try
        {
            // Act
            var start = Stopwatch.GetTimestamp();
            for (var offset = 0; offset < records.Length; offset += batchRecords)
            {
                Memory<LogRecord> batch = records.AsMemory(
                    offset,
                    Math.Min(batchRecords, records.Length - offset));
                await sink.AppendBatchAsync(batch, CancellationToken.None);
            }

            TimeSpan elapsed = Stopwatch.GetElapsedTime(start);
            var rate = records.Length / elapsed.TotalSeconds;

            // Assert
            output.WriteLine($"append: {rate:F0} records/s over {records.Length} records");
            Assert.True(rate >= 2_000, $"append throughput {rate:F0} records/s");
            Assert.Equal(records.Length, sink.PublishedThrough);
        }
        finally
        {
            sink.Dispose();
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: performance benchmark (not a behavioral unit test). Append
    // CPU includes the sink's serialization, disk writes, sealing, and retention
    // work sampled from Process.TotalProcessorTime. After a retention pass the
    // store must hold only the policy's sealed bounds and a bounded managed heap.
    [Fact]
    public async Task AppendCpuAndRetainedSegmentBoundsStayWithinBudgets()
    {
        // Arrange
        const int recordCount = 2_048;
        const int warmupRecords = 64;
        var root = LogStorageFixtures.NewRoot();
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new LogStoreLayout(root);
        LogCatalog catalog = BenchmarkCatalog();
        LogRetentionPolicy policy = LogStorageFixtures.Policy(
            maxAccountedBytes: 2 * 1024 * 1024,
            maxSealedSegments: 4,
            maxSealedBytes: 512 * 1024,
            maxSegmentBytes: 64 * 1024);
        var sink = new JsonlSegmentSink(
            clock,
            layout,
            catalog,
            new FleetRedactor(),
            policy: policy);
        LogRecord[] records = Enumerable.Range(1, recordCount)
            .Select(sequence => BenchmarkRecord(catalog, sequence))
            .ToArray();
        const int batchRecords = LogLimits.BatchMaxRecords;
        try
        {
            await sink.AppendBatchAsync(
                records.AsMemory(0, warmupRecords),
                CancellationToken.None);
            CollectGarbage();
            var retainedBefore = GC.GetTotalMemory(forceFullCollection: true);
            var process = Process.GetCurrentProcess();
            TimeSpan processorBefore = process.TotalProcessorTime;
            var start = Stopwatch.GetTimestamp();

            // Act
            for (var offset = warmupRecords; offset < records.Length; offset += batchRecords)
            {
                Memory<LogRecord> batch = records.AsMemory(
                    offset,
                    Math.Min(batchRecords, records.Length - offset));
                await sink.AppendBatchAsync(batch, CancellationToken.None);
            }

            clock.Advance(TimeSpan.FromMinutes(11));
            await sink.SealStaleAsync(CancellationToken.None);
            await sink.ApplyRetentionAsync(CancellationToken.None);
            TimeSpan elapsed = Stopwatch.GetElapsedTime(start);
            TimeSpan processor = process.TotalProcessorTime - processorBefore;
            CollectGarbage();
            var retainedManaged = GC.GetTotalMemory(forceFullCollection: true) - retainedBefore;

            // Assert
            const int measuredRecords = recordCount - warmupRecords;
            var cpuPerRecord = processor.TotalMicroseconds / measuredRecords;
            var cpuBudget = Strict ? 5_000 : 20_000;
            var bytes = DirectoryBytes(root);
            var byteBudget = Strict ? 768 * 1024 : policy.MaxAccountedBytes;
            var managedBudget = Strict ? 2 * 1024 * 1024 : 16 * 1024 * 1024;
            var sealedSegments = Directory.GetFiles(layout.SegmentsDirectory, "*.ndjson").Length;
            var openSegments = Directory.GetFiles(layout.SegmentsDirectory, "*.ndjson.open").Length;
            output.WriteLine(
                $"store cpu: {cpuPerRecord:F1} us/record, {measuredRecords / elapsed.TotalSeconds:F0} records/s, " +
                $"bytes={bytes}, sealed={sealedSegments}, open={openSegments}, " +
                $"retained={retainedManaged}, strict={Strict}");
            Assert.Equal(recordCount, sink.PublishedThrough);
            Assert.Equal(0, sink.ActiveIdentityCount);
            Assert.Equal(0, openSegments);
            Assert.True(
                sealedSegments > 0 && sealedSegments <= policy.MaxSealedSegments,
                $"sealed segment count {sealedSegments} exceeded {policy.MaxSealedSegments}");
            Assert.True(bytes <= byteBudget, $"retained store bytes {bytes} over {byteBudget}");
            Assert.True(
                retainedManaged <= managedBudget,
                $"sink retained {retainedManaged} bytes over {managedBudget}");
            Assert.True(
                cpuPerRecord <= cpuBudget,
                $"append CPU was {cpuPerRecord:F1} us/record; strict={Strict}, budget={cpuBudget} us");
        }
        finally
        {
            sink.Dispose();
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: performance benchmark (not a behavioral unit test).
    [Fact]
    public async Task CommitVisibilityStaysWithinTheBudget()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new LogStoreLayout(root);
        LogCatalog catalog = BenchmarkCatalog();
        var sink = new JsonlSegmentSink(
            clock,
            layout,
            catalog,
            new FleetRedactor(),
            policy: LogRetentionPolicy.Default);
        var query = new JsonlLogQuery(
            new LogStoreDescriptor(root),
            new FileLogSegmentReader(layout, new LogStoreLeases()),
            catalog,
            clock);
        var samples = new List<double>();
        var visible = new List<bool>();
        try
        {
            // Act
            for (var sequence = 1; sequence <= 20; sequence++)
            {
                var started = Stopwatch.GetTimestamp();
                await sink.AppendBatchAsync(
                    new[] { BenchmarkRecord(catalog, sequence) },
                    CancellationToken.None);
                LogPage page = query.ReadPage(new LogFilter(), null, 500);
                visible.Add(page.Records.Any(record => record.Sequence == sequence));
                samples.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            }

            var p95 = Percentile(samples, 0.95);
            var budget = Strict ? 250 : 5_000;

            // Assert
            Assert.All(visible, Assert.True);
            output.WriteLine($"commit visibility p95: {p95:F1} ms, strict={Strict}");
            Assert.True(p95 <= budget, $"commit visibility p95 {p95:F1} ms");
        }
        finally
        {
            sink.Dispose();
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: performance benchmark (not a behavioral unit test).
    [Fact]
    public async Task TwoHundredMebibyteSelectiveQueryAndFirstPageMeetTheGate()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new LogStoreLayout(root);
        LogCatalog catalog = BenchmarkCatalog();
        var sink = new JsonlSegmentSink(
            clock,
            layout,
            catalog,
            new FleetRedactor(),
            policy: LogRetentionPolicy.Default);
        try
        {
            var sealedIdentities = Strict ? 18 : 2;
            var activeIdentities = Strict ? 32 : 2;
            var recordsPerSegment = Strict ? 2_260 : 64;
            var sealedCount = await FillStore(
                sink,
                catalog,
                clock,
                sealedIdentities,
                activeIdentities,
                recordsPerSegment);
            var query = new JsonlLogQuery(
                new LogStoreDescriptor(root),
                new FileLogSegmentReader(layout, new LogStoreLeases()),
                catalog,
                clock);
            var bytes = DirectoryBytes(root);

            // Act
            var firstPage = Measure(() => query.ReadPage(new LogFilter(), null, 500));
            var selective = new List<double>();
            for (var index = 0; index < 20; index++)
            {
                selective.Add(Measure(() => query.ReadPage(
                    new LogFilter(
                        MinimumLevel: LogLevel.Warn,
                        Subsystem: LogSubsystem.Board,
                        CorrelationId: "ffffffffffffffffffffffffffffffff"),
                    null,
                    500)));
            }

            var p95 = Percentile(selective, 0.95);
            var firstBudget = Strict ? 500 : 5_000;
            var selectiveBudget = Strict ? 150 : 5_000;

            // Assert
            output.WriteLine(
                $"store: {bytes / (1024.0 * 1024.0):F1} MiB, sealed={sealedCount}, " +
                $"first={firstPage:F1} ms, selective p95={p95:F1} ms, strict={Strict}");
            Assert.True(bytes <= 256L * 1024 * 1024, $"store bytes {bytes}");
            Assert.True(firstPage <= firstBudget, $"first page {firstPage:F1} ms");
            Assert.True(p95 <= selectiveBudget, $"selective p95 {p95:F1} ms");
        }
        finally
        {
            sink.Dispose();
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    private static async Task<int> FillStore(
        JsonlSegmentSink sink,
        LogCatalog catalog,
        TestClock clock,
        int sealedIdentities,
        int activeIdentities,
        int recordsPerSegment)
    {
        var sealedCount = 0;
        for (var identity = 0; identity < sealedIdentities; identity++)
        {
            var instance = Instance(identity);
            for (var offset = 0; offset < recordsPerSegment; offset += 64)
            {
                var count = Math.Min(64, recordsPerSegment - offset);
                var records = new LogRecord[count];
                for (var index = 0; index < count; index++)
                {
                    records[index] = BenchmarkRecord(
                        catalog,
                        offset + index + 1,
                        instance,
                        LogStorageFixtures.Start.AddMinutes(identity));
                }

                await sink.AppendBatchAsync(records, CancellationToken.None);
            }

            clock.Advance(TimeSpan.FromMinutes(11));
            await sink.SealStaleAsync(CancellationToken.None);
            sealedCount++;
        }

        for (var identity = sealedIdentities; identity < sealedIdentities + activeIdentities; identity++)
        {
            var instance = Instance(identity);
            for (var offset = 0; offset < recordsPerSegment; offset += 64)
            {
                var count = Math.Min(64, recordsPerSegment - offset);
                var records = new LogRecord[count];
                for (var index = 0; index < count; index++)
                {
                    records[index] = BenchmarkRecord(
                        catalog,
                        offset + index + 1,
                        instance,
                        LogStorageFixtures.Start.AddMinutes(identity));
                }

                await sink.AppendBatchAsync(records, CancellationToken.None);
            }
        }

        return sealedCount;
    }

    private static string Instance(int index) => index.ToString("x32", System.Globalization.CultureInfo.InvariantCulture);

    private static LogCatalog BenchmarkCatalog() => new(
    [
        new LogEventDefinition(
            "logging.bench",
            LogLevel.Info,
            LogSubsystem.Logging,
            [
                LogFieldDefinition.Token("pad1", 400),
                LogFieldDefinition.Token("pad2", 400),
                LogFieldDefinition.Token("pad3", 400),
                LogFieldDefinition.Token("pad4", 400),
            ]),
    ]);

    private static LogRecord BenchmarkRecord(
        LogCatalog catalog,
        long sequence,
        string? instance = null,
        DateTimeOffset? timestamp = null)
    {
        _ = catalog;
        return new LogRecord
        {
            Timestamp = timestamp ?? LogStorageFixtures.Start,
            Sequence = sequence,
            Instance = instance ?? LogStorageFixtures.InstanceA,
            Process = LogProcess.Engine,
            Build = "0.8.23",
            Level = LogLevel.Info,
            Subsystem = LogSubsystem.Logging,
            Event = "logging.bench",
            CorrelationId = LogStorageFixtures.CorrelationA,
            SpanId = LogStorageFixtures.Span,
            Attributes = LogFields.From(
                ("pad1", LogValue.FromText(new string('x', 400))),
                ("pad2", LogValue.FromText(new string('x', 400))),
                ("pad3", LogValue.FromText(new string('x', 400))),
                ("pad4", LogValue.FromText(new string('x', 400)))),
        };
    }

    private static double Measure(Func<LogPage> action)
    {
        var start = Stopwatch.GetTimestamp();
        _ = action();
        return Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    }

    private static double Percentile(IReadOnlyList<double> samples, double percentile)
    {
        var ordered = samples.Order().ToArray();
        var index = (int)Math.Ceiling(percentile * ordered.Length) - 1;
        return ordered[Math.Clamp(index, 0, ordered.Length - 1)];
    }

    private static void CollectGarbage()
    {
        _ = GC.GetTotalMemory(forceFullCollection: true);
        GC.WaitForPendingFinalizers();
        _ = GC.GetTotalMemory(forceFullCollection: true);
    }

    private static long DirectoryBytes(string root)
    {
        if (!Directory.Exists(root))
        {
            return 0;
        }

        return Directory.GetFiles(root, "*", SearchOption.AllDirectories)
            .Sum(path => new FileInfo(path).Length);
    }
}
