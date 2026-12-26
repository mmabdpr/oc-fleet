using System.Text.Json;
using OcFleet.Core;
using OcFleet.Core.Engine;
using OcFleet.Engine;

namespace OcFleet.Tests;

public sealed partial class EngineCoverageTests
{
    private static readonly string[] CreateFenceMethods = ["loop_create_reserve", "loop_create_resolve", "loop_create_release"];

    private static string CreateParams(string id, long? generation = null, string? session = null) =>
        JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["id"] = id,
            ["generation"] = generation,
            ["session"] = session,
        }.Where(pair => pair.Value is not null).ToDictionary(pair => pair.Key, pair => pair.Value));

    // Test kind: collaboration test through the engine dispatch.
    [Fact]
    public void LoopCreateReserveRefusesASecondCreateWhileOneIsUnresolved()
    {
        // Arrange
        using var harness = new Harness();

        // Act
        var first = Json(harness.Dispatch("loop_create_reserve", CreateParams("create_1")));
        var second = Json(harness.Dispatch("loop_create_reserve", CreateParams("create_2")));

        // Assert
        Assert.Equal("reserved", first.GetProperty("action").GetString());
        Assert.Equal(1, first.GetProperty("generation").GetInt64());
        Assert.Equal("pending", second.GetProperty("action").GetString());
        Assert.Equal("create_1", second.GetProperty("pending").GetString());
    }

    // Test kind: collaboration test through the engine dispatch.
    [Fact]
    public void LoopCreateResolveStoresTheSessionAndClearsTheReservation()
    {
        // Arrange
        using var harness = new Harness();
        var reserved = Json(harness.Dispatch("loop_create_reserve", CreateParams("create_1")));

        // Act
        var resolved = Json(harness.Dispatch(
            "loop_create_resolve", CreateParams("create_1", reserved.GetProperty("generation").GetInt64(), "ses_new")));
        var next = Json(harness.Dispatch("loop_create_reserve", CreateParams("create_2")));

        // Assert
        Assert.Equal("resolved", resolved.GetProperty("action").GetString());
        Assert.Equal(JsonValueKind.Null, resolved.GetProperty("pending").ValueKind);
        Assert.Equal("reserved", next.GetProperty("action").GetString());
    }

    // Test kind: collaboration test through the engine dispatch.
    [Fact]
    public void LoopCreateReleaseClearsTheReservationOnlyForTheMatchingId()
    {
        // Arrange
        using var harness = new Harness();
        var generation = Json(harness.Dispatch("loop_create_reserve", CreateParams("create_1"))).GetProperty("generation").GetInt64();

        // Act
        var wrong = Json(harness.Dispatch("loop_create_release", CreateParams("create_9", generation)));
        var released = Json(harness.Dispatch("loop_create_release", CreateParams("create_1", generation)));

        // Assert
        Assert.Equal("stale", wrong.GetProperty("action").GetString());
        Assert.Equal("create_1", wrong.GetProperty("pending").GetString());
        Assert.Equal("released", released.GetProperty("action").GetString());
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
        var generation = Json(harness.Dispatch("loop_create_reserve", CreateParams("create_1"))).GetProperty("generation").GetInt64();

        // Act
        var stale = Json(harness.Dispatch("loop_create_resolve", CreateParams("create_1", generation - 1, "ses_late")));
        var second = Json(harness.Dispatch("loop_create_reserve", CreateParams("create_2")));

        // Assert
        Assert.Equal("stale", stale.GetProperty("action").GetString());
        Assert.Equal("create_1", stale.GetProperty("pending").GetString());
        Assert.Equal("pending", second.GetProperty("action").GetString());
    }

    // Test kind: state-based unit test.
    [Fact]
    public void LoopCreateRejectsAGenerationThatIsNotANumber()
    {
        // Arrange
        using var harness = new Harness();

        // Act
        var error = Assert.Throws<FleetException>(() =>
            harness.Dispatch("loop_create_release", """{"id":"create_1","generation":"abc"}"""));

        // Assert
        Assert.Equal("invalid_params", error.Code);
    }

    // Test kind: state-based unit test (CQRS guardrail: the create fence methods are commands).
    [Fact]
    public void LoopCreateFenceMethodsAreCommands()
    {
        // Act
        var kinds = CreateFenceMethods
            .Select(EngineMethods.Classify)
            .ToArray();

        // Assert
        Assert.Equal([EngineDispatchKind.Command, EngineDispatchKind.Command, EngineDispatchKind.Command], kinds);
    }
}
