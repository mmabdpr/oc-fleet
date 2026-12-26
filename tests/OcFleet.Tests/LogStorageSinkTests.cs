using System.Text;
using OcFleet.Core.Logging;
using OcFleet.Diagnostics;
using OcFleet.Diagnostics.LogStorage;

namespace OcFleet.Tests;

/// <summary>
/// State-based unit and external-boundary tests for the sink lifecycle,
/// revalidation, pressure admission, retention, and recovery failure paths.
/// Contract readback semantics live in the contract suite; the boundary suite
/// owns the core crash ordering.
/// </summary>
public sealed class LogStorageSinkTests
{
    // Test kind: state-based unit test.
    [Fact]
    public async Task FlushMaintainsAnActiveSegment()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
        JsonlSegmentSink sink = Sink(clock, root);
        try
        {
            await sink.AppendBatchAsync(
                new[] { LogStorageFixtures.Record(1) },
                CancellationToken.None);

            // Act
            await sink.FlushAsync(CancellationToken.None);

            // Assert
            Assert.Equal(1, sink.PublishedThrough);
        }
        finally
        {
            sink.Dispose();
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: state-based unit test.
    [Fact]
    public async Task RunOnceMaintainsAnActiveSegment()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
        JsonlSegmentSink sink = Sink(clock, root);
        try
        {
            await sink.AppendBatchAsync(
                new[] { LogStorageFixtures.Record(1) },
                CancellationToken.None);
            clock.Advance(TimeSpan.FromMinutes(6));

            // Act
            await sink.RunOnceAsync(CancellationToken.None);

            // Assert
            Assert.Equal(1, sink.PublishedThrough);
            Assert.False(sink.IsCorrupt);
        }
        finally
        {
            sink.Dispose();
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: state-based unit test.
    [Fact]
    public void DisposeIsIdempotent()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        JsonlSegmentSink sink = Sink(TestClocks.Fixed(LogStorageFixtures.Start), root);

        // Act
        sink.Dispose();
        DisposeAgain(sink);

        // Assert
        Assert.Equal(0, sink.ActiveIdentityCount);
        LogStorageFixtures.DeleteQuietly(root);
    }

    private static void DisposeAgain(JsonlSegmentSink disposable) => disposable.Dispose();

    // Test kind: state-based unit test.
    [Fact]
    public async Task EmptyBatchIsANoOp()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        JsonlSegmentSink sink = Sink(TestClocks.Fixed(LogStorageFixtures.Start), root);
        try
        {
            // Act
            await sink.AppendBatchAsync(ReadOnlyMemory<LogRecord>.Empty, CancellationToken.None);

            // Assert
            Assert.Equal(0, sink.PublishedThrough);
        }
        finally
        {
            sink.Dispose();
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: state-based unit test.
    [Fact]
    public async Task AppendAfterDisposeThrows()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        JsonlSegmentSink sink = Sink(TestClocks.Fixed(LogStorageFixtures.Start), root);
        sink.Dispose();

        // Act
        Exception failure = await Record.ExceptionAsync(() => sink.AppendBatchAsync(
            new[] { LogStorageFixtures.Record(1) },
            CancellationToken.None).AsTask());

        // Assert
        Assert.IsType<ObjectDisposedException>(failure);
        LogStorageFixtures.DeleteQuietly(root);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("append")]
    [InlineData("flush")]
    [InlineData("run-once")]
    [InlineData("seal-stale")]
    [InlineData("retention")]
    public async Task CancelledOperationsRespectTheToken(string operation)
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        JsonlSegmentSink sink = Sink(TestClocks.Fixed(LogStorageFixtures.Start), root);
        using var canceled = new CancellationTokenSource();
        await canceled.CancelAsync();
        try
        {
            // Act
            Exception failure = await Record.ExceptionAsync(
                () => InvokeCancelledOperationAsync(sink, operation, canceled.Token));

            // Assert
            Assert.IsType<OperationCanceledException>(failure, exactMatch: false);
        }
        finally
        {
            sink.Dispose();
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: state-based unit test.
    [Fact]
    public async Task RetiredStoreRefusesAppends()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new LogStoreLayout(root);
        JsonlSegmentSink first = Sink(clock, root);
        await first.AppendBatchAsync(
            new[] { LogStorageFixtures.Record(1) },
            CancellationToken.None);
        first.Dispose();
        File.Delete(layout.PositionsStatePath);
        JsonlSegmentSink retired = Sink(clock, root);
        try
        {
            // Act
            Exception failure = await Record.ExceptionAsync(() => retired.AppendBatchAsync(
                new[] { LogStorageFixtures.Record(2) },
                CancellationToken.None).AsTask());

            // Assert
            Assert.IsType<LogStoreCorruptException>(failure);
            Assert.True(retired.IsRetired);
            Assert.True(retired.IsCorrupt);
        }
        finally
        {
            retired.Dispose();
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("flush")]
    [InlineData("run-once")]
    [InlineData("seal-stale")]
    [InlineData("retention")]
    public async Task RetiredStoreMaintenanceIsANoOp(string operation)
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new LogStoreLayout(root);
        JsonlSegmentSink first = Sink(clock, root);
        await first.AppendBatchAsync(
            new[] { LogStorageFixtures.Record(1) },
            CancellationToken.None);
        first.Dispose();
        File.Delete(layout.PositionsStatePath);
        using JsonlSegmentSink retired = Sink(clock, root);

        // Act
        Exception failure = await Record.ExceptionAsync(
            () => InvokeRetiredMaintenanceAsync(retired, operation));

        // Assert
        Assert.Null(failure);
        Assert.True(retired.IsRetired);
        LogStorageFixtures.DeleteQuietly(root);
    }

    // Test kind: state-based unit test. Invalid, oversized, and duplicate
    // records in one batch are counted drops.
    [Fact]
    public async Task InvalidOversizeAndDuplicateRecordsAreCounted()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        var counters = new LogStorageCounters();
        var sink = new JsonlSegmentSink(
            TestClocks.Fixed(LogStorageFixtures.Start),
            new LogStoreLayout(root),
            OversizeCatalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy(),
            counters: counters);
        try
        {
            // Act
            await sink.AppendBatchAsync(
                new[]
                {
                    LogStorageFixtures.Record(1, @event: "logging.test") with { Version = 2 },
                    LogStorageFixtures.Record(2, @event: "logging.test"),
                    LogStorageFixtures.Record(2, @event: "logging.test"),
                    OversizeRecord(3),
                },
                CancellationToken.None);

            // Assert
            Assert.Equal(1, sink.PublishedThrough);
            Assert.True(counters.Revalidated >= 2);
            Assert.Equal(1, counters.Duplicate);
        }
        finally
        {
            sink.Dispose();
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: state-based unit test.
    [Fact]
    public async Task RedactionChangedRecordIsDropped()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        var counters = new LogStorageCounters();
        var sink = new JsonlSegmentSink(
            TestClocks.Fixed(LogStorageFixtures.Start),
            new LogStoreLayout(root),
            OversizeCatalog(),
            new ChangedRedactor(),
            policy: LogStorageFixtures.Policy(),
            counters: counters);
        try
        {
            // Act
            await sink.AppendBatchAsync(
                new[] { LogStorageFixtures.Record(1, @event: "logging.test") },
                CancellationToken.None);

            // Assert
            Assert.Equal(0, sink.PublishedThrough);
            Assert.Equal(1, counters.Revalidated);
        }
        finally
        {
            sink.Dispose();
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: state-based unit test.
    [Fact]
    public async Task ThrowingRedactorRecordIsDropped()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        var counters = new LogStorageCounters();
        var sink = new JsonlSegmentSink(
            TestClocks.Fixed(LogStorageFixtures.Start),
            new LogStoreLayout(root),
            OversizeCatalog(),
            new ThrowingRedactor(),
            policy: LogStorageFixtures.Policy(),
            counters: counters);
        try
        {
            // Act
            await sink.AppendBatchAsync(
                new[] { LogStorageFixtures.Record(4, @event: "logging.test") },
                CancellationToken.None);

            // Assert
            Assert.Equal(0, sink.PublishedThrough);
            Assert.Equal(1, counters.Revalidated);
        }
        finally
        {
            sink.Dispose();
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: state-based unit test.
    [Fact]
    public async Task PressureRefusesABatchWhenNothingCanBeReclaimed()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        var counters = new LogStorageCounters();
        var sink = new JsonlSegmentSink(
            TestClocks.Fixed(LogStorageFixtures.Start),
            new LogStoreLayout(root),
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy(maxAccountedBytes: 10),
            counters: counters);
        try
        {
            // Act
            Exception failure = await Record.ExceptionAsync(() => sink.AppendBatchAsync(
                new[] { LogStorageFixtures.Record(1) },
                CancellationToken.None).AsTask());

            // Assert
            Assert.IsType<LogStorePressureException>(failure);
            Assert.Equal(1, counters.Pressure);
            Assert.Equal(0, sink.PublishedThrough);
        }
        finally
        {
            sink.Dispose();
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: state-based unit test.
    [Fact]
    public async Task PressureRefusesWhenTheHardStoreCapCannotBeMet()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        LogRetentionPolicy policy = LogStorageFixtures.Policy() with
        {
            HardStoreCapBytes = 1_000,
            TransientHeadroomBytes = 5_000,
            MaxAccountedBytes = 1_000_000,
        };
        var sink = new JsonlSegmentSink(
            TestClocks.Fixed(LogStorageFixtures.Start),
            new LogStoreLayout(root),
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: policy);
        try
        {
            // Act
            Exception failure = await Record.ExceptionAsync(() => sink.AppendBatchAsync(
                new[] { LogStorageFixtures.Record(1) },
                CancellationToken.None).AsTask());

            // Assert
            Assert.IsType<LogStorePressureException>(failure);
        }
        finally
        {
            sink.Dispose();
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: state-based unit test. Retention may free a sealed segment
    // and then admit the same batch.
    [Fact]
    public async Task RetentionFreesSpaceBeforeAdmissionRefuses()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var sink = new JsonlSegmentSink(
            clock,
            new LogStoreLayout(root),
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy(maxAccountedBytes: 89_500));
        try
        {
            await sink.AppendBatchAsync(
                new[] { LogStorageFixtures.Record(1) },
                CancellationToken.None);
            clock.Advance(TimeSpan.FromMinutes(6));
            await sink.SealStaleAsync(CancellationToken.None);

            // Act
            await sink.AppendBatchAsync(
                new[]
                {
                    LogStorageFixtures.Record(2),
                    LogStorageFixtures.Record(3),
                    LogStorageFixtures.Record(4),
                    LogStorageFixtures.Record(5),
                },
                CancellationToken.None);

            // Assert
            Assert.Equal(5, sink.PublishedThrough);
            Assert.Empty(Directory.GetFiles(
                new LogStoreLayout(root).SegmentsDirectory,
                "*.ndjson"));
        }
        finally
        {
            sink.Dispose();
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: true external-boundary integration test. A state commit
    // failure rolls the allocated positions back and a retry is accepted.
    [Fact]
    public async Task StateCommitFailureRollsBackAndAllowsRetry()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new LogStoreLayout(root);
        JsonlSegmentSink sink = Sink(clock, root);
        try
        {
            await sink.AppendBatchAsync(
                new[] { LogStorageFixtures.Record(1) },
                CancellationToken.None);
            var obstacle = layout.PositionsStatePath + ".tmp";
            Directory.CreateDirectory(obstacle);
            Exception failure = await Record.ExceptionAsync(() => sink.AppendBatchAsync(
                new[] { LogStorageFixtures.Record(2) },
                CancellationToken.None).AsTask());
            Directory.Delete(obstacle);

            // Act
            await sink.AppendBatchAsync(
                new[] { LogStorageFixtures.Record(2) },
                CancellationToken.None);

            // Assert
            Assert.NotNull(failure);
            Assert.Equal(2, sink.PublishedThrough);
        }
        finally
        {
            sink.Dispose();
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: true external-boundary integration test. A corrupt active
    // meta is sealed incomplete instead of being appended to.
    [Fact]
    public async Task CorruptActiveMetaIsSealedIncompleteOnReopen()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new LogStoreLayout(root);
        JsonlSegmentSink first = Sink(clock, root);
        await first.AppendBatchAsync(
            new[] { LogStorageFixtures.Record(1) },
            CancellationToken.None);
        first.Dispose();
        var openFile = Directory.GetFiles(layout.SegmentsDirectory, "*.ndjson.open").Single();
        await File.WriteAllTextAsync(openFile + ".meta.json", "not-json");

        // Act
        using JsonlSegmentSink reopened = Sink(clock, root);

        // Assert
        Assert.False(File.Exists(openFile));
        var sealedFile = openFile[..^".open".Length];
        Assert.True(File.Exists(sealedFile));
        LogSegmentMeta? meta = JsonlSegmentMeta.TryParse(
            await File.ReadAllTextAsync(sealedFile + ".meta.json"),
            Path.GetFileName(sealedFile));
        Assert.NotNull(meta);
        Assert.False(meta.Complete);
    }

    // Test kind: true external-boundary integration test.
    [Fact]
    public async Task ActiveFileShorterThanItsMetaIsSealedIncomplete()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new LogStoreLayout(root);
        JsonlSegmentSink first = Sink(clock, root);
        await first.AppendBatchAsync(
            new[] { LogStorageFixtures.Record(1), LogStorageFixtures.Record(2) },
            CancellationToken.None);
        first.Dispose();
        var openFile = Directory.GetFiles(layout.SegmentsDirectory, "*.ndjson.open").Single();
        await using (var stream = new FileStream(openFile, FileMode.Open, FileAccess.Write, FileShare.Read))
        {
            stream.SetLength(3);
        }

        // Act
        using JsonlSegmentSink reopened = Sink(clock, root);

        // Assert
        Assert.False(File.Exists(openFile));
        Assert.Equal(2, reopened.PublishedThrough);
    }

    // Test kind: true external-boundary integration test. A sealed file with
    // no trustworthy meta gets a minimal incomplete meta and is not served.
    [Fact]
    public async Task SealedFileWithoutMetaGetsAMinimalIncompleteMeta()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new LogStoreLayout(root);
        JsonlSegmentSink first = Sink(clock, root);
        await first.AppendBatchAsync(
            new[] { LogStorageFixtures.Record(1) },
            CancellationToken.None);
        first.Dispose();
        var openFile = Directory.GetFiles(layout.SegmentsDirectory, "*.ndjson.open").Single();
        var sealedFile = openFile[..^".open".Length];
        File.Move(openFile, sealedFile);
        File.Delete(openFile + ".meta.json");

        // Act
        using JsonlSegmentSink reopened = Sink(clock, root);
        LogSegmentMeta? meta = JsonlSegmentMeta.TryParse(
            await File.ReadAllTextAsync(sealedFile + ".meta.json"),
            Path.GetFileName(sealedFile));

        // Assert
        Assert.NotNull(meta);
        Assert.False(meta.Complete);
        Assert.Equal(0, meta.Records);
        Assert.Equal(1, reopened.PublishedThrough);
    }

    // Test kind: true external-boundary integration test. A sealed complete
    // meta is authoritative and a longer file is truncated to it.
    [Fact]
    public async Task SealedCompleteMetaTruncatesALongerFile()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new LogStoreLayout(root);
        JsonlSegmentSink sink = Sink(clock, root);
        await sink.AppendBatchAsync(
            new[] { LogStorageFixtures.Record(1) },
            CancellationToken.None);
        clock.Advance(TimeSpan.FromMinutes(6));
        await sink.SealStaleAsync(CancellationToken.None);
        sink.Dispose();
        var sealedFile = Directory.GetFiles(layout.SegmentsDirectory, "*.ndjson").Single();
        LogSegmentMeta? meta = JsonlSegmentMeta.TryParse(
            await File.ReadAllTextAsync(sealedFile + ".meta.json"),
            Path.GetFileName(sealedFile));
        Assert.NotNull(meta);
        await using (var stream = new FileStream(sealedFile, FileMode.Append, FileAccess.Write, FileShare.Read))
        {
            stream.Write("tail"u8);
        }

        // Act
        using JsonlSegmentSink reopened = Sink(clock, root);

        // Assert
        Assert.Equal(meta.Bytes, new FileInfo(sealedFile).Length);
        Assert.Equal(1, reopened.PublishedThrough);
    }

    // Test kind: true external-boundary integration test. A valid sealed pair
    // wins over a stale active meta.
    [Fact]
    public async Task StaleActiveMetaIsRemovedWhenTheSealedPairExists()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new LogStoreLayout(root);
        JsonlSegmentSink sink = Sink(clock, root);
        await sink.AppendBatchAsync(
            new[] { LogStorageFixtures.Record(1) },
            CancellationToken.None);
        sink.Dispose();
        var openFile = Directory.GetFiles(layout.SegmentsDirectory, "*.ndjson.open").Single();
        var openMeta = openFile + ".meta.json";
        var sealedFile = openFile[..^".open".Length];
        var sealedMeta = sealedFile + ".meta.json";
        LogSegmentMeta? parsed = JsonlSegmentMeta.TryParse(await File.ReadAllTextAsync(openMeta), Path.GetFileName(openFile));
        Assert.NotNull(parsed);
        File.Move(openFile, sealedFile);
        await File.WriteAllBytesAsync(
            sealedMeta,
            JsonlSegmentMeta.Serialize(parsed with
            {
                File = Path.GetFileName(sealedFile),
                State = LogSegmentStates.Sealed,
                Complete = true,
            }));

        // Act
        using JsonlSegmentSink reopened = Sink(clock, root);

        // Assert
        Assert.False(File.Exists(openMeta));
        Assert.Equal(1, reopened.PublishedThrough);
    }

    // Test kind: state-based unit test. Retention counts and skips a corrupt
    // sealed segment without failing the pass.
    [Fact]
    public async Task RetentionCountsCorruptSealedSegments()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new LogStoreLayout(root);
        var counters = new LogStorageCounters();
        var sink = new JsonlSegmentSink(
            clock,
            layout,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy(),
            counters: counters);
        await sink.AppendBatchAsync(
            new[] { LogStorageFixtures.Record(1) },
            CancellationToken.None);
        clock.Advance(TimeSpan.FromMinutes(6));
        await sink.SealStaleAsync(CancellationToken.None);
        sink.Dispose();
        var sealedFile = Directory.GetFiles(layout.SegmentsDirectory, "*.ndjson").Single();
        await File.WriteAllTextAsync(sealedFile + ".meta.json", "broken");
        using var reopened = new JsonlSegmentSink(
            clock,
            layout,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy(),
            counters: counters);

        // Act
        await reopened.ApplyRetentionAsync(CancellationToken.None);

        // Assert
        Assert.True(counters.CorruptSegments > 0);
    }

    // Test kind: state-based unit test. A pinned segment keeps the budget over
    // the cap, so the retention command reports pressure.
    [Fact]
    public async Task RetentionReportsPressureWhenAPinnedSegmentBlocksTheBudget()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new LogStoreLayout(root);
        var leases = new LogStoreLeases();
        var sink = new JsonlSegmentSink(
            clock,
            layout,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy(maxAccountedBytes: 50_000),
            leases: leases);
        await sink.AppendBatchAsync(
            new[] { LogStorageFixtures.Record(1) },
            CancellationToken.None);
        clock.Advance(TimeSpan.FromMinutes(6));
        await sink.SealStaleAsync(CancellationToken.None);
        var sealedFile = Directory.GetFiles(layout.SegmentsDirectory, "*.ndjson").Single();
        using IDisposable pin = leases.AcquireShared(Path.GetFileName(sealedFile));
        try
        {
            // Act
            Exception failure = await Record.ExceptionAsync(
                () => sink.ApplyRetentionAsync(CancellationToken.None).AsTask());

            // Assert
            Assert.IsType<LogStorePressureException>(failure);
        }
        finally
        {
            sink.Dispose();
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    private static async Task InvokeCancelledOperationAsync(
        JsonlSegmentSink sink,
        string operation,
        CancellationToken token)
    {
        switch (operation)
        {
            case "append":
                await sink.AppendBatchAsync(
                    new[] { LogStorageFixtures.Record(1) },
                    token);
                break;
            case "flush":
                await sink.FlushAsync(token);
                break;
            case "run-once":
                await sink.RunOnceAsync(token);
                break;
            case "seal-stale":
                await sink.SealStaleAsync(token);
                break;
            case "retention":
                await sink.ApplyRetentionAsync(token);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(operation));
        }
    }

    private static async Task InvokeRetiredMaintenanceAsync(
        JsonlSegmentSink sink,
        string operation)
    {
        switch (operation)
        {
            case "flush":
                await sink.FlushAsync(CancellationToken.None);
                break;
            case "run-once":
                await sink.RunOnceAsync(CancellationToken.None);
                break;
            case "seal-stale":
                await sink.SealStaleAsync(CancellationToken.None);
                break;
            case "retention":
                await sink.ApplyRetentionAsync(CancellationToken.None);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(operation));
        }
    }

    private static JsonlSegmentSink Sink(TestClock clock, string root) => new(
        clock,
        new LogStoreLayout(root),
        LogStorageFixtures.Catalog(),
        new FleetRedactor(),
        policy: LogStorageFixtures.Policy());

    private static LogCatalog OversizeCatalog() => new(
    [
        new LogEventDefinition(
            "logging.test",
            LogLevel.Info,
            LogSubsystem.Logging,
            [
                LogFieldDefinition.Number("count", 0),
                LogFieldDefinition.Token("pad1", 400),
                LogFieldDefinition.Token("pad2", 400),
                LogFieldDefinition.Token("pad3", 400),
                LogFieldDefinition.Token("pad4", 400),
                LogFieldDefinition.Token("pad5", 300),
            ]),
    ]);

    private static LogRecord OversizeRecord(long sequence) => new()
    {
        Timestamp = LogStorageFixtures.Start,
        Sequence = sequence,
        Instance = LogStorageFixtures.InstanceA,
        Process = LogProcess.Engine,
        Build = "0.8.23",
        Level = LogLevel.Info,
        Subsystem = LogSubsystem.Logging,
        Event = "logging.test",
        CorrelationId = LogStorageFixtures.CorrelationA,
        SpanId = LogStorageFixtures.Span,
        Attributes = LogFields.From(
            ("pad1", LogValue.FromText(new string('x', 400))),
            ("pad2", LogValue.FromText(new string('x', 400))),
            ("pad3", LogValue.FromText(new string('x', 400))),
            ("pad4", LogValue.FromText(new string('x', 400))),
            ("pad5", LogValue.FromText(new string('x', 300)))),
    };

    private sealed class ChangedRedactor : ILogRedactor
    {
        public LogFields Sanitize(LogFields fields) => new(fields.Values);
    }
}

/// <summary>Test kind: state-based unit test of seal failure and retry.</summary>
public sealed class LogStorageSealFailureTests
{
    // Test kind: true external-boundary integration test. A failure before the
    // first rename leaves the active segment usable for a retry.
    [Fact]
    public async Task SealFailureBeforeTheRenameKeepsTheActiveSegment()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new LogStoreLayout(root);
        var sink = new JsonlSegmentSink(
            clock,
            layout,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy());
        try
        {
            await sink.AppendBatchAsync(
                new[] { LogStorageFixtures.Record(1) },
                CancellationToken.None);
            var openFile = Directory.GetFiles(layout.SegmentsDirectory, "*.ndjson.open").Single();
            var sealedFile = openFile[..^".open".Length];
            var temp = sealedFile + ".meta.json.tmp";
            Directory.CreateDirectory(temp);
            clock.Advance(TimeSpan.FromMinutes(6));
            Exception failure = await Record.ExceptionAsync(
                () => sink.SealStaleAsync(CancellationToken.None).AsTask());
            Directory.Delete(temp);

            // Act
            await sink.SealStaleAsync(CancellationToken.None);

            // Assert
            Assert.NotNull(failure);
            Assert.True(File.Exists(sealedFile));
            Assert.False(File.Exists(openFile));
            Assert.Equal(1, sink.PublishedThrough);
        }
        finally
        {
            sink.Dispose();
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: state-based unit test. A failure after the open -> sealed
    // rename is completed in-process before the error surfaces.
    [Fact]
    public async Task SealFailureAfterTheRenameCompletesThePairInProcess()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new MutableLayout(root, failAtSegmentsAccess: 3);
        var counters = new LogStorageCounters();
        var sink = new JsonlSegmentSink(
            clock,
            layout,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy(),
            counters: counters);
        try
        {
            await sink.AppendBatchAsync(
                new[] { LogStorageFixtures.Record(1) },
                CancellationToken.None);
            layout.ArmFailure(3);
            clock.Advance(TimeSpan.FromMinutes(6));

            // Act
            Exception failure = await Record.ExceptionAsync(
                () => sink.SealStaleAsync(CancellationToken.None).AsTask());

            // Assert
            var files = Directory.GetFiles(layout.SegmentsDirectory);
            Assert.True(Array.Exists(files, path => path.EndsWith(".ndjson", StringComparison.Ordinal)),
                $"failure={failure}; files={string.Join(",", files.Select(Path.GetFileName))}; accesses={layout.SegmentsAccesses}");
            var sealedFile = files.Single(path => path.EndsWith(".ndjson", StringComparison.Ordinal));
            LogSegmentMeta? meta = JsonlSegmentMeta.TryParse(
                await File.ReadAllTextAsync(sealedFile + ".meta.json"),
                Path.GetFileName(sealedFile));
            Assert.NotNull(failure);
            Assert.NotNull(meta);
            Assert.True(meta.Complete);
        }
        finally
        {
            sink.Dispose();
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: state-based unit test. A failure after the state rename is
    // post-commit and counted, never thrown.
    [Fact]
    public async Task PostCommitDirectoryFlushFailureIsCounted()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new MutableLayout(root);
        var counters = new LogStorageCounters();
        var sink = new JsonlSegmentSink(
            clock,
            layout,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy(),
            counters: counters);
        try
        {
            layout.Root = Path.Combine(root, "missing-root");

            // Act
            await sink.AppendBatchAsync(
                new[] { LogStorageFixtures.Record(1) },
                CancellationToken.None);

            // Assert
            Assert.Equal(1, sink.PublishedThrough);
            Assert.Equal(1, counters.PostCommitFailure);
        }
        finally
        {
            sink.Dispose();
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: true external-boundary integration test. A rollback that
    // cannot restore the pre-batch map seals the segment incomplete.
    [Fact]
    public async Task RollbackRestoreFailureSealsTheSegmentIncomplete()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new LogStoreLayout(root);
        var sink = new JsonlSegmentSink(
            clock,
            layout,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy());
        try
        {
            await sink.AppendBatchAsync(
                new[] { LogStorageFixtures.Record(1) },
                CancellationToken.None);
            var openFile = Directory.GetFiles(layout.SegmentsDirectory, "*.ndjson.open").Single();
            var metaPath = openFile + ".meta.json";
            LogSegmentMeta? meta = JsonlSegmentMeta.TryParse(await File.ReadAllTextAsync(metaPath), Path.GetFileName(openFile));
            Assert.NotNull(meta);
            await File.WriteAllBytesAsync(
                metaPath,
                JsonlSegmentMeta.Serialize(meta with { Bytes = 999_999 }));
            var obstacle = metaPath + ".tmp";
            Directory.CreateDirectory(obstacle);

            // Act
            Exception failure = await Record.ExceptionAsync(() => sink.AppendBatchAsync(
                new[] { LogStorageFixtures.Record(2) },
                CancellationToken.None).AsTask());
            Directory.Delete(obstacle);

            // Assert
            Assert.NotNull(failure);
            Assert.False(File.Exists(openFile));
            var sealedFile = openFile[..^".open".Length];
            LogSegmentMeta? sealedMeta = JsonlSegmentMeta.TryParse(
                await File.ReadAllTextAsync(sealedFile + ".meta.json"),
                Path.GetFileName(sealedFile));
            Assert.NotNull(sealedMeta);
            Assert.False(sealedMeta.Complete);
        }
        finally
        {
            sink.Dispose();
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: state-based unit test.
    [Fact]
    public async Task RecoverySealsAnActiveSegmentWhoseIndexedLineIsCorrupt()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new LogStoreLayout(root);
        var sink = new JsonlSegmentSink(
            clock,
            layout,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy());
        await sink.AppendBatchAsync(
            new[] { LogStorageFixtures.Record(1), LogStorageFixtures.Record(2) },
            CancellationToken.None);
        sink.Dispose();
        var openFile = Directory.GetFiles(layout.SegmentsDirectory, "*.ndjson.open").Single();
        var lines = await File.ReadAllLinesAsync(openFile);
        await File.WriteAllLinesAsync(openFile, [lines[0], "{broken"]);

        // Act
        using var reopened = new JsonlSegmentSink(
            clock,
            layout,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy());

        // Assert
        Assert.False(File.Exists(openFile));
    }

    // Test kind: state-based unit test.
    [Fact]
    public async Task RecoverySealsAnActiveSegmentWhoseFileEndsEarly()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new LogStoreLayout(root);
        var sink = new JsonlSegmentSink(
            clock,
            layout,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy());
        await sink.AppendBatchAsync(
            new[] { LogStorageFixtures.Record(1), LogStorageFixtures.Record(2) },
            CancellationToken.None);
        sink.Dispose();
        var openFile = Directory.GetFiles(layout.SegmentsDirectory, "*.ndjson.open").Single();
        LogSegmentMeta? meta = JsonlSegmentMeta.TryParse(
            await File.ReadAllTextAsync(openFile + ".meta.json"),
            Path.GetFileName(openFile));
        Assert.NotNull(meta);
        var lines = await File.ReadAllLinesAsync(openFile);
        await File.WriteAllLinesAsync(openFile, [lines[0]]);

        // Act
        using var reopened = new JsonlSegmentSink(
            clock,
            layout,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy());

        // Assert
        Assert.False(File.Exists(openFile));
    }

    // Test kind: state-based unit test. A failed pair completion is counted.
    [Fact]
    public async Task PairCompletionFailureIsCounted()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new MutableLayout(root);
        var counters = new LogStorageCounters();
        var sink = new JsonlSegmentSink(
            clock,
            layout,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy(),
            counters: counters);
        try
        {
            await sink.AppendBatchAsync(
                new[] { LogStorageFixtures.Record(1) },
                CancellationToken.None);
            layout.SecondFailureAccess = 4;
            layout.ArmFailure(3);
            clock.Advance(TimeSpan.FromMinutes(6));

            // Act
            Exception failure = await Record.ExceptionAsync(
                () => sink.SealStaleAsync(CancellationToken.None).AsTask());

            // Assert
            Assert.NotNull(failure);
            Assert.True(counters.CorruptSegments > 0);
        }
        finally
        {
            sink.Dispose();
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    private sealed class MutableLayout : ILogStoreLayout
    {
        private readonly string root;
        private readonly string segments;
        private int segmentsAccesses;

        public MutableLayout(string root, int failAtSegmentsAccess = 0)
        {
            this.root = root;
            Root = root;
            segments = Path.Combine(root, "segments");
            PositionsStatePath = Path.Combine(root, "positions.state");
            LockPath = Path.Combine(root, "collector.lock");
            RetiredPath = Path.Combine(root, "retired");
            FailAtSegmentsAccess = failAtSegmentsAccess;
        }

        public int SecondFailureAccess { get; set; }

        public string Root { get; set; }

        public int FailAtSegmentsAccess { get; set; }

        public int SegmentsAccesses => segmentsAccesses;

        public void ArmFailure(int at)
        {
            segmentsAccesses = 0;
            FailAtSegmentsAccess = at;
        }

        public string SegmentsDirectory
        {
            get
            {
                segmentsAccesses++;
                if ((FailAtSegmentsAccess > 0 && segmentsAccesses == FailAtSegmentsAccess)
                    || (SecondFailureAccess > 0 && segmentsAccesses == SecondFailureAccess))
                {
                    return Path.Combine(root, "missing-segments");
                }

                return segments;
            }
        }

        public string PositionsStatePath { get; }

        public string LockPath { get; }

        public string RetiredPath { get; }

        string ILogStoreLayout.Root => Root;
    }
}

/// <summary>Test kind: state-based and external-boundary recovery cases.</summary>
public sealed class LogStorageRecoveryTests
{
    // Test kind: state-based unit test.
    [Theory]
    [InlineData("{")]
    [InlineData("{\"v\":2,\"published_through\":1,\"retention_floor\":0,\"epoch\":\"e\"}")]
    [InlineData("{\"v\":1,\"published_through\":-1,\"retention_floor\":0,\"epoch\":\"e\"}")]
    [InlineData("{\"v\":1,\"published_through\":1,\"retention_floor\":0,\"epoch\":\"short\"}")]
    public async Task CorruptOrInvalidStateRetiresTheEpoch(string stateJson)
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new LogStoreLayout(root);
        var sink = new JsonlSegmentSink(
            clock,
            layout,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy());
        await sink.AppendBatchAsync(
            new[] { LogStorageFixtures.Record(1) },
            CancellationToken.None);
        sink.Dispose();
        await File.WriteAllTextAsync(layout.PositionsStatePath, stateJson);

        // Act
        using var reopened = new JsonlSegmentSink(
            clock,
            layout,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy());

        // Assert
        Assert.True(reopened.IsRetired);
        Assert.True(File.Exists(layout.RetiredPath));
    }

    // Test kind: state-based unit test.
    [Fact]
    public async Task ReopeningARetiredRootKeepsItRetired()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new LogStoreLayout(root);
        var sink = new JsonlSegmentSink(
            clock,
            layout,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy());
        await sink.AppendBatchAsync(
            new[] { LogStorageFixtures.Record(1) },
            CancellationToken.None);
        sink.Dispose();
        File.Delete(layout.PositionsStatePath);
        var firstRetired = new JsonlSegmentSink(
            clock,
            layout,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy());
        firstRetired.Dispose();

        // Act
        using var secondRetired = new JsonlSegmentSink(
            clock,
            layout,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy());

        // Assert
        Assert.True(secondRetired.IsRetired);
    }

    // Test kind: state-based unit test. Recovery scans a multi-run active map
    // and keeps its published records.
    [Fact]
    public async Task MultiRunActiveMapRecoversWithEveryRun()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new LogStoreLayout(root);
        var sink = new JsonlSegmentSink(
            clock,
            layout,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy());
        await sink.AppendBatchAsync(
            new[]
            {
                LogStorageFixtures.Record(1),
                LogStorageFixtures.Record(1, instance: LogStorageFixtures.InstanceB),
                LogStorageFixtures.Record(2),
            },
            CancellationToken.None);
        sink.Dispose();

        // Act
        using var reopened = new JsonlSegmentSink(
            clock,
            layout,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy());

        // Assert
        Assert.Equal(3, reopened.PublishedThrough);
    }

    // Test kind: state-based unit test. A pending run beyond the watermark is
    // dropped by recovery and the committed prefix is kept.
    [Fact]
    public async Task RecoveryDropsRunsBeyondTheWatermark()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new LogStoreLayout(root);
        var sink = new JsonlSegmentSink(
            clock,
            layout,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy());
        await sink.AppendBatchAsync(
            new[]
            {
                LogStorageFixtures.Record(1),
                LogStorageFixtures.Record(1, instance: LogStorageFixtures.InstanceB),
                LogStorageFixtures.Record(2),
            },
            CancellationToken.None);
        sink.Dispose();
        var state = await File.ReadAllTextAsync(layout.PositionsStatePath);
        await File.WriteAllTextAsync(
            layout.PositionsStatePath,
            state.Replace("\"published_through\":3", "\"published_through\":1", StringComparison.Ordinal));

        // Act
        using var reopened = new JsonlSegmentSink(
            clock,
            layout,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy());

        // Assert
        Assert.Equal(1, reopened.PublishedThrough);
    }

    // Test kind: state-based unit test.
    [Fact]
    public async Task RecoverySealsAnActiveSegmentWithABlankIndexedLine()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new LogStoreLayout(root);
        var sink = new JsonlSegmentSink(
            clock,
            layout,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy());
        await sink.AppendBatchAsync(
            new[] { LogStorageFixtures.Record(1) },
            CancellationToken.None);
        sink.Dispose();
        var openFile = Directory.GetFiles(layout.SegmentsDirectory, "*.ndjson.open").Single();
        await File.WriteAllTextAsync(openFile, "\n");

        // Act
        using var reopened = new JsonlSegmentSink(
            clock,
            layout,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy());

        // Assert
        Assert.False(File.Exists(openFile));
    }

    // Test kind: state-based unit test.
    [Fact]
    public async Task RecoverySealsAnActiveSegmentWhoseMetaBytesAreTooSmall()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new LogStoreLayout(root);
        var sink = new JsonlSegmentSink(
            clock,
            layout,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy());
        await sink.AppendBatchAsync(
            new[] { LogStorageFixtures.Record(1) },
            CancellationToken.None);
        sink.Dispose();
        var openFile = Directory.GetFiles(layout.SegmentsDirectory, "*.ndjson.open").Single();
        var metaPath = openFile + ".meta.json";
        LogSegmentMeta? meta = JsonlSegmentMeta.TryParse(await File.ReadAllTextAsync(metaPath), Path.GetFileName(openFile));
        Assert.NotNull(meta);
        await File.WriteAllBytesAsync(metaPath, JsonlSegmentMeta.Serialize(meta with { Bytes = 1 }));

        // Act
        using var reopened = new JsonlSegmentSink(
            clock,
            layout,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy());

        // Assert
        Assert.False(File.Exists(openFile));
    }

    // Test kind: true external-boundary integration test. An unreadable active
    // meta is treated as corrupt and the segment is sealed incomplete.
    [Fact]
    public async Task UnreadableActiveMetaSealsIncomplete()
    {
        if (OperatingSystem.IsWindows())
        {
            // POSIX sharing and mode-bit semantics do not exist on Windows, so the
            // platform-neutral path and lock tests cover that host.
            return;
        }

        // Arrange
        var root = LogStorageFixtures.NewRoot();
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new LogStoreLayout(root);
        var sink = new JsonlSegmentSink(
            clock,
            layout,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy());
        await sink.AppendBatchAsync(
            new[] { LogStorageFixtures.Record(1) },
            CancellationToken.None);
        sink.Dispose();
        var openFile = Directory.GetFiles(layout.SegmentsDirectory, "*.ndjson.open").Single();
        var metaPath = openFile + ".meta.json";
        File.SetUnixFileMode(metaPath, UnixFileMode.None);
        try
        {
            // Act
            using var reopened = new JsonlSegmentSink(
                clock,
                layout,
                LogStorageFixtures.Catalog(),
                new FleetRedactor(),
                policy: LogStorageFixtures.Policy());

            // Assert
            Assert.False(File.Exists(openFile));
        }
        finally
        {
            if (File.Exists(metaPath))
            {
                File.SetUnixFileMode(
                    metaPath,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: true external-boundary integration test. A sealed pair and an
    // active meta without a temp file completes from the active meta.
    [Fact]
    public async Task OneSidedPairWithoutATempCompletesFromTheActiveMeta()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new LogStoreLayout(root);
        var sink = new JsonlSegmentSink(
            clock,
            layout,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy());
        await sink.AppendBatchAsync(
            new[] { LogStorageFixtures.Record(1) },
            CancellationToken.None);
        sink.Dispose();
        var openFile = Directory.GetFiles(layout.SegmentsDirectory, "*.ndjson.open").Single();
        var sealedFile = openFile[..^".open".Length];
        File.Move(openFile, sealedFile);

        // Act
        using var reopened = new JsonlSegmentSink(
            clock,
            layout,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy());

        // Assert
        Assert.True(File.Exists(sealedFile + ".meta.json"));
        Assert.False(File.Exists(openFile + ".meta.json"));
    }

    // Test kind: state-based unit test. A stray matching file without a segment
    // extension does not confuse the next segment number.
    [Fact]
    public async Task StrayMatchingFileDoesNotBreakSegmentNumbering()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        var layout = new LogStoreLayout(root);
        var sink = new JsonlSegmentSink(
            TestClocks.Fixed(LogStorageFixtures.Start),
            layout,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy());
        try
        {
            Directory.CreateDirectory(layout.SegmentsDirectory);
            await File.WriteAllTextAsync(
                Path.Combine(
                    layout.SegmentsDirectory,
                    $"engine-{LogStorageFixtures.InstanceA}-2026030110-xyz.tmp"),
                "x");

            // Act
            await sink.AppendBatchAsync(
                new[] { LogStorageFixtures.Record(1) },
                CancellationToken.None);

            // Assert
            Assert.Equal(1, sink.PublishedThrough);
        }
        finally
        {
            sink.Dispose();
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: state-based unit test. Retention counts a delete permission
    // failure as pinned rather than failing the pass.
    [Fact]
    public async Task RetentionCountsAnUndeletableSealedSegment()
    {
        if (OperatingSystem.IsWindows())
        {
            // POSIX sharing and mode-bit semantics do not exist on Windows, so the
            // platform-neutral path and lock tests cover that host.
            return;
        }

        // Arrange
        var root = LogStorageFixtures.NewRoot();
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new LogStoreLayout(root);
        var counters = new LogStorageCounters();
        var sink = new JsonlSegmentSink(
            clock,
            layout,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy(),
            counters: counters);
        await sink.AppendBatchAsync(
            new[] { LogStorageFixtures.Record(1) },
            CancellationToken.None);
        clock.Advance(TimeSpan.FromMinutes(6));
        await sink.SealStaleAsync(CancellationToken.None);
        clock.Advance(TimeSpan.FromMinutes(70));
        File.SetUnixFileMode(
            layout.SegmentsDirectory,
            UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            // Act
            await sink.ApplyRetentionAsync(CancellationToken.None);

            // Assert
            Assert.True(counters.PinnedRetention > 0);
        }
        finally
        {
            File.SetUnixFileMode(
                layout.SegmentsDirectory,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            sink.Dispose();
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: state-based unit test. Retention computes the floor from an
    // active segment as well as sealed segments.
    [Fact]
    public async Task RetentionComputesTheFloorFromActiveSegments()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var sink = new JsonlSegmentSink(
            clock,
            new LogStoreLayout(root),
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy());
        try
        {
            await sink.AppendBatchAsync(
                new[] { LogStorageFixtures.Record(1) },
                CancellationToken.None);
            clock.Advance(TimeSpan.FromMinutes(6));
            await sink.SealStaleAsync(CancellationToken.None);
            await sink.AppendBatchAsync(
                new[] { LogStorageFixtures.Record(2) },
                CancellationToken.None);

            // Act
            await sink.ApplyRetentionAsync(CancellationToken.None);

            // Assert
            Assert.Equal(0, sink.RetentionFloor);
        }
        finally
        {
            sink.Dispose();
            LogStorageFixtures.DeleteQuietly(root);
        }
    }
}

/// <summary>Test kind: state-based recovery fault injection over real files.</summary>
public sealed class LogStorageRecoveryFaultTests
{
    // Test kind: state-based unit test.
    [Fact]
    public async Task RunOnceFlushesAnActiveSegment()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        var sink = new JsonlSegmentSink(
            TestClocks.Fixed(LogStorageFixtures.Start),
            new LogStoreLayout(root),
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy());
        try
        {
            await sink.AppendBatchAsync(
                new[] { LogStorageFixtures.Record(1) },
                CancellationToken.None);

            // Act
            await sink.RunOnceAsync(CancellationToken.None);

            // Assert
            Assert.Equal(1, sink.PublishedThrough);
        }
        finally
        {
            sink.Dispose();
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: true external-boundary integration test.
    [Fact]
    public async Task SealFailureAtTheFirstRenameRemovesTheTempFile()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new LogStoreLayout(root);
        var sink = new JsonlSegmentSink(
            clock,
            layout,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy());
        try
        {
            await sink.AppendBatchAsync(
                new[] { LogStorageFixtures.Record(1) },
                CancellationToken.None);
            var openFile = Directory.GetFiles(layout.SegmentsDirectory, "*.ndjson.open").Single();
            var sealedFile = openFile[..^".open".Length];
            Directory.CreateDirectory(sealedFile);
            clock.Advance(TimeSpan.FromMinutes(6));

            // Act
            Exception failure = await Record.ExceptionAsync(
                () => sink.SealStaleAsync(CancellationToken.None).AsTask());

            // Assert
            Assert.NotNull(failure);
            Assert.False(File.Exists(sealedFile + ".meta.json.tmp"));
            Assert.False(File.Exists(sealedFile + ".meta.json"));
            Assert.True(File.Exists(openFile));
        }
        finally
        {
            sink.Dispose();
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: collaboration test with a fault-injecting layout over a real
    // temporary file. A restriction failure after the stream opens releases the
    // unregistered segment handle and preserves the original exception.
    [Fact]
    public async Task ActiveSegmentRestrictionFailureDisposesTheUnregisteredStream()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var expected = new IOException("synthetic restriction failure");
        var layout = new ThrowingRestrictLayout(root, expected);
        var sink = new JsonlSegmentSink(
            clock,
            layout,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy());
        try
        {
            // Act
            Exception failure = await Record.ExceptionAsync(() => sink.AppendBatchAsync(
                new[] { LogStorageFixtures.Record(1) },
                CancellationToken.None).AsTask());
            var openFile = Directory.GetFiles(layout.SegmentsDirectory, "*.ndjson.open").Single();

            // Assert
            Assert.Same(expected, failure);
            Assert.Equal(0, sink.ActiveIdentityCount);
            await using var exclusive = new FileStream(
                openFile,
                FileMode.Open,
                FileAccess.ReadWrite,
                FileShare.None);
            Assert.True(exclusive.CanRead);
        }
        finally
        {
            sink.Dispose();
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: true external-boundary integration test. A rollback scan that
    // sees a corrupt line seals the segment incomplete, and a seal failure is
    // counted without escaping the rollback.
    [Fact]
    public async Task RollbackNarrowFailureSealsIncompleteAndCountsTheFailure()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new LogStoreLayout(root);
        var counters = new LogStorageCounters();
        var sink = new JsonlSegmentSink(
            clock,
            layout,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy(),
            counters: counters);
        try
        {
            await sink.AppendBatchAsync(
                new[] { LogStorageFixtures.Record(1) },
                CancellationToken.None);
            var openFile = Directory.GetFiles(layout.SegmentsDirectory, "*.ndjson.open").Single();
            var sealedFile = openFile[..^".open".Length];
            await File.WriteAllTextAsync(openFile, "{broken\n");
            Directory.CreateDirectory(sealedFile + ".meta.json.tmp");

            // Act
            Directory.CreateDirectory(layout.PositionsStatePath + ".tmp");
            Exception failure = await Record.ExceptionAsync(() => sink.AppendBatchAsync(
                new[] { LogStorageFixtures.Record(2) },
                CancellationToken.None).AsTask());
            if (Directory.Exists(layout.PositionsStatePath + ".tmp"))
            {
                Directory.Delete(layout.PositionsStatePath + ".tmp");
            }

            // Assert
            Assert.NotNull(failure);
            Assert.True(counters.CorruptSegments > 0);
        }
        finally
        {
            sink.Dispose();
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: true external-boundary integration test.
    [Fact]
    public async Task RecoveryHandlesAnEndOfFileBeforeTheRecordCount()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new LogStoreLayout(root);
        JsonlSegmentSink sink = NewSink(clock, layout);
        await sink.AppendBatchAsync(
            new[] { LogStorageFixtures.Record(1), LogStorageFixtures.Record(2) },
            CancellationToken.None);
        sink.Dispose();
        var openFile = Directory.GetFiles(layout.SegmentsDirectory, "*.ndjson.open").Single();
        var original = await File.ReadAllTextAsync(openFile);
        var firstLine = original.Split('\n')[0];
        LogSegmentMeta? meta = JsonlSegmentMeta.TryParse(
            await File.ReadAllTextAsync(openFile + ".meta.json"),
            Path.GetFileName(openFile));
        Assert.NotNull(meta);
        await File.WriteAllTextAsync(openFile, firstLine + new string(' ', Math.Max(0, (int)meta.Bytes - firstLine.Length)));

        // Act
        using JsonlSegmentSink reopened = NewSink(clock, layout);

        // Assert
        Assert.False(File.Exists(openFile));
    }

    // Test kind: true external-boundary integration test.
    [Fact]
    public async Task RecoveryHandlesABlankIndexedLine()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new LogStoreLayout(root);
        JsonlSegmentSink sink = NewSink(clock, layout);
        await sink.AppendBatchAsync(
            new[] { LogStorageFixtures.Record(1) },
            CancellationToken.None);
        sink.Dispose();
        var openFile = Directory.GetFiles(layout.SegmentsDirectory, "*.ndjson.open").Single();
        LogSegmentMeta? meta = JsonlSegmentMeta.TryParse(
            await File.ReadAllTextAsync(openFile + ".meta.json"),
            Path.GetFileName(openFile));
        Assert.NotNull(meta);
        await File.WriteAllTextAsync(openFile, "\n" + new string(' ', Math.Max(0, (int)meta.Bytes - 1)));

        // Act
        using JsonlSegmentSink reopened = NewSink(clock, layout);

        // Assert
        Assert.False(File.Exists(openFile));
    }

    // Test kind: true external-boundary integration test.
    [Fact]
    public async Task RecoveryHandlesAnInvalidIndexedLine()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new LogStoreLayout(root);
        JsonlSegmentSink sink = NewSink(clock, layout);
        await sink.AppendBatchAsync(
            new[] { LogStorageFixtures.Record(1) },
            CancellationToken.None);
        sink.Dispose();
        var openFile = Directory.GetFiles(layout.SegmentsDirectory, "*.ndjson.open").Single();
        await File.WriteAllTextAsync(openFile, "{broken}\n");

        // Act
        using JsonlSegmentSink reopened = NewSink(clock, layout);

        // Assert
        Assert.False(File.Exists(openFile));
    }

    // Test kind: true external-boundary integration test.
    [Fact]
    public async Task RecoveryHandlesAnUnreadableActiveSegment()
    {
        if (OperatingSystem.IsWindows())
        {
            // POSIX sharing and mode-bit semantics do not exist on Windows, so the
            // platform-neutral path and lock tests cover that host.
            return;
        }

        // Arrange
        var root = LogStorageFixtures.NewRoot();
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new LogStoreLayout(root);
        JsonlSegmentSink sink = NewSink(clock, layout);
        await sink.AppendBatchAsync(
            new[] { LogStorageFixtures.Record(1) },
            CancellationToken.None);
        sink.Dispose();
        var openFile = Directory.GetFiles(layout.SegmentsDirectory, "*.ndjson.open").Single();
        File.SetUnixFileMode(openFile, UnixFileMode.None);
        try
        {
            // Act
            using JsonlSegmentSink reopened = NewSink(clock, layout);

            // Assert
            Assert.False(File.Exists(openFile));
        }
        finally
        {
            if (File.Exists(openFile))
            {
                File.SetUnixFileMode(
                    openFile,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: true external-boundary integration test.
    [Fact]
    public async Task RetirementCountsASealFailure()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new LogStoreLayout(root);
        var counters = new LogStorageCounters();
        var sink = new JsonlSegmentSink(
            clock,
            layout,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy(),
            counters: counters);
        await sink.AppendBatchAsync(
            new[] { LogStorageFixtures.Record(1) },
            CancellationToken.None);
        sink.Dispose();
        File.Delete(layout.PositionsStatePath);
        var openFile = Directory.GetFiles(layout.SegmentsDirectory, "*.ndjson.open").Single();
        var sealedFile = openFile[..^".open".Length];
        Directory.CreateDirectory(sealedFile + ".meta.json.tmp");

        // Act
        using var reopened = new JsonlSegmentSink(
            clock,
            layout,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy(),
            counters: counters);

        // Assert
        Assert.True(counters.CorruptSegments > 0);
    }

    // Test kind: true external-boundary integration test.
    [Fact]
    public async Task SealedPairCleanupCountsAnUndeletableActiveMeta()
    {
        if (OperatingSystem.IsWindows())
        {
            // POSIX sharing and mode-bit semantics do not exist on Windows, so the
            // platform-neutral path and lock tests cover that host.
            return;
        }

        // Arrange
        var root = LogStorageFixtures.NewRoot();
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new LogStoreLayout(root);
        var counters = new LogStorageCounters();
        var sink = new JsonlSegmentSink(
            clock,
            layout,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy(),
            counters: counters);
        await sink.AppendBatchAsync(
            new[] { LogStorageFixtures.Record(1) },
            CancellationToken.None);
        sink.Dispose();
        var openFile = Directory.GetFiles(layout.SegmentsDirectory, "*.ndjson.open").Single();
        var openMeta = openFile + ".meta.json";
        var sealedFile = openFile[..^".open".Length];
        LogSegmentMeta? parsed = JsonlSegmentMeta.TryParse(await File.ReadAllTextAsync(openMeta), Path.GetFileName(openFile));
        Assert.NotNull(parsed);
        File.Move(openFile, sealedFile);
        await File.WriteAllBytesAsync(
            sealedFile + ".meta.json",
            JsonlSegmentMeta.Serialize(parsed with
            {
                File = Path.GetFileName(sealedFile),
                State = LogSegmentStates.Sealed,
                Complete = true,
            }));
        File.SetUnixFileMode(
            layout.SegmentsDirectory,
            UnixFileMode.UserRead | UnixFileMode.UserExecute);
        var fakeLayout = new FixedLayout(layout.Root);
        try
        {
            // Act
            using var reopened = new JsonlSegmentSink(
                clock,
                fakeLayout,
                LogStorageFixtures.Catalog(),
                new FleetRedactor(),
                policy: LogStorageFixtures.Policy(),
                counters: counters);

            // Assert
            Assert.True(counters.CorruptSegments > 0);
        }
        finally
        {
            File.SetUnixFileMode(
                layout.SegmentsDirectory,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    private static JsonlSegmentSink NewSink(TestClock clock, LogStoreLayout layout) => new(
        clock,
        layout,
        LogStorageFixtures.Catalog(),
        new FleetRedactor(),
        policy: LogStorageFixtures.Policy());

    private sealed class FixedLayout(string root) : ILogStoreLayout
    {
        public string Root => root;

        public string SegmentsDirectory => Path.Combine(root, "segments");

        public string PositionsStatePath => Path.Combine(root, "positions.state");

        public string LockPath => Path.Combine(root, "collector.lock");

        public string RetiredPath => Path.Combine(root, "retired");
    }

    private sealed class ThrowingRestrictLayout(string root, IOException failure)
        : ILogStoreLayout, ILogFileRestrictor
    {
        public string Root => root;

        public string SegmentsDirectory => Path.Combine(root, "segments");

        public string PositionsStatePath => Path.Combine(root, "positions.state");

        public string LockPath => Path.Combine(root, "collector.lock");

        public string RetiredPath => Path.Combine(root, "retired");

        public void RestrictFile(string path)
        {
            if (path.EndsWith(".ndjson.open", StringComparison.Ordinal))
            {
                throw failure;
            }

            new LogStoreLayout(root).RestrictFile(path);
        }
    }
}

/// <summary>Test kind: state-based constructor and invariant edge tests.</summary>
public sealed class LogStorageConstructorTests
{
    // Test kind: state-based unit test.
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void SinkRejectsNullDependencies(int nullArgument)
    {
        // Arrange
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new LogStoreLayout(LogStorageFixtures.NewRoot());
        LogCatalog catalog = LogStorageFixtures.Catalog();
        var redactor = new FleetRedactor();

        // Act
        Exception failure = Record.Exception(
            () => CreateSinkWithNullDependency(nullArgument, clock, layout, catalog, redactor));

        // Assert
        Assert.IsType<ArgumentNullException>(failure);
        LogStorageFixtures.DeleteQuietly(layout.Root);
    }

    private static JsonlSegmentSink CreateSinkWithNullDependency(
        int nullArgument,
        TestClock clock,
        LogStoreLayout layout,
        LogCatalog catalog,
        FleetRedactor redactor)
    {
        return nullArgument switch
        {
            0 => new JsonlSegmentSink(null!, layout, catalog, redactor),
            1 => new JsonlSegmentSink(clock, null!, catalog, redactor),
            2 => new JsonlSegmentSink(clock, layout, null!, redactor),
            3 => new JsonlSegmentSink(clock, layout, catalog, null!),
            _ => throw new ArgumentOutOfRangeException(nameof(nullArgument)),
        };
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void ReaderAndQueryRejectNullDependencies(int nullArgument)
    {
        // Arrange
        var layout = new LogStoreLayout(LogStorageFixtures.NewRoot());
        var leases = new LogStoreLeases();
        var reader = new FileLogSegmentReader(layout, leases);
        var store = new LogStoreDescriptor(layout.Root);
        LogCatalog catalog = LogStorageFixtures.Catalog();
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);

        // Act
        Exception failure = Record.Exception(
            () => CreateReaderOrQueryWithNullDependency(
                nullArgument,
                layout,
                leases,
                reader,
                store,
                catalog,
                clock));

        // Assert
        Assert.IsType<ArgumentNullException>(failure);
        LogStorageFixtures.DeleteQuietly(layout.Root);
    }

    private static object CreateReaderOrQueryWithNullDependency(
        int nullArgument,
        LogStoreLayout layout,
        LogStoreLeases leases,
        FileLogSegmentReader reader,
        LogStoreDescriptor store,
        LogCatalog catalog,
        TestClock clock)
    {
        return nullArgument switch
        {
            0 => new FileLogSegmentReader(null!, leases),
            1 => new FileLogSegmentReader(layout, null!),
            2 => new JsonlLogQuery(null!, reader, catalog, clock),
            3 => new JsonlLogQuery(store, null!, catalog, clock),
            4 => new JsonlLogQuery(store, reader, null!, clock),
            5 => new JsonlLogQuery(store, reader, catalog, null!),
            _ => throw new ArgumentOutOfRangeException(nameof(nullArgument)),
        };
    }

    // Test kind: state-based unit test.
    [Fact]
    public void LockDisposeIsIdempotent()
    {
        // Arrange
        var layout = new LogStoreLayout(LogStorageFixtures.NewRoot());
        layout.EnsureCreated();
        var lease = LogStoreLock.Acquire(layout);

        // Act
        lease.Dispose();
        DisposeAgain(lease);

        // Assert
        using var again = LogStoreLock.Acquire(layout);
        Assert.NotNull(again);
        LogStorageFixtures.DeleteQuietly(layout.Root);
    }

    private static void DisposeAgain(LogStoreLock disposable) => disposable.Dispose();

    // Test kind: state-based unit test.
    [Fact]
    public void MinimalMetaRecoveryHandlesNamesWithoutTwoDashes()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new LogStoreLayout(root);
        var segments = layout.SegmentsDirectory;
        var bootstrap = new JsonlSegmentSink(
            clock,
            layout,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy());
        bootstrap.Dispose();

        File.WriteAllText(Path.Combine(segments, "nodashes.ndjson"), "x");
        File.WriteAllText(Path.Combine(segments, "a-b.ndjson"), "x");

        // Act
        using var sink = new JsonlSegmentSink(
            clock,
            layout,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy());

        // Assert
        LogSegmentMeta? nodashes = JsonlSegmentMeta.TryParse(
            File.ReadAllText(Path.Combine(segments, "nodashes.ndjson.meta.json")),
            "nodashes.ndjson");
        LogSegmentMeta? oneDash = JsonlSegmentMeta.TryParse(
            File.ReadAllText(Path.Combine(segments, "a-b.ndjson.meta.json")),
            "a-b.ndjson");
        Assert.NotNull(nodashes);
        Assert.NotNull(oneDash);
        Assert.Equal("collector", nodashes.Process);
        Assert.Equal("a", oneDash.Process);
    }

    // Test kind: true external-boundary integration test.
    [Fact]
    public async Task RetirementMarkerFailureIsCounted()
    {
        if (OperatingSystem.IsWindows())
        {
            // POSIX sharing and mode-bit semantics do not exist on Windows, so the
            // platform-neutral path and lock tests cover that host.
            return;
        }

        // Arrange
        var root = LogStorageFixtures.NewRoot();
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new LogStoreLayout(root);
        var counters = new LogStorageCounters();
        var sink = new JsonlSegmentSink(
            clock,
            layout,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy(),
            counters: counters);
        await sink.AppendBatchAsync(
            new[] { LogStorageFixtures.Record(1) },
            CancellationToken.None);
        sink.Dispose();
        File.Delete(layout.PositionsStatePath);
        File.SetUnixFileMode(
            layout.Root,
            UnixFileMode.UserRead | UnixFileMode.UserExecute);
        var fakeLayout = new RootOnlyLayout(root);
        try
        {
            // Act
            using var reopened = new JsonlSegmentSink(
                clock,
                fakeLayout,
                LogStorageFixtures.Catalog(),
                new FleetRedactor(),
                policy: LogStorageFixtures.Policy(),
                counters: counters);

            // Assert
            Assert.True(reopened.IsRetired);
            Assert.True(counters.CorruptSegments > 0);
        }
        finally
        {
            File.SetUnixFileMode(
                layout.Root,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: state-based unit test. A sealed segment without a sidecar is
    // still accounted by retention and counted as corrupt.
    [Fact]
    public async Task RetentionAccountsASealedSegmentWithoutMeta()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new LogStoreLayout(root);
        var counters = new LogStorageCounters();
        var sink = new JsonlSegmentSink(
            clock,
            layout,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy(),
            counters: counters);
        await sink.AppendBatchAsync(
            new[] { LogStorageFixtures.Record(1) },
            CancellationToken.None);
        clock.Advance(TimeSpan.FromMinutes(6));
        await sink.SealStaleAsync(CancellationToken.None);
        var sealedFile = Directory.GetFiles(layout.SegmentsDirectory, "*.ndjson").Single();
        File.Delete(sealedFile + ".meta.json");
        try
        {
            // Act
            await sink.ApplyRetentionAsync(CancellationToken.None);

            // Assert
            Assert.True(counters.CorruptSegments > 0);
        }
        finally
        {
            sink.Dispose();
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    private sealed class RootOnlyLayout(string root) : ILogStoreLayout
    {
        public string Root => root;

        public string SegmentsDirectory => Path.Combine(root, "segments");

        public string PositionsStatePath => Path.Combine(root, "positions.state");

        public string LockPath => Path.Combine(root, "collector.lock");

        public string RetiredPath => Path.Combine(root, "retired");
    }
}

/// <summary>Test kind: state-based recovery of an unknown schema line.</summary>
public sealed class LogStorageUnknownSchemaTests
{
    // Test kind: true external-boundary integration test.
    [Fact]
    public async Task RecoverySealsAnActiveSegmentWithAnUnknownSchemaLine()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new LogStoreLayout(root);
        var sink = new JsonlSegmentSink(
            clock,
            layout,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy());
        await sink.AppendBatchAsync(
            new[] { LogStorageFixtures.Record(1) },
            CancellationToken.None);
        sink.Dispose();
        var openFile = Directory.GetFiles(layout.SegmentsDirectory, "*.ndjson.open").Single();
        var line = await File.ReadAllTextAsync(openFile);
        line = line.Replace("\"v\":1", "\"v\":2", StringComparison.Ordinal);
        await File.WriteAllTextAsync(openFile, line);

        // Act
        using var reopened = new JsonlSegmentSink(
            clock,
            layout,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy());

        // Assert
        Assert.False(File.Exists(openFile));
    }
}

/// <summary>Test kind: rollback and receipt-time recovery edge tests.</summary>
public sealed class LogStorageRollbackEdgeTests
{
    // Test kind: true external-boundary integration test. A restore scan that
    // cannot parse the pre-batch line seals the segment incomplete.
    [Fact]
    public async Task RestoreScanFailureSealsIncomplete()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new LogStoreLayout(root);
        var sink = new JsonlSegmentSink(
            clock,
            layout,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy());
        try
        {
            await sink.AppendBatchAsync(
                new[] { LogStorageFixtures.Record(1) },
                CancellationToken.None);
            var openFile = Directory.GetFiles(layout.SegmentsDirectory, "*.ndjson.open").Single();
            var length = new FileInfo(openFile).Length;
            await File.WriteAllTextAsync(openFile, new string(' ', (int)length));
            var obstacle = openFile + ".meta.json.tmp";
            Directory.CreateDirectory(obstacle);

            // Act
            Exception failure = await Record.ExceptionAsync(() => sink.AppendBatchAsync(
                new[] { LogStorageFixtures.Record(2) },
                CancellationToken.None).AsTask());
            Directory.Delete(obstacle);

            // Assert
            Assert.NotNull(failure);
            Assert.False(File.Exists(openFile));
        }
        finally
        {
            sink.Dispose();
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: state-based unit test. Recovery handles a record without a
    // receipt timestamp by using its event time.
    [Fact]
    public async Task RecoveryAcceptsARecordWithoutReceiptTime()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new LogStoreLayout(root);
        var sink = new JsonlSegmentSink(
            clock,
            layout,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy());
        await sink.AppendBatchAsync(
            new[] { LogStorageFixtures.Record(1) },
            CancellationToken.None);
        sink.Dispose();
        var openFile = Directory.GetFiles(layout.SegmentsDirectory, "*.ndjson.open").Single();
        var metaPath = openFile + ".meta.json";
        LogSegmentMeta? meta = JsonlSegmentMeta.TryParse(await File.ReadAllTextAsync(metaPath), Path.GetFileName(openFile));
        Assert.NotNull(meta);
        LogRecord noReceipt = LogStorageFixtures.Record(1) with { ReceiptTimestamp = null };
        var line = LogRecordJson.SerializeToString(noReceipt) + "\n";
        await File.WriteAllTextAsync(openFile, line);
        await File.WriteAllBytesAsync(
            metaPath,
            JsonlSegmentMeta.Serialize(meta with
            {
                Bytes = Encoding.UTF8.GetByteCount(line),
                FirstReceiptTimestamp = null,
                LastReceiptTimestamp = null,
            }));

        // Act
        using var reopened = new JsonlSegmentSink(
            clock,
            layout,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy());

        // Assert
        Assert.Equal(1, reopened.PublishedThrough);
    }
}

/// <summary>Test kind: state-based rotation within one batch.</summary>
public sealed class LogStorageRotationBatchTests
{
    // Test kind: state-based unit test. A segment sealed during the same batch
    // is pruned from the flush set after rotation.
    [Fact]
    public async Task RotationInsideOneBatchPrunesTheSealedSegment()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var sink = new JsonlSegmentSink(
            clock,
            new LogStoreLayout(root),
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy(maxSegmentBytes: 700));
        try
        {
            await sink.AppendBatchAsync(
                new[] { LogStorageFixtures.Record(1) },
                CancellationToken.None);

            // Act
            await sink.AppendBatchAsync(
                new[] { LogStorageFixtures.Record(2), LogStorageFixtures.Record(3) },
                CancellationToken.None);

            // Assert
            Assert.Equal(3, sink.PublishedThrough);
        }
        finally
        {
            sink.Dispose();
            LogStorageFixtures.DeleteQuietly(root);
        }
    }
}

/// <summary>Test kind: state-based unit tests for disposed and retired maintenance.</summary>
public sealed class LogStorageLifecycleTests
{
    // Test kind: state-based unit test.
    [Theory]
    [InlineData("flush")]
    [InlineData("run-once")]
    [InlineData("seal-stale")]
    [InlineData("retention")]
    public async Task MaintenanceAfterDisposeThrowsObjectDisposed(string operation)
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        var sink = new JsonlSegmentSink(
            TestClocks.Fixed(LogStorageFixtures.Start),
            new LogStoreLayout(root),
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy());
        sink.Dispose();

        // Act
        Exception failure = await Record.ExceptionAsync(
            () => InvokeMaintenanceAfterDisposeAsync(sink, operation));

        // Assert
        Assert.IsType<ObjectDisposedException>(failure);
        LogStorageFixtures.DeleteQuietly(root);
    }

    private static async Task InvokeMaintenanceAfterDisposeAsync(
        JsonlSegmentSink sink,
        string operation)
    {
        switch (operation)
        {
            case "flush":
                await sink.FlushAsync(CancellationToken.None);
                break;
            case "run-once":
                await sink.RunOnceAsync(CancellationToken.None);
                break;
            case "seal-stale":
                await sink.SealStaleAsync(CancellationToken.None);
                break;
            case "retention":
                await sink.ApplyRetentionAsync(CancellationToken.None);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(operation));
        }
    }


}



/// <summary>Test kind: owned corrupt-store session for recovery tests.</summary>
internal sealed class CorruptStoreSession : IDisposable
{
    private readonly string root;

    public CorruptStoreSession()
    {
        root = LogStorageFixtures.NewRoot();
        Clock = TestClocks.Fixed(LogStorageFixtures.Start);
        Real = new LogStoreLayout(root);
        var first = new JsonlSegmentSink(
            Clock,
            Real,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy());
        first.AppendBatchAsync(
            new[] { LogStorageFixtures.Record(1) },
            CancellationToken.None).AsTask().GetAwaiter().GetResult();
        first.Dispose();
        var mutable = new MutableSegmentsLayout(root);
        Sink = new JsonlSegmentSink(
            Clock,
            mutable,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy());
        mutable.SegmentsDirectory = Path.Combine(root, "missing-segments");
        _ = Record.Exception(() => Sink.AppendBatchAsync(
            new[] { LogStorageFixtures.Record(2) },
            CancellationToken.None).AsTask().GetAwaiter().GetResult());
    }

    public TestClock Clock { get; }

    public LogStoreLayout Real { get; }

    public JsonlSegmentSink Sink { get; }

    public void Dispose()
    {
        Sink.Dispose();
        LogStorageFixtures.DeleteQuietly(root);
    }
}

/// <summary>Test kind: owned mutable segment directory seam.</summary>
internal sealed class MutableSegmentsLayout : ILogStoreLayout
{
    public MutableSegmentsLayout(string root)
    {
        Root = root;
        SegmentsDirectory = Path.Combine(root, "segments");
    }

    public string Root { get; }

    public string SegmentsDirectory { get; set; }

    public string PositionsStatePath => Path.Combine(Root, "positions.state");

    public string LockPath => Path.Combine(Root, "collector.lock");

    public string RetiredPath => Path.Combine(Root, "retired");
}

/// <summary>Test kind: corrupt-store recovery and refusal behavior.</summary>
public sealed class LogStorageGhostSealedTests
{
    // Test kind: true external-boundary integration test.
    [Fact]
    public async Task RollbackNarrowingFailureMarksTheStoreCorrupt()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var real = new LogStoreLayout(root);
        var first = new JsonlSegmentSink(
            clock,
            real,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy());
        await first.AppendBatchAsync(
            new[] { LogStorageFixtures.Record(1) },
            CancellationToken.None);
        first.Dispose();
        var mutable = new MutableSegmentsLayout(root);
        var sink = new JsonlSegmentSink(
            clock,
            mutable,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy());
        try
        {
            mutable.SegmentsDirectory = Path.Combine(root, "missing-segments");

            // Act
            Exception failure = await Record.ExceptionAsync(() => sink.AppendBatchAsync(
                new[] { LogStorageFixtures.Record(2) },
                CancellationToken.None).AsTask());

            // Assert
            Assert.NotNull(failure);
            Assert.True(sink.IsCorrupt);
        }
        finally
        {
            sink.Dispose();
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: state-based unit test.
    [Fact]
    public async Task CorruptStoreRefusesAppends()
    {
        // Arrange
        using var session = new CorruptStoreSession();

        // Act
        Exception failure = await Record.ExceptionAsync(() => session.Sink.AppendBatchAsync(
            new[] { LogStorageFixtures.Record(3) },
            CancellationToken.None).AsTask());

        // Assert
        Assert.IsType<LogStoreCorruptException>(failure);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("seal-stale")]
    [InlineData("run-once")]
    [InlineData("retention")]
    public async Task CorruptStoreMaintenanceIsANoOp(string operation)
    {
        // Arrange
        using var session = new CorruptStoreSession();

        // Act
        Exception failure = await Record.ExceptionAsync(
            () => InvokeCorruptMaintenanceAsync(session.Sink, operation));

        // Assert
        Assert.Null(failure);
    }

    private static async Task InvokeCorruptMaintenanceAsync(
        JsonlSegmentSink sink,
        string operation)
    {
        switch (operation)
        {
            case "seal-stale":
                await sink.SealStaleAsync(CancellationToken.None);
                break;
            case "run-once":
                await sink.RunOnceAsync(CancellationToken.None);
                break;
            case "retention":
                await sink.ApplyRetentionAsync(CancellationToken.None);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(operation));
        }
    }

    // Test kind: true external-boundary integration test.
    [Fact]
    public void CorruptStoreReopenRecoversTheCommittedPrefix()
    {
        // Arrange
        using var session = new CorruptStoreSession();
        session.Sink.Dispose();

        // Act
        using var reopened = new JsonlSegmentSink(
            session.Clock,
            session.Real,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy());

        // Assert
        Assert.False(reopened.IsCorrupt);
    }
}

/// <summary>Test kind: ghost sealed narrowing and cursor resource tests.</summary>
public sealed class LogStorageGhostOnlyTests
{
    // Test kind: true external-boundary integration test.
    [Fact]
    public async Task FailedBatchDeletesAGhostOnlySealedSegment()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new LogStoreLayout(root);
        var recordBytes = LogRecordJson.Serialize(
            LogStorageFixtures.Record(1) with { ReceiptTimestamp = LogStorageFixtures.Start }).Length + 1;
        var sink = new JsonlSegmentSink(
            clock,
            layout,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy(maxSegmentBytes: (recordBytes * 2) + 10));
        try
        {
            var obstacle = layout.PositionsStatePath + ".tmp";
            Directory.CreateDirectory(obstacle);
            Exception failure = await Record.ExceptionAsync(() => sink.AppendBatchAsync(
                new[]
                {
                    LogStorageFixtures.Record(1),
                    LogStorageFixtures.Record(2),
                    LogStorageFixtures.Record(3),
                },
                CancellationToken.None).AsTask());
            Directory.Delete(obstacle);

            // Act
            await sink.AppendBatchAsync(
                new[]
                {
                    LogStorageFixtures.Record(1),
                    LogStorageFixtures.Record(2),
                    LogStorageFixtures.Record(3),
                },
                CancellationToken.None);
            var reader = new FileLogSegmentReader(layout, new LogStoreLeases());
            var query = new JsonlLogQuery(
                new LogStoreDescriptor(root),
                reader,
                LogStorageFixtures.Catalog(),
                clock);
            LogPage page = query.ReadPage(new LogFilter(), null, 10);

            // Assert
            Assert.NotNull(failure);
            Assert.Equal([1L, 2, 3], page.Records.Select(record => record.Sequence));
        }
        finally
        {
            sink.Dispose();
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: state-based unit test.
    [Fact]
    public void CursorFailureDisposesAllOpenStreams()
    {
        // Arrange
        var reader = new FakeLogSegmentReader
        {
            State = new LogPositionState(3, 0, "0123456789abcdef0123456789abcdef", Retired: false),
        };
        (LogSegmentInfo Info, LogSegmentMeta Meta, byte[] Bytes) first = FakeSegment(
            "first.ndjson",
            [
                (1, LogStorageFixtures.Record(1)),
                (2, LogStorageFixtures.Record(2)),
                (3, LogStorageFixtures.Record(3)),
            ]);
        (LogSegmentInfo Info, LogSegmentMeta Meta, byte[] Bytes) second = FakeSegment(
            "second.ndjson",
            [
                (1, LogStorageFixtures.Record(1)),
                (2, LogStorageFixtures.Record(2)),
                (3, LogStorageFixtures.Record(3)),
            ]);
        using var firstStream = new DisposingMemoryStream(first.Bytes);
        using var secondStream = new ThrowingStream();
        reader.Segments.Add(first.Info);
        reader.Segments.Add(second.Info);
        reader.Metas[first.Info.FileName] = first.Meta;
        reader.Metas[second.Info.FileName] = second.Meta;
        reader.OpenFactory = info => info.FileName == "first.ndjson" ? firstStream : secondStream;

        // Act
        LogPage page = Query(reader).ReadPage(new LogFilter(), new LogCursor(2), 10);

        // Assert
        Assert.Equal(LogPageStatus.Unavailable, page.Status);
        Assert.True(firstStream.Disposed);
        Assert.True(secondStream.Disposed);
    }

    private static JsonlLogQuery Query(FakeLogSegmentReader reader) => new(
        new LogStoreDescriptor("fake"),
        reader,
        LogStorageFixtures.Catalog(),
        TestClocks.Fixed(LogStorageFixtures.Start));

    private static (LogSegmentInfo Info, LogSegmentMeta Meta, byte[] Bytes) FakeSegment(
        string fileName,
        IReadOnlyList<(long Position, LogRecord Record)> entries)
    {
        var bytes = new MemoryStream();
        foreach ((long Position, LogRecord Record) entry in entries)
        {
            var line = Encoding.UTF8.GetBytes(LogRecordJson.SerializeToString(entry.Record) + "\n");
            bytes.Write(line);
        }

        LogPositionRun[] runs = entries.Select(entry => new LogPositionRun(entry.Position, 1)).ToArray();
        var meta = new LogSegmentMeta(
            LogLimits.SchemaVersion,
            "engine",
            entries[0].Record.Instance,
            LogSegmentStates.Sealed,
            Complete: true,
            fileName,
            bytes.Length,
            entries.Count,
            runs,
            entries[0].Record.Sequence,
            entries[^1].Record.Sequence,
            entries[0].Record.Timestamp,
            entries[^1].Record.Timestamp,
            entries[0].Record.Timestamp,
            entries[^1].Record.Timestamp,
            entries[0].Position,
            entries[^1].Position,
            Enum.GetValues<LogLevel>().ToDictionary(
                level => level,
                level => (long)entries.Count(entry => entry.Record.Level == level)),
            entries.Select(entry => entry.Record.Subsystem).Distinct().ToArray(),
            JsonlSegmentPlanner.BuildBloom(entries.Select(entry => entry.Record.CorrelationId)),
            Sha256: null,
            PruningIntact: true);
        return (new LogSegmentInfo(fileName, Sealed: true), meta, bytes.ToArray());
    }

    private sealed class DisposingMemoryStream(byte[] bytes) : MemoryStream(bytes)
    {
        public bool Disposed { get; private set; }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }

    private sealed class ThrowingStream : Stream
    {
        public bool Disposed { get; private set; }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new IOException("synthetic read failure");

        public override int Read(Span<byte> buffer) =>
            throw new IOException("synthetic read failure");

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void SetLength(long value) =>
            throw new NotSupportedException("the log segment read view is read-only");

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException("the log segment read view is read-only");

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }
}

/// <summary>Test kind: ghost sealed prefix and committed-sequence edges.</summary>
public sealed class LogStorageGhostPrefixTests
{
    // Test kind: state-based unit test.
    [Fact]
    public void UnknownInstanceHasNoCommittedSequence()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        var sink = new JsonlSegmentSink(
            TestClocks.Fixed(LogStorageFixtures.Start),
            new LogStoreLayout(root),
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy());
        try
        {
            // Act
            var sequence = sink.CommittedSequence("ffffffffffffffffffffffffffffffff");

            // Assert
            Assert.Equal(0, sequence);
        }
        finally
        {
            sink.Dispose();
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: true external-boundary integration test.
    [Fact]
    public async Task GhostSealedWithACorruptPrefixIsMarkedIncomplete()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new LogStoreLayout(root);
        var sink = new JsonlSegmentSink(
            clock,
            layout,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy());
        await sink.AppendBatchAsync(
            new[] { LogStorageFixtures.Record(1), LogStorageFixtures.Record(2) },
            CancellationToken.None);
        clock.Advance(TimeSpan.FromMinutes(6));
        await sink.SealStaleAsync(CancellationToken.None);
        sink.Dispose();
        var sealedFile = Directory.GetFiles(layout.SegmentsDirectory, "*.ndjson").Single();
        await File.WriteAllTextAsync(sealedFile, "{broken\n");
        var state = await File.ReadAllTextAsync(layout.PositionsStatePath);
        await File.WriteAllTextAsync(
            layout.PositionsStatePath,
            state.Replace("\"published_through\":2", "\"published_through\":1", StringComparison.Ordinal));

        // Act
        using var reopened = new JsonlSegmentSink(
            clock,
            layout,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy());
        LogSegmentMeta? meta = JsonlSegmentMeta.TryParse(
            await File.ReadAllTextAsync(sealedFile + ".meta.json"),
            Path.GetFileName(sealedFile));
        var reader = new FileLogSegmentReader(layout, new LogStoreLeases());
        var query = new JsonlLogQuery(
            new LogStoreDescriptor(root),
            reader,
            LogStorageFixtures.Catalog(),
            clock);
        LogPage page = query.ReadPage(new LogFilter(), null, 10);

        // Assert
        Assert.NotNull(meta);
        Assert.False(meta.Complete);
        Assert.Empty(page.Records);
    }
}

/// <summary>Test kind: constructor failure and orphan sweep boundaries.</summary>
public sealed class LogStorageConstructionFailureTests
{
    // Test kind: true external-boundary integration test.
    [Fact]
    public void ConstructorFailureReleasesTheWriterLock()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        var layout = new LogStoreLayout(root);
        var blocker = layout.SegmentsDirectory;
        File.WriteAllText(blocker, "not a directory");

        // Act
        Exception failure = Record.Exception(() => new JsonlSegmentSink(
            TestClocks.Fixed(LogStorageFixtures.Start),
            layout,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy()));
        File.Delete(blocker);

        // Assert
        Assert.NotNull(failure);
        using var reopened = new JsonlSegmentSink(
            TestClocks.Fixed(LogStorageFixtures.Start),
            layout,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy());
        LogStorageFixtures.DeleteQuietly(root);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void LockAcquisitionSupportsANonConcreteLayout()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        var layout = new FixedLayout(root);
        try
        {
            // Act
            using var lease = LogStoreLock.Acquire(layout);

            // Assert
            Assert.Equal(layout.LockPath, lease.LockPath);
        }
        finally
        {
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ConstructorUsesTheDefaultPolicyWhenNoneIsProvided()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        var layout = new LogStoreLayout(root);

        // Act
        using var sink = new JsonlSegmentSink(
            TestClocks.Fixed(LogStorageFixtures.Start),
            layout,
            LogStorageFixtures.Catalog(),
            new FleetRedactor());

        // Assert
        Assert.Equal(0, sink.PublishedThrough);
        LogStorageFixtures.DeleteQuietly(root);
    }

    // Test kind: true external-boundary integration test.
    [Fact]
    public async Task ConstructionFailureAfterOpeningActiveReleasesResources()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new LogStoreLayout(root);
        var sink = new JsonlSegmentSink(
            clock,
            layout,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy());
        await sink.AppendBatchAsync(
            new[] { LogStorageFixtures.Record(1) },
            CancellationToken.None);
        sink.Dispose();
        var openFile = Directory.GetFiles(layout.SegmentsDirectory, "*.ndjson.open").Single();
        LogSegmentMeta? openMeta = JsonlSegmentMeta.TryParse(
            await File.ReadAllTextAsync(openFile + ".meta.json"),
            Path.GetFileName(openFile));
        Assert.NotNull(openMeta);
        LogSegmentMeta ghostMeta = openMeta with
        {
            File = "ghost.ndjson",
            State = LogSegmentStates.Sealed,
            Complete = true,
            Records = 2,
            PositionRuns = [new LogPositionRun(1, 2)],
            LastSequence = 2,
            LastPosition = 2,
        };
        await File.WriteAllTextAsync(
            Path.Combine(layout.SegmentsDirectory, "ghost.ndjson.meta.json"),
            Encoding.UTF8.GetString(JsonlSegmentMeta.Serialize(ghostMeta)));
        await File.WriteAllTextAsync(Path.Combine(layout.SegmentsDirectory, "ghost.ndjson"), "{broken\n");
        var obstacle = Path.Combine(layout.SegmentsDirectory, "ghost.ndjson.meta.json.tmp");
        Directory.CreateDirectory(obstacle);

        // Act
        Exception failure = Record.Exception(() => new JsonlSegmentSink(
            clock,
            layout,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy()));

        // Assert
        Assert.NotNull(failure);
        Directory.Delete(obstacle);
        using var reopened = new JsonlSegmentSink(
            clock,
            layout,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy());
        LogStorageFixtures.DeleteQuietly(root);
    }

    // Test kind: true external-boundary integration test.
    [Fact]
    public async Task OrphanSealedMetadataIsSweptOnReopen()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new LogStoreLayout(root);
        var sink = new JsonlSegmentSink(
            clock,
            layout,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy());
        await sink.AppendBatchAsync(
            new[] { LogStorageFixtures.Record(1) },
            CancellationToken.None);
        sink.Dispose();
        var orphan = Path.Combine(layout.SegmentsDirectory, "orphan.ndjson.meta.json");
        await File.WriteAllTextAsync(orphan, "not-json");
        var orphanTemp = Path.Combine(layout.SegmentsDirectory, "orphan.ndjson.meta.json.tmp");
        await File.WriteAllTextAsync(orphanTemp, "not-json");

        // Act
        using var reopened = new JsonlSegmentSink(
            clock,
            layout,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy());

        // Assert
        Assert.False(File.Exists(orphan));
        Assert.False(File.Exists(orphanTemp));
    }

    private sealed class FixedLayout(string root) : ILogStoreLayout
    {
        public string Root => root;

        public string SegmentsDirectory => Path.Combine(root, "segments");

        public string PositionsStatePath => Path.Combine(root, "positions.state");

        public string LockPath => Path.Combine(root, "collector.lock");

        public string RetiredPath => Path.Combine(root, "retired");
    }
}

/// <summary>Test kind: lock ordering and epoch validation.</summary>
public sealed class LogStorageLockOrderTests
{
    // Test kind: state-based unit test.
    [Fact]
    public void WriterLockIsAcquiredBeforePreparingDirectories()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        var layout = new LogStoreLayout(root);
        using var lease = LogStoreLock.Acquire(layout);

        // Act
        Exception busy = Record.Exception(() => new JsonlSegmentSink(
            TestClocks.Fixed(LogStorageFixtures.Start),
            layout,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy()));

        // Assert
        Assert.IsType<LogStoreBusyException>(busy);
        Assert.False(Directory.Exists(layout.SegmentsDirectory));
        LogStorageFixtures.DeleteQuietly(root);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("0123456789abcdef0123456789abcdef", true)]
    [InlineData("0123456789ABCDEF0123456789abcdef", false)]
    [InlineData("0123456789abcdef0123456789abcde", false)]
    [InlineData("0123456789abcdef0123456789abcdeg", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void StoreEpochValidationRequiresThirtyTwoLowercaseHexCharacters(
        string? epoch,
        bool expected)
    {
        // Act
        var valid = LogPositionState.IsValidEpoch(epoch);

        // Assert
        Assert.Equal(expected, valid);
    }
}

/// <summary>Test kind: rotation-inside-batch sealed ghost narrowing.</summary>
public sealed class LogStorageSealedGhostRetryTests
{
    // Test kind: true external-boundary integration test.
    [Fact]
    public async Task FailedBatchNarrowsASealedSegmentBeforeRetry()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new LogStoreLayout(root);
        var recordBytes = LogRecordJson.Serialize(
            LogStorageFixtures.Record(1) with { ReceiptTimestamp = LogStorageFixtures.Start }).Length + 1;
        var sink = new JsonlSegmentSink(
            clock,
            layout,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy(maxSegmentBytes: (recordBytes * 2) + 10));
        try
        {
            await sink.AppendBatchAsync(
                new[] { LogStorageFixtures.Record(1) },
                CancellationToken.None);
            var obstacle = layout.PositionsStatePath + ".tmp";
            Directory.CreateDirectory(obstacle);
            Exception failure = await Record.ExceptionAsync(() => sink.AppendBatchAsync(
                new[]
                {
                    LogStorageFixtures.Record(2),
                    LogStorageFixtures.Record(3),
                },
                CancellationToken.None).AsTask());
            Directory.Delete(obstacle);

            // Act
            await sink.AppendBatchAsync(
                new[]
                {
                    LogStorageFixtures.Record(2),
                    LogStorageFixtures.Record(3),
                },
                CancellationToken.None);
            var reader = new FileLogSegmentReader(layout, new LogStoreLeases());
            var query = new JsonlLogQuery(
                new LogStoreDescriptor(root),
                reader,
                LogStorageFixtures.Catalog(),
                clock);
            LogPage page = query.ReadPage(new LogFilter(), null, 10);

            // Assert
            Assert.NotNull(failure);
            Assert.Equal([1L, 2, 3], page.Records.Select(record => record.Sequence));
        }
        finally
        {
            sink.Dispose();
            LogStorageFixtures.DeleteQuietly(root);
        }
    }
}


/// <summary>Test kind: bounded dedupe high-water after retention.</summary>
public sealed class LogStorageDedupeBoundTests
{
    // Test kind: state-based unit test. Budget pressure retention deletes an
    // old sealed instance while admitting a new batch; the provisional dedupe
    // copy must not restore the pruned instance's high-water after commit.
    [Fact]
    public async Task PressureRetentionDoesNotRestoreAProvisionalHighWater()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new LogStoreLayout(root);
        var first = new JsonlSegmentSink(
            clock,
            layout,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy());
        JsonlSegmentSink? sink = null;
        try
        {
            try
            {
                await first.AppendBatchAsync(
                    new[] { LogStorageFixtures.Record(1) },
                    CancellationToken.None);
                clock.Advance(TimeSpan.FromMinutes(6));
                await first.SealStaleAsync(CancellationToken.None);
            }
            finally
            {
                first.Dispose();
            }

            clock.Advance(TimeSpan.FromHours(2));
            var accounted = Directory.GetFiles(layout.SegmentsDirectory)
                .Sum(path => new FileInfo(path).Length);
            if (File.Exists(layout.PositionsStatePath))
            {
                accounted += new FileInfo(layout.PositionsStatePath).Length;
            }

            LogRecord incomingRecord = LogStorageFixtures.Record(
                2,
                instance: LogStorageFixtures.InstanceB);
            var incoming = LogRecordJson.Serialize(
                incomingRecord with { ReceiptTimestamp = clock.UtcNow }).Length + 1;
            sink = new JsonlSegmentSink(
                clock,
                layout,
                LogStorageFixtures.Catalog(),
                new FleetRedactor(),
                policy: LogStorageFixtures.Policy(maxAccountedBytes: accounted + incoming - 1));

            // Act
            await sink.AppendBatchAsync(
                new[] { incomingRecord },
                CancellationToken.None);

            // Assert
            Assert.Equal(0, sink.CommittedSequence(LogStorageFixtures.InstanceA));
            Assert.Equal(2, sink.CommittedSequence(LogStorageFixtures.InstanceB));
            Assert.Equal(2, sink.PublishedThrough);
        }
        finally
        {
            sink?.Dispose();
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: state-based unit test.
    [Fact]
    public async Task RetentionRemovesTheDedupeHighWaterForDeletedInstances()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var sink = new JsonlSegmentSink(
            clock,
            new LogStoreLayout(root),
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy());
        try
        {
            await sink.AppendBatchAsync(
                new[] { LogStorageFixtures.Record(1) },
                CancellationToken.None);
            clock.Advance(TimeSpan.FromMinutes(6));
            await sink.SealStaleAsync(CancellationToken.None);
            clock.Advance(TimeSpan.FromHours(2));

            // Act
            await sink.ApplyRetentionAsync(CancellationToken.None);

            // Assert
            Assert.Equal(0, sink.CommittedSequence(LogStorageFixtures.InstanceA));
        }
        finally
        {
            sink.Dispose();
            LogStorageFixtures.DeleteQuietly(root);
        }
    }
}
