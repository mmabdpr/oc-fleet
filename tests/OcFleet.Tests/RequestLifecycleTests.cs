using System.Diagnostics;
using OcFleet.Core.Logging;
using OcFleet.Engine;

#pragma warning disable CA1707 // Test names use underscores as readable separators

namespace OcFleet.Tests;

/// <summary>Request lifecycle tracker, log adapter, and catalog contract tests.</summary>
public sealed class RequestLifecycleTests
{
    private static long Ms(long milliseconds) => milliseconds * Stopwatch.Frequency / 1000;

    // Test kind: state-based unit test.
    [Fact]
    public void MeasureStart_BelowThreshold_OmitsBusyFields()
    {
        // Arrange
        var busy = new BusyRequest("add", Ms(0));

        // Act
        RequestStartTiming timing = RequestLifecycleTracker.MeasureStart(
            Ms(100),
            Ms(100 + RequestLifecycleTracker.BusyWaitThresholdMs),
            busy);

        // Assert
        Assert.Equal(RequestLifecycleTracker.BusyWaitThresholdMs, timing.QueueWaitMs);
        Assert.Null(timing.BusyMethod);
        Assert.Null(timing.BusyAgeMs);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void MeasureStart_AboveThreshold_ReportsBusyMethodAndAge()
    {
        // Arrange
        var busy = new BusyRequest("sync", Ms(10));

        // Act
        RequestStartTiming timing = RequestLifecycleTracker.MeasureStart(Ms(100), Ms(200), busy);

        // Assert
        Assert.Equal(100, timing.QueueWaitMs);
        Assert.Equal("sync", timing.BusyMethod);
        Assert.Equal(190, timing.BusyAgeMs);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void MeasureStart_AboveThresholdWithoutBusyEntry_OmitsBusyFields()
    {
        // Arrange
        var receivedAt = Ms(0);

        // Act
        RequestStartTiming timing = RequestLifecycleTracker.MeasureStart(receivedAt, Ms(500), null);

        // Assert
        Assert.Equal(500, timing.QueueWaitMs);
        Assert.Null(timing.BusyMethod);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ElapsedMs_BackwardsTimestamps_ClampToZero()
    {
        // Arrange
        var later = Ms(50);

        // Act
        var elapsed = RequestLifecycleTracker.ElapsedMs(later, Ms(10));

        // Assert
        Assert.Equal(0, elapsed);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void Begin_AllocatesSequentialRequestIds()
    {
        // Arrange
        var tracker = new RequestLifecycleTracker();

        // Act
        var ids = new[] { tracker.Begin(0).Id, tracker.Begin(0).Id };

        // Assert
        Assert.Equal(["r1", "r2"], ids);
    }

    // Test kind: collaboration test with a recording log.
    [Fact]
    public void Lifecycle_FinishedTwice_EmitsOneFinishedAndRemembersBusy()
    {
        // Arrange
        var tracker = new RequestLifecycleTracker();
        RequestLifecycle lifecycle = tracker.Begin(Ms(0));
        var write = new RecordingWrite();
        var log = new EngineLog(write);
        OperationContext operation = log.NewOperation();
        lifecycle.Received(log, operation, "add");
        lifecycle.Received(log, operation, "add");
        lifecycle.Started(log, operation, "add", Ms(5));

        // Act
        lifecycle.Finished(log, operation, "add", LogOutcome.Ok, null, Ms(20));
        lifecycle.Finished(log, operation, "add", LogOutcome.Ok, null, Ms(30));

        // Assert
        Assert.Equal(
            ["engine.request.received", "engine.request.started", "engine.request.finished"],
            write.Specs.Select(spec => spec.EventCode).ToArray());
        Assert.Equal(new BusyRequest("add", Ms(5)), tracker.Busy);
    }

    // Test kind: collaboration test with a recording log.
    [Fact]
    public void Lifecycle_FinishedWithoutStart_ReceivesFirstAndKeepsNoBusyEntry()
    {
        // Arrange
        var tracker = new RequestLifecycleTracker();
        RequestLifecycle lifecycle = tracker.Begin(Ms(0));
        var write = new RecordingWrite();
        var log = new EngineLog(write);

        // Act
        lifecycle.Finished(log, log.NewOperation(), null, LogOutcome.Error, "invalid_request", Ms(3));

        // Assert
        Assert.Equal(
            ["engine.request.received", "engine.request.finished"],
            write.Specs.Select(spec => spec.EventCode).ToArray());
        Assert.Null(tracker.Busy);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void RequestReceived_WithMethod_EmitsDebugEventWithIdAndMethod()
    {
        // Arrange
        var write = new RecordingWrite();
        var log = new EngineLog(write);

        // Act
        log.RequestReceived(log.NewOperation(), "r7", "list");

        // Assert
        LogEventSpec spec = Assert.Single(write.Specs);
        Assert.Equal("engine.request.received", spec.EventCode);
        Assert.Equal(LogLevel.Debug, spec.Level);
        Assert.Equal("r7", spec.Fields.Values["request_id"].Text);
        Assert.Equal("list", spec.Fields.Values["method"].Text);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void RequestStarted_WithBusy_EmitsWaitAndBusyFields()
    {
        // Arrange
        var write = new RecordingWrite();
        var log = new EngineLog(write);

        // Act
        log.RequestStarted(log.NewOperation(), "r2", "list", 80, "sync", 400);

        // Assert
        IReadOnlyDictionary<string, LogValue> fields = Assert.Single(write.Specs).Fields.Values;
        Assert.Equal(80, fields["queue_wait_ms"].IntegerValue);
        Assert.Equal("sync", fields["busy_method"].Text);
        Assert.Equal(400, fields["busy_age_ms"].IntegerValue);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void RequestStarted_WithoutBusy_OmitsBusyFields()
    {
        // Arrange
        var write = new RecordingWrite();
        var log = new EngineLog(write);

        // Act
        log.RequestStarted(log.NewOperation(), "r2", "list", 1, null, null);

        // Assert
        IReadOnlyDictionary<string, LogValue> fields = Assert.Single(write.Specs).Fields.Values;
        Assert.False(fields.ContainsKey("busy_method"));
        Assert.False(fields.ContainsKey("busy_age_ms"));
    }

    // Test kind: state-based unit test.
    [Fact]
    public void RequestFinished_Error_EmitsOutcomeErrorDurationAndWait()
    {
        // Arrange
        var write = new RecordingWrite();
        var log = new EngineLog(write);

        // Act
        log.RequestFinished(log.NewOperation(), "r3", "add", 2, 15, LogOutcome.Error, "bogus_code");

        // Assert
        LogEventSpec spec = Assert.Single(write.Specs);
        Assert.Equal(LogOutcome.Error, spec.Outcome);
        Assert.Equal("fleet_error", spec.ErrorCode);
        Assert.Equal(15, spec.Fields.Values["duration_ms"].IntegerValue);
        Assert.Equal(2, spec.Fields.Values["queue_wait_ms"].IntegerValue);
        Assert.Equal("add", spec.Fields.Values["method"].Text);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void RequestFinished_NeverStarted_OmitsMethodAndWait()
    {
        // Arrange
        var write = new RecordingWrite();
        var log = new EngineLog(write);

        // Act
        log.RequestFinished(log.NewOperation(), "r3", null, null, 0, LogOutcome.Error, "invalid_request");

        // Assert
        IReadOnlyDictionary<string, LogValue> fields = Assert.Single(write.Specs).Fields.Values;
        Assert.False(fields.ContainsKey("method"));
        Assert.False(fields.ContainsKey("queue_wait_ms"));
    }

    // Test kind: state-based unit test.
    [Fact]
    public void LifecycleEvents_DebugDisabled_BuildAndEmitNothing()
    {
        // Arrange
        var write = new RecordingWrite { DebugEnabled = false };
        var log = new EngineLog(write);
        OperationContext operation = log.NewOperation();

        // Act
        log.RequestReceived(operation, "r1", "add");
        log.RequestStarted(operation, "r1", "add", 0, null, null);
        log.RequestFinished(operation, "r1", "add", 0, 0, LogOutcome.Ok, null);

        // Assert
        Assert.Empty(write.Specs);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void NullEngineLog_LifecycleEvents_AreNoOps()
    {
        // Arrange
        var log = new NullEngineLog();
        OperationContext operation = log.NewOperation();

        // Act
        Exception exception = Record.Exception(() =>
        {
            log.RequestReceived(operation, "r1", "add");
            log.RequestStarted(operation, "r1", "add", 0, null, null);
            log.RequestFinished(operation, "r1", "add", 0, 0, LogOutcome.Ok, null);
        });

        // Assert
        Assert.Null(exception);
    }

    // Test kind: contract test. The shipped catalog admits every emitted
    // lifecycle record at Debug level and carries no parameter fields.
    [Fact]
    public void Catalog_LifecycleEvents_AreDebugWithClosedNonSensitiveFields()
    {
        // Arrange
        var catalog = LogCatalog.CreateCore();
        var codes = new[] { "engine.request.received", "engine.request.started", "engine.request.finished" };

        // Act
        LogEventDefinition[] definitions = codes.Select(code =>
        {
            Assert.True(catalog.TryGet(code, out LogEventDefinition? definition));
            return definition!;
        }).ToArray();

        // Assert
        Assert.All(definitions, definition => Assert.Equal(LogLevel.Debug, definition.DefaultLevel));
        var names = definitions.SelectMany(d => d.AllowedFields).ToHashSet();
        Assert.DoesNotContain(names, name => name is "params" or "path" or "root" or "token");
        Assert.Contains("busy_age_ms", names);
    }

    private sealed class RecordingWrite : ILogWrite
    {
        public List<LogEventSpec> Specs { get; } = [];

        public bool DebugEnabled { get; init; } = true;

        public bool IsEnabled(LogLevel level) => DebugEnabled;

        public LogAdmission TryEmit(LogEventSpec spec, OperationContext context, LogFields? fields = null)
        {
            Specs.Add(spec);
            return LogAdmission.Accepted;
        }
    }
}
