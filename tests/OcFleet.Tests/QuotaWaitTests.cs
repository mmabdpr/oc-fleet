using OcFleet.Core;
using TaskStatus = OcFleet.Core.TaskStatus;

namespace OcFleet.Tests;

/// <summary>
/// Collaboration tests for the waiting-for-quota marker over a real board
/// store: the marker is a state-based projection of the activity log, so each
/// test drives the public board commands and asserts the read models.
/// </summary>
public sealed class QuotaWaitTests
{
    [Fact]
    public void WaitForQuotaKeepsTheLaneAndRetryBudget()
    {
        // Arrange
        using var repo = new WaitRepo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask task = AddReady(board, "wait");

        // Act
        FleetTask waiting = board.WaitForQuota(task.Id, "reviewer", "ready", "all models exhausted");

        // Assert
        Assert.Equal(TaskStatus.Ready, waiting.Status);
        Assert.Equal(task.Attempts, waiting.Attempts);
        Assert.Equal(new QuotaWait("reviewer", "ready", waiting.QuotaWait!.Since, "all models exhausted"), waiting.QuotaWait);
    }

    [Fact]
    public void WaitForQuotaRepeatingTheSameWaitRecordsNoSecondEvent()
    {
        // Arrange
        using var repo = new WaitRepo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask task = AddReady(board, "repeat");
        _ = board.WaitForQuota(task.Id, "reviewer", "ready", "first");

        // Act
        _ = board.WaitForQuota(task.Id, "reviewer", "ready", "again");

        // Assert
        IReadOnlyList<TaskEventRecord> events = board.GetTask(task.Id, includeReviews: true).Events!;
        Assert.Single(events, item => item.Kind == "quota_wait");
    }

    [Fact]
    public void WaitForQuotaADifferentRoleReplacesTheMarker()
    {
        // Arrange
        using var repo = new WaitRepo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask task = AddReady(board, "role change");
        _ = board.WaitForQuota(task.Id, "reviewer", "ready", "first");

        // Act
        FleetTask changed = board.WaitForQuota(task.Id, "architect", "ready", "second");

        // Assert
        Assert.Equal("architect", changed.QuotaWait!.Role);
    }

    [Theory]
    [InlineData("", "ready", "invalid_quota_wait")]
    [InlineData("reviewer", "doing", "invalid_quota_wait")]
    [InlineData("reviewer", "review", "stale_stage")]
    public void WaitForQuotaRejectsInvalidAndStaleRequests(string role, string stage, string code)
    {
        // Arrange
        using var repo = new WaitRepo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask task = AddReady(board, "reject");

        // Act
        FleetException error = Assert.Throws<FleetException>(() => board.WaitForQuota(task.Id, role, stage, "why"));

        // Assert
        Assert.Equal(code, error.Code);
        Assert.Null(board.GetTask(task.Id).QuotaWait);
    }

    [Fact]
    public void WaitForQuotaUnknownTaskFails()
    {
        // Arrange
        using var repo = new WaitRepo();
        FleetBoard board = TestBoards.Open(repo.Root);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => board.WaitForQuota("T-9999", "reviewer", "ready", "why"));

        // Assert
        Assert.Equal("unknown_task", error.Code);
    }

    [Fact]
    public void ClaimNextSkipsAWaitingTaskUntilItResumes()
    {
        // Arrange
        using var repo = new WaitRepo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask task = AddReady(board, "dispatch");
        _ = board.WaitForQuota(task.Id, "architect", "ready", "exhausted");

        // Act
        FleetTask? whileWaiting = board.ClaimNext("worker", "session-1");
        _ = board.ResumeFromQuota(task.Id);
        FleetTask? afterResume = board.ClaimNext("worker", "session-1");

        // Assert
        Assert.Null(whileWaiting);
        Assert.Equal(task.Id, afterResume!.Id);
    }

    [Fact]
    public void ClaimNextSkipsATaskWhoseDependencyIsNotDone()
    {
        // Arrange
        using var repo = new WaitRepo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask dependency = AddReady(board, "dependency");
        FleetTask dependent = AddReady(board, "dependent");
        _ = board.WaitForQuota(dependency.Id, "architect", "ready", "exhausted");
        _ = board.AddDependency(dependent.Id, dependency.Id);

        // Act
        FleetTask? claimed = board.ClaimNext("worker", "session-1");

        // Assert
        Assert.Null(claimed);
    }

    [Fact]
    public void ResumeFromQuotaClearsOnceAndIsIdempotent()
    {
        // Arrange
        using var repo = new WaitRepo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask task = AddReady(board, "resume");
        _ = board.WaitForQuota(task.Id, "reviewer", "ready", "exhausted");

        // Act
        _ = board.ResumeFromQuota(task.Id);
        FleetTask again = board.ResumeFromQuota(task.Id);

        // Assert
        Assert.Null(again.QuotaWait);
        IReadOnlyList<TaskEventRecord> events = board.GetTask(task.Id, includeReviews: true).Events!;
        Assert.Single(events, item => item.Kind == "quota_resumed");
    }

    [Fact]
    public void ResumeFromQuotaUnknownTaskFails()
    {
        // Arrange
        using var repo = new WaitRepo();
        FleetBoard board = TestBoards.Open(repo.Root);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => board.ResumeFromQuota("T-9999"));

        // Assert
        Assert.Equal("unknown_task", error.Code);
    }

    [Fact]
    public void MarkerIsIgnoredOnceTheTaskLeavesTheWaitingLane()
    {
        // Arrange
        using var repo = new WaitRepo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask task = AddReady(board, "moved");
        _ = board.WaitForQuota(task.Id, "reviewer", "ready", "exhausted");

        // Act
        SetStatus(repo.Root, task.Id, TaskStatus.Review);

        // Assert
        Assert.Null(board.GetTask(task.Id).QuotaWait);
        Assert.Empty(board.QuotaWaiting());
    }

    [Fact]
    public void QuotaWaitingListsWaitingTasksOldestFirstWithTheirMarker()
    {
        // Arrange
        using var repo = new WaitRepo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask first = AddReady(board, "first");
        FleetTask second = AddReady(board, "second");
        _ = board.WaitForQuota(first.Id, "architect", "ready", "none left");
        _ = board.WaitForQuota(second.Id, "reviewer", "ready", "exhausted");

        // Act
        IReadOnlyList<QuotaWaitingTask> waiting = board.QuotaWaiting();

        // Assert
        Assert.Equal([first.Id, second.Id], waiting.Select(item => item.Id).ToArray());
        Assert.Equal(("first", "ready", "architect", "none left"), (waiting[0].Title, waiting[0].Stage, waiting[0].Role, waiting[0].Reason));
    }

    // Test kind: collaboration test. The engine adapters forward the quota wait
    // commands and the waiting read model to the real board unchanged.
    [Fact]
    public void EngineAdaptersForwardQuotaWaitCommandsAndReads()
    {
        // Arrange
        using var repo = new WaitRepo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask task = AddReady(board, "adapter");
        var commands = new OcFleet.Engine.FleetBoardTaskCommandAdapter(board);
        var reads = new OcFleet.Engine.FleetBoardDetailReadAdapter(board);
        _ = commands.WaitForQuota(task.Id, "reviewer", "ready", "exhausted", "opencode");
        var whileWaiting = reads.ReadQuotaWaiting().Select(item => item.Id).ToArray();

        // Act
        FleetTask resumed = commands.ResumeFromQuota(task.Id, "opencode");

        // Assert
        Assert.Equal([task.Id], whileWaiting);
        Assert.Null(resumed.QuotaWait);
    }

    [Fact]
    public void MarkerDoesNotReappearWhenTheTaskReentersTheSameLane()
    {
        // Arrange
        using var repo = new WaitRepo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask task = AddReady(board, "reentered");
        _ = board.WaitForQuota(task.Id, "reviewer", "ready", "exhausted");
        _ = board.BlockTask(task.Id, "needs a fix");

        // Act
        FleetTask reentered = board.Unblock(task.Id);

        // Assert
        Assert.Equal(TaskStatus.Ready, reentered.Status);
        Assert.Null(reentered.QuotaWait);
        Assert.Empty(board.QuotaWaiting());
    }

    [Fact]
    public void MarkerShowsInStatusBoardListAndSurvivesReopen()
    {
        // Arrange
        using var repo = new WaitRepo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask ready = AddReady(board, "ready wait");
        FleetTask review = AddReady(board, "review wait");
        SetStatus(repo.Root, review.Id, TaskStatus.Review);
        _ = board.WaitForQuota(ready.Id, "architect", "ready", "exhausted");
        _ = board.WaitForQuota(review.Id, "reviewer", "review", "exhausted");

        // Act
        FleetBoard reopened = TestBoards.Open(repo.Root);
        BoardStatus status = reopened.StatusSummary();
        IReadOnlyList<BoardTask> cards = reopened.BoardTasks();
        IReadOnlyList<FleetTask> listed = reopened.ListTasks();

        // Assert
        Assert.Equal([ready.Id, review.Id], status.QuotaWaiting.Select(item => item.Id).Order().ToArray());
        Assert.Equal("review", status.QuotaWaiting.Single(item => item.Id == review.Id).Stage);
        Assert.All(cards, card => Assert.NotNull(card.QuotaWait));
        Assert.All(listed, item => Assert.NotNull(item.QuotaWait));
        Assert.DoesNotContain(status.Ready, item => item.Claimable);
        Assert.Equal(TaskStatus.Review, cards.Single(card => card.Id == review.Id).Status);
    }

    private static FleetTask AddReady(FleetBoard board, string title) =>
        board.AddTask(new AddTaskRequest
        {
            Title = title,
            Acceptance = "done",
            Size = TaskSize.Xs,
            Ready = true,
        });

    private static void SetStatus(string root, string id, TaskStatus status)
    {
        using FleetDbContext database = new FleetDbContextFactory(root).Create();
        database.Tasks.Single(task => task.Id == id).Status = status;
        database.SaveChanges();
    }

    private sealed class WaitRepo : IDisposable
    {
        public WaitRepo()
        {
            Root = Path.Combine(Path.GetTempPath(), "oc-fleet-quota-wait-" + Guid.NewGuid().ToString("N"));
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
