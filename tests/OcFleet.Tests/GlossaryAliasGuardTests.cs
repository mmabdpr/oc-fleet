using System.Text.RegularExpressions;

namespace OcFleet.Tests;

/// <summary>
/// State-based unit tests over repository text. The guard reads the
/// "Aliases to avoid" column of the seeded vocabulary in the glossary guide and
/// fails when documentation prose uses one of those aliases. Code spans and
/// fenced blocks are exempt because they hold public names kept for compatibility.
/// </summary>
public sealed partial class GlossaryAliasGuardTests
{
    private const string VocabularyHeader = "| Canonical term | Meaning | Aliases to avoid |";

    // Temporary exemption: this guide still uses two aliases and is being
    // reworded separately. Remove the entries once the file is fixed.
    private static readonly (string Path, string Alias)[] Exemptions =
    [
        ("docs/loop-pause-resume.md", "in-progress"),
        ("docs/loop-pause-resume.md", "background loop"),
    ];

    [Fact]
    public void DocumentationProseUsesNoGlossaryAlias()
    {
        var root = RepositoryRoot();
        var glossaryPath = Path.Combine(root, "docs", "GLOSSARY.md");
        List<string> aliases = ParseAliases(File.ReadAllText(glossaryPath));
        var violations = new List<string>();

        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "docs"), "*.md", SearchOption.AllDirectories))
        {
            if (string.Equals(file, glossaryPath, StringComparison.Ordinal))
            {
                continue;
            }

            var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            foreach ((int Line, string Alias) hit in FindViolations(File.ReadAllText(file), aliases))
            {
                if (Exemptions.Contains((relative, hit.Alias)))
                {
                    continue;
                }

                violations.Add($"{relative}:{hit.Line}:{hit.Alias}");
            }
        }

        Assert.Empty(violations);
    }

    [Fact]
    public void GlossaryVocabularyLoadsTermsAndAliases()
    {
        var text = File.ReadAllText(Path.Combine(RepositoryRoot(), "docs", "GLOSSARY.md"));

        List<string> aliases = ParseAliases(text);

        Assert.Contains("coordinator", aliases);
        Assert.Contains("PR", aliases);
        Assert.True(CountTerms(text) >= 30);
    }

    [Fact]
    public void ParseAliasesSkipsEmptyAliasCells()
    {
        var text = $"{VocabularyHeader}\n| --- | --- | --- |\n| repository | A repo | |\n| board | Store | kanban file, task list |\n\nOther text";

        List<string> aliases = ParseAliases(text);

        Assert.Equal(["kanban file", "task list"], aliases);
    }

    [Fact]
    public void ParseAliasesWithoutVocabularyTableYieldsNothing()
    {
        List<string> aliases = ParseAliases("# Title\n\nNo table here.");

        Assert.Empty(aliases);
    }

    [Fact]
    public void FindViolationsFlagsAliasInProseWithLineNumber()
    {
        List<(int Line, string Alias)> hits = FindViolations("first line\nAsk the Coordinator now.", ["coordinator"]);

        Assert.Equal([(2, "coordinator")], hits);
    }

    [Fact]
    public void FindViolationsIgnoresAliasInsideCodeSpanAndFence()
    {
        const string text = "Use `coordinator` here.\n```\ncoordinator\n```\nclean prose";

        List<(int Line, string Alias)> hits = FindViolations(text, ["coordinator"]);

        Assert.Empty(hits);
    }

    [Fact]
    public void FindViolationsMatchesWholeWordsOnly()
    {
        List<(int Line, string Alias)> hits = FindViolations("The coordinators and a subprogram.", ["coordinator", "PR"]);

        Assert.Empty(hits);
    }

    [Fact]
    public void FindViolationsMatchesShortAliasesCaseSensitively()
    {
        List<(int Line, string Alias)> hits = FindViolations("Open a PR. Then pr stays.", ["PR", "MR"]);

        Assert.Equal([(1, "PR")], hits);
    }

    [Fact]
    public void FindViolationsKeepsLineNumbersAcrossFences()
    {
        const string text = "a\n```\nx\n```\nin-progress work";

        List<(int Line, string Alias)> hits = FindViolations(text, ["in-progress"]);

        Assert.Equal([(5, "in-progress")], hits);
    }

    private static List<string> ParseAliases(string glossary)
    {
        var aliases = new List<string>();
        foreach (var row in VocabularyRows(glossary))
        {
            var cells = row.Split('|');
            if (cells.Length < 5)
            {
                continue;
            }

            aliases.AddRange(cells[3].Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
        }

        return aliases;
    }

    private static int CountTerms(string glossary) => VocabularyRows(glossary).Count();

    private static IEnumerable<string> VocabularyRows(string glossary)
    {
        var lines = glossary.Replace("\r\n", "\n").Split('\n');
        var start = Array.IndexOf(lines, VocabularyHeader);
        if (start < 0)
        {
            yield break;
        }

        for (var i = start + 2; i < lines.Length && lines[i].StartsWith('|'); i++)
        {
            yield return lines[i];
        }
    }

    private static List<(int Line, string Alias)> FindViolations(string markdown, IReadOnlyList<string> aliases)
    {
        var hits = new List<(int, string)>();
        var inFence = false;
        var lineNumber = 0;
        foreach (var line in markdown.Replace("\r\n", "\n").Split('\n'))
        {
            lineNumber++;
            if (line.TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                inFence = !inFence;
                continue;
            }

            if (inFence)
            {
                continue;
            }

            var prose = InlineCode().Replace(line, " ");
            foreach (var alias in aliases)
            {
                RegexOptions options = alias is "PR" or "MR" ? RegexOptions.None : RegexOptions.IgnoreCase;
                if (Regex.IsMatch(prose, $@"(?<![\w-]){Regex.Escape(alias)}(?![\w-])", options))
                {
                    hits.Add((lineNumber, alias));
                }
            }
        }

        return hits;
    }

    [GeneratedRegex("`[^`]*`")]
    private static partial Regex InlineCode();

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "OcFleet.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("could not locate OcFleet.slnx");
    }
}
