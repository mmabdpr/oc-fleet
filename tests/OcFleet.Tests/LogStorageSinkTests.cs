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
    public async Task FlushRunOnceAndDisposeCoverTheMaintenanceSurface()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        var clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var sink = Sink(clock, root);
        try
        {
            await sink.AppendBatchAsync(
                new[] { LogStorageFixtures.Record(1) },
                CancellationToken.None);
            clock.Advance(TimeSpan.FromMinutes(6));

            // Act
            await sink.FlushAsync(CancellationToken.None);
            await sink.RunOnceAsync(CancellationToken.None);
            sink.Dispose();
            sink.Dispose();

            // Assert
            Assert.Equal(1, sink.PublishedThrough);
            Assert.False(sink.IsCorrupt);
            Assert.False(sink.IsRetired);
            Assert.Equal(0, sink.ActiveIdentityCount);
        }
        finally
        {
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: state-based unit test.
    [Fact]
    public async Task EmptyBatchIsANoOpAndAppendAfterDisposeThrows()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        var sink = Sink(TestClocks.Fixed(LogStorageFixtures.Start), root);
        try
        {
            // Act
            await sink.AppendBatchAsync(ReadOnlyMemory<LogRecord>.Empty, CancellationToken.None);
            sink.Dispose();
            var failure = await Record.ExceptionAsync(() => sink.AppendBatchAsync(
                new[] { LogStorageFixtures.Record(1) },
                CancellationToken.None).AsTask());

            // Assert
            Assert.Equal(0, sink.PublishedThrough);
            Assert.IsType<ObjectDisposedException>(failure);
        }
        finally
        {
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: state-based unit test.
    [Fact]
    public async Task CancelledMaintenanceAndAppendRespectTheToken()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        var sink = Sink(TestClocks.Fixed(LogStorageFixtures.Start), root);
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        try
        {
            // Act / Assert
            await Assert.ThrowsAsync<OperationCanceledException>(
                () => sink.AppendBatchAsync(
                    new[] { LogStorageFixtures.Record(1) },
                    canceled.Token).AsTask());
            await Assert.ThrowsAsync<OperationCanceledException>(
                () => sink.FlushAsync(canceled.Token).AsTask());
            await Assert.ThrowsAsync<OperationCanceledException>(
                () => sink.RunOnceAsync(canceled.Token).AsTask());
            await Assert.ThrowsAsync<OperationCanceledException>(
                () => sink.SealStaleAsync(canceled.Token).AsTask());
            await Assert.ThrowsAsync<OperationCanceledException>(
                () => sink.ApplyRetentionAsync(canceled.Token).AsTask());
        }
        finally
        {
            sink.Dispose();
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: state-based unit test.
    [Fact]
    public async Task RetiredStoreRefusesAppendsAndSkipsMaintenance()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        var clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new LogStoreLayout(root);
        var first = Sink(clock, root);
        await first.AppendBatchAsync(
            new[] { LogStorageFixtures.Record(1) },
            CancellationToken.None);
        first.Dispose();
        File.Delete(layout.PositionsStatePath);
        var retired = Sink(clock, root);
        try
        {
            // Act
            var failure = await Record.ExceptionAsync(() => retired.AppendBatchAsync(
                new[] { LogStorageFixtures.Record(2) },
                CancellationToken.None).AsTask());
            await retired.SealStaleAsync(CancellationToken.None);
            await retired.ApplyRetentionAsync(CancellationToken.None);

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

    // Test kind: state-based unit test. Invalid, redaction-changed,
    // redaction-failing, oversized, and duplicate records are counted drops.
    [Fact]
    public async Task InvalidRecordsAreCountedAndNeverPersisted()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        var counters = new LogStorageCounters();
        var catalog = OversizeCatalog();
        var clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var sink = new JsonlSegmentSink(
            clock,
            new LogStoreLayout(root),
            catalog,
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy(),
            counters: counters);
        var changedRoot = LogStorageFixtures.NewRoot();
        var changed = new JsonlSegmentSink(
            clock,
            new LogStoreLayout(changedRoot),
            catalog,
            new ChangedRedactor(),
            policy: LogStorageFixtures.Policy(),
            counters: counters);
        var throwingRoot = LogStorageFixtures.NewRoot();
        var throwing = new JsonlSegmentSink(
            clock,
            new LogStoreLayout(throwingRoot),
            catalog,
            new ThrowingRedactor(),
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
            await changed.AppendBatchAsync(
                new[] { LogStorageFixtures.Record(1, @event: "logging.test") },
                CancellationToken.None);
            await throwing.AppendBatchAsync(
                new[] { LogStorageFixtures.Record(4, @event: "logging.test") },
                CancellationToken.None);

            // Assert
            Assert.Equal(1, sink.PublishedThrough);
            Assert.Equal(0, changed.PublishedThrough);
            Assert.Equal(0, throwing.PublishedThrough);
            Assert.True(
                counters.Revalidated >= 3,
                $"revalidated={counters.Revalidated}, duplicate={counters.Duplicate}");
            Assert.True(counters.Duplicate >= 1);
        }
        finally
        {
            sink.Dispose();
            changed.Dispose();
            throwing.Dispose();
            LogStorageFixtures.DeleteQuietly(root);
            LogStorageFixtures.DeleteQuietly(changedRoot);
            LogStorageFixtures.DeleteQuietly(throwingRoot);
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
            var failure = await Record.ExceptionAsync(() => sink.AppendBatchAsync(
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
        var policy = LogStorageFixtures.Policy() with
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
            var failure = await Record.ExceptionAsync(() => sink.AppendBatchAsync(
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
        var clock = TestClocks.Fixed(LogStorageFixtures.Start);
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
        var clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new LogStoreLayout(root);
        var sink = Sink(clock, root);
        try
        {
            await sink.AppendBatchAsync(
                new[] { LogStorageFixtures.Record(1) },
                CancellationToken.None);
            var obstacle = layout.PositionsStatePath + ".tmp";
            Directory.CreateDirectory(obstacle);
            var failure = await Record.ExceptionAsync(() => sink.AppendBatchAsync(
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
        var clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new LogStoreLayout(root);
        var first = Sink(clock, root);
        await first.AppendBatchAsync(
            new[] { LogStorageFixtures.Record(1) },
            CancellationToken.None);
        first.Dispose();
        var openFile = Directory.GetFiles(layout.SegmentsDirectory, "*.ndjson.open").Single();
        File.WriteAllText(openFile + ".meta.json", "not-json");

        // Act
        using var reopened = Sink(clock, root);

        // Assert
        Assert.False(File.Exists(openFile));
        var sealedFile = openFile[..^".open".Length];
        Assert.True(File.Exists(sealedFile));
        var meta = JsonlSegmentMeta.TryParse(
            File.ReadAllText(sealedFile + ".meta.json"),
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
        var clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new LogStoreLayout(root);
        var first = Sink(clock, root);
        await first.AppendBatchAsync(
            new[] { LogStorageFixtures.Record(1), LogStorageFixtures.Record(2) },
            CancellationToken.None);
        first.Dispose();
        var openFile = Directory.GetFiles(layout.SegmentsDirectory, "*.ndjson.open").Single();
        using (var stream = new FileStream(openFile, FileMode.Open, FileAccess.Write, FileShare.Read))
        {
            stream.SetLength(3);
        }

        // Act
        using var reopened = Sink(clock, root);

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
        var clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new LogStoreLayout(root);
        var first = Sink(clock, root);
        await first.AppendBatchAsync(
            new[] { LogStorageFixtures.Record(1) },
            CancellationToken.None);
        first.Dispose();
        var openFile = Directory.GetFiles(layout.SegmentsDirectory, "*.ndjson.open").Single();
        var sealedFile = openFile[..^".open".Length];
        File.Move(openFile, sealedFile);
        File.Delete(openFile + ".meta.json");

        // Act
        using var reopened = Sink(clock, root);
        var meta = JsonlSegmentMeta.TryParse(
            File.ReadAllText(sealedFile + ".meta.json"),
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
        var clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new LogStoreLayout(root);
        var sink = Sink(clock, root);
        await sink.AppendBatchAsync(
            new[] { LogStorageFixtures.Record(1) },
            CancellationToken.None);
        clock.Advance(TimeSpan.FromMinutes(6));
        await sink.SealStaleAsync(CancellationToken.None);
        sink.Dispose();
        var sealedFile = Directory.GetFiles(layout.SegmentsDirectory, "*.ndjson").Single();
        var meta = JsonlSegmentMeta.TryParse(
            File.ReadAllText(sealedFile + ".meta.json"),
            Path.GetFileName(sealedFile));
        Assert.NotNull(meta);
        using (var stream = new FileStream(sealedFile, FileMode.Append, FileAccess.Write, FileShare.Read))
        {
            stream.Write("tail"u8);
        }

        // Act
        using var reopened = Sink(clock, root);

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
        var clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new LogStoreLayout(root);
        var sink = Sink(clock, root);
        await sink.AppendBatchAsync(
            new[] { LogStorageFixtures.Record(1) },
            CancellationToken.None);
        sink.Dispose();
        var openFile = Directory.GetFiles(layout.SegmentsDirectory, "*.ndjson.open").Single();
        var openMeta = openFile + ".meta.json";
        var sealedFile = openFile[..^".open".Length];
        var sealedMeta = sealedFile + ".meta.json";
        var parsed = JsonlSegmentMeta.TryParse(File.ReadAllText(openMeta), Path.GetFileName(openFile));
        Assert.NotNull(parsed);
        File.Move(openFile, sealedFile);
        File.WriteAllBytes(
            sealedMeta,
            JsonlSegmentMeta.Serialize(parsed with
            {
                File = Path.GetFileName(sealedFile),
                State = LogSegmentStates.Sealed,
                Complete = true,
            }));

        // Act
        using var reopened = Sink(clock, root);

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
        var clock = TestClocks.Fixed(LogStorageFixtures.Start);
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
        File.WriteAllText(sealedFile + ".meta.json", "broken");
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
        var clock = TestClocks.Fixed(LogStorageFixtures.Start);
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
        using var pin = leases.AcquireShared(Path.GetFileName(sealedFile));
        try
        {
            // Act
            var failure = await Record.ExceptionAsync(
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
        var clock = TestClocks.Fixed(LogStorageFixtures.Start);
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
            var failure = await Record.ExceptionAsync(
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
        var clock = TestClocks.Fixed(LogStorageFixtures.Start);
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
            var failure = await Record.ExceptionAsync(
                () => sink.SealStaleAsync(CancellationToken.None).AsTask());

            // Assert
            var files = Directory.GetFiles(layout.SegmentsDirectory);
            Assert.True(files.Any(path => path.EndsWith(".ndjson", StringComparison.Ordinal)),
                $"failure={failure}; files={string.Join(",", files.Select(Path.GetFileName))}; accesses={layout.SegmentsAccesses}");
            var sealedFile = files.Single(path => path.EndsWith(".ndjson", StringComparison.Ordinal));
            var meta = JsonlSegmentMeta.TryParse(
                File.ReadAllText(sealedFile + ".meta.json"),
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
        var clock = TestClocks.Fixed(LogStorageFixtures.Start);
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
        var clock = TestClocks.Fixed(LogStorageFixtures.Start);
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
            var meta = JsonlSegmentMeta.TryParse(File.ReadAllText(metaPath), Path.GetFileName(openFile));
            Assert.NotNull(meta);
            File.WriteAllBytes(
                metaPath,
                JsonlSegmentMeta.Serialize(meta with { Bytes = 999_999 }));
            var obstacle = metaPath + ".tmp";
            Directory.CreateDirectory(obstacle);

            // Act
            var failure = await Record.ExceptionAsync(() => sink.AppendBatchAsync(
                new[] { LogStorageFixtures.Record(2) },
                CancellationToken.None).AsTask());
            Directory.Delete(obstacle);

            // Assert
            Assert.NotNull(failure);
            Assert.False(File.Exists(openFile));
            var sealedFile = openFile[..^".open".Length];
            var sealedMeta = JsonlSegmentMeta.TryParse(
                File.ReadAllText(sealedFile + ".meta.json"),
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
        var clock = TestClocks.Fixed(LogStorageFixtures.Start);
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
        var lines = File.ReadAllLines(openFile);
        File.WriteAllLines(openFile, [lines[0], "{broken"]);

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
        var clock = TestClocks.Fixed(LogStorageFixtures.Start);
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
        var meta = JsonlSegmentMeta.TryParse(
            File.ReadAllText(openFile + ".meta.json"),
            Path.GetFileName(openFile));
        Assert.NotNull(meta);
        var lines = File.ReadAllLines(openFile);
        File.WriteAllLines(openFile, [lines[0]]);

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

    private sealed class MutableLayout : ILogStoreLayout
    {
        private readonly string root;
        private readonly string segments;
        private readonly string state;
        private readonly string lockPath;
        private readonly string retired;
        private string currentRoot;
        private int segmentsAccesses;

        public MutableLayout(string root, int failAtSegmentsAccess = 0)
        {
            this.root = root;
            currentRoot = root;
            segments = Path.Combine(root, "segments");
            state = Path.Combine(root, "positions.state");
            lockPath = Path.Combine(root, "collector.lock");
            retired = Path.Combine(root, "retired");
            FailAtSegmentsAccess = failAtSegmentsAccess;
        }

        public string Root
        {
            get => currentRoot;
            set => currentRoot = value;
        }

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
                if (FailAtSegmentsAccess > 0 && segmentsAccesses == FailAtSegmentsAccess)
                {
                    return Path.Combine(root, "missing-segments");
                }

                return segments;
            }
        }

        public string PositionsStatePath => state;

        public string LockPath => lockPath;

        public string RetiredPath => retired;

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
        var clock = TestClocks.Fixed(LogStorageFixtures.Start);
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
        File.WriteAllText(layout.PositionsStatePath, stateJson);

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
        var clock = TestClocks.Fixed(LogStorageFixtures.Start);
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
        var clock = TestClocks.Fixed(LogStorageFixtures.Start);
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
        var clock = TestClocks.Fixed(LogStorageFixtures.Start);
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
        var state = File.ReadAllText(layout.PositionsStatePath);
        File.WriteAllText(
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
        var clock = TestClocks.Fixed(LogStorageFixtures.Start);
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
        File.WriteAllText(openFile, "\n");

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
        var clock = TestClocks.Fixed(LogStorageFixtures.Start);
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
        var meta = JsonlSegmentMeta.TryParse(File.ReadAllText(metaPath), Path.GetFileName(openFile));
        Assert.NotNull(meta);
        File.WriteAllBytes(metaPath, JsonlSegmentMeta.Serialize(meta with { Bytes = 1 }));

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
            // POSIX sharing and mode-bit semantics do not exist on Windows;
            // the platform-neutral path and lock tests cover that host.
            return;
        }

        // Arrange
        var root = LogStorageFixtures.NewRoot();
        var clock = TestClocks.Fixed(LogStorageFixtures.Start);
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
        var clock = TestClocks.Fixed(LogStorageFixtures.Start);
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
            File.WriteAllText(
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
            // POSIX sharing and mode-bit semantics do not exist on Windows;
            // the platform-neutral path and lock tests cover that host.
            return;
        }

        // Arrange
        var root = LogStorageFixtures.NewRoot();
        var clock = TestClocks.Fixed(LogStorageFixtures.Start);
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
        var clock = TestClocks.Fixed(LogStorageFixtures.Start);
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
        var clock = TestClocks.Fixed(LogStorageFixtures.Start);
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
            var failure = await Record.ExceptionAsync(
                () => sink.SealStaleAsync(CancellationToken.None).AsTask());

            // Assert
            Assert.NotNull(failure);
            Assert.False(File.Exists(sealedFile + ".meta.json.tmp"));
            Assert.True(File.Exists(openFile));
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
        var clock = TestClocks.Fixed(LogStorageFixtures.Start);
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
            File.WriteAllText(openFile, "{broken\n");
            Directory.CreateDirectory(sealedFile + ".meta.json.tmp");

            // Act
            Directory.CreateDirectory(layout.PositionsStatePath + ".tmp");
            var failure = await Record.ExceptionAsync(() => sink.AppendBatchAsync(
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
        var clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new LogStoreLayout(root);
        var sink = NewSink(clock, layout);
        await sink.AppendBatchAsync(
            new[] { LogStorageFixtures.Record(1), LogStorageFixtures.Record(2) },
            CancellationToken.None);
        sink.Dispose();
        var openFile = Directory.GetFiles(layout.SegmentsDirectory, "*.ndjson.open").Single();
        var original = File.ReadAllText(openFile);
        var firstLine = original.Split('\n')[0];
        var meta = JsonlSegmentMeta.TryParse(
            File.ReadAllText(openFile + ".meta.json"),
            Path.GetFileName(openFile));
        Assert.NotNull(meta);
        File.WriteAllText(openFile, firstLine + new string(' ', Math.Max(0, (int)meta.Bytes - firstLine.Length)));

        // Act
        using var reopened = NewSink(clock, layout);

        // Assert
        Assert.False(File.Exists(openFile));
    }

    // Test kind: true external-boundary integration test.
    [Fact]
    public async Task RecoveryHandlesABlankIndexedLine()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        var clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new LogStoreLayout(root);
        var sink = NewSink(clock, layout);
        await sink.AppendBatchAsync(
            new[] { LogStorageFixtures.Record(1) },
            CancellationToken.None);
        sink.Dispose();
        var openFile = Directory.GetFiles(layout.SegmentsDirectory, "*.ndjson.open").Single();
        var meta = JsonlSegmentMeta.TryParse(
            File.ReadAllText(openFile + ".meta.json"),
            Path.GetFileName(openFile));
        Assert.NotNull(meta);
        File.WriteAllText(openFile, "\n" + new string(' ', Math.Max(0, (int)meta.Bytes - 1)));

        // Act
        using var reopened = NewSink(clock, layout);

        // Assert
        Assert.False(File.Exists(openFile));
    }

    // Test kind: true external-boundary integration test.
    [Fact]
    public async Task RecoveryHandlesAnInvalidIndexedLine()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        var clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new LogStoreLayout(root);
        var sink = NewSink(clock, layout);
        await sink.AppendBatchAsync(
            new[] { LogStorageFixtures.Record(1) },
            CancellationToken.None);
        sink.Dispose();
        var openFile = Directory.GetFiles(layout.SegmentsDirectory, "*.ndjson.open").Single();
        File.WriteAllText(openFile, "{broken}\n");

        // Act
        using var reopened = NewSink(clock, layout);

        // Assert
        Assert.False(File.Exists(openFile));
    }

    // Test kind: true external-boundary integration test.
    [Fact]
    public async Task RecoveryHandlesAnUnreadableActiveSegment()
    {
        if (OperatingSystem.IsWindows())
        {
            // POSIX sharing and mode-bit semantics do not exist on Windows;
            // the platform-neutral path and lock tests cover that host.
            return;
        }

        // Arrange
        var root = LogStorageFixtures.NewRoot();
        var clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new LogStoreLayout(root);
        var sink = NewSink(clock, layout);
        await sink.AppendBatchAsync(
            new[] { LogStorageFixtures.Record(1) },
            CancellationToken.None);
        sink.Dispose();
        var openFile = Directory.GetFiles(layout.SegmentsDirectory, "*.ndjson.open").Single();
        File.SetUnixFileMode(openFile, UnixFileMode.None);
        try
        {
            // Act
            using var reopened = NewSink(clock, layout);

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
        var clock = TestClocks.Fixed(LogStorageFixtures.Start);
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
            // POSIX sharing and mode-bit semantics do not exist on Windows;
            // the platform-neutral path and lock tests cover that host.
            return;
        }

        // Arrange
        var root = LogStorageFixtures.NewRoot();
        var clock = TestClocks.Fixed(LogStorageFixtures.Start);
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
        var parsed = JsonlSegmentMeta.TryParse(File.ReadAllText(openMeta), Path.GetFileName(openFile));
        Assert.NotNull(parsed);
        File.Move(openFile, sealedFile);
        File.WriteAllBytes(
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
}

/// <summary>Test kind: state-based constructor and invariant edge tests.</summary>
public sealed class LogStorageConstructorTests
{
    // Test kind: state-based unit test.
    [Fact]
    public void SinkRejectsNullDependencies()
    {
        // Arrange
        var clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new LogStoreLayout(LogStorageFixtures.NewRoot());
        var catalog = LogStorageFixtures.Catalog();
        var redactor = new FleetRedactor();

        // Act / Assert
        Assert.Throws<ArgumentNullException>(() => new JsonlSegmentSink(null!, layout, catalog, redactor));
        Assert.Throws<ArgumentNullException>(() => new JsonlSegmentSink(clock, null!, catalog, redactor));
        Assert.Throws<ArgumentNullException>(() => new JsonlSegmentSink(clock, layout, null!, redactor));
        Assert.Throws<ArgumentNullException>(() => new JsonlSegmentSink(clock, layout, catalog, null!));
        LogStorageFixtures.DeleteQuietly(layout.Root);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ReaderAndQueryRejectNullDependencies()
    {
        // Arrange
        var layout = new LogStoreLayout(LogStorageFixtures.NewRoot());
        var leases = new LogStoreLeases();
        var reader = new FileLogSegmentReader(layout, leases);
        var store = new LogStoreDescriptor(layout.Root);
        var catalog = LogStorageFixtures.Catalog();
        var clock = TestClocks.Fixed(LogStorageFixtures.Start);

        // Act / Assert
        Assert.Throws<ArgumentNullException>(() => new FileLogSegmentReader(null!, leases));
        Assert.Throws<ArgumentNullException>(() => new FileLogSegmentReader(layout, null!));
        Assert.Throws<ArgumentNullException>(() => new JsonlLogQuery(null!, reader, catalog, clock));
        Assert.Throws<ArgumentNullException>(() => new JsonlLogQuery(store, null!, catalog, clock));
        Assert.Throws<ArgumentNullException>(() => new JsonlLogQuery(store, reader, null!, clock));
        Assert.Throws<ArgumentNullException>(() => new JsonlLogQuery(store, reader, catalog, null!));
        LogStorageFixtures.DeleteQuietly(layout.Root);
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
        lease.Dispose();

        // Assert
        using var again = LogStoreLock.Acquire(layout);
        LogStorageFixtures.DeleteQuietly(layout.Root);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void MinimalMetaRecoveryHandlesNamesWithoutTwoDashes()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        var clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new LogStoreLayout(root);
        var segments = layout.SegmentsDirectory;
        using (var bootstrap = new JsonlSegmentSink(
            clock,
            layout,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy()))
        {
        }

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
        var nodashes = JsonlSegmentMeta.TryParse(
            File.ReadAllText(Path.Combine(segments, "nodashes.ndjson.meta.json")),
            "nodashes.ndjson");
        var oneDash = JsonlSegmentMeta.TryParse(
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
            // POSIX sharing and mode-bit semantics do not exist on Windows;
            // the platform-neutral path and lock tests cover that host.
            return;
        }

        // Arrange
        var root = LogStorageFixtures.NewRoot();
        var clock = TestClocks.Fixed(LogStorageFixtures.Start);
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
        var clock = TestClocks.Fixed(LogStorageFixtures.Start);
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
        var clock = TestClocks.Fixed(LogStorageFixtures.Start);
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
        var line = File.ReadAllText(openFile);
        line = line.Replace("\"v\":1", "\"v\":2", StringComparison.Ordinal);
        File.WriteAllText(openFile, line);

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
        var clock = TestClocks.Fixed(LogStorageFixtures.Start);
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
            File.WriteAllText(openFile, new string(' ', (int)length));
            var obstacle = openFile + ".meta.json.tmp";
            Directory.CreateDirectory(obstacle);

            // Act
            var failure = await Record.ExceptionAsync(() => sink.AppendBatchAsync(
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
        var clock = TestClocks.Fixed(LogStorageFixtures.Start);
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
        var meta = JsonlSegmentMeta.TryParse(File.ReadAllText(metaPath), Path.GetFileName(openFile));
        Assert.NotNull(meta);
        var noReceipt = LogStorageFixtures.Record(1) with { ReceiptTimestamp = null };
        var line = LogRecordJson.SerializeToString(noReceipt) + "\n";
        File.WriteAllText(openFile, line);
        File.WriteAllBytes(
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
        var clock = TestClocks.Fixed(LogStorageFixtures.Start);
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
    [Fact]
    public async Task MaintenanceAfterDisposeThrowsObjectDisposed()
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

        // Act / Assert
        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => sink.FlushAsync(CancellationToken.None).AsTask());
        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => sink.RunOnceAsync(CancellationToken.None).AsTask());
        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => sink.SealStaleAsync(CancellationToken.None).AsTask());
        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => sink.ApplyRetentionAsync(CancellationToken.None).AsTask());
        LogStorageFixtures.DeleteQuietly(root);
    }

    // Test kind: state-based unit test.
    [Fact]
    public async Task MaintenanceOnARetiredStoreIsANoOp()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        var clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new LogStoreLayout(root);
        var first = new JsonlSegmentSink(
            clock,
            layout,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy());
        await first.AppendBatchAsync(
            new[] { LogStorageFixtures.Record(1) },
            CancellationToken.None);
        first.Dispose();
        File.Delete(layout.PositionsStatePath);
        using var retired = new JsonlSegmentSink(
            clock,
            layout,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy());

        // Act
        await retired.FlushAsync(CancellationToken.None);
        await retired.RunOnceAsync(CancellationToken.None);
        await retired.SealStaleAsync(CancellationToken.None);
        await retired.ApplyRetentionAsync(CancellationToken.None);

        // Assert
        Assert.True(retired.IsRetired);
        LogStorageFixtures.DeleteQuietly(root);
    }
}

/// <summary>Test kind: rotation-inside-batch failure and recovery.</summary>
public sealed class LogStorageRotationFailureTests
{
    // Test kind: true external-boundary integration test. A batch seals a
    // segment after appending an uncommitted record to it and then fails; the
    // sealed ghost must be narrowed before the retry allocates positions again.
    [Fact]
    public async Task FailedBatchNarrowsASealedSegmentBeforeRetry()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        var clock = TestClocks.Fixed(LogStorageFixtures.Start);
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
            var failure = await Record.ExceptionAsync(() => sink.AppendBatchAsync(
                new[]
                {
                    LogStorageFixtures.Record(2),
                    LogStorageFixtures.Record(3),
                },
                CancellationToken.None).AsTask());
            Directory.Delete(obstacle);
            var committedAfterFailure = sink.CommittedSequence(LogStorageFixtures.InstanceA);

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
            var page = query.ReadPage(new LogFilter(), null, 10);
            var lines = Directory.GetFiles(layout.SegmentsDirectory, "*.ndjson*")
                .Where(path => !path.EndsWith(".json", StringComparison.Ordinal))
                .Sum(path => File.ReadAllLines(path).Length);

            // Assert
            Assert.NotNull(failure);
            Assert.Equal(1, committedAfterFailure);
            Assert.Equal([1L, 2, 3], page.Records.Select(record => record.Sequence));
            Assert.Equal(3, lines);
        }
        finally
        {
            sink.Dispose();
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: true external-boundary integration test. A crash after a
    // complete sealed map advanced past the watermark is narrowed on reopen;
    // the ghost sequence is not treated as committed or reused.
    [Fact]
    public async Task CrashWithASealedGhostNarrowsAndReusesThePosition()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        var clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new LogStoreLayout(root);
        var sink = new JsonlSegmentSink(
            clock,
            layout,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy(maxSegmentBytes: 4 * 1024 * 1024));
        await sink.AppendBatchAsync(
            new[] { LogStorageFixtures.Record(1), LogStorageFixtures.Record(2) },
            CancellationToken.None);
        clock.Advance(TimeSpan.FromMinutes(6));
        await sink.SealStaleAsync(CancellationToken.None);
        sink.Dispose();
        var state = File.ReadAllText(layout.PositionsStatePath);
        File.WriteAllText(
            layout.PositionsStatePath,
            state.Replace("\"published_through\":2", "\"published_through\":1", StringComparison.Ordinal));

        // Act
        using var reopened = new JsonlSegmentSink(
            clock,
            layout,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy(maxSegmentBytes: 4 * 1024 * 1024));
        var beforeRetry = reopened.CommittedSequence(LogStorageFixtures.InstanceA);
        await reopened.AppendBatchAsync(
            new[] { LogStorageFixtures.Record(2) },
            CancellationToken.None);
        var reader = new FileLogSegmentReader(layout, new LogStoreLeases());
        var query = new JsonlLogQuery(
            new LogStoreDescriptor(root),
            reader,
            LogStorageFixtures.Catalog(),
            clock);
        var page = query.ReadPage(new LogFilter(), null, 10);

        // Assert
        Assert.Equal(1, beforeRetry);
        Assert.Equal([1L, 2], page.Records.Select(record => record.Sequence));
        Assert.Equal(2, reopened.PublishedThrough);
    }
}


/// <summary>Test kind: ghost-only sealed rollback and cursor resource tests.</summary>
public sealed class LogStorageGhostOnlyTests
{
    // Test kind: true external-boundary integration test.
    [Fact]
    public async Task FailedBatchDeletesAGhostOnlySealedSegment()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        var clock = TestClocks.Fixed(LogStorageFixtures.Start);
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
            var failure = await Record.ExceptionAsync(() => sink.AppendBatchAsync(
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
            var page = query.ReadPage(new LogFilter(), null, 10);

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

    // Test kind: state-based unit test. A cursor constructor failure disposes
    // its stream and every already-queued cursor.
    [Fact]
    public void CursorFailureDisposesAllOpenStreams()
    {
        // Arrange
        var reader = new FakeLogSegmentReader
        {
            State = new LogPositionState(3, 0, "0123456789abcdef0123456789abcdef", Retired: false),
        };
        var first = FakeSegment(
            "first.ndjson",
            [
                (1, LogStorageFixtures.Record(1)),
                (2, LogStorageFixtures.Record(2)),
                (3, LogStorageFixtures.Record(3)),
            ]);
        var second = FakeSegment(
            "second.ndjson",
            [
                (1, LogStorageFixtures.Record(1)),
                (2, LogStorageFixtures.Record(2)),
                (3, LogStorageFixtures.Record(3)),
            ]);
        var firstStream = new DisposingMemoryStream(first.Bytes);
        var secondStream = new ThrowingStream();
        reader.Segments.Add(first.Info);
        reader.Segments.Add(second.Info);
        reader.Metas[first.Info.FileName] = first.Meta;
        reader.Metas[second.Info.FileName] = second.Meta;
        reader.OpenFactory = info => info.FileName == "first.ndjson" ? firstStream : secondStream;

        // Act
        var page = Query(reader).ReadPage(new LogFilter(), new LogCursor(2), 10);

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
        foreach (var entry in entries)
        {
            var line = Encoding.UTF8.GetBytes(LogRecordJson.SerializeToString(entry.Record) + "\n");
            bytes.Write(line);
        }

        var runs = entries.Select(entry => new LogPositionRun(entry.Position, 1)).ToArray();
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

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }
}


/// <summary>Test kind: state-based lock ordering and epoch validation.</summary>
public sealed class LogStorageLockOrderTests
{
    // Test kind: state-based unit test. The writer lock is acquired before
    // any store directory is prepared.
    [Fact]
    public void WriterLockIsAcquiredBeforePreparingDirectories()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        var layout = new LogStoreLayout(root);
        using var lease = LogStoreLock.Acquire(layout);

        // Act
        var busy = Record.Exception(() => new JsonlSegmentSink(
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

/// <summary>Test kind: ghost sealed narrowing failure and validation.</summary>
public sealed class LogStorageGhostSealedTests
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
    public async Task RollbackNarrowingFailureMarksTheStoreCorruptUntilReopen()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        var clock = TestClocks.Fixed(LogStorageFixtures.Start);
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
            var failure = await Record.ExceptionAsync(() => sink.AppendBatchAsync(
                new[] { LogStorageFixtures.Record(2) },
                CancellationToken.None).AsTask());
            var refused = await Record.ExceptionAsync(() => sink.AppendBatchAsync(
                new[] { LogStorageFixtures.Record(3) },
                CancellationToken.None).AsTask());

            // Assert
            await sink.SealStaleAsync(CancellationToken.None);
            await sink.RunOnceAsync(CancellationToken.None);
            await sink.ApplyRetentionAsync(CancellationToken.None);
            Assert.NotNull(failure);
            Assert.True(sink.IsCorrupt);
            Assert.IsType<LogStoreCorruptException>(refused);
        }
        finally
        {
            sink.Dispose();
        }

        using var reopened = new JsonlSegmentSink(
            clock,
            real,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy());
        var query = new JsonlLogQuery(
            new LogStoreDescriptor(root),
            new FileLogSegmentReader(real, new LogStoreLeases()),
            LogStorageFixtures.Catalog(),
            clock);
        var page = query.ReadPage(new LogFilter(), null, 10);
        Assert.Single(page.Records);
        LogStorageFixtures.DeleteQuietly(root);
    }

    // Test kind: true external-boundary integration test.
    [Fact]
    public async Task GhostSealedWithACorruptPrefixIsMarkedIncomplete()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        var clock = TestClocks.Fixed(LogStorageFixtures.Start);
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
        File.WriteAllText(sealedFile, "{broken\\n");
        var state = File.ReadAllText(layout.PositionsStatePath);
        File.WriteAllText(
            layout.PositionsStatePath,
            state.Replace("\"published_through\":2", "\"published_through\":1", StringComparison.Ordinal));

        // Act
        using var reopened = new JsonlSegmentSink(
            clock,
            layout,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy());
        var meta = JsonlSegmentMeta.TryParse(
            File.ReadAllText(sealedFile + ".meta.json"),
            Path.GetFileName(sealedFile));
        var reader = new FileLogSegmentReader(layout, new LogStoreLeases());
        var query = new JsonlLogQuery(
            new LogStoreDescriptor(root),
            reader,
            LogStorageFixtures.Catalog(),
            clock);
        var page = query.ReadPage(new LogFilter(), null, 10);

        // Assert
        Assert.NotNull(meta);
        Assert.False(meta.Complete);
        Assert.Empty(page.Records);
    }
}


/// <summary>Test kind: owned mutable layout seam for rollback failure tests.</summary>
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
