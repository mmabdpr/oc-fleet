namespace OcFleet.Core.Logging;

/// <summary>
/// Collector-only maintenance port for the persistent log store. The sink is
/// the sole writer; maintenance seals idle segments, applies retention, and
/// runs one bounded housekeeping pass. A query handler must never take this
/// port.
/// </summary>
public interface ILogMaintenance
{
    ValueTask RunOnceAsync(CancellationToken cancellationToken);

    ValueTask SealStaleAsync(CancellationToken cancellationToken);

    ValueTask ApplyRetentionAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Read-only segment access used by the log query adapter. It lists existing
/// segments, opens them for reading, reads their durable sidecar metadata, and
/// reads the committed store state. Implementations never create, repair,
/// truncate, or rewrite storage, and never assign a position from a line
/// index.
/// </summary>
public interface ILogSegmentReader
{
    IReadOnlyList<LogSegmentInfo> List(LogStoreDescriptor store);

    Stream OpenRead(LogSegmentInfo segment);

    LogSegmentMeta? ReadMeta(LogSegmentInfo segment);

    LogPositionState? ReadState(LogStoreDescriptor store);
}

/// <summary>
/// Pure path model for one log store root. It resolves the state root, the
/// segment directory, the allocation state file, the single-writer lock, and
/// the retirement marker. Core code may depend on it; only adapter code
/// performs filesystem I/O through the resolved paths.
/// </summary>
public interface ILogStoreLayout
{
    string Root { get; }

    string SegmentsDirectory { get; }

    string PositionsStatePath { get; }

    string LockPath { get; }

    string RetiredPath { get; }
}

/// <summary>Opaque handle to one store root, passed to read-only adapters.</summary>
public sealed record LogStoreDescriptor(string RootPath);

/// <summary>One existing segment and whether its file name is sealed.</summary>
public sealed record LogSegmentInfo(string FileName, bool Sealed)
{
    public string MetaFileName => FileName + ".meta.json";
}

/// <summary>
/// One run of consecutive storage positions in a segment. Positions are
/// globally allocated and interleave across active identities, so a segment
/// may contain several runs; line order inside a run matches position order.
/// </summary>
public sealed record LogPositionRun(long FirstPosition, long Count)
{
    public long LastPosition => FirstPosition + Count - 1;
}

/// <summary>
/// Durable allocation and visibility state. <see cref="PublishedThrough"/> is
/// the single committed high-water used both for the next allocation and for
/// query visibility; <see cref="RetentionFloor"/> is the largest position
/// whose every published predecessor has been deleted. A retired state belongs
/// to an old store epoch that is never served again.
/// </summary>
public sealed record LogPositionState(
    long PublishedThrough,
    long RetentionFloor,
    string Epoch,
    bool Retired)
{
    public static LogPositionState New(string epoch) => new(0, 0, epoch, false);

    /// <summary>
    /// A store epoch is a generated 32-character lowercase hexadecimal token.
    /// Rejecting anything else keeps a corrupt state file from being trusted or
    /// interpolated into a fresh allocation state.
    /// </summary>
    public static bool IsValidEpoch(string? epoch)
    {
        if (epoch is not { Length: 32 })
        {
            return false;
        }

        return epoch.All(
            character => character is (>= '0' and <= '9') or (>= 'a' and <= 'f'));
    }
}

/// <summary>Segment state values written to the sidecar metadata.</summary>
public static class LogSegmentStates
{
    public const string Open = "open";

    public const string Sealed = "sealed";
}

/// <summary>
/// Immutable sidecar metadata for one segment. The position runs, byte count,
/// and record count are the durable map a query needs; level counts, subsystem
/// names, and the correlation Bloom filter are optional pruning fields. A meta
/// whose map is intact but whose optional fields are damaged still serves
/// records and simply skips pruning.
/// </summary>
public sealed record LogSegmentMeta(
    int Version,
    string Process,
    string Instance,
    string State,
    bool Complete,
    string File,
    long Bytes,
    long Records,
    IReadOnlyList<LogPositionRun> PositionRuns,
    long FirstSequence,
    long LastSequence,
    DateTimeOffset? FirstTimestamp,
    DateTimeOffset? LastTimestamp,
    DateTimeOffset? FirstReceiptTimestamp,
    DateTimeOffset? LastReceiptTimestamp,
    long FirstPosition,
    long LastPosition,
    IReadOnlyDictionary<LogLevel, long> Levels,
    IReadOnlyList<LogSubsystem> Subsystems,
    CorrelationBloom? CorrelationBloom,
    string? Sha256,
    bool PruningIntact)
{
    public bool Sealed => string.Equals(State, LogSegmentStates.Sealed, StringComparison.Ordinal);

    /// <summary>
    /// True when the durable run map, byte count, and record count are
    /// internally consistent and may be scanned without synthesizing a
    /// position. An open meta must be incomplete; a sealed meta may be either.
    /// </summary>
    public bool HasIntactPositionMap
    {
        get
        {
            if (!HasValidHeader())
            {
                return false;
            }

            if (Records == 0)
            {
                return PositionRuns.Count == 0
                    && FirstPosition == 0
                    && LastPosition == 0;
            }

            return HasValidRunMap();
        }
    }

    private bool HasValidHeader()
    {
        return Version == LogLimits.SchemaVersion
            && !string.IsNullOrEmpty(File)
            && Bytes >= 0
            && Records >= 0
            && PositionRuns is not null
            && (State == LogSegmentStates.Open || State == LogSegmentStates.Sealed)
            && (Sealed || !Complete);
    }

    private bool HasValidRunMap()
    {
        if (!HasValidRunEndpoints())
        {
            return false;
        }

        var total = 0L;
        var previousEnd = 0L;
        foreach (LogPositionRun run in PositionRuns)
        {
            if (run.Count <= 0
                || run.FirstPosition < 1
                || (previousEnd != 0 && run.FirstPosition <= previousEnd))
            {
                return false;
            }

            previousEnd = run.LastPosition;
            total += run.Count;
        }

        return total == Records;
    }

    private bool HasValidRunEndpoints()
    {
        return PositionRuns.Count != 0
            && FirstPosition >= 1
            && FirstPosition == PositionRuns[0].FirstPosition
            && LastPosition == PositionRuns[^1].LastPosition;
    }
}

/// <summary>
/// Compact correlation membership filter. A negative answer is exact; a
/// positive answer may be a false positive and the segment is scanned.
/// </summary>
public sealed record CorrelationBloom(int Bits, int Hashes, string Encoding, string Value);

/// <summary>
/// Bounded store policy. The defaults encode the approved budget: 4 MiB
/// segments, at most 32 active identities and 128 MiB of active data, at most
/// 24 sealed segments and 96 MiB of sealed data, 224 MiB of accounted retained
/// bytes with 32 MiB of transient headroom inside a hard 256 MiB cap, seven
/// days of receipt age, and a ten-minute idle seal.
/// </summary>
public sealed record LogRetentionPolicy
{
    public int MaxSegmentBytes { get; init; } = 4 * 1024 * 1024;

    public int MaxActiveIdentities { get; init; } = 32;

    public long MaxActiveBytes { get; init; } = 128L * 1024 * 1024;

    public int MaxSealedSegments { get; init; } = 24;

    public long MaxSealedBytes { get; init; } = 96L * 1024 * 1024;

    public long MaxAccountedBytes { get; init; } = 224L * 1024 * 1024;

    public long TransientHeadroomBytes { get; init; } = 32L * 1024 * 1024;

    public long HardStoreCapBytes { get; init; } = 256L * 1024 * 1024;

    public TimeSpan MaxAge { get; init; } = TimeSpan.FromDays(7);

    public TimeSpan StaleSealAge { get; init; } = TimeSpan.FromMinutes(10);

    public int QueryPageMax { get; init; } = 500;

    public static LogRetentionPolicy Default { get; } = new();
}

/// <summary>Another writer owns the store lock.</summary>
public sealed class LogStoreBusyException : Exception
{
    public LogStoreBusyException()
        : base("another writer owns the log store lock")
    {
    }

    public LogStoreBusyException(string message)
        : base(message)
    {
    }

    public LogStoreBusyException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>Retention cannot reclaim enough space for the incoming batch.</summary>
public sealed class LogStorePressureException : Exception
{
    public LogStorePressureException()
        : base("the log store budget cannot admit the incoming batch")
    {
    }

    public LogStorePressureException(string message)
        : base(message)
    {
    }

    public LogStorePressureException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// The writer cannot allocate because the store state is missing or corrupt,
/// or because the store epoch has been retired.
/// </summary>
public sealed class LogStoreCorruptException : Exception
{
    public LogStoreCorruptException()
        : base("the log store state is corrupt or retired")
    {
    }

    public LogStoreCorruptException(string message)
        : base(message)
    {
    }

    public LogStoreCorruptException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
