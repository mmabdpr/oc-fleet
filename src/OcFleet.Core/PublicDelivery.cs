using System.Text.RegularExpressions;

namespace OcFleet.Core;

/// <summary>
/// Public pull/merge request text. It is derived only from structured task
/// metadata and never from the internal task body or acceptance text.
/// </summary>
public sealed record PublicDeliveryText(string Title, string Body);

/// <summary>
/// Builds and sanitizes the text that is published to a pull/merge request.
/// Provider and model identifiers are recognized from the local fleet config
/// and from structural provider/model reference forms; no vendor or model
/// names are hardcoded in this source file.
/// </summary>
public static class PublicDelivery
{
    public const string Redaction = "[redacted]";

    private static readonly Regex LocalPath = new(
        @"(?<![\w])/(?:Users|home|private|var|tmp|opt|mnt|Volumes|root)/\S*|\b[A-Za-z]:\\\S*",
        RegexOptions.CultureInvariant);

    private static readonly Regex Session = new(
        @"\b(?:ses|sess|session)[_-][A-Za-z0-9]{4,}\b|\bsession[_\s-]?id\s*[:=]\s*\S+",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex TaskMetadata = new(
        @"\b(?:task|board|fleet|t)-\d+\b",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex BranchMetadata = new(
        @"\bfleet/[\w./-]+",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex ProcessMetadata = new(
        @"\.fleet(?:[/\\]\S*)?|\b(?:fleet|board|worktree|kanban|checkpoint|lease)\b",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex ModelLabel = new(
        @"\b(?:provider|model)\s*[:=]\s*[^\s,;]+",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex ProviderModel = new(
        @"(?<![\w./-])[a-z][a-z0-9_-]{2,}/[a-z0-9][a-z0-9._-]*\d[a-z0-9._-]*(?![\w./-])",
        RegexOptions.CultureInvariant);

    private static readonly Regex[] Patterns =
    [
        LocalPath,
        Session,
        BranchMetadata,
        TaskMetadata,
        ProcessMetadata,
        ModelLabel,
        ProviderModel,
    ];

    /// <summary>
    /// Compose the public title and the required Summary/Changes/Verification/
    /// Risk sections from structured task fields.
    /// </summary>
    public static PublicDeliveryText Compose(FleetTask task, FleetConfig? config = null)
    {
        var sensitive = SensitiveValues(config);
        var title = RequireSafe(
            "pull request title",
            Redact(FleetValues.CommitMessage(task.Title, task.SyncReference), sensitive),
            sensitive);
        var changes = task.Touches.Count == 0
            ? "- No changed files were reported."
            : string.Join('\n', task.Touches.Select(touch => "- " + Redact(touch, sensitive)));
        var verification = task.Verified
            ? "Automated verification passed."
            : task.VerifyRequired
                ? "Verification is required."
                : "Verification was not required.";
        var risk = task.Risk == TaskRisk.Risky
            ? "Elevated risk: extra review and verification were required."
            : task.Risk == TaskRisk.Trivial
                ? "Low risk: small, contained change."
                : "Standard risk: reviewed before merge.";
        var body = string.Join('\n', [
            "## Summary",
            string.Empty,
            title,
            string.Empty,
            "## Changes",
            string.Empty,
            changes,
            string.Empty,
            "## Verification",
            string.Empty,
            verification,
            string.Empty,
            "## Risk",
            string.Empty,
            risk,
        ]);
        return new PublicDeliveryText(
            title,
            RequireSafe("pull request body", body, sensitive));
    }

    /// <summary>Replace every recognized internal value with a redaction marker.</summary>
    public static string Redact(string? text, IEnumerable<string>? sensitive = null)
    {
        var value = text ?? string.Empty;
        foreach (var pattern in Patterns)
        {
            value = pattern.Replace(value, Redaction);
        }

        foreach (var token in Tokens(sensitive ?? []))
        {
            value = Regex.Replace(
                value,
                Regex.Escape(token),
                Redaction,
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }

        return value;
    }

    /// <summary>Fail closed when any internal value survives sanitization.</summary>
    public static string RequireSafe(
        string field,
        string? text,
        IEnumerable<string>? sensitive = null)
    {
        var value = text ?? string.Empty;
        if (Matches(value, sensitive).Count > 0)
        {
            throw new FleetException(
                $"{field} contains internal delivery metadata",
                "delivery_unsafe");
        }

        return value;
    }

    /// <summary>List internal values found in the supplied text.</summary>
    public static IReadOnlyList<string> Matches(
        string? text,
        IEnumerable<string>? sensitive = null)
    {
        var value = text ?? string.Empty;
        var matches = new List<string>();
        foreach (var pattern in Patterns)
        {
            foreach (Match match in pattern.Matches(value))
            {
                matches.Add(match.Value);
            }
        }

        foreach (var token in Tokens(sensitive ?? []))
        {
            if (value.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                matches.Add(token);
            }
        }

        return matches;
    }

    private static List<string> SensitiveValues(FleetConfig? config)
    {
        if (config is null)
        {
            return [];
        }

        return Tokens([
            config.ReviewModels.Primary,
            config.ReviewModels.Secondary,
            config.ReviewModels.Fallback,
            config.AgentModels.Fleet,
            config.AgentModels.FleetLoop,
            config.AgentModels.Worker,
            config.AgentModels.Reviewer,
            config.AgentModels.Verifier,
            config.AgentModels.Scout,
        ]);
    }

    private static List<string> Tokens(IEnumerable<string?> values)
    {
        var result = new List<string>();
        foreach (var value in values)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            Add(value);
            foreach (var part in value.Split(['/', ':'], StringSplitOptions.RemoveEmptyEntries))
            {
                Add(part);
            }
        }

        return result;

        void Add(string value)
        {
            var trimmed = value.Trim();
            if (trimmed.Length >= 3
                && !result.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
            {
                result.Add(trimmed);
            }
        }
    }
}
