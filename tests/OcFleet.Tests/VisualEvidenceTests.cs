using Microsoft.Data.Sqlite;
using OcFleet.Core;
using TaskStatus = OcFleet.Core.TaskStatus;

namespace OcFleet.Tests;

/// <summary>
/// State-based unit tests for the pure policy, collaboration tests for the
/// gate and its write-port decorators, and a board-backed test for the read
/// adapter (the attachment store is owned, so no external boundary is faked).
/// </summary>
public sealed class VisualEvidenceTests
{
    [Theory]
    [InlineData("visual", true)]
    [InlineData("Visual", true)]
    [InlineData("visual-bug", true)]
    [InlineData("visuals", false)]
    [InlineData("backend", false)]
    public void IsVisualDetectsOnlyTheMarkerTags(string tag, bool expected)
    {
        FleetTask task = VisualTask(tag);

        var visual = VisualEvidencePolicy.IsVisual(task);

        Assert.Equal(expected, visual);
    }

    [Fact]
    public void IsVisualIsFalseForUntaggedTask()
    {
        FleetTask task = VisualTask();

        var visual = VisualEvidencePolicy.IsVisual(task);

        Assert.False(visual);
    }

    [Theory]
    [InlineData("before.png|after.png", "")]
    [InlineData("Before-sidebar.PNG|AFTER_sidebar.png", "")]
    [InlineData("before.png", "after")]
    [InlineData("after.png", "before")]
    [InlineData("shot.png", "before, after")]
    [InlineData("beforehand.png|afterwards.png", "before, after")]
    [InlineData("", "before, after")]
    public void CheckReportsMissingLabelsForVisualTask(string names, string expected)
    {
        FleetTask task = VisualTask("visual");
        FleetAttachment[] attachments = VisualAttachments(names);

        IReadOnlyList<string> missing = VisualEvidencePolicy.Check(task, attachments);

        Assert.Equal(expected, string.Join(", ", missing));
    }

    [Fact]
    public void CheckIgnoresNonVisualTaskWithoutAttachments()
    {
        FleetTask task = VisualTask("backend");

        IReadOnlyList<string> missing = VisualEvidencePolicy.Check(task, []);

        Assert.Empty(missing);
    }

    [Fact]
    public void GateRejectsVisualTaskMissingEvidenceWithStableCode()
    {
        var gate = new VisualEvidenceGate(new FakeSource(VisualTask("visual"), VisualAttachments("before.png")));

        FleetException error = Assert.Throws<FleetException>(() => gate.Require("T-0001"));

        Assert.Equal("visual_evidence_missing", error.Code);
        Assert.Contains("missing: after", error.Message);
        Assert.Contains("VM-unavailable", error.Message);
    }

    [Fact]
    public void GateAcceptsVisualTaskWithBothScreenshots()
    {
        var gate = new VisualEvidenceGate(new FakeSource(VisualTask("visual"), VisualAttachments("before.png|after.png")));

        Exception exception = Record.Exception(() => gate.Require("T-0001"));

        Assert.Null(exception);
    }

    [Fact]
    public void GateDoesNotReadAttachmentsForNonVisualTask()
    {
        var source = new FakeSource(VisualTask(), VisualAttachments(""));
        var gate = new VisualEvidenceGate(source);

        gate.Require("T-0001");

        Assert.Equal(0, source.AttachmentReads);
    }

    [Theory]
    [InlineData("submit")]
    [InlineData("finish")]
    public void BoardWritePortRejectsThenAcceptsAfterEvidenceIsAttached(string command)
    {
        var inner = new RecordingWritePort();
        var source = new FakeSource(VisualTask("visual"), VisualAttachments("before.png"));
        var port = new VisualEvidenceBoardWritePort(inner, new VisualEvidenceGate(source));

        FleetException rejected = Assert.Throws<FleetException>(() => Run(port, command));
        source.Attachment = VisualAttachments("before.png|after.png");
        _ = Run(port, command);

        Assert.Equal("visual_evidence_missing", rejected.Code);
        Assert.Equal([command], inner.Calls);
    }

    [Fact]
    public void BoardWritePortDoesNotLetForceBypassTheGate()
    {
        var inner = new RecordingWritePort();
        var port = new VisualEvidenceBoardWritePort(
            inner,
            new VisualEvidenceGate(new FakeSource(VisualTask("visual"), VisualAttachments(""))));

        FleetException error = Assert.Throws<FleetException>(() => port.Finish("T-0001", "s", "degraded", force: true));

        Assert.Equal("visual_evidence_missing", error.Code);
        Assert.Empty(inner.Calls);
    }

    [Fact]
    public void BoardWritePortPassesNonGatedCommandsThroughForVisualTask()
    {
        var inner = new RecordingWritePort();
        var port = new VisualEvidenceBoardWritePort(
            inner,
            new VisualEvidenceGate(new FakeSource(VisualTask("visual"), VisualAttachments(""))));
        var add = new AddTaskRequest { Title = "x" };
        var update = new UpdateTaskRequest();

        _ = port.AddTask(add);
        _ = port.UpdateTask("T-0001", update);
        _ = port.Refine("T-0001", true, "a", update);
        _ = port.ClaimNext("o", null, null);
        _ = port.Claim("T-0001", "o", null, null);
        _ = port.Archive("T-0001", "r", "a");
        _ = port.Block("T-0001", "VM unavailable", "a");

        Assert.Equal(
            ["add", "update", "refine", "claimnext", "claim", "archive", "block"],
            inner.Calls);
    }

    [Fact]
    public void DeliveryPortRejectsThenAcceptsAfterEvidenceIsAttached()
    {
        var inner = new RecordingDeliveryPort();
        var source = new FakeSource(VisualTask("visual"), VisualAttachments("after.png"));
        var port = new VisualEvidenceDeliveryPort(inner, new VisualEvidenceGate(source));

        FleetException rejected = Assert.Throws<FleetException>(() => port.Deliver("T-0001", "fleet"));
        source.Attachment = VisualAttachments("before.png|after.png");
        _ = port.Deliver("T-0001", "fleet", "body");

        Assert.Equal("visual_evidence_missing", rejected.Code);
        Assert.Equal(["deliver"], inner.Calls);
    }

    // Test kind: collaboration through a recording delivery port.
    [Fact]
    public void DeliveryPortForwardsTheBaseBranchOverride()
    {
        // Arrange
        var inner = new RecordingDeliveryPort();
        var source = new FakeSource(VisualTask("visual"), VisualAttachments("before.png|after.png"));
        var port = new VisualEvidenceDeliveryPort(inner, new VisualEvidenceGate(source));

        // Act
        _ = port.Deliver("T-0001", "fleet", "body", "main");

        // Assert
        Assert.Equal("main", inner.DeliverBase);
    }

    [Fact]
    public void DeliveryPortPassesOtherCommandsThrough()
    {
        var inner = new RecordingDeliveryPort();
        var port = new VisualEvidenceDeliveryPort(
            inner,
            new VisualEvidenceGate(new FakeSource(VisualTask("visual"), VisualAttachments(""))));

        _ = port.RefreshDelivery("T-0001", "a");
        _ = port.RecordDeliveryReview("T-0001", ReviewVerdict.Approve, "r", "s", "a");
        _ = port.MergeDelivery("T-0001", "a");

        Assert.Equal(["refresh", "review", "merge"], inner.Calls);
    }

    [Fact]
    public void BoardSourceReadsTagsAndAttachmentNamesFromTheBoard()
    {
        var root = Path.Combine(Path.GetTempPath(), "oc-fleet-visual-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            new FleetDbContextFactory(root, create: true).EnsureCreated();
            FleetBoard board = TestBoards.Open(root);
            FleetTask created = board.AddTask(new AddTaskRequest { Title = "chip", Tags = ["visual"] });
            _ = board.AddAttachment(new AddAttachmentRequest
            {
                TaskId = created.Id,
                FileName = "before.png",
                MediaType = "image/png",
                Content = [1, 2, 3],
            });
            var source = new FleetBoardVisualEvidenceSource(board);

            FleetTask task = source.Task(created.Id);
            var names = source.Attachments(created.Id).Select(a => a.DisplayName).ToArray();

            Assert.Equal(["visual"], task.Tags);
            Assert.Single(names);
            Assert.Contains("before", names[0], StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private static FleetTask Run(VisualEvidenceBoardWritePort port, string command) =>
        command == "submit"
            ? port.Submit("T-0001", "s", null, "e", [])
            : port.Finish("T-0001", "s", null, force: false);

    private static FleetTask VisualTask(params string[] tags) => new()
    {
        Id = "T-0001",
        Title = "Task",
        Status = TaskStatus.Doing,
        Priority = 50,
        Size = TaskSize.S,
        Risk = TaskRisk.Standard,
        ReviewCount = 1,
        VerifyRequired = false,
        Iteration = 1,
        Acceptance = "done",
        Touches = [],
        Tags = tags,
        CreatedAt = "2026-01-01T00:00:00Z",
        UpdatedAt = "2026-01-01T00:00:00Z",
    };

    private static FleetAttachment[] VisualAttachments(string names) =>
        [
            .. names
                .Split('|', StringSplitOptions.RemoveEmptyEntries)
                .Select(name => new FleetAttachment
                {
                    Id = "A-" + name,
                    TaskId = "T-0001",
                    OriginalFileName = name,
                    DisplayName = name,
                    MediaType = "image/png",
                    ByteSize = 1,
                    Sha256 = "x",
                    CreatedAt = "2026-01-01T00:00:00Z",
                    StoragePath = "p",
                }),
        ];

    private sealed class FakeSource(FleetTask task, IReadOnlyList<FleetAttachment> attachments) : IVisualEvidenceSource
    {
        public IReadOnlyList<FleetAttachment> Attachment { get; set; } = attachments;

        public int AttachmentReads { get; private set; }

        public FleetTask Task(string taskId) => task;

        public IReadOnlyList<FleetAttachment> Attachments(string taskId)
        {
            AttachmentReads++;
            return Attachment;
        }
    }

    private sealed class RecordingWritePort : IBoardWritePort
    {
        private readonly FleetTask _result = VisualTask();

        public List<string> Calls { get; } = [];

        public FleetTask AddTask(AddTaskRequest request) => Record("add");

        public FleetTask UpdateTask(string taskId, UpdateTaskRequest request) => Record("update");

        public FleetTask Refine(string taskId, bool ready, string actor, UpdateTaskRequest changes) => Record("refine");

        public FleetTask? ClaimNext(string owner, string? session, int? leaseMinutes) => Record("claimnext");

        public FleetTask Claim(string taskId, string owner, string? session, int? leaseMinutes) => Record("claim");

        public FleetTask Submit(string taskId, string summary, string? head, string evidence, IReadOnlyList<string> tests) =>
            Record("submit");

        public FleetTask Finish(string taskId, string summary, string? degradedReview, bool force) => Record("finish");

        public FleetTask Archive(string taskId, string reason, string actor) => Record("archive");

        public FleetTask Block(string taskId, string reason, string actor) => Record("block");

        private FleetTask Record(string call)
        {
            Calls.Add(call);
            return _result;
        }
    }

    private sealed class RecordingDeliveryPort : IDeliveryCommandPort
    {
        public List<string> Calls { get; } = [];

        public string? DeliverBase { get; private set; }

        public DeliveryRecord Deliver(
            string taskId,
            string actor,
            string? body = null,
            string? baseBranchOverride = null)
        {
            DeliverBase = baseBranchOverride;
            return Record("deliver");
        }

        public DeliveryRecord RefreshDelivery(string taskId, string actor) => Record("refresh");

        public DeliveryRecord RecordDeliveryReview(
            string taskId,
            ReviewVerdict verdict,
            string reviewer,
            string summary,
            string actor) => Record("review");

        public FleetTask MergeDelivery(string taskId, string actor)
        {
            Calls.Add("merge");
            return VisualTask();
        }

        private DeliveryRecord Record(string call)
        {
            Calls.Add(call);
            return new DeliveryRecord { TaskId = "T-0001", Branch = "b" };
        }
    }
}
