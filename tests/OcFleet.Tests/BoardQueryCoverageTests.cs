using System.Reflection;
using OcFleet.Core;
using TaskStatus = OcFleet.Core.TaskStatus;

namespace OcFleet.Tests;

/// <summary>
/// Tests in this suite are split by kind:
/// - collaboration tests use a fake read port to record exactly which query the
///   handler forwards and which read model it returns;
/// - contract tests exercise the thin <see cref="FleetBoardReadAdapter"/> over a
///   real SQLite board and assert the semantic values clients rely on;
/// - state-based unit tests pin the read-only shape of the port and handler.
/// </summary>
public sealed class BoardQueryCoverageTests
{
    [Fact]
    public void StatusReturnsStatusReadModel()
    {
        // Arrange
        var expected = new BoardStatus
        {
            Root = "/repo",
            Counts = new StatusCounts { Ready = 1 },
            Wip = new WipStatus { Doing = 0, Max = 2 },
            GeneratedAt = "2026-01-01T00:00:00Z",
        };
        var port = new FakeReadPort { Status = expected };
        var handler = new BoardQueryHandler(port);

        // Act
        BoardStatusReadModel model = handler.Status();

        // Assert
        Assert.Same(expected, model.Status);
    }

    [Fact]
    public void ListForwardsFiltersAndReturnsTasks()
    {
        // Arrange
        FleetTask[] expected = new[] { FleetTaskFor("T-0001"), FleetTaskFor("T-0002") };
        var port = new FakeReadPort { Tasks = expected };
        var handler = new BoardQueryHandler(port);

        // Act
        TaskListReadModel model = handler.List(
            TaskStatus.Ready,
            readyOnly: true,
            limit: 2,
            includeArchived: true,
            offset: 1);

        // Assert
        Assert.Same(expected, model.Tasks);
        Assert.Equal(TaskStatus.Ready, port.StatusFilter);
        Assert.True(port.ReadyOnly);
        Assert.Equal(2, port.Limit);
        Assert.True(port.IncludeArchived);
        Assert.Equal(1, port.Offset);
    }

    [Fact]
    public void ShowForwardsOptionsAndReturnsTask()
    {
        // Arrange
        FleetTask expected = FleetTaskFor("T-0003");
        var port = new FakeReadPort { Task = expected };
        var handler = new BoardQueryHandler(port);

        // Act
        TaskDetailReadModel model = handler.Show("T-0003", includeReviews: true, includeAttachments: true);

        // Assert
        Assert.Same(expected, model.Task);
        Assert.Equal("T-0003", port.TaskId);
        Assert.True(port.IncludeReviews);
        Assert.True(port.IncludeAttachments);
    }

    [Fact]
    public void BoardCardsReturnCardReadModel()
    {
        // Arrange
        BoardTask[] expected = new[]
        {
            new BoardTask(
                "T-0001",
                "First",
                TaskStatus.Ready,
                TaskSize.S,
                TaskRisk.Standard,
                Priority: 50,
                Approvals: 0,
                ReviewCount: 1,
                Deps: [],
                BlockedReason: null,
                LeaseExpired: false,
                IntegratedAt: null,
                Owner: null,
                UpdatedAt: "2026-01-01T00:00:00Z"),
        };
        var port = new FakeReadPort { Cards = expected };
        var handler = new BoardQueryHandler(port);

        // Act
        BoardTasksReadModel model = handler.BoardCards();

        // Assert
        Assert.Same(expected, model.Tasks);
    }

    [Fact]
    public void ReadPortExposesOnlyReadOperations()
    {
        // Arrange
        MethodInfo[] methods = typeof(IBoardReadPort).GetMethods();

        // Act
        MethodInfo[] nonReadMethods = methods
            .Where(method => !method.Name.StartsWith("Read", StringComparison.Ordinal))
            .ToArray();

        // Assert
        Assert.NotEmpty(methods);
        Assert.Empty(nonReadMethods);
    }

    [Fact]
    public void QueryHandlerConstructorDependsOnlyOnReadPort()
    {
        // Arrange
        ConstructorInfo constructor = typeof(BoardQueryHandler).GetConstructors().Single();

        // Act
        Type[] parameterTypes = constructor.GetParameters()
            .Select(parameter => parameter.ParameterType)
            .ToArray();

        // Assert
        Assert.Equal([typeof(IBoardReadPort)], parameterTypes);
    }

    [Fact]
    public void ReadAdapterStatusProjectsTheBoard()
    {
        // Arrange
        using var repo = new TempRepo();
        FleetBoard board = TestBoards.Open(repo.Root);
        _ = board.AddTask(new AddTaskRequest
        {
            Title = "Ready task",
            Acceptance = "It works",
            Ready = true,
        });
        var adapter = new FleetBoardReadAdapter(board);

        // Act
        BoardStatus status = adapter.ReadStatus();

        // Assert
        Assert.Equal(repo.Root, status.Root);
        Assert.Equal(1, status.Counts.Ready);
    }

    [Fact]
    public void ReadAdapterListAppliesFilters()
    {
        // Arrange
        using var repo = new TempRepo();
        FleetBoard board = TestBoards.Open(repo.Root);
        _ = board.AddTask(new AddTaskRequest
        {
            Title = "First ready",
            Acceptance = "It works",
            Ready = true,
        });
        _ = board.AddTask(new AddTaskRequest
        {
            Title = "Second ready",
            Acceptance = "It works",
            Ready = true,
        });
        var adapter = new FleetBoardReadAdapter(board);

        // Act
        IReadOnlyList<FleetTask> tasks = adapter.ReadTasks(
            TaskStatus.Ready,
            readyOnly: true,
            limit: 1,
            includeArchived: false,
            offset: 1);

        // Assert
        Assert.Single(tasks);
        Assert.Equal("Second ready", tasks[0].Title);
    }

    [Fact]
    public void ReadAdapterShowReturnsTaskDetail()
    {
        // Arrange
        using var repo = new TempRepo();
        FleetBoard board = TestBoards.Open(repo.Root);
        _ = board.AddTask(new AddTaskRequest { Title = "First" });
        var adapter = new FleetBoardReadAdapter(board);

        // Act
        FleetTask task = adapter.ReadTask("T-0001", includeReviews: true, includeAttachments: true);

        // Assert
        Assert.Equal("T-0001", task.Id);
        Assert.NotNull(task.Reviews);
        Assert.NotNull(task.Attachments);
    }

    [Fact]
    public void ReadAdapterShowReturnsExactlyTheDirectChildren()
    {
        // Arrange
        using var repo = new TempRepo();
        FleetBoard board = TestBoards.Open(repo.Root);
        FleetTask parent = board.AddTask(new AddTaskRequest { Title = "Parent" });
        FleetTask first = board.AddTask(new AddTaskRequest { Title = "First child", ParentId = parent.Id });
        FleetTask second = board.AddTask(new AddTaskRequest { Title = "Second child", ParentId = parent.Id });
        FleetTask grandchild = board.AddTask(new AddTaskRequest { Title = "Grandchild", ParentId = first.Id });
        FleetTask unrelated = board.AddTask(new AddTaskRequest { Title = "Unrelated" });
        var handler = new BoardQueryHandler(new FleetBoardReadAdapter(board));

        // Act
        TaskDetailReadModel detail = handler.Show(parent.Id);

        // Assert
        IReadOnlyList<FleetTaskLink> children = Assert.IsType<IReadOnlyList<FleetTaskLink>>(detail.Task.Children, exactMatch: false);
        Assert.Equal(
            [first.Id, second.Id],
            children.Select(child => child.Id).Order(StringComparer.Ordinal));
        Assert.Equal(
            ["First child", "Second child"],
            children.Select(child => child.Title).Order(StringComparer.Ordinal));
        Assert.DoesNotContain(children, child => child.Id == grandchild.Id || child.Id == unrelated.Id);
        Assert.Equal(parent.Id, detail.Task.Id);
    }

    [Fact]
    public void ReadAdapterShowUnknownTaskThrows()
    {
        // Arrange
        using var repo = new TempRepo();
        var adapter = new FleetBoardReadAdapter(TestBoards.Open(repo.Root));

        // Act
        Exception exception = Record.Exception(
            () => adapter.ReadTask("T-9999", includeReviews: false, includeAttachments: false));

        // Assert
        FleetException fleetException = Assert.IsType<FleetException>(exception);
        Assert.Equal("unknown_task", fleetException.Code);
    }

    [Fact]
    public void ReadAdapterBoardCardsReturnCards()
    {
        // Arrange
        using var repo = new TempRepo();
        FleetBoard board = TestBoards.Open(repo.Root);
        _ = board.AddTask(new AddTaskRequest { Title = "First" });
        var adapter = new FleetBoardReadAdapter(board);

        // Act
        IReadOnlyList<BoardTask> cards = adapter.ReadBoardCards();

        // Assert
        Assert.Single(cards);
        Assert.Equal("T-0001", cards[0].Id);
    }

    // ------------------------------------------------------------------
    // Collaboration: the CLI and engine read paths must delegate to the
    // injected query handler, never to the writable board directly.
    // ------------------------------------------------------------------

    [Fact]
    public void CliAdapterStatusDelegatesToInjectedQueryHandler()
    {
        // Arrange
        using var repo = new TempRepo();
        var port = new FakeReadPort();
        Cli.FleetBoardAdapter adapter = CliAdapter(repo, port);

        // Act
        BoardStatus status = adapter.StatusSummary();

        // Assert
        Assert.Same(port.Status, status);
        Assert.Equal(["ReadStatus"], port.Calls);
    }

    [Fact]
    public void CliAdapterListDelegatesToInjectedQueryHandler()
    {
        // Arrange
        using var repo = new TempRepo();
        var port = new FakeReadPort { Tasks = [FleetTaskFor("T-0007")] };
        Cli.FleetBoardAdapter adapter = CliAdapter(repo, port);

        // Act
        IReadOnlyList<FleetTask> tasks = adapter.ListTasks(TaskStatus.Ready, ready: true, limit: 1);

        // Assert
        Assert.Same(port.Tasks, tasks);
        Assert.Equal(["ReadTasks"], port.Calls);
        Assert.Equal(TaskStatus.Ready, port.StatusFilter);
        Assert.True(port.ReadyOnly);
        Assert.Equal(1, port.Limit);
    }

    [Fact]
    public void CliAdapterShowDelegatesToInjectedQueryHandler()
    {
        // Arrange
        using var repo = new TempRepo();
        var port = new FakeReadPort();
        Cli.FleetBoardAdapter adapter = CliAdapter(repo, port);

        // Act
        FleetTask task = adapter.GetTask("T-0009", includeReviews: true);

        // Assert
        Assert.Same(port.Task, task);
        Assert.Equal(["ReadTask"], port.Calls);
        Assert.Equal("T-0009", port.TaskId);
        Assert.True(port.IncludeReviews);
    }

    [Fact]
    public void CliAdapterRenderDelegatesToInjectedQueryHandler()
    {
        // Arrange
        using var repo = new TempRepo();
        var port = new FakeReadPort();
        Cli.FleetBoardAdapter adapter = CliAdapter(repo, port);

        // Act
        var output = adapter.Render("text");

        // Assert
        Assert.Contains(repo.Root, output, StringComparison.Ordinal);
        Assert.Equal(["ReadStatus", "ReadBoardCards"], port.Calls);
    }

    [Fact]
    public void EngineAdapterStatusDelegatesToInjectedQueryHandler()
    {
        // Arrange
        using var repo = new TempRepo();
        var port = new FakeReadPort();
        Engine.FleetBoardAdapter adapter = EngineAdapter(repo, port);

        // Act
        BoardStatus status = adapter.StatusSummary();

        // Assert
        Assert.Same(port.Status, status);
        Assert.Equal(["ReadStatus"], port.Calls);
    }

    [Fact]
    public void EngineAdapterListDelegatesToInjectedQueryHandler()
    {
        // Arrange
        using var repo = new TempRepo();
        var port = new FakeReadPort { Tasks = [FleetTaskFor("T-0007")] };
        Engine.FleetBoardAdapter adapter = EngineAdapter(repo, port);

        // Act
        IReadOnlyList<FleetTask> tasks = adapter.ListTasks(
            TaskStatus.Ready,
            ready: true,
            limit: 1,
            includeArchived: true,
            offset: 2);

        // Assert
        Assert.Same(port.Tasks, tasks);
        Assert.Equal(["ReadTasks"], port.Calls);
        Assert.Equal(TaskStatus.Ready, port.StatusFilter);
        Assert.True(port.ReadyOnly);
        Assert.Equal(1, port.Limit);
        Assert.True(port.IncludeArchived);
        Assert.Equal(2, port.Offset);
    }

    [Fact]
    public void EngineAdapterShowDelegatesToInjectedQueryHandler()
    {
        // Arrange
        using var repo = new TempRepo();
        var port = new FakeReadPort();
        Engine.FleetBoardAdapter adapter = EngineAdapter(repo, port);

        // Act
        FleetTask task = adapter.GetTask("T-0009", includeReviews: true, includeAttachments: true);

        // Assert
        Assert.Same(port.Task, task);
        Assert.Equal(["ReadTask"], port.Calls);
        Assert.Equal("T-0009", port.TaskId);
        Assert.True(port.IncludeReviews);
        Assert.True(port.IncludeAttachments);
    }

    [Fact]
    public void EngineAdapterBoardCardsDelegateToInjectedQueryHandler()
    {
        // Arrange
        using var repo = new TempRepo();
        var port = new FakeReadPort();
        Engine.FleetBoardAdapter adapter = EngineAdapter(repo, port);

        // Act
        IReadOnlyList<BoardTask> cards = adapter.BoardTasks();

        // Assert
        Assert.Same(port.Cards, cards);
        Assert.Equal(["ReadBoardCards"], port.Calls);
    }

    [Fact]
    public void EngineAdapterRenderDelegatesToInjectedQueryHandler()
    {
        // Arrange
        using var repo = new TempRepo();
        var port = new FakeReadPort();
        Engine.FleetBoardAdapter adapter = EngineAdapter(repo, port);

        // Act
        var output = adapter.Render("text");

        // Assert
        Assert.Contains(repo.Root, output, StringComparison.Ordinal);
        Assert.Equal(["ReadStatus", "ReadBoardCards"], port.Calls);
    }

    private static OcFleet.Cli.FleetBoardAdapter CliAdapter(TempRepo repo, IBoardReadPort port)
    {
        FleetBoard board = TestBoards.Open(repo.Root);
        return new(
            board,
            new BoardQueryHandler(port),
            new BoardCommandHandler(new FleetBoardWriteAdapter(board)),
            new OcFleet.Cli.BoardTaskCommandHandler(new OcFleet.Cli.FleetBoardTaskCommandAdapter(board)),
            new OcFleet.Cli.BoardMetricsQueryHandler(new OcFleet.Cli.FleetBoardMetricsReadAdapter(board)));
    }

    private static OcFleet.Engine.FleetBoardAdapter EngineAdapter(TempRepo repo, IBoardReadPort port)
    {
        FleetBoard board = TestBoards.Open(repo.Root);
        return new(
            board,
            new BoardQueryHandler(port),
            new BoardCommandHandler(new FleetBoardWriteAdapter(board)),
            new DeliveryCommandHandler(board),
            new DeliveryQueryHandler(new FleetDeliveries(board.Root, TestClocks.Real(), TestFiles.FileSystem)),
            new OcFleet.Engine.BoardTaskCommandHandler(new OcFleet.Engine.FleetBoardTaskCommandAdapter(board)),
            new OcFleet.Engine.BoardDetailQueryHandler(new OcFleet.Engine.FleetBoardDetailReadAdapter(board)));
    }

    private static FleetTask FleetTaskFor(string id) => new()
    {
        Id = id,
        Title = id,
        Status = TaskStatus.Ready,
        Priority = 50,
        Size = TaskSize.S,
        Risk = TaskRisk.Standard,
        ReviewCount = 1,
        VerifyRequired = false,
        Iteration = 1,
        Acceptance = "done",
        Touches = [],
        CreatedAt = "2026-01-01T00:00:00Z",
        UpdatedAt = "2026-01-01T00:00:00Z",
    };

    private sealed class FakeReadPort : IBoardReadPort
    {
        public BoardStatus Status { get; init; } = new()
        {
            Root = "/repo",
            Counts = new StatusCounts(),
            Wip = new WipStatus(),
            GeneratedAt = "2026-01-01T00:00:00Z",
        };

        public IReadOnlyList<FleetTask> Tasks { get; init; } = [];

        public FleetTask Task { get; init; } = new()
        {
            Id = "T-0001",
            Title = "Task",
            Status = TaskStatus.Ready,
            Priority = 50,
            Size = TaskSize.S,
            Risk = TaskRisk.Standard,
            ReviewCount = 1,
            VerifyRequired = false,
            Iteration = 1,
            Acceptance = "done",
            Touches = [],
            CreatedAt = "2026-01-01T00:00:00Z",
            UpdatedAt = "2026-01-01T00:00:00Z",
        };

        public IReadOnlyList<BoardTask> Cards { get; init; } = [];

        public List<string> Calls { get; } = [];

        public TaskStatus? StatusFilter { get; private set; }

        public string? TagFilter { get; private set; }

        public bool ReadyOnly { get; private set; }

        public int? Limit { get; private set; }

        public bool IncludeArchived { get; private set; }

        public int? Offset { get; private set; }

        public string? TaskId { get; private set; }

        public bool IncludeReviews { get; private set; }

        public bool IncludeAttachments { get; private set; }

        public BoardStatus ReadStatus()
        {
            Calls.Add("ReadStatus");
            return Status;
        }

        public IReadOnlyList<FleetTask> ReadTasks(
            TaskStatus? status,
            bool readyOnly,
            int? limit,
            bool includeArchived,
            int? offset,
            string? tag = null)
        {
            Calls.Add("ReadTasks");
            TagFilter = tag;
            StatusFilter = status;
            ReadyOnly = readyOnly;
            Limit = limit;
            IncludeArchived = includeArchived;
            Offset = offset;
            return Tasks;
        }

        public FleetTask ReadTask(string taskId, bool includeReviews, bool includeAttachments)
        {
            Calls.Add("ReadTask");
            TaskId = taskId;
            IncludeReviews = includeReviews;
            IncludeAttachments = includeAttachments;
            return Task;
        }

        public IReadOnlyList<BoardTask> ReadBoardCards()
        {
            Calls.Add("ReadBoardCards");
            return Cards;
        }
    }

    private sealed class TempRepo : IDisposable
    {
        public TempRepo()
        {
            Root = Path.Combine(
                Path.GetTempPath(),
                "oc-fleet-read-model-" + Guid.NewGuid().ToString("N"));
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
            catch (UnauthorizedAccessException)
            {
                // A leftover temporary repository is harmless.
            }
        }
    }
}
