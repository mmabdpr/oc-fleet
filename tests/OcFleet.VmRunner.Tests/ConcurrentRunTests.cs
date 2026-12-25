using System.Diagnostics;

namespace OcFleet.VmRunner.Tests;

public sealed class ConcurrentRunTests
{
    private const string SelectedId = "11111111-2222-3333-4444-555555555555";
    private const string RunA = "20261225T120000Z-aaaaaaaaaaaa";
    private const string RunB = "20261225T120001Z-bbbbbbbbbbbb";

    // Test kind: collaboration guardrail; two runs on the same selected VM acquire their own
    // records and complete without serializing or sharing guest resources.
    [Fact]
    public async Task TwoConcurrentRunsOnOneVmBothCompleteWithIsolatedResources()
    {
        // Arrange
        using var locks = new TestWorkspace();
        using var workspaceA = new TestWorkspace();
        using var workspaceB = new TestWorkspace();
        var gate = new FileRunLock(locks.Root);
        var first = new VmRunnerServiceTests.ServiceFixture { Root = "/checkout-a", Lock = gate };
        var second = new VmRunnerServiceTests.ServiceFixture { Root = "/checkout-b", Lock = gate };
        first.RunIds.Value = RunA;
        second.RunIds.Value = RunB;
        first.Driver.State = VmPowerState.Running;
        second.Driver.State = VmPowerState.Running;
        using var firstEntered = new ManualResetEventSlim(false);
        using var secondDone = new ManualResetEventSlim(false);
        var defaults = first.Driver.ExecuteHandler;
        first.Driver.ExecuteHandler = command =>
        {
            if (command.Arguments.Count > 0 && command.Arguments[0] == "npm")
            {
                firstEntered.Set();
                WaitOrThrow(secondDone, "the second run to finish");
            }

            return defaults(command);
        };
        var firstService = first.Build();
        var secondService = second.Build();
        var requestA = first.Request(skipSetup: true) with { Workspace = workspaceA.Root };
        var requestB = second.Request(skipSetup: true) with { Workspace = workspaceB.Root };
        var running = Task.Run(() => firstService.Run(requestA));
        WaitOrThrow(firstEntered, "the first run to enter its suite");
        Exception? secondError = null;
        var secondExit = -1;

        // Act
        try
        {
            secondExit = secondService.Run(requestB);
        }
        catch (Exception error)
        {
            secondError = error;
        }
        finally
        {
            secondDone.Set();
        }

        var firstExit = await running;

        // Assert
        Assert.Null(secondError);
        Assert.Equal(0, firstExit);
        Assert.Equal(0, secondExit);
        Assert.Contains(RunA, Assert.Single(first.Driver.CopyIns), StringComparison.Ordinal);
        Assert.Contains(RunB, Assert.Single(second.Driver.CopyIns), StringComparison.Ordinal);
        var firstEnvironment = Assert.Single(first.Driver.Executes, command => command.Arguments.Count > 0 && command.Arguments[0] == "npm").Environment;
        var secondEnvironment = Assert.Single(second.Driver.Executes, command => command.Arguments.Count > 0 && command.Arguments[0] == "npm").Environment;
        Assert.NotNull(firstEnvironment);
        Assert.NotNull(secondEnvironment);
        Assert.NotEqual(firstEnvironment["TMPDIR"], secondEnvironment["TMPDIR"]);
        Assert.NotEqual(firstEnvironment["OC_FLEET_UI_ISOLATION_CHANNEL"], secondEnvironment["OC_FLEET_UI_ISOLATION_CHANNEL"]);
        Assert.Equal([], Directory.GetFiles(Path.Combine(locks.Root, $"vm-{SelectedId}"), "run-*.lock"));
    }

    // Test kind: collaboration guardrail; check reports an active run and leaves its live guest
    // agent untouched, exiting 0.
    [Fact]
    public async Task ActiveRunSurvivesCheckWithExitZero()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var locks = new TestWorkspace();
        using var workspace = new TestWorkspace();
        var gate = new FileRunLock(locks.Root);
        var active = new VmRunnerServiceTests.ServiceFixture { Root = "/checkout-a", Lock = gate };
        var observer = new VmRunnerServiceTests.ServiceFixture { Root = "/checkout-b", Lock = gate };
        active.RunIds.Value = RunA;
        active.Driver.State = VmPowerState.Running;
        observer.Driver.State = VmPowerState.Running;
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var defaults = active.Driver.ExecuteHandler;
        active.Driver.ExecuteHandler = command =>
        {
            if (command.Arguments.Count > 0 && command.Arguments[0] == "npm")
            {
                entered.Set();
                WaitOrThrow(release, "the active run to be released");
            }

            return defaults(command);
        };
        var request = active.Request(skipSetup: true) with { Workspace = workspace.Root };
        var activeService = active.Build();
        var observerService = observer.Build();
        using var agent = StartFakeAgent(RunA);
        var running = Task.Run(() => activeService.Run(request));
        WaitOrThrow(entered, "the active run to enter its suite");
        int checkExit;

        try
        {
            // Act
            checkExit = observerService.Check(observer.Root);
        }
        finally
        {
            release.Set();
        }

        var activeExit = await running;
        try
        {
            // Assert
            Assert.Equal(0, activeExit);
            Assert.Equal(0, checkExit);
            Assert.Contains(RunA, observer.Output.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain("stop", observer.Driver.Operations);
            Assert.Empty(observer.Driver.Executes);
            Assert.False(agent.HasExited);
        }
        finally
        {
            KillIfRunning(agent);
        }
    }

    // Test kind: collaboration guardrail; recover reports an active run and leaves its live guest
    // agent untouched, exiting 0.
    [Fact]
    public async Task ActiveRunSurvivesRecoverWithExitZero()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var locks = new TestWorkspace();
        using var workspace = new TestWorkspace();
        var gate = new FileRunLock(locks.Root);
        var active = new VmRunnerServiceTests.ServiceFixture { Root = "/checkout-a", Lock = gate };
        var observer = new VmRunnerServiceTests.ServiceFixture { Root = "/checkout-b", Lock = gate };
        active.RunIds.Value = RunA;
        active.Driver.State = VmPowerState.Running;
        observer.Driver.State = VmPowerState.Running;
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var defaults = active.Driver.ExecuteHandler;
        active.Driver.ExecuteHandler = command =>
        {
            if (command.Arguments.Count > 0 && command.Arguments[0] == "npm")
            {
                entered.Set();
                WaitOrThrow(release, "the active run to be released");
            }

            return defaults(command);
        };
        var request = active.Request(skipSetup: true) with { Workspace = workspace.Root };
        var activeService = active.Build();
        var observerService = observer.Build();
        using var agent = StartFakeAgent(RunA);
        var running = Task.Run(() => activeService.Run(request));
        WaitOrThrow(entered, "the active run to enter its suite");
        int recoverExit;

        try
        {
            // Act
            recoverExit = observerService.Recover(observer.Root);
        }
        finally
        {
            release.Set();
        }

        var activeExit = await running;
        try
        {
            // Assert
            Assert.Equal(0, activeExit);
            Assert.Equal(0, recoverExit);
            Assert.Contains(RunA, observer.Output.ToString(), StringComparison.Ordinal);
            Assert.Contains("left untouched", observer.Output.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain("stop", observer.Driver.Operations);
            Assert.Empty(observer.Driver.Executes);
            Assert.False(agent.HasExited);
        }
        finally
        {
            KillIfRunning(agent);
        }
    }

    // Test kind: true external-boundary guardrail; check reports an old runner's run as active
    // while that runner holds the old VM-global lock and exits 0.
    [Fact]
    public void CheckReportsALegacyActiveRunWhileTheOldGlobalLockIsHeld()
    {
        // Arrange
        using var locks = new TestWorkspace();
        var gate = new FileRunLock(locks.Root);
        var marker = locks.PathFor($"vm-{SelectedId}.unsafe");
        File.WriteAllText(marker, RunA);
        using var legacy = new FileStream(
            locks.PathFor($"vm-{SelectedId}.lock"),
            FileMode.OpenOrCreate,
            FileAccess.ReadWrite,
            FileShare.None);
        var observer = new VmRunnerServiceTests.ServiceFixture { Root = "/checkout-b", Lock = gate };
        observer.Driver.State = VmPowerState.Running;
        var service = observer.Build();

        // Act
        var exit = service.Check(observer.Root);

        // Assert
        Assert.Equal(0, exit);
        Assert.Equal(["check", "verify-isolation"], observer.Driver.Operations);
        Assert.Empty(observer.Driver.Executes);
        Assert.Contains($"active run {RunA}", observer.Output.ToString(), StringComparison.Ordinal);
        Assert.True(File.Exists(marker));
        var candidate = Assert.Single(gate.Inspect(SelectedId));
        Assert.Equal(RunA, candidate.RunId);
        Assert.True(candidate.Legacy);
        Assert.True(candidate.Active);
    }

    // Test kind: true external-boundary guardrail; recover sends no stop or cleanup for an old
    // runner's run while that runner holds the old VM-global lock and exits 0.
    [Fact]
    public void RecoverLeavesALegacyActiveRunUntouchedWhileTheOldGlobalLockIsHeld()
    {
        // Arrange
        using var locks = new TestWorkspace();
        var gate = new FileRunLock(locks.Root);
        var marker = locks.PathFor($"vm-{SelectedId}.unsafe");
        File.WriteAllText(marker, RunA);
        using var legacy = new FileStream(
            locks.PathFor($"vm-{SelectedId}.lock"),
            FileMode.OpenOrCreate,
            FileAccess.ReadWrite,
            FileShare.None);
        var observer = new VmRunnerServiceTests.ServiceFixture { Root = "/checkout-b", Lock = gate };
        observer.Driver.State = VmPowerState.Running;
        var service = observer.Build();

        // Act
        var exit = service.Recover(observer.Root);

        // Assert
        Assert.Equal(0, exit);
        Assert.Equal(["check", "verify-isolation"], observer.Driver.Operations);
        Assert.Empty(observer.Driver.Executes);
        Assert.Contains("left untouched", observer.Output.ToString(), StringComparison.Ordinal);
        Assert.True(File.Exists(marker));
        Assert.True(legacy.CanRead);
        var candidate = Assert.Single(gate.Inspect(SelectedId));
        Assert.True(candidate.Legacy);
        Assert.True(candidate.Active);
        var record = Assert.Single(observer.Audit.Records, item => item.Action == RecoveryActions.ActiveSkip);
        Assert.Contains(RunA, record.Output, StringComparison.Ordinal);
    }

    // Test kind: true external-boundary guardrail; a finishing run holds the per-VM power gate
    // across its stop check and stop, so a concurrent start cannot see the VM as running and then
    // be stopped underneath.
    [Fact]
    public async Task ConcurrentStartWaitsForThePowerGateUntilTheFinishingRunStopsTheVm()
    {
        // Arrange
        using var locks = new TestWorkspace();
        using var workspaceA = new TestWorkspace();
        using var workspaceB = new TestWorkspace();
        using var bWaitingAtGate = new ManualResetEventSlim(false);
        using var secondQuery = new ManualResetEventSlim(false);
        var events = new List<string>();
        var eventLock = new object();
        var gate = new FileRunLock(
            locks.Root,
            gateAttempts: 500,
            gateDelay: TimeSpan.FromMilliseconds(5),
            gateWait: _ =>
            {
                bWaitingAtGate.Set();
                Thread.Sleep(5);
            });
        var first = new VmRunnerServiceTests.ServiceFixture { Root = "/checkout-a", Lock = gate };
        var second = new VmRunnerServiceTests.ServiceFixture { Root = "/checkout-b", Lock = gate };
        first.RunIds.Value = RunA;
        second.RunIds.Value = RunB;
        first.Driver.State = VmPowerState.Stopped;
        second.Driver.State = VmPowerState.Stopped;
        var requestA = first.Request(skipSetup: true) with { Workspace = workspaceA.Root };
        var requestB = second.Request(skipSetup: true) with { Workspace = workspaceB.Root };
        var secondService = second.Build();
        var firstService = first.Build();
        Task<int>? concurrentRun = null;
        first.Driver.StartCallback = () =>
        {
            first.Driver.State = VmPowerState.Running;
            second.Driver.State = VmPowerState.Running;
        };
        first.Driver.StopCallback = () =>
        {
            concurrentRun = Task.Run(() => secondService.Run(requestB));
            WaitAnyOrThrow(
                TimeSpan.FromSeconds(5),
                "the concurrent run to wait for the power gate or proceed",
                bWaitingAtGate,
                secondQuery);
            second.Driver.State = VmPowerState.Stopped;
            lock (eventLock)
            {
                events.Add("first-stop");
            }
        };
        second.Driver.QueryStateCallback = () =>
        {
            lock (eventLock)
            {
                events.Add("second-query-state");
            }

            secondQuery.Set();
        };
        second.Driver.StartCallback = () =>
        {
            second.Driver.State = VmPowerState.Running;
            lock (eventLock)
            {
                events.Add("second-start");
            }
        };

        // Act
        var firstExit = firstService.Run(requestA);
        var secondExit = await (concurrentRun
            ?? throw new InvalidOperationException("the concurrent run was not started"));

        // Assert
        Assert.Equal(0, firstExit);
        Assert.Equal(0, secondExit);
        Assert.Equal(["first-stop", "second-query-state", "second-start"], events);
        Assert.Contains("stop", first.Driver.Operations);
        Assert.Contains("start", second.Driver.Operations);
    }

    // Test kind: collaboration guardrail; a run that finishes while an old runner's run still
    // holds the old VM-global lock clears only its own record and guest state, never stops the
    // shared VM, and leaves the legacy marker and lock untouched.
    [Fact]
    public void RunLeavesALegacyActiveRunAndItsVmUntouchedWhileTheOldGlobalLockIsHeld()
    {
        // Arrange
        using var locks = new TestWorkspace();
        using var workspace = new TestWorkspace();
        using var artifacts = new TestWorkspace();
        var gate = new FileRunLock(locks.Root);
        var marker = locks.PathFor($"vm-{SelectedId}.unsafe");
        File.WriteAllText(marker, RunA);
        using var legacy = new FileStream(
            locks.PathFor($"vm-{SelectedId}.lock"),
            FileMode.OpenOrCreate,
            FileAccess.ReadWrite,
            FileShare.None);
        var fixture = new VmRunnerServiceTests.ServiceFixture { Root = "/checkout-b", Lock = gate };
        fixture.RunIds.Value = RunB;
        fixture.Driver.State = VmPowerState.Running;
        var service = fixture.Build();
        var request = fixture.Request(skipSetup: true) with
        {
            Workspace = workspace.Root,
            ArtifactsRoot = artifacts.Root,
        };

        // Act
        var exit = service.Run(request);

        // Assert
        Assert.Equal(0, exit);
        Assert.DoesNotContain("stop", fixture.Driver.Operations);
        Assert.DoesNotContain(
            fixture.Driver.Executes,
            command => command.Arguments.Any(argument => argument.Contains(RunA, StringComparison.Ordinal)));
        Assert.True(File.Exists(marker));
        Assert.True(legacy.CanRead);
        var candidate = Assert.Single(gate.Inspect(SelectedId));
        Assert.Equal(RunA, candidate.RunId);
        Assert.True(candidate.Legacy);
        Assert.True(candidate.Active);
        Assert.Equal([], Directory.GetFiles(locks.PathFor($"vm-{SelectedId}"), "run-*.lock"));
    }

    private static void WaitOrThrow(ManualResetEventSlim signal, string description, TimeSpan? timeout = null)
    {
        if (!signal.Wait(timeout ?? TimeSpan.FromSeconds(30)))
        {
            throw new TimeoutException($"timed out waiting for {description}");
        }
    }

    private static void WaitAnyOrThrow(TimeSpan timeout, string description, params ManualResetEventSlim[] signals)
    {
        var handles = signals.Select(signal => signal.WaitHandle).ToArray();
        if (WaitHandle.WaitAny(handles, timeout) == WaitHandle.WaitTimeout)
        {
            throw new TimeoutException($"timed out waiting for {description}");
        }
    }

    private static void KillIfRunning(Process agent)
    {
        if (!agent.HasExited)
        {
            agent.Kill();
            agent.WaitForExit();
        }
    }

    private static Process StartFakeAgent(string runId) =>
        Process.Start(new ProcessStartInfo("/bin/sh")
        {
            ArgumentList = { "-c", $"exec sh -c 'while :; do sleep 1; done' agent --run {runId}" },
        }) ?? throw new InvalidOperationException("the fake agent did not start");
}
