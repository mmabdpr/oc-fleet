using OcFleet.Core;
using TaskStatus = OcFleet.Core.TaskStatus;

namespace OcFleet.Tests;

/// <summary>
/// State-based unit tests for the pure required-claims decision.
/// </summary>
public sealed class RequiredClaimsRuleTests
{
    [Theory]
    [InlineData(2, false, 4, 0, 2)]
    [InlineData(5, false, 4, 1, 3)]
    [InlineData(3, false, 4, 4, 0)]
    [InlineData(3, false, 4, 6, 0)]
    [InlineData(0, false, 4, 0, 0)]
    [InlineData(3, true, 4, 0, 0)]
    public void RequiredClaimsIsTheSmallerOfClaimableAndFreeSlots(
        int claimable,
        bool hardBlock,
        int maxTasks,
        int doing,
        int expected)
    {
        // Arrange
        var capacity = new CapacityPlan
        {
            Mode = "auto",
            MaxTasks = maxTasks,
            MaxLoad = maxTasks,
            Load = doing,
            HardBlock = hardBlock,
            Reason = "test",
            Snapshot = new CapacitySnapshot
            {
                ProcessorCount = 4,
                MemoryBytes = 8L << 30,
                FreeDiskBytes = 16L << 30,
                TrackedFiles = 1,
            },
        };

        // Act
        var required = ClaimRules.RequiredClaims(claimable, capacity, doing);

        // Assert
        Assert.Equal(expected, required);
    }
}

/// <summary>
/// Collaboration tests: the board status projects the claimable ready tasks and
/// the required claim count from the same claimable definition the claim path
/// uses, over a real board store.
/// </summary>
public sealed class ClaimableReadyStatusTests
{
    [Fact]
    public void EmptyTouchesReadyTaskWithNothingInFlightIsClaimable()
    {
        // Arrange
        using var repo = new Repo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask task = Add(board, "no touches yet", priority: 50);

        // Act
        BoardStatus status = board.StatusSummary();

        // Assert
        Assert.Equal([task.Id], status.ClaimableReady);
        Assert.Equal(1, status.RequiredClaims);
        Assert.True(status.Ready.Single().Claimable);
    }

    [Fact]
    public void ClaimableReadyFollowsPriorityOrderAndExcludesUnclaimableTasks()
    {
        // Arrange
        using var repo = new Repo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask later = Add(board, "later", priority: 30, touches: ["src/b.cs"]);
        FleetTask first = Add(board, "first", priority: 10, touches: ["src/a.cs"]);
        FleetTask blocker = board.AddTask(new AddTaskRequest { Title = "open dependency", Acceptance = string.Empty });
        _ = Add(board, "blocked by dependency", priority: 20, dependsOn: [blocker.Id]);

        // Act
        BoardStatus status = board.StatusSummary();

        // Assert
        Assert.Equal([later.Id, first.Id], status.ClaimableReady);
    }

    [Fact]
    public void ClaimableReadyExcludesTasksWaitingForQuota()
    {
        // Arrange
        using var repo = new Repo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask waiting = Add(board, "waiting", priority: 10);
        FleetTask other = Add(board, "other", priority: 20);
        _ = board.WaitForQuota(waiting.Id, "reviewer", "ready", "exhausted");

        // Act
        BoardStatus status = board.StatusSummary();

        // Assert
        Assert.Equal([other.Id], status.ClaimableReady);
    }

    [Fact]
    public void RequiredClaimsIsBoundedByFreeSlots()
    {
        // Arrange
        using var repo = new Repo();
        var config = FleetConfig.Load(repo.Root, TestFiles.FileSystem);
        config.Wip.Doing = 2;
        config.Save(repo.Root, TestFiles.FileSystem);
        FleetBoard board = TestBoards.Open(repo.Root);
        _ = Add(board, "one", priority: 10, touches: ["src/one.cs"]);
        _ = Add(board, "two", priority: 20, touches: ["src/two.cs"]);
        _ = Add(board, "three", priority: 30, touches: ["src/three.cs"]);

        // Act
        BoardStatus status = board.StatusSummary();

        // Assert
        Assert.Equal(3, status.ClaimableReady.Count);
        Assert.Equal(2, status.RequiredClaims);
    }

    [Fact]
    public void ComputingTheClaimContractWritesNothing()
    {
        // Arrange
        using var repo = new Repo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask task = Add(board, "read only", priority: 10);
        var before = System.Text.Json.JsonSerializer.Serialize(board.GetTask(task.Id), FleetJson.Options);

        // Act
        _ = board.StatusSummary();

        // Assert
        Assert.Equal(before, System.Text.Json.JsonSerializer.Serialize(board.GetTask(task.Id), FleetJson.Options));
        Assert.Equal(TaskStatus.Ready, board.GetTask(task.Id).Status);
    }

    private sealed class Repo : IDisposable
    {
        public Repo()
        {
            Root = Path.Combine(Path.GetTempPath(), "oc-fleet-claimable-" + Guid.NewGuid().ToString("N"));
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
                // A leftover temporary repository is harmless.
            }
        }
    }

    private static FleetTask Add(
        FleetBoard board,
        string title,
        int priority,
        IReadOnlyList<string>? touches = null,
        IReadOnlyList<string>? dependsOn = null) =>
        board.AddTask(new AddTaskRequest
        {
            Title = title,
            Acceptance = "done",
            Ready = true,
            Priority = priority,
            Touches = touches,
            DependsOn = dependsOn,
        });
}
