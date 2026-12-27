using System.Text.Json;
using OcFleet.Core;
using OcFleet.Core.Engine;
using OcFleet.Engine;

namespace OcFleet.Tests;

public sealed partial class EngineCoverageTests
{
    private static readonly string[] CreateFenceMethods = ["loop_create_reserve", "loop_create_resolve", "loop_create_release"];

    private static string CreateParams(string id, string? owner = null, long? generation = null, string? session = null) =>
        JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["id"] = id,
            ["owner"] = owner,
            ["generation"] = generation,
            ["session"] = session,
        }.Where(pair => pair.Value is not null).ToDictionary(pair => pair.Key, pair => pair.Value));

    private static void AcquireCreateLease(Harness harness, string owner = "owner-a") =>
        harness.Dispatch("loop_lease_acquire", JsonSerializer.Serialize(new { owner }));

    // Test kind: collaboration test through the engine dispatch.
    [Fact]
    public void LoopCreateReserveRefusesASecondCreateWhileOneIsUnresolved()
    {
        // Arrange
        using var harness = new Harness();
        AcquireCreateLease(harness);
        harness.Dispatch("loop_create_reserve", CreateParams("create_1", owner: "owner-a", generation: 0));

        // Act
        JsonElement second = Json(harness.Dispatch(
            "loop_create_reserve", CreateParams("create_2", owner: "owner-a", generation: 1)));

        // Assert
        Assert.Equal("pending", second.GetProperty("action").GetString());
        Assert.Equal(1, second.GetProperty("generation").GetInt64());
        Assert.Equal("create_1", second.GetProperty("pending").GetString());
    }

    // Test kind: collaboration test through the engine dispatch.
    [Fact]
    public void LoopCreateReserveAdmitsANewCreateAfterThePreviousOneResolves()
    {
        // Arrange
        using var harness = new Harness();
        AcquireCreateLease(harness);
        harness.Dispatch("loop_create_reserve", CreateParams("create_1", owner: "owner-a", generation: 0));
        harness.Dispatch("loop_create_resolve", CreateParams("create_1", generation: 1, session: "ses_new"));

        // Act
        JsonElement next = Json(harness.Dispatch(
            "loop_create_reserve", CreateParams("create_2", owner: "owner-a", generation: 2)));

        // Assert
        Assert.Equal("reserved", next.GetProperty("action").GetString());
        Assert.Equal(3, next.GetProperty("generation").GetInt64());
        Assert.Equal("create_2", next.GetProperty("pending").GetString());
    }

    // Test kind: collaboration test through the engine dispatch.
    [Fact]
    public void LoopCreateResolveStoresTheSessionAndClearsTheReservation()
    {
        // Arrange
        using var harness = new Harness();
        AcquireCreateLease(harness);
        harness.Dispatch("loop_create_reserve", CreateParams("create_1", owner: "owner-a", generation: 0));

        // Act
        JsonElement resolved = Json(harness.Dispatch(
            "loop_create_resolve", CreateParams("create_1", generation: 1, session: "ses_new")));

        // Assert
        Assert.Equal("resolved", resolved.GetProperty("action").GetString());
        Assert.Equal(2, resolved.GetProperty("generation").GetInt64());
        Assert.Equal(JsonValueKind.Null, resolved.GetProperty("pending").ValueKind);
    }

    // Test kind: collaboration test through the engine dispatch.
    [Fact]
    public void LoopCreateReleaseRefusesAnIdThatDoesNotMatchTheReservation()
    {
        // Arrange
        using var harness = new Harness();
        AcquireCreateLease(harness);
        harness.Dispatch("loop_create_reserve", CreateParams("create_1", owner: "owner-a", generation: 0));

        // Act
        JsonElement wrong = Json(harness.Dispatch("loop_create_release", CreateParams("create_9", generation: 1)));

        // Assert
        Assert.Equal("stale", wrong.GetProperty("action").GetString());
        Assert.Equal("create_1", wrong.GetProperty("pending").GetString());
    }

    // Test kind: collaboration test through the engine dispatch.
    [Fact]
    public void LoopCreateReleaseClearsTheMatchingReservation()
    {
        // Arrange
        using var harness = new Harness();
        AcquireCreateLease(harness);
        harness.Dispatch("loop_create_reserve", CreateParams("create_1", owner: "owner-a", generation: 0));

        // Act
        JsonElement released = Json(harness.Dispatch(
            "loop_create_release", CreateParams("create_1", generation: 1)));

        // Assert
        Assert.Equal("released", released.GetProperty("action").GetString());
        Assert.Equal(2, released.GetProperty("generation").GetInt64());
        Assert.Equal(JsonValueKind.Null, released.GetProperty("pending").ValueKind);
    }

    // Test kind: collaboration test through the engine dispatch (delayed success
    // after takeover: the stale resolve must neither clear the reservation nor
    // admit a second create).
    [Fact]
    public void LoopCreateResolveWithAStaleGenerationKeepsTheReservation()
    {
        // Arrange
        using var harness = new Harness();
        AcquireCreateLease(harness);
        harness.Dispatch("loop_create_reserve", CreateParams("create_1", owner: "owner-a", generation: 0));

        // Act
        JsonElement stale = Json(harness.Dispatch(
            "loop_create_resolve", CreateParams("create_1", generation: 0, session: "ses_late")));

        // Assert
        Assert.Equal("stale", stale.GetProperty("action").GetString());
        Assert.Equal(1, stale.GetProperty("generation").GetInt64());
        Assert.Equal("create_1", stale.GetProperty("pending").GetString());
    }

    // Test kind: collaboration test through the engine dispatch.
    [Fact]
    public void LoopCreateReserveStillRefusesAfterAStaleResolve()
    {
        // Arrange
        using var harness = new Harness();
        AcquireCreateLease(harness);
        harness.Dispatch("loop_create_reserve", CreateParams("create_1", owner: "owner-a", generation: 0));
        harness.Dispatch("loop_create_resolve", CreateParams("create_1", generation: 0, session: "ses_late"));

        // Act
        JsonElement second = Json(harness.Dispatch(
            "loop_create_reserve", CreateParams("create_2", owner: "owner-a", generation: 1)));

        // Assert
        Assert.Equal("pending", second.GetProperty("action").GetString());
        Assert.Equal("create_1", second.GetProperty("pending").GetString());
    }

    // Test kind: state-based unit test.
    [Fact]
    public void LoopCreateRejectsAGenerationThatIsNotANumber()
    {
        // Arrange
        using var harness = new Harness();

        // Act
        FleetException error = Assert.Throws<FleetException>(() =>
            harness.Dispatch("loop_create_release", """{"id":"create_1","generation":"abc"}"""));

        // Assert
        Assert.Equal("invalid_params", error.Code);
    }

    // Test kind: state-based unit test (CQRS guardrail: the create fence methods are commands).
    [Fact]
    public void LoopCreateFenceMethodsAreCommands()
    {
        // Act
        EngineDispatchKind[] kinds = CreateFenceMethods
            .Select(EngineMethods.Classify)
            .ToArray();

        // Assert
        Assert.Equal([EngineDispatchKind.Command, EngineDispatchKind.Command, EngineDispatchKind.Command], kinds);
    }
}
