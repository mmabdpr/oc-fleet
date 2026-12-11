using Microsoft.EntityFrameworkCore;
using OcFleet.Core;

namespace OcFleet.Tests;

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
    public void AddTaskPersistsSentinelEqualRiskSizeAndReviewCount()
    {
        var board = FleetBoard.Open(_root);

        var task = board.AddTask(new AddTaskRequest
        {
            Title = "trivial extra small task",
            Size = TaskSize.Xs,
            Risk = TaskRisk.Trivial,
            ReviewCount = 0,
        });

        Assert.Equal(TaskRisk.Trivial, task.Risk);
        Assert.Equal(TaskSize.Xs, task.Size);
        Assert.Equal(0, task.ReviewCount);

        using var database = new FleetDbContextFactory(_root).Create();
        var stored = database.Tasks.AsNoTracking().Single(entry => entry.Id == task.Id);
        Assert.Equal(TaskRisk.Trivial, stored.Risk);
        Assert.Equal(TaskSize.Xs, stored.Size);
        Assert.Equal(0, stored.ReviewCount);
    }

    public void Dispose()
    {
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
    }
}
