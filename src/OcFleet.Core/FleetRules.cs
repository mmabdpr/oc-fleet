using System.Globalization;
using System.Text;
using System.Text.Json;

namespace OcFleet.Core;

public sealed record ProjectRule
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public required string Text { get; init; }
    public string Kind { get; init; } = "requirement";
    public string Severity { get; init; } = "must";
    public string Enforcement { get; init; } = "review";
    public string? Check { get; init; }
    public IReadOnlyList<string> Scope { get; init; } = [];
    public string Source { get; init; } = "user";
    public string? SourceTask { get; init; }
    public string? PreventionTask { get; init; }
    public required string CreatedAt { get; init; }
    public required string UpdatedAt { get; init; }
    public bool Active { get; init; } = true;

    public bool AppliesTo(IReadOnlyList<string> touches) =>
        Scope.Count == 0 || touches.Count == 0 || FleetValues.TouchesOverlap(Scope, touches);
}

public sealed record RuleBook
{
    public int Schema { get; init; } = 1;
    public int NextId { get; init; } = 1;
    public IReadOnlyList<ProjectRule> Rules { get; init; } = [];
}

public sealed record RuleUpdate
{
    public string? Title { get; init; }
    public string? Text { get; init; }
    public string? Kind { get; init; }
    public string? Severity { get; init; }
    public string? Enforcement { get; init; }
    public string? Check { get; init; }
    public IReadOnlyList<string>? Scope { get; init; }
    public string? PreventionTask { get; init; }
    public bool? Active { get; init; }
}

public sealed class FleetRules
{
    private static readonly string[] Kinds = ["policy", "requirement", "convention", "prevention"];
    private static readonly string[] Severities = ["must", "should"];
    private static readonly string[] Enforcements = ["review", "command", "manual"];
    private static readonly string[] Sources = ["user", "agent", "bug"];

    private readonly string _root;
    private readonly IClock _clock;
    private readonly IFleetFileSystem _files;
    private readonly object _gate = new();

    public FleetRules(string root, IClock clock, IFleetFileSystem files)
    {
        _root = root;
        _clock = clock;
        _files = files;
    }

    public RuleBook Load()
    {
        var path = FleetRoot.RulesPath(_root);
        if (!_files.FileExists(path))
        {
            return new RuleBook();
        }

        try
        {
            RuleBook book = JsonSerializer.Deserialize<RuleBook>(_files.ReadAllText(path), FleetJson.ConfigOptions)
                ?? throw new FleetException("rules.json is empty", "invalid_rules");
            return book with
            {
                NextId = Math.Max(book.NextId, NextNumber(book.Rules)),
                Rules = [.. book.Rules.Select(rule => rule with { Kind = NormalizeKind(rule.Kind) })],
            };
        }
        catch (JsonException exception)
        {
            throw new FleetException($"cannot read {path}: {exception.Message}", "invalid_rules");
        }
    }

    public IReadOnlyList<ProjectRule> List(bool includeInactive = false, IReadOnlyList<string>? touches = null)
    {
        var rules = Load().Rules
            .Where(rule => (includeInactive || rule.Active)
                           && (touches is null || rule.AppliesTo(touches)))
            .OrderByDescending(rule => rule.Active)
            .ThenBy(rule => rule.Id, StringComparer.Ordinal)
            .ToList();
        return rules;
    }

    public ProjectRule Get(string id)
    {
        var normalized = NormalizeId(id);
        return Load().Rules.FirstOrDefault(rule => string.Equals(rule.Id, normalized, StringComparison.OrdinalIgnoreCase))
            ?? throw new FleetException($"rule {normalized} not found", "rule_not_found");
    }

    public ProjectRule Add(
        string title,
        string text,
        string kind = "requirement",
        string severity = "must",
        string enforcement = "review",
        string? check = null,
        IReadOnlyList<string>? scope = null,
        string source = "user",
        string? sourceTask = null,
        string? preventionTask = null)
    {
        lock (_gate)
        {
            RuleBook book = Load();
            var now = FleetTime.Format(_clock.UtcNow);
            var id = $"R-{book.NextId:0000}";
            var rule = new ProjectRule
            {
                Id = id,
                Title = Require(title, "title"),
                Text = Require(text, "text"),
                Kind = Allowed(NormalizeKind(kind), Kinds, "kind"),
                Severity = Allowed(severity, Severities, "severity"),
                Enforcement = Allowed(enforcement, Enforcements, "enforcement"),
                Check = Blank(check),
                Scope = FleetValues.NormalizeTouches(scope),
                Source = Allowed(source, Sources, "source"),
                SourceTask = Blank(sourceTask),
                PreventionTask = Blank(preventionTask),
                CreatedAt = now,
                UpdatedAt = now,
                Active = true,
            };
            RuleBook next = book with
            {
                NextId = book.NextId + 1,
                Rules = [.. book.Rules, rule],
            };
            Save(next);
            return rule;
        }
    }

    public ProjectRule Update(string id, RuleUpdate update)
    {
        lock (_gate)
        {
            RuleBook book = Load();
            var normalized = NormalizeId(id);
            var index = book.Rules.ToList().FindIndex(rule =>
                string.Equals(rule.Id, normalized, StringComparison.OrdinalIgnoreCase));
            if (index < 0)
            {
                throw new FleetException($"rule {normalized} not found", "rule_not_found");
            }

            ProjectRule old = book.Rules[index];
            ProjectRule rule = ApplyUpdate(old, update);
            var rules = book.Rules.ToList();
            rules[index] = rule;
            Save(book with { Rules = rules });
            return rule;
        }
    }

    public ProjectRule Archive(string id) => Update(id, new RuleUpdate { Active = false });

    private ProjectRule ApplyUpdate(ProjectRule old, RuleUpdate update) =>
        old with
        {
            Title = update.Title is null ? old.Title : Require(update.Title, "title"),
            Text = update.Text is null ? old.Text : Require(update.Text, "text"),
            Kind = update.Kind is null ? old.Kind : Allowed(NormalizeKind(update.Kind), Kinds, "kind"),
            Severity = update.Severity is null ? old.Severity : Allowed(update.Severity, Severities, "severity"),
            Enforcement = update.Enforcement is null
                ? old.Enforcement
                : Allowed(update.Enforcement, Enforcements, "enforcement"),
            Check = update.Check is null ? old.Check : Blank(update.Check),
            Scope = update.Scope is null ? old.Scope : FleetValues.NormalizeTouches(update.Scope),
            PreventionTask = update.PreventionTask is null
                ? old.PreventionTask
                : Blank(update.PreventionTask),
            Active = update.Active ?? old.Active,
            UpdatedAt = FleetTime.Format(_clock.UtcNow),
        };

    public string RenderMarkdown(IReadOnlyList<ProjectRule>? rules = null)
    {
        rules ??= List(includeInactive: true);
        var builder = new StringBuilder();
        builder.AppendLine("# Fleet project rules");
        builder.AppendLine();
        builder.AppendLine("> Generated from `.fleet/rules.json`. Edit rules through the fleet tools, not this file.");
        builder.AppendLine();
        if (rules.Count == 0)
        {
            builder.AppendLine("_No project rules yet._");
            return builder.ToString();
        }

        foreach (IGrouping<string, ProjectRule> group in rules.GroupBy(rule => rule.Severity))
        {
            builder.AppendLine(group.Key == "must" ? "## Must" : "## Should");
            builder.AppendLine();
            foreach (ProjectRule? rule in group)
            {
                builder.AppendLine(CultureInfo.InvariantCulture, $"### {rule.Id} — {rule.Title}{(rule.Active ? "" : " (archived)")}");
                builder.AppendLine();
                builder.AppendLine(rule.Text);
                builder.AppendLine();
                builder.AppendLine(
                    CultureInfo.InvariantCulture,
                    $"- Kind: `{rule.Kind}` · Enforcement: `{rule.Enforcement}` · Source: `{rule.Source}`");
                builder.AppendLine(rule.Scope.Count == 0
                    ? "- Scope: whole repository"
                    : $"- Scope: {string.Join(", ", rule.Scope.Select(scope => $"`{scope}`"))}");
                if (!string.IsNullOrWhiteSpace(rule.Check))
                {
                    builder.AppendLine(CultureInfo.InvariantCulture, $"- Check: `{rule.Check}`");
                }
                if (!string.IsNullOrWhiteSpace(rule.SourceTask))
                {
                    builder.AppendLine(CultureInfo.InvariantCulture, $"- Source task: `{rule.SourceTask}`");
                }
                if (!string.IsNullOrWhiteSpace(rule.PreventionTask))
                {
                    builder.AppendLine(CultureInfo.InvariantCulture, $"- Prevention task: `{rule.PreventionTask}`");
                }
                builder.AppendLine();
            }
        }

        return builder.ToString();
    }

    private void Save(RuleBook book)
    {
        var directory = Path.Combine(_root, FleetRoot.FleetDir);
        _files.CreateDirectory(directory);
        var path = FleetRoot.RulesPath(_root);
        var lockPath = Path.Combine(directory, "rules.lock");
        using Stream lockFile = AcquireLock(lockPath);
        var temp = $"{path}.tmp-{_files.ProcessId}";
        _files.WriteAllText(temp, JsonSerializer.Serialize(book, FleetJson.Options));
        _files.Move(temp, path);
        _files.WriteAllText(FleetRoot.RulesMarkdownPath(_root), RenderMarkdown(book.Rules));
    }

    private Stream AcquireLock(string path)
    {
        var attempt = 0;
        while (true)
        {
            try
            {
                return _files.OpenExclusive(path);
            }
            catch (IOException) when (attempt < 59)
            {
                _clock.Sleep(TimeSpan.FromMilliseconds(50));
                attempt++;
            }
        }
    }

    private static int NextNumber(IReadOnlyList<ProjectRule> rules)
    {
        IEnumerable<int> numbers = rules
            .Select(rule => rule.Id)
            .Where(id => id.StartsWith("R-", StringComparison.Ordinal))
            .Select(id =>
            {
                _ = int.TryParse(
                    id[2..],
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out var number);
                return number;
            });
        return numbers.DefaultIfEmpty(0).Max() + 1;
    }

    private static string NormalizeId(string id)
    {
        var value = id.Trim().ToUpperInvariant();
        if (value.Length == 0)
        {
            throw new FleetException("rule id is required", "invalid_rule");
        }

        return value.StartsWith('R', StringComparison.Ordinal) ? value : $"R-{value}";
    }

    private static string Require(string value, string name) =>
        string.IsNullOrWhiteSpace(value)
            ? throw new FleetException($"{name} is required", "invalid_rule")
            : value.Trim();

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    // Legacy `forbidden` (never an engine kind) reads as `policy` for one release.
    private static string NormalizeKind(string kind) =>
        string.Equals(kind.Trim(), "forbidden", StringComparison.OrdinalIgnoreCase) ? "policy" : kind;

    private static string Allowed(string value, IReadOnlyList<string> allowed, string name)
    {
        var normalized = value.Trim().ToLowerInvariant();
        return allowed.Contains(normalized, StringComparer.Ordinal)
            ? normalized
            : throw new FleetException($"{name} must be one of {string.Join(", ", allowed)}", "invalid_rule");
    }
}
