using System.Text.Json;
using OcFleet.Core;
using OcFleet.Engine;

namespace OcFleet.Tests;

public sealed partial class EngineCoverageTests
{
    private const string AlwaysPeakConfig =
        """{"peak_hour_auto_pause":{"enabled":true,"days":["sun","mon","tue","wed","thu","fri","sat"],"windows":[{"start":"00:00","end":"24:00"}]}}""";

    private const string InvalidPeakConfig =
        """{"peak_hour_auto_pause":{"enabled":true,"days":["xyz"]}}""";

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
        JsonElement result = Json(harness.Dispatch("loop_preflight"));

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
        JsonElement result = Json(harness.Dispatch("status"));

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
        JsonElement result = Json(harness.Dispatch("loop_ticker", """{"action":"claim","owner":"plugin","pid":7}"""));

        // Assert
        Assert.False(result.GetBoolean());
    }

    // Test kind: collaboration test; the observation is the snapshot read by
    // the dispatch that served admission.
    [Fact]
    public void ObservePeakHoursReportsTheSnapshotOfTheLastPauseRead()
    {
        // Arrange
        using var harness = new Harness();
        EnableAlwaysPeak(harness);
        _ = harness.Dispatch("loop_ticker", """{"action":"claim","owner":"plugin","pid":7}""");

        // Act
        PeakHourObservation? observation = harness.ObservePeakHours();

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
        _ = harness.Dispatch("loop_preflight");

        // Act
        PeakHourObservation? observation = harness.ObservePeakHours();

        // Assert
        Assert.Null(observation);
    }

    // Test kind: collaboration test; a manual pause set after a peak window was
    // observed leaves the schedule unevaluated rather than inactive, so no false
    // resume transition can be derived from it.
    [Fact]
    public void ObservePeakHoursIsUnevaluatedWhenAManualMarkerFollowsAPeakPause()
    {
        // Arrange
        using var harness = new Harness();
        EnableAlwaysPeak(harness);
        _ = harness.Dispatch("loop_preflight");
        _ = harness.ObservePeakHours();
        _ = harness.Loop.Pause("maintenance");
        _ = harness.Dispatch("loop_preflight");

        // Act
        PeakHourObservation? observation = harness.ObservePeakHours();

        // Assert
        Assert.Null(observation);
    }

    // Test kind: collaboration test; a config failure is not an inactive window.
    [Fact]
    public void ObservePeakHoursIsUnevaluatedWhenTheSettingIsInvalid()
    {
        // Arrange
        using var harness = new Harness();
        File.WriteAllText(
            Path.Combine(harness.Root, FleetRoot.FleetDir, FleetRoot.ConfigName),
            InvalidPeakConfig);
        _ = harness.Dispatch("loop_preflight");

        // Act
        PeakHourObservation? observation = harness.ObservePeakHours();

        // Assert
        Assert.Null(observation);
    }

    // Test kind: collaboration test; the real decision path with an invalid
    // peak-hour setting still returns a decision carrying the diagnostic.
    [Fact]
    public void LoopDecisionReturnsTheConfigDiagnosticForAnInvalidPeakSetting()
    {
        // Arrange
        using var harness = new Harness();
        File.WriteAllText(
            Path.Combine(harness.Root, FleetRoot.FleetDir, FleetRoot.ConfigName),
            InvalidPeakConfig);

        // Act
        JsonElement result = Json(harness.Dispatch("loop_decision", "{}"));

        // Assert
        Assert.Contains("peak_hour_auto_pause", result.GetProperty("config_diagnostic").GetString(), StringComparison.Ordinal);
    }

    // Test kind: collaboration test; real status admission with an invalid setting.
    [Fact]
    public void StatusStaysAvailableForAnInvalidPeakSetting()
    {
        // Arrange
        using var harness = new Harness();
        File.WriteAllText(
            Path.Combine(harness.Root, FleetRoot.FleetDir, FleetRoot.ConfigName),
            InvalidPeakConfig);

        // Act
        JsonElement result = Json(harness.Dispatch("status"));

        // Assert
        Assert.False(result.GetProperty("paused").GetBoolean());
    }

    // Test kind: collaboration test; the observation is consumed once.
    [Fact]
    public void ObservePeakHoursIsClearedAfterItIsRead()
    {
        // Arrange
        using var harness = new Harness();
        _ = harness.Dispatch("loop_preflight");
        _ = harness.ObservePeakHours();

        // Act
        PeakHourObservation? observation = harness.ObservePeakHours();

        // Assert
        Assert.Null(observation);
    }

    // Test kind: collaboration test; loop_status feeds the same observation
    // so the automatic polling path sees the schedule.
    [Fact]
    public void LoopStatusObservesThePeakPause()
    {
        // Arrange
        using var harness = new Harness();
        EnableAlwaysPeak(harness);
        _ = harness.Dispatch("loop_status", "{}");

        // Act
        PeakHourObservation? observation = harness.ObservePeakHours();

        // Assert
        Assert.Equal(new PeakHourObservation(true, "00:00-24:00"), observation);
    }

    // Test kind: collaboration test; resume reports the effective pause when
    // only the manual marker was cleared.
    [Fact]
    public void LoopResumeKeepsReportingThePeakPause()
    {
        // Arrange
        using var harness = new Harness();
        EnableAlwaysPeak(harness);
        _ = harness.Loop.Pause("maintenance");

        // Act
        JsonElement result = Json(harness.Dispatch("loop_resume"));

        // Assert
        Assert.True(result.GetProperty("paused").GetBoolean());
        Assert.Equal("peak_hours", result.GetProperty("paused_source").GetString());
        Assert.Contains("peak hours", result.GetProperty("paused_reason").GetString(), StringComparison.Ordinal);
    }

    // Test kind: collaboration test; preflight reports a skipped schedule.
    [Fact]
    public void LoopPreflightReportsTheConfigDiagnosticWithoutPausing()
    {
        // Arrange
        using var harness = new Harness();
        File.WriteAllText(
            Path.Combine(harness.Root, FleetRoot.FleetDir, FleetRoot.ConfigName),
            """{"peak_hour_auto_pause":{"enabled":true,"days":["xyz"]}}""");

        // Act
        JsonElement result = Json(harness.Dispatch("loop_preflight"));

        // Assert
        Assert.False(result.GetProperty("paused").GetBoolean());
        Assert.Contains("peak_hour_auto_pause", result.GetProperty("config_diagnostic").GetString(), StringComparison.Ordinal);
    }

    // Test kind: collaboration test; loop_decision feeds the observation.
    [Fact]
    public void LoopDecisionObservesThePeakPause()
    {
        // Arrange
        using var harness = new Harness();
        EnableAlwaysPeak(harness);
        _ = harness.Dispatch("loop_decision", "{}");

        // Act
        PeakHourObservation? observation = harness.ObservePeakHours();

        // Assert
        Assert.Equal(new PeakHourObservation(true, "00:00-24:00"), observation);
    }
}
