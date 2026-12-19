using OcFleet.Core.Logging;
using OcFleet.Diagnostics;
using OcFleet.Diagnostics.LogStorage;

namespace OcFleet.Tests;

/// <summary>
/// Contract tests for the append/flush, seal/maintenance, and query semantics.
/// Every case runs against the real JSONL adapter and the in-memory reference
/// double; adapter-only cases (retirement, corruption, dedupe, crash state) are
/// marked and still assert only the port-visible contract.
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
        using var store = StorageContracts.Create(kind);

        // Act
        store.Append([
            LogStorageFixtures.Record(1),
            LogStorageFixtures.Record(2),
            LogStorageFixtures.Record(3),
        ]);
        store.SealAll();
        var page = store.Query(new LogFilter(), null, 10);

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
    public void FilterCasesSelectTheExpectedRecords(string kind)
    {
        // Arrange
        using var store = StorageContracts.Create(kind);
        var warn = LogStorageFixtures.Record(
            2,
            timestamp: LogStorageFixtures.Start.AddMinutes(2),
            level: LogLevel.Warn,
            correlation: LogStorageFixtures.CorrelationB,
            taskRef: LogStorageFixtures.TaskRef);
        var board = LogStorageFixtures.Record(
            3,
            timestamp: LogStorageFixtures.Start.AddMinutes(3),
            subsystem: LogSubsystem.Board,
            @event: "board.test");
        store.Append([LogStorageFixtures.Record(1), warn, board]);
        store.SealAll();

        // Act
        var minimum = store.Query(new LogFilter(MinimumLevel: LogLevel.Warn), null, 10);
        var subsystem = store.Query(new LogFilter(Subsystem: LogSubsystem.Board), null, 10);
        var correlation = store.Query(
            new LogFilter(CorrelationId: LogStorageFixtures.CorrelationB),
            null,
            10);
        var task = store.Query(new LogFilter(TaskRef: LogStorageFixtures.TaskRef), null, 10);
        var time = store.Query(
            new LogFilter(
                Since: LogStorageFixtures.Start.AddMinutes(1),
                Until: LogStorageFixtures.Start.AddMinutes(2)),
            null,
            10);

        // Assert
        Assert.Equal([2L], minimum.Records.Select(record => record.Sequence));
        Assert.Equal([3L], subsystem.Records.Select(record => record.Sequence));
        Assert.Equal([2L], correlation.Records.Select(record => record.Sequence));
        Assert.Equal([2L], task.Records.Select(record => record.Sequence));
        Assert.Equal([2L], time.Records.Select(record => record.Sequence));
    }

    // Test kind: contract test.
    [Theory]
    [InlineData("jsonl")]
    [InlineData("memory")]
    public void CursorPaginationReturnsEachRecordExactlyOnce(string kind)
    {
        // Arrange
        using var store = StorageContracts.Create(kind);
        store.Append(
        [
            LogStorageFixtures.Record(1),
            LogStorageFixtures.Record(2),
            LogStorageFixtures.Record(3),
            LogStorageFixtures.Record(4),
            LogStorageFixtures.Record(5),
        ]);
        store.SealAll();

        // Act
        var first = store.Query(new LogFilter(), null, 2);
        var second = store.Query(new LogFilter(), first.Next, 2);
        var third = store.Query(new LogFilter(), second.Next, 2);
        var caughtUp = store.Query(new LogFilter(), third.Next, 2);

        // Assert
        Assert.Equal([1L, 2], first.Records.Select(record => record.Sequence));
        Assert.Equal(2, first.Next!.Value.Position);
        Assert.Equal([3L, 4], second.Records.Select(record => record.Sequence));
        Assert.Equal([5L], third.Records.Select(record => record.Sequence));
        Assert.Equal(5, third.Next!.Value.Position);
        Assert.Empty(caughtUp.Records);
        Assert.Null(caughtUp.Next);
        Assert.Equal(LogPageStatus.Available, caughtUp.Status);
    }

    // Test kind: contract test.
    [Theory]
    [InlineData("jsonl")]
    [InlineData("memory")]
    public void LimitIsClampedToTheDocumentedRange(string kind)
    {
        // Arrange
        using var store = StorageContracts.Create(kind);
        store.Append(
        [
            LogStorageFixtures.Record(1),
            LogStorageFixtures.Record(2),
            LogStorageFixtures.Record(3),
        ]);
        store.SealAll();

        // Act
        var zero = store.Query(new LogFilter(), null, 0);
        var huge = store.Query(new LogFilter(), null, 10_000);

        // Assert
        Assert.Single(zero.Records);
        Assert.Equal(3, huge.Records.Count);
    }

    // Test kind: contract test.
    [Theory]
    [InlineData("jsonl")]
    [InlineData("memory")]
    public void CursorBelowTheRetentionFloorOrAboveTheWatermarkIsExpired(string kind)
    {
        // Arrange
        using var store = StorageContracts.Create(kind);
        store.Append([LogStorageFixtures.Record(1), LogStorageFixtures.Record(2)]);
        store.SealAll();

        // Act
        var above = store.Query(new LogFilter(), new LogCursor(99), 10);
        var expired = store.Query(new LogFilter(), new LogCursor(-1), 10);

        // Assert
        Assert.Equal(LogPageStatus.Expired, above.Status);
        Assert.Equal(LogPageStatus.Expired, expired.Status);
    }

    // Test kind: contract test. A deleted older sealed segment interleaves its
    // positions with a retained newer segment; the floor is the deleted prefix
    // boundary and a null cursor restarts without skipping retained records.
    [Theory]
    [InlineData("jsonl")]
    [InlineData("memory")]
    public void RetentionFloorOverInterleavedPositionsExpiresOldCursors(string kind)
    {
        // Arrange
        using var store = StorageContracts.Create(kind);
        var start = LogStorageFixtures.Start;
        store.Append([LogStorageFixtures.Record(1, start)]);
        store.Advance(TimeSpan.FromMinutes(10));
        store.Append([LogStorageFixtures.Record(2, start.AddMinutes(10), instance: LogStorageFixtures.InstanceB)]);
        store.Advance(TimeSpan.FromMinutes(10));
        store.Append([LogStorageFixtures.Record(3, start.AddMinutes(20))]);
        store.Advance(TimeSpan.FromMinutes(10));
        store.Append([LogStorageFixtures.Record(4, start.AddMinutes(30), instance: LogStorageFixtures.InstanceB)]);
        store.SealAll();
        store.Advance(TimeSpan.FromMinutes(30));

        // Act
        store.ApplyRetention();
        var expired = store.Query(new LogFilter(), new LogCursor(0), 10);
        var restarted = store.Query(new LogFilter(), null, 10);

        // Assert
        Assert.Equal(1, store.RetentionFloor);
        Assert.Equal(LogPageStatus.Expired, expired.Status);
        Assert.Equal([2L, 4], restarted.Records.Select(record => record.Sequence));
        Assert.Equal(LogPageStatus.Available, restarted.Status);
    }

    // Test kind: contract test. Querying never changes the store snapshot.
    [Theory]
    [InlineData("jsonl")]
    [InlineData("memory")]
    public void QueryHasNoWriteSideEffects(string kind)
    {
        // Arrange
        using var store = StorageContracts.Create(kind);
        store.Append([LogStorageFixtures.Record(1)]);
        store.SealAll();
        var before = store.Snapshot();

        // Act
        var page = store.Query(new LogFilter(), null, 10);

        // Assert
        Assert.Single(page.Records);
        Assert.Equal(before, store.Snapshot());
    }


    // Test kind: contract test for the JSONL adapter only. Size rotation
    // seals segments and every published record stays readable.
    [Fact]
    public async Task RotationSealsSegmentsAndKeepsEveryRecordReadable()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        var clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new LogStoreLayout(root);
        var policy = LogStorageFixtures.Policy(maxSegmentBytes: 400);
        var sink = new JsonlSegmentSink(
            clock,
            layout,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: policy);
        try
        {
            // Act
            await sink.AppendBatchAsync(
                new[] { LogStorageFixtures.Record(1) },
                CancellationToken.None);
            await sink.AppendBatchAsync(
                new[] { LogStorageFixtures.Record(2) },
                CancellationToken.None);
            await sink.AppendBatchAsync(
                new[] { LogStorageFixtures.Record(3) },
                CancellationToken.None);
            var reader = new FileLogSegmentReader(layout, new LogStoreLeases());
            var query = new JsonlLogQuery(
                new LogStoreDescriptor(root),
                reader,
                LogStorageFixtures.Catalog(),
                clock);
            var page = query.ReadPage(new LogFilter(), null, 10);
            var sealedCount = reader.List(new LogStoreDescriptor(root)).Count(info => info.Sealed);

            // Assert
            Assert.True(sealedCount >= 2);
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

    // Test kind: contract test for the JSONL adapter only. A pending suffix
    // beyond the committed watermark is narrowed away on reopen; retrying the
    // same producer sequence is accepted because the dedupe high-water is the
    // committed prefix.
    [Fact]
    public async Task PendingSuffixBeyondTheWatermarkIsNotTreatedAsCommitted()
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
            new[] { LogStorageFixtures.Record(1, LogStorageFixtures.Start) },
            CancellationToken.None);
        sink.Dispose();
        var openFile = Directory.GetFiles(layout.SegmentsDirectory, "*.ndjson.open").Single();
        var openMetaPath = openFile + ".meta.json";
        var meta = JsonlSegmentMeta.TryParse(File.ReadAllText(openMetaPath), Path.GetFileName(openFile));
        Assert.NotNull(meta);
        var pending = LogStorageFixtures.Record(2, LogStorageFixtures.Start.AddMinutes(1));
        using (var stream = new FileStream(openFile, FileMode.Append, FileAccess.Write, FileShare.Read))
        {
            stream.Write(LogRecordJson.Serialize(pending));
            stream.WriteByte((byte)'\n');
        }

        var pendingBytes = new FileInfo(openFile).Length;
        var pendingMeta = meta with
        {
            Bytes = pendingBytes,
            Records = 2,
            PositionRuns = [new LogPositionRun(1, 2)],
            LastSequence = 2,
            LastTimestamp = pending.Timestamp,
            LastReceiptTimestamp = pending.Timestamp,
            LastPosition = 2,
        };
        File.WriteAllBytes(openMetaPath, JsonlSegmentMeta.Serialize(pendingMeta));

        // Act
        var reopened = new JsonlSegmentSink(
            clock,
            layout,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy());
        try
        {
            var beforeRetry = reopened.CommittedSequence(LogStorageFixtures.InstanceA);
            await reopened.AppendBatchAsync(
                new[] { pending },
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
            Assert.Equal(2, reopened.CommittedSequence(LogStorageFixtures.InstanceA));
            Assert.Equal(2, reopened.PublishedThrough);
            Assert.Equal([1L, 2], page.Records.Select(record => record.Sequence));
        }
        finally
        {
            reopened.Dispose();
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: contract test for the JSONL adapter only. A committed retry
    // of the same producer sequence is dropped without duplicating storage.
    [Fact]
    public async Task CommittedProducerSequenceRetryIsDroppedAndCounted()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        var counters = new LogStorageCounters();
        var sink = new JsonlSegmentSink(
            TestClocks.Fixed(LogStorageFixtures.Start),
            new LogStoreLayout(root),
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            counters: counters);
        try
        {
            // Act
            await sink.AppendBatchAsync(
                new[] { LogStorageFixtures.Record(1) },
                CancellationToken.None);
            await sink.AppendBatchAsync(
                new[] { LogStorageFixtures.Record(1) },
                CancellationToken.None);

            // Assert
            Assert.Equal(1, sink.PublishedThrough);
            Assert.Equal(1, counters.Duplicate);
        }
        finally
        {
            sink.Dispose();
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: contract test for the JSONL adapter only. A pre-commit failed
    // batch does not advance the dedupe high-water; retrying the same sequence
    // is accepted.
    [Fact]
    public async Task PreCommitFailedBatchRetryWithTheSameSequenceIsAccepted()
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
            counters: counters);
        try
        {
            await sink.AppendBatchAsync(
                new[] { LogStorageFixtures.Record(1) },
                CancellationToken.None);
            var metaPath = Directory.GetFiles(layout.SegmentsDirectory, "*.open.meta.json").Single();
            var obstacle = metaPath + ".tmp";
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
            Assert.IsType<UnauthorizedAccessException>(failure);
            Assert.Equal(2, sink.PublishedThrough);
            Assert.Equal(0, counters.Duplicate);
        }
        finally
        {
            sink.Dispose();
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: contract test for the JSONL adapter only. A missing
    // positions.state with data present retires the epoch: appends throw the
    // owned corrupt failure and a non-null cursor is expired.
    [Fact]
    public async Task MissingStateWithDataRetiresTheEpochAndRefusesAppends()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        var clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new LogStoreLayout(root);
        try
        {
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

            // Act
            var second = new JsonlSegmentSink(
                clock,
                layout,
                LogStorageFixtures.Catalog(),
                new FleetRedactor(),
                policy: LogStorageFixtures.Policy());
            var refusal = await Record.ExceptionAsync(() => second.AppendBatchAsync(
                new[] { LogStorageFixtures.Record(2) },
                CancellationToken.None).AsTask());
            var reader = new FileLogSegmentReader(layout, new LogStoreLeases());
            var query = new JsonlLogQuery(
                new LogStoreDescriptor(root),
                reader,
                LogStorageFixtures.Catalog(),
                clock);
            var nullCursor = query.ReadPage(new LogFilter(), null, 10);
            var staleCursor = query.ReadPage(new LogFilter(), new LogCursor(1), 10);

            // Assert
            Assert.IsType<LogStoreCorruptException>(refusal);
            Assert.True(File.Exists(layout.RetiredPath));
            Assert.Equal(LogPageStatus.Available, nullCursor.Status);
            Assert.Empty(nullCursor.Records);
            Assert.Equal(LogPageStatus.Expired, staleCursor.Status);
            second.Dispose();
        }
        finally
        {
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: contract test for the JSONL adapter only. A missing store is
    // an empty available page for a null cursor and expired above the fresh
    // watermark.
    [Fact]
    public void MissingStoreIsEmptyAndAnAboveWatermarkCursorIsExpired()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        var layout = new LogStoreLayout(root);
        var clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var reader = new FileLogSegmentReader(layout, new LogStoreLeases());
        var query = new JsonlLogQuery(
            new LogStoreDescriptor(root),
            reader,
            LogStorageFixtures.Catalog(),
            clock);
        try
        {
            // Act
            var empty = query.ReadPage(new LogFilter(), null, 10);
            var above = query.ReadPage(new LogFilter(), new LogCursor(5), 10);

            // Assert
            Assert.Equal(LogPageStatus.Available, empty.Status);
            Assert.Equal(LogPageStatus.Expired, above.Status);
            Assert.False(Directory.Exists(Path.Combine(root, "segments")));
        }
        finally
        {
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: contract test for the JSONL adapter only. A query observes a
    // state advance even when it collected the older metadata view first: the
    // state watermark is the authority, and the published record is readable.
    [Fact]
    public void StateWatermarkIsReadBeforeMetadataAndIsNotHidden()
    {
        // Arrange
        using var harness = new JsonlStorageContract();
        harness.Append([LogStorageFixtures.Record(1)]);
        var info = harness.Reader.List(new LogStoreDescriptor("")).Single();
        var olderMeta = harness.Reader.ReadMeta(info);

        // Act
        harness.Append([LogStorageFixtures.Record(2)]);
        var page = harness.Query(new LogFilter(), olderMeta is null ? null : new LogCursor(1), 10);
        var noCursor = harness.Query(new LogFilter(), null, 10);

        // Assert
        Assert.NotNull(olderMeta);
        Assert.Equal(2, harness.PublishedThrough);
        Assert.Equal([1L, 2], noCursor.Records.Select(record => record.Sequence));
        Assert.Equal([2L], page.Records.Select(record => record.Sequence));
    }
}

/// <summary>Test kind: contract tests for epoch-bound cursors and dedupe.</summary>
public sealed class LogStorageEpochContractTests
{
    // Test kind: contract test for the JSONL adapter only. A cursor from a
    // retired root must never be reinterpreted in the new root's position
    // space.
    [Fact]
    public async Task CursorFromARetiredRootIsExpiredInANewEpoch()
    {
        // Arrange
        var clock = TestClocks.Fixed(LogStorageFixtures.Start);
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
        var oldCursor = firstQuery.ReadPage(new LogFilter(), null, 2).Next;
        firstSink.Dispose();
        File.Delete(firstLayout.PositionsStatePath);
        using (var retired = new JsonlSegmentSink(
            clock,
            firstLayout,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy()))
        {
        }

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
            var stale = secondQuery.ReadPage(new LogFilter(), oldCursor, 10);
            var fresh = secondQuery.ReadPage(new LogFilter(), null, 10);

            // Assert
            Assert.NotNull(oldCursor);
            Assert.Equal(LogPageStatus.Expired, stale.Status);
            Assert.Empty(stale.Records);
            Assert.Equal(LogPageStatus.Available, fresh.Status);
            Assert.Equal(3, fresh.Records.Count);
        }
        finally
        {
            secondSink.Dispose();
            LogStorageFixtures.DeleteQuietly(firstRoot);
            LogStorageFixtures.DeleteQuietly(secondRoot);
        }
    }

    // Test kind: contract test. A cursor exactly at the retention floor
    // paginates normally and returns every retained record above it.
    [Theory]
    [InlineData("jsonl")]
    [InlineData("memory")]
    public void CursorAtTheRetentionFloorReturnsRetainedRecords(string kind)
    {
        // Arrange
        using var store = StorageContracts.Create(kind);
        var start = LogStorageFixtures.Start;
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
        var page = store.Query(new LogFilter(), new LogCursor(store.RetentionFloor), 10);

        // Assert
        Assert.Equal(1, store.RetentionFloor);
        Assert.Equal([2L, 4], page.Records.Select(record => record.Sequence));
        Assert.Equal(LogPageStatus.Available, page.Status);
    }

    // Test kind: contract test for the JSONL adapter only. A pre-commit failed
    // batch neither advances the committed sequence nor leaks an allocated
    // position; the retry is accepted exactly once.
    [Fact]
    public async Task PreCommitFailureKeepsTheCommittedSequenceAndAcceptsTheRetry()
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
            var obstacle = layout.PositionsStatePath + ".tmp";
            Directory.CreateDirectory(obstacle);
            var failure = await Record.ExceptionAsync(() => sink.AppendBatchAsync(
                new[] { LogStorageFixtures.Record(2) },
                CancellationToken.None).AsTask());
            Directory.Delete(obstacle);
            var afterFailure = sink.CommittedSequence(LogStorageFixtures.InstanceA);

            // Act
            await sink.AppendBatchAsync(
                new[] { LogStorageFixtures.Record(2) },
                CancellationToken.None);
            await sink.AppendBatchAsync(
                new[] { LogStorageFixtures.Record(2) },
                CancellationToken.None);

            // Assert
            Assert.NotNull(failure);
            Assert.Equal(1, afterFailure);
            Assert.Equal(2, sink.CommittedSequence(LogStorageFixtures.InstanceA));
            Assert.Equal(2, sink.PublishedThrough);
            Assert.Equal(1, counters.Duplicate);
        }
        finally
        {
            sink.Dispose();
            LogStorageFixtures.DeleteQuietly(root);
        }
    }
}
