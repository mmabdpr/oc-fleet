using System.Runtime.Versioning;
using OcFleet.Core;
using TaskStatus = OcFleet.Core.TaskStatus;

namespace OcFleet.Tests;

public sealed class BehaviorTests
{
    [Fact]
    public void BlockedReviewCanBeReworkedAndFinished()
    {
        using var repo = new TestRepo();
        var board = TestBoards.Open(repo.Root);
        var task = AddReady(board, "review loop", "src/a.cs");
        var claimed = board.ClaimNext()!;
        _ = Commit(repo.Root, claimed.Worktree!, "first");
        _ = board.Submit(claimed.Id, "first try", head: GitRunner.Out(claimed.Worktree!, ["rev-parse", "HEAD"]));

        _ = board.RecordReview(claimed.Id, "primary", ReviewVerdict.Block, findings: "fix it");
        var reopened = board.GetTask(claimed.Id);
        Assert.Equal(TaskStatus.Ready, reopened.Status);

        var again = board.ClaimTask(claimed.Id)!;
        File.WriteAllText(Path.Combine(again.Worktree!, "src", "a.cs"), "fixed\n");
        GitRunner.Ensure(again.Worktree!, "add", "src/a.cs");
        GitRunner.Ensure(again.Worktree!, "-c", "commit.gpgsign=false", "commit", "-q", "-m", "fix");
        var head = GitRunner.Out(again.Worktree!, ["rev-parse", "HEAD"]);
        _ = board.Submit(again.Id, "fixed", head);
        _ = board.RecordReview(again.Id, "primary", ReviewVerdict.Approve, summary: "ok");
        var finished = board.Finish(again.Id);
        Assert.Equal(TaskStatus.Done, finished.Status);
    }

    [Fact]
    public void RefineCanRenameTaskWithoutPromotingIt()
    {
        using var repo = new TestRepo();
        var board = TestBoards.Open(repo.Root);
        var task = AddReady(board, "old title", "docs/old.md");

        var renamed = board.Refine(
            task.Id,
            ready: false,
            changes: new UpdateTaskRequest { Title = "  new title  " });

        Assert.Equal("new title", renamed.Title);
        Assert.Equal(task.Id, renamed.Id);
        Assert.Equal("new title", board.GetTask(task.Id).Title);
        Assert.Throws<FleetException>(() => board.Refine(
            task.Id,
            ready: false,
            changes: new UpdateTaskRequest { Title = "   " }));
    }

    [Fact]
    public void ObsoleteWorkIsCancelledNotBlocked()
    {
        using var repo = new TestRepo();
        var board = TestBoards.Open(repo.Root);
        var task = AddReady(board, "obsolete docs", "docs/old.md");
        _ = board.BlockTask(task.Id, "obsolete per user");

        var cancelled = board.CancelTask(task.Id, "obsolete per user");

        Assert.Equal(TaskStatus.Cancelled, cancelled.Status);
        Assert.Equal("obsolete per user", cancelled.BlockedReason);
        var status = board.StatusSummary();
        Assert.Equal(0, status.Counts.Blocked);
        Assert.Equal(1, status.Counts.Cancelled);
        Assert.Throws<FleetException>(() => board.BlockTask(task.Id, "again"));
        Assert.Throws<FleetException>(() => board.Retry(task.Id));
        Assert.Throws<FleetException>(() => board.CancelTask(task.Id, "again"));
    }

    [Fact]
    public void RiskyTasksRequireVerificationOnTheCurrentHead()
    {
        using var repo = new TestRepo();
        var board = TestBoards.Open(repo.Root);
        _ = board.AddTask(new AddTaskRequest
        {
            Title = "risky",
            Acceptance = "works",
            Touches = ["src/b.cs"],
            Risk = TaskRisk.Risky,
            Ready = true,
        });
        var claimed = board.ClaimNext()!;
        _ = Commit(repo.Root, claimed.Worktree!, "risky");
        var head = GitRunner.Out(claimed.Worktree!, ["rev-parse", "HEAD"]);
        _ = board.Submit(claimed.Id, "ready", head);
        _ = board.RecordReview(claimed.Id, "primary", ReviewVerdict.Approve);
        _ = board.RecordReview(claimed.Id, "secondary", ReviewVerdict.Approve);
        var failed = board.RecordVerification(claimed.Id, VerificationStatus.Fail, "no");
        Assert.Equal(TaskStatus.Ready, failed.Status);

        var again = board.ClaimTask(claimed.Id)!;
        File.WriteAllText(Path.Combine(again.Worktree!, "src", "b.cs"), "second\n");
        GitRunner.Ensure(again.Worktree!, "add", "src/b.cs");
        GitRunner.Ensure(again.Worktree!, "-c", "commit.gpgsign=false", "commit", "-q", "-m", "second");
        var secondHead = GitRunner.Out(again.Worktree!, ["rev-parse", "HEAD"]);
        _ = board.Submit(again.Id, "second", secondHead);
        _ = board.RecordReview(again.Id, "primary", ReviewVerdict.Approve);
        _ = board.RecordReview(again.Id, "secondary", ReviewVerdict.Approve);
        var verified = board.RecordVerification(again.Id, VerificationStatus.Pass, "pass");
        Assert.True(verified.Verified);
        Assert.Equal(TaskStatus.Done, board.Finish(again.Id).Status);
    }

    [Fact]
    public async Task ParallelClaimsDoNotDuplicateWork()
    {
        using var repo = new TestRepo();
        var board = TestBoards.Open(repo.Root);
        _ = AddReady(board, "one", "src/one.cs");
        _ = AddReady(board, "two", "src/two.cs");

        var claimed = await Task.WhenAll(
            Task.Run(() => board.ClaimNext("worker-1")),
            Task.Run(() => board.ClaimNext("worker-2")));
        Assert.All(claimed, task => Assert.NotNull(task));
        Assert.Equal(2, claimed.Select(task => task!.Id).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(2, board.StatusSummary().Counts.Doing);
    }

    [Fact]
    public void ClaimNextDiscardsAPartialWorktreeAndReclaimsTheTask()
    {
        using var repo = new TestRepo();
        var board = TestBoards.Open(repo.Root);
        var task = AddReady(board, "partial worktree", "src/partial.cs");
        var partial = board.WorktreePath(task.Id);
        Directory.CreateDirectory(partial);
        File.WriteAllText(Path.Combine(partial, "leftover.txt"), "partial\n");

        var claimed = board.ClaimNext();

        Assert.NotNull(claimed);
        Assert.Equal(task.Id, claimed.Id);
        Assert.Equal(TaskStatus.Doing, claimed.Status);
        Assert.True(File.Exists(Path.Combine(claimed.Worktree!, ".git")));
        Assert.False(File.Exists(Path.Combine(partial, "leftover.txt")));
    }

    [Fact]
    public void ClaimNextDiscardsAFileAtTheWorktreePathAndReclaimsTheTask()
    {
        using var repo = new TestRepo();
        var board = TestBoards.Open(repo.Root);
        var task = AddReady(board, "file at worktree path", "src/file.cs");
        var stale = board.WorktreePath(task.Id);
        Directory.CreateDirectory(Path.GetDirectoryName(stale)!);
        File.WriteAllText(stale, "not a worktree\n");

        var claimed = board.ClaimNext();

        Assert.NotNull(claimed);
        Assert.Equal(task.Id, claimed.Id);
        Assert.Equal(TaskStatus.Doing, claimed.Status);
        Assert.True(Directory.Exists(stale));
        Assert.True(File.Exists(Path.Combine(stale, ".git")));
    }

    [Fact]
    public void ClaimTaskRevertsWhenAStaleWorktreeFileCannotBeDeleted()
    {
        // Windows does not deny deleting a file when only the parent
        // directory's write bit is removed; the CI matrix runs Unix hosts.
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var repo = new TestRepo();
        var board = TestBoards.Open(repo.Root);
        var task = AddReady(board, "undeletable stale path", "src/stale.cs");
        var stale = board.WorktreePath(task.Id);
        var parent = Path.GetDirectoryName(stale)!;
        Directory.CreateDirectory(parent);
        File.WriteAllText(stale, "not a worktree\n");
        var originalMode = File.GetUnixFileMode(parent);
        File.SetUnixFileMode(parent, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            var error = Assert.Throws<FleetException>(() => board.ClaimTask(task.Id));

            Assert.Equal("worktree_error", error.Code);
            Assert.Contains("cannot discard stale worktree path", error.Message, StringComparison.Ordinal);
            var reverted = board.GetTask(task.Id);
            Assert.Equal(TaskStatus.Ready, reverted.Status);
            Assert.Null(reverted.Owner);
            Assert.Null(reverted.LeaseUntil);
            Assert.Null(reverted.Worktree);
            Assert.Null(reverted.Branch);
            Assert.Equal(1, reverted.Attempts);
            Assert.Contains(
                board.GetTask(task.Id, includeReviews: true).Events!,
                item => item.Kind == "claim_reverted");
        }
        finally
        {
            File.SetUnixFileMode(parent, originalMode);
        }

        var claimed = board.ClaimTask(task.Id);
        Assert.Equal(TaskStatus.Doing, claimed.Status);
        Assert.True(File.Exists(Path.Combine(claimed.Worktree!, ".git")));
    }

    [Fact]
    public void ClaimNextRescansWhenWorktreeCreationFails()
    {
        using var repo = new TestRepo();
        var board = TestBoards.Open(repo.Root);
        var task = AddReady(board, "retry me", "src/retry.cs");
        var conflict = CreateConflictingWorktree(repo.Root, task);

        var first = board.ClaimNext();

        Assert.Null(first);
        var stillReady = board.GetTask(task.Id);
        Assert.Equal(TaskStatus.Ready, stillReady.Status);
        Assert.Equal(1, stillReady.Attempts);
        Assert.False(Directory.Exists(board.WorktreePath(task.Id)));
        var events = board.GetTask(task.Id, includeReviews: true).Events!;
        Assert.Equal(2, events.Count(item => item.Kind == "claim_reverted"));

        GitRunner.Ensure(repo.Root, "worktree", "remove", "--force", conflict);

        var claimed = board.ClaimNext();
        Assert.NotNull(claimed);
        Assert.Equal(task.Id, claimed.Id);
        Assert.Equal(TaskStatus.Doing, claimed.Status);
        Assert.True(File.Exists(Path.Combine(claimed.Worktree!, ".git")));
    }

    [Fact]
    public void ClaimNextClaimsAnotherTaskWhenOneWorktreeCreationFails()
    {
        using var repo = new TestRepo();
        var config = FleetConfig.Load(repo.Root, TestFiles.FileSystem);
        config.Wip.Doing = 2;
        config.Save(repo.Root, TestFiles.FileSystem);
        var board = TestBoards.Open(repo.Root);
        var blocked = AddReady(board, "conflicting branch", "src/conflict.cs", priority: 10);
        var other = AddReady(board, "claimable", "src/claimable.cs", priority: 20);
        var conflict = CreateConflictingWorktree(repo.Root, blocked);

        var claimed = board.ClaimNext();

        Assert.NotNull(claimed);
        Assert.Equal(other.Id, claimed.Id);
        var stillReady = board.GetTask(blocked.Id);
        Assert.Equal(TaskStatus.Ready, stillReady.Status);
        Assert.Equal(1, stillReady.Attempts);

        GitRunner.Ensure(repo.Root, "worktree", "remove", "--force", conflict);
        var recovered = board.ClaimNext();
        Assert.NotNull(recovered);
        Assert.Equal(blocked.Id, recovered.Id);
    }

    [Fact]
    public void EnsureWorktreeRejectsPathsOutsideTheWorktreeRoot()
    {
        using var repo = new TestRepo();
        var board = TestBoards.Open(repo.Root);
        var outside = Path.Combine(repo.Root, ".fleet", "outside");
        Directory.CreateDirectory(outside);
        var marker = Path.Combine(outside, "keep.txt");
        File.WriteAllText(marker, "keep\n");

        var error = Assert.Throws<FleetException>(() => board.EnsureWorktree("../outside"));

        Assert.Equal("worktree_error", error.Code);
        Assert.True(File.Exists(marker));
    }

    [Fact]
    public void QuotaFallsBackToTheFallbackRoleAndNeverThrows()
    {
        // The probe fixture is a POSIX shell script.
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var repo = new TestRepo();
        var script = WriteProbeScript(
            repo.Root,
            "printf '%s' '{\"models\":{\"primary\":{\"status\":\"exhausted\"},\"secondary\":{\"status\":\"ok\"}}}'");

        var config = FleetConfig.Load(repo.Root, TestFiles.FileSystem);
        config.QuotaProbe = ["/bin/sh", script];
        config.ReviewModels = new ReviewModels
        {
            Primary = "primary-model",
            Secondary = "secondary-model",
            Fallback = "fallback-model",
        };
        config.Save(repo.Root, TestFiles.FileSystem);

        var plan = FleetQuota.Probe(repo.Root, TestClocks.Real(), TestProcesses.Runner(), TestFiles.FileSystem, refresh: true);
        Assert.True(plan.ProbeOk, plan.ProbeError);
        Assert.False(plan.Degraded);
        var selected = FleetQuota.PickReviewers(plan, 2);
        Assert.Contains(selected, item => item.Family == "secondary");
        Assert.Contains(selected, item => item.Family == "fallback");
        Assert.True(File.Exists(Path.Combine(repo.Root, FleetRoot.FleetDir, "cache", "quota.json")));
    }

    [Fact]
    public void CachedQuotaReadsDiskWithoutRunningTheProbe()
    {
        // The probe fixture is a POSIX shell script.
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var repo = new TestRepo();
        var marker = Path.Combine(repo.Root, "probe-ran");
        var script = WriteProbeScript(
            repo.Root,
            $"touch \"{marker}\"\nprintf '%s' '{{\"models\":{{\"primary\":{{\"status\":\"ok\"}}}}}}'");

        var config = FleetConfig.Load(repo.Root, TestFiles.FileSystem);
        config.QuotaProbe = ["/bin/sh", script];
        config.ReviewModels = new ReviewModels
        {
            Primary = "primary-model",
            Secondary = "secondary-model",
            Fallback = "fallback-model",
        };
        config.Save(repo.Root, TestFiles.FileSystem);

        var unprobed = FleetQuota.Cached(repo.Root, TestClocks.Real(), TestFiles.FileSystem);
        Assert.False(File.Exists(marker));
        Assert.False(unprobed.Cached);
        Assert.Equal("quota has not been probed yet", unprobed.Reason);

        var fresh = FleetQuota.Probe(repo.Root, TestClocks.Real(), TestProcesses.Runner(), TestFiles.FileSystem, refresh: true);
        Assert.True(fresh.ProbeOk, fresh.ProbeError);
        Assert.True(File.Exists(marker));
        File.Delete(marker);

        var cached = FleetQuota.Cached(repo.Root, TestClocks.Real(), TestFiles.FileSystem);
        Assert.True(cached.Cached);
        Assert.True(cached.ProbeOk);
        Assert.False(File.Exists(marker));
    }

    [Fact]
    public void QuotaProbeRunsANonExecutableScriptThroughItsInterpreter()
    {
        // The probe fixture is a POSIX shell script.
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var repo = new TestRepo();
        var script = WriteProbeScript(repo.Root, "printf '%s' '{\"models\":{\"primary\":{\"status\":\"ok\"}}}'");

        var config = FleetConfig.Load(repo.Root, TestFiles.FileSystem);
        config.QuotaProbe = ["/bin/sh", script];
        config.ReviewModels = new ReviewModels
        {
            Primary = "primary-model",
            Fallback = "fallback-model",
        };
        config.Save(repo.Root, TestFiles.FileSystem);

        var plan = FleetQuota.Probe(repo.Root, TestClocks.Real(), TestProcesses.Runner(), TestFiles.FileSystem, refresh: true);

        Assert.True(plan.ProbeOk, plan.ProbeError);
        Assert.Equal(["primary"], plan.Healthy.Select(item => item.Family));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(script));
    }

    [Fact]
    public void RenderedBoardIsSelfContained()
    {
        using var repo = new TestRepo();
        var board = TestBoards.Open(repo.Root);
        _ = AddReady(board, "render me", "src/render.cs");
        var html = FleetBoardRenderer.Render(board, "html");
        Assert.Contains("render me", html, StringComparison.Ordinal);
        Assert.Contains("http-equiv=\"refresh\"", html, StringComparison.Ordinal);
        Assert.Contains("Fleet board", html, StringComparison.Ordinal);
    }

    [Fact]
    public void ClaimedTasksExposeStartedAtInListAndDetail()
    {
        using var repo = new TestRepo();
        var board = TestBoards.Open(repo.Root);
        var task = AddReady(board, "start clock", "src/start.cs");

        var claimed = board.ClaimTask(task.Id);

        var listed = board.ListTasks().Single(item => item.Id == task.Id);
        var detail = board.GetTask(task.Id);
        Assert.NotNull(claimed.StartedAt);
        Assert.Equal(claimed.StartedAt, listed.StartedAt);
        Assert.Equal(listed.StartedAt, detail.StartedAt);
    }

    [Fact]
    public void UnclaimedTasksHaveNoStartedAt()
    {
        using var repo = new TestRepo();
        var board = TestBoards.Open(repo.Root);
        var task = AddReady(board, "waiting", "src/wait.cs");

        var listed = board.ListTasks().Single(item => item.Id == task.Id);
        var detail = board.GetTask(task.Id);

        Assert.Null(listed.StartedAt);
        Assert.Null(detail.StartedAt);
    }

    private static FleetTask AddReady(FleetBoard board, string title, string touch, int priority = 50) =>
        board.AddTask(new AddTaskRequest
        {
            Title = title,
            Acceptance = "done",
            Touches = [touch],
            Priority = priority,
            Ready = true,
        });

    private static string CreateConflictingWorktree(string root, FleetTask task)
    {
        var path = Path.Combine(root, ".fleet", "conflict-" + task.Id);
        GitRunner.Ensure(root, "worktree", "add", "-b", FleetBoard.BranchName(task.Id), path, "HEAD");
        return path;
    }

    private static string? Commit(string root, string worktree, string name)
    {
        var directory = Path.GetDirectoryName(Path.Combine(worktree, "src", "x"));
        Directory.CreateDirectory(directory!);
        var file = Path.Combine(worktree, "src", name + ".cs");
        File.WriteAllText(file, "// " + name + "\n");
        GitRunner.Ensure(worktree, "add", ".");
        GitRunner.Ensure(worktree, "-c", "commit.gpgsign=false", "commit", "-q", "-m", name);
        return GitRunner.Out(worktree, ["rev-parse", "HEAD"]);
    }

    // The quota probe is invoked through an interpreter and the script is left
    // non-executable on purpose: executing a script directly depends on the
    // executable bit and on the temp mount allowing execution, neither of which
    // is portable across CI hosts.
    [UnsupportedOSPlatform("windows")]
    private static string WriteProbeScript(string root, string body)
    {
        var script = Path.Combine(root, "probe.sh");
        File.WriteAllText(script, "#!/bin/sh\n" + body + "\n");
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        return script;
    }

    private sealed class TestRepo : IDisposable
    {
        public TestRepo()
        {
            Root = Path.Combine(Path.GetTempPath(), "oc-fleet-behavior-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            GitRunner.Ensure(Root, "init", "-q", "--initial-branch=main");
            GitRunner.Ensure(Root, "config", "user.email", "fleet@example.test");
            GitRunner.Ensure(Root, "config", "user.name", "Fleet Test");
            GitRunner.Ensure(Root, "config", "commit.gpgsign", "false");
            File.WriteAllText(Path.Combine(Root, "README.md"), "test\n");
            GitRunner.Ensure(Root, "add", "README.md");
            GitRunner.Ensure(Root, "-c", "commit.gpgsign=false", "commit", "-q", "-m", "initial");
            _ = FleetInitializer.Initialize(Root, TestClocks.Real(), new SystemGitProbe(), TestFiles.FileSystem);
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
                // Best effort.
            }
        }
    }
}
