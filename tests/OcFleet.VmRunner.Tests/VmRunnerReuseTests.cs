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
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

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
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        var exit = fixture.Build().Run(request);

        // Assert
        Assert.Equal(0, exit);
        Assert.Contains("start", fixture.Driver.Operations);
        Assert.DoesNotContain("resume", fixture.Driver.Operations);
        Assert.Contains("stop", fixture.Driver.Operations);
    }

    // Test kind: collaboration test that a running clone without an ownership receipt is refused.
    [Fact]
    public void RunRefusesToReuseARunningCloneWithoutOwnershipReceipt()
    {
        // Arrange
        var fixture = new ServiceFixture();
        fixture.Driver.State = VmPowerState.Running;
        fixture.Driver.HasOwnedCloneValue = false;
        fixture.Driver.HasCloneReceiptValue = true;
        using var workspace = new TestWorkspace();
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        var exit = fixture.Build().Run(request);

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains("no local ownership receipt", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("copy-in", fixture.Driver.Operations);
        Assert.DoesNotContain("stop", fixture.Driver.Operations);
    }

    // Test kind: collaboration test that an existing stopped clone without a receipt is refused.
    [Fact]
    public void RunRefusesToReplaceAnExistingCloneWithoutOwnershipReceipt()
    {
        // Arrange
        var fixture = new ServiceFixture();
        fixture.Driver.State = VmPowerState.Stopped;
        fixture.Driver.CloneExistsValue = true;
        fixture.Driver.HasOwnedCloneValue = false;
        fixture.Driver.HasCloneReceiptValue = false;
        using var workspace = new TestWorkspace();
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        var exit = fixture.Build().Run(request);

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains("no local ownership receipt", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("delete", fixture.Driver.Operations);
        Assert.DoesNotContain("start", fixture.Driver.Operations);
    }

    // Test kind: collaboration test that a stopped clone with a stopped ownership receipt is
    // replaced (deleted) before a fresh isolated start without being treated as reusable.
    [Fact]
    public void RunDeletesAnOwnedIdleCloneBeforeStartingAFreshClone()
    {
        // Arrange
        var fixture = new ServiceFixture();
        fixture.Driver.State = VmPowerState.Stopped;
        fixture.Driver.CloneExistsValue = true;
        fixture.Driver.HasOwnedCloneValue = false;
        fixture.Driver.HasCloneReceiptValue = true;
        fixture.Driver.StartCallback = () => fixture.Driver.HasOwnedCloneValue = true;
        fixture.Driver.DeleteCallback = () => fixture.Driver.CloneExistsValue = false;
        using var workspace = new TestWorkspace();
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        var exit = fixture.Build().Run(request);

        // Assert
        Assert.Equal(0, exit);
        Assert.Equal(["check", "verify-isolation", "query-state", "delete", "start"], fixture.Driver.Operations.Take(5));
        Assert.Equal("stop", fixture.Driver.Operations[^1]);
        var log = File.ReadAllText(Path.Combine(request.ArtifactsRoot, fixture.RunIds.Value, "run.log"));
        Assert.Contains("cleanup=delete_stale_clone", log, StringComparison.Ordinal);
    }

    // Test kind: collaboration guardrail that an owned stopped clone is replaced while another
    // run is active, because the power gate serializes the delete and start, and teardown skips
    // stopping the clone while the peer run remains active.
    [Fact]
    public void RunReplacesStoppedOwnedCloneWhileAnotherRunIsActiveAndSkipsStop()
    {
        // Arrange
        var fixture = new ServiceFixture();
        fixture.Driver.State = VmPowerState.Stopped;
        fixture.Driver.CloneExistsValue = true;
        fixture.RunLock.Candidates.Add(new RunCandidate("run-active", Active: true));
        using var workspace = new TestWorkspace();
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        var exit = fixture.Build().Run(request);

        // Assert
        Assert.Equal(0, exit);
        Assert.Equal(["check", "verify-isolation", "query-state", "delete", "start"], fixture.Driver.Operations.Take(5));
        Assert.DoesNotContain("stop", fixture.Driver.Operations);
        var log = File.ReadAllText(Path.Combine(request.ArtifactsRoot, fixture.RunIds.Value, "run.log"));
        Assert.Contains("cleanup=delete_stale_clone", log, StringComparison.Ordinal);
        Assert.Contains("cleanup=stop_skipped_other_active_run", log, StringComparison.Ordinal);
    }

    // Test kind: collaboration guardrail that an owned clone is not deleted while stale records are pending.
    [Fact]
    public void RunRefusesToDeleteOwnedCloneWhilePendingRecordsExist()
    {
        // Arrange
        var fixture = new ServiceFixture();
        fixture.Driver.State = VmPowerState.Stopped;
        fixture.Driver.CloneExistsValue = true;
        fixture.RunLock.Candidates.Add(new RunCandidate("run-pending", Active: false));
        using var workspace = new TestWorkspace();
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        var exit = fixture.Build().Run(request);

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains("pending cleanup", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("active or pending cleanup", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("run recover first", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("delete", fixture.Driver.Operations);
        Assert.DoesNotContain("start", fixture.Driver.Operations);
    }

    // Test kind: collaboration guardrail that an active peer does not override the refusal to
    // replace an owned clone while another inactive record is pending cleanup.
    [Fact]
    public void RunRefusesToDeleteOwnedCloneWhileActiveAndPendingRecordsExist()
    {
        // Arrange
        var fixture = new ServiceFixture();
        fixture.Driver.State = VmPowerState.Stopped;
        fixture.Driver.CloneExistsValue = true;
        fixture.RunLock.Candidates.Add(new RunCandidate("run-active", Active: true));
        fixture.RunLock.Candidates.Add(new RunCandidate("run-pending", Active: false));
        using var workspace = new TestWorkspace();
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        var exit = fixture.Build().Run(request);

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains("pending cleanup", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("run recover first", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("delete", fixture.Driver.Operations);
        Assert.DoesNotContain("start", fixture.Driver.Operations);
    }

    // Test kind: collaboration test that teardown skips stopping a clone without a receipt.
    [Fact]
    public void RunSkipsStopWhenOwnershipReceiptIsMissingAtTeardown()
    {
        // Arrange
        var fixture = new ServiceFixture();
        fixture.Driver.State = VmPowerState.Stopped;
        fixture.Driver.HasOwnedCloneValue = false;
        fixture.Driver.HasCloneReceiptValue = false;
        fixture.Driver.StartCallback = () => fixture.Driver.HasOwnedCloneValue = true;
        fixture.Driver.HasCloneReceiptHandler = () => !fixture.Driver.Operations.Contains("copy-in");
        using var workspace = new TestWorkspace();
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        var exit = fixture.Build().Run(request);

        // Assert
        Assert.Equal(0, exit);
        Assert.Contains("start", fixture.Driver.Operations);
        Assert.DoesNotContain("stop", fixture.Driver.Operations);
        var log = File.ReadAllText(Path.Combine(request.ArtifactsRoot, fixture.RunIds.Value, "run.log"));
        Assert.Contains("cleanup=stop_skipped_unowned_clone", log, StringComparison.Ordinal);
    }

    // Test kind: collaboration test that suspended and paused VMs are refused without resuming.
    [Theory]
    [InlineData("Suspended")]
    [InlineData("Paused")]
    public void RunRefusesSuspendedOrPausedVmWithoutResuming(string stateName)
    {
        // Arrange
        var fixture = new ServiceFixture();
        fixture.Driver.State = Enum.Parse<VmPowerState>(stateName);
        using var workspace = new TestWorkspace();
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        var exit = fixture.Build().Run(request);

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains("unsupported power state", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("resume", fixture.Driver.Operations);
        Assert.DoesNotContain("start", fixture.Driver.Operations);
        Assert.DoesNotContain("stop", fixture.Driver.Operations);
    }

    // Test kind: collaboration test that an unrecognized state fails closed.
    [Fact]
    public void RunFailsNamingUnsupportedStateWithoutPowerCommands()
    {
        // Arrange
        var fixture = new ServiceFixture();
        fixture.Driver.State = VmPowerState.Unknown;
        using var workspace = new TestWorkspace();
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        var exit = fixture.Build().Run(request);

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains("unsupported power state: Unknown", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("start", fixture.Driver.Operations);
        Assert.DoesNotContain("stop", fixture.Driver.Operations);
    }

    // Test kind: collaboration guardrail that a failed start never reuses a clone the runner did
    // not prove it started; the pending creation receipt only permits cleanup teardown.
    [Fact]
    public void RunRefusesToReuseTheVmWhenAFailedStartFindsItRunning()
    {
        // Arrange
        var fixture = new ServiceFixture();
        fixture.Driver.State = VmPowerState.Stopped;
        fixture.Driver.HasOwnedCloneValue = false;
        fixture.Driver.HasCloneReceiptValue = true;
        fixture.Driver.StartCallback = () => fixture.Driver.State = VmPowerState.Running;
        fixture.Driver.StartError = new DriverUnavailableException("not stopped");
        using var workspace = new TestWorkspace();
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        var exit = fixture.Build().Run(request);

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains("not stopped", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.Single(fixture.Driver.Operations, operation => operation == "start");
        Assert.Contains("stop", fixture.Driver.Operations);
        Assert.DoesNotContain("copy-in", fixture.Driver.Operations);
    }

    // Test kind: collaboration guardrail that a failed start records dispatch and never the old
    // reuse marker, even when the clone is observed running.
    [Fact]
    public void RunLogsDispatchedStartAndDoesNotReuseWhenAFailedStartFindsTheVmRunning()
    {
        // Arrange
        var fixture = new ServiceFixture();
        fixture.Driver.State = VmPowerState.Stopped;
        fixture.Driver.HasOwnedCloneValue = false;
        fixture.Driver.HasCloneReceiptValue = true;
        fixture.Driver.StartCallback = () => fixture.Driver.State = VmPowerState.Running;
        fixture.Driver.StartError = new DriverUnavailableException("not stopped");
        using var workspace = new TestWorkspace();
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        fixture.Build().Run(request);

        // Assert
        var log = File.ReadAllText(Path.Combine(request.ArtifactsRoot, fixture.RunIds.Value, "run.log"));
        Assert.Contains("start_dispatched=true", log, StringComparison.Ordinal);
        Assert.DoesNotContain("start_recovered=reused_running_vm", log, StringComparison.Ordinal);
        Assert.Contains("cleanup=stop", log, StringComparison.Ordinal);
    }

    // Test kind: collaboration test that a failed start surfaces unchanged and stops the
    // pending clone for cleanup.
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
        fixture.Driver.HasOwnedCloneValue = false;
        fixture.Driver.HasCloneReceiptValue = true;
        fixture.Driver.StartCallback = () => fixture.Driver.State = Enum.Parse<VmPowerState>(afterState);
        fixture.Driver.StartError = new DriverUnavailableException("start failed");
        using var workspace = new TestWorkspace();
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        var exit = fixture.Build().Run(request);

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains("start failed", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.Single(fixture.Driver.Operations, operation => operation == "start");
        Assert.DoesNotContain("resume", fixture.Driver.Operations);
        Assert.Contains("stop", fixture.Driver.Operations);
        Assert.Single(fixture.Driver.Operations, operation => operation == "query-state");
    }

    // Test kind: collaboration test that a failed start is not re-queried and still surfaces its
    // original failure while stopping the pending clone.
    [Fact]
    public void RunSurfacesTheOriginalStartFailureWhenTheRequeryFails()
    {
        // Arrange
        var fixture = new ServiceFixture();
        fixture.Driver.State = VmPowerState.Stopped;
        fixture.Driver.HasOwnedCloneValue = false;
        fixture.Driver.HasCloneReceiptValue = true;
        fixture.Driver.StartCallback = () => fixture.Driver.QueryStateError = new DriverUnavailableException("state unreadable");
        fixture.Driver.StartError = new DriverUnavailableException("start failed");
        using var workspace = new TestWorkspace();
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        var exit = fixture.Build().Run(request);

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains("start failed", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("state unreadable", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.Single(fixture.Driver.Operations, operation => operation == "query-state");
        Assert.Contains("stop", fixture.Driver.Operations);
    }

    // Test kind: collaboration test that a dispatched-then-failed start is never re-queried or
    // reused, and its pending receipt still permits teardown cleanup.
    [Fact]
    public void RunDoesNotRecoverWhenTheStartWasDispatchedBeforeTheAuditFailed()
    {
        // Arrange
        var fixture = new ServiceFixture();
        fixture.Driver.State = VmPowerState.Stopped;
        fixture.Driver.HasOwnedCloneValue = false;
        fixture.Driver.HasCloneReceiptValue = true;
        fixture.Driver.StartCallback = () => fixture.Driver.State = VmPowerState.Running;
        fixture.Driver.StartError = new AuditFailedException("audit sink down", dispatched: true);
        using var workspace = new TestWorkspace();
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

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
        VmRunRequest request = fixture.Request(skipSetup: true);

        // Act
        RunLockUnavailableException error = Assert.Throws<RunLockUnavailableException>(() => fixture.Build().Run(request));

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
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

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
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        fixture.Build().Run(request);

        // Assert
        Assert.Equal(["selected-vm"], fixture.RunLock.VmIds);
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
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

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
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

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
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        var exit = fixture.Build().Run(request);

        // Assert
        Assert.Equal(0, exit);
        ExecCommand teardown = Assert.Single(fixture.Driver.Executes, command => command.AsRoot && command.Arguments.Count == 3 && command.Arguments[2].StartsWith("marker=", StringComparison.Ordinal));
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
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        var exit = fixture.Build().Run(request);

        // Assert
        Assert.Equal(1, exit);
        Assert.DoesNotContain(fixture.Driver.Executes, command => command.Arguments.Count == 3 && command.Arguments[2].StartsWith("marker=", StringComparison.Ordinal));
        ExecCommand cleanup = Assert.Single(fixture.Driver.Executes, command => command.AuditAction == RecoveryActions.RunCleanup);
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
        Func<ExecCommand, ProcessResult> inner = fixture.Driver.ExecuteHandler;
        fixture.Driver.ExecuteHandler = command =>
            command.Arguments.Count == 3 && command.Arguments[2].StartsWith("marker=", StringComparison.Ordinal)
                ? new ProcessResult(7, [], [])
                : inner(command);
        using var workspace = new TestWorkspace();
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        var exit = fixture.Build().Run(request);

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains("cannot stop the guest isolation channel agent: exit 7", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.True(fixture.RunLock.HasRecord("run-001"));
        Assert.False(fixture.RunLock.HasActiveRun("run-001"));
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
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        fixture.Build().Run(request);

        // Assert
        ExecCommand teardown = Assert.Single(fixture.Driver.Executes, command => command.AuditAction == RecoveryActions.AgentStop);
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
        Func<ExecCommand, ProcessResult> inner = fixture.Driver.ExecuteHandler;
        fixture.Driver.ExecuteHandler = command =>
            command.Arguments.Count >= 3 && command.Arguments[2].Contains("nohup", StringComparison.Ordinal)
                ? new ProcessResult(1, [], System.Text.Encoding.UTF8.GetBytes("agent registration failed"))
                : inner(command);
        using var workspace = new TestWorkspace();
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        var exit = fixture.Build().Run(request);

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains("cannot start the guest isolation channel", fixture.Error.ToString(), StringComparison.Ordinal);
        ExecCommand teardown = Assert.Single(fixture.Driver.Executes, command => command.AuditAction == RecoveryActions.AgentStop);
        Assert.True(teardown.RetryTransient);
        Assert.DoesNotContain("launch outcome is unknown", teardown.Arguments[2], StringComparison.Ordinal);
        Assert.Contains("an agent for run $marker is still running", teardown.Arguments[2], StringComparison.Ordinal);
        Assert.Single(fixture.Driver.Executes, command => command.AuditAction == RecoveryActions.RunCleanup);
        Assert.Equal(["run-001"], fixture.RunLock.ClearedRunIds);
    }

    // Test kind: collaboration test that a timed-out launch has an unknown outcome, so teardown
    // fails closed on a missing pid, keeps the ownership record, and skips cleanup and VM stop.
    [Fact]
    public void RunKeepsTheRecordAndSkipsCleanupAndVmStopWhenTheLaunchTimesOut()
    {
        // Arrange
        var fixture = new ServiceFixture();
        fixture.Driver.State = VmPowerState.Stopped;
        Func<ExecCommand, ProcessResult> inner = fixture.Driver.ExecuteHandler;
        fixture.Driver.ExecuteHandler = command =>
        {
            if (command.Arguments.Count >= 3 && command.Arguments[2].Contains("nohup", StringComparison.Ordinal))
            {
                return new ProcessResult(1, [], System.Text.Encoding.UTF8.GetBytes(AgentScripts.RegistrationFailedMessage), TimedOut: true);
            }

            return command.AuditAction == RecoveryActions.AgentStop
                ? new ProcessResult(1, [], System.Text.Encoding.UTF8.GetBytes("agent pid record is missing and the launch outcome is unknown"))
                : inner(command);
        };
        using var workspace = new TestWorkspace();
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        var exit = fixture.Build().Run(request);

        // Assert
        Assert.Equal(1, exit);
        ExecCommand teardown = Assert.Single(fixture.Driver.Executes, command => command.AuditAction == RecoveryActions.AgentStop);
        Assert.True(teardown.RetryTransient);
        Assert.Contains("launch outcome is unknown", teardown.Arguments[2], StringComparison.Ordinal);
        Assert.Contains("cannot start the guest isolation channel: exit 1", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.True(fixture.RunLock.HasRecord("run-001"));
        Assert.False(fixture.RunLock.HasActiveRun("run-001"));
        Assert.Empty(fixture.RunLock.ClearedRunIds);
        Assert.DoesNotContain(fixture.Driver.Executes, command => command.AuditAction == RecoveryActions.RunCleanup);
        Assert.DoesNotContain("stop", fixture.Driver.Operations);
        Assert.Contains("start", fixture.Driver.Operations);
        var log = File.ReadAllText(Path.Combine(request.ArtifactsRoot, fixture.RunIds.Value, "run.log"));
        Assert.Contains("teardown_error=cannot stop the guest isolation channel agent: exit 1", log, StringComparison.Ordinal);
        Assert.Contains("cleanup=stop_skipped_uncleared_record", log, StringComparison.Ordinal);
    }

    // Test kind: collaboration test that a launch which fails without the registration report has
    // an unknown outcome, so teardown fails closed on a missing pid and keeps the ownership record.
    [Fact]
    public void RunKeepsTheRecordAndSkipsCleanupAndVmStopWhenTheLaunchFailsWithoutARegistrationReport()
    {
        // Arrange
        var fixture = new ServiceFixture();
        fixture.Driver.State = VmPowerState.Stopped;
        Func<ExecCommand, ProcessResult> inner = fixture.Driver.ExecuteHandler;
        fixture.Driver.ExecuteHandler = command =>
        {
            if (command.Arguments.Count >= 3 && command.Arguments[2].Contains("nohup", StringComparison.Ordinal))
            {
                return new ProcessResult(1, [], []);
            }

            return command.AuditAction == RecoveryActions.AgentStop
                ? new ProcessResult(1, [], System.Text.Encoding.UTF8.GetBytes("agent pid record is missing and the launch outcome is unknown"))
                : inner(command);
        };
        using var workspace = new TestWorkspace();
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        var exit = fixture.Build().Run(request);

        // Assert
        Assert.Equal(1, exit);
        ExecCommand teardown = Assert.Single(fixture.Driver.Executes, command => command.AuditAction == RecoveryActions.AgentStop);
        Assert.Contains("launch outcome is unknown", teardown.Arguments[2], StringComparison.Ordinal);
        Assert.Contains("cannot start the guest isolation channel: exit 1", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.True(fixture.RunLock.HasRecord("run-001"));
        Assert.False(fixture.RunLock.HasActiveRun("run-001"));
        Assert.Empty(fixture.RunLock.ClearedRunIds);
        Assert.DoesNotContain(fixture.Driver.Executes, command => command.AuditAction == RecoveryActions.RunCleanup);
        Assert.DoesNotContain("stop", fixture.Driver.Operations);
        Assert.Contains("start", fixture.Driver.Operations);
        var log = File.ReadAllText(Path.Combine(request.ArtifactsRoot, fixture.RunIds.Value, "run.log"));
        Assert.Contains("teardown_error=cannot stop the guest isolation channel agent: exit 1", log, StringComparison.Ordinal);
        Assert.Contains("cleanup=stop_skipped_uncleared_record", log, StringComparison.Ordinal);
    }

    // Test kind: collaboration test that a launch whose guest exec throws has an unknown outcome,
    // so teardown fails closed on a missing pid and keeps the ownership record.
    [Fact]
    public void RunKeepsTheRecordAndSkipsCleanupAndVmStopWhenTheLaunchExecutionThrows()
    {
        // Arrange
        var fixture = new ServiceFixture();
        fixture.Driver.State = VmPowerState.Stopped;
        Func<ExecCommand, ProcessResult> inner = fixture.Driver.ExecuteHandler;
        fixture.Driver.ExecuteHandler = command =>
        {
            if (command.Arguments.Count >= 3 && command.Arguments[2].Contains("nohup", StringComparison.Ordinal))
            {
                throw new DriverUnavailableException("guest launch transport failed");
            }

            return command.AuditAction == RecoveryActions.AgentStop
                ? new ProcessResult(1, [], System.Text.Encoding.UTF8.GetBytes("agent pid record is missing and the launch outcome is unknown"))
                : inner(command);
        };
        using var workspace = new TestWorkspace();
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        var exit = fixture.Build().Run(request);

        // Assert
        Assert.Equal(1, exit);
        ExecCommand teardown = Assert.Single(fixture.Driver.Executes, command => command.AuditAction == RecoveryActions.AgentStop);
        Assert.Contains("launch outcome is unknown", teardown.Arguments[2], StringComparison.Ordinal);
        Assert.Contains("guest launch transport failed", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.True(fixture.RunLock.HasRecord("run-001"));
        Assert.False(fixture.RunLock.HasActiveRun("run-001"));
        Assert.Empty(fixture.RunLock.ClearedRunIds);
        Assert.DoesNotContain(fixture.Driver.Executes, command => command.AuditAction == RecoveryActions.RunCleanup);
        Assert.DoesNotContain("stop", fixture.Driver.Operations);
        Assert.Contains("start", fixture.Driver.Operations);
        var log = File.ReadAllText(Path.Combine(request.ArtifactsRoot, fixture.RunIds.Value, "run.log"));
        Assert.Contains("teardown_error=cannot stop the guest isolation channel agent: exit 1", log, StringComparison.Ordinal);
        Assert.Contains("cleanup=stop_skipped_uncleared_record", log, StringComparison.Ordinal);
    }

    // Test kind: collaboration test that a teardown blocked by an audit failure leaves the ownership record held.
    [Fact]
    public void RunLeavesTheOwnershipRecordWhenAgentTeardownIsBlockedByAnAuditFailure()
    {
        // Arrange
        var fixture = new ServiceFixture();
        fixture.Driver.State = VmPowerState.Running;
        Func<ExecCommand, ProcessResult> inner = fixture.Driver.ExecuteHandler;
        fixture.Driver.ExecuteHandler = command =>
            command.AuditAction == RecoveryActions.AgentStop
                ? throw new AuditFailedException("every audit sink is down")
                : inner(command);
        using var workspace = new TestWorkspace();
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        var exit = fixture.Build().Run(request);

        // Assert
        Assert.Equal(1, exit);
        Assert.True(fixture.RunLock.HasRecord("run-001"));
        Assert.False(fixture.RunLock.HasActiveRun("run-001"));
        Assert.Empty(fixture.RunLock.ClearedRunIds);
    }

    // Test kind: collaboration guardrail; a guest cleanup failure keeps the ownership record.
    [Fact]
    public void RunKeepsTheRecordWhenOwnGuestStateCannotBeRemoved()
    {
        // Arrange
        var fixture = new ServiceFixture();
        fixture.Driver.State = VmPowerState.Running;
        Func<ExecCommand, ProcessResult> inner = fixture.Driver.ExecuteHandler;
        fixture.Driver.ExecuteHandler = command =>
            command.AuditAction == RecoveryActions.RunCleanup
                ? new ProcessResult(9, [], [])
                : inner(command);
        using var workspace = new TestWorkspace();
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        var exit = fixture.Build().Run(request);

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains("cannot remove the guest run state: exit 9", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.True(fixture.RunLock.HasRecord("run-001"));
        Assert.False(fixture.RunLock.HasActiveRun("run-001"));
        Assert.Empty(fixture.RunLock.ClearedRunIds);
    }

    // Test kind: collaboration guardrail; a guest cleanup failure on a run that started the clone
    // keeps the ownership record and leaves the clone running.
    [Fact]
    public void RunKeepsTheRecordAndLeavesTheStartedCloneRunningWhenOwnGuestCleanupFails()
    {
        // Arrange
        var fixture = new ServiceFixture();
        fixture.Driver.State = VmPowerState.Stopped;
        fixture.Driver.StartCallback = () => fixture.Driver.State = VmPowerState.Running;
        Func<ExecCommand, ProcessResult> inner = fixture.Driver.ExecuteHandler;
        fixture.Driver.ExecuteHandler = command =>
            command.AuditAction == RecoveryActions.RunCleanup
                ? new ProcessResult(9, [], [])
                : inner(command);
        using var workspace = new TestWorkspace();
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        var exit = fixture.Build().Run(request);

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains("cannot remove the guest run state: exit 9", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.True(fixture.RunLock.HasRecord("run-001"));
        Assert.False(fixture.RunLock.HasActiveRun("run-001"));
        Assert.Empty(fixture.RunLock.ClearedRunIds);
        Assert.Contains("start", fixture.Driver.Operations);
        Assert.DoesNotContain("stop", fixture.Driver.Operations);
        var log = File.ReadAllText(Path.Combine(request.ArtifactsRoot, fixture.RunIds.Value, "run.log"));
        Assert.Contains("cleanup=stop_skipped_uncleared_record", log, StringComparison.Ordinal);
    }

    // Test kind: collaboration test that an unverified agent exit keeps the ownership record held.
    [Fact]
    public void RunLeavesTheOwnershipRecordWhenTheAgentExitIsUnverified()
    {
        // Arrange
        var fixture = new ServiceFixture();
        fixture.Driver.State = VmPowerState.Running;
        Func<ExecCommand, ProcessResult> inner = fixture.Driver.ExecuteHandler;
        fixture.Driver.ExecuteHandler = command =>
            command.AuditAction == RecoveryActions.AgentStop ? new ProcessResult(1, [], []) : inner(command);
        using var workspace = new TestWorkspace();
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        fixture.Build().Run(request);

        // Assert
        Assert.True(fixture.RunLock.HasRecord("run-001"));
        Assert.False(fixture.RunLock.HasActiveRun("run-001"));
        Assert.Empty(fixture.RunLock.ClearedRunIds);
    }

    // Test kind: collaboration test that a raw process error during agent stop still leaves the record held.
    [Fact]
    public void RunLeavesTheOwnershipRecordWhenAgentStopRaisesAnIoError()
    {
        // Arrange
        var fixture = new ServiceFixture();
        fixture.Driver.State = VmPowerState.Running;
        Func<ExecCommand, ProcessResult> inner = fixture.Driver.ExecuteHandler;
        fixture.Driver.ExecuteHandler = command =>
            command.AuditAction == RecoveryActions.AgentStop
                ? throw new IOException("pipe closed")
                : inner(command);
        using var workspace = new TestWorkspace();
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        var exit = fixture.Build().Run(request);

        // Assert
        Assert.Equal(1, exit);
        Assert.True(fixture.RunLock.HasRecord("run-001"));
        Assert.False(fixture.RunLock.HasActiveRun("run-001"));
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
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        Assert.Throws<InvalidOperationException>(() => fixture.Build().Run(request));

        // Assert
        Assert.Single(fixture.Driver.Executes, command => command.AuditAction == RecoveryActions.AgentStop);
        Assert.False(fixture.RunLock.HasRecord("run-001"));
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
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        fixture.Build().Run(request);

        // Assert
        Assert.False(fixture.RunLock.HasRecord("run-001"));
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
        Func<ExecCommand, ProcessResult> inner = fixture.Driver.ExecuteHandler;
        fixture.Driver.ExecuteHandler = command =>
        {
            if (command.Arguments.Count == 3 && command.Arguments[2].Contains("nohup", StringComparison.Ordinal))
            {
                recordedAtLaunch = fixture.RunLock.HasActiveRun("run-001");
            }

            return inner(command);
        };
        using var workspace = new TestWorkspace();
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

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
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        RunLockUnavailableException error = Assert.Throws<RunLockUnavailableException>(() => fixture.Build().Run(request));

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
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        var exit = fixture.Build().Run(request);

        // Assert
        Assert.Equal(1, exit);
        Assert.True(fixture.RunLock.HasRecord("run-001"));
        Assert.False(fixture.RunLock.HasActiveRun("run-001"));
        Assert.Contains("cannot clear", fixture.Error.ToString(), StringComparison.Ordinal);
    }

    // Test kind: collaboration guardrail; a started VM is not stopped when this run could not clear
    // its own ownership record.
    [Fact]
    public void RunDoesNotStopTheStartedVmWhenItsOwnershipRecordCannotBeCleared()
    {
        // Arrange
        var fixture = new ServiceFixture();
        fixture.Driver.State = VmPowerState.Stopped;
        fixture.RunLock.FailClear = true;
        using var workspace = new TestWorkspace();
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        var exit = fixture.Build().Run(request);

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains("start", fixture.Driver.Operations);
        Assert.DoesNotContain("stop", fixture.Driver.Operations);
        Assert.Contains("cannot clear", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.True(fixture.RunLock.HasRecord("run-001"));
        Assert.False(fixture.RunLock.HasActiveRun("run-001"));
        Assert.Equal(1, fixture.RunLock.PowerGateAcquired);
        Assert.Equal(1, fixture.RunLock.PowerGateReleased);
        var log = File.ReadAllText(Path.Combine(request.ArtifactsRoot, fixture.RunIds.Value, "run.log"));
        Assert.Contains("cleanup=stop_skipped_uncleared_record", log, StringComparison.Ordinal);
    }

    // Test kind: collaboration guardrail; a power gate failure before the start decision fails
    // closed without issuing power commands.
    [Fact]
    public void RunFailsClosedWhenPowerGateCannotBeAcquiredForStart()
    {
        // Arrange
        var fixture = new ServiceFixture();
        fixture.Driver.State = VmPowerState.Stopped;
        fixture.RunLock.FailPowerGate = true;
        using var workspace = new TestWorkspace();
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        var exit = fixture.Build().Run(request);

        // Assert
        Assert.Equal(1, exit);
        Assert.Equal(["check", "verify-isolation"], fixture.Driver.Operations);
        Assert.Contains("cannot acquire the VM power gate", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.Equal(0, fixture.RunLock.PowerGateAcquired);
        Assert.Equal(["run-001"], fixture.RunLock.ClearedRunIds);
        Assert.False(fixture.RunLock.HasRecord("run-001"));
    }

    // Test kind: collaboration guardrail; a power gate failure before stopping fails closed and
    // leaves the VM running.
    [Fact]
    public void RunFailsClosedWhenPowerGateCannotBeAcquiredBeforeStopping()
    {
        // Arrange
        var fixture = new ServiceFixture();
        fixture.Driver.State = VmPowerState.Stopped;
        fixture.Driver.StartCallback = () => fixture.RunLock.FailPowerGate = true;
        using var workspace = new TestWorkspace();
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        var exit = fixture.Build().Run(request);

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains("start", fixture.Driver.Operations);
        Assert.DoesNotContain("stop", fixture.Driver.Operations);
        Assert.Contains("cannot acquire the VM power gate", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.Equal(["run-001"], fixture.RunLock.ClearedRunIds);
        Assert.Equal(1, fixture.RunLock.PowerGateAcquired);
        Assert.Equal(1, fixture.RunLock.PowerGateReleased);
        Assert.False(fixture.RunLock.PowerGateHeld);
    }

    // Test kind: collaboration guardrail; the power gate spans the start decision and the stop
    // check and stop, and is released before guest work.
    [Fact]
    public void RunHoldsThePowerGateAcrossPowerDecisionsAndReleasesItBeforeGuestWork()
    {
        // Arrange
        var fixture = new ServiceFixture();
        fixture.Driver.State = VmPowerState.Stopped;
        var gateAtQuery = false;
        var gateAtStart = false;
        var gateAtStop = false;
        var gateDuringExec = false;
        fixture.Driver.QueryStateCallback = () => gateAtQuery = fixture.RunLock.PowerGateHeld;
        fixture.Driver.StartCallback = () =>
        {
            gateAtStart = fixture.RunLock.PowerGateHeld;
            fixture.Driver.State = VmPowerState.Running;
        };
        fixture.Driver.StopCallback = () => gateAtStop = fixture.RunLock.PowerGateHeld;
        Func<ExecCommand, ProcessResult> inner = fixture.Driver.ExecuteHandler;
        fixture.Driver.ExecuteHandler = command =>
        {
            gateDuringExec |= fixture.RunLock.PowerGateHeld;
            return inner(command);
        };
        using var workspace = new TestWorkspace();
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        var exit = fixture.Build().Run(request);

        // Assert
        Assert.Equal(0, exit);
        Assert.True(gateAtQuery);
        Assert.True(gateAtStart);
        Assert.True(gateAtStop);
        Assert.False(gateDuringExec);
        Assert.True(fixture.RunLock.HasOtherActiveCheckedWhileGateHeld);
        Assert.Equal(2, fixture.RunLock.PowerGateAcquired);
        Assert.Equal(2, fixture.RunLock.PowerGateReleased);
        Assert.False(fixture.RunLock.PowerGateHeld);
        Assert.Equal(2, fixture.RunLock.PowerGateVmIds.Count);
    }

    // Test kind: collaboration guardrail; a start decision and its later stop happen under the
    // power gate.
    [Fact]
    public void RunStartsUnderThePowerGate()
    {
        // Arrange
        var fixture = new ServiceFixture();
        fixture.Driver.State = VmPowerState.Stopped;
        var gateAtQuery = false;
        var gateAtStart = false;
        var gateAtStop = false;
        fixture.Driver.QueryStateCallback = () => gateAtQuery = fixture.RunLock.PowerGateHeld;
        fixture.Driver.StartCallback = () =>
        {
            gateAtStart = fixture.RunLock.PowerGateHeld;
            fixture.Driver.State = VmPowerState.Running;
        };
        fixture.Driver.StopCallback = () => gateAtStop = fixture.RunLock.PowerGateHeld;
        using var workspace = new TestWorkspace();
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        var exit = fixture.Build().Run(request);

        // Assert
        Assert.Equal(0, exit);
        Assert.True(gateAtQuery);
        Assert.True(gateAtStart);
        Assert.True(gateAtStop);
        Assert.Equal(2, fixture.RunLock.PowerGateAcquired);
        Assert.Equal(2, fixture.RunLock.PowerGateReleased);
    }

    // Test kind: collaboration guardrail; querying a reused running VM happens under the power gate
    // and does not stop the VM.
    [Fact]
    public void RunQueriesAReusedRunningVmUnderThePowerGate()
    {
        // Arrange
        var fixture = new ServiceFixture();
        fixture.Driver.State = VmPowerState.Running;
        var gateAtQuery = false;
        fixture.Driver.QueryStateCallback = () => gateAtQuery = fixture.RunLock.PowerGateHeld;
        using var workspace = new TestWorkspace();
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        var exit = fixture.Build().Run(request);

        // Assert
        Assert.Equal(0, exit);
        Assert.True(gateAtQuery);
        Assert.Equal(1, fixture.RunLock.PowerGateAcquired);
        Assert.Equal(1, fixture.RunLock.PowerGateReleased);
        Assert.DoesNotContain("stop", fixture.Driver.Operations);
    }

    // Test kind: collaboration guardrail; a running start sweep exclusively acquires a stale record
    // and removes only its exact guest paths before copying this run's workspace.
    [Fact]
    public void RunCleansPendingStaleRunGuestStateBeforeCopyingItsOwnWorkspace()
    {
        // Arrange
        var fixture = new ServiceFixture();
        fixture.Driver.State = VmPowerState.Running;
        fixture.RunLock.Candidates.Add(new RunCandidate("run-old", Active: false));
        fixture.RunLock.GuestRoots["run-old"] = AgentScripts.DefaultGuestRoot;
        var cleanupBeforeCopyIn = false;
        Func<ExecCommand, ProcessResult> inner = fixture.Driver.ExecuteHandler;
        fixture.Driver.ExecuteHandler = command =>
        {
            if (command.AuditAction == RecoveryActions.RunCleanup
                && command.Arguments.Count == 3
                && command.Arguments[2].Contains("run_id=run-old", StringComparison.Ordinal))
            {
                cleanupBeforeCopyIn = fixture.Driver.CopyIns.Count == 0;
            }

            return inner(command);
        };
        using var workspace = new TestWorkspace();
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        var exit = fixture.Build().Run(request);

        // Assert
        Assert.Equal(0, exit);
        Assert.Equal("run-old", Assert.Single(fixture.RunLock.StaleAcquired).RunId);
        Assert.Equal(["run-old", "run-001"], fixture.RunLock.ClearedRunIds);
        Assert.False(fixture.RunLock.HasRecord("run-old"));
        Assert.False(fixture.RunLock.HasRecord("run-001"));
        Assert.True(cleanupBeforeCopyIn);
        ExecCommand verify = Assert.Single(fixture.Driver.Executes, command =>
            command.AuditAction == RecoveryActions.AgentVerify
            && command.Arguments[2].Contains("/run-old/", StringComparison.Ordinal));
        Assert.True(verify.AsRoot);
        ExecCommand cleanup = Assert.Single(fixture.Driver.Executes, command =>
            command.AuditAction == RecoveryActions.RunCleanup
            && command.Arguments[2].Contains("run_id=run-old", StringComparison.Ordinal));
        Assert.True(cleanup.RetryTransient);
        Assert.Contains("guest_root=/tmp/oc-fleet-ui", cleanup.Arguments[2], StringComparison.Ordinal);
        Assert.Contains("channel_root=/var/run/oc-fleet-ui-isolation", cleanup.Arguments[2], StringComparison.Ordinal);
        Assert.Contains("log_root=/tmp", cleanup.Arguments[2], StringComparison.Ordinal);
        Assert.Contains("oc-fleet-ui-tmp-$run_id", cleanup.Arguments[2], StringComparison.Ordinal);
        Assert.DoesNotContain("/tmp/oc-fleet-ui/run-old", cleanup.Arguments[2], StringComparison.Ordinal);
        Assert.DoesNotContain("/var/run/oc-fleet-ui-isolation/run-old", cleanup.Arguments[2], StringComparison.Ordinal);
        Assert.DoesNotContain("/tmp/oc-fleet-ui-tmp-run-old", cleanup.Arguments[2], StringComparison.Ordinal);
        Assert.DoesNotContain("*", cleanup.Arguments[2], StringComparison.Ordinal);
        var log = File.ReadAllText(Path.Combine(request.ArtifactsRoot, fixture.RunIds.Value, "run.log"));
        Assert.Contains("stale_cleanup=cleared:run-old", log, StringComparison.Ordinal);
    }

    // Test kind: collaboration guardrail; a stale cleanup failure keeps the stale record pending
    // while the new run still completes.
    [Fact]
    public void RunKeepsAPendingStaleRecordWhenItsGuestCleanupFails()
    {
        // Arrange
        var fixture = new ServiceFixture();
        fixture.Driver.State = VmPowerState.Running;
        fixture.RunLock.Candidates.Add(new RunCandidate("run-old", Active: false));
        fixture.RunLock.GuestRoots["run-old"] = AgentScripts.DefaultGuestRoot;
        Func<ExecCommand, ProcessResult> inner = fixture.Driver.ExecuteHandler;
        fixture.Driver.ExecuteHandler = command =>
            command.AuditAction == RecoveryActions.RunCleanup
            && command.Arguments.Count == 3
            && command.Arguments[2].Contains("run_id=run-old", StringComparison.Ordinal)
                ? new ProcessResult(5, [], [])
                : inner(command);
        using var workspace = new TestWorkspace();
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        var exit = fixture.Build().Run(request);

        // Assert
        Assert.Equal(0, exit);
        Assert.Equal("run-old", Assert.Single(fixture.RunLock.StaleAcquired).RunId);
        Assert.Equal(["run-001"], fixture.RunLock.ClearedRunIds);
        Assert.True(fixture.RunLock.HasRecord("run-old"));
        Assert.False(fixture.RunLock.HasRecord("run-001"));
        Assert.Contains(
            "cannot remove the guest state for run run-old (exit 5)",
            fixture.Error.ToString(),
            StringComparison.Ordinal);
        var log = File.ReadAllText(Path.Combine(request.ArtifactsRoot, fixture.RunIds.Value, "run.log"));
        Assert.Contains("stale_cleanup=pending:run-old", log, StringComparison.Ordinal);
    }

    // Test kind: collaboration guardrail; the running start sweep cleans only acquirable stale
    // records and leaves active, own, invalid, and contested records untouched.
    [Fact]
    public void RunSweepsOnlyAcquirableStaleRunsAndLeavesActivePeersUntouched()
    {
        // Arrange
        var fixture = new ServiceFixture();
        fixture.Driver.State = VmPowerState.Running;
        fixture.RunLock.Candidates.Add(new RunCandidate("run-active", Active: true));
        fixture.RunLock.Candidates.Add(new RunCandidate("run-001", Active: false));
        fixture.RunLock.Candidates.Add(new RunCandidate("bad id", Active: false));
        fixture.RunLock.Candidates.Add(new RunCandidate("run-locked", Active: false));
        fixture.RunLock.Candidates.Add(new RunCandidate("run-old", Active: false));
        fixture.RunLock.GuestRoots["run-old"] = AgentScripts.DefaultGuestRoot;
        fixture.RunLock.UnacquirableRunIds.Add("run-locked");
        using var workspace = new TestWorkspace();
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        var exit = fixture.Build().Run(request);

        // Assert
        Assert.Equal(0, exit);
        Assert.Equal("run-old", Assert.Single(fixture.RunLock.StaleAcquired).RunId);
        Assert.Equal(["run-old", "run-001"], fixture.RunLock.ClearedRunIds);
        Assert.False(fixture.RunLock.HasRecord("run-old"));
        Assert.True(fixture.RunLock.HasRecord("run-active"));
        Assert.True(fixture.RunLock.HasRecord("bad id"));
        Assert.True(fixture.RunLock.HasRecord("run-locked"));
        Assert.DoesNotContain(fixture.Driver.Executes, command =>
            command.AuditAction == RecoveryActions.RunCleanup
            && command.Arguments[2].Contains("run_id=run-active", StringComparison.Ordinal));
        Assert.DoesNotContain(fixture.Driver.Executes, command =>
            command.AuditAction == RecoveryActions.RunCleanup
            && command.Arguments[2].Contains("run_id='bad id'", StringComparison.Ordinal));
        Assert.DoesNotContain(fixture.Driver.Executes, command =>
            command.AuditAction == RecoveryActions.RunCleanup
            && command.Arguments[2].Contains("run_id=run-locked", StringComparison.Ordinal));
        var log = File.ReadAllText(Path.Combine(request.ArtifactsRoot, fixture.RunIds.Value, "run.log"));
        Assert.Contains("stale_cleanup=cleared:run-old", log, StringComparison.Ordinal);
    }

    // Test kind: collaboration guardrail; when the VM becomes stopped during the start sweep the
    // stale record stays cleanup-pending and the run log reports pending rather than cleared.
    [Fact]
    public void RunLogsAPendingStaleRecordWhenTheVmStopsDuringTheSweep()
    {
        // Arrange
        var fixture = new ServiceFixture();
        fixture.Driver.State = VmPowerState.Running;
        var queries = 0;
        fixture.Driver.QueryStateCallback = () =>
        {
            queries++;
            if (queries > 1)
            {
                fixture.Driver.State = VmPowerState.Stopped;
            }
        };
        fixture.RunLock.Candidates.Add(new RunCandidate("run-old", Active: false));
        using var workspace = new TestWorkspace();
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        var exit = fixture.Build().Run(request);

        // Assert
        Assert.Equal(0, exit);
        Assert.True(fixture.RunLock.HasRecord("run-old"));
        Assert.Equal(["run-001"], fixture.RunLock.ClearedRunIds);
        var log = File.ReadAllText(Path.Combine(request.ArtifactsRoot, fixture.RunIds.Value, "run.log"));
        Assert.Contains("stale_cleanup=pending:run-old", log, StringComparison.Ordinal);
        Assert.DoesNotContain("stale_cleanup=cleared:run-old", log, StringComparison.Ordinal);
    }
}
