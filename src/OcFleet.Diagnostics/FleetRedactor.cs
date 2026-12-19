using System.Text.RegularExpressions;
using OcFleet.Core.Logging;

namespace OcFleet.Diagnostics;

/// <summary>
/// Shared redactor for the producer, collector, and export paths. Attribute
/// names are allowlisted by the event catalog; this adapter scrubs secret
/// shapes, URLs, and absolute paths from text values, including nested arrays.
/// </summary>
public sealed class FleetRedactor
{
    private static readonly Regex SecretValue = new(
        @"\b(gh[pousr]_[A-Za-z0-9_]{20,}|github_pat_[A-Za-z0-9_]{20,}|glpat-[A-Za-z0-9_-]{10,}|sk-[A-Za-z0-9_-]{20,}|Bearer\s+[A-Za-z0-9._~+/=-]{8,})\b",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex SecretPair = new(
        @"\b(token|secret|password|passwd|api[_-]?key|authorization)\s*[:=]\s*(""[^""]*""|'[^']*'|\S+)",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex Url = new(
        @"\b(?:https?|wss?)://[^\s""']+",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex AbsolutePath = new(
        @"(?<![\w.-])(?:[A-Za-z]:\\|/)[^\s""']+",
        RegexOptions.CultureInvariant);

    public LogFields Sanitize(LogFields fields)
    {
        ArgumentNullException.ThrowIfNull(fields);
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
            return LogValue.FromText(SanitizeText(value.Text!));
        }

        if (value.Kind == LogValueKind.Array)
        {
            var items = new List<LogValue>();
            foreach (var item in value.Items!)
            {
                items.Add(Sanitize(item));
            }

            return LogValue.FromArray([.. items]);
        }

        return value;
    }

#pragma warning disable CA1822 // Shared redaction behavior is exposed through the injected adapter.
    public string SanitizeText(string text)
#pragma warning restore CA1822
    {
        ArgumentNullException.ThrowIfNull(text);
        var sanitized = SecretValue.Replace(text, "[redacted]");
        sanitized = SecretPair.Replace(
            sanitized,
            match => $"{match.Groups[1].Value}=[redacted]");
        sanitized = Url.Replace(sanitized, "[redacted]");
        return AbsolutePath.Replace(sanitized, "[redacted]");
    }
}
