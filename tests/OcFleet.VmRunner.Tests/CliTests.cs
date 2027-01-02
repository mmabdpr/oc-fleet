using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OcFleet.Core;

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

        public CliApplication Build(
            Func<VmPolicy, IVmDriver>? driverFactory = null,
            IVmBatchSource? batchSource = null,
            IBoardProbe? boardProbe = null,
            IBoardInstallFileSystem? installFileSystem = null) => new(
            Process,
            Clock,
            RunIds,
            PolicyStore,
            Waiter,
            RunLock,
            Guard(),
            driverFactory ?? (_ => Driver),
            Output,
            Error,
            batchSource,
            boardProbe,
            installFileSystem);

        public int Run(
            string[] args,
            Func<VmPolicy, IVmDriver>? driverFactory = null,
            IBoardProbe? boardProbe = null,
            IBoardInstallFileSystem? installFileSystem = null) =>
            Build(driverFactory, null, boardProbe, installFileSystem).Run(args, Environment, Workspace.Root);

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
    private static readonly string[] BoardAppMissingRootArgs = ["board", "app"];
    private static readonly string[] BoardAppUnknownOptionArgs = ["board", "app", "--bad"];
    private static readonly string[] BoardAppMissingRootValueArgs = ["board", "app", "--root"];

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
        BoardAppMissingRootArgs,
        BoardAppUnknownOptionArgs,
        BoardAppMissingRootValueArgs,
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

    private sealed class CliBoardProbe : IBoardProbe
    {
        public bool HasBoard(string root) => true;
    }

    // Test kind: collaboration test for board app dispatch and parsing.
    [Fact]
    public void CliBoardAppParsesAllOptionsAndBuildsTheBundle()
    {
        // Arrange
        using var fixture = new CliFixture();
        var root = fixture.Workspace.PathFor("board-root");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(fixture.Workspace.PathFor("plugin"));
        File.WriteAllText(fixture.Workspace.PathFor("plugin/package.json"), "{\"version\":\"1.2.3\"}");
        var iconPath = fixture.Workspace.PathFor("apps/board-prototype/BoardPrototype.Avalonia/macos/AppIcon.icns");
        Directory.CreateDirectory(Path.GetDirectoryName(iconPath)!);
        File.WriteAllBytes(
            iconPath,
            [
                (byte)'i', (byte)'c', (byte)'n', (byte)'s',
                0, 0, 0, 16,
                (byte)'i', (byte)'c', (byte)'1', (byte)'2',
                0, 0, 0, 8,
            ]);
        var installDirectory = fixture.Workspace.PathFor("Applications");
        fixture.Process.RunHandler = HandleBoardAppProcess;

        // Act
        var exit = fixture.Run(
        [
            "board",
            "app",
            "--root", root,
            "--identity", "Apple Development: Developer (TEAM123456)",
            "--install",
            "--install-dir", installDirectory,
        ],
        boardProbe: new CliBoardProbe(),
        installFileSystem: new SystemBoardInstallFileSystem(null, null, fixture.Workspace.PathFor("locks")));

        // Assert
        if (!OperatingSystem.IsMacOS())
        {
            Assert.Equal(1, exit);
            Assert.Contains("supported only on macOS", fixture.Error.ToString(), StringComparison.Ordinal);
            return;
        }

        Assert.Equal(0, exit);
        Assert.True(
            File.Exists(Path.Combine(
                installDirectory,
                BoardAppBundle.AppBundleName,
                "Contents",
                "MacOS",
                "BoardPrototype")));
        Assert.Contains("built BoardPrototype.app", fixture.Output.ToString(), StringComparison.Ordinal);
        Assert.Contains("installed BoardPrototype.app", fixture.Output.ToString(), StringComparison.Ordinal);
        Assert.Equal(
            "1.2.3+0123456789abcdef0123456789abcdef01234567\n",
            File.ReadAllText(Path.Combine(
                installDirectory,
                BoardAppBundle.AppBundleName,
                "Contents",
                "Resources",
                "board-version")));
        Assert.Contains(fixture.Process.Requests, request => request.FileName == "ditto");
    }

    // Test kind: collaboration test for board app default wiring and root preflight.
    [Fact]
    public void CliBoardAppUsesTheDefaultProbeAndRejectsAnEmptyRoot()
    {
        // Arrange
        using var fixture = new CliFixture();
        var root = fixture.Workspace.PathFor("empty-root");
        Directory.CreateDirectory(root);

        // Act
        var exit = fixture.Run(["board", "app", "--root", root]);

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains("not an initialized fleet board", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.Empty(fixture.Process.Requests);
        Assert.Empty(Directory.GetFileSystemEntries(root));
    }

    // Test kind: collaboration test for board app error mapping.
    [Fact]
    public void CliBoardAppReportsInvalidRootAsBoardFailure()
    {
        // Arrange
        using var fixture = new CliFixture();

        // Act
        var exit = fixture.Run(
            ["board", "app", "--root", fixture.Workspace.PathFor("missing")],
            boardProbe: new CliBoardProbe());

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains("--root directory does not exist", fixture.Error.ToString(), StringComparison.Ordinal);
    }

    private static ProcessResult HandleBoardAppProcess(ProcessRequest request) =>
        request.FileName switch
        {
            "git" when request.Arguments.Count >= 2 && request.Arguments[0] == "rev-parse" =>
                new(
                    0,
                    Encoding.UTF8.GetBytes(
                        request.Arguments.Contains("--short", StringComparer.Ordinal)
                            ? "0123456\n"
                            : "0123456789abcdef0123456789abcdef01234567\n"),
                    []),
            "dotnet" when request.Arguments.Count > 0 && request.Arguments[0] == "publish" =>
                HandleBoardPublish(request.Arguments),
            "security" when request.Arguments.Count > 0 && request.Arguments[0] == "find-identity" =>
                new(
                    0,
                    Encoding.UTF8.GetBytes(
                        "  1) FEDAA4C5F83BD9F7E57F80BF638F5FC74ECDAF2F \"Apple Development: Developer (TEAM123456)\"\n"),
                    []),
            "security" when request.Arguments.Count > 0 && request.Arguments[0] == "find-certificate" =>
                new(
                    0,
                    Encoding.UTF8.GetBytes(
                        "SHA-1 hash: FEDAA4C5F83BD9F7E57F80BF638F5FC74ECDAF2F\n"
                        + BoardAppBundleTests.CreateCertificatePem("TEAM123456")),
                    []),
            "codesign" when request.Arguments.Count > 0 => HandleBoardCodesign(request.Arguments),
            "ditto" when request.Arguments.Count == 2 => HandleBoardDitto(request.Arguments),
            _ => new ProcessResult(0, [], []),
        };

    private static ProcessResult HandleBoardPublish(IReadOnlyList<string> arguments)
    {
        var args = arguments.ToList();
        var destination = args[args.IndexOf("-o") + 1];
        Directory.CreateDirectory(destination);
        File.WriteAllText(Path.Combine(destination, "BoardPrototype"), "exe");
        return new ProcessResult(0, [], []);
    }

    private static ProcessResult HandleBoardCodesign(IReadOnlyList<string> arguments) =>
        arguments[0] == "-d"
            ? new ProcessResult(
                0,
                [],
                Encoding.UTF8.GetBytes(
                    "Authority=Apple Development: Developer (TEAM123456)\nTeamIdentifier=TEAM123456\n"))
            : new ProcessResult(0, [], []);

    private static ProcessResult HandleBoardDitto(IReadOnlyList<string> arguments)
    {
        var source = arguments[0];
        var destination = arguments[1];
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, file);
            var target = Path.Combine(destination, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }

        return new ProcessResult(0, [], []);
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
            ["uname", "cat", "dpkg", "dpkg-query", "/bin/sh", "/bin/sh", "/bin/sh"],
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

    // Test kind: true external-boundary integration test (real filesystem and signature).
    // The fixture is signed independently of the production codec.
    [Fact]
    public void ReceiptVerifyAcceptsASignedReceiptAgainstThePin()
    {
        // Arrange
        using var fixture = new CliFixture();
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var receipt = WriteSignedReceipt(fixture.Workspace, key);
        var pin = fixture.Workspace.PathFor("pin.pem");
        File.WriteAllText(pin, key.ExportSubjectPublicKeyInfoPem());

        // Act
        var exit = fixture.Run(["receipt", "verify", receipt, "--pin", pin]);

        // Assert
        Assert.Equal(0, exit);
        Assert.Contains(
            $"receipt ok: run run-cli task T-0001 head {PinnedCommit} suite e2e",
            fixture.Output.ToString(),
            StringComparison.Ordinal);
    }

    private static string WriteSignedReceipt(TestWorkspace workspace, ECDsa key)
    {
        var directory = workspace.PathFor("evidence/receipt");
        Directory.CreateDirectory(Path.Combine(directory, "files"));
        byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1];
        File.WriteAllBytes(Path.Combine(directory, "files", "after-panel.png"), png);
        var selection = Encoding.UTF8.GetBytes(
            """{"schema":"oc-fleet.vm-selection","version":1,"runId":"run-cli","driver":"tart","base":"ui-test-base","selected":"selected-vm","allowed":["selected-vm"]}""");
        File.WriteAllBytes(Path.Combine(directory, "selection.json"), selection);
        var receipt = Encoding.UTF8.GetBytes(
            $$"""{"schema":"oc-fleet.vm-receipt","version":2,"runId":"run-cli","suite":"e2e","vm":"selected-vm","completedAtUtc":"2026-01-01T12:00:00.0000000+00:00","teardownVerified":true,"selectionSha256":"{{Digest(selection)}}","files":[{"name":"after-panel.png","length":{{png.Length}},"sha256":"{{Digest(png)}}"}],"taskId":"T-0001","headSha":"{{PinnedCommit}}"}""");
        File.WriteAllBytes(Path.Combine(directory, "receipt.json"), receipt);
        File.WriteAllBytes(
            Path.Combine(directory, "receipt.sig"),
            key.SignData(receipt, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));
        return directory;
    }

    private static string Digest(byte[] content) => Convert.ToHexStringLower(SHA256.HashData(content));

    private sealed class OnePanelSource : IVmBatchSource
    {
        public IReadOnlyList<VmCapturedFile> Capture(string runId) =>
            [new VmCapturedFile("after-panel.png", [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1])];
    }

    private static string WritePin(TestWorkspace workspace, string relative, ECDsa key)
    {
        var path = workspace.PathFor(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, key.ExportSubjectPublicKeyInfoPem());
        return path;
    }

    private static string WriteSigningKey(TestWorkspace keys, ECDsa key)
    {
        var path = keys.PathFor("signing.pem");
        File.WriteAllText(path, key.ExportPkcs8PrivateKeyPem());
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        return path;
    }

    private static string[] Snapshot(string directory) => Directory
        .GetFileSystemEntries(directory, "*", SearchOption.AllDirectories)
        .Order(StringComparer.Ordinal)
        .Select(path => $"{path}|{File.GetLastWriteTimeUtc(path):O}|{(File.Exists(path) ? Digest(File.ReadAllBytes(path)) : "dir")}")
        .ToArray();

    // Test kind: collaboration guardrail: the read path must not reach any VM, process, or write port.
    [Fact]
    public void ReceiptVerifyReachesNoVmPortAndChangesNothing()
    {
        // Arrange
        using var fixture = new CliFixture
        {
            PolicyStore = new FakePolicyStore(PolicyResult.Denied("the read path must not load a policy")),
        };
        fixture.Process.RunHandler = _ => throw new InvalidOperationException("no process on the read path");
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var receipt = WriteSignedReceipt(fixture.Workspace, key);
        var pin = WritePin(fixture.Workspace, "pin.pem", key);
        var before = Snapshot(fixture.Workspace.Root);

        // Act
        var exit = fixture.Run(
            ["receipt", "verify", "evidence/receipt", "--pin", pin],
            _ => throw new InvalidOperationException("no driver on the read path"));

        // Assert
        Assert.Equal(0, exit);
        Assert.Empty(fixture.Process.Requests);
        Assert.Equal(0, fixture.RunLock.Acquired);
        Assert.Empty(fixture.RunLock.PowerGateVmIds);
        Assert.Equal(before, Snapshot(fixture.Workspace.Root));
        Assert.True(Directory.Exists(receipt));
    }

    // Test kind: state-based unit test of command usage.
    [Theory]
    [InlineData("receipt")]
    [InlineData("receipt show dir --pin file")]
    [InlineData("receipt verify dir")]
    [InlineData("receipt verify dir --key file")]
    [InlineData("receipt verify dir --pin file extra")]
    public void AMalformedReceiptCommandIsAUsageError(string commandLine)
    {
        // Arrange
        using var fixture = new CliFixture();

        // Act
        var exit = fixture.Run(commandLine.Split(' '));

        // Assert
        Assert.Equal(2, exit);
        Assert.Contains("usage: receipt verify DIR --pin FILE", fixture.Error.ToString(), StringComparison.Ordinal);
    }

    // Test kind: state-based unit test of command usage.
    [Theory]
    [InlineData(" ", "file")]
    [InlineData("dir", " ")]
    public void ABlankReceiptArgumentIsAUsageError(string directory, string pin)
    {
        // Arrange
        using var fixture = new CliFixture();

        // Act
        var exit = fixture.Run(["receipt", "verify", directory, "--pin", pin]);

        // Assert
        Assert.Equal(2, exit);
    }

    // Test kind: true external-boundary integration test of the stable rejection codes.
    [Theory]
    [InlineData("tampered", "vm_receipt_digest")]
    [InlineData("wrong-pin", "vm_receipt_signature")]
    [InlineData("absent-directory", "vm_receipt_missing")]
    [InlineData("absent-pin", "vm_receipt_pin")]
    [InlineData("pin-inside-receipt", "vm_receipt_pin")]
    public void ReceiptVerifyReportsAStableCode(string defect, string code)
    {
        // Arrange
        using var fixture = new CliFixture();
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var receipt = WriteSignedReceipt(fixture.Workspace, key);
        var pin = WritePin(fixture.Workspace, "pin.pem", defect == "wrong-pin" ? other : key);
        if (defect == "tampered")
        {
            File.AppendAllText(Path.Combine(receipt, "files", "after-panel.png"), "x");
        }

        var directory = defect == "absent-directory" ? fixture.Workspace.PathFor("absent") : receipt;
        var pinPath = defect switch
        {
            "absent-pin" => fixture.Workspace.PathFor("absent.pem"),
            "pin-inside-receipt" => WritePin(fixture.Workspace, "evidence/receipt/pin.pem", key),
            _ => pin,
        };

        // Act
        var exit = fixture.Run(["receipt", "verify", directory, "--pin", pinPath]);

        // Assert
        Assert.Equal(1, exit);
        Assert.StartsWith($"oc-fleet-vm: {code}:", fixture.Error.ToString(), StringComparison.Ordinal);
    }

    // Test kind: true external-boundary integration test of pin placement.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void APinInsideTheCurrentCheckoutIsRefused(bool markerIsDirectory)
    {
        // Arrange
        using var fixture = new CliFixture();
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var receipt = WriteSignedReceipt(fixture.Workspace, key);
        var pin = WritePin(fixture.Workspace, "pin.pem", key);
        var marker = fixture.Workspace.PathFor(".git");
        if (markerIsDirectory)
        {
            Directory.CreateDirectory(marker);
        }
        else
        {
            File.WriteAllText(marker, "gitdir: elsewhere");
        }

        // Act
        var exit = fixture.Run(["receipt", "verify", receipt, "--pin", pin]);

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains("vm_receipt_pin", fixture.Error.ToString(), StringComparison.Ordinal);
    }

    // Test kind: collaboration test of the opt-in: a key without a batch source is refused.
    [Theory]
    [InlineData("run")]
    [InlineData("run --dry-run")]
    public void ASigningKeyWithoutABatchSourceRefusesBeforeBoot(string commandLine)
    {
        // Arrange
        using var fixture = new CliFixture();
        fixture.Environment["OC_FLEET_VM_SIGNING_KEY"] = "/keys/signing.pem";

        // Act
        var exit = fixture.Run(commandLine.Split(' '));

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains("no artifact batch source", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.Empty(fixture.Driver.Operations);
    }

    // Test kind: collaboration test: the key is checked before the VM boots.
    [Fact]
    public void ASigningKeyInsideTheProjectIsRefusedBeforeBoot()
    {
        // Arrange
        using var fixture = new CliFixture();
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        fixture.Environment["OC_FLEET_VM_SIGNING_KEY"] = WriteSigningKey(fixture.Workspace, key);

        // Act
        var exit = fixture.Build(batchSource: new OnePanelSource())
            .Run(["run", "--commit", PinnedCommit, "--task", "T-0001"], fixture.Environment, fixture.Workspace.Root);

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains("must be outside", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.Empty(fixture.Driver.Operations);
    }

    // Test kind: collaboration test through the composition of runner, publisher, and reader.
    [Fact]
    public void ARunWithAKeyAndASourcePublishesAVerifiableReceipt()
    {
        // Arrange
        using var fixture = new CliFixture();
        using var keys = new TestWorkspace();
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        fixture.Environment["OC_FLEET_VM_SIGNING_KEY"] = WriteSigningKey(keys, key);
        fixture.Process.RunHandler = request => CleanCheckout(fixture.Workspace, request);

        // Act
        var exit = fixture.Build(batchSource: new OnePanelSource())
            .Run(["run", "--commit", PinnedCommit, "--task", "T-0001"], fixture.Environment, fixture.Workspace.Root);

        // Assert
        Assert.Equal(0, exit);
        var published = fixture.Workspace.PathFor("artifacts/ui-vm/run-cli/receipt");
        VmReceipt receipt = VmReceiptContract.Verify(
            new DirectoryReceiptFiles(published), key.ExportSubjectPublicKeyInfoPem());
        Assert.Equal(("run-cli", "T-0001", PinnedCommit), (receipt.RunId, receipt.TaskId, receipt.HeadSha));
    }

    // Test kind: collaboration test: a receipt is refused without a well-formed task before boot.
    [Theory]
    [InlineData("")]
    [InlineData("--task T-1")]
    public void ASigningKeyWithoutAWellFormedTaskIsRefusedBeforeBoot(string taskOption)
    {
        // Arrange
        using var fixture = new CliFixture();
        using var keys = new TestWorkspace();
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        fixture.Environment["OC_FLEET_VM_SIGNING_KEY"] = WriteSigningKey(keys, key);
        string[] args = ["run", "--commit", PinnedCommit, .. taskOption.Split(' ', StringSplitOptions.RemoveEmptyEntries)];

        // Act
        var exit = fixture.Build(batchSource: new OnePanelSource())
            .Run(args, fixture.Environment, fixture.Workspace.Root);

        // Assert
        Assert.Equal(
            (1, true, 0),
            (exit, fixture.Error.ToString().Contains("pass --task ID", StringComparison.Ordinal), fixture.Driver.Operations.Count));
    }

    // Test kind: collaboration test of the opt-in: without a key nothing is captured or published.
    [Fact]
    public void ARunWithoutAKeyPublishesNoReceipt()
    {
        // Arrange
        using var fixture = new CliFixture();

        // Act
        var exit = fixture.Build(batchSource: new OnePanelSource())
            .Run(["run"], fixture.Environment, fixture.Workspace.Root);

        // Assert
        Assert.Equal(0, exit);
        Assert.False(Directory.Exists(fixture.Workspace.PathFor("artifacts/ui-vm/run-cli/receipt")));
    }

    private const string PinnedCommit = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string PinnedTree = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    private static ProcessResult CleanCheckout(TestWorkspace workspace, ProcessRequest request) => request switch
    {
        _ when request.Arguments.Contains("worktree") => TextResult($"worktree {workspace.Root}\n"),
        _ when request.Arguments.Contains("--show-prefix") => TextResult("\n"),
        _ when request.Arguments.Contains("status") || request.Arguments.Contains("ls-tree") => TextResult(string.Empty),
        _ when request.Arguments.Contains("--is-shallow-repository") => TextResult("false\n"),
        _ when request.Arguments.Contains("--short") => TextResult("abc1234\n"),
        _ when request.Arguments.Contains("list-heads") => TextResult(PinnedCommit + " HEAD\n"),
        _ when request.Arguments.Contains(PinnedCommit + "^{tree}") => TextResult(PinnedTree + "\n"),
        _ => TextResult(PinnedCommit + "\n"),
    };

    private static string GuestStep(ExecCommand command) => command.Arguments switch
    {
        ["bash", "-c", GitGuestStaging.CheckoutScript, ..] => "checkout",
        ["bash", "-c", GitGuestStaging.VerifyScript, ..] => "verify",
        ["id", "-u"] when command.AsRoot => "channel",
        _ => string.Empty,
    };

    // Test kind: collaboration test of the order between staging, verification, and the channel.
    [Fact]
    public void APinnedRunCopiesOnlyTheBundleAndVerifiesItBeforeTheChannelStarts()
    {
        // Arrange
        using var fixture = new CliFixture();
        List<string> steps = [];
        fixture.Process.RunHandler = request => CleanCheckout(fixture.Workspace, request);
        fixture.Driver.ExecuteHandler = command =>
        {
            if (GuestStep(command) is { Length: > 0 } step)
            {
                steps.Add($"{step}:copies={fixture.Driver.CopyIns.Count}");
            }

            return CliFixture.DefaultExecute(command);
        };

        // Act
        var exit = fixture.Run(["run", "--commit", PinnedCommit]);

        // Assert
        var copy = Assert.Single(fixture.Driver.CopyIns).Split("->");
        Assert.Equal(
            (0, "checkout:copies=1,verify:copies=1,channel:copies=1", true, false),
            (exit,
                string.Join(',', steps),
                copy[1].EndsWith("/run-cli/repo-bundle", StringComparison.Ordinal),
                Directory.Exists(copy[0])));
    }

    // Test kind: contract test of the guest staging failure codes and teardown.
    [Theory]
    [InlineData("checkout", "vm_git_checkout")]
    [InlineData("verify", "vm_git_mismatch")]
    public void AFailedGuestStagingStepStopsTheRunBeforeCandidateCodeAndTearsDown(string failing, string code)
    {
        // Arrange
        using var fixture = new CliFixture();
        List<string> steps = [];
        fixture.Process.RunHandler = request => CleanCheckout(fixture.Workspace, request);
        fixture.Driver.ExecuteHandler = command =>
        {
            steps.Add(GuestStep(command));
            return GuestStep(command) == failing
                ? new ProcessResult(1, [], Encoding.UTF8.GetBytes("refused"))
                : CliFixture.DefaultExecute(command);
        };

        // Act
        var exit = fixture.Run(["run", "--commit", PinnedCommit]);

        // Assert
        Assert.Equal(
            (1, true, false, false, 1, "stop"),
            (exit,
                fixture.Error.ToString().Contains(code, StringComparison.Ordinal),
                steps.Contains("channel"),
                fixture.Driver.Executes.Exists(command => command.Arguments.Contains("test:e2e")),
                fixture.RunLock.Cleared,
                fixture.Driver.Operations[^1]));
    }

    // Test kind: collaboration test: a receipt is refused without a pinned commit before boot.
    [Fact]
    public void ASigningKeyWithoutAPinnedCommitIsRefusedBeforeBoot()
    {
        // Arrange
        using var fixture = new CliFixture();
        using var keys = new TestWorkspace();
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        fixture.Environment["OC_FLEET_VM_SIGNING_KEY"] = WriteSigningKey(keys, key);

        // Act
        var exit = fixture.Build(batchSource: new OnePanelSource())
            .Run(["run"], fixture.Environment, fixture.Workspace.Root);

        // Assert
        Assert.Equal(
            (1, true, 0),
            (exit, fixture.Error.ToString().Contains("vm_git_commit", StringComparison.Ordinal), fixture.Driver.Operations.Count));
    }

    // Test kind: contract test of the commit option.
    [Fact]
    public void ACommitOptionWithoutAValueIsAUsageError()
    {
        // Arrange
        using var fixture = new CliFixture();

        // Act
        var exit = fixture.Run(["run", "--commit"]);

        // Assert
        Assert.Equal(
            (2, true),
            (exit, fixture.Error.ToString().Contains("'--commit' needs a value", StringComparison.Ordinal)));
    }

    // Test kind: contract test of the Git request made for the installed-panel commit stamp.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheInstalledPanelStampIgnoresAmbientGitVariablesOnlyForAPinnedRun(bool pinned)
    {
        // Arrange
        using var fixture = new CliFixture();
        fixture.Process.RunHandler = request => CleanCheckout(fixture.Workspace, request);
        string[] commit = pinned ? ["--commit", PinnedCommit] : [];

        // Act
        _ = fixture.Run(["run", "--suite", "installed-panel", .. commit]);

        // Assert
        var stamp = Assert.Single(fixture.Process.Requests, request => request.Arguments.Contains("--short"));
        Assert.Equal(pinned, stamp.ScrubGitEnvironment);
    }

    // Test kind: collaboration test between the CLI, the Git candidate source, and the VM driver port.
    [Fact]
    public void APinnedRunOfADirtyWorkspaceExitsOneAndNeverBoots()
    {
        // Arrange
        using var fixture = new CliFixture();
        fixture.Process.RunHandler = request => request.Arguments.Contains("status")
            ? TextResult(" M source.txt\n")
            : CleanCheckout(fixture.Workspace, request);

        // Act
        var exit = fixture.Run(["run", "--commit", PinnedCommit]);

        // Assert
        Assert.Equal(
            (1, true, false),
            (exit,
                fixture.Error.ToString().Contains("vm_git_dirty", StringComparison.Ordinal),
                fixture.Driver.Operations.Contains("start")));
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
