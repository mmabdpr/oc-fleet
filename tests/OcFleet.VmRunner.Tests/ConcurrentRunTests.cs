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
                secondDone.Wait(TimeSpan.FromSeconds(30));
            }

            return defaults(command);
        };
        var requestA = first.Request(skipSetup: true) with { Workspace = workspaceA.Root };
        var requestB = second.Request(skipSetup: true) with { Workspace = workspaceB.Root };
        Exception? secondError = null;
        var secondExit = -1;

        // Act
        var running = Task.Run(() => first.Build().Run(requestA));
        try
        {
            Assert.True(firstEntered.Wait(TimeSpan.FromSeconds(30)));
            try
            {
                secondExit = second.Build().Run(requestB);
            }
            catch (Exception error)
            {
                secondError = error;
            }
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

    // Test kind: collaboration guardrail; recover and check report an active run and leave its
    // live guest agent untouched, exiting 0.
    [Fact]
    public async Task ActiveRunSurvivesCheckAndRecoverWithExitZero()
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
                release.Wait(TimeSpan.FromSeconds(30));
            }

            return defaults(command);
        };
        var request = active.Request(skipSetup: true) with { Workspace = workspace.Root };
        using var agent = StartFakeAgent(RunA);
        var running = Task.Run(() => active.Build().Run(request));
        int checkExit;
        int recoverExit;
        Exception? recoverError = null;
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(30)));

            // Act
            checkExit = observer.Build().Check(observer.Root);
            try
            {
                recoverExit = observer.Build().Recover(observer.Root);
            }
            catch (Exception error)
            {
                recoverError = error;
                recoverExit = -1;
            }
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
            Assert.Null(recoverError);
            Assert.Equal(0, recoverExit);
            Assert.Contains(RunA, observer.Output.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain("stop", observer.Driver.Operations);
            Assert.Empty(observer.Driver.Executes);
            Assert.False(agent.HasExited);
        }
        finally
        {
            if (!agent.HasExited)
            {
                agent.Kill();
                agent.WaitForExit();
            }
        }
    }

    private static Process StartFakeAgent(string runId) =>
        Process.Start(new ProcessStartInfo("/bin/sh")
        {
            ArgumentList = { "-c", $"exec sh -c 'while :; do sleep 1; done' agent --run {runId}" },
        }) ?? throw new InvalidOperationException("the fake agent did not start");
}
