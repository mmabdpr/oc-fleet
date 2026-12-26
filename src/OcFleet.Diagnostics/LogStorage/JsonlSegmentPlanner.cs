using System.Security.Cryptography;
using OcFleet.Core.Logging;

namespace OcFleet.Diagnostics.LogStorage;

/// <summary>
/// Pure planning rules for the segmented JSONL store: rotation, global
/// position allocation and run assignment, recovery maximum and retention
/// floor arithmetic, oldest-first retention selection, and metadata pruning.
/// It performs no I/O and owns no mutable state, so every decision is a
/// state-based unit test.
/// </summary>
public static class JsonlSegmentPlanner
{
    /// <summary>One retained segment as the planner sees it.</summary>
    public sealed record StoredSegment(
        LogSegmentInfo Info,
        LogSegmentMeta? Meta,
        long SegmentBytes,
        long AccountedBytes);

    /// <summary>Oldest-first deletion plan for one retention pass.</summary>
    public sealed record RetentionPlan(IReadOnlyList<LogSegmentInfo> Delete, bool OverBudget);

    public static long NextPosition(LogPositionState state) => state.PublishedThrough + 1;

    /// <summary>
    /// Recovery allocates above the committed state and every intact segment
    /// map, including incomplete sealed leftovers. An unreadable map can never
    /// lower the maximum.
    /// </summary>
    public static long RecoveryNextPosition(LogPositionState state, IEnumerable<LogSegmentMeta?> metas)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(metas);
        var maximum = state.PublishedThrough;
        foreach (LogSegmentMeta? meta in metas)
        {
            if (meta?.HasIntactPositionMap == true && meta.LastPosition > maximum)
            {
                maximum = meta.LastPosition;
            }
        }

        return maximum + 1;
    }

    /// <summary>
    /// Appends one allocated position to a segment's runs, merging with the
    /// previous run only when it is the exact successor. Positions are global
    /// and interleaved, so the result may contain several runs.
    /// </summary>
    public static IReadOnlyList<LogPositionRun> AppendRun(IReadOnlyList<LogPositionRun> runs, long position)
    {
        ArgumentNullException.ThrowIfNull(runs);
        ArgumentOutOfRangeException.ThrowIfLessThan(position, 1);
        var merged = new List<LogPositionRun>(runs.Count + 1);
        var appended = false;
        for (var index = 0; index < runs.Count; index++)
        {
            merged.Add(runs[index]);
        }

        if (merged.Count > 0)
        {
            LogPositionRun last = merged[^1];
            if (last.FirstPosition + last.Count == position)
            {
                merged[^1] = last with { Count = last.Count + 1 };
                appended = true;
            }
        }

        if (!appended)
        {
            merged.Add(new LogPositionRun(position, 1));
        }

        return merged;
    }

    /// <summary>
    /// Retention floor: the largest position whose every published predecessor
    /// is deleted, computed as the smallest retained first position minus one.
    /// Empty segments and segments without an intact map do not raise or lower
    /// the floor. Returns null when no retained map exists.
    /// </summary>
    public static long? RetentionFloor(IEnumerable<LogSegmentMeta?> metas)
    {
        ArgumentNullException.ThrowIfNull(metas);
        long? minimum = null;
        foreach (LogSegmentMeta? meta in metas)
        {
            if (meta?.HasIntactPositionMap != true || meta.Records == 0)
            {
                continue;
            }

            if (minimum is null || meta.FirstPosition < minimum.Value)
            {
                minimum = meta.FirstPosition;
            }
        }

        return minimum is null ? null : minimum.Value - 1;
    }

    /// <summary>
    /// Chooses sealed segments for oldest-first deletion. Oldest-first is a
    /// total order over interleaved identities: first receipt time, then first
    /// position, then file name. Age over the maximum, accounted bytes over the
    /// budget, sealed bytes over the sealed budget, and more than the maximum
    /// sealed count are OR-ed triggers; byte and count caps may delete data
    /// younger than the maximum age. Active segments are never returned.
    /// </summary>
    public static RetentionPlan SelectRetention(
        IReadOnlyList<StoredSegment> segments,
        long accountedBytes,
        LogRetentionPolicy policy,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(segments);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentOutOfRangeException.ThrowIfNegative(accountedBytes);

        StoredSegment[] sealedSegments = segments
            .Where(segment => segment.Info.Sealed)
            .OrderBy(
                segment => segment.Meta?.FirstReceiptTimestamp ?? DateTimeOffset.MinValue)
            .ThenBy(segment => segment.Meta?.FirstPosition ?? 0)
            .ThenBy(segment => segment.Info.FileName, StringComparer.Ordinal)
            .ToArray();
        var accounted = accountedBytes;
        var sealedBytes = sealedSegments.Sum(segment => segment.SegmentBytes);
        var sealedCount = sealedSegments.Length;
        var delete = new List<LogSegmentInfo>();
        foreach (StoredSegment segment in sealedSegments)
        {
            if (!HasRetentionTrigger(segment, accounted, sealedBytes, sealedCount, policy, now))
            {
                break;
            }

            delete.Add(segment.Info);
            accounted -= segment.AccountedBytes;
            sealedBytes -= segment.SegmentBytes;
            sealedCount--;
        }

        return new RetentionPlan(delete, accounted > policy.MaxAccountedBytes);
    }

    private static bool HasRetentionTrigger(
        StoredSegment segment,
        long accounted,
        long sealedBytes,
        int sealedCount,
        LogRetentionPolicy policy,
        DateTimeOffset now)
    {
        var aged = segment.Meta?.FirstReceiptTimestamp is { } firstReceipt
            && now - firstReceipt > policy.MaxAge;
        return aged
            || accounted > policy.MaxAccountedBytes
            || sealedBytes > policy.MaxSealedBytes
            || sealedCount > policy.MaxSealedSegments;
    }

    /// <summary>
    /// True when the next record must start a new segment because it would
    /// exceed the segment byte budget or the UTC receipt date changed.
    /// </summary>
    public static bool ShouldRotate(
        long activeBytes,
        int recordBytes,
        DateTimeOffset activeDate,
        DateTimeOffset receiptTimestamp,
        LogRetentionPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentOutOfRangeException.ThrowIfNegative(activeBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(recordBytes);

        if (activeBytes + recordBytes > policy.MaxSegmentBytes)
        {
            return true;
        }

        return activeDate.UtcDateTime.Date != receiptTimestamp.UtcDateTime.Date;
    }

    /// <summary>
    /// Metadata pruning. A false result guarantees the segment cannot contain a
    /// match for the filter; a segment with damaged optional pruning fields is
    /// never pruned.
    /// </summary>
    public static bool MayContain(LogSegmentMeta meta, LogFilter filter)
    {
        ArgumentNullException.ThrowIfNull(meta);
        ArgumentNullException.ThrowIfNull(filter);
        if (!meta.HasIntactPositionMap || meta.Records == 0)
        {
            return false;
        }

        return !meta.PruningIntact || MatchesPruning(meta, filter);
    }

    private static bool MatchesPruning(LogSegmentMeta meta, LogFilter filter)
    {
        return HasMatchingLevel(meta, filter)
            && HasMatchingSubsystem(meta, filter)
            && MayContainCorrelation(meta, filter)
            && MatchesTimeRange(meta, filter);
    }

    private static bool HasMatchingLevel(LogSegmentMeta meta, LogFilter filter) =>
        filter.MinimumLevel is not { } minimum
        || meta.Levels.Any(pair => pair.Key >= minimum && pair.Value > 0);

    private static bool HasMatchingSubsystem(LogSegmentMeta meta, LogFilter filter) =>
        filter.Subsystem is not { } subsystem || meta.Subsystems.Contains(subsystem);

    private static bool MayContainCorrelation(LogSegmentMeta meta, LogFilter filter) =>
        filter.CorrelationId is not { } correlation
        || meta.CorrelationBloom is not { } bloom
        || BloomMayContain(bloom, correlation);

    private static bool MatchesTimeRange(LogSegmentMeta meta, LogFilter filter) =>
        (filter.Since is not { } since
            || meta.LastTimestamp is not { } lastTimestamp
            || since <= lastTimestamp)
        && (filter.Until is not { } until
            || meta.FirstTimestamp is not { } firstTimestamp
            || until >= firstTimestamp);

    /// <summary>Builds the deterministic 524,288-bit, two-hash Bloom filter.</summary>
    public static CorrelationBloom BuildBloom(IEnumerable<string> correlations)
    {
        ArgumentNullException.ThrowIfNull(correlations);
        const int bits = 524_288;
        const int hashes = 2;
        var bytes = new byte[bits / 8];
        foreach (var correlation in correlations.Where(static correlation => correlation is not null))
        {
            AddToBloom(bytes, correlation);
        }

        return new CorrelationBloom(bits, hashes, "base64", Convert.ToBase64String(bytes));
    }

    /// <summary>Sets the two Bloom bits for one correlation identifier in place.</summary>
    public static void AddToBloom(byte[] bits, string correlation)
    {
        ArgumentNullException.ThrowIfNull(bits);
        ArgumentNullException.ThrowIfNull(correlation);
        if (bits.Length == 0)
        {
            throw new ArgumentException("the Bloom bit array cannot be empty", nameof(bits));
        }

        var count = bits.Length * 8;
        foreach (var index in BloomIndexes(correlation, count, hashes: 2))
        {
            bits[index >> 3] |= (byte)(1 << (index & 7));
        }
    }

    /// <summary>
    /// A negative Bloom answer is exact; corrupt or missing filters degrade to
    /// "scan" (true), never to a false negative.
    /// </summary>
    public static bool BloomMayContain(CorrelationBloom bloom, string correlation)
    {
        ArgumentNullException.ThrowIfNull(bloom);
        ArgumentNullException.ThrowIfNull(correlation);
        if (bloom.Bits <= 0 || bloom.Hashes <= 0 || bloom.Encoding != "base64")
        {
            return true;
        }

        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(bloom.Value);
        }
        catch (FormatException)
        {
            return true;
        }

        if (bytes.Length * 8 < bloom.Bits)
        {
            return true;
        }

        foreach (var index in BloomIndexes(correlation, bloom.Bits, bloom.Hashes))
        {
            if ((bytes[index >> 3] & (1 << (index & 7))) == 0)
            {
                return false;
            }
        }

        return true;
    }

    private static IEnumerable<int> BloomIndexes(string correlation, int bits, int hashes)
    {
        var first = Fnv1a(correlation, 0xcbf29ce484222325UL);
        var second = Fnv1a(correlation, 0x84222325cbf29ce4UL);
        for (var index = 0; index < hashes; index++)
        {
            var combined = first + ((ulong)index * second);
            yield return (int)(combined % (ulong)bits);
        }
    }

    private static ulong Fnv1a(string value, ulong seed)
    {
        var hash = seed;
        foreach (var character in value)
        {
            hash ^= character;
            hash *= 0x100000001b3UL;
        }

        return hash;
    }

    /// <summary>Lowercase wire names for the meta level histogram.</summary>
    public static string LevelName(LogLevel level) => level switch
    {
        LogLevel.Trace => "trace",
        LogLevel.Debug => "debug",
        LogLevel.Info => "info",
        LogLevel.Warn => "warn",
        LogLevel.Error => "error",
        LogLevel.Fatal => "fatal",
        _ => throw new ArgumentOutOfRangeException(nameof(level)),
    };

    /// <summary>Parses a wire level name; unknown names yield null.</summary>
    public static LogLevel? ParseLevel(string name) => name switch
    {
        "trace" => LogLevel.Trace,
        "debug" => LogLevel.Debug,
        "info" => LogLevel.Info,
        "warn" => LogLevel.Warn,
        "error" => LogLevel.Error,
        "fatal" => LogLevel.Fatal,
        _ => null,
    };

    /// <summary>SHA-256 hex digest for sealed segment diagnostics.</summary>
    public static string Digest(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }
}
