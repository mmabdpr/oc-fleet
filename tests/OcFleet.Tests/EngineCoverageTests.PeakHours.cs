using System.Text.Json;
using OcFleet.Core;
using OcFleet.Engine;

namespace OcFleet.Tests;

public sealed partial class EngineCoverageTests
{
    private const string AlwaysPeakConfig =
        """{"peak_hour_auto_pause":{"enabled":true,"days":["sun","mon","tue","wed","thu","fri","sat"],"windows":[{"start":"00:00","end":"24:00"}]}}""";

    private static void EnableAlwaysPeak(Harness harness) =>
        File.WriteAllText(
            Path.Combine(harness.Root, FleetRoot.FleetDir, FleetRoot.ConfigName),
            AlwaysPeakConfig);

    // Test kind: collaboration test of preflight with the loop port.
    [Fact]
    public void LoopPreflightReportsThePeakHourReason()
    {
        // Arrange
        using var harness = new Harness();
        EnableAlwaysPeak(harness);

        // Act
        var result = Json(harness.Dispatch("loop_preflight"));

        // Assert
        Assert.True(result.GetProperty("paused").GetBoolean());
        Assert.Contains("peak hours", result.GetProperty("paused_reason").GetString(), StringComparison.Ordinal);
    }

    // Test kind: collaboration test; status shares the same effective pause.
    [Fact]
    public void StatusReportsThePeakHourPauseAndSuppressesTicks()
    {
        // Arrange
        using var harness = new Harness();
        EnableAlwaysPeak(harness);

        // Act
        var result = Json(harness.Dispatch("status"));

        // Assert
        Assert.True(result.GetProperty("paused").GetBoolean());
        Assert.False(result.GetProperty("needs_tick").GetBoolean());
        Assert.Contains("peak hours", result.GetProperty("paused_reason").GetString(), StringComparison.Ordinal);
    }

    // Test kind: collaboration test; ticker admission uses the same pause.
    [Fact]
    public void LoopTickerDeniesAClaimDuringPeakHours()
    {
        // Arrange
        using var harness = new Harness();
        EnableAlwaysPeak(harness);

        // Act
        var result = Json(harness.Dispatch("loop_ticker", """{"action":"claim","owner":"plugin","pid":7}"""));

        // Assert
        Assert.False(result.GetBoolean());
    }

    // Test kind: collaboration test; the observation reports the derived pause.
    [Fact]
    public void ObservePeakHoursReportsTheActiveWindow()
    {
        // Arrange
        using var harness = new Harness();
        EnableAlwaysPeak(harness);
        var engine = harness.CreateEngine();

        // Act
        var observation = engine.ObservePeakHours();

        // Assert
        Assert.Equal(new PeakHourObservation(true, "00:00-24:00"), observation);
    }

    // Test kind: collaboration test; a manual marker is not a peak pause.
    [Fact]
    public void ObservePeakHoursIgnoresTheManualMarker()
    {
        // Arrange
        using var harness = new Harness();
        _ = harness.Loop.Pause("maintenance");
        var engine = harness.CreateEngine();

        // Act
        var observation = engine.ObservePeakHours();

        // Assert
        Assert.Equal(new PeakHourObservation(false, null), observation);
    }
}
