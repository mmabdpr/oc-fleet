using OcFleet.Core;

namespace OcFleet.Tests;

public sealed class FleetLoopTests
{
    [Fact]
    public void BusyWaitingAndQueuedSessionsDoNotTick()
    {
        using var repo = new TestRepo();
        var loop = new FleetLoop(repo.Root, TestClocks.Real(), TestBoards.Source(new SystemGitProbe()), TestFiles.FileSystem);

        LoopObservation busyObservation = new LoopObservation
        {
            SessionBusyAt = 200,
            SessionIdleAt = 100,
        };
        LoopObservation waitingObservation = new LoopObservation { PendingForms = 1, FormTitle = "Choose" };
        LoopObservation queuedObservation = new LoopObservation
        {
            LastMessageType = "user",
            LastMessageText = "fleet tick",
        };
        LoopObservation idleObservation = new LoopObservation();

        LoopDecision busy = loop.Decide(busyObservation);
        LoopDecision waiting = loop.Decide(waitingObservation);
        LoopDecision queued = loop.Decide(queuedObservation);
        LoopDecision idle = loop.Decide(idleObservation);

        Assert.Equal("wait", busy.Action);
        Assert.Equal("working", busy.Phase);
        Assert.Equal("wait", waiting.Action);
        Assert.Equal("waiting_for_user", waiting.Phase);
        Assert.Equal("wait", queued.Action);
        Assert.Equal("queued_tick", queued.Phase);
        Assert.Equal("tick", idle.Action);
        Assert.Equal("idle", idle.Phase);
    }

    [Fact]
    public void ContextLimitCompactsAndFailedCompactionRotates()
    {
        using var repo = new TestRepo();
        var loop = new FleetLoop(repo.Root, TestClocks.Real(), TestBoards.Source(new SystemGitProbe()), TestFiles.FileSystem);

        LoopObservation compactObservation = new LoopObservation { ContextTokens = FleetLoop.ContextLimit };
        LoopObservation rotateObservation = new LoopObservation
        {
            ContextTokens = FleetLoop.ContextLimit,
            CompactionFailed = true,
        };
        LoopDecision compact = loop.Decide(compactObservation);
        LoopDecision rotate = loop.Decide(rotateObservation);

        Assert.Equal("compact", compact.Action);
        Assert.Equal(FleetLoop.ContextLimit, compact.ContextLimit);
        Assert.Equal("rotate", rotate.Action);
    }

    [Fact]
    public void PausedIdleLoopCompactsAtTheContextLimit()
    {
        // Arrange
        using var repo = new TestRepo();
        var loop = new FleetLoop(repo.Root, TestClocks.Real(), TestBoards.Source(new SystemGitProbe()), TestFiles.FileSystem);
        _ = loop.Pause("context recovery");

        // Act
        LoopDecision decision = loop.Decide(new LoopObservation
        {
            ContextTokens = FleetLoop.ContextLimit,
        });

        // Assert
        Assert.Equal("compact", decision.Action);
        Assert.True(decision.Paused);
        Assert.Equal(FleetLoop.ContextLimit, decision.ContextLimit);
        Assert.Contains("paused", decision.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PausedIdleLoopBelowTheContextLimitWaits()
    {
        // Arrange
        using var repo = new TestRepo();
        var loop = new FleetLoop(repo.Root, TestClocks.Real(), TestBoards.Source(new SystemGitProbe()), TestFiles.FileSystem);
        _ = loop.Pause("context recovery");

        // Act
        LoopDecision decision = loop.Decide(new LoopObservation
        {
            ContextTokens = FleetLoop.ContextLimit - 1,
        });

        // Assert
        Assert.Equal("wait", decision.Action);
        Assert.True(decision.Paused);
    }

    [Fact]
    public void PausedWorkingLoopDoesNotCompact()
    {
        // Arrange
        using var repo = new TestRepo();
        var loop = new FleetLoop(repo.Root, TestClocks.Real(), TestBoards.Source(new SystemGitProbe()), TestFiles.FileSystem);
        _ = loop.Pause("context recovery");

        // Act
        LoopDecision decision = loop.Decide(new LoopObservation
        {
            ContextTokens = FleetLoop.ContextLimit + 1,
            SessionBusyAt = 200,
            SessionIdleAt = 100,
        });

        // Assert
        Assert.Equal("wait", decision.Action);
        Assert.Equal("working", decision.Phase);
    }

    [Fact]
    public void NoProgressBacksOffUntilTheBoardChanges()
    {
        using var repo = new TestRepo();
        var loop = new FleetLoop(repo.Root, TestClocks.Real(), TestBoards.Source(new SystemGitProbe()), TestFiles.FileSystem);

        LoopDecision initial = loop.Decide(new LoopObservation());
        LoopStatusInfo finished = loop.RecordTick(success: true, waitingForUser: false, contextError: false, error: null);
        LoopDecision backedOff = loop.Decide(new LoopObservation());
        FleetBoard board = TestBoards.Open(repo.Root);
        _ = board.AddTask(new AddTaskRequest
        {
            Title = "new work",
            Acceptance = "done",
            Ready = true,
        });
        LoopDecision changed = loop.Decide(new LoopObservation());

        Assert.Equal("tick", initial.Action);
        Assert.NotNull(finished.NextTickAt);
        Assert.Equal("wait", backedOff.Action);
        Assert.Contains("progress", backedOff.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("tick", changed.Action);
    }

    [Fact]
    public void WaitingForUserClearsTheNoProgressBackoff()
    {
        using var repo = new TestRepo();
        var loop = new FleetLoop(repo.Root, TestClocks.Real(), TestBoards.Source(new SystemGitProbe()), TestFiles.FileSystem);

        LoopDecision initial = loop.Decide(new LoopObservation());
        _ = loop.RecordTick(success: true, waitingForUser: false, contextError: false, error: null);
        LoopDecision backedOff = loop.Decide(new LoopObservation());
        LoopStatusInfo finished = loop.RecordTick(success: true, waitingForUser: true, contextError: false, error: null);
        LoopDecision resumed = loop.Decide(new LoopObservation());

        Assert.Equal("tick", initial.Action);
        Assert.Equal("wait", backedOff.Action);
        Assert.Null(finished.NextTickAt);
        Assert.Equal("tick", resumed.Action);
    }

    [Fact]
    public void ThreeFailuresRotateTheSession()
    {
        using var repo = new TestRepo();
        var loop = new FleetLoop(repo.Root, TestClocks.Real(), TestBoards.Source(new SystemGitProbe()), TestFiles.FileSystem);

        _ = loop.RecordTick(success: false, waitingForUser: false, contextError: false, error: "one");
        _ = loop.RecordTick(success: false, waitingForUser: false, contextError: false, error: "two");
        _ = loop.RecordTick(success: false, waitingForUser: false, contextError: false, error: "three");

        LoopDecision decision = loop.Decide(new LoopObservation());
        Assert.Equal("rotate", decision.Action);
        Assert.Contains("consecutive", decision.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PauseAndResumeAreEngineState()
    {
        using var repo = new TestRepo();
        var loop = new FleetLoop(repo.Root, TestClocks.Real(), TestBoards.Source(new SystemGitProbe()), TestFiles.FileSystem);

        bool initiallyPaused = loop.Paused();
        loop.Pause();
        bool paused = loop.Paused();
        BoardStatus pausedStatus = loop.Status();
        loop.Resume();
        bool resumed = loop.Paused();
        bool resumedStatus = loop.Status().Paused;

        Assert.False(initiallyPaused);
        Assert.True(paused);
        Assert.True(pausedStatus.Paused);
        Assert.False(pausedStatus.NeedsTick);
        Assert.Contains("paused", pausedStatus.Reasons);
        Assert.False(resumed);
        Assert.False(resumedStatus);
    }

    private sealed class TestRepo : IDisposable
    {
        public TestRepo()
        {
            Root = Path.Combine(Path.GetTempPath(), "oc-fleet-loop-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            GitRunner.Ensure(Root, "init", "-q", "--initial-branch=main");
            GitRunner.Ensure(Root, "config", "user.email", "fleet@example.test");
            GitRunner.Ensure(Root, "config", "user.name", "Fleet Test");
            GitRunner.Ensure(Root, "config", "commit.gpgsign", "false");
            File.WriteAllText(Path.Combine(Root, "README.md"), "base\n");
            GitRunner.Ensure(Root, "add", "README.md");
            GitRunner.Ensure(Root, "-c", "commit.gpgsign=false", "commit", "-q", "-m", "initial");
            _ = FleetInitializer.Initialize(Root, TestClocks.Real(), new SystemGitProbe(), TestFiles.FileSystem);
            FleetBoard board = TestBoards.Open(Root);
            _ = board.AddTask(new AddTaskRequest
            {
                Title = "seed",
                Acceptance = "done",
                Ready = true,
            });
        }

        public string Root { get; }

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
