using System.Text.Json;
using OcFleet.Core;
using TaskStatus = OcFleet.Core.TaskStatus;

namespace OcFleet.Tests;

/// <summary>
/// Collaboration tests for the fail-closed submit gate. The board runs against a
/// real store and a fake git port; recorded test-first events are seeded
/// directly so every evidence shape (missing, unrelated, mismatched, malformed)
/// is exercised without spawning git. Each rejection must leave the task and
/// its events unchanged.
/// </summary>
public sealed class TddSubmitGateTests : IDisposable
{
    private const string Tip = "tip0000";
    private const string RedSha = "red0001";
    private const string OtherRedSha = "red0002";
    private const string RevertSha = "rev0001";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "oc-fleet-tddgate-" + Guid.NewGuid().ToString("N"));

    public TddSubmitGateTests()
    {
        Directory.CreateDirectory(_root);
        GitRunner.Ensure(_root, "init", "-q", "--initial-branch=main");
        GitRunner.Ensure(_root, "config", "user.email", "fleet@example.test");
        GitRunner.Ensure(_root, "config", "user.name", "Fleet Test");
        GitRunner.Ensure(_root, "config", "commit.gpgsign", "false");
        File.WriteAllText(Path.Combine(_root, "README.md"), "gate\n");
        GitRunner.Ensure(_root, "add", "README.md");
        GitRunner.Ensure(_root, "-c", "commit.gpgsign=false", "commit", "-q", "-m", "initial");
        _ = FleetInitializer.Initialize(_root, TestClocks.Real(), new SystemGitProbe(), TestFiles.FileSystem);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // A leftover temporary repository is harmless.
        }
    }

    [Theory]
    [InlineData("no-evidence", "tdd_red_required")]
    [InlineData("red-equal-head", "tdd_red_required")]
    [InlineData("red-unrelated", "tdd_red_required")]
    [InlineData("ancestry-error", "tdd_red_required")]
    [InlineData("red-without-head", "tdd_red_required")]
    [InlineData("malformed-event", "tdd_red_required")]
    [InlineData("green-missing", "tdd_green_required")]
    [InlineData("green-before-red", "tdd_green_required")]
    [InlineData("green-mismatch", "tdd_green_required")]
    [InlineData("green-blank-proof", "tdd_green_required")]
    [InlineData("skip-blank-reason", "tdd_skip_reason_required")]
    [InlineData("skip-malformed", "tdd_skip_reason_required")]
    public void SubmitFailsClosedWithAStableCodeAndLeavesStateUnchanged(string scenario, string code)
    {
        // Arrange
        (GateGit _, FleetBoard? board, FleetTask? task) = Doing(scenario);
        FleetTask before = board.GetTask(task.Id, includeReviews: true);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => board.Submit(task.Id, "done", head: Tip, evidence: "e"));

        // Assert
        Assert.Equal(code, error.Code);
        FleetTask after = board.GetTask(task.Id, includeReviews: true);
        Assert.Equal(TaskStatus.Doing, after.Status);
        Assert.Null(after.HeadSha);
        Assert.Equal(before.Owner, after.Owner);
        Assert.Equal(before.OwnerSession, after.OwnerSession);
        Assert.Equal(before.LeaseUntil, after.LeaseUntil);
        Assert.Equal(before.Events!.Count, after.Events!.Count);
        Assert.DoesNotContain(after.Events!, item => item.Kind == "submitted");
    }

    [Theory]
    [InlineData("command-match")]
    [InlineData("tests-match")]
    [InlineData("skip-reason")]
    [InlineData("skip-after-red")]
    [InlineData("second-red-eligible")]
    public void SubmitPassesWhenARedPrecedingTheHeadPairsWithAGreenOrASkipIsAttested(string scenario)
    {
        // Arrange
        (GateGit _, FleetBoard? board, FleetTask? task) = Doing(scenario);

        // Act
        FleetTask submitted = board.Submit(task.Id, "done", head: Tip, evidence: "e");

        // Assert
        Assert.Equal(TaskStatus.Review, submitted.Status);
        Assert.Equal(Tip, submitted.HeadSha);
        Assert.Contains(board.GetTask(task.Id, includeReviews: true).Events!, item => item.Kind == "submitted");
    }

    // Test kind: collaboration test (fake git port, real board store).
    [Fact]
    public void SubmitAsksGitAboutTheRedAncestryThenTheRevertAncestryAndNothingElse()
    {
        // Arrange
        (GateGit? git, FleetBoard? board, FleetTask? task) = Doing("command-match");
        var worktree = board.WorktreePath(task.Id);
        git.RunCalls.Clear();

        // Act
        _ = board.Submit(task.Id, "done", head: Tip, evidence: "e");

        // Assert
        Assert.Equal(
            [
                $"{worktree}|status --porcelain",
                $"{worktree}|merge-base --is-ancestor {RedSha} {Tip}",
                $"{worktree}|merge-base --is-ancestor {RevertSha} {Tip}",
            ],
            git.RunCalls.Select(call => $"{call.Root}|{string.Join(' ', call.Arguments)}"));
    }

    // Test kind: state-based unit test of the pure gate. One criterion proven
    // by tests recorded across several tdd_map events must merge them all.
    [Fact]
    public void EvaluateMergesOneCriterionMappedAcrossSeveralMapEvents()
    {
        // Arrange
        TddEvidence[] events = new[]
        {
            new TddEvidence("tdd_red", "run tests", ["A.B"], "fails", RedSha),
            new TddEvidence("tdd_green", "run tests", [], string.Empty, Tip),
            new TddEvidence("tdd_map", string.Empty, ["A.B"], "only", null),
            new TddEvidence("tdd_map", string.Empty, ["C.D"], "only", null),
            new TddEvidence("tdd_revert", "run tests", ["C.D"], string.Empty, RevertSha),
        };

        // Act
        var code = TddSubmitGate.Evaluate(events, Tip, static (_, _) => true, ["only"]);

        // Assert
        Assert.Null(code);
    }

    // Test kind: collaboration test (real board, fake git port): a rejected submit
    // reports a stable code and leaves status and events unchanged.
    [Theory]
    [InlineData("map-missing", "tdd_mapping_required", "tdd_map")]
    [InlineData("map-partial", "tdd_mapping_incomplete", "second criterion")]
    [InlineData("revert-missing", "tdd_revert_required", "tdd_revert")]
    [InlineData("revert-unmapped-test", "tdd_revert_required", "tdd_revert")]
    [InlineData("revert-not-ancestor", "tdd_revert_required", "tdd_revert")]
    [InlineData("revert-without-head", "tdd_revert_required", "tdd_revert")]
    [InlineData("revert-without-tests", "tdd_revert_required", "tdd_revert")]
    public void SubmitRejectsMissingMappingOrRevertEvidenceWithAnActionableMessage(string scenario, string code, string named)
    {
        // Arrange
        (GateGit _, FleetBoard? board, FleetTask? task) = Doing(scenario, "first criterion\n- second criterion");
        FleetTask before = board.GetTask(task.Id, includeReviews: true);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => board.Submit(task.Id, "done", head: Tip, evidence: "e"));

        // Assert
        Assert.Equal(code, error.Code);
        Assert.Contains(named, error.Message, StringComparison.Ordinal);
        FleetTask after = board.GetTask(task.Id, includeReviews: true);
        Assert.Equal(TaskStatus.Doing, after.Status);
        Assert.Equal(before.Events!.Count, after.Events!.Count);
    }

    // Test kind: collaboration test (real board, fake git port).
    [Theory]
    [InlineData("full-proof-by-text")]
    [InlineData("full-proof-by-index")]
    [InlineData("revert-at-submitted-head")]
    [InlineData("skip-satisfies-mapping")]
    public void SubmitAcceptsFullMappingAndRevertEvidenceOrASkip(string scenario)
    {
        // Arrange
        (GateGit _, FleetBoard? board, FleetTask? task) = Doing(scenario, "first criterion\n- second criterion");

        // Act
        FleetTask submitted = board.Submit(task.Id, "done", head: Tip, evidence: "e");

        // Assert
        Assert.Equal(TaskStatus.Review, submitted.Status);
    }

    // Test kind: state-based unit test of the pure gate.
    [Fact]
    public void EvaluateSkipsTheMappingChecksWhenThereAreNoAcceptanceCriteria()
    {
        // Arrange
        TddEvidence[] redGreen = new[]
        {
            new TddEvidence("tdd_red", "run tests", ["A.B"], "fails", RedSha),
            new TddEvidence("tdd_green", "run tests", [], string.Empty, Tip),
        };

        // Act
        var code = TddSubmitGate.Evaluate(redGreen, Tip, static (_, _) => true, []);

        // Assert
        Assert.Null(code);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData(null, new string[0])]
    [InlineData("  ", new string[0])]
    [InlineData("one\n- two\r\n* three\n\n\u2022 four", new[] { "one", "two", "three", "four" })]
    public void CriteriaSplitsAcceptanceIntoOneEntryPerLine(string? acceptance, string[] expected)
    {
        // Arrange
        var text = acceptance;

        // Act
        var criteria = TddSubmitGate.Criteria(text);

        // Assert
        Assert.Equal(expected, criteria);
    }

    // Test kind: state-based unit test of the pure gate; fails if the map requirement is dropped.
    [Fact]
    public void EvaluateRequiresMappingAndRevertAfterAMatchedRedAndGreen()
    {
        // Arrange
        TddEvidence[] redGreen = new[]
        {
            new TddEvidence("tdd_red", "run tests", ["A.B"], "fails", RedSha),
            new TddEvidence("tdd_green", "run tests", [], string.Empty, Tip),
        };
        string[] criteria = ["only"];

        // Act
        var code = TddSubmitGate.Evaluate(redGreen, Tip, static (_, _) => true, criteria);

        // Assert
        Assert.Equal(TddSubmitGate.MappingRequired, code);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void FirstUnmappedCriterionIsNullWhenEveryCriterionHasTests()
    {
        // Arrange
        TddEvidence[] events = new[] { new TddEvidence("tdd_map", string.Empty, ["A"], "only", null) };

        // Act
        var missing = TddSubmitGate.FirstUnmappedCriterion(events, ["only"]);

        // Assert
        Assert.Null(missing);
    }

    [Fact]
    public void SwitchOffSubmitsWithoutEvidenceAndNeverQueriesAncestry()
    {
        // Arrange
        var config = FleetConfig.Load(_root, TestFiles.FileSystem);
        config.TddEnabled = false;
        config.Save(_root, TestFiles.FileSystem);
        (GateGit? git, FleetBoard? board, FleetTask? task) = Doing("no-evidence");

        // Act
        FleetTask submitted = board.Submit(task.Id, "done", head: Tip, evidence: "e");

        // Assert
        Assert.Equal(TaskStatus.Review, submitted.Status);
        Assert.DoesNotContain(git.RunCalls, item => item.Arguments[0] == "merge-base");
    }

    [Fact]
    public void DefaultConfigurationGatesSubmitInAFreshWorkspace()
    {
        // Arrange
        FleetBoard board = TestBoards.Open(_root);
        FleetTask task = board.ClaimTask(board.AddTask(new AddTaskRequest { Title = "neutral", Acceptance = "done", Ready = true }).Id);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => board.Submit(task.Id, "done", evidence: "e"));

        // Assert
        Assert.Equal("tdd_red_required", error.Code);
        Assert.Equal(TaskStatus.Doing, board.GetTask(task.Id).Status);
    }

    [Fact]
    public void RealGitAcceptsAnImplementationCommitAfterTheRecordedRed()
    {
        // Arrange
        FleetBoard board = TestBoards.Open(_root);
        FleetTask task = board.ClaimTask(board.AddTask(new AddTaskRequest { Title = "neutral", Acceptance = "done", Ready = true }).Id);
        _ = board.RecordTdd(task.Id, new TddRecordRequest { Kind = TddKind.Red, Command = "run tests", Tests = ["A.B"], Reason = "fails" });
        _ = board.RecordTdd(task.Id, new TddRecordRequest { Kind = TddKind.Map, Tests = ["A.B"], Reason = "done" });
        _ = board.RecordTdd(task.Id, new TddRecordRequest { Kind = TddKind.Revert, Command = "run tests", Tests = ["A.B"] });
        File.WriteAllText(Path.Combine(task.Worktree!, "impl.txt"), "impl\n");
        GitRunner.Ensure(task.Worktree!, "add", "impl.txt");
        GitRunner.Ensure(task.Worktree!, "-c", "commit.gpgsign=false", "commit", "-q", "-m", "implement");
        _ = board.RecordTdd(task.Id, new TddRecordRequest { Kind = TddKind.Green, Command = "run tests" });

        // Act
        FleetTask submitted = board.Submit(task.Id, "done", evidence: "e");

        // Assert
        Assert.Equal(TaskStatus.Review, submitted.Status);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{\"command\":5,\"tests\":\"x\",\"reason\":null,\"head_sha\":7}")]
    [InlineData("{not json")]
    public void ParseTreatsMalformedDataAsEmptyEvidence(string json)
    {
        // Arrange
        const string kind = "tdd_red";

        // Act
        TddEvidence evidence = TddSubmitGate.Parse(kind, json);

        // Assert
        Assert.Equal(new TddEvidence(kind, string.Empty, [], string.Empty, null).Head, evidence.Head);
        Assert.Equal(string.Empty, evidence.Command);
        Assert.Empty(evidence.Tests);
        Assert.Equal(string.Empty, evidence.Reason);
    }

    [Fact]
    public void ParseKeepsOnlyStringTestNames()
    {
        // Arrange
        const string json = "{\"tests\":[\"A\",1,\"B\"]}";

        // Act
        TddEvidence evidence = TddSubmitGate.Parse("tdd_red", json);

        // Assert
        Assert.Equal(["A", "B"], evidence.Tests);
    }

    [Fact]
    public void EvaluateRequiresAGreenWhenOnlyNonGreenEventsFollowAnEligibleRed()
    {
        // Arrange
        TddEvidence[] events = new[]
        {
            new TddEvidence("tdd_red", "run tests", ["A.B"], "fails", RedSha),
            new TddEvidence("tdd_red", "run tests", ["A.B"], "fails", OtherRedSha),
        };

        // Act
        var code = TddSubmitGate.Evaluate(events, Tip, static (_, _) => true);

        // Assert
        Assert.Equal(TddSubmitGate.GreenRequired, code);
    }

    [Fact]
    public void MessageNamesTheTaskForEveryCode()
    {
        // Arrange
        var codes = new[] { TddSubmitGate.RedRequired, TddSubmitGate.GreenRequired, TddSubmitGate.SkipReasonRequired };

        // Act
        var messages = codes.Select(code => TddSubmitGate.Message("T-1", code)).ToArray();

        // Assert
        Assert.All(messages, message => Assert.StartsWith("T-1 ", message, StringComparison.Ordinal));
        Assert.Equal(3, messages.Distinct().Count());
    }

    private (GateGit Git, FleetBoard Board, FleetTask Task) Doing(string scenario, string acceptance = "done")
    {
        var git = new GateGit(Tip);
        FleetBoard board = TestBoards.Open(_root, git);
        FleetTask added = board.AddTask(new AddTaskRequest { Title = "gate", Acceptance = acceptance, Ready = true });
        var worktree = board.WorktreePath(added.Id);
        Directory.CreateDirectory(worktree);
        using (FleetDbContext database = new FleetDbContextFactory(_root).Create())
        {
            TaskEntity entity = database.Tasks.Single(item => item.Id == added.Id);
            entity.Status = TaskStatus.Doing;
            entity.Worktree = worktree;
            entity.Owner = "worker";
            entity.OwnerSession = "session";
            entity.LeaseUntil = "2026-12-31T00:00:00Z";
            List<(string Kind, string Json)> seeds = Seed(scenario, git, TddSubmitGate.Criteria(acceptance));
            for (var index = 0; index < seeds.Count; index++)
            {
                database.Events.Add(new EventEntity
                {
                    TaskId = added.Id,
                    At = FleetTime.Format(DateTimeOffset.UtcNow),
                    Kind = seeds[index].Kind,
                    Actor = "worker",
                    DataJson = seeds[index].Json,
                });
            }

            database.SaveChanges();
        }

        return (git, board, board.GetTask(added.Id));
    }

    private static List<(string Kind, string Json)> Seed(string scenario, GateGit git, string[] criteria)
    {
        git.Ancestors[RedSha] = 0;
        git.Ancestors[RevertSha] = 0;
        git.Ancestors[OtherRedSha] = 0;
        (string Kind, string Json) red = Record("tdd_red", "run tests", ["A.B"], "fails", RedSha);
        (string Kind, string Json) green = Record("tdd_green", "run tests", [], string.Empty, Tip);
        var maps = criteria.Select(item => Record("tdd_map", string.Empty, ["A.B"], item, null)).ToList();
        (string Kind, string Json) revert = Record("tdd_revert", "run tests", ["A.B"], string.Empty, RevertSha);
        List<(string Kind, string Json)>? seeded =
            SeedEarly(scenario, git, red, green)
            ?? SeedMiddle(scenario, red, green, maps, revert)
            ?? SeedMapping(scenario, git, red, green, maps, revert)
            ?? SeedRevert(scenario, git, red, green, maps, revert);
        return seeded ?? throw new ArgumentOutOfRangeException(nameof(scenario), scenario, "unknown scenario");
    }

    private static List<(string Kind, string Json)>? SeedEarly(
        string scenario,
        GateGit git,
        (string Kind, string Json) red,
        (string Kind, string Json) green)
    {
        switch (scenario)
        {
            case "no-evidence":
                return [];
            case "red-equal-head":
                return [Record("tdd_red", "run tests", ["A.B"], "fails", Tip), green];
            case "red-unrelated":
                git.Ancestors[RedSha] = 1;
                return [red, green];
            case "ancestry-error":
                git.Ancestors[RedSha] = 128;
                return [red, green];
            case "red-without-head":
                return [Record("tdd_red", "run tests", ["A.B"], "fails", null), green];
            case "malformed-event":
                return [("tdd_red", "[]"), green];
            case "green-missing":
                return [red];
            default:
                return null;
        }
    }

    private static List<(string Kind, string Json)>? SeedMiddle(
        string scenario,
        (string Kind, string Json) red,
        (string Kind, string Json) green,
        List<(string Kind, string Json)> maps,
        (string Kind, string Json) revert)
    {
        switch (scenario)
        {
            case "green-before-red":
                return [green, red];
            case "green-mismatch":
                return [red, Record("tdd_green", "other command", ["C.D"], string.Empty, Tip)];
            case "green-blank-proof":
                return [Record("tdd_red", " ", [], "fails", RedSha), Record("tdd_green", " ", [" "], string.Empty, Tip)];
            case "skip-blank-reason":
                return [Record("tdd_skip", string.Empty, [], "  ", null)];
            case "skip-malformed":
                return [red, green, ("tdd_skip", "[]")];
            case "command-match":
                return [Record("tdd_red", " run tests ", ["A.B"], "fails", RedSha), Record("tdd_green", "run tests", ["Z"], string.Empty, Tip), .. maps, revert];
            case "tests-match":
                return [Record("tdd_red", "one", ["B", " A", "A"], "fails", RedSha), Record("tdd_green", "two", ["A", "B"], string.Empty, Tip), Record("tdd_map", string.Empty, ["A"], "done", null), Record("tdd_revert", "x", ["A"], string.Empty, RevertSha)];
            default:
                return null;
        }
    }

    private static List<(string Kind, string Json)>? SeedMapping(
        string scenario,
        GateGit git,
        (string Kind, string Json) red,
        (string Kind, string Json) green,
        List<(string Kind, string Json)> maps,
        (string Kind, string Json) revert)
    {
        switch (scenario)
        {
            case "skip-reason":
                return [Record("tdd_skip", string.Empty, [], "docs only", null)];
            case "skip-after-red":
                return [red, Record("tdd_skip", string.Empty, [], "docs only", null)];
            case "second-red-eligible":
                git.Ancestors[RedSha] = 1;
                return [red, Record("tdd_red", "run tests", ["A.B"], "fails", OtherRedSha), green, .. maps, revert];
            case "map-missing":
                return [red, green, revert];
            case "map-partial":
                return [red, green, maps[0], revert];
            case "revert-missing":
                return [red, green, .. maps];
            case "revert-unmapped-test":
                return [red, green, .. maps, Record("tdd_revert", "run tests", ["Z"], string.Empty, RevertSha)];
            default:
                return null;
        }
    }

    private static List<(string Kind, string Json)>? SeedRevert(
        string scenario,
        GateGit git,
        (string Kind, string Json) red,
        (string Kind, string Json) green,
        List<(string Kind, string Json)> maps,
        (string Kind, string Json) revert)
    {
        switch (scenario)
        {
            case "revert-not-ancestor":
                return [red, green, .. maps, Record("tdd_revert", "run tests", ["A.B"], string.Empty, "rev0002")];
            case "revert-without-head":
                return [red, green, .. maps, Record("tdd_revert", "run tests", ["A.B"], string.Empty, null)];
            case "revert-without-tests":
                return [red, green, .. maps, Record("tdd_revert", "run tests", [], string.Empty, RevertSha)];
            case "full-proof-by-text":
                return [red, green, .. maps, revert];
            case "full-proof-by-index":
                return [red, green, Record("tdd_map", string.Empty, ["A.B"], "1", null), Record("tdd_map", string.Empty, ["A.B"], " 2 ", null), revert];
            case "revert-at-submitted-head":
                git.Ancestors[Tip] = 0;
                return [red, green, .. maps, Record("tdd_revert", "run tests", ["A.B"], string.Empty, Tip)];
            case "skip-satisfies-mapping":
                return [red, green, Record("tdd_skip", string.Empty, [], "docs only", null)];
            default:
                return null;
        }
    }

    private static (string Kind, string Json) Record(
        string kind,
        string command,
        string[] tests,
        string reason,
        string? head) =>
        (kind, JsonSerializer.Serialize(new { command, tests, reason, head_sha = head }));

    private sealed class GateGit(string head) : IGit
    {
        public Dictionary<string, int> Ancestors { get; } = [];

        public List<(string Root, string[] Arguments)> RunCalls { get; } = [];

        public GitResult Run(string root, params string[] arguments)
        {
            RunCalls.Add((root, arguments));
            if (arguments[0] == "merge-base")
            {
                return new GitResult(Ancestors.GetValueOrDefault(arguments[2], 1), string.Empty, string.Empty);
            }

            return new GitResult(0, string.Empty, string.Empty);
        }

        public string? Out(string root, IReadOnlyList<string> arguments, string? fallback = null) => head;

        public bool BranchExists(string root, string branch) => false;

        public bool RefExists(string root, string reference) => false;

        public string? CurrentBranch(string root) => "main";

        public bool IsInsideWorkTree(string root) => true;

        public PathListing ListPaths(string root, int sampleLimit = 0, int timeoutMilliseconds = 60_000) =>
            new(0, []);
    }
}

/// <summary>
/// Fixture helper for suites that exercise submit behavior unrelated to the
/// test-first gate: they run with the switch off, as before the gate existed.
/// </summary>
internal static class TddGateSwitch
{
    public static void Off(string root)
    {
        var config = FleetConfig.Load(root, TestFiles.FileSystem);
        config.TddEnabled = false;
        config.Save(root, TestFiles.FileSystem);
    }
}
