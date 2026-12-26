using System.Collections.Frozen;
using System.Text.RegularExpressions;

namespace OcFleet.Core.Logging;

/// <summary>
/// Producer-supplied event description. The catalog decides the subsystem and
/// the typed field schema; the spec carries the explicit level and the
/// structured outcome data.
/// </summary>
public sealed record LogEventSpec
{
    public LogEventSpec(
        string eventCode,
        LogLevel level,
        LogOutcome? outcome = null,
        long? durationMicroseconds = null,
        int attempt = 1,
        string? errorCode = null,
        LogFields? fields = null)
    {
        ValidateEventCode(eventCode);
        ValidateLevelAndOutcome(level, outcome);
        ValidateDuration(durationMicroseconds);
        ArgumentOutOfRangeException.ThrowIfLessThan(attempt, 1);
        ValidateErrorCode(errorCode);

        EventCode = eventCode;
        Level = level;
        Outcome = outcome;
        DurationMicroseconds = durationMicroseconds;
        Attempt = attempt;
        ErrorCode = errorCode;
        Fields = fields ?? LogFields.Empty;
    }

    private static void ValidateEventCode(string eventCode)
    {
        if (string.IsNullOrWhiteSpace(eventCode) || eventCode.Length > 120)
        {
            throw new ArgumentException("event code must be a non-empty catalog identifier", nameof(eventCode));
        }
    }

    private static void ValidateLevelAndOutcome(LogLevel level, LogOutcome? outcome)
    {
        if (!Enum.IsDefined(level))
        {
            throw new ArgumentOutOfRangeException(nameof(level));
        }

        if (outcome is not null && !Enum.IsDefined(outcome.Value))
        {
            throw new ArgumentOutOfRangeException(nameof(outcome));
        }
    }

    private static void ValidateDuration(long? durationMicroseconds)
    {
        if (durationMicroseconds is { } duration && duration < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(durationMicroseconds),
                duration,
                $"{nameof(durationMicroseconds)} ('{duration}') must be a non-negative value.");
        }
    }

    private static void ValidateErrorCode(string? errorCode)
    {
        if (errorCode is not null && (errorCode.Length == 0 || errorCode.Length > 64))
        {
            throw new ArgumentException("error code must be a non-empty catalog code", nameof(errorCode));
        }
    }

    public string EventCode { get; }

    public LogLevel Level { get; }

    public LogOutcome? Outcome { get; }

    public long? DurationMicroseconds { get; }

    public int Attempt { get; }

    public string? ErrorCode { get; }

    public LogFields Fields { get; }
}

/// <summary>
/// Typed rule for one catalog field: a bounded number, a boolean, a closed set
/// of text values, or a lowercase token. There is deliberately no free-form
/// text rule, so credentials, prompts, URLs, and other payloads cannot be
/// admitted by the producer schema at all.
/// </summary>
public sealed partial record LogFieldDefinition
{
    [GeneratedRegex(@"\A[a-z][a-z0-9_]{0,63}\z", RegexOptions.CultureInvariant)]
    private static partial Regex NamePattern();

    [GeneratedRegex(@"\A[a-z0-9][a-z0-9_.:-]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex TokenPattern();

    private LogFieldDefinition(
        string name,
        LogValueKind kind,
        long minimum,
        long maximum,
        int maxLength,
        IReadOnlySet<string> allowedValues)
    {
        Name = name;
        Kind = kind;
        Minimum = minimum;
        Maximum = maximum;
        MaxLength = maxLength;
        AllowedValues = allowedValues;
    }

    public string Name { get; }

    public LogValueKind Kind { get; }

    public long Minimum { get; }

    public long Maximum { get; }

    public int MaxLength { get; }

    public IReadOnlySet<string> AllowedValues { get; }

    public static LogFieldDefinition Number(
        string name,
        long minimum = long.MinValue,
        long maximum = long.MaxValue)
    {
        ValidateName(name);
        if (minimum > maximum)
        {
            throw new ArgumentOutOfRangeException(nameof(minimum), "minimum must not exceed maximum");
        }

        return new LogFieldDefinition(
            name,
            LogValueKind.Number,
            minimum,
            maximum,
            0,
            FrozenSet<string>.Empty);
    }

    public static LogFieldDefinition Boolean(string name)
    {
        ValidateName(name);
        return new LogFieldDefinition(
            name,
            LogValueKind.Boolean,
            0,
            0,
            0,
            FrozenSet<string>.Empty);
    }

    public static LogFieldDefinition Text(string name, params string[] allowedValues)
    {
        ValidateName(name);
        ArgumentNullException.ThrowIfNull(allowedValues);
        if (allowedValues.Length == 0)
        {
            throw new ArgumentException("a closed text field needs at least one value", nameof(allowedValues));
        }

        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var value in allowedValues)
        {
            if (string.IsNullOrEmpty(value) || value.Length > LogLimits.TextMaxLength)
            {
                throw new ArgumentException("closed text values are bounded non-empty strings", nameof(allowedValues));
            }

            set.Add(value);
        }

        return new LogFieldDefinition(
            name,
            LogValueKind.Text,
            0,
            0,
            LogLimits.TextMaxLength,
            set.ToFrozenSet(StringComparer.Ordinal));
    }

    public static LogFieldDefinition Token(string name, int maxLength = 64)
    {
        ValidateName(name);
        if (maxLength < 1 || maxLength > LogLimits.TextMaxLength)
        {
            throw new ArgumentOutOfRangeException(nameof(maxLength));
        }

        return new LogFieldDefinition(
            name,
            LogValueKind.Text,
            0,
            0,
            maxLength,
            FrozenSet<string>.Empty);
    }

    /// <summary>Catalog admission check. Never throws for a validated value.</summary>
    public bool Accepts(LogValue value)
    {
        if (value.Kind != Kind)
        {
            return false;
        }

        if (Kind == LogValueKind.Number)
        {
            return value.IntegerValue >= Minimum && value.IntegerValue <= Maximum;
        }

        if (Kind == LogValueKind.Boolean)
        {
            return true;
        }

        var text = value.Text!;
        if (text.Length > MaxLength)
        {
            return false;
        }

        return AllowedValues.Count > 0
            ? AllowedValues.Contains(text)
            : TokenPattern().IsMatch(text);
    }

    private static void ValidateName(string name)
    {
        if (string.IsNullOrEmpty(name) || !NamePattern().IsMatch(name))
        {
            throw new ArgumentException("log field names are lower snake case", nameof(name));
        }
    }
}

/// <summary>Catalog entry for one stable event code and its typed field schema.</summary>
public sealed record LogEventDefinition
{
    public LogEventDefinition(
        string code,
        LogLevel defaultLevel,
        LogSubsystem subsystem,
        IEnumerable<LogFieldDefinition> fields,
        IEnumerable<string>? allowedErrors = null,
        IEnumerable<LogOutcome>? allowedOutcomes = null,
        string? aliasOf = null)
    {
        ValidateCode(code);
        ValidateLevelAndSubsystem(defaultLevel, subsystem);
        Dictionary<string, LogFieldDefinition> map = BuildFieldMap(fields);
        ValidateAlias(code, aliasOf);

        Code = code;
        AliasOf = aliasOf;
        DefaultLevel = defaultLevel;
        Subsystem = subsystem;
        FieldRules = map.ToFrozenDictionary(StringComparer.Ordinal);
        AllowedFields = map.Keys.ToFrozenSet(StringComparer.Ordinal);
        AllowedErrors = (allowedErrors ?? []).ToFrozenSet(StringComparer.Ordinal);
        AllowedOutcomes = (allowedOutcomes ?? []).ToFrozenSet();
    }

    private static void ValidateCode(string code)
    {
        if (string.IsNullOrWhiteSpace(code) || code.Length > 120)
        {
            throw new ArgumentException("event code must be a non-empty catalog identifier", nameof(code));
        }
    }

    private static void ValidateLevelAndSubsystem(LogLevel defaultLevel, LogSubsystem subsystem)
    {
        if (!Enum.IsDefined(defaultLevel))
        {
            throw new ArgumentOutOfRangeException(nameof(defaultLevel));
        }

        if (!Enum.IsDefined(subsystem))
        {
            throw new ArgumentOutOfRangeException(nameof(subsystem));
        }
    }

    private static Dictionary<string, LogFieldDefinition> BuildFieldMap(IEnumerable<LogFieldDefinition> fields)
    {
        ArgumentNullException.ThrowIfNull(fields);
        var map = new Dictionary<string, LogFieldDefinition>(StringComparer.Ordinal);
        foreach (LogFieldDefinition field in fields)
        {
            if (!map.TryAdd(field.Name, field))
            {
                throw new ArgumentException($"duplicate log field '{field.Name}'", nameof(fields));
            }
        }

        return map;
    }

    private static void ValidateAlias(string code, string? aliasOf)
    {
        if (aliasOf is not null)
        {
            if (string.IsNullOrWhiteSpace(aliasOf) || aliasOf.Length > 120)
            {
                throw new ArgumentException("alias target must be a non-empty catalog identifier", nameof(aliasOf));
            }

            if (string.Equals(aliasOf, code, StringComparison.Ordinal))
            {
                throw new ArgumentException($"log event '{code}' cannot alias itself", nameof(aliasOf));
            }
        }
    }

    public string Code { get; }

    /// <summary>
    /// Canonical event code this deprecated event is an alias of, or null for a
    /// canonical event. An alias keeps its own schema so persisted legacy
    /// records still validate; producers emit the canonical code.
    /// </summary>
    public string? AliasOf { get; }

    public LogLevel DefaultLevel { get; }

    public LogSubsystem Subsystem { get; }

    public IReadOnlyDictionary<string, LogFieldDefinition> FieldRules { get; }

    public IReadOnlySet<string> AllowedFields { get; }

    public IReadOnlySet<string> AllowedErrors { get; }

    /// <summary>
    /// Outcomes the catalog permits for this event. An empty set means the event
    /// does not restrict the outcome; a non-empty set is a closed domain.
    /// </summary>
    public IReadOnlySet<LogOutcome> AllowedOutcomes { get; }

    /// <summary>True when the catalog permits this outcome, including null.</summary>
    public bool AllowsOutcome(LogOutcome? outcome)
    {
        return AllowedOutcomes.Count == 0
            || outcome is null
            || AllowedOutcomes.Contains(outcome.Value);
    }

    /// <summary>Name, type, and domain validation for one attribute map.</summary>
    public bool AcceptsFields(LogFields fields)
    {
        if (fields is null)
        {
            return false;
        }

        foreach (KeyValuePair<string, LogValue> pair in fields.Values)
        {
            if (!FieldRules.TryGetValue(pair.Key, out LogFieldDefinition? rule) || !rule.Accepts(pair.Value))
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>
/// Immutable event catalog. Unknown events, unknown fields, and values outside
/// a field's type or domain fail closed at producer admission and are
/// revalidated by the collector before persistence.
/// </summary>
public sealed class LogCatalog
{
    private readonly FrozenDictionary<string, LogEventDefinition> definitions;

    public LogCatalog(IEnumerable<LogEventDefinition> definitions)
    {
        ArgumentNullException.ThrowIfNull(definitions);
        var map = new Dictionary<string, LogEventDefinition>(StringComparer.Ordinal);
        foreach (LogEventDefinition definition in definitions)
        {
            if (!map.TryAdd(definition.Code, definition))
            {
                throw new ArgumentException($"duplicate log event '{definition.Code}'", nameof(definitions));
            }
        }

        if (map.Count == 0)
        {
            throw new ArgumentException("log catalog cannot be empty", nameof(definitions));
        }

        foreach (LogEventDefinition definition in map.Values)
        {
            if (definition.AliasOf is null)
            {
                continue;
            }

            if (!map.TryGetValue(definition.AliasOf, out LogEventDefinition? target))
            {
                throw new ArgumentException(
                    $"log event '{definition.Code}' aliases unknown event '{definition.AliasOf}'",
                    nameof(definitions));
            }

            if (target.AliasOf is not null)
            {
                throw new ArgumentException(
                    $"log event '{definition.Code}' aliases '{target.Code}', which is itself an alias",
                    nameof(definitions));
            }
        }

        this.definitions = map.ToFrozenDictionary(StringComparer.Ordinal);
    }

    public bool TryGet(string code, out LogEventDefinition definition)
    {
        return definitions.TryGetValue(code, out definition!);
    }

    /// <summary>Immutable snapshot of every event definition in the catalog.</summary>
    public IReadOnlyCollection<LogEventDefinition> Definitions => definitions.Values;

    /// <summary>The shared catalog for pipeline and engine host events.</summary>
    public static LogCatalog CreateCore()
    {
        return new LogCatalog(
        [
            new LogEventDefinition(
                "logging.pipeline.start",
                LogLevel.Info,
                LogSubsystem.Logging,
                [LogFieldDefinition.Text("process", "plugin", "engine", "cli", "daemon", "tui", "gui", "collector")]),
            new LogEventDefinition(
                "logging.pipeline.stop",
                LogLevel.Info,
                LogSubsystem.Logging,
                [LogFieldDefinition.Text("process", "plugin", "engine", "cli", "daemon", "tui", "gui", "collector")]),
            new LogEventDefinition(
                "logging.write_probe",
                LogLevel.Info,
                LogSubsystem.Logging,
                [LogFieldDefinition.Text("process", "plugin", "engine", "cli", "daemon", "tui", "gui", "collector")]),
            new LogEventDefinition(
                "logging.probe",
                LogLevel.Info,
                LogSubsystem.Logging,
                [LogFieldDefinition.Text("process", "plugin", "engine", "cli", "daemon", "tui", "gui", "collector")],
                aliasOf: "logging.write_probe"),
            new LogEventDefinition(
                "logging.pipeline.flush",
                LogLevel.Debug,
                LogSubsystem.Logging,
                [LogFieldDefinition.Number("count", 0)]),
            new LogEventDefinition(
                "logging.pipeline.dropped",
                LogLevel.Warn,
                LogSubsystem.Logging,
                [
                    LogFieldDefinition.Number("count", 0),
                    LogFieldDefinition.Text(
                        "reason",
                        "below_minimum_level",
                        "invalid_event",
                        "invalid_record",
                        "queue_full",
                        "queue_contention",
                        "sink_failure",
                        "sink_timeout",
                        "stopped",
                        "shutdown_abandoned",
                        "shutdown_in_flight"),
                    LogFieldDefinition.Text("level", "trace", "debug", "info", "warn", "error", "fatal"),
                ]),
            new LogEventDefinition(
                "logging.pipeline.filtered",
                LogLevel.Debug,
                LogSubsystem.Logging,
                [
                    LogFieldDefinition.Number("count", 0),
                    LogFieldDefinition.Text(
                        "reason",
                        "below_minimum_level",
                        "invalid_event",
                        "invalid_record",
                        "queue_full",
                        "queue_contention",
                        "sink_failure",
                        "sink_timeout",
                        "stopped",
                        "shutdown_abandoned",
                        "shutdown_in_flight"),
                    LogFieldDefinition.Text("level", "trace", "debug", "info", "warn", "error", "fatal"),
                ]),
            new LogEventDefinition(
                "engine.host.start",
                LogLevel.Info,
                LogSubsystem.Logging,
                [LogFieldDefinition.Number("protocol", 1, 1000)]),
            new LogEventDefinition(
                "engine.host.stop",
                LogLevel.Info,
                LogSubsystem.Logging,
                [
                    LogFieldDefinition.Number("protocol", 1, 1000),
                    LogFieldDefinition.Number("uptime_ms", 0),
                ]),
            new LogEventDefinition(
                "engine.command.dispatch",
                LogLevel.Info,
                LogSubsystem.Method,
                [LogFieldDefinition.Token("method")],
                ["invalid_request", "invalid_params", "unknown_method", "fleet_error", "internal_error"],
                [
                    LogOutcome.Ok,
                    LogOutcome.Denied,
                    LogOutcome.Error,
                    LogOutcome.Timeout,
                    LogOutcome.Cancelled,
                    LogOutcome.Degraded,
                ]),
            new LogEventDefinition(
                "engine.query.dispatch",
                LogLevel.Debug,
                LogSubsystem.Method,
                [LogFieldDefinition.Token("method")],
                ["invalid_request", "invalid_params", "unknown_method", "fleet_error", "internal_error"],
                [
                    LogOutcome.Ok,
                    LogOutcome.Denied,
                    LogOutcome.Error,
                    LogOutcome.Timeout,
                    LogOutcome.Cancelled,
                    LogOutcome.Degraded,
                ]),
            new LogEventDefinition(
                "engine.user.action",
                LogLevel.Info,
                LogSubsystem.Method,
                [LogFieldDefinition.Token("method")],
                allowedOutcomes:
                [
                    LogOutcome.Ok,
                    LogOutcome.Denied,
                    LogOutcome.Error,
                    LogOutcome.Timeout,
                    LogOutcome.Cancelled,
                    LogOutcome.Degraded,
                ],
                aliasOf: "ui.action.invoke"),
            new LogEventDefinition(
                "engine.peak_hours.decision",
                LogLevel.Info,
                LogSubsystem.Method,
                [
                    LogFieldDefinition.Text("state", "paused", "running"),
                    LogFieldDefinition.Token("window"),
                ]),
            new LogEventDefinition(
                "engine.loop.stall",
                LogLevel.Warn,
                LogSubsystem.Method,
                [
                    LogFieldDefinition.Text("action", "restart", "outcome"),
                    LogFieldDefinition.Text("state", "disabled", "idle", "watching", "unknown", "stalled"),
                    LogFieldDefinition.Number("threshold_minutes", 0),
                    LogFieldDefinition.Number("silent_seconds", 0),
                    LogFieldDefinition.Text(
                        "outcome",
                        "restarted",
                        "already_replaced",
                        "no_session",
                        "config-error",
                        "busy",
                        "failed"),
                ]),
            new LogEventDefinition(
                "engine.request.rejected",
                LogLevel.Warn,
                LogSubsystem.Method,
                [
                    LogFieldDefinition.Token("method"),
                    LogFieldDefinition.Text(
                        "reason",
                        "invalid_request",
                        "invalid_params",
                        "unknown_method",
                        "engine_error"),
                ]),
            new LogEventDefinition(
                "engine.request.received",
                LogLevel.Debug,
                LogSubsystem.Method,
                [LogFieldDefinition.Token("request_id"), LogFieldDefinition.Token("method")]),
            new LogEventDefinition(
                "engine.request.started",
                LogLevel.Debug,
                LogSubsystem.Method,
                [
                    LogFieldDefinition.Token("request_id"),
                    LogFieldDefinition.Token("method"),
                    LogFieldDefinition.Number("queue_wait_ms", 0),
                    LogFieldDefinition.Token("busy_method"),
                    LogFieldDefinition.Number("busy_age_ms", 0),
                ]),
            new LogEventDefinition(
                "engine.request.finished",
                LogLevel.Debug,
                LogSubsystem.Method,
                [
                    LogFieldDefinition.Token("request_id"),
                    LogFieldDefinition.Token("method"),
                    LogFieldDefinition.Number("queue_wait_ms", 0),
                    LogFieldDefinition.Number("duration_ms", 0),
                ],
                ["invalid_request", "invalid_params", "unknown_method", "fleet_error", "internal_error"],
                [LogOutcome.Ok, LogOutcome.Error]),
            new LogEventDefinition(
                "engine.logging.fallback",
                LogLevel.Warn,
                LogSubsystem.Logging,
                [LogFieldDefinition.Text("reason", "store_busy", "store_unavailable")]),
            new LogEventDefinition(
                "engine.config.reloaded",
                LogLevel.Info,
                LogSubsystem.Storage,
                [LogFieldDefinition.Number("revision", 1, 1000000)]),
            new LogEventDefinition(
                "engine.config.reload_rejected",
                LogLevel.Warn,
                LogSubsystem.Storage,
                [LogFieldDefinition.Text("reason", "invalid_config", "unreadable")]),
            new LogEventDefinition(
                "plugin.rpc.call",
                LogLevel.Info,
                LogSubsystem.Rpc,
                [
                    LogFieldDefinition.Text("origin", "plugin", "gui", "tui"),
                    LogFieldDefinition.Token("method"),
                ]),
            new LogEventDefinition(
                "plugin.engine.lifecycle",
                LogLevel.Info,
                LogSubsystem.Transport,
                [
                    LogFieldDefinition.Text("origin", "plugin", "gui", "tui"),
                    LogFieldDefinition.Text("action", "spawn", "ready", "exit", "restart", "stop"),
                ]),
            new LogEventDefinition(
                "plugin.engine.rpc_failed",
                LogLevel.Warn,
                LogSubsystem.Transport,
                [
                    LogFieldDefinition.Text("origin", "plugin", "gui", "tui"),
                    LogFieldDefinition.Token("method"),
                    LogFieldDefinition.Number("duration_ms", 0),
                    LogFieldDefinition.Text("error_class", "timeout", "busy", "transport", "engine"),
                    LogFieldDefinition.Number("attempt", 1, 10),
                    LogFieldDefinition.Token("busy_method"),
                    LogFieldDefinition.Number("busy_age_ms", 0),
                ]),
            new LogEventDefinition(
                "plugin.started",
                LogLevel.Info,
                LogSubsystem.Transport,
                [
                    LogFieldDefinition.Text("origin", "plugin", "gui", "tui"),
                    LogFieldDefinition.Token("plugin_version"),
                ]),
            new LogEventDefinition(
                "plugin.tick",
                LogLevel.Info,
                LogSubsystem.Rpc,
                [
                    LogFieldDefinition.Text("origin", "plugin", "gui", "tui"),
                    LogFieldDefinition.Text(
                        "action",
                        "tick",
                        "claim",
                        "release",
                        "skip",
                        "dead_owner_requeued",
                        "dead_owner_blocked"),
                ]),
            new LogEventDefinition(
                "plugin.port.call",
                LogLevel.Trace,
                LogSubsystem.Transport,
                [
                    LogFieldDefinition.Text("origin", "plugin", "gui", "tui"),
                    LogFieldDefinition.Token("port"),
                    LogFieldDefinition.Token("method"),
                ]),
            new LogEventDefinition(
                "ui.action.invoke",
                LogLevel.Info,
                LogSubsystem.Ui,
                [
                    LogFieldDefinition.Text("origin", "plugin", "gui", "tui"),
                    LogFieldDefinition.Token("action"),
                ]),
            new LogEventDefinition(
                "ui.view.open",
                LogLevel.Info,
                LogSubsystem.Ui,
                [
                    LogFieldDefinition.Text("origin", "plugin", "gui", "tui"),
                    LogFieldDefinition.Token("view"),
                ]),
            new LogEventDefinition(
                "ui.error",
                LogLevel.Error,
                LogSubsystem.Ui,
                [
                    LogFieldDefinition.Text("origin", "plugin", "gui", "tui"),
                    LogFieldDefinition.Token("operation"),
                    LogFieldDefinition.Token("code"),
                ]),
            new LogEventDefinition(
                "logging.ingress.dropped",
                LogLevel.Warn,
                LogSubsystem.Logging,
                [
                    LogFieldDefinition.Text("origin", "plugin", "gui", "tui"),
                    LogFieldDefinition.Text(
                        "reason",
                        "no_engine",
                        "no_capability",
                        "queue_full",
                        "engine_busy",
                        "rejected",
                        "transport_error",
                        "store_unavailable"),
                    LogFieldDefinition.Number("count", 0),
                ]),
        ]);
    }
}
