using System.Diagnostics;
using System.Text;

namespace OcFleet.VmRunner.Tests;

public sealed class VmRunnerServiceTests
{
    internal sealed class ServiceFixture
    {
        public FakeVmDriver Driver { get; } = new();
        public FakeAuditLog Audit { get; } = new();
        public FakeAuditLog RecoveryAudit { get; } = new();
        public FakeClock Clock { get; } = new();
        public FakeRunIdSource RunIds { get; } = new();
        public FakeWaiter Waiter { get; } = new();
        public StringWriter Output { get; } = new();
        public StringWriter Error { get; } = new();
        public List<VmPolicy> SeenPolicies { get; } = [];
        public Dictionary<string, string?> Executes { get; } = [];
        public FakeVmDriver DriverForService => Driver;

        public ServiceFixture()
        {
            Driver.ExecuteHandler = command =>
            {
                var key = string.Join(' ', command.Arguments);
                Executes[key] = key;
                if (command.Arguments.Count >= 2 && command.Arguments[0] == "id" && command.Arguments[1] == "-u")
                {
                    return new ProcessResult(0, Encoding.UTF8.GetBytes(command.AsRoot ? "0\n" : "501\n"), []);
                }

                if (key == "sh -c command -v node")
                {
                    return new ProcessResult(0, Encoding.UTF8.GetBytes("/usr/bin/node\n"), []);
                }

                if (key == "/usr/bin/node --version")
                {
                    return new ProcessResult(0, Encoding.UTF8.GetBytes("v26.15.1\n"), []);
                }

                if (command.AuditAction == "cleanup-hold-arm")
                {
                    return new ProcessResult(0, Encoding.UTF8.GetBytes("armed\n"), []);
                }

                if (command.AuditAction == "cleanup-hold-release")
                {
                    return new ProcessResult(0, Encoding.UTF8.GetBytes("released\n"), []);
                }

                if (IsInstalledPanelRun(command))
                {
                    return new ProcessResult(0, Encoding.UTF8.GetBytes("installed-panel: teardown=verified\n"), []);
                }

                return new ProcessResult(0, Encoding.UTF8.GetBytes("ok"), []);
            };
        }

        public string Root { get; init; } = "/main-root";

        private static bool IsInstalledPanelRun(ExecCommand command) =>
            command.Arguments.Count > 0
            && command.Arguments[0] == "dotnet"
            && command.Arguments.Contains("installed-panel")
            && command.Arguments.Contains("run");

        public IRunLock? Lock { get; init; }

        public FakeRunLock RunLock { get; } = new();

        public VmRunnerService Build(int readyAttempts = 5, int channelAttempts = 5, string installedPanelBuildStamp = "")
        {
            var policy = new VmPolicy("tart", "selected-vm", "ui-test-base", ["selected-vm", "a", "b"]);
            return new VmRunnerService(
                new PolicyGuard(new FakePolicyStore(PolicyResult.Success(policy))),
                (seen, _, runId, audit) =>
                {
                    SeenPolicies.Add(seen);
                    return new TestAuditedVmDriver(Driver, audit, runId, seen.Selected);
                },
                path => Path.GetFileName(path) == "recovery-audit.jsonl" ? RecoveryAudit : Audit,
                Lock ?? RunLock,
                RunIds,
                Waiter,
                Output,
                Error,
                readyAttempts,
                channelAttempts,
                installedPanelBuildStamp);
        }

        public VmRunnerService BuildWithDefaults()
        {
            var policy = new VmPolicy("tart", "selected-vm", "ui-test-base", ["selected-vm", "a", "b"]);
            return new VmRunnerService(
                new PolicyGuard(new FakePolicyStore(PolicyResult.Success(policy))),
                (seen, _, runId, audit) =>
                {
                    SeenPolicies.Add(seen);
                    return new TestAuditedVmDriver(Driver, audit, runId, seen.Selected);
                },
                path => Path.GetFileName(path) == "recovery-audit.jsonl" ? RecoveryAudit : Audit,
                Lock ?? RunLock,
                RunIds,
                Waiter,
                Output,
                Error);
        }

        public VmRunRequest Request(
            string suite = "e2e",
            string? artifacts = null,
            bool keep = false,
            bool updateBaselines = false,
            bool skipSetup = false,
            string guestRoot = "/tmp/guest") =>
            new(
                Root,
                Path.Combine(Path.GetTempPath(), "oc-fleet-run-ws-" + Guid.NewGuid().ToString("N")),
                suite,
                artifacts ?? Path.Combine(Path.GetTempPath(), "oc-fleet-run-art-" + Guid.NewGuid().ToString("N")),
                guestRoot,
                keep,
                updateBaselines,
                "review note enough",
                skipSetup);
    }

    // Test kind: collaboration test between runner orchestration and owned ports.
    [Fact]
    public void CheckValidatesPolicyAndDriverBeforeAnyVmRun()
    {
        // Arrange
        var fixture = new ServiceFixture();
        VmRunnerService service = fixture.Build();

        // Act
        var exit = service.Check(fixture.Root);

        // Assert
        Assert.Equal(0, exit);
        Assert.Equal(["check", "verify-isolation"], fixture.Driver.Operations);
        Assert.Empty(fixture.Driver.Executes);
        Assert.Contains("allowlisted VM is available", fixture.Output.ToString(), StringComparison.Ordinal);
        Assert.Equal(4, fixture.Audit.Records.Count);
    }

    // Test kind: collaboration read-only guardrail; Check runs the trusted-channel hold probe and
    // reports a held stale run as cleanup-pending without reporting agent state or changing it.
    [Fact]
    public void CheckReportsStaleRunWithCleanupHoldAsPendingWithoutAgentStatus()
    {
        // Arrange
        var fixture = new ServiceFixture();
        fixture.Driver.State = VmPowerState.Running;
        fixture.RunLock.Candidates.Add(new RunCandidate("run-held", Active: false));
        fixture.RunLock.GuestRoots["run-held"] = "/var/tmp/oc-fleet-ui";
        fixture.Driver.ExecuteHandler = command =>
            command.AuditAction == RecoveryActions.AgentVerify
                ? new ProcessResult(75, [], Encoding.UTF8.GetBytes("a guest cleanup hold is present for this run\n"))
                : new ProcessResult(0, [], []);
        VmRunnerService service = fixture.Build();

        // Act
        var exit = service.Check(fixture.Root);

        // Assert
        Assert.Equal(0, exit);
        Assert.Empty(fixture.RunLock.ClearedRunIds);
        Assert.Empty(fixture.RunLock.StaleAcquired);
        Assert.DoesNotContain(fixture.Driver.Executes, command => command.AuditAction == RecoveryActions.AgentStop);
        Assert.DoesNotContain(fixture.Driver.Executes, command => command.AuditAction == RecoveryActions.RunCleanup);
        ExecCommand verify = Assert.Single(fixture.Driver.Executes, command => command.AuditAction == RecoveryActions.AgentVerify);
        Assert.True(verify.AsRoot);
        Assert.True(verify.ReadOnlyProbe);
        Assert.Contains(AgentScripts.ChannelDirectory("run-held"), verify.Arguments[2], StringComparison.Ordinal);
        Assert.Contains("cleanup-pending", fixture.Output.ToString(), StringComparison.Ordinal);
        Assert.Contains("installed-panel cleanup hold marker", fixture.Output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("has no live agent", fixture.Output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("may still have a live agent", fixture.Output.ToString(), StringComparison.Ordinal);
    }

    // Test kind: collaboration read-only guardrail; a failed trusted-channel directory-entry
    // inspection is cleanup-pending and sends no stop or cleanup command.
    [Fact]
    public void CheckReportsUnavailableHoldDirectoryInspectionAsPendingWithoutGuestCommands()
    {
        // Arrange
        var fixture = new ServiceFixture();
        fixture.Driver.State = VmPowerState.Running;
        fixture.RunLock.Candidates.Add(new RunCandidate("run-held", Active: false));
        fixture.RunLock.GuestRoots["run-held"] = "/var/tmp/oc-fleet-ui";
        fixture.Driver.ExecuteHandler = command =>
            command.AuditAction == RecoveryActions.AgentVerify
                ? new ProcessResult(77, [], [])
                : new ProcessResult(0, [], []);
        VmRunnerService service = fixture.Build();

        // Act
        var exit = service.Check(fixture.Root);

        // Assert
        Assert.Equal(0, exit);
        Assert.Empty(fixture.RunLock.ClearedRunIds);
        Assert.Empty(fixture.RunLock.StaleAcquired);
        ExecCommand verify = Assert.Single(fixture.Driver.Executes);
        Assert.Equal(RecoveryActions.AgentVerify, verify.AuditAction);
        Assert.True(verify.AsRoot);
        Assert.True(verify.ReadOnlyProbe);
        Assert.Contains("cleanup-pending", fixture.Output.ToString(), StringComparison.Ordinal);
        Assert.Contains("could not be inspected", fixture.Output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("has no live agent", fixture.Output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("may still have a live agent", fixture.Output.ToString(), StringComparison.Ordinal);
    }

    // Test kind: collaboration guardrail that Check refuses stale guest probes without a receipt.
    [Fact]
    public void CheckRefusesStaleGuestProbeWithoutOwnershipReceipt()
    {
        // Arrange
        var fixture = new ServiceFixture();
        fixture.Driver.State = VmPowerState.Running;
        fixture.Driver.HasOwnedCloneValue = false;
        fixture.RunLock.Candidates.Add(new RunCandidate("run-stale", Active: false));
        fixture.RunLock.GuestRoots["run-stale"] = "/var/tmp/oc-fleet-ui";
        VmRunnerService service = fixture.Build();

        // Act
        DriverUnavailableException error = Assert.Throws<DriverUnavailableException>(() => service.Check(fixture.Root));

        // Assert
        Assert.Contains("no local ownership receipt", error.Message, StringComparison.Ordinal);
        Assert.Empty(fixture.Driver.Executes);
        Assert.Equal(["check", "verify-isolation", "query-state"], fixture.Driver.Operations);
    }

    // Test kind: collaboration test between exec command and audited driver.
    [Fact]
    public void ExecRunsAuditedGuestCommandAndForwardsStreams()
    {
        // Arrange
        var fixture = new ServiceFixture();
        fixture.Driver.ExecuteHandler = _ => new ProcessResult(3, Encoding.UTF8.GetBytes("out"), Encoding.UTF8.GetBytes("err"));
        VmRunnerService service = fixture.Build();

        // Act
        var exit = service.Exec(new VmExecRequest(fixture.Root, "/repo", "/work", ["echo", "hi"], true));

        // Assert
        Assert.Equal(3, exit);
        Assert.Equal("out", fixture.Output.ToString());
        Assert.Equal("err", fixture.Error.ToString());
        Assert.Contains("check", fixture.Driver.Operations);
        Assert.Contains("verify-isolation", fixture.Driver.Operations);
        Assert.Equal(["echo", "hi"], fixture.Driver.Executes[0].Arguments);
        Assert.True(fixture.Driver.Executes[0].AsRoot);
        Assert.False(fixture.Driver.Executes[0].RetryTransient);
        Assert.Equal("/work", fixture.Driver.Executes[0].WorkingDirectory);
    }

    // Test kind: collaboration guardrail that arbitrary exec requires an ownership receipt.
    [Fact]
    public void ExecRefusesGuestCommandWithoutOwnershipReceipt()
    {
        // Arrange
        var fixture = new ServiceFixture();
        fixture.Driver.HasOwnedCloneValue = false;
        VmRunnerService service = fixture.Build();

        // Act
        DriverUnavailableException error = Assert.Throws<DriverUnavailableException>(
            () => service.Exec(new VmExecRequest(fixture.Root, "/repo", "/work", ["echo", "hi"], false)));

        // Assert
        Assert.Contains("no local ownership receipt", error.Message, StringComparison.Ordinal);
        Assert.Empty(fixture.Driver.Executes);
        Assert.Equal(["check", "verify-isolation"], fixture.Driver.Operations);
    }

    // Test kind: collaboration test between runner orchestration, audit, evidence, and fake driver.
    [Fact]
    public void RunExecutesSuiteWritesEvidenceAndStopsSelectedVm()
    {
        // Arrange
        var fixture = new ServiceFixture();
        using var workspace = new TestWorkspace();
        VmRunRequest request = fixture.Request() with { Workspace = workspace.Root };
        VmRunnerService service = fixture.Build();

        // Act
        var exit = service.Run(request);

        // Assert
        Assert.Equal(0, exit);
        Assert.Equal(["check", "verify-isolation", "query-state", "start", "exec", "copy-in", "exec", "exec", "exec", "exec", "exec", "exec", "exec", "exec", "exec", "path-exists", "path-exists", "path-exists", "exec", "exec", "stop"], fixture.Driver.Operations);
        var runDirectory = Path.Combine(request.ArtifactsRoot, fixture.RunIds.Value);
        Assert.True(Directory.Exists(Path.Combine(runDirectory, "commands")));
        Assert.True(File.Exists(Path.Combine(runDirectory, "commands/01-install-dependencies.stdout.txt")));
        Assert.True(File.Exists(Path.Combine(runDirectory, "commands/02-e2e.stderr.txt")));
        Assert.True(File.Exists(Path.Combine(runDirectory, "run.log")));
        Assert.Contains("suite=e2e", File.ReadAllText(Path.Combine(runDirectory, "run.log")), StringComparison.Ordinal);
        Assert.Contains("run run-001 completed", fixture.Output.ToString(), StringComparison.Ordinal);
        Assert.Single(fixture.Driver.CopyIns);
        Assert.Contains("npm ci", fixture.Executes.Keys);
        Assert.Contains("npm run test:e2e", fixture.Executes.Keys);
        Assert.Equal("/", fixture.Driver.Executes[0].WorkingDirectory);
        Assert.Equal(30_000, fixture.Driver.Executes[0].TimeoutMilliseconds);
        ExecCommand[] guestCommands = fixture.Driver.Executes
            .Where(command => command.Arguments.Count > 0 && command.Arguments[0] == "npm")
            .ToArray();
        Assert.NotEmpty(guestCommands);
        Assert.All(guestCommands, command => Assert.Equal(600_000, command.TimeoutMilliseconds));
        Assert.NotEmpty(fixture.Audit.Records);
        Assert.All(fixture.Audit.Records, record => Assert.Equal("selected-vm", record.Vm));
    }

    // Test kind: collaboration test for board suite and artifact collection.
    [Fact]
    public void RunBoardSuiteSkipsSetupCollectsBoardArtifactsAndKeepsVm()
    {
        // Arrange
        var fixture = new ServiceFixture();
        using var workspace = new TestWorkspace();
        fixture.Driver.PathExistsHandler = () => true;
        VmRunRequest request = fixture.Request(suite: "board", keep: true) with { Workspace = workspace.Root };
        VmRunnerService service = fixture.Build();

        // Act
        var exit = service.Run(request);

        // Assert
        Assert.Equal(0, exit);
        Assert.DoesNotContain("stop", fixture.Driver.Operations);
        Assert.Equal(4, fixture.Driver.CopyOuts.Count);
        var runDirectory = Path.Combine(request.ArtifactsRoot, fixture.RunIds.Value);
        Assert.All(fixture.Driver.CopyOutRoots, root => Assert.Equal(runDirectory, root));
        Assert.Contains("bash apps/board-prototype/scripts/launch-check.sh --evidence-dir artifacts/board-prototype/evidence", fixture.Executes.Keys);
        Assert.Contains("bash apps/board-prototype/scripts/measure.sh artifacts/board-prototype/measurements.json", fixture.Executes.Keys);
        Assert.Contains("bash apps/board-prototype/scripts/package.sh --rids host --smoke --output-dir artifacts/board-prototype/package", fixture.Executes.Keys);
        Assert.Contains(fixture.Driver.Executes, command => command.Environment?.GetValueOrDefault("BOARD_PROTOTYPE_ARTIFACTS") == "artifacts/board-prototype/publish");
    }

    // Test kind: collaboration test for installed-panel suite, stamp environment, and artifact collection.
    [Fact]
    public void RunInstalledPanelSuiteSkipsSetupUsesStampAndCollectsArtifacts()
    {
        // Arrange
        var fixture = new ServiceFixture();
        using var workspace = new TestWorkspace();
        fixture.Driver.PathExistsHandler = () => true;
        VmRunRequest request = fixture.Request(suite: "installed-panel", keep: true) with { Workspace = workspace.Root };
        VmRunnerService service = fixture.Build(installedPanelBuildStamp: "abc1234");

        // Act
        var exit = service.Run(request);

        // Assert
        Assert.Equal(0, exit);
        Assert.DoesNotContain("stop", fixture.Driver.Operations);
        Assert.DoesNotContain("npm ci", fixture.Executes.Keys);
        var command = Assert.Single(
            fixture.Driver.Executes,
            executed => executed.Arguments.Count > 0
                && executed.Arguments[0] == "dotnet"
                && executed.Arguments.Contains("installed-panel"));
        Assert.Equal(
            [
                "dotnet", "run", "--project", "src/OcFleet.VmRunner/OcFleet.VmRunner.csproj",
                "-c", "Release", "--", "installed-panel", "run", "--evidence-dir", "artifacts/installed-panel",
            ],
            command.Arguments);
        Assert.NotNull(command.Environment);
        Assert.Equal("abc1234", command.Environment.GetValueOrDefault("OC_FLEET_BUILD_STAMP"));
        Assert.Equal("/var/tmp", command.Environment.GetValueOrDefault("TMPDIR"));
        Assert.Equal("1", command.Environment.GetValueOrDefault("DOTNET_CLI_TELEMETRY_OPTOUT"));
        Assert.Equal("1", command.Environment.GetValueOrDefault("DOTNET_NOLOGO"));
        Assert.Equal("1", command.Environment.GetValueOrDefault("MSBUILDDISABLENODEREUSE"));
        Assert.Equal("0", command.Environment.GetValueOrDefault("DOTNET_CLI_USE_MSBUILD_SERVER"));
        Assert.Equal("false", command.Environment.GetValueOrDefault("UseSharedCompilation"));
        Assert.Equal(4, fixture.Driver.CopyOuts.Count);
        Assert.Contains(fixture.Driver.CopyOuts, copy => copy.Contains("artifacts/installed-panel", StringComparison.Ordinal));
        var runDirectory = Path.Combine(request.ArtifactsRoot, fixture.RunIds.Value);
        Assert.All(fixture.Driver.CopyOutRoots, root => Assert.Equal(runDirectory, root));
    }

    // Test kind: collaboration test; the VM driver receives isolation settings on every suite step.
    [Theory]
    [InlineData("e2e")]
    [InlineData("visual")]
    [InlineData("coverage")]
    [InlineData("all")]
    [InlineData("board")]
    [InlineData("installed-panel")]
    public void RunSetsBuildServerReuseIsolationForEverySuite(string suite)
    {
        // Arrange
        var fixture = new ServiceFixture();
        fixture.Driver.PathExistsHandler = () => true;
        using var workspace = new TestWorkspace();
        VmRunRequest request = fixture.Request(suite: suite, keep: true, skipSetup: true) with { Workspace = workspace.Root };
        VmRunnerService service = fixture.Build(installedPanelBuildStamp: "abc1234");

        // Act
        var exit = service.Run(request);

        // Assert
        Assert.Equal(0, exit);
        (string[] Arguments, string Directory)[] steps = suite switch
        {
            "e2e" => [(["npm", "run", "test:e2e"], "/plugin")],
            "visual" => [(["npm", "run", "test:visual"], "/plugin")],
            "coverage" => [(["npm", "run", "test:coverage"], "/plugin")],
            "all" => [(["npm", "run", "test:e2e"], "/plugin"), (["npm", "run", "test:coverage"], "/plugin")],
            "board" => [
                (["bash", "apps/board-prototype/scripts/launch-check.sh", "--evidence-dir", "artifacts/board-prototype/evidence"], ""),
                (["bash", "apps/board-prototype/scripts/measure.sh", "artifacts/board-prototype/measurements.json"], ""),
                (["bash", "apps/board-prototype/scripts/package.sh", "--rids", "host", "--smoke", "--output-dir", "artifacts/board-prototype/package"], ""),
            ],
            "installed-panel" => [(["dotnet", "run", "--project", "src/OcFleet.VmRunner/OcFleet.VmRunner.csproj", "-c", "Release", "--", "installed-panel", "run", "--evidence-dir", "artifacts/installed-panel"], "")],
            _ => throw new ArgumentOutOfRangeException(nameof(suite)),
        };
        var repo = $"{(request.GuestRoot.Length == 0 ? AgentScripts.DefaultGuestRoot : request.GuestRoot)}/{fixture.RunIds.Value}/repo";
        Assert.All(steps, step =>
        {
            var command = Assert.Single(fixture.Driver.Executes, candidate =>
                candidate.WorkingDirectory == repo + step.Directory && candidate.Arguments.SequenceEqual(step.Arguments));
            IReadOnlyDictionary<string, string> environment = Assert.IsAssignableFrom<IReadOnlyDictionary<string, string>>(command.Environment);
            Assert.Equal(fixture.RunIds.Value, environment.GetValueOrDefault("OC_FLEET_UI_ISOLATION_RUN"));
            Assert.Equal("1", environment.GetValueOrDefault("MSBUILDDISABLENODEREUSE"));
            Assert.Equal("0", environment.GetValueOrDefault("DOTNET_CLI_USE_MSBUILD_SERVER"));
            Assert.Equal("false", environment.GetValueOrDefault("UseSharedCompilation"));
        });
    }

    // Test kind: collaboration test for the all suite.
    [Fact]
    public void RunAllSuiteExecutesE2eThenCoverage()
    {
        // Arrange
        var fixture = new ServiceFixture();
        using var workspace = new TestWorkspace();
        VmRunnerService service = fixture.Build();
        VmRunRequest request = fixture.Request(suite: "all", skipSetup: true) with { Workspace = workspace.Root };

        // Act
        var exit = service.Run(request);

        // Assert
        Assert.Equal(0, exit);
        var plugins = fixture.Driver.Executes
            .Where(command => command.Arguments.Count > 0 && command.Arguments[0] == "npm")
            .Select(command => string.Join(' ', command.Arguments))
            .ToArray();
        Assert.Equal(["npm run test:e2e", "npm run test:coverage"], plugins);
    }

    // Test kind: collaboration test for the visual suite.
    [Fact]
    public void RunVisualSuiteExecutesVisualCommand()
    {
        // Arrange
        var fixture = new ServiceFixture();
        using var workspace = new TestWorkspace();
        VmRunnerService service = fixture.Build();
        VmRunRequest request = fixture.Request(suite: "visual", skipSetup: true) with { Workspace = workspace.Root };

        // Act
        var exit = service.Run(request);

        // Assert
        Assert.Equal(0, exit);
        Assert.Contains("npm run test:visual", fixture.Driver.Executes.Select(command => string.Join(' ', command.Arguments)));
    }

    // Test kind: collaboration test for the coverage suite.
    [Fact]
    public void RunCoverageSuiteExecutesCoverageCommand()
    {
        // Arrange
        var fixture = new ServiceFixture();
        using var workspace = new TestWorkspace();
        VmRunnerService service = fixture.Build();
        VmRunRequest request = fixture.Request(suite: "coverage", skipSetup: true) with { Workspace = workspace.Root };

        // Act
        var exit = service.Run(request);

        // Assert
        Assert.Equal(0, exit);
        Assert.Contains("npm run test:coverage", fixture.Driver.Executes.Select(command => string.Join(' ', command.Arguments)));
    }

    // Test kind: collaboration test for reviewed visual baseline updates.
    [Fact]
    public void RunBaselineUpdateRunsReviewedUpdateCommandBeforeCopyBack()
    {
        // Arrange
        var fixture = new ServiceFixture();
        using var workspace = new TestWorkspace();
        VmRunnerService service = fixture.Build();
        VmRunRequest request = fixture.Request(
            suite: "visual",
            updateBaselines: true,
            skipSetup: true) with
        {
            Workspace = workspace.Root,
            ReviewNote = "  reviewed refreshed baselines  ",
        };

        // Act
        var exit = service.Run(request);

        // Assert
        Assert.Equal(0, exit);
        Assert.Contains(
            "npm run test:visual:update -- --review-note reviewed refreshed baselines",
            fixture.Driver.Executes.Select(command => string.Join(' ', command.Arguments)));
        Assert.DoesNotContain("npm run test:visual", fixture.Driver.Executes.Select(command => string.Join(' ', command.Arguments)));
        var copyOut = Assert.Single(fixture.Driver.CopyOuts);
        Assert.Contains("plugin/test/e2e/visual/baselines", copyOut, StringComparison.Ordinal);
        Assert.Equal([workspace.Root], fixture.Driver.CopyOutRoots);
    }

    // Test kind: collaboration test for a failed reviewed baseline update.
    [Fact]
    public void RunBaselineUpdateFailureSkipsCopyBack()
    {
        // Arrange
        var fixture = new ServiceFixture();
        using var workspace = new TestWorkspace();
        fixture.Driver.ExecuteHandler = command =>
            command.Arguments.Count > 0 && command.Arguments[0] == "npm"
                ? new ProcessResult(4, [], [])
                : DefaultExecute(command);
        VmRunnerService service = fixture.Build();
        VmRunRequest request = fixture.Request(suite: "visual", updateBaselines: true, skipSetup: true) with { Workspace = workspace.Root };

        // Act
        var exit = service.Run(request);

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains("failed with exit 4", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.Empty(fixture.Driver.CopyOuts);
    }

    // Test kind: collaboration test for preparation failure and evidence still published.
    [Fact]
    public void RunRecordsFailureWhenDriverCheckFails()
    {
        // Arrange
        var fixture = new ServiceFixture();
        using var workspace = new TestWorkspace();
        fixture.Driver.CheckError = new DriverUnavailableException("tart-ui missing");
        VmRunRequest request = fixture.Request() with { Workspace = workspace.Root };
        VmRunnerService service = fixture.Build();

        // Act
        var exit = service.Run(request);

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains("tart-ui missing", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.Equal(["check"], fixture.Driver.Operations);
        Assert.True(File.Exists(Path.Combine(request.ArtifactsRoot, fixture.RunIds.Value, "run.log")));
    }

    // Test kind: collaboration test for isolation refusal without guest cleanup probes.
    [Fact]
    public void RunRejectsFailedIsolationWithoutGuestProbesOrStop()
    {
        // Arrange
        var fixture = new ServiceFixture();
        using var workspace = new TestWorkspace();
        fixture.Driver.VerifyIsolationError = new DriverUnavailableException("sharing enabled");
        VmRunRequest request = fixture.Request() with { Workspace = workspace.Root };
        VmRunnerService service = fixture.Build();

        // Act
        var exit = service.Run(request);

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains("sharing enabled", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.Equal(["check", "verify-isolation"], fixture.Driver.Operations);
        Assert.True(File.Exists(Path.Combine(request.ArtifactsRoot, fixture.RunIds.Value, "run.log")));
    }

    // Test kind: collaboration test for stop cleanup after a start dispatch failure.
    [Fact]
    public void RunStopsVmWhenStartFailsAfterDispatch()
    {
        // Arrange
        var fixture = new ServiceFixture();
        using var workspace = new TestWorkspace();
        fixture.Driver.HasOwnedCloneValue = false;
        fixture.Driver.HasCloneReceiptValue = true;
        fixture.Driver.StartError = new AuditFailedException("start result audit failed", dispatched: true);
        VmRunnerService service = fixture.Build();
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        var exit = service.Run(request);

        // Assert
        Assert.Equal(1, exit);
        Assert.Equal(["check", "verify-isolation", "query-state", "start", "stop"], fixture.Driver.Operations);
        Assert.Contains("start result audit failed", fixture.Error.ToString(), StringComparison.Ordinal);
        var log = File.ReadAllText(Path.Combine(request.ArtifactsRoot, fixture.RunIds.Value, "run.log"));
        Assert.Contains("start_dispatched=true", log, StringComparison.Ordinal);
        Assert.Contains("cleanup=stop", log, StringComparison.Ordinal);
    }

    // Test kind: collaboration test for audited stop recovery after a transient result audit failure.
    [Fact]
    public void RunAuditsStopRecoveryWhenStartResultAppendFailsOnce()
    {
        // Arrange
        var fixture = new ServiceFixture();
        using var workspace = new TestWorkspace();
        fixture.Driver.HasOwnedCloneValue = false;
        fixture.Driver.HasCloneReceiptValue = true;
        fixture.Audit.AppendError = new AuditFailedException("transient audit failure");
        fixture.Audit.FailAfter = 5;
        fixture.Audit.FailOnce = true;
        VmRunnerService service = fixture.Build();
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        var exit = service.Run(request);

        // Assert
        Assert.Equal(1, exit);
        Assert.Equal(["check", "verify-isolation", "query-state", "start", "stop"], fixture.Driver.Operations);
        Assert.Contains("transient audit failure", fixture.Error.ToString(), StringComparison.Ordinal);
        var stopIntent = fixture.Audit.Records.FindIndex(record =>
            record.Phase == "intent" && record.Action == "stop");
        var stopResult = fixture.Audit.Records.FindIndex(record =>
            record.Phase == "result" && record.Action == "stop");
        Assert.True(stopIntent >= 0);
        Assert.True(stopResult > stopIntent);
        Assert.Equal(0, fixture.Audit.Records[stopResult].ExitCode);
    }

    // Test kind: collaboration test for reserved recovery audit on a persistent audit failure.
    [Fact]
    public void RunReservesRecoveryAuditBeforeBootAndUsesItWhenPrimaryAuditStaysUnavailable()
    {
        // Arrange
        var fixture = new ServiceFixture();
        using var workspace = new TestWorkspace();
        fixture.Driver.HasOwnedCloneValue = false;
        fixture.Driver.HasCloneReceiptValue = true;
        var recoveryCountAtStart = -1;
        fixture.Driver.StartCallback = () => recoveryCountAtStart = fixture.RecoveryAudit.Records.Count;
        fixture.Audit.AppendError = new AuditFailedException("audit disk full");
        fixture.Audit.FailAfter = 5;
        VmRunnerService service = fixture.Build();
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        var exit = service.Run(request);

        // Assert
        Assert.Equal(1, exit);
        Assert.Equal(["check", "verify-isolation", "query-state", "start", "stop"], fixture.Driver.Operations);
        Assert.Equal(1, recoveryCountAtStart);
        Assert.Equal(3, fixture.RecoveryAudit.Records.Count);
        Assert.Equal("recovery", fixture.RecoveryAudit.Records[0].Phase);
        Assert.Equal("reserve", fixture.RecoveryAudit.Records[0].Action);
        Assert.Equal("selected-vm", fixture.RecoveryAudit.Records[0].Vm);
        Assert.Contains("tart-ui stop selected-vm", fixture.RecoveryAudit.Records[0].Command, StringComparison.Ordinal);
        Assert.Equal("intent", fixture.RecoveryAudit.Records[1].Phase);
        Assert.Equal("stop", fixture.RecoveryAudit.Records[1].Action);
        Assert.Equal("result", fixture.RecoveryAudit.Records[2].Phase);
        Assert.Equal("stop", fixture.RecoveryAudit.Records[2].Action);
        Assert.Equal(0, fixture.RecoveryAudit.Records[2].ExitCode);
        Assert.DoesNotContain(fixture.Audit.Records, record => record.Action == "stop");
        Assert.Contains("audit disk full", fixture.Error.ToString(), StringComparison.Ordinal);
        var log = File.ReadAllText(Path.Combine(request.ArtifactsRoot, fixture.RunIds.Value, "run.log"));
        Assert.Contains("start_dispatched=true", log, StringComparison.Ordinal);
        Assert.Contains("cleanup=stop", log, StringComparison.Ordinal);
        Assert.DoesNotContain("teardown_error=", log, StringComparison.Ordinal);
    }

    // Test kind: collaboration test for failed recovery reservation before boot.
    [Fact]
    public void RunDoesNotBootWhenRecoveryReservationFails()
    {
        // Arrange
        var fixture = new ServiceFixture();
        using var workspace = new TestWorkspace();
        fixture.RecoveryAudit.AppendError = new AuditFailedException("recovery reservation failed");
        VmRunnerService service = fixture.Build();
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        var exit = service.Run(request);

        // Assert
        Assert.Equal(1, exit);
        Assert.Equal(["check", "verify-isolation"], fixture.Driver.Operations);
        Assert.Contains("recovery reservation failed", fixture.Error.ToString(), StringComparison.Ordinal);
        var log = File.ReadAllText(Path.Combine(request.ArtifactsRoot, fixture.RunIds.Value, "run.log"));
        Assert.DoesNotContain("start_dispatched=true", log, StringComparison.Ordinal);
        Assert.DoesNotContain("cleanup=stop", log, StringComparison.Ordinal);
    }

    // Test kind: collaboration test for start intent audit failure without boot.
    [Fact]
    public void RunDoesNotStopWhenStartIntentAuditFails()
    {
        // Arrange
        var fixture = new ServiceFixture();
        using var workspace = new TestWorkspace();
        fixture.Audit.AppendError = new AuditFailedException("audit unavailable");
        fixture.Audit.FailAfter = 4;
        VmRunnerService service = fixture.Build();
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        var exit = service.Run(request);

        // Assert
        Assert.Equal(1, exit);
        Assert.Equal(["check", "verify-isolation", "query-state"], fixture.Driver.Operations);
        Assert.Single(fixture.RecoveryAudit.Records);
        Assert.Contains("audit unavailable", fixture.Error.ToString(), StringComparison.Ordinal);
        var log = File.ReadAllText(Path.Combine(request.ArtifactsRoot, fixture.RunIds.Value, "run.log"));
        Assert.DoesNotContain("start_dispatched=true", log, StringComparison.Ordinal);
        Assert.DoesNotContain("cleanup=stop", log, StringComparison.Ordinal);
    }

    // Test kind: collaboration test for ordinary I/O errors after boot still tearing down the VM.
    [Theory]
    [InlineData("io")]
    [InlineData("unauthorized")]
    public void RunReportsIoFailureAndStillStopsVm(string failure)
    {
        // Arrange
        var fixture = new ServiceFixture();
        using var workspace = new TestWorkspace();
        fixture.Driver.ExecuteHandler = command =>
        {
            if (command.Arguments.Count > 0 && command.Arguments[0] == "npm")
            {
                throw failure == "io"
                    ? new IOException("disk full")
                    : new UnauthorizedAccessException("read only");
            }

            return DefaultExecute(command);
        };
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };
        VmRunnerService service = fixture.Build();

        // Act
        var exit = service.Run(request);

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains(failure == "io" ? "disk full" : "read only", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.Equal("stop", fixture.Driver.Operations[^1]);
        Assert.True(File.Exists(Path.Combine(request.ArtifactsRoot, fixture.RunIds.Value, "run.log")));
    }

    // Test kind: collaboration test for ordinary I/O errors during artifact collection.
    [Theory]
    [InlineData("io")]
    [InlineData("unauthorized")]
    public void RunReportsArtifactIoFailureAndStillStopsVm(string failure)
    {
        // Arrange
        var fixture = new ServiceFixture();
        using var workspace = new TestWorkspace();
        fixture.Driver.PathExistsError = failure == "io"
            ? new IOException("collect disk")
            : new UnauthorizedAccessException("collect denied");
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };
        VmRunnerService service = fixture.Build();

        // Act
        var exit = service.Run(request);

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains(failure == "io" ? "collect disk" : "collect denied", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.Equal("stop", fixture.Driver.Operations[^1]);
    }

    // Test kind: collaboration test for ordinary I/O errors during teardown.
    [Theory]
    [InlineData("io")]
    [InlineData("unauthorized")]
    public void RunReportsTeardownIoFailure(string failure)
    {
        // Arrange
        var fixture = new ServiceFixture();
        using var workspace = new TestWorkspace();
        fixture.Driver.StopError = failure == "io"
            ? new IOException("stop disk")
            : new UnauthorizedAccessException("stop denied");
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };
        VmRunnerService service = fixture.Build();

        // Act
        var exit = service.Run(request);

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains(failure == "io" ? "stop disk" : "stop denied", fixture.Error.ToString(), StringComparison.Ordinal);
    }

    // Test kind: collaboration test for command failure, timeout evidence, and stop ordering.
    [Fact]
    public void RunStopsSuiteOnFirstFailureAndStillStopsVm()
    {
        // Arrange
        var fixture = new ServiceFixture();
        using var workspace = new TestWorkspace();
        fixture.Driver.ExecuteHandler = command =>
        {
            if (command.Arguments.Count > 0 && command.Arguments[0] == "npm" && command.Arguments.Count > 1 && command.Arguments[1] == "run")
            {
                return new ProcessResult(124, Encoding.UTF8.GetBytes("partial"), Encoding.UTF8.GetBytes("timeout"), TimedOut: true);
            }

            return DefaultExecute(command);
        };
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };
        VmRunnerService service = fixture.Build();

        // Act
        var exit = service.Run(request);

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains("timed out", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.Equal("stop", fixture.Driver.Operations[^1]);
        Assert.Contains("path-exists", fixture.Driver.Operations);
        Assert.Single(fixture.Driver.Executes, command => command.Arguments[0] == "npm");
    }

    // Test kind: collaboration test for non-timeout command failure.
    [Fact]
    public void RunReportsNonzeroExitWithoutTimeout()
    {
        // Arrange
        var fixture = new ServiceFixture();
        using var workspace = new TestWorkspace();
        fixture.Driver.ExecuteHandler = command =>
        {
            if (command.Arguments.Count > 0 && command.Arguments[0] == "npm")
            {
                return new ProcessResult(2, Encoding.UTF8.GetBytes("fail"), []);
            }

            return DefaultExecute(command);
        };
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };
        VmRunnerService service = fixture.Build();

        // Act
        var exit = service.Run(request);

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains("failed with exit 2", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("timed out", fixture.Error.ToString(), StringComparison.Ordinal);
    }

    // Test kind: collaboration test for bounded retry of a transient guest path probe.
    [Fact]
    public void RunRetriesATransientGuestPathProbeDuringArtifactCollection()
    {
        // Arrange
        var fixture = new ServiceFixture();
        using var workspace = new TestWorkspace();
        var attempts = 0;
        fixture.Driver.PathExistsHandler = () =>
        {
            attempts++;
            if (attempts == 1)
            {
                throw new CommandPolicyException("guest path probe failed with exit 255");
            }

            return true;
        };
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };
        VmRunnerService service = fixture.Build();

        // Act
        var exit = service.Run(request);

        // Assert
        Assert.Equal(0, exit);
        Assert.Equal(4, attempts);
    }

    // Test kind: collaboration test between runner artifact collection and the real Tart adapter. A Tart exit-1 control-socket diagnostic triggers bounded retry instead of a false guest miss.
    [Fact]
    public void RunRetriesTransientExitOnePathProbeFromRealTartDriverDuringCollection()
    {
        // Arrange
        var fixture = new ServiceFixture();
        using var workspace = new TestWorkspace();
        var tartHome = workspace.PathFor("tart");
        var process = new FakeProcessPort();
        var pathAttempts = 0;
        process.RunHandler = request => request.AuditAction switch
        {
            "isolation" => new ProcessResult(0, Encoding.UTF8.GetBytes(
                "Source Name Disk Size Accessed State\n"
                + "local ui-test-base 100 GB 32 GB 25 minutes ago stopped\n"
                + "local selected-vm 100 GB 32 GB 1 minute ago stopped\n"), []),
            "path-exists" => ++pathAttempts == 1
                ? new ProcessResult(1, [], Encoding.UTF8.GetBytes(
                    "Error: Failed to connect to the VM using its control socket: connect failed, is the Tart Guest Agent running?"))
                : new ProcessResult(0, [], []),
            _ => new ProcessResult(0, [], []),
        };
        var policy = new VmPolicy("tart", "selected-vm", "ui-test-base", ["selected-vm", "a", "b"]);
        var driver = new TartDriver(policy, process, workspace.PathFor("receipts"), tartHome: tartHome);
        driver.VerifyIsolation();
        fixture.Driver.PathExistsHandler = () => driver.PathExists("/guest/plugin/coverage");
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };
        VmRunnerService service = fixture.Build();

        // Act
        var exit = service.Run(request);

        // Assert
        Assert.Equal(0, exit);
        Assert.Equal(4, pathAttempts);
        Assert.Equal(3, fixture.Driver.CopyOuts.Count);
    }

    // Test kind: collaboration test for captured timeout output.
    [Fact]
    public void RunReportsCollectAndTeardownErrorsAfterSuccessOrFailure()
    {
        // Arrange
        var fixture = new ServiceFixture();
        using var workspace = new TestWorkspace();
        fixture.Driver.PathExistsError = new CommandPolicyException("probe broke");
        fixture.Driver.StopError = new DriverUnavailableException("stop broke");
        VmRunRequest request = fixture.Request(keep: false, skipSetup: true) with { Workspace = workspace.Root, ArtifactsRoot = Path.Combine(workspace.Root, "a1") };
        VmRunnerService service = fixture.Build();

        // Act
        var exit = service.Run(request);

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains("stop broke", fixture.Error.ToString(), StringComparison.Ordinal);
        var log = File.ReadAllText(Path.Combine(request.ArtifactsRoot, fixture.RunIds.Value, "run.log"));
        Assert.Contains("collect_error=probe broke", log, StringComparison.Ordinal);
        Assert.Contains("teardown_error=stop broke", log, StringComparison.Ordinal);
    }

    // Test kind: collaboration test for collect error when teardown succeeds.
    [Fact]
    public void RunReportsCollectErrorWhenTeardownSucceeds()
    {
        // Arrange
        var fixture = new ServiceFixture();
        using var workspace = new TestWorkspace();
        fixture.Driver.PathExistsError = new CommandPolicyException("probe broke");
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };
        VmRunnerService service = fixture.Build();

        // Act
        var exit = service.Run(request);

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains("probe broke", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.Equal("stop", fixture.Driver.Operations[^1]);
    }

    // Test kind: collaboration test for copy-out failure during baseline or collection.
    [Fact]
    public void RunReportsBaselineCopyFailureAsPrimaryError()
    {
        // Arrange
        var fixture = new ServiceFixture();
        using var workspace = new TestWorkspace();
        VmRunnerService service = fixture.Build();
        VmRunRequest request = fixture.Request(updateBaselines: true, skipSetup: true) with { Workspace = workspace.Root };
        // Replace handler so baseline copy is the only CopyOut call and fails.
        fixture.Driver.CopyOutError = new CommandPolicyException("baseline copy failed");
        fixture.Driver.PathExistsHandler = () => false;

        // Act
        var exit = service.Run(request);

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains("baseline copy failed", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.Single(fixture.Driver.CopyOuts);
    }

    // Test kind: collaboration test for reused evidence directory refusal.
    [Fact]
    public void RunRefusesPreExistingEvidenceDirectoryBeforeDispatch()
    {
        // Arrange
        var fixture = new ServiceFixture();
        using var workspace = new TestWorkspace();
        var artifacts = Path.Combine(workspace.Root, "artifacts");
        Directory.CreateDirectory(Path.Combine(artifacts, fixture.RunIds.Value));
        VmRunRequest request = fixture.Request() with { Workspace = workspace.Root, ArtifactsRoot = artifacts };
        VmRunnerService service = fixture.Build();

        // Act
        EvidenceException error = Assert.Throws<EvidenceException>(() => service.Run(request));

        // Assert
        Assert.Equal("evidence_reused", error.Code);
        Assert.Empty(fixture.Driver.Operations);
    }

    // Test kind: collaboration test for guest channel failures.
    [Theory]
    [InlineData("root")]
    [InlineData("user")]
    [InlineData("node")]
    [InlineData("launch")]
    [InlineData("ready")]
    [InlineData("proof")]
    public void RunFailsClosedWhenGuestChannelSetupFails(string failure)
    {
        // Arrange
        var fixture = new ServiceFixture();
        using var workspace = new TestWorkspace();
        fixture.Driver.ExecuteHandler = command => failure switch
        {
            "root" when IsRootChannelFailure(command) => new ProcessResult(0, Encoding.UTF8.GetBytes("1000\n"), []),
            "user" when IsUserChannelFailure(command) => new ProcessResult(0, Encoding.UTF8.GetBytes("0\n"), []),
            "node" when IsNodeChannelFailure(command) => new ProcessResult(1, [], []),
            "launch" when IsLaunchChannelFailure(command) => new ProcessResult(1, [], []),
            "ready" when IsReadyChannelFailure(command) => new ProcessResult(1, [], []),
            "proof" when IsProofChannelFailure(command) => new ProcessResult(1, [], Encoding.UTF8.GetBytes("invalid channel")),
            _ => DefaultExecute(command),
        };
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };
        VmRunnerService service = fixture.Build(readyAttempts: 1, channelAttempts: 1);

        // Act
        var exit = service.Run(request);

        // Assert
        Assert.Equal(1, exit);
        Assert.Equal("stop", fixture.Driver.Operations[^1]);
        var expectedError = failure switch
        {
            "root" => "requires root access",
            "user" => "must be non-root",
            "node" => "node executable",
            "launch" => "cannot start the guest isolation channel",
            "ready" => "did not become ready",
            _ => "proof failed",
        };
        Assert.Contains(expectedError, fixture.Error.ToString(), StringComparison.Ordinal);
    }

    private static bool IsRootChannelFailure(ExecCommand command) =>
        command.Arguments[0] == "id" && command.AsRoot;

    private static bool IsUserChannelFailure(ExecCommand command) =>
        command.Arguments[0] == "id" && !command.AsRoot;

    private static bool IsNodeChannelFailure(ExecCommand command) =>
        command.Arguments.Count >= 3 && command.Arguments[2] == "command -v node";

    private static bool IsLaunchChannelFailure(ExecCommand command) =>
        command.Arguments.Count >= 3 && command.Arguments[2].Contains("nohup", StringComparison.Ordinal);

    private static bool IsReadyChannelFailure(ExecCommand command) =>
        command.Arguments.Count >= 3 && command.Arguments[2].StartsWith("test -S ", StringComparison.Ordinal);

    private static bool IsProofChannelFailure(ExecCommand command) =>
        command.Arguments[0] == "dotnet";

    private static bool IsRootProbe(ExecCommand command) =>
        command.AsRoot && command.Arguments is ["id", "-u"];

    private static bool IsLaunch(ExecCommand command) =>
        command.Arguments.Count >= 3 && command.Arguments[2].Contains("nohup", StringComparison.Ordinal);

    // Test kind: collaboration test for the bounded retry of a transient root probe transport failure.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RunRetriesTransientRootProbeFailuresThenLaunchesWithRootOnEveryChannelExec(bool timedOut)
    {
        // Arrange
        var fixture = new ServiceFixture();
        using var workspace = new TestWorkspace();
        var attempts = 0;
        fixture.Driver.ExecuteHandler = command =>
        {
            if (IsRootProbe(command) && ++attempts < 3)
            {
                return new ProcessResult(
                    timedOut ? 1 : 255,
                    [],
                    Encoding.UTF8.GetBytes("Error: Failed to connect to the VM using its control socket: Connection refused, is the Tart Guest Agent running?"),
                    timedOut);
            }

            return DefaultExecute(command);
        };
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };
        VmRunnerService service = fixture.Build();

        // Act
        var exit = service.Run(request);

        // Assert
        Assert.Equal(0, exit);
        Assert.Equal(3, fixture.Driver.Executes.Count(IsRootProbe));
        Assert.All(fixture.Driver.Executes.Where(IsLaunch), command => Assert.True(command.AsRoot));
        Assert.Contains(fixture.Driver.Executes, IsLaunch);
    }

    // Test kind: collaboration test; an exit-1 Tart control-socket error is retried as transient.
    [Fact]
    public void RunRetriesExitOneControlSocketRootProbeFailure()
    {
        // Arrange
        var fixture = new ServiceFixture();
        using var workspace = new TestWorkspace();
        var attempts = 0;
        fixture.Driver.ExecuteHandler = command =>
        {
            if (IsRootProbe(command) && ++attempts < 3)
            {
                return new ProcessResult(
                    1,
                    [],
                    Encoding.UTF8.GetBytes(
                        "Error: Failed to connect to the VM using its control socket: Connection refused, is the Tart Guest Agent running?"));
            }

            return DefaultExecute(command);
        };
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };
        VmRunnerService service = fixture.Build();

        // Act
        var exit = service.Run(request);

        // Assert
        Assert.Equal(0, exit);
        Assert.Equal(3, fixture.Driver.Executes.Count(IsRootProbe));
        Assert.All(fixture.Driver.Executes.Where(IsLaunch), command => Assert.True(command.AsRoot));
        Assert.Contains(fixture.Driver.Executes, IsLaunch);
    }

    // Test kind: collaboration test; a persistent exit-1 control-socket failure is bounded and never launches.
    [Fact]
    public void RunReportsPersistentExitOneControlSocketRootProbeFailureWithoutLaunching()
    {
        // Arrange
        var fixture = new ServiceFixture();
        using var workspace = new TestWorkspace();
        fixture.Driver.ExecuteHandler = command =>
            IsRootProbe(command)
                ? new ProcessResult(
                    1,
                    [],
                    Encoding.UTF8.GetBytes(
                        "Error: Failed to connect to the VM using its control socket: Connection refused, is the Tart Guest Agent running?"))
                : DefaultExecute(command);
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };
        VmRunnerService service = fixture.Build();

        // Act
        var exit = service.Run(request);

        // Assert
        Assert.Equal(1, exit);
        var error = fixture.Error.ToString();
        Assert.Contains("cannot verify guest root access after 3 attempts: exit 1:", error, StringComparison.Ordinal);
        Assert.Contains("Failed to connect to the VM using its control socket", error, StringComparison.Ordinal);
        Assert.Equal(3, fixture.Driver.Executes.Count(IsRootProbe));
        Assert.DoesNotContain(fixture.Driver.Executes, IsLaunch);
    }

    // Test kind: collaboration test; a persistent transport failure is reported with exit code and stderr and never launches.
    [Fact]
    public void RunReportsPersistentRootProbeTransportFailureWithoutLaunching()
    {
        // Arrange
        var fixture = new ServiceFixture();
        using var workspace = new TestWorkspace();
        fixture.Driver.ExecuteHandler = command =>
            IsRootProbe(command)
                ? new ProcessResult(255, [], Encoding.UTF8.GetBytes("transport down"))
                : DefaultExecute(command);
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };
        VmRunnerService service = fixture.Build();

        // Act
        var exit = service.Run(request);

        // Assert
        Assert.Equal(1, exit);
        var error = fixture.Error.ToString();
        Assert.Contains("cannot verify guest root access after 3 attempts: exit 255: transport down", error, StringComparison.Ordinal);
        Assert.DoesNotContain("requires root access", error, StringComparison.Ordinal);
        Assert.Equal(3, fixture.Driver.Executes.Count(IsRootProbe));
        Assert.DoesNotContain(fixture.Driver.Executes, IsLaunch);
    }

    // Test kind: collaboration test; a definite non-transport failure is not retried.
    [Fact]
    public void RunDoesNotRetryANonTransportRootProbeFailure()
    {
        // Arrange
        var fixture = new ServiceFixture();
        using var workspace = new TestWorkspace();
        fixture.Driver.ExecuteHandler = command =>
            IsRootProbe(command)
                ? new ProcessResult(1, [], Encoding.UTF8.GetBytes("sudo: a password is required"))
                : DefaultExecute(command);
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };
        VmRunnerService service = fixture.Build();

        // Act
        var exit = service.Run(request);

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains("cannot verify guest root access: exit 1: sudo: a password is required", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.Single(fixture.Driver.Executes, IsRootProbe);
        Assert.DoesNotContain(fixture.Driver.Executes, IsLaunch);
    }

    // Test kind: collaboration test that the run removes exactly its own guest state with the
    // idempotent retry classification, after stopping its agent and before stopping the VM.
    [Fact]
    public void RunRemovesOnlyItsOwnGuestStateAfterStoppingTheAgentAndBeforePowerStop()
    {
        // Arrange
        var fixture = new ServiceFixture();
        using var workspace = new TestWorkspace();
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };
        VmRunnerService service = fixture.Build();

        // Act
        var exit = service.Run(request);

        // Assert
        Assert.Equal(0, exit);
        ExecCommand cleanup = Assert.Single(fixture.Driver.Executes, command => command.AuditAction == RecoveryActions.RunCleanup);
        Assert.True(cleanup.AsRoot);
        Assert.True(cleanup.RetryTransient);
        Assert.Contains("guest_root=/tmp/guest", cleanup.Arguments[2], StringComparison.Ordinal);
        Assert.Contains("channel_root=/var/run/oc-fleet-ui-isolation", cleanup.Arguments[2], StringComparison.Ordinal);
        Assert.Contains("log_root=/tmp", cleanup.Arguments[2], StringComparison.Ordinal);
        Assert.Contains("run_id=run-001", cleanup.Arguments[2], StringComparison.Ordinal);
        Assert.Contains("oc-fleet-ui-tmp-$run_id", cleanup.Arguments[2], StringComparison.Ordinal);
        Assert.Contains("oc-fleet-ui-attest-$run_id.log", cleanup.Arguments[2], StringComparison.Ordinal);
        Assert.DoesNotContain("/tmp/guest/run-001", cleanup.Arguments[2], StringComparison.Ordinal);
        Assert.DoesNotContain("/var/run/oc-fleet-ui-isolation/run-001", cleanup.Arguments[2], StringComparison.Ordinal);
        Assert.DoesNotContain("/tmp/oc-fleet-ui-tmp-run-001", cleanup.Arguments[2], StringComparison.Ordinal);
        Assert.DoesNotContain("/tmp/oc-fleet-ui-attest-run-001.log", cleanup.Arguments[2], StringComparison.Ordinal);
        Assert.DoesNotContain("*", cleanup.Arguments[2], StringComparison.Ordinal);
        Assert.DoesNotContain("for p in", cleanup.Arguments[2], StringComparison.Ordinal);
        var stopIndex = fixture.Driver.Executes.FindIndex(command => command.AuditAction == RecoveryActions.AgentStop);
        var cleanupIndex = fixture.Driver.Executes.FindIndex(command => command.AuditAction == RecoveryActions.RunCleanup);
        Assert.True(stopIndex >= 0);
        Assert.True(stopIndex < cleanupIndex);
        Assert.Equal("stop", fixture.Driver.Operations[^1]);
    }

    // Test kind: collaboration test for the guest Node preflight.
    [Theory]
    [InlineData("v22.22.1")]
    [InlineData("v26.3.9")]
    [InlineData("not a version")]
    public void RunFailsBeforeLaunchWhenGuestNodeIsOlderThanRequired(string version)
    {
        // Arrange
        var fixture = new ServiceFixture();
        using var workspace = new TestWorkspace();
        fixture.Driver.ExecuteHandler = command =>
            command.Arguments is ["/usr/bin/node", "--version"]
                ? new ProcessResult(0, Encoding.UTF8.GetBytes(version + "\n"), [])
                : DefaultExecute(command);
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };
        VmRunnerService service = fixture.Build();

        // Act
        var exit = service.Run(request);

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains(
            $"guest node {version} is older than required {ProvisionCatalog.RequiredNodeVersion}; run provision",
            fixture.Error.ToString(),
            StringComparison.Ordinal);
        Assert.DoesNotContain(fixture.Driver.Executes, IsLaunch);
    }

    // Test kind: collaboration test for timeout waiting on guest readiness.
    [Fact]
    public void RunFailsWhenSelectedVmIsNotReady()
    {
        // Arrange
        var fixture = new ServiceFixture();
        using var workspace = new TestWorkspace();
        fixture.Driver.ExecuteHandler = command =>
            command.Arguments.Count == 1 && command.Arguments[0] == "true"
                ? new ProcessResult(1, [], [])
                : DefaultExecute(command);
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };
        VmRunnerService service = fixture.Build(readyAttempts: 2);

        // Act
        var exit = service.Run(request);

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains("did not become ready", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.Equal(2, fixture.Waiter.Sleeps.Count);
        Assert.Equal(2, fixture.Driver.Executes.Count(command => command.Arguments.Count == 1 && command.Arguments[0] == "true"));
        Assert.All(fixture.Driver.Executes, command => Assert.Equal(30_000, command.TimeoutMilliseconds));
    }

    // Test kind: collaboration test between readiness diagnosis and its driver ports: a guest
    // current-user authentication failure is reported with its stderr and, when the single
    // read-only root probe succeeds, guidance that guest tools respond and to check the login.
    [Fact]
    public void ReadinessAuthFailureReportsAuthenticationStderrAndLoginGuidanceWhenRootProbeSucceeds()
    {
        // Arrange
        var fixture = new ServiceFixture();
        using var workspace = new TestWorkspace();
        const string authFailure = "Unable to authenticate the user. Make sure that the specified credentials are correct and try again.";
        fixture.Driver.State = VmPowerState.Running;
        fixture.Driver.ExecuteHandler = command =>
            command.Arguments is ["true"]
                ? new ProcessResult(255, [], Encoding.UTF8.GetBytes(authFailure))
                : DefaultExecute(command);
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };
        VmRunnerService service = fixture.Build(readyAttempts: 2);

        // Act
        var exit = service.Run(request);

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains(
            $"did not become ready (last probe exit 255: {authFailure}); root probe succeeded: guest tools respond; check whether the guest test user is logged in",
            fixture.Error.ToString(),
            StringComparison.Ordinal);
        Assert.Equal(2, fixture.Driver.Executes.Count(command => command.Arguments is ["true"]));
        ExecCommand rootProbe = Assert.Single(fixture.Driver.RootExecutes);
        Assert.Equal(["true"], rootProbe.Arguments);
        Assert.True(rootProbe.ReadOnlyProbe);
        Assert.Equal(ProcessTimeouts.ProbeMilliseconds, rootProbe.TimeoutMilliseconds);
    }

    // Test kind: collaboration guardrail test: a readiness failure on an already running VM adds
    // only one read-only root probe and never copies files, launches or stops an agent, or issues
    // a power command.
    [Fact]
    public void ReadinessFailureOnARunningVmAddsOnlyTheRootProbeAndNoMutation()
    {
        // Arrange
        var fixture = new ServiceFixture();
        using var workspace = new TestWorkspace();
        fixture.Driver.State = VmPowerState.Running;
        fixture.Driver.ExecuteHandler = command =>
            command.Arguments is ["true"]
                ? new ProcessResult(255, [], Encoding.UTF8.GetBytes("Unable to authenticate the user."))
                : DefaultExecute(command);
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };
        VmRunnerService service = fixture.Build(readyAttempts: 1);

        // Act
        var exit = service.Run(request);

        // Assert
        Assert.Equal(1, exit);
        ExecCommand rootProbe = Assert.Single(fixture.Driver.RootExecutes);
        Assert.Equal(["true"], rootProbe.Arguments);
        Assert.True(rootProbe.ReadOnlyProbe);
        Assert.Equal(ProcessTimeouts.ProbeMilliseconds, rootProbe.TimeoutMilliseconds);
        Assert.DoesNotContain("start", fixture.Driver.Operations);
        Assert.DoesNotContain("resume", fixture.Driver.Operations);
        Assert.DoesNotContain("stop", fixture.Driver.Operations);
        Assert.DoesNotContain("copy-in", fixture.Driver.Operations);
        Assert.DoesNotContain("copy-out", fixture.Driver.Operations);
        Assert.DoesNotContain(fixture.Driver.Executes, IsLaunch);
        Assert.DoesNotContain(fixture.Driver.Executes, command => command.AuditAction == RecoveryActions.AgentStop);
        Assert.All(fixture.Driver.Executes, command => Assert.Equal(["true"], command.Arguments));
    }

    // Test kind: state-based unit test of readiness diagnosis formatting for the root probe result.
    [Theory]
    [InlineData(1, "guest tools unavailable", false, "root probe failed with exit 1: guest tools unavailable; cause undetermined, check the guest tools")]
    [InlineData(124, "timed out waiting", true, "root probe failed with exit 124 (timed out): timed out waiting; cause undetermined, check the guest tools")]
    [InlineData(1, "", false, "root probe failed with exit 1; cause undetermined, check the guest tools")]
    [InlineData(2, "password=hunter2", false, "root probe failed with exit 2: password=[REDACTED]; cause undetermined, check the guest tools")]
    public void ReadinessFailureReportsRootProbeFailure(int exitCode, string stderr, bool timedOut, string expected)
    {
        // Arrange
        var fixture = new ServiceFixture();
        using var workspace = new TestWorkspace();
        fixture.Driver.State = VmPowerState.Running;
        fixture.Driver.ExecuteHandler = command =>
            command.Arguments is ["true"]
                ? new ProcessResult(255, [], Encoding.UTF8.GetBytes("Unable to authenticate the user."))
                : DefaultExecute(command);
        fixture.Driver.RootHandler = _ => new ProcessResult(exitCode, [], Encoding.UTF8.GetBytes(stderr), timedOut);
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };
        VmRunnerService service = fixture.Build(readyAttempts: 1);

        // Act
        var exit = service.Run(request);

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains(
            $"did not become ready (last probe exit 255: Unable to authenticate the user.); {expected}",
            fixture.Error.ToString(),
            StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2", fixture.Error.ToString(), StringComparison.Ordinal);
    }

    // Test kind: state-based unit test that a long root probe stderr is bounded to its tail.
    [Fact]
    public void ReadinessFailureBoundsLongRootProbeStderrToItsTail()
    {
        // Arrange
        var fixture = new ServiceFixture();
        using var workspace = new TestWorkspace();
        fixture.Driver.State = VmPowerState.Running;
        fixture.Driver.ExecuteHandler = command =>
            command.Arguments is ["true"]
                ? new ProcessResult(255, [], Encoding.UTF8.GetBytes("Unable to authenticate the user."))
                : DefaultExecute(command);
        fixture.Driver.RootHandler = _ => new ProcessResult(1, [], Encoding.UTF8.GetBytes(new string('x', 700) + "\nroot-end-marker"));
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };
        VmRunnerService service = fixture.Build(readyAttempts: 1);

        // Act
        var exit = service.Run(request);

        // Assert
        Assert.Equal(1, exit);
        var error = fixture.Error.ToString();
        Assert.Contains("root probe failed with exit 1: ...", error, StringComparison.Ordinal);
        Assert.Contains("root-end-marker; cause undetermined, check the guest tools", error, StringComparison.Ordinal);
        Assert.True(error.Length < 1200);
    }

    // Test kind: state-based unit test of readiness error formatting for the final guest probe.
    [Theory]
    [InlineData(124, "", true, "last probe exit 124 (timed out)")]
    [InlineData(255, "", false, "last probe exit 255")]
    [InlineData(255, "token=hunter2\nsecond line", false, "last probe exit 255: token=[REDACTED] | second line")]
    public void ReadinessFailureReportsLastProbeExitTimeoutAndRedactedStderr(int exitCode, string stderr, bool timedOut, string expected)
    {
        // Arrange
        var fixture = new ServiceFixture();
        using var workspace = new TestWorkspace();
        fixture.Driver.State = VmPowerState.Running;
        fixture.Driver.ExecuteHandler = command =>
            command.Arguments is ["true"]
                ? new ProcessResult(exitCode, [], Encoding.UTF8.GetBytes(stderr), timedOut)
                : DefaultExecute(command);
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };
        VmRunnerService service = fixture.Build(readyAttempts: 1);

        // Act
        var exit = service.Run(request);

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains($"did not become ready ({expected}); root probe succeeded", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2", fixture.Error.ToString(), StringComparison.Ordinal);
    }

    // Test kind: state-based unit test that a long final probe stderr is bounded to its tail.
    [Fact]
    public void ReadinessFailureBoundsLongLastProbeStderrToItsTail()
    {
        // Arrange
        var fixture = new ServiceFixture();
        using var workspace = new TestWorkspace();
        fixture.Driver.State = VmPowerState.Running;
        fixture.Driver.ExecuteHandler = command =>
            command.Arguments is ["true"]
                ? new ProcessResult(255, [], Encoding.UTF8.GetBytes(new string('x', 700) + "\nprobe-end-marker"))
                : DefaultExecute(command);
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };
        VmRunnerService service = fixture.Build(readyAttempts: 1);

        // Act
        var exit = service.Run(request);

        // Assert
        Assert.Equal(1, exit);
        var error = fixture.Error.ToString();
        Assert.Contains("did not become ready (last probe exit 255: ...", error, StringComparison.Ordinal);
        Assert.Contains("probe-end-marker);", error, StringComparison.Ordinal);
        Assert.True(error.Length < 1000);
    }

    // Test kind: state-based unit test that a driver error from the root probe is reported as
    // unavailable without replacing the readiness error, with its message redacted and single-lined.
    [Fact]
    public void ReadinessFailureKeepsTheReadinessErrorWhenTheRootProbeThrows()
    {
        // Arrange
        var fixture = new ServiceFixture();
        using var workspace = new TestWorkspace();
        fixture.Driver.State = VmPowerState.Running;
        fixture.Driver.ExecuteHandler = command =>
            command.Arguments is ["true"]
                ? new ProcessResult(255, [], Encoding.UTF8.GetBytes("Unable to authenticate the user."))
                : DefaultExecute(command);
        fixture.Driver.RootHandler = _ => throw new DriverUnavailableException("root transport failed\npassword=hunter2");
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };
        VmRunnerService service = fixture.Build(readyAttempts: 1);

        // Act
        var exit = service.Run(request);

        // Assert
        Assert.Equal(1, exit);
        var error = fixture.Error.ToString();
        Assert.Contains("did not become ready (last probe exit 255: Unable to authenticate the user.)", error, StringComparison.Ordinal);
        Assert.Contains("root probe unavailable: root transport failed | password=[REDACTED]", error, StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2", error, StringComparison.Ordinal);
        Assert.DoesNotContain("root probe succeeded", error, StringComparison.Ordinal);
    }

    // Test kind: collaboration test between readiness retries and the driver: success on a later
    // attempt ends the wait without any root probe.
    [Fact]
    public void ReadinessSuccessOnALaterAttemptSkipsTheRootProbe()
    {
        // Arrange
        var fixture = new ServiceFixture();
        using var workspace = new TestWorkspace();
        var attempts = 0;
        fixture.Driver.ExecuteHandler = command =>
            command.Arguments is ["true"] && ++attempts < 3
                ? new ProcessResult(255, [], Encoding.UTF8.GetBytes("Unable to authenticate the user."))
                : DefaultExecute(command);
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };
        VmRunnerService service = fixture.Build(readyAttempts: 5);

        // Act
        var exit = service.Run(request);

        // Assert
        Assert.Equal(0, exit);
        Assert.Equal(3, fixture.Driver.Executes.Count(command => command.Arguments is ["true"]));
        Assert.Empty(fixture.Driver.RootExecutes);
    }

    // Test kind: state-based unit test of the readiness attempt bound: zero attempts reports that
    // no readiness probe was attempted and skips the root probe.
    [Fact]
    public void RunWithZeroReadyAttemptsReportsNoReadinessProbeWasAttempted()
    {
        // Arrange
        var fixture = new ServiceFixture();
        using var workspace = new TestWorkspace();
        fixture.Driver.State = VmPowerState.Running;
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };
        VmRunnerService service = fixture.Build(readyAttempts: 0);

        // Act
        var exit = service.Run(request);

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains("the selected VM did not become ready; no readiness probe was attempted", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.Empty(fixture.Driver.Executes);
        Assert.Empty(fixture.Driver.RootExecutes);
    }

    // Test kind: collaboration test for the default ready-window bound.
    [Fact]
    public void RunWaitsThreeHundredReadyProbesByDefault()
    {
        // Arrange
        var fixture = new ServiceFixture();
        using var workspace = new TestWorkspace();
        fixture.Driver.ExecuteHandler = command =>
            command.Arguments.Count == 1 && command.Arguments[0] == "true"
                ? new ProcessResult(1, [], [])
                : DefaultExecute(command);
        VmRunnerService service = fixture.BuildWithDefaults();
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        var exit = service.Run(request);

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains("did not become ready", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.Equal(300, fixture.Waiter.Sleeps.Count);
        ExecCommand[] probes = fixture.Driver.Executes
            .Where(command => command.Arguments.Count == 1 && command.Arguments[0] == "true")
            .ToArray();
        Assert.Equal(300, probes.Length);
        Assert.All(probes, probe => Assert.Equal(30_000, probe.TimeoutMilliseconds));
    }

    // Test kind: collaboration test for unsupported suite refused inside runner.
    [Fact]
    public void RunRejectsUnknownSuite()
    {
        // Arrange
        var fixture = new ServiceFixture();
        using var workspace = new TestWorkspace();
        VmRunRequest request = fixture.Request(suite: "unknown", skipSetup: true) with { Workspace = workspace.Root };
        VmRunnerService service = fixture.Build();

        // Act
        var exit = service.Run(request);

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains("unsupported VM suite", fixture.Error.ToString(), StringComparison.Ordinal);
    }

    // Test kind: collaboration test that a failing suite step still ends with the agent stopped
    // and the in-use record cleared once that stop succeeds.
    [Fact]
    public void RunClearsTheInUseRecordWhenTheSuiteFailsAndTheAgentStopSucceeds()
    {
        // Arrange
        var fixture = new ServiceFixture();
        fixture.Driver.State = VmPowerState.Running;
        Func<ExecCommand, ProcessResult> inner = fixture.Driver.ExecuteHandler;
        fixture.Driver.ExecuteHandler = command =>
            command.Arguments[0] == "npm" ? new ProcessResult(1, [], []) : inner(command);
        using var workspace = new TestWorkspace();
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        fixture.Build().Run(request);

        // Assert
        Assert.False(fixture.RunLock.HasActiveRun("run-001"));
        Assert.False(fixture.RunLock.HasRecord("run-001"));
    }

    // Test kind: collaboration test that the agent stop is retried by the driver on a transient
    // guest transport failure; a lost stop command otherwise leaves the agent alive and blocks
    // every later run.
    [Fact]
    public void RunMarksTheAgentStopAsRetryableOnTransientFailure()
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
        Assert.True(teardown.RetryTransient);
    }

    // Test kind: collaboration test that a confirmed launch lets a repeated teardown accept the
    // record an earlier attempt already removed.
    [Fact]
    public void RunTellsTeardownTheLaunchOutcomeIsKnownAfterASuccessfulLaunch()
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
        Assert.DoesNotContain("launch outcome is unknown", teardown.Arguments[2], StringComparison.Ordinal);
    }

    // Test kind: state-based unit test for main root location.
    [Fact]
    public void MainRootLocatorFindsFirstWorktreeLine()
    {
        // Arrange
        var process = new FakeProcessPort
        {
            RunHandler = _ => new ProcessResult(0, Encoding.UTF8.GetBytes("worktree /main/root\nworktree /worktree\n"), []),
        };
        var locator = new MainRootLocator(process);

        // Act
        var root = locator.Find("/worktree");

        // Assert
        Assert.Equal(Path.GetFullPath("/main/root"), root);
        Assert.Equal(["worktree", "list", "--porcelain"], process.Requests[0].Arguments);
        Assert.Equal(30_000, process.Requests[0].TimeoutMilliseconds);
    }

    // Test kind: state-based unit test for missing main root.
    [Theory]
    [InlineData(1, "")]
    [InlineData(0, "")]
    [InlineData(0, "worktree \n")]
    [InlineData(0, "branch refs/heads/main\n")]
    public void MainRootLocatorFailsClosedWithoutWorktreeRoot(int exitCode, string stdout)
    {
        // Arrange
        var process = new FakeProcessPort
        {
            RunHandler = _ => new ProcessResult(exitCode, Encoding.UTF8.GetBytes(stdout), []),
        };
        var locator = new MainRootLocator(process);

        // Act
        PolicyDeniedException error = Assert.Throws<PolicyDeniedException>(() => locator.Find("/worktree"));

        // Assert
        Assert.Contains("cannot determine the main project root", error.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test for guest root default.
    [Fact]
    public void RunUsesDefaultGuestRootWhenEmpty()
    {
        // Arrange
        var fixture = new ServiceFixture();
        using var workspace = new TestWorkspace();
        VmRunRequest request = fixture.Request(skipSetup: true, guestRoot: "") with { Workspace = workspace.Root };
        VmRunnerService service = fixture.Build();

        // Act
        var exit = service.Run(request);

        // Assert
        Assert.Equal(0, exit);
        Assert.Contains(fixture.Driver.CopyIns, entry => entry.Contains("/tmp/oc-fleet-ui/", StringComparison.Ordinal));
    }

    // Test kind: collaboration guardrail; the start sweep removes the recorded custom guest root
    // of a stale run, clears its record, and still completes the new run.
    [Fact]
    public void RunStartSweepRemovesOnlyTheRecordedCustomGuestRootForAStaleRun()
    {
        // Arrange
        const string selectedId = "selected-vm";
        const string customRoot = "/var/tmp/oc-fleet-ui-custom";
        const string staleRunId = "run-stale-custom";
        const string nextRunId = "run-next";
        using var locks = new TestWorkspace();
        using var workspace = new TestWorkspace();
        using var nextWorkspace = new TestWorkspace();
        var gate = new FileRunLock(locks.Root);
        var producer = new ServiceFixture { Root = "/checkout-a", Lock = gate };
        producer.RunIds.Value = staleRunId;
        producer.Driver.State = VmPowerState.Running;
        Func<ExecCommand, ProcessResult> defaults = producer.Driver.ExecuteHandler;
        producer.Driver.ExecuteHandler = command => command.AuditAction == RecoveryActions.AgentStop
            ? new ProcessResult(5, [], [])
            : defaults(command);
        var producerExit = producer.Build().Run(
            producer.Request(skipSetup: true, guestRoot: customRoot) with { Workspace = workspace.Root });
        var next = new ServiceFixture { Root = "/checkout-b", Lock = gate };
        next.RunIds.Value = nextRunId;
        next.Driver.State = VmPowerState.Running;
        VmRunRequest request = next.Request(skipSetup: true) with { Workspace = nextWorkspace.Root };
        VmRunnerService service = next.Build();

        // Act
        var exit = service.Run(request);

        // Assert
        Assert.Equal(1, producerExit);
        Assert.Equal(0, exit);
        ExecCommand cleanup = Assert.Single(
            next.Driver.Executes,
            command => command.AuditAction == RecoveryActions.RunCleanup
                && command.Arguments[2].Contains($"run_id={staleRunId}", StringComparison.Ordinal));
        Assert.True(cleanup.RetryTransient);
        Assert.Contains($"guest_root={customRoot}", cleanup.Arguments[2], StringComparison.Ordinal);
        Assert.DoesNotContain($"{customRoot}/{staleRunId}", cleanup.Arguments[2], StringComparison.Ordinal);
        Assert.DoesNotContain($"/tmp/oc-fleet-ui/{staleRunId}", cleanup.Arguments[2], StringComparison.Ordinal);
        Assert.Empty(gate.Inspect(selectedId));
        var log = File.ReadAllText(Path.Combine(request.ArtifactsRoot, nextRunId, "run.log"));
        Assert.Contains($"stale_cleanup=cleared:{staleRunId}", log, StringComparison.Ordinal);
    }

    // Test kind: collaboration guardrail; a stale record with an invalid guest root stays pending
    // while the new run succeeds and logs the pending cleanup.
    [Fact]
    public void RunKeepsAStaleRecordWithAnInvalidGuestRootPendingWhileTheNewRunSucceeds()
    {
        // Arrange
        const string selectedId = "selected-vm";
        using var locks = new TestWorkspace();
        using var workspace = new TestWorkspace();
        var vmDirectory = locks.PathFor($"vm-{selectedId}");
        Directory.CreateDirectory(vmDirectory);
        var record = Path.Combine(vmDirectory, "run-run-stale.lock");
        File.WriteAllText(record, "guest_root=relative/root\n");
        var fixture = new ServiceFixture { Lock = new FileRunLock(locks.Root) };
        fixture.Driver.State = VmPowerState.Running;
        fixture.RunIds.Value = "run-next";
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };
        VmRunnerService service = fixture.Build();

        // Act
        var exit = service.Run(request);

        // Assert
        Assert.Equal(0, exit);
        Assert.True(File.Exists(record));
        Assert.DoesNotContain(
            fixture.Driver.Executes,
            command => command.AuditAction == RecoveryActions.AgentStop
                && command.Arguments[2].Contains("run-stale", StringComparison.Ordinal));
        Assert.DoesNotContain(
            fixture.Driver.Executes,
            command => command.AuditAction == RecoveryActions.RunCleanup
                && command.Arguments[2].Contains("run-stale", StringComparison.Ordinal));
        Assert.Contains("guest root", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.Contains("run-stale", fixture.Error.ToString(), StringComparison.Ordinal);
        var log = File.ReadAllText(Path.Combine(request.ArtifactsRoot, "run-next", "run.log"));
        Assert.Contains("stale_cleanup=pending:run-stale", log, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test for guest root validation before ownership acquisition.
    [Theory]
    [InlineData("relative/root")]
    [InlineData("/")]
    [InlineData("/var/tmp/../escape")]
    [InlineData("/var/tmp/\uFFFD")]
    public void RunRejectsAnInvalidGuestRootBeforeCreatingARecord(string guestRoot)
    {
        // Arrange
        const string selectedId = "selected-vm";
        using var locks = new TestWorkspace();
        using var workspace = new TestWorkspace();
        var gate = new FileRunLock(locks.Root);
        var fixture = new ServiceFixture { Lock = gate };
        fixture.Driver.State = VmPowerState.Running;
        VmRunRequest request = fixture.Request(skipSetup: true, guestRoot: guestRoot) with { Workspace = workspace.Root };
        VmRunnerService service = fixture.Build();

        // Act
        PolicyDeniedException error = Assert.Throws<PolicyDeniedException>(() => service.Run(request));

        // Assert
        Assert.Contains("guest root", error.Message, StringComparison.Ordinal);
        Assert.Empty(gate.Inspect(selectedId));
        Assert.Empty(fixture.Driver.Operations);
        Assert.False(Directory.Exists(request.ArtifactsRoot));
    }

    // Test kind: state-based unit test for trailing-slash normalization of the guest root.
    [Theory]
    [InlineData("/var/tmp/oc-fleet-ui-custom/")]
    [InlineData("/var/tmp/oc-fleet-ui-custom///")]
    public void RunTrimsTrailingSlashesFromTheGuestRoot(string guestRoot)
    {
        // Arrange
        var fixture = new ServiceFixture();
        using var workspace = new TestWorkspace();
        VmRunRequest request = fixture.Request(skipSetup: true, guestRoot: guestRoot) with { Workspace = workspace.Root };
        VmRunnerService service = fixture.Build();

        // Act
        var exit = service.Run(request);

        // Assert
        Assert.Equal(0, exit);
        Assert.Equal("/var/tmp/oc-fleet-ui-custom", fixture.RunLock.AcquiredGuestRoots[fixture.RunIds.Value]);
        Assert.Contains(
            fixture.Driver.CopyIns,
            entry => entry.Contains($"/var/tmp/oc-fleet-ui-custom/{fixture.RunIds.Value}/repo", StringComparison.Ordinal));
        Assert.DoesNotContain(
            fixture.Driver.CopyIns,
            entry => entry.Contains("/var/tmp/oc-fleet-ui-custom//", StringComparison.Ordinal));
    }

    // Test kind: collaboration test for policy denial before driver dispatch.
    [Fact]
    public void CheckRefusesInvalidPolicyBeforeCreatingDriver()
    {
        // Arrange
        var fixture = new ServiceFixture();
        var service = new VmRunnerService(
            new PolicyGuard(new FakePolicyStore(PolicyResult.Denied("policy missing"))),
            (seen, _, _, _) => { fixture.SeenPolicies.Add(seen); return fixture.Driver; },
            _ => fixture.Audit,
            fixture.RunLock,
            fixture.RunIds,
            fixture.Waiter,
            fixture.Output,
            fixture.Error);

        // Act
        PolicyDeniedException error = Assert.Throws<PolicyDeniedException>(() => service.Check(fixture.Root));

        // Assert
        Assert.Contains("policy missing", error.Message, StringComparison.Ordinal);
        Assert.Empty(fixture.SeenPolicies);
        Assert.Empty(fixture.Driver.Operations);
        Assert.Empty(fixture.Audit.Records);
    }

    // Test kind: state-based unit test for request option accessors.
    [Fact]
    public void RunRequestExposesReviewNote()
    {
        // Arrange
        var run = new VmRunRequest("/root", "/workspace", "e2e", "/artifacts", "/guest", false, false, "review note", false);

        // Act
        var note = run.ReviewNote;

        // Assert
        Assert.Equal("review note", note);
    }

    // Test kind: state-based unit test for request option accessors.
    [Fact]
    public void ExecRequestExposesWorkspace()
    {
        // Arrange
        var exec = new VmExecRequest("/root", "/workspace", "/cwd", ["true"], false);

        // Act
        var workspace = exec.Workspace;

        // Assert
        Assert.Equal("/workspace", workspace);
    }

    // Test kind: collaboration test for evidence publish failure.
    [Fact]
    public void RunReportsEvidencePublishFailure()
    {
        // Arrange
        var fixture = new ServiceFixture();
        using var workspace = new TestWorkspace();
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };
        var runDirectory = Path.Combine(request.ArtifactsRoot, fixture.RunIds.Value);
        var failed = false;
        fixture.Driver.ExecuteHandler = command =>
        {
            if (!failed && command.Arguments.Count > 0 && command.Arguments[0] == "npm")
            {
                failed = true;
                Directory.CreateDirectory(Path.Combine(runDirectory, "run.log"));
            }

            return DefaultExecute(command);
        };
        VmRunnerService service = fixture.Build();

        // Act
        var exit = service.Run(request);

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains("cannot publish run evidence", fixture.Error.ToString(), StringComparison.Ordinal);
    }

    // Test kind: collaboration test with a crash double: the agent exits at once and its log holds
    // a stack trace; the redacted tail must reach the error text and run evidence before teardown.
    [Fact]
    public void ReadinessTimeoutPreservesTheAgentLogInErrorAndEvidence()
    {
        // Arrange
        var fixture = new ServiceFixture();
        using var workspace = new TestWorkspace();
        const string trace = "SyntaxError: Unexpected token\n    at parse (agent.ts:1)\ntoken=hunter2";
        fixture.Driver.ExecuteHandler = command =>
        {
            if (command.Arguments.Count >= 3 && command.Arguments[2].StartsWith("test -S ", StringComparison.Ordinal))
            {
                return new ProcessResult(1, [], []);
            }

            if (command.Arguments.Count >= 3 && command.Arguments[2].Contains("tail -c", StringComparison.Ordinal))
            {
                return new ProcessResult(0, Encoding.UTF8.GetBytes(trace), []);
            }

            return DefaultExecute(command);
        };
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };
        VmRunnerService service = fixture.Build(readyAttempts: 1, channelAttempts: 1);

        // Act
        var exit = service.Run(request);

        // Assert
        Assert.Equal(1, exit);
        var error = fixture.Error.ToString();
        Assert.Contains("SyntaxError: Unexpected token | at parse (agent.ts:1) | token=[REDACTED]", error, StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2", error, StringComparison.Ordinal);
        var log = File.ReadAllText(Path.Combine(request.ArtifactsRoot, fixture.RunIds.Value, "run.log"));
        Assert.Contains("agent_log_begin\nSyntaxError: Unexpected token\n    at parse (agent.ts:1)\ntoken=[REDACTED]\nagent_log_end", log, StringComparison.Ordinal);
        var tailIndex = fixture.Driver.Executes.FindIndex(command => command.Arguments.Count >= 3 && command.Arguments[2].Contains("tail -c", StringComparison.Ordinal));
        Assert.True(tailIndex >= 0);
        Assert.True(fixture.Driver.Executes[tailIndex].AsRoot);
        Assert.True(fixture.Driver.Executes[tailIndex].ReadOnlyProbe);
    }

    // Test kind: collaboration test for a missing or empty agent log.
    [Theory]
    [InlineData(1, "")]
    [InlineData(0, "  \n")]
    public void ReadinessTimeoutReportsNoAgentOutputWhenTheLogIsMissingOrEmpty(int tailExit, string tailText)
    {
        // Arrange
        var fixture = new ServiceFixture();
        using var workspace = new TestWorkspace();
        fixture.Driver.ExecuteHandler = command =>
        {
            if (command.Arguments.Count >= 3 && command.Arguments[2].StartsWith("test -S ", StringComparison.Ordinal))
            {
                return new ProcessResult(1, [], []);
            }

            if (command.Arguments.Count >= 3 && command.Arguments[2].Contains("tail -c", StringComparison.Ordinal))
            {
                return new ProcessResult(tailExit, Encoding.UTF8.GetBytes(tailText), []);
            }

            return DefaultExecute(command);
        };
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };
        VmRunnerService service = fixture.Build(readyAttempts: 1, channelAttempts: 1);

        // Act
        var exit = service.Run(request);

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains("did not become ready; agent output: no agent output", fixture.Error.ToString(), StringComparison.Ordinal);
        var log = File.ReadAllText(Path.Combine(request.ArtifactsRoot, fixture.RunIds.Value, "run.log"));
        Assert.Contains("agent_log=no agent output", log, StringComparison.Ordinal);
    }

    // Test kind: collaboration test that a long log is truncated to its end in the error text.
    [Fact]
    public void ReadinessTimeoutTruncatesALongAgentLogInTheErrorText()
    {
        // Arrange
        var fixture = new ServiceFixture();
        using var workspace = new TestWorkspace();
        var longLog = new string('x', 2000) + "END-MARK";
        fixture.Driver.ExecuteHandler = command =>
        {
            if (command.Arguments.Count >= 3 && command.Arguments[2].StartsWith("test -S ", StringComparison.Ordinal))
            {
                return new ProcessResult(1, [], []);
            }

            if (command.Arguments.Count >= 3 && command.Arguments[2].Contains("tail -c", StringComparison.Ordinal))
            {
                return new ProcessResult(0, Encoding.UTF8.GetBytes(longLog), []);
            }

            return DefaultExecute(command);
        };
        VmRunRequest request = fixture.Request(skipSetup: true) with { Workspace = workspace.Root };
        VmRunnerService service = fixture.Build(readyAttempts: 1, channelAttempts: 1);

        // Act
        var exit = service.Run(request);

        // Assert
        Assert.Equal(1, exit);
        var error = fixture.Error.ToString();
        Assert.Contains("agent output: ...", error, StringComparison.Ordinal);
        Assert.Contains("END-MARK", error, StringComparison.Ordinal);
        Assert.True(error.Length < 1000);
    }

    private static ProcessResult DefaultExecute(ExecCommand command)
    {
        var key = string.Join(' ', command.Arguments);
        if (command.Arguments.Count >= 2 && command.Arguments[0] == "id" && command.Arguments[1] == "-u")
        {
            return new ProcessResult(0, Encoding.UTF8.GetBytes(command.AsRoot ? "0\n" : "501\n"), []);
        }

        if (key == "sh -c command -v node")
        {
            return new ProcessResult(0, Encoding.UTF8.GetBytes("/usr/bin/node\n"), []);
        }

        if (key == "/usr/bin/node --version")
        {
            return new ProcessResult(0, Encoding.UTF8.GetBytes("v26.15.1\n"), []);
        }

        return RoutedExecute(command);
    }

    private static ProcessResult RoutedExecute(ExecCommand command) => command.AuditAction switch
    {
        "cleanup-hold-arm" => new ProcessResult(0, Encoding.UTF8.GetBytes("armed\n"), []),
        "cleanup-hold-release" => new ProcessResult(0, Encoding.UTF8.GetBytes("released\n"), []),
        _ when IsInstalledPanelCommand(command) => new ProcessResult(0, Encoding.UTF8.GetBytes("installed-panel: teardown=verified\n"), []),
        _ => new ProcessResult(0, Encoding.UTF8.GetBytes("ok"), []),
    };

    private static bool IsInstalledPanelCommand(ExecCommand command) =>
        command.Arguments.Count > 0
        && command.Arguments[0] == "dotnet"
        && command.Arguments.Contains("installed-panel")
        && command.Arguments.Contains("run");

    // Test kind: state-based unit test of which commands are flagged idempotent for bounded retry.
    [Fact]
    public void OnlyIdempotentCommandsAreMarkedRetryableOnTransientFailure()
    {
        // Arrange
        var fixture = new ServiceFixture();
        using var workspace = new TestWorkspace();
        VmRunRequest request = fixture.Request(suite: "all") with { Workspace = workspace.Root };

        // Act
        fixture.Build().Run(request);

        // Assert
        var flagged = fixture.Driver.Executes
            .Where(command => command.RetryTransient)
            .Select(command => command.AuditAction switch
            {
                RecoveryActions.AgentStop => "agent-stop",
                RecoveryActions.RunCleanup => "run-cleanup",
                _ => string.Join(' ', command.Arguments),
            })
            .ToList();
        Assert.Equal(["npm ci", "agent-stop", "run-cleanup"], flagged);
        Assert.DoesNotContain(fixture.Driver.Executes, command => command.RetryTransient && IsLaunch(command));
        Assert.All(
            fixture.Driver.Executes.Where(command => command.Arguments.Count > 0 && command.Arguments[0] == "npm" && command.Arguments is not ["npm", "ci"]),
            command => Assert.False(command.RetryTransient));
    }

    // Test kind: contract test that a persistent install failure reports the exit code and redacted stderr tail.
    [Fact]
    public void PersistentInstallFailureReportsExitCodeAndStderrTail()
    {
        // Arrange
        var fixture = new ServiceFixture();
        using var workspace = new TestWorkspace();
        Func<ExecCommand, ProcessResult> defaults = fixture.Driver.ExecuteHandler;
        fixture.Driver.ExecuteHandler = command =>
            command.Arguments is ["npm", "ci"]
                ? new ProcessResult(255, [], Encoding.UTF8.GetBytes("tart exec: connection to guest agent failed.\n"))
                : defaults(command);
        VmRunRequest request = fixture.Request(suite: "visual") with { Workspace = workspace.Root };

        // Act
        var exit = fixture.Build().Run(request);

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains(
            "command 'install dependencies' failed with exit 255: tart exec: connection to guest agent failed.",
            fixture.Error.ToString(),
            StringComparison.Ordinal);
        Assert.DoesNotContain("npm run test:visual", fixture.Executes.Keys);
    }

    // Test kind: state-based unit test that a long stderr is trimmed to its tail.
    [Fact]
    public void LongInstallStderrIsTrimmedToItsTail()
    {
        // Arrange
        var fixture = new ServiceFixture();
        using var workspace = new TestWorkspace();
        Func<ExecCommand, ProcessResult> defaults = fixture.Driver.ExecuteHandler;
        var stderr = new string('x', 700) + "\nlast";
        fixture.Driver.ExecuteHandler = command =>
            command.Arguments is ["npm", "ci"]
                ? new ProcessResult(1, [], Encoding.UTF8.GetBytes(stderr))
                : defaults(command);
        VmRunRequest request = fixture.Request(suite: "visual") with { Workspace = workspace.Root };

        // Act
        fixture.Build().Run(request);

        // Assert
        Assert.Contains(": ...", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.EndsWith("| last", fixture.Error.ToString().Trim(), StringComparison.Ordinal);
    }

    private static bool IsInstalledPanelSuiteCommand(ExecCommand command) =>
        command.Arguments.Count > 0
        && command.Arguments[0] == "dotnet"
        && command.Arguments.Contains("installed-panel")
        && command.Arguments.Contains("run");

    // Test kind: collaboration test; the installed-panel suite arms a durable guest cleanup hold
    // before dispatch and releases it only after the harness proves its owned sessions stopped.
    [Fact]
    public void RunInstalledPanelArmsHoldBeforeDispatchAndReleasesAfterVerifiedTeardown()
    {
        // Arrange
        var fixture = new ServiceFixture();
        using var workspace = new TestWorkspace();
        fixture.Driver.State = VmPowerState.Running;
        const string guestRoot = "/var/tmp/oc-fleet-ui";
        VmRunRequest request = fixture.Request(
            suite: "installed-panel",
            skipSetup: true,
            guestRoot: guestRoot) with
        { Workspace = workspace.Root };
        VmRunnerService service = fixture.Build(installedPanelBuildStamp: "abc1234");

        // Act
        var exit = service.Run(request);

        // Assert
        Assert.Equal(0, exit);
        List<ExecCommand> commands = fixture.Driver.Executes;
        ExecCommand arm = Assert.Single(commands, command => command.AuditAction == "cleanup-hold-arm");
        ExecCommand suite = Assert.Single(commands, IsInstalledPanelSuiteCommand);
        ExecCommand release = Assert.Single(commands, command => command.AuditAction == "cleanup-hold-release");
        ExecCommand cleanup = Assert.Single(commands, command => command.AuditAction == RecoveryActions.RunCleanup);
        Assert.True(arm.AsRoot);
        Assert.True(arm.RetryTransient);
        Assert.True(release.AsRoot);
        Assert.True(release.RetryTransient);
        Assert.False(suite.RetryTransient);
        Assert.Contains(
            $"{AgentScripts.ChannelDirectory("run-001")}/{VmRunnerService.CleanupHoldFileName}",
            arm.Arguments[2],
            StringComparison.Ordinal);
        Assert.Contains(
            $"{AgentScripts.ChannelDirectory("run-001")}/{VmRunnerService.CleanupHoldFileName}",
            release.Arguments[2],
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            $"{guestRoot}/run-001/{VmRunnerService.CleanupHoldFileName}",
            arm.Arguments[2],
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            $"{guestRoot}/run-001/{VmRunnerService.CleanupHoldFileName}",
            release.Arguments[2],
            StringComparison.Ordinal);
        Assert.True(commands.IndexOf(arm) < commands.IndexOf(suite));
        Assert.True(commands.IndexOf(suite) < commands.IndexOf(release));
        Assert.True(commands.IndexOf(release) < commands.IndexOf(cleanup));
        Assert.Contains("run-001", fixture.RunLock.ClearedRunIds);
        var log = File.ReadAllText(Path.Combine(request.ArtifactsRoot, fixture.RunIds.Value, "run.log"));
        Assert.Contains("cleanup_hold=armed", log, StringComparison.Ordinal);
        Assert.Contains("cleanup_hold=released", log, StringComparison.Ordinal);
    }

    // Test kind: collaboration guardrail; the suite is never dispatched without confirmed arming,
    // and hold uncertainty retains guest state, the ownership record, and suppresses power-off.
    [Theory]
    [InlineData("ok", 0, false)]
    [InlineData("armed", 1, false)]
    [InlineData("armed", 0, true)]
    public void RunDoesNotDispatchInstalledPanelWhenHoldArmingIsNotConfirmed(
        string armOutput,
        int armExit,
        bool armTimedOut)
    {
        // Arrange
        var fixture = new ServiceFixture();
        using var workspace = new TestWorkspace();
        fixture.Driver.State = VmPowerState.Stopped;
        Func<ExecCommand, ProcessResult> defaults = fixture.Driver.ExecuteHandler;
        fixture.Driver.ExecuteHandler = command =>
            command.AuditAction == "cleanup-hold-arm"
                ? new ProcessResult(armExit, Encoding.UTF8.GetBytes(armOutput), [], TimedOut: armTimedOut)
                : defaults(command);
        VmRunRequest request = fixture.Request(
            suite: "installed-panel",
            skipSetup: true,
            guestRoot: "/var/tmp/oc-fleet-ui") with
        { Workspace = workspace.Root };
        VmRunnerService service = fixture.Build(installedPanelBuildStamp: "abc1234");

        // Act
        var exit = service.Run(request);

        // Assert
        Assert.Equal(1, exit);
        Assert.DoesNotContain(fixture.Driver.Executes, IsInstalledPanelSuiteCommand);
        Assert.DoesNotContain(fixture.Driver.Executes, command => command.AuditAction == "cleanup-hold-release");
        Assert.DoesNotContain(fixture.Driver.Executes, command => command.AuditAction == RecoveryActions.RunCleanup);
        Assert.Empty(fixture.RunLock.ClearedRunIds);
        Assert.True(fixture.RunLock.HasRecord("run-001"));
        Assert.Contains("start", fixture.Driver.Operations);
        Assert.DoesNotContain("stop", fixture.Driver.Operations);
        Assert.Contains(
            "cannot arm the installed-panel guest cleanup hold",
            fixture.Error.ToString(),
            StringComparison.Ordinal);
        var log = File.ReadAllText(Path.Combine(request.ArtifactsRoot, fixture.RunIds.Value, "run.log"));
        Assert.Contains("cleanup=retained_unverified_teardown", log, StringComparison.Ordinal);
        Assert.Contains("cleanup=stop_skipped_uncleared_record", log, StringComparison.Ordinal);
    }

    // Test kind: collaboration test; a verified teardown receipt permits cleanup even when the
    // suite fails, while absent, malformed, conflicting, or timed-out receipts retain ownership.
    [Theory]
    [InlineData("verified-success")]
    [InlineData("verified-after-failure")]
    [InlineData("absent")]
    [InlineData("malformed")]
    [InlineData("conflicting")]
    [InlineData("timed-out")]
    public void RunInstalledPanelAcceptsOnlyOneExactTeardownReceipt(string scenario)
    {
        // Arrange
        var fixture = new ServiceFixture();
        using var workspace = new TestWorkspace();
        fixture.Driver.State = VmPowerState.Running;
        Func<ExecCommand, ProcessResult> defaults = fixture.Driver.ExecuteHandler;
        ProcessResult suiteResult = scenario switch
        {
            "verified-success" => new ProcessResult(
                0,
                Encoding.UTF8.GetBytes("installed-panel: teardown=verified\n"),
                []),
            "verified-after-failure" => new ProcessResult(
                1,
                Encoding.UTF8.GetBytes("installed-panel: teardown=verified\n"),
                Encoding.UTF8.GetBytes("UI node was not observed")),
            "absent" => new ProcessResult(
                0,
                Encoding.UTF8.GetBytes("installed-panel: verified installed Desktop panel\n"),
                []),
            "malformed" => new ProcessResult(
                0,
                Encoding.UTF8.GetBytes("installed-panel: teardown=verified extra\n"),
                []),
            "conflicting" => new ProcessResult(
                0,
                Encoding.UTF8.GetBytes("installed-panel: teardown=verified\ninstalled-panel: teardown=verified\n"),
                []),
            "timed-out" => new ProcessResult(
                0,
                Encoding.UTF8.GetBytes("installed-panel: teardown=verified\n"),
                [],
                TimedOut: true),
            _ => throw new InvalidOperationException($"unknown scenario '{scenario}'"),
        };
        fixture.Driver.ExecuteHandler = command =>
            IsInstalledPanelSuiteCommand(command) ? suiteResult : defaults(command);
        VmRunRequest request = fixture.Request(
            suite: "installed-panel",
            keep: true,
            skipSetup: true,
            guestRoot: "/var/tmp/oc-fleet-ui") with
        { Workspace = workspace.Root };
        VmRunnerService service = fixture.Build(installedPanelBuildStamp: "abc1234");

        // Act
        var exit = service.Run(request);

        // Assert
        var cleanable = scenario is "verified-success" or "verified-after-failure";
        Assert.Equal(scenario == "verified-success" ? 0 : 1, exit);
        Assert.Equal(
            cleanable,
            fixture.Driver.Executes.Exists(command => command.AuditAction == RecoveryActions.RunCleanup));
        Assert.Equal(
            cleanable,
            fixture.Driver.Executes.Exists(command => command.AuditAction == "cleanup-hold-release"));
        Assert.Equal(cleanable, fixture.RunLock.ClearedRunIds.Contains("run-001", StringComparer.Ordinal));
    }

    // Test kind: collaboration guardrail; an unverified installed-panel teardown keeps the guest
    // run directory and ownership record and suppresses automatic VM power-off.
    [Fact]
    public void RunRetainsGuestStateAndLeaseWhenInstalledPanelTeardownIsUnverified()
    {
        // Arrange
        var fixture = new ServiceFixture();
        using var workspace = new TestWorkspace();
        fixture.Driver.State = VmPowerState.Stopped;
        fixture.Driver.PathExistsHandler = () => true;
        Func<ExecCommand, ProcessResult> defaults = fixture.Driver.ExecuteHandler;
        fixture.Driver.ExecuteHandler = command =>
            IsInstalledPanelSuiteCommand(command)
                ? new ProcessResult(0, Encoding.UTF8.GetBytes("installed-panel: verified installed Desktop panel\n"), [])
                : defaults(command);
        VmRunRequest request = fixture.Request(
            suite: "installed-panel",
            skipSetup: true,
            guestRoot: "/var/tmp/oc-fleet-ui") with
        { Workspace = workspace.Root };
        VmRunnerService service = fixture.Build(installedPanelBuildStamp: "abc1234");

        // Act
        var exit = service.Run(request);

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains(
            "installed-panel teardown was not verified",
            fixture.Error.ToString(),
            StringComparison.Ordinal);
        Assert.Empty(fixture.RunLock.ClearedRunIds);
        Assert.True(fixture.RunLock.HasRecord("run-001"));
        Assert.DoesNotContain(fixture.Driver.Executes, command => command.AuditAction == "cleanup-hold-release");
        Assert.DoesNotContain(fixture.Driver.Executes, command => command.AuditAction == RecoveryActions.RunCleanup);
        Assert.Contains("start", fixture.Driver.Operations);
        Assert.DoesNotContain("stop", fixture.Driver.Operations);
        Assert.Contains(
            fixture.Driver.CopyOuts,
            copy => copy.Contains("artifacts/installed-panel", StringComparison.Ordinal));
        var log = File.ReadAllText(Path.Combine(request.ArtifactsRoot, fixture.RunIds.Value, "run.log"));
        Assert.Contains("cleanup=retained_unverified_teardown", log, StringComparison.Ordinal);
        Assert.Contains("cleanup=stop_skipped_uncleared_record", log, StringComparison.Ordinal);
    }

    // Test kind: collaboration guardrail; a held stale run is kept across repeated recovery
    // without stopping, deleting guest state, or clearing its ownership record.
    [Fact]
    public void RecoverKeepsHeldInstalledPanelRunAcrossRepeatedRecovery()
    {
        // Arrange
        var fixture = new ServiceFixture();
        fixture.Driver.State = VmPowerState.Running;
        fixture.RunLock.Candidates.Add(new RunCandidate("run-held", Active: false));
        fixture.RunLock.GuestRoots["run-held"] = "/var/tmp/oc-fleet-ui";
        fixture.Driver.ExecuteHandler = command =>
            command.AuditAction == RecoveryActions.AgentVerify
                ? new ProcessResult(75, [], Encoding.UTF8.GetBytes("a guest cleanup hold is present for this run\n"))
                : new ProcessResult(0, [], []);
        VmRunnerService service = fixture.Build();

        // Act
        var exits = new List<int>();
        for (var attempt = 0; attempt < 2; attempt++)
        {
            exits.Add(service.Recover(fixture.Root));
        }

        // Assert
        Assert.Equal([0, 0], exits);
        Assert.Empty(fixture.RunLock.ClearedRunIds);
        Assert.True(fixture.RunLock.HasRecord("run-held"));
        Assert.DoesNotContain(fixture.Driver.Executes, command => command.AuditAction == RecoveryActions.AgentStop);
        Assert.DoesNotContain(fixture.Driver.Executes, command => command.AuditAction == RecoveryActions.RunCleanup);
        List<ExecCommand> verify = fixture.Driver.Executes
            .Where(command => command.AuditAction == RecoveryActions.AgentVerify)
            .ToList();
        Assert.Equal(2, verify.Count);
        Assert.All(verify, command =>
        {
            Assert.True(command.ReadOnlyProbe);
            Assert.Contains(
                AgentScripts.ChannelDirectory("run-held"),
                command.Arguments[2],
                StringComparison.Ordinal);
            Assert.DoesNotContain(
                "/var/tmp/oc-fleet-ui/run-held/.oc-fleet-cleanup-hold",
                command.Arguments[2],
                StringComparison.Ordinal);
        });
        Assert.Contains(
            "pending: run-held has an installed-panel cleanup hold marker in its trusted channel directory",
            fixture.Output.ToString(),
            StringComparison.Ordinal);
        Assert.Contains("cleanup-pending", fixture.Output.ToString(), StringComparison.Ordinal);
    }

    // Test kind: collaboration guardrail; a stale run remains cleanup-pending when staging residue
    // or an unavailable trusted channel directory prevents proving the hold absent.
    [Theory]
    [InlineData(76, "installed-panel cleanup hold staging file")]
    [InlineData(77, "cleanup channel directory")]
    public void RecoverKeepsRunCleanupPendingWhenHoldStateCannotBeVerified(int verifyExit, string expected)
    {
        // Arrange
        var fixture = new ServiceFixture();
        fixture.Driver.State = VmPowerState.Running;
        fixture.RunLock.Candidates.Add(new RunCandidate("run-held", Active: false));
        fixture.RunLock.GuestRoots["run-held"] = "/var/tmp/oc-fleet-ui";
        fixture.Driver.ExecuteHandler = command =>
            command.AuditAction == RecoveryActions.AgentVerify
                ? new ProcessResult(verifyExit, [], [])
                : new ProcessResult(0, [], []);
        VmRunnerService service = fixture.Build();

        // Act
        var exit = service.Recover(fixture.Root);

        // Assert
        Assert.Equal(0, exit);
        Assert.Empty(fixture.RunLock.ClearedRunIds);
        Assert.True(fixture.RunLock.HasRecord("run-held"));
        Assert.DoesNotContain(fixture.Driver.Executes, command => command.AuditAction == RecoveryActions.AgentStop);
        Assert.DoesNotContain(fixture.Driver.Executes, command => command.AuditAction == RecoveryActions.RunCleanup);
        ExecCommand verify = Assert.Single(fixture.Driver.Executes, command => command.AuditAction == RecoveryActions.AgentVerify);
        Assert.True(verify.ReadOnlyProbe);
        Assert.Contains(AgentScripts.ChannelDirectory("run-held"), verify.Arguments[2], StringComparison.Ordinal);
        Assert.Contains(expected, fixture.Output.ToString(), StringComparison.Ordinal);
        Assert.Contains("cleanup-pending", fixture.Output.ToString(), StringComparison.Ordinal);
    }

    // Test kind: collaboration test; generated stale-run verification scripts executed against
    // a temporary trusted channel root with absent per-run directories clear two stale records.
    [Fact]
    public void RecoverClearsTwoStaleRecordsWhenChannelsAreProvablyAbsent()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        var fixture = new ServiceFixture();
        using var workspace = new TestWorkspace();
        var channelRoot = CreateTrustedChannelRoot(workspace);
        const string firstRun = "run-stale-a";
        const string secondRun = "run-stale-b";
        fixture.Driver.State = VmPowerState.Running;
        fixture.RunLock.Candidates.Add(new RunCandidate(firstRun, Active: false));
        fixture.RunLock.Candidates.Add(new RunCandidate(secondRun, Active: false));
        fixture.RunLock.GuestRoots[firstRun] = AgentScripts.DefaultGuestRoot;
        fixture.RunLock.GuestRoots[secondRun] = AgentScripts.DefaultGuestRoot;
        fixture.Driver.ExecuteHandler = command => ExecuteGeneratedVerify(command, channelRoot, psShim: "");
        VmRunnerService service = fixture.Build();

        // Act
        var exit = service.Recover(fixture.Root);

        // Assert
        Assert.Equal(0, exit);
        Assert.Equal([firstRun, secondRun], fixture.RunLock.ClearedRunIds);
        Assert.False(fixture.RunLock.HasRecord(firstRun));
        Assert.False(fixture.RunLock.HasRecord(secondRun));
        Assert.DoesNotContain(fixture.Driver.Executes, command => command.AuditAction == RecoveryActions.AgentStop);
        Assert.Equal(2, fixture.Driver.Executes.Count(command => command.AuditAction == RecoveryActions.RunCleanup));
        Assert.Contains("ownership record was cleared", fixture.Output.ToString(), StringComparison.Ordinal);
    }

    // Test kind: collaboration guardrail; generated verification scripts that return 77 for an
    // untrusted channel parent keep both stale records and perform no cleanup.
    [Fact]
    public void RecoverKeepsTwoStaleRecordsWhenGeneratedVerificationReturns77()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        var fixture = new ServiceFixture();
        using var workspace = new TestWorkspace();
        var channelRoot = CreateTrustedChannelRoot(workspace, guestWritable: true);
        const string firstRun = "run-stale-a";
        const string secondRun = "run-stale-b";
        fixture.Driver.State = VmPowerState.Running;
        fixture.RunLock.Candidates.Add(new RunCandidate(firstRun, Active: false));
        fixture.RunLock.Candidates.Add(new RunCandidate(secondRun, Active: false));
        fixture.RunLock.GuestRoots[firstRun] = AgentScripts.DefaultGuestRoot;
        fixture.RunLock.GuestRoots[secondRun] = AgentScripts.DefaultGuestRoot;
        fixture.Driver.ExecuteHandler = command => ExecuteGeneratedVerify(command, channelRoot, psShim: "");
        VmRunnerService service = fixture.Build();

        // Act
        var exit = service.Recover(fixture.Root);

        // Assert
        Assert.Equal(0, exit);
        Assert.Empty(fixture.RunLock.ClearedRunIds);
        Assert.True(fixture.RunLock.HasRecord(firstRun));
        Assert.True(fixture.RunLock.HasRecord(secondRun));
        Assert.DoesNotContain(fixture.Driver.Executes, command => command.AuditAction == RecoveryActions.AgentStop);
        Assert.DoesNotContain(fixture.Driver.Executes, command => command.AuditAction == RecoveryActions.RunCleanup);
        Assert.Contains(
            $"cleanup channel directory for run {firstRun} is missing, untrusted, or could not be inspected",
            fixture.Output.ToString(),
            StringComparison.Ordinal);
        Assert.Contains("cleanup-pending", fixture.Output.ToString(), StringComparison.Ordinal);
    }

    // Test kind: collaboration guardrail; an absent channel with a live run marker enters stop,
    // fails because the pid record is missing, and keeps the record without cleanup.
    [Fact]
    public void RecoverKeepsRecordWhenAbsentChannelHasLiveMarkerAndStopFailsOnMissingPidRecord()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        var fixture = new ServiceFixture();
        using var workspace = new TestWorkspace();
        var channelRoot = CreateTrustedChannelRoot(workspace);
        const string runId = "run-live-absent";
        fixture.Driver.State = VmPowerState.Running;
        fixture.RunLock.Candidates.Add(new RunCandidate(runId, Active: false));
        fixture.RunLock.GuestRoots[runId] = AgentScripts.DefaultGuestRoot;
        var verifyExit = -1;
        var stopExit = -1;
        fixture.Driver.ExecuteHandler = command =>
        {
            if (command.AuditAction == RecoveryActions.AgentVerify)
            {
                (int exitCode, byte[] output, byte[] error, _) = ExecuteGeneratedVerify(
                    command,
                    channelRoot,
                    $"ps() {{ printf '%s\\n' init 'agent --run {runId}'; }}; ");
                verifyExit = exitCode;
                return new ProcessResult(exitCode, output, error);
            }

            if (command.AuditAction == RecoveryActions.AgentStop)
            {
                var script = command.Arguments[2].Replace(AgentScripts.ChannelRoot, channelRoot, StringComparison.Ordinal);
                (int exitCode, string output, string error) = RunShell(script);
                stopExit = exitCode;
                return new ProcessResult(exitCode, Encoding.UTF8.GetBytes(output), Encoding.UTF8.GetBytes(error));
            }

            return new ProcessResult(0, [], []);
        };
        VmRunnerService service = fixture.Build();

        // Act
        var exit = service.Recover(fixture.Root);

        // Assert
        Assert.Equal(1, exit);
        Assert.Equal(1, verifyExit);
        Assert.Equal(1, stopExit);
        Assert.Empty(fixture.RunLock.ClearedRunIds);
        Assert.True(fixture.RunLock.HasRecord(runId));
        Assert.DoesNotContain(fixture.Driver.Executes, command => command.AuditAction == RecoveryActions.RunCleanup);
        Assert.Contains("could not be stopped (exit 1)", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.Contains("ownership record is kept", fixture.Error.ToString(), StringComparison.Ordinal);
    }

    // Test kind: collaboration guardrail; a new run's start sweep keeps a held stale run while
    // the new run continues and logs the pending cleanup.
    [Fact]
    public void RunStartSweepKeepsHeldStaleRunAndContinues()
    {
        // Arrange
        var fixture = new ServiceFixture();
        using var workspace = new TestWorkspace();
        fixture.Driver.State = VmPowerState.Running;
        fixture.RunLock.Candidates.Add(new RunCandidate("run-held", Active: false));
        fixture.RunLock.GuestRoots["run-held"] = "/var/tmp/oc-fleet-ui";
        Func<ExecCommand, ProcessResult> defaults = fixture.Driver.ExecuteHandler;
        fixture.Driver.ExecuteHandler = command =>
            command.AuditAction == RecoveryActions.AgentVerify
                && command.Arguments[2].Contains("run-held", StringComparison.Ordinal)
                ? new ProcessResult(75, [], Encoding.UTF8.GetBytes("a guest cleanup hold is present for this run\n"))
                : defaults(command);
        VmRunRequest request = fixture.Request(
            skipSetup: true,
            guestRoot: "/var/tmp/oc-fleet-ui") with
        { Workspace = workspace.Root };
        VmRunnerService service = fixture.Build();

        // Act
        var exit = service.Run(request);

        // Assert
        Assert.Equal(0, exit);
        Assert.True(fixture.RunLock.HasRecord("run-held"));
        Assert.DoesNotContain(
            fixture.Driver.Executes,
            command => command.AuditAction == RecoveryActions.RunCleanup
                && command.Arguments[2].Contains("run-held", StringComparison.Ordinal));
        Assert.Contains(
            "pending: run-held has an installed-panel cleanup hold marker in its trusted channel directory",
            fixture.Output.ToString(),
            StringComparison.Ordinal);
        Assert.Contains("cleanup-pending", fixture.Output.ToString(), StringComparison.Ordinal);
        var log = File.ReadAllText(Path.Combine(request.ArtifactsRoot, "run-001", "run.log"));
        Assert.Contains("stale_cleanup=pending:run-held", log, StringComparison.Ordinal);
    }

    // Test kind: collaboration guardrail; a cleanup-pending ownership record left by the start
    // sweep keeps automatic VM power-off disabled for the run that started the VM.
    [Fact]
    public void RunDoesNotStopTheVmWhileAnotherCleanupPendingRecordRemains()
    {
        // Arrange
        var fixture = new ServiceFixture();
        using var workspace = new TestWorkspace();
        fixture.Driver.State = VmPowerState.Stopped;
        fixture.Driver.StartCallback = () => fixture.Driver.State = VmPowerState.Running;
        fixture.RunLock.Candidates.Add(new RunCandidate("run-held", Active: false));
        fixture.RunLock.GuestRoots["run-held"] = "/var/tmp/oc-fleet-ui";
        Func<ExecCommand, ProcessResult> defaults = fixture.Driver.ExecuteHandler;
        fixture.Driver.ExecuteHandler = command =>
            command.AuditAction == RecoveryActions.AgentVerify
                && command.Arguments[2].Contains("run-held", StringComparison.Ordinal)
                ? new ProcessResult(75, [], Encoding.UTF8.GetBytes("a guest cleanup hold is present for this run\n"))
                : defaults(command);
        VmRunRequest request = fixture.Request(
            skipSetup: true,
            guestRoot: "/var/tmp/oc-fleet-ui") with
        { Workspace = workspace.Root };
        VmRunnerService service = fixture.Build();

        // Act
        var exit = service.Run(request);

        // Assert
        Assert.Equal(0, exit);
        Assert.Contains("start", fixture.Driver.Operations);
        Assert.DoesNotContain("stop", fixture.Driver.Operations);
        Assert.True(fixture.RunLock.HasRecord("run-held"));
        Assert.Contains("run-001", fixture.RunLock.ClearedRunIds);
        Assert.DoesNotContain("run-held", fixture.RunLock.ClearedRunIds);
        var log = File.ReadAllText(Path.Combine(request.ArtifactsRoot, "run-001", "run.log"));
        Assert.Contains("stale_cleanup=pending:run-held", log, StringComparison.Ordinal);
        Assert.Contains("cleanup=stop_skipped_pending_cleanup", log, StringComparison.Ordinal);
    }

    // Test kind: collaboration guardrail; a release failure after a verified receipt keeps the
    // run directory and ownership record instead of removing guest state or powering off the VM.
    [Theory]
    [InlineData("ok", 0, false)]
    [InlineData("released", 1, false)]
    [InlineData("released", 0, true)]
    public void RunInstalledPanelRetainsGuestStateWhenHoldReleaseIsNotConfirmed(
        string releaseOutput,
        int releaseExit,
        bool releaseTimedOut)
    {
        // Arrange
        var fixture = new ServiceFixture();
        using var workspace = new TestWorkspace();
        fixture.Driver.State = VmPowerState.Stopped;
        Func<ExecCommand, ProcessResult> defaults = fixture.Driver.ExecuteHandler;
        fixture.Driver.ExecuteHandler = command =>
            command.AuditAction == "cleanup-hold-release"
                ? new ProcessResult(releaseExit, Encoding.UTF8.GetBytes(releaseOutput), [], TimedOut: releaseTimedOut)
                : defaults(command);
        VmRunRequest request = fixture.Request(
            suite: "installed-panel",
            keep: false,
            skipSetup: true,
            guestRoot: "/var/tmp/oc-fleet-ui") with
        { Workspace = workspace.Root };
        VmRunnerService service = fixture.Build(installedPanelBuildStamp: "abc1234");

        // Act
        var exit = service.Run(request);

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains(
            "cannot release the installed-panel guest cleanup hold",
            fixture.Error.ToString(),
            StringComparison.Ordinal);
        Assert.Empty(fixture.RunLock.ClearedRunIds);
        Assert.True(fixture.RunLock.HasRecord("run-001"));
        Assert.DoesNotContain(fixture.Driver.Executes, command => command.AuditAction == RecoveryActions.RunCleanup);
        Assert.Contains("start", fixture.Driver.Operations);
        Assert.DoesNotContain("stop", fixture.Driver.Operations);
        var log = File.ReadAllText(Path.Combine(request.ArtifactsRoot, fixture.RunIds.Value, "run.log"));
        Assert.Contains("cleanup=stop_skipped_uncleared_record", log, StringComparison.Ordinal);
    }

    // Test kind: collaboration guardrail; an exception during installed-panel dispatch is
    // uncertain, so the run keeps its hold, guest state, and ownership record.
    [Fact]
    public void RunRetainsGuestStateWhenInstalledPanelDispatchThrows()
    {
        // Arrange
        var fixture = new ServiceFixture();
        using var workspace = new TestWorkspace();
        fixture.Driver.State = VmPowerState.Stopped;
        Func<ExecCommand, ProcessResult> defaults = fixture.Driver.ExecuteHandler;
        fixture.Driver.ExecuteHandler = command =>
            IsInstalledPanelSuiteCommand(command)
                ? throw new DriverUnavailableException("guest channel lost")
                : defaults(command);
        VmRunRequest request = fixture.Request(
            suite: "installed-panel",
            skipSetup: true,
            guestRoot: "/var/tmp/oc-fleet-ui") with
        { Workspace = workspace.Root };
        VmRunnerService service = fixture.Build(installedPanelBuildStamp: "abc1234");

        // Act
        var exit = service.Run(request);

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains("guest channel lost", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.Empty(fixture.RunLock.ClearedRunIds);
        Assert.True(fixture.RunLock.HasRecord("run-001"));
        Assert.DoesNotContain(fixture.Driver.Executes, command => command.AuditAction == "cleanup-hold-release");
        Assert.DoesNotContain(fixture.Driver.Executes, command => command.AuditAction == RecoveryActions.RunCleanup);
        Assert.DoesNotContain("stop", fixture.Driver.Operations);
        var log = File.ReadAllText(Path.Combine(request.ArtifactsRoot, fixture.RunIds.Value, "run.log"));
        Assert.Contains("teardown_error=installed-panel teardown was not verified", log, StringComparison.Ordinal);
    }

    // Test kind: collaboration test; an evidence write failure after a verified teardown receipt
    // still releases the hold, removes guest state, and clears the ownership record.
    [Fact]
    public void RunInstalledPanelCleansUpWhenCommandEvidenceWriteFailsAfterVerifiedReceipt()
    {
        // Arrange
        var fixture = new ServiceFixture();
        using var workspace = new TestWorkspace();
        fixture.Driver.State = VmPowerState.Running;
        VmRunRequest request = fixture.Request(
            suite: "installed-panel",
            keep: true,
            skipSetup: true,
            guestRoot: "/var/tmp/oc-fleet-ui") with
        { Workspace = workspace.Root };
        Func<ExecCommand, ProcessResult> defaults = fixture.Driver.ExecuteHandler;
        fixture.Driver.ExecuteHandler = command =>
        {
            if (!IsInstalledPanelSuiteCommand(command))
            {
                return defaults(command);
            }

            _ = Directory.CreateDirectory(
                Path.Combine(request.ArtifactsRoot, "run-001", "commands", "01-installed-panel.stdout.txt"));
            return new ProcessResult(
                0,
                Encoding.UTF8.GetBytes("installed-panel: teardown=verified\n"),
                []);
        };
        VmRunnerService service = fixture.Build(installedPanelBuildStamp: "abc1234");

        // Act
        var exit = service.Run(request);

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains("run-001", fixture.RunLock.ClearedRunIds);
        Assert.Contains(fixture.Driver.Executes, command => command.AuditAction == "cleanup-hold-release");
        Assert.Contains(fixture.Driver.Executes, command => command.AuditAction == RecoveryActions.RunCleanup);
        var log = File.ReadAllText(Path.Combine(request.ArtifactsRoot, "run-001", "run.log"));
        Assert.Contains("failure=", log, StringComparison.Ordinal);
        Assert.DoesNotContain("cleanup=retained_unverified_teardown", log, StringComparison.Ordinal);
    }

    // Test kind: contract test running the exact arm script through a real shell over a trusted
    // temporary channel directory; it writes the matched hold atomically without touching the
    // guest copy.
    [Fact]
    public void CleanupHoldArmScriptWritesHoldInTrustedChannelDirectory()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        const string runId = "run-hold";
        var channelDirectory = CreateTrustedChannelDirectory(workspace, runId);
        var holdPath = Path.Combine(channelDirectory, VmRunnerService.CleanupHoldFileName);
        var guestRoot = workspace.PathFor("guest");
        var guestRunDirectory = Path.Combine(guestRoot, runId);
        _ = Directory.CreateDirectory(guestRunDirectory);
        var guestHoldPath = Path.Combine(guestRunDirectory, VmRunnerService.CleanupHoldFileName);

        // Act
        (int ExitCode, string Output, string Error) result = RunShell(
            VmRunnerService.ArmCleanupHoldScript(channelDirectory, runId, CurrentUserId()));

        // Assert
        Assert.True(result.ExitCode == 0, result.Error);
        Assert.Equal("armed\n", result.Output);
        Assert.False(File.Exists(guestHoldPath));
        Assert.Equal(runId + "\n", File.ReadAllText(holdPath));
        Assert.Empty(Directory.GetFiles(channelDirectory, "*.tmp"));
    }

    // Test kind: contract test running the exact arm script through a real shell with the hold
    // already armed; repeating the arm is safe and leaves one matched hold with no staging.
    [Fact]
    public void CleanupHoldArmScriptRepeatsWhenHoldAlreadyArmed()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        const string runId = "run-hold";
        var channelDirectory = CreateTrustedChannelDirectory(workspace, runId);
        var holdPath = Path.Combine(channelDirectory, VmRunnerService.CleanupHoldFileName);
        File.WriteAllText(holdPath, runId + "\n");

        // Act
        (int ExitCode, string Output, string Error) result = RunShell(
            VmRunnerService.ArmCleanupHoldScript(channelDirectory, runId, CurrentUserId()));

        // Assert
        Assert.True(result.ExitCode == 0, result.Error);
        Assert.Equal("armed\n", result.Output);
        Assert.Equal(runId + "\n", File.ReadAllText(holdPath));
        Assert.Empty(Directory.GetFiles(channelDirectory, "*.tmp"));
    }

    // Test kind: contract test running the exact arm script through a real shell against a
    // guest-writable channel directory; arming is refused and no hold is written.
    [Fact]
    public void CleanupHoldArmScriptRejectsGuestWritableChannelDirectory()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        const string runId = "run-hold";
        var channelDirectory = CreateTrustedChannelDirectory(workspace, runId, guestWritable: true);
        var holdPath = Path.Combine(channelDirectory, VmRunnerService.CleanupHoldFileName);

        // Act
        (int ExitCode, string Output, string Error) result = RunShell(
            VmRunnerService.ArmCleanupHoldScript(channelDirectory, runId, CurrentUserId()));

        // Assert
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("guest-writable", result.Error, StringComparison.Ordinal);
        Assert.False(File.Exists(holdPath));
    }

    // Test kind: contract test running the exact arm script through a real shell with a mismatched
    // expected owner; arming is refused and no hold is written.
    [Fact]
    public void CleanupHoldArmScriptRejectsUnexpectedOwner()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        const string runId = "run-hold";
        var channelDirectory = CreateTrustedChannelDirectory(workspace, runId);
        var holdPath = Path.Combine(channelDirectory, VmRunnerService.CleanupHoldFileName);
        var unexpectedOwner = CurrentUserId() == "0" ? "1" : "0";

        // Act
        (int ExitCode, string Output, string Error) result = RunShell(
            VmRunnerService.ArmCleanupHoldScript(channelDirectory, runId, unexpectedOwner));

        // Assert
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("not owned", result.Error, StringComparison.Ordinal);
        Assert.False(File.Exists(holdPath));
    }

    // Test kind: contract test running the exact arm script through a real shell with a missing
    // channel directory; arming is refused with the trusted channel diagnostic.
    [Fact]
    public void CleanupHoldArmScriptRejectsMissingChannelDirectory()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        const string runId = "run-hold";
        var channelDirectory = workspace.PathFor("channel/missing-run");

        // Act
        (int ExitCode, string Output, string Error) result = RunShell(
            VmRunnerService.ArmCleanupHoldScript(channelDirectory, runId, CurrentUserId()));

        // Assert
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("cleanup channel directory is missing", result.Error, StringComparison.Ordinal);
        Assert.False(Directory.Exists(channelDirectory));
    }

    // Test kind: contract test running the exact release script through a real shell over a trusted
    // temporary channel directory; it removes the hold and staging residue.
    [Fact]
    public void CleanupHoldReleaseScriptRemovesHoldFromTrustedChannel()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        const string runId = "run-hold";
        var channelDirectory = CreateTrustedChannelDirectory(workspace, runId);
        var holdPath = Path.Combine(channelDirectory, VmRunnerService.CleanupHoldFileName);
        var stagingPath = holdPath + ".tmp";
        File.WriteAllText(holdPath, runId + "\n");
        File.WriteAllText(stagingPath, "stale\n");

        // Act
        (int ExitCode, string Output, string Error) result = RunShell(
            VmRunnerService.ReleaseCleanupHoldScript(channelDirectory, CurrentUserId()));

        // Assert
        Assert.True(result.ExitCode == 0, result.Error);
        Assert.Equal("released\n", result.Output);
        Assert.False(File.Exists(holdPath));
        Assert.False(File.Exists(stagingPath));
    }

    // Test kind: contract test running the exact release script through a real shell with no hold
    // present; repeating the release is safe.
    [Fact]
    public void CleanupHoldReleaseScriptRepeatsWhenHoldAlreadyAbsent()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        const string runId = "run-hold";
        var channelDirectory = CreateTrustedChannelDirectory(workspace, runId);
        var holdPath = Path.Combine(channelDirectory, VmRunnerService.CleanupHoldFileName);

        // Act
        (int ExitCode, string Output, string Error) result = RunShell(
            VmRunnerService.ReleaseCleanupHoldScript(channelDirectory, CurrentUserId()));

        // Assert
        Assert.True(result.ExitCode == 0, result.Error);
        Assert.Equal("released\n", result.Output);
        Assert.False(File.Exists(holdPath));
    }

    // Test kind: contract test running the exact release script through a real shell against a
    // guest-writable channel directory; release is refused.
    [Fact]
    public void CleanupHoldReleaseScriptRejectsGuestWritableChannelDirectory()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        const string runId = "run-hold";
        var channelDirectory = CreateTrustedChannelDirectory(workspace, runId, guestWritable: true);

        // Act
        (int ExitCode, string Output, string Error) result = RunShell(
            VmRunnerService.ReleaseCleanupHoldScript(channelDirectory, CurrentUserId()));

        // Assert
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("guest-writable", result.Error, StringComparison.Ordinal);
    }

    // Test kind: contract test running the exact release script through a real shell with a
    // mismatched expected owner; release is refused.
    [Fact]
    public void CleanupHoldReleaseScriptRejectsUnexpectedOwner()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        const string runId = "run-hold";
        var channelDirectory = CreateTrustedChannelDirectory(workspace, runId);
        var unexpectedOwner = CurrentUserId() == "0" ? "1" : "0";

        // Act
        (int ExitCode, string Output, string Error) result = RunShell(
            VmRunnerService.ReleaseCleanupHoldScript(channelDirectory, unexpectedOwner));

        // Assert
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("not owned", result.Error, StringComparison.Ordinal);
    }

    // Test kind: contract test for the read-only recovery verification script rejecting a held run
    // through a real shell without deleting the trusted hold.
    [Fact]
    public void VerifyStaleRunScriptRejectsHeldRunReadOnly()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        const string runId = "run-held";
        var channelDirectory = CreateTrustedChannelDirectory(workspace, runId);
        var holdPath = Path.Combine(channelDirectory, VmRunnerService.CleanupHoldFileName);
        File.WriteAllText(holdPath, runId + "\n");
        var script = VmRunnerService.VerifyStaleRunScript(
            AgentScripts.RunPidPath(runId),
            runId,
            channelDirectory,
            CurrentUserId());

        // Act
        (int ExitCode, string Output, string Error) result = RunShell(script);

        // Assert
        Assert.Equal(75, result.ExitCode);
        Assert.Contains("cleanup hold marker", result.Error, StringComparison.Ordinal);
        Assert.Equal(runId + "\n", File.ReadAllText(holdPath));
    }

    // Test kind: contract test for the read-only recovery verification script reporting staging
    // residue separately from a hold marker through a real shell.
    [Fact]
    public void VerifyStaleRunScriptReportsStagingResidue()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        const string runId = "run-held";
        var channelDirectory = CreateTrustedChannelDirectory(workspace, runId);
        var stagingPath = Path.Combine(channelDirectory, VmRunnerService.CleanupHoldFileName + ".tmp");
        File.WriteAllText(stagingPath, "stale\n");
        var script = VmRunnerService.VerifyStaleRunScript(
            AgentScripts.RunPidPath(runId),
            runId,
            channelDirectory,
            CurrentUserId());

        // Act
        (int ExitCode, string Output, string Error) result = RunShell(script);

        // Assert
        Assert.Equal(76, result.ExitCode);
        Assert.Contains("staging", result.Error, StringComparison.Ordinal);
        Assert.True(File.Exists(stagingPath));
    }

    // Test kind: contract test for the read-only recovery verification script accepting a
    // provably absent run channel under a trusted parent without creating anything.
    [Fact]
    public void VerifyStaleRunScriptAcceptsProvablyAbsentChannelDirectory()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        const string runId = "run-absent";
        var channelRoot = CreateTrustedChannelRoot(workspace);
        var channelDirectory = Path.Combine(channelRoot, runId);
        var script = VmRunnerService.VerifyStaleRunScript(
            AgentScripts.PidPath(channelDirectory, runId),
            runId,
            channelDirectory,
            CurrentUserId());

        // Act
        (int ExitCode, string Output, string Error) result = RunShell(
            "ps() { printf '%s\\n' init; }; " + script);

        // Assert
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(string.Empty, result.Error);
        Assert.False(Directory.Exists(channelDirectory));
    }

    // Test kind: contract test for the read-only recovery verification script rejecting a live
    // run marker when the run channel directory is provably absent.
    [Fact]
    public void VerifyStaleRunScriptRejectsLiveMarkerWhenChannelDirectoryIsAbsent()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        const string runId = "run-absent-live";
        var channelRoot = CreateTrustedChannelRoot(workspace);
        var channelDirectory = Path.Combine(channelRoot, runId);
        var script = VmRunnerService.VerifyStaleRunScript(
            AgentScripts.PidPath(channelDirectory, runId),
            runId,
            channelDirectory,
            CurrentUserId());

        // Act
        (int ExitCode, string Output, string Error) result = RunShell(
            $"ps() {{ printf '%s\\n' init 'agent --run {runId}'; }}; " + script);

        // Assert
        Assert.Equal(1, result.ExitCode);
        Assert.Contains("still running", result.Error, StringComparison.Ordinal);
        Assert.False(Directory.Exists(channelDirectory));
    }

    // Test kind: contract test for the read-only recovery verification script failing closed
    // when the guest process listing fails for an absent channel directory.
    [Fact]
    public void VerifyStaleRunScriptRejectsAbsentChannelWhenProcessListingFails()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        const string runId = "run-absent-ps";
        var channelRoot = CreateTrustedChannelRoot(workspace);
        var channelDirectory = Path.Combine(channelRoot, runId);
        var script = VmRunnerService.VerifyStaleRunScript(
            AgentScripts.PidPath(channelDirectory, runId),
            runId,
            channelDirectory,
            CurrentUserId());

        // Act
        (int ExitCode, string Output, string Error) result = RunShell(
            "ps() { return 2; }; " + script);

        // Assert
        Assert.Equal(1, result.ExitCode);
        Assert.Contains("cannot list processes", result.Error, StringComparison.Ordinal);
        Assert.False(Directory.Exists(channelDirectory));
    }

    // Test kind: contract test for the read-only recovery verification script rejecting an
    // absent channel when its trusted parent entries cannot be listed.
    [Fact]
    public void VerifyStaleRunScriptRejectsAbsentChannelWhenParentListingFails()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        const string runId = "run-parent-list-fails";
        var channelRoot = CreateTrustedChannelRoot(workspace);
        var channelDirectory = Path.Combine(channelRoot, runId);
        var script = VmRunnerService.VerifyStaleRunScript(
            AgentScripts.PidPath(channelDirectory, runId),
            runId,
            channelDirectory,
            CurrentUserId());

        // Act
        (int ExitCode, string Output, string Error) result = RunShell(
            "ps() { printf '%s\\n' init; }; ls() { if [ \"$1\" = \"-ldn\" ]; then command ls \"$@\"; else return 2; fi; }; " + script);

        // Assert
        Assert.Equal(77, result.ExitCode);
        Assert.Contains("cannot inspect the cleanup channel parent directory entries", result.Error, StringComparison.Ordinal);
        Assert.False(Directory.Exists(channelDirectory));
    }

    // Test kind: contract test for the read-only recovery verification script rejecting a
    // channel that its parent lists even though the child stat appears absent.
    [Fact]
    public void VerifyStaleRunScriptRejectsListedChannelThatAppearsAbsent()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        const string runId = "run-listed-absent";
        var channelRoot = CreateTrustedChannelRoot(workspace);
        var channelDirectory = Path.Combine(channelRoot, runId);
        var script = VmRunnerService.VerifyStaleRunScript(
            AgentScripts.PidPath(channelDirectory, runId),
            runId,
            channelDirectory,
            CurrentUserId());

        // Act
        (int ExitCode, string Output, string Error) result = RunShell(
            $"ps() {{ printf '%s\\n' init; }}; ls() {{ if [ \"$1\" = \"-A\" ]; then printf '%s\\n' {runId}; else command ls \"$@\"; fi; }}; " + script);

        // Assert
        Assert.Equal(77, result.ExitCode);
        Assert.Contains("listed in its parent", result.Error, StringComparison.Ordinal);
        Assert.False(Directory.Exists(channelDirectory));
    }

    // Test kind: contract test for the read-only recovery verification script rejecting a
    // channel directory that appears between the parent listing and the re-check.
    [Fact]
    public void VerifyStaleRunScriptRejectsChannelCreatedWhileBeingInspected()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        const string runId = "run-changed";
        var channelRoot = CreateTrustedChannelRoot(workspace);
        var channelDirectory = Path.Combine(channelRoot, runId);
        var script = VmRunnerService.VerifyStaleRunScript(
            AgentScripts.PidPath(channelDirectory, runId),
            runId,
            channelDirectory,
            CurrentUserId());

        // Act
        (int ExitCode, string Output, string Error) result = RunShell(
            $"ps() {{ printf '%s\\n' init; }}; ls() {{ if [ \"$1\" = \"-A\" ]; then command mkdir -p \"{channelDirectory}\"; return 0; else command ls \"$@\"; fi; }}; " + script);

        // Assert
        Assert.Equal(77, result.ExitCode);
        Assert.Contains("changed while being inspected", result.Error, StringComparison.Ordinal);
        Assert.True(Directory.Exists(channelDirectory));
    }

    // Test kind: contract test for the read-only recovery verification script rejecting a
    // dangling symlink channel path through a real shell.
    [Fact]
    public void VerifyStaleRunScriptRejectsSymlinkChannelPath()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        const string runId = "run-symlink";
        var channelRoot = CreateTrustedChannelRoot(workspace);
        var channelDirectory = Path.Combine(channelRoot, runId);
        _ = File.CreateSymbolicLink(channelDirectory, workspace.PathFor("missing-symlink-target"));
        var script = VmRunnerService.VerifyStaleRunScript(
            AgentScripts.PidPath(channelDirectory, runId),
            runId,
            channelDirectory,
            CurrentUserId());

        // Act
        (int ExitCode, string Output, string Error) result = RunShell(
            "ps() { printf '%s\\n' init; }; " + script);

        // Assert
        Assert.Equal(77, result.ExitCode);
        Assert.Contains("not a real directory", result.Error, StringComparison.Ordinal);
    }

    // Test kind: contract test for the read-only recovery verification script rejecting an
    // absent channel under a guest-writable parent directory.
    [Fact]
    public void VerifyStaleRunScriptRejectsAbsentChannelUnderGuestWritableParent()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        const string runId = "run-absent-writable-parent";
        var channelRoot = CreateTrustedChannelRoot(workspace, guestWritable: true);
        var channelDirectory = Path.Combine(channelRoot, runId);
        var script = VmRunnerService.VerifyStaleRunScript(
            AgentScripts.PidPath(channelDirectory, runId),
            runId,
            channelDirectory,
            CurrentUserId());

        // Act
        (int ExitCode, string Output, string Error) result = RunShell(
            "ps() { printf '%s\\n' init; }; " + script);

        // Assert
        Assert.Equal(77, result.ExitCode);
        Assert.Contains("guest-writable", result.Error, StringComparison.Ordinal);
        Assert.False(Directory.Exists(channelDirectory));
    }

    // Test kind: contract test for the read-only recovery verification script reporting a missing
    // channel root through a real shell without checking the guest agent.
    [Fact]
    public void VerifyStaleRunScriptReportsMissingChannelRoot()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        const string runId = "run-missing";
        var channelDirectory = workspace.PathFor("channel/missing-run");
        var script = VmRunnerService.VerifyStaleRunScript(
            AgentScripts.RunPidPath(runId),
            runId,
            channelDirectory,
            CurrentUserId());

        // Act
        (int ExitCode, string Output, string Error) result = RunShell(
            "ps() { printf '%s\\n' init; }; " + script);

        // Assert
        Assert.Equal(77, result.ExitCode);
        Assert.Contains("cleanup channel directory is missing", result.Error, StringComparison.Ordinal);
    }

    // Test kind: contract test for the read-only recovery verification script reporting a
    // guest-writable channel directory through a real shell.
    [Fact]
    public void VerifyStaleRunScriptRejectsGuestWritableChannelDirectory()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        const string runId = "run-untrusted";
        var channelDirectory = CreateTrustedChannelDirectory(workspace, runId, guestWritable: true);
        var script = VmRunnerService.VerifyStaleRunScript(
            AgentScripts.RunPidPath(runId),
            runId,
            channelDirectory,
            CurrentUserId());

        // Act
        (int ExitCode, string Output, string Error) result = RunShell(
            "ps() { printf '%s\\n' init; }; " + script);

        // Assert
        Assert.Equal(77, result.ExitCode);
        Assert.Contains("guest-writable", result.Error, StringComparison.Ordinal);
    }

    // Test kind: contract test for the read-only recovery verification script reporting a
    // guest-writable parent directory through a real shell.
    [Fact]
    public void VerifyStaleRunScriptRejectsGuestWritableParentDirectory()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        const string runId = "run-untrusted-parent";
        var channelDirectory = CreateTrustedChannelDirectory(workspace, runId, parentGuestWritable: true);
        var script = VmRunnerService.VerifyStaleRunScript(
            AgentScripts.RunPidPath(runId),
            runId,
            channelDirectory,
            CurrentUserId());

        // Act
        (int ExitCode, string Output, string Error) result = RunShell(
            "ps() { printf '%s\\n' init; }; " + script);

        // Assert
        Assert.Equal(77, result.ExitCode);
        Assert.Contains("guest-writable", result.Error, StringComparison.Ordinal);
    }

    // Test kind: contract test for the read-only recovery verification script rejecting a
    // non-directory channel path through a real shell.
    [Fact]
    public void VerifyStaleRunScriptRejectsNonDirectoryChannelPath()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        const string runId = "run-file";
        var channelDirectory = workspace.PathFor("channel/not-a-directory");
        _ = Directory.CreateDirectory(Path.GetDirectoryName(channelDirectory)!);
        File.WriteAllText(channelDirectory, "not a directory\n");
        var script = VmRunnerService.VerifyStaleRunScript(
            AgentScripts.RunPidPath(runId),
            runId,
            channelDirectory,
            CurrentUserId());

        // Act
        (int ExitCode, string Output, string Error) result = RunShell(
            "ps() { printf '%s\\n' init; }; " + script);

        // Assert
        Assert.Equal(77, result.ExitCode);
        Assert.Contains("not a real directory", result.Error, StringComparison.Ordinal);
    }

    // Test kind: contract test for the read-only recovery verification script reporting an
    // unavailable trust inspection through a real shell.
    [Fact]
    public void VerifyStaleRunScriptReportsChannelInspectionFailure()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        const string runId = "run-inspect";
        var channelDirectory = CreateTrustedChannelDirectory(workspace, runId);
        var script = VmRunnerService.VerifyStaleRunScript(
            AgentScripts.RunPidPath(runId),
            runId,
            channelDirectory,
            CurrentUserId());

        // Act
        (int ExitCode, string Output, string Error) result = RunShell(
            "ps() { printf '%s\\n' init; }; ls() { return 2; }; " + script);

        // Assert
        Assert.Equal(77, result.ExitCode);
        Assert.Contains("cannot inspect", result.Error, StringComparison.Ordinal);
    }

    // Test kind: contract test for the read-only recovery verification script reporting an
    // unavailable directory-entry inspection through a real shell.
    [Fact]
    public void VerifyStaleRunScriptReportsDirectoryEntryInspectionFailure()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        const string runId = "run-inspect-entries";
        var channelDirectory = CreateTrustedChannelDirectory(workspace, runId);
        var script = VmRunnerService.VerifyStaleRunScript(
            AgentScripts.RunPidPath(runId),
            runId,
            channelDirectory,
            CurrentUserId());

        // Act
        (int ExitCode, string Output, string Error) result = RunShell(
            "ps() { printf '%s\\n' init; }; ls() { if [ \"$1\" = \"-ldn\" ]; then command ls \"$@\"; else return 2; fi; }; " + script);

        // Assert
        Assert.Equal(77, result.ExitCode);
        Assert.Contains("cannot inspect the cleanup channel directory entries", result.Error, StringComparison.Ordinal);
    }

    // Test kind: contract test for the read-only recovery verification script running the agent
    // check only after positively establishing both marker names absent in a trusted directory.
    [Fact]
    public void VerifyStaleRunScriptRunsAgentCheckWhenHoldAbsent()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        const string runId = "run-clear";
        var channelDirectory = CreateTrustedChannelDirectory(workspace, runId);
        var script = VmRunnerService.VerifyStaleRunScript(
            AgentScripts.RunPidPath(runId),
            runId,
            channelDirectory,
            CurrentUserId());

        // Act
        (int ExitCode, string Output, string Error) result = RunShell(
            "ps() { printf '%s\\n' init; }; " + script);

        // Assert
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(string.Empty, result.Error);
    }

    // Test kind: contract test for the channel stop script through a real shell; stopping the
    // agent preserves the cleanup hold, staging residue, and channel directory.
    [Fact]
    public void ChannelStopScriptPreservesCleanupHoldAndChannelDirectory()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        const string runId = "run-stop";
        var channelDirectory = CreateTrustedChannelDirectory(workspace, runId);
        var holdPath = Path.Combine(channelDirectory, VmRunnerService.CleanupHoldFileName);
        var stagingPath = holdPath + ".tmp";
        var socketPath = Path.Combine(channelDirectory, "attest.sock");
        var readyPath = Path.Combine(channelDirectory, "ready");
        File.WriteAllText(holdPath, runId + "\n");
        File.WriteAllText(stagingPath, "stale\n");
        File.WriteAllText(socketPath, "socket\n");
        File.WriteAllText(readyPath, "ready\n");

        // Act
        (int ExitCode, string Output, string Error) result = RunShell(
            "ps() { case \"$*\" in *\" -p \"*) return 1;; *) printf '%s\\n' init;; esac; }; "
            + AgentScripts.Stop(socketPath, readyPath, Path.Combine(channelDirectory, $"agent-{runId}.pid"), runId, launchOutcomeKnown: true));

        // Assert
        Assert.True(result.ExitCode == 0, result.Error);
        Assert.True(Directory.Exists(channelDirectory));
        Assert.Equal(runId + "\n", File.ReadAllText(holdPath));
        Assert.Equal("stale\n", File.ReadAllText(stagingPath));
        Assert.False(File.Exists(socketPath));
        Assert.False(File.Exists(readyPath));
    }

    // Test kind: collaboration contract test for bounded transient retry of the idempotent
    // cleanup hold commands through the Tart adapter.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void InstalledPanelHoldCommandsRetryTransientFailureWithIdenticalRequests(bool arm)
    {
        // Arrange
        using var workspace = new TestWorkspace();
        const string transient = "Error: Failed to connect to the VM using its control socket: Connection refused, is the Tart Guest Agent running?";
        var policy = new VmPolicy("tart", "selected-vm", "ui-test-base", ["selected-vm", "a", "b"]);
        var requests = new List<ProcessRequest>();
        var guestResults = new Queue<ProcessResult>();
        var process = new FakeProcessPort
        {
            RunHandler = request =>
            {
                requests.Add(request);
                if (request.AuditAction == "isolation")
                {
                    return new ProcessResult(
                        0,
                        Encoding.UTF8.GetBytes(
                            "Source Name Disk Size Accessed State\n"
                            + "local ui-test-base 100 GB 32 GB 25 minutes ago stopped\n"
                            + "local selected-vm 100 GB 32 GB 1 minute ago stopped\n"),
                        []);
                }

                return guestResults.Dequeue();
            },
        };
        var delays = new List<TimeSpan>();
        var driver = new TartDriver(policy, process, workspace.PathFor("receipts"), "tart-ui", "/repo", false, delays.Add);
        driver.VerifyIsolation();
        requests.Clear();
        guestResults.Enqueue(new ProcessResult(255, [], Encoding.UTF8.GetBytes(transient)));
        guestResults.Enqueue(new ProcessResult(0, Encoding.UTF8.GetBytes(arm ? "armed\n" : "released\n"), []));
        var script = arm
            ? VmRunnerService.ArmCleanupHoldScript(AgentScripts.ChannelDirectory("run-001"), "run-001")
            : VmRunnerService.ReleaseCleanupHoldScript(AgentScripts.ChannelDirectory("run-001"));
        var action = arm ? VmRunnerService.HoldArmAction : VmRunnerService.HoldReleaseAction;

        // Act
        ProcessResult result = driver.ExecuteAsRoot(new ExecCommand(
            ["sh", "-c", script],
            "/",
            AsRoot: true,
            AuditAction: action,
            RetryTransient: true));

        // Assert
        Assert.True(result.Succeeded);
        Assert.Equal(2, requests.Count);
        Assert.Equal(requests[0], requests[1]);
        Assert.Single(delays);
    }

    private static string CreateTrustedChannelDirectory(
        TestWorkspace workspace,
        string name,
        bool guestWritable = false,
        bool parentGuestWritable = false)
    {
        var parent = workspace.PathFor("channel");
        _ = Directory.CreateDirectory(parent);
        SetDirectoryMode(parent, parentGuestWritable);
        var channel = Path.Combine(parent, name);
        _ = Directory.CreateDirectory(channel);
        SetDirectoryMode(channel, guestWritable);
        return channel;
    }

    private static string CreateTrustedChannelRoot(TestWorkspace workspace, bool guestWritable = false)
    {
        var root = workspace.PathFor("channel-root");
        _ = Directory.CreateDirectory(root);
        SetDirectoryMode(root, guestWritable);
        return root;
    }

    private static ProcessResult ExecuteGeneratedVerify(ExecCommand command, string channelRoot, string psShim)
    {
        if (command.AuditAction != RecoveryActions.AgentVerify)
        {
            return new ProcessResult(0, [], []);
        }

        var script = command.Arguments[2].Replace(AgentScripts.ChannelRoot, channelRoot, StringComparison.Ordinal);
        var ownerShim = "ls() { if [ \"$1\" = \"-ldn\" ]; then command ls \"$@\" | awk '{ $3 = \"0\"; print }'; else command ls \"$@\"; fi; }; ";
        (int exitCode, string output, string error) = RunShell(
            ownerShim + (psShim.Length == 0 ? "ps() { printf '%s\\n' init; }; " : psShim) + script);
        return new ProcessResult(exitCode, Encoding.UTF8.GetBytes(output), Encoding.UTF8.GetBytes(error));
    }

    private static void SetDirectoryMode(string path, bool guestWritable)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
            | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
        if (guestWritable)
        {
            mode |= UnixFileMode.GroupWrite | UnixFileMode.OtherWrite;
        }

        File.SetUnixFileMode(path, mode);
    }

    private static string CurrentUserId()
    {
        (int exitCode, string output, _) = RunShell("id -u");
        if (exitCode != 0 || output.Trim().Length == 0)
        {
            throw new InvalidOperationException("cannot determine the current POSIX user id");
        }

        return output.Trim();
    }

    private static (int ExitCode, string Output, string Error) RunShell(string script)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "/bin/sh",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            },
        };
        process.StartInfo.ArgumentList.Add("-c");
        process.StartInfo.ArgumentList.Add(script);
        _ = process.Start();
        string output = process.StandardOutput.ReadToEnd();
        string error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output, error);
    }
}
