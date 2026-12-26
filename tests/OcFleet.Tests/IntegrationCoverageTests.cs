using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using OcFleet.Core;
using TaskStatus = OcFleet.Core.TaskStatus;

namespace OcFleet.Tests;

/// <summary>
/// Planning collaboration tests for the integration partial, pure GC planner
/// units, and a thin real-git GC boundary test. The git CLI is replaced by a
/// narrow in-memory collaborator at the git/worktree boundary; the board and
/// SQLite context remain real.
/// </summary>
public sealed class IntegrationCoverageTests
{
    [Fact]
    public void IntegrateWithoutSelectionReturnsNothingToIntegrate()
    {
        using var harness = new BoardHarness();

        IntegrationResult result = harness.Board.Integrate();

        Assert.Equal("nothing to integrate", result.Message);
        Assert.Empty(result.Merged);
        Assert.Empty(result.Conflicts);
        Assert.Empty(harness.Git.Calls);
    }

    [Fact]
    public void IntegrateWithEmptyExplicitSelectionReturnsNothingToIntegrate()
    {
        using var harness = new BoardHarness();

        IntegrationResult result = harness.Board.Integrate([]);

        Assert.Equal("nothing to integrate", result.Message);
    }

    [Fact]
    public void IntegrateAutoSelectsDoneUnintegratedTasks()
    {
        using var harness = new BoardHarness();
        harness.CreateExistingIntegrationWorktree();
        harness.SeedTask("T-0001", branch: "fleet/T-0001");
        harness.SeedTask("T-0002", status: TaskStatus.Ready, branch: "fleet/T-0002");
        harness.SeedTask("T-0003", branch: "fleet/T-0003", integratedAt: "2026-01-01T00:00:00Z");
        harness.Git.RunHandler = MergeSuccess;

        IntegrationResult result = harness.Board.Integrate(auto: true);

        Assert.Equal("T-0001", Assert.Single(result.Merged).Id);
        Assert.Empty(result.Conflicts);
    }

    [Fact]
    public void IntegrateSkipsTasksThatAreNotDoneOrAlreadyIntegrated()
    {
        using var harness = new BoardHarness();
        harness.CreateExistingIntegrationWorktree();
        harness.SeedTask("T-0001", status: TaskStatus.Ready, branch: "fleet/T-0001");
        harness.SeedTask("T-0002", branch: "fleet/T-0002", integratedAt: "2026-01-01T00:00:00Z");
        harness.SeedTask("T-0003", branch: "fleet/T-0003");
        harness.Git.RunHandler = MergeSuccess;

        IntegrationResult result = harness.Board.Integrate(["T-0001", "T-0002", "T-0003"]);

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

        FleetException exception = Assert.Throws<FleetException>(() => harness.Board.Integrate(["T-0001"]));

        Assert.Equal("integration_error", exception.Code);
        Assert.Contains("is dirty", exception.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test. One Integrate Act drives the
    // board through the fake git port and asserts the conflict report, the
    // blocked task state, and that no test or promotion runs after a conflict.
    [Fact]
    public void IntegrateConflictReportsConflictedFilesAndBlocksTask()
    {
        // Arrange
        using var harness = new BoardHarness();
        harness.CreateExistingIntegrationWorktree();
        harness.SeedTask("T-0001", branch: "fleet/T-0001", title: "conflicting task");
        harness.Git.RunHandler = ConflictGit;

        // Act
        IntegrationResult result = harness.Board.Integrate(["T-0001"], promote: true);

        // Assert
        IntegrationConflict conflict = Assert.Single(result.Conflicts);
        Assert.Equal("T-0001", conflict.Id);
        Assert.Equal(["src/a.cs", "src/b.cs"], conflict.Files);
        Assert.Null(result.Test);
        Assert.Null(result.Promoted);
        FleetTask task = harness.Board.GetTask("T-0001");
        Assert.Equal(TaskStatus.Blocked, task.Status);
        Assert.Contains("merge conflict: src/a.cs, src/b.cs", task.BlockedReason, StringComparison.Ordinal);
    }

    // Test kind: collaboration test. One Integrate Act drives the
    // board through the fake git port and the injected board store, asserting
    // the persisted resolver task created from the conflict-resolver message.
    [Fact]
    public void IntegrateCreatesResolverForMergeConflict()
    {
        // Arrange
        using var harness = new BoardHarness();
        harness.CreateExistingIntegrationWorktree();
        harness.SeedTask("T-0001", branch: "fleet/T-0001", title: "conflicting task");
        harness.Git.RunHandler = ConflictGit;

        // Act
        IntegrationResult result = harness.Board.Integrate(["T-0001"], promote: true, actor: "tester");

        // Assert
        IntegrationConflict conflict = Assert.Single(result.Conflicts);
        Assert.NotNull(conflict.Resolver);
        FleetTask resolver = harness.Board.GetTask(conflict.Resolver!);
        Assert.Equal("Resolve integration conflict for T-0001: conflicting task", resolver.Title);
        Assert.Equal(TaskStatus.Ready, resolver.Status);
        Assert.Equal("T-0001", resolver.ParentId);
        Assert.Equal(["src/a.cs", "src/b.cs"], resolver.Touches);
        Assert.Equal(TaskSize.S, resolver.Size);
        Assert.Equal(TaskRisk.Standard, resolver.Risk);
        Assert.Equal(50, resolver.Priority);
        Assert.Contains("Conflicted files: src/a.cs, src/b.cs", resolver.Body, StringComparison.Ordinal);
        Assert.Contains("`git -C " + harness.IntegrationPath + " status --porcelain`", resolver.Acceptance, StringComparison.Ordinal);
        Assert.Equal(["added:tester"], harness.ReadEventLog(resolver.Id));
    }

    // Test kind: collaboration test. One Integrate Act with an
    // unknown-conflict file list and resolver creation disabled drives the
    // board through the fake git port and asserts the reported outcome.
    [Fact]
    public void IntegrateReportsUnknownConflictFilesWithoutCreatingResolver()
    {
        // Arrange
        using var harness = new BoardHarness();
        harness.CreateExistingIntegrationWorktree();
        harness.SeedTask("T-0001", branch: "fleet/T-0001");
        harness.Git.RunHandler = UnknownConflictGit;

        // Act
        IntegrationResult result = harness.Board.Integrate(["T-0001"], createConflictTasks: false);

        // Assert
        IntegrationConflict conflict = Assert.Single(result.Conflicts);
        Assert.Null(conflict.Resolver);
        Assert.Empty(conflict.Files!);
        Assert.Contains("merge conflict: unknown files", harness.Board.GetTask("T-0001").BlockedReason, StringComparison.Ordinal);
    }

    // Test kind: collaboration test. One Integrate Act with an
    // unknown-conflict file list and resolver creation enabled drives the
    // board through the fake git port and asserts the persisted resolver body.
    [Fact]
    public void IntegrateCreatesResolverForUnknownConflictFiles()
    {
        // Arrange
        using var harness = new BoardHarness();
        harness.CreateExistingIntegrationWorktree();
        harness.SeedTask("T-0001", branch: "fleet/T-0001");
        harness.Git.RunHandler = UnknownConflictGit;

        // Act
        IntegrationResult withResolver = harness.Board.Integrate(["T-0001"], createConflictTasks: true);

        // Assert
        IntegrationConflict resolved = Assert.Single(withResolver.Conflicts);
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

        IntegrationResult result = harness.Board.Integrate(["T-0001"]);

        IntegrationConflict conflict = Assert.Single(result.Conflicts);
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

        IntegrationResult result = harness.Board.Integrate(["T-0001"]);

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

        IntegrationResult result = harness.Board.Integrate(["T-0001"]);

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

        FleetException exception = Assert.Throws<FleetException>(() => harness.Board.Integrate(["T-0001"]));

        Assert.Equal("integration_error", exception.Code);
        Assert.Contains("branch fleet/integration is missing", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void IntegrateRejectsIntegrationPathThatIsNotAWorktree()
    {
        using var directoryHarness = new BoardHarness();
        Directory.CreateDirectory(directoryHarness.IntegrationPath);
        directoryHarness.SeedTask("T-0001", branch: "fleet/T-0001");

        FleetException directoryException = Assert.Throws<FleetException>(
            () => directoryHarness.Board.Integrate(["T-0001"]));
        Assert.Contains("is not a worktree", directoryException.Message, StringComparison.Ordinal);

        using var fileHarness = new BoardHarness();
        Directory.CreateDirectory(Path.GetDirectoryName(fileHarness.IntegrationPath)!);
        File.WriteAllText(fileHarness.IntegrationPath, "not a worktree");
        fileHarness.SeedTask("T-0001", branch: "fleet/T-0001");

        FleetException fileException = Assert.Throws<FleetException>(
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

        IntegrationResult result = harness.Board.Integrate(["T-0001"]);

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

        FleetException exception = Assert.Throws<FleetException>(() => harness.Board.Integrate(["T-0001"]));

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

        IntegrationResult result = harness.Board.Integrate(["T-0001"], runTest: "dotnet test");

        Assert.NotNull(result.Test);
        Assert.Equal(7, result.Test!.ExitCode);
        ShellRunCall call = Assert.Single(process.ShellCalls);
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

        IntegrationResult result = harness.Board.Integrate(["T-0001"], runTest: "printf abcdefghij");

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

        IntegrationResult result = harness.Board.Integrate(["T-0001"]);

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

        IntegrationResult result = harness.Board.Integrate(["T-0001"]);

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

        IntegrationResult result = harness.Board.Integrate(["T-0001"], runTest: "exit 7", promote: true);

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

        IntegrationResult result = harness.Board.Integrate(["T-0001"], runTest: "exit 0");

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

        IntegrationResult result = harness.Board.Integrate(["T-0001"], runTest: "exit 0");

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

        IntegrationResult result = harness.Board.Integrate(["T-0001"], runTest: "exit 0");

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

        IntegrationResult result = harness.Board.Integrate(["T-0001"], runTest: "exit 0");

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

        IntegrationResult result = harness.Board.Integrate(["T-0001"], runTest: "exit 0");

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

        IntegrationResult result = harness.Board.Integrate(["T-0001"], runTest: "exit 0");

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
        harness.Git.RunHandler = (_, arguments) => arguments[0] switch
        {
            "merge" when arguments[1] == "--no-ff" => new GitResult(0, string.Empty, string.Empty),
            "merge" when arguments[1] == "--ff-only" => new GitResult(1, string.Empty, "would overwrite local changes"),
            "merge-base" => new GitResult(0, string.Empty, string.Empty),
            "rev-parse" => new GitResult(0, "before-sha", string.Empty),
            _ => new GitResult(0, string.Empty, string.Empty),
        };
        harness.Git.CurrentBranchHandler = static _ => "main";

        IntegrationResult result = harness.Board.Integrate(["T-0001"], runTest: "exit 0");

        Assert.NotNull(result.Promoted);
        Assert.False(result.Promoted!.Ok);
        Assert.Equal("would overwrite local changes", result.Promoted.Reason);
        Assert.Equal("before-sha", result.Promoted.Sha);
    }

    // Test kind: collaboration test. One Integrate Act drives the
    // board through the fake git port and the injected board store, asserting
    // the merged sha and the parent completion transition.
    [Fact]
    public void MergeOneMarksBlockedParentDoneWhenResolverBranchIsAncestor()
    {
        // Arrange
        using var harness = new BoardHarness();
        harness.CreateExistingIntegrationWorktree();
        harness.SeedTask(
            "T-0000",
            status: TaskStatus.Blocked,
            branch: "fleet/T-0000",
            blockedReason: "merge conflict: README.md");
        harness.SeedTask("T-0001", branch: "fleet/T-0001", parentId: "T-0000");
        harness.Git.RunHandler = (_, arguments) => arguments[0] switch
        {
            "merge-base" => new GitResult(0, string.Empty, string.Empty),
            "rev-parse" => new GitResult(0, "resolver-sha", string.Empty),
            _ => new GitResult(0, string.Empty, string.Empty),
        };

        // Act
        IntegrationResult result = harness.Board.Integrate(["T-0001"]);

        // Assert
        Assert.Equal("resolver-sha", Assert.Single(result.Merged).Sha);
        TaskEntity parent = harness.ReadTask("T-0000")!;
        Assert.Equal(TaskStatus.Done, parent.Status);
        Assert.Equal("resolver-sha", parent.IntegrationSha);
        Assert.Null(parent.BlockedReason);
    }

    // Test kind: collaboration test. One Integrate Act drives the
    // board through the fake git port and the injected board store, asserting
    // the parent merge-base query uses the conventional branch and completes
    // the parent.
    [Fact]
    public void MergeOneUsesParentBranchNameWhenParentHasNoBranch()
    {
        // Arrange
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

        // Act
        _ = harness.Board.Integrate(["T-0001"]);

        // Assert
        Assert.Contains(
            harness.Git.Calls,
            call => call.Arguments.SequenceEqual(
                ["merge-base", "--is-ancestor", "fleet/T-0000", "HEAD"]));
        Assert.Equal(TaskStatus.Done, harness.ReadTask("T-0000")!.Status);
    }

    // Test kind: collaboration test. One Integrate Act drives the
    // board through the fake git port and the injected board store, asserting
    // a failed merge-base check leaves the parent conflict block unchanged.
    [Fact]
    public void MergeOneDoesNotUpdateParentWhenMergeBaseFails()
    {
        // Arrange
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

        // Act
        IntegrationResult result = harness.Board.Integrate(["T-0001"]);

        // Assert
        Assert.Single(result.Merged);
        TaskEntity parent = harness.ReadTask("T-0000")!;
        Assert.Equal(TaskStatus.Blocked, parent.Status);
        Assert.Equal("merge conflict: README.md", parent.BlockedReason);
        Assert.Null(parent.IntegrationSha);
    }

    // Test kind: collaboration test. One Integrate Act drives the
    // board through the fake git port and the injected board store, asserting
    // parents that are not blocked for a merge conflict are left unchanged.
    [Fact]
    public void MergeOneDoesNotUpdateParentsThatAreNotBlockedForConflicts()
    {
        // Arrange
        using var harness = new BoardHarness();
        harness.CreateExistingIntegrationWorktree();
        harness.SeedTask("T-0000", status: TaskStatus.Blocked, blockedReason: "obsolete per user");
        harness.SeedTask("T-0001", branch: "fleet/T-0001", parentId: "T-0000");
        harness.SeedTask("T-0002", status: TaskStatus.Ready);
        harness.SeedTask("T-0003", branch: "fleet/T-0003", parentId: "T-0002");
        harness.SeedTask("T-0004", status: TaskStatus.Blocked);
        harness.SeedTask("T-0005", branch: "fleet/T-0005", parentId: "T-0004");
        harness.Git.RunHandler = MergeSuccess;

        // Act
        IntegrationResult result = harness.Board.Integrate(["T-0001", "T-0003", "T-0005"]);

        // Assert
        Assert.Equal(3, result.Merged.Count);
        Assert.Equal(TaskStatus.Blocked, harness.ReadTask("T-0000")!.Status);
        Assert.Equal(TaskStatus.Ready, harness.ReadTask("T-0002")!.Status);
        Assert.Equal(TaskStatus.Blocked, harness.ReadTask("T-0004")!.Status);
    }

    // Test kind: collaboration test. One Integrate Act drives the
    // board through the fake git port and the injected board store, asserting
    // a failed rev-parse persists the empty integration sha.
    [Fact]
    public void MergeOneUsesEmptyShaWhenRevParseFails()
    {
        // Arrange
        using var harness = new BoardHarness();
        harness.CreateExistingIntegrationWorktree();
        harness.SeedTask("T-0001", branch: "fleet/T-0001");
        harness.Git.RunHandler = (root, arguments) => arguments[0] == "rev-parse"
            ? new GitResult(1, string.Empty, "no head")
            : MergeSuccess(root, arguments);

        // Act
        IntegrationResult result = harness.Board.Integrate(["T-0001"]);

        // Assert
        Assert.Equal(string.Empty, Assert.Single(result.Merged).Sha);
        Assert.Equal(string.Empty, harness.ReadTask("T-0001")!.IntegrationSha);
    }

    // Test kind: state-based unit test of the pure GC decision table.
    [Fact]
    public void GcPlannerRemovesACleanIntegratedWorktree()
    {
        // Arrange
        var worktree = Path.Combine("worktrees", "T-0001");

        // Act
        GcStep step = GcPlanner.Decide(
            "T-0001",
            worktree,
            "fleet/T-0001",
            directoryExists: true,
            status: string.Empty,
            force: false,
            dryRun: false);

        // Assert
        Assert.Equal(GcStepKind.Remove, step.Kind);
        Assert.True(step.Removed);
        Assert.Equal("fleet/T-0001", step.Branch);
        Assert.Equal(["worktree", "remove", worktree], step.RemoveArguments);
        Assert.Null(step.SkipReason);
    }

    // Test kind: state-based unit test of the pure GC decision table.
    [Fact]
    public void GcPlannerSkipsADirtyWorktreeWithoutForce()
    {
        // Arrange
        var worktree = Path.Combine("worktrees", "T-0001");

        // Act
        GcStep step = GcPlanner.Decide(
            "T-0001",
            worktree,
            "fleet/T-0001",
            directoryExists: true,
            status: " M README.md",
            force: false,
            dryRun: false);

        // Assert
        Assert.Equal(GcStepKind.Skip, step.Kind);
        Assert.Equal("worktree is dirty", step.SkipReason);
        Assert.False(step.Removed);
        Assert.Empty(step.RemoveArguments);
    }

    // Test kind: state-based unit test of the pure GC decision table.
    [Fact]
    public void GcPlannerRemovesADirtyWorktreeWithForce()
    {
        // Arrange
        var worktree = Path.Combine("worktrees", "T-0001");

        // Act
        GcStep step = GcPlanner.Decide(
            "T-0001",
            worktree,
            "fleet/T-0001",
            directoryExists: true,
            status: " M README.md",
            force: true,
            dryRun: false);

        // Assert
        Assert.Equal(GcStepKind.Remove, step.Kind);
        Assert.Equal(["worktree", "remove", worktree, "--force"], step.RemoveArguments);
        Assert.Null(step.SkipReason);
    }

    // Test kind: state-based unit test of the pure GC decision table.
    [Fact]
    public void GcPlannerClearsAMissingWorktreeWithoutGitRemoval()
    {
        // Arrange
        var worktree = Path.Combine("worktrees", "T-0001");

        // Act
        GcStep step = GcPlanner.Decide(
            "T-0001",
            worktree,
            "fleet/T-0001",
            directoryExists: false,
            status: null,
            force: false,
            dryRun: false);

        // Assert
        Assert.Equal(GcStepKind.Clear, step.Kind);
        Assert.Empty(step.RemoveArguments);
        Assert.False(step.Removed);
        Assert.Null(step.SkipReason);
    }

    // Test kind: state-based unit test of the pure GC decision table.
    [Fact]
    public void GcPlannerReportsOnlyDuringADryRun()
    {
        // Arrange
        var worktree = Path.Combine("worktrees", "T-0001");

        // Act
        GcStep step = GcPlanner.Decide(
            "T-0001",
            worktree,
            "fleet/T-0001",
            directoryExists: true,
            status: string.Empty,
            force: false,
            dryRun: true);

        // Assert
        Assert.Equal(GcStepKind.ReportOnly, step.Kind);
        Assert.True(step.Removed);
        Assert.Empty(step.RemoveArguments);
        Assert.Null(step.SkipReason);
    }

    // Test kind: state-based unit test of the pure GC decision table.
    [Fact]
    public void GcPlannerRecordsARemovalFailureAsSkipped()
    {
        // Arrange
        var worktree = Path.Combine("worktrees", "T-0001");
        GcStep step = GcPlanner.Decide(
            "T-0001",
            worktree,
            "fleet/T-0001",
            directoryExists: true,
            status: string.Empty,
            force: false,
            dryRun: false);

        // Act
        GcStep outcome = GcPlanner.AfterRemoval(step, new GitResult(1, string.Empty, "cannot remove"));

        // Assert
        Assert.Equal(GcStepKind.Skip, outcome.Kind);
        Assert.Equal("cannot remove", outcome.SkipReason);
        Assert.False(outcome.Removed);
    }

    // Test kind: state-based unit test of the pure GC decision table.
    [Fact]
    public void GcPlannerToleratesATaskDeletedDuringRemoval()
    {
        // Arrange
        const bool taskExists = false;
        const bool log = true;

        // Act
        GcClearDecision decision = GcPlanner.Clear(taskExists, log);

        // Assert
        Assert.False(decision.PersistWorktree);
        Assert.False(decision.LogEvent);
    }

    // Test kind: state-based unit test of the pure GC decision table.
    [Fact]
    public void GcPlannerFallsBackToTheConventionalBranchWhenTaskBranchIsUnset()
    {
        // Arrange
        var worktree = Path.Combine("worktrees", "T-0001");

        // Act
        GcStep step = GcPlanner.Decide(
            "T-0001",
            worktree,
            branch: null,
            directoryExists: true,
            status: string.Empty,
            force: false,
            dryRun: false);

        // Assert
        Assert.Equal(GcStepKind.Remove, step.Kind);
        Assert.Equal("fleet/T-0001", step.Branch);
    }

    // Test kind: collaboration test. One GarbageCollect Act drives
    // the board against recording git and filesystem ports; mixed rows cover
    // clear, dirty skip, remove success, removal failure, task deletion, and
    // branch fallback in row order.
    [Fact]
    public void GarbageCollectSendsExactGitAndFilesystemMessagesThroughRecordingPorts()
    {
        // Arrange
        var files = new RecordingFileSystem();
        using var harness = new BoardHarness(fileSystem: files);
        var missing = Path.Combine(harness.Root, "missing", "T-0001");
        var dirty = harness.CreateWorktreeDirectory("T-0002");
        var clean = harness.CreateWorktreeDirectory("T-0003");
        var failing = harness.CreateWorktreeDirectory("T-0004");
        var deleted = harness.CreateWorktreeDirectory("T-0005");
        harness.SeedTask("T-0001", worktree: missing, integratedAt: "2026-01-01T00:00:00Z");
        harness.SeedTask(
            "T-0002",
            branch: "fleet/T-0002",
            worktree: dirty,
            integratedAt: "2026-01-01T00:00:00Z");
        harness.SeedTask("T-0003", worktree: clean, integratedAt: "2026-01-01T00:00:00Z");
        harness.SeedTask(
            "T-0004",
            branch: "fleet/T-0004",
            worktree: failing,
            integratedAt: "2026-01-01T00:00:00Z");
        harness.SeedTask(
            "T-0005",
            branch: "fleet/custom",
            worktree: deleted,
            integratedAt: "2026-01-01T00:00:00Z");
        harness.Git.RunHandler = (root, arguments) =>
        {
            if (arguments[0] == "status")
            {
                if (root == dirty)
                {
                    return new GitResult(0, " M README.md", string.Empty);
                }

                if (root == deleted)
                {
                    harness.DeleteTask("T-0005");
                }

                return new GitResult(0, string.Empty, string.Empty);
            }

            return arguments[0] == "worktree"
                   && arguments[1] == "remove"
                   && arguments[2] == failing
                ? new GitResult(1, string.Empty, "cannot remove")
                : new GitResult(0, string.Empty, string.Empty);
        };
        files.Calls.Clear();
        harness.Git.Calls.Clear();

        // Act
        GcResult result = harness.Board.GarbageCollect(actor: "tester");

        // Assert
        Assert.False(result.DryRun);
        Assert.Equal(["T-0003", "T-0005"], result.Removed);
        Assert.Collection(
            result.Skipped,
            skip =>
            {
                Assert.Equal("T-0002", skip.Id);
                Assert.Equal("worktree is dirty", skip.Reason);
            },
            skip =>
            {
                Assert.Equal("T-0004", skip.Id);
                Assert.Equal("cannot remove", skip.Reason);
            });
        Assert.Equal(
            new[]
            {
                $"directory-exists:{missing}",
                $"directory-exists:{dirty}",
                $"directory-exists:{clean}",
                $"directory-exists:{failing}",
                $"directory-exists:{deleted}",
            },
            files.Calls);
        var expectedGitCalls = new (string Root, string[] Arguments)[]
        {
            (dirty, ["status", "--porcelain"]),
            (clean, ["status", "--porcelain"]),
            (harness.Root, ["worktree", "remove", clean]),
            (harness.Root, ["branch", "-d", "fleet/T-0003"]),
            (failing, ["status", "--porcelain"]),
            (harness.Root, ["worktree", "remove", failing]),
            (deleted, ["status", "--porcelain"]),
            (harness.Root, ["worktree", "remove", deleted]),
            (harness.Root, ["branch", "-d", "fleet/custom"]),
            (harness.Root, ["worktree", "prune"]),
        };
        Assert.Equal(expectedGitCalls.Length, harness.Git.Calls.Count);
        for (var index = 0; index < expectedGitCalls.Length; index++)
        {
            Assert.Equal(expectedGitCalls[index].Root, harness.Git.Calls[index].Root);
            Assert.Equal(expectedGitCalls[index].Arguments, harness.Git.Calls[index].Arguments);
        }

        Assert.Null(harness.ReadTask("T-0001")!.Worktree);
        Assert.NotNull(harness.ReadTask("T-0002")!.Worktree);
        Assert.Null(harness.ReadTask("T-0003")!.Worktree);
        Assert.NotNull(harness.ReadTask("T-0004")!.Worktree);
        Assert.Null(harness.ReadTask("T-0005"));
        Assert.Empty(harness.ReadEventLog("T-0001"));
        Assert.Equal(["gc:tester"], harness.ReadEventLog("T-0003"));
    }

    // Test kind: thin real-git boundary test of the GC adapter.
    [Fact]
    public void GcAdapterRemovesWorktreeAndDeletesBranchAtTheRealGitBoundary()
    {
        // Arrange
        using var repo = new GitBoundaryFixture();
        const string branch = "fleet/T-0001";
        var worktree = repo.CreateWorktree(branch);
        var git = new SystemGitProbe();
        var adapter = new GcGitAdapter(git, repo.Root);
        GcStep step = GcPlanner.Decide(
            "T-0001",
            worktree,
            branch,
            directoryExists: true,
            status: string.Empty,
            force: false,
            dryRun: false);

        // Act
        GitResult result = adapter.RemoveWorktreeAndBranch(step);

        // Assert
        Assert.Equal(0, result.ExitCode);
        Assert.False(Directory.Exists(worktree));
        Assert.False(git.BranchExists(repo.Root, branch));
    }

    private static GitResult MergeSuccess(string root, IReadOnlyList<string> arguments) => arguments[0] switch
    {
        "rev-parse" => new GitResult(0, "merged-sha", string.Empty),
        _ => new GitResult(0, string.Empty, string.Empty),
    };

    private static GitResult ConflictGit(string root, IReadOnlyList<string> arguments) => arguments[0] switch
    {
        "merge" when arguments[1] == "--no-ff" => new GitResult(1, string.Empty, "conflict"),
        "merge" when arguments[1] == "--abort" => new GitResult(0, string.Empty, string.Empty),
        "diff" => new GitResult(0, "src/a.cs\nsrc/b.cs\n", string.Empty),
        _ => new GitResult(0, string.Empty, string.Empty),
    };

    private static GitResult UnknownConflictGit(string root, IReadOnlyList<string> arguments) => arguments[0] switch
    {
        "merge" when arguments[1] == "--no-ff" => new GitResult(1, string.Empty, "conflict"),
        "merge" when arguments[1] == "--abort" => new GitResult(0, string.Empty, string.Empty),
        "diff" => new GitResult(0, "\n", string.Empty),
        _ => new GitResult(0, string.Empty, string.Empty),
    };

    private static Func<string, IReadOnlyList<string>, GitResult> PromotionSuccess(string sha) =>
        (_, arguments) => arguments[0] switch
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

        public BoardHarness(
            Action<FleetConfig>? configure = null,
            IProcessRunner? processes = null,
            IFleetFileSystem? fileSystem = null)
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
            using (FleetDbContext database = _factory.Create())
            {
                database.SetMeta("next_task", "9000");
                database.SetMeta("current_iteration", "1");
                database.SaveChanges();
            }

            Git = new FakeGit();
            FileSystem = fileSystem ?? TestFiles.FileSystem;
            var deliveries = new FleetDeliveries(Root, TestClocks.Real(), FileSystem);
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
                FileSystem);
        }

        public string Root { get; }

        public IFleetFileSystem FileSystem { get; }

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
            using FleetDbContext database = _factory.Create();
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
            using FleetDbContext database = _factory.Create();
            return database.Tasks.AsNoTracking().SingleOrDefault(task => task.Id == id);
        }

        public string[] ReadEventLog(string taskId)
        {
            using FleetDbContext database = _factory.Create();
            return database.Events
                .AsNoTracking()
                .Where(item => item.TaskId == taskId)
                .OrderBy(item => item.Id)
                .Select(item => $"{item.Kind}:{item.Actor}")
                .ToArray();
        }

        public void DeleteTask(string id)
        {
            using FleetDbContext database = _factory.Create();
            TaskEntity? entity = database.Tasks.SingleOrDefault(task => task.Id == id);
            if (entity is null)
            {
                return;
            }

            database.Tasks.Remove(entity);
            database.SaveChanges();
        }

        public void SetMeta(string key, string value)
        {
            using FleetDbContext database = _factory.Create();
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
            GitResult result = Run(root, [.. arguments]);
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

    private sealed class GitBoundaryFixture : IDisposable
    {
        public GitBoundaryFixture()
        {
            TempRoot = Path.Combine(
                Path.GetTempPath(),
                "oc-fleet-gc-boundary-" + Guid.NewGuid().ToString("N"));
            Root = Path.Combine(TempRoot, "repo");
            Directory.CreateDirectory(Root);
            GitRunner.Ensure(Root, "init", "-q", "--initial-branch=main");
            GitRunner.Ensure(Root, "config", "user.email", "fleet@example.test");
            GitRunner.Ensure(Root, "config", "user.name", "Fleet Test");
            GitRunner.Ensure(Root, "config", "commit.gpgsign", "false");
            File.WriteAllText(Path.Combine(Root, "README.md"), "gc boundary\n");
            GitRunner.Ensure(Root, "add", "README.md");
            GitRunner.Ensure(Root, "-c", "commit.gpgsign=false", "commit", "-q", "-m", "initial");
        }

        public string TempRoot { get; }

        public string Root { get; }

        public string CreateWorktree(string branch)
        {
            var path = Path.Combine(TempRoot, "worktrees", branch.Replace('/', '-'));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            GitRunner.Ensure(Root, "worktree", "add", "-q", "-b", branch, path, "main");
            return path;
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(TempRoot, recursive: true);
            }
            catch (IOException)
            {
                // Best effort cleanup.
            }
            catch (UnauthorizedAccessException)
            {
                // Best effort cleanup.
            }
        }
    }
}

/// <summary>
/// State-based unit tables for the pure conflict-resolver factory and its
/// parent-completion rules. No collaborator or external boundary is involved.
/// </summary>
public sealed class ConflictResolverFactoryTests
{
    public static TheoryData<string[], string?, string, string> CreateTaskRows => new()
    {
        { ["src/a.cs", "src/b.cs"], "fleet/T-0001", "fleet/T-0001", "src/a.cs, src/b.cs" },
        { [], "fleet/T-0001", "fleet/T-0001", "unknown" },
        { ["README.md"], null, "fleet/T-0001", "README.md" },
    };

    public static TheoryData<string[], string> BlockedReasonRows => new()
    {
        { ["src/a.cs", "src/b.cs"], "merge conflict: src/a.cs, src/b.cs" },
        { [], "merge conflict: unknown files" },
    };

    // Test kind: state-based unit table. Exercises both conflict
    // file branches and both task-branch branches of the resolver task factory
    // and asserts the exact AddTaskRequest output.
    [Theory]
    [MemberData(nameof(CreateTaskRows))]
    public void CreateTaskReturnsTheExactResolverTaskRequest(
        string[] files,
        string? branch,
        string expectedBranch,
        string expectedFiles)
    {
        // Arrange
        FleetTask task = NewTask("T-0001", title: "conflicting task", branch: branch, priority: 70);
        var expectedBody = $"""
            Integration of `{expectedBranch}` into `fleet/integration` conflicted.

            Conflicted files: {expectedFiles}

            Merge or rebase the task branch onto the integration branch, resolve the
            conflict, run the acceptance checks, and submit the resolution.
            """;

        // Act
        AddTaskRequest request = ConflictResolverFactory.CreateTask(
            task,
            integrationBranch: "fleet/integration",
            integrationPath: "integration-wt",
            files,
            actor: "worker");

        // Assert
        Assert.Equal("Resolve integration conflict for T-0001: conflicting task", request.Title);
        Assert.Equal(expectedBody, request.Body);
        Assert.Equal(
            "`git -C integration-wt status --porcelain` is clean and the integration branch contains T-0001",
            request.Acceptance);
        Assert.Equal(files, request.Touches);
        Assert.Equal(TaskSize.S, request.Size);
        Assert.Equal(TaskRisk.Standard, request.Risk);
        Assert.Equal(70, request.Priority);
        Assert.Null(request.Iteration);
        Assert.Equal("T-0001", request.ParentId);
        Assert.Null(request.DependsOn);
        Assert.Null(request.ReviewCount);
        Assert.Null(request.VerifyRequired);
        Assert.True(request.Ready);
        Assert.Equal("worker", request.Actor);
    }

    // Test kind: state-based unit table. Pins both branches of the
    // task-branch fallback used by conflict reporting and resolver creation.
    [Theory]
    [InlineData("fleet/custom", "fleet/custom")]
    [InlineData(null, "fleet/T-0001")]
    public void TaskBranchUsesTaskBranchOrConventionalFallback(string? branch, string expected)
    {
        // Arrange
        FleetTask task = NewTask("T-0001", branch: branch);

        // Act
        var actual = ConflictResolverFactory.TaskBranch(task);

        // Assert
        Assert.Equal(expected, actual);
    }

    // Test kind: state-based unit table. Pins the exact blocked
    // reason for listed conflict files and for an unknown file list.
    [Theory]
    [MemberData(nameof(BlockedReasonRows))]
    public void BlockedReasonNamesConflictFilesOrUnknownFiles(string[] files, string expected)
    {
        // Arrange
        // The conflict file list and expected reason come from the table row.

        // Act
        var reason = ConflictResolverFactory.BlockedReason(files);

        // Assert
        Assert.Equal(expected, reason);
    }

    // Test kind: state-based unit table. Covers a missing parent,
    // an explicit parent branch, and the conventional parent branch fallback.
    [Theory]
    [InlineData(false, null, null)]
    [InlineData(true, "fleet/custom", "fleet/custom")]
    [InlineData(true, null, "fleet/T-0000")]
    public void ParentBranchUsesParentBranchOrConventionalFallback(
        bool hasParent,
        string? branch,
        string? expected)
    {
        // Arrange
        FleetTask? parent = hasParent ? NewTask("T-0000", branch: branch) : null;

        // Act
        var actual = ConflictResolverFactory.ParentBranch(parent);

        // Assert
        Assert.Equal(expected, actual);
    }

    // Test kind: state-based unit table. Only a blocked parent
    // with a merge-conflict reason is eligible; every other state is rejected.
    [Theory]
    [InlineData(false, TaskStatus.Ready, null, false)]
    [InlineData(true, TaskStatus.Ready, "merge conflict: README.md", false)]
    [InlineData(true, TaskStatus.Blocked, null, false)]
    [InlineData(true, TaskStatus.Blocked, "obsolete per user", false)]
    [InlineData(true, TaskStatus.Blocked, "merge conflict: README.md", true)]
    public void IsBlockedForConflictAcceptsOnlyBlockedTasksWithAMergeConflictReason(
        bool hasParent,
        TaskStatus status,
        string? blockedReason,
        bool expected)
    {
        // Arrange
        FleetTask? parent = hasParent
            ? NewTask("T-0000", status: status, blockedReason: blockedReason)
            : null;

        // Act
        var actual = ConflictResolverFactory.IsBlockedForConflict(parent);

        // Assert
        Assert.Equal(expected, actual);
    }

    // Test kind: state-based unit table. Completing a parent
    // requires both a conflict-blocked parent and an ancestor merge-base.
    [Theory]
    [InlineData(false, TaskStatus.Ready, null, true, false)]
    [InlineData(true, TaskStatus.Ready, "merge conflict: README.md", true, false)]
    [InlineData(true, TaskStatus.Blocked, "merge conflict: README.md", false, false)]
    [InlineData(true, TaskStatus.Blocked, "merge conflict: README.md", true, true)]
    public void ShouldCompleteParentRequiresAConflictBlockParentAndAncestorMergeBase(
        bool hasParent,
        TaskStatus status,
        string? blockedReason,
        bool mergeBaseIsAncestor,
        bool expected)
    {
        // Arrange
        FleetTask? parent = hasParent
            ? NewTask("T-0000", status: status, blockedReason: blockedReason)
            : null;

        // Act
        var actual = ConflictResolverFactory.ShouldCompleteParent(parent, mergeBaseIsAncestor);

        // Assert
        Assert.Equal(expected, actual);
    }

    private static FleetTask NewTask(
        string id,
        string title = "task",
        string? branch = null,
        TaskStatus status = TaskStatus.Done,
        string? blockedReason = null,
        int priority = 50) => new()
        {
            Id = id,
            Title = title,
            Status = status,
            Priority = priority,
            Size = TaskSize.S,
            Risk = TaskRisk.Standard,
            ReviewCount = 1,
            VerifyRequired = false,
            Iteration = 1,
            Acceptance = "done",
            Touches = [],
            Branch = branch,
            BlockedReason = blockedReason,
            CreatedAt = "2026-01-01T00:00:00Z",
            UpdatedAt = "2026-01-01T00:00:00Z",
        };
}
