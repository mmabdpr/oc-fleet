using System.Text.RegularExpressions;

namespace OcFleet.Core;

/// <summary>Narrow read port over the pinned task head and base-to-head diff; unowned git stays behind it.</summary>
public interface IMutationDiffSource
{
    /// <summary>
    /// Resolves the task branch commit and rejects a supplied head that does
    /// not match it, returning null when the branch or commit is unavailable.
    /// </summary>
    string? ResolveHead(string taskId, string? suppliedHead);

    /// <summary>
    /// Added lines with new-side line numbers per file at the pinned head, or
    /// null when the diff cannot be read (git failure or too large).
    /// </summary>
    IReadOnlyList<MutationFileLines>? AddedLines(string taskId, string head);
}

/// <summary>Adapter that resolves the pinned head and reads added lines with <c>git diff --unified=0</c>.</summary>
public sealed class GitMutationDiffSource(
    IGit git,
    string root,
    Func<string> resolveBase,
    int maxBytes = GitMutationDiffSource.DefaultMaxBytes) : IMutationDiffSource
{
    public const int DefaultMaxBytes = 4 * 1024 * 1024;

    public string? ResolveHead(string taskId, string? suppliedHead)
    {
        var result = git.Run(
            root,
            "rev-parse",
            "--verify",
            "--quiet",
            $"refs/heads/{FleetBoard.BranchName(taskId)}^{{commit}}");
        if (!result.Ok)
        {
            return null;
        }

        var resolved = result.StdOut.Trim();
        if (resolved.Length == 0)
        {
            return null;
        }

        return string.IsNullOrWhiteSpace(suppliedHead)
            || string.Equals(suppliedHead.Trim(), resolved, StringComparison.Ordinal)
                ? resolved
                : null;
    }

    public IReadOnlyList<MutationFileLines>? AddedLines(string taskId, string head)
    {
        var result = git.Run(
            root,
            "-c",
            "core.quotepath=off",
            "diff",
            "--unified=0",
            "--no-color",
            "--no-ext-diff",
            $"{resolveBase()}...{head}");
        return !result.Ok || result.StdOut.Length > maxBytes ? null : GitMutationDiffLines.Parse(result.StdOut);
    }
}

/// <summary>Narrow read port that maps one production file to test classes at a pinned commit.</summary>
public interface IMutationTestMap
{
    /// <summary>
    /// Fully qualified test class names (with a trailing dot) for the source
    /// file at the commit, or null when the test tree or a test blob cannot be
    /// read. An empty list means no matching test class exists.
    /// </summary>
    IReadOnlyList<string>? MappedTests(string sha, string file);
}

/// <summary>
/// Pure mapping rule: the source file stem before its first dot maps to
/// <c>StemTests</c>, <c>StemCoverageTests</c>, and <c>StemIntegrationTests</c>
/// classes, qualified by the test file namespace and a trailing dot.
/// </summary>
public static class MutationTestMapRule
{
    private static readonly Regex NamespaceLine = new(
        @"^\s*namespace\s+([A-Za-z_][A-Za-z0-9_.]*)\b",
        RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    private static readonly Regex ClassLine = new(
        @"^\s*(?:(?:public|internal|private|protected|sealed|static|abstract|partial|file)\s+)*class\s+([A-Za-z_][A-Za-z0-9_]*)\b",
        RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    public static IReadOnlyList<string> Match(string sourceFile, string testSource)
    {
        var name = sourceFile[(sourceFile.LastIndexOf('/') + 1)..];
        var stem = name.Split('.')[0];
        var targets = new HashSet<string>(StringComparer.Ordinal)
        {
            stem + "Tests",
            stem + "CoverageTests",
            stem + "IntegrationTests",
        };
        var namespaceName = string.Empty;
        var matches = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in testSource.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            var namespaceMatch = NamespaceLine.Match(line);
            if (namespaceMatch.Success)
            {
                namespaceName = namespaceMatch.Groups[1].Value;
                continue;
            }

            var classMatch = ClassLine.Match(line);
            if (!classMatch.Success)
            {
                continue;
            }

            var className = classMatch.Groups[1].Value;
            if (!targets.Contains(className))
            {
                continue;
            }

            var qualified = namespaceName.Length == 0
                ? $"{className}."
                : $"{namespaceName}.{className}.";
            if (seen.Add(qualified))
            {
                matches.Add(qualified);
            }
        }

        return matches;
    }
}

/// <summary>Adapter that reads the test tree and test files at a pinned commit with <c>git ls-tree</c> and <c>git show</c>.</summary>
public sealed class GitMutationTestMap(IGit git, string root) : IMutationTestMap
{
    private const string TestRoot = "tests/OcFleet.Tests";

    public IReadOnlyList<string>? MappedTests(string sha, string file)
    {
        var tree = git.Run(root, "ls-tree", "-r", "--name-only", sha, "--", TestRoot);
        if (!tree.Ok)
        {
            return null;
        }

        var names = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in tree.StdOut.Split('\n'))
        {
            var path = raw.TrimEnd('\r');
            if (path.Length == 0 || !path.EndsWith(".cs", StringComparison.Ordinal))
            {
                continue;
            }

            var shown = git.Run(root, "show", $"{sha}:{path}");
            if (!shown.Ok)
            {
                return null;
            }

            foreach (var name in MutationTestMapRule.Match(file, shown.StdOut))
            {
                if (seen.Add(name))
                {
                    names.Add(name);
                }
            }
        }

        return names;
    }
}

/// <summary>Narrow port that materializes the pinned head into an isolated fixture copy.</summary>
public interface IMutationFixturePort
{
    IMutationFixture Create(string taskId, string head);
}

/// <summary>One isolated fixture copy that can apply and restore a single mutated line.</summary>
public interface IMutationFixture : IDisposable
{
    string Root { get; }

    void Apply(string file, int lineNumber, string line);

    void Restore();
}

/// <summary>
/// Materializes a detached git worktree at the submitted head through the git
/// and filesystem ports, applies or restores one line, and removes the
/// worktree on dispose.
/// </summary>
public sealed class GitWorktreeMutationFixture(IGit git, IFleetFileSystem files, string repoRoot) : IMutationFixturePort
{
    public const string FailureCode = "mutation_fixture_failed";

    public IMutationFixture Create(string taskId, string head)
    {
        var root = files.NewTemporaryPath("oc-fleet-mutation-", string.Empty);
        var result = git.Run(repoRoot, "worktree", "add", "--detach", root, head);
        if (result.ExitCode != 0)
        {
            Cleanup(root);
            throw new FleetException(
                $"cannot create mutation fixture for {taskId} at {head}: {result.Detail}",
                FailureCode);
        }

        return new WorktreeFixture(git, files, repoRoot, root, Cleanup);
    }

    private void Cleanup(string root)
    {
        if (files.DirectoryExists(root))
        {
            files.DeleteDirectory(root, recursive: true);
        }

        _ = git.Run(repoRoot, "worktree", "prune");
    }

    private sealed class WorktreeFixture : IMutationFixture
    {
        private readonly IGit _git;
        private readonly IFleetFileSystem _files;
        private readonly string _repoRoot;
        private readonly string _root;
        private readonly Action<string> _cleanup;
        private string? _appliedPath;
        private int _appliedLineNumber;
        private string? _originalLine;

        public WorktreeFixture(
            IGit git,
            IFleetFileSystem files,
            string repoRoot,
            string root,
            Action<string> cleanup)
        {
            _git = git;
            _files = files;
            _repoRoot = repoRoot;
            _root = root;
            _cleanup = cleanup;
        }

        public string Root => _root;

        public void Apply(string file, int lineNumber, string line)
        {
            var path = Path.Combine(_root, file.Replace('/', Path.DirectorySeparatorChar));
            var lines = _files.ReadAllText(path).Split('\n');
            if (lineNumber < 1 || lineNumber > lines.Length)
            {
                throw new FleetException(
                    $"mutation line {lineNumber} is out of range for {file}",
                    FailureCode);
            }

            _appliedPath = path;
            _appliedLineNumber = lineNumber;
            _originalLine = lines[lineNumber - 1];
            lines[lineNumber - 1] = line;
            _files.WriteAllText(path, string.Join('\n', lines));
        }

        public void Restore()
        {
            if (_appliedPath is null)
            {
                return;
            }

            var lines = _files.ReadAllText(_appliedPath).Split('\n');
            lines[_appliedLineNumber - 1] = _originalLine!;
            _files.WriteAllText(_appliedPath, string.Join('\n', lines));
            _appliedPath = null;
        }

        public void Dispose()
        {
            var remove = _git.Run(_repoRoot, "worktree", "remove", "--force", _root);
            if (remove.ExitCode != 0)
            {
                _cleanup(_root);
                throw new FleetException(
                    $"cannot remove mutation fixture {_root}: {remove.Detail}",
                    FailureCode);
            }
        }
    }
}

/// <summary>Result of one fixed build or filtered test process run.</summary>
public sealed record MutationProcessResult(int ExitCode, bool TimedOut);

/// <summary>Narrow port over the dotnet build and filtered test process boundary.</summary>
public interface IMutationTestProcess
{
    bool Available();

    MutationProcessResult Build(string root, int timeoutMilliseconds);

    MutationProcessResult Test(string root, string filter, int timeoutMilliseconds);
}

/// <summary>
/// Runs the fixed Release build and filtered test commands through
/// <see cref="IProcessRunner"/> with explicit argument lists and never a shell.
/// </summary>
public sealed class DotnetMutationTestProcess(IProcessRunner processes) : IMutationTestProcess
{
    public const string TestProject = "tests/OcFleet.Tests/OcFleet.Tests.csproj";

    public bool Available() => processes.Which("dotnet") is not null;

    public MutationProcessResult Build(string root, int timeoutMilliseconds) =>
        Run(root, timeoutMilliseconds, "build", TestProject, "-c", "Release");

    public MutationProcessResult Test(string root, string filter, int timeoutMilliseconds) =>
        Run(
            root,
            timeoutMilliseconds,
            "test",
            TestProject,
            "-c",
            "Release",
            "--no-build",
            "--filter",
            filter,
            "--",
            "RunConfiguration.TreatNoTestsAsError=true");

    private MutationProcessResult Run(string root, int timeoutMilliseconds, params string[] arguments)
    {
        var result = processes.Run("dotnet", arguments, root, timeoutMilliseconds);
        return new MutationProcessResult(result.ExitCode, result.TimedOut);
    }
}

/// <summary>Port that receives the completed gate report.</summary>
public interface IMutationGateReporter
{
    void Report(string taskId, MutationGateReport report);
}

/// <summary>Renders one completed gate report as a single line handed to an injected sink.</summary>
public sealed class MutationGateReportLines(Action<string> writeLine) : IMutationGateReporter
{
    public void Report(string taskId, MutationGateReport report) =>
        writeLine(
            $"mutation gate {taskId}: {report.Selected} mutant(s) selected, {report.Killed} killed, "
            + $"{report.Discarded} discarded in {report.ElapsedMilliseconds} ms; files: "
            + (report.Files.Count == 0 ? "none" : string.Join(", ", report.Files)));
}
