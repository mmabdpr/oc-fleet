using System.Collections.Frozen;

namespace OcFleet.Core.Logging;

/// <summary>
/// Producer-supplied event description. The catalog decides the subsystem and
/// the allowlisted fields; the spec carries the explicit level and the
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
        if (string.IsNullOrWhiteSpace(eventCode) || eventCode.Length > 120)
        {
            throw new ArgumentException("event code must be a non-empty catalog identifier", nameof(eventCode));
        }

        if (!Enum.IsDefined(level))
        {
            throw new ArgumentOutOfRangeException(nameof(level));
        }

        if (outcome is not null && !Enum.IsDefined(outcome.Value))
        {
            throw new ArgumentOutOfRangeException(nameof(outcome));
        }

        if (durationMicroseconds is { } duration)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(duration, nameof(durationMicroseconds));
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(attempt, 1);

        if (errorCode is not null && (errorCode.Length == 0 || errorCode.Length > 64))
        {
            throw new ArgumentException("error code must be a non-empty catalog code", nameof(errorCode));
        }

        EventCode = eventCode;
        Level = level;
        Outcome = outcome;
        DurationMicroseconds = durationMicroseconds;
        Attempt = attempt;
        ErrorCode = errorCode;
        Fields = fields ?? LogFields.Empty;
    }

    public string EventCode { get; }

    public LogLevel Level { get; }

    public LogOutcome? Outcome { get; }

    public long? DurationMicroseconds { get; }

    public int Attempt { get; }

    public string? ErrorCode { get; }

    public LogFields Fields { get; }
}

/// <summary>Catalog entry for one stable event code.</summary>
public sealed record LogEventDefinition
{
    public LogEventDefinition(
        string code,
        LogLevel defaultLevel,
        LogSubsystem subsystem,
        IEnumerable<string> allowedFields,
        IEnumerable<string>? allowedErrors = null)
    {
        if (string.IsNullOrWhiteSpace(code) || code.Length > 120)
        {
            throw new ArgumentException("event code must be a non-empty catalog identifier", nameof(code));
        }

        if (!Enum.IsDefined(defaultLevel))
        {
            throw new ArgumentOutOfRangeException(nameof(defaultLevel));
        }

        if (!Enum.IsDefined(subsystem))
        {
            throw new ArgumentOutOfRangeException(nameof(subsystem));
        }

        ArgumentNullException.ThrowIfNull(allowedFields);
        Code = code;
        DefaultLevel = defaultLevel;
        Subsystem = subsystem;
        AllowedFields = allowedFields.ToFrozenSet(StringComparer.Ordinal);
        AllowedErrors = (allowedErrors ?? []).ToFrozenSet(StringComparer.Ordinal);
    }

    public string Code { get; }

    public LogLevel DefaultLevel { get; }

    public LogSubsystem Subsystem { get; }

    public IReadOnlySet<string> AllowedFields { get; }

    public IReadOnlySet<string> AllowedErrors { get; }
}

/// <summary>
/// Immutable event catalog. Unknown events and fields fail closed at producer
/// admission and are revalidated by the collector before persistence.
/// </summary>
public sealed class LogCatalog
{
    private readonly FrozenDictionary<string, LogEventDefinition> definitions;

    public LogCatalog(IEnumerable<LogEventDefinition> definitions)
    {
        ArgumentNullException.ThrowIfNull(definitions);
        var map = new Dictionary<string, LogEventDefinition>(StringComparer.Ordinal);
        foreach (var definition in definitions)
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

        this.definitions = map.ToFrozenDictionary(StringComparer.Ordinal);
    }

    public bool TryGet(string code, out LogEventDefinition definition)
    {
        return definitions.TryGetValue(code, out definition!);
    }

    /// <summary>The minimal catalog for pipeline lifecycle events.</summary>
    public static LogCatalog CreateCore()
    {
        return new LogCatalog(
        [
            new LogEventDefinition(
                "logging.pipeline.start",
                LogLevel.Info,
                LogSubsystem.Logging,
                ["process"]),
            new LogEventDefinition(
                "logging.pipeline.stop",
                LogLevel.Info,
                LogSubsystem.Logging,
                ["process"]),
            new LogEventDefinition(
                "logging.pipeline.flush",
                LogLevel.Debug,
                LogSubsystem.Logging,
                ["count"]),
            new LogEventDefinition(
                "logging.pipeline.dropped",
                LogLevel.Warn,
                LogSubsystem.Logging,
                ["count", "reason", "level"]),
            new LogEventDefinition(
                "logging.pipeline.filtered",
                LogLevel.Debug,
                LogSubsystem.Logging,
                ["count", "reason", "level"]),
        ]);
    }
}
