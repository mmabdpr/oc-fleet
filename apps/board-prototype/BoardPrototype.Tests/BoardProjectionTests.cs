using BoardPrototype.Core;
using OcFleet.Core;
using TaskStatus = OcFleet.Core.TaskStatus;

namespace BoardPrototype.Tests;

/// <summary>
/// State-based unit tests for the pure board projection. They pin the column
/// order, summary line, subject derivation, card mapping, and detail mapping
/// that every host relies on.
/// </summary>
public sealed class BoardProjectionTests
{
    // Test kind: state-based unit/microtest.
    [Fact]
    public void CreateProjectsCanonicalColumnsSummaryAndCards()
    {
        // Arrange
        BoardStatus status = Status();
        FleetTask[] tasks =
        [
            Card("sample-task-01", TaskStatus.Doing, priority: 10, owner: "worker-a", touches: ["apps/board"]),
            Card("sample-task-02", TaskStatus.Ready, priority: 20),
            Card("sample-task-04", TaskStatus.Ready, priority: 40),
            Card("sample-task-03", TaskStatus.Review, priority: 15),
            Card("sample-task-05", TaskStatus.Blocked, priority: 25, blockedReason: "waiting on review", deps: ["sample-task-02"], leaseExpired: true),
            Card("sample-task-06", TaskStatus.Backlog, priority: 60),
            Card("sample-task-07", TaskStatus.Done, priority: 30),
            Card("sample-task-08", TaskStatus.Done, priority: 50, integratedAt: "2026-01-01T11:00:00Z"),
            Card("sample-task-09", TaskStatus.Cancelled, priority: 70),
        ];

        // Act
        BoardSnapshot snapshot = BoardProjection.Create(status, tasks);

        // Assert
        Assert.Equal(status.Root, snapshot.Root);
        Assert.Equal("demo-board", snapshot.Subject);
        Assert.Equal(
            "Doing 1/2 · load 3/8 (auto) · Ready 2 · Review 1 · Blocked 1 · Done 2 (1 unmerged)",
            snapshot.Summary);
        Assert.Equal(
            ["doing", "ready", "review", "blocked", "backlog", "done", "cancelled", "archived"],
            snapshot.Columns.Select(column => column.Key));
        Assert.Equal(
            ["DOING", "READY", "REVIEW", "BLOCKED", "BACKLOG", "DONE", "CANCELLED", "ARCHIVED"],
            snapshot.Columns.Select(column => column.Label));
        Assert.Equal(
            [1, 2, 1, 1, 1, 2, 1, 0],
            snapshot.Columns.Select(column => column.Cards.Count));

        BoardCardSnapshot doing = Assert.Single(snapshot.Columns[0].Cards);
        Assert.Equal("worker-a", doing.Owner);
        Assert.Equal(["apps/board"], doing.Touches);
        Assert.Equal("2026-01-01T08:00:00Z", doing.CreatedAt);
        Assert.Equal("2026-01-01T12:00:00Z", doing.UpdatedAt);
        Assert.Null(doing.CompletedAt);
        Assert.Equal("2026-01-01T08:05:00Z", doing.StartedAt);

        IReadOnlyList<BoardCardSnapshot> ready = snapshot.Columns[1].Cards;
        Assert.Equal(["sample-task-02", "sample-task-04"], ready.Select(card => card.Id));
        Assert.Equal("Ready task", ready[0].Title);
        Assert.Equal("S", ready[0].Size);
        Assert.Equal("standard", ready[0].Risk);
        Assert.Equal(20, ready[0].Priority);
        Assert.Equal(0, ready[0].Approvals);
        Assert.Equal(1, ready[0].ReviewCount);
        Assert.Empty(ready[0].Dependencies);
        Assert.Null(ready[0].BlockedReason);
        Assert.False(ready[0].LeaseExpired);
        Assert.False(ready[0].Unmerged);
        Assert.Null(ready[0].StartedAt);

        BoardCardSnapshot blocked = Assert.Single(snapshot.Columns[3].Cards);
        Assert.Equal("waiting on review", blocked.BlockedReason);
        Assert.Equal(["sample-task-02"], blocked.Dependencies);
        Assert.True(blocked.LeaseExpired);
        Assert.False(blocked.Unmerged);

        IReadOnlyList<BoardCardSnapshot> done = snapshot.Columns[5].Cards;
        Assert.True(done[0].Unmerged);
        Assert.False(done[1].Unmerged);
        BoardCardSnapshot cancelled = Assert.Single(snapshot.Columns[6].Cards);
        Assert.Equal("sample-task-09", cancelled.Id);
        Assert.Empty(snapshot.Columns[7].Cards);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void ArchivedTasksRouteToTheArchivedLaneBeforeTheirStoredStatus()
    {
        // Arrange
        BoardStatus status = Status();
        FleetTask[] tasks =
        [
            Card("sample-task-01", TaskStatus.Cancelled, priority: 10),
            Card("sample-task-02", TaskStatus.Cancelled, priority: 20, archivedAt: "2026-01-01T13:00:00Z"),
            Card("sample-task-03", TaskStatus.Done, priority: 30, integratedAt: "2026-01-01T11:00:00Z"),
            Card("sample-task-04", TaskStatus.Done, priority: 40, integratedAt: "2026-01-01T11:30:00Z", archivedAt: "2026-01-01T13:30:00Z"),
        ];

        // Act
        BoardSnapshot snapshot = BoardProjection.Create(status, tasks);

        // Assert
        Assert.Equal(
            ["doing", "ready", "review", "blocked", "backlog", "done", "cancelled", "archived"],
            snapshot.Columns.Select(column => column.Key));
        Assert.Equal([0, 0, 0, 0, 0, 1, 1, 2], snapshot.Columns.Select(column => column.Cards.Count));
        Assert.Equal(["sample-task-03"], snapshot.Columns[5].Cards.Select(card => card.Id));
        Assert.Equal(["sample-task-01"], snapshot.Columns[6].Cards.Select(card => card.Id));
        Assert.Equal(
            ["sample-task-02", "sample-task-04"],
            snapshot.Columns[7].Cards.Select(card => card.Id));
        Assert.All(snapshot.Columns[7].Cards, card => Assert.False(card.Unmerged));
        Assert.Equal(
            4,
            snapshot.Columns.SelectMany(column => column.Cards).Select(card => card.Id).Distinct().Count());
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void WhitespaceIntegratedAtCountsAsUnmergedDoneWork()
    {
        // Arrange
        BoardStatus status = Status();
        FleetTask[] tasks =
        [
            Card("sample-task-01", TaskStatus.Done, priority: 10, integratedAt: "   "),
        ];

        // Act
        BoardSnapshot snapshot = BoardProjection.Create(status, tasks);

        // Assert
        Assert.True(Assert.Single(snapshot.Columns[5].Cards).Unmerged);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void BlockedReasonIsProjectedOnlyForTheBlockedColumn()
    {
        // Arrange
        BoardStatus status = Status();
        FleetTask[] tasks = [Card("sample-task-01", TaskStatus.Ready, priority: 10, blockedReason: "stale reason")];

        // Act
        BoardSnapshot snapshot = BoardProjection.Create(status, tasks);

        // Assert
        BoardCardSnapshot card = Assert.Single(snapshot.Columns[1].Cards);
        Assert.Null(card.BlockedReason);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void EmptyBoardPreservesAllColumnsAndZeroSummary()
    {
        // Arrange
        BoardStatus status = Status() with
        {
            Counts = new StatusCounts(),
            Wip = new WipStatus { Doing = 0, Max = 2, Review = 0, Load = 0, MaxLoad = 8, Mode = "auto" },
            DoneUnintegrated = [],
        };

        // Act
        BoardSnapshot snapshot = BoardProjection.Create(status, []);

        // Assert
        Assert.Equal(8, snapshot.Columns.Count);
        Assert.All(snapshot.Columns, column => Assert.Empty(column.Cards));
        Assert.Equal(
            "Doing 0/2 · load 0/8 (auto) · Ready 0 · Review 0 · Blocked 0 · Done 0 (0 unmerged)",
            snapshot.Summary);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void SubjectUsesTheFinalPathSegment()
    {
        // Arrange
        const string root = "/work/demo-board/";

        // Act
        var subject = BoardProjection.Subject(root);

        // Assert
        Assert.Equal("demo-board", subject);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void SubjectFallsBackToTheRootWhenNoSegmentRemains()
    {
        // Arrange
        const string root = "/";

        // Act
        var fallback = BoardProjection.Subject(root);

        // Assert
        Assert.Equal("/", fallback);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void DetailProjectionMapsCompleteTaskReadModels()
    {
        // Arrange
        TaskEventRecord[] events = Enumerable.Range(1, 22)
            .Select(index => new TaskEventRecord
            {
                Id = index,
                At = $"2026-01-01T12:{index:00}:00Z",
                Kind = "event-" + index.ToString(System.Globalization.CultureInfo.InvariantCulture),
                Actor = index == 22 ? null : "actor",
                Data = System.Text.Json.JsonElement.Parse("{\"n\":1}"),
            })
            .ToArray();
        FleetTask task = FullTask() with
        {
            ParentId = "sample-task-00",
            Children = [new FleetTaskLink { Id = "sample-task-11", Title = "Child task", Status = TaskStatus.Ready }],
            Reviews =
            [
                new ReviewRecord
                {
                    Id = 1,
                    TaskId = "sample-task-01",
                    At = "2026-01-01T10:00:00Z",
                    ModelFamily = "primary",
                    Verdict = ReviewVerdict.Approve,
                    Summary = "looks good",
                    Findings = "none",
                },
            ],
            Verifications =
            [
                new VerificationRecord
                {
                    Id = 1,
                    TaskId = "sample-task-01",
                    At = "2026-01-01T10:30:00Z",
                    Status = VerificationStatus.Pass,
                    Evidence = "checks passed",
                },
            ],
            Attachments =
            [
                new FleetAttachment
                {
                    Id = "A-0001",
                    TaskId = "sample-task-01",
                    OriginalFileName = "shot.png",
                    DisplayName = "shot.png",
                    MediaType = "image/png",
                    ByteSize = 42,
                    Sha256 = "abc",
                    CreatedAt = "2026-01-01T11:00:00Z",
                    StoragePath = ".fleet/attachments/sample-task-01/A-0001/shot.png",
                },
            ],
            Events = events,
            Delivery = new DeliveryRecord
            {
                TaskId = "sample-task-01",
                Branch = "fleet/sample-task-01",
                PullRequestNumber = 12,
                Url = "https://example.test/pr/12",
                ChecksState = "success",
                ChecksTotal = 3,
                ChecksPassing = 3,
                ReviewState = "approved",
                Mergeable = "MERGEABLE",
                Merged = true,
            },
        };

        // Act
        BoardTaskDetailSnapshot detail = BoardDetailProjection.Create(task);

        // Assert
        Assert.Equal("sample-task-01", detail.Id);
        Assert.Equal("Sample task", detail.Title);
        Assert.Equal("review", detail.Status);
        Assert.Equal("S", detail.Size);
        Assert.Equal("standard", detail.Risk);
        Assert.Equal(10, detail.Priority);
        Assert.Equal("sample-task-00", detail.ParentId);
        Assert.Equal("worker-a", detail.Owner);
        Assert.Equal("2026-01-01T12:00:00Z", detail.LeaseUntil);
        Assert.Equal("2026-01-01T08:00:00Z", detail.CreatedAt);
        Assert.Equal("2026-01-01T12:00:00Z", detail.UpdatedAt);
        Assert.Equal("2026-01-01T11:00:00Z", detail.CompletedAt);
        Assert.Equal("2026-01-01T11:05:00Z", detail.IntegratedAt);
        Assert.Equal("org/repo#7", detail.SyncReference);
        Assert.Equal("abcdef1234567890abcdef", detail.HeadSha);
        Assert.Equal("fleet/sample-task-01", detail.Branch);
        Assert.Equal(["apps/board"], detail.Touches);
        Assert.Equal(2, detail.Attempts);
        Assert.Equal("waiting", detail.BlockedReason);
        Assert.Equal("Acceptance text", detail.Acceptance);
        Assert.Equal("Checkpoint text", detail.Checkpoint);
        Assert.Equal("Body text", detail.Body);
        Assert.Equal(["sample-task-02"], detail.Dependencies);
        BoardTaskLinkSnapshot child = Assert.Single(detail.Children);
        Assert.Equal(("sample-task-11", "Child task", "ready"), (child.Id, child.Title, child.Status));
        BoardReviewSnapshot review = Assert.Single(detail.Reviews);
        Assert.Equal(("APPROVE", "primary", "looks good", "none"), (review.Verdict, review.ModelFamily, review.Summary, review.Findings));
        BoardVerificationSnapshot verification = Assert.Single(detail.Verifications);
        Assert.Equal(("PASS", "checks passed"), (verification.Status, verification.Evidence));
        BoardAttachmentSnapshot attachment = Assert.Single(detail.Attachments);
        Assert.Equal(("shot.png", "image/png", 42L), (attachment.DisplayName, attachment.MediaType, attachment.ByteSize));
        Assert.Equal(20, detail.Activity.Count);
        Assert.Equal("event-22", detail.Activity[0].Kind);
        Assert.Equal("event-3", detail.Activity[^1].Kind);
        Assert.NotNull(detail.Activity[0].Data);
        Assert.Null(detail.Activity[0].Actor);
        Assert.Equal("actor", detail.Activity[^1].Actor);
        Assert.NotNull(detail.Delivery);
        Assert.Equal(12, detail.Delivery!.PullRequestNumber);
        Assert.True(detail.Delivery.Merged);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void DetailProjectionHandlesOptionalCollectionsAndUndefinedEventData()
    {
        // Arrange
        FleetTask task = MinimalTask() with
        {
            Events =
            [
                new TaskEventRecord
                {
                    Id = 1,
                    At = "2026-01-01T12:00:00Z",
                    Kind = "added",
                    Actor = "actor",
                    Data = default,
                },
            ],
        };

        // Act
        BoardTaskDetailSnapshot detail = BoardDetailProjection.Create(task);

        // Assert
        Assert.Null(detail.ParentId);
        Assert.Null(detail.HeadSha);
        Assert.Empty(detail.Touches);
        Assert.Empty(detail.Children);
        Assert.Empty(detail.Reviews);
        Assert.Empty(detail.Verifications);
        Assert.Empty(detail.Attachments);
        Assert.Null(detail.Delivery);
        BoardActivitySnapshot activity = Assert.Single(detail.Activity);
        Assert.Null(activity.Data);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void DetailProjectionDefaultsNullOptionalCollectionsAndEvents()
    {
        // Arrange
        FleetTask task = MinimalTask();

        // Act
        BoardTaskDetailSnapshot detail = BoardDetailProjection.Create(task);

        // Assert
        Assert.Empty(detail.Children);
        Assert.Empty(detail.Reviews);
        Assert.Empty(detail.Verifications);
        Assert.Empty(detail.Attachments);
        Assert.Empty(detail.Activity);
        Assert.Null(detail.HeadSha);
        Assert.Empty(detail.Touches);
        Assert.Null(detail.Delivery);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void DetailProjectionRejectsNullTask()
    {
        // Arrange
        FleetTask task = null!;

        // Act
        Exception exception = Record.Exception(() => BoardDetailProjection.Create(task));

        // Assert
        Assert.IsType<ArgumentNullException>(exception);
    }

    private static BoardStatus Status() => new()
    {
        Root = "/work/demo-board/",
        Counts = new StatusCounts
        {
            Doing = 1,
            Ready = 2,
            Review = 1,
            Blocked = 1,
            Backlog = 1,
            Done = 2,
            Cancelled = 1,
        },
        Wip = new WipStatus { Doing = 1, Max = 2, Review = 1, Load = 3, MaxLoad = 8, Mode = "auto" },
        DoneUnintegrated = [new DoneTask { Id = "sample-task-07", Title = "Done task" }],
        GeneratedAt = "2026-01-01T12:00:00Z",
    };

    private static FleetTask Card(
        string id,
        TaskStatus status,
        int priority,
        string? blockedReason = null,
        IReadOnlyList<string>? deps = null,
        bool leaseExpired = false,
        string? integratedAt = null,
        int approvals = 0,
        int reviewCount = 1,
        string? owner = null,
        IReadOnlyList<string>? touches = null,
        string? archivedAt = null) =>
        MinimalTask() with
        {
            Id = id,
            Title = status == TaskStatus.Blocked ? "Blocked task" : "Ready task",
            Status = status,
            Size = TaskSize.S,
            Risk = TaskRisk.Standard,
            Priority = priority,
            Approvals = approvals,
            ReviewCount = reviewCount,
            Deps = deps ?? [],
            BlockedReason = blockedReason,
            LeaseExpired = leaseExpired,
            IntegratedAt = integratedAt,
            ArchivedAt = archivedAt,
            Owner = owner,
            Touches = touches ?? [],
            CreatedAt = "2026-01-01T08:00:00Z",
            UpdatedAt = "2026-01-01T12:00:00Z",
            CompletedAt = status == TaskStatus.Done ? "2026-01-01T11:00:00Z" : null,
            StartedAt = status == TaskStatus.Doing ? "2026-01-01T08:05:00Z" : null,
        };

    private static FleetTask FullTask() => MinimalTask() with
    {
        Id = "sample-task-01",
        Title = "Sample task",
        Status = TaskStatus.Review,
        Size = TaskSize.S,
        Risk = TaskRisk.Standard,
        Priority = 10,
        ReviewCount = 2,
        Acceptance = "Acceptance text",
        Touches = ["apps/board"],
        ParentId = "sample-task-00",
        Owner = "worker-a",
        HeadSha = "abcdef1234567890abcdef",
        LeaseUntil = "2026-01-01T12:00:00Z",
        Branch = "fleet/sample-task-01",
        Checkpoint = "Checkpoint text",
        Body = "Body text",
        Attempts = 2,
        BlockedReason = "waiting",
        IntegratedAt = "2026-01-01T11:05:00Z",
        SyncReference = "org/repo#7",
        CreatedAt = "2026-01-01T08:00:00Z",
        UpdatedAt = "2026-01-01T12:00:00Z",
        CompletedAt = "2026-01-01T11:00:00Z",
        Deps = ["sample-task-02"],
    };

    private static FleetTask MinimalTask() => new()
    {
        Id = "sample-task-01",
        Title = "Sample task",
        Status = TaskStatus.Backlog,
        Priority = 10,
        Size = TaskSize.S,
        Risk = TaskRisk.Standard,
        ReviewCount = 1,
        VerifyRequired = false,
        Iteration = 1,
        Acceptance = "Acceptance text",
        Touches = [],
        CreatedAt = "2026-01-01T08:00:00Z",
        UpdatedAt = "2026-01-01T12:00:00Z",
    };
}
