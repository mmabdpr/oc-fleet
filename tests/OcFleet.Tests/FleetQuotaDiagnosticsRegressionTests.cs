using System.Diagnostics;
using System.Text;
using System.Text.Json;
using OcFleet.Core;
using OcFleet.Engine;

namespace OcFleet.Tests;

/// <summary>
/// Regression coverage for preserving quota probe diagnostics across plans,
/// caches, and status reads, plus bounded transient-probe retries and status
/// key validation. Collaboration tests drive the probe command and cached
/// query directly through owned ports; external probe JSON and file-cache
/// contracts live in <see cref="QuotaProbeAdapterContractTests"/>.
/// </summary>
public sealed class FleetQuotaDiagnosticsRegressionTests
{
    // Test kind: collaboration test between the probe command and its owned
    // probe, cache, clock, and diagnostics ports.
    [Fact]
    public void ProbePreservesUnknownTimeoutModelErrorAndWarningsInResultCacheAndDiagnostics()
    {
        // Arrange
        var clock = TestClocks.Fixed("2026-12-08T00:00:00Z");
        var configs = new FakeQuotaConfigReader(QuotaProbeTestData.ConfiguredConfig());
        var probe = new FakeQuotaProbeSource(
            QuotaProbeTestData.TransientTimeoutExecution(),
            QuotaProbeTestData.TransientTimeoutExecution());
        var cacheReader = new FakeQuotaPlanCacheReader(null);
        var cacheWriter = new FakeQuotaPlanCacheWriter();
        var diagnostics = new FakeQuotaDiagnosticsLog();
        var command = new FleetQuotaProbeCommand(
            clock,
            new TestMonotonicClock(),
            configs,
            probe,
            cacheReader,
            cacheWriter,
            diagnostics);

        // Act
        var plan = command.Execute(QuotaProbeTestData.Root, refresh: true);

        // Assert
        Assert.Equal([30_000, 43_000], probe.Timeouts);
        Assert.True(plan.ProbeOk);
        Assert.Null(plan.ProbeError);
        Assert.Contains("claude_timeout", plan.Reason, StringComparison.Ordinal);
        Assert.Equal("secondary", Assert.Single(plan.Healthy).Family);

        using var result = JsonDocument.Parse(JsonSerializer.Serialize(plan, FleetJson.Options));
        var primary = FindChoice(result.RootElement.GetProperty("smart"), "primary");
        Assert.Equal("unknown", primary.GetProperty("status").GetString());
        Assert.Equal("claude_timeout", primary.GetProperty("error").GetString());
        Assert.Equal("slow window", Assert.Single(primary.GetProperty("warnings").EnumerateArray()).GetString());

        var written = Assert.Single(cacheWriter.Written);
        Assert.Same(plan, written);
        var writtenJson = JsonSerializer.Serialize(written, FleetJson.Options);
        Assert.Contains("claude_timeout", writtenJson, StringComparison.Ordinal);
        Assert.Contains("slow window", writtenJson, StringComparison.Ordinal);
        var entry = Assert.Single(diagnostics.Entries);
        Assert.Same(plan, entry.Plan);
        Assert.Equal(2, entry.Attempts);
        Assert.Equal([QuotaProbeTestData.Root], configs.Loads);
        Assert.Empty(cacheReader.Reads);
    }

    // Test kind: collaboration test between the cached quota query and its
    // owned configuration and cache read ports.
    [Fact]
    public void CachedReadPreservesUnknownTimeoutModelErrorAndWarnings()
    {
        // Arrange
        var clock = TestClocks.Fixed("2026-12-08T00:00:00Z");
        var configs = new FakeQuotaConfigReader(QuotaProbeTestData.ConfiguredConfig());
        var cached = new QuotaPlan
        {
            GeneratedAt = "2026-12-08T00:00:00Z",
            ProbeOk = true,
            ProbeAttempts = 2,
            Reason = "primary: claude_timeout",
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
                new ReviewerChoice
                {
                    Family = "secondary",
                    Model = "secondary-model",
                    Status = "ok",
                    Rank = 0,
                },
            ],
            Healthy =
            [
                new ReviewerChoice
                {
                    Family = "secondary",
                    Model = "secondary-model",
                    Status = "ok",
                    Rank = 0,
                },
            ],
        };
        var cacheReader = new FakeQuotaPlanCacheReader(cached);
        var query = new FleetQuotaQuery(clock, configs, cacheReader);

        // Act
        var plan = query.Execute(QuotaProbeTestData.Root);

        // Assert
        Assert.True(plan.Cached);
        Assert.Equal(2, plan.ProbeAttempts);
        Assert.Contains("claude_timeout", plan.Reason, StringComparison.Ordinal);
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(plan, FleetJson.Options));
        var primary = FindChoice(json.RootElement.GetProperty("smart"), "primary");
        Assert.Equal("claude_timeout", primary.GetProperty("error").GetString());
        Assert.Equal("slow window", Assert.Single(primary.GetProperty("warnings").EnumerateArray()).GetString());
        Assert.Equal([QuotaProbeTestData.Root], configs.Loads);
        Assert.Equal([QuotaProbeTestData.Root], cacheReader.Reads);
    }

    // Test kind: collaboration test between the probe command, its owned probe
    // port, and the shared clock budget.
    [Fact]
    public void TransientTimeoutRetriesWithinTheSharedBudgetAndKeepsThePrimaryHealthy()
    {
        // Arrange
        var clock = TestClocks.Fixed("2026-12-08T00:00:00Z");
        var configs = new FakeQuotaConfigReader(QuotaProbeTestData.ConfiguredConfig());
        var probe = new FakeQuotaProbeSource(
            QuotaProbeTestData.TransientTimeoutExecution(),
            QuotaProbeTestData.HealthyExecution());
        var cacheReader = new FakeQuotaPlanCacheReader(null);
        var cacheWriter = new FakeQuotaPlanCacheWriter();
        var diagnostics = new FakeQuotaDiagnosticsLog();
        var command = new FleetQuotaProbeCommand(
            clock,
            new TestMonotonicClock(),
            configs,
            probe,
            cacheReader,
            cacheWriter,
            diagnostics);

        // Act
        var plan = command.Execute(QuotaProbeTestData.Root, refresh: true);

        // Assert
        Assert.Equal([30_000, 43_000], probe.Timeouts);
        Assert.Equal(2, probe.Commands.Count);
        Assert.All(probe.Commands, commandLine => Assert.Equal(["mock-probe"], commandLine));
        Assert.Equal(2, plan.ProbeAttempts);
        Assert.True(plan.ProbeOk);
        Assert.Null(plan.ProbeError);
        Assert.Equal(["primary", "secondary"], plan.Healthy.Select(item => item.Family));
        Assert.All(plan.Smart, item => Assert.Equal("ok", item.Status));
        Assert.Null(plan.Reason);
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(plan, FleetJson.Options));
        Assert.Equal(2, json.RootElement.GetProperty("probe_attempts").GetInt32());
        Assert.Same(plan, Assert.Single(cacheWriter.Written));
        var entry = Assert.Single(diagnostics.Entries);
        Assert.Same(plan, entry.Plan);
        Assert.Equal(2, entry.Attempts);
        Assert.Empty(cacheReader.Reads);
    }

    // Test kind: collaboration test between the probe command and its owned
    // probe, cache, and diagnostics ports.
    [Fact]
    public void ExhaustedTransientRetryPreservesTheExactErrorAndAttemptCount()
    {
        // Arrange
        var clock = TestClocks.Fixed("2026-12-08T00:00:00Z");
        var configs = new FakeQuotaConfigReader(QuotaProbeTestData.ConfiguredConfig());
        var probe = new FakeQuotaProbeSource(
            QuotaProbeTestData.TransientTimeoutExecution(),
            QuotaProbeTestData.TransientTimeoutExecution());
        var cacheWriter = new FakeQuotaPlanCacheWriter();
        var diagnostics = new FakeQuotaDiagnosticsLog();
        var command = new FleetQuotaProbeCommand(
            clock,
            new TestMonotonicClock(),
            configs,
            probe,
            new FakeQuotaPlanCacheReader(null),
            cacheWriter,
            diagnostics);

        // Act
        var plan = command.Execute(QuotaProbeTestData.Root, refresh: true);

        // Assert
        Assert.Equal([30_000, 43_000], probe.Timeouts);
        var primary = Assert.Single(plan.Smart, item => item.Family == "primary");
        Assert.Equal("unknown", primary.Status);
        Assert.Equal("claude_timeout", primary.Error);
        Assert.Equal(["slow window"], primary.Warnings);
        Assert.Equal(2, plan.ProbeAttempts);
        Assert.Contains("claude_timeout", plan.Reason, StringComparison.Ordinal);
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(plan, FleetJson.Options));
        Assert.Equal(2, json.RootElement.GetProperty("probe_attempts").GetInt32());
        var choice = FindChoice(json.RootElement.GetProperty("smart"), "primary");
        Assert.Equal("claude_timeout", choice.GetProperty("error").GetString());
        Assert.Equal("slow window", Assert.Single(choice.GetProperty("warnings").EnumerateArray()).GetString());
        Assert.Same(plan, Assert.Single(cacheWriter.Written));
        var entry = Assert.Single(diagnostics.Entries);
        Assert.Same(plan, entry.Plan);
        Assert.Equal(2, entry.Attempts);
    }

    // Test kind: collaboration test between the probe command and its owned
    // probe, cache, and diagnostics ports.
    [Fact]
    public void RetryWithEmptyModelReportRetainsTheFirstTransientModelDiagnostics()
    {
        // Arrange
        var clock = TestClocks.Fixed("2026-12-08T00:00:00Z");
        var configs = new FakeQuotaConfigReader(QuotaProbeTestData.ConfiguredConfig());
        var probe = new FakeQuotaProbeSource(
            QuotaProbeTestData.TransientTimeoutExecution(),
            QuotaProbeTestData.NoModelsExecution());
        var cacheWriter = new FakeQuotaPlanCacheWriter();
        var diagnostics = new FakeQuotaDiagnosticsLog();
        var command = new FleetQuotaProbeCommand(
            clock,
            new TestMonotonicClock(),
            configs,
            probe,
            new FakeQuotaPlanCacheReader(null),
            cacheWriter,
            diagnostics);

        // Act
        var plan = command.Execute(QuotaProbeTestData.Root, refresh: true);

        // Assert
        Assert.Equal([30_000, 43_000], probe.Timeouts);
        Assert.Equal(2, probe.Commands.Count);
        Assert.Equal(2, plan.ProbeAttempts);
        Assert.True(plan.ProbeOk);
        Assert.Null(plan.ProbeError);
        Assert.Contains("claude_timeout", plan.Reason, StringComparison.Ordinal);
        var primary = Assert.Single(plan.Smart, item => item.Family == "primary");
        Assert.Equal("unknown", primary.Status);
        Assert.Equal("claude_timeout", primary.Error);
        Assert.Equal(["slow window"], primary.Warnings);
        Assert.Equal(["secondary"], plan.Healthy.Select(item => item.Family));
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(plan, FleetJson.Options));
        var primaryJson = FindChoice(json.RootElement.GetProperty("smart"), "primary");
        Assert.Equal("claude_timeout", primaryJson.GetProperty("error").GetString());
        Assert.Equal("slow window", Assert.Single(primaryJson.GetProperty("warnings").EnumerateArray()).GetString());
        var written = Assert.Single(cacheWriter.Written);
        Assert.Same(plan, written);
        var writtenJson = JsonSerializer.Serialize(written, FleetJson.Options);
        Assert.Contains("claude_timeout", writtenJson, StringComparison.Ordinal);
        Assert.Contains("slow window", writtenJson, StringComparison.Ordinal);
        var entry = Assert.Single(diagnostics.Entries);
        Assert.Same(plan, entry.Plan);
        Assert.Equal(2, entry.Attempts);
        var loggedPrimary = Assert.Single(entry.Plan.Smart, item => item.Family == "primary");
        Assert.Equal("claude_timeout", loggedPrimary.Error);
        Assert.Equal(["slow window"], loggedPrimary.Warnings);
    }

    // Test kind: collaboration test between the probe command and its owned
    // probe, cache, and diagnostics ports when the retry reports only one model.
    [Fact]
    public void PartialRetryRetainsFirstAttemptTimeoutEvidenceInPlanCacheAndDiagnostics()
    {
        // Arrange
        var clock = TestClocks.Fixed("2026-12-08T00:00:00Z");
        var configs = new FakeQuotaConfigReader(QuotaProbeTestData.ConfiguredConfig());
        var partialRetry = new QuotaProbeExecution(
            QuotaProbeTestData.Report(
                ("secondary", new QuotaProbeModelSnapshot("ok", null, []))),
            null,
            false);
        var probe = new FakeQuotaProbeSource(
            QuotaProbeTestData.TransientTimeoutExecution(),
            partialRetry);
        var cacheWriter = new FakeQuotaPlanCacheWriter();
        var diagnostics = new FakeQuotaDiagnosticsLog();
        var command = new FleetQuotaProbeCommand(
            clock,
            new TestMonotonicClock(),
            configs,
            probe,
            new FakeQuotaPlanCacheReader(null),
            cacheWriter,
            diagnostics);

        // Act
        var plan = command.Execute(QuotaProbeTestData.Root, refresh: true);

        // Assert
        Assert.Equal([30_000, 43_000], probe.Timeouts);
        Assert.Equal(2, plan.ProbeAttempts);
        Assert.True(plan.ProbeOk);
        Assert.Null(plan.ProbeError);
        Assert.Contains("claude_timeout", plan.Reason, StringComparison.Ordinal);
        var primary = Assert.Single(plan.Smart, item => item.Family == "primary");
        Assert.Equal("unknown", primary.Status);
        Assert.Equal("claude_timeout", primary.Error);
        Assert.Equal(["slow window"], primary.Warnings);
        Assert.Equal("secondary", Assert.Single(plan.Healthy).Family);
        var written = Assert.Single(cacheWriter.Written);
        Assert.Same(plan, written);
        var writtenJson = JsonSerializer.Serialize(written, FleetJson.Options);
        Assert.Contains("claude_timeout", writtenJson, StringComparison.Ordinal);
        Assert.Contains("slow window", writtenJson, StringComparison.Ordinal);
        var entry = Assert.Single(diagnostics.Entries);
        Assert.Same(plan, entry.Plan);
        Assert.Equal(2, entry.Attempts);
    }

    // Test kind: collaboration test between the probe command and its owned
    // probe and planner ports when a partial retry omits a healthy mapped primary.
    [Fact]
    public void PartialRetryRetainsHealthyMappedPrimaryFromFirstAttempt()
    {
        // Arrange
        var clock = TestClocks.Fixed("2026-12-08T00:00:00Z");
        var configs = new FakeQuotaConfigReader(QuotaProbeTestData.ConfiguredConfig());
        var first = new QuotaProbeExecution(
            QuotaProbeTestData.Report(
                ("primary", new QuotaProbeModelSnapshot("ok", null, [])),
                ("secondary", new QuotaProbeModelSnapshot("unknown", "claude_timeout", ["slow window"]))),
            null,
            true);
        var partialRetry = new QuotaProbeExecution(
            QuotaProbeTestData.Report(
                ("secondary", new QuotaProbeModelSnapshot("ok", null, []))),
            null,
            false);
        var probe = new FakeQuotaProbeSource(first, partialRetry);
        var cacheWriter = new FakeQuotaPlanCacheWriter();
        var diagnostics = new FakeQuotaDiagnosticsLog();
        var command = new FleetQuotaProbeCommand(
            clock,
            new TestMonotonicClock(),
            configs,
            probe,
            new FakeQuotaPlanCacheReader(null),
            cacheWriter,
            diagnostics);

        // Act
        var plan = command.Execute(QuotaProbeTestData.Root, refresh: true);

        // Assert
        Assert.Equal([30_000, 43_000], probe.Timeouts);
        Assert.Equal(2, plan.ProbeAttempts);
        Assert.True(plan.ProbeOk);
        Assert.Equal(["primary", "secondary"], plan.Healthy.Select(item => item.Family));
        Assert.Equal(["primary"], FleetQuota.PickReviewers(plan, 1).Select(item => item.Family));
        Assert.Same(plan, Assert.Single(cacheWriter.Written));
        Assert.Same(plan, Assert.Single(diagnostics.Entries).Plan);
    }

    // Test kind: collaboration test between the probe command and its owned
    // probe ports when both attempts return only empty model reports.
    [Fact]
    public void RetryWithOnlyEmptyReportsKeepsTheRetryError()
    {
        // Arrange
        var clock = TestClocks.Fixed("2026-12-08T00:00:00Z");
        var configs = new FakeQuotaConfigReader(QuotaProbeTestData.ConfiguredConfig());
        var first = new QuotaProbeExecution(
            QuotaProbeTestData.Report(),
            "quota probe output has no models",
            true);
        var probe = new FakeQuotaProbeSource(
            first,
            QuotaProbeTestData.NoModelsExecution());
        var cacheWriter = new FakeQuotaPlanCacheWriter();
        var diagnostics = new FakeQuotaDiagnosticsLog();
        var command = new FleetQuotaProbeCommand(
            clock,
            new TestMonotonicClock(),
            configs,
            probe,
            new FakeQuotaPlanCacheReader(null),
            cacheWriter,
            diagnostics);

        // Act
        var plan = command.Execute(QuotaProbeTestData.Root, refresh: true);

        // Assert
        Assert.Equal([30_000, 43_000], probe.Timeouts);
        Assert.Equal(2, plan.ProbeAttempts);
        Assert.False(plan.ProbeOk);
        Assert.Equal("quota probe output has no models", plan.ProbeError);
        Assert.Empty(plan.Healthy);
        Assert.Same(plan, Assert.Single(cacheWriter.Written));
        Assert.Equal(2, Assert.Single(diagnostics.Entries).Attempts);
    }

    // Test kind: collaboration test between the probe command and its owned
    // probe, cache, and diagnostics ports.
    [Fact]
    public void RetryHealthyReportReplacesAnEmptyFirstReport()
    {
        // Arrange
        var clock = TestClocks.Fixed("2026-12-08T00:00:00Z");
        var configs = new FakeQuotaConfigReader(QuotaProbeTestData.ConfiguredConfig());
        var emptyFirst = new QuotaProbeExecution(
            QuotaProbeTestData.Report(),
            "quota probe output has no models",
            true);
        var probe = new FakeQuotaProbeSource(emptyFirst, QuotaProbeTestData.HealthyExecution());
        var cacheWriter = new FakeQuotaPlanCacheWriter();
        var diagnostics = new FakeQuotaDiagnosticsLog();
        var command = new FleetQuotaProbeCommand(
            clock,
            new TestMonotonicClock(),
            configs,
            probe,
            new FakeQuotaPlanCacheReader(null),
            cacheWriter,
            diagnostics);

        // Act
        var plan = command.Execute(QuotaProbeTestData.Root, refresh: true);

        // Assert
        Assert.Equal([30_000, 43_000], probe.Timeouts);
        Assert.Equal(2, plan.ProbeAttempts);
        Assert.True(plan.ProbeOk);
        Assert.Null(plan.ProbeError);
        Assert.Equal(["primary", "secondary"], plan.Healthy.Select(item => item.Family));
        Assert.Null(plan.Reason);
        Assert.Same(plan, Assert.Single(cacheWriter.Written));
        var entry = Assert.Single(diagnostics.Entries);
        Assert.Same(plan, entry.Plan);
        Assert.Equal(2, entry.Attempts);
    }

    // Test kind: state-based unit test of planner status mapping, error and
    // warning propagation, ranking, and selection order.
    [Fact]
    public void PlannerRanksUnknownTimeoutAfterHealthyModelAndPreservesItsDiagnostics()
    {
        // Arrange
        var report = QuotaProbeTestData.Report(
            ("primary", new QuotaProbeModelSnapshot("unknown", "claude_timeout", ["slow window"])),
            ("secondary", new QuotaProbeModelSnapshot("ok", null, [])));

        // Act
        var plan = QuotaPlanBuilder.BuildPlan(
            QuotaProbeTestData.ConfiguredConfig(),
            TestClocks.Fixed("2026-12-08T00:00:00Z"),
            report,
            null,
            2);

        // Assert
        Assert.True(plan.ProbeOk);
        Assert.Null(plan.ProbeError);
        Assert.False(plan.Degraded);
        Assert.Equal(["secondary", "primary"], plan.Smart.Select(item => item.Family));
        Assert.Equal([0, 1], plan.Smart.Select(item => item.Rank));
        var primary = plan.Smart.Single(item => item.Family == "primary");
        Assert.Equal("unknown", primary.Status);
        Assert.Equal("claude_timeout", primary.Error);
        Assert.Equal(["slow window"], primary.Warnings);
        Assert.Equal("primary: claude_timeout", plan.Reason);
        Assert.Equal(["secondary"], plan.Healthy.Select(item => item.Family));
        Assert.Equal(2, plan.ProbeAttempts);
    }

    // Test kind: state-based unit test of planner selection with an exhausted
    // role and fallback pick ordering.
    [Fact]
    public void PlannerSkipsExhaustedSecondaryAndFallbackRemainsSelectableWhenHealthyRoleIsShort()
    {
        // Arrange
        var report = QuotaProbeTestData.Report(
            ("primary", new QuotaProbeModelSnapshot("ok", null, [])),
            ("secondary", new QuotaProbeModelSnapshot("exhausted", null, [])));
        var plan = QuotaPlanBuilder.BuildPlan(
            QuotaProbeTestData.ConfiguredConfig(),
            TestClocks.Fixed("2026-12-08T00:00:00Z"),
            report,
            null,
            1);

        // Act
        var selected = FleetQuota.PickReviewers(plan, 2);

        // Assert
        Assert.Equal(["primary"], plan.Smart.Select(item => item.Family));
        Assert.Equal(["primary"], plan.Healthy.Select(item => item.Family));
        Assert.Equal(["primary", "fallback"], selected.Select(item => item.Family));
        Assert.Equal(1, plan.ProbeAttempts);
        Assert.Null(plan.Reason);
    }

    // Test kind: collaboration test between the probe command and its owned
    // probe, cache, and diagnostics ports.
    [Fact]
    public void NonTransientModelFailureDoesNotRetryAndExposesItsExactCode()
    {
        // Arrange
        var clock = TestClocks.Fixed("2026-12-08T00:00:00Z");
        var configs = new FakeQuotaConfigReader(QuotaProbeTestData.ConfiguredConfig());
        var probe = new FakeQuotaProbeSource(QuotaProbeTestData.NonTransientFailureExecution());
        var cacheWriter = new FakeQuotaPlanCacheWriter();
        var diagnostics = new FakeQuotaDiagnosticsLog();
        var command = new FleetQuotaProbeCommand(
            clock,
            new TestMonotonicClock(),
            configs,
            probe,
            new FakeQuotaPlanCacheReader(null),
            cacheWriter,
            diagnostics);

        // Act
        var plan = command.Execute(QuotaProbeTestData.Root, refresh: true);

        // Assert
        Assert.Equal([30_000], probe.Timeouts);
        Assert.Single(probe.Commands);
        Assert.Equal(1, plan.ProbeAttempts);
        Assert.True(plan.ProbeOk);
        Assert.Null(plan.ProbeError);
        Assert.Contains("probe_auth_failed", plan.Reason, StringComparison.Ordinal);
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(plan, FleetJson.Options));
        Assert.Equal(1, json.RootElement.GetProperty("probe_attempts").GetInt32());
        var primary = FindChoice(json.RootElement.GetProperty("smart"), "primary");
        Assert.Equal("probe_auth_failed", primary.GetProperty("error").GetString());
        Assert.Empty(primary.GetProperty("warnings").EnumerateArray());
        Assert.Same(plan, Assert.Single(cacheWriter.Written));
        var entry = Assert.Single(diagnostics.Entries);
        Assert.Same(plan, entry.Plan);
        Assert.Equal(1, entry.Attempts);
    }

    // Test kind: collaboration test between the cached quota query and its
    // owned configuration and cache read ports.
    [Fact]
    public void CachedReadExposesTheNonTransientModelError()
    {
        // Arrange
        var clock = TestClocks.Fixed("2026-12-08T00:00:00Z");
        var configs = new FakeQuotaConfigReader(QuotaProbeTestData.ConfiguredConfig());
        var cached = new QuotaPlan
        {
            GeneratedAt = "2026-12-08T00:00:00Z",
            ProbeOk = true,
            ProbeAttempts = 1,
            Reason = "primary: probe_auth_failed",
            Smart =
            [
                new ReviewerChoice
                {
                    Family = "primary",
                    Model = "primary-model",
                    Status = "unknown",
                    Rank = 1,
                    Error = "probe_auth_failed",
                },
            ],
        };
        var cacheReader = new FakeQuotaPlanCacheReader(cached);
        var query = new FleetQuotaQuery(clock, configs, cacheReader);

        // Act
        var plan = query.Execute(QuotaProbeTestData.Root);

        // Assert
        Assert.True(plan.Cached);
        Assert.Equal(1, plan.ProbeAttempts);
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(plan, FleetJson.Options));
        Assert.Equal(1, json.RootElement.GetProperty("probe_attempts").GetInt32());
        var primary = FindChoice(json.RootElement.GetProperty("smart"), "primary");
        Assert.Equal("probe_auth_failed", primary.GetProperty("error").GetString());
        Assert.Empty(primary.GetProperty("warnings").EnumerateArray());
        Assert.Equal([QuotaProbeTestData.Root], configs.Loads);
        Assert.Equal([QuotaProbeTestData.Root], cacheReader.Reads);
    }

    // Test kind: collaboration test between the probe command and its owned
    // probe, cache, and diagnostics ports.
    [Fact]
    public void StatusKeyMisalignmentProducesAConfigDiagnosticInResultReasonAndCache()
    {
        // Arrange
        var clock = TestClocks.Fixed("2026-12-08T00:00:00Z");
        var configs = new FakeQuotaConfigReader(QuotaProbeTestData.ConfiguredConfig());
        var probe = new FakeQuotaProbeSource(QuotaProbeTestData.StatusKeyMisalignedExecution());
        var cacheWriter = new FakeQuotaPlanCacheWriter();
        var diagnostics = new FakeQuotaDiagnosticsLog();
        var command = new FleetQuotaProbeCommand(
            clock,
            new TestMonotonicClock(),
            configs,
            probe,
            new FakeQuotaPlanCacheReader(null),
            cacheWriter,
            diagnostics);

        // Act
        var plan = command.Execute(QuotaProbeTestData.Root, refresh: true);

        // Assert
        Assert.Equal([30_000], probe.Timeouts);
        Assert.Equal(1, plan.ProbeAttempts);
        Assert.Contains("quota_status_keys.primary", plan.Reason, StringComparison.Ordinal);
        Assert.Contains("'primary'", plan.Reason, StringComparison.Ordinal);
        Assert.Contains("alpha", plan.Reason, StringComparison.Ordinal);
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(plan, FleetJson.Options));
        var errors = json.RootElement.GetProperty("config_errors");
        Assert.Contains(
            errors.EnumerateArray().Select(item => item.GetString()),
            item => item is not null && item.Contains("quota_status_keys.secondary", StringComparison.Ordinal));
        var written = Assert.Single(cacheWriter.Written);
        Assert.Same(plan, written);
        Assert.Contains("alpha", JsonSerializer.Serialize(written, FleetJson.Options), StringComparison.Ordinal);
        var entry = Assert.Single(diagnostics.Entries);
        Assert.Same(plan, entry.Plan);
        Assert.Equal(1, entry.Attempts);
    }

    // Test kind: collaboration test between the cached quota query and its
    // owned configuration and cache read ports.
    [Fact]
    public void CachedReadPreservesStatusKeyMisalignmentConfigDiagnostic()
    {
        // Arrange
        const string primaryError =
            "quota_status_keys.primary 'primary' is not emitted by the quota probe (emitted models: alpha, beta)";
        const string secondaryError =
            "quota_status_keys.secondary 'secondary' is not emitted by the quota probe (emitted models: alpha, beta)";
        var clock = TestClocks.Fixed("2026-12-08T00:00:00Z");
        var configs = new FakeQuotaConfigReader(QuotaProbeTestData.ConfiguredConfig());
        var cached = new QuotaPlan
        {
            GeneratedAt = "2026-12-08T00:00:00Z",
            ProbeOk = true,
            ProbeAttempts = 1,
            Reason = $"{primaryError}; {secondaryError}",
            ConfigErrors = [primaryError, secondaryError],
            Smart =
            [
                new ReviewerChoice
                {
                    Family = "primary",
                    Model = "primary-model",
                    Status = "unknown",
                    Rank = 1,
                },
                new ReviewerChoice
                {
                    Family = "secondary",
                    Model = "secondary-model",
                    Status = "unknown",
                    Rank = 1,
                },
            ],
        };
        var cacheReader = new FakeQuotaPlanCacheReader(cached);
        var query = new FleetQuotaQuery(clock, configs, cacheReader);

        // Act
        var plan = query.Execute(QuotaProbeTestData.Root);

        // Assert
        Assert.True(plan.Cached);
        Assert.Contains("quota_status_keys.primary", plan.Reason, StringComparison.Ordinal);
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(plan, FleetJson.Options));
        Assert.Equal(1, json.RootElement.GetProperty("probe_attempts").GetInt32());
        var errors = json.RootElement.GetProperty("config_errors");
        Assert.Contains(
            errors.EnumerateArray().Select(item => item.GetString()),
            item => item is not null && item.Contains("quota_status_keys.secondary", StringComparison.Ordinal));
        Assert.Contains("alpha", errors.GetRawText(), StringComparison.Ordinal);
        Assert.Equal([QuotaProbeTestData.Root], configs.Loads);
        Assert.Equal([QuotaProbeTestData.Root], cacheReader.Reads);
    }

    // Test kind: collaboration test between the probe command and its owned
    // probe, cache, and diagnostics ports.
    [Fact]
    public void ExplicitNoModelsOutputReportsTheProbeOutputAsUnavailable()
    {
        // Arrange
        var clock = TestClocks.Fixed("2026-12-08T00:00:00Z");
        var configs = new FakeQuotaConfigReader(QuotaProbeTestData.ConfiguredConfig());
        var probe = new FakeQuotaProbeSource(QuotaProbeTestData.NoModelsExecution());
        var cacheWriter = new FakeQuotaPlanCacheWriter();
        var diagnostics = new FakeQuotaDiagnosticsLog();
        var command = new FleetQuotaProbeCommand(
            clock,
            new TestMonotonicClock(),
            configs,
            probe,
            new FakeQuotaPlanCacheReader(null),
            cacheWriter,
            diagnostics);

        // Act
        var plan = command.Execute(QuotaProbeTestData.Root, refresh: true);

        // Assert
        Assert.Equal([30_000], probe.Timeouts);
        Assert.Equal(1, plan.ProbeAttempts);
        Assert.False(plan.ProbeOk);
        Assert.Equal("quota probe output has no models", plan.ProbeError);
        Assert.Equal("quota probe output has no models", plan.Reason);
        Assert.Equal(2, plan.Smart.Count);
        Assert.All(plan.Smart, item => Assert.Equal("unknown", item.Status));
        Assert.Same(plan, Assert.Single(cacheWriter.Written));
        var entry = Assert.Single(diagnostics.Entries);
        Assert.Same(plan, entry.Plan);
        Assert.Equal(1, entry.Attempts);
    }

    // Test kind: collaboration test between the probe command and its owned
    // probe, cache, and diagnostics ports.
    [Fact]
    public void ExhaustedTimedOutProbeReportsTheTimeoutError()
    {
        // Arrange
        var clock = TestClocks.Fixed("2026-12-08T00:00:00Z");
        var configs = new FakeQuotaConfigReader(QuotaProbeTestData.ConfiguredConfig());
        var probe = new FakeQuotaProbeSource(
            QuotaProbeTestData.TimedOutExecution(),
            QuotaProbeTestData.TimedOutExecution());
        var cacheWriter = new FakeQuotaPlanCacheWriter();
        var diagnostics = new FakeQuotaDiagnosticsLog();
        var command = new FleetQuotaProbeCommand(
            clock,
            new TestMonotonicClock(),
            configs,
            probe,
            new FakeQuotaPlanCacheReader(null),
            cacheWriter,
            diagnostics);

        // Act
        var plan = command.Execute(QuotaProbeTestData.Root, refresh: true);

        // Assert
        Assert.Equal([30_000, 43_000], probe.Timeouts);
        Assert.Equal(2, probe.Commands.Count);
        Assert.Equal(2, plan.ProbeAttempts);
        Assert.False(plan.ProbeOk);
        Assert.Equal("quota probe timed out", plan.ProbeError);
        Assert.Equal("quota probe timed out", plan.Reason);
        Assert.Empty(plan.Smart);
        Assert.Same(plan, Assert.Single(cacheWriter.Written));
        var entry = Assert.Single(diagnostics.Entries);
        Assert.Same(plan, entry.Plan);
        Assert.Equal(2, entry.Attempts);
    }

    // Test kind: state-based unit test of the shared monotonic probe budget
    // constants and the reply headroom reserved for cache/serialization work.
    [Fact]
    public void RetryBudgetReservesReplyHeadroomAndLeavesRoomForOneRetry()
    {
        // Arrange
        const int total = FleetQuotaProbeCommand.TotalProbeBudgetMilliseconds;
        const int headroom = FleetQuotaProbeCommand.ReplyHeadroomMilliseconds;
        const int attemptBudget = FleetQuotaProbeCommand.AttemptBudgetMilliseconds;
        const int firstAttempt = FleetQuotaProbeCommand.FirstAttemptTimeoutMilliseconds;

        // Act
        var retryRoom = attemptBudget - firstAttempt;

        // Assert
        Assert.Equal(45_000, total);
        Assert.Equal(2_000, headroom);
        Assert.Equal(total - headroom, attemptBudget);
        Assert.True(firstAttempt < attemptBudget);
        Assert.True(retryRoom > 0);
    }

    // Test kind: collaboration test between the probe command and its owned
    // probe, cache, and diagnostics ports for a healthy direct probe.
    [Fact]
    public void HealthyDirectProbeSelectsTheMappedPrimaryWithinTheToolDeadline()
    {
        // Arrange
        var clock = TestClocks.Fixed("2026-12-08T00:00:00Z");
        var monotonic = new TestMonotonicClock();
        var configs = new FakeQuotaConfigReader(QuotaProbeTestData.ConfiguredConfig());
        var probe = new FakeQuotaProbeSource(QuotaProbeTestData.HealthyExecution());
        var cacheWriter = new FakeQuotaPlanCacheWriter();
        var diagnostics = new FakeQuotaDiagnosticsLog();
        var command = new FleetQuotaProbeCommand(
            clock,
            monotonic,
            configs,
            probe,
            new FakeQuotaPlanCacheReader(null),
            cacheWriter,
            diagnostics);

        // Act
        var plan = command.Execute(QuotaProbeTestData.Root, refresh: true);

        // Assert
        Assert.Equal([30_000], probe.Timeouts);
        Assert.Equal(1, plan.ProbeAttempts);
        Assert.True(plan.ProbeOk);
        Assert.Null(plan.ProbeError);
        Assert.Equal(["primary", "secondary"], plan.Healthy.Select(item => item.Family));
        Assert.Equal(["primary"], FleetQuota.PickReviewers(plan, 1).Select(item => item.Family));
        Assert.Same(plan, Assert.Single(cacheWriter.Written));
        var entry = Assert.Single(diagnostics.Entries);
        Assert.Same(plan, entry.Plan);
        Assert.Equal(1, entry.Attempts);
    }

    // Test kind: collaboration test driving the real engine host and its
    // tool route with owned console, process, and monotonic-clock fakes for a
    // stalled first attempt followed by a healthy direct probe. The normal
    // plugin stop closes stdin, so the one-line-then-EOF console is the
    // production lifecycle path. The complete flushed reply, cache, and
    // diagnostics must arrive within the 45-second quota budget, leaving ample
    // margin under the plugin client's 600-second default transport deadline.
    [Fact]
    public async Task ColdQuotaToolRouteReturnsHealthyPrimaryWithinDeadlineAndPreservesCacheAndDiagnostics()
    {
        // Arrange
        var root = Path.Combine(Path.GetTempPath(), $"fleet-quota-tool-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            QuotaProbeTestData.ConfiguredConfig().Save(root, TestFiles.FileSystem);
            var monotonic = new TestMonotonicClock();
            var runner = new AdvancingProcessRunner(
                monotonic,
                new ScriptedProcessRun(
                    new ProcessResult(
                        -1,
                        TransientTimeoutReportJson,
                        "cleanup stalled",
                        TimedOut: true),
                    StalledCleanupMilliseconds: 750),
                new ScriptedProcessRun(
                    new ProcessResult(0, HealthyReportJson, string.Empty)));
            var (host, console, drain) = CreateQuotaToolHost(root, runner, monotonic);
            var output = console.Output;
            var started = Stopwatch.StartNew();

            // Act
            var exitCode = await host.RunAsync([]);
            started.Stop();

            // Assert
            Assert.Equal(0, exitCode);
            Assert.Empty(console.Errors);
            Assert.Equal(
                [EngineHost.QuotaDiagnosticsShutdownDrainMilliseconds],
                drain.Calls);
            Assert.Equal("drain", console.Events[^1]);
            Assert.Contains("flush", console.Events.Take(console.Events.Count - 1));
            Assert.True(
                started.Elapsed < TimeSpan.FromSeconds(5),
                $"flushed host reply exceeded deadline: {started.Elapsed}");
            Assert.True(
                monotonic.Elapsed <= TimeSpan.FromMilliseconds(FleetQuotaProbeCommand.TotalProbeBudgetMilliseconds),
                $"flushed host reply crossed the quota deadline: {monotonic.Elapsed}");
            Assert.True(output.FlushCount > 0);
            Assert.Equal(output.WrittenLength, output.FlushedLength);
            Assert.True(
                output.FlushedAt <= TimeSpan.FromMilliseconds(FleetQuotaProbeCommand.TotalProbeBudgetMilliseconds),
                $"reply flush crossed the quota deadline: {output.FlushedAt}");
            Assert.EndsWith("\n", output.Text, StringComparison.Ordinal);
            using (var reply = JsonDocument.Parse(output.Text))
            {
                Assert.Equal("tool-1", reply.RootElement.GetProperty("id").GetString());
                var content = reply.RootElement
                    .GetProperty("result")
                    .GetProperty("content")
                    .GetString();
                Assert.NotNull(content);
                using var plan = JsonDocument.Parse(content);
                Assert.True(plan.RootElement.GetProperty("probe_ok").GetBoolean());
                Assert.Equal(2, plan.RootElement.GetProperty("probe_attempts").GetInt32());
                Assert.Equal(
                    ["primary", "secondary"],
                    plan.RootElement.GetProperty("healthy")
                        .EnumerateArray()
                        .Select(item => item.GetProperty("family").GetString()));
                var selected = Assert.Single(
                    plan.RootElement.GetProperty("selected").EnumerateArray());
                Assert.Equal("primary", selected.GetProperty("family").GetString());
                Assert.Equal("ok", selected.GetProperty("status").GetString());
            }

            Assert.Equal([30_000, 12_250], runner.Timeouts);
            Assert.Equal(["mock-probe", "mock-probe"], runner.FileNames);

            var cachePath = Path.Combine(root, ".fleet", "cache", "quota.json");
            Assert.True(File.Exists(cachePath));
            using var cached = JsonDocument.Parse(File.ReadAllText(cachePath));
            Assert.True(cached.RootElement.GetProperty("probe_ok").GetBoolean());
            Assert.Equal(2, cached.RootElement.GetProperty("probe_attempts").GetInt32());
            Assert.Equal(
                ["primary", "secondary"],
                cached.RootElement.GetProperty("healthy")
                    .EnumerateArray()
                    .Select(item => item.GetProperty("family").GetString()));

            using var diagnostic = ReadDiagnosticLogEntry(root);
            Assert.True(diagnostic.RootElement.GetProperty("probe_ok").GetBoolean());
            Assert.Equal(2, diagnostic.RootElement.GetProperty("attempts").GetInt32());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // Test kind: collaboration test driving the real engine host and tool
    // route with owned console, process, and monotonic-clock fakes when both
    // attempts stall at their deadlines with partial timeout diagnostics. The
    // flushed reply must arrive within the 45-second quota budget (well inside
    // the plugin client's 600-second transport deadline) with the exact primary
    // error and preserve cache and diagnostics.
    [Fact]
    public async Task ColdQuotaToolRouteSurfacesTransientPrimaryTimeoutWithinDeadlineAndPreservesDiagnostics()
    {
        // Arrange
        var root = Path.Combine(Path.GetTempPath(), $"fleet-quota-tool-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            QuotaProbeTestData.ConfiguredConfig().Save(root, TestFiles.FileSystem);
            var monotonic = new TestMonotonicClock();
            var timedOut = new ProcessResult(
                -1,
                TransientTimeoutReportJson,
                "cleanup stalled",
                TimedOut: true);
            var runner = new AdvancingProcessRunner(
                monotonic,
                new ScriptedProcessRun(timedOut, StalledCleanupMilliseconds: 750),
                new ScriptedProcessRun(timedOut, StalledCleanupMilliseconds: 750));
            var (host, console, drain) = CreateQuotaToolHost(root, runner, monotonic);
            var output = console.Output;
            var started = Stopwatch.StartNew();

            // Act
            var exitCode = await host.RunAsync([]);
            started.Stop();

            // Assert
            Assert.Equal(0, exitCode);
            Assert.Empty(console.Errors);
            Assert.Equal(
                [EngineHost.QuotaDiagnosticsShutdownDrainMilliseconds],
                drain.Calls);
            Assert.Equal("drain", console.Events[^1]);
            Assert.Contains("flush", console.Events.Take(console.Events.Count - 1));
            Assert.True(
                started.Elapsed < TimeSpan.FromSeconds(5),
                $"flushed host reply exceeded deadline: {started.Elapsed}");
            Assert.True(
                monotonic.Elapsed <= TimeSpan.FromMilliseconds(FleetQuotaProbeCommand.TotalProbeBudgetMilliseconds),
                $"flushed host reply crossed the quota deadline: {monotonic.Elapsed}");
            Assert.True(output.FlushCount > 0);
            Assert.Equal(output.WrittenLength, output.FlushedLength);
            Assert.True(
                output.FlushedAt <= TimeSpan.FromMilliseconds(FleetQuotaProbeCommand.TotalProbeBudgetMilliseconds),
                $"reply flush crossed the quota deadline: {output.FlushedAt}");
            Assert.EndsWith("\n", output.Text, StringComparison.Ordinal);
            using (var reply = JsonDocument.Parse(output.Text))
            {
                Assert.Equal("tool-1", reply.RootElement.GetProperty("id").GetString());
                var content = reply.RootElement
                    .GetProperty("result")
                    .GetProperty("content")
                    .GetString();
                Assert.NotNull(content);
                using var plan = JsonDocument.Parse(content);
                Assert.False(plan.RootElement.GetProperty("probe_ok").GetBoolean());
                Assert.Equal(
                    "quota probe timed out",
                    plan.RootElement.GetProperty("probe_error").GetString());
                Assert.Equal(2, plan.RootElement.GetProperty("probe_attempts").GetInt32());
                var primary = FindChoice(plan.RootElement.GetProperty("smart"), "primary");
                Assert.Equal("unknown", primary.GetProperty("status").GetString());
                Assert.Equal("claude_timeout", primary.GetProperty("error").GetString());
                Assert.Equal(
                    "slow window",
                    Assert.Single(primary.GetProperty("warnings").EnumerateArray()).GetString());
                var selected = Assert.Single(
                    plan.RootElement.GetProperty("selected").EnumerateArray());
                Assert.Equal("secondary", selected.GetProperty("family").GetString());
                Assert.Equal("ok", selected.GetProperty("status").GetString());
            }

            Assert.Equal([30_000, 12_250], runner.Timeouts);
            Assert.Equal(["mock-probe", "mock-probe"], runner.FileNames);

            var cachePath = Path.Combine(root, ".fleet", "cache", "quota.json");
            Assert.True(File.Exists(cachePath));
            var cachedText = File.ReadAllText(cachePath);
            Assert.Contains("claude_timeout", cachedText, StringComparison.Ordinal);
            Assert.Contains("slow window", cachedText, StringComparison.Ordinal);
            using var cached = JsonDocument.Parse(cachedText);
            Assert.Equal(2, cached.RootElement.GetProperty("probe_attempts").GetInt32());
            Assert.Equal(
                "claude_timeout",
                FindChoice(cached.RootElement.GetProperty("smart"), "primary")
                    .GetProperty("error")
                    .GetString());

            using var diagnostic = ReadDiagnosticLogEntry(root);
            Assert.False(diagnostic.RootElement.GetProperty("probe_ok").GetBoolean());
            Assert.Equal(
                "quota probe timed out",
                diagnostic.RootElement.GetProperty("probe_error").GetString());
            Assert.Equal(2, diagnostic.RootElement.GetProperty("attempts").GetInt32());
            var loggedPrimary = Assert.Single(
                diagnostic.RootElement.GetProperty("models").EnumerateArray(),
                item => item.GetProperty("family").GetString() == "primary");
            Assert.Equal("claude_timeout", loggedPrimary.GetProperty("error").GetString());
            Assert.Equal(
                "slow window",
                Assert.Single(loggedPrimary.GetProperty("warnings").EnumerateArray()).GetString());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // Test kind: collaboration test between the probe command, the injected
    // wall clock, and its monotonic retry budget.
    [Fact]
    public void WallClockJumpDoesNotExhaustTheMonotonicRetryBudget()
    {
        // Arrange
        var clock = TestClocks.Fixed("2026-12-08T00:00:00Z");
        var monotonic = new TestMonotonicClock();
        var configs = new FakeQuotaConfigReader(QuotaProbeTestData.ConfiguredConfig());
        var probe = new FakeQuotaProbeSource(
            QuotaProbeTestData.TransientTimeoutExecution(),
            QuotaProbeTestData.HealthyExecution())
        {
            OnExecute = _ => clock.Advance(TimeSpan.FromMinutes(5)),
        };
        var cacheWriter = new FakeQuotaPlanCacheWriter();
        var diagnostics = new FakeQuotaDiagnosticsLog();
        var command = new FleetQuotaProbeCommand(
            clock,
            monotonic,
            configs,
            probe,
            new FakeQuotaPlanCacheReader(null),
            cacheWriter,
            diagnostics);

        // Act
        var plan = command.Execute(QuotaProbeTestData.Root, refresh: true);

        // Assert
        Assert.Equal([30_000, 43_000], probe.Timeouts);
        Assert.Equal(2, plan.ProbeAttempts);
        Assert.True(plan.ProbeOk);
        Assert.Null(plan.ProbeError);
        Assert.Equal(["primary", "secondary"], plan.Healthy.Select(item => item.Family));
        Assert.Same(plan, Assert.Single(cacheWriter.Written));
        Assert.Equal(2, Assert.Single(diagnostics.Entries).Attempts);
    }

    // Test kind: collaboration test between the probe command and the injected
    // monotonic budget after a capped first attempt plus bounded cleanup.
    [Fact]
    public void CappedFirstAttemptAndCleanupConsumeTheMonotonicRetryBudget()
    {
        // Arrange
        var clock = TestClocks.Fixed("2026-12-08T00:00:00Z");
        var monotonic = new TestMonotonicClock();
        var configs = new FakeQuotaConfigReader(QuotaProbeTestData.ConfiguredConfig());
        var calls = 0;
        var probe = new FakeQuotaProbeSource(
            QuotaProbeTestData.TimedOutExecution(),
            QuotaProbeTestData.HealthyExecution())
        {
            OnExecute = _ =>
            {
                calls++;
                if (calls == 1)
                {
                    monotonic.Advance(TimeSpan.FromMilliseconds(30_750));
                }
            },
        };
        var cacheWriter = new FakeQuotaPlanCacheWriter();
        var diagnostics = new FakeQuotaDiagnosticsLog();
        var command = new FleetQuotaProbeCommand(
            clock,
            monotonic,
            configs,
            probe,
            new FakeQuotaPlanCacheReader(null),
            cacheWriter,
            diagnostics);

        // Act
        var plan = command.Execute(QuotaProbeTestData.Root, refresh: true);

        // Assert
        Assert.Equal([30_000, 12_250], probe.Timeouts);
        Assert.Equal(2, plan.ProbeAttempts);
        Assert.True(plan.ProbeOk);
        Assert.Null(plan.ProbeError);
        Assert.Equal(["primary", "secondary"], plan.Healthy.Select(item => item.Family));
        Assert.Same(plan, Assert.Single(cacheWriter.Written));
        Assert.Equal(2, Assert.Single(diagnostics.Entries).Attempts);
    }

    // Test kind: collaboration test between the probe command and its injected
    // monotonic deadline when the first attempt exhausts the attempt budget.
    [Fact]
    public void ExhaustedMonotonicAttemptBudgetSkipsTheRetryAndKeepsFirstDiagnostics()
    {
        // Arrange
        var clock = TestClocks.Fixed("2026-12-08T00:00:00Z");
        var monotonic = new TestMonotonicClock();
        var configs = new FakeQuotaConfigReader(QuotaProbeTestData.ConfiguredConfig());
        var probe = new FakeQuotaProbeSource(QuotaProbeTestData.TransientTimeoutExecution())
        {
            OnExecute = _ => monotonic.Advance(
                TimeSpan.FromMilliseconds(FleetQuotaProbeCommand.AttemptBudgetMilliseconds)),
        };
        var cacheWriter = new FakeQuotaPlanCacheWriter();
        var diagnostics = new FakeQuotaDiagnosticsLog();
        var command = new FleetQuotaProbeCommand(
            clock,
            monotonic,
            configs,
            probe,
            new FakeQuotaPlanCacheReader(null),
            cacheWriter,
            diagnostics);

        // Act
        var plan = command.Execute(QuotaProbeTestData.Root, refresh: true);

        // Assert
        Assert.Equal([30_000], probe.Timeouts);
        Assert.Single(probe.Commands);
        Assert.Equal(1, plan.ProbeAttempts);
        Assert.Contains("claude_timeout", plan.Reason, StringComparison.Ordinal);
        var primary = Assert.Single(plan.Smart, item => item.Family == "primary");
        Assert.Equal("unknown", primary.Status);
        Assert.Equal("claude_timeout", primary.Error);
        Assert.Equal(["slow window"], primary.Warnings);
        Assert.Same(plan, Assert.Single(cacheWriter.Written));
        Assert.Same(plan, Assert.Single(diagnostics.Entries).Plan);
    }

    // Test kind: collaboration test between the probe command and the injected
    // configuration/cache readers and monotonic deadline when setup consumes
    // the shared attempt budget before any process can be launched.
    [Fact]
    public void ExhaustedSetupBudgetSkipsLaunchingTheProbe()
    {
        // Arrange
        var clock = TestClocks.Fixed("2026-12-08T00:00:00Z");
        var monotonic = new TestMonotonicClock();
        var configs = new FakeQuotaConfigReader(QuotaProbeTestData.ConfiguredConfig())
        {
            OnLoad = _ => monotonic.Advance(TimeSpan.FromSeconds(20)),
        };
        var cacheReader = new FakeQuotaPlanCacheReader(null)
        {
            OnRead = _ => monotonic.Advance(TimeSpan.FromMilliseconds(24_500)),
        };
        var probe = new FakeQuotaProbeSource(QuotaProbeTestData.HealthyExecution());
        var cacheWriter = new FakeQuotaPlanCacheWriter();
        var diagnostics = new FakeQuotaDiagnosticsLog();
        var command = new FleetQuotaProbeCommand(
            clock,
            monotonic,
            configs,
            probe,
            cacheReader,
            cacheWriter,
            diagnostics);

        // Act
        var plan = command.Execute(QuotaProbeTestData.Root);

        // Assert
        Assert.Empty(probe.Timeouts);
        Assert.Empty(probe.Commands);
        Assert.Equal(0, plan.ProbeAttempts);
        Assert.False(plan.ProbeOk);
        Assert.Equal("quota probe budget exhausted before launch", plan.ProbeError);
        Assert.Same(plan, Assert.Single(cacheWriter.Written));
        var entry = Assert.Single(diagnostics.Entries);
        Assert.Same(plan, entry.Plan);
        Assert.Equal(0, entry.Attempts);
    }

    // Test kind: collaboration test between the probe command and the injected
    // configuration reader and monotonic deadline.
    [Fact]
    public void SlowConfigurationLoadShortensTheFirstAttemptWithinOneDeadline()
    {
        // Arrange
        var clock = TestClocks.Fixed("2026-12-08T00:00:00Z");
        var monotonic = new TestMonotonicClock();
        var configs = new FakeQuotaConfigReader(QuotaProbeTestData.ConfiguredConfig())
        {
            OnLoad = _ => monotonic.Advance(TimeSpan.FromSeconds(20)),
        };
        var probe = new FakeQuotaProbeSource(QuotaProbeTestData.HealthyExecution());
        var cacheWriter = new FakeQuotaPlanCacheWriter();
        var diagnostics = new FakeQuotaDiagnosticsLog();
        var command = new FleetQuotaProbeCommand(
            clock,
            monotonic,
            configs,
            probe,
            new FakeQuotaPlanCacheReader(null),
            cacheWriter,
            diagnostics);

        // Act
        var plan = command.Execute(QuotaProbeTestData.Root, refresh: true);

        // Assert
        Assert.Equal([23_000], probe.Timeouts);
        Assert.Equal(1, plan.ProbeAttempts);
        Assert.True(plan.ProbeOk);
        Assert.Same(plan, Assert.Single(cacheWriter.Written));
        Assert.Equal(1, Assert.Single(diagnostics.Entries).Attempts);
    }

    private const string TransientTimeoutReportJson =
        """{"models":{"primary":{"status":"unknown","error":"claude_timeout","warnings":["slow window"]},"secondary":{"status":"ok"}}}""";

    private const string HealthyReportJson =
        """{"models":{"primary":{"status":"ok"},"secondary":{"status":"ok"}}}""";

    private const string QuotaToolRequestLine =
        """{"id":"tool-1","method":"tool","params":{"name":"fleet_quota","input":{"refresh":true,"for_review":1}}}""";

    private static (EngineHost Host, HostConsole Console, RecordingFactory Drain) CreateQuotaToolHost(
        string root,
        IProcessRunner runner,
        IMonotonicClock monotonic)
    {
        var diagnostics = new EngineQuotaDiagnosticsLog(TestFiles.FileSystem);
        var console = new HostConsole(QuotaToolRequestLine, monotonic);
        var git = new SystemGitProbe();
        var clock = TestClocks.Fixed("2026-12-08T00:00:00Z");
        var paths = new HostPaths(root);
        var environment = new HostEnvironment(root);
        var factory = new FleetEngineFactory(
            paths,
            new FleetGitRunner(git),
            new SystemEngineProcesses(runner),
            environment,
            new FleetCapacityProbe(git, TestFiles.FileSystem, clock),
            new FleetConfigLoader(TestFiles.FileSystem),
            clock,
            runner,
            new SystemDeliveryProcess(runner, git),
            git,
            git,
            TestFiles.FileSystem,
            monotonic: monotonic,
            quotaDiagnostics: diagnostics);
        var recordingFactory = new RecordingFactory(factory, console.Events);
        var host = new EngineHost(
            console,
            environment,
            paths,
            recordingFactory,
            new NullEngineLogging());
        return (host, console, recordingFactory);
    }

    private static JsonDocument ReadDiagnosticLogEntry(string root)
    {
        var path = Path.Combine(root, ".fleet", "logs", "loading.jsonl");
        Assert.True(File.Exists(path), "quota diagnostic log was not present after the host exited");
        var line = Assert.Single(
            File.ReadAllLines(path),
            item => item.Contains("\"event\":\"quota_probe\"", StringComparison.Ordinal));
        return JsonDocument.Parse(line);
    }

    private sealed class RecordingFactory(
        FleetEngineFactory inner,
        List<string> events) : IEngineFactory, IQuotaDiagnosticsDrain
    {
        public List<int> Calls { get; } = [];

        public IEngine Create(string root) => inner.Create(root);

        public bool Drain(int timeoutMilliseconds)
        {
            Calls.Add(timeoutMilliseconds);
            events.Add("drain");
            return inner.Drain(timeoutMilliseconds);
        }
    }

    private sealed class HostConsole : IEngineConsole
    {
        private string? _line;
        private readonly IMonotonicClock _monotonic;

        public HostConsole(string requestLine, IMonotonicClock monotonic)
        {
            _line = requestLine;
            _monotonic = monotonic;
        }

        public List<string> Events { get; } = [];

        public TrackingOutput Output => field ??= new(_monotonic, Events);

        public List<string> Errors { get; } = [];

        public string? ReadLine()
        {
            var line = _line;
            _line = null;
            return line;
        }

        public Stream OpenOutput() => Output;

        public void WriteErrorLine(string text) => Errors.Add(text);
    }

    private sealed class HostEnvironment(string root) : IEngineEnvironment
    {
        public string CurrentDirectory => root;

        public int ProcessId => 4242;

        public bool IsWindows => false;
    }

    private sealed class HostPaths(string root) : IEnginePaths
    {
        public string Resolve(string path) => string.IsNullOrEmpty(path) ? root : path;

        public bool HasBoard(string path) => false;

        public bool FileExists(string path) => File.Exists(path);

        public string PausePath(string path) => Path.Combine(path, ".fleet", "pause");

        public string BoardPath(string path) => Path.Combine(path, ".fleet", "board.sqlite3");
    }

    private sealed class TrackingOutput(IMonotonicClock monotonic, List<string> events) : Stream
    {
        private readonly MemoryStream _inner = new();

        public int FlushCount { get; private set; }

        public int FlushedLength { get; private set; }

        public TimeSpan FlushedAt { get; private set; }

        public int WrittenLength => (int)_inner.Length;

        public string Text => Encoding.UTF8.GetString(_inner.ToArray());

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => _inner.Length;

        public override long Position
        {
            get => _inner.Position;
            set => _inner.Position = value;
        }

        public override void Flush()
        {
            _inner.Flush();
            RecordFlush();
        }

        public override async Task FlushAsync(CancellationToken cancellationToken)
        {
            await _inner.FlushAsync(cancellationToken).ConfigureAwait(false);
            RecordFlush();
        }

        public override void Write(byte[] buffer, int offset, int count) =>
            _inner.Write(buffer, offset, count);

        public override void Write(ReadOnlySpan<byte> buffer) => _inner.Write(buffer);

        public override ValueTask WriteAsync(
            ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default) =>
            _inner.WriteAsync(buffer, cancellationToken);

        public override Task WriteAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken) =>
            _inner.WriteAsync(buffer, offset, count, cancellationToken);

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        private void RecordFlush()
        {
            FlushCount++;
            FlushedLength = (int)_inner.Length;
            FlushedAt = monotonic.Elapsed;
            events.Add("flush");
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    private sealed record ScriptedProcessRun(
        ProcessResult Result,
        int StalledCleanupMilliseconds = 0);

    private sealed class AdvancingProcessRunner(
        TestMonotonicClock monotonic,
        params ScriptedProcessRun[] script) : IProcessRunner
    {
        private readonly Queue<ScriptedProcessRun> _script = new(script);

        public List<string> FileNames { get; } = [];

        public List<int> Timeouts { get; } = [];

        public ProcessResult Run(
            string fileName,
            IEnumerable<string> arguments,
            string workingDirectory,
            int timeoutMilliseconds = 120_000,
            IReadOnlyDictionary<string, string?>? environment = null,
            int maxOutputChars = 2_000_000)
        {
            FileNames.Add(fileName);
            Timeouts.Add(timeoutMilliseconds);
            var next = _script.Dequeue();
            var elapsed = next.Result.TimedOut || next.Result.OutputIncomplete
                ? timeoutMilliseconds + next.StalledCleanupMilliseconds
                : 0;
            monotonic.Advance(TimeSpan.FromMilliseconds(elapsed));
            return next.Result;
        }

        public ProcessResult RunShell(
            string command,
            string workingDirectory,
            int timeoutMilliseconds = 120_000,
            IReadOnlyDictionary<string, string?>? environment = null) =>
            throw new NotSupportedException();

        public string? Which(string command) => null;
    }

    private static JsonElement FindChoice(JsonElement choices, string family) =>
        Assert.Single(
            choices.EnumerateArray(),
            item => item.GetProperty("family").GetString() == family);
}
