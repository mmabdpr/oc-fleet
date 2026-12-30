using System.Text;
using System.Text.Json;

namespace OcFleet.VmRunner.Tests;

public sealed class VmPolicyAuditTests
{
    private const string SelectedId = "ui-test-base";
    private const string ValidPolicy =
        "{\"driver\":\"tart\",\"selected\":\"selected-clone\",\"selectedId\":\"ui-test-base\",\"allowed\":[\"selected-clone\",\"other-clone-a\",\"other-clone-b\"]}";

    // Test kind: state-based unit test.
    [Fact]
    public void PolicyParserAcceptsTartDriverWithReservedBase()
    {
        // Arrange
        const string json = "{\"driver\":\"tart\",\"selected\":\"selected-clone\",\"selectedId\":\"ui-test-base\",\"allowed\":[\"selected-clone\",\"clone-a\",\"clone-b\"]}";

        // Act
        PolicyResult result = VmPolicyParser.Parse(json);

        // Assert
        Assert.True(result.Ok);
        Assert.Equal("tart", result.Policy!.Driver);
        Assert.Equal("selected-clone", result.Policy.Selected);
        Assert.Equal("ui-test-base", result.Policy.SelectedId);
        Assert.Equal(["selected-clone", "clone-a", "clone-b"], result.Policy.Allowed);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void PolicyParserAcceptsUbuntuBaseSelectedId()
    {
        // Arrange
        const string json = "{\"driver\":\"tart\",\"selected\":\"selected-clone\",\"selectedId\":\"ui-test-base-ubuntu-26.04\",\"allowed\":[\"selected-clone\",\"clone-a\",\"clone-b\"]}";

        // Act
        PolicyResult result = VmPolicyParser.Parse(json);

        // Assert
        Assert.True(result.Ok);
        Assert.Equal("selected-clone", result.Policy!.Selected);
        Assert.Equal("ui-test-base-ubuntu-26.04", result.Policy.SelectedId);
        Assert.Equal(["selected-clone", "clone-a", "clone-b"], result.Policy.Allowed);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("{\"driver\":\"tart\",\"selected\":\"ui-test-base\",\"selectedId\":\"ui-test-base\",\"allowed\":[\"ui-test-base\",\"a\",\"b\"]}", "reserved")]
    [InlineData("{\"driver\":\"tart\",\"selected\":\"ui-test-base-ubuntu-26.04\",\"selectedId\":\"ui-test-base-ubuntu-26.04\",\"allowed\":[\"ui-test-base-ubuntu-26.04\",\"a\",\"b\"]}", "reserved")]
    [InlineData("{\"driver\":\"tart\",\"selected\":\"UI-TEST-BASE\",\"selectedId\":\"ui-test-base\",\"allowed\":[\"UI-TEST-BASE\",\"a\",\"b\"]}", "reserved")]
    [InlineData("{\"driver\":\"tart\",\"selected\":\"UI-TEST-BASE-UBUNTU-26.04\",\"selectedId\":\"ui-test-base-ubuntu-26.04\",\"allowed\":[\"UI-TEST-BASE-UBUNTU-26.04\",\"a\",\"b\"]}", "reserved")]
    [InlineData("{\"driver\":\"tart\",\"selected\":\"selected-clone\",\"selectedId\":\"ui-test-base\",\"allowed\":[\"selected-clone\",\"ui-test-base\",\"b\"]}", "reserved")]
    [InlineData("{\"driver\":\"tart\",\"selected\":\"selected-clone\",\"selectedId\":\"ui-test-base-ubuntu-26.04\",\"allowed\":[\"selected-clone\",\"ui-test-base-ubuntu-26.04\",\"b\"]}", "reserved")]
    [InlineData("{\"driver\":\"tart\",\"selected\":\"selected-clone\",\"selectedId\":\"ui-test-base\",\"allowed\":[\"selected-clone\",\"UI-TEST-BASE\",\"b\"]}", "reserved")]
    [InlineData("{\"driver\":\"tart\",\"selected\":\"selected-clone\",\"selectedId\":\"ui-test-base-ubuntu-26.04\",\"allowed\":[\"selected-clone\",\"UI-TEST-BASE-UBUNTU-26.04\",\"b\"]}", "reserved")]
    [InlineData("{\"driver\":\"tart\",\"selected\":\"selected-clone\",\"selectedId\":\"other-base\",\"allowed\":[\"selected-clone\",\"a\",\"b\"]}", "selectedId")]
    [InlineData("{\"driver\":\"tart\",\"selected\":\"selected-clone\",\"selectedId\":\"UI-TEST-BASE\",\"allowed\":[\"selected-clone\",\"a\",\"b\"]}", "selectedId")]
    [InlineData("{\"driver\":\"tart\",\"selected\":\"../escape\",\"selectedId\":\"ui-test-base\",\"allowed\":[\"../escape\",\"a\",\"b\"]}", "safe")]
    public void PolicyParserRejectsTartPolicyViolatingReservedBaseOrSafeCloneNames(string json, string message)
    {
        // Arrange
        // Act
        PolicyResult result = VmPolicyParser.Parse(json);

        // Assert
        Assert.False(result.Ok);
        Assert.Contains(message, result.Problem, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("{\"driver\":\"tart\",\"selected\":\"selected-clone\"}")]
    [InlineData("{\"driver\":\"tart\",\"selected\":\"selected-clone\",\"selectedId\":\"other-base\"}")]
    [InlineData("{\"driver\":\"tart\",\"selected\":\"selected-clone\",\"selectedId\":\"UI-TEST-BASE\"}")]
    public void PolicyParserSelectedIdErrorsNameReservedBaseChoices(string json)
    {
        // Arrange
        // Act
        PolicyResult result = VmPolicyParser.Parse(json);

        // Assert
        Assert.False(result.Ok);
        Assert.Contains("reserved base", result.Problem, StringComparison.Ordinal);
        Assert.Contains("selectedId", result.Problem, StringComparison.Ordinal);
        Assert.Contains("ui-test-base", result.Problem, StringComparison.Ordinal);
        Assert.Contains("ui-test-base-ubuntu-26.04", result.Problem, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void PolicyParserAcceptsExactThreeNameSelection()
    {
        // Arrange

        // Act
        PolicyResult result = VmPolicyParser.Parse(ValidPolicy);

        // Assert
        Assert.True(result.Ok);
        Assert.Equal("tart", result.Policy!.Driver);
        Assert.Equal("selected-clone", result.Policy.Selected);
        Assert.Equal(SelectedId, result.Policy.SelectedId);
        Assert.Equal(["selected-clone", "other-clone-a", "other-clone-b"], result.Policy.Allowed);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("not json", "not valid JSON")]
    [InlineData("[]", "must be a JSON object")]
    [InlineData("{}", "driver must be tart")]
    [InlineData("{\"driver\":1,\"selected\":\"selected-clone\",\"allowed\":[\"selected-clone\",\"a\",\"b\"]}", "driver must be tart")]
    [InlineData("{\"driver\":\"qemu\",\"selected\":\"selected-clone\",\"allowed\":[\"selected-clone\",\"a\",\"b\"]}", "driver must be tart")]
    [InlineData("{\"driver\":\"tart\"}", "selected clone")]
    [InlineData("{\"driver\":\"tart\",\"selected\":3}", "selected clone")]
    [InlineData("{\"driver\":\"tart\",\"selected\":\"  \"}", "selected clone")]
    [InlineData("{\"driver\":\"tart\",\"selected\":\"selected-clone\"}", "selectedId")]
    [InlineData("{\"driver\":\"tart\",\"selected\":\"selected-clone\",\"selectedId\":3}", "selectedId")]
    [InlineData("{\"driver\":\"tart\",\"selected\":\"selected-clone\",\"selectedId\":\"  \"}", "selectedId")]
    [InlineData("{\"driver\":\"tart\",\"selected\":\"selected-clone\",\"selectedId\":\"not-a-uuid\"}", "selectedId")]
    [InlineData("{\"driver\":\"tart\",\"selected\":\"selected-clone\",\"selectedId\":\"ui-test-base\"}", "exactly 3 clone names")]
    [InlineData("{\"driver\":\"tart\",\"selected\":\"selected-clone\",\"selectedId\":\"ui-test-base\",\"allowed\":[\"selected-clone\",\"a\"]}", "exactly 3 clone names")]
    [InlineData("{\"driver\":\"tart\",\"selected\":\"selected-clone\",\"selectedId\":\"ui-test-base\",\"allowed\":[\"selected-clone\",\"a\",\"b\",\"c\"]}", "exactly 3 clone names")]
    [InlineData("{\"driver\":\"tart\",\"selected\":\"selected-clone\",\"selectedId\":\"ui-test-base\",\"allowed\":[\"selected-clone\",1,\"b\"]}", "non-empty clone names")]
    [InlineData("{\"driver\":\"tart\",\"selected\":\"selected-clone\",\"selectedId\":\"ui-test-base\",\"allowed\":[\"selected-clone\",\"\",\"b\"]}", "non-empty clone names")]
    [InlineData("{\"driver\":\"tart\",\"selected\":\"selected-clone\",\"selectedId\":\"ui-test-base\",\"allowed\":[\"selected-clone\",\"bad name\",\"b\"]}", "safe clone names")]
    [InlineData("{\"driver\":\"tart\",\"selected\":\"selected-clone\",\"selectedId\":\"ui-test-base\",\"allowed\":[\"selected-clone\",\"a\",\"a\"]}", "repeats")]
    [InlineData("{\"driver\":\"tart\",\"selected\":\"outside\",\"selectedId\":\"ui-test-base\",\"allowed\":[\"selected-clone\",\"a\",\"b\"]}", "not in the three-name allowlist")]
    public void PolicyParserDeniesInvalidPolicy(string json, string message)
    {
        // Arrange
        // Act
        PolicyResult result = VmPolicyParser.Parse(json);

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
        PolicyResult result = store.Load(workspace.Root);

        // Assert
        Assert.True(result.Ok);
        Assert.Equal("selected-clone", result.Policy!.Selected);
    }

    // Test kind: contract test at the missing policy boundary.
    [Fact]
    public void FilePolicyStoreFailsClosedWhenPolicyIsMissing()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var store = new FileVmPolicyStore();

        // Act
        PolicyResult result = store.Load(workspace.Root);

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
        PolicyResult result = store.Load(workspace.Root);

        // Assert
        Assert.False(result.Ok);
        Assert.Contains("unreadable", result.Problem, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void PolicyGuardReturnsAllowedPolicy()
    {
        // Arrange
        var policy = new VmPolicy("tart", "selected-clone", "ui-test-base", ["selected-clone", "a", "b"]);
        var guard = new PolicyGuard(new FakePolicyStore(PolicyResult.Success(policy)));

        // Act
        VmPolicy result = guard.Require("/repo");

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
        PolicyDeniedException error = Assert.Throws<PolicyDeniedException>(() => guard.Require("/repo"));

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
    [Theory]
    [InlineData("Authorization: Bearer abc123", "Authorization: [REDACTED]", "abc123")]
    [InlineData("authorization=Basic dXNlcjpwYXNz", "authorization=[REDACTED]", "dXNlcjpwYXNz")]
    [InlineData("Proxy-Authorization: \"Bearer quoted-token\"", "Proxy-Authorization: [REDACTED]", "quoted-token")]
    [InlineData("Authorization: Bearer abc def", "Authorization: [REDACTED]", "abc def")]
    [InlineData("Authorization: Digest username=\"alice\", realm=\"internal\", nonce=\"abc def\"", "Authorization: [REDACTED]", "nonce")]
    [InlineData("Proxy-Authorization: Basic dXNlcjpwYXNz extra=1", "Proxy-Authorization: [REDACTED]", "extra=1")]
    [InlineData("Authorization: Bearer abc def\nnext line", "Authorization: [REDACTED]\nnext line", "abc def")]
    public void SecretRedactorRedactsAuthorizationHeaderValues(string input, string expected, string secret)
    {
        // Arrange

        // Act
        var result = SecretRedactor.Redact(input);

        // Assert
        Assert.Equal(expected, result);
        Assert.DoesNotContain(secret, result, StringComparison.Ordinal);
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
    public void JsonlAuditLogAppendsIntentRecord()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var path = workspace.PathFor(".fleet/vm-audit/run.jsonl");
        var log = new JsonlAuditLog(path);
        var record = new AuditRecord("2026-01-01T00:00:00.0000000Z", "run", "selected-clone", "intent", "exec", "npm test", null, null, null, null);

        // Act
        log.Append(record);

        // Assert
        var lines = File.ReadAllLines(path);
        Assert.Single(lines);
        using var first = JsonDocument.Parse(lines[0]);
        Assert.Equal("intent", first.RootElement.GetProperty("phase").GetString());
        Assert.False(first.RootElement.TryGetProperty("exitCode", out _));
    }

    // Test kind: contract test at the local audit file boundary.
    [Fact]
    public void JsonlAuditLogAppendsResultRecord()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var path = workspace.PathFor(".fleet/vm-audit/run.jsonl");
        var log = new JsonlAuditLog(path);
        var record = new AuditRecord("2026-01-01T00:00:00.0000000Z", "run", "selected-clone", "result", "exec", "npm test", 0, 12, "ok", null);

        // Act
        log.Append(record);

        // Assert
        var lines = File.ReadAllLines(path);
        Assert.Single(lines);
        using var result = JsonDocument.Parse(lines[0]);
        Assert.Equal("result", result.RootElement.GetProperty("phase").GetString());
        Assert.Equal(12, result.RootElement.GetProperty("durationMs").GetInt64());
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
        var record = new AuditRecord("2026-01-01T00:00:00.0000000Z", "run", "selected-clone", "intent", "exec", "x", null, null, null, null);

        // Act
        AuditFailedException error = Assert.Throws<AuditFailedException>(() => log.Append(record));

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
        var record = new AuditRecord("2026-01-01T00:00:00.0000000Z", "run", "selected-clone", "intent", "exec", "x", null, null, null, null);

        // Act
        AuditFailedException error = Assert.Throws<AuditFailedException>(() => log.Append(record));

        // Assert
        Assert.Contains("cannot append the local VM audit record", error.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test between auditing process port and owned ports.
    [Fact]
    public void AuditingProcessPortRecordsActualArgvBeforeDispatchAndResultAfterwards()
    {
        // Arrange
        var inner = new FakeProcessPort
        {
            RunHandler = _ => new ProcessResult(0, Encoding.UTF8.GetBytes("out"), Encoding.UTF8.GetBytes("err")),
        };
        var audit = new FakeAuditLog();
        var clock = new FakeClock();
        var port = new AuditingProcessPort(inner, audit, clock, "run-1", "selected-clone");
        var request = new ProcessRequest(
            "tart-ui",
            ["exec", "vm-id", "--current-user", "echo hi"],
            "/repo",
            AuditAction: "exec");

        // Act
        ProcessResult result = port.Run(request);

        // Assert
        Assert.Equal(0, result.ExitCode);
        Assert.Single(inner.Requests);
        Assert.Equal(2, audit.Records.Count);
        Assert.Equal("intent", audit.Records[0].Phase);
        Assert.Equal("result", audit.Records[1].Phase);
        Assert.Equal("run-1", audit.Records[0].RunId);
        Assert.Equal("selected-clone", audit.Records[0].Vm);
        Assert.Equal("tart-ui exec vm-id --current-user 'echo hi'", audit.Records[0].Command);
        Assert.Equal(0, audit.Records[1].ExitCode);
        Assert.Contains("out", audit.Records[1].Output, StringComparison.Ordinal);
        Assert.Contains("err", audit.Records[1].Output, StringComparison.Ordinal);
        Assert.Null(audit.Records[1].Failure);
    }

    // Test kind: collaboration test for audit failure before process dispatch.
    [Fact]
    public void AuditingProcessPortStopsDispatchWhenIntentAuditFails()
    {
        // Arrange
        var inner = new FakeProcessPort();
        var audit = new FakeAuditLog { AppendError = new AuditFailedException("disk full") };
        var port = new AuditingProcessPort(inner, audit, new FakeClock(), "run-1", "selected-clone");
        var request = new ProcessRequest("tart-ui", ["start", "vm-id"], "/repo", AuditAction: "start");

        // Act
        AuditFailedException error = Assert.Throws<AuditFailedException>(() => port.Run(request));

        // Assert
        Assert.Equal("disk full", error.Message);
        Assert.False(error.Dispatched);
        Assert.False(error.IntentRejected);
        Assert.Empty(inner.Requests);
    }

    // Test kind: collaboration test for copy-in intent audit failure classification.
    [Fact]
    public void AuditingProcessPortMarksCopyInIntentAuditFailureAsIntentRejected()
    {
        // Arrange
        var inner = new FakeProcessPort();
        var audit = new FakeAuditLog { AppendError = new AuditFailedException("disk full") };
        var port = new AuditingProcessPort(inner, audit, new FakeClock(), "run-1", "selected-clone");
        var request = new ProcessRequest(
            "tart-ui",
            ["exec", "vm-id", "bash -c true"],
            "/repo",
            AuditAction: "copy-in");

        // Act
        AuditFailedException error = Assert.Throws<AuditFailedException>(() => port.Run(request));

        // Assert
        Assert.Equal("disk full", error.Message);
        Assert.False(error.Dispatched);
        Assert.True(error.IntentRejected);
        Assert.Empty(inner.Requests);
    }

    // Test kind: collaboration test for redacting whole authorization header values in audit records.
    [Fact]
    public void AuditingProcessPortRedactsWholeAuthorizationHeaderInCommandAndOutput()
    {
        // Arrange
        var inner = new FakeProcessPort
        {
            RunHandler = _ => new ProcessResult(
                0,
                Encoding.UTF8.GetBytes("Authorization: Digest username=\"alice\", nonce=\"abc def\"\nnext line"),
                []),
        };
        var audit = new FakeAuditLog();
        var port = new AuditingProcessPort(inner, audit, new FakeClock(), "run-1", "selected-clone");
        var request = new ProcessRequest(
            "tart-ui",
            ["exec", "vm-id", "Authorization: Bearer abc def"],
            "/repo",
            AuditAction: "exec");

        // Act
        _ = port.Run(request);

        // Assert
        Assert.DoesNotContain("abc", audit.Records[0].Command, StringComparison.Ordinal);
        Assert.DoesNotContain("def", audit.Records[0].Command, StringComparison.Ordinal);
        Assert.Contains("Authorization: [REDACTED]", audit.Records[0].Command, StringComparison.Ordinal);
        Assert.Equal("Authorization: [REDACTED]\nnext line", audit.Records[1].Output);
        Assert.DoesNotContain("alice", audit.Records[1].Output, StringComparison.Ordinal);
        Assert.DoesNotContain("nonce", audit.Records[1].Output, StringComparison.Ordinal);
    }

    // Test kind: collaboration test for redacting whole authorization header values in failures.
    [Fact]
    public void AuditingProcessPortRedactsWholeAuthorizationHeaderInFailure()
    {
        // Arrange
        var inner = new FakeProcessPort
        {
            RunHandler = _ => throw new ProcessUnavailableException("Authorization: Bearer abc def\naccess denied"),
        };
        var audit = new FakeAuditLog();
        var port = new AuditingProcessPort(inner, audit, new FakeClock(), "run-1", "selected-clone");
        var request = new ProcessRequest(
            "tart-ui",
            ["exec", "vm-id", "Authorization: Bearer abc def"],
            "/repo",
            AuditAction: "exec");

        // Act
        ProcessUnavailableException error = Assert.Throws<ProcessUnavailableException>(() => port.Run(request));

        // Assert
        Assert.Equal("Authorization: Bearer abc def\naccess denied", error.Message);
        Assert.Equal("Authorization: [REDACTED]\naccess denied", audit.Records[1].Failure);
        Assert.DoesNotContain("abc", audit.Records[1].Command, StringComparison.Ordinal);
        Assert.DoesNotContain("def", audit.Records[1].Command, StringComparison.Ordinal);
    }

    // Test kind: collaboration test for result audit failure after dispatch.
    [Fact]
    public void AuditingProcessPortPropagatesResultAuditFailure()
    {
        // Arrange
        var inner = new FakeProcessPort();
        var audit = new FakeAuditLog { AppendError = new AuditFailedException("full"), FailAfter = 1 };
        var port = new AuditingProcessPort(inner, audit, new FakeClock(), "run-1", "selected-clone");
        var request = new ProcessRequest("tart-ui", ["start", "vm-id"], "/repo", AuditAction: "start");

        // Act
        AuditFailedException error = Assert.Throws<AuditFailedException>(() => port.Run(request));

        // Assert
        Assert.Equal("full", error.Message);
        Assert.True(error.Dispatched);
        Assert.False(error.IntentRejected);
        Assert.Single(inner.Requests);
        Assert.Single(audit.Records);
    }

    // Test kind: collaboration test for start result audit failure after dispatch.
    [Fact]
    public void AuditingProcessPortMarksStartResultAuditFailureAsDispatched()
    {
        // Arrange
        var inner = new FakeProcessPort();
        var audit = new FakeAuditLog { AppendError = new AuditFailedException("full"), FailAfter = 1 };
        var port = new AuditingProcessPort(inner, audit, new FakeClock(), "run-1", "selected-clone");
        var request = new ProcessRequest("service", ["start"], "/repo");

        // Act
        AuditFailedException error = Assert.Throws<AuditFailedException>(() => port.Start(request));

        // Assert
        Assert.Equal("full", error.Message);
        Assert.True(error.Dispatched);
        Assert.False(error.IntentRejected);
        Assert.Single(inner.Requests);
        Assert.Single(audit.Records);
    }

    // Test kind: collaboration test for failure result audit failure without dispatch.
    [Fact]
    public void AuditingProcessPortDoesNotMarkFailureResultAuditFailureAsDispatched()
    {
        // Arrange
        var inner = new FakeProcessPort
        {
            RunHandler = _ => throw new ProcessUnavailableException("cannot run"),
        };
        var audit = new FakeAuditLog { AppendError = new AuditFailedException("result full"), FailAfter = 1 };
        var port = new AuditingProcessPort(inner, audit, new FakeClock(), "run-1", "selected-clone");
        var request = new ProcessRequest("tart-ui", ["exec", "vm-id", "true"], "/repo", AuditAction: "exec");

        // Act
        AuditFailedException error = Assert.Throws<AuditFailedException>(() => port.Run(request));

        // Assert
        Assert.Equal("result full", error.Message);
        Assert.False(error.Dispatched);
        Assert.False(error.IntentRejected);
        Assert.Single(inner.Requests);
        Assert.Single(audit.Records);
    }

    // Test kind: state-based unit test for recovery audit fallback behavior.
    [Fact]
    public void RecoveryAuditLogDelegatesToPrimaryWhenItSucceeds()
    {
        // Arrange
        var primary = new FakeAuditLog();
        var recovery = new FakeAuditLog();
        var log = new RecoveryAuditLog(primary, recovery);
        var record = new AuditRecord("2026-01-01T00:00:00.0000000Z", "run", "selected-clone", "intent", "stop", "tart-ui stop id", null, null, null, null);

        // Act
        log.Append(record);

        // Assert
        Assert.Equal([record], primary.Records);
        Assert.Empty(recovery.Records);
    }

    // Test kind: state-based unit test for recovery audit fallback on primary failure.
    [Fact]
    public void RecoveryAuditLogWritesStopRecordsToRecoveryWhenPrimaryFails()
    {
        // Arrange
        var primary = new FakeAuditLog { AppendError = new AuditFailedException("primary down") };
        var recovery = new FakeAuditLog();
        var log = new RecoveryAuditLog(primary, recovery);
        var record = new AuditRecord("2026-01-01T00:00:00.0000000Z", "run", "selected-clone", "result", "stop", "tart-ui stop id", 0, null, null, null);

        // Act
        log.Append(record);

        // Assert
        Assert.Empty(primary.Records);
        Assert.Equal([record], recovery.Records);
    }

    // Test kind: state-based unit test for recovery audit fallback of the agent teardown action.
    [Fact]
    public void RecoveryAuditLogWritesAgentStopRecordsToRecoveryWhenPrimaryFails()
    {
        // Arrange
        var primary = new FakeAuditLog { AppendError = new AuditFailedException("primary down") };
        var recovery = new FakeAuditLog();
        var log = new RecoveryAuditLog(primary, recovery);
        var record = new AuditRecord("2026-01-01T00:00:00.0000000Z", "run", "selected-clone", "intent", "agent-stop", "sh -c stop", null, null, null, null);

        // Act
        log.Append(record);

        // Assert
        Assert.Equal([record], recovery.Records);
    }

    // Test kind: state-based unit test for recovery audit fallback of the delete teardown action.
    [Fact]
    public void RecoveryAuditLogWritesDeleteRecordsToRecoveryWhenPrimaryFails()
    {
        // Arrange
        var primary = new FakeAuditLog { AppendError = new AuditFailedException("primary down") };
        var recovery = new FakeAuditLog();
        var log = new RecoveryAuditLog(primary, recovery);
        var record = new AuditRecord("2026-01-01T00:00:00.0000000Z", "run", "selected-clone", "result", RecoveryActions.Delete, "tart-ui delete id", 0, null, null, null);

        // Act
        log.Append(record);

        // Assert
        Assert.Equal([record], recovery.Records);
    }

    // Test kind: state-based unit test for recovery audit fallback of the cleanup probe steps.
    [Fact]
    public void RecoveryAuditLogWritesRunCleanupProbeRecordsToRecoveryWhenPrimaryFails()
    {
        // Arrange
        var primary = new FakeAuditLog { AppendError = new AuditFailedException("primary down") };
        var recovery = new FakeAuditLog();
        var log = new RecoveryAuditLog(primary, recovery);
        var record = new AuditRecord("2026-01-01T00:00:00.0000000Z", "run", "selected-clone", "intent", "run-cleanup-probe", "tart-ui exec id", null, null, null, null);

        // Act
        log.Append(record);

        // Assert
        Assert.Equal([record], recovery.Records);
    }

    // Test kind: state-based unit test for recovery audit propagation on non-stop failure.
    [Fact]
    public void RecoveryAuditLogPropagatesPrimaryFailureForNonStopRecords()
    {
        // Arrange
        var primary = new FakeAuditLog { AppendError = new AuditFailedException("primary down") };
        var recovery = new FakeAuditLog();
        var log = new RecoveryAuditLog(primary, recovery);
        var record = new AuditRecord("2026-01-01T00:00:00.0000000Z", "run", "selected-clone", "result", "start", "tart-ui start id", 0, null, null, null);

        // Act
        AuditFailedException error = Assert.Throws<AuditFailedException>(() => log.Append(record));

        // Assert
        Assert.Equal("primary down", error.Message);
        Assert.Empty(recovery.Records);
    }

    // Test kind: state-based unit test for recovery audit failure propagation.
    [Fact]
    public void RecoveryAuditLogPropagatesRecoveryFailureForStopRecords()
    {
        // Arrange
        var primary = new FakeAuditLog { AppendError = new AuditFailedException("primary down") };
        var recovery = new FakeAuditLog { AppendError = new AuditFailedException("recovery down") };
        var log = new RecoveryAuditLog(primary, recovery);
        var record = new AuditRecord("2026-01-01T00:00:00.0000000Z", "run", "selected-clone", "intent", "stop", "tart-ui stop id", null, null, null, null);

        // Act
        AuditFailedException error = Assert.Throws<AuditFailedException>(() => log.Append(record));

        // Assert
        Assert.Equal("recovery down", error.Message);
    }

    // Test kind: collaboration test for nonzero process result auditing.
    [Fact]
    public void AuditingProcessPortAuditsNonzeroResultWithCombinedOutput()
    {
        // Arrange
        var inner = new FakeProcessPort
        {
            RunHandler = _ => new ProcessResult(2, Encoding.UTF8.GetBytes("out"), Encoding.UTF8.GetBytes("err")),
        };
        var audit = new FakeAuditLog();
        var port = new AuditingProcessPort(inner, audit, new FakeClock(), "run-1", "selected-clone");
        var request = new ProcessRequest("tart-ui", ["exec", "vm-id", "false"], "/repo", AuditAction: "exec");

        // Act
        _ = port.Run(request);

        // Assert
        AuditRecord result = audit.Records[1];
        Assert.Equal(2, result.ExitCode);
        Assert.Equal("exit 2", result.Failure);
        Assert.Equal("out" + Environment.NewLine + "err", result.Output);
    }

    // Test kind: collaboration test for timed-out process result auditing.
    [Fact]
    public void AuditingProcessPortAuditsTimeout()
    {
        // Arrange
        var inner = new FakeProcessPort
        {
            RunHandler = _ => new ProcessResult(124, [], [], TimedOut: true),
        };
        var audit = new FakeAuditLog();
        var port = new AuditingProcessPort(inner, audit, new FakeClock(), "run-1", "selected-clone");
        var request = new ProcessRequest("tart-ui", ["exec", "vm-id", "slow"], "/repo", AuditAction: "exec");

        // Act
        _ = port.Run(request);

        // Assert
        AuditRecord result = audit.Records[1];
        Assert.Equal(124, result.ExitCode);
        Assert.Equal("command timed out", result.Failure);
        Assert.Null(result.Output);
    }

    // Test kind: collaboration test for success result output variants.
    [Theory]
    [InlineData("out", "", "out")]
    [InlineData("", "err", "err")]
    [InlineData("", "", null)]
    [InlineData("token=secret", "", "token=[REDACTED]")]
    public void AuditingProcessPortAuditsActualOutputAndRedactsSecrets(
        string stdout,
        string stderr,
        string? expectedOutput)
    {
        // Arrange
        var inner = new FakeProcessPort
        {
            RunHandler = _ => new ProcessResult(0, Encoding.UTF8.GetBytes(stdout), Encoding.UTF8.GetBytes(stderr)),
        };
        var audit = new FakeAuditLog();
        var port = new AuditingProcessPort(inner, audit, new FakeClock(), "run-1", "selected-clone");
        var request = new ProcessRequest(
            "tart-ui",
            ["exec", "vm-id", "token=secret"],
            "/repo",
            AuditAction: "exec");

        // Act
        _ = port.Run(request);

        // Assert
        Assert.Equal(expectedOutput, audit.Records[1].Output);
        Assert.Null(audit.Records[1].Failure);
        Assert.Equal("tart-ui exec vm-id token=[REDACTED]", audit.Records[0].Command);
        Assert.Equal("tart-ui exec vm-id token=[REDACTED]", audit.Records[1].Command);
    }

    // Test kind: collaboration test for binary output sanitization.
    [Theory]
    [InlineData(new byte[] { 0xff, 0x00, 0xfe }, "[binary output: 3 bytes]")]
    [InlineData(new byte[] { 0x61, 0x00, 0x62 }, "[binary output: 3 bytes]")]
    public void AuditingProcessPortSanitizesBinaryOutput(byte[] bytes, string expected)
    {
        // Arrange
        var inner = new FakeProcessPort
        {
            RunHandler = _ => new ProcessResult(0, bytes, []),
        };
        var audit = new FakeAuditLog();
        var port = new AuditingProcessPort(inner, audit, new FakeClock(), "run-1", "selected-clone");
        var request = new ProcessRequest("tart-ui", ["exec", "vm-id", "tar"], "/repo", AuditAction: "exec");

        // Act
        _ = port.Run(request);

        // Assert
        Assert.Equal(expected, audit.Records[1].Output);
    }

    // Test kind: collaboration test for redacted and rethrown process failures.
    [Fact]
    public void AuditingProcessPortAuditsFailureAndRethrows()
    {
        // Arrange
        var inner = new FakeProcessPort
        {
            RunHandler = _ => throw new ProcessUnavailableException("password=secret unavailable"),
        };
        var audit = new FakeAuditLog();
        var port = new AuditingProcessPort(inner, audit, new FakeClock(), "run-1", "selected-clone");
        var request = new ProcessRequest(
            "tart-ui",
            ["exec", "vm-id", "password=secret"],
            "/repo",
            AuditAction: "exec");

        // Act
        ProcessUnavailableException error = Assert.Throws<ProcessUnavailableException>(() => port.Run(request));

        // Assert
        Assert.Equal("password=secret unavailable", error.Message);
        Assert.Equal(2, audit.Records.Count);
        Assert.Null(audit.Records[1].ExitCode);
        Assert.Null(audit.Records[1].Output);
        Assert.Equal("password=[REDACTED] unavailable", audit.Records[1].Failure);
        Assert.Equal("tart-ui exec vm-id password=[REDACTED]", audit.Records[0].Command);
    }

    // Test kind: collaboration test for start auditing.
    [Fact]
    public void AuditingProcessPortAuditsStartResult()
    {
        // Arrange
        var inner = new FakeProcessPort();
        var audit = new FakeAuditLog();
        var port = new AuditingProcessPort(inner, audit, new FakeClock(), "run-1", "selected-clone");
        var request = new ProcessRequest("service", ["start"], "/repo");

        // Act
        IProcessHandle handle = port.Start(request);

        // Assert
        Assert.Equal(4242, handle.Id);
        Assert.Equal(2, audit.Records.Count);
        Assert.Equal("start", audit.Records[0].Action);
        Assert.Null(audit.Records[1].ExitCode);
        Assert.Null(audit.Records[1].Failure);
    }

    // Test kind: collaboration test for start failure auditing.
    [Fact]
    public void AuditingProcessPortAuditsStartFailureAndRethrows()
    {
        // Arrange
        var inner = new FakeProcessPort
        {
            StartHandler = _ => throw new ProcessUnavailableException("cannot start"),
        };
        var audit = new FakeAuditLog();
        var port = new AuditingProcessPort(inner, audit, new FakeClock(), "run-1", "selected-clone");
        var request = new ProcessRequest("service", [], "/repo");

        // Act
        ProcessUnavailableException error = Assert.Throws<ProcessUnavailableException>(() => port.Start(request));

        // Assert
        Assert.Equal("cannot start", error.Message);
        Assert.Equal("service", audit.Records[0].Action);
        Assert.Equal("cannot start", audit.Records[1].Failure);
    }

    // Test kind: collaboration test between the auditing process adapter and its audit port. One archive request per case uses the current argv forms.
    [Theory]
    [InlineData("copy-in", 1, "archive failed", "archive failed", "exit 1")]
    [InlineData("copy-out", 0, "", null, null)]
    public void AuditingProcessPortNeverLogsArchivePayloads(
        string action,
        int exitCode,
        string stderr,
        string? expectedOutput,
        string? expectedFailure)
    {
        // Arrange
        const string payload = "ARCHIVE-PAYLOAD-MUST-NOT-BE-LOGGED";
        var audit = new FakeAuditLog();
        var inner = new FakeProcessPort
        {
            RunHandler = _ => new ProcessResult(exitCode, Encoding.UTF8.GetBytes(payload), Encoding.UTF8.GetBytes(stderr)),
        };
        var port = new AuditingProcessPort(inner, audit, new FakeClock(), "run-1", "selected-clone");
        string[] arguments = action == "copy-in"
            ? ["exec", "-i", "selected-clone", "zsh", "-lc", "bash -c 'set -o pipefail; base64 -d | tar -x -f -' oc-fleet-copy"]
            : ["exec", "selected-clone", "zsh", "-lc", "bash -c 'set -o pipefail; tar -c -f - . | base64' oc-fleet-copy"];
        var request = new ProcessRequest("tart-ui", arguments, "/repo", AuditAction: action);

        // Act
        _ = port.Run(request);

        // Assert
        Assert.Equal(2, audit.Records.Count);
        Assert.Equal(["intent", "result"], audit.Records.Select(record => record.Phase));
        Assert.All(audit.Records, record => Assert.Equal(action, record.Action));
        Assert.DoesNotContain(audit.Records, record => (record.Output ?? string.Empty).Contains(payload, StringComparison.Ordinal));
        Assert.DoesNotContain(audit.Records, record => record.Command.Contains(payload, StringComparison.Ordinal));
        Assert.Equal(expectedOutput, audit.Records[1].Output);
        Assert.Equal(exitCode, audit.Records[1].ExitCode);
        Assert.Equal(expectedFailure, audit.Records[1].Failure);
    }

    // Test kind: state-based unit test for policy result helpers.
    [Fact]
    public void PolicyResultSuccessExposesPolicy()
    {
        // Arrange
        var policy = new VmPolicy("tart", "selected-clone", "ui-test-base", ["selected-clone", "a", "b"]);

        // Act
        var success = PolicyResult.Success(policy);

        // Assert
        Assert.True(success.Ok);
        Assert.Same(policy, success.Policy);
        Assert.Null(success.Problem);
    }

    // Test kind: state-based unit test for policy result helpers.
    [Fact]
    public void PolicyResultDeniedExposesProblem()
    {
        // Arrange
        // Act
        var denied = PolicyResult.Denied("nope");

        // Assert
        Assert.False(denied.Ok);
        Assert.Null(denied.Policy);
        Assert.Equal("nope", denied.Problem);
    }
}
