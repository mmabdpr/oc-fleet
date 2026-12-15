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

    [Fact]
    public void ClaimNextUsesTheRequestedLeaseAndBlocksAtTheRetryLimit()
    {
        using var repo = new Repo();
        Configure(repo.Root, config => config.MaxAttempts = 1);
        var board = TestBoards.Open(repo.Root);
        var task = AddReady(board, "retry limit");

        var claimed = board.ClaimNext("worker", "session-1", leaseMinutes: 5);

        Assert.NotNull(claimed);
        Assert.Equal(TaskStatus.Doing, claimed.Status);
        Assert.Equal("worker", claimed.Owner);
        Assert.Equal("session-1", claimed.OwnerSession);
        var lease = FleetTime.Parse(claimed.LeaseUntil);
        Assert.NotNull(lease);
        Assert.InRange(
            lease.Value,
            DateTimeOffset.UtcNow.AddMinutes(4),
            DateTimeOffset.UtcNow.AddMinutes(6));

        _ = board.Handoff(claimed.Id, "handed back", "claim again");
        Assert.Equal(TaskStatus.Ready, board.GetTask(task.Id).Status);

        Assert.Null(board.ClaimNext("worker"));

        var blocked = board.GetTask(task.Id);
        Assert.Equal(TaskStatus.Blocked, blocked.Status);
        Assert.Equal("retry limit reached", blocked.BlockedReason);
        Assert.Equal(1, blocked.Attempts);
    }

    [Fact]
    public void ClaimTaskUsesTheRequestedLease()
    {
        using var repo = new Repo();
        var board = TestBoards.Open(repo.Root);
        var task = AddReady(board, "claim directly");

        var claimed = board.ClaimTask(task.Id, "worker", "session-2", leaseMinutes: 15);

        Assert.Equal(TaskStatus.Doing, claimed.Status);
        Assert.Equal("worker", claimed.Owner);
        Assert.Equal("session-2", claimed.OwnerSession);
        var lease = FleetTime.Parse(claimed.LeaseUntil);
        Assert.NotNull(lease);
        Assert.InRange(
            lease.Value,
            DateTimeOffset.UtcNow.AddMinutes(14),
            DateTimeOffset.UtcNow.AddMinutes(16));
    }

    [Fact]
    public void ClaimNextPromotesActionableBacklogWhenNoReadyTaskIsClaimable()
    {
        // Arrange
        using var repo = new Repo();
        var board = TestBoards.Open(repo.Root);
        var task = AddTask(board, "promote me", touches: ["src/promote.cs"]);

        // Act
        var claimed = board.ClaimNext("worker", "session-promote");

        // Assert
        Assert.NotNull(claimed);
        Assert.Equal(task.Id, claimed.Id);
        Assert.Equal(TaskStatus.Doing, claimed.Status);
        Assert.Equal("worker", claimed.Owner);
        Assert.Equal("session-promote", claimed.OwnerSession);
        var stored = board.GetTask(task.Id, includeReviews: true);
        Assert.Equal("done", stored.Acceptance);
        Assert.Equal("src/promote.cs", Assert.Single(stored.Touches));
        Assert.Contains(stored.Events!, item => item.Kind == "promoted");
    }

    [Fact]
    public void StatusSummaryReportsAnActionableBacklogAndStallReason()
    {
        // Arrange
        using var repo = new Repo();
        var board = TestBoards.Open(repo.Root);
        _ = AddTask(board, "promote me", touches: ["src/promote.cs"]);

        // Act
        var status = board.StatusSummary();

        // Assert
        Assert.Equal(1, status.ActionableBacklog);
        Assert.True(status.Stalled);
        Assert.Contains("no ready tasks", status.StallReason, StringComparison.Ordinal);
        Assert.Contains("actionable backlog", status.StallReason, StringComparison.Ordinal);
        Assert.Contains("1 actionable backlog task(s)", status.Reasons);
    }

    [Fact]
    public void ClaimNextPrefersAClaimableReadyTaskOverActionableBacklog()
    {
        // Arrange
        using var repo = new Repo();
        var board = TestBoards.Open(repo.Root);
        var backlog = AddTask(board, "higher priority backlog", priority: 10);
        var ready = AddTask(board, "lower priority ready", ready: true, priority: 20);

        // Act
        var claimed = board.ClaimNext("worker");

        // Assert
        Assert.NotNull(claimed);
        Assert.Equal(ready.Id, claimed.Id);
        Assert.Equal(TaskStatus.Backlog, board.GetTask(backlog.Id).Status);
        Assert.DoesNotContain(
            board.GetTask(backlog.Id, includeReviews: true).Events ?? [],
            item => item.Kind == "promoted");
    }

    [Fact]
    public void ClaimNextStopsAtTheFixedCapacityLimit()
    {
        // Arrange
        using var repo = new Repo();
        Configure(repo.Root, config => config.Wip.Doing = 1);
        var board = TestBoards.Open(repo.Root);
        var active = AddReady(board, "already doing");
        SetState(repo.Root, active.Id, entity => entity.Status = TaskStatus.Doing);
        var waiting = AddReady(board, "waiting for capacity");

        // Act
        var claimed = board.ClaimNext("worker");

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
        var board = TestBoards.Open(repo.Root);
        _ = AddTask(board, "higher priority backlog", priority: 10);
        _ = AddTask(board, "lower priority ready", ready: true, priority: 20);

        // Act
        var status = board.StatusSummary();

        // Assert
        Assert.Equal(1, status.ActionableBacklog);
        Assert.False(status.Stalled);
        Assert.Null(status.StallReason);
    }

    [Fact]
    public void ClaimNextRefusesABacklogTaskHeldByAUser()
    {
        // Arrange
        using var repo = new Repo();
        var board = TestBoards.Open(repo.Root);
        var task = AddTask(board, "held by user");
        SetState(repo.Root, task.Id, entity => entity.Owner = "human");

        // Act
        var claimed = board.ClaimNext("worker");

        // Assert
        Assert.Null(claimed);
        var stored = board.GetTask(task.Id);
        Assert.Equal(TaskStatus.Backlog, stored.Status);
        Assert.Equal("human", stored.Owner);
    }

    [Fact]
    public void StatusSummaryExcludesAUserHeldBacklogTask()
    {
        // Arrange
        using var repo = new Repo();
        var board = TestBoards.Open(repo.Root);
        var task = AddTask(board, "held by user");
        SetState(repo.Root, task.Id, entity => entity.Owner = "human");

        // Act
        var status = board.StatusSummary();

        // Assert
        Assert.Equal(0, status.ActionableBacklog);
        Assert.False(status.Stalled);
        Assert.Null(status.StallReason);
        Assert.DoesNotContain(
            status.Reasons,
            reason => reason.Contains("actionable backlog", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ClaimNextRefusesBlockedBacklogTasks()
    {
        // Arrange
        using var repo = new Repo();
        var board = TestBoards.Open(repo.Root);
        var task = AddTask(board, "blocked backlog");
        _ = board.BlockTask(task.Id, "user decision");

        // Act
        var claimed = board.ClaimNext("worker");

        // Assert
        Assert.Null(claimed);
        Assert.Equal(TaskStatus.Blocked, board.GetTask(task.Id).Status);
    }

    [Fact]
    public void ClaimNextRefusesBacklogTasksWithUnmetDependencies()
    {
        // Arrange
        using var repo = new Repo();
        var board = TestBoards.Open(repo.Root);
        var blocker = AddTask(board, "unrefined blocker", acceptance: string.Empty);
        var dependent = AddTask(board, "dependent backlog", dependsOn: [blocker.Id]);

        // Act
        var claimed = board.ClaimNext("worker");

        // Assert
        Assert.Null(claimed);
        Assert.False(board.GetTask(dependent.Id).DepsDone);
        Assert.Equal(TaskStatus.Backlog, board.GetTask(dependent.Id).Status);
        Assert.Equal(TaskStatus.Backlog, board.GetTask(blocker.Id).Status);
    }

    [Fact]
    public void ClaimTaskClaimsAReadyTaskWhoseDependencyWasCancelled()
    {
        // Arrange
        using var repo = new Repo();
        var board = TestBoards.Open(repo.Root);
        var cancelled = AddTask(board, "superseded prerequisite", acceptance: string.Empty);
        SetState(repo.Root, cancelled.Id, entity => entity.Status = TaskStatus.Cancelled);
        var dependent = AddTask(board, "dependent ready", ready: true, dependsOn: [cancelled.Id]);

        // Act
        var claimed = board.ClaimTask(dependent.Id, "worker");

        // Assert
        Assert.Equal(TaskStatus.Doing, claimed.Status);
        Assert.True(board.GetTask(dependent.Id).DepsDone);
    }

    [Fact]
    public void ClaimTaskRefusesAReadyTaskWhoseDependencyIsActive()
    {
        // Arrange
        using var repo = new Repo();
        var board = TestBoards.Open(repo.Root);
        var blocker = AddTask(board, "active prerequisite", acceptance: string.Empty);
        var dependent = AddTask(board, "dependent ready", ready: true, dependsOn: [blocker.Id]);

        // Act
        var error = Assert.Throws<FleetException>(() => board.ClaimTask(dependent.Id, "worker"));

        // Assert
        Assert.Equal("not_claimable", error.Code);
        Assert.Contains("dependencies must be done or cancelled", error.Message, StringComparison.Ordinal);
        Assert.Equal(TaskStatus.Ready, board.GetTask(dependent.Id).Status);
    }

    [Fact]
    public void ClaimNextRefusesBacklogTasksWhoseTouchesOverlapActiveWork()
    {
        // Arrange
        using var repo = new Repo();
        Configure(repo.Root, config => config.Wip.Doing = 4);
        var board = TestBoards.Open(repo.Root);
        var active = AddTask(board, "active work", touches: ["src/shared.cs"]);
        SetState(
            repo.Root,
            active.Id,
            entity =>
            {
                entity.Status = TaskStatus.Doing;
                entity.Owner = "worker";
            });
        var overlapping = AddTask(board, "overlapping backlog", touches: ["src/shared.cs"]);

        // Act
        var next = board.ClaimNext("worker");

        // Assert
        Assert.Null(next);
        Assert.Equal(TaskStatus.Backlog, board.GetTask(overlapping.Id).Status);
    }

    [Fact]
    public void ClaimNextRefusesBacklogTasksThatAreTooLargeToStart()
    {
        // Arrange
        using var repo = new Repo();
        var board = TestBoards.Open(repo.Root);
        var task = AddTask(board, "large backlog", size: TaskSize.L);

        // Act
        var claimed = board.ClaimNext("worker");

        // Assert
        Assert.Null(claimed);
        Assert.Equal(TaskStatus.Backlog, board.GetTask(task.Id).Status);
    }

    [Fact]
    public void ClaimNextRevertsBacklogPromotionWhenWorktreeCreationFails()
    {
        // Arrange
        using var repo = new Repo();
        var board = TestBoards.Open(repo.Root);
        var task = AddTask(board, "conflicting backlog", touches: ["src/conflict.cs"]);
        _ = CreateConflictingWorktree(repo.Root, task);

        // Act
        var claimed = board.ClaimNext("worker");

        // Assert
        Assert.Null(claimed);
        var reverted = board.GetTask(task.Id, includeReviews: true);
        Assert.Equal(TaskStatus.Backlog, reverted.Status);
        Assert.Null(reverted.Owner);
        Assert.Null(reverted.Worktree);
        Assert.Equal(0, reverted.Attempts);
        Assert.Contains(reverted.Events!, item => item.Kind == "promotion_reverted");
    }

    [Fact]
    public void ClaimNextKeepsAFailedBacklogPromotionActionableAtTheRetryLimit()
    {
        // Arrange
        using var repo = new Repo();
        Configure(repo.Root, config => config.MaxAttempts = 1);
        var board = TestBoards.Open(repo.Root);
        var task = AddTask(board, "retry budget backlog", touches: ["src/retry-budget.cs"]);
        _ = CreateConflictingWorktree(repo.Root, task);

        // Act
        var claimed = board.ClaimNext("worker");

        // Assert
        Assert.Null(claimed);
        var reverted = board.GetTask(task.Id, includeReviews: true);
        Assert.Equal(TaskStatus.Backlog, reverted.Status);
        Assert.Equal(0, reverted.Attempts);
        Assert.Null(reverted.BlockedReason);
        Assert.Contains(reverted.Events!, item => item.Kind == "promotion_reverted");
        Assert.DoesNotContain(reverted.Events!, item => item.Kind == "promotion_blocked");
        var status = board.StatusSummary();
        Assert.Equal(1, status.ActionableBacklog);
        Assert.True(status.Stalled);
    }

    [Fact]
    public void ClaimNextBlocksAfterRepeatedBacklogPromotionFailures()
    {
        // Arrange
        using var repo = new Repo();
        var board = TestBoards.Open(repo.Root);
        var task = AddTask(board, "persistent promotion failure", touches: ["src/persistent.cs"]);
        _ = CreateConflictingWorktree(repo.Root, task);
        // The internal rescan burns the two promotion failures below the
        // bound, so the task is still actionable in backlog afterwards.
        _ = board.ClaimNext("worker");

        // Act
        var claimed = board.ClaimNext("worker");

        // Assert
        Assert.Null(claimed);
        var blocked = board.GetTask(task.Id, includeReviews: true);
        Assert.Equal(TaskStatus.Blocked, blocked.Status);
        Assert.Equal(0, blocked.Attempts);
        Assert.Null(blocked.Owner);
        Assert.Null(blocked.Worktree);
        Assert.Equal(
            "automatic promotion failed 3 times: worktree creation failed",
            blocked.BlockedReason);
        Assert.Single(blocked.Events!, item => item.Kind == "promotion_blocked");
        Assert.Equal(2, blocked.Events!.Count(item => item.Kind == "promotion_reverted"));

        var status = board.StatusSummary();
        Assert.Equal(0, status.ActionableBacklog);
        var blockedStatus = Assert.Single(status.Blocked);
        Assert.Equal(task.Id, blockedStatus.Id);
        Assert.Equal(
            "automatic promotion failed 3 times: worktree creation failed",
            blockedStatus.Reason);
    }

    [Fact]
    public void ClaimNextDoesNotRetryAPromotionBlockedTask()
    {
        // Arrange
        using var repo = new Repo();
        var board = TestBoards.Open(repo.Root);
        var task = AddTask(board, "blocked promotion", touches: ["src/blocked-promotion.cs"]);
        _ = CreateConflictingWorktree(repo.Root, task);
        _ = board.ClaimNext("worker");
        _ = board.ClaimNext("worker");
        var eventsBefore = board.GetTask(task.Id, includeReviews: true).Events!.Count;

        // Act
        var claimed = board.ClaimNext("worker");

        // Assert
        Assert.Null(claimed);
        var stored = board.GetTask(task.Id, includeReviews: true);
        Assert.Equal(TaskStatus.Blocked, stored.Status);
        Assert.Equal(eventsBefore, stored.Events!.Count);
        Assert.Equal(
            "automatic promotion failed 3 times: worktree creation failed",
            stored.BlockedReason);
    }

    [Fact]
    public void ClaimNextRecoversAfterAPromotionBlockClears()
    {
        // Arrange
        using var repo = new Repo();
        var board = TestBoards.Open(repo.Root);
        var task = AddTask(board, "recover promotion", touches: ["src/recover-promotion.cs"]);
        var conflict = CreateConflictingWorktree(repo.Root, task);
        _ = board.ClaimNext("worker");
        _ = board.ClaimNext("worker");
        GitRunner.Ensure(repo.Root, "worktree", "remove", "--force", conflict);
        _ = board.Unblock(task.Id);

        // Act
        var claimed = board.ClaimNext("worker");

        // Assert
        Assert.NotNull(claimed);
        Assert.Equal(task.Id, claimed.Id);
        Assert.Equal(TaskStatus.Doing, claimed.Status);
        Assert.Equal(1, claimed.Attempts);
        Assert.Null(claimed.BlockedReason);
        Assert.NotNull(claimed.Worktree);
    }

    [Fact]
    public void StatusSummaryReportsAStalledReadyQueueWithItsBlocker()
    {
        // Arrange
        using var repo = new Repo();
        var board = TestBoards.Open(repo.Root);
        var blocker = AddTask(board, "unrefined blocker", acceptance: string.Empty);
        _ = AddTask(board, "ready but blocked", ready: true, dependsOn: [blocker.Id]);

        // Act
        var status = board.StatusSummary();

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
        var board = TestBoards.Open(repo.Root);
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
        var board = TestBoards.Open(repo.Root);

        Assert.Equal("HEAD", board.ResolveBaseRef());
    }

    // ---------------------------------------------------------- work session

    [Fact]
    public void AttachSessionStoresTheSessionAndLogsIt()
    {
        using var repo = new Repo();
        var board = TestBoards.Open(repo.Root);
        var task = AddReady(board, "attach session");

        var attached = board.AttachSession(task.Id, "session-3", "worker");

        Assert.Equal("session-3", attached.OwnerSession);
        Assert.Contains(
            board.GetTask(task.Id, includeReviews: true).Events!,
            item => item.Kind == "session_attached");
    }

    [Fact]
    public void HeartbeatExtendsTheLeaseAndRejectsInactiveTasks()
    {
        using var repo = new Repo();
        var board = TestBoards.Open(repo.Root);
        _ = AddReady(board, "heartbeat");
        var claimed = board.ClaimNext("worker", "session-4")!;
        var idle = AddReady(board, "idle heartbeat");

        var beat = board.Heartbeat(claimed.Id, 10);
        var lease = FleetTime.Parse(beat.LeaseUntil);
        Assert.NotNull(lease);
        Assert.InRange(
            lease.Value,
            DateTimeOffset.UtcNow.AddMinutes(9),
            DateTimeOffset.UtcNow.AddMinutes(11));

        var defaulted = board.Heartbeat(claimed.Id);
        var defaultLease = FleetTime.Parse(defaulted.LeaseUntil);
        Assert.NotNull(defaultLease);
        Assert.InRange(
            defaultLease.Value,
            DateTimeOffset.UtcNow.AddMinutes(89),
            DateTimeOffset.UtcNow.AddMinutes(91));

        var notInProgress = Assert.Throws<FleetException>(() => board.Heartbeat(idle.Id));
        Assert.Equal("not_in_progress", notInProgress.Code);

        var unknown = Assert.Throws<FleetException>(() => board.Heartbeat("T-9999"));
        Assert.Equal("unknown_task", unknown.Code);
    }

    [Fact]
    public void CheckpointAppendsNotesAndHonorsTheLeaseOption()
    {
        using var repo = new Repo();
        var board = TestBoards.Open(repo.Root);
        _ = AddReady(board, "checkpoint");
        var claimed = board.ClaimNext("worker")!;
        var extended = board.Heartbeat(claimed.Id, 30).LeaseUntil;

        var withoutLease = board.Checkpoint(
            claimed.Id,
            "  first note  ",
            "  do next  ",
            extendLease: false);

        Assert.Equal(extended, withoutLease.LeaseUntil);
        Assert.Contains("first note", withoutLease.Checkpoint, StringComparison.Ordinal);
        Assert.Contains("NEXT: do next", withoutLease.Checkpoint, StringComparison.Ordinal);

        var noteOnly = board.Checkpoint(claimed.Id, "second note");

        Assert.Contains("second note", noteOnly.Checkpoint, StringComparison.Ordinal);
        Assert.Equal(1, CountOccurrences(noteOnly.Checkpoint, "NEXT:"));
        var lease = FleetTime.Parse(noteOnly.LeaseUntil);
        Assert.NotNull(lease);
        Assert.InRange(
            lease.Value,
            DateTimeOffset.UtcNow.AddMinutes(89),
            DateTimeOffset.UtcNow.AddMinutes(91));

        _ = board.BlockTask(claimed.Id, "waiting");
        var blockedNote = board.Checkpoint(claimed.Id, "blocked note");
        Assert.Contains("blocked note", blockedNote.Checkpoint, StringComparison.Ordinal);

        var idle = AddReady(board, "idle checkpoint");
        var invalid = Assert.Throws<FleetException>(() => board.Checkpoint(idle.Id, "nope"));
        Assert.Equal("invalid_state", invalid.Code);

        var unknown = Assert.Throws<FleetException>(() => board.Checkpoint("T-9999", "nope"));
        Assert.Equal("unknown_task", unknown.Code);
    }

    [Fact]
    public void HandoffReturnsTheTaskToReadyWithACheckpoint()
    {
        using var repo = new Repo();
        var board = TestBoards.Open(repo.Root);
        _ = AddReady(board, "handoff");
        var claimed = board.ClaimNext("worker", "session-5")!;

        var handed = board.Handoff(claimed.Id, "half done", "finish the rest");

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

    // Boundary kind (R-0003): collaboration test. It drives the board's submit
    // command through the injected git and filesystem ports and asserts the
    // persisted review state and submitted event.
    [Fact]
    public void SubmitPersistsReviewStateAndEventThroughFakePorts()
    {
        // Arrange
        using var repo = new Repo();
        var git = new SubmitGit { OutResult = "abc123" };
        var files = new SubmitFileSystem(directoryExists: true);
        var board = OpenSubmitBoard(repo.Root, git, files);
        var task = AddTask(board, "submit collaboration");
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
        var submitted = board.Submit(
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
        var events = board.GetTask(task.Id, includeReviews: true).Events!;
        Assert.Equal(eventsBefore + 1, events.Count);
        var submittedEvent = Assert.Single(events, item => item.Kind == "submitted");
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
        var statusCall = Assert.Single(git.RunCalls);
        Assert.Equal(worktree, statusCall.Root);
        Assert.Equal(["status", "--porcelain"], statusCall.Arguments);
        var headCall = Assert.Single(git.OutCalls);
        Assert.Equal(worktree, headCall.Root);
        Assert.Equal(["rev-parse", "HEAD"], headCall.Arguments);
    }

    // Boundary kind (R-0003): collaboration tests. A rejected submit must leave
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
        var board = OpenSubmitBoard(repo.Root, git, files);
        var task = AddTask(board, "submit rejection");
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
        var before = board.GetTask(task.Id, includeReviews: true);

        // Act
        var error = Assert.Throws<FleetException>(() => board.Submit(task.Id, head: null));

        // Assert
        Assert.Equal(expectedCode, error.Code);
        Assert.Equal(
            expectedMessage ?? $"worktree {worktree} has uncommitted changes; commit them before submitting",
            error.Message);
        var after = board.GetTask(task.Id, includeReviews: true);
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
            var statusCall = Assert.Single(git.RunCalls);
            Assert.Equal(worktree, statusCall.Root);
            Assert.Equal(["status", "--porcelain"], statusCall.Arguments);
        }
        else
        {
            Assert.Empty(git.RunCalls);
            Assert.Empty(files.DirectoryChecks);
        }
    }

    // Boundary kind (R-0003): true external-boundary integration test. It keeps
    // one thin real-git check that a dirty temporary worktree is rejected
    // through the system git adapter; the decision itself is covered by
    // SubmitRulesTests.
    [Fact]
    public void SubmitRejectsADirtyRealWorktree()
    {
        // Arrange
        using var repo = new Repo();
        var board = TestBoards.Open(repo.Root);
        var task = AddTask(board, "dirty real worktree");
        var worktree = InitRepository(board.WorktreePath(task.Id));
        File.WriteAllText(Path.Combine(worktree, "dirty.txt"), "uncommitted\n");
        SetState(repo.Root, task.Id, entity =>
        {
            entity.Status = TaskStatus.Doing;
            entity.Worktree = worktree;
        });

        // Act
        var error = Assert.Throws<FleetException>(() => board.Submit(task.Id, head: "abc"));

        // Assert
        Assert.Equal("dirty_worktree", error.Code);
        Assert.Equal(
            $"worktree {worktree} has uncommitted changes; commit them before submitting",
            error.Message);
        Assert.Equal(TaskStatus.Doing, board.GetTask(task.Id).Status);
    }

    // ---------------------------------------------------- review and finish

    [Fact]
    public void RecordReviewValidatesStateAndFallsBackToTheSummary()
    {
        using var repo = new Repo();
        var board = TestBoards.Open(repo.Root);
        var idle = AddTask(board, "idle review");
        var invalid = Assert.Throws<FleetException>(
            () => board.RecordReview(idle.Id, "primary", ReviewVerdict.Approve));
        Assert.Equal("invalid_state", invalid.Code);

        var task = AddTask(board, "review");
        SetState(repo.Root, task.Id, entity => entity.Status = TaskStatus.Review);

        var blocked = board.RecordReview(
            task.Id,
            "fallback",
            ReviewVerdict.Block,
            summary: "needs work");

        Assert.Equal(TaskStatus.Ready, blocked.Status);
        Assert.Contains("REVIEW BLOCK (fallback): needs work", blocked.Checkpoint, StringComparison.Ordinal);
        Assert.Contains(
            board.GetTask(task.Id, includeReviews: true).Events!,
            item => item.Kind == "review_blocked");
    }

    [Fact]
    public void RecordVerificationValidatesStateAndStoresTheVerdict()
    {
        using var repo = new Repo();
        var board = TestBoards.Open(repo.Root);
        var idle = AddTask(board, "idle verify");
        var invalid = Assert.Throws<FleetException>(
            () => board.RecordVerification(idle.Id, VerificationStatus.Pass));
        Assert.Equal("invalid_state", invalid.Code);

        var task = AddTask(board, "verify");
        SetState(repo.Root, task.Id, entity => entity.Status = TaskStatus.Review);

        var verified = board.RecordVerification(task.Id, VerificationStatus.Pass, "evidence");

        Assert.True(verified.Verified);
        Assert.Contains(
            board.GetTask(task.Id, includeReviews: true).Events!,
            item => item.Kind == "verification");
    }

    [Fact]
    public void FinishRejectsATaskOutsideReview()
    {
        // Arrange
        using var repo = new Repo();
        var board = TestBoards.Open(repo.Root);
        var task = AddTask(board, "idle finish", reviewCount: 0);

        // Act
        var error = Assert.Throws<FleetException>(() => board.Finish(task.Id));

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
        var board = TestBoards.Open(repo.Root);
        var task = AddTask(board, "unapproved", reviewCount: 2);
        SetState(repo.Root, task.Id, entity => entity.Status = TaskStatus.Review);

        // Act
        var error = Assert.Throws<FleetException>(() => board.Finish(task.Id));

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
        var board = TestBoards.Open(repo.Root);
        var task = AddTask(board, "partial", reviewCount: 2);
        SetState(repo.Root, task.Id, entity => entity.Status = TaskStatus.Review);
        _ = board.RecordReview(task.Id, "primary", ReviewVerdict.Approve, summary: "ok");

        // Act
        var error = Assert.Throws<FleetException>(() => board.Finish(task.Id));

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
        var board = TestBoards.Open(repo.Root);
        var task = AddTask(board, "degraded finish", reviewCount: 2);
        SetState(repo.Root, task.Id, entity => entity.Status = TaskStatus.Review);
        _ = board.RecordReview(task.Id, "primary", ReviewVerdict.Approve, summary: "ok");

        // Act
        var finished = board.Finish(task.Id, "done", degradedReason: "single reviewer");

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
        var board = TestBoards.Open(repo.Root);
        var task = AddTask(board, "unverified", reviewCount: 0, verifyRequired: true);
        SetState(repo.Root, task.Id, entity => entity.Status = TaskStatus.Review);

        // Act
        var error = Assert.Throws<FleetException>(() => board.Finish(task.Id));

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
        var board = TestBoards.Open(repo.Root);
        var task = AddTask(board, "verified", reviewCount: 0, verifyRequired: true);
        SetState(repo.Root, task.Id, entity => entity.Status = TaskStatus.Review);
        _ = board.RecordVerification(task.Id, VerificationStatus.Pass, "pass");

        // Act
        var finished = board.Finish(task.Id);

        // Assert
        Assert.Equal(TaskStatus.Done, finished.Status);
    }

    [Fact]
    public void FinishRejectsForceForANonTrivialTask()
    {
        // Arrange
        using var repo = new Repo();
        var board = TestBoards.Open(repo.Root);
        var task = AddTask(board, "standard force", reviewCount: 0, risk: TaskRisk.Standard);
        SetState(repo.Root, task.Id, entity => entity.Status = TaskStatus.Review);

        // Act
        var error = Assert.Throws<FleetException>(() => board.Finish(task.Id, force: true));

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
        var board = TestBoards.Open(repo.Root);
        var task = AddTask(board, "trivial force", risk: TaskRisk.Trivial);
        SetState(repo.Root, task.Id, entity => entity.Status = TaskStatus.Review);

        // Act
        var finished = board.Finish(task.Id, force: true);

        // Assert
        Assert.Equal(TaskStatus.Done, finished.Status);
    }

    // Boundary kind (R-0003): true external-boundary integration test. It keeps
    // one thin real-git check that a dirty temporary worktree is rejected
    // through the system git adapter; the decision itself is covered by
    // FinishRulesTests.
    [Fact]
    public void FinishRejectsADirtyRealWorktree()
    {
        // Arrange
        using var repo = new Repo();
        var board = TestBoards.Open(repo.Root);
        var task = AddTask(board, "dirty worktree", reviewCount: 0);
        var worktree = InitRepository(board.WorktreePath(task.Id));
        File.WriteAllText(Path.Combine(worktree, "dirty.txt"), "x\n");
        SetState(repo.Root, task.Id, entity =>
        {
            entity.Status = TaskStatus.Review;
            entity.Worktree = worktree;
        });

        // Act
        var error = Assert.Throws<FleetException>(() => board.Finish(task.Id));

        // Assert
        Assert.Equal("dirty_worktree", error.Code);
        Assert.Equal("worktree has uncommitted changes", error.Message);
        Assert.Equal(TaskStatus.Review, board.GetTask(task.Id).Status);
    }

    // Boundary kind (R-0003): true external-boundary integration test for the
    // moved-head refusal through the real git adapter.
    [Fact]
    public void FinishRejectsARealWorktreeWhoseHeadMoved()
    {
        // Arrange
        using var repo = new Repo();
        var board = TestBoards.Open(repo.Root);
        var task = AddTask(board, "moved worktree", reviewCount: 0);
        var worktree = InitRepository(board.WorktreePath(task.Id));
        _ = Commit(worktree, "committed");
        SetState(repo.Root, task.Id, entity =>
        {
            entity.Status = TaskStatus.Review;
            entity.Worktree = worktree;
            entity.HeadSha = new string('0', 40);
        });

        // Act
        var error = Assert.Throws<FleetException>(() => board.Finish(task.Id));

        // Assert
        Assert.Equal("candidate_moved", error.Code);
        Assert.Equal("worktree moved after review", error.Message);
        Assert.Equal(TaskStatus.Review, board.GetTask(task.Id).Status);
    }

    // Boundary kind (R-0003): true external-boundary integration test. A clean
    // repository without a commit has no HEAD to compare, so the task can still
    // finish; the pure table pins the same empty-actual-head branch.
    [Fact]
    public void FinishAllowsACleanRealWorktreeWithoutAHead()
    {
        // Arrange
        using var repo = new Repo();
        var board = TestBoards.Open(repo.Root);
        var task = AddTask(board, "clean worktree", reviewCount: 0);
        var worktree = InitRepository(board.WorktreePath(task.Id));
        SetState(repo.Root, task.Id, entity =>
        {
            entity.Status = TaskStatus.Review;
            entity.Worktree = worktree;
        });

        // Act
        var finished = board.Finish(task.Id);

        // Assert
        Assert.Equal(TaskStatus.Done, finished.Status);
    }

    [Fact]
    public void FinishAllowsAReviewedNoCommitTaskOnARemoteBackedBoard()
    {
        // Arrange
        using var repo = new Repo();
        _ = AddBareOrigin(repo);
        var board = TestBoards.Open(repo.Root);
        var claimed = ReviewNoCommitTask(board, "report only");
        var baseSha = GitRunner.Out(repo.Root, ["rev-parse", "origin/main"])!;
        _ = new FleetDeliveries(repo.Root, TestClocks.Real(), TestFiles.FileSystem).Save(new DeliveryRecord
        {
            TaskId = claimed.Id,
            Branch = claimed.Branch!,
            Provider = "github",
            BaseBranch = "main",
            BaseBranchOverride = "main",
        });

        // Act
        var finished = board.Finish(claimed.Id);

        // Assert
        Assert.Equal(TaskStatus.Done, finished.Status);
        Assert.NotNull(finished.IntegratedAt);
        Assert.Equal(baseSha, finished.IntegrationSha);
        var evidence = Assert.Single(
            board.GetTask(claimed.Id, includeReviews: true).Events!,
            item => item.Kind == "finish_no_diff");
        Assert.Equal("origin/main", evidence.Data.GetProperty("base_ref").GetString());
        Assert.Equal(0, evidence.Data.GetProperty("ahead").GetInt32());
    }

    [Fact]
    public void FinishAllowsNoDiffTaskOnTheConfiguredBaseWithoutAnOverride()
    {
        // Arrange
        using var repo = new Repo();
        _ = AddBareOrigin(repo);
        var board = TestBoards.Open(repo.Root);
        var claimed = ReviewNoCommitTask(board, "report only");

        // Act
        var finished = board.Finish(claimed.Id);

        // Assert
        Assert.Equal(TaskStatus.Done, finished.Status);
        var evidence = Assert.Single(
            board.GetTask(claimed.Id, includeReviews: true).Events!,
            item => item.Kind == "finish_no_diff");
        Assert.Equal("origin/main", evidence.Data.GetProperty("base_ref").GetString());
    }

    [Fact]
    public void FinishProjectionReportsCanFinishForANoDiffRemoteTask()
    {
        // Arrange
        using var repo = new Repo();
        _ = AddBareOrigin(repo);
        var board = TestBoards.Open(repo.Root);
        var claimed = ReviewNoCommitTask(board, "report only");

        // Act
        var shown = board.GetTask(claimed.Id);

        // Assert
        Assert.True(shown.CanFinish);
    }

    [Fact]
    public void ListProjectionReportsCanFinishForANoDiffRemoteTask()
    {
        // Arrange
        using var repo = new Repo();
        _ = AddBareOrigin(repo);
        var board = TestBoards.Open(repo.Root);
        _ = ReviewNoCommitTask(board, "report only");

        // Act
        var listed = Assert.Single(board.ListTasks(status: TaskStatus.Review));

        // Assert
        Assert.True(listed.CanFinish);
    }

    [Fact]
    public void FinishProjectionReportsCannotFinishForCommitsWithoutAMergedDelivery()
    {
        // Arrange
        using var repo = new Repo();
        _ = AddBareOrigin(repo);
        var board = TestBoards.Open(repo.Root);
        var reviewed = ReviewCommittedTask(board, "delivered change");

        // Act
        var shown = board.GetTask(reviewed.Id);

        // Assert
        Assert.False(shown.CanFinish);
    }

    [Fact]
    public void ListProjectionReportsCannotFinishForCommitsWithoutAMergedDelivery()
    {
        // Arrange
        using var repo = new Repo();
        _ = AddBareOrigin(repo);
        var board = TestBoards.Open(repo.Root);
        _ = ReviewCommittedTask(board, "delivered change");

        // Act
        var listed = Assert.Single(board.ListTasks(status: TaskStatus.Review));

        // Assert
        Assert.False(listed.CanFinish);
    }

    [Fact]
    public void FinishNoDiffMarksTheTaskIntegrated()
    {
        // Arrange
        using var repo = new Repo();
        _ = AddBareOrigin(repo);
        var board = TestBoards.Open(repo.Root);
        var claimed = ReviewNoCommitTask(board, "report only");
        var baseSha = GitRunner.Out(repo.Root, ["rev-parse", "origin/main"])!;

        // Act
        var finished = board.Finish(claimed.Id);

        // Assert
        Assert.Equal(baseSha, finished.IntegrationSha);
        Assert.NotNull(finished.IntegratedAt);
    }

    [Fact]
    public void FinishNoDiffLeavesNoAwaitingIntegrationInStatus()
    {
        // Arrange
        using var repo = new Repo();
        _ = AddBareOrigin(repo);
        var board = TestBoards.Open(repo.Root);
        var claimed = ReviewNoCommitTask(board, "report only");
        _ = board.Finish(claimed.Id);

        // Act
        var status = board.StatusSummary();

        // Assert
        Assert.Empty(status.DoneUnintegrated);
        Assert.DoesNotContain(
            status.Reasons,
            reason => reason.Contains("awaiting integration", StringComparison.Ordinal));
    }

    [Fact]
    public void ArchiveSucceedsAfterANoDiffFinish()
    {
        // Arrange
        using var repo = new Repo();
        _ = AddBareOrigin(repo);
        var board = TestBoards.Open(repo.Root);
        var claimed = ReviewNoCommitTask(board, "report only");
        _ = board.Finish(claimed.Id);

        // Act
        var archived = board.ArchiveTask(claimed.Id, "cleanup");

        // Assert
        Assert.NotNull(archived.ArchivedAt);
    }

    [Fact]
    public void FinishRefusesAReviewedTaskWithCommitsAndNoMergedDelivery()
    {
        // Arrange
        using var repo = new Repo();
        _ = AddBareOrigin(repo);
        var board = TestBoards.Open(repo.Root);
        var reviewed = ReviewCommittedTask(board, "delivered change");

        // Act
        var rejected = Assert.Throws<FleetException>(() => board.Finish(reviewed.Id));

        // Assert
        Assert.Equal("delivery_incomplete", rejected.Code);
        Assert.Contains(
            $"refs/heads/{reviewed.Branch} is 1 commit(s) ahead of origin/main",
            rejected.Message,
            StringComparison.Ordinal);
        Assert.Equal(TaskStatus.Review, board.GetTask(reviewed.Id).Status);
    }

    [Fact]
    public void FinishRefusesNoDiffWhenTheWorktreeHeadIsDetachedFromTheTaskBranch()
    {
        // Arrange
        using var repo = new Repo();
        _ = AddBareOrigin(repo);
        var board = TestBoards.Open(repo.Root);
        var reviewed = ReviewNoCommitTask(board, "report only");
        _ = Commit(reviewed.Worktree!, "change");
        GitRunner.Ensure(reviewed.Worktree!, "checkout", "-q", "--detach", "origin/main");

        // Act
        var rejected = Assert.Throws<FleetException>(() => board.Finish(reviewed.Id));

        // Assert
        Assert.Equal("delivery_incomplete", rejected.Code);
        Assert.Contains(
            $"refs/heads/{reviewed.Branch} is 1 commit(s) ahead of origin/main",
            rejected.Message,
            StringComparison.Ordinal);
        Assert.Equal(TaskStatus.Review, board.GetTask(reviewed.Id).Status);
    }

    [Fact]
    public void FinishRefusesANoDiffTaskWhoseTaskBranchCannotBeResolved()
    {
        // Arrange
        using var repo = new Repo();
        _ = AddBareOrigin(repo);
        var board = TestBoards.Open(repo.Root);
        var reviewed = ReviewNoCommitTask(board, "report only");
        SetState(repo.Root, reviewed.Id, entity => entity.Branch = "missing-branch");

        // Act
        var rejected = Assert.Throws<FleetException>(() => board.Finish(reviewed.Id));

        // Assert
        Assert.Equal("delivery_incomplete", rejected.Code);
        Assert.Contains(
            "cannot resolve refs/heads/missing-branch",
            rejected.Message,
            StringComparison.Ordinal);
        Assert.Equal(TaskStatus.Review, board.GetTask(reviewed.Id).Status);
    }

    [Fact]
    public void FinishRefusesANoDiffTaskWithAMissingWorktreeOnARemoteBackedBoard()
    {
        // Arrange
        using var repo = new Repo();
        GitRunner.Ensure(repo.Root, "remote", "add", "origin", "https://example.test/repo.git");
        var board = TestBoards.Open(repo.Root);
        var task = AddTask(board, "missing worktree", reviewCount: 0);
        SetState(repo.Root, task.Id, entity =>
        {
            entity.Status = TaskStatus.Review;
            entity.Worktree = Path.Combine(repo.Root, ".fleet", "worktrees", "missing");
        });

        // Act
        var rejected = Assert.Throws<FleetException>(() => board.Finish(task.Id));

        // Assert
        Assert.Equal("delivery_incomplete", rejected.Code);
        Assert.Equal(TaskStatus.Review, board.GetTask(task.Id).Status);
    }

    [Fact]
    public void FinishRefusesWhenTheRemoteBaseIsMissingEvenIfTheLocalBaseMatches()
    {
        // Arrange
        using var repo = new Repo();
        GitRunner.Ensure(repo.Root, "remote", "add", "origin", "https://example.test/repo.git");
        var board = TestBoards.Open(repo.Root);
        var reviewed = ReviewCommittedTask(board, "locally merged");
        GitRunner.Ensure(repo.Root, "merge", "--ff-only", reviewed.Branch!);

        // Act
        var rejected = Assert.Throws<FleetException>(() => board.Finish(reviewed.Id));

        // Assert
        Assert.Equal("delivery_incomplete", rejected.Code);
        Assert.Equal(TaskStatus.Review, board.GetTask(reviewed.Id).Status);
    }

    [Fact]
    public void FinishRefusesANoDiffTaskWithoutAWorktreeOnARemoteBackedBoard()
    {
        // Arrange
        using var repo = new Repo();
        GitRunner.Ensure(repo.Root, "remote", "add", "origin", "https://example.test/repo.git");
        var board = TestBoards.Open(repo.Root);
        var task = AddTask(board, "no worktree", reviewCount: 0);
        SetState(repo.Root, task.Id, entity => entity.Status = TaskStatus.Review);

        // Act
        var rejected = Assert.Throws<FleetException>(() => board.Finish(task.Id));

        // Assert
        Assert.Equal("delivery_incomplete", rejected.Code);
        Assert.Equal(TaskStatus.Review, board.GetTask(task.Id).Status);
    }

    [Fact]
    public void ListTasksKeepsTheFirstDuplicateDeliveryRecordForFinishReadiness()
    {
        // Arrange
        using var repo = new Repo();
        _ = AddBareOrigin(repo);
        var board = TestBoards.Open(repo.Root);
        var task = ReviewCommittedTask(board, "duplicate delivery");
        var path = FleetRoot.DeliveriesPath(repo.Root);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, $$"""
            {
              "schema": 1,
              "tasks": [
                { "task_id": "{{task.Id}}", "branch": "{{task.Branch}}", "provider": "github" },
                { "task_id": "{{task.Id}}", "branch": "{{task.Branch}}", "provider": "github", "merged": true }
              ]
            }
            """);

        // Act
        var listed = board.ListTasks();

        // Assert
        var projected = Assert.Single(listed);
        Assert.Equal(task.Id, projected.Id);
        Assert.False(projected.CanFinish);
    }

    // -------------------------------------------------- cancel and reschedule

    [Fact]
    public void CancelRejectsInProgressAndTerminalWork()
    {
        using var repo = new Repo();
        var board = TestBoards.Open(repo.Root);
        _ = AddReady(board, "doing cancel");
        var doing = board.ClaimNext("worker")!;
        var inProgress = Assert.Throws<FleetException>(() => board.CancelTask(doing.Id, "stop"));
        Assert.Equal("invalid_state", inProgress.Code);

        var review = AddTask(board, "review cancel");
        SetState(repo.Root, review.Id, entity => entity.Status = TaskStatus.Review);
        var inReview = Assert.Throws<FleetException>(() => board.CancelTask(review.Id, "stop"));
        Assert.Equal("invalid_state", inReview.Code);

        var done = AddTask(board, "done cancel");
        SetState(repo.Root, done.Id, entity => entity.Status = TaskStatus.Done);
        var finished = Assert.Throws<FleetException>(() => board.CancelTask(done.Id, "stop"));
        Assert.Equal("invalid_state", finished.Code);

        var unknown = Assert.Throws<FleetException>(() => board.CancelTask("T-9999", "stop"));
        Assert.Equal("unknown_task", unknown.Code);

        var idle = AddTask(board, "idle cancel");
        var cancelled = board.CancelTask(idle.Id, "obsolete");

        Assert.Equal(TaskStatus.Cancelled, cancelled.Status);
        Assert.Equal("obsolete", cancelled.BlockedReason);
        Assert.Null(cancelled.Owner);
    }

    [Fact]
    public void UnblockReturnsBlockedTasksToReadyWithAFreshRetryBudget()
    {
        using var repo = new Repo();
        var board = TestBoards.Open(repo.Root);
        _ = AddReady(board, "unblock");
        var claimed = board.ClaimNext("worker")!;
        _ = board.BlockTask(claimed.Id, "waiting");

        var unblocked = board.Unblock(claimed.Id);

        Assert.Equal(TaskStatus.Ready, unblocked.Status);
        Assert.Equal(0, unblocked.Attempts);
        Assert.Null(unblocked.BlockedReason);
        Assert.Null(unblocked.Owner);
        Assert.Null(unblocked.LeaseUntil);
        Assert.Contains(
            board.GetTask(claimed.Id, includeReviews: true).Events!,
            item => item.Kind == "unblocked");

        var unknown = Assert.Throws<FleetException>(() => board.Unblock("T-9999"));
        Assert.Equal("unknown_task", unknown.Code);

        var idle = AddTask(board, "idle unblock");
        var invalid = Assert.Throws<FleetException>(() => board.Unblock(idle.Id));
        Assert.Equal("invalid_state", invalid.Code);
    }

    [Fact]
    public void RetryRequeuesUnfinishedTasksOnly()
    {
        using var repo = new Repo();
        var board = TestBoards.Open(repo.Root);
        var blocked = AddTask(board, "blocked retry");
        _ = board.BlockTask(blocked.Id, "waiting");
        SetState(repo.Root, blocked.Id, entity => entity.Attempts = 2);

        var retried = board.Retry(blocked.Id);

        Assert.Equal(TaskStatus.Ready, retried.Status);
        Assert.Equal(0, retried.Attempts);
        Assert.Null(retried.BlockedReason);
        Assert.Null(retried.Owner);
        Assert.Contains(
            board.GetTask(blocked.Id, includeReviews: true).Events!,
            item => item.Kind == "retry");

        var done = AddTask(board, "done retry");
        SetState(repo.Root, done.Id, entity => entity.Status = TaskStatus.Done);
        var finished = Assert.Throws<FleetException>(() => board.Retry(done.Id));
        Assert.Equal("invalid_state", finished.Code);

        var cancelled = AddTask(board, "cancelled retry");
        SetState(repo.Root, cancelled.Id, entity => entity.Status = TaskStatus.Cancelled);
        var cancelledError = Assert.Throws<FleetException>(() => board.Retry(cancelled.Id));
        Assert.Equal("invalid_state", cancelledError.Code);

        var unknown = Assert.Throws<FleetException>(() => board.Retry("T-9999"));
        Assert.Equal("unknown_task", unknown.Code);
    }

    // -------------------------------------------------------------- recover

    [Fact]
    public void RecoverRequeuesExpiredLeases()
    {
        using var repo = new Repo();
        Configure(repo.Root, config => config.Wip.Doing = 8);
        var board = TestBoards.Open(repo.Root);

        var noLease = AddTask(board, "no lease");
        SetState(repo.Root, noLease.Id, entity =>
        {
            entity.Status = TaskStatus.Doing;
            entity.Owner = "worker";
            entity.Attempts = 2;
        });

        var expiredTask = AddReady(board, "expired lease");
        var expired = board.ClaimTask(expiredTask.Id, "worker", null, leaseMinutes: -5);

        var liveTask = AddReady(board, "live lease");
        var live = board.ClaimTask(liveTask.Id, "worker", null, leaseMinutes: 90);

        var recovered = board.Recover();

        Assert.Equal(2, recovered.Count);
        var requeuedNoLease = Assert.Single(recovered, item => item.Id == noLease.Id);
        Assert.Equal(TaskStatus.Ready, requeuedNoLease.Status);
        Assert.Null(requeuedNoLease.Reason);
        var requeuedExpired = Assert.Single(recovered, item => item.Id == expired.Id);
        Assert.Equal(TaskStatus.Ready, requeuedExpired.Status);
        Assert.Null(requeuedExpired.Reason);

        var noLeaseState = board.GetTask(noLease.Id);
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
        var board = TestBoards.Open(repo.Root);
        var task = AddReady(board, "exhausted lease");
        var claimed = board.ClaimTask(task.Id, "worker", null, leaseMinutes: -5);
        Assert.Equal(1, claimed.Attempts);

        var recovered = board.Recover();

        var entry = Assert.Single(recovered);
        Assert.Equal(task.Id, entry.Id);
        Assert.Equal(TaskStatus.Blocked, entry.Status);
        Assert.Equal("lease expired after 1 attempts", entry.Reason);
        var blocked = board.GetTask(task.Id);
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
        var board = TestBoards.Open(repo.Root);
        var task = AddTask(board, "guards");
        using var database = new FleetDbContextFactory(repo.Root).Create();

        var unknown = Assert.Throws<FleetException>(() => FleetBoard.RequireTask(database, "T-9999"));
        Assert.Equal("unknown_task", unknown.Code);
        var entity = FleetBoard.RequireTask(database, task.Id);
        Assert.Equal(task.Id, entity.Id);

        FleetBoard.RequireStatus(entity, TaskStatus.Backlog, "unexpected");
        var invalid = Assert.Throws<FleetException>(
            () => FleetBoard.RequireStatus(entity, TaskStatus.Doing, "cannot move", "not_claimable"));
        Assert.Equal("not_claimable", invalid.Code);
        Assert.Equal("cannot move", invalid.Message);
    }

    [Fact]
    public void RequeueExpiredLeavesTasksThatAreNoLongerInProgressAlone()
    {
        using var repo = new Repo();
        var board = TestBoards.Open(repo.Root);
        var idle = AddTask(board, "idle requeue");
        var doing = AddTask(board, "doing requeue");
        SetState(repo.Root, doing.Id, entity => entity.Status = TaskStatus.Doing);

        Assert.False(board.RequeueExpired(idle.Id, 1, TaskStatus.Ready, null, "fleetd"));
        Assert.True(board.RequeueExpired(doing.Id, 1, TaskStatus.Ready, null, "fleetd"));
        Assert.Equal(TaskStatus.Ready, board.GetTask(doing.Id).Status);
        Assert.Throws<FleetException>(
            () => board.RequeueExpired("T-9999", 1, TaskStatus.Ready, null, "fleetd"));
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
        var created = board.AddTask(new AddTaskRequest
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

    private static string AddBareOrigin(Repo repo)
    {
        var remote = Path.Combine(repo.Root, "origin.git");
        GitRunner.Ensure(repo.Root, "init", "-q", "--bare", "--initial-branch=main", remote);
        GitRunner.Ensure(repo.Root, "remote", "add", "origin", remote);
        GitRunner.Ensure(repo.Root, "push", "-q", "origin", "main");
        GitRunner.Ensure(repo.Root, "fetch", "-q", "origin");
        return remote;
    }

    private static FleetTask ReviewNoCommitTask(FleetBoard board, string title)
    {
        var task = AddReady(board, title);
        var claimed = board.ClaimTask(task.Id, "worker");
        _ = board.Submit(claimed.Id, "no tracked change");
        _ = board.RecordReview(claimed.Id, "primary", ReviewVerdict.Approve, summary: "ok");
        return board.GetTask(claimed.Id);
    }

    private static FleetTask ReviewCommittedTask(FleetBoard board, string title)
    {
        var task = AddReady(board, title);
        var claimed = board.ClaimTask(task.Id, "worker");
        var head = Commit(claimed.Worktree!, "change");
        _ = board.Submit(claimed.Id, "ready", head);
        _ = board.RecordReview(claimed.Id, "primary", ReviewVerdict.Approve, summary: "ok");
        return board.GetTask(claimed.Id);
    }

    private static void Configure(string root, Action<FleetConfig> change)
    {
        var config = FleetConfig.Load(root, TestFiles.FileSystem);
        change(config);
        config.Save(root, TestFiles.FileSystem);
    }

    private static void SetState(string root, string taskId, Action<TaskEntity> mutate)
    {
        using var database = new FleetDbContextFactory(root).Create();
        var entity = database.Tasks.Single(task => task.Id == taskId);
        mutate(entity);
        entity.UpdatedAt = FleetTime.Format(DateTimeOffset.UtcNow);
        database.SaveChanges();
    }

    private static string CreateConflictingWorktree(string root, FleetTask task)
    {
        var path = Path.Combine(root, ".fleet", "conflict-" + task.Id);
        GitRunner.Ensure(root, "worktree", "add", "-b", FleetBoard.BranchName(task.Id), path, "HEAD");
        return path;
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

    private static FleetBoard OpenSubmitBoard(string root, IGit git, IFleetFileSystem files)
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

        public void Move(string source, string destination) => _inner.Move(source, destination);

        public void DeleteFile(string path) => _inner.DeleteFile(path);

        public void DeleteDirectory(string path, bool recursive) => _inner.DeleteDirectory(path, recursive);

        public void CreateDirectory(string path) => _inner.CreateDirectory(path);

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
        var taskId = "T-0001";

        // Act
        var error = Record.Exception(() => SubmitRules.RequireDoing(taskId, status));

        // Assert
        if (expectedCode is null)
        {
            Assert.Null(error);
        }
        else
        {
            var fleetError = Assert.IsType<FleetException>(error);
            Assert.Equal(expectedCode, fleetError.Code);
            Assert.Equal("T-0001 is not in progress", fleetError.Message);
        }
    }

    [Theory]
    [InlineData(true, null)]
    [InlineData(false, "worktree_error")]
    public void RequireWorktreeAcceptsOnlyAnExistingDirectory(bool directoryExists, string? expectedCode)
    {
        // Arrange
        var worktree = "wt";

        // Act
        var error = Record.Exception(() => SubmitRules.RequireWorktree(worktree, directoryExists));

        // Assert
        if (expectedCode is null)
        {
            Assert.Null(error);
        }
        else
        {
            var fleetError = Assert.IsType<FleetException>(error);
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
        var worktree = "wt";
        var status = new GitResult(exitCode, stdOut, string.Empty);

        // Act
        var error = Record.Exception(() => SubmitRules.RequireClean(worktree, status));

        // Assert
        if (expectedCode is null)
        {
            Assert.Null(error);
        }
        else
        {
            var fleetError = Assert.IsType<FleetException>(error);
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
        var error = Assert.Throws<FleetException>(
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
        var taskId = "T-0001";

        // Act
        var error = Record.Exception(() => FinishRules.RequireReview(taskId, status));

        // Assert
        if (expectedMessage is null)
        {
            Assert.Null(error);
        }
        else
        {
            var fleetError = Assert.IsType<FleetException>(error);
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
        var taskId = "T-0001";

        // Act
        var error = Record.Exception(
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
            var fleetError = Assert.IsType<FleetException>(error);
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
        var taskId = "T-0001";

        // Act
        var error = Record.Exception(
            () => FinishRules.RequireReviews(taskId, reviewCount, approvals, degradedReason));

        // Assert
        if (expectedCode is null)
        {
            Assert.Null(error);
        }
        else
        {
            var fleetError = Assert.IsType<FleetException>(error);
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
        var taskId = "T-0001";

        // Act
        var error = Record.Exception(
            () => FinishRules.RequireVerification(taskId, verifyRequired, verified));

        // Assert
        if (expectedCode is null)
        {
            Assert.Null(error);
        }
        else
        {
            var fleetError = Assert.IsType<FleetException>(error);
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
        var error = Record.Exception(() => FinishRules.RequireForce(force, risk));

        // Assert
        if (expectedCode is null)
        {
            Assert.Null(error);
        }
        else
        {
            var fleetError = Assert.IsType<FleetException>(error);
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
        var error = Record.Exception(() => FinishRules.RequireCleanWorktree(porcelainStatus));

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
        var error = Assert.Throws<FleetException>(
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
        var error = Record.Exception(
            () => FinishRules.RequireHeadUnmoved(reviewedHead, actualHead));

        // Assert
        if (expectedCode is null)
        {
            Assert.Null(error);
        }
        else
        {
            var fleetError = Assert.IsType<FleetException>(error);
            Assert.Equal(expectedCode, fleetError.Code);
            Assert.Equal("worktree moved after review", fleetError.Message);
        }
    }
}
