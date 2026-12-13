using OcFleet.Core;

namespace OcFleet.Tests;

/// <summary>
/// Collaboration tests prove the board, capacity, and board-source graphs use
/// the injected git port. Contract tests pin the semantic behavior of the real
/// adapter against a temporary repository at the git boundary.
/// </summary>
public sealed class GitPortTests
{
    // ------------------------------------------------------- collaboration

    [Fact]
    public void HasRemoteReadsTheInjectedGitPort()
    {
        // Arrange
        using var temp = new TempDirectory();
        var git = new FakeGit { OutResult = "https://example.test/repo.git" };
        var board = OpenBoard(temp.Root, git);

        // Act
        var hasRemote = board.HasRemote;

        // Assert
        Assert.True(hasRemote);
        var call = Assert.Single(git.OutCalls);
        Assert.Equal(["remote", "get-url", "origin"], call.Arguments);
    }

    [Fact]
    public void ResolveBaseRefUsesTheInjectedGitPort()
    {
        // Arrange
        using var temp = new TempDirectory();
        var git = new FakeGit();
        git.ExistingRefs.Add("fleet/integration");
        var board = OpenBoard(temp.Root, git);

        // Act
        var baseRef = board.ResolveBaseRef();

        // Assert
        Assert.Equal("fleet/integration", baseRef);
        Assert.Contains("fleet/integration", git.RefExistsCalls.Select(call => call.Reference));
    }

    [Fact]
    public void EnsureWorktreeRunsTheWorktreeAddThroughTheInjectedGitPort()
    {
        // Arrange
        using var temp = new TempDirectory();
        var git = new FakeGit();
        var board = OpenBoard(temp.Root, git);
        var expectedPath = board.WorktreePath("T-1");

        // Act
        var path = board.EnsureWorktree("T-1");

        // Assert
        Assert.Equal(expectedPath, path);
        var call = Assert.Single(git.RunCalls);
        Assert.Equal(
            ["worktree", "add", "-b", "fleet/T-1", expectedPath, "HEAD"],
            call.Arguments);
    }

    [Fact]
    public void CapacityDetectUsesTheInjectedGitPortForTrackedFiles()
    {
        // Arrange
        using var temp = new TempDirectory();
        var git = new FakeGit
        {
            OutResult = "abc123",
            ListPathsResult = new PathListing(42, ["README.md"]),
        };
        var host = new FakeCapacityHost();

        // Act
        var snapshot = CapacitySnapshot.Detect(temp.Root, git, host);

        // Assert
        Assert.Equal(42, snapshot.TrackedFiles);
        Assert.Contains(git.OutCalls, call => call.Arguments.SequenceEqual(["rev-parse", "HEAD"]));
        Assert.Single(git.ListPathsCalls);
    }

    [Fact]
    public void SqliteBoardSourceInjectsTheConfiguredGitPort()
    {
        // Arrange
        using var temp = new TempDirectory();
        new SqliteBoardStore(temp.Root, create: true).EnsureCreated();
        var git = new FakeGit { OutResult = "https://example.test/repo.git" };
        var source = new SqliteBoardSource(git);

        // Act
        var board = source.Open(temp.Root);

        // Assert
        Assert.True(board.HasRemote);
        Assert.Single(git.OutCalls);
    }

    // ------------------------------------------------------------ contract

    [Fact]
    public void SystemGitProbeRunReportsARealGitExitCode()
    {
        // Arrange
        using var repo = new GitRepoFixture();
        var git = new SystemGitProbe();

        // Act
        var result = git.Run(repo.Root, "rev-parse", "--is-inside-work-tree");

        // Assert
        Assert.Equal(0, result.ExitCode);
        Assert.Equal("true", result.StdOut.Trim());
    }

    [Fact]
    public void SystemGitProbeOutReturnsCommandOutput()
    {
        // Arrange
        using var repo = new GitRepoFixture();
        var git = new SystemGitProbe();

        // Act
        var head = git.Out(repo.Root, ["rev-parse", "HEAD"]);

        // Assert
        Assert.Equal(repo.Head, head);
    }

    [Fact]
    public void SystemGitProbeOutFallsBackWhenGitFails()
    {
        // Arrange
        using var repo = new GitRepoFixture();
        var git = new SystemGitProbe();

        // Act
        var result = git.Out(repo.Root, ["rev-parse", "missing-ref"], "fallback");

        // Assert
        Assert.Equal("fallback", result);
    }

    [Fact]
    public void SystemGitProbeRecognizesAnExistingBranch()
    {
        // Arrange
        using var repo = new GitRepoFixture();
        var git = new SystemGitProbe();

        // Act
        var exists = git.BranchExists(repo.Root, "main");

        // Assert
        Assert.True(exists);
    }

    [Fact]
    public void SystemGitProbeRejectsAMissingBranch()
    {
        // Arrange
        using var repo = new GitRepoFixture();
        var git = new SystemGitProbe();

        // Act
        var exists = git.BranchExists(repo.Root, "missing");

        // Assert
        Assert.False(exists);
    }

    [Fact]
    public void SystemGitProbeRecognizesAnExistingRef()
    {
        // Arrange
        using var repo = new GitRepoFixture();
        var git = new SystemGitProbe();

        // Act
        var exists = git.RefExists(repo.Root, "main");

        // Assert
        Assert.True(exists);
    }

    [Fact]
    public void SystemGitProbeRejectsAMissingRef()
    {
        // Arrange
        using var repo = new GitRepoFixture();
        var git = new SystemGitProbe();

        // Act
        var exists = git.RefExists(repo.Root, "missing");

        // Assert
        Assert.False(exists);
    }

    [Fact]
    public void SystemGitProbeReportsTheCurrentBranch()
    {
        // Arrange
        using var repo = new GitRepoFixture();
        var git = new SystemGitProbe();

        // Act
        var branch = git.CurrentBranch(repo.Root);

        // Assert
        Assert.Equal("main", branch);
    }

    [Fact]
    public void SystemGitProbeListsTrackedPathsWithASample()
    {
        // Arrange
        using var repo = new GitRepoFixture();
        var git = new SystemGitProbe();

        // Act
        var listing = git.ListPaths(repo.Root, sampleLimit: 5);

        // Assert
        Assert.Equal(1, listing.Count);
        Assert.Contains("README.md", listing.Sample);
    }

    [Fact]
    public void SystemGitProbeDetectsAWorkTree()
    {
        // Arrange
        using var repo = new GitRepoFixture();
        var git = new SystemGitProbe();

        // Act
        var inside = git.IsInsideWorkTree(repo.Root);

        // Assert
        Assert.True(inside);
    }

    // ------------------------------------------------------------- helpers

    private static FleetBoard OpenBoard(string root, IGit git)
    {
        new SqliteBoardStore(root, create: true).EnsureCreated();
        return TestBoards.Open(root, git);
    }

    private sealed class FakeGit : IGit
    {
        public string? OutResult { get; init; }

        public PathListing ListPathsResult { get; init; }

        public HashSet<string> ExistingBranches { get; } = new(StringComparer.Ordinal);

        public HashSet<string> ExistingRefs { get; } = new(StringComparer.Ordinal);

        public List<(string Root, string[] Arguments)> RunCalls { get; } = [];

        public List<(string Root, string[] Arguments)> OutCalls { get; } = [];

        public List<(string Root, string Branch)> BranchExistsCalls { get; } = [];

        public List<(string Root, string Reference)> RefExistsCalls { get; } = [];

        public List<(string Root, int SampleLimit, int TimeoutMilliseconds)> ListPathsCalls { get; } = [];

        public GitResult Run(string root, params string[] arguments)
        {
            RunCalls.Add((root, arguments));
            return new GitResult(0, string.Empty, string.Empty);
        }

        public string? Out(string root, IReadOnlyList<string> arguments, string? fallback = null)
        {
            OutCalls.Add((root, [.. arguments]));
            return OutResult;
        }

        public bool BranchExists(string root, string branch)
        {
            BranchExistsCalls.Add((root, branch));
            return ExistingBranches.Contains(branch);
        }

        public bool RefExists(string root, string reference)
        {
            RefExistsCalls.Add((root, reference));
            return ExistingRefs.Contains(reference);
        }

        public string? CurrentBranch(string root) => "main";

        public PathListing ListPaths(string root, int sampleLimit = 0, int timeoutMilliseconds = 60_000)
        {
            ListPathsCalls.Add((root, sampleLimit, timeoutMilliseconds));
            return ListPathsResult;
        }
    }

    private sealed class FakeCapacityHost : ICapacityHost
    {
        public long TotalAvailableMemoryBytes => 8L << 30;

        public bool IsWindows => false;

        public IReadOnlyList<ICapacityDrive> GetDrives() => [];
    }

    private sealed class TempDirectory : IDisposable
    {
        public TempDirectory()
        {
            Root = Path.Combine(Path.GetTempPath(), "oc-fleet-git-port-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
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
                // Best effort cleanup.
            }
            catch (UnauthorizedAccessException)
            {
                // Best effort cleanup.
            }
        }
    }

    private sealed class GitRepoFixture : IDisposable
    {
        public GitRepoFixture()
        {
            Root = Path.Combine(Path.GetTempPath(), "oc-fleet-git-contract-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            GitRunner.Ensure(Root, "init", "-q", "--initial-branch=main");
            GitRunner.Ensure(Root, "config", "user.email", "fleet@example.test");
            GitRunner.Ensure(Root, "config", "user.name", "Fleet Test");
            GitRunner.Ensure(Root, "config", "commit.gpgsign", "false");
            File.WriteAllText(Path.Combine(Root, "README.md"), "git port\n");
            GitRunner.Ensure(Root, "add", "README.md");
            GitRunner.Ensure(Root, "-c", "commit.gpgsign=false", "commit", "-q", "-m", "initial");
            Head = GitRunner.Out(Root, ["rev-parse", "HEAD"])!;
        }

        public string Root { get; }

        public string Head { get; }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Root, recursive: true);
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
