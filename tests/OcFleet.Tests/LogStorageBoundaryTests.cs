using OcFleet.Core.Logging;
using OcFleet.Diagnostics;
using OcFleet.Diagnostics.LogStorage;

namespace OcFleet.Tests;

/// <summary>
/// True external-boundary tests over a real temporary directory and real
/// files. They cover only OS/filesystem/process-death behavior: torn tails,
/// one-sided seal pairs, retirement markers, writer exclusion, permissions,
/// reader leases, and reopen. Readback, pagination, and floor arithmetic stay
/// in the contract suite.
/// </summary>
public sealed class LogStorageBoundaryTests
{
    // Test kind: true external-boundary integration test. A torn partial line
    // is truncated to the durable metadata prefix on reopen.
    [Fact]
    public async Task TornTailIsTruncatedToTheDurableMetaPrefix()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new LogStoreLayout(root);
        try
        {
            JsonlSegmentSink sink = CreateSink(clock, layout);
            await sink.AppendBatchAsync(
                new[] { LogStorageFixtures.Record(1), LogStorageFixtures.Record(2) },
                CancellationToken.None);
            sink.Dispose();
            var openFile = Directory.GetFiles(layout.SegmentsDirectory, "*.ndjson.open").Single();
            var metaPath = openFile + ".meta.json";
            LogSegmentMeta? meta = JsonlSegmentMeta.TryParse(await File.ReadAllTextAsync(metaPath), Path.GetFileName(openFile));
            Assert.NotNull(meta);
            await using (var stream = new FileStream(openFile, FileMode.Append, FileAccess.Write, FileShare.Read))
            {
                stream.Write("{\"v\":1,\"ts\":"u8);
            }

            // Act
            using JsonlSegmentSink reopened = CreateSink(clock, layout);
            var truncated = new FileInfo(openFile).Length;

            // Assert
            Assert.Equal(meta.Bytes, truncated);
            Assert.Equal(2, reopened.PublishedThrough);
        }
        finally
        {
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: true external-boundary integration test. A double crash leaves
    // a narrowed durable meta and a longer file; reopen completes the truncate
    // and never exposes file < meta.bytes for a published segment.
    [Fact]
    public async Task DoubleCrashWithNarrowedMetaAndLongerFileCompletesTheTruncate()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new LogStoreLayout(root);
        try
        {
            JsonlSegmentSink sink = CreateSink(clock, layout);
            await sink.AppendBatchAsync(
                new[] { LogStorageFixtures.Record(1), LogStorageFixtures.Record(2) },
                CancellationToken.None);
            sink.Dispose();
            var openFile = Directory.GetFiles(layout.SegmentsDirectory, "*.ndjson.open").Single();
            var metaPath = openFile + ".meta.json";
            LogSegmentMeta? meta = JsonlSegmentMeta.TryParse(await File.ReadAllTextAsync(metaPath), Path.GetFileName(openFile));
            Assert.NotNull(meta);
            LogRecord pending = LogStorageFixtures.Record(3, LogStorageFixtures.Start.AddMinutes(1));
            await using (var stream = new FileStream(openFile, FileMode.Append, FileAccess.Write, FileShare.Read))
            {
                await stream.WriteAsync(LogRecordJson.Serialize(pending));
                stream.WriteByte((byte)'\n');
            }

            var pendingBytes = new FileInfo(openFile).Length;
            LogSegmentMeta pendingMeta = meta with
            {
                Bytes = pendingBytes,
                Records = 3,
                PositionRuns = [new LogPositionRun(1, 3)],
                LastSequence = 3,
                LastTimestamp = pending.Timestamp,
                LastReceiptTimestamp = pending.Timestamp,
                LastPosition = 3,
            };
            await File.WriteAllBytesAsync(metaPath, JsonlSegmentMeta.Serialize(pendingMeta));
            var narrowedBytes = LogStorageFixtures.LineOffset(openFile, 2);
            LogSegmentMeta narrowed = meta with { Bytes = narrowedBytes };
            await File.WriteAllBytesAsync(metaPath, JsonlSegmentMeta.Serialize(narrowed));
            Assert.True(new FileInfo(openFile).Length > narrowedBytes);

            // Act
            using JsonlSegmentSink reopened = CreateSink(clock, layout);
            var after = new FileInfo(openFile).Length;

            // Assert
            Assert.Equal(narrowedBytes, after);
            Assert.Equal(2, reopened.PublishedThrough);
        }
        finally
        {
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: true external-boundary integration test. A crash between the
    // open -> sealed rename and the sealed meta rename is completed from either
    // the sealed meta temp or the intact active meta.
    [Fact]
    public async Task OneSidedSealPairIsCompletedOnReopen()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new LogStoreLayout(root);
        try
        {
            JsonlSegmentSink sink = CreateSink(clock, layout);
            await sink.AppendBatchAsync(
                new[] { LogStorageFixtures.Record(1), LogStorageFixtures.Record(2) },
                CancellationToken.None);
            sink.Dispose();
            var openFile = Directory.GetFiles(layout.SegmentsDirectory, "*.ndjson.open").Single();
            var openMeta = openFile + ".meta.json";
            var sealedFile = openFile[..^".open".Length];
            var sealedMeta = sealedFile + ".meta.json";
            var tempMeta = sealedMeta + ".tmp";
            LogSegmentMeta? parsed = JsonlSegmentMeta.TryParse(await File.ReadAllTextAsync(openMeta), Path.GetFileName(openFile));
            Assert.NotNull(parsed);
            File.Move(openFile, sealedFile);
            LogSegmentMeta completed = parsed with
            {
                File = Path.GetFileName(sealedFile),
                State = LogSegmentStates.Sealed,
                Complete = true,
            };
            await File.WriteAllBytesAsync(tempMeta, JsonlSegmentMeta.Serialize(completed));

            // Act
            using JsonlSegmentSink reopened = CreateSink(clock, layout);

            // Assert
            Assert.True(File.Exists(sealedMeta));
            Assert.False(File.Exists(openMeta));
            Assert.False(File.Exists(tempMeta));
            Assert.Equal(2, reopened.PublishedThrough);
        }
        finally
        {
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: true external-boundary integration test. A crash after the
    // sealed meta is published but before the data rename leaves the active
    // segment readable and the orphan sidecar is swept on reopen.
    [Fact]
    public async Task CrashBetweenSealedMetaAndDataRenameKeepsTheActiveSegment()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new LogStoreLayout(root);
        try
        {
            JsonlSegmentSink sink = CreateSink(clock, layout);
            await sink.AppendBatchAsync(
                new[] { LogStorageFixtures.Record(1) },
                CancellationToken.None);
            sink.Dispose();
            var openFile = Directory.GetFiles(layout.SegmentsDirectory, "*.ndjson.open").Single();
            var openMeta = openFile + ".meta.json";
            var sealedFile = openFile[..^".open".Length];
            var sealedMeta = sealedFile + ".meta.json";
            LogSegmentMeta? parsed = JsonlSegmentMeta.TryParse(
                await File.ReadAllTextAsync(openMeta),
                Path.GetFileName(openFile));
            Assert.NotNull(parsed);
            await File.WriteAllBytesAsync(
                sealedMeta,
                JsonlSegmentMeta.Serialize(parsed with
                {
                    File = Path.GetFileName(sealedFile),
                    State = LogSegmentStates.Sealed,
                    Complete = true,
                }));

            // Act
            using JsonlSegmentSink reopened = CreateSink(clock, layout);
            var reader = new FileLogSegmentReader(layout, new LogStoreLeases());
            var query = new JsonlLogQuery(
                new LogStoreDescriptor(root),
                reader,
                LogStorageFixtures.Catalog(),
                clock);
            LogPage page = query.ReadPage(new LogFilter(), null, 10);

            // Assert
            Assert.True(File.Exists(openFile));
            Assert.False(File.Exists(sealedFile));
            Assert.False(File.Exists(sealedMeta));
            Assert.Single(page.Records);
        }
        finally
        {
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: true external-boundary integration test. The retired marker is
    // durable on a real directory and a fresh reader observes the retired flag.
    [Fact]
    public async Task CorruptStatePublishesTheRetirementMarker()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new LogStoreLayout(root);
        try
        {
            JsonlSegmentSink sink = CreateSink(clock, layout);
            await sink.AppendBatchAsync(
                new[] { LogStorageFixtures.Record(1) },
                CancellationToken.None);
            sink.Dispose();
            File.Delete(layout.PositionsStatePath);

            // Act
            using JsonlSegmentSink reopened = CreateSink(clock, layout);
            var reader = new FileLogSegmentReader(layout, new LogStoreLeases());
            LogPositionState? state = reader.ReadState(new LogStoreDescriptor(root));

            // Assert
            Assert.True(File.Exists(layout.RetiredPath));
            Assert.NotNull(state);
            Assert.True(state.Retired);
            Assert.True(reopened.IsRetired);
        }
        finally
        {
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: true external-boundary integration test.
    [Fact]
    public void TwoWritersCannotOpenTheSameStore()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new LogStoreLayout(root);
        JsonlSegmentSink first = CreateSink(clock, layout);
        try
        {
            // Act
            Exception busy = Record.Exception(() => CreateSink(clock, layout));

            // Assert
            Assert.IsType<LogStoreBusyException>(busy);
        }
        finally
        {
            first.Dispose();
        }

        using JsonlSegmentSink second = CreateSink(clock, layout);
        LogStorageFixtures.DeleteQuietly(root);
    }

    // Test kind: true external-boundary integration test. A read-only segment
    // directory blocks the writer while queries keep working read-only.
    [Fact]
    public async Task ReadOnlySegmentsBlockTheWriterButNotTheReader()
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
        JsonlSegmentSink? sink = null;
        try
        {
            sink = CreateSink(clock, layout);
            await sink.AppendBatchAsync(
                new[] { LogStorageFixtures.Record(1) },
                CancellationToken.None);
            File.SetUnixFileMode(
                layout.SegmentsDirectory,
                UnixFileMode.UserRead | UnixFileMode.UserExecute);

            // Act
            Exception failure = await Record.ExceptionAsync(() => sink.AppendBatchAsync(
                new[] { LogStorageFixtures.Record(2) },
                CancellationToken.None).AsTask());
            var reader = new FileLogSegmentReader(layout, new LogStoreLeases());
            var query = new JsonlLogQuery(
                new LogStoreDescriptor(root),
                reader,
                LogStorageFixtures.Catalog(),
                clock);
            LogPage page = query.ReadPage(new LogFilter(), null, 10);

            // Assert
            Assert.NotNull(failure);
            Assert.Single(page.Records);
            Assert.Equal(LogPageStatus.Available, page.Status);
        }
        finally
        {
            File.SetUnixFileMode(
                layout.SegmentsDirectory,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            sink?.Dispose();
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: true external-boundary integration test.
    [Fact]
    public async Task RetentionSkipsAPinnedSegment()
    {
        // Arrange
        using var session = new RetentionLeaseSession();

        // Act
        await session.Sink.ApplyRetentionAsync(CancellationToken.None);

        // Assert
        Assert.True(File.Exists(session.PinnedPath));
    }

    // Test kind: true external-boundary integration test.
    [Fact]
    public async Task RetentionDeletesTheSegmentAfterTheReaderReleasesIt()
    {
        // Arrange
        using var session = new RetentionLeaseSession();
        await session.Sink.ApplyRetentionAsync(CancellationToken.None);
        await session.Pin.DisposeAsync();

        // Act
        await session.Sink.ApplyRetentionAsync(CancellationToken.None);

        // Assert
        Assert.False(File.Exists(session.PinnedPath));
        Assert.Equal(1, session.Sink.RetentionFloor);
    }

    // Test kind: true external-boundary integration test. Reopen never reuses a
    // published position and never duplicates a line in a segment.
    [Fact]
    public async Task ReopenDoesNotReuseAPositionOrDuplicateALine()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new LogStoreLayout(root);
        try
        {
            JsonlSegmentSink first = CreateSink(clock, layout);
            await first.AppendBatchAsync(
                new[] { LogStorageFixtures.Record(1), LogStorageFixtures.Record(2) },
                CancellationToken.None);
            first.Dispose();
            JsonlSegmentSink reopened = CreateSink(clock, layout);
            await reopened.AppendBatchAsync(
                new[] { LogStorageFixtures.Record(3) },
                CancellationToken.None);
            reopened.Dispose();
            using JsonlSegmentSink last = CreateSink(clock, layout);

            // Act
            var reader = new FileLogSegmentReader(layout, new LogStoreLeases());
            var query = new JsonlLogQuery(
                new LogStoreDescriptor(root),
                reader,
                LogStorageFixtures.Catalog(),
                clock);
            LogPage page = query.ReadPage(new LogFilter(), null, 10);
            var lines = Directory.GetFiles(layout.SegmentsDirectory, "*.ndjson*")
                .Where(path => !path.EndsWith(".json", StringComparison.Ordinal))
                .Sum(path => File.ReadAllLines(path).Length);

            // Assert
            Assert.Equal([1L, 2, 3], page.Records.Select(record => record.Sequence));
            Assert.Equal(3, lines);
            Assert.Equal(3, last.PublishedThrough);
        }
        finally
        {
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: true external-boundary integration test. A permission failure
    // reading a published sidecar surfaces Unavailable instead of skipping the
    // segment and returning Available.
    [Fact]
    public async Task UnreadableSidecarMakesTheQueryUnavailable()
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
        JsonlSegmentSink? sink = null;
        string? metaPath = null;
        try
        {
            sink = CreateSink(clock, layout);
            await sink.AppendBatchAsync(
                new[] { LogStorageFixtures.Record(1) },
                CancellationToken.None);
            clock.Advance(TimeSpan.FromMinutes(6));
            await sink.SealStaleAsync(CancellationToken.None);
            sink.Dispose();
            sink = null;
            var sealedFile = Directory.GetFiles(layout.SegmentsDirectory, "*.ndjson").Single();
            metaPath = sealedFile + ".meta.json";
            File.SetUnixFileMode(metaPath, UnixFileMode.None);
            var reader = new FileLogSegmentReader(layout, new LogStoreLeases());
            var query = new JsonlLogQuery(
                new LogStoreDescriptor(root),
                reader,
                LogStorageFixtures.Catalog(),
                clock);

            // Act
            LogPage page = query.ReadPage(new LogFilter(), null, 10);

            // Assert
            Assert.Equal(LogPageStatus.Unavailable, page.Status);
            Assert.Empty(page.Records);
        }
        finally
        {
            if (metaPath is not null && File.Exists(metaPath))
            {
                File.SetUnixFileMode(metaPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            sink?.Dispose();
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: true external-boundary integration test. A permission failure
    // reading positions.state surfaces Unavailable instead of an empty store.
    [Fact]
    public void UnreadableStateMakesTheQueryUnavailable()
    {
        if (OperatingSystem.IsWindows())
        {
            // POSIX sharing and mode-bit semantics do not exist on Windows, so the
            // platform-neutral path and lock tests cover that host.
            return;
        }

        // Arrange
        var root = LogStorageFixtures.NewRoot();
        var layout = new LogStoreLayout(root);
        Directory.CreateDirectory(root);
        File.WriteAllText(
            layout.PositionsStatePath,
            "{\"v\":1,\"published_through\":0,\"retention_floor\":0,\"epoch\":\"0123456789abcdef0123456789abcdef\"}");
        File.SetUnixFileMode(layout.PositionsStatePath, UnixFileMode.None);
        var reader = new FileLogSegmentReader(layout, new LogStoreLeases());
        var query = new JsonlLogQuery(
            new LogStoreDescriptor(root),
            reader,
            LogStorageFixtures.Catalog(),
            TestClocks.Fixed(LogStorageFixtures.Start));
        try
        {
            // Act
            LogPage page = query.ReadPage(new LogFilter(), null, 10);

            // Assert
            Assert.Equal(LogPageStatus.Unavailable, page.Status);
            Assert.Empty(page.Records);
        }
        finally
        {
            if (File.Exists(layout.PositionsStatePath))
            {
                File.SetUnixFileMode(
                    layout.PositionsStatePath,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: true external-boundary integration test. The native bridge
    // passes non-ASCII POSIX paths as UTF-8 so directory fsync reaches it.
    [Fact]
    public void DirectoryFlushAcceptsANonAsciiPath()
    {
        if (OperatingSystem.IsWindows())
        {
            // Windows directory flush is a no-op at this seam; the existing
            // seam test covers that host.
            return;
        }

        // Arrange
        var root = LogStorageFixtures.NewRoot();
        var directory = Path.Combine(root, "café-日志-é");
        Directory.CreateDirectory(directory);
        try
        {
            // Act
            Exception failure = Record.Exception(
                () => LogStoreDurability.FsyncDirectory(directory, windows: false));

            // Assert
            Assert.Null(failure);
            Assert.True(Directory.Exists(directory));
        }
        finally
        {
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: true external-boundary integration test. A failed native open
    // surfaces the captured POSIX errno in the durability error.
    [Fact]
    public void DirectoryFlushReportsTheFailedOpenErrno()
    {
        if (OperatingSystem.IsWindows())
        {
            // Windows directory flush is a no-op at this seam; the existing
            // seam test covers that host.
            return;
        }

        // Arrange
        var root = LogStorageFixtures.NewRoot();
        var missing = Path.Combine(root, "café-missing-日志");
        try
        {
            // Act
            Exception failure = Record.Exception(
                () => LogStoreDurability.FsyncDirectory(missing, windows: false));

            // Assert
            IOException io = Assert.IsType<IOException>(failure);
            Assert.Equal(
                "could not open the log store directory for fsync (errno 2)",
                io.Message);
        }
        finally
        {
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    private static JsonlSegmentSink CreateSink(
        TestClock clock,
        LogStoreLayout layout,
        LogStoreLeases? leases = null) => new(
        clock,
        layout,
        LogStorageFixtures.Catalog(),
        new FleetRedactor(),
        policy: LogStorageFixtures.Policy(),
        leases: leases);
}


/// <summary>Test kind: owned real-directory lease session for boundary tests.</summary>
internal sealed class RetentionLeaseSession : IDisposable
{
    private readonly string root;

    public RetentionLeaseSession()
    {
        root = LogStorageFixtures.NewRoot();
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new LogStoreLayout(root);
        var leases = new LogStoreLeases();
        Sink = new JsonlSegmentSink(
            clock,
            layout,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: LogStorageFixtures.Policy(),
            leases: leases);
        ValueTask firstAppend = Sink.AppendBatchAsync(
            new[] { LogStorageFixtures.Record(1, LogStorageFixtures.Start) },
            CancellationToken.None);
        firstAppend.AsTask().GetAwaiter().GetResult();
        clock.Advance(TimeSpan.FromMinutes(10));
        ValueTask secondAppend = Sink.AppendBatchAsync(
            new[]
            {
                LogStorageFixtures.Record(
                    2,
                    LogStorageFixtures.Start.AddMinutes(10),
                    instance: LogStorageFixtures.InstanceB),
            },
            CancellationToken.None);
        secondAppend.AsTask().GetAwaiter().GetResult();
        clock.Advance(TimeSpan.FromMinutes(6));
        ValueTask seal = Sink.SealStaleAsync(CancellationToken.None);
        seal.AsTask().GetAwaiter().GetResult();
        clock.Advance(TimeSpan.FromMinutes(50));
        var reader = new FileLogSegmentReader(layout, leases);
        LogSegmentInfo first = reader.List(new LogStoreDescriptor(root))
            .OrderBy(info => info.FileName, StringComparer.Ordinal)
            .First();
        PinnedPath = Path.Combine(layout.SegmentsDirectory, first.FileName);
        Pin = reader.OpenRead(first);
    }

    public JsonlSegmentSink Sink { get; }

    public string PinnedPath { get; }

    public Stream Pin { get; }

    public void Dispose()
    {
        Pin.Dispose();
        Sink.Dispose();
        LogStorageFixtures.DeleteQuietly(root);
    }
}

/// <summary>Test kind: real boundary for the seal/query listing window.</summary>
public sealed class LogStorageSealWindowBoundaryTests
{
    // Test kind: true external-boundary integration test.
    [Fact]
    public async Task QueryRetriesWhenASealRenamesAListedSegment()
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
            var realReader = new FileLogSegmentReader(layout, new LogStoreLeases());
            IReadOnlyList<LogSegmentInfo> staleList = realReader.List(new LogStoreDescriptor(root));
            clock.Advance(TimeSpan.FromMinutes(6));
            await sink.SealStaleAsync(CancellationToken.None);
            var reader = new StaleOnceReader(realReader, staleList);
            var query = new JsonlLogQuery(
                new LogStoreDescriptor(root),
                reader,
                LogStorageFixtures.Catalog(),
                clock);

            // Act
            LogPage page = query.ReadPage(new LogFilter(), null, 10);

            // Assert
            Assert.Single(page.Records);
            Assert.Equal(LogPageStatus.Available, page.Status);
            Assert.True(reader.StaleMetaReturned);
            Assert.Equal(3, reader.ListCalls);
        }
        finally
        {
            sink.Dispose();
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    private sealed class StaleOnceReader(
        FileLogSegmentReader inner,
        IReadOnlyList<LogSegmentInfo> stale) : ILogSegmentReader
    {
        private int listCalls;
        private bool nulledMeta;

        public bool StaleMetaReturned { get; private set; }

        public int ListCalls => listCalls;

        public IReadOnlyList<LogSegmentInfo> List(LogStoreDescriptor store)
        {
            listCalls++;
            return listCalls == 1 ? stale : inner.List(store);
        }

        public Stream OpenRead(LogSegmentInfo segment) => inner.OpenRead(segment);

        public LogSegmentMeta? ReadMeta(LogSegmentInfo segment)
        {
            if (!nulledMeta
                && stale.Any(candidate => candidate.FileName == segment.FileName))
            {
                nulledMeta = true;
                StaleMetaReturned = true;
                return null;
            }

            return inner.ReadMeta(segment);
        }

        public LogPositionState? ReadState(LogStoreDescriptor store) => inner.ReadState(store);
    }
}

/// <summary>
/// Test kind: true external-boundary integration test for retention-floor and
/// query ordering across the filesystem boundary.
/// </summary>
public sealed class LogStorageRetentionQueryBoundaryTests
{
    // Test kind: true external-boundary integration test. Retention deletes a
    // sealed segment and raises the floor while the query is between its state
    // read and listing; re-reading state after the listing expires the cursor.
    [Fact]
    public async Task RetentionFloorAdvanceDuringListingExpiresTheCursor()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        TestClock clock = TestClocks.Fixed(LogStorageFixtures.Start);
        var layout = new LogStoreLayout(root);
        LogRetentionPolicy policy = LogStorageFixtures.Policy(
            maxAge: TimeSpan.FromMinutes(10),
            staleSealAge: TimeSpan.FromMinutes(1));
        var sink = new JsonlSegmentSink(
            clock,
            layout,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: policy);
        try
        {
            await sink.AppendBatchAsync(
                new[] { LogStorageFixtures.Record(1) },
                CancellationToken.None);
            clock.Advance(TimeSpan.FromMinutes(2));
            await sink.SealStaleAsync(CancellationToken.None);
            await sink.AppendBatchAsync(
                new[]
                {
                    LogStorageFixtures.Record(
                        2,
                        LogStorageFixtures.Start.AddMinutes(2),
                        instance: LogStorageFixtures.InstanceB),
                },
                CancellationToken.None);
            clock.Advance(TimeSpan.FromMinutes(9));
            var realReader = new FileLogSegmentReader(layout, new LogStoreLeases());
            var reader = new RetentionRaceReader(
                realReader,
                () => sink.ApplyRetentionAsync(CancellationToken.None)
                    .AsTask()
                    .GetAwaiter()
                    .GetResult());
            var query = new JsonlLogQuery(
                new LogStoreDescriptor(root),
                reader,
                LogStorageFixtures.Catalog(),
                clock);

            // Act
            LogPage page = query.ReadPage(
                new LogFilter(),
                new LogCursor(0, sink.Epoch),
                10);

            // Assert
            Assert.Equal(LogPageStatus.Expired, page.Status);
            Assert.Empty(page.Records);
            Assert.Equal(1, sink.RetentionFloor);
            Assert.True(reader.RacedOnce);
        }
        finally
        {
            sink.Dispose();
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    private sealed class RetentionRaceReader(
        FileLogSegmentReader inner,
        Action beforeList) : ILogSegmentReader
    {
        public bool RacedOnce { get; private set; }

        public IReadOnlyList<LogSegmentInfo> List(LogStoreDescriptor store)
        {
            if (!RacedOnce)
            {
                RacedOnce = true;
                beforeList();
            }

            return inner.List(store);
        }

        public Stream OpenRead(LogSegmentInfo segment) => inner.OpenRead(segment);

        public LogSegmentMeta? ReadMeta(LogSegmentInfo segment) => inner.ReadMeta(segment);

        public LogPositionState? ReadState(LogStoreDescriptor store) => inner.ReadState(store);
    }
}
