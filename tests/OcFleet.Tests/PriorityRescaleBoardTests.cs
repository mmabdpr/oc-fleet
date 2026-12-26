using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using OcFleet.Core;
using TaskStatus = OcFleet.Core.TaskStatus;

namespace OcFleet.Tests;

/// <summary>
/// Collaboration tests for priority rescaling and highest-numeric-first ordering
/// over the real board store and lifecycle write paths. The read-only database
/// hash check must not run while other suites clear every SQLite connection pool.
/// </summary>
[Collection(BoardConnectionPoolSuite.Name)]
public sealed class PriorityRescaleBoardTests
{
    [Fact]
    public void AddingASecondMaxPriorityTaskShiftsTheEarlierTaskDown()
    {
        // Arrange
        using var repo = new Repo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask first = Add(board, "first max", priority: 100);

        // Act
        FleetTask second = Add(board, "second max", priority: 100);

        // Assert
        Assert.Equal(100, second.Priority);
        Assert.Equal(99, board.GetTask(first.Id).Priority);
    }

    [Fact]
    public void AddingAHighPriorityTaskLeavesLowerTasksUnchangedWhenTargetSlotIsFree()
    {
        // Arrange
        using var repo = new Repo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask low = Add(board, "low", priority: 40);
        FleetTask high = Add(board, "high", priority: 60);
        FleetTask middle = Add(board, "middle", priority: 50);

        // Act
        FleetTask urgent = Add(board, "urgent", priority: 90);

        // Assert
        Assert.Equal(90, urgent.Priority);
        Assert.Equal(60, board.GetTask(high.Id).Priority);
        Assert.Equal(50, board.GetTask(middle.Id).Priority);
        Assert.Equal(40, board.GetTask(low.Id).Priority);
        Assert.Equal(
            [urgent.Id, high.Id, middle.Id, low.Id],
            board.BoardTasks().Select(task => task.Id));
    }

    [Fact]
    public void AddingAHighPriorityTaskShiftsCollidingBlockAndStopsAtGap()
    {
        // Arrange
        using var repo = new Repo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask atTarget = Add(board, "at target", priority: 90);
        FleetTask downOne = Add(board, "down one", priority: 89);
        FleetTask downTwo = Add(board, "down two", priority: 88);
        FleetTask belowGap = Add(board, "below gap", priority: 85);
        FleetTask farBelow = Add(board, "far below", priority: 60);

        // Act
        FleetTask urgent = Add(board, "urgent", priority: 90);

        // Assert
        Assert.Equal(90, urgent.Priority);
        Assert.Equal(89, board.GetTask(atTarget.Id).Priority);
        Assert.Equal(88, board.GetTask(downOne.Id).Priority);
        Assert.Equal(87, board.GetTask(downTwo.Id).Priority);
        Assert.Equal(85, board.GetTask(belowGap.Id).Priority);
        Assert.Equal(60, board.GetTask(farBelow.Id).Priority);
        Assert.Equal(
            [urgent.Id, atTarget.Id, downOne.Id, downTwo.Id, belowGap.Id, farBelow.Id],
            board.BoardTasks().Select(task => task.Id));
    }

    [Fact]
    public void AddingAHighPriorityTaskDoesNotCollapseDistinctLowPriorities()
    {
        // Arrange
        using var repo = new Repo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask olderZero = Add(board, "older zero", priority: 0);
        FleetTask newerOne = Add(board, "newer one", priority: 1);

        // Act
        FleetTask urgent = Add(board, "urgent", priority: 80);

        // Assert
        Assert.Equal(80, urgent.Priority);
        Assert.Equal(1, board.GetTask(newerOne.Id).Priority);
        Assert.Equal(0, board.GetTask(olderZero.Id).Priority);
        Assert.Equal(
            [urgent.Id, newerOne.Id, olderZero.Id],
            board.BoardTasks().Select(task => task.Id));
    }

    [Fact]
    public void AddingAHighPriorityTaskAllocatesAboveTargetTiesTopDownWithoutRaising()
    {
        // Arrange
        using var repo = new Repo();
        TestClock clock = TestClocks.Fixed("2026-01-01T00:00:00Z");
        FleetBoard board = Open(repo.Root, clock);
        FleetTask y1 = Add(board, "y1", priority: 50);
        clock.UtcNow = clock.UtcNow.AddMinutes(1);
        FleetTask y2 = Add(board, "y2", priority: 50);
        clock.UtcNow = clock.UtcNow.AddMinutes(1);
        FleetTask y3 = Add(board, "y3", priority: 50);
        clock.UtcNow = clock.UtcNow.AddMinutes(1);
        FleetTask x = Add(board, "x", priority: 50);
        SetStoredPriority(repo.Root, y1.Id, 99);
        SetStoredPriority(repo.Root, y2.Id, 99);
        SetStoredPriority(repo.Root, y3.Id, 99);
        SetStoredPriority(repo.Root, x.Id, 100);

        // Act
        FleetTask urgent = Add(board, "urgent", priority: 80);

        // Assert
        Assert.Equal(80, urgent.Priority);
        Assert.Equal(100, board.GetTask(x.Id).Priority);
        Assert.Equal(99, board.GetTask(y1.Id).Priority);
        Assert.Equal(98, board.GetTask(y2.Id).Priority);
        Assert.Equal(97, board.GetTask(y3.Id).Priority);
        Assert.Equal(
            [x.Id, y1.Id, y2.Id, y3.Id, urgent.Id],
            board.BoardTasks().Select(task => task.Id));
    }

    [Fact]
    public void AddingAHighPriorityTaskKeepsExistingMaximumAboveTarget()
    {
        // Arrange
        using var repo = new Repo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask top = Add(board, "top", priority: 100);

        // Act
        FleetTask urgent = Add(board, "urgent", priority: 95);

        // Assert
        Assert.Equal(100, board.GetTask(top.Id).Priority);
        Assert.Equal(95, urgent.Priority);
        Assert.Equal([top.Id, urgent.Id], board.BoardTasks().Select(task => task.Id));
    }

    [Fact]
    public void AddingAHighPriorityTaskSeparatesExistingTiesDeterministically()
    {
        // Arrange
        using var repo = new Repo();
        TestClock clock = TestClocks.Fixed("2026-01-01T00:00:00Z");
        FleetBoard board = Open(repo.Root, clock);
        FleetTask earlier = Add(board, "earlier", priority: 60);
        FleetTask later = Add(board, "later", priority: 60);

        // Act
        FleetTask urgent = Add(board, "urgent", priority: 100);

        // Assert
        Assert.Equal(100, urgent.Priority);
        Assert.Equal(60, board.GetTask(earlier.Id).Priority);
        Assert.Equal(59, board.GetTask(later.Id).Priority);
    }

    [Fact]
    public void UpdatingATaskToHighPriorityShiftsCollidingTasksDown()
    {
        // Arrange
        using var repo = new Repo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask other = Add(board, "other", priority: 90);
        FleetTask raised = Add(board, "raised", priority: 50);
        FleetTask last = Add(board, "last", priority: 40);

        // Act
        FleetTask updated = board.UpdateTask(
            raised.Id,
            new UpdateTaskRequest { Priority = 90, Actor = "test" });

        // Assert
        Assert.Equal(90, updated.Priority);
        Assert.Equal(89, board.GetTask(other.Id).Priority);
        Assert.Equal(40, board.GetTask(last.Id).Priority);
        Assert.Equal([raised.Id, other.Id, last.Id], board.ListTasks().Select(task => task.Id));
    }

    [Fact]
    public void UpdatingATaskToHighPriorityLeavesLowerTasksWhenTargetSlotIsFree()
    {
        // Arrange
        using var repo = new Repo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask first = Add(board, "first", priority: 60);
        FleetTask raised = Add(board, "raised", priority: 50);
        FleetTask last = Add(board, "last", priority: 40);

        // Act
        FleetTask updated = board.UpdateTask(
            raised.Id,
            new UpdateTaskRequest { Priority = 90, Actor = "test" });

        // Assert
        Assert.Equal(90, updated.Priority);
        Assert.Equal(60, board.GetTask(first.Id).Priority);
        Assert.Equal(40, board.GetTask(last.Id).Priority);
        Assert.Equal([raised.Id, first.Id, last.Id], board.ListTasks().Select(task => task.Id));
    }

    [Fact]
    public void RefiningATaskToHighPriorityShiftsCollidingTaskDown()
    {
        // Arrange
        using var repo = new Repo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask first = Add(board, "first", priority: 95);
        FleetTask backlog = board.AddTask(new AddTaskRequest
        {
            Title = "backlog",
            Acceptance = "done",
            Priority = 50,
            Ready = false,
        });

        // Act
        FleetTask refined = board.Refine(
            backlog.Id,
            changes: new UpdateTaskRequest { Priority = 95, Actor = "test" });

        // Assert
        Assert.Equal(TaskStatus.Ready, refined.Status);
        Assert.Equal(95, refined.Priority);
        Assert.Equal(94, board.GetTask(first.Id).Priority);
    }

    [Fact]
    public void RetryingAHighPriorityBlockedTaskRescalesCollidingTasks()
    {
        // Arrange
        using var repo = new Repo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask blocked = Add(board, "blocked", priority: 90);
        FleetTask other = Add(board, "other", priority: 50);
        _ = board.BlockTask(blocked.Id, "waiting", "test");
        SetStoredPriority(repo.Root, other.Id, 90);

        // Act
        _ = board.Retry(blocked.Id, "test");

        // Assert
        Assert.Equal(90, board.GetTask(blocked.Id).Priority);
        Assert.Equal(TaskStatus.Ready, board.GetTask(blocked.Id).Status);
        Assert.Equal(89, board.GetTask(other.Id).Priority);
    }

    [Fact]
    public void RetryingAnAlreadyReadyTaskDoesNotRescaleOtherTasks()
    {
        // Arrange
        using var repo = new Repo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask ready = Add(board, "ready", priority: 90);
        FleetTask other = Add(board, "other", priority: 50);
        SetStoredPriority(repo.Root, other.Id, 90);

        // Act
        _ = board.Retry(ready.Id, "test");

        // Assert
        Assert.Equal(90, board.GetTask(ready.Id).Priority);
        Assert.Equal(90, board.GetTask(other.Id).Priority);
    }

    [Fact]
    public void PromotingHighPriorityBacklogTaskPromotesAndRescalesCollidingTask()
    {
        // Arrange
        using var repo = new Repo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask promoted = board.AddTask(new AddTaskRequest
        {
            Title = "promoted",
            Acceptance = "done",
            Priority = 90,
            Ready = false,
        });
        FleetTask other = board.AddTask(new AddTaskRequest
        {
            Title = "other",
            Priority = 50,
            Ready = false,
        });
        SetStoredPriority(repo.Root, other.Id, 90);

        // Act
        FleetTask? claimed = board.ClaimNext(owner: "worker");

        // Assert
        Assert.NotNull(claimed);
        Assert.Equal(promoted.Id, claimed.Id);
        Assert.Equal(90, board.GetTask(promoted.Id).Priority);
        Assert.Equal(89, board.GetTask(other.Id).Priority);
    }

    [Fact]
    public void RaisingAHighPriorityTaskShiftsCollidingTasksDown()
    {
        // Arrange
        using var repo = new Repo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask other = Add(board, "other", priority: 90);
        FleetTask high = Add(board, "high", priority: 60);

        // Act
        FleetTask updated = board.UpdateTask(
            high.Id,
            new UpdateTaskRequest { Priority = 90, Actor = "test" });

        // Assert
        Assert.Equal(90, updated.Priority);
        Assert.Equal(89, board.GetTask(other.Id).Priority);
    }

    [Fact]
    public void UpdatingAHighPriorityTaskToTheSamePriorityDoesNotRescaleOthers()
    {
        // Arrange
        using var repo = new Repo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask other = Add(board, "other", priority: 50);
        FleetTask high = Add(board, "high", priority: 50);
        SetStoredPriority(repo.Root, other.Id, 90);
        SetStoredPriority(repo.Root, high.Id, 90);

        // Act
        FleetTask updated = board.UpdateTask(
            high.Id,
            new UpdateTaskRequest { Priority = 90, Actor = "test" });

        // Assert
        Assert.Equal(90, updated.Priority);
        Assert.Equal(90, board.GetTask(other.Id).Priority);
    }

    [Fact]
    public void LoweringAHighPriorityTaskDoesNotRescaleOthers()
    {
        // Arrange
        using var repo = new Repo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask other = Add(board, "other", priority: 85);
        FleetTask high = Add(board, "high", priority: 90);

        // Act
        FleetTask updated = board.UpdateTask(
            high.Id,
            new UpdateTaskRequest { Priority = 85, Actor = "test" });

        // Assert
        Assert.Equal(85, updated.Priority);
        Assert.Equal(85, board.GetTask(other.Id).Priority);
    }

    [Fact]
    public void AddingALowPriorityTaskDoesNotRescaleExistingTasks()
    {
        // Arrange
        using var repo = new Repo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask high = Add(board, "high", priority: 90);
        FleetTask other = Add(board, "other", priority: 60);

        // Act
        FleetTask low = Add(board, "low", priority: 20);

        // Assert
        Assert.Equal(90, board.GetTask(high.Id).Priority);
        Assert.Equal(60, board.GetTask(other.Id).Priority);
        Assert.Equal(20, low.Priority);
    }

    [Fact]
    public void ClaimNextClaimsTheHighestNumericPriorityTask()
    {
        // Arrange
        using var repo = new Repo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask low = Add(board, "low", priority: 10, touches: ["src/low.cs"]);
        FleetTask high = Add(board, "high", priority: 70, touches: ["src/high.cs"]);
        FleetTask middle = Add(board, "middle", priority: 50, touches: ["src/middle.cs"]);

        // Act
        FleetTask? claimed = board.ClaimNext(owner: "worker");

        // Assert
        Assert.NotNull(claimed);
        Assert.Equal(high.Id, claimed.Id);
        Assert.NotEqual(low.Id, claimed.Id);
        Assert.NotEqual(middle.Id, claimed.Id);
    }

    [Fact]
    public void StatusSummaryOrdersReadyTasksByHighestPriorityThenCreatedAtThenId()
    {
        // Arrange
        using var repo = new Repo();
        TestClock clock = TestClocks.Fixed("2026-01-01T00:00:00Z");
        FleetBoard board = Open(repo.Root, clock);
        FleetTask earlier = Add(board, "earlier", priority: 70);
        clock.UtcNow = clock.UtcNow.AddMinutes(1);
        FleetTask later = Add(board, "later", priority: 70);
        FleetTask lower = Add(board, "lower", priority: 30);

        // Act
        BoardStatus status = board.StatusSummary();

        // Assert
        Assert.Equal([earlier.Id, later.Id, lower.Id], status.Ready.Select(row => row.Id));
    }

    [Fact]
    public void BoardTasksOrdersByHighestPriorityThenCreatedAtThenId()
    {
        // Arrange
        using var repo = new Repo();
        TestClock clock = TestClocks.Fixed("2026-01-01T00:00:00Z");
        FleetBoard board = Open(repo.Root, clock);
        FleetTask first = Add(board, "first", priority: 50);
        FleetTask tied = Add(board, "tied", priority: 70);
        FleetTask lower = Add(board, "lower", priority: 30);
        clock.UtcNow = clock.UtcNow.AddMinutes(1);
        FleetTask secondTied = Add(board, "second tied", priority: 70);

        // Act
        IReadOnlyList<BoardTask> cards = board.BoardTasks();

        // Assert
        Assert.Equal([tied.Id, secondTied.Id, first.Id, lower.Id], cards.Select(task => task.Id));
    }

    [Fact]
    public void ListTasksOrdersByHighestPriorityThenCreatedAtThenId()
    {
        // Arrange
        using var repo = new Repo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask low = Add(board, "low", priority: 10, touches: ["src/low.cs"]);
        FleetTask high = Add(board, "high", priority: 70, touches: ["src/high.cs"]);
        FleetTask middle = Add(board, "middle", priority: 50, touches: ["src/middle.cs"]);

        // Act
        IReadOnlyList<FleetTask> listed = board.ListTasks();

        // Assert
        Assert.Equal([high.Id, middle.Id, low.Id], listed.Select(task => task.Id));
    }

    [Fact]
    public async Task ConcurrentHighPriorityAddsProduceOneMaximumWithoutDuplicates()
    {
        // Arrange
        using var repo = new Repo();
        FleetBoard board = TestBoards.Open(repo.Root);
        const int count = 6;

        // Act
        FleetTask[] added = await Task.WhenAll(Enumerable.Range(0, count).Select(index =>
            Task.Run(() => board.AddTask(new AddTaskRequest
            {
                Title = $"concurrent {index}",
                Acceptance = "done",
                Priority = 100,
                Ready = true,
                Touches = [$"src/concurrent-{index}.cs"],
                Actor = "test",
            }))));

        // Assert
        var priorities = board.ListTasks().ToDictionary(task => task.Id, task => task.Priority);
        Assert.Equal(count, added.Length);
        Assert.All(added, task => Assert.InRange(priorities[task.Id], 0, 100));
        Assert.Equal(1, priorities.Values.Count(priority => priority == 100));
        Assert.Equal(count, priorities.Values.Distinct().Count());
        Assert.Equal([100, 99, 98, 97, 96, 95], priorities.Values.OrderByDescending(value => value));
    }

    [Fact]
    public void ReadOnlyOpenQueriesDoNotWriteTheBoardDatabase()
    {
        // Arrange
        using var repo = new Repo();
        FleetBoard writer = TestBoards.Open(repo.Root);
        FleetTask first = Add(writer, "first", priority: 90, touches: ["src/first.cs"]);
        FleetTask second = Add(writer, "second", priority: 70, touches: ["src/second.cs"]);
        var databasePath = FleetRoot.BoardPath(repo.Root);
        new SqliteBoardConnectionPool().Clear(repo.Root);
        var before = File.ReadAllBytes(databasePath);
        FleetBoard readOnly = TestBoards.Source(new SystemGitProbe()).WithoutSchemaUpgrade().Open(repo.Root);
        var query = new BoardQueryHandler(new FleetBoardReadAdapter(readOnly));

        // Act
        BoardStatusReadModel status = query.Status();
        TaskListReadModel listed = query.List();
        BoardTasksReadModel cards = query.BoardCards();
        TaskDetailReadModel detail = query.Show(first.Id, includeReviews: true, includeAttachments: true);
        new SqliteBoardConnectionPool().Clear(repo.Root);

        // Assert
        Assert.Equal([first.Id, second.Id], status.Status.Ready.Select(row => row.Id));
        Assert.Equal([first.Id, second.Id], listed.Tasks.Select(task => task.Id));
        Assert.Equal([first.Id, second.Id], cards.Tasks.Select(task => task.Id));
        Assert.Equal(first.Id, detail.Task.Id);
        var after = File.ReadAllBytes(databasePath);

        Assert.Equal(
            Convert.ToHexString(SHA256.HashData(before)),
            Convert.ToHexString(SHA256.HashData(after)));
        Assert.Equal(90, writer.GetTask(first.Id).Priority);
        Assert.Equal(70, writer.GetTask(second.Id).Priority);
    }

    [Fact]
    public void SyncImportRoutesThroughAddTaskAtDefaultPriorityAndClampsStoredPriorities()
    {
        // Arrange
        using var repo = new Repo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask existing = Add(board, "existing", priority: 70);
        SetStoredPriority(repo.Root, existing.Id, 150);

        var provider = new SingleIssueProvider();
        provider.Items.Add(new RemoteItem
        {
            Id = "77",
            Number = "77",
            Title = "imported",
            Body = "imported body",
            Status = "Todo",
            Url = "https://github.com/acme/repo/issues/77",
        });
        FleetSyncService service = TestBoards.SyncService(repo.Root, new SystemGitProbe(), provider);
        _ = service.Enable(new FleetSyncConfig
        {
            Enabled = false,
            Provider = "github",
            Mode = "bidirectional",
            Board = new SyncBoardRef
            {
                Owner = "acme",
                Repo = "repo",
                Number = 1,
                Name = "Fleet",
            },
            ImportNew = true,
        }, confirmed: true);

        // Act
        SyncRunResult result = service.Now();

        // Assert
        Assert.Equal(1, result.Imported);
        Assert.Equal(100, board.GetTask(existing.Id).Priority);
        FleetTask imported = board.ListTasks().Single(task => task.Title == "imported");
        Assert.Equal(PriorityScale.Default, imported.Priority);
        Assert.Equal(TaskStatus.Backlog, imported.Status);
    }

    private static FleetTask Add(
        FleetBoard board,
        string title,
        int priority,
        IReadOnlyList<string>? touches = null) =>
        board.AddTask(new AddTaskRequest
        {
            Title = title,
            Acceptance = "done",
            Ready = true,
            Priority = priority,
            Touches = touches ?? [],
            Actor = "test",
        });

    private static void SetStoredPriority(string root, string taskId, int priority)
    {
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection(
            $"Data Source={FleetRoot.BoardPath(root)}");
        connection.Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "UPDATE tasks SET priority = $priority WHERE id = $id";
        command.Parameters.AddWithValue("$priority", priority);
        command.Parameters.AddWithValue("$id", taskId);
        _ = command.ExecuteNonQuery();
    }

    private static FleetBoard Open(string root, IClock clock, bool upgradeSchema = true)
    {
        var processes = new SystemProcessRunner();
        var deliveries = new FleetDeliveries(root, clock, TestFiles.FileSystem);
        return new FleetBoard(
            root,
            new SqliteBoardStore(root, create: false, upgradeSchema: upgradeSchema),
            clock,
            FleetConfig.Load(root, TestFiles.FileSystem),
            new FileSystemAttachmentStore(root),
            new SystemDeliveryProcess(processes, new SystemGitProbe()),
            processes,
            new DeliveryQueryHandler(deliveries),
            new DeliveryStateCommandHandler(deliveries),
            new SystemGitProbe(),
            TestFiles.FileSystem);
    }

    private sealed class SingleIssueProvider : IKanbanProvider
    {
        public string Name => "github";

        public List<RemoteItem> Items { get; } = [];

        public RemoteBoard Discover(FleetSyncConfig config) => new()
        {
            Provider = "github",
            Exists = true,
            Name = "Fleet",
            Url = "https://github.com/acme/repo",
            Owner = "acme",
            Repo = "acme/repo",
            Number = 1,
        };

        public IReadOnlyList<RemoteItem> Snapshot(FleetSyncConfig config, RemoteBoard board) =>
            [.. Items];

        public RemoteItem Create(FleetSyncConfig config, RemoteBoard board, RemoteDraft draft) =>
            throw new NotSupportedException();

        public void Update(
            FleetSyncConfig config,
            RemoteBoard board,
            RemoteItem item,
            RemoteDraft draft) =>
            throw new NotSupportedException();
    }

    private sealed class Repo : IDisposable
    {
        public Repo()
        {
            Root = Path.Combine(Path.GetTempPath(), "oc-fleet-rescale-" + Guid.NewGuid().ToString("N"));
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
}
