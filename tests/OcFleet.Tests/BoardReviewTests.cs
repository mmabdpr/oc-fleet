using OcFleet.Core;

namespace OcFleet.Tests;

public sealed class BoardReviewAndArchiveTests
{
    [Fact]
    public void BoardReviewIsDueWhenTheBoardHasWorkAndCanBeScheduled()
    {
        using var repo = new TestRepo();
        var reviews = new FleetBoardReviews(repo.Root, TestClocks.Real(), TestBoards.Source(new SystemGitProbe()), TestFiles.FileSystem);

        Assert.False(reviews.Status().Due);

        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask task = board.AddTask(new AddTaskRequest
        {
            Title = "work",
            Acceptance = "done",
            Size = TaskSize.Xs,
            Ready = true,
        });

        BoardReviewStatus initial = reviews.Status();
        Assert.True(initial.Due);
        Assert.Null(initial.LastReviewedAt);
        Assert.NotNull(initial.NextReviewAt);

        reviews.SetTask(task.Id);
        Assert.Equal(task.Id, reviews.Status().TaskId);

        BoardReviewStatus reviewed = reviews.MarkReviewed();
        Assert.False(reviewed.Due);
        Assert.NotNull(reviewed.LastReviewedAt);
        Assert.Null(reviewed.TaskId);
    }

    [Fact]
    public void CorruptBoardReviewFileFailsWithoutOverwriting()
    {
        using var repo = new TestRepo();
        var path = FleetRoot.BoardReviewsPath(repo.Root);
        File.WriteAllText(path, "{broken");

        FleetException error = Assert.Throws<FleetException>(() => new FleetBoardReviews(repo.Root, TestClocks.Real(), TestBoards.Source(new SystemGitProbe()), TestFiles.FileSystem).Status());
        Assert.Equal("invalid_board_reviews", error.Code);
        Assert.Equal("{broken", File.ReadAllText(path));
    }

    [Fact]
    public void CancelledTaskCanBeArchivedAndRestored()
    {
        using var repo = new TestRepo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask task = board.AddTask(new AddTaskRequest
        {
            Title = "obsolete",
            Acceptance = "not needed",
            Size = TaskSize.Xs,
            Ready = true,
        });
        _ = board.CancelTask(task.Id, "no longer needed");

        FleetTask archived = board.ArchiveTask(task.Id, "board cleanup");

        Assert.NotNull(archived.ArchivedAt);
        Assert.Empty(board.BoardTasks());
        Assert.Empty(board.ListTasks());
        Assert.Single(board.ListTasks(includeArchived: true));
        Assert.NotNull(board.ListTasks(includeArchived: true)[0].ArchivedAt);
        Assert.Equal(0, board.StatusSummary().Counts.Cancelled);

        FleetTask restored = board.RestoreTask(task.Id);
        Assert.Null(restored.ArchivedAt);
        Assert.Single(board.ListTasks());
        Assert.Equal(1, board.StatusSummary().Counts.Cancelled);
    }

    [Fact]
    public void ActiveTasksCannotBeArchived()
    {
        using var repo = new TestRepo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask task = board.AddTask(new AddTaskRequest
        {
            Title = "active",
            Acceptance = "still active",
            Size = TaskSize.Xs,
            Ready = true,
        });

        FleetException error = Assert.Throws<FleetException>(() => board.ArchiveTask(task.Id, "not terminal"));
        Assert.Equal("invalid_archive", error.Code);
    }

    private sealed class TestRepo : IDisposable
    {
        public TestRepo()
        {
            Root = Path.Combine(Path.GetTempPath(), "oc-fleet-board-review-" + Guid.NewGuid().ToString("N"));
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
