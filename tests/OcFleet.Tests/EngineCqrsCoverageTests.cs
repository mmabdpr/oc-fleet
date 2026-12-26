using System.Text.Json;
using OcFleet.Core;
using OcFleet.Engine;
using TaskStatus = OcFleet.Core.TaskStatus;

namespace OcFleet.Tests;

/// <summary>
/// Tests in this suite are split by kind:
/// - collaboration tests inject recording query and command ports into the
///   real dispatch facade and prove each engine command reaches exactly one
///   port method;
/// - contract tests open the production composition root over a real SQLite
///   board and assert the read/write behavior clients rely on;
/// - the read and write cases together prove query dispatch never touches a
///   write port and command dispatch never touches a query port.
/// </summary>
public sealed class EngineCqrsCoverageTests
{
    [Theory]
    [InlineData("list", "read", "ReadTasks")]
    [InlineData("show", "read", "ReadTask")]
    [InlineData("status", "read", "ReadStatus")]
    [InlineData("board-tasks", "read", "ReadBoardCards")]
    [InlineData("render", "read", "ReadStatus,ReadBoardCards")]
    [InlineData("attachments", "detail", "ReadAttachments")]
    [InlineData("attachment", "detail", "ReadAttachment")]
    [InlineData("attachment-content", "detail", "ReadAttachmentContent")]
    [InlineData("assumptions", "detail", "ReadAssumptions")]
    [InlineData("quota-waiting", "detail", "ReadQuotaWaiting")]
    [InlineData("stats", "detail", "ReadStats")]
    [InlineData("delivery-status", "delivery", "ReadDelivery")]
    [InlineData("delivery-list", "delivery", "ReadDeliveries")]
    public void ReadDispatchRoutesToQueryHandlersAndNeverReachesWritePorts(
        string command,
        string expected,
        string expectedCalls)
    {
        // Arrange
        using var repo = new TempRepo();
        FleetBoard board = TestBoards.Open(repo.Root);
        var read = new RecordingReadPort();
        var details = new RecordingDetailReadPort();
        var deliveries = new RecordingDeliveryReadPort();
        var writes = new RecordingWritePort();
        var taskWrites = new RecordingTaskCommandPort();
        var deliveryWrites = new RecordingDeliveryCommandPort();
        var adapter = new OcFleet.Engine.FleetBoardAdapter(
            board,
            new BoardQueryHandler(read),
            new BoardCommandHandler(writes),
            new DeliveryCommandHandler(deliveryWrites),
            new DeliveryQueryHandler(deliveries),
            new BoardTaskCommandHandler(taskWrites),
            new BoardDetailQueryHandler(details));

        // Act
        RunRead(adapter, command);

        // Assert
        var calls = expectedCalls.Split(',');
        if (expected == "read")
        {
            Assert.Equal(calls, read.Calls);
            Assert.Empty(details.Calls);
            Assert.Empty(deliveries.Calls);
        }
        else if (expected == "detail")
        {
            Assert.Equal(calls, details.Calls);
            Assert.Empty(read.Calls);
            Assert.Empty(deliveries.Calls);
        }
        else
        {
            Assert.Equal(calls, deliveries.Calls);
            Assert.Empty(read.Calls);
            Assert.Empty(details.Calls);
        }

        Assert.Empty(writes.Calls);
        Assert.Empty(taskWrites.Calls);
        Assert.Empty(deliveryWrites.Calls);
    }

    [Theory]
    [InlineData("add", "write", "AddTask")]
    [InlineData("refine", "write", "Refine")]
    [InlineData("claim-next", "write", "ClaimNext")]
    [InlineData("claim", "write", "Claim")]
    [InlineData("submit", "write", "Submit")]
    [InlineData("finish", "write", "Finish")]
    [InlineData("block", "write", "Block")]
    [InlineData("archive", "write", "Archive")]
    [InlineData("dep", "task", "AddDependency")]
    [InlineData("attach", "task", "AttachSession")]
    [InlineData("attach-file", "task", "AddAttachment")]
    [InlineData("remove-attachment", "task", "RemoveAttachment")]
    [InlineData("heartbeat", "task", "Heartbeat")]
    [InlineData("record-tdd", "task", "RecordTdd")]
    [InlineData("checkpoint", "task", "Checkpoint")]
    [InlineData("handoff", "task", "Handoff")]
    [InlineData("review", "task", "RecordReview")]
    [InlineData("verify", "task", "RecordVerification")]
    [InlineData("integrate", "task", "Integrate")]
    [InlineData("gc", "task", "GarbageCollect")]
    [InlineData("cancel", "task", "CancelTask")]
    [InlineData("unblock", "task", "Unblock")]
    [InlineData("quota-wait", "task", "WaitForQuota")]
    [InlineData("quota-resume", "task", "ResumeFromQuota")]
    [InlineData("retry", "task", "Retry")]
    [InlineData("recover", "task", "Recover")]
    [InlineData("assume", "task", "AddAssumption")]
    [InlineData("restore", "task", "RestoreTask")]
    [InlineData("deliver", "delivery", "Deliver")]
    [InlineData("refresh-delivery", "delivery", "RefreshDelivery")]
    [InlineData("record-delivery-review", "delivery", "RecordDeliveryReview")]
    [InlineData("merge-delivery", "delivery", "MergeDelivery")]
    public void CommandDispatchRoutesToCommandHandlersAndNeverReachesQueryHandlers(
        string command,
        string expected,
        string expectedCall)
    {
        // Arrange
        using var repo = new TempRepo();
        FleetBoard board = TestBoards.Open(repo.Root);
        var read = new RecordingReadPort();
        var details = new RecordingDetailReadPort();
        var deliveries = new RecordingDeliveryReadPort();
        var writes = new RecordingWritePort();
        var taskWrites = new RecordingTaskCommandPort();
        var deliveryWrites = new RecordingDeliveryCommandPort();
        var adapter = new OcFleet.Engine.FleetBoardAdapter(
            board,
            new BoardQueryHandler(read),
            new BoardCommandHandler(writes),
            new DeliveryCommandHandler(deliveryWrites),
            new DeliveryQueryHandler(deliveries),
            new BoardTaskCommandHandler(taskWrites),
            new BoardDetailQueryHandler(details));

        // Act
        RunCommand(adapter, command);

        // Assert
        if (expected == "write")
        {
            Assert.Equal([expectedCall], writes.Calls);
            Assert.Empty(taskWrites.Calls);
            Assert.Empty(deliveryWrites.Calls);
        }
        else if (expected == "task")
        {
            Assert.Equal([expectedCall], taskWrites.Calls);
            Assert.Empty(writes.Calls);
            Assert.Empty(deliveryWrites.Calls);
        }
        else
        {
            Assert.Equal([expectedCall], deliveryWrites.Calls);
            Assert.Empty(writes.Calls);
            Assert.Empty(taskWrites.Calls);
        }

        Assert.Empty(read.Calls);
        Assert.Empty(details.Calls);
        Assert.Empty(deliveries.Calls);
    }

    // Test kind: collaboration test.
    [Fact]
    public void TagFilterReachesTheReadPortAndNoWritePort()
    {
        using var repo = new TempRepo();
        (FleetBoardAdapter? adapter, RecordingReadPort? read, RecordingWritePort? writes, RecordingTaskCommandPort? taskWrites) = TagAdapter(repo);

        _ = adapter.ListTasks(null, false, null, false, null, "web");

        Assert.Equal("web", read.TagFilter);
        Assert.Equal([nameof(RecordingReadPort.ReadTasks)], read.Calls);
        Assert.Empty(writes.Calls);
        Assert.Empty(taskWrites.Calls);
    }

    // Test kind: collaboration test.
    [Fact]
    public void TaggedAddReachesTheWritePortAndNoReadPort()
    {
        using var repo = new TempRepo();
        (FleetBoardAdapter? adapter, RecordingReadPort? read, RecordingWritePort? writes, RecordingTaskCommandPort? taskWrites) = TagAdapter(repo);

        _ = adapter.AddTask(new AddTaskRequest { Title = "t", Tags = ["a", "b"] });

        Assert.Equal(["a", "b"], writes.LastAdd!.Tags!);
        Assert.Equal([nameof(RecordingWritePort.AddTask)], writes.Calls);
        Assert.Empty(read.Calls);
        Assert.Empty(taskWrites.Calls);
    }

    // Test kind: collaboration test.
    [Fact]
    public void TaggedRefineReachesTheWritePortAndNoReadPort()
    {
        using var repo = new TempRepo();
        (FleetBoardAdapter? adapter, RecordingReadPort? read, RecordingWritePort? writes, RecordingTaskCommandPort? taskWrites) = TagAdapter(repo);

        _ = adapter.Refine("T-0001", true, "actor", new UpdateTaskRequest { Tags = [] });

        Assert.Empty(writes.LastRefine!.Tags!);
        Assert.Equal([nameof(RecordingWritePort.Refine)], writes.Calls);
        Assert.Empty(read.Calls);
        Assert.Empty(taskWrites.Calls);
    }

    // Test kind: collaboration test.
    [Fact]
    public void CompositionRootRoutesExportThroughTheReadOnlyBackupPort()
    {
        // Arrange
        var source = new RecordingBackupSource
        {
            Entries =
            [
                new BackupArchiveEntry("config.json", "{}"u8.ToArray()),
                new BackupArchiveEntry("rules.json", "rules"u8.ToArray()),
            ],
        };
        var snapshots = new RecordingBoardSnapshotPort();
        var attachments = new RecordingBackupAttachmentReader();
        var writer = new RecordingBackupArchiveWriter();
        var port = new FleetBackupPort(
            new ExportFleetHandler(source, snapshots, attachments),
            writer,
            "/repo");

        // Act
        ExportFleetResult result = port.Export("/exports/fleet.zip", includeConfig: true);

        // Assert
        Assert.Equal("/exports/fleet.zip", result.Archive);
        Assert.True(result.IncludesConfig);
        Assert.Equal([FleetBackupFormat.ConfigWarning], result.Warnings);
        Assert.Equal([("/repo", true)], source.Calls);
        Assert.Equal(["/repo"], snapshots.Calls);
        Assert.Equal(["/repo"], attachments.Calls.Select(call => call.Root));
        Assert.Equal(snapshots.Bytes, Assert.Single(attachments.Calls).Snapshot);
        (string Destination, ExportFleetPlan Plan) write = Assert.Single(writer.Calls);
        Assert.Equal("/exports/fleet.zip", write.Destination);
        Assert.Equal(result.Entries, write.Plan.Manifest.Entries);
    }

    // Test kind: collaboration test.
    [Fact]
    public void CompositionRootRoutesImportThroughTheCommandImportPort()
    {
        // Arrange
        var reader = new RecordingImportArchiveReader();
        var target = new RecordingImportTarget();
        var lockPort = new RecordingImportLock();
        var handler = new ImportFleetHandler(
            reader,
            new BackupArchiveValidator(),
            new RecordingStagedBoardValidator(),
            target,
            lockPort);
        var port = new FleetImportPort(handler, "/repo");

        // Act
        ImportFleetResult result = port.Import("/imports/fleet.zip");

        // Assert
        Assert.Equal("/imports/fleet.zip", result.Archive);
        Assert.Equal(FleetBackupFormat.Schema, result.Schema);
        Assert.Equal(["/imports/fleet.zip"], reader.Reads);
        Assert.Equal(["/repo"], target.Inspected);
        Assert.Equal(["/repo"], target.AppliedRoots);
        Assert.Equal(1, lockPort.Released);
    }

    [Fact]
    public void CompositionRootRoutesCommandThroughCommandHandler()
    {
        // Arrange
        using var repo = new TempRepo();
        IEngineBoard? board = new OcFleet.Engine.FleetBoardSource(
            new FleetRootPaths(TestFiles.FileSystem),
            TestBoards.Source(new SystemGitProbe()),
            TestClocks.Real(), TestFiles.FileSystem, new SystemGitProbe()).Open(repo.Root);

        // Act
        FleetTask created = board!.AddTask(new AddTaskRequest
        {
            Title = "Contract task",
            Acceptance = "done",
            Ready = true,
        });

        // Assert
        Assert.Equal("Contract task", created.Title);
        Assert.Contains(created.Id, board.ListTasks(null, false, null, false, null).Select(task => task.Id));
    }

    [Fact]
    public void CompositionRootRoutesStatusQueryThroughQueryHandler()
    {
        // Arrange
        using var repo = new TempRepo();
        IEngineBoard? board = new OcFleet.Engine.FleetBoardSource(
            new FleetRootPaths(TestFiles.FileSystem),
            TestBoards.Source(new SystemGitProbe()),
            TestClocks.Real(), TestFiles.FileSystem, new SystemGitProbe()).Open(repo.Root);

        // Act
        BoardStatus status = board!.StatusSummary();

        // Assert
        Assert.Equal(repo.Root, status.Root);
        Assert.Equal(0, status.Counts.Ready);
    }

    private static (OcFleet.Engine.FleetBoardAdapter Adapter, RecordingReadPort Read, RecordingWritePort Writes, RecordingTaskCommandPort TaskWrites) TagAdapter(TempRepo repo)
    {
        FleetBoard board = TestBoards.Open(repo.Root);
        var read = new RecordingReadPort();
        var writes = new RecordingWritePort();
        var taskWrites = new RecordingTaskCommandPort();
        var adapter = new OcFleet.Engine.FleetBoardAdapter(
            board,
            new BoardQueryHandler(read),
            new BoardCommandHandler(writes),
            new DeliveryCommandHandler(new RecordingDeliveryCommandPort()),
            new DeliveryQueryHandler(new RecordingDeliveryReadPort()),
            new BoardTaskCommandHandler(taskWrites),
            new BoardDetailQueryHandler(new RecordingDetailReadPort()));
        return (adapter, read, writes, taskWrites);
    }

    private static void RunRead(OcFleet.Engine.FleetBoardAdapter board, string command)
    {
        if (TryRunCoreRead(board, command))
        {
            return;
        }

        if (TryRunDetailRead(board, command))
        {
            return;
        }

        if (TryRunDeliveryRead(board, command))
        {
            return;
        }

        throw new InvalidOperationException($"unknown read command {command}");
    }

    private static bool TryRunCoreRead(OcFleet.Engine.FleetBoardAdapter board, string command)
    {
        switch (command)
        {
            case "list":
                _ = board.ListTasks(TaskStatus.Ready, ready: true, limit: 10, includeArchived: true, offset: 2);
                return true;
            case "show":
                _ = board.GetTask("T-0001", includeReviews: true, includeAttachments: true);
                return true;
            case "status":
                _ = board.StatusSummary();
                return true;
            case "board-tasks":
                _ = board.BoardTasks();
                return true;
            case "render":
                _ = board.Render("text");
                return true;
            default:
                return false;
        }
    }

    private static bool TryRunDetailRead(OcFleet.Engine.FleetBoardAdapter board, string command)
    {
        switch (command)
        {
            case "attachments":
                _ = board.ListAttachments("T-0001");
                return true;
            case "attachment":
                _ = board.GetAttachment("T-0001", "A-1");
                return true;
            case "attachment-content":
                _ = board.OpenAttachment("T-0001", "A-1");
                return true;
            case "assumptions":
                _ = board.ListAssumptions();
                return true;
            case "quota-waiting":
                _ = board.QuotaWaiting();
                return true;
            case "stats":
                _ = board.Stats();
                return true;
            default:
                return false;
        }
    }

    private static bool TryRunDeliveryRead(OcFleet.Engine.FleetBoardAdapter board, string command)
    {
        switch (command)
        {
            case "delivery-status":
                _ = board.DeliveryStatus("T-0001");
                return true;
            case "delivery-list":
                _ = board.DeliveryList();
                return true;
            default:
                return false;
        }
    }

    private static void RunCommand(OcFleet.Engine.FleetBoardAdapter board, string command)
    {
        if (TryRunTaskCreationCommand(board, command))
        {
            return;
        }

        if (TryRunTaskAssociationCommand(board, command))
        {
            return;
        }

        if (TryRunTaskProgressCommand(board, command))
        {
            return;
        }

        if (TryRunTaskRecoveryCommand(board, command))
        {
            return;
        }

        if (TryRunRestoreAndDeliveryCommand(board, command))
        {
            return;
        }

        throw new InvalidOperationException($"unknown command {command}");
    }

    private static bool TryRunTaskCreationCommand(OcFleet.Engine.FleetBoardAdapter board, string command)
    {
        switch (command)
        {
            case "add":
                _ = board.AddTask(new AddTaskRequest { Title = "Task" });
                return true;
            case "refine":
                _ = board.Refine("T-0001", ready: true, "worker", new UpdateTaskRequest());
                return true;
            case "claim-next":
                _ = board.ClaimNext("worker", "session", 10);
                return true;
            case "claim":
                _ = board.ClaimTask("T-0001", "worker", "session", 10);
                return true;
            case "submit":
                _ = board.Submit("T-0001", "summary", "head", "evidence", ["test => ok"]);
                return true;
            case "finish":
                _ = board.Finish("T-0001", "summary", degradedReview: null, force: false);
                return true;
            default:
                return false;
        }
    }

    private static bool TryRunTaskAssociationCommand(OcFleet.Engine.FleetBoardAdapter board, string command)
    {
        switch (command)
        {
            case "block":
                _ = board.BlockTask("T-0001", "reason", "worker");
                return true;
            case "archive":
                _ = board.ArchiveTask("T-0001", "reason", "worker");
                return true;
            case "dep":
                _ = board.AddDependency("T-0001", "T-0000");
                return true;
            case "attach":
                _ = board.AttachSession("T-0001", "session");
                return true;
            case "attach-file":
                _ = board.AddAttachment(new AddAttachmentRequest
                {
                    TaskId = "T-0001",
                    FileName = "file.txt",
                    MediaType = "text/plain",
                    Content = [1, 2, 3],
                });
                return true;
            case "remove-attachment":
                board.RemoveAttachment("T-0001", "A-1", "worker");
                return true;
            case "heartbeat":
                _ = board.Heartbeat("T-0001", 10);
                return true;
            default:
                return false;
        }
    }

    private static bool TryRunTaskProgressCommand(OcFleet.Engine.FleetBoardAdapter board, string command)
    {
        switch (command)
        {
            case "record-tdd":
                _ = board.RecordTdd("T-0001", new TddRecordRequest { Kind = TddKind.Skip, Reason = "docs" });
                return true;
            case "checkpoint":
                _ = board.Checkpoint("T-0001", "note", "next", "worker", extendLease: true);
                return true;
            case "handoff":
                _ = board.Handoff("T-0001", "note", "next");
                return true;
            case "review":
                _ = board.RecordReview(
                    "T-0001",
                    "primary",
                    ReviewVerdict.Approve,
                    model: null,
                    "summary",
                    "findings",
                    "session");
                return true;
            case "verify":
                _ = board.RecordVerification("T-0001", VerificationStatus.Pass, "evidence", "session");
                return true;
            case "integrate":
                _ = board.Integrate(
                    ["T-0001"],
                    auto: false,
                    test: null,
                    promote: null,
                    createConflictTasks: true,
                    "worker");
                return true;
            case "gc":
                _ = board.GarbageCollect(force: false, dryRun: true, "worker");
                return true;
            default:
                return false;
        }
    }

    private static bool TryRunTaskRecoveryCommand(OcFleet.Engine.FleetBoardAdapter board, string command)
    {
        switch (command)
        {
            case "cancel":
                _ = board.CancelTask("T-0001", "reason", "worker");
                return true;
            case "unblock":
                _ = board.Unblock("T-0001", "worker");
                return true;
            case "quota-wait":
                _ = board.WaitForQuota("T-0001", "reviewer", "review", "exhausted", "worker");
                return true;
            case "quota-resume":
                _ = board.ResumeFromQuota("T-0001", "worker");
                return true;
            case "retry":
                _ = board.Retry("T-0001", "worker");
                return true;
            case "recover":
                _ = board.Recover("worker");
                return true;
            case "assume":
                _ = board.AddAssumption("text", "why", "T-0001", reversible: true, "worker");
                return true;
            default:
                return false;
        }
    }

    private static bool TryRunRestoreAndDeliveryCommand(OcFleet.Engine.FleetBoardAdapter board, string command)
    {
        switch (command)
        {
            case "restore":
                _ = board.RestoreTask("T-0001", "worker");
                return true;
            case "deliver":
                _ = board.Deliver("T-0001", "worker");
                return true;
            case "refresh-delivery":
                _ = board.RefreshDelivery("T-0001", "worker");
                return true;
            case "record-delivery-review":
                _ = board.RecordDeliveryReview(
                    "T-0001",
                    ReviewVerdict.Approve,
                    "reviewer",
                    "summary",
                    "worker");
                return true;
            case "merge-delivery":
                _ = board.MergeDelivery("T-0001", "worker");
                return true;
            default:
                return false;
        }
    }

    private static FleetTask MakeTask() => new()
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

    private static DeliveryRecord MakeDelivery() => new()
    {
        TaskId = "T-0001",
        Branch = "fleet/T-0001",
    };

    private static FleetAttachment MakeAttachment() => new()
    {
        Id = "A-1",
        TaskId = "T-0001",
        OriginalFileName = "file.txt",
        DisplayName = "file.txt",
        MediaType = "text/plain",
        ByteSize = 3,
        Sha256 = "hash",
        CreatedAt = "2026-01-01T00:00:00Z",
        StoragePath = ".fleet/attachments/T-0001/A-1",
    };

    private sealed class RecordingReadPort : IBoardReadPort
    {
        public List<string> Calls { get; } = [];

        public BoardStatus Status { get; } = new()
        {
            Root = "/repo",
            Counts = new StatusCounts(),
            Wip = new WipStatus(),
            GeneratedAt = "2026-01-01T00:00:00Z",
        };

        public IReadOnlyList<FleetTask> Tasks { get; } = [MakeTask()];
        public string? TagFilter { get; private set; }

        public FleetTask TaskValue { get; } = MakeTask();

        public IReadOnlyList<BoardTask> Cards { get; } = [];

        public BoardStatus ReadStatus()
        {
            Calls.Add(nameof(ReadStatus));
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
            Calls.Add(nameof(ReadTasks));
            TagFilter = tag;
            return Tasks;
        }

        public FleetTask ReadTask(string taskId, bool includeReviews, bool includeAttachments)
        {
            Calls.Add(nameof(ReadTask));
            return TaskValue;
        }

        public IReadOnlyList<BoardTask> ReadBoardCards()
        {
            Calls.Add(nameof(ReadBoardCards));
            return Cards;
        }
    }

    private sealed class RecordingDetailReadPort : IBoardDetailReadPort
    {
        public List<string> Calls { get; } = [];

        public StatsResult StatsValue { get; } = new() { Counts = new StatusCounts() };

        public IReadOnlyList<AssumptionRecord> Assumptions { get; } =
            [new AssumptionRecord { At = "2026-01-01T00:00:00Z", Text = "assumption" }];

        public IReadOnlyList<FleetAttachment> Attachments { get; } = [MakeAttachment()];

        public FleetAttachment AttachmentValue { get; } = MakeAttachment();

        public byte[] Content { get; } = [1, 2, 3];

        public StatsResult ReadStats()
        {
            Calls.Add(nameof(ReadStats));
            return StatsValue;
        }

        public IReadOnlyList<QuotaWaitingTask> ReadQuotaWaiting()
        {
            Calls.Add(nameof(ReadQuotaWaiting));
            return [];
        }

        public IReadOnlyList<AssumptionRecord> ReadAssumptions()
        {
            Calls.Add(nameof(ReadAssumptions));
            return Assumptions;
        }

        public IReadOnlyList<FleetAttachment> ReadAttachments(string id)
        {
            Calls.Add(nameof(ReadAttachments));
            return Attachments;
        }

        public FleetAttachment ReadAttachment(string id, string attachmentId)
        {
            Calls.Add(nameof(ReadAttachment));
            return AttachmentValue;
        }

        public byte[] ReadAttachmentContent(string id, string attachmentId)
        {
            Calls.Add(nameof(ReadAttachmentContent));
            return Content;
        }
    }

    private sealed class RecordingDeliveryReadPort : IDeliveryReadPort
    {
        public List<string> Calls { get; } = [];

        public DeliveryRecord Delivery { get; } = MakeDelivery();

        public DeliveryRecord? ReadDelivery(string taskId)
        {
            Calls.Add(nameof(ReadDelivery));
            return Delivery;
        }

        public IReadOnlyList<DeliveryRecord> ReadDeliveries()
        {
            Calls.Add(nameof(ReadDeliveries));
            return [Delivery];
        }
    }

    private sealed class RecordingWritePort : IBoardWritePort
    {
        public List<string> Calls { get; } = [];

        public FleetTask TaskValue { get; } = MakeTask();

        public AddTaskRequest? LastAdd { get; private set; }

        public UpdateTaskRequest? LastRefine { get; private set; }

        public FleetTask AddTask(AddTaskRequest request)
        {
            Calls.Add(nameof(AddTask));
            LastAdd = request;
            return TaskValue;
        }

        public FleetTask UpdateTask(string taskId, UpdateTaskRequest request)
        {
            Calls.Add(nameof(UpdateTask));
            return TaskValue;
        }

        public FleetTask Refine(string taskId, bool ready, string actor, UpdateTaskRequest changes)
        {
            Calls.Add(nameof(Refine));
            LastRefine = changes;
            return TaskValue;
        }

        public FleetTask? ClaimNext(string owner, string? session, int? leaseMinutes)
        {
            Calls.Add(nameof(ClaimNext));
            return TaskValue;
        }

        public FleetTask Claim(string taskId, string owner, string? session, int? leaseMinutes)
        {
            Calls.Add(nameof(Claim));
            return TaskValue;
        }

        public FleetTask Submit(
            string taskId,
            string summary,
            string? head,
            string evidence,
            IReadOnlyList<string> tests)
        {
            Calls.Add(nameof(Submit));
            return TaskValue;
        }

        public FleetTask Finish(string taskId, string summary, string? degradedReview, bool force)
        {
            Calls.Add(nameof(Finish));
            return TaskValue;
        }

        public FleetTask Archive(string taskId, string reason, string actor)
        {
            Calls.Add(nameof(Archive));
            return TaskValue;
        }

        public FleetTask Block(string taskId, string reason, string actor)
        {
            Calls.Add(nameof(Block));
            return TaskValue;
        }
    }

    private sealed class RecordingTaskCommandPort : OcFleet.Engine.IBoardTaskCommandPort
    {
        public List<string> Calls { get; } = [];

        public FleetTask TaskValue { get; } = MakeTask();

        public IntegrationResult Integration { get; } = new();

        public GcResult Gc { get; } = new();

        public IReadOnlyList<RecoveredTask> Recovered { get; } = [];
        public IReadOnlyList<RecoveredTask> DeadRecovered { get; } = [];

        public AssumptionRecord Assumption { get; } =
            new() { At = "2026-01-01T00:00:00Z", Text = "assumption" };

        public FleetAttachment Attachment { get; } = MakeAttachment();

        public FleetTask AddDependency(string id, string dependsOn)
        {
            Calls.Add(nameof(AddDependency));
            return TaskValue;
        }

        public FleetTask AttachSession(string id, string session)
        {
            Calls.Add(nameof(AttachSession));
            return TaskValue;
        }

        public FleetAttachment AddAttachment(AddAttachmentRequest request)
        {
            Calls.Add(nameof(AddAttachment));
            return Attachment;
        }

        public void RemoveAttachment(string id, string attachmentId, string actor) =>
            Calls.Add(nameof(RemoveAttachment));

        public FleetTask Heartbeat(string id, int? minutes)
        {
            Calls.Add(nameof(Heartbeat));
            return TaskValue;
        }

        public FleetTask RecordTdd(string id, TddRecordRequest request)
        {
            Calls.Add(nameof(RecordTdd));
            return TaskValue;
        }

        public FleetTask WaitForQuota(string id, string role, string stage, string reason, string actor)
        {
            Calls.Add(nameof(WaitForQuota));
            return TaskValue;
        }

        public FleetTask ResumeFromQuota(string id, string actor)
        {
            Calls.Add(nameof(ResumeFromQuota));
            return TaskValue;
        }

        public FleetTask Checkpoint(string id, string note, string next, string actor, bool extendLease)
        {
            Calls.Add(nameof(Checkpoint));
            return TaskValue;
        }

        public FleetTask Handoff(string id, string note, string next)
        {
            Calls.Add(nameof(Handoff));
            return TaskValue;
        }

        public FleetTask RecordReview(
            string id,
            string family,
            ReviewVerdict verdict,
            string? model,
            string summary,
            string findings,
            string? session)
        {
            Calls.Add(nameof(RecordReview));
            return TaskValue;
        }

        public FleetTask RecordVerification(
            string id,
            VerificationStatus status,
            string evidence,
            string? session)
        {
            Calls.Add(nameof(RecordVerification));
            return TaskValue;
        }

        public IntegrationResult Integrate(
            IReadOnlyList<string>? tasks,
            bool auto,
            string? test,
            bool? promote,
            bool createConflictTasks,
            string actor)
        {
            Calls.Add(nameof(Integrate));
            return Integration;
        }

        public GcResult GarbageCollect(bool force, bool dryRun, string actor)
        {
            Calls.Add(nameof(GarbageCollect));
            return Gc;
        }

        public FleetTask CancelTask(string id, string reason, string actor)
        {
            Calls.Add(nameof(CancelTask));
            return TaskValue;
        }

        public FleetTask Unblock(string id, string actor)
        {
            Calls.Add(nameof(Unblock));
            return TaskValue;
        }

        public FleetTask Retry(string id, string actor)
        {
            Calls.Add(nameof(Retry));
            return TaskValue;
        }

        public IReadOnlyList<RecoveredTask> Recover(string actor)
        {
            Calls.Add(nameof(Recover));
            return Recovered;
        }

        public IReadOnlyList<RecoveredTask> RecoverDeadOwners(ISessionLiveness liveness, string actor)
        {
            Calls.Add(nameof(RecoverDeadOwners));
            return DeadRecovered;
        }

        public AssumptionRecord AddAssumption(
            string text,
            string why,
            string? taskId,
            bool reversible,
            string actor)
        {
            Calls.Add(nameof(AddAssumption));
            return Assumption;
        }

        public FleetTask RestoreTask(string id, string actor)
        {
            Calls.Add(nameof(RestoreTask));
            return TaskValue;
        }
    }

    private sealed class RecordingDeliveryCommandPort : IDeliveryCommandPort
    {
        public List<string> Calls { get; } = [];

        public DeliveryRecord Delivery { get; } = MakeDelivery();

        public FleetTask TaskValue { get; } = MakeTask();

        public DeliveryRecord Deliver(
            string taskId,
            string actor,
            string? body = null,
            string? baseBranchOverride = null)
        {
            Calls.Add(nameof(Deliver));
            return Delivery;
        }

        public DeliveryRecord RefreshDelivery(string taskId, string actor)
        {
            Calls.Add(nameof(RefreshDelivery));
            return Delivery;
        }

        public DeliveryRecord RecordDeliveryReview(
            string taskId,
            ReviewVerdict verdict,
            string reviewer,
            string summary,
            string actor)
        {
            Calls.Add(nameof(RecordDeliveryReview));
            return Delivery;
        }

        public FleetTask MergeDelivery(string taskId, string actor)
        {
            Calls.Add(nameof(MergeDelivery));
            return TaskValue;
        }
    }

    private sealed class RecordingBackupSource : IBackupSource
    {
        public List<(string Root, bool IncludeConfig)> Calls { get; } = [];

        public IReadOnlyList<BackupArchiveEntry> Entries { get; init; } = [];

        public IReadOnlyList<BackupArchiveEntry> ReadDurableState(string root, bool includeConfig)
        {
            Calls.Add((root, includeConfig));
            return Entries;
        }
    }

    private sealed class RecordingImportArchiveReader : IBackupArchiveReader
    {
        public List<string> Reads { get; } = [];

        public BackupArchiveContents Read(string archive)
        {
            Reads.Add(archive);
            BackupArchiveEntry[] entries = new[]
            {
                new BackupArchiveEntry("board.sqlite3", "board"u8.ToArray()),
                new BackupArchiveEntry("rules.json", "rules"u8.ToArray()),
            };
            var manifest = new BackupManifest
            {
                Entries = entries
                    .Select(static entry => new BackupManifestEntry
                    {
                        Path = entry.Path,
                        ByteSize = entry.Content.LongLength,
                        Sha256 = AttachmentRules.ComputeSha256(entry.Content),
                    })
                    .ToArray(),
            };
            return new BackupArchiveContents
            {
                ManifestBytes = JsonSerializer.SerializeToUtf8Bytes(manifest, FleetJson.Options),
                Entries = entries,
            };
        }

        public void Extract(BackupImportPlan plan, string stagingRoot)
        {
        }

        public void CleanupStaging(string stagingRoot)
        {
        }
    }

    private sealed class RecordingStagedBoardValidator : IBackupStagedBoardValidator
    {
        public void Validate(string stagingRoot, BackupImportPlan plan)
        {
        }
    }

    private sealed class RecordingImportTarget : IBoardImportTarget
    {
        public List<string> Inspected { get; } = [];

        public List<string> AppliedRoots { get; } = [];

        public BackupImportTargetState Inspect(string root)
        {
            Inspected.Add(root);
            return new BackupImportTargetState();
        }

        public void Apply(string root, string stagingRoot, BackupImportPlan plan)
        {
            AppliedRoots.Add(root);
        }
    }

    private sealed class RecordingImportLock : IBackupLock
    {
        public int Released { get; private set; }

        public IDisposable Acquire(string root) => new Release(this);

        private sealed class Release(RecordingImportLock owner) : IDisposable
        {
            public void Dispose() => owner.Released++;
        }
    }

    private sealed class RecordingBoardSnapshotPort : IBoardSnapshotPort
    {
        public List<string> Calls { get; } = [];

        public byte[] Bytes { get; } = "snapshot"u8.ToArray();

        public byte[] Capture(string root)
        {
            Calls.Add(root);
            return Bytes;
        }
    }

    private sealed class RecordingBackupAttachmentReader : IBackupAttachmentReader
    {
        public List<(string Root, byte[] Snapshot)> Calls { get; } = [];

        public IReadOnlyList<BackupArchiveEntry> ReadAll(string root, byte[] snapshot)
        {
            Calls.Add((root, snapshot));
            return [];
        }
    }

    private sealed class RecordingBackupArchiveWriter : IBackupArchiveWriter
    {
        public List<(string Destination, ExportFleetPlan Plan)> Calls { get; } = [];

        public void Write(string destination, ExportFleetPlan plan) =>
            Calls.Add((destination, plan));
    }

    private sealed class TempRepo : IDisposable
    {
        public TempRepo()
        {
            Root = Path.Combine(
                Path.GetTempPath(),
                "oc-fleet-engine-cqrs-" + Guid.NewGuid().ToString("N"));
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
