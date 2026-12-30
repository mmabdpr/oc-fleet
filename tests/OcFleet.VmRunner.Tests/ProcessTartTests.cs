using System.Diagnostics;
using System.Formats.Tar;
using System.Globalization;
using System.Net.Sockets;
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

    private sealed class FailingInitialCopyInIntentAuditLog : IAuditLog
    {
        private bool _failed;

        public void Append(AuditRecord record)
        {
            if (!_failed && record.Action == "copy-in" && record.Phase == "intent")
            {
                _failed = true;
                throw new AuditFailedException("copy-in intent audit unavailable");
            }
        }
    }

    private sealed class FailingInitialCopyInResultAuditLog : IAuditLog
    {
        private bool _failed;

        public void Append(AuditRecord record)
        {
            if (!_failed && record.Action == "copy-in" && record.Phase == "result")
            {
                _failed = true;
                throw new AuditFailedException("copy-in result audit unavailable");
            }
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

    // Test kind: collaboration test for the audited guest process boundary.
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    public void CleanupStagesValidatedProbeAndRemovesStagingOnGuestFailure(int failedStep)
    {
        // Arrange
        (TartDriver driver, FakeProcessPort process, TestWorkspace workspace) = Verified();
        using var cleanup = workspace;
        process.Requests.Clear();
        int count = 0;
        process.RunHandler = _ => ++count == failedStep ? new ProcessResult(9, [], []) : new ProcessResult(0, [], []);
        var command = new ExecCommand(["sh", "-c", "cleanup"], "/", new Dictionary<string, string> { ["PRESERVE"] = "yes" }, AsRoot: true, AuditAction: "run-cleanup", Cleanup: true);

        // Act
        ProcessResult result = driver.Execute(command);

        // Assert
        Assert.Equal(failedStep == 0 ? 0 : 9, result.ExitCode);
        Assert.Contains("mkdir", process.Requests[0].Arguments[^1], StringComparison.Ordinal);
        Assert.Contains("rm -rf", process.Requests[^1].Arguments[^1], StringComparison.Ordinal);
        if (failedStep == 0)
        {
            Assert.Equal(6, process.Requests.Count);
            Assert.All(process.Requests.Skip(1).Take(2), request =>
            {
                Assert.Equal("-i", request.Arguments[1]);
                Assert.NotEmpty(Assert.IsType<byte[]>(request.StandardInput));
            });
            Assert.Contains("sha256sum", process.Requests[3].Arguments[^1], StringComparison.Ordinal);
            Assert.Equal("run-cleanup", process.Requests[4].AuditAction);
            Assert.Contains("OC_FLEET_REAP_PROBE", process.Requests[4].Arguments[^1], StringComparison.Ordinal);
            Assert.Contains("PRESERVE", process.Requests[4].Arguments[^1], StringComparison.Ordinal);
        }
    }

    // Test kind: collaboration test for retry of a confirmed pre-dispatch guest connection failure.
    [Fact]
    public void CleanupRetriesIdenticalTransientRequest()
    {
        // Arrange
        (TartDriver driver, FakeProcessPort process, TestWorkspace workspace) = Verified(delay: _ => { });
        using var cleanup = workspace;
        process.Requests.Clear();
        process.RunHandler = _ => process.Requests.Count == 2
            ? new ProcessResult(1, [], Encoding.UTF8.GetBytes("Failed to connect to the VM using its control socket: unavailable, is the Tart Guest Agent running?"))
            : new ProcessResult(0, [], []);

        // Act
        ProcessResult result = driver.ExecuteAsRoot(new ExecCommand(["true"], "/", RetryTransient: true, Cleanup: true));

        // Assert
        Assert.True(result.Succeeded);
        Assert.Equal(7, process.Requests.Count);
        Assert.Same(process.Requests[1], process.Requests[2]);
    }

    // Test kind: collaboration test for bounded retry of the idempotent probe staging removal.
    [Fact]
    public void CleanupRetriesTransientProbeStagingRemoval()
    {
        // Arrange
        (TartDriver driver, FakeProcessPort process, TestWorkspace workspace) = Verified(delay: _ => { });
        using var cleanup = workspace;
        process.Requests.Clear();
        var removals = 0;
        process.RunHandler = request => IsStagingRemoval(request) && ++removals == 1
            ? ControlSocketFailure()
            : new ProcessResult(0, [], []);

        // Act
        ProcessResult result = driver.ExecuteAsRoot(new ExecCommand(["true"], "/", Cleanup: true));

        // Assert
        Assert.True(result.Succeeded);
        ProcessRequest[] attempts = [.. process.Requests.Where(IsStagingRemoval)];
        Assert.Equal(2, attempts.Length);
        Assert.Same(attempts[0], attempts[1]);
    }

    // Test kind: collaboration test for the retry bound and final failure of probe staging removal.
    [Fact]
    public void CleanupReportsStagingRemovalFailureAfterThreeAttempts()
    {
        // Arrange
        (TartDriver driver, FakeProcessPort process, TestWorkspace workspace) = Verified(delay: _ => { });
        using var cleanup = workspace;
        process.Requests.Clear();
        process.RunHandler = request => IsStagingRemoval(request)
            ? ControlSocketFailure()
            : new ProcessResult(0, [], []);

        // Act
        ProcessResult result = driver.ExecuteAsRoot(new ExecCommand(["true"], "/", Cleanup: true));

        // Assert
        Assert.False(result.Succeeded);
        Assert.Equal(3, process.Requests.Count(IsStagingRemoval));
    }

    // Test kind: collaboration test with real service, driver, auditing adapter, and recovery audit; the primary audit rejects every guest cleanup record.
    [Fact]
    public void ServiceTeardownRecordsCleanupProbeInRecoveryAuditWhenPrimaryFails()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var process = new FakeProcessPort
        {
            RunHandler = request => request.AuditAction switch
            {
                "check" => new ProcessResult(0, Encoding.UTF8.GetBytes("usage: tart-ui"), []),
                "isolation" or "state" => StatusResult(),
                "copy-in" => new ProcessResult(1, [], Encoding.UTF8.GetBytes("copy refused")),
                "stop-verify" => StatusResult((Selected, "stopped")),
                _ => new ProcessResult(0, [], []),
            },
        };
        var tartHome = workspace.PathFor("tart");
        WriteCloneIdentity(tartHome, Selected, "test-identity");
        var recovery = new FakeAuditLog();
        VmRunnerService service = CreateService(
            process,
            tartHome,
            new FailingCleanupAuditLog(),
            recovery,
            new StringWriter(),
            new StringWriter());

        // Act
        service.Run(RunRequest(workspace));

        // Assert
        ProcessRequest[] teardown = [.. process.Requests.Where(request => request.AuditAction is "run-cleanup" or "run-cleanup-probe")];
        string[] expected =
        [
            "run-cleanup-probe", "run-cleanup-probe", "run-cleanup-probe", "run-cleanup-probe",
            "run-cleanup", "run-cleanup-probe",
        ];
        Assert.Equal(expected, teardown.Select(request => request.AuditAction));
        Assert.True(IsStagingRemoval(teardown[^1]));
        Assert.Equal(
            expected.SelectMany(action => new[] { $"intent:{action}", $"result:{action}" }),
            recovery.Records
                .Where(record => record.Action is "run-cleanup" or "run-cleanup-probe")
                .Select(record => $"{record.Phase}:{record.Action}"));
    }

    private sealed class FailingCleanupAuditLog : IAuditLog
    {
        public void Append(AuditRecord record)
        {
            if (record.Action is "run-cleanup" or "run-cleanup-probe")
            {
                throw new AuditFailedException("cleanup audit unavailable");
            }
        }
    }

    private static bool IsStagingRemoval(ProcessRequest request) =>
        request.Arguments[^1].Contains("rm -rf /var/run/oc-fleet-ui-reap-", StringComparison.Ordinal)
        || request.Arguments[^1].Contains("rm -rf '\\''/var/run/oc-fleet-ui-reap-", StringComparison.Ordinal);

    private static ProcessResult ControlSocketFailure() =>
        new(1, [], Encoding.UTF8.GetBytes("Failed to connect to the VM using its control socket: unavailable, is the Tart Guest Agent running?"));

    // Test kind: collaboration test for refusing a non-root cleanup before dispatch.
    [Fact]
    public void CleanupRefusesNonRootDispatch()
    {
        // Arrange
        (TartDriver driver, FakeProcessPort process, TestWorkspace workspace) = Verified();
        using var cleanup = workspace;
        process.Requests.Clear();

        // Act
        ProcessResult result = driver.Execute(new ExecCommand(["true"], "/", Cleanup: true));

        // Assert
        Assert.False(result.Succeeded);
        Assert.Empty(process.Requests);
    }

    // Test kind: collaboration test for audited stdin transfer of the guest probe.
    [Fact]
    public void CleanupAuditsProbeTransfersWithoutLoggingPayloadBytes()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        const string payloadText = "fixture-probe-content-not-for-audit";
        byte[] payloadBytes = Encoding.UTF8.GetBytes(payloadText);
        var process = new FakeProcessPort
        {
            RunHandler = request => request.AuditAction == "isolation" ? StatusResult() : new ProcessResult(0, [], []),
        };
        var audit = new FakeAuditLog();
        var driver = new TartDriver(Policy, new AuditingProcessPort(process, audit, new FakeClock(), "run-probe", Selected),
            workspace.Root, "tart-ui", "/repo", loadProbePayload: () => GuestProbePayload.Create(payloadBytes, "{}"u8.ToArray()));
        driver.VerifyIsolation();
        audit.Records.Clear();
        process.Requests.Clear();

        // Act
        ProcessResult result = driver.Execute(new ExecCommand(["true"], "/", AsRoot: true, AuditAction: "run-cleanup", Cleanup: true));

        // Assert
        Assert.True(result.Succeeded);
        Assert.Equal(payloadBytes, process.Requests[1].StandardInput);
        Assert.Equal(process.Requests.SelectMany(request => new[] { request.AuditAction, request.AuditAction }),
            audit.Records.Select(record => record.Action));
        Assert.All(audit.Records, record =>
        {
            string text = record.ToString();
            Assert.DoesNotContain(payloadText, text, StringComparison.Ordinal);
            Assert.DoesNotContain(Convert.ToBase64String(payloadBytes), text, StringComparison.Ordinal);
        });
    }

    // Test kind: collaboration test for missing payload isolation.
    [Fact]
    public void CleanupDoesNotDispatchWithoutPayload()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var process = new FakeProcessPort
        {
            RunHandler = _ => new ProcessResult(0, Encoding.UTF8.GetBytes(StatusForBase(Policy.SelectedId)), []),
        };
        var driver = new TartDriver(Policy, process, workspace.Root, "tart-ui", "/repo",
            loadProbePayload: () => throw new DriverUnavailableException("probe unavailable"));
        driver.VerifyIsolation();
        process.Requests.Clear();

        // Act
        ProcessResult result = driver.Execute(new ExecCommand(["true"], "/", AsRoot: true, Cleanup: true));

        // Assert
        Assert.Contains("probe unavailable", result.StdErr, StringComparison.Ordinal);
        Assert.Empty(process.Requests);
    }

    // Test kind: collaboration test for unknown dispatch, which must not be retried.
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void CleanupPreservesOriginalDispatchException(int removalFailure)
    {
        // Arrange
        (TartDriver driver, FakeProcessPort process, TestWorkspace workspace) = Verified();
        using var cleanup = workspace;
        process.Requests.Clear();
        var original = new DriverUnavailableException("dispatch unknown");
        process.RunHandler = request =>
        {
            if (request.AuditAction == "run-cleanup")
            {
                throw original;
            }

            if (request.Arguments[^1].Contains("rm -rf", StringComparison.Ordinal))
            {
                if (removalFailure == 1) throw new DriverUnavailableException("removal failed");
                if (removalFailure == 2) throw new IOException("removal failed");
            }

            return new ProcessResult(0, [], []);
        };
        var command = new ExecCommand(["true"], "/", AsRoot: true, AuditAction: "run-cleanup", ReadOnlyProbe: true, Cleanup: true);

        // Act
        var failure = Record.Exception(() => driver.Execute(command));

        // Assert
        Assert.Same(original, failure);
        Assert.Single(process.Requests, request => request.AuditAction == "run-cleanup");
        Assert.Contains("rm -rf", process.Requests[^1].Arguments[^1], StringComparison.Ordinal);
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

    // Test kind: contract test at the real OS process boundary for a timeout whose process-tree kill fails.
    [Fact]
    public async Task SystemProcessPortReturnsTimeoutSnapshotWhenProcessTreeKillFails()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        var port = new SystemProcessPort(
            terminateProcessTree: _ => throw new AggregateException(
                new InvalidOperationException("cannot terminate process tree")));
        using var workspace = new TestWorkspace();
        string pidFile = workspace.PathFor("descendant.pid");
        var request = new ProcessRequest(
            "/bin/sh",
            ["-c", """printf stdout-part; printf stderr-part >&2; echo $$ > "$OC_FLEET_TEST_PID_FILE"; exec sleep 30"""],
            workspace.Root,
            TimeoutMilliseconds: 1_000,
            Environment: new Dictionary<string, string> { ["OC_FLEET_TEST_PID_FILE"] = pidFile });
        var stopwatch = Stopwatch.StartNew();
        try
        {
            // Act
            Task<ProcessResult> run = Task.Run(() => port.Run(request));
            ProcessResult result = await run.WaitAsync(TimeSpan.FromSeconds(8));
            stopwatch.Stop();

            // Assert
            Assert.True(result.TimedOut);
            Assert.Equal(124, result.ExitCode);
            Assert.Equal("stdout-part", result.StdOut);
            Assert.Equal("stderr-part", result.StdErr);
            Assert.True(SignalProcess("-0", pidFile) == 0, "a failed tree termination should leave the child alive during the bounded reap");
            Assert.True(stopwatch.Elapsed >= TimeSpan.FromSeconds(1.8), $"elapsed {stopwatch.Elapsed}");
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5), $"elapsed {stopwatch.Elapsed}");
            Assert.True(run.IsCompleted);
        }
        finally
        {
            _ = SignalProcess("-9", pidFile);
        }
    }

    // Test kind: contract test at the real OS process boundary for a stalled standard-input consumer.
    [Fact]
    public async Task SystemProcessPortBoundsStalledStandardInputDeliveryByTimeout()
    {
        // Arrange
        var port = new SystemProcessPort();
        var payload = new byte[4 * 1024 * 1024];
        var request = new ProcessRequest(
            "/bin/sh",
            ["-c", "sleep 5"],
            Directory.GetCurrentDirectory(),
            TimeoutMilliseconds: 200,
            StandardInput: payload);
        var stopwatch = Stopwatch.StartNew();

        // Act
        Task<ProcessResult> run = Task.Run(() => port.Run(request));
        ProcessResult result = await run.WaitAsync(TimeSpan.FromSeconds(3));
        stopwatch.Stop();

        // Assert
        Assert.True(result.TimedOut);
        Assert.Equal(124, result.ExitCode);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(2), $"elapsed {stopwatch.Elapsed}");
        Assert.True(run.IsCompleted);
    }

    // Test kind: contract test at the real OS process boundary for an early exit during standard-input delivery.
    [Fact]
    public void SystemProcessPortSwallowsBrokenPipeWhenProcessExitsBeforeReadingStandardInput()
    {
        // Arrange
        var port = new SystemProcessPort();
        var payload = new byte[4 * 1024 * 1024];
        var request = new ProcessRequest(
            "/bin/sh",
            ["-c", "printf done"],
            Directory.GetCurrentDirectory(),
            TimeoutMilliseconds: 5_000,
            StandardInput: payload);

        // Act
        ProcessResult result = port.Run(request);

        // Assert
        Assert.False(result.TimedOut);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal("done", result.StdOut);
    }

    // Test kind: contract test at the real OS process boundary for a child that exits while a descendant keeps the standard-input pipe open.
    [Fact]
    public async Task SystemProcessPortBoundsInheritedStandardInputPipeAfterDirectChildExits()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        var port = new SystemProcessPort();
        using var workspace = new TestWorkspace();
        string pidFile = workspace.PathFor("descendant.pid");
        var payload = new byte[4 * 1024 * 1024];
        var request = new ProcessRequest(
            "/bin/sh",
            ["-c", """exec 3<&0; sh -c 'echo $$ > "$OC_FLEET_TEST_PID_FILE"; exec sleep 30' <&3 >/dev/null 2>&1 & exit 0"""],
            workspace.Root,
            TimeoutMilliseconds: 1_000,
            Environment: new Dictionary<string, string> { ["OC_FLEET_TEST_PID_FILE"] = pidFile },
            StandardInput: payload);
        var stopwatch = Stopwatch.StartNew();

        try
        {
            // Act
            Task<ProcessResult> run = Task.Run(() => port.Run(request));
            ProcessResult result = await run.WaitAsync(TimeSpan.FromSeconds(5));
            stopwatch.Stop();

            // Assert
            Assert.True(result.TimedOut);
            Assert.Equal(124, result.ExitCode);
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(3), $"elapsed {stopwatch.Elapsed}");
            Assert.True(run.IsCompleted);
            Assert.Equal(0, SignalProcess("-0", pidFile));
        }
        finally
        {
            _ = SignalProcess("-9", pidFile);
        }
    }

    // Test kind: contract test at the real OS process boundary for a child that exits while a descendant keeps standard input and both output pipes open.
    [Fact]
    public async Task SystemProcessPortBoundsInheritedStandardInputAndOutputPipesAfterDirectChildExits()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        var port = new SystemProcessPort();
        using var workspace = new TestWorkspace();
        string pidFile = workspace.PathFor("descendant.pid");
        var payload = new byte[4 * 1024 * 1024];
        var request = new ProcessRequest(
            "/bin/sh",
            ["-c", """exec 3<&0; printf stdout-part; printf stderr-part >&2; sh -c 'echo $$ > "$OC_FLEET_TEST_PID_FILE"; exec sleep 30' <&3 & exit 0"""],
            workspace.Root,
            TimeoutMilliseconds: 1_000,
            Environment: new Dictionary<string, string> { ["OC_FLEET_TEST_PID_FILE"] = pidFile },
            StandardInput: payload);
        var stopwatch = Stopwatch.StartNew();

        try
        {
            // Act
            Task<ProcessResult> run = Task.Run(() => port.Run(request));
            ProcessResult result = await run.WaitAsync(TimeSpan.FromSeconds(5));
            stopwatch.Stop();

            // Assert
            Assert.True(result.TimedOut);
            Assert.Equal(124, result.ExitCode);
            Assert.Equal("stdout-part", result.StdOut);
            Assert.Equal("stderr-part", result.StdErr);
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(3), $"elapsed {stopwatch.Elapsed}");
            Assert.True(run.IsCompleted);
            Assert.Equal(0, SignalProcess("-0", pidFile));
        }
        finally
        {
            _ = SignalProcess("-9", pidFile);
        }
    }

    // Test kind: true external-boundary integration test for partial output that is still in the OS pipe when the deadline elapses.
    [Theory]
    [InlineData("stdout")]
    [InlineData("stderr")]
    public async Task SystemProcessPortKeepsBufferedOutputWhenReaderHasNotRunByDeadline(string streamName)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        var port = new SystemProcessPort(wrapOutput: stream => new LateReaderStream(stream));
        using var workspace = new TestWorkspace();
        string pidFile = workspace.PathFor("descendant.pid");
        string command = streamName == "stdout"
            ? """printf stdout-part; sh -c 'echo $$ > "$OC_FLEET_TEST_PID_FILE"; exec sleep 30' 2>/dev/null & exit 0"""
            : """printf stderr-part >&2; sh -c 'echo $$ > "$OC_FLEET_TEST_PID_FILE"; exec sleep 30' >/dev/null & exit 0""";
        var request = new ProcessRequest(
            "/bin/sh",
            ["-c", command],
            workspace.Root,
            TimeoutMilliseconds: 2_000,
            Environment: new Dictionary<string, string> { ["OC_FLEET_TEST_PID_FILE"] = pidFile });

        try
        {
            // Act
            ProcessResult result = await Task.Run(() => port.Run(request)).WaitAsync(TimeSpan.FromSeconds(6));

            // Assert
            Assert.True(result.TimedOut);
            Assert.Equal(streamName == "stdout" ? "stdout-part" : string.Empty, result.StdOut);
            Assert.Equal(streamName == "stderr" ? "stderr-part" : string.Empty, result.StdErr);
        }
        finally
        {
            _ = SignalProcess("-9", pidFile);
        }
    }

    // Test kind: collaboration test with the output-stream seam for a source that never runs out of data after the deadline.
    [Fact]
    public async Task SystemProcessPortCapsOutputSweptAfterDeadline()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        const int sweepByteLimit = 1024 * 1024;
        var port = new SystemProcessPort(wrapOutput: stream => new LateReaderStream(stream, endless: true));
        var request = new ProcessRequest(
            "/bin/sh",
            ["-c", "exec sleep 30"],
            Directory.GetCurrentDirectory(),
            TimeoutMilliseconds: 200);

        // Act
        ProcessResult result = await Task.Run(() => port.Run(request)).WaitAsync(TimeSpan.FromSeconds(6));

        // Assert
        Assert.True(result.TimedOut);
        Assert.Equal(sweepByteLimit, result.StdOut.Length);
        Assert.Equal(sweepByteLimit, result.StdErr.Length);
    }

    // Test kind: contract test at the real OS process boundary for a child that exits while a descendant keeps only one output pipe open.
    [Theory]
    [InlineData("stdout")]
    [InlineData("stderr")]
    public async Task SystemProcessPortBoundsInheritedOutputStreamAfterDirectChildExits(string streamName)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        var port = new SystemProcessPort();
        using var workspace = new TestWorkspace();
        string pidFile = workspace.PathFor("descendant.pid");
        string command = streamName == "stdout"
            ? """printf stdout-part; sh -c 'echo $$ > "$OC_FLEET_TEST_PID_FILE"; exec sleep 30' 2>/dev/null & exit 0"""
            : """printf stderr-part >&2; sh -c 'echo $$ > "$OC_FLEET_TEST_PID_FILE"; exec sleep 30' >/dev/null & exit 0""";
        var request = new ProcessRequest(
            "/bin/sh",
            ["-c", command],
            workspace.Root,
            TimeoutMilliseconds: 2_000,
            Environment: new Dictionary<string, string> { ["OC_FLEET_TEST_PID_FILE"] = pidFile });
        var stopwatch = Stopwatch.StartNew();

        try
        {
            // Act
            Task<ProcessResult> run = Task.Run(() => port.Run(request));
            ProcessResult result = await run.WaitAsync(TimeSpan.FromSeconds(6));
            stopwatch.Stop();

            // Assert
            Assert.True(result.TimedOut);
            Assert.Equal(124, result.ExitCode);
            Assert.Equal(streamName == "stdout" ? "stdout-part" : string.Empty, result.StdOut);
            Assert.Equal(streamName == "stderr" ? "stderr-part" : string.Empty, result.StdErr);
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(4), $"elapsed {stopwatch.Elapsed}");
            Assert.True(run.IsCompleted);
            Assert.Equal(0, SignalProcess("-0", pidFile));
        }
        finally
        {
            _ = SignalProcess("-9", pidFile);
        }
    }

    // Test kind: contract test for unexpected standard-input I/O failures through the adapter stream seam.
    [Theory]
    [InlineData("write")]
    [InlineData("flush")]
    [InlineData("close")]
    public void SystemProcessPortPropagatesUnexpectedStandardInputIoFailure(string operation)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        Exception failure = operation switch
        {
            "write" => new IOException("write failed"),
            "flush" => new IOException("flush failed", new SocketException(13)),
            _ => new IOException("close failed"),
        };
        var port = new SystemProcessPort(
            process => new ConfigurableInputStream(process.StandardInput.BaseStream, operation, failure));
        var request = new ProcessRequest(
            "/bin/sh",
            ["-c", "printf done"],
            Directory.GetCurrentDirectory(),
            TimeoutMilliseconds: 5_000,
            StandardInput: Encoding.UTF8.GetBytes("payload"));

        // Act
        IOException error = Assert.Throws<IOException>(() => port.Run(request));

        // Assert
        Assert.Contains(operation, error.Message, StringComparison.Ordinal);
    }

    // Test kind: contract test for confirmed broken-pipe closure through the adapter stream seam.
    [Fact]
    public void SystemProcessPortSuppressesConfirmedBrokenPipeWhenClosingStandardInput()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        var brokenPipe = new IOException("pipe broken", new SocketException(32));
        var port = new SystemProcessPort(
            process => new ConfigurableInputStream(process.StandardInput.BaseStream, "close", brokenPipe));
        var request = new ProcessRequest(
            "/bin/sh",
            ["-c", "printf done"],
            Directory.GetCurrentDirectory(),
            TimeoutMilliseconds: 5_000,
            StandardInput: Encoding.UTF8.GetBytes("payload"));

        // Act
        ProcessResult result = port.Run(request);

        // Assert
        Assert.False(result.TimedOut);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal("done", result.StdOut);
    }

    // Test kind: contract test for non-broken-pipe socket errors through the adapter stream seam.
    [Theory]
    [InlineData("write")]
    [InlineData("flush")]
    [InlineData("close")]
    public void SystemProcessPortPropagatesNonBrokenPipeSocketError(string operation)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        var failure = new IOException($"{operation} errno 109", new SocketException(109));
        var port = new SystemProcessPort(
            process => new ConfigurableInputStream(process.StandardInput.BaseStream, operation, failure));
        var request = new ProcessRequest(
            "/bin/sh",
            ["-c", "printf done"],
            Directory.GetCurrentDirectory(),
            TimeoutMilliseconds: 5_000,
            StandardInput: Encoding.UTF8.GetBytes("payload"));

        // Act
        IOException error = Assert.Throws<IOException>(() => port.Run(request));

        // Assert
        Assert.Contains(operation, error.Message, StringComparison.Ordinal);
    }

    // Test kind: contract test for Windows broken-pipe HRESULT closure through the adapter stream seam.
    [Theory]
    [InlineData(unchecked((int)0x8007006D))]
    [InlineData(unchecked((int)0x800700E8))]
    public void SystemProcessPortSuppressesWindowsPipeClosureWhenClosingStandardInput(int hresult)
    {
        // Arrange
        var brokenPipe = new IOException("pipe broken", hresult);
        var port = new SystemProcessPort(
            process => new ConfigurableInputStream(process.StandardInput.BaseStream, "close", brokenPipe));
        var request = new ProcessRequest(
            "/bin/sh",
            ["-c", "printf done"],
            Directory.GetCurrentDirectory(),
            TimeoutMilliseconds: 5_000,
            StandardInput: Encoding.UTF8.GetBytes("payload"));

        // Act
        ProcessResult result = port.Run(request);

        // Assert
        Assert.False(result.TimedOut);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal("done", result.StdOut);
    }

    // Test kind: contract test for cancellation not caused by a process timeout.
    [Fact]
    public void SystemProcessPortPropagatesStandardInputCancellationWhenProcessHasNotTimedOut()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        var port = new SystemProcessPort(
            process => new ConfigurableInputStream(
                process.StandardInput.BaseStream,
                "cancel",
                new OperationCanceledException("unexpected cancellation")));
        var request = new ProcessRequest(
            "/bin/sh",
            ["-c", "printf done"],
            Directory.GetCurrentDirectory(),
            TimeoutMilliseconds: 5_000,
            StandardInput: Encoding.UTF8.GetBytes("payload"));

        // Act
        OperationCanceledException error = Assert.Throws<OperationCanceledException>(() => port.Run(request));

        // Assert
        Assert.Contains("unexpected cancellation", error.Message, StringComparison.Ordinal);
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

        // Act
        Exception?[] outcomes = RunStartThenDeniedCleanup();

        // Assert
        ProcessUnavailableException startFailure = Assert.IsType<ProcessUnavailableException>(outcomes[0]);
        Assert.Contains("cannot start process", startFailure.Message, StringComparison.Ordinal);
        Assert.False(driver.HasCloneReceipt());
        DriverUnavailableException cleanupFailure = Assert.IsType<DriverUnavailableException>(outcomes[1]);
        Assert.Contains(expected, cleanupFailure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(process.Requests, request => request.AuditAction is "stop" or "delete");

        Exception?[] RunStartThenDeniedCleanup()
        {
            var startResult = Record.Exception(() => driver.Start());
            var cleanupResult = Record.Exception(() =>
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
            return [startResult, cleanupResult];
        }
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
    [Fact]
    public void TartDriverStartUndispatchedResultAuditFailureDropsPendingReceipt()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var tartHome = workspace.PathFor("tart");
        WriteCloneIdentity(tartHome, Selected, "test-identity");
        var process = new FakeProcessPort
        {
            RunHandler = request => IsStatusRequest(request)
                ? StatusResult()
                : throw new IOException("start transport failed"),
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
        Assert.False(error.Dispatched);
        Assert.False(error.IntentRejected);
        Assert.Contains("result audit unavailable", error.Message, StringComparison.Ordinal);
        Assert.False(driver.HasCloneReceipt());
        Assert.False(File.Exists(workspace.PathFor($"receipts/clone-{Selected}.receipt")));
    }

    // Test kind: collaboration test between Tart adapter and the auditing process port.
    [Theory]
    [InlineData("stop", "without a local ownership receipt")]
    [InlineData("delete", "without a local ownership receipt")]
    public void TartDriverStartUndispatchedResultAuditFailureDeniesCleanup(string operation, string expected)
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var tartHome = workspace.PathFor("tart");
        WriteCloneIdentity(tartHome, Selected, "test-identity");
        var process = new FakeProcessPort
        {
            RunHandler = request => IsStatusRequest(request)
                ? StatusResult()
                : throw new IOException("start transport failed"),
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
        Exception?[] outcomes = RunStartThenDeniedCleanup();

        // Assert
        AuditFailedException startFailure = Assert.IsType<AuditFailedException>(outcomes[0]);
        Assert.False(startFailure.Dispatched);
        Assert.False(startFailure.IntentRejected);
        Assert.Contains("result audit unavailable", startFailure.Message, StringComparison.Ordinal);
        Assert.False(driver.HasCloneReceipt());
        DriverUnavailableException cleanupFailure = Assert.IsType<DriverUnavailableException>(outcomes[1]);
        Assert.Contains(expected, cleanupFailure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(process.Requests, request => request.AuditAction is "stop" or "delete");

        Exception?[] RunStartThenDeniedCleanup()
        {
            var startResult = Record.Exception(() => driver.Start());
            var cleanupResult = Record.Exception(() =>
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
            return [startResult, cleanupResult];
        }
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

        // Act
        Exception?[] outcomes = RunStartThenDeniedCleanup();

        // Assert
        AuditFailedException startFailure = Assert.IsType<AuditFailedException>(outcomes[0]);
        Assert.False(startFailure.Dispatched);
        Assert.False(startFailure.IntentRejected);
        Assert.Contains("audit unavailable", startFailure.Message, StringComparison.Ordinal);
        Assert.False(driver.HasCloneReceipt());
        DriverUnavailableException cleanupFailure = Assert.IsType<DriverUnavailableException>(outcomes[1]);
        Assert.Contains(expected, cleanupFailure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(process.Requests, request => request.AuditAction is "stop" or "delete");

        Exception?[] RunStartThenDeniedCleanup()
        {
            var startResult = Record.Exception(() => driver.Start());
            var cleanupResult = Record.Exception(() =>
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
            return [startResult, cleanupResult];
        }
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

    // Test kind: collaboration test between Tart adapter, auditing adapter, and stateful guest double behind the process port.
    [Fact]
    public void TartDriverCopyInChunksLargeWorkspaceAndAuditsEveryStep()
    {
        // Arrange
        using var source = new TestWorkspace();
        const int fileSize = 6 * 1024 * 1024;
        WriteDeterministicFile(source.PathFor("large.bin"), fileSize);
        var expectedPayload = Encoding.UTF8.GetBytes(
            Convert.ToBase64String(new WorkspaceTar([]).Create(source.Root)) + "\n");
        var guest = new StatefulCopyInGuest();
        using var workspace = new TestWorkspace();
        var process = new FakeProcessPort
        {
            RunHandler = request => request.AuditAction == "isolation"
                ? StatusResult()
                : guest.Handle(request),
        };
        var tartHome = workspace.PathFor("tart");
        WriteCloneIdentity(tartHome, Selected, "test-identity");
        var audit = new FakeAuditLog();
        var driver = new TartDriver(
            Policy,
            new AuditingProcessPort(process, audit, new FakeClock(), "run-copy", Selected),
            workspace.PathFor("receipts"),
            "tart-ui",
            "/repo",
            false,
            null,
            tartHome);
        driver.VerifyIsolation();
        process.Requests.Clear();
        audit.Records.Clear();

        // Act
        driver.CopyIn(source.Root, "/guest", []);

        // Assert
        Assert.True(guest.Uploads.Count > 1);
        Assert.All(guest.Uploads, upload => Assert.InRange(upload.Bytes.Length, 1, 4_194_304));
        Assert.All(guest.Uploads.Take(guest.Uploads.Count - 1), upload => Assert.Equal(4_194_304, upload.Bytes.Length));
        string staging = Assert.Single(guest.StagingDirectories);
        Assert.Equal(
            Enumerable.Range(0, guest.Uploads.Count).Select(index => $"part-{index:D5}"),
            guest.Uploads.Select(upload => upload.PartPath[(upload.PartPath.LastIndexOf('/') + 1)..]));
        Assert.All(guest.Uploads, upload => Assert.Equal(staging, upload.PartPath[..upload.PartPath.LastIndexOf('/')]));
        byte[] uploaded = guest.Uploads.SelectMany(upload => upload.Bytes).ToArray();
        Assert.Equal(expectedPayload, uploaded);
        Assert.All(process.Requests, request => Assert.Equal("copy-in", request.AuditAction));
        Assert.Equal(guest.Uploads.Count, process.Requests.Count(request => request.StandardInput is not null));
        Assert.All(
            process.Requests,
            request => Assert.Equal(request.StandardInput is not null, request.Arguments.Contains("-i")));
        Assert.Equal(guest.Uploads.Count + 2, process.Requests.Count);
        Assert.All(audit.Records, record => Assert.Equal("copy-in", record.Action));
        Assert.Equal(process.Requests.Count * 2, audit.Records.Count);
        var firstChunkText = Encoding.ASCII.GetString(guest.Uploads[0].Bytes.AsSpan(0, 64));
        Assert.DoesNotContain(audit.Records, record => record.Command.Contains(firstChunkText, StringComparison.Ordinal));
        Assert.Equal(1, guest.ExtractCount);
        Assert.Equal(0, guest.CleanupCount);
        Assert.Equal(0, guest.TransportFailureCount);
    }

    // Test kind: collaboration test between Tart adapter and stateful guest double behind the process port.
    [Fact]
    public void TartDriverCopyInTransfersLargeWorkspaceWithoutTransportFailure()
    {
        // Arrange
        using var source = new TestWorkspace();
        const int fileSize = 19 * 1024 * 1024;
        byte[] content = CreateDeterministicBytes(fileSize);
        File.WriteAllBytes(source.PathFor("large.bin"), content);
        File.WriteAllText(source.PathFor("note.txt"), "large-workspace");
        var guest = new StatefulCopyInGuest();
        (TartDriver driver, FakeProcessPort _, TestWorkspace workspace) = Verified(
            handler: request => request.AuditAction == "isolation"
                ? StatusResult()
                : guest.Handle(request));
        using var workspaceScope = workspace;

        // Act
        Exception? failure = Record.Exception(() => driver.CopyIn(source.Root, "/guest", []));

        // Assert
        Assert.Empty(guest.TransportFailureMessages);
        Assert.Null(failure);
        Assert.Equal(0, guest.TransportFailureCount);
        Assert.Equal(1, guest.ExtractCount);
        Assert.Equal(0, guest.CleanupCount);
        Assert.Equal(content, guest.ExtractedFiles["large.bin"]);
        Assert.Equal("large-workspace", Encoding.UTF8.GetString(guest.ExtractedFiles["note.txt"]));
        Assert.True(guest.Uploads.Count > 1);
        Assert.All(guest.Uploads, upload => Assert.InRange(upload.Bytes.Length, 1, 4_194_304));
        Assert.True(guest.Uploads.Sum(upload => upload.Bytes.Length) > 25 * 1024 * 1024);
    }

    // Test kind: collaboration test between Tart adapter and stateful guest double behind the process port.
    [Fact]
    public void TartDriverCopyInStagesChunksThenExtractsWithGuardedScript()
    {
        // Arrange
        using var source = new TestWorkspace();
        File.WriteAllText(source.PathFor("file.txt"), "content");
        var guest = new StatefulCopyInGuest();
        (TartDriver driver, FakeProcessPort process, TestWorkspace workspace) = VerifiedCopyIn(guest);
        using var _ = workspace;

        // Act
        driver.CopyIn(source.Root, "/guest dir", ["skip"]);

        // Assert
        Assert.All(process.Requests, request => Assert.DoesNotContain("--", request.Arguments));
        Assert.Equal(1, guest.MkdirCount);
        Assert.Equal(1, guest.ExtractCount);
        string staging = Assert.Single(guest.StagingDirectories);
        Assert.True(IsStagingDirectory(staging));
        Assert.Equal($"umask 077; mkdir {staging}", guest.Scripts[0]);
        Assert.Equal(guest.Uploads.Count + 2, guest.Scripts.Count);
        for (var index = 0; index < guest.Uploads.Count; index++)
        {
            Assert.Equal($"umask 077; cat > {staging}/part-{index:D5}", guest.Scripts[index + 1]);
        }

        var payloadBytes = guest.Uploads.Sum(upload => upload.Bytes.Length);
        var extractScript = guest.Scripts[^1];
        Assert.StartsWith("set -o pipefail; trap ", extractScript, StringComparison.Ordinal);
        Assert.Contains($"trap 'rm -rf {staging}' EXIT; ", extractScript, StringComparison.Ordinal);
        Assert.Contains($"test \"$(cat {staging}/part-* | wc -c)\" -eq {payloadBytes}", extractScript, StringComparison.Ordinal);
        Assert.Contains(
            $" && mkdir -p '/guest dir' && cat {staging}/part-* | base64 -d | tar -C '/guest dir' -x -f -",
            extractScript,
            StringComparison.Ordinal);
        Assert.DoesNotContain("base64 -D", extractScript, StringComparison.Ordinal);
        ProcessRequest mkdirRequest = process.Requests[0];
        Assert.Equal(["exec", Selected, "zsh", "-lc"], mkdirRequest.Arguments.Take(4));
        Assert.Equal(5, mkdirRequest.Arguments.Count);
        Assert.StartsWith("bash -c ", mkdirRequest.Arguments[4], StringComparison.Ordinal);
        Assert.EndsWith(" oc-fleet-copy", mkdirRequest.Arguments[4], StringComparison.Ordinal);
        Assert.Null(mkdirRequest.StandardInput);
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

    // Test kind: collaboration test between Tart adapter, auditing adapter, and stateful guest double behind the process port.
    [Fact]
    public void TartDriverCopyInSkipsGuestCleanupWhenInitialAuditIntentRejectsDispatch()
    {
        // Arrange
        using var source = new TestWorkspace();
        File.WriteAllText(source.PathFor("file.txt"), "content");
        var guest = new StatefulCopyInGuest();
        using var workspace = new TestWorkspace();
        var tartHome = workspace.PathFor("tart");
        WriteCloneIdentity(tartHome, Selected, "test-identity");
        var process = new FakeProcessPort
        {
            RunHandler = request => request.AuditAction == "isolation"
                ? StatusResult()
                : guest.Handle(request),
        };
        var driver = new TartDriver(
            Policy,
            new AuditingProcessPort(
                process,
                new FailingInitialCopyInIntentAuditLog(),
                new FakeClock(),
                "run-copy",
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
        AuditFailedException error = Assert.Throws<AuditFailedException>(
            () => driver.CopyIn(source.Root, "/guest", []));

        // Assert
        Assert.False(error.Dispatched);
        Assert.True(error.IntentRejected);
        Assert.Equal("copy-in intent audit unavailable", error.Message);
        Assert.Empty(process.Requests);
        Assert.Empty(guest.Requests);
        Assert.Empty(guest.Scripts);
        Assert.Equal(0, guest.MkdirCount);
        Assert.Equal(0, guest.CleanupCount);
        Assert.Equal(0, guest.ExtractCount);
    }

    // Test kind: collaboration test between Tart adapter, auditing adapter, and stateful guest double behind the process port.
    [Fact]
    public void TartDriverCopyInCleansStagingWhenInitialAuditResultFailsAfterDispatch()
    {
        // Arrange
        using var source = new TestWorkspace();
        File.WriteAllText(source.PathFor("file.txt"), "content");
        var guest = new StatefulCopyInGuest();
        using var workspace = new TestWorkspace();
        var tartHome = workspace.PathFor("tart");
        WriteCloneIdentity(tartHome, Selected, "test-identity");
        var process = new FakeProcessPort
        {
            RunHandler = request => request.AuditAction == "isolation"
                ? StatusResult()
                : guest.Handle(request),
        };
        var driver = new TartDriver(
            Policy,
            new AuditingProcessPort(
                process,
                new FailingInitialCopyInResultAuditLog(),
                new FakeClock(),
                "run-copy",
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
        AuditFailedException error = Assert.Throws<AuditFailedException>(
            () => driver.CopyIn(source.Root, "/guest", []));

        // Assert
        Assert.True(error.Dispatched);
        Assert.False(error.IntentRejected);
        Assert.Contains("copy-in result audit unavailable", error.Message, StringComparison.Ordinal);
        Assert.Equal(1, guest.MkdirCount);
        Assert.Equal(1, guest.CleanupCount);
        Assert.Empty(guest.Uploads);
        Assert.Equal(0, guest.ExtractCount);
        string staging = Assert.Single(guest.StagingDirectories);
        Assert.Equal(staging, Assert.Single(guest.CleanupDirectories));
        Assert.True(guest.CleanupStagingPresent[staging]);
        Assert.False(guest.HasStagingDirectory(staging));
    }

    // Test kind: collaboration test between Tart adapter, auditing adapter, and stateful guest double behind the process port.
    [Fact]
    public void TartDriverCopyInCleansStagingWhenInnerFailureAndResultAuditFailsAfterDispatch()
    {
        // Arrange
        using var source = new TestWorkspace();
        File.WriteAllText(source.PathFor("file.txt"), "content");
        var guest = new StatefulCopyInGuest { MkdirException = new IOException("mkdir transport failed") };
        using var workspace = new TestWorkspace();
        var tartHome = workspace.PathFor("tart");
        WriteCloneIdentity(tartHome, Selected, "test-identity");
        var process = new FakeProcessPort
        {
            RunHandler = request => request.AuditAction == "isolation"
                ? StatusResult()
                : guest.Handle(request),
        };
        var driver = new TartDriver(
            Policy,
            new AuditingProcessPort(
                process,
                new FailingInitialCopyInResultAuditLog(),
                new FakeClock(),
                "run-copy",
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
        AuditFailedException error = Assert.Throws<AuditFailedException>(
            () => driver.CopyIn(source.Root, "/guest", []));

        // Assert
        Assert.False(error.Dispatched);
        Assert.False(error.IntentRejected);
        Assert.Equal("copy-in result audit unavailable", error.Message);
        string staging = Assert.Single(guest.StagingDirectories);
        Assert.True(IsStagingDirectory(staging));
        Assert.Equal(1, guest.MkdirCount);
        Assert.Equal(1, guest.CleanupCount);
        Assert.Equal(staging, Assert.Single(guest.CleanupDirectories));
        Assert.True(guest.CleanupStagingPresent[staging]);
        Assert.False(guest.HasStagingDirectory(staging));
        Assert.Empty(guest.Uploads);
        Assert.Equal(0, guest.ExtractCount);
    }

    // Test kind: collaboration test between Tart adapter and a tart-ui/Tart argument-parsing double.
    [Fact]
    public void TartDriverCopyInArgvReachesZshUnderTartUiAndTartParsing()
    {
        // Arrange
        using var source = new TestWorkspace();
        File.WriteAllText(source.PathFor("marker.txt"), "content");
        var guest = new StatefulCopyInGuest();
        var process = new FakeProcessPort
        {
            RunHandler = request => request.AuditAction switch
            {
                "isolation" => new ProcessResult(0, Encoding.UTF8.GetBytes(Status()), []),
                "copy-in" when TartGuestProgram(request) == "zsh" => guest.Handle(request),
                _ => new ProcessResult(127, [], Encoding.UTF8.GetBytes("tart: cannot run program")),
            },
        };
        using var workspace = new TestWorkspace();
        var driver = CreateDriver(process, workspace.Root);
        driver.VerifyIsolation();
        process.Requests.Clear();

        // Act
        driver.CopyIn(source.Root, "/guest dir", ["skip"]);

        // Assert
        Assert.All(process.Requests, request => Assert.Equal("zsh", TartGuestProgram(request)));
        Assert.All(process.Requests, request => Assert.DoesNotContain("--", request.Arguments));
        Assert.Equal(guest.Uploads.Count + 2, process.Requests.Count);
        foreach (ProcessRequest request in process.Requests)
        {
            if (request.StandardInput is not null)
            {
                Assert.Equal(["exec", "-i", Selected, "zsh", "-lc"], request.Arguments.Take(5));
                Assert.Equal(6, request.Arguments.Count);
            }
            else
            {
                Assert.Equal(["exec", Selected, "zsh", "-lc"], request.Arguments.Take(4));
                Assert.Equal(5, request.Arguments.Count);
            }

            Assert.StartsWith("bash -c ", request.Arguments[^1], StringComparison.Ordinal);
        }

        Assert.Equal(1, guest.ExtractCount);
    }

    // Test kind: collaboration test between Tart adapter and stateful guest double behind the process port.
    [Theory]
    [InlineData("mkdir", 3)]
    [InlineData("middle-chunk", 7)]
    [InlineData("extract", 9)]
    [InlineData("timeout", 124)]
    public void TartDriverCopyInFailureStopsTransferAndCleansStagingOnce(string scenario, int expectedExit)
    {
        // Arrange
        using var source = new TestWorkspace();
        WriteDeterministicFile(source.PathFor("large.bin"), 6 * 1024 * 1024);
        var guest = new StatefulCopyInGuest();
        switch (scenario)
        {
            case "mkdir":
                guest.FailMkdirAttempt = 1;
                guest.FailMkdirExitCode = expectedExit;
                break;
            case "middle-chunk":
                guest.FailUploadOrdinal = 2;
                guest.FailUploadExitCode = expectedExit;
                break;
            case "extract":
                guest.FailExtractExitCode = expectedExit;
                break;
            case "timeout":
                guest.FailUploadOrdinal = 2;
                guest.FailUploadExitCode = expectedExit;
                guest.UploadTimedOut = true;
                break;
            default:
                throw new InvalidOperationException($"unknown scenario {scenario}");
        }

        (TartDriver driver, FakeProcessPort _, TestWorkspace workspace) = VerifiedCopyIn(guest);
        using var _ = workspace;

        // Act
        CommandPolicyException error = Assert.Throws<CommandPolicyException>(
            () => driver.CopyIn(source.Root, "/guest", []));

        // Assert
        Assert.Contains($"failed with exit {expectedExit}", error.Message, StringComparison.Ordinal);
        Assert.Equal(1, guest.MkdirCount);
        Assert.Equal(1, guest.CleanupCount);
        string staging = Assert.Single(guest.StagingDirectories);
        Assert.Equal(staging, Assert.Single(guest.CleanupDirectories));
        if (scenario == "mkdir")
        {
            Assert.Empty(guest.Uploads);
            Assert.Equal(0, guest.ExtractCount);
        }
        else if (scenario is "middle-chunk" or "timeout")
        {
            Assert.Single(guest.Uploads);
            Assert.Equal(0, guest.ExtractCount);
            Assert.Equal(2, guest.UploadAttempts.Count);
        }
        else
        {
            Assert.NotEmpty(guest.Uploads);
            Assert.Equal(1, guest.ExtractCount);
        }
    }

    // Test kind: collaboration test between Tart adapter and stateful guest double behind the process port.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TartDriverCopyInPreservesPrimaryFailureWhenCleanupAlsoThrows(bool auditFailure)
    {
        // Arrange
        using var source = new TestWorkspace();
        WriteDeterministicFile(source.PathFor("large.bin"), 6 * 1024 * 1024);
        var guest = new StatefulCopyInGuest
        {
            UploadExceptionOrdinal = 2,
            UploadException = auditFailure
                ? new AuditFailedException("upload audit failed", dispatched: true)
                : new IOException("upload transport broke"),
            CleanupException = auditFailure
                ? new AuditFailedException("cleanup audit failed", dispatched: true)
                : new IOException("cleanup transport broke"),
        };
        (TartDriver driver, FakeProcessPort _, TestWorkspace workspace) = VerifiedCopyIn(guest);
        using var _ = workspace;

        // Act
        Exception error = auditFailure
            ? Assert.Throws<AuditFailedException>(() => driver.CopyIn(source.Root, "/guest", []))
            : Assert.Throws<IOException>(() => driver.CopyIn(source.Root, "/guest", []));

        // Assert
        Assert.Equal(auditFailure ? "upload audit failed" : "upload transport broke", error.Message);
        Assert.Equal(1, guest.CleanupCount);
        Assert.Equal(0, guest.ExtractCount);
        Assert.Single(guest.Uploads);
        Assert.Equal(2, guest.UploadAttempts.Count);
    }

    // Test kind: collaboration test between Tart adapter and stateful guest double behind the process port.
    [Fact]
    public void TartDriverCopyInNewAttemptUsesFreshStagingDirectoryAfterFailure()
    {
        // Arrange
        using var source = new TestWorkspace();
        File.WriteAllText(source.PathFor("file.txt"), "content");
        var guest = new StatefulCopyInGuest { FailMkdirAttempt = 1, FailMkdirExitCode = 4 };
        (TartDriver driver, FakeProcessPort _, TestWorkspace workspace) = VerifiedCopyIn(guest);
        using var workspaceScope = workspace;

        // Act
        Exception?[] failures = RunCopyInAttempts();

        // Assert
        CommandPolicyException first = Assert.IsType<CommandPolicyException>(failures[0]);
        Assert.Contains("failed with exit 4", first.Message, StringComparison.Ordinal);
        Assert.Null(failures[1]);
        Assert.Equal(2, guest.StagingDirectories.Count);
        string firstStaging = guest.StagingDirectories[0];
        string secondStaging = guest.StagingDirectories[1];
        Assert.True(IsStagingDirectory(firstStaging));
        Assert.True(IsStagingDirectory(secondStaging));
        Assert.NotEqual(firstStaging, secondStaging);
        Assert.Equal(firstStaging, Assert.Single(guest.CleanupDirectories));
        Assert.Equal(1, guest.CleanupCount);
        Assert.Equal(1, guest.ExtractCount);

        Exception?[] RunCopyInAttempts() =>
        [
            Record.Exception(() => driver.CopyIn(source.Root, "/guest", [])),
            Record.Exception(() => driver.CopyIn(source.Root, "/guest", [])),
        ];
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

    private static (TartDriver Driver, FakeProcessPort Process, TestWorkspace Workspace) VerifiedCopyIn(
        StatefulCopyInGuest guest)
    {
        var workspace = new TestWorkspace();
        var tartHome = workspace.PathFor("tart");
        WriteCloneIdentity(tartHome, Selected, "test-identity");
        var process = new FakeProcessPort
        {
            RunHandler = request => request.AuditAction == "isolation"
                ? StatusResult()
                : guest.Handle(request),
        };
        var driver = CreateDriver(process, workspace.PathFor("receipts"), Policy, tartHome: tartHome);
        driver.VerifyIsolation();
        process.Requests.Clear();
        return (driver, process, workspace);
    }

    private static byte[] CreateDeterministicBytes(int length)
    {
        var data = new byte[length];
        for (var index = 0; index < data.Length; index++)
        {
            data[index] = (byte)((index % 251) + 1);
        }

        return data;
    }

    private static void WriteDeterministicFile(string path, int length) =>
        File.WriteAllBytes(path, CreateDeterministicBytes(length));

    private static bool IsStagingDirectory(string value)
    {
        const string prefix = "/tmp/oc-fleet-copy-";
        return value.StartsWith(prefix, StringComparison.Ordinal)
            && value.Length == prefix.Length + 32
            && value[prefix.Length..].All(character => char.IsAsciiHexDigitLower(character) || char.IsAsciiDigit(character));
    }

    private static int SignalProcess(string signal, string pidFile)
    {
        var processId = File.ReadAllText(pidFile).Trim();
        using Process kill = Process.Start(new ProcessStartInfo
        {
            FileName = "/bin/kill",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            ArgumentList = { signal, processId },
        })!;
        kill.WaitForExit();
        return kill.ExitCode;
    }

    private static class TartGuestScript
    {
        public static string Script(ProcessRequest request)
        {
            var commandLine = request.Arguments[^1];
            const string prefix = "bash -c ";
            const string suffix = " oc-fleet-copy";
            if (!commandLine.StartsWith(prefix, StringComparison.Ordinal)
                || !commandLine.EndsWith(suffix, StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"unexpected guest command wrapper: {commandLine}");
            }

            return Unquote(commandLine[prefix.Length..^suffix.Length]);
        }

        public static string Unquote(string token)
        {
            if (token.Length >= 2 && token[0] == '\'' && token[^1] == '\'')
            {
                return token[1..^1].Replace("'\\''", "'", StringComparison.Ordinal);
            }

            return token;
        }
    }

    // Holds the first read until it is cancelled, like a reader that is not scheduled before the deadline.
    private sealed class LateReaderStream(Stream inner, bool endless = false) : Stream
    {
        private bool _held;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_held)
            {
                _held = true;
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            if (endless)
            {
                buffer.Span.Fill((byte)'x');
                return buffer.Length;
            }

            return await inner.ReadAsync(buffer, cancellationToken);
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush() => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class ConfigurableInputStream(Stream inner, string operation, Exception failure) : Stream
    {
        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
            if (operation == "flush")
            {
                throw failure;
            }
        }

        public override Task FlushAsync(CancellationToken cancellationToken) =>
            operation == "flush" ? Task.FromException(failure) : Task.CompletedTask;

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (operation is "write" or "cancel")
            {
                throw failure;
            }
        }

        public override ValueTask WriteAsync(
            ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default) =>
            operation is "write" or "cancel"
                ? ValueTask.FromException(failure)
                : ValueTask.CompletedTask;

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (operation == "close")
                {
                    throw failure;
                }

                inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    private sealed class StatefulCopyInGuest
    {
        private const int MaxInteractiveStdinBytes = 12_500_000;
        private readonly Dictionary<string, Dictionary<string, byte[]>> _parts = new(StringComparer.Ordinal);

        public List<ProcessRequest> Requests { get; } = [];

        public List<string> Scripts { get; } = [];

        public List<string> TransportFailureMessages { get; } = [];

        public List<string> StagingDirectories { get; } = [];

        public List<string> CleanupDirectories { get; } = [];

        public Dictionary<string, bool> CleanupStagingPresent { get; } = new(StringComparer.Ordinal);

        public List<(string StagingDirectory, string PartPath, byte[] Bytes)> Uploads { get; } = [];

        public List<(string StagingDirectory, string PartPath, byte[] Bytes)> UploadAttempts { get; } = [];

        public Dictionary<string, byte[]> ExtractedFiles { get; } = new(StringComparer.Ordinal);

        public int MkdirCount { get; private set; }

        public int ExtractCount { get; private set; }

        public int CleanupCount { get; private set; }

        public int TransportFailureCount { get; private set; }

        public int? FailMkdirAttempt { get; set; }

        public int? FailMkdirExitCode { get; set; }

        public int? FailUploadOrdinal { get; set; }

        public int? FailUploadExitCode { get; set; }

        public bool UploadTimedOut { get; set; }

        public int? FailExtractExitCode { get; set; }

        public int? UploadExceptionOrdinal { get; set; }

        public Exception? UploadException { get; set; }

        public Exception? MkdirException { get; set; }

        public Exception? CleanupException { get; set; }

        public bool HasStagingDirectory(string staging) => _parts.ContainsKey(staging);

        public ProcessResult Handle(ProcessRequest request)
        {
            Requests.Add(request);
            ValidateRequest(request);
            if (request.StandardInput is { Length: > MaxInteractiveStdinBytes } input)
            {
                TransportFailureCount++;
                var message = $"Error: unavailable (14): Transport became inactive ({input.Length} bytes)\n";
                TransportFailureMessages.Add(message);
                return new ProcessResult(1, [], Encoding.UTF8.GetBytes(message));
            }

            var script = TartGuestScript.Script(request);
            Scripts.Add(script);
            return DispatchScript(script, request);
        }

        private static void ValidateRequest(ProcessRequest request)
        {
            if (request.AuditAction != "copy-in")
            {
                throw new InvalidOperationException($"unexpected copy-in audit action: {request.AuditAction}");
            }

            var interactive = IsInteractive(request.Arguments);
            var nonInteractive = IsNonInteractive(request.Arguments);
            if (!interactive && !nonInteractive)
            {
                throw new InvalidOperationException($"unexpected copy-in argv: {string.Join(' ', request.Arguments)}");
            }

            if (interactive != (request.StandardInput is not null))
            {
                throw new InvalidOperationException("copy-in interactive flag and standard input disagree");
            }
        }

        private static bool IsInteractive(IReadOnlyList<string> arguments) =>
            arguments.Count == 6
            && arguments[0] == "exec"
            && arguments[1] == "-i"
            && arguments[2] == Selected
            && arguments[3] == "zsh"
            && arguments[4] == "-lc";

        private static bool IsNonInteractive(IReadOnlyList<string> arguments) =>
            arguments.Count == 5
            && arguments[0] == "exec"
            && arguments[1] == Selected
            && arguments[2] == "zsh"
            && arguments[3] == "-lc";

        private ProcessResult DispatchScript(string script, ProcessRequest request)
        {
            if (script.StartsWith("umask 077; mkdir ", StringComparison.Ordinal))
            {
                return HandleMkdir(script);
            }

            if (script.StartsWith("umask 077; cat > ", StringComparison.Ordinal))
            {
                return HandleUpload(request, script);
            }

            if (script.StartsWith("rm -rf ", StringComparison.Ordinal))
            {
                return HandleCleanup(script);
            }

            if (script.StartsWith("set -o pipefail; trap ", StringComparison.Ordinal))
            {
                return HandleExtract(script);
            }

            throw new InvalidOperationException($"unexpected copy-in script: {script}");
        }

        private ProcessResult HandleMkdir(string script)
        {
            const string prefix = "umask 077; mkdir ";
            var staging = TartGuestScript.Unquote(script[prefix.Length..]);
            StagingDirectories.Add(staging);
            MkdirCount++;
            if (MkdirException is not null)
            {
                _parts[staging] = new Dictionary<string, byte[]>(StringComparer.Ordinal);
                throw MkdirException;
            }

            if (FailMkdirExitCode is int exitCode && (FailMkdirAttempt is null || FailMkdirAttempt == MkdirCount))
            {
                return new ProcessResult(exitCode, [], Encoding.UTF8.GetBytes("mkdir failed"));
            }

            _parts[staging] = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            return new ProcessResult(0, [], []);
        }

        private ProcessResult HandleUpload(ProcessRequest request, string script)
        {
            const string prefix = "umask 077; cat > ";
            var partPath = TartGuestScript.Unquote(script[prefix.Length..]);
            var slash = partPath.LastIndexOf('/');
            var staging = partPath[..slash];
            var partName = partPath[(slash + 1)..];
            if (!_parts.TryGetValue(staging, out Dictionary<string, byte[]>? parts))
            {
                return new ProcessResult(1, [], Encoding.UTF8.GetBytes("staging directory is missing"));
            }

            byte[] bytes = request.StandardInput!;
            UploadAttempts.Add((staging, partPath, bytes));
            if (UploadExceptionOrdinal == UploadAttempts.Count && UploadException is not null)
            {
                throw UploadException;
            }

            if (FailUploadOrdinal == UploadAttempts.Count)
            {
                return new ProcessResult(
                    FailUploadExitCode ?? 1,
                    [],
                    Encoding.UTF8.GetBytes("upload failed"),
                    TimedOut: UploadTimedOut);
            }

            if (parts.ContainsKey(partName))
            {
                throw new InvalidOperationException($"duplicate copy-in part: {partName}");
            }

            byte[] copy = bytes.ToArray();
            parts[partName] = copy;
            Uploads.Add((staging, partPath, copy));
            return new ProcessResult(0, [], []);
        }

        private ProcessResult HandleCleanup(string script)
        {
            const string prefix = "rm -rf ";
            var staging = TartGuestScript.Unquote(script[prefix.Length..]);
            bool existed = _parts.ContainsKey(staging);
            CleanupStagingPresent[staging] = existed;
            CleanupCount++;
            CleanupDirectories.Add(staging);
            if (CleanupException is not null)
            {
                throw CleanupException;
            }

            _parts.Remove(staging);
            return new ProcessResult(0, [], []);
        }

        private ProcessResult HandleExtract(string script)
        {
            const string prefix = "set -o pipefail; trap ";
            const string trapSuffix = " EXIT; test \"$(cat ";
            const string directorySuffix = "/part-* | wc -c)\" -eq ";
            const string sizeSuffix = " && mkdir -p ";
            const string guestSuffix = " && cat ";
            var trapEnd = script.IndexOf(trapSuffix, prefix.Length, StringComparison.Ordinal);
            var stagingStart = trapEnd + trapSuffix.Length;
            var directoryEnd = script.IndexOf(directorySuffix, stagingStart, StringComparison.Ordinal);
            var staging = script[stagingStart..directoryEnd];
            var sizeStart = directoryEnd + directorySuffix.Length;
            var sizeEnd = script.IndexOf(sizeSuffix, sizeStart, StringComparison.Ordinal);
            var expectedSize = int.Parse(script[sizeStart..sizeEnd], CultureInfo.InvariantCulture);
            var guestStart = sizeEnd + sizeSuffix.Length;
            var guestEnd = script.IndexOf(guestSuffix, guestStart, StringComparison.Ordinal);
            var quotedGuest = script[guestStart..guestEnd];
            var tailStart = guestEnd + guestSuffix.Length;
            var expectedTail = $"{staging}/part-* | base64 -d | tar -C {quotedGuest} -x -f -";
            if (!string.Equals(script[tailStart..], expectedTail, StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"unexpected copy-in extract script: {script}");
            }

            var trapCommand = TartGuestScript.Unquote(script[prefix.Length..trapEnd]);
            if (!string.Equals(trapCommand, $"rm -rf {staging}", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"unexpected copy-in trap: {trapCommand}");
            }

            ExtractCount++;
            if (FailExtractExitCode is int exitCode)
            {
                return new ProcessResult(exitCode, [], Encoding.UTF8.GetBytes("extract failed"));
            }

            if (!_parts.TryGetValue(staging, out Dictionary<string, byte[]>? parts))
            {
                return new ProcessResult(1, [], Encoding.UTF8.GetBytes("staging directory is missing"));
            }

            byte[] payload = parts.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .SelectMany(pair => pair.Value)
                .ToArray();
            if (payload.Length != expectedSize)
            {
                return new ProcessResult(1, [], Encoding.UTF8.GetBytes("size check failed"));
            }

            byte[] tar;
            try
            {
                tar = Convert.FromBase64String(Encoding.ASCII.GetString(payload));
            }
            catch (FormatException)
            {
                return new ProcessResult(1, [], Encoding.UTF8.GetBytes("invalid base64"));
            }

            using var stream = new MemoryStream(tar, writable: false);
            using var reader = new TarReader(stream);
            while (reader.GetNextEntry() is { } entry)
            {
                if (entry.EntryType != TarEntryType.RegularFile || entry.DataStream is null)
                {
                    continue;
                }

                using var data = new MemoryStream();
                entry.DataStream.CopyTo(data);
                ExtractedFiles[entry.Name] = data.ToArray();
            }

            _parts.Remove(staging);
            return new ProcessResult(0, [], []);
        }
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
