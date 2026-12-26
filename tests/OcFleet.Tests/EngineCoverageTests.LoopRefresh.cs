using System.Text.Json;
using OcFleet.Core;

namespace OcFleet.Tests;

public sealed partial class EngineCoverageTests
{
    private const long ThreeHoursMs = 3 * 3_600_000L;
    private const long SixHoursMs = 6 * 3_600_000L;

    private static string RefreshObservation(string session, long? ageMs, long? tokens = 10, bool? tool = false) =>
        JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["session"] = session,
            ["context_age_ms"] = ageMs,
            ["context_tokens"] = tokens,
            ["tool_in_flight"] = tool,
        });

    // The only restart mechanism is the host's existing restart path; this port records each request to it.
    private sealed class RecordingRestartPort
    {
        public List<string> Requests { get; } = [];

        public void Carry(JsonElement verdict)
        {
            if (verdict.GetProperty("restart").GetBoolean())
            {
                Requests.Add(verdict.GetProperty("session").GetString()!);
            }
        }
    }

    // Test kind: collaboration test of the observe command with the board and config ports.
    [Fact]
    public void RefreshObserveRequestsARestartForAStaleContextAtASafePoint()
    {
        // Arrange
        using var harness = new Harness();
        var port = new RecordingRestartPort();

        // Act
        port.Carry(Json(harness.Dispatch("loop_refresh_observe", RefreshObservation("ses-1", SixHoursMs))));

        // Assert
        Assert.Equal(["ses-1"], port.Requests);
    }

    // Test kind: collaboration test; a context that is still fresh is left alone and shows no deferral.
    [Fact]
    public void RefreshObserveKeepsAFreshContext()
    {
        // Arrange
        using var harness = new Harness();

        // Act
        JsonElement result = Json(harness.Dispatch("loop_refresh_observe", RefreshObservation("ses-1", ThreeHoursMs)));

        // Assert
        Assert.Equal(("keep", "fresh", false), (
            result.GetProperty("action").GetString(),
            result.GetProperty("reason").GetString(),
            result.GetProperty("restart").GetBoolean()));
    }

    // Test kind: collaboration guardrail; any work in flight, pending delivery, or tool call gives zero restart calls.
    [Fact]
    public void RefreshObserveNeverRestartsWhileAToolCallIsInFlight()
    {
        // Arrange
        using var harness = new Harness();
        var port = new RecordingRestartPort();

        // Act
        port.Carry(Json(harness.Dispatch("loop_refresh_observe", RefreshObservation("ses-1", SixHoursMs, tool: true))));

        // Assert
        Assert.Empty(port.Requests);
    }

    // Test kind: collaboration guardrail; a claimed task is in-flight work.
    [Fact]
    public void RefreshObserveNeverRestartsWhileATaskIsInFlight()
    {
        // Arrange
        using var harness = new Harness();
        JsonElement created = Json(harness.Dispatch("add", AddReadyTask));
        _ = harness.Dispatch("claim", $$"""{"id":"{{created.GetProperty("id").GetString()}}","owner":"worker"}""");
        var port = new RecordingRestartPort();

        // Act
        JsonElement verdict = Json(harness.Dispatch("loop_refresh_observe", RefreshObservation("ses-1", SixHoursMs)));
        port.Carry(verdict);

        // Assert
        Assert.Equal((0, "workers_in_flight"), (port.Requests.Count, verdict.GetProperty("reason").GetString()));
    }

    // Test kind: collaboration guardrail; a plugin that omits tool_in_flight leaves the fact unknown, never false.
    [Fact]
    public void RefreshObserveTreatsAnAbsentToolFlagAsUnknownAndDefers()
    {
        // Arrange
        using var harness = new Harness();
        var port = new RecordingRestartPort();
        var parameters = $$"""{"session":"ses-1","context_age_ms":{{SixHoursMs}},"context_tokens":10}""";

        // Act
        JsonElement verdict = Json(harness.Dispatch("loop_refresh_observe", parameters));
        port.Carry(verdict);

        // Assert
        Assert.Equal((0, "unknown_field"), (port.Requests.Count, verdict.GetProperty("reason").GetString()));
    }

    // Test kind: contract test of the observe result shape the plugin reads.
    [Fact]
    public void RefreshObserveResultCarriesTheFieldsThePluginReads()
    {
        // Arrange
        using var harness = new Harness();

        // Act
        JsonElement result = Json(harness.Dispatch("loop_refresh_observe", RefreshObservation("ses-1", SixHoursMs)));

        // Assert
        var names = result.EnumerateObject().Select(property => property.Name).Order().ToArray();
        Assert.Equal(["action", "reason", "restart", "session"], names);
    }

    // Test kind: collaboration test of the status read model; the deferral reason is visible and reading never advances it.
    [Fact]
    public void StatusExposesTheLastDeferralReasonAndTheStuckWarning()
    {
        // Arrange
        using var harness = new Harness();
        _ = harness.Dispatch("loop_refresh_observe", RefreshObservation("ses-1", SixHoursMs, tool: true));
        harness.StallClock.Now = harness.StallClock.Now.AddMinutes(61);

        // Act
        JsonElement refresh = Json(harness.Dispatch("status")).GetProperty("loop_refresh");

        // Assert
        Assert.Equal(("tool_in_flight", true), (
            refresh.GetProperty("last_deferral_reason").GetString(),
            refresh.GetProperty("max_deferral_exceeded").GetBoolean()));
        Assert.True(refresh.TryGetProperty("deferred_since", out _));
    }

    // Test kind: collaboration test; a refresh clears the deferral from status.
    [Fact]
    public void StatusShowsNoDeferralOnceTheRefreshProceeds()
    {
        // Arrange
        using var harness = new Harness();
        _ = harness.Dispatch("loop_refresh_observe", RefreshObservation("ses-1", SixHoursMs, tool: true));
        _ = harness.Dispatch("loop_refresh_observe", RefreshObservation("ses-1", SixHoursMs));

        // Act
        JsonElement refresh = Json(harness.Dispatch("status")).GetProperty("loop_refresh");

        // Assert
        Assert.Equal(JsonValueKind.Null, refresh.GetProperty("last_deferral_reason").ValueKind);
    }

    // Test kind: collaboration test; a task blocked after the context began makes the context stale even when young.
    [Fact]
    public void RefreshObserveRefreshesAYoungContextWhenTheBlockedSetChanged()
    {
        // Arrange
        using var harness = new Harness();
        _ = harness.Dispatch("loop_refresh_observe", RefreshObservation("ses-1", ThreeHoursMs));
        JsonElement created = Json(harness.Dispatch("add", AddReadyTask));
        _ = harness.Dispatch("block", $$"""{"id":"{{created.GetProperty("id").GetString()}}","reason":"needs input"}""");
        var port = new RecordingRestartPort();

        // Act
        JsonElement verdict = Json(harness.Dispatch("loop_refresh_observe", RefreshObservation("ses-1", ThreeHoursMs)));
        port.Carry(verdict);

        // Assert
        Assert.Equal((1, "block_disagreement"), (port.Requests.Count, verdict.GetProperty("reason").GetString()));
    }

    // Test kind: collaboration test; with no session there is nothing to restart.
    [Fact]
    public void RefreshObserveWithoutASessionDefersAsUnknown()
    {
        // Arrange
        using var harness = new Harness();
        var parameters = $$"""{"context_age_ms":{{SixHoursMs}},"context_tokens":10,"tool_in_flight":false}""";

        // Act
        JsonElement result = Json(harness.Dispatch("loop_refresh_observe", parameters));

        // Assert
        Assert.Equal("unknown_field", result.GetProperty("reason").GetString());
    }
}
