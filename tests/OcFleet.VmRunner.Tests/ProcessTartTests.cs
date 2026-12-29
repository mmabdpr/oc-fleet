using System.Formats.Tar;
using System.Text;

namespace OcFleet.VmRunner.Tests;

public sealed class ProcessTartTests
{
    private const string Selected = "selected-clone";

    private static readonly VmPolicy Policy =
        new("tart", Selected, "ui-test-base", [Selected, "clone-a", "clone-b"]);

    private static string Status(params (string Name, string State)[] rows)
    {
        var text = new StringBuilder("Source Name Disk Size Accessed State\n");
        text.Append("local  ui-test-base 100 GB 32 GB 25 minutes ago stopped\n");
        foreach ((string name, string state) in rows)
        {
            if (name != "ui-test-base")
            {
                text.Append("local  ").Append(name).Append(" 100 GB 32 GB 1 minute ago ").Append(state).Append('\n');
            }
        }

        return text.ToString();
    }

    private static TartDriver CreateDriver(
        FakeProcessPort process,
        string receiptDirectory,
        VmPolicy? policy = null,
        Action<TimeSpan>? delay = null,
        string tartUi = "tart-ui",
        bool skipModes = false) =>
        new(policy ?? Policy, process, receiptDirectory, tartUi, "/repo", skipModes, delay);

    private static (TartDriver Driver, FakeProcessPort Process, TestWorkspace Workspace) Verified(
        Func<ProcessRequest, ProcessResult>? handler = null,
        VmPolicy? policy = null,
        Action<TimeSpan>? delay = null,
        bool skipModes = false)
    {
        var workspace = new TestWorkspace();
        var process = new FakeProcessPort
        {
            RunHandler = handler ?? (_ => new ProcessResult(0, Encoding.UTF8.GetBytes(Status()), [])),
        };
        var driver = CreateDriver(process, workspace.PathFor("receipts"), policy, delay, skipModes: skipModes);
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
    public void TartStateSanitizesShortAndLongUnknownStatus()
    {
        // Arrange
        var longState = new string('x', 60) + "?!";

        // Act
        var shortSanitized = TartState.Sanitize("ok-value");
        var sanitized = TartState.Sanitize(longState);

        // Assert
        Assert.Equal("ok-value", shortSanitized);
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
    [Fact]
    public void TartDriverCheckReportsNonzeroExitWithStderrOrExit()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var process = new FakeProcessPort
        {
            RunHandler = request => request.AuditAction == "check"
                ? new ProcessResult(2, [], Encoding.UTF8.GetBytes("boom"))
                : new ProcessResult(0, Encoding.UTF8.GetBytes(Status()), []),
        };
        var driver = CreateDriver(process, workspace.Root);

        // Act
        DriverUnavailableException error = Assert.Throws<DriverUnavailableException>(() => driver.Check());
        process.RunHandler = _ => new ProcessResult(2, [], []);
        DriverUnavailableException empty = Assert.Throws<DriverUnavailableException>(() => driver.Check());

        // Assert
        Assert.Contains("boom", error.Message, StringComparison.Ordinal);
        Assert.Contains("exit 2", empty.Message, StringComparison.Ordinal);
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

    // Test kind: collaboration test between Tart adapter and fake process port.
    [Fact]
    public void TartDriverRefusesEveryTargetOperationBeforeIsolationVerification()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var driver = CreateDriver(new FakeProcessPort(), workspace.Root);

        // Act
        var errors = new Action[]
        {
            () => driver.CloneExists(),
            () => driver.HasOwnedClone(),
            () => driver.Start(),
            () => driver.Stop(),
            () => driver.Delete(),
            () => driver.Execute(new ExecCommand(["true"], "")),
            () => driver.ExecuteAsRoot(new ExecCommand(["true"], "")),
            () => driver.CopyIn(workspace.Root, "/guest", []),
            () => driver.CopyOut("/guest", workspace.Root, workspace.Root),
            () => driver.PathExists("/guest"),
        }.Select(operation => Record.Exception(operation)).ToArray();

        // Assert
        Assert.All(errors, error => Assert.IsType<DriverUnavailableException>(error));
    }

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
    public void TartDriverCloneExistsAndQueryStateTreatAbsentCloneAsStopped()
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
        var state = driver.QueryState();

        // Assert
        Assert.False(exists);
        Assert.Equal(VmPowerState.Stopped, state);
    }

    // Test kind: collaboration test between Tart adapter and fake process port.
    [Fact]
    public void TartDriverCloneExistsReportsTrueAndRejectsBadListing()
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
        process.RunHandler = _ => new ProcessResult(0, Encoding.UTF8.GetBytes("garbage"), []);
        var malformed = Record.Exception(() => driver.CloneExists());
        process.RunHandler = _ => new ProcessResult(0, Encoding.UTF8.GetBytes(
            Status((Selected, "stopped")) + $"local  {Selected} 100 GB 32 GB 1 minute ago stopped\n"), []);
        var duplicate = Record.Exception(() => driver.CloneExists());

        // Assert
        Assert.True(exists);
        Assert.IsType<DriverUnavailableException>(malformed);
        Assert.IsType<DriverUnavailableException>(duplicate);
    }

    // Test kind: collaboration test between Tart adapter and fake process port.
    [Fact]
    public void TartDriverReceiptPathSanitizesUnsafeDirectPolicyNames()
    {
        // Arrange
        var policy = new VmPolicy("tart", "selected/clone", "ui-test-base", ["selected/clone", "a", "b"]);
        var process = new FakeProcessPort
        {
            RunHandler = request => request.AuditAction == "isolation"
                ? new ProcessResult(0, Encoding.UTF8.GetBytes(
                    "Source Name Disk Size Accessed State\n"
                    + "local ui-test-base 100 GB 32 GB 25 minutes ago stopped\n"
                    + "local selected/clone 100 GB 32 GB 1 minute ago stopped\n"), [])
                : new ProcessResult(0, [], []),
        };
        using var workspace = new TestWorkspace();
        var driver = CreateDriver(process, workspace.PathFor("receipts"), policy);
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
        Assert.True(driver.HasOwnedClone());
    }

    // Test kind: collaboration test between Tart adapter and fake process port.
    [Fact]
    public void TartDriverStartFailureDoesNotWriteReceipt()
    {
        // Arrange
        (TartDriver driver, FakeProcessPort process, TestWorkspace workspace) = Verified();
        using var _ = workspace;
        process.RunHandler = _ => new ProcessResult(1, [], Encoding.UTF8.GetBytes("clone failed"));

        // Act
        DriverUnavailableException error = Assert.Throws<DriverUnavailableException>(() => driver.Start());

        // Assert
        Assert.Contains("clone failed", error.Message, StringComparison.Ordinal);
        Assert.False(driver.HasOwnedClone());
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
    public void TartDriverHasOwnedCloneRejectsMalformedOrUnreadableReceipt()
    {
        // Arrange
        (TartDriver driver, FakeProcessPort _, TestWorkspace workspace) = Verified();
        using var _ = workspace;
        var receiptDirectory = workspace.PathFor("receipts");
        Directory.CreateDirectory(receiptDirectory);
        var path = Path.Combine(receiptDirectory, $"clone-{Selected}.receipt");
        File.WriteAllText(path, "wrong");

        // Act
        var malformed = Assert.Throws<DriverUnavailableException>(() => driver.HasOwnedClone());
        File.Delete(path);
        Directory.CreateDirectory(path);
        var unreadable = Assert.Throws<DriverUnavailableException>(() => driver.HasOwnedClone());

        // Assert
        Assert.Contains("malformed", malformed.Message, StringComparison.Ordinal);
        Assert.Contains("cannot read", unreadable.Message, StringComparison.Ordinal);
    }

    // Test kind: contract test at the local receipt file boundary.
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
    public void TartDriverStopAndDeleteRequireOwnershipReceiptAndClearOnDelete()
    {
        // Arrange
        (TartDriver driver, FakeProcessPort process, TestWorkspace workspace) = Verified();
        using var _ = workspace;
        var unowned = Assert.Throws<DriverUnavailableException>(() => driver.Stop());
        Assert.Contains("without a local ownership receipt", unowned.Message, StringComparison.Ordinal);
        var unownedDelete = Assert.Throws<DriverUnavailableException>(() => driver.Delete());
        Assert.Contains("without a local ownership receipt", unownedDelete.Message, StringComparison.Ordinal);
        process.RunHandler = request => request.AuditAction == "isolation"
            ? new ProcessResult(0, Encoding.UTF8.GetBytes(Status()), [])
            : new ProcessResult(0, [], []);
        driver.Start();
        process.Requests.Clear();

        // Act
        driver.Stop();
        driver.Delete();

        // Assert
        Assert.Equal(["stop", Selected], process.Requests[0].Arguments);
        Assert.Equal(["delete", Selected], process.Requests[1].Arguments);
        Assert.False(driver.HasOwnedClone());
    }

    // Test kind: state-based unit test for reserved base refusal.
    [Fact]
    public void TartDriverDeleteRefusesReservedBase()
    {
        // Arrange
        var policy = new VmPolicy("tart", "ui-test-base", "ui-test-base", ["ui-test-base", "a", "b"]);
        var process = new FakeProcessPort();
        using var workspace = new TestWorkspace();
        var driver = CreateDriver(process, workspace.Root, policy);

        // Act
        DriverUnavailableException error = Assert.Throws<DriverUnavailableException>(() => driver.Delete());

        // Assert
        Assert.Contains("reserved base", error.Message, StringComparison.Ordinal);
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
        process.RunHandler = request => request.AuditAction == "isolation"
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
        Assert.Equal(["exec", Selected, "--", "zsh", "-lc"], request.Arguments.Take(5));
        Assert.Equal("probe", request.AuditAction);
        Assert.Contains("/repo dir", request.Arguments[5], StringComparison.Ordinal);
        Assert.Contains("K=V", request.Arguments[5], StringComparison.Ordinal);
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
        driver.ExecuteAsRoot(new ExecCommand(["id", "-u"], string.Empty, ReadOnlyProbe: true));

        // Assert
        ProcessRequest request = process.Requests[^2];
        Assert.Equal(["exec", Selected, "--", "zsh", "-lc"], request.Arguments.Take(5));
        Assert.Equal("sudo -n id -u", request.Arguments[5]);
        Assert.Equal("exec-root", request.AuditAction);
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
                : new ProcessResult(255, [], Encoding.UTF8.GetBytes("tart exec: connection to guest agent failed")),
        };
        using var workspace = new TestWorkspace();
        var driver = CreateDriver(process, workspace.Root, delay: delays.Add);
        driver.VerifyIsolation();
        process.Requests.Clear();

        // Act
        ProcessResult result = driver.Execute(new ExecCommand(["true"], "/", ReadOnlyProbe: retryable));

        // Assert
        Assert.Equal(255, result.ExitCode);
        Assert.Equal(retryable ? 3 : 1, process.Requests.Count);
        Assert.Equal(retryable ? 2 : 0, delays.Count);
    }

    // Test kind: collaboration test between Tart adapter and fake process port.
    [Fact]
    public void TartDriverDoesNotRetryTimeoutOrOtherFailures()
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
    public void TartDriverCopyInUsesBase64TarOverStdioAndFailsClosed()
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
        process.RunHandler = _ => new ProcessResult(4, [], []);

        // Assert
        ProcessRequest request = process.Requests[^1];
        Assert.Equal("copy-in", request.AuditAction);
        Assert.NotNull(request.StandardInput);
        Assert.Contains("base64 -D", request.Arguments[5], StringComparison.Ordinal);
        Assert.Equal(["exec", Selected, "--", "zsh", "-lc"], request.Arguments.Take(5));
        Assert.Throws<CommandPolicyException>(() => driver.CopyIn(source.Root, "/guest", []));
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
        Assert.Contains("| base64", process.Requests[^1].Arguments[5], StringComparison.Ordinal);
        Assert.Equal("copy-out", process.Requests[^1].AuditAction);
    }

    // Test kind: collaboration test between Tart adapter and fake process port.
    [Fact]
    public void TartDriverCopyOutRejectsInvalidBase64AndFailedExit()
    {
        // Arrange
        (TartDriver driver, FakeProcessPort process, TestWorkspace workspace) = Verified();
        using var _ = workspace;
        process.RunHandler = _ => new ProcessResult(0, Encoding.UTF8.GetBytes("not base64!!!"), []);

        // Act
        CommandPolicyException invalid = Assert.Throws<CommandPolicyException>(() => driver.CopyOut("/guest", workspace.PathFor("out"), workspace.Root));
        process.RunHandler = _ => new ProcessResult(5, [], []);
        CommandPolicyException failed = Assert.Throws<CommandPolicyException>(() => driver.CopyOut("/guest", workspace.PathFor("out"), workspace.Root));

        // Assert
        Assert.Contains("invalid base64", invalid.Message, StringComparison.Ordinal);
        Assert.Contains("failed with exit 5", failed.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test between Tart adapter and fake process port.
    [Fact]
    public void TartDriverPathExistsMapsExitCodes()
    {
        // Arrange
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
        var exists = driver.PathExists("/guest/file");
        process.RunHandler = _ => new ProcessResult(1, [], []);
        var missing = driver.PathExists("/guest/file");
        process.RunHandler = _ => new ProcessResult(7, [], []);

        // Assert
        Assert.True(exists);
        Assert.False(missing);
        Assert.Throws<CommandPolicyException>(() => driver.PathExists("/guest/file"));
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
