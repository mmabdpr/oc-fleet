using System.Text;
using OcFleet.Core;
using TaskStatus = OcFleet.Core.TaskStatus;

namespace OcFleet.Tests;

/// <summary>
/// Collaboration tests for the lifecycle partial. Each scenario drives the
/// public board API over a real SQLite board and real git worktrees, then
/// asserts the observable state transitions. The guard tests at the end cover
/// the shared task and status checks used by the lifecycle writes.
/// </summary>
public sealed class LifecycleCoverageTests
{
    // --------------------------------------------------------------- claims

    // Test kind: one-Act collaboration tests through injected
    // git and filesystem ports. They assert the claim command's persisted
    // state, events, and port messages without spawning git or touching a real
    // worktree. Real-git claim smokes remain in ClaimTask* below.
    [Fact]
    public void ClaimNextClaimsAReadyTaskThroughInjectedPorts()
    {
        // Arrange
        using var repo = new Repo();
        var git = new ClaimGit();
        var files = new ClaimFileSystem();
        FleetBoard board = OpenClaimBoard(repo.Root, git, files);
        FleetTask task = AddReady(board, "claim through ports");

        // Act
        FleetTask? claimed = board.ClaimNext("worker", "session-1", leaseMinutes: 5);

        // Assert
        Assert.NotNull(claimed);
        Assert.Equal(task.Id, claimed.Id);
        Assert.Equal(TaskStatus.Doing, claimed.Status);
        Assert.Equal("worker", claimed.Owner);
        Assert.Equal("session-1", claimed.OwnerSession);
        Assert.Equal(1, claimed.Attempts);
        DateTimeOffset? lease = FleetTime.Parse(claimed.LeaseUntil);
        Assert.NotNull(lease);
        Assert.InRange(
            lease.Value,
            DateTimeOffset.UtcNow.AddMinutes(4),
            DateTimeOffset.UtcNow.AddMinutes(6));
        var worktree = board.WorktreePath(task.Id);
        Assert.Equal(worktree, claimed.Worktree);
        Assert.Equal(FleetBoard.BranchName(task.Id), claimed.Branch);
        (string Root, string[] Arguments) call = Assert.Single(git.RunCalls);
        Assert.Equal(repo.Root, call.Root);
        Assert.Equal(
            ["worktree", "add", "-b", FleetBoard.BranchName(task.Id), worktree, "HEAD"],
            call.Arguments);
        Assert.Contains(FleetBoard.BranchName(task.Id), git.BranchExistsCalls.Select(item => item.Branch));
        Assert.Contains(Path.GetDirectoryName(worktree), files.CreatedDirectories);
        IReadOnlyList<TaskEventRecord> events = board.GetTask(task.Id, includeReviews: true).Events!;
        Assert.Contains(events, item => item.Kind == "claimed");
        Assert.Contains(events, item => item.Kind == "worktree_ready");
        Assert.DoesNotContain(events, item => item.Kind == "promoted");
    }

    [Fact]
    public void ClaimNextUsesAnExistingBranchThroughInjectedPorts()
    {
        // Arrange
        using var repo = new Repo();
        var git = new ClaimGit();
        var files = new ClaimFileSystem();
        FleetBoard board = OpenClaimBoard(repo.Root, git, files);
        FleetTask task = AddReady(board, "existing branch");
        git.Branches.Add(FleetBoard.BranchName(task.Id));

        // Act
        FleetTask? claimed = board.ClaimNext("worker");

        // Assert
        Assert.NotNull(claimed);
        Assert.Equal(TaskStatus.Doing, claimed.Status);
        var worktree = board.WorktreePath(task.Id);
        (string Root, string[] Arguments) call = Assert.Single(git.RunCalls);
        Assert.Equal(
            ["worktree", "add", worktree, FleetBoard.BranchName(task.Id)],
            call.Arguments);
    }

    [Fact]
    public void ClaimNextPromotesABacklogTaskThroughInjectedPorts()
    {
        // Arrange
        using var repo = new Repo();
        var git = new ClaimGit();
        var files = new ClaimFileSystem();
        FleetBoard board = OpenClaimBoard(repo.Root, git, files);
        FleetTask task = AddTask(board, "promote through ports", touches: ["src/promote.cs"]);

        // Act
        FleetTask? claimed = board.ClaimNext("worker", "session-promote");

        // Assert
        Assert.NotNull(claimed);
        Assert.Equal(task.Id, claimed.Id);
        Assert.Equal(TaskStatus.Doing, claimed.Status);
        Assert.Equal("worker", claimed.Owner);
        Assert.Equal("session-promote", claimed.OwnerSession);
        FleetTask stored = board.GetTask(task.Id, includeReviews: true);
        Assert.Equal(TaskStatus.Doing, stored.Status);
        Assert.Equal(FleetBoard.BranchName(task.Id), stored.Branch);
        Assert.Equal(board.WorktreePath(task.Id), stored.Worktree);
        IReadOnlyList<TaskEventRecord> events = stored.Events!;
        Assert.Contains(events, item => item.Kind == "promoted");
        Assert.Contains(events, item => item.Kind == "claimed");
        Assert.Contains(events, item => item.Kind == "worktree_ready");
        (string Root, string[] Arguments) call = Assert.Single(git.RunCalls);
        Assert.Equal(
            ["worktree", "add", "-b", FleetBoard.BranchName(task.Id), stored.Worktree!, "HEAD"],
            call.Arguments);
    }

    [Fact]
    public void ClaimNextBlocksAReadyTaskAtTheRetryLimit()
    {
        // Arrange
        using var repo = new Repo();
        Configure(repo.Root, config => config.MaxAttempts = 1);
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask task = AddReady(board, "retry limit");
        SetState(repo.Root, task.Id, entity => entity.Attempts = 1);

        // Act
        FleetTask? claimed = board.ClaimNext("worker");

        // Assert
        Assert.Null(claimed);
        FleetTask blocked = board.GetTask(task.Id, includeReviews: true);
        Assert.Equal(TaskStatus.Blocked, blocked.Status);
        Assert.Equal("retry limit reached", blocked.BlockedReason);
        Assert.Equal(1, blocked.Attempts);
        Assert.Contains(blocked.Events!, item => item.Kind == "blocked");
    }

    [Fact]
    public void ClaimNextRescansWhenWorktreeCreationFailsThroughInjectedPorts()
    {
        // Arrange
        using var repo = new Repo();
        var git = new ClaimGit();
        var files = new ClaimFileSystem();
        FleetBoard board = OpenClaimBoard(repo.Root, git, files);
        FleetTask task = AddReady(board, "retry worktree");
        var worktree = board.WorktreePath(task.Id);
        git.RunHandler = arguments => arguments.Length >= 2
            && arguments[0] == "worktree"
            && arguments[1] == "add"
            ? new GitResult(1, string.Empty, "conflict")
            : new GitResult(0, string.Empty, string.Empty);

        // Act
        FleetTask? claimed = board.ClaimNext("worker");

        // Assert
        Assert.Null(claimed);
        FleetTask stillReady = board.GetTask(task.Id, includeReviews: true);
        Assert.Equal(TaskStatus.Ready, stillReady.Status);
        Assert.Equal(1, stillReady.Attempts);
        Assert.Null(stillReady.Worktree);
        Assert.Null(stillReady.Branch);
        Assert.Equal(2, stillReady.Events!.Count(item => item.Kind == "claim_reverted"));
        Assert.Equal(2, git.RunCalls.Count(call => call.Arguments.SequenceEqual(
            ["worktree", "add", "-b", FleetBoard.BranchName(task.Id), worktree, "HEAD"])));
        Assert.Equal(2, git.RunCalls.Count(call => call.Arguments.SequenceEqual(
            ["worktree", "unlock", worktree])));
        Assert.Equal(2, git.RunCalls.Count(call => call.Arguments.SequenceEqual(
            ["worktree", "remove", "--force", worktree])));
        Assert.Equal(2, git.RunCalls.Count(call => call.Arguments.SequenceEqual(
            ["worktree", "prune"])));
    }

    [Fact]
    public void ClaimNextClaimsAnotherTaskAfterAWorktreeFailureThroughInjectedPorts()
    {
        // Arrange
        using var repo = new Repo();
        Configure(repo.Root, config => config.Wip.Doing = 2);
        var git = new ClaimGit();
        var files = new ClaimFileSystem();
        FleetBoard board = OpenClaimBoard(repo.Root, git, files);
        FleetTask conflicting = AddTask(board, "conflicting branch", ready: true, priority: 20, touches: ["src/conflict.cs"]);
        FleetTask other = AddTask(board, "claimable", ready: true, priority: 10, touches: ["src/claimable.cs"]);
        var conflictPath = board.WorktreePath(conflicting.Id);
        git.RunHandler = arguments => arguments.Contains(conflictPath)
            ? new GitResult(1, string.Empty, "conflict")
            : new GitResult(0, string.Empty, string.Empty);

        // Act
        FleetTask? claimed = board.ClaimNext("worker");

        // Assert
        Assert.NotNull(claimed);
        Assert.Equal(other.Id, claimed.Id);
        FleetTask stillReady = board.GetTask(conflicting.Id, includeReviews: true);
        Assert.Equal(TaskStatus.Ready, stillReady.Status);
        Assert.Equal(1, stillReady.Attempts);
        Assert.Equal(1, stillReady.Events!.Count(item => item.Kind == "claim_reverted"));
        Assert.Contains(git.RunCalls, call => call.Arguments.SequenceEqual(
            ["worktree", "add", "-b", FleetBoard.BranchName(other.Id), board.WorktreePath(other.Id), "HEAD"]));
    }

    [Fact]
    public void ClaimNextRevertsBacklogPromotionWhenWorktreeFailsThroughInjectedPorts()
    {
        // Arrange
        using var repo = new Repo();
        Configure(repo.Root, config => config.MaxAttempts = 1);
        var git = new ClaimGit();
        var files = new ClaimFileSystem();
        FleetBoard board = OpenClaimBoard(repo.Root, git, files);
        FleetTask task = AddTask(board, "revert backlog promotion", touches: ["src/revert.cs"]);
        var worktree = board.WorktreePath(task.Id);
        git.RunHandler = arguments => arguments.Contains(worktree)
            ? new GitResult(1, string.Empty, "conflict")
            : new GitResult(0, string.Empty, string.Empty);

        // Act
        FleetTask? claimed = board.ClaimNext("worker");

        // Assert
        Assert.Null(claimed);
        FleetTask reverted = board.GetTask(task.Id, includeReviews: true);
        Assert.Equal(TaskStatus.Backlog, reverted.Status);
        Assert.Equal(0, reverted.Attempts);
        Assert.Null(reverted.Owner);
        Assert.Null(reverted.Worktree);
        Assert.Null(reverted.Branch);
        Assert.Null(reverted.BlockedReason);
        Assert.Equal(2, reverted.Events!.Count(item => item.Kind == "promotion_reverted"));
        Assert.DoesNotContain(reverted.Events!, item => item.Kind == "promotion_blocked");
        BoardStatus status = board.StatusSummary();
        Assert.Equal(1, status.ActionableBacklog);
        Assert.True(status.Stalled);
    }

    [Fact]
    public void ClaimNextBlocksAfterRepeatedPromotionFailuresThroughInjectedPorts()
    {
        // Arrange
        using var repo = new Repo();
        var git = new ClaimGit();
        var files = new ClaimFileSystem();
        FleetBoard board = OpenClaimBoard(repo.Root, git, files);
        FleetTask task = AddTask(board, "persistent promotion failure", touches: ["src/persistent.cs"]);
        AddEvent(repo.Root, task.Id, "promotion_reverted", new { reason = "worktree_failed", failures = 1 });
        AddEvent(repo.Root, task.Id, "promotion_reverted", new { reason = "worktree_failed", failures = 2 });
        var worktree = board.WorktreePath(task.Id);
        git.RunHandler = arguments => arguments.Contains(worktree)
            ? new GitResult(1, string.Empty, "conflict")
            : new GitResult(0, string.Empty, string.Empty);

        // Act
        FleetTask? claimed = board.ClaimNext("worker");

        // Assert
        Assert.Null(claimed);
        FleetTask blocked = board.GetTask(task.Id, includeReviews: true);
        Assert.Equal(TaskStatus.Blocked, blocked.Status);
        Assert.Equal(0, blocked.Attempts);
        Assert.Null(blocked.Owner);
        Assert.Null(blocked.Worktree);
        Assert.Null(blocked.Branch);
        Assert.Equal(
            "automatic promotion failed 3 times: worktree creation failed",
            blocked.BlockedReason);
        Assert.Single(blocked.Events!, item => item.Kind == "promotion_blocked");
        Assert.Equal(2, blocked.Events!.Count(item => item.Kind == "promotion_reverted"));
        BoardStatus status = board.StatusSummary();
        Assert.Equal(0, status.ActionableBacklog);
        BlockedTask blockedStatus = Assert.Single(status.Blocked);
        Assert.Equal(task.Id, blockedStatus.Id);
        Assert.Equal(
            "automatic promotion failed 3 times: worktree creation failed",
            blockedStatus.Reason);
    }

    [Fact]
    public void ClaimNextDoesNotRetryAPromotionBlockedTaskThroughInjectedPorts()
    {
        // Arrange
        using var repo = new Repo();
        var git = new ClaimGit();
        var files = new ClaimFileSystem();
        FleetBoard board = OpenClaimBoard(repo.Root, git, files);
        FleetTask task = AddTask(board, "blocked promotion", touches: ["src/blocked.cs"]);
        SetState(repo.Root, task.Id, entity =>
        {
            entity.Status = TaskStatus.Blocked;
            entity.BlockedReason = "automatic promotion failed 3 times: worktree creation failed";
        });

        // Act
        FleetTask? claimed = board.ClaimNext("worker");

        // Assert
        Assert.Null(claimed);
        Assert.Empty(git.RunCalls);
        FleetTask stored = board.GetTask(task.Id);
        Assert.Equal(TaskStatus.Blocked, stored.Status);
        Assert.Equal(
            "automatic promotion failed 3 times: worktree creation failed",
            stored.BlockedReason);
    }

    [Fact]
    public void ClaimNextRecoversAfterAPromotionBlockClearsThroughInjectedPorts()
    {
        // Arrange
        using var repo = new Repo();
        var git = new ClaimGit();
        var files = new ClaimFileSystem();
        FleetBoard board = OpenClaimBoard(repo.Root, git, files);
        FleetTask task = AddTask(board, "recover promotion", touches: ["src/recover.cs"]);
        SetState(repo.Root, task.Id, entity =>
        {
            entity.Status = TaskStatus.Blocked;
            entity.BlockedReason = "automatic promotion failed 3 times: worktree creation failed";
        });
        _ = board.Unblock(task.Id);

        // Act
        FleetTask? claimed = board.ClaimNext("worker");

        // Assert
        Assert.NotNull(claimed);
        Assert.Equal(task.Id, claimed.Id);
        Assert.Equal(TaskStatus.Doing, claimed.Status);
        Assert.Equal(1, claimed.Attempts);
        Assert.Null(claimed.BlockedReason);
        Assert.NotNull(claimed.Worktree);
    }

    // Test kind: one-Act collaboration tests for stale worktree
    // recovery through injected filesystem and git ports.
    [Fact]
    public void ClaimNextDiscardsAStaleDirectoryThroughInjectedPorts()
    {
        // Arrange
        using var repo = new Repo();
        var git = new ClaimGit();
        var files = new ClaimFileSystem();
        FleetBoard board = OpenClaimBoard(repo.Root, git, files);
        FleetTask task = AddReady(board, "stale directory");
        var stale = board.WorktreePath(task.Id);
        Directory.CreateDirectory(stale);
        var leftover = Path.Combine(stale, "leftover.txt");
        File.WriteAllText(leftover, "partial\n");

        // Act
        FleetTask? claimed = board.ClaimNext("worker");

        // Assert
        Assert.NotNull(claimed);
        Assert.Equal(TaskStatus.Doing, claimed.Status);
        Assert.Contains(stale, files.DeletedDirectories);
        Assert.False(File.Exists(leftover));
        Assert.Equal(
            [
                ["worktree", "unlock", stale],
                ["worktree", "remove", "--force", stale],
                ["worktree", "prune"],
                ["worktree", "add", "-b", FleetBoard.BranchName(task.Id), stale, "HEAD"],
            ],
            git.RunCalls.Select(call => call.Arguments));
    }

    [Fact]
    public void ClaimNextDiscardsAStaleFileThroughInjectedPorts()
    {
        // Arrange
        using var repo = new Repo();
        var git = new ClaimGit();
        var files = new ClaimFileSystem();
        FleetBoard board = OpenClaimBoard(repo.Root, git, files);
        FleetTask task = AddReady(board, "stale file");
        var stale = board.WorktreePath(task.Id);
        Directory.CreateDirectory(Path.GetDirectoryName(stale)!);
        File.WriteAllText(stale, "not a worktree\n");

        // Act
        FleetTask? claimed = board.ClaimNext("worker");

        // Assert
        Assert.NotNull(claimed);
        Assert.Equal(TaskStatus.Doing, claimed.Status);
        Assert.Contains(stale, files.DeletedFiles);
        Assert.False(File.Exists(stale));
        Assert.Equal(
            [
                ["worktree", "unlock", stale],
                ["worktree", "remove", "--force", stale],
                ["worktree", "prune"],
                ["worktree", "add", "-b", FleetBoard.BranchName(task.Id), stale, "HEAD"],
            ],
            git.RunCalls.Select(call => call.Arguments));
    }

    // Test kind: one-Act collaboration regression through
    // injected git and filesystem ports. Two boards sharing the real SQLite
    // file race to claim two ready tasks; a duplicated claim would collapse
    // the distinct ids or overfill the Doing count.
    [Fact]
    public async Task ConcurrentClaimsDoNotDuplicateATaskThroughInjectedPorts()
    {
        // Arrange
        using var repo = new Repo();
        Configure(repo.Root, config => config.Wip.Doing = 2);
        FleetBoard first = OpenClaimBoard(repo.Root, new ClaimGit(), new ClaimFileSystem());
        _ = AddReady(first, "parallel one");
        _ = AddReady(first, "parallel two");
        FleetBoard second = OpenClaimBoard(repo.Root, new ClaimGit(), new ClaimFileSystem());

        // Act
        FleetTask?[] claimed = await Task.WhenAll(
            Task.Run(() => first.ClaimNext("worker-1")),
            Task.Run(() => second.ClaimNext("worker-2")));

        // Assert
        Assert.All(claimed, task => Assert.NotNull(task));
        Assert.Equal(
            2,
            claimed.Select(task => task!.Id).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(2, first.StatusSummary().Counts.Doing);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ClaimTaskRevertsWhenStalePathDeletionFailsThroughInjectedPorts(bool unauthorized)
    {
        // Arrange
        using var repo = new Repo();
        var git = new ClaimGit();
        var files = new ClaimFileSystem
        {
            DeleteFileError = unauthorized
                ? new UnauthorizedAccessException("denied")
                : new IOException("busy"),
        };
        FleetBoard board = OpenClaimBoard(repo.Root, git, files);
        FleetTask task = AddReady(board, "undeletable stale path");
        var stale = board.WorktreePath(task.Id);
        Directory.CreateDirectory(Path.GetDirectoryName(stale)!);
        File.WriteAllText(stale, "not a worktree\n");

        // Act
        FleetException error = Assert.Throws<FleetException>(() => board.ClaimTask(task.Id));

        // Assert
        Assert.Equal("worktree_error", error.Code);
        Assert.Contains("cannot discard stale worktree path", error.Message, StringComparison.Ordinal);
        Assert.Contains(unauthorized ? "denied" : "busy", error.Message, StringComparison.Ordinal);
        FleetTask reverted = board.GetTask(task.Id, includeReviews: true);
        Assert.Equal(TaskStatus.Ready, reverted.Status);
        Assert.Null(reverted.Owner);
        Assert.Null(reverted.LeaseUntil);
        Assert.Null(reverted.Worktree);
        Assert.Null(reverted.Branch);
        Assert.Equal(1, reverted.Attempts);
        Assert.Contains(reverted.Events!, item => item.Kind == "claim_reverted");
        Assert.Equal(
            [
                ["worktree", "unlock", stale],
                ["worktree", "remove", "--force", stale],
            ],
            git.RunCalls.Select(call => call.Arguments));
    }

    [Fact]
    public void EnsureWorktreeReusesExistingCheckoutThroughInjectedPorts()
    {
        // Arrange
        using var repo = new Repo();
        var git = new ClaimGit();
        var files = new ClaimFileSystem();
        FleetBoard board = OpenClaimBoard(repo.Root, git, files);
        var path = board.WorktreePath("T-0001");
        Directory.CreateDirectory(Path.Combine(path, ".git"));

        // Act
        var resolved = board.EnsureWorktree("T-0001");

        // Assert
        Assert.Equal(path, resolved);
        Assert.Empty(git.RunCalls);
        Assert.Empty(files.CreatedDirectories);
        Assert.Empty(files.DeletedDirectories);
        Assert.Empty(files.DeletedFiles);
    }

    [Fact]
    public void EnsureWorktreeRejectsPathsOutsideTheWorktreeRootThroughInjectedPorts()
    {
        // Arrange
        using var repo = new Repo();
        var git = new ClaimGit();
        var files = new ClaimFileSystem();
        FleetBoard board = OpenClaimBoard(repo.Root, git, files);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => board.EnsureWorktree("../outside"));

        // Assert
        Assert.Equal("worktree_error", error.Code);
        Assert.Contains(
            "refusing to manage a path outside the worktree directory",
            error.Message,
            StringComparison.Ordinal);
        Assert.Empty(git.RunCalls);
        Assert.Empty(files.CreatedDirectories);
    }

    [Fact]
    public void EnsureWorktreeReportsAProvisioningFailureThroughInjectedPorts()
    {
        // Arrange
        using var repo = new Repo();
        var git = new ClaimGit
        {
            RunHandler = arguments => arguments.Length >= 2
                && arguments[0] == "worktree"
                && arguments[1] == "add"
                ? new GitResult(1, string.Empty, "boom")
                : new GitResult(0, string.Empty, string.Empty),
        };
        var files = new ClaimFileSystem();
        FleetBoard board = OpenClaimBoard(repo.Root, git, files);
        var path = board.WorktreePath("T-0001");

        // Act
        FleetException error = Assert.Throws<FleetException>(() => board.EnsureWorktree("T-0001"));

        // Assert
        Assert.Equal("worktree_error", error.Code);
        Assert.Equal("cannot create worktree for T-0001: boom", error.Message);
        Assert.Equal(
            [
                ["worktree", "add", "-b", "fleet/T-0001", path, "HEAD"],
                ["worktree", "unlock", path],
                ["worktree", "remove", "--force", path],
                ["worktree", "prune"],
            ],
            git.RunCalls.Select(call => call.Arguments));
    }

    [Fact]
    public void ClaimTaskUsesTheRequestedLease()
    {
        using var repo = new Repo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask task = AddReady(board, "claim directly");

        FleetTask claimed = board.ClaimTask(task.Id, "worker", "session-2", leaseMinutes: 15);

        Assert.Equal(TaskStatus.Doing, claimed.Status);
        Assert.Equal("worker", claimed.Owner);
        Assert.Equal("session-2", claimed.OwnerSession);
        DateTimeOffset? lease = FleetTime.Parse(claimed.LeaseUntil);
        Assert.NotNull(lease);
        Assert.InRange(
            lease.Value,
            DateTimeOffset.UtcNow.AddMinutes(14),
            DateTimeOffset.UtcNow.AddMinutes(16));
    }

    [Fact]
    public void StatusSummaryReportsAnActionableBacklogAndStallReason()
    {
        // Arrange
        using var repo = new Repo();
        FleetBoard board = TestBoards.Open(repo.Root);
        _ = AddTask(board, "promote me", touches: ["src/promote.cs"]);

        // Act
        BoardStatus status = board.StatusSummary();

        // Assert
        Assert.Equal(1, status.ActionableBacklog);
        Assert.True(status.Stalled);
        Assert.Contains("no ready tasks", status.StallReason, StringComparison.Ordinal);
        Assert.Contains("actionable backlog", status.StallReason, StringComparison.Ordinal);
        Assert.Contains("1 actionable backlog task(s)", status.Reasons);
    }

    [Fact]
    public void ClaimNextStopsAtTheFixedCapacityLimit()
    {
        // Arrange
        using var repo = new Repo();
        Configure(repo.Root, config => config.Wip.Doing = 1);
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask active = AddReady(board, "already doing");
        SetState(repo.Root, active.Id, entity => entity.Status = TaskStatus.Doing);
        FleetTask waiting = AddReady(board, "waiting for capacity");

        // Act
        FleetTask? claimed = board.ClaimNext("worker");

        // Assert
        Assert.Null(claimed);
        Assert.Equal(TaskStatus.Doing, board.GetTask(active.Id).Status);
        Assert.Equal(TaskStatus.Ready, board.GetTask(waiting.Id).Status);
    }

    [Fact]
    public void StatusSummaryDoesNotStallWhenAReadyTaskIsClaimable()
    {
        // Arrange
        using var repo = new Repo();
        FleetBoard board = TestBoards.Open(repo.Root);
        _ = AddTask(board, "higher priority backlog", priority: 10);
        _ = AddTask(board, "lower priority ready", ready: true, priority: 20);

        // Act
        BoardStatus status = board.StatusSummary();

        // Assert
        Assert.Equal(1, status.ActionableBacklog);
        Assert.False(status.Stalled);
        Assert.Null(status.StallReason);
    }

    [Fact]
    public void StatusSummaryExcludesAUserHeldBacklogTask()
    {
        // Arrange
        using var repo = new Repo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask task = AddTask(board, "held by user");
        SetState(repo.Root, task.Id, entity => entity.Owner = "human");

        // Act
        BoardStatus status = board.StatusSummary();

        // Assert
        Assert.Equal(0, status.ActionableBacklog);
        Assert.False(status.Stalled);
        Assert.Null(status.StallReason);
        Assert.DoesNotContain(
            status.Reasons,
            reason => reason.Contains("actionable backlog", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ClaimTaskClaimsAReadyTaskWhoseDependencyWasCancelled()
    {
        // Arrange
        using var repo = new Repo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask cancelled = AddTask(board, "superseded prerequisite", acceptance: string.Empty);
        SetState(repo.Root, cancelled.Id, entity => entity.Status = TaskStatus.Cancelled);
        FleetTask dependent = AddTask(board, "dependent ready", ready: true, dependsOn: [cancelled.Id]);

        // Act
        FleetTask claimed = board.ClaimTask(dependent.Id, "worker");

        // Assert
        Assert.Equal(TaskStatus.Doing, claimed.Status);
        Assert.True(board.GetTask(dependent.Id).DepsDone);
    }

    [Fact]
    public void ClaimTaskRefusesAReadyTaskWhoseDependencyIsActive()
    {
        // Arrange
        using var repo = new Repo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask blocker = AddTask(board, "active prerequisite", acceptance: string.Empty);
        FleetTask dependent = AddTask(board, "dependent ready", ready: true, dependsOn: [blocker.Id]);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => board.ClaimTask(dependent.Id, "worker"));

        // Assert
        Assert.Equal("not_claimable", error.Code);
        Assert.Contains("dependencies must be done or cancelled", error.Message, StringComparison.Ordinal);
        Assert.Equal(TaskStatus.Ready, board.GetTask(dependent.Id).Status);
    }

    [Fact]
    public void StatusSummaryReportsAStalledReadyQueueWithItsBlocker()
    {
        // Arrange
        using var repo = new Repo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask blocker = AddTask(board, "unrefined blocker", acceptance: string.Empty);
        _ = AddTask(board, "ready but blocked", ready: true, dependsOn: [blocker.Id]);

        // Act
        BoardStatus status = board.StatusSummary();

        // Assert
        Assert.True(status.Stalled);
        Assert.Equal(0, status.ActionableBacklog);
        Assert.Contains("no ready task is claimable", status.StallReason, StringComparison.Ordinal);
        Assert.Contains("dependencies must be done or cancelled", status.StallReason, StringComparison.Ordinal);
    }

    [Fact]
    public void ResolveBaseRefPrefersTheRemoteRefThenFallsBackToConfiguredRefs()
    {
        using var repo = new Repo();
        FleetBoard board = TestBoards.Open(repo.Root);
        GitRunner.Ensure(repo.Root, "remote", "add", "origin", repo.Root);

        // The remote exists but has no fetched base yet, so the configured
        // local branch wins.
        Assert.Equal("main", board.ResolveBaseRef());

        GitRunner.Ensure(repo.Root, "update-ref", "refs/remotes/origin/main", "HEAD");
        Assert.Equal("origin/main", board.ResolveBaseRef());
    }

    [Fact]
    public void ResolveBaseRefFallsBackToHeadWhenNoCandidateExists()
    {
        using var repo = new Repo(commit: false);
        FleetBoard board = TestBoards.Open(repo.Root);

        Assert.Equal("HEAD", board.ResolveBaseRef());
    }

    // ---------------------------------------------------------- work session

    [Fact]
    public void AttachSessionStoresTheSessionAndLogsIt()
    {
        using var repo = new Repo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask task = AddReady(board, "attach session");

        FleetTask attached = board.AttachSession(task.Id, "session-3", "worker");

        Assert.Equal("session-3", attached.OwnerSession);
        Assert.Contains(
            board.GetTask(task.Id, includeReviews: true).Events!,
            item => item.Kind == "session_attached");
    }

    [Fact]
    public void HeartbeatExtendsTheLeaseAndRejectsInactiveTasks()
    {
        using var repo = new Repo();
        FleetBoard board = TestBoards.Open(repo.Root);
        _ = AddReady(board, "heartbeat");
        FleetTask claimed = board.ClaimNext("worker", "session-4")!;
        FleetTask idle = AddReady(board, "idle heartbeat");

        FleetTask beat = board.Heartbeat(claimed.Id, 10);
        DateTimeOffset? lease = FleetTime.Parse(beat.LeaseUntil);
        Assert.NotNull(lease);
        Assert.InRange(
            lease.Value,
            DateTimeOffset.UtcNow.AddMinutes(9),
            DateTimeOffset.UtcNow.AddMinutes(11));

        FleetTask defaulted = board.Heartbeat(claimed.Id);
        DateTimeOffset? defaultLease = FleetTime.Parse(defaulted.LeaseUntil);
        Assert.NotNull(defaultLease);
        Assert.InRange(
            defaultLease.Value,
            DateTimeOffset.UtcNow.AddMinutes(89),
            DateTimeOffset.UtcNow.AddMinutes(91));

        FleetException notInProgress = Assert.Throws<FleetException>(() => board.Heartbeat(idle.Id));
        Assert.Equal("not_in_progress", notInProgress.Code);
        Assert.Contains("task_not_in_progress", notInProgress.AlsoCodes);

        FleetException unknown = Assert.Throws<FleetException>(() => board.Heartbeat("T-9999"));
        Assert.Equal("unknown_task", unknown.Code);
    }

    [Fact]
    public void CheckpointAppendsNotesAndHonorsTheLeaseOption()
    {
        using var repo = new Repo();
        FleetBoard board = TestBoards.Open(repo.Root);
        _ = AddReady(board, "checkpoint");
        FleetTask claimed = board.ClaimNext("worker")!;
        var extended = board.Heartbeat(claimed.Id, 30).LeaseUntil;

        FleetTask withoutLease = board.Checkpoint(
            claimed.Id,
            "  first note  ",
            "  do next  ",
            extendLease: false);

        Assert.Equal(extended, withoutLease.LeaseUntil);
        Assert.Contains("first note", withoutLease.Checkpoint, StringComparison.Ordinal);
        Assert.Contains("NEXT: do next", withoutLease.Checkpoint, StringComparison.Ordinal);

        FleetTask noteOnly = board.Checkpoint(claimed.Id, "second note");

        Assert.Contains("second note", noteOnly.Checkpoint, StringComparison.Ordinal);
        Assert.Equal(1, CountOccurrences(noteOnly.Checkpoint, "NEXT:"));
        DateTimeOffset? lease = FleetTime.Parse(noteOnly.LeaseUntil);
        Assert.NotNull(lease);
        Assert.InRange(
            lease.Value,
            DateTimeOffset.UtcNow.AddMinutes(89),
            DateTimeOffset.UtcNow.AddMinutes(91));

        _ = board.BlockTask(claimed.Id, "waiting");
        FleetTask blockedNote = board.Checkpoint(claimed.Id, "blocked note");
        Assert.Contains("blocked note", blockedNote.Checkpoint, StringComparison.Ordinal);

        FleetTask idle = AddReady(board, "idle checkpoint");
        FleetException invalid = Assert.Throws<FleetException>(() => board.Checkpoint(idle.Id, "nope"));
        Assert.Equal("invalid_state", invalid.Code);

        FleetException unknown = Assert.Throws<FleetException>(() => board.Checkpoint("T-9999", "nope"));
        Assert.Equal("unknown_task", unknown.Code);
    }

    [Fact]
    public void HandoffReturnsTheTaskToReadyWithACheckpoint()
    {
        using var repo = new Repo();
        FleetBoard board = TestBoards.Open(repo.Root);
        _ = AddReady(board, "handoff");
        FleetTask claimed = board.ClaimNext("worker", "session-5")!;

        FleetTask handed = board.Handoff(claimed.Id, "half done", "finish the rest");

        Assert.Equal(TaskStatus.Ready, handed.Status);
        Assert.Null(handed.Owner);
        Assert.Null(handed.OwnerSession);
        Assert.Null(handed.LeaseUntil);
        Assert.Contains("half done", handed.Checkpoint, StringComparison.Ordinal);
        Assert.Contains("NEXT: finish the rest", handed.Checkpoint, StringComparison.Ordinal);
        Assert.Contains(
            board.GetTask(claimed.Id, includeReviews: true).Events!,
            item => item.Kind == "handoff");
    }

    // --------------------------------------------------------------- submit

    // Test kind: collaboration test. It drives the board's submit
    // command through the injected git and filesystem ports and asserts the
    // persisted review state and submitted event.
    [Fact]
    public void SubmitPersistsReviewStateAndEventThroughFakePorts()
    {
        // Arrange
        using var repo = new Repo();
        var git = new SubmitGit { OutResult = "abc123" };
        var files = new SubmitFileSystem(directoryExists: true);
        FleetBoard board = OpenSubmitBoard(repo.Root, git, files);
        FleetTask task = AddTask(board, "submit collaboration");
        var worktree = board.WorktreePath(task.Id);
        SetState(repo.Root, task.Id, entity =>
        {
            entity.Status = TaskStatus.Doing;
            entity.Worktree = worktree;
            entity.Owner = "worker";
            entity.OwnerSession = "session-submit";
            entity.LeaseUntil = "2026-12-31T00:00:00Z";
        });
        var eventsBefore = board.GetTask(task.Id, includeReviews: true).Events!.Count;

        // Act
        FleetTask submitted = board.Submit(
            task.Id,
            "done",
            head: " abc123 ",
            evidence: "tests pass",
            tests: ["dotnet test"]);

        // Assert
        Assert.Equal(TaskStatus.Review, submitted.Status);
        Assert.Equal("abc123", submitted.HeadSha);
        Assert.Null(submitted.Owner);
        Assert.Null(submitted.OwnerSession);
        Assert.Null(submitted.LeaseUntil);
        IReadOnlyList<TaskEventRecord> events = board.GetTask(task.Id, includeReviews: true).Events!;
        Assert.Equal(eventsBefore + 1, events.Count);
        TaskEventRecord submittedEvent = Assert.Single(events, item => item.Kind == "submitted");
        Assert.Equal("worker", submittedEvent.Actor);
        Assert.Equal("done", submittedEvent.Data.GetProperty("summary").GetString());
        Assert.Equal("abc123", submittedEvent.Data.GetProperty("head_sha").GetString());
        Assert.Equal("tests pass", submittedEvent.Data.GetProperty("evidence").GetString());
        Assert.Equal(
            ["dotnet test"],
            submittedEvent.Data.GetProperty("tests")
                .EnumerateArray()
                .Select(item => item.GetString() ?? string.Empty)
                .ToArray());
        Assert.Equal([worktree], files.DirectoryChecks);
        (string Root, string[] Arguments) statusCall = Assert.Single(git.RunCalls);
        Assert.Equal(worktree, statusCall.Root);
        Assert.Equal(["status", "--porcelain"], statusCall.Arguments);
        (string Root, string[] Arguments) headCall = Assert.Single(git.OutCalls);
        Assert.Equal(worktree, headCall.Root);
        Assert.Equal(["rev-parse", "HEAD"], headCall.Arguments);
    }

    private static readonly string[] ProvingTests = ["A.B"];

    // Test kind: collaboration test. A task with no worktree is gated against
    // the workspace root: the ancestry questions (red, then revert) go to the
    // git port at the root and the submit is persisted when both are ancestors.
    [Fact]
    public void SubmitWithoutWorktreeAsksGitAboutAncestryAtTheWorkspaceRoot()
    {
        // Arrange
        using var repo = new Repo();
        var config = FleetConfig.Load(repo.Root, TestFiles.FileSystem);
        config.TddEnabled = true;
        config.Save(repo.Root, TestFiles.FileSystem);
        var git = new SubmitGit();
        FleetBoard board = OpenSubmitBoard(repo.Root, git, new SubmitFileSystem(directoryExists: true));
        FleetTask task = AddTask(board, "submit without worktree");
        SetState(repo.Root, task.Id, entity =>
        {
            entity.Status = TaskStatus.Doing;
            entity.Owner = "worker";
            entity.OwnerSession = "session-submit";
            entity.LeaseUntil = "2026-12-31T00:00:00Z";
        });
        AddEvent(repo.Root, task.Id, "tdd_red", new { command = "dotnet test", tests = Array.Empty<string>(), reason = "fails", head_sha = "red0001" });
        AddEvent(repo.Root, task.Id, "tdd_green", new { command = "dotnet test", tests = Array.Empty<string>(), reason = string.Empty, head_sha = "tip0000" });
        AddEvent(repo.Root, task.Id, "tdd_map", new { command = string.Empty, tests = ProvingTests, reason = "done", head_sha = "red0001" });
        AddEvent(repo.Root, task.Id, "tdd_revert", new { command = "dotnet test", tests = ProvingTests, reason = string.Empty, head_sha = "rev0001" });

        // Act
        FleetTask submitted = board.Submit(task.Id, "done", head: "tip0000", evidence: "tests pass");

        // Assert
        Assert.Equal(TaskStatus.Review, submitted.Status);
        Assert.Equal("tip0000", submitted.HeadSha);
        Assert.Equal(2, git.RunCalls.Count);
        Assert.All(git.RunCalls, call => Assert.Equal(repo.Root, call.Root));
        Assert.Equal(["merge-base", "--is-ancestor", "red0001", "tip0000"], git.RunCalls[0].Arguments);
        Assert.Equal(["merge-base", "--is-ancestor", "rev0001", "tip0000"], git.RunCalls[1].Arguments);
    }

    // Test kind: collaboration tests. A rejected submit must leave
    // persisted task state and events unchanged; the dirty row also proves the
    // worktree status call is the only port interaction before the rejection.
    [Theory]
    [InlineData(false, "missing_head", "a submit requires a commit HEAD")]
    [InlineData(true, "dirty_worktree", null)]
    public void SubmitRejectionLeavesStateAndEventsUnchanged(
        bool hasWorktree,
        string expectedCode,
        string? expectedMessage)
    {
        // Arrange
        using var repo = new Repo();
        var git = new SubmitGit { RunResult = new GitResult(0, "?? dirty.txt\n", string.Empty) };
        var files = new SubmitFileSystem(directoryExists: true);
        FleetBoard board = OpenSubmitBoard(repo.Root, git, files);
        FleetTask task = AddTask(board, "submit rejection");
        var worktree = board.WorktreePath(task.Id);
        SetState(repo.Root, task.Id, entity =>
        {
            entity.Status = TaskStatus.Doing;
            if (hasWorktree)
            {
                entity.Worktree = worktree;
            }

            entity.Owner = "worker";
            entity.OwnerSession = "session-submit";
            entity.LeaseUntil = "2026-12-31T00:00:00Z";
        });
        FleetTask before = board.GetTask(task.Id, includeReviews: true);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => board.Submit(task.Id, head: null));

        // Assert
        Assert.Equal(expectedCode, error.Code);
        Assert.Equal(
            expectedMessage ?? $"worktree {worktree} has uncommitted changes; commit them before submitting",
            error.Message);
        FleetTask after = board.GetTask(task.Id, includeReviews: true);
        Assert.Equal(TaskStatus.Doing, after.Status);
        Assert.Null(after.HeadSha);
        Assert.Equal("worker", after.Owner);
        Assert.Equal("session-submit", after.OwnerSession);
        Assert.Equal("2026-12-31T00:00:00Z", after.LeaseUntil);
        Assert.Equal(before.Events!.Count, after.Events!.Count);
        Assert.DoesNotContain(after.Events!, item => item.Kind == "submitted");
        Assert.Empty(git.OutCalls);
        if (hasWorktree)
        {
            Assert.Equal([worktree], files.DirectoryChecks);
            (string Root, string[] Arguments) statusCall = Assert.Single(git.RunCalls);
            Assert.Equal(worktree, statusCall.Root);
            Assert.Equal(["status", "--porcelain"], statusCall.Arguments);
        }
        else
        {
            Assert.Empty(git.RunCalls);
            Assert.Empty(files.DirectoryChecks);
        }
    }

    // Test kind: true external-boundary integration test. It keeps
    // one thin real-git check that a dirty temporary worktree is rejected
    // through the system git adapter; the decision itself is covered by
    // SubmitRulesTests.
    [Fact]
    public void SubmitRejectsADirtyRealWorktree()
    {
        // Arrange
        using var repo = new Repo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask task = AddTask(board, "dirty real worktree");
        var worktree = InitRepository(board.WorktreePath(task.Id));
        File.WriteAllText(Path.Combine(worktree, "dirty.txt"), "uncommitted\n");
        SetState(repo.Root, task.Id, entity =>
        {
            entity.Status = TaskStatus.Doing;
            entity.Worktree = worktree;
        });

        // Act
        FleetException error = Assert.Throws<FleetException>(() => board.Submit(task.Id, head: "abc"));

        // Assert
        Assert.Equal("dirty_worktree", error.Code);
        Assert.Equal(
            $"worktree {worktree} has uncommitted changes; commit them before submitting",
            error.Message);
        Assert.Equal(TaskStatus.Doing, board.GetTask(task.Id).Status);
    }

    // ---------------------------------------------------- review and finish

    // Test kind: collaboration tests. The review and verification
    // decision tables are in ReviewRulesTests and VerificationRulesTests; each
    // test drives one board command and asserts the persisted state and events.
    [Fact]
    public void RecordReviewRejectsANonReviewTaskWithoutPersistingState()
    {
        // Arrange
        using var repo = new Repo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask task = AddTask(board, "idle review");
        FleetTask before = board.GetTask(task.Id, includeReviews: true);

        // Act
        FleetException invalid = Assert.Throws<FleetException>(
            () => board.RecordReview(task.Id, "primary", ReviewVerdict.Approve));

        // Assert
        Assert.Equal("invalid_state", invalid.Code);
        Assert.Equal($"cannot review {task.Id} in status backlog", invalid.Message);
        FleetTask after = board.GetTask(task.Id, includeReviews: true);
        Assert.Equal(TaskStatus.Backlog, after.Status);
        Assert.Empty(after.Reviews!);
        Assert.Empty(after.Verifications!);
        Assert.Equal(before.Events!.Count, after.Events!.Count);
        Assert.DoesNotContain(after.Events!, item => item.Kind == "review");
    }

    [Fact]
    public void RecordReviewBlockReopensTheTaskAndFallsBackToTheSummary()
    {
        // Arrange
        using var repo = new Repo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask task = AddTask(board, "review block");
        SetState(repo.Root, task.Id, entity =>
        {
            entity.Status = TaskStatus.Review;
            entity.HeadSha = "reviewed-head";
            entity.Owner = "worker";
            entity.OwnerSession = "session-review";
            entity.LeaseUntil = "2026-12-31T00:00:00Z";
        });

        // Act
        FleetTask blocked = board.RecordReview(
            task.Id,
            "fallback",
            ReviewVerdict.Block,
            summary: "needs work",
            findings: "",
            session: "reviewer-session");

        // Assert
        Assert.Equal(TaskStatus.Ready, blocked.Status);
        Assert.Null(blocked.Owner);
        Assert.Null(blocked.OwnerSession);
        Assert.Null(blocked.LeaseUntil);
        Assert.Equal(
            $"\n[{blocked.UpdatedAt}] REVIEW BLOCK (fallback): needs work\n",
            blocked.Checkpoint);
        FleetTask stored = board.GetTask(task.Id, includeReviews: true);
        ReviewRecord review = Assert.Single(stored.Reviews!);
        Assert.Equal("fallback", review.ModelFamily);
        Assert.Equal(ReviewVerdict.Block, review.Verdict);
        Assert.Equal("needs work", review.Summary);
        Assert.Empty(review.Findings);
        Assert.Equal("reviewer-session", review.Session);
        Assert.Equal("reviewed-head", review.HeadSha);
        TaskEventRecord reviewEvent = Assert.Single(stored.Events!, item => item.Kind == "review");
        Assert.Equal("BLOCK", reviewEvent.Data.GetProperty("verdict").GetString());
        Assert.Equal("fallback", reviewEvent.Data.GetProperty("model").GetString());
        Assert.Equal("needs work", reviewEvent.Data.GetProperty("summary").GetString());
        TaskEventRecord blockedEvent = Assert.Single(stored.Events!, item => item.Kind == "review_blocked");
        Assert.Equal("fallback", blockedEvent.Data.GetProperty("model").GetString());
    }

    [Fact]
    public void RecordReviewApprovalPersistsTheReviewWithoutReopening()
    {
        // Arrange
        using var repo = new Repo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask task = AddTask(board, "review approval");
        SetState(repo.Root, task.Id, entity =>
        {
            entity.Status = TaskStatus.Review;
            entity.Owner = "worker";
            entity.OwnerSession = "session-review";
            entity.LeaseUntil = "2026-12-31T00:00:00Z";
        });

        // Act
        FleetTask reviewed = board.RecordReview(
            task.Id,
            "primary",
            ReviewVerdict.ApproveWithNotes,
            summary: "good",
            findings: "minor note",
            headSha: "supplied-head");

        // Assert
        Assert.Equal(TaskStatus.Review, reviewed.Status);
        Assert.Equal("worker", reviewed.Owner);
        Assert.Equal("session-review", reviewed.OwnerSession);
        Assert.Equal("2026-12-31T00:00:00Z", reviewed.LeaseUntil);
        Assert.Equal(string.Empty, reviewed.Checkpoint);
        Assert.Equal(1, reviewed.Approvals);
        FleetTask stored = board.GetTask(task.Id, includeReviews: true);
        ReviewRecord review = Assert.Single(stored.Reviews!);
        Assert.Equal(ReviewVerdict.ApproveWithNotes, review.Verdict);
        Assert.Equal("good", review.Summary);
        Assert.Equal("minor note", review.Findings);
        Assert.Equal("supplied-head", review.HeadSha);
        TaskEventRecord reviewEvent = Assert.Single(stored.Events!, item => item.Kind == "review");
        Assert.Equal("APPROVE_WITH_NOTES", reviewEvent.Data.GetProperty("verdict").GetString());
        Assert.DoesNotContain(stored.Events!, item => item.Kind == "review_blocked");
    }

    [Fact]
    public void RecordVerificationRejectsANonReviewTaskWithoutPersistingState()
    {
        // Arrange
        using var repo = new Repo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask task = AddTask(board, "idle verify");
        FleetTask before = board.GetTask(task.Id, includeReviews: true);

        // Act
        FleetException invalid = Assert.Throws<FleetException>(
            () => board.RecordVerification(task.Id, VerificationStatus.Pass));

        // Assert
        Assert.Equal("invalid_state", invalid.Code);
        Assert.Equal($"cannot verify {task.Id} in status backlog", invalid.Message);
        FleetTask after = board.GetTask(task.Id, includeReviews: true);
        Assert.Equal(TaskStatus.Backlog, after.Status);
        Assert.Empty(after.Reviews!);
        Assert.Empty(after.Verifications!);
        Assert.Equal(before.Events!.Count, after.Events!.Count);
        Assert.DoesNotContain(after.Events!, item => item.Kind == "verification");
    }

    [Fact]
    public void RecordVerificationPassPersistsTheVerdictAndEvidence()
    {
        // Arrange
        using var repo = new Repo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask task = AddTask(board, "verify pass");
        SetState(repo.Root, task.Id, entity =>
        {
            entity.Status = TaskStatus.Review;
            entity.HeadSha = "verified-head";
            entity.Owner = "worker";
            entity.OwnerSession = "session-verify";
            entity.LeaseUntil = "2026-12-31T00:00:00Z";
        });

        // Act
        FleetTask verified = board.RecordVerification(
            task.Id,
            VerificationStatus.Pass,
            "evidence",
            session: "verifier-session");

        // Assert
        Assert.True(verified.Verified);
        Assert.Equal(TaskStatus.Review, verified.Status);
        Assert.Equal("worker", verified.Owner);
        Assert.Equal("session-verify", verified.OwnerSession);
        Assert.Equal("2026-12-31T00:00:00Z", verified.LeaseUntil);
        Assert.Equal(string.Empty, verified.Checkpoint);
        FleetTask stored = board.GetTask(task.Id, includeReviews: true);
        VerificationRecord verification = Assert.Single(stored.Verifications!);
        Assert.Equal(VerificationStatus.Pass, verification.Status);
        Assert.Equal("evidence", verification.Evidence);
        Assert.Equal("verifier-session", verification.Session);
        Assert.Equal("verified-head", verification.HeadSha);
        TaskEventRecord verificationEvent = Assert.Single(stored.Events!, item => item.Kind == "verification");
        Assert.Equal("PASS", verificationEvent.Data.GetProperty("status").GetString());
        Assert.Equal("verifier", verificationEvent.Actor);
    }

    [Fact]
    public void RecordVerificationFailReopensTheTaskAndRecordsTheCheckpoint()
    {
        // Arrange
        using var repo = new Repo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask task = AddTask(board, "verify fail");
        SetState(repo.Root, task.Id, entity =>
        {
            entity.Status = TaskStatus.Review;
            entity.HeadSha = "verified-head";
            entity.Owner = "worker";
            entity.OwnerSession = "session-verify";
            entity.LeaseUntil = "2026-12-31T00:00:00Z";
        });

        // Act
        FleetTask failed = board.RecordVerification(
            task.Id,
            VerificationStatus.Fail,
            "tests failed",
            headSha: "supplied-head");

        // Assert
        Assert.Equal(TaskStatus.Ready, failed.Status);
        Assert.False(failed.Verified);
        Assert.Null(failed.Owner);
        Assert.Null(failed.OwnerSession);
        Assert.Null(failed.LeaseUntil);
        Assert.Equal(
            $"\n[{failed.UpdatedAt}] VERIFICATION FAIL: tests failed\n",
            failed.Checkpoint);
        FleetTask stored = board.GetTask(task.Id, includeReviews: true);
        VerificationRecord verification = Assert.Single(stored.Verifications!);
        Assert.Equal(VerificationStatus.Fail, verification.Status);
        Assert.Equal("tests failed", verification.Evidence);
        Assert.Equal("supplied-head", verification.HeadSha);
        TaskEventRecord verificationEvent = Assert.Single(stored.Events!, item => item.Kind == "verification");
        Assert.Equal("FAIL", verificationEvent.Data.GetProperty("status").GetString());
        Assert.Equal("verifier", verificationEvent.Actor);
    }

    [Fact]
    public void FinishRejectsATaskOutsideReview()
    {
        // Arrange
        using var repo = new Repo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask task = AddTask(board, "idle finish", reviewCount: 0);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => board.Finish(task.Id));

        // Assert
        Assert.Equal("invalid_state", error.Code);
        Assert.Equal($"cannot finish {task.Id} in status backlog", error.Message);
        Assert.Equal(TaskStatus.Backlog, board.GetTask(task.Id).Status);
    }

    [Fact]
    public void FinishRejectsAReviewWithoutAnyApproval()
    {
        // Arrange
        using var repo = new Repo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask task = AddTask(board, "unapproved", reviewCount: 2);
        SetState(repo.Root, task.Id, entity => entity.Status = TaskStatus.Review);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => board.Finish(task.Id));

        // Assert
        Assert.Equal("review_incomplete", error.Code);
        Assert.Equal(
            $"{task.Id} has 0/2 approving reviewers; wait for review or record a degraded-review reason",
            error.Message);
        Assert.Equal(TaskStatus.Review, board.GetTask(task.Id).Status);
    }

    [Fact]
    public void FinishRejectsAPartialApprovalWithoutADegradedReason()
    {
        // Arrange
        using var repo = new Repo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask task = AddTask(board, "partial", reviewCount: 2);
        SetState(repo.Root, task.Id, entity => entity.Status = TaskStatus.Review);
        _ = board.RecordReview(task.Id, "primary", ReviewVerdict.Approve, summary: "ok");

        // Act
        FleetException error = Assert.Throws<FleetException>(() => board.Finish(task.Id));

        // Assert
        Assert.Equal("review_incomplete", error.Code);
        Assert.Equal(
            $"{task.Id} has 1/2 approving reviewers; wait for review or record a degraded-review reason",
            error.Message);
        Assert.Equal(TaskStatus.Review, board.GetTask(task.Id).Status);
    }

    [Fact]
    public void FinishCompletesAPartiallyApprovedTaskWithADegradedReason()
    {
        // Arrange
        using var repo = new Repo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask task = AddTask(board, "degraded finish", reviewCount: 2);
        SetState(repo.Root, task.Id, entity => entity.Status = TaskStatus.Review);
        _ = board.RecordReview(task.Id, "primary", ReviewVerdict.Approve, summary: "ok");

        // Act
        FleetTask finished = board.Finish(task.Id, "done", degradedReason: "single reviewer");

        // Assert
        Assert.Equal(TaskStatus.Done, finished.Status);
        Assert.NotNull(finished.CompletedAt);
        Assert.Null(finished.Owner);
        Assert.Null(finished.LeaseUntil);
        Assert.Contains(
            board.GetTask(task.Id, includeReviews: true).Events!,
            item => item.Kind == "finished");
    }

    [Fact]
    public void FinishRejectsAnUnverifiedTask()
    {
        // Arrange
        using var repo = new Repo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask task = AddTask(board, "unverified", reviewCount: 0, verifyRequired: true);
        SetState(repo.Root, task.Id, entity => entity.Status = TaskStatus.Review);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => board.Finish(task.Id));

        // Assert
        Assert.Equal("verify_incomplete", error.Code);
        Assert.Equal($"{task.Id} requires a PASS verification", error.Message);
        Assert.Equal(TaskStatus.Review, board.GetTask(task.Id).Status);
    }

    [Fact]
    public void FinishCompletesAVerifiedTask()
    {
        // Arrange
        using var repo = new Repo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask task = AddTask(board, "verified", reviewCount: 0, verifyRequired: true);
        SetState(repo.Root, task.Id, entity => entity.Status = TaskStatus.Review);
        _ = board.RecordVerification(task.Id, VerificationStatus.Pass, "pass");

        // Act
        FleetTask finished = board.Finish(task.Id);

        // Assert
        Assert.Equal(TaskStatus.Done, finished.Status);
    }

    [Fact]
    public void FinishRejectsForceForANonTrivialTask()
    {
        // Arrange
        using var repo = new Repo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask task = AddTask(board, "standard force", reviewCount: 0, risk: TaskRisk.Standard);
        SetState(repo.Root, task.Id, entity => entity.Status = TaskStatus.Review);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => board.Finish(task.Id, force: true));

        // Assert
        Assert.Equal("invalid_force", error.Code);
        Assert.Equal("--force is only allowed on trivial-risk tasks", error.Message);
        Assert.Equal(TaskStatus.Review, board.GetTask(task.Id).Status);
    }

    [Fact]
    public void FinishAllowsForceForATrivialTask()
    {
        // Arrange
        using var repo = new Repo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask task = AddTask(board, "trivial force", risk: TaskRisk.Trivial);
        SetState(repo.Root, task.Id, entity => entity.Status = TaskStatus.Review);

        // Act
        FleetTask finished = board.Finish(task.Id, force: true);

        // Assert
        Assert.Equal(TaskStatus.Done, finished.Status);
    }

    // Test kind: true external-boundary integration test. It keeps
    // one thin real-git check that a dirty temporary worktree is rejected
    // through the system git adapter; the decision itself is covered by
    // FinishRulesTests.
    [Fact]
    public void FinishRejectsADirtyRealWorktree()
    {
        // Arrange
        using var repo = new Repo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask task = AddTask(board, "dirty worktree", reviewCount: 0);
        var worktree = InitRepository(board.WorktreePath(task.Id));
        File.WriteAllText(Path.Combine(worktree, "dirty.txt"), "x\n");
        SetState(repo.Root, task.Id, entity =>
        {
            entity.Status = TaskStatus.Review;
            entity.Worktree = worktree;
        });

        // Act
        FleetException error = Assert.Throws<FleetException>(() => board.Finish(task.Id));

        // Assert
        Assert.Equal("dirty_worktree", error.Code);
        Assert.Equal("worktree has uncommitted changes", error.Message);
        Assert.Equal(TaskStatus.Review, board.GetTask(task.Id).Status);
    }

    // Test kind: true external-boundary integration test for the
    // moved-head refusal through the real git adapter.
    [Fact]
    public void FinishRejectsARealWorktreeWhoseHeadMoved()
    {
        // Arrange
        using var repo = new Repo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask task = AddTask(board, "moved worktree", reviewCount: 0);
        var worktree = InitRepository(board.WorktreePath(task.Id));
        _ = Commit(worktree, "committed");
        SetState(repo.Root, task.Id, entity =>
        {
            entity.Status = TaskStatus.Review;
            entity.Worktree = worktree;
            entity.HeadSha = new string('0', 40);
        });

        // Act
        FleetException error = Assert.Throws<FleetException>(() => board.Finish(task.Id));

        // Assert
        Assert.Equal("candidate_moved", error.Code);
        Assert.Equal("worktree moved after review", error.Message);
        Assert.Equal(TaskStatus.Review, board.GetTask(task.Id).Status);
    }

    // Test kind: true external-boundary integration test. A clean
    // repository without a commit has no HEAD to compare, so the task can still
    // finish; the pure table pins the same empty-actual-head branch.
    [Fact]
    public void FinishAllowsACleanRealWorktreeWithoutAHead()
    {
        // Arrange
        using var repo = new Repo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask task = AddTask(board, "clean worktree", reviewCount: 0);
        var worktree = InitRepository(board.WorktreePath(task.Id));
        SetState(repo.Root, task.Id, entity =>
        {
            entity.Status = TaskStatus.Review;
            entity.Worktree = worktree;
        });

        // Act
        FleetTask finished = board.Finish(task.Id);

        // Assert
        Assert.Equal(TaskStatus.Done, finished.Status);
    }

    // Test kind: one-Act collaboration tests over injected git and
    // filesystem ports. They assert persisted finish state, emitted events, and
    // the port interactions that prove no-diff integration and fail-closed gaps.
    [Fact]
    public void FinishPersistsNoDiffIntegrationUsingTheDeliveryBaseOverride()
    {
        // Arrange
        using var repo = new Repo();
        var baseSha = new string('a', 40);
        var git = new FinishGit
        {
            BaseRef = "origin/release",
            BaseHeadSha = baseSha,
            WorktreeHead = "reviewed-head",
        };
        var files = new FinishFileSystem(static _ => true);
        FleetBoard board = OpenFinishBoard(repo.Root, git, files);
        FleetTask task = AddReviewTask(board, "report only");
        var worktree = board.WorktreePath(task.Id);
        var branch = FleetBoard.BranchName(task.Id);
        _ = new FleetDeliveries(repo.Root, TestClocks.Real(), files).Save(new DeliveryRecord
        {
            TaskId = task.Id,
            Branch = branch,
            Provider = "github",
            BaseBranch = "release",
            BaseBranchOverride = "release",
        });

        // Act
        FleetTask finished = board.Finish(task.Id);

        // Assert
        Assert.Equal(TaskStatus.Done, finished.Status);
        Assert.NotNull(finished.IntegratedAt);
        Assert.NotNull(finished.CompletedAt);
        Assert.Equal(baseSha, finished.IntegrationSha);
        FleetTask stored = board.GetTask(task.Id, includeReviews: true);
        Assert.Equal(TaskStatus.Done, stored.Status);
        Assert.Equal(baseSha, stored.IntegrationSha);
        TaskEventRecord evidence = Assert.Single(stored.Events!, item => item.Kind == "finish_no_diff");
        Assert.Equal("origin/release", evidence.Data.GetProperty("base_ref").GetString());
        Assert.Equal(0, evidence.Data.GetProperty("ahead").GetInt32());
        TaskEventRecord finishedEvent = Assert.Single(stored.Events!, item => item.Kind == "finished");
        Assert.Equal("origin/release", finishedEvent.Data.GetProperty("no_diff_base").GetString());
        Assert.Contains("origin/release", git.RefChecks);
        Assert.Contains(
            git.OutCalls,
            call => call.Root == worktree
                    && call.Arguments.SequenceEqual(
                        ["rev-list", "--count", $"origin/release..refs/heads/{branch}"]));
        Assert.Contains(
            git.OutCalls,
            call => call.Root == worktree
                    && call.Arguments.SequenceEqual(["rev-parse", "HEAD"]));
        Assert.Contains(worktree, files.DirectoryChecks);
    }

    [Fact]
    public void FinishPersistsNoDiffIntegrationOnTheConfiguredBase()
    {
        // Arrange
        using var repo = new Repo();
        var baseSha = new string('b', 40);
        var git = new FinishGit { BaseHeadSha = baseSha, WorktreeHead = "reviewed-head" };
        var files = new FinishFileSystem(static _ => true);
        FleetBoard board = OpenFinishBoard(repo.Root, git, files);
        FleetTask task = AddReviewTask(board, "report only configured base");
        var worktree = board.WorktreePath(task.Id);
        var branch = FleetBoard.BranchName(task.Id);

        // Act
        FleetTask finished = board.Finish(task.Id);

        // Assert
        Assert.Equal(TaskStatus.Done, finished.Status);
        Assert.Equal(baseSha, finished.IntegrationSha);
        Assert.NotNull(finished.IntegratedAt);
        TaskEventRecord evidence = Assert.Single(
            board.GetTask(task.Id, includeReviews: true).Events!,
            item => item.Kind == "finish_no_diff");
        Assert.Equal("origin/main", evidence.Data.GetProperty("base_ref").GetString());
        Assert.Equal(0, evidence.Data.GetProperty("ahead").GetInt32());
        Assert.Contains("origin/main", git.RefChecks);
        Assert.Contains(
            git.OutCalls,
            call => call.Root == worktree
                    && call.Arguments.SequenceEqual(
                        ["rev-list", "--count", $"origin/main..refs/heads/{branch}"]));
        Assert.Contains(worktree, files.DirectoryChecks);
    }

    [Fact]
    public void TaskDetailProjectsNoDiffFinishReadinessThroughFakePorts()
    {
        // Arrange
        using var repo = new Repo();
        var git = new FinishGit { BaseHeadSha = new string('c', 40) };
        var files = new FinishFileSystem(static _ => true);
        FleetBoard board = OpenFinishBoard(repo.Root, git, files);
        FleetTask task = AddReviewTask(board, "report only projection");
        var worktree = board.WorktreePath(task.Id);
        var branch = FleetBoard.BranchName(task.Id);

        // Act
        FleetTask shown = board.GetTask(task.Id);

        // Assert
        Assert.True(shown.CanFinish);
        Assert.Equal(TaskStatus.Review, shown.Status);
        Assert.Contains("origin/main", git.RefChecks);
        Assert.Contains(
            git.OutCalls,
            call => call.Root == worktree
                    && call.Arguments.SequenceEqual(
                        ["rev-list", "--count", $"origin/main..refs/heads/{branch}"]));
        Assert.Contains(
            git.OutCalls,
            call => call.Root == worktree
                    && call.Arguments.SequenceEqual(["rev-parse", "origin/main"]));
        Assert.Contains(worktree, files.DirectoryChecks);
    }

    [Fact]
    public void TaskListProjectsNoDiffFinishReadinessThroughFakePorts()
    {
        // Arrange
        using var repo = new Repo();
        var git = new FinishGit();
        var files = new FinishFileSystem(static _ => true);
        FleetBoard board = OpenFinishBoard(repo.Root, git, files);
        FleetTask task = AddReviewTask(board, "report only list");
        var worktree = board.WorktreePath(task.Id);

        // Act
        FleetTask listed = Assert.Single(board.ListTasks(status: TaskStatus.Review));

        // Assert
        Assert.Equal(task.Id, listed.Id);
        Assert.True(listed.CanFinish);
        Assert.Contains("origin/main", git.RefChecks);
        Assert.Contains(worktree, files.DirectoryChecks);
    }

    [Fact]
    public void TaskDetailReportsCommittedTaskCannotFinishWithoutAMergedDelivery()
    {
        // Arrange
        using var repo = new Repo();
        var git = new FinishGit { Ahead = "1" };
        var files = new FinishFileSystem(static _ => true);
        FleetBoard board = OpenFinishBoard(repo.Root, git, files);
        FleetTask task = AddReviewTask(board, "delivered change detail");
        var worktree = board.WorktreePath(task.Id);
        var branch = FleetBoard.BranchName(task.Id);

        // Act
        FleetTask shown = board.GetTask(task.Id);

        // Assert
        Assert.False(shown.CanFinish);
        Assert.Equal(TaskStatus.Review, shown.Status);
        Assert.Contains(
            git.OutCalls,
            call => call.Root == worktree
                    && call.Arguments.SequenceEqual(
                        ["rev-list", "--count", $"origin/main..refs/heads/{branch}"]));
    }

    [Fact]
    public void TaskListReportsCommittedTaskCannotFinishWithoutAMergedDelivery()
    {
        // Arrange
        using var repo = new Repo();
        var git = new FinishGit { Ahead = "1" };
        var files = new FinishFileSystem(static _ => true);
        FleetBoard board = OpenFinishBoard(repo.Root, git, files);
        FleetTask task = AddReviewTask(board, "delivered change list");
        var worktree = board.WorktreePath(task.Id);
        var branch = FleetBoard.BranchName(task.Id);

        // Act
        FleetTask listed = Assert.Single(board.ListTasks(status: TaskStatus.Review));

        // Assert
        Assert.Equal(task.Id, listed.Id);
        Assert.False(listed.CanFinish);
        Assert.Contains(
            git.OutCalls,
            call => call.Root == worktree
                    && call.Arguments.SequenceEqual(
                        ["rev-list", "--count", $"origin/main..refs/heads/{branch}"]));
    }

    [Fact]
    public void StatusSummaryExcludesIntegratedNoDiffFinishFromAwaitingIntegration()
    {
        // Arrange
        using var repo = new Repo();
        var git = new FinishGit();
        var files = new FinishFileSystem(static _ => true);
        FleetBoard board = OpenFinishBoard(repo.Root, git, files);
        FleetTask task = AddTask(board, "integrated no-diff finish", reviewCount: 0);
        const string integratedAt = "2026-12-01T00:00:00Z";
        SetState(repo.Root, task.Id, entity =>
        {
            entity.Status = TaskStatus.Done;
            entity.CompletedAt = integratedAt;
            entity.IntegratedAt = integratedAt;
            entity.IntegrationSha = new string('d', 40);
        });

        // Act
        BoardStatus status = board.StatusSummary();

        // Assert
        Assert.Empty(status.DoneUnintegrated);
        Assert.DoesNotContain(
            status.Reasons,
            reason => reason.Contains("awaiting integration", StringComparison.Ordinal));
        Assert.Equal(1, status.Counts.Done);
    }

    [Fact]
    public void ArchiveSucceedsForANoDiffIntegratedTaskThroughFakePorts()
    {
        // Arrange
        using var repo = new Repo();
        var git = new FinishGit();
        var files = new FinishFileSystem(static _ => true);
        FleetBoard board = OpenFinishBoard(repo.Root, git, files);
        FleetTask task = AddTask(board, "archived no-diff finish", reviewCount: 0);
        const string integratedAt = "2026-12-01T00:00:00Z";
        SetState(repo.Root, task.Id, entity =>
        {
            entity.Status = TaskStatus.Done;
            entity.CompletedAt = integratedAt;
            entity.IntegratedAt = integratedAt;
            entity.IntegrationSha = new string('e', 40);
        });

        // Act
        FleetTask archived = board.ArchiveTask(task.Id, "cleanup");

        // Assert
        Assert.NotNull(archived.ArchivedAt);
        FleetTask stored = board.GetTask(task.Id, includeReviews: true);
        Assert.NotNull(stored.ArchivedAt);
        Assert.Equal(archived.ArchivedAt, stored.ArchivedAt);
        TaskEventRecord archivedEvent = Assert.Single(stored.Events!, item => item.Kind == "archived");
        Assert.Equal("cleanup", archivedEvent.Data.GetProperty("reason").GetString());
        Assert.Equal("done", archivedEvent.Data.GetProperty("previous_status").GetString());
        Assert.Empty(board.ListTasks());
        Assert.Single(board.ListTasks(includeArchived: true));
        Assert.Contains(
            Path.GetDirectoryName(FleetRoot.ArchivesPath(repo.Root))!,
            files.CreatedDirectories);
    }

    [Fact]
    public void FinishRefusesAReviewedTaskWithCommitsAndNoMergedDelivery()
    {
        // Arrange
        using var repo = new Repo();
        var git = new FinishGit { Ahead = "1" };
        var files = new FinishFileSystem(static _ => true);
        FleetBoard board = OpenFinishBoard(repo.Root, git, files);
        FleetTask task = AddReviewTask(board, "delivered change");
        var worktree = board.WorktreePath(task.Id);
        var branch = FleetBoard.BranchName(task.Id);
        var eventsBefore = board.GetTask(task.Id, includeReviews: true).Events!.Count;

        // Act
        FleetException rejected = Assert.Throws<FleetException>(() => board.Finish(task.Id));

        // Assert
        Assert.Equal("delivery_incomplete", rejected.Code);
        Assert.Contains(
            $"refs/heads/{branch} is 1 commit(s) ahead of origin/main",
            rejected.Message,
            StringComparison.Ordinal);
        FleetTask stored = board.GetTask(task.Id, includeReviews: true);
        Assert.Equal(TaskStatus.Review, stored.Status);
        Assert.Null(stored.IntegratedAt);
        Assert.Equal(eventsBefore, stored.Events!.Count);
        Assert.Contains(
            git.OutCalls,
            call => call.Root == worktree
                    && call.Arguments.SequenceEqual(
                        ["rev-list", "--count", $"origin/main..refs/heads/{branch}"]));
        Assert.Empty(git.RunCalls);
    }

    [Fact]
    public void FinishRefusesNoDiffByCountingTheTaskBranchInsteadOfWorktreeHead()
    {
        // Arrange
        using var repo = new Repo();
        var git = new FinishGit { Ahead = "1", WorktreeHead = "origin/main" };
        var files = new FinishFileSystem(static _ => true);
        FleetBoard board = OpenFinishBoard(repo.Root, git, files);
        FleetTask task = AddReviewTask(board, "report only detached");
        var worktree = board.WorktreePath(task.Id);
        var branch = FleetBoard.BranchName(task.Id);

        // Act
        FleetException rejected = Assert.Throws<FleetException>(() => board.Finish(task.Id));

        // Assert
        Assert.Equal("delivery_incomplete", rejected.Code);
        Assert.Contains(
            $"refs/heads/{branch} is 1 commit(s) ahead of origin/main",
            rejected.Message,
            StringComparison.Ordinal);
        Assert.Equal(TaskStatus.Review, board.GetTask(task.Id).Status);
        Assert.Contains(
            git.OutCalls,
            call => call.Root == worktree
                    && call.Arguments.SequenceEqual(
                        ["rev-list", "--count", $"origin/main..refs/heads/{branch}"]));
        Assert.DoesNotContain(
            git.OutCalls,
            call => call.Arguments.Length == 3
                    && call.Arguments[0] == "rev-list"
                    && call.Arguments[2].Contains("HEAD", StringComparison.Ordinal));
        Assert.Empty(git.RunCalls);
    }

    [Fact]
    public void FinishRefusesANoDiffTaskWhoseTaskBranchCannotBeResolved()
    {
        // Arrange
        using var repo = new Repo();
        var git = new FinishGit { Ahead = null };
        var files = new FinishFileSystem(static _ => true);
        FleetBoard board = OpenFinishBoard(repo.Root, git, files);
        FleetTask task = AddReviewTask(board, "report only", entity => entity.Branch = "missing-branch");
        var worktree = board.WorktreePath(task.Id);

        // Act
        FleetException rejected = Assert.Throws<FleetException>(() => board.Finish(task.Id));

        // Assert
        Assert.Equal("delivery_incomplete", rejected.Code);
        Assert.Contains(
            "cannot resolve refs/heads/missing-branch",
            rejected.Message,
            StringComparison.Ordinal);
        Assert.Equal(TaskStatus.Review, board.GetTask(task.Id).Status);
        Assert.Contains(
            git.OutCalls,
            call => call.Root == worktree
                    && call.Arguments.SequenceEqual(
                        ["rev-list", "--count", "origin/main..refs/heads/missing-branch"]));
    }

    [Fact]
    public void FinishRefusesANoDiffTaskWithAMissingWorktreeOnARemoteBackedBoard()
    {
        // Arrange
        using var repo = new Repo();
        var git = new FinishGit();
        var files = new FinishFileSystem(static _ => false);
        FleetBoard board = OpenFinishBoard(repo.Root, git, files);
        FleetTask task = AddReviewTask(board, "missing worktree");
        var worktree = board.WorktreePath(task.Id);

        // Act
        FleetException rejected = Assert.Throws<FleetException>(() => board.Finish(task.Id));

        // Assert
        Assert.Equal("delivery_incomplete", rejected.Code);
        Assert.Contains(
            "the task worktree is missing",
            rejected.Message,
            StringComparison.Ordinal);
        Assert.Equal(TaskStatus.Review, board.GetTask(task.Id).Status);
        Assert.Contains(worktree, files.DirectoryChecks);
        Assert.Empty(git.RefChecks);
        Assert.Empty(git.RunCalls);
    }

    [Fact]
    public void FinishRefusesWhenTheRemoteBaseIsMissingEvenIfTheLocalBaseMatches()
    {
        // Arrange
        using var repo = new Repo();
        var git = new FinishGit { BaseExists = false };
        var files = new FinishFileSystem(static _ => true);
        FleetBoard board = OpenFinishBoard(repo.Root, git, files);
        FleetTask task = AddReviewTask(board, "locally merged");

        // Act
        FleetException rejected = Assert.Throws<FleetException>(() => board.Finish(task.Id));

        // Assert
        Assert.Equal("delivery_incomplete", rejected.Code);
        Assert.Contains(
            "origin/main cannot be resolved",
            rejected.Message,
            StringComparison.Ordinal);
        Assert.Equal(TaskStatus.Review, board.GetTask(task.Id).Status);
        Assert.Contains("origin/main", git.RefChecks);
        Assert.Empty(git.RunCalls);
    }

    [Fact]
    public void FinishRefusesANoDiffTaskWithoutAWorktreeOnARemoteBackedBoard()
    {
        // Arrange
        using var repo = new Repo();
        var git = new FinishGit();
        var files = new FinishFileSystem(static _ => false);
        FleetBoard board = OpenFinishBoard(repo.Root, git, files);
        FleetTask task = AddReviewTask(board, "no worktree", entity => entity.Worktree = null);

        // Act
        FleetException rejected = Assert.Throws<FleetException>(() => board.Finish(task.Id));

        // Assert
        Assert.Equal("delivery_incomplete", rejected.Code);
        Assert.Contains(
            "the task worktree is missing",
            rejected.Message,
            StringComparison.Ordinal);
        Assert.Equal(TaskStatus.Review, board.GetTask(task.Id).Status);
        Assert.Empty(files.DirectoryChecks);
        Assert.Empty(git.RefChecks);
        Assert.Empty(git.RunCalls);
    }

    [Fact]
    public void ListTasksKeepsTheFirstDuplicateDeliveryRecordForFinishReadiness()
    {
        // Arrange
        using var repo = new Repo();
        var git = new FinishGit { Ahead = "1" };
        var files = new FinishFileSystem(static _ => true);
        FleetBoard board = OpenFinishBoard(repo.Root, git, files);
        FleetTask task = AddReviewTask(board, "duplicate delivery");
        var worktree = board.WorktreePath(task.Id);
        var branch = FleetBoard.BranchName(task.Id);
        var path = FleetRoot.DeliveriesPath(repo.Root);
        files.CreateDirectory(Path.GetDirectoryName(path)!);
        files.WriteAllText(path, $$"""
            {
              "schema": 1,
              "tasks": [
                { "task_id": "{{task.Id}}", "branch": "{{branch}}", "provider": "github" },
                { "task_id": "{{task.Id}}", "branch": "{{branch}}", "provider": "github", "merged": true }
              ]
            }
            """);

        // Act
        IReadOnlyList<FleetTask> listed = board.ListTasks();

        // Assert
        FleetTask projected = Assert.Single(listed);
        Assert.Equal(task.Id, projected.Id);
        Assert.False(projected.CanFinish);
        Assert.Contains("origin/main", git.RefChecks);
        Assert.Contains(
            git.OutCalls,
            call => call.Root == worktree
                    && call.Arguments.SequenceEqual(
                        ["rev-list", "--count", $"origin/main..refs/heads/{branch}"]));
    }

    // -------------------------------------------------- cancel and reschedule

    [Fact]
    public void CancelRejectsInProgressAndTerminalWork()
    {
        using var repo = new Repo();
        FleetBoard board = TestBoards.Open(repo.Root);
        _ = AddReady(board, "doing cancel");
        FleetTask doing = board.ClaimNext("worker")!;
        FleetException inProgress = Assert.Throws<FleetException>(() => board.CancelTask(doing.Id, "stop"));
        Assert.Equal("invalid_state", inProgress.Code);

        FleetTask review = AddTask(board, "review cancel");
        SetState(repo.Root, review.Id, entity => entity.Status = TaskStatus.Review);
        FleetException inReview = Assert.Throws<FleetException>(() => board.CancelTask(review.Id, "stop"));
        Assert.Equal("invalid_state", inReview.Code);

        FleetTask done = AddTask(board, "done cancel");
        SetState(repo.Root, done.Id, entity => entity.Status = TaskStatus.Done);
        FleetException finished = Assert.Throws<FleetException>(() => board.CancelTask(done.Id, "stop"));
        Assert.Equal("invalid_state", finished.Code);

        FleetException unknown = Assert.Throws<FleetException>(() => board.CancelTask("T-9999", "stop"));
        Assert.Equal("unknown_task", unknown.Code);

        FleetTask idle = AddTask(board, "idle cancel");
        FleetTask cancelled = board.CancelTask(idle.Id, "obsolete");

        Assert.Equal(TaskStatus.Cancelled, cancelled.Status);
        Assert.Equal("obsolete", cancelled.BlockedReason);
        Assert.Null(cancelled.Owner);
    }

    [Theory]
    [InlineData(TaskStatus.Done)]
    [InlineData(TaskStatus.Cancelled)]
    public void BlockTaskRejectsTerminalWork(TaskStatus status)
    {
        // Arrange
        using var repo = new Repo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask task = AddTask(board, "terminal block");
        SetState(repo.Root, task.Id, entity => entity.Status = status);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => board.BlockTask(task.Id, "again"));

        // Assert
        Assert.Equal("invalid_state", error.Code);
        Assert.Equal(
            $"cannot block {task.Id} in status {status.ToDb()}",
            error.Message);
    }

    [Fact]
    public void UnblockReturnsBlockedTasksToReadyWithAFreshRetryBudget()
    {
        using var repo = new Repo();
        FleetBoard board = TestBoards.Open(repo.Root);
        _ = AddReady(board, "unblock");
        FleetTask claimed = board.ClaimNext("worker")!;
        _ = board.BlockTask(claimed.Id, "waiting");

        FleetTask unblocked = board.Unblock(claimed.Id);

        Assert.Equal(TaskStatus.Ready, unblocked.Status);
        Assert.Equal(0, unblocked.Attempts);
        Assert.Null(unblocked.BlockedReason);
        Assert.Null(unblocked.Owner);
        Assert.Null(unblocked.LeaseUntil);
        Assert.Contains(
            board.GetTask(claimed.Id, includeReviews: true).Events!,
            item => item.Kind == "unblocked");

        FleetException unknown = Assert.Throws<FleetException>(() => board.Unblock("T-9999"));
        Assert.Equal("unknown_task", unknown.Code);

        FleetTask idle = AddTask(board, "idle unblock");
        FleetException invalid = Assert.Throws<FleetException>(() => board.Unblock(idle.Id));
        Assert.Equal("invalid_state", invalid.Code);
    }

    [Fact]
    public void RetryRequeuesUnfinishedTasksOnly()
    {
        using var repo = new Repo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask blocked = AddTask(board, "blocked retry");
        _ = board.BlockTask(blocked.Id, "waiting");
        SetState(repo.Root, blocked.Id, entity => entity.Attempts = 2);

        FleetTask retried = board.Retry(blocked.Id);

        Assert.Equal(TaskStatus.Ready, retried.Status);
        Assert.Equal(0, retried.Attempts);
        Assert.Null(retried.BlockedReason);
        Assert.Null(retried.Owner);
        Assert.Contains(
            board.GetTask(blocked.Id, includeReviews: true).Events!,
            item => item.Kind == "retry");

        FleetTask done = AddTask(board, "done retry");
        SetState(repo.Root, done.Id, entity => entity.Status = TaskStatus.Done);
        FleetException finished = Assert.Throws<FleetException>(() => board.Retry(done.Id));
        Assert.Equal("invalid_state", finished.Code);

        FleetTask cancelled = AddTask(board, "cancelled retry");
        SetState(repo.Root, cancelled.Id, entity => entity.Status = TaskStatus.Cancelled);
        FleetException cancelledError = Assert.Throws<FleetException>(() => board.Retry(cancelled.Id));
        Assert.Equal("invalid_state", cancelledError.Code);

        FleetException unknown = Assert.Throws<FleetException>(() => board.Retry("T-9999"));
        Assert.Equal("unknown_task", unknown.Code);
    }

    // -------------------------------------------------------------- recover

    [Fact]
    public void RecoverRequeuesExpiredLeases()
    {
        using var repo = new Repo();
        Configure(repo.Root, config => config.Wip.Doing = 8);
        FleetBoard board = TestBoards.Open(repo.Root);

        FleetTask noLease = AddTask(board, "no lease");
        SetState(repo.Root, noLease.Id, entity =>
        {
            entity.Status = TaskStatus.Doing;
            entity.Owner = "worker";
            entity.Attempts = 2;
        });

        FleetTask expiredTask = AddReady(board, "expired lease");
        FleetTask expired = board.ClaimTask(expiredTask.Id, "worker", null, leaseMinutes: -5);

        FleetTask liveTask = AddReady(board, "live lease");
        FleetTask live = board.ClaimTask(liveTask.Id, "worker", null, leaseMinutes: 90);

        IReadOnlyList<RecoveredTask> recovered = board.Recover();

        Assert.Equal(2, recovered.Count);
        RecoveredTask requeuedNoLease = Assert.Single(recovered, item => item.Id == noLease.Id);
        Assert.Equal(TaskStatus.Ready, requeuedNoLease.Status);
        Assert.Null(requeuedNoLease.Reason);
        RecoveredTask requeuedExpired = Assert.Single(recovered, item => item.Id == expired.Id);
        Assert.Equal(TaskStatus.Ready, requeuedExpired.Status);
        Assert.Null(requeuedExpired.Reason);

        FleetTask noLeaseState = board.GetTask(noLease.Id);
        Assert.Equal(TaskStatus.Ready, noLeaseState.Status);
        Assert.Null(noLeaseState.Owner);
        Assert.Null(noLeaseState.LeaseUntil);
        Assert.Contains(
            "LEASE EXPIRED after 2 attempt(s); requeued.",
            noLeaseState.Checkpoint,
            StringComparison.Ordinal);
        Assert.Equal(TaskStatus.Doing, board.GetTask(live.Id).Status);
        Assert.Contains(
            board.GetTask(expired.Id, includeReviews: true).Events!,
            item => item.Kind == "lease_expired");
        Assert.Empty(board.Recover());
    }

    [Fact]
    public void RecoverBlocksTasksThatExhaustedTheirAttempts()
    {
        using var repo = new Repo();
        Configure(repo.Root, config =>
        {
            config.MaxAttempts = 1;
            config.Wip.Doing = 8;
        });
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask task = AddReady(board, "exhausted lease");
        FleetTask claimed = board.ClaimTask(task.Id, "worker", null, leaseMinutes: -5);
        Assert.Equal(1, claimed.Attempts);

        IReadOnlyList<RecoveredTask> recovered = board.Recover();

        RecoveredTask entry = Assert.Single(recovered);
        Assert.Equal(task.Id, entry.Id);
        Assert.Equal(TaskStatus.Blocked, entry.Status);
        Assert.Equal("lease expired after 1 attempts", entry.Reason);
        FleetTask blocked = board.GetTask(task.Id);
        Assert.Equal(TaskStatus.Blocked, blocked.Status);
        Assert.Equal("lease expired after 1 attempts", blocked.BlockedReason);
        Assert.Null(blocked.Owner);
        Assert.Null(blocked.LeaseUntil);
    }

    // --------------------------------------------------------------- guards

    [Fact]
    public void LifecycleGuardsRejectMissingTasksAndUnexpectedStatuses()
    {
        using var repo = new Repo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask task = AddTask(board, "guards");
        using FleetDbContext database = new FleetDbContextFactory(repo.Root).Create();

        FleetException unknown = Assert.Throws<FleetException>(() => FleetBoard.RequireTask(database, "T-9999"));
        Assert.Equal("unknown_task", unknown.Code);
        TaskEntity entity = FleetBoard.RequireTask(database, task.Id);
        Assert.Equal(task.Id, entity.Id);

        FleetBoard.RequireStatus(entity, TaskStatus.Backlog, "unexpected");
        FleetException invalid = Assert.Throws<FleetException>(
            () => FleetBoard.RequireStatus(entity, TaskStatus.Doing, "cannot move", "not_claimable"));
        Assert.Equal("not_claimable", invalid.Code);
        Assert.Equal("cannot move", invalid.Message);
    }

    [Fact]
    public void RequeueExpiredLeavesTasksThatAreNoLongerInProgressAlone()
    {
        using var repo = new Repo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask idle = AddTask(board, "idle requeue");

        var released = board.RequeueExpired(idle.Id, 1, TaskStatus.Ready, null, "fleetd");

        Assert.False(released);
        Assert.Equal(TaskStatus.Backlog, board.GetTask(idle.Id).Status);
    }

    [Fact]
    public void RequeueExpiredReleasesExpiredDoingTasks()
    {
        using var repo = new Repo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask doing = AddTask(board, "doing requeue");
        SetState(repo.Root, doing.Id, entity => entity.Status = TaskStatus.Doing);

        var released = board.RequeueExpired(doing.Id, 0, TaskStatus.Ready, null, "fleetd");

        Assert.True(released);
        Assert.Equal(TaskStatus.Ready, board.GetTask(doing.Id).Status);
    }

    [Fact]
    public void RequeueExpiredRejectsUnknownTasks()
    {
        using var repo = new Repo();
        FleetBoard board = TestBoards.Open(repo.Root);

        FleetException error = Assert.Throws<FleetException>(
            () => board.RequeueExpired("T-9999", 1, TaskStatus.Ready, null, "fleetd"));

        Assert.Equal("unknown_task", error.Code);
    }

    [Theory]
    [InlineData(90, 1)]
    [InlineData(-5, 2)]
    public void RequeueExpiredKeepsTasksWhoseLeaseWasRenewedOrClaimMoved(int leaseMinutesNow, int scannedAttempts)
    {
        using var repo = new Repo();
        Configure(repo.Root, config => config.Wip.Doing = 8);
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask task = AddReady(board, "renewed");
        FleetTask claimed = board.ClaimTask(task.Id, "worker", null, leaseMinutes: leaseMinutesNow);
        Assert.Equal(1, claimed.Attempts);

        var released = board.RequeueExpired(task.Id, scannedAttempts, TaskStatus.Ready, null, "fleetd");

        Assert.False(released);
        Assert.Equal(TaskStatus.Doing, board.GetTask(task.Id).Status);
    }

    // -------------------------------------------------------------- helpers

    private static FleetTask AddTask(
        FleetBoard board,
        string title,
        int? reviewCount = null,
        bool? verifyRequired = null,
        TaskRisk risk = TaskRisk.Standard,
        bool ready = false,
        TaskSize size = TaskSize.Xs,
        string acceptance = "done",
        int priority = 50,
        IReadOnlyList<string>? touches = null,
        IReadOnlyList<string>? dependsOn = null)
    {
        FleetTask created = board.AddTask(new AddTaskRequest
        {
            Title = title,
            Acceptance = acceptance,
            Size = size,
            Risk = risk,
            ReviewCount = reviewCount,
            VerifyRequired = verifyRequired,
            Ready = ready,
            Priority = priority,
            Touches = touches,
            DependsOn = dependsOn,
        });

        // Task defaults such as trivial risk, zero reviews, and extra-small
        // size coincide with the CLR defaults the SQLite schema treats as
        // "unset", so pin the intended values explicitly.
        var effectiveReviewCount = reviewCount ?? risk switch
        {
            TaskRisk.Trivial => 0,
            TaskRisk.Standard => 1,
            TaskRisk.Risky => 2,
            _ => 1,
        };
        SetState(board.Root, created.Id, entity =>
        {
            entity.Size = size;
            entity.Risk = risk;
            entity.ReviewCount = effectiveReviewCount;
            entity.VerifyRequired = verifyRequired ?? risk == TaskRisk.Risky;
        });
        return board.GetTask(created.Id);
    }

    private static FleetTask AddReady(FleetBoard board, string title) =>
        AddTask(board, title, ready: true);

    private static FleetTask AddReviewTask(
        FleetBoard board,
        string title,
        Action<TaskEntity>? configure = null)
    {
        FleetTask task = AddTask(board, title, reviewCount: 0);
        SetState(board.Root, task.Id, entity =>
        {
            entity.Status = TaskStatus.Review;
            entity.Worktree = board.WorktreePath(task.Id);
            entity.Branch = FleetBoard.BranchName(task.Id);
            entity.HeadSha = "reviewed-head";
            configure?.Invoke(entity);
        });
        return task;
    }

    private static void Configure(string root, Action<FleetConfig> change)
    {
        var config = FleetConfig.Load(root, TestFiles.FileSystem);
        change(config);
        config.Save(root, TestFiles.FileSystem);
    }

    private static void SetState(string root, string taskId, Action<TaskEntity> mutate)
    {
        using FleetDbContext database = new FleetDbContextFactory(root).Create();
        TaskEntity entity = database.Tasks.Single(task => task.Id == taskId);
        mutate(entity);
        entity.UpdatedAt = FleetTime.Format(DateTimeOffset.UtcNow);
        database.SaveChanges();
    }

    private static void AddEvent(string root, string taskId, string kind, object data)
    {
        using FleetDbContext database = new FleetDbContextFactory(root).Create();
        database.LogEvent(TestClocks.Real(), taskId, kind, "worker", data);
        database.SaveChanges();
    }

    private static string InitRepository(string path)
    {
        Directory.CreateDirectory(path);
        GitRunner.Ensure(path, "init", "-q", "--initial-branch=main");
        GitRunner.Ensure(path, "config", "user.email", "fleet@example.test");
        GitRunner.Ensure(path, "config", "user.name", "Fleet Test");
        GitRunner.Ensure(path, "config", "commit.gpgsign", "false");
        return path;
    }

    private static string Commit(string worktree, string message)
    {
        File.WriteAllText(Path.Combine(worktree, "change.txt"), message + "\n");
        GitRunner.Ensure(worktree, "add", "change.txt");
        GitRunner.Ensure(worktree, "-c", "commit.gpgsign=false", "commit", "-q", "-m", message);
        return GitRunner.Out(worktree, ["rev-parse", "HEAD"])!;
    }

    private static int CountOccurrences(string text, string value) =>
        text.Split(value, StringSplitOptions.None).Length - 1;

    private static FleetBoard OpenSubmitBoard(string root, IGit git, IFleetFileSystem files) =>
        OpenClaimBoard(root, git, files);

    private static FleetBoard OpenClaimBoard(string root, IGit git, IFleetFileSystem files) =>
        OpenFinishBoard(root, git, files);
    private static FleetBoard OpenFinishBoard(string root, IGit git, IFleetFileSystem files)
    {
        var processes = new SystemProcessRunner();
        return TestBoards.Open(
            root,
            new FileSystemAttachmentStore(root),
            git,
            new SystemDeliveryProcess(processes, git),
            processes,
            files);
    }

    private sealed class SubmitGit : IGit
    {
        public GitResult RunResult { get; init; } = new(0, string.Empty, string.Empty);

        public string? OutResult { get; init; }

        public List<(string Root, string[] Arguments)> RunCalls { get; } = [];

        public List<(string Root, string[] Arguments)> OutCalls { get; } = [];

        public GitResult Run(string root, params string[] arguments)
        {
            RunCalls.Add((root, arguments));
            return RunResult;
        }

        public string? Out(string root, IReadOnlyList<string> arguments, string? fallback = null)
        {
            OutCalls.Add((root, [.. arguments]));
            return OutResult ?? fallback;
        }

        public bool BranchExists(string root, string branch) => false;

        public bool RefExists(string root, string reference) => false;

        public string? CurrentBranch(string root) => "main";

        public bool IsInsideWorkTree(string root) => true;

        public PathListing ListPaths(string root, int sampleLimit = 0, int timeoutMilliseconds = 60_000) =>
            new(0, []);
    }

    private sealed class SubmitFileSystem(bool directoryExists) : IFleetFileSystem
    {
        private readonly SystemFleetFileSystem _inner = new();

        public List<string> DirectoryChecks { get; } = [];

        public bool DirectoryExists(string path)
        {
            DirectoryChecks.Add(path);
            return directoryExists;
        }

        public bool FileExists(string path) => _inner.FileExists(path);

        public string ReadAllText(string path) => _inner.ReadAllText(path);

        public string ReadAllText(string path, Encoding encoding) => _inner.ReadAllText(path, encoding);

        public long GetFileLength(string path) => _inner.GetFileLength(path);

        public void WriteAllText(string path, string contents) => _inner.WriteAllText(path, contents);

        public void WriteAllText(string path, string contents, Encoding encoding) =>
            _inner.WriteAllText(path, contents, encoding);

        public void AppendAllText(string path, string contents, Encoding encoding) =>
            _inner.AppendAllText(path, contents, encoding);

        public byte[] ReadAllBytes(string path) => _inner.ReadAllBytes(path);

        public byte[] ReadAllBytesShared(string path) => _inner.ReadAllBytesShared(path);

        public void WriteAllBytes(string path, byte[] content) => _inner.WriteAllBytes(path, content);

        public void Move(string source, string destination) => _inner.Move(source, destination);

        public void MoveWithoutOverwrite(string source, string destination) =>
            _inner.MoveWithoutOverwrite(source, destination);

        public void MoveDirectory(string source, string destination) =>
            _inner.MoveDirectory(source, destination);

        public void DeleteFile(string path) => _inner.DeleteFile(path);

        public void DeleteDirectory(string path, bool recursive) => _inner.DeleteDirectory(path, recursive);

        public void CreateDirectory(string path) => _inner.CreateDirectory(path);

        public string NewTemporaryPath(string prefix, string extension) =>
            _inner.NewTemporaryPath(prefix, extension);

        public IReadOnlyList<string> GetFileSystemEntries(string path) =>
            _inner.GetFileSystemEntries(path);

        public void CreatePrivateDirectory(string path) => _inner.CreatePrivateDirectory(path);

        public Stream OpenExclusive(string path) => _inner.OpenExclusive(path);

        public int ProcessId => _inner.ProcessId;

        public string NewLine => _inner.NewLine;

        public string HomeDirectory => _inner.HomeDirectory;
    }

    private sealed class FinishGit : IGit
    {
        public string? RemoteUrl { get; init; } = "https://example.test/repo.git";

        public string BaseRef { get; init; } = "origin/main";

        public bool BaseExists { get; init; } = true;

        public string? Ahead { get; init; } = "0";

        public string? BaseHeadSha { get; init; } = new string('0', 40);

        public string? WorktreeHead { get; init; }

        public List<(string Root, string[] Arguments)> RunCalls { get; } = [];

        public List<(string Root, string[] Arguments)> OutCalls { get; } = [];

        public List<string> RefChecks { get; } = [];

        public GitResult Run(string root, params string[] arguments)
        {
            RunCalls.Add((root, arguments));
            return new GitResult(0, string.Empty, string.Empty);
        }

        public string? Out(string root, IReadOnlyList<string> arguments, string? fallback = null)
        {
            OutCalls.Add((root, [.. arguments]));
            return ResolveOut(arguments, fallback);
        }

        private string? ResolveOut(IReadOnlyList<string> arguments, string? fallback)
        {
            if (IsRemoteOrigin(arguments))
            {
                return RemoteUrl ?? fallback;
            }

            if (IsRevListCount(arguments))
            {
                return Ahead ?? fallback;
            }

            if (IsWorktreeHead(arguments))
            {
                return WorktreeHead ?? fallback;
            }

            if (IsRevParse(arguments))
            {
                return BaseHeadSha ?? fallback;
            }

            return fallback;
        }

        private static bool IsRemoteOrigin(IReadOnlyList<string> arguments) =>
            arguments.Count == 3
            && arguments[0] == "remote"
            && arguments[1] == "get-url"
            && arguments[2] == "origin";

        private static bool IsRevListCount(IReadOnlyList<string> arguments) =>
            arguments.Count == 3 && arguments[0] == "rev-list" && arguments[1] == "--count";

        private static bool IsWorktreeHead(IReadOnlyList<string> arguments) =>
            arguments.Count == 2 && arguments[0] == "rev-parse" && arguments[1] == "HEAD";

        private static bool IsRevParse(IReadOnlyList<string> arguments) =>
            arguments.Count == 2 && arguments[0] == "rev-parse";

        public bool BranchExists(string root, string branch) => false;

        public bool RefExists(string root, string reference)
        {
            RefChecks.Add(reference);
            return BaseExists && string.Equals(reference, BaseRef, StringComparison.Ordinal);
        }

        public string? CurrentBranch(string root) => "main";

        public bool IsInsideWorkTree(string root) => true;

        public PathListing ListPaths(string root, int sampleLimit = 0, int timeoutMilliseconds = 60_000) =>
            new(0, []);
    }

    private sealed class FinishFileSystem(Func<string, bool> directoryExists) : IFleetFileSystem
    {
        private readonly SystemFleetFileSystem _inner = new();

        public List<string> DirectoryChecks { get; } = [];

        public List<string> CreatedDirectories { get; } = [];

        public bool DirectoryExists(string path)
        {
            DirectoryChecks.Add(path);
            return directoryExists(path);
        }

        public bool FileExists(string path) => _inner.FileExists(path);

        public string ReadAllText(string path) => _inner.ReadAllText(path);

        public string ReadAllText(string path, Encoding encoding) => _inner.ReadAllText(path, encoding);

        public long GetFileLength(string path) => _inner.GetFileLength(path);

        public void WriteAllText(string path, string contents) => _inner.WriteAllText(path, contents);

        public void WriteAllText(string path, string contents, Encoding encoding) =>
            _inner.WriteAllText(path, contents, encoding);

        public void AppendAllText(string path, string contents, Encoding encoding) =>
            _inner.AppendAllText(path, contents, encoding);

        public byte[] ReadAllBytes(string path) => _inner.ReadAllBytes(path);

        public byte[] ReadAllBytesShared(string path) => _inner.ReadAllBytesShared(path);

        public void WriteAllBytes(string path, byte[] content) => _inner.WriteAllBytes(path, content);

        public void Move(string source, string destination) => _inner.Move(source, destination);

        public void MoveWithoutOverwrite(string source, string destination) =>
            _inner.MoveWithoutOverwrite(source, destination);

        public void MoveDirectory(string source, string destination) =>
            _inner.MoveDirectory(source, destination);

        public void DeleteFile(string path) => _inner.DeleteFile(path);

        public void DeleteDirectory(string path, bool recursive) => _inner.DeleteDirectory(path, recursive);

        public string NewTemporaryPath(string prefix, string extension) =>
            _inner.NewTemporaryPath(prefix, extension);

        public IReadOnlyList<string> GetFileSystemEntries(string path) =>
            _inner.GetFileSystemEntries(path);

        public void CreateDirectory(string path)
        {
            CreatedDirectories.Add(path);
            _inner.CreateDirectory(path);
        }

        public void CreatePrivateDirectory(string path) => _inner.CreatePrivateDirectory(path);

        public Stream OpenExclusive(string path) => _inner.OpenExclusive(path);

        public int ProcessId => _inner.ProcessId;

        public string NewLine => _inner.NewLine;

        public string HomeDirectory => _inner.HomeDirectory;
    }

    private sealed class ClaimGit : IGit
    {
        public HashSet<string> Branches { get; } = [with(StringComparer.Ordinal)];

        public HashSet<string> Refs { get; } = [with(StringComparer.Ordinal)];

        public Func<string[], GitResult>? RunHandler { get; set; }

        public List<(string Root, string[] Arguments)> RunCalls { get; } = [];

        public List<(string Root, string[] Arguments)> OutCalls { get; } = [];

        public List<(string Root, string Branch)> BranchExistsCalls { get; } = [];

        public List<(string Root, string Reference)> RefExistsCalls { get; } = [];

        public GitResult Run(string root, params string[] arguments)
        {
            RunCalls.Add((root, arguments));
            return RunHandler?.Invoke(arguments) ?? new GitResult(0, string.Empty, string.Empty);
        }

        public string? Out(string root, IReadOnlyList<string> arguments, string? fallback = null)
        {
            OutCalls.Add((root, [.. arguments]));
            if (arguments.Count == 3
                && arguments[0] == "remote"
                && arguments[1] == "get-url"
                && arguments[2] == "origin")
            {
                return fallback;
            }

            if (arguments.Count == 2
                && arguments[0] == "rev-parse"
                && arguments[1] == "HEAD")
            {
                return "abc123";
            }

            return fallback;
        }

        public bool BranchExists(string root, string branch)
        {
            BranchExistsCalls.Add((root, branch));
            return Branches.Contains(branch);
        }

        public bool RefExists(string root, string reference)
        {
            RefExistsCalls.Add((root, reference));
            return Refs.Contains(reference);
        }

        public string? CurrentBranch(string root) => "main";

        public bool IsInsideWorkTree(string root) => true;

        public PathListing ListPaths(string root, int sampleLimit = 0, int timeoutMilliseconds = 60_000) =>
            new(1, ["README.md"]);
    }

    private sealed class ClaimFileSystem : IFleetFileSystem
    {
        private readonly SystemFleetFileSystem _inner = new();

        public Exception? DeleteFileError { get; init; }

        public List<string> CreatedDirectories { get; } = [];

        public List<string> DeletedDirectories { get; } = [];

        public List<string> DeletedFiles { get; } = [];

        public bool FileExists(string path) => _inner.FileExists(path);

        public bool DirectoryExists(string path) => _inner.DirectoryExists(path);

        public string ReadAllText(string path) => _inner.ReadAllText(path);

        public string ReadAllText(string path, Encoding encoding) => _inner.ReadAllText(path, encoding);

        public long GetFileLength(string path) => _inner.GetFileLength(path);

        public void WriteAllText(string path, string contents) => _inner.WriteAllText(path, contents);

        public void WriteAllText(string path, string contents, Encoding encoding) =>
            _inner.WriteAllText(path, contents, encoding);

        public void AppendAllText(string path, string contents, Encoding encoding) =>
            _inner.AppendAllText(path, contents, encoding);

        public byte[] ReadAllBytes(string path) => _inner.ReadAllBytes(path);

        public byte[] ReadAllBytesShared(string path) => _inner.ReadAllBytesShared(path);

        public void WriteAllBytes(string path, byte[] content) => _inner.WriteAllBytes(path, content);

        public void Move(string source, string destination) => _inner.Move(source, destination);

        public void MoveWithoutOverwrite(string source, string destination) =>
            _inner.MoveWithoutOverwrite(source, destination);

        public void MoveDirectory(string source, string destination) =>
            _inner.MoveDirectory(source, destination);

        public void DeleteFile(string path)
        {
            DeletedFiles.Add(path);
            if (DeleteFileError is not null)
            {
                throw DeleteFileError;
            }

            _inner.DeleteFile(path);
        }

        public void DeleteDirectory(string path, bool recursive)
        {
            DeletedDirectories.Add(path);
            _inner.DeleteDirectory(path, recursive);
        }

        public string NewTemporaryPath(string prefix, string extension) =>
            _inner.NewTemporaryPath(prefix, extension);

        public IReadOnlyList<string> GetFileSystemEntries(string path) =>
            _inner.GetFileSystemEntries(path);

        public void CreateDirectory(string path)
        {
            CreatedDirectories.Add(path);
            _inner.CreateDirectory(path);
        }

        public void CreatePrivateDirectory(string path) => _inner.CreatePrivateDirectory(path);

        public Stream OpenExclusive(string path) => _inner.OpenExclusive(path);

        public int ProcessId => _inner.ProcessId;

        public string NewLine => _inner.NewLine;

        public string HomeDirectory => _inner.HomeDirectory;
    }

    private sealed class Repo : IDisposable
    {
        public Repo(bool commit = true)
        {
            Root = Path.Combine(
                Path.GetTempPath(),
                "oc-fleet-lifecycle-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            GitRunner.Ensure(Root, "init", "-q", "--initial-branch=main");
            GitRunner.Ensure(Root, "config", "user.email", "fleet@example.test");
            GitRunner.Ensure(Root, "config", "user.name", "Fleet Test");
            GitRunner.Ensure(Root, "config", "commit.gpgsign", "false");
            if (commit)
            {
                File.WriteAllText(Path.Combine(Root, "README.md"), "lifecycle\n");
                GitRunner.Ensure(Root, "add", "README.md");
                GitRunner.Ensure(Root, "-c", "commit.gpgsign=false", "commit", "-q", "-m", "initial");
            }

            _ = FleetInitializer.Initialize(Root, TestClocks.Real(), new SystemGitProbe(), TestFiles.FileSystem);
            TddGateSwitch.Off(Root);
        }

        public string Root { get; }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Root))
                {
                    Directory.Delete(Root, recursive: true);
                }
            }
            catch (IOException)
            {
                // Best effort cleanup.
            }
        }
    }
}

/// <summary>
/// State-based unit tables for the pure submit decision helper. Every guard,
/// error code, message, and head-trimming branch is a row, with no collaborator
/// or external boundary involved.
/// </summary>
public sealed class SubmitRulesTests
{
    [Theory]
    [InlineData(TaskStatus.Doing, null)]
    [InlineData(TaskStatus.Ready, "not_in_progress")]
    [InlineData(TaskStatus.Review, "not_in_progress")]
    public void RequireDoingAcceptsOnlyDoingTasks(TaskStatus status, string? expectedCode)
    {
        // Arrange
        const string taskId = "T-0001";

        // Act
        Exception error = Record.Exception(() => SubmitRules.RequireDoing(taskId, status));

        // Assert
        if (expectedCode is null)
        {
            Assert.Null(error);
        }
        else
        {
            FleetException fleetError = Assert.IsType<FleetException>(error);
            Assert.Equal(expectedCode, fleetError.Code);
            Assert.Equal(["task_not_in_progress"], fleetError.AlsoCodes);
            Assert.Contains("T-0001 is not in progress", fleetError.Message, StringComparison.Ordinal);
            Assert.Contains("not_in_progress, task_not_in_progress", fleetError.Message, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(true, null)]
    [InlineData(false, "worktree_error")]
    public void RequireWorktreeAcceptsOnlyAnExistingDirectory(bool directoryExists, string? expectedCode)
    {
        // Arrange
        const string worktree = "wt";

        // Act
        Exception error = Record.Exception(() => SubmitRules.RequireWorktree(worktree, directoryExists));

        // Assert
        if (expectedCode is null)
        {
            Assert.Null(error);
        }
        else
        {
            FleetException fleetError = Assert.IsType<FleetException>(error);
            Assert.Equal(expectedCode, fleetError.Code);
            Assert.Equal("worktree wt is missing", fleetError.Message);
        }
    }

    [Theory]
    [InlineData(0, "", null, null)]
    [InlineData(0, "  \n\t", null, null)]
    [InlineData(1, "", "git_failed", "cannot inspect worktree wt")]
    [InlineData(2, " M file\n", "git_failed", "cannot inspect worktree wt")]
    [InlineData(0, " M file\n", "dirty_worktree", "worktree wt has uncommitted changes; commit them before submitting")]
    [InlineData(0, "?? file\n", "dirty_worktree", "worktree wt has uncommitted changes; commit them before submitting")]
    public void RequireCleanAcceptsOnlyACleanZeroExitStatus(
        int exitCode,
        string stdOut,
        string? expectedCode,
        string? expectedMessage)
    {
        // Arrange
        const string worktree = "wt";
        var status = new GitResult(exitCode, stdOut, string.Empty);

        // Act
        Exception error = Record.Exception(() => SubmitRules.RequireClean(worktree, status));

        // Assert
        if (expectedCode is null)
        {
            Assert.Null(error);
        }
        else
        {
            FleetException fleetError = Assert.IsType<FleetException>(error);
            Assert.Equal(expectedCode, fleetError.Code);
            Assert.Equal(expectedMessage, fleetError.Message);
        }
    }

    [Theory]
    [InlineData(null, " abc ", null, " abc ")]
    [InlineData("wt", null, "abc", "abc")]
    [InlineData("wt", "   ", "abc", "abc")]
    [InlineData("wt", "abc", "abc", "abc")]
    [InlineData("wt", " abc ", "abc", "abc")]
    [InlineData("wt", "abc", " abc ", " abc ")]
    public void ResolveHeadReturnsTheEffectiveHeadForMatchingOrBlankInput(
        string? worktree,
        string? suppliedHead,
        string? actualHead,
        string expectedHead)
    {
        // Arrange
        // The worktree, supplied head, actual head, and expected result come
        // from the table row.

        // Act
        var head = SubmitRules.ResolveHead(worktree, suppliedHead, actualHead);

        // Assert
        Assert.Equal(expectedHead, head);
    }

    [Theory]
    [InlineData(null, null, null, "missing_head", "a submit requires a commit HEAD")]
    [InlineData(null, "   ", null, "missing_head", "a submit requires a commit HEAD")]
    [InlineData("wt", "def", "abc", "head_mismatch", "submitted head def does not match worktree HEAD abc")]
    [InlineData("wt", " def ", "abc", "head_mismatch", "submitted head  def  does not match worktree HEAD abc")]
    [InlineData("wt", "def", "", "missing_head", "a submit requires a commit HEAD")]
    [InlineData("wt", "def", null, "missing_head", "a submit requires a commit HEAD")]
    [InlineData("wt", null, "", "missing_head", "a submit requires a commit HEAD")]
    public void ResolveHeadRejectsMismatchedOrMissingHeads(
        string? worktree,
        string? suppliedHead,
        string? actualHead,
        string expectedCode,
        string expectedMessage)
    {
        // Arrange
        // The worktree, supplied head, actual head, and expected error come
        // from the table row.

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => SubmitRules.ResolveHead(worktree, suppliedHead, actualHead));

        // Assert
        Assert.Equal(expectedCode, error.Code);
        Assert.Equal(expectedMessage, error.Message);
    }
}

/// <summary>
/// State-based unit tables for the pure finish decision helper. Every guard,
/// error code, and message is a row, with no collaborator or external boundary
/// involved.
/// </summary>
public sealed class FinishRulesTests
{
    [Theory]
    [InlineData(TaskStatus.Review, null)]
    [InlineData(TaskStatus.Doing, "cannot finish T-0001 in status doing")]
    [InlineData(TaskStatus.Done, "cannot finish T-0001 in status done")]
    public void RequireReviewAcceptsOnlyReviewTasks(TaskStatus status, string? expectedMessage)
    {
        // Arrange
        const string taskId = "T-0001";

        // Act
        Exception error = Record.Exception(() => FinishRules.RequireReview(taskId, status));

        // Assert
        if (expectedMessage is null)
        {
            Assert.Null(error);
        }
        else
        {
            FleetException fleetError = Assert.IsType<FleetException>(error);
            Assert.Equal("invalid_state", fleetError.Code);
            Assert.Equal(expectedMessage, fleetError.Message);
        }
    }

    [Theory]
    [InlineData(false, false, null, null)]
    [InlineData(false, true, null, null)]
    [InlineData(true, true, "the task worktree is missing", null)]
    [InlineData(true, false, "origin/main cannot be resolved", "delivery_incomplete")]
    public void RequireMergedDeliveryOrNoDiffAcceptsAMergedOrProvenNoDiffDelivery(
        bool remoteDeliveryMissing,
        bool noDiffProven,
        string? noDiffDetail,
        string? expectedCode)
    {
        // Arrange
        const string taskId = "T-0001";

        // Act
        Exception error = Record.Exception(
            () => FinishRules.RequireMergedDeliveryOrNoDiff(
                taskId,
                remoteDeliveryMissing,
                noDiffProven,
                noDiffDetail));

        // Assert
        if (expectedCode is null)
        {
            Assert.Null(error);
        }
        else
        {
            FleetException fleetError = Assert.IsType<FleetException>(error);
            Assert.Equal(expectedCode, fleetError.Code);
            Assert.Equal(
                "T-0001 has no merged remote delivery; origin/main cannot be resolved. "
                + "Push the branch, open a PR/MR, wait for green CI and approval, "
                + "then merge it before finishing",
                fleetError.Message);
        }
    }

    [Theory]
    [InlineData(0, 0, null, null)]
    [InlineData(2, 2, null, null)]
    [InlineData(2, 1, "single reviewer", null)]
    [InlineData(2, 1, "  ", "review_incomplete")]
    [InlineData(2, 1, null, "review_incomplete")]
    [InlineData(2, 0, "single reviewer", "review_incomplete")]
    [InlineData(1, 0, "single reviewer", "review_incomplete")]
    public void RequireReviewsAcceptsOnlyCompleteApprovalOrADegradedPartialApproval(
        int reviewCount,
        int approvals,
        string? degradedReason,
        string? expectedCode)
    {
        // Arrange
        const string taskId = "T-0001";

        // Act
        Exception error = Record.Exception(
            () => FinishRules.RequireReviews(taskId, reviewCount, approvals, degradedReason));

        // Assert
        if (expectedCode is null)
        {
            Assert.Null(error);
        }
        else
        {
            FleetException fleetError = Assert.IsType<FleetException>(error);
            Assert.Equal(expectedCode, fleetError.Code);
            Assert.Equal(
                $"T-0001 has {approvals}/{reviewCount} approving reviewers; "
                + "wait for review or record a degraded-review reason",
                fleetError.Message);
        }
    }

    [Theory]
    [InlineData(false, false, null)]
    [InlineData(true, true, null)]
    [InlineData(true, false, "verify_incomplete")]
    public void RequireVerificationAcceptsOnlyARequiredPassingVerification(
        bool verifyRequired,
        bool verified,
        string? expectedCode)
    {
        // Arrange
        const string taskId = "T-0001";

        // Act
        Exception error = Record.Exception(
            () => FinishRules.RequireVerification(taskId, verifyRequired, verified));

        // Assert
        if (expectedCode is null)
        {
            Assert.Null(error);
        }
        else
        {
            FleetException fleetError = Assert.IsType<FleetException>(error);
            Assert.Equal(expectedCode, fleetError.Code);
            Assert.Equal("T-0001 requires a PASS verification", fleetError.Message);
        }
    }

    [Theory]
    [InlineData(false, TaskRisk.Standard, null)]
    [InlineData(false, TaskRisk.Trivial, null)]
    [InlineData(true, TaskRisk.Trivial, null)]
    [InlineData(true, TaskRisk.Standard, "invalid_force")]
    [InlineData(true, TaskRisk.Risky, "invalid_force")]
    public void RequireForceAcceptsForceOnlyForTrivialRisk(
        bool force,
        TaskRisk risk,
        string? expectedCode)
    {
        // Arrange
        // The force flag and risk come from the table row.

        // Act
        Exception error = Record.Exception(() => FinishRules.RequireForce(force, risk));

        // Assert
        if (expectedCode is null)
        {
            Assert.Null(error);
        }
        else
        {
            FleetException fleetError = Assert.IsType<FleetException>(error);
            Assert.Equal(expectedCode, fleetError.Code);
            Assert.Equal("--force is only allowed on trivial-risk tasks", fleetError.Message);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  \n\t")]
    public void RequireCleanWorktreeAcceptsBlankPorcelainStatus(string? porcelainStatus)
    {
        // Arrange
        // The porcelain status comes from the table row.

        // Act
        Exception error = Record.Exception(() => FinishRules.RequireCleanWorktree(porcelainStatus));

        // Assert
        Assert.Null(error);
    }

    [Theory]
    [InlineData(" M file\n")]
    [InlineData("?? file\n")]
    public void RequireCleanWorktreeRejectsADirtyPorcelainStatus(string porcelainStatus)
    {
        // Arrange
        // The porcelain status comes from the table row.

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => FinishRules.RequireCleanWorktree(porcelainStatus));

        // Assert
        Assert.Equal("dirty_worktree", error.Code);
        Assert.Equal("worktree has uncommitted changes", error.Message);
    }

    [Theory]
    [InlineData(null, "abc", null)]
    [InlineData("  ", "abc", null)]
    [InlineData("abc", "abc", null)]
    [InlineData("abc", null, null)]
    [InlineData("abc", "", null)]
    [InlineData("abc", "def", "candidate_moved")]
    [InlineData(" abc ", "abc", "candidate_moved")]
    public void RequireHeadUnmovedAcceptsOnlyTheReviewedHeadOrNoActualHead(
        string? reviewedHead,
        string? actualHead,
        string? expectedCode)
    {
        // Arrange
        // The reviewed and actual heads come from the table row.

        // Act
        Exception error = Record.Exception(
            () => FinishRules.RequireHeadUnmoved(reviewedHead, actualHead));

        // Assert
        if (expectedCode is null)
        {
            Assert.Null(error);
        }
        else
        {
            FleetException fleetError = Assert.IsType<FleetException>(error);
            Assert.Equal(expectedCode, fleetError.Code);
            Assert.Equal("worktree moved after review", fleetError.Message);
        }
    }
}

/// <summary>
/// State-based unit tables for the pure review decision helper. Every guard,
/// head fallback, rework verdict, reason choice, and exact checkpoint format is
/// a row, with no collaborator or external boundary involved.
/// </summary>
public sealed class ReviewRulesTests
{
    [Theory]
    [InlineData(TaskStatus.Review, null)]
    [InlineData(TaskStatus.Backlog, "cannot review T-0001 in status backlog")]
    [InlineData(TaskStatus.Doing, "cannot review T-0001 in status doing")]
    [InlineData(TaskStatus.Done, "cannot review T-0001 in status done")]
    public void RequireReviewAcceptsOnlyReviewTasks(TaskStatus status, string? expectedMessage)
    {
        // Arrange
        const string taskId = "T-0001";

        // Act
        Exception error = Record.Exception(() => ReviewRules.RequireReview(taskId, status));

        // Assert
        if (expectedMessage is null)
        {
            Assert.Null(error);
        }
        else
        {
            FleetException fleetError = Assert.IsType<FleetException>(error);
            Assert.Equal("invalid_state", fleetError.Code);
            Assert.Equal(expectedMessage, fleetError.Message);
        }
    }

    [Theory]
    [InlineData(null, null, null)]
    [InlineData("task-head", null, "task-head")]
    [InlineData("task-head", "", "task-head")]
    [InlineData("task-head", "  \n\t", "task-head")]
    [InlineData(null, "supplied", "supplied")]
    [InlineData("task-head", " supplied ", " supplied ")]
    public void ResolveHeadFallsBackOnlyWhenSuppliedHeadIsBlank(
        string? taskHead,
        string? suppliedHead,
        string? expectedHead)
    {
        // Arrange
        // The task head, supplied head, and expected result come from the table row.

        // Act
        var head = ReviewRules.ResolveHead(taskHead, suppliedHead);

        // Assert
        Assert.Equal(expectedHead, head);
    }

    [Theory]
    [InlineData(ReviewVerdict.Approve, false)]
    [InlineData(ReviewVerdict.ApproveWithNotes, false)]
    [InlineData(ReviewVerdict.Insufficient, false)]
    [InlineData(ReviewVerdict.Block, true)]
    public void RequiresReworkOnlyForBlock(ReviewVerdict verdict, bool expected)
    {
        // Arrange
        // The verdict and expected rework flag come from the table row.

        // Act
        var requiresRework = ReviewRules.RequiresRework(verdict);

        // Assert
        Assert.Equal(expected, requiresRework);
    }

    [Theory]
    [InlineData("summary", "findings", "findings")]
    [InlineData("summary", " findings ", " findings ")]
    [InlineData("summary", "", "summary")]
    [InlineData("summary", "  \n\t", "summary")]
    public void BlockReasonPrefersNonBlankFindingsOtherwiseSummary(
        string summary,
        string findings,
        string expectedReason)
    {
        // Arrange
        // The summary, findings, and expected reason come from the table row.

        // Act
        var reason = ReviewRules.BlockReason(summary, findings);

        // Assert
        Assert.Equal(expectedReason, reason);
    }

    [Theory]
    [InlineData(
        "2026-01-02T03:04:05Z",
        "fallback",
        "needs work",
        "\n[2026-01-02T03:04:05Z] REVIEW BLOCK (fallback): needs work\n")]
    [InlineData(
        "stamp",
        "primary",
        "fix the tests",
        "\n[stamp] REVIEW BLOCK (primary): fix the tests\n")]
    public void BlockCheckpointFormatsTheReviewBlock(
        string stamp,
        string modelFamily,
        string reason,
        string expectedCheckpoint)
    {
        // Arrange
        // The stamp, model family, reason, and expected checkpoint come from the table row.

        // Act
        var checkpoint = ReviewRules.BlockCheckpoint(stamp, modelFamily, reason);

        // Assert
        Assert.Equal(expectedCheckpoint, checkpoint);
    }
}

/// <summary>
/// State-based unit tables for the pure verification decision helper. Every
/// guard, head fallback, rework verdict, and exact checkpoint format is a row,
/// with no collaborator or external boundary involved.
/// </summary>
public sealed class VerificationRulesTests
{
    [Theory]
    [InlineData(TaskStatus.Review, null)]
    [InlineData(TaskStatus.Backlog, "cannot verify T-0001 in status backlog")]
    [InlineData(TaskStatus.Doing, "cannot verify T-0001 in status doing")]
    [InlineData(TaskStatus.Done, "cannot verify T-0001 in status done")]
    public void RequireReviewAcceptsOnlyReviewTasks(TaskStatus status, string? expectedMessage)
    {
        // Arrange
        const string taskId = "T-0001";

        // Act
        Exception error = Record.Exception(() => VerificationRules.RequireReview(taskId, status));

        // Assert
        if (expectedMessage is null)
        {
            Assert.Null(error);
        }
        else
        {
            FleetException fleetError = Assert.IsType<FleetException>(error);
            Assert.Equal("invalid_state", fleetError.Code);
            Assert.Equal(expectedMessage, fleetError.Message);
        }
    }

    [Theory]
    [InlineData(null, null, null)]
    [InlineData("task-head", null, "task-head")]
    [InlineData("task-head", "", "task-head")]
    [InlineData("task-head", "  \n\t", "task-head")]
    [InlineData(null, "supplied", "supplied")]
    [InlineData("task-head", " supplied ", " supplied ")]
    public void ResolveHeadFallsBackOnlyWhenSuppliedHeadIsBlank(
        string? taskHead,
        string? suppliedHead,
        string? expectedHead)
    {
        // Arrange
        // The task head, supplied head, and expected result come from the table row.

        // Act
        var head = VerificationRules.ResolveHead(taskHead, suppliedHead);

        // Assert
        Assert.Equal(expectedHead, head);
    }

    [Theory]
    [InlineData(VerificationStatus.Pass, false)]
    [InlineData(VerificationStatus.Fail, true)]
    public void RequiresReworkOnlyForFail(VerificationStatus status, bool expected)
    {
        // Arrange
        // The verification status and expected rework flag come from the table row.

        // Act
        var requiresRework = VerificationRules.RequiresRework(status);

        // Assert
        Assert.Equal(expected, requiresRework);
    }

    [Theory]
    [InlineData("2026-01-02T03:04:05Z", "tests failed", "\n[2026-01-02T03:04:05Z] VERIFICATION FAIL: tests failed\n")]
    [InlineData("stamp", "evidence", "\n[stamp] VERIFICATION FAIL: evidence\n")]
    public void FailCheckpointFormatsTheVerificationFailure(
        string stamp,
        string evidence,
        string expectedCheckpoint)
    {
        // Arrange
        // The stamp, evidence, and expected checkpoint come from the table row.

        // Act
        var checkpoint = VerificationRules.FailCheckpoint(stamp, evidence);

        // Assert
        Assert.Equal(expectedCheckpoint, checkpoint);
    }
}


/// <summary>
/// State-based unit tables for the pure claim-eligibility decisions. Ready and
/// backlog guards, retry boundaries, worktree retry classification, capacity
/// admission, and touch overlap are rows with no collaborator involved.
/// </summary>
public sealed class ClaimRulesTests
{
    [Theory]
    [InlineData(TaskStatus.Backlog, true, 0, 3, "status is backlog")]
    [InlineData(TaskStatus.Doing, true, 0, 3, "status is doing")]
    [InlineData(TaskStatus.Review, true, 0, 3, "status is review")]
    [InlineData(TaskStatus.Done, true, 0, 3, "status is done")]
    [InlineData(TaskStatus.Blocked, true, 0, 3, "status is blocked")]
    [InlineData(TaskStatus.Cancelled, true, 0, 3, "status is cancelled")]
    [InlineData(TaskStatus.Ready, false, 0, 3, "dependencies must be done or cancelled")]
    [InlineData(TaskStatus.Ready, true, 3, 3, "retry limit reached")]
    [InlineData(TaskStatus.Ready, true, 4, 3, "retry limit reached")]
    [InlineData(TaskStatus.Ready, true, 2, 3, null)]
    public void ReadyReasonChecksStatusDependenciesAndRetryLimit(
        TaskStatus status,
        bool depsDone,
        int attempts,
        int maxAttempts,
        string? expectedReason)
    {
        // Arrange
        CapacityPlan capacity = AllowCapacity();

        // Act
        var reason = ClaimRules.ReadyReason(
            "T-0001",
            status,
            depsDone,
            attempts,
            TaskSize.Xs,
            ["src/a.cs"],
            [],
            capacity,
            maxAttempts);

        // Assert
        Assert.Equal(expectedReason, reason);
    }

    [Theory]
    [InlineData(true, "auto", 4, 4, 0, 0, TaskSize.Xs, "capacity paused")]
    [InlineData(false, "fixed", 1, 1, 0, 1, TaskSize.Xs, "capacity limit reached (1/1)")]
    [InlineData(false, "fixed", 2, 2, 0, 1, TaskSize.Xs, null)]
    [InlineData(false, "auto", 4, 4, 4, 1, TaskSize.M, "capacity budget reached (load 4+2/4)")]
    [InlineData(false, "auto", 4, 4, 2, 1, TaskSize.M, null)]
    [InlineData(false, "auto", 4, 2, 4, 0, TaskSize.M, null)]
    public void ReadyReasonEnforcesHardBlockFixedAndAutomaticCapacity(
        bool hardBlock,
        string mode,
        int maxTasks,
        int maxLoad,
        int load,
        int activeCount,
        TaskSize size,
        string? expectedReason)
    {
        // Arrange
        var capacity = new CapacityPlan
        {
            Mode = mode,
            MaxTasks = maxTasks,
            MaxLoad = maxLoad,
            Load = load,
            HardBlock = hardBlock,
            Reason = "capacity paused",
            Snapshot = Snapshot(),
        };
        FleetBoard.ActiveWork[] active = Enumerable.Range(1, activeCount)
            .Select(index => new FleetBoard.ActiveWork(
                $"T-{index + 100:0000}",
                TaskSize.Xs,
                [$"docs/{index}.md"]))
            .ToArray();

        // Act
        var reason = ClaimRules.ReadyReason(
            "T-0001",
            TaskStatus.Ready,
            true,
            0,
            size,
            ["src/a.cs"],
            active,
            capacity,
            3);

        // Assert
        Assert.Equal(expectedReason, reason);
    }

    [Theory]
    [InlineData(false, "T-0001", "src/a.cs", null)]
    [InlineData(true, "T-0001", "src/a.cs", null)]
    [InlineData(true, "T-0002", "docs/b.md", null)]
    [InlineData(true, "T-0002", "src/a.cs", "touches overlap with active task T-0002")]
    public void ReadyReasonRejectsOnlyTouchesOverlappingAnotherActiveTask(
        bool hasActive,
        string activeId,
        string activeTouch,
        string? expectedReason)
    {
        // Arrange
        FleetBoard.ActiveWork[] active = hasActive
            ? [new FleetBoard.ActiveWork(activeId, TaskSize.Xs, [activeTouch])]
            : Array.Empty<FleetBoard.ActiveWork>();

        // Act
        var reason = ClaimRules.ReadyReason(
            "T-0001",
            TaskStatus.Ready,
            true,
            0,
            TaskSize.Xs,
            ["src/a.cs"],
            active,
            AllowCapacity(),
            3);

        // Assert
        Assert.Equal(expectedReason, reason);
    }

    [Theory]
    [InlineData(null, TaskSize.Xs, null, true, 0, "acceptance criteria are missing")]
    [InlineData("", TaskSize.Xs, null, true, 0, "acceptance criteria are missing")]
    [InlineData("  \n\t", TaskSize.L, "human", false, 99, "acceptance criteria are missing")]
    [InlineData("done", TaskSize.L, null, true, 0, "task is too large to start")]
    [InlineData("done", TaskSize.Xs, "human", true, 0, "task is held by a user")]
    [InlineData("done", TaskSize.Xs, null, false, 0, "dependencies must be done or cancelled")]
    [InlineData("done", TaskSize.Xs, null, true, 3, "retry limit reached")]
    [InlineData("done", TaskSize.Xs, null, true, 0, null)]
    public void BacklogReasonChecksRefinementOwnershipThenSharedClaimGuards(
        string? acceptance,
        TaskSize size,
        string? owner,
        bool depsDone,
        int attempts,
        string? expectedReason)
    {
        // Arrange
        CapacityPlan capacity = AllowCapacity();

        // Act
        var reason = ClaimRules.BacklogReason(
            "T-0001",
            acceptance!,
            attempts,
            size,
            owner,
            depsDone,
            ["src/a.cs"],
            [],
            capacity,
            3);

        // Assert
        Assert.Equal(expectedReason, reason);
    }

    [Theory]
    [InlineData(0, 3, false)]
    [InlineData(2, 3, false)]
    [InlineData(3, 3, true)]
    [InlineData(4, 3, true)]
    [InlineData(0, 0, true)]
    public void RetryLimitReachedComparesAttemptsToTheLimit(
        int attempts,
        int maxAttempts,
        bool expected)
    {
        // Arrange
        // The attempt counts and limit come from the table row.

        // Act
        var reached = ClaimRules.RetryLimitReached(attempts, maxAttempts);

        // Assert
        Assert.Equal(expected, reached);
    }

    [Theory]
    [InlineData("worktree_error", true)]
    [InlineData("not_claimable", false)]
    [InlineData("WORKTREE_ERROR", false)]
    [InlineData(null, false)]
    public void RetryOnWorktreeFailureMatchesOnlyTheWorktreeErrorCode(
        string? code,
        bool expected)
    {
        // Arrange
        // The error code and expected retry flag come from the table row.

        // Act
        var retry = ClaimRules.RetryOnWorktreeFailure(code);

        // Assert
        Assert.Equal(expected, retry);
    }

    private static CapacityPlan AllowCapacity() => new()
    {
        Mode = "auto",
        MaxTasks = 4,
        MaxLoad = 4,
        Load = 0,
        Reason = "capacity available",
        Snapshot = Snapshot(),
    };

    private static CapacitySnapshot Snapshot() => new()
    {
        ProcessorCount = 4,
        MemoryBytes = 8L << 30,
        FreeDiskBytes = 16L << 30,
        TrackedFiles = 1,
    };
}

/// <summary>
/// State-based unit tables for the pure worktree-path decisions: containment,
/// checkout classification, worktree-add arguments, and stale removal targets.
/// </summary>
public sealed class WorktreeRulesTests
{
    [Theory]
    [InlineData(".fleet/worktrees", "T-0001", true)]
    [InlineData(".fleet/worktrees/", "T-0001", true)]
    [InlineData(".fleet/worktrees", "nested/../T-0002", true)]
    [InlineData(".fleet/worktrees", ".", false)]
    [InlineData(".fleet/worktrees", "../outside/T-0003", false)]
    [InlineData(".fleet/worktrees", "../worktrees-other/T-0004", false)]
    public void ResolveManagedPathAcceptsOnlyPathsInsideTheWorktreeDirectory(
        string worktreeDir,
        string suffix,
        bool allowed)
    {
        // Arrange
        var root = Path.Combine(Path.GetTempPath(), "oc-fleet-worktree-root");
        var candidate = suffix == "."
            ? Path.Combine(root, worktreeDir)
            : Path.Combine(root, worktreeDir, suffix);

        // Act
        string? resolved = null;
        Exception error = Record.Exception(
            () => resolved = WorktreeRules.ResolveManagedPath(root, worktreeDir, candidate));

        // Assert
        if (allowed)
        {
            Assert.Null(error);
            Assert.Equal(Path.GetFullPath(candidate), resolved);
        }
        else
        {
            FleetException fleetError = Assert.IsType<FleetException>(error);
            Assert.Equal("worktree_error", fleetError.Code);
            Assert.Contains(
                "refusing to manage a path outside the worktree directory",
                fleetError.Message,
                StringComparison.Ordinal);
            Assert.Contains(candidate, fleetError.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void FullPathResolvesTheTaskDirectoryUnderTheConfiguredWorktreeRoot()
    {
        // Arrange
        var root = Path.Combine(Path.GetTempPath(), "oc-fleet-worktree-root");

        // Act
        var path = WorktreeRules.FullPath(root, ".fleet/worktrees", "T-0001");

        // Assert
        Assert.Equal(
            Path.GetFullPath(Path.Combine(root, ".fleet/worktrees", "T-0001")),
            path);
    }

    [Theory]
    [InlineData(true, false, false, false, "Reuse")]
    [InlineData(false, true, true, false, "Reuse")]
    [InlineData(true, true, true, true, "Reuse")]
    [InlineData(false, false, true, false, "DiscardDirectory")]
    [InlineData(false, false, true, true, "DiscardDirectory")]
    [InlineData(false, false, false, true, "DiscardFile")]
    [InlineData(false, false, false, false, "Create")]
    public void PlanForClassifiesExistingCheckoutsAndStalePaths(
        bool gitDirectoryExists,
        bool gitFileExists,
        bool pathDirectoryExists,
        bool pathFileExists,
        string expected)
    {
        // Arrange
        // The observed path facts come from the table row.

        // Act
        WorktreePathPlan plan = WorktreeRules.PlanFor(
            gitDirectoryExists,
            gitFileExists,
            pathDirectoryExists,
            pathFileExists);

        // Assert
        Assert.Equal(expected, plan.ToString());
    }

    [Theory]
    [InlineData(true, "worktree|add|wt|fleet/T-0001")]
    [InlineData(false, "worktree|add|-b|fleet/T-0001|wt|main")]
    public void AddArgumentsChooseExistingBranchOrNewBranchWithBase(
        bool branchExists,
        string expectedArguments)
    {
        // Arrange
        // The branch existence and expected argument list come from the table row.

        // Act
        var arguments = WorktreeRules.AddArguments(
            branchExists,
            "fleet/T-0001",
            "wt",
            "main");

        // Assert
        Assert.Equal(expectedArguments.Split('|'), arguments);
    }

    [Theory]
    [InlineData(true, true, "Directory")]
    [InlineData(true, false, "Directory")]
    [InlineData(false, true, "File")]
    [InlineData(false, false, "None")]
    public void RemovalTargetPrefersDirectoryThenFileThenNothing(
        bool directoryExists,
        bool fileExists,
        string expected)
    {
        // Arrange
        // The observed path facts come from the table row.

        // Act
        WorktreeRemovalTarget target = WorktreeRules.RemovalTarget(directoryExists, fileExists);

        // Assert
        Assert.Equal(expected, target.ToString());
    }
}

/// <summary>
/// State-based unit table for the pure worktree-failure recovery decision:
/// promotion failure accounting, retry restoration, returned status, blocked
/// reason, and event kind.
/// </summary>
public sealed class WorktreeRecoveryRulesTests
{
    [Theory]
    [InlineData(false, false, 0, 0, 3, 0, 0, TaskStatus.Ready, null, "claim_reverted")]
    [InlineData(false, false, 2, 1, 3, 0, 1, TaskStatus.Ready, null, "claim_reverted")]
    [InlineData(false, true, 0, 2, 3, 0, 1, TaskStatus.Ready, null, "claim_reverted")]
    [InlineData(false, true, 0, 0, 3, 0, 0, TaskStatus.Ready, null, "claim_reverted")]
    [InlineData(true, false, 0, 1, 3, 1, 0, TaskStatus.Backlog, null, "promotion_reverted")]
    [InlineData(true, true, 1, 0, 3, 2, 0, TaskStatus.Backlog, null, "promotion_reverted")]
    [InlineData(true, true, 2, 0, 3, 3, 0, TaskStatus.Blocked, "automatic promotion failed 3 times: worktree creation failed", "promotion_blocked")]
    [InlineData(true, false, 4, 2, 3, 5, 1, TaskStatus.Blocked, "automatic promotion failed 5 times: worktree creation failed", "promotion_blocked")]
    public void DecideAccountsForPromotionFailuresAndRestoresClaimedAttempts(
        bool promoteBacklog,
        bool internalRetry,
        int priorPromotionFailures,
        int attempts,
        int maxPromotionFailures,
        int expectedFailures,
        int expectedAttempts,
        TaskStatus expectedStatus,
        string? expectedReason,
        string expectedEventKind)
    {
        // Arrange
        // The recovery inputs and expected decision come from the table row.

        // Act
        WorktreeRecoveryDecision decision = WorktreeRecoveryRules.Decide(
            promoteBacklog,
            internalRetry,
            priorPromotionFailures,
            attempts,
            maxPromotionFailures);

        // Assert
        Assert.Equal(expectedFailures, decision.Failures);
        Assert.Equal(expectedAttempts, decision.Attempts);
        Assert.Equal(expectedStatus, decision.Status);
        Assert.Equal(expectedReason, decision.BlockedReason);
        Assert.Equal(expectedEventKind, decision.EventKind);
    }
}
