using OcFleet.Core;
using TaskStatus = OcFleet.Core.TaskStatus;

namespace OcFleet.Tests;

public sealed class IntegrationTests
{
    [Fact]
    public void ConflictBlocksTheTaskAndCreatesAReadyResolver()
    {
        using var repo = new TestRepo();
        var board = TestBoards.Open(repo.Root);
        var first = AddReady(board, "first");
        var second = AddReady(board, "second");

        var firstClaim = board.ClaimNext()!;
        Commit(repo.Root, firstClaim.Worktree!, "first");
        var firstHead = GitRunner.Out(firstClaim.Worktree!, ["rev-parse", "HEAD"]);
        _ = board.Submit(firstClaim.Id, "first", firstHead);
        _ = board.RecordReview(firstClaim.Id, "primary", ReviewVerdict.Approve);
        _ = board.Finish(firstClaim.Id);

        var secondClaim = board.ClaimTask(second.Id)!;
        Commit(repo.Root, secondClaim.Worktree!, "second");
        var secondHead = GitRunner.Out(secondClaim.Worktree!, ["rev-parse", "HEAD"]);
        _ = board.Submit(secondClaim.Id, "second", secondHead);
        _ = board.RecordReview(secondClaim.Id, "primary", ReviewVerdict.Approve);
        _ = board.Finish(secondClaim.Id);

        var firstResult = board.Integrate([first.Id], promote: false);
        Assert.Single(firstResult.Merged);
        var conflictResult = board.Integrate([second.Id], promote: false);
        var conflict = Assert.Single(conflictResult.Conflicts);
        Assert.Equal(second.Id, conflict.Id);
        Assert.NotNull(conflict.Resolver);
        Assert.Equal(TaskStatus.Blocked, board.GetTask(second.Id).Status);

        var resolver = board.GetTask(conflict.Resolver!);
        Assert.Equal(TaskStatus.Ready, resolver.Status);
        Assert.Equal(second.Id, resolver.ParentId);
        Assert.Contains("README.md", resolver.Touches);
    }

    [Fact]
    public void UnrelatedDirtyFilesDoNotBlockPromotion()
    {
        using var repo = new TestRepo();
        var board = TestBoards.Open(repo.Root);
        File.WriteAllText(Path.Combine(repo.Root, "notes.txt"), "base\n");
        GitRunner.Ensure(repo.Root, "add", "notes.txt");
        GitRunner.Ensure(repo.Root, "-c", "commit.gpgsign=false", "commit", "-q", "-m", "notes");
        File.WriteAllText(Path.Combine(repo.Root, "notes.txt"), "local\n");

        var task = AddReady(board, "promote");
        var claimed = board.ClaimNext()!;
        Commit(repo.Root, claimed.Worktree!, "candidate");
        var head = GitRunner.Out(claimed.Worktree!, ["rev-parse", "HEAD"]);
        _ = board.Submit(claimed.Id, "candidate", head);
        _ = board.RecordReview(claimed.Id, "primary", ReviewVerdict.Approve);
        _ = board.Finish(claimed.Id);

        var result = board.Integrate([task.Id], promote: true);

        Assert.NotNull(result.Promoted);
        Assert.True(result.Promoted!.Ok, result.Promoted.Reason);
        Assert.Equal(result.Promoted.Sha, GitRunner.Out(repo.Root, ["rev-parse", "HEAD"]));
        Assert.Equal("local\n", File.ReadAllText(Path.Combine(repo.Root, "notes.txt")));
    }

    [Fact]
    public void OverlappingDirtyFilesBlockPromotionWithoutDataLoss()
    {
        using var repo = new TestRepo();
        var board = TestBoards.Open(repo.Root);
        var task = AddReady(board, "overlap");
        var claimed = board.ClaimNext()!;
        Commit(repo.Root, claimed.Worktree!, "candidate");
        var head = GitRunner.Out(claimed.Worktree!, ["rev-parse", "HEAD"]);
        _ = board.Submit(claimed.Id, "candidate", head);
        _ = board.RecordReview(claimed.Id, "primary", ReviewVerdict.Approve);
        _ = board.Finish(claimed.Id);
        var before = GitRunner.Out(repo.Root, ["rev-parse", "HEAD"]);
        File.WriteAllText(Path.Combine(repo.Root, "README.md"), "local\n");

        var result = board.Integrate([task.Id], promote: true);

        Assert.NotNull(result.Promoted);
        Assert.False(result.Promoted!.Ok);
        Assert.Contains("local changes", result.Promoted.Reason ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(before, GitRunner.Out(repo.Root, ["rev-parse", "HEAD"]));
        Assert.Equal("local\n", File.ReadAllText(Path.Combine(repo.Root, "README.md")));
    }

    private static FleetTask AddReady(FleetBoard board, string name) =>
        board.AddTask(new AddTaskRequest
        {
            Title = name,
            Acceptance = "merged",
            Touches = ["README.md"],
            Ready = true,
        });

    private static void Commit(string root, string worktree, string text)
    {
        File.WriteAllText(Path.Combine(worktree, "README.md"), text + "\n");
        GitRunner.Ensure(worktree, "add", "README.md");
        GitRunner.Ensure(worktree, "-c", "commit.gpgsign=false", "commit", "-q", "-m", text);
    }

    private sealed class TestRepo : IDisposable
    {
        public TestRepo()
        {
            Root = Path.Combine(Path.GetTempPath(), "oc-fleet-integration-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            GitRunner.Ensure(Root, "init", "-q", "--initial-branch=main");
            GitRunner.Ensure(Root, "config", "user.email", "fleet@example.test");
            GitRunner.Ensure(Root, "config", "user.name", "Fleet Test");
            GitRunner.Ensure(Root, "config", "commit.gpgsign", "false");
            File.WriteAllText(Path.Combine(Root, "README.md"), "base\n");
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
