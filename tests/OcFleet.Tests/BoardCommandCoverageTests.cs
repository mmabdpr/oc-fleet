using System.Reflection;
using OcFleet.Core;
using TaskStatus = OcFleet.Core.TaskStatus;

namespace OcFleet.Tests;

/// <summary>
/// Tests in this suite are split by kind:
/// - collaboration tests use a recording write port to prove the handler and
///   the CLI/engine adapters forward every write exactly once;
/// - contract tests exercise the thin <see cref="FleetBoardWriteAdapter"/> over
///   a real SQLite board and assert the state clients observe;
/// - state-based unit tests pin the write-only shape of the port and handler.
/// </summary>
public sealed class BoardCommandCoverageTests
{
    // ------------------------------------------------------------------
    // Collaboration: the command handler forwards each command to the write
    // port, and it cannot reach anything but that port.
    // ------------------------------------------------------------------

    [Fact]
    public void HandlerAddDelegatesToWritePort()
    {
        // Arrange
        var port = new FakeWritePort();
        var handler = new BoardCommandHandler(port);
        var request = new AddTaskRequest { Title = "New task", Actor = "worker" };

        // Act
        FleetTask task = handler.Add(request);

        // Assert
        Assert.Same(port.Result, task);
        Assert.Equal(["AddTask:New task"], port.Calls);
    }

    [Fact]
    public void HandlerUpdateDelegatesToWritePort()
    {
        // Arrange
        var port = new FakeWritePort();
        var handler = new BoardCommandHandler(port);
        var request = new UpdateTaskRequest { Title = "Renamed", Actor = "worker" };

        // Act
        FleetTask task = handler.Update("T-0001", request);

        // Assert
        Assert.Same(port.Result, task);
        Assert.Equal(["UpdateTask:T-0001:Renamed"], port.Calls);
    }

    [Fact]
    public void HandlerRefineDelegatesToWritePortWithExplicitActor()
    {
        // Arrange
        var port = new FakeWritePort();
        var handler = new BoardCommandHandler(port);
        var changes = new UpdateTaskRequest { Acceptance = "works", Actor = "worker" };

        // Act
        FleetTask task = handler.Refine("T-0002", ready: true, changes, actor: "opencode");

        // Assert
        Assert.Same(port.Result, task);
        Assert.Equal(["Refine:T-0002:True:opencode:works"], port.Calls);
    }

    [Fact]
    public void HandlerRefineUsesFleetctlActorByDefault()
    {
        // Arrange
        var port = new FakeWritePort();
        var handler = new BoardCommandHandler(port);
        var changes = new UpdateTaskRequest { Acceptance = "works", Actor = "worker" };

        // Act
        _ = handler.Refine("T-0003", ready: false, changes);

        // Assert
        Assert.Equal(["Refine:T-0003:False:fleetctl:works"], port.Calls);
    }

    [Fact]
    public void HandlerClaimNextUsesWorkerDefaults()
    {
        // Arrange
        var port = new FakeWritePort();
        var handler = new BoardCommandHandler(port);

        // Act
        FleetTask? task = handler.ClaimNext();

        // Assert
        Assert.Same(port.Result, task);
        Assert.Equal(["ClaimNext:fleet-worker::"], port.Calls);
    }

    [Fact]
    public void HandlerClaimDelegatesToWritePort()
    {
        // Arrange
        var port = new FakeWritePort();
        var handler = new BoardCommandHandler(port);

        // Act
        FleetTask task = handler.Claim("T-0004", owner: "worker", session: "s-1", leaseMinutes: 15);

        // Assert
        Assert.Same(port.Result, task);
        Assert.Equal(["Claim:T-0004:worker:s-1:15"], port.Calls);
    }

    [Fact]
    public void HandlerSubmitDelegatesToWritePort()
    {
        // Arrange
        var port = new FakeWritePort();
        var handler = new BoardCommandHandler(port);

        // Act
        FleetTask task = handler.Submit("T-0005", "summary", "abc123", "evidence", ["test => ok"]);

        // Assert
        Assert.Same(port.Result, task);
        Assert.Equal(["Submit:T-0005:summary:abc123:evidence:test => ok"], port.Calls);
    }

    [Fact]
    public void HandlerFinishDelegatesToWritePort()
    {
        // Arrange
        var port = new FakeWritePort();
        var handler = new BoardCommandHandler(port);

        // Act
        FleetTask task = handler.Finish("T-0006", "done", "degraded", force: true);

        // Assert
        Assert.Same(port.Result, task);
        Assert.Equal(["Finish:T-0006:done:degraded:True"], port.Calls);
    }

    [Fact]
    public void HandlerArchiveUsesFleetActorByDefault()
    {
        // Arrange
        var port = new FakeWritePort();
        var handler = new BoardCommandHandler(port);

        // Act
        FleetTask task = handler.Archive("T-0007", "superseded");

        // Assert
        Assert.Same(port.Result, task);
        Assert.Equal(["Archive:T-0007:superseded:fleet"], port.Calls);
    }

    [Fact]
    public void HandlerBlockUsesFleetActorByDefault()
    {
        // Arrange
        var port = new FakeWritePort();
        var handler = new BoardCommandHandler(port);

        // Act
        FleetTask task = handler.Block("T-0008", "stuck");

        // Assert
        Assert.Same(port.Result, task);
        Assert.Equal(["Block:T-0008:stuck:fleet"], port.Calls);
    }

    [Fact]
    public void CommandHandlerConstructorDependsOnlyOnWritePort()
    {
        // Arrange
        ConstructorInfo constructor = typeof(BoardCommandHandler).GetConstructors().Single();

        // Act
        Type[] parameterTypes = constructor.GetParameters()
            .Select(parameter => parameter.ParameterType)
            .ToArray();

        // Assert
        Assert.Equal([typeof(IBoardWritePort)], parameterTypes);
    }

    [Fact]
    public void WritePortExposesOnlyWriteOperations()
    {
        // Arrange
        MethodInfo[] methods = typeof(IBoardWritePort).GetMethods();

        // Act
        MethodInfo[] readMethods = methods
            .Where(method => method.Name.StartsWith("Read", StringComparison.Ordinal))
            .ToArray();

        // Assert
        Assert.NotEmpty(methods);
        Assert.Empty(readMethods);
    }

    // ------------------------------------------------------------------
    // Collaboration: the CLI and engine write paths must delegate to the
    // injected command handler, never to the writable board directly.
    // ------------------------------------------------------------------

    [Fact]
    public void CliAdapterAddDelegatesToInjectedCommandHandler()
    {
        // Arrange
        using var repo = new TempRepo();
        var port = new FakeWritePort();
        Cli.FleetBoardAdapter adapter = CliAdapter(repo, port);

        // Act
        FleetTask task = adapter.AddTask(new AddTaskRequest { Title = "New task" });

        // Assert
        Assert.Same(port.Result, task);
        Assert.Equal(["AddTask:New task"], port.Calls);
    }

    [Fact]
    public void CliAdapterRefineDelegatesToInjectedCommandHandler()
    {
        // Arrange
        using var repo = new TempRepo();
        var port = new FakeWritePort();
        Cli.FleetBoardAdapter adapter = CliAdapter(repo, port);
        var changes = new UpdateTaskRequest { Acceptance = "works" };

        // Act
        FleetTask task = adapter.Refine("T-0010", ready: true, changes);

        // Assert
        Assert.Same(port.Result, task);
        Assert.Equal(["Refine:T-0010:True:fleetctl:works"], port.Calls);
    }

    [Fact]
    public void CliAdapterClaimNextDelegatesToInjectedCommandHandler()
    {
        // Arrange
        using var repo = new TempRepo();
        var port = new FakeWritePort();
        Cli.FleetBoardAdapter adapter = CliAdapter(repo, port);

        // Act
        FleetTask? task = adapter.ClaimNext("worker", "s-2", 20);

        // Assert
        Assert.Same(port.Result, task);
        Assert.Equal(["ClaimNext:worker:s-2:20"], port.Calls);
    }

    [Fact]
    public void CliAdapterClaimTaskDelegatesToInjectedCommandHandler()
    {
        // Arrange
        using var repo = new TempRepo();
        var port = new FakeWritePort();
        Cli.FleetBoardAdapter adapter = CliAdapter(repo, port);

        // Act
        FleetTask task = adapter.ClaimTask("T-0011", "worker", "s-3", 25);

        // Assert
        Assert.Same(port.Result, task);
        Assert.Equal(["Claim:T-0011:worker:s-3:25"], port.Calls);
    }

    [Fact]
    public void CliAdapterSubmitDelegatesToInjectedCommandHandler()
    {
        // Arrange
        using var repo = new TempRepo();
        var port = new FakeWritePort();
        Cli.FleetBoardAdapter adapter = CliAdapter(repo, port);

        // Act
        FleetTask task = adapter.Submit("T-0012", "summary", "abc123", "evidence", ["test => ok"]);

        // Assert
        Assert.Same(port.Result, task);
        Assert.Equal(["Submit:T-0012:summary:abc123:evidence:test => ok"], port.Calls);
    }

    [Fact]
    public void CliAdapterFinishDelegatesToInjectedCommandHandler()
    {
        // Arrange
        using var repo = new TempRepo();
        var port = new FakeWritePort();
        Cli.FleetBoardAdapter adapter = CliAdapter(repo, port);

        // Act
        FleetTask task = adapter.Finish("T-0013", "done", degradedReview: null, force: false);

        // Assert
        Assert.Same(port.Result, task);
        Assert.Equal(["Finish:T-0013:done::False"], port.Calls);
    }

    [Fact]
    public void CliAdapterBlockDelegatesToInjectedCommandHandler()
    {
        // Arrange
        using var repo = new TempRepo();
        var port = new FakeWritePort();
        Cli.FleetBoardAdapter adapter = CliAdapter(repo, port);

        // Act
        FleetTask task = adapter.BlockTask("T-0014", "stuck");

        // Assert
        Assert.Same(port.Result, task);
        Assert.Equal(["Block:T-0014:stuck:fleet"], port.Calls);
    }

    [Fact]
    public void EngineAdapterAddDelegatesToInjectedCommandHandler()
    {
        // Arrange
        using var repo = new TempRepo();
        var port = new FakeWritePort();
        Engine.FleetBoardAdapter adapter = EngineAdapter(repo, port);

        // Act
        FleetTask task = adapter.AddTask(new AddTaskRequest { Title = "New task" });

        // Assert
        Assert.Same(port.Result, task);
        Assert.Equal(["AddTask:New task"], port.Calls);
    }

    [Fact]
    public void EngineAdapterRefineDelegatesToInjectedCommandHandler()
    {
        // Arrange
        using var repo = new TempRepo();
        var port = new FakeWritePort();
        Engine.FleetBoardAdapter adapter = EngineAdapter(repo, port);
        var changes = new UpdateTaskRequest { Acceptance = "works" };

        // Act
        FleetTask task = adapter.Refine("T-0015", ready: true, "opencode", changes);

        // Assert
        Assert.Same(port.Result, task);
        Assert.Equal(["Refine:T-0015:True:opencode:works"], port.Calls);
    }

    [Fact]
    public void EngineAdapterClaimNextDelegatesToInjectedCommandHandler()
    {
        // Arrange
        using var repo = new TempRepo();
        var port = new FakeWritePort();
        Engine.FleetBoardAdapter adapter = EngineAdapter(repo, port);

        // Act
        FleetTask? task = adapter.ClaimNext("worker", "s-4", 30);

        // Assert
        Assert.Same(port.Result, task);
        Assert.Equal(["ClaimNext:worker:s-4:30"], port.Calls);
    }

    [Fact]
    public void EngineAdapterClaimTaskDelegatesToInjectedCommandHandler()
    {
        // Arrange
        using var repo = new TempRepo();
        var port = new FakeWritePort();
        Engine.FleetBoardAdapter adapter = EngineAdapter(repo, port);

        // Act
        FleetTask task = adapter.ClaimTask("T-0016", "worker", "s-5", 35);

        // Assert
        Assert.Same(port.Result, task);
        Assert.Equal(["Claim:T-0016:worker:s-5:35"], port.Calls);
    }

    [Fact]
    public void EngineAdapterSubmitDelegatesToInjectedCommandHandler()
    {
        // Arrange
        using var repo = new TempRepo();
        var port = new FakeWritePort();
        Engine.FleetBoardAdapter adapter = EngineAdapter(repo, port);

        // Act
        FleetTask task = adapter.Submit("T-0017", "summary", "abc123", "evidence", ["test => ok"]);

        // Assert
        Assert.Same(port.Result, task);
        Assert.Equal(["Submit:T-0017:summary:abc123:evidence:test => ok"], port.Calls);
    }

    [Fact]
    public void EngineAdapterWorktreePathResolvesTheBoardManagedWorktree()
    {
        // Arrange
        using var repo = new TempRepo();
        Engine.FleetBoardAdapter adapter = EngineAdapter(repo, new FakeWritePort());
        FleetBoard board = TestBoards.Open(repo.Root);

        // Act
        var path = adapter.WorktreePath("T-0019");

        // Assert
        Assert.Equal(board.WorktreePath("T-0019"), path);
    }

    [Fact]
    public void EngineAdapterFinishDelegatesToInjectedCommandHandler()
    {
        // Arrange
        using var repo = new TempRepo();
        var port = new FakeWritePort();
        Engine.FleetBoardAdapter adapter = EngineAdapter(repo, port);

        // Act
        FleetTask task = adapter.Finish("T-0018", "done", degradedReview: null, force: false);

        // Assert
        Assert.Same(port.Result, task);
        Assert.Equal(["Finish:T-0018:done::False"], port.Calls);
    }

    [Fact]
    public void EngineAdapterBlockDelegatesToInjectedCommandHandler()
    {
        // Arrange
        using var repo = new TempRepo();
        var port = new FakeWritePort();
        Engine.FleetBoardAdapter adapter = EngineAdapter(repo, port);

        // Act
        FleetTask task = adapter.BlockTask("T-0019", "stuck", "opencode");

        // Assert
        Assert.Same(port.Result, task);
        Assert.Equal(["Block:T-0019:stuck:opencode"], port.Calls);
    }

    [Fact]
    public void EngineAdapterArchiveDelegatesToInjectedCommandHandler()
    {
        // Arrange
        using var repo = new TempRepo();
        var port = new FakeWritePort();
        Engine.FleetBoardAdapter adapter = EngineAdapter(repo, port);

        // Act
        FleetTask task = adapter.ArchiveTask("T-0020", "superseded", "opencode");

        // Assert
        Assert.Same(port.Result, task);
        Assert.Equal(["Archive:T-0020:superseded:opencode"], port.Calls);
    }

    // ------------------------------------------------------------------
    // Contract: the write adapter preserves the board's observable state
    // changes through the public command handler.
    // ------------------------------------------------------------------

    [Fact]
    public void AddTaskCreatesBacklogTask()
    {
        // Arrange
        using var repo = new TempRepo();
        FleetBoard board = TestBoards.Open(repo.Root);
        BoardCommandHandler commands = Commands(board);

        // Act
        FleetTask task = commands.Add(new AddTaskRequest { Title = "Contract task" });

        // Assert
        Assert.Equal("Contract task", task.Title);
        Assert.Equal(TaskStatus.Backlog, task.Status);
    }

    [Fact]
    public void UpdateTaskChangesTitle()
    {
        // Arrange
        using var repo = new TempRepo();
        FleetBoard board = TestBoards.Open(repo.Root);
        BoardCommandHandler commands = Commands(board);
        FleetTask task = commands.Add(new AddTaskRequest { Title = "Before" });

        // Act
        FleetTask updated = commands.Update(task.Id, new UpdateTaskRequest { Title = "After" });

        // Assert
        Assert.Equal("After", updated.Title);
        Assert.Equal(task.Id, updated.Id);
    }

    [Fact]
    public void RefinePromotesBacklogTask()
    {
        // Arrange
        using var repo = new TempRepo();
        FleetBoard board = TestBoards.Open(repo.Root);
        BoardCommandHandler commands = Commands(board);
        FleetTask task = commands.Add(new AddTaskRequest { Title = "Needs acceptance" });

        // Act
        FleetTask refined = commands.Refine(
            task.Id,
            ready: true,
            new UpdateTaskRequest { Acceptance = "It works" });

        // Assert
        Assert.Equal(TaskStatus.Ready, refined.Status);
        Assert.Equal("It works", refined.Acceptance);
    }

    [Fact]
    public void ClaimNextClaimsReadyTask()
    {
        // Arrange
        using var repo = new TempRepo();
        FleetBoard board = TestBoards.Open(repo.Root);
        BoardCommandHandler commands = Commands(board);
        FleetTask task = commands.Add(new AddTaskRequest
        {
            Title = "Ready task",
            Acceptance = "It works",
            Ready = true,
        });

        // Act
        FleetTask? claimed = commands.ClaimNext("worker", "session-1", 10);

        // Assert
        Assert.NotNull(claimed);
        Assert.Equal(task.Id, claimed.Id);
        Assert.Equal(TaskStatus.Doing, claimed.Status);
    }

    [Fact]
    public void ClaimClaimsSpecificReadyTask()
    {
        // Arrange
        using var repo = new TempRepo();
        FleetBoard board = TestBoards.Open(repo.Root);
        BoardCommandHandler commands = Commands(board);
        FleetTask task = commands.Add(new AddTaskRequest
        {
            Title = "Ready task",
            Acceptance = "It works",
            Ready = true,
        });

        // Act
        FleetTask claimed = commands.Claim(task.Id, "worker", "session-1", 10);

        // Assert
        Assert.Equal(task.Id, claimed.Id);
        Assert.Equal(TaskStatus.Doing, claimed.Status);
    }

    [Fact]
    public void SubmitMovesClaimedTaskToReview()
    {
        // Arrange
        using var repo = new TempRepo();
        FleetBoard board = TestBoards.Open(repo.Root);
        BoardCommandHandler commands = Commands(board);
        FleetTask task = commands.Add(new AddTaskRequest
        {
            Title = "Ready task",
            Acceptance = "It works",
            Ready = true,
        });
        FleetTask claimed = commands.Claim(task.Id, "worker", "session-1", 10);

        // Act
        FleetTask submitted = commands.Submit(
            claimed.Id,
            "summary",
            head: null,
            "evidence",
            ["test => ok"]);

        // Assert
        Assert.Equal(TaskStatus.Review, submitted.Status);
        Assert.False(string.IsNullOrWhiteSpace(submitted.HeadSha));
    }

    [Fact]
    public void FinishCompletesSubmittedTask()
    {
        // Arrange
        using var repo = new TempRepo();
        FleetBoard board = TestBoards.Open(repo.Root);
        BoardCommandHandler commands = Commands(board);
        FleetTask task = commands.Add(new AddTaskRequest
        {
            Title = "Ready task",
            Acceptance = "It works",
            Ready = true,
            ReviewCount = 0,
            Risk = TaskRisk.Trivial,
        });
        _ = commands.Claim(task.Id, "worker", "session-1", 10);
        _ = commands.Submit(task.Id, "summary", head: null, "evidence", []);

        // Act
        FleetTask finished = commands.Finish(task.Id, "done", degradedReview: null, force: false);

        // Assert
        Assert.Equal(TaskStatus.Done, finished.Status);
    }

    [Fact]
    public void ArchiveArchivesCancelledTask()
    {
        // Arrange
        using var repo = new TempRepo();
        FleetBoard board = TestBoards.Open(repo.Root);
        BoardCommandHandler commands = Commands(board);
        FleetTask task = commands.Add(new AddTaskRequest { Title = "Obsolete" });
        _ = board.CancelTask(task.Id, "superseded");

        // Act
        FleetTask archived = commands.Archive(task.Id, "superseded", "fleet");

        // Assert
        Assert.NotNull(archived.ArchivedAt);
        Assert.Equal(TaskStatus.Cancelled, archived.Status);
    }

    [Fact]
    public void BlockBlocksReadyTask()
    {
        // Arrange
        using var repo = new TempRepo();
        FleetBoard board = TestBoards.Open(repo.Root);
        BoardCommandHandler commands = Commands(board);
        FleetTask task = commands.Add(new AddTaskRequest
        {
            Title = "Ready task",
            Acceptance = "It works",
            Ready = true,
        });

        // Act
        FleetTask blocked = commands.Block(task.Id, "stuck", "fleet");

        // Assert
        Assert.Equal(TaskStatus.Blocked, blocked.Status);
        Assert.Equal("stuck", blocked.BlockedReason);
    }

    [Theory]
    [InlineData(TaskStatus.Blocked, false, "status is blocked")]
    [InlineData(TaskStatus.Blocked, true, "status is blocked")]
    [InlineData(TaskStatus.Ready, true, "task needs a user decision")]
    [InlineData(TaskStatus.Ready, false, null)]
    public void ReadyReasonRefusesBlockedAndUserDecisionTasks(
        TaskStatus status,
        bool tagged,
        string? expected)
    {
        // Arrange
        var capacity = new CapacityPlan
        {
            Mode = "auto",
            MaxTasks = 4,
            MaxLoad = 4,
            Load = 0,
            Reason = "capacity available",
            Snapshot = new CapacitySnapshot
            {
                ProcessorCount = 4,
                MemoryBytes = 8L << 30,
                FreeDiskBytes = 16L << 30,
                TrackedFiles = 1,
            },
        };
        IReadOnlyList<string> tags = tagged ? ["a", FleetValues.NeedsUserDecisionTag] : ["a"];

        // Act
        var reason = ClaimRules.ReadyReason(
            "R-0001", status, true, 0, TaskSize.Xs, ["src/a.cs"], [], capacity, 3, tags);

        // Assert
        Assert.Equal(expected, reason);
    }

    [Fact]
    public void ClaimNextSkipsBlockedUserDecisionTaskAndClaimsReadyTask()
    {
        // Arrange
        using var repo = new TempRepo();
        FleetBoard board = TestBoards.Open(repo.Root);
        BoardCommandHandler commands = Commands(board);
        FleetTask held = commands.Add(new AddTaskRequest
        {
            Title = "Held task",
            Acceptance = "It works",
            Tags = [FleetValues.NeedsUserDecisionTag],
            Priority = 99,
            Ready = true,
        });
        commands.Block(held.Id, "which name?", "fleet");
        FleetTask ready = commands.Add(new AddTaskRequest
        {
            Title = "Ready task",
            Acceptance = "It works",
            Ready = true,
        });

        // Act
        FleetTask? claimed = commands.ClaimNext("worker", "session-1", 10);

        // Assert
        Assert.Equal(ready.Id, claimed?.Id);
        AssertUntouched(board.GetTask(held.Id));
    }

    [Fact]
    public void ClaimNextReturnsNullWhenOnlyBlockedUserDecisionTaskRemains()
    {
        // Arrange
        using var repo = new TempRepo();
        FleetBoard board = TestBoards.Open(repo.Root);
        BoardCommandHandler commands = Commands(board);
        FleetTask held = commands.Add(new AddTaskRequest
        {
            Title = "Held task",
            Acceptance = "It works",
            Tags = [FleetValues.NeedsUserDecisionTag],
            Ready = true,
        });
        commands.Block(held.Id, "which name?", "fleet");

        // Act
        FleetTask? claimed = commands.ClaimNext("worker", "session-1", 10);

        // Assert
        Assert.Null(claimed);
        AssertUntouched(board.GetTask(held.Id));
    }

    [Fact]
    public void ClaimNextNeverBlocksReadyUserDecisionTaskAtRetryLimit()
    {
        // Arrange
        using var repo = new TempRepo();
        FleetBoard board = TestBoards.Open(repo.Root);
        BoardCommandHandler commands = Commands(board);
        FleetTask held = commands.Add(new AddTaskRequest
        {
            Title = "Tagged ready task",
            Acceptance = "It works",
            Tags = [FleetValues.NeedsUserDecisionTag],
            Ready = true,
        });

        // Act
        FleetTask? claimed = commands.ClaimNext("worker", "session-1", 10);

        // Assert
        Assert.Null(claimed);
        FleetTask after = board.GetTask(held.Id);
        Assert.Equal(TaskStatus.Ready, after.Status);
        Assert.Null(after.Owner);
        Assert.Null(after.Worktree);
    }

    [Fact]
    public void ClaimRefusesUserDecisionTaggedReadyTaskWithoutChangingState()
    {
        // Arrange
        using var repo = new TempRepo();
        FleetBoard board = TestBoards.Open(repo.Root);
        BoardCommandHandler commands = Commands(board);
        FleetTask held = commands.Add(new AddTaskRequest
        {
            Title = "Tagged ready task",
            Acceptance = "It works",
            Tags = [FleetValues.NeedsUserDecisionTag],
            Ready = true,
        });

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => commands.Claim(held.Id, "worker", "session-1", 10));

        // Assert
        Assert.Equal("not_claimable", error.Code);
        FleetTask after = board.GetTask(held.Id);
        Assert.Equal(TaskStatus.Ready, after.Status);
        Assert.Null(after.Owner);
        Assert.Null(after.Worktree);
        Assert.Equal(0, after.Attempts);
    }

    private static void AssertUntouched(FleetTask task)
    {
        Assert.Equal(TaskStatus.Blocked, task.Status);
        Assert.Equal("which name?", task.BlockedReason);
        Assert.Contains(FleetValues.NeedsUserDecisionTag, task.Tags);
        Assert.Null(task.Owner);
        Assert.Null(task.Worktree);
        Assert.Equal(0, task.Attempts);
    }

    private static BoardCommandHandler Commands(FleetBoard board) =>
        new(new FleetBoardWriteAdapter(board));

    private static OcFleet.Cli.FleetBoardAdapter CliAdapter(TempRepo repo, IBoardWritePort port)
    {
        FleetBoard board = TestBoards.Open(repo.Root);
        return new(
            board,
            new BoardQueryHandler(new FleetBoardReadAdapter(board)),
            new BoardCommandHandler(port),
            new OcFleet.Cli.BoardTaskCommandHandler(new OcFleet.Cli.FleetBoardTaskCommandAdapter(board)),
            new OcFleet.Cli.BoardMetricsQueryHandler(new OcFleet.Cli.FleetBoardMetricsReadAdapter(board)));
    }

    private static OcFleet.Engine.FleetBoardAdapter EngineAdapter(TempRepo repo, IBoardWritePort port)
    {
        FleetBoard board = TestBoards.Open(repo.Root);
        return new(
            board,
            new BoardQueryHandler(new FleetBoardReadAdapter(board)),
            new BoardCommandHandler(port),
            new DeliveryCommandHandler(board),
            new DeliveryQueryHandler(new FleetDeliveries(board.Root, TestClocks.Real(), TestFiles.FileSystem)),
            new OcFleet.Engine.BoardTaskCommandHandler(new OcFleet.Engine.FleetBoardTaskCommandAdapter(board)),
            new OcFleet.Engine.BoardDetailQueryHandler(new OcFleet.Engine.FleetBoardDetailReadAdapter(board)));
    }

    private sealed class FakeWritePort : IBoardWritePort
    {
        public List<string> Calls { get; } = [];

        public FleetTask Result { get; } = new()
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

        public FleetTask AddTask(AddTaskRequest request)
        {
            Calls.Add($"AddTask:{request.Title}");
            return Result;
        }

        public FleetTask UpdateTask(string taskId, UpdateTaskRequest request)
        {
            Calls.Add($"UpdateTask:{taskId}:{request.Title}");
            return Result;
        }

        public FleetTask Refine(string taskId, bool ready, string actor, UpdateTaskRequest changes)
        {
            Calls.Add($"Refine:{taskId}:{ready}:{actor}:{changes.Acceptance}");
            return Result;
        }

        public FleetTask? ClaimNext(string owner, string? session, int? leaseMinutes)
        {
            Calls.Add($"ClaimNext:{owner}:{session}:{leaseMinutes}");
            return Result;
        }

        public FleetTask Claim(string taskId, string owner, string? session, int? leaseMinutes)
        {
            Calls.Add($"Claim:{taskId}:{owner}:{session}:{leaseMinutes}");
            return Result;
        }

        public FleetTask Submit(
            string taskId,
            string summary,
            string? head,
            string evidence,
            IReadOnlyList<string> tests)
        {
            Calls.Add($"Submit:{taskId}:{summary}:{head}:{evidence}:{string.Join("|", tests)}");
            return Result;
        }

        public FleetTask Finish(string taskId, string summary, string? degradedReview, bool force)
        {
            Calls.Add($"Finish:{taskId}:{summary}:{degradedReview}:{force}");
            return Result;
        }

        public FleetTask Archive(string taskId, string reason, string actor)
        {
            Calls.Add($"Archive:{taskId}:{reason}:{actor}");
            return Result;
        }

        public FleetTask Block(string taskId, string reason, string actor)
        {
            Calls.Add($"Block:{taskId}:{reason}:{actor}");
            return Result;
        }
    }

    private sealed class TempRepo : IDisposable
    {
        public TempRepo()
        {
            Root = Path.Combine(
                Path.GetTempPath(),
                "oc-fleet-command-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            GitRunner.Ensure(Root, "init", "-q", "--initial-branch=main");
            GitRunner.Ensure(Root, "config", "user.email", "fleet@example.test");
            GitRunner.Ensure(Root, "config", "user.name", "Fleet Test");
            GitRunner.Ensure(Root, "config", "commit.gpgsign", "false");
            File.WriteAllText(Path.Combine(Root, "README.md"), "test\n");
            GitRunner.Ensure(Root, "add", "README.md");
            GitRunner.Ensure(Root, "-c", "commit.gpgsign=false", "commit", "-q", "-m", "initial");
            _ = FleetInitializer.Initialize(Root, TestClocks.Real(), new SystemGitProbe(), TestFiles.FileSystem);
            TddGateSwitch.Off(Root);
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
