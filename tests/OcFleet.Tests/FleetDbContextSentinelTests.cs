using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using OcFleet.Core;

namespace OcFleet.Tests;

// External-boundary integration: exercises the real SQLite persistence boundary
// for the sentinel-equal task values added through FleetBoard.AddTask.
public sealed class FleetDbContextSentinelTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "oc-fleet-board-" + Guid.NewGuid().ToString("N"));

    public FleetDbContextSentinelTests()
    {
        Directory.CreateDirectory(_root);
        new FleetDbContextFactory(_root, create: true).EnsureCreated();
    }

    [Fact]
    public void AddTaskPersistsSentinelEqualSizeRiskReviewCountAndPriority()
    {
        FleetBoard board = TestBoards.Open(_root);

        FleetTask task = board.AddTask(new AddTaskRequest
        {
            Title = "trivial extra small task",
            Size = TaskSize.Xs,
            Risk = TaskRisk.Trivial,
            ReviewCount = 0,
            Priority = 0,
        });

        Assert.Equal(TaskRisk.Trivial, task.Risk);
        Assert.Equal(TaskSize.Xs, task.Size);
        Assert.Equal(0, task.ReviewCount);
        Assert.Equal(0, task.Priority);

        using FleetDbContext database = new FleetDbContextFactory(_root).Create();
        TaskEntity stored = database.Tasks.AsNoTracking().Single(entry => entry.Id == task.Id);
        Assert.Equal(TaskRisk.Trivial, stored.Risk);
        Assert.Equal(TaskSize.Xs, stored.Size);
        Assert.Equal(0, stored.ReviewCount);
        Assert.Equal(0, stored.Priority);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup.
        }
        catch (UnauthorizedAccessException)
        {
            // Best-effort cleanup.
        }
    }
}
