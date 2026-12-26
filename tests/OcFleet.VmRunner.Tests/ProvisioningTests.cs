using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace OcFleet.VmRunner.Tests;

public sealed class ProvisioningTests
{
    private static readonly string[] StepIds = ["privileged-user", "git", "node", "dotnet", "browser"];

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

            if (text.Contains("--list-sdks", StringComparison.Ordinal) || text.Contains("builds.dotnet.microsoft.com", StringComparison.Ordinal))
            {
                return "dotnet";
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
        Assert.Contains("5 step(s) would run", fixture.Output.ToString(), StringComparison.Ordinal);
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
        AuditRecord record = Assert.Single(fixture.Audit.Records);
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
        AuditRecord record = Assert.Single(fixture.Audit.Records);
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
        DriverUnavailableException error = Assert.Throws<DriverUnavailableException>(() => fixture.Build().Run(apply: true));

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
        DriverUnavailableException error = Assert.Throws<DriverUnavailableException>(() => fixture.Build().Run(apply: true));

        // Assert
        Assert.Contains("non-root", error.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test over the catalog.
    [Fact]
    public void CatalogCommandsPassTheUserOnlyAsAPositionalArgumentAndNeverUseSudoOrNetworkPipes()
    {
        // Arrange
        IReadOnlyList<ProvisionStep> steps = ProvisionCatalog.Steps;

        // Act
        ExecCommand[] actions = steps.Select(step => step.Action("tester")).ToArray();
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
        ProvisionStep step = ProvisionCatalog.Steps.Single(candidate => candidate.Id == "privileged-user");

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
        ProvisionStep step = ProvisionCatalog.Steps.Single(candidate => candidate.Id == "browser");

        // Act
        ExecCommand probe = step.Probe;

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
            using Process process = System.Diagnostics.Process.Start(start)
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

    // Runs the generated probe through an explicit /bin/sh. Fixture tools are non-executable files: the probe's
    // command discovery is answered from the fixture directory and each tool call is routed through /bin/sh,
    // so nothing depends on the executable bit or an exec-capable temporary filesystem.
    private static int RunNodeProbe(IReadOnlyDictionary<string, string> tools)
    {
        var dir = Directory.CreateTempSubdirectory("oc-fleet-node-").FullName;
        try
        {
            // The fixture directory reaches the shell only through the process environment.
            var prelude = new StringBuilder();
            prelude.Append("command() { [ \"$1\" = -v ] && [ -f \"$FIXTURE_DIR/$2\" ] && echo \"$FIXTURE_DIR/$2\"; };");
            foreach (KeyValuePair<string, string> tool in tools)
            {
                File.WriteAllText(Path.Combine(dir, tool.Key), tool.Value);
                prelude.Append(tool.Key).Append("() { /bin/sh \"$FIXTURE_DIR/").Append(tool.Key).Append("\" \"$@\"; };");
            }

            var probe = ProvisionCatalog.Steps.Single(step => step.Id == "node").Probe.Arguments[2];
            var start = new System.Diagnostics.ProcessStartInfo("/bin/sh") { RedirectStandardOutput = true, RedirectStandardError = true };
            start.Environment["FIXTURE_DIR"] = dir;
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add(prelude + probe);
            using Process process = System.Diagnostics.Process.Start(start)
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

    // Test kind: true external-boundary integration (generated probe through /bin/sh) with a stand-in node that
    // reports a new enough version but lacks TypeScript support (the distribution build failure).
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

    // Test kind: true external-boundary integration (generated probe through /bin/sh) with a stand-in npm that
    // rejects the global listing (an extraneous global package) but starts and loads commands normally.
    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void NodeProbePassesWhenAGlobalPackageIsExtraneous()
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
            ["npm"] = "case \"$1\" in ls) exit 1;; esac\necho 10.0.0\n",
        };

        // Act
        var exitCode = RunNodeProbe(tools);

        // Assert
        Assert.Equal(0, exitCode);
    }

    // Test kind: true external-boundary integration; a broken npm must fail the probe so the guest re-provisions.
    [Theory]
    [InlineData("--version")]
    [InlineData("root")]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void NodeProbeFailsWhenNpmCannotStartOrLoad(string failingSubcommand)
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
            ["npm"] = $"case \"$1\" in {failingSubcommand}) exit 1;; esac\necho 10.0.0\n",
        };

        // Act
        var exitCode = RunNodeProbe(tools);

        // Assert
        Assert.NotEqual(0, exitCode);
    }

    // Test kind: true external-boundary integration; a guest missing npm or npx must fail the probe.
    [Theory]
    [InlineData("npm")]
    [InlineData("npx")]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void NodeProbeFailsWhenNpmOrNpxIsMissing(string missing)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        var tools = new Dictionary<string, string>
        {
            ["npm"] = "echo 10.0.0\n",
            ["npx"] = "exit 0\n",
            ["node"] = "exit 0\n",
        };
        tools.Remove(missing);

        // Act
        var exitCode = RunNodeProbe(tools);

        // Assert
        Assert.NotEqual(0, exitCode);
    }

    // Test kind: state-based unit test; the install pin must satisfy the shared minimum and be interpolated.
    [Fact]
    public void NodeInstallPinSatisfiesTheSharedMinimum()
    {
        // Arrange
        var minimum = System.Version.Parse(ProvisionCatalog.RequiredNodeVersion);
        var pin = System.Version.Parse(ProvisionCatalog.InstalledNodeVersion);

        // Act
        var satisfied = pin >= minimum;

        // Assert
        Assert.True(satisfied);
    }

    // Test kind: state-based unit test of the single Node requirement shared by probe, install, and preflight.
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

    // Test kind: state-based unit test; the old npm tree is removed before extraction so versions never mix.
    [Fact]
    public void NodeActionReplacesTheOldNpmTreeBeforeExtracting()
    {
        // Arrange
        ProvisionStep step = ProvisionCatalog.Steps.Single(item => item.Id == "node");

        // Act
        var script = step.Action("tester").Arguments[2];

        // Assert
        var removal = script.IndexOf("rm -rf /usr/local/lib/node_modules/npm", StringComparison.Ordinal);
        Assert.True(removal >= 0);
        Assert.True(removal < script.IndexOf("tar -xJf", StringComparison.Ordinal));
    }

    // Test kind: contract test over the generated node probe text: npm startup checks and the shared minimum.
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
        Assert.DoesNotContain("npm ls", probe, StringComparison.Ordinal);
    }

    // Test kind: contract test over the node install action text.
    [Fact]
    public void NodeInstallActionEmitsTheSharedInstallPin()
    {
        // Arrange
        ProvisionStep step = ProvisionCatalog.Steps.Single(item => item.Id == "node");

        // Act
        var action = step.Action("tester").Arguments[2];

        // Assert
        Assert.Contains($"v={ProvisionCatalog.InstalledNodeVersion};", action, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test over the node action text.
    [Fact]
    public void NodeActionInstallsAChecksumVerifiedOfficialBuildWithTypeScriptSupport()
    {
        // Arrange
        ProvisionStep step = ProvisionCatalog.Steps.Single(item => item.Id == "node");

        // Act
        var script = step.Action("tester").Arguments[2];

        // Assert
        Assert.Contains("https://nodejs.org/dist/v", script, StringComparison.Ordinal);
        Assert.Contains("sha256sum -c", script, StringComparison.Ordinal);
        Assert.Contains("/usr/local", script, StringComparison.Ordinal);
        Assert.DoesNotContain("apt-get install -y --no-install-recommends nodejs", script, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test over the dotnet action text.
    [Fact]
    public void DotnetActionVerifiesAPinnedChecksumBeforeExtractingAndInstallsAtomically()
    {
        // Arrange
        ProvisionStep step = ProvisionCatalog.Steps.Single(item => item.Id == "dotnet");

        // Act
        var script = step.Action("tester").Arguments[2];

        // Assert
        Assert.Contains("https://builds.dotnet.microsoft.com/dotnet/Sdk/$v/", script, StringComparison.Ordinal);
        Assert.Contains("v=11.0.101;", script, StringComparison.Ordinal);
        Assert.Contains("295c0ef8402bc44557afca3ec502aae5cff0fd3b0311e3aa617b15b04d5346bec039012c109fc27f116ab4db2b96f3af0846d72b38dfc5fd7d1aa2c0fc2d6c06", script, StringComparison.Ordinal);
        Assert.Contains("cb8d2352cd729ecfdbf77df0f4fcd35304913bf4a6ad446c07a83b88190a51ec95a643372deca51e5d5ae24a7e539f347daefb7f8b3a20daf7c84d7d6847de7e", script, StringComparison.Ordinal);
        var verify = script.IndexOf("sha512sum -c", StringComparison.Ordinal);
        var extract = script.IndexOf("tar -xzf", StringComparison.Ordinal);
        var move = script.IndexOf("mv \"$st\" /opt/oc-fleet/dotnet", StringComparison.Ordinal);
        Assert.InRange(verify, 0, extract - 1);
        Assert.InRange(move, extract + 1, script.Length);
        Assert.Contains("ln -sfn /opt/oc-fleet/dotnet/dotnet /usr/local/bin/dotnet", script, StringComparison.Ordinal);
        Assert.Contains("trap ", script, StringComparison.Ordinal);
        Assert.Contains("chmod 755 /opt/oc-fleet;", script, StringComparison.Ordinal);
        Assert.Contains("chmod -R go+rX \"$st\"", script, StringComparison.Ordinal);
        Assert.Contains("libicu-dev", script, StringComparison.Ordinal);
        Assert.Contains("unsupported architecture", script, StringComparison.Ordinal);
        Assert.DoesNotContain("dotnet-install", script, StringComparison.Ordinal);
        Assert.DoesNotContain("| sh", script, StringComparison.Ordinal);
        Assert.DoesNotContain("| bash", script, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test over the dotnet probe and the catalog guardrail.
    [Fact]
    public void EveryProbeIsReadOnlyAndNoActionRunsAsRootThroughTheCommandFlag()
    {
        // Arrange
        IReadOnlyList<ProvisionStep> steps = ProvisionCatalog.Steps;

        // Act
        ExecCommand[] probes = steps.Select(step => step.Probe).ToArray();

        // Assert
        Assert.All(probes, probe => Assert.True(probe.ReadOnlyProbe));
        Assert.DoesNotContain("apt-get", ProvisionCatalog.Steps.Single(step => step.Id == "dotnet").Probe.Arguments[2], StringComparison.Ordinal);
    }

    // Test kind: contract test running the dotnet probe through a real shell with a stand-in dotnet
    // (system boundary: POSIX sh and awk semantics; the runner targets macOS and Linux hosts only).
    [Theory]
    [InlineData("10.0.405 [/x]", 1)]
    [InlineData("11.0.100 [/x]", 1)]
    [InlineData("11.0.200 [/x]", 1)]
    [InlineData("12.0.100 [/x]", 1)]
    [InlineData("11.0.101-preview.1.1 [/x]", 1)]
    [InlineData("11.0.101 [/x]", 0)]
    [InlineData("11.0.1010 [/x]", 1)]
    [InlineData("10.0.405 [/x]\n11.0.101 [/x]", 0)]
    [InlineData("", 1)]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void DotnetProbeAcceptsOnlyTheExactPinnedSdk(string sdks, int expectedExit)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        var dir = Directory.CreateTempSubdirectory("oc-fleet-dotnet-").FullName;
        try
        {
            var bin = Path.Combine(dir, "bin");
            Directory.CreateDirectory(bin);
            var list = Path.Combine(dir, "sdks.txt");
            File.WriteAllText(list, sdks);
            File.WriteAllText(Path.Combine(bin, "dotnet"), $"#!/bin/sh\ncat '{list}'\n");
            File.SetUnixFileMode(Path.Combine(bin, "dotnet"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var probe = ProvisionCatalog.Steps.Single(step => step.Id == "dotnet").Probe.Arguments[2];
            var start = new System.Diagnostics.ProcessStartInfo("/bin/sh") { RedirectStandardOutput = true, RedirectStandardError = true };
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add(probe);
            start.Environment["PATH"] = bin + ":/usr/bin:/bin";

            // Act
            using Process process = System.Diagnostics.Process.Start(start)
                ?? throw new InvalidOperationException("The probe shell process did not start.");
            process.StandardOutput.ReadToEnd();
            process.StandardError.ReadToEnd();
            process.WaitForExit();

            // Assert
            Assert.Equal(expectedExit, process.ExitCode == 0 ? 0 : 1);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // Test kind: state-based unit test; global.json pins the exact SDK installed by provisioning with roll-forward disabled.
    [Fact]
    public void GlobalJsonPinsTheProvisionedSdkWithRollForwardDisabled()
    {
        // Arrange
        var globalJson = Path.Combine(FindRepositoryRoot(), "global.json");
        var action = ProvisionCatalog.Steps.Single(step => step.Id == "dotnet").Action("tester").Arguments[2];
        var provisioned = Regex.Match(action, @"v=([0-9.]+);").Groups[1].Value;

        // Act
        using var document = JsonDocument.Parse(File.ReadAllText(globalJson));
        var sdk = document.RootElement.GetProperty("sdk");

        // Assert
        Assert.Equal("11.0.101", provisioned);
        Assert.Equal(provisioned, sdk.GetProperty("version").GetString());
        Assert.Equal("disable", sdk.GetProperty("rollForward").GetString());
        Assert.False(sdk.GetProperty("allowPrerelease").GetBoolean());
    }

    // Test kind: state-based unit test over the catalog version.
    [Fact]
    public void CatalogVersionReflectsTheRevisedPrerequisites()
    {
        // Arrange
        const int expected = 6;

        // Act
        const int version = ProvisionCatalog.Version;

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
        VmRunnerService service = BuildService(driver, audit, PolicyResult.Success(Policy()));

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
        VmRunnerService service = BuildService(driver, new FakeAuditLog(), PolicyResult.Denied("no policy"));

        // Act
        PolicyDeniedException error = Assert.Throws<PolicyDeniedException>(() => service.Provision(new VmProvisionRequest("/root", Apply: true)));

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
        DriverUnavailableException error = Assert.Throws<DriverUnavailableException>(() => service.Provision(new VmProvisionRequest("/root", Apply: true)));

        // Assert
        Assert.Contains("not isolated", error.Message, StringComparison.Ordinal);
        Assert.Equal(["check", "verify-isolation"], driver.Operations);
    }

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "OcFleet.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException("The repository root was not found above the test output directory.");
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
