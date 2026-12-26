using System.Text.RegularExpressions;

namespace OcFleet.Core.Logging;

/// <summary>
/// Structural validation shared by the collector sink and the read-only query
/// adapter. It rechecks the immutable schema, catalog membership, field and
/// outcome domains, correlation/span size, and pseudonymous reference shape.
/// It never redacts and never measures the serialized record; the sink applies
/// those additional storage checks before persistence.
/// </summary>
public static partial class LogRecordValidator
{
    [GeneratedRegex(
        @"\A(?:0|[1-9][0-9]{0,3})\.(?:0|[1-9][0-9]{0,3})\.(?:0|[1-9][0-9]{0,3})(?:-(?:alpha|beta|rc)(?:\.[0-9]{1,4})?)?(?:\+[0-9a-f]{7,40})?\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex BuildPattern();

    public static bool IsValid(LogRecord? record, LogCatalog catalog)
    {
        return IsValid(record, catalog, out _);
    }

    public static bool IsValid(LogRecord? record, LogCatalog catalog, out LogEventDefinition? definition)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        definition = null;
        if (record is null
            || !HasValidIdentity(record)
            || !HasValidEnumerations(record)
            || record.Event is null)
        {
            return false;
        }

        if (!catalog.TryGet(record.Event, out definition))
        {
            return false;
        }

        return HasValidCatalogFields(record, definition)
            && HasValidCorrelation(record);
    }

    private static bool HasValidIdentity(LogRecord record)
    {
        return record.Version == LogLimits.SchemaVersion
            && record.Sequence >= 1
            && record.Instance is not null
            && IsHex(record.Instance, 32)
            && record.Build is not null
            && record.Build.Length != 0
            && record.Build.Length <= 64
            && BuildPattern().IsMatch(record.Build);
    }

    private static bool HasValidEnumerations(LogRecord record)
    {
        return Enum.IsDefined(record.Level)
            && Enum.IsDefined(record.Process)
            && Enum.IsDefined(record.Subsystem);
    }

    private static bool HasValidCatalogFields(LogRecord record, LogEventDefinition definition)
    {
        if (definition.Subsystem != record.Subsystem
            || record.Attributes is null
            || !definition.AcceptsFields(record.Attributes)
            || !definition.AllowsOutcome(record.Outcome))
        {
            return false;
        }

        return record.ErrorCode is null || definition.AllowedErrors.Contains(record.ErrorCode);
    }

    private static bool HasValidCorrelation(LogRecord record)
    {
        return IsHex(record.CorrelationId, 32)
            && IsHex(record.SpanId, 16)
            && (record.ParentSpanId is null || IsHex(record.ParentSpanId, 16))
            && IsOptionalPseudonym(record.WorkspaceRef)
            && IsOptionalPseudonym(record.TaskRef)
            && IsOptionalPseudonym(record.SessionRef);
    }

    private static bool IsOptionalPseudonym(string? value) => value is null || IsHex(value, 32);

    private static bool IsHex(string? value, int length)
    {
        if (value is null || value.Length != length)
        {
            return false;
        }

        var nonzero = false;
        foreach (var character in value)
        {
            if (character is >= '0' and <= '9')
            {
                nonzero |= character != '0';
                continue;
            }

            if (character is >= 'a' and <= 'f')
            {
                nonzero = true;
                continue;
            }

            return false;
        }

        return nonzero;
    }
}
