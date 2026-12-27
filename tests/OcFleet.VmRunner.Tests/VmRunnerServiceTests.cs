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

                return new ProcessResult(0, Encoding.UTF8.GetBytes("ok"), []);
            };
        }

        public string Root { get; init; } = "/main-root";

        public IRunLock? Lock { get; init; }

        public FakeRunLock RunLock { get; } = new();

        public VmRunnerService Build(int readyAttempts = 5, int channelAttempts = 5, string installedPanelBuildStamp = "")
        {
            var policy = new VmPolicy("parallels", "selected-vm", "11111111-2222-3333-4444-555555555555", ["selected-vm", "a", "b"]);
            return new VmRunnerService(
                new PolicyGuard(new FakePolicyStore(PolicyResult.Success(policy))),
                (seen, runId, audit) =>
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
            var policy = new VmPolicy("parallels", "selected-vm", "11111111-2222-3333-4444-555555555555", ["selected-vm", "a", "b"]);
            return new VmRunnerService(
                new PolicyGuard(new FakePolicyStore(PolicyResult.Success(policy))),
                (seen, runId, audit) =>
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
        Assert.Equal(4, fixture.Driver.CopyOuts.Count);
        Assert.Contains(fixture.Driver.CopyOuts, copy => copy.Contains("artifacts/installed-panel", StringComparison.Ordinal));
        var runDirectory = Path.Combine(request.ArtifactsRoot, fixture.RunIds.Value);
        Assert.All(fixture.Driver.CopyOutRoots, root => Assert.Equal(runDirectory, root));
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
        fixture.Driver.CheckError = new DriverUnavailableException("prlctl missing");
        VmRunRequest request = fixture.Request() with { Workspace = workspace.Root };
        VmRunnerService service = fixture.Build();

        // Act
        var exit = service.Run(request);

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains("prlctl missing", fixture.Error.ToString(), StringComparison.Ordinal);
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
        Assert.Contains("prlctl stop 11111111-2222-3333-4444-555555555555", fixture.RecoveryAudit.Records[0].Command, StringComparison.Ordinal);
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
                return new ProcessResult(timedOut ? 1 : 255, [], Encoding.UTF8.GetBytes("PrlJob_GetResult: Invalid argument"), timedOut);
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
        Assert.Contains("/tmp/guest/run-001", cleanup.Arguments[2], StringComparison.Ordinal);
        Assert.Contains("/var/run/oc-fleet-ui-isolation/run-001", cleanup.Arguments[2], StringComparison.Ordinal);
        Assert.Contains("/tmp/oc-fleet-ui-tmp-run-001", cleanup.Arguments[2], StringComparison.Ordinal);
        Assert.Contains("/tmp/oc-fleet-ui-attest-run-001.log", cleanup.Arguments[2], StringComparison.Ordinal);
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
        const string selectedId = "11111111-2222-3333-4444-555555555555";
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
                && command.Arguments[2].Contains(staleRunId, StringComparison.Ordinal));
        Assert.True(cleanup.RetryTransient);
        Assert.Contains($"{customRoot}/{staleRunId}", cleanup.Arguments[2], StringComparison.Ordinal);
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
        const string selectedId = "11111111-2222-3333-4444-555555555555";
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
        const string selectedId = "11111111-2222-3333-4444-555555555555";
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
            (seen, _, _) => { fixture.SeenPolicies.Add(seen); return fixture.Driver; },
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

        return new ProcessResult(0, Encoding.UTF8.GetBytes("ok"), []);
    }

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
                ? new ProcessResult(255, [], Encoding.UTF8.GetBytes("PrlJob_GetRetCode: Invalid argument.\n"))
                : defaults(command);
        VmRunRequest request = fixture.Request(suite: "visual") with { Workspace = workspace.Root };

        // Act
        var exit = fixture.Build().Run(request);

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains(
            "command 'install dependencies' failed with exit 255: PrlJob_GetRetCode: Invalid argument.",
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
}
