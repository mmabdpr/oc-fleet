using System.Text;
using System.Text.RegularExpressions;

namespace OcFleet.Engine;

/// <summary>
/// Pure validator for the architect reply contract. A decision is recorded on
/// a task only after it passes, so limits and required sections are enforced
/// by the engine instead of by prompt wording.
/// </summary>
internal static partial class ArchitectReplyValidator
{
    /// <summary>Maximum number of lines in one architect decision.</summary>
    internal const int MaxLines = 40;

    /// <summary>Maximum number of characters in one architect decision.</summary>
    internal const int MaxCharacters = 3600;

    /// <summary>
    /// The limit as the agent prompts and docs state it. Prompts must quote
    /// this text exactly; a contract test keeps them in step with the constants.
    /// </summary>
    internal static readonly string LimitText = $"at most {MaxLines} lines and {MaxCharacters} characters";

    /// <summary>Prefix of the checkpoint note that records a decision.</summary>
    internal const string DecidedPrefix = "ARCHITECT DECIDED";

    /// <summary>
    /// Marker the first line must carry when a decision was shortened by hand
    /// and is therefore allowed to exceed the limits.
    /// </summary>
    internal const string TrimmedMarker = "(TRIMMED BY ORCHESTRATOR";

    private const string DecisionPrefix = "DECISION:";

    private static readonly string[] Tokens =
        ["DESIGN", "NO_DESIGN_NEEDED", "SPLIT", "NEEDS_DECISION"];

    /// <summary>Extensionless TOUCHES entries that are real files or prose, not directories.</summary>
    private static readonly string[] ExtensionlessEntries =
        ["Makefile", "Dockerfile", "LICENSE", "README", "none", "n/a"];

    /// <summary>A lowercase file extension; "OcFleet.Core" is a directory name, "a.cs" a file.</summary>
    [GeneratedRegex(@"\.[a-z0-9]{1,8}$", RegexOptions.CultureInvariant)]
    private static partial Regex FileExtension();

    [GeneratedRegex("^[A-Z][A-Z_/-]*:", RegexOptions.CultureInvariant)]
    private static partial Regex SectionHeader();

    [GeneratedRegex(@"(?<![A-Za-z0-9_])<[^<>\n]+>", RegexOptions.CultureInvariant)]
    private static partial Regex Placeholder();

    [GeneratedRegex(@"\S \| \S", RegexOptions.CultureInvariant)]
    private static partial Regex ChoiceList();

    /// <summary>Reports whether a checkpoint note records an architect decision.</summary>
    internal static bool IsDecision(string note) =>
        note.StartsWith(DecidedPrefix, StringComparison.Ordinal);

    /// <summary>
    /// Validates a checkpoint note that records an architect decision: a
    /// header line followed by the decision itself. A header carrying
    /// <see cref="TrimmedMarker"/> flags a decision shortened by hand, which is
    /// exempt from the size limits only. Returns one actionable message per
    /// problem, or an empty list when the decision is valid.
    /// </summary>
    internal static IReadOnlyList<string> Validate(string note)
    {
        var errors = new List<string>();
        var normalized = note.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n');
        var newline = normalized.IndexOf('\n', StringComparison.Ordinal);
        var header = newline < 0 ? normalized : normalized[..newline];
        var decision = newline < 0 ? string.Empty : normalized[(newline + 1)..].TrimEnd();
        var lines = decision.Split('\n');

        if (!header.Contains(TrimmedMarker, StringComparison.Ordinal))
        {
            CheckLimits(decision, lines, errors);
        }

        var token = CheckToken(lines[0].Trim(), errors);
        CheckWhy(lines, token, errors);
        if (token == "DESIGN")
        {
            CheckDesignSections(lines, errors);
        }

        if (token is "DESIGN" or "NO_DESIGN_NEEDED")
        {
            CheckTouches(lines, errors);
        }

        CheckRemnants(lines, errors);
        if (lines[^1].Trim() != "STATUS: DONE")
        {
            errors.Add("the last line must be exactly 'STATUS: DONE'");
        }

        return errors;
    }

    private static void CheckLimits(string decision, string[] lines, List<string> errors)
    {
        if (lines.Length > MaxLines)
        {
            errors.Add(
                $"decision has {lines.Length} lines; the limit is {MaxLines}; remove {lines.Length - MaxLines} line(s)");
        }

        if (decision.Length > MaxCharacters)
        {
            errors.Add(
                $"decision has {decision.Length} characters; the limit is {MaxCharacters}; remove {decision.Length - MaxCharacters} character(s)");
        }
    }

    private static string? CheckToken(string first, List<string> errors)
    {
        var choices = string.Join(", ", Tokens);
        if (!first.StartsWith(DecisionPrefix, StringComparison.Ordinal))
        {
            errors.Add($"the first line must be 'DECISION: <token>' with one token of {choices}");
            return null;
        }

        var value = first[DecisionPrefix.Length..].Trim();
        if (Array.IndexOf(Tokens, value) < 0)
        {
            errors.Add($"DECISION must be exactly one of {choices}; got '{value}'");
            return null;
        }

        return value;
    }

    private static void CheckWhy(string[] lines, string? token, List<string> errors)
    {
        var why = Section(lines, "WHY");
        if (why.Length == 0)
        {
            errors.Add("WHY: is required and must hold one concrete sentence");
        }
        else if (token == "NO_DESIGN_NEEDED"
            && why.TrimEnd('.').Equals("not applicable", StringComparison.OrdinalIgnoreCase))
        {
            errors.Add("WHY: must give the concrete reason no design is needed, not 'not applicable'");
        }
    }

    private static void CheckDesignSections(string[] lines, List<string> errors)
    {
        if (Section(lines, "BOUNDARIES/PORTS").Length == 0)
        {
            errors.Add(
                "a DESIGN decision needs a non-empty BOUNDARIES/PORTS: section (use 'not applicable — <reason>' when there is none)");
        }

        var cqrs = Section(lines, "CQRS");
        foreach (var kind in new[] { "Read", "Write" })
        {
            if (!Regex.IsMatch(
                cqrs,
                $@"(?m)^\s*-?\s*{kind}:[ \t]*\S",
                RegexOptions.CultureInvariant))
            {
                errors.Add(
                    $"a DESIGN decision needs a CQRS: section with a non-empty '{kind}:' line (use 'not applicable — <reason>' when there is none)");
            }
        }
    }

    private static void CheckTouches(string[] lines, List<string> errors)
    {
        var entries = Section(lines, "TOUCHES").Split(
            [',', ';', '\n'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var raw in entries)
        {
            var entry = raw.TrimStart('-', '*', ' ').Trim('`').TrimEnd('.');
            if (IsBareDirectory(entry))
            {
                errors.Add($"TOUCHES entry {BareDirectoryAdvice(entry)}");
            }
        }
    }

    /// <summary>
    /// Returns the entries that name a directory instead of a file, as supplied.
    /// Pure and lexical: it never reads the filesystem, so the same check serves
    /// architect replies and task intake.
    /// </summary>
    internal static IReadOnlyList<string> BareDirectoryTouches(IEnumerable<string> entries) =>
        [.. entries.Select(entry => entry.Trim()).Where(IsBareDirectory)];

    /// <summary>Actionable text naming a bare-directory entry and how to fix it.</summary>
    internal static string BareDirectoryAdvice(string entry) =>
        $"'{entry}' is a bare directory; list the exact files (for example '{entry.TrimEnd('/')}/<file>.cs') so unrelated tasks do not look overlapping";

    private static bool IsBareDirectory(string entry)
    {
        if (entry.Length == 0 || entry.Any(char.IsWhiteSpace) || entry.Contains('*', StringComparison.Ordinal))
        {
            return false;
        }

        if (entry.EndsWith('/'))
        {
            return true;
        }

        var name = entry[(entry.LastIndexOf('/') + 1)..];
        return !FileExtension().IsMatch(name)
            && Array.IndexOf(ExtensionlessEntries, name) < 0
            && Array.IndexOf(ExtensionlessEntries, entry) < 0;
    }

    private static void CheckRemnants(string[] lines, List<string> errors)
    {
        for (var index = 0; index < lines.Length; index++)
        {
            if (Placeholder().IsMatch(lines[index]))
            {
                errors.Add($"line {index + 1} still contains an unresolved <...> placeholder");
            }

            if (ChoiceList().IsMatch(lines[index]))
            {
                errors.Add($"line {index + 1} still contains a pipe-separated choice list; keep one value");
            }
        }
    }

    private static string Section(string[] lines, string name)
    {
        var prefix = name + ":";
        var index = Array.FindIndex(
            lines,
            line => line.StartsWith(prefix, StringComparison.Ordinal));
        if (index < 0)
        {
            return string.Empty;
        }

        var body = new StringBuilder(lines[index][prefix.Length..]);
        for (var next = index + 1; next < lines.Length && !SectionHeader().IsMatch(lines[next]); next++)
        {
            body.Append('\n').Append(lines[next]);
        }

        return body.ToString().Trim();
    }
}
