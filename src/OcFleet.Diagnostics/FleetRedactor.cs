using System.Text.RegularExpressions;
using OcFleet.Core.Logging;

namespace OcFleet.Diagnostics;

/// <summary>
/// Shared redactor for the producer, collector, and export paths. Attribute
/// names and types are allowlisted by the event catalog; this adapter scrubs
/// credential shapes, URLs, absolute/UNC/relative paths, and secret pairs from
/// text values, including nested arrays. It cannot throw on a sanitized value
/// that is longer than the schema limit: if replacements expand past the
/// maximum length the value collapses to a fixed marker instead of a partial,
/// potentially leaking prefix.
/// </summary>
public sealed partial class FleetRedactor : ILogRedactor
{
    private const string Redacted = "[redacted]";

    private readonly Regex secretValueRegex = SecretValueRegex();
    private readonly Regex secretPairRegex = SecretPairRegex();
    private readonly Regex urlRegex = UrlRegex();
    private readonly Regex uncPathRegex = UncPathRegex();
    private readonly Regex absolutePathRegex = AbsolutePathRegex();
    private readonly Regex relativePathRegex = RelativePathRegex();

    public LogFields Sanitize(LogFields fields)
    {
        ArgumentNullException.ThrowIfNull(fields);
        if (fields.Values.All(pair => ReferenceEquals(Sanitize(pair.Value), pair.Value)))
        {
            return fields;
        }

        var sanitized = new List<KeyValuePair<string, LogValue>>(fields.Values.Count);
        foreach (KeyValuePair<string, LogValue> pair in fields.Values)
        {
            sanitized.Add(new KeyValuePair<string, LogValue>(pair.Key, Sanitize(pair.Value)));
        }

        return new LogFields(sanitized);
    }

    public LogValue Sanitize(LogValue value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Kind == LogValueKind.Text)
        {
            var safe = SanitizeText(value.Text!);
            return string.Equals(safe, value.Text, StringComparison.Ordinal)
                ? value
                : LogValue.FromText(safe);
        }

        if (value.Kind == LogValueKind.Array)
        {
            List<LogValue>? items = SanitizeArray(value);
            return items is null ? value : LogValue.FromArray([.. items]);
        }

        return value;
    }

    public string SanitizeText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var sanitized = secretValueRegex.Replace(text, Redacted);
        sanitized = secretPairRegex.Replace(
            sanitized,
            match => $"{match.Groups[1].Value}={Redacted}");
        sanitized = urlRegex.Replace(sanitized, Redacted);
        sanitized = uncPathRegex.Replace(sanitized, Redacted);
        sanitized = absolutePathRegex.Replace(sanitized, Redacted);
        sanitized = relativePathRegex.Replace(sanitized, Redacted);
        return sanitized.Length <= LogLimits.TextMaxLength ? sanitized : Redacted;
    }

    private List<LogValue>? SanitizeArray(LogValue value)
    {
        List<LogValue>? items = null;
        for (var index = 0; index < value.Items!.Count; index++)
        {
            LogValue item = value.Items[index];
            LogValue safe = Sanitize(item);
            if (items is null)
            {
                if (ReferenceEquals(safe, item))
                {
                    continue;
                }

                items = [with(capacity: value.Items.Count)];
                for (var prior = 0; prior < index; prior++)
                {
                    items.Add(value.Items[prior]);
                }
            }

            items.Add(safe);
        }

        return items;
    }

    [GeneratedRegex(
        @"\b(gh[pousr]_[A-Za-z0-9_]{20,}|github_pat_[A-Za-z0-9_]{20,}|glpat-[A-Za-z0-9_-]{10,}|sk-[A-Za-z0-9_-]{20,}|sk_live_[A-Za-z0-9]{10,}|sk_test_[A-Za-z0-9]{10,}|npm_[A-Za-z0-9]{20,}|AKIA[0-9A-Z]{16}|xox[baprs]-[A-Za-z0-9-]{10,}|eyJ[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}|Bearer\s+[A-Za-z0-9._~+/=-]{8,})\b",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex SecretValueRegex();

    [GeneratedRegex(
        @"\b(token|secret|password|passwd|api[_-]?key|authorization)\s*[:=]\s*(?:(?:basic|bearer|digest|negotiate)\s+)?(""[^""]*""|'[^']*'|\S+)",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex SecretPairRegex();

    [GeneratedRegex(
        @"\b(?:https?|wss?|file)://[^\s""']+",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex UrlRegex();

    [GeneratedRegex(
        @"\\\\[^\s""']+",
        RegexOptions.CultureInvariant)]
    private static partial Regex UncPathRegex();

    [GeneratedRegex(
        @"(?<![\w.-])(?:[A-Za-z]:\\|/)[^\s""']+",
        RegexOptions.CultureInvariant)]
    private static partial Regex AbsolutePathRegex();

    [GeneratedRegex(
        @"(?<![\w.-])(?:\.{1,2}/|[\w.-]+/)[^\s""']+",
        RegexOptions.CultureInvariant)]
    private static partial Regex RelativePathRegex();
}
