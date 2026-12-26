using System.Text;
using OcFleet.Core.Logging;
using OcFleet.Diagnostics.LogStorage;

namespace OcFleet.Tests;

/// <summary>
/// State-based unit tests for the read-only segment adapter, its lease stream,
/// and the query cursor's durable-run arithmetic, plus true external-boundary
/// permission tests and seal-window collaboration tests.
/// </summary>
public sealed class LogStorageReaderTests
{
    // Test kind: state-based unit test.
    [Fact]
    public void DefaultLayoutResolvesAUserLocalPath()
    {
        // Act
        var layout = LogStoreLayout.CreateDefault();

        // Assert
        Assert.EndsWith(Path.Combine("oc-fleet", "logging"), layout.Root, StringComparison.Ordinal);
        Assert.EndsWith("segments", layout.SegmentsDirectory, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ReaderTreatsAMissingMetaOrStateAsAbsent()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        var reader = new FileLogSegmentReader(
            new LogStoreLayout(root),
            new LogStoreLeases());
        try
        {
            // Act
            Exception metaFailure = Record.Exception(
                () => reader.ReadMeta(new LogSegmentInfo("missing.ndjson", Sealed: true)));
            LogPositionState? state = reader.ReadState(new LogStoreDescriptor(root));

            // Assert
            Assert.IsType<FileNotFoundException>(metaFailure);
            Assert.Null(state);
        }
        finally
        {
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ReaderTreatsCorruptMetadataAsAbsent()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        var segments = Path.Combine(root, "segments");
        Directory.CreateDirectory(segments);
        File.WriteAllText(Path.Combine(segments, "broken.ndjson.meta.json"), "not-json");
        var reader = new FileLogSegmentReader(new LogStoreLayout(root), new LogStoreLeases());
        try
        {
            // Act
            LogSegmentMeta? corrupt = reader.ReadMeta(new LogSegmentInfo("broken.ndjson", Sealed: true));

            // Assert
            Assert.Null(corrupt);
        }
        finally
        {
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("missing", false)]
    [InlineData("missing", true)]
    [InlineData("corrupt", false)]
    [InlineData("corrupt", true)]
    [InlineData("version", false)]
    [InlineData("version", true)]
    [InlineData("negative", false)]
    [InlineData("negative", true)]
    [InlineData("bad-epoch", false)]
    [InlineData("valid", false)]
    [InlineData("valid", true)]
    public void ReaderStateMapsEveryCommittedOrRetiredShape(string shape, bool retired)
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        var layout = new LogStoreLayout(root);
        Directory.CreateDirectory(root);
        if (retired)
        {
            File.WriteAllText(layout.RetiredPath, "retired");
        }

        if (shape == "corrupt")
        {
            File.WriteAllText(layout.PositionsStatePath, "not-json");
        }
        else if (shape == "version")
        {
            File.WriteAllText(
                layout.PositionsStatePath,
                "{\"v\":2,\"published_through\":1,\"retention_floor\":0,\"epoch\":\"x\"}");
        }
        else if (shape == "negative")
        {
            File.WriteAllText(
                layout.PositionsStatePath,
                "{\"v\":1,\"published_through\":-1,\"retention_floor\":0,\"epoch\":\"x\"}");
        }
        else if (shape == "valid")
        {
            File.WriteAllText(
                layout.PositionsStatePath,
                "{\"v\":1,\"published_through\":7,\"retention_floor\":2,\"epoch\":\"0123456789abcdef0123456789abcdef\"}");
        }
        else if (shape == "bad-epoch")
        {
            File.WriteAllText(
                layout.PositionsStatePath,
                "{\"v\":1,\"published_through\":7,\"retention_floor\":2,\"epoch\":\"epoch\"}");
        }

        var reader = new FileLogSegmentReader(layout, new LogStoreLeases());
        try
        {
            // Act
            LogPositionState? state = reader.ReadState(new LogStoreDescriptor(root));

            // Assert
            if (shape == "valid")
            {
                Assert.NotNull(state);
                Assert.Equal(7, state.PublishedThrough);
                Assert.Equal(2, state.RetentionFloor);
                Assert.Equal("0123456789abcdef0123456789abcdef", state.Epoch);
                Assert.Equal(retired, state.Retired);
            }
            else if (retired)
            {
                Assert.NotNull(state);
                Assert.True(state.Retired);
                Assert.Equal(0, state.PublishedThrough);
            }
            else
            {
                Assert.Null(state);
            }
        }
        finally
        {
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: true external-boundary integration test. A permission failure
    // reading positions.state surfaces as an explicit error instead of an
    // absent store.
    [Fact]
    public void ReaderStateThrowsWhenTheStateFileIsUnreadable()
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
        File.WriteAllText(layout.PositionsStatePath, "{}");
        File.SetUnixFileMode(layout.PositionsStatePath, UnixFileMode.None);
        var reader = new FileLogSegmentReader(layout, new LogStoreLeases());
        try
        {
            // Act
            Exception failure = Record.Exception(
                () => reader.ReadState(new LogStoreDescriptor(root)));

            // Assert
            Assert.IsType<UnauthorizedAccessException>(failure);
        }
        finally
        {
            File.SetUnixFileMode(
                layout.PositionsStatePath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite);
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: true external-boundary integration test. An inaccessible store
    // directory cannot mask positions.state as an absent store.
    [Fact]
    public void ReaderStateThrowsWhenTheStoreDirectoryIsInaccessible()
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
        File.WriteAllText(layout.PositionsStatePath, "{}");
        var reader = new FileLogSegmentReader(layout, new LogStoreLeases());
        File.SetUnixFileMode(root, UnixFileMode.None);
        try
        {
            // Act
            Exception failure = Record.Exception(
                () => reader.ReadState(new LogStoreDescriptor(root)));

            // Assert
            Assert.IsType<UnauthorizedAccessException>(failure);
        }
        finally
        {
            File.SetUnixFileMode(
                root,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: state-based unit test. A missing store directory is absence.
    [Fact]
    public void ReaderStateTreatsAMissingStoreDirectoryAsAbsent()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        var missingRoot = Path.Combine(root, "absent");
        var layout = new LogStoreLayout(missingRoot);
        var reader = new FileLogSegmentReader(layout, new LogStoreLeases());
        try
        {
            // Act
            LogPositionState? state = reader.ReadState(new LogStoreDescriptor(missingRoot));

            // Assert
            Assert.Null(state);
        }
        finally
        {
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: true external-boundary integration test. A retired marker
    // cannot mask an unreadable positions.state as a synthetic retired state.
    [Fact]
    public void ReaderStateThrowsWhenTheStateFileIsUnreadableAndRetired()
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
        File.WriteAllText(layout.PositionsStatePath, "{}");
        File.WriteAllText(layout.RetiredPath, "retired");
        File.SetUnixFileMode(layout.PositionsStatePath, UnixFileMode.None);
        var reader = new FileLogSegmentReader(layout, new LogStoreLeases());
        try
        {
            // Act
            Exception failure = Record.Exception(
                () => reader.ReadState(new LogStoreDescriptor(root)));

            // Assert
            Assert.IsType<UnauthorizedAccessException>(failure);
        }
        finally
        {
            File.SetUnixFileMode(
                layout.PositionsStatePath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite);
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ReaderListsOnlyDataSegments()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        var segments = Path.Combine(root, "segments");
        Directory.CreateDirectory(segments);
        File.WriteAllText(Path.Combine(segments, "a.ndjson"), "line\n");
        File.WriteAllText(Path.Combine(segments, "b.ndjson.open"), "line\n");
        File.WriteAllText(Path.Combine(segments, "a.ndjson.meta.json"), "{}");
        var reader = new FileLogSegmentReader(new LogStoreLayout(root), new LogStoreLeases());
        try
        {
            // Act
            IReadOnlyList<LogSegmentInfo> list = reader.List(new LogStoreDescriptor(root));

            // Assert
            Assert.Equal(
                ["a.ndjson", "b.ndjson.open"],
                list.Select(info => info.FileName));
            Assert.True(list[0].Sealed);
            Assert.False(list[1].Sealed);
        }
        finally
        {
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: state-based unit test. Every member of the leased read view is
    // exercised, including its read-only refusals.
    [Fact]
    public void LeasedStreamExposesAReadOnlyView()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        var segments = Path.Combine(root, "segments");
        Directory.CreateDirectory(segments);
        var path = Path.Combine(segments, "a.ndjson");
        File.WriteAllText(path, "hello\n");
        var leases = new LogStoreLeases();
        var reader = new FileLogSegmentReader(new LogStoreLayout(root), leases);
        var info = new LogSegmentInfo("a.ndjson", Sealed: true);
        try
        {
            using Stream stream = reader.OpenRead(info);
            var buffer = new byte[16];
            stream.Seek(0, SeekOrigin.Begin);
            var first = stream.Read(buffer, 0, 1);
            stream.Position = 0;
            var position = stream.Position;
            var second = stream.Read(buffer.AsSpan(0, 1));
            stream.Flush();

            // Act
            var canRead = stream.CanRead;
            var canSeek = stream.CanSeek;
            var canWrite = stream.CanWrite;
            var length = stream.Length;
            Exception setLength = Record.Exception(() => stream.SetLength(1));
            Exception write = Record.Exception(() => stream.Write(buffer, 0, 1));

            // Assert
            Assert.True(leases.IsPinned("a.ndjson"));
            Assert.Equal(1, first);
            Assert.Equal(1, second);
            Assert.Equal(0, position);
            Assert.True(canRead);
            Assert.True(canSeek);
            Assert.False(canWrite);
            Assert.Equal(6, length);
            Assert.IsType<NotSupportedException>(setLength);
            Assert.IsType<NotSupportedException>(write);
        }
        finally
        {
            Assert.False(leases.IsPinned("a.ndjson"));
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ReaderOpenMissingSegmentFailsWithoutLeakingAPin()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        Directory.CreateDirectory(Path.Combine(root, "segments"));
        var leases = new LogStoreLeases();
        var reader = new FileLogSegmentReader(new LogStoreLayout(root), leases);
        try
        {
            // Act
            Exception failure = Record.Exception(
                () => reader.OpenRead(new LogSegmentInfo("missing.ndjson", Sealed: true)));

            // Assert
            Assert.IsType<FileNotFoundException>(failure);
            Assert.False(leases.IsPinned("missing.ndjson"));
        }
        finally
        {
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: state-based unit test. A cursor inside a multi-run segment
    // starts at the first position after the cursor.
    [Fact]
    public void QueryCursorUsesTheDurableRunsInsideAMultiRunSegment()
    {
        // Arrange
        var reader = new FakeLogSegmentReader
        {
            State = new LogPositionState(6, 0, "epoch", Retired: false),
        };
        (LogSegmentInfo Info, LogSegmentMeta Meta, byte[] Bytes) segment = FakeMultiRunSegment();
        reader.Segments.Add(segment.Info);
        reader.Metas[segment.Info.FileName] = segment.Meta;
        reader.Files[segment.Info.FileName] = segment.Bytes;
        JsonlLogQuery query = Query(reader);

        // Act
        LogPage page = query.ReadPage(new LogFilter(), new LogCursor(1), 10);

        // Assert
        Assert.Equal([2L, 3, 5, 6], page.Records.Select(record => record.Sequence));
        Assert.Equal(6, page.Next!.Value.Position);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void QuerySkipsNonMatchingRecordsInTheMiddleOfASegment()
    {
        // Arrange
        var reader = new FakeLogSegmentReader
        {
            State = new LogPositionState(3, 0, "epoch", Retired: false),
        };
        (LogSegmentInfo Info, LogSegmentMeta Meta, byte[] Bytes) segment = FakeSegment(
            "warn.ndjson",
            [
                (1, LogStorageFixtures.Record(1, level: LogLevel.Info)),
                (2, LogStorageFixtures.Record(2, level: LogLevel.Warn)),
                (3, LogStorageFixtures.Record(3, level: LogLevel.Info)),
            ]);
        reader.Segments.Add(segment.Info);
        reader.Metas[segment.Info.FileName] = segment.Meta;
        reader.Files[segment.Info.FileName] = segment.Bytes;
        JsonlLogQuery query = Query(reader);

        // Act
        LogPage page = query.ReadPage(new LogFilter(MinimumLevel: LogLevel.Warn), null, 10);

        // Assert
        Assert.Equal([2L], page.Records.Select(record => record.Sequence));
    }

    // Test kind: state-based unit test. A corrupt line stops the segment without
    // a synthesized record.
    [Fact]
    public void QueryStopsAtACorruptLine()
    {
        // Arrange
        var reader = new FakeLogSegmentReader
        {
            State = new LogPositionState(2, 0, "epoch", Retired: false),
        };
        (LogSegmentInfo Info, LogSegmentMeta Meta, byte[] Bytes) segment = FakeSegment(
            "broken.ndjson",
            [
                (1, LogStorageFixtures.Record(1)),
                (2, LogStorageFixtures.Record(2)),
            ]);
        reader.Segments.Add(segment.Info);
        reader.Metas[segment.Info.FileName] = segment.Meta with { PruningIntact = false };
        reader.Files[segment.Info.FileName] = Encoding.UTF8.GetBytes("{\"broken\"\n");
        JsonlLogQuery query = Query(reader);

        // Act
        LogPage page = query.ReadPage(new LogFilter(), null, 10);

        // Assert
        Assert.Empty(page.Records);
        Assert.Equal(LogPageStatus.Available, page.Status);
    }

    // Test kind: state-based unit test. The published watermark stops a cursor
    // before an uncommitted suffix.
    [Fact]
    public void QueryStopsAtThePublishedWatermark()
    {
        // Arrange
        var reader = new FakeLogSegmentReader
        {
            State = new LogPositionState(1, 0, "epoch", Retired: false),
        };
        (LogSegmentInfo Info, LogSegmentMeta Meta, byte[] Bytes) segment = FakeSegment(
            "pending.ndjson",
            [
                (1, LogStorageFixtures.Record(1, level: LogLevel.Info)),
                (2, LogStorageFixtures.Record(2, level: LogLevel.Info)),
            ]);
        reader.Segments.Add(segment.Info);
        reader.Metas[segment.Info.FileName] = segment.Meta with { PruningIntact = false };
        reader.Files[segment.Info.FileName] = segment.Bytes;
        JsonlLogQuery query = Query(reader);

        // Act
        LogPage page = query.ReadPage(new LogFilter(MinimumLevel: LogLevel.Warn), null, 10);

        // Assert
        Assert.Empty(page.Records);
        Assert.Equal(LogPageStatus.Available, page.Status);
    }

    // Test kind: state-based unit test. A cursor whose prefix lines are
    // missing stops the segment without inventing a position.
    [Fact]
    public void QueryStopsWhenTheDurablePrefixIsShorterThanTheMap()
    {
        // Arrange
        var reader = new FakeLogSegmentReader
        {
            State = new LogPositionState(3, 0, "epoch", Retired: false),
        };
        (LogSegmentInfo Info, LogSegmentMeta Meta, byte[] Bytes) segment = FakeSegment(
            "short.ndjson",
            [
                (1, LogStorageFixtures.Record(1)),
                (2, LogStorageFixtures.Record(2)),
                (3, LogStorageFixtures.Record(3)),
            ]);
        reader.Segments.Add(segment.Info);
        reader.Metas[segment.Info.FileName] = segment.Meta;
        reader.Files[segment.Info.FileName] = Encoding.UTF8.GetBytes(
            LogRecordJson.SerializeToString(LogStorageFixtures.Record(1)) + "\n");
        JsonlLogQuery query = Query(reader);

        // Act
        LogPage page = query.ReadPage(new LogFilter(), new LogCursor(2), 10);

        // Assert
        Assert.Empty(page.Records);
        Assert.Equal(LogPageStatus.Available, page.Status);
    }

    // Test kind: state-based unit test. A filtered-out first record and an
    // exhausted file stop the cursor cleanly.
    [Fact]
    public void QueryStopsWhenOnlyAFilteredOutRecordIsAvailable()
    {
        // Arrange
        var reader = new FakeLogSegmentReader
        {
            State = new LogPositionState(2, 0, "epoch", Retired: false),
        };
        (LogSegmentInfo Info, LogSegmentMeta Meta, byte[] Bytes) segment = FakeSegment(
            "filtered.ndjson",
            [
                (1, LogStorageFixtures.Record(1, level: LogLevel.Info)),
                (2, LogStorageFixtures.Record(2, level: LogLevel.Info)),
            ]);
        reader.Segments.Add(segment.Info);
        reader.Metas[segment.Info.FileName] = segment.Meta with { PruningIntact = false };
        reader.Files[segment.Info.FileName] = Encoding.UTF8.GetBytes(
            LogRecordJson.SerializeToString(
                LogStorageFixtures.Record(1, level: LogLevel.Info)) + "\n");
        JsonlLogQuery query = Query(reader);

        // Act
        LogPage page = query.ReadPage(new LogFilter(MinimumLevel: LogLevel.Warn), null, 10);

        // Assert
        Assert.Empty(page.Records);
    }

    // Test kind: state-based unit test. A corrupt second line stops the cursor.
    [Fact]
    public void QueryStopsAtACorruptLaterLine()
    {
        // Arrange
        var reader = new FakeLogSegmentReader
        {
            State = new LogPositionState(2, 0, "epoch", Retired: false),
        };
        (LogSegmentInfo Info, LogSegmentMeta Meta, byte[] Bytes) segment = FakeSegment(
            "later.ndjson",
            [
                (1, LogStorageFixtures.Record(1, level: LogLevel.Info)),
                (2, LogStorageFixtures.Record(2, level: LogLevel.Info)),
            ]);
        reader.Segments.Add(segment.Info);
        reader.Metas[segment.Info.FileName] = segment.Meta with { PruningIntact = false };
        reader.Files[segment.Info.FileName] = Encoding.UTF8.GetBytes(
            LogRecordJson.SerializeToString(LogStorageFixtures.Record(1, level: LogLevel.Info))
            + "\n{broken\n");
        JsonlLogQuery query = Query(reader);

        // Act
        LogPage page = query.ReadPage(new LogFilter(MinimumLevel: LogLevel.Warn), null, 10);

        // Assert
        Assert.Empty(page.Records);
    }

    // Test kind: true external-boundary integration test. A permission failure
    // reading a sidecar is an I/O error, not an absent sidecar.
    [Fact]
    public void UnreadableSidecarThrowsUnauthorizedAccess()
    {
        if (OperatingSystem.IsWindows())
        {
            // POSIX sharing and mode-bit semantics do not exist on Windows, so the
            // platform-neutral path and lock tests cover that host.
            return;
        }

        // Arrange
        var root = LogStorageFixtures.NewRoot();
        var segments = Path.Combine(root, "segments");
        Directory.CreateDirectory(segments);
        var metaPath = Path.Combine(segments, "a.ndjson.meta.json");
        File.WriteAllText(metaPath, "{}");
        File.SetUnixFileMode(metaPath, UnixFileMode.None);
        var reader = new FileLogSegmentReader(new LogStoreLayout(root), new LogStoreLeases());
        try
        {
            // Act
            Exception failure = Record.Exception(
                () => reader.ReadMeta(new LogSegmentInfo("a.ndjson", Sealed: true)));

            // Assert
            Assert.IsType<UnauthorizedAccessException>(failure);
        }
        finally
        {
            File.SetUnixFileMode(
                metaPath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite);
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: true external-boundary integration test. An inaccessible
    // segments directory cannot mask an existing sidecar as an absent sidecar.
    [Fact]
    public void UnreadableSegmentDirectoryThrowsUnauthorizedAccessForMeta()
    {
        if (OperatingSystem.IsWindows())
        {
            // POSIX sharing and mode-bit semantics do not exist on Windows, so the
            // platform-neutral path and lock tests cover that host.
            return;
        }

        // Arrange
        var root = LogStorageFixtures.NewRoot();
        var segments = Path.Combine(root, "segments");
        Directory.CreateDirectory(segments);
        File.WriteAllText(Path.Combine(segments, "a.ndjson"), "line\n");
        File.WriteAllText(Path.Combine(segments, "a.ndjson.meta.json"), "{}");
        var reader = new FileLogSegmentReader(new LogStoreLayout(root), new LogStoreLeases());
        File.SetUnixFileMode(segments, UnixFileMode.None);
        try
        {
            // Act
            Exception failure = Record.Exception(
                () => reader.ReadMeta(new LogSegmentInfo("a.ndjson", Sealed: true)));

            // Assert
            Assert.IsType<UnauthorizedAccessException>(failure);
        }
        finally
        {
            File.SetUnixFileMode(
                segments,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: state-based unit test. The cursor stops when the file ends
    // before the recorded count.
    [Fact]
    public void QueryStopsAtTheEndOfAShortSegment()
    {
        // Arrange
        var reader = new FakeLogSegmentReader
        {
            State = new LogPositionState(2, 0, "epoch", Retired: false),
        };
        (LogSegmentInfo Info, LogSegmentMeta Meta, byte[] Bytes) segment = FakeSegment(
            "short-tail.ndjson",
            [
                (1, LogStorageFixtures.Record(1)),
                (2, LogStorageFixtures.Record(2)),
            ]);
        reader.Segments.Add(segment.Info);
        reader.Metas[segment.Info.FileName] = segment.Meta;
        reader.Files[segment.Info.FileName] = Encoding.UTF8.GetBytes(
            LogRecordJson.SerializeToString(LogStorageFixtures.Record(1)) + "\n");
        JsonlLogQuery query = Query(reader);

        // Act
        LogPage page = query.ReadPage(new LogFilter(), null, 10);

        // Assert
        Assert.Single(page.Records);
        Assert.Equal(1, page.Next!.Value.Position);
    }

    private static JsonlLogQuery Query(FakeLogSegmentReader reader) => new(
        new LogStoreDescriptor("fake"),
        reader,
        LogStorageFixtures.Catalog(),
        TestClocks.Fixed(LogStorageFixtures.Start));

    private static (LogSegmentInfo Info, LogSegmentMeta Meta, byte[] Bytes) FakeMultiRunSegment()
    {
        LogRecord[] records = new[]
        {
            LogStorageFixtures.Record(1),
            LogStorageFixtures.Record(2),
            LogStorageFixtures.Record(3),
            LogStorageFixtures.Record(5),
            LogStorageFixtures.Record(6),
        };
        var positions = new long[] { 1, 2, 3, 5, 6 };
        var builder = new StringBuilder();
        foreach (LogRecord? record in records)
        {
            builder.Append(LogRecordJson.SerializeToString(record)).Append('\n');
        }

        LogSegmentMeta meta = Meta(
            "runs.ndjson",
            positions,
            records,
            [new LogPositionRun(1, 3), new LogPositionRun(5, 2)]);
        return (
            new LogSegmentInfo("runs.ndjson", Sealed: true),
            meta,
            Encoding.UTF8.GetBytes(builder.ToString()));
    }

    private static (LogSegmentInfo Info, LogSegmentMeta Meta, byte[] Bytes) FakeSegment(
        string fileName,
        IReadOnlyList<(long Position, LogRecord Record)> entries)
    {
        var builder = new StringBuilder();
        foreach ((long Position, LogRecord Record) entry in entries)
        {
            builder.Append(LogRecordJson.SerializeToString(entry.Record)).Append('\n');
        }

        LogSegmentMeta meta = Meta(
            fileName,
            entries.Select(entry => entry.Position).ToArray(),
            entries.Select(entry => entry.Record).ToArray(),
            entries.Select(entry => new LogPositionRun(entry.Position, 1)).ToArray());
        return (
            new LogSegmentInfo(fileName, Sealed: true),
            meta,
            Encoding.UTF8.GetBytes(builder.ToString()));
    }

    private static LogSegmentMeta Meta(
        string fileName,
        long[] positions,
        LogRecord[] records,
        IReadOnlyList<LogPositionRun> runs)
    {
        return new LogSegmentMeta(
            LogLimits.SchemaVersion,
            "engine",
            records[0].Instance,
            LogSegmentStates.Sealed,
            Complete: true,
            fileName,
            records.Sum(record => LogRecordJson.Serialize(record).Length + 1),
            records.Length,
            runs,
            records[0].Sequence,
            records[^1].Sequence,
            records[0].Timestamp,
            records[^1].Timestamp,
            records[0].Timestamp,
            records[^1].Timestamp,
            positions[0],
            positions[^1],
            Enum.GetValues<LogLevel>().ToDictionary(
                level => level,
                level => (long)records.Count(record => record.Level == level)),
            records.Select(record => record.Subsystem).Distinct().ToArray(),
            JsonlSegmentPlanner.BuildBloom(records.Select(record => record.CorrelationId)),
            Sha256: null,
            PruningIntact: true);
    }
}

/// <summary>Test kind: collaboration test for the seal/query listing window.</summary>
public sealed class LogStorageSealWindowQueryTests
{
    // Test kind: collaboration test. A stale listing whose sidecar disappears
    // feeds the retry path and then reports Busy.
    [Fact]
    public void QueryFeedsBusyWhenAListedSegmentDisappears()
    {
        // Arrange
        var reader = new WindowReader();
        var query = new JsonlLogQuery(
            new LogStoreDescriptor("fake"),
            reader,
            LogStorageFixtures.Catalog(),
            TestClocks.Fixed(LogStorageFixtures.Start));

        // Act
        LogPage page = query.ReadPage(new LogFilter(), null, 10);

        // Assert
        Assert.Equal(LogPageStatus.Busy, page.Status);
        Assert.Equal(4, reader.ListCalls);
    }

    private sealed class WindowReader : ILogSegmentReader
    {
        private readonly LogSegmentInfo info = new("engine-x.ndjson.open", Sealed: false);

        public int ListCalls { get; private set; }

        public IReadOnlyList<LogSegmentInfo> List(LogStoreDescriptor store)
        {
            ListCalls++;
            return ListCalls is 1 or 3 ? [info] : [];
        }

        public Stream OpenRead(LogSegmentInfo segment) => throw new FileNotFoundException();

        public LogSegmentMeta? ReadMeta(LogSegmentInfo segment) => null;

        public LogPositionState? ReadState(LogStoreDescriptor store) =>
            new(3, 0, "0123456789abcdef0123456789abcdef", Retired: false);
    }
}

/// <summary>Test kind: state-based unit tests for the metadata listing window.</summary>
public sealed class LogStorageReaderWindowTests
{
    // Test kind: state-based unit test.
    [Fact]
    public void MissingSidecarForExistingDataIsAbsent()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        var segments = Path.Combine(root, "segments");
        Directory.CreateDirectory(segments);
        File.WriteAllText(Path.Combine(segments, "a.ndjson"), "line\n");
        var reader = new FileLogSegmentReader(new LogStoreLayout(root), new LogStoreLeases());
        try
        {
            // Act
            LogSegmentMeta? meta = reader.ReadMeta(new LogSegmentInfo("a.ndjson", Sealed: true));

            // Assert
            Assert.Null(meta);
        }
        finally
        {
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: state-based unit test.
    [Fact]
    public void MissingDataAndSidecarThrowsFileNotFound()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        Directory.CreateDirectory(Path.Combine(root, "segments"));
        var reader = new FileLogSegmentReader(new LogStoreLayout(root), new LogStoreLeases());
        try
        {
            // Act
            Exception failure = Record.Exception(
                () => reader.ReadMeta(new LogSegmentInfo("gone.ndjson", Sealed: true)));

            // Assert
            Assert.IsType<FileNotFoundException>(failure);
        }
        finally
        {
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: state-based unit test. A missing segments directory is the
    // same absent sidecar and missing data rename race.
    [Fact]
    public void MissingSegmentsDirectoryThrowsFileNotFound()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        var missingRoot = Path.Combine(root, "absent");
        var reader = new FileLogSegmentReader(
            new LogStoreLayout(missingRoot),
            new LogStoreLeases());
        try
        {
            // Act
            Exception failure = Record.Exception(
                () => reader.ReadMeta(new LogSegmentInfo("gone.ndjson", Sealed: true)));

            // Assert
            Assert.IsType<FileNotFoundException>(failure);
        }
        finally
        {
            LogStorageFixtures.DeleteQuietly(root);
        }
    }
}
