namespace OcFleet.Core.Logging;

/// <summary>Severity of a structured log record, ordered from least to most severe.</summary>
public enum LogLevel
{
    Trace,
    Debug,
    Info,
    Warn,
    Error,
    Fatal,
}

/// <summary>Process family that produced a record.</summary>
public enum LogProcess
{
    Plugin,
    Engine,
    Cli,
    Daemon,
    Tui,
    Gui,
    Collector,
}

/// <summary>Stable subsystem names used by the event catalog.</summary>
public enum LogSubsystem
{
    Board,
    Delivery,
    Sync,
    Rpc,
    Transport,
    Storage,
    Ui,
    Method,
    Logging,
}

/// <summary>Outcome of the interaction an event describes.</summary>
public enum LogOutcome
{
    Ok,
    Denied,
    Error,
    Timeout,
    Cancelled,
    Degraded,
}

/// <summary>Result of a producer-side admission attempt.</summary>
public enum LogAdmission
{
    Accepted,
    Filtered,
    Dropped,
}

/// <summary>Why an event was filtered or dropped before persistence.</summary>
public enum LogDropReason
{
    BelowMinimumLevel,
    InvalidEvent,
    InvalidRecord,
    QueueFull,
    QueueContention,
    SinkFailure,
    SinkTimeout,
    Stopped,
    ShutdownAbandoned,
}

/// <summary>Result of a bounded queue enqueue attempt.</summary>
public enum LogQueueAdmission
{
    Accepted,
    Full,
    Contention,
    Closed,
}

/// <summary>Kinds supported by the typed attribute allowlist.</summary>
public enum LogValueKind
{
    Number,
    Boolean,
    Text,
    Array,
}

/// <summary>
/// Fixed protocol and pipeline limits from the structured logging design.
/// The payload cap plus the four-byte length prefix is the 65,536-byte frame
/// cap; no chunking or frame reassembly exists in schema version one.
/// </summary>
public static class LogLimits
{
    public const int SchemaVersion = 1;

    public const int RecordMaxBytes = 2_048;

    /// <summary>
    /// Reserved room for the dispatch-ordered sequence number. Producers encode
    /// a placeholder sequence of zero; the pump rewrites it with a monotonic
    /// value whose decimal form is at most 19 characters, so the measured size
    /// plus this reserve upper-bounds the dispatched wire size.
    /// </summary>
    public const int RecordSequenceReserveBytes = 20;

    public const int TextMaxLength = 400;

    public const int LengthPrefixBytes = 4;

    public const int FrameMaxBytes = 65_536;

    public const int PayloadMaxBytes = FrameMaxBytes - LengthPrefixBytes;

    public const int BatchMaxRecords = 64;

    /// <summary>
    /// Upper bound on how long a record may wait to join a batch. The local pump
    /// drains immediately whenever work exists, so this is a latency ceiling
    /// rather than a timer: a batch never waits for the delay to expire.
    /// </summary>
    public const int BatchMaxDelayMilliseconds = 25;

    public const int ProducerQueueRecords = 512;

    public const int ProducerQueueBytes = 1_048_576;

    public const int ProducerReservedRecords = 64;

    public const int ProducerReservedBytes = 131_072;

    public const int ProducerAccountedMaxBytes = 1_572_864;

    public const int CollectorQueueRecords = 2_048;

    public const int CollectorQueueBytes = 4_194_304;

    public const int CollectorReservedRecords = 256;

    public const int CollectorReservedBytes = 524_288;

    public const int MaxConnections = 32;

    public const int ConnectionFrameBuffersBytes = MaxConnections * FrameMaxBytes;

    public const int DedupeEntries = 1_024;

    public const int TraceEventsPerSecond = 2_000;

    public const int FatalSpoolFiles = 64;

    public const int FatalSpoolBytes = 4_194_304;

    public const int FatalActiveBytes = 65_536;
}
