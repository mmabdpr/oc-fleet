using OcFleet.Core;
using OcFleet.Core.Logging;
using OcFleet.Diagnostics;

namespace OcFleet.Tests;

/// <summary>Collaboration tests for the producer pipeline and owned sink port.</summary>
public sealed class LoggingPipelineTests
{
    [Fact]
    public void ConstructorRejectsNullCollaboratorsAndInvalidOptions()
    {
        // Arrange
        var sink = new TestLogSink();
        var queue = new BoundedLogQueue(LogQueueLimits.Producer, new MonitorLogQueueGate());
        var catalog = LogCatalog.CreateCore();
        var redactor = new FleetRedactor();
        var clock = TestClocks.Fixed(LoggingFixtures.Timestamp);
        var options = Options();

        // Act / Assert
        Assert.Throws<ArgumentNullException>(
            () => new LogPipeline(null!, queue, catalog, redactor, clock, options));
        Assert.Throws<ArgumentNullException>(
            () => new LogPipeline(sink, null!, catalog, redactor, clock, options));
        Assert.Throws<ArgumentNullException>(
            () => new LogPipeline(sink, queue, null!, redactor, clock, options));
        Assert.Throws<ArgumentNullException>(
            () => new LogPipeline(sink, queue, catalog, null!, clock, options));
        Assert.Throws<ArgumentNullException>(
            () => new LogPipeline(sink, queue, catalog, redactor, null!, options));
        Assert.Throws<ArgumentNullException>(
            () => new LogPipeline(sink, queue, catalog, redactor, clock, null!));
        Assert.Throws<ArgumentException>(
            () => new LogPipeline(
                sink,
                queue,
                catalog,
                redactor,
                clock,
                options with { Instance = "" }));
    }

    [Fact]
    public async Task TryEmitFiltersNullSpecsAndContexts()
    {
        // Arrange
        await using var pipeline = CreatePipeline(new TestLogSink());
        var spec = FlushSpec();
        var context = LoggingFixtures.Context();

        // Act
        var nullSpec = pipeline.TryEmit(null!, context);
        var nullContext = pipeline.TryEmit(spec, null!);

        // Assert
        Assert.Equal(LogAdmission.Filtered, nullSpec);
        Assert.Equal(LogAdmission.Filtered, nullContext);
        Assert.Equal(2, pipeline.Stats().Filtered);
        Assert.Equal(2, pipeline.Stats().Drops.Filtered(LogDropReason.InvalidEvent));
    }

    [Fact]
    public async Task TryEmitFiltersBelowMinimumUnknownEventAndDisallowedFields()
    {
        // Arrange
        await using var belowMinimum = CreatePipeline(
            new TestLogSink(),
            options: Options(minimumLevel: LogLevel.Warn));
        await using var debugPipeline = CreatePipeline(new TestLogSink());
        var context = LoggingFixtures.Context();

        // Act
        var below = belowMinimum.TryEmit(FlushSpec(), context);
        var unknown = debugPipeline.TryEmit(
            new LogEventSpec("logging.missing", LogLevel.Info),
            context);
        var badField = debugPipeline.TryEmit(
            FlushSpec(),
            context,
            LoggingFixtures.Fields(("bad", LogValue.FromInteger(1))));

        // Assert
        Assert.Equal(LogAdmission.Filtered, below);
        Assert.Equal(LogAdmission.Filtered, unknown);
        Assert.Equal(LogAdmission.Filtered, badField);
        Assert.Equal(1, belowMinimum.Stats().Drops.Filtered(LogDropReason.BelowMinimumLevel));
        Assert.Equal(2, debugPipeline.Stats().Drops.Filtered(LogDropReason.InvalidEvent));
    }

    [Fact]
    public async Task TryEmitFiltersDisallowedAndAllowsCatalogErrors()
    {
        // Arrange
        var definition = new LogEventDefinition(
            "logging.test",
            LogLevel.Info,
            LogSubsystem.Logging,
            ["count"],
            ["known_error"]);
        var catalog = new LogCatalog([definition]);
        await using var pipeline = CreatePipeline(new TestLogSink(), catalog: catalog);
        var context = LoggingFixtures.Context();
        var disallowed = new LogEventSpec(
            "logging.test",
            LogLevel.Info,
            errorCode: "unknown_error");
        var allowed = new LogEventSpec(
            "logging.test",
            LogLevel.Info,
            errorCode: "known_error");

        // Act
        var rejected = pipeline.TryEmit(disallowed, context);
        var accepted = pipeline.TryEmit(allowed, context);
        await pipeline.FlushAsync();

        // Assert
        Assert.Equal(LogAdmission.Filtered, rejected);
        Assert.Equal(LogAdmission.Accepted, accepted);
        Assert.Equal(1, pipeline.Stats().Drops.Filtered(LogDropReason.InvalidEvent));
    }

    [Fact]
    public async Task TryEmitFiltersRecordsThatExceedTheRecordCap()
    {
        // Arrange
        var definition = new LogEventDefinition(
            "logging.test",
            LogLevel.Info,
            LogSubsystem.Logging,
            ["blob"]);
        await using var pipeline = CreatePipeline(
            new TestLogSink(),
            catalog: new LogCatalog([definition]));
        var blob = LogValue.FromArray(
            [.. Enumerable.Range(0, 20).Select(_ => LogValue.FromText(new string('x', 400)))]);
        var spec = new LogEventSpec(
            "logging.test",
            LogLevel.Info,
            fields: LoggingFixtures.Fields(("blob", blob)));

        // Act
        var admission = pipeline.TryEmit(spec, LoggingFixtures.Context());

        // Assert
        Assert.Equal(LogAdmission.Filtered, admission);
        Assert.Equal(1, pipeline.Stats().Drops.Filtered(LogDropReason.InvalidRecord));
    }

    [Fact]
    public async Task TryEmitBuildsImmutableRecordAndFlushDeliversIt()
    {
        // Arrange
        var sink = new TestLogSink();
        await using var pipeline = CreatePipeline(sink);
        var spec = new LogEventSpec(
            "logging.pipeline.flush",
            LogLevel.Info,
            LogOutcome.Ok,
            12,
            attempt: 2,
            fields: LoggingFixtures.Fields(("count", LogValue.FromInteger(3))));

        // Act
        var admission = pipeline.TryEmit(spec, LoggingFixtures.Context());
        await pipeline.FlushAsync();

        // Assert
        Assert.Equal(LogAdmission.Accepted, admission);
        var record = Assert.Single(sink.Snapshot());
        Assert.Equal(1, record.Sequence);
        Assert.Equal(LoggingFixtures.Timestamp, record.Timestamp);
        Assert.Equal("9f2c1d7a4b6e8c01", record.Instance);
        Assert.Equal(LogProcess.Engine, record.Process);
        Assert.Equal("0.8.23", record.Build);
        Assert.Equal(LogLevel.Info, record.Level);
        Assert.Equal(LogSubsystem.Logging, record.Subsystem);
        Assert.Equal("logging.pipeline.flush", record.Event);
        Assert.Equal(LogOutcome.Ok, record.Outcome);
        Assert.Equal(12, record.DurationMicroseconds);
        Assert.Equal(2, record.Attempt);
        Assert.Null(record.ErrorCode);
        Assert.Equal(3, record.Attributes.Values["count"].IntegerValue);
        Assert.True(sink.FlushCalls >= 1);
        Assert.Equal(1, pipeline.Stats().Accepted);
        Assert.Equal(1, pipeline.Stats().Batches);
    }

    [Fact]
    public async Task TryEmitUsesExplicitFieldsAndRedactsText()
    {
        // Arrange
        var definition = new LogEventDefinition(
            "logging.test",
            LogLevel.Info,
            LogSubsystem.Logging,
            ["text"]);
        var spec = new LogEventSpec(
            "logging.test",
            LogLevel.Info,
            fields: LoggingFixtures.Fields(("text", LogValue.FromText("spec"))));
        var sink = new TestLogSink();
        await using var pipeline = CreatePipeline(
            sink,
            catalog: new LogCatalog([definition]));

        // Act
        var admission = pipeline.TryEmit(
            spec,
            LoggingFixtures.Context(),
            LoggingFixtures.Fields(("text", LogValue.FromText("token=secret"))));
        await pipeline.FlushAsync();

        // Assert
        Assert.Equal(LogAdmission.Accepted, admission);
        var record = Assert.Single(sink.Snapshot());
        Assert.Equal("token=[redacted]", record.Attributes.Values["text"].Text);
    }

    [Fact]
    public async Task TryEmitDropsWhenThePipelineHasStopped()
    {
        // Arrange
        var pipeline = CreatePipeline(new TestLogSink());
        await pipeline.DisposeAsync();

        // Act
        var admission = pipeline.TryEmit(FlushSpec(), LoggingFixtures.Context());

        // Assert
        Assert.Equal(LogAdmission.Dropped, admission);
        Assert.Equal(1, pipeline.Stats().Drops.Dropped(LogDropReason.Stopped));
    }

    [Fact]
    public async Task MinimumLevelIsVolatileAndRejectsUnknownValues()
    {
        // Arrange
        await using var pipeline = CreatePipeline(new TestLogSink());

        // Act
        pipeline.MinimumLevel = LogLevel.Warn;
        var infoEnabled = pipeline.IsEnabled(LogLevel.Info);
        var warnEnabled = pipeline.IsEnabled(LogLevel.Warn);

        // Assert
        Assert.Equal(LogLevel.Warn, pipeline.MinimumLevel);
        Assert.False(infoEnabled);
        Assert.True(warnEnabled);
        Assert.Throws<ArgumentOutOfRangeException>(() => pipeline.MinimumLevel = (LogLevel)99);
    }

    [Fact]
    public async Task QueueFullContentionAndUnknownAdmissionAreDropped()
    {
        // Arrange
        await using var full = CreatePipeline(
            new TestLogSink(),
            queue: new StubLogQueue { Admission = LogQueueAdmission.Full });
        await using var contention = CreatePipeline(
            new TestLogSink(),
            queue: new StubLogQueue { Admission = LogQueueAdmission.Contention });
        await using var unknown = CreatePipeline(
            new TestLogSink(),
            queue: new StubLogQueue { Admission = (LogQueueAdmission)99 });
        var spec = FlushSpec();
        var context = LoggingFixtures.Context();

        // Act
        var fullAdmission = full.TryEmit(spec, context);
        var contentionAdmission = contention.TryEmit(spec, context);
        var unknownAdmission = unknown.TryEmit(spec, context);

        // Assert
        Assert.Equal(LogAdmission.Dropped, fullAdmission);
        Assert.Equal(LogAdmission.Dropped, contentionAdmission);
        Assert.Equal(LogAdmission.Dropped, unknownAdmission);
        Assert.Equal(1, full.Stats().Drops.Dropped(LogDropReason.QueueFull));
        Assert.Equal(1, contention.Stats().Drops.Dropped(LogDropReason.QueueContention));
        Assert.Equal(1, unknown.Stats().Drops.Dropped(LogDropReason.QueueFull));
    }

    [Fact]
    public async Task EmptyBatchFromQueueIsSkipped()
    {
        // Arrange
        var queue = new StubLogQueue { Count = 1, ClearCountOnDequeue = true };
        var pipeline = CreatePipeline(new TestLogSink(), queue: queue);

        // Act
        await WaitUntilAsync(() => queue.Count == 0);
        await pipeline.DisposeAsync();

        // Assert
        Assert.Equal(0, queue.Count);
    }

    [Fact]
    public async Task SinkFailureRetriesThenSucceeds()
    {
        // Arrange
        var sink = new TestLogSink { FailAppends = 1 };
        await using var pipeline = CreatePipeline(sink, options: Options(attempts: 2));

        // Act
        var admission = pipeline.TryEmit(FlushSpec(), LoggingFixtures.Context());
        await pipeline.FlushAsync();

        // Assert
        Assert.Equal(LogAdmission.Accepted, admission);
        Assert.Single(sink.Snapshot());
        Assert.Equal(1, pipeline.Stats().SinkFailures);
        Assert.Equal(0, pipeline.Stats().Dropped);
    }

    [Fact]
    public async Task SinkFailureExhaustionDropsAndCountsTheBatch()
    {
        // Arrange
        var sink = new TestLogSink { FailAppends = 10 };
        await using var pipeline = CreatePipeline(sink, options: Options(attempts: 2));

        // Act
        pipeline.TryEmit(FlushSpec(), LoggingFixtures.Context());
        await pipeline.FlushAsync();

        // Assert
        Assert.Empty(sink.Snapshot());
        Assert.Equal(2, pipeline.Stats().SinkFailures);
        Assert.Equal(1, pipeline.Stats().Drops.Dropped(LogDropReason.SinkFailure));
    }

    [Fact]
    public async Task FlushFailureIsCountedAndWaitersComplete()
    {
        // Arrange
        var sink = new TestLogSink { FailFlushes = 1 };
        await using var pipeline = CreatePipeline(sink);

        // Act
        pipeline.TryEmit(FlushSpec(), LoggingFixtures.Context());
        await pipeline.FlushAsync().WaitAsync(TimeSpan.FromSeconds(2));

        // Assert
        Assert.Single(sink.Snapshot());
        Assert.Equal(1, pipeline.Stats().SinkFailures);
    }

    [Fact]
    public async Task FlushCanBeCancelledWhileWaitingForADrainedSink()
    {
        // Arrange
        var sink = new TestLogSink
        {
            AppendGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        await using var pipeline = CreatePipeline(sink, options: Options(drainTimeout: TimeSpan.FromSeconds(2)));
        pipeline.TryEmit(FlushSpec(), LoggingFixtures.Context());
        await sink.AppendEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        // Act
        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => pipeline.FlushAsync(cancellation.Token));
        sink.AppendGate.TrySetResult();
        await pipeline.FlushAsync().WaitAsync(TimeSpan.FromSeconds(2));

        // Assert
        Assert.NotNull(exception);
    }

    [Fact]
    public async Task DisposeCountsFinalFlushFailure()
    {
        // Arrange
        var sink = new TestLogSink();
        var pipeline = CreatePipeline(sink);
        pipeline.TryEmit(FlushSpec(), LoggingFixtures.Context());
        await pipeline.FlushAsync();
        sink.FailFlushes = 1;

        // Act
        await pipeline.DisposeAsync();

        // Assert
        Assert.Equal(1, pipeline.Stats().SinkFailures);
    }

    [Fact]
    public async Task FlushAfterStopWaitsForTheCompletedPump()
    {
        // Arrange
        var pipeline = CreatePipeline(new TestLogSink());
        await pipeline.DisposeAsync();

        // Act
        await pipeline.FlushAsync().WaitAsync(TimeSpan.FromSeconds(2));

        // Assert
        Assert.Equal(0, pipeline.Stats().Queue.Count);
    }

    [Fact]
    public async Task DisposeCancelsAStalledSinkAfterTheDrainTimeout()
    {
        // Arrange
        var sink = new TestLogSink
        {
            AppendGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        var pipeline = CreatePipeline(
            sink,
            options: Options(drainTimeout: TimeSpan.FromMilliseconds(20)));
        pipeline.TryEmit(FlushSpec(), LoggingFixtures.Context());
        await sink.AppendEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        // Act
        await pipeline.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));

        // Assert
        Assert.Equal(1, sink.AppendCalls);
        Assert.Equal(0, pipeline.Stats().Queue.Count);
    }

    [Fact]
    public async Task DisposeBoundsFinalFlushWhenTheSinkStalls()
    {
        // Arrange
        var sink = new TestLogSink
        {
            FlushGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        var pipeline = CreatePipeline(
            sink,
            options: Options(drainTimeout: TimeSpan.FromMilliseconds(20)));

        // Act
        await pipeline.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));

        // Assert
        Assert.Equal(1, sink.FlushCalls);
        Assert.Equal(1, pipeline.Stats().SinkFailures);
    }

    [Fact]
    public async Task DisposeIsIdempotent()
    {
        // Arrange
        var pipeline = CreatePipeline(new TestLogSink());

        // Act
        await pipeline.DisposeAsync();
        await pipeline.DisposeAsync();

        // Assert
        Assert.Equal(0, pipeline.Stats().Queue.Count);
    }

    [Fact]
    public async Task CompositionWiresDefaultsAndCustomCollaborators()
    {
        // Arrange
        var clock = TestClocks.Fixed(LoggingFixtures.Timestamp);
        var options = Options();

        // Act
        var defaultPipeline = LoggingComposition.CreatePipeline(options, new TestLogSink(), clock);
        var customPipeline = LoggingComposition.CreatePipeline(
            options,
            new TestLogSink(),
            clock,
            new LogCatalog(
            [
                new LogEventDefinition("logging.test", LogLevel.Info, LogSubsystem.Logging, ["count"]),
            ]),
            new FleetRedactor());
        var collectorQueue = LoggingComposition.CreateCollectorQueue();

        // Assert
        Assert.Equal(0, collectorQueue.Snapshot().Count);
        Assert.Throws<ArgumentNullException>(
            () => LoggingComposition.CreatePipeline(null!, new TestLogSink(), clock));
        Assert.Throws<ArgumentNullException>(
            () => LoggingComposition.CreatePipeline(options, null!, clock));
        Assert.Throws<ArgumentNullException>(
            () => LoggingComposition.CreatePipeline(options, new TestLogSink(), null!));
        await defaultPipeline.DisposeAsync();
        await customPipeline.DisposeAsync();
    }

    [Fact]
    public async Task NullSinkCompletesAppendAndFlushContract()
    {
        // Arrange
        var sink = new NullLogSink();
        var record = LoggingFixtures.Record();

        // Act
        var append = sink.AppendBatchAsync(new[] { record }, CancellationToken.None);
        var flush = sink.FlushAsync(CancellationToken.None);
        await append;
        await flush;

        // Assert
        Assert.True(append.IsCompletedSuccessfully);
        Assert.True(flush.IsCompletedSuccessfully);
    }

    internal static LogEventSpec FlushSpec() =>
        new(
            "logging.pipeline.flush",
            LogLevel.Info,
            fields: LoggingFixtures.Fields(("count", LogValue.FromInteger(1))));

    internal static LogPipelineOptions Options(
        LogLevel minimumLevel = LogLevel.Debug,
        int attempts = 3,
        TimeSpan? retryDelay = null,
        TimeSpan? drainTimeout = null)
    {
        return new LogPipelineOptions
        {
            Instance = "9f2c1d7a4b6e8c01",
            Build = "0.8.23",
            MinimumLevel = minimumLevel,
            SinkRetryAttempts = attempts,
            SinkRetryDelay = retryDelay ?? TimeSpan.FromMilliseconds(1),
            DrainTimeout = drainTimeout ?? TimeSpan.FromMilliseconds(200),
        };
    }

    internal static LogPipeline CreatePipeline(
        ILogSink sink,
        LogPipelineOptions? options = null,
        ILogQueue? queue = null,
        LogCatalog? catalog = null)
    {
        return new LogPipeline(
            sink,
            queue ?? new BoundedLogQueue(LogQueueLimits.Producer, new MonitorLogQueueGate()),
            catalog ?? LogCatalog.CreateCore(),
            new FleetRedactor(),
            TestClocks.Fixed(LoggingFixtures.Timestamp),
            options ?? Options());
    }

    internal static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(5);
        }

        Assert.True(condition(), "condition did not become true before the deadline");
    }
}
