using System.Text.Json;
using OcFleet.Core;

namespace OcFleet.Tests;

/// <summary>
/// Contract and collaboration coverage for the quota probe adapter, bounded
/// retry policy, and file cache ports. Process output is mocked through the
/// owned process port; only the adapter translates its JSON contract.
/// </summary>
public sealed class QuotaProbeAdapterContractTests : IDisposable
{
    private const string TimeoutReport =
        """{"models":{"primary":{"status":"unknown","error":"claude_timeout","warnings":["slow window"]},"secondary":{"status":"ok"}}}""";

    private const string HealthyReport =
        """{"models":{"primary":{"status":"ok"},"secondary":{"status":"ok"}}}""";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"fleet-quota-adapter-{Guid.NewGuid():N}");

    public QuotaProbeAdapterContractTests() => Directory.CreateDirectory(_root);

    // Test kind: contract test for the external probe JSON adapter.
    [Fact]
    public void NonObjectRootJsonIsReportedAsAnEmptyProbeOutput()
    {
        // Arrange
        var source = new QuotaProbeProcessSource(
            new RecordingProcessRunner(new ProcessResult(0, "[]", string.Empty)));

        // Act
        var result = source.Execute(_root, ["probe"], 1_000);

        // Assert
        Assert.NotNull(result.Report);
        Assert.Empty(result.Report!.Models);
        Assert.Empty(result.Report.Errors);
        Assert.Equal("quota probe output has no models", result.Error);
        Assert.False(result.TransientFailure);
    }

    // Test kind: contract test for the external probe JSON adapter.
    [Fact]
    public void NonObjectModelsAndMistypedStatusAndErrorBecomeNullSnapshots()
    {
        // Arrange
        const string report =
            """{"errors":"ignored","models":{"primary":5,"secondary":{"status":5,"error":7}}}""";
        var source = new QuotaProbeProcessSource(
            new RecordingProcessRunner(new ProcessResult(0, report, string.Empty)));

        // Act
        var result = source.Execute(_root, ["probe"], 1_000);

        // Assert
        Assert.NotNull(result.Report);
        Assert.Null(result.Error);
        Assert.False(result.TransientFailure);
        Assert.Empty(result.Report!.Errors);
        Assert.Equal(2, result.Report.Models.Count);
        var primary = result.Report.Models["primary"];
        Assert.Null(primary.Status);
        Assert.Null(primary.Error);
        Assert.Empty(primary.Warnings);
        var secondary = result.Report.Models["secondary"];
        Assert.Null(secondary.Status);
        Assert.Null(secondary.Error);
        Assert.Empty(secondary.Warnings);
    }

    // Test kind: contract test for the external probe JSON adapter.
    [Fact]
    public void NonStringWarningsAndErrorItemsAreIgnored()
    {
        // Arrange
        const string report =
            """{"errors":["note",7],"models":{"primary":{"status":"ok","warnings":["kept",7]}}}""";
        var source = new QuotaProbeProcessSource(
            new RecordingProcessRunner(new ProcessResult(0, report, string.Empty)));

        // Act
        var result = source.Execute(_root, ["probe"], 1_000);

        // Assert
        Assert.NotNull(result.Report);
        Assert.Equal(["note"], result.Report!.Errors);
        Assert.Equal(["kept"], result.Report.Models["primary"].Warnings);
        Assert.Equal("ok", result.Report.Models["primary"].Status);
        Assert.Null(result.Error);
        Assert.False(result.TransientFailure);
    }

    // Test kind: contract test for the external probe JSON adapter.
    [Fact]
    public void MissingOrNonArrayWarningFieldsBecomeEmptyLists()
    {
        // Arrange
        const string report = """{"models":{"primary":{},"secondary":{"warnings":"not-a-list"}}}""";
        var source = new QuotaProbeProcessSource(
            new RecordingProcessRunner(new ProcessResult(0, report, string.Empty)));

        // Act
        var result = source.Execute(_root, ["probe"], 1_000);

        // Assert
        Assert.NotNull(result.Report);
        Assert.Empty(result.Report!.Models["primary"].Warnings);
        Assert.Empty(result.Report.Models["secondary"].Warnings);
        Assert.Null(result.Error);
        Assert.False(result.TransientFailure);
    }

    // Test kind: contract test for the external probe JSON adapter.
    [Theory]
    [InlineData("""{"errors":["primary: checker_deadline_exceeded"],"models":{"primary":{"status":"ok"}}}""", true)]
    [InlineData("""{"errors":["ocx_timeout"],"models":{"primary":{"status":"ok"}}}""", true)]
    [InlineData("""{"errors":["primary: note"],"models":{"primary":{"status":"ok"}}}""", false)]
    [InlineData("""{"errors":["note"],"models":{"primary":{"status":"ok"}}}""", false)]
    public void TopLevelReportErrorsDetectTransientCodes(string report, bool expectedTransient)
    {
        // Arrange
        var source = new QuotaProbeProcessSource(
            new RecordingProcessRunner(new ProcessResult(0, report, string.Empty)));

        // Act
        var result = source.Execute(_root, ["probe"], 1_000);

        // Assert
        Assert.Equal(expectedTransient, result.TransientFailure);
        Assert.Null(result.Error);
    }

    // Test kind: contract test for the external probe JSON adapter.
    [Fact]
    public void WhitespaceModelErrorIsNotTreatedAsTransient()
    {
        // Arrange
        const string report = """{"models":{"primary":{"status":"ok","error":"   "}}}""";
        var source = new QuotaProbeProcessSource(
            new RecordingProcessRunner(new ProcessResult(0, report, string.Empty)));

        // Act
        var result = source.Execute(_root, ["probe"], 1_000);

        // Assert
        Assert.False(result.TransientFailure);
        Assert.Equal("   ", result.Report!.Models["primary"].Error);
        Assert.Null(result.Error);
    }

    // Test kind: state-based unit test for planner normalization.
    [Fact]
    public void PlannerNormalizesWhitespaceModelErrorAndSkipsExhaustedSecondary()
    {
        // Arrange
        SaveConfig();
        const string report =
            """{"models":{"primary":{"status":"ok","error":"   "},"secondary":{"status":"exhausted"}}}""";
        var runner = new RecordingProcessRunner(new ProcessResult(0, report, string.Empty));

        // Act
        var plan = FleetQuota.Probe(_root, TestClocks.Real(), runner, TestFiles.FileSystem, refresh: true);

        // Assert
        var primary = Assert.Single(plan.Smart);
        Assert.Equal("primary", primary.Family);
        Assert.Null(primary.Error);
        Assert.Empty(primary.Warnings);
        Assert.True(plan.ProbeOk);
        Assert.Null(plan.ProbeError);
        Assert.Null(plan.Reason);
    }

    // Test kind: collaboration test for the bounded retry policy.
    [Fact]
    public void FirstTimedOutAttemptWithoutReportRetriesAndUsesSecondReport()
    {
        // Arrange
        SaveConfig();
        var runner = new RecordingProcessRunner()
            .Respond(new ProcessResult(-1, string.Empty, "killed", TimedOut: true))
            .Respond(new ProcessResult(0, HealthyReport, string.Empty));

        // Act
        var plan = FleetQuota.Probe(
            _root,
            TestClocks.Fixed("2026-12-08T00:00:00Z"),
            runner,
            TestFiles.FileSystem,
            refresh: true);

        // Assert
        Assert.Equal(2, runner.RunCalls.Count);
        Assert.Equal(2, plan.ProbeAttempts);
        Assert.True(plan.ProbeOk);
        Assert.Null(plan.ProbeError);
        Assert.Equal(["primary", "secondary"], plan.Healthy.Select(item => item.Family));
    }

    // Test kind: collaboration test for preserving the first report when the
    // bounded retry produces no parsable report.
    [Fact]
    public void RetryWithoutReportKeepsFirstReportDiagnosticsAndRecordsBothAttempts()
    {
        // Arrange
        SaveConfig();
        var runner = new RecordingProcessRunner()
            .Respond(new ProcessResult(0, TimeoutReport, string.Empty))
            .Respond(new ProcessResult(-1, string.Empty, "killed", TimedOut: true));

        // Act
        var plan = FleetQuota.Probe(
            _root,
            TestClocks.Fixed("2026-12-08T00:00:00Z"),
            runner,
            TestFiles.FileSystem,
            refresh: true);

        // Assert
        Assert.Equal(2, runner.RunCalls.Count);
        Assert.Equal(2, plan.ProbeAttempts);
        Assert.Contains("claude_timeout", plan.Reason, StringComparison.Ordinal);
        Assert.Equal("claude_timeout", Assert.Single(plan.Smart, item => item.Family == "primary").Error);
        Assert.Null(plan.ProbeError);
    }

    // Test kind: collaboration test between the probe command, the injected
    // clock, and the process port; elapsed budget exhaustion forbids retrying.
    [Fact]
    public void ExhaustedSharedDeadlineSkipsTheRetry()
    {
        // Arrange
        SaveConfig();
        var clock = TestClocks.Fixed("2026-12-08T00:00:00Z");
        var runner = new AdvancingProcessRunner(
            clock,
            TimeSpan.FromSeconds(45),
            new ProcessResult(0, TimeoutReport, string.Empty));

        // Act
        var plan = FleetQuota.Probe(_root, clock, runner, TestFiles.FileSystem, refresh: true);

        // Assert
        Assert.Equal([45_000], runner.Timeouts);
        Assert.Equal(1, plan.ProbeAttempts);
        Assert.Contains("claude_timeout", plan.Reason, StringComparison.Ordinal);
        Assert.Equal("unknown", Assert.Single(plan.Smart, item => item.Family == "primary").Status);
    }

    // Test kind: collaboration test between the probe command, the injected
    // clock, and the process port; remaining shared budget caps retry timeout.
    [Fact]
    public void PartialElapsedBudgetCapsTheSingleRetryTimeout()
    {
        // Arrange
        SaveConfig();
        var clock = TestClocks.Fixed("2026-12-08T00:00:00Z");
        var runner = new AdvancingProcessRunner(
            clock,
            TimeSpan.FromSeconds(10),
            new ProcessResult(0, TimeoutReport, string.Empty),
            new ProcessResult(0, HealthyReport, string.Empty));

        // Act
        var plan = FleetQuota.Probe(_root, clock, runner, TestFiles.FileSystem, refresh: true);

        // Assert
        Assert.Equal([45_000, 35_000], runner.Timeouts);
        Assert.Equal(2, plan.ProbeAttempts);
        Assert.True(plan.ProbeOk);
        Assert.Equal(["primary", "secondary"], plan.Healthy.Select(item => item.Family));
    }

    // Test kind: contract test at the cache adapter's owned filesystem port.
    [Fact]
    public void CacheReadReturnsNullWhenTheFilesystemThrowsAnIOException()
    {
        // Arrange
        SaveConfig();
        var cachePath = Path.Combine(_root, FleetRoot.FleetDir, "cache", "quota.json");
        Directory.CreateDirectory(Path.GetDirectoryName(cachePath)!);
        File.WriteAllText(cachePath, "{}");
        var files = new RecordingFileSystem
        {
            BeforeReadAllText = _ => throw new IOException("simulated read failure"),
        };
        var cache = new QuotaPlanFileCache(files);

        // Act
        var plan = cache.Read(_root);

        // Assert
        Assert.Null(plan);
        Assert.Contains($"read:{cachePath}", files.Calls);
    }

    // Test kind: contract test proving the file cache round-trips diagnostics.
    [Fact]
    public void FileCacheRoundTripsModelDiagnosticsThroughReadAndWritePorts()
    {
        // Arrange
        var cache = new QuotaPlanFileCache(TestFiles.FileSystem);
        var plan = new QuotaPlan
        {
            GeneratedAt = "2026-12-08T00:00:00Z",
            ProbeOk = true,
            ProbeAttempts = 2,
            ConfigErrors = ["quota_status_keys.primary 'primary' is not emitted by the quota probe (emitted models: alpha)"],
            Smart =
            [
                new ReviewerChoice
                {
                    Family = "primary",
                    Model = "primary-model",
                    Status = "unknown",
                    Rank = 1,
                    Error = "claude_timeout",
                    Warnings = ["slow window"],
                },
            ],
        };
        cache.Write(_root, plan);

        // Act
        var read = cache.Read(_root);

        // Assert
        Assert.NotNull(read);
        Assert.Equal(2, read!.ProbeAttempts);
        Assert.Equal(plan.ConfigErrors, read.ConfigErrors);
        Assert.Equal("claude_timeout", Assert.Single(read.Smart).Error);
        Assert.Equal(["slow window"], Assert.Single(read.Smart).Warnings);
    }

    // Test kind: state-based unit test for engine query/cache visibility of
    // quota diagnostics.
    [Fact]
    public void CachedQuerySerializesProbeAttemptsAndConfigDiagnostics()
    {
        // Arrange
        SaveConfig();
        var runner = new RecordingProcessRunner(
            new ProcessResult(
                0,
                """{"models":{"alpha":{"status":"unknown","error":"probe_auth_failed","warnings":["kept warning"]}}}""",
                string.Empty));
        _ = FleetQuota.Probe(_root, TestClocks.Real(), runner, TestFiles.FileSystem, refresh: true);

        // Act
        var cached = FleetQuota.Cached(_root, TestClocks.Real(), TestFiles.FileSystem);

        // Assert
        Assert.True(cached.Cached);
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(cached, FleetJson.Options));
        Assert.Equal(1, json.RootElement.GetProperty("probe_attempts").GetInt32());
        Assert.Contains(
            json.RootElement.GetProperty("config_errors").EnumerateArray().Select(item => item.GetString()),
            item => item is not null && item.Contains("quota_status_keys.primary", StringComparison.Ordinal));
        var reason = json.RootElement.GetProperty("reason").GetString();
        Assert.NotNull(reason);
        Assert.Contains("quota_status_keys.primary", reason, StringComparison.Ordinal);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private void SaveConfig()
    {
        new FleetConfig
        {
            QuotaProbe = ["mock-probe"],
            ReviewModels = new ReviewModels
            {
                Primary = "primary-model",
                Secondary = "secondary-model",
                Fallback = "fallback-model",
            },
        }.Save(_root, TestFiles.FileSystem);
    }

    private sealed class AdvancingProcessRunner(
        TestClock clock,
        TimeSpan advance,
        params ProcessResult[] results) : IProcessRunner
    {
        private readonly Queue<ProcessResult> _results = new(results);

        public List<int> Timeouts { get; } = [];

        public string? Which(string command) => "/fake/" + command;

        public ProcessResult Run(
            string fileName,
            IEnumerable<string> arguments,
            string workingDirectory,
            int timeoutMilliseconds = 120_000,
            IReadOnlyDictionary<string, string?>? environment = null,
            int maxOutputChars = 2_000_000)
        {
            Timeouts.Add(timeoutMilliseconds);
            var result = _results.Count > 0
                ? _results.Dequeue()
                : new ProcessResult(0, HealthyReport, string.Empty);
            clock.Advance(advance);
            return result;
        }

        public ProcessResult RunShell(
            string command,
            string workingDirectory,
            int timeoutMilliseconds = 120_000,
            IReadOnlyDictionary<string, string?>? environment = null) =>
            throw new NotSupportedException("shell execution is not part of this test double");
    }
}
