using System.Text.RegularExpressions;

namespace OcFleet.Core;

/// <summary>How the banned-alias check reacts to a finding.</summary>
public enum GlossaryAliasMode
{
    /// <summary>The check never runs.</summary>
    Off,

    /// <summary>Findings are reported and the command proceeds.</summary>
    Warn,

    /// <summary>Findings reject the command before it runs.</summary>
    Fail,
}

/// <summary>Parses the configured check mode; anything unrecognized is <see cref="GlossaryAliasMode.Warn"/>.</summary>
public static class GlossaryAliasModes
{
    public const string ErrorCode = "glossary_banned_alias";

    public static GlossaryAliasMode Parse(string? value) =>
        value?.Trim().ToLowerInvariant() switch
        {
            "off" => GlossaryAliasMode.Off,
            "fail" => GlossaryAliasMode.Fail,
            _ => GlossaryAliasMode.Warn,
        };
}

/// <summary>The lines a change added to one file.</summary>
public sealed record AddedFileLines(string Path, IReadOnlyList<string> Lines);

/// <summary>One banned alias found in added text, with the canonical term to use instead.</summary>
public sealed record GlossaryAliasFinding(string File, string Alias, string Term)
{
    public override string ToString() => $"{File}: {Alias} -> {Term}";
}

/// <summary>
/// Pure scanner: matches the aliases of active, applicable glossary terms in
/// added lines on whole-word boundaries, ignoring case. It performs no I/O.
/// </summary>
public static class GlossaryAliasScanner
{
    public static IReadOnlyList<GlossaryAliasFinding> Scan(
        IReadOnlyList<AddedFileLines> files,
        IReadOnlyList<GlossaryTerm> terms,
        IReadOnlyList<string> touches)
    {
        (string Alias, string Term, Regex Pattern)[] banned = terms
            .Where(term => term.Status == GlossaryStatus.Active && term.AppliesTo(touches))
            .SelectMany(term => term.Aliases
                .Where(alias => !string.IsNullOrWhiteSpace(alias)
                    && !string.Equals(alias.Trim(), term.Term, StringComparison.OrdinalIgnoreCase))
                .Select(alias => (Alias: alias.Trim(), term.Term)))
            .DistinctBy(item => (item.Alias.ToLowerInvariant(), item.Term))
            .Select(item => (item.Alias, item.Term, Pattern: Pattern(item.Alias)))
            .ToArray();

        return
        [
            .. files
                .SelectMany(file => banned
                    .Where(item => file.Lines.Any(line => item.Pattern.IsMatch(line)))
                    .Select(item => new GlossaryAliasFinding(file.Path, item.Alias, item.Term)))
                .Distinct()
                .OrderBy(finding => finding.File, StringComparer.Ordinal)
                .ThenBy(finding => finding.Alias, StringComparer.OrdinalIgnoreCase)
                .ThenBy(finding => finding.Alias, StringComparer.Ordinal)
                .ThenBy(finding => finding.Term, StringComparer.Ordinal),
        ];
    }

    private static Regex Pattern(string alias) =>
        new(
            $@"(?<![\p{{L}}\p{{N}}_]){Regex.Escape(alias)}(?![\p{{L}}\p{{N}}_])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(1));
}

/// <summary>Pure parser for <c>git diff --unified=0</c> output into per-file added lines.</summary>
public static class GitDiffAddedLines
{
    public static IReadOnlyList<AddedFileLines> Parse(string diff)
    {
        var order = new List<string>();
        var added = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        string? current = null;
        var inHunk = false;
        foreach (var line in diff.Split('\n'))
        {
            var text = line.TrimEnd('\r');
            if (text.StartsWith("diff --git ", StringComparison.Ordinal))
            {
                current = null;
                inHunk = false;
            }
            else if (text.StartsWith("@@", StringComparison.Ordinal))
            {
                inHunk = true;
            }
            else if (!inHunk && text.StartsWith("+++ ", StringComparison.Ordinal))
            {
                current = RecordAddedFile(text[4..], order, added);
            }
            else if (inHunk && current is not null && text.StartsWith('+'))
            {
                added[current].Add(text[1..]);
            }
        }

        return [.. order.Select(path => new AddedFileLines(path, added[path]))];
    }

    private static string? RecordAddedFile(
        string header,
        List<string> order,
        Dictionary<string, List<string>> added)
    {
        var path = PathOf(header);
        if (path is not null && added.TryAdd(path, []))
        {
            order.Add(path);
        }

        return path;
    }

    private static string? PathOf(string header)
    {
        var path = header.Trim().Trim('"');
        if (path == "/dev/null")
        {
            return null;
        }

        return path.StartsWith("b/", StringComparison.Ordinal) ? path[2..] : path;
    }
}

/// <summary>Narrow read port over the change a task adds; unowned git stays behind it.</summary>
public interface IGlossaryDiffSource
{
    /// <summary>
    /// Added lines per file for the task head against the base branch, or null
    /// when the diff cannot be read (no branch, git failure, or too large).
    /// </summary>
    IReadOnlyList<AddedFileLines>? AddedLines(string taskId, string? head);
}

/// <summary>Adapter that reads the added lines with <c>git diff --unified=0</c>.</summary>
public sealed class GitGlossaryDiffSource(
    IGit git,
    string root,
    Func<string> resolveBase,
    int maxBytes = GitGlossaryDiffSource.DefaultMaxBytes) : IGlossaryDiffSource
{
    public const int DefaultMaxBytes = 4 * 1024 * 1024;

    public IReadOnlyList<AddedFileLines>? AddedLines(string taskId, string? head)
    {
        var tip = string.IsNullOrWhiteSpace(head) ? FleetBoard.BranchName(taskId) : head;
        GitResult result = git.Run(
            root,
            "-c",
            "core.quotepath=off",
            "diff",
            "--unified=0",
            "--no-color",
            "--no-ext-diff",
            $"{resolveBase()}...{tip}");
        return !result.Ok || result.StdOut.Length > maxBytes ? null : GitDiffAddedLines.Parse(result.StdOut);
    }
}

/// <summary>Narrow read port for the check mode, the task scope, and the glossary terms.</summary>
public interface IGlossaryAliasSource
{
    GlossaryAliasMode Mode();

    IReadOnlyList<string> Touches(string taskId);

    IReadOnlyList<GlossaryTerm> Terms();
}

/// <summary>Reads the mode from the live board config, touches from the task, and terms from the glossary file.</summary>
public sealed class FleetBoardGlossaryAliasSource(FleetBoard board, FleetGlossary glossary) : IGlossaryAliasSource
{
    public GlossaryAliasMode Mode() => GlossaryAliasModes.Parse(board.Config.GlossaryAliasCheck);

    public IReadOnlyList<string> Touches(string taskId) => board.GetTask(taskId).Touches;

    public IReadOnlyList<GlossaryTerm> Terms() => glossary.Load().Terms;
}

/// <summary>Write port that surfaces findings and skipped scans without persisting anything.</summary>
public interface IGlossaryAliasWarnings
{
    void Report(string taskId, string command, IReadOnlyList<GlossaryAliasFinding> findings);

    void Skipped(string taskId, string command);
}

/// <summary>Renders warnings as single lines handed to an injected sink.</summary>
public sealed class GlossaryAliasWarningLines(Action<string> writeLine) : IGlossaryAliasWarnings
{
    public void Report(string taskId, string command, IReadOnlyList<GlossaryAliasFinding> findings) =>
        writeLine($"warning: {Describe(taskId, command, findings)}");

    public void Skipped(string taskId, string command) =>
        writeLine($"warning: glossary alias check skipped for task {taskId} at {command}: the diff could not be read");

    internal static string Describe(string taskId, string command, IReadOnlyList<GlossaryAliasFinding> findings) =>
        $"task {taskId} adds banned glossary aliases at {command}; use the canonical term: "
        + string.Join("; ", findings.Select(finding => finding.ToString()));
}

/// <summary>Port the write-side decorators call before a gated command runs.</summary>
public interface IGlossaryAliasGate
{
    void Check(string taskId, string command, string? head);
}

/// <summary>
/// Scans the task diff for banned aliases. Fail mode rejects with a stable code;
/// warn mode reports and lets the command proceed; off never reads the diff.
/// </summary>
public sealed class GlossaryAliasGate(
    IGlossaryAliasSource source,
    IGlossaryDiffSource diffs,
    IGlossaryAliasWarnings warnings) : IGlossaryAliasGate
{
    public void Check(string taskId, string command, string? head)
    {
        GlossaryAliasMode mode = source.Mode();
        if (mode == GlossaryAliasMode.Off)
        {
            return;
        }

        IReadOnlyList<AddedFileLines>? added = diffs.AddedLines(taskId, head);
        if (added is null)
        {
            warnings.Skipped(taskId, command);
            return;
        }

        IReadOnlyList<GlossaryAliasFinding> findings = GlossaryAliasScanner.Scan(added, source.Terms(), source.Touches(taskId));
        if (findings.Count == 0)
        {
            return;
        }

        if (mode == GlossaryAliasMode.Fail)
        {
            throw new FleetException(
                GlossaryAliasWarningLines.Describe(taskId, command, findings),
                GlossaryAliasModes.ErrorCode);
        }

        warnings.Report(taskId, command, findings);
    }
}

/// <summary>Write-port decorator: Submit is checked before the inner write; every other command passes through.</summary>
public sealed class GlossaryAliasBoardWritePort(IBoardWritePort inner, IGlossaryAliasGate gate) : IBoardWritePort
{
    public FleetTask AddTask(AddTaskRequest request) => inner.AddTask(request);

    public FleetTask UpdateTask(string taskId, UpdateTaskRequest request) => inner.UpdateTask(taskId, request);

    public FleetTask Refine(string taskId, bool ready, string actor, UpdateTaskRequest changes) =>
        inner.Refine(taskId, ready, actor, changes);

    public FleetTask? ClaimNext(string owner, string? session, int? leaseMinutes) =>
        inner.ClaimNext(owner, session, leaseMinutes);

    public FleetTask Claim(string taskId, string owner, string? session, int? leaseMinutes) =>
        inner.Claim(taskId, owner, session, leaseMinutes);

    public FleetTask Submit(
        string taskId,
        string summary,
        string? head,
        string evidence,
        IReadOnlyList<string> tests)
    {
        gate.Check(taskId, "submit", head);
        return inner.Submit(taskId, summary, head, evidence, tests);
    }

    public FleetTask Finish(string taskId, string summary, string? degradedReview, bool force) =>
        inner.Finish(taskId, summary, degradedReview, force);

    public FleetTask Archive(string taskId, string reason, string actor) => inner.Archive(taskId, reason, actor);

    public FleetTask Block(string taskId, string reason, string actor) => inner.Block(taskId, reason, actor);
}

/// <summary>Delivery-port decorator: Deliver is checked before the push; other commands pass through.</summary>
public sealed class GlossaryAliasDeliveryPort(IDeliveryCommandPort inner, IGlossaryAliasGate gate) : IDeliveryCommandPort
{
    public DeliveryRecord Deliver(
        string taskId,
        string actor,
        string? body = null,
        string? baseBranchOverride = null)
    {
        gate.Check(taskId, "deliver", null);
        return inner.Deliver(taskId, actor, body, baseBranchOverride);
    }

    public DeliveryRecord RefreshDelivery(string taskId, string actor) => inner.RefreshDelivery(taskId, actor);

    public DeliveryRecord RecordDeliveryReview(
        string taskId,
        ReviewVerdict verdict,
        string reviewer,
        string summary,
        string actor) =>
        inner.RecordDeliveryReview(taskId, verdict, reviewer, summary, actor);

    public FleetTask MergeDelivery(string taskId, string actor) => inner.MergeDelivery(taskId, actor);
}
