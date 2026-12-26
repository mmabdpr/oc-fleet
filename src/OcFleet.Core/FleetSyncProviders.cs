using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace OcFleet.Core;

public static class KanbanProviders
{
    public static IKanbanProvider Create(
        string root,
        string provider,
        IGit git,
        IProcessRunner processes,
        IClock clock) =>
        provider.Trim().ToLowerInvariant() switch
        {
            "github" => new GithubKanbanProvider(root, processes, clock),
            "gitlab" => new GitlabKanbanProvider(root, git, processes),
            _ => throw new FleetException(
                $"unsupported kanban provider '{provider}'; expected github or gitlab",
                "sync_unsupported"),
        };
}

internal sealed partial class SyncCli(IProcessRunner processes)
{
    [GeneratedRegex(
        @"(?i)\b(?:gh[pousr]_[A-Za-z0-9]{20,}|glpat-[A-Za-z0-9_\-]{20,}|bearer\s+[A-Za-z0-9._\-]{12,})",
        RegexOptions.CultureInvariant)]
    private static partial Regex SecretPattern();

    [GeneratedRegex(
        @"\b(401|403|404)\b",
        RegexOptions.CultureInvariant)]
    private static partial Regex HttpStatusPattern();

    public string Require(string cli)
    {
        var path = processes.Which(cli);
        return path ?? throw new FleetException(
            $"{cli} CLI was not found on PATH; install and authenticate it before enabling board sync",
            "sync_cli_missing");
    }

    public ProcessResult Run(string root, string cli, IReadOnlyList<string> arguments)
    {
        ProcessResult result = processes.Run(Require(cli), arguments, root);
        if (result.TimedOut)
        {
            throw new FleetException($"{cli} command timed out", "sync_cli_failed");
        }

        return result;
    }

    public static string Describe(ProcessResult result)
    {
        var text = string.IsNullOrWhiteSpace(result.StdErr) ? result.StdOut : result.StdErr;
        var redacted = Redact(text).Trim();
        if (redacted.Length == 0)
        {
            return "no output";
        }

        return redacted.Length <= 600 ? redacted : $"{redacted.AsSpan(0, 600)}…";
    }

    public static string Redact(string value) => SecretPattern().Replace(value, "[redacted]");

    public static int StatusOf(string text)
    {
        Match match = HttpStatusPattern().Match(text);
        return match.Success
            ? int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture)
            : 0;
    }

    public static bool LooksLikeAuth(string text) =>
        StatusOf(text) == 401
        || text.Contains("authentication", StringComparison.OrdinalIgnoreCase)
        || text.Contains("unauthorized", StringComparison.OrdinalIgnoreCase)
        || text.Contains("not logged in", StringComparison.OrdinalIgnoreCase)
        || text.Contains("login required", StringComparison.OrdinalIgnoreCase)
        || text.Contains("bad credentials", StringComparison.OrdinalIgnoreCase);

    public static FleetException Failure(string operation, ProcessResult result)
    {
        if (LooksLikeAuth(result.Combined))
        {
            return new FleetException(
                $"{operation} failed: authenticate the CLI or check token permissions ({Describe(result)})",
                "sync_auth");
        }

        return new FleetException($"{operation} failed: {Describe(result)}", "sync_cli_failed");
    }
}

internal static class SyncJson
{
    public static JsonDocument Parse(string json, string operation)
    {
        try
        {
            return JsonDocument.Parse(json);
        }
        catch (JsonException exception)
        {
            throw new FleetException(
                $"{operation} returned invalid JSON: {exception.Message}",
                "sync_cli_failed");
        }
    }

    public static string? String(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (JsonProperty property in element.EnumerateObject())
        {
            if (!string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            return property.Value.ValueKind switch
            {
                JsonValueKind.String => property.Value.GetString(),
                JsonValueKind.Number => property.Value.ToString(),
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                _ => null,
            };
        }

        return null;
    }

    public static int? Int(JsonElement element, string name) =>
        int.TryParse(String(element, name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value
            : null;

    public static IReadOnlyList<string> Labels(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object
            || !element.TryGetProperty("labels", out JsonElement labels)
            || labels.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var result = new List<string>();
        foreach (JsonElement label in labels.EnumerateArray())
        {
            var value = label.ValueKind == JsonValueKind.String
                ? label.GetString()
                : String(label, "name");
            if (!string.IsNullOrWhiteSpace(value))
            {
                result.Add(value.Trim());
            }
        }

        return result;
    }

    public static bool IsClosed(JsonElement element)
    {
        var state = String(element, "state");
        if (string.Equals(state, "closed", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty("closed", out JsonElement closed))
        {
            return closed.ValueKind == JsonValueKind.True;
        }

        return false;
    }

    public static string? FirstNonEmpty(params string?[] values) =>
        Array.Find(values, static value => !string.IsNullOrWhiteSpace(value))?.Trim();
}

public sealed class GithubKanbanProvider : IKanbanProvider
{
    private const string StatusField = "status";

    private readonly string _root;
    private readonly SyncCli _cli;
    private readonly IClock _clock;

    public GithubKanbanProvider(string root, IProcessRunner processes, IClock clock)
        : this(root, new SyncCli(processes), clock)
    {
    }

    internal GithubKanbanProvider(string root, SyncCli cli, IClock clock)
    {
        _root = root;
        _cli = cli;
        _clock = clock;
    }

    public string Name => "github";

    public RemoteBoard Discover(FleetSyncConfig config)
    {
        GhRepo repo = ResolveRepo(config);
        var owner = config.Board.Owner?.Trim();
        if (string.IsNullOrWhiteSpace(owner))
        {
            owner = repo.Owner;
        }

        if (config.Board.Number is { } configured)
        {
            return ProjectBoard(owner, configured, repo);
        }

        (List<GhProject>? projects, var listError) = ListProjects(owner);
        if (projects.Count > 0)
        {
            GhProject? match = FindProject(config.Board.Name?.Trim(), projects);
            if (match is not null)
            {
                return ProjectBoard(owner, match.Value.Number, repo);
            }
        }

        var note = listError
                   ?? (projects.Count > 1
                       ? $"multiple project boards found ({projects.Count}); using repository issues until board.number is set"
                       : "no project board configured; using repository issues");
        return new RemoteBoard
        {
            Provider = Name,
            Exists = true,
            Name = repo.Full,
            Url = repo.Url,
            Owner = owner,
            Repo = repo.Full,
            UsedIssuesFallback = true,
            Error = note,
        };
    }

    private static GhProject? FindProject(string? name, List<GhProject> projects)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return projects
                .Where(_ => projects.Count == 1)
                .Select(project => (GhProject?)project)
                .FirstOrDefault();
        }

        return projects
            .Where(project => string.Equals(project.Name, name, StringComparison.OrdinalIgnoreCase))
            .Select(project => (GhProject?)project)
            .FirstOrDefault();
    }

    public IReadOnlyList<RemoteItem> Snapshot(FleetSyncConfig config, RemoteBoard board)
    {
        if (board.UsedIssuesFallback)
        {
            return SnapshotIssues(config, board);
        }

        if (board.Number is not { } number)
        {
            return SnapshotIssues(config, board);
        }

        return SnapshotProject(config, board, number);
    }

    public RemoteItem Create(FleetSyncConfig config, RemoteBoard board, RemoteDraft draft)
    {
        var repo = board.Repo ?? ResolveRepo(config).Full;
        List<(string Key, string Value)> fields = CreateIssueFields(draft);
        ProcessResult result = _cli.Run(
            _root,
            "gh",
            ["api", $"repos/{repo}/issues", "--method", "POST", .. Fields(fields)]);
        if (result.ExitCode != 0)
        {
            throw SyncCli.Failure("gh issue create", result);
        }

        using JsonDocument document = SyncJson.Parse(result.StdOut, "gh issue create");
        var number = SyncJson.String(document.RootElement, "number") ?? string.Empty;
        var url = SyncJson.String(document.RootElement, "html_url") ?? string.Empty;
        var item = new RemoteItem
        {
            Id = number,
            Number = number,
            Title = draft.Title,
            Body = draft.Body,
            Status = draft.Status,
            Url = url,
            UpdatedAt = FleetTime.Format(_clock.UtcNow),
            Labels = draft.Labels,
        };
        if (board.UsedIssuesFallback || board.Number is null)
        {
            return item;
        }

        return AddCreatedItemToProject(config, board, board.Number!.Value, draft, repo, url, item);
    }

    private static List<(string Key, string Value)> CreateIssueFields(RemoteDraft draft)
    {
        var fields = new List<(string Key, string Value)>
        {
            ("title", draft.Title),
            ("body", draft.Body),
        };
        if (draft.Labels.Count > 0)
        {
            fields.Add(("labels", string.Join(',', draft.Labels)));
        }

        return fields;
    }

    private RemoteItem AddCreatedItemToProject(
        FleetSyncConfig config,
        RemoteBoard board,
        int projectNumber,
        RemoteDraft draft,
        string repo,
        string url,
        RemoteItem item)
    {
        var owner = SyncJson.FirstNonEmpty(board.Owner, config.Board.Owner) ?? repo.Split('/')[0];
        ProcessResult add = _cli.Run(
            _root,
            "gh",
            [
                "project", "item-add",
                projectNumber.ToString(CultureInfo.InvariantCulture),
                "--owner", owner,
                "--url", url,
                "--format", "json",
            ]);
        if (add.ExitCode != 0)
        {
            throw SyncCli.Failure("gh project item-add", add);
        }

        using JsonDocument added = SyncJson.Parse(add.StdOut, "gh project item-add");
        var itemId = SyncJson.String(added.RootElement, "id")
                     ?? throw new FleetException("gh project item-add returned no item id", "sync_cli_failed");
        RemoteItem addedItem = item with { Id = itemId };
        if (!string.IsNullOrWhiteSpace(draft.Status))
        {
            UpdateProjectStatus(config, board, projectNumber, addedItem, draft.Status);
        }

        return addedItem;
    }

    public void Update(FleetSyncConfig config, RemoteBoard board, RemoteItem item, RemoteDraft draft)
    {
        var repo = board.Repo ?? ResolveRepo(config).Full;
        if (int.TryParse(item.Number, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)
            && !string.Equals(item.Title, draft.Title, StringComparison.Ordinal))
        {
            ProcessResult edit = _cli.Run(
                _root,
                "gh",
                [
                    "issue", "edit",
                    number.ToString(CultureInfo.InvariantCulture),
                    "--repo", repo,
                    "--title", draft.Title,
                ]);
            if (edit.ExitCode != 0)
            {
                throw SyncCli.Failure("gh issue edit", edit);
            }
        }

        if (board.UsedIssuesFallback || board.Number is null)
        {
            UpdateIssueStatus(config, repo, item, draft.Status);
            return;
        }

        UpdateProjectStatus(config, board, board.Number.Value, item, draft.Status);
    }

    private RemoteBoard ProjectBoard(string owner, int number, GhRepo repo)
    {
        ProcessResult result = _cli.Run(
            _root,
            "gh",
            [
                "project", "view",
                number.ToString(CultureInfo.InvariantCulture),
                "--owner", owner,
                "--format", "json",
            ]);
        if (result.ExitCode != 0)
        {
            if (SyncCli.LooksLikeAuth(result.Combined))
            {
                throw SyncCli.Failure("gh project view", result);
            }

            return new RemoteBoard
            {
                Provider = Name,
                Exists = false,
                Owner = owner,
                Repo = repo.Full,
                Number = number,
                Error = SyncCli.Describe(result),
            };
        }

        using JsonDocument document = SyncJson.Parse(result.StdOut, "gh project view");
        return new RemoteBoard
        {
            Provider = Name,
            Exists = true,
            Name = SyncJson.String(document.RootElement, "title"),
            Url = SyncJson.String(document.RootElement, "url"),
            Owner = owner,
            Repo = repo.Full,
            Number = SyncJson.Int(document.RootElement, "number") ?? number,
        };
    }

    private (List<GhProject> Projects, string? Error) ListProjects(string owner)
    {
        ProcessResult result = _cli.Run(
            _root,
            "gh",
            ["project", "list", "--owner", owner, "--format", "json", "--limit", "100"]);
        if (result.ExitCode != 0)
        {
            if (SyncCli.LooksLikeAuth(result.Combined))
            {
                throw SyncCli.Failure("gh project list", result);
            }

            return ([], SyncCli.Describe(result));
        }

        using JsonDocument document = SyncJson.Parse(result.StdOut, "gh project list");
        if (!document.RootElement.TryGetProperty("projects", out JsonElement projects)
            || projects.ValueKind != JsonValueKind.Array)
        {
            return ([], null);
        }

        var list = new List<GhProject>();
        foreach (JsonElement project in projects.EnumerateArray())
        {
            var number = SyncJson.Int(project, "number");
            if (number is null)
            {
                continue;
            }

            list.Add(new GhProject(number.Value, SyncJson.String(project, "title") ?? string.Empty));
        }

        return (list, null);
    }

    private List<RemoteItem> SnapshotProject(FleetSyncConfig config, RemoteBoard board, int number)
    {
        var owner = SyncJson.FirstNonEmpty(board.Owner, config.Board.Owner)
                    ?? throw new FleetException("GitHub project owner is required", "sync_board_missing");
        ProcessResult result = _cli.Run(
            _root,
            "gh",
            [
                "project", "item-list",
                number.ToString(CultureInfo.InvariantCulture),
                "--owner", owner,
                "--format", "json",
                "--limit", "1000",
            ]);
        if (result.ExitCode != 0)
        {
            throw SyncCli.Failure("gh project item-list", result);
        }

        using JsonDocument document = SyncJson.Parse(result.StdOut, "gh project item-list");
        if (!document.RootElement.TryGetProperty("items", out JsonElement items)
            || items.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var list = new List<RemoteItem>();
        foreach (JsonElement item in items.EnumerateArray())
        {
            if (MapProjectItem(item) is { } mapped)
            {
                list.Add(mapped);
            }
        }

        return list;
    }

    private static RemoteItem? MapProjectItem(JsonElement item)
    {
        JsonElement content = ProjectItemContent(item);
        var title = FirstString(content, item, "title");
        var id = FirstString(item, content, "id");
        if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        var type = FirstString(content, item, "type") ?? "Issue";
        return new RemoteItem
        {
            Id = id,
            Number = FirstString(content, item, "number"),
            Title = title,
            Body = SyncJson.String(content, "body") ?? string.Empty,
            Status = SyncJson.String(item, StatusField) ?? string.Empty,
            Url = FirstString(content, item, "url") ?? string.Empty,
            UpdatedAt = FirstString(content, item, "updatedAt"),
            IsPullRequest = string.Equals(type, "PullRequest", StringComparison.OrdinalIgnoreCase),
            IsClosed = SyncJson.IsClosed(content) || SyncJson.IsClosed(item),
            Labels = SyncJson.Labels(content),
        };
    }

    private static JsonElement ProjectItemContent(JsonElement item) =>
        item.TryGetProperty("content", out JsonElement value)
        && value.ValueKind == JsonValueKind.Object
            ? value
            : item;

    private static string? FirstString(JsonElement primary, JsonElement fallback, string name) =>
        SyncJson.String(primary, name) ?? SyncJson.String(fallback, name);

    private List<RemoteItem> SnapshotIssues(FleetSyncConfig config, RemoteBoard board)
    {
        var repo = board.Repo ?? ResolveRepo(config).Full;
        ProcessResult result = _cli.Run(
            _root,
            "gh",
            [
                "issue", "list",
                "--repo", repo,
                "--state", "open",
                "--limit", "200",
                "--json", "number,title,body,url,updatedAt,labels,isPullRequest,state",
            ]);
        if (result.ExitCode != 0)
        {
            throw SyncCli.Failure("gh issue list", result);
        }

        using JsonDocument document = SyncJson.Parse(result.StdOut, "gh issue list");
        if (document.RootElement.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var list = new List<RemoteItem>();
        foreach (JsonElement issue in document.RootElement.EnumerateArray())
        {
            if (MapIssue(config, issue) is { } mapped)
            {
                list.Add(mapped);
            }
        }

        return list;
    }

    private static RemoteItem? MapIssue(FleetSyncConfig config, JsonElement issue)
    {
        if (string.Equals(SyncJson.String(issue, "isPullRequest"), "true", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var number = SyncJson.String(issue, "number");
        var title = SyncJson.String(issue, "title");
        if (string.IsNullOrWhiteSpace(number) || string.IsNullOrWhiteSpace(title))
        {
            return null;
        }

        IReadOnlyList<string> labels = SyncJson.Labels(issue);
        return new RemoteItem
        {
            Id = number,
            Number = number,
            Title = title,
            Body = SyncJson.String(issue, "body") ?? string.Empty,
            Status = SyncMapping.ColumnFromLabels(config, labels) ?? SyncMapping.DefaultColumn(config),
            Url = SyncJson.String(issue, "url") ?? string.Empty,
            UpdatedAt = SyncJson.String(issue, "updatedAt"),
            IsClosed = SyncJson.IsClosed(issue),
            Labels = labels,
        };
    }

    private void UpdateIssueStatus(
        FleetSyncConfig config,
        string repo,
        RemoteItem item,
        string? status)
    {
        if (string.IsNullOrWhiteSpace(status)
            || string.Equals(item.Status, status, StringComparison.OrdinalIgnoreCase)
            || !int.TryParse(item.Number, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number))
        {
            return;
        }

        var mapped = config.Mapping.Values
            .Where(static value => !string.IsNullOrWhiteSpace(value))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var arguments = new List<string>
        {
            "issue", "edit",
            number.ToString(CultureInfo.InvariantCulture),
            "--repo", repo,
        };
        var changed = false;
        foreach (var label in item.Labels.Where(label =>
                     mapped.Contains(label) && !string.Equals(label, status, StringComparison.OrdinalIgnoreCase)))
        {
            arguments.Add("--remove-label");
            arguments.Add(label);
            changed = true;
        }

        if (!item.Labels.Any(label => string.Equals(label, status, StringComparison.OrdinalIgnoreCase)))
        {
            arguments.Add("--add-label");
            arguments.Add(status);
            changed = true;
        }

        if (!changed)
        {
            return;
        }

        ProcessResult result = _cli.Run(_root, "gh", arguments);
        if (result.ExitCode != 0)
        {
            throw SyncCli.Failure("gh issue edit labels", result);
        }
    }

    private void UpdateProjectStatus(
        FleetSyncConfig config,
        RemoteBoard board,
        int number,
        RemoteItem item,
        string? status)
    {
        if (string.IsNullOrWhiteSpace(status)
            || string.Equals(item.Status, status, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var owner = SyncJson.FirstNonEmpty(board.Owner, config.Board.Owner)
                    ?? throw new FleetException("GitHub project owner is required", "sync_board_missing");
        var numberText = number.ToString(CultureInfo.InvariantCulture);
        var projectId = ReadProjectId(owner, numberText);
        (var fieldId, var optionId) = ReadStatusFieldOption(owner, numberText, status);
        ProcessResult edit = _cli.Run(
            _root,
            "gh",
            [
                "project", "item-edit",
                "--id", item.Id,
                "--project-id", projectId,
                "--field-id", fieldId,
                "--single-select-option-id", optionId,
            ]);
        if (edit.ExitCode != 0)
        {
            throw SyncCli.Failure("gh project item-edit", edit);
        }
    }

    private string ReadProjectId(string owner, string numberText)
    {
        ProcessResult view = _cli.Run(
            _root,
            "gh",
            ["project", "view", numberText, "--owner", owner, "--format", "json"]);
        if (view.ExitCode != 0)
        {
            throw SyncCli.Failure("gh project view", view);
        }

        string? projectId;
        using (JsonDocument viewDocument = SyncJson.Parse(view.StdOut, "gh project view"))
        {
            projectId = SyncJson.String(viewDocument.RootElement, "id");
        }

        if (string.IsNullOrWhiteSpace(projectId))
        {
            throw new FleetException("gh project view returned no project id", "sync_cli_failed");
        }

        return projectId;
    }

    private (string FieldId, string OptionId) ReadStatusFieldOption(
        string owner,
        string numberText,
        string status)
    {
        ProcessResult fields = _cli.Run(
            _root,
            "gh",
            ["project", "field-list", numberText, "--owner", owner, "--format", "json", "--limit", "100"]);
        if (fields.ExitCode != 0)
        {
            throw SyncCli.Failure("gh project field-list", fields);
        }

        string? fieldId;
        string? optionId;
        using (JsonDocument fieldDocument = SyncJson.Parse(fields.StdOut, "gh project field-list"))
        {
            (string? FieldId, string? OptionId) found = (null, null);
            if (fieldDocument.RootElement.TryGetProperty("fields", out JsonElement fieldList)
                && fieldList.ValueKind == JsonValueKind.Array)
            {
                found = fieldList.EnumerateArray()
                    .Where(field => string.Equals(
                        SyncJson.String(field, "name"),
                        "Status",
                        StringComparison.OrdinalIgnoreCase))
                    .Select(field => (
                        FieldId: SyncJson.String(field, "id"),
                        OptionId: ReadStatusOptionId(field, status)))
                    .FirstOrDefault();
            }

            fieldId = found.FieldId;
            optionId = found.OptionId;
        }

        if (string.IsNullOrWhiteSpace(fieldId) || string.IsNullOrWhiteSpace(optionId))
        {
            throw new FleetException(
                $"GitHub project has no Status field option '{status}'",
                "sync_unsupported");
        }

        return (fieldId, optionId);
    }

    private static string? ReadStatusOptionId(JsonElement field, string status)
    {
        if (!field.TryGetProperty("options", out JsonElement options)
            || options.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        return options.EnumerateArray()
            .Where(option => string.Equals(
                SyncJson.String(option, "name"),
                status,
                StringComparison.OrdinalIgnoreCase))
            .Select(option => SyncJson.String(option, "id"))
            .FirstOrDefault();
    }

    private GhRepo ResolveRepo(FleetSyncConfig config)
    {
        var owner = config.Board.Owner?.Trim();
        var repo = config.Board.Repo?.Trim();
        if (TryConfiguredRepo(owner, repo) is { } configured)
        {
            return configured;
        }

        return ResolveRepoFromCli();
    }

    private static GhRepo? TryConfiguredRepo(string? owner, string? repo)
    {
        if (string.IsNullOrWhiteSpace(repo))
        {
            return null;
        }

        if (repo.Contains('/', StringComparison.Ordinal))
        {
            var parts = repo.Split('/', 2, StringSplitOptions.None);
            if (parts[0].Length > 0 && parts[1].Length > 0)
            {
                var full = $"{parts[0]}/{parts[1]}";
                return new GhRepo(parts[0], parts[1], full, $"https://github.com/{full}");
            }

            return null;
        }

        if (!string.IsNullOrWhiteSpace(owner))
        {
            return new GhRepo(owner, repo, $"{owner}/{repo}", $"https://github.com/{owner}/{repo}");
        }

        return null;
    }

    private GhRepo ResolveRepoFromCli()
    {
        ProcessResult result = _cli.Run(_root, "gh", ["repo", "view", "--json", "nameWithOwner,url"]);
        if (result.ExitCode != 0)
        {
            if (SyncCli.LooksLikeAuth(result.Combined))
            {
                throw SyncCli.Failure("gh repo view", result);
            }

            throw new FleetException(
                $"cannot resolve GitHub repository: {SyncCli.Describe(result)}",
                "sync_board_missing");
        }

        using JsonDocument document = SyncJson.Parse(result.StdOut, "gh repo view");
        var nameWithOwner = SyncJson.String(document.RootElement, "nameWithOwner");
        if (string.IsNullOrWhiteSpace(nameWithOwner)
            || !nameWithOwner.Contains('/', StringComparison.Ordinal))
        {
            throw new FleetException("gh repo view did not return a repository", "sync_board_missing");
        }

        var split = nameWithOwner.Split('/', 2);
        return new GhRepo(
            split[0],
            split[1],
            nameWithOwner,
            SyncJson.String(document.RootElement, "url"));
    }

    private static IEnumerable<string> Fields(IReadOnlyList<(string Key, string Value)> fields)
    {
        foreach ((var key, var value) in fields)
        {
            yield return "-f";
            yield return $"{key}={value}";
        }
    }

    private readonly record struct GhRepo(string Owner, string Name, string Full, string? Url);

    private readonly record struct GhProject(int Number, string Name);
}

public sealed class GitlabKanbanProvider : IKanbanProvider
{
    private readonly string _root;
    private readonly SyncCli _cli;
    private readonly IGit _git;

    public GitlabKanbanProvider(string root, IGit git, IProcessRunner processes)
        : this(root, new SyncCli(processes), git)
    {
    }

    internal GitlabKanbanProvider(string root, SyncCli cli, IGit git)
    {
        _root = root;
        _cli = cli;
        _git = git;
    }

    public string Name => "gitlab";

    public RemoteBoard Discover(FleetSyncConfig config)
    {
        var path = ResolveProjectPath(config);
        var encoded = Encode(path);
        if (GetProject(encoded, path) is not { } project)
        {
            return new RemoteBoard
            {
                Provider = Name,
                Exists = false,
                Owner = config.Board.Owner,
                Repo = path,
                Error = $"GitLab project {path} was not found or is not accessible",
            };
        }

        (List<GlBoard>? boards, var note) = ListBoards(encoded, path);
        if (boards.Count == 0)
        {
            return new RemoteBoard
            {
                Provider = Name,
                Exists = true,
                Name = project.Name,
                Url = project.Url,
                Owner = project.Namespace,
                Repo = path,
                UsedIssuesFallback = true,
                Error = note ?? "no GitLab issue board found; using project issues",
            };
        }

        var name = config.Board.Name?.Trim();
        GlBoard chosen = boards[0];
        if (!string.IsNullOrWhiteSpace(name))
        {
            var index = boards.FindIndex(board =>
                string.Equals(board.Name, name, StringComparison.OrdinalIgnoreCase));
            if (index >= 0)
            {
                chosen = boards[index];
            }
        }
        return new RemoteBoard
        {
            Provider = Name,
            Exists = true,
            Name = chosen.Name,
            Url = project.Url,
            Owner = project.Namespace,
            Repo = path,
            Number = chosen.Id,
        };
    }

    public IReadOnlyList<RemoteItem> Snapshot(FleetSyncConfig config, RemoteBoard board)
    {
        var path = board.Repo ?? ResolveProjectPath(config);
        ApiResult result = Api(
            "GET",
            $"projects/{Encode(path)}/issues?state=opened&per_page=100&order_by=updated_at");
        if (!result.Ok)
        {
            throw Failure("glab api issues", result);
        }

        using JsonDocument document = SyncJson.Parse(result.Body, "glab api issues");
        if (document.RootElement.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var list = new List<RemoteItem>();
        foreach (JsonElement issue in document.RootElement.EnumerateArray())
        {
            var number = SyncJson.String(issue, "iid");
            var title = SyncJson.String(issue, "title");
            if (string.IsNullOrWhiteSpace(number) || string.IsNullOrWhiteSpace(title))
            {
                continue;
            }

            IReadOnlyList<string> labels = SyncJson.Labels(issue);
            list.Add(new RemoteItem
            {
                Id = number,
                Number = number,
                Title = title,
                Body = SyncJson.String(issue, "description") ?? string.Empty,
                Status = SyncMapping.ColumnFromLabels(config, labels) ?? SyncMapping.DefaultColumn(config),
                Url = SyncJson.String(issue, "web_url") ?? string.Empty,
                UpdatedAt = SyncJson.String(issue, "updated_at"),
                IsClosed = SyncJson.IsClosed(issue),
                Labels = labels,
            });
        }

        return list;
    }

    public RemoteItem Create(FleetSyncConfig config, RemoteBoard board, RemoteDraft draft)
    {
        var path = board.Repo ?? ResolveProjectPath(config);
        var fields = new List<(string Key, string Value)>
        {
            ("title", draft.Title),
            ("description", draft.Body),
        };
        if (draft.Labels.Count > 0)
        {
            fields.Add(("labels", string.Join(',', draft.Labels)));
        }

        ApiResult result = Api("POST", $"projects/{Encode(path)}/issues", [.. fields]);
        if (!result.Ok)
        {
            throw Failure("glab api issue create", result);
        }

        using JsonDocument document = SyncJson.Parse(result.Body, "glab api issue create");
        var number = SyncJson.String(document.RootElement, "iid");
        return new RemoteItem
        {
            Id = number ?? draft.Title,
            Number = number,
            Title = draft.Title,
            Body = draft.Body,
            Status = draft.Status,
            Url = SyncJson.String(document.RootElement, "web_url") ?? string.Empty,
            UpdatedAt = SyncJson.String(document.RootElement, "updated_at"),
            Labels = SyncJson.Labels(document.RootElement) is { Count: > 0 } labels
                ? labels
                : draft.Labels,
        };
    }

    public void Update(FleetSyncConfig config, RemoteBoard board, RemoteItem item, RemoteDraft draft)
    {
        var path = board.Repo ?? ResolveProjectPath(config);
        if (string.IsNullOrWhiteSpace(item.Number))
        {
            throw new FleetException("GitLab issue iid is missing", "sync_cli_failed");
        }

        var fields = new List<(string Key, string Value)>();
        if (!string.Equals(item.Title, draft.Title, StringComparison.Ordinal))
        {
            fields.Add(("title", draft.Title));
        }

        List<string> labels = DesiredLabels(config, item, draft.Status);
        if (!labels.SequenceEqual(item.Labels, StringComparer.Ordinal))
        {
            fields.Add(("labels", string.Join(',', labels)));
        }

        if (fields.Count == 0)
        {
            return;
        }

        ApiResult result = Api(
            "PUT",
            $"projects/{Encode(path)}/issues/{item.Number}",
            [.. fields]);
        if (!result.Ok)
        {
            throw Failure("glab api issue update", result);
        }
    }

    private static List<string> DesiredLabels(
        FleetSyncConfig config,
        RemoteItem item,
        string? status)
    {
        var mapped = config.Mapping.Values
            .Where(static value => !string.IsNullOrWhiteSpace(value))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var labels = item.Labels
            .Where(label => !mapped.Contains(label))
            .ToList();
        if (!string.IsNullOrWhiteSpace(status)
            && !labels.Contains(status, StringComparer.OrdinalIgnoreCase))
        {
            labels.Add(status);
        }

        return labels;
    }

    private GlProject? GetProject(string encoded, string path)
    {
        ApiResult result = Api("GET", $"projects/{encoded}");
        if (!result.Ok)
        {
            if (result.Auth)
            {
                throw Failure("glab api project", result);
            }

            if (result.Status is 403 or 404
                || result.Error.Contains("404", StringComparison.Ordinal))
            {
                return null;
            }

            throw Failure("glab api project", result);
        }

        using JsonDocument document = SyncJson.Parse(result.Body, "glab api project");
        return new GlProject(
            SyncJson.String(document.RootElement, "path_with_namespace") ?? path,
            SyncJson.String(document.RootElement, "name") ?? path,
            SyncJson.String(document.RootElement, "web_url"));
    }

    private (List<GlBoard> Boards, string? Note) ListBoards(string encoded, string path)
    {
        ApiResult result = Api("GET", $"projects/{encoded}/boards");
        if (!result.Ok)
        {
            if (result.Auth)
            {
                throw Failure("glab api boards", result);
            }

            return ([], $"GitLab boards unavailable: {result.Error}");
        }

        using JsonDocument document = SyncJson.Parse(result.Body, "glab api boards");
        if (document.RootElement.ValueKind != JsonValueKind.Array)
        {
            return ([], null);
        }

        var boards = new List<GlBoard>();
        foreach (JsonElement board in document.RootElement.EnumerateArray())
        {
            var id = SyncJson.Int(board, "id");
            if (id is not null)
            {
                boards.Add(new GlBoard(id.Value, SyncJson.String(board, "name") ?? path));
            }
        }

        return (boards, null);
    }

    private ApiResult Api(string method, string endpoint, params (string Key, string Value)[] fields)
    {
        var arguments = new List<string> { "api", endpoint };
        if (!string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase))
        {
            arguments.Add("--method");
            arguments.Add(method);
        }

        foreach ((var key, var value) in fields)
        {
            arguments.Add("-f");
            arguments.Add($"{key}={value}");
        }

        ProcessResult result = _cli.Run(_root, "glab", arguments);
        if (result.ExitCode != 0)
        {
            return new ApiResult(
                false,
                SyncCli.StatusOf(result.Combined),
                result.StdOut,
                SyncCli.Describe(result),
                SyncCli.LooksLikeAuth(result.Combined));
        }

        return new ApiResult(true, 200, result.StdOut, string.Empty, false);
    }

    private static FleetException Failure(string operation, ApiResult result)
    {
        if (result.Auth)
        {
            return new FleetException(
                $"{operation} failed: authenticate the CLI or check token permissions ({result.Error})",
                "sync_auth");
        }

        return new FleetException($"{operation} failed: {result.Error}", "sync_cli_failed");
    }

    private string ResolveProjectPath(FleetSyncConfig config)
    {
        var owner = config.Board.Owner?.Trim();
        var repo = config.Board.Repo?.Trim();
        if (!string.IsNullOrWhiteSpace(repo))
        {
            if (repo.Contains('/', StringComparison.Ordinal))
            {
                return repo.Trim('/');
            }

            return string.IsNullOrWhiteSpace(owner) ? repo : $"{owner.Trim('/')}/{repo}";
        }

        if (!string.IsNullOrWhiteSpace(owner) && owner.Contains('/', StringComparison.Ordinal))
        {
            return owner.Trim('/');
        }

        var remote = _git.Out(_root, ["remote", "get-url", "origin"]);
        var parsed = ParseRemotePath(remote);
        return parsed ?? throw new FleetException(
            "cannot determine GitLab project; set board.owner and board.repo",
            "sync_board_missing");
    }

    private static string? ParseRemotePath(string? remote)
    {
        if (string.IsNullOrWhiteSpace(remote))
        {
            return null;
        }

        var value = remote.Trim();
        if (!value.Contains("://", StringComparison.Ordinal))
        {
            var colon = value.LastIndexOf(':', StringComparison.Ordinal);
            if (colon >= 0)
            {
                value = value[(colon + 1)..];
            }
        }
        else if (Uri.TryCreate(value, UriKind.Absolute, out Uri? uri))
        {
            value = uri.AbsolutePath;
        }

        value = value.Trim('/');
        if (value.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
        {
            value = value[..^4];
        }

        return value.Contains('/', StringComparison.Ordinal) ? value : null;
    }

    private static string Encode(string path) => Uri.EscapeDataString(path);

    private readonly record struct GlProject(string Path, string Name, string? Url)
    {
        public string Namespace => Path.Contains('/', StringComparison.Ordinal)
            ? Path[..Path.LastIndexOf('/', StringComparison.Ordinal)]
            : string.Empty;
    }

    private readonly record struct GlBoard(int Id, string Name);

    private readonly record struct ApiResult(bool Ok, int Status, string Body, string Error, bool Auth);
}
