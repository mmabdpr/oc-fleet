namespace OcFleet.Core.Logging;

/// <summary>Read-only filter accepted by the log query port.</summary>
public sealed record LogFilter(
    LogLevel? MinimumLevel = null,
    LogSubsystem? Subsystem = null,
    string? CorrelationId = null,
    string? TaskRef = null,
    DateTimeOffset? Since = null,
    DateTimeOffset? Until = null);

/// <summary>
/// Opaque logical cursor over storage order. The optional store epoch binds a
/// cursor to the store root that produced it; a cursor from another epoch is
/// expired rather than silently reinterpreted in a new store.
/// </summary>
public readonly record struct LogCursor(long Position, string? StoreEpoch = null);

/// <summary>Explicit read status; a missing store is an empty page, not an error.</summary>
public enum LogPageStatus
{
    Available,
    Expired,
    Busy,
    Unavailable,
}

/// <summary>Immutable read model returned by the log query port.</summary>
public sealed record LogPage(
    IReadOnlyList<LogRecord> Records,
    LogCursor? Next,
    LogPageStatus Status);

/// <summary>
/// Read-only query port. It returns immutable records and never emits, starts
/// a collector, creates storage, migrates, repairs, prunes, or touches the
/// board store. Implementations arrive with the persistent sink.
/// </summary>
public interface ILogQuery
{
    LogPage ReadPage(LogFilter filter, LogCursor? cursor, int limit);
}
