using BoardPrototype.Core;
using OcFleet.Core;
using TaskStatus = OcFleet.Core.TaskStatus;

namespace BoardPrototype.Tests;

/// <summary>
/// State-based unit tests for the pure board projection. They pin the column
/// order, summary line, subject derivation, and card mapping that every host
/// relies on.
/// </summary>
public sealed class BoardProjectionTests
{
    // Test kind: state-based unit/microtest.
    [Fact]
    public void CreateProjectsCanonicalColumnsSummaryAndCards()
    {
        // Arrange
        var status = Status();
        BoardTask[] tasks =
        [
            Card("T-0001", TaskStatus.Doing, priority: 10),
            Card("T-0002", TaskStatus.Ready, priority: 20),
            Card("T-0004", TaskStatus.Ready, priority: 40),
            Card("T-0003", TaskStatus.Review, priority: 15),
            Card("T-0005", TaskStatus.Blocked, priority: 25, blockedReason: "waiting on review", deps: ["T-0002"], leaseExpired: true),
            Card("T-0006", TaskStatus.Backlog, priority: 60),
            Card("T-0007", TaskStatus.Done, priority: 30),
            Card("T-0008", TaskStatus.Done, priority: 50, integratedAt: "2026-01-01T11:00:00Z"),
            Card("T-0009", TaskStatus.Cancelled, priority: 70),
        ];

        // Act
        var snapshot = BoardProjection.Create(status, tasks);

        // Assert
        Assert.Equal(status.Root, snapshot.Root);
        Assert.Equal("demo-board", snapshot.Subject);
        Assert.Equal(
            "Doing 1/2 · load 3/8 (auto) · Ready 2 · Review 1 · Blocked 1 · Done 2 (1 unmerged)",
            snapshot.Summary);
        Assert.Equal(
            ["doing", "ready", "review", "blocked", "backlog", "done"],
            snapshot.Columns.Select(column => column.Key));
        Assert.Equal(
            ["DOING", "READY", "REVIEW", "BLOCKED", "BACKLOG", "DONE"],
            snapshot.Columns.Select(column => column.Label));
        Assert.Equal(
            [1, 2, 1, 1, 1, 2],
            snapshot.Columns.Select(column => column.Cards.Count));

        var ready = snapshot.Columns[1].Cards;
        Assert.Equal(["T-0002", "T-0004"], ready.Select(card => card.Id));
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

        var blocked = Assert.Single(snapshot.Columns[3].Cards);
        Assert.Equal("waiting on review", blocked.BlockedReason);
        Assert.Equal(["T-0002"], blocked.Dependencies);
        Assert.True(blocked.LeaseExpired);
        Assert.False(blocked.Unmerged);

        var done = snapshot.Columns[5].Cards;
        Assert.True(done[0].Unmerged);
        Assert.False(done[1].Unmerged);
        Assert.DoesNotContain(snapshot.Columns.SelectMany(column => column.Cards), card => card.Id == "T-0009");
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void BlockedReasonIsProjectedOnlyForTheBlockedColumn()
    {
        // Arrange
        var status = Status();
        BoardTask[] tasks = [Card("T-0001", TaskStatus.Ready, priority: 10, blockedReason: "stale reason")];

        // Act
        var snapshot = BoardProjection.Create(status, tasks);

        // Assert
        var card = Assert.Single(snapshot.Columns[1].Cards);
        Assert.Null(card.BlockedReason);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void EmptyBoardPreservesAllColumnsAndZeroSummary()
    {
        // Arrange
        var status = Status() with
        {
            Counts = new StatusCounts(),
            Wip = new WipStatus { Doing = 0, Max = 2, Review = 0, Load = 0, MaxLoad = 8, Mode = "auto" },
            DoneUnintegrated = [],
        };

        // Act
        var snapshot = BoardProjection.Create(status, []);

        // Assert
        Assert.Equal(6, snapshot.Columns.Count);
        Assert.All(snapshot.Columns, column => Assert.Empty(column.Cards));
        Assert.Equal(
            "Doing 0/2 · load 0/8 (auto) · Ready 0 · Review 0 · Blocked 0 · Done 0 (0 unmerged)",
            snapshot.Summary);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void SubjectUsesTheFinalPathSegmentAndFallsBackToTheRoot()
    {
        // Arrange
        var trailingSeparator = "/work/demo-board/";
        var rootSeparator = "/";

        // Act
        var subject = BoardProjection.Subject(trailingSeparator);
        var fallback = BoardProjection.Subject(rootSeparator);

        // Assert
        Assert.Equal("demo-board", subject);
        Assert.Equal("/", fallback);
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
        DoneUnintegrated = [new DoneTask { Id = "T-0007", Title = "Done task" }],
        GeneratedAt = "2026-01-01T12:00:00Z",
    };

    private static BoardTask Card(
        string id,
        TaskStatus status,
        int priority,
        string? blockedReason = null,
        IReadOnlyList<string>? deps = null,
        bool leaseExpired = false,
        string? integratedAt = null,
        int approvals = 0,
        int reviewCount = 1) =>
        new(
            id,
            status == TaskStatus.Blocked ? "Blocked task" : "Ready task",
            status,
            TaskSize.S,
            TaskRisk.Standard,
            priority,
            approvals,
            reviewCount,
            deps ?? [],
            blockedReason,
            leaseExpired,
            integratedAt is null ? null : DateTimeOffset.Parse(integratedAt, System.Globalization.CultureInfo.InvariantCulture),
            null,
            "2026-01-01T12:00:00Z");
}
