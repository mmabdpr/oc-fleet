using System.Collections.Frozen;
using System.Text.Json;
using OcFleet.Core;
using OcFleet.Core.Logging;
using OcFleet.Diagnostics;
using OcFleet.Diagnostics.LogStorage;

namespace OcFleet.Engine;

/// <summary>Read or command role of one engine dispatch method.</summary>
internal enum EngineDispatchKind
{
    Query,
    Command,
}

/// <summary>
/// The engine dispatch catalog is closed: every read-only method is listed
/// here, and every other method is treated as a command. Keeping the query set
/// explicit means a query-only request can never be instrumented as a command
/// (or vice versa) without changing this list.
/// </summary>
internal static class EngineMethods
{
    private static readonly FrozenSet<string> QueryMethodNames = new[]
    {
        "ping",
        "status",
        "board_tasks",
        "context",
        "needs_tick",
        "loop_preflight",
        "loop_decision",
        "loop_status",
        "sync_plan",
        "sync_status",
        "tool",
        "board",
        "list",
        "show",
        "attachments",
        "open_attachment",
        "rules",
        "rule_show",
        "postmortems",
        "postmortem_show",
        "rules_review_status",
        "board_review_status",
        "delivery_status",
        "delivery_list",
        "stats",
        "quota",
        "doctor",
    }.ToFrozenSet(StringComparer.Ordinal);

    internal static EngineDispatchKind Classify(string method) =>
        QueryMethodNames.Contains(method) ? EngineDispatchKind.Query : EngineDispatchKind.Command;

    internal static IReadOnlyCollection<string> QueryNames => QueryMethodNames;
}

/// <summary>
/// Narrow engine-owned logging facade. Handlers never receive this type; only
/// the engine host observes dispatch and lifecycle outcomes through it.
/// </summary>
internal interface IEngineLog
{
    void PipelineStarted();

    void PipelineStopped();

    void HostStarted(int protocol);

    void HostStopped(int protocol, TimeSpan uptime);

    void RequestRejected(string? method, string reason);

    void Dispatch(
        EngineDispatchKind kind,
        string method,
        LogOutcome outcome,
        long durationMicroseconds,
        string? errorCode);

    void UserAction(string method, LogOutcome outcome);

    void LoggingFallback(string reason);
}

/// <summary>
/// Composition-root facade for the engine host. The host depends on this
/// engine-owned interface, not on the diagnostics pipeline, queue, sink, or
/// store, so logging stays an observation at the entry point.
/// </summary>
internal interface IEngineLogging
{
    IEngineLog Log { get; }

    ValueTask StartAsync(int protocol);

    ValueTask StopAsync(int protocol, TimeSpan uptime);
}

/// <summary>
/// Structured engine event adapter over the owned logging write port. Every
/// event is cataloged and bounded; request parameters, exception messages, and
/// other payloads are never part of the emitted fields.
/// </summary>
internal sealed class EngineLog : IEngineLog
{
    private static readonly FrozenSet<string> DispatchErrors = new[]
    {
        "invalid_request",
        "invalid_params",
        "unknown_method",
        "fleet_error",
        "internal_error",
    }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenSet<string> RejectionReasons = new[]
    {
        "invalid_request",
        "invalid_params",
        "unknown_method",
    }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly LogFields EngineProcess = LogFields.From(
        ("process", LogValue.FromText("engine")));

    private readonly ILogWrite write;
    private readonly OperationContext context;

    internal EngineLog(ILogWrite write)
    {
        ArgumentNullException.ThrowIfNull(write);
        this.write = write;
        context = LogCorrelation.NewRoot();
    }

    public void PipelineStarted() =>
        EmitLifecycle("logging.pipeline.start", LogLevel.Info, EngineProcess);

    public void PipelineStopped() =>
        EmitLifecycle("logging.pipeline.stop", LogLevel.Info, EngineProcess);

    public void HostStarted(int protocol) =>
        EmitLifecycle(
            "engine.host.start",
            LogLevel.Info,
            LogFields.From(("protocol", LogValue.FromInteger(protocol))));

    public void HostStopped(int protocol, TimeSpan uptime) =>
        EmitLifecycle(
            "engine.host.stop",
            LogLevel.Info,
            LogFields.From(
                ("protocol", LogValue.FromInteger(protocol)),
                ("uptime_ms", LogValue.FromInteger((long)uptime.TotalMilliseconds))));

    public void RequestRejected(string? method, string reason)
    {
        var fields = method is null
            ? LogFields.From(("reason", LogValue.FromText(reason)))
            : LogFields.From(
                ("reason", LogValue.FromText(reason)),
                ("method", LogValue.FromText(method)));
        Emit("engine.request.rejected", LogLevel.Warn, fields: fields);
    }

    public void Dispatch(
        EngineDispatchKind kind,
        string method,
        LogOutcome outcome,
        long durationMicroseconds,
        string? errorCode)
    {
        var command = kind == EngineDispatchKind.Command;
        Emit(
            command ? "engine.command.dispatch" : "engine.query.dispatch",
            command ? LogLevel.Info : LogLevel.Debug,
            outcome,
            durationMicroseconds,
            NormalizeDispatchError(errorCode),
            LogFields.From(("method", LogValue.FromText(method))));
    }

    public void UserAction(string method, LogOutcome outcome) =>
        Emit(
            "engine.user.action",
            LogLevel.Info,
            outcome,
            fields: LogFields.From(("method", LogValue.FromText(method))));

    public void LoggingFallback(string reason) =>
        EmitLifecycle(
            "engine.logging.fallback",
            LogLevel.Warn,
            LogFields.From(("reason", LogValue.FromText(reason))));

    /// <summary>
    /// Emits one cataloged warning per nonzero drop reason. Called once during
    /// shutdown, before the pipeline stop event, so accounting survives the
    /// shutdown flush.
    /// </summary>
    internal void ReportDrops(LogDropTelemetry drops)
    {
        foreach (var reason in Enum.GetValues<LogDropReason>())
        {
            var count = drops.Dropped(reason);
            if (count > 0)
            {
                EmitLifecycle(
                    "logging.pipeline.dropped",
                    LogLevel.Warn,
                    LogFields.From(
                        ("count", LogValue.FromInteger(count)),
                        ("reason", LogValue.FromText(ReasonText(reason)))));
            }
        }
    }

    internal static string ReasonText(LogDropReason reason) =>
        JsonNamingPolicy.SnakeCaseLower.ConvertName(reason.ToString());

    internal static string? NormalizeDispatchError(string? errorCode) =>
        errorCode is null
            ? null
            : DispatchErrors.Contains(errorCode) ? errorCode : "fleet_error";

    internal static string RejectionReason(string? errorCode) =>
        errorCode is not null && RejectionReasons.Contains(errorCode)
            ? errorCode
            : "engine_error";

    /// <summary>
    /// Lifecycle emissions happen once at host start or shutdown, so a bounded
    /// retry loop can absorb the queue admission gate without touching the
    /// request path. Request dispatch events remain strictly non-blocking.
    /// </summary>
    private void EmitLifecycle(string eventCode, LogLevel level, LogFields fields)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (Emit(eventCode, level, fields: fields) == LogAdmission.Accepted)
            {
                return;
            }

            Thread.Sleep(1);
        }
    }

    private LogAdmission Emit(
        string eventCode,
        LogLevel level,
        LogOutcome? outcome = null,
        long? durationMicroseconds = null,
        string? errorCode = null,
        LogFields? fields = null)
    {
        return write.TryEmit(
            new LogEventSpec(
                eventCode,
                level,
                outcome,
                durationMicroseconds,
                attempt: 1,
                errorCode,
                fields),
            context);
    }
}

/// <summary>No-op engine log used by hosts that run without instrumentation.</summary>
internal sealed class NullEngineLog : IEngineLog
{
    public void PipelineStarted()
    {
    }

    public void PipelineStopped()
    {
    }

    public void HostStarted(int protocol)
    {
    }

    public void HostStopped(int protocol, TimeSpan uptime)
    {
    }

    public void RequestRejected(string? method, string reason)
    {
    }

    public void Dispatch(
        EngineDispatchKind kind,
        string method,
        LogOutcome outcome,
        long durationMicroseconds,
        string? errorCode)
    {
    }

    public void UserAction(string method, LogOutcome outcome)
    {
    }

    public void LoggingFallback(string reason)
    {
    }
}

/// <summary>No-op logging facade used by tests and hosts with logging disabled.</summary>
internal sealed class NullEngineLogging : IEngineLogging
{
    private readonly NullEngineLog log = new();

    public IEngineLog Log => log;

    public ValueTask StartAsync(int protocol) => ValueTask.CompletedTask;

    public ValueTask StopAsync(int protocol, TimeSpan uptime) => ValueTask.CompletedTask;
}

/// <summary>Backend opened by the engine composition root at host start.</summary>
internal sealed record EngineLoggingBackend(
    LogPipeline Pipeline,
    IDisposable? Store,
    string? FallbackReason);

/// <summary>
/// Owns the one engine logging pipeline and the persistent JSONL store behind
/// it. The store and pipeline are opened lazily at host start, so building the
/// engine host does not touch the user log directory, and shutdown is one
/// bounded pipeline disposal followed by the store disposal.
/// </summary>
internal sealed class EngineLoggingRuntime : IEngineLogging
{
    private readonly ILogStoreLayout layout;
    private readonly Func<ILogStoreLayout, EngineLoggingBackend> open;
    private LogPipeline? pipeline;
    private EngineLog? engineLog;
    private IDisposable? store;

    internal EngineLoggingRuntime(ILogStoreLayout layout)
        : this(layout, EngineLoggingComposition.Open)
    {
    }

    internal EngineLoggingRuntime(
        ILogStoreLayout layout,
        Func<ILogStoreLayout, EngineLoggingBackend> open)
    {
        this.layout = layout ?? throw new ArgumentNullException(nameof(layout));
        this.open = open ?? throw new ArgumentNullException(nameof(open));
    }

    public IEngineLog Log =>
        engineLog ?? throw new InvalidOperationException("engine logging has not started");

    /// <summary>True when the persistent JSONL store owns the active pipeline.</summary>
    internal bool UsesPersistentStore => store is not null;

    public async ValueTask StartAsync(int protocol)
    {
        if (pipeline is not null)
        {
            throw new InvalidOperationException("engine logging is already started");
        }

        var backend = open(layout);
        pipeline = backend.Pipeline;
        store = backend.Store;
        engineLog = new EngineLog(pipeline);
        engineLog.PipelineStarted();
        await FlushQuietlyAsync(pipeline).ConfigureAwait(false);
        engineLog.HostStarted(protocol);
        await FlushQuietlyAsync(pipeline).ConfigureAwait(false);
        if (backend.FallbackReason is not null)
        {
            engineLog.LoggingFallback(backend.FallbackReason);
            await FlushQuietlyAsync(pipeline).ConfigureAwait(false);
        }
    }

    public async ValueTask StopAsync(int protocol, TimeSpan uptime)
    {
        var activePipeline = pipeline
            ?? throw new InvalidOperationException("engine logging has not started");
        var activeLog = engineLog!;
        await FlushQuietlyAsync(activePipeline).ConfigureAwait(false);
        activeLog.HostStopped(protocol, uptime);
        await FlushQuietlyAsync(activePipeline).ConfigureAwait(false);
        activeLog.ReportDrops(activePipeline.Stats().Drops);
        await FlushQuietlyAsync(activePipeline).ConfigureAwait(false);
        activeLog.PipelineStopped();
        await activePipeline.DisposeAsync().ConfigureAwait(false);
        store?.Dispose();
        pipeline = null;
        engineLog = null;
        store = null;
    }

    private static async ValueTask FlushQuietlyAsync(LogPipeline pipeline)
    {
        try
        {
            await pipeline.FlushAsync().ConfigureAwait(false);
        }
        catch (LogFlushException)
        {
            // Shutdown and startup must continue even when a sink flush fails;
            // the pipeline already counted the bounded failure.
        }
    }
}

/// <summary>
/// Opens the one engine logging backend: segmented JSONL by default, with a
/// counted no-op sink when the store lock is held or the store cannot be
/// opened. The fallback keeps the engine available and is reported through the
/// cataloged fallback event instead of failing startup.
/// </summary>
internal static class EngineLoggingComposition
{
    internal static EngineLoggingBackend Open(ILogStoreLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        var clock = new SystemClock();
        var catalog = LogCatalog.CreateCore();
        var redactor = new FleetRedactor();
        ILogSink sink;
        IDisposable? store = null;
        string? fallbackReason = null;
        try
        {
            var components = LogStoreComposition.Create(layout, clock, catalog, redactor);
            sink = components.Sink;
            store = components;
        }
        catch (Exception exception) when (IsStoreUnavailable(exception))
        {
            sink = new NullLogSink();
            fallbackReason = FallbackReason(exception);
        }

        var options = new LogPipelineOptions
        {
            Instance = LogPipelineOptions.NewInstanceId(),
            Build = FleetEngine.EngineVersion,
            Process = LogProcess.Engine,
        };
        var pipeline = LoggingComposition.CreatePipeline(options, sink, clock, catalog, redactor);
        return new EngineLoggingBackend(pipeline, store, fallbackReason);
    }

    internal static bool IsStoreUnavailable(Exception exception) =>
        exception is LogStoreBusyException or IOException or UnauthorizedAccessException;

    internal static string FallbackReason(Exception exception) =>
        exception is LogStoreBusyException ? "store_busy" : "store_unavailable";
}
