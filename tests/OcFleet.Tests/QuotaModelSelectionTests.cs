using System.Text.Json;
using OcFleet.Core;
using OcFleet.Engine;
using static OcFleet.Tests.QuotaProbeTestData;

namespace OcFleet.Tests;

/// <summary>
/// Coverage for deterministic per-role model selection: the listing match
/// that ignores variant suffixes, visible exclusion reasons, the pure selector,
/// the selection log, and the architect agent model role.
/// </summary>
public sealed class QuotaModelSelectionTests
{
    private const string Now = "2026-12-08T00:10:00Z";

    private static ReviewerChoice Choice(string family, string model, string status, int rank) =>
        new() { Family = family, Model = model, Status = status, Rank = rank };

    private static FleetConfig Config() => new() { QuotaCacheSeconds = 300 };

    private static QuotaPlan Plan(
        IReadOnlyList<ReviewerChoice>? smart = null,
        IReadOnlyList<ExcludedModel>? excluded = null,
        bool cached = false,
        string generatedAt = Now,
        bool fallback = true) => new()
        {
            GeneratedAt = generatedAt,
            Smart = smart ?? [],
            ExcludedModels = excluded ?? [],
            Cached = cached,
            Fallback = fallback ? Choice("fallback", "fallback-model", "fallback", 0) : null,
        };

    private static DateTimeOffset At(string value) => DateTimeOffset.Parse(value, System.Globalization.CultureInfo.InvariantCulture);

    // Test kind: contract test for the model-listing process adapter.
    [Fact]
    public void ListingMatchIgnoresTheVariantSuffixButKeepsTheConfiguredKey()
    {
        // Arrange
        var runner = new RecordingProcessRunner(new ProcessResult(0, "prov/model-a\nprov/model-b\n", string.Empty));
        var request = new QuotaProbeRequest(
            [FleetConfig.BuiltInQuotaProbe],
            "agent-cli",
            ["prov/model-a#medium", "prov/missing#high"]);

        // Act
        QuotaProbeExecution result = new QuotaProbeProcessSource(runner).Execute("/repo", request, 1_000);

        // Assert
        Assert.Equal("ok", result.Report!.Models["prov/model-a#medium"].Status);
        Assert.Equal("unlisted", result.Report.Models["prov/missing#high"].Status);
    }

    // Test kind: state-based unit test of the reference helper.
    [Theory]
    [InlineData("prov/model#medium", "prov/model")]
    [InlineData("prov/model", "prov/model")]
    public void WithoutVariantStripsOnlyTheSuffix(string value, string expected)
    {
        // Arrange / Act
        var stripped = ModelReference.WithoutVariant(value);

        // Assert
        Assert.Equal(expected, stripped);
    }

    // Test kind: collaboration test of the probe command with a fake probe and clock.
    [Fact]
    public void VariantConfiguredPrimaryIsSelectedFirstWhenListed()
    {
        // Arrange
        var config = new FleetConfig
        {
            QuotaProbe = [FleetConfig.BuiltInQuotaProbe],
            ReviewModels = new ReviewModels { Primary = "prov/a#medium", Secondary = "prov/b#medium", Fallback = "prov/f" },
        };
        var report = new QuotaProbeReport(
            new Dictionary<string, QuotaProbeModelSnapshot>
            {
                ["prov/a#medium"] = new("ok", null, []),
                ["prov/b#medium"] = new("ok", null, []),
            },
            [],
            KeyedByModelId: true);
        var command = new FleetQuotaProbeCommand(
            TestClocks.Fixed(Now),
            new FakeQuotaConfigReader(config),
            new FakeQuotaProbeSource(new QuotaProbeExecution(report, null, false)),
            new FakeQuotaPlanCacheReader(null),
            new FakeQuotaPlanCacheWriter(),
            new FakeQuotaDiagnosticsLog());

        // Act
        QuotaPlan plan = command.Execute(Root, refresh: true);
        IReadOnlyList<RoleSelection> selections = ModelSelector.SelectAll(plan, config, At(Now));

        // Assert
        Assert.Equal(["architect", "reviewer", "verifier"], selections.Select(item => item.Role));
        Assert.All(selections, item => Assert.Equal("prov/a#medium", item.Model));
        Assert.Empty(plan.ExcludedModels);
    }

    // Test kind: collaboration test of the probe command; exclusions are visible.
    [Fact]
    public void UnlistedAndExhaustedModelsAreExcludedWithVisibleReasons()
    {
        // Arrange
        var report = new QuotaProbeReport(
            new Dictionary<string, QuotaProbeModelSnapshot>
            {
                ["primary-model"] = new("unlisted", null, []),
                ["secondary-model"] = new("exhausted", "usage_limit", []),
            },
            [],
            KeyedByModelId: true);
        var command = new FleetQuotaProbeCommand(
            TestClocks.Fixed(Now),
            new FakeQuotaConfigReader(ConfiguredConfig()),
            new FakeQuotaProbeSource(new QuotaProbeExecution(report, null, false)),
            new FakeQuotaPlanCacheReader(null),
            new FakeQuotaPlanCacheWriter(),
            new FakeQuotaDiagnosticsLog());

        // Act
        QuotaPlan plan = command.Execute(Root, refresh: true);

        // Assert
        Assert.Equal(
            [("primary", "unlisted", null), ("secondary", "exhausted", "usage_limit")],
            plan.ExcludedModels.Select(item => (item.Family, item.Reason, item.Detail)));
    }

    // Test kind: collaboration test of the probe command with a fake timed-out probe.
    [Theory]
    [InlineData("quota probe timed out", "timeout")]
    [InlineData("quota probe exited 2", "probe_error")]
    public void ProbeFailureExcludesConfiguredModelsWithTheFailureReason(string error, string reason)
    {
        // Arrange
        var command = new FleetQuotaProbeCommand(
            TestClocks.Fixed(Now),
            new FakeQuotaConfigReader(ConfiguredConfig()),
            new FakeQuotaProbeSource(new QuotaProbeExecution(null, error, false)),
            new FakeQuotaPlanCacheReader(null),
            new FakeQuotaPlanCacheWriter(),
            new FakeQuotaDiagnosticsLog());

        // Act
        QuotaPlan plan = command.Execute(Root, refresh: true);

        // Assert
        Assert.Equal(["primary", "secondary"], plan.ExcludedModels.Select(item => item.Family));
        Assert.All(plan.ExcludedModels, item => Assert.Equal(reason, item.Reason));
    }

    // Test kind: state-based unit test of the pure selector.
    [Fact]
    public void UsableSmartModelWinsOverFallbackForEveryRole()
    {
        // Arrange
        QuotaPlan plan = Plan(smart: [Choice("primary", "primary-model", "ok", 0), Choice("secondary", "secondary-model", "ok", 0)]);

        // Act
        IReadOnlyList<RoleSelection> selections = ModelSelector.SelectAll(plan, Config(), At(Now));

        // Assert
        Assert.Equal(3, selections.Count);
        Assert.All(selections, item => Assert.Equal(("primary", "primary-model"), (item.Family, item.Model)));
        Assert.Contains("usable", selections[0].Reason, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test of the pure selector.
    [Fact]
    public void UnprovenSmartModelStillOutranksFallback()
    {
        // Arrange
        QuotaPlan plan = Plan(smart: [Choice("secondary", "secondary-model", "unknown", 1)]);

        // Act
        RoleSelection selection = ModelSelector.SelectAll(plan, Config(), At(Now))[0];

        // Assert
        Assert.Equal("secondary-model", selection.Model);
        Assert.Contains("unproven", selection.Reason, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test of the pure selector.
    [Theory]
    [InlineData("unlisted")]
    [InlineData("exhausted")]
    public void ProvenUnavailableModelsSelectTheFallbackWithReasons(string reason)
    {
        // Arrange
        QuotaPlan plan = Plan(excluded: [new ExcludedModel("primary", "primary-model", reason)]);

        // Act
        RoleSelection selection = ModelSelector.SelectAll(plan, Config(), At(Now))[0];

        // Assert
        Assert.Equal("fallback-model", selection.Model);
        Assert.Contains($"primary {reason}", selection.Reason, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test of the pure selector.
    [Theory]
    [InlineData("timeout")]
    [InlineData("probe_error")]
    [InlineData("stale_cache")]
    public void UnprovenExclusionKeepsThePrimaryOverTheFallback(string reason)
    {
        // Arrange
        QuotaPlan plan = Plan(excluded: [new ExcludedModel("primary", "primary-model", reason)]);

        // Act
        RoleSelection selection = ModelSelector.SelectAll(plan, Config(), At(Now))[0];

        // Assert
        Assert.Equal("primary-model", selection.Model);
        Assert.Contains(reason, selection.Reason, StringComparison.Ordinal);
    }

    // Test kind: collaboration test of the selector with a fixed clock.
    [Fact]
    public void StaleCachedExhaustionNeverSelectsFallbackOverThePrimary()
    {
        // Arrange
        QuotaPlan plan = Plan(
            excluded: [new ExcludedModel("primary", "primary-model", "exhausted")],
            cached: true,
            generatedAt: "2026-12-08T00:00:00Z");

        // Act
        RoleSelection selection = ModelSelector.SelectAll(plan, Config(), At("2026-12-08T01:00:00Z"))[0];

        // Assert
        Assert.Equal("primary-model", selection.Model);
        Assert.Contains("stale cache", selection.Reason, StringComparison.Ordinal);
    }

    private static FleetQuotaQuery CachedQuery(QuotaPlan cached, string now, FakeQuotaPlanCacheReader? reader = null) =>
        new(
            TestClocks.Fixed(now),
            new FakeQuotaConfigReader(new FleetConfig
            {
                QuotaProbe = ["mock-probe"],
                QuotaCacheSeconds = 300,
                ReviewModels = new ReviewModels { Primary = "primary-model", Secondary = "secondary-model", Fallback = "fallback-model" },
            }),
            reader ?? new FakeQuotaPlanCacheReader(cached));

    // Test kind: state-based unit test of the query with a fake clock and cache reader.
    [Fact]
    public void StaleCachedSmartEntriesAreExcludedAsStaleCacheAndStillBeatTheFallback()
    {
        // Arrange
        QuotaPlan cached = Plan(
            smart: [Choice("primary", "primary-model", "ok", 0), Choice("secondary", "secondary-model", "ok", 0)],
            cached: true,
            generatedAt: "2026-12-08T00:00:00Z") with
        {
            Healthy = [Choice("primary", "primary-model", "ok", 0)],
        };
        FleetQuotaQuery query = CachedQuery(cached, "2026-12-08T01:00:00Z");

        // Act
        QuotaPlan plan = query.Execute(Root);
        string selectedModel = ModelSelector.SelectAll(plan, Config(), At("2026-12-08T01:00:00Z"))[0].Model;

        // Assert
        Assert.Equal(
            [("primary", "stale_cache"), ("secondary", "stale_cache")],
            plan.ExcludedModels.Select(item => (item.Family, item.Reason)));
        Assert.Empty(plan.Smart);
        Assert.Empty(plan.Healthy);
        Assert.True(plan.Degraded);
        Assert.Equal("primary-model", selectedModel);
    }

    // Test kind: state-based unit test of the query with a fake clock and cache reader.
    [Fact]
    public void StaleQueryKeepsExistingExclusionsAndListsPrimaryFirst()
    {
        // Arrange
        QuotaPlan cached = Plan(
            smart: [Choice("secondary", "secondary-model", "ok", 0)],
            excluded: [new ExcludedModel("primary", "primary-model", "exhausted")],
            cached: true,
            generatedAt: "2026-12-08T00:00:00Z");
        FleetQuotaQuery query = CachedQuery(cached, "2026-12-08T01:00:00Z");

        // Act
        QuotaPlan plan = query.Execute(Root);

        // Assert
        Assert.Equal(
            [("primary", "exhausted"), ("secondary", "stale_cache")],
            plan.ExcludedModels.Select(item => (item.Family, item.Reason)));
    }

    // Test kind: state-based unit test of the query with a fake clock and cache reader.
    [Fact]
    public void UnparseableGeneratedAtIsTreatedAsStaleCache()
    {
        // Arrange
        QuotaPlan cached = Plan(
            smart: [Choice("primary", "primary-model", "ok", 0)],
            cached: true,
            generatedAt: "bad");
        FleetQuotaQuery query = CachedQuery(cached, Now);

        // Act
        QuotaPlan plan = query.Execute(Root);

        // Assert
        Assert.Equal([("primary", "stale_cache")], plan.ExcludedModels.Select(item => (item.Family, item.Reason)));
        Assert.Empty(plan.Smart);
    }

    // Test kind: state-based unit test of the query with a fake clock and cache reader.
    [Fact]
    public void FreshCachedSmartEntriesStayUnchangedAndPrimaryFirst()
    {
        // Arrange
        QuotaPlan cached = Plan(
            smart: [Choice("primary", "primary-model", "ok", 0), Choice("secondary", "secondary-model", "ok", 0)],
            cached: true,
            generatedAt: "2026-12-08T00:09:00Z");
        FleetQuotaQuery query = CachedQuery(cached, Now);

        // Act
        QuotaPlan plan = query.Execute(Root);

        // Assert
        Assert.Equal(["primary", "secondary"], plan.Smart.Select(item => item.Family));
        Assert.Empty(plan.ExcludedModels);
    }

    // Test kind: collaboration guardrail; a stale query only reads the cache (it has no write port).
    [Fact]
    public void StaleQueryReadsTheCacheOnceAndNeverProbes()
    {
        // Arrange
        QuotaPlan cached = Plan(
            smart: [Choice("primary", "primary-model", "ok", 0)],
            cached: true,
            generatedAt: "2026-12-08T00:00:00Z");
        var reader = new FakeQuotaPlanCacheReader(cached);
        FleetQuotaQuery query = CachedQuery(cached, "2026-12-08T01:00:00Z", reader);

        // Act
        query.Execute(Root);

        // Assert
        Assert.Single(reader.Reads);
        Assert.DoesNotContain(
            typeof(FleetQuotaQuery).GetConstructors()[0].GetParameters(),
            p => p.ParameterType == typeof(IQuotaPlanCacheWriter) || p.ParameterType == typeof(IQuotaProbeSource));
    }

    // Test kind: state-based unit test of the pure selector.
    [Fact]
    public void UsableSmartPrimaryIsSelectedFirstAndFallbackOnlyWhenBothAreUnavailable()
    {
        // Arrange
        QuotaPlan usable = Plan(smart: [Choice("primary", "primary-model", "ok", 0), Choice("secondary", "secondary-model", "ok", 0)]);
        QuotaPlan unavailable = Plan(excluded:
        [
            new ExcludedModel("primary", "primary-model", "exhausted"),
            new ExcludedModel("secondary", "secondary-model", "unlisted"),
        ]);

        // Act
        (string, string) models = (
            ModelSelector.SelectAll(usable, Config(), At(Now))[0].Model,
            ModelSelector.SelectAll(unavailable, Config(), At(Now))[0].Model);

        // Assert
        Assert.Equal(("primary-model", "fallback-model"), models);
    }

    // Test kind: collaboration test of the selector with a fixed clock.
    [Fact]
    public void FreshCachedExhaustionSelectsTheFallback()
    {
        // Arrange
        QuotaPlan plan = Plan(excluded: [new ExcludedModel("primary", "primary-model", "exhausted")], cached: true);

        // Act
        RoleSelection selection = ModelSelector.SelectAll(plan, Config(), At("2026-12-08T00:11:00Z"))[0];

        // Assert
        Assert.Equal("fallback-model", selection.Model);
    }

    // Test kind: state-based unit test of the pure selector.
    [Fact]
    public void UnparseableCacheTimestampCountsAsStale()
    {
        // Arrange
        QuotaPlan plan = Plan(excluded: [new ExcludedModel("primary", "primary-model", "exhausted")], cached: true, generatedAt: "bad");

        // Act
        RoleSelection selection = ModelSelector.SelectAll(plan, Config(), At(Now))[0];

        // Assert
        Assert.Equal("primary-model", selection.Model);
    }

    // Test kind: state-based unit test of the pure selector.
    [Fact]
    public void NoModelsAtAllSelectsNothing()
    {
        // Arrange
        QuotaPlan plan = Plan(fallback: false);

        // Act
        IReadOnlyList<RoleSelection> selections = ModelSelector.SelectAll(plan, Config(), At(Now));

        // Assert
        Assert.Empty(selections);
    }

    // Test kind: state-based unit test of the pure selector.
    [Fact]
    public void FallbackReasonNamesAnUnconfiguredSmartList()
    {
        // Arrange
        QuotaPlan plan = Plan();

        // Act
        RoleSelection selection = ModelSelector.SelectAll(plan, Config(), At(Now))[0];

        // Assert
        Assert.Contains("no smart model is configured", selection.Reason, StringComparison.Ordinal);
    }

    // Test kind: contract test on the serialized plan shape and old cache files.
    [Fact]
    public void PlanJsonShowsExclusionsAndSelectionsAndOldCachesDefault()
    {
        // Arrange
        QuotaPlan plan = Plan(excluded: [new ExcludedModel("primary", "primary-model", "unlisted")]) with
        {
            RoleSelections = [new RoleSelection("architect", "fallback", "fallback-model", "why")],
        };

        // Act
        var json = JsonSerializer.Serialize(plan, FleetJson.Options);
        QuotaPlan old = JsonSerializer.Deserialize<QuotaPlan>("{\"generated_at\":\"x\"}", FleetJson.Options)!;

        // Assert
        using var document = JsonDocument.Parse(json);
        Assert.Equal("unlisted", document.RootElement.GetProperty("excluded_models")[0].GetProperty("reason").GetString());
        Assert.Equal("architect", document.RootElement.GetProperty("role_selections")[0].GetProperty("role").GetString());
        Assert.Empty(old.ExcludedModels);
        Assert.Null(old.RoleSelections);
    }

    // Test kind: collaboration guardrail; selection never writes the cache or probes.
    [Fact]
    public void SelectRolesLogsEachSelectionWithoutWritingTheCache()
    {
        // Arrange
        var writer = new FakeQuotaPlanCacheWriter();
        var probe = new FakeQuotaProbeSource();
        var log = new FakeQuotaDiagnosticsLog();
        TestClock clock = TestClocks.Fixed(Now);
        var configs = new FakeQuotaConfigReader(ConfiguredConfig());
        var reader = new FakeQuotaPlanCacheReader(null);
        var port = new FleetQuotaPort(
            new FleetQuotaProbeCommand(clock, configs, probe, reader, writer, new FakeQuotaDiagnosticsLog()),
            new FleetQuotaQuery(clock, configs, reader),
            clock,
            log);
        QuotaPlan plan = Plan(smart: [Choice("primary", "primary-model", "ok", 0)]);

        // Act
        IReadOnlyList<RoleSelection> selections = port.SelectRoles(Root, plan, Config());

        // Assert
        Assert.Equal(3, selections.Count);
        Assert.Equal(selections, Assert.Single(log.Selections).Selections);
        Assert.Empty(writer.Written);
        Assert.Empty(probe.Commands);
    }

    // Test kind: collaboration test of the engine log adapter and filesystem port.
    [Fact]
    public void EngineLogWritesOneLinePerSelectionWithExclusions()
    {
        // Arrange
        var root = Path.Combine(Path.GetTempPath(), $"fleet-selection-log-{Guid.NewGuid():N}");
        try
        {
            QuotaPlan plan = Plan(excluded: [new ExcludedModel("primary", "primary-model", "timeout", "slow token=secret123")]);
            IReadOnlyList<RoleSelection> selections = ModelSelector.SelectAll(plan, Config(), At(Now));
            var log = new EngineQuotaDiagnosticsLog(TestFiles.FileSystem);

            // Act
            log.RecordSelections(root, new QuotaSelectionDiagnostics(plan, selections));

            // Assert
            var lines = File.ReadAllLines(Path.Combine(root, FleetRoot.FleetDir, "logs", "loading.jsonl"));
            Assert.Equal(3, lines.Length);
            Assert.DoesNotContain("secret123", lines[0], StringComparison.Ordinal);
            using var entry = JsonDocument.Parse(lines[0]);
            Assert.Equal("quota_selection", entry.RootElement.GetProperty("event").GetString());
            Assert.Equal("architect", entry.RootElement.GetProperty("role").GetString());
            Assert.Equal("timeout", entry.RootElement.GetProperty("excluded")[0].GetProperty("reason").GetString());
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    // Test kind: collaboration test; logging never fails selection.
    [Fact]
    public void EngineLogSkipsEmptySelectionsAndSwallowsFailures()
    {
        // Arrange
        var root = Path.Combine(Path.GetTempPath(), $"fleet-selection-log-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            File.WriteAllText(Path.Combine(root, FleetRoot.FleetDir), "blocker");
            var log = new EngineQuotaDiagnosticsLog(TestFiles.FileSystem);
            var diagnostics = new QuotaSelectionDiagnostics(Plan(), []);
            var empty = Path.Combine(root, "other");

            // Act
            Exception failure = Record.Exception(() => log.RecordSelections(root, diagnostics));
            log.RecordSelections(empty, diagnostics);

            // Assert
            Assert.Null(failure);
            Assert.False(File.Exists(Path.Combine(empty, FleetRoot.FleetDir, "logs", "loading.jsonl")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // Test kind: state-based unit test of the no-op sink.
    [Fact]
    public void NullDiagnosticsLogIgnoresSelections()
    {
        // Arrange
        var log = new NullQuotaDiagnosticsLog();

        // Act
        Exception failure = Record.Exception(() => log.RecordSelections(Root, new QuotaSelectionDiagnostics(Plan(), [])));

        // Assert
        Assert.Null(failure);
    }

    // Test kind: state-based unit tests of the architect agent model role.
    [Theory]
    [InlineData("prov/arch#high", true)]
    [InlineData("prov/arch#", false)]
    [InlineData("noslash", false)]
    public void ArchitectAgentModelIsValidated(string value, bool accepted)
    {
        // Arrange
        var json = "{\"agent_models\":{\"architect\":\"" + value + "\"}}";

        // Act
        Exception? error = Record.Exception(() => FleetConfig.Parse(json, "config.json", TestFiles.FileSystem));

        // Assert
        Assert.Equal(accepted, error is null);
    }

    // Test kind: state-based unit test of the override detector.
    [Fact]
    public void ArchitectPinConflictIsReportedAgainstTheArchitectAgent()
    {
        // Arrange
        var models = new AgentModels { Architect = "a/b" };
        var scan = new OpenCodeOverrideScan([new("architect", "x/y", "/p")], []);

        // Act
        OverrideReport report = OpenCodeOverrideDetector.Detect(models, scan);

        // Assert
        Assert.Equal("fleet-architect", report.Roles.Single(role => role.Role == "architect").Agent);
        Assert.Equal("architect", Assert.Single(report.Conflicts).Role);
    }

    // Test kind: state-based unit test of public delivery scrubbing.
    [Fact]
    public void ArchitectModelIsScrubbedFromPublicDelivery()
    {
        // Arrange
        const string json = "{\"agent_models\":{\"architect\":\"prov-zeta/arch-77\"}}";

        // Act
        IReadOnlyList<string> values = PublicDelivery.ConfigValues(json);

        // Assert
        Assert.Contains("prov-zeta/arch-77", values);
    }
}
