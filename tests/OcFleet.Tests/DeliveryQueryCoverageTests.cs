using System.Reflection;
using OcFleet.Core;
using OcFleet.Engine;
using TaskStatus = OcFleet.Core.TaskStatus;

namespace OcFleet.Tests;

/// <summary>
/// Tests in this suite are split by kind:
/// - state-based unit tests pin the read-only shape of the delivery read port;
/// - collaboration tests use recording ports to prove each handler forwards to
///   exactly one side of the split;
/// - a contract test exercises the real <see cref="FleetDeliveries"/> adapter so
///   delivery status and list return the persisted values clients rely on.
/// </summary>
public sealed class DeliveryQueryCoverageTests
{
    [Fact]
    public void StatusReturnsReadModelAndForwardsTaskId()
    {
        // Arrange
        DeliveryRecord record = DeliveryRecordFor("T-0001");
        var port = new FakeReadPort { Delivery = record };
        var handler = new DeliveryQueryHandler(port);

        // Act
        DeliveryStatusReadModel model = handler.Status("T-0001");

        // Assert
        Assert.Same(record, model.Delivery);
        Assert.Equal("T-0001", port.TaskId);
    }

    [Fact]
    public void ListReturnsEveryPersistedDelivery()
    {
        // Arrange
        DeliveryRecord[] records = new[] { DeliveryRecordFor("T-0001"), DeliveryRecordFor("T-0002") };
        var port = new FakeReadPort { Deliveries = records };
        var handler = new DeliveryQueryHandler(port);

        // Act
        DeliveryListReadModel model = handler.List();

        // Assert
        Assert.Same(records, model.Deliveries);
    }

    [Fact]
    public void StatusQueryDoesNotCreateDeliveryState()
    {
        // Arrange
        using var temp = new TempDir();
        var handler = new DeliveryQueryHandler(new FleetDeliveries(temp.Root, TestClocks.Real(), TestFiles.FileSystem));

        // Act
        DeliveryStatusReadModel model = handler.Status("T-0001");

        // Assert
        Assert.Null(model.Delivery);
        Assert.False(File.Exists(FleetRoot.DeliveriesPath(temp.Root)));
    }

    [Fact]
    public void ReadPortExposesOnlyReadOperations()
    {
        // Arrange
        MethodInfo[] methods = typeof(IDeliveryReadPort).GetMethods();

        // Act
        MethodInfo[] nonReadMethods = methods
            .Where(method => !method.Name.StartsWith("Read", StringComparison.Ordinal))
            .ToArray();

        // Assert
        Assert.NotEmpty(methods);
        Assert.Empty(nonReadMethods);
    }

    [Fact]
    public void QueryHandlerDependsOnlyOnReadPort()
    {
        // Arrange
        ConstructorInfo constructor = typeof(DeliveryQueryHandler).GetConstructors().Single();

        // Act
        Type[] parameterTypes = constructor.GetParameters()
            .Select(parameter => parameter.ParameterType)
            .ToArray();

        // Assert
        Assert.Equal([typeof(IDeliveryReadPort)], parameterTypes);
    }

    [Fact]
    public void StateCommandHandlerSaveDelegatesToWritePort()
    {
        // Arrange
        DeliveryRecord record = DeliveryRecordFor("T-0004");
        var port = new FakeWritePort();
        var handler = new DeliveryStateCommandHandler(port);

        // Act
        DeliveryRecord saved = handler.Save(record);

        // Assert
        Assert.Same(record, saved);
        Assert.Same(record, port.Saved);
    }

    [Fact]
    public void StateCommandHandlerUpdateDelegatesTheChange()
    {
        // Arrange
        var port = new FakeWritePort();
        var handler = new DeliveryStateCommandHandler(port);

        // Act
        DeliveryRecord updated = handler.Update("T-0005", record => record with { Branch = "renamed" });

        // Assert
        Assert.Equal("T-0005", port.UpdatedTaskId);
        Assert.Equal("renamed", updated.Branch);
    }

    [Fact]
    public void RealStoreServesStatusAndListThroughTheQueryHandler()
    {
        // Arrange
        using var temp = new TempDir();
        var store = new FleetDeliveries(temp.Root, TestClocks.Real(), TestFiles.FileSystem);
        DeliveryRecord record = DeliveryRecordFor("T-0006");
        _ = store.Save(record);
        var handler = new DeliveryQueryHandler(store);

        // Act
        DeliveryStatusReadModel status = handler.Status("T-0006");
        DeliveryListReadModel list = handler.List();

        // Assert
        Assert.Equal(record, status.Delivery);
        Assert.Single(list.Deliveries);
        Assert.Equal("T-0006", list.Deliveries[0].TaskId);
    }

    [Fact]
    public void DeliveryCommandHandlerDeliverDelegatesToCommandPort()
    {
        // Arrange
        var port = new FakeCommandPort();
        var handler = new DeliveryCommandHandler(port);

        // Act
        DeliveryRecord record = handler.Deliver("T-0001", "worker");

        // Assert
        Assert.Same(port.Delivered, record);
        Assert.Equal(("T-0001", "worker"), port.DeliverCall);
    }

    [Fact]
    public void DeliveryCommandHandlerRefreshDelegatesToCommandPort()
    {
        // Arrange
        var port = new FakeCommandPort();
        var handler = new DeliveryCommandHandler(port);

        // Act
        DeliveryRecord record = handler.RefreshDelivery("T-0002", "worker");

        // Assert
        Assert.Same(port.Refreshed, record);
        Assert.Equal(("T-0002", "worker"), port.RefreshCall);
    }

    [Fact]
    public void DeliveryCommandHandlerRecordReviewDelegatesToCommandPort()
    {
        // Arrange
        var port = new FakeCommandPort();
        var handler = new DeliveryCommandHandler(port);

        // Act
        DeliveryRecord record = handler.RecordDeliveryReview(
            "T-0003",
            ReviewVerdict.Approve,
            "reviewer",
            "looks good",
            "worker");

        // Assert
        Assert.Same(port.Reviewed, record);
        Assert.Equal("T-0003", port.ReviewCall.TaskId);
        Assert.Equal(ReviewVerdict.Approve, port.ReviewCall.Verdict);
        Assert.Equal("reviewer", port.ReviewCall.Reviewer);
        Assert.Equal("looks good", port.ReviewCall.Summary);
        Assert.Equal("worker", port.ReviewCall.Actor);
    }

    [Fact]
    public void DeliveryCommandHandlerMergeDelegatesToCommandPort()
    {
        // Arrange
        var port = new FakeCommandPort();
        var handler = new DeliveryCommandHandler(port);

        // Act
        FleetTask task = handler.MergeDelivery("T-0004", "worker");

        // Assert
        Assert.Same(port.Merged, task);
        Assert.Equal(("T-0004", "worker"), port.MergeCall);
    }

    [Fact]
    public void CommandHandlerDependsOnlyOnCommandPort()
    {
        // Arrange
        ConstructorInfo constructor = typeof(DeliveryCommandHandler).GetConstructors().Single();

        // Act
        Type[] parameterTypes = constructor.GetParameters()
            .Select(parameter => parameter.ParameterType)
            .ToArray();

        // Assert
        Assert.Equal([typeof(IDeliveryCommandPort)], parameterTypes);
    }

    private static DeliveryRecord DeliveryRecordFor(string taskId) => new()
    {
        TaskId = taskId,
        Branch = $"fleet/{taskId}",
        HeadSha = "head",
        UpdatedAt = "2026-01-01T00:00:00Z",
    };

    private sealed class FakeReadPort : IDeliveryReadPort
    {
        public DeliveryRecord? Delivery { get; init; }

        public IReadOnlyList<DeliveryRecord> Deliveries { get; init; } = [];

        public string? TaskId { get; private set; }

        public DeliveryRecord? ReadDelivery(string taskId)
        {
            TaskId = taskId;
            return Delivery;
        }

        public IReadOnlyList<DeliveryRecord> ReadDeliveries() => Deliveries;
    }

    private sealed class FakeWritePort : IDeliveryWritePort
    {
        public DeliveryRecord? Saved { get; private set; }

        public string? UpdatedTaskId { get; private set; }

        public DeliveryRecord SaveDelivery(DeliveryRecord record)
        {
            Saved = record;
            return record;
        }

        public DeliveryRecord UpdateDelivery(
            string taskId,
            Func<DeliveryRecord, DeliveryRecord> change)
        {
            UpdatedTaskId = taskId;
            Saved = change(DeliveryRecordFor(taskId));
            return Saved;
        }
    }

    [Fact]
    public void EngineAdapterDeliverDelegatesToCommandHandler()
    {
        // Arrange
        using var temp = new TempDir();
        _ = FleetInitializer.Initialize(temp.Root, TestClocks.Real(), new SystemGitProbe(), TestFiles.FileSystem);
        FleetBoard board = TestBoards.Open(temp.Root);
        var port = new FakeCommandPort();
        FleetBoardAdapter adapter = EngineAdapter(board, port, new FakeReadPort());

        // Act
        DeliveryRecord record = adapter.Deliver("T-0001", "worker");

        // Assert
        Assert.Same(port.Delivered, record);
        Assert.Equal(("T-0001", "worker"), port.DeliverCall);
    }

    // Test kind: collaboration through a recording command port.
    [Fact]
    public void EngineAdapterDeliverForwardsTheBaseBranchOverrideToTheCommandPort()
    {
        // Arrange
        using var temp = new TempDir();
        _ = FleetInitializer.Initialize(temp.Root, TestClocks.Real(), new SystemGitProbe(), TestFiles.FileSystem);
        FleetBoard board = TestBoards.Open(temp.Root);
        var port = new FakeCommandPort();
        FleetBoardAdapter adapter = EngineAdapter(board, port, new FakeReadPort());

        // Act
        _ = adapter.Deliver("T-0001", "worker", null, "main");

        // Assert
        Assert.Equal("main", port.DeliverBase);
    }

    [Fact]
    public void EngineAdapterRefreshDeliveryDelegatesToCommandHandler()
    {
        // Arrange
        using var temp = new TempDir();
        _ = FleetInitializer.Initialize(temp.Root, TestClocks.Real(), new SystemGitProbe(), TestFiles.FileSystem);
        FleetBoard board = TestBoards.Open(temp.Root);
        var port = new FakeCommandPort();
        FleetBoardAdapter adapter = EngineAdapter(board, port, new FakeReadPort());

        // Act
        DeliveryRecord record = adapter.RefreshDelivery("T-0002", "worker");

        // Assert
        Assert.Same(port.Refreshed, record);
        Assert.Equal(("T-0002", "worker"), port.RefreshCall);
    }

    [Fact]
    public void EngineAdapterRecordDeliveryReviewDelegatesToCommandHandler()
    {
        // Arrange
        using var temp = new TempDir();
        _ = FleetInitializer.Initialize(temp.Root, TestClocks.Real(), new SystemGitProbe(), TestFiles.FileSystem);
        FleetBoard board = TestBoards.Open(temp.Root);
        var port = new FakeCommandPort();
        FleetBoardAdapter adapter = EngineAdapter(board, port, new FakeReadPort());

        // Act
        DeliveryRecord record = adapter.RecordDeliveryReview(
            "T-0003",
            ReviewVerdict.Block,
            "reviewer",
            "notes",
            "worker");

        // Assert
        Assert.Same(port.Reviewed, record);
        Assert.Equal(
            ("T-0003", ReviewVerdict.Block, "reviewer", "notes", "worker"),
            port.ReviewCall);
    }

    [Fact]
    public void EngineAdapterMergeDeliveryDelegatesToCommandHandler()
    {
        // Arrange
        using var temp = new TempDir();
        _ = FleetInitializer.Initialize(temp.Root, TestClocks.Real(), new SystemGitProbe(), TestFiles.FileSystem);
        FleetBoard board = TestBoards.Open(temp.Root);
        var port = new FakeCommandPort();
        FleetBoardAdapter adapter = EngineAdapter(board, port, new FakeReadPort());

        // Act
        FleetTask task = adapter.MergeDelivery("T-0004", "worker");

        // Assert
        Assert.Same(port.Merged, task);
        Assert.Equal(("T-0004", "worker"), port.MergeCall);
    }

    [Fact]
    public void EngineAdapterDeliveryStatusDelegatesToQueryHandler()
    {
        // Arrange
        using var temp = new TempDir();
        _ = FleetInitializer.Initialize(temp.Root, TestClocks.Real(), new SystemGitProbe(), TestFiles.FileSystem);
        FleetBoard board = TestBoards.Open(temp.Root);
        DeliveryRecord record = DeliveryRecordFor("T-0001");
        var reads = new FakeReadPort { Delivery = record };
        FleetBoardAdapter adapter = EngineAdapter(board, new FakeCommandPort(), reads);

        // Act
        DeliveryStatusReadModel model = adapter.DeliveryStatus("T-0001");

        // Assert
        Assert.Same(record, model.Delivery);
        Assert.Equal("T-0001", reads.TaskId);
    }

    [Fact]
    public void EngineAdapterDeliveryListDelegatesToQueryHandler()
    {
        // Arrange
        using var temp = new TempDir();
        _ = FleetInitializer.Initialize(temp.Root, TestClocks.Real(), new SystemGitProbe(), TestFiles.FileSystem);
        FleetBoard board = TestBoards.Open(temp.Root);
        DeliveryRecord[] records = new[] { DeliveryRecordFor("T-0001"), DeliveryRecordFor("T-0002") };
        var reads = new FakeReadPort { Deliveries = records };
        FleetBoardAdapter adapter = EngineAdapter(board, new FakeCommandPort(), reads);

        // Act
        DeliveryListReadModel model = adapter.DeliveryList();

        // Assert
        Assert.Same(records, model.Deliveries);
    }

    [Fact]
    public void BoardUsesInjectedDeliveryQueryHandler()
    {
        // Arrange
        using var temp = new TempDir();
        _ = FleetInitializer.Initialize(temp.Root, TestClocks.Real(), new SystemGitProbe(), TestFiles.FileSystem);
        DeliveryRecord record = DeliveryRecordFor("T-0001");
        var read = new FakeReadPort { Delivery = record };
        var board = new FleetBoard(
            temp.Root,
            new SqliteBoardStore(temp.Root),
            TestClocks.Real(),
            FleetConfig.Load(temp.Root, TestFiles.FileSystem),
            new FileSystemAttachmentStore(temp.Root),
            new SystemDeliveryProcess(TestProcesses.Runner(), new SystemGitProbe()),
            TestProcesses.Runner(),
            new DeliveryQueryHandler(read),
            new DeliveryStateCommandHandler(new FakeWritePort()),
            new SystemGitProbe(),
            TestFiles.FileSystem);
        FleetTask task = board.AddTask(new AddTaskRequest { Title = "injected delivery" });

        // Act
        FleetTask loaded = board.GetTask(task.Id);

        // Assert
        Assert.Same(record, loaded.Delivery);
    }

    private static OcFleet.Engine.FleetBoardAdapter EngineAdapter(
        FleetBoard board,
        IDeliveryCommandPort commands,
        IDeliveryReadPort reads) =>
        new(
            board,
            new BoardQueryHandler(new FleetBoardReadAdapter(board)),
            new BoardCommandHandler(new FleetBoardWriteAdapter(board)),
            new DeliveryCommandHandler(commands),
            new DeliveryQueryHandler(reads),
            new OcFleet.Engine.BoardTaskCommandHandler(new OcFleet.Engine.FleetBoardTaskCommandAdapter(board)),
            new OcFleet.Engine.BoardDetailQueryHandler(new OcFleet.Engine.FleetBoardDetailReadAdapter(board)));

    private sealed class FakeCommandPort : IDeliveryCommandPort
    {
        public DeliveryRecord Delivered { get; } = DeliveryRecordFor("T-0001");

        public DeliveryRecord Refreshed { get; } = DeliveryRecordFor("T-0002");

        public DeliveryRecord Reviewed { get; } = DeliveryRecordFor("T-0003");

        public FleetTask Merged { get; } = TaskFor("T-0004");

        private static FleetTask TaskFor(string taskId) => new()
        {
            Id = taskId,
            Title = taskId,
            Status = TaskStatus.Done,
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


        public (string TaskId, string Actor) DeliverCall { get; private set; }

        public (string TaskId, string Actor) RefreshCall { get; private set; }

        public (string TaskId, ReviewVerdict Verdict, string Reviewer, string Summary, string Actor)
            ReviewCall
        { get; private set; }

        public (string TaskId, string Actor) MergeCall { get; private set; }

        public string? DeliverBase { get; private set; }

        public DeliveryRecord Deliver(
            string taskId,
            string actor,
            string? body = null,
            string? baseBranchOverride = null)
        {
            DeliverCall = (taskId, actor);
            DeliverBase = baseBranchOverride;
            return Delivered;
        }

        public DeliveryRecord RefreshDelivery(string taskId, string actor)
        {
            RefreshCall = (taskId, actor);
            return Refreshed;
        }

        public DeliveryRecord RecordDeliveryReview(
            string taskId,
            ReviewVerdict verdict,
            string reviewer,
            string summary,
            string actor)
        {
            ReviewCall = (taskId, verdict, reviewer, summary, actor);
            return Reviewed;
        }

        public FleetTask MergeDelivery(string taskId, string actor)
        {
            MergeCall = (taskId, actor);
            return Merged;
        }
    }

    private sealed class TempDir : IDisposable
    {
        public TempDir()
        {
            Root = Path.Combine(
                Path.GetTempPath(),
                "oc-fleet-delivery-query-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            GitRunner.Ensure(Root, "init", "-q", "--initial-branch=main");
            GitRunner.Ensure(Root, "config", "user.email", "fleet@example.test");
            GitRunner.Ensure(Root, "config", "user.name", "Fleet Test");
            GitRunner.Ensure(Root, "config", "commit.gpgsign", "false");
            File.WriteAllText(Path.Combine(Root, "README.md"), "test\n");
            GitRunner.Ensure(Root, "add", "README.md");
            GitRunner.Ensure(Root, "-c", "commit.gpgsign=false", "commit", "-q", "-m", "initial");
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
                // A leftover temporary directory is harmless.
            }
            catch (UnauthorizedAccessException)
            {
                // A leftover temporary directory is harmless.
            }
        }
    }
}
