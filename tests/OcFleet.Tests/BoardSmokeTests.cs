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
