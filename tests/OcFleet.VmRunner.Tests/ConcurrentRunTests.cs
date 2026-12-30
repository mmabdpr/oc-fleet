namespace OcFleet.VmRunner.Tests;

public sealed class ConcurrentRunTests
{
    private const string SelectedId = "selected-vm";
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
        Func<ExecCommand, ProcessResult> defaults = first.Driver.ExecuteHandler;
        first.Driver.ExecuteHandler = command =>
        {
            if (command.Arguments.Count > 0 && command.Arguments[0] == "npm")
            {
                firstEntered.Set();
                WaitOrThrow(secondDone, "the second run to finish");
            }

            return defaults(command);
        };
        VmRunnerService firstService = first.Build();
        VmRunnerService secondService = second.Build();
        VmRunRequest requestA = first.Request(skipSetup: true) with { Workspace = workspaceA.Root };
        VmRunRequest requestB = second.Request(skipSetup: true) with { Workspace = workspaceB.Root };
        Task<int> running = Task.Run(() => firstService.Run(requestA));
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
        IReadOnlyDictionary<string, string>? firstEnvironment = Assert.Single(first.Driver.Executes, command => command.Arguments.Count > 0 && command.Arguments[0] == "npm").Environment;
        IReadOnlyDictionary<string, string>? secondEnvironment = Assert.Single(second.Driver.Executes, command => command.Arguments.Count > 0 && command.Arguments[0] == "npm").Environment;
        Assert.NotNull(firstEnvironment);
        Assert.NotNull(secondEnvironment);
        Assert.NotEqual(firstEnvironment["TMPDIR"], secondEnvironment["TMPDIR"]);
        Assert.NotEqual(firstEnvironment["OC_FLEET_UI_ISOLATION_CHANNEL"], secondEnvironment["OC_FLEET_UI_ISOLATION_CHANNEL"]);
        Assert.Equal("1", firstEnvironment["MSBUILDDISABLENODEREUSE"]);
        Assert.Equal("0", firstEnvironment["DOTNET_CLI_USE_MSBUILD_SERVER"]);
        Assert.Equal("false", firstEnvironment["UseSharedCompilation"]);
        Assert.Equal("1", secondEnvironment["MSBUILDDISABLENODEREUSE"]);
        Assert.Equal("0", secondEnvironment["DOTNET_CLI_USE_MSBUILD_SERVER"]);
        Assert.Equal("false", secondEnvironment["UseSharedCompilation"]);
        Assert.Equal([], Directory.GetFiles(Path.Combine(locks.Root, $"vm-{SelectedId}"), "run-*.lock"));
    }

    // Test kind: collaboration guardrail; check reports an active run and leaves its live guest
    // agent untouched, exiting 0.
    [Fact]
    public async Task ActiveRunSurvivesCheckWithExitZero()
    {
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
        Func<ExecCommand, ProcessResult> defaults = active.Driver.ExecuteHandler;
        active.Driver.ExecuteHandler = command =>
        {
            if (command.Arguments.Count > 0 && command.Arguments[0] == "npm")
            {
                entered.Set();
                WaitOrThrow(release, "the active run to be released");
            }

            return defaults(command);
        };
        VmRunRequest request = active.Request(skipSetup: true) with { Workspace = workspace.Root };
        VmRunnerService activeService = active.Build();
        VmRunnerService observerService = observer.Build();
        Task<int> running = Task.Run(() => activeService.Run(request));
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

        // Assert
        Assert.Equal(0, activeExit);
        Assert.Equal(0, checkExit);
        Assert.Contains(RunA, observer.Output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("stop", observer.Driver.Operations);
        Assert.Empty(observer.Driver.Executes);
    }

    // Test kind: collaboration guardrail; recover reports an active run and leaves its live guest
    // agent untouched, exiting 0.
    [Fact]
    public async Task ActiveRunSurvivesRecoverWithExitZero()
    {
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
        Func<ExecCommand, ProcessResult> defaults = active.Driver.ExecuteHandler;
        active.Driver.ExecuteHandler = command =>
        {
            if (command.Arguments.Count > 0 && command.Arguments[0] == "npm")
            {
                entered.Set();
                WaitOrThrow(release, "the active run to be released");
            }

            return defaults(command);
        };
        VmRunRequest request = active.Request(skipSetup: true) with { Workspace = workspace.Root };
        VmRunnerService activeService = active.Build();
        VmRunnerService observerService = observer.Build();
        Task<int> running = Task.Run(() => activeService.Run(request));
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

        // Assert
        Assert.Equal(0, activeExit);
        Assert.Equal(0, recoverExit);
        Assert.Contains(RunA, observer.Output.ToString(), StringComparison.Ordinal);
        Assert.Contains("left untouched", observer.Output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("stop", observer.Driver.Operations);
        Assert.Empty(observer.Driver.Executes);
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
                Task.Delay(TimeSpan.FromMilliseconds(5)).GetAwaiter().GetResult();
            });
        var first = new VmRunnerServiceTests.ServiceFixture { Root = "/checkout-a", Lock = gate };
        var second = new VmRunnerServiceTests.ServiceFixture { Root = "/checkout-b", Lock = gate };
        first.RunIds.Value = RunA;
        second.RunIds.Value = RunB;
        first.Driver.State = VmPowerState.Stopped;
        second.Driver.State = VmPowerState.Stopped;
        VmRunRequest requestA = first.Request(skipSetup: true) with { Workspace = workspaceA.Root };
        VmRunRequest requestB = second.Request(skipSetup: true) with { Workspace = workspaceB.Root };
        VmRunnerService secondService = second.Build();
        VmRunnerService firstService = first.Build();
        var concurrentRun = new TaskCompletionSource<Task<int>>();
        first.Driver.StartCallback = () =>
        {
            first.Driver.State = VmPowerState.Running;
            second.Driver.State = VmPowerState.Running;
        };
        first.Driver.StopCallback = () =>
        {
            concurrentRun.TrySetResult(Task.Run(() => secondService.Run(requestB)));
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
        if (!concurrentRun.Task.IsCompletedSuccessfully)
        {
            throw new InvalidOperationException("the concurrent run was not started");
        }

        Task<int> concurrentTask = await concurrentRun.Task;
        var secondExit = await concurrentTask;

        // Assert
        Assert.Equal(0, firstExit);
        Assert.Equal(0, secondExit);
        Assert.Equal(["first-stop", "second-query-state", "second-start"], events);
        Assert.Contains("stop", first.Driver.Operations);
        Assert.Contains("start", second.Driver.Operations);
    }

    // Test kind: collaboration guardrail; with a stopped owned clone already present, two
    // concurrent runs both complete: the first replaces the stopped clone while holding the power
    // gate, and the peer waiting on that gate reuses the freshly started running clone.
    [Fact]
    public async Task ConcurrentRunsReplaceAStoppedOwnedCloneOnceAndBothComplete()
    {
        // Arrange
        using var locks = new TestWorkspace();
        using var workspaceA = new TestWorkspace();
        using var workspaceB = new TestWorkspace();
        using var peerWaitingAtGate = new ManualResetEventSlim(false);
        var gate = new FileRunLock(
            locks.Root,
            gateAttempts: 500,
            gateDelay: TimeSpan.FromMilliseconds(5),
            gateWait: _ =>
            {
                peerWaitingAtGate.Set();
                Task.Delay(TimeSpan.FromMilliseconds(5)).GetAwaiter().GetResult();
            });
        var first = new VmRunnerServiceTests.ServiceFixture { Root = "/checkout-a", Lock = gate };
        var second = new VmRunnerServiceTests.ServiceFixture { Root = "/checkout-b", Lock = gate };
        first.RunIds.Value = RunA;
        second.RunIds.Value = RunB;
        first.Driver.State = VmPowerState.Stopped;
        second.Driver.State = VmPowerState.Stopped;
        first.Driver.CloneExistsValue = true;
        first.Driver.StartCallback = () =>
        {
            first.Driver.State = VmPowerState.Running;
            second.Driver.State = VmPowerState.Running;
        };
        first.Driver.DeleteCallback = () => first.Driver.CloneExistsValue = false;
        VmRunRequest requestA = first.Request(skipSetup: true) with { Workspace = workspaceA.Root };
        VmRunRequest requestB = second.Request(skipSetup: true) with { Workspace = workspaceB.Root };
        VmRunnerService firstService = first.Build();
        VmRunnerService secondService = second.Build();
        var peerRun = new TaskCompletionSource<Task<int>>();
        first.Driver.QueryStateCallback = () =>
        {
            if (peerRun.TrySetResult(Task.Run(() => secondService.Run(requestB))))
            {
                WaitOrThrow(peerWaitingAtGate, "the peer run to wait on the power gate");
            }
        };

        // Act
        var firstExit = firstService.Run(requestA);
        if (!peerRun.Task.IsCompletedSuccessfully)
        {
            throw new InvalidOperationException("the peer run was not started");
        }

        Task<int> peerTask = await peerRun.Task;
        var secondExit = await peerTask;

        // Assert
        Assert.Equal(0, firstExit);
        Assert.Equal(0, secondExit);
        string[] operations = [.. first.Driver.Operations, .. second.Driver.Operations];
        Assert.Equal(1, operations.Count(operation => operation == "delete"));
        Assert.Equal(1, operations.Count(operation => operation == "start"));
        Assert.DoesNotContain("delete", second.Driver.Operations);
        Assert.DoesNotContain("start", second.Driver.Operations);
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
        WaitHandle[] handles = signals.Select(signal => signal.WaitHandle).ToArray();
        if (WaitHandle.WaitAny(handles, timeout) == WaitHandle.WaitTimeout)
        {
            throw new TimeoutException($"timed out waiting for {description}");
        }
    }
}
