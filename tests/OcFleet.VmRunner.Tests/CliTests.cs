using System.Text;
using System.Text.Json;

namespace OcFleet.VmRunner.Tests;

public sealed class CliTests
{
    private sealed class CliFixture : IDisposable
    {
        public TestWorkspace Workspace { get; } = new();
        public FakeProcessPort Process { get; } = new();
        public FakeVmDriver Driver { get; } = new();
        public FakePolicyStore PolicyStore { get; set; } = new(PolicyResult.Success(new VmPolicy("tart", "selected-vm", "ui-test-base", ["selected-vm", "a", "b"])));
        public FakeClock Clock { get; } = new();
        public FakeRunIdSource RunIds { get; } = new() { Value = "run-cli" };
        public FakeWaiter Waiter { get; } = new();
        public FakeRunLock RunLock { get; } = new();
        public FakeNonceSource Nonces { get; } = new() { Value = "0123456789abcdef0123456789abcdef" };
        public FakeChannelFacts Facts { get; } = new();
        public FakeChannelClient Client { get; } = new();
        public FakeGuestHostProbe Probe { get; } = new() { SystemName = "Linux", FileReader = path => path == "/sys/class/dmi/id/product_name" ? "QEMU" : null };
        public FakePathResolver Paths { get; } = new();
        public FakeHostGuard HostGuard { get; } = new();
        public StringWriter Output { get; } = new();
        public StringWriter Error { get; } = new();
        public Dictionary<string, string?> Environment { get; } = new(StringComparer.Ordinal)
        {
            ["OC_FLEET_UI_ISOLATION"] = "vm",
            ["OC_FLEET_UI_ISOLATION_CHANNEL"] = "/run/oc-fleet/channel.sock",
            ["OC_FLEET_UI_ISOLATION_RUN"] = "run-cli",
        };

        public CliFixture()
        {
            Paths.Map["/repo"] = "/repo";
            Paths.Map["/repo/sub"] = "/repo/sub";
            Paths.Map[Workspace.Root] = "/repo";
            Client.Handler = (_, nonce) => JsonSerializer.Serialize(new { nonce, run = "run-cli", repo = "/repo" });
            Driver.ExecuteHandler = DefaultExecute;
            Process.RunHandler = request => request.FileName == "git"
                ? new ProcessResult(0, Encoding.UTF8.GetBytes($"worktree {Workspace.Root}\n"), [])
                : new ProcessResult(0, [], []);
        }

        public GuestGuard Guard() => new(Facts, Client, Probe, Nonces, Paths);

        public CliApplication Build(Func<VmPolicy, IVmDriver>? driverFactory = null) => new(
            Process,
            Clock,
            RunIds,
            PolicyStore,
            Waiter,
            RunLock,
            Guard(),
            driverFactory ?? (_ => Driver),
            Output,
            Error);

        public int Run(string[] args, Func<VmPolicy, IVmDriver>? driverFactory = null) =>
            Build(driverFactory).Run(args, Environment, Workspace.Root);

        public static ProcessResult DefaultExecute(ExecCommand command)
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

            return RoutedExecute(command) ?? new ProcessResult(0, Encoding.UTF8.GetBytes("ok"), []);
        }

        private static ProcessResult? RoutedExecute(ExecCommand command) => command.AuditAction switch
        {
            "cleanup-hold-arm" => new ProcessResult(0, Encoding.UTF8.GetBytes("armed\n"), []),
            "cleanup-hold-release" => new ProcessResult(0, Encoding.UTF8.GetBytes("released\n"), []),
            _ when IsInstalledPanelCommand(command) => new ProcessResult(0, Encoding.UTF8.GetBytes("installed-panel: teardown=verified\n"), []),
            _ => null,
        };

        public void Dispose() => Workspace.Dispose();
    }

    private static bool IsTartUiRequest(ProcessRequest request) => request.FileName == "tart-ui";

    private static ProcessResult HandleDefaultExecProcess(CliFixture fixture, string selected, ProcessRequest request)
    {
        if (request.FileName == "git")
        {
            return new ProcessResult(0, Encoding.UTF8.GetBytes($"worktree {fixture.Workspace.Root}\n"), []);
        }

        if (request.FileName == "tart-ui" && request.Arguments is ["--help"])
        {
            return new ProcessResult(0, Encoding.UTF8.GetBytes("usage: tart-ui"), []);
        }

        if (request.FileName == "tart-ui" && request.Arguments is ["status"])
        {
            return new ProcessResult(
                0,
                Encoding.UTF8.GetBytes(
                    "Source Name Disk Size Accessed State\n"
                    + "local ui-test-base 100 GB 32 GB 25 minutes ago stopped\n"
                    + $"local {selected} 100 GB 32 GB 1 minute ago running\n"),
                []);
        }

        if (request.FileName == "tart-ui" && request.Arguments.Count > 0 && request.Arguments[0] == "exec")
        {
            return new ProcessResult(0, Encoding.UTF8.GetBytes("ok"), []);
        }

        return new ProcessResult(0, [], []);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void CliHelpExitsZero()
    {
        // Arrange
        using var fixture = new CliFixture();

        // Act
        var exit = fixture.Run(["--help"]);

        // Assert
        Assert.Equal(0, exit);
        Assert.Contains("usage", fixture.Output.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void CliRefusesMissingCommand()
    {
        // Arrange
        using var fixture = new CliFixture();

        // Act
        var missing = fixture.Run([]);

        // Assert
        Assert.Equal(2, missing);
        Assert.Contains("expected a command", fixture.Error.ToString(), StringComparison.Ordinal);
    }

    // Test kind: collaboration test through the CLI dispatch.
    [Theory]
    [InlineData("")]
    [InlineData("--plan")]
    [InlineData("--dry-run")]
    public void CliProvisionRunsReadOnlyProbesOnTheRunningClone(string flag)
    {
        // Arrange
        using var fixture = new CliFixture();
        fixture.Driver.State = VmPowerState.Running;
        fixture.Driver.ExecuteHandler = command =>
        {
            if (command.Arguments is ["id", "-un"])
            {
                return new ProcessResult(0, Encoding.UTF8.GetBytes("tester"), []);
            }

            return new ProcessResult(0, [], []);
        };
        string[] flags = flag.Length == 0 ? [] : [flag];

        // Act
        var exit = fixture.Run(["provision", .. flags]);

        // Assert
        Assert.Equal(0, exit);
        Assert.Empty(fixture.Driver.RootExecutes);
        Assert.Contains("all steps satisfied", fixture.Output.ToString(), StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("--apply")]
    [InlineData("--bogus")]
    public void CliProvisionRejectsUnknownOptionsBeforeAnyDriverCall(params string[] flags)
    {
        // Arrange
        using var fixture = new CliFixture();

        // Act
        var exit = fixture.Run(["provision", .. flags]);

        // Assert
        Assert.Equal(2, exit);
        Assert.Empty(fixture.Driver.Operations);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void CliRefusesUnknownCommand()
    {
        // Arrange
        using var fixture = new CliFixture();

        // Act
        var unknown = fixture.Run(["nonsense"]);

        // Assert
        Assert.Equal(2, unknown);
        Assert.Contains("unknown command 'nonsense'", fixture.Error.ToString(), StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("--driver")]
    [InlineData("--driver=qemu")]
    [InlineData("--base")]
    [InlineData("--target")]
    [InlineData("--vm")]
    [InlineData("--clone")]
    [InlineData("--provision")]
    [InlineData("--delete")]
    [InlineData("--qemu")]
    [InlineData("--qemu-cpu=host")]
    [InlineData("--host-ui")]
    [InlineData("--ssh-key")]
    [InlineData("--vm-user")]
    public void CliRefusesForbiddenTargetOverrideOptionsBeforeAnyDispatch(string option)
    {
        // Arrange
        using var fixture = new CliFixture();

        // Act
        var exit = fixture.Run(["run", option]);

        // Assert
        Assert.Equal(2, exit);
        Assert.Contains("is refused", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.Empty(fixture.Driver.Operations);
        Assert.Empty(fixture.Process.Requests);
    }

    // Test kind: collaboration test for check dispatch and default driver composition.
    [Fact]
    public void CliCheckUsesInternalMainRootAndDefaultDriverFactory()
    {
        // Arrange
        using var fixture = new CliFixture();
        fixture.Process.RunHandler = request =>
        {
            if (request.FileName == "git")
            {
                return new ProcessResult(0, Encoding.UTF8.GetBytes($"worktree {fixture.Workspace.Root}\n"), []);
            }

            if (request.Arguments[0] == "--help")
            {
                return new ProcessResult(0, Encoding.UTF8.GetBytes("usage: tart-ui"), []);
            }

            return new ProcessResult(0, Encoding.UTF8.GetBytes(
                "Source Name Disk Size Accessed State\n"
                + "local ui-test-base 100 GB 32 GB 25 minutes ago stopped\n"
                + "local selected-vm 100 GB 32 GB 1 minute ago stopped\n"), []);
        };
        var application = new CliApplication(
            fixture.Process,
            fixture.Clock,
            fixture.RunIds,
            fixture.PolicyStore,
            fixture.Waiter,
            fixture.RunLock,
            fixture.Guard(),
            null,
            fixture.Output,
            fixture.Error);

        // Act
        var exit = application.Run(["check"], fixture.Environment, fixture.Workspace.Root);

        // Assert
        Assert.Equal(0, exit);
        Assert.Contains("VM policy is valid", fixture.Output.ToString(), StringComparison.Ordinal);
        var auditPath = Path.Combine(fixture.Workspace.Root, ".fleet", "vm-audit", "run-cli.jsonl");
        Assert.True(File.Exists(auditPath));
        var audit = File.ReadAllText(auditPath);
        Assert.Contains("\"command\":\"tart-ui --help\"", audit, StringComparison.Ordinal);
        Assert.Contains("\"command\":\"tart-ui status\"", audit, StringComparison.Ordinal);
        Assert.Contains("\"exitCode\":0", audit, StringComparison.Ordinal);
        var expectedHome = Path.GetFullPath(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".tart"));
        var tartRequests = fixture.Process.Requests.Where(IsTartUiRequest).ToArray();
        Assert.NotEmpty(tartRequests);
        Assert.All(tartRequests, request => Assert.Equal(expectedHome, request.Environment?["TART_HOME"]));
    }

    // Test kind: collaboration test for main-root discovery through git.
    [Fact]
    public void CliCheckDiscoversMainRootFromGitWorktreeList()
    {
        // Arrange
        using var fixture = new CliFixture();
        fixture.Process.RunHandler = request => request.FileName == "git"
            ? new ProcessResult(0, Encoding.UTF8.GetBytes("worktree " + fixture.Workspace.Root + "\n"), [])
            : new ProcessResult(0, [], []);
        fixture.Driver.ExecuteHandler = _ => new ProcessResult(0, [], []);

        // Act
        var exit = fixture.Run(["check"]);

        // Assert
        Assert.Equal(0, exit);
        Assert.Contains("VM policy is valid", fixture.Output.ToString(), StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("--bad")]
    [InlineData("--root")]
    [InlineData("--root", "")]
    public void CliCheckRejectsInvalidArguments(string first, string? second = null)
    {
        // Arrange
        using var fixture = new CliFixture();
        var args = second is null ? new[] { "check", first } : new[] { "check", first, second };

        // Act
        var exit = fixture.Run(args);

        // Assert
        Assert.Equal(2, exit);
        Assert.Empty(fixture.Driver.Operations);
    }

    // Test kind: collaboration test for full VM run options.
    [Fact]
    public void CliRunParsesAllOptionsAndExecutesSuite()
    {
        // Arrange
        using var fixture = new CliFixture();
        var workspace = fixture.Workspace.PathFor("workspace");
        Directory.CreateDirectory(workspace);
        var artifacts = fixture.Workspace.PathFor("artifacts");

        // Act
        var exit = fixture.Run(
        [
            "run",
            "--workspace", workspace,
            "--suite", "board",
            "--artifacts", artifacts,
            "--guest-root", "/tmp/guest",
            "--keep",
            "--skip-setup",
        ]);

        // Assert
        Assert.Equal(0, exit);
        Assert.Contains("run run-cli completed", fixture.Output.ToString(), StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(artifacts, "run-cli", "run.log")));
        Assert.DoesNotContain("stop", fixture.Driver.Operations);
    }

    // Test kind: collaboration test that the CLI fails closed when the injected run lock cannot
    // create an ownership record.
    [Fact]
    public void CliRunFailsClosedWhenTheInjectedRunLockCannotCreateARecord()
    {
        // Arrange
        using var fixture = new CliFixture();
        fixture.RunLock.FailAcquire = true;
        var workspace = fixture.Workspace.PathFor("workspace");
        Directory.CreateDirectory(workspace);

        // Act
        var exit = fixture.Run(["run", "--workspace", workspace, "--skip-setup"]);

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains("run ownership record", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.Equal(["selected-vm"], fixture.RunLock.VmIds);
        Assert.Empty(fixture.Driver.Operations);
    }

    // Test kind: collaboration test; dry run validates policy without any VM operation.
    [Fact]
    public void CliRunDryRunValidatesPolicyWithoutBooting()
    {
        // Arrange
        using var fixture = new CliFixture();

        // Act
        var exit = fixture.Run(["run", "--suite", "e2e", "--dry-run"]);

        // Assert
        Assert.Equal(0, exit);
        Assert.Contains("policy ok", fixture.Output.ToString(), StringComparison.Ordinal);
        Assert.Contains("selected-vm", fixture.Output.ToString(), StringComparison.Ordinal);
        Assert.Contains("ui-test-base", fixture.Output.ToString(), StringComparison.Ordinal);
        Assert.Empty(fixture.Driver.Operations);
    }

    // Test kind: collaboration test; dry run reports a denied policy as a usage-class failure.
    [Fact]
    public void CliRunDryRunReportsDeniedPolicy()
    {
        // Arrange
        using var fixture = new CliFixture();
        var application = new CliApplication(
            fixture.Process,
            fixture.Clock,
            fixture.RunIds,
            new FakePolicyStore(VmPolicyParser.Parse("{\"driver\":\"tart\",\"selected\":\"selected-vm\",\"allowed\":[\"selected-vm\",\"a\",\"b\"]}")),
            fixture.Waiter,
            fixture.RunLock,
            fixture.Guard(),
            _ => fixture.Driver,
            fixture.Output,
            fixture.Error);

        // Act
        var exit = application.Run(["run", "--dry-run"], fixture.Environment, fixture.Workspace.Root);

        // Assert
        Assert.Equal(2, exit);
        Assert.Contains("selectedId", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.Contains("ui-test-base", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.Empty(fixture.Driver.Operations);
    }

    // Test kind: collaboration test for baseline update options.
    [Fact]
    public void CliRunParsesBaselineUpdateOptions()
    {
        // Arrange
        using var fixture = new CliFixture();
        var workspace = fixture.Workspace.PathFor("workspace");
        Directory.CreateDirectory(workspace);
        var artifacts = fixture.Workspace.PathFor("artifact-base/update");

        // Act
        var updateExit = fixture.Run(
        [
            "run",
            "--workspace", workspace,
            "--suite", "visual",
            "--artifacts", artifacts,
            "--update-baselines",
            "--review-note", "reviewed visual change",
            "--skip-setup",
        ]);

        // Assert
        Assert.Equal(0, updateExit);
        Assert.Contains(fixture.Driver.Executes, command =>
            string.Join(' ', command.Arguments) == "npm run test:visual:update -- --review-note reviewed visual change");
        Assert.Contains(fixture.Driver.CopyOuts, entry => entry.Contains("plugin/test/e2e/visual/baselines", StringComparison.Ordinal));
    }

    // Test kind: collaboration test for the all suite option.
    [Fact]
    public void CliRunParsesAllSuiteOption()
    {
        // Arrange
        using var fixture = new CliFixture();
        var workspace = fixture.Workspace.PathFor("workspace");
        Directory.CreateDirectory(workspace);
        var artifacts = fixture.Workspace.PathFor("artifact-base/all");

        // Act
        var allExit = fixture.Run(
        [
            "run",
            "--workspace", workspace,
            "--suite", "all",
            "--artifacts", artifacts,
            "--skip-setup",
        ]);

        // Assert
        Assert.Equal(0, allExit);
        Assert.Contains(fixture.Driver.Executes, command => string.Join(' ', command.Arguments) == "npm run test:e2e");
        Assert.Contains(fixture.Driver.Executes, command => string.Join(' ', command.Arguments) == "npm run test:coverage");
    }

    // Test kind: collaboration test for the coverage suite option.
    [Fact]
    public void CliRunParsesCoverageSuiteOption()
    {
        // Arrange
        using var fixture = new CliFixture();
        var workspace = fixture.Workspace.PathFor("workspace");
        Directory.CreateDirectory(workspace);
        var artifacts = fixture.Workspace.PathFor("artifact-base/coverage");

        // Act
        var coverageExit = fixture.Run(
        [
            "run",
            "--workspace", workspace,
            "--suite", "coverage",
            "--artifacts", artifacts,
            "--skip-setup",
            "--review-note", "unused note",
        ]);

        // Assert
        Assert.Equal(0, coverageExit);
        Assert.Contains(fixture.Driver.Executes, command => string.Join(' ', command.Arguments) == "npm run test:coverage");
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("--suite", "bad", "unsupported suite")]
    [InlineData("--update-baselines", "--suite", "board")]
    public void CliRunRejectsUnsupportedSuiteOrBoardBaselineUpdate(string first, string second, string? third = null)
    {
        // Arrange
        using var fixture = new CliFixture();
        var args = third is null ? new[] { "run", first, second } : new[] { "run", first, second, third };

        // Act
        var exit = fixture.Run(args);

        // Assert
        Assert.Equal(2, exit);
        Assert.Empty(fixture.Driver.Operations);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void CliRunRejectsShortBaselineReviewNote()
    {
        // Arrange
        using var fixture = new CliFixture();

        // Act
        var exit = fixture.Run(["run", "--update-baselines", "--review-note", "short"]);

        // Assert
        Assert.Equal(2, exit);
        Assert.Empty(fixture.Driver.Operations);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void CliRunRejectsUnknownOption()
    {
        // Arrange
        using var fixture = new CliFixture();

        // Act
        var exit = fixture.Run(["run", "--bad"]);

        // Assert
        Assert.Equal(2, exit);
        Assert.Empty(fixture.Driver.Operations);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void CliRunRejectsMissingOptionValue()
    {
        // Arrange
        using var fixture = new CliFixture();

        // Act
        var exit = fixture.Run(["run", "--suite"]);

        // Assert
        Assert.Equal(2, exit);
        Assert.Empty(fixture.Driver.Operations);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void CliRunRejectsRootOverrideBeforeDispatch()
    {
        // Arrange
        using var fixture = new CliFixture();

        // Act
        var exit = fixture.Run(["run", "--root", fixture.Workspace.Root]);

        // Assert
        Assert.Equal(2, exit);
        Assert.Empty(fixture.Driver.Operations);
        Assert.Empty(fixture.Process.Requests);
    }

    // Test kind: collaboration test for default workspace and artifacts paths.
    [Fact]
    public void CliRunUsesCurrentDirectoryWorkspaceAndDefaultArtifacts()
    {
        // Arrange
        using var fixture = new CliFixture();
        fixture.Driver.ExecuteHandler = CliFixture.DefaultExecute;

        // Act
        var exit = fixture.Run(["run", "--skip-setup"]);

        // Assert
        Assert.Equal(0, exit);
        Assert.True(File.Exists(Path.Combine(fixture.Workspace.Root, "artifacts", "ui-vm", "run-cli", "run.log")));
    }

    // Test kind: collaboration test for exec dispatch.
    [Fact]
    public void CliExecRunsCommandAndForwardsOutputAndExitCode()
    {
        // Arrange
        using var fixture = new CliFixture();
        fixture.Driver.ExecuteHandler = _ => new ProcessResult(4, Encoding.UTF8.GetBytes("stdout"), Encoding.UTF8.GetBytes("stderr"));

        // Act
        var exit = fixture.Run(["exec", "--cwd", "/work", "--as-root", "--", "echo", "hi"]);

        // Assert
        Assert.Equal(4, exit);
        Assert.Equal("stdout", fixture.Output.ToString());
        Assert.Equal("stderr", fixture.Error.ToString());
        Assert.Equal(["echo", "hi"], fixture.Driver.Executes[0].Arguments);
    }

    // Test kind: collaboration test for exec dispatch with the default driver composition root.
    [Fact]
    public void CliExecDefaultDriverUsesTartHomeFromEnvironmentForReceiptIdentity()
    {
        // Arrange
        using var fixture = new CliFixture();
        var selected = "cli-" + Guid.NewGuid().ToString("N");
        var policy = new VmPolicy("tart", selected, "ui-test-base", [selected, "a", "b"]);
        fixture.PolicyStore = new FakePolicyStore(PolicyResult.Success(policy));
        var receiptDirectory = Path.Combine(fixture.Workspace.Root, ".fleet", "vm-receipts");
        Directory.CreateDirectory(receiptDirectory);
        var tartHome = fixture.Workspace.PathFor("tart-home");
        File.WriteAllText(
            Path.Combine(receiptDirectory, $"clone-{selected}.receipt"),
            $"clone={selected}\nbase=ui-test-base\nhome={Path.GetFullPath(tartHome)}\nstate=started\nidentity=cli-identity\n");
        var cloneDirectory = Path.Combine(tartHome, "vms", selected);
        Directory.CreateDirectory(cloneDirectory);
        File.WriteAllText(Path.Combine(cloneDirectory, "config.json"), "{\"macAddress\":\"cli-identity\"}");
        fixture.Environment["TART_HOME"] = tartHome;
        fixture.Process.RunHandler = request => HandleDefaultExecProcess(fixture, selected, request);
        var application = new CliApplication(
            fixture.Process,
            fixture.Clock,
            fixture.RunIds,
            fixture.PolicyStore,
            fixture.Waiter,
            fixture.RunLock,
            fixture.Guard(),
            null,
            fixture.Output,
            fixture.Error);

        // Act
        var exit = application.Run(["exec", "--", "echo", "ok"], fixture.Environment, fixture.Workspace.Root);

        // Assert
        Assert.Equal(0, exit);
        Assert.Equal("ok", fixture.Output.ToString());
        Assert.Equal(["exec", selected, "zsh", "-lc", "echo ok"], fixture.Process.Requests[^1].Arguments);
        Assert.All(
            fixture.Process.Requests.Where(request => request.FileName == "tart-ui"),
            request => Assert.Equal(Path.GetFullPath(tartHome), request.Environment?["TART_HOME"]));
    }

    // Test kind: collaboration test; a relative TART_HOME resolves against the CLI invocation directory.
    [Fact]
    public void CliExecDefaultDriverResolvesRelativeTartHomeAgainstInvocationDirectory()
    {
        // Arrange
        using var fixture = new CliFixture();
        var selected = "cli-" + Guid.NewGuid().ToString("N");
        var policy = new VmPolicy("tart", selected, "ui-test-base", [selected, "a", "b"]);
        fixture.PolicyStore = new FakePolicyStore(PolicyResult.Success(policy));
        var receiptDirectory = Path.Combine(fixture.Workspace.Root, ".fleet", "vm-receipts");
        Directory.CreateDirectory(receiptDirectory);
        var relativeHome = "relative-tart-home";
        var expectedHome = Path.GetFullPath(Path.Combine(fixture.Workspace.Root, relativeHome));
        File.WriteAllText(
            Path.Combine(receiptDirectory, $"clone-{selected}.receipt"),
            $"clone={selected}\nbase=ui-test-base\nhome={expectedHome}\nstate=started\nidentity=cli-identity\n");
        var cloneDirectory = Path.Combine(fixture.Workspace.Root, relativeHome, "vms", selected);
        Directory.CreateDirectory(cloneDirectory);
        File.WriteAllText(Path.Combine(cloneDirectory, "config.json"), "{\"macAddress\":\"cli-identity\"}");
        fixture.Environment["TART_HOME"] = relativeHome;
        fixture.Process.RunHandler = request => HandleDefaultExecProcess(fixture, selected, request);
        var application = new CliApplication(
            fixture.Process,
            fixture.Clock,
            fixture.RunIds,
            fixture.PolicyStore,
            fixture.Waiter,
            fixture.RunLock,
            fixture.Guard(),
            null,
            fixture.Output,
            fixture.Error);

        // Act
        var exit = application.Run(["exec", "--", "echo", "ok"], fixture.Environment, fixture.Workspace.Root);

        // Assert
        Assert.Equal(0, exit);
        Assert.Equal("ok", fixture.Output.ToString());
        Assert.Equal(["exec", selected, "zsh", "-lc", "echo ok"], fixture.Process.Requests[^1].Arguments);
        var tartRequests = fixture.Process.Requests.Where(IsTartUiRequest).ToArray();
        Assert.NotEmpty(tartRequests);
        Assert.All(tartRequests, request => Assert.Equal(expectedHome, request.Environment?["TART_HOME"]));
    }

    // Test kind: collaboration test; a blank TART_HOME falls back to the default Tart home and fails closed.
    [Fact]
    public void CliExecDefaultDriverBlankTartHomeFallsBackToDefaultAndRefuses()
    {
        // Arrange
        using var fixture = new CliFixture();
        var selected = "cli-" + Guid.NewGuid().ToString("N");
        var policy = new VmPolicy("tart", selected, "ui-test-base", [selected, "a", "b"]);
        fixture.PolicyStore = new FakePolicyStore(PolicyResult.Success(policy));
        var receiptDirectory = Path.Combine(fixture.Workspace.Root, ".fleet", "vm-receipts");
        Directory.CreateDirectory(receiptDirectory);
        var expectedHome = Path.GetFullPath(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".tart"));
        File.WriteAllText(
            Path.Combine(receiptDirectory, $"clone-{selected}.receipt"),
            $"clone={selected}\nbase=ui-test-base\nhome={expectedHome}\nstate=started\nidentity=cli-identity\n");
        fixture.Environment["TART_HOME"] = "   ";
        fixture.Process.RunHandler = request => HandleDefaultExecProcess(fixture, selected, request);
        var application = new CliApplication(
            fixture.Process,
            fixture.Clock,
            fixture.RunIds,
            fixture.PolicyStore,
            fixture.Waiter,
            fixture.RunLock,
            fixture.Guard(),
            null,
            fixture.Output,
            fixture.Error);

        // Act
        var exit = application.Run(["exec", "--", "echo", "ok"], fixture.Environment, fixture.Workspace.Root);

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains("no local ownership receipt", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(fixture.Process.Requests, request => request.Arguments.Count > 0 && request.Arguments[0] == "exec");
        var tartRequests = fixture.Process.Requests.Where(IsTartUiRequest).ToArray();
        Assert.NotEmpty(tartRequests);
        Assert.All(tartRequests, request => Assert.Equal(expectedHome, request.Environment?["TART_HOME"]));
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("--bad")]
    [InlineData("--root")]
    public void CliExecRejectsInvalidOptions(string option)
    {
        // Arrange
        using var fixture = new CliFixture();
        var args = option == "--root" ? new[] { "exec", option } : new[] { "exec", option, "--", "echo" };

        // Act
        var exit = fixture.Run(args);

        // Assert
        Assert.Equal(2, exit);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void CliExecRequiresCommandAfterSeparator()
    {
        // Arrange
        using var fixture = new CliFixture();

        // Act
        var exit = fixture.Run(["exec"]);

        // Assert
        Assert.Equal(2, exit);
        Assert.Contains("exec requires --", fixture.Error.ToString(), StringComparison.Ordinal);
    }

    // Test kind: collaboration test for guard command success output.
    [Fact]
    public void CliGuardWritesSuccessOutput()
    {
        // Arrange
        using var fixture = new CliFixture();

        // Act
        var success = fixture.Run(["guard", "--surface", "launch-check"]);

        // Assert
        Assert.Equal(0, success);
        Assert.Contains("verified disposable-VM isolation", fixture.Output.ToString(), StringComparison.Ordinal);
    }

    // Test kind: collaboration test for guard command refusal output.
    [Fact]
    public void CliGuardWritesRefusalOutput()
    {
        // Arrange
        using var fixture = new CliFixture();
        fixture.Environment["OC_FLEET_UI_ISOLATION"] = "bad";

        // Act
        var refusal = fixture.Run(["guard", "--surface", "launch-check"]);

        // Assert
        Assert.Equal(3, refusal);
        Assert.Contains("refusing to run launch-check", fixture.Error.ToString(), StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void CliGuardRequiresSurface()
    {
        // Arrange
        using var fixture = new CliFixture();

        // Act
        var exit = fixture.Run(["guard"]);

        // Assert
        Assert.Equal(2, exit);
        Assert.Contains("guard requires --surface", fixture.Error.ToString(), StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void CliGuardRejectsUnknownOption()
    {
        // Arrange
        using var fixture = new CliFixture();

        // Act
        var exit = fixture.Run(["guard", "--bad"]);

        // Assert
        Assert.Equal(2, exit);
        Assert.Contains("unknown guard option", fixture.Error.ToString(), StringComparison.Ordinal);
    }

    // Test kind: state-based unit test for coverage command defaults.
    [Fact]
    public void CliCoverageUsesDefaultDirectory()
    {
        // Arrange
        using var fixture = new CliFixture();

        // Act
        var exit = fixture.Run(["coverage"]);

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains("no *.cobertura.xml reports found", fixture.Error.ToString(), StringComparison.Ordinal);
    }

    // Test kind: state-based unit test for coverage command missing directory.
    [Fact]
    public void CliCoverageReportsMissingDirectory()
    {
        // Arrange
        using var fixture = new CliFixture();

        // Act
        var exit = fixture.Run(["coverage", fixture.Workspace.PathFor("no-coverage")]);

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains("no *.cobertura.xml reports found", fixture.Error.ToString(), StringComparison.Ordinal);
    }

    // Test kind: state-based unit test for coverage command argument count.
    [Fact]
    public void CliCoverageRejectsExtraArguments()
    {
        // Arrange
        using var fixture = new CliFixture();

        // Act
        var exit = fixture.Run(["coverage", "a", "b"]);

        // Assert
        Assert.Equal(2, exit);
        Assert.Contains("coverage accepts one directory argument", fixture.Error.ToString(), StringComparison.Ordinal);
    }

    // Test kind: state-based unit test for coverage command options.
    [Fact]
    public void CliCoverageRejectsUnknownOption()
    {
        // Arrange
        using var fixture = new CliFixture();

        // Act
        var exit = fixture.Run(["coverage", "--bad"]);

        // Assert
        Assert.Equal(2, exit);
        Assert.Contains("coverage accepts one directory argument", fixture.Error.ToString(), StringComparison.Ordinal);
    }

    // Test kind: collaboration test for trx-count command.
    [Fact]
    public void CliTrxCountCountsReports()
    {
        // Arrange
        using var fixture = new CliFixture();
        var trxDir = fixture.Workspace.PathFor("trx");
        Directory.CreateDirectory(trxDir);
        File.WriteAllText(
            Path.Combine(trxDir, "run.trx"),
            "<TestRun xmlns=\"http://microsoft.com/schemas/VisualStudio/TeamTest/2010\"><ResultSummary><Counters total=\"5\"/></ResultSummary></TestRun>");

        // Act
        var exit = fixture.Run(["trx-count", trxDir]);

        // Assert
        Assert.Equal(0, exit);
        Assert.Contains("5", fixture.Output.ToString(), StringComparison.Ordinal);
    }

    // Test kind: state-based unit test for trx-count argument count.
    [Fact]
    public void CliTrxCountRejectsMissingArgument()
    {
        // Arrange
        using var fixture = new CliFixture();

        // Act
        var exit = fixture.Run(["trx-count"]);

        // Assert
        Assert.Equal(2, exit);
        Assert.Contains("trx-count requires one directory argument", fixture.Error.ToString(), StringComparison.Ordinal);
    }

    // Test kind: state-based unit test for trx-count options.
    [Fact]
    public void CliTrxCountRejectsUnknownOption()
    {
        // Arrange
        using var fixture = new CliFixture();

        // Act
        var exit = fixture.Run(["trx-count", "--bad"]);

        // Assert
        Assert.Equal(2, exit);
        Assert.Contains("trx-count requires one directory argument", fixture.Error.ToString(), StringComparison.Ordinal);
    }

    private static readonly string[] BoardOnlyArgs = ["board"];
    private static readonly string[] BoardUnknownSubcommandArgs = ["board", "bad"];
    private static readonly string[] BoardLaunchCheckUnknownOptionArgs = ["board", "launch-check", "--bad"];
    private static readonly string[] BoardLaunchCheckMissingValueArgs = ["board", "launch-check", "--evidence-dir"];
    private static readonly string[] BoardMeasureMissingOutputArgs = ["board", "measure"];
    private static readonly string[] BoardMeasureInvalidStartupRunsArgs = ["board", "measure", "out.json", "--startup-runs", "abc"];
    private static readonly string[] BoardMeasureZeroStartupRunsArgs = ["board", "measure", "out.json", "--startup-runs", "0"];
    private static readonly string[] BoardMeasureExtraInputArgs = ["board", "measure", "a.json", "b.json"];
    private static readonly string[] BoardMeasureUnknownOptionArgs = ["board", "measure", "out.json", "--bad"];
    private static readonly string[] BoardPackageUnknownOptionArgs = ["board", "package", "--bad"];
    private static readonly string[] BoardPackageInvalidEpochArgs = ["board", "package", "--source-date-epoch", "abc"];

    // Test kind: state-based unit test for board subcommand argument validation.
    public static TheoryData<string[]> InvalidBoardArguments() =>
    [
        BoardOnlyArgs,
        BoardUnknownSubcommandArgs,
        BoardLaunchCheckUnknownOptionArgs,
        BoardLaunchCheckMissingValueArgs,
        BoardMeasureMissingOutputArgs,
        BoardMeasureInvalidStartupRunsArgs,
        BoardMeasureZeroStartupRunsArgs,
        BoardMeasureExtraInputArgs,
        BoardMeasureUnknownOptionArgs,
        BoardPackageUnknownOptionArgs,
        BoardPackageInvalidEpochArgs,
    ];

    // Test kind: state-based unit test for board subcommand argument validation.
    [Theory]
    [MemberData(nameof(InvalidBoardArguments))]
    public void CliBoardRejectsInvalidSubcommandsAndOptions(string[] args)
    {
        // Arrange
        using var fixture = new CliFixture();

        // Act
        var exit = fixture.Run(args);

        // Assert
        Assert.Equal(2, exit);
    }

    // Test kind: collaboration test for board launch-check dispatch to guard refusal.
    [Fact]
    public void CliBoardLaunchCheckDispatchesToServiceAndReportsGuardFailure()
    {
        // Arrange
        using var fixture = new CliFixture();
        fixture.Environment["OC_FLEET_UI_ISOLATION"] = "bad";

        // Act
        var exit = fixture.Run(["board", "launch-check", "--evidence-dir", fixture.Workspace.PathFor("evidence")]);

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains("board-prototype: refusing", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.Empty(fixture.Process.Requests);
    }

    // Test kind: collaboration test for board measure dispatch and parser.
    [Fact]
    public void CliBoardMeasureDispatchesToServiceAndReportsGuardFailure()
    {
        // Arrange
        using var fixture = new CliFixture();
        fixture.Environment["OC_FLEET_UI_ISOLATION"] = "bad";

        // Act
        var exit = fixture.Run(["board", "measure", fixture.Workspace.PathFor("measurements.json"), "--startup-runs", "2"]);

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains("board-prototype: refusing", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.Empty(fixture.Process.Requests);
    }

    // Test kind: collaboration test for board package parsing and verify failure.
    [Fact]
    public void CliBoardPackageParsesAllOptionsAndReportsVerificationFailure()
    {
        // Arrange
        using var fixture = new CliFixture();
        var outputDir = fixture.Workspace.PathFor("dist");

        // Act
        var exit = fixture.Run(
        [
            "board",
            "package",
            "--version", "1.2.3",
            "--rids", "osx-arm64",
            "--output-dir", outputDir,
            "--source-date-epoch", "0",
            "--verify",
            "--smoke",
        ]);

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains("cannot read package manifest", fixture.Error.ToString(), StringComparison.Ordinal);
    }

    // Test kind: state-based unit test for board package option value validation.
    [Theory]
    [InlineData("--version")]
    [InlineData("--rids")]
    [InlineData("--output-dir")]
    [InlineData("--source-date-epoch")]
    public void CliBoardPackageRejectsMissingOptionValues(string option)
    {
        // Arrange
        using var fixture = new CliFixture();

        // Act
        var exit = fixture.Run(["board", "package", option]);

        // Assert
        Assert.Equal(2, exit);
    }

    // Test kind: state-based unit test for top-level catch behavior.
    [Fact]
    public void CliReportsPolicyDeniedFromService()
    {
        // Arrange
        using var fixture = new CliFixture();
        var failing = new CliApplication(
            fixture.Process,
            fixture.Clock,
            fixture.RunIds,
            new FakePolicyStore(PolicyResult.Denied("policy missing")),
            fixture.Waiter,
            fixture.RunLock,
            fixture.Guard(),
            _ => fixture.Driver,
            fixture.Output,
            fixture.Error);

        // Act
        var exit = failing.Run(["check"], fixture.Environment, fixture.Workspace.Root);

        // Assert
        Assert.Equal(2, exit);
        Assert.Contains("policy missing", fixture.Error.ToString(), StringComparison.Ordinal);
    }

    // Test kind: state-based unit test for unknown board package option and guard-free parser failures.
    [Fact]
    public void CliRunUpdateBaselineWithoutNoteRejects()
    {
        // Arrange
        using var fixture = new CliFixture();

        // Act
        var exit = fixture.Run(["run", "--update-baselines"]);

        // Assert
        Assert.Equal(2, exit);
        Assert.Contains("at least 12 characters", fixture.Error.ToString(), StringComparison.Ordinal);
    }

    // Test kind: collaboration test for help-free error code mapping.
    [Fact]
    public void CliMapsCommandPolicyExceptionToUsageError()
    {
        // Arrange
        using var fixture = new CliFixture();
        fixture.Driver.ExecuteHandler = _ => throw new CommandPolicyException("denied command");

        // Act
        var exit = fixture.Run(["exec", "--", "echo"]);

        // Assert
        Assert.Equal(2, exit);
        Assert.Contains("denied command", fixture.Error.ToString(), StringComparison.Ordinal);
    }

    private static readonly string[] InstalledPanelOnlyArgs = ["installed-panel"];
    private static readonly string[] InstalledPanelUnknownSubcommandArgs = ["installed-panel", "bad"];
    private static readonly string[] InstalledPanelProbeUnknownOptionArgs = ["installed-panel", "probe", "--bad"];
    private static readonly string[] InstalledPanelInstallArgs = ["installed-panel", "install"];
    private static readonly string[] InstalledPanelInstallProfileArgs = ["installed-panel", "install", "--profile", "/tmp/profile"];
    private static readonly string[] InstalledPanelRunUnknownOptionArgs = ["installed-panel", "run", "--bad"];
    private static readonly string[] InstalledPanelRunMissingValueArgs = ["installed-panel", "run", "--evidence-dir"];

    // Test kind: state-based unit test for installed-panel subcommand argument validation.
    public static TheoryData<string[]> InvalidInstalledPanelArguments() =>
    [
        InstalledPanelOnlyArgs,
        InstalledPanelUnknownSubcommandArgs,
        InstalledPanelProbeUnknownOptionArgs,
        InstalledPanelInstallArgs,
        InstalledPanelInstallProfileArgs,
        InstalledPanelRunUnknownOptionArgs,
        InstalledPanelRunMissingValueArgs,
    ];

    // Test kind: state-based unit test for installed-panel argument validation.
    [Theory]
    [MemberData(nameof(InvalidInstalledPanelArguments))]
    public void CliInstalledPanelRejectsInvalidSubcommandsAndOptions(string[] args)
    {
        // Arrange
        using var fixture = new CliFixture();

        // Act
        var exit = fixture.Run(args);

        // Assert
        Assert.Equal(2, exit);
        Assert.Empty(fixture.Driver.Operations);
        Assert.Empty(fixture.Process.Requests);
    }

    // Test kind: collaboration test for read-only installed-panel probe.
    [Fact]
    public void CliInstalledPanelProbeRunsReadOnlyProbe()
    {
        // Arrange
        using var fixture = new CliFixture();
        fixture.Process.RunHandler = request => request.FileName switch
        {
            "cat" => TextResult("ID=ubuntu\nVERSION_ID=\"26.04\"\n"),
            "dpkg" => TextResult("arm64\n"),
            "dpkg-query" => TextResult("install ok installed|2.6.1|arm64\n"),
            _ => new ProcessResult(0, [], []),
        };

        // Act
        var exit = fixture.Run(["installed-panel", "probe"]);

        // Assert
        Assert.Equal(0, exit);
        Assert.Contains(
            "installed-panel: guest ubuntu 26.04 arm64; opencode 2.6.1; launcher /usr/bin/opencode; desktop tools ready",
            fixture.Output.ToString(),
            StringComparison.Ordinal);
        Assert.Equal(
            ["cat", "dpkg", "dpkg-query", "/bin/sh", "/bin/sh", "/bin/sh"],
            fixture.Process.Requests.Select(request => request.FileName));
        Assert.Empty(fixture.Driver.Operations);
    }

    // Test kind: collaboration test for rejecting the removed installed-panel install bypass.
    [Fact]
    public void CliInstalledPanelRejectsInstallForExistingProfileWithoutChanges()
    {
        // Arrange
        using var fixture = new CliFixture();
        fixture.Environment["OC_FLEET_BUILD_STAMP"] = "abc1234";
        var profile = fixture.Workspace.PathFor("existing-profile");
        var config = Path.Combine(profile, "home", ".config", "opencode");
        _ = Directory.CreateDirectory(config);
        var sentinel = Path.Combine(config, "opencode.json");
        File.WriteAllText(sentinel, "existing profile sentinel");

        // Act
        var exit = fixture.Run(["installed-panel", "install", "--profile", profile]);

        // Assert
        Assert.Equal(2, exit);
        Assert.Contains("unknown installed-panel command 'install'", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.Empty(fixture.Process.Requests);
        Assert.Empty(fixture.Driver.Operations);
        Assert.Equal("existing profile sentinel", File.ReadAllText(sentinel));
        Assert.Equal([sentinel], Directory.GetFiles(profile, "*", SearchOption.AllDirectories));
    }

    // Test kind: collaboration test for rejecting the removed installed-panel install bypass.
    [Fact]
    public void CliInstalledPanelRejectsInstallWithoutCreatingProfile()
    {
        // Arrange
        using var fixture = new CliFixture();
        fixture.Environment["OC_FLEET_BUILD_STAMP"] = "abc1234";
        var profile = fixture.Workspace.PathFor("new-profile");

        // Act
        var exit = fixture.Run(["installed-panel", "install", "--profile", profile]);

        // Assert
        Assert.Equal(2, exit);
        Assert.Contains("unknown installed-panel command 'install'", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.Empty(fixture.Process.Requests);
        Assert.Empty(fixture.Driver.Operations);
        Assert.False(Directory.Exists(profile));
    }

    // Test kind: state-based unit test for installed-panel build stamp requirements.
    [Theory]
    [InlineData("missing")]
    [InlineData("blank")]
    public void CliInstalledPanelRequiresBuildStamp(string stampState)
    {
        // Arrange
        using var fixture = new CliFixture();
        if (stampState == "blank")
        {
            fixture.Environment["OC_FLEET_BUILD_STAMP"] = "   ";
        }

        // Act
        var exit = fixture.Run(["installed-panel", "run"]);

        // Assert
        Assert.Equal(2, exit);
        Assert.Contains("requires OC_FLEET_BUILD_STAMP", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.Empty(fixture.Process.Requests);
        Assert.Empty(fixture.Driver.Operations);
    }

    // Test kind: collaboration test for failed attestation before installed-panel run dispatch.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CliInstalledPanelRunRejectsFailedGuardBeforeDispatch(bool explicitEvidence)
    {
        // Arrange
        using var fixture = new CliFixture();
        fixture.Environment["OC_FLEET_UI_ISOLATION"] = "bad";
        fixture.Environment["OC_FLEET_BUILD_STAMP"] = "abc1234";
        string[] args = explicitEvidence
            ? ["installed-panel", "run", "--evidence-dir", fixture.Workspace.PathFor("evidence")]
            : ["installed-panel", "run"];

        // Act
        var exit = fixture.Run(args);

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains("installed-panel", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.Contains("refusing", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.Empty(fixture.Process.Requests);
        Assert.Empty(fixture.Driver.Operations);
    }

    // Test kind: collaboration test for installed-panel suite build stamp resolution and dispatch.
    [Fact]
    public void CliRunInstalledPanelResolvesBuildStampAndDispatchesSuite()
    {
        // Arrange
        using var fixture = new CliFixture();
        var workspace = fixture.Workspace.PathFor("workspace");
        Directory.CreateDirectory(workspace);
        var artifacts = fixture.Workspace.PathFor("artifacts");
        fixture.Process.RunHandler = request => WorktreeAndStampHandler(fixture.Workspace, request);

        // Act
        var exit = fixture.Run(
        [
            "run",
            "--workspace", workspace,
            "--suite", "installed-panel",
            "--artifacts", artifacts,
            "--keep",
            "--skip-setup",
        ]);

        // Assert
        Assert.Equal(0, exit);
        Assert.Contains("run run-cli completed", fixture.Output.ToString(), StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(artifacts, "run-cli", "run.log")));
        Assert.DoesNotContain("stop", fixture.Driver.Operations);
        Assert.DoesNotContain("npm ci", fixture.Driver.Executes.Select(command => string.Join(' ', command.Arguments)));
        var command = Assert.Single(fixture.Driver.Executes, IsInstalledPanelCommand);
        Assert.NotNull(command.Environment);
        Assert.Equal("abc1234", command.Environment.GetValueOrDefault("OC_FLEET_BUILD_STAMP"));
        Assert.Equal("/var/tmp", command.Environment.GetValueOrDefault("TMPDIR"));
        Assert.Equal("1", command.Environment.GetValueOrDefault("MSBUILDDISABLENODEREUSE"));
        Assert.Equal("0", command.Environment.GetValueOrDefault("DOTNET_CLI_USE_MSBUILD_SERVER"));
        Assert.Equal("false", command.Environment.GetValueOrDefault("UseSharedCompilation"));
    }

    // Test kind: state-based unit test for installed-panel build stamp resolution failures.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CliRunInstalledPanelRejectsMissingBuildStamp(bool failed)
    {
        // Arrange
        using var fixture = new CliFixture();
        var workspace = fixture.Workspace.PathFor("workspace");
        Directory.CreateDirectory(workspace);
        fixture.Process.RunHandler = request =>
        {
            if (request.FileName == "git" && request.Arguments.Count > 0 && request.Arguments[0] == "worktree")
            {
                return TextResult($"worktree {fixture.Workspace.Root}\n");
            }

            if (request.FileName == "git" && request.Arguments.Count > 0 && request.Arguments[0] == "rev-parse")
            {
                return failed ? new ProcessResult(1, [], []) : TextResult("\n");
            }

            return new ProcessResult(0, [], []);
        };

        // Act
        var exit = fixture.Run(["run", "--workspace", workspace, "--suite", "installed-panel", "--skip-setup"]);

        // Assert
        Assert.Equal(2, exit);
        Assert.Contains("cannot determine the short commit stamp", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.Empty(fixture.Driver.Operations);
    }

    // Test kind: state-based unit test for installed-panel baseline update refusal.
    [Fact]
    public void CliRunInstalledPanelRejectsBaselineUpdates()
    {
        // Arrange
        using var fixture = new CliFixture();

        // Act
        var exit = fixture.Run(["run", "--update-baselines", "--review-note", "review note enough", "--suite", "installed-panel"]);

        // Assert
        Assert.Equal(2, exit);
        Assert.Contains("--update-baselines cannot be combined with --suite installed-panel", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.Empty(fixture.Driver.Operations);
        Assert.Empty(fixture.Process.Requests);
    }

    private static ProcessResult WorktreeAndStampHandler(TestWorkspace workspace, ProcessRequest request)
    {
        if (request.FileName == "git" && request.Arguments.Count > 0)
        {
            if (request.Arguments[0] == "worktree")
            {
                return TextResult($"worktree {workspace.Root}\n");
            }

            if (request.Arguments[0] == "rev-parse")
            {
                return TextResult("abc1234\n");
            }
        }

        return new ProcessResult(0, [], []);
    }

    private static bool IsInstalledPanelCommand(ExecCommand command) =>
        command.Arguments.Count > 0
        && command.Arguments[0] == "dotnet"
        && command.Arguments.Contains("installed-panel");

    private static ProcessResult TextResult(string text) => new(0, Encoding.UTF8.GetBytes(text), []);
}
