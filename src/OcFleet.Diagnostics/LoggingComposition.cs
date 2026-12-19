using OcFleet.Core;
using OcFleet.Core.Logging;

namespace OcFleet.Diagnostics;

/// <summary>
/// Logging composition root. Entry points call this factory and inject the
/// resulting write port; concrete queue, gate, catalog, and redactor choices
/// stay here instead of leaking into producers.
/// </summary>
public static class LoggingComposition
{
    public static LogPipeline CreatePipeline(
        LogPipelineOptions options,
        ILogSink sink,
        IClock clock,
        LogCatalog? catalog = null,
        ILogRedactor? redactor = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(sink);
        ArgumentNullException.ThrowIfNull(clock);
        return new LogPipeline(
            sink,
            new BoundedLogQueue(LogQueueLimits.Producer, new MonitorLogQueueGate()),
            catalog ?? LogCatalog.CreateCore(),
            redactor ?? new FleetRedactor(),
            clock,
            new SystemLogTimeSource(),
            options);
    }

    /// <summary>
    /// Collector FIFO factory for the collector host. The queue is bounded at
    /// 2,048 records / 4 MiB with the same reserved fraction as a producer.
    /// </summary>
    public static BoundedLogQueue CreateCollectorQueue()
    {
        return new BoundedLogQueue(LogQueueLimits.Collector, new MonitorLogQueueGate());
    }
}
