using System.Text;
using OcFleet.Core;
using OcFleet.Core.Logging;

namespace OcFleet.Diagnostics.LogStorage;

/// <summary>
/// Read-only query adapter over the segmented JSONL store. It reads
/// <c>positions.state</c> before listing segments and again after listing,
/// before any segment metadata, merges segments by durable position, and
/// never emits, creates storage, starts a collector, repairs, prunes, or
/// touches the board store. A missing store is an empty available page; a
/// retired epoch, a cursor below the retention floor, or a cursor above the
/// published watermark is expired.
/// </summary>
public sealed class JsonlLogQuery : ILogQuery
{
    private const int MaxPageSize = 500;

    private readonly LogStoreDescriptor store;
    private readonly ILogSegmentReader reader;
    private readonly LogCatalog catalog;
    private readonly IClock clock;

    public JsonlLogQuery(
        LogStoreDescriptor store,
        ILogSegmentReader reader,
        LogCatalog catalog,
        IClock clock)
    {
        this.store = store ?? throw new ArgumentNullException(nameof(store));
        this.reader = reader ?? throw new ArgumentNullException(nameof(reader));
        this.catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        this.clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    public LogPage ReadPage(LogFilter filter, LogCursor? cursor, int limit)
    {
        ArgumentNullException.ThrowIfNull(filter);
        var pageLimit = Math.Clamp(limit, 1, MaxPageSize);
        DateTimeOffset started = clock.UtcNow;
        var attempt = 0;
        while (true)
        {
            try
            {
                return ReadPageOnce(filter, cursor, pageLimit);
            }
            catch (FileNotFoundException)
            {
                if (attempt == 0 && clock.UtcNow - started <= TimeSpan.FromSeconds(1))
                {
                    attempt++;
                    continue;
                }

                return new LogPage([], null, LogPageStatus.Busy);
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException)
            {
                return new LogPage([], null, LogPageStatus.Unavailable);
            }
        }
    }

    private LogPage ReadPageOnce(LogFilter filter, LogCursor? cursor, int pageLimit)
    {
        // Read state before listing to preserve the committed-state ordering,
        // then re-read it after listing so a concurrent retention floor update
        // that deleted segments before the listing expires the cursor against
        // the new floor instead of returning Available for a removed position.
        _ = reader.ReadState(store);
        IReadOnlyList<LogSegmentInfo> segments = reader.List(store);
        LogPositionState? state = reader.ReadState(store);
        LogPage? early = ValidateReadState(segments, cursor, state);
        if (early is not null)
        {
            return early;
        }

        var after = cursor?.Position ?? 0;
        if (cursor is { } supplied && IsCursorExpired(supplied, after, state!))
        {
            return new LogPage([], null, LogPageStatus.Expired);
        }

        if (state!.PublishedThrough == 0)
        {
            return new LogPage([], null, LogPageStatus.Available);
        }

        var cursors = new List<SegmentCursor>();
        try
        {
            PriorityQueue<SegmentCursor, long> queue = BuildQueue(
                segments,
                filter,
                after,
                state.PublishedThrough,
                cursors);
            return DrainQueue(queue, pageLimit, state.Epoch);
        }
        finally
        {
            foreach (SegmentCursor openCursor in cursors)
            {
                openCursor.Dispose();
            }
        }
    }

    private static LogPage? ValidateReadState(
        IReadOnlyList<LogSegmentInfo> segments,
        LogCursor? cursor,
        LogPositionState? state)
    {
        if (state is null)
        {
            return MissingStatePage(segments, cursor);
        }

        if (state.Retired)
        {
            return cursor is null
                ? new LogPage([], null, LogPageStatus.Available)
                : new LogPage([], null, LogPageStatus.Expired);
        }

        return null;
    }

    private static LogPage MissingStatePage(
        IReadOnlyList<LogSegmentInfo> segments,
        LogCursor? cursor)
    {
        if (segments.Count > 0)
        {
            return new LogPage([], null, LogPageStatus.Unavailable);
        }

        return cursor is null || cursor.Value.Position == 0
            ? new LogPage([], null, LogPageStatus.Available)
            : new LogPage([], null, LogPageStatus.Expired);
    }

    private static bool IsCursorExpired(LogCursor cursor, long after, LogPositionState state)
    {
        // A cursor with no epoch is a compatibility cursor: it keeps the
        // bare-long position semantics (floor and watermark checks only).
        // Every cursor produced by this adapter carries the store epoch.
        if (cursor.StoreEpoch is { Length: > 0 } cursorEpoch
            && !string.Equals(cursorEpoch, state.Epoch, StringComparison.Ordinal))
        {
            return true;
        }

        return after < state.RetentionFloor || after > state.PublishedThrough;
    }

    private PriorityQueue<SegmentCursor, long> BuildQueue(
        IReadOnlyList<LogSegmentInfo> segments,
        LogFilter filter,
        long after,
        long publishedThrough,
        List<SegmentCursor> cursors)
    {
        var queue = new PriorityQueue<SegmentCursor, long>();
        foreach (LogSegmentInfo info in segments)
        {
            LogSegmentMeta? meta = reader.ReadMeta(info);
            if (meta is null)
            {
                // A seal can rename X.ndjson.open to X.ndjson and remove the
                // active sidecar after List captured the open name. If the
                // listed data file no longer exists, feed the page retry
                // path instead of silently dropping published positions.
                EnsureSegmentStillListed(info);
                continue;
            }

            if (!CanUseMeta(meta, filter, after))
            {
                continue;
            }

            SegmentCursor segmentCursor = CreateCursor(
                reader.OpenRead(info),
                meta,
                after,
                publishedThrough,
                filter);
            cursors.Add(segmentCursor);
            if (segmentCursor.TryLoadNext())
            {
                queue.Enqueue(segmentCursor, segmentCursor.CurrentPosition);
            }
        }

        return queue;
    }

    private void EnsureSegmentStillListed(LogSegmentInfo info)
    {
        if (!reader.List(store).Any(candidate =>
            string.Equals(candidate.FileName, info.FileName, StringComparison.Ordinal)))
        {
            throw new FileNotFoundException(
                "the listed log segment was renamed during the page read");
        }
    }

    private static bool CanUseMeta(LogSegmentMeta meta, LogFilter filter, long after)
    {
        return meta.HasIntactPositionMap
            && meta.Records != 0
            && !(meta.Sealed && !meta.Complete)
            && meta.LastPosition > after
            && JsonlSegmentPlanner.MayContain(meta, filter);
    }

    private SegmentCursor CreateCursor(
        Stream stream,
        LogSegmentMeta meta,
        long after,
        long publishedThrough,
        LogFilter filter)
    {
        try
        {
            return new SegmentCursor(
                stream,
                meta,
                after,
                publishedThrough,
                filter,
                catalog);
        }
        catch (Exception)
        {
            stream.Dispose();
            throw;
        }
    }

    private static LogPage DrainQueue(
        PriorityQueue<SegmentCursor, long> queue,
        int pageLimit,
        string epoch)
    {
        var results = new List<LogRecord>(Math.Min(pageLimit, 64));
        long lastReturned = 0;
        while (results.Count < pageLimit && queue.Count > 0)
        {
            SegmentCursor current = queue.Dequeue();
            results.Add(current.Current);
            lastReturned = current.CurrentPosition;
            if (current.TryLoadNext())
            {
                queue.Enqueue(current, current.CurrentPosition);
            }
        }

        return new LogPage(
            results,
            results.Count == 0 ? null : new LogCursor(lastReturned, epoch),
            LogPageStatus.Available);
    }

    /// <summary>
    /// One segment's position-ordered reader. It starts at the durable run
    /// containing the cursor, decodes only complete published lines, and stops
    /// at the published watermark. An invalid line stops this segment instead
    /// of synthesizing a record or a position.
    /// </summary>
    private sealed class SegmentCursor : IDisposable
    {
        private readonly StreamReader text;
        private readonly LogSegmentMeta meta;
        private readonly long watermark;
        private readonly LogFilter filter;
        private readonly LogCatalog catalog;
        private int runIndex;
        private long withinRun;
        private long linesRead;
        private bool exhausted;

        public SegmentCursor(
            Stream stream,
            LogSegmentMeta meta,
            long after,
            long watermark,
            LogFilter filter,
            LogCatalog catalog)
        {
            text = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false);
            this.meta = meta;
            this.watermark = watermark;
            this.filter = filter;
            this.catalog = catalog;
            try
            {
                Position = LocateAfter(after);
            }
            catch (Exception)
            {
                text.Dispose();
                throw;
            }
        }

        public long Position { get; private set; }

        public LogRecord Current { get; private set; } = null!;

        public long CurrentPosition { get; private set; }

        private long LocateAfter(long after)
        {
            var index = 0;
            var lineIndex = 0L;
            while (meta.PositionRuns[index].LastPosition <= after)
            {
                lineIndex += meta.PositionRuns[index].Count;
                index++;
            }

            LogPositionRun run = meta.PositionRuns[index];
            var skip = after < run.FirstPosition ? 0 : after - run.FirstPosition + 1;
            var position = after < run.FirstPosition ? run.FirstPosition : after + 1;
            for (var line = 0L; line < lineIndex + skip; line++)
            {
                if (text.ReadLine() is null)
                {
                    exhausted = true;
                    return position;
                }
            }

            runIndex = index;
            withinRun = skip;
            linesRead = lineIndex + skip;
            return position;
        }

        public bool TryLoadNext()
        {
            if (exhausted || AtLimit())
            {
                return false;
            }

            if (!TryReadRecord(out LogRecord? record))
            {
                return false;
            }

            if (TryAccept(record))
            {
                return true;
            }

            return AdvanceToNextMatch();
        }

        private bool AtLimit() => Position > watermark || linesRead >= meta.Records;

        private bool TryReadRecord(out LogRecord? record)
        {
            record = null;
            var line = text.ReadLine();
            if (line is null)
            {
                exhausted = true;
                return false;
            }

            try
            {
                record = LogRecordJson.Deserialize(line);
                return true;
            }
            catch (System.Text.Json.JsonException)
            {
                exhausted = true;
                return false;
            }
        }

        private bool TryAccept(LogRecord? record)
        {
            if (!LogRecordValidator.IsValid(record, catalog) || !Matches(record!, filter))
            {
                return false;
            }

            Current = record!;
            CurrentPosition = Position;
            MayAdvance();
            return true;
        }

        private bool AdvanceToNextMatch()
        {
            while (MayAdvance())
            {
                if (AtLimit())
                {
                    return false;
                }

                if (!TryReadRecord(out LogRecord? record))
                {
                    return false;
                }

                if (TryAccept(record))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool Matches(LogRecord record, LogFilter filter)
        {
            return MatchesLevel(record, filter)
                && MatchesSubsystem(record, filter)
                && MatchesCorrelation(record, filter)
                && MatchesTaskRef(record, filter)
                && MatchesSince(record, filter)
                && MatchesUntil(record, filter);
        }

        private static bool MatchesLevel(LogRecord record, LogFilter filter) =>
            filter.MinimumLevel is not { } minimum || record.Level >= minimum;

        private static bool MatchesSubsystem(LogRecord record, LogFilter filter) =>
            filter.Subsystem is not { } subsystem || record.Subsystem == subsystem;

        private static bool MatchesCorrelation(LogRecord record, LogFilter filter) =>
            filter.CorrelationId is not { } correlation
            || string.Equals(record.CorrelationId, correlation, StringComparison.Ordinal);

        private static bool MatchesTaskRef(LogRecord record, LogFilter filter) =>
            filter.TaskRef is not { } taskRef
            || string.Equals(record.TaskRef, taskRef, StringComparison.Ordinal);

        private static bool MatchesSince(LogRecord record, LogFilter filter) =>
            filter.Since is not { } since || record.Timestamp >= since;

        private static bool MatchesUntil(LogRecord record, LogFilter filter) =>
            filter.Until is not { } until || record.Timestamp <= until;

        private bool MayAdvance()
        {
            linesRead++;
            withinRun++;
            if (runIndex < meta.PositionRuns.Count
                && withinRun >= meta.PositionRuns[runIndex].Count)
            {
                runIndex++;
                withinRun = 0;
                if (runIndex < meta.PositionRuns.Count)
                {
                    Position = meta.PositionRuns[runIndex].FirstPosition;
                    return true;
                }

                exhausted = true;
                return false;
            }

            Position++;
            return true;
        }

        public void Dispose() => text.Dispose();
    }
}
