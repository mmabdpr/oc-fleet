namespace OcFleet.Core.Logging;

/// <summary>
/// Producer-side application write port. The command path filters, validates,
/// redacts, and enqueues; it never performs sink I/O and never waits on a
/// queue lock. Accepted means local admission only, never durable commit.
/// </summary>
public interface ILogWrite
{
    bool IsEnabled(LogLevel level);

    LogAdmission TryEmit(LogEventSpec spec, OperationContext context, LogFields? fields = null);
}

/// <summary>
/// Collector-side write port. A sink receives only schema-validated immutable
/// records. Concrete storage adapters live at the collector composition root;
/// this port is the only write path to persistent log state.
/// </summary>
public interface ILogSink
{
    ValueTask AppendBatchAsync(
        ReadOnlyMemory<LogRecord> records,
        CancellationToken cancellationToken);

    ValueTask FlushAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Owned monotonic time and delay port for the sink retry budget. The real
/// adapter wraps <c>Stopwatch</c> and <c>Task.Delay</c>; tests inject a
/// deterministic source so retry-budget boundaries never race wall time.
/// </summary>
public interface ILogTimeSource
{
    long GetTimestamp();

    TimeSpan GetElapsedTime(long startTimestamp);

    Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken);
}

/// <summary>
/// Owned redaction port. The producer calls it before building a record and the
/// collector reuses it before persistence. Implementations are fail-closed:
/// sanitizing a schema-valid field set never throws and never returns a text
/// value longer than <see cref="LogLimits.TextMaxLength"/>.
/// </summary>
public interface ILogRedactor
{
    LogFields Sanitize(LogFields fields);
}
