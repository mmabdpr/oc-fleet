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
    public void CanInitializeAndReportStatus()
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

        var status = board.StatusSummary();
        Assert.Equal(1, status.Counts.Ready);
        Assert.NotNull(status.Capacity);
        Assert.Equal("auto", status.Wip.Mode);
        Assert.False(status.Capacity.HardBlock);
    }

    // Boundary kind (R-0003): collaboration through injected git and filesystem
    // ports; the worktree provisioning decision and git arguments are pinned by
    // pure units and the real-git claim smoke stays in LifecycleCoverageTests.
    [Fact]
    public void ClaimNextProvisionsAWorktreeThroughInjectedPorts()
    {
        // Arrange
        _ = FleetInitializer.Initialize(
            _root,
            TestClocks.Real(),
            new SystemGitProbe(),
            TestFiles.FileSystem);
        var git = new SmokeGit();
        var files = new RecordingFileSystem();
        var processes = new SystemProcessRunner();
        var board = TestBoards.Open(
            _root,
            new FileSystemAttachmentStore(_root),
            git,
            new SystemDeliveryProcess(processes, git),
            processes,
            files);
        var task = board.AddTask(new AddTaskRequest
        {
            Title = "Claim through injected ports",
            Acceptance = "A worktree is provisioned",
            Touches = ["README.md"],
            Ready = true,
        });

        // Act
        var claimed = board.ClaimNext("worker", "session-smoke");

        // Assert
        Assert.NotNull(claimed);
        Assert.Equal(task.Id, claimed.Id);
        Assert.Equal(TaskStatus.Doing, claimed.Status);
        Assert.Equal("worker", claimed.Owner);
        Assert.Equal("session-smoke", claimed.OwnerSession);
        var worktree = board.WorktreePath(task.Id);
        Assert.Equal(worktree, claimed.Worktree);
        Assert.Equal(FleetBoard.BranchName(task.Id), claimed.Branch);
        var call = Assert.Single(git.RunCalls);
        Assert.Equal(
            ["worktree", "add", "-b", FleetBoard.BranchName(task.Id), worktree, "HEAD"],
            call.Arguments);
        Assert.Contains($"create-directory:{Path.GetDirectoryName(worktree)}", files.Calls);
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

    private sealed class SmokeGit : IGit
    {
        public List<(string Root, string[] Arguments)> RunCalls { get; } = [];

        public GitResult Run(string root, params string[] arguments)
        {
            RunCalls.Add((root, arguments));
            return new GitResult(0, string.Empty, string.Empty);
        }

        public string? Out(string root, IReadOnlyList<string> arguments, string? fallback = null) =>
            arguments.Count == 2
                && arguments[0] == "rev-parse"
                && arguments[1] == "HEAD"
                ? "abc123"
                : fallback;

        public bool BranchExists(string root, string branch) => false;

        public bool RefExists(string root, string reference) => false;

        public string? CurrentBranch(string root) => "main";

        public bool IsInsideWorkTree(string root) => true;

        public PathListing ListPaths(
            string root,
            int sampleLimit = 0,
            int timeoutMilliseconds = 60_000) =>
            new(1, ["README.md"]);
    }
}
