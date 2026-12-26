using System.Text;
using OcFleet.Core.Logging;
using OcFleet.Diagnostics;
using OcFleet.Diagnostics.LogStorage;

namespace OcFleet.Tests;

/// <summary>
/// Collaboration tests for the read-only query over a fake segment reader,
/// the sink over an owned fake layout/lock seam, the composition root, and
/// state-based tests for the path, lock, durability, lease, and counter
/// adapters. Readback semantics themselves are contract-tested.
/// </summary>
public sealed class LogStorageCollaborationTests
{
    // Test kind: collaboration test. The query must read committed state
    // before any segment metadata and send only read messages.
    [Fact]
    public void QueryReadsStateBeforeMetadataAndSendsOnlyReadMessages()
    {
        // Arrange
        var reader = new FakeLogSegmentReader
        {
            State = new LogPositionState(4, 0, "epoch", Retired: false),
        };
        (LogSegmentInfo Info, LogSegmentMeta Meta, byte[] Bytes) first = FakeSegment("engine-a.ndjson", [(1, LogStorageFixtures.Record(1))]);
        (LogSegmentInfo Info, LogSegmentMeta Meta, byte[] Bytes) second = FakeSegment("engine-b.ndjson", [(2, LogStorageFixtures.Record(2))]);
        reader.Segments.Add(first.Info);
        reader.Segments.Add(second.Info);
        reader.Metas[first.Info.FileName] = first.Meta;
        reader.Metas[second.Info.FileName] = second.Meta;
        reader.Files[first.Info.FileName] = first.Bytes;
        reader.Files[second.Info.FileName] = second.Bytes;
        JsonlLogQuery query = Query(reader);

        // Act
        LogPage page = query.ReadPage(new LogFilter(), null, 10);

        // Assert
        Assert.Equal(2, page.Records.Count);
        Assert.Equal("state", reader.Calls[0]);
        Assert.Equal("list", reader.Calls[1]);
        Assert.Equal("state", reader.Calls[2]);
        Assert.StartsWith("meta:", reader.Calls[3], StringComparison.Ordinal);
        Assert.All(
            reader.Calls,
            call => Assert.True(
                call.StartsWith("state", StringComparison.Ordinal)
                || call.StartsWith("list", StringComparison.Ordinal)
                || call.StartsWith("meta:", StringComparison.Ordinal)
                || call.StartsWith("open:", StringComparison.Ordinal),
                call));
    }

    // Test kind: collaboration test. The query merges interleaved durable
    // positions in ascending order and pages without duplicates.
    [Fact]
    public void QueryMergesInterleavedPositionsAcrossSegments()
    {
        // Arrange
        var reader = new FakeLogSegmentReader
        {
            State = new LogPositionState(4, 0, "epoch", Retired: false),
        };
        (LogSegmentInfo Info, LogSegmentMeta Meta, byte[] Bytes) first = FakeSegment(
            "engine-a.ndjson",
            [(1, LogStorageFixtures.Record(1)), (3, LogStorageFixtures.Record(3))]);
        (LogSegmentInfo Info, LogSegmentMeta Meta, byte[] Bytes) second = FakeSegment(
            "engine-b.ndjson",
            [(2, LogStorageFixtures.Record(2)), (4, LogStorageFixtures.Record(4))]);
        reader.Segments.Add(first.Info);
        reader.Segments.Add(second.Info);
        reader.Metas[first.Info.FileName] = first.Meta;
        reader.Metas[second.Info.FileName] = second.Meta;
        reader.Files[first.Info.FileName] = first.Bytes;
        reader.Files[second.Info.FileName] = second.Bytes;
        JsonlLogQuery query = Query(reader);

        // Act
        LogPage page = query.ReadPage(new LogFilter(), null, 10);

        // Assert
        Assert.Equal([1L, 2, 3, 4], page.Records.Select(record => record.Sequence));
        Assert.Equal(4, page.Next!.Value.Position);
        Assert.Equal(LogPageStatus.Available, page.Status);
    }

    // Test kind: collaboration test. A transient rename race is retried once,
    // then reported as the owned busy status rather than an exception.
    [Fact]
    public void QueryRetriesOneRenameRaceThenReportsBusy()
    {
        // Arrange
        var reader = new FakeLogSegmentReader
        {
            State = new LogPositionState(1, 0, "epoch", Retired: false),
            FailOpenCount = 2,
        };
        (LogSegmentInfo Info, LogSegmentMeta Meta, byte[] Bytes) segment = FakeSegment("engine-a.ndjson", [(1, LogStorageFixtures.Record(1))]);
        reader.Segments.Add(segment.Info);
        reader.Metas[segment.Info.FileName] = segment.Meta;
        reader.Files[segment.Info.FileName] = segment.Bytes;
        JsonlLogQuery query = Query(reader);

        // Act
        LogPage page = query.ReadPage(new LogFilter(), null, 10);

        // Assert
        Assert.Equal(LogPageStatus.Busy, page.Status);
    }

    // Test kind: collaboration test. A retention pass that deletes segments
    // after the first state read raises the floor before the query re-reads
    // state, so a cursor below the new floor is expired.
    [Fact]
    public void QueryReReadsStateAfterListingAndExpiresABelowFloorCursor()
    {
        // Arrange
        var oldState = new LogPositionState(2, 0, "epoch", Retired: false);
        var newState = new LogPositionState(2, 1, "epoch", Retired: false);
        var inner = new FakeLogSegmentReader { State = oldState };
        (LogSegmentInfo Info, LogSegmentMeta Meta, byte[] Bytes) retained = FakeSegment("retained.ndjson", [(2, LogStorageFixtures.Record(2))]);
        inner.Segments.Add(retained.Info);
        inner.Metas[retained.Info.FileName] = retained.Meta;
        inner.Files[retained.Info.FileName] = retained.Bytes;
        var reader = new StateRaceReader(inner, newState);

        // Act
        LogPage page = Query(reader).ReadPage(new LogFilter(), new LogCursor(0, "epoch"), 10);

        // Assert
        Assert.Equal(LogPageStatus.Expired, page.Status);
        Assert.Empty(page.Records);
        Assert.Equal(2, inner.Calls.Count(call => call == "state"));
    }

    // Test kind: collaboration test. A reader IO failure maps to unavailable.
    [Fact]
    public void QueryMapsReaderFailureToUnavailable()
    {
        // Arrange
        var reader = new FakeLogSegmentReader { FailList = true };
        JsonlLogQuery query = Query(reader);

        // Act
        LogPage page = query.ReadPage(new LogFilter(), null, 10);

        // Assert
        Assert.Equal(LogPageStatus.Unavailable, page.Status);
    }

    // Test kind: collaboration test. A state read failure also maps to
    // unavailable and is never treated as an empty store.
    [Fact]
    public void QueryMapsStateFailureToUnavailable()
    {
        // Arrange
        var reader = new FakeLogSegmentReader { FailState = true };
        JsonlLogQuery query = Query(reader);

        // Act
        LogPage page = query.ReadPage(new LogFilter(), null, 10);

        // Assert
        Assert.Equal(LogPageStatus.Unavailable, page.Status);
    }

    // Test kind: collaboration test. A corrupt or incomplete segment is
    // skipped while other segments remain available.
    [Fact]
    public void QuerySkipsCorruptAndIncompleteSegments()
    {
        // Arrange
        var reader = new FakeLogSegmentReader
        {
            State = new LogPositionState(3, 0, "epoch", Retired: false),
        };
        var corrupt = new LogSegmentInfo("bad.ndjson", Sealed: true);
        reader.Segments.Add(corrupt);
        reader.Metas[corrupt.FileName] = null;
        var incomplete = new LogSegmentInfo("partial.ndjson", Sealed: true);
        reader.Segments.Add(incomplete);
        reader.Metas[incomplete.FileName] = FakeSegment(
            "partial.ndjson",
            [(2, LogStorageFixtures.Record(2))]).Meta with
        { Complete = false };
        (LogSegmentInfo Info, LogSegmentMeta Meta, byte[] Bytes) healthy = FakeSegment("ok.ndjson", [(3, LogStorageFixtures.Record(3))]);
        reader.Segments.Add(healthy.Info);
        reader.Metas[healthy.Info.FileName] = healthy.Meta;
        reader.Files[healthy.Info.FileName] = healthy.Bytes;
        JsonlLogQuery query = Query(reader);

        // Act
        LogPage page = query.ReadPage(new LogFilter(), null, 10);

        // Assert
        Assert.Single(page.Records);
        Assert.Equal(3, page.Records[0].Sequence);
        Assert.Equal(LogPageStatus.Available, page.Status);
    }

    // Test kind: collaboration test. A retired epoch returns an empty page for
    // a null cursor and expired for any cursor that could belong to the old
    // epoch.
    [Fact]
    public void QueryReportsARetiredEpochAsExpiredForCursors()
    {
        // Arrange
        var reader = new FakeLogSegmentReader
        {
            State = new LogPositionState(7, 2, "old", Retired: true),
        };
        JsonlLogQuery query = Query(reader);

        // Act
        LogPage empty = query.ReadPage(new LogFilter(), null, 10);
        LogPage expired = query.ReadPage(new LogFilter(), new LogCursor(0), 10);

        // Assert
        Assert.Equal(LogPageStatus.Available, empty.Status);
        Assert.Empty(empty.Records);
        Assert.Equal(LogPageStatus.Expired, expired.Status);
    }

    // Test kind: collaboration test. State present with no segments is an
    // empty store; state absent with segments is unavailable.
    [Fact]
    public void QueryDistinguishesAnEmptyStoreFromCorruptState()
    {
        // Arrange
        var emptyReader = new FakeLogSegmentReader
        {
            State = new LogPositionState(0, 0, "epoch", Retired: false),
        };
        var corruptReader = new FakeLogSegmentReader { State = null };
        (LogSegmentInfo Info, LogSegmentMeta Meta, byte[] Bytes) segment = FakeSegment("engine-a.ndjson", [(1, LogStorageFixtures.Record(1))]);
        corruptReader.Segments.Add(segment.Info);

        // Act
        LogPage empty = Query(emptyReader).ReadPage(new LogFilter(), null, 10);
        LogPage unavailable = Query(corruptReader).ReadPage(new LogFilter(), null, 10);

        // Assert
        Assert.Equal(LogPageStatus.Available, empty.Status);
        Assert.Equal(LogPageStatus.Unavailable, unavailable.Status);
    }

    // Test kind: collaboration test. A missing directory yields an empty
    // available page and the cursor checks still distinguish a fresh root.
    [Fact]
    public void QueryTreatsAMissingStoreAsEmptyAndExpiresAnAboveWatermarkCursor()
    {
        // Arrange
        var reader = new FakeLogSegmentReader();
        JsonlLogQuery query = Query(reader);

        // Act
        LogPage empty = query.ReadPage(new LogFilter(), null, 10);
        LogPage above = query.ReadPage(new LogFilter(), new LogCursor(5), 10);

        // Assert
        Assert.Equal(LogPageStatus.Available, empty.Status);
        Assert.Empty(empty.Records);
        Assert.Equal(LogPageStatus.Expired, above.Status);
    }

    // Test kind: collaboration test. The composition root wires the owned
    // adapters over one layout and releases the lock on dispose.
    [Fact]
    public async Task CompositionWiresTheStoreAndReleasesTheWriterLock()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
        try
        {
            LogStoreComponents components = LogStoreComposition.Create(
                root,
                clock,
                LogStorageFixtures.Catalog(),
                new FleetRedactor(),
                LogStorageFixtures.Policy());
            await components.Sink.AppendBatchAsync(
                new[] { LogStorageFixtures.Record(1) },
                CancellationToken.None);
            LogPage page = components.Query.ReadPage(new LogFilter(), null, 10);

            // Act
            components.Dispose();
            LogStoreComponents second = LogStoreComposition.Create(
                root,
                clock,
                LogStorageFixtures.Catalog(),
                new FleetRedactor(),
                LogStorageFixtures.Policy());

            // Assert
            Assert.Single(page.Records);
            Assert.Equal(Path.GetFullPath(root), components.Layout.Root);
            Assert.NotNull(second.Reader);
            Assert.NotNull(second.Maintenance);
            second.Dispose();
        }
        finally
        {
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: collaboration test. The sink writes through the injected
    // layout and lock seam and reports identity/slot state.
    [Fact]
    public async Task SinkUsesTheInjectedLayoutAndFakeLock()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        var layout = new TestStoreLayout(root);
        using var lockLease = new FakeLogStoreLock();
        var sink = new JsonlSegmentSink(
            TestClocks.Fixed(LogStorageFixtures.Start),
            layout,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            lockLease,
            LogStorageFixtures.Policy());
        try
        {
            // Act
            await sink.AppendBatchAsync(
                new[] { LogStorageFixtures.Record(1) },
                CancellationToken.None);

            // Assert
            Assert.Equal(1, sink.ActiveIdentityCount);
            Assert.Contains(LogStorageFixtures.InstanceA, sink.ActiveIdentities);
            Assert.Equal(1, sink.PublishedThrough);
            Assert.Equal(32, sink.Epoch.Length);
        }
        finally
        {
            sink.Dispose();
            LogStorageFixtures.DeleteQuietly(root);
        }

        Assert.True(lockLease.Disposed);
    }

    // Test kind: state-based unit test of the platform path resolver.
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void DefaultRootFollowsThePlatform(bool windows, bool macOS)
    {
        // Arrange
        var home = Path.Combine(Path.GetTempPath(), "home");
        var xdg = Path.Combine(Path.GetTempPath(), "xdg");

        // Act
        var root = LogStoreLayout.ResolveRoot(home, xdg, windows, macOS);

        // Assert
        if (windows)
        {
            Assert.EndsWith(Path.Combine("oc-fleet", "logging"), root, StringComparison.Ordinal);
        }
        else if (macOS)
        {
            Assert.Equal(
                Path.Combine(home, "Library", "Application Support", "oc-fleet", "logging"),
                root);
        }
        else
        {
            Assert.Equal(Path.Combine(xdg, "oc-fleet", "logging"), root);
        }
    }

    // Test kind: state-based unit test of the Linux fallback.
    [Fact]
    public void LinuxWithoutXdgUsesTheLocalStateHome()
    {
        // Arrange
        var home = Path.Combine(Path.GetTempPath(), "home");

        // Act
        var root = LogStoreLayout.ResolveRoot(home, null, windows: false, macOS: false);

        // Assert
        Assert.Equal(Path.Combine(home, ".local", "state", "oc-fleet", "logging"), root);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void LayoutRejectsAnEmptyHomeOrRoot(int invalidCase)
    {
        // Act
        Exception failure = Record.Exception(() => InvalidLayout(invalidCase));

        // Assert
        Assert.IsType<ArgumentException>(failure);
    }

    private static object InvalidLayout(int invalidCase)
    {
        return invalidCase switch
        {
            0 => LogStoreLayout.ResolveRoot("", null, windows: false, macOS: false),
            1 => new LogStoreLayout(""),
            2 => new LogStoreLayout(" "),
            _ => throw new ArgumentOutOfRangeException(nameof(invalidCase)),
        };
    }

    // Test kind: state-based unit test. Directory creation is writer-only and
    // the explicit platform flag makes both permission decisions testable.
    [Fact]
    public void LayoutCreatesOwnerOnlyDirectories()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        try
        {
            var layout = new LogStoreLayout(root, windows: false);
            var windowsLayout = new LogStoreLayout(root, windows: true);

            // Act
            layout.EnsureCreated();
            windowsLayout.EnsureCreated();
            UnixFileMode mode = OperatingSystem.IsWindows()
                ? UnixFileMode.UserRead
                : File.GetUnixFileMode(layout.SegmentsDirectory);

            // Assert
            Assert.True(Directory.Exists(layout.SegmentsDirectory));
            Assert.Equal(
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                mode & (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute));
            Assert.Equal(Path.Combine(root, "segments"), layout.SegmentsDirectory);
            Assert.Equal(Path.Combine(root, "positions.state"), layout.PositionsStatePath);
            Assert.Equal(Path.Combine(root, "collector.lock"), layout.LockPath);
            Assert.Equal(Path.Combine(root, "retired"), layout.RetiredPath);
            Assert.Equal(Path.GetFullPath(root), layout.Root);
        }
        finally
        {
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: state-based unit test.
    [Fact]
    public void RestrictFileAppliesUserOnlyMode()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        try
        {
            var layout = new LogStoreLayout(root, windows: false);
            var path = Path.Combine(root, "file");
            File.WriteAllText(path, "x");

            // Act
            layout.RestrictFile(path);
            LogStoreLayout.SetOwnerOnly(path, windows: true, directory: false);

            // Assert
            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(
                    UnixFileMode.UserRead | UnixFileMode.UserWrite,
                    File.GetUnixFileMode(path)
                    & (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute));
            }
        }
        finally
        {
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: state-based unit test of the exclusive lock seam.
    [Fact]
    public void LockRejectsASecondWriterAndReleasesOnDispose()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        var layout = new LogStoreLayout(root, windows: false);
        layout.EnsureCreated();
        var lease = LogStoreLock.Acquire(layout);
        try
        {
            // Act
            Exception busy = Record.Exception(() => LogStoreLock.Acquire(layout));

            // Assert
            Assert.IsType<LogStoreBusyException>(busy);
            Assert.Equal(layout.LockPath, lease.LockPath);
        }
        finally
        {
            lease.Dispose();
        }

        using var second = LogStoreLock.Acquire(layout);
        Assert.NotNull(second);
    }

    // Test kind: state-based unit test of the lease registry.
    [Fact]
    public void LeasesPinAndUnpinSegments()
    {
        // Arrange
        var leases = new LogStoreLeases();
        IDisposable first = leases.AcquireShared("a.ndjson");
        IDisposable second = leases.AcquireShared("a.ndjson");

        // Act
        var pinned = leases.IsPinned("a.ndjson");
        first.Dispose();
        DisposeAgain(first);

        var stillPinned = leases.IsPinned("a.ndjson");
        second.Dispose();
        var free = leases.IsPinned("a.ndjson");

        // Assert
        Assert.True(pinned);
        Assert.True(stillPinned);
        Assert.False(free);
    }

    private static void DisposeAgain(IDisposable disposable) => disposable.Dispose();

    // Test kind: state-based unit test.
    [Fact]
    public void StorageCountersSnapshotEveryDecision()
    {
        // Arrange
        var counters = new LogStorageCounters();

        // Act
        counters.RecordRevalidated();
        counters.RecordDuplicate();
        counters.RecordIdentityRejected();
        counters.RecordPressure();
        counters.RecordPinnedRetention();
        counters.RecordCorruptSegment();
        counters.RecordPostCommitFailure();

        // Assert
        LogStorageCounterSnapshot snapshot = counters.Snapshot();
        Assert.Equal(1, snapshot.Revalidated);
        Assert.Equal(1, snapshot.Duplicate);
        Assert.Equal(1, snapshot.IdentityRejected);
        Assert.Equal(1, snapshot.Pressure);
        Assert.Equal(1, snapshot.PinnedRetention);
        Assert.Equal(1, snapshot.CorruptSegments);
        Assert.Equal(1, snapshot.PostCommitFailure);
        Assert.Equal(snapshot, counters.Snapshot());
    }

    // Test kind: state-based unit test of the durability seam.
    [Fact]
    public void DirectoryFlushIsANoOpOnWindowsAndFlushesOnUnix()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        try
        {
            // Act
            LogStoreDurability.FsyncDirectory(root, windows: true);
            LogStoreDurability.FsyncDirectory(root, windows: false);

            // Assert
            Assert.True(Directory.Exists(root));
        }
        finally
        {
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    private static JsonlLogQuery Query(ILogSegmentReader reader) => new(
        new LogStoreDescriptor("fake"),
        reader,
        LogStorageFixtures.Catalog(),
        TestClocks.Fixed(LogStorageFixtures.Start));

    private static (LogSegmentInfo Info, LogSegmentMeta Meta, byte[] Bytes) FakeSegment(
        string fileName,
        IReadOnlyList<(long Position, LogRecord Record)> entries)
    {
        LogPositionRun[] runs = entries
            .Select(entry => new LogPositionRun(entry.Position, 1))
            .ToArray();
        var bytes = new MemoryStream();
        foreach ((long Position, LogRecord Record) entry in entries)
        {
            var line = Encoding.UTF8.GetBytes(LogRecordJson.SerializeToString(entry.Record) + "\n");
            bytes.Write(line);
        }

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
        return (
            new LogSegmentInfo(fileName, Sealed: true),
            meta,
            bytes.ToArray());
    }

    private sealed class TestStoreLayout(string root) : ILogStoreLayout
    {
        public string Root { get; } = root;

        public string SegmentsDirectory { get; } = Path.Combine(root, "segments");

        public string PositionsStatePath { get; } = Path.Combine(root, "positions.state");

        public string LockPath { get; } = Path.Combine(root, "collector.lock");

        public string RetiredPath { get; } = Path.Combine(root, "retired");
    }

    private sealed class StateRaceReader(
        FakeLogSegmentReader inner,
        LogPositionState afterList) : ILogSegmentReader
    {
        public IReadOnlyList<LogSegmentInfo> List(LogStoreDescriptor store)
        {
            IReadOnlyList<LogSegmentInfo> listed = inner.List(store);
            inner.State = afterList;
            return listed;
        }

        public Stream OpenRead(LogSegmentInfo segment) => inner.OpenRead(segment);

        public LogSegmentMeta? ReadMeta(LogSegmentInfo segment) => inner.ReadMeta(segment);

        public LogPositionState? ReadState(LogStoreDescriptor store) => inner.ReadState(store);
    }
}
