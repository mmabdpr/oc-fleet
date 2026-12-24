namespace OcFleet.VmRunner.Tests;

using ServiceFixture = VmRunnerServiceTests.ServiceFixture;

public sealed class VmRunnerReuseTests
{
    // Test kind: collaboration test that a running VM is reused and left running.
    [Fact]
    public void RunReusesRunningVmWithoutStartingOrStoppingIt()
    {
        // Arrange
        var fixture = new ServiceFixture();
        fixture.Driver.State = VmPowerState.Running;
        using var workspace = new TestWorkspace();
        var request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        var exit = fixture.Build().Run(request);

        // Assert
        Assert.Equal(0, exit);
        Assert.DoesNotContain("start", fixture.Driver.Operations);
        Assert.DoesNotContain("resume", fixture.Driver.Operations);
        Assert.DoesNotContain("stop", fixture.Driver.Operations);
        Assert.Contains("copy-in", fixture.Driver.Operations);
    }

    // Test kind: collaboration test that a stopped VM is started and stopped again.
    [Fact]
    public void RunStartsStoppedVmAndStopsItAfterwards()
    {
        // Arrange
        var fixture = new ServiceFixture();
        fixture.Driver.State = VmPowerState.Stopped;
        using var workspace = new TestWorkspace();
        var request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        var exit = fixture.Build().Run(request);

        // Assert
        Assert.Equal(0, exit);
        Assert.Contains("start", fixture.Driver.Operations);
        Assert.DoesNotContain("resume", fixture.Driver.Operations);
        Assert.Contains("stop", fixture.Driver.Operations);
    }

    // Test kind: collaboration test that suspended and paused VMs are resumed.
    [Theory]
    [InlineData("Suspended")]
    [InlineData("Paused")]
    public void RunResumesSuspendedOrPausedVmAndStopsItAfterwards(string stateName)
    {
        // Arrange
        var fixture = new ServiceFixture();
        fixture.Driver.State = Enum.Parse<VmPowerState>(stateName);
        using var workspace = new TestWorkspace();
        var request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        var exit = fixture.Build().Run(request);

        // Assert
        Assert.Equal(0, exit);
        Assert.Contains("resume", fixture.Driver.Operations);
        Assert.DoesNotContain("start", fixture.Driver.Operations);
        Assert.Contains("stop", fixture.Driver.Operations);
    }

    // Test kind: collaboration test that an unrecognized state fails closed.
    [Fact]
    public void RunFailsNamingUnsupportedStateWithoutPowerCommands()
    {
        // Arrange
        var fixture = new ServiceFixture();
        fixture.Driver.State = VmPowerState.Unknown;
        using var workspace = new TestWorkspace();
        var request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        var exit = fixture.Build().Run(request);

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains("unsupported power state: Unknown", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("start", fixture.Driver.Operations);
        Assert.DoesNotContain("stop", fixture.Driver.Operations);
    }

    // Test kind: collaboration test that a failed resume does not stop the VM.
    [Fact]
    public void RunReportsResumeFailureWithoutStopping()
    {
        // Arrange
        var fixture = new ServiceFixture();
        fixture.Driver.State = VmPowerState.Suspended;
        fixture.Driver.ResumeError = new DriverUnavailableException("resume failed");
        using var workspace = new TestWorkspace();
        var request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        var exit = fixture.Build().Run(request);

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains("resume failed", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("stop", fixture.Driver.Operations);
    }

    // Test kind: collaboration test that a held lock fails before any driver use.
    [Fact]
    public void RunFailsClearlyWhenAnotherRunHoldsTheLock()
    {
        // Arrange
        var fixture = new ServiceFixture();
        fixture.RunLock.Held = true;
        var request = fixture.Request(skipSetup: true);

        // Act
        var error = Assert.Throws<RunLockHeldException>(() => fixture.Build().Run(request));

        // Assert
        Assert.Contains("holds the run lock", error.Message, StringComparison.Ordinal);
        Assert.Empty(fixture.Driver.Operations);
    }

    // Test kind: collaboration test that the lock is released after a run.
    [Fact]
    public void RunReleasesTheLockWhenFinished()
    {
        // Arrange
        var fixture = new ServiceFixture();
        using var workspace = new TestWorkspace();
        var request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        fixture.Build().Run(request);

        // Assert
        Assert.Equal(1, fixture.RunLock.Acquired);
        Assert.Equal(1, fixture.RunLock.Released);
    }

    // Test kind: collaboration test that the lock is keyed by the selected VM, not the project root.
    [Fact]
    public void RunKeysTheLockByTheSelectedVmIdentity()
    {
        // Arrange
        var fixture = new ServiceFixture();
        using var workspace = new TestWorkspace();
        var request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        fixture.Build().Run(request);

        // Assert
        Assert.Equal(["11111111-2222-3333-4444-555555555555"], fixture.RunLock.VmIds);
    }

    // Test kind: collaboration test that the run-owned agent is stopped even when the VM is reused.
    [Fact]
    public void RunStopsTheAttestationAgentOnAReusedVmBeforeReleasingTheLock()
    {
        // Arrange
        var fixture = new ServiceFixture();
        fixture.Driver.State = VmPowerState.Running;
        using var workspace = new TestWorkspace();
        var request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        var exit = fixture.Build().Run(request);

        // Assert
        Assert.Equal(0, exit);
        var teardown = Assert.Single(fixture.Driver.Executes, command => command.AsRoot && command.Arguments.Count == 3 && command.Arguments[2].StartsWith("if [ -f ", StringComparison.Ordinal));
        Assert.Contains("kill", teardown.Arguments[2], StringComparison.Ordinal);
        Assert.DoesNotContain("stop", fixture.Driver.Operations);
        Assert.Equal(1, fixture.RunLock.Released);
    }

    // Test kind: collaboration test that no agent teardown runs when the agent never launched.
    [Fact]
    public void RunSkipsAgentTeardownWhenTheChannelWasNeverLaunched()
    {
        // Arrange
        var fixture = new ServiceFixture();
        fixture.Driver.State = VmPowerState.Running;
        fixture.Driver.CopyInError = new DriverUnavailableException("copy failed");
        using var workspace = new TestWorkspace();
        var request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        var exit = fixture.Build().Run(request);

        // Assert
        Assert.Equal(1, exit);
        Assert.DoesNotContain(fixture.Driver.Executes, command => command.Arguments.Count == 3 && command.Arguments[2].StartsWith("if [ -f ", StringComparison.Ordinal));
    }

    // Test kind: collaboration test that a failed agent teardown is reported.
    [Fact]
    public void RunReportsAgentTeardownFailure()
    {
        // Arrange
        var fixture = new ServiceFixture();
        fixture.Driver.State = VmPowerState.Running;
        var inner = fixture.Driver.ExecuteHandler;
        fixture.Driver.ExecuteHandler = command =>
            command.Arguments.Count == 3 && command.Arguments[2].StartsWith("if [ -f ", StringComparison.Ordinal)
                ? new ProcessResult(7, [], [])
                : inner(command);
        using var workspace = new TestWorkspace();
        var request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        var exit = fixture.Build().Run(request);

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains("cannot stop the guest isolation channel agent: exit 7", fixture.Error.ToString(), StringComparison.Ordinal);
    }
}
