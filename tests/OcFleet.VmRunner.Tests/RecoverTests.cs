using System.Diagnostics;
using System.Text;

namespace OcFleet.VmRunner.Tests;

public sealed class RecoverTests
{
    private readonly string Marker = $"run-{Guid.NewGuid():N}"[..16];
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
        var fake = FakePs(lookup: "echo 'wrong probe' >&2; return 9", list: "printf '%s\\n' init 'sleep 30'");

        // Act
        var exit = RunShell(fake + AgentScripts.Verify(pid, Marker));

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
        File.WriteAllText(pid, "4242");
        var fake = FakePs(lookup: $"echo 'agent --run {Marker}'", list: "echo 'wrong probe' >&2; return 9");

        // Act
        var exit = RunShell(fake + AgentScripts.Verify(pid, Marker));

        // Assert
        Assert.NotEqual(0, exit);
        Assert.True(File.Exists(pid));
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
        var fake = FakePs(lookup: "echo 'wrong probe' >&2; return 9", list: $"printf '%s\\n' init 'agent --run {Marker}'");

        // Act
        var exit = RunShell(fake + AgentScripts.Verify(pid, Marker));

        // Assert
        Assert.NotEqual(0, exit);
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
        File.WriteAllText(pid, "4242");
        var fake = FakePs(lookup: "echo 'sleep 30'", list: "printf '%s\\n' init 'sleep 30'");

        // Act
        var exit = RunShell(fake + AgentScripts.Verify(pid, Marker));

        // Assert
        Assert.Equal(0, exit);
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

    // ---- VmRunnerService.Recover: collaboration tests with a driver double and a recording lock.

    private static (VmRunnerServiceTests.ServiceFixture Fixture, VmRunnerService Service) Recovering(
        VmPowerState state,
        string reason = "run-old",
        bool legacy = false,
        bool active = false,
        Func<ExecCommand, ProcessResult>? verify = null,
        Func<ExecCommand, ProcessResult>? stop = null,
        Func<ExecCommand, ProcessResult>? cleanup = null)
    {
        var fixture = new VmRunnerServiceTests.ServiceFixture();
        fixture.Driver.State = state;
        fixture.RunLock.Candidates.Add(new RunCandidate(reason, legacy, active));
        fixture.Driver.ExecuteHandler = command => command.AuditAction switch
        {
            RecoveryActions.AgentVerify => verify?.Invoke(command) ?? new ProcessResult(0, [], []),
            RecoveryActions.AgentStop => stop?.Invoke(command) ?? new ProcessResult(0, [], []),
            RecoveryActions.RunCleanup => cleanup?.Invoke(command) ?? new ProcessResult(0, [], []),
            _ => new ProcessResult(0, [], []),
        };
        return (fixture, fixture.Build());
    }

    // Test kind: collaboration test; nothing to recover touches neither guest nor registry.
    [Fact]
    public void RecoverDoesNothingWhenNoOwnershipRecordExists()
    {
        // Arrange
        var fixture = new VmRunnerServiceTests.ServiceFixture();
        VmRunnerService service = fixture.Build();

        // Act
        var exit = service.Recover(fixture.Root);

        // Assert
        Assert.Equal(0, exit);
        Assert.Empty(fixture.Driver.Operations);
        Assert.Equal(0, fixture.RunLock.Cleared);
        Assert.Contains("nothing to recover", fixture.Output.ToString(), StringComparison.Ordinal);
    }

    // Test kind: collaboration test; an active run's record and agent are reported and untouched.
    [Fact]
    public void RecoverLeavesAnActiveRunUntouchedAndExitsZero()
    {
        // Arrange
        (VmRunnerServiceTests.ServiceFixture? fixture, VmRunnerService? service) = Recovering(VmPowerState.Running, "run-active", active: true);

        // Act
        var exit = service.Recover(fixture.Root);

        // Assert
        Assert.Equal(0, exit);
        Assert.Empty(fixture.Driver.Executes);
        Assert.DoesNotContain("stop", fixture.Driver.Operations);
        Assert.DoesNotContain("query-state", fixture.Driver.Operations);
        Assert.Empty(fixture.RunLock.StaleAcquired);
        Assert.Empty(fixture.RunLock.ClearedRunIds);
        AuditRecord record = Assert.Single(fixture.Audit.Records, item => item.Action == RecoveryActions.ActiveSkip);
        Assert.Equal("run-001", record.RunId);
        Assert.Contains("run-active", record.Command, StringComparison.Ordinal);
        Assert.Contains("active run run-active", record.Output, StringComparison.Ordinal);
        Assert.Contains("left untouched", fixture.Output.ToString(), StringComparison.Ordinal);
        Assert.Contains("run-active", fixture.Output.ToString(), StringComparison.Ordinal);
    }

    // Test kind: collaboration guardrail; a legacy marker reported active is left untouched and
    // recover still exits zero.
    [Fact]
    public void RecoverLeavesALegacyActiveRunUntouchedAndExitsZero()
    {
        // Arrange
        (VmRunnerServiceTests.ServiceFixture? fixture, VmRunnerService? service) = Recovering(VmPowerState.Running, "run-legacy", legacy: true, active: true);

        // Act
        var exit = service.Recover(fixture.Root);

        // Assert
        Assert.Equal(0, exit);
        Assert.True(fixture.RunLock.HasRecord("run-legacy"));
        Assert.Empty(fixture.Driver.Executes);
        Assert.DoesNotContain("stop", fixture.Driver.Operations);
        Assert.DoesNotContain("query-state", fixture.Driver.Operations);
        Assert.Empty(fixture.RunLock.StaleAcquired);
        Assert.Empty(fixture.RunLock.ClearedRunIds);
        AuditRecord record = Assert.Single(fixture.Audit.Records, item => item.Action == RecoveryActions.ActiveSkip);
        Assert.Contains("run-legacy", record.Output, StringComparison.Ordinal);
        Assert.Contains("left untouched", fixture.Output.ToString(), StringComparison.Ordinal);
    }

    // Test kind: collaboration guardrail; active and stale runs in one registry keep the active
    // run untouched while clearing only the stale one.
    [Fact]
    public void RecoverClearsOnlyTheStaleRunInAnActiveAndStaleMix()
    {
        // Arrange
        (VmRunnerServiceTests.ServiceFixture? fixture, VmRunnerService? service) = Recovering(VmPowerState.Running);
        var active = new RunCandidate("run-active", Legacy: false, Active: true);
        fixture.RunLock.Candidates.Add(active);

        // Act
        var exit = service.Recover(fixture.Root);

        // Assert
        Assert.Equal(0, exit);
        Assert.Equal(["run-old"], fixture.RunLock.ClearedRunIds);
        Assert.Equal("run-old", Assert.Single(fixture.RunLock.StaleAcquired).RunId);
        Assert.Contains(active, fixture.RunLock.Candidates);
        Assert.Single(fixture.Audit.Records, item => item.Action == RecoveryActions.ActiveSkip);
        Assert.Single(fixture.Audit.Records, item => item.Action == RecoveryActions.AgentVerify);
        Assert.Contains("run-active", fixture.Output.ToString(), StringComparison.Ordinal);
        Assert.Contains("run-old", fixture.Output.ToString(), StringComparison.Ordinal);
    }

    // Test kind: collaboration test; a candidate that becomes active before acquisition is skipped.
    [Fact]
    public void RecoverSkipsACandidateThatBecameActiveBeforeAcquisition()
    {
        // Arrange
        (VmRunnerServiceTests.ServiceFixture? fixture, VmRunnerService? service) = Recovering(VmPowerState.Running);
        fixture.RunLock.UnacquirableRunIds.Add("run-old");

        // Act
        var exit = service.Recover(fixture.Root);

        // Assert
        Assert.Equal(0, exit);
        Assert.Empty(fixture.RunLock.ClearedRunIds);
        Assert.Empty(fixture.Driver.Executes);
        Assert.Single(fixture.Audit.Records, item => item.Action == RecoveryActions.ActiveSkip);
        Assert.Contains("left untouched", fixture.Output.ToString(), StringComparison.Ordinal);
    }

    // Test kind: collaboration test; a verified-absent agent clears the record, removes only this
    // run's guest state with the idempotent retry classification, and records evidence.
    [Fact]
    public void RecoverClearsTheRecordWhenTheGuestProvesNoAgentAndRemovesOnlyItsOwnGuestState()
    {
        // Arrange
        (VmRunnerServiceTests.ServiceFixture? fixture, VmRunnerService? service) = Recovering(VmPowerState.Running);

        // Act
        var exit = service.Recover(fixture.Root);

        // Assert
        Assert.Equal(0, exit);
        Assert.Equal(["run-old"], fixture.RunLock.ClearedRunIds);
        Assert.Equal(1, fixture.RunLock.Released);
        ExecCommand verify = Assert.Single(fixture.Driver.Executes, command => command.AuditAction == RecoveryActions.AgentVerify);
        Assert.True(verify.AsRoot);
        Assert.True(verify.ReadOnlyProbe);
        Assert.Contains(AgentScripts.RunPidPath("run-old"), verify.Arguments[2], StringComparison.Ordinal);
        ExecCommand cleanup = Assert.Single(fixture.Driver.Executes, command => command.AuditAction == RecoveryActions.RunCleanup);
        Assert.True(cleanup.AsRoot);
        Assert.True(cleanup.RetryTransient);
        Assert.Contains("/tmp/oc-fleet-ui/run-old", cleanup.Arguments[2], StringComparison.Ordinal);
        Assert.Contains("/var/run/oc-fleet-ui-isolation/run-old", cleanup.Arguments[2], StringComparison.Ordinal);
        Assert.Contains("/tmp/oc-fleet-ui-tmp-run-old", cleanup.Arguments[2], StringComparison.Ordinal);
        Assert.DoesNotContain("*", cleanup.Arguments[2], StringComparison.Ordinal);
        AuditRecord record = Assert.Single(fixture.Audit.Records, item => item.Phase == "recovery" && item.Action == RecoveryActions.AgentVerify);
        Assert.Equal("run-001", record.RunId);
        Assert.Contains("verified", record.Output, StringComparison.Ordinal);
        Assert.Contains("run-old", record.Output, StringComparison.Ordinal);
        Assert.Contains("cleared", fixture.Output.ToString(), StringComparison.Ordinal);
    }

    // Test kind: collaboration guardrail; a stale run started with a custom guest root keeps that
    // root in its ownership record, and recovery removes that root's workspace before clearing it.
    [Fact]
    public void RecoverRemovesOnlyTheRecordedCustomGuestRootForAStaleRun()
    {
        // Arrange
        const string customRoot = "/var/tmp/oc-fleet-ui-custom";
        const string runId = "run-custom-root";
        using var locks = new TestWorkspace();
        using var workspace = new TestWorkspace();
        var gate = new FileRunLock(locks.Root);
        var producer = new VmRunnerServiceTests.ServiceFixture { Root = "/checkout-a", Lock = gate };
        producer.RunIds.Value = runId;
        producer.Driver.State = VmPowerState.Running;
        Func<ExecCommand, ProcessResult> defaults = producer.Driver.ExecuteHandler;
        producer.Driver.ExecuteHandler = command => command.AuditAction == RecoveryActions.AgentStop
            ? new ProcessResult(5, [], [])
            : defaults(command);
        var producerExit = producer.Build().Run(
            producer.Request(skipSetup: true, guestRoot: customRoot) with { Workspace = workspace.Root });
        var observer = new VmRunnerServiceTests.ServiceFixture { Root = "/checkout-b", Lock = gate };
        observer.Driver.State = VmPowerState.Running;
        VmRunnerService service = observer.Build();

        // Act
        var recoverExit = service.Recover(observer.Root);

        // Assert
        Assert.Equal(1, producerExit);
        Assert.Equal(0, recoverExit);
        Assert.Empty(gate.Inspect(SelectedId));
        ExecCommand cleanup = Assert.Single(observer.Driver.Executes, command => command.AuditAction == RecoveryActions.RunCleanup);
        Assert.True(cleanup.RetryTransient);
        Assert.Contains($"{customRoot}/{runId}", cleanup.Arguments[2], StringComparison.Ordinal);
        Assert.DoesNotContain($"/tmp/oc-fleet-ui/{runId}", cleanup.Arguments[2], StringComparison.Ordinal);
        Assert.Contains(AgentScripts.ChannelDirectory(runId), cleanup.Arguments[2], StringComparison.Ordinal);
        Assert.Contains(AgentScripts.TempPath(runId), cleanup.Arguments[2], StringComparison.Ordinal);
        Assert.Contains(AgentScripts.LogPath(runId), cleanup.Arguments[2], StringComparison.Ordinal);
    }

    // Test kind: collaboration test; a live agent owned by the stale run is stopped through the
    // idempotent stop command and only then is the record cleared.
    [Fact]
    public void RecoverStopsAStaleRunsLiveAgentBeforeClearingTheRecord()
    {
        // Arrange
        (VmRunnerServiceTests.ServiceFixture? fixture, VmRunnerService? service) = Recovering(
            VmPowerState.Running,
            verify: _ => new ProcessResult(1, [], Encoding.UTF8.GetBytes("agent 7 is still running")));

        // Act
        var exit = service.Recover(fixture.Root);

        // Assert
        Assert.Equal(0, exit);
        Assert.Equal(["run-old"], fixture.RunLock.ClearedRunIds);
        Assert.Equal(
            [RecoveryActions.AgentVerify, RecoveryActions.AgentStop, RecoveryActions.RunCleanup],
            fixture.Driver.Executes.Select(command => command.AuditAction));
        ExecCommand stop = Assert.Single(fixture.Driver.Executes, command => command.AuditAction == RecoveryActions.AgentStop);
        Assert.True(stop.AsRoot);
        Assert.True(stop.RetryTransient);
        Assert.Contains(AgentScripts.RunPidPath("run-old"), stop.Arguments[2], StringComparison.Ordinal);
        AuditRecord record = Assert.Single(fixture.Audit.Records, item => item.Phase == "recovery" && item.Action == RecoveryActions.AgentVerify);
        Assert.Contains("was stopped", record.Output, StringComparison.Ordinal);
    }

    // Test kind: collaboration guardrail; a verify that times out or exits with anything other
    // than a clean zero or a non-timeout one keeps the record and sends no stop or cleanup.
    [Theory]
    [InlineData(255, false)]
    [InlineData(255, true)]
    [InlineData(1, true)]
    [InlineData(0, true)]
    [InlineData(2, false)]
    public void RecoverKeepsTheRecordWithoutStoppingWhenVerifyTimesOutOrFailsUnexpectedly(int exitCode, bool timedOut)
    {
        // Arrange
        (VmRunnerServiceTests.ServiceFixture? fixture, VmRunnerService? service) = Recovering(
            VmPowerState.Running,
            verify: _ => new ProcessResult(exitCode, [], [], timedOut));

        // Act
        var exit = service.Recover(fixture.Root);

        // Assert
        Assert.Equal(1, exit);
        Assert.Empty(fixture.RunLock.ClearedRunIds);
        Assert.True(fixture.RunLock.HasRecord("run-old"));
        Assert.DoesNotContain(fixture.Driver.Executes, command => command.AuditAction == RecoveryActions.AgentStop);
        Assert.DoesNotContain(fixture.Driver.Executes, command => command.AuditAction == RecoveryActions.RunCleanup);
        Assert.Single(fixture.Driver.Executes, command => command.AuditAction == RecoveryActions.AgentVerify);
        Assert.Contains("could not be verified", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.Contains("ownership record is kept", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.Equal(1, fixture.RunLock.Released);
    }

    // Test kind: collaboration guardrail; a stale run whose live agent cannot be stopped keeps
    // its record and its guest state is not removed.
    [Fact]
    public void RecoverKeepsTheRecordWhenTheStaleAgentCannotBeStopped()
    {
        // Arrange
        (VmRunnerServiceTests.ServiceFixture? fixture, VmRunnerService? service) = Recovering(
            VmPowerState.Running,
            verify: _ => new ProcessResult(1, [], Encoding.UTF8.GetBytes("agent 7 is still running")),
            stop: _ => new ProcessResult(7, [], []));

        // Act
        var exit = service.Recover(fixture.Root);

        // Assert
        Assert.Equal(1, exit);
        Assert.Empty(fixture.RunLock.ClearedRunIds);
        Assert.DoesNotContain(fixture.Driver.Executes, command => command.AuditAction == RecoveryActions.RunCleanup);
        Assert.Contains("could not be stopped (exit 7)", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.Contains("ownership record is kept", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.Equal(1, fixture.RunLock.Released);
    }

    // Test kind: collaboration guardrail; a failed guest cleanup keeps the record.
    [Fact]
    public void RecoverKeepsTheRecordWhenTheStaleGuestStateCannotBeRemoved()
    {
        // Arrange
        (VmRunnerServiceTests.ServiceFixture? fixture, VmRunnerService? service) = Recovering(
            VmPowerState.Running,
            cleanup: _ => new ProcessResult(5, [], []));

        // Act
        var exit = service.Recover(fixture.Root);

        // Assert
        Assert.Equal(1, exit);
        Assert.Empty(fixture.RunLock.ClearedRunIds);
        Assert.Contains("cannot remove the guest state for run run-old (exit 5)", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.Contains("ownership record is kept", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.Equal(1, fixture.RunLock.Released);
    }

    // Test kind: collaboration guardrail; cleanup failure after stopping the agent also keeps the record.
    [Fact]
    public void RecoverKeepsTheRecordWhenCleanupFailsAfterStoppingTheStaleAgent()
    {
        // Arrange
        (VmRunnerServiceTests.ServiceFixture? fixture, VmRunnerService? service) = Recovering(
            VmPowerState.Running,
            verify: _ => new ProcessResult(1, [], Encoding.UTF8.GetBytes("agent 7 is still running")),
            cleanup: _ => new ProcessResult(5, [], []));

        // Act
        var exit = service.Recover(fixture.Root);

        // Assert
        Assert.Equal(1, exit);
        Assert.Empty(fixture.RunLock.ClearedRunIds);
        Assert.Single(fixture.Driver.Executes, command => command.AuditAction == RecoveryActions.AgentStop);
        Assert.Contains("cannot remove the guest state", fixture.Error.ToString(), StringComparison.Ordinal);
    }

    // Test kind: collaboration test; a powered-off guest keeps its record cleanup-pending until a
    // later running recovery can remove the exact guest paths.
    [Fact]
    public void RecoverKeepsTheStoppedRecordCleanupPendingAndExitsZero()
    {
        // Arrange
        (VmRunnerServiceTests.ServiceFixture? fixture, VmRunnerService? service) = Recovering(VmPowerState.Stopped);

        // Act
        var exit = service.Recover(fixture.Root);

        // Assert
        Assert.Equal(0, exit);
        Assert.Empty(fixture.RunLock.ClearedRunIds);
        Assert.True(fixture.RunLock.HasRecord("run-old"));
        Assert.False(fixture.RunLock.HasActiveRun("run-old"));
        Assert.Equal(1, fixture.RunLock.Released);
        Assert.Empty(fixture.Driver.Executes);
        AuditRecord record = Assert.Single(fixture.Audit.Records, item => item.Action == RecoveryActions.AgentVerify);
        Assert.Contains("stopped", record.Output, StringComparison.Ordinal);
        Assert.Contains("cleanup-pending", record.Output, StringComparison.Ordinal);
        Assert.Contains("cleanup-pending", fixture.Output.ToString(), StringComparison.Ordinal);
    }

    // Test kind: collaboration guardrail; a suspended guest resumes with its agent, so it is unverifiable.
    [Theory]
    [InlineData("Suspended")]
    [InlineData("Paused")]
    [InlineData("Unknown")]
    public void RecoverKeepsTheRecordWhenTheVmCannotBeProbed(string stateName)
    {
        // Arrange
        (VmRunnerServiceTests.ServiceFixture? fixture, VmRunnerService? service) = Recovering(Enum.Parse<VmPowerState>(stateName));

        // Act
        var exit = service.Recover(fixture.Root);

        // Assert
        Assert.Equal(1, exit);
        Assert.Empty(fixture.RunLock.ClearedRunIds);
        Assert.Empty(fixture.Driver.Executes);
        Assert.Contains("cannot be verified", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.Contains("ownership record is kept", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.Equal(1, fixture.RunLock.Released);
    }

    // Test kind: collaboration guardrail; an unusable recorded run id is never probed or cleared.
    [Theory]
    [InlineData("")]
    [InlineData("../escape")]
    [InlineData("has space")]
    public void RecoverKeepsTheRecordWhenTheRecordedRunIdIsUnusable(string reason)
    {
        // Arrange
        (VmRunnerServiceTests.ServiceFixture? fixture, VmRunnerService? service) = Recovering(VmPowerState.Running, reason);

        // Act
        var exit = service.Recover(fixture.Root);

        // Assert
        Assert.Equal(1, exit);
        Assert.Empty(fixture.RunLock.ClearedRunIds);
        Assert.Empty(fixture.RunLock.StaleAcquired);
        Assert.Empty(fixture.Driver.Executes);
        Assert.Contains("valid run identity", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.Contains("kept", fixture.Error.ToString(), StringComparison.Ordinal);
    }

    // Test kind: true external-boundary guardrail; Recover ignores an empty run-id record and
    // clears only the valid stale record while leaving the malformed file untouched.
    [Fact]
    public void RecoverIgnoresAnEmptyRunIdRecordAndClearsOnlyTheValidStaleRecord()
    {
        // Arrange
        using var locks = new TestWorkspace();
        var vmDirectory = locks.PathFor($"vm-{SelectedId}");
        Directory.CreateDirectory(vmDirectory);
        var emptyRecord = Path.Combine(vmDirectory, "run-.lock");
        File.WriteAllText(emptyRecord, "guest_root=/var/tmp/custom\n");
        var staleRecord = Path.Combine(vmDirectory, "run-run-stale.lock");
        File.WriteAllText(staleRecord, "guest_root=/var/tmp/custom\n");
        var gate = new FileRunLock(locks.Root);
        var fixture = new VmRunnerServiceTests.ServiceFixture { Lock = gate };
        fixture.Driver.State = VmPowerState.Running;
        VmRunnerService service = fixture.Build();

        // Act
        var exit = service.Recover(fixture.Root);

        // Assert
        Assert.Equal(0, exit);
        Assert.False(File.Exists(staleRecord));
        Assert.True(File.Exists(emptyRecord));
        Assert.Empty(gate.Inspect(SelectedId));
        Assert.Empty(fixture.Error.ToString());
        ExecCommand cleanup = Assert.Single(fixture.Driver.Executes, command => command.AuditAction == RecoveryActions.RunCleanup);
        Assert.Contains("/var/tmp/custom/run-stale", cleanup.Arguments[2], StringComparison.Ordinal);
        Assert.Contains("run-stale", fixture.Output.ToString(), StringComparison.Ordinal);
    }

    // Test kind: true external-boundary read-only guardrail; Check ignores an empty run-id record
    // and verifies only the valid stale record without mutating either file.
    [Fact]
    public void CheckIgnoresAnEmptyRunIdRecordAndVerifiesOnlyTheValidStaleRecord()
    {
        // Arrange
        using var locks = new TestWorkspace();
        var vmDirectory = locks.PathFor($"vm-{SelectedId}");
        Directory.CreateDirectory(vmDirectory);
        var emptyRecord = Path.Combine(vmDirectory, "run-.lock");
        File.WriteAllText(emptyRecord, "guest_root=/var/tmp/custom\n");
        var staleRecord = Path.Combine(vmDirectory, "run-run-stale.lock");
        File.WriteAllText(staleRecord, "guest_root=/var/tmp/custom\n");
        var fixture = new VmRunnerServiceTests.ServiceFixture { Lock = new FileRunLock(locks.Root) };
        fixture.Driver.State = VmPowerState.Running;
        VmRunnerService service = fixture.Build();

        // Act
        var exit = service.Check(fixture.Root);

        // Assert
        Assert.Equal(0, exit);
        Assert.True(File.Exists(emptyRecord));
        Assert.True(File.Exists(staleRecord));
        Assert.DoesNotContain("unusable run identity", fixture.Output.ToString(), StringComparison.Ordinal);
        ExecCommand verify = Assert.Single(fixture.Driver.Executes, command => command.AuditAction == RecoveryActions.AgentVerify);
        Assert.Contains(AgentScripts.RunPidPath("run-stale"), verify.Arguments[2], StringComparison.Ordinal);
        Assert.Contains("stale run run-stale has no live agent", fixture.Output.ToString(), StringComparison.Ordinal);
    }

    // Test kind: collaboration guardrail; empty, truncated, relative, root, parent, replacement,
    // or malformed guest roots keep the record and send no guest command.
    [Theory]
    [InlineData("")]
    [InlineData("guest_root=/var/tmp/custom")]
    [InlineData("guest_root=relative/root\n")]
    [InlineData("guest_root=/\n")]
    [InlineData("guest_root=/var/tmp/../custom\n")]
    [InlineData("guest_root=/var/tmp/\uFFFD\n")]
    [InlineData("not-a-record")]
    public void RecoverKeepsTheRecordWithoutGuestCommandsWhenItsGuestRootCannotBeRead(string content)
    {
        // Arrange
        using var locks = new TestWorkspace();
        var vmDirectory = locks.PathFor($"vm-{SelectedId}");
        Directory.CreateDirectory(vmDirectory);
        var record = Path.Combine(vmDirectory, "run-run-stale.lock");
        File.WriteAllText(record, content);
        var fixture = new VmRunnerServiceTests.ServiceFixture { Lock = new FileRunLock(locks.Root) };
        fixture.Driver.State = VmPowerState.Running;
        VmRunnerService service = fixture.Build();

        // Act
        var exit = service.Recover(fixture.Root);

        // Assert
        Assert.Equal(1, exit);
        Assert.Empty(fixture.Driver.Executes);
        Assert.True(File.Exists(record));
        Assert.Contains("guest root", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.Contains("run-stale", fixture.Error.ToString(), StringComparison.Ordinal);
    }

    // Test kind: collaboration test; a legacy unsafe marker is verified and cleared with legacy paths.
    [Fact]
    public void RecoverVerifiesAndClearsALegacyUnsafeMarker()
    {
        // Arrange
        (VmRunnerServiceTests.ServiceFixture? fixture, VmRunnerService? service) = Recovering(VmPowerState.Running, "run-old", legacy: true);

        // Act
        var exit = service.Recover(fixture.Root);

        // Assert
        Assert.Equal(0, exit);
        Assert.Equal(["run-old"], fixture.RunLock.ClearedRunIds);
        RunCandidate acquired = Assert.Single(fixture.RunLock.StaleAcquired);
        Assert.True(acquired.Legacy);
        ExecCommand verify = Assert.Single(fixture.Driver.Executes, command => command.AuditAction == RecoveryActions.AgentVerify);
        Assert.Contains(AgentScripts.PidPath("/var/run/oc-fleet-ui-isolation", "run-old"), verify.Arguments[2], StringComparison.Ordinal);
        ExecCommand cleanup = Assert.Single(fixture.Driver.Executes, command => command.AuditAction == RecoveryActions.RunCleanup);
        Assert.Contains("/tmp/oc-fleet-ui/run-old", cleanup.Arguments[2], StringComparison.Ordinal);
    }

    // Test kind: collaboration guardrail; a legacy marker uses the default guest root without
    // reading any record content, even when a stale guest-root entry is present for that run id.
    [Fact]
    public void RecoverUsesTheDefaultGuestRootForALegacyMarkerWithoutReadingItsRecord()
    {
        // Arrange
        (VmRunnerServiceTests.ServiceFixture? fixture, VmRunnerService? service) = Recovering(VmPowerState.Running, "run-old", legacy: true);
        fixture.RunLock.GuestRoots["run-old"] = "relative/root";

        // Act
        var exit = service.Recover(fixture.Root);

        // Assert
        Assert.Equal(0, exit);
        Assert.Equal(["run-old"], fixture.RunLock.ClearedRunIds);
        ExecCommand cleanup = Assert.Single(fixture.Driver.Executes, command => command.AuditAction == RecoveryActions.RunCleanup);
        Assert.Contains("/tmp/oc-fleet-ui/run-old", cleanup.Arguments[2], StringComparison.Ordinal);
        Assert.DoesNotContain("relative/root", cleanup.Arguments[2], StringComparison.Ordinal);
    }

    // Test kind: collaboration guardrail with a crash double; a driver failure mid-probe keeps the record.
    [Fact]
    public void RecoverKeepsTheRecordWhenTheDriverCrashesMidProbe()
    {
        // Arrange
        (VmRunnerServiceTests.ServiceFixture? fixture, VmRunnerService? service) = Recovering(
            VmPowerState.Running,
            verify: _ => throw new DriverUnavailableException("guest channel lost"));

        // Act
        DriverUnavailableException error = Assert.Throws<DriverUnavailableException>(() => service.Recover(fixture.Root));

        // Assert
        Assert.Contains("guest channel lost", error.Message, StringComparison.Ordinal);
        Assert.Empty(fixture.RunLock.ClearedRunIds);
        Assert.Equal("run-old", Assert.Single(fixture.RunLock.StaleAcquired).RunId);
        Assert.Equal(1, fixture.RunLock.Released);
    }

    // Test kind: collaboration guardrail with a crash double; an unreadable power state keeps the record.
    [Fact]
    public void RecoverKeepsTheRecordWhenThePowerStateCannotBeRead()
    {
        // Arrange
        (VmRunnerServiceTests.ServiceFixture? fixture, VmRunnerService? service) = Recovering(VmPowerState.Running);
        fixture.Driver.QueryStateError = new DriverUnavailableException("state unreadable");

        // Act
        Assert.Throws<DriverUnavailableException>(() => service.Recover(fixture.Root));

        // Assert
        Assert.Empty(fixture.RunLock.ClearedRunIds);
        Assert.Equal(1, fixture.RunLock.Released);
    }

    // Test kind: collaboration guardrail; a registry read failure fails closed before any driver call.
    [Fact]
    public void RecoverFailsClosedWhenTheRegistryCannotBeInspected()
    {
        // Arrange
        var fixture = new VmRunnerServiceTests.ServiceFixture();
        fixture.RunLock.FailInspect = true;
        VmRunnerService service = fixture.Build();

        // Act
        RunLockUnavailableException error = Assert.Throws<RunLockUnavailableException>(() => service.Recover(fixture.Root));

        // Assert
        Assert.Equal("run_lock_unavailable", error.Code);
        Assert.Empty(fixture.Driver.Operations);
    }

    // Test kind: collaboration guardrail; a failure to acquire the stale record stops recovery.
    [Fact]
    public void RecoverFailsClosedWhenTheStaleRecordCannotBeAcquired()
    {
        // Arrange
        (VmRunnerServiceTests.ServiceFixture? fixture, VmRunnerService? service) = Recovering(VmPowerState.Running);
        fixture.RunLock.FailAcquireStale = true;

        // Act
        RunLockUnavailableException error = Assert.Throws<RunLockUnavailableException>(() => service.Recover(fixture.Root));

        // Assert
        Assert.Equal("run_lock_unavailable", error.Code);
        Assert.Empty(fixture.RunLock.ClearedRunIds);
        Assert.Empty(fixture.Driver.Executes);
    }

    // Test kind: collaboration guardrail; a failed audit write stops the clear.
    [Fact]
    public void RecoverKeepsTheRecordWhenTheEvidenceCannotBeWritten()
    {
        // Arrange
        (VmRunnerServiceTests.ServiceFixture? fixture, VmRunnerService? service) = Recovering(VmPowerState.Stopped);
        fixture.Audit.AppendError = new AuditFailedException("audit unavailable");
        fixture.Audit.FailAfter = 4;

        // Act
        Assert.Throws<AuditFailedException>(() => service.Recover(fixture.Root));

        // Assert
        Assert.Empty(fixture.RunLock.ClearedRunIds);
        Assert.True(fixture.RunLock.HasRecord("run-old"));
        Assert.False(fixture.RunLock.HasActiveRun("run-old"));
        Assert.Equal(1, fixture.RunLock.Released);
    }

    // Test kind: collaboration test; a record that cannot be removed is reported and stays.
    [Fact]
    public void RecoverReportsARecordThatCannotBeCleared()
    {
        // Arrange
        (VmRunnerServiceTests.ServiceFixture? fixture, VmRunnerService? service) = Recovering(VmPowerState.Running);
        fixture.RunLock.FailClear = true;

        // Act
        RunLockUnavailableException error = Assert.Throws<RunLockUnavailableException>(() => service.Recover(fixture.Root));

        // Assert
        Assert.Contains("cannot clear", error.Message, StringComparison.Ordinal);
        Assert.Empty(fixture.RunLock.ClearedRunIds);
        Assert.True(fixture.RunLock.HasRecord("run-old"));
        Assert.False(fixture.RunLock.HasActiveRun("run-old"));
        Assert.Equal(1, fixture.RunLock.Released);
    }

    // Test kind: collaboration read-only test; Check reports an active run and leaves it untouched.
    [Fact]
    public void CheckReportsAnActiveRunWithoutTouchingItAndExitsZero()
    {
        // Arrange
        var fixture = new VmRunnerServiceTests.ServiceFixture();
        fixture.Driver.State = VmPowerState.Running;
        fixture.RunLock.Candidates.Add(new RunCandidate("run-active", Legacy: false, Active: true));
        VmRunnerService service = fixture.Build();

        // Act
        var exit = service.Check(fixture.Root);

        // Assert
        Assert.Equal(0, exit);
        Assert.Equal(["check", "verify-isolation"], fixture.Driver.Operations);
        Assert.Empty(fixture.Driver.Executes);
        Assert.Empty(fixture.RunLock.ClearedRunIds);
        Assert.Empty(fixture.RunLock.StaleAcquired);
        Assert.Contains("active run run-active", fixture.Output.ToString(), StringComparison.Ordinal);
        Assert.Contains("left untouched", fixture.Output.ToString(), StringComparison.Ordinal);
    }

    // Test kind: collaboration read-only guardrail; Check reports a legacy active run and leaves it
    // untouched.
    [Fact]
    public void CheckReportsALegacyActiveRunWithoutTouchingItAndExitsZero()
    {
        // Arrange
        var fixture = new VmRunnerServiceTests.ServiceFixture();
        fixture.Driver.State = VmPowerState.Running;
        fixture.RunLock.Candidates.Add(new RunCandidate("run-legacy", Legacy: true, Active: true));
        VmRunnerService service = fixture.Build();

        // Act
        var exit = service.Check(fixture.Root);

        // Assert
        Assert.Equal(0, exit);
        Assert.Equal(["check", "verify-isolation"], fixture.Driver.Operations);
        Assert.Empty(fixture.Driver.Executes);
        Assert.True(fixture.RunLock.HasRecord("run-legacy"));
        Assert.Contains("active run run-legacy", fixture.Output.ToString(), StringComparison.Ordinal);
        Assert.Contains("left untouched", fixture.Output.ToString(), StringComparison.Ordinal);
    }

    // Test kind: true external-boundary guardrail; Check reports an old runner's run as active
    // while that runner still holds the VM-global lock and leaves the marker untouched.
    [Fact]
    public void CheckReportsAnOldRunnerRunAsActiveWhileTheOldGlobalLockIsHeld()
    {
        // Arrange
        using var locks = new TestWorkspace();
        var gate = new FileRunLock(locks.Root);
        var marker = locks.PathFor($"vm-{SelectedId}.unsafe");
        File.WriteAllText(marker, "run-legacy");
        using var legacy = new FileStream(
            locks.PathFor($"vm-{SelectedId}.lock"),
            FileMode.OpenOrCreate,
            FileAccess.ReadWrite,
            FileShare.None);
        var fixture = new VmRunnerServiceTests.ServiceFixture { Lock = gate };
        fixture.Driver.State = VmPowerState.Running;
        VmRunnerService service = fixture.Build();

        // Act
        var exit = service.Check(fixture.Root);

        // Assert
        Assert.Equal(0, exit);
        Assert.Equal(["check", "verify-isolation"], fixture.Driver.Operations);
        Assert.Empty(fixture.Driver.Executes);
        Assert.Contains("active run run-legacy", fixture.Output.ToString(), StringComparison.Ordinal);
        Assert.True(File.Exists(marker));
        RunCandidate candidate = Assert.Single(gate.Inspect(SelectedId));
        Assert.Equal("run-legacy", candidate.RunId);
        Assert.True(candidate.Legacy);
        Assert.True(candidate.Active);
    }

    // Test kind: true external-boundary guardrail; Recover sends no stop or cleanup for an old
    // runner's run while that runner still holds the VM-global lock and exits zero.
    [Fact]
    public void RecoverLeavesAnOldRunnerRunUntouchedWhileTheOldGlobalLockIsHeld()
    {
        // Arrange
        using var locks = new TestWorkspace();
        var gate = new FileRunLock(locks.Root);
        var marker = locks.PathFor($"vm-{SelectedId}.unsafe");
        File.WriteAllText(marker, "run-legacy");
        using var legacy = new FileStream(
            locks.PathFor($"vm-{SelectedId}.lock"),
            FileMode.OpenOrCreate,
            FileAccess.ReadWrite,
            FileShare.None);
        var fixture = new VmRunnerServiceTests.ServiceFixture { Lock = gate };
        fixture.Driver.State = VmPowerState.Running;
        VmRunnerService service = fixture.Build();

        // Act
        var exit = service.Recover(fixture.Root);

        // Assert
        Assert.Equal(0, exit);
        Assert.Equal(["check", "verify-isolation"], fixture.Driver.Operations);
        Assert.Empty(fixture.Driver.Executes);
        Assert.True(File.Exists(marker));
        Assert.True(legacy.CanRead);
        RunCandidate candidate = Assert.Single(gate.Inspect(SelectedId));
        Assert.True(candidate.Legacy);
        Assert.True(candidate.Active);
        AuditRecord record = Assert.Single(fixture.Audit.Records, item => item.Action == RecoveryActions.ActiveSkip);
        Assert.Contains("run-legacy", record.Output, StringComparison.Ordinal);
        Assert.Contains("left untouched", fixture.Output.ToString(), StringComparison.Ordinal);
    }

    // Test kind: true external-boundary test; a leftover unheld old lock file leaves the legacy
    // marker stale, so running recovery verifies it, removes exact paths, and clears the marker.
    [Fact]
    public void RecoverClearsALegacyMarkerWhenTheOldGlobalLockIsOnlyLeftover()
    {
        // Arrange
        using var locks = new TestWorkspace();
        var gate = new FileRunLock(locks.Root);
        var marker = locks.PathFor($"vm-{SelectedId}.unsafe");
        File.WriteAllText(marker, "run-legacy");
        var oldLock = locks.PathFor($"vm-{SelectedId}.lock");
        File.WriteAllText(oldLock, "old");
        var fixture = new VmRunnerServiceTests.ServiceFixture { Lock = gate };
        fixture.Driver.State = VmPowerState.Running;
        VmRunnerService service = fixture.Build();

        // Act
        var exit = service.Recover(fixture.Root);

        // Assert
        Assert.Equal(0, exit);
        Assert.False(File.Exists(marker));
        Assert.True(File.Exists(oldLock));
        ExecCommand verify = Assert.Single(fixture.Driver.Executes, command => command.AuditAction == RecoveryActions.AgentVerify);
        Assert.Contains(
            AgentScripts.PidPath(AgentScripts.ChannelRoot, "run-legacy"),
            verify.Arguments[2],
            StringComparison.Ordinal);
        ExecCommand cleanup = Assert.Single(fixture.Driver.Executes, command => command.AuditAction == RecoveryActions.RunCleanup);
        Assert.Contains("/tmp/oc-fleet-ui/run-legacy", cleanup.Arguments[2], StringComparison.Ordinal);
        Assert.DoesNotContain("*", cleanup.Arguments[2], StringComparison.Ordinal);
    }

    // Test kind: collaboration read-only test; Check verifies a stale run without mutating it.
    [Fact]
    public void CheckReportsAStaleRunWithNoLiveAgentAndExitsZero()
    {
        // Arrange
        var fixture = new VmRunnerServiceTests.ServiceFixture();
        fixture.Driver.State = VmPowerState.Running;
        fixture.RunLock.Candidates.Add(new RunCandidate("run-stale", Legacy: false, Active: false));
        VmRunnerService service = fixture.Build();

        // Act
        var exit = service.Check(fixture.Root);

        // Assert
        Assert.Equal(0, exit);
        ExecCommand verify = Assert.Single(fixture.Driver.Executes, command => command.AuditAction == RecoveryActions.AgentVerify);
        Assert.True(verify.AsRoot);
        Assert.True(verify.ReadOnlyProbe);
        Assert.Contains(AgentScripts.RunPidPath("run-stale"), verify.Arguments[2], StringComparison.Ordinal);
        Assert.Empty(fixture.RunLock.ClearedRunIds);
        Assert.Empty(fixture.RunLock.StaleAcquired);
        Assert.DoesNotContain("stop", fixture.Driver.Operations);
        Assert.Contains("has no live agent", fixture.Output.ToString(), StringComparison.Ordinal);
    }

    // Test kind: collaboration read-only test; Check reports a stale run whose agent may be alive.
    [Fact]
    public void CheckReportsAStaleRunWhoseAgentMayBeAliveAndExitsZero()
    {
        // Arrange
        var fixture = new VmRunnerServiceTests.ServiceFixture();
        fixture.Driver.State = VmPowerState.Running;
        fixture.RunLock.Candidates.Add(new RunCandidate("run-stale", Legacy: false, Active: false));
        fixture.Driver.ExecuteHandler = command =>
            command.AuditAction == RecoveryActions.AgentVerify
                ? new ProcessResult(1, [], Encoding.UTF8.GetBytes("agent 7 is still running"))
                : new ProcessResult(0, [], []);
        VmRunnerService service = fixture.Build();

        // Act
        var exit = service.Check(fixture.Root);

        // Assert
        Assert.Equal(0, exit);
        Assert.Empty(fixture.RunLock.ClearedRunIds);
        Assert.Empty(fixture.RunLock.StaleAcquired);
        Assert.Contains("may still have a live agent", fixture.Output.ToString(), StringComparison.Ordinal);
    }

    // Test kind: collaboration read-only test; Check reports a stale run that cannot be verified while stopped.
    [Fact]
    public void CheckReportsAStaleRunThatCannotBeVerifiedWhileTheVmIsStopped()
    {
        // Arrange
        var fixture = new VmRunnerServiceTests.ServiceFixture();
        fixture.Driver.State = VmPowerState.Stopped;
        fixture.RunLock.Candidates.Add(new RunCandidate("run-stale", Legacy: false, Active: false));
        VmRunnerService service = fixture.Build();

        // Act
        var exit = service.Check(fixture.Root);

        // Assert
        Assert.Equal(0, exit);
        Assert.Empty(fixture.Driver.Executes);
        Assert.Contains("cannot be verified while the VM power state is Stopped", fixture.Output.ToString(), StringComparison.Ordinal);
    }

    // Test kind: collaboration read-only test; Check reports an unusable stale identity without probing.
    [Fact]
    public void CheckReportsAnUnusableStaleRunIdentityWithoutProbing()
    {
        // Arrange
        var fixture = new VmRunnerServiceTests.ServiceFixture();
        fixture.Driver.State = VmPowerState.Running;
        fixture.RunLock.Candidates.Add(new RunCandidate("bad id", Legacy: true, Active: false));
        VmRunnerService service = fixture.Build();

        // Act
        var exit = service.Check(fixture.Root);

        // Assert
        Assert.Equal(0, exit);
        Assert.Empty(fixture.Driver.Executes);
        Assert.DoesNotContain("query-state", fixture.Driver.Operations);
        Assert.Contains("unusable run identity", fixture.Output.ToString(), StringComparison.Ordinal);
    }

    // Test kind: contract test for the bounded transient retry of idempotent guest run-state commands.
    [Theory]
    [InlineData(RecoveryActions.AgentStop)]
    [InlineData(RecoveryActions.RunCleanup)]
    public void IdempotentGuestRunStateCommandsRetryTransientHypervisorFailures(string action)
    {
        // Arrange
        var results = new Queue<ProcessResult>([
            new(255, [], Encoding.UTF8.GetBytes(Transient)),
            new(0, [], []),
        ]);
        var process = new FakeProcessPort
        {
            RunHandler = request => request.AuditAction == "isolation"
                ? new ProcessResult(0, Encoding.UTF8.GetBytes(ProcessParallelsTests.ValidIsolationJson("selected-vm")), [])
                : results.Dequeue(),
        };
        var delays = new List<TimeSpan>();
        var policy = new VmPolicy("parallels", "selected-vm", SelectedId, ["selected-vm", "a", "b"]);
        var driver = new ParallelsDriver(policy, process, "prlctl", null, "/repo", false, delays.Add);
        driver.VerifyIsolation();
        process.Requests.Clear();

        // Act
        ProcessResult result = driver.ExecuteAsRoot(new ExecCommand(
            ["sh", "-c", "true"],
            "/",
            AsRoot: true,
            AuditAction: action,
            RetryTransient: true));

        // Assert
        Assert.True(result.Succeeded);
        Assert.Equal(2, process.Requests.Count);
        Assert.Equal(process.Requests[0], process.Requests[1]);
        Assert.Single(delays);
    }

    // Test kind: contract test that the bounded retry stops after three attempts.
    [Theory]
    [InlineData(RecoveryActions.AgentStop)]
    [InlineData(RecoveryActions.RunCleanup)]
    public void IdempotentGuestRunStateCommandsStopRetryingAfterThreeAttempts(string action)
    {
        // Arrange
        var process = new FakeProcessPort
        {
            RunHandler = request => request.AuditAction == "isolation"
                ? new ProcessResult(0, Encoding.UTF8.GetBytes(ProcessParallelsTests.ValidIsolationJson("selected-vm")), [])
                : new ProcessResult(255, [], Encoding.UTF8.GetBytes(Transient)),
        };
        var delays = new List<TimeSpan>();
        var policy = new VmPolicy("parallels", "selected-vm", SelectedId, ["selected-vm", "a", "b"]);
        var driver = new ParallelsDriver(policy, process, "prlctl", null, "/repo", false, delays.Add);
        driver.VerifyIsolation();
        process.Requests.Clear();

        // Act
        ProcessResult result = driver.ExecuteAsRoot(new ExecCommand(
            ["sh", "-c", "true"],
            "/",
            AsRoot: true,
            AuditAction: action,
            RetryTransient: true));

        // Assert
        Assert.Equal(255, result.ExitCode);
        Assert.Equal(3, process.Requests.Count);
        Assert.Equal(2, delays.Count);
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
        Func<ExecCommand, ProcessResult> inner = fixture.Driver.ExecuteHandler;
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
        ExecCommand teardown = Assert.Single(fixture.Driver.Executes, command => command.AuditAction == RecoveryActions.AgentStop);
        Assert.True(teardown.RetryTransient);
        Assert.Contains("agent pid record is missing and the launch outcome is unknown", teardown.Arguments[2], StringComparison.Ordinal);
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
        (VmRunnerServiceTests.ServiceFixture? fixture, List<ExecCommand>? launches, Action<Func<ExecCommand, ProcessResult>>? launch, Action<Func<ExecCommand, ProcessResult>> _) = LaunchFixture();
        var attempts = 0;
        launch(_ => ++attempts == 1 ? Transient255(message) : new ProcessResult(0, [], []));
        using var workspace = new TestWorkspace();

        // Act
        var exit = RunSuite(fixture, workspace);

        // Assert
        Assert.Equal(0, exit);
        Assert.Equal(2, launches.Count);
        ExecCommand verify = Assert.Single(fixture.Driver.Executes, command => command.AuditAction == RecoveryActions.AgentVerify);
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
        (VmRunnerServiceTests.ServiceFixture? fixture, List<ExecCommand>? launches, Action<Func<ExecCommand, ProcessResult>>? launch, Action<Func<ExecCommand, ProcessResult>> _) = LaunchFixture();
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
        (VmRunnerServiceTests.ServiceFixture? fixture, List<ExecCommand>? launches, Action<Func<ExecCommand, ProcessResult>>? launch, Action<Func<ExecCommand, ProcessResult>>? verify) = LaunchFixture();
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
        (VmRunnerServiceTests.ServiceFixture? fixture, List<ExecCommand>? launches, Action<Func<ExecCommand, ProcessResult>>? launch, Action<Func<ExecCommand, ProcessResult>>? verify) = LaunchFixture();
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
        (VmRunnerServiceTests.ServiceFixture? fixture, List<ExecCommand>? launches, Action<Func<ExecCommand, ProcessResult>>? launch, Action<Func<ExecCommand, ProcessResult>> _) = LaunchFixture();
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
        (VmRunnerServiceTests.ServiceFixture? fixture, List<ExecCommand>? launches, Action<Func<ExecCommand, ProcessResult>>? launch, Action<Func<ExecCommand, ProcessResult>> _) = LaunchFixture();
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
        ExecCommand teardown = Assert.Single(fixture.Driver.Executes, command => command.AuditAction == RecoveryActions.AgentStop);
        Assert.True(teardown.RetryTransient);
        Assert.DoesNotContain("launch outcome is unknown", teardown.Arguments[2], StringComparison.Ordinal);
        Assert.Contains("an agent for run $marker is still running", teardown.Arguments[2], StringComparison.Ordinal);
    }

    // ---- CLI verb.

    // Test kind: collaboration test through the CLI dispatch; a stopped VM keeps the stale record
    // cleanup-pending and still exits zero.
    [Fact]
    public void CliRecoverKeepsTheStoppedRecordCleanupPendingAndExitsZero()
    {
        // Arrange
        using var fixture = new CliRecoverFixture();
        fixture.RunLock.Candidates.Add(new RunCandidate("run-old", Legacy: false, Active: false));
        fixture.Driver.State = VmPowerState.Stopped;

        // Act
        var exit = fixture.Run(["recover"]);

        // Assert
        Assert.Equal(0, exit);
        Assert.Empty(fixture.RunLock.ClearedRunIds);
        Assert.True(fixture.RunLock.HasRecord("run-old"));
        Assert.Contains("cleanup-pending", fixture.Output.ToString(), StringComparison.Ordinal);
    }

    // Test kind: collaboration guardrail through the CLI dispatch; an active run is untouched and
    // recover still exits zero.
    [Fact]
    public void CliRecoverLeavesAnActiveRunUntouchedAndExitsZero()
    {
        // Arrange
        using var fixture = new CliRecoverFixture();
        fixture.RunLock.Candidates.Add(new RunCandidate("run-active", Legacy: false, Active: true));
        fixture.Driver.State = VmPowerState.Running;

        // Act
        var exit = fixture.Run(["recover"]);

        // Assert
        Assert.Equal(0, exit);
        Assert.Empty(fixture.RunLock.ClearedRunIds);
        Assert.Empty(fixture.Driver.Executes);
        Assert.Contains("run-active", fixture.Output.ToString(), StringComparison.Ordinal);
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
        fixture.RunLock.Candidates.Add(new RunCandidate("run-old", Legacy: false, Active: false));
        fixture.Driver.State = VmPowerState.Suspended;

        // Act
        var exit = fixture.Run(["recover"]);

        // Assert
        Assert.Equal(1, exit);
        Assert.Empty(fixture.RunLock.ClearedRunIds);
    }

    // Test kind: collaboration test through the CLI dispatch; an invalid guest root is rejected
    // before any ownership record is created.
    [Theory]
    [InlineData("relative/root")]
    [InlineData("/")]
    [InlineData("/var/tmp/../escape")]
    [InlineData("/var/tmp/\uFFFD")]
    public void CliRunRejectsAnInvalidGuestRootBeforeCreatingARecord(string guestRoot)
    {
        // Arrange
        using var fixture = new CliRecoverFixture();
        fixture.Driver.State = VmPowerState.Running;

        // Act
        var exit = fixture.Run(["run", "--skip-setup", "--guest-root", guestRoot]);

        // Assert
        Assert.Equal(2, exit);
        Assert.Equal(0, fixture.RunLock.Acquired);
        Assert.False(fixture.RunLock.HasRecord("run-001"));
        Assert.Empty(fixture.Driver.Operations);
        Assert.Contains("guest root", fixture.Error.ToString(), StringComparison.Ordinal);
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

        public StringWriter Output { get; } = new();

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
                Output,
                Error);
            return application.Run(args, new Dictionary<string, string?>(), Workspace.Root);
        }

        public void Dispose() => Workspace.Dispose();
    }

    // A per-test fake process table: answers only the exact PID lookup and full listing that
    // Verify issues and fails closed on any other call, never falling through to the host ps.
    private static string FakePs(string lookup, string list) =>
        "ps() { case \"$*\" in "
        + $"\"-ww -p 4242 -o args=\") {lookup};; "
        + $"\"-ww -A -o args=\") {list};; "
        + "*) echo \"unexpected ps $*\" >&2; return 99;; esac; }; ";

    private static int RunShell(string script)
    {
        var info = new ProcessStartInfo("/bin/sh") { RedirectStandardOutput = true, RedirectStandardError = true };
        info.ArgumentList.Add("-c");
        info.ArgumentList.Add(script);
        using Process process = Process.Start(info)
            ?? throw new InvalidOperationException("the shell process did not start");
        process.StandardOutput.ReadToEnd();
        process.StandardError.ReadToEnd();
        process.WaitForExit();
        return process.ExitCode;
    }
}
