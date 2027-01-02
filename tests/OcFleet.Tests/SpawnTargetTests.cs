using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using OcFleet.Core;
using OcFleet.Engine;
using TaskStatus = OcFleet.Core.TaskStatus;

namespace OcFleet.Tests;

/// <summary>
/// State-based unit tests for the spawn-target rules and real-git integration
/// tests for linked-checkout and task-branch detection. SpawnTarget only reads
/// through IGit and IFleetFileSystem, so rejections and accepted targets leave
/// the filesystem and board untouched.
/// </summary>
public sealed class SpawnTargetTests
{
    private const string Root = "/workspace";
    private const string Worktree = "/workspace/.fleet/worktrees/T-1";
    private const string Branch = "fleet/T-1";

    private static FleetTask Task(TaskStatus status = TaskStatus.Doing, string? worktree = Worktree, string? branch = Branch) =>
        new()
        {
            Id = "T-1",
            Title = "target task",
            Status = status,
            Priority = 50,
            Size = TaskSize.S,
            Risk = TaskRisk.Standard,
            ReviewCount = 0,
            VerifyRequired = false,
            Iteration = 0,
            Acceptance = "target",
            Touches = [],
            Worktree = worktree,
            Branch = branch,
            CreatedAt = "now",
            UpdatedAt = "now",
        };

    private static string WorktreeList(params (string Path, string Branch)[] entries)
    {
        var builder = new StringBuilder();
        foreach (var (path, branch) in entries)
        {
            builder.Append("worktree ").Append(path).Append('\n');
            builder.Append("HEAD 1111111111111111111111111111111111111111\n");
            if (branch.Length > 0)
            {
                builder.Append("branch refs/heads/").Append(branch).Append('\n');
            }
            else
            {
                builder.Append("detached\n");
            }

            builder.Append('\n');
        }

        return builder.ToString().TrimEnd();
    }

    private static (SpawnTarget Target, FakeGit Git, RecordingFileSystem Files) Subject(
        string? toplevel = Worktree,
        string? list = null,
        bool directoryExists = true)
    {
        var git = new FakeGit
        {
            Toplevel = toplevel,
            List = list ?? WorktreeList((Root, "main"), (Worktree, Branch)),
        };
        var files = new RecordingFileSystem(directoryExists);
        return (new SpawnTarget(git, files), git, files);
    }

    // Test kind: state-based unit. AAA: Arrange/one Resolve Act/Assert.
    [Fact]
    public void ResolveReturnsLinkedWorktreeForWorkerDoing()
    {
        // Arrange
        (SpawnTarget target, FakeGit git, RecordingFileSystem files) = Subject();

        // Act
        SpawnTargetResult result = target.Resolve(Root, Task(), "worker");

        // Assert
        Assert.Equal("T-1", result.Task);
        Assert.Equal("worker", result.Role);
        Assert.Equal(Worktree, result.Directory);
        Assert.Equal(Branch, result.Branch);
        Assert.Equal([Worktree, Root], git.Roots);
        Assert.Equal([Worktree], files.Directories);
        Assert.False(files.Mutated);
    }

    // Test kind: state-based unit. Each non-worker role is valid during doing or review.
    [Theory]
    [InlineData("reviewer", TaskStatus.Doing)]
    [InlineData("reviewer", TaskStatus.Review)]
    [InlineData("verifier", TaskStatus.Doing)]
    [InlineData("verifier", TaskStatus.Review)]
    [InlineData("architect", TaskStatus.Doing)]
    [InlineData("architect", TaskStatus.Review)]
    [InlineData("scout", TaskStatus.Doing)]
    [InlineData("scout", TaskStatus.Review)]
    public void ResolveAllowsEveryRoleInEligibleStatus(string role, TaskStatus status)
    {
        // Arrange
        (SpawnTarget target, _, _) = Subject();

        // Act
        SpawnTargetResult result = target.Resolve(Root, Task(status), role);

        // Assert
        Assert.Equal(role, result.Role);
        Assert.Equal(Worktree, result.Directory);
    }

    // Test kind: state-based unit.
    [Theory]
    [InlineData("")]
    [InlineData("orchestrator")]
    [InlineData("WORKER")]
    public void ResolveRejectsUnknownRole(string role)
    {
        // Arrange
        (SpawnTarget target, FakeGit git, RecordingFileSystem files) = Subject();

        // Act
        FleetException error = Assert.Throws<FleetException>(() => target.Resolve(Root, Task(), role));

        // Assert
        Assert.Equal("invalid_role", error.Code);
        Assert.Empty(git.Roots);
        Assert.Empty(files.Directories);
    }

    // Test kind: state-based unit.
    [Theory]
    [InlineData("worker", TaskStatus.Ready)]
    [InlineData("worker", TaskStatus.Review)]
    [InlineData("worker", TaskStatus.Done)]
    [InlineData("reviewer", TaskStatus.Ready)]
    [InlineData("reviewer", TaskStatus.Done)]
    public void ResolveRejectsIneligibleTaskStatus(string role, TaskStatus status)
    {
        // Arrange
        (SpawnTarget target, _, _) = Subject();

        // Act
        FleetException error = Assert.Throws<FleetException>(() => target.Resolve(Root, Task(status), role));

        // Assert
        Assert.Equal("target_status_rejected", error.Code);
    }

    // Test kind: state-based unit.
    [Theory]
    [InlineData(null, Branch)]
    [InlineData("", Branch)]
    [InlineData(Worktree, null)]
    [InlineData(Worktree, "")]
    public void ResolveRejectsMissingWorktreeOrBranch(string? worktree, string? branch)
    {
        // Arrange
        (SpawnTarget target, _, _) = Subject();

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => target.Resolve(Root, Task(worktree: worktree, branch: branch), "worker"));

        // Assert
        Assert.Equal("missing_worktree", error.Code);
    }

    // Test kind: state-based unit.
    [Fact]
    public void ResolveRejectsMissingWorktreeDirectory()
    {
        // Arrange
        (SpawnTarget target, FakeGit git, _) = Subject(directoryExists: false);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => target.Resolve(Root, Task(), "worker"));

        // Assert
        Assert.Equal("worktree_missing", error.Code);
        Assert.Empty(git.Roots);
    }

    // Test kind: state-based unit.
    [Fact]
    public void ResolveRejectsCandidateGitToplevelFailure()
    {
        // Arrange
        (SpawnTarget target, _, _) = Subject(toplevel: null);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => target.Resolve(Root, Task(), "worker"));

        // Assert
        Assert.Equal("worktree_not_registered", error.Code);
    }

    // Test kind: state-based unit. A successful git call with a blank toplevel is not a registered checkout.
    [Fact]
    public void ResolveRejectsBlankToplevel()
    {
        // Arrange
        (SpawnTarget target, _, _) = Subject(toplevel: "");

        // Act
        FleetException error = Assert.Throws<FleetException>(() => target.Resolve(Root, Task(), "worker"));

        // Assert
        Assert.Equal("worktree_not_registered", error.Code);
    }

    // Test kind: state-based unit. An empty worktree list cannot register a linked checkout.
    [Fact]
    public void ResolveRejectsEmptyWorktreeList()
    {
        // Arrange
        (SpawnTarget target, _, _) = Subject(list: "");

        // Act
        FleetException error = Assert.Throws<FleetException>(() => target.Resolve(Root, Task(), "worker"));

        // Assert
        Assert.Equal("worktree_not_linked", error.Code);
    }

    // Test kind: state-based unit.
    [Fact]
    public void ResolveRejectsWorktreeListFailure()
    {
        // Arrange
        var git = new FakeGit { Toplevel = Worktree, List = null };
        var target = new SpawnTarget(git, new RecordingFileSystem(true));

        // Act
        FleetException error = Assert.Throws<FleetException>(() => target.Resolve(Root, Task(), "worker"));

        // Assert
        Assert.Equal("worktree_list_failed", error.Code);
    }

    // Test kind: state-based unit. A symlinked path resolving to the main checkout is never accepted.
    [Fact]
    public void ResolveRejectsCandidateResolvingToMainCheckout()
    {
        // Arrange
        (SpawnTarget target, _, _) = Subject(toplevel: Root);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => target.Resolve(Root, Task(), "worker"));

        // Assert
        Assert.Equal("worktree_main", error.Code);
    }

    // Test kind: state-based unit.
    [Fact]
    public void ResolveRejectsCandidateEqualToWorkspaceRoot()
    {
        // Arrange
        (SpawnTarget target, _, _) = Subject(toplevel: Root);

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => target.Resolve(Root, Task(worktree: Root), "worker"));

        // Assert
        Assert.Equal("worktree_main", error.Code);
    }

    // Test kind: state-based unit.
    [Fact]
    public void ResolveRejectsUnregisteredLinkedWorktree()
    {
        // Arrange
        (SpawnTarget target, _, _) = Subject(
            list: WorktreeList((Root, "main"), ("/workspace/.fleet/worktrees/other", "fleet/other")));

        // Act
        FleetException error = Assert.Throws<FleetException>(() => target.Resolve(Root, Task(), "worker"));

        // Assert
        Assert.Equal("worktree_not_linked", error.Code);
    }

    // Test kind: state-based unit.
    [Fact]
    public void ResolveRejectsWorktreeOnWrongBranch()
    {
        // Arrange
        (SpawnTarget target, _, _) = Subject(
            list: WorktreeList((Root, "main"), (Worktree, "fleet/other")));

        // Act
        FleetException error = Assert.Throws<FleetException>(() => target.Resolve(Root, Task(), "worker"));

        // Assert
        Assert.Equal("branch_mismatch", error.Code);
    }

    // Test kind: state-based unit. A detached checkout has no branch line.
    [Fact]
    public void ResolveRejectsDetachedLinkedWorktree()
    {
        // Arrange
        (SpawnTarget target, _, _) = Subject(list: WorktreeList((Root, "main"), (Worktree, "")));

        // Act
        FleetException error = Assert.Throws<FleetException>(() => target.Resolve(Root, Task(), "worker"));

        // Assert
        Assert.Equal("branch_mismatch", error.Code);
    }

    // Test kind: real-git integration. Hermetic repository with explicit main branch,
    // disabled signing, a linked worktree, a wrong-branch checkout, and a symlink to main.
    [Fact]
    public void ResolveAcceptsRealGitLinkedCheckout()
    {
        // Arrange
        using var repo = new TempGitRepo();
        string linked = repo.AddWorktree("fleet/T-1");
        var target = new SpawnTarget(new SystemGitProbe(), TestFiles.FileSystem);

        // Act
        SpawnTargetResult result = target.Resolve(repo.RepoRoot, Task(worktree: linked), "worker");

        // Assert
        Assert.Equal(GitRunner.Out(linked, ["rev-parse", "--show-toplevel"])!.Trim(), result.Directory);
    }

    [Fact]
    public void ResolveRejectsRealSymlinkToMainCheckout()
    {
        // Arrange
        using var repo = new TempGitRepo();
        string symlink = Path.Combine(repo.RepoRoot, "main-link");
        File.CreateSymbolicLink(symlink, repo.RepoRoot);
        var target = new SpawnTarget(new SystemGitProbe(), TestFiles.FileSystem);
        try
        {
            // Act
            FleetException error = Assert.Throws<FleetException>(
                () => target.Resolve(repo.RepoRoot, Task(worktree: symlink), "worker"));

            // Assert
            Assert.Equal("worktree_main", error.Code);
        }
        finally
        {
            File.Delete(symlink);
        }
    }

    [Fact]
    public void ResolveRejectsRealCheckoutOnAnotherBranch()
    {
        // Arrange
        using var repo = new TempGitRepo();
        string wrong = repo.AddWorktree("other");
        var target = new SpawnTarget(new SystemGitProbe(), TestFiles.FileSystem);

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => target.Resolve(repo.RepoRoot, Task(worktree: wrong), "worker"));

        // Assert
        Assert.Equal("branch_mismatch", error.Code);
    }

    // Test kind: real external-boundary integration through the engine read
    // query dispatch over a real board and linked worktree. The query returns
    // the validated target and leaves the task row unchanged.
    [Fact]
    public void EngineQueryDispatchSpawnTargetReturnsValidatedTarget()
    {
        // Arrange
        using var repo = new TempGitRepo();
        _ = FleetInitializer.Initialize(
            repo.RepoRoot,
            TestClocks.Real(),
            new SystemGitProbe(),
            TestFiles.FileSystem,
            "main",
            4);
        var git = new SystemGitProbe();
        IProcessRunner runner = TestProcesses.Runner();
        var clock = new SystemClock();
        var factory = new FleetEngineFactory(
            new FleetRootPaths(TestFiles.FileSystem),
            new FleetGitRunner(git),
            new SystemEngineProcesses(runner),
            new SystemEngineEnvironment(),
            new FleetCapacityProbe(git, TestFiles.FileSystem, clock),
            new FleetConfigLoader(TestFiles.FileSystem),
            clock,
            runner,
            new SystemDeliveryProcess(runner, git),
            git,
            git,
            TestFiles.FileSystem);
        IEngine command = factory.Create(repo.RepoRoot);
        var added = (FleetTask)command.Dispatch(
            "add",
            Params(new { root = repo.RepoRoot, title = "dispatch target", acceptance = "target", ready = true }));
        var claimed = (FleetTask)command.Dispatch(
            "claim",
            Params(new { root = repo.RepoRoot, id = added.Id, owner = "fleet-worker", session = "ses_worker" }));
        IEngine query = factory.CreateQuery(repo.RepoRoot);

        // Act
        object result = query.Dispatch("spawn_target", Params(new { id = added.Id, role = "worker" }));

        // Assert
        JsonElement json = JsonSerializer.SerializeToElement(result, FleetJson.Options);
        Assert.Equal(added.Id, json.GetProperty("task").GetString());
        Assert.Equal("worker", json.GetProperty("role").GetString());
        Assert.Equal(
            GitRunner.Out(claimed.Worktree!, ["rev-parse", "--show-toplevel"])!.Trim(),
            json.GetProperty("directory").GetString());
        Assert.Equal($"fleet/{added.Id}", json.GetProperty("branch").GetString());
    }

    private static JsonElement Params(object value) => JsonSerializer.SerializeToElement(value, FleetJson.Options);

    private sealed class FakeGit : IGit
    {
        public string? Toplevel { get; init; }

        public string? List { get; init; }

        public List<string> Roots { get; } = [];

        public GitResult Run(string root, params string[] arguments)
        {
            Roots.Add(root);
            if (arguments.Length >= 2 && arguments[0] == "rev-parse" && arguments[1] == "--show-toplevel")
            {
                return Toplevel is null
                    ? new GitResult(128, string.Empty, "not a worktree")
                    : new GitResult(0, Toplevel, string.Empty);
            }

            if (arguments.Length >= 2 && arguments[0] == "worktree" && arguments[1] == "list")
            {
                return List is null
                    ? new GitResult(128, string.Empty, "git failed")
                    : new GitResult(0, List, string.Empty);
            }

            throw new InvalidOperationException($"unexpected git {string.Join(' ', arguments)}");
        }

        public string? Out(string root, IReadOnlyList<string> arguments, string? fallback = null) =>
            throw new InvalidOperationException("unused");

        public bool BranchExists(string root, string branch) => throw new InvalidOperationException("unused");

        public bool RefExists(string root, string reference) => throw new InvalidOperationException("unused");

        public string? CurrentBranch(string root) => throw new InvalidOperationException("unused");

        public bool IsInsideWorkTree(string root) => throw new InvalidOperationException("unused");

        public PathListing ListPaths(string root, int sampleLimit = 0, int timeoutMilliseconds = 60_000) =>
            throw new InvalidOperationException("unused");
    }

    private sealed class RecordingFileSystem(bool directoryExists) : IFleetFileSystem
    {
        public List<string> Directories { get; } = [];

        public bool Mutated { get; private set; }

        public bool FileExists(string path) => false;

        public bool DirectoryExists(string path)
        {
            Directories.Add(path);
            return directoryExists;
        }

        public string ReadAllText(string path) => throw new InvalidOperationException("unused");

        public string ReadAllText(string path, Encoding encoding) => throw new InvalidOperationException("unused");

        public long GetFileLength(string path) => throw new InvalidOperationException("unused");

        public void WriteAllText(string path, string contents) => Mutated = true;

        public void WriteAllText(string path, string contents, Encoding encoding) => Mutated = true;

        public void AppendAllText(string path, string contents, Encoding encoding) => Mutated = true;

        public byte[] ReadAllBytes(string path) => throw new InvalidOperationException("unused");

        public byte[] ReadAllBytesShared(string path) => throw new InvalidOperationException("unused");

        public void WriteAllBytes(string path, byte[] content) => Mutated = true;

        public void Move(string source, string destination) => Mutated = true;

        public void MoveWithoutOverwrite(string source, string destination) => Mutated = true;

        public void MoveDirectory(string source, string destination) => Mutated = true;

        public void DeleteFile(string path) => Mutated = true;

        public void DeleteDirectory(string path, bool recursive) => Mutated = true;

        public void CreateDirectory(string path) => Mutated = true;

        public string NewTemporaryPath(string prefix, string extension) => throw new InvalidOperationException("unused");

        public IReadOnlyList<string> GetFileSystemEntries(string path) => throw new InvalidOperationException("unused");

        public void CreatePrivateDirectory(string path) => Mutated = true;

        public Stream OpenExclusive(string path) => throw new InvalidOperationException("unused");

        public int ProcessId => 1;

        public string NewLine => "\n";

        public string HomeDirectory => "/home";
    }

    private sealed class TempGitRepo : IDisposable
    {
        public TempGitRepo()
        {
            RepoRoot = Path.Combine(Path.GetTempPath(), "oc-fleet-spawn-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(RepoRoot);
            GitRunner.Ensure(RepoRoot, "init", "-q", "--initial-branch=main");
            GitRunner.Ensure(RepoRoot, "config", "user.email", "test@example.com");
            GitRunner.Ensure(RepoRoot, "config", "user.name", "Test User");
            File.WriteAllText(Path.Combine(RepoRoot, "README.md"), "fixture\n");
            GitRunner.Ensure(RepoRoot, "add", "README.md");
            GitRunner.Ensure(RepoRoot, "-c", "commit.gpgsign=false", "commit", "-q", "-m", "init");
        }

        public string RepoRoot { get; }

        public string AddWorktree(string branch)
        {
            string path = Path.Combine(RepoRoot, ".fleet", "worktrees", branch.Replace('/', '-'));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            GitRunner.Ensure(RepoRoot, "worktree", "add", "-q", "-b", branch, path, "main");
            return path;
        }

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(RepoRoot))
            {
                Directory.Delete(RepoRoot, recursive: true);
            }
        }
    }
}
