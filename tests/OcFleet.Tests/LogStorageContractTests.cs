using OcFleet.Core.Logging;
using OcFleet.Diagnostics;
using OcFleet.Diagnostics.LogStorage;

namespace OcFleet.Tests;

/// <summary>
/// Contract tests for the append/flush, seal/maintenance, and query semantics.
/// Every case runs against the real JSONL adapter and the in-memory reference
/// double; adapter-only cases are marked. Each test performs exactly one Act.
/// </summary>
public sealed class LogStorageContractTests
{
    // Test kind: contract test.
    [Theory]
    [InlineData("jsonl")]
    [InlineData("memory")]
    public void AppendSealReadbackReturnsPublishedRecordsInPositionOrder(string kind)
    {
        // Arrange
        using IStorageContract store = StorageContracts.Create(kind);
        store.Append(
        [
            LogStorageFixtures.Record(1),
            LogStorageFixtures.Record(2),
            LogStorageFixtures.Record(3),
        ]);
        store.SealAll();

        // Act
        LogPage page = store.Query(new LogFilter(), null, 10);

        // Assert
        Assert.Equal([1L, 2, 3], page.Records.Select(record => record.Sequence));
        Assert.Equal(3, page.Next!.Value.Position);
        Assert.Equal(LogPageStatus.Available, page.Status);
        Assert.Equal(3, store.PublishedThrough);
    }

    // Test kind: contract test.
    [Theory]
    [InlineData("jsonl")]
    [InlineData("memory")]
    public void MinimumLevelFilterSelectsTheExpectedRecords(string kind)
    {
        // Arrange
        using IStorageContract store = SeedFilterStore(kind);

        // Act
        LogPage page = store.Query(new LogFilter(MinimumLevel: LogLevel.Warn), null, 10);

        // Assert
        Assert.Equal([2L], page.Records.Select(record => record.Sequence));
    }

    // Test kind: contract test.
    [Theory]
    [InlineData("jsonl")]
    [InlineData("memory")]
    public void SubsystemFilterSelectsTheExpectedRecords(string kind)
    {
        // Arrange
        using IStorageContract store = SeedFilterStore(kind);

        // Act
        LogPage page = store.Query(new LogFilter(Subsystem: LogSubsystem.Board), null, 10);

        // Assert
        Assert.Equal([3L], page.Records.Select(record => record.Sequence));
    }

    // Test kind: contract test.
    [Theory]
    [InlineData("jsonl")]
    [InlineData("memory")]
    public void CorrelationFilterSelectsTheExpectedRecords(string kind)
    {
        // Arrange
        using IStorageContract store = SeedFilterStore(kind);

        // Act
        LogPage page = store.Query(
            new LogFilter(CorrelationId: LogStorageFixtures.CorrelationB),
            null,
            10);

        // Assert
        Assert.Equal([2L], page.Records.Select(record => record.Sequence));
    }

    // Test kind: contract test.
    [Theory]
    [InlineData("jsonl")]
    [InlineData("memory")]
    public void TaskRefFilterSelectsTheExpectedRecords(string kind)
    {
        // Arrange
        using IStorageContract store = SeedFilterStore(kind);

        // Act
        LogPage page = store.Query(new LogFilter(TaskRef: LogStorageFixtures.TaskRef), null, 10);

        // Assert
        Assert.Equal([2L], page.Records.Select(record => record.Sequence));
    }

    // Test kind: contract test.
    [Theory]
    [InlineData("jsonl")]
    [InlineData("memory")]
    public void TimeFilterSelectsTheExpectedRecords(string kind)
    {
        // Arrange
        using IStorageContract store = SeedFilterStore(kind);

        // Act
        LogPage page = store.Query(
            new LogFilter(
                Since: LogStorageFixtures.Start.AddMinutes(1),
                Until: LogStorageFixtures.Start.AddMinutes(2)),
            null,
            10);

        // Assert
        Assert.Equal([2L], page.Records.Select(record => record.Sequence));
    }

    // Test kind: contract test.
    [Theory]
    [InlineData("jsonl")]
    [InlineData("memory")]
    public void FirstPageReturnsTheFirstPageAndNextCursor(string kind)
    {
        // Arrange
        using IStorageContract store = SeedPaginationStore(kind);

        // Act
        LogPage page = store.Query(new LogFilter(), null, 2);

        // Assert
        Assert.Equal([1L, 2], page.Records.Select(record => record.Sequence));
        Assert.Equal(2, page.Next!.Value.Position);
    }

    // Test kind: contract test.
    [Theory]
    [InlineData("jsonl")]
    [InlineData("memory")]
    public void SecondPageContinuesAfterTheCursor(string kind)
    {
        // Arrange
        using IStorageContract store = SeedPaginationStore(kind);
        LogPage first = store.Query(new LogFilter(), null, 2);

        // Act
        LogPage second = store.Query(new LogFilter(), first.Next, 2);

        // Assert
        Assert.Equal([3L, 4], second.Records.Select(record => record.Sequence));
    }

    // Test kind: contract test.
    [Theory]
    [InlineData("jsonl")]
    [InlineData("memory")]
    public void ThirdPageReturnsTheTailAndNextCursor(string kind)
    {
        // Arrange
        using IStorageContract store = SeedPaginationStore(kind);
        LogPage first = store.Query(new LogFilter(), null, 2);
        LogPage second = store.Query(new LogFilter(), first.Next, 2);

        // Act
        LogPage third = store.Query(new LogFilter(), second.Next, 2);

        // Assert
        Assert.Equal([5L], third.Records.Select(record => record.Sequence));
        Assert.Equal(5, third.Next!.Value.Position);
    }

    // Test kind: contract test.
    [Theory]
    [InlineData("jsonl")]
    [InlineData("memory")]
    public void CaughtUpCursorReturnsAnEmptyAvailablePage(string kind)
    {
        // Arrange
        using IStorageContract store = SeedPaginationStore(kind);
        LogPage first = store.Query(new LogFilter(), null, 2);
        LogPage second = store.Query(new LogFilter(), first.Next, 2);
        LogPage third = store.Query(new LogFilter(), second.Next, 2);

        // Act
        LogPage caughtUp = store.Query(new LogFilter(), third.Next, 2);

        // Assert
        Assert.Empty(caughtUp.Records);
        Assert.Null(caughtUp.Next);
        Assert.Equal(LogPageStatus.Available, caughtUp.Status);
    }

    // Test kind: contract test.
    [Theory]
    [InlineData("jsonl", 0, 1)]
    [InlineData("jsonl", 10_000, 3)]
    [InlineData("memory", 0, 1)]
    [InlineData("memory", 10_000, 3)]
    public void LimitIsClampedToTheDocumentedRange(string kind, int limit, int expected)
    {
        // Arrange
        using IStorageContract store = StorageContracts.Create(kind);
        store.Append(
        [
            LogStorageFixtures.Record(1),
            LogStorageFixtures.Record(2),
            LogStorageFixtures.Record(3),
        ]);
        store.SealAll();

        // Act
        LogPage page = store.Query(new LogFilter(), null, limit);

        // Assert
        Assert.Equal(expected, page.Records.Count);
    }

    // Test kind: contract test.
    [Theory]
    [InlineData("jsonl")]
    [InlineData("memory")]
    public void CursorAboveThePublishedWatermarkIsExpired(string kind)
    {
        // Arrange
        using IStorageContract store = StorageContracts.Create(kind);
        store.Append([LogStorageFixtures.Record(1), LogStorageFixtures.Record(2)]);
        store.SealAll();

        // Act
        LogPage page = store.Query(new LogFilter(), new LogCursor(99), 10);

        // Assert
        Assert.Equal(LogPageStatus.Expired, page.Status);
    }

    // Test kind: contract test.
    [Theory]
    [InlineData("jsonl")]
    [InlineData("memory")]
    public void CursorBelowTheRetentionFloorIsExpired(string kind)
    {
        // Arrange
        using IStorageContract store = StorageContracts.Create(kind);
        store.Append([LogStorageFixtures.Record(1), LogStorageFixtures.Record(2)]);
        store.SealAll();

        // Act
        LogPage page = store.Query(new LogFilter(), new LogCursor(-1), 10);

        // Assert
        Assert.Equal(LogPageStatus.Expired, page.Status);
    }

    // Test kind: contract test. Retention over interleaved identities computes
    // the deleted prefix boundary.
    [Theory]
    [InlineData("jsonl")]
    [InlineData("memory")]
    public void RetentionFloorOverInterleavedPositionsIsTheDeletedPrefix(string kind)
    {
        // Arrange
        using IStorageContract store = SeedInterleavedStore(kind, applyRetention: false);

        // Act
        store.ApplyRetention();

        // Assert
        Assert.Equal(1, store.RetentionFloor);
    }

    // Test kind: contract test.
    [Theory]
    [InlineData("jsonl")]
    [InlineData("memory")]
    public void CursorBelowTheFloorAfterRetentionIsExpired(string kind)
    {
        // Arrange
        using IStorageContract store = SeedInterleavedStore(kind, applyRetention: true);

        // Act
        LogPage page = store.Query(new LogFilter(), new LogCursor(0), 10);

        // Assert
        Assert.Equal(LogPageStatus.Expired, page.Status);
    }

    // Test kind: contract test.
    [Theory]
    [InlineData("jsonl")]
    [InlineData("memory")]
    public void NullCursorAfterRetentionRestartsAtTheOldestRetainedRecord(string kind)
    {
        // Arrange
        using IStorageContract store = SeedInterleavedStore(kind, applyRetention: true);

        // Act
        LogPage page = store.Query(new LogFilter(), null, 10);

        // Assert
        Assert.Equal([2L, 4], page.Records.Select(record => record.Sequence));
        Assert.Equal(LogPageStatus.Available, page.Status);
    }

    // Test kind: contract test. Querying never changes the store snapshot.
    [Theory]
    [InlineData("jsonl")]
    [InlineData("memory")]
    public void QueryHasNoWriteSideEffects(string kind)
    {
        // Arrange
        using IStorageContract store = StorageContracts.Create(kind);
        store.Append([LogStorageFixtures.Record(1)]);
        store.SealAll();
        var before = store.Snapshot();

        // Act
        LogPage page = store.Query(new LogFilter(), null, 10);

        // Assert
        Assert.Single(page.Records);
        Assert.Equal(before, store.Snapshot());
    }

    // Test kind: contract test for the JSONL adapter only. A single append batch
    // crossing the size boundary seals the previous active segment.
    [Fact]
    public async Task CrossingTheSizeBoundarySealsTheActiveSegment()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new LogStoreLayout(root);
        var reader = new FileLogSegmentReader(layout, new LogStoreLeases());
        var sink = new JsonlSegmentSink(
            clock,
            layout,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy(maxSegmentBytes: 400));
        try
        {
            // Act
            await sink.AppendBatchAsync(
                new[] { LogStorageFixtures.Record(1), LogStorageFixtures.Record(2) },
                CancellationToken.None);
            var sealedCount = reader.List(new LogStoreDescriptor(root)).Count(info => info.Sealed);

            // Assert
            Assert.Equal(1, sealedCount);
            Assert.Equal(2, sink.PublishedThrough);
        }
        finally
        {
            sink.Dispose();
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: contract test for the JSONL adapter only. Records rotated into
    // sealed segments stay readable.
    [Fact]
    public async Task RotatedRecordsRemainReadable()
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
            policy: LogStorageFixtures.Policy(maxSegmentBytes: 400));
        await sink.AppendBatchAsync(
            new[] { LogStorageFixtures.Record(1) },
            CancellationToken.None);
        await sink.AppendBatchAsync(
            new[] { LogStorageFixtures.Record(2) },
            CancellationToken.None);
        await sink.AppendBatchAsync(
            new[] { LogStorageFixtures.Record(3) },
            CancellationToken.None);
        var query = new JsonlLogQuery(
            new LogStoreDescriptor(root),
            new FileLogSegmentReader(layout, new LogStoreLeases()),
            LogStorageFixtures.Catalog(),
            clock);
        try
        {
            // Act
            LogPage page = query.ReadPage(new LogFilter(), null, 10);

            // Assert
            Assert.Equal([1L, 2, 3], page.Records.Select(record => record.Sequence));
        }
        finally
        {
            sink.Dispose();
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: contract test for the JSONL adapter only. The 33rd active
    // identity is rejected as a counted drop.
    [Fact]
    public async Task AThirtyThirdActiveIdentityIsRejected()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        var counters = new LogStorageCounters();
        var sink = new JsonlSegmentSink(
            TestClocks.Fixed(LogStorageFixtures.Start),
            new LogStoreLayout(root),
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy(maxActiveIdentities: 2),
            counters: counters);
        try
        {
            // Act
            await sink.AppendBatchAsync(
                new[]
                {
                    LogStorageFixtures.Record(1, instance: LogStorageFixtures.InstanceA),
                    LogStorageFixtures.Record(1, instance: LogStorageFixtures.InstanceB),
                    LogStorageFixtures.Record(1, instance: "cccccccccccccccccccccccccccccccc"),
                },
                CancellationToken.None);

            // Assert
            Assert.Equal(2, sink.PublishedThrough);
            Assert.Equal(2, sink.ActiveIdentityCount);
            Assert.Equal(1, counters.IdentityRejected);
        }
        finally
        {
            sink.Dispose();
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: contract test for the JSONL adapter only. A pre-commit failed
    // batch leaves the committed sequence untouched.
    [Fact]
    public async Task PreCommitFailureKeepsTheCommittedSequence()
    {
        // Arrange
        using var session = new JsonlFailureSession();
        var obstacle = session.Layout.PositionsStatePath + ".tmp";
        Directory.CreateDirectory(obstacle);

        // Act
        Exception failure = await Record.ExceptionAsync(() => session.Sink.AppendBatchAsync(
            new[] { LogStorageFixtures.Record(2) },
            CancellationToken.None).AsTask());
        Directory.Delete(obstacle);

        // Assert
        Assert.NotNull(failure);
        Assert.Equal(1, session.Sink.CommittedSequence(LogStorageFixtures.InstanceA));
        Assert.Equal(1, session.Sink.PublishedThrough);
    }

    // Test kind: contract test for the JSONL adapter only. A retry after a
    // pre-commit failure is accepted.
    [Fact]
    public async Task RetryAfterPreCommitFailureIsAccepted()
    {
        // Arrange
        using var session = new JsonlFailureSession(failSequenceTwo: true);

        // Act
        await session.Sink.AppendBatchAsync(
            new[] { LogStorageFixtures.Record(2) },
            CancellationToken.None);

        // Assert
        Assert.Equal(2, session.Sink.CommittedSequence(LogStorageFixtures.InstanceA));
        Assert.Equal(2, session.Sink.PublishedThrough);
    }

    // Test kind: contract test for the JSONL adapter only. A duplicate of an
    // already committed sequence is dropped and counted.
    [Fact]
    public async Task DuplicateCommittedSequenceIsDropped()
    {
        // Arrange
        using var session = new JsonlFailureSession(commitSequenceTwo: true);
        LogStorageCounters counters = session.Counters;

        // Act
        await session.Sink.AppendBatchAsync(
            new[] { LogStorageFixtures.Record(2) },
            CancellationToken.None);

        // Assert
        Assert.Equal(2, session.Sink.CommittedSequence(LogStorageFixtures.InstanceA));
        Assert.Equal(2, session.Sink.PublishedThrough);
        Assert.Equal(1, counters.Duplicate);
    }

    // Test kind: contract test for the JSONL adapter only. A pending suffix
    // beyond the committed watermark is not visible.
    [Fact]
    public void PendingSuffixBeyondTheWatermarkIsNotCommitted()
    {
        // Arrange
        using var session = new PendingSuffixSession();

        // Act
        var beforeRetry = session.Sink.CommittedSequence(LogStorageFixtures.InstanceA);

        // Assert
        Assert.Equal(1, beforeRetry);
    }

    // Test kind: contract test for the JSONL adapter only. Retrying the pending
    // sequence is accepted and keeps every published record readable.
    [Fact]
    public async Task PendingSuffixRetryIsAcceptedAndReadable()
    {
        // Arrange
        using var session = new PendingSuffixSession();
        await session.Sink.AppendBatchAsync(
            new[] { session.Pending },
            CancellationToken.None);

        // Act
        LogPage page = session.Query.ReadPage(new LogFilter(), null, 10);

        // Assert
        Assert.Equal([1L, 2], page.Records.Select(record => record.Sequence));
        Assert.Equal(2, session.Sink.PublishedThrough);
    }

    // Test kind: contract test for the JSONL adapter only. Missing state with
    // data retires the epoch and refuses appends with the owned failure.
    [Fact]
    public async Task MissingStateRetiresTheEpochAndRefusesAppends()
    {
        // Arrange
        using var session = new RetiredSession();

        // Act
        Exception failure = await Record.ExceptionAsync(() => session.Sink.AppendBatchAsync(
            new[] { LogStorageFixtures.Record(2) },
            CancellationToken.None).AsTask());

        // Assert
        Assert.IsType<LogStoreCorruptException>(failure);
        Assert.True(session.Sink.IsRetired);
        Assert.True(File.Exists(session.Layout.RetiredPath));
    }

    // Test kind: contract test for the JSONL adapter only. A non-null cursor
    // against the retired epoch is expired.
    [Fact]
    public void RetiredEpochExpiresANonNullCursor()
    {
        // Arrange
        using var session = new RetiredSession();

        // Act
        LogPage page = session.Query.ReadPage(new LogFilter(), new LogCursor(1), 10);

        // Assert
        Assert.Equal(LogPageStatus.Expired, page.Status);
    }

    // Test kind: contract test for the JSONL adapter only. A null cursor
    // against the retired epoch is an empty available page.
    [Fact]
    public void RetiredEpochReturnsAnEmptyAvailablePageForANullCursor()
    {
        // Arrange
        using var session = new RetiredSession();

        // Act
        LogPage page = session.Query.ReadPage(new LogFilter(), null, 10);

        // Assert
        Assert.Equal(LogPageStatus.Available, page.Status);
        Assert.Empty(page.Records);
    }

    // Test kind: contract test for the JSONL adapter only.
    [Fact]
    public void MissingStoreIsAnEmptyAvailablePage()
    {
        // Arrange
        using var session = new MissingStoreSession();

        // Act
        LogPage page = session.Query.ReadPage(new LogFilter(), null, 10);

        // Assert
        Assert.Equal(LogPageStatus.Available, page.Status);
        Assert.Empty(page.Records);
    }

    // Test kind: contract test for the JSONL adapter only.
    [Fact]
    public void MissingStoreExpiresAnAboveWatermarkCursor()
    {
        // Arrange
        using var session = new MissingStoreSession();

        // Act
        LogPage page = session.Query.ReadPage(new LogFilter(), new LogCursor(5), 10);

        // Assert
        Assert.Equal(LogPageStatus.Expired, page.Status);
    }

    // Test kind: contract test for the JSONL adapter only. A state advance
    // after an older metadata view is still visible.
    [Fact]
    public void StateAdvanceIsVisibleAfterAnOlderMetadataView()
    {
        // Arrange
        using var session = new JsonlStateAdvanceSession();

        // Act
        LogPage page = session.Query.ReadPage(new LogFilter(), null, 10);

        // Assert
        Assert.Equal([1L, 2], page.Records.Select(record => record.Sequence));
    }

    private static IStorageContract SeedFilterStore(string kind)
    {
        IStorageContract store = StorageContracts.Create(kind);
        LogRecord warn = LogStorageFixtures.Record(
            2,
            timestamp: LogStorageFixtures.Start.AddMinutes(2),
            level: LogLevel.Warn,
            correlation: LogStorageFixtures.CorrelationB,
            taskRef: LogStorageFixtures.TaskRef);
        LogRecord board = LogStorageFixtures.Record(
            3,
            timestamp: LogStorageFixtures.Start.AddMinutes(3),
            subsystem: LogSubsystem.Board,
            @event: "board.test");
        store.Append([LogStorageFixtures.Record(1), warn, board]);
        store.SealAll();
        return store;
    }

    private static IStorageContract SeedPaginationStore(string kind)
    {
        IStorageContract store = StorageContracts.Create(kind);
        store.Append(
        [
            LogStorageFixtures.Record(1),
            LogStorageFixtures.Record(2),
            LogStorageFixtures.Record(3),
            LogStorageFixtures.Record(4),
            LogStorageFixtures.Record(5),
        ]);
        store.SealAll();
        return store;
    }

    private static IStorageContract SeedInterleavedStore(string kind, bool applyRetention)
    {
        IStorageContract store = StorageContracts.Create(kind);
        DateTimeOffset start = LogStorageFixtures.Start;
        store.Append([LogStorageFixtures.Record(1, start)]);
        store.Advance(TimeSpan.FromMinutes(10));
        store.Append([LogStorageFixtures.Record(2, start.AddMinutes(10), instance: LogStorageFixtures.InstanceB)]);
        store.Advance(TimeSpan.FromMinutes(10));
        store.Append([LogStorageFixtures.Record(3, start.AddMinutes(20))]);
        store.Advance(TimeSpan.FromMinutes(10));
        store.Append([LogStorageFixtures.Record(4, start.AddMinutes(30), instance: LogStorageFixtures.InstanceB)]);
        store.SealAll();
        store.Advance(TimeSpan.FromMinutes(30));
        if (applyRetention)
        {
            store.ApplyRetention();
        }

        return store;
    }

    private sealed class JsonlFailureSession : IDisposable
    {
        private readonly string root;

        public JsonlFailureSession(
            bool failSequenceTwo = false,
            bool commitSequenceTwo = false)
        {
            root = LogStorageFixtures.NewRoot();
            Clock = TestClocks.Fixed(LogStorageFixtures.Start);
            Layout = new LogStoreLayout(root);
            Counters = new LogStorageCounters();
            Sink = new JsonlSegmentSink(
                Clock,
                Layout,
                LogStorageFixtures.Catalog(),
                new FleetRedactor(),
                policy: LogStorageFixtures.Policy(),
                counters: Counters);
            ValueTask firstAppend = Sink.AppendBatchAsync(
                new[] { LogStorageFixtures.Record(1) },
                CancellationToken.None);
            firstAppend.AsTask().GetAwaiter().GetResult();
            if (failSequenceTwo)
            {
                var obstacle = Layout.PositionsStatePath + ".tmp";
                Directory.CreateDirectory(obstacle);
                _ = Record.Exception(() =>
                {
                    ValueTask failedAppend = Sink.AppendBatchAsync(
                        new[] { LogStorageFixtures.Record(2) },
                        CancellationToken.None);
                    failedAppend.AsTask().GetAwaiter().GetResult();
                });
                Directory.Delete(obstacle);
            }

            if (commitSequenceTwo)
            {
                ValueTask secondAppend = Sink.AppendBatchAsync(
                    new[] { LogStorageFixtures.Record(2) },
                    CancellationToken.None);
                secondAppend.AsTask().GetAwaiter().GetResult();
            }
        }

        public TestClock Clock { get; }

        public LogStoreLayout Layout { get; }

        public LogStorageCounters Counters { get; }

        public JsonlSegmentSink Sink { get; }

        public void Dispose()
        {
            Sink.Dispose();
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    private sealed class PendingSuffixSession : IDisposable
    {
        private readonly string root;
        private readonly TestClock clock;
        private readonly LogStoreLayout layout;

        public PendingSuffixSession()
        {
            root = LogStorageFixtures.NewRoot();
            clock = TestClocks.Fixed(LogStorageFixtures.Start);
            layout = new LogStoreLayout(root);
            var first = new JsonlSegmentSink(
                clock,
                layout,
                LogStorageFixtures.Catalog(),
                new FleetRedactor(),
                policy: LogStorageFixtures.Policy());
            ValueTask firstAppend = first.AppendBatchAsync(
                new[] { LogStorageFixtures.Record(1, LogStorageFixtures.Start) },
                CancellationToken.None);
            firstAppend.AsTask().GetAwaiter().GetResult();
            first.Dispose();
            var openFile = Directory.GetFiles(layout.SegmentsDirectory, "*.ndjson.open").Single();
            var metaPath = openFile + ".meta.json";
            LogSegmentMeta? meta = JsonlSegmentMeta.TryParse(File.ReadAllText(metaPath), Path.GetFileName(openFile));
            Assert.NotNull(meta);
            Pending = LogStorageFixtures.Record(2, LogStorageFixtures.Start.AddMinutes(1));
            using (var stream = new FileStream(openFile, FileMode.Append, FileAccess.Write, FileShare.Read))
            {
                stream.Write(LogRecordJson.Serialize(Pending));
                stream.WriteByte((byte)'\n');
            }

            File.WriteAllBytes(
                metaPath,
                JsonlSegmentMeta.Serialize(meta with
                {
                    Bytes = new FileInfo(openFile).Length,
                    Records = 2,
                    PositionRuns = [new LogPositionRun(1, 2)],
                    LastSequence = 2,
                    LastTimestamp = Pending.Timestamp,
                    LastReceiptTimestamp = Pending.Timestamp,
                    LastPosition = 2,
                }));
            Sink = new JsonlSegmentSink(
                clock,
                layout,
                LogStorageFixtures.Catalog(),
                new FleetRedactor(),
                policy: LogStorageFixtures.Policy());
            Query = new JsonlLogQuery(
                new LogStoreDescriptor(root),
                new FileLogSegmentReader(layout, new LogStoreLeases()),
                LogStorageFixtures.Catalog(),
                clock);
        }

        public JsonlSegmentSink Sink { get; }

        public LogRecord Pending { get; }

        public JsonlLogQuery Query { get; }

        public void Dispose()
        {
            Sink.Dispose();
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    private sealed class RetiredSession : IDisposable
    {
        private readonly string root;

        public RetiredSession()
        {
            root = LogStorageFixtures.NewRoot();
            TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
            Layout = new LogStoreLayout(root);
            var first = new JsonlSegmentSink(
                clock,
                Layout,
                LogStorageFixtures.Catalog(),
                new FleetRedactor(),
                policy: LogStorageFixtures.Policy());
            ValueTask firstAppend = first.AppendBatchAsync(
                new[] { LogStorageFixtures.Record(1) },
                CancellationToken.None);
            firstAppend.AsTask().GetAwaiter().GetResult();
            first.Dispose();
            File.Delete(Layout.PositionsStatePath);
            Sink = new JsonlSegmentSink(
                clock,
                Layout,
                LogStorageFixtures.Catalog(),
                new FleetRedactor(),
                policy: LogStorageFixtures.Policy());
            Query = new JsonlLogQuery(
                new LogStoreDescriptor(root),
                new FileLogSegmentReader(Layout, new LogStoreLeases()),
                LogStorageFixtures.Catalog(),
                clock);
        }

        public LogStoreLayout Layout { get; }

        public JsonlSegmentSink Sink { get; }

        public JsonlLogQuery Query { get; }

        public void Dispose()
        {
            Sink.Dispose();
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    private sealed class MissingStoreSession : IDisposable
    {
        private readonly string root;

        public MissingStoreSession()
        {
            root = LogStorageFixtures.NewRoot();
            var layout = new LogStoreLayout(root);
            Query = new JsonlLogQuery(
                new LogStoreDescriptor(root),
                new FileLogSegmentReader(layout, new LogStoreLeases()),
                LogStorageFixtures.Catalog(),
                TestClocks.Fixed(LogStorageFixtures.Start));
        }

        public JsonlLogQuery Query { get; }

        public void Dispose() => LogStorageFixtures.DeleteQuietly(root);
    }

    private sealed class JsonlStateAdvanceSession : IDisposable
    {
        private readonly string root;
        private readonly JsonlSegmentSink sink;

        public JsonlStateAdvanceSession()
        {
            root = LogStorageFixtures.NewRoot();
            TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
            var layout = new LogStoreLayout(root);
            sink = new JsonlSegmentSink(
                clock,
                layout,
                LogStorageFixtures.Catalog(),
                new FleetRedactor(),
                policy: LogStorageFixtures.Policy());
            ValueTask firstAppend = sink.AppendBatchAsync(
                new[] { LogStorageFixtures.Record(1) },
                CancellationToken.None);
            firstAppend.AsTask().GetAwaiter().GetResult();
            ValueTask secondAppend = sink.AppendBatchAsync(
                new[] { LogStorageFixtures.Record(2) },
                CancellationToken.None);
            secondAppend.AsTask().GetAwaiter().GetResult();
            Query = new JsonlLogQuery(
                new LogStoreDescriptor(root),
                new FileLogSegmentReader(layout, new LogStoreLeases()),
                LogStorageFixtures.Catalog(),
                clock);
        }

        public JsonlLogQuery Query { get; }

        public void Dispose()
        {
            sink.Dispose();
            LogStorageFixtures.DeleteQuietly(root);
        }
    }
}

/// <summary>Test kind: contract tests for epoch-bound cursors.</summary>
public sealed class LogStorageEpochContractTests
{
    // Test kind: contract test for the JSONL adapter only. A cursor from a
    // retired root is expired in the new root's epoch.
    [Fact]
    public async Task CursorFromARetiredRootIsExpiredInANewEpoch()
    {
        // Arrange
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var firstRoot = LogStorageFixtures.NewRoot();
        var secondRoot = LogStorageFixtures.NewRoot();
        var firstLayout = new LogStoreLayout(firstRoot);
        var firstSink = new JsonlSegmentSink(
            clock,
            firstLayout,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy());
        await firstSink.AppendBatchAsync(
            new[]
            {
                LogStorageFixtures.Record(1),
                LogStorageFixtures.Record(2),
                LogStorageFixtures.Record(3),
            },
            CancellationToken.None);
        var firstQuery = new JsonlLogQuery(
            new LogStoreDescriptor(firstRoot),
            new FileLogSegmentReader(firstLayout, new LogStoreLeases()),
            LogStorageFixtures.Catalog(),
            clock);
        LogCursor? oldCursor = firstQuery.ReadPage(new LogFilter(), null, 2).Next;
        firstSink.Dispose();
        File.Delete(firstLayout.PositionsStatePath);
        var retired = new JsonlSegmentSink(
            clock,
            firstLayout,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy());
        retired.Dispose();

        var secondLayout = new LogStoreLayout(secondRoot);
        var secondSink = new JsonlSegmentSink(
            clock,
            secondLayout,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy());
        try
        {
            await secondSink.AppendBatchAsync(
                new[]
                {
                    LogStorageFixtures.Record(1),
                    LogStorageFixtures.Record(2),
                    LogStorageFixtures.Record(3),
                },
                CancellationToken.None);
            var secondQuery = new JsonlLogQuery(
                new LogStoreDescriptor(secondRoot),
                new FileLogSegmentReader(secondLayout, new LogStoreLeases()),
                LogStorageFixtures.Catalog(),
                clock);

            // Act
            LogPage stale = secondQuery.ReadPage(new LogFilter(), oldCursor, 10);

            // Assert
            Assert.NotNull(oldCursor);
            Assert.Equal(LogPageStatus.Expired, stale.Status);
            Assert.Empty(stale.Records);
        }
        finally
        {
            secondSink.Dispose();
            LogStorageFixtures.DeleteQuietly(firstRoot);
            LogStorageFixtures.DeleteQuietly(secondRoot);
        }
    }

    // Test kind: contract test. A compatibility cursor with no epoch keeps the
    // bare-long position semantics; every cursor returned by the adapter carries
    // an epoch.
    [Theory]
    [InlineData("jsonl")]
    [InlineData("memory")]
    public void CursorWithoutEpochUsesPositionSemantics(string kind)
    {
        // Arrange
        using IStorageContract store = StorageContracts.Create(kind);
        store.Append(
        [
            LogStorageFixtures.Record(1),
            LogStorageFixtures.Record(2),
            LogStorageFixtures.Record(3),
        ]);
        store.SealAll();

        // Act
        LogPage page = store.Query(new LogFilter(), new LogCursor(1), 10);

        // Assert
        Assert.Equal([2L, 3], page.Records.Select(record => record.Sequence));
        Assert.Equal(LogPageStatus.Available, page.Status);
    }

    // Test kind: contract test. A cursor exactly at the retention floor
    // paginates normally and returns every retained record above it.
    [Theory]
    [InlineData("jsonl")]
    [InlineData("memory")]
    public void CursorAtTheRetentionFloorReturnsRetainedRecords(string kind)
    {
        // Arrange
        using IStorageContract store = StorageContracts.Create(kind);
        DateTimeOffset start = LogStorageFixtures.Start;
        store.Append([LogStorageFixtures.Record(1, start)]);
        store.Advance(TimeSpan.FromMinutes(10));
        store.Append([LogStorageFixtures.Record(2, start.AddMinutes(10), instance: LogStorageFixtures.InstanceB)]);
        store.Advance(TimeSpan.FromMinutes(10));
        store.Append([LogStorageFixtures.Record(3, start.AddMinutes(20))]);
        store.Advance(TimeSpan.FromMinutes(10));
        store.Append([LogStorageFixtures.Record(4, start.AddMinutes(30), instance: LogStorageFixtures.InstanceB)]);
        store.SealAll();
        store.Advance(TimeSpan.FromMinutes(30));
        store.ApplyRetention();

        // Act
        LogPage page = store.Query(new LogFilter(), new LogCursor(store.RetentionFloor), 10);

        // Assert
        Assert.Equal(1, store.RetentionFloor);
        Assert.Equal([2L, 4], page.Records.Select(record => record.Sequence));
        Assert.Equal(LogPageStatus.Available, page.Status);
    }
}
