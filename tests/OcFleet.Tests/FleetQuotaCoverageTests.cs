using System.Text.Json;
using OcFleet.Core;

namespace OcFleet.Tests;

public sealed class FleetQuotaCoverageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"fleet-quota-{Guid.NewGuid():N}");

    public FleetQuotaCoverageTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void ProbeWithoutCommandReportsAnErrorAndCachesIt()
    {
        SaveConfig();

        var plan = FleetQuota.Probe(_root);

        Assert.False(plan.ProbeOk);
        Assert.Equal("no quota probe configured", plan.ProbeError);
        Assert.Equal("no quota probe configured", plan.Reason);
        Assert.Empty(plan.Smart);
        Assert.Empty(plan.Healthy);
        Assert.True(plan.Degraded);
        Assert.Equal("deepseek", plan.Fallback?.Family);
        Assert.False(plan.Cached);
        Assert.True(File.Exists(CachePath()));

        var cached = FleetQuota.Probe(_root);
        Assert.True(cached.Cached);
        Assert.Equal("no quota probe configured", cached.ProbeError);

        var read = FleetQuota.Cached(_root);
        Assert.True(read.Cached);
        Assert.Equal("no quota probe configured", read.ProbeError);
    }

    [Fact]
    public void CachedWithoutAFileExplainsThatNoProbeRan()
    {
        SaveConfig();

        var plan = FleetQuota.Cached(_root);

        Assert.False(plan.ProbeOk);
        Assert.Equal("quota has not been probed yet", plan.ProbeError);
        Assert.Equal("quota has not been probed yet", plan.Reason);
        Assert.True(plan.Degraded);
        Assert.False(plan.Cached);
    }

    [Fact]
    public void ProbeParsesJsonAndBuildsHealthyReviewers()
    {
        SaveConfig(Shell("""printf '%s' '{"models":{"sonnet":{"status":"ok"},"gpt":{"status":"low"}}}'"""));

        var plan = FleetQuota.Probe(_root);

        Assert.True(plan.ProbeOk);
        Assert.Null(plan.ProbeError);
        Assert.Null(plan.Reason);
        Assert.False(plan.Degraded);
        Assert.False(plan.Cached);
        Assert.Equal(["sonnet", "gpt"], plan.Smart.Select(item => item.Family));
        Assert.Equal([0, 0], plan.Smart.Select(item => item.Rank));
        Assert.Equal(2, plan.Healthy.Count);
        Assert.Equal("fallback", plan.Fallback?.Status);
        Assert.NotNull(FleetTime.Parse(plan.GeneratedAt));

        var cached = FleetQuota.Probe(_root);
        Assert.True(cached.Cached);
        Assert.Equal(2, cached.Smart.Count);

        var refreshed = FleetQuota.Probe(_root, refresh: true);
        Assert.False(refreshed.Cached);
        Assert.True(refreshed.ProbeOk);
    }

    [Fact]
    public void ProbeExtractsJsonFromSurroundingNoise()
    {
        SaveConfig(Shell(
            """printf 'noise {"models":{"sonnet":{"status":"unknown"},"gpt":{"status":"weird"}}} tail'"""));

        var plan = FleetQuota.Probe(_root);

        Assert.True(plan.ProbeOk);
        Assert.Equal(2, plan.Smart.Count);
        Assert.All(plan.Smart, item => Assert.Equal(1, item.Rank));
        Assert.Empty(plan.Healthy);
        Assert.True(plan.Degraded);
        Assert.Equal(
            "smart reviewers are unknown or unavailable; DeepSeek may be used",
            plan.Reason);
    }

    [Fact]
    public void ProbeReportsExitCodesAndMissingJson()
    {
        SaveConfig(Shell("""printf '%s' '{"models":{}}'; exit 4"""));
        var exitedWithJson = FleetQuota.Probe(_root, refresh: true);
        Assert.Equal("quota probe exited 4", exitedWithJson.ProbeError);
        Assert.Equal("quota probe exited 4", exitedWithJson.Reason);
        Assert.False(exitedWithJson.ProbeOk);
        Assert.Equal(2, exitedWithJson.Smart.Count);

        SaveConfig(Shell("printf 'plain text'; exit 3"));
        var exitedWithoutJson = FleetQuota.Probe(_root, refresh: true);
        Assert.Equal("quota probe exited 3", exitedWithoutJson.ProbeError);
        Assert.False(exitedWithoutJson.ProbeOk);

        SaveConfig(Shell("printf 'no braces'"));
        var noJson = FleetQuota.Probe(_root, refresh: true);
        Assert.Equal("quota probe returned no JSON", noJson.ProbeError);
        Assert.False(noJson.ProbeOk);

        SaveConfig(Shell("printf 'prefix {not-json} suffix'"));
        var invalidSlice = FleetQuota.Probe(_root, refresh: true);
        Assert.Equal("quota probe returned no JSON", invalidSlice.ProbeError);

        SaveConfig(Shell("printf '%s' '}{'"));
        var backwards = FleetQuota.Probe(_root, refresh: true);
        Assert.Equal("quota probe returned no JSON", backwards.ProbeError);

        SaveConfig(Shell("printf '   '"));
        var empty = FleetQuota.Probe(_root, refresh: true);
        Assert.Equal("quota probe returned no JSON", empty.ProbeError);
    }

    [Fact]
    public void ProbeWrapsProcessFailures()
    {
        SaveConfig(["definitely-not-a-real-command-for-fleet-tests"]);

        var plan = FleetQuota.Probe(_root);

        Assert.False(plan.ProbeOk);
        Assert.NotNull(plan.ProbeError);
        Assert.StartsWith("quota probe failed:", plan.ProbeError, StringComparison.Ordinal);
        Assert.Equal(plan.ProbeError, plan.Reason);
    }

    [Fact]
    public void ProbeCoversExhaustedMissingAndUnknownModelStatuses()
    {
        var config = SaveConfig(Shell("""printf '%s' '{"models":{"sonnet":{"status":"exhausted"},"gpt":{"status":"exhausted"}}}'"""));
        var exhausted = FleetQuota.Probe(_root, refresh: true);
        Assert.Empty(exhausted.Smart);
        Assert.True(exhausted.Degraded);
        Assert.Equal("no smart reviewer is usable", exhausted.Reason);
        Assert.True(exhausted.ProbeOk);

        config.ReviewModels.Sonnet = "  ";
        config.ReviewModels.Gpt = "gpt-model";
        config.QuotaProbe = Shell("""printf '%s' '{"models":{"sonnet":{"status":"ok"},"gpt":{"status":"ok"}}}'""");
        config.Save(_root);
        var skippedModel = FleetQuota.Probe(_root, refresh: true);
        Assert.Equal(["gpt"], skippedModel.Smart.Select(item => item.Family));
        Assert.Equal("gpt-model", skippedModel.Smart[0].Model);

        config.QuotaProbe = Shell("""printf '%s' '{"models":{"sonnet":{},"gpt":{"status":5}}}'""");
        config.Save(_root);
        var missingStatus = FleetQuota.Probe(_root, refresh: true);
        Assert.Equal(["gpt"], missingStatus.Smart.Select(item => item.Family));
        Assert.Equal("unknown", missingStatus.Smart[0].Status);
        Assert.Equal(1, missingStatus.Smart[0].Rank);

        config.ReviewModels.Sonnet = "sonnet-model";
        config.QuotaProbe = Shell("""printf '%s' '{"other":{}}'""");
        config.Save(_root);
        var missingModels = FleetQuota.Probe(_root, refresh: true);
        Assert.Equal(2, missingModels.Smart.Count);
        Assert.All(missingModels.Smart, item => Assert.Equal("unknown", item.Status));
        Assert.Equal(
            "smart reviewers are unknown or unavailable; DeepSeek may be used",
            missingModels.Reason);
    }

    [Fact]
    public void ProbeKeepsTheHealthyFamilyWhenTheOtherIsExhausted()
    {
        var config = SaveConfig(Shell("""printf '%s' '{"models":{"sonnet":{"status":"exhausted"},"gpt":{"status":"low"}}}'"""));

        var plan = FleetQuota.Probe(_root, refresh: true);

        Assert.Equal(["gpt"], plan.Smart.Select(item => item.Family));
        Assert.Equal(["gpt"], plan.Healthy.Select(item => item.Family));
        Assert.False(plan.Degraded);
        Assert.Null(plan.Reason);

        config.QuotaProbe = Shell("""printf '%s' '{"models":{"sonnet":{"status":"ok"},"gpt":{"status":"exhausted"}}}'""");
        config.Save(_root);
        var reversed = FleetQuota.Probe(_root, refresh: true);

        Assert.Equal(["sonnet"], reversed.Smart.Select(item => item.Family));
        Assert.Equal(["sonnet"], reversed.Healthy.Select(item => item.Family));
        Assert.False(reversed.Degraded);
        Assert.Null(reversed.Reason);
    }

    [Fact]
    public void ProbeUsesOnlyFreshCachesOfTheConfiguredAge()
    {
        SaveConfig();
        WriteCache(new QuotaPlan { GeneratedAt = FleetTime.UtcNow(), Reason = "from cache" });

        var fresh = FleetQuota.Probe(_root);
        Assert.True(fresh.Cached);
        Assert.Equal("from cache", fresh.Reason);
        Assert.Null(fresh.ProbeError);

        var zeroAge = FleetQuota.Probe(_root, maxAgeSeconds: 0);
        Assert.False(zeroAge.Cached);
        Assert.Equal("no quota probe configured", zeroAge.ProbeError);

        WriteCache(new QuotaPlan { GeneratedAt = "2000-01-01T00:00:00Z", Reason = "stale" });
        var stale = FleetQuota.Probe(_root);
        Assert.False(stale.Cached);
        Assert.Equal("no quota probe configured", stale.ProbeError);

        WriteCache(new QuotaPlan { GeneratedAt = "not-a-date", Reason = "invalid" });
        var invalidDate = FleetQuota.Probe(_root);
        Assert.False(invalidDate.Cached);
        Assert.Equal("no quota probe configured", invalidDate.ProbeError);

        File.WriteAllText(CachePath(), "{not-json");
        var corrupt = FleetQuota.Cached(_root);
        Assert.False(corrupt.Cached);
        Assert.Equal("quota has not been probed yet", corrupt.ProbeError);

        File.WriteAllText(CachePath(), "null");
        var empty = FleetQuota.Cached(_root);
        Assert.False(empty.Cached);
        Assert.Equal("quota has not been probed yet", empty.ProbeError);
    }

    [Fact]
    public void PickReviewersDeduplicatesAndFallsBack()
    {
        var plan = new QuotaPlan
        {
            GeneratedAt = FleetTime.UtcNow(),
            Healthy =
            [
                Choice("sonnet", 0),
                Choice("deepseek", 0),
            ],
            Smart =
            [
                Choice("sonnet", 0),
                Choice("gpt", 1),
                Choice("sonnet", 1),
            ],
            Fallback = Choice("deepseek", null),
        };

        Assert.Empty(FleetQuota.PickReviewers(plan, 0));
        Assert.Empty(FleetQuota.PickReviewers(plan, -5));
        Assert.Equal(["sonnet"], FleetQuota.PickReviewers(plan, 1).Select(item => item.Family));
        Assert.Equal(
            ["sonnet", "deepseek"],
            FleetQuota.PickReviewers(plan, 2).Select(item => item.Family));
        Assert.Equal(
            ["sonnet", "deepseek", "gpt"],
            FleetQuota.PickReviewers(plan, 3).Select(item => item.Family));
        Assert.Equal(
            ["sonnet", "deepseek", "gpt"],
            FleetQuota.PickReviewers(plan, 10).Select(item => item.Family));

        var noFallback = plan with { Fallback = null };
        Assert.Equal(
            ["sonnet", "deepseek", "gpt"],
            FleetQuota.PickReviewers(noFallback, 4).Select(item => item.Family));

        var fallbackAllowed = new QuotaPlan
        {
            GeneratedAt = FleetTime.UtcNow(),
            Smart = [Choice("sonnet", 1)],
            Fallback = Choice("deepseek", null),
        };
        var withFallback = FleetQuota.PickReviewers(fallbackAllowed, 2);
        Assert.Equal(["sonnet", "deepseek"], withFallback.Select(item => item.Family));
        Assert.Equal("deepseek", withFallback[1].Family);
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
        var config = new FleetConfig { QuotaProbe = command ?? [] };
        config.Save(_root);
        return config;
    }

    private string CachePath() => Path.Combine(_root, FleetRoot.FleetDir, "cache", "quota.json");

    private void WriteCache(QuotaPlan plan)
    {
        var path = CachePath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(plan, FleetJson.Options) + Environment.NewLine);
    }
}
