using OcFleet.Core;
using OcFleet.Core.Logging;

namespace OcFleet.Diagnostics.LogStorage;

/// <summary>
/// Collector composition root for the persistent JSONL store. It wires the
/// single-writer sink, maintenance adapter, read-only segment reader, and
/// read-only query over one owned layout and lease registry. It contains no
/// business logic and does not touch the board store or EF context.
/// </summary>
public sealed class LogStoreComponents : IDisposable
{
    private readonly JsonlSegmentSink sink;

    internal LogStoreComponents(
        ILogStoreLayout layout,
        JsonlSegmentSink sink,
        FileLogSegmentReader reader,
        JsonlLogQuery query)
    {
        Layout = layout;
        this.sink = sink;
        Reader = reader;
        Query = query;
    }

    /// <summary>
    /// The composition root exposes only owned ports; concrete adapters stay
    /// private so consumers cannot bypass the write or read contract.
    /// </summary>
    public ILogStoreLayout Layout { get; }

    public ILogSink Sink => sink;

    public ILogMaintenance Maintenance => sink;

    public ILogSegmentReader Reader { get; }

    public ILogQuery Query { get; }

    public void Dispose() => sink.Dispose();
}

/// <summary>Factory for the JSONL storage slice.</summary>
public static class LogStoreComposition
{
    public static LogStoreComponents Create(
        string root,
        IClock clock,
        LogCatalog catalog,
        ILogRedactor redactor,
        LogRetentionPolicy? policy = null,
        LogStorageCounters? counters = null)
    {
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(redactor);
        var layout = new LogStoreLayout(root);
        return Create(layout, clock, catalog, redactor, policy, counters);
    }

    public static LogStoreComponents Create(
        ILogStoreLayout layout,
        IClock clock,
        LogCatalog catalog,
        ILogRedactor redactor,
        LogRetentionPolicy? policy = null,
        LogStorageCounters? counters = null)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(redactor);
        var leases = new LogStoreLeases();
        var sink = new JsonlSegmentSink(
            clock,
            layout,
            catalog,
            redactor,
            lockLease: null,
            policy,
            counters,
            leases);
        var reader = new FileLogSegmentReader(layout, leases);
        var query = new JsonlLogQuery(
            new LogStoreDescriptor(layout.Root),
            reader,
            catalog,
            clock);
        return new LogStoreComponents(layout, sink, reader, query);
    }
}
