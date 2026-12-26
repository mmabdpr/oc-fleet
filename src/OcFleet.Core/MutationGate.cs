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
                inHunk = IsHunkHeader(text, ref newLine);
            }
            else if (!inHunk && text.StartsWith("+++ ", StringComparison.Ordinal))
            {
                current = RecordAddedFile(text[4..], order, added);
            }
            else if (inHunk && current is not null)
            {
                newLine = ConsumeHunkLine(text, added[current], newLine);
            }
        }

        return [.. order.Select(path => new MutationFileLines(path, added[path]))];
    }

    private static bool IsHunkHeader(string text, ref int newLine)
    {
        Match match = HunkHeader.Match(text);
        if (!match.Success)
        {
            return false;
        }

        newLine = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        return true;
    }

    private static string? RecordAddedFile(
        string header,
        List<string> order,
        Dictionary<string, List<MutationLine>> added)
    {
        var path = PathOf(header);
        if (path is not null && added.TryAdd(path, []))
        {
            order.Add(path);
        }

        return path;
    }

    private static int ConsumeHunkLine(string text, List<MutationLine> lines, int newLine)
    {
        if (text.StartsWith('+'))
        {
            lines.Add(new MutationLine(newLine, text[1..]));
            return newLine + 1;
        }

        return text.StartsWith(' ') ? newLine + 1 : newLine;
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
/// and bounds attempts at six per file and eighteen per task. The gate applies
/// its own compiled-mutant caps separately.
/// </summary>
public static class MutationSelector
{
    public const int MaxPerFile = 2;
    public const int MaxPerTask = 6;
    public const int MaxAttemptsPerFile = 6;
    public const int MaxAttemptsPerTask = 18;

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
        foreach (MutationFileLines file in files)
        {
            if (!IsCandidateFile(file.Path))
            {
                continue;
            }

            var attempts = 0;
            var index = 0;
            while (index < file.Lines.Count && attempts < MaxAttemptsPerFile && mutants.Count < MaxAttemptsPerTask)
            {
                MutationLine line = file.Lines[index];
                index++;
                if (!IsApplicableLine(line.Text))
                {
                    continue;
                }

                var room = Math.Min(MaxAttemptsPerFile - attempts, MaxAttemptsPerTask - mutants.Count);
                foreach (MutationMutant? mutant in MutantsForLine(file.Path, line).Take(room))
                {
                    mutants.Add(mutant);
                    attempts++;
                }
            }

            if (attempts > 0)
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

        return !Array.Exists(path.Split('/'), static segment => segment is "obj" or "bin");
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

    private static bool IsStructuralOnly(string trimmed) =>
        trimmed.All(static character => character is '{' or '}' or '(' or ')' or '[' or ']' or ';' or ',');

    private static List<MutationMutant> MutantsForLine(string file, MutationLine line)
    {
        var columns = new int[Operators.Length];
        Array.Fill(columns, -1);
        foreach ((int Rule, int Column) hit in Scan(line.Text))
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

            OperatorRule operation = Operators[rule];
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
            if (TrySkipLiteral(line, ref index, c))
            {
                continue;
            }

            CommentSkip comment = TrySkipComment(line, ref index, c);
            if (comment == CommentSkip.Stop)
            {
                break;
            }

            if (comment == CommentSkip.Skipped)
            {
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
                index = ConsumeWord(line, index, hits);
                continue;
            }

            index++;
        }

        return hits;
    }

    private enum CommentSkip
    {
        None,
        Skipped,
        Stop,
    }

    private static bool TrySkipLiteral(string line, ref int index, char c)
    {
        if (c is '"' or '\'')
        {
            index = SkipLiteral(line, index, c);
            return true;
        }

        if ((c == '@' || c == '$') && index + 1 < line.Length && line[index + 1] == '"')
        {
            index = SkipLiteral(line, index + 1, '"');
            return true;
        }

        return false;
    }

    private static CommentSkip TrySkipComment(string line, ref int index, char c)
    {
        if (c != '/' || index + 1 >= line.Length)
        {
            return CommentSkip.None;
        }

        var next = line[index + 1];
        if (next == '/')
        {
            return CommentSkip.Stop;
        }

        if (next != '*')
        {
            return CommentSkip.None;
        }

        var end = line.IndexOf("*/", index + 2, StringComparison.Ordinal);
        if (end < 0)
        {
            return CommentSkip.Stop;
        }

        index = end + 2;
        return CommentSkip.Skipped;
    }

    private static int ConsumeWord(string line, int index, List<(int Rule, int Column)> hits)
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

        return index;
    }

    private static int ReadOperator(string line, int index, out int rule)
    {
        rule = -1;
        var c = line[index];
        if (index + 1 < line.Length)
        {
            var consumed = TwoCharOperator(c, line[index + 1], out rule);
            if (consumed > 0)
            {
                return consumed;
            }
        }

        if (c == '<' && IsBareAngle(line, index))
        {
            rule = 0;
            return 1;
        }

        if (c == '>' && IsBareAngle(line, index))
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

    private static int TwoCharOperator(char c, char next, out int rule)
    {
        rule = -1;
        if ((c, next) is ('<', '='))
        {
            rule = 1;
            return 2;
        }

        if ((c, next) is ('>', '='))
        {
            rule = 3;
            return 2;
        }

        if ((c, next) is ('=', '='))
        {
            rule = 4;
            return 2;
        }

        if ((c, next) is ('!', '='))
        {
            rule = 5;
            return 2;
        }

        if ((c, next) is ('&', '&'))
        {
            rule = 6;
            return 2;
        }

        if ((c, next) is ('|', '|'))
        {
            rule = 7;
            return 2;
        }

        return (c, next) is ('=', '>') or ('-', '>') or ('<', '<') or ('>', '>') ? 2 : 0;
    }

    private static bool IsBareAngle(string line, int index)
    {
        var before = index == 0 || char.IsWhiteSpace(line[index - 1]);
        var next = index + 1;
        var after = next >= line.Length || char.IsWhiteSpace(line[next]);
        return before && after;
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
    MutationGateReport? Check(string taskId, string? head);
}

/// <summary>
/// Opt-in deterministic mutation gate: resolves one pinned task head, reads
/// added lines and mapped test classes from that commit, selects fixed
/// operators, runs the fixed build and filtered mapped test command on an
/// isolated fixture, and rejects a surviving mutant or any untrustworthy run.
/// </summary>
public sealed class MutationGate(
    IMutationGateSource source,
    IMutationDiffSource diffs,
    IMutationTestMap testMap,
    IMutationFixturePort fixtures,
    IMutationTestProcess processes,
    IMutationGateReporter reporter,
    IClock clock) : IMutationGate
{
    public const int BaselineTimeoutMilliseconds = 180_000;
    public const int MutantTimeoutMilliseconds = 60_000;
    public const int WallClockCapSeconds = 540;
    private const int WallClockCapMilliseconds = WallClockCapSeconds * 1000;

    private enum MutantOutcome
    {
        Killed,
        Discarded,
    }

    public MutationGateReport? Check(string taskId, string? head)
    {
        if (source.Mode() == MutationGateMode.Off)
        {
            return null;
        }

        DateTimeOffset started = clock.UtcNow;
        var headSha = diffs.ResolveHead(taskId, head);
        if (headSha is null)
        {
            throw Unavailable(taskId, "the task branch head could not be resolved");
        }

        IReadOnlyList<MutationFileLines>? added = diffs.AddedLines(taskId, headSha);
        if (added is null)
        {
            throw Unavailable(taskId, "the changed-line diff could not be read");
        }

        MutationSelection selection = MutationSelector.Select(added);
        if (selection.Mutants.Count == 0)
        {
            var empty = new MutationGateReport([], 0, 0, 0, 0);
            reporter.Report(taskId, empty);
            return empty;
        }

        Dictionary<string, (string Filter, IReadOnlyList<string> Tests)> mapped = MapCandidateFiles(taskId, headSha, selection);
        CheckWallClock(taskId, started);
        if (!processes.Available())
        {
            throw Unavailable(taskId, "the dotnet executable is not available");
        }

        IMutationFixture? fixture = null;
        FleetException? failure = null;
        MutationGateReport? report = null;
        try
        {
            fixture = CreateFixture(taskId, headSha);
            var baselineFilters = selection.Files
                .Select(file => mapped[file].Filter)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            RunBaseline(taskId, fixture.Root, baselineFilters, started);
            (var killed, var discarded) = RunMutants(taskId, fixture, selection, mapped, started);
            CheckWallClock(taskId, started);
            if (killed == 0 && discarded > 0)
            {
                throw Unavailable(taskId, "all selected mutants were discarded");
            }

            report = new MutationGateReport(
                selection.Files,
                killed + discarded,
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

    private (int Killed, int Discarded) RunMutants(
        string taskId,
        IMutationFixture fixture,
        MutationSelection selection,
        Dictionary<string, (string Filter, IReadOnlyList<string> Tests)> mapped,
        DateTimeOffset started)
    {
        var killed = 0;
        var discarded = 0;
        var compiledTotal = 0;
        var compiledByFile = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (MutationMutant mutant in selection.Mutants)
        {
            if (compiledTotal >= MutationSelector.MaxPerTask)
            {
                break;
            }

            if (compiledByFile.GetValueOrDefault(mutant.File) >= MutationSelector.MaxPerFile)
            {
                continue;
            }

            CheckWallClock(taskId, started);
            (string Filter, IReadOnlyList<string> Tests) mapping = mapped[mutant.File];
            if (RunMutant(taskId, fixture, mutant, mapping.Filter, mapping.Tests, started) == MutantOutcome.Killed)
            {
                killed++;
                compiledTotal++;
                compiledByFile[mutant.File] = compiledByFile.GetValueOrDefault(mutant.File) + 1;
            }
            else
            {
                discarded++;
            }
        }

        return (killed, discarded);
    }

    private Dictionary<string, (string Filter, IReadOnlyList<string> Tests)> MapCandidateFiles(
        string taskId,
        string head,
        MutationSelection selection)
    {
        var mapped = new Dictionary<string, (string Filter, IReadOnlyList<string> Tests)>(StringComparer.Ordinal);
        foreach (var file in selection.Files)
        {
            IReadOnlyList<string>? tests = testMap.MappedTests(head, file);
            if (tests is null || tests.Count == 0)
            {
                throw Unavailable(taskId, $"the pinned head has no mapped test class for {file}");
            }

            var filter = MutationTestFilter.Build(tests);
            if (filter is null)
            {
                throw Unavailable(taskId, $"the mapped test names for {file} are not safe");
            }

            mapped[file] = (filter, tests);
        }

        return mapped;
    }

    private IMutationFixture CreateFixture(string taskId, string head)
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

    private void RunBaseline(
        string taskId,
        string root,
        IReadOnlyList<string> filters,
        DateTimeOffset started)
    {
        CheckWallClock(taskId, started);
        MutationProcessResult build = processes.Build(root, TimeoutFor(BaselineTimeoutMilliseconds, started));
        if (build.TimedOut)
        {
            throw Unavailable(taskId, "the baseline build timed out");
        }

        if (build.ExitCode != 0)
        {
            throw Unavailable(taskId, "the baseline build failed");
        }

        foreach (var filter in filters)
        {
            CheckWallClock(taskId, started);
            MutationProcessResult test = processes.Test(root, filter, TimeoutFor(BaselineTimeoutMilliseconds, started));
            if (test.TimedOut)
            {
                throw Unavailable(taskId, "the baseline test run timed out");
            }

            if (test.ExitCode != 0)
            {
                throw Unavailable(taskId, "the baseline test run failed");
            }
        }
    }

    private MutantOutcome RunMutant(
        string taskId,
        IMutationFixture fixture,
        MutationMutant mutant,
        string filter,
        IReadOnlyList<string> tests,
        DateTimeOffset started)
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

            CheckWallClock(taskId, started);
            MutationProcessResult build = processes.Build(fixture.Root, TimeoutFor(MutantTimeoutMilliseconds, started));
            if (build.TimedOut)
            {
                throw Unavailable(taskId, $"the mutant build timed out for {mutant.File}");
            }

            if (build.ExitCode != 0)
            {
                return MutantOutcome.Discarded;
            }

            CheckWallClock(taskId, started);
            MutationProcessResult test = processes.Test(fixture.Root, filter, TimeoutFor(MutantTimeoutMilliseconds, started));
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

    private int TimeoutFor(int stepMilliseconds, DateTimeOffset started)
    {
        var remaining = WallClockCapMilliseconds - ElapsedMilliseconds(started);
        return (int)Math.Min(stepMilliseconds, remaining);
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
        _ = gate.Check(taskId, head);
        return inner.Submit(taskId, summary, head, evidence, tests);
    }

    public FleetTask Finish(string taskId, string summary, string? degradedReview, bool force) =>
        inner.Finish(taskId, summary, degradedReview, force);

    public FleetTask Archive(string taskId, string reason, string actor) => inner.Archive(taskId, reason, actor);

    public FleetTask Block(string taskId, string reason, string actor) => inner.Block(taskId, reason, actor);
}
