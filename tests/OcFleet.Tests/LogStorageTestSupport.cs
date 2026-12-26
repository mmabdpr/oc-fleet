using System.Security.Cryptography;
using System.Text;
using OcFleet.Core;
using OcFleet.Core.Logging;
using OcFleet.Diagnostics;
using OcFleet.Diagnostics.LogStorage;

namespace OcFleet.Tests;

/// <summary>Test kind: owned storage fixtures shared by unit, collaboration, contract, and boundary tests.</summary>
internal static class LogStorageFixtures
{
    public static readonly DateTimeOffset Start =
        new(2026, 3, 1, 10, 0, 0, TimeSpan.Zero);

    public const string InstanceA = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    public const string InstanceB = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    public const string CorrelationA = "11111111111111111111111111111111";
    public const string CorrelationB = "22222222222222222222222222222222";
    public const string Span = "3333333333333333";
    public const string TaskRef = "44444444444444444444444444444444";

    public static LogCatalog Catalog() => new(
    [
        new LogEventDefinition(
            "logging.test",
            LogLevel.Info,
            LogSubsystem.Logging,
            [LogFieldDefinition.Number("count", 0)]),
        new LogEventDefinition(
            "logging.test.warn",
            LogLevel.Warn,
            LogSubsystem.Logging,
            [LogFieldDefinition.Number("count", 0)]),
        new LogEventDefinition(
            "board.test",
            LogLevel.Info,
            LogSubsystem.Board,
            [LogFieldDefinition.Number("count", 0)]),
    ]);

    public static LogRecord Record(
        long sequence,
        DateTimeOffset? timestamp = null,
        LogLevel level = LogLevel.Info,
        LogSubsystem subsystem = LogSubsystem.Logging,
        string correlation = CorrelationA,
        string instance = InstanceA,
        string? taskRef = null,
        string @event = "logging.test",
        string? errorCode = null,
        LogOutcome? outcome = null)
    {
        return new LogRecord
        {
            Timestamp = timestamp ?? Start,
            Sequence = sequence,
            Instance = instance,
            Process = LogProcess.Engine,
            Build = "0.8.23",
            Level = level,
            Subsystem = subsystem,
            Event = @event,
            Outcome = outcome,
            ErrorCode = errorCode,
            CorrelationId = correlation,
            SpanId = Span,
            TaskRef = taskRef,
            Attributes = LogFields.From(("count", LogValue.FromInteger(sequence))),
        };
    }

    public static LogRecord[] Batch(
        string instance,
        long firstSequence,
        int count,
        DateTimeOffset? timestamp = null)
    {
        var records = new LogRecord[count];
        for (var index = 0; index < count; index++)
        {
            records[index] = Record(
                firstSequence + index,
                timestamp?.AddMinutes(index) ?? Start.AddMinutes(index),
                instance: instance);
        }

        return records;
    }

    public static LogRetentionPolicy Policy(
        TimeSpan? maxAge = null,
        TimeSpan? staleSealAge = null,
        long maxAccountedBytes = 8 * 1024 * 1024,
        int maxSealedSegments = 24,
        long maxSealedBytes = 8 * 1024 * 1024,
        int maxSegmentBytes = 64 * 1024,
        int maxActiveIdentities = 32)
    {
        return new LogRetentionPolicy
        {
            MaxSegmentBytes = maxSegmentBytes,
            MaxActiveIdentities = maxActiveIdentities,
            MaxActiveBytes = 128L * 1024 * 1024,
            MaxSealedSegments = maxSealedSegments,
            MaxSealedBytes = maxSealedBytes,
            MaxAccountedBytes = maxAccountedBytes,
            TransientHeadroomBytes = 32L * 1024 * 1024,
            HardStoreCapBytes = 256L * 1024 * 1024,
            MaxAge = maxAge ?? TimeSpan.FromHours(1),
            StaleSealAge = staleSealAge ?? TimeSpan.FromMinutes(5),
            QueryPageMax = 500,
        };
    }

    public static string NewRoot()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "oc-fleet-log-storage-tests",
            Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(root);
        return root;
    }

    public static string Snapshot(string root)
    {
        if (!Directory.Exists(root))
        {
            return "<missing>";
        }

        var builder = new StringBuilder();
        foreach (var path in Directory.GetFileSystemEntries(root, "*", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal))
        {
            builder.Append(path[(root.Length + 1)..]);
            if (File.Exists(path))
            {
                var info = new FileInfo(path);
                builder.Append(':').Append(info.Length).Append(':')
                    .Append(info.LastWriteTimeUtc.Ticks);
            }

            builder.Append('\n');
        }

        return builder.ToString();
    }

    public static void DeleteQuietly(string root)
    {
        try
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
        catch (IOException)
        {
            // Best effort cleanup: a leftover temporary directory is harmless.
        }
        catch (UnauthorizedAccessException)
        {
            // Best effort cleanup: a leftover temporary directory is harmless.
        }
    }

    public static long LineOffset(string path, int lines)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var seen = 0;
        long offset = 0;
        while (seen < lines)
        {
            var value = stream.ReadByte();
            if (value < 0)
            {
                break;
            }

            offset++;
            if (value == '\n')
            {
                seen++;
            }
        }

        return offset;
    }

    public static string ManifestPath()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "OcFleet.slnx")))
            {
                return Path.Combine(directory.FullName, "spec", "logging", "segment-meta.v1.json");
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException("repository root not found");
    }
}

/// <summary>Test kind: owned fake segment reader for query collaboration tests.</summary>
internal sealed class FakeLogSegmentReader : ILogSegmentReader
{
    public LogPositionState? State { get; set; }

    public List<LogSegmentInfo> Segments { get; } = [];

    public Dictionary<string, LogSegmentMeta?> Metas { get; } = [with(StringComparer.Ordinal)];

    public Dictionary<string, byte[]> Files { get; } = [with(StringComparer.Ordinal)];

    public List<string> Calls { get; } = [];

    public int FailOpenCount { get; set; }

    public bool FailList { get; set; }

    public bool FailState { get; set; }

    public Func<LogSegmentInfo, Stream>? OpenFactory { get; set; }

    public IReadOnlyList<LogSegmentInfo> List(LogStoreDescriptor store)
    {
        Calls.Add("list");
        if (FailList)
        {
            throw new UnauthorizedAccessException("synthetic list failure");
        }

        return Segments;
    }

    public Stream OpenRead(LogSegmentInfo segment)
    {
        Calls.Add("open:" + segment.FileName);
        if (OpenFactory is not null)
        {
            return OpenFactory(segment);
        }

        if (FailOpenCount > 0)
        {
            FailOpenCount--;
            throw new FileNotFoundException("synthetic rename race");
        }

        return new MemoryStream(Files[segment.FileName], writable: false);
    }

    public LogSegmentMeta? ReadMeta(LogSegmentInfo segment)
    {
        Calls.Add("meta:" + segment.FileName);
        return Metas[segment.FileName];
    }

    public LogPositionState? ReadState(LogStoreDescriptor store)
    {
        Calls.Add("state");
        if (FailState)
        {
            throw new IOException("synthetic state failure");
        }

        return State;
    }

    public void AddSegment(LogSegmentInfo info, LogSegmentMeta meta, params LogRecord[] records)
    {
        Segments.Add(info);
        Metas[info.FileName] = meta;
        var builder = new StringBuilder();
        foreach (LogRecord record in records)
        {
            builder.Append(LogRecordJson.SerializeToString(record)).Append('\n');
        }

        Files[info.FileName] = Encoding.UTF8.GetBytes(builder.ToString());
    }
}

/// <summary>Test kind: owned no-op writer lock for collaboration tests.</summary>
internal sealed class FakeLogStoreLock : ILogStoreLock
{
    public string LockPath => "fake";

    public bool Disposed { get; private set; }

    public void Dispose() => Disposed = true;
}

/// <summary>
/// Test kind: in-memory reference implementation used by the contract suite.
/// It mirrors the observable append/seal/filter/page/floor semantics without
/// touching the filesystem.
/// </summary>
internal sealed class InMemoryLogStore : ILogSink, ILogMaintenance, ILogQuery, IDisposable
{
    public const string Epoch = "memory-epoch";
    private readonly LogRetentionPolicy policy;
    private readonly List<Segment> segments = [];
    private long nextPosition = 1;
    private long floor;

    public InMemoryLogStore(LogRetentionPolicy policy)
    {
        this.policy = policy;
    }

    public long PublishedThrough { get; private set; }

    public long RetentionFloor => floor;

    public bool Retired { get; set; }

    public bool Missing { get; set; }

    public bool Busy { get; set; }

    public bool Unavailable { get; set; }

    public DateTimeOffset Now { get; set; } = LogStorageFixtures.Start;

    public ValueTask AppendBatchAsync(
        ReadOnlyMemory<LogRecord> records,
        CancellationToken cancellationToken)
    {
        if (Retired)
        {
            throw new LogStoreCorruptException("retired");
        }

        foreach (LogRecord record in records.Span)
        {
            Segment? segment = segments.Find(candidate =>
                !candidate.Sealed
                && string.Equals(candidate.Instance, record.Instance, StringComparison.Ordinal));
            if (segment is null)
            {
                segment = new Segment(record.Instance);
                segments.Add(segment);
            }

            segment.Records.Add((nextPosition, record));
            nextPosition++;
            PublishedThrough = nextPosition - 1;
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask FlushAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

    public ValueTask RunOnceAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

    public ValueTask SealStaleAsync(CancellationToken cancellationToken)
    {
        foreach (Segment segment in segments)
        {
            segment.Sealed = true;
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask ApplyRetentionAsync(CancellationToken cancellationToken)
    {
        ApplyRetentionCore(Now);
        return ValueTask.CompletedTask;
    }

    public void ApplyRetention(DateTimeOffset now) => ApplyRetentionCore(now);

    private void ApplyRetentionCore(DateTimeOffset now)
    {
        segments.RemoveAll(segment =>
            segment.Sealed
            && segment.Records.Count > 0
            && now - segment.Records[0].Record.Timestamp > policy.MaxAge);
        RecomputeFloor();
    }

    public LogPage ReadPage(LogFilter filter, LogCursor? cursor, int limit)
    {
        LogPage? statusPage = ImmediateStatusPage();
        if (statusPage is not null)
        {
            return statusPage;
        }

        if (Retired)
        {
            return RetiredPage(cursor);
        }

        if (cursor is { } supplied)
        {
            LogPage? cursorFailure = CursorFailurePage(supplied);
            if (cursorFailure is not null)
            {
                return cursorFailure;
            }
        }

        var after = cursor?.Position ?? 0;
        (long Position, LogRecord Record)[] matched = QueryRecords(filter, after, limit);
        return new LogPage(
            matched.Select(entry => entry.Record).ToArray(),
            matched.Length == 0 ? null : new LogCursor(matched[^1].Position, Epoch),
            LogPageStatus.Available);
    }

    private LogPage? ImmediateStatusPage()
    {
        if (Busy)
        {
            return new LogPage([], null, LogPageStatus.Busy);
        }

        if (Unavailable)
        {
            return new LogPage([], null, LogPageStatus.Unavailable);
        }

        if (Missing)
        {
            return new LogPage([], null, LogPageStatus.Available);
        }

        return null;
    }

    private static LogPage RetiredPage(LogCursor? cursor) => cursor is null
        ? new LogPage([], null, LogPageStatus.Available)
        : new LogPage([], null, LogPageStatus.Expired);

    private LogPage? CursorFailurePage(LogCursor cursor)
    {
        if (cursor.StoreEpoch is { Length: > 0 } epoch
            && !string.Equals(epoch, Epoch, StringComparison.Ordinal))
        {
            return new LogPage([], null, LogPageStatus.Expired);
        }

        if (cursor.Position < floor || cursor.Position > PublishedThrough)
        {
            return new LogPage([], null, LogPageStatus.Expired);
        }

        return null;
    }

    private (long Position, LogRecord Record)[] QueryRecords(LogFilter filter, long after, int limit) =>
        segments
            .SelectMany(segment => segment.Records)
            .Where(entry => entry.Position > after && Matches(entry.Record, filter))
            .OrderBy(entry => entry.Position)
            .Take(Math.Clamp(limit, 1, 500))
            .ToArray();

    public void SealAll()
    {
        foreach (Segment segment in segments)
        {
            segment.Sealed = true;
        }
    }

    public void Age(long ticks)
    {
        foreach (Segment segment in segments)
        {
            var records = new List<(long Position, LogRecord Record)>();
            foreach ((long Position, LogRecord Record) entry in segment.Records)
            {
                records.Add((entry.Position, entry.Record with
                {
                    Timestamp = entry.Record.Timestamp.AddTicks(-ticks),
                }));
            }

            segment.Records.Clear();
            segment.Records.AddRange(records);
        }
    }

    public void DeleteOldestSealed()
    {
        Segment? oldest = segments
            .Where(segment => segment.Sealed)
            .OrderBy(segment => segment.Records[0].Record.Timestamp)
            .FirstOrDefault();
        if (oldest is not null)
        {
            segments.Remove(oldest);
        }

        RecomputeFloor();
    }

    private void RecomputeFloor()
    {
        var first = segments
            .Where(segment => segment.Records.Count > 0)
            .Select(segment => segment.Records[0].Position)
            .DefaultIfEmpty(0)
            .Min();
        floor = first == 0 ? PublishedThrough : first - 1;
    }

    private static bool Matches(LogRecord record, LogFilter filter) =>
        MatchesSeverity(record, filter)
        && MatchesScope(record, filter)
        && MatchesTime(record, filter);

    private static bool MatchesSeverity(LogRecord record, LogFilter filter) =>
        filter.MinimumLevel is not { } minimum || record.Level >= minimum;

    private static bool MatchesScope(LogRecord record, LogFilter filter) =>
        (filter.Subsystem is not { } subsystem || record.Subsystem == subsystem)
        && (filter.CorrelationId is not { } correlation || record.CorrelationId == correlation)
        && (filter.TaskRef is not { } taskRef || record.TaskRef == taskRef);

    private static bool MatchesTime(LogRecord record, LogFilter filter) =>
        (filter.Since is not { } since || record.Timestamp >= since)
        && (filter.Until is not { } until || record.Timestamp <= until);

    public void Dispose()
    {
    }

    private sealed class Segment(string instance)
    {
        public string Instance { get; } = instance;

        public List<(long Position, LogRecord Record)> Records { get; } = [];

        public bool Sealed { get; set; }
    }
}

/// <summary>
/// Test kind: contract harness. The same contract cases run against the real
/// JSONL adapter and the in-memory reference.
/// </summary>
internal interface IStorageContract : IDisposable
{
    long PublishedThrough { get; }

    long RetentionFloor { get; }

    DateTimeOffset Now { get; }

    void Advance(TimeSpan by);

    void Append(IReadOnlyList<LogRecord> records);

    void SealAll();

    void ApplyRetention();

    LogPage Query(LogFilter filter, LogCursor? cursor, int limit);

    string Snapshot();
}

/// <summary>Test kind: contract harness over the real JSONL sink and query.</summary>
internal sealed class JsonlStorageContract : IStorageContract
{
    private readonly JsonlLogQuery query;

    public JsonlStorageContract(
        DateTimeOffset? start = null,
        LogRetentionPolicy? policy = null,
        string? existingRoot = null)
    {
        Root = existingRoot ?? LogStorageFixtures.NewRoot();
        Clock = TestClocks.Fixed(start ?? LogStorageFixtures.Start);
        var layout = new LogStoreLayout(Root);
        Sink = new JsonlSegmentSink(
            Clock,
            layout,
            LogStorageFixtures.Catalog(),
            new FleetRedactor(),
            policy: policy ?? LogStorageFixtures.Policy());
        Reader = new FileLogSegmentReader(layout, new LogStoreLeases());
        query = new JsonlLogQuery(
            new LogStoreDescriptor(Root),
            Reader,
            LogStorageFixtures.Catalog(),
            Clock);
    }

    public long PublishedThrough => Sink.PublishedThrough;

    public long RetentionFloor => Sink.RetentionFloor;

    public string Root { get; }

    public DateTimeOffset Now => Clock.UtcNow;

    public void Advance(TimeSpan by) => Clock.Advance(by);

    public TestClock Clock { get; }

    public JsonlSegmentSink Sink { get; }

    public FileLogSegmentReader Reader { get; }

    public void Append(IReadOnlyList<LogRecord> records) =>
        Sink.AppendBatchAsync(records.ToArray(), CancellationToken.None).AsTask().GetAwaiter().GetResult();

    public void SealAll()
    {
        Clock.Advance(TimeSpan.FromMinutes(6));
        Sink.SealStaleAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
    }

    public void ApplyRetention() =>
        Sink.ApplyRetentionAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();

    public LogPage Query(LogFilter filter, LogCursor? cursor, int limit) =>
        query.ReadPage(filter, cursor, limit);

    public string Snapshot() => LogStorageFixtures.Snapshot(Root);

    public void Dispose()
    {
        Sink.Dispose();
        LogStorageFixtures.DeleteQuietly(Root);
    }
}

/// <summary>Test kind: contract harness over the in-memory reference.</summary>
internal sealed class MemoryStorageContract : IStorageContract
{
    public MemoryStorageContract(DateTimeOffset? start = null, LogRetentionPolicy? policy = null)
    {
        Clock = TestClocks.Fixed(start ?? LogStorageFixtures.Start);
        Store = new InMemoryLogStore(policy ?? LogStorageFixtures.Policy());
    }

    public long PublishedThrough => Store.PublishedThrough;

    public long RetentionFloor => Store.RetentionFloor;

    public DateTimeOffset Now => Clock.UtcNow;

    public void Advance(TimeSpan by) => Clock.Advance(by);

    public TestClock Clock { get; }

    public InMemoryLogStore Store { get; }

    public void Append(IReadOnlyList<LogRecord> records) =>
        Store.AppendBatchAsync(records.ToArray(), CancellationToken.None).AsTask().GetAwaiter().GetResult();

    public void SealAll()
    {
        Clock.Advance(TimeSpan.FromMinutes(6));
        Store.SealAll();
    }

    public void ApplyRetention() => Store.ApplyRetention(Clock.UtcNow);

    public LogPage Query(LogFilter filter, LogCursor? cursor, int limit) =>
        Store.ReadPage(filter, cursor, limit);

    public string Snapshot() => "memory";

    public void Dispose()
    {
    }
}

internal static class StorageContracts
{
    public static IStorageContract Create(string kind) => kind == "jsonl"
        ? new JsonlStorageContract()
        : new MemoryStorageContract();

    public static IStorageContract Create(string kind, LogRetentionPolicy policy) => kind == "jsonl"
        ? new JsonlStorageContract(policy: policy)
        : new MemoryStorageContract(policy: policy);
}
