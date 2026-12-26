using System.Globalization;
using System.Text;
using System.Text.Json;

namespace OcFleet.Core;

public sealed record Postmortem
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public string Summary { get; init; } = string.Empty;
    public string Impact { get; init; } = string.Empty;
    public string RootCause { get; init; } = string.Empty;
    public string Detection { get; init; } = string.Empty;
    public string Resolution { get; init; } = string.Empty;
    public string Prevention { get; init; } = string.Empty;
    public string Severity { get; init; } = "major";
    public string Status { get; init; } = "open";
    public string? SourceTask { get; init; }
    public IReadOnlyList<string> RuleIds { get; init; } = [];
    public IReadOnlyList<string> GateTaskIds { get; init; } = [];
    public required string CreatedAt { get; init; }
    public required string UpdatedAt { get; init; }
    public string? ClosedAt { get; init; }
}

public sealed record PostmortemBook
{
    public int Schema { get; init; } = 1;
    public int NextId { get; init; } = 1;
    public IReadOnlyList<Postmortem> Postmortems { get; init; } = [];
}

public sealed record PostmortemInput
{
    public required string Title { get; init; }
    public string Summary { get; init; } = string.Empty;
    public string Impact { get; init; } = string.Empty;
    public required string RootCause { get; init; }
    public string Detection { get; init; } = string.Empty;
    public required string Resolution { get; init; }
    public string Prevention { get; init; } = string.Empty;
    public string Severity { get; init; } = "major";
    public string Status { get; init; } = "open";
    public string? SourceTask { get; init; }
    public IReadOnlyList<string> RuleIds { get; init; } = [];
    public IReadOnlyList<string> GateTaskIds { get; init; } = [];
}

public sealed record PostmortemUpdate
{
    public string? Title { get; init; }
    public string? Summary { get; init; }
    public string? Impact { get; init; }
    public string? RootCause { get; init; }
    public string? Detection { get; init; }
    public string? Resolution { get; init; }
    public string? Prevention { get; init; }
    public string? Severity { get; init; }
    public string? Status { get; init; }
    public string? SourceTask { get; init; }
    public IReadOnlyList<string>? RuleIds { get; init; }
    public IReadOnlyList<string>? GateTaskIds { get; init; }
}

public sealed class FleetPostmortems(string root, IClock clock, IFleetFileSystem files)
{
    private static readonly string[] Severities = ["major", "critical"];
    private static readonly string[] Statuses = ["open", "closed"];

    private readonly IClock _clock = clock;
    private readonly IFleetFileSystem _files = files;
    private readonly string _path = FleetRoot.PostmortemsPath(root);
    private readonly string _markdownPath = FleetRoot.PostmortemsMarkdownPath(root);
    private readonly string _lockPath = Path.Combine(root, FleetRoot.FleetDir, "postmortems.lock");

    public PostmortemBook Load()
    {
        if (!_files.FileExists(_path))
        {
            return new PostmortemBook();
        }

        try
        {
            var json = _files.ReadAllText(_path, Encoding.UTF8);
            PostmortemBook book = JsonSerializer.Deserialize<PostmortemBook>(json, FleetJson.Options) ?? new PostmortemBook();
            var next = book.NextId < 1 ? 1 : book.NextId;
            foreach (Postmortem item in book.Postmortems)
            {
                next = Math.Max(next, Number(item.Id) + 1);
            }
            return book with { NextId = next };
        }
        catch (JsonException error)
        {
            throw new FleetException($"invalid_postmortems: {_path}: {error.Message}", "invalid_postmortems");
        }
    }

    public IReadOnlyList<Postmortem> List(bool includeClosed = true)
    {
        IReadOnlyList<Postmortem> items = Load().Postmortems;
        if (!includeClosed)
        {
            items = items.Where(item => item.Status != "closed").ToList();
        }
        return items
            .OrderBy(item => item.Status == "closed" ? 1 : 0)
            .ThenByDescending(item => item.CreatedAt, StringComparer.Ordinal)
            .ThenBy(item => item.Id, StringComparer.Ordinal)
            .ToList();
    }

    public Postmortem Get(string id)
    {
        var normalized = NormalizeId(id);
        return Load().Postmortems.FirstOrDefault(item => item.Id == normalized)
            ?? throw new FleetException($"unknown post-mortem: {normalized}", "not_found");
    }

    public Postmortem Add(PostmortemInput input)
    {
        var title = Require(input.Title, "title");
        var rootCause = Require(input.RootCause, "root_cause");
        var resolution = Require(input.Resolution, "resolution");
        var severity = Allowed(input.Severity, Severities, "severity");
        var status = Allowed(input.Status, Statuses, "status");
        var now = FleetTime.Format(_clock.UtcNow);

        PostmortemBook book = Load();
        var item = new Postmortem
        {
            Id = NextNumber(book.NextId),
            Title = title,
            Summary = Trim(input.Summary),
            Impact = Trim(input.Impact),
            RootCause = rootCause,
            Detection = Trim(input.Detection),
            Resolution = resolution,
            Prevention = Trim(input.Prevention),
            Severity = severity,
            Status = status,
            SourceTask = NormalizeTask(input.SourceTask),
            RuleIds = NormalizeLinks(input.RuleIds),
            GateTaskIds = NormalizeLinks(input.GateTaskIds),
            CreatedAt = now,
            UpdatedAt = now,
            ClosedAt = status == "closed" ? now : null,
        };

        var next = new PostmortemBook
        {
            Schema = book.Schema,
            NextId = book.NextId + 1,
            Postmortems = [.. book.Postmortems, item],
        };
        Save(next);
        return item;
    }

    public Postmortem Update(string id, PostmortemUpdate patch)
    {
        PostmortemBook book = Load();
        Postmortem current = book.Postmortems.FirstOrDefault(item => item.Id == NormalizeId(id))
            ?? throw new FleetException($"unknown post-mortem: {NormalizeId(id)}", "not_found");

        var status = patch.Status is null ? current.Status : Allowed(patch.Status, Statuses, "status");
        var now = FleetTime.Format(_clock.UtcNow);
        Postmortem updated = ApplyLinks(
            ApplyContent(current, patch, status, now),
            patch,
            status,
            now);

        var postmortems = book.Postmortems.Select(item => item.Id == updated.Id ? updated : item).ToList();
        Save(book with { Postmortems = postmortems });
        return updated;
    }

    private static Postmortem ApplyContent(
        Postmortem current,
        PostmortemUpdate patch,
        string status,
        string now) =>
        current with
        {
            Title = patch.Title is null ? current.Title : Require(patch.Title, "title"),
            Summary = patch.Summary is null ? current.Summary : Trim(patch.Summary),
            Impact = patch.Impact is null ? current.Impact : Trim(patch.Impact),
            RootCause = patch.RootCause is null ? current.RootCause : Require(patch.RootCause, "root_cause"),
            Detection = patch.Detection is null ? current.Detection : Trim(patch.Detection),
            Resolution = patch.Resolution is null ? current.Resolution : Require(patch.Resolution, "resolution"),
            Prevention = patch.Prevention is null ? current.Prevention : Trim(patch.Prevention),
            Severity = patch.Severity is null ? current.Severity : Allowed(patch.Severity, Severities, "severity"),
            Status = status,
            UpdatedAt = now,
        };

    private static Postmortem ApplyLinks(
        Postmortem current,
        PostmortemUpdate patch,
        string status,
        string now) =>
        current with
        {
            SourceTask = patch.SourceTask is null ? current.SourceTask : NormalizeTask(patch.SourceTask),
            RuleIds = patch.RuleIds is null ? current.RuleIds : NormalizeLinks(patch.RuleIds),
            GateTaskIds = patch.GateTaskIds is null ? current.GateTaskIds : NormalizeLinks(patch.GateTaskIds),
            ClosedAt = status == "closed" ? current.ClosedAt ?? now : null,
        };

    public string RenderMarkdown(IReadOnlyList<Postmortem>? items = null)
    {
        IReadOnlyList<Postmortem> list = items ?? List();
        var builder = new StringBuilder();
        builder.AppendLine("# Fleet post-mortems");
        builder.AppendLine();
        builder.AppendLine("> Generated from `.fleet/postmortems.json`. Record post-mortems through the fleet tools, not this file.");
        builder.AppendLine();

        if (list.Count == 0)
        {
            builder.AppendLine("_No post-mortems recorded._");
            return builder.ToString();
        }

        foreach (IGrouping<string, Postmortem> group in list.GroupBy(item => item.Status == "closed" ? "Closed" : "Open"))
        {
            builder.AppendLine(CultureInfo.InvariantCulture, $"## {group.Key} ({group.Count()})");
            builder.AppendLine();
            foreach (Postmortem? item in group)
            {
                builder.AppendLine(CultureInfo.InvariantCulture, $"### {item.Id} · {item.Title}");
                builder.AppendLine();
                builder.AppendLine(CultureInfo.InvariantCulture, $"- Severity: {item.Severity}");
                builder.AppendLine(CultureInfo.InvariantCulture, $"- Status: {item.Status}");
                builder.AppendLine(CultureInfo.InvariantCulture, $"- Source task: {item.SourceTask ?? "—"}");
                builder.AppendLine(CultureInfo.InvariantCulture, $"- Rules: {Join(item.RuleIds)}");
                builder.AppendLine(CultureInfo.InvariantCulture, $"- Gate tasks: {Join(item.GateTaskIds)}");
                builder.AppendLine();
                AppendSection(builder, "Summary", item.Summary);
                AppendSection(builder, "Impact", item.Impact);
                AppendSection(builder, "Root cause", item.RootCause);
                AppendSection(builder, "Detection", item.Detection);
                AppendSection(builder, "Resolution", item.Resolution);
                AppendSection(builder, "Prevention", item.Prevention);
            }
        }

        return builder.ToString();
    }

    private void Save(PostmortemBook book)
    {
        _files.CreateDirectory(Path.GetDirectoryName(_path)!);
        for (var attempt = 0; attempt <= 59; attempt++)
        {
            try
            {
                using Stream lockFile = _files.OpenExclusive(_lockPath);
                var json = JsonSerializer.Serialize(book, FleetJson.Options);
                var temp = _path + ".tmp";
                _files.WriteAllText(temp, json, Encoding.UTF8);
                _files.Move(temp, _path);
                _files.WriteAllText(_markdownPath, RenderMarkdown(book.Postmortems), Encoding.UTF8);
                return;
            }
            catch (IOException) when (attempt < 59)
            {
                _clock.Sleep(TimeSpan.FromMilliseconds(50));
            }
        }
    }

    private static void AppendSection(StringBuilder builder, string title, string text)
    {
        if (text.Length == 0)
        {
            return;
        }
        builder.AppendLine(CultureInfo.InvariantCulture, $"**{title}**");
        builder.AppendLine();
        builder.AppendLine(text);
        builder.AppendLine();
    }

    private static string Join(IReadOnlyList<string> values) => values.Count == 0 ? "—" : string.Join(", ", values);

    private static string Require(string value, string name)
    {
        var text = value.Trim();
        if (text.Length == 0)
        {
            throw new FleetException($"{name} is required", "validation");
        }
        return text;
    }

    private static string Trim(string value) => value.Trim();

    private static string Allowed(string value, string[] allowed, string name)
    {
        var text = value.Trim().ToLowerInvariant();
        if (!allowed.Contains(text, StringComparer.Ordinal))
        {
            throw new FleetException($"invalid {name}: {value}; expected {string.Join(", ", allowed)}", "validation");
        }
        return text;
    }

    private static string? NormalizeTask(string? value)
    {
        var text = value?.Trim().ToUpperInvariant();
        return string.IsNullOrEmpty(text) ? null : text;
    }

    private static List<string> NormalizeLinks(IReadOnlyList<string> values)
    {
        return values
            .Select(value => value.Trim().ToUpperInvariant())
            .Where(value => value.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    private static string NormalizeId(string id)
    {
        var text = id.Trim().ToUpperInvariant();
        if (text.StartsWith("PM-", StringComparison.Ordinal))
        {
            return text;
        }
        return text.All(char.IsDigit) ? NextNumber(int.Parse(text, CultureInfo.InvariantCulture)) : text;
    }

    private static string NextNumber(int number) => $"PM-{number:D4}";

    private static int Number(string id)
    {
        var text = id.StartsWith("PM-", StringComparison.Ordinal) ? id[3..] : id;
        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : 0;
    }
}
