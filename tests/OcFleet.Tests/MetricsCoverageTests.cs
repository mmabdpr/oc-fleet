using Microsoft.EntityFrameworkCore;
using OcFleet.Core;
using TaskStatus = OcFleet.Core.TaskStatus;

namespace OcFleet.Tests;

public sealed class MetricsCoverageTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "oc-fleet-metrics-" + Guid.NewGuid().ToString("N"));

    public MetricsCoverageTests()
    {
        Directory.CreateDirectory(_root);
        new FleetDbContextFactory(_root, create: true).EnsureCreated();
    }

    [Fact]
    public void EmptyBoardReportsZeroedAggregates()
    {
        StatsResult stats = TestBoards.Open(_root).Stats();

        Assert.Equal(0, stats.Total);
        Assert.Equal(0, stats.Counts.Backlog);
        Assert.Equal(0, stats.Counts.Ready);
        Assert.Equal(0, stats.Counts.Doing);
        Assert.Equal(0, stats.Counts.Review);
        Assert.Equal(0, stats.Counts.Done);
        Assert.Equal(0, stats.Counts.Blocked);
        Assert.Equal(0, stats.Counts.Cancelled);
        Assert.Equal(0, stats.Throughput7d);
        Assert.Null(stats.CycleTimeMedianMinutes);
        Assert.Equal(0.0, stats.ReviewBlockRate);
        Assert.Empty(stats.BlockedReasons);
        Assert.Equal(0, stats.ActiveAssumptions);
        Assert.Equal(0, stats.ByRisk["trivial"]);
        Assert.Equal(0, stats.ByRisk["standard"]);
        Assert.Equal(0, stats.ByRisk["risky"]);
    }

    [Fact]
    public void StatsAggregatePartialTasksReviewsAssumptionsAndArchivedTasks()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        Save(database =>
        {
            database.Tasks.AddRange(
                TaskRow(
                    "T-0001",
                    TaskStatus.Done,
                    TaskRisk.Trivial,
                    createdAt: FleetTime.Format(now.AddHours(-2)),
                    completedAt: FleetTime.Format(now.AddHours(-1))),
                TaskRow(
                    "T-0002",
                    TaskStatus.Done,
                    TaskRisk.Standard,
                    createdAt: FleetTime.Format(now.AddDays(-12)),
                    completedAt: FleetTime.Format(now.AddDays(-10))),
                TaskRow(
                    "T-0003",
                    TaskStatus.Done,
                    TaskRisk.Risky,
                    createdAt: "not-a-timestamp",
                    completedAt: FleetTime.Format(now.AddMinutes(-30))),
                TaskRow(
                    "T-0004",
                    TaskStatus.Done,
                    TaskRisk.Standard,
                    createdAt: FleetTime.Format(now.AddDays(-3)),
                    completedAt: "not-a-timestamp"),
                TaskRow(
                    "T-0005",
                    TaskStatus.Done,
                    TaskRisk.Trivial,
                    createdAt: FleetTime.Format(now.AddDays(-5))),
                TaskRow(
                    "T-0006",
                    TaskStatus.Backlog,
                    TaskRisk.Standard,
                    createdAt: FleetTime.Format(now.AddDays(-6))),
                TaskRow(
                    "T-0007",
                    TaskStatus.Blocked,
                    TaskRisk.Trivial,
                    createdAt: FleetTime.Format(now.AddDays(-7)),
                    blockedReason: "waiting on review"),
                TaskRow(
                    "T-0008",
                    TaskStatus.Blocked,
                    TaskRisk.Risky,
                    createdAt: FleetTime.Format(now.AddDays(-8)),
                    blockedReason: "waiting on review"),
                TaskRow(
                    "T-0009",
                    TaskStatus.Blocked,
                    TaskRisk.Standard,
                    createdAt: FleetTime.Format(now.AddDays(-9))),
                TaskRow(
                    "T-0010",
                    TaskStatus.Ready,
                    TaskRisk.Risky,
                    createdAt: FleetTime.Format(now.AddDays(-1))),
                TaskRow(
                    "T-0011",
                    TaskStatus.Done,
                    TaskRisk.Trivial,
                    createdAt: FleetTime.Format(now.AddHours(-4)),
                    completedAt: FleetTime.Format(now.AddHours(-3))));
            database.Reviews.AddRange(
                Review("T-0001", ReviewVerdict.Block),
                Review("T-0006", ReviewVerdict.Approve),
                Review("T-0011", ReviewVerdict.Block));
        });

        // Trivial is the CLR default, so EF omits it on insert and the column
        // default (standard) wins. Persist the intended risk explicitly.
        SetRisk("T-0001", TaskRisk.Trivial);
        SetRisk("T-0005", TaskRisk.Trivial);
        SetRisk("T-0007", TaskRisk.Trivial);

        new FleetArchives(_root, TestClocks.Real(), TestFiles.FileSystem).Archive("T-0011", TaskStatus.Done, "cleanup", "tester");

        FleetBoard board = TestBoards.Open(_root);
        _ = board.AddAssumption("linked assumption", taskId: "T-0001");
        _ = board.AddAssumption("free assumption");

        StatsResult stats = board.Stats();

        Assert.Equal(10, stats.Total);
        Assert.Equal(1, stats.Counts.Backlog);
        Assert.Equal(1, stats.Counts.Ready);
        Assert.Equal(0, stats.Counts.Doing);
        Assert.Equal(0, stats.Counts.Review);
        Assert.Equal(5, stats.Counts.Done);
        Assert.Equal(3, stats.Counts.Blocked);
        Assert.Equal(0, stats.Counts.Cancelled);
        Assert.Equal(2, stats.Throughput7d);
        Assert.NotNull(stats.CycleTimeMedianMinutes);
        Assert.Equal(1470.0, stats.CycleTimeMedianMinutes.Value);
        Assert.Equal(0.5, stats.ReviewBlockRate);
        Assert.Single(stats.BlockedReasons);
        Assert.Equal(2, stats.BlockedReasons["waiting on review"]);
        Assert.Equal(2, stats.ActiveAssumptions);
        Assert.Equal(3, stats.ByRisk["trivial"]);
        Assert.Equal(4, stats.ByRisk["standard"]);
        Assert.Equal(3, stats.ByRisk["risky"]);
        Assert.Equal(3, stats.ByRisk.Count);
    }

    [Fact]
    public void AssumptionsAreTrimmedListedAndValidated()
    {
        Save(database => database.Tasks.Add(
            TaskRow("T-0001", TaskStatus.Ready, TaskRisk.Standard)));

        FleetBoard board = TestBoards.Open(_root);
        AssumptionRecord linked = board.AddAssumption("  prefer sqlite  ", rationale: "  local first  ", taskId: "T-0001");
        _ = board.AddAssumption("no task link");
        FleetException missingText = Assert.Throws<FleetException>(() => board.AddAssumption("   "));
        Assert.Equal("invalid_assumption", missingText.Code);
        FleetException missingTask = Assert.Throws<FleetException>(() => board.AddAssumption("orphan", taskId: "T-9999"));
        Assert.Equal("unknown_task", missingTask.Code);

        Assert.Equal("prefer sqlite", linked.Text);
        Assert.Equal("local first", linked.Rationale);
        Assert.Equal("T-0001", linked.TaskId);
        Assert.True(linked.Reversible);
        Assert.Equal("active", linked.Status);
        IReadOnlyList<AssumptionRecord> assumptions = board.ListAssumptions();
        Assert.Equal(2, assumptions.Count);
        Assert.Equal("prefer sqlite", assumptions[0].Text);
        Assert.Equal("no task link", assumptions[1].Text);
    }

    [Fact]
    public void StatsUseTheMiddleCycleTimeForAnOddSample()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        Save(database => database.Tasks.AddRange(
            DoneTask("T-0001", now.AddMinutes(-5), TimeSpan.FromMinutes(10)),
            DoneTask("T-0002", now.AddMinutes(-10), TimeSpan.FromMinutes(20)),
            DoneTask("T-0003", now.AddMinutes(-15), TimeSpan.FromMinutes(30))));

        StatsResult stats = TestBoards.Open(_root).Stats();

        Assert.Equal(3, stats.Total);
        Assert.Equal(3, stats.Throughput7d);
        Assert.NotNull(stats.CycleTimeMedianMinutes);
        Assert.Equal(20.0, stats.CycleTimeMedianMinutes.Value);
        Assert.Equal(0.0, stats.ReviewBlockRate);
        Assert.Empty(stats.BlockedReasons);
        Assert.Equal(0, stats.ActiveAssumptions);
    }

    private static TaskEntity DoneTask(string id, DateTimeOffset completedAt, TimeSpan cycleTime) =>
        TaskRow(
            id,
            TaskStatus.Done,
            TaskRisk.Standard,
            createdAt: FleetTime.Format(completedAt - cycleTime),
            completedAt: FleetTime.Format(completedAt));

    private static TaskEntity TaskRow(
        string id,
        TaskStatus status,
        TaskRisk risk,
        string? createdAt = null,
        string? completedAt = null,
        string? blockedReason = null) => new()
        {
            Id = id,
            Title = id,
            Status = status,
            Risk = risk,
            CreatedAt = createdAt ?? "2026-01-01T00:00:00Z",
            UpdatedAt = createdAt ?? "2026-01-01T00:00:00Z",
            CompletedAt = completedAt,
            BlockedReason = blockedReason,
        };

    private static ReviewEntity Review(string taskId, ReviewVerdict verdict) => new()
    {
        TaskId = taskId,
        At = FleetTime.Format(DateTimeOffset.UtcNow),
        ModelFamily = "primary",
        Verdict = verdict,
    };

    private void SetRisk(string taskId, TaskRisk risk)
    {
        using FleetDbContext database = new FleetDbContextFactory(_root).Create();
        database.Database.ExecuteSqlRaw(
            "UPDATE tasks SET risk = {0} WHERE id = {1}",
            risk.ToDb(),
            taskId);
    }

    private void Save(Action<FleetDbContext> configure)
    {
        using FleetDbContext database = new FleetDbContextFactory(_root).Create();
        configure(database);
        database.SaveChanges();
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // Best effort.
        }
    }
}
