using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace OcFleet.VmRunner.Tests;

public sealed class RecoverTests
{
    private const string Marker = "run-marker-1";
    private const string SelectedId = "11111111-2222-3333-4444-555555555555";
    private const string Transient = "PrlJob_GetResult: Invalid argument";
    private const string TransientRetCode = "PrlJob_GetRetCode: Invalid argument";

    // ---- Verify script: true external-boundary tests through a real shell (read-only contract).

    // Test kind: true external-boundary test of the read-only verify script.
    [Fact]
    public void VerifyAcceptsAMissingRecordWhenNoProcessCarriesTheRunMarker()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var state = new TestWorkspace();
        var pid = state.PathFor("agent.pid");

        // Act
        var exit = RunShell(AgentScripts.Verify(pid, Marker));

        // Assert
        Assert.Equal(0, exit);
    }

    // Test kind: true external-boundary test; a live agent is never accepted and never touched.
    [Fact]
    public void VerifyRejectsALiveAgentAndLeavesItAndItsRecordUntouched()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var state = new TestWorkspace();
        var pid = state.PathFor("agent.pid");
        using var agent = StartShell($"exec sh -c 'while :; do sleep 1; done' agent --run {Marker}");
        File.WriteAllText(pid, agent.Id.ToString(CultureInfo.InvariantCulture));
        try
        {
            // Act
            var exit = RunShell(AgentScripts.Verify(pid, Marker));

            // Assert
            Assert.NotEqual(0, exit);
            Assert.False(agent.HasExited);
            Assert.True(File.Exists(pid));
        }
        finally
        {
            agent.Kill();
            agent.WaitForExit();
        }
    }

    // Test kind: true external-boundary test; an agent whose record is missing is still found by marker.
    [Fact]
    public void VerifyRejectsALiveAgentWhoseRecordIsMissing()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var state = new TestWorkspace();
        var pid = state.PathFor("agent.pid");
        using var agent = StartShell($"exec sh -c 'while :; do sleep 1; done' agent --run {Marker}");
        try
        {
            // Act
            var exit = RunShell(AgentScripts.Verify(pid, Marker));

            // Assert
            Assert.NotEqual(0, exit);
        }
        finally
        {
            agent.Kill();
            agent.WaitForExit();
        }
    }

    // Test kind: true external-boundary test; a reused process id is an absent agent.
    [Fact]
    public void VerifyAcceptsARecordWhosePidBelongsToAnUnrelatedProcess()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var state = new TestWorkspace();
        var pid = state.PathFor("agent.pid");
        using var unrelated = StartShell("exec sleep 30");
        File.WriteAllText(pid, unrelated.Id.ToString(CultureInfo.InvariantCulture));
        try
        {
            // Act
            var exit = RunShell(AgentScripts.Verify(pid, Marker));

            // Assert
            Assert.Equal(0, exit);
            Assert.False(unrelated.HasExited);
        }
        finally
        {
            unrelated.Kill();
            unrelated.WaitForExit();
        }
    }

    // Test kind: true external-boundary test; a confirmed-absent process id is accepted.
    [Fact]
    public void VerifyAcceptsARecordWhosePidIsConfirmedAbsent()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var state = new TestWorkspace();
        var pid = state.PathFor("agent.pid");
        File.WriteAllText(pid, "4242");

        // Act
        var exit = RunShell("ps() { case \" $* \" in *\" -p \"*) return 1;; *) printf '%s\\n' init;; esac; }; "
            + AgentScripts.Verify(pid, Marker));

        // Assert
        Assert.Equal(0, exit);
    }

    // Test kind: true external-boundary test; empty and non-numeric records are unverified.
    [Theory]
    [InlineData("")]
    [InlineData("not-a-pid")]
    public void VerifyRejectsAnEmptyOrInvalidRecord(string content)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var state = new TestWorkspace();
        var pid = state.PathFor("agent.pid");
        File.WriteAllText(pid, content);

        // Act
        var exit = RunShell(AgentScripts.Verify(pid, Marker));

        // Assert
        Assert.NotEqual(0, exit);
    }

    // Test kind: true external-boundary test; an unreadable record is unverified.
    [Fact]
    public void VerifyRejectsARecordThatCannotBeRead()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var state = new TestWorkspace();
        var pid = state.PathFor("agent.pid");
        Directory.CreateDirectory(pid);

        // Act
        var exit = RunShell(AgentScripts.Verify(pid, Marker));

        // Assert
        Assert.NotEqual(0, exit);
    }

    // Test kind: true external-boundary test; a probe error is neither absence nor an agent.
    [Fact]
    public void VerifyRejectsARecordWhoseProbeFails()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var state = new TestWorkspace();
        var pid = state.PathFor("agent.pid");
        File.WriteAllText(pid, "4242");

        // Act
        var exit = RunShell("ps() { echo \"ps: cannot access process table\" >&2; return 1; }; "
            + AgentScripts.Verify(pid, Marker));

        // Assert
        Assert.NotEqual(0, exit);
    }

    // Test kind: true external-boundary test; a failing process listing is unverified.
    [Fact]
    public void VerifyRejectsAMissingRecordWhenTheProcessListingFails()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var state = new TestWorkspace();
        var pid = state.PathFor("agent.pid");

        // Act
        var exit = RunShell("ps() { return 2; }; " + AgentScripts.Verify(pid, Marker));

        // Assert
        Assert.NotEqual(0, exit);
    }

    // ---- FileRunLock.Recover: contract tests on a temporary directory.

    // Test kind: contract test of the marker store through the real file system.
    [Fact]
    public void RecoverReportsTheRecordedReasonWhileHoldingTheLock()
    {
        // Arrange
        using var state = new TestWorkspace();
        var gate = new FileRunLock(state.Root);
        using (var first = gate.Acquire(SelectedId))
        {
            first.MarkAgentInUse("run-old");
        }

        // Act
        using var lease = gate.Recover(SelectedId);

        // Assert
        Assert.Equal("run-old", lease.AgentInUseReason);
        Assert.Throws<RunLockHeldException>(() => gate.Acquire(SelectedId));
    }

    // Test kind: contract test; no marker reads as absent and Acquire keeps working.
    [Fact]
    public void RecoverReportsNoReasonWhenNoMarkerExists()
    {
        // Arrange
        using var state = new TestWorkspace();
        var gate = new FileRunLock(state.Root);

        // Act
        using var lease = gate.Recover(SelectedId);

        // Assert
        Assert.Null(lease.AgentInUseReason);
    }

    // Test kind: contract test; recovery refuses when a live run holds the lock.
    [Fact]
    public void RecoverRefusesWhileAnotherRunHoldsTheLock()
    {
        // Arrange
        using var state = new TestWorkspace();
        var gate = new FileRunLock(state.Root);
        using var held = gate.Acquire(SelectedId);

        // Act
        var error = Assert.Throws<RunLockHeldException>(() => gate.Recover(SelectedId));

        // Assert
        Assert.Contains("another VM run holds the run lock", error.Message, StringComparison.Ordinal);
    }

    // Test kind: contract test; clearing a recovered marker admits the next run.
    [Fact]
    public void RecoverThenClearAdmitsTheNextRun()
    {
        // Arrange
        using var state = new TestWorkspace();
        var gate = new FileRunLock(state.Root);
        using (var first = gate.Acquire(SelectedId))
        {
            first.MarkAgentInUse("run-old");
        }

        // Act
        using (var recovery = gate.Recover(SelectedId))
        {
            recovery.ClearAgentInUse();
        }

        // Assert
        using var next = gate.Acquire(SelectedId);
        Assert.Null(next.AgentInUseReason);
    }

    // Test kind: contract test; an unreadable marker is unavailable, not absent.
    [Fact]
    public void RecoverTreatsAnUnreadableMarkerAsUnavailableAndReleasesTheLock()
    {
        // Arrange
        using var state = new TestWorkspace();
        var gate = new FileRunLock(state.Root);
        Directory.CreateDirectory(state.PathFor($"vm-{SelectedId}.unsafe"));

        // Act
        var error = Assert.Throws<RunLockUnavailableException>(() => gate.Recover(SelectedId));

        // Assert
        Assert.Contains("storage error", error.Message, StringComparison.Ordinal);
        Directory.Delete(state.PathFor($"vm-{SelectedId}.unsafe"));
        using var again = gate.Recover(SelectedId);
        Assert.Null(again.AgentInUseReason);
    }

    // Test kind: contract test; the reason is read lazily so a concurrent removal reads as absent.
    [Fact]
    public void AgentInUseReasonReadsAbsentAfterTheMarkerIsRemoved()
    {
        // Arrange
        using var state = new TestWorkspace();
        var gate = new FileRunLock(state.Root);
        using var lease = gate.Acquire(SelectedId);
        lease.MarkAgentInUse("run-old");
        lease.ClearAgentInUse();

        // Act
        var reason = lease.AgentInUseReason;

        // Assert
        Assert.Null(reason);
    }

    // Test kind: contract test; a marker that becomes unreadable after the lock is taken is unavailable, not absent.
    [Fact]
    public void AgentInUseReasonReportsAMarkerThatCannotBeRead()
    {
        // Arrange
        using var state = new TestWorkspace();
        using var lease = new FileRunLock(state.Root).Acquire(SelectedId);
        Directory.CreateDirectory(state.PathFor($"vm-{SelectedId}.unsafe"));

        // Act
        var error = Assert.Throws<RunLockUnavailableException>(() => lease.AgentInUseReason);

        // Assert
        Assert.Contains("storage error", error.Message, StringComparison.Ordinal);
    }

    // ---- VmRunnerService.Recover: collaboration tests with a driver double and a recording lock.

    private static (VmRunnerServiceTests.ServiceFixture Fixture, VmRunnerService Service) Recovering(
        VmPowerState state,
        string reason = "run-old",
        Func<ExecCommand, ProcessResult>? verify = null)
    {
        var fixture = new VmRunnerServiceTests.ServiceFixture();
        fixture.Driver.State = state;
        fixture.RunLock.InUse = true;
        fixture.RunLock.Reason = reason;
        fixture.Driver.ExecuteHandler = verify ?? (_ => new ProcessResult(0, [], []));
        return (fixture, fixture.Build());
    }

    // Test kind: collaboration test; nothing to recover touches neither guest nor marker.
    [Fact]
    public void RecoverDoesNothingWhenNoMarkerExists()
    {
        // Arrange
        var fixture = new VmRunnerServiceTests.ServiceFixture();
        var service = fixture.Build();

        // Act
        var exit = service.Recover(fixture.Root);

        // Assert
        Assert.Equal(0, exit);
        Assert.Empty(fixture.Driver.Operations);
        Assert.Equal(0, fixture.RunLock.Cleared);
        Assert.Contains("nothing to recover", fixture.Output.ToString(), StringComparison.Ordinal);
    }

    // Test kind: collaboration test; a verified-absent agent clears the marker and records evidence.
    [Fact]
    public void RecoverClearsTheMarkerWhenTheGuestProvesNoAgentAndRecordsEvidence()
    {
        // Arrange
        var (fixture, service) = Recovering(VmPowerState.Running);

        // Act
        var exit = service.Recover(fixture.Root);

        // Assert
        Assert.Equal(0, exit);
        Assert.Equal(1, fixture.RunLock.Cleared);
        Assert.False(fixture.RunLock.InUse);
        var verify = Assert.Single(fixture.Driver.Executes, command => command.AuditAction == RecoveryActions.AgentVerify);
        Assert.True(verify.AsRoot);
        Assert.True(verify.ReadOnlyProbe);
        Assert.Contains(AgentScripts.PidPath("/var/run/oc-fleet-ui-isolation", "run-old"), verify.Arguments[2], StringComparison.Ordinal);
        var record = Assert.Single(fixture.Audit.Records, item => item.Phase == "recovery" && item.Action == RecoveryActions.AgentVerify);
        Assert.Equal("run-001", record.RunId);
        Assert.Contains("verified", record.Output, StringComparison.Ordinal);
        Assert.Contains("run-old", record.Output, StringComparison.Ordinal);
        Assert.Contains("cleared", fixture.Output.ToString(), StringComparison.Ordinal);
    }

    // Test kind: collaboration guardrail; a live or unverifiable guest never clears the marker.
    [Theory]
    [InlineData(1, false, "still running")]
    [InlineData(2, false, "still running")]
    [InlineData(255, false, "still running")]
    [InlineData(0, true, "timed out")]
    public void RecoverKeepsTheMarkerWhenTheVerificationFails(int exitCode, bool timedOut, string expected)
    {
        // Arrange
        var (fixture, service) = Recovering(
            VmPowerState.Running,
            verify: _ => new ProcessResult(exitCode, [], Encoding.UTF8.GetBytes("agent 7 is still running"), timedOut));

        // Act
        var exit = service.Recover(fixture.Root);

        // Assert
        Assert.Equal(1, exit);
        Assert.Equal(0, fixture.RunLock.Cleared);
        Assert.True(fixture.RunLock.InUse);
        Assert.Contains("marker is kept", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.Contains(expected, fixture.Error.ToString(), StringComparison.Ordinal);
    }

    // Test kind: collaboration test; a powered-off guest cannot hold a live agent.
    [Fact]
    public void RecoverClearsTheMarkerWhenTheVmIsStopped()
    {
        // Arrange
        var (fixture, service) = Recovering(VmPowerState.Stopped);

        // Act
        var exit = service.Recover(fixture.Root);

        // Assert
        Assert.Equal(0, exit);
        Assert.Equal(1, fixture.RunLock.Cleared);
        Assert.Empty(fixture.Driver.Executes);
        var record = Assert.Single(fixture.Audit.Records, item => item.Action == RecoveryActions.AgentVerify);
        Assert.Contains("stopped", record.Output, StringComparison.Ordinal);
    }

    // Test kind: collaboration guardrail; a suspended guest resumes with its agent, so it is unverifiable.
    [Theory]
    [InlineData("Suspended")]
    [InlineData("Paused")]
    [InlineData("Unknown")]
    public void RecoverKeepsTheMarkerWhenTheVmCannotBeProbed(string stateName)
    {
        // Arrange
        var (fixture, service) = Recovering(Enum.Parse<VmPowerState>(stateName));

        // Act
        var exit = service.Recover(fixture.Root);

        // Assert
        Assert.Equal(1, exit);
        Assert.Equal(0, fixture.RunLock.Cleared);
        Assert.Empty(fixture.Driver.Executes);
        Assert.Contains("marker is kept", fixture.Error.ToString(), StringComparison.Ordinal);
    }

    // Test kind: collaboration guardrail; an unusable recorded run id is never probed or cleared.
    [Theory]
    [InlineData("")]
    [InlineData("../escape")]
    [InlineData("has space")]
    public void RecoverKeepsTheMarkerWhenTheRecordedRunIdIsUnusable(string reason)
    {
        // Arrange
        var (fixture, service) = Recovering(VmPowerState.Running, reason);

        // Act
        var exit = service.Recover(fixture.Root);

        // Assert
        Assert.Equal(1, exit);
        Assert.Equal(0, fixture.RunLock.Cleared);
        Assert.Empty(fixture.Driver.Executes);
        Assert.Contains("marker is kept", fixture.Error.ToString(), StringComparison.Ordinal);
    }

    // Test kind: collaboration guardrail with a crash double; a driver failure mid-probe keeps the marker.
    [Fact]
    public void RecoverKeepsTheMarkerWhenTheDriverCrashesMidProbe()
    {
        // Arrange
        var (fixture, service) = Recovering(
            VmPowerState.Running,
            verify: _ => throw new DriverUnavailableException("guest channel lost"));

        // Act
        var error = Assert.Throws<DriverUnavailableException>(() => service.Recover(fixture.Root));

        // Assert
        Assert.Contains("guest channel lost", error.Message, StringComparison.Ordinal);
        Assert.Equal(0, fixture.RunLock.Cleared);
        Assert.True(fixture.RunLock.InUse);
        Assert.Equal(1, fixture.RunLock.Released);
    }

    // Test kind: collaboration guardrail with a crash double; an unreadable power state keeps the marker.
    [Fact]
    public void RecoverKeepsTheMarkerWhenThePowerStateCannotBeRead()
    {
        // Arrange
        var (fixture, service) = Recovering(VmPowerState.Running);
        fixture.Driver.QueryStateError = new DriverUnavailableException("state unreadable");

        // Act
        Assert.Throws<DriverUnavailableException>(() => service.Recover(fixture.Root));

        // Assert
        Assert.Equal(0, fixture.RunLock.Cleared);
        Assert.True(fixture.RunLock.InUse);
    }

    // Test kind: collaboration test; recovery refuses while a run holds the lock and never touches the guest.
    [Fact]
    public void RecoverRefusesWhileTheRunLockIsHeld()
    {
        // Arrange
        var (fixture, service) = Recovering(VmPowerState.Running);
        fixture.RunLock.Held = true;

        // Act
        Assert.Throws<RunLockHeldException>(() => service.Recover(fixture.Root));

        // Assert
        Assert.Empty(fixture.Driver.Operations);
        Assert.Equal(0, fixture.RunLock.Cleared);
    }

    // Test kind: collaboration guardrail; a failed evidence write stops the clear.
    [Fact]
    public void RecoverKeepsTheMarkerWhenTheEvidenceCannotBeWritten()
    {
        // Arrange
        var (fixture, service) = Recovering(VmPowerState.Stopped);
        fixture.Audit.AppendError = new AuditFailedException("audit unavailable");

        // Act
        Assert.Throws<AuditFailedException>(() => service.Recover(fixture.Root));

        // Assert
        Assert.Equal(0, fixture.RunLock.Cleared);
        Assert.True(fixture.RunLock.InUse);
    }

    // Test kind: collaboration test; a marker that cannot be removed is reported and stays.
    [Fact]
    public void RecoverReportsAMarkerThatCannotBeCleared()
    {
        // Arrange
        var (fixture, service) = Recovering(VmPowerState.Stopped);
        fixture.RunLock.FailClear = true;

        // Act
        var error = Assert.Throws<RunLockUnavailableException>(() => service.Recover(fixture.Root));

        // Assert
        Assert.Contains("cannot clear", error.Message, StringComparison.Ordinal);
        Assert.True(fixture.RunLock.InUse);
    }

    // ---- Launch retry: collaboration tests.

    private static bool IsLaunch(ExecCommand command) =>
        command.Arguments.Count >= 3 && command.Arguments[2].Contains("nohup", StringComparison.Ordinal);

    private static ProcessResult Transient255(string message = Transient) =>
        new(255, [], Encoding.UTF8.GetBytes(message));

    private static (VmRunnerServiceTests.ServiceFixture Fixture, List<ExecCommand> Launches, Action<Func<ExecCommand, ProcessResult>> Launch, Action<Func<ExecCommand, ProcessResult>> Verify)
        LaunchFixture()
    {
        var fixture = new VmRunnerServiceTests.ServiceFixture();
        fixture.Driver.State = VmPowerState.Running;
        var inner = fixture.Driver.ExecuteHandler;
        var launches = new List<ExecCommand>();
        Func<ExecCommand, ProcessResult> launch = _ => new ProcessResult(0, [], []);
        Func<ExecCommand, ProcessResult> verify = _ => new ProcessResult(0, [], []);
        fixture.Driver.ExecuteHandler = command =>
        {
            if (IsLaunch(command))
            {
                launches.Add(command);
                return launch(command);
            }

            return command.AuditAction == RecoveryActions.AgentVerify ? verify(command) : inner(command);
        };
        return (fixture, launches, handler => launch = handler, handler => verify = handler);
    }

    private static void AssertTeardownFailsClosed(VmRunnerServiceTests.ServiceFixture fixture)
    {
        var teardown = Assert.Single(fixture.Driver.Executes, command => command.AuditAction == RecoveryActions.AgentStop);
        Assert.Contains("launch outcome is unknown", teardown.Arguments[2], StringComparison.Ordinal);
    }

    private static int RunSuite(VmRunnerServiceTests.ServiceFixture fixture, TestWorkspace workspace) =>
        fixture.Build().Run(fixture.Request(skipSetup: true) with { Workspace = workspace.Root });

    // Test kind: collaboration test; one transient 255 then success launches once more after a read-only verification.
    [Theory]
    [InlineData(Transient)]
    [InlineData(TransientRetCode)]
    public void RunRetriesTheLaunchOnceAfterATransientFailureWhenVerifyProvesNoAgent(string message)
    {
        // Arrange
        var (fixture, launches, launch, _) = LaunchFixture();
        var attempts = 0;
        launch(_ => ++attempts == 1 ? Transient255(message) : new ProcessResult(0, [], []));
        using var workspace = new TestWorkspace();

        // Act
        var exit = RunSuite(fixture, workspace);

        // Assert
        Assert.Equal(0, exit);
        Assert.Equal(2, launches.Count);
        var verify = Assert.Single(fixture.Driver.Executes, command => command.AuditAction == RecoveryActions.AgentVerify);
        Assert.True(verify.ReadOnlyProbe);
        Assert.True(verify.AsRoot);
        Assert.Contains("run-001", verify.Arguments[2], StringComparison.Ordinal);
        Assert.Equal(1, fixture.RunLock.Acquired);
    }

    // Test kind: collaboration test; a persistent transient failure stops after three launches.
    [Fact]
    public void RunStopsRetryingTheLaunchAfterThreeAttempts()
    {
        // Arrange
        var (fixture, launches, launch, _) = LaunchFixture();
        launch(_ => Transient255());
        using var workspace = new TestWorkspace();

        // Act
        var exit = RunSuite(fixture, workspace);

        // Assert
        Assert.Equal(1, exit);
        Assert.Equal(3, launches.Count);
        Assert.Contains("cannot start the guest isolation channel: exit 255", fixture.Error.ToString(), StringComparison.Ordinal);
        AssertTeardownFailsClosed(fixture);
    }

    // Test kind: collaboration guardrail; a verify that cannot prove absence blocks the second launch.
    [Theory]
    [InlineData(1, false)]
    [InlineData(255, false)]
    [InlineData(0, true)]
    public void RunNeverRelaunchesWhenVerifyDoesNotProveNoAgent(int exitCode, bool timedOut)
    {
        // Arrange
        var (fixture, launches, launch, verify) = LaunchFixture();
        launch(_ => Transient255());
        verify(_ => new ProcessResult(exitCode, [], [], timedOut));
        using var workspace = new TestWorkspace();

        // Act
        var exit = RunSuite(fixture, workspace);

        // Assert
        Assert.Equal(1, exit);
        Assert.Single(launches);
        AssertTeardownFailsClosed(fixture);
    }

    // Test kind: collaboration test; a crash while verifying keeps fail-closed behavior.
    [Fact]
    public void RunNeverRelaunchesWhenVerifyCrashes()
    {
        // Arrange
        var (fixture, launches, launch, verify) = LaunchFixture();
        launch(_ => Transient255());
        verify(_ => throw new DriverUnavailableException("guest channel lost"));
        using var workspace = new TestWorkspace();

        // Act
        var exit = RunSuite(fixture, workspace);

        // Assert
        Assert.Equal(1, exit);
        Assert.Single(launches);
        Assert.Contains("guest channel lost", fixture.Error.ToString(), StringComparison.Ordinal);
        AssertTeardownFailsClosed(fixture);
    }

    // Test kind: collaboration guardrail; only the observed transient failure is retried.
    [Theory]
    [InlineData(255, false, "some other prlctl failure")]
    [InlineData(1, false, Transient)]
    [InlineData(255, true, Transient)]
    public void RunDoesNotRetryAFailureThatIsNotTheTransientOne(int exitCode, bool timedOut, string message)
    {
        // Arrange
        var (fixture, launches, launch, _) = LaunchFixture();
        launch(_ => new ProcessResult(exitCode, [], Encoding.UTF8.GetBytes(message), timedOut));
        using var workspace = new TestWorkspace();

        // Act
        var exit = RunSuite(fixture, workspace);

        // Assert
        Assert.Equal(1, exit);
        Assert.Single(launches);
        Assert.DoesNotContain(fixture.Driver.Executes, command => command.AuditAction == RecoveryActions.AgentVerify);
    }

    // Test kind: collaboration test; registration failure still reports that no agent started.
    [Fact]
    public void RunStillReportsNoAgentStartedWhenRegistrationFailsAfterARetry()
    {
        // Arrange
        var (fixture, launches, launch, _) = LaunchFixture();
        var attempts = 0;
        launch(_ => ++attempts == 1
            ? Transient255()
            : new ProcessResult(1, [], Encoding.UTF8.GetBytes(AgentScripts.RegistrationFailedMessage)));
        using var workspace = new TestWorkspace();

        // Act
        var exit = RunSuite(fixture, workspace);

        // Assert
        Assert.Equal(1, exit);
        Assert.Equal(2, launches.Count);
        var teardown = Assert.Single(fixture.Driver.Executes, command => command.AuditAction == RecoveryActions.AgentStop);
        Assert.DoesNotContain("launch outcome is unknown", teardown.Arguments[2], StringComparison.Ordinal);
    }

    // ---- CLI verb.

    // Test kind: collaboration test through the CLI dispatch.
    [Fact]
    public void CliRecoverClearsTheMarkerWhenTheGuestIsStopped()
    {
        // Arrange
        using var fixture = new CliRecoverFixture();
        fixture.RunLock.InUse = true;
        fixture.Driver.State = VmPowerState.Stopped;

        // Act
        var exit = fixture.Run(["recover"]);

        // Assert
        Assert.Equal(0, exit);
        Assert.Equal(1, fixture.RunLock.Cleared);
    }

    // Test kind: collaboration test; recover takes no options.
    [Fact]
    public void CliRecoverRejectsOptions()
    {
        // Arrange
        using var fixture = new CliRecoverFixture();

        // Act
        var exit = fixture.Run(["recover", "--force"]);

        // Assert
        Assert.Equal(2, exit);
        Assert.Contains("unknown recover option '--force'", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.Equal(0, fixture.RunLock.Cleared);
    }

    // Test kind: collaboration test; a failed verification exits nonzero through the CLI.
    [Fact]
    public void CliRecoverExitsNonZeroAndKeepsTheMarkerWhenTheGuestIsUnverifiable()
    {
        // Arrange
        using var fixture = new CliRecoverFixture();
        fixture.RunLock.InUse = true;
        fixture.Driver.State = VmPowerState.Suspended;

        // Act
        var exit = fixture.Run(["recover"]);

        // Assert
        Assert.Equal(1, exit);
        Assert.Equal(0, fixture.RunLock.Cleared);
    }

    // Test kind: collaboration test; the unknown-command usage text names recover.
    [Fact]
    public void CliUsageNamesTheRecoverCommand()
    {
        // Arrange
        using var fixture = new CliRecoverFixture();

        // Act
        var exit = fixture.Run([]);

        // Assert
        Assert.Equal(2, exit);
        Assert.Contains("recover", fixture.Error.ToString(), StringComparison.Ordinal);
    }

    private sealed class CliRecoverFixture : IDisposable
    {
        public TestWorkspace Workspace { get; } = new();

        public FakeVmDriver Driver { get; } = new();

        public FakeRunLock RunLock { get; } = new();

        public StringWriter Error { get; } = new();

        public int Run(string[] args)
        {
            var process = new FakeProcessPort
            {
                RunHandler = request => request.FileName == "git"
                    ? new ProcessResult(0, Encoding.UTF8.GetBytes($"worktree {Workspace.Root}\n"), [])
                    : new ProcessResult(0, [], []),
            };
            var application = new CliApplication(
                process,
                new FakeClock(),
                new FakeRunIdSource(),
                new FakePolicyStore(PolicyResult.Success(new VmPolicy("parallels", "selected-vm", SelectedId, ["selected-vm"]))),
                new FakeWaiter(),
                RunLock,
                new GuestGuard(new FakeChannelFacts(), new FakeChannelClient(), new FakeGuestHostProbe(), new FakeNonceSource(), new FakePathResolver()),
                _ => Driver,
                new StringWriter(),
                Error);
            return application.Run(args, new Dictionary<string, string?>(), Workspace.Root);
        }

        public void Dispose() => Workspace.Dispose();
    }

    private static Process StartShell(string script) =>
        Process.Start(new ProcessStartInfo("/bin/sh") { ArgumentList = { "-c", script } })
            ?? throw new InvalidOperationException("the shell process did not start");

    private static int RunShell(string script)
    {
        var info = new ProcessStartInfo("/bin/sh") { RedirectStandardOutput = true, RedirectStandardError = true };
        info.ArgumentList.Add("-c");
        info.ArgumentList.Add(script);
        using var process = Process.Start(info)
            ?? throw new InvalidOperationException("the shell process did not start");
        process.StandardOutput.ReadToEnd();
        process.StandardError.ReadToEnd();
        process.WaitForExit();
        return process.ExitCode;
    }
}
