using OcFleet.Core.Logging;

namespace OcFleet.Diagnostics;

/// <summary>Immutable snapshot of counted filter and drop decisions.</summary>
public sealed record LogDropTelemetry(
    IReadOnlyList<long> FilteredByLevel,
    IReadOnlyList<long> FilteredByReason,
    IReadOnlyList<long> DroppedByLevel,
    IReadOnlyList<long> DroppedByReason)
{
    public long Filtered(LogLevel level) => FilteredByLevel[(int)level];

    public long Filtered(LogDropReason reason) => FilteredByReason[(int)reason];

    public long Dropped(LogLevel level) => DroppedByLevel[(int)level];

    public long Dropped(LogDropReason reason) => DroppedByReason[(int)reason];

    public long TotalFiltered => FilteredByLevel.Sum();

    public long TotalDropped => DroppedByLevel.Sum();
}

/// <summary>
/// Fixed per-level and per-reason counters. Interlocked updates keep the
/// producer path lock-free and allocation-free after the initial snapshot.
/// </summary>
public sealed class LogDropCounters
{
    private readonly long[] filteredByLevel = new long[Enum.GetValues<LogLevel>().Length];
    private readonly long[] filteredByReason = new long[Enum.GetValues<LogDropReason>().Length];
    private readonly long[] droppedByLevel = new long[Enum.GetValues<LogLevel>().Length];
    private readonly long[] droppedByReason = new long[Enum.GetValues<LogDropReason>().Length];

    public void Filtered(LogLevel level, LogDropReason reason)
    {
        Interlocked.Increment(ref filteredByLevel[(int)level]);
        Interlocked.Increment(ref filteredByReason[(int)reason]);
    }

    public void Dropped(LogLevel level, LogDropReason reason)
    {
        Interlocked.Increment(ref droppedByLevel[(int)level]);
        Interlocked.Increment(ref droppedByReason[(int)reason]);
    }

    public LogDropTelemetry Snapshot()
    {
        return new LogDropTelemetry(
            Array.AsReadOnly((long[])filteredByLevel.Clone()),
            Array.AsReadOnly((long[])filteredByReason.Clone()),
            Array.AsReadOnly((long[])droppedByLevel.Clone()),
            Array.AsReadOnly((long[])droppedByReason.Clone()));
    }
}
