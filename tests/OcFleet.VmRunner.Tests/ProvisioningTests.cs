using System.Diagnostics;
using System.Text;

namespace OcFleet.VmRunner.Tests;

public sealed class ProvisioningTests
{
    private static readonly string[] StepIds = ["non-root-sudo", "git", "node", "dotnet", "browser", "xcodegen"];

    private sealed class Fixture
    {
        public FakeVmDriver Driver { get; } = new();
        public FakeAuditLog Audit { get; } = new();
        public StringWriter Output { get; } = new();
        public StringWriter Error { get; } = new();
        public HashSet<string> Satisfied { get; } = [];
        public string User { get; set; } = "tester";

        public Fixture()
        {
            Driver.ExecuteHandler = command =>
            {
                if (command.Arguments is ["id", "-un"])
                {
                    return Ok(User + "\n");
                }

                return Satisfied.Contains(StepOf(command)) ? Ok("detail line\nsecond") : new ProcessResult(1, [], []);
            };
        }

        public GuestProvisioner Build() => new(Driver, Audit, "selected-clone", "run-1", Output, Error);

        public static string StepOf(ExecCommand command)
        {
            var text = string.Join(' ', command.Arguments);
            if (text.Contains("sudo -n true", StringComparison.Ordinal))
            {
                return "non-root-sudo";
            }

            if (text.Contains("--list-sdks", StringComparison.Ordinal))
            {
                return "dotnet";
            }

            if (text.Contains("process.versions", StringComparison.Ordinal))
            {
                return "node";
            }

            if (text.Contains("playwright", StringComparison.Ordinal))
            {
                return "browser";
            }

            if (text.Contains("xcodegen", StringComparison.Ordinal))
            {
                return "xcodegen";
            }

            return "git";
        }
    }

    private static ProcessResult Ok(string text) => new(0, Encoding.UTF8.GetBytes(text), []);

    // Test kind: state-based unit test over the provisioning catalog.
    [Fact]
    public void ProvisionCatalogExposesOnlyReadOnlyGuestProbes()
    {
        // Arrange
        var expected = StepIds;

        // Act
        var actual = ProvisionCatalog.Steps.Select(step => step.Id).ToArray();

        // Assert
        Assert.Equal(expected, actual);
        Assert.All(ProvisionCatalog.Steps, step => Assert.True(step.Probe.ReadOnlyProbe));
        Assert.All(ProvisionCatalog.Steps, step => Assert.False(step.Probe.AsRoot));
    }

    // Test kind: collaboration test with a fake driver.
    [Fact]
    public void SatisfiedProbesReportEveryStepAndNeverChangeTheGuest()
    {
        // Arrange
        var fixture = new Fixture();
        foreach (var id in StepIds)
        {
            fixture.Satisfied.Add(id);
        }

        // Act
        var exit = fixture.Build().Run();

        // Assert
        Assert.Equal(0, exit);
        Assert.Empty(fixture.Driver.RootExecutes);
        Assert.Equal(StepIds.Select(id => id + ":satisfied"), fixture.Audit.Records.Select(record => record.Action));
        Assert.All(fixture.Audit.Records, record => Assert.Equal("provision", record.Phase));
        Assert.Contains("provision: all steps satisfied", fixture.Output.ToString(), StringComparison.Ordinal);
        Assert.Contains("[ok] git: detail line", fixture.Output.ToString(), StringComparison.Ordinal);
        Assert.Equal(string.Empty, fixture.Error.ToString());
    }

    // Test kind: collaboration test with a fake driver.
    [Fact]
    public void MissingStepsAreAuditedAndFailWithoutGuestChanges()
    {
        // Arrange
        var fixture = new Fixture();

        // Act
        var exit = fixture.Build().Run();

        // Assert
        Assert.Equal(1, exit);
        Assert.Empty(fixture.Driver.RootExecutes);
        Assert.Equal(StepIds.Select(id => id + ":missing"), fixture.Audit.Records.Select(record => record.Action));
        Assert.All(fixture.Audit.Records, record => Assert.Equal("probe failed with exit 1", record.Failure));
        Assert.Contains("[missing] node:", fixture.Output.ToString(), StringComparison.Ordinal);
        Assert.Contains("6 missing step(s)", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.Contains("no guest changes were made", fixture.Error.ToString(), StringComparison.Ordinal);
    }

    // Test kind: collaboration test with a fake driver.
    [Fact]
    public void MixedProbesReportSatisfiedAndMissingStepsInOrder()
    {
        // Arrange
        var fixture = new Fixture();
        fixture.Satisfied.Add("git");
        fixture.Satisfied.Add("dotnet");

        // Act
        var exit = fixture.Build().Run();

        // Assert
        Assert.Equal(1, exit);
        Assert.Equal(
            ["non-root-sudo:missing", "git:satisfied", "node:missing", "dotnet:satisfied", "browser:missing", "xcodegen:missing"],
            fixture.Audit.Records.Select(record => record.Action));
        Assert.Contains("[ok] dotnet: detail line", fixture.Output.ToString(), StringComparison.Ordinal);
        Assert.Contains("4 missing step(s)", fixture.Error.ToString(), StringComparison.Ordinal);
    }

    // Test kind: collaboration test with a fake driver.
    [Fact]
    public void DetailFallsBackToTheSummaryWithoutProbeOutput()
    {
        // Arrange
        var fixture = new Fixture();
        foreach (var id in StepIds)
        {
            fixture.Satisfied.Add(id);
        }

        fixture.Driver.ExecuteHandler = command =>
            command.Arguments is ["id", "-un"] ? Ok("tester") : Ok("");

        // Act
        var exit = fixture.Build().Run();

        // Assert
        Assert.Equal(0, exit);
        Assert.Contains("[ok] git: git is installed", fixture.Output.ToString(), StringComparison.Ordinal);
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
        DriverUnavailableException error = Assert.Throws<DriverUnavailableException>(() => fixture.Build().Run());

        // Assert
        Assert.Contains("non-root", error.Message, StringComparison.Ordinal);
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
        DriverUnavailableException error = Assert.Throws<DriverUnavailableException>(() => fixture.Build().Run());

        // Assert
        Assert.Contains("non-root", error.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test over the catalog.
    [Fact]
    public void CatalogCommandsAreReadOnlyProbesWithNoInstallers()
    {
        // Arrange
        var text = string.Join('\n', ProvisionCatalog.Steps.Select(step => string.Join(' ', step.Probe.Arguments)));

        // Act
        var hasInstaller = text.Contains("apt-get", StringComparison.Ordinal)
            || text.Contains("curl ", StringComparison.Ordinal)
            || text.Contains("visudo", StringComparison.Ordinal)
            || text.Contains("sha256sum", StringComparison.Ordinal)
            || text.Contains("sha512sum", StringComparison.Ordinal);

        // Assert
        Assert.False(hasInstaller);
        Assert.DoesNotContain("--apply", text, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test over the non-root sudo probe.
    [Fact]
    public void NonRootSudoProbeUsesNonInteractiveSudo()
    {
        // Arrange
        ProvisionStep step = ProvisionCatalog.Steps.Single(candidate => candidate.Id == "non-root-sudo");

        // Act
        var script = step.Probe.Arguments[2];

        // Assert
        Assert.Contains("sudo -n true", script, StringComparison.Ordinal);
        Assert.Contains("id -u", script, StringComparison.Ordinal);
        Assert.False(step.Probe.AsRoot);
    }

    // Test kind: state-based unit test over the browser probe.
    [Fact]
    public void BrowserProbeChecksChromeDiscoveryAndPlaywrightWithoutInstallers()
    {
        // Arrange
        ProvisionStep step = ProvisionCatalog.Steps.Single(candidate => candidate.Id == "browser");

        // Act
        var script = step.Probe.Arguments[2];

        // Assert
        Assert.Contains("[ -f \"$c\" ] && [ -x \"$c\" ]", script, StringComparison.Ordinal);
        Assert.Contains("/Applications/Google Chrome.app/Contents/MacOS/Google Chrome", script, StringComparison.Ordinal);
        Assert.Contains("/usr/bin/chromium", script, StringComparison.Ordinal);
        Assert.Contains("$r/playwright", script, StringComparison.Ordinal);
        Assert.DoesNotContain("apt-get", script, StringComparison.Ordinal);
        Assert.DoesNotContain("command -v", script, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test over the node probe text.
    [Fact]
    public void NodeProbeChecksNpmStartupAndDerivesTheMinimumFromTheSharedRequirement()
    {
        // Arrange
        ProvisionStep step = ProvisionCatalog.Steps.Single(item => item.Id == "node");
        var minimum = System.Version.Parse(ProvisionCatalog.RequiredNodeVersion);
        var threshold = $"a>{minimum.Major}||(a==={minimum.Major}&&b>={minimum.Minor})";

        // Act
        var probe = step.Probe.Arguments[2];

        // Assert
        Assert.Contains(threshold, probe, StringComparison.Ordinal);
        Assert.Contains("npm --version", probe, StringComparison.Ordinal);
        Assert.Contains("npm root --global", probe, StringComparison.Ordinal);
        Assert.Contains("--experimental-strip-types", probe, StringComparison.Ordinal);
        Assert.DoesNotContain("npm ls", probe, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test over the dotnet probe text.
    [Fact]
    public void DotnetProbePinsTheExactSdk()
    {
        // Arrange
        ProvisionStep step = ProvisionCatalog.Steps.Single(item => item.Id == "dotnet");

        // Act
        var probe = step.Probe.Arguments[2];

        // Assert
        Assert.Contains(ProvisionCatalog.RequiredDotnetVersion, probe, StringComparison.Ordinal);
        Assert.Contains("--list-sdks", probe, StringComparison.Ordinal);
        Assert.DoesNotContain("dotnet-install", probe, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test over the xcodegen probe text.
    [Fact]
    public void XcodegenProbeChecksTheToolVersion()
    {
        // Arrange
        ProvisionStep step = ProvisionCatalog.Steps.Single(item => item.Id == "xcodegen");

        // Act
        var probe = step.Probe.Arguments[2];

        // Assert
        Assert.Contains("command -v xcodegen", probe, StringComparison.Ordinal);
        Assert.Contains("xcodegen --version", probe, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test of the single Node requirement shared by probe and preflight.
    [Theory]
    [InlineData("v26.4.0", true)]
    [InlineData("v26.15.1\n", true)]
    [InlineData("v27.0.0-alpha.0.5.0", true)]
    [InlineData("v26.3.9", false)]
    [InlineData("v22.22.1", false)]
    [InlineData("v26", false)]
    [InlineData("ok", false)]
    [InlineData("", false)]
    public void NodeSatisfiesComparesAgainstTheRequiredVersion(string reported, bool expected)
    {
        // Arrange
        // Act
        var satisfied = ProvisionCatalog.NodeSatisfies(reported);

        // Assert
        Assert.Equal(expected, satisfied);
    }

    // Test kind: state-based unit test over the catalog version.
    [Fact]
    public void CatalogVersionReflectsTheRevisedPrerequisites()
    {
        // Arrange
        const int expected = 7;

        // Act
        const int version = ProvisionCatalog.Version;

        // Assert
        Assert.Equal(expected, version);
    }

    // Test kind: contract test running the node probe through an explicit shell with stand-in tools.
    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void NodeProbeRejectsANodeWithoutTypeScriptSupport()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        var tools = new Dictionary<string, string>
        {
            ["npm"] = "echo 10.0.0\n",
            ["npx"] = "echo 10.0.0\n",
            ["node"] = "case \"$*\" in *--experimental-strip-types*) echo 'ERR_NO_TYPESCRIPT' >&2; exit 1;; esac\nexit 0\n",
        };

        // Act
        var exitCode = RunNodeProbe(tools);

        // Assert
        Assert.NotEqual(0, exitCode);
    }

    // Test kind: contract test running the node probe through an explicit shell with stand-in tools.
    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void NodeProbePassesWithHealthyTools()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        var tools = new Dictionary<string, string>
        {
            ["npx"] = "exit 0\n",
            ["node"] = "exit 0\n",
            ["npm"] = "echo 10.0.0\n",
        };

        // Act
        var exitCode = RunNodeProbe(tools);

        // Assert
        Assert.Equal(0, exitCode);
    }

    private static int RunNodeProbe(IReadOnlyDictionary<string, string> tools)
    {
        var dir = Directory.CreateTempSubdirectory("oc-fleet-node-").FullName;
        try
        {
            var prelude = new StringBuilder();
            prelude.Append("command() { [ \"$1\" = -v ] && [ -f \"$FIXTURE_DIR/$2\" ] && echo \"$FIXTURE_DIR/$2\"; };");
            foreach (KeyValuePair<string, string> tool in tools)
            {
                File.WriteAllText(Path.Combine(dir, tool.Key), tool.Value);
                prelude.Append(tool.Key).Append("() { /bin/sh \"$FIXTURE_DIR/").Append(tool.Key).Append("\" \"$@\"; };");
            }

            var probe = ProvisionCatalog.Steps.Single(step => step.Id == "node").Probe.Arguments[2];
            var start = new ProcessStartInfo("/bin/sh") { RedirectStandardOutput = true, RedirectStandardError = true };
            start.Environment["FIXTURE_DIR"] = dir;
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add(prelude + probe);
            using Process process = Process.Start(start)
                ?? throw new InvalidOperationException("The probe shell process did not start.");
            process.StandardOutput.ReadToEnd();
            process.StandardError.ReadToEnd();
            process.WaitForExit();
            return process.ExitCode;
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // Test kind: state-based unit test for service gate order.
    [Fact]
    public void ServiceRunsPolicyCheckIsolationAndRunningStateBeforeAnyGuestCall()
    {
        // Arrange
        var driver = new FakeVmDriver { State = VmPowerState.Running };
        var audit = new FakeAuditLog();
        VmRunnerService service = BuildService(driver, audit, PolicyResult.Success(Policy()));

        // Act
        var exit = service.Provision(new VmProvisionRequest("/root"));

        // Assert
        Assert.Equal(0, exit);
        Assert.Equal(["check", "verify-isolation", "query-state"], driver.Operations.Take(3));
        Assert.DoesNotContain("start", driver.Operations);
        Assert.All(audit.Records, record => Assert.Equal("selected-clone", record.Vm));
    }

    // Test kind: state-based unit test for service gate order.
    [Fact]
    public void ServiceRefusesProvisioningAStoppedCloneWithoutBootingIt()
    {
        // Arrange
        var driver = new FakeVmDriver { State = VmPowerState.Stopped };
        VmRunnerService service = BuildService(driver, new FakeAuditLog(), PolicyResult.Success(Policy()));

        // Act
        DriverUnavailableException error = Assert.Throws<DriverUnavailableException>(() => service.Provision(new VmProvisionRequest("/root")));

        // Assert
        Assert.Contains("requires the selected clone to be running", error.Message, StringComparison.Ordinal);
        Assert.Contains("run --keep", error.Message, StringComparison.Ordinal);
        Assert.Equal(["check", "verify-isolation", "query-state"], driver.Operations);
    }

    // Test kind: state-based unit test for ownership refusal before any guest probe.
    [Fact]
    public void ServiceRefusesProvisioningARunningCloneWithoutOwnershipReceipt()
    {
        // Arrange
        var driver = new FakeVmDriver { State = VmPowerState.Running, HasOwnedCloneValue = false };
        VmRunnerService service = BuildService(driver, new FakeAuditLog(), PolicyResult.Success(Policy()));

        // Act
        DriverUnavailableException error = Assert.Throws<DriverUnavailableException>(() => service.Provision(new VmProvisionRequest("/root")));

        // Assert
        Assert.Contains("no local ownership receipt", error.Message, StringComparison.Ordinal);
        Assert.Equal(["check", "verify-isolation", "query-state"], driver.Operations);
        Assert.Empty(driver.Executes);
    }

    // Test kind: state-based unit test for service gate order.
    [Fact]
    public void ServiceDeniedPolicyMakesZeroDriverCalls()
    {
        // Arrange
        var driver = new FakeVmDriver();
        VmRunnerService service = BuildService(driver, new FakeAuditLog(), PolicyResult.Denied("no policy"));

        // Act
        PolicyDeniedException error = Assert.Throws<PolicyDeniedException>(() => service.Provision(new VmProvisionRequest("/root")));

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
        VmRunnerService service = BuildService(driver, new FakeAuditLog(), PolicyResult.Success(Policy()));

        // Act
        DriverUnavailableException error = Assert.Throws<DriverUnavailableException>(() => service.Provision(new VmProvisionRequest("/root")));

        // Assert
        Assert.Contains("not isolated", error.Message, StringComparison.Ordinal);
        Assert.Equal(["check", "verify-isolation"], driver.Operations);
    }

    private static VmPolicy Policy() =>
        new("tart", "selected-clone", "ui-test-base", ["selected-clone", "a", "b"]);

    private static VmRunnerService BuildService(FakeVmDriver driver, FakeAuditLog audit, PolicyResult policy)
    {
        driver.ExecuteHandler = command =>
            command.Arguments is ["id", "-un"] ? Ok("tester") : Ok("fine");
        return new VmRunnerService(
            new PolicyGuard(new FakePolicyStore(policy)),
            (_, _, _, _) => driver,
            _ => audit,
            new FakeRunLock(),
            new FakeRunIdSource(),
            new FakeWaiter(),
            new StringWriter(),
            new StringWriter());
    }
}
