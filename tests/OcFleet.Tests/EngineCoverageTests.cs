using System.Text.Json;
using OcFleet.Core;
using OcFleet.Engine;

namespace OcFleet.Tests;

/// <summary>
/// Collaboration and contract coverage for the engine. Loop tests wire the real
/// loop, board, and filesystem adapters so the pause state is the same one the
/// plugin and loop prompt observe. Attachment commands are covered as
/// collaboration tests in EngineTests so they never touch a real board or
/// filesystem; the byte-storage adapter is covered by its own boundary tests.
/// </summary>
public sealed partial class EngineCoverageTests
{
    [Fact]
    public void StatusReportsPausedReasonAndSuppressesTicks()
    {
        // Arrange
        using var harness = new Harness();
        _ = harness.Loop.Pause("maintenance");

        // Act
        JsonElement result = Json(harness.Dispatch("status"));

        // Assert
        Assert.True(result.GetProperty("paused").GetBoolean());
        Assert.False(result.GetProperty("needs_tick").GetBoolean());
        Assert.Equal("paused", result.GetProperty("reasons")[0].GetString());
        Assert.Equal("pause reason: maintenance", result.GetProperty("reasons")[1].GetString());
        Assert.Equal("maintenance", result.GetProperty("paused_reason").GetString());
    }

    [Fact]
    public void NeedsTickReportsPausedReason()
    {
        // Arrange
        using var harness = new Harness();
        _ = harness.Loop.Pause("maintenance");

        // Act
        JsonElement result = Json(harness.Dispatch("needs_tick"));

        // Assert
        Assert.False(result.GetProperty("needs_tick").GetBoolean());
        Assert.True(result.GetProperty("paused").GetBoolean());
        Assert.Equal("maintenance", result.GetProperty("paused_reason").GetString());
    }

    [Fact]
    public void LoopPreflightReportsPausedReason()
    {
        // Arrange
        using var harness = new Harness();
        _ = harness.Loop.Pause("maintenance");

        // Act
        JsonElement result = Json(harness.Dispatch("loop_preflight"));

        // Assert
        Assert.True(result.GetProperty("initialized").GetBoolean());
        Assert.True(result.GetProperty("paused").GetBoolean());
        Assert.Equal("maintenance", result.GetProperty("paused_reason").GetString());
    }

    [Fact]
    public void LoopPreflightReportsActiveWithoutAPauseMarker()
    {
        // Arrange
        using var harness = new Harness();

        // Act
        JsonElement result = Json(harness.Dispatch("loop_preflight"));

        // Assert
        Assert.True(result.GetProperty("initialized").GetBoolean());
        Assert.False(result.GetProperty("paused").GetBoolean());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("paused_reason").ValueKind);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("ses_a", "ses_a", "needs_session", "ses_a")]
    [InlineData("ses_a", null, "needs_session", "ses_a")]
    [InlineData("ses_a", "  ", "needs_session", "ses_a")]
    [InlineData(" ses_b ", "ses_a", "already_replaced", "ses_b")]
    [InlineData(null, "ses_a", "no_session", null)]
    [InlineData("  ", null, "no_session", null)]
    public void LoopRestartArbiterDecidesByCompareAndSwap(
        string? current,
        string? expected,
        string action,
        string? session)
    {
        // Act
        LoopRestartPlan plan = LoopRestartArbiter.Decide(current, expected, paused: false);

        // Assert
        Assert.Equal((action, session, false), (plan.Action, plan.Session, plan.Paused));
    }

    // Test kind: state-based unit test.
    [Fact]
    public void LoopRestartArbiterPassesThePauseStateThrough()
    {
        // Act
        LoopRestartPlan plan = LoopRestartArbiter.Decide("ses_a", "ses_a", paused: true);

        // Assert
        Assert.Equal(LoopRestartOutcome.NeedsSession, plan.Outcome);
        Assert.True(plan.Paused);
    }

    // Test kind: collaboration test with the real loop and filesystem adapters.
    [Fact]
    public void LoopRestartPlanReportsThePausedMarkerWithoutClearingIt()
    {
        // Arrange
        using var harness = new Harness();
        _ = harness.Loop.Pause("maintenance");

        // Act
        JsonElement result = Json(harness.Dispatch("loop_restart_plan", """{"current":"ses_a","expected":"ses_a"}"""));

        // Assert
        Assert.Equal("needs_session", result.GetProperty("action").GetString());
        Assert.Equal("ses_a", result.GetProperty("session").GetString());
        Assert.True(result.GetProperty("paused").GetBoolean());
        Assert.True(Json(harness.Dispatch("loop_preflight")).GetProperty("paused").GetBoolean());
    }

    // Test kind: collaboration test with the real loop and filesystem adapters.
    [Fact]
    public void LoopRestartPlanReportsNoSessionWhenNothingIsTracked()
    {
        // Arrange
        using var harness = new Harness();

        // Act
        JsonElement result = Json(harness.Dispatch("loop_restart_plan"));

        // Assert
        Assert.Equal("no_session", result.GetProperty("action").GetString());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("session").ValueKind);
        Assert.False(result.GetProperty("paused").GetBoolean());
    }

    // Test kind: state-based unit test.
    [Fact]
    public void LoopRestartPlanClassifiesAsAQuery()
    {
        // Act
        EngineDispatchKind kind = EngineMethods.Classify("loop_restart_plan");

        // Assert
        Assert.Equal(EngineDispatchKind.Query, kind);
    }

    [Fact]
    public void LoopPauseRecordsAReason()
    {
        // Arrange
        using var harness = new Harness();

        // Act
        JsonElement result = Json(harness.Dispatch("loop_pause", """{"reason":"deploy window"}"""));

        // Assert
        Assert.True(result.GetProperty("paused").GetBoolean());
        Assert.Equal("deploy window", result.GetProperty("paused_reason").GetString());
        Assert.Equal("deploy window", harness.Loop.PauseState().Reason);
    }

    [Fact]
    public void LoopResumeClearsThePauseMarker()
    {
        // Arrange
        using var harness = new Harness();
        _ = harness.Loop.Pause("maintenance");

        // Act
        JsonElement result = Json(harness.Dispatch("loop_resume"));

        // Assert
        Assert.False(result.GetProperty("paused").GetBoolean());
        Assert.False(harness.Loop.PauseState().Paused);
    }

    // Test kind: collaboration test.
    [Fact]
    public void ExportDispatchesArchiveAndConfigFlagToBackupPort()
    {
        // Arrange
        using var harness = new Harness();

        // Act
        JsonElement result = Json(harness.Dispatch("export", """{"archive":"/exports/fleet.zip","include_config":true}"""));

        // Assert
        Assert.Equal([("/exports/fleet.zip", true)], harness.Backup.Calls);
        Assert.Equal("/exports/fleet.zip", result.GetProperty("archive").GetString());
        Assert.True(result.GetProperty("includes_config").GetBoolean());
        Assert.Equal(FleetBackupFormat.ConfigWarning, result.GetProperty("warnings")[0].GetString());
    }

    // Test kind: collaboration test.
    [Fact]
    public void ExportDefaultsIncludeConfigToFalse()
    {
        // Arrange
        using var harness = new Harness();

        // Act
        JsonElement result = Json(harness.Dispatch("export", """{"archive":"/exports/fleet.zip"}"""));

        // Assert
        Assert.Equal([("/exports/fleet.zip", false)], harness.Backup.Calls);
        Assert.False(result.GetProperty("includes_config").GetBoolean());
        Assert.Empty(result.GetProperty("warnings").EnumerateArray());
    }

    // Test kind: collaboration test.
    [Fact]
    public void ExportRequiresAnArchivePath()
    {
        // Arrange
        using var harness = new Harness();

        // Act
        FleetException error = Assert.Throws<FleetException>(() => harness.Dispatch("export", "{}"));

        // Assert
        Assert.Equal("invalid_params", error.Code);
        Assert.Empty(harness.Backup.Calls);
    }

    // Test kind: collaboration test.
    [Fact]
    public void ExportToolRoutesThroughTheGenericToolPipeline()
    {
        // Arrange
        using var harness = new Harness();

        // Act
        JsonElement result = Json(harness.Dispatch(
            "tool",
            """{"name":"fleet_export","session":"ses_export","input":{"archive":"/exports/tool.zip","include_config":true}}"""));

        // Assert
        Assert.Equal([("/exports/tool.zip", true)], harness.Backup.Calls);
        var content = result.GetProperty("content").GetString()!;
        using var document = JsonDocument.Parse(content);
        Assert.Equal("/exports/tool.zip", document.RootElement.GetProperty("archive").GetString());
        Assert.True(document.RootElement.GetProperty("includes_config").GetBoolean());
        Assert.Equal(
            FleetBackupFormat.ConfigWarning,
            document.RootElement.GetProperty("warnings")[0].GetString());
    }

    // Test kind: collaboration test.
    [Fact]
    public void FactoryUsesTheInjectedBackupPortFactory()
    {
        // Arrange
        using var harness = new Harness();
        var backup = new RecordingBackupPort();
        IEngine engine = harness.CreateEngine(_ => backup);
        using var parameters = JsonDocument.Parse("""{"archive":"/exports/factory.zip","include_config":true}""");

        // Act
        JsonElement result = Json(engine.Dispatch("export", parameters.RootElement));

        // Assert
        Assert.Equal([("/exports/factory.zip", true)], backup.Calls);
        Assert.Equal("/exports/factory.zip", result.GetProperty("archive").GetString());
        Assert.True(result.GetProperty("includes_config").GetBoolean());
    }

    // Test kind: collaboration test.
    [Fact]
    public void CreateBackupPortDefaultsToTheSystemFileSystem()
    {
        // Arrange
        using var harness = new Harness();
        var archive = Path.Combine(harness.Root, "default-backup.zip");
        IEngineBackupPort port = FleetEngineFactory.CreateBackupPort(harness.Root);

        // Act
        ExportFleetResult result = port.Export(archive, includeConfig: false);

        // Assert
        Assert.Equal(archive, result.Archive);
        Assert.True(File.Exists(archive));
    }

    // Test kind: collaboration test.
    [Fact]
    public void ExportFailsCleanlyWhenNoBackupPortIsConfigured()
    {
        // Arrange
        using var harness = new Harness();
        FleetEngine engine = harness.CreateEngineWithoutBackup();
        using var parameters = JsonDocument.Parse("""{"archive":"/exports/fleet.zip"}""");

        // Act
        FleetException error = Assert.Throws<FleetException>(() => engine.Dispatch("export", parameters.RootElement));

        // Assert
        Assert.Equal("backup_unavailable", error.Code);
    }

    // Test kind: true external-boundary integration test at the engine composition root.
    [Fact]
    public void CompositionHostBuildsAnEngineThatImportsAnArchiveThroughRealAdapters()
    {
        // Arrange
        using var harness = new Harness(new SqliteBoardConnectionPool());
        using EngineHost host = Composition.CreateHost();
        var archive = Path.Combine(harness.Root, "portable.zip");
        harness.ClearBoardPool();
        var snapshot = new SqliteBoardSnapshotPort().Capture(harness.Root);
        ExportFleetPlan plan = BackupArchivePlan.Create(
            [new BackupArchiveEntry(FleetBackupFormat.BoardSnapshotPath, snapshot)],
            includesConfig: false,
            warnings: []);
        new ZipBackupArchive().Write(archive, plan);
        var targetRoot = Path.Combine(harness.Root, "imported-target");
        Directory.CreateDirectory(targetRoot);
        IEngine engine = host.Factory.Create(targetRoot);
        using var parameters = JsonDocument.Parse(JsonSerializer.Serialize(new { archive }));

        // Act
        JsonElement result = Json(engine.Dispatch("import", parameters.RootElement));

        // Assert
        Assert.Equal(archive, result.GetProperty("archive").GetString());
        Assert.Equal(FleetBackupFormat.Schema, result.GetProperty("schema").GetInt32());
        Assert.Equal(FleetBackupFormat.Format, result.GetProperty("format").GetString());
        Assert.True(File.Exists(FleetRoot.BoardPath(targetRoot)));
        Assert.Equal(targetRoot, TestBoards.Open(targetRoot).StatusSummary().Root);
    }

    // Test kind: true external-boundary integration test at the engine composition root.
    [Fact]
    public void CompositionQueryEngineReadsAnInitializedBoardAfterPreparingIt()
    {
        // Arrange
        using var harness = new Harness();
        using EngineHost host = Composition.CreateHost();
        IEngineFactory factory = host.Factory;
        factory.Create(harness.Root).PrepareBoard();
        IEngine queryEngine = factory.CreateQuery(harness.Root);
        using var parameters = JsonDocument.Parse("{}");

        // Act
        JsonElement result = Json(queryEngine.Dispatch("status", parameters.RootElement));

        // Assert
        Assert.Equal(harness.Root, result.GetProperty("root").GetString());
    }

    // Test kind: collaboration test.
    [Fact]
    public void ImportDispatchesArchiveToImportPort()
    {
        // Arrange
        using var harness = new Harness();

        // Act
        JsonElement result = Json(harness.Dispatch("import", """{"archive":"/imports/fleet.zip"}"""));

        // Assert
        Assert.Equal(["/imports/fleet.zip"], harness.Import.Calls);
        Assert.Equal([false], harness.Import.ReplaceFlags);
        Assert.Equal("/imports/fleet.zip", result.GetProperty("archive").GetString());
        Assert.Equal(FleetBackupFormat.Schema, result.GetProperty("schema").GetInt32());
    }

    // Test kind: collaboration test.
    [Theory]
    [InlineData("""{"archive":"/imports/fleet.zip","replace":true}""", true)]
    [InlineData("""{"archive":"/imports/fleet.zip","replace":false}""", false)]
    [InlineData("""{"archive":"/imports/fleet.zip","force":true}""", true)]
    [InlineData("""{"archive":"/imports/fleet.zip","force":false}""", false)]
    [InlineData("""{"archive":"/imports/fleet.zip","replace":true,"force":false}""", true)]
    [InlineData("""{"archive":"/imports/fleet.zip","replace":false,"force":true}""", true)]
    public void ImportDispatchesExplicitReplaceOrForceOptionToImportPort(string parameters, bool expected)
    {
        // Arrange
        using var harness = new Harness();

        // Act
        _ = Json(harness.Dispatch("import", parameters));

        // Assert
        Assert.Equal(["/imports/fleet.zip"], harness.Import.Calls);
        Assert.Equal([expected], harness.Import.ReplaceFlags);
    }

    // Test kind: collaboration test.
    [Fact]
    public void ImportRequiresAnArchivePath()
    {
        // Arrange
        using var harness = new Harness();

        // Act
        FleetException error = Assert.Throws<FleetException>(() => harness.Dispatch("import", "{}"));

        // Assert
        Assert.Equal("invalid_params", error.Code);
        Assert.Empty(harness.Import.Calls);
    }

    // Test kind: collaboration test.
    [Fact]
    public void ImportToolRoutesThroughTheGenericToolPipeline()
    {
        // Arrange
        using var harness = new Harness();

        // Act
        JsonElement result = Json(harness.Dispatch(
            "tool",
            """{"name":"fleet_import","session":"ses_import","input":{"archive":"/imports/tool.zip","replace":true}}"""));

        // Assert
        Assert.Equal(["/imports/tool.zip"], harness.Import.Calls);
        Assert.Equal([true], harness.Import.ReplaceFlags);
        var content = result.GetProperty("content").GetString()!;
        using var document = JsonDocument.Parse(content);
        Assert.Equal("/imports/tool.zip", document.RootElement.GetProperty("archive").GetString());
        Assert.Equal(FleetBackupFormat.Schema, document.RootElement.GetProperty("schema").GetInt32());
    }

    // Test kind: collaboration test.
    [Fact]
    public void FactoryUsesTheInjectedImportPortFactory()
    {
        // Arrange
        using var harness = new Harness();
        var import = new RecordingImportPort();
        IEngine engine = harness.CreateEngine(importPorts: _ => import);
        using var parameters = JsonDocument.Parse("""{"archive":"/imports/factory.zip"}""");

        // Act
        JsonElement result = Json(engine.Dispatch("import", parameters.RootElement));

        // Assert
        Assert.Equal(["/imports/factory.zip"], import.Calls);
        Assert.Equal("/imports/factory.zip", result.GetProperty("archive").GetString());
    }

    // Test kind: collaboration test.
    [Fact]
    public void ImportReplaceFailsCleanlyWhenNoRestoreHandlerIsConfigured()
    {
        // Arrange
        var port = new FleetImportPort(null!, "/repo");

        // Act
        FleetException error = Assert.Throws<FleetException>(() => port.Import("/imports/fleet.zip", replaceMode: true));

        // Assert
        Assert.Equal("backup_unavailable", error.Code);
    }

    // Test kind: collaboration test.
    [Fact]
    public void ImportFailsCleanlyWhenNoImportPortIsConfigured()
    {
        // Arrange
        using var harness = new Harness();
        FleetEngine engine = harness.CreateEngineWithoutImport();
        using var parameters = JsonDocument.Parse("""{"archive":"/imports/fleet.zip"}""");

        // Act
        FleetException error = Assert.Throws<FleetException>(() => engine.Dispatch("import", parameters.RootElement));

        // Assert
        Assert.Equal("backup_unavailable", error.Code);
    }

    [Fact]
    public void LoopTickerDeniesAClaimWhilePaused()
    {
        // Arrange
        using var harness = new Harness();
        _ = harness.Loop.Pause("maintenance");

        // Act
        JsonElement result = Json(harness.Dispatch("loop_ticker", """{"action":"claim","owner":"plugin","pid":7}"""));

        // Assert
        Assert.False(result.GetBoolean());
        Assert.False(File.Exists(FleetRoot.TickerPath(harness.Root)));
    }

    // Test kind: collaboration test.
    [Fact]
    public void ClearBoardPoolDelegatesToTheInjectedConnectionPoolForTheFixtureRoot()
    {
        // Arrange
        var pool = new RecordingBoardConnectionPool();
        using var harness = new Harness(pool);

        // Act
        harness.ClearBoardPool();

        // Assert
        Assert.Equal([harness.Root], pool.Cleared);
    }

    // Test kind: collaboration test.
    [Fact]
    public void DisposingTheHarnessClearsTheBoardPoolForTheFixtureRoot()
    {
        // Arrange
        var pool = new RecordingBoardConnectionPool();
        var harness = new Harness(pool);

        // Act
        harness.Dispose();

        // Assert
        Assert.Equal([harness.Root], pool.Cleared);
    }

    private static JsonElement Json(object value) =>
        JsonElement.Parse(JsonSerializer.Serialize(value, FleetJson.Options));

    private sealed class RecordingBoardConnectionPool : IBoardConnectionPool
    {
        public List<string> Cleared { get; } = [];

        public void Clear(string root) => Cleared.Add(root);
    }

    private sealed class RecordingBackupPort : IEngineBackupPort
    {
        public List<(string Archive, bool IncludeConfig)> Calls { get; } = [];

        public ExportFleetResult Export(string archive, bool includeConfig)
        {
            Calls.Add((archive, includeConfig));
            return new ExportFleetResult
            {
                Archive = archive,
                Schema = FleetBackupFormat.Schema,
                Format = FleetBackupFormat.Format,
                IncludesConfig = includeConfig,
                Warnings = includeConfig ? [FleetBackupFormat.ConfigWarning] : [],
                Entries = [],
            };
        }
    }

    private sealed class RecordingImportPort : IEngineImportPort
    {
        public List<string> Calls { get; } = [];

        public List<bool> ReplaceFlags { get; } = [];

        public ImportFleetResult Import(string archive, bool replace = false)
        {
            Calls.Add(archive);
            ReplaceFlags.Add(replace);
            return new ImportFleetResult
            {
                Archive = archive,
                Schema = FleetBackupFormat.Schema,
                Format = FleetBackupFormat.Format,
                Entries = [],
            };
        }
    }

    private sealed class AdjustableClock(DateTimeOffset start) : IClock
    {
        public DateTimeOffset Now { get; set; } = start;

        public DateTimeOffset UtcNow => Now;

        public void Sleep(TimeSpan duration) => Now += duration;
    }

    private sealed class Harness : IDisposable
    {
        private readonly FleetEngine _engine;
        private readonly EnginePorts _ports;
        private readonly IBoardConnectionPool _boardPool;

        public Harness()
            : this(new RecordingBoardConnectionPool())
        {
        }

        public Harness(IBoardConnectionPool boardPool)
        {
            _boardPool = boardPool;
            Root = Path.Combine(Path.GetTempPath(), "oc-fleet-engine-coverage-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            GitRunner.Ensure(Root, "init", "-q", "--initial-branch=main");
            GitRunner.Ensure(Root, "config", "user.email", "fleet@example.test");
            GitRunner.Ensure(Root, "config", "user.name", "Fleet Test");
            GitRunner.Ensure(Root, "config", "commit.gpgsign", "false");
            File.WriteAllText(Path.Combine(Root, "README.md"), "base\n");
            GitRunner.Ensure(Root, "add", "README.md");
            GitRunner.Ensure(Root, "-c", "commit.gpgsign=false", "commit", "-q", "-m", "initial");
            _ = FleetInitializer.Initialize(Root, new SystemClock(), new SystemGitProbe(), TestFiles.FileSystem);
            var clock = new SystemClock();
            Loop = new FleetLoop(Root, clock, TestBoards.Source(new SystemGitProbe()), TestFiles.FileSystem);
            var paths = new FleetRootPaths(TestFiles.FileSystem);
            _ports = new EnginePorts(
                new FleetBoardSource(paths, TestBoards.Source(new SystemGitProbe()), clock, TestFiles.FileSystem, new SystemGitProbe()),
                paths,
                new SystemEngineEnvironment(),
                new FleetGitRunner(new SystemGitProbe()),
                new SystemEngineProcesses(TestProcesses.Runner()),
                new FleetCapacityProbe(new SystemGitProbe(), TestFiles.FileSystem, clock),
                new FleetConfigLoader(TestFiles.FileSystem),
                clock,
                new FleetLoopPort(Root, clock, TestFiles.FileSystem),
                new FleetTickerPort(Root, clock, TestFiles.FileSystem),
                new FleetSyncPort(
                    Root,
                    clock,
                    new SystemGitProbe(),
                    TestProcesses.Runner(),
                    TestFiles.FileSystem),
                new FleetRulesPort(Root, clock, TestFiles.FileSystem),
                new FleetPostmortemsPort(Root, clock, TestFiles.FileSystem),
                new FleetGlossaryPort(Root, clock, TestFiles.FileSystem),
                new FleetRuleReviewsPort(Root, clock, TestFiles.FileSystem),
                new FleetBoardReviewsPort(
                    Root,
                    clock,
                    TestFiles.FileSystem,
                    new SqliteBoardTaskProbe(TestFiles.FileSystem, clock)),
                new FleetInitializerPort(new SystemGitProbe(), TestFiles.FileSystem, clock),
                new FleetQuotaPort(TestProcesses.Runner(), clock, TestFiles.FileSystem),
                new SpawnTarget(new SystemGitProbe(), TestFiles.FileSystem),
                Backup,
                Import);
            StallClock = new AdjustableClock(DateTimeOffset.UtcNow);
            _engine = new FleetEngine(Root, _ports with { Clock = StallClock }, Attachments);
        }

        public FleetEngine CreateEngineWithoutBackup() => new(Root, _ports with { Backup = null }, Attachments);

        public FleetEngine CreateEngineWithoutImport() => new(Root, _ports with { Import = null }, Attachments);

        public IEngine CreateEngine(
            Func<string, IEngineBackupPort>? backupPorts = null,
            Func<string, IEngineImportPort>? importPorts = null,
            Func<IBoardSource, IBoardSource>? wrapBoards = null,
            IProcessRunner? processes = null)
            => CreateFactory(backupPorts, importPorts, wrapBoards, processes).Create(Root);

        public static FleetEngineFactory CreateFactory(
            Func<string, IEngineBackupPort>? backupPorts = null,
            Func<string, IEngineImportPort>? importPorts = null,
            Func<IBoardSource, IBoardSource>? wrapBoards = null,
            IProcessRunner? processes = null)
        {
            var git = new SystemGitProbe();
            IProcessRunner runner = processes ?? TestProcesses.Runner();
            var clock = new SystemClock();
            var factory = new FleetEngineFactory(
                new FleetRootPaths(TestFiles.FileSystem),
                new FleetGitRunner(git),
                new SystemEngineProcesses(runner),
                new SystemEngineEnvironment(),
                new FleetCapacityProbe(git, TestFiles.FileSystem, clock),
                new FleetConfigLoader(TestFiles.FileSystem),
                clock,
                (wrapBoards ?? (static source => source))(new SqliteBoardSource(
                    git,
                    runner,
                    new SystemDeliveryProcess(runner, git),
                    TestFiles.FileSystem,
                    clock)),
                new SqliteBoardStoreFactory(),
                new SqliteBoardProbe(TestFiles.FileSystem),
                git,
                git,
                runner,
                TestFiles.FileSystem,
                backupPorts,
                importPorts);
            return factory;
        }

        public string Root { get; }

        /// <summary>The engine's own clock; tests advance it to age the stall watchdog.</summary>
        public AdjustableClock StallClock { get; }

        private static AttachmentSourceResolver Attachments => new(HostAttachmentFileSystem.CreateDefault());

        public FleetLoop Loop { get; }

        public RecordingBackupPort Backup { get; } = new();

        public RecordingImportPort Import { get; } = new();

        public PeakHourObservation? ObservePeakHours() => _engine.ObservePeakHours();

        public LoopStallLogEntry? ObserveLoopStall() => _engine.ObserveLoopStall();

        public object Dispatch(string method, string? parameters = null)
        {
            if (parameters is null)
            {
                return _engine.Dispatch(method, default);
            }

            using var document = JsonDocument.Parse(parameters);
            return _engine.Dispatch(method, document.RootElement);
        }

        public void ClearBoardPool() => _boardPool.Clear(Root);

        public void Dispose()
        {
            ClearBoardPool();
            try
            {
                Directory.Delete(Root, recursive: true);
            }
            catch (IOException)
            {
                // A leftover temporary repository is harmless.
            }
            catch (UnauthorizedAccessException)
            {
                // A leftover temporary repository is harmless.
            }
        }
    }
}
