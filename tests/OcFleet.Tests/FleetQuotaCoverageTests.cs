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

        QuotaPlan cached = FleetQuota.Cached(_root, TestClocks.Real(), TestFiles.FileSystem);
        Assert.Equal(plan.ProbeError, cached.ProbeError);
        Assert.Null(cached.Fallback);
        Assert.False(cached.Cached);
    }

    [Fact]
    public void ProbeWithoutCommandReportsAnErrorAndCachesIt()
    {
        SaveConfig();

        QuotaPlan plan = FleetQuota.Probe(_root, TestClocks.Real(), TestProcesses.Runner(), TestFiles.FileSystem);

        Assert.False(plan.ProbeOk);
        Assert.Equal("no quota probe configured", plan.ProbeError);
        Assert.Equal("no quota probe configured", plan.Reason);
        Assert.Empty(plan.Smart);
        Assert.Empty(plan.Healthy);
        Assert.True(plan.Degraded);
        Assert.Equal("fallback", plan.Fallback?.Family);
        Assert.False(plan.Cached);
        Assert.True(File.Exists(CachePath()));

        QuotaPlan cached = FleetQuota.Probe(_root, TestClocks.Real(), TestProcesses.Runner(), TestFiles.FileSystem);
        Assert.True(cached.Cached);
        Assert.Equal("no quota probe configured", cached.ProbeError);

        QuotaPlan read = FleetQuota.Cached(_root, TestClocks.Real(), TestFiles.FileSystem);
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

        QuotaPlan cached = FleetQuota.Probe(_root, TestClocks.Real(), TestProcesses.Runner(), TestFiles.FileSystem);
        Assert.True(cached.Cached);
        Assert.Equal(2, cached.Smart.Count);

        QuotaPlan refreshed = FleetQuota.Probe(_root, TestClocks.Real(), TestProcesses.Runner(), TestFiles.FileSystem, refresh: true);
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
        SaveConfig(Shell("""printf '%s' '{"models":{}}'; exit 4"""));
        QuotaPlan exitedWithJson = FleetQuota.Probe(_root, TestClocks.Real(), TestProcesses.Runner(), TestFiles.FileSystem, refresh: true);
        Assert.Equal("quota probe exited 4", exitedWithJson.ProbeError);
        Assert.Equal("quota probe exited 4", exitedWithJson.Reason);
        Assert.False(exitedWithJson.ProbeOk);
        Assert.Equal(2, exitedWithJson.Smart.Count);

        SaveConfig(Shell("printf 'plain text'; exit 3"));
        QuotaPlan exitedWithoutJson = FleetQuota.Probe(_root, TestClocks.Real(), TestProcesses.Runner(), TestFiles.FileSystem, refresh: true);
        Assert.Equal("quota probe exited 3", exitedWithoutJson.ProbeError);
        Assert.False(exitedWithoutJson.ProbeOk);

        SaveConfig(Shell("printf 'no braces'"));
        QuotaPlan noJson = FleetQuota.Probe(_root, TestClocks.Real(), TestProcesses.Runner(), TestFiles.FileSystem, refresh: true);
        Assert.Equal("quota probe returned no JSON", noJson.ProbeError);
        Assert.False(noJson.ProbeOk);

        SaveConfig(Shell("printf 'prefix {not-json} suffix'"));
        QuotaPlan invalidSlice = FleetQuota.Probe(_root, TestClocks.Real(), TestProcesses.Runner(), TestFiles.FileSystem, refresh: true);
        Assert.Equal("quota probe returned no JSON", invalidSlice.ProbeError);

        SaveConfig(Shell("printf '%s' '}{'"));
        QuotaPlan backwards = FleetQuota.Probe(_root, TestClocks.Real(), TestProcesses.Runner(), TestFiles.FileSystem, refresh: true);
        Assert.Equal("quota probe returned no JSON", backwards.ProbeError);

        SaveConfig(Shell("printf '   '"));
        QuotaPlan empty = FleetQuota.Probe(_root, TestClocks.Real(), TestProcesses.Runner(), TestFiles.FileSystem, refresh: true);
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
        FleetConfig config = SaveConfig(Shell("""printf '%s' '{"models":{"primary":{"status":"exhausted"},"secondary":{"status":"exhausted"}}}'"""));
        QuotaPlan exhausted = FleetQuota.Probe(_root, TestClocks.Real(), TestProcesses.Runner(), TestFiles.FileSystem, refresh: true);
        Assert.Empty(exhausted.Smart);
        Assert.True(exhausted.Degraded);
        Assert.Equal("no smart reviewer is usable", exhausted.Reason);
        Assert.True(exhausted.ProbeOk);

        config.ReviewModels.Primary = "  ";
        config.ReviewModels.Secondary = "secondary-model";
        config.QuotaProbe = Shell("""printf '%s' '{"models":{"primary":{"status":"ok"},"secondary":{"status":"ok"}}}'""");
        config.Save(_root, TestFiles.FileSystem);
        QuotaPlan skippedModel = FleetQuota.Probe(_root, TestClocks.Real(), TestProcesses.Runner(), TestFiles.FileSystem, refresh: true);
        Assert.Equal(["secondary"], skippedModel.Smart.Select(item => item.Family));
        Assert.Equal("secondary-model", skippedModel.Smart[0].Model);

        config.QuotaProbe = Shell("""printf '%s' '{"models":{"primary":{},"secondary":{"status":5}}}'""");
        config.Save(_root, TestFiles.FileSystem);
        QuotaPlan missingStatus = FleetQuota.Probe(_root, TestClocks.Real(), TestProcesses.Runner(), TestFiles.FileSystem, refresh: true);
        Assert.Equal(["secondary"], missingStatus.Smart.Select(item => item.Family));
        Assert.Equal("unknown", missingStatus.Smart[0].Status);
        Assert.Equal(1, missingStatus.Smart[0].Rank);

        config.ReviewModels.Primary = "primary-model";
        config.QuotaProbe = Shell("""printf '%s' '{"other":{}}'""");
        config.Save(_root, TestFiles.FileSystem);
        QuotaPlan missingModels = FleetQuota.Probe(_root, TestClocks.Real(), TestProcesses.Runner(), TestFiles.FileSystem, refresh: true);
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
        FleetConfig config = SaveConfig(Shell("""printf '%s' '{"models":{"primary":{"status":"exhausted"},"secondary":{"status":"low"}}}'"""));

        QuotaPlan plan = FleetQuota.Probe(_root, TestClocks.Real(), TestProcesses.Runner(), TestFiles.FileSystem, refresh: true);

        Assert.Equal(["secondary"], plan.Smart.Select(item => item.Family));
        Assert.Equal(["secondary"], plan.Healthy.Select(item => item.Family));
        Assert.False(plan.Degraded);
        Assert.Null(plan.Reason);

        config.QuotaProbe = Shell("""printf '%s' '{"models":{"primary":{"status":"ok"},"secondary":{"status":"exhausted"}}}'""");
        config.Save(_root, TestFiles.FileSystem);
        QuotaPlan reversed = FleetQuota.Probe(_root, TestClocks.Real(), TestProcesses.Runner(), TestFiles.FileSystem, refresh: true);

        Assert.Equal(["primary"], reversed.Smart.Select(item => item.Family));
        Assert.Equal(["primary"], reversed.Healthy.Select(item => item.Family));
        Assert.False(reversed.Degraded);
        Assert.Null(reversed.Reason);
    }

    [Fact]
    public void ProbeUsesOnlyFreshCachesOfTheConfiguredAge()
    {
        SaveConfig();
        WriteCache(new QuotaPlan { GeneratedAt = FleetTime.Format(DateTimeOffset.UtcNow), Reason = "from cache" });

        QuotaPlan fresh = FleetQuota.Probe(_root, TestClocks.Real(), TestProcesses.Runner(), TestFiles.FileSystem);
        Assert.True(fresh.Cached);
        Assert.Equal("from cache", fresh.Reason);
        Assert.Null(fresh.ProbeError);

        QuotaPlan zeroAge = FleetQuota.Probe(_root, TestClocks.Real(), TestProcesses.Runner(), TestFiles.FileSystem, maxAgeSeconds: 0);
        Assert.False(zeroAge.Cached);
        Assert.Equal("no quota probe configured", zeroAge.ProbeError);

        WriteCache(new QuotaPlan { GeneratedAt = "2000-01-01T00:00:00Z", Reason = "stale" });
        QuotaPlan stale = FleetQuota.Probe(_root, TestClocks.Real(), TestProcesses.Runner(), TestFiles.FileSystem);
        Assert.False(stale.Cached);
        Assert.Equal("no quota probe configured", stale.ProbeError);

        WriteCache(new QuotaPlan { GeneratedAt = "not-a-date", Reason = "invalid" });
        QuotaPlan invalidDate = FleetQuota.Probe(_root, TestClocks.Real(), TestProcesses.Runner(), TestFiles.FileSystem);
        Assert.False(invalidDate.Cached);
        Assert.Equal("no quota probe configured", invalidDate.ProbeError);

        File.WriteAllText(CachePath(), "{not-json");
        QuotaPlan corrupt = FleetQuota.Cached(_root, TestClocks.Real(), TestFiles.FileSystem);
        Assert.False(corrupt.Cached);
        Assert.Equal("quota has not been probed yet", corrupt.ProbeError);

        File.WriteAllText(CachePath(), "null");
        QuotaPlan empty = FleetQuota.Cached(_root, TestClocks.Real(), TestFiles.FileSystem);
        Assert.False(empty.Cached);
        Assert.Equal("quota has not been probed yet", empty.ProbeError);
    }

    [Fact]
    public void ProbeMapsRoleStatusKeysToTheLocalProbeReport()
    {
        FleetConfig config = SaveConfig(
            Shell("""printf '%s' '{"models":{"probe-primary":{"status":"ok"},"probe-secondary":{"status":"low"}}}'"""));
        config.QuotaStatusKeys.Primary = "probe-primary";
        config.QuotaStatusKeys.Secondary = "probe-secondary";
        config.Save(_root, TestFiles.FileSystem);

        QuotaPlan mapped = FleetQuota.Probe(_root, TestClocks.Real(), TestProcesses.Runner(), TestFiles.FileSystem, refresh: true);

        Assert.Equal(["primary", "secondary"], mapped.Smart.Select(item => item.Family));
        Assert.Equal([0, 0], mapped.Smart.Select(item => item.Rank));

        config.QuotaStatusKeys.Primary = "";
        config.QuotaStatusKeys.Secondary = " ";
        config.QuotaProbe =
            Shell("""printf '%s' '{"models":{"primary":{"status":"low"},"secondary":{"status":"ok"}}}'""");
        config.Save(_root, TestFiles.FileSystem);

        QuotaPlan roleNames = FleetQuota.Probe(_root, TestClocks.Real(), TestProcesses.Runner(), TestFiles.FileSystem, refresh: true);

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

        Assert.Empty(FleetQuota.PickReviewers(plan, 0));
        Assert.Empty(FleetQuota.PickReviewers(plan, -5));
        Assert.Equal(["primary"], FleetQuota.PickReviewers(plan, 1).Select(item => item.Family));
        Assert.Equal(
            ["primary", "fallback"],
            FleetQuota.PickReviewers(plan, 2).Select(item => item.Family));
        Assert.Equal(
            ["primary", "fallback", "secondary"],
            FleetQuota.PickReviewers(plan, 3).Select(item => item.Family));
        Assert.Equal(
            ["primary", "fallback", "secondary"],
            FleetQuota.PickReviewers(plan, 10).Select(item => item.Family));

        QuotaPlan noFallback = plan with { Fallback = null };
        Assert.Equal(
            ["primary", "fallback", "secondary"],
            FleetQuota.PickReviewers(noFallback, 4).Select(item => item.Family));

        var fallbackAllowed = new QuotaPlan
        {
            GeneratedAt = FleetTime.Format(DateTimeOffset.UtcNow),
            Smart = [Choice("primary", 1)],
            Fallback = Choice("fallback", null),
        };
        IReadOnlyList<ReviewerChoice> withFallback = FleetQuota.PickReviewers(fallbackAllowed, 2);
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

    private FleetConfig SaveConfig(List<string>? command = null)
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
        config.Save(_root, TestFiles.FileSystem);
        return config;
    }

    private string CachePath() => Path.Combine(_root, FleetRoot.FleetDir, "cache", "quota.json");

    private void WriteCache(QuotaPlan plan)
    {
        var key = QuotaSettings.KeyOf(FleetConfig.Load(_root, TestFiles.FileSystem));
        new QuotaPlanFileCache(TestFiles.FileSystem).Write(_root, plan, key);
    }
}
