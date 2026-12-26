using System.Globalization;
using System.Text.Json;
using OcFleet.Core;
using OcFleet.Daemon;
using TaskStatus = OcFleet.Core.TaskStatus;

namespace OcFleet.Tests;

public sealed class LoopCoverageTests
{
    private static readonly DateTimeOffset Start = new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);

    [Fact]
    public void SystemClockDelegatesToWallTimeAndSleep()
    {
        var clock = new SystemClock();

        Assert.True(clock.UtcNow > new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero));

        clock.Sleep(TimeSpan.Zero);
    }

    [Fact]
    public void PauseWritesReasonAndState()
    {
        // Arrange
        using var repo = new LoopRepo();
        var loop = new FleetLoop(repo.Root, new FakeClock(Start), TestBoards.Source(new SystemGitProbe()), TestFiles.FileSystem);

        // Act
        _ = loop.Pause("deploy window");

        // Assert
        LoopPauseState state = loop.PauseState();
        Assert.True(state.Paused);
        Assert.Equal("deploy window", state.Reason);
        Assert.Equal("2026-01-02T03:04:05Z", state.PausedAt);
        using var document = JsonDocument.Parse(File.ReadAllText(FleetRoot.PausePath(repo.Root)));
        Assert.True(document.RootElement.GetProperty("paused").GetBoolean());
        Assert.Equal("deploy window", document.RootElement.GetProperty("reason").GetString());
    }

    [Fact]
    public void ResumeRemovesThePauseMarker()
    {
        // Arrange
        using var repo = new LoopRepo();
        var loop = new FleetLoop(repo.Root, new FakeClock(Start), TestBoards.Source(new SystemGitProbe()), TestFiles.FileSystem);
        _ = loop.Pause("deploy window");

        // Act
        _ = loop.Resume();

        // Assert
        Assert.False(loop.Paused());
        Assert.False(File.Exists(FleetRoot.PausePath(repo.Root)));
    }

    [Fact]
    public void LegacyPauseMarkerStillMeansPausedWithoutAReason()
    {
        // Arrange
        using var repo = new LoopRepo();
        Directory.CreateDirectory(FleetRoot.LoopDir(repo.Root));
        var loop = new FleetLoop(repo.Root, new FakeClock(Start), TestBoards.Source(new SystemGitProbe()), TestFiles.FileSystem);
        File.WriteAllText(FleetRoot.PausePath(repo.Root), "2026-01-02T03:04:05Z\n");

        // Act
        LoopPauseState state = loop.PauseState();

        // Assert
        Assert.True(state.Paused);
        Assert.Null(state.Reason);
        Assert.Single(loop.Status().Reasons);
    }

    [Fact]
    public void CorruptPauseMarkerStillMeansPausedWithoutAReason()
    {
        // Arrange
        using var repo = new LoopRepo();
        Directory.CreateDirectory(FleetRoot.LoopDir(repo.Root));
        var loop = new FleetLoop(repo.Root, new FakeClock(Start), TestBoards.Source(new SystemGitProbe()), TestFiles.FileSystem);
        File.WriteAllText(FleetRoot.PausePath(repo.Root), "{ not json");

        // Act
        LoopPauseState state = loop.PauseState();

        // Assert
        Assert.True(state.Paused);
        Assert.Null(state.Reason);
        Assert.True(loop.StatusInfo().Paused);
        Assert.Null(loop.StatusInfo().PausedReason);
    }

    [Fact]
    public void NullPausePayloadStillMeansPaused()
    {
        // Arrange
        using var repo = new LoopRepo();
        Directory.CreateDirectory(FleetRoot.LoopDir(repo.Root));
        var loop = new FleetLoop(repo.Root, new FakeClock(Start), TestBoards.Source(new SystemGitProbe()), TestFiles.FileSystem);
        File.WriteAllText(FleetRoot.PausePath(repo.Root), "null");

        // Act
        LoopPauseState state = loop.PauseState();

        // Assert
        Assert.True(state.Paused);
        Assert.Null(state.Reason);
    }

    [Fact]
    public void PauseStateTreatsAMarkerDeletedAtReadTimeAsAbsent()
    {
        // Arrange
        using var repo = new LoopRepo();
        var paused = new FleetLoop(repo.Root, new FakeClock(Start), TestBoards.Source(new SystemGitProbe()), TestFiles.FileSystem);
        _ = paused.Pause("deploy window");
        var raced = new FleetLoop(
            repo.Root,
            new FakeClock(Start),
            TestBoards.Source(new SystemGitProbe()),
            new RecordingFileSystem
            {
                BeforeReadAllText = File.Delete,
            });

        // Act
        LoopPauseState state = raced.PauseState();

        // Assert
        Assert.False(state.Paused);
        Assert.Null(state.Reason);
        Assert.False(File.Exists(FleetRoot.PausePath(repo.Root)));
    }

    [Fact]
    public void PauseStateTreatsAMissingPauseDirectoryAsAbsent()
    {
        // Arrange
        using var repo = new LoopRepo();
        var loop = new FleetLoop(repo.Root, new FakeClock(Start), TestBoards.Source(new SystemGitProbe()), TestFiles.FileSystem);

        // Act
        LoopPauseState state = loop.PauseState();

        // Assert
        Assert.False(state.Paused);
        Assert.Null(state.Reason);
    }

    [Fact]
    public void StatusSurfacesRuleAndBoardReviewDeadlines()
    {
        using var repo = new LoopRepo();
        var loop = new FleetLoop(repo.Root, new FakeClock(Start), TestBoards.Source(new SystemGitProbe()), TestFiles.FileSystem);

        BoardStatus empty = loop.Status();
        Assert.False(empty.NeedsTick);
        Assert.Empty(empty.Reasons);

        _ = new FleetRules(repo.Root, TestClocks.Real(), TestFiles.FileSystem).Add("Rule", "text");
        BoardStatus rulesDue = loop.Status();
        Assert.Contains("project rules review due", rulesDue.Reasons);

        _ = new FleetRuleReviews(repo.Root, TestClocks.Real(), TestFiles.FileSystem).MarkReviewed();
        Assert.DoesNotContain("project rules review due", loop.Status().Reasons);

        _ = repo.AddReadyTask("work");
        BoardStatus boardDue = loop.Status();
        Assert.Contains("board review due", boardDue.Reasons);

        _ = new FleetBoardReviews(repo.Root, TestClocks.Real(), TestBoards.Source(new SystemGitProbe()), TestFiles.FileSystem).MarkReviewed();
        Assert.DoesNotContain("board review due", loop.Status().Reasons);
    }

    [Fact]
    public void PausedStatusHidesDueReviews()
    {
        // Arrange
        using var repo = new LoopRepo();
        _ = new FleetRules(repo.Root, TestClocks.Real(), TestFiles.FileSystem).Add("Rule", "text");
        _ = repo.AddReadyTask("work");
        var loop = new FleetLoop(repo.Root, new FakeClock(Start), TestBoards.Source(new SystemGitProbe()), TestFiles.FileSystem);
        _ = loop.Pause("maintenance");

        // Act
        BoardStatus paused = loop.Status();

        // Assert
        Assert.True(paused.Paused);
        Assert.False(paused.NeedsTick);
        Assert.Equal(["paused", "pause reason: maintenance"], paused.Reasons);
    }

    [Fact]
    public void ForcedStatusShowsDueReviewsWhilePaused()
    {
        // Arrange
        using var repo = new LoopRepo();
        _ = new FleetRules(repo.Root, TestClocks.Real(), TestFiles.FileSystem).Add("Rule", "text");
        _ = repo.AddReadyTask("work");
        var loop = new FleetLoop(repo.Root, new FakeClock(Start), TestBoards.Source(new SystemGitProbe()), TestFiles.FileSystem);
        _ = loop.Pause("maintenance");

        // Act
        BoardStatus forced = loop.Status(force: true);

        // Assert
        Assert.True(forced.Paused);
        Assert.True(forced.NeedsTick);
        Assert.Contains("board review due", forced.Reasons);
        Assert.DoesNotContain("paused", forced.Reasons);
    }

    [Fact]
    public void ForcedStatusOnAnEmptyBoardKeepsThePausedState()
    {
        using var repo = new LoopRepo();
        var loop = new FleetLoop(repo.Root, new FakeClock(Start), TestBoards.Source(new SystemGitProbe()), TestFiles.FileSystem);
        _ = loop.Pause();

        BoardStatus forced = loop.Status(force: true);
        Assert.True(forced.Paused);
        Assert.False(forced.NeedsTick);
        Assert.Empty(forced.Reasons);
    }

    [Fact]
    public void DecideWaitsWhilePaused()
    {
        // Arrange
        using var repo = new LoopRepo();
        var loop = new FleetLoop(repo.Root, new FakeClock(Start), TestBoards.Source(new SystemGitProbe()), TestFiles.FileSystem);
        _ = loop.Pause("maintenance");

        // Act
        LoopDecision decision = loop.Decide(new LoopObservation());

        // Assert
        Assert.Equal("wait", decision.Action);
        Assert.True(decision.Paused);
        Assert.Equal("fleet auto-ticks are paused: maintenance", decision.Reason);
        Assert.Equal("maintenance", loop.StatusInfo().PausedReason);
    }

    [Fact]
    public void DecideWaitsWithPlainMessageWhenPauseHasNoReason()
    {
        // Arrange
        using var repo = new LoopRepo();
        Directory.CreateDirectory(FleetRoot.LoopDir(repo.Root));
        var loop = new FleetLoop(repo.Root, new FakeClock(Start), TestBoards.Source(new SystemGitProbe()), TestFiles.FileSystem);
        File.WriteAllText(FleetRoot.PausePath(repo.Root), "legacy pause marker");

        // Act
        LoopDecision decision = loop.Decide(new LoopObservation());

        // Assert
        Assert.Equal("wait", decision.Action);
        Assert.True(decision.Paused);
        Assert.Equal("fleet auto-ticks are paused", decision.Reason);
        Assert.Null(loop.StatusInfo().PausedReason);
    }

    [Fact]
    public void ResumeAdmitsANormalTick()
    {
        // Arrange
        using var repo = new LoopRepo();
        _ = repo.AddReadyTask("work");
        var loop = new FleetLoop(repo.Root, new FakeClock(Start), TestBoards.Source(new SystemGitProbe()), TestFiles.FileSystem);
        _ = loop.Pause("maintenance");
        _ = loop.Resume();

        // Act
        LoopDecision resumed = loop.Decide(new LoopObservation());

        // Assert
        Assert.Equal("tick", resumed.Action);
        Assert.False(resumed.Paused);
    }

    [Fact]
    public void NextDecisionAfterAResumedTickWaitsForProgress()
    {
        // Arrange
        using var repo = new LoopRepo();
        _ = repo.AddReadyTask("work");
        var loop = new FleetLoop(repo.Root, new FakeClock(Start), TestBoards.Source(new SystemGitProbe()), TestFiles.FileSystem);
        _ = loop.Pause("maintenance");
        _ = loop.Resume();
        _ = loop.Decide(new LoopObservation());
        _ = loop.RecordTick(true, false, false, null);

        // Act
        LoopDecision next = loop.Decide(new LoopObservation());

        // Assert
        Assert.Equal("wait", next.Action);
        Assert.Equal("no board progress since the last tick", next.Reason);
    }

    [Fact]
    public void DecideReportsBusySessionsAsWorking()
    {
        using var repo = new LoopRepo();
        var loop = new FleetLoop(repo.Root, new FakeClock(Start), TestBoards.Source(new SystemGitProbe()), TestFiles.FileSystem);

        LoopDecision busy = loop.Decide(new LoopObservation { SessionBusyAt = 200, SessionIdleAt = 100 });
        Assert.Equal("working", busy.Phase);
        Assert.Equal("wait", busy.Action);

        LoopDecision busyWithoutIdle = loop.Decide(new LoopObservation { SessionBusyAt = 200 });
        Assert.Equal("working", busyWithoutIdle.Phase);

        LoopDecision idleAfterBusy = loop.Decide(new LoopObservation { SessionBusyAt = 100, SessionIdleAt = 200 });
        Assert.Equal("idle", idleAfterBusy.Phase);
    }

    [Fact]
    public void DecideExplainsWaitingForUserForms()
    {
        using var repo = new LoopRepo();
        var loop = new FleetLoop(repo.Root, new FakeClock(Start), TestBoards.Source(new SystemGitProbe()), TestFiles.FileSystem);

        LoopDecision titled = loop.Decide(new LoopObservation { PendingForms = 1, FormTitle = "Choose" });
        Assert.Equal("waiting_for_user", titled.Phase);
        Assert.Equal("loop session is waiting for user: Choose", titled.Reason);

        LoopDecision untitled = loop.Decide(new LoopObservation { PendingForms = 1 });
        Assert.Equal("waiting_for_user", untitled.Phase);
        Assert.Equal("loop session is waiting for user", untitled.Reason);
    }

    [Fact]
    public void DecideWaitsForAQueuedTickUnlessForced()
    {
        using var repo = new LoopRepo();
        var loop = new FleetLoop(repo.Root, new FakeClock(Start), TestBoards.Source(new SystemGitProbe()), TestFiles.FileSystem);

        LoopDecision queued = loop.Decide(new LoopObservation
        {
            LastMessageType = "user",
            LastMessageText = "  fleet tick  ",
        });
        Assert.Equal("queued_tick", queued.Phase);
        Assert.Equal("wait", queued.Action);
        Assert.Equal("a fleet tick is already queued", queued.Reason);

        LoopDecision otherMessage = loop.Decide(new LoopObservation
        {
            LastMessageType = "user",
            LastMessageText = "hello",
        });
        Assert.Equal("idle", otherMessage.Phase);

        LoopDecision assistant = loop.Decide(new LoopObservation
        {
            LastMessageType = "assistant",
            LastMessageText = "fleet tick",
        });
        Assert.Equal("idle", assistant.Phase);

        LoopDecision noText = loop.Decide(new LoopObservation { LastMessageType = "user" });
        Assert.Equal("idle", noText.Phase);

        LoopDecision forced = loop.Decide(new LoopObservation
        {
            Force = true,
            LastMessageType = "user",
            LastMessageText = "fleet tick",
        });
        Assert.Equal("tick", forced.Action);
    }

    [Fact]
    public void DecideRotatesAfterConsecutiveFailures()
    {
        using var repo = new LoopRepo();
        var loop = new FleetLoop(repo.Root, new FakeClock(Start), TestBoards.Source(new SystemGitProbe()), TestFiles.FileSystem);

        _ = loop.RecordTick(false, false, false, "one");
        _ = loop.RecordTick(false, false, false, "two");
        LoopStatusInfo third = loop.RecordTick(false, false, false, "three");
        Assert.Equal(3, third.ConsecutiveFailures);
        Assert.NotNull(third.NextTickAt);

        LoopDecision decision = loop.Decide(new LoopObservation());
        Assert.Equal("rotate", decision.Action);
        Assert.Contains("3 consecutive", decision.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void ContextErrorsCountAsThreeFailures()
    {
        using var repo = new LoopRepo();
        var loop = new FleetLoop(repo.Root, new FakeClock(Start), TestBoards.Source(new SystemGitProbe()), TestFiles.FileSystem);

        LoopStatusInfo status = loop.RecordTick(false, false, true, "context window exceeded");

        Assert.Equal(3, status.ConsecutiveFailures);
        Assert.Equal("context window exceeded", status.LastReason);
    }

    [Fact]
    public void DecideCompactsAtContextLimitAndRotatesOnCompactionFailure()
    {
        using var repo = new LoopRepo();
        var loop = new FleetLoop(repo.Root, new FakeClock(Start), TestBoards.Source(new SystemGitProbe()), TestFiles.FileSystem);

        LoopDecision below = loop.Decide(new LoopObservation { ContextTokens = FleetLoop.ContextLimit - 1 });
        Assert.NotEqual("compact", below.Action);

        LoopDecision compact = loop.Decide(new LoopObservation { ContextTokens = FleetLoop.ContextLimit });
        Assert.Equal("compact", compact.Action);
        Assert.Equal(FleetLoop.ContextLimit, compact.ContextTokens);
        Assert.Equal(FleetLoop.ContextLimit, compact.ContextLimit);

        LoopDecision rotate = loop.Decide(new LoopObservation
        {
            ContextTokens = FleetLoop.ContextLimit,
            CompactionFailed = true,
        });
        Assert.Equal("rotate", rotate.Action);
        Assert.Contains("full compaction failed", rotate.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void DecideBacksOffUntilTheClockPassesTheNextTick()
    {
        using var repo = new LoopRepo();
        _ = repo.AddReadyTask("seed");
        var clock = new FakeClock(Start);
        var loop = new FleetLoop(repo.Root, clock, TestBoards.Source(new SystemGitProbe()), TestFiles.FileSystem);

        Assert.Equal("tick", loop.Decide(new LoopObservation()).Action);
        LoopStatusInfo ticked = loop.RecordTick(true, false, false, null);
        Assert.Equal("2026-01-02T03:05:05Z", ticked.NextTickAt);

        LoopDecision backedOff = loop.Decide(new LoopObservation());
        Assert.Equal("wait", backedOff.Action);
        Assert.Equal("no board progress since the last tick", backedOff.Reason);

        clock.Advance(TimeSpan.FromSeconds(61));
        Assert.Equal("tick", loop.Decide(new LoopObservation()).Action);
    }

    [Fact]
    public void BoardSignatureChangeClearsTheBackoff()
    {
        using var repo = new LoopRepo();
        _ = repo.AddReadyTask("seed");
        var loop = new FleetLoop(repo.Root, new FakeClock(Start), TestBoards.Source(new SystemGitProbe()), TestFiles.FileSystem);

        Assert.Equal("tick", loop.Decide(new LoopObservation()).Action);
        _ = loop.RecordTick(true, false, false, null);
        Assert.Equal("wait", loop.Decide(new LoopObservation()).Action);

        _ = repo.AddReadyTask("more");
        Assert.Equal("tick", loop.Decide(new LoopObservation()).Action);
    }

    [Fact]
    public void RecordTickClearsTheBackoffWhenTheBoardChanged()
    {
        using var repo = new LoopRepo();
        _ = repo.AddReadyTask("seed");
        var loop = new FleetLoop(repo.Root, new FakeClock(Start), TestBoards.Source(new SystemGitProbe()), TestFiles.FileSystem);

        _ = loop.Decide(new LoopObservation());
        _ = loop.RecordTick(true, false, false, null);
        _ = repo.AddReadyTask("more");

        LoopStatusInfo changed = loop.RecordTick(true, false, false, null);
        Assert.Null(changed.NextTickAt);
        Assert.Equal(2, changed.Ticks);
    }

    [Fact]
    public void WaitingForUserClearsTheBackoff()
    {
        using var repo = new LoopRepo();
        _ = repo.AddReadyTask("seed");
        var loop = new FleetLoop(repo.Root, new FakeClock(Start), TestBoards.Source(new SystemGitProbe()), TestFiles.FileSystem);

        _ = loop.Decide(new LoopObservation());
        _ = loop.RecordTick(true, false, false, null);
        LoopStatusInfo waiting = loop.RecordTick(true, true, false, null);
        Assert.Null(waiting.NextTickAt);

        Assert.Equal("tick", loop.Decide(new LoopObservation()).Action);
    }

    [Fact]
    public void EmptyBoardWaitsUnlessTheTickIsForced()
    {
        using var repo = new LoopRepo();
        var loop = new FleetLoop(repo.Root, new FakeClock(Start), TestBoards.Source(new SystemGitProbe()), TestFiles.FileSystem);

        LoopDecision idle = loop.Decide(new LoopObservation());
        Assert.Equal("wait", idle.Action);
        Assert.Equal("no actionable board work", idle.Reason);

        LoopDecision forced = loop.Decide(new LoopObservation { Force = true });
        Assert.Equal("tick", forced.Action);
        Assert.Equal("forced tick", forced.Reason);
    }

    [Fact]
    public void StatusInfoReportsPhaseWaitingForAndReset()
    {
        using var repo = new LoopRepo();
        var loop = new FleetLoop(repo.Root, new FakeClock(Start), TestBoards.Source(new SystemGitProbe()), TestFiles.FileSystem);

        LoopStatusInfo reset = loop.Reset();
        Assert.Equal(0, reset.Ticks);
        Assert.Null(reset.LastTickAt);
        Assert.Null(reset.NextTickAt);
        Assert.Null(reset.Phase);
        Assert.Null(reset.WaitingFor);
        Assert.False(reset.Paused);

        LoopStatusInfo waiting = loop.StatusInfo(new LoopObservation { PendingForms = 1, FormTitle = "Choose" });
        Assert.Equal("waiting_for_user", waiting.Phase);
        Assert.Equal("Choose", waiting.WaitingFor);

        LoopStatusInfo idle = loop.StatusInfo(new LoopObservation());
        Assert.Equal("idle", idle.Phase);
        Assert.Null(idle.WaitingFor);
    }

    [Fact]
    public void CorruptOrNullStateFallsBackToDefaults()
    {
        using var repo = new LoopRepo();
        Directory.CreateDirectory(FleetRoot.LoopDir(repo.Root));
        var loop = new FleetLoop(repo.Root, new FakeClock(Start), TestBoards.Source(new SystemGitProbe()), TestFiles.FileSystem);

        File.WriteAllText(FleetRoot.LoopStatePath(repo.Root), "{ not json");
        Assert.Equal(0, loop.StatusInfo().Ticks);

        File.WriteAllText(FleetRoot.LoopStatePath(repo.Root), "null");
        Assert.Equal(0, loop.StatusInfo().Ticks);
    }

    [Fact]
    public void DecideSerializesInFlightTasksIntoTheBoardSignature()
    {
        using var repo = new LoopRepo();
        var id = repo.AddReadyTask("claimed");
        repo.MarkDoing(id);
        var loop = new FleetLoop(repo.Root, new FakeClock(Start), TestBoards.Source(new SystemGitProbe()), TestFiles.FileSystem);

        Assert.Equal("tick", loop.Decide(new LoopObservation()).Action);
        LoopStatusInfo waiting = loop.RecordTick(true, false, false, null);
        Assert.NotNull(waiting.NextTickAt);

        Assert.Equal("wait", loop.Decide(new LoopObservation()).Action);
    }

    [Fact]
    public void LoopStateLockTimesOutUsingTheInjectedClock()
    {
        using var repo = new LoopRepo();
        var clock = new FakeClock(Start);
        var loop = new FleetLoop(repo.Root, clock, TestBoards.Source(new SystemGitProbe()), TestFiles.FileSystem);
        Directory.CreateDirectory(FleetRoot.LoopDir(repo.Root));
        using var held = new FileStream(
            Path.Combine(FleetRoot.LoopDir(repo.Root), "state.lock"),
            FileMode.OpenOrCreate,
            FileAccess.ReadWrite,
            FileShare.None);

        FleetException error = Assert.Throws<FleetException>(() => loop.Reset());

        Assert.Equal("loop_state_locked", error.Code);
        Assert.Equal(Start.AddSeconds(3), clock.UtcNow);
        Assert.Equal(60, clock.Sleeps);
    }

    [Fact]
    public void ClaimRequiresAnOwner()
    {
        using var repo = new LoopRepo();
        var ticker = new FleetTicker(repo.Root, new FakeClock(Start), TestFiles.FileSystem);

        FleetException error = Assert.Throws<FleetException>(() => ticker.Claim("   ", 1));

        Assert.Equal("invalid_params", error.Code);
    }

    [Fact]
    public void ClaimAndReleaseWriteAndRemoveTheLease()
    {
        using var repo = new LoopRepo();
        var ticker = new FleetTicker(repo.Root, new FakeClock(Start), TestFiles.FileSystem);

        Assert.True(ticker.Release("nobody"));
        Assert.True(ticker.Claim("worker", 7));

        TickerLease lease = JsonSerializer.Deserialize<TickerLease>(
            File.ReadAllText(FleetRoot.TickerPath(repo.Root)),
            FleetJson.Options)!;
        Assert.Equal("worker", lease.Owner);
        Assert.Equal(7, lease.Pid);
        Assert.Equal("2026-01-02T03:04:05Z", lease.Heartbeat);

        Assert.True(ticker.Release("worker"));
        Assert.False(File.Exists(FleetRoot.TickerPath(repo.Root)));
    }

    [Fact]
    public void FreshLeaseFromAnotherProcessWinsAndSameProcessTakesOver()
    {
        using var repo = new LoopRepo();
        var ticker = new FleetTicker(repo.Root, new FakeClock(Start), TestFiles.FileSystem);

        WriteLease(repo.Root, "old-plugin", 42, Start);
        Assert.True(ticker.Claim("new-plugin", 42));
        Assert.True(ticker.Claim("same-plugin", 42));

        WriteLease(repo.Root, "other", 43, Start);
        Assert.False(ticker.Claim("worker", 1));
        Assert.True(ticker.Claim("other", 43));
    }

    [Fact]
    public void StaleOrUnparseableLeasesCanBeTakenOver()
    {
        using var repo = new LoopRepo();
        var ticker = new FleetTicker(repo.Root, new FakeClock(Start), TestFiles.FileSystem);

        WriteLease(repo.Root, "stale", 1, Start.AddMilliseconds(-(FleetTicker.LeaseMs + 1)));
        Assert.True(ticker.Claim("fresh", 2));

        var path = FleetRoot.TickerPath(repo.Root);
        File.WriteAllText(path, JsonSerializer.Serialize(
            new TickerLease { Owner = "broken", Pid = 1, Heartbeat = "not-a-time" },
            FleetJson.Options));
        Assert.True(ticker.Claim("fresh", 2));
    }

    [Fact]
    public void InvalidLeaseFilesAreIgnored()
    {
        using var repo = new LoopRepo();
        var ticker = new FleetTicker(repo.Root, new FakeClock(Start), TestFiles.FileSystem);
        var path = FleetRoot.TickerPath(repo.Root);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        File.WriteAllText(path, "{ not json");
        Assert.True(ticker.Claim("one", 1));
        File.Delete(path);

        File.WriteAllText(path, "null");
        Assert.True(ticker.Claim("two", 2));
        File.Delete(path);

        File.WriteAllText(path, JsonSerializer.Serialize(
            new TickerLease { Owner = "", Pid = 3, Heartbeat = "2026-01-02T03:04:05Z" },
            FleetJson.Options));
        Assert.True(ticker.Claim("three", 3));
        File.Delete(path);

        File.WriteAllText(path, JsonSerializer.Serialize(
            new TickerLease { Owner = "four", Pid = 4, Heartbeat = "" },
            FleetJson.Options));
        Assert.True(ticker.Claim("five", 5));
    }

    [Fact]
    public void ReleaseRemovesACorruptLease()
    {
        using var repo = new LoopRepo();
        var ticker = new FleetTicker(repo.Root, new FakeClock(Start), TestFiles.FileSystem);
        var path = FleetRoot.TickerPath(repo.Root);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "{ not json");

        Assert.True(ticker.Release("anyone"));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void TickerLockTimesOutUsingTheInjectedClock()
    {
        using var repo = new LoopRepo();
        var clock = new FakeClock(Start);
        var ticker = new FleetTicker(repo.Root, clock, TestFiles.FileSystem);
        Directory.CreateDirectory(FleetRoot.LoopDir(repo.Root));
        using var held = new FileStream(
            FleetRoot.TickerLockPath(repo.Root),
            FileMode.OpenOrCreate,
            FileAccess.ReadWrite,
            FileShare.None);

        FleetException error = Assert.Throws<FleetException>(() => ticker.Claim("worker", 1));

        Assert.Equal("ticker_locked", error.Code);
        Assert.Equal(Start.AddSeconds(3), clock.UtcNow);
        Assert.Equal(60, clock.Sleeps);
    }

    [Fact]
    public void BoardStatusSourceProjectsThePauseMarker()
    {
        // Arrange
        using var repo = new LoopRepo();
        _ = repo.AddReadyTask("work");
        var loop = new FleetLoop(repo.Root, new FakeClock(Start), TestBoards.Source(new SystemGitProbe()), TestFiles.FileSystem);
        _ = loop.Pause("maintenance");

        // Act
        BoardStatus status = new FleetBoardStatusSource(
            TestBoards.Source(new SystemGitProbe()),
            new FleetBoardStatusReadPort(TestBoards.Source(new SystemGitProbe())),
            TestFiles.FileSystem,
            TestClocks.Real()).Status(repo.Root);

        // Assert
        Assert.True(status.Paused);
        Assert.Equal("maintenance", status.PausedReason);
        Assert.False(status.NeedsTick);
        Assert.Equal(["paused", "pause reason: maintenance"], status.Reasons);
    }

    [Fact]
    public void LegacyProducerSkipsTheSpawnWhilePaused()
    {
        // Arrange
        using var repo = new LoopRepo();
        _ = repo.AddReadyTask("work");
        var loop = new FleetLoop(repo.Root, new FakeClock(Start), TestBoards.Source(new SystemGitProbe()), TestFiles.FileSystem);
        _ = loop.Pause("maintenance");
        var processes = new RecordingProcessPort();
        DaemonTickRunner runner = CreateTickRunner(processes);

        // Act
        TickResult result = runner.Run(repo.Root, new TickOptions());

        // Assert
        Assert.False(result.Ran);
        Assert.Equal("fleet auto-ticks are paused: maintenance", result.Reason);
        Assert.True(result.Status?.Paused);
        Assert.Empty(processes.Requests);
    }

    [Fact]
    public void LegacyProducerReportsAPausedMarkerWithoutAReason()
    {
        // Arrange
        using var repo = new LoopRepo();
        _ = repo.AddReadyTask("work");
        Directory.CreateDirectory(FleetRoot.LoopDir(repo.Root));
        File.WriteAllText(FleetRoot.PausePath(repo.Root), "legacy pause marker");
        var processes = new RecordingProcessPort();
        DaemonTickRunner runner = CreateTickRunner(processes);

        // Act
        TickResult result = runner.Run(repo.Root, new TickOptions());

        // Assert
        Assert.False(result.Ran);
        Assert.Equal("fleet auto-ticks are paused", result.Reason);
        Assert.True(result.Status?.Paused);
        Assert.Empty(processes.Requests);
    }

    [Fact]
    public void LegacyProducerStillSpawnsForcedTicksWhilePaused()
    {
        // Arrange
        using var repo = new LoopRepo();
        _ = repo.AddReadyTask("work");
        var loop = new FleetLoop(repo.Root, new FakeClock(Start), TestBoards.Source(new SystemGitProbe()), TestFiles.FileSystem);
        _ = loop.Pause("maintenance");
        var processes = new RecordingProcessPort();
        DaemonTickRunner runner = CreateTickRunner(processes);

        // Act
        TickResult result = runner.Run(repo.Root, new TickOptions { Force = true });

        // Assert
        Assert.True(result.Ran);
        Assert.Single(processes.Requests);
    }

    [Fact]
    public void LegacyProducerSpawnsAndReportsAfterResume()
    {
        // Arrange
        using var repo = new LoopRepo();
        _ = repo.AddReadyTask("work");
        var loop = new FleetLoop(repo.Root, new FakeClock(Start), TestBoards.Source(new SystemGitProbe()), TestFiles.FileSystem);
        _ = loop.Pause("maintenance");
        _ = loop.Resume();
        var processes = new RecordingProcessPort();
        DaemonTickRunner runner = CreateTickRunner(processes);

        // Act
        TickResult result = runner.Run(repo.Root, new TickOptions());

        // Assert
        Assert.True(result.Ran);
        Assert.Equal(0, result.ExitCode);
        ProcessRequest request = Assert.Single(processes.Requests);
        Assert.Equal("fleet tick", request.Arguments[^1]);
    }

    private static DaemonTickRunner CreateTickRunner(IProcessPort processes)
    {
        var fileSystem = new SystemFileSystem();
        var clock = new SystemClock();
        return new DaemonTickRunner(
            fileSystem,
            processes,
            clock,
            new SystemElapsedTimerFactory(),
            new StopRequestState(),
            new FleetBoardStatusSource(
                TestBoards.Source(new SystemGitProbe()),
                new FleetBoardStatusReadPort(TestBoards.Source(new SystemGitProbe())),
                TestFiles.FileSystem,
                clock),
            new FleetConfigLoader(TestFiles.FileSystem),
            new DaemonStore(fileSystem, clock));
    }

    private sealed class RecordingProcessPort : IProcessPort
    {
        public List<ProcessRequest> Requests { get; } = [];

        IProcessHandle IProcessPort.Start(ProcessRequest request)
        {
            Requests.Add(request);
            return new CompletedProcess();
        }

        public bool IsAlive(int pid) => false;

        public int Kill(int pid, int signal) => 0;

        private sealed class CompletedProcess : IProcessHandle
        {
            public int Id => 1;

            public Task<string> Output => Task.FromResult(string.Empty);

            public Task<string> Error => Task.FromResult(string.Empty);

            public bool WaitForExit(int milliseconds) => true;

            public int ExitCode => 0;

            public void Kill(bool entireProcessTree)
            {
            }

            public void Dispose()
            {
            }
        }
    }

    private static void WriteLease(string root, string owner, int pid, DateTimeOffset heartbeat)
    {
        var path = FleetRoot.TickerPath(root);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(
            new TickerLease
            {
                Owner = owner,
                Pid = pid,
                Heartbeat = heartbeat.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
            },
            FleetJson.Options));
    }

    private sealed class FakeClock(DateTimeOffset start) : IClock
    {
        public DateTimeOffset UtcNow { get; private set; } = start;

        public int Sleeps { get; private set; }

        public void Advance(TimeSpan duration) => UtcNow += duration;

        public void Sleep(TimeSpan duration)
        {
            Sleeps++;
            UtcNow += duration;
        }
    }

    private sealed class LoopRepo : IDisposable
    {
        public LoopRepo()
        {
            Root = Path.Combine(
                Path.GetTempPath(),
                "oc-fleet-loop-coverage-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            new FleetDbContextFactory(Root, create: true).EnsureCreated();
        }

        public string Root { get; }

        public string AddReadyTask(string title)
        {
            FleetTask task = TestBoards.Open(Root).AddTask(new AddTaskRequest
            {
                Title = title,
                Acceptance = "done",
                Ready = true,
            });
            return task.Id;
        }

        public void MarkDoing(string taskId)
        {
            using FleetDbContext database = new FleetDbContextFactory(Root).Create();
            TaskEntity task = database.Tasks.Single(entity => entity.Id == taskId);
            task.Status = TaskStatus.Doing;
            task.Owner = "worker";
            task.OwnerSession = "session";
            task.Worktree = Path.Combine(Root, ".fleet", "worktrees", taskId);
            task.Attempts = 1;
            database.SaveChanges();
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Root, recursive: true);
            }
            catch (IOException)
            {
                // Best effort.
            }
        }
    }
}
