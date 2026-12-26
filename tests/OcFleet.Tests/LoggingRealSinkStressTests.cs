using OcFleet.Core;
using OcFleet.Core.Logging;
using OcFleet.Diagnostics;
using OcFleet.Diagnostics.LogStorage;

namespace OcFleet.Tests;

/// <summary>
/// Real-sink stress and failure gates. These tests wire the producer pipeline
/// through <see cref="LoggingComposition.CreatePipeline"/> into the real JSONL
/// storage composition on temporary roots. They never mock the filesystem or
/// the owned sink and they keep readback on <see cref="ILogQuery.ReadPage"/>.
/// </summary>
public sealed class LoggingRealSinkStressTests
{
    // Test kind: collaboration stress test. Concurrent producers share one
    // bounded pipeline over the real segmented sink; every attempt is either
    // accepted once or counted as a queue drop, sequence order is strict, and
    // each severity lane survives readback through the query port.
    [Fact]
    public async Task ConcurrentProducersPersistMixedSeverityRecordsInOrder()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
        LogCatalog catalog = SeverityCatalog();
        OperationContext context = LoggingFixtures.Context();
        using LogStoreComponents components = LogStoreComposition.Create(
            root,
            clock,
            catalog,
            new FleetRedactor());
        try
        {
            await using LogPipeline pipeline = LoggingComposition.CreatePipeline(
                PipelineOptions(minimumLevel: LogLevel.Trace),
                components.Sink,
                clock,
                catalog,
                new FleetRedactor());
            LogLevel[] levels = Enum.GetValues<LogLevel>();
            const int workers = 8;
            const int perWorker = 100;

            // Act
            (LogLevel Level, LogAdmission Admission)[][] admissions = await Task.WhenAll(
                Enumerable.Range(0, workers).Select(worker => Task.Run(() =>
                {
                    var results = new (LogLevel Level, LogAdmission Admission)[perWorker];
                    for (var index = 0; index < perWorker; index++)
                    {
                        LogLevel level = levels[(worker + index) % levels.Length];
                        var spec = new LogEventSpec(
                            SeverityEvent(level),
                            level,
                            fields: LoggingFixtures.Fields(("count", LogValue.FromInteger(index))));
                        results[index] = (level, pipeline.TryEmit(spec, context));
                    }

                    return results;
                }))).WaitAsync(TimeSpan.FromSeconds(30));

            await pipeline.FlushAsync().WaitAsync(TimeSpan.FromSeconds(30));
            var snapshotBeforeRead = SnapshotStore(root);
            (List<LogRecord>? records, List<LogPageStatus>? statuses) = ReadAll(components.Query, pageSize: 64);
            var snapshotAfterRead = SnapshotStore(root);
            LogPipelineStats stats = pipeline.Stats();

            // Assert
            (LogLevel Level, LogAdmission Admission)[] attempts = admissions.SelectMany(result => result).ToArray();
            var accepted = attempts.Count(result => result.Admission == LogAdmission.Accepted);
            var dropped = attempts.Count(result => result.Admission == LogAdmission.Dropped);
            Assert.Equal(workers * perWorker, accepted + dropped);
            Assert.True(accepted > 0);
            Assert.Equal(accepted, stats.Accepted);
            Assert.Equal(dropped, stats.Dropped);
            Assert.Equal(0, stats.Filtered);
            Assert.Equal(0, stats.Drops.TotalFiltered);
            Assert.Equal(
                (long)dropped,
                stats.Drops.Dropped(LogDropReason.QueueFull)
                + stats.Drops.Dropped(LogDropReason.QueueContention));
            Assert.Equal(0, stats.Drops.Dropped(LogDropReason.SinkFailure));
            Assert.Equal(0, stats.SinkFailures);
            Assert.True(
                stats.Queue.Count <= LogLimits.ProducerQueueRecords,
                $"queued records {stats.Queue.Count} exceeded {LogLimits.ProducerQueueRecords}");
            Assert.True(
                stats.Queue.Bytes <= LogLimits.ProducerQueueBytes,
                $"queued bytes {stats.Queue.Bytes} exceeded {LogLimits.ProducerQueueBytes}");
            Assert.Equal(0, stats.Queue.Count);
            Assert.Equal(0, stats.Queue.Bytes);
            Assert.Equal((long)accepted, stats.Queue.Accepted);
            // The saturation fast path records its drop in the telemetry
            // counters without taking the queue gate, so queue-local drops are
            // a subset of the authoritative drop telemetry.
            Assert.True(
                stats.Queue.FullDrops + stats.Queue.ContentionDrops <= dropped,
                $"queue drops {stats.Queue.FullDrops + stats.Queue.ContentionDrops} exceeded telemetry drops {dropped}");

            Assert.Equal(accepted, records.Count);
            Assert.Equal(
                Enumerable.Range(1, records.Count).Select(sequence => (long)sequence),
                records.Select(record => record.Sequence));
            Assert.All(statuses, status => Assert.Equal(LogPageStatus.Available, status));

            var expectedByLevel = attempts
                .Where(result => result.Admission == LogAdmission.Accepted)
                .GroupBy(result => result.Level)
                .ToDictionary(group => group.Key, group => group.LongCount());
            var persistedByLevel = records
                .GroupBy(record => record.Level)
                .ToDictionary(group => group.Key, group => group.LongCount());
            Assert.Equal(expectedByLevel.Count, persistedByLevel.Count);
            foreach (KeyValuePair<LogLevel, long> pair in expectedByLevel)
            {
                Assert.Equal(pair.Value, persistedByLevel[pair.Key]);
            }

            Assert.Equal(snapshotBeforeRead, snapshotAfterRead);
        }
        finally
        {
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: collaboration test over the real store adapters. A page read
    // while the writer is still open leaves every segment byte, sidecar byte,
    // and positions.state byte untouched, and returns records in store order.
    [Fact]
    public async Task ReadPageLeavesStoreFilesUnchanged()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
        using LogStoreComponents components = LogStoreComposition.Create(
            root,
            clock,
            LogStorageFixtures.Catalog(),
            new FleetRedactor());
        try
        {
            await components.Sink.AppendBatchAsync(
                Enumerable.Range(1, 5)
                    .Select(sequence => LogStorageFixtures.Record(sequence))
                    .ToArray(),
                CancellationToken.None);
            var before = SnapshotStore(root);

            // Act
            LogPage page = components.Query.ReadPage(new LogFilter(), null, 500);
            var after = SnapshotStore(root);

            // Assert
            Assert.Equal(LogPageStatus.Available, page.Status);
            Assert.NotNull(page.Next);
            Assert.Equal(5, page.Next.Value.Position);
            Assert.Equal(
                [1L, 2L, 3L, 4L, 5L],
                page.Records.Select(record => record.Sequence));
            Assert.Equal(before, after);
        }
        finally
        {
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: true external-boundary integration test over a real
    // read-only segments directory. The sink rejects the append, the pipeline
    // exhausts retries, and the producer sees only an accepted admission while
    // the dropped batch is counted with its failure reason.
    [Fact]
    public async Task ReadOnlySegmentsDirectoryCountsSinkFailureDrops()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        var root = LogStorageFixtures.NewRoot();
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var catalog = LogCatalog.CreateCore();
        OperationContext context = LoggingFixtures.Context();
        using LogStoreComponents components = LogStoreComposition.Create(
            root,
            clock,
            catalog,
            new FleetRedactor());
        var layout = new LogStoreLayout(root);
        try
        {
            File.SetUnixFileMode(
                layout.SegmentsDirectory,
                UnixFileMode.UserRead | UnixFileMode.UserExecute);
            await using LogPipeline pipeline = LoggingComposition.CreatePipeline(
                PipelineOptions(attempts: 2),
                components.Sink,
                clock,
                catalog,
                new FleetRedactor());
            LogEventSpec spec = LoggingPipelineTests.FlushSpec();

            // Act
            LogAdmission admission = default;
            Exception producerFailure = Record.Exception(
                () => admission = pipeline.TryEmit(spec, context));
            await pipeline.FlushAsync().WaitAsync(TimeSpan.FromSeconds(30));
            LogPipelineStats stats = pipeline.Stats();

            // Assert
            Assert.Null(producerFailure);
            Assert.Equal(LogAdmission.Accepted, admission);
            Assert.Equal(1, stats.Accepted);
            Assert.Equal(1, stats.Dropped);
            Assert.Equal(1, stats.Drops.Dropped(LogDropReason.SinkFailure));
            Assert.Equal(0, stats.Drops.TotalFiltered);
            Assert.True(
                stats.SinkFailures >= 1,
                $"expected at least one sink failure, observed {stats.SinkFailures}");
            Assert.Equal(0, stats.Queue.Count);
            Assert.Equal(0, stats.Queue.Bytes);
        }
        finally
        {
            if (Directory.Exists(layout.SegmentsDirectory))
            {
                File.SetUnixFileMode(
                    layout.SegmentsDirectory,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: true external-boundary integration test. Replacing the store
    // root directory with a regular file after the sink acquired its lease
    // makes segment creation fail; the pipeline counts a sink-failure drop and
    // the producer path stays exception-free and non-blocking.
    [Fact]
    public async Task StoreRootReplacedByFileCountsSinkFailureDrops()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        var parent = LogStorageFixtures.NewRoot();
        var root = Path.Combine(parent, "store");
        var relocated = Path.Combine(parent, "relocated");
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var catalog = LogCatalog.CreateCore();
        OperationContext context = LoggingFixtures.Context();
        using LogStoreComponents components = LogStoreComposition.Create(
            root,
            clock,
            catalog,
            new FleetRedactor());
        try
        {
            Directory.Move(root, relocated);
            await File.WriteAllTextAsync(root, "occupied");
            await using LogPipeline pipeline = CreateDeterministicPipeline(
                PipelineOptions(attempts: 2),
                components.Sink,
                clock,
                catalog);
            LogEventSpec spec = LoggingPipelineTests.FlushSpec();

            // Act
            LogAdmission admission = default;
            Exception producerFailure = Record.Exception(
                () => admission = pipeline.TryEmit(spec, context));
            await pipeline.FlushAsync().WaitAsync(TimeSpan.FromSeconds(30));
            LogPipelineStats stats = pipeline.Stats();

            // Assert
            Assert.Null(producerFailure);
            Assert.Equal(LogAdmission.Accepted, admission);
            Assert.Equal(1, stats.Accepted);
            Assert.Equal(1, stats.Dropped);
            Assert.Equal(1, stats.Drops.Dropped(LogDropReason.SinkFailure));
            Assert.Equal(0, stats.Drops.TotalFiltered);
            Assert.True(
                stats.SinkFailures >= 1,
                $"expected at least one sink failure, observed {stats.SinkFailures}");
            Assert.Equal(0, stats.Queue.Count);
            Assert.Equal(0, stats.Queue.Bytes);
        }
        finally
        {
            LogStorageFixtures.DeleteQuietly(parent);
        }
    }

    // Test kind: true external-boundary integration test. A tiny retention
    // policy makes the direct seed rotate records into two metadata-bearing
    // segments whose accounted bytes exceed the budget; the next producer
    // record triggers retention and then store pressure, which must surface as
    // a counted sink-failure drop instead of a producer exception.
    [Fact]
    public async Task TinyRetentionPolicyRotatesThenCountsPressureDrops()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
        LogCatalog catalog = LogStorageFixtures.Catalog();
        var counters = new LogStorageCounters();
        LogRetentionPolicy policy = LogStorageFixtures.Policy(
            maxAccountedBytes: 32 * 1024,
            maxSealedSegments: 8,
            maxSealedBytes: 256 * 1024,
            maxSegmentBytes: 64);
        var layout = new LogStoreLayout(root);
        OperationContext context = LoggingFixtures.Context();
        using LogStoreComponents components = LogStoreComposition.Create(
            root,
            clock,
            catalog,
            new FleetRedactor(),
            policy,
            counters);
        try
        {
            await components.Sink.AppendBatchAsync(
                new[] { LogStorageFixtures.Record(1), LogStorageFixtures.Record(2) },
                CancellationToken.None);
            Assert.Equal(
                2,
                Directory.GetFiles(layout.SegmentsDirectory, "*.ndjson*")
                    .Count(name => name.EndsWith(".ndjson", StringComparison.Ordinal)
                        || name.EndsWith(".ndjson.open", StringComparison.Ordinal)));
            Assert.True(Directory.GetFiles(layout.SegmentsDirectory, "*.ndjson").Length >= 1);
            await using LogPipeline pipeline = CreateDeterministicPipeline(
                PipelineOptions(attempts: 2),
                components.Sink,
                clock,
                catalog);
            var spec = new LogEventSpec(
                "logging.test",
                LogLevel.Info,
                fields: LoggingFixtures.Fields(("count", LogValue.FromInteger(3))));
            var pressureBefore = counters.Pressure;

            // Act
            LogAdmission admission = default;
            Exception producerFailure = Record.Exception(
                () => admission = pipeline.TryEmit(spec, context));
            await pipeline.FlushAsync().WaitAsync(TimeSpan.FromSeconds(30));
            LogPipelineStats stats = pipeline.Stats();

            // Assert
            Assert.Null(producerFailure);
            Assert.Equal(LogAdmission.Accepted, admission);
            Assert.Equal(1, stats.Accepted);
            Assert.Equal(1, stats.Dropped);
            Assert.Equal(1, stats.Drops.Dropped(LogDropReason.SinkFailure));
            Assert.Equal(0, stats.Drops.TotalFiltered);
            Assert.True(
                counters.Pressure > pressureBefore,
                $"expected store pressure accounting, observed {counters.Pressure}");
            Assert.True(
                stats.SinkFailures >= 1,
                $"expected at least one sink failure, observed {stats.SinkFailures}");
            Assert.Equal(0, stats.Queue.Count);
            Assert.Equal(0, stats.Queue.Bytes);
        }
        finally
        {
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // The failure-classification tests keep the real sink but replace the
    // pipeline's wall-clock retry budget with a manual time source, so a loaded
    // host can never turn a counted sink failure into a budget timeout.
    private static LogPipeline CreateDeterministicPipeline(
        LogPipelineOptions options,
        ILogSink sink,
        IClock clock,
        LogCatalog catalog)
    {
        return new LogPipeline(
            sink,
            new BoundedLogBuffer(LogQueueLimits.Producer, new MonitorLogQueueGate()),
            catalog,
            new FleetRedactor(),
            clock,
            new ManualLogTimeSource(),
            options);
    }

    private static LogPipelineOptions PipelineOptions(
        int attempts = 3,
        LogLevel minimumLevel = LogLevel.Debug)
    {
        return new LogPipelineOptions
        {
            Instance = "9f2c1d7a4b6e8c019f2c1d7a4b6e8c01",
            Build = "0.8.23",
            MinimumLevel = minimumLevel,
            SinkRetryAttempts = attempts,
            SinkRetryDelay = TimeSpan.FromMilliseconds(1),
            SinkRetryBudget = TimeSpan.FromSeconds(1),
            DrainTimeout = TimeSpan.FromSeconds(1),
        };
    }

    private static LogCatalog SeverityCatalog()
    {
        return new LogCatalog(
            Enum.GetValues<LogLevel>().Select(level => new LogEventDefinition(
                SeverityEvent(level),
                level,
                LogSubsystem.Logging,
                [LogFieldDefinition.Number("count", 0)])));
    }

    private static string SeverityEvent(LogLevel level) =>
        $"logging.real.{level.ToString().ToLowerInvariant()}";

    private static (List<LogRecord> Records, List<LogPageStatus> Statuses) ReadAll(
        ILogQuery query,
        int pageSize)
    {
        var records = new List<LogRecord>();
        var statuses = new List<LogPageStatus>();
        LogCursor? cursor = null;
        do
        {
            LogPage page = query.ReadPage(new LogFilter(), cursor, pageSize);
            statuses.Add(page.Status);
            records.AddRange(page.Records);
            cursor = page.Next;
        }
        while (cursor is not null);

        return (records, statuses);
    }

    private static string SnapshotStore(string root)
    {
        var layout = new LogStoreLayout(root);
        var paths = new List<string>();
        if (Directory.Exists(layout.SegmentsDirectory))
        {
            paths.AddRange(Directory.GetFiles(layout.SegmentsDirectory));
        }

        if (File.Exists(layout.PositionsStatePath))
        {
            paths.Add(layout.PositionsStatePath);
        }

        return string.Join(
            "\n",
            paths.Order(StringComparer.Ordinal).Select(path =>
                $"{Path.GetRelativePath(root, path)}:{Convert.ToBase64String(File.ReadAllBytes(path))}"));
    }
}
