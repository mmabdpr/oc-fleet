using System.Collections.Frozen;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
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
    internal static readonly FrozenSet<string> QueryMethodNames = new[]
    {
        "ping",
        "status",
        "board_tasks",
        "context",
        "needs_tick",
        "loop_preflight",
        "loop_decision",
        "loop_restart_plan",
        "loop_lease_status",
        "loop_candidate_read",
        "loop_status",
        "sync_plan",
        "sync_status",
        "board",
        "list",
        "show",
        "spawn_target",
        "attachments",
        "open_attachment",
        "rules",
        "rule_show",
        "postmortems",
        "postmortem_show",
        "glossary",
        "glossary_show",
        "glossary_brief",
        "rules_review_status",
        "board_review_status",
        "delivery_status",
        "delivery_list",
        "stats",
        "model_selections",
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
            && parameters.TryGetProperty("name", out JsonElement name)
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
        "spawn_target",
        "attachments",
        "open_attachment",
        "remove_attachment",
        "heartbeat",
        "red",
        "green",
        "tdd_skip",
        "tdd_map",
        "tdd_revert",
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
            && parameters.TryGetProperty("input", out JsonElement input)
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
            && loggingParameters.TryGetProperty("session", out JsonElement session))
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
            && element.TryGetProperty(name, out JsonElement value)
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

    /// <summary>Debug: a request line was read and parsed (log ingest excluded).</summary>
    void RequestReceived(OperationContext operation, string requestId, string? method);

    /// <summary>Debug: dispatch is about to start; carries queue wait and busy fields.</summary>
    void RequestStarted(
        OperationContext operation,
        string requestId,
        string method,
        long queueWaitMs,
        string? busyMethod,
        long? busyAgeMs);

    /// <summary>Debug: the request finished, exactly once per received request.</summary>
    void RequestFinished(
        OperationContext operation,
        string requestId,
        string? method,
        long? queueWaitMs,
        long durationMs,
        LogOutcome outcome,
        string? errorCode);

    /// <summary>Records a change in the derived peak-hour pause state.</summary>
    void PeakHourDecision(OperationContext operation, bool active, string? window);

    /// <summary>Records a loop stall decision (<c>restart</c>) or its outcome.</summary>
    void LoopStall(OperationContext operation, LoopStallLogEntry entry);

    void LoggingFallback(string reason);

    /// <summary>A changed, valid fleet config was published as a new revision.</summary>
    void ConfigReloaded(OperationContext operation, int revision);

    /// <summary>A changed fleet config was rejected and the last good one kept.</summary>
    void ConfigReloadRejected(OperationContext operation, string reason);
}

/// <summary>
/// Composition-root facade for the engine host. The host depends on this
/// engine-owned interface, not on the diagnostics pipeline, queue, sink, or
/// store, so logging stays an observation at the entry point.
/// </summary>
/// <summary>One loop stall watchdog record: a restart request or its outcome.</summary>
internal sealed record LoopStallLogEntry(
    string Action,
    string State,
    int ThresholdMinutes,
    double ElapsedSeconds,
    string? Outcome);

internal interface IEngineLogging
{
    IEngineLog Log { get; }

    /// <summary>
    /// Loud startup failure text when the write-and-read-back probe could not
    /// verify that events are persisted, or <see langword="null"/> when healthy.
    /// </summary>
    string? StartupProbeFailure { get; }

    /// <summary>
    /// The closed fallback reason when the persistent store is unavailable,
    /// or <see langword="null"/> when the active pipeline persists records.
    /// </summary>
    string? FallbackReason { get; }

    ValueTask StartAsync(int protocol);

    /// <summary>Reports drop totals collected since the previous report.</summary>
    void ReportDrops();

    /// <summary>
    /// Validates and admits one bounded ingress batch through the write-only
    /// ingress port. Returns counters only; no client payload is echoed.
    /// </summary>
    EngineLogIngressResult Ingest(JsonElement parameters, string workspaceRoot);

    ValueTask StopAsync(int protocol, TimeSpan uptime);
}

/// <summary>
/// Read-only health port for the engine doctor: runs one write-and-read-back
/// probe against the live logging pipeline.
/// </summary>
internal interface IEngineLoggingHealth
{
    LogWriteProbeResult Probe();
}

/// <summary>Counters-only acknowledgment for one ingress batch.</summary>
internal sealed record EngineLogIngressResult(
    int Accepted,
    int Filtered,
    int Dropped,
    bool Stored,
    string MinLevel);

/// <summary>
/// Write-only engine ingress port. It is the single engine-owned holder of the
/// write and reference-hashing ports for external log ingestion; handlers and
/// query paths never receive this port.
/// </summary>
internal interface IEngineLogIngress
{
    EngineLogIngressResult Ingest(JsonElement parameters, string workspaceRoot);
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
        LogFields fields = method is null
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
            "ui.action.invoke",
            LogLevel.Info,
            outcome,
            fields: LogFields.From(
                ("origin", LogValue.FromText("plugin")),
                ("action", LogValue.FromText(method))));

    public void RequestReceived(OperationContext operation, string requestId, string? method)
    {
        if (!write.IsEnabled(LogLevel.Debug))
        {
            return;
        }

        var fields = new List<(string, LogValue)> { ("request_id", LogValue.FromText(requestId)) };
        AddMethod(fields, method);
        Emit(operation, "engine.request.received", LogLevel.Debug, fields: LogFields.From([.. fields]));
    }

    public void RequestStarted(
        OperationContext operation,
        string requestId,
        string method,
        long queueWaitMs,
        string? busyMethod,
        long? busyAgeMs)
    {
        if (!write.IsEnabled(LogLevel.Debug))
        {
            return;
        }

        var fields = new List<(string, LogValue)>
        {
            ("request_id", LogValue.FromText(requestId)),
            ("method", LogValue.FromText(method)),
            ("queue_wait_ms", LogValue.FromInteger(queueWaitMs)),
        };
        if (busyMethod is not null && busyAgeMs is { } age)
        {
            fields.Add(("busy_method", LogValue.FromText(busyMethod)));
            fields.Add(("busy_age_ms", LogValue.FromInteger(age)));
        }

        Emit(operation, "engine.request.started", LogLevel.Debug, fields: LogFields.From([.. fields]));
    }

    public void RequestFinished(
        OperationContext operation,
        string requestId,
        string? method,
        long? queueWaitMs,
        long durationMs,
        LogOutcome outcome,
        string? errorCode)
    {
        if (!write.IsEnabled(LogLevel.Debug))
        {
            return;
        }

        var fields = new List<(string, LogValue)>
        {
            ("request_id", LogValue.FromText(requestId)),
            ("duration_ms", LogValue.FromInteger(durationMs)),
        };
        AddMethod(fields, method);
        if (queueWaitMs is { } wait)
        {
            fields.Add(("queue_wait_ms", LogValue.FromInteger(wait)));
        }

        Emit(
            operation,
            "engine.request.finished",
            LogLevel.Debug,
            outcome,
            durationMs * 1000,
            NormalizeDispatchError(errorCode),
            LogFields.From([.. fields]));
    }

    private static void AddMethod(List<(string, LogValue)> fields, string? method)
    {
        if (method is not null)
        {
            fields.Add(("method", LogValue.FromText(method)));
        }
    }

    public void PeakHourDecision(OperationContext operation, bool active, string? window)
    {
        var state = active ? "paused" : "running";
        LogFields fields = window is null
            ? LogFields.From(("state", LogValue.FromText(state)))
            : LogFields.From(("state", LogValue.FromText(state)), ("window", LogValue.FromText(window)));
        Emit(operation, "engine.peak_hours.decision", LogLevel.Info, fields: fields);
    }

    public void LoopStall(OperationContext operation, LoopStallLogEntry entry)
    {
        var fields = new List<(string, LogValue)>
        {
            ("action", LogValue.FromText(entry.Action)),
            ("state", LogValue.FromText(entry.State)),
            ("threshold_minutes", LogValue.FromInteger(entry.ThresholdMinutes)),
            ("silent_seconds", LogValue.FromInteger((int)entry.ElapsedSeconds)),
        };
        if (entry.Outcome is not null)
        {
            fields.Add(("outcome", LogValue.FromText(entry.Outcome)));
        }

        Emit(operation, "engine.loop.stall", LogLevel.Warn, fields: LogFields.From([.. fields]));
    }

    public void LoggingFallback(string reason) =>
        EmitLifecycle(
            lifecycleContext,
            "engine.logging.fallback",
            LogLevel.Warn,
            LogFields.From(("reason", LogValue.FromText(reason))));

    public void ConfigReloaded(OperationContext operation, int revision) =>
        Emit(
            operation,
            "engine.config.reloaded",
            LogLevel.Info,
            fields: LogFields.From(("revision", LogValue.FromInteger(revision))));

    public void ConfigReloadRejected(OperationContext operation, string reason) =>
        Emit(
            operation,
            "engine.config.reload_rejected",
            LogLevel.Warn,
            fields: LogFields.From(("reason", LogValue.FromText(reason))));

    /// <summary>
    /// Emits one cataloged warning per drop reason whose total grew since the
    /// previous report. The host reports after each request and once more
    /// during shutdown, so a long-running process surfaces new drops without
    /// repeating totals that were already recorded.
    /// </summary>
    internal void ReportDrops(LogDropTelemetry drops)
    {
        foreach (LogDropReason reason in Enum.GetValues<LogDropReason>())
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

    internal static string? NormalizeDispatchError(string? errorCode)
    {
        if (errorCode is null)
        {
            return null;
        }

        return DispatchErrors.Contains(errorCode) ? errorCode : "fleet_error";
    }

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
            LoadingLogAppender.Append(files, target, line);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Diagnostics must never fail the quota probe or board operation.
            _ = exception;
        }
    }

    public void RecordSelections(string root, QuotaSelectionDiagnostics diagnostics)
    {
        try
        {
            var target = Path.Combine(root, FleetRoot.FleetDir, "logs", "loading.jsonl");
            files.CreateDirectory(Path.GetDirectoryName(target)!);
            Dictionary<string, object?>[] excluded = diagnostics.Plan.ExcludedModels
                .Select(item => new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["family"] = item.Family,
                    ["reason"] = item.Reason,
                    ["detail"] = Sanitize(item.Detail),
                })
                .ToArray();
            var builder = new StringBuilder();
            foreach (RoleSelection selection in diagnostics.Selections)
            {
                var entry = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["ts"] = diagnostics.Plan.GeneratedAt,
                    ["event"] = "quota_selection",
                    ["root"] = root,
                    ["role"] = selection.Role,
                    ["family"] = selection.Family,
                    ["reason"] = Sanitize(selection.Reason),
                    ["cached"] = diagnostics.Plan.Cached,
                    ["excluded"] = excluded,
                };
                builder.Append(JsonSerializer.Serialize(entry, LineJson)).Append(files.NewLine);
            }

            if (builder.Length > 0)
            {
                LoadingLogAppender.Append(files, target, builder.ToString());
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Diagnostics must never fail the quota selection.
            _ = exception;
        }
    }

    private string? Sanitize(string? value) =>
        value is null ? null : redactor.SanitizeText(value);
}

/// <summary>Appends a line to the loading log, rotating to <c>.1</c> past 5 MiB.</summary>
internal static class LoadingLogAppender
{
    private const long MaxLogBytes = 5 * 1024 * 1024;

    public static void Append(IFleetFileSystem files, string target, string line)
    {
        if (files.FileExists(target) && files.GetFileLength(target) + line.Length > MaxLogBytes)
        {
            var rotated = target + ".1";
            files.DeleteFile(rotated);
            files.Move(target, rotated);
        }

        files.AppendAllText(target, line, Encoding.UTF8);
    }
}

/// <summary>
/// Structured effort-decision log adapter. Records only role, level, reason
/// code, and task id; never model identifiers or paths.
/// </summary>
internal sealed class EngineEffortDecisionLog(IFleetFileSystem files, IClock clock) : IEffortDecisionLog
{
    private static readonly JsonSerializerOptions LineJson = new(FleetJson.Options)
    {
        WriteIndented = false,
    };

    public void Record(string root, string? taskId, EffortDecision decision)
    {
        try
        {
            var target = Path.Combine(root, FleetRoot.FleetDir, "logs", "loading.jsonl");
            files.CreateDirectory(Path.GetDirectoryName(target)!);
            var entry = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["ts"] = FleetTime.Format(clock.UtcNow),
                ["event"] = "effort_decision",
                ["task"] = taskId,
                ["role"] = decision.Role,
                ["level"] = decision.Level,
                ["reason"] = decision.Reason,
            };
            LoadingLogAppender.Append(files, target, JsonSerializer.Serialize(entry, LineJson) + files.NewLine);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Diagnostics must never fail the board operation.
            _ = exception;
        }
    }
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

    public void RequestReceived(OperationContext operation, string requestId, string? method)
    {
    }

    public void RequestStarted(
        OperationContext operation,
        string requestId,
        string method,
        long queueWaitMs,
        string? busyMethod,
        long? busyAgeMs)
    {
    }

    public void RequestFinished(
        OperationContext operation,
        string requestId,
        string? method,
        long? queueWaitMs,
        long durationMs,
        LogOutcome outcome,
        string? errorCode)
    {
    }

    public void PeakHourDecision(OperationContext operation, bool active, string? window)
    {
    }

    public void LoopStall(OperationContext operation, LoopStallLogEntry entry)
    {
    }

    public void LoggingFallback(string reason)
    {
    }

    public void ConfigReloaded(OperationContext operation, int revision)
    {
    }

    public void ConfigReloadRejected(OperationContext operation, string reason)
    {
    }
}

/// <summary>No-op logging facade used by tests and hosts with logging disabled.</summary>
internal sealed class NullEngineLogging : IEngineLogging
{
    private readonly NullEngineLog log = new();

    public IEngineLog Log => log;

    public string? FallbackReason => null;

    public string? StartupProbeFailure => null;

    public ValueTask StartAsync(int protocol) => ValueTask.CompletedTask;

    public void ReportDrops()
    {
    }

    public EngineLogIngressResult Ingest(JsonElement parameters, string workspaceRoot) =>
        new(
            Accepted: 0,
            Filtered: 0,
            Dropped: 0,
            Stored: false,
            MinLevel: "debug");

    public ValueTask StopAsync(int protocol, TimeSpan uptime) => ValueTask.CompletedTask;
}

/// <summary>
/// Validates a closed bounded ingress batch and admits each cataloged record
/// through the owned write port at most once. The engine stamps process,
/// instance, build, timestamp, and sequence; the request only supplies its
/// closed origin, validated raw references, and client tracing fields.
/// </summary>
internal sealed partial class EngineLogIngress : IEngineLogIngress
{
    private static readonly FrozenSet<string> RequestFields = new[]
    {
        "root",
        "origin",
        "records",
    }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenSet<string> RecordFields = new[]
    {
        "event",
        "level",
        "outcome",
        "dur_us",
        "corr",
        "span",
        "parent",
        "task",
        "session",
        "attrs",
    }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenDictionary<string, LogLevel> Levels = Enum.GetValues<LogLevel>()
        .ToFrozenDictionary(level => LevelText(level), level => level, StringComparer.Ordinal);

    private static readonly FrozenDictionary<string, LogOutcome> Outcomes = Enum.GetValues<LogOutcome>()
        .ToFrozenDictionary(
            outcome => JsonNamingPolicy.SnakeCaseLower.ConvertName(outcome.ToString()),
            outcome => outcome,
            StringComparer.Ordinal);

    [GeneratedRegex(@"\A[A-Za-z0-9._-]{1,32}\z", RegexOptions.CultureInvariant)]
    private static partial Regex TaskPattern();

    [GeneratedRegex(@"\A[A-Za-z0-9._:-]{1,64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex SessionPattern();

    private readonly ILogWrite write;
    private readonly ILogRefHasher refHasher;
    private readonly LogCatalog catalog;
    private readonly bool stored;

    internal EngineLogIngress(
        ILogWrite write,
        ILogRefHasher refHasher,
        LogCatalog catalog,
        ILogSink sink)
    {
        ArgumentNullException.ThrowIfNull(write);
        ArgumentNullException.ThrowIfNull(refHasher);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(sink);
        this.write = write;
        this.refHasher = refHasher;
        this.catalog = catalog;
        stored = sink is not NullLogSink;
    }

    public EngineLogIngressResult Ingest(JsonElement parameters, string workspaceRoot)
    {
        ValidateBatch(parameters);
        var origin = RequiredOrigin(parameters);
        JsonElement records = parameters.GetProperty("records");
        var accepted = 0;
        var filtered = 0;
        var dropped = 0;
        foreach (JsonElement record in records.EnumerateArray())
        {
            LogAdmission admission = Admit(record, origin, workspaceRoot);
            if (admission == LogAdmission.Accepted)
            {
                accepted++;
            }
            else if (admission == LogAdmission.Filtered)
            {
                filtered++;
            }
            else
            {
                dropped++;
            }
        }

        return new EngineLogIngressResult(accepted, filtered, dropped, stored, MinimumLevel());
    }

    private static void ValidateBatch(JsonElement parameters)
    {
        if (parameters.ValueKind != JsonValueKind.Object)
        {
            throw Invalid("log_ingest parameters must be a JSON object");
        }

        if (Encoding.UTF8.GetByteCount(parameters.GetRawText()) > LogLimits.PayloadMaxBytes)
        {
            throw Invalid("log_ingest payload exceeds the 65532 byte limit");
        }

        if (!HasOnlyAllowedFields(parameters, RequestFields))
        {
            throw Invalid("log_ingest parameters contain unknown or duplicate fields");
        }

        if (parameters.TryGetProperty("root", out JsonElement root) && root.ValueKind != JsonValueKind.String)
        {
            throw Invalid("log_ingest root must be a string");
        }

        if (!parameters.TryGetProperty("records", out JsonElement records)
            || records.ValueKind != JsonValueKind.Array)
        {
            throw Invalid("log_ingest records must be an array");
        }

        if (records.GetArrayLength() > LogLimits.BatchMaxRecords)
        {
            throw Invalid("log_ingest accepts at most 64 records");
        }
    }

    private static string RequiredOrigin(JsonElement parameters)
    {
        if (!parameters.TryGetProperty("origin", out JsonElement origin)
            || origin.ValueKind != JsonValueKind.String)
        {
            throw Invalid("log_ingest origin must be a string");
        }

        var value = origin.GetString()!;
        if (value is not ("plugin" or "gui" or "tui"))
        {
            throw Invalid("log_ingest origin must be plugin, gui, or tui");
        }

        return value;
    }

    private LogAdmission Admit(JsonElement record, string origin, string workspaceRoot)
    {
        if (record.ValueKind != JsonValueKind.Object
            || Encoding.UTF8.GetByteCount(record.GetRawText()) > LogLimits.RecordMaxBytes)
        {
            return LogAdmission.Dropped;
        }

        if (!TryReadRecord(
                record,
                origin,
                out LogEventSpec? spec,
                out var correlationId,
                out var spanId,
                out var parentSpanId,
                out var task,
                out var session))
        {
            return LogAdmission.Dropped;
        }

        OperationContext context = LogCorrelation.FromIngress(
            correlationId,
            spanId,
            parentSpanId,
            refHasher.Hash(LogRefKind.Workspace, workspaceRoot),
            HashRaw(LogRefKind.Task, task),
            HashRaw(LogRefKind.Session, session));
        return write.TryEmit(spec!, context);
    }

    private string? HashRaw(LogRefKind kind, string? raw) =>
        raw is null ? null : refHasher.Hash(kind, raw);

    private bool TryReadRecord(
        JsonElement record,
        string origin,
        out LogEventSpec? spec,
        out string? correlationId,
        out string? spanId,
        out string? parentSpanId,
        out string? task,
        out string? session)
    {
        spec = null;
        correlationId = ReadTraceField(record, "corr");
        spanId = ReadTraceField(record, "span");
        parentSpanId = ReadTraceField(record, "parent");
        task = null;
        session = null;
        if (!HasOnlyAllowedFields(record, RecordFields))
        {
            return false;
        }

        if (!TryReadEvent(record, out var code, out LogEventDefinition? definition))
        {
            return false;
        }

        if (!TryReadAttrs(record, origin, definition, out LogFields? fields))
        {
            return false;
        }

        if (!TryReadLevel(record, definition.DefaultLevel, out LogLevel level)
            || !TryReadOutcome(record, definition, out LogOutcome? outcome)
            || !TryReadDuration(record, out var duration)
            || !TryReadRawId(record, "task", TaskPattern(), out task)
            || !TryReadRawId(record, "session", SessionPattern(), out session))
        {
            return false;
        }

        spec = new LogEventSpec(code, level, outcome, duration, attempt: 1, errorCode: null, fields: fields);
        return true;
    }

    private bool TryReadEvent(JsonElement record, out string code, out LogEventDefinition definition)
    {
        code = string.Empty;
        definition = null!;
        if (!record.TryGetProperty("event", out JsonElement eventValue)
            || eventValue.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        code = eventValue.GetString()!;
        if (!catalog.TryGet(code, out LogEventDefinition? found))
        {
            return false;
        }

        definition = found;
        return true;
    }

    private static bool TryReadAttrs(
        JsonElement record,
        string origin,
        LogEventDefinition definition,
        out LogFields fields)
    {
        fields = LogFields.Empty;
        if (!record.TryGetProperty("attrs", out JsonElement attrs)
            || attrs.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        return TryReadFields(attrs, origin, out fields)
            && definition.AcceptsFields(fields);
    }

    private static string? ReadTraceField(JsonElement record, string name)
    {
        if (!record.TryGetProperty(name, out JsonElement value))
        {
            return null;
        }

        return value.ValueKind == JsonValueKind.String ? value.GetString() : string.Empty;
    }

    private static bool TryReadFields(JsonElement attrs, string origin, out LogFields fields)
    {
        fields = LogFields.Empty;
        var pairs = new List<KeyValuePair<string, LogValue>>();
        foreach (JsonProperty property in attrs.EnumerateObject())
        {
            if (string.Equals(property.Name, "origin", StringComparison.Ordinal))
            {
                return false;
            }

            LogValue? value = ReadValue(property.Value);
            if (value is null)
            {
                return false;
            }

            pairs.Add(new KeyValuePair<string, LogValue>(property.Name, value));
        }

        pairs.Add(new KeyValuePair<string, LogValue>("origin", LogValue.FromText(origin)));
        try
        {
            fields = new LogFields(pairs);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static LogValue? ReadValue(JsonElement value)
    {
        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetInt64(out var number) => LogValue.FromInteger(number),
            JsonValueKind.Number => null,
            JsonValueKind.String => ReadText(value.GetString()!),
            JsonValueKind.True => LogValue.FromBoolean(true),
            JsonValueKind.False => LogValue.FromBoolean(false),
            _ => null,
        };
    }

    private static LogValue? ReadText(string text) =>
        text.Length > LogLimits.TextMaxLength ? null : LogValue.FromText(text);

    private static bool TryReadLevel(JsonElement record, LogLevel defaultLevel, out LogLevel level)
    {
        level = defaultLevel;
        if (!record.TryGetProperty("level", out JsonElement value))
        {
            return true;
        }

        if (value.ValueKind != JsonValueKind.String
            || !Levels.TryGetValue(value.GetString()!, out LogLevel parsed))
        {
            return false;
        }

        level = parsed;
        return true;
    }

    private static bool TryReadOutcome(
        JsonElement record,
        LogEventDefinition definition,
        out LogOutcome? outcome)
    {
        outcome = null;
        if (!record.TryGetProperty("outcome", out JsonElement value))
        {
            return true;
        }

        if (value.ValueKind != JsonValueKind.String
            || !Outcomes.TryGetValue(value.GetString()!, out LogOutcome parsed)
            || !definition.AllowsOutcome(parsed))
        {
            return false;
        }

        outcome = parsed;
        return true;
    }

    private static bool TryReadDuration(JsonElement record, out long? duration)
    {
        duration = null;
        if (!record.TryGetProperty("dur_us", out JsonElement value))
        {
            return true;
        }

        if (value.ValueKind != JsonValueKind.Number
            || !value.TryGetInt64(out var parsed)
            || parsed < 0)
        {
            return false;
        }

        duration = parsed;
        return true;
    }

    private static bool TryReadRawId(
        JsonElement record,
        string name,
        Regex pattern,
        out string? identifier)
    {
        identifier = null;
        if (!record.TryGetProperty(name, out JsonElement value))
        {
            return true;
        }

        if (value.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        var raw = value.GetString()!;
        if (!pattern.IsMatch(raw))
        {
            return false;
        }

        identifier = raw;
        return true;
    }

    private static bool HasOnlyAllowedFields(JsonElement element, FrozenSet<string> allowed)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in element.EnumerateObject().Select(static property => property.Name))
        {
            if (!allowed.Contains(name) || !seen.Add(name))
            {
                return false;
            }
        }

        return true;
    }

    private string MinimumLevel()
    {
        LogLevel enabled = Enum.GetValues<LogLevel>().FirstOrDefault(write.IsEnabled, LogLevel.Fatal);
        return LevelText(enabled);
    }

    private static string LevelText(LogLevel level) =>
        JsonNamingPolicy.SnakeCaseLower.ConvertName(level.ToString());

    private static FleetException Invalid(string message) => new(message, "invalid_params");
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
internal sealed record EngineLoggingBackend
{
    public EngineLoggingBackend(LogPipeline pipeline, IDisposable? store, string? fallbackReason)
    {
        Pipeline = pipeline;
        Store = store;
        FallbackReason = fallbackReason;
    }

    public LogPipeline Pipeline { get; init; }

    public IDisposable? Store { get; init; }

    public string? FallbackReason { get; init; }

    public ILogRefHasher RefHasher { get; init; } = new MissingLogRefHasher();

    public LogCatalog Catalog { get; init; } = LogCatalog.CreateCore();

    public ILogSink Sink { get; init; } = new NullLogSink();

    /// <summary>Maintenance port of the persistent store, or null on fallback.</summary>
    public ILogMaintenance? Maintenance { get; init; }

    /// <summary>Read-only query port of the persistent store, or null on fallback.</summary>
    public ILogQuery? Query { get; init; }
}

/// <summary>
/// Owns the one engine logging pipeline and the persistent JSONL store behind
/// it. The store and pipeline are opened lazily at host start, so building the
/// engine host does not touch the user log directory, and shutdown is one
/// bounded pipeline disposal followed by the store disposal.
/// </summary>
internal sealed class EngineLoggingRuntime : IEngineLogging, IEngineLoggingHealth
{
    private readonly ILogStoreLayout layout;
    private readonly Func<ILogStoreLayout, EngineLoggingBackend> open;
    private LogPipeline? pipeline;
    private EngineLog? engineLog;
    private EngineLogIngress? ingress;
    private IDisposable? store;
    private LogWriteProbe? probe;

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

    public string? StartupProbeFailure { get; private set; }

    public LogWriteProbeResult Probe()
    {
        if (probe is null || !UsesPersistentStore)
        {
            return new LogWriteProbeResult(
                LogWriteProbeStatus.Dropped,
                FallbackReason is null
                    ? "engine logging has not started"
                    : $"the persistent log store is unavailable ({FallbackReason})");
        }

        return probe.RunAsync().GetAwaiter().GetResult();
    }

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

    public EngineLogIngressResult Ingest(JsonElement parameters, string workspaceRoot)
    {
        EngineLogIngress activeIngress = ingress
            ?? throw new InvalidOperationException("engine logging has not started");
        return activeIngress.Ingest(parameters, workspaceRoot);
    }

    public async ValueTask StartAsync(int protocol)
    {
        if (pipeline is not null)
        {
            throw new InvalidOperationException("engine logging is already started");
        }

        EngineLoggingBackend backend = open(layout);
        pipeline = backend.Pipeline;
        store = backend.Store;
        FallbackReason = backend.FallbackReason;
        await SealRecoveredAsync(backend.Maintenance).ConfigureAwait(false);
        engineLog = new EngineLog(pipeline, backend.RefHasher);
        ingress = new EngineLogIngress(pipeline, backend.RefHasher, backend.Catalog, backend.Sink);
        engineLog.PipelineStarted();
        await FlushQuietlyAsync(pipeline).ConfigureAwait(false);
        engineLog.HostStarted(protocol);
        await FlushQuietlyAsync(pipeline).ConfigureAwait(false);
        if (backend.FallbackReason is not null)
        {
            engineLog.LoggingFallback(backend.FallbackReason);
            await FlushQuietlyAsync(pipeline).ConfigureAwait(false);
        }

        if (backend.Query is { } query)
        {
            probe = new LogWriteProbe(
                pipeline,
                pipeline.FlushAsync,
                query,
                "engine");
            LogWriteProbeResult verified = await probe.RunAsync().ConfigureAwait(false);
            StartupProbeFailure = verified.Ok ? null : verified.Detail;
        }
    }

    public async ValueTask StopAsync(int protocol, TimeSpan uptime)
    {
        LogPipeline activePipeline = pipeline
            ?? throw new InvalidOperationException("engine logging has not started");
        EngineLog activeLog = engineLog!;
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
        ingress = null;
        store = null;
        FallbackReason = null;
        probe = null;
        StartupProbeFailure = null;
    }

    /// <summary>
    /// This engine holds the exclusive writer lease, so every segment left open
    /// by an earlier engine process is abandoned. Sealing them at start keeps
    /// the bounded active-identity budget from filling up and rejecting every
    /// later writer.
    /// </summary>
    private static async ValueTask SealRecoveredAsync(ILogMaintenance? maintenance)
    {
        if (maintenance is null)
        {
            return;
        }

        await maintenance.RunOnceAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private static async ValueTask FlushQuietlyAsync(LogPipeline pipeline)
    {
        try
        {
            await pipeline.FlushAsync().ConfigureAwait(false);
        }
        catch (LogFlushException)
        {
            // Shutdown and startup must continue even when a sink flush fails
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
        ILogRefHasher refHasher;
        string? fallbackReason = null;
        LogStoreComponents? components = null;
        ILogMaintenance? maintenance = null;
        ILogQuery? query = null;
        try
        {
            components = LogStoreComposition.Create(
                layout,
                clock,
                catalog,
                redactor,
                new LogRetentionPolicy { StaleSealAge = TimeSpan.Zero });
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
            maintenance = components.Maintenance;
            query = components.Query;
        }
        catch (Exception exception) when (IsStoreUnavailable(exception))
        {
            components = null;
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
        LogPipeline pipeline = LoggingComposition.CreatePipeline(options, sink, clock, catalog, redactor);
        return new EngineLoggingBackend(pipeline, components, fallbackReason)
        {
            RefHasher = refHasher,
            Catalog = catalog,
            Sink = sink,
            Maintenance = maintenance,
            Query = query,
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
