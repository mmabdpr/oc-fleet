using System.Collections.Frozen;
using System.Text;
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
        "doctor",
    }.ToFrozenSet(StringComparer.Ordinal);

    internal static EngineDispatchKind Classify(string method) =>
        QueryMethodNames.Contains(method) ? EngineDispatchKind.Query : EngineDispatchKind.Command;

    /// <summary>
    /// Resolves the dispatch label and the token recorded for one request. The
    /// generic <c>tool</c> method wraps every <c>fleet_*</c> operation, so the
    /// wrapped name decides whether the observation is a query or a command;
    /// the wrapper itself is never recorded as the observed method.
    /// </summary>
    internal static EngineDispatchClass ClassifyRequest(string method, JsonElement parameters)
    {
        if (!string.Equals(method, "tool", StringComparison.Ordinal))
        {
            return new EngineDispatchClass(Classify(method), method);
        }

        if (parameters.ValueKind == JsonValueKind.Object
            && parameters.TryGetProperty("name", out var name)
            && name.ValueKind == JsonValueKind.String)
        {
            var toolName = name.GetString()!;
            if (toolName.Length > "fleet_".Length
                && toolName.StartsWith("fleet_", StringComparison.Ordinal))
            {
                var wrapped = toolName["fleet_".Length..];
                return new EngineDispatchClass(Classify(wrapped), wrapped);
            }
        }

        return new EngineDispatchClass(EngineDispatchKind.Command, "tool");
    }

    private static readonly FrozenSet<string> TaskIdMethodNames = new[]
    {
        "show",
        "refine",
        "dep",
        "claim",
        "attach",
        "attach_file",
        "attachments",
        "open_attachment",
        "remove_attachment",
        "heartbeat",
        "checkpoint",
        "handoff",
        "submit",
        "review",
        "verify",
        "finish",
        "deliver",
        "delivery",
        "delivery_status",
        "delivery_review",
        "merge_pr",
        "block",
        "cancel",
        "unblock",
        "retry",
        "assume",
        "archive",
        "restore",
    }.ToFrozenSet(StringComparer.Ordinal);

    internal static IReadOnlyCollection<string> QueryNames => QueryMethodNames;

    /// <summary>
    /// Returns the parameters that describe the requested operation for
    /// logging context purposes. For the generic tool wrapper this is the
    /// nested input object; otherwise the request parameters are unchanged.
    /// </summary>
    internal static JsonElement LoggingParameters(string method, JsonElement parameters)
    {
        if (string.Equals(method, "tool", StringComparison.Ordinal)
            && parameters.ValueKind == JsonValueKind.Object
            && parameters.TryGetProperty("input", out var input)
            && input.ValueKind == JsonValueKind.Object)
        {
            return input;
        }

        return parameters;
    }

    /// <summary>
    /// Extracts the raw task identifier from a task-scoped method's request
    /// parameters. Only this narrow identifier is hashed into the operation
    /// context; no free-form parameter is retained.
    /// </summary>
    internal static string? TaskIdentifier(string method, JsonElement parameters)
    {
        if (!TaskIdMethodNames.Contains(method) || parameters.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var name = string.Equals(method, "assume", StringComparison.Ordinal) ? "task_id" : "id";
        return ReadIdentifier(parameters, name);
    }

    internal static string? SessionIdentifier(
        string method,
        JsonElement parameters,
        JsonElement loggingParameters)
    {
        if (loggingParameters.ValueKind == JsonValueKind.Object
            && loggingParameters.TryGetProperty("session", out var session))
        {
            return session.ValueKind == JsonValueKind.String
                ? NormalizeIdentifier(session.GetString())
                : null;
        }

        return string.Equals(method, "tool", StringComparison.Ordinal)
            ? ReadIdentifier(parameters, "session")
            : null;
    }

    private static string? ReadIdentifier(JsonElement element, string name)
    {
        return element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.String
                ? NormalizeIdentifier(value.GetString())
                : null;
    }

    private static string? NormalizeIdentifier(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value;
}

/// <summary>One resolved engine dispatch label and its recorded method token.</summary>
internal readonly record struct EngineDispatchClass(EngineDispatchKind Kind, string Method);

/// <summary>
/// Narrow engine-owned logging facade. Handlers never receive this type; only
/// the engine host observes dispatch and lifecycle outcomes through it.
/// </summary>
internal interface IEngineLog
{
    /// <summary>Starts one request-scoped correlation context.</summary>
    OperationContext NewOperation(
        string? correlationId = null,
        string? workspace = null,
        string? taskId = null,
        string? sessionId = null);

    void PipelineStarted();

    void PipelineStopped();

    void HostStarted(int protocol);

    void HostStopped(int protocol, TimeSpan uptime);

    void RequestRejected(OperationContext operation, string? method, string reason);

    void Dispatch(
        OperationContext operation,
        EngineDispatchKind kind,
        string method,
        LogOutcome outcome,
        long durationMicroseconds,
        string? errorCode);

    void UserAction(OperationContext operation, string method, LogOutcome outcome);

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

    /// <summary>
    /// The closed fallback reason when the persistent store is unavailable,
    /// or <see langword="null"/> when the active pipeline persists records.
    /// </summary>
    string? FallbackReason { get; }

    ValueTask StartAsync(int protocol);

    /// <summary>Reports drop totals collected since the previous report.</summary>
    void ReportDrops();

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
    private readonly ILogRefHasher refHasher;
    private readonly OperationContext lifecycleContext = LogCorrelation.NewRoot();
    private readonly long[] reportedDrops = new long[Enum.GetValues<LogDropReason>().Length];

    internal EngineLog(ILogWrite write)
        : this(write, new MissingLogRefHasher())
    {
    }

    internal EngineLog(ILogWrite write, ILogRefHasher refHasher)
    {
        ArgumentNullException.ThrowIfNull(write);
        ArgumentNullException.ThrowIfNull(refHasher);
        this.write = write;
        this.refHasher = refHasher;
    }

    public OperationContext NewOperation(
        string? correlationId = null,
        string? workspace = null,
        string? taskId = null,
        string? sessionId = null)
    {
        var trace = string.IsNullOrWhiteSpace(correlationId)
            ? LogCorrelation.NewTraceId()
            : correlationId;
        return new OperationContext(
            trace,
            LogCorrelation.NewSpanId(),
            parentSpanId: null,
            workspaceRef: refHasher.Hash(LogRefKind.Workspace, workspace),
            taskRef: refHasher.Hash(LogRefKind.Task, taskId),
            sessionRef: refHasher.Hash(LogRefKind.Session, sessionId));
    }

    public void PipelineStarted() =>
        EmitLifecycle(lifecycleContext, "logging.pipeline.start", LogLevel.Info, EngineProcess);

    public void PipelineStopped() =>
        EmitLifecycle(lifecycleContext, "logging.pipeline.stop", LogLevel.Info, EngineProcess);

    public void HostStarted(int protocol) =>
        EmitLifecycle(
            lifecycleContext,
            "engine.host.start",
            LogLevel.Info,
            LogFields.From(("protocol", LogValue.FromInteger(protocol))));

    public void HostStopped(int protocol, TimeSpan uptime) =>
        EmitLifecycle(
            lifecycleContext,
            "engine.host.stop",
            LogLevel.Info,
            LogFields.From(
                ("protocol", LogValue.FromInteger(protocol)),
                ("uptime_ms", LogValue.FromInteger((long)uptime.TotalMilliseconds))));

    public void RequestRejected(OperationContext operation, string? method, string reason)
    {
        var fields = method is null
            ? LogFields.From(("reason", LogValue.FromText(reason)))
            : LogFields.From(
                ("reason", LogValue.FromText(reason)),
                ("method", LogValue.FromText(method)));
        Emit(operation, "engine.request.rejected", LogLevel.Warn, fields: fields);
    }

    public void Dispatch(
        OperationContext operation,
        EngineDispatchKind kind,
        string method,
        LogOutcome outcome,
        long durationMicroseconds,
        string? errorCode)
    {
        var command = kind == EngineDispatchKind.Command;
        Emit(
            operation,
            command ? "engine.command.dispatch" : "engine.query.dispatch",
            command ? LogLevel.Info : LogLevel.Debug,
            outcome,
            durationMicroseconds,
            NormalizeDispatchError(errorCode),
            LogFields.From(("method", LogValue.FromText(method))));
    }

    public void UserAction(OperationContext operation, string method, LogOutcome outcome) =>
        Emit(
            operation,
            "engine.user.action",
            LogLevel.Info,
            outcome,
            fields: LogFields.From(("method", LogValue.FromText(method))));

    public void LoggingFallback(string reason) =>
        EmitLifecycle(
            lifecycleContext,
            "engine.logging.fallback",
            LogLevel.Warn,
            LogFields.From(("reason", LogValue.FromText(reason))));

    /// <summary>
    /// Emits one cataloged warning per drop reason whose total grew since the
    /// previous report. The host reports after each request and once more
    /// during shutdown, so a long-running process surfaces new drops without
    /// repeating totals that were already recorded.
    /// </summary>
    internal void ReportDrops(LogDropTelemetry drops)
    {
        foreach (var reason in Enum.GetValues<LogDropReason>())
        {
            var total = drops.Dropped(reason);
            var reported = reportedDrops[(int)reason];
            if (total > reported
                && EmitLifecycle(
                    lifecycleContext,
                    "logging.pipeline.dropped",
                    LogLevel.Warn,
                    LogFields.From(
                        ("count", LogValue.FromInteger(total - reported)),
                        ("reason", LogValue.FromText(ReasonText(reason))))))
            {
                reportedDrops[(int)reason] = total;
            }
        }
    }

    internal static string ReasonText(LogDropReason reason) =>
        JsonNamingPolicy.SnakeCaseLower.ConvertName(reason.ToString());

    internal static string? NormalizeDispatchError(string? errorCode) =>
        errorCode is null
            ? null
            : DispatchErrors.Contains(errorCode) ? errorCode : "fleet_error";

    internal static bool IsRejectionReason(string? errorCode) =>
        errorCode is not null && RejectionReasons.Contains(errorCode);

    internal static string RejectionReason(string? errorCode) =>
        IsRejectionReason(errorCode) ? errorCode! : "engine_error";

    /// <summary>
    /// Lifecycle and drop-accounting emissions are infrequent, so a bounded
    /// retry loop can absorb the queue admission gate; a refused drop report is
    /// retried by the next report instead of being marked as recorded. Request
    /// dispatch events remain strictly non-blocking.
    /// </summary>
    private bool EmitLifecycle(
        OperationContext operation,
        string eventCode,
        LogLevel level,
        LogFields fields)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (Emit(operation, eventCode, level, fields: fields) == LogAdmission.Accepted)
            {
                return true;
            }

            Thread.Sleep(1);
        }

        return false;
    }

    private LogAdmission Emit(
        OperationContext operation,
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
            operation);
    }
}

/// <summary>
/// Structured quota-probe diagnostics adapter over the owned filesystem port.
/// Emits one bounded JSONL entry per probe command so per-model error codes
/// and warnings survive outside the plan without exposing raw probe output.
/// Query paths never receive this write adapter.
/// </summary>
internal sealed class EngineQuotaDiagnosticsLog(IFleetFileSystem files) : IQuotaDiagnosticsLog
{
    private const long MaxLogBytes = 5 * 1024 * 1024;
    private static readonly JsonSerializerOptions LineJson = new(FleetJson.Options)
    {
        WriteIndented = false,
    };
    private readonly FleetRedactor redactor = new();

    public void Record(string root, QuotaProbeDiagnostics diagnostics)
    {
        try
        {
            var target = Path.Combine(root, FleetRoot.FleetDir, "logs", "loading.jsonl");
            files.CreateDirectory(Path.GetDirectoryName(target)!);
            var entry = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["ts"] = diagnostics.Plan.GeneratedAt,
                ["event"] = "quota_probe",
                ["root"] = root,
                ["probe_ok"] = diagnostics.Plan.ProbeOk,
                ["probe_error"] = Sanitize(diagnostics.Plan.ProbeError),
                ["degraded"] = diagnostics.Plan.Degraded,
                ["cached"] = diagnostics.Plan.Cached,
                ["attempts"] = diagnostics.Attempts,
                ["config_errors"] = diagnostics.Plan.ConfigErrors
                    .Select(item => redactor.SanitizeText(item))
                    .ToArray(),
                ["models"] = diagnostics.Plan.Smart
                    .Select(item => new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["family"] = item.Family,
                        ["status"] = item.Status,
                        ["rank"] = item.Rank,
                        ["error"] = Sanitize(item.Error),
                        ["warnings"] = item.Warnings
                            .Select(warning => redactor.SanitizeText(warning))
                            .ToArray(),
                    })
                    .ToArray(),
            };
            var line = JsonSerializer.Serialize(entry, LineJson) + files.NewLine;
            if (files.FileExists(target) && files.GetFileLength(target) + line.Length > MaxLogBytes)
            {
                var rotated = target + ".1";
                files.DeleteFile(rotated);
                files.Move(target, rotated);
            }

            files.AppendAllText(target, line, Encoding.UTF8);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Diagnostics must never fail the quota probe or board operation.
            _ = exception;
        }
    }

    private string? Sanitize(string? value) =>
        value is null ? null : redactor.SanitizeText(value);
}

/// <summary>No-op engine log used by hosts that run without instrumentation.</summary>
internal sealed class NullEngineLog : IEngineLog
{
    public OperationContext NewOperation(
        string? correlationId = null,
        string? workspace = null,
        string? taskId = null,
        string? sessionId = null) => LogCorrelation.NewRoot();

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

    public void RequestRejected(OperationContext operation, string? method, string reason)
    {
    }

    public void Dispatch(
        OperationContext operation,
        EngineDispatchKind kind,
        string method,
        LogOutcome outcome,
        long durationMicroseconds,
        string? errorCode)
    {
    }

    public void UserAction(OperationContext operation, string method, LogOutcome outcome)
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

    public string? FallbackReason => null;

    public ValueTask StartAsync(int protocol) => ValueTask.CompletedTask;

    public void ReportDrops()
    {
    }

    public ValueTask StopAsync(int protocol, TimeSpan uptime) => ValueTask.CompletedTask;
}

/// <summary>
/// Hasher used when no installation salt is available: every reference stays
/// absent rather than falling back to a raw identifier or an in-memory key.
/// </summary>
internal sealed class MissingLogRefHasher : ILogRefHasher
{
    public string? Hash(LogRefKind kind, string? identifier) => null;
}

/// <summary>Backend opened by the engine composition root at host start.</summary>
internal sealed record EngineLoggingBackend(
    LogPipeline Pipeline,
    IDisposable? Store,
    string? FallbackReason)
{
    public ILogRefHasher RefHasher { get; init; } = new MissingLogRefHasher();
}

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

    /// <summary>
    /// The closed fallback reason when the active pipeline cannot persist
    /// records; cleared when the runtime stops.
    /// </summary>
    public string? FallbackReason { get; private set; }

    /// <summary>True when the persistent JSONL store owns the active pipeline.</summary>
    internal bool UsesPersistentStore => store is not null;

    public void ReportDrops()
    {
        if (engineLog is null)
        {
            return;
        }

        engineLog.ReportDrops(pipeline!.Stats().Drops);
    }

    public async ValueTask StartAsync(int protocol)
    {
        if (pipeline is not null)
        {
            throw new InvalidOperationException("engine logging is already started");
        }

        var backend = open(layout);
        pipeline = backend.Pipeline;
        store = backend.Store;
        FallbackReason = backend.FallbackReason;
        engineLog = new EngineLog(pipeline, backend.RefHasher);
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
        ReportDrops();
        await FlushQuietlyAsync(activePipeline).ConfigureAwait(false);
        activeLog.PipelineStopped();
        await activePipeline.DisposeAsync().ConfigureAwait(false);
        store?.Dispose();
        pipeline = null;
        engineLog = null;
        store = null;
        FallbackReason = null;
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
/// no-op sink when the store lock is held or the store cannot be opened. The
/// fallback keeps the engine available; its closed reason is reported through
/// the cataloged fallback event, exposed on the facade for the host to write to
/// stderr, and never fails startup.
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
        ILogRefHasher refHasher = new MissingLogRefHasher();
        IDisposable? store = null;
        string? fallbackReason = null;
        try
        {
            var components = LogStoreComposition.Create(layout, clock, catalog, redactor);
            try
            {
                // The sink still holds the exclusive writer lease here, so the
                // salt is created at most once by the writer engine.
                refHasher = LogRefHasher.OpenWriter(layout);
            }
            catch (Exception)
            {
                components.Dispose();
                throw;
            }

            sink = components.Sink;
            store = components;
        }
        catch (Exception exception) when (IsStoreUnavailable(exception))
        {
            sink = new NullLogSink();
            fallbackReason = FallbackReason(exception);
            refHasher = new MissingLogRefHasher();
        }

        var options = new LogPipelineOptions
        {
            Instance = LogPipelineOptions.NewInstanceId(),
            Build = FleetEngine.EngineVersion,
            Process = LogProcess.Engine,
        };
        var pipeline = LoggingComposition.CreatePipeline(options, sink, clock, catalog, redactor);
        return new EngineLoggingBackend(pipeline, store, fallbackReason)
        {
            RefHasher = refHasher,
        };
    }

    internal static bool IsStoreUnavailable(Exception exception) =>
        exception is LogStoreBusyException
            or IOException
            or UnauthorizedAccessException
            or InvalidDataException;

    internal static string FallbackReason(Exception exception) =>
        exception is LogStoreBusyException ? "store_busy" : "store_unavailable";
}
