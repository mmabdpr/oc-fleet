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
public sealed class FleetRedactor : ILogRedactor
{
    private const string Redacted = "[redacted]";

    private static readonly Regex SecretValue = new(
        @"\b(gh[pousr]_[A-Za-z0-9_]{20,}|github_pat_[A-Za-z0-9_]{20,}|glpat-[A-Za-z0-9_-]{10,}|sk-[A-Za-z0-9_-]{20,}|sk_live_[A-Za-z0-9]{10,}|sk_test_[A-Za-z0-9]{10,}|npm_[A-Za-z0-9]{20,}|AKIA[0-9A-Z]{16}|xox[baprs]-[A-Za-z0-9-]{10,}|eyJ[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}|Bearer\s+[A-Za-z0-9._~+/=-]{8,})\b",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex SecretPair = new(
        @"\b(token|secret|password|passwd|api[_-]?key|authorization)\s*[:=]\s*(?:(?:basic|bearer|digest|negotiate)\s+)?(""[^""]*""|'[^']*'|\S+)",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex Url = new(
        @"\b(?:https?|wss?|file)://[^\s""']+",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex UncPath = new(
        @"\\\\[^\s""']+",
        RegexOptions.CultureInvariant);

    private static readonly Regex AbsolutePath = new(
        @"(?<![\w.-])(?:[A-Za-z]:\\|/)[^\s""']+",
        RegexOptions.CultureInvariant);

    private static readonly Regex RelativePath = new(
        @"(?<![\w.-])(?:\.{1,2}/|[\w.-]+/)[^\s""']+",
        RegexOptions.CultureInvariant);

    public LogFields Sanitize(LogFields fields)
    {
        ArgumentNullException.ThrowIfNull(fields);
        var changed = false;
        foreach (var pair in fields.Values)
        {
            if (!ReferenceEquals(Sanitize(pair.Value), pair.Value))
            {
                changed = true;
                break;
            }
        }

        if (!changed)
        {
            return fields;
        }

        var sanitized = new List<KeyValuePair<string, LogValue>>(fields.Values.Count);
        foreach (var pair in fields.Values)
        {
            sanitized.Add(new KeyValuePair<string, LogValue>(pair.Key, Sanitize(pair.Value)));
        }

        return new LogFields(sanitized);
    }

#pragma warning disable CA1822 // Injected adapter shape; shared redaction behavior has no per-call state.
    public LogValue Sanitize(LogValue value)
#pragma warning restore CA1822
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
            List<LogValue>? items = null;
            for (var index = 0; index < value.Items!.Count; index++)
            {
                var item = value.Items[index];
                var safe = Sanitize(item);
                if (items is null)
                {
                    if (ReferenceEquals(safe, item))
                    {
                        continue;
                    }

                    items = new List<LogValue>(value.Items.Count);
                    for (var prior = 0; prior < index; prior++)
                    {
                        items.Add(value.Items[prior]);
                    }
                }

                items.Add(safe);
            }

            return items is null ? value : LogValue.FromArray([.. items]);
        }

        return value;
    }

#pragma warning disable CA1822 // Shared redaction behavior is exposed through the injected adapter.
    public string SanitizeText(string text)
#pragma warning restore CA1822
    {
        ArgumentNullException.ThrowIfNull(text);
        var sanitized = SecretValue.Replace(text, Redacted);
        sanitized = SecretPair.Replace(
            sanitized,
            match => $"{match.Groups[1].Value}={Redacted}");
        sanitized = Url.Replace(sanitized, Redacted);
        sanitized = UncPath.Replace(sanitized, Redacted);
        sanitized = AbsolutePath.Replace(sanitized, Redacted);
        sanitized = RelativePath.Replace(sanitized, Redacted);
        return sanitized.Length <= LogLimits.TextMaxLength ? sanitized : Redacted;
    }
}
