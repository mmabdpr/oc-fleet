using System.Text.Json;
using OcFleet.Core;

namespace OcFleet.Tests;

public sealed class FleetQuotaCoverageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"fleet-quota-{Guid.NewGuid():N}");

    public FleetQuotaCoverageTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void ProbeWithoutConfiguredModelsReturnsTheTemplatePath()
    {
        var config = new FleetConfig { QuotaProbe = [] };
        config.Save(_root, TestFiles.FileSystem);

        QuotaPlan plan = FleetQuota.Probe(_root, TestClocks.Real(), TestProcesses.Runner(), TestFiles.FileSystem, refresh: true);
        QuotaPlan cached = FleetQuota.Cached(_root, TestClocks.Real(), TestFiles.FileSystem);

        Assert.False(plan.ProbeOk);
        Assert.Equal(
            "no review models are configured; copy config/fleet.example.json to .fleet/config.json and set review_models",
            plan.ProbeError);
        Assert.Equal(plan.ProbeError, plan.Reason);
        Assert.Empty(plan.Smart);
        Assert.Empty(plan.Healthy);
        Assert.Null(plan.Fallback);
        Assert.True(plan.Degraded);
        Assert.False(plan.Cached);
        Assert.Equal(plan.ProbeError, cached.ProbeError);
        Assert.Null(cached.Fallback);
        Assert.False(cached.Cached);
    }

    [Fact]
    public void ProbeWithoutCommandReportsAnErrorAndCachesIt()
    {
        SaveConfig();

        QuotaPlan plan = FleetQuota.Probe(_root, TestClocks.Real(), TestProcesses.Runner(), TestFiles.FileSystem);
        bool cacheExists = File.Exists(CachePath());
        QuotaPlan cached = FleetQuota.Probe(_root, TestClocks.Real(), TestProcesses.Runner(), TestFiles.FileSystem);
        QuotaPlan read = FleetQuota.Cached(_root, TestClocks.Real(), TestFiles.FileSystem);

        Assert.False(plan.ProbeOk);
        Assert.Equal("no quota probe configured", plan.ProbeError);
        Assert.Equal("no quota probe configured", plan.Reason);
        Assert.Empty(plan.Smart);
        Assert.Empty(plan.Healthy);
        Assert.True(plan.Degraded);
        Assert.Equal("fallback", plan.Fallback?.Family);
        Assert.False(plan.Cached);
        Assert.True(cacheExists);
        Assert.True(cached.Cached);
        Assert.Equal("no quota probe configured", cached.ProbeError);
        Assert.True(read.Cached);
        Assert.Equal("no quota probe configured", read.ProbeError);
    }

    [Fact]
    public void ProbeRunsTheConfiguredCommandThroughTheInjectedProcessPort()
    {
        SaveConfig(["oc-fleet-quota", "--json"]);
        var process = new RecordingProcessRunner(
            new ProcessResult(0, """{"models":{"primary":{"status":"ok"}}}""", string.Empty));

        QuotaPlan plan = FleetQuota.Probe(_root, TestClocks.Real(), process, TestFiles.FileSystem, refresh: true);

        Assert.True(plan.ProbeOk);
        ProcessRunCall call = Assert.Single(process.RunCalls);
        Assert.Equal("oc-fleet-quota", call.FileName);
        Assert.Equal(["--json"], call.Arguments);
        Assert.Equal(_root, call.WorkingDirectory);
        Assert.Equal(45_000, call.TimeoutMilliseconds);
    }

    [Fact]
    public void CachedWithoutAFileExplainsThatNoProbeRan()
    {
        SaveConfig();

        QuotaPlan plan = FleetQuota.Cached(_root, TestClocks.Real(), TestFiles.FileSystem);

        Assert.False(plan.ProbeOk);
        Assert.Equal("quota has not been probed yet", plan.ProbeError);
        Assert.Equal("quota has not been probed yet", plan.Reason);
        Assert.True(plan.Degraded);
        Assert.False(plan.Cached);
    }

    [Fact]
    public void ProbeParsesJsonAndBuildsHealthyReviewers()
    {
        SaveConfig(Shell("""printf '%s' '{"models":{"primary":{"status":"ok"},"secondary":{"status":"low"}}}'"""));

        QuotaPlan plan = FleetQuota.Probe(_root, TestClocks.Real(), TestProcesses.Runner(), TestFiles.FileSystem);
        QuotaPlan cached = FleetQuota.Probe(_root, TestClocks.Real(), TestProcesses.Runner(), TestFiles.FileSystem);
        QuotaPlan refreshed = FleetQuota.Probe(_root, TestClocks.Real(), TestProcesses.Runner(), TestFiles.FileSystem, refresh: true);

        Assert.True(plan.ProbeOk);
        Assert.Null(plan.ProbeError);
        Assert.Null(plan.Reason);
        Assert.False(plan.Degraded);
        Assert.False(plan.Cached);
        Assert.Equal(["primary", "secondary"], plan.Smart.Select(item => item.Family));
        Assert.Equal([0, 0], plan.Smart.Select(item => item.Rank));
        Assert.Equal(2, plan.Healthy.Count);
        Assert.Equal("fallback", plan.Fallback?.Status);
        Assert.NotNull(FleetTime.Parse(plan.GeneratedAt));
        Assert.True(cached.Cached);
        Assert.Equal(2, cached.Smart.Count);
        Assert.False(refreshed.Cached);
        Assert.True(refreshed.ProbeOk);
    }

    [Fact]
    public void ProbeExtractsJsonFromSurroundingNoise()
    {
        SaveConfig(Shell(
            """printf 'noise {"models":{"primary":{"status":"unknown"},"secondary":{"status":"weird"}}} tail'"""));

        QuotaPlan plan = FleetQuota.Probe(_root, TestClocks.Real(), TestProcesses.Runner(), TestFiles.FileSystem);

        Assert.True(plan.ProbeOk);
        Assert.Equal(2, plan.Smart.Count);
        Assert.All(plan.Smart, item => Assert.Equal(1, item.Rank));
        Assert.Empty(plan.Healthy);
        Assert.True(plan.Degraded);
        Assert.Equal(
            "smart reviewers are unknown or unavailable; fallback may be used",
            plan.Reason);
    }

    [Fact]
    public void ProbeReportsExitCodesAndMissingJson()
    {
        string exitedWithJsonRoot = NewRoot("exited-with-json");
        string exitedWithoutJsonRoot = NewRoot("exited-without-json");
        string noJsonRoot = NewRoot("no-json");
        string invalidSliceRoot = NewRoot("invalid-slice");
        string backwardsRoot = NewRoot("backwards");
        string emptyRoot = NewRoot("empty");
        SaveConfig(exitedWithJsonRoot, Shell("""printf '%s' '{"models":{}}'; exit 4"""));
        SaveConfig(exitedWithoutJsonRoot, Shell("printf 'plain text'; exit 3"));
        SaveConfig(noJsonRoot, Shell("printf 'no braces'"));
        SaveConfig(invalidSliceRoot, Shell("printf 'prefix {not-json} suffix'"));
        SaveConfig(backwardsRoot, Shell("printf '%s' '}{'"));
        SaveConfig(emptyRoot, Shell("printf '   '"));

        QuotaPlan exitedWithJson = FleetQuota.Probe(exitedWithJsonRoot, TestClocks.Real(), TestProcesses.Runner(), TestFiles.FileSystem, refresh: true);
        QuotaPlan exitedWithoutJson = FleetQuota.Probe(exitedWithoutJsonRoot, TestClocks.Real(), TestProcesses.Runner(), TestFiles.FileSystem, refresh: true);
        QuotaPlan noJson = FleetQuota.Probe(noJsonRoot, TestClocks.Real(), TestProcesses.Runner(), TestFiles.FileSystem, refresh: true);
        QuotaPlan invalidSlice = FleetQuota.Probe(invalidSliceRoot, TestClocks.Real(), TestProcesses.Runner(), TestFiles.FileSystem, refresh: true);
        QuotaPlan backwards = FleetQuota.Probe(backwardsRoot, TestClocks.Real(), TestProcesses.Runner(), TestFiles.FileSystem, refresh: true);
        QuotaPlan empty = FleetQuota.Probe(emptyRoot, TestClocks.Real(), TestProcesses.Runner(), TestFiles.FileSystem, refresh: true);

        Assert.Equal("quota probe exited 4", exitedWithJson.ProbeError);
        Assert.Equal("quota probe exited 4", exitedWithJson.Reason);
        Assert.False(exitedWithJson.ProbeOk);
        Assert.Equal(2, exitedWithJson.Smart.Count);
        Assert.Equal("quota probe exited 3", exitedWithoutJson.ProbeError);
        Assert.False(exitedWithoutJson.ProbeOk);
        Assert.Equal("quota probe returned no JSON", noJson.ProbeError);
        Assert.False(noJson.ProbeOk);
        Assert.Equal("quota probe returned no JSON", invalidSlice.ProbeError);
        Assert.Equal("quota probe returned no JSON", backwards.ProbeError);
        Assert.Equal("quota probe returned no JSON", empty.ProbeError);
    }

    [Fact]
    public void ProbeWrapsProcessFailures()
    {
        SaveConfig(["definitely-not-a-real-command-for-fleet-tests"]);

        QuotaPlan plan = FleetQuota.Probe(_root, TestClocks.Real(), TestProcesses.Runner(), TestFiles.FileSystem);

        Assert.False(plan.ProbeOk);
        Assert.NotNull(plan.ProbeError);
        Assert.StartsWith("quota probe failed:", plan.ProbeError, StringComparison.Ordinal);
        Assert.Equal(plan.ProbeError, plan.Reason);
    }

    [Fact]
    public void ProbeCoversExhaustedMissingAndUnknownModelStatuses()
    {
        string exhaustedRoot = NewRoot("exhausted");
        string skippedModelRoot = NewRoot("skipped-model");
        string missingStatusRoot = NewRoot("missing-status");
        string missingModelsRoot = NewRoot("missing-models");
        SaveConfig(exhaustedRoot, Shell("""printf '%s' '{"models":{"primary":{"status":"exhausted"},"secondary":{"status":"exhausted"}}}'"""));
        FleetConfig skippedModelConfig = SaveConfig(
            skippedModelRoot,
            Shell("""printf '%s' '{"models":{"primary":{"status":"ok"},"secondary":{"status":"ok"}}}'"""));
        skippedModelConfig.ReviewModels.Primary = "  ";
        skippedModelConfig.ReviewModels.Secondary = "secondary-model";
        skippedModelConfig.Save(skippedModelRoot, TestFiles.FileSystem);
        FleetConfig missingStatusConfig = SaveConfig(
            missingStatusRoot,
            Shell("""printf '%s' '{"models":{"primary":{},"secondary":{"status":5}}}'"""));
        missingStatusConfig.ReviewModels.Primary = "  ";
        missingStatusConfig.ReviewModels.Secondary = "secondary-model";
        missingStatusConfig.Save(missingStatusRoot, TestFiles.FileSystem);
        FleetConfig missingModelsConfig = SaveConfig(
            missingModelsRoot,
            Shell("""printf '%s' '{"other":{}}'"""));
        missingModelsConfig.ReviewModels.Primary = "primary-model";
        missingModelsConfig.ReviewModels.Secondary = "secondary-model";
        missingModelsConfig.Save(missingModelsRoot, TestFiles.FileSystem);

        QuotaPlan exhausted = FleetQuota.Probe(exhaustedRoot, TestClocks.Real(), TestProcesses.Runner(), TestFiles.FileSystem, refresh: true);
        QuotaPlan skippedModel = FleetQuota.Probe(skippedModelRoot, TestClocks.Real(), TestProcesses.Runner(), TestFiles.FileSystem, refresh: true);
        QuotaPlan missingStatus = FleetQuota.Probe(missingStatusRoot, TestClocks.Real(), TestProcesses.Runner(), TestFiles.FileSystem, refresh: true);
        QuotaPlan missingModels = FleetQuota.Probe(missingModelsRoot, TestClocks.Real(), TestProcesses.Runner(), TestFiles.FileSystem, refresh: true);

        Assert.Empty(exhausted.Smart);
        Assert.True(exhausted.Degraded);
        Assert.Equal("no smart reviewer is usable", exhausted.Reason);
        Assert.True(exhausted.ProbeOk);
        Assert.Equal(["secondary"], skippedModel.Smart.Select(item => item.Family));
        Assert.Equal("secondary-model", skippedModel.Smart[0].Model);
        Assert.Equal(["secondary"], missingStatus.Smart.Select(item => item.Family));
        Assert.Equal("unknown", missingStatus.Smart[0].Status);
        Assert.Equal(1, missingStatus.Smart[0].Rank);
        Assert.Equal(2, missingModels.Smart.Count);
        Assert.All(missingModels.Smart, item => Assert.Equal("unknown", item.Status));
        Assert.False(missingModels.ProbeOk);
        Assert.Equal("quota probe output has no models", missingModels.ProbeError);
        Assert.Equal("quota probe output has no models", missingModels.Reason);
        Assert.Contains(
            missingModels.ConfigErrors,
            item => item.Contains("quota_status_keys.primary", StringComparison.Ordinal)
                && item.Contains("emitted models: none", StringComparison.Ordinal));
        Assert.Contains(
            missingModels.ConfigErrors,
            item => item.Contains("quota_status_keys.secondary", StringComparison.Ordinal));
    }

    [Fact]
    public void ProbeKeepsTheHealthyRoleWhenTheOtherIsExhausted()
    {
        string planRoot = NewRoot("plan");
        string reversedRoot = NewRoot("reversed");
        SaveConfig(planRoot, Shell("""printf '%s' '{"models":{"primary":{"status":"exhausted"},"secondary":{"status":"low"}}}'"""));
        SaveConfig(reversedRoot, Shell("""printf '%s' '{"models":{"primary":{"status":"ok"},"secondary":{"status":"exhausted"}}}'"""));

        QuotaPlan plan = FleetQuota.Probe(planRoot, TestClocks.Real(), TestProcesses.Runner(), TestFiles.FileSystem, refresh: true);
        QuotaPlan reversed = FleetQuota.Probe(reversedRoot, TestClocks.Real(), TestProcesses.Runner(), TestFiles.FileSystem, refresh: true);

        Assert.Equal(["secondary"], plan.Smart.Select(item => item.Family));
        Assert.Equal(["secondary"], plan.Healthy.Select(item => item.Family));
        Assert.False(plan.Degraded);
        Assert.Null(plan.Reason);
        Assert.Equal(["primary"], reversed.Smart.Select(item => item.Family));
        Assert.Equal(["primary"], reversed.Healthy.Select(item => item.Family));
        Assert.False(reversed.Degraded);
        Assert.Null(reversed.Reason);
    }

    [Fact]
    public void ProbeUsesOnlyFreshCachesOfTheConfiguredAge()
    {
        string freshRoot = NewRoot("fresh");
        string zeroAgeRoot = NewRoot("zero-age");
        string staleRoot = NewRoot("stale");
        string invalidDateRoot = NewRoot("invalid-date");
        string corruptRoot = NewRoot("corrupt");
        string emptyRoot = NewRoot("empty");
        string freshGeneratedAt = FleetTime.Format(DateTimeOffset.UtcNow);
        SaveConfig(freshRoot);
        WriteCache(freshRoot, new QuotaPlan { GeneratedAt = freshGeneratedAt, Reason = "from cache" });
        SaveConfig(zeroAgeRoot);
        WriteCache(zeroAgeRoot, new QuotaPlan { GeneratedAt = freshGeneratedAt, Reason = "from cache" });
        SaveConfig(staleRoot);
        WriteCache(staleRoot, new QuotaPlan { GeneratedAt = "2000-01-01T00:00:00Z", Reason = "stale" });
        SaveConfig(invalidDateRoot);
        WriteCache(invalidDateRoot, new QuotaPlan { GeneratedAt = "not-a-date", Reason = "invalid" });
        SaveConfig(corruptRoot);
        WriteRawCache(corruptRoot, "{not-json");
        SaveConfig(emptyRoot);
        WriteRawCache(emptyRoot, "null");

        QuotaPlan fresh = FleetQuota.Probe(freshRoot, TestClocks.Real(), TestProcesses.Runner(), TestFiles.FileSystem);
        QuotaPlan zeroAge = FleetQuota.Probe(zeroAgeRoot, TestClocks.Real(), TestProcesses.Runner(), TestFiles.FileSystem, maxAgeSeconds: 0);
        QuotaPlan stale = FleetQuota.Probe(staleRoot, TestClocks.Real(), TestProcesses.Runner(), TestFiles.FileSystem);
        QuotaPlan invalidDate = FleetQuota.Probe(invalidDateRoot, TestClocks.Real(), TestProcesses.Runner(), TestFiles.FileSystem);
        QuotaPlan corrupt = FleetQuota.Cached(corruptRoot, TestClocks.Real(), TestFiles.FileSystem);
        QuotaPlan empty = FleetQuota.Cached(emptyRoot, TestClocks.Real(), TestFiles.FileSystem);

        Assert.True(fresh.Cached);
        Assert.Equal("from cache", fresh.Reason);
        Assert.Null(fresh.ProbeError);
        Assert.False(zeroAge.Cached);
        Assert.Equal("no quota probe configured", zeroAge.ProbeError);
        Assert.False(stale.Cached);
        Assert.Equal("no quota probe configured", stale.ProbeError);
        Assert.False(invalidDate.Cached);
        Assert.Equal("no quota probe configured", invalidDate.ProbeError);
        Assert.False(corrupt.Cached);
        Assert.Equal("quota has not been probed yet", corrupt.ProbeError);
        Assert.False(empty.Cached);
        Assert.Equal("quota has not been probed yet", empty.ProbeError);
    }

    [Fact]
    public void ProbeMapsRoleStatusKeysToTheLocalProbeReport()
    {
        string mappedRoot = NewRoot("mapped");
        string roleNamesRoot = NewRoot("role-names");
        FleetConfig mappedConfig = SaveConfig(
            mappedRoot,
            Shell("""printf '%s' '{"models":{"probe-primary":{"status":"ok"},"probe-secondary":{"status":"low"}}}'"""));
        mappedConfig.QuotaStatusKeys.Primary = "probe-primary";
        mappedConfig.QuotaStatusKeys.Secondary = "probe-secondary";
        mappedConfig.Save(mappedRoot, TestFiles.FileSystem);
        FleetConfig roleNamesConfig = SaveConfig(
            roleNamesRoot,
            Shell("""printf '%s' '{"models":{"primary":{"status":"low"},"secondary":{"status":"ok"}}}'"""));
        roleNamesConfig.QuotaStatusKeys.Primary = "";
        roleNamesConfig.QuotaStatusKeys.Secondary = " ";
        roleNamesConfig.Save(roleNamesRoot, TestFiles.FileSystem);

        QuotaPlan mapped = FleetQuota.Probe(mappedRoot, TestClocks.Real(), TestProcesses.Runner(), TestFiles.FileSystem, refresh: true);
        QuotaPlan roleNames = FleetQuota.Probe(roleNamesRoot, TestClocks.Real(), TestProcesses.Runner(), TestFiles.FileSystem, refresh: true);

        Assert.Equal(["primary", "secondary"], mapped.Smart.Select(item => item.Family));
        Assert.Equal([0, 0], mapped.Smart.Select(item => item.Rank));
        Assert.Equal(["primary", "secondary"], roleNames.Smart.Select(item => item.Family));
        Assert.Equal([0, 0], roleNames.Smart.Select(item => item.Rank));
    }

    [Fact]
    public void ProbeWithoutAFallbackModelReturnsNoFallback()
    {
        FleetConfig config = SaveConfig(
            Shell("""printf '%s' '{"models":{"primary":{"status":"ok"},"secondary":{"status":"ok"}}}'"""));
        config.ReviewModels.Fallback = null;
        config.Save(_root, TestFiles.FileSystem);

        QuotaPlan plan = FleetQuota.Probe(_root, TestClocks.Real(), TestProcesses.Runner(), TestFiles.FileSystem, refresh: true);

        Assert.Null(plan.Fallback);
        Assert.Equal(["primary", "secondary"], plan.Smart.Select(item => item.Family));
    }

    [Fact]
    public void ProbeWithOnlyAFallbackModelSkipsSmartRoles()
    {
        var config = new FleetConfig
        {
            QuotaProbe =
                Shell("""printf '%s' '{"models":{"primary":{"status":"ok"},"secondary":{"status":"ok"}}}'"""),
            ReviewModels = new ReviewModels { Fallback = "fallback-model" },
        };
        config.Save(_root, TestFiles.FileSystem);

        QuotaPlan plan = FleetQuota.Probe(_root, TestClocks.Real(), TestProcesses.Runner(), TestFiles.FileSystem, refresh: true);

        Assert.Empty(plan.Smart);
        Assert.Empty(plan.Healthy);
        Assert.Equal("fallback", plan.Fallback?.Family);
        Assert.Equal("no smart reviewer is usable", plan.Reason);
    }

    [Fact]
    public void PickReviewersDeduplicatesAndFallsBack()
    {
        var plan = new QuotaPlan
        {
            GeneratedAt = FleetTime.Format(DateTimeOffset.UtcNow),
            Healthy =
            [
                Choice("primary", 0),
                Choice("fallback", 0),
            ],
            Smart =
            [
                Choice("primary", 0),
                Choice("secondary", 1),
                Choice("primary", 1),
            ],
            Fallback = Choice("fallback", null),
        };
        QuotaPlan noFallback = plan with { Fallback = null };
        var fallbackAllowed = new QuotaPlan
        {
            GeneratedAt = FleetTime.Format(DateTimeOffset.UtcNow),
            Smart = [Choice("primary", 1)],
            Fallback = Choice("fallback", null),
        };
        IReadOnlyList<ReviewerChoice> none = FleetQuota.PickReviewers(plan, 0);
        IReadOnlyList<ReviewerChoice> negative = FleetQuota.PickReviewers(plan, -5);
        IReadOnlyList<ReviewerChoice> one = FleetQuota.PickReviewers(plan, 1);
        IReadOnlyList<ReviewerChoice> two = FleetQuota.PickReviewers(plan, 2);
        IReadOnlyList<ReviewerChoice> three = FleetQuota.PickReviewers(plan, 3);
        IReadOnlyList<ReviewerChoice> ten = FleetQuota.PickReviewers(plan, 10);
        IReadOnlyList<ReviewerChoice> noFallbackResult = FleetQuota.PickReviewers(noFallback, 4);
        IReadOnlyList<ReviewerChoice> withFallback = FleetQuota.PickReviewers(fallbackAllowed, 2);

        Assert.Empty(none);
        Assert.Empty(negative);
        Assert.Equal(["primary"], one.Select(item => item.Family));
        Assert.Equal(["primary", "fallback"], two.Select(item => item.Family));
        Assert.Equal(["primary", "fallback", "secondary"], three.Select(item => item.Family));
        Assert.Equal(["primary", "fallback", "secondary"], ten.Select(item => item.Family));
        Assert.Equal(["primary", "fallback", "secondary"], noFallbackResult.Select(item => item.Family));
        Assert.Equal(["primary", "fallback"], withFallback.Select(item => item.Family));
        Assert.Equal("fallback", withFallback[1].Family);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static ReviewerChoice Choice(string family, int? rank) => new()
    {
        Family = family,
        Model = family + "-model",
        Status = rank == 0 ? "ok" : "unknown",
        Rank = rank,
    };

    private static List<string> Shell(string script) => OperatingSystem.IsWindows()
        ? ["cmd.exe", "/c", script.Replace("'", "\"", StringComparison.Ordinal)]
        : ["/bin/sh", "-c", script];

    private FleetConfig SaveConfig(List<string>? command = null) => SaveConfig(_root, command);

    private static FleetConfig SaveConfig(string root, List<string>? command = null)
    {
        var config = new FleetConfig
        {
            QuotaProbe = command ?? [],
            ReviewModels = new ReviewModels
            {
                Primary = "primary-model",
                Secondary = "secondary-model",
                Fallback = "fallback-model",
            },
        };
        config.Save(root, TestFiles.FileSystem);
        return config;
    }

    private string CachePath() => CachePath(_root);

    private string NewRoot(string name)
    {
        string root = Path.Combine(_root, name);
        Directory.CreateDirectory(root);
        return root;
    }

    private static void WriteCache(string root, QuotaPlan plan)
    {
        string key = QuotaSettings.KeyOf(FleetConfig.Load(root, TestFiles.FileSystem));
        new QuotaPlanFileCache(TestFiles.FileSystem).Write(root, plan, key);
    }

    private static void WriteRawCache(string root, string contents)
    {
        string path = CachePath(root);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, contents);
    }

    private static string CachePath(string root) => Path.Combine(root, FleetRoot.FleetDir, "cache", "quota.json");
}
