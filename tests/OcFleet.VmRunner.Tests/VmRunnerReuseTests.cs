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
}
