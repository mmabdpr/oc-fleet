using System.Text;

namespace OcFleet.VmRunner.Tests;

public sealed class ProvisioningTests
{
    private static readonly string[] StepIds = ["privileged-user", "git", "node", "browser"];

    private sealed class Fixture
    {
        public FakeVmDriver Driver { get; } = new();
        public FakeAuditLog Audit { get; } = new();
        public StringWriter Output { get; } = new();
        public StringWriter Error { get; } = new();
        public HashSet<string> Installed { get; } = [];
        public string User { get; set; } = "tester";

        public Fixture()
        {
            Driver.ExecuteHandler = command => Probe(command);
            Driver.RootHandler = command =>
            {
                Installed.Add(StepOf(command));
                return Ok("");
            };
        }

        public GuestProvisioner Build() => new(Driver, Audit, "selected-vm", "run-1", Output, Error);

        public static string StepOf(ExecCommand command)
        {
            var text = string.Join(' ', command.Arguments);
            if (command.AsRoot || text.Contains("sudoers", StringComparison.Ordinal))
            {
                return "privileged-user";
            }

            if (text.Contains("nodejs", StringComparison.Ordinal) || text.Contains("process.versions", StringComparison.Ordinal))
            {
                return "node";
            }

            return text.Contains("chromium", StringComparison.Ordinal) ? "browser" : "git";
        }

        private ProcessResult Probe(ExecCommand command)
        {
            if (command.Arguments is ["id", "-un"])
            {
                return Ok(User + "\n");
            }

            return Installed.Contains(StepOf(command)) ? Ok("detail line\nsecond") : new ProcessResult(1, [], []);
        }
    }

    private static ProcessResult Ok(string text) => new(0, Encoding.UTF8.GetBytes(text), []);

    // Test kind: collaboration test with a fake driver.
    [Fact]
    public void PlanProbesEveryStepInOrderAndNeverWritesToTheGuest()
    {
        // Arrange
        var fixture = new Fixture();

        // Act
        var exit = fixture.Build().Run(apply: false);

        // Assert
        Assert.Equal(0, exit);
        Assert.Empty(fixture.Driver.RootExecutes);
        Assert.Equal(StepIds, ProvisionCatalog.Steps.Select(step => step.Id));
        Assert.Equal(StepIds.Select(id => id + ":planned"), fixture.Audit.Records.Select(record => record.Action));
        Assert.Contains("4 step(s) would run", fixture.Output.ToString(), StringComparison.Ordinal);
        Assert.Contains("[plan] node: missing", fixture.Output.ToString(), StringComparison.Ordinal);
    }

    // Test kind: collaboration test with a fake driver.
    [Fact]
    public void ApplyRunsRootActionsThenReprobesAndAuditsEachStep()
    {
        // Arrange
        var fixture = new Fixture();

        // Act
        var exit = fixture.Build().Run(apply: true);

        // Assert
        Assert.Equal(0, exit);
        Assert.Equal(StepIds, fixture.Driver.RootExecutes.Select(Fixture.StepOf));
        Assert.Equal(StepIds.Select(id => id + ":installed"), fixture.Audit.Records.Select(record => record.Action));
        Assert.All(fixture.Audit.Records, record => Assert.Equal("provision", record.Phase));
        Assert.Contains("provision apply: all steps satisfied", fixture.Output.ToString(), StringComparison.Ordinal);
        Assert.Contains("[done] git: detail line", fixture.Output.ToString(), StringComparison.Ordinal);
    }

    // Test kind: collaboration test with a fake driver.
    [Fact]
    public void ApplySkipsSatisfiedStepsWithoutRootExecution()
    {
        // Arrange
        var fixture = new Fixture();
        foreach (var id in StepIds)
        {
            fixture.Installed.Add(id);
        }

        // Act
        var exit = fixture.Build().Run(apply: true);

        // Assert
        Assert.Equal(0, exit);
        Assert.Empty(fixture.Driver.RootExecutes);
        Assert.Equal(StepIds.Select(id => id + ":satisfied"), fixture.Audit.Records.Select(record => record.Action));
    }

    // Test kind: collaboration test with a fake driver.
    [Fact]
    public void PlanReportsSatisfiedStepsAndFallsBackToTheSummaryWithoutProbeOutput()
    {
        // Arrange
        var fixture = new Fixture();
        fixture.Driver.ExecuteHandler = command => command.Arguments is ["id", "-un"] ? Ok("tester") : Ok("");

        // Act
        var exit = fixture.Build().Run(apply: false);

        // Assert
        Assert.Equal(0, exit);
        Assert.Contains("[ok] git: git is installed", fixture.Output.ToString(), StringComparison.Ordinal);
        Assert.Contains("0 step(s) would run", fixture.Output.ToString(), StringComparison.Ordinal);
    }

    // Test kind: collaboration test with a fake driver.
    [Fact]
    public void ApplyStopsAndAuditsFailureWhenTheRootActionFails()
    {
        // Arrange
        var fixture = new Fixture();
        fixture.Driver.RootHandler = _ => new ProcessResult(100, [], Encoding.UTF8.GetBytes("password=hunter2 boom"));

        // Act
        var exit = fixture.Build().Run(apply: true);

        // Assert
        Assert.Equal(1, exit);
        Assert.Single(fixture.Driver.RootExecutes);
        var record = Assert.Single(fixture.Audit.Records);
        Assert.Equal("privileged-user:failed", record.Action);
        Assert.Equal("action failed with exit 100", record.Failure);
        Assert.DoesNotContain("hunter2", record.Output, StringComparison.Ordinal);
        Assert.Contains("provision step 'privileged-user' failed", fixture.Error.ToString(), StringComparison.Ordinal);
    }

    // Test kind: collaboration test with a fake driver.
    [Fact]
    public void ApplyFailsWhenTheReprobeStillFailsAfterTheAction()
    {
        // Arrange
        var fixture = new Fixture();
        fixture.Driver.RootHandler = _ => Ok("");

        // Act
        var exit = fixture.Build().Run(apply: true);

        // Assert
        Assert.Equal(1, exit);
        var record = Assert.Single(fixture.Audit.Records);
        Assert.Equal("privileged-user:failed", record.Action);
        Assert.Equal("re-probe still fails after the action", record.Failure);
    }

    // Test kind: collaboration test with a fake driver.
    [Theory]
    [InlineData("root")]
    [InlineData("Bad User")]
    [InlineData("")]
    public void RunRefusesAGuestUserThatIsRootOrMalformedBeforeAnyStep(string user)
    {
        // Arrange
        var fixture = new Fixture { User = user };

        // Act
        var error = Assert.Throws<DriverUnavailableException>(() => fixture.Build().Run(apply: true));

        // Assert
        Assert.Contains("non-root", error.Message, StringComparison.Ordinal);
        Assert.Empty(fixture.Driver.RootExecutes);
        Assert.Empty(fixture.Audit.Records);
    }

    // Test kind: collaboration test with a fake driver.
    [Fact]
    public void RunRefusesWhenTheUserLookupFails()
    {
        // Arrange
        var fixture = new Fixture();
        fixture.Driver.ExecuteHandler = _ => new ProcessResult(1, Encoding.UTF8.GetBytes("tester"), []);

        // Act
        var error = Assert.Throws<DriverUnavailableException>(() => fixture.Build().Run(apply: true));

        // Assert
        Assert.Contains("non-root", error.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test over the catalog.
    [Fact]
    public void CatalogCommandsPassTheUserOnlyAsAPositionalArgumentAndNeverUseSudoOrNetworkPipes()
    {
        // Arrange
        var steps = ProvisionCatalog.Steps;

        // Act
        var actions = steps.Select(step => step.Action("tester")).ToArray();
        var text = string.Join('\n', actions.Select(action => string.Join(' ', action.Arguments)));

        // Assert
        Assert.Equal(["tester"], actions[0].Arguments.Skip(4));
        Assert.DoesNotContain("tester", string.Join(' ', actions[0].Arguments.Take(4)), StringComparison.Ordinal);
        Assert.False(StaticGuardrailTests.ContainsSudoCommand(text));
        Assert.DoesNotContain("| sh", text, StringComparison.Ordinal);
        Assert.True(steps[0].Probe.AsRoot);
        Assert.All(actions, action => Assert.False(action.AsRoot));
    }

    // Test kind: state-based unit test over the privileged-user action.
    [Fact]
    public void PrivilegeActionInstallsSudoBeforeValidatingSudoersAndGuardsOnVisudo()
    {
        // Arrange
        var step = ProvisionCatalog.Steps.Single(candidate => candidate.Id == "privileged-user");

        // Act
        var script = step.Action("tester").Arguments[2];

        // Assert
        var guard = script.IndexOf("command -v visudo", StringComparison.Ordinal);
        var install = script.IndexOf("apt-get install -y --no-install-recommends sudo", StringComparison.Ordinal);
        var validate = script.IndexOf("visudo -cf", StringComparison.Ordinal);
        Assert.InRange(guard, 0, install - 1);
        Assert.InRange(install, guard + 1, validate - 1);
        Assert.Contains("apt-get update &&", script, StringComparison.Ordinal);
        Assert.Contains("apt-get is unavailable", script, StringComparison.Ordinal);
        Assert.Contains(">&2; exit 1", script, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test over the browser probe.
    [Fact]
    public void BrowserProbeIsReadOnlyAndHonorsOverridesBeforeFixedPaths()
    {
        // Arrange
        var step = ProvisionCatalog.Steps.Single(candidate => candidate.Id == "browser");

        // Act
        var probe = step.Probe;

        // Assert
        Assert.False(probe.AsRoot);
        Assert.Contains("[ -f \"$c\" ] && [ -x \"$c\" ]", probe.Arguments[2], StringComparison.Ordinal);
        Assert.DoesNotContain("apt-get", probe.Arguments[2], StringComparison.Ordinal);
    }

    // Test kind: contract test running the probe through an explicit shell (system boundary: POSIX sh test semantics; the runner targets macOS and Linux hosts only).
    [Theory]
    [InlineData("directory")]
    [InlineData("plain-file")]
    [InlineData("missing")]
    [InlineData("relative")]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void BrowserProbeSkipsAnInvalidOverrideAndSelectsTheNextExecutableFile(string invalid)
    {
        // The fixture needs POSIX file modes and /bin/sh; skip before any setup on Windows.
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        var dir = Directory.CreateTempSubdirectory("oc-fleet-probe-").FullName;
        try
        {
            var first = Path.Combine(dir, "first");
            if (invalid == "directory") Directory.CreateDirectory(first);
            if (invalid == "plain-file") File.WriteAllText(first, "x");
            if (invalid == "relative")
            {
                // A relative override that would be executable from the probe's working directory must still be rejected.
                File.WriteAllText(first, "x");
                File.SetUnixFileMode(first, UnixFileMode.UserRead | UnixFileMode.UserExecute);
                first = "first";
            }

            var valid = Path.Combine(dir, "valid");
            File.WriteAllText(valid, "x");
            File.SetUnixFileMode(valid, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            var probe = ProvisionCatalog.Steps.Single(step => step.Id == "browser").Probe.Arguments[2];
            var start = new System.Diagnostics.ProcessStartInfo("/bin/sh") { RedirectStandardOutput = true, WorkingDirectory = dir };
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add(probe);
            start.Environment["OPENCODE_GUI_BROWSER"] = first;
            start.Environment["CHROME_PATH"] = valid;

            // Act
            using var process = System.Diagnostics.Process.Start(start)
                ?? throw new InvalidOperationException("The probe shell process did not start.");
            var output = process.StandardOutput.ReadToEnd().Trim();
            process.WaitForExit();

            // Assert
            Assert.Equal(valid, output);
            Assert.Equal(0, process.ExitCode);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // Test kind: contract test running the node probe through a real shell with a stand-in node that
    // lacks TypeScript support (the distribution build failure that stopped the isolation agent).
    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void NodeProbeRejectsANodeWithoutTypeScriptSupport()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        var dir = Directory.CreateTempSubdirectory("oc-fleet-node-").FullName;
        try
        {
            var bin = Path.Combine(dir, "bin");
            Directory.CreateDirectory(bin);
            foreach (var tool in new[] { "npm", "npx" })
            {
                File.WriteAllText(Path.Combine(bin, tool), "#!/bin/sh\necho 10.0.0\n");
                File.SetUnixFileMode(Path.Combine(bin, tool), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            // A node that reports a new enough version but fails on any TypeScript file.
            File.WriteAllText(
                Path.Combine(bin, "node"),
                "#!/bin/sh\ncase \"$*\" in *--experimental-strip-types*) echo 'ERR_NO_TYPESCRIPT' >&2; exit 1;; esac\nexit 0\n");
            File.SetUnixFileMode(Path.Combine(bin, "node"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var probe = ProvisionCatalog.Steps.Single(step => step.Id == "node").Probe.Arguments[2];
            var start = new System.Diagnostics.ProcessStartInfo("/bin/sh") { RedirectStandardOutput = true, RedirectStandardError = true };
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add(probe);
            start.Environment["PATH"] = bin + ":/usr/bin:/bin";

            // Act
            using var process = System.Diagnostics.Process.Start(start)
                ?? throw new InvalidOperationException("The probe shell process did not start.");
            process.StandardOutput.ReadToEnd();
            process.StandardError.ReadToEnd();
            process.WaitForExit();

            // Assert
            Assert.NotEqual(0, process.ExitCode);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // Test kind: state-based unit test over the node action text.
    [Fact]
    public void NodeActionInstallsAChecksumVerifiedOfficialBuildWithTypeScriptSupport()
    {
        // Arrange
        var step = ProvisionCatalog.Steps.Single(item => item.Id == "node");

        // Act
        var script = step.Action("tester").Arguments[2];

        // Assert
        Assert.Contains("https://nodejs.org/dist/v", script, StringComparison.Ordinal);
        Assert.Contains("sha256sum -c", script, StringComparison.Ordinal);
        Assert.Contains("/usr/local", script, StringComparison.Ordinal);
        Assert.DoesNotContain("apt-get install -y --no-install-recommends nodejs", script, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test over the catalog version.
    [Fact]
    public void CatalogVersionReflectsTheRevisedPrerequisites()
    {
        // Arrange
        var expected = 3;

        // Act
        var version = ProvisionCatalog.Version;

        // Assert
        Assert.Equal(expected, version);
    }

    // Test kind: state-based unit test for service gate order.
    [Fact]
    public void ServiceRunsPolicyCheckAndIsolationBeforeAnyGuestCall()
    {
        // Arrange
        var driver = new FakeVmDriver();
        var audit = new FakeAuditLog();
        var service = BuildService(driver, audit, PolicyResult.Success(Policy()));

        // Act
        var exit = service.Provision(new VmProvisionRequest("/root", Apply: false));

        // Assert
        Assert.Equal(0, exit);
        Assert.Equal(["check", "verify-isolation", "exec"], driver.Operations.Take(3));
    }

    // Test kind: state-based unit test for service gate order.
    [Fact]
    public void ServiceDeniedPolicyMakesZeroDriverCalls()
    {
        // Arrange
        var driver = new FakeVmDriver();
        var service = BuildService(driver, new FakeAuditLog(), PolicyResult.Denied("no policy"));

        // Act
        var error = Assert.Throws<PolicyDeniedException>(() => service.Provision(new VmProvisionRequest("/root", Apply: true)));

        // Assert
        Assert.Contains("no policy", error.Message, StringComparison.Ordinal);
        Assert.Empty(driver.Operations);
    }

    // Test kind: state-based unit test for service gate order.
    [Fact]
    public void ServiceFailedIsolationMakesNoGuestCalls()
    {
        // Arrange
        var driver = new FakeVmDriver { VerifyIsolationError = new DriverUnavailableException("not isolated") };
        var service = BuildService(driver, new FakeAuditLog(), PolicyResult.Success(Policy()));

        // Act
        var error = Assert.Throws<DriverUnavailableException>(() => service.Provision(new VmProvisionRequest("/root", Apply: true)));

        // Assert
        Assert.Contains("not isolated", error.Message, StringComparison.Ordinal);
        Assert.Equal(["check", "verify-isolation"], driver.Operations);
    }

    private static VmPolicy Policy() =>
        new("parallels", "selected-vm", "11111111-2222-3333-4444-555555555555", ["selected-vm", "a", "b"]);

    private static VmRunnerService BuildService(FakeVmDriver driver, FakeAuditLog audit, PolicyResult policy)
    {
        driver.ExecuteHandler = command =>
            command.Arguments is ["id", "-un"] ? Ok("tester") : Ok("fine");
        return new VmRunnerService(
            new PolicyGuard(new FakePolicyStore(policy)),
            (_, _, _) => driver,
            _ => audit,
            new FakeRunLock(),
            new FakeRunIdSource(),
            new FakeWaiter(),
            new StringWriter(),
            new StringWriter());
    }
}
