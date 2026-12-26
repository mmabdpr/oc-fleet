using OcFleet.Core;
using TaskStatus = OcFleet.Core.TaskStatus;

namespace OcFleet.Tests;

/// <summary>
/// State-based unit tests for the scanner, mode parsing and diff parser;
/// collaboration tests for the gate and decorators with recording fakes;
/// contract tests for the git diff adapter and board-backed source.
/// All fixtures use synthetic terms.
/// </summary>
public sealed class GlossaryAliasCheckTests
{
    private static readonly string[] NoTouches = [];

    [Theory]
    [InlineData(null, GlossaryAliasMode.Warn)]
    [InlineData("", GlossaryAliasMode.Warn)]
    [InlineData("bogus", GlossaryAliasMode.Warn)]
    [InlineData("warn", GlossaryAliasMode.Warn)]
    [InlineData("OFF", GlossaryAliasMode.Off)]
    [InlineData(" fail ", GlossaryAliasMode.Fail)]
    public void ModeParsesWithWarnAsFallback(string? value, GlossaryAliasMode expected)
    {
        GlossaryAliasMode mode = GlossaryAliasModes.Parse(value);

        Assert.Equal(expected, mode);
    }

    [Fact]
    public void ConfigDefaultsToWarnWhenKeyIsMissing()
    {
        var config = FleetConfig.Parse("{}", "config.json", TestFiles.FileSystem);

        Assert.Equal(GlossaryAliasMode.Warn, GlossaryAliasModes.Parse(config.GlossaryAliasCheck));
    }

    [Fact]
    public void ConfigReadsConfiguredMode()
    {
        var config = FleetConfig.Parse("{\"glossary_alias_check\":\"fail\"}", "config.json", TestFiles.FileSystem);

        Assert.Equal(GlossaryAliasMode.Fail, GlossaryAliasModes.Parse(config.GlossaryAliasCheck));
    }

    [Fact]
    public void ScannerReportsAliasWithFileAndCanonicalTerm()
    {
        AddedFileLines[] files = new[] { Added("a.md", "use the widgetizer here") };

        IReadOnlyList<GlossaryAliasFinding> findings = GlossaryAliasScanner.Scan(files, [Term("gadget", "widgetizer")], NoTouches);

        Assert.Equal([new GlossaryAliasFinding("a.md", "widgetizer", "gadget")], findings);
    }

    [Fact]
    public void ScannerPassesCleanDiff()
    {
        AddedFileLines[] files = new[] { Added("a.md", "nothing banned") };

        IReadOnlyList<GlossaryAliasFinding> findings = GlossaryAliasScanner.Scan(files, [Term("gadget", "widgetizer")], NoTouches);

        Assert.Empty(findings);
    }

    [Theory]
    [InlineData("widgetizers are plural")]
    [InlineData("prewidgetizer")]
    [InlineData("widgetizer_name")]
    public void ScannerMatchesWholeWordsOnly(string line)
    {
        IReadOnlyList<GlossaryAliasFinding> findings = GlossaryAliasScanner.Scan([Added("a.md", line)], [Term("gadget", "widgetizer")], NoTouches);

        Assert.Empty(findings);
    }

    [Theory]
    [InlineData("WIDGETIZER")]
    [InlineData("(Widgetizer).")]
    public void ScannerIgnoresCaseAndPunctuation(string line)
    {
        IReadOnlyList<GlossaryAliasFinding> findings = GlossaryAliasScanner.Scan([Added("a.md", line)], [Term("gadget", "widgetizer")], NoTouches);

        Assert.Single(findings);
    }

    [Fact]
    public void ScannerSkipsAliasEqualToItsOwnTerm()
    {
        IReadOnlyList<GlossaryAliasFinding> findings = GlossaryAliasScanner.Scan(
            [Added("a.md", "gadget")],
            [Term("gadget", "Gadget", " ", "widgetizer")],
            NoTouches);

        Assert.Empty(findings);
    }

    [Fact]
    public void ScannerIgnoresArchivedAndOutOfScopeTerms()
    {
        GlossaryTerm archived = Term("gadget", "widgetizer") with { Status = GlossaryStatus.Archived };
        GlossaryTerm scoped = Term("sprocket", "doohickey") with { Scope = ["docs/"] };
        AddedFileLines[] files = new[] { Added("a.md", "widgetizer doohickey") };

        IReadOnlyList<GlossaryAliasFinding> findings = GlossaryAliasScanner.Scan(files, [archived, scoped], ["src/"]);

        Assert.Empty(findings);
    }

    [Fact]
    public void ScannerKeepsInScopeTerms()
    {
        GlossaryTerm scoped = Term("sprocket", "doohickey") with { Scope = ["src/"] };

        IReadOnlyList<GlossaryAliasFinding> findings = GlossaryAliasScanner.Scan([Added("a.md", "doohickey")], [scoped], ["src/"]);

        Assert.Single(findings);
    }

    [Fact]
    public void ScannerOrdersFindingsDeterministicallyAndDeduplicates()
    {
        AddedFileLines[] files = new[]
        {
            Added("b.md", "zeta alpha alpha"),
            Added("a.md", "zeta", "alpha"),
        };
        GlossaryTerm[] terms = new[] { Term("one", "zeta"), Term("two", "alpha", "Alpha") };

        IReadOnlyList<GlossaryAliasFinding> findings = GlossaryAliasScanner.Scan(files, terms, NoTouches);

        Assert.Equal(
            ["a.md: alpha -> two", "a.md: zeta -> one", "b.md: alpha -> two", "b.md: zeta -> one"],
            findings.Select(finding => finding.ToString()));
    }

    [Fact]
    public void ParserReturnsOnlyAddedLinesPerFile()
    {
        const string diff =
            "diff --git a/x.md b/x.md\n--- a/x.md\n+++ b/x.md\n@@ -1,2 +1,2 @@\n-removed alias\n+added line\n"
            + "+++ looks like header\n context\n@@ -9 +9 @@\n+second\n"
            + "diff --git a/gone.md b/gone.md\n--- a/gone.md\n+++ /dev/null\n@@ -1 +0,0 @@\n-all gone\n"
            + "diff --git a/y.md b/y.md\r\n--- a/y.md\r\n+++ \"b/y.md\"\r\n@@ -0,0 +1 @@\r\n+crlf\r\n";

        IReadOnlyList<AddedFileLines> files = GitDiffAddedLines.Parse(diff);

        Assert.Equal(["x.md", "y.md"], files.Select(file => file.Path));
        Assert.Equal(["added line", "++ looks like header", "second"], files[0].Lines);
        Assert.Equal(["crlf"], files[1].Lines);
    }

    [Fact]
    public void ParserKeepsPathWithoutPrefixAndMergesRepeatedHeaders()
    {
        const string diff = "+++ plain.md\n@@ -0,0 +1 @@\n+one\ndiff --git a/plain.md b/plain.md\n+++ plain.md\n@@ -1 +2 @@\n+two\n";

        IReadOnlyList<AddedFileLines> files = GitDiffAddedLines.Parse(diff);

        Assert.Equal(["one", "two"], Assert.Single(files).Lines);
    }

    [Fact]
    public void ParserIgnoresHunkLinesBeforeAnyFileHeader()
    {
        IReadOnlyList<AddedFileLines> files = GitDiffAddedLines.Parse("@@ -0,0 +1 @@\n+orphan\n");

        Assert.Empty(files);
    }

    [Fact]
    public void DiffAdapterRunsUnifiedZeroDiffAgainstBaseAndBranch()
    {
        var git = new FakeGit(new GitResult(0, "+++ b/a.md\n@@ -0,0 +1 @@\n+hello\n", ""));
        var source = new GitGlossaryDiffSource(git, "root", () => "origin/main");

        IReadOnlyList<AddedFileLines>? files = source.AddedLines("T-1", null);

        Assert.Equal(["hello"], Assert.Single(files!).Lines);
        Assert.Equal(
            ["-c", "core.quotepath=off", "diff", "--unified=0", "--no-color", "--no-ext-diff", "origin/main...fleet/T-1"],
            git.Arguments);
    }

    [Fact]
    public void DiffAdapterUsesSubmittedHeadWhenGiven()
    {
        var git = new FakeGit(new GitResult(0, "", ""));
        var source = new GitGlossaryDiffSource(git, "root", () => "main");

        IReadOnlyList<AddedFileLines>? files = source.AddedLines("T-1", "abc123");

        Assert.Empty(files!);
        Assert.Equal("main...abc123", git.Arguments[^1]);
    }

    [Fact]
    public void DiffAdapterReturnsNullWhenGitFails()
    {
        var source = new GitGlossaryDiffSource(new FakeGit(new GitResult(128, "", "bad ref")), "root", () => "main");

        IReadOnlyList<AddedFileLines>? files = source.AddedLines("T-1", null);

        Assert.Null(files);
    }

    [Fact]
    public void DiffAdapterReturnsNullWhenDiffExceedsTheCap()
    {
        var source = new GitGlossaryDiffSource(new FakeGit(new GitResult(0, "0123456789", "")), "root", () => "main", 5);

        IReadOnlyList<AddedFileLines>? files = source.AddedLines("T-1", null);

        Assert.Null(files);
    }

    [Fact]
    public void FailModeRejectsBeforeTheInnerSubmit()
    {
        var inner = new RecordingWritePort();
        var port = new GlossaryAliasBoardWritePort(inner, Gate(GlossaryAliasMode.Fail, out _, out _));

        FleetException error = Assert.Throws<FleetException>(() => port.Submit("T-1", "s", null, "e", []));

        Assert.Equal("glossary_banned_alias", error.Code);
        Assert.Contains("a.md: widgetizer -> gadget", error.Message);
        Assert.Empty(inner.Calls);
    }

    [Fact]
    public void FailModeRejectsBeforeTheInnerDeliver()
    {
        var inner = new RecordingDeliveryPort();
        var port = new GlossaryAliasDeliveryPort(inner, Gate(GlossaryAliasMode.Fail, out _, out _));

        FleetException error = Assert.Throws<FleetException>(() => port.Deliver("T-1", "fleet"));

        Assert.Equal("glossary_banned_alias", error.Code);
        Assert.Empty(inner.Calls);
    }

    [Fact]
    public void WarnModeReportsAndProceedsAtSubmit()
    {
        var inner = new RecordingWritePort();
        var port = new GlossaryAliasBoardWritePort(inner, Gate(GlossaryAliasMode.Warn, out _, out FakeWarnings? warnings));

        _ = port.Submit("T-1", "s", "head", "e", []);

        Assert.Equal(["submit"], inner.Calls);
        Assert.Contains("submit: a.md: widgetizer -> gadget", Assert.Single(warnings.Lines));
    }

    [Fact]
    public void WarnModeReportsAndProceedsAtDeliver()
    {
        var inner = new RecordingDeliveryPort();
        var port = new GlossaryAliasDeliveryPort(inner, Gate(GlossaryAliasMode.Warn, out _, out FakeWarnings? warnings));

        _ = port.Deliver("T-1", "fleet", "body", "main");

        Assert.Equal(["deliver"], inner.Calls);
        Assert.Single(warnings.Lines);
    }

    [Fact]
    public void OffModeNeverReadsTheDiff()
    {
        GlossaryAliasGate gate = Gate(GlossaryAliasMode.Off, out FakeDiffs? diffs, out FakeWarnings? warnings);

        gate.Check("T-1", "submit", null);

        Assert.Equal(0, diffs.Reads);
        Assert.Empty(warnings.Lines);
    }

    [Fact]
    public void UnreadableDiffSkipsTheScanAndSaysSo()
    {
        var diffs = new FakeDiffs(null);
        var warnings = new FakeWarnings();
        var gate = new GlossaryAliasGate(new FakeSource(GlossaryAliasMode.Fail), diffs, warnings);

        Exception exception = Record.Exception(() => gate.Check("T-1", "deliver", null));

        Assert.Null(exception);
        Assert.Contains("skipped for task T-1 at deliver", Assert.Single(warnings.SkippedLines));
    }

    [Theory]
    [InlineData(GlossaryAliasMode.Fail)]
    [InlineData(GlossaryAliasMode.Warn)]
    public void CleanDiffPassesInEveryMode(GlossaryAliasMode mode)
    {
        var warnings = new FakeWarnings();
        var gate = new GlossaryAliasGate(
            new FakeSource(mode),
            new FakeDiffs([Added("a.md", "clean text")]),
            warnings);

        Exception exception = Record.Exception(() => gate.Check("T-1", "submit", null));

        Assert.Null(exception);
        Assert.Empty(warnings.Lines);
    }

    [Fact]
    public void WarningLinesWriteToTheInjectedSink()
    {
        var lines = new List<string>();
        var warnings = new GlossaryAliasWarningLines(lines.Add);

        warnings.Report("T-1", "submit", [new GlossaryAliasFinding("a.md", "x", "y")]);
        warnings.Skipped("T-1", "submit");

        Assert.StartsWith("warning: task T-1 adds banned glossary aliases", lines[0]);
        Assert.StartsWith("warning: glossary alias check skipped", lines[1]);
    }

    [Fact]
    public void DeliveryPortPassesOtherCommandsThrough()
    {
        var inner = new RecordingDeliveryPort();
        var port = new GlossaryAliasDeliveryPort(inner, Gate(GlossaryAliasMode.Fail, out _, out _));

        _ = port.RefreshDelivery("T-1", "a");
        _ = port.RecordDeliveryReview("T-1", ReviewVerdict.Approve, "r", "s", "a");
        _ = port.MergeDelivery("T-1", "a");

        Assert.Equal(["refresh", "review", "merge"], inner.Calls);
    }

    [Fact]
    public void BoardWritePortPassesOtherCommandsThrough()
    {
        var inner = new RecordingWritePort();
        var port = new GlossaryAliasBoardWritePort(inner, Gate(GlossaryAliasMode.Fail, out _, out _));
        var update = new UpdateTaskRequest();

        _ = port.AddTask(new AddTaskRequest { Title = "x" });
        _ = port.UpdateTask("T-1", update);
        _ = port.Refine("T-1", true, "a", update);
        _ = port.ClaimNext("o", null, null);
        _ = port.Claim("T-1", "o", null, null);
        _ = port.Finish("T-1", "s", null, false);
        _ = port.Archive("T-1", "r", "a");
        _ = port.Block("T-1", "r", "a");

        Assert.Equal(
            ["add", "update", "refine", "claimnext", "claim", "finish", "archive", "block"],
            inner.Calls);
    }

    [Fact]
    public void BoardSourceReadsModeTouchesAndTermsFromBoardAndGlossary()
    {
        var root = Path.Combine(Path.GetTempPath(), "oc-fleet-alias-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, ".fleet"));
        try
        {
            new FleetDbContextFactory(root, create: true).EnsureCreated();
            FleetBoard board = TestBoards.Open(root);
            board.BindConfig(new FleetConfig { GlossaryAliasCheck = "fail" });
            FleetTask created = board.AddTask(new AddTaskRequest { Title = "t", Touches = ["src/a.cs"] });
            var glossary = new FleetGlossary(root, TestClocks.Real(), TestFiles.FileSystem);
            _ = glossary.Add("gadget", "A synthetic term.", ["widgetizer"]);
            var source = new FleetBoardGlossaryAliasSource(board, glossary);

            GlossaryAliasMode mode = source.Mode();
            IReadOnlyList<string> touches = source.Touches(created.Id);
            IReadOnlyList<GlossaryTerm> terms = source.Terms();

            Assert.Equal(GlossaryAliasMode.Fail, mode);
            Assert.Equal(["src/a.cs"], touches);
            Assert.Equal("gadget", Assert.Single(terms).Term);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private static GlossaryAliasGate Gate(GlossaryAliasMode mode, out FakeDiffs diffs, out FakeWarnings warnings)
    {
        diffs = new FakeDiffs([Added("a.md", "the widgetizer")]);
        warnings = new FakeWarnings();
        return new GlossaryAliasGate(new FakeSource(mode), diffs, warnings);
    }

    private static AddedFileLines Added(string path, params string[] lines) => new(path, lines);

    private static GlossaryTerm Term(string term, params string[] aliases) => new()
    {
        Term = term,
        Definition = "A synthetic definition.",
        Aliases = aliases,
        CreatedAt = "2026-01-01T00:00:00Z",
        UpdatedAt = "2026-01-01T00:00:00Z",
    };

    private static FleetTask Task() => new()
    {
        Id = "T-1",
        Title = "Task",
        Status = TaskStatus.Doing,
        Priority = 50,
        Size = TaskSize.S,
        Risk = TaskRisk.Standard,
        ReviewCount = 1,
        VerifyRequired = false,
        Iteration = 1,
        Acceptance = "done",
        Touches = [],
        Tags = [],
        CreatedAt = "2026-01-01T00:00:00Z",
        UpdatedAt = "2026-01-01T00:00:00Z",
    };

    private sealed class FakeSource(GlossaryAliasMode mode) : IGlossaryAliasSource
    {
        public GlossaryAliasMode Mode() => mode;

        public IReadOnlyList<string> Touches(string taskId) => [];

        public IReadOnlyList<GlossaryTerm> Terms() => [Term("gadget", "widgetizer")];
    }

    private sealed class FakeDiffs(IReadOnlyList<AddedFileLines>? files) : IGlossaryDiffSource
    {
        public int Reads { get; private set; }

        public IReadOnlyList<AddedFileLines>? AddedLines(string taskId, string? head)
        {
            Reads++;
            return files;
        }
    }

    private sealed class FakeWarnings : IGlossaryAliasWarnings
    {
        public List<string> Lines { get; } = [];

        public List<string> SkippedLines { get; } = [];

        public void Report(string taskId, string command, IReadOnlyList<GlossaryAliasFinding> findings) =>
            Lines.Add($"{command}: {string.Join("; ", findings)}");

        public void Skipped(string taskId, string command) => SkippedLines.Add($"skipped for task {taskId} at {command}");
    }

    private sealed class FakeGit(GitResult result) : IGit
    {
        public string[] Arguments { get; private set; } = [];

        public GitResult Run(string root, params string[] arguments)
        {
            Arguments = arguments;
            return result;
        }

        public string? Out(string root, IReadOnlyList<string> arguments, string? fallback = null) => fallback;

        public bool BranchExists(string root, string branch) => false;

        public bool RefExists(string root, string reference) => false;

        public string? CurrentBranch(string root) => null;

        public bool IsInsideWorkTree(string root) => false;

        public PathListing ListPaths(string root, int sampleLimit = 0, int timeoutMilliseconds = 60_000) => new(0, []);
    }

    private sealed class RecordingWritePort : IBoardWritePort
    {
        public List<string> Calls { get; } = [];

        public FleetTask AddTask(AddTaskRequest request) => Record("add");

        public FleetTask UpdateTask(string taskId, UpdateTaskRequest request) => Record("update");

        public FleetTask Refine(string taskId, bool ready, string actor, UpdateTaskRequest changes) => Record("refine");

        public FleetTask? ClaimNext(string owner, string? session, int? leaseMinutes) => Record("claimnext");

        public FleetTask Claim(string taskId, string owner, string? session, int? leaseMinutes) => Record("claim");

        public FleetTask Submit(string taskId, string summary, string? head, string evidence, IReadOnlyList<string> tests) =>
            Record("submit");

        public FleetTask Finish(string taskId, string summary, string? degradedReview, bool force) => Record("finish");

        public FleetTask Archive(string taskId, string reason, string actor) => Record("archive");

        public FleetTask Block(string taskId, string reason, string actor) => Record("block");

        private FleetTask Record(string call)
        {
            Calls.Add(call);
            return Task();
        }
    }

    private sealed class RecordingDeliveryPort : IDeliveryCommandPort
    {
        public List<string> Calls { get; } = [];

        public DeliveryRecord Deliver(string taskId, string actor, string? body = null, string? baseBranchOverride = null) =>
            Record("deliver");

        public DeliveryRecord RefreshDelivery(string taskId, string actor) => Record("refresh");

        public DeliveryRecord RecordDeliveryReview(
            string taskId,
            ReviewVerdict verdict,
            string reviewer,
            string summary,
            string actor) => Record("review");

        public FleetTask MergeDelivery(string taskId, string actor)
        {
            Calls.Add("merge");
            return Task();
        }

        private DeliveryRecord Record(string call)
        {
            Calls.Add(call);
            return new DeliveryRecord { TaskId = "T-1", Branch = "b" };
        }
    }
}
