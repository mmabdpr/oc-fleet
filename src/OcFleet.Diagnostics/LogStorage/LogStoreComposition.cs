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
    internal LogStoreComponents(
        ILogStoreLayout layout,
        JsonlSegmentSink sink,
        FileLogSegmentReader reader,
        JsonlLogQuery query)
    {
        Layout = layout;
        Sink = sink;
        Reader = reader;
        Query = query;
    }

    public ILogStoreLayout Layout { get; }

    public JsonlSegmentSink Sink { get; }

    public ILogMaintenance Maintenance => Sink;

    public FileLogSegmentReader Reader { get; }

    public ILogQuery Query { get; }

    public void Dispose() => Sink.Dispose();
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
