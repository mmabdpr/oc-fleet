using OcFleet.Core.Logging;

namespace OcFleet.Diagnostics;

/// <summary>
/// Pluggable sink for logging disabled by configuration or for tests. It is a
/// production adapter only in the sense that it owns the no-op behavior; the
/// persistent JSONL and SQLite adapters arrive with the storage slice.
/// </summary>
public sealed class NullLogSink : ILogSink
{
    public ValueTask AppendBatchAsync(
        ReadOnlyMemory<LogRecord> records,
        CancellationToken cancellationToken)
    {
        return ValueTask.CompletedTask;
    }

    public ValueTask FlushAsync(CancellationToken cancellationToken)
    {
        return ValueTask.CompletedTask;
    }
}
