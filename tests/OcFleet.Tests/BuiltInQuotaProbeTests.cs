using OcFleet.Core;

namespace OcFleet.Tests;

/// <summary>
/// Coverage for the built-in model-list quota probe: the adapter contract
/// against a fake process runner, planner mapping by model ID, and the probe
/// command's request construction, caching, retry, and fallback collaboration.
/// </summary>
public sealed class BuiltInQuotaProbeTests
{
    private const string Root = "/repo";

    private static readonly QuotaProbeRequest Request = new(
        [FleetConfig.BuiltInQuotaProbe],
        "agent-cli",
        ["primary-model", "secondary-model"]);

    // Test kind: contract test for the model-listing process adapter.
    [Fact]
    public void ListedModelsAreEligibleAndUnlistedModelsAreExcluded()
    {
        // Arrange
        var runner = new RecordingProcessRunner(
            new ProcessResult(0, "  primary-model \r\nprimary-model-extra\nother\n", string.Empty));
        var source = new QuotaProbeProcessSource(runner);

        // Act
        var result = source.Execute(Root, Request, 1_000);

        // Assert
        var call = Assert.Single(runner.RunCalls);
        Assert.Equal("agent-cli", call.FileName);
        Assert.Equal(["models"], call.Arguments);
        Assert.Equal(Root, call.WorkingDirectory);
        Assert.Equal(1_000, call.TimeoutMilliseconds);
        Assert.Null(result.Error);
        Assert.False(result.TransientFailure);
        Assert.True(result.Report!.KeyedByModelId);
        Assert.Equal("ok", result.Report.Models["primary-model"].Status);
        Assert.Equal("unlisted", result.Report.Models["secondary-model"].Status);
    }

    // Test kind: contract test for the model-listing process adapter.
    [Fact]
    public void EmptyListingIsExplicitlyUnavailable()
    {
        // Arrange
        var source = new QuotaProbeProcessSource(
            new RecordingProcessRunner(new ProcessResult(0, " \n", string.Empty)));

        // Act
        var result = source.Execute(Root, Request, 1_000);

        // Assert
        Assert.Equal("quota probe output has no models", result.Error);
        Assert.All(result.Report!.Models.Values, model => Assert.Equal("unlisted", model.Status));
    }

    // Test kind: contract test for the model-listing process adapter.
    [Fact]
    public void TimeoutNeverYieldsAReportFromPartialOutput()
    {
        // Arrange
        var source = new QuotaProbeProcessSource(
            new RecordingProcessRunner(new ProcessResult(-1, "primary-model\n", "killed", TimedOut: true)));

        // Act
        var result = source.Execute(Root, Request, 1_000);

        // Assert
        Assert.Null(result.Report);
        Assert.Equal("quota probe timed out", result.Error);
        Assert.True(result.TransientFailure);
    }

    // Test kind: contract test for the model-listing process adapter.
    [Fact]
    public void NonZeroExitNeverYieldsAReportFromPartialOutput()
    {
        // Arrange
        var source = new QuotaProbeProcessSource(
            new RecordingProcessRunner(new ProcessResult(3, "primary-model\n", "boom")));

        // Act
        var result = source.Execute(Root, Request, 1_000);

        // Assert
        Assert.Null(result.Report);
        Assert.Equal("quota probe exited 3", result.Error);
        Assert.False(result.TransientFailure);
    }

    // Test kind: contract test for the model-listing process adapter.
    [Fact]
    public void LaunchFailureIsReportedWithoutAReport()
    {
        // Arrange
        var source = new QuotaProbeProcessSource(new ThrowingProcessRunner());

        // Act
        var result = source.Execute(Root, Request, 1_000);

        // Assert
        Assert.Null(result.Report);
        Assert.Equal("quota probe failed: cannot launch", result.Error);
        Assert.False(result.TransientFailure);
    }

    // Test kind: state-based unit test of request classification.
    [Theory]
    [InlineData("builtin", true)]
    [InlineData("Builtin", false)]
    [InlineData("probe", false)]
    public void OnlyTheReservedSingleElementSelectsTheBuiltInProbe(string element, bool expected)
    {
        // Arrange
        var request = QuotaProbeRequest.Custom([element]);

        // Act
        var builtIn = request.IsBuiltIn;

        // Assert
        Assert.Equal(expected, builtIn);
    }

    // Test kind: state-based unit test of planner mapping by model ID,
    // independent of quota_status_keys.
    [Fact]
    public void PlannerMapsBuiltInResultsByModelIdAndExcludesUnlistedModels()
    {
        // Arrange
        var config = QuotaProbeTestData.ConfiguredConfig();
        config.QuotaStatusKeys = new QuotaStatusKeys { Primary = "ignored", Secondary = "ignored" };
        var report = new QuotaProbeReport(
            new Dictionary<string, QuotaProbeModelSnapshot>(StringComparer.Ordinal)
            {
                ["primary-model"] = new("ok", null, []),
                ["secondary-model"] = new("unlisted", null, []),
            },
            [],
            KeyedByModelId: true);

        // Act
        var plan = QuotaPlanBuilder.BuildPlan(config, TestClocks.Fixed("2026-12-08T00:00:00Z"), report, null, 1);

        // Assert
        Assert.Equal(["primary"], plan.Healthy.Select(item => item.Family));
        Assert.Equal(["primary"], plan.Smart.Select(item => item.Family));
        Assert.Equal("fallback-model", plan.Fallback!.Model);
        Assert.Empty(plan.ConfigErrors);
        Assert.True(plan.ProbeOk);
    }

    // Test kind: state-based unit test of planner behavior for custom probes:
    // an "unlisted" status from a custom probe keeps its prior rank-1 meaning.
    [Fact]
    public void PlannerKeepsACustomProbeUnlistedStatusAsADegradedCandidate()
    {
        // Arrange
        var config = QuotaProbeTestData.ConfiguredConfig();
        var report = QuotaProbeTestData.Report(
            ("primary", new QuotaProbeModelSnapshot("unlisted", null, [])),
            ("secondary", new QuotaProbeModelSnapshot("ok", null, [])));

        // Act
        var plan = QuotaPlanBuilder.BuildPlan(config, TestClocks.Fixed("2026-12-08T00:00:00Z"), report, null, 1);

        // Assert
        var primary = Assert.Single(plan.Smart, item => item.Family == "primary");
        Assert.Equal(1, primary.Rank);
        Assert.Equal("unlisted", primary.Status);
    }

    // Test kind: state-based unit test of planner reporting for an incomplete report.
    [Fact]
    public void PlannerReportsAModelMissingFromAByModelIdReport()
    {
        // Arrange
        var report = new QuotaProbeReport(
            new Dictionary<string, QuotaProbeModelSnapshot>(StringComparer.Ordinal),
            [],
            KeyedByModelId: true);

        // Act
        var plan = QuotaPlanBuilder.BuildPlan(
            QuotaProbeTestData.ConfiguredConfig(),
            TestClocks.Fixed("2026-12-08T00:00:00Z"),
            report,
            null,
            1);

        // Assert
        Assert.Equal(
            [
                "primary reviewer model is not reported by the quota probe",
                "secondary reviewer model is not reported by the quota probe",
            ],
            plan.ConfigErrors);
    }

    // Test kind: collaboration test between the probe command and the probe port.
    [Fact]
    public void CommandPassesTheBuiltInRequestWithExecutableAndReviewerIds()
    {
        // Arrange
        var config = QuotaProbeTestData.ConfiguredConfig();
        config.QuotaProbe = [FleetConfig.BuiltInQuotaProbe];
        config.OpencodeBin = "agent-cli";
        config.ReviewModels.Secondary = config.ReviewModels.Primary;
        var probe = new FakeQuotaProbeSource(QuotaProbeTestData.HealthyExecution());
        var command = NewCommand(config, probe);

        // Act
        command.Execute(Root, refresh: true);

        // Assert
        var request = Assert.Single(probe.Commands);
        Assert.True(request.IsBuiltIn);
        Assert.Equal("agent-cli", request.Executable);
        Assert.Equal(["primary-model"], request.ModelIds);
    }

    // Test kind: collaboration test for timeout retry and fallback with the built-in probe.
    [Fact]
    public void TimeoutRetriesOnceThenKeepsTheFallbackAsReserve()
    {
        // Arrange
        var config = QuotaProbeTestData.ConfiguredConfig();
        config.QuotaProbe = [FleetConfig.BuiltInQuotaProbe];
        var probe = new FakeQuotaProbeSource(
            QuotaProbeTestData.TimedOutExecution(),
            QuotaProbeTestData.TimedOutExecution());
        var command = NewCommand(config, probe);

        // Act
        var plan = command.Execute(Root, refresh: true);

        // Assert
        Assert.Equal(2, probe.Commands.Count);
        Assert.False(plan.ProbeOk);
        Assert.Empty(plan.Healthy);
        Assert.Equal("fallback-model", plan.Fallback!.Model);
    }

    // Test kind: collaboration test for the cache fast path with the built-in probe.
    [Fact]
    public void FreshCachedPlanSkipsTheProbe()
    {
        // Arrange
        var config = QuotaProbeTestData.ConfiguredConfig();
        config.QuotaProbe = [FleetConfig.BuiltInQuotaProbe];
        var clock = TestClocks.Fixed("2026-12-08T00:00:00Z");
        var cached = QuotaPlanBuilder.BuildPlan(config, clock, null, "earlier", 1);
        var probe = new FakeQuotaProbeSource();
        var command = new FleetQuotaProbeCommand(
            clock,
            new FakeQuotaConfigReader(config),
            probe,
            new FakeQuotaPlanCacheReader(cached),
            new FakeQuotaPlanCacheWriter(),
            new FakeQuotaDiagnosticsLog());

        // Act
        var plan = command.Execute(Root);

        // Assert
        Assert.True(plan.Cached);
        Assert.Empty(probe.Commands);
    }

    // Test kind: state-based unit test of the default configuration.
    [Fact]
    public void AbsentConfigFileDefaultsToTheBuiltInProbe()
    {
        // Arrange
        var missing = Path.Combine(Path.GetTempPath(), $"fleet-absent-{Guid.NewGuid():N}");

        // Act
        var config = FleetConfig.Load(missing, TestFiles.FileSystem);

        // Assert
        Assert.Equal([FleetConfig.BuiltInQuotaProbe], config.QuotaProbe);
    }

    // Test kind: state-based guardrail that retired interpreter invocations
    // do not return to product code, the example configuration, or docs.
    [Fact]
    public void ProductCodeExampleConfigAndDocsDoNotInvokeTheRetiredInterpreter()
    {
        // Arrange
        var repository = RepositoryRoot();
        var files = new[]
            {
                Path.Combine(repository, "config", "fleet.example.json"),
                Path.Combine(repository, "README.md"),
            }
            .Concat(Directory.EnumerateFiles(Path.Combine(repository, "docs"), "*.md"))
            .Concat(Directory.EnumerateFiles(Path.Combine(repository, "src", "OcFleet.Core"), "*.cs"))
            .ToArray();
        var retired = new[] { "FLEET_" + "PYTHON", "python" + "3 " };

        // Act
        var offenders = files
            .Where(file => retired.Any(token => File.ReadAllText(file).Contains(token, StringComparison.Ordinal)))
            .ToArray();

        // Assert
        Assert.Empty(offenders);
    }

    private static FleetQuotaProbeCommand NewCommand(FleetConfig config, FakeQuotaProbeSource probe) => new(
        TestClocks.Fixed("2026-12-08T00:00:00Z"),
        new FakeQuotaConfigReader(config),
        probe,
        new FakeQuotaPlanCacheReader(null),
        new FakeQuotaPlanCacheWriter(),
        new FakeQuotaDiagnosticsLog());

    private static string RepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory);
             directory is not null;
             directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "OcFleet.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException("cannot find the repository root");
    }

    private sealed class ThrowingProcessRunner : IProcessRunner
    {
        public string? Which(string command) => null;

        public ProcessResult Run(
            string fileName,
            IEnumerable<string> arguments,
            string workingDirectory,
            int timeoutMilliseconds = 120_000,
            IReadOnlyDictionary<string, string?>? environment = null,
            int maxOutputChars = 2_000_000) =>
            throw new FleetException("cannot launch", "launch_failed");

        public ProcessResult RunShell(
            string command,
            string workingDirectory,
            int timeoutMilliseconds = 120_000,
            IReadOnlyDictionary<string, string?>? environment = null) =>
            throw new FleetException("cannot launch", "launch_failed");
    }
}
