using OcFleet.Core;
using OcFleet.Engine;

namespace OcFleet.Tests;

/// <summary>
/// Unit and collaboration tests for the engine config snapshot port: change
/// detection by exact bytes, last-good retention, once-per-change logging, and
/// per-operation pinning. A real temporary directory stands in for the config
/// file so the contract is exercised through the owned filesystem port.
/// </summary>
public sealed class ConfigSnapshotTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"fleet-snap-{Guid.NewGuid():N}");
    private readonly RecordingReloadLog _log = new();

    public ConfigSnapshotTests() => Directory.CreateDirectory(Path.Combine(_root, ".fleet"));

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string ConfigPath => Path.Combine(_root, ".fleet", "config.json");

    private static string Json(string primary, string loop = "team/loop-one") =>
        "{\"review_models\":{\"primary\":\"" + primary + "\"},\"agent_models\":{\"fleet-loop\":\"" + loop + "\"}}";

    private FleetConfigLoader Loader(IFleetFileSystem? files = null) =>
        new(files ?? TestFiles.FileSystem, _log);

    [Fact]
    public void FirstRead_PublishesRevisionOneWithoutLogging()
    {
        File.WriteAllText(ConfigPath, Json("team/one"));
        var loader = Loader();

        var snapshot = loader.Snapshot(_root);

        Assert.Equal(1, snapshot.Revision);
        Assert.Equal("team/one", snapshot.Config.ReviewModels.Primary);
        Assert.Null(snapshot.RejectedReason);
        Assert.Empty(_log.Events);
    }

    [Fact]
    public void UnchangedBytes_KeepRevisionAndStayQuiet()
    {
        File.WriteAllText(ConfigPath, Json("team/one"));
        var loader = Loader();
        loader.Load(_root);

        var snapshot = loader.Snapshot(_root);

        Assert.Equal(1, snapshot.Revision);
        Assert.Empty(_log.Events);
    }

    [Fact]
    public void ChangedReviewAndAgentModels_AreUsedByTheNextRead()
    {
        File.WriteAllText(ConfigPath, Json("team/one", "team/loop-one"));
        var loader = Loader();
        loader.Load(_root);
        File.WriteAllText(ConfigPath, Json("team/two", "team/loop-two"));

        var snapshot = loader.Snapshot(_root);

        Assert.Equal(2, snapshot.Revision);
        Assert.Equal("team/two", snapshot.Config.ReviewModels.Primary);
        Assert.Equal("team/loop-two", snapshot.Config.AgentModels.FleetLoop);
        Assert.Equal(["reloaded:2"], _log.Events);
    }

    [Fact]
    public void InvalidEdit_KeepsLastGoodAndLogsRejectionOnce()
    {
        File.WriteAllText(ConfigPath, Json("team/one"));
        var loader = Loader();
        loader.Load(_root);
        File.WriteAllText(ConfigPath, "{ not json");

        var first = loader.Snapshot(_root);
        var second = loader.Snapshot(_root);

        Assert.Equal("team/one", first.Config.ReviewModels.Primary);
        Assert.Equal(1, second.Revision);
        Assert.Equal("invalid_config", second.RejectedReason);
        Assert.Equal(["rejected:invalid_config"], _log.Events);
    }

    [Fact]
    public void RepairAfterRejection_PublishesNextRevision()
    {
        File.WriteAllText(ConfigPath, Json("team/one"));
        var loader = Loader();
        loader.Load(_root);
        File.WriteAllText(ConfigPath, "{ not json");
        loader.Load(_root);
        File.WriteAllText(ConfigPath, Json("team/three"));

        var snapshot = loader.Snapshot(_root);

        Assert.Equal(2, snapshot.Revision);
        Assert.Null(snapshot.RejectedReason);
        Assert.Equal(["rejected:invalid_config", "reloaded:2"], _log.Events);
    }

    [Fact]
    public void ColdStartWithInvalidConfig_FailsLoudlyAndLogsOnce()
    {
        File.WriteAllText(ConfigPath, "{ not json");
        var loader = Loader();

        var first = Assert.Throws<FleetException>(() => loader.Load(_root));
        var second = Assert.Throws<FleetException>(() => loader.Load(_root));

        Assert.Equal("invalid_config", first.Code);
        Assert.Equal(first.Message, second.Message);
        Assert.Equal(["rejected:invalid_config"], _log.Events);
    }

    [Fact]
    public void RepairOfColdStartRejection_PublishesRevisionOne()
    {
        File.WriteAllText(ConfigPath, "{ not json");
        var loader = Loader();
        Assert.Throws<FleetException>(() => loader.Load(_root));
        File.WriteAllText(ConfigPath, Json("team/one"));

        var snapshot = loader.Snapshot(_root);

        Assert.Equal(1, snapshot.Revision);
        Assert.Equal(["rejected:invalid_config", "reloaded:1"], _log.Events);
    }

    [Fact]
    public void MissingConfig_UsesDefaultsAndLaterFileIsPicked()
    {
        var loader = Loader();
        var cold = loader.Snapshot(_root);
        File.WriteAllText(ConfigPath, Json("team/one"));

        var after = loader.Snapshot(_root);

        Assert.Null(cold.Config.ReviewModels.Primary);
        Assert.Equal(2, after.Revision);
        Assert.Equal(["reloaded:2"], _log.Events);
    }

    [Fact]
    public void DeletedConfigDirectory_IsTreatedAsAbsent()
    {
        var loader = Loader(new RecordingFileSystem
        {
            BeforeReadAllText = _ => throw new DirectoryNotFoundException(),
        });

        var snapshot = loader.Snapshot(_root);

        Assert.Null(snapshot.Config.ReviewModels.Primary);
    }

    [Fact]
    public void UnreadableEdit_KeepsLastGoodAndLogsRejection()
    {
        File.WriteAllText(ConfigPath, Json("team/one"));
        var fail = false;
        var loader = Loader(new RecordingFileSystem
        {
            BeforeReadAllText = _ =>
            {
                if (fail)
                {
                    throw new IOException("locked");
                }
            },
        });
        loader.Load(_root);
        fail = true;

        var snapshot = loader.Snapshot(_root);

        Assert.Equal("team/one", snapshot.Config.ReviewModels.Primary);
        Assert.Equal("unreadable", snapshot.RejectedReason);
        Assert.Equal(["rejected:unreadable"], _log.Events);
    }

    [Fact]
    public void ColdStartUnreadable_Throws()
    {
        File.WriteAllText(ConfigPath, Json("team/one"));
        var loader = Loader(new RecordingFileSystem { BeforeReadAllText = _ => throw new IOException("locked") });

        var error = Assert.Throws<FleetException>(() => loader.Load(_root));

        Assert.Contains("cannot read fleet config", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Roots_AreIsolated()
    {
        var other = Path.Combine(Path.GetTempPath(), $"fleet-snap-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(other, ".fleet"));
        try
        {
            File.WriteAllText(ConfigPath, Json("team/one"));
            File.WriteAllText(Path.Combine(other, ".fleet", "config.json"), Json("team/other"));
            var loader = Loader();
            loader.Load(_root);
            loader.Load(other);
            File.WriteAllText(ConfigPath, Json("team/two"));

            var changed = loader.Snapshot(_root);
            var untouched = loader.Snapshot(other);

            Assert.Equal(2, changed.Revision);
            Assert.Equal(1, untouched.Revision);
        }
        finally
        {
            Directory.Delete(other, recursive: true);
        }
    }

    [Fact]
    public void Pin_HoldsOneRevisionUntilTheOutermostScopeEnds()
    {
        File.WriteAllText(ConfigPath, Json("team/one"));
        var loader = Loader();
        var outer = loader.Pin(_root);
        var inner = loader.Pin(_root);
        File.WriteAllText(ConfigPath, Json("team/two"));

        var pinned = loader.Load(_root).ReviewModels.Primary;
        inner.Dispose();
        inner.Dispose();
        var stillPinned = loader.Load(_root).ReviewModels.Primary;
        outer.Dispose();
        var released = loader.Load(_root).ReviewModels.Primary;

        Assert.Equal("team/one|team/one|team/two", string.Join("|", pinned, stillPinned, released));
    }

    [Fact]
    public void Pin_WithInvalidColdStartConfig_DoesNotThrowButReadsDo()
    {
        File.WriteAllText(ConfigPath, "{ not json");
        var loader = Loader();

        using var pin = loader.Pin(_root);

        Assert.Throws<FleetException>(() => loader.Load(_root));
    }

    [Fact]
    public void NoLogConstructor_IgnoresObservations()
    {
        File.WriteAllText(ConfigPath, Json("team/one"));
        var loader = new FleetConfigLoader(TestFiles.FileSystem);
        loader.Load(_root);
        File.WriteAllText(ConfigPath, Json("team/two"));
        var reloaded = loader.Load(_root);
        File.WriteAllText(ConfigPath, "{ not json");

        var kept = loader.Load(_root);
        new NullConfigReloadLog().Reloaded(_root, 1);
        new NullConfigReloadLog().Rejected(_root, "x");

        Assert.Equal("team/two", reloaded.ReviewModels.Primary);
        Assert.Equal("team/two", kept.ReviewModels.Primary);
    }

    [Fact]
    public void QuotaConfigReader_ReadsThroughThePort()
    {
        File.WriteAllText(ConfigPath, Json("team/one"));
        var loader = Loader();
        var reader = new EngineQuotaConfigReader(loader);
        reader.Load(_root);
        File.WriteAllText(ConfigPath, Json("team/two"));

        var config = reader.Load(_root);

        Assert.Equal("team/two", config.ReviewModels.Primary);
    }

    private sealed class RecordingReloadLog : IConfigReloadLog
    {
        public List<string> Events { get; } = [];

        public void Reloaded(string root, int revision) =>
            Events.Add($"reloaded:{revision}");

        public void Rejected(string root, string reason) =>
            Events.Add($"rejected:{reason}");
    }
}


/// <summary>
/// Collaboration and contract tests for quota cache reuse across config edits:
/// a cached plan is a hit only under the same quota settings identity.
/// </summary>
public sealed class QuotaSettingsCacheTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"fleet-qcache-{Guid.NewGuid():N}");
    private readonly QuotaPlanFileCache _cache = new(TestFiles.FileSystem);

    public QuotaSettingsCacheTests() => Directory.CreateDirectory(Path.Combine(_root, ".fleet", "cache"));

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string CachePath => Path.Combine(_root, ".fleet", "cache", "quota.json");

    private static FleetConfig Config(string primary, string statusKey = "primary", string probe = "probe") => new()
    {
        ReviewModels = new ReviewModels { Primary = primary },
        QuotaStatusKeys = new QuotaStatusKeys { Primary = statusKey },
        QuotaProbe = [probe],
    };

    [Fact]
    public void SettingsKey_IsStableForEqualSettingsAndChangesWithEachQuotaSetting()
    {
        var baseline = QuotaSettings.KeyOf(Config("a"));

        var keys = new[]
        {
            QuotaSettings.KeyOf(Config("a")),
            QuotaSettings.KeyOf(Config("b")),
            QuotaSettings.KeyOf(Config("a", statusKey: "other")),
            QuotaSettings.KeyOf(Config("a", probe: "other")),
        };

        Assert.Equal(baseline, keys[0]);
        Assert.Equal(3, keys.Skip(1).Distinct().Count());
        Assert.DoesNotContain(baseline, keys.Skip(1));
    }

    [Fact]
    public void Read_ReturnsThePlanForTheMatchingKeyOnly()
    {
        _cache.Write(_root, new QuotaPlan { GeneratedAt = "2026-12-08T00:00:00Z", Reason = "kept" }, "k1");

        var hit = _cache.Read(_root, "k1");
        var miss = _cache.Read(_root, "k2");

        Assert.Equal("kept", hit?.Reason);
        Assert.Null(miss);
    }

    [Theory]
    [InlineData("{\"generated_at\":\"2026-12-08T00:00:00Z\"}")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{\"settings_key\":7}")]
    public void Read_TreatsLegacyAndMalformedEntriesAsMisses(string text)
    {
        File.WriteAllText(CachePath, text);

        var plan = _cache.Read(_root, "k1");

        Assert.Null(plan);
    }

    [Fact]
    public void EditedReviewModels_MakeTheCachedPlanAStaleMiss()
    {
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 8, 0, 0, 0, TimeSpan.Zero));
        var reader = new MutableConfigReader(Config("a"));
        var probe = new FakeQuotaProbeSource(QuotaProbeTestData.HealthyExecution(), QuotaProbeTestData.HealthyExecution());
        var command = new FleetQuotaProbeCommand(clock, reader, probe, _cache, _cache, new NullQuotaDiagnosticsLog());
        var query = new FleetQuotaQuery(clock, reader, _cache);
        command.Execute(_root, refresh: true);
        var beforeEdit = query.Execute(_root);
        reader.Config = Config("b");

        var afterEdit = query.Execute(_root);
        var reprobed = command.Execute(_root);

        Assert.True(beforeEdit.Cached);
        Assert.False(afterEdit.Cached);
        Assert.Equal("quota has not been probed yet", afterEdit.ProbeError);
        Assert.False(reprobed.Cached);
        Assert.Equal(2, probe.Commands.Count);
    }

    private sealed class MutableConfigReader(FleetConfig config) : IQuotaConfigReader
    {
        public FleetConfig Config { get; set; } = config;

        public FleetConfig Load(string root) => Config;
    }

    private sealed class FixedClock(DateTimeOffset now) : IClock
    {
        public DateTimeOffset UtcNow => now;

        public void Sleep(TimeSpan duration)
        {
        }
    }
}
