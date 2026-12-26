using System.Text.Json;
using OcFleet.Cli;
using OcFleet.Core;
using TaskStatus = OcFleet.Core.TaskStatus;

namespace OcFleet.Tests;

/// <summary>
/// CLI tests are split by kind:
/// - state-based unit/microtests exercise parsing and command dispatch against
///   in-memory fakes of the narrow ports;
/// - collaboration tests assert the arguments each command hands to its ports;
/// - contract tests cover the thin real adapters at the process boundary
///   (environment, git/filesystem, SQLite-backed board).
/// </summary>
public sealed class CliTests
{
    private static readonly object ConsoleGate = new();

    [Fact]
    public void RunNoArgumentsPrintsHelp()
    {
        var harness = new Harness();

        Assert.Equal(0, harness.Run());

        Assert.Contains("usage: fleetctl", harness.Console.Output, StringComparison.Ordinal);
        Assert.Empty(harness.Board.Calls);
    }

    [Fact]
    public void RunVersionFlagPrintsVersion()
    {
        var harness = new Harness();

        Assert.Equal(0, harness.Run("--version"));

        Assert.Equal("fleetctl 0.2.0", harness.Console.Lines.Single());
    }

    [Fact]
    public void RunHelpFlagPrintsHelpWithoutTouchingTheBoard()
    {
        var harness = new Harness();

        Assert.Equal(0, harness.Run("stats", "--help"));

        Assert.Contains("usage: fleetctl", harness.Console.Output, StringComparison.Ordinal);
        Assert.Empty(harness.Board.Calls);
    }

    [Fact]
    public void RunEmptyCommandPrintsHelp()
    {
        var harness = new Harness();

        Assert.Equal(0, harness.Run(""));

        Assert.Contains("usage: fleetctl", harness.Console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void RunUnknownCommandReportsUsageError()
    {
        var harness = new Harness();

        Assert.Equal(1, harness.Run("nope"));

        Assert.Equal("fleetctl: unknown command nope", harness.Console.Errors.Single());
    }

    [Fact]
    public void RunUnknownCommandWithJsonEmitsStructuredError()
    {
        var harness = new Harness();

        Assert.Equal(1, harness.Run("--json", "nope"));

        Assert.Contains("\"error\": \"unknown command nope\"", harness.Console.Output, StringComparison.Ordinal);
        Assert.Contains("\"code\": \"unknown_command\"", harness.Console.Output, StringComparison.Ordinal);
        Assert.Empty(harness.Console.Errors);
    }

    [Fact]
    public void RunErrorWithAlsoCodesAndJsonEmitsEveryCode()
    {
        // Arrange
        var harness = new Harness();
        harness.Board.HeartbeatError = FleetException.NotInProgress("T-0001");

        // Act
        var exit = harness.Run("--json", "heartbeat", "T-0001");

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains("\"code\": \"not_in_progress\"", harness.Console.Output, StringComparison.Ordinal);
        Assert.Contains("\"codes\": [", harness.Console.Output, StringComparison.Ordinal);
        Assert.Contains("\"task_not_in_progress\"", harness.Console.Output, StringComparison.Ordinal);
        using var document = System.Text.Json.JsonDocument.Parse(harness.Console.Output);
        Assert.Equal(
            ["not_in_progress", "task_not_in_progress"],
            document.RootElement.GetProperty("codes").EnumerateArray().Select(item => item.GetString() ?? string.Empty).ToArray());
    }

    [Fact]
    public void RunUnknownOptionReportsUsageError()
    {
        var harness = new Harness();

        Assert.Equal(1, harness.Run("add", "title", "--bogus"));

        Assert.Equal("fleetctl: unknown option --bogus", harness.Console.Errors.Single());
    }

    [Fact]
    public void RunJsonSerializationFailureReportsInvalidJsonInput()
    {
        var harness = new Harness();
        harness.Console.OnWrite = _ => throw new JsonException("bad payload");

        Assert.Equal(1, harness.Run("stats"));

        Assert.Equal("fleetctl: invalid JSON input: bad payload", harness.Console.Errors.Single());
    }

    [Fact]
    public void ParseDoubleDashStopsOptionParsing()
    {
        var harness = new Harness();

        Assert.Equal(0, harness.Run("add", "--", "--json"));

        Assert.Equal("--json", harness.Board.LastAdd!.Title);
        Assert.False(harness.Board.LastAdd.Ready);
    }

    [Fact]
    public void ParseValueOptionWithoutFollowingValueUsesTrue()
    {
        var harness = new Harness();

        Assert.Equal(0, harness.Run("add", "title", "--body"));

        Assert.Equal("true", harness.Board.LastAdd!.Body);
    }

    [Fact]
    public void ParseValueOptionFollowedByOptionDoesNotConsumeIt()
    {
        var harness = new Harness();

        Assert.Equal(0, harness.Run("add", "title", "--body", "--ready"));

        Assert.Equal("true", harness.Board.LastAdd!.Body);
        Assert.True(harness.Board.LastAdd.Ready);
    }

    [Fact]
    public void ParseEqualsFormParsesNameAndValue()
    {
        var harness = new Harness();

        Assert.Equal(0, harness.Run("add", "title", "--priority=7"));

        Assert.Equal(7, harness.Board.LastAdd!.Priority);
    }

    [Fact]
    public void ParseFlagWithEqualsFormRemainsASetFlag()
    {
        var harness = new Harness();

        Assert.Equal(0, harness.Run("list", "--json=true"));

        Assert.Equal("[]", harness.Console.Lines.Single());
        Assert.Contains("list", harness.Board.Calls);
    }

    [Fact]
    public void ParseRepeatedOptionUsesTheLastValue()
    {
        var harness = new Harness();

        Assert.Equal(0, harness.Run("add", "title", "--body", "one", "--body", "two"));

        Assert.Equal("two", harness.Board.LastAdd!.Body);
    }

    [Fact]
    public void ParseRepeatedValuesAreExposedThroughGetMany()
    {
        var harness = new Harness();

        Assert.Equal(0, harness.Run("submit", "T-0001", "--test", "a", "--test", "b"));

        Assert.Equal(["a", "b"], harness.Board.LastTests!);
    }

    [Fact]
    public void ParseBlankManyValueIsFilteredOut()
    {
        var harness = new Harness();

        Assert.Equal(0, harness.Run("submit", "T-0001", "--test="));

        Assert.Empty(harness.Board.LastTests!);
    }

    [Fact]
    public void ParseWhitespaceIntegerTreatedAsMissing()
    {
        var harness = new Harness();

        Assert.Equal(0, harness.Run("add", "title", "--priority= "));

        Assert.Equal(50, harness.Board.LastAdd!.Priority);
    }

    [Fact]
    public void ParseInvalidIntegerReportsUsageError()
    {
        var harness = new Harness();

        Assert.Equal(1, harness.Run("add", "title", "--priority", "many"));

        Assert.Equal("fleetctl: --priority must be an integer", harness.Console.Errors.Single());
    }

    [Fact]
    public void ParseMissingPositionalReportsUsageError()
    {
        var harness = new Harness();

        Assert.Equal(1, harness.Run("add"));

        Assert.Equal("fleetctl: missing title", harness.Console.Errors.Single());
    }

    [Fact]
    public void ParseMissingRequiredOptionReportsUsageError()
    {
        var harness = new Harness();

        Assert.Equal(1, harness.Run("attach", "T-0001"));

        Assert.Equal("fleetctl: missing --session", harness.Console.Errors.Single());
    }

    [Fact]
    public void InitDefaultsToCurrentDirectoryAndAutoWip()
    {
        var harness = new Harness();
        harness.Environment.CurrentDirectory = Path.Combine(Path.GetTempPath(), "cli-init-cwd");

        Assert.Equal(0, harness.Run("init"));

        Assert.Equal(
            Path.GetFullPath(harness.Environment.CurrentDirectory),
            harness.Initializer.LastRoot);
        Assert.Null(harness.Initializer.LastBaseBranch);
        Assert.Null(harness.Initializer.LastWip);
        Assert.False(harness.Initializer.LastForce);
        Assert.Contains("(base main, WIP auto).", harness.Console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void InitExplicitOptionsAreForwarded()
    {
        var harness = new Harness();
        var root = Path.Combine(Path.GetTempPath(), "cli-init-root");
        harness.Initializer.Result = new InitResult
        {
            Root = root,
            Board = Path.Combine(root, ".fleet", "board.sqlite3"),
            BaseBranch = "develop",
            WipDoing = 3,
        };

        Assert.Equal(0, harness.Run(
            "init",
            "--root", root,
            "--base-branch", "develop",
            "--wip", "3",
            "--force",
            "--json"));

        Assert.Equal(root, harness.Initializer.LastRoot);
        Assert.Equal("develop", harness.Initializer.LastBaseBranch);
        Assert.Equal(3, harness.Initializer.LastWip);
        Assert.True(harness.Initializer.LastForce);
        Assert.Contains("\"base_branch\": \"develop\"", harness.Console.Output, StringComparison.Ordinal);
        Assert.Contains("\"wip_doing\": 3", harness.Console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void AddMinimalUsesDefaults()
    {
        var harness = new Harness();

        Assert.Equal(0, harness.Run("add", "Write tests"));

        AddTaskRequest request = harness.Board.LastAdd!;
        Assert.Equal("Write tests", request.Title);
        Assert.Equal(string.Empty, request.Body);
        Assert.Equal(string.Empty, request.Acceptance);
        Assert.Null(request.Touches);
        Assert.Equal(TaskSize.S, request.Size);
        Assert.Equal(TaskRisk.Standard, request.Risk);
        Assert.Equal(50, request.Priority);
        Assert.Null(request.Iteration);
        Assert.Null(request.ParentId);
        Assert.Null(request.DependsOn);
        Assert.Null(request.ReviewCount);
        Assert.Null(request.VerifyRequired);
        Assert.False(request.Ready);
        Assert.Equal("T-0001 created (backlog): Test task", harness.Console.Output);
    }

    [Fact]
    public void AddAllOptionsAreForwarded()
    {
        var harness = new Harness();

        Assert.Equal(0, harness.Run(
            "add", "Write tests",
            "--body", "body",
            "--accept", "accept",
            "--touches", "a b",
            "--size", "m",
            "--risk", "risky",
            "--priority", "9",
            "--iteration", "2",
            "--parent", "T-0000",
            "--dep", "T-0001",
            "--dep", "T-0002",
            "--review", "2",
            "--verify", "1",
            "--ready",
            "--json"));

        AddTaskRequest request = harness.Board.LastAdd!;
        Assert.Equal("body", request.Body);
        Assert.Equal("accept", request.Acceptance);
        Assert.Equal(["a", "b"], request.Touches);
        Assert.Equal(TaskSize.M, request.Size);
        Assert.Equal(TaskRisk.Risky, request.Risk);
        Assert.Equal(9, request.Priority);
        Assert.Equal(2, request.Iteration);
        Assert.Equal("T-0000", request.ParentId);
        Assert.Equal(["T-0001", "T-0002"], request.DependsOn);
        Assert.Equal(2, request.ReviewCount);
        Assert.True(request.VerifyRequired);
        Assert.True(request.Ready);
        Assert.Contains("\"id\": \"T-0001\"", harness.Console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void AddVerifyZeroIsFalse()
    {
        var harness = new Harness();

        Assert.Equal(0, harness.Run("add", "Write tests", "--verify", "0"));

        Assert.False(harness.Board.LastAdd!.VerifyRequired);
    }

    [Fact]
    public void RefineMinimalUsesDefaults()
    {
        var harness = new Harness();

        Assert.Equal(0, harness.Run("refine", "T-0001"));

        Assert.Equal("T-0001", harness.Board.LastId);
        Assert.True(harness.Board.LastReady);
        UpdateTaskRequest changes = harness.Board.LastUpdate!;
        Assert.Null(changes.Acceptance);
        Assert.Null(changes.Touches);
        Assert.Null(changes.Size);
        Assert.Null(changes.Risk);
        Assert.Null(changes.Priority);
        Assert.Null(changes.Iteration);
        Assert.Null(changes.ReviewCount);
        Assert.Null(changes.VerifyRequired);
        Assert.Null(changes.Body);
        Assert.Contains("T-0001  Test task", harness.Console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void RefineAllOptionsAreForwarded()
    {
        var harness = new Harness();

        Assert.Equal(0, harness.Run(
            "refine", "T-0001",
            "--accept", "accept",
            "--touches", "a,b",
            "--size", "l",
            "--risk", "trivial",
            "--priority", "3",
            "--iteration", "4",
            "--review", "1",
            "--verify", "1",
            "--body", "body",
            "--no-ready",
            "--json"));

        Assert.False(harness.Board.LastReady);
        UpdateTaskRequest changes = harness.Board.LastUpdate!;
        Assert.Equal("accept", changes.Acceptance);
        Assert.Equal(["a", "b"], changes.Touches);
        Assert.Equal(TaskSize.L, changes.Size);
        Assert.Equal(TaskRisk.Trivial, changes.Risk);
        Assert.Equal(3, changes.Priority);
        Assert.Equal(4, changes.Iteration);
        Assert.Equal(1, changes.ReviewCount);
        Assert.True(changes.VerifyRequired);
        Assert.Equal("body", changes.Body);
        Assert.Contains("\"id\": \"T-0001\"", harness.Console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void RefineVerifyZeroIsFalse()
    {
        var harness = new Harness();

        Assert.Equal(0, harness.Run("refine", "T-0001", "--verify", "0"));

        Assert.False(harness.Board.LastUpdate!.VerifyRequired);
    }

    [Fact]
    public void DependencyForwardsBothIds()
    {
        var harness = new Harness();

        Assert.Equal(0, harness.Run("dep", "T-0001", "T-0002"));

        Assert.Equal("T-0001", harness.Board.LastId);
        Assert.Equal("T-0002", harness.Board.LastDependsOn);
        Assert.Equal("T-0001 now depends on T-0002", harness.Console.Output);
    }

    [Fact]
    public void ListTextFormatsTasks()
    {
        var harness = new Harness();
        harness.Board.Tasks =
        [
            MakeTask(id: "T-0001", title: "First", status: TaskStatus.Ready),
            MakeTask(id: "T-0002", title: "Second", status: TaskStatus.Doing),
        ];

        Assert.Equal(0, harness.Run("list"));

        Assert.Null(harness.Board.LastStatusFilter);
        Assert.False(harness.Board.LastReadyFilter);
        Assert.Null(harness.Board.LastLimit);
        Assert.Contains("T-0001  ready", harness.Console.Output, StringComparison.Ordinal);
        Assert.Contains("T-0002  doing", harness.Console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void ListJsonWithFiltersAreForwarded()
    {
        var harness = new Harness();
        harness.Board.Tasks = [MakeTask(id: "T-0001", title: "First", status: TaskStatus.Ready)];

        Assert.Equal(0, harness.Run("list", "--status", "ready", "--ready", "--limit", "5", "--json"));

        Assert.Equal(TaskStatus.Ready, harness.Board.LastStatusFilter);
        Assert.True(harness.Board.LastReadyFilter);
        Assert.Equal(5, harness.Board.LastLimit);
        Assert.Contains("\"id\": \"T-0001\"", harness.Console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void ListInvalidStatusReportsError()
    {
        var harness = new Harness();

        Assert.Equal(1, harness.Run("list", "--status", "bogus"));

        Assert.Equal("fleetctl: unknown task status bogus", harness.Console.Errors.Single());
    }

    [Fact]
    public void ShowRendersEveryOptionalTaskField()
    {
        var harness = new Harness();
        harness.Board.Task = MakeTask(
            acceptance: "acceptance text",
            touches: ["a", "b"],
            deps: ["T-0000"],
            worktree: "/worktree",
            branch: "fleet/T-0001",
            headSha: "abc123",
            blockedReason: "waiting",
            checkpoint: "note\n");

        Assert.Equal(0, harness.Run("show", "T-0001"));

        Assert.False(harness.Board.LastIncludeReviews);
        Assert.Contains("acceptance:\nacceptance text", harness.Console.Output, StringComparison.Ordinal);
        Assert.Contains("touches: a, b", harness.Console.Output, StringComparison.Ordinal);
        Assert.Contains("deps: T-0000", harness.Console.Output, StringComparison.Ordinal);
        Assert.Contains("worktree: /worktree", harness.Console.Output, StringComparison.Ordinal);
        Assert.Contains("branch: fleet/T-0001", harness.Console.Output, StringComparison.Ordinal);
        Assert.Contains("head: abc123", harness.Console.Output, StringComparison.Ordinal);
        Assert.Contains("blocked: waiting", harness.Console.Output, StringComparison.Ordinal);
        Assert.Contains("checkpoint:note", harness.Console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void ShowWithReviewsRendersReviewsAndVerifications()
    {
        var harness = new Harness();
        harness.Board.Task = MakeTask(
            reviews:
            [
                MakeReview(id: 1, summary: "ok"),
                MakeReview(id: 2, summary: ""),
            ],
            verifications:
            [
                MakeVerification(id: 2, evidence: "evidence"),
            ]);

        Assert.Equal(0, harness.Run("show", "T-0001", "--reviews"));

        Assert.True(harness.Board.LastIncludeReviews);
        Assert.Contains("review 1: APPROVE by primary (ok)", harness.Console.Output, StringComparison.Ordinal);
        Assert.Contains("review 2: APPROVE by primary (no summary)", harness.Console.Output, StringComparison.Ordinal);
        Assert.Contains("verify 2: PASS (evidence)", harness.Console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void ShowWithReviewsAndNoRecordsSkipsBothLists()
    {
        var harness = new Harness();
        harness.Board.Task = MakeTask();

        Assert.Equal(0, harness.Run("show", "T-0001", "--reviews"));

        Assert.DoesNotContain("review ", harness.Console.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("verify ", harness.Console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void ShowJsonEmitsTask()
    {
        var harness = new Harness();

        Assert.Equal(0, harness.Run("show", "T-0001", "--json"));

        Assert.Contains("\"id\": \"T-0001\"", harness.Console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void BoardTextUsesDefaultFormat()
    {
        var harness = new Harness();

        Assert.Equal(0, harness.Run("board"));

        Assert.Equal("text", harness.Board.LastFormat);
        Assert.Equal("board text", harness.Console.Output);
    }

    [Fact]
    public void BoardWriteRelativePathCreatesFileUnderBoardRoot()
    {
        var root = NewTempDirectory();
        try
        {
            var harness = new Harness();
            harness.Board.Root = root;
            harness.Board.Rendered = "rendered board";

            Assert.Equal(0, harness.Run("board", "--format", "markdown", "--write", "out/board.md"));

            var path = Path.Combine(root, "out", "board.md");
            Assert.Equal("markdown", harness.Board.LastFormat);
            Assert.Equal(path, harness.Console.Output);
            Assert.Equal("rendered board" + Environment.NewLine, File.ReadAllText(path));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void BoardWriteRootedPathWritesThere()
    {
        var root = NewTempDirectory();
        try
        {
            var harness = new Harness();
            var path = Path.Combine(root, "absolute.md");

            Assert.Equal(0, harness.Run("board", "--write", path));

            Assert.Equal(path, harness.Console.Output);
            Assert.Equal("board text" + Environment.NewLine, File.ReadAllText(path));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void BoardJsonEmitsRenderedText()
    {
        var harness = new Harness();

        Assert.Equal(0, harness.Run("board", "--json"));

        Assert.Equal("board text", harness.Console.Output);
    }

    [Fact]
    public void ClaimNextNoTaskReportsReason()
    {
        var harness = new Harness();

        Assert.Equal(0, harness.Run("claim-next"));

        Assert.Equal("fleet-worker", harness.Board.LastOwner);
        Assert.Null(harness.Board.LastSession);
        Assert.Null(harness.Board.LastLease);
        Assert.Equal("no eligible ready task", harness.Console.Output);
    }

    [Fact]
    public void ClaimNextClaimedTaskIsForwardedAndRendered()
    {
        var harness = new Harness();
        harness.Board.ClaimNextResult = MakeTask(worktree: "/worktree", branch: "fleet/T-0001");

        Assert.Equal(0, harness.Run("claim-next", "--owner", "me", "--session", "ses", "--lease", "9"));

        Assert.Equal("me", harness.Board.LastOwner);
        Assert.Equal("ses", harness.Board.LastSession);
        Assert.Equal(9, harness.Board.LastLease);
        Assert.Equal("claimed T-0001 -> /worktree (fleet/T-0001)", harness.Console.Output);
    }

    [Fact]
    public void ClaimNextNoTaskJsonEmitsStructuredReason()
    {
        var harness = new Harness();

        Assert.Equal(0, harness.Run("claim-next", "--json"));

        Assert.Contains("\"reason\": \"no eligible ready task\"", harness.Console.Output, StringComparison.Ordinal);
        Assert.Contains("\"claimed\": null", harness.Console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void ClaimDefaultsOwner()
    {
        var harness = new Harness();

        Assert.Equal(0, harness.Run("claim", "T-0001"));

        Assert.Equal("T-0001", harness.Board.LastId);
        Assert.Equal("fleet-worker", harness.Board.LastOwner);
        Assert.Contains("claimed T-0001 ->", harness.Console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void ClaimOptionsJsonAreForwarded()
    {
        var harness = new Harness();

        Assert.Equal(0, harness.Run(
            "claim", "T-0001",
            "--owner", "me",
            "--session", "ses",
            "--lease", "3",
            "--json"));

        Assert.Equal("me", harness.Board.LastOwner);
        Assert.Equal("ses", harness.Board.LastSession);
        Assert.Equal(3, harness.Board.LastLease);
        Assert.Contains("\"id\": \"T-0001\"", harness.Console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void AttachForwardsSession()
    {
        var harness = new Harness();

        Assert.Equal(0, harness.Run("attach", "T-0001", "--session", "ses"));

        Assert.Equal("T-0001", harness.Board.LastId);
        Assert.Equal("ses", harness.Board.LastSession);
        Assert.Equal("attached ses to T-0001", harness.Console.Output);
    }

    [Fact]
    public void HeartbeatForwardsMinutes()
    {
        var harness = new Harness();

        Assert.Equal(0, harness.Run("heartbeat", "T-0001", "--minutes", "7"));

        Assert.Equal("T-0001", harness.Board.LastId);
        Assert.Equal(7, harness.Board.LastMinutes);
        Assert.Contains("T-0001 lease until", harness.Console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void CheckpointDefaultsToEmptyNextAndExtendsLease()
    {
        var harness = new Harness();

        Assert.Equal(0, harness.Run("checkpoint", "T-0001", "--note", "note"));

        Assert.Equal("T-0001", harness.Board.LastId);
        Assert.Equal("note", harness.Board.LastNote);
        Assert.Equal(string.Empty, harness.Board.LastNext);
        Assert.True(harness.Board.LastExtendLease);
        Assert.Equal("checkpoint saved for T-0001", harness.Console.Output);
    }

    [Fact]
    public void CheckpointNextAndNoExtendAreForwarded()
    {
        var harness = new Harness();

        Assert.Equal(0, harness.Run(
            "checkpoint", "T-0001",
            "--note", "note",
            "--next", "continue",
            "--no-extend"));

        Assert.Equal("continue", harness.Board.LastNext);
        Assert.False(harness.Board.LastExtendLease);
    }

    [Fact]
    public void HandoffForwardsNoteAndNext()
    {
        var harness = new Harness();

        Assert.Equal(0, harness.Run("handoff", "T-0001", "--note", "note", "--next", "continue"));

        Assert.Equal("T-0001", harness.Board.LastId);
        Assert.Equal("note", harness.Board.LastNote);
        Assert.Equal("continue", harness.Board.LastNext);
        Assert.Equal("T-0001 handed off; next: continue", harness.Console.Output);
    }

    [Fact]
    public void SubmitMinimalUsesDefaults()
    {
        var harness = new Harness();

        Assert.Equal(0, harness.Run("submit", "T-0001"));

        Assert.Equal("T-0001", harness.Board.LastId);
        Assert.Equal(string.Empty, harness.Board.LastSummary);
        Assert.Null(harness.Board.LastHead);
        Assert.Equal(string.Empty, harness.Board.LastEvidence);
        Assert.Empty(harness.Board.LastTests!);
        Assert.Contains("T-0001 submitted for review", harness.Console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void SubmitFullOptionsAreForwarded()
    {
        var harness = new Harness();
        harness.Board.Task = MakeTask(headSha: "abc");

        Assert.Equal(0, harness.Run(
            "submit", "T-0001",
            "--summary", "summary",
            "--head", "abc",
            "--evidence", "evidence",
            "--test", "dotnet test",
            "--json"));

        Assert.Equal("summary", harness.Board.LastSummary);
        Assert.Equal("abc", harness.Board.LastHead);
        Assert.Equal("evidence", harness.Board.LastEvidence);
        Assert.Equal(["dotnet test"], harness.Board.LastTests!);
        Assert.Contains("\"head_sha\": \"abc\"", harness.Console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void ReviewMinimalUsesDefaults()
    {
        var harness = new Harness();

        Assert.Equal(0, harness.Run("review", "T-0001", "--family", "primary", "--verdict", "approve"));

        Assert.Equal("T-0001", harness.Board.LastId);
        Assert.Equal("primary", harness.Board.LastFamily);
        Assert.Equal(ReviewVerdict.Approve, harness.Board.LastVerdict);
        Assert.Null(harness.Board.LastModel);
        Assert.Equal(string.Empty, harness.Board.LastSummary);
        Assert.Equal(string.Empty, harness.Board.LastFindings);
        Assert.Null(harness.Board.LastSession);
        Assert.Equal("T-0001 review recorded: APPROVE (0/0)", harness.Console.Output);
    }

    [Fact]
    public void ReviewFullOptionsAreForwarded()
    {
        var harness = new Harness();

        Assert.Equal(0, harness.Run(
            "review", "T-0001",
            "--family", "fallback",
            "--verdict", "approve with notes",
            "--model", "model",
            "--summary", "summary",
            "--findings", "findings",
            "--session", "ses",
            "--json"));

        Assert.Equal("fallback", harness.Board.LastFamily);
        Assert.Equal(ReviewVerdict.ApproveWithNotes, harness.Board.LastVerdict);
        Assert.Equal("model", harness.Board.LastModel);
        Assert.Equal("summary", harness.Board.LastSummary);
        Assert.Equal("findings", harness.Board.LastFindings);
        Assert.Equal("ses", harness.Board.LastSession);
        Assert.Contains("\"id\": \"T-0001\"", harness.Console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void ReviewInvalidVerdictReportsError()
    {
        var harness = new Harness();

        Assert.Equal(1, harness.Run("review", "T-0001", "--family", "primary", "--verdict", "maybe"));

        Assert.Contains("verdict must be", harness.Console.Errors.Single(), StringComparison.Ordinal);
    }

    [Fact]
    public void VerifyPassForwardsStatus()
    {
        var harness = new Harness();

        Assert.Equal(0, harness.Run("verify", "T-0001", "--status", "pass"));

        Assert.Equal("T-0001", harness.Board.LastId);
        Assert.Equal(VerificationStatus.Pass, harness.Board.LastVerification);
        Assert.Equal(string.Empty, harness.Board.LastEvidence);
        Assert.Null(harness.Board.LastSession);
        Assert.Equal("T-0001 verification recorded: PASS", harness.Console.Output);
    }

    [Fact]
    public void VerifyFailWithEvidenceIsForwarded()
    {
        var harness = new Harness();

        Assert.Equal(0, harness.Run(
            "verify", "T-0001",
            "--status", "fail",
            "--evidence", "evidence",
            "--session", "ses",
            "--json"));

        Assert.Equal(VerificationStatus.Fail, harness.Board.LastVerification);
        Assert.Equal("evidence", harness.Board.LastEvidence);
        Assert.Equal("ses", harness.Board.LastSession);
        Assert.Contains("\"id\": \"T-0001\"", harness.Console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void VerifyInvalidStatusReportsError()
    {
        var harness = new Harness();

        Assert.Equal(1, harness.Run("verify", "T-0001", "--status", "maybe"));

        Assert.Contains("verification status must be", harness.Console.Errors.Single(), StringComparison.Ordinal);
    }

    [Fact]
    public void FinishMinimalUsesDefaults()
    {
        var harness = new Harness();

        Assert.Equal(0, harness.Run("finish", "T-0001"));

        Assert.Equal("T-0001", harness.Board.LastId);
        Assert.Equal(string.Empty, harness.Board.LastSummary);
        Assert.Null(harness.Board.LastDegradedReview);
        Assert.False(harness.Board.LastFinishForce);
        Assert.Equal("T-0001 done", harness.Console.Output);
    }

    [Fact]
    public void FinishFullOptionsAreForwarded()
    {
        var harness = new Harness();

        Assert.Equal(0, harness.Run(
            "finish", "T-0001",
            "--summary", "summary",
            "--degraded-review", "reason",
            "--force",
            "--json"));

        Assert.Equal("summary", harness.Board.LastSummary);
        Assert.Equal("reason", harness.Board.LastDegradedReview);
        Assert.True(harness.Board.LastFinishForce);
        Assert.Contains("\"id\": \"T-0001\"", harness.Console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void IntegrateNothingToDoReportsFallbackMessage()
    {
        var harness = new Harness();

        Assert.Equal(0, harness.Run("integrate"));

        Assert.Null(harness.Board.LastIntegrateTasks);
        Assert.False(harness.Board.LastAuto);
        Assert.Null(harness.Board.LastTest);
        Assert.Null(harness.Board.LastPromote);
        Assert.True(harness.Board.LastConflictTasks);
        Assert.Equal("nothing to integrate", harness.Console.Output);
    }

    [Fact]
    public void IntegrateResultMessageIsRendered()
    {
        var harness = new Harness();
        harness.Board.Integration = new IntegrationResult { Message = "custom message" };

        Assert.Equal(0, harness.Run("integrate"));

        Assert.Equal("custom message", harness.Console.Output);
    }

    [Fact]
    public void IntegrateAllResultPartsAreRendered()
    {
        var harness = new Harness();
        harness.Board.Integration = new IntegrationResult
        {
            Merged = [new MergedTask { Id = "T-0001", Sha = "sha" }],
            Conflicts = [new IntegrationConflict { Id = "T-0002" }],
            Test = new IntegrationTestResult { Command = "dotnet test", ExitCode = 1, Output = "" },
            Promoted = new PromotionResult { Ok = true },
        };

        Assert.Equal(0, harness.Run(
            "integrate",
            "--task", "T-0001",
            "--auto",
            "--test", "dotnet test",
            "--promote",
            "--no-conflict-tasks"));

        Assert.Equal(["T-0001"], harness.Board.LastIntegrateTasks);
        Assert.True(harness.Board.LastAuto);
        Assert.Equal("dotnet test", harness.Board.LastTest);
        Assert.True(harness.Board.LastPromote);
        Assert.False(harness.Board.LastConflictTasks);
        Assert.Contains("merged: T-0001", harness.Console.Output, StringComparison.Ordinal);
        Assert.Contains("conflicts: T-0002", harness.Console.Output, StringComparison.Ordinal);
        Assert.Contains("integration test exit 1", harness.Console.Output, StringComparison.Ordinal);
        Assert.Contains("promoted", harness.Console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void IntegrateNoPromoteAndFailedPromotionIsRendered()
    {
        var harness = new Harness();
        harness.Board.Integration = new IntegrationResult
        {
            Promoted = new PromotionResult { Ok = false, Reason = "dirty" },
        };

        Assert.Equal(0, harness.Run("integrate", "--no-promote"));

        Assert.False(harness.Board.LastPromote);
        Assert.Contains("not promoted: dirty", harness.Console.Output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("--no-promote", "--promote")]
    [InlineData("--promote", "--no-promote")]
    public void IntegrateBothPromotionFlagsDisablesPromotionRegardlessOfOrder(string first, string second)
    {
        // Test kind: collaboration test for CLI flag precedence.
        // Arrange
        var harness = new Harness();

        // Act
        var code = harness.Run("integrate", first, second);

        // Assert
        Assert.Equal(0, code);
        Assert.False(harness.Board.LastPromote);
    }

    [Fact]
    public void IntegrateJsonEmitsResult()
    {
        var harness = new Harness();

        Assert.Equal(0, harness.Run("integrate", "--json"));

        Assert.Contains("\"merged\": []", harness.Console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void GcFlagsAreForwarded()
    {
        var harness = new Harness();

        Assert.Equal(0, harness.Run("gc", "--force", "--dry-run"));

        Assert.True(harness.Board.LastGcForce);
        Assert.True(harness.Board.LastDryRun);
        Assert.Equal("removed 0 worktree(s), skipped 0", harness.Console.Output);
    }

    [Fact]
    public void GcDefaultsAreFalse()
    {
        var harness = new Harness();

        Assert.Equal(0, harness.Run("gc"));

        Assert.False(harness.Board.LastGcForce);
        Assert.False(harness.Board.LastDryRun);
    }

    [Fact]
    public void BlockForwardsReason()
    {
        var harness = new Harness();

        Assert.Equal(0, harness.Run("block", "T-0001", "--reason", "why"));

        Assert.Equal("T-0001", harness.Board.LastId);
        Assert.Equal("why", harness.Board.LastReason);
        Assert.Equal("T-0001 blocked: why", harness.Console.Output);
    }

    [Fact]
    public void UnblockReportsReady()
    {
        var harness = new Harness();

        Assert.Equal(0, harness.Run("unblock", "T-0001"));

        Assert.Equal("T-0001", harness.Board.LastId);
        Assert.Equal("T-0001 ready", harness.Console.Output);
    }

    [Fact]
    public void RetryReportsScheduled()
    {
        var harness = new Harness();

        Assert.Equal(0, harness.Run("retry", "T-0001"));

        Assert.Equal("T-0001", harness.Board.LastId);
        Assert.Equal("T-0001 retry scheduled", harness.Console.Output);
    }

    [Fact]
    public void RecoverReportsCount()
    {
        var harness = new Harness();
        harness.Board.Recovered =
        [
            new RecoveredTask { Id = "T-0001", Status = TaskStatus.Ready },
            new RecoveredTask { Id = "T-0002", Status = TaskStatus.Blocked },
        ];

        Assert.Equal(0, harness.Run("recover"));

        Assert.Equal("recovered 2 task(s)", harness.Console.Output);
    }

    [Fact]
    public void AssumeAddUsesDefaults()
    {
        var harness = new Harness();

        Assert.Equal(0, harness.Run("assume"));

        Assert.Equal(string.Empty, harness.Board.LastText);
        Assert.Equal(string.Empty, harness.Board.LastWhy);
        Assert.Null(harness.Board.LastTaskId);
        Assert.True(harness.Board.LastReversible);
        Assert.Equal("assumption A1 recorded", harness.Console.Output);
    }

    [Fact]
    public void AssumeAddForwardsAllOptions()
    {
        var harness = new Harness();

        Assert.Equal(0, harness.Run(
            "assume",
            "--text", "text",
            "--why", "why",
            "--task", "T-0001",
            "--irreversible"));

        Assert.Equal("text", harness.Board.LastText);
        Assert.Equal("why", harness.Board.LastWhy);
        Assert.Equal("T-0001", harness.Board.LastTaskId);
        Assert.False(harness.Board.LastReversible);
    }

    [Fact]
    public void AssumeListRendersAssumptions()
    {
        var harness = new Harness();
        harness.Board.Assumptions =
        [
            MakeAssumption(id: 1, text: "one"),
            MakeAssumption(id: 2, text: "two"),
        ];

        Assert.Equal(0, harness.Run("assume", "--list"));

        Assert.Equal("A1  one" + Environment.NewLine + "A2  two", harness.Console.Output);
    }

    [Fact]
    public void AssumeListEmptyReportsNone()
    {
        var harness = new Harness();

        Assert.Equal(0, harness.Run("assume", "--list"));

        Assert.Equal("no active assumptions", harness.Console.Output);
    }

    [Fact]
    public void AssumeListJsonEmitsAssumptions()
    {
        var harness = new Harness();

        Assert.Equal(0, harness.Run("assume", "--list", "--json"));

        Assert.Equal("[]", harness.Console.Output);
    }

    [Fact]
    public void StatsTextEmitsSerializedStats()
    {
        var harness = new Harness();
        harness.Board.StatsValue = MakeStats(total: 3);

        Assert.Equal(0, harness.Run("stats"));

        Assert.Contains("\"total\": 3", harness.Console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void StatsJsonEmitsSerializedStats()
    {
        var harness = new Harness();
        harness.Board.StatsValue = MakeStats(total: 4);

        Assert.Equal(0, harness.Run("stats", "--json"));

        Assert.Contains("\"total\": 4", harness.Console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void QuotaMinimalRendersNoneAndNoExtras()
    {
        var harness = new Harness();

        Assert.Equal(0, harness.Run("quota"));

        Assert.Equal("/resolved", harness.Quota.LastRoot);
        Assert.Equal([null], harness.Roots.Calls);
        Assert.False(harness.Quota.LastRefresh);
        Assert.Null(harness.Quota.LastMaxAge);
        Assert.Contains("degraded: False  cached: False", harness.Console.Output, StringComparison.Ordinal);
        Assert.Contains("smart: none", harness.Console.Output, StringComparison.Ordinal);
        Assert.Contains("fallback: ", harness.Console.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("selected:", harness.Console.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("reason:", harness.Console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void QuotaAllOptionsRendersSelectedSmartFallbackAndReason()
    {
        var harness = new Harness();
        harness.Roots.Root = "/resolved";
        harness.Quota.Plan = MakeQuota(
            smart: [MakeChoice("primary", "primary-model", "ok")],
            fallback: MakeChoice("fallback", "fallback-model", "ready"),
            reason: "reason");
        harness.Quota.Picked = [MakeChoice("primary", "picked-model", "ok")];

        Assert.Equal(0, harness.Run(
            "quota",
            "--root", "/requested",
            "--refresh",
            "--max-age", "5",
            "--for-review", "2"));

        Assert.Equal("/requested", harness.Roots.Calls.Single());
        Assert.Equal("/resolved", harness.Quota.LastRoot);
        Assert.True(harness.Quota.LastRefresh);
        Assert.Equal(5, harness.Quota.LastMaxAge);
        Assert.Equal(2, harness.Quota.LastCount);
        Assert.Contains("smart: primary=ok", harness.Console.Output, StringComparison.Ordinal);
        Assert.Contains("fallback: fallback-model", harness.Console.Output, StringComparison.Ordinal);
        Assert.Contains("selected: picked-model", harness.Console.Output, StringComparison.Ordinal);
        Assert.Contains("reason: reason", harness.Console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void QuotaJsonEmitsPlan()
    {
        var harness = new Harness();

        Assert.Equal(0, harness.Run("quota", "--json"));

        Assert.Contains("\"generated_at\"", harness.Console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void StatusMinimalUsesUnknownCapacity()
    {
        var harness = new Harness();

        Assert.Equal(0, harness.Run("status"));

        Assert.Contains("capacity: unknown", harness.Console.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("reasons:", harness.Console.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("  doing ", harness.Console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void StatusFullRendersReasonsAndInFlight()
    {
        var harness = new Harness();
        harness.Board.Status = MakeStatus(
            capacityReason: "plenty",
            reasons: ["one", "two"],
            inFlight:
            [
                MakeInFlight(owner: null, leaseUntil: null),
                MakeInFlight(owner: "owner", leaseUntil: "2026-01-01T00:00:00Z"),
            ]);

        Assert.Equal(0, harness.Run("status"));

        Assert.Contains("capacity: plenty", harness.Console.Output, StringComparison.Ordinal);
        Assert.Contains("reasons: one; two", harness.Console.Output, StringComparison.Ordinal);
        Assert.Contains("owner=-  lease=-", harness.Console.Output, StringComparison.Ordinal);
        Assert.Contains("owner=owner  lease=2026-01-01T00:00:00Z", harness.Console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void StatusJsonEmitsStatus()
    {
        var harness = new Harness();

        Assert.Equal(0, harness.Run("status", "--json"));

        Assert.Contains("\"root\": \"/fake/root\"", harness.Console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void DoctorExplicitRootAllOkReturnsZero()
    {
        var root = Path.Combine(Path.GetTempPath(), "cli-doctor-ok");
        var harness = new Harness();
        harness.Roots.Root = root;
        harness.Environment.ExistingDirectories.Add(Path.Combine(root, ".fleet"));
        harness.Doctor.Capacity = MakeCapacity(hardBlock: false, reason: "plenty");

        var code = harness.Run("doctor", "--root", root);
        Assert.True(code == 0, harness.Console.Output);

        Assert.Equal(root, harness.Doctor.LastConfigRoot);
        Assert.Equal(root, harness.Doctor.LastCapacityRoot);
        Assert.Equal(
            Path.Combine(harness.Environment.HomeDirectory, ".config", "opencode", "agents", "fleet.md"),
            harness.Doctor.LastFilePath);
        Assert.Contains("ok  git:", harness.Console.Output, StringComparison.Ordinal);
        Assert.Contains("ok  board:", harness.Console.Output, StringComparison.Ordinal);
        Assert.Contains("ok  opencode:", harness.Console.Output, StringComparison.Ordinal);
        Assert.Contains("ok  fleet agent:", harness.Console.Output, StringComparison.Ordinal);
        Assert.Contains("ok  worktree dir:", harness.Console.Output, StringComparison.Ordinal);
        Assert.Contains("ok  capacity: plenty", harness.Console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void DoctorWorkerShellAllowedReportsOkAndReadsConfigDirectory()
    {
        var harness = new Harness();
        harness.Doctor.GlobalShell = new ShellRulesRead(true, [new ShellRule("*", "ask")], null);
        harness.Doctor.WorkerShell = new ShellRulesRead(true, [new ShellRule("*", "allow")], null);

        var code = harness.Run("doctor");

        Assert.Equal(0, code);
        Assert.Contains("ok  worker shell:", harness.Console.Output, StringComparison.Ordinal);
        Assert.Equal(
            Path.Combine(harness.Environment.HomeDirectory, ".config", "opencode"),
            harness.Doctor.LastShellConfigDirectory);
    }

    [Fact]
    public void DoctorMissingGlobalConfigWithAllowingWorkerReportsOk()
    {
        var harness = new Harness();
        harness.Doctor.WorkerShell = new ShellRulesRead(true, [new ShellRule("*", "allow")], null);

        var code = harness.Run("doctor");

        Assert.Equal(0, code);
        Assert.Contains("ok  worker shell:", harness.Console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void DoctorGlobalAskWithoutWorkerAllowWarnsNamingRuleWithoutFailingExit()
    {
        var harness = new Harness();
        harness.Doctor.GlobalShell = new ShellRulesRead(true, [new ShellRule("*", "ask")], null);

        var code = harness.Run("doctor");

        Assert.Equal(0, code);
        Assert.Contains("FAIL worker shell: warning: workers would be asked on `git add -A` by rule `*`", harness.Console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void DoctorWorkerShellNoMatchingRuleWarnsWithNoMatchingRule()
    {
        var harness = new Harness();

        var code = harness.Run("doctor");

        Assert.Equal(0, code);
        Assert.Contains("(no matching rule)", harness.Console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void DoctorWorkerShellDeniedByWorkerRuleReportsDenied()
    {
        var harness = new Harness();
        harness.Doctor.WorkerShell = new ShellRulesRead(true, [new ShellRule("git *", "deny")], null);

        var code = harness.Run("doctor");

        Assert.Equal(0, code);
        Assert.Contains("denied on `git add -A` by rule `git *`", harness.Console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void DoctorUnreadableShellConfigWarnsUnknownWithoutFailingExit()
    {
        var harness = new Harness();
        harness.Doctor.GlobalShell = new ShellRulesRead(true, [], "bad json");

        var code = harness.Run("doctor");

        Assert.Equal(0, code);
        Assert.Contains("effective worker access unknown (bad json)", harness.Console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void DoctorCwdWithFleetDirectoryUsesXdgAndReportsFailures()
    {
        var harness = new Harness();
        harness.Environment.CurrentDirectory = "/cwd";
        harness.Environment.ExistingDirectories.Add(Path.Combine("/cwd", ".fleet"));
        harness.Environment.Variables["XDG_CONFIG_HOME"] = "/xdg";
        harness.Doctor.GitWorkTree = false;
        harness.Doctor.BoardExists = false;
        harness.Doctor.WhichResult = null;
        harness.Doctor.AgentExists = false;

        Assert.Equal(1, harness.Run("doctor"));

        Assert.Equal("/xdg/opencode/agents/fleet.md", harness.Doctor.LastFilePath);
        Assert.Contains("FAIL git:", harness.Console.Output, StringComparison.Ordinal);
        Assert.Contains("FAIL board:", harness.Console.Output, StringComparison.Ordinal);
        Assert.Contains("FAIL opencode:", harness.Console.Output, StringComparison.Ordinal);
        Assert.Contains("FAIL fleet agent:", harness.Console.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("capacity", harness.Console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void DoctorRelativeCwdWithFleetDirectoryUsesAbsoluteRoot()
    {
        // Test kind: collaboration test for relative root normalization.
        // Arrange
        var harness = new Harness();
        var relativeDirectory = Path.Combine("relative", "doctor-cwd");
        harness.Environment.CurrentDirectory = relativeDirectory;
        harness.Environment.ExistingDirectories.Add(Path.Combine(relativeDirectory, FleetRoot.FleetDir));
        var expectedRoot = Path.GetFullPath(relativeDirectory);

        // Act
        var code = harness.Run("doctor");

        // Assert
        Assert.Equal(0, code);
        Assert.Equal(expectedRoot, harness.Doctor.LastConfigRoot);
        Assert.Equal(expectedRoot, harness.Doctor.LastCapacityRoot);
    }

    [Fact]
    public void DoctorCwdWithoutFleetDirectoryUsesExplicitConfigAndCapacityBlock()
    {
        var harness = new Harness();
        harness.Environment.CurrentDirectory = "/plain";
        harness.Environment.ExistingDirectories.Add("/plain");
        harness.Environment.Variables["OPENCODE_CONFIG_DIR"] = "/explicit";
        harness.Doctor.Config = new FleetConfig { WorktreeDir = "wt" };
        harness.Doctor.Capacity = MakeCapacity(hardBlock: true, reason: "too much");

        Assert.Equal(1, harness.Run("doctor"));

        Assert.Equal("/explicit/agents/fleet.md", harness.Doctor.LastFilePath);
        Assert.Equal("/plain", harness.Doctor.LastConfigRoot);
        Assert.Contains("FAIL capacity: too much", harness.Console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void DoctorJsonEmitsResult()
    {
        var harness = new Harness();
        harness.Doctor.BoardExists = false;
        harness.Doctor.GitWorkTree = false;
        harness.Doctor.WhichResult = null;
        harness.Doctor.AgentExists = false;

        Assert.Equal(1, harness.Run("doctor", "--root", "/root", "--json"));

        Assert.Contains("\"ok\": false", harness.Console.Output, StringComparison.Ordinal);
        Assert.Contains("\"checks\"", harness.Console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void RunHelpListsBackupCommandsAndOptions()
    {
        // Test kind: contract test for CLI help output.
        // Arrange
        var harness = new Harness();

        // Act
        var code = harness.Run("--help");

        // Assert
        Assert.Equal(0, code);
        Assert.Contains("export import", harness.Console.Output, StringComparison.Ordinal);
        Assert.Contains("export options: [--include-config]", harness.Console.Output, StringComparison.Ordinal);
        Assert.Contains("import options: [--replace] [--verify-only]", harness.Console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void ExportIncludeConfigRoutesToQueryPortAndShowsConfigWarning()
    {
        // Test kind: collaboration test for CLI backup query dispatch.
        // Arrange
        var harness = new Harness();

        // Act
        var code = harness.Run("export", "/tmp/out.zip", "--include-config", "--root", "/repo");

        // Assert
        Assert.Equal(0, code);
        (string Root, string Archive, bool IncludeConfig) call = Assert.Single(harness.BackupQueries.Exports);
        Assert.Equal(("/resolved", "/tmp/out.zip", true), call);
        Assert.Equal("/repo", Assert.Single(harness.Roots.Calls));
        Assert.Empty(harness.BackupCommands.Imports);
        Assert.Empty(harness.BackupCommands.Replaces);
        Assert.Equal(
            $"exported 1 entries: /tmp/out.zip{Environment.NewLine}warning: {FleetBackupFormat.ConfigWarning}",
            harness.Console.Output);
    }

    [Fact]
    public void ExportDefaultsReportsSummaryWithoutWarning()
    {
        // Test kind: state-based unit test for CLI backup option defaults.
        // Arrange
        var harness = new Harness();

        // Act
        var code = harness.Run("export", "/tmp/out.zip");

        // Assert
        Assert.Equal(0, code);
        Assert.Equal(("/resolved", "/tmp/out.zip", false), Assert.Single(harness.BackupQueries.Exports));
        Assert.Equal("exported 1 entries: /tmp/out.zip", harness.Console.Lines.Single());
    }

    [Fact]
    public void ExportJsonEmitsStructuredResult()
    {
        // Test kind: contract test for CLI JSON output.
        // Arrange
        var harness = new Harness();

        // Act
        var code = harness.Run("export", "/tmp/out.zip", "--json");

        // Assert
        Assert.Equal(0, code);
        Assert.Contains("\"archive\": \"/tmp/out.zip\"", harness.Console.Output, StringComparison.Ordinal);
        Assert.Contains("\"schema\": 1", harness.Console.Output, StringComparison.Ordinal);
        Assert.Contains("\"format\": \"oc-fleet-backup\"", harness.Console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void ExportMissingArchiveReportsUsageErrorWithoutCallingPorts()
    {
        // Test kind: state-based unit test for CLI argument validation.
        // Arrange
        var harness = new Harness();

        // Act
        var code = harness.Run("export");

        // Assert
        Assert.Equal(1, code);
        Assert.Equal("fleetctl: missing archive", harness.Console.Errors.Single());
        Assert.Empty(harness.BackupQueries.Exports);
        Assert.Empty(harness.Roots.Calls);
    }

    [Fact]
    public void ExportQueryFailureWithJsonEmitsStableErrorCode()
    {
        // Test kind: contract test for CLI error output.
        // Arrange
        var harness = new Harness();
        harness.BackupQueries.ExportFailure = new FleetException(
            "backup checksum mismatch for rules.json",
            "backup_checksum_mismatch");

        // Act
        var code = harness.Run("--json", "export", "/tmp/out.zip");

        // Assert
        Assert.Equal(1, code);
        Assert.Contains("\"error\": \"backup checksum mismatch for rules.json\"", harness.Console.Output, StringComparison.Ordinal);
        Assert.Contains("\"code\": \"backup_checksum_mismatch\"", harness.Console.Output, StringComparison.Ordinal);
        Assert.Empty(harness.Console.Errors);
    }

    [Fact]
    public void ImportDefaultRootUsesCurrentDirectoryAndCallsImportCommand()
    {
        // Test kind: collaboration test for CLI backup command dispatch.
        // Arrange
        var harness = new Harness();
        harness.Environment.CurrentDirectory = "/work/app";

        // Act
        var code = harness.Run("import", "/tmp/in.zip");

        // Assert
        Assert.Equal(0, code);
        Assert.Equal(
            (Path.GetFullPath("/work/app"), "/tmp/in.zip"),
            Assert.Single(harness.BackupCommands.Imports));
        Assert.Empty(harness.BackupCommands.Replaces);
        Assert.Empty(harness.BackupQueries.Verifications);
        Assert.Empty(harness.Roots.Calls);
        Assert.Equal("imported 1 entries: /tmp/in.zip", harness.Console.Lines.Single());
    }

    [Fact]
    public void ImportExplicitRootAndReplaceCallsReplaceCommandWithFullPath()
    {
        // Test kind: collaboration test for CLI backup replace dispatch.
        // Arrange
        var harness = new Harness();

        // Act
        var code = harness.Run("import", "/tmp/in.zip", "--root", "/dest/root", "--replace");

        // Assert
        Assert.Equal(0, code);
        Assert.Equal(
            (Path.GetFullPath("/dest/root"), "/tmp/in.zip"),
            Assert.Single(harness.BackupCommands.Replaces));
        Assert.Empty(harness.BackupCommands.Imports);
        Assert.Empty(harness.Roots.Calls);
    }

    [Fact]
    public void ImportVerifyOnlyRoutesToQueryPortWithoutTouchingTargetOrCommandPort()
    {
        // Test kind: collaboration test proving verify-only is read-only.
        // Arrange
        var harness = new Harness();
        harness.BackupQueries.AttachmentPaths = ["attachments/T-0001/A-1"];
        harness.BackupQueries.VerifyWarnings = [FleetBackupFormat.ConfigWarning];

        // Act
        var code = harness.Run(
            "import",
            "/tmp/in.zip",
            "--verify-only",
            "--replace",
            "--root",
            "/dest/root");

        // Assert
        Assert.Equal(0, code);
        Assert.Equal("/tmp/in.zip", Assert.Single(harness.BackupQueries.Verifications));
        Assert.Empty(harness.BackupCommands.Imports);
        Assert.Empty(harness.BackupCommands.Replaces);
        Assert.Empty(harness.Roots.Calls);
        Assert.Empty(harness.Source.Calls);
        Assert.Contains("verified /tmp/in.zip: schema 1, format oc-fleet-backup", harness.Console.Output, StringComparison.Ordinal);
        Assert.Contains("manifest: valid  checksums: valid  attachments: valid (1)", harness.Console.Output, StringComparison.Ordinal);
        Assert.Contains("warning: " + FleetBackupFormat.ConfigWarning, harness.Console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void ImportVerifyOnlyJsonEmitsStructuredVerification()
    {
        // Test kind: contract test for CLI verify JSON output.
        // Arrange
        var harness = new Harness();

        // Act
        var code = harness.Run("import", "/tmp/in.zip", "--verify-only", "--json");

        // Assert
        Assert.Equal(0, code);
        Assert.Contains("\"archive\": \"/tmp/in.zip\"", harness.Console.Output, StringComparison.Ordinal);
        Assert.Contains("\"manifest\": \"valid\"", harness.Console.Output, StringComparison.Ordinal);
        Assert.Contains("\"checksums\": \"valid\"", harness.Console.Output, StringComparison.Ordinal);
        Assert.Contains("\"attachments\": \"none\"", harness.Console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void ImportVerifyOnlyFailureReportsStableErrorCode()
    {
        // Test kind: contract test for CLI verify error mapping.
        // Arrange
        var harness = new Harness();
        harness.BackupQueries.VerifyFailure = new FleetException(
            "unsupported backup schema 9; supported schema is 1",
            "unsupported_backup_schema");

        // Act
        var code = harness.Run("--json", "import", "/tmp/bad.zip", "--verify-only");

        // Assert
        Assert.Equal(1, code);
        Assert.Contains("\"code\": \"unsupported_backup_schema\"", harness.Console.Output, StringComparison.Ordinal);
        Assert.Empty(harness.BackupCommands.Imports);
        Assert.Empty(harness.BackupCommands.Replaces);
    }

    [Fact]
    public void ImportCommandFailureReportsErrorAndExitCode()
    {
        // Test kind: contract test for CLI import error output.
        // Arrange
        var harness = new Harness();
        harness.BackupCommands.Failure = new FleetException(
            "target fleet root is not empty; replace mode is not supported",
            "target_not_empty");

        // Act
        var code = harness.Run("import", "/tmp/in.zip", "--root", "/dest/root");

        // Assert
        Assert.Equal(1, code);
        Assert.Equal(
            "fleetctl: target fleet root is not empty; replace mode is not supported",
            harness.Console.Errors.Single());
        Assert.Single(harness.BackupCommands.Imports);
        Assert.Empty(harness.BackupCommands.Replaces);
    }

    [Fact]
    public void ImportMissingArchiveReportsUsageError()
    {
        // Test kind: state-based unit test for CLI argument validation.
        // Arrange
        var harness = new Harness();

        // Act
        var code = harness.Run("import", "--verify-only");

        // Assert
        Assert.Equal(1, code);
        Assert.Equal("fleetctl: missing archive", harness.Console.Errors.Single());
        Assert.Empty(harness.BackupQueries.Verifications);
        Assert.Empty(harness.BackupCommands.Imports);
    }

    [Fact]
    public void ProgramMainVersionWritesToStandardOutput()
    {
        int code;
        string output;
        (code, output, _) = RunMain("--version");

        Assert.Equal(0, code);
        Assert.Equal("fleetctl 0.2.0" + Environment.NewLine, output);
    }

    [Fact]
    public void ProgramMainHelpWritesUsage()
    {
        int code;
        string output;
        (code, output, _) = RunMain("--help");

        Assert.Equal(0, code);
        Assert.Contains("usage: fleetctl", output, StringComparison.Ordinal);
    }

    [Fact]
    public void ProgramMainUnknownCommandWritesToStandardError()
    {
        int code;
        string error;
        (code, _, error) = RunMain("nope");

        Assert.Equal(1, code);
        Assert.Equal("fleetctl: unknown command nope" + Environment.NewLine, error);
    }

    [Fact]
    public void SystemEnvironmentReportsProcessValues()
    {
        var environment = new SystemEnvironment();
        var missing = Path.Combine(Path.GetTempPath(), "cli-missing-" + Guid.NewGuid().ToString("N"));

        Assert.Equal(Environment.CurrentDirectory, environment.CurrentDirectory);
        Assert.Equal(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            environment.HomeDirectory);
        Assert.Equal(Environment.GetEnvironmentVariable("PATH"), environment.GetEnvironmentVariable("PATH"));
        Assert.True(environment.DirectoryExists(Path.GetTempPath()));
        Assert.False(environment.DirectoryExists(missing));
        Assert.False(environment.DirectoryExists(null));
    }

    [Fact]
    public void FleetQuotaProbeUnconfiguredBoardReturnsPlanAndSelectsReviewers()
    {
        var root = NewTempDirectory();
        try
        {
            var quota = new FleetQuotaProbe(TestProcesses.Runner(), TestClocks.Real(), TestFiles.FileSystem);

            QuotaPlan plan = quota.Probe(root, refresh: false, maxAgeSeconds: null);
            IReadOnlyList<ReviewerChoice> picked = quota.PickReviewers(plan, 1);

            Assert.False(plan.ProbeOk);
            Assert.NotNull(picked);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static SystemDoctorProbe NewDoctor() => new(
        new SystemGitProbe(),
        TestFiles.FileSystem,
        TestClocks.Real(),
        new FileShellPermissionSource(TestFiles.FileSystem));

    [Fact]
    public void SystemDoctorProbeNonRepositoryDirectoryIsNotGitWorkTree()
    {
        var root = NewTempDirectory();
        try
        {
            var result = NewDoctor().IsGitWorkTree(root);

            Assert.False(result);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void SystemDoctorProbeDirectoryWithoutBoardHasNoBoard()
    {
        var root = NewTempDirectory();
        try
        {
            var result = NewDoctor().HasBoard(root);

            Assert.False(result);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void SystemDoctorProbeMissingCommandResolvesToNull()
    {
        var command = "oc-fleet-missing-command-" + Guid.NewGuid().ToString("N");

        var result = NewDoctor().Which(command);

        Assert.Null(result);
    }

    [Fact]
    public void SystemDoctorProbeExistingFileExists()
    {
        var root = NewTempDirectory();
        try
        {
            var file = Path.Combine(root, "file.txt");
            File.WriteAllText(file, "x");

            var result = NewDoctor().FileExists(file);

            Assert.True(result);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void SystemDoctorProbeMissingFileDoesNotExist()
    {
        var root = NewTempDirectory();
        try
        {
            var result = NewDoctor().FileExists(Path.Combine(root, "missing"));

            Assert.False(result);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void SystemDoctorProbeLoadConfigReturnsConfig()
    {
        var root = NewTempDirectory();
        try
        {
            FleetConfig result = NewDoctor().LoadConfig(root);

            Assert.NotNull(result);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void SystemDoctorProbePlanCapacityReturnsPlan()
    {
        var root = NewTempDirectory();
        try
        {
            CapacityPlan result = NewDoctor().PlanCapacity(root, new FleetConfig());

            Assert.NotNull(result);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void FleetInitializerAdapterInitializesRealBoard()
    {
        using var repo = new TempRepo();

        InitResult result = new FleetInitializerAdapter(
            new SystemGitProbe(),
            TestFiles.FileSystem,
            TestClocks.Real()).Initialize(repo.Root, "main", 1, false);

        Assert.True(File.Exists(result.Board));
        Assert.Equal("main", result.BaseBranch);
        Assert.Equal(1, result.WipDoing);
    }

    [Fact]
    public void BoardAdaptersOpenAndForwardEveryPortMember()
    {
        using var repo = new TempRepo();
        _ = new FleetInitializerAdapter(
            new SystemGitProbe(),
            TestFiles.FileSystem,
            TestClocks.Real()).Initialize(repo.Root, "main", null, false);
        IBoard board = new FleetBoardSource(new FleetRootLocator(new SystemGitProbe(), TestFiles.FileSystem), TestBoards.Source(new SystemGitProbe())).Open(repo.Root);

        Assert.Equal(repo.Root, board.Root);
        FleetTask added = board.AddTask(new AddTaskRequest { Title = "First" });
        Assert.Equal("First", added.Title);

        Assert.Equal("unknown_task", Assert.Throws<FleetException>(
            () => board.Refine("T-9999", ready: false, new UpdateTaskRequest())).Code);
        Assert.Equal("unknown_task", Assert.Throws<FleetException>(
            () => board.AddDependency("T-9999", "T-9998")).Code);
        Assert.Single(board.ListTasks(status: null, ready: false, limit: null));
        Assert.Equal("unknown_task", Assert.Throws<FleetException>(
            () => board.GetTask("T-9999", includeReviews: false)).Code);
        Assert.NotNull(board.StatusSummary());
        Assert.Null(board.ClaimNext("worker", null, null));
        Assert.Equal("unknown_task", Assert.Throws<FleetException>(
            () => board.ClaimTask("T-9999", "worker", null, null)).Code);
        Assert.Equal("unknown_task", Assert.Throws<FleetException>(
            () => board.AttachSession("T-9999", "session")).Code);
        Assert.Equal("unknown_task", Assert.Throws<FleetException>(
            () => board.Heartbeat("T-9999", null)).Code);
        Assert.Equal("unknown_task", Assert.Throws<FleetException>(
            () => board.Checkpoint("T-9999", "note", string.Empty, extendLease: true)).Code);
        Assert.Equal("unknown_task", Assert.Throws<FleetException>(
            () => board.Handoff("T-9999", "note", "next")).Code);
        Assert.Equal("unknown_task", Assert.Throws<FleetException>(
            () => board.Submit("T-9999", string.Empty, head: null, string.Empty, [])).Code);
        Assert.Equal("unknown_task", Assert.Throws<FleetException>(
            () => board.RecordReview(
                "T-9999",
                "primary",
                ReviewVerdict.Approve,
                model: null,
                summary: string.Empty,
                findings: string.Empty,
                session: null)).Code);
        Assert.Equal("unknown_task", Assert.Throws<FleetException>(
            () => board.RecordVerification("T-9999", VerificationStatus.Pass, string.Empty, session: null)).Code);
        Assert.Equal("unknown_task", Assert.Throws<FleetException>(
            () => board.Finish("T-9999", string.Empty, degradedReview: null, force: false)).Code);
        Assert.Equal("nothing to integrate", board.Integrate(
            tasks: null,
            auto: false,
            test: null,
            promote: null,
            createConflictTasks: true).Message);
        Assert.NotNull(board.GarbageCollect(force: false, dryRun: true));
        Assert.Equal("unknown_task", Assert.Throws<FleetException>(
            () => board.BlockTask("T-9999", "reason")).Code);
        Assert.Equal("unknown_task", Assert.Throws<FleetException>(
            () => board.Unblock("T-9999")).Code);
        Assert.Equal("unknown_task", Assert.Throws<FleetException>(
            () => board.Retry("T-9999")).Code);
        Assert.NotNull(board.Recover());
        Assert.Empty(board.ListAssumptions());
        Assert.Equal("text", board.AddAssumption("text", string.Empty, taskId: null, reversible: true).Text);
        Assert.NotNull(board.Stats());
        Assert.False(string.IsNullOrWhiteSpace(board.Render("text")));
    }

    private static (int Code, string Output, string Error) RunMain(params string[] args)
    {
        lock (ConsoleGate)
        {
            TextWriter originalOutput = Console.Out;
            TextWriter originalError = Console.Error;
            using var output = new StringWriter();
            using var error = new StringWriter();
            try
            {
                Console.SetOut(output);
                Console.SetError(error);
                var code = Program.Main(args);
                return (code, output.ToString(), error.ToString());
            }
            finally
            {
                Console.SetOut(originalOutput);
                Console.SetError(originalError);
            }
        }
    }

    private static string NewTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "oc-fleet-cli-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static FleetTask MakeTask(
        string id = "T-0001",
        string title = "Test task",
        TaskStatus status = TaskStatus.Backlog,
        TaskSize size = TaskSize.S,
        TaskRisk risk = TaskRisk.Standard,
        string acceptance = "",
        IReadOnlyList<string>? touches = null,
        IReadOnlyList<string>? deps = null,
        string? worktree = null,
        string? branch = null,
        string? headSha = null,
        string? blockedReason = null,
        string checkpoint = "",
        IReadOnlyList<ReviewRecord>? reviews = null,
        IReadOnlyList<VerificationRecord>? verifications = null,
        int approvals = 0,
        int reviewCount = 0,
        bool verified = false,
        int attempts = 0) =>
        new()
        {
            Id = id,
            Title = title,
            Status = status,
            Priority = 50,
            Size = size,
            Risk = risk,
            ReviewCount = reviewCount,
            VerifyRequired = risk == TaskRisk.Risky,
            Iteration = 1,
            Acceptance = acceptance,
            Touches = touches ?? [],
            Deps = deps ?? [],
            Worktree = worktree,
            Branch = branch,
            HeadSha = headSha,
            BlockedReason = blockedReason,
            Checkpoint = checkpoint,
            Reviews = reviews,
            Verifications = verifications,
            Approvals = approvals,
            Verified = verified,
            Attempts = attempts,
            CreatedAt = "2026-01-01T00:00:00Z",
            UpdatedAt = "2026-01-01T00:00:00Z",
        };

    private static ReviewRecord MakeReview(long id, string summary) => new()
    {
        Id = id,
        TaskId = "T-0001",
        At = "2026-01-01T00:00:00Z",
        ModelFamily = "primary",
        Verdict = ReviewVerdict.Approve,
        Summary = summary,
    };

    private static VerificationRecord MakeVerification(long id, string evidence) => new()
    {
        Id = id,
        TaskId = "T-0001",
        At = "2026-01-01T00:00:00Z",
        Status = VerificationStatus.Pass,
        Evidence = evidence,
    };

    private static AssumptionRecord MakeAssumption(long id, string text) => new()
    {
        Id = id,
        At = "2026-01-01T00:00:00Z",
        Text = text,
    };

    private static StatsResult MakeStats(int total) => new()
    {
        Total = total,
        Counts = new StatusCounts(),
    };

    private static ReviewerChoice MakeChoice(string family, string model, string status) => new()
    {
        Family = family,
        Model = model,
        Status = status,
    };

    private static QuotaPlan MakeQuota(
        IReadOnlyList<ReviewerChoice>? smart = null,
        ReviewerChoice? fallback = null,
        IReadOnlyList<ReviewerChoice>? selected = null,
        string? reason = null) => new()
        {
            GeneratedAt = "2026-01-01T00:00:00Z",
            Smart = smart ?? [],
            Fallback = fallback,
            Selected = selected,
            Reason = reason,
        };

    private static BoardStatus MakeStatus(
        string? capacityReason = null,
        IReadOnlyList<string>? reasons = null,
        IReadOnlyList<InFlightTask>? inFlight = null) => new()
        {
            Root = "/fake/root",
            Counts = new StatusCounts(),
            Wip = new WipStatus(),
            Capacity = capacityReason is null
                ? null
                : new CapacityStatus { Mode = "auto", Reason = capacityReason },
            Reasons = reasons ?? [],
            InFlight = inFlight ?? [],
            GeneratedAt = "2026-01-01T00:00:00Z",
        };

    private static InFlightTask MakeInFlight(string? owner, string? leaseUntil) => new()
    {
        Id = "T-0001",
        Title = "Test task",
        Size = TaskSize.S,
        Owner = owner,
        LeaseUntil = leaseUntil,
    };

    private static CapacityPlan MakeCapacity(bool hardBlock = false, string reason = "ok") => new()
    {
        Mode = "auto",
        MaxTasks = 2,
        MaxLoad = 4,
        Load = 0,
        HardBlock = hardBlock,
        Reason = reason,
        Snapshot = new CapacitySnapshot
        {
            ProcessorCount = 4,
            MemoryBytes = 1,
            FreeDiskBytes = 1,
            TrackedFiles = 0,
        },
    };

    private sealed class Harness
    {
        public Harness()
        {
            Source = new FakeBoardSource(Board);
            Host = new CliHost(
                Console,
                Environment,
                Roots,
                Source,
                Initializer,
                Quota,
                Doctor,
                BackupQueries,
                BackupCommands);
        }

        public FakeConsole Console { get; } = new();

        public FakeEnvironment Environment { get; } = new();

        public FakeRoots Roots { get; } = new();

        public FakeBoard Board { get; } = new();

        public FakeInitializer Initializer { get; } = new();

        public FakeQuota Quota { get; } = new();

        public FakeDoctor Doctor { get; } = new();

        public FakeBackupQueries BackupQueries { get; } = new();

        public FakeBackupCommands BackupCommands { get; } = new();

        public FakeBoardSource Source { get; }

        public CliHost Host { get; }

        public int Run(params string[] args) => Host.Run(args);
    }

    private sealed class FakeConsole : ICliConsole
    {
        public List<string> Lines { get; } = [];

        public List<string> Errors { get; } = [];

        public Action<string>? OnWrite { get; set; }

        public string Output => string.Join(Environment.NewLine, Lines);

        public void WriteLine(string text)
        {
            OnWrite?.Invoke(text);
            Lines.Add(text);
        }

        public void WriteErrorLine(string text) => Errors.Add(text);
    }

    private sealed class FakeEnvironment : ICliEnvironment
    {
        public string CurrentDirectory { get; set; } = "/cwd";

        public string HomeDirectory { get; set; } = "/home/test";

        public Dictionary<string, string?> Variables { get; } = [with(StringComparer.Ordinal)];

        public HashSet<string> ExistingDirectories { get; } = [with(StringComparer.Ordinal)];

        public List<string?> DirectoryChecks { get; } = [];

        public string? GetEnvironmentVariable(string name) =>
            Variables.TryGetValue(name, out var value) ? value : null;

        public bool DirectoryExists(string? path)
        {
            DirectoryChecks.Add(path);
            return path is not null && ExistingDirectories.Contains(path);
        }
    }

    private sealed class FakeRoots : IRootLocator
    {
        public string Root { get; set; } = "/resolved";

        public List<string?> Calls { get; } = [];

        public string Find(string? explicitRoot)
        {
            Calls.Add(explicitRoot);
            return Root;
        }
    }

    private sealed class FakeBoardSource(IBoard board) : OcFleet.Cli.IBoardSource
    {
        public List<string?> Calls { get; } = [];

        public IBoard Open(string? explicitRoot)
        {
            Calls.Add(explicitRoot);
            return board;
        }
    }

    private sealed class FakeInitializer : IFleetInitializerPort
    {
        public InitResult Result { get; set; } = new()
        {
            Root = "/fake/root",
            Board = "/fake/root/.fleet/board.sqlite3",
            BaseBranch = "main",
            WipDoing = 0,
        };

        public string? LastRoot { get; private set; }

        public string? LastBaseBranch { get; private set; }

        public int? LastWip { get; private set; }

        public bool LastForce { get; private set; }

        public InitResult Initialize(string root, string? baseBranch, int? wipDoing, bool force)
        {
            LastRoot = root;
            LastBaseBranch = baseBranch;
            LastWip = wipDoing;
            LastForce = force;
            return Result;
        }
    }

    private sealed class FakeQuota : IQuotaPort
    {
        public QuotaPlan Plan { get; set; } = MakeQuota();

        public IReadOnlyList<ReviewerChoice> Picked { get; set; } = [];

        public string? LastRoot { get; private set; }

        public bool LastRefresh { get; private set; }

        public int? LastMaxAge { get; private set; }

        public int? LastCount { get; private set; }

        public QuotaPlan Probe(string root, bool refresh, int? maxAgeSeconds)
        {
            LastRoot = root;
            LastRefresh = refresh;
            LastMaxAge = maxAgeSeconds;
            return Plan;
        }

        public IReadOnlyList<ReviewerChoice> PickReviewers(QuotaPlan plan, int count)
        {
            LastCount = count;
            return Picked;
        }
    }

    private sealed class FakeDoctor : IDoctorPort
    {
        public bool GitWorkTree { get; set; } = true;

        public bool BoardExists { get; set; } = true;

        public string? WhichResult { get; set; } = "/usr/bin/opencode";

        public bool AgentExists { get; set; } = true;

        public FleetConfig Config { get; set; } = new();

        public CapacityPlan Capacity { get; set; } = MakeCapacity();

        public ShellRulesRead GlobalShell { get; set; } = ShellRulesRead.Missing;

        public ShellRulesRead WorkerShell { get; set; } = ShellRulesRead.Missing;

        public string? LastShellConfigDirectory { get; private set; }

        public ShellRulesRead ReadGlobalRules(string configDirectory)
        {
            LastShellConfigDirectory = configDirectory;
            return GlobalShell;
        }

        public ShellRulesRead ReadWorkerRules(string configDirectory) => WorkerShell;

        public string? LastFilePath { get; private set; }

        public string? LastConfigRoot { get; private set; }

        public string? LastCapacityRoot { get; private set; }

        public bool IsGitWorkTree(string root) => GitWorkTree;

        public bool HasBoard(string root) => BoardExists;

        public string? Which(string command) => WhichResult;

        public bool FileExists(string path)
        {
            LastFilePath = path;
            return AgentExists;
        }

        public FleetConfig LoadConfig(string root)
        {
            LastConfigRoot = root;
            return Config;
        }

        public CapacityPlan PlanCapacity(string root, FleetConfig config)
        {
            LastCapacityRoot = root;
            return Capacity;
        }
    }

    private sealed class FakeBackupQueries : IBackupQueryPort
    {
        public List<(string Root, string Archive, bool IncludeConfig)> Exports { get; } = [];

        public List<string> Verifications { get; } = [];

        public IReadOnlyList<string> VerifyWarnings { get; set; } = [];

        public IReadOnlyList<string> AttachmentPaths { get; set; } = [];

        public FleetException? ExportFailure { get; set; }

        public FleetException? VerifyFailure { get; set; }

        public ExportFleetResult Export(string root, string archive, bool includeConfig)
        {
            Exports.Add((root, archive, includeConfig));
            if (ExportFailure is not null)
            {
                throw ExportFailure;
            }

            return new ExportFleetResult
            {
                Archive = archive,
                Schema = FleetBackupFormat.Schema,
                Format = FleetBackupFormat.Format,
                IncludesConfig = includeConfig,
                Warnings = includeConfig ? [FleetBackupFormat.ConfigWarning] : [],
                Entries = [new BackupManifestEntry
                {
                    Path = FleetBackupFormat.BoardSnapshotPath,
                    ByteSize = 4,
                    Sha256 = new string('a', 64),
                }],
            };
        }

        public VerifyFleetResult Verify(string archive)
        {
            Verifications.Add(archive);
            if (VerifyFailure is not null)
            {
                throw VerifyFailure;
            }

            return new VerifyFleetResult
            {
                Archive = archive,
                Schema = FleetBackupFormat.Schema,
                Format = FleetBackupFormat.Format,
                Warnings = VerifyWarnings,
                Status = new BackupVerifyStatus
                {
                    Manifest = "valid",
                    Checksums = "valid",
                    Attachments = AttachmentPaths.Count == 0 ? "none" : "valid",
                },
                EntryCount = 1,
                Attachments = AttachmentPaths,
                Entries = [new BackupManifestEntry
                {
                    Path = FleetBackupFormat.BoardSnapshotPath,
                    ByteSize = 4,
                    Sha256 = new string('a', 64),
                }],
            };
        }
    }

    private sealed class FakeBackupCommands : IBackupCommandPort
    {
        public List<(string Root, string Archive)> Imports { get; } = [];

        public List<(string Root, string Archive)> Replaces { get; } = [];

        public FleetException? Failure { get; set; }

        public ImportFleetResult Import(string root, string archive)
        {
            Imports.Add((root, archive));
            if (Failure is not null)
            {
                throw Failure;
            }

            return Result(archive);
        }

        public ImportFleetResult Replace(string root, string archive)
        {
            Replaces.Add((root, archive));
            if (Failure is not null)
            {
                throw Failure;
            }

            return Result(archive);
        }

        private static ImportFleetResult Result(string archive) => new()
        {
            Archive = archive,
            Schema = FleetBackupFormat.Schema,
            Format = FleetBackupFormat.Format,
            Entries = [new BackupManifestEntry
            {
                Path = FleetBackupFormat.BoardSnapshotPath,
                ByteSize = 4,
                Sha256 = new string('a', 64),
            }],
        };
    }

    private sealed class FakeBoard : IBoard
    {
        public string Root { get; set; } = "/fake/root";

        public FleetTask Task { get; set; } = MakeTask();

        public FleetTask? ClaimNextResult { get; set; }

        public IReadOnlyList<FleetTask> Tasks { get; set; } = [];

        public BoardStatus Status { get; set; } = MakeStatus();

        public IntegrationResult Integration { get; set; } = new();

        public GcResult Gc { get; set; } = new();

        public IReadOnlyList<RecoveredTask> Recovered { get; set; } = [];

        public IReadOnlyList<AssumptionRecord> Assumptions { get; set; } = [];

        public AssumptionRecord Assumption { get; set; } = MakeAssumption(id: 1, text: "assumption");

        public StatsResult StatsValue { get; set; } = MakeStats(total: 0);

        public string Rendered { get; set; } = "board text";

        public List<string> Calls { get; } = [];

        public AddTaskRequest? LastAdd { get; private set; }

        public string? LastId { get; private set; }

        public bool? LastReady { get; private set; }

        public UpdateTaskRequest? LastUpdate { get; private set; }

        public string? LastDependsOn { get; private set; }

        public TaskStatus? LastStatusFilter { get; private set; }

        public bool? LastReadyFilter { get; private set; }

        public int? LastLimit { get; private set; }

        public bool? LastIncludeReviews { get; private set; }

        public string? LastOwner { get; private set; }

        public string? LastSession { get; private set; }

        public int? LastLease { get; private set; }

        public int? LastMinutes { get; private set; }

        public string? LastNote { get; private set; }

        public string? LastNext { get; private set; }

        public bool? LastExtendLease { get; private set; }

        public string? LastSummary { get; private set; }

        public string? LastHead { get; private set; }

        public string? LastEvidence { get; private set; }

        public string[]? LastTests { get; private set; }

        public string? LastFamily { get; private set; }

        public ReviewVerdict? LastVerdict { get; private set; }

        public string? LastModel { get; private set; }

        public string? LastFindings { get; private set; }

        public VerificationStatus? LastVerification { get; private set; }

        public string? LastDegradedReview { get; private set; }

        public bool? LastFinishForce { get; private set; }

        public IReadOnlyList<string>? LastIntegrateTasks { get; private set; }

        public bool? LastAuto { get; private set; }

        public string? LastTest { get; private set; }

        public bool? LastPromote { get; private set; }

        public bool? LastConflictTasks { get; private set; }

        public bool? LastGcForce { get; private set; }

        public bool? LastDryRun { get; private set; }

        public string? LastReason { get; private set; }

        public string? LastText { get; private set; }

        public string? LastWhy { get; private set; }

        public string? LastTaskId { get; private set; }

        public bool? LastReversible { get; private set; }

        public string? LastFormat { get; private set; }

        public FleetTask AddTask(AddTaskRequest request)
        {
            Calls.Add("add");
            LastAdd = request;
            return Task;
        }

        public FleetTask Refine(string id, bool ready, UpdateTaskRequest changes)
        {
            Calls.Add("refine");
            LastId = id;
            LastReady = ready;
            LastUpdate = changes;
            return Task;
        }

        public FleetTask AddDependency(string id, string dependsOn)
        {
            Calls.Add("dep");
            LastId = id;
            LastDependsOn = dependsOn;
            return Task;
        }

        public IReadOnlyList<FleetTask> ListTasks(TaskStatus? status, bool ready, int? limit)
        {
            Calls.Add("list");
            LastStatusFilter = status;
            LastReadyFilter = ready;
            LastLimit = limit;
            return Tasks;
        }

        public FleetTask GetTask(string id, bool includeReviews)
        {
            Calls.Add("show");
            LastId = id;
            LastIncludeReviews = includeReviews;
            return Task;
        }

        public BoardStatus StatusSummary()
        {
            Calls.Add("status");
            return Status;
        }

        public FleetTask? ClaimNext(string owner, string? session, int? leaseMinutes)
        {
            Calls.Add("claim-next");
            LastOwner = owner;
            LastSession = session;
            LastLease = leaseMinutes;
            return ClaimNextResult;
        }

        public FleetTask ClaimTask(string id, string owner, string? session, int? leaseMinutes)
        {
            Calls.Add("claim");
            LastId = id;
            LastOwner = owner;
            LastSession = session;
            LastLease = leaseMinutes;
            return Task;
        }

        public FleetTask AttachSession(string id, string session)
        {
            Calls.Add("attach");
            LastId = id;
            LastSession = session;
            return Task;
        }

        public FleetException? HeartbeatError { get; set; }

        public FleetTask Heartbeat(string id, int? minutes)
        {
            Calls.Add("heartbeat");
            if (HeartbeatError is not null)
            {
                throw HeartbeatError;
            }

            LastId = id;
            LastMinutes = minutes;
            return Task;
        }

        public FleetTask Checkpoint(string id, string note, string next, bool extendLease)
        {
            Calls.Add("checkpoint");
            LastId = id;
            LastNote = note;
            LastNext = next;
            LastExtendLease = extendLease;
            return Task;
        }

        public FleetTask Handoff(string id, string note, string next)
        {
            Calls.Add("handoff");
            LastId = id;
            LastNote = note;
            LastNext = next;
            return Task;
        }

        public FleetTask Submit(string id, string summary, string? head, string evidence, string[] tests)
        {
            Calls.Add("submit");
            LastId = id;
            LastSummary = summary;
            LastHead = head;
            LastEvidence = evidence;
            LastTests = tests;
            return Task;
        }

        public FleetTask RecordReview(
            string id,
            string family,
            ReviewVerdict verdict,
            string? model,
            string summary,
            string findings,
            string? session)
        {
            Calls.Add("review");
            LastId = id;
            LastFamily = family;
            LastVerdict = verdict;
            LastModel = model;
            LastSummary = summary;
            LastFindings = findings;
            LastSession = session;
            return Task;
        }

        public FleetTask RecordVerification(
            string id,
            VerificationStatus status,
            string evidence,
            string? session)
        {
            Calls.Add("verify");
            LastId = id;
            LastVerification = status;
            LastEvidence = evidence;
            LastSession = session;
            return Task;
        }

        public FleetTask Finish(string id, string summary, string? degradedReview, bool force)
        {
            Calls.Add("finish");
            LastId = id;
            LastSummary = summary;
            LastDegradedReview = degradedReview;
            LastFinishForce = force;
            return Task;
        }

        public IntegrationResult Integrate(
            IReadOnlyList<string>? tasks,
            bool auto,
            string? test,
            bool? promote,
            bool createConflictTasks)
        {
            Calls.Add("integrate");
            LastIntegrateTasks = tasks;
            LastAuto = auto;
            LastTest = test;
            LastPromote = promote;
            LastConflictTasks = createConflictTasks;
            return Integration;
        }

        public GcResult GarbageCollect(bool force, bool dryRun)
        {
            Calls.Add("gc");
            LastGcForce = force;
            LastDryRun = dryRun;
            return Gc;
        }

        public FleetTask BlockTask(string id, string reason)
        {
            Calls.Add("block");
            LastId = id;
            LastReason = reason;
            return Task;
        }

        public FleetTask Unblock(string id)
        {
            Calls.Add("unblock");
            LastId = id;
            return Task;
        }

        public FleetTask Retry(string id)
        {
            Calls.Add("retry");
            LastId = id;
            return Task;
        }

        public IReadOnlyList<RecoveredTask> Recover()
        {
            Calls.Add("recover");
            return Recovered;
        }

        public IReadOnlyList<AssumptionRecord> ListAssumptions()
        {
            Calls.Add("assume-list");
            return Assumptions;
        }

        public AssumptionRecord AddAssumption(string text, string why, string? taskId, bool reversible)
        {
            Calls.Add("assume-add");
            LastText = text;
            LastWhy = why;
            LastTaskId = taskId;
            LastReversible = reversible;
            return Assumption;
        }

        public StatsResult Stats()
        {
            Calls.Add("stats");
            return StatsValue;
        }

        public string Render(string format)
        {
            Calls.Add("board");
            LastFormat = format;
            return Rendered;
        }
    }

    private sealed class TempRepo : IDisposable
    {
        public TempRepo()
        {
            Root = Path.Combine(Path.GetTempPath(), "oc-fleet-cli-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            GitRunner.Ensure(Root, "init", "-q", "--initial-branch=main");
            GitRunner.Ensure(Root, "config", "user.email", "fleet@example.test");
            GitRunner.Ensure(Root, "config", "user.name", "Fleet Test");
            File.WriteAllText(Path.Combine(Root, "README.md"), "seed\n");
            GitRunner.Ensure(Root, "add", "README.md");
            GitRunner.Ensure(Root, "-c", "commit.gpgsign=false", "commit", "-q", "-m", "initial");
        }

        public string Root { get; }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Root, recursive: true);
            }
            catch (IOException)
            {
                // A leftover temporary repository is harmless.
            }
            catch (UnauthorizedAccessException)
            {
                // A leftover temporary repository is harmless.
            }
        }
    }
}
