using System.Text.Json;
using OcFleet.Core.Logging;
using OcFleet.Diagnostics;
using OcFleet.Diagnostics.LogStorage;
using OcFleet.Engine;

namespace OcFleet.Tests;

/// <summary>
/// State-based unit, collaboration, and contract tests for the engine logging
/// facade and its composition-root runtime. True file-system and lock
/// boundaries live in <see cref="EngineLoggingBoundaryTests"/>.
/// </summary>
public sealed class EngineLoggingTests
{
    // Test kind: state-based unit test.
    [Fact]
    public void EngineLogRequiresAWritePort()
    {
        // Act
        ArgumentNullException exception = Assert.Throws<ArgumentNullException>(() => new EngineLog(null!));

        // Assert
        Assert.Equal("write", exception.ParamName);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void EngineLogRequiresAReferenceHasher()
    {
        // Arrange
        var write = new RecordingLogWrite();

        // Act
        ArgumentNullException exception = Assert.Throws<ArgumentNullException>(
            () => new EngineLog(write, null!));

        // Assert
        Assert.Equal("refHasher", exception.ParamName);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void HostStartedEmitsTheCatalogedLifecycleEvent()
    {
        // Arrange
        var write = new RecordingLogWrite();
        var log = new EngineLog(write);

        // Act
        log.HostStarted(12);

        // Assert
        LogEventSpec spec = Assert.Single(write.Specs);
        Assert.Equal("engine.host.start", spec.EventCode);
        Assert.Equal(LogLevel.Info, spec.Level);
        Assert.Equal(12, spec.Fields.Values["protocol"].IntegerValue);
        Assert.Equal(32, write.LastContext!.CorrelationId.Length);
    }

    // Test kind: state-based unit test. The peak-hour decision reports the
    // pause state and, when active, the window token only.
    [Theory]
    [InlineData(true, "01:00-04:00", "paused", "01:00-04:00")]
    [InlineData(false, null, "running", null)]
    public void PeakHourDecisionEmitsTheStateAndOptionalWindow(
        bool active,
        string? window,
        string expectedState,
        string? expectedWindow)
    {
        // Arrange
        var write = new RecordingLogWrite();
        var log = new EngineLog(write);

        // Act
        log.PeakHourDecision(log.NewOperation(), active, window);

        // Assert
        LogEventSpec spec = Assert.Single(write.Specs);
        Assert.Equal("engine.peak_hours.decision", spec.EventCode);
        Assert.Equal(expectedState, spec.Fields.Values["state"].Text);
        Assert.Equal(expectedWindow is not null, spec.Fields.Values.ContainsKey("window"));
    }

    // Test kind: state-based unit test. A stall record carries the decision
    // fields and the restart outcome only when present, never a session
    // attribute.
    [Theory]
    [InlineData("restarted", true)]
    [InlineData(null, false)]
    public void LoopStallEmitsTheDecisionFieldsAndOptionalOutcome(string? outcome, bool hasOutcome)
    {
        // Arrange
        var write = new RecordingLogWrite();
        var log = new EngineLog(write);

        // Act
        log.LoopStall(log.NewOperation(), new LoopStallLogEntry("outcome", "stalled", 10, 700.9, outcome));

        // Assert
        LogEventSpec spec = Assert.Single(write.Specs);
        Assert.Equal("engine.loop.stall", spec.EventCode);
        Assert.Equal("outcome", spec.Fields.Values["action"].Text);
        Assert.Equal("stalled", spec.Fields.Values["state"].Text);
        Assert.Equal(10, spec.Fields.Values["threshold_minutes"].IntegerValue);
        Assert.Equal(700, spec.Fields.Values["silent_seconds"].IntegerValue);
        Assert.Equal(hasOutcome, spec.Fields.Values.ContainsKey("outcome"));
        Assert.False(spec.Fields.Values.ContainsKey("loop_session"));
    }

    // Test kind: state-based unit test. A loop stall decision is admitted by the
    // shipped catalog through the real pipeline as one warn record with the
    // documented fields, no raw loop session, and the hashed session reference
    // carried by the operation context.
    [Fact]
    public async Task LoopStallIsAdmittedByTheShippedCatalogWithARedactedSession()
    {
        // Arrange
        var sink = new TestLogSink();
        var options = new LogPipelineOptions
        {
            Instance = LogPipelineOptions.NewInstanceId(),
            Build = "0.8.1",
            Process = LogProcess.Engine,
            MinimumLevel = LogLevel.Debug,
        };
        await using LogPipeline pipeline = LoggingComposition.CreatePipeline(
            options,
            sink,
            TestClocks.Fixed(LoggingFixtures.Timestamp));
        var log = new EngineLog(pipeline, new RecordingLogRefHasher());
        OperationContext operation = log.NewOperation(sessionId: "session-raw");

        // Act
        log.LoopStall(operation, new LoopStallLogEntry("outcome", "stalled", 10, 700.9, "restarted"));
        await pipeline.FlushAsync();

        // Assert
        LogPipelineStats stats = pipeline.Stats();
        Assert.Equal(0, stats.Drops.Filtered(LogDropReason.InvalidEvent));
        Assert.Equal(1, stats.Accepted);
        LogRecord record = Assert.Single(sink.Snapshot());
        Assert.Equal("engine.loop.stall", record.Event);
        Assert.Equal(LogLevel.Warn, record.Level);
        Assert.Equal(LogSubsystem.Method, record.Subsystem);
        Assert.Equal("outcome", record.Attributes.Values["action"].Text);
        Assert.Equal("stalled", record.Attributes.Values["state"].Text);
        Assert.Equal(10, record.Attributes.Values["threshold_minutes"].IntegerValue);
        Assert.Equal(700, record.Attributes.Values["silent_seconds"].IntegerValue);
        Assert.Equal("restarted", record.Attributes.Values["outcome"].Text);
        Assert.False(record.Attributes.Values.ContainsKey("loop_session"));
        Assert.Equal("33333333333333333333333333333333", record.SessionRef);
        var serialized = LogRecordJson.SerializeToString(record);
        Assert.DoesNotContain("session-raw", serialized, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test. A lifecycle event retries a transient
    // admission rejection once and then succeeds.
    [Fact]
    public void HostStartedRetriesATransientAdmissionRejection()
    {
        // Arrange
        var write = new RecordingLogWrite();
        write.Admissions.Enqueue(LogAdmission.Dropped);
        var log = new EngineLog(write);

        // Act
        log.HostStarted(12);

        // Assert
        Assert.Equal(2, write.Specs.Count);
        Assert.All(write.Specs, spec => Assert.Equal("engine.host.start", spec.EventCode));
    }

    // Test kind: state-based unit test. Lifecycle emission is bounded: three
    // rejected admissions stop the retry loop instead of spinning.
    [Fact]
    public void HostStartedStopsAfterThreeRejectedAdmissions()
    {
        // Arrange
        var write = new RecordingLogWrite();
        write.Admissions.Enqueue(LogAdmission.Dropped);
        write.Admissions.Enqueue(LogAdmission.Filtered);
        write.Admissions.Enqueue(LogAdmission.Dropped);
        var log = new EngineLog(write);

        // Act
        log.HostStarted(12);

        // Assert
        Assert.Equal(3, write.Specs.Count);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void HostStoppedEmitsTheProtocolAndUptime()
    {
        // Arrange
        var write = new RecordingLogWrite();
        var log = new EngineLog(write);

        // Act
        log.HostStopped(12, TimeSpan.FromMilliseconds(2_500));

        // Assert
        LogEventSpec spec = Assert.Single(write.Specs);
        Assert.Equal("engine.host.stop", spec.EventCode);
        Assert.Equal(12, spec.Fields.Values["protocol"].IntegerValue);
        Assert.Equal(2_500, spec.Fields.Values["uptime_ms"].IntegerValue);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("logging.pipeline.start")]
    [InlineData("logging.pipeline.stop")]
    public void PipelineLifecycleEventsCarryTheEngineProcess(string expected)
    {
        // Arrange
        var write = new RecordingLogWrite();
        var log = new EngineLog(write);

        // Act
        if (expected == "logging.pipeline.start")
        {
            log.PipelineStarted();
        }
        else
        {
            log.PipelineStopped();
        }

        // Assert
        LogEventSpec spec = Assert.Single(write.Specs);
        Assert.Equal(expected, spec.EventCode);
        Assert.Equal("engine", spec.Fields.Values["process"].Text);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void RequestRejectedIncludesTheMethodWhenKnown()
    {
        // Arrange
        var write = new RecordingLogWrite();
        var log = new EngineLog(write);

        OperationContext operation = log.NewOperation();

        // Act
        log.RequestRejected(operation, "add", "invalid_params");

        // Assert
        LogEventSpec spec = Assert.Single(write.Specs);
        Assert.Equal("engine.request.rejected", spec.EventCode);
        Assert.Equal(LogLevel.Warn, spec.Level);
        Assert.Equal("add", spec.Fields.Values["method"].Text);
        Assert.Equal("invalid_params", spec.Fields.Values["reason"].Text);
        Assert.Same(operation, write.LastContext);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void RequestRejectedOmitsTheMethodWhenUnknown()
    {
        // Arrange
        var write = new RecordingLogWrite();
        var log = new EngineLog(write);

        OperationContext operation = log.NewOperation();

        // Act
        log.RequestRejected(operation, null, "invalid_request");

        // Assert
        LogEventSpec spec = Assert.Single(write.Specs);
        Assert.False(spec.Fields.Values.ContainsKey("method"));
        Assert.Equal("invalid_request", spec.Fields.Values["reason"].Text);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void CommandDispatchEmitsTheCommandEvent()
    {
        // Arrange
        var write = new RecordingLogWrite();
        var log = new EngineLog(write);
        OperationContext operation = log.NewOperation();

        // Act
        log.Dispatch(operation, EngineDispatchKind.Command, "add", LogOutcome.Ok, 42, errorCode: null);

        // Assert
        LogEventSpec spec = Assert.Single(write.Specs);
        Assert.Equal("engine.command.dispatch", spec.EventCode);
        Assert.Equal(LogLevel.Info, spec.Level);
        Assert.Equal(LogOutcome.Ok, spec.Outcome);
        Assert.Equal(42, spec.DurationMicroseconds);
        Assert.Equal("add", spec.Fields.Values["method"].Text);
        Assert.Null(spec.ErrorCode);
        Assert.Same(operation, write.LastContext);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void QueryDispatchEmitsTheDebugQueryEvent()
    {
        // Arrange
        var write = new RecordingLogWrite();
        var log = new EngineLog(write);
        OperationContext operation = log.NewOperation();

        // Act
        log.Dispatch(operation, EngineDispatchKind.Query, "list", LogOutcome.Error, 7, "fleet_error");

        // Assert
        LogEventSpec spec = Assert.Single(write.Specs);
        Assert.Equal("engine.query.dispatch", spec.EventCode);
        Assert.Equal(LogLevel.Debug, spec.Level);
        Assert.Equal(LogOutcome.Error, spec.Outcome);
        Assert.Equal("list", spec.Fields.Values["method"].Text);
        Assert.Equal("fleet_error", spec.ErrorCode);
        Assert.Same(operation, write.LastContext);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void UserActionEmitsTheCatalogedActionEvent()
    {
        // Arrange
        var write = new RecordingLogWrite();
        var log = new EngineLog(write);
        OperationContext operation = log.NewOperation();

        // Act
        log.UserAction(operation, "submit", LogOutcome.Error);

        // Assert
        LogEventSpec spec = Assert.Single(write.Specs);
        Assert.Equal("ui.action.invoke", spec.EventCode);
        Assert.Equal(LogOutcome.Error, spec.Outcome);
        Assert.Equal("plugin", spec.Fields.Values["origin"].Text);
        Assert.Equal("submit", spec.Fields.Values["action"].Text);
        Assert.Equal(["action", "origin"], spec.Fields.Values.Keys.Order().ToArray());
        Assert.True(LogCatalog.CreateCore().TryGet(spec.EventCode, out LogEventDefinition? definition));
        Assert.Null(definition.AliasOf);
        Assert.True(definition.AcceptsFields(spec.Fields));
        Assert.True(definition.AllowsOutcome(spec.Outcome));
        Assert.Same(operation, write.LastContext);
    }

    // Test kind: collaboration test. With the real pipeline serialized so
    // admission cannot drop, a command dispatch and its user action are both
    // admitted with one operation's correlation and hashed references. The
    // process test allows request-path records to be absent only when the
    // non-blocking queue reports contention; this test pins the emission
    // sequence itself without that timing race.
    [Fact]
    public async Task CommandDispatchAndUserActionAreAdmittedThroughTheShippedPipeline()
    {
        // Arrange
        var sink = new TestLogSink();
        var options = new LogPipelineOptions
        {
            Instance = LogPipelineOptions.NewInstanceId(),
            Build = "0.8.1",
            Process = LogProcess.Engine,
            MinimumLevel = LogLevel.Debug,
        };
        await using var pipeline = new LogPipeline(
            sink,
            new BoundedLogBuffer(LogQueueLimits.Producer, new SerializedLogQueueGate()),
            LogCatalog.CreateCore(),
            new FleetRedactor(),
            TestClocks.Fixed(LoggingFixtures.Timestamp),
            new SystemLogTimeSource(),
            options);
        var log = new EngineLog(pipeline, new RecordingLogRefHasher());
        OperationContext operation = log.NewOperation(
            correlationId: "0123456789abcdef0123456789abcdef",
            workspace: "/repo/root",
            taskId: "task-raw",
            sessionId: "session-raw");

        // Act
        log.Dispatch(operation, EngineDispatchKind.Command, "loop_pause", LogOutcome.Ok, 12, null);
        log.UserAction(operation, "loop_pause", LogOutcome.Ok);
        await pipeline.FlushAsync();

        // Assert
        IReadOnlyList<LogRecord> records = sink.Snapshot();
        LogRecord dispatch = Assert.Single(records, record => record.Event == "engine.command.dispatch");
        Assert.Equal(LogLevel.Info, dispatch.Level);
        Assert.Equal(LogSubsystem.Method, dispatch.Subsystem);
        Assert.Equal(LogOutcome.Ok, dispatch.Outcome);
        Assert.Equal("loop_pause", dispatch.Attributes.Values["method"].Text);
        Assert.Equal("0123456789abcdef0123456789abcdef", dispatch.CorrelationId);
        Assert.Equal("11111111111111111111111111111111", dispatch.WorkspaceRef);
        Assert.Equal("22222222222222222222222222222222", dispatch.TaskRef);
        Assert.Equal("33333333333333333333333333333333", dispatch.SessionRef);
        LogRecord action = Assert.Single(records, record => record.Event == "ui.action.invoke");
        Assert.Equal(LogLevel.Info, action.Level);
        Assert.Equal(LogSubsystem.Ui, action.Subsystem);
        Assert.Equal(LogOutcome.Ok, action.Outcome);
        Assert.Equal("plugin", action.Attributes.Values["origin"].Text);
        Assert.Equal("loop_pause", action.Attributes.Values["action"].Text);
        Assert.Equal("0123456789abcdef0123456789abcdef", action.CorrelationId);
        Assert.Equal("11111111111111111111111111111111", action.WorkspaceRef);
        Assert.Equal("22222222222222222222222222222222", action.TaskRef);
        Assert.Equal("33333333333333333333333333333333", action.SessionRef);
        Assert.Equal(0, pipeline.Stats().Drops.Dropped(LogDropReason.QueueContention));
    }

    // Test kind: state-based unit test.
    [Fact]
    public void LoggingFallbackEmitsTheFallbackReason()
    {
        // Arrange
        var write = new RecordingLogWrite();
        var log = new EngineLog(write);

        // Act
        log.LoggingFallback("store_busy");

        // Assert
        LogEventSpec spec = Assert.Single(write.Specs);
        Assert.Equal("engine.logging.fallback", spec.EventCode);
        Assert.Equal("store_busy", spec.Fields.Values["reason"].Text);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ConfigReloadedEventCarriesOnlyTheRevision()
    {
        // Arrange
        var write = new RecordingLogWrite();
        var log = new EngineLog(write);
        OperationContext operation = log.NewOperation();

        // Act
        log.ConfigReloaded(operation, 3);

        // Assert
        LogEventSpec spec = Assert.Single(write.Specs);
        Assert.Equal("engine.config.reloaded", spec.EventCode);
        Assert.Equal(3, spec.Fields.Values["revision"].IntegerValue);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ConfigReloadRejectedEventCarriesOnlyTheClosedReason()
    {
        // Arrange
        var write = new RecordingLogWrite();
        var log = new EngineLog(write);
        OperationContext operation = log.NewOperation();

        // Act
        log.ConfigReloadRejected(operation, "invalid_config");

        // Assert
        LogEventSpec spec = Assert.Single(write.Specs);
        Assert.Equal("engine.config.reload_rejected", spec.EventCode);
        Assert.Equal("invalid_config", spec.Fields.Values["reason"].Text);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ReportDropsEmitsOneWarningPerNonZeroReason()
    {
        // Arrange
        var write = new RecordingLogWrite();
        var log = new EngineLog(write);
        var drops = new LogDropTelemetry(
            new long[Enum.GetValues<LogLevel>().Length],
            new long[Enum.GetValues<LogDropReason>().Length],
            new long[Enum.GetValues<LogLevel>().Length],
            DropCounts(LogDropReason.QueueFull, 3L, LogDropReason.SinkFailure, 2L));

        // Act
        log.ReportDrops(drops);

        // Assert
        Assert.Equal(2, write.Specs.Count);
        Assert.All(write.Specs, spec => Assert.Equal("logging.pipeline.dropped", spec.EventCode));
        Assert.Equal(
            ["queue_full", "sink_failure"],
            write.Specs.Select(spec => spec.Fields.Values["reason"].Text!).ToArray());
        Assert.Equal(
            [3L, 2L],
            write.Specs.Select(spec => spec.Fields.Values["count"].IntegerValue).ToArray());
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ReportDropsEmitsNothingWhenEveryReasonIsZero()
    {
        // Arrange
        var write = new RecordingLogWrite();
        var log = new EngineLog(write);
        var drops = new LogDropTelemetry(
            new long[Enum.GetValues<LogLevel>().Length],
            new long[Enum.GetValues<LogDropReason>().Length],
            new long[Enum.GetValues<LogLevel>().Length],
            new long[Enum.GetValues<LogDropReason>().Length]);

        // Act
        log.ReportDrops(drops);

        // Assert
        Assert.Empty(write.Specs);
    }

    // Test kind: state-based unit test. A repeated report of the same totals
    // does not duplicate the warning that was already recorded.
    [Fact]
    public void ReportDropsDoesNotRepeatTotalsAlreadyReported()
    {
        // Arrange
        var write = new RecordingLogWrite();
        var log = new EngineLog(write);
        LogDropTelemetry drops = DropTelemetry(LogDropReason.QueueFull, 3L);
        log.ReportDrops(drops);

        // Act
        log.ReportDrops(drops);

        // Assert
        Assert.Single(write.Specs);
    }

    // Test kind: state-based unit test. Only the growth since the previous
    // report is emitted, so a long-running host does not repeat old totals.
    [Fact]
    public void ReportDropsEmitsOnlyNewCounts()
    {
        // Arrange
        var write = new RecordingLogWrite();
        var log = new EngineLog(write);
        log.ReportDrops(DropTelemetry(LogDropReason.QueueFull, 3L));

        // Act
        log.ReportDrops(DropTelemetry(LogDropReason.QueueFull, 7L));

        // Assert
        Assert.Equal(2, write.Specs.Count);
        Assert.Equal(4, write.Specs[^1].Fields.Values["count"].IntegerValue);
    }

    // Test kind: state-based unit test. A report that the queue refuses is
    // retried on the next report instead of being marked as already recorded.
    [Fact]
    public void ReportDropsRetriesAfterFailedAdmission()
    {
        // Arrange
        var write = new RecordingLogWrite();
        for (var attempt = 0; attempt < 3; attempt++)
        {
            write.Admissions.Enqueue(LogAdmission.Dropped);
        }

        var log = new EngineLog(write);
        LogDropTelemetry drops = DropTelemetry(LogDropReason.QueueFull, 3L);
        log.ReportDrops(drops);

        // Act
        log.ReportDrops(drops);

        // Assert
        Assert.Equal(4, write.Specs.Count);
        Assert.Equal(3, write.Specs[^1].Fields.Values["count"].IntegerValue);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData(null, null)]
    [InlineData("invalid_request", "invalid_request")]
    [InlineData("invalid_params", "invalid_params")]
    [InlineData("unknown_method", "unknown_method")]
    [InlineData("fleet_error", "fleet_error")]
    [InlineData("internal_error", "internal_error")]
    [InlineData("invalid_task", "fleet_error")]
    public void NormalizeDispatchErrorClosesTheErrorDomain(string? input, string? expected)
    {
        // Act
        var actual = EngineLog.NormalizeDispatchError(input);

        // Assert
        Assert.Equal(expected, actual);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData(null, "engine_error")]
    [InlineData("invalid_request", "invalid_request")]
    [InlineData("invalid_params", "invalid_params")]
    [InlineData("unknown_method", "unknown_method")]
    [InlineData("backup_locked", "engine_error")]
    public void RejectionReasonClosesTheRejectionDomain(string? input, string expected)
    {
        // Act
        var actual = EngineLog.RejectionReason(input);

        // Assert
        Assert.Equal(expected, actual);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData(null, false)]
    [InlineData("invalid_request", true)]
    [InlineData("invalid_params", true)]
    [InlineData("unknown_method", true)]
    [InlineData("fleet_error", false)]
    [InlineData("internal_error", false)]
    [InlineData("invalid_task", false)]
    public void RejectionCodesKeepTheRequestShapeMeaning(string? input, bool expected)
    {
        // Act
        var actual = EngineLog.IsRejectionReason(input);

        // Assert
        Assert.Equal(expected, actual);
    }

    // Test kind: contract test. Every event the engine emits must be admitted
    // by the shipped catalog with the emitted fields, outcomes, and errors.
    [Fact]
    public void EngineEventsAreAdmittedByTheShippedCatalog()
    {
        // Arrange
        var catalog = LogCatalog.CreateCore();
        LogEventSpec[] specs = new[]
        {
            new LogEventSpec("engine.host.start", LogLevel.Info, fields: ProtocolFields()),
            new LogEventSpec("engine.host.stop", LogLevel.Info, fields: UptimeFields()),
            new LogEventSpec(
                "engine.command.dispatch",
                LogLevel.Info,
                LogOutcome.Ok,
                10,
                fields: MethodFields("add")),
            new LogEventSpec(
                "engine.command.dispatch",
                LogLevel.Info,
                LogOutcome.Error,
                10,
                errorCode: "fleet_error",
                fields: MethodFields("add")),
            new LogEventSpec(
                "engine.query.dispatch",
                LogLevel.Debug,
                LogOutcome.Error,
                10,
                errorCode: "invalid_request",
                fields: MethodFields("list")),
            new LogEventSpec("engine.user.action", LogLevel.Info, LogOutcome.Ok, fields: MethodFields("submit")),
            new LogEventSpec("engine.loop.stall", LogLevel.Warn, fields: StallFields("restarted")),
            new LogEventSpec("engine.loop.stall", LogLevel.Warn, fields: StallFields(null)),
            new LogEventSpec("engine.request.rejected", LogLevel.Warn, fields: MethodFields("add")),
            new LogEventSpec("engine.logging.fallback", LogLevel.Warn, fields: FallbackFields()),
        };

        // Act
        var admitted = specs
            .Select(spec => catalog.TryGet(spec.EventCode, out LogEventDefinition? definition)
                && definition.AcceptsFields(spec.Fields)
                && (spec.ErrorCode is null || definition.AllowedErrors.Contains(spec.ErrorCode))
                && definition.AllowsOutcome(spec.Outcome))
            .ToArray();

        // Assert
        Assert.All(admitted, Assert.True);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("ping")]
    [InlineData("status")]
    [InlineData("loop_status")]
    [InlineData("loop_candidate_read")]
    [InlineData("sync_plan")]
    [InlineData("show")]
    [InlineData("open_attachment")]
    [InlineData("doctor")]
    public void ReadMethodsClassifyAsQueries(string method)
    {
        // Act
        EngineDispatchKind kind = EngineMethods.Classify(method);

        // Assert
        Assert.Equal(EngineDispatchKind.Query, kind);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("init")]
    [InlineData("add")]
    [InlineData("submit")]
    [InlineData("refine")]
    [InlineData("quota")]
    [InlineData("delivery")]
    [InlineData("export")]
    [InlineData("loop_candidate_clear")]
    [InlineData("unknown")]
    public void WriteMethodsClassifyAsCommands(string method)
    {
        // Act
        EngineDispatchKind kind = EngineMethods.Classify(method);

        // Assert
        Assert.Equal(EngineDispatchKind.Command, kind);
    }

    // Test kind: state-based unit test. Every name in the query catalog is
    // classified as a query.
    [Fact]
    public void QueryCatalogContainsOnlyQueryClassifications()
    {
        // Act
        EngineDispatchKind[] classified = EngineMethods.QueryNames
            .Select(EngineMethods.Classify)
            .Distinct()
            .ToArray();

        // Assert
        Assert.Equal([EngineDispatchKind.Query], classified);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ScalarRequestsKeepTheirMethodAndClassification()
    {
        // Arrange
        using var document = JsonDocument.Parse("{}");

        // Act
        EngineDispatchClass dispatch = EngineMethods.ClassifyRequest("list", document.RootElement);

        // Assert
        Assert.Equal(EngineDispatchKind.Query, dispatch.Kind);
        Assert.Equal("list", dispatch.Method);
    }

    // Test kind: state-based unit test. The generic tool wrapper is labeled by
    // the wrapped fleet_* operation, not by the wrapper name.
    [Theory]
    [InlineData("fleet_add", "Command", "add")]
    [InlineData("fleet_quota", "Command", "quota")]
    [InlineData("fleet_submit", "Command", "submit")]
    [InlineData("fleet_list", "Query", "list")]
    [InlineData("fleet_show", "Query", "show")]
    public void ToolRequestsUnwrapTheWrappedMethod(
        string name,
        string expectedKind,
        string expectedMethod)
    {
        // Arrange
        using var document = JsonDocument.Parse($"{{\"name\":\"{name}\"}}");

        // Act
        EngineDispatchClass dispatch = EngineMethods.ClassifyRequest("tool", document.RootElement);

        // Assert
        Assert.Equal(expectedKind, dispatch.Kind.ToString());
        Assert.Equal(expectedMethod, dispatch.Method);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("{}")]
    [InlineData("{\"name\":7}")]
    [InlineData("{\"name\":\"board\"}")]
    [InlineData("{\"name\":\"fleet_\"}")]
    [InlineData("{\"name\":\"other_tool\"}")]
    [InlineData("5")]
    public void MalformedToolRequestsRemainCommandsNamedTool(string parameters)
    {
        // Arrange
        using var document = JsonDocument.Parse(parameters);

        // Act
        EngineDispatchClass dispatch = EngineMethods.ClassifyRequest("tool", document.RootElement);

        // Assert
        Assert.Equal(EngineDispatchKind.Command, dispatch.Kind);
        Assert.Equal("tool", dispatch.Method);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void OperationsUseIndependentCorrelations()
    {
        // Arrange
        var log = new EngineLog(new RecordingLogWrite());
        OperationContext first = log.NewOperation();

        // Act
        OperationContext second = log.NewOperation();

        // Assert
        Assert.NotEqual(first.CorrelationId, second.CorrelationId);
        Assert.NotEqual(first.SpanId, second.SpanId);
    }

    // Test kind: collaboration test. One request operation carries the inbound
    // correlation id and only the hashed reference pseudonyms from the port, so
    // the raw identifiers never enter the operation context.
    [Fact]
    public void NewOperationPropagatesInboundCorrelationAndHashedReferences()
    {
        // Arrange
        var write = new RecordingLogWrite();
        var hasher = new RecordingLogRefHasher();
        var log = new EngineLog(write, hasher);
        const string correlation = "0123456789abcdef0123456789abcdef";

        // Act
        OperationContext operation = log.NewOperation(
            correlation,
            "/workspace/raw",
            "task-raw",
            "session-raw");

        // Assert
        Assert.Equal(correlation, operation.CorrelationId);
        Assert.Equal("11111111111111111111111111111111", operation.WorkspaceRef);
        Assert.Equal("22222222222222222222222222222222", operation.TaskRef);
        Assert.Equal("33333333333333333333333333333333", operation.SessionRef);
        Assert.Equal(
            [
                (LogRefKind.Workspace, "/workspace/raw"),
                (LogRefKind.Task, "task-raw"),
                (LogRefKind.Session, "session-raw"),
            ],
            hasher.Calls);
        Assert.NotEqual("/workspace/raw", operation.WorkspaceRef);
        Assert.NotEqual("task-raw", operation.TaskRef);
        Assert.NotEqual("session-raw", operation.SessionRef);
    }

    // Test kind: state-based unit test. An absent or blank inbound correlation
    // id falls back to a fresh lowercase trace id.
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void NewOperationGeneratesCorrelationWhenInboundIsMissingOrBlank(string? inbound)
    {
        // Arrange
        var log = new EngineLog(new RecordingLogWrite());

        // Act
        OperationContext operation = log.NewOperation(inbound);

        // Assert
        Assert.Equal(32, operation.CorrelationId.Length);
        Assert.Matches("^[0-9a-f]{32}$", operation.CorrelationId);
        Assert.NotEqual(new string('0', 32), operation.CorrelationId);
    }

    // Test kind: state-based unit test. Without a salt-backed hasher, every
    // reference stays absent rather than falling back to a raw identifier.
    [Fact]
    public void NewOperationLeavesReferencesAbsentWhenTheHasherHasNoReference()
    {
        // Arrange
        var log = new EngineLog(new RecordingLogWrite());
        const string correlation = "fedcba9876543210fedcba9876543210";

        // Act
        OperationContext operation = log.NewOperation(
            correlation,
            "/workspace/raw",
            "task-raw",
            "session-raw");

        // Assert
        Assert.Equal(correlation, operation.CorrelationId);
        Assert.Null(operation.WorkspaceRef);
        Assert.Null(operation.TaskRef);
        Assert.Null(operation.SessionRef);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void LoggingParametersUseNestedToolInput()
    {
        // Arrange
        using var document = JsonDocument.Parse(
            "{\"name\":\"fleet_show\",\"input\":{\"id\":\"T-1\"}}");

        // Act
        JsonElement parameters = EngineMethods.LoggingParameters("tool", document.RootElement);

        // Assert
        Assert.Equal("T-1", parameters.GetProperty("id").GetString());
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("tool", "[]")]
    [InlineData("tool", "{\"name\":\"fleet_show\"}")]
    [InlineData("tool", "{\"input\":7}")]
    [InlineData("show", "{\"id\":\"T-1\"}")]
    public void LoggingParametersFallBackToTheRequestParameters(string method, string json)
    {
        // Arrange
        using var document = JsonDocument.Parse(json);

        // Act
        JsonElement parameters = EngineMethods.LoggingParameters(method, document.RootElement);

        // Assert
        Assert.Equal(document.RootElement.GetRawText(), parameters.GetRawText());
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("ping", "{\"id\":\"T-1\"}", null)]
    [InlineData("show", "[]", null)]
    [InlineData("show", "{}", null)]
    [InlineData("show", "{\"id\":7}", null)]
    [InlineData("show", "{\"id\":\"   \"}", null)]
    [InlineData("show", "{\"id\":\"T-1\"}", "T-1")]
    [InlineData("assume", "{\"task_id\":\"T-2\",\"id\":\"ignored\"}", "T-2")]
    [InlineData("assume", "{\"id\":\"T-2\"}", null)]
    [InlineData("red", "{\"id\":\"T-2\"}", "T-2")]
    [InlineData("green", "{\"id\":\"T-2\"}", "T-2")]
    [InlineData("tdd_skip", "{\"id\":\"T-2\"}", "T-2")]
    public void TaskIdentifierUsesTheTaskScopedParameter(
        string method,
        string json,
        string? expected)
    {
        // Arrange
        using var document = JsonDocument.Parse(json);

        // Act
        var identifier = EngineMethods.TaskIdentifier(method, document.RootElement);

        // Assert
        Assert.Equal(expected, identifier);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("show", "{\"session\":\"session-a\"}", "{\"session\":\"session-a\"}", "session-a")]
    [InlineData("show", "{\"session\":\"session-a\"}", "{\"session\":7}", null)]
    [InlineData("show", "{\"session\":\"session-a\"}", "{}", null)]
    [InlineData("tool", "{\"session\":\"top-session\"}", "{}", "top-session")]
    [InlineData("tool", "{\"session\":7}", "{}", null)]
    [InlineData("tool", "{}", "[]", null)]
    [InlineData("tool", "{\"session\":\"   \"}", "{}", null)]
    [InlineData("show", "{\"session\":\"session-a\"}", "{\"session\":\"   \"}", null)]
    public void SessionIdentifierPrefersTheLoggingParametersAndFallsBackForToolRequests(
        string method,
        string parametersJson,
        string loggingParametersJson,
        string? expected)
    {
        // Arrange
        using var parameters = JsonDocument.Parse(parametersJson);
        using var loggingParameters = JsonDocument.Parse(loggingParametersJson);

        // Act
        var identifier = EngineMethods.SessionIdentifier(
            method,
            parameters.RootElement,
            loggingParameters.RootElement);

        // Assert
        Assert.Equal(expected, identifier);
    }

    // Test kind: collaboration test. Start opens the backend lazily through the
    // injected factory and marks the runtime started.
    [Fact]
    public async Task StartOpensTheBackendWithTheStoreLayout()
    {
        // Arrange
        var layout = new LogStoreLayout("engine-runtime-start");
        var sink = new TestLogSink();
        ILogStoreLayout? captured = null;
        var runtime = new EngineLoggingRuntime(
            layout,
            value =>
            {
                captured = value;
                return Backend(sink, new TrackingDisposable());
            });

        try
        {
            // Act
            await runtime.StartAsync(12);

            // Assert
            Assert.Same(layout, captured);
            Assert.NotNull(runtime.Log);
            Assert.True(runtime.UsesPersistentStore);
        }
        finally
        {
            await runtime.StopAsync(12, TimeSpan.Zero);
        }
    }

    // Test kind: collaboration test. The runtime passes the backend's
    // reference hasher to the engine log so operations carry hashed refs.
    [Fact]
    public async Task StartUsesTheBackendReferenceHasher()
    {
        // Arrange
        var hasher = new RecordingLogRefHasher();
        var sink = new TestLogSink();
        var runtime = new EngineLoggingRuntime(
            new LogStoreLayout("engine-runtime-reference-hasher"),
            _ => Backend(sink) with { RefHasher = hasher });
        await runtime.StartAsync(12);

        try
        {
            // Act
            OperationContext operation = runtime.Log.NewOperation(
                "0123456789abcdef0123456789abcdef",
                "/workspace/raw",
                "task-raw",
                "session-raw");

            // Assert
            Assert.NotNull(operation.WorkspaceRef);
            Assert.NotNull(operation.TaskRef);
            Assert.NotNull(operation.SessionRef);
            Assert.Equal(3, hasher.Calls.Count);
        }
        finally
        {
            await runtime.StopAsync(12, TimeSpan.Zero);
        }
    }

    // Test kind: collaboration test. Shutdown flushes the lifecycle events in
    // order, disposes the store, and releases the started state.
    [Fact]
    public async Task StopFlushesLifecycleEventsAndDisposesTheStore()
    {
        // Arrange
        var sink = new TestLogSink();
        using var store = new TrackingDisposable();
        var runtime = new EngineLoggingRuntime(
            new LogStoreLayout("engine-runtime-stop"),
            _ => Backend(sink, store));
        await runtime.StartAsync(12);

        // Act
        await runtime.StopAsync(12, TimeSpan.FromSeconds(3));

        // Assert
        Assert.Equal(
            [
                "logging.pipeline.start",
                "engine.host.start",
                "engine.host.stop",
                "logging.pipeline.stop",
            ],
            sink.Snapshot()
                .Select(record => record.Event)
                .Where(evt => evt != "logging.pipeline.dropped")
                .ToArray());
        Assert.True(store.Disposed);
        Assert.False(runtime.UsesPersistentStore);
        Assert.Throws<InvalidOperationException>(() => runtime.Log);
    }

    // Test kind: collaboration test. A persistently failing sink flush is
    // bounded by the pipeline retry budget and never aborts host shutdown.
    [Fact]
    public async Task StopSurvivesABoundedSinkFlushFailure()
    {
        // Arrange
        var sink = new TestLogSink { FailFlushes = int.MaxValue };
        var options = new LogPipelineOptions
        {
            Instance = LogPipelineOptions.NewInstanceId(),
            Build = "0.8.1",
            Process = LogProcess.Engine,
            SinkRetryAttempts = 1,
            SinkRetryDelay = TimeSpan.FromMilliseconds(1),
            SinkRetryBudget = TimeSpan.FromMilliseconds(10),
        };
        using var store = new TrackingDisposable();
        var runtime = new EngineLoggingRuntime(
            new LogStoreLayout("engine-runtime-flush-failure"),
            _ => Backend(sink, store, options: options));
        await runtime.StartAsync(12);

        // Act
        await runtime.StopAsync(12, TimeSpan.Zero);

        // Assert
        Assert.True(store.Disposed);
        Assert.False(runtime.UsesPersistentStore);
    }

    // Test kind: state-based unit test. The no-op engine log accepts every
    // event shape without throwing; each theory case performs one call.
    [Theory]
    [InlineData("pipeline-start")]
    [InlineData("host-start")]
    [InlineData("dispatch")]
    [InlineData("user-action")]
    [InlineData("rejected")]
    [InlineData("peak-hours")]
    [InlineData("loop-stall")]
    [InlineData("config-reloaded")]
    [InlineData("config-rejected")]
    [InlineData("fallback")]
    [InlineData("host-stop")]
    [InlineData("pipeline-stop")]
    public void NullEngineLogDoesNotThrowForEveryEvent(string eventName)
    {
        // Arrange
        var log = new NullEngineLog();
        OperationContext operation = log.NewOperation();

        // Act
        Exception exception = Record.Exception(() =>
            InvokeNullEngineLog(log, operation, eventName));

        // Assert
        Assert.Null(exception);
    }

    // Test kind: collaboration test. The facade exposes the closed fallback
    // reason so the host can report it without a persistent sink.
    [Theory]
    [InlineData(null)]
    [InlineData("store_busy")]
    [InlineData("store_unavailable")]
    public async Task StartExposesTheConfiguredFallbackReason(string? fallback)
    {
        // Arrange
        var runtime = new EngineLoggingRuntime(
            new LogStoreLayout("engine-runtime-fallback-reason"),
            _ => Backend(new TestLogSink(), store: null, fallback));

        try
        {
            // Act
            await runtime.StartAsync(12);

            // Assert
            Assert.Equal(fallback, runtime.FallbackReason);
        }
        finally
        {
            await runtime.StopAsync(12, TimeSpan.Zero);
        }
    }

    // Test kind: collaboration test. A fallback backend still emits the
    // cataloged fallback event during the lifecycle.
    [Theory]
    [InlineData(null)]
    [InlineData("store_busy")]
    [InlineData("store_unavailable")]
    public async Task StopEmitsTheFallbackEventOnlyWhenConfigured(string? fallback)
    {
        // Arrange
        var sink = new TestLogSink();
        var runtime = new EngineLoggingRuntime(
            new LogStoreLayout("engine-runtime-fallback"),
            _ => Backend(sink, store: null, fallback));
        await runtime.StartAsync(12);

        // Act
        await runtime.StopAsync(12, TimeSpan.Zero);

        // Assert
        var events = sink.Snapshot().Select(record => record.Event).ToArray();
        Assert.Equal(fallback is not null, events.Contains("engine.logging.fallback"));
        Assert.Null(runtime.FallbackReason);
    }

    // Test kind: collaboration test. Shutdown emits the host stop before the
    // pipeline stop and reports any drop accounting in between.
    [Fact]
    public async Task StopEmitsTheStopEventAfterHostStop()
    {
        // Arrange
        var sink = new TestLogSink();
        var runtime = new EngineLoggingRuntime(
            new LogStoreLayout("engine-runtime-drops"),
            _ => Backend(sink));
        await runtime.StartAsync(12);

        // Act
        await runtime.StopAsync(12, TimeSpan.Zero);

        // Assert
        var events = sink.Snapshot().Select(record => record.Event).ToArray();
        Assert.Equal("logging.pipeline.stop", events[^1]);
        Assert.Contains("engine.host.stop", events);
        Assert.True(
            Array.IndexOf(events, "engine.host.stop") < Array.IndexOf(events, "logging.pipeline.stop"));
    }

    // Test kind: collaboration test.
    [Fact]
    public async Task StartRejectsASecondStart()
    {
        // Arrange
        var runtime = new EngineLoggingRuntime(
            new LogStoreLayout("engine-runtime-double-start"),
            _ => Backend(new TestLogSink()));
        await runtime.StartAsync(12);

        try
        {
            // Act
            InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(
                async () => await runtime.StartAsync(12));

            // Assert
            Assert.Equal("engine logging is already started", exception.Message);
        }
        finally
        {
            await runtime.StopAsync(12, TimeSpan.Zero);
        }
    }

    // Test kind: collaboration test.
    [Fact]
    public async Task StopRejectsAnUnstartedRuntime()
    {
        // Arrange
        var runtime = new EngineLoggingRuntime(
            new LogStoreLayout("engine-runtime-stop-before-start"),
            _ => Backend(new TestLogSink()));

        // Act
        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await runtime.StopAsync(12, TimeSpan.Zero));

        // Assert
        Assert.Equal("engine logging has not started", exception.Message);
    }

    // Test kind: state-based unit test. Reporting drops before the pipeline is
    // started is a no-op, not a failure.
    [Fact]
    public void ReportDropsBeforeStartIsANoOp()
    {
        // Arrange
        var runtime = new EngineLoggingRuntime(
            new LogStoreLayout("engine-runtime-report-before-start"),
            _ => Backend(new TestLogSink()));

        // Act
        Exception exception = Record.Exception(runtime.ReportDrops);

        // Assert
        Assert.Null(exception);
        Assert.Null(runtime.FallbackReason);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void RuntimeRequiresALayout()
    {
        // Act
        ArgumentNullException exception = Assert.Throws<ArgumentNullException>(
            () => new EngineLoggingRuntime(null!, _ => Backend(new TestLogSink())));

        // Assert
        Assert.Equal("layout", exception.ParamName);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void RuntimeRequiresAnOpenFactory()
    {
        // Act
        ArgumentNullException exception = Assert.Throws<ArgumentNullException>(
            () => new EngineLoggingRuntime(new LogStoreLayout("engine-runtime-null"), null!));

        // Assert
        Assert.Equal("open", exception.ParamName);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void StoreAvailabilityClassifiesOwnedOpenFailures(bool expected)
    {
        // Arrange
        Exception exception = expected
            ? new LogStoreBusyException()
            : new InvalidOperationException("unexpected");

        // Act
        var actual = EngineLoggingComposition.IsStoreUnavailable(exception);

        // Assert
        Assert.Equal(expected, actual);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData(typeof(IOException), true)]
    [InlineData(typeof(UnauthorizedAccessException), true)]
    [InlineData(typeof(InvalidDataException), true)]
    [InlineData(typeof(LogStoreBusyException), true)]
    [InlineData(typeof(InvalidOperationException), false)]
    public void StoreAvailabilityCoversEveryOwnedFailureType(Type exceptionType, bool expected)
    {
        // Arrange
        var exception = (Exception)Activator.CreateInstance(exceptionType)!;

        // Act
        var actual = EngineLoggingComposition.IsStoreUnavailable(exception);

        // Assert
        Assert.Equal(expected, actual);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void FallbackReasonMarksABusyStore()
    {
        // Act
        var reason = EngineLoggingComposition.FallbackReason(new LogStoreBusyException());

        // Assert
        Assert.Equal("store_busy", reason);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void FallbackReasonMarksEveryOtherOpenFailureUnavailable()
    {
        // Act
        var reason = EngineLoggingComposition.FallbackReason(new IOException("disk"));

        // Assert
        Assert.Equal("store_unavailable", reason);
    }

    // Test kind: collaboration test. An owned layout that denies access makes
    // the composition root fall back instead of failing engine startup.
    [Fact]
    public async Task OpenFallsBackOnUnauthorizedAccess()
    {
        // Arrange
        var layout = new ThrowingLayout(new UnauthorizedAccessException("denied"));

        // Act
        EngineLoggingBackend backend = EngineLoggingComposition.Open(layout);

        try
        {
            // Assert
            Assert.Equal("store_unavailable", backend.FallbackReason);
            Assert.Null(backend.Store);
        }
        finally
        {
            await backend.Pipeline.DisposeAsync();
        }
    }

    // Test kind: collaboration test. A failure that is not an owned store-open
    // failure is a programming error and must not be hidden by the fallback.
    [Fact]
    public void OpenPropagatesAnUnexpectedStoreFailure()
    {
        // Arrange
        var layout = new ThrowingLayout(new InvalidOperationException("unexpected"));

        // Act
        InvalidOperationException exception = Assert.Throws<InvalidOperationException>(
            () => EngineLoggingComposition.Open(layout));

        // Assert
        Assert.Equal("unexpected", exception.Message);
    }

    // Test kind: state-based unit test. The null logging facade accepts an
    // ingress batch with zero counters and reports not stored.
    [Fact]
    public void NullEngineLoggingIngestReturnsEmptyNotStoredAcknowledgment()
    {
        // Arrange
        var logging = new NullEngineLogging();
        using var document = JsonDocument.Parse("{\"origin\":\"plugin\",\"records\":[]}");

        // Act
        EngineLogIngressResult result = logging.Ingest(document.RootElement, "/workspace");

        // Assert
        Assert.Equal(0, result.Accepted);
        Assert.Equal(0, result.Filtered);
        Assert.Equal(0, result.Dropped);
        Assert.False(result.Stored);
        Assert.Equal("debug", result.MinLevel);
    }

    // Test kind: state-based unit test. Ingest before the runtime starts is
    // rejected like every other runtime access.
    [Fact]
    public void RuntimeIngestRejectsAnUnstartedRuntime()
    {
        // Arrange
        var runtime = new EngineLoggingRuntime(
            new LogStoreLayout("engine-runtime-ingest-before-start"),
            _ => Backend(new TestLogSink()));
        using var document = JsonDocument.Parse("{\"origin\":\"plugin\",\"records\":[]}");

        // Act
        InvalidOperationException exception = Assert.Throws<InvalidOperationException>(
            () => runtime.Ingest(document.RootElement, "/workspace"));

        // Assert
        Assert.Equal("engine logging has not started", exception.Message);
    }

    // Test kind: collaboration test. The runtime routes ingress through the
    // engine pipeline, stamping engine-owned record fields and hashed refs
    // with no dispatch, user-action, or rejection self-events.
    [Fact]
    public async Task RuntimeIngestStampsRecordsAndUsesBackendHasherAndCatalog()
    {
        // Arrange
        var sink = new TestLogSink();
        var options = new LogPipelineOptions
        {
            Instance = LogPipelineOptions.NewInstanceId(),
            Build = "0.8.1",
            Process = LogProcess.Engine,
            MinimumLevel = LogLevel.Debug,
        };
        var hasher = new RecordingLogRefHasher();
        var runtime = new EngineLoggingRuntime(
            new LogStoreLayout("engine-runtime-ingest"),
            _ => Backend(sink, options: options) with { RefHasher = hasher });
        await runtime.StartAsync(12);
        EngineLogIngressResult result;
        try
        {
            using var document = JsonDocument.Parse(
                """
                {
                  "root": "/repo",
                  "origin": "gui",
                  "records": [
                    {
                      "event": "plugin.rpc.call",
                      "corr": "0123456789abcdef0123456789abcdef",
                      "span": "0123456789abcdef",
                      "parent": "fedcba9876543210",
                      "task": "raw-task-id",
                      "session": "raw-session-id",
                      "attrs": { "method": "fleet.status" }
                    }
                  ]
                }
                """);

            // Act
            result = runtime.Ingest(document.RootElement, "/repo/root");
        }
        finally
        {
            await runtime.StopAsync(12, TimeSpan.Zero);
        }

        // Assert
        Assert.Equal(1, result.Accepted);
        Assert.Equal(0, result.Filtered);
        Assert.Equal(0, result.Dropped);
        Assert.True(result.Stored);
        Assert.Equal("debug", result.MinLevel);
        IReadOnlyList<LogRecord> records = sink.Snapshot();
        LogRecord record = Assert.Single(records, item => item.Event == "plugin.rpc.call");
        Assert.Equal(LogProcess.Engine, record.Process);
        Assert.Equal(options.Instance, record.Instance);
        Assert.Equal("0.8.1", record.Build);
        Assert.Equal(LoggingFixtures.Timestamp, record.Timestamp);
        Assert.True(record.Sequence >= 1);
        Assert.Equal(LogSubsystem.Rpc, record.Subsystem);
        Assert.Equal(LogLevel.Info, record.Level);
        Assert.Equal("gui", record.Attributes.Values["origin"].Text);
        Assert.Equal("fleet.status", record.Attributes.Values["method"].Text);
        Assert.Equal("0123456789abcdef0123456789abcdef", record.CorrelationId);
        Assert.Equal("0123456789abcdef", record.SpanId);
        Assert.Equal("fedcba9876543210", record.ParentSpanId);
        Assert.Equal("11111111111111111111111111111111", record.WorkspaceRef);
        Assert.Equal("22222222222222222222222222222222", record.TaskRef);
        Assert.Equal("33333333333333333333333333333333", record.SessionRef);
        var serialized = LogRecordJson.SerializeToString(record);
        Assert.DoesNotContain("raw-task-id", serialized, StringComparison.Ordinal);
        Assert.DoesNotContain("raw-session-id", serialized, StringComparison.Ordinal);
        Assert.DoesNotContain("/repo/root", serialized, StringComparison.Ordinal);
        Assert.DoesNotContain(records, item => item.Event == "engine.command.dispatch");
        Assert.DoesNotContain(records, item => item.Event == "engine.user.action");
        Assert.DoesNotContain(records, item => item.Event == "engine.request.rejected");
    }

    // Test kind: collaboration test. The composition root rejects an empty
    // layout before touching the file system.
    [Fact]
    public void OpenRequiresALayout()
    {
        // Act
        ArgumentNullException exception = Assert.Throws<ArgumentNullException>(
            () => EngineLoggingComposition.Open(null!));

        // Assert
        Assert.Equal("layout", exception.ParamName);
    }

    private static void InvokeNullEngineLog(
        NullEngineLog log,
        OperationContext operation,
        string eventName)
    {
        if (TryInvokeLifecycle(log, eventName))
        {
            return;
        }

        InvokeOperation(log, operation, eventName);
    }

    private static bool TryInvokeLifecycle(NullEngineLog log, string eventName)
    {
        switch (eventName)
        {
            case "pipeline-start":
                log.PipelineStarted();
                return true;
            case "host-start":
                log.HostStarted(12);
                return true;
            case "fallback":
                log.LoggingFallback("store_busy");
                return true;
            case "host-stop":
                log.HostStopped(12, TimeSpan.Zero);
                return true;
            case "pipeline-stop":
                log.PipelineStopped();
                return true;
            default:
                return false;
        }
    }

    private static void InvokeOperation(
        NullEngineLog log,
        OperationContext operation,
        string eventName)
    {
        switch (eventName)
        {
            case "dispatch":
                log.Dispatch(operation, EngineDispatchKind.Command, "add", LogOutcome.Ok, 1, null);
                break;
            case "user-action":
                log.UserAction(operation, "add", LogOutcome.Ok);
                break;
            case "rejected":
                log.RequestRejected(operation, "add", "invalid_params");
                break;
            case "peak-hours":
                log.PeakHourDecision(operation, true, "01:00-04:00");
                break;
            case "loop-stall":
                log.LoopStall(operation, new LoopStallLogEntry("restart", "stalled", 10, 700, null));
                break;
            case "config-reloaded":
                log.ConfigReloaded(operation, 2);
                break;
            case "config-rejected":
                log.ConfigReloadRejected(operation, "invalid_config");
                break;
        }
    }

    private static EngineLoggingBackend Backend(
        TestLogSink sink,
        IDisposable? store = null,
        string? fallbackReason = null,
        LogPipelineOptions? options = null,
        LogCatalog? catalog = null) =>
        BuildBackend(() => new EngineLoggingBackend(
            new LogPipeline(
                sink,
                new BoundedLogBuffer(LogQueueLimits.Producer, new MonitorLogQueueGate()),
                LogCatalog.CreateCore(),
                new FleetRedactor(),
                TestClocks.Fixed(LoggingFixtures.Timestamp),
                new SystemLogTimeSource(),
                options ?? new LogPipelineOptions
                {
                    Instance = LogPipelineOptions.NewInstanceId(),
                    Build = "0.8.1",
                    Process = LogProcess.Engine,
                }),
            store,
            fallbackReason)
        {
            Sink = sink,
            Catalog = catalog ?? LogCatalog.CreateCore(),
        });

    private static EngineLoggingBackend BuildBackend(
        Func<EngineLoggingBackend> create) => create();

    private static LogFields ProtocolFields() =>
        LogFields.From(("protocol", LogValue.FromInteger(12)));

    private static LogFields UptimeFields() =>
        LogFields.From(
            ("protocol", LogValue.FromInteger(12)),
            ("uptime_ms", LogValue.FromInteger(2_500)));

    private static LogFields MethodFields(string method) =>
        LogFields.From(("method", LogValue.FromText(method)));

    private static LogFields FallbackFields() =>
        LogFields.From(("reason", LogValue.FromText("store_busy")));

    private static LogFields StallFields(string? outcome)
    {
        var fields = new List<(string, LogValue)>
        {
            ("action", LogValue.FromText("outcome")),
            ("state", LogValue.FromText("stalled")),
            ("threshold_minutes", LogValue.FromInteger(10)),
            ("silent_seconds", LogValue.FromInteger(700)),
        };
        if (outcome is not null)
        {
            fields.Add(("outcome", LogValue.FromText(outcome)));
        }

        return LogFields.From([.. fields]);
    }

    private static LogDropTelemetry DropTelemetry(params object[] pairs) =>
        new(
            new long[Enum.GetValues<LogLevel>().Length],
            new long[Enum.GetValues<LogDropReason>().Length],
            new long[Enum.GetValues<LogLevel>().Length],
            DropCounts(pairs));

    private static long[] DropCounts(params object[] pairs)
    {
        var counts = new long[Enum.GetValues<LogDropReason>().Length];
        for (var index = 0; index < pairs.Length; index += 2)
        {
            counts[(int)(LogDropReason)pairs[index]] = (long)pairs[index + 1];
        }

        return counts;
    }

    private sealed class RecordingLogRefHasher : ILogRefHasher
    {
        public List<(LogRefKind Kind, string? Identifier)> Calls { get; } = [];

        public string? Hash(LogRefKind kind, string? identifier)
        {
            Calls.Add((kind, identifier));
            return kind switch
            {
                LogRefKind.Workspace => "11111111111111111111111111111111",
                LogRefKind.Task => "22222222222222222222222222222222",
                LogRefKind.Session => "33333333333333333333333333333333",
                _ => null,
            };
        }
    }

    private sealed class RecordingLogWrite : ILogWrite
    {
        public List<LogEventSpec> Specs { get; } = [];

        public Queue<LogAdmission> Admissions { get; } = new();

        public OperationContext? LastContext { get; private set; }

        public bool IsEnabled(LogLevel level) => true;

        public LogAdmission TryEmit(
            LogEventSpec spec,
            OperationContext context,
            LogFields? fields = null)
        {
            Specs.Add(spec);
            LastContext = context;
            return Admissions.Count > 0 ? Admissions.Dequeue() : LogAdmission.Accepted;
        }
    }

    private sealed class TrackingDisposable : IDisposable
    {
        public bool Disposed { get; private set; }

        public void Dispose() => Disposed = true;
    }

    private sealed class ThrowingLayout(Exception exception) : ILogStoreLayout
    {
        public string Root => throw exception;

        public string SegmentsDirectory => throw exception;

        public string PositionsStatePath => throw exception;

        public string LockPath => throw exception;

        public string RetiredPath => throw exception;
    }
}
