using OcFleet.Core;
using TaskStatus = OcFleet.Core.TaskStatus;

namespace OcFleet.Tests;

/// <summary>
/// Fencing of a retired loop session through the engine dispatch: a fenced
/// session can no longer claim or report, and the tasks it owned are released.
/// Test kind for every case: collaboration test through the engine dispatch.
/// </summary>
public sealed partial class EngineCoverageTests
{
    private static string SessionParams(string session) => $$"""{"session":"{{session}}"}""";

    private static FleetTask ClaimedBy(Harness harness, string session)
    {
        var board = TestBoards.Open(harness.Root);
        var task = board.AddTask(new AddTaskRequest { Title = "owned", Acceptance = "done", Ready = true });
        return board.ClaimTask(task.Id, "fleet-worker", session, null);
    }

    [Fact]
    public void FencedSessionCannotClaimAndNothingIsRecorded()
    {
        // Arrange
        using var harness = new Harness();
        var task = TestBoards.Open(harness.Root).AddTask(new AddTaskRequest { Title = "ready", Acceptance = "done", Ready = true });
        _ = harness.Dispatch("loop_fence", SessionParams("ses_old"));

        // Act
        var error = Assert.Throws<FleetException>(() =>
            harness.Dispatch("claim", $$"""{"id":"{{task.Id}}","session":"ses_old"}"""));

        // Assert
        Assert.Equal("loop_fenced", error.Code);
        Assert.Equal(TaskStatus.Ready, TestBoards.Open(harness.Root).GetTask(task.Id, false, false).Status);
    }

    [Theory]
    [InlineData("claim_next")]
    [InlineData("tool")]
    public void FencedSessionIsRefusedOnEveryGuardedRoute(string method)
    {
        // Arrange
        using var harness = new Harness();
        _ = harness.Dispatch("loop_fence", SessionParams("ses_old"));

        // Act
        var error = Assert.Throws<FleetException>(() => harness.Dispatch(method, SessionParams("ses_old")));

        // Assert
        Assert.Equal("loop_fenced", error.Code);
    }

    [Fact]
    public void FencedSessionRefusalNamesTheLoopSession()
    {
        // Arrange
        using var harness = new Harness();
        _ = harness.Dispatch("loop_fence", SessionParams("ses_old"));

        // Act
        var error = Assert.Throws<FleetException>(() => harness.Dispatch("claim_next", SessionParams("ses_old")));

        // Assert
        Assert.Equal("this loop session was retired by a restart; it may not claim tasks or report ticks", error.Message);
    }

    [Fact]
    public void UnfencedSessionStillClaims()
    {
        // Arrange
        using var harness = new Harness();
        var task = TestBoards.Open(harness.Root).AddTask(new AddTaskRequest { Title = "ready", Acceptance = "done", Ready = true });
        _ = harness.Dispatch("loop_fence", SessionParams("ses_old"));

        // Act
        var claimed = Json(harness.Dispatch("claim", $$"""{"id":"{{task.Id}}","session":"ses_new"}"""));

        // Assert
        Assert.Equal("ses_new", claimed.GetProperty("owner_session").GetString());
    }

    [Fact]
    public void FenceRequeuesTheTasksTheRetiredSessionOwned()
    {
        // Arrange
        using var harness = new Harness();
        var task = ClaimedBy(harness, "ses_old");

        // Act
        var reply = Json(harness.Dispatch("loop_fence", SessionParams("ses_old")));

        // Assert
        Assert.Equal("fenced", reply.GetProperty("action").GetString());
        Assert.Equal(task.Id, reply.GetProperty("requeued")[0].GetString());
        Assert.Equal(TaskStatus.Ready, TestBoards.Open(harness.Root).GetTask(task.Id, false, false).Status);
    }

    [Fact]
    public void FenceLeavesTasksOwnedByOtherSessionsInProgress()
    {
        // Arrange
        using var harness = new Harness();
        var task = ClaimedBy(harness, "ses_other");

        // Act
        var reply = Json(harness.Dispatch("loop_fence", SessionParams("ses_old")));

        // Assert
        Assert.Equal(0, reply.GetProperty("requeued").GetArrayLength());
        Assert.Equal(TaskStatus.Doing, TestBoards.Open(harness.Root).GetTask(task.Id, false, false).Status);
    }

    [Fact]
    public void FenceIsIdempotent()
    {
        // Arrange
        using var harness = new Harness();
        _ = harness.Dispatch("loop_fence", SessionParams("ses_old"));

        // Act
        var again = Json(harness.Dispatch("loop_fence", SessionParams("ses_old")));

        // Assert
        Assert.Equal("already_fenced", again.GetProperty("action").GetString());
    }

    [Fact]
    public void RecoverReleasesAFencedOwnerEvenWhenTheHostReportsItAlive()
    {
        // Arrange
        using var harness = new Harness();
        _ = harness.Dispatch("loop_fence", SessionParams("ses_old"));
        var task = ClaimedBy(harness, "ses_old");

        // Act
        _ = harness.Dispatch("recover", "{}");

        // Assert
        Assert.Equal(TaskStatus.Ready, TestBoards.Open(harness.Root).GetTask(task.Id, false, false).Status);
    }

    [Fact]
    public void PlaceRecordsTheReplacement()
    {
        // Arrange
        using var harness = new Harness();
        _ = harness.Dispatch("loop_fence", SessionParams("ses_old"));

        // Act
        var placed = Json(harness.Dispatch("loop_place", SessionParams("ses_new")));

        // Assert
        Assert.Equal("placed", placed.GetProperty("action").GetString());
        Assert.Equal("ses_new", placed.GetProperty("placement").GetString());
    }

    [Fact]
    public void PlaceRefusesAFencedSession()
    {
        // Arrange
        using var harness = new Harness();
        _ = harness.Dispatch("loop_fence", SessionParams("ses_old"));

        // Act
        var refused = Json(harness.Dispatch("loop_place", SessionParams("ses_old")));

        // Assert
        Assert.Equal("refused", refused.GetProperty("action").GetString());
    }

    [Fact]
    public void FenceLeavesAnInProgressTaskWithoutAnOwnerSessionAlone()
    {
        // Arrange
        using var harness = new Harness();
        var board = TestBoards.Open(harness.Root);
        var added = board.AddTask(new AddTaskRequest { Title = "unowned", Acceptance = "done", Ready = true });
        var task = board.ClaimTask(added.Id, "fleet-worker", null, null);

        // Act
        var reply = Json(harness.Dispatch("loop_fence", SessionParams("ses_old")));

        // Assert
        Assert.Equal(0, reply.GetProperty("requeued").GetArrayLength());
        Assert.Equal(TaskStatus.Doing, TestBoards.Open(harness.Root).GetTask(task.Id, false, false).Status);
    }
}
