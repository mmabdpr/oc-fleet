using OcFleet.Core;
using TaskStatus = OcFleet.Core.TaskStatus;

namespace OcFleet.Tests;

public sealed class BoardSmokeTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "oc-fleet-test-" + Guid.NewGuid().ToString("N"));

    public BoardSmokeTests()
    {
        Directory.CreateDirectory(_root);
        GitRunner.Ensure(_root, "init", "-q", "--initial-branch=main");
        GitRunner.Ensure(_root, "config", "user.email", "fleet@example.test");
        GitRunner.Ensure(_root, "config", "user.name", "Fleet Test");
        GitRunner.Ensure(_root, "config", "commit.gpgsign", "false");
        File.WriteAllText(Path.Combine(_root, "README.md"), "smoke\n");
        GitRunner.Ensure(_root, "add", "README.md");
        GitRunner.Ensure(_root, "-c", "commit.gpgsign=false", "commit", "-q", "-m", "initial");
    }

    [Fact]
    public void CanInitializeClaimSubmitReviewAndFinish()
    {
        var init = FleetInitializer.Initialize(_root, TestClocks.Real(), new SystemGitProbe(), TestFiles.FileSystem);
        Assert.True(File.Exists(init.Board));

        var board = TestBoards.Open(_root);
        var task = board.AddTask(new AddTaskRequest
        {
            Title = "Make a small change",
            Acceptance = "A file exists",
            Touches = ["README.md"],
            Ready = true,
        });
        Assert.Equal(TaskStatus.Ready, task.Status);

        var claimed = board.ClaimNext("tester", "ses_test");
        Assert.NotNull(claimed);
        Assert.Equal(TaskStatus.Doing, claimed.Status);
        Assert.True(Directory.Exists(claimed.Worktree));

        File.AppendAllText(Path.Combine(claimed.Worktree!, "README.md"), "changed\n");
        GitRunner.Ensure(claimed.Worktree!, "add", "README.md");
        GitRunner.Ensure(claimed.Worktree!, "-c", "commit.gpgsign=false", "commit", "-q", "-m", "change");
        var head = GitRunner.Out(claimed.Worktree!, ["rev-parse", "HEAD"]);

        var submitted = board.Submit(claimed.Id, "done", head, "file changed");
        Assert.Equal(TaskStatus.Review, submitted.Status);

        _ = board.RecordReview(claimed.Id, "fallback", ReviewVerdict.Approve, summary: "ok");
        var finished = board.Finish(claimed.Id, "done");
        Assert.Equal(TaskStatus.Done, finished.Status);

        var status = board.StatusSummary();
        Assert.Equal(1, status.Counts.Done);
        Assert.NotNull(status.Capacity);
        Assert.Equal("auto", status.Wip.Mode);
        Assert.False(status.Capacity.HardBlock);
        Assert.Single(status.DoneUnintegrated);
    }

    [Fact]
    public void DependencyAndReviewReworkAreEnforced()
    {
        _ = FleetInitializer.Initialize(_root, TestClocks.Real(), new SystemGitProbe(), TestFiles.FileSystem);
        var board = TestBoards.Open(_root);
        var first = board.AddTask(new AddTaskRequest
        {
            Title = "First",
            Acceptance = "first done",
            Touches = ["a.txt"],
            Ready = true,
        });
        var second = board.AddTask(new AddTaskRequest
        {
            Title = "Second",
            Acceptance = "second done",
            Touches = ["b.txt"],
            DependsOn = [first.Id],
            Ready = true,
        });

        Assert.False(board.GetTask(second.Id).DepsDone);
        var ready = board.StatusSummary().Ready;
        Assert.Single(ready);
        Assert.Equal(first.Id, ready[0].Id);
        var claimed = board.ClaimNext();
        Assert.NotNull(claimed);
        Assert.Equal(first.Id, claimed.Id);
        Assert.Null(board.ClaimNext());

        Assert.Throws<FleetException>(() => board.ClaimTask(second.Id));
    }

    [Fact]
    public void FixedCapacityCapsConcurrentClaims()
    {
        _ = FleetInitializer.Initialize(_root, TestClocks.Real(), new SystemGitProbe(), TestFiles.FileSystem, wipDoing: 1);
        var board = TestBoards.Open(_root);
        _ = board.AddTask(new AddTaskRequest
        {
            Title = "First",
            Acceptance = "first done",
            Touches = ["a.txt"],
            Ready = true,
        });
        _ = board.AddTask(new AddTaskRequest
        {
            Title = "Second",
            Acceptance = "second done",
            Touches = ["b.txt"],
            Ready = true,
        });

        Assert.NotNull(board.ClaimNext());
        Assert.Null(board.ClaimNext());

        var status = board.StatusSummary();
        Assert.Equal("fixed", status.Wip.Mode);
        Assert.Equal(1, status.Wip.Max);
        Assert.Equal(1, status.Wip.Doing);
    }

    [Fact]
    public void BacklogWithAcceptanceIsActionable()
    {
        _ = FleetInitializer.Initialize(_root, TestClocks.Real(), new SystemGitProbe(), TestFiles.FileSystem);
        var board = TestBoards.Open(_root);
        _ = board.AddTask(new AddTaskRequest
        {
            Title = "Specified backlog task",
            Acceptance = "The work is small and fully described.",
            Ready = false,
        });

        var status = board.StatusSummary();

        Assert.True(status.NeedsTick);
        Assert.True(status.Stalled);
        Assert.Equal(1, status.ActionableBacklog);
        Assert.Contains(
            status.Reasons,
            reason => reason.Contains("actionable backlog", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(
            "actionable backlog",
            status.StallReason,
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BacklogWithoutAcceptanceReasonsAboutRefinement()
    {
        _ = FleetInitializer.Initialize(_root, TestClocks.Real(), new SystemGitProbe(), TestFiles.FileSystem);
        var board = TestBoards.Open(_root);
        _ = board.AddTask(new AddTaskRequest
        {
            Title = "Vague idea",
            Ready = false,
        });

        var status = board.StatusSummary();

        Assert.True(status.NeedsTick);
        Assert.Contains(status.Reasons, reason => reason.Contains("lack acceptance", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void DetailIncludesDirectChildren()
    {
        _ = FleetInitializer.Initialize(_root, TestClocks.Real(), new SystemGitProbe(), TestFiles.FileSystem);
        var board = TestBoards.Open(_root);
        var parent = board.AddTask(new AddTaskRequest { Title = "Parent task" });
        var first = board.AddTask(new AddTaskRequest { Title = "First child", ParentId = parent.Id });
        var second = board.AddTask(new AddTaskRequest { Title = "Second child", ParentId = parent.Id });

        var detail = board.GetTask(parent.Id);
        Assert.NotNull(detail.Children);
        Assert.Equal(2, detail.Children.Count);
        Assert.Contains(detail.Children, child => child.Id == first.Id && child.Title == "First child");
        Assert.Contains(detail.Children, child => child.Id == second.Id && child.Title == "Second child");
        Assert.Equal(parent.Id, board.GetTask(first.Id).ParentId);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup.
        }
    }
}
