using System.Text.Json;
using OcFleet.Core;

namespace OcFleet.Tests;

/// <summary>
/// Contract tests for the claim fields on the engine's status and tick results,
/// run over a freshly initialized workspace with no project-specific
/// configuration.
/// </summary>
public sealed partial class EngineCoverageTests
{
    [Fact]
    public void StatusAndTickReportTheSameClaimContractInAGenericWorkspace()
    {
        // Arrange
        using var harness = new Harness();
        var board = TestBoards.Open(harness.Root);
        var task = board.AddTask(new AddTaskRequest { Title = "no touches", Acceptance = "done", Ready = true });

        // Act
        var status = Json(harness.Dispatch("status"));
        var tick = Json(harness.Dispatch("needs_tick"));

        // Assert
        Assert.Equal(task.Id, status.GetProperty("claimable_ready")[0].GetString());
        Assert.Equal(1, status.GetProperty("required_claims").GetInt32());
        Assert.Equal(task.Id, tick.GetProperty("claimable_ready")[0].GetString());
        Assert.Equal(1, tick.GetProperty("required_claims").GetInt32());
        Assert.Equal(
            task.Id,
            tick.GetProperty("status").GetProperty("claimable_ready")[0].GetString());
        Assert.Equal(1, tick.GetProperty("status").GetProperty("required_claims").GetInt32());
    }

    [Fact]
    public void PausedStatusRequiresNoClaimsButKeepsTheClaimableList()
    {
        // Arrange
        using var harness = new Harness();
        var board = TestBoards.Open(harness.Root);
        var task = board.AddTask(new AddTaskRequest { Title = "paused", Acceptance = "done", Ready = true });
        _ = harness.Loop.Pause("maintenance");

        // Act
        var status = Json(harness.Dispatch("status"));
        var tick = Json(harness.Dispatch("needs_tick"));
        var forced = Json(harness.Dispatch("needs_tick", "{\"force\":true}"));

        // Assert
        Assert.Equal(task.Id, status.GetProperty("claimable_ready")[0].GetString());
        Assert.Equal(0, status.GetProperty("required_claims").GetInt32());
        Assert.Equal(0, tick.GetProperty("required_claims").GetInt32());
        Assert.Equal(1, forced.GetProperty("required_claims").GetInt32());
    }
}
