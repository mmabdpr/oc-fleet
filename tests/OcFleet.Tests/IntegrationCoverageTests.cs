using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using OcFleet.Core;
using TaskStatus = OcFleet.Core.TaskStatus;

namespace OcFleet.Tests;

/// <summary>
/// Collaboration tests for the integration partial. The git CLI is replaced by
/// a narrow in-memory collaborator at the git/worktree boundary; the board,
/// SQLite context, and filesystem remain real.
/// </summary>
public sealed class IntegrationCoverageTests
{
    [Fact]
    public void IntegrateWithoutSelectionReturnsNothingToIntegrate()
    {
        using var harness = new BoardHarness();

        var result = harness.Board.Integrate();

        Assert.Equal("nothing to integrate", result.Message);
        Assert.Empty(result.Merged);
        Assert.Empty(result.Conflicts);
        Assert.Empty(harness.Git.Calls);
    }

    [Fact]
    public void IntegrateWithEmptyExplicitSelectionReturnsNothingToIntegrate()
    {
        using var harness = new BoardHarness();

        var result = harness.Board.Integrate([]);

        Assert.Equal("nothing to integrate", result.Message);
    }

    [Fact]
    public void IntegrateAutoSelectsDoneUnintegratedTasks()
    {
        using var harness = new BoardHarness();
        harness.CreateExistingIntegrationWorktree();
        harness.SeedTask("T-0001", branch: "fleet/T-0001");
        harness.SeedTask("T-0002", status: TaskStatus.Ready, branch: "fleet/T-0002");
        harness.SeedTask("T-0003", integratedAt: "2026-01-01T00:00:00Z", branch: "fleet/T-0003");
        harness.Git.RunHandler = MergeSuccess;

        var result = harness.Board.Integrate(auto: true);

        Assert.Equal("T-0001", Assert.Single(result.Merged).Id);
        Assert.Empty(result.Conflicts);
    }

    [Fact]
    public void IntegrateSkipsTasksThatAreNotDoneOrAlreadyIntegrated()
    {
        using var harness = new BoardHarness();
        harness.CreateExistingIntegrationWorktree();
        harness.SeedTask("T-0001", status: TaskStatus.Ready, branch: "fleet/T-0001");
        harness.SeedTask("T-0002", integratedAt: "2026-01-01T00:00:00Z", branch: "fleet/T-0002");
        harness.SeedTask("T-0003", branch: "fleet/T-0003");
        harness.Git.RunHandler = MergeSuccess;

        var result = harness.Board.Integrate(["T-0001", "T-0002", "T-0003"]);

        Assert.Equal("T-0003", Assert.Single(result.Merged).Id);
        Assert.Empty(result.Conflicts);
    }

    [Fact]
    public void IntegrateRejectsDirtyIntegrationWorktree()
    {
        using var harness = new BoardHarness();
        harness.CreateExistingIntegrationWorktree();
        harness.SeedTask("T-0001", branch: "fleet/T-0001");
        harness.Git.RunHandler = static (_, arguments) =>
            arguments[0] == "status"
                ? new GitResult(0, " M README.md", string.Empty)
                : new GitResult(0, string.Empty, string.Empty);

        var exception = Assert.Throws<FleetException>(() => harness.Board.Integrate(["T-0001"]));

        Assert.Equal("integration_error", exception.Code);
        Assert.Contains("is dirty", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void IntegrateCreatesResolverForMergeConflict()
    {
        using var harness = new BoardHarness();
        harness.CreateExistingIntegrationWorktree();
        harness.SeedTask("T-0001", branch: "fleet/T-0001", title: "conflicting task");
        harness.Git.RunHandler = (root, arguments) => arguments[0] switch
        {
            "merge" when arguments[1] == "--no-ff" => new GitResult(1, string.Empty, "conflict"),
            "merge" when arguments[1] == "--abort" => new GitResult(0, string.Empty, string.Empty),
            "diff" => new GitResult(0, "src/a.cs\nsrc/b.cs\n", string.Empty),
            _ => new GitResult(0, string.Empty, string.Empty),
        };

        var result = harness.Board.Integrate(["T-0001"], promote: true);

        var conflict = Assert.Single(result.Conflicts);
        Assert.Equal("T-0001", conflict.Id);
        Assert.Equal(["src/a.cs", "src/b.cs"], conflict.Files);
        Assert.NotNull(conflict.Resolver);
        Assert.Null(result.Test);
        Assert.Null(result.Promoted);

        var resolver = harness.Board.GetTask(conflict.Resolver!);
        Assert.Equal(TaskStatus.Ready, resolver.Status);
        Assert.Equal("T-0001", resolver.ParentId);
        Assert.Equal(["src/a.cs", "src/b.cs"], resolver.Touches);
        Assert.Equal(TaskStatus.Blocked, harness.Board.GetTask("T-0001").Status);
        Assert.Contains("merge conflict: src/a.cs, src/b.cs", harness.Board.GetTask("T-0001").BlockedReason, StringComparison.Ordinal);
    }

    [Fact]
    public void IntegrateReportsUnknownConflictFilesWithoutCreatingResolver()
    {
        using var harness = new BoardHarness();
        harness.CreateExistingIntegrationWorktree();
        harness.SeedTask("T-0001", branch: "fleet/T-0001");
        harness.Git.RunHandler = (root, arguments) => arguments[0] switch
        {
            "merge" when arguments[1] == "--no-ff" => new GitResult(1, string.Empty, "conflict"),
            "merge" when arguments[1] == "--abort" => new GitResult(0, string.Empty, string.Empty),
            "diff" => new GitResult(0, "\n", string.Empty),
            _ => new GitResult(0, string.Empty, string.Empty),
        };

        var result = harness.Board.Integrate(["T-0001"], createConflictTasks: false);

        var conflict = Assert.Single(result.Conflicts);
        Assert.Null(conflict.Resolver);
        Assert.Empty(conflict.Files!);
        Assert.Contains("merge conflict: unknown files", harness.Board.GetTask("T-0001").BlockedReason, StringComparison.Ordinal);

        harness.SeedTask("T-0002", branch: "fleet/T-0002");

        var withResolver = harness.Board.Integrate(["T-0002"], createConflictTasks: true);

        var resolved = Assert.Single(withResolver.Conflicts);
        Assert.NotNull(resolved.Resolver);
        Assert.Empty(resolved.Files!);
        Assert.Contains("Conflicted files: unknown", harness.Board.GetTask(resolved.Resolver!).Body, StringComparison.Ordinal);
    }

    [Fact]
    public void IntegrateBlocksTaskWhenTaskBranchIsMissing()
    {
        using var harness = new BoardHarness();
        harness.CreateExistingIntegrationWorktree();
        harness.SeedTask("T-0001", branch: "fleet/T-0001");
        harness.Git.RefExistsHandler = static (_, _) => false;

        var result = harness.Board.Integrate(["T-0001"]);

        var conflict = Assert.Single(result.Conflicts);
        Assert.Equal("T-0001", conflict.Id);
        Assert.Equal("integration branch fleet/T-0001 is missing", conflict.Reason);
        Assert.Null(conflict.Files);
        Assert.Equal(TaskStatus.Blocked, harness.Board.GetTask("T-0001").Status);
    }

    [Fact]
    public void IntegrateUsesConventionalBranchNameWhenTaskHasNoBranch()
    {
        using var harness = new BoardHarness();
        harness.CreateExistingIntegrationWorktree();
        harness.SeedTask("T-0001");
        string? reference = null;
        harness.Git.RefExistsHandler = (_, value) =>
        {
            reference = value;
            return true;
        };
        harness.Git.RunHandler = MergeSuccess;

        var result = harness.Board.Integrate(["T-0001"]);

        Assert.Single(result.Merged);
        Assert.Equal("fleet/T-0001", reference);
    }

    [Fact]
    public void IntegrateUsesExistingWorktreeRegisteredWithGitFile()
    {
        using var harness = new BoardHarness();
        harness.CreateExistingIntegrationWorktree(gitFile: true);
        harness.SeedTask("T-0001", branch: "fleet/T-0001");
        harness.Git.RunHandler = MergeSuccess;

        var result = harness.Board.Integrate(["T-0001"]);

        Assert.Equal(harness.IntegrationPath, result.IntegrationWorktree);
        Assert.Single(result.Merged);
    }

    [Fact]
    public void IntegrateRejectsExistingWorktreeWithoutIntegrationBranch()
    {
        using var harness = new BoardHarness();
        harness.CreateExistingIntegrationWorktree();
        harness.SeedTask("T-0001", branch: "fleet/T-0001");
        harness.Git.BranchExistsHandler = static (_, _) => false;

        var exception = Assert.Throws<FleetException>(() => harness.Board.Integrate(["T-0001"]));

        Assert.Equal("integration_error", exception.Code);
        Assert.Contains("branch fleet/integration is missing", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void IntegrateRejectsIntegrationPathThatIsNotAWorktree()
    {
        using var directoryHarness = new BoardHarness();
        Directory.CreateDirectory(directoryHarness.IntegrationPath);
        directoryHarness.SeedTask("T-0001", branch: "fleet/T-0001");

        var directoryException = Assert.Throws<FleetException>(
            () => directoryHarness.Board.Integrate(["T-0001"]));
        Assert.Contains("is not a worktree", directoryException.Message, StringComparison.Ordinal);

        using var fileHarness = new BoardHarness();
        Directory.CreateDirectory(Path.GetDirectoryName(fileHarness.IntegrationPath)!);
        File.WriteAllText(fileHarness.IntegrationPath, "not a worktree");
        fileHarness.SeedTask("T-0001", branch: "fleet/T-0001");

        var fileException = Assert.Throws<FleetException>(
            () => fileHarness.Board.Integrate(["T-0001"]));
        Assert.Contains("is not a worktree", fileException.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void IntegrateCreatesWorktreeForExistingIntegrationBranch()
    {
        using var harness = new BoardHarness();
        harness.SeedTask("T-0001", branch: "fleet/T-0001");
        harness.Git.BranchExistsHandler = static (_, branch) => branch == "fleet/integration";
        harness.Git.RunHandler = (root, arguments) => arguments[0] == "worktree"
            ? new GitResult(0, string.Empty, string.Empty)
            : MergeSuccess(root, arguments);

        var result = harness.Board.Integrate(["T-0001"]);

        Assert.Single(result.Merged);
        Assert.Contains(
            harness.Git.Calls,
            call => call.Arguments.SequenceEqual(
                ["worktree", "add", harness.IntegrationPath, "fleet/integration"]));
    }

    [Fact]
    public void IntegrateCreatesWorktreeFromRecordedBaseBranch()
    {
        using var harness = new BoardHarness();
        harness.SetMeta("base_branch", "develop");
        harness.SeedTask("T-0001", branch: "fleet/T-0001");
        harness.Git.BranchExistsHandler = static (_, _) => false;
        harness.Git.RefExistsHandler = static (_, _) => true;
        harness.Git.RunHandler = (root, arguments) => arguments[0] == "worktree"
            ? new GitResult(0, string.Empty, string.Empty)
            : MergeSuccess(root, arguments);

        _ = harness.Board.Integrate(["T-0001"]);

        Assert.Contains(
            harness.Git.Calls,
            call => call.Arguments.SequenceEqual(
                ["worktree", "add", "-b", "fleet/integration", harness.IntegrationPath, "develop"]));
    }

    [Fact]
    public void IntegrateCreatesWorktreeFromConfiguredBaseBranch()
    {
        using var harness = new BoardHarness(config => config.BaseBranch = "trunk");
        harness.SeedTask("T-0001", branch: "fleet/T-0001");
        harness.Git.BranchExistsHandler = static (_, _) => false;
        harness.Git.RefExistsHandler = static (_, _) => true;
        harness.Git.RunHandler = (root, arguments) => arguments[0] == "worktree"
            ? new GitResult(0, string.Empty, string.Empty)
            : MergeSuccess(root, arguments);

        _ = harness.Board.Integrate(["T-0001"]);

        Assert.Contains(
            harness.Git.Calls,
            call => call.Arguments.SequenceEqual(
                ["worktree", "add", "-b", "fleet/integration", harness.IntegrationPath, "trunk"]));
    }

    [Fact]
    public void IntegrateFallsBackToHeadWhenBaseBranchRefIsMissing()
    {
        using var harness = new BoardHarness(config => config.BaseBranch = null);
        harness.SeedTask("T-0001", branch: "fleet/T-0001");
        harness.Git.BranchExistsHandler = static (_, _) => false;
        harness.Git.RefExistsHandler = static (_, _) => false;
        harness.Git.RunHandler = (root, arguments) => arguments[0] == "worktree"
            ? new GitResult(0, string.Empty, string.Empty)
            : MergeSuccess(root, arguments);

        _ = harness.Board.Integrate(["T-0001"]);

        Assert.Contains(
            harness.Git.Calls,
            call => call.Arguments.SequenceEqual(
                ["worktree", "add", "-b", "fleet/integration", harness.IntegrationPath, "HEAD"]));
    }

    [Fact]
    public void IntegrateReportsWorktreeCreationFailure()
    {
        using var harness = new BoardHarness();
        harness.SeedTask("T-0001", branch: "fleet/T-0001");
        harness.Git.BranchExistsHandler = static (_, _) => false;
        harness.Git.RunHandler = (root, arguments) => arguments[0] == "worktree"
            ? new GitResult(1, string.Empty, "add failed")
            : MergeSuccess(root, arguments);

        var exception = Assert.Throws<FleetException>(() => harness.Board.Integrate(["T-0001"]));

        Assert.Equal("integration_error", exception.Code);
        Assert.Contains("cannot create integration worktree: add failed", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void IntegrateRunsTheTestThroughTheInjectedProcessPort()
    {
        var process = new RecordingProcessRunner(new ProcessResult(7, "out", "err"));
        using var harness = new BoardHarness(processes: process);
        harness.CreateExistingIntegrationWorktree();
        harness.SeedTask("T-0001", branch: "fleet/T-0001");
        harness.Git.RunHandler = MergeSuccess;

        var result = harness.Board.Integrate(["T-0001"], runTest: "dotnet test");

        Assert.NotNull(result.Test);
        Assert.Equal(7, result.Test!.ExitCode);
        var call = Assert.Single(process.ShellCalls);
        Assert.Equal("dotnet test", call.Command);
        Assert.Equal(harness.IntegrationPath, call.WorkingDirectory);
        Assert.Equal(120_000, call.TimeoutMilliseconds);
    }

    [Fact]
    public void IntegrateRunsExplicitTestAndTruncatesLongOutput()
    {
        using var harness = new BoardHarness(config => config.MaxOutputChars = 5);
        harness.CreateExistingIntegrationWorktree();
        harness.SeedTask("T-0001", branch: "fleet/T-0001");
        harness.Git.RunHandler = MergeSuccess;

        var result = harness.Board.Integrate(["T-0001"], runTest: "printf abcdefghij");

        Assert.NotNull(result.Test);
        Assert.Equal(0, result.Test!.ExitCode);
        Assert.Equal("fghij", result.Test.Output);
    }

    [Fact]
    public void IntegrateUsesConfiguredTestCommand()
    {
        using var harness = new BoardHarness(config => config.IntegrationTest = "printf ok");
        harness.CreateExistingIntegrationWorktree();
        harness.SeedTask("T-0001", branch: "fleet/T-0001");
        harness.Git.RunHandler = MergeSuccess;

        var result = harness.Board.Integrate(["T-0001"]);

        Assert.NotNull(result.Test);
        Assert.Equal("printf ok", result.Test!.Command);
        Assert.Equal("ok", result.Test.Output);
        Assert.Null(result.Promoted);
    }

    [Fact]
    public void IntegrateSkipsWhitespaceTestCommand()
    {
        using var harness = new BoardHarness(config => config.IntegrationTest = "   ");
        harness.CreateExistingIntegrationWorktree();
        harness.SeedTask("T-0001", branch: "fleet/T-0001");
        harness.Git.RunHandler = MergeSuccess;

        var result = harness.Board.Integrate(["T-0001"]);

        Assert.Single(result.Merged);
        Assert.Null(result.Test);
    }

    [Fact]
    public void IntegrateRecordsFailingTestAndSkipsPromotion()
    {
        using var harness = new BoardHarness(config => config.AutoPromoteLocal = true);
        harness.CreateExistingIntegrationWorktree();
        harness.SeedTask("T-0001", branch: "fleet/T-0001");
        harness.Git.RunHandler = MergeSuccess;

        var result = harness.Board.Integrate(["T-0001"], runTest: "exit 7", promote: true);

        Assert.NotNull(result.Test);
        Assert.Equal(7, result.Test!.ExitCode);
        Assert.Null(result.Promoted);
    }

    [Fact]
    public void IntegratePromotesWhenConfiguredAndChecksPass()
    {
        using var harness = new BoardHarness(config => config.AutoPromoteLocal = true);
        harness.CreateExistingIntegrationWorktree();
        harness.SeedTask("T-0001", branch: "fleet/T-0001");
        harness.Git.RunHandler = PromotionSuccess("promoted-sha");
        harness.Git.CurrentBranchHandler = static _ => "main";

        var result = harness.Board.Integrate(["T-0001"], runTest: "exit 0");

        Assert.NotNull(result.Promoted);
        Assert.True(result.Promoted!.Ok);
        Assert.Equal("promoted-sha", result.Promoted.Sha);
        Assert.Null(result.Promoted.Reason);
    }

    [Fact]
    public void IntegratePromotesAgainstRecordedBaseBranch()
    {
        using var harness = new BoardHarness(config => config.AutoPromoteLocal = true);
        harness.SetMeta("base_branch", "develop");
        harness.CreateExistingIntegrationWorktree();
        harness.SeedTask("T-0001", branch: "fleet/T-0001");
        harness.Git.RunHandler = PromotionSuccess("develop-sha");
        harness.Git.CurrentBranchHandler = static _ => "develop";

        var result = harness.Board.Integrate(["T-0001"], runTest: "exit 0");

        Assert.NotNull(result.Promoted);
        Assert.True(result.Promoted!.Ok);
    }

    [Fact]
    public void IntegratePromotesAgainstMainWhenNoBaseBranchIsConfigured()
    {
        using var harness = new BoardHarness(config =>
        {
            config.AutoPromoteLocal = true;
            config.BaseBranch = null;
        });
        harness.CreateExistingIntegrationWorktree();
        harness.SeedTask("T-0001", branch: "fleet/T-0001");
        harness.Git.RunHandler = PromotionSuccess("main-sha");
        harness.Git.CurrentBranchHandler = static _ => "main";

        var result = harness.Board.Integrate(["T-0001"], runTest: "exit 0");

        Assert.NotNull(result.Promoted);
        Assert.True(result.Promoted!.Ok);
    }

    [Fact]
    public void IntegrateSkipsPromotionWhenCheckoutIsOnAnotherBranch()
    {
        using var harness = new BoardHarness(config => config.AutoPromoteLocal = true);
        harness.CreateExistingIntegrationWorktree();
        harness.SeedTask("T-0001", branch: "fleet/T-0001");
        harness.Git.RunHandler = MergeSuccess;
        harness.Git.CurrentBranchHandler = static _ => "feature";

        var result = harness.Board.Integrate(["T-0001"], runTest: "exit 0");

        Assert.NotNull(result.Promoted);
        Assert.False(result.Promoted!.Ok);
        Assert.Contains("is on feature, not main", result.Promoted.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void IntegrateSkipsPromotionWhenCurrentBranchIsUnknown()
    {
        using var harness = new BoardHarness(config => config.AutoPromoteLocal = true);
        harness.CreateExistingIntegrationWorktree();
        harness.SeedTask("T-0001", branch: "fleet/T-0001");
        harness.Git.RunHandler = MergeSuccess;
        harness.Git.CurrentBranchHandler = static _ => null;

        var result = harness.Board.Integrate(["T-0001"], runTest: "exit 0");

        Assert.NotNull(result.Promoted);
        Assert.False(result.Promoted!.Ok);
        Assert.Contains("is on , not main", result.Promoted.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void IntegrateSkipsPromotionWhenBaseIsNotAncestor()
    {
        using var harness = new BoardHarness(config => config.AutoPromoteLocal = true);
        harness.CreateExistingIntegrationWorktree();
        harness.SeedTask("T-0001", branch: "fleet/T-0001");
        harness.Git.RunHandler = (root, arguments) => arguments[0] == "merge-base"
            ? new GitResult(1, string.Empty, "not ancestor")
            : MergeSuccess(root, arguments);
        harness.Git.CurrentBranchHandler = static _ => "main";

        var result = harness.Board.Integrate(["T-0001"], runTest: "exit 0");

        Assert.NotNull(result.Promoted);
        Assert.False(result.Promoted!.Ok);
        Assert.Contains("is not an ancestor of", result.Promoted.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void IntegrateReportsFastForwardFailure()
    {
        using var harness = new BoardHarness(config => config.AutoPromoteLocal = true);
        harness.CreateExistingIntegrationWorktree();
        harness.SeedTask("T-0001", branch: "fleet/T-0001");
        harness.Git.RunHandler = (root, arguments) => arguments[0] switch
        {
            "merge" when arguments[1] == "--no-ff" => new GitResult(0, string.Empty, string.Empty),
            "merge" when arguments[1] == "--ff-only" => new GitResult(1, string.Empty, "would overwrite local changes"),
            "merge-base" => new GitResult(0, string.Empty, string.Empty),
            "rev-parse" => new GitResult(0, "before-sha", string.Empty),
            _ => new GitResult(0, string.Empty, string.Empty),
        };
        harness.Git.CurrentBranchHandler = static _ => "main";

        var result = harness.Board.Integrate(["T-0001"], runTest: "exit 0");

        Assert.NotNull(result.Promoted);
        Assert.False(result.Promoted!.Ok);
        Assert.Equal("would overwrite local changes", result.Promoted.Reason);
        Assert.Equal("before-sha", result.Promoted.Sha);
    }

    [Fact]
    public void MergeOneMarksBlockedParentDoneWhenResolverBranchIsAncestor()
    {
        using var harness = new BoardHarness();
        harness.CreateExistingIntegrationWorktree();
        harness.SeedTask(
            "T-0000",
            status: TaskStatus.Blocked,
            branch: "fleet/T-0000",
            blockedReason: "merge conflict: README.md");
        harness.SeedTask("T-0001", branch: "fleet/T-0001", parentId: "T-0000");
        harness.Git.RunHandler = (root, arguments) => arguments[0] switch
        {
            "merge-base" => new GitResult(0, string.Empty, string.Empty),
            "rev-parse" => new GitResult(0, "resolver-sha", string.Empty),
            _ => new GitResult(0, string.Empty, string.Empty),
        };

        var result = harness.Board.Integrate(["T-0001"]);

        Assert.Equal("resolver-sha", Assert.Single(result.Merged).Sha);
        var parent = harness.ReadTask("T-0000")!;
        Assert.Equal(TaskStatus.Done, parent.Status);
        Assert.Equal("resolver-sha", parent.IntegrationSha);
        Assert.Null(parent.BlockedReason);
    }

    [Fact]
    public void MergeOneUsesParentBranchNameWhenParentHasNoBranch()
    {
        using var harness = new BoardHarness();
        harness.CreateExistingIntegrationWorktree();
        harness.SeedTask(
            "T-0000",
            status: TaskStatus.Blocked,
            blockedReason: "merge conflict: README.md");
        harness.SeedTask("T-0001", branch: "fleet/T-0001", parentId: "T-0000");
        harness.Git.RunHandler = (root, arguments) => arguments[0] == "merge-base"
            ? new GitResult(0, string.Empty, string.Empty)
            : MergeSuccess(root, arguments);

        _ = harness.Board.Integrate(["T-0001"]);

        Assert.Contains(
            harness.Git.Calls,
            call => call.Arguments.SequenceEqual(
                ["merge-base", "--is-ancestor", "fleet/T-0000", "HEAD"]));
        Assert.Equal(TaskStatus.Done, harness.ReadTask("T-0000")!.Status);
    }

    [Fact]
    public void MergeOneDoesNotUpdateParentWhenMergeBaseFails()
    {
        using var harness = new BoardHarness();
        harness.CreateExistingIntegrationWorktree();
        harness.SeedTask(
            "T-0000",
            status: TaskStatus.Blocked,
            branch: "fleet/T-0000",
            blockedReason: "merge conflict: README.md");
        harness.SeedTask("T-0001", branch: "fleet/T-0001", parentId: "T-0000");
        harness.Git.RunHandler = (root, arguments) => arguments[0] == "merge-base"
            ? new GitResult(1, string.Empty, "not ancestor")
            : MergeSuccess(root, arguments);

        var result = harness.Board.Integrate(["T-0001"]);

        Assert.Single(result.Merged);
        var parent = harness.ReadTask("T-0000")!;
        Assert.Equal(TaskStatus.Blocked, parent.Status);
        Assert.Equal("merge conflict: README.md", parent.BlockedReason);
        Assert.Null(parent.IntegrationSha);
    }

    [Fact]
    public void MergeOneDoesNotUpdateParentsThatAreNotBlockedForConflicts()
    {
        using var harness = new BoardHarness();
        harness.CreateExistingIntegrationWorktree();
        harness.SeedTask("T-0000", status: TaskStatus.Blocked, blockedReason: "obsolete per user");
        harness.SeedTask("T-0001", branch: "fleet/T-0001", parentId: "T-0000");
        harness.SeedTask("T-0002", status: TaskStatus.Ready);
        harness.SeedTask("T-0003", branch: "fleet/T-0003", parentId: "T-0002");
        harness.SeedTask("T-0004", status: TaskStatus.Blocked);
        harness.SeedTask("T-0005", branch: "fleet/T-0005", parentId: "T-0004");
        harness.Git.RunHandler = MergeSuccess;

        var result = harness.Board.Integrate(["T-0001", "T-0003", "T-0005"]);

        Assert.Equal(3, result.Merged.Count);
        Assert.Equal(TaskStatus.Blocked, harness.ReadTask("T-0000")!.Status);
        Assert.Equal(TaskStatus.Ready, harness.ReadTask("T-0002")!.Status);
        Assert.Equal(TaskStatus.Blocked, harness.ReadTask("T-0004")!.Status);
    }

    [Fact]
    public void MergeOneUsesEmptyShaWhenRevParseFails()
    {
        using var harness = new BoardHarness();
        harness.CreateExistingIntegrationWorktree();
        harness.SeedTask("T-0001", branch: "fleet/T-0001");
        harness.Git.RunHandler = (root, arguments) => arguments[0] == "rev-parse"
            ? new GitResult(1, string.Empty, "no head")
            : MergeSuccess(root, arguments);

        var result = harness.Board.Integrate(["T-0001"]);

        Assert.Equal(string.Empty, Assert.Single(result.Merged).Sha);
    }

    [Fact]
    public void GarbageCollectRemovesCleanIntegratedWorktrees()
    {
        using var harness = new BoardHarness();
        var path = harness.CreateWorktreeDirectory("T-0001");
        harness.SeedTask(
            "T-0001",
            worktree: path,
            integratedAt: "2026-01-01T00:00:00Z",
            branch: "fleet/T-0001");
        harness.Git.RunHandler = static (_, _) => new GitResult(0, string.Empty, string.Empty);

        var result = harness.Board.GarbageCollect();

        Assert.Equal(["T-0001"], result.Removed);
        Assert.Empty(result.Skipped);
        Assert.False(result.DryRun);
        Assert.Null(harness.ReadTask("T-0001")!.Worktree);
        Assert.Contains(
            harness.Git.Calls,
            call => call.Arguments.SequenceEqual(["branch", "-d", "fleet/T-0001"]));
        Assert.Contains(
            harness.Git.Calls,
            call => call.Arguments.SequenceEqual(["worktree", "prune"]));
    }

    [Fact]
    public void GarbageCollectSkipsDirtyWorktreeUnlessForced()
    {
        using var harness = new BoardHarness();
        var path = harness.CreateWorktreeDirectory("T-0001");
        harness.SeedTask(
            "T-0001",
            worktree: path,
            integratedAt: "2026-01-01T00:00:00Z");
        harness.Git.RunHandler = (root, arguments) => arguments[0] == "status"
            ? new GitResult(0, " M README.md", string.Empty)
            : new GitResult(0, string.Empty, string.Empty);

        var skipped = harness.Board.GarbageCollect();

        Assert.Equal("worktree is dirty", Assert.Single(skipped.Skipped).Reason);
        Assert.Empty(skipped.Removed);
        Assert.NotNull(harness.ReadTask("T-0001")!.Worktree);

        var forced = harness.Board.GarbageCollect(force: true);

        Assert.Equal(["T-0001"], forced.Removed);
        Assert.Null(harness.ReadTask("T-0001")!.Worktree);
        Assert.Contains(
            harness.Git.Calls,
            call => call.Arguments.SequenceEqual(["worktree", "remove", path, "--force"]));
    }

    [Fact]
    public void GarbageCollectReportsWorktreeRemovalFailure()
    {
        using var harness = new BoardHarness();
        var path = harness.CreateWorktreeDirectory("T-0001");
        harness.SeedTask(
            "T-0001",
            worktree: path,
            integratedAt: "2026-01-01T00:00:00Z");
        harness.Git.RunHandler = (root, arguments) => arguments[0] == "worktree"
            && arguments[1] == "remove"
            ? new GitResult(1, string.Empty, "cannot remove")
            : new GitResult(0, string.Empty, string.Empty);

        var result = harness.Board.GarbageCollect();

        Assert.Equal("cannot remove", Assert.Single(result.Skipped).Reason);
        Assert.Empty(result.Removed);
        Assert.NotNull(harness.ReadTask("T-0001")!.Worktree);
    }

    [Fact]
    public void GarbageCollectClearsMissingWorktreeDirectories()
    {
        using var harness = new BoardHarness();
        var path = Path.Combine(harness.Root, "missing", "T-0001");
        harness.SeedTask(
            "T-0001",
            worktree: path,
            integratedAt: "2026-01-01T00:00:00Z");

        var result = harness.Board.GarbageCollect();

        Assert.Empty(result.Removed);
        Assert.Empty(result.Skipped);
        Assert.Null(harness.ReadTask("T-0001")!.Worktree);
    }

    [Fact]
    public void GarbageCollectDryRunListsWithoutRemoving()
    {
        using var harness = new BoardHarness();
        var path = harness.CreateWorktreeDirectory("T-0001");
        harness.SeedTask(
            "T-0001",
            worktree: path,
            integratedAt: "2026-01-01T00:00:00Z");
        harness.Git.RunHandler = static (_, _) => new GitResult(0, string.Empty, string.Empty);

        var result = harness.Board.GarbageCollect(dryRun: true);

        Assert.True(result.DryRun);
        Assert.Equal(["T-0001"], result.Removed);
        Assert.NotNull(harness.ReadTask("T-0001")!.Worktree);
        Assert.DoesNotContain(
            harness.Git.Calls,
            call => call.Arguments.Count > 1
                    && call.Arguments[0] == "worktree"
                    && call.Arguments[1] == "remove");
    }

    [Fact]
    public void GarbageCollectToleratesTaskDeletedDuringRemoval()
    {
        using var harness = new BoardHarness();
        var path = harness.CreateWorktreeDirectory("T-0001");
        harness.SeedTask(
            "T-0001",
            worktree: path,
            integratedAt: "2026-01-01T00:00:00Z");
        harness.Git.RunHandler = (_, arguments) =>
        {
            if (arguments[0] == "status")
            {
                harness.DeleteTask("T-0001");
            }

            return new GitResult(0, string.Empty, string.Empty);
        };

        var result = harness.Board.GarbageCollect();

        Assert.Equal(["T-0001"], result.Removed);
        Assert.Null(harness.ReadTask("T-0001"));
    }

    [Fact]
    public void GarbageCollectDeletesConventionalBranchWhenTaskBranchIsUnset()
    {
        using var harness = new BoardHarness();
        var path = harness.CreateWorktreeDirectory("T-0001");
        harness.SeedTask(
            "T-0001",
            worktree: path,
            integratedAt: "2026-01-01T00:00:00Z");
        harness.Git.RunHandler = static (_, _) => new GitResult(0, string.Empty, string.Empty);

        _ = harness.Board.GarbageCollect();

        Assert.Contains(
            harness.Git.Calls,
            call => call.Arguments.SequenceEqual(["branch", "-d", "fleet/T-0001"]));
    }

    private static GitResult MergeSuccess(string root, IReadOnlyList<string> arguments) => arguments[0] switch
    {
        "rev-parse" => new GitResult(0, "merged-sha", string.Empty),
        _ => new GitResult(0, string.Empty, string.Empty),
    };

    private static Func<string, IReadOnlyList<string>, GitResult> PromotionSuccess(string sha) =>
        (root, arguments) => arguments[0] switch
        {
            "merge" when arguments[1] == "--no-ff" => new GitResult(0, string.Empty, string.Empty),
            "merge" when arguments[1] == "--ff-only" => new GitResult(0, string.Empty, string.Empty),
            "merge-base" => new GitResult(0, string.Empty, string.Empty),
            "rev-parse" => new GitResult(0, sha, string.Empty),
            _ => new GitResult(0, string.Empty, string.Empty),
        };

    private sealed class BoardHarness : IDisposable
    {
        private readonly FleetDbContextFactory _factory;

        public BoardHarness(Action<FleetConfig>? configure = null, IProcessRunner? processes = null)
        {
            Root = Path.Combine(
                Path.GetTempPath(),
                "oc-fleet-integration-coverage-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            Config = new FleetConfig
            {
                BaseBranch = "main",
                AutoPromoteLocal = false,
                IntegrationDir = ".fleet/integration",
            };
            configure?.Invoke(Config);
            _factory = new FleetDbContextFactory(Root, create: true);
            _factory.EnsureCreated();
            using (var database = _factory.Create())
            {
                database.SetMeta("next_task", "9000");
                database.SetMeta("current_iteration", "1");
                database.SaveChanges();
            }

            Git = new FakeGit();
            var deliveries = new FleetDeliveries(Root, TestClocks.Real(), TestFiles.FileSystem);
            Board = new FleetBoard(
                Root,
                _factory,
                TestClocks.Real(),
                Config,
                Git,
                new SystemDeliveryProcess(TestProcesses.Runner(), new SystemGitProbe()),
                processes ?? TestProcesses.Runner(),
                new DeliveryQueryHandler(deliveries),
                new DeliveryStateCommandHandler(deliveries),
                TestFiles.FileSystem);
        }

        public string Root { get; }

        public FleetConfig Config { get; }

        public FakeGit Git { get; }

        public FleetBoard Board { get; }

        public string IntegrationPath => Path.GetFullPath(Path.Combine(Root, Config.IntegrationDir));

        public void SeedTask(
            string id,
            TaskStatus status = TaskStatus.Done,
            string? branch = null,
            string? parentId = null,
            string? worktree = null,
            string? integratedAt = null,
            string? blockedReason = null,
            string title = "task")
        {
            using var database = _factory.Create();
            database.Tasks.Add(new TaskEntity
            {
                Id = id,
                Title = title,
                Status = status,
                Priority = 50,
                Size = TaskSize.S,
                Risk = TaskRisk.Standard,
                ReviewCount = 1,
                Iteration = 1,
                Acceptance = "done",
                TouchesJson = "[]",
                ParentId = parentId,
                Worktree = worktree,
                Branch = branch,
                BlockedReason = blockedReason,
                IntegratedAt = integratedAt,
                CreatedAt = "2026-01-01T00:00:00Z",
                UpdatedAt = "2026-01-01T00:00:00Z",
                CompletedAt = "2026-01-01T00:00:00Z",
            });
            database.SaveChanges();
        }

        public TaskEntity? ReadTask(string id)
        {
            using var database = _factory.Create();
            return database.Tasks.AsNoTracking().SingleOrDefault(task => task.Id == id);
        }

        public void DeleteTask(string id)
        {
            using var database = _factory.Create();
            var entity = database.Tasks.SingleOrDefault(task => task.Id == id);
            if (entity is null)
            {
                return;
            }

            database.Tasks.Remove(entity);
            database.SaveChanges();
        }

        public void SetMeta(string key, string value)
        {
            using var database = _factory.Create();
            database.SetMeta(key, value);
            database.SaveChanges();
        }

        public void CreateExistingIntegrationWorktree(bool gitFile = false)
        {
            Directory.CreateDirectory(IntegrationPath);
            var gitPath = Path.Combine(IntegrationPath, ".git");
            if (gitFile)
            {
                File.WriteAllText(gitPath, "gitdir: elsewhere\n");
            }
            else
            {
                Directory.CreateDirectory(gitPath);
            }
        }

        public string CreateWorktreeDirectory(string id)
        {
            var path = Path.Combine(Root, "worktrees", id);
            Directory.CreateDirectory(path);
            return path;
        }

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            try
            {
                Directory.Delete(Root, recursive: true);
            }
            catch (IOException)
            {
                // Best effort.
            }
            catch (UnauthorizedAccessException)
            {
                // Best effort.
            }
        }
    }

    private sealed class FakeGit : IGit
    {
        public Func<string, IReadOnlyList<string>, GitResult>? RunHandler { get; set; }

        public Func<string, string, bool> BranchExistsHandler { get; set; } = static (_, _) => true;

        public Func<string, string, bool> RefExistsHandler { get; set; } = static (_, _) => true;

        public Func<string, string?> CurrentBranchHandler { get; set; } = static _ => "main";

        public List<GitCall> Calls { get; } = [];

        public GitResult Run(string root, params string[] arguments)
        {
            Calls.Add(new GitCall(root, arguments));
            return RunHandler?.Invoke(root, arguments)
                   ?? new GitResult(0, string.Empty, string.Empty);
        }

        public string? Out(string root, IReadOnlyList<string> arguments, string? fallback = null)
        {
            var result = Run(root, [.. arguments]);
            return result.ExitCode == 0 ? result.StdOut : fallback;
        }

        public bool BranchExists(string root, string branch) => BranchExistsHandler(root, branch);

        public bool RefExists(string root, string reference) => RefExistsHandler(root, reference);

        public string? CurrentBranch(string root) => CurrentBranchHandler(root);

        public bool IsInsideWorkTree(string root) => true;

        public PathListing ListPaths(string root, int sampleLimit = 0, int timeoutMilliseconds = 60_000) =>
            new(0, []);
    }

    private sealed record GitCall(string Root, IReadOnlyList<string> Arguments);
}
