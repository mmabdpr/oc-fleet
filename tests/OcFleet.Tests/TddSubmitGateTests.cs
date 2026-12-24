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
        var (_, board, task) = Doing(scenario);
        var before = board.GetTask(task.Id, includeReviews: true);

        // Act
        var error = Assert.Throws<FleetException>(() => board.Submit(task.Id, "done", head: Tip, evidence: "e"));

        // Assert
        Assert.Equal(code, error.Code);
        var after = board.GetTask(task.Id, includeReviews: true);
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
        var (_, board, task) = Doing(scenario);

        // Act
        var submitted = board.Submit(task.Id, "done", head: Tip, evidence: "e");

        // Assert
        Assert.Equal(TaskStatus.Review, submitted.Status);
        Assert.Equal(Tip, submitted.HeadSha);
        Assert.Contains(board.GetTask(task.Id, includeReviews: true).Events!, item => item.Kind == "submitted");
    }

    [Fact]
    public void SubmitAsksGitWhetherTheRedHeadIsAnAncestorOfTheSubmittedHead()
    {
        // Arrange
        var (git, board, task) = Doing("command-match");

        // Act
        _ = board.Submit(task.Id, "done", head: Tip, evidence: "e");

        // Assert
        var call = Assert.Single(git.RunCalls, item => item.Arguments[0] == "merge-base");
        Assert.Equal(["merge-base", "--is-ancestor", RedSha, Tip], call.Arguments);
        Assert.Equal(board.WorktreePath(task.Id), call.Root);
    }

    [Fact]
    public void SwitchOffSubmitsWithoutEvidenceAndNeverQueriesAncestry()
    {
        // Arrange
        var config = FleetConfig.Load(_root, TestFiles.FileSystem);
        config.TddEnabled = false;
        config.Save(_root, TestFiles.FileSystem);
        var (git, board, task) = Doing("no-evidence");

        // Act
        var submitted = board.Submit(task.Id, "done", head: Tip, evidence: "e");

        // Assert
        Assert.Equal(TaskStatus.Review, submitted.Status);
        Assert.DoesNotContain(git.RunCalls, item => item.Arguments[0] == "merge-base");
    }

    [Fact]
    public void DefaultConfigurationGatesSubmitInAFreshWorkspace()
    {
        // Arrange
        var board = TestBoards.Open(_root);
        var task = board.ClaimTask(board.AddTask(new AddTaskRequest { Title = "neutral", Acceptance = "done", Ready = true }).Id);

        // Act
        var error = Assert.Throws<FleetException>(() => board.Submit(task.Id, "done", evidence: "e"));

        // Assert
        Assert.Equal("tdd_red_required", error.Code);
        Assert.Equal(TaskStatus.Doing, board.GetTask(task.Id).Status);
    }

    [Fact]
    public void RealGitAcceptsAnImplementationCommitAfterTheRecordedRed()
    {
        // Arrange
        var board = TestBoards.Open(_root);
        var task = board.ClaimTask(board.AddTask(new AddTaskRequest { Title = "neutral", Acceptance = "done", Ready = true }).Id);
        _ = board.RecordTdd(task.Id, new TddRecordRequest { Kind = TddKind.Red, Command = "run tests", Tests = ["A.B"], Reason = "fails" });
        File.WriteAllText(Path.Combine(task.Worktree!, "impl.txt"), "impl\n");
        GitRunner.Ensure(task.Worktree!, "add", "impl.txt");
        GitRunner.Ensure(task.Worktree!, "-c", "commit.gpgsign=false", "commit", "-q", "-m", "implement");
        _ = board.RecordTdd(task.Id, new TddRecordRequest { Kind = TddKind.Green, Command = "run tests" });

        // Act
        var submitted = board.Submit(task.Id, "done", evidence: "e");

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
        var kind = "tdd_red";

        // Act
        var evidence = TddSubmitGate.Parse(kind, json);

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
        var json = "{\"tests\":[\"A\",1,\"B\"]}";

        // Act
        var evidence = TddSubmitGate.Parse("tdd_red", json);

        // Assert
        Assert.Equal(["A", "B"], evidence.Tests);
    }

    [Fact]
    public void EvaluateRequiresAGreenWhenOnlyNonGreenEventsFollowAnEligibleRed()
    {
        // Arrange
        var events = new[]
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

    private (GateGit Git, FleetBoard Board, FleetTask Task) Doing(string scenario)
    {
        var git = new GateGit(Tip);
        var board = TestBoards.Open(_root, git);
        var added = board.AddTask(new AddTaskRequest { Title = "gate", Acceptance = "done", Ready = true });
        var worktree = board.WorktreePath(added.Id);
        Directory.CreateDirectory(worktree);
        using (var database = new FleetDbContextFactory(_root).Create())
        {
            var entity = database.Tasks.Single(item => item.Id == added.Id);
            entity.Status = TaskStatus.Doing;
            entity.Worktree = worktree;
            entity.Owner = "worker";
            entity.OwnerSession = "session";
            entity.LeaseUntil = "2026-12-31T00:00:00Z";
            foreach (var (kind, json) in Seed(scenario, git))
            {
                database.Events.Add(new EventEntity
                {
                    TaskId = added.Id,
                    At = FleetTime.Format(DateTimeOffset.UtcNow),
                    Kind = kind,
                    Actor = "worker",
                    DataJson = json,
                });
            }

            database.SaveChanges();
        }

        return (git, board, board.GetTask(added.Id));
    }

    private static List<(string Kind, string Json)> Seed(string scenario, GateGit git)
    {
        git.Ancestors[RedSha] = 0;
        git.Ancestors[OtherRedSha] = 0;
        var red = Record("tdd_red", "run tests", ["A.B"], "fails", RedSha);
        var green = Record("tdd_green", "run tests", [], string.Empty, Tip);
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
                return [Record("tdd_red", " run tests ", ["A.B"], "fails", RedSha), Record("tdd_green", "run tests", ["Z"], string.Empty, Tip)];
            case "tests-match":
                return [Record("tdd_red", "one", ["B", " A", "A"], "fails", RedSha), Record("tdd_green", "two", ["A", "B"], string.Empty, Tip)];
            case "skip-reason":
                return [Record("tdd_skip", string.Empty, [], "docs only", null)];
            case "skip-after-red":
                return [red, Record("tdd_skip", string.Empty, [], "docs only", null)];
            case "second-red-eligible":
                git.Ancestors[RedSha] = 1;
                return [red, Record("tdd_red", "run tests", ["A.B"], "fails", OtherRedSha), green];
            default:
                throw new ArgumentOutOfRangeException(nameof(scenario), scenario, "unknown scenario");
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
