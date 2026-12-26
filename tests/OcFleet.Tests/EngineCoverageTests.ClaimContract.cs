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
        FleetBoard board = TestBoards.Open(harness.Root);
        FleetTask task = board.AddTask(new AddTaskRequest { Title = "no touches", Acceptance = "done", Ready = true });

        // Act
        JsonElement status = Json(harness.Dispatch("status"));
        JsonElement tick = Json(harness.Dispatch("needs_tick"));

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

    // Test kind: contract test over the engine loop methods; the claim hook sits on the claim handlers.
    [Fact]
    public void LoopStatusReportsAClaimViolationUntilAClaimThatThrowsIsAttempted()
    {
        // Arrange
        using var harness = new Harness();
        FleetBoard board = TestBoards.Open(harness.Root);
        _ = board.AddTask(new AddTaskRequest { Title = "ready", Acceptance = "done", Ready = true });
        _ = harness.Dispatch("loop_decision", "{}");
        _ = harness.Dispatch("loop_tick", """{"success":true}""");
        JsonElement flagged = Json(harness.Dispatch("loop_status", "{}"));
        _ = harness.Dispatch("loop_decision", "{\"force\":true}");

        // Act
        _ = Assert.ThrowsAny<Exception>(() => harness.Dispatch("claim", """{"id":"T-9999"}"""));
        _ = harness.Dispatch("loop_tick", """{"success":true}""");
        JsonElement cleared = Json(harness.Dispatch("loop_status", "{}"));

        // Assert
        Assert.Equal("claim_not_attempted", flagged.GetProperty("claim_violation").GetString());
        Assert.False(cleared.TryGetProperty("claim_violation", out JsonElement violation) && violation.ValueKind != JsonValueKind.Null);
    }

    // Test kind: contract test over the engine claim_next handler.
    [Fact]
    public void ClaimNextCountsAsAClaimAttempt()
    {
        // Arrange
        using var harness = new Harness();
        _ = TestBoards.Open(harness.Root).AddTask(new AddTaskRequest { Title = "ready", Acceptance = "done", Ready = true });
        _ = harness.Dispatch("loop_decision", "{\"force\":true}");

        // Act
        _ = harness.Dispatch("claim_next", """{"owner":"w"}""");
        _ = harness.Dispatch("loop_tick", """{"success":true}""");
        JsonElement status = Json(harness.Dispatch("loop_status", "{}"));

        // Assert
        Assert.False(status.TryGetProperty("claim_violation", out JsonElement violation) && violation.ValueKind != JsonValueKind.Null);
    }

    [Fact]
    public void PausedStatusRequiresNoClaimsButKeepsTheClaimableList()
    {
        // Arrange
        using var harness = new Harness();
        FleetBoard board = TestBoards.Open(harness.Root);
        FleetTask task = board.AddTask(new AddTaskRequest { Title = "paused", Acceptance = "done", Ready = true });
        _ = harness.Loop.Pause("maintenance");

        // Act
        JsonElement status = Json(harness.Dispatch("status"));
        JsonElement tick = Json(harness.Dispatch("needs_tick"));
        JsonElement forced = Json(harness.Dispatch("needs_tick", "{\"force\":true}"));

        // Assert
        Assert.Equal(task.Id, status.GetProperty("claimable_ready")[0].GetString());
        Assert.Equal(0, status.GetProperty("required_claims").GetInt32());
        Assert.Equal(0, tick.GetProperty("required_claims").GetInt32());
        Assert.Equal(1, forced.GetProperty("required_claims").GetInt32());
    }
}
