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
        FleetBoard board = OpenBoard(temp.Root, git);

        // Act
        var hasRemote = board.HasRemote;

        // Assert
        Assert.True(hasRemote);
        (string Root, string[] Arguments) call = Assert.Single(git.OutCalls);
        Assert.Equal(temp.Root, call.Root);
        Assert.Equal(["remote", "get-url", "origin"], call.Arguments);
    }

    [Fact]
    public void ResolveBaseRefUsesTheInjectedGitPort()
    {
        // Arrange
        using var temp = new TempDirectory();
        var git = new FakeGit();
        git.ExistingRefs.Add("fleet/integration");
        FleetBoard board = OpenBoard(temp.Root, git);

        // Act
        var baseRef = board.ResolveBaseRef();

        // Assert
        Assert.Equal("fleet/integration", baseRef);
        Assert.Contains("fleet/integration", git.RefExistsCalls.Select(call => call.Reference));
        Assert.All(git.RefExistsCalls, call => Assert.Equal(temp.Root, call.Root));
    }

    [Fact]
    public void EnsureWorktreeRunsTheWorktreeAddThroughTheInjectedGitPort()
    {
        // Arrange
        using var temp = new TempDirectory();
        var git = new FakeGit();
        FleetBoard board = OpenBoard(temp.Root, git);
        var expectedPath = board.WorktreePath("T-1");

        // Act
        var path = board.EnsureWorktree("T-1");

        // Assert
        Assert.Equal(expectedPath, path);
        (string Root, string[] Arguments) call = Assert.Single(git.RunCalls);
        Assert.Equal(temp.Root, call.Root);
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
        var snapshot = CapacitySnapshot.Detect(temp.Root, git, TestFiles.FileSystem, TestClocks.Real(), host);

        // Assert
        Assert.Equal(42, snapshot.TrackedFiles);
        Assert.Contains(git.OutCalls, call => call.Arguments.SequenceEqual(["rev-parse", "HEAD"]));
        Assert.All(git.OutCalls, call => Assert.Equal(temp.Root, call.Root));
        (string Root, int SampleLimit, int TimeoutMilliseconds) listing = Assert.Single(git.ListPathsCalls);
        Assert.Equal(temp.Root, listing.Root);
    }

    [Fact]
    public void SqliteBoardSourceInjectsTheConfiguredGitPort()
    {
        // Arrange
        using var temp = new TempDirectory();
        new SqliteBoardStore(temp.Root, create: true).EnsureCreated();
        var git = new FakeGit { OutResult = "https://example.test/repo.git" };
        SqliteBoardSource source = TestBoards.Source(git);

        // Act
        FleetBoard board = source.Open(temp.Root);

        // Assert
        Assert.True(board.HasRemote);
        (string Root, string[] Arguments) call = Assert.Single(git.OutCalls);
        Assert.Equal(temp.Root, call.Root);
    }

    [Fact]
    public void CapacityProbeUsesTheComposedGitPort()
    {
        // Arrange
        using var temp = new TempDirectory();
        var git = new FakeGit { ListPathsResult = new PathListing(3, ["a.txt"]) };
        var probe = new OcFleet.Engine.FleetCapacityProbe(git, TestFiles.FileSystem, TestClocks.Real());

        // Act
        CapacityPlan plan = probe.Plan(temp.Root, FleetConfig.Load(temp.Root, TestFiles.FileSystem));

        // Assert
        Assert.Equal(3, plan.Snapshot.TrackedFiles);
        (string Root, int SampleLimit, int TimeoutMilliseconds) call = Assert.Single(git.ListPathsCalls);
        Assert.Equal(temp.Root, call.Root);
    }

    [Fact]
    public void DoctorProbeUsesTheComposedGitPort()
    {
        // Arrange
        using var temp = new TempDirectory();
        var git = new FakeGit { ListPathsResult = new PathListing(5, ["a.txt"]) };
        var probe = new OcFleet.Cli.SystemDoctorProbe(
            git, TestFiles.FileSystem, TestClocks.Real(), new FileShellPermissionSource(TestFiles.FileSystem));

        // Act
        CapacityPlan plan = probe.PlanCapacity(temp.Root, FleetConfig.Load(temp.Root, TestFiles.FileSystem));

        // Assert
        Assert.Equal(5, plan.Snapshot.TrackedFiles);
        (string Root, int SampleLimit, int TimeoutMilliseconds) call = Assert.Single(git.ListPathsCalls);
        Assert.Equal(temp.Root, call.Root);
    }

    [Fact]
    public void DoctorProbeReadsGlobalShellRulesThroughTheInjectedSource()
    {
        // Arrange
        var source = new RecordingShellSource();
        var probe = new OcFleet.Cli.SystemDoctorProbe(
            new FakeGit(), TestFiles.FileSystem, TestClocks.Real(), source);

        // Act
        ShellRulesRead global = probe.ReadGlobalRules("cfg");

        // Assert
        Assert.Same(source.Global, global);
        Assert.Equal("global:cfg", Assert.Single(source.Calls));
    }

    [Fact]
    public void DoctorProbeReadsWorkerShellRulesThroughTheInjectedSource()
    {
        // Arrange
        var source = new RecordingShellSource();
        var probe = new OcFleet.Cli.SystemDoctorProbe(
            new FakeGit(), TestFiles.FileSystem, TestClocks.Real(), source);

        // Act
        ShellRulesRead worker = probe.ReadWorkerRules("cfg");

        // Assert
        Assert.Same(source.Worker, worker);
        Assert.Equal("worker:cfg", Assert.Single(source.Calls));
    }

    private sealed class RecordingShellSource : IShellPermissionSource
    {
        public ShellRulesRead Global { get; } = new(true, [new ShellRule("g", "allow")], null);

        public ShellRulesRead Worker { get; } = new(true, [new ShellRule("w", "deny")], null);

        public List<string> Calls { get; } = [];

        public ShellRulesRead ReadGlobalRules(string configDirectory)
        {
            Calls.Add("global:" + configDirectory);
            return Global;
        }

        public ShellRulesRead ReadWorkerRules(string configDirectory)
        {
            Calls.Add("worker:" + configDirectory);
            return Worker;
        }
    }

    [Fact]
    public void DoctorProbeChecksTheWorkTreeThroughTheComposedGitPort()
    {
        // Arrange
        using var temp = new TempDirectory();
        var git = new FakeGit { IsInsideWorkTreeResult = true };
        var probe = new OcFleet.Cli.SystemDoctorProbe(
            git, TestFiles.FileSystem, TestClocks.Real(), new FileShellPermissionSource(TestFiles.FileSystem));

        // Act
        var isWorkTree = probe.IsGitWorkTree(temp.Root);

        // Assert
        Assert.True(isWorkTree);
        Assert.Equal([temp.Root], git.IsInsideWorkTreeCalls);
    }

    [Fact]
    public void SyncProviderFactoryUsesTheComposedGitPort()
    {
        // Arrange
        using var temp = new TempDirectory();
        var git = new FakeGit();
        var factory = new SyncProviderFactory(temp.Root, git, TestProcesses.Runner(), TestClocks.Real());
        ISyncRemoteWriter writer = factory.CreateWriter("gitlab");
        var config = new FleetSyncConfig { Provider = "gitlab" };

        // Act
        FleetException error = Assert.Throws<FleetException>(() => writer.Discover(config));

        // Assert
        Assert.Equal("sync_board_missing", error.Code);
        (string Root, string[] Arguments) call = Assert.Single(git.OutCalls);
        Assert.Equal(temp.Root, call.Root);
        Assert.Equal(["remote", "get-url", "origin"], call.Arguments);
    }

    [Fact]
    public void SyncProviderFactoryCreatesTheReaderWithTheComposedGitPort()
    {
        // Arrange
        using var temp = new TempDirectory();
        var git = new FakeGit();
        var factory = new SyncProviderFactory(temp.Root, git, TestProcesses.Runner(), TestClocks.Real());
        ISyncRemoteReader reader = factory.CreateReader("gitlab");
        var config = new FleetSyncConfig { Provider = "gitlab" };

        // Act
        FleetException error = Assert.Throws<FleetException>(() => reader.Discover(config));

        // Assert
        Assert.Equal("sync_board_missing", error.Code);
        (string Root, string[] Arguments) call = Assert.Single(git.OutCalls);
        Assert.Equal(temp.Root, call.Root);
        Assert.Equal(["remote", "get-url", "origin"], call.Arguments);
    }

    // ------------------------------------------------------------ contract

    [Fact]
    public void SystemGitProbeRunReportsARealGitExitCode()
    {
        // Arrange
        using var repo = new GitRepoFixture();
        var git = new SystemGitProbe();

        // Act
        GitResult result = git.Run(repo.Root, "rev-parse", "--is-inside-work-tree");

        // Assert
        Assert.Equal(0, result.ExitCode);
        Assert.Equal("true", result.StdOut.Trim());
    }

    [Fact]
    public void SystemGitProbeRunReportsANonzeroExitCodeForAMissingRef()
    {
        // Arrange
        using var repo = new GitRepoFixture();
        var git = new SystemGitProbe();

        // Act
        GitResult result = git.Run(repo.Root, "rev-parse", "--verify", "missing-ref");

        // Assert
        Assert.NotEqual(0, result.ExitCode);
        Assert.False(string.IsNullOrWhiteSpace(result.StdErr));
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
        PathListing listing = git.ListPaths(repo.Root, sampleLimit: 5);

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

        public bool IsInsideWorkTreeResult { get; init; } = true;

        public List<string> IsInsideWorkTreeCalls { get; } = [];

        public HashSet<string> ExistingBranches { get; } = [with(StringComparer.Ordinal)];

        public HashSet<string> ExistingRefs { get; } = [with(StringComparer.Ordinal)];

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

        public bool IsInsideWorkTree(string root)
        {
            IsInsideWorkTreeCalls.Add(root);
            return IsInsideWorkTreeResult;
        }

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
            Head = GitRunner.Out(Root, ["rev-parse", "HEAD"])
                   ?? throw new InvalidOperationException("git rev-parse HEAD returned no output");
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
