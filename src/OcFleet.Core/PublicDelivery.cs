using System.Text.Json;
using System.Text.RegularExpressions;

namespace OcFleet.Core;

/// <summary>
/// Public pull/merge request text. It is derived only from structured task
/// metadata and never from the internal task body or acceptance text.
/// </summary>
public sealed record PublicDeliveryText(string Title, string Body);

/// <summary>
/// Builds and sanitizes the text that is published to a pull/merge request.
/// Provider and model identifiers are recognized from the local fleet config,
/// including config keys this build does not map, and from structural
/// provider/model reference forms; no vendor or model names are hardcoded in
/// this source file.
/// </summary>
public static partial class PublicDelivery
{
    public const string Redaction = "[redacted]";

    private const string LegacyChangesInstruction = "Intended touches (not a final diff";

    [GeneratedRegex(
        @"\[redacted\]|<redacted>",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex PlaceholderRegex();

    /// <summary>
    /// The deferred-details placeholder that points readers at the pull request
    /// instead of describing the change. Generated commit and request text must
    /// carry the description itself, so the phrase is never published or
    /// preserved.
    /// </summary>
    [GeneratedRegex(
        @"\bsee\s+(?:the\s+)?(?:pull\s+request|pr)\s+for\s+details\s*\.?",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex DeferredDetailsRegex();

    /// <summary>
    /// The legacy generated Changes template instruction, from its opening
    /// phrase through the closing parenthesis and colon when present. Matching
    /// ignores letter case so provider text carrying a case variant is still
    /// treated as dirty and removed from generated titles.
    /// </summary>
    private static readonly Regex LegacyInstruction = new(
        Regex.Escape(LegacyChangesInstruction) + @"[^)\r\n]*\)?:?",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    /// <summary>
    /// Absolute local paths, including home, temporary, workspace, application,
    /// system, and Windows drive or UNC paths.
    /// </summary>
    [GeneratedRegex(
        @"(?<![\w])/(?:Users|home|private|var|tmp|opt|mnt|Volumes|workspace|Applications|Library|root|usr|etc|srv)/\S*"
        + @"|(?<![\w])[A-Za-z]:\\\S*"
        + @"|\\\\[A-Za-z0-9._-]+\\\S*",
        RegexOptions.CultureInvariant)]
    private static partial Regex LocalPathRegex();

    /// <summary>
    /// Real session identifiers use an underscore after the <c>ses</c> or
    /// <c>sess</c> prefix, or the <c>session_id:</c> label form. Hyphenated
    /// prose such as <c>session-state</c> is a normal phrase and must survive.
    /// </summary>
    [GeneratedRegex(
        @"\b(?:ses|sess)_[A-Za-z0-9]{4,}\b|\bsession[_\s-]?id\s*[:=]\s*\S+",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex SessionRegex();

    [GeneratedRegex(
        @"\b(?:task|board|fleet|t)-\d+\b",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex TaskMetadataRegex();

    [GeneratedRegex(
        @"\bfleet/[\w./-]+",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex BranchMetadataRegex();

    /// <summary>
    /// The <c>.fleet</c> directory is always internal metadata, even when it
    /// appears as the first component of a repository-relative path.
    /// </summary>
    [GeneratedRegex(
        @"\.fleet(?:[/\\]\S*)?",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex ProcessDirectoryRegex();

    [GeneratedRegex(
        @"\b(?:provider|model)\s*[:=]\s*[^\s,;]+",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex ModelLabelRegex();

    /// <summary>
    /// Provider/model identifiers in tagged or untagged form, with one or more
    /// vendor/team segments. Matching is case-insensitive because a structural
    /// identifier is not required to match the local config's letter case.
    /// Digits are not required, so a tagged identifier with a non-numeric
    /// model name is still recognized.
    /// </summary>
    [GeneratedRegex(
        @"(?<![\w./-])(?:[a-z][a-z0-9_-]{1,}/)+[a-z0-9][a-z0-9._-]*#[a-z0-9][a-z0-9._-]*(?![\w./-])"
        + @"|(?<![\w./-])(?:[a-z][a-z0-9_-]{2,}/)+[a-z][a-z0-9._-]{2,}(?![\w./-])",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex ProviderModelRegex();

    /// <summary>
    /// Repository paths share the <c>vendor/model</c> shape. Source and
    /// documentation files are excluded by extension, and common repository
    /// path roots are excluded so the Changes section keeps its entries.
    /// </summary>
    [GeneratedRegex(
        @"\.(?:cs|csproj|props|targets|sln|slnx|ts|tsx|js|jsx|mjs|cjs|json|jsonc|md|mdx|yml|yaml|toml|xml|html|css|scss|sh|ps1|py|rb|go|rs|java|kt|swift|sql|db|lock|txt|log|png|jpg|jpeg|gif|svg|pdf)$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex FileExtensionRegex();

    [GeneratedRegex(
        @"^(?:src|tests|test|docs|doc|plugin|config|agents|artifacts|scripts|tools|lib|app|packages|node_modules|bin|obj|\.fleet)(?:/|$)",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex RepositoryPathRegex();

    /// <summary>
    /// Compose the clean public title and the Summary/Changes/Verification/
    /// Risk sections from structured task fields. Internal values and literal
    /// placeholder markers are removed rather than published, and the task
    /// body and acceptance text are never copied.
    /// </summary>
    /// <param name="task">The task whose public fields are published.</param>
    /// <param name="config">The mapped local fleet configuration.</param>
    /// <param name="configJson">
    /// Raw local fleet configuration text. It supplies model values that the
    /// mapped <paramref name="config"/> object does not expose, such as the
    /// per-family keys used by older configurations.
    /// </param>
    public static PublicDeliveryText Compose(
        FleetTask task,
        FleetConfig? config = null,
        string? configJson = null,
        string? prose = null)
    {
        IReadOnlyList<string> sensitive = SensitiveValues(config, configJson);
        var title = ComposeTitle(task, sensitive);
        return new PublicDeliveryText(title, ComposeBody(task, title, sensitive, prose));
    }

    /// <summary>
    /// Compose the self-contained public body for a task, using the supplied
    /// title as the Summary line. The body is generated from structured task
    /// metadata, so it never depends on existing request text and can be reused
    /// as a squash commit body when a maintainer preserved the request title.
    /// </summary>
    public static string ComposeBody(
        FleetTask task,
        string title,
        FleetConfig? config = null,
        string? configJson = null,
        string? prose = null)
    {
        IReadOnlyList<string> sensitive = SensitiveValues(config, configJson);
        return ComposeBody(
            task,
            RequireSafe("pull request title", title, sensitive),
            sensitive,
            prose);
    }

    private static string ComposeTitle(FleetTask task, IEnumerable<string> sensitive)
    {
        var rawTitle = RemoveInternal(FleetValues.StripTaskPrefix(task.Title), sensitive);
        return RequireSafe(
            "pull request title",
            FleetValues.CommitMessage(rawTitle, task.SyncReference),
            sensitive);
    }

    private static string ComposeBody(
        FleetTask task,
        string title,
        IEnumerable<string> sensitive,
        string? prose = null)
    {
        var paths = task.Touches
            .Where(touch => IsCleanPublicText(touch, sensitive))
            .ToArray();
        var changes = paths.Length == 0
            ? "No changed paths were reported."
            : string.Join('\n', paths.Select(touch => "- " + touch));
        var verification = "Verification was not required.";
        if (task.Verified)
        {
            verification = "Automated verification passed.";
        }
        else if (task.VerifyRequired)
        {
            verification = "Verification is required.";
        }

        var risk = "Standard risk: reviewed before merge.";
        if (task.Risk == TaskRisk.Risky)
        {
            risk = "Elevated risk: extra review and verification were required.";
        }
        else if (task.Risk == TaskRisk.Trivial)
        {
            risk = "Low risk: small, contained change.";
        }
        var explanation = string.IsNullOrWhiteSpace(prose)
            ? new[] { "## Changes", string.Empty, changes, string.Empty }
            : new[] { prose.Trim(), string.Empty };
        var body = string.Join('\n', [
            "## Summary",
            string.Empty,
            title,
            string.Empty,
            .. explanation,
            "## Verification",
            string.Empty,
            verification,
            string.Empty,
            "## Risk",
            string.Empty,
            risk,
        ]);
        return RequireSafe("pull request body", body, sensitive);
    }

    /// <summary>
    /// True when supplied request text is safe to keep as public text: it is
    /// present, contains no literal redaction placeholder or legacy internal
    /// template instruction, and no recognized internal value survives.
    /// </summary>
    public static bool IsCleanPublicText(
        string? text,
        IEnumerable<string>? sensitive = null)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        return !PlaceholderRegex().IsMatch(text)
            && !LegacyInstruction.IsMatch(text)
            && Matches(text, sensitive).Count == 0;
    }

    /// <summary>
    /// Remove literal placeholder markers, the legacy template instruction,
    /// and internal values instead of publishing them.
    /// </summary>
    private static string RemoveInternal(string text, IEnumerable<string> sensitive)
    {
        var value = PlaceholderRegex().Replace(text, string.Empty);
        value = LegacyInstruction.Replace(value, string.Empty);
        value = DeferredDetailsRegex().Replace(value, string.Empty);
        value = ApplyPatterns(value, null, remove: true);
        value = ProviderModelRegex().Replace(
            value,
            match => LooksLikePath(match.Value) ? match.Value : string.Empty);

        foreach (var token in Tokens(sensitive))
        {
            value = Regex.Replace(
                value,
                Regex.Escape(token),
                string.Empty,
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }

        return value;
    }

    /// <summary>
    /// Replace every recognized internal value with a redaction marker.
    /// Ordinary product words such as board, fleet, worktree, and kanban are
    /// not internal metadata by themselves and are preserved.
    /// </summary>
    public static string Redact(string? text, IEnumerable<string>? sensitive = null)
    {
        var value = ApplyPatterns(text ?? string.Empty, null);

        value = ProviderModelRegex().Replace(
            value,
            match => LooksLikePath(match.Value) ? match.Value : Redaction);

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
        var original = text ?? string.Empty;
        var matches = new List<string>();
        _ = ApplyPatterns(original, matches);

        foreach (Match match in DeferredDetailsRegex().Matches(original))
        {
            matches.Add(match.Value);
        }

        matches.AddRange(ProviderModelRegex().Matches(original)
            .Select(static match => match.Value)
            .Where(value => !LooksLikePath(value)));

        matches.AddRange(Tokens(sensitive ?? [])
            .Where(token => original.Contains(token, StringComparison.OrdinalIgnoreCase)));

        return matches;
    }

    /// <summary>
    /// Apply every structural pattern in a fixed order. Path-aware patterns
    /// keep a match that is a normal repository path so touched paths survive,
    /// while all other matches are recorded and replaced.
    /// </summary>
    private static string ApplyPatterns(string value, List<string>? matches, bool remove = false)
    {
        value = LocalPathRegex().Replace(value, match => Replace(match, matches, remove));
        value = SessionRegex().Replace(value, match => Replace(match, matches, remove));
        value = BranchMetadataRegex().Replace(value, match => KeepOrRedact(value, match, matches, remove));
        value = TaskMetadataRegex().Replace(value, match => Replace(match, matches, remove));
        value = ProcessDirectoryRegex().Replace(value, match => Replace(match, matches, remove));
        value = ModelLabelRegex().Replace(value, match => Replace(match, matches, remove));
        return value;
    }

    private static string Replace(Match match, List<string>? matches, bool remove)
    {
        matches?.Add(match.Value);
        return remove ? string.Empty : Redaction;
    }

    /// <summary>
    /// Redact branch-like tokens such as <c>fleet/T-0042</c>, but preserve a
    /// repository-relative path that merely contains a fleet component.
    /// </summary>
    private static string KeepOrRedact(
        string text,
        Match match,
        List<string>? matches,
        bool remove = false) =>
        IsPathToken(text, match) ? match.Value : Replace(match, matches, remove);

    /// <summary>
    /// True when the match sits inside a repository-relative path token. A
    /// <c>fleet/</c>-prefixed token is internal branch metadata even when it
    /// carries a documentation-like extension (for example
    /// <c>fleet/release-notes.md</c>). A repository-relative path that merely
    /// contains a fleet component (for example <c>docs/fleet/guide.md</c>) is
    /// still a normal path and is preserved.
    /// </summary>
    private static bool IsPathToken(string text, Match match)
    {
        var start = match.Index;
        while (start > 0 && !IsTokenBoundary(text[start - 1]))
        {
            start--;
        }

        var end = match.Index + match.Length;
        while (end < text.Length && !IsTokenBoundary(text[end]))
        {
            end++;
        }

        var token = text[start..end].Trim(PathTokenDecoration);

        // A token that starts with the fleet branch prefix is internal even when
        // it carries a documentation-like extension (for example
        // fleet/release-notes.md). A repository-relative path that merely
        // contains a fleet component (for example docs/fleet/guide.md) is still
        // a normal path and is preserved.
        if (token.StartsWith("fleet/", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return LooksLikePath(token);
    }

    private static bool IsTokenBoundary(char value) =>
        char.IsWhiteSpace(value) || TokenBoundaries.AsSpan().IndexOf(value) >= 0;

    private const string TokenBoundaries = "\"'`()[]{}<>,;";

    private static readonly char[] PathTokenDecoration =
    [
        '"', '\'', '`', '(', ')', '[', ']', '{', '}', '<', '>', ',', ';', ':', '.',
    ];

    /// <summary>
    /// Read every model value from the raw local config, including keys this
    /// build does not map. Older configurations list one key per model family
    /// under <c>review_models</c>, so only that section and <c>agent_models</c>
    /// are read; unrelated config values are ignored.
    /// </summary>
    /// <exception cref="FleetException">
    /// Thrown with <c>delivery_unsafe</c> when the config cannot be parsed, so
    /// delivery fails closed instead of publishing an unread model value.
    /// </exception>
    public static IReadOnlyList<string> ConfigValues(string? configJson)
    {
        if (string.IsNullOrWhiteSpace(configJson))
        {
            return [];
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(configJson);
        }
        catch (JsonException)
        {
            throw new FleetException(
                "cannot read the local fleet config for delivery sanitization",
                "delivery_unsafe");
        }

        using (document)
        {
            var values = new List<string>();
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty property in document.RootElement.EnumerateObject()
                    .Where(property => IsModelSection(property.Name)))
                {
                    CollectStrings(property.Value, values);
                }
            }

            return values;
        }
    }

    /// <summary>Collect the internal values that must never be published.</summary>
    public static IReadOnlyList<string> SensitiveValues(
        FleetConfig? config = null,
        string? configJson = null)
    {
        var values = new List<string?>();
        if (config is not null)
        {
            values.Add(config.ReviewModels.Primary);
            values.Add(config.ReviewModels.Secondary);
            values.Add(config.ReviewModels.Fallback);
            values.Add(config.AgentModels.Fleet);
            values.Add(config.AgentModels.FleetLoop);
            values.Add(config.AgentModels.Worker);
            values.Add(config.AgentModels.Reviewer);
            values.Add(config.AgentModels.Verifier);
            values.Add(config.AgentModels.Scout);
            values.Add(config.AgentModels.Architect);
        }

        values.AddRange(ConfigValues(configJson));
        return Tokens(values);
    }

    private static bool IsModelSection(string name) =>
        string.Equals(name, "review_models", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "agent_models", StringComparison.OrdinalIgnoreCase);

    private static void CollectStrings(JsonElement element, List<string> values)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                var text = element.GetString();
                if (!string.IsNullOrWhiteSpace(text))
                {
                    values.Add(text);
                }

                break;
            case JsonValueKind.Object:
                foreach (JsonProperty property in element.EnumerateObject())
                {
                    CollectStrings(property.Value, values);
                }

                break;
            case JsonValueKind.Array:
                foreach (JsonElement item in element.EnumerateArray())
                {
                    CollectStrings(item, values);
                }

                break;
        }
    }

    private static bool LooksLikePath(string value) =>
        FileExtensionRegex().IsMatch(value) || RepositoryPathRegex().IsMatch(value);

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

                // A trailing #tag is a config qualifier, not a model name. Add
                // the bare model without ever adding the tag word itself.
                var tag = part.IndexOf('#', StringComparison.Ordinal);
                if (tag > 0)
                {
                    Add(part[..tag]);
                }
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
