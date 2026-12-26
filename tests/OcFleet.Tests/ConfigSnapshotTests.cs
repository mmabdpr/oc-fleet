using System.Text.Json;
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

    private readonly string _other = Path.Combine(Path.GetTempPath(), $"fleet-snap-{Guid.NewGuid():N}");

    public ConfigSnapshotTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, ".fleet"));
        Directory.CreateDirectory(Path.Combine(_other, ".fleet"));
    }

    public void Dispose()
    {
        Directory.Delete(_root, recursive: true);
        Directory.Delete(_other, recursive: true);
    }

    private string ConfigPath => Path.Combine(_root, ".fleet", "config.json");

    private static string Json(string primary, string loop = "team/loop-one") =>
        "{\"review_models\":{\"primary\":\"" + primary + "\"},\"agent_models\":{\"fleet-loop\":\"" + loop + "\"}}";

    private FleetConfigLoader Loader(IFleetFileSystem? files = null) =>
        new(files ?? TestFiles.FileSystem, _log);

    [Fact]
    public void FirstReadPublishesRevisionOneWithoutLogging()
    {
        File.WriteAllText(ConfigPath, Json("team/one"));
        FleetConfigLoader loader = Loader();

        ConfigSnapshot snapshot = loader.Snapshot(_root);

        Assert.Equal(1, snapshot.Revision);
        Assert.Equal("team/one", snapshot.Config.ReviewModels.Primary);
        Assert.Null(snapshot.RejectedReason);
        Assert.Empty(_log.Events);
    }

    [Fact]
    public void UnchangedBytesKeepRevisionAndStayQuiet()
    {
        File.WriteAllText(ConfigPath, Json("team/one"));
        FleetConfigLoader loader = Loader();
        loader.Load(_root);

        ConfigSnapshot snapshot = loader.Snapshot(_root);

        Assert.Equal(1, snapshot.Revision);
        Assert.Empty(_log.Events);
    }

    [Fact]
    public void ChangedReviewAndAgentModelsAreUsedByTheNextRead()
    {
        File.WriteAllText(ConfigPath, Json("team/one", "team/loop-one"));
        FleetConfigLoader loader = Loader();
        loader.Load(_root);
        File.WriteAllText(ConfigPath, Json("team/two", "team/loop-two"));

        ConfigSnapshot snapshot = loader.Snapshot(_root);

        Assert.Equal(2, snapshot.Revision);
        Assert.Equal("team/two", snapshot.Config.ReviewModels.Primary);
        Assert.Equal("team/loop-two", snapshot.Config.AgentModels.FleetLoop);
        Assert.Equal(["reloaded:2"], _log.Events);
    }

    [Fact]
    public void InvalidEditKeepsLastGoodAndLogsRejectionOnce()
    {
        File.WriteAllText(ConfigPath, Json("team/one"));
        FleetConfigLoader loader = Loader();
        loader.Load(_root);
        File.WriteAllText(ConfigPath, "{ not json");
        loader.Snapshot(_root);

        ConfigSnapshot second = loader.Snapshot(_root);

        Assert.Equal("team/one", second.Config.ReviewModels.Primary);
        Assert.Equal(1, second.Revision);
        Assert.Equal("invalid_config", second.RejectedReason);
        Assert.Equal(["rejected:invalid_config"], _log.Events);
    }

    [Fact]
    public void RepairAfterRejectionPublishesNextRevision()
    {
        File.WriteAllText(ConfigPath, Json("team/one"));
        FleetConfigLoader loader = Loader();
        loader.Load(_root);
        File.WriteAllText(ConfigPath, "{ not json");
        loader.Load(_root);
        File.WriteAllText(ConfigPath, Json("team/three"));

        ConfigSnapshot snapshot = loader.Snapshot(_root);

        Assert.Equal(2, snapshot.Revision);
        Assert.Null(snapshot.RejectedReason);
        Assert.Equal(["rejected:invalid_config", "reloaded:2"], _log.Events);
    }

    [Fact]
    public void ColdStartWithInvalidConfigFailsLoudlyAndLogsOnce()
    {
        File.WriteAllText(ConfigPath, "{ not json");
        FleetConfigLoader loader = Loader();
        Exception first = Record.Exception(() => loader.Load(_root));

        Exception second = Record.Exception(() => loader.Load(_root));

        FleetException error = Assert.IsType<FleetException>(second);
        Assert.Equal("invalid_config", error.Code);
        Assert.Equal(first?.Message, error.Message);
        Assert.Equal(["rejected:invalid_config"], _log.Events);
    }

    [Fact]
    public void RepairOfColdStartRejectionPublishesRevisionOne()
    {
        File.WriteAllText(ConfigPath, "{ not json");
        FleetConfigLoader loader = Loader();
        Record.Exception(() => loader.Load(_root));
        File.WriteAllText(ConfigPath, Json("team/one"));

        ConfigSnapshot snapshot = loader.Snapshot(_root);

        Assert.Equal(1, snapshot.Revision);
        Assert.Equal(["rejected:invalid_config", "reloaded:1"], _log.Events);
    }

    [Fact]
    public void MissingConfigUsesDefaultsAndLaterFileIsPicked()
    {
        FleetConfigLoader loader = Loader();
        ConfigSnapshot cold = loader.Snapshot(_root);
        File.WriteAllText(ConfigPath, Json("team/one"));

        ConfigSnapshot after = loader.Snapshot(_root);

        Assert.Null(cold.Config.ReviewModels.Primary);
        Assert.Equal(2, after.Revision);
        Assert.Equal(["reloaded:2"], _log.Events);
    }

    [Fact]
    public void DeletedConfigDirectoryIsTreatedAsAbsent()
    {
        FleetConfigLoader loader = Loader(new RecordingFileSystem
        {
            BeforeReadAllText = _ => throw new DirectoryNotFoundException(),
        });

        ConfigSnapshot snapshot = loader.Snapshot(_root);

        Assert.Null(snapshot.Config.ReviewModels.Primary);
    }

    [Fact]
    public void UnreadableEditKeepsLastGoodAndLogsRejection()
    {
        File.WriteAllText(ConfigPath, Json("team/one"));
        var fail = false;
        FleetConfigLoader loader = Loader(new RecordingFileSystem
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

        ConfigSnapshot snapshot = loader.Snapshot(_root);

        Assert.Equal("team/one", snapshot.Config.ReviewModels.Primary);
        Assert.Equal("unreadable", snapshot.RejectedReason);
        Assert.Equal(["rejected:unreadable"], _log.Events);
    }

    [Fact]
    public void ColdStartUnreadableThrows()
    {
        File.WriteAllText(ConfigPath, Json("team/one"));
        FleetConfigLoader loader = Loader(new RecordingFileSystem { BeforeReadAllText = _ => throw new IOException("locked") });

        FleetException error = Assert.Throws<FleetException>(() => loader.Load(_root));

        Assert.Contains("cannot read fleet config", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void EditingOneRootPublishesItsNextRevision()
    {
        FleetConfigLoader loader = LoaderWithTwoRoots();
        File.WriteAllText(ConfigPath, Json("team/two"));

        ConfigSnapshot changed = loader.Snapshot(_root);

        Assert.Equal(2, changed.Revision);
    }

    [Fact]
    public void EditingOneRootLeavesTheOtherRootsRevisionUntouched()
    {
        FleetConfigLoader loader = LoaderWithTwoRoots();
        File.WriteAllText(ConfigPath, Json("team/two"));

        ConfigSnapshot untouched = loader.Snapshot(_other);

        Assert.Equal(1, untouched.Revision);
    }

    private FleetConfigLoader LoaderWithTwoRoots()
    {
        File.WriteAllText(ConfigPath, Json("team/one"));
        File.WriteAllText(Path.Combine(_other, ".fleet", "config.json"), Json("team/other"));
        FleetConfigLoader loader = Loader();
        loader.Load(_root);
        loader.Load(_other);
        return loader;
    }

    [Fact]
    public void PinHoldsOneRevisionUntilTheOutermostScopeEnds()
    {
        File.WriteAllText(ConfigPath, Json("team/one"));
        FleetConfigLoader loader = Loader();
        using IDisposable outer = loader.Pin(_root);
        IDisposable inner = loader.Pin(_root);
        File.WriteAllText(ConfigPath, Json("team/two"));
        inner.Dispose();
        DisposePin(inner);

        var stillPinned = loader.Load(_root).ReviewModels.Primary;

        Assert.Equal("team/one", stillPinned);
    }

    [Fact]
    public void PinIsReleasedWhenTheOutermostScopeEnds()
    {
        File.WriteAllText(ConfigPath, Json("team/one"));
        FleetConfigLoader loader = Loader();
        IDisposable outer = loader.Pin(_root);
        File.WriteAllText(ConfigPath, Json("team/two"));
        outer.Dispose();

        var released = loader.Load(_root).ReviewModels.Primary;

        Assert.Equal("team/two", released);
    }

    [Fact]
    public void PinWithInvalidColdStartConfigDoesNotThrow()
    {
        File.WriteAllText(ConfigPath, "{ not json");
        FleetConfigLoader loader = Loader();

        Exception error = Record.Exception(() => loader.Pin(_root));

        Assert.Null(error);
    }

    [Fact]
    public void ReadsUnderAColdStartRejectionPinFail()
    {
        File.WriteAllText(ConfigPath, "{ not json");
        FleetConfigLoader loader = Loader();
        using IDisposable pin = loader.Pin(_root);

        Exception error = Record.Exception(() => loader.Load(_root));

        Assert.IsType<FleetException>(error);
    }

    [Fact]
    public void ColdStartRejectionStaysPinnedWhenTheFileIsRepairedMidDispatch()
    {
        File.WriteAllText(ConfigPath, "{ not json");
        FleetConfigLoader loader = Loader();
        using IDisposable pin = loader.Pin(_root);
        File.WriteAllText(ConfigPath, Json("team/one"));

        Exception error = Record.Exception(() => loader.Load(_root));

        Assert.IsType<FleetException>(error);
    }

    [Fact]
    public void ColdStartRejectionIsReleasedWhenTheDispatchEnds()
    {
        File.WriteAllText(ConfigPath, "{ not json");
        FleetConfigLoader loader = Loader();
        loader.Pin(_root).Dispose();
        File.WriteAllText(ConfigPath, Json("team/one"));

        ConfigSnapshot snapshot = loader.Snapshot(_root);

        Assert.Equal(1, snapshot.Revision);
    }

    [Fact]
    public void NoLogConstructorIgnoresObservations()
    {
        File.WriteAllText(ConfigPath, Json("team/one"));
        var loader = new FleetConfigLoader(TestFiles.FileSystem);
        loader.Load(_root);
        File.WriteAllText(ConfigPath, Json("team/two"));
        loader.Load(_root);
        File.WriteAllText(ConfigPath, "{ not json");

        FleetConfig kept = loader.Load(_root);

        Assert.Equal("team/two", kept.ReviewModels.Primary);
    }

    [Fact]
    public void NullReloadLogAcceptsAReloadObservation()
    {
        var sink = new NullConfigReloadLog();

        Exception error = Record.Exception(() => sink.Reloaded(_root, 1));

        Assert.Null(error);
    }

    [Fact]
    public void NullReloadLogAcceptsARejectionObservation()
    {
        var sink = new NullConfigReloadLog();

        Exception error = Record.Exception(() => sink.Rejected(_root, "x"));

        Assert.Null(error);
    }

    [Fact]
    public void PermissionDeniedEditKeepsLastGoodAndLogsRejectionOnce()
    {
        File.WriteAllText(ConfigPath, Json("team/one"));
        var denied = false;
        FleetConfigLoader loader = Loader(new RecordingFileSystem
        {
            BeforeReadAllText = _ =>
            {
                if (denied)
                {
                    throw new UnauthorizedAccessException("denied");
                }
            },
        });
        loader.Load(_root);
        denied = true;
        loader.Load(_root);

        ConfigSnapshot snapshot = loader.Snapshot(_root);

        Assert.Equal("team/one", snapshot.Config.ReviewModels.Primary);
        Assert.Equal("unreadable", snapshot.RejectedReason);
        Assert.Equal(["rejected:unreadable"], _log.Events);
    }

    [Fact]
    public void ColdStartPermissionDeniedKeepsFailingLoudly()
    {
        File.WriteAllText(ConfigPath, Json("team/one"));
        FleetConfigLoader loader = Loader(new RecordingFileSystem
        {
            BeforeReadAllText = _ => throw new UnauthorizedAccessException("denied"),
        });
        Record.Exception(() => loader.Load(_root));

        FleetException error = Assert.Throws<FleetException>(() => loader.Load(_root));

        Assert.Contains("cannot read fleet config", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RestoredBytesAfterRejectionKeepTheRevisionAndClearTheRejection()
    {
        File.WriteAllText(ConfigPath, Json("team/one"));
        FleetConfigLoader loader = Loader();
        loader.Load(_root);
        File.WriteAllText(ConfigPath, "{ not json");
        loader.Load(_root);
        File.WriteAllText(ConfigPath, Json("team/one"));

        ConfigSnapshot snapshot = loader.Snapshot(_root);

        Assert.Equal(1, snapshot.Revision);
        Assert.Null(snapshot.RejectedReason);
        Assert.Equal(["rejected:invalid_config"], _log.Events);
    }

    [Fact]
    public void UnreadableThenReadableRepairPublishesTheNewRevision()
    {
        File.WriteAllText(ConfigPath, Json("team/one"));
        var fail = false;
        FleetConfigLoader loader = Loader(new RecordingFileSystem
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
        loader.Load(_root);
        fail = false;
        File.WriteAllText(ConfigPath, Json("team/two"));

        ConfigSnapshot snapshot = loader.Snapshot(_root);

        Assert.Equal(2, snapshot.Revision);
        Assert.Equal("team/two", snapshot.Config.ReviewModels.Primary);
    }

    [Fact]
    public void MissingConfigReadsTheFileOnceAndNeverProbesExistence()
    {
        var files = new RecordingFileSystem();
        FleetConfigLoader loader = Loader(files);

        loader.Load(_root);

        Assert.Equal([$"read:{ConfigPath}"], files.Calls.Where(call => call.Contains("config.json", StringComparison.Ordinal)));
    }

    [Fact]
    public void QuotaConfigReaderReadsThroughThePort()
    {
        File.WriteAllText(ConfigPath, Json("team/one"));
        FleetConfigLoader loader = Loader();
        var reader = new EngineQuotaConfigReader(loader);
        reader.Load(_root);
        File.WriteAllText(ConfigPath, Json("team/two"));

        FleetConfig config = reader.Load(_root);

        Assert.Equal("team/two", config.ReviewModels.Primary);
    }

    private static void DisposePin(IDisposable pin) => pin.Dispose();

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

    [Theory]
    [InlineData("a", "primary", "probe", true)]
    [InlineData("b", "primary", "probe", false)]
    [InlineData("a", "other", "probe", false)]
    [InlineData("a", "primary", "other", false)]
    public void SettingsKeyIsStableForEqualSettingsAndChangesWithEachQuotaSetting(
        string primary,
        string statusKey,
        string probe,
        bool sameAsBaseline)
    {
        var baseline = QuotaSettings.KeyOf(Config("a"));

        var key = QuotaSettings.KeyOf(Config(primary, statusKey, probe));

        Assert.Equal(sameAsBaseline, key == baseline);
    }

    [Fact]
    public void ReadReturnsThePlanForTheMatchingKey()
    {
        _cache.Write(_root, new QuotaPlan { GeneratedAt = "2026-12-08T00:00:00Z", Reason = "kept" }, "k1");

        QuotaPlan? hit = _cache.Read(_root, "k1");

        Assert.Equal("kept", hit?.Reason);
    }

    [Fact]
    public void ReadMissesThePlanForADifferentKey()
    {
        _cache.Write(_root, new QuotaPlan { GeneratedAt = "2026-12-08T00:00:00Z", Reason = "kept" }, "k1");

        QuotaPlan? miss = _cache.Read(_root, "k2");

        Assert.Null(miss);
    }

    [Theory]
    [InlineData("{\"generated_at\":\"2026-12-08T00:00:00Z\"}")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{\"settings_key\":7}")]
    public void ReadTreatsLegacyAndMalformedEntriesAsMisses(string text)
    {
        File.WriteAllText(CachePath, text);

        QuotaPlan? plan = _cache.Read(_root, "k1");

        Assert.Null(plan);
    }

    [Fact]
    public void EditedReviewModelsMakeTheCachedPlanAStaleMiss()
    {
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 8, 0, 0, 0, TimeSpan.Zero));
        var reader = new MutableConfigReader(Config("a"));
        var probe = new FakeQuotaProbeSource(QuotaProbeTestData.HealthyExecution(), QuotaProbeTestData.HealthyExecution());
        var command = new FleetQuotaProbeCommand(clock, reader, probe, _cache, _cache, new NullQuotaDiagnosticsLog());
        var query = new FleetQuotaQuery(clock, reader, _cache);
        command.Execute(_root, refresh: true);
        reader.Current = Config("b");

        QuotaPlan afterEdit = query.Execute(_root);

        Assert.False(afterEdit.Cached);
        Assert.Equal("quota has not been probed yet", afterEdit.ProbeError);
        Assert.Single(probe.Commands);
    }

    [Fact]
    public void UnchangedReviewModelsKeepTheCachedPlanAHit()
    {
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 8, 0, 0, 0, TimeSpan.Zero));
        var reader = new MutableConfigReader(Config("a"));
        var probe = new FakeQuotaProbeSource(QuotaProbeTestData.HealthyExecution());
        var command = new FleetQuotaProbeCommand(clock, reader, probe, _cache, _cache, new NullQuotaDiagnosticsLog());
        var query = new FleetQuotaQuery(clock, reader, _cache);
        command.Execute(_root, refresh: true);

        QuotaPlan cached = query.Execute(_root);

        Assert.True(cached.Cached);
    }

    [Fact]
    public void EditedReviewModelsMakeTheNextProbeRunAgainInsteadOfReusingTheCache()
    {
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 8, 0, 0, 0, TimeSpan.Zero));
        var reader = new MutableConfigReader(Config("a"));
        var probe = new FakeQuotaProbeSource(QuotaProbeTestData.HealthyExecution(), QuotaProbeTestData.HealthyExecution());
        var command = new FleetQuotaProbeCommand(clock, reader, probe, _cache, _cache, new NullQuotaDiagnosticsLog());
        command.Execute(_root, refresh: true);
        reader.Current = Config("b");

        QuotaPlan reprobed = command.Execute(_root);

        Assert.False(reprobed.Cached);
        Assert.Equal(2, probe.Commands.Count);
    }

    private sealed class MutableConfigReader(FleetConfig config) : IQuotaConfigReader
    {
        public FleetConfig Current { get; set; } = config;

        public FleetConfig Load(string root) => Current;
    }

    private sealed class FixedClock(DateTimeOffset now) : IClock
    {
        public DateTimeOffset UtcNow => now;

        public void Sleep(TimeSpan duration)
        {
        }
    }
}

/// <summary>
/// Collaboration tests through one engine instance over a generic temporary
/// workspace with no project-specific configuration: a config edit made while
/// the engine is running is used by the next quota request, a rejected edit
/// keeps the previous choice, and an edit made during a request does not split
/// that request across two configs.
/// </summary>
public sealed class ConfigHotReloadWorkspaceTests : IDisposable
{
    private const string Report =
        "{\"models\":{\"primary\":{\"status\":\"ok\"},\"secondary\":{\"status\":\"ok\"}}}";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"fleet-hot-{Guid.NewGuid():N}");
    private readonly List<string> _events = [];

    public ConfigHotReloadWorkspaceTests() => Directory.CreateDirectory(Path.Combine(_root, ".fleet"));

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string ConfigPath => Path.Combine(_root, ".fleet", "config.json");

    private string ProbeScript => Path.Combine(_root, "probe.sh");

    private string Config(string primary, string loop, string? probeExtra = null) =>
        "{\"quota_probe\":[\"/bin/sh\",\"" + ProbeScript + "\"],"
        + "\"review_models\":{\"primary\":\"" + primary + "\",\"secondary\":\"team/secondary\"},"
        + "\"agent_models\":{\"fleet-loop\":\"" + loop + "\"}" + probeExtra + "}";

    private void WriteProbe(string extra = "") =>
        File.WriteAllText(ProbeScript, $"printf '%s' '{Report}'\n{extra}\n");

    private IEngine CreateEngine()
    {
        var git = new SystemGitProbe();
        IProcessRunner runner = TestProcesses.Runner();
        var clock = new SystemClock();
        var recorder = new Recorder(_events);
        var factory = new FleetEngineFactory(
            new FleetRootPaths(TestFiles.FileSystem),
            new FleetGitRunner(git),
            new SystemEngineProcesses(runner),
            new SystemEngineEnvironment(),
            new FleetCapacityProbe(git, TestFiles.FileSystem, clock),
            new FleetConfigLoader(TestFiles.FileSystem, recorder),
            clock,
            new SqliteBoardSource(git, runner, new SystemDeliveryProcess(runner, git), TestFiles.FileSystem, clock),
            new SqliteBoardStoreFactory(),
            new SqliteBoardProbe(TestFiles.FileSystem),
            git,
            git,
            runner,
            TestFiles.FileSystem);
        return factory.Create(_root);
    }

    private static string FirstSelectedModel(object reply) =>
        ((QuotaPlan)reply).Selected![0].Model;

    private static JsonElement Request(bool refresh)
    {
        using var document = JsonDocument.Parse(
            "{\"for_review\":1,\"refresh\":" + (refresh ? "true" : "false") + "}");
        return document.RootElement.Clone();
    }

    [Fact]
    public void EditedReviewAndAgentModelsChangeTheNextQuotaChoiceWithoutARestart()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        WriteProbe();
        File.WriteAllText(ConfigPath, Config("team/one", "team/loop-one"));
        IEngine engine = CreateEngine();
        engine.Dispatch("quota", Request(refresh: true));
        File.WriteAllText(ConfigPath, Config("team/two", "team/loop-two"));

        var next = engine.Dispatch("quota", Request(refresh: false));

        Assert.Equal("team/two", FirstSelectedModel(next));
        Assert.Equal(["reloaded:2"], _events);
    }

    [Fact]
    public void EditedAgentModelsAreReportedForTheLoopRoleByTheNextDoctorCall()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        WriteProbe();
        File.WriteAllText(ConfigPath, Config("team/one", "team/loop-one"));
        IEngine engine = CreateEngine();
        engine.Dispatch("quota", Request(refresh: true));
        File.WriteAllText(ConfigPath, Config("team/two", "team/loop-two"));

        var next = (DoctorResult)engine.Dispatch("doctor", Request(refresh: false));

        Assert.Equal("team/loop-two", next.Roles.Single(role => role.Role == "fleet-loop").Effective);
    }

    [Fact]
    public void ColdStartRejectionStillLetsConfigIndependentMethodsProceed()
    {
        File.WriteAllText(ConfigPath, "{ not json");
        IEngine engine = CreateEngine();

        var reply = engine.Dispatch("ping", Request(refresh: false));

        Assert.NotNull(reply);
    }

    [Fact]
    public void ColdStartRejectionFailsConfigDependentMethods()
    {
        File.WriteAllText(ConfigPath, "{ not json");
        IEngine engine = CreateEngine();

        Exception error = Record.Exception(() => engine.Dispatch("quota", Request(refresh: false)));

        Assert.Equal("invalid_config", Assert.IsType<FleetException>(error).Code);
    }

    [Fact]
    public void RejectedEditKeepsThePreviousChoiceAndLogsOnce()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        WriteProbe();
        File.WriteAllText(ConfigPath, Config("team/one", "team/loop-one"));
        IEngine engine = CreateEngine();
        engine.Dispatch("quota", Request(refresh: true));
        File.WriteAllText(ConfigPath, "{ not json");
        engine.Dispatch("quota", Request(refresh: false));

        var next = engine.Dispatch("quota", Request(refresh: false));

        Assert.Equal("team/one", FirstSelectedModel(next));
        Assert.Equal(["rejected:invalid_config"], _events);
    }

    [Fact]
    public void RepairedConfigIsUsedByTheNextQuotaChoice()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        WriteProbe();
        File.WriteAllText(ConfigPath, Config("team/one", "team/loop-one"));
        IEngine engine = CreateEngine();
        engine.Dispatch("quota", Request(refresh: true));
        File.WriteAllText(ConfigPath, "{ not json");
        engine.Dispatch("quota", Request(refresh: false));
        File.WriteAllText(ConfigPath, Config("team/three", "team/loop-three"));

        var next = engine.Dispatch("quota", Request(refresh: false));

        Assert.Equal("team/three", FirstSelectedModel(next));
        Assert.Equal(["rejected:invalid_config", "reloaded:2"], _events);
    }

    [Fact]
    public void EditDuringADispatchIsAppliedOnlyByTheNextDispatch()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        File.WriteAllText(ConfigPath, Config("team/one", "team/loop-one"));
        var edited = Config("team/two", "team/loop-two").Replace("\"", "\\\"", StringComparison.Ordinal);
        WriteProbe($"printf '%s' \"{edited}\" > \"{ConfigPath}\"");
        IEngine engine = CreateEngine();

        var during = engine.Dispatch("quota", Request(refresh: true));

        Assert.Equal("team/one", FirstSelectedModel(during));
    }

    [Fact]
    public void EditMadeDuringADispatchReachesTheFollowingDispatch()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        File.WriteAllText(ConfigPath, Config("team/one", "team/loop-one"));
        var edited = Config("team/two", "team/loop-two").Replace("\"", "\\\"", StringComparison.Ordinal);
        WriteProbe($"printf '%s' \"{edited}\" > \"{ConfigPath}\"");
        IEngine engine = CreateEngine();
        engine.Dispatch("quota", Request(refresh: true));

        var following = engine.Dispatch("quota", Request(refresh: false));

        Assert.Equal("team/two", FirstSelectedModel(following));
    }

    private sealed class Recorder(List<string> events) : IConfigReloadLog
    {
        public void Reloaded(string root, int revision) => events.Add($"reloaded:{revision}");

        public void Rejected(string root, string reason) => events.Add($"rejected:{reason}");
    }
}
