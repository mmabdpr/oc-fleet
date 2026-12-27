using OcFleet.Core;
using OcFleet.Core.Logging;
using OcFleet.Diagnostics;
using OcFleet.Diagnostics.LogStorage;
using OcFleet.Engine;

namespace OcFleet.Tests;

/// <summary>
/// Tests for the write-and-read-back logging probe and its engine wiring.
/// Port behavior uses fakes; the store round trip and the active-identity
/// regression use a real temporary directory because they cross the file
/// system boundary.
/// </summary>
public sealed class LoggingWriteProbeTests
{
    // Test kind: collaboration test. The probe writes exactly one marker
    // event through the write port and reads it back by its correlation id.
    [Fact]
    public async Task ProbeWritesOneMarkerThroughTheWritePortAndQueriesItsCorrelation()
    {
        // Arrange
        var write = new FakeWrite(LogAdmission.Accepted);
        var query = new FakeQuery(new LogPage([], null, LogPageStatus.Available));
        var probe = new LogWriteProbe(write, _ => Task.CompletedTask, query, "engine");

        // Act
        await probe.RunAsync();

        // Assert
        LogEventSpec spec = Assert.Single(write.Specs);
        Assert.Equal("logging.write_probe", spec.EventCode);
        Assert.Equal("engine", spec.Fields.Values["process"].Text);
        Assert.Equal(write.Contexts[0].CorrelationId, Assert.Single(query.Filters).CorrelationId);
    }

    // Test kind: state-based unit test, table-driven over the closed failure set.
    [Theory]
    [InlineData(LogAdmission.Filtered, LogPageStatus.Available, false, LogWriteProbeStatus.LevelFiltered)]
    [InlineData(LogAdmission.Dropped, LogPageStatus.Available, false, LogWriteProbeStatus.Dropped)]
    [InlineData(LogAdmission.Accepted, LogPageStatus.Available, true, LogWriteProbeStatus.Dropped)]
    [InlineData(LogAdmission.Accepted, LogPageStatus.Busy, false, LogWriteProbeStatus.Unreadable)]
    [InlineData(LogAdmission.Accepted, LogPageStatus.Unavailable, false, LogWriteProbeStatus.Unreadable)]
    [InlineData(LogAdmission.Accepted, LogPageStatus.Available, false, LogWriteProbeStatus.NotPersisted)]
    public async Task ProbeReportsTheClosedFailureStatus(
        LogAdmission admission,
        LogPageStatus pageStatus,
        bool flushFails,
        LogWriteProbeStatus expected)
    {
        // Arrange
        var probe = new LogWriteProbe(
            new FakeWrite(admission),
            _ => flushFails ? Task.FromException(new LogFlushException()) : Task.CompletedTask,
            new FakeQuery(new LogPage([], null, pageStatus)),
            "engine");

        // Act
        LogWriteProbeResult result = await probe.RunAsync();

        // Assert
        Assert.Equal(expected, result.Status);
        Assert.False(result.Ok);
        Assert.NotEmpty(result.Detail);
    }

    // Test kind: contract test. Permission and other I/O failures are never
    // converted into a probe status.
    [Fact]
    public async Task ProbePropagatesStorageAccessErrors()
    {
        // Arrange
        var probe = new LogWriteProbe(
            new FakeWrite(LogAdmission.Accepted),
            _ => Task.CompletedTask,
            new FakeQuery(new UnauthorizedAccessException()),
            "engine");

        // Act
        Func<Task<LogWriteProbeResult>> act = () => probe.RunAsync();

        // Assert
        await Assert.ThrowsAsync<UnauthorizedAccessException>(act);
    }

    // Test kind: true external-boundary integration test (real directory).
    // The marker survives the real pipeline flush and is read back.
    [Fact]
    public async Task ProbeRoundTripsThroughTheRealStore()
    {
        // Arrange
        var root = Directory.CreateTempSubdirectory("oc-fleet-probe-").FullName;
        EngineLoggingBackend backend = EngineLoggingComposition.Open(new LogStoreLayout(root));
        var probe = new LogWriteProbe(
            backend.Pipeline,
            backend.Pipeline.FlushAsync,
            backend.Query!,
            "engine");

        try
        {
            // Act
            LogWriteProbeResult result = await probe.RunAsync();

            // Assert
            Assert.Equal(LogWriteProbeStatus.Ok, result.Status);
            Assert.True(result.Ok);
        }
        finally
        {
            await backend.Pipeline.DisposeAsync();
            backend.Store?.Dispose();
            Directory.Delete(root, recursive: true);
        }
    }

    // Test kind: true external-boundary integration test (real directory).
    // Root-cause regression: each stopped engine left an open segment that was
    // never sealed, so after 32 runs the store rejected every new writer and
    // logs silently stopped. Starting an engine now seals abandoned segments.
    [Fact]
    public async Task StartAfterManyPriorEngineRunsStillPersistsEvents()
    {
        // Arrange
        var root = Directory.CreateTempSubdirectory("oc-fleet-probe-runs-").FullName;
        var layout = new LogStoreLayout(root);
        for (var run = 0; run < 34; run++)
        {
            var previous = new EngineLoggingRuntime(layout);
            await previous.StartAsync(12);
            await previous.StopAsync(12, TimeSpan.Zero);
        }

        var runtime = new EngineLoggingRuntime(layout);

        try
        {
            // Act
            await runtime.StartAsync(12);

            // Assert
            Assert.Null(runtime.StartupProbeFailure);
            Assert.True(runtime.Probe().Ok);
        }
        finally
        {
            await runtime.StopAsync(12, TimeSpan.Zero);
            Directory.Delete(root, recursive: true);
        }
    }

    // Test kind: collaboration test. A store that flushes but never returns
    // the marker is reported loudly at startup and by the doctor probe.
    [Fact]
    public async Task StartWhenTheMarkerIsNotReadableReportsTheStartupFailure()
    {
        // Arrange
        var maintenance = new FakeMaintenance();
        var runtime = new EngineLoggingRuntime(
            new LogStoreLayout("engine-runtime-probe-failure"),
            _ => Backend(new FakeQuery(new LogPage([], null, LogPageStatus.Available)), maintenance, "store"));

        try
        {
            // Act
            await runtime.StartAsync(12);

            // Assert
            Assert.Equal(1, maintenance.RunOnceCalls);
            Assert.Equal("the probe event was flushed but is absent from the store", runtime.StartupProbeFailure);
            Assert.Equal(LogWriteProbeStatus.NotPersisted, runtime.Probe().Status);
        }
        finally
        {
            await runtime.StopAsync(12, TimeSpan.Zero);
        }
    }

    // Test kind: state-based unit test. A healthy probe clears the failure.
    [Fact]
    public async Task StopClearsTheProbeState()
    {
        // Arrange
        var runtime = new EngineLoggingRuntime(
            new LogStoreLayout("engine-runtime-probe-stop"),
            _ => Backend(new FakeQuery(new LogPage([], null, LogPageStatus.Available)), null, "store"));
        await runtime.StartAsync(12);

        // Act
        await runtime.StopAsync(12, TimeSpan.Zero);

        // Assert
        Assert.Null(runtime.StartupProbeFailure);
        Assert.Contains("has not started", runtime.Probe().Detail, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test. Without a persistent store the doctor
    // probe names the closed fallback reason instead of pretending success.
    [Fact]
    public async Task ProbeWithTheFallbackSinkNamesTheFallbackReason()
    {
        // Arrange
        var runtime = new EngineLoggingRuntime(
            new LogStoreLayout("engine-runtime-probe-fallback"),
            _ => Backend(null, null, null) with { FallbackReason = "store_busy" });
        await runtime.StartAsync(12);

        try
        {
            // Act
            LogWriteProbeResult result = runtime.Probe();

            // Assert
            Assert.Equal(LogWriteProbeStatus.Dropped, result.Status);
            Assert.Contains("store_busy", result.Detail, StringComparison.Ordinal);
        }
        finally
        {
            await runtime.StopAsync(12, TimeSpan.Zero);
        }
    }

    // Test kind: state-based unit test. A disabled facade has no probe state.
    [Fact]
    public void NullEngineLoggingHasNoStartupProbeFailure()
    {
        // Arrange
        var logging = new NullEngineLogging();

        // Act
        var failure = logging.StartupProbeFailure;

        // Assert
        Assert.Null(failure);
    }

    private static EngineLoggingBackend Backend(
        ILogQuery? query,
        ILogMaintenance? maintenance,
        string? store) =>
        BuildBackend(() => new EngineLoggingBackend(
            new LogPipeline(
                new NullLogSink(),
                new BoundedLogBuffer(LogQueueLimits.Producer, new MonitorLogQueueGate()),
                LogCatalog.CreateCore(),
                new FleetRedactor(),
                new SystemClock(),
                new SystemLogTimeSource(),
                new LogPipelineOptions
                {
                    Instance = LogPipelineOptions.NewInstanceId(),
                    Build = "0.8.1",
                    Process = LogProcess.Engine,
                }),
            CreateStore(store),
            null)
        {
            Query = query,
            Maintenance = maintenance,
        });

    private static EngineLoggingBackend BuildBackend(
        Func<EngineLoggingBackend> create) => create();

    private static FakeDisposable? CreateStore(string? store) =>
        store is null ? null : new FakeDisposable();

    private sealed class FakeDisposable : IDisposable
    {
        public void Dispose()
        {
        }
    }

    private sealed class FakeMaintenance : ILogMaintenance
    {
        public int RunOnceCalls { get; private set; }

        public ValueTask RunOnceAsync(CancellationToken cancellationToken)
        {
            RunOnceCalls++;
            return ValueTask.CompletedTask;
        }

        public ValueTask SealStaleAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

        public ValueTask ApplyRetentionAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
    }

    private sealed class FakeWrite(LogAdmission admission) : ILogWrite
    {
        public List<LogEventSpec> Specs { get; } = [];

        public List<OperationContext> Contexts { get; } = [];

        public bool IsEnabled(LogLevel level) => true;

        public LogAdmission TryEmit(LogEventSpec spec, OperationContext context, LogFields? fields = null)
        {
            Specs.Add(spec);
            Contexts.Add(context);
            return admission;
        }
    }

    private sealed class FakeQuery : ILogQuery
    {
        private readonly LogPage? page;
        private readonly Exception? failure;

        public FakeQuery(LogPage page) => this.page = page;

        public FakeQuery(Exception failure) => this.failure = failure;

        public List<LogFilter> Filters { get; } = [];

        public LogPage ReadPage(LogFilter filter, LogCursor? cursor, int limit)
        {
            Filters.Add(filter);
            return failure is null ? page! : throw failure;
        }
    }
}
