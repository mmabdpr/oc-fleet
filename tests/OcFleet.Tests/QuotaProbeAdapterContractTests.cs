using System.Text.Json;
using OcFleet.Core;

namespace OcFleet.Tests;

/// <summary>
/// Contract and collaboration coverage for the quota probe adapter, bounded
/// retry policy, and file cache ports. External probe JSON fixtures appear
/// only in process-adapter contract tests; retry collaboration tests drive
/// the command through owned fakes.
/// </summary>
public sealed class QuotaProbeAdapterContractTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"fleet-quota-adapter-{Guid.NewGuid():N}");

    public QuotaProbeAdapterContractTests() => Directory.CreateDirectory(_root);

    // Test kind: contract test for the external probe process adapter's
    // timeout translation with partial JSON output and command forwarding.
    [Fact]
    public void TimedOutProbeProcessPreservesPartialModelDiagnosticsAsTransient()
    {
        // Arrange
        const string partial =
            """{"models":{"primary":{"status":"unknown","error":"claude_timeout","warnings":["slow window"]},"secondary":{"status":"ok"}}}""";
        var runner = new RecordingProcessRunner(
            new ProcessResult(-1, partial, "cleanup stalled", TimedOut: true));
        var source = new QuotaProbeProcessSource(runner);

        // Act
        var result = source.Execute(_root, ["mock-probe", "--json"], 30_000);

        // Assert
        var call = Assert.Single(runner.RunCalls);
        Assert.Equal("mock-probe", call.FileName);
        Assert.Equal(["--json"], call.Arguments);
        Assert.Equal(_root, call.WorkingDirectory);
        Assert.Equal(30_000, call.TimeoutMilliseconds);
        Assert.NotNull(result.Report);
        Assert.Equal("quota probe timed out", result.Error);
        Assert.True(result.TransientFailure);
        var primary = result.Report!.Models["primary"];
        Assert.Equal("unknown", primary.Status);
        Assert.Equal("claude_timeout", primary.Error);
        Assert.Equal(["slow window"], primary.Warnings);
        Assert.Equal("ok", result.Report.Models["secondary"].Status);
    }

    // Test kind: contract test for the external probe process adapter's
    // incomplete-capture translation with partial JSON output.
    [Fact]
    public void IncompleteProbeProcessPreservesPartialModelDiagnosticsAsTransient()
    {
        // Arrange
        const string partial =
            """{"models":{"primary":{"status":"unknown","error":"claude_timeout","warnings":["slow window"]},"secondary":{"status":"ok"}}}""";
        var runner = new RecordingProcessRunner(
            new ProcessResult(-1, partial, string.Empty, OutputIncomplete: true));
        var source = new QuotaProbeProcessSource(runner);

        // Act
        var result = source.Execute(_root, ["mock-probe", "--json"], 30_000);

        // Assert
        var call = Assert.Single(runner.RunCalls);
        Assert.Equal(30_000, call.TimeoutMilliseconds);
        Assert.NotNull(result.Report);
        Assert.Equal("quota probe output was incomplete", result.Error);
        Assert.True(result.TransientFailure);
        var primary = result.Report!.Models["primary"];
        Assert.Equal("unknown", primary.Status);
        Assert.Equal("claude_timeout", primary.Error);
        Assert.Equal(["slow window"], primary.Warnings);
        Assert.Equal("ok", result.Report.Models["secondary"].Status);
    }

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

    // Test kind: contract test for the external probe JSON adapter's transient
    // error detection and model diagnostic preservation.
    [Fact]
    public void ModelTimeoutErrorCodeIsTreatedAsTransient()
    {
        // Arrange
        const string report =
            """{"models":{"primary":{"status":"unknown","error":"claude_timeout","warnings":["slow window"]},"secondary":{"status":"ok"}}}""";
        var source = new QuotaProbeProcessSource(
            new RecordingProcessRunner(new ProcessResult(0, report, string.Empty)));

        // Act
        var result = source.Execute(_root, ["probe"], 1_000);

        // Assert
        Assert.Null(result.Error);
        Assert.True(result.TransientFailure);
        var primary = result.Report!.Models["primary"];
        Assert.Equal("unknown", primary.Status);
        Assert.Equal("claude_timeout", primary.Error);
        Assert.Equal(["slow window"], primary.Warnings);
    }

    // Test kind: contract test for the external probe JSON adapter's warning
    // code round-trip for a healthy model.
    [Fact]
    public void WarningCodesFromHealthyModelsRoundTripThroughTheProcessAdapter()
    {
        // Arrange
        const string report =
            """{"models":{"primary":{"status":"ok","warnings":["reset_unparsed_zero_usage"]}}}""";
        var source = new QuotaProbeProcessSource(
            new RecordingProcessRunner(new ProcessResult(0, report, string.Empty)));

        // Act
        var result = source.Execute(_root, ["probe"], 1_000);

        // Assert
        Assert.NotNull(result.Report);
        Assert.Null(result.Error);
        Assert.False(result.TransientFailure);
        var primary = result.Report!.Models["primary"];
        Assert.Equal("ok", primary.Status);
        Assert.Null(primary.Error);
        Assert.Equal(["reset_unparsed_zero_usage"], primary.Warnings);
    }

    // Test kind: contract test for the external probe process adapter's
    // timeout translation and command forwarding.
    [Fact]
    public void TimedOutProbeProcessReportsTimeoutAsTransient()
    {
        // Arrange
        var runner = new RecordingProcessRunner(
            new ProcessResult(-1, string.Empty, "killed", TimedOut: true));
        var source = new QuotaProbeProcessSource(runner);

        // Act
        var result = source.Execute(_root, ["mock-probe", "--json"], 45_000);

        // Assert
        var call = Assert.Single(runner.RunCalls);
        Assert.Equal("mock-probe", call.FileName);
        Assert.Equal(["--json"], call.Arguments);
        Assert.Equal(_root, call.WorkingDirectory);
        Assert.Equal(45_000, call.TimeoutMilliseconds);
        Assert.Null(result.Report);
        Assert.Equal("quota probe timed out", result.Error);
        Assert.True(result.TransientFailure);
    }

    // Test kind: contract test for the external probe JSON adapter's empty
    // model output contract.
    [Fact]
    public void EmptyModelsReportIsExplicitlyUnavailable()
    {
        // Arrange
        const string report = """{"models":{}}""";
        var source = new QuotaProbeProcessSource(
            new RecordingProcessRunner(new ProcessResult(0, report, string.Empty)));

        // Act
        var result = source.Execute(_root, ["probe"], 1_000);

        // Assert
        Assert.NotNull(result.Report);
        Assert.Empty(result.Report!.Models);
        Assert.Empty(result.Report.Errors);
        Assert.Equal("quota probe output has no models", result.Error);
        Assert.False(result.TransientFailure);
    }

    // Test kind: collaboration test through the process adapter, retry
    // command, planner, cache, and diagnostics ports. A retry entry with an
    // empty object or null value has no usable status or error, so the first
    // attempt's exact timeout diagnostics must survive.
    [Theory]
    [InlineData("{}")]
    [InlineData("null")]
    public void RetryWithEmptyOrNullModelEntryRetainsFirstAttemptTimeoutDiagnosticsThroughAdapter(
        string retryEntry)
    {
        // Arrange
        const string firstReport =
            """{"models":{"primary":{"status":"unknown","error":"claude_timeout","warnings":["slow window"]},"secondary":{"status":"ok"}}}""";
        var retryReport =
            "{\"models\":{\"primary\":" + retryEntry + ",\"secondary\":{\"status\":\"ok\"}}}";
        var runner = new RecordingProcessRunner()
            .Respond(new ProcessResult(0, firstReport, string.Empty))
            .Respond(new ProcessResult(0, retryReport, string.Empty));
        var cacheWriter = new FakeQuotaPlanCacheWriter();
        var diagnostics = new FakeQuotaDiagnosticsLog();
        var command = new FleetQuotaProbeCommand(
            TestClocks.Fixed("2026-12-08T00:00:00Z"),
            new TestMonotonicClock(),
            new FakeQuotaConfigReader(QuotaProbeTestData.ConfiguredConfig()),
            new QuotaProbeProcessSource(runner),
            new FakeQuotaPlanCacheReader(null),
            cacheWriter,
            diagnostics);

        // Act
        var plan = command.Execute(_root, refresh: true);

        // Assert
        Assert.Equal([30_000, 43_000], runner.RunCalls.Select(call => call.TimeoutMilliseconds));
        Assert.Equal(2, plan.ProbeAttempts);
        var primary = Assert.Single(plan.Smart, item => item.Family == "primary");
        Assert.Equal("unknown", primary.Status);
        Assert.Equal("claude_timeout", primary.Error);
        Assert.Equal(["slow window"], primary.Warnings);
        Assert.Contains("claude_timeout", plan.Reason, StringComparison.Ordinal);
        Assert.Same(plan, Assert.Single(cacheWriter.Written));
        var logged = Assert.Single(diagnostics.Entries);
        Assert.Same(plan, logged.Plan);
        Assert.Equal("claude_timeout", Assert.Single(logged.Plan.Smart, item => item.Family == "primary").Error);
        Assert.Equal(["slow window"], Assert.Single(logged.Plan.Smart, item => item.Family == "primary").Warnings);
    }

    // Test kind: collaboration test through the process adapter and retry
    // command. An unknown retry status without replacement error evidence is
    // inconclusive and must not erase the first attempt's exact timeout or
    // warnings.
    [Theory]
    [InlineData("""{"status":"unknown"}""")]
    [InlineData("""{"status":"unknown","warnings":["retry note"]}""")]
    public void RetryWithUnknownStatusWithoutErrorRetainsFirstAttemptTimeoutDiagnosticsThroughAdapter(
        string retryEntry)
    {
        // Arrange
        const string firstReport =
            """{"models":{"primary":{"status":"unknown","error":"claude_timeout","warnings":["slow window"]},"secondary":{"status":"ok"}}}""";
        var retryReport =
            "{\"models\":{\"primary\":" + retryEntry + ",\"secondary\":{\"status\":\"ok\"}}}";
        var runner = new RecordingProcessRunner()
            .Respond(new ProcessResult(0, firstReport, string.Empty))
            .Respond(new ProcessResult(0, retryReport, string.Empty));
        var cacheWriter = new FakeQuotaPlanCacheWriter();
        var diagnostics = new FakeQuotaDiagnosticsLog();
        var command = new FleetQuotaProbeCommand(
            TestClocks.Fixed("2026-12-08T00:00:00Z"),
            new TestMonotonicClock(),
            new FakeQuotaConfigReader(QuotaProbeTestData.ConfiguredConfig()),
            new QuotaProbeProcessSource(runner),
            new FakeQuotaPlanCacheReader(null),
            cacheWriter,
            diagnostics);

        // Act
        var plan = command.Execute(_root, refresh: true);

        // Assert
        Assert.Equal([30_000, 43_000], runner.RunCalls.Select(call => call.TimeoutMilliseconds));
        Assert.Equal(2, plan.ProbeAttempts);
        var primary = Assert.Single(plan.Smart, item => item.Family == "primary");
        Assert.Equal("unknown", primary.Status);
        Assert.Equal("claude_timeout", primary.Error);
        Assert.Equal(["slow window"], primary.Warnings);
        Assert.Contains("claude_timeout", plan.Reason, StringComparison.Ordinal);
        Assert.Same(plan, Assert.Single(cacheWriter.Written));
        var logged = Assert.Single(diagnostics.Entries);
        Assert.Same(plan, logged.Plan);
        Assert.Equal("claude_timeout", Assert.Single(logged.Plan.Smart, item => item.Family == "primary").Error);
        Assert.Equal(["slow window"], Assert.Single(logged.Plan.Smart, item => item.Family == "primary").Warnings);
    }

    // Test kind: collaboration test through the process adapter, retry
    // command, planner, cache, and diagnostics ports. Retry merging and plan
    // ranking share one strict status interpretation, so a status the planner
    // cannot resolve (for example whitespace or uppercase variants of ok) is
    // inconclusive and must preserve the first attempt's timeout diagnostics.
    [Theory]
    [InlineData(" OK ")]
    [InlineData("OK")]
    [InlineData(" ok ")]
    public void RetryWithStatusThePlannerCannotResolveRetainsFirstAttemptTimeoutDiagnosticsThroughAdapter(
        string retryStatus)
    {
        // Arrange
        const string firstReport =
            """{"models":{"primary":{"status":"unknown","error":"claude_timeout","warnings":["slow window"]},"secondary":{"status":"ok"}}}""";
        var retryReport = JsonSerializer.Serialize(new
        {
            models = new
            {
                primary = new { status = retryStatus },
                secondary = new { status = "ok" },
            },
        });
        var runner = new RecordingProcessRunner()
            .Respond(new ProcessResult(0, firstReport, string.Empty))
            .Respond(new ProcessResult(0, retryReport, string.Empty));
        var cacheWriter = new FakeQuotaPlanCacheWriter();
        var diagnostics = new FakeQuotaDiagnosticsLog();
        var command = new FleetQuotaProbeCommand(
            TestClocks.Fixed("2026-12-08T00:00:00Z"),
            new TestMonotonicClock(),
            new FakeQuotaConfigReader(QuotaProbeTestData.ConfiguredConfig()),
            new QuotaProbeProcessSource(runner),
            new FakeQuotaPlanCacheReader(null),
            cacheWriter,
            diagnostics);

        // Act
        var plan = command.Execute(_root, refresh: true);

        // Assert
        Assert.Equal([30_000, 43_000], runner.RunCalls.Select(call => call.TimeoutMilliseconds));
        Assert.Equal(2, plan.ProbeAttempts);
        var primary = Assert.Single(plan.Smart, item => item.Family == "primary");
        Assert.Equal("unknown", primary.Status);
        Assert.Equal("claude_timeout", primary.Error);
        Assert.Equal(["slow window"], primary.Warnings);
        Assert.Equal(["secondary"], plan.Healthy.Select(item => item.Family));
        Assert.Equal(["secondary"], FleetQuota.PickReviewers(plan, 1).Select(item => item.Family));
        Assert.Contains("claude_timeout", plan.Reason, StringComparison.Ordinal);
        Assert.Same(plan, Assert.Single(cacheWriter.Written));
        var logged = Assert.Single(diagnostics.Entries);
        Assert.Same(plan, logged.Plan);
        Assert.Equal("claude_timeout", Assert.Single(logged.Plan.Smart, item => item.Family == "primary").Error);
        Assert.Equal(["slow window"], Assert.Single(logged.Plan.Smart, item => item.Family == "primary").Warnings);
    }

    // Test kind: collaboration test through the process adapter, retry
    // command, planner, cache, and diagnostics ports. A retry status of error
    // without a replacement error code or warnings is inconclusive and must
    // not overwrite the first attempt's exact timeout diagnostics.
    [Fact]
    public void RetryWithStatusErrorWithoutReplacementErrorRetainsFirstAttemptTimeoutDiagnosticsThroughAdapter()
    {
        // Arrange
        const string firstReport =
            """{"models":{"primary":{"status":"unknown","error":"claude_timeout","warnings":["slow window"]},"secondary":{"status":"ok"}}}""";
        const string retryReport =
            """{"models":{"primary":{"status":"error"},"secondary":{"status":"ok"}}}""";
        var runner = new RecordingProcessRunner()
            .Respond(new ProcessResult(0, firstReport, string.Empty))
            .Respond(new ProcessResult(0, retryReport, string.Empty));
        var cacheWriter = new FakeQuotaPlanCacheWriter();
        var diagnostics = new FakeQuotaDiagnosticsLog();
        var command = new FleetQuotaProbeCommand(
            TestClocks.Fixed("2026-12-08T00:00:00Z"),
            new TestMonotonicClock(),
            new FakeQuotaConfigReader(QuotaProbeTestData.ConfiguredConfig()),
            new QuotaProbeProcessSource(runner),
            new FakeQuotaPlanCacheReader(null),
            cacheWriter,
            diagnostics);

        // Act
        var plan = command.Execute(_root, refresh: true);

        // Assert
        Assert.Equal([30_000, 43_000], runner.RunCalls.Select(call => call.TimeoutMilliseconds));
        Assert.Equal(2, plan.ProbeAttempts);
        var primary = Assert.Single(plan.Smart, item => item.Family == "primary");
        Assert.Equal("unknown", primary.Status);
        Assert.Equal("claude_timeout", primary.Error);
        Assert.Equal(["slow window"], primary.Warnings);
        Assert.Contains("claude_timeout", plan.Reason, StringComparison.Ordinal);
        var written = Assert.Single(cacheWriter.Written);
        Assert.Same(plan, written);
        var writtenJson = JsonSerializer.Serialize(written, FleetJson.Options);
        Assert.Contains("claude_timeout", writtenJson, StringComparison.Ordinal);
        Assert.Contains("slow window", writtenJson, StringComparison.Ordinal);
        var logged = Assert.Single(diagnostics.Entries);
        Assert.Same(plan, logged.Plan);
        Assert.Equal(2, logged.Attempts);
        var loggedPrimary = Assert.Single(logged.Plan.Smart, item => item.Family == "primary");
        Assert.Equal("claude_timeout", loggedPrimary.Error);
        Assert.Equal(["slow window"], loggedPrimary.Warnings);
    }

    // Test kind: collaboration test through the process adapter, retry
    // command, planner, cache, and diagnostics ports. A warning-only first
    // snapshot must survive an empty retry entry.
    [Fact]
    public void RetryWithEmptyModelEntryRetainsWarningOnlyFirstAttemptDiagnosticsThroughAdapter()
    {
        // Arrange
        const string firstReport =
            """{"models":{"primary":{"warnings":["slow window"]},"secondary":{"status":"ok"}}}""";
        const string retryReport =
            """{"models":{"primary":{},"secondary":{"status":"ok"}}}""";
        var runner = new RecordingProcessRunner()
            .Respond(new ProcessResult(-1, firstReport, string.Empty, TimedOut: true))
            .Respond(new ProcessResult(0, retryReport, string.Empty));
        var cacheWriter = new FakeQuotaPlanCacheWriter();
        var diagnostics = new FakeQuotaDiagnosticsLog();
        var command = new FleetQuotaProbeCommand(
            TestClocks.Fixed("2026-12-08T00:00:00Z"),
            new TestMonotonicClock(),
            new FakeQuotaConfigReader(QuotaProbeTestData.ConfiguredConfig()),
            new QuotaProbeProcessSource(runner),
            new FakeQuotaPlanCacheReader(null),
            cacheWriter,
            diagnostics);

        // Act
        var plan = command.Execute(_root, refresh: true);

        // Assert
        Assert.Equal([30_000, 43_000], runner.RunCalls.Select(call => call.TimeoutMilliseconds));
        Assert.Equal(2, plan.ProbeAttempts);
        var primary = Assert.Single(plan.Smart, item => item.Family == "primary");
        Assert.Equal("unknown", primary.Status);
        Assert.Null(primary.Error);
        Assert.Equal(["slow window"], primary.Warnings);
        Assert.Equal(["secondary"], plan.Healthy.Select(item => item.Family));
        Assert.Null(plan.Reason);
        var written = Assert.Single(cacheWriter.Written);
        Assert.Same(plan, written);
        var writtenJson = JsonSerializer.Serialize(written, FleetJson.Options);
        Assert.Contains("slow window", writtenJson, StringComparison.Ordinal);
        var logged = Assert.Single(diagnostics.Entries);
        Assert.Same(plan, logged.Plan);
        Assert.Equal(["slow window"], Assert.Single(logged.Plan.Smart, item => item.Family == "primary").Warnings);
    }

    // Test kind: collaboration test through the process adapter, retry
    // command, and reviewer selection. A status-only retry error must retain a
    // healthy mapped primary from the first attempt.
    [Fact]
    public void RetryWithStatusErrorWithoutReplacementErrorRetainsHealthyPrimaryThroughAdapter()
    {
        // Arrange
        const string firstReport =
            """{"models":{"primary":{"status":"ok"},"secondary":{"status":"unknown","error":"claude_timeout"}}}""";
        const string retryReport =
            """{"models":{"primary":{"status":"error"},"secondary":{"status":"ok"}}}""";
        var runner = new RecordingProcessRunner()
            .Respond(new ProcessResult(0, firstReport, string.Empty))
            .Respond(new ProcessResult(0, retryReport, string.Empty));
        var command = new FleetQuotaProbeCommand(
            TestClocks.Fixed("2026-12-08T00:00:00Z"),
            new TestMonotonicClock(),
            new FakeQuotaConfigReader(QuotaProbeTestData.ConfiguredConfig()),
            new QuotaProbeProcessSource(runner),
            new FakeQuotaPlanCacheReader(null),
            new FakeQuotaPlanCacheWriter(),
            new FakeQuotaDiagnosticsLog());

        // Act
        var plan = command.Execute(_root, refresh: true);

        // Assert
        var primary = Assert.Single(plan.Smart, item => item.Family == "primary");
        Assert.Equal("ok", primary.Status);
        Assert.Null(primary.Error);
        Assert.Equal(["primary", "secondary"], plan.Healthy.Select(item => item.Family));
        Assert.Equal(["primary"], FleetQuota.PickReviewers(plan, 1).Select(item => item.Family));
    }

    // Test kind: collaboration test through the process adapter and retry
    // command. A retry with a replacement error code remains authoritative.
    [Fact]
    public void RetryWithReplacementErrorUpdatesPrimaryDiagnosticsThroughAdapter()
    {
        // Arrange
        const string firstReport =
            """{"models":{"primary":{"status":"unknown","error":"claude_timeout","warnings":["slow window"]},"secondary":{"status":"ok"}}}""";
        const string retryReport =
            """{"models":{"primary":{"status":"error","error":"ocx_timeout","warnings":["retry note"]},"secondary":{"status":"ok"}}}""";
        var runner = new RecordingProcessRunner()
            .Respond(new ProcessResult(0, firstReport, string.Empty))
            .Respond(new ProcessResult(0, retryReport, string.Empty));
        var command = new FleetQuotaProbeCommand(
            TestClocks.Fixed("2026-12-08T00:00:00Z"),
            new TestMonotonicClock(),
            new FakeQuotaConfigReader(QuotaProbeTestData.ConfiguredConfig()),
            new QuotaProbeProcessSource(runner),
            new FakeQuotaPlanCacheReader(null),
            new FakeQuotaPlanCacheWriter(),
            new FakeQuotaDiagnosticsLog());

        // Act
        var plan = command.Execute(_root, refresh: true);

        // Assert
        var primary = Assert.Single(plan.Smart, item => item.Family == "primary");
        Assert.Equal("error", primary.Status);
        Assert.Equal("ocx_timeout", primary.Error);
        Assert.Equal(["retry note"], primary.Warnings);
        Assert.Contains("ocx_timeout", plan.Reason, StringComparison.Ordinal);
        Assert.DoesNotContain("claude_timeout", plan.Reason, StringComparison.Ordinal);
    }

    // Test kind: collaboration test through the process adapter, retry
    // command, and reviewer selection. Healthy low and exhausted retry statuses
    // remain authoritative resolving evidence.
    [Theory]
    [InlineData("low", true)]
    [InlineData("exhausted", false)]
    public void RetryWithResolvingStatusUpdatesPrimaryThroughAdapter(string status, bool remainsSelectable)
    {
        // Arrange
        const string firstReport =
            """{"models":{"primary":{"status":"unknown","error":"claude_timeout","warnings":["slow window"]},"secondary":{"status":"ok"}}}""";
        var retryReport =
            """{"models":{"primary":{"status":"__STATUS__"},"secondary":{"status":"ok"}}}"""
                .Replace("__STATUS__", status, StringComparison.Ordinal);
        var runner = new RecordingProcessRunner()
            .Respond(new ProcessResult(0, firstReport, string.Empty))
            .Respond(new ProcessResult(0, retryReport, string.Empty));
        var command = new FleetQuotaProbeCommand(
            TestClocks.Fixed("2026-12-08T00:00:00Z"),
            new TestMonotonicClock(),
            new FakeQuotaConfigReader(QuotaProbeTestData.ConfiguredConfig()),
            new QuotaProbeProcessSource(runner),
            new FakeQuotaPlanCacheReader(null),
            new FakeQuotaPlanCacheWriter(),
            new FakeQuotaDiagnosticsLog());

        // Act
        var plan = command.Execute(_root, refresh: true);

        // Assert
        var primary = plan.Smart.SingleOrDefault(item => item.Family == "primary");
        if (remainsSelectable)
        {
            Assert.NotNull(primary);
            Assert.Equal(status, primary.Status);
            Assert.Null(primary.Error);
            Assert.Empty(primary.Warnings);
            Assert.Contains(primary, plan.Healthy);
        }
        else
        {
            Assert.Null(primary);
            Assert.Equal(["secondary"], plan.Smart.Select(item => item.Family));
            Assert.Equal(["secondary"], plan.Healthy.Select(item => item.Family));
        }
    }

    // Test kind: collaboration test through the process adapter, retry
    // command, and reviewer selection. An unknown retry status without error
    // must not erase a healthy mapped primary from the first attempt.
    [Fact]
    public void RetryWithUnknownStatusWithoutErrorRetainsHealthyPrimaryThroughAdapter()
    {
        // Arrange
        const string firstReport =
            """{"models":{"primary":{"status":"ok"},"secondary":{"status":"unknown","error":"claude_timeout"}}}""";
        const string retryReport =
            """{"models":{"primary":{"status":"unknown"},"secondary":{"status":"ok"}}}""";
        var runner = new RecordingProcessRunner()
            .Respond(new ProcessResult(0, firstReport, string.Empty))
            .Respond(new ProcessResult(0, retryReport, string.Empty));
        var command = new FleetQuotaProbeCommand(
            TestClocks.Fixed("2026-12-08T00:00:00Z"),
            new TestMonotonicClock(),
            new FakeQuotaConfigReader(QuotaProbeTestData.ConfiguredConfig()),
            new QuotaProbeProcessSource(runner),
            new FakeQuotaPlanCacheReader(null),
            new FakeQuotaPlanCacheWriter(),
            new FakeQuotaDiagnosticsLog());

        // Act
        var plan = command.Execute(_root, refresh: true);

        // Assert
        var primary = Assert.Single(plan.Smart, item => item.Family == "primary");
        Assert.Equal("ok", primary.Status);
        Assert.Null(primary.Error);
        Assert.Equal(["primary", "secondary"], plan.Healthy.Select(item => item.Family));
        Assert.Equal(["primary"], FleetQuota.PickReviewers(plan, 1).Select(item => item.Family));
    }

    // Test kind: collaboration test through the process adapter and retry
    // command. First-attempt evidence whose error is usable without a status
    // must still replace an empty retry entry.
    [Fact]
    public void RetryWithEmptyModelEntryRetainsErrorOnlyFirstAttemptDiagnosticsThroughAdapter()
    {
        // Arrange
        const string firstReport =
            """{"models":{"primary":{"error":"claude_timeout","warnings":["slow window"]},"secondary":{"status":"ok"}}}""";
        const string retryReport =
            """{"models":{"primary":{},"secondary":{"status":"ok"}}}""";
        var runner = new RecordingProcessRunner()
            .Respond(new ProcessResult(0, firstReport, string.Empty))
            .Respond(new ProcessResult(0, retryReport, string.Empty));
        var command = new FleetQuotaProbeCommand(
            TestClocks.Fixed("2026-12-08T00:00:00Z"),
            new TestMonotonicClock(),
            new FakeQuotaConfigReader(QuotaProbeTestData.ConfiguredConfig()),
            new QuotaProbeProcessSource(runner),
            new FakeQuotaPlanCacheReader(null),
            new FakeQuotaPlanCacheWriter(),
            new FakeQuotaDiagnosticsLog());

        // Act
        var plan = command.Execute(_root, refresh: true);

        // Assert
        var primary = Assert.Single(plan.Smart, item => item.Family == "primary");
        Assert.Equal("unknown", primary.Status);
        Assert.Equal("claude_timeout", primary.Error);
        Assert.Equal(["slow window"], primary.Warnings);
    }

    // Test kind: collaboration test through the process adapter, retry
    // command, and reviewer selection. An empty or null retry entry must not
    // erase a healthy mapped primary from the first attempt.
    [Theory]
    [InlineData("{}")]
    [InlineData("null")]
    public void RetryWithEmptyOrNullModelEntryRetainsHealthyPrimaryThroughAdapter(string retryEntry)
    {
        // Arrange
        const string firstReport =
            """{"models":{"primary":{"status":"ok"},"secondary":{"status":"unknown","error":"claude_timeout"}}}""";
        var retryReport =
            "{\"models\":{\"primary\":" + retryEntry + ",\"secondary\":{\"status\":\"ok\"}}}";
        var runner = new RecordingProcessRunner()
            .Respond(new ProcessResult(0, firstReport, string.Empty))
            .Respond(new ProcessResult(0, retryReport, string.Empty));
        var command = new FleetQuotaProbeCommand(
            TestClocks.Fixed("2026-12-08T00:00:00Z"),
            new TestMonotonicClock(),
            new FakeQuotaConfigReader(QuotaProbeTestData.ConfiguredConfig()),
            new QuotaProbeProcessSource(runner),
            new FakeQuotaPlanCacheReader(null),
            new FakeQuotaPlanCacheWriter(),
            new FakeQuotaDiagnosticsLog());

        // Act
        var plan = command.Execute(_root, refresh: true);

        // Assert
        Assert.Equal(["primary", "secondary"], plan.Healthy.Select(item => item.Family));
        Assert.Equal(["primary"], FleetQuota.PickReviewers(plan, 1).Select(item => item.Family));
        Assert.Null(Assert.Single(plan.Smart, item => item.Family == "primary").Error);
    }

    // Test kind: collaboration test through the process adapter when both
    // attempts report an unusable entry for a model; the retry entry remains
    // present and the healthy sibling still ranks first.
    [Fact]
    public void RetryWithUnusableEntryForEmptyFirstSnapshotKeepsModelEntryThroughAdapter()
    {
        // Arrange
        const string firstReport =
            """{"models":{"primary":{},"secondary":{"status":"ok"}}}""";
        const string retryReport =
            """{"models":{"primary":{},"secondary":{"status":"ok"}}}""";
        var runner = new RecordingProcessRunner()
            .Respond(new ProcessResult(-1, firstReport, string.Empty, TimedOut: true))
            .Respond(new ProcessResult(0, retryReport, string.Empty));
        var command = new FleetQuotaProbeCommand(
            TestClocks.Fixed("2026-12-08T00:00:00Z"),
            new TestMonotonicClock(),
            new FakeQuotaConfigReader(QuotaProbeTestData.ConfiguredConfig()),
            new QuotaProbeProcessSource(runner),
            new FakeQuotaPlanCacheReader(null),
            new FakeQuotaPlanCacheWriter(),
            new FakeQuotaDiagnosticsLog());

        // Act
        var plan = command.Execute(_root, refresh: true);

        // Assert
        Assert.Contains(plan.Smart, item => item.Family == "secondary");
        var primary = Assert.Single(plan.Smart, item => item.Family == "primary");
        Assert.Equal("unknown", primary.Status);
        Assert.Null(primary.Error);
        Assert.Equal(["secondary"], plan.Healthy.Select(item => item.Family));
    }

    // Test kind: state-based unit test of planner status and error normalization.
    [Fact]
    public void PlannerNormalizesWhitespaceModelErrorAndSkipsExhaustedSecondary()
    {
        // Arrange
        var report = QuotaProbeTestData.Report(
            ("primary", new QuotaProbeModelSnapshot("ok", "   ", [])),
            ("secondary", new QuotaProbeModelSnapshot("exhausted", null, [])));

        // Act
        var plan = QuotaPlanBuilder.BuildPlan(
            QuotaProbeTestData.ConfiguredConfig(),
            TestClocks.Fixed("2026-12-08T00:00:00Z"),
            report,
            null,
            1);

        // Assert
        var primary = Assert.Single(plan.Smart);
        Assert.Equal("primary", primary.Family);
        Assert.Null(primary.Error);
        Assert.Empty(primary.Warnings);
        Assert.True(plan.ProbeOk);
        Assert.Null(plan.ProbeError);
        Assert.Null(plan.Reason);
        Assert.Equal(1, plan.ProbeAttempts);
    }

    // Test kind: collaboration test between the probe command and its owned
    // probe, clock, cache, and diagnostics ports.
    [Fact]
    public void FirstTimedOutAttemptWithoutReportRetriesAndUsesSecondReport()
    {
        // Arrange
        var clock = TestClocks.Fixed("2026-12-08T00:00:00Z");
        var configs = new FakeQuotaConfigReader(QuotaProbeTestData.ConfiguredConfig());
        var probe = new FakeQuotaProbeSource(
            QuotaProbeTestData.TimedOutExecution(),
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
        Assert.All(probe.Commands, item => Assert.Equal(["mock-probe"], item));
        Assert.Equal(2, plan.ProbeAttempts);
        Assert.True(plan.ProbeOk);
        Assert.Null(plan.ProbeError);
        Assert.Equal(["primary", "secondary"], plan.Healthy.Select(item => item.Family));
        Assert.Same(plan, Assert.Single(cacheWriter.Written));
        var entry = Assert.Single(diagnostics.Entries);
        Assert.Same(plan, entry.Plan);
        Assert.Equal(2, entry.Attempts);
        Assert.Empty(cacheReader.Reads);
    }

    // Test kind: collaboration test between the probe command and its owned
    // probe, clock, cache, and diagnostics ports.
    [Fact]
    public void RetryWithoutReportKeepsFirstReportDiagnosticsAndRecordsBothAttempts()
    {
        // Arrange
        var clock = TestClocks.Fixed("2026-12-08T00:00:00Z");
        var configs = new FakeQuotaConfigReader(QuotaProbeTestData.ConfiguredConfig());
        var probe = new FakeQuotaProbeSource(
            QuotaProbeTestData.TransientTimeoutExecution(),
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
        Assert.Equal(2, plan.ProbeAttempts);
        Assert.Contains("claude_timeout", plan.Reason, StringComparison.Ordinal);
        var primary = Assert.Single(plan.Smart, item => item.Family == "primary");
        Assert.Equal("claude_timeout", primary.Error);
        Assert.Equal(["slow window"], primary.Warnings);
        Assert.Null(plan.ProbeError);
        Assert.Same(plan, Assert.Single(cacheWriter.Written));
        var entry = Assert.Single(diagnostics.Entries);
        Assert.Same(plan, entry.Plan);
        Assert.Equal(2, entry.Attempts);
    }

    // Test kind: collaboration test between the probe command, the injected
    // monotonic deadline, and its owned probe, cache, and diagnostics ports.
    [Fact]
    public void ExhaustedSharedDeadlineSkipsTheRetry()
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
        Assert.Same(plan, Assert.Single(cacheWriter.Written));
        var entry = Assert.Single(diagnostics.Entries);
        Assert.Same(plan, entry.Plan);
        Assert.Equal(1, entry.Attempts);
    }

    // Test kind: collaboration test between the probe command, the injected
    // monotonic deadline, and its owned probe, cache, and diagnostics ports.
    [Fact]
    public void PartialElapsedBudgetCapsTheSingleRetryTimeout()
    {
        // Arrange
        var clock = TestClocks.Fixed("2026-12-08T00:00:00Z");
        var monotonic = new TestMonotonicClock();
        var configs = new FakeQuotaConfigReader(QuotaProbeTestData.ConfiguredConfig());
        var probe = new FakeQuotaProbeSource(
            QuotaProbeTestData.TransientTimeoutExecution(),
            QuotaProbeTestData.HealthyExecution())
        {
            OnExecute = _ => monotonic.Advance(TimeSpan.FromSeconds(10)),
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
        Assert.Equal([30_000, 33_000], probe.Timeouts);
        Assert.Equal(2, plan.ProbeAttempts);
        Assert.True(plan.ProbeOk);
        Assert.Equal(["primary", "secondary"], plan.Healthy.Select(item => item.Family));
        Assert.Null(plan.Reason);
        Assert.Same(plan, Assert.Single(cacheWriter.Written));
        var entry = Assert.Single(diagnostics.Entries);
        Assert.Same(plan, entry.Plan);
        Assert.Equal(2, entry.Attempts);
    }

    // Test kind: contract test at the cache adapter's owned filesystem port.
    [Fact]
    public void CacheReadReturnsNullWhenTheFilesystemThrowsAnIOException()
    {
        // Arrange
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

    // Test kind: collaboration test between the cached quota query and its
    // owned configuration and cache read ports.
    [Fact]
    public void CachedQuerySerializesProbeAttemptsAndConfigDiagnostics()
    {
        // Arrange
        const string reason =
            "quota_status_keys.primary 'primary' is not emitted by the quota probe (emitted models: alpha)";
        var configs = new FakeQuotaConfigReader(QuotaProbeTestData.ConfiguredConfig());
        var cached = new QuotaPlan
        {
            GeneratedAt = "2026-12-08T00:00:00Z",
            ProbeOk = true,
            ProbeAttempts = 1,
            Reason = reason,
            ConfigErrors = [reason],
            Smart =
            [
                new ReviewerChoice
                {
                    Family = "primary",
                    Model = "primary-model",
                    Status = "unknown",
                    Rank = 1,
                    Error = "probe_auth_failed",
                    Warnings = ["kept warning"],
                },
            ],
        };
        var cacheReader = new FakeQuotaPlanCacheReader(cached);
        var query = new FleetQuotaQuery(
            TestClocks.Fixed("2026-12-08T00:00:00Z"),
            configs,
            cacheReader);

        // Act
        var plan = query.Execute(QuotaProbeTestData.Root);

        // Assert
        Assert.True(plan.Cached);
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(plan, FleetJson.Options));
        Assert.Equal(1, json.RootElement.GetProperty("probe_attempts").GetInt32());
        Assert.Contains(
            json.RootElement.GetProperty("config_errors").EnumerateArray().Select(item => item.GetString()),
            item => item is not null && item.Contains("quota_status_keys.primary", StringComparison.Ordinal));
        var reasonJson = json.RootElement.GetProperty("reason").GetString();
        Assert.NotNull(reasonJson);
        Assert.Contains("quota_status_keys.primary", reasonJson, StringComparison.Ordinal);
        var primary = Assert.Single(
            json.RootElement.GetProperty("smart").EnumerateArray(),
            item => item.GetProperty("family").GetString() == "primary");
        Assert.Equal("probe_auth_failed", primary.GetProperty("error").GetString());
        Assert.Equal("kept warning", Assert.Single(primary.GetProperty("warnings").EnumerateArray()).GetString());
        Assert.Equal([QuotaProbeTestData.Root], cacheReader.Reads);
        Assert.Equal([QuotaProbeTestData.Root], configs.Loads);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}
