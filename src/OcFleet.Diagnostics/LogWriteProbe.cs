using OcFleet.Core.Logging;

namespace OcFleet.Diagnostics;

/// <summary>Closed outcome of one write-and-read-back logging probe.</summary>
public enum LogWriteProbeStatus
{
    /// <summary>The marker event was written and read back from the store.</summary>
    Ok,

    /// <summary>The configured minimum level suppresses the marker event.</summary>
    LevelFiltered,

    /// <summary>The pipeline refused the marker event or the sink flush failed.</summary>
    Dropped,

    /// <summary>The store could not be queried after the marker was flushed.</summary>
    Unreadable,

    /// <summary>The flush succeeded but the marker is absent from the store.</summary>
    NotPersisted,
}

/// <summary>Probe outcome with a short, secret-free explanation.</summary>
public sealed record LogWriteProbeResult(LogWriteProbeStatus Status, string Detail)
{
    public bool Ok => Status == LogWriteProbeStatus.Ok;
}

/// <summary>
/// Verifies that a fresh event can be written through the normal logging
/// pipeline and read back from the persistent store.
/// </summary>
public interface ILogWriteProbe
{
    Task<LogWriteProbeResult> RunAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Writes one marker event (<c>logging.write_probe</c>) through the write port,
/// flushes the pipeline, then reads it back through the query port using the
/// marker's fresh correlation identifier as the nonce. The marker carries no
/// payload beyond the producing process name. Storage errors other than a
/// closed read status propagate to the caller.
/// </summary>
public sealed class LogWriteProbe(
    ILogWrite write,
    Func<CancellationToken, Task> flush,
    ILogQuery query,
    string process) : ILogWriteProbe
{
    public const string EventCode = "logging.write_probe";

    public async Task<LogWriteProbeResult> RunAsync(CancellationToken cancellationToken = default)
    {
        OperationContext context = LogCorrelation.NewRoot();
        var spec = new LogEventSpec(
            EventCode,
            LogLevel.Info,
            fields: LogFields.From(("process", LogValue.FromText(process))));
        LogAdmission admission = write.TryEmit(spec, context);
        if (admission == LogAdmission.Filtered)
        {
            return new(LogWriteProbeStatus.LevelFiltered, "the configured log level suppresses info events");
        }

        if (admission == LogAdmission.Dropped)
        {
            return new(LogWriteProbeStatus.Dropped, "the logging pipeline refused the probe event");
        }

        try
        {
            await flush(cancellationToken).ConfigureAwait(false);
        }
        catch (LogFlushException)
        {
            return new(LogWriteProbeStatus.Dropped, "the log sink failed to flush the probe event");
        }

        LogPage page = query.ReadPage(new LogFilter(CorrelationId: context.CorrelationId), null, 1);
        if (page.Status != LogPageStatus.Available)
        {
            return new(LogWriteProbeStatus.Unreadable, $"the log store is {page.Status.ToString().ToLowerInvariant()}");
        }

        return page.Records.Any(record => string.Equals(record.Event, EventCode, StringComparison.Ordinal))
            ? new(LogWriteProbeStatus.Ok, "a fresh event was written and read back")
            : new(LogWriteProbeStatus.NotPersisted, "the probe event was flushed but is absent from the store");
    }
}
