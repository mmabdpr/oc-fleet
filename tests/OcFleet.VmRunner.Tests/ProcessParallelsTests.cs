using System.Formats.Tar;
using System.Text;

namespace OcFleet.VmRunner.Tests;

public sealed class ProcessParallelsTests
{
    private const string SelectedId = "11111111-2222-3333-4444-555555555555";
    private const string OtherId = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";

    // Test kind: contract test for the real OS process adapter.
    [Fact]
    public void SystemProcessPortRunsProcessCapturesOutputAndEnvironment()
    {
        // Arrange
        var port = new SystemProcessPort();
        var request = new ProcessRequest(
            "/bin/sh",
            ["-c", "printf '%s' \"$OC_TEST\"; printf err >&2; exit 3"],
            Directory.GetCurrentDirectory(),
            Environment: new Dictionary<string, string>
            {
                ["OC_TEST"] = "value",
            });

        // Act
        ProcessResult result = port.Run(request);

        // Assert
        Assert.False(result.TimedOut);
        Assert.Equal(3, result.ExitCode);
        Assert.Equal("value", result.StdOut);
        Assert.Equal("err", result.StdErr);
        Assert.False(result.Succeeded);
    }

    // Test kind: contract test for standard input handling.
    [Fact]
    public void SystemProcessPortForwardsStandardInput()
    {
        // Arrange
        var port = new SystemProcessPort();
        var request = new ProcessRequest(
            "/bin/sh",
            ["-c", "cat"],
            Directory.GetCurrentDirectory(),
            StandardInput: Encoding.UTF8.GetBytes("hello-stdin"));

        // Act
        ProcessResult result = port.Run(request);

        // Assert
        Assert.True(result.Succeeded);
        Assert.Equal("hello-stdin", result.StdOut);
    }

    // Test kind: contract test for binary standard input and output preservation.
    [Fact]
    public void SystemProcessPortPreservesBinaryStandardInputAndOutput()
    {
        // Arrange
        var port = new SystemProcessPort();
        var payload = new byte[] { 0x00, 0xff, 0x01, 0xfe, 0x7f, 0x80 };
        var request = new ProcessRequest(
            "/bin/cat",
            [],
            Directory.GetCurrentDirectory(),
            StandardInput: payload);

        // Act
        ProcessResult result = port.Run(request);

        // Assert
        Assert.True(result.Succeeded);
        Assert.Equal(payload, result.StandardOutput);
        Assert.Empty(result.StandardError);
    }

    // Test kind: contract test for process timeout handling.
    [Fact]
    public void SystemProcessPortTimesOutAndKillsTheProcess()
    {
        // Arrange
        var port = new SystemProcessPort();
        var request = new ProcessRequest(
            "/bin/sh",
            ["-c", "sleep 5"],
            Directory.GetCurrentDirectory(),
            TimeoutMilliseconds: 50);

        // Act
        ProcessResult result = port.Run(request);

        // Assert
        Assert.True(result.TimedOut);
        Assert.Equal(124, result.ExitCode);
    }

    // Test kind: state-based unit test for default command timeout.
    [Fact]
    public void ProcessRequestDefaultsToTenMinuteCommandTimeout()
    {
        // Arrange
        // Act
        var request = new ProcessRequest("dotnet", ["publish"], "/repo");

        // Assert
        Assert.Equal(600_000, request.TimeoutMilliseconds);
    }

    // Test kind: contract test for missing executables.
    [Fact]
    public void SystemProcessPortMapsMissingExecutableToProcessUnavailable()
    {
        // Arrange
        var port = new SystemProcessPort();
        var request = new ProcessRequest(
            "oc-fleet-missing-executable",
            [],
            Directory.GetCurrentDirectory());

        // Act
        ProcessUnavailableException error = Assert.Throws<ProcessUnavailableException>(() => port.Run(request));

        // Assert
        Assert.Contains("cannot start process", error.Message, StringComparison.Ordinal);
    }

    // Test kind: contract test for background process handles.
    [Fact]
    public void SystemProcessHandleReportsExitAndStderr()
    {
        // Arrange
        var port = new SystemProcessPort();
        using IProcessHandle handle = port.Start(new ProcessRequest(
            "/bin/sh",
            ["-c", "printf background-error >&2; exit 4"],
            Directory.GetCurrentDirectory()));

        // Act
        var exited = handle.WaitForExit(5000);

        // Assert
        Assert.True(exited);
        Assert.Equal(4, handle.ExitCode);
        Assert.Equal("background-error", handle.ReadStandardError());
        Assert.True(handle.HasExited);
        Assert.True(handle.Id > 0);
    }

    // Test kind: contract test for killing a running process.
    [Fact]
    public void SystemProcessHandleKillsRunningProcess()
    {
        // Arrange
        var port = new SystemProcessPort();
        using IProcessHandle handle = port.Start(new ProcessRequest(
            "/bin/sh",
            ["-c", "sleep 30"],
            Directory.GetCurrentDirectory()));

        // Act
        handle.Kill();

        // Assert
        Assert.True(handle.WaitForExit(5000));
        Assert.True(handle.HasExited);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("safe-token_1", "safe-token_1")]
    [InlineData("", "''")]
    [InlineData("a b'c", "'a b'\\''c'")]
    public void ShellQuoteQuotesIndividualTokens(string token, string expected)
    {
        // Arrange
        // Act
        var quoted = ShellQuote.Quote(token);

        // Assert
        Assert.Equal(expected, quoted);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ShellQuoteJoinsTokens()
    {
        // Arrange
        // Act
        var joined = ShellQuote.Join(["safe-token_1", "a b'c"]);

        // Assert
        Assert.Equal("safe-token_1 'a b'\\''c'", joined);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void GuestCommandFormatterBuildsSimpleCommand()
    {
        // Arrange
        var command = new ExecCommand(["npm", "run", "test:e2e"], "");

        // Act
        var line = GuestCommandFormatter.Format(command);

        // Assert
        Assert.Equal("npm run test:e2e", line);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void GuestCommandFormatterBuildsWorkingDirectoryCommand()
    {
        // Arrange
        var command = new ExecCommand(["true"], "/repo dir");

        // Act
        var line = GuestCommandFormatter.Format(command);

        // Assert
        Assert.Equal("sh -c 'cd '\\''/repo dir'\\'' && exec \"$@\"' oc-fleet-ui true", line);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void GuestCommandFormatterBuildsEnvironmentCommand()
    {
        // Arrange
        var command = new ExecCommand(["true"], "", new Dictionary<string, string> { ["Z"] = "2", ["A"] = "1" });

        // Act
        var line = GuestCommandFormatter.Format(command);

        // Assert
        Assert.Equal("sh -c 'exec \"$@\"' oc-fleet-ui env A=1 Z=2 true", line);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void GuestCommandFormatterBuildsRootEnvironmentCommand()
    {
        // Arrange
        var command = new ExecCommand(["sh", "-c", "echo hi"], "/repo", new Dictionary<string, string> { ["K"] = "V" }, AsRoot: true);

        // Act
        var line = GuestCommandFormatter.Format(command);

        // Assert
        Assert.StartsWith("sudo -n sh -c ", line, StringComparison.Ordinal);
        Assert.Contains("env K=V", line, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test for empty guest command refusal.
    [Fact]
    public void GuestCommandFormatterRefusesEmptyArguments()
    {
        // Arrange
        var command = new ExecCommand([], "/repo");

        // Act
        CommandPolicyException error = Assert.Throws<CommandPolicyException>(() => GuestCommandFormatter.Format(command));

        // Assert
        Assert.Contains("at least one argument", error.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test for isolation hardening parser.
    [Fact]
    public void ParallelsIsolationAcceptsHardenedHeadlessGuest()
    {
        // Arrange
        var json = ValidIsolationJson("selected-vm");

        // Act
        IReadOnlyList<string> problems = ParallelsIsolation.Problems(json, "selected-vm", SelectedId);

        // Assert
        Assert.Empty(problems);
    }

    // Test kind: state-based unit test for optional guest folders and false parser values.
    [Fact]
    public void ParallelsIsolationAcceptsExplicitDisabledGuestFolders()
    {
        // Arrange
        var json = ValidIsolationJson("selected-vm").Replace(
            "\"Advanced\"",
            "\"Guest Shared Folders\": {\"enabled\": false}, \"Advanced\"",
            StringComparison.Ordinal);

        // Act
        IReadOnlyList<string> problems = ParallelsIsolation.Problems(json, "selected-vm", SelectedId);

        // Assert
        Assert.Empty(problems);
    }

    [Theory]
    [InlineData("not-json", "not valid JSON")]
    [InlineData("{}", "not a JSON object array")]
    [InlineData("[]", "not a JSON object array")]
    [InlineData("[1]", "not a JSON object array")]
    [InlineData("[{\"Name\": \"selected-vm\"}]", "does not start headless")]
    public void ParallelsIsolationRejectsMalformedOrUnsafeInformation(string json, string expected)
    {
        // Arrange
        // Act
        IReadOnlyList<string> problems = ParallelsIsolation.Problems(json, "selected-vm", SelectedId);

        // Assert
        Assert.Contains(problems, problem => problem.Contains(expected, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("\"Name\": \"selected-vm\"", "\"Name\": \"other-vm\"", "identity")]
    [InlineData("\"Name\": \"selected-vm\"", "\"Name\": 1", "identity")]
    [InlineData("\"Name\": \"selected-vm\"", "\"Other\": \"selected-vm\"", "identity")]
    [InlineData("\"ID\": \"11111111-2222-3333-4444-555555555555\"", "\"ID\": \"  \"", "identity ID")]
    [InlineData("\"ID\": \"11111111-2222-3333-4444-555555555555\"", "\"ID\": 7", "identity ID")]
    [InlineData("\"ID\": \"11111111-2222-3333-4444-555555555555\",", "", "identity ID")]
    [InlineData("\"ID\": \"11111111-2222-3333-4444-555555555555\"", "\"ID\": \"not-a-uuid\"", "assigned VM UUID")]
    [InlineData("\"ID\": \"11111111-2222-3333-4444-555555555555\"", "\"ID\": \"aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee\"", "assigned VM UUID")]
    [InlineData("\"Startup view\": \"headless\"", "\"Startup view\": \"window\"", "headless")]
    [InlineData("\"Startup view\": \"headless\"", "\"Startup view\": 1", "headless")]
    [InlineData("\"Host defined sharing\": \"off\"", "\"Host defined sharing\": \"on\"", "host-defined")]
    [InlineData("\"Host Shared Folders\": {\"enabled\": false}", "\"Host Shared Folders\": {\"enabled\": true}", "host shared")]
    [InlineData("\"Host Shared Folders\": {\"enabled\": false}", "\"Host Shared Folders\": {\"enabled\": \"no\"}", "host shared")]
    [InlineData("\"Host Shared Folders\": {\"enabled\": false}", "\"Host Shared Folders\": {}", "host shared")]
    [InlineData("\"Shared Profile\": {\"enabled\": false}", "\"Shared Profile\": {\"enabled\": true}", "shared profile")]
    [InlineData("\"SmartMount\": {\"enabled\": false}", "\"SmartMount\": {\"enabled\": true}", "smart mount")]
    [InlineData("\"Host-to-guest apps sharing\": \"off\"", "\"Host-to-guest apps sharing\": \"on\"", "host-to-guest")]
    [InlineData("\"Guest-to-host apps sharing\": \"off\"", "\"Guest-to-host apps sharing\": \"on\"", "guest-to-host")]
    [InlineData("\"Shared clipboard mode\": \"off\"", "\"Shared clipboard mode\": \"on\"", "clipboard")]
    [InlineData("\"Shared cloud\": \"off\"", "\"Shared cloud\": \"on\"", "cloud")]
    [InlineData("\"Share host location\": \"off\"", "\"Share host location\": \"on\"", "host location")]
    public void ParallelsIsolationReportsEveryUnhardenedField(string oldValue, string newValue, string expected)
    {
        // Arrange
        var json = ValidIsolationJson("selected-vm").Replace(oldValue, newValue, StringComparison.Ordinal);

        // Act
        IReadOnlyList<string> problems = ParallelsIsolation.Problems(json, "selected-vm", SelectedId);

        // Assert
        Assert.Contains(problems, problem => problem.Contains(expected, StringComparison.Ordinal));
    }

    // Test kind: state-based unit test for guest shared folders validation.
    [Theory]
    [InlineData("\"Guest Shared Folders\": 3", "not verifiable")]
    [InlineData("\"Guest Shared Folders\": {\"enabled\": true}", "guest shared folders are enabled")]
    [InlineData("\"Guest Shared Folders\": {}", "guest shared folders are enabled")]
    public void ParallelsIsolationRejectsBadGuestSharedFolders(string section, string expected)
    {
        // Arrange
        var json = ValidIsolationJson("selected-vm").Replace("\"Advanced\"", section + ", \"Advanced\"", StringComparison.Ordinal);

        // Act
        IReadOnlyList<string> problems = ParallelsIsolation.Problems(json, "selected-vm", SelectedId);

        // Assert
        Assert.Contains(problems, problem => problem.Contains(expected, StringComparison.Ordinal));
    }

    // Test kind: state-based unit test for missing object sections.
    [Fact]
    public void ParallelsIsolationRejectsNonObjectSection()
    {
        // Arrange
        var json = ValidIsolationJson("selected-vm").Replace(
            "\"Startup and Shutdown\": {\"Startup view\": \"headless\"}",
            "\"Startup and Shutdown\":3",
            StringComparison.Ordinal);

        // Act
        IReadOnlyList<string> problems = ParallelsIsolation.Problems(json, "selected-vm", SelectedId);

        // Assert
        Assert.Contains(problems, problem => problem.Contains("does not start headless", StringComparison.Ordinal));
    }

    // Test kind: state-based unit test for ambiguous same-name VM lookup.
    [Fact]
    public void ParallelsIsolationRejectsAmbiguousSameNameVmList()
    {
        // Arrange
        const string json = "[{},{}]";

        // Act
        IReadOnlyList<string> problems = ParallelsIsolation.Problems(json, "selected-vm", SelectedId);

        // Assert
        Assert.Contains(problems, problem => problem.Contains("more than one VM", StringComparison.Ordinal));
    }

    // Test kind: collaboration test between Parallels adapter and fake process port.
    [Fact]
    public void ParallelsDriverCheckUsesTypedVersionCommand()
    {
        // Arrange
        var process = new FakeProcessPort
        {
            RunHandler = request => request.Arguments[0] == "--version"
                ? new ProcessResult(0, Encoding.UTF8.GetBytes("prlctl"), [])
                : new ProcessResult(0, Encoding.UTF8.GetBytes(ValidIsolationJson("selected-vm")), []),
        };
        var policy = new VmPolicy("parallels", "selected-vm", SelectedId, ["selected-vm", "a", "b"]);
        var driver = new ParallelsDriver(policy, process, "prlctl-custom", null, "/repo");

        // Act
        driver.Check();

        // Assert
        Assert.Single(process.Requests);
        Assert.Equal("prlctl-custom", process.Requests[0].FileName);
        Assert.Equal(["--version"], process.Requests[0].Arguments);
        Assert.Equal("check", process.Requests[0].AuditAction);
        Assert.Equal(30_000, process.Requests[0].TimeoutMilliseconds);
        Assert.DoesNotContain("--all", process.Requests[0].Arguments);
        Assert.DoesNotContain("selected-vm", process.Requests[0].Arguments);
    }

    // Test kind: collaboration test between Parallels adapter and fake process port.
    [Fact]
    public void ParallelsDriverVerifyIsolationUsesTypedSelectedIdCommand()
    {
        // Arrange
        var process = new FakeProcessPort
        {
            RunHandler = _ => new ProcessResult(0, Encoding.UTF8.GetBytes(ValidIsolationJson("selected-vm")), []),
        };
        var policy = new VmPolicy("parallels", "selected-vm", SelectedId, ["selected-vm", "a", "b"]);
        var driver = new ParallelsDriver(policy, process, "prlctl", null, "/repo");

        // Act
        driver.VerifyIsolation();

        // Assert
        Assert.Single(process.Requests);
        Assert.Equal(["list", "--info", "--json", SelectedId], process.Requests[0].Arguments);
        Assert.Equal("isolation", process.Requests[0].AuditAction);
        Assert.Equal(30_000, process.Requests[0].TimeoutMilliseconds);
        Assert.DoesNotContain("--all", process.Requests[0].Arguments);
        Assert.DoesNotContain("selected-vm", process.Requests[0].Arguments);
    }

    // Test kind: state-based unit test for ordinal VM name verification.
    [Fact]
    public void ParallelsIsolationRejectsCaseVariantName()
    {
        // Arrange
        var json = ValidIsolationJson("Selected-VM");

        // Act
        IReadOnlyList<string> problems = ParallelsIsolation.Problems(json, "selected-vm", SelectedId);

        // Assert
        Assert.Contains("the VM identity does not match the selected VM", problems);
    }

    // Test kind: state-based unit test for control command failures.
    [Fact]
    public void ParallelsDriverCheckMapsProcessUnavailableToDriverUnavailable()
    {
        // Arrange
        var process = new FakeProcessPort
        {
            RunHandler = _ => throw new ProcessUnavailableException("missing prlctl"),
        };
        var policy = new VmPolicy("parallels", "selected-vm", SelectedId, ["selected-vm", "a", "b"]);
        var driver = new ParallelsDriver(policy, process);

        // Act
        DriverUnavailableException error = Assert.Throws<DriverUnavailableException>(() => driver.Check());

        // Assert
        Assert.Contains("prlctl is unavailable", error.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test for control command failure details.
    [Theory]
    [InlineData(2, "denied", "denied")]
    [InlineData(2, "", "exit 2")]
    public void ParallelsDriverControlCommandReportsFailure(int exitCode, string stderr, string expected)
    {
        // Arrange
        (ParallelsDriver? driver, FakeProcessPort _) = CreateVerifiedDriver(_ =>
            new ProcessResult(exitCode, [], Encoding.UTF8.GetBytes(stderr)));

        // Act
        DriverUnavailableException error = Assert.Throws<DriverUnavailableException>(() => driver.Start());

        // Assert
        Assert.Contains(expected, error.Message, StringComparison.Ordinal);
    }

    // Test kind: contract test for target operations before verification.
    [Fact]
    public void ParallelsDriverRefusesTargetOperationsBeforeIsolationVerification()
    {
        // Arrange
        var process = new FakeProcessPort();
        var policy = new VmPolicy("parallels", "selected-vm", SelectedId, ["selected-vm", "a", "b"]);
        var driver = new ParallelsDriver(policy, process);

        // Act
        DriverUnavailableException error = Assert.Throws<DriverUnavailableException>(() => driver.Start());

        // Assert
        Assert.Contains("identity has not been verified", error.Message, StringComparison.Ordinal);
        Assert.Empty(process.Requests);
    }

    // Test kind: collaboration test for exact assigned UUID enforcement on re-verification.
    [Fact]
    public void ParallelsDriverRefusesChangedIdentityOnReverification()
    {
        // Arrange
        var verifyCount = 0;
        var process = new FakeProcessPort
        {
            RunHandler = _ =>
            {
                verifyCount++;
                var id = verifyCount == 1 ? SelectedId : OtherId;
                return new ProcessResult(
                    0,
                    Encoding.UTF8.GetBytes(ValidIsolationJson("selected-vm", id)),
                    []);
            },
        };
        var policy = new VmPolicy("parallels", "selected-vm", SelectedId, ["selected-vm", "a", "b"]);
        var driver = new ParallelsDriver(policy, process);
        driver.VerifyIsolation();

        // Act
        DriverUnavailableException error = Assert.Throws<DriverUnavailableException>(() => driver.VerifyIsolation());

        // Assert
        Assert.Contains("does not match the assigned VM UUID", error.Message, StringComparison.Ordinal);
        Assert.Equal(2, process.Requests.Count);
    }

    // Test kind: collaboration test for repeated verification of the same identity.
    [Fact]
    public void ParallelsDriverAllowsRepeatedVerificationOfSameIdentity()
    {
        // Arrange
        var process = new FakeProcessPort
        {
            RunHandler = _ => new ProcessResult(0, Encoding.UTF8.GetBytes(ValidIsolationJson("selected-vm")), []),
        };
        var policy = new VmPolicy("parallels", "selected-vm", SelectedId, ["selected-vm", "a", "b"]);
        var driver = new ParallelsDriver(policy, process);
        driver.VerifyIsolation();

        // Act
        driver.VerifyIsolation();

        // Assert
        Assert.Equal(2, process.Requests.Count);
    }

    // Test kind: contract test for isolation refusal before boot.
    [Fact]
    public void ParallelsDriverRefusesUnverifiedIsolation()
    {
        // Arrange
        var process = new FakeProcessPort
        {
            RunHandler = _ => new ProcessResult(0, Encoding.UTF8.GetBytes("{}"), []),
        };
        var policy = new VmPolicy("parallels", "selected-vm", SelectedId, ["selected-vm", "a", "b"]);
        var driver = new ParallelsDriver(policy, process);

        // Act
        DriverUnavailableException error = Assert.Throws<DriverUnavailableException>(() => driver.VerifyIsolation());

        // Assert
        Assert.Contains("isolation is unverified", error.Message, StringComparison.Ordinal);
        Assert.Equal(["list", "--info", "--json", SelectedId], process.Requests[0].Arguments);
    }

    // Test kind: collaboration test for typed start operation.
    [Fact]
    public void ParallelsDriverStartsPinnedIdentity()
    {
        // Arrange
        (ParallelsDriver? driver, FakeProcessPort? process) = CreateVerifiedDriver();

        // Act
        driver.Start();

        // Assert
        Assert.Single(process.Requests);
        Assert.Equal(["start", SelectedId], process.Requests[0].Arguments);
        Assert.Equal("start", process.Requests[0].AuditAction);
        Assert.Equal(600_000, process.Requests[0].TimeoutMilliseconds);
    }

    // Test kind: contract test that a start refused with exit 255 "not stopped" fails through the pinned allowlisted argv.
    [Fact]
    public void ParallelsDriverStartRefusedAsNotStoppedSurfacesTheRefusal()
    {
        // Arrange
        (ParallelsDriver? driver, FakeProcessPort? process) = CreateVerifiedDriver();
        process.RunHandler = _ => new ProcessResult(255, [], Encoding.UTF8.GetBytes("Unable to perform the action because the virtual machine is not stopped."));

        // Act
        VmRunnerException startError = Assert.ThrowsAny<VmRunnerException>(() => driver.Start());

        // Assert
        Assert.Contains("not stopped", startError.Message, StringComparison.Ordinal);
        Assert.Single(process.Requests);
        Assert.Equal(["start", SelectedId], process.Requests[0].Arguments);
    }

    // Test kind: contract test that the state read reports a running VM from the pinned allowlisted listing.
    [Fact]
    public void ParallelsDriverQueryStateReadsRunningFromTheListing()
    {
        // Arrange
        (ParallelsDriver? driver, FakeProcessPort? process) = CreateVerifiedDriver();
        process.RunHandler = _ => new ProcessResult(0, Encoding.UTF8.GetBytes("""[{"State":"running"}]"""), []);

        // Act
        VmPowerState state = driver.QueryState();

        // Assert
        Assert.Equal(VmPowerState.Running, state);
        Assert.Single(process.Requests);
        Assert.Equal(["list", "--info", "--json", SelectedId], process.Requests[0].Arguments);
    }

    // Test kind: collaboration test for typed stop operation.
    [Fact]
    public void ParallelsDriverStopsPinnedIdentity()
    {
        // Arrange
        (ParallelsDriver? driver, FakeProcessPort? process) = CreateVerifiedDriver();

        // Act
        driver.Stop();

        // Assert
        Assert.Single(process.Requests);
        Assert.Equal(["stop", SelectedId], process.Requests[0].Arguments);
        Assert.Equal("stop", process.Requests[0].AuditAction);
    }

    // Test kind: collaboration test for guest command execution.
    [Fact]
    public void ParallelsDriverExecutesQuotedGuestCommandsAsSelectedUser()
    {
        // Arrange
        (ParallelsDriver? driver, FakeProcessPort? process) = CreateVerifiedDriver(
            _ => new ProcessResult(0, Encoding.UTF8.GetBytes("ok"), []),
            vmUser: "guest-user");

        // Act
        ProcessResult result = driver.Execute(new ExecCommand(["npm", "run", "test:e2e"], "/repo"));

        // Assert
        Assert.Equal("ok", result.StdOut);
        ProcessRequest request = process.Requests[0];
        Assert.Equal(["exec", SelectedId, "--user", "guest-user"], request.Arguments.Take(4));
        Assert.Equal("sh -c 'cd /repo && exec \"$@\"' oc-fleet-ui npm run test:e2e", request.Arguments[4]);
        Assert.Equal("exec", request.AuditAction);
        Assert.Equal(600_000, request.TimeoutMilliseconds);
    }

    // Test kind: contract test for the root execution argv.
    [Fact]
    public void ParallelsDriverExecuteAsRootTargetsPinnedUuidAsRootWithoutSudo()
    {
        // Arrange
        (ParallelsDriver? driver, FakeProcessPort? process) = CreateVerifiedDriver(vmUser: "guest-user");

        // Act
        driver.ExecuteAsRoot(new ExecCommand(["id", "-u"], "/repo", AsRoot: true, TimeoutMilliseconds: 1234));

        // Assert
        ProcessRequest request = process.Requests.Single();
        Assert.Equal(["exec", SelectedId, "--user", "root", "sh -c 'cd /repo && exec \"$@\"' oc-fleet-ui id -u"], request.Arguments);
        Assert.Equal("exec-root", request.AuditAction);
        Assert.Equal(1234, request.TimeoutMilliseconds);
        Assert.DoesNotContain("sudo", string.Join(' ', request.Arguments), StringComparison.Ordinal);
    }

    // Test kind: contract test for the unverified-identity refusal on root execution.
    [Fact]
    public void ParallelsDriverExecuteAsRootRefusesBeforeIsolationIsVerified()
    {
        // Arrange
        var process = new FakeProcessPort();
        var policy = new VmPolicy("parallels", "selected-vm", SelectedId, ["selected-vm", "a", "b"]);
        var driver = new ParallelsDriver(policy, process);

        // Act
        DriverUnavailableException error = Assert.Throws<DriverUnavailableException>(() => driver.ExecuteAsRoot(new ExecCommand(["true"], string.Empty)));

        // Assert
        Assert.Contains("identity has not been verified", error.Message, StringComparison.Ordinal);
        Assert.Empty(process.Requests);
    }

    // Test kind: contract test that a caller-chosen audit action reaches the process port.
    [Fact]
    public void ParallelsDriverAuditsGuestCommandsUnderTheRequestedAction()
    {
        // Arrange
        (ParallelsDriver? driver, FakeProcessPort? process) = CreateVerifiedDriver();

        // Act
        _ = driver.Execute(new ExecCommand(["true"], "", AuditAction: RecoveryActions.AgentStop));

        // Assert
        Assert.Equal("agent-stop", process.Requests[0].AuditAction);
    }

    // Test kind: collaboration test for current-user execution.
    [Fact]
    public void ParallelsDriverExecutesAsCurrentUserByDefault()
    {
        // Arrange
        (ParallelsDriver? driver, FakeProcessPort? process) = CreateVerifiedDriver();

        // Act
        _ = driver.Execute(new ExecCommand(["true"], ""));

        // Assert
        Assert.Equal(["exec", SelectedId, "--current-user", "true"], process.Requests[0].Arguments);
    }

    // Test kind: collaboration test for copy in through the typed adapter.
    [Fact]
    public void ParallelsDriverCopiesWorkspaceIntoGuestWithExcludes()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var source = workspace.PathFor("src");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "keep.txt"), "keep");
        File.WriteAllText(Path.Combine(source, "skip.txt"), "skip");
        byte[]? captured = null;
        (ParallelsDriver? driver, FakeProcessPort? process) = CreateVerifiedDriver(request =>
        {
            captured = request.StandardInput;
            return new ProcessResult(0, [], []);
        });

        // Act
        driver.CopyIn(source, "/guest path", ["skip.txt"]);

        // Assert
        Assert.NotNull(captured);
        using var input = new MemoryStream(captured!);
        using var reader = new TarReader(input);
        var names = new List<string>();
        while (reader.GetNextEntry() is { } entry)
        {
            names.Add(entry.Name);
        }

        Assert.Equal(["keep.txt"], names);
        Assert.Equal(["exec", SelectedId, "--current-user"], process.Requests[0].Arguments.Take(3));
        Assert.Contains("mkdir -p", process.Requests[0].Arguments[3], StringComparison.Ordinal);
        Assert.Contains("tar -C", process.Requests[0].Arguments[3], StringComparison.Ordinal);
        Assert.Equal("copy-in", process.Requests[0].AuditAction);
        Assert.Equal(600_000, process.Requests[0].TimeoutMilliseconds);
    }

    // Test kind: collaboration test for copy in failure.
    [Fact]
    public void ParallelsDriverCopyInFailureFailsClosed()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var source = workspace.PathFor("src");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "file.txt"), "x");
        (ParallelsDriver? driver, FakeProcessPort _) = CreateVerifiedDriver(_ => new ProcessResult(5, [], []));

        // Act
        CommandPolicyException error = Assert.Throws<CommandPolicyException>(() => driver.CopyIn(source, "/guest", []));

        // Assert
        Assert.Contains("copy into the selected VM failed", error.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test for copy out through the typed adapter.
    [Fact]
    public void ParallelsDriverCopiesGuestEvidenceOutAndExtractsSafely()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var source = workspace.PathFor("guest");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "evidence.txt"), "evidence");
        var tar = new WorkspaceTar([]).Create(source);
        (ParallelsDriver? driver, FakeProcessPort? process) = CreateVerifiedDriver(_ => new ProcessResult(0, tar, []));

        // Act
        driver.CopyOut("/guest", workspace.PathFor("out"), workspace.Root);

        // Assert
        Assert.Equal("evidence", File.ReadAllText(workspace.PathFor("out/evidence.txt")));
        Assert.Equal(["exec", SelectedId, "--current-user"], process.Requests[0].Arguments.Take(3));
        Assert.Contains("tar -C /guest -c -f - .", process.Requests[0].Arguments[3], StringComparison.Ordinal);
        Assert.Equal("copy-out", process.Requests[0].AuditAction);
        Assert.Equal(600_000, process.Requests[0].TimeoutMilliseconds);
    }

    // Test kind: collaboration test for copy out failure.
    [Fact]
    public void ParallelsDriverCopyOutFailureFailsClosed()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        (ParallelsDriver? driver, FakeProcessPort _) = CreateVerifiedDriver(_ => new ProcessResult(6, [], []));

        // Act
        CommandPolicyException error = Assert.Throws<CommandPolicyException>(() => driver.CopyOut("/guest", workspace.PathFor("out"), workspace.Root));

        // Assert
        Assert.Contains("copy from the selected VM failed", error.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test for guest path probes.
    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public void ParallelsDriverMapsGuestPathProbeExitCodes(int exitCode, bool expected)
    {
        // Arrange
        (ParallelsDriver? driver, FakeProcessPort? process) = CreateVerifiedDriver(_ => new ProcessResult(exitCode, [], []));

        // Act
        var exists = driver.PathExists("/guest/file");

        // Assert
        Assert.Equal(expected, exists);
        Assert.Equal(["exec", SelectedId, "--current-user", "test -e /guest/file"], process.Requests[0].Arguments);
        Assert.Equal("path-exists", process.Requests[0].AuditAction);
        Assert.Equal(600_000, process.Requests[0].TimeoutMilliseconds);
    }

    // Test kind: collaboration test for unexpected guest path probe failure.
    [Fact]
    public void ParallelsDriverRejectsUnexpectedGuestPathProbeExit()
    {
        // Arrange
        (ParallelsDriver? driver, FakeProcessPort _) = CreateVerifiedDriver(_ => new ProcessResult(7, [], []));

        // Act
        CommandPolicyException error = Assert.Throws<CommandPolicyException>(() => driver.PathExists("/guest/file"));

        // Assert
        Assert.Contains("guest path probe failed", error.Message, StringComparison.Ordinal);
    }

    internal static (ParallelsDriver Driver, FakeProcessPort Process) CreateVerifiedDriver(
        Func<ProcessRequest, ProcessResult>? targetHandler = null,
        string? vmUser = null,
        string prlctl = "prlctl",
        string workingDirectory = "")
    {
        var process = new FakeProcessPort();
        process.RunHandler = request =>
        {
            if (request.Arguments.Count > 0 && request.Arguments[0] == "list")
            {
                return new ProcessResult(0, Encoding.UTF8.GetBytes(ValidIsolationJson("selected-vm")), []);
            }

            return targetHandler is null ? new ProcessResult(0, [], []) : targetHandler(request);
        };
        var policy = new VmPolicy("parallels", "selected-vm", SelectedId, ["selected-vm", "a", "b"]);
        var driver = new ParallelsDriver(policy, process, prlctl, vmUser, workingDirectory);
        driver.VerifyIsolation();
        process.Requests.Clear();
        return (driver, process);
    }

    internal static string ValidIsolationJson(string name, string id = SelectedId) =>
        $$"""
        [
          {
            "ID": "{{id}}",
            "Name": "{{name}}",
            "Startup and Shutdown": {"Startup view": "headless"},
            "Host Shared Folders": {"enabled": false},
            "Host defined sharing": "off",
            "Shared Profile": {"enabled": false},
            "SmartMount": {"enabled": false},
            "Shared Applications": {
              "Host-to-guest apps sharing": "off",
              "Guest-to-host apps sharing": "off"
            },
            "Miscellaneous Sharing": {
              "Shared clipboard mode": "off",
              "Shared cloud": "off"
            },
            "Advanced": {"Share host location": "off"}
          }
        ]
        """;
}
