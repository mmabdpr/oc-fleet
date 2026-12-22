using System.Text;
using System.Text.Json;

namespace OcFleet.VmRunner.Tests;

public sealed class VmPolicyAuditTests
{
    private const string ValidPolicy =
        "{\"driver\":\"parallels\",\"selected\":\"selected-vm\",\"allowed\":[\"selected-vm\",\"other-vm-a\",\"other-vm-b\"]}";

    // Test kind: state-based unit test.
    [Fact]
    public void PolicyParserAcceptsExactThreeNameSelection()
    {
        // Arrange
        var parser = new VmPolicyParser();

        // Act
        var result = VmPolicyParser.Parse(ValidPolicy);

        // Assert
        Assert.True(result.Ok);
        Assert.Equal("parallels", result.Policy!.Driver);
        Assert.Equal("selected-vm", result.Policy.Selected);
        Assert.Equal(["selected-vm", "other-vm-a", "other-vm-b"], result.Policy.Allowed);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("not json", "not valid JSON")]
    [InlineData("[]", "must be a JSON object")]
    [InlineData("{}", "driver must be parallels")]
    [InlineData("{\"driver\":1,\"selected\":\"selected-vm\",\"allowed\":[\"selected-vm\",\"a\",\"b\"]}", "driver must be parallels")]
    [InlineData("{\"driver\":\"qemu\",\"selected\":\"selected-vm\",\"allowed\":[\"selected-vm\",\"a\",\"b\"]}", "driver must be parallels")]
    [InlineData("{\"driver\":\"parallels\"}", "selected VM")]
    [InlineData("{\"driver\":\"parallels\",\"selected\":3}", "selected VM")]
    [InlineData("{\"driver\":\"parallels\",\"selected\":\"  \"}", "selected VM")]
    [InlineData("{\"driver\":\"parallels\",\"selected\":\"selected-vm\"}", "exactly 3 VM names")]
    [InlineData("{\"driver\":\"parallels\",\"selected\":\"selected-vm\",\"allowed\":[\"selected-vm\",\"a\"]}", "exactly 3 VM names")]
    [InlineData("{\"driver\":\"parallels\",\"selected\":\"selected-vm\",\"allowed\":[\"selected-vm\",\"a\",\"b\",\"c\"]}", "exactly 3 VM names")]
    [InlineData("{\"driver\":\"parallels\",\"selected\":\"selected-vm\",\"allowed\":[\"selected-vm\",1,\"b\"]}", "non-empty names")]
    [InlineData("{\"driver\":\"parallels\",\"selected\":\"selected-vm\",\"allowed\":[\"selected-vm\",\"\",\"b\"]}", "non-empty names")]
    [InlineData("{\"driver\":\"parallels\",\"selected\":\"selected-vm\",\"allowed\":[\"selected-vm\",\"a\",\"a\"]}", "repeats")]
    [InlineData("{\"driver\":\"parallels\",\"selected\":\"outside\",\"allowed\":[\"selected-vm\",\"a\",\"b\"]}", "not in the three-name allowlist")]
    public void PolicyParserDeniesInvalidPolicy(string json, string message)
    {
        // Arrange
        // Act
        var result = VmPolicyParser.Parse(json);

        // Assert
        Assert.False(result.Ok);
        Assert.Null(result.Policy);
        Assert.Contains(message, result.Problem, StringComparison.Ordinal);
    }

    // Test kind: collaboration test with real temporary policy files.
    [Fact]
    public void FilePolicyStoreReadsLocalPolicy()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        Directory.CreateDirectory(workspace.PathFor(".fleet"));
        File.WriteAllText(workspace.PathFor(".fleet/vm-targets.json"), ValidPolicy);
        var store = new FileVmPolicyStore();

        // Act
        var result = store.Load(workspace.Root);

        // Assert
        Assert.True(result.Ok);
        Assert.Equal("selected-vm", result.Policy!.Selected);
    }

    // Test kind: contract test at the missing policy boundary.
    [Fact]
    public void FilePolicyStoreFailsClosedWhenPolicyIsMissing()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var store = new FileVmPolicyStore();

        // Act
        var result = store.Load(workspace.Root);

        // Assert
        Assert.False(result.Ok);
        Assert.Contains("missing or unreadable", result.Problem, StringComparison.Ordinal);
    }

    // Test kind: contract test at the unreadable policy boundary.
    [Fact]
    public void FilePolicyStoreFailsClosedWhenPolicyIsUnreadable()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        Directory.CreateDirectory(workspace.PathFor(".fleet/vm-targets.json"));
        var store = new FileVmPolicyStore();

        // Act
        var result = store.Load(workspace.Root);

        // Assert
        Assert.False(result.Ok);
        Assert.Contains("unreadable", result.Problem, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void PolicyGuardReturnsAllowedPolicy()
    {
        // Arrange
        var policy = new VmPolicy("parallels", "selected-vm", ["selected-vm", "a", "b"]);
        var guard = new PolicyGuard(new FakePolicyStore(PolicyResult.Success(policy)));

        // Act
        var result = guard.Require("/repo");

        // Assert
        Assert.Same(policy, result);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData(null, "VM policy denied")]
    [InlineData("denied because missing", "denied because missing")]
    public void PolicyGuardFailsClosed(string? problem, string expected)
    {
        // Arrange
        var guard = new PolicyGuard(new FakePolicyStore(new PolicyResult(null, problem)));

        // Act
        var error = Assert.Throws<PolicyDeniedException>(() => guard.Require("/repo"));

        // Assert
        Assert.Equal(expected, error.Message);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void SecretRedactorMasksCredentialsAndTokens()
    {
        // Arrange
        const string input = "password=secret token: abc Bearer xyz https://user:pass@example.test/api";

        // Act
        var result = SecretRedactor.Redact(input);

        // Assert
        Assert.DoesNotContain("secret", result, StringComparison.Ordinal);
        Assert.DoesNotContain("abc", result, StringComparison.Ordinal);
        Assert.DoesNotContain("xyz", result, StringComparison.Ordinal);
        Assert.DoesNotContain("user:pass", result, StringComparison.Ordinal);
        Assert.Contains("password=[REDACTED]", result, StringComparison.Ordinal);
        Assert.Contains("token: [REDACTED]", result, StringComparison.Ordinal);
        Assert.Contains("Bearer [REDACTED]", result, StringComparison.Ordinal);
        Assert.Contains("https://[REDACTED]@example.test", result, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void SecretRedactorLeavesOrdinaryTextAlone()
    {
        // Arrange
        const string input = "npm run test:visual -- --review-note approved";

        // Act
        var result = SecretRedactor.Redact(input);

        // Assert
        Assert.Equal(input, result);
    }

    // Test kind: contract test at the local audit file boundary.
    [Fact]
    public void JsonlAuditLogAppendsCompleteRecords()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var path = workspace.PathFor(".fleet/vm-audit/run.jsonl");
        var log = new JsonlAuditLog(path);
        var record = new AuditRecord("2026-01-01T00:00:00.0000000Z", "run", "selected-vm", "intent", "exec", "npm test", null, null, null, null);

        // Act
        log.Append(record);
        log.Append(record with { Phase = "result", ExitCode = 0, DurationMs = 12, Output = "ok" });

        // Assert
        var lines = File.ReadAllLines(path);
        Assert.Equal(2, lines.Length);
        using var first = JsonDocument.Parse(lines[0]);
        Assert.Equal("intent", first.RootElement.GetProperty("phase").GetString());
        Assert.False(first.RootElement.TryGetProperty("exitCode", out _));
        using var second = JsonDocument.Parse(lines[1]);
        Assert.Equal("result", second.RootElement.GetProperty("phase").GetString());
        Assert.Equal(12, second.RootElement.GetProperty("durationMs").GetInt64());
    }

    // Test kind: state-based unit test for audit failure mapping.
    [Fact]
    public void JsonlAuditLogMapsIoFailureToAuditFailed()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var blocker = workspace.PathFor("blocker");
        File.WriteAllText(blocker, "x");
        var log = new JsonlAuditLog(Path.Combine(blocker, "audit.jsonl"));
        var record = new AuditRecord("2026-01-01T00:00:00.0000000Z", "run", "selected-vm", "intent", "exec", "x", null, null, null, null);

        // Act
        var error = Assert.Throws<AuditFailedException>(() => log.Append(record));

        // Assert
        Assert.Contains("cannot append the local VM audit record", error.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test for audit failure mapping.
    [Fact]
    public void JsonlAuditLogMapsUnauthorizedFailureToAuditFailed()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var directoryPath = workspace.PathFor("audit-dir");
        Directory.CreateDirectory(directoryPath);
        var log = new JsonlAuditLog(directoryPath);
        var record = new AuditRecord("2026-01-01T00:00:00.0000000Z", "run", "selected-vm", "intent", "exec", "x", null, null, null, null);

        // Act
        var error = Assert.Throws<AuditFailedException>(() => log.Append(record));

        // Assert
        Assert.Contains("cannot append the local VM audit record", error.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test between auditing driver and owned ports.
    [Fact]
    public void AuditingDriverRecordsIntentBeforeDispatchAndResultAfterwards()
    {
        // Arrange
        var inner = new FakeVmDriver();
        var audit = new FakeAuditLog();
        var clock = new FakeClock();
        var driver = new AuditingVmDriver(inner, audit, clock, "run-1", "selected-vm");

        // Act
        driver.Start();

        // Assert
        Assert.Equal(["start"], inner.Operations);
        Assert.Equal(2, audit.Records.Count);
        Assert.Equal("intent", audit.Records[0].Phase);
        Assert.Equal("result", audit.Records[1].Phase);
        Assert.Equal("run-1", audit.Records[0].RunId);
        Assert.Equal("selected-vm", audit.Records[0].Vm);
        Assert.Equal("prlctl start selected-vm", audit.Records[0].Command);
    }

    // Test kind: collaboration test for audit failure before dispatch.
    [Fact]
    public void AuditingDriverStopsDispatchWhenIntentAuditFails()
    {
        // Arrange
        var inner = new FakeVmDriver();
        var audit = new FakeAuditLog { AppendError = new AuditFailedException("disk full") };
        var driver = new AuditingVmDriver(inner, audit, new FakeClock(), "run-1", "selected-vm");

        // Act
        var error = Assert.Throws<AuditFailedException>(() => driver.Start());

        // Assert
        Assert.Equal("disk full", error.Message);
        Assert.Empty(inner.Operations);
    }

    // Test kind: collaboration test for auditing all control operations.
    [Fact]
    public void AuditingDriverAuditsCheckIsolationStopCopyAndPathProbe()
    {
        // Arrange
        var inner = new FakeVmDriver { PathExistsHandler = () => true };
        var audit = new FakeAuditLog();
        var driver = new AuditingVmDriver(inner, audit, new FakeClock(), "run-1", "selected-vm");

        // Act
        driver.Check();
        driver.VerifyIsolation();
        driver.Stop();
        driver.CopyIn("/host", "/guest", [".git"]);
        driver.CopyOut("/guest", "/host");
        var exists = driver.PathExists("/guest/file");

        // Assert
        Assert.True(exists);
        Assert.Equal(12, audit.Records.Count);
        Assert.Contains(audit.Records, record => record.Action == "check");
        Assert.Contains(audit.Records, record => record.Action == "isolation");
        Assert.Contains(audit.Records, record => record.Action == "stop");
        Assert.Contains(audit.Records, record => record.Action == "copy-in");
        Assert.Contains(audit.Records, record => record.Action == "copy-out");
        var pathResult = audit.Records.Last();
        Assert.Equal("path-exists", pathResult.Action);
        Assert.Equal(0, pathResult.ExitCode);
    }

    // Test kind: collaboration test for execute auditing output and failures.
    [Fact]
    public void AuditingDriverAuditsExecuteOutputExitAndTimeout()
    {
        // Arrange
        var inner = new FakeVmDriver
        {
            ExecuteHandler = command => command.Arguments[0] switch
            {
                "ok" => new ProcessResult(0, Encoding.UTF8.GetBytes("out"), Encoding.UTF8.GetBytes("err")),
                "fail" => new ProcessResult(2, Encoding.UTF8.GetBytes("out"), []),
                "timeout" => new ProcessResult(124, [], [], TimedOut: true),
                "silent" => new ProcessResult(0, [], []),
                "stderr" => new ProcessResult(0, [], Encoding.UTF8.GetBytes("err")),
                _ => new ProcessResult(0, [], []),
            },
        };
        var audit = new FakeAuditLog();
        var driver = new AuditingVmDriver(inner, audit, new FakeClock(), "run-1", "selected-vm");

        // Act
        _ = driver.Execute(new ExecCommand(["ok"], "/repo"));
        _ = driver.Execute(new ExecCommand(["fail"], "/repo"));
        _ = driver.Execute(new ExecCommand(["timeout"], "/repo"));
        _ = driver.Execute(new ExecCommand(["silent"], "/repo"));
        _ = driver.Execute(new ExecCommand(["stderr"], "/repo"));

        // Assert
        Assert.Equal(10, audit.Records.Count);
        var results = audit.Records.Where(record => record.Phase == "result").ToArray();
        Assert.Contains("out", results[0].Output, StringComparison.Ordinal);
        Assert.Contains("err", results[0].Output, StringComparison.Ordinal);
        Assert.Equal("exit 2", results[1].Failure);
        Assert.Equal("command timed out", results[2].Failure);
        Assert.Equal(string.Empty, results[3].Output);
        Assert.Equal("err", results[4].Output);
    }

    // Test kind: collaboration test for redacted and rethrown driver failures.
    [Fact]
    public void AuditingDriverAuditsFailureAndRethrows()
    {
        // Arrange
        var inner = new FakeVmDriver { CheckError = new DriverUnavailableException("password=secret failed") };
        var audit = new FakeAuditLog();
        var driver = new AuditingVmDriver(inner, audit, new FakeClock(), "run-1", "selected-vm");

        // Act
        var error = Assert.Throws<DriverUnavailableException>(() => driver.Check());

        // Assert
        Assert.Equal("password=secret failed", error.Message);
        Assert.Equal(2, audit.Records.Count);
        Assert.Equal("result", audit.Records[1].Phase);
        Assert.Equal("password=[REDACTED] failed", audit.Records[1].Failure);
    }

    // Test kind: collaboration test for result audit failure after dispatch.
    [Fact]
    public void AuditingDriverPropagatesResultAuditFailure()
    {
        // Arrange
        var inner = new FakeVmDriver();
        var audit = new FakeAuditLog { AppendError = new AuditFailedException("full"), FailAfter = 1 };
        var driver = new AuditingVmDriver(inner, audit, new FakeClock(), "run-1", "selected-vm");

        // Act
        var error = Assert.Throws<AuditFailedException>(() => driver.Start());

        // Assert
        Assert.Equal("full", error.Message);
        Assert.Equal(["start"], inner.Operations);
        Assert.Single(audit.Records);
    }

    // Test kind: state-based unit test for policy result helpers.
    [Fact]
    public void PolicyResultExposesSuccessAndDenial()
    {
        // Arrange
        var policy = new VmPolicy("parallels", "selected-vm", ["selected-vm", "a", "b"]);

        // Act
        var success = PolicyResult.Success(policy);
        var denied = PolicyResult.Denied("nope");

        // Assert
        Assert.True(success.Ok);
        Assert.Same(policy, success.Policy);
        Assert.Null(success.Problem);
        Assert.False(denied.Ok);
        Assert.Null(denied.Policy);
        Assert.Equal("nope", denied.Problem);
    }
}
