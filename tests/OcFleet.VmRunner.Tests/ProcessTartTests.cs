using System.Formats.Tar;
using System.Text;

namespace OcFleet.VmRunner.Tests;

public sealed class ProcessTartTests
{
    private const string Selected = "selected-clone";
    private const string UbuntuBase = "ui-test-base-ubuntu-26.04";

    private static readonly VmPolicy Policy =
        new("tart", Selected, "ui-test-base", [Selected, "clone-a", "clone-b"]);

    private static readonly VmPolicy UbuntuPolicy =
        new("tart", Selected, UbuntuBase, [Selected, "clone-a", "clone-b"]);

    private static string StatusForBase(
        string baseName,
        string baseState = "stopped",
        params (string Name, string State)[] rows)
    {
        var text = new StringBuilder("Source Name Disk Size Accessed State\n");
        text.Append("local  ").Append(baseName).Append(" 100 GB 32 GB 25 minutes ago ").Append(baseState).Append('\n');
        foreach ((string name, string state) in rows)
        {
            if (name != baseName)
            {
                text.Append("local  ").Append(name).Append(" 100 GB 32 GB 1 minute ago ").Append(state).Append('\n');
            }
        }

        return text.ToString();
    }

    private static string Status(params (string Name, string State)[] rows) =>
        StatusForBase("ui-test-base", rows: rows);

    private static ProcessResult StatusResult(params (string Name, string State)[] rows) =>
        new(0, Encoding.UTF8.GetBytes(Status(rows)), []);

    private static bool IsStatusRequest(ProcessRequest request) =>
        request.AuditAction is "isolation" or "state";

    private static string? TartGuestProgram(ProcessRequest request)
    {
        if (request.Arguments.Count < 2 || request.Arguments[0] != "exec")
        {
            return null;
        }

        var tartUiName = request.Arguments[1];
        var rest = request.Arguments.Skip(2).ToList();
        if (rest.Count > 0 && rest[0] == "--")
        {
            rest.RemoveAt(0);
        }

        var tartArguments = new List<string> { tartUiName };
        tartArguments.AddRange(rest);
        var index = 0;
        while (index < tartArguments.Count && tartArguments[index].StartsWith('-', StringComparison.Ordinal))
        {
            index++;
        }

        index++;
        return index < tartArguments.Count ? tartArguments[index] : null;
    }

    private sealed class FailingStartIntentAuditLog(IAuditLog inner) : IAuditLog
    {
        public void Append(AuditRecord record)
        {
            if (record.Action == "start" && record.Phase == "intent")
            {
                throw new AuditFailedException("audit unavailable");
            }

            inner.Append(record);
        }
    }

    private sealed class FailingStartResultAuditLog(IAuditLog inner) : IAuditLog
    {
        public void Append(AuditRecord record)
        {
            if (record.Action == "start" && record.Phase == "result")
            {
                throw new AuditFailedException("result audit unavailable");
            }

            inner.Append(record);
        }
    }

    private sealed class FailingProbeStateIntentAuditLog(IAuditLog inner) : IAuditLog
    {
        private bool _startResultSeen;

        public void Append(AuditRecord record)
        {
            if (record.Action == "start" && record.Phase == "result")
            {
                _startResultSeen = true;
            }

            if (_startResultSeen && record.Action == "state" && record.Phase == "intent")
            {
                throw new AuditFailedException("probe audit unavailable");
            }

            inner.Append(record);
        }
    }

    private static void WriteCloneIdentity(string tartHome, string clone, string macAddress)
    {
        var directory = Path.Combine(tartHome, "vms", clone);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "config.json");
        File.WriteAllText(path, $"{{\"macAddress\":\"{macAddress}\"}}");
    }

    private static TartDriver CreateDriver(
        FakeProcessPort process,
        string receiptDirectory,
        VmPolicy? policy = null,
        Action<TimeSpan>? delay = null,
        string tartUi = "tart-ui",
        bool skipModes = false,
        string? tartHome = null) =>
        new(policy ?? Policy, process, receiptDirectory, tartUi, "/repo", skipModes, delay, tartHome);

    private static (TartDriver Driver, FakeProcessPort Process, TestWorkspace Workspace) Verified(
        Func<ProcessRequest, ProcessResult>? handler = null,
        VmPolicy? policy = null,
        Action<TimeSpan>? delay = null,
        bool skipModes = false)
    {
        var workspace = new TestWorkspace();
        var actualPolicy = policy ?? Policy;
        var tartHome = workspace.PathFor("tart");
        WriteCloneIdentity(tartHome, actualPolicy.Selected, "test-identity");
        var process = new FakeProcessPort
        {
            RunHandler = handler ?? (_ => new ProcessResult(0, Encoding.UTF8.GetBytes(StatusForBase(actualPolicy.SelectedId)), [])),
        };
        var driver = CreateDriver(process, workspace.PathFor("receipts"), actualPolicy, delay, skipModes: skipModes, tartHome: tartHome);
        driver.VerifyIsolation();
        return (driver, process, workspace);
    }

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

    // Test kind: state-based unit test for Tart state parsing.
    [Theory]
    [InlineData("running", "Running")]
    [InlineData("stopped", "Stopped")]
    [InlineData("suspended", "Suspended")]
    [InlineData("paused", "Paused")]
    [InlineData("RUNNING", "Running")]
    public void TartStateParsesSupportedStates(string state, string expectedName)
    {
        // Arrange
        var output = Status((Selected, state));

        // Act
        var parsed = TartState.Parse(output, Selected);

        // Assert
        Assert.Equal(Enum.Parse<VmPowerState>(expectedName), parsed);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void TartStateTreatsAbsentCloneAsStopped()
    {
        // Arrange
        var output = Status();

        // Act
        var reading = TartState.Read(output, Selected);

        // Assert
        Assert.Equal(VmPowerState.Stopped, reading.State);
        Assert.False(reading.Exists);
        Assert.False(reading.Ambiguous);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void TartStateIgnoresOciRowsAndReportsUnknownStatus()
    {
        // Arrange
        var output = Status((Selected, "starting"))
            .Replace("Source Name Disk Size Accessed State\n", "Source Name Disk Size Accessed State\noci ghcr.io/example/image 1 GB 1 GB 1 minute ago running\n", StringComparison.Ordinal);

        // Act
        var reading = TartState.Read(output, Selected);

        // Assert
        Assert.Equal(VmPowerState.Unknown, reading.State);
        Assert.Equal("starting", reading.Status);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("")]
    [InlineData("not a listing")]
    [InlineData("Source Name Disk Size Accessed State\nbroken")]
    [InlineData("Source Name Disk Size Accessed State\nlocal only-two")]
    public void TartStateRejectsMalformedListing(string output)
    {
        // Arrange
        // Act
        var reading = TartState.Read(output, Selected);

        // Assert
        Assert.Equal(VmPowerState.Unknown, reading.State);
        Assert.True(reading.Malformed);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void TartStateReportsAmbiguousRows()
    {
        // Arrange
        var output = Status((Selected, "running"))
            + $"local  {Selected} 100 GB 32 GB 2 minutes ago stopped\n";

        // Act
        var reading = TartState.Read(output, Selected);

        // Assert
        Assert.True(reading.Ambiguous);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void TartStateSanitizeKeepsSafeToken()
    {
        // Arrange
        var text = "ok-value";

        // Act
        var sanitized = TartState.Sanitize(text);

        // Assert
        Assert.Equal("ok-value", sanitized);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void TartStateSanitizeReplacesUnsafeCharactersAndTruncatesLongStatus()
    {
        // Arrange
        var longState = new string('x', 60) + "?!";

        // Act
        var sanitized = TartState.Sanitize(longState);

        // Assert
        Assert.Equal(40, sanitized.Length);
        Assert.DoesNotContain("?", sanitized, StringComparison.Ordinal);
    }

    // Test kind: collaboration test between Tart adapter and fake process port.
    [Fact]
    public void TartDriverCheckUsesTartUiHelp()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var process = new FakeProcessPort();
        var driver = CreateDriver(process, workspace.Root, tartUi: "tart-ui-custom");

        // Act
        driver.Check();

        // Assert
        Assert.Equal("tart-ui-custom", process.Requests[0].FileName);
        Assert.Equal(["--help"], process.Requests[0].Arguments);
        Assert.Equal("check", process.Requests[0].AuditAction);
    }

    // Test kind: collaboration test between Tart adapter and fake process port.
    [Fact]
    public void TartDriverCheckMapsProcessUnavailableToDriverUnavailable()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var process = new FakeProcessPort
        {
            RunHandler = _ => throw new ProcessUnavailableException("missing tart-ui"),
        };
        var driver = CreateDriver(process, workspace.Root);

        // Act
        DriverUnavailableException error = Assert.Throws<DriverUnavailableException>(() => driver.Check());

        // Assert
        Assert.Contains("tart-ui is unavailable", error.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test between Tart adapter and fake process port.
    [Theory]
    [InlineData("boom", "boom")]
    [InlineData("", "exit 2")]
    public void TartDriverCheckReportsNonzeroExitWithStderrOrExit(string stderr, string expected)
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var process = new FakeProcessPort
        {
            RunHandler = _ => new ProcessResult(2, [], Encoding.UTF8.GetBytes(stderr)),
        };
        var driver = CreateDriver(process, workspace.Root);

        // Act
        DriverUnavailableException error = Assert.Throws<DriverUnavailableException>(() => driver.Check());

        // Assert
        Assert.Contains(expected, error.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test between Tart adapter and fake process port.
    [Fact]
    public void TartDriverVerifyIsolationPinsBaseAndSelectedClone()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var process = new FakeProcessPort
        {
            RunHandler = _ => new ProcessResult(0, Encoding.UTF8.GetBytes(Status()), []),
        };
        var driver = CreateDriver(process, workspace.Root);

        // Act
        driver.VerifyIsolation();

        // Assert
        Assert.Equal("tart-ui", process.Requests[0].FileName);
        Assert.Equal(["status"], process.Requests[0].Arguments);
        Assert.Equal("isolation", process.Requests[0].AuditAction);
    }

    // Test kind: collaboration test between Tart adapter and fake process port.
    [Theory]
    [InlineData("Source Name Disk Size Accessed State\nlocal selected-clone 1 GB 1 GB now stopped\n", "missing")]
    [InlineData("Source Name Disk Size Accessed State\nlocal ui-test-base 1 GB 1 GB now running\nlocal selected-clone 1 GB 1 GB now stopped\n", "must remain stopped")]
    [InlineData("Source Name Disk Size Accessed State\nlocal ui-test-base 1 GB 1 GB now stopped\nlocal ui-test-base 1 GB 1 GB now stopped\nlocal selected-clone 1 GB 1 GB now stopped\n", "ambiguous")]
    [InlineData("Source Name Disk Size Accessed State\nlocal ui-test-base 1 GB 1 GB now stopped\nlocal selected-clone 1 GB 1 GB now stopped\nlocal selected-clone 1 GB 1 GB now stopped\n", "ambiguous")]
    [InlineData("Source Name Disk Size Accessed State\nlocal ui-test-base 1 GB 1 GB now stopped\nlocal selected-clone 1 GB 1 GB now starting\n", "unsupported status")]
    [InlineData("Source Name Disk Size Accessed State\nlocal ui-test-base 1 GB 1 GB now stopped\nlocal selected-clone 1 GB 1 GB now stopped\nlocal other 1 GB 1 GB now stopped\n", "allowlisted")]
    public void TartDriverVerifyIsolationRejectsUnsafeOrAmbiguousState(string status, string expected)
    {
        // Arrange
        var process = new FakeProcessPort
        {
            RunHandler = _ => new ProcessResult(0, Encoding.UTF8.GetBytes(status), []),
        };
        using var workspace = new TestWorkspace();
        var policy = expected == "allowlisted"
            ? new VmPolicy("tart", "outside", "ui-test-base", [Selected, "clone-a", "clone-b"])
            : Policy;
        var driver = CreateDriver(process, workspace.Root, policy);

        // Act
        DriverUnavailableException error = Assert.Throws<DriverUnavailableException>(() => driver.VerifyIsolation());

        // Assert
        Assert.Contains(expected, error.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test between Tart adapter and fake process port.
    [Fact]
    public void TartDriverVerifyIsolationRejectsMalformedListing()
    {
        // Arrange
        var process = new FakeProcessPort
        {
            RunHandler = _ => new ProcessResult(0, Encoding.UTF8.GetBytes("garbage"), []),
        };
        using var workspace = new TestWorkspace();
        var driver = CreateDriver(process, workspace.Root);

        // Act
        DriverUnavailableException error = Assert.Throws<DriverUnavailableException>(() => driver.VerifyIsolation());

        // Assert
        Assert.Contains("malformed", error.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test between Tart adapter and fake process port.
    [Theory]
    [InlineData("missing", "missing")]
    [InlineData("only-mac", "missing")]
    [InlineData("duplicate", "ambiguous")]
    [InlineData("running", "must remain stopped")]
    public void TartDriverVerifyIsolationRequiresConfiguredUbuntuBaseStoppedOnce(string scenario, string expected)
    {
        // Arrange
        string status = scenario switch
        {
            "missing" =>
                "Source Name Disk Size Accessed State\n"
                + "local selected-clone 1 GB 1 GB now stopped\n",
            "only-mac" => Status((Selected, "stopped")),
            "duplicate" =>
                "Source Name Disk Size Accessed State\n"
                + "local ui-test-base-ubuntu-26.04 1 GB 1 GB now stopped\n"
                + "local ui-test-base-ubuntu-26.04 1 GB 1 GB now stopped\n"
                + "local selected-clone 1 GB 1 GB now stopped\n",
            "running" => StatusForBase(UbuntuBase, "running", (Selected, "stopped")),
            _ => throw new InvalidOperationException(scenario),
        };
        var process = new FakeProcessPort
        {
            RunHandler = _ => new ProcessResult(0, Encoding.UTF8.GetBytes(status), []),
        };
        using var workspace = new TestWorkspace();
        var driver = CreateDriver(process, workspace.Root, UbuntuPolicy);

        // Act
        DriverUnavailableException error = Assert.Throws<DriverUnavailableException>(() => driver.VerifyIsolation());

        // Assert
        Assert.Contains(expected, error.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test between Tart adapter and fake process port.
    [Fact]
    public void TartDriverVerifyIsolationAcceptsStoppedConfiguredUbuntuBase()
    {
        // Arrange
        string status = "Source Name Disk Size Accessed State\n"
            + "local ui-test-base 1 GB 1 GB now running\n"
            + "local ui-test-base-ubuntu-26.04 1 GB 1 GB now stopped\n"
            + "local selected-clone 1 GB 1 GB now stopped\n";
        var process = new FakeProcessPort
        {
            RunHandler = _ => new ProcessResult(0, Encoding.UTF8.GetBytes(status), []),
        };
        using var workspace = new TestWorkspace();
        var driver = CreateDriver(process, workspace.Root, UbuntuPolicy);

        // Act
        driver.VerifyIsolation();

        // Assert
        ProcessRequest request = Assert.Single(process.Requests);
        Assert.Equal("isolation", request.AuditAction);
        Assert.Equal(["status"], request.Arguments);
    }

    // Test kind: collaboration test between Tart adapter and fake process port.
    [Theory]
    [InlineData("selected-clone", "other-base", "selectedId")]
    [InlineData("ui-test-base-ubuntu-26.04", "ui-test-base-ubuntu-26.04", "reserved base")]
    [InlineData("UI-TEST-BASE", "ui-test-base", "reserved base")]
    public void TartDriverVerifyIsolationRejectsHandBuiltUnknownOrReservedPolicyWithoutDispatch(
        string selected,
        string selectedId,
        string expected)
    {
        // Arrange
        var policy = new VmPolicy("tart", selected, selectedId, [selected, "a", "b"]);
        var process = new FakeProcessPort
        {
            RunHandler = _ => StatusResult((Selected, "stopped")),
        };
        using var workspace = new TestWorkspace();
        var driver = CreateDriver(process, workspace.Root, policy);

        // Act
        DriverUnavailableException error = Assert.Throws<DriverUnavailableException>(() => driver.VerifyIsolation());

        // Assert
        Assert.Contains(expected, error.Message, StringComparison.Ordinal);
        Assert.Empty(process.Requests);
    }

    // Test kind: contract test between the Tart adapter and its process port; tart-ui stop can
    // exit zero while the clone is still running, so stop re-reads the power state and refuses to
    // mark the receipt stopped.
    [Fact]
    public void TartDriverStopThrowsAndKeepsStartedReceiptWhenCloneIsStillRunning()
    {
        // Arrange
        (TartDriver driver, FakeProcessPort process, TestWorkspace workspace) = Verified();
        using var _ = workspace;
        driver.Start();
        process.RunHandler = request => request.AuditAction switch
        {
            "stop" => new ProcessResult(0, [], []),
            "stop-verify" => StatusResult((Selected, "running")),
            _ => new ProcessResult(0, [], []),
        };
        process.Requests.Clear();

        // Act
        DriverUnavailableException error = Assert.Throws<DriverUnavailableException>(() => driver.Stop());

        // Assert
        Assert.Contains("Running", error.Message, StringComparison.Ordinal);
        Assert.Equal(["stop", "stop-verify"], process.Requests.Select(request => request.AuditAction));
        Assert.True(driver.HasOwnedClone());
        var receipt = File.ReadAllText(workspace.PathFor($"receipts/clone-{Selected}.receipt"));
        Assert.Contains("state=started", receipt, StringComparison.Ordinal);
    }

    // Test kind: collaboration test between Tart adapter and fake process port.
    [Fact]
    public void TartDriverRefusesTargetOperationsBeforeIsolationVerification()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var driver = CreateDriver(new FakeProcessPort(), workspace.Root);

        // Act
        DriverUnavailableException error = Assert.Throws<DriverUnavailableException>(() => driver.QueryState());

        // Assert
        Assert.Contains("not been isolation-verified", error.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test between Tart adapter and fake process port; one verb per case.
    [Theory]
    [InlineData("query-state")]
    [InlineData("clone-exists")]
    [InlineData("has-owned")]
    [InlineData("has-receipt")]
    [InlineData("start")]
    [InlineData("stop")]
    [InlineData("delete")]
    [InlineData("execute")]
    [InlineData("execute-as-root")]
    [InlineData("copy-in")]
    [InlineData("copy-out")]
    [InlineData("path-exists")]
    public void TartDriverRefusesEveryTargetOperationBeforeIsolationVerification(string operation)
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var process = new FakeProcessPort();
        var driver = CreateDriver(process, workspace.Root);

        // Act
        DriverUnavailableException error = Assert.Throws<DriverUnavailableException>(
            () => RunUnverifiedOperation(driver, operation, workspace.Root));

        // Assert
        Assert.Contains("not been isolation-verified", error.Message, StringComparison.Ordinal);
        Assert.Empty(process.Requests);
    }

    private static readonly Dictionary<string, Action<TartDriver, string>> UnverifiedOperations =
        new Dictionary<string, Action<TartDriver, string>>(StringComparer.Ordinal)
        {
            ["query-state"] = (driver, _) => driver.QueryState(),
            ["clone-exists"] = (driver, _) => driver.CloneExists(),
            ["has-owned"] = (driver, _) => driver.HasOwnedClone(),
            ["has-receipt"] = (driver, _) => driver.HasCloneReceipt(),
            ["start"] = (driver, _) => driver.Start(),
            ["stop"] = (driver, _) => driver.Stop(),
            ["delete"] = (driver, _) => driver.Delete(),
            ["execute"] = (driver, _) => driver.Execute(new ExecCommand(["true"], "")),
            ["execute-as-root"] = (driver, _) => driver.ExecuteAsRoot(new ExecCommand(["true"], "")),
            ["copy-in"] = (driver, directory) => driver.CopyIn(directory, "/guest", []),
            ["copy-out"] = (driver, directory) => driver.CopyOut("/guest", directory, directory),
            ["path-exists"] = (driver, _) => driver.PathExists("/guest"),
        };

    private static void RunUnverifiedOperation(TartDriver driver, string operation, string directory) =>
        UnverifiedOperations[operation](driver, directory);

    // Test kind: collaboration test between Tart adapter and fake process port.
    [Fact]
    public void TartDriverQueryStateReadsSelectedCloneAndRefusesBadOutput()
    {
        // Arrange
        var process = new FakeProcessPort
        {
            RunHandler = _ => new ProcessResult(0, Encoding.UTF8.GetBytes(Status((Selected, "running"))), []),
        };
        using var workspace = new TestWorkspace();
        var driver = CreateDriver(process, workspace.Root);
        driver.VerifyIsolation();

        // Act
        VmPowerState state = driver.QueryState();

        // Assert
        Assert.Equal(VmPowerState.Running, state);
        Assert.Equal(["status"], process.Requests[^1].Arguments);
    }

    // Test kind: collaboration test between Tart adapter and fake process port.
    [Theory]
    [InlineData("garbage", "malformed")]
    [InlineData("Source Name Disk Size Accessed State\nlocal ui-test-base 1 GB 1 GB now stopped\nlocal selected-clone 1 GB 1 GB now stopped\nlocal selected-clone 1 GB 1 GB now stopped\n", "appears more than once")]
    [InlineData("Source Name Disk Size Accessed State\nlocal ui-test-base 1 GB 1 GB now stopped\nlocal selected-clone 1 GB 1 GB now weird\n", "unsupported status")]
    public void TartDriverQueryStateRejectsMalformedAmbiguousOrUnknownOutput(string status, string expected)
    {
        // Arrange
        var process = new FakeProcessPort
        {
            RunHandler = request => request.AuditAction == "isolation"
                ? new ProcessResult(0, Encoding.UTF8.GetBytes(Status()), [])
                : new ProcessResult(0, Encoding.UTF8.GetBytes(status), []),
        };
        using var workspace = new TestWorkspace();
        var driver = CreateDriver(process, workspace.Root);
        driver.VerifyIsolation();

        // Act
        DriverUnavailableException error = Assert.Throws<DriverUnavailableException>(() => driver.QueryState());

        // Assert
        Assert.Contains(expected, error.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test between Tart adapter and fake process port.
    [Fact]
    public void TartDriverCloneExistsReportsFalseWhenSelectedIsAbsent()
    {
        // Arrange
        var process = new FakeProcessPort
        {
            RunHandler = _ => new ProcessResult(0, Encoding.UTF8.GetBytes(Status()), []),
        };
        using var workspace = new TestWorkspace();
        var driver = CreateDriver(process, workspace.Root);
        driver.VerifyIsolation();

        // Act
        var exists = driver.CloneExists();

        // Assert
        Assert.False(exists);
    }

    // Test kind: collaboration test between Tart adapter and fake process port.
    [Fact]
    public void TartDriverQueryStateTreatsAbsentCloneAsStopped()
    {
        // Arrange
        var process = new FakeProcessPort
        {
            RunHandler = _ => new ProcessResult(0, Encoding.UTF8.GetBytes(Status()), []),
        };
        using var workspace = new TestWorkspace();
        var driver = CreateDriver(process, workspace.Root);
        driver.VerifyIsolation();

        // Act
        VmPowerState state = driver.QueryState();

        // Assert
        Assert.Equal(VmPowerState.Stopped, state);
    }

    // Test kind: collaboration test between Tart adapter and fake process port.
    [Fact]
    public void TartDriverQueryStateDemotesStartedReceiptWhenCloneStoppedOutsideRunner()
    {
        // Arrange
        (TartDriver driver, FakeProcessPort process, TestWorkspace workspace) = Verified();
        using var _ = workspace;
        driver.Start();
        process.RunHandler = request => IsStatusRequest(request)
            ? StatusResult((Selected, "stopped"))
            : new ProcessResult(0, [], []);

        // Act
        VmPowerState state = driver.QueryState();

        // Assert
        Assert.Equal(VmPowerState.Stopped, state);
        Assert.False(driver.HasOwnedClone());
        Assert.True(driver.HasCloneReceipt());
        var receipt = File.ReadAllText(workspace.PathFor($"receipts/clone-{Selected}.receipt"));
        Assert.Contains("state=stopped", receipt, StringComparison.Ordinal);
    }

    // Test kind: collaboration test between Tart adapter and fake process port.
    [Fact]
    public void TartDriverQueryStateLeavesPendingReceiptWhenCloneExistsStopped()
    {
        // Arrange
        (TartDriver driver, FakeProcessPort process, TestWorkspace workspace) = Verified();
        using var _ = workspace;
        var receiptDirectory = workspace.PathFor("receipts");
        Directory.CreateDirectory(receiptDirectory);
        var receiptPath = Path.Combine(receiptDirectory, $"clone-{Selected}.receipt");
        File.WriteAllText(
            receiptPath,
            $"clone={Selected}\nbase=ui-test-base\nhome={workspace.PathFor("tart")}\nstate=pending\nidentity=\n");
        process.RunHandler = request => IsStatusRequest(request)
            ? StatusResult((Selected, "stopped"))
            : new ProcessResult(0, [], []);

        // Act
        VmPowerState state = driver.QueryState();

        // Assert
        Assert.Equal(VmPowerState.Stopped, state);
        var receipt = File.ReadAllText(receiptPath);
        Assert.Contains("state=pending", receipt, StringComparison.Ordinal);
    }

    // Test kind: collaboration test between Tart adapter and fake process port.
    [Fact]
    public void TartDriverQueryStateLeavesStartedReceiptWhenCloneIsAbsent()
    {
        // Arrange
        (TartDriver driver, FakeProcessPort process, TestWorkspace workspace) = Verified();
        using var _ = workspace;
        driver.Start();
        process.RunHandler = request => IsStatusRequest(request)
            ? StatusResult()
            : new ProcessResult(0, [], []);

        // Act
        VmPowerState state = driver.QueryState();

        // Assert
        Assert.Equal(VmPowerState.Stopped, state);
        Assert.True(driver.HasOwnedClone());
        var receipt = File.ReadAllText(workspace.PathFor($"receipts/clone-{Selected}.receipt"));
        Assert.Contains("state=started", receipt, StringComparison.Ordinal);
    }

    // Test kind: collaboration test between Tart adapter and fake process port.
    [Fact]
    public void TartDriverCloneExistsReportsTrueWhenSelectedIsListed()
    {
        // Arrange
        var process = new FakeProcessPort
        {
            RunHandler = request => request.AuditAction == "isolation"
                ? new ProcessResult(0, Encoding.UTF8.GetBytes(Status()), [])
                : new ProcessResult(0, Encoding.UTF8.GetBytes(Status((Selected, "stopped"))), []),
        };
        using var workspace = new TestWorkspace();
        var driver = CreateDriver(process, workspace.Root);
        driver.VerifyIsolation();

        // Act
        var exists = driver.CloneExists();

        // Assert
        Assert.True(exists);
    }

    // Test kind: collaboration test between Tart adapter and fake process port.
    [Theory]
    [InlineData("garbage", "malformed")]
    [InlineData("duplicate", "appears more than once")]
    public void TartDriverCloneExistsRejectsMalformedOrAmbiguousListing(string kind, string expected)
    {
        // Arrange
        var listing = kind == "duplicate"
            ? Status((Selected, "stopped")) + $"local  {Selected} 100 GB 32 GB 1 minute ago stopped\n"
            : "garbage";
        var process = new FakeProcessPort
        {
            RunHandler = request => request.AuditAction == "isolation"
                ? new ProcessResult(0, Encoding.UTF8.GetBytes(Status()), [])
                : new ProcessResult(0, Encoding.UTF8.GetBytes(listing), []),
        };
        using var workspace = new TestWorkspace();
        var driver = CreateDriver(process, workspace.Root);
        driver.VerifyIsolation();

        // Act
        DriverUnavailableException error = Assert.Throws<DriverUnavailableException>(() => driver.CloneExists());

        // Assert
        Assert.Contains(expected, error.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test between Tart adapter and fake process port.
    [Fact]
    public void TartDriverReceiptPathSanitizesUnsafeDirectPolicyNames()
    {
        // Arrange
        var policy = new VmPolicy("tart", "selected/clone", "ui-test-base", ["selected/clone", "a", "b"]);
        var process = new FakeProcessPort
        {
            RunHandler = request => request.AuditAction switch
            {
                "isolation" => new ProcessResult(0, Encoding.UTF8.GetBytes(
                    "Source Name Disk Size Accessed State\n"
                    + "local ui-test-base 100 GB 32 GB 25 minutes ago stopped\n"
                    + "local selected/clone 100 GB 32 GB 1 minute ago stopped\n"), []),
                "state" => StatusResult(),
                _ => new ProcessResult(0, [], []),
            },
        };
        using var workspace = new TestWorkspace();
        var tartHome = workspace.PathFor("tart");
        WriteCloneIdentity(tartHome, "selected/clone", "test-identity");
        var driver = CreateDriver(process, workspace.PathFor("receipts"), policy, tartHome: tartHome);
        driver.VerifyIsolation();

        // Act
        driver.Start();

        // Assert
        Assert.True(File.Exists(workspace.PathFor("receipts/clone-selected_clone.receipt")));
    }

    // Test kind: collaboration test between Tart adapter and fake process port.
    [Fact]
    public void TartDriverStartClonesBaseAndWritesOwnershipReceipt()
    {
        // Arrange
        (TartDriver driver, FakeProcessPort process, TestWorkspace workspace) = Verified();
        using var _ = workspace;

        // Act
        driver.Start();

        // Assert
        Assert.Equal(["new", Selected], process.Requests[^1].Arguments);
        Assert.Equal("start", process.Requests[^1].AuditAction);
        Assert.Equal("ui-test-base", process.Requests[^1].Environment!["TART_UI_BASE"]);
        Assert.All(process.Requests, request => Assert.Equal(workspace.PathFor("tart"), request.Environment?["TART_HOME"]));
        Assert.True(driver.HasOwnedClone());
    }

    // Test kind: collaboration test between Tart adapter and fake process port.
    [Fact]
    public void TartDriverStartClonesUbuntuBaseAndSendsBaseName()
    {
        // Arrange
        (TartDriver driver, FakeProcessPort process, TestWorkspace workspace) = Verified(
            policy: UbuntuPolicy,
            handler: request => request.AuditAction == "start"
                ? new ProcessResult(0, [], [])
                : new ProcessResult(0, Encoding.UTF8.GetBytes(StatusForBase(UbuntuBase)), []));
        using var _ = workspace;

        // Act
        driver.Start();

        // Assert
        Assert.Equal(["new", Selected], process.Requests[^1].Arguments);
        Assert.Equal("start", process.Requests[^1].AuditAction);
        Assert.Equal(UbuntuBase, process.Requests[^1].Environment!["TART_UI_BASE"]);
        Assert.True(driver.HasOwnedClone());
    }

    // Test kind: collaboration test between Tart adapter and fake process port.
    [Fact]
    public void TartDriverStartFailureWithAbsentCloneDropsPendingReceipt()
    {
        // Arrange
        (TartDriver driver, FakeProcessPort process, TestWorkspace workspace) = Verified();
        using var _ = workspace;
        process.RunHandler = request => request.AuditAction switch
        {
            "isolation" or "state" => StatusResult(),
            "start" => new ProcessResult(1, [], Encoding.UTF8.GetBytes("clone failed")),
            _ => new ProcessResult(0, [], []),
        };

        // Act
        DriverUnavailableException error = Assert.Throws<DriverUnavailableException>(() => driver.Start());

        // Assert
        Assert.Contains("clone failed", error.Message, StringComparison.Ordinal);
        Assert.False(driver.HasOwnedClone());
        Assert.False(driver.HasCloneReceipt());
        Assert.False(File.Exists(workspace.PathFor($"receipts/clone-{Selected}.receipt")));
    }

    // Test kind: collaboration test between Tart adapter and fake process port.
    [Theory]
    [InlineData("stop", "without a local ownership receipt")]
    [InlineData("delete", "without a local ownership receipt")]
    public void TartDriverStartFailureWithAbsentCloneDeniesCleanup(string operation, string expected)
    {
        // Arrange
        (TartDriver driver, FakeProcessPort process, TestWorkspace workspace) = Verified();
        using var _ = workspace;
        process.RunHandler = request => request.AuditAction switch
        {
            "isolation" or "state" => StatusResult(),
            "start" => new ProcessResult(1, [], Encoding.UTF8.GetBytes("clone failed")),
            _ => new ProcessResult(0, [], []),
        };
        Record.Exception(() => driver.Start());

        // Act
        DriverUnavailableException error = Assert.Throws<DriverUnavailableException>(() =>
        {
            if (operation == "stop")
            {
                driver.Stop();
            }
            else
            {
                driver.Delete();
            }
        });

        // Assert
        Assert.Contains(expected, error.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test between Tart adapter and fake process port.
    [Fact]
    public void TartDriverStartPreflightExistingCloneDropsPendingReceiptAndRefuses()
    {
        // Arrange
        (TartDriver driver, FakeProcessPort process, TestWorkspace workspace) = Verified();
        using var _ = workspace;
        var receiptDirectory = workspace.PathFor("receipts");
        Directory.CreateDirectory(receiptDirectory);
        File.WriteAllText(
            Path.Combine(receiptDirectory, $"clone-{Selected}.receipt"),
            $"clone={Selected}\nbase=ui-test-base\nhome={workspace.PathFor("tart")}\nstate=pending\nidentity=\n");
        process.RunHandler = request => IsStatusRequest(request)
            ? StatusResult((Selected, "stopped"))
            : new ProcessResult(0, [], []);

        // Act
        DriverUnavailableException error = Assert.Throws<DriverUnavailableException>(() => driver.Start());

        // Assert
        Assert.Contains("already exists", error.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(receiptDirectory, $"clone-{Selected}.receipt")));
        Assert.False(driver.HasCloneReceipt());
    }

    // Test kind: collaboration test between Tart adapter and fake process port.
    [Theory]
    [InlineData("stop", "without a local ownership receipt")]
    [InlineData("delete", "without a local ownership receipt")]
    public void TartDriverStartPreflightExistingCloneDeniesCleanup(string operation, string expected)
    {
        // Arrange
        (TartDriver driver, FakeProcessPort process, TestWorkspace workspace) = Verified();
        using var _ = workspace;
        var receiptDirectory = workspace.PathFor("receipts");
        Directory.CreateDirectory(receiptDirectory);
        File.WriteAllText(
            Path.Combine(receiptDirectory, $"clone-{Selected}.receipt"),
            $"clone={Selected}\nbase=ui-test-base\nhome={workspace.PathFor("tart")}\nstate=pending\nidentity=\n");
        process.RunHandler = request => IsStatusRequest(request)
            ? StatusResult((Selected, "stopped"))
            : new ProcessResult(0, [], []);
        Record.Exception(() => driver.Start());

        // Act
        DriverUnavailableException error = Assert.Throws<DriverUnavailableException>(() =>
        {
            if (operation == "stop")
            {
                driver.Stop();
            }
            else
            {
                driver.Delete();
            }
        });

        // Assert
        Assert.Contains(expected, error.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test between Tart adapter and fake process port.
    [Theory]
    [InlineData("tart-ui: local VM 'selected-clone' already exists\n")]
    [InlineData("Error: VM \"selected-clone\" already exists\n")]
    [InlineData("Error: VM 'selected-clone' already exists\n")]
    public void TartDriverStartNameExistsRefusalDropsPendingReceiptWithoutFollowUpProbe(string stderr)
    {
        // Arrange
        (TartDriver driver, FakeProcessPort process, TestWorkspace workspace) = Verified();
        using var _ = workspace;
        var stateCalls = 0;
        process.RunHandler = request => request.AuditAction switch
        {
            "isolation" => StatusResult(),
            "state" => ++stateCalls == 1 ? StatusResult() : StatusResult((Selected, "stopped")),
            "start" => new ProcessResult(1, [], Encoding.UTF8.GetBytes(stderr)),
            _ => new ProcessResult(0, [], []),
        };
        process.Requests.Clear();

        // Act
        DriverUnavailableException error = Assert.Throws<DriverUnavailableException>(() => driver.Start());

        // Assert
        Assert.Contains("already exists", error.Message, StringComparison.Ordinal);
        Assert.Equal(1, stateCalls);
        Assert.False(driver.HasCloneReceipt());
        Assert.False(File.Exists(workspace.PathFor($"receipts/clone-{Selected}.receipt")));
    }

    // Test kind: collaboration test between Tart adapter and fake process port; one cleanup verb per case.
    [Theory]
    [InlineData("tart-ui: local VM 'selected-clone' already exists\n", "stop")]
    [InlineData("tart-ui: local VM 'selected-clone' already exists\n", "delete")]
    [InlineData("Error: VM \"selected-clone\" already exists\n", "stop")]
    [InlineData("Error: VM \"selected-clone\" already exists\n", "delete")]
    [InlineData("Error: VM 'selected-clone' already exists\n", "stop")]
    [InlineData("Error: VM 'selected-clone' already exists\n", "delete")]
    public void TartDriverStartNameExistsRefusalDispatchesNoCleanupVerb(string stderr, string operation)
    {
        // Arrange
        (TartDriver driver, FakeProcessPort process, TestWorkspace workspace) = Verified();
        using var _ = workspace;
        var stateCalls = 0;
        process.RunHandler = request => request.AuditAction switch
        {
            "isolation" => StatusResult(),
            "state" => ++stateCalls == 1 ? StatusResult() : StatusResult((Selected, "stopped")),
            "start" => new ProcessResult(1, [], Encoding.UTF8.GetBytes(stderr)),
            _ => new ProcessResult(0, [], []),
        };
        Record.Exception(() => driver.Start());
        process.Requests.Clear();

        // Act
        DriverUnavailableException error = Assert.Throws<DriverUnavailableException>(() =>
        {
            if (operation == "stop")
            {
                driver.Stop();
            }
            else
            {
                driver.Delete();
            }
        });

        // Assert
        Assert.Contains("without a local ownership receipt", error.Message, StringComparison.Ordinal);
        Assert.Empty(process.Requests);
    }

    // Test kind: collaboration test between Tart adapter, auditing adapter, and recovery audit. A definitive name-conflict refusal still drops the pending receipt when the primary result audit fails.
    [Theory]
    [InlineData("tart-ui: local VM 'selected-clone' already exists\n")]
    [InlineData("Error: VM \"selected-clone\" already exists\n")]
    public void TartDriverStartNameExistsRefusalWithFailedResultAuditDropsPendingReceipt(string stderr)
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var tartHome = workspace.PathFor("tart");
        WriteCloneIdentity(tartHome, Selected, "test-identity");
        var stateCalls = 0;
        var process = new FakeProcessPort
        {
            RunHandler = request => request.AuditAction switch
            {
                "isolation" => StatusResult(),
                "state" => ++stateCalls == 1 ? StatusResult() : StatusResult((Selected, "stopped")),
                "start" => new ProcessResult(1, [], Encoding.UTF8.GetBytes(stderr)),
                _ => new ProcessResult(0, [], []),
            },
        };
        var primary = new FakeAuditLog();
        var recovery = new FakeAuditLog();
        var driver = new TartDriver(
            Policy,
            new AuditingProcessPort(
                process,
                new RecoveryAuditLog(new FailingStartResultAuditLog(primary), recovery),
                new FakeClock(),
                "run-conflict",
                Selected),
            workspace.PathFor("receipts"),
            "tart-ui",
            "/repo",
            false,
            null,
            tartHome);
        driver.VerifyIsolation();
        process.Requests.Clear();

        // Act
        AuditFailedException error = Assert.Throws<AuditFailedException>(() => driver.Start());

        // Assert
        Assert.True(error.Dispatched);
        Assert.Contains("result audit unavailable", error.Message, StringComparison.Ordinal);
        Assert.Equal(1, stateCalls);
        Assert.False(driver.HasCloneReceipt());
        Assert.False(File.Exists(workspace.PathFor($"receipts/clone-{Selected}.receipt")));
        Assert.Empty(recovery.Records);
    }

    // Test kind: collaboration test between Tart adapter, auditing adapter, and fake process port. One cleanup verb per case refuses dispatch when the primary result audit failed on a name-conflict refusal.
    [Theory]
    [InlineData("tart-ui: local VM 'selected-clone' already exists\n", "stop")]
    [InlineData("tart-ui: local VM 'selected-clone' already exists\n", "delete")]
    [InlineData("Error: VM \"selected-clone\" already exists\n", "stop")]
    [InlineData("Error: VM \"selected-clone\" already exists\n", "delete")]
    public void TartDriverStartNameExistsRefusalWithFailedResultAuditDeniesCleanup(string stderr, string operation)
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var tartHome = workspace.PathFor("tart");
        WriteCloneIdentity(tartHome, Selected, "test-identity");
        var stateCalls = 0;
        var process = new FakeProcessPort
        {
            RunHandler = request => request.AuditAction switch
            {
                "isolation" => StatusResult(),
                "state" => ++stateCalls == 1 ? StatusResult() : StatusResult((Selected, "stopped")),
                "start" => new ProcessResult(1, [], Encoding.UTF8.GetBytes(stderr)),
                _ => new ProcessResult(0, [], []),
            },
        };
        var driver = new TartDriver(
            Policy,
            new AuditingProcessPort(
                process,
                new RecoveryAuditLog(new FailingStartResultAuditLog(new FakeAuditLog()), new FakeAuditLog()),
                new FakeClock(),
                "run-conflict",
                Selected),
            workspace.PathFor("receipts"),
            "tart-ui",
            "/repo",
            false,
            null,
            tartHome);
        driver.VerifyIsolation();
        Record.Exception(() => driver.Start());
        process.Requests.Clear();

        // Act
        DriverUnavailableException error = Assert.Throws<DriverUnavailableException>(() =>
        {
            if (operation == "stop")
            {
                driver.Stop();
            }
            else
            {
                driver.Delete();
            }
        });

        // Assert
        Assert.Contains("without a local ownership receipt", error.Message, StringComparison.Ordinal);
        Assert.Empty(process.Requests);
        Assert.False(File.Exists(workspace.PathFor($"receipts/clone-{Selected}.receipt")));
    }

    // Test kind: collaboration test between Tart adapter, auditing adapter, and recovery audit. Timed-out or non-conflict start failures keep the pending receipt when the primary result audit fails.
    [Theory]
    [InlineData("Error: VM \"selected-clone\" already exists\n", true)]
    [InlineData("boot failed\n", false)]
    public void TartDriverStartNonDefinitiveFailedResultAuditKeepsPendingReceipt(string stderr, bool timedOut)
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var tartHome = workspace.PathFor("tart");
        WriteCloneIdentity(tartHome, Selected, "test-identity");
        var process = new FakeProcessPort
        {
            RunHandler = request => request.AuditAction switch
            {
                "isolation" or "state" => StatusResult(),
                "start" => new ProcessResult(1, [], Encoding.UTF8.GetBytes(stderr), TimedOut: timedOut),
                _ => new ProcessResult(0, [], []),
            },
        };
        var driver = new TartDriver(
            Policy,
            new AuditingProcessPort(
                process,
                new RecoveryAuditLog(new FailingStartResultAuditLog(new FakeAuditLog()), new FakeAuditLog()),
                new FakeClock(),
                "run-conflict",
                Selected),
            workspace.PathFor("receipts"),
            "tart-ui",
            "/repo",
            false,
            null,
            tartHome);
        driver.VerifyIsolation();

        // Act
        AuditFailedException error = Assert.Throws<AuditFailedException>(() => driver.Start());

        // Assert
        Assert.True(error.Dispatched);
        Assert.True(driver.HasCloneReceipt());
        var receipt = File.ReadAllText(workspace.PathFor($"receipts/clone-{Selected}.receipt"));
        Assert.Contains("state=pending", receipt, StringComparison.Ordinal);
    }

    // Test kind: collaboration test between Tart adapter and fake process port.
    [Fact]
    public void TartDriverStartSpawnFailureDropsPendingReceiptAndSurfacesOriginalError()
    {
        // Arrange
        (TartDriver driver, FakeProcessPort process, TestWorkspace workspace) = Verified();
        using var _ = workspace;
        process.RunHandler = request => request.AuditAction switch
        {
            "isolation" or "state" => StatusResult(),
            "start" => throw new ProcessUnavailableException("cannot start process 'tart-ui'"),
            _ => new ProcessResult(0, [], []),
        };

        // Act
        ProcessUnavailableException error = Assert.Throws<ProcessUnavailableException>(() => driver.Start());

        // Assert
        Assert.Contains("cannot start process", error.Message, StringComparison.Ordinal);
        Assert.False(driver.HasCloneReceipt());
        Assert.False(File.Exists(workspace.PathFor($"receipts/clone-{Selected}.receipt")));
    }

    // Test kind: collaboration test between Tart adapter and fake process port.
    [Theory]
    [InlineData("stop", "without a local ownership receipt")]
    [InlineData("delete", "without a local ownership receipt")]
    public void TartDriverStartSpawnFailureDeniesCleanup(string operation, string expected)
    {
        // Arrange
        (TartDriver driver, FakeProcessPort process, TestWorkspace workspace) = Verified();
        using var _ = workspace;
        process.RunHandler = request => request.AuditAction switch
        {
            "isolation" or "state" => StatusResult(),
            "start" => throw new ProcessUnavailableException("cannot start process 'tart-ui'"),
            _ => new ProcessResult(0, [], []),
        };
        Record.Exception(() => driver.Start());

        // Act
        DriverUnavailableException error = Assert.Throws<DriverUnavailableException>(() =>
        {
            if (operation == "stop")
            {
                driver.Stop();
            }
            else
            {
                driver.Delete();
            }
        });

        // Assert
        Assert.Contains(expected, error.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test between Tart adapter and the auditing process port.
    [Fact]
    public void TartDriverStartUndispatchedAuditFailureDropsPendingReceipt()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var tartHome = workspace.PathFor("tart");
        WriteCloneIdentity(tartHome, Selected, "test-identity");
        var process = new FakeProcessPort
        {
            RunHandler = request => IsStatusRequest(request)
                ? StatusResult()
                : new ProcessResult(0, [], []),
        };
        var driver = new TartDriver(
            Policy,
            new AuditingProcessPort(
                process,
                new FailingStartIntentAuditLog(new FakeAuditLog()),
                new FakeClock(),
                "run-1",
                Selected),
            workspace.PathFor("receipts"),
            "tart-ui",
            "/repo",
            false,
            null,
            tartHome);
        driver.VerifyIsolation();

        // Act
        AuditFailedException error = Assert.Throws<AuditFailedException>(() => driver.Start());

        // Assert
        Assert.False(error.Dispatched);
        Assert.Contains("audit unavailable", error.Message, StringComparison.Ordinal);
        Assert.False(driver.HasCloneReceipt());
        Assert.False(File.Exists(workspace.PathFor($"receipts/clone-{Selected}.receipt")));
    }

    // Test kind: collaboration test between Tart adapter and the auditing process port.
    [Theory]
    [InlineData("stop", "without a local ownership receipt")]
    [InlineData("delete", "without a local ownership receipt")]
    public void TartDriverStartUndispatchedAuditFailureDeniesCleanup(string operation, string expected)
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var tartHome = workspace.PathFor("tart");
        WriteCloneIdentity(tartHome, Selected, "test-identity");
        var process = new FakeProcessPort
        {
            RunHandler = request => IsStatusRequest(request)
                ? StatusResult()
                : new ProcessResult(0, [], []),
        };
        var driver = new TartDriver(
            Policy,
            new AuditingProcessPort(
                process,
                new FailingStartIntentAuditLog(new FakeAuditLog()),
                new FakeClock(),
                "run-1",
                Selected),
            workspace.PathFor("receipts"),
            "tart-ui",
            "/repo",
            false,
            null,
            tartHome);
        driver.VerifyIsolation();
        Record.Exception(() => driver.Start());

        // Act
        DriverUnavailableException error = Assert.Throws<DriverUnavailableException>(() =>
        {
            if (operation == "stop")
            {
                driver.Stop();
            }
            else
            {
                driver.Delete();
            }
        });

        // Assert
        Assert.Contains(expected, error.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test between Tart adapter and fake process port.
    [Fact]
    public void TartDriverStartTimeoutKeepsPendingReceipt()
    {
        // Arrange
        (TartDriver driver, FakeProcessPort process, TestWorkspace workspace) = Verified();
        using var _ = workspace;
        process.RunHandler = request => request.AuditAction switch
        {
            "isolation" or "state" => StatusResult(),
            "start" => new ProcessResult(1, [], Encoding.UTF8.GetBytes("timed out"), TimedOut: true),
            _ => new ProcessResult(0, [], []),
        };

        // Act
        DriverUnavailableException error = Assert.Throws<DriverUnavailableException>(() => driver.Start());

        // Assert
        Assert.Contains("timed out", error.Message, StringComparison.Ordinal);
        Assert.False(driver.HasOwnedClone());
        Assert.True(driver.HasCloneReceipt());
        var receipt = File.ReadAllText(workspace.PathFor($"receipts/clone-{Selected}.receipt"));
        Assert.Contains("state=pending", receipt, StringComparison.Ordinal);
    }

    // Test kind: collaboration test between Tart adapter and fake process port.
    [Fact]
    public void TartDriverStartTimeoutKeepsPendingReceiptThatPermitsDelete()
    {
        // Arrange
        (TartDriver driver, FakeProcessPort process, TestWorkspace workspace) = Verified();
        using var _ = workspace;
        process.RunHandler = request => request.AuditAction switch
        {
            "isolation" or "state" => StatusResult(),
            "start" => new ProcessResult(1, [], Encoding.UTF8.GetBytes("timed out"), TimedOut: true),
            _ => new ProcessResult(0, [], []),
        };
        Record.Exception(() => driver.Start());

        // Act
        driver.Delete();

        // Assert
        Assert.False(driver.HasOwnedClone());
        Assert.False(driver.HasCloneReceipt());
        Assert.False(File.Exists(workspace.PathFor($"receipts/clone-{Selected}.receipt")));
    }

    // Test kind: collaboration test between Tart adapter and fake process port.
    [Fact]
    public void TartDriverStartBootFailureWithPresentCloneKeepsPendingReceipt()
    {
        // Arrange
        (TartDriver driver, FakeProcessPort process, TestWorkspace workspace) = Verified();
        using var _ = workspace;
        var stateCalls = 0;
        process.RunHandler = request => request.AuditAction switch
        {
            "isolation" => StatusResult(),
            "state" => ++stateCalls == 1
                ? StatusResult()
                : StatusResult((Selected, "stopped")),
            "start" => new ProcessResult(1, [], Encoding.UTF8.GetBytes("boot failed")),
            _ => new ProcessResult(0, [], []),
        };

        // Act
        DriverUnavailableException error = Assert.Throws<DriverUnavailableException>(() => driver.Start());

        // Assert
        Assert.Contains("boot failed", error.Message, StringComparison.Ordinal);
        Assert.False(driver.HasOwnedClone());
        Assert.True(driver.HasCloneReceipt());
        var receipt = File.ReadAllText(workspace.PathFor($"receipts/clone-{Selected}.receipt"));
        Assert.Contains("state=pending", receipt, StringComparison.Ordinal);
    }

    // Test kind: collaboration test between Tart adapter and fake process port.
    [Fact]
    public void TartDriverStartProbeFailureAfterFailedStartKeepsPendingReceiptAndSurfacesOriginalError()
    {
        // Arrange
        (TartDriver driver, FakeProcessPort process, TestWorkspace workspace) = Verified();
        using var _ = workspace;
        var stateCalls = 0;
        process.RunHandler = request => request.AuditAction switch
        {
            "isolation" => StatusResult(),
            "state" => ++stateCalls == 1
                ? StatusResult()
                : new ProcessResult(1, [], Encoding.UTF8.GetBytes("state unavailable")),
            "start" => new ProcessResult(1, [], Encoding.UTF8.GetBytes("boot failed")),
            _ => new ProcessResult(0, [], []),
        };

        // Act
        DriverUnavailableException error = Assert.Throws<DriverUnavailableException>(() => driver.Start());

        // Assert
        Assert.Contains("boot failed", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("state unavailable", error.Message, StringComparison.Ordinal);
        Assert.True(driver.HasCloneReceipt());
        var receipt = File.ReadAllText(workspace.PathFor($"receipts/clone-{Selected}.receipt"));
        Assert.Contains("state=pending", receipt, StringComparison.Ordinal);
    }

    // Test kind: collaboration test between Tart adapter, auditing adapter, and recovery audit.
    [Fact]
    public void TartDriverStartProbeAuditFailureKeepsPendingReceiptAndSurfacesOriginalError()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var tartHome = workspace.PathFor("tart");
        WriteCloneIdentity(tartHome, Selected, "test-identity");
        var process = new FakeProcessPort
        {
            RunHandler = request => request.AuditAction switch
            {
                "isolation" or "state" => StatusResult(),
                "start" => new ProcessResult(1, [], Encoding.UTF8.GetBytes("boot failed")),
                _ => new ProcessResult(0, [], []),
            },
        };
        var primary = new FakeAuditLog();
        var driver = new TartDriver(
            Policy,
            new AuditingProcessPort(
                process,
                new RecoveryAuditLog(new FailingProbeStateIntentAuditLog(primary), new FakeAuditLog()),
                new FakeClock(),
                "run-probe-audit",
                Selected),
            workspace.PathFor("receipts"),
            "tart-ui",
            "/repo",
            false,
            null,
            tartHome);
        driver.VerifyIsolation();

        // Act
        DriverUnavailableException error = Assert.Throws<DriverUnavailableException>(() => driver.Start());

        // Assert
        Assert.Contains("boot failed", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("probe audit unavailable", error.Message, StringComparison.Ordinal);
        Assert.True(driver.HasCloneReceipt());
        var receipt = File.ReadAllText(workspace.PathFor($"receipts/clone-{Selected}.receipt"));
        Assert.Contains("state=pending", receipt, StringComparison.Ordinal);
    }

    // Test kind: collaboration test between Tart adapter and the auditing process port.
    [Fact]
    public void TartDriverStartDispatchedAuditFailureKeepsPendingReceipt()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var tartHome = workspace.PathFor("tart");
        WriteCloneIdentity(tartHome, Selected, "test-identity");
        var process = new FakeProcessPort
        {
            RunHandler = request => IsStatusRequest(request)
                ? StatusResult()
                : new ProcessResult(0, [], []),
        };
        var driver = new TartDriver(
            Policy,
            new AuditingProcessPort(
                process,
                new FailingStartResultAuditLog(new FakeAuditLog()),
                new FakeClock(),
                "run-1",
                Selected),
            workspace.PathFor("receipts"),
            "tart-ui",
            "/repo",
            false,
            null,
            tartHome);
        driver.VerifyIsolation();

        // Act
        AuditFailedException error = Assert.Throws<AuditFailedException>(() => driver.Start());

        // Assert
        Assert.True(error.Dispatched);
        Assert.Contains("result audit unavailable", error.Message, StringComparison.Ordinal);
        Assert.False(driver.HasOwnedClone());
        Assert.True(driver.HasCloneReceipt());
        var receipt = File.ReadAllText(workspace.PathFor($"receipts/clone-{Selected}.receipt"));
        Assert.Contains("state=pending", receipt, StringComparison.Ordinal);
    }

    // Test kind: collaboration test between Tart adapter and fake process port.
    [Fact]
    public void TartDriverStartFailsClosedWhenCloneIdentityIsMissing()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var process = new FakeProcessPort
        {
            RunHandler = _ => new ProcessResult(0, Encoding.UTF8.GetBytes(Status()), []),
        };
        var driver = CreateDriver(process, workspace.PathFor("receipts"), tartHome: workspace.PathFor("empty-tart-home"));
        driver.VerifyIsolation();

        // Act
        DriverUnavailableException error = Assert.Throws<DriverUnavailableException>(() => driver.Start());

        // Assert
        Assert.Contains("identity", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(driver.HasOwnedClone());
        Assert.True(driver.HasCloneReceipt());
        var receipt = File.ReadAllText(workspace.PathFor($"receipts/clone-{Selected}.receipt"));
        Assert.Contains("state=pending", receipt, StringComparison.Ordinal);
    }

    // Test kind: collaboration test between Tart adapter and fake process port.
    [Fact]
    public void TartDriverStopPermitsPendingReceiptAfterIdentityFailure()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var process = new FakeProcessPort
        {
            RunHandler = request => request.AuditAction switch
            {
                "isolation" or "state" or "stop-verify" => StatusResult(),
                _ => new ProcessResult(0, [], []),
            },
        };
        var driver = CreateDriver(process, workspace.PathFor("receipts"), tartHome: workspace.PathFor("empty-tart-home"));
        driver.VerifyIsolation();
        Record.Exception(() => driver.Start());

        // Act
        driver.Stop();

        // Assert
        Assert.True(driver.HasCloneReceipt());
        var receipt = File.ReadAllText(workspace.PathFor($"receipts/clone-{Selected}.receipt"));
        Assert.Contains("state=pending", receipt, StringComparison.Ordinal);
    }

    // Test kind: collaboration test between Tart adapter and fake process port.
    [Fact]
    public void TartDriverHasOwnedCloneRejectsRecreatedCloneIdentity()
    {
        // Arrange
        (TartDriver driver, FakeProcessPort process, TestWorkspace workspace) = Verified();
        using var _ = workspace;
        driver.Start();
        process.RunHandler = _ => new ProcessResult(0, [], []);
        WriteCloneIdentity(workspace.PathFor("tart"), Selected, "recreated-identity");

        // Act
        var owned = driver.HasOwnedClone();

        // Assert
        Assert.False(owned);
    }

    // Test kind: collaboration test between Tart adapter and fake process port.
    [Fact]
    public void TartDriverHasCloneReceiptRejectsRecreatedCloneIdentity()
    {
        // Arrange
        (TartDriver driver, FakeProcessPort process, TestWorkspace workspace) = Verified();
        using var _ = workspace;
        driver.Start();
        process.RunHandler = _ => new ProcessResult(0, [], []);
        WriteCloneIdentity(workspace.PathFor("tart"), Selected, "recreated-identity");

        // Act
        var receipt = driver.HasCloneReceipt();

        // Assert
        Assert.False(receipt);
    }

    // Test kind: collaboration test between Tart adapter and fake process port.
    [Fact]
    public void TartDriverStopRejectsRecreatedCloneIdentity()
    {
        // Arrange
        (TartDriver driver, FakeProcessPort process, TestWorkspace workspace) = Verified();
        using var _ = workspace;
        driver.Start();
        process.RunHandler = _ => new ProcessResult(0, [], []);
        WriteCloneIdentity(workspace.PathFor("tart"), Selected, "recreated-identity");

        // Act
        DriverUnavailableException error = Assert.Throws<DriverUnavailableException>(() => driver.Stop());

        // Assert
        Assert.Contains("without a local ownership receipt", error.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test between Tart adapter, local receipt file, and fake process port. Switching resolved Tart homes never authorizes cleanup of a same-named clone.
    [Theory]
    [InlineData("pending", "stop")]
    [InlineData("pending", "delete")]
    [InlineData("started", "stop")]
    [InlineData("started", "delete")]
    public void TartDriverSwitchingTartHomeAuthorizesNeitherStopNorDelete(string receiptState, string operation)
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var homeA = workspace.PathFor("tart-home-a");
        var homeB = workspace.PathFor("tart-home-b");
        WriteCloneIdentity(homeA, Selected, "shared-identity");
        WriteCloneIdentity(homeB, Selected, "shared-identity");
        var receipts = workspace.PathFor("receipts");
        var processA = new FakeProcessPort
        {
            RunHandler = request => request.AuditAction switch
            {
                "isolation" or "state" => StatusResult(),
                "start" => receiptState == "pending"
                    ? new ProcessResult(1, [], [], TimedOut: true)
                    : new ProcessResult(0, [], []),
                _ => new ProcessResult(0, [], []),
            },
        };
        var driverA = new TartDriver(Policy, processA, receipts, "tart-ui", workspace.Root, false, null, homeA);
        driverA.VerifyIsolation();
        if (receiptState == "pending")
        {
            Record.Exception(() => driverA.Start());
        }
        else
        {
            driverA.Start();
        }

        var processB = new FakeProcessPort
        {
            RunHandler = request => request.AuditAction == "isolation"
                ? StatusResult((Selected, "stopped"))
                : new ProcessResult(0, [], []),
        };
        var driverB = new TartDriver(Policy, processB, receipts, "tart-ui", workspace.Root, false, null, homeB);
        driverB.VerifyIsolation();
        processB.Requests.Clear();

        // Act
        DriverUnavailableException error = Assert.Throws<DriverUnavailableException>(() =>
        {
            if (operation == "stop")
            {
                driverB.Stop();
            }
            else
            {
                driverB.Delete();
            }
        });

        // Assert
        Assert.Contains("without a local ownership receipt", error.Message, StringComparison.Ordinal);
        Assert.Empty(processB.Requests);
        Assert.True(File.Exists(Path.Combine(receipts, $"clone-{Selected}.receipt")));
    }

    // Test kind: collaboration test between Tart adapter, local receipt file, and fake process port. A start attempt in another resolved Tart home leaves the first home's ownership receipt intact and authoritative.
    [Fact]
    public void TartDriverStartInOtherTartHomePreservesReceiptAndOwnershipForFirstHome()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var homeA = workspace.PathFor("tart-home-a");
        var homeB = workspace.PathFor("tart-home-b");
        WriteCloneIdentity(homeA, Selected, "identity-a");
        WriteCloneIdentity(homeB, Selected, "identity-b");
        var receipts = workspace.PathFor("receipts");
        var processA = new FakeProcessPort
        {
            RunHandler = request => request.AuditAction switch
            {
                "isolation" or "state" => StatusResult(),
                _ => new ProcessResult(0, [], []),
            },
        };
        var driverA = new TartDriver(Policy, processA, receipts, "tart-ui", workspace.Root, false, null, homeA);
        driverA.VerifyIsolation();
        driverA.Start();
        var processB = new FakeProcessPort
        {
            RunHandler = request => request.AuditAction switch
            {
                "isolation" => StatusResult(),
                "state" => StatusResult(),
                _ => new ProcessResult(0, [], []),
            },
        };
        var driverB = new TartDriver(Policy, processB, receipts, "tart-ui", workspace.Root, false, null, homeB);
        driverB.VerifyIsolation();
        processB.Requests.Clear();

        // Act
        DriverUnavailableException error = Assert.Throws<DriverUnavailableException>(() => driverB.Start());

        // Assert
        Assert.Contains("another Tart home", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(processB.Requests, request => request.AuditAction == "start");
        var receipt = File.ReadAllText(Path.Combine(receipts, $"clone-{Selected}.receipt"));
        Assert.Contains($"home={homeA}", receipt, StringComparison.Ordinal);
        Assert.Contains("state=started", receipt, StringComparison.Ordinal);
        Assert.True(driverA.HasOwnedClone());
    }

    // Test kind: collaboration test between Tart adapter and fake process port.
    [Fact]
    public void TartDriverStartReportsReceiptWriteFailure()
    {
        // Arrange
        var workspace = new TestWorkspace();
        using var _ = workspace;
        var process = new FakeProcessPort
        {
            RunHandler = _ => new ProcessResult(0, Encoding.UTF8.GetBytes(Status()), []),
        };
        var blocked = workspace.PathFor("blocked");
        File.WriteAllText(blocked, "file");
        var driver = CreateDriver(process, blocked);
        driver.VerifyIsolation();

        // Act
        DriverUnavailableException error = Assert.Throws<DriverUnavailableException>(() => driver.Start());

        // Assert
        Assert.Contains("cannot record", error.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test between Tart adapter and fake process port.
    [Fact]
    public void TartDriverHasOwnedCloneRejectsMalformedReceipt()
    {
        // Arrange
        (TartDriver driver, FakeProcessPort _, TestWorkspace workspace) = Verified();
        using var _ = workspace;
        var receiptDirectory = workspace.PathFor("receipts");
        Directory.CreateDirectory(receiptDirectory);
        var path = Path.Combine(receiptDirectory, $"clone-{Selected}.receipt");
        File.WriteAllText(path, "wrong");

        // Act
        DriverUnavailableException error = Assert.Throws<DriverUnavailableException>(() => driver.HasOwnedClone());

        // Assert
        Assert.Contains("malformed", error.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test between Tart adapter and fake process port.
    [Fact]
    public void TartDriverHasOwnedCloneRejectsUnreadableReceipt()
    {
        // Arrange
        (TartDriver driver, FakeProcessPort _, TestWorkspace workspace) = Verified();
        using var _ = workspace;
        var receiptDirectory = workspace.PathFor("receipts");
        Directory.CreateDirectory(receiptDirectory);
        var path = Path.Combine(receiptDirectory, $"clone-{Selected}.receipt");
        Directory.CreateDirectory(path);

        // Act
        DriverUnavailableException error = Assert.Throws<DriverUnavailableException>(() => driver.HasOwnedClone());

        // Assert
        Assert.Contains("cannot read", error.Message, StringComparison.Ordinal);
    }

    // Test kind: contract test at the local receipt file boundary for malformed receipt shapes.
    [Theory]
    [InlineData("wrong")]
    [InlineData("clone=selected-clone\nbase=ui-test-base\nhome=__HOME__\nstate=unknown\nidentity=x\n")]
    [InlineData("clone=selected-clone\nbase=ui-test-base\nhome=__HOME__\nstate=started\nidentity=\n")]
    [InlineData("clone=selected-clone\nbase=ui-test-base\nhome=__HOME__\nstate=pending\nidentity=x\n")]
    [InlineData("clone=selected-clone\nbase=ui-test-base\nhome=__HOME__\nstate=stopped\nidentity=\n")]
    [InlineData("clone=selected-clone\nbase=ui-test-base\nhome=__HOME__\nstatus=started\nidentity=x\n")]
    [InlineData("clone=selected-clone\nbase=ui-test-base\nhome=__HOME__\nstate=started\nmac=x\n")]
    [InlineData("clone=other\nbase=ui-test-base\nhome=__HOME__\nstate=started\nidentity=x\n")]
    [InlineData("clone=selected-clone\nbase=other\nhome=__HOME__\nstate=started\nidentity=x\n")]
    [InlineData("clone=selected-clone\nbase=ui-test-base\nhome=__HOME__\nstate=started\nidentity=x")]
    [InlineData("clone=selected-clone\nbase=ui-test-base\nhome=__HOME__\nstate=started\nidentity=x\nextra=1\n")]
    [InlineData("clone=selected-clone\nbase=ui-test-base\nstate=started\nidentity=x\n")]
    [InlineData("clone=selected-clone\nbase=ui-test-base\nhome=\nstate=started\nidentity=x\n")]
    public void TartDriverRejectsMalformedOwnershipReceiptShapes(string template)
    {
        // Arrange
        (TartDriver driver, FakeProcessPort _, TestWorkspace workspace) = Verified();
        using var _ = workspace;
        var receiptDirectory = workspace.PathFor("receipts");
        Directory.CreateDirectory(receiptDirectory);
        var path = Path.Combine(receiptDirectory, $"clone-{Selected}.receipt");
        File.WriteAllText(path, template.Replace("__HOME__", workspace.PathFor("tart"), StringComparison.Ordinal));

        // Act
        DriverUnavailableException error = Assert.Throws<DriverUnavailableException>(() => driver.HasOwnedClone());

        // Assert
        Assert.Contains("malformed", error.Message, StringComparison.Ordinal);
    }

    // Test kind: contract test at the host clone config boundary; invalid identity fails closed.
    [Theory]
    [InlineData("{}")]
    [InlineData("{\"macAddress\":123}")]
    [InlineData("{\"macAddress\":\"   \"}")]
    [InlineData("{\"macAddress\":\"\\ud800\"}")]
    [InlineData("{\"macAddress\":\"aa\\nbb\"}")]
    [InlineData("{\"macAddress\":\"aa\\rbb\"}")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("\"value\"")]
    [InlineData("null")]
    [InlineData("123")]
    public void TartDriverHasOwnedCloneRejectsInvalidCloneIdentityConfig(string config)
    {
        // Arrange
        (TartDriver driver, TestWorkspace workspace) = StartedWithCloneConfig(config);
        using var _ = workspace;

        // Act
        var owned = driver.HasOwnedClone();

        // Assert
        Assert.False(owned);
    }

    // Test kind: contract test at the host clone config boundary; invalid identity fails closed.
    [Theory]
    [InlineData("{}")]
    [InlineData("{\"macAddress\":123}")]
    [InlineData("{\"macAddress\":\"   \"}")]
    [InlineData("{\"macAddress\":\"\\ud800\"}")]
    [InlineData("{\"macAddress\":\"aa\\nbb\"}")]
    [InlineData("{\"macAddress\":\"aa\\rbb\"}")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("\"value\"")]
    [InlineData("null")]
    [InlineData("123")]
    public void TartDriverHasCloneReceiptRejectsInvalidCloneIdentityConfig(string config)
    {
        // Arrange
        (TartDriver driver, TestWorkspace workspace) = StartedWithCloneConfig(config);
        using var _ = workspace;

        // Act
        var receipt = driver.HasCloneReceipt();

        // Assert
        Assert.False(receipt);
    }

    private static (TartDriver Driver, TestWorkspace Workspace) StartedWithCloneConfig(string config)
    {
        (TartDriver driver, FakeProcessPort process, TestWorkspace workspace) = Verified();
        driver.Start();
        process.RunHandler = _ => new ProcessResult(0, [], []);
        File.WriteAllText(workspace.PathFor($"tart/vms/{Selected}/config.json"), config);
        return (driver, workspace);
    }

    // Test kind: contract test at the host clone config boundary; missing identity fails closed.
    [Fact]
    public void TartDriverHasOwnedCloneRejectsMissingCloneIdentityConfig()
    {
        // Arrange
        (TartDriver driver, FakeProcessPort process, TestWorkspace workspace) = Verified();
        using var _ = workspace;
        driver.Start();
        process.RunHandler = _ => new ProcessResult(0, [], []);
        File.Delete(workspace.PathFor($"tart/vms/{Selected}/config.json"));

        // Act
        var owned = driver.HasOwnedClone();

        // Assert
        Assert.False(owned);
    }

    // Test kind: contract test at the host clone config boundary; read error becomes a typed failure.
    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void TartDriverHasOwnedCloneReportsIoFailureForSymlinkLoopCloneIdentityConfig()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        (TartDriver driver, FakeProcessPort process, TestWorkspace workspace) = Verified();
        using var _ = workspace;
        driver.Start();
        process.RunHandler = _ => new ProcessResult(0, [], []);
        var path = workspace.PathFor($"tart/vms/{Selected}/config.json");
        File.Delete(path);
        File.CreateSymbolicLink(path, path);

        // Act
        DriverUnavailableException error = Assert.Throws<DriverUnavailableException>(() => driver.HasOwnedClone());

        // Assert
        Assert.Contains("cannot read the selected clone identity", error.Message, StringComparison.Ordinal);
    }

    // Test kind: contract test at the host clone config boundary; permission error becomes a typed failure.
    [Fact]
    public void TartDriverHasOwnedCloneReportsPermissionFailureForDirectoryCloneIdentityConfig()
    {
        // Arrange
        (TartDriver driver, FakeProcessPort process, TestWorkspace workspace) = Verified();
        using var _ = workspace;
        driver.Start();
        process.RunHandler = _ => new ProcessResult(0, [], []);
        var path = workspace.PathFor($"tart/vms/{Selected}/config.json");
        File.Delete(path);
        Directory.CreateDirectory(path);

        // Act
        DriverUnavailableException error = Assert.Throws<DriverUnavailableException>(() => driver.HasOwnedClone());

        // Assert
        Assert.Contains("cannot read the selected clone identity", error.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test between Tart adapter and fake process port.
    [Fact]
    public void TartDriverStartFailsClosedAfterNewWhenCloneIdentityIsNotObject()
    {
        // Arrange
        (TartDriver driver, FakeProcessPort process, TestWorkspace workspace) = Verified();
        using var _ = workspace;
        var configPath = workspace.PathFor($"tart/vms/{Selected}/config.json");
        process.RunHandler = request => request.AuditAction switch
        {
            "isolation" or "state" => StatusResult(),
            "start" => MutateThenSucceed(configPath, "[]"),
            _ => new ProcessResult(0, [], []),
        };

        // Act
        DriverUnavailableException error = Assert.Throws<DriverUnavailableException>(() => driver.Start());

        // Assert
        Assert.Contains("identity", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(driver.HasOwnedClone());
        Assert.True(driver.HasCloneReceipt());
        var receipt = File.ReadAllText(workspace.PathFor($"receipts/clone-{Selected}.receipt"));
        Assert.Contains("state=pending", receipt, StringComparison.Ordinal);
    }

    // Test kind: collaboration test between Tart adapter and fake process port.
    [Fact]
    public void TartDriverStartFailsClosedAfterNewWhenCloneIdentityCannotBeRead()
    {
        // Arrange
        (TartDriver driver, FakeProcessPort process, TestWorkspace workspace) = Verified();
        using var _ = workspace;
        var configPath = workspace.PathFor($"tart/vms/{Selected}/config.json");
        process.RunHandler = request => request.AuditAction switch
        {
            "isolation" or "state" => StatusResult(),
            "start" => MutateThenSucceed(configPath, unreadableDirectory: true),
            _ => new ProcessResult(0, [], []),
        };

        // Act
        DriverUnavailableException error = Assert.Throws<DriverUnavailableException>(() => driver.Start());

        // Assert
        Assert.Contains("cannot read the selected clone identity", error.Message, StringComparison.Ordinal);
        Assert.False(driver.HasOwnedClone());
        Assert.True(driver.HasCloneReceipt());
        var receipt = File.ReadAllText(workspace.PathFor($"receipts/clone-{Selected}.receipt"));
        Assert.Contains("state=pending", receipt, StringComparison.Ordinal);
    }

    private static ProcessResult MutateThenSucceed(string configPath, string? content = null, bool unreadableDirectory = false)
    {
        File.Delete(configPath);
        if (unreadableDirectory)
        {
            Directory.CreateDirectory(configPath);
        }
        else
        {
            File.WriteAllText(configPath, content!);
        }

        return new ProcessResult(0, [], []);
    }

    // Test kind: collaboration test between Tart adapter and fake process port.
    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void TartDriverHasOwnedCloneReportsIoFailureForSymlinkLoopReceipt()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        (TartDriver driver, FakeProcessPort _, TestWorkspace workspace) = Verified();
        using var _ = workspace;
        var receiptDirectory = workspace.PathFor("receipts");
        Directory.CreateDirectory(receiptDirectory);
        var path = Path.Combine(receiptDirectory, $"clone-{Selected}.receipt");
        File.CreateSymbolicLink(path, path);

        // Act
        DriverUnavailableException error = Assert.Throws<DriverUnavailableException>(() => driver.HasOwnedClone());

        // Assert
        Assert.Contains("cannot read", error.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test between Tart adapter and fake process port.
    [Fact]
    public void TartDriverStopRefusesWithoutOwnershipReceipt()
    {
        // Arrange
        (TartDriver driver, FakeProcessPort _, TestWorkspace workspace) = Verified();
        using var _ = workspace;

        // Act
        DriverUnavailableException error = Assert.Throws<DriverUnavailableException>(() => driver.Stop());

        // Assert
        Assert.Contains("without a local ownership receipt", error.Message, StringComparison.Ordinal);
        Assert.False(driver.HasCloneReceipt());
    }

    // Test kind: collaboration test between Tart adapter and fake process port.
    [Fact]
    public void TartDriverDeleteRefusesWithoutOwnershipReceipt()
    {
        // Arrange
        (TartDriver driver, FakeProcessPort _, TestWorkspace workspace) = Verified();
        using var _ = workspace;

        // Act
        DriverUnavailableException error = Assert.Throws<DriverUnavailableException>(() => driver.Delete());

        // Assert
        Assert.Contains("without a local ownership receipt", error.Message, StringComparison.Ordinal);
        Assert.False(driver.HasCloneReceipt());
    }

    // Test kind: collaboration test between Tart adapter and fake process port.
    [Fact]
    public void TartDriverStopMarksStartedReceiptStoppedAndKeepsReceipt()
    {
        // Arrange
        (TartDriver driver, FakeProcessPort process, TestWorkspace workspace) = Verified();
        using var _ = workspace;
        driver.Start();
        process.RunHandler = request => request.AuditAction switch
        {
            "stop-verify" => StatusResult((Selected, "stopped")),
            _ => new ProcessResult(0, [], []),
        };
        process.Requests.Clear();

        // Act
        driver.Stop();

        // Assert
        Assert.Equal(["stop", Selected], process.Requests[0].Arguments);
        Assert.Equal("stop-verify", process.Requests[1].AuditAction);
        Assert.Equal(["status"], process.Requests[1].Arguments);
        Assert.False(driver.HasOwnedClone());
        Assert.True(driver.HasCloneReceipt());
        var receipt = File.ReadAllText(workspace.PathFor($"receipts/clone-{Selected}.receipt"));
        Assert.Contains("state=stopped", receipt, StringComparison.Ordinal);
    }

    // Test kind: collaboration test between Tart adapter and fake process port.
    [Fact]
    public void TartDriverStopLeavesStartedReceiptWhenCloneIsAbsentAfterStop()
    {
        // Arrange
        (TartDriver driver, FakeProcessPort process, TestWorkspace workspace) = Verified();
        using var _ = workspace;
        driver.Start();
        process.RunHandler = request => request.AuditAction switch
        {
            "stop-verify" => StatusResult(),
            _ => new ProcessResult(0, [], []),
        };

        // Act
        driver.Stop();

        // Assert
        Assert.True(driver.HasOwnedClone());
        var receipt = File.ReadAllText(workspace.PathFor($"receipts/clone-{Selected}.receipt"));
        Assert.Contains("state=started", receipt, StringComparison.Ordinal);
    }

    // Test kind: collaboration test between Tart adapter and fake process port.
    [Fact]
    public void TartDriverDeleteClearsReceiptAfterOwnedStop()
    {
        // Arrange
        (TartDriver driver, FakeProcessPort process, TestWorkspace workspace) = Verified();
        using var _ = workspace;
        driver.Start();
        process.RunHandler = request => request.AuditAction switch
        {
            "stop-verify" => StatusResult((Selected, "stopped")),
            _ => new ProcessResult(0, [], []),
        };
        driver.Stop();
        process.Requests.Clear();

        // Act
        driver.Delete();

        // Assert
        Assert.Equal(["delete", Selected], process.Requests[0].Arguments);
        Assert.Equal(workspace.PathFor("tart"), process.Requests[0].Environment?["TART_HOME"]);
        Assert.False(driver.HasOwnedClone());
        Assert.False(driver.HasCloneReceipt());
        Assert.False(File.Exists(workspace.PathFor($"receipts/clone-{Selected}.receipt")));
    }

    // Test kind: collaboration test between Tart adapter and fake process port for reserved base refusal.
    [Theory]
    [InlineData("ui-test-base", "ui-test-base")]
    [InlineData("ui-test-base-ubuntu-26.04", "ui-test-base-ubuntu-26.04")]
    [InlineData("UI-TEST-BASE-UBUNTU-26.04", "ui-test-base-ubuntu-26.04")]
    public void TartDriverDeleteRefusesReservedBase(string selected, string selectedId)
    {
        // Arrange
        var policy = new VmPolicy("tart", selected, selectedId, [selected, "a", "b"]);
        var process = new FakeProcessPort();
        using var workspace = new TestWorkspace();
        var driver = CreateDriver(process, workspace.Root, policy);

        // Act
        DriverUnavailableException error = Assert.Throws<DriverUnavailableException>(() => driver.Delete());

        // Assert
        Assert.Contains("reserved base", error.Message, StringComparison.Ordinal);
        Assert.Empty(process.Requests);
    }

    // Test kind: collaboration test between Tart adapter and fake process port.
    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void TartDriverDeleteReportsReceiptRemovalFailure()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        (TartDriver driver, FakeProcessPort process, TestWorkspace workspace) = Verified();
        using var _ = workspace;
        process.RunHandler = request => request.AuditAction is "isolation" or "state"
            ? new ProcessResult(0, Encoding.UTF8.GetBytes(Status()), [])
            : new ProcessResult(0, [], []);
        driver.Start();
        var receiptDirectory = workspace.PathFor("receipts");
        File.SetUnixFileMode(receiptDirectory, UnixFileMode.UserRead | UnixFileMode.UserExecute);

        // Act
        DriverUnavailableException error = Assert.Throws<DriverUnavailableException>(() => driver.Delete());

        // Assert
        File.SetUnixFileMode(receiptDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Assert.Contains("cannot remove", error.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test between Tart adapter and fake process port.
    [Fact]
    public void TartDriverExecutesQuotedGuestCommandsWithZshLoginShell()
    {
        // Arrange
        var process = new FakeProcessPort
        {
            RunHandler = request => request.AuditAction == "isolation"
                ? new ProcessResult(0, Encoding.UTF8.GetBytes(Status()), [])
                : new ProcessResult(0, Encoding.UTF8.GetBytes("ok"), []),
        };
        using var workspace = new TestWorkspace();
        var driver = CreateDriver(process, workspace.Root);
        driver.VerifyIsolation();

        // Act
        driver.Execute(new ExecCommand(["echo", "hi"], "/repo dir", new Dictionary<string, string> { ["K"] = "V" }, AuditAction: "probe"));

        // Assert
        ProcessRequest request = process.Requests[^1];
        Assert.Equal(["exec", Selected, "zsh", "-lc"], request.Arguments.Take(4));
        Assert.Equal(5, request.Arguments.Count);
        Assert.DoesNotContain("-i", request.Arguments);
        Assert.DoesNotContain("--", request.Arguments);
        Assert.Equal("probe", request.AuditAction);
        var expectedHome = Path.GetFullPath(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".tart"));
        Assert.Equal(expectedHome, request.Environment?["TART_HOME"]);
        Assert.Contains("/repo dir", request.Arguments[4], StringComparison.Ordinal);
        Assert.Contains("K=V", request.Arguments[4], StringComparison.Ordinal);
    }

    // Test kind: collaboration test between Tart adapter and fake process port.
    [Fact]
    public void TartDriverExecuteAsRootUsesSudoNonInteractive()
    {
        // Arrange
        (TartDriver driver, FakeProcessPort process, TestWorkspace workspace) = Verified();
        using var _ = workspace;

        // Act
        driver.ExecuteAsRoot(new ExecCommand(["id", "-u"], string.Empty));

        // Assert
        ProcessRequest request = process.Requests[^1];
        Assert.Equal(["exec", Selected, "zsh", "-lc"], request.Arguments.Take(4));
        Assert.Equal(5, request.Arguments.Count);
        Assert.DoesNotContain("-i", request.Arguments);
        Assert.DoesNotContain("--", request.Arguments);
        Assert.Equal("sudo -n id -u", request.Arguments[4]);
        Assert.Equal("exec-root", request.AuditAction);
    }

    // Test kind: collaboration test between Tart adapter and fake process port.
    [Fact]
    public void TartDriverExecuteAsRootRetriesReadOnlyProbesOnTransientFailure()
    {
        // Arrange
        var delays = new List<TimeSpan>();
        var attempts = 0;
        var process = new FakeProcessPort
        {
            RunHandler = request =>
            {
                if (request.AuditAction == "isolation")
                {
                    return new ProcessResult(0, Encoding.UTF8.GetBytes(Status()), []);
                }

                attempts++;
                return attempts == 1
                    ? new ProcessResult(1, [], Encoding.UTF8.GetBytes(
                        "Error: Failed to connect to the VM using its control socket: connect failed, is the Tart Guest Agent running?"))
                    : new ProcessResult(0, [], []);
            },
        };
        using var workspace = new TestWorkspace();
        var driver = CreateDriver(process, workspace.Root, delay: delays.Add);
        driver.VerifyIsolation();
        process.Requests.Clear();

        // Act
        ProcessResult result = driver.ExecuteAsRoot(new ExecCommand(["id", "-u"], string.Empty, ReadOnlyProbe: true));

        // Assert
        Assert.True(result.Succeeded);
        Assert.Equal(2, process.Requests.Count);
        Assert.Single(delays);
        Assert.All(process.Requests, request => Assert.Equal("exec-root", request.AuditAction));
    }

    // Test kind: collaboration test between Tart adapter and fake process port.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TartDriverRetriesOnlyMarkedCommandsOnTransientFailure(bool retryable)
    {
        // Arrange
        var delays = new List<TimeSpan>();
        var process = new FakeProcessPort
        {
            RunHandler = request => request.AuditAction == "isolation"
                ? new ProcessResult(0, Encoding.UTF8.GetBytes(Status()), [])
                : new ProcessResult(1, [], Encoding.UTF8.GetBytes(
                    "Error: Failed to connect to the VM using its control socket: connect failed, is the Tart Guest Agent running?")),
        };
        using var workspace = new TestWorkspace();
        var driver = CreateDriver(process, workspace.Root, delay: delays.Add);
        driver.VerifyIsolation();
        process.Requests.Clear();

        // Act
        ProcessResult result = driver.Execute(new ExecCommand(["true"], "/", ReadOnlyProbe: retryable));

        // Assert
        Assert.Equal(1, result.ExitCode);
        Assert.Equal(retryable ? 3 : 1, process.Requests.Count);
        Assert.Equal(retryable ? 2 : 0, delays.Count);
    }

    // Test kind: collaboration test between Tart adapter and fake process port.
    [Theory]
    [InlineData(1)]
    [InlineData(255)]
    public void TartDriverRetriesBoundedTartControlSocketConnectionFailures(int exitCode)
    {
        // Arrange
        var delays = new List<TimeSpan>();
        var process = new FakeProcessPort
        {
            RunHandler = request => request.AuditAction == "isolation"
                ? new ProcessResult(0, Encoding.UTF8.GetBytes(Status()), [])
                : new ProcessResult(exitCode, [], Encoding.UTF8.GetBytes(
                    "Error: Failed to connect to the VM using its control socket: Connection refused, is the Tart Guest Agent running?")),
        };
        using var workspace = new TestWorkspace();
        var driver = CreateDriver(process, workspace.Root, delay: delays.Add);
        driver.VerifyIsolation();
        process.Requests.Clear();

        // Act
        ProcessResult result = driver.Execute(new ExecCommand(["true"], "/", RetryTransient: true));

        // Assert
        Assert.Equal(exitCode, result.ExitCode);
        Assert.Equal(3, process.Requests.Count);
        Assert.Equal(2, delays.Count);
    }

    // Test kind: collaboration test between Tart adapter and fake process port.
    [Fact]
    public void TartDriverDoesNotRetryTimeout()
    {
        // Arrange
        var delays = new List<TimeSpan>();
        var process = new FakeProcessPort
        {
            RunHandler = request => request.AuditAction == "isolation"
                ? new ProcessResult(0, Encoding.UTF8.GetBytes(Status()), [])
                : new ProcessResult(255, [], Encoding.UTF8.GetBytes("other"), TimedOut: true),
        };
        using var workspace = new TestWorkspace();
        var driver = CreateDriver(process, workspace.Root, delay: delays.Add);
        driver.VerifyIsolation();
        process.Requests.Clear();

        // Act
        ProcessResult result = driver.Execute(new ExecCommand(["true"], "/", RetryTransient: true));

        // Assert
        Assert.Equal(255, result.ExitCode);
        Assert.Single(process.Requests);
        Assert.Empty(delays);
    }

    // Test kind: collaboration test between Tart adapter and fake process port.
    [Fact]
    public void TartDriverDoesNotRetryUnrelatedNonzeroFailure()
    {
        // Arrange
        var delays = new List<TimeSpan>();
        var process = new FakeProcessPort
        {
            RunHandler = request => request.AuditAction == "isolation"
                ? new ProcessResult(0, Encoding.UTF8.GetBytes(Status()), [])
                : new ProcessResult(1, [], Encoding.UTF8.GetBytes("other failure")),
        };
        using var workspace = new TestWorkspace();
        var driver = CreateDriver(process, workspace.Root, delay: delays.Add);
        driver.VerifyIsolation();
        process.Requests.Clear();

        // Act
        ProcessResult result = driver.Execute(new ExecCommand(["true"], "/", RetryTransient: true));

        // Assert
        Assert.Equal(1, result.ExitCode);
        Assert.Single(process.Requests);
        Assert.Empty(delays);
    }

    // Test kind: collaboration test between Tart adapter and fake process port.
    [Fact]
    public void TartDriverCopyInUsesBase64TarOverStdio()
    {
        // Arrange
        using var source = new TestWorkspace();
        File.WriteAllText(source.PathFor("file.txt"), "content");
        var process = new FakeProcessPort
        {
            RunHandler = request => request.AuditAction == "isolation"
                ? new ProcessResult(0, Encoding.UTF8.GetBytes(Status()), [])
                : new ProcessResult(0, [], []),
        };
        using var workspace = new TestWorkspace();
        var driver = CreateDriver(process, workspace.Root);
        driver.VerifyIsolation();

        // Act
        driver.CopyIn(source.Root, "/guest dir", ["skip"]);

        // Assert
        ProcessRequest request = process.Requests[^1];
        Assert.Equal("copy-in", request.AuditAction);
        Assert.NotNull(request.StandardInput);
        Assert.Equal(["exec", "-i", Selected, "zsh", "-lc"], request.Arguments.Take(5));
        Assert.Equal(6, request.Arguments.Count);
        Assert.DoesNotContain("--", request.Arguments);
        Assert.StartsWith("bash -c ", request.Arguments[5], StringComparison.Ordinal);
        Assert.Contains("base64 -d", request.Arguments[5], StringComparison.Ordinal);
        Assert.DoesNotContain("base64 -D", request.Arguments[5], StringComparison.Ordinal);
    }

    // Test kind: collaboration test between Tart adapter and fake process port.
    [Fact]
    public void TartDriverCopyInFailsClosedOnNonzeroExit()
    {
        // Arrange
        using var source = new TestWorkspace();
        File.WriteAllText(source.PathFor("file.txt"), "content");
        var process = new FakeProcessPort
        {
            RunHandler = request => request.AuditAction == "isolation"
                ? new ProcessResult(0, Encoding.UTF8.GetBytes(Status()), [])
                : new ProcessResult(4, [], []),
        };
        using var workspace = new TestWorkspace();
        var driver = CreateDriver(process, workspace.Root);
        driver.VerifyIsolation();

        // Act
        CommandPolicyException error = Assert.Throws<CommandPolicyException>(
            () => driver.CopyIn(source.Root, "/guest", []));

        // Assert
        Assert.Contains("failed with exit 4", error.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test between Tart adapter and a tart-ui/Tart argument-parsing double.
    [Fact]
    public void TartDriverCopyInArgvReachesZshUnderTartUiAndTartParsing()
    {
        // Arrange
        using var source = new TestWorkspace();
        File.WriteAllText(source.PathFor("marker.txt"), "content");
        var process = new FakeProcessPort
        {
            RunHandler = request => request.AuditAction switch
            {
                "isolation" => new ProcessResult(0, Encoding.UTF8.GetBytes(Status()), []),
                _ when TartGuestProgram(request) == "zsh" => new ProcessResult(0, [], []),
                _ => new ProcessResult(127, [], Encoding.UTF8.GetBytes("tart: cannot run program")),
            },
        };
        using var workspace = new TestWorkspace();
        var driver = CreateDriver(process, workspace.Root);
        driver.VerifyIsolation();

        // Act
        driver.CopyIn(source.Root, "/guest dir", ["skip"]);

        // Assert
        ProcessRequest request = process.Requests[^1];
        Assert.Equal(["exec", "-i", Selected, "zsh", "-lc"], request.Arguments.Take(5));
        Assert.Equal(6, request.Arguments.Count);
        Assert.DoesNotContain("--", request.Arguments);
        Assert.Equal("zsh", TartGuestProgram(request));
        Assert.NotNull(request.StandardInput);
        Assert.StartsWith("bash -c ", request.Arguments[5], StringComparison.Ordinal);
        Assert.Contains("base64 -d", request.Arguments[5], StringComparison.Ordinal);
        Assert.DoesNotContain("base64 -D", request.Arguments[5], StringComparison.Ordinal);
    }

    // Test kind: collaboration test between Tart adapter and fake process port.
    [Fact]
    public void TartDriverCopyOutDecodesBase64AndExtractsSafely()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var tar = CreateTar("file.txt", "content");
        var payload = Convert.ToBase64String(tar);
        var process = new FakeProcessPort
        {
            RunHandler = request => request.AuditAction == "isolation"
                ? new ProcessResult(0, Encoding.UTF8.GetBytes(Status()), [])
                : new ProcessResult(0, Encoding.UTF8.GetBytes(payload), []),
        };
        var driver = CreateDriver(process, workspace.Root);
        driver.VerifyIsolation();
        var destination = workspace.PathFor("out");

        // Act
        driver.CopyOut("/guest", destination, workspace.Root);

        // Assert
        Assert.Equal("content", File.ReadAllText(Path.Combine(destination, "file.txt")));
        Assert.StartsWith("bash -c ", process.Requests[^1].Arguments[4], StringComparison.Ordinal);
        Assert.Contains("| base64", process.Requests[^1].Arguments[4], StringComparison.Ordinal);
        Assert.DoesNotContain("--", process.Requests[^1].Arguments);
        Assert.Equal("copy-out", process.Requests[^1].AuditAction);
    }

    // Test kind: contract test between Tart adapter and a tart-ui/Tart argument-parsing double.
    [Fact]
    public void TartDriverCopyOutArgvReachesZshUnderTartUiAndTartParsing()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var tar = CreateTar("file.txt", "content");
        var payload = Convert.ToBase64String(tar);
        var process = new FakeProcessPort
        {
            RunHandler = request => request.AuditAction switch
            {
                "isolation" => new ProcessResult(0, Encoding.UTF8.GetBytes(Status()), []),
                _ when TartGuestProgram(request) == "zsh" => new ProcessResult(0, Encoding.UTF8.GetBytes(payload), []),
                _ => new ProcessResult(127, [], Encoding.UTF8.GetBytes("tart: cannot run program")),
            },
        };
        var driver = CreateDriver(process, workspace.Root);
        driver.VerifyIsolation();
        var destination = workspace.PathFor("out");

        // Act
        driver.CopyOut("/guest", destination, workspace.Root);

        // Assert
        ProcessRequest request = process.Requests[^1];
        Assert.Equal(["exec", Selected, "zsh", "-lc"], request.Arguments.Take(4));
        Assert.Equal(5, request.Arguments.Count);
        Assert.DoesNotContain("--", request.Arguments);
        Assert.Equal("zsh", TartGuestProgram(request));
        Assert.StartsWith("bash -c ", request.Arguments[4], StringComparison.Ordinal);
        Assert.Contains("| base64", request.Arguments[4], StringComparison.Ordinal);
        Assert.Equal("content", File.ReadAllText(Path.Combine(destination, "file.txt")));
    }

    // Test kind: collaboration test between Tart adapter and fake process port.
    [Fact]
    public void TartDriverCopyOutRejectsInvalidBase64()
    {
        // Arrange
        (TartDriver driver, FakeProcessPort process, TestWorkspace workspace) = Verified();
        using var _ = workspace;
        process.RunHandler = _ => new ProcessResult(0, Encoding.UTF8.GetBytes("not base64!!!"), []);

        // Act
        CommandPolicyException error = Assert.Throws<CommandPolicyException>(
            () => driver.CopyOut("/guest", workspace.PathFor("out"), workspace.Root));

        // Assert
        Assert.Contains("invalid base64", error.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test between Tart adapter and fake process port.
    [Fact]
    public void TartDriverCopyOutRejectsFailedExit()
    {
        // Arrange
        (TartDriver driver, FakeProcessPort process, TestWorkspace workspace) = Verified();
        using var _ = workspace;
        process.RunHandler = _ => new ProcessResult(5, [], []);

        // Act
        CommandPolicyException error = Assert.Throws<CommandPolicyException>(
            () => driver.CopyOut("/guest", workspace.PathFor("out"), workspace.Root));

        // Assert
        Assert.Contains("failed with exit 5", error.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test between Tart adapter and fake process port.
    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public void TartDriverPathExistsMapsFoundAndMissingExitCodes(int exitCode, bool expected)
    {
        // Arrange
        var process = new FakeProcessPort
        {
            RunHandler = request => request.AuditAction == "isolation"
                ? new ProcessResult(0, Encoding.UTF8.GetBytes(Status()), [])
                : new ProcessResult(exitCode, [], []),
        };
        using var workspace = new TestWorkspace();
        var driver = CreateDriver(process, workspace.Root);
        driver.VerifyIsolation();

        // Act
        var exists = driver.PathExists("/guest/file");

        // Assert
        Assert.Equal(expected, exists);
    }

    // Test kind: collaboration test between Tart adapter and fake process port.
    [Fact]
    public void TartDriverPathExistsRejectsUnexpectedExitCode()
    {
        // Arrange
        var process = new FakeProcessPort
        {
            RunHandler = request => request.AuditAction == "isolation"
                ? new ProcessResult(0, Encoding.UTF8.GetBytes(Status()), [])
                : new ProcessResult(7, [], []),
        };
        using var workspace = new TestWorkspace();
        var driver = CreateDriver(process, workspace.Root);
        driver.VerifyIsolation();

        // Act
        CommandPolicyException error = Assert.Throws<CommandPolicyException>(() => driver.PathExists("/guest/file"));

        // Assert
        Assert.Contains("exit 7", error.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test between Tart adapter and fake process port. Exit-1 transport failures are not a confirmed guest miss.
    [Theory]
    [InlineData(false, "Error: Failed to connect to the VM using its control socket: connect failed, is the Tart Guest Agent running?\n")]
    [InlineData(false, "zsh: permission denied\n")]
    [InlineData(true, "")]
    public void TartDriverPathExistsRejectsTransportFailureOnExitOne(bool timedOut, string stderr)
    {
        // Arrange
        var process = new FakeProcessPort
        {
            RunHandler = request => request.AuditAction == "isolation"
                ? StatusResult()
                : new ProcessResult(1, [], Encoding.UTF8.GetBytes(stderr), TimedOut: timedOut),
        };
        using var workspace = new TestWorkspace();
        var driver = CreateDriver(process, workspace.Root);
        driver.VerifyIsolation();

        // Act
        CommandPolicyException error = Assert.Throws<CommandPolicyException>(() => driver.PathExists("/guest/file"));

        // Assert
        Assert.Contains("exit 1", error.Message, StringComparison.Ordinal);
        if (stderr.Length > 0)
        {
            Assert.Contains(stderr.Trim(), error.Message, StringComparison.Ordinal);
        }
    }

    // Test kind: state-based unit test.
    [Fact]
    public void TartDriverStopCommandIsQuotedTartUiStop()
    {
        // Arrange
        // Act
        var command = TartDriver.StopCommand(Selected);

        // Assert
        Assert.Equal("tart-ui stop selected-clone", command);
    }

    // Test kind: collaboration test between Tart adapter and fake process port.
    [Theory]
    [InlineData(null)]
    [InlineData("   ")]
    public void TartDriverUsesDefaultTartHomeOnCheckRequestsWhenEnvironmentBlank(string? tartHome)
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var process = new FakeProcessPort();
        var driver = CreateDriver(process, workspace.PathFor("receipts"), tartHome: tartHome);

        // Act
        driver.Check();

        // Assert
        var expectedHome = Path.GetFullPath(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".tart"));
        ProcessRequest request = Assert.Single(process.Requests);
        Assert.Equal(expectedHome, request.Environment?["TART_HOME"]);
    }

    // Test kind: collaboration test between Tart adapter and fake process port; relative home resolves at the invocation directory.
    [Fact]
    public void TartDriverRelativeTartHomeResolvesAgainstInvocationDirectoryForStartAndIdentity()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var relativeHome = "relative-tart";
        var expectedHome = Path.GetFullPath(Path.Combine(workspace.Root, relativeHome));
        WriteCloneIdentity(workspace.PathFor(relativeHome), Selected, "test-identity");
        var process = new FakeProcessPort
        {
            RunHandler = request => request.AuditAction switch
            {
                "isolation" => StatusResult(),
                "state" => StatusResult(),
                "start" => new ProcessResult(0, [], []),
                _ => new ProcessResult(0, [], []),
            },
        };
        var driver = new TartDriver(
            Policy,
            process,
            workspace.PathFor("receipts"),
            "tart-ui",
            workspace.Root,
            false,
            null,
            relativeHome);
        driver.VerifyIsolation();
        process.Requests.Clear();

        // Act
        driver.Start();

        // Assert
        Assert.All(process.Requests, request => Assert.Equal(expectedHome, request.Environment?["TART_HOME"]));
        ProcessRequest start = process.Requests.Single(request => request.AuditAction == "start");
        Assert.Equal("ui-test-base", start.Environment!["TART_UI_BASE"]);
        Assert.True(driver.HasOwnedClone());
    }

    // Test kind: collaboration test with real driver and process double; non-object config after new fails start and stops clone.
    [Fact]
    public void ServiceStartFailsAfterNewWithNonObjectCloneConfigAndStopsPendingClone()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var process = new FakeProcessPort
        {
            RunHandler = request => request.AuditAction switch
            {
                "check" => new ProcessResult(0, Encoding.UTF8.GetBytes("usage: tart-ui"), []),
                "isolation" => StatusResult(),
                "state" => StatusResult(),
                "start" => MutateThenSucceed(workspace.PathFor($"tart/vms/{Selected}/config.json"), "[]"),
                "stop" => new ProcessResult(0, [], []),
                "stop-verify" => StatusResult((Selected, "stopped")),
                _ => new ProcessResult(0, [], []),
            },
        };
        var tartHome = workspace.PathFor("tart");
        WriteCloneIdentity(tartHome, Selected, "test-identity");
        var primary = new FakeAuditLog();
        var recovery = new FakeAuditLog();
        var error = new StringWriter();
        VmRunnerService service = CreateService(
            process,
            tartHome,
            primary,
            recovery,
            new StringWriter(),
            error);

        // Act
        var exit = service.Run(RunRequest(workspace));

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains("identity", error.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(
            ["start", "stop", "stop-verify"],
            process.Requests.Select(request => request.AuditAction).Where(action => action is "start" or "stop" or "stop-verify"));
        Assert.All(
            process.Requests.Where(request => request.FileName == "tart-ui"),
            request => Assert.Equal(tartHome, request.Environment?["TART_HOME"]));
        var receipt = File.ReadAllText(workspace.PathFor($".fleet/vm-receipts/clone-{Selected}.receipt"));
        Assert.Contains("state=pending", receipt, StringComparison.Ordinal);
    }

    // Test kind: collaboration test with real driver and process double; unreadable config after new fails start and stops clone.
    [Fact]
    public void ServiceStartFailsAfterNewWithUnreadableCloneConfigAndStopsPendingClone()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var process = new FakeProcessPort
        {
            RunHandler = request => request.AuditAction switch
            {
                "check" => new ProcessResult(0, Encoding.UTF8.GetBytes("usage: tart-ui"), []),
                "isolation" => StatusResult(),
                "state" => StatusResult(),
                "start" => MutateThenSucceed(workspace.PathFor($"tart/vms/{Selected}/config.json"), unreadableDirectory: true),
                "stop" => new ProcessResult(0, [], []),
                "stop-verify" => StatusResult((Selected, "stopped")),
                _ => new ProcessResult(0, [], []),
            },
        };
        var tartHome = workspace.PathFor("tart");
        WriteCloneIdentity(tartHome, Selected, "test-identity");
        var error = new StringWriter();
        VmRunnerService service = CreateService(
            process,
            tartHome,
            new FakeAuditLog(),
            new FakeAuditLog(),
            new StringWriter(),
            error);

        // Act
        var exit = service.Run(RunRequest(workspace));

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains("cannot read the selected clone identity", error.ToString(), StringComparison.Ordinal);
        Assert.Equal(
            ["start", "stop", "stop-verify"],
            process.Requests.Select(request => request.AuditAction).Where(action => action is "start" or "stop" or "stop-verify"));
        var receipt = File.ReadAllText(workspace.PathFor($".fleet/vm-receipts/clone-{Selected}.receipt"));
        Assert.Contains("state=pending", receipt, StringComparison.Ordinal);
    }

    // Test kind: collaboration test with real driver and process double; malformed macAddress after new fails start and stops clone.
    [Theory]
    [InlineData("{\"macAddress\":\"\\ud800\"}")]
    [InlineData("{\"macAddress\":\"aa\\nbb\"}")]
    public void ServiceStartFailsAfterNewWithMalformedMacAddressAndStopsPendingClone(string config)
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var process = new FakeProcessPort
        {
            RunHandler = request => request.AuditAction switch
            {
                "check" => new ProcessResult(0, Encoding.UTF8.GetBytes("usage: tart-ui"), []),
                "isolation" => StatusResult(),
                "state" => StatusResult(),
                "start" => MutateThenSucceed(workspace.PathFor($"tart/vms/{Selected}/config.json"), config),
                "stop" => new ProcessResult(0, [], []),
                "stop-verify" => StatusResult((Selected, "stopped")),
                _ => new ProcessResult(0, [], []),
            },
        };
        var tartHome = workspace.PathFor("tart");
        WriteCloneIdentity(tartHome, Selected, "test-identity");
        var error = new StringWriter();
        VmRunnerService service = CreateService(
            process,
            tartHome,
            new FakeAuditLog(),
            new FakeAuditLog(),
            new StringWriter(),
            error);

        // Act
        var exit = service.Run(RunRequest(workspace));

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains("cannot verify the selected clone identity after start", error.ToString(), StringComparison.Ordinal);
        Assert.Equal(
            ["start", "stop", "stop-verify"],
            process.Requests.Select(request => request.AuditAction).Where(action => action is "start" or "stop" or "stop-verify"));
        var receipt = File.ReadAllText(workspace.PathFor($".fleet/vm-receipts/clone-{Selected}.receipt"));
        Assert.Contains("state=pending", receipt, StringComparison.Ordinal);
    }

    // Test kind: collaboration test with real driver, auditing adapter, and recovery audit; only the follow-up probe state intent audit fails after a failed start.
    [Fact]
    public void ServiceStartProbeStateIntentAuditFailureStopsVmWithStopVerifyAndSurfacesOriginalError()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var process = new FakeProcessPort
        {
            RunHandler = request => request.AuditAction switch
            {
                "check" => new ProcessResult(0, Encoding.UTF8.GetBytes("usage: tart-ui"), []),
                "isolation" or "state" => StatusResult(),
                "start" => new ProcessResult(1, [], Encoding.UTF8.GetBytes("boot failed")),
                "stop" => new ProcessResult(0, [], []),
                "stop-verify" => StatusResult((Selected, "stopped")),
                _ => new ProcessResult(0, [], []),
            },
        };
        var tartHome = workspace.PathFor("tart");
        WriteCloneIdentity(tartHome, Selected, "test-identity");
        var primary = new FakeAuditLog();
        var recovery = new FakeAuditLog();
        var error = new StringWriter();
        VmRunnerService service = CreateService(
            process,
            tartHome,
            new FailingProbeStateIntentAuditLog(primary),
            recovery,
            new StringWriter(),
            error);

        // Act
        var exit = service.Run(RunRequest(workspace));

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains("boot failed", error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("probe audit unavailable", error.ToString(), StringComparison.Ordinal);
        Assert.Equal(
            ["start", "stop", "stop-verify"],
            process.Requests.Select(request => request.AuditAction).Where(action => action is "start" or "stop" or "stop-verify"));
        var auditRecords = primary.Records.Concat(recovery.Records).ToList();
        Assert.Contains(auditRecords, record => record.Action == "stop" && record.Phase == "intent");
        Assert.Contains(auditRecords, record => record.Action == "stop" && record.Phase == "result" && record.ExitCode == 0);
        Assert.Contains(auditRecords, record => record.Action == "stop-verify" && record.Phase == "intent");
        Assert.Contains(auditRecords, record => record.Action == "stop-verify" && record.Phase == "result" && record.ExitCode == 0);
        var receipt = File.ReadAllText(workspace.PathFor($".fleet/vm-receipts/clone-{Selected}.receipt"));
        Assert.Contains("state=pending", receipt, StringComparison.Ordinal);
    }

    // Test kind: collaboration test with real driver, auditing adapter, and recovery audit.
    [Fact]
    public void TartDriverStopWritesStopAndStopVerifyPairsToRecoveryAuditWhenPrimaryFails()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var tartHome = workspace.PathFor("tart");
        WriteCloneIdentity(tartHome, Selected, "test-identity");
        var process = new FakeProcessPort
        {
            RunHandler = request => request.AuditAction switch
            {
                "isolation" => StatusResult(),
                "state" => StatusResult(),
                "start" => new ProcessResult(0, [], []),
                "stop" => new ProcessResult(0, [], []),
                "stop-verify" => StatusResult((Selected, "stopped")),
                _ => new ProcessResult(0, [], []),
            },
        };
        var primary = new FakeAuditLog();
        var recovery = new FakeAuditLog();
        var driver = new TartDriver(
            Policy,
            new AuditingProcessPort(process, new RecoveryAuditLog(primary, recovery), new FakeClock(), "run-recovery", Selected),
            workspace.PathFor("receipts"),
            "tart-ui",
            "/repo",
            false,
            null,
            tartHome);
        driver.VerifyIsolation();
        driver.Start();
        primary.Records.Clear();
        primary.AppendError = new AuditFailedException("audit disk full");
        primary.FailAfter = 0;
        recovery.Records.Clear();
        process.Requests.Clear();

        // Act
        driver.Stop();

        // Assert
        Assert.Equal(["stop", "stop-verify"], process.Requests.Select(request => request.AuditAction));
        Assert.Equal(["intent", "result", "intent", "result"], recovery.Records.Select(record => record.Phase));
        Assert.Equal(["stop", "stop", "stop-verify", "stop-verify"], recovery.Records.Select(record => record.Action));
        Assert.Equal(0, recovery.Records[1].ExitCode);
        Assert.Equal(0, recovery.Records[3].ExitCode);
        Assert.Empty(primary.Records);
        Assert.False(driver.HasOwnedClone());
        Assert.True(driver.HasCloneReceipt());
        var receipt = File.ReadAllText(workspace.PathFor($"receipts/clone-{Selected}.receipt"));
        Assert.Contains("state=stopped", receipt, StringComparison.Ordinal);
    }

    // Test kind: collaboration test with real driver, auditing adapter, and recovery audit.
    [Fact]
    public void TartDriverOrdinaryStateQueryRefusesDispatchWhenPrimaryAuditFails()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var tartHome = workspace.PathFor("tart");
        WriteCloneIdentity(tartHome, Selected, "test-identity");
        var process = new FakeProcessPort
        {
            RunHandler = request => request.AuditAction == "isolation"
                ? StatusResult()
                : StatusResult((Selected, "running")),
        };
        var primary = new FakeAuditLog();
        var recovery = new FakeAuditLog();
        var driver = new TartDriver(
            Policy,
            new AuditingProcessPort(process, new RecoveryAuditLog(primary, recovery), new FakeClock(), "run-state", Selected),
            workspace.PathFor("receipts"),
            "tart-ui",
            "/repo",
            false,
            null,
            tartHome);
        driver.VerifyIsolation();
        primary.Records.Clear();
        primary.AppendError = new AuditFailedException("audit disk full");
        primary.FailAfter = 0;
        recovery.Records.Clear();
        process.Requests.Clear();

        // Act
        AuditFailedException error = Assert.Throws<AuditFailedException>(() => driver.QueryState());

        // Assert
        Assert.False(error.Dispatched);
        Assert.Empty(process.Requests);
        Assert.Empty(recovery.Records);
    }

    private static VmRunRequest RunRequest(TestWorkspace workspace) =>
        new(
            workspace.Root,
            workspace.Root,
            "e2e",
            workspace.PathFor("artifacts"),
            "/tmp/oc-fleet-service-guest",
            Keep: false,
            UpdateBaselines: false,
            ReviewNote: "review note enough",
            SkipSetup: true);

    private static VmRunnerService CreateService(
        FakeProcessPort process,
        string tartHome,
        IAuditLog primary,
        FakeAuditLog recovery,
        TextWriter output,
        TextWriter error) =>
        new(
            new PolicyGuard(new FakePolicyStore(PolicyResult.Success(Policy))),
            (policy, driverRoot, runId, audit) => new TartDriver(
                policy,
                new AuditingProcessPort(process, audit, new FakeClock(), runId, policy.Selected),
                Path.Combine(driverRoot, ".fleet", "vm-receipts"),
                "tart-ui",
                driverRoot,
                false,
                null,
                tartHome),
            path => Path.GetFileName(path) == "recovery-audit.jsonl" ? recovery : primary,
            new FakeRunLock(),
            new FakeRunIdSource { Value = "run-service" },
            new FakeWaiter(),
            output,
            error,
            readyAttempts: 1,
            channelAttempts: 1);

    // Test kind: state-based unit test for default TART_HOME resolution without reading the real home directory.
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void TartDriverResolveTartHomeFallsBackToUserProfileTartDirectory(string? value)
    {
        // Arrange
        var profile = Path.Combine(Path.GetTempPath(), "profile-home");

        // Act
        var home = TartDriver.ResolveTartHome(value, profile);

        // Assert
        Assert.Equal(Path.Combine(profile, ".tart"), home);
    }

    // Test kind: state-based unit test for explicit TART_HOME preservation.
    [Fact]
    public void TartDriverResolveTartHomePreservesExplicitHome()
    {
        // Arrange
        var explicitHome = Path.Combine(Path.GetTempPath(), "custom-tart");

        // Act
        var home = TartDriver.ResolveTartHome(explicitHome, "/unused-profile");

        // Assert
        Assert.Equal(explicitHome, home);
    }

    private static FileStream LockCloneConfig(string configPath) =>
        new(configPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

    // Test kind: collaboration test between Tart adapter and fake process port with a real locked config file. A running clone may hold config.json open while start verifies identity.
    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void TartDriverStartRecordsStartedStateWhileStartHandlerLeavesCloneConfigLocked()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        (TartDriver driver, FakeProcessPort process, TestWorkspace workspace) = Verified();
        using var _ = workspace;
        var configPath = workspace.PathFor($"tart/vms/{Selected}/config.json");
        var heldLocks = new List<FileStream>();
        process.RunHandler = request =>
        {
            if (request.AuditAction == "start")
            {
                heldLocks.Add(LockCloneConfig(configPath));
                return new ProcessResult(0, [], []);
            }

            return IsStatusRequest(request)
                ? StatusResult()
                : new ProcessResult(0, [], []);
        };
        try
        {
            // Act
            driver.Start();
        }
        finally
        {
            foreach (FileStream heldLock in heldLocks)
            {
                heldLock.Dispose();
            }
        }

        // Assert
        var receipt = File.ReadAllText(workspace.PathFor($"receipts/clone-{Selected}.receipt"));
        Assert.Contains("state=started", receipt, StringComparison.Ordinal);
        Assert.Contains("identity=test-identity", receipt, StringComparison.Ordinal);
    }

    // Test kind: true external-boundary integration test over the local filesystem lock and Tart adapter identity read.
    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void TartDriverHasOwnedCloneReportsTrueWhileOwnedCloneConfigIsLocked()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        (TartDriver driver, FakeProcessPort process, TestWorkspace workspace) = Verified();
        using var _ = workspace;
        driver.Start();
        process.RunHandler = _ => new ProcessResult(0, [], []);
        using var heldLock = LockCloneConfig(workspace.PathFor($"tart/vms/{Selected}/config.json"));

        // Act
        var owned = driver.HasOwnedClone();

        // Assert
        Assert.True(owned);
    }

    // Test kind: collaboration test between Tart adapter and fake process port with a real locked config file.
    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void TartDriverStopMarksStoppedWhileOwnedCloneConfigIsLocked()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        (TartDriver driver, FakeProcessPort process, TestWorkspace workspace) = Verified();
        using var _ = workspace;
        driver.Start();
        process.RunHandler = request => request.AuditAction switch
        {
            "stop-verify" => StatusResult((Selected, "stopped")),
            _ => new ProcessResult(0, [], []),
        };
        using var heldLock = LockCloneConfig(workspace.PathFor($"tart/vms/{Selected}/config.json"));
        process.Requests.Clear();

        // Act
        driver.Stop();

        // Assert
        Assert.Equal(["stop", Selected], process.Requests[0].Arguments);
        var receipt = File.ReadAllText(workspace.PathFor($"receipts/clone-{Selected}.receipt"));
        Assert.Contains("state=stopped", receipt, StringComparison.Ordinal);
    }

    // Test kind: collaboration test between Tart adapter and fake process port with a real locked config file.
    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void TartDriverDeleteDispatchesDeleteAndRemovesReceiptWhileOwnedCloneConfigIsLocked()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        (TartDriver driver, FakeProcessPort process, TestWorkspace workspace) = Verified();
        using var _ = workspace;
        driver.Start();
        process.RunHandler = _ => new ProcessResult(0, [], []);
        using var heldLock = LockCloneConfig(workspace.PathFor($"tart/vms/{Selected}/config.json"));
        process.Requests.Clear();

        // Act
        driver.Delete();

        // Assert
        Assert.Equal(["delete", Selected], process.Requests[0].Arguments);
        Assert.False(File.Exists(workspace.PathFor($"receipts/clone-{Selected}.receipt")));
    }

    // Test kind: collaboration test between Tart adapter and fake process port with a real locked config file.
    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void TartDriverStopRefusesLockedForeignCloneIdentityWithoutDispatchingStop()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        (TartDriver driver, FakeProcessPort process, TestWorkspace workspace) = Verified();
        using var _ = workspace;
        driver.Start();
        process.RunHandler = _ => new ProcessResult(0, [], []);
        var configPath = workspace.PathFor($"tart/vms/{Selected}/config.json");
        File.WriteAllText(configPath, "{\"macAddress\":\"foreign-identity\"}");
        using var heldLock = LockCloneConfig(configPath);
        process.Requests.Clear();

        // Act
        DriverUnavailableException error = Assert.Throws<DriverUnavailableException>(() => driver.Stop());

        // Assert
        Assert.Contains("without a local ownership receipt", error.Message, StringComparison.Ordinal);
        Assert.Empty(process.Requests);
    }

    // Test kind: contract test at the host clone config boundary with a real locked config file; malformed identity fails closed.
    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void TartDriverHasCloneReceiptRejectsLockedMalformedCloneIdentityConfig()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        (TartDriver driver, FakeProcessPort process, TestWorkspace workspace) = Verified();
        using var _ = workspace;
        driver.Start();
        process.RunHandler = _ => new ProcessResult(0, [], []);
        var configPath = workspace.PathFor($"tart/vms/{Selected}/config.json");
        File.WriteAllText(configPath, "not json");
        using var heldLock = LockCloneConfig(configPath);

        // Act
        var receipt = driver.HasCloneReceipt();

        // Assert
        Assert.False(receipt);
    }

    // Test kind: contract test at the host clone config boundary; missing clone directory fails closed.
    [Fact]
    public void TartDriverHasOwnedCloneRejectsMissingCloneDirectory()
    {
        // Arrange
        (TartDriver driver, FakeProcessPort process, TestWorkspace workspace) = Verified();
        using var _ = workspace;
        driver.Start();
        process.RunHandler = _ => new ProcessResult(0, [], []);
        Directory.Delete(workspace.PathFor($"tart/vms/{Selected}"), recursive: true);

        // Act
        var owned = driver.HasOwnedClone();

        // Assert
        Assert.False(owned);
    }

    private static byte[] CreateTar(string name, string content)
    {
        using var stream = new MemoryStream();
        using (var writer = new TarWriter(stream, TarEntryFormat.Pax, leaveOpen: true))
        {
            var entry = new PaxTarEntry(TarEntryType.RegularFile, name)
            {
                DataStream = new MemoryStream(Encoding.UTF8.GetBytes(content)),
            };
            writer.WriteEntry(entry);
        }

        return stream.ToArray();
    }
}
