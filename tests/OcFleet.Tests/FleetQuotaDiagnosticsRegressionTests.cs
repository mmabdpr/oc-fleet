using System.Text.Json;
using OcFleet.Core;

namespace OcFleet.Tests;

/// <summary>
/// Regression coverage for preserving quota probe diagnostics across plans,
/// caches, and status reads, plus bounded transient-probe retries and status
/// key validation. State-based tests inspect serialized plans and cache files;
/// collaboration tests drive the command and query adapters through owned
/// ports; contract tests pin the process/JSON and file-cache adapters.
/// </summary>
public sealed class FleetQuotaDiagnosticsRegressionTests : IDisposable
{
    private const string TimeoutReport =
        """{"models":{"primary":{"status":"unknown","error":"claude_timeout","warnings":["slow window"]},"secondary":{"status":"ok"}}}""";

    private const string HealthyReport =
        """{"models":{"primary":{"status":"ok"},"secondary":{"status":"ok"}}}""";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"fleet-quota-diag-{Guid.NewGuid():N}");

    public FleetQuotaDiagnosticsRegressionTests() => Directory.CreateDirectory(_root);

    // Test kind: state-based unit regression test.
    [Fact]
    public void MockedUnknownTimeoutSurvivesResultCacheAndCachedRead()
    {
        SaveConfig();
        var runner = new RecordingProcessRunner()
            .Respond(new ProcessResult(0, TimeoutReport, string.Empty))
            .Respond(new ProcessResult(0, TimeoutReport, string.Empty));

        var plan = FleetQuota.Probe(_root, TestClocks.Real(), runner, TestFiles.FileSystem, refresh: true);

        Assert.True(plan.ProbeOk);
        Assert.Null(plan.ProbeError);
        Assert.Contains("claude_timeout", plan.Reason, StringComparison.Ordinal);
        Assert.Equal("secondary", Assert.Single(plan.Healthy).Family);

        using var result = JsonDocument.Parse(JsonSerializer.Serialize(plan, FleetJson.Options));
        var primary = FindChoice(result.RootElement.GetProperty("smart"), "primary");
        Assert.Equal("unknown", primary.GetProperty("status").GetString());
        Assert.Equal("claude_timeout", primary.GetProperty("error").GetString());
        Assert.Equal("slow window", Assert.Single(primary.GetProperty("warnings").EnumerateArray()).GetString());

        var cacheJson = File.ReadAllText(CachePath());
        Assert.Contains("claude_timeout", cacheJson, StringComparison.Ordinal);
        Assert.Contains("slow window", cacheJson, StringComparison.Ordinal);

        var cached = FleetQuota.Cached(_root, TestClocks.Real(), TestFiles.FileSystem);
        Assert.True(cached.Cached);
        using var cachedJson = JsonDocument.Parse(JsonSerializer.Serialize(cached, FleetJson.Options));
        var cachedPrimary = FindChoice(cachedJson.RootElement.GetProperty("smart"), "primary");
        Assert.Equal("claude_timeout", cachedPrimary.GetProperty("error").GetString());
        Assert.Equal("slow window", Assert.Single(cachedPrimary.GetProperty("warnings").EnumerateArray()).GetString());
    }

    // Test kind: collaboration regression test over the injected process port.
    [Fact]
    public void TransientTimeoutRetriesWithinTheSharedBudgetAndKeepsThePrimaryHealthy()
    {
        SaveConfig();
        var runner = new RecordingProcessRunner()
            .Respond(new ProcessResult(0, TimeoutReport, string.Empty))
            .Respond(new ProcessResult(0, HealthyReport, string.Empty));

        var plan = FleetQuota.Probe(
            _root,
            TestClocks.Fixed("2026-12-08T00:00:00Z"),
            runner,
            TestFiles.FileSystem,
            refresh: true);

        Assert.Equal(2, runner.RunCalls.Count);
        Assert.All(runner.RunCalls, call => Assert.Equal(45_000, call.TimeoutMilliseconds));
        Assert.True(plan.ProbeOk);
        Assert.Equal(["primary", "secondary"], plan.Healthy.Select(item => item.Family));
        Assert.Equal("primary", Assert.Single(FleetQuota.PickReviewers(plan, 1)).Family);
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(plan, FleetJson.Options));
        Assert.Equal(2, json.RootElement.GetProperty("probe_attempts").GetInt32());
        Assert.Null(plan.Reason);
    }

    // Test kind: state-based unit regression test.
    [Fact]
    public void ExhaustedTransientRetryPreservesTheExactErrorAndAttemptCount()
    {
        SaveConfig();
        var runner = new RecordingProcessRunner()
            .Respond(new ProcessResult(0, TimeoutReport, string.Empty))
            .Respond(new ProcessResult(0, TimeoutReport, string.Empty));

        var plan = FleetQuota.Probe(
            _root,
            TestClocks.Fixed("2026-12-08T00:00:00Z"),
            runner,
            TestFiles.FileSystem,
            refresh: true);

        Assert.Equal(2, runner.RunCalls.Count);
        var primary = Assert.Single(plan.Smart, item => item.Family == "primary");
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(plan, FleetJson.Options));
        Assert.Equal(2, json.RootElement.GetProperty("probe_attempts").GetInt32());
        Assert.Contains("claude_timeout", plan.Reason, StringComparison.Ordinal);
        var choice = FindChoice(json.RootElement.GetProperty("smart"), "primary");
        Assert.Equal("claude_timeout", choice.GetProperty("error").GetString());
        Assert.Equal("slow window", Assert.Single(choice.GetProperty("warnings").EnumerateArray()).GetString());
        Assert.Equal("unknown", primary.Status);
    }

    // Test kind: state-based unit regression test.
    [Fact]
    public void NonTransientModelFailureDoesNotRetryAndExposesItsExactCode()
    {
        SaveConfig();
        const string report =
            """{"models":{"primary":{"status":"unknown","error":"probe_auth_failed"},"secondary":{"status":"ok"}}}""";
        var runner = new RecordingProcessRunner(new ProcessResult(0, report, string.Empty));

        var plan = FleetQuota.Probe(_root, TestClocks.Real(), runner, TestFiles.FileSystem, refresh: true);

        Assert.Single(runner.RunCalls);
        Assert.Contains("probe_auth_failed", plan.Reason, StringComparison.Ordinal);
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(plan, FleetJson.Options));
        Assert.Equal(1, json.RootElement.GetProperty("probe_attempts").GetInt32());
        var primary = FindChoice(json.RootElement.GetProperty("smart"), "primary");
        Assert.Equal("probe_auth_failed", primary.GetProperty("error").GetString());
        Assert.False(primary.TryGetProperty("warnings", out var warnings) && warnings.GetArrayLength() > 0);

        var cached = FleetQuota.Cached(_root, TestClocks.Real(), TestFiles.FileSystem);
        Assert.True(cached.Cached);
        using var cachedJson = JsonDocument.Parse(JsonSerializer.Serialize(cached, FleetJson.Options));
        Assert.Equal(
            "probe_auth_failed",
            FindChoice(cachedJson.RootElement.GetProperty("smart"), "primary").GetProperty("error").GetString());
    }

    // Test kind: state-based unit regression test.
    [Fact]
    public void StatusKeyMisalignmentProducesAConfigDiagnosticInResultReasonAndCache()
    {
        SaveConfig();
        const string report =
            """{"models":{"alpha":{"status":"ok"},"beta":{"status":"ok"}}}""";
        var runner = new RecordingProcessRunner(new ProcessResult(0, report, string.Empty));

        var plan = FleetQuota.Probe(_root, TestClocks.Real(), runner, TestFiles.FileSystem, refresh: true);

        Assert.Contains("quota_status_keys.primary", plan.Reason, StringComparison.Ordinal);
        Assert.Contains("'primary'", plan.Reason, StringComparison.Ordinal);
        Assert.Contains("alpha", plan.Reason, StringComparison.Ordinal);
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(plan, FleetJson.Options));
        var errors = json.RootElement.GetProperty("config_errors");
        Assert.Contains(
            errors.EnumerateArray().Select(item => item.GetString()),
            item => item is not null && item.Contains("quota_status_keys.secondary", StringComparison.Ordinal));
        Assert.Contains("alpha", File.ReadAllText(CachePath()), StringComparison.Ordinal);

        var cached = FleetQuota.Cached(_root, TestClocks.Real(), TestFiles.FileSystem);
        Assert.Contains("quota_status_keys.primary", cached.Reason, StringComparison.Ordinal);
    }

    // Test kind: state-based unit regression test.
    [Fact]
    public void ExplicitNoModelsOutputReportsTheProbeOutputAsUnavailable()
    {
        SaveConfig();
        var runner = new RecordingProcessRunner(
            new ProcessResult(0, """{"models":{}}""", string.Empty));

        var plan = FleetQuota.Probe(_root, TestClocks.Real(), runner, TestFiles.FileSystem, refresh: true);

        Assert.False(plan.ProbeOk);
        Assert.Equal("quota probe output has no models", plan.ProbeError);
        Assert.Contains("quota probe output has no models", plan.Reason, StringComparison.Ordinal);
        Assert.Equal(2, plan.Smart.Count);
        Assert.All(plan.Smart, item => Assert.Equal("unknown", item.Status));
    }

    // Test kind: contract test for the process adapter's timeout translation.
    [Fact]
    public void TimedOutProbeProcessReportsATimeoutInsteadOfAnExitCode()
    {
        SaveConfig();
        var runner = new RecordingProcessRunner()
            .Respond(new ProcessResult(-1, string.Empty, "killed", TimedOut: true))
            .Respond(new ProcessResult(-1, string.Empty, "killed", TimedOut: true));

        var plan = FleetQuota.Probe(_root, TestClocks.Real(), runner, TestFiles.FileSystem, refresh: true);

        Assert.False(plan.ProbeOk);
        Assert.Equal("quota probe timed out", plan.ProbeError);
        Assert.Contains("quota probe timed out", plan.Reason, StringComparison.Ordinal);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static JsonElement FindChoice(JsonElement choices, string family) =>
        Assert.Single(
            choices.EnumerateArray(),
            item => item.GetProperty("family").GetString() == family);

    private FleetConfig SaveConfig()
    {
        var config = new FleetConfig
        {
            QuotaProbe = ["mock-quota"],
            ReviewModels = new ReviewModels
            {
                Primary = "primary-model",
                Secondary = "secondary-model",
                Fallback = "fallback-model",
            },
        };
        config.Save(_root, TestFiles.FileSystem);
        return config;
    }

    private string CachePath() => Path.Combine(_root, FleetRoot.FleetDir, "cache", "quota.json");
}
