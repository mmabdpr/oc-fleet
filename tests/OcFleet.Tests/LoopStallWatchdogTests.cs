using OcFleet.Core;

namespace OcFleet.Tests;

// Test kind: state-based unit tests; the watchdog is pure given a fake clock.
public sealed class LoopStallWatchdogTests
{
    private const int Threshold = 10;
    private static readonly DateTimeOffset Start = new(2026, 1, 5, 12, 0, 0, TimeSpan.Zero);

    private sealed class FakeClock(DateTimeOffset start) : IClock
    {
        public DateTimeOffset Now { get; set; } = start;

        public DateTimeOffset UtcNow => Now;

        public void Sleep(TimeSpan duration) => Now += duration;
    }

    private static LoopStallObservation Busy(
        string? session = "ses-1",
        DateTimeOffset? activity = null,
        bool needsTick = true,
        int inFlight = 0,
        bool paused = false,
        bool? busy = true,
        int forms = 0) =>
        new(needsTick, inFlight, paused, session, busy, forms, activity ?? Start);

    [Fact]
    public void ZeroThresholdDisablesTheWatchdog()
    {
        // Arrange
        var watchdog = new LoopStallWatchdog(new FakeClock(Start));

        // Act
        LoopStallDecision decision = watchdog.Observe(Busy(), 0);

        // Assert
        Assert.False(decision.Restart);
        Assert.Equal(LoopStallStates.Disabled, decision.Snapshot.State);
    }

    [Theory]
    [InlineData("no-work")]
    [InlineData("in-flight")]
    [InlineData("paused")]
    [InlineData("form")]
    [InlineData("no-session")]
    [InlineData("blank-session")]
    [InlineData("not-busy")]
    public void NonActionableObservationsStayIdle(string reason)
    {
        // Arrange
        var clock = new FakeClock(Start);
        var watchdog = new LoopStallWatchdog(clock);
        LoopStallObservation observation = reason switch
        {
            "no-work" => Busy(needsTick: false),
            "in-flight" => Busy(inFlight: 1),
            "paused" => Busy(paused: true),
            "form" => Busy(forms: 1),
            "no-session" => Busy(session: null),
            "blank-session" => Busy(session: "  "),
            _ => Busy(busy: false),
        };
        clock.Now = Start.AddHours(1);

        // Act
        LoopStallDecision decision = watchdog.Observe(observation, Threshold);

        // Assert
        Assert.False(decision.Restart);
        Assert.Equal(LoopStallStates.Idle, decision.Snapshot.State);
    }

    [Fact]
    public void SilenceBelowTheThresholdIsWatching()
    {
        // Arrange
        var clock = new FakeClock(Start);
        var watchdog = new LoopStallWatchdog(clock);
        clock.Now = Start.AddMinutes(Threshold).AddSeconds(-1);

        // Act
        LoopStallDecision decision = watchdog.Observe(Busy(activity: Start), Threshold);

        // Assert
        Assert.False(decision.Restart);
        Assert.Equal(LoopStallStates.Watching, decision.Snapshot.State);
        Assert.Equal("ses-1", decision.Snapshot.Session);
    }

    [Fact]
    public void SilenceAtTheThresholdRequestsOneRestart()
    {
        // Arrange
        var clock = new FakeClock(Start);
        var watchdog = new LoopStallWatchdog(clock);
        _ = watchdog.Observe(Busy(activity: Start), Threshold);
        clock.Now = Start.AddMinutes(Threshold);

        // Act
        LoopStallDecision decision = watchdog.Observe(Busy(activity: Start), Threshold);

        // Assert
        Assert.True(decision.Restart);
        Assert.Equal("ses-1", decision.Session);
        Assert.True(decision.Snapshot.Stalled);
        Assert.Equal(Threshold * 60, decision.Snapshot.ElapsedSeconds);
    }

    [Fact]
    public void ARepeatedStalledPollDoesNotRestartAgainInsideTheThreshold()
    {
        // Arrange
        var clock = new FakeClock(Start);
        var watchdog = new LoopStallWatchdog(clock);
        _ = watchdog.Observe(Busy(activity: Start), Threshold);
        clock.Now = Start.AddMinutes(Threshold);
        _ = watchdog.Observe(Busy(activity: Start), Threshold);
        clock.Now = Start.AddMinutes(Threshold + 1);

        // Act
        LoopStallDecision decision = watchdog.Observe(Busy(activity: Start), Threshold);

        // Assert
        Assert.False(decision.Restart);
        Assert.True(decision.Snapshot.Stalled);
    }

    [Fact]
    public void AStallThatPersistsAFullThresholdAfterTheRequestRetries()
    {
        // Arrange
        var clock = new FakeClock(Start);
        var watchdog = new LoopStallWatchdog(clock);
        _ = watchdog.Observe(Busy(activity: Start), Threshold);
        clock.Now = Start.AddMinutes(Threshold);
        _ = watchdog.Observe(Busy(activity: Start), Threshold);
        clock.Now = Start.AddMinutes(Threshold * 2);

        // Act
        LoopStallDecision decision = watchdog.Observe(Busy(activity: Start), Threshold);

        // Assert
        Assert.True(decision.Restart);
    }

    [Fact]
    public void ToolActivityResetsTheSilence()
    {
        // Arrange
        var clock = new FakeClock(Start);
        var watchdog = new LoopStallWatchdog(clock);
        _ = watchdog.Observe(Busy(activity: Start), Threshold);
        clock.Now = Start.AddMinutes(Threshold + 5);

        // Act
        LoopStallDecision decision = watchdog.Observe(Busy(activity: Start.AddMinutes(Threshold + 4)), Threshold);

        // Assert
        Assert.False(decision.Restart);
        Assert.Equal(LoopStallStates.Watching, decision.Snapshot.State);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MissingHostTelemetryIsUnknownAndNeverRestarts(bool nullBusy)
    {
        // Arrange
        var clock = new FakeClock(Start);
        var watchdog = new LoopStallWatchdog(clock);
        LoopStallObservation observation = nullBusy
            ? Busy(busy: null)
            : new LoopStallObservation(true, 0, false, "ses-1", true, 0, null);
        clock.Now = Start.AddHours(2);

        // Act
        LoopStallDecision decision = watchdog.Observe(observation, Threshold);

        // Assert
        Assert.False(decision.Restart);
        Assert.Equal(LoopStallStates.Unknown, decision.Snapshot.State);
    }

    [Fact]
    public void ANewSessionGenerationStartsAFreshTimerAndForgetsOutcomes()
    {
        // Arrange
        var clock = new FakeClock(Start);
        var watchdog = new LoopStallWatchdog(clock);
        _ = watchdog.Observe(Busy(session: "old", activity: Start), Threshold);
        watchdog.RecordOutcome("old", "restarted");
        clock.Now = Start.AddMinutes(Threshold + 1);

        // Act
        LoopStallDecision decision = watchdog.Observe(Busy(session: "new", activity: Start), Threshold);

        // Assert
        Assert.False(decision.Restart);
        Assert.Null(decision.Snapshot.LastOutcome);
        Assert.Equal(LoopStallStates.Watching, decision.Snapshot.State);
    }

    [Fact]
    public void ActivityBeforeTheSessionWasFirstSeenDoesNotCountAsSilence()
    {
        // Arrange
        var clock = new FakeClock(Start);
        var watchdog = new LoopStallWatchdog(clock);
        clock.Now = Start.AddHours(3);

        // Act
        LoopStallDecision decision = watchdog.Observe(Busy(activity: Start), Threshold);

        // Assert
        Assert.False(decision.Restart);
        Assert.Equal(0, decision.Snapshot.ElapsedSeconds);
    }

    [Fact]
    public void RecordOutcomeIsKeptForTheWatchedSessionOnly()
    {
        // Arrange
        var watchdog = new LoopStallWatchdog(new FakeClock(Start));
        _ = watchdog.Observe(Busy(), Threshold);
        watchdog.RecordOutcome("other", "failed");
        watchdog.RecordOutcome("ses-1", "restarted");

        // Act
        LoopStallSnapshot snapshot = watchdog.Snapshot(Threshold);

        // Assert
        Assert.Equal("restarted", snapshot.LastOutcome);
    }

    [Fact]
    public void SnapshotIsAPureReadThatBecomesStalledWithTime()
    {
        // Arrange
        var clock = new FakeClock(Start);
        var watchdog = new LoopStallWatchdog(clock);
        _ = watchdog.Observe(Busy(activity: Start), Threshold);
        clock.Now = Start.AddMinutes(Threshold + 1);

        // Act
        LoopStallSnapshot first = watchdog.Snapshot(Threshold);
        LoopStallDecision again = watchdog.Observe(Busy(activity: Start), Threshold);

        // Assert
        Assert.True(first.Stalled);
        Assert.True(again.Restart);
    }

    [Fact]
    public void SnapshotReportsDisabledForAZeroThresholdAndIdleBeforeAnyPoll()
    {
        // Arrange
        var watchdog = new LoopStallWatchdog(new FakeClock(Start));

        // Act
        LoopStallSnapshot disabled = watchdog.Snapshot(0);
        LoopStallSnapshot idle = watchdog.Snapshot(Threshold);

        // Assert
        Assert.Equal(LoopStallStates.Disabled, disabled.State);
        Assert.Equal(LoopStallStates.Idle, idle.State);
    }

    [Fact]
    public void ReEnablingAfterDisabledReportsIdleUntilTheNextPoll()
    {
        // Arrange
        var watchdog = new LoopStallWatchdog(new FakeClock(Start));
        _ = watchdog.Observe(Busy(), 0);

        // Act
        LoopStallSnapshot snapshot = watchdog.Snapshot(Threshold);

        // Assert
        Assert.Equal(LoopStallStates.Idle, snapshot.State);
    }

    private static LoopStallObservation Violating() => Busy() with { ClaimViolation = true };

    [Fact]
    public void ClaimViolationNudgesBeforeTheRestart()
    {
        // Arrange
        var clock = new FakeClock(Start);
        var watchdog = new LoopStallWatchdog(clock);
        _ = watchdog.Observe(Violating(), Threshold);
        clock.Now = Start.AddMinutes(Threshold);

        // Act
        LoopStallDecision first = watchdog.Observe(Violating(), Threshold);

        // Assert
        Assert.True(first.Nudge);
        Assert.False(first.Restart);
        Assert.Null(first.Session);
    }

    [Fact]
    public void RestartFollowsTheNudgeOnTheNextDueObservation()
    {
        // Arrange
        var clock = new FakeClock(Start);
        var watchdog = new LoopStallWatchdog(clock);
        _ = watchdog.Observe(Violating(), Threshold);
        clock.Now = Start.AddMinutes(Threshold);
        _ = watchdog.Observe(Violating(), Threshold);
        clock.Now = Start.AddMinutes(2 * Threshold);

        // Act
        LoopStallDecision second = watchdog.Observe(Violating(), Threshold);

        // Assert
        Assert.False(second.Nudge);
        Assert.True(second.Restart);
        Assert.Equal("ses-1", second.Session);
    }

    [Fact]
    public void StallWithoutAClaimViolationRestartsWithoutANudge()
    {
        // Arrange
        var clock = new FakeClock(Start);
        var watchdog = new LoopStallWatchdog(clock);
        _ = watchdog.Observe(Busy(), Threshold);
        clock.Now = Start.AddMinutes(Threshold);

        // Act
        LoopStallDecision decision = watchdog.Observe(Busy(), Threshold);

        // Assert
        Assert.True(decision.Restart);
        Assert.False(decision.Nudge);
    }

    [Fact]
    public void ActivityRearmsTheNudgeForTheNextStall()
    {
        // Arrange
        var clock = new FakeClock(Start);
        var watchdog = new LoopStallWatchdog(clock);
        _ = watchdog.Observe(Violating(), Threshold);
        clock.Now = Start.AddMinutes(Threshold);
        _ = watchdog.Observe(Violating(), Threshold);
        clock.Now = Start.AddMinutes(Threshold + 1);
        _ = watchdog.Observe(Busy(activity: clock.Now) with { ClaimViolation = true }, Threshold);
        clock.Now = Start.AddMinutes((2 * Threshold) + 1);

        // Act
        LoopStallDecision decision = watchdog.Observe(Busy(activity: Start.AddMinutes(Threshold + 1)) with { ClaimViolation = true }, Threshold);

        // Assert
        Assert.True(decision.Nudge);
    }
}
