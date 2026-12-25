using System.Globalization;
using System.Text.RegularExpressions;

namespace OcFleet.Core;

/// <summary>How the opt-in mutation gate reacts to a submit.</summary>
public enum MutationGateMode
{
    /// <summary>The gate never reads the diff or runs a process.</summary>
    Off,

    /// <summary>A surviving mutant or an untrustworthy verdict rejects the submit.</summary>
    Fail,
}

/// <summary>Parses the configured mutation gate mode and defines its error codes.</summary>
public static class MutationGateModes
{
    public const string Survived = "mutation_survived";
    public const string Unavailable = "mutation_gate_unavailable";

    /// <summary>Only <c>fail</c> enables the gate; absent or unrecognized values are off.</summary>
    public static MutationGateMode Parse(string? value) =>
        string.Equals(value?.Trim(), "fail", StringComparison.OrdinalIgnoreCase)
            ? MutationGateMode.Fail
            : MutationGateMode.Off;
}

/// <summary>One added line in a changed file, with its 1-based line number at the new side.</summary>
public sealed record MutationLine(int Number, string Text);

/// <summary>The lines a change added to one file in diff order.</summary>
public sealed record MutationFileLines(string Path, IReadOnlyList<MutationLine> Lines);

/// <summary>Pure parser for <c>git diff --unified=0</c> output that keeps added line numbers.</summary>
public static class GitMutationDiffLines
{
    private static readonly Regex HunkHeader = new(
        @"\A@@ -\d+(?:,\d+)? \+(\d+)(?:,\d+)? @@",
        RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    public static IReadOnlyList<MutationFileLines> Parse(string diff)
    {
        var order = new List<string>();
        var added = new Dictionary<string, List<MutationLine>>(StringComparer.Ordinal);
        string? current = null;
        var inHunk = false;
        var newLine = 0;
        foreach (var raw in diff.Split('\n'))
        {
            var text = raw.TrimEnd('\r');
            if (text.StartsWith("diff --git ", StringComparison.Ordinal))
            {
                current = null;
                inHunk = false;
            }
            else if (text.StartsWith("@@", StringComparison.Ordinal))
            {
                var match = HunkHeader.Match(text);
                inHunk = match.Success;
                if (inHunk)
                {
                    newLine = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
                }
            }
            else if (!inHunk && text.StartsWith("+++ ", StringComparison.Ordinal))
            {
                current = PathOf(text[4..]);
                if (current is not null && added.TryAdd(current, []))
                {
                    order.Add(current);
                }
            }
            else if (inHunk && current is not null)
            {
                if (text.StartsWith('+'))
                {
                    added[current].Add(new MutationLine(newLine, text[1..]));
                    newLine++;
                }
                else if (text.StartsWith(' '))
                {
                    newLine++;
                }
            }
        }

        return [.. order.Select(path => new MutationFileLines(path, added[path]))];
    }

    private static string? PathOf(string header)
    {
        var path = header.Trim().Trim('"');
        return path == "/dev/null" ? null : path.StartsWith("b/", StringComparison.Ordinal) ? path[2..] : path;
    }
}

/// <summary>One deterministic mutant for an added line.</summary>
public sealed record MutationMutant(
    string File,
    int LineNumber,
    string OriginalLine,
    string MutatedLine,
    string Change);

/// <summary>The files sampled and the mutants selected for one task.</summary>
public sealed record MutationSelection(
    IReadOnlyList<string> Files,
    IReadOnlyList<MutationMutant> Mutants);

/// <summary>
/// Deterministic fixed-operator selector over added C# production lines. It
/// walks files and lines in diff order, considers operators in fixed order,
/// and caps selection at two mutants per file and six per task.
/// </summary>
public static class MutationSelector
{
    public const int MaxPerFile = 2;
    public const int MaxPerTask = 6;

    private sealed record OperatorRule(string Token, string Replacement, string Change);

    // Fixed operator order: relational, logical, boolean literals, negation.
    private static readonly OperatorRule[] Operators =
    [
        new("<", "<=", "< to <="),
        new("<=", "<", "<= to <"),
        new(">", ">=", "> to >="),
        new(">=", ">", ">= to >"),
        new("==", "!=", "== to !="),
        new("!=", "==", "!= to =="),
        new("&&", "||", "&& to ||"),
        new("||", "&&", "|| to &&"),
        new("true", "false", "true to false"),
        new("false", "true", "false to true"),
        new("!", string.Empty, "remove !"),
    ];

    public static MutationSelection Select(IReadOnlyList<MutationFileLines> files)
    {
        var mutants = new List<MutationMutant>();
        var sampled = new List<string>();
        foreach (var file in files)
        {
            if (!IsCandidateFile(file.Path))
            {
                continue;
            }

            var count = 0;
            var index = 0;
            while (index < file.Lines.Count && count < MaxPerFile && mutants.Count < MaxPerTask)
            {
                var line = file.Lines[index];
                index++;
                if (!IsApplicableLine(line.Text))
                {
                    continue;
                }

                var room = Math.Min(MaxPerFile - count, MaxPerTask - mutants.Count);
                foreach (var mutant in MutantsForLine(file.Path, line).Take(room))
                {
                    mutants.Add(mutant);
                    count++;
                }
            }

            if (count > 0)
            {
                sampled.Add(file.Path);
            }
        }

        return new MutationSelection(sampled, mutants);
    }

    private static bool IsCandidateFile(string path)
    {
        if (!path.StartsWith("src/", StringComparison.Ordinal) || !path.EndsWith(".cs", StringComparison.Ordinal))
        {
            return false;
        }

        if (path.EndsWith(".g.cs", StringComparison.Ordinal)
            || path.EndsWith(".Designer.cs", StringComparison.Ordinal)
            || path.EndsWith(".generated.cs", StringComparison.Ordinal))
        {
            return false;
        }

        return !path.Split('/').Any(static segment => segment is "obj" or "bin");
    }

    private static bool IsApplicableLine(string line)
    {
        var trimmed = line.Trim();
        if (trimmed.Length == 0)
        {
            return false;
        }

        if (trimmed.StartsWith("//", StringComparison.Ordinal)
            || trimmed.StartsWith("/*", StringComparison.Ordinal)
            || trimmed.StartsWith('*')
            || trimmed.StartsWith('#')
            || trimmed.StartsWith('[')
            || trimmed.StartsWith("namespace ", StringComparison.Ordinal)
            || IsUsingDirective(trimmed))
        {
            return false;
        }

        return !IsStructuralOnly(trimmed);
    }

    private static bool IsUsingDirective(string trimmed) =>
        trimmed.StartsWith("global using ", StringComparison.Ordinal)
        || (trimmed.StartsWith("using ", StringComparison.Ordinal)
            && !trimmed.StartsWith("using var ", StringComparison.Ordinal)
            && !trimmed.StartsWith("using (", StringComparison.Ordinal));

    private static bool IsStructuralOnly(string trimmed)
    {
        foreach (var character in trimmed)
        {
            if (character is not ('{' or '}' or '(' or ')' or '[' or ']' or ';' or ','))
            {
                return false;
            }
        }

        return true;
    }

    private static List<MutationMutant> MutantsForLine(string file, MutationLine line)
    {
        var columns = new int[Operators.Length];
        Array.Fill(columns, -1);
        foreach (var hit in Scan(line.Text))
        {
            if (columns[hit.Rule] < 0)
            {
                columns[hit.Rule] = hit.Column;
            }
        }

        var mutants = new List<MutationMutant>();
        for (var rule = 0; rule < Operators.Length; rule++)
        {
            var column = columns[rule];
            if (column < 0)
            {
                continue;
            }

            var operation = Operators[rule];
            var original = line.Text;
            var mutated = original[..column]
                + operation.Replacement
                + original[(column + operation.Token.Length)..];
            mutants.Add(new MutationMutant(file, line.Number, original, mutated, operation.Change));
        }

        return mutants;
    }

    private static List<(int Rule, int Column)> Scan(string line)
    {
        var hits = new List<(int Rule, int Column)>();
        var index = 0;
        while (index < line.Length)
        {
            var c = line[index];
            if (c is '"' or '\'')
            {
                index = SkipLiteral(line, index, c);
                continue;
            }

            if ((c == '@' || c == '$') && index + 1 < line.Length && line[index + 1] == '"')
            {
                index = SkipLiteral(line, index + 1, '"');
                continue;
            }

            if (c == '/' && index + 1 < line.Length && line[index + 1] == '/')
            {
                break;
            }

            if (c == '/' && index + 1 < line.Length && line[index + 1] == '*')
            {
                var end = line.IndexOf("*/", index + 2, StringComparison.Ordinal);
                if (end < 0)
                {
                    break;
                }

                index = end + 2;
                continue;
            }

            var consumed = ReadOperator(line, index, out var rule);
            if (consumed > 0)
            {
                if (rule >= 0)
                {
                    hits.Add((rule, index));
                }

                index += consumed;
                continue;
            }

            if (char.IsLetter(c) || c == '_')
            {
                var start = index;
                index++;
                while (index < line.Length && (char.IsLetterOrDigit(line[index]) || line[index] == '_'))
                {
                    index++;
                }

                var word = line[start..index];
                if (word == "true")
                {
                    hits.Add((8, start));
                }
                else if (word == "false")
                {
                    hits.Add((9, start));
                }

                continue;
            }

            index++;
        }

        return hits;
    }

    private static int ReadOperator(string line, int index, out int rule)
    {
        rule = -1;
        var c = line[index];
        if (index + 1 < line.Length)
        {
            var next = line[index + 1];
            switch (c, next)
            {
                case ('<', '='):
                    rule = 1;
                    return 2;
                case ('>', '='):
                    rule = 3;
                    return 2;
                case ('=', '='):
                    rule = 4;
                    return 2;
                case ('!', '='):
                    rule = 5;
                    return 2;
                case ('&', '&'):
                    rule = 6;
                    return 2;
                case ('|', '|'):
                    rule = 7;
                    return 2;
                case ('=', '>'):
                case ('-', '>'):
                case ('<', '<'):
                case ('>', '>'):
                    return 2;
            }
        }

        if (c == '<')
        {
            rule = 0;
            return 1;
        }

        if (c == '>')
        {
            rule = 2;
            return 1;
        }

        if (c == '!' && IsPrefixNegation(line, index))
        {
            rule = 10;
            return 1;
        }

        return 0;
    }

    private static bool IsPrefixNegation(string line, int index)
    {
        if (index > 0)
        {
            var previous = line[index - 1];
            if (char.IsLetterOrDigit(previous) || previous is '_' or ')' or ']' or '}' or '"' or '\'')
            {
                return false;
            }
        }

        var next = index + 1;
        while (next < line.Length && char.IsWhiteSpace(line[next]))
        {
            next++;
        }

        if (next >= line.Length)
        {
            return false;
        }

        var c = line[next];
        return char.IsLetter(c) || c is '_' or '(' or '!';
    }

    private static int SkipLiteral(string line, int index, char quote)
    {
        index++;
        while (index < line.Length)
        {
            if (line[index] == '\\')
            {
                index += 2;
                continue;
            }

            if (line[index] == quote)
            {
                return index + 1;
            }

            index++;
        }

        return index;
    }
}

/// <summary>Builds the fixed dotnet test filter from engine-validated mapped test names.</summary>
public static class MutationTestFilter
{
    private static readonly Regex NamePattern = new(
        @"\A[A-Za-z_][A-Za-z0-9_.]{0,255}\z",
        RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    /// <summary>Returns the filter, or null when the mapped test names are empty or unsafe.</summary>
    public static string? Build(IReadOnlyList<string> tests)
    {
        if (tests.Count == 0 || tests.Any(static name => !NamePattern.IsMatch(name)))
        {
            return null;
        }

        return string.Join("|", tests.Select(static name => $"FullyQualifiedName~{name}"));
    }
}

/// <summary>Elapsed time and mutant counts reported for a completed gate run.</summary>
public sealed record MutationGateReport(
    IReadOnlyList<string> Files,
    int Selected,
    int Killed,
    int Discarded,
    long ElapsedMilliseconds);

/// <summary>Narrow read port for the configured gate mode.</summary>
public interface IMutationGateSource
{
    MutationGateMode Mode();
}

/// <summary>Reads the opt-in gate mode from the live board config.</summary>
public sealed class FleetBoardMutationGateSource(FleetBoard board) : IMutationGateSource
{
    public MutationGateMode Mode() => MutationGateModes.Parse(board.Config.MutationGate);
}

/// <summary>Port the write-side decorator calls before Submit runs.</summary>
public interface IMutationGate
{
    /// <summary>Returns the report for a completed run, or null when the gate is off.</summary>
    MutationGateReport? Check(string taskId, string? head, IReadOnlyList<string> tests);
}

/// <summary>
/// Opt-in deterministic mutation gate: reads the added lines, selects fixed
/// operators, runs the fixed build and filtered mapped test command on an
/// isolated fixture, and rejects a surviving mutant or any untrustworthy run.
/// </summary>
public sealed class MutationGate(
    IMutationGateSource source,
    IMutationDiffSource diffs,
    IMutationFixturePort fixtures,
    IMutationTestProcess processes,
    IMutationGateReporter reporter,
    IClock clock) : IMutationGate
{
    public const int BaselineTimeoutMilliseconds = 180_000;
    public const int MutantTimeoutMilliseconds = 60_000;
    public const int WallClockCapSeconds = 600;

    private enum MutantOutcome
    {
        Killed,
        Discarded,
    }

    public MutationGateReport? Check(string taskId, string? head, IReadOnlyList<string> tests)
    {
        if (source.Mode() == MutationGateMode.Off)
        {
            return null;
        }

        var added = diffs.AddedLines(taskId, head);
        if (added is null)
        {
            throw Unavailable(taskId, "the changed-line diff could not be read");
        }

        var selection = MutationSelector.Select(added);
        if (selection.Mutants.Count == 0)
        {
            var empty = new MutationGateReport([], 0, 0, 0, 0);
            reporter.Report(taskId, empty);
            return empty;
        }

        var filter = MutationTestFilter.Build(tests);
        if (filter is null)
        {
            throw Unavailable(taskId, "the submit has no safe mapped test names for the changed files");
        }

        if (!processes.Available())
        {
            throw Unavailable(taskId, "the dotnet executable is not available");
        }

        var started = clock.UtcNow;
        IMutationFixture? fixture = null;
        FleetException? failure = null;
        MutationGateReport? report = null;
        try
        {
            CheckWallClock(taskId, started);
            fixture = CreateFixture(taskId, head);
            RunBaseline(taskId, fixture.Root, filter, started);
            var killed = 0;
            var discarded = 0;
            foreach (var mutant in selection.Mutants)
            {
                CheckWallClock(taskId, started);
                if (RunMutant(taskId, fixture, mutant, filter, tests) == MutantOutcome.Killed)
                {
                    killed++;
                }
                else
                {
                    discarded++;
                }
            }

            CheckWallClock(taskId, started);
            report = new MutationGateReport(
                selection.Files,
                selection.Mutants.Count,
                killed,
                discarded,
                ElapsedMilliseconds(started));
        }
        catch (FleetException exception) when (exception.Code is MutationGateModes.Survived or MutationGateModes.Unavailable)
        {
            failure = exception;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            failure = Unavailable(taskId, $"mutation fixture failed: {exception.Message}");
        }

        if (fixture is not null)
        {
            try
            {
                fixture.Dispose();
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                throw Unavailable(taskId, $"cannot clean up mutation fixture: {exception.Message}");
            }
        }

        if (failure is not null)
        {
            throw failure;
        }

        reporter.Report(taskId, report!);
        return report;
    }

    private IMutationFixture CreateFixture(string taskId, string? head)
    {
        try
        {
            return fixtures.Create(taskId, head);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            throw Unavailable(taskId, $"cannot create mutation fixture: {exception.Message}");
        }
    }

    private void RunBaseline(string taskId, string root, string filter, DateTimeOffset started)
    {
        CheckWallClock(taskId, started);
        var build = processes.Build(root, BaselineTimeoutMilliseconds);
        if (build.TimedOut)
        {
            throw Unavailable(taskId, "the baseline build timed out");
        }

        if (build.ExitCode != 0)
        {
            throw Unavailable(taskId, "the baseline build failed");
        }

        CheckWallClock(taskId, started);
        var test = processes.Test(root, filter, BaselineTimeoutMilliseconds);
        if (test.TimedOut)
        {
            throw Unavailable(taskId, "the baseline test run timed out");
        }

        if (test.ExitCode != 0)
        {
            throw Unavailable(taskId, "the baseline test run failed");
        }
    }

    private MutantOutcome RunMutant(
        string taskId,
        IMutationFixture fixture,
        MutationMutant mutant,
        string filter,
        IReadOnlyList<string> tests)
    {
        try
        {
            try
            {
                fixture.Apply(mutant.File, mutant.LineNumber, mutant.MutatedLine);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                throw Unavailable(taskId, $"cannot apply mutant to {mutant.File}: {exception.Message}");
            }

            var build = processes.Build(fixture.Root, MutantTimeoutMilliseconds);
            if (build.TimedOut)
            {
                throw Unavailable(taskId, $"the mutant build timed out for {mutant.File}");
            }

            if (build.ExitCode != 0)
            {
                return MutantOutcome.Discarded;
            }

            var test = processes.Test(fixture.Root, filter, MutantTimeoutMilliseconds);
            if (test.TimedOut)
            {
                throw Unavailable(taskId, $"the mutant test run timed out for {mutant.File}");
            }

            if (test.ExitCode == 0)
            {
                throw new FleetException(SurvivedMessage(taskId, mutant, tests), MutationGateModes.Survived);
            }

            return MutantOutcome.Killed;
        }
        finally
        {
            fixture.Restore();
        }
    }

    private void CheckWallClock(string taskId, DateTimeOffset started)
    {
        if (clock.UtcNow - started >= TimeSpan.FromSeconds(WallClockCapSeconds))
        {
            throw Unavailable(taskId, $"the mutation gate exceeded its {WallClockCapSeconds} s wall-clock cap");
        }
    }

    private long ElapsedMilliseconds(DateTimeOffset started) =>
        (long)(clock.UtcNow - started).TotalMilliseconds;

    private static string SurvivedMessage(string taskId, MutationMutant mutant, IReadOnlyList<string> tests) =>
        $"task {taskId} has a surviving mutant in {mutant.File} added line {mutant.LineNumber}: {mutant.Change}; "
        + $"mapped tests used: {string.Join(", ", tests)}. Add or strengthen a behavior test that fails on this mutant";

    private static FleetException Unavailable(string taskId, string reason) =>
        new($"task {taskId}: mutation gate unavailable: {reason}", MutationGateModes.Unavailable);
}

/// <summary>
/// Board write-port decorator: Submit is checked before the inner write; every
/// other command passes straight through, so no non-submit write is gated.
/// </summary>
public sealed class MutationBoardWritePort(IBoardWritePort inner, IMutationGate gate) : IBoardWritePort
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
        _ = gate.Check(taskId, head, tests);
        return inner.Submit(taskId, summary, head, evidence, tests);
    }

    public FleetTask Finish(string taskId, string summary, string? degradedReview, bool force) =>
        inner.Finish(taskId, summary, degradedReview, force);

    public FleetTask Archive(string taskId, string reason, string actor) => inner.Archive(taskId, reason, actor);

    public FleetTask Block(string taskId, string reason, string actor) => inner.Block(taskId, reason, actor);
}
