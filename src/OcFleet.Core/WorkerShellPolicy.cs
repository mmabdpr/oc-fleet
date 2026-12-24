using System.Text;
using System.Text.Json;

namespace OcFleet.Core;

/// <summary>One ordered OpenCode permission rule for the shell action.</summary>
public sealed record ShellRule(string Resource, string Effect);

/// <summary>Outcome of reading shell rules from a configuration source.</summary>
/// <param name="Found">False when the source does not exist.</param>
/// <param name="Rules">Shell rules in file order; empty when not found or unreadable.</param>
/// <param name="Error">Parse or read failure; the rules are then unknown.</param>
public sealed record ShellRulesRead(bool Found, IReadOnlyList<ShellRule> Rules, string? Error)
{
    public static ShellRulesRead Missing { get; } = new(false, [], null);
}

/// <summary>Owned port over the unowned OpenCode configuration that decides worker shell access.</summary>
public interface IShellPermissionSource
{
    /// <summary>Shell rules from the global OpenCode config, in order.</summary>
    ShellRulesRead ReadGlobalRules(string configDirectory);

    /// <summary>Shell rules from the installed worker agent definition, in order.</summary>
    ShellRulesRead ReadWorkerRules(string configDirectory);
}

/// <summary>Verdict for one probed command.</summary>
public sealed record ShellProbeResult(string Command, string Effect, string? BlockingRule);

/// <summary>
/// Pure evaluator mirroring OpenCode's ordering: global rules first, agent rules appended, last
/// matching rule wins per extracted subcommand; any deny denies, otherwise any ask asks.
/// </summary>
public static class WorkerShellPolicy
{
    public static IReadOnlyList<string> Probes { get; } =
    [
        "git add -A",
        "git commit -m \"fix: push the retry\"",
        "git add -A && git commit -m x",
        "git -C repo commit -m \"fix: push the retry\"",
    ];

    public static IReadOnlyList<ShellProbeResult> Evaluate(
        IReadOnlyList<ShellRule> globalRules,
        IReadOnlyList<ShellRule> workerRules)
    {
        var rules = globalRules.Concat(workerRules).ToList();
        return [.. Probes.Select(probe => EvaluateCommand(rules, probe))];
    }

    public static ShellProbeResult EvaluateCommand(IReadOnlyList<ShellRule> rules, string command)
    {
        var effect = "allow";
        string? blocking = null;
        foreach (var part in Split(command))
        {
            var (partEffect, rule) = Resolve(rules, part);
            if (Rank(partEffect) > Rank(effect))
            {
                effect = partEffect;
                blocking = rule;
            }
        }

        return new ShellProbeResult(command, effect, blocking);
    }

    /// <summary>OpenCode: with no matching rule the effect is ask.</summary>
    private static (string Effect, string? Rule) Resolve(IReadOnlyList<ShellRule> rules, string command)
    {
        var effect = "ask";
        string? matched = null;
        foreach (var rule in rules)
        {
            if (Matches(rule.Resource, command))
            {
                effect = rule.Effect;
                matched = rule.Resource;
            }
        }

        return (effect, matched);
    }

    private static int Rank(string effect) => effect switch
    {
        "deny" => 2,
        "ask" => 1,
        _ => 0,
    };

    /// <summary>Whole-value wildcard match; a trailing " *" also matches the bare command.</summary>
    public static bool Matches(string pattern, string command)
    {
        if (WildcardMatch(pattern, command))
        {
            return true;
        }

        return pattern.EndsWith(" *", StringComparison.Ordinal) &&
            WildcardMatch(pattern[..^2], command);
    }

    private static bool WildcardMatch(string pattern, string text)
    {
        int p = 0, t = 0, star = -1, mark = 0;
        while (t < text.Length)
        {
            if (p < pattern.Length && pattern[p] == '*')
            {
                star = p++;
                mark = t;
            }
            else if (p < pattern.Length && (pattern[p] == '?' || pattern[p] == text[t]))
            {
                p++;
                t++;
            }
            else if (star >= 0)
            {
                p = star + 1;
                t = ++mark;
            }
            else
            {
                return false;
            }
        }

        while (p < pattern.Length && pattern[p] == '*')
        {
            p++;
        }

        return p == pattern.Length;
    }

    /// <summary>Splits on unquoted &amp;&amp;, ||, ; and | the way a shell scanner extracts subcommands.</summary>
    internal static IReadOnlyList<string> Split(string command)
    {
        var parts = new List<string>();
        var current = new StringBuilder();
        char quote = '\0';
        for (var index = 0; index < command.Length; index++)
        {
            var c = command[index];
            if (quote != '\0')
            {
                quote = c == quote ? '\0' : quote;
                current.Append(c);
            }
            else if (c is '"' or '\'')
            {
                quote = c;
                current.Append(c);
            }
            else if (c is '&' or '|' or ';')
            {
                Flush(parts, current);
            }
            else
            {
                current.Append(c);
            }
        }

        Flush(parts, current);
        return parts;
    }

    private static void Flush(List<string> parts, StringBuilder current)
    {
        var text = current.ToString().Trim();
        current.Clear();
        if (text.Length > 0)
        {
            parts.Add(text);
        }
    }
}

/// <summary>Reads shell rules from the OpenCode config directory through the file port.</summary>
public sealed class FileShellPermissionSource(IFleetFileSystem files) : IShellPermissionSource
{
    private static readonly JsonDocumentOptions JsoncOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static readonly string[] GlobalConfigFileNames = ["opencode.jsonc", "opencode.json"];

    public ShellRulesRead ReadGlobalRules(string configDirectory)
    {
        var path = GlobalConfigFileNames
            .Select(name => Path.Combine(configDirectory, name))
            .FirstOrDefault(files.FileExists);
        return path is null ? ShellRulesRead.Missing : Guard(() => ParseJson(files.ReadAllText(path)));
    }

    public ShellRulesRead ReadWorkerRules(string configDirectory)
    {
        var path = Path.Combine(configDirectory, "agents", "fleet-worker.md");
        return files.FileExists(path) ? Guard(() => ParseFrontmatter(files.ReadAllText(path))) : ShellRulesRead.Missing;
    }

    internal static ShellRulesRead ParseJson(string text)
    {
        using var document = JsonDocument.Parse(text, JsoncOptions);
        var rules = new List<ShellRule>();
        if (document.RootElement.ValueKind == JsonValueKind.Object &&
            document.RootElement.TryGetProperty("permissions", out var list) &&
            list.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in list.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object &&
                    Text(item, "action") == "shell" &&
                    Text(item, "resource") is { } resource &&
                    Text(item, "effect") is { } effect)
                {
                    rules.Add(new ShellRule(resource, effect));
                }
            }
        }

        return new ShellRulesRead(true, rules, null);
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>Line-based reader for the flat <c>permissions</c> list in agent frontmatter.</summary>
    internal static ShellRulesRead ParseFrontmatter(string text)
    {
        var rules = new List<ShellRule>();
        string? action = null, resource = null;
        var inFrontmatter = false;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line == "---")
            {
                if (inFrontmatter)
                {
                    break;
                }

                inFrontmatter = true;
            }
            else if (line.StartsWith("- action:", StringComparison.Ordinal))
            {
                action = Unquote(line["- action:".Length..]);
                resource = null;
            }
            else if (line.StartsWith("resource:", StringComparison.Ordinal))
            {
                resource = Unquote(line["resource:".Length..]);
            }
            else if (line.StartsWith("effect:", StringComparison.Ordinal))
            {
                if (action == "shell" && resource is not null)
                {
                    rules.Add(new ShellRule(resource, Unquote(line["effect:".Length..])));
                }

                action = null;
            }
        }

        return new ShellRulesRead(true, rules, null);
    }

    private static string Unquote(string value) => value.Trim().Trim('"');

    private static ShellRulesRead Guard(Func<ShellRulesRead> read)
    {
        try
        {
            return read();
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            return new ShellRulesRead(true, [], exception.Message);
        }
    }
}
