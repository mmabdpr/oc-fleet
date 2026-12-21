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

    // Test kind: collaboration test between the cold quota tool composition
    // port, the probe command, and its owned cache and diagnostics ports.
    [Fact]
    public void ColdQuotaToolProbeReturnsHealthyPrimaryWithinDeadlineAndPreservesCacheAndDiagnostics()
    {
        // Arrange
        var clock = TestClocks.Fixed("2026-12-08T00:00:00Z");
        var monotonic = new TestMonotonicClock();
        var configs = new FakeQuotaConfigReader(QuotaProbeTestData.ConfiguredConfig());
        var probe = new FakeQuotaProbeSource(QuotaProbeTestData.HealthyExecution())
        {
            OnExecute = _ => monotonic.Advance(TimeSpan.FromSeconds(27)),
        };
        var cacheReader = new FakeQuotaPlanCacheReader(null);
        var cacheWriter = new FakeQuotaPlanCacheWriter();
        var diagnostics = new FakeQuotaDiagnosticsLog();
        var port = new FleetQuotaPort(
            new FleetQuotaProbeCommand(
                clock,
                monotonic,
                configs,
                probe,
                cacheReader,
                cacheWriter,
                diagnostics),
            new FleetQuotaQuery(clock, configs, cacheReader));

        // Act
        var plan = port.Probe(QuotaProbeTestData.Root, refresh: true, maxAgeSeconds: null);

        // Assert
        Assert.True(monotonic.Elapsed < TimeSpan.FromMilliseconds(
            FleetQuotaProbeCommand.TotalProbeBudgetMilliseconds));
        Assert.Equal([30_000], probe.Timeouts);
        Assert.True(plan.ProbeOk);
        Assert.Equal(["primary", "secondary"], plan.Healthy.Select(item => item.Family));
        Assert.Equal(["primary"], port.PickReviewers(plan, 1).Select(item => item.Family));
        var written = Assert.Single(cacheWriter.Written);
        Assert.Same(plan, written);
        Assert.Contains("primary", JsonSerializer.Serialize(written, FleetJson.Options), StringComparison.Ordinal);
        var entry = Assert.Single(diagnostics.Entries);
        Assert.Same(plan, entry.Plan);
        Assert.Equal(1, entry.Attempts);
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

    private static JsonElement FindChoice(JsonElement choices, string family) =>
        Assert.Single(
            choices.EnumerateArray(),
            item => item.GetProperty("family").GetString() == family);
}
