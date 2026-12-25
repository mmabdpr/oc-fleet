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

    // Test kind: collaboration test that a VM found running after a failed start is reused and never stopped.
    [Theory]
    [InlineData("Stopped", "start")]
    [InlineData("Suspended", "resume")]
    public void RunReusesTheVmWhenAFailedPowerCommandFindsItRunning(string initialState, string power)
    {
        // Arrange
        var fixture = new ServiceFixture();
        fixture.Driver.State = Enum.Parse<VmPowerState>(initialState);
        fixture.Driver.StartCallback = () => fixture.Driver.State = VmPowerState.Running;
        fixture.Driver.StartError = new DriverUnavailableException("not stopped");
        fixture.Driver.ResumeError = new DriverUnavailableException("not stopped");
        fixture.Driver.ResumeCallback = () => fixture.Driver.State = VmPowerState.Running;
        using var workspace = new TestWorkspace();
        var request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        var exit = fixture.Build().Run(request);

        // Assert
        Assert.Equal(0, exit);
        Assert.Single(fixture.Driver.Operations, operation => operation == power);
        Assert.DoesNotContain("stop", fixture.Driver.Operations);
        Assert.Contains("copy-in", fixture.Driver.Operations);
    }

    // Test kind: collaboration test that the recovery is visible in the run log.
    [Fact]
    public void RunLogsTheReuseMarkerWhenAFailedStartFindsTheVmRunning()
    {
        // Arrange
        var fixture = new ServiceFixture();
        fixture.Driver.State = VmPowerState.Stopped;
        fixture.Driver.StartCallback = () => fixture.Driver.State = VmPowerState.Running;
        fixture.Driver.StartError = new DriverUnavailableException("not stopped");
        using var workspace = new TestWorkspace();
        var request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        fixture.Build().Run(request);

        // Assert
        var log = File.ReadAllText(Path.Combine(request.ArtifactsRoot, fixture.RunIds.Value, "run.log"));
        Assert.Contains("start_recovered=reused_running_vm", log, StringComparison.Ordinal);
        Assert.DoesNotContain("start_dispatched=true", log, StringComparison.Ordinal);
    }

    // Test kind: collaboration test that a failed start surfaces unchanged unless the VM is running now.
    [Theory]
    [InlineData("Stopped")]
    [InlineData("Unknown")]
    [InlineData("Suspended")]
    [InlineData("Paused")]
    public void RunSurfacesTheOriginalStartFailureWhenTheVmIsNotRunningAfterwards(string afterState)
    {
        // Arrange
        var fixture = new ServiceFixture();
        fixture.Driver.State = VmPowerState.Stopped;
        fixture.Driver.StartCallback = () => fixture.Driver.State = Enum.Parse<VmPowerState>(afterState);
        fixture.Driver.StartError = new DriverUnavailableException("start failed");
        using var workspace = new TestWorkspace();
        var request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        var exit = fixture.Build().Run(request);

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains("start failed", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.Single(fixture.Driver.Operations, operation => operation == "start");
        Assert.DoesNotContain("resume", fixture.Driver.Operations);
        Assert.DoesNotContain("stop", fixture.Driver.Operations);
    }

    // Test kind: collaboration test that a failing re-query keeps the original start failure.
    [Fact]
    public void RunSurfacesTheOriginalStartFailureWhenTheRequeryFails()
    {
        // Arrange
        var fixture = new ServiceFixture();
        fixture.Driver.State = VmPowerState.Stopped;
        fixture.Driver.StartCallback = () => fixture.Driver.QueryStateError = new DriverUnavailableException("state unreadable");
        fixture.Driver.StartError = new DriverUnavailableException("start failed");
        using var workspace = new TestWorkspace();
        var request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        var exit = fixture.Build().Run(request);

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains("start failed", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("state unreadable", fixture.Error.ToString(), StringComparison.Ordinal);
    }

    // Test kind: collaboration test that a dispatched-then-failed start is never re-queried or reused.
    [Fact]
    public void RunDoesNotRecoverWhenTheStartWasDispatchedBeforeTheAuditFailed()
    {
        // Arrange
        var fixture = new ServiceFixture();
        fixture.Driver.State = VmPowerState.Stopped;
        fixture.Driver.StartCallback = () => fixture.Driver.State = VmPowerState.Running;
        fixture.Driver.StartError = new AuditFailedException("audit sink down", dispatched: true);
        using var workspace = new TestWorkspace();
        var request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        var exit = fixture.Build().Run(request);

        // Assert
        Assert.Equal(1, exit);
        Assert.Single(fixture.Driver.Operations, operation => operation == "query-state");
        Assert.Contains("stop", fixture.Driver.Operations);
    }

    // Test kind: collaboration test that an ownership record creation failure fails closed before any driver use.
    [Fact]
    public void RunFailsClosedWhenTheOwnershipRecordCannotBeCreated()
    {
        // Arrange
        var fixture = new ServiceFixture();
        fixture.RunLock.FailAcquire = true;
        var request = fixture.Request(skipSetup: true);

        // Act
        var error = Assert.Throws<RunLockUnavailableException>(() => fixture.Build().Run(request));

        // Assert
        Assert.Equal("run_lock_unavailable", error.Code);
        Assert.Empty(fixture.Driver.Operations);
        Assert.Equal(0, fixture.RunLock.Acquired);
    }

    // Test kind: collaboration test that the run-owned record is created, held, and cleared.
    [Fact]
    public void RunReleasesAndClearsTheOwnershipRecordWhenFinished()
    {
        // Arrange
        var fixture = new ServiceFixture();
        using var workspace = new TestWorkspace();
        var request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        var exit = fixture.Build().Run(request);

        // Assert
        Assert.Equal(0, exit);
        Assert.Equal(1, fixture.RunLock.Acquired);
        Assert.Equal(["run-001"], fixture.RunLock.AcquiredRunIds);
        Assert.Equal(["run-001"], fixture.RunLock.ClearedRunIds);
        Assert.Equal(1, fixture.RunLock.Released);
    }

    // Test kind: collaboration test that the ownership record is keyed by the selected VM and run identity.
    [Fact]
    public void RunKeysTheOwnershipRecordByTheSelectedVmAndRunIdentity()
    {
        // Arrange
        var fixture = new ServiceFixture();
        using var workspace = new TestWorkspace();
        var request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        fixture.Build().Run(request);

        // Assert
        Assert.Equal(["11111111-2222-3333-4444-555555555555"], fixture.RunLock.VmIds);
        Assert.Equal(["run-001"], fixture.RunLock.AcquiredRunIds);
    }

    // Test kind: collaboration guardrail; a VM this run started is not stopped while another
    // active run record exists.
    [Fact]
    public void RunDoesNotStopTheVmWhileAnotherActiveRunExists()
    {
        // Arrange
        var fixture = new ServiceFixture();
        fixture.Driver.State = VmPowerState.Stopped;
        fixture.RunLock.OtherActiveRuns = true;
        using var workspace = new TestWorkspace();
        var request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        var exit = fixture.Build().Run(request);

        // Assert
        Assert.Equal(0, exit);
        Assert.Contains("start", fixture.Driver.Operations);
        Assert.DoesNotContain("stop", fixture.Driver.Operations);
        var log = File.ReadAllText(Path.Combine(request.ArtifactsRoot, fixture.RunIds.Value, "run.log"));
        Assert.Contains("cleanup=stop_skipped_other_active_run", log, StringComparison.Ordinal);
    }

    // Test kind: collaboration guardrail; a registry failure while checking for active peers
    // skips the VM stop and reports a teardown failure.
    [Fact]
    public void RunFailsClosedWhenOtherActiveRunsCannotBeCheckedBeforeStoppingTheVm()
    {
        // Arrange
        var fixture = new ServiceFixture();
        fixture.Driver.State = VmPowerState.Stopped;
        fixture.RunLock.FailHasOtherActive = true;
        using var workspace = new TestWorkspace();
        var request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        var exit = fixture.Build().Run(request);

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains("start", fixture.Driver.Operations);
        Assert.DoesNotContain("stop", fixture.Driver.Operations);
        Assert.Contains("cannot inspect the run ownership records", fixture.Error.ToString(), StringComparison.Ordinal);
    }

    // Test kind: collaboration test that the run-owned agent is stopped and the record cleared
    // even when the VM is reused.
    [Fact]
    public void RunStopsTheAttestationAgentOnAReusedVmBeforeReleasingTheRecord()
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
        var teardown = Assert.Single(fixture.Driver.Executes, command => command.AsRoot && command.Arguments.Count == 3 && command.Arguments[2].StartsWith("marker=", StringComparison.Ordinal));
        Assert.Contains("kill", teardown.Arguments[2], StringComparison.Ordinal);
        Assert.True(teardown.RetryTransient);
        Assert.Contains(AgentScripts.RunPidPath("run-001"), teardown.Arguments[2], StringComparison.Ordinal);
        Assert.DoesNotContain("stop", fixture.Driver.Operations);
        Assert.Equal(["run-001"], fixture.RunLock.ClearedRunIds);
        Assert.Equal(1, fixture.RunLock.Released);
    }

    // Test kind: collaboration test that no agent teardown runs when the agent never launched,
    // while this run's partial guest state is still cleaned up before clearing the record.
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
        Assert.DoesNotContain(fixture.Driver.Executes, command => command.Arguments.Count == 3 && command.Arguments[2].StartsWith("marker=", StringComparison.Ordinal));
        var cleanup = Assert.Single(fixture.Driver.Executes, command => command.AuditAction == RecoveryActions.RunCleanup);
        Assert.True(cleanup.RetryTransient);
        Assert.Equal(["run-001"], fixture.RunLock.ClearedRunIds);
    }

    // Test kind: collaboration test that a failed agent teardown is reported and keeps the record.
    [Fact]
    public void RunReportsAgentTeardownFailure()
    {
        // Arrange
        var fixture = new ServiceFixture();
        fixture.Driver.State = VmPowerState.Running;
        var inner = fixture.Driver.ExecuteHandler;
        fixture.Driver.ExecuteHandler = command =>
            command.Arguments.Count == 3 && command.Arguments[2].StartsWith("marker=", StringComparison.Ordinal)
                ? new ProcessResult(7, [], [])
                : inner(command);
        using var workspace = new TestWorkspace();
        var request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        var exit = fixture.Build().Run(request);

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains("cannot stop the guest isolation channel agent: exit 7", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.True(fixture.RunLock.HasActiveRun("run-001"));
        Assert.Empty(fixture.RunLock.ClearedRunIds);
    }

    // Test kind: collaboration test that agent teardown carries its dedicated audited recovery action.
    [Fact]
    public void RunDispatchesAgentTeardownUnderTheAgentStopAuditAction()
    {
        // Arrange
        var fixture = new ServiceFixture();
        fixture.Driver.State = VmPowerState.Running;
        using var workspace = new TestWorkspace();
        var request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        fixture.Build().Run(request);

        // Assert
        var teardown = Assert.Single(fixture.Driver.Executes, command => command.AuditAction == RecoveryActions.AgentStop);
        Assert.True(teardown.AsRoot);
        Assert.True(teardown.RetryTransient);
        Assert.Contains("run-001", teardown.Arguments[2], StringComparison.Ordinal);
    }

    // Test kind: collaboration test that a launch which reported failed registration can be
    // stopped idempotently and then clears its record.
    [Fact]
    public void RunClearsTheRecordAfterRegistrationFailureIsStopped()
    {
        // Arrange
        var fixture = new ServiceFixture();
        fixture.Driver.State = VmPowerState.Running;
        var inner = fixture.Driver.ExecuteHandler;
        fixture.Driver.ExecuteHandler = command =>
            command.Arguments.Count >= 3 && command.Arguments[2].Contains("nohup", StringComparison.Ordinal)
                ? new ProcessResult(1, [], System.Text.Encoding.UTF8.GetBytes("agent registration failed"))
                : inner(command);
        using var workspace = new TestWorkspace();
        var request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        var exit = fixture.Build().Run(request);

        // Assert
        Assert.Equal(1, exit);
        var teardown = Assert.Single(fixture.Driver.Executes, command => command.AuditAction == RecoveryActions.AgentStop);
        Assert.True(teardown.RetryTransient);
        Assert.Contains("agent pid record is missing and a process for run", teardown.Arguments[2], StringComparison.Ordinal);
        Assert.Equal(["run-001"], fixture.RunLock.ClearedRunIds);
    }

    // Test kind: collaboration test that a timed-out launch keeps teardown fail-closed on an empty record.
    [Fact]
    public void RunKeepsTeardownFailClosedWhenTheLaunchTimedOut()
    {
        // Arrange
        var fixture = new ServiceFixture();
        fixture.Driver.State = VmPowerState.Running;
        var inner = fixture.Driver.ExecuteHandler;
        fixture.Driver.ExecuteHandler = command =>
            command.Arguments.Count >= 3 && command.Arguments[2].Contains("nohup", StringComparison.Ordinal)
                ? new ProcessResult(1, [], System.Text.Encoding.UTF8.GetBytes("agent registration failed"), TimedOut: true)
                : inner(command);
        using var workspace = new TestWorkspace();
        var request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        fixture.Build().Run(request);

        // Assert
        var teardown = Assert.Single(fixture.Driver.Executes, command => command.AuditAction == RecoveryActions.AgentStop);
        Assert.Contains("agent pid record is empty or invalid", teardown.Arguments[2], StringComparison.Ordinal);
        Assert.Contains("agent pid record is missing and a process for run", teardown.Arguments[2], StringComparison.Ordinal);
    }

    // Test kind: collaboration test that a launch which fails without the registration report stays fail-closed.
    [Fact]
    public void RunKeepsTeardownFailClosedWhenTheLaunchFailsWithoutARegistrationReport()
    {
        // Arrange
        var fixture = new ServiceFixture();
        fixture.Driver.State = VmPowerState.Running;
        var inner = fixture.Driver.ExecuteHandler;
        fixture.Driver.ExecuteHandler = command =>
            command.Arguments.Count >= 3 && command.Arguments[2].Contains("nohup", StringComparison.Ordinal)
                ? new ProcessResult(1, [], [])
                : inner(command);
        using var workspace = new TestWorkspace();
        var request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        fixture.Build().Run(request);

        // Assert
        var teardown = Assert.Single(fixture.Driver.Executes, command => command.AuditAction == RecoveryActions.AgentStop);
        Assert.Contains("agent pid record is missing and a process for run", teardown.Arguments[2], StringComparison.Ordinal);
    }

    // Test kind: collaboration test that a teardown blocked by an audit failure leaves the ownership record held.
    [Fact]
    public void RunLeavesTheOwnershipRecordWhenAgentTeardownIsBlockedByAnAuditFailure()
    {
        // Arrange
        var fixture = new ServiceFixture();
        fixture.Driver.State = VmPowerState.Running;
        var inner = fixture.Driver.ExecuteHandler;
        fixture.Driver.ExecuteHandler = command =>
            command.AuditAction == RecoveryActions.AgentStop
                ? throw new AuditFailedException("every audit sink is down")
                : inner(command);
        using var workspace = new TestWorkspace();
        var request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        var exit = fixture.Build().Run(request);

        // Assert
        Assert.Equal(1, exit);
        Assert.True(fixture.RunLock.HasActiveRun("run-001"));
        Assert.Empty(fixture.RunLock.ClearedRunIds);
    }

    // Test kind: collaboration guardrail; a guest cleanup failure keeps the ownership record.
    [Fact]
    public void RunKeepsTheRecordWhenOwnGuestStateCannotBeRemoved()
    {
        // Arrange
        var fixture = new ServiceFixture();
        fixture.Driver.State = VmPowerState.Running;
        var inner = fixture.Driver.ExecuteHandler;
        fixture.Driver.ExecuteHandler = command =>
            command.AuditAction == RecoveryActions.RunCleanup
                ? new ProcessResult(9, [], [])
                : inner(command);
        using var workspace = new TestWorkspace();
        var request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        var exit = fixture.Build().Run(request);

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains("cannot remove the guest run state: exit 9", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.True(fixture.RunLock.HasActiveRun("run-001"));
        Assert.Empty(fixture.RunLock.ClearedRunIds);
    }

    // Test kind: collaboration test that an unverified agent exit keeps the ownership record held.
    [Fact]
    public void RunLeavesTheOwnershipRecordWhenTheAgentExitIsUnverified()
    {
        // Arrange
        var fixture = new ServiceFixture();
        fixture.Driver.State = VmPowerState.Running;
        var inner = fixture.Driver.ExecuteHandler;
        fixture.Driver.ExecuteHandler = command =>
            command.AuditAction == RecoveryActions.AgentStop ? new ProcessResult(1, [], []) : inner(command);
        using var workspace = new TestWorkspace();
        var request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        fixture.Build().Run(request);

        // Assert
        Assert.True(fixture.RunLock.HasActiveRun("run-001"));
        Assert.Empty(fixture.RunLock.ClearedRunIds);
    }

    // Test kind: collaboration test that a raw process error during agent stop still leaves the record held.
    [Fact]
    public void RunLeavesTheOwnershipRecordWhenAgentStopRaisesAnIoError()
    {
        // Arrange
        var fixture = new ServiceFixture();
        fixture.Driver.State = VmPowerState.Running;
        var inner = fixture.Driver.ExecuteHandler;
        fixture.Driver.ExecuteHandler = command =>
            command.AuditAction == RecoveryActions.AgentStop
                ? throw new IOException("pipe closed")
                : inner(command);
        using var workspace = new TestWorkspace();
        var request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        var exit = fixture.Build().Run(request);

        // Assert
        Assert.Equal(1, exit);
        Assert.True(fixture.RunLock.HasActiveRun("run-001"));
        Assert.Contains("pipe closed", fixture.Error.ToString(), StringComparison.Ordinal);
    }

    // Test kind: collaboration test that agent teardown still runs when artifact collection fails unexpectedly.
    [Fact]
    public void RunStopsTheAgentWhenArtifactCollectionRaisesAnUnexpectedError()
    {
        // Arrange
        var fixture = new ServiceFixture();
        fixture.Driver.State = VmPowerState.Running;
        fixture.Driver.PathExistsError = new InvalidOperationException("unexpected");
        using var workspace = new TestWorkspace();
        var request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        Assert.Throws<InvalidOperationException>(() => fixture.Build().Run(request));

        // Assert
        Assert.Single(fixture.Driver.Executes, command => command.AuditAction == RecoveryActions.AgentStop);
        Assert.False(fixture.RunLock.HasActiveRun("run-001"));
        Assert.Equal(["run-001"], fixture.RunLock.ClearedRunIds);
    }

    // Test kind: collaboration test that a clean teardown clears the ownership record.
    [Fact]
    public void RunClearsTheOwnershipRecordAfterACleanAgentTeardown()
    {
        // Arrange
        var fixture = new ServiceFixture();
        fixture.Driver.State = VmPowerState.Running;
        using var workspace = new TestWorkspace();
        var request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        fixture.Build().Run(request);

        // Assert
        Assert.False(fixture.RunLock.HasActiveRun("run-001"));
        Assert.Equal(["run-001"], fixture.RunLock.ClearedRunIds);
    }

    // Test kind: collaboration test that the ownership record is held before the agent launches.
    [Fact]
    public void RunHoldsTheOwnershipRecordBeforeLaunchingTheAgent()
    {
        // Arrange
        var fixture = new ServiceFixture();
        fixture.Driver.State = VmPowerState.Running;
        var recordedAtLaunch = false;
        var inner = fixture.Driver.ExecuteHandler;
        fixture.Driver.ExecuteHandler = command =>
        {
            if (command.Arguments.Count == 3 && command.Arguments[2].Contains("nohup", StringComparison.Ordinal))
            {
                recordedAtLaunch = fixture.RunLock.HasActiveRun("run-001");
            }

            return inner(command);
        };
        using var workspace = new TestWorkspace();
        var request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        fixture.Build().Run(request);

        // Assert
        Assert.True(recordedAtLaunch);
    }

    // Test kind: collaboration test that the agent never launches when the record cannot be created.
    [Fact]
    public void RunDoesNotLaunchTheAgentWhenTheOwnershipRecordCannotBeCreated()
    {
        // Arrange
        var fixture = new ServiceFixture();
        fixture.Driver.State = VmPowerState.Running;
        fixture.RunLock.FailAcquire = true;
        using var workspace = new TestWorkspace();
        var request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        var error = Assert.Throws<RunLockUnavailableException>(() => fixture.Build().Run(request));

        // Assert
        Assert.Contains("cannot create a run ownership record", error.Message, StringComparison.Ordinal);
        Assert.Empty(fixture.Driver.Operations);
        Assert.DoesNotContain(fixture.Driver.Executes, command =>
            command.Arguments.Count == 3 && command.Arguments[2].Contains("nohup", StringComparison.Ordinal));
    }

    // Test kind: collaboration test that a record that cannot be cleared is reported and stays held.
    [Fact]
    public void RunReportsAnOwnershipRecordThatCannotBeCleared()
    {
        // Arrange
        var fixture = new ServiceFixture();
        fixture.Driver.State = VmPowerState.Running;
        fixture.RunLock.FailClear = true;
        using var workspace = new TestWorkspace();
        var request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        var exit = fixture.Build().Run(request);

        // Assert
        Assert.Equal(1, exit);
        Assert.True(fixture.RunLock.HasActiveRun("run-001"));
        Assert.Contains("cannot clear", fixture.Error.ToString(), StringComparison.Ordinal);
    }
}
