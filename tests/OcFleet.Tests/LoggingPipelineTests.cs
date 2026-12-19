using OcFleet.Core;
using OcFleet.Core.Logging;
using OcFleet.Diagnostics;

namespace OcFleet.Tests;

/// <summary>Collaboration tests for the producer pipeline and owned sink port.</summary>
public sealed class LoggingPipelineTests
{
    [Fact]
    public void ConstructorRejectsNullSink()
    {
        // Arrange
        var queue = ProducerQueue();
        var catalog = LogCatalog.CreateCore();
        var redactor = new FleetRedactor();
        var clock = TestClocks.Fixed(LoggingFixtures.Timestamp);

        // Act / Assert
        Assert.Throws<ArgumentNullException>(
            () => new LogPipeline(null!, queue, catalog, redactor, clock, Options()));
    }

    [Fact]
    public void ConstructorRejectsNullQueue()
    {
        // Arrange
        var sink = new TestLogSink();
        var catalog = LogCatalog.CreateCore();
        var redactor = new FleetRedactor();
        var clock = TestClocks.Fixed(LoggingFixtures.Timestamp);

        // Act / Assert
        Assert.Throws<ArgumentNullException>(
            () => new LogPipeline(sink, null!, catalog, redactor, clock, Options()));
    }

    [Fact]
    public void ConstructorRejectsNullCatalog()
    {
        // Arrange
        var sink = new TestLogSink();
        var queue = ProducerQueue();
        var redactor = new FleetRedactor();
        var clock = TestClocks.Fixed(LoggingFixtures.Timestamp);

        // Act / Assert
        Assert.Throws<ArgumentNullException>(
            () => new LogPipeline(sink, queue, null!, redactor, clock, Options()));
    }

    [Fact]
    public void ConstructorRejectsNullRedactor()
    {
        // Arrange
        var sink = new TestLogSink();
        var queue = ProducerQueue();
        var catalog = LogCatalog.CreateCore();
        var clock = TestClocks.Fixed(LoggingFixtures.Timestamp);

        // Act / Assert
        Assert.Throws<ArgumentNullException>(
            () => new LogPipeline(sink, queue, catalog, null!, clock, Options()));
    }

    [Fact]
    public void ConstructorRejectsNullClock()
    {
        // Arrange
        var sink = new TestLogSink();
        var queue = ProducerQueue();
        var catalog = LogCatalog.CreateCore();
        var redactor = new FleetRedactor();

        // Act / Assert
        Assert.Throws<ArgumentNullException>(
            () => new LogPipeline(sink, queue, catalog, redactor, null!, Options()));
    }

    [Fact]
    public void ConstructorRejectsNullOptions()
    {
        // Arrange
        var sink = new TestLogSink();
        var queue = ProducerQueue();
        var catalog = LogCatalog.CreateCore();
        var redactor = new FleetRedactor();
        var clock = TestClocks.Fixed(LoggingFixtures.Timestamp);

        // Act / Assert
        Assert.Throws<ArgumentNullException>(
            () => new LogPipeline(sink, queue, catalog, redactor, clock, null!));
    }

    [Fact]
    public void ConstructorRejectsInvalidOptions()
    {
        // Arrange
        var sink = new TestLogSink();
        var queue = ProducerQueue();
        var catalog = LogCatalog.CreateCore();
        var redactor = new FleetRedactor();
        var clock = TestClocks.Fixed(LoggingFixtures.Timestamp);

        // Act / Assert
        Assert.Throws<ArgumentException>(
            () => new LogPipeline(
                sink,
                queue,
                catalog,
                redactor,
                clock,
                Options() with { Instance = "" }));
    }

    [Fact]
    public async Task TryEmitFiltersNullSpec()
    {
        // Arrange
        await using var pipeline = CreatePipeline(new TestLogSink());
        var context = LoggingFixtures.Context();

        // Act
        var admission = pipeline.TryEmit(null!, context);

        // Assert
        Assert.Equal(LogAdmission.Filtered, admission);
        Assert.Equal(1, pipeline.Stats().Drops.Filtered(LogDropReason.InvalidEvent));
        Assert.Equal(1, pipeline.Stats().Filtered);
    }

    [Fact]
    public async Task FlushWithNoAcceptedRecordsReturnsImmediately()
    {
        // Arrange
        await using var pipeline = CreatePipeline(new TestLogSink());

        // Act
        var flush = pipeline.FlushAsync();

        // Assert
        Assert.True(flush.IsCompletedSuccessfully);
        await flush;
    }

    [Fact]
    public async Task TryEmitFiltersNullContext()
    {
        // Arrange
        await using var pipeline = CreatePipeline(new TestLogSink());

        // Act
        var admission = pipeline.TryEmit(FlushSpec(), null!);

        // Assert
        Assert.Equal(LogAdmission.Filtered, admission);
        Assert.Equal(1, pipeline.Stats().Drops.Filtered(LogDropReason.InvalidEvent));
    }

    [Fact]
    public async Task TryEmitFiltersBelowMinimumLevel()
    {
        // Arrange
        await using var pipeline = CreatePipeline(
            new TestLogSink(),
            options: Options(minimumLevel: LogLevel.Warn));

        // Act
        var admission = pipeline.TryEmit(FlushSpec(), LoggingFixtures.Context());

        // Assert
        Assert.Equal(LogAdmission.Filtered, admission);
        Assert.Equal(1, pipeline.Stats().Drops.Filtered(LogDropReason.BelowMinimumLevel));
    }

    [Fact]
    public async Task TryEmitFiltersUnknownEvent()
    {
        // Arrange
        await using var pipeline = CreatePipeline(new TestLogSink());
        var spec = new LogEventSpec("logging.missing", LogLevel.Info);

        // Act
        var admission = pipeline.TryEmit(spec, LoggingFixtures.Context());

        // Assert
        Assert.Equal(LogAdmission.Filtered, admission);
        Assert.Equal(1, pipeline.Stats().Drops.Filtered(LogDropReason.InvalidEvent));
    }

    [Fact]
    public async Task TryEmitFiltersUnknownField()
    {
        // Arrange
        await using var pipeline = CreatePipeline(new TestLogSink());

        // Act
        var admission = pipeline.TryEmit(
            FlushSpec(),
            LoggingFixtures.Context(),
            LoggingFixtures.Fields(("bad", LogValue.FromInteger(1))));

        // Assert
        Assert.Equal(LogAdmission.Filtered, admission);
        Assert.Equal(1, pipeline.Stats().Drops.Filtered(LogDropReason.InvalidEvent));
    }

    [Fact]
    public async Task TryEmitFiltersUnknownErrorCode()
    {
        // Arrange
        var definition = new LogEventDefinition(
            "logging.test",
            LogLevel.Info,
            LogSubsystem.Logging,
            [LogFieldDefinition.Number("count", 0)],
            ["known_error"]);
        await using var pipeline = CreatePipeline(
            new TestLogSink(),
            catalog: new LogCatalog([definition]));
        var spec = new LogEventSpec("logging.test", LogLevel.Info, errorCode: "unknown_error");

        // Act
        var admission = pipeline.TryEmit(spec, LoggingFixtures.Context());

        // Assert
        Assert.Equal(LogAdmission.Filtered, admission);
        Assert.Equal(1, pipeline.Stats().Drops.Filtered(LogDropReason.InvalidEvent));
    }

    [Fact]
    public async Task TryEmitAllowsCatalogErrorCode()
    {
        // Arrange
        var definition = new LogEventDefinition(
            "logging.test",
            LogLevel.Info,
            LogSubsystem.Logging,
            [LogFieldDefinition.Number("count", 0)],
            ["known_error"]);
        await using var pipeline = CreatePipeline(
            new TestLogSink(),
            catalog: new LogCatalog([definition]));
        var spec = new LogEventSpec(
            "logging.test",
            LogLevel.Info,
            errorCode: "known_error",
            fields: LoggingFixtures.Fields(("count", LogValue.FromInteger(1))));

        // Act
        var admission = pipeline.TryEmit(spec, LoggingFixtures.Context());

        // Assert
        Assert.Equal(LogAdmission.Accepted, admission);
    }

    [Fact]
    public async Task TryEmitFiltersWrongFieldKind()
    {
        // Arrange
        await using var pipeline = CreatePipeline(new TestLogSink(), catalog: CountCatalog());

        // Act
        var admission = pipeline.TryEmit(
            CountSpec(),
            LoggingFixtures.Context(),
            LoggingFixtures.Fields(("count", LogValue.FromText("2"))));

        // Assert
        Assert.Equal(LogAdmission.Filtered, admission);
        Assert.Equal(1, pipeline.Stats().Drops.Filtered(LogDropReason.InvalidEvent));
    }

    [Fact]
    public async Task TryEmitFiltersOutOfRangeCount()
    {
        // Arrange
        await using var pipeline = CreatePipeline(new TestLogSink(), catalog: CountCatalog());

        // Act
        var admission = pipeline.TryEmit(
            CountSpec(),
            LoggingFixtures.Context(),
            LoggingFixtures.Fields(("count", LogValue.FromInteger(-1))));

        // Assert
        Assert.Equal(LogAdmission.Filtered, admission);
        Assert.Equal(1, pipeline.Stats().Drops.Filtered(LogDropReason.InvalidEvent));
    }

    [Fact]
    public async Task TryEmitFiltersUnknownClosedTextValue()
    {
        // Arrange
        var definition = new LogEventDefinition(
            "logging.test",
            LogLevel.Info,
            LogSubsystem.Logging,
            [LogFieldDefinition.Text("process", "engine", "plugin")]);
        await using var pipeline = CreatePipeline(
            new TestLogSink(),
            catalog: new LogCatalog([definition]));
        var spec = new LogEventSpec(
            "logging.test",
            LogLevel.Info,
            fields: LoggingFixtures.Fields(("process", LogValue.FromText("other"))));

        // Act
        var admission = pipeline.TryEmit(spec, LoggingFixtures.Context());

        // Assert
        Assert.Equal(LogAdmission.Filtered, admission);
        Assert.Equal(1, pipeline.Stats().Drops.Filtered(LogDropReason.InvalidEvent));
    }

    [Fact]
    public async Task TryEmitFiltersOverlongToken()
    {
        // Arrange
        var definition = new LogEventDefinition(
            "logging.test",
            LogLevel.Info,
            LogSubsystem.Logging,
            [LogFieldDefinition.Token("name", 4)]);
        await using var pipeline = CreatePipeline(
            new TestLogSink(),
            catalog: new LogCatalog([definition]));
        var spec = new LogEventSpec(
            "logging.test",
            LogLevel.Info,
            fields: LoggingFixtures.Fields(("name", LogValue.FromText("abcdef"))));

        // Act
        var admission = pipeline.TryEmit(spec, LoggingFixtures.Context());

        // Assert
        Assert.Equal(LogAdmission.Filtered, admission);
        Assert.Equal(1, pipeline.Stats().Drops.Filtered(LogDropReason.InvalidEvent));
    }

    [Fact]
    public async Task TryEmitFiltersCredentialCanary()
    {
        // Arrange
        var definition = new LogEventDefinition(
            "logging.test",
            LogLevel.Info,
            LogSubsystem.Logging,
            [LogFieldDefinition.Text("detail", "safe")]);
        var sink = new TestLogSink();
        await using var pipeline = CreatePipeline(sink, catalog: new LogCatalog([definition]));
        var spec = new LogEventSpec(
            "logging.test",
            LogLevel.Info,
            fields: LoggingFixtures.Fields(
                ("detail", LogValue.FromText("Authorization: Basic dXNlcjpwYXNz"))));

        // Act
        var admission = pipeline.TryEmit(spec, LoggingFixtures.Context());

        // Assert
        Assert.Equal(LogAdmission.Filtered, admission);
        Assert.Empty(sink.Snapshot());
        Assert.DoesNotContain(
            sink.Snapshot(),
            record => LogRecordJson.SerializeToString(record).Contains("dXNlcjpwYXNz", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TryEmitAcceptsAValidRecordWhoseConservativeBoundExceedsTheCap()
    {
        // Arrange
        var definition = new LogEventDefinition(
            "logging.test",
            LogLevel.Info,
            LogSubsystem.Logging,
            [LogFieldDefinition.Token("blob", 400)]);
        var sink = new TestLogSink();
        await using var pipeline = CreatePipeline(sink, catalog: new LogCatalog([definition]));
        var spec = new LogEventSpec(
            "logging.test",
            LogLevel.Info,
            fields: LoggingFixtures.Fields(("blob", LogValue.FromText(new string('x', 400)))));
        var admission = pipeline.TryEmit(spec, LoggingFixtures.Context());

        // Act
        await pipeline.FlushAsync();

        // Assert
        Assert.Equal(LogAdmission.Accepted, admission);
        Assert.Single(sink.Snapshot());
    }

    [Fact]
    public async Task TryEmitFiltersRecordsThatExceedTheRecordCap()
    {
        // Arrange
        var rules = Enumerable.Range(0, 20)
            .Select(index => LogFieldDefinition.Token($"f{index:00}", 400))
            .ToArray();
        var values = Enumerable.Range(0, 20)
            .Select(index => ($"f{index:00}", LogValue.FromText(new string('x', 400))))
            .ToArray();
        var definition = new LogEventDefinition(
            "logging.test",
            LogLevel.Info,
            LogSubsystem.Logging,
            rules);
        await using var pipeline = CreatePipeline(
            new TestLogSink(),
            catalog: new LogCatalog([definition]));
        var spec = new LogEventSpec(
            "logging.test",
            LogLevel.Info,
            fields: LogFields.From(values));

        // Act
        var admission = pipeline.TryEmit(spec, LoggingFixtures.Context());

        // Assert
        Assert.Equal(LogAdmission.Filtered, admission);
        Assert.Equal(1, pipeline.Stats().Drops.Filtered(LogDropReason.InvalidRecord));
    }

    [Fact]
    public async Task TryEmitAcceptsSchemaValidRecord()
    {
        // Arrange
        await using var pipeline = CreatePipeline(new TestLogSink());

        // Act
        var admission = pipeline.TryEmit(FlushSpec(), LoggingFixtures.Context());

        // Assert
        Assert.Equal(LogAdmission.Accepted, admission);
        Assert.Equal(1, pipeline.Stats().Accepted);
    }

    [Fact]
    public async Task FlushDeliversTheAcceptedRecord()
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
        pipeline.TryEmit(spec, LoggingFixtures.Context());

        // Act
        await pipeline.FlushAsync();

        // Assert
        var record = Assert.Single(sink.Snapshot());
        Assert.Equal(1, record.Sequence);
        Assert.Equal(LoggingFixtures.Timestamp, record.Timestamp);
        Assert.Equal("9f2c1d7a4b6e8c019f2c1d7a4b6e8c01", record.Instance);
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
        Assert.Equal(1, pipeline.Stats().Batches);
    }

    [Fact]
    public async Task TryEmitFiltersAClosedValueWhoseRedactionLeavesTheCatalogDomain()
    {
        // Arrange
        var definition = new LogEventDefinition(
            "logging.test",
            LogLevel.Info,
            LogSubsystem.Logging,
            [LogFieldDefinition.Text("text", "token=secret")]);
        var sink = new TestLogSink();
        await using var pipeline = CreatePipeline(sink, catalog: new LogCatalog([definition]));
        var spec = new LogEventSpec(
            "logging.test",
            LogLevel.Info,
            fields: LoggingFixtures.Fields(("text", LogValue.FromText("token=secret"))));

        // Act
        var admission = pipeline.TryEmit(spec, LoggingFixtures.Context());

        // Assert
        Assert.Equal(LogAdmission.Filtered, admission);
        Assert.Equal(1, pipeline.Stats().Drops.Filtered(LogDropReason.InvalidRecord));
        Assert.Empty(sink.Snapshot());
    }

    [Fact]
    public async Task TryEmitFiltersAnExpandedSecretPairValueWithoutThrowing()
    {
        // Arrange
        var payload = string.Join(' ', Enumerable.Repeat("secret=x", 44));
        var definition = new LogEventDefinition(
            "logging.test",
            LogLevel.Info,
            LogSubsystem.Logging,
            [LogFieldDefinition.Text("text", payload)]);
        var sink = new TestLogSink();
        await using var pipeline = CreatePipeline(sink, catalog: new LogCatalog([definition]));
        var spec = new LogEventSpec(
            "logging.test",
            LogLevel.Info,
            fields: LoggingFixtures.Fields(("text", LogValue.FromText(payload))));

        // Act
        var admission = pipeline.TryEmit(spec, LoggingFixtures.Context());

        // Assert
        Assert.Equal(LogAdmission.Filtered, admission);
        Assert.Equal(1, pipeline.Stats().Drops.Filtered(LogDropReason.InvalidRecord));
        Assert.Empty(sink.Snapshot());
    }

    [Fact]
    public async Task TryEmitFiltersAnAllowedUrlValueWhoseRedactionLeavesTheCatalogDomain()
    {
        // Arrange
        var definition = new LogEventDefinition(
            "logging.test",
            LogLevel.Info,
            LogSubsystem.Logging,
            [LogFieldDefinition.Text("detail", "https://example.com/private")]);
        var sink = new TestLogSink();
        await using var pipeline = CreatePipeline(sink, catalog: new LogCatalog([definition]));
        var spec = new LogEventSpec(
            "logging.test",
            LogLevel.Info,
            fields: LoggingFixtures.Fields(("detail", LogValue.FromText("https://example.com/private"))));

        // Act
        var admission = pipeline.TryEmit(spec, LoggingFixtures.Context());

        // Assert
        Assert.Equal(LogAdmission.Filtered, admission);
        Assert.Equal(1, pipeline.Stats().Drops.Filtered(LogDropReason.InvalidRecord));
        Assert.Empty(sink.Snapshot());
    }

    [Fact]
    public async Task TryEmitDeliversARedactedValueThatStaysInsideTheCatalogDomain()
    {
        // Arrange
        var definition = new LogEventDefinition(
            "logging.test",
            LogLevel.Info,
            LogSubsystem.Logging,
            [LogFieldDefinition.Text("detail", "https://example.com/private", "redacted")]);
        var sink = new TestLogSink();
        var redactor = new MappingRedactor("https://example.com/private", "redacted");
        await using var pipeline = CreatePipeline(
            sink,
            catalog: new LogCatalog([definition]),
            redactor: redactor);
        var spec = new LogEventSpec(
            "logging.test",
            LogLevel.Info,
            fields: LoggingFixtures.Fields(("detail", LogValue.FromText("https://example.com/private"))));
        pipeline.TryEmit(spec, LoggingFixtures.Context());

        // Act
        await pipeline.FlushAsync();

        // Assert
        var record = Assert.Single(sink.Snapshot());
        Assert.Equal("redacted", record.Attributes.Values["detail"].Text);
        Assert.True(definition.AcceptsFields(record.Attributes));
    }

    [Fact]
    public async Task TryEmitFiltersAnOutcomeOutsideTheCatalogDomain()
    {
        // Arrange
        var definition = new LogEventDefinition(
            "logging.test",
            LogLevel.Info,
            LogSubsystem.Logging,
            [LogFieldDefinition.Number("count", 0)],
            allowedOutcomes: [LogOutcome.Ok]);
        await using var pipeline = CreatePipeline(
            new TestLogSink(),
            catalog: new LogCatalog([definition]));
        var spec = new LogEventSpec(
            "logging.test",
            LogLevel.Info,
            outcome: LogOutcome.Error,
            fields: LoggingFixtures.Fields(("count", LogValue.FromInteger(1))));

        // Act
        var admission = pipeline.TryEmit(spec, LoggingFixtures.Context());

        // Assert
        Assert.Equal(LogAdmission.Filtered, admission);
        Assert.Equal(1, pipeline.Stats().Drops.Filtered(LogDropReason.InvalidEvent));
    }

    [Fact]
    public async Task TryEmitAcceptsAnOutcomeInsideTheCatalogDomain()
    {
        // Arrange
        var definition = new LogEventDefinition(
            "logging.test",
            LogLevel.Info,
            LogSubsystem.Logging,
            [LogFieldDefinition.Number("count", 0)],
            allowedOutcomes: [LogOutcome.Ok]);
        await using var pipeline = CreatePipeline(
            new TestLogSink(),
            catalog: new LogCatalog([definition]));
        var spec = new LogEventSpec(
            "logging.test",
            LogLevel.Info,
            outcome: LogOutcome.Ok,
            fields: LoggingFixtures.Fields(("count", LogValue.FromInteger(1))));

        // Act
        var admission = pipeline.TryEmit(spec, LoggingFixtures.Context());

        // Assert
        Assert.Equal(LogAdmission.Accepted, admission);
    }

    [Fact]
    public async Task TryEmitUsesExplicitFieldsOverSpecFields()
    {
        // Arrange
        var sink = new TestLogSink();
        await using var pipeline = CreatePipeline(sink, catalog: CountCatalog());
        var spec = new LogEventSpec(
            "logging.test",
            LogLevel.Info,
            fields: LoggingFixtures.Fields(("count", LogValue.FromInteger(1))));
        _ = pipeline.TryEmit(
            spec,
            LoggingFixtures.Context(),
            LoggingFixtures.Fields(("count", LogValue.FromInteger(5))));

        // Act
        await pipeline.FlushAsync();

        // Assert
        Assert.Equal(5, Assert.Single(sink.Snapshot()).Attributes.Values["count"].IntegerValue);
    }

    [Fact]
    public async Task TryEmitDoesNotThrowWhenTheRedactorThrows()
    {
        // Arrange
        var redactor = new ThrowingRedactor();
        var sink = new TestLogSink();
        await using var pipeline = CreatePipeline(sink, redactor: redactor);

        // Act
        var admission = pipeline.TryEmit(FlushSpec(), LoggingFixtures.Context());

        // Assert
        Assert.Equal(LogAdmission.Filtered, admission);
        Assert.Equal(1, redactor.Calls);
        Assert.Equal(1, pipeline.Stats().Drops.Filtered(LogDropReason.InvalidRecord));
        Assert.Empty(sink.Snapshot());
    }

    [Fact]
    public async Task TryEmitDoesNotThrowWhenPostRedactionRecordIsInvalid()
    {
        // Arrange
        var redactor = new PoisonRedactor();
        await using var pipeline = CreatePipeline(new TestLogSink(), redactor: redactor);

        // Act
        var admission = pipeline.TryEmit(FlushSpec(), LoggingFixtures.Context());

        // Assert
        Assert.Equal(LogAdmission.Filtered, admission);
        Assert.Equal(1, pipeline.Stats().Drops.Filtered(LogDropReason.InvalidRecord));
    }

    [Fact]
    public async Task TryEmitDropsWithoutRedactingWhenQueueIsSaturated()
    {
        // Arrange
        var queue = new StubLogQueue { IsSaturated = true };
        var redactor = new CountingRedactor();
        await using var pipeline = CreatePipeline(
            new TestLogSink(),
            queue: queue,
            redactor: redactor);

        // Act
        var admission = pipeline.TryEmit(FlushSpec(), LoggingFixtures.Context());

        // Assert
        Assert.Equal(LogAdmission.Dropped, admission);
        Assert.Equal(0, redactor.Calls);
        Assert.Equal(1, pipeline.Stats().Drops.Dropped(LogDropReason.QueueFull));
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
    public async Task MinimumLevelSetterChangesEnablement()
    {
        // Arrange
        await using var pipeline = CreatePipeline(new TestLogSink());

        // Act
        pipeline.MinimumLevel = LogLevel.Warn;

        // Assert
        Assert.Equal(LogLevel.Warn, pipeline.MinimumLevel);
        Assert.False(pipeline.IsEnabled(LogLevel.Info));
        Assert.True(pipeline.IsEnabled(LogLevel.Warn));
    }

    [Fact]
    public async Task MinimumLevelRejectsUnknownValue()
    {
        // Arrange
        await using var pipeline = CreatePipeline(new TestLogSink());

        // Act / Assert
        Assert.Throws<ArgumentOutOfRangeException>(() => pipeline.MinimumLevel = (LogLevel)99);
    }

    [Fact]
    public async Task QueueFullAdmissionIsDropped()
    {
        // Arrange
        await using var pipeline = CreatePipeline(
            new TestLogSink(),
            queue: new StubLogQueue { Admission = LogQueueAdmission.Full });

        // Act
        var admission = pipeline.TryEmit(FlushSpec(), LoggingFixtures.Context());

        // Assert
        Assert.Equal(LogAdmission.Dropped, admission);
        Assert.Equal(1, pipeline.Stats().Drops.Dropped(LogDropReason.QueueFull));
    }

    [Fact]
    public async Task QueueContentionAdmissionIsDropped()
    {
        // Arrange
        await using var pipeline = CreatePipeline(
            new TestLogSink(),
            queue: new StubLogQueue { Admission = LogQueueAdmission.Contention });

        // Act
        var admission = pipeline.TryEmit(FlushSpec(), LoggingFixtures.Context());

        // Assert
        Assert.Equal(LogAdmission.Dropped, admission);
        Assert.Equal(1, pipeline.Stats().Drops.Dropped(LogDropReason.QueueContention));
    }

    [Fact]
    public async Task QueueClosedAdmissionIsDropped()
    {
        // Arrange
        await using var pipeline = CreatePipeline(
            new TestLogSink(),
            queue: new StubLogQueue { Admission = LogQueueAdmission.Closed });

        // Act
        var admission = pipeline.TryEmit(FlushSpec(), LoggingFixtures.Context());

        // Assert
        Assert.Equal(LogAdmission.Dropped, admission);
        Assert.Equal(1, pipeline.Stats().Drops.Dropped(LogDropReason.Stopped));
    }

    [Fact]
    public async Task UnknownQueueAdmissionIsDropped()
    {
        // Arrange
        await using var pipeline = CreatePipeline(
            new TestLogSink(),
            queue: new StubLogQueue { Admission = (LogQueueAdmission)99 });

        // Act
        var admission = pipeline.TryEmit(FlushSpec(), LoggingFixtures.Context());

        // Assert
        Assert.Equal(LogAdmission.Dropped, admission);
        Assert.Equal(1, pipeline.Stats().Drops.Dropped(LogDropReason.QueueFull));
    }

    [Fact]
    public async Task EmptyBatchFromQueueIsSkipped()
    {
        // Arrange
        var queue = new StubLogQueue { Count = 1, ClearCountOnDequeue = true };
        await using var pipeline = CreatePipeline(new TestLogSink(), queue: queue);

        // Act
        await WaitUntilAsync(() => queue.Count == 0);

        // Assert
        Assert.Equal(0, queue.Count);
    }

    [Fact]
    public async Task SinkFailureRetriesThenSucceeds()
    {
        // Arrange
        var sink = new TestLogSink { FailAppends = 1 };
        await using var pipeline = CreatePipeline(sink, options: Options(attempts: 2));
        pipeline.TryEmit(FlushSpec(), LoggingFixtures.Context());

        // Act
        await pipeline.FlushAsync();

        // Assert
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
        pipeline.TryEmit(FlushSpec(), LoggingFixtures.Context());

        // Act
        await pipeline.FlushAsync().WaitAsync(TimeSpan.FromSeconds(2));

        // Assert
        Assert.Empty(sink.Snapshot());
        Assert.Equal(2, pipeline.Stats().SinkFailures);
        Assert.Equal(1, pipeline.Stats().Drops.Dropped(LogDropReason.SinkFailure));
    }

    [Fact]
    public async Task SinkFailureElapsedBudgetExhaustionDropsTheBatchAsATimeout()
    {
        // Arrange
        var sink = new TestLogSink { FailAppends = 10 };
        await using var pipeline = CreatePipeline(
            sink,
            options: Options(
                attempts: 1_000,
                retryDelay: TimeSpan.FromMilliseconds(40),
                retryBudget: TimeSpan.FromMilliseconds(80)));
        pipeline.TryEmit(FlushSpec(), LoggingFixtures.Context());

        // Act
        await pipeline.FlushAsync().WaitAsync(TimeSpan.FromSeconds(2));

        // Assert
        Assert.Empty(sink.Snapshot());
        Assert.Equal(2, pipeline.Stats().SinkFailures);
        Assert.Equal(1, pipeline.Stats().Drops.Dropped(LogDropReason.SinkTimeout));
        Assert.Equal(0, pipeline.Stats().Drops.Dropped(LogDropReason.SinkFailure));
    }

    [Fact]
    public async Task FlushFailureIsReportedAndCounted()
    {
        // Arrange
        var sink = new TestLogSink { FailFlushes = 1 };
        await using var pipeline = CreatePipeline(sink);
        pipeline.TryEmit(FlushSpec(), LoggingFixtures.Context());

        // Act
        var exception = await Assert.ThrowsAsync<LogFlushException>(
            () => pipeline.FlushAsync().WaitAsync(TimeSpan.FromSeconds(2)));

        // Assert
        Assert.IsType<IOException>(exception.InnerException);
        Assert.Single(sink.Snapshot());
        Assert.Equal(1, pipeline.Stats().SinkFailures);
    }

    [Fact]
    public async Task FlushRetriesTheSameBoundaryAfterASinkFlushFailure()
    {
        // Arrange
        var sink = new TestLogSink { FailFlushes = 1 };
        await using var pipeline = CreatePipeline(sink);
        pipeline.TryEmit(FlushSpec(), LoggingFixtures.Context());
        await Assert.ThrowsAsync<LogFlushException>(() => pipeline.FlushAsync());

        // Act
        await pipeline.FlushAsync().WaitAsync(TimeSpan.FromSeconds(2));

        // Assert
        Assert.Equal(2, sink.FlushCalls);
        Assert.Equal(1, pipeline.Stats().SinkFailures);
        Assert.Single(sink.Snapshot());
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
        var flush = pipeline.FlushAsync(cancellation.Token);

        // Act
        cancellation.Cancel();
        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => flush);

        // Assert
        Assert.NotNull(exception);
        Assert.Equal(1, pipeline.PendingFlushWaiters);
        sink.AppendGate.TrySetResult();
        await pipeline.FlushAsync().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(0, pipeline.PendingFlushWaiters);
    }

    [Fact]
    public async Task FlushCoversOnlyRecordsAdmittedBeforeTheCall()
    {
        // Arrange
        var flushGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sink = new TestLogSink { FlushGate = flushGate };
        await using var pipeline = CreatePipeline(sink);
        var context = LoggingFixtures.Context();
        pipeline.TryEmit(FlushSpec(count: 1), context);
        await WaitUntilAsync(() => sink.Snapshot().Count == 1);

        // Act
        var flushTask = pipeline.FlushAsync();
        await sink.FlushEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        pipeline.TryEmit(FlushSpec(count: 2), context);
        var duringFlush = sink.Snapshot();
        var completedWhileFlushing = flushTask.IsCompleted;
        flushGate.TrySetResult();
        await flushTask.WaitAsync(TimeSpan.FromSeconds(2));

        // Assert
        var record = Assert.Single(duringFlush);
        Assert.Equal(1, record.Attributes.Values["count"].IntegerValue);
        Assert.False(completedWhileFlushing);
    }

    [Fact]
    public async Task RecordsAdmittedAfterAFlushAreDeliveredByTheNextFlush()
    {
        // Arrange
        var sink = new TestLogSink();
        await using var pipeline = CreatePipeline(sink);
        var context = LoggingFixtures.Context();
        pipeline.TryEmit(FlushSpec(count: 1), context);
        await pipeline.FlushAsync();
        pipeline.TryEmit(FlushSpec(count: 2), context);

        // Act
        await pipeline.FlushAsync().WaitAsync(TimeSpan.FromSeconds(2));

        // Assert
        var delivered = sink.Snapshot();
        Assert.Equal([1, 2], delivered.Select(record => record.Attributes.Values["count"].IntegerValue));
        Assert.Equal([1L, 2L], delivered.Select(record => record.Sequence));
    }

    [Fact]
    public async Task ALaterFlushJoinsTheBoundedSuccessorGeneration()
    {
        // Arrange
        var flushGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sink = new TestLogSink { FlushGate = flushGate };
        await using var pipeline = CreatePipeline(sink);
        var context = LoggingFixtures.Context();
        pipeline.TryEmit(FlushSpec(count: 1), context);
        await WaitUntilAsync(() => sink.Snapshot().Count == 1);
        var firstFlush = pipeline.FlushAsync();
        await sink.FlushEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        pipeline.TryEmit(FlushSpec(count: 2), context);

        // Act
        var secondFlush = pipeline.FlushAsync();
        var pending = pipeline.PendingFlushWaiters;
        flushGate.TrySetResult();
        await Task.WhenAll(firstFlush, secondFlush).WaitAsync(TimeSpan.FromSeconds(2));

        // Assert
        Assert.Equal(2, pending);
        Assert.Equal(0, pipeline.PendingFlushWaiters);
        Assert.Equal(
            [1, 2],
            sink.Snapshot().Select(record => record.Attributes.Values["count"].IntegerValue));
    }

    [Fact]
    public async Task AThirdFlushWaitsOnTheBoundedSuccessorGeneration()
    {
        // Arrange
        var appendGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sink = new TestLogSink { AppendGate = appendGate };
        await using var pipeline = CreatePipeline(
            sink,
            options: Options(drainTimeout: TimeSpan.FromSeconds(2)));
        var context = LoggingFixtures.Context();
        pipeline.TryEmit(FlushSpec(count: 1), context);
        await sink.AppendEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var firstFlush = pipeline.FlushAsync();
        pipeline.TryEmit(FlushSpec(count: 2), context);
        var secondFlush = pipeline.FlushAsync();

        // Act
        pipeline.TryEmit(FlushSpec(count: 3), context);
        var thirdFlush = pipeline.FlushAsync();
        var pending = pipeline.PendingFlushWaiters;
        appendGate.TrySetResult();
        await Task.WhenAll(firstFlush, secondFlush, thirdFlush).WaitAsync(TimeSpan.FromSeconds(2));

        // Assert
        Assert.Equal(2, pending);
        Assert.Equal(0, pipeline.PendingFlushWaiters);
        Assert.Equal(
            [1, 2, 3],
            sink.Snapshot().Select(record => record.Attributes.Values["count"].IntegerValue));
    }

    [Fact]
    public async Task FlushAfterAShutdownTimeoutIsRejected()
    {
        // Arrange
        var appendGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sink = new TestLogSink { AppendGate = appendGate, IgnoreCancellation = true };
        await using var pipeline = CreatePipeline(
            sink,
            options: Options(drainTimeout: TimeSpan.FromMilliseconds(20)));
        pipeline.TryEmit(FlushSpec(), LoggingFixtures.Context());
        await sink.AppendEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await pipeline.DisposeAsync();

        // Act
        var exception = await Assert.ThrowsAsync<LogFlushException>(() => pipeline.FlushAsync());

        // Assert
        Assert.Contains("shut down", exception.Message, StringComparison.Ordinal);
        appendGate.TrySetResult();
    }

    [Fact]
    public async Task CancelledFlushWaitersCoalesceAndDoNotAccumulate()
    {
        // Arrange
        var appendGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sink = new TestLogSink { AppendGate = appendGate };
        await using var pipeline = CreatePipeline(
            sink,
            options: Options(drainTimeout: TimeSpan.FromSeconds(2)));
        pipeline.TryEmit(FlushSpec(count: 1), LoggingFixtures.Context());
        await sink.AppendEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var sources = Enumerable.Range(0, 20)
            .Select(_ => new CancellationTokenSource())
            .ToArray();
        var flushes = sources.Select(source => pipeline.FlushAsync(source.Token)).ToArray();

        // Act
        foreach (var source in sources)
        {
            source.Cancel();
        }

        var exceptions = await Task.WhenAll(
            flushes.Select(flush => Assert.ThrowsAnyAsync<OperationCanceledException>(() => flush)));

        // Assert
        Assert.Equal(20, exceptions.Length);
        Assert.Equal(1, pipeline.PendingFlushWaiters);
        appendGate.TrySetResult();
        await pipeline.FlushAsync().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(0, pipeline.PendingFlushWaiters);
        foreach (var source in sources)
        {
            source.Dispose();
        }
    }

    [Fact]
    public async Task ShutdownAbandonsOnlyQueuedRecords()
    {
        // Arrange
        var appendGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sink = new TestLogSink
        {
            AppendGate = appendGate,
            IgnoreCancellation = true,
        };
        var pipeline = CreatePipeline(
            sink,
            options: Options(drainTimeout: TimeSpan.FromMilliseconds(20)));
        pipeline.TryEmit(FlushSpec(count: 1), LoggingFixtures.Context());
        await sink.AppendEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        pipeline.TryEmit(FlushSpec(count: 2), LoggingFixtures.Context());

        // Act
        await pipeline.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));

        // Assert
        var stats = pipeline.Stats();
        Assert.Equal(1, stats.Drops.Dropped(LogDropReason.ShutdownAbandoned));
        Assert.Equal(0, stats.Queue.Count);
        appendGate.TrySetResult();
    }

    [Fact]
    public async Task ShutdownRejectsAdmissionsAfterStop()
    {
        // Arrange
        var appendGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sink = new TestLogSink
        {
            AppendGate = appendGate,
            IgnoreCancellation = true,
        };
        var pipeline = CreatePipeline(
            sink,
            options: Options(drainTimeout: TimeSpan.FromMilliseconds(20)));
        pipeline.TryEmit(FlushSpec(), LoggingFixtures.Context());
        await sink.AppendEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await pipeline.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));

        // Act
        var admission = pipeline.TryEmit(FlushSpec(), LoggingFixtures.Context());

        // Assert
        Assert.Equal(LogAdmission.Dropped, admission);
        Assert.Equal(1, pipeline.Stats().Drops.Dropped(LogDropReason.Stopped));
        appendGate.TrySetResult();
    }

    [Fact]
    public async Task ReleasedInFlightBatchAfterShutdownIsDeliveredAndNotCountedAsAbandoned()
    {
        // Arrange
        var appendGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sink = new TestLogSink
        {
            AppendGate = appendGate,
            IgnoreCancellation = true,
        };
        var pipeline = CreatePipeline(
            sink,
            options: Options(drainTimeout: TimeSpan.FromMilliseconds(20)));
        pipeline.TryEmit(FlushSpec(), LoggingFixtures.Context());
        await sink.AppendEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await pipeline.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));

        // Act
        appendGate.TrySetResult();
        await WaitUntilAsync(() => sink.Snapshot().Count == 1);

        // Assert
        Assert.Equal(0, pipeline.Stats().Drops.Dropped(LogDropReason.ShutdownAbandoned));
        Assert.Single(sink.Snapshot());
    }

    [Fact]
    public async Task DisposeFailsAPendingFlushWaiterWhenTheDrainTimesOut()
    {
        // Arrange
        var appendGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sink = new TestLogSink
        {
            AppendGate = appendGate,
            IgnoreCancellation = true,
        };
        var pipeline = CreatePipeline(
            sink,
            options: Options(drainTimeout: TimeSpan.FromMilliseconds(20)));
        pipeline.TryEmit(FlushSpec(), LoggingFixtures.Context());
        await sink.AppendEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var flush = pipeline.FlushAsync();

        // Act
        await pipeline.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        var exception = await Assert.ThrowsAsync<LogFlushException>(() => flush);

        // Assert
        Assert.Equal(0, pipeline.PendingFlushWaiters);
        Assert.Equal(0, pipeline.Stats().Drops.Dropped(LogDropReason.ShutdownAbandoned));
        Assert.Equal(
            "the logging pipeline shut down before the flush boundary was reached",
            exception.Message);
        appendGate.TrySetResult();
    }

    [Fact]
    public async Task DisposeFailsEveryPendingFlushGenerationAtTheDrainDeadline()
    {
        // Arrange
        var appendGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sink = new TestLogSink { AppendGate = appendGate, IgnoreCancellation = true };
        var pipeline = CreatePipeline(
            sink,
            options: Options(drainTimeout: TimeSpan.FromMilliseconds(20)));
        pipeline.TryEmit(FlushSpec(count: 1), LoggingFixtures.Context());
        await sink.AppendEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var active = pipeline.FlushAsync();
        pipeline.TryEmit(FlushSpec(count: 2), LoggingFixtures.Context());
        var next = pipeline.FlushAsync();
        Assert.Equal(2, pipeline.PendingFlushWaiters);

        // Act
        await pipeline.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        var activeFailure = await Assert.ThrowsAsync<LogFlushException>(() => active);
        var nextFailure = await Assert.ThrowsAsync<LogFlushException>(() => next);

        // Assert
        Assert.Equal(0, pipeline.PendingFlushWaiters);
        Assert.Equal(1, pipeline.Stats().Drops.Dropped(LogDropReason.ShutdownAbandoned));
        Assert.Equal("the logging pipeline shut down before the flush boundary was reached", activeFailure.Message);
        Assert.Equal("the logging pipeline shut down before the flush boundary was reached", nextFailure.Message);
        appendGate.TrySetResult();
    }

    [Fact]
    public async Task ShutdownCancelsAFlushDueThatHonorsTheAbortToken()
    {
        // Arrange
        var sink = new CancellationAwareFlushSink();
        var pipeline = CreatePipeline(
            sink,
            options: Options(drainTimeout: TimeSpan.FromMilliseconds(20)));
        pipeline.TryEmit(FlushSpec(), LoggingFixtures.Context());
        var flush = pipeline.FlushAsync();
        await sink.FlushEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        // Act
        await pipeline.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        await sink.FlushCancelled.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await Assert.ThrowsAsync<LogFlushException>(() => flush);

        // Assert
        Assert.Equal(1, pipeline.Stats().SinkFailures);
    }

    [Fact]
    public async Task ShutdownCancelsAFinalFlushThatHonorsTheAbortToken()
    {
        // Arrange
        var sink = new CancellationAwareFlushSink();
        var pipeline = CreatePipeline(
            sink,
            options: Options(drainTimeout: TimeSpan.FromMilliseconds(20)));
        var disposing = pipeline.DisposeAsync().AsTask();
        await sink.FlushEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        // Act
        await disposing.WaitAsync(TimeSpan.FromSeconds(2));
        await sink.FlushCancelled.Task.WaitAsync(TimeSpan.FromSeconds(2));

        // Assert
        Assert.Equal(1, pipeline.Stats().SinkFailures);
    }

    [Fact]
    public async Task AnInFlightBatchThatFailsAfterTheShutdownDrainIsNotCountedAsDropped()
    {
        // Arrange
        var appendGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sink = new TestLogSink
        {
            AppendGate = appendGate,
            IgnoreCancellation = true,
            FailAppends = 10,
        };
        var pipeline = CreatePipeline(
            sink,
            options: Options(
                attempts: 100,
                retryDelay: TimeSpan.FromMilliseconds(5),
                retryBudget: TimeSpan.FromMilliseconds(20),
                drainTimeout: TimeSpan.FromMilliseconds(20)));
        pipeline.TryEmit(FlushSpec(), LoggingFixtures.Context());
        await sink.AppendEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await pipeline.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));

        // Act
        appendGate.TrySetResult();
        await WaitUntilAsync(() => pipeline.Stats().SinkFailures >= 2);

        // Assert
        Assert.Equal(0, pipeline.Stats().Drops.Dropped(LogDropReason.SinkFailure));
        Assert.Equal(0, pipeline.Stats().Drops.Dropped(LogDropReason.ShutdownAbandoned));
    }

    [Fact]
    public async Task ConcurrentDisposeCallersBothComplete()
    {
        // Arrange
        var appendGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sink = new TestLogSink
        {
            AppendGate = appendGate,
            IgnoreCancellation = true,
        };
        var pipeline = CreatePipeline(
            sink,
            options: Options(drainTimeout: TimeSpan.FromMilliseconds(20)));
        pipeline.TryEmit(FlushSpec(), LoggingFixtures.Context());
        await sink.AppendEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        // Act
        await Task.WhenAll(
            pipeline.DisposeAsync().AsTask(),
            pipeline.DisposeAsync().AsTask()).WaitAsync(TimeSpan.FromSeconds(2));

        // Assert
        Assert.Equal(0, pipeline.Stats().Drops.Dropped(LogDropReason.ShutdownAbandoned));
        appendGate.TrySetResult();
        await WaitUntilAsync(() => sink.Snapshot().Count == 1);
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
        sink.FlushGate.TrySetResult();
    }

    [Fact]
    public async Task DisposeDoesNotWaitForASinkThatBlocksSynchronouslyInFlush()
    {
        // Arrange
        var sink = new SynchronousBlockingSink();
        var pipeline = CreatePipeline(
            sink,
            options: Options(drainTimeout: TimeSpan.FromMilliseconds(20)));

        // Act
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var dispose = pipeline.DisposeAsync().AsTask();
        var enteredFlush = sink.Entered.Wait(TimeSpan.FromSeconds(2));
        await dispose.WaitAsync(TimeSpan.FromSeconds(2));
        var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(started);

        // Assert
        Assert.True(enteredFlush);
        Assert.True(elapsed < TimeSpan.FromSeconds(2));
        Assert.Equal(1, sink.Flushes);
        sink.Gate.Set();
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
    public async Task CompositionWiresDefaults()
    {
        // Arrange
        var sink = new TestLogSink();
        var pipeline = LoggingComposition.CreatePipeline(
            Options(),
            sink,
            TestClocks.Fixed(LoggingFixtures.Timestamp));
        pipeline.TryEmit(FlushSpec(), LoggingFixtures.Context());

        // Act
        await pipeline.FlushAsync();

        // Assert
        Assert.Single(sink.Snapshot());
        await pipeline.DisposeAsync();
    }

    [Fact]
    public async Task CompositionAcceptsCustomCatalogAndRedactor()
    {
        // Arrange
        var sink = new TestLogSink();
        var redactor = new CountingRedactor();
        var catalog = new LogCatalog(
        [
            new LogEventDefinition(
                "logging.test",
                LogLevel.Info,
                LogSubsystem.Logging,
                [LogFieldDefinition.Number("count", 0)]),
        ]);
        var pipeline = LoggingComposition.CreatePipeline(
            Options(),
            sink,
            TestClocks.Fixed(LoggingFixtures.Timestamp),
            catalog,
            redactor);
        var spec = new LogEventSpec(
            "logging.test",
            LogLevel.Info,
            fields: LoggingFixtures.Fields(("count", LogValue.FromInteger(2))));
        pipeline.TryEmit(spec, LoggingFixtures.Context());

        // Act
        await pipeline.FlushAsync();

        // Assert
        Assert.Equal(1, redactor.Calls);
        Assert.Equal("logging.test", Assert.Single(sink.Snapshot()).Event);
        await pipeline.DisposeAsync();
    }

    [Fact]
    public void CompositionRejectsNullOptions()
    {
        // Arrange
        var sink = new TestLogSink();
        var clock = TestClocks.Fixed(LoggingFixtures.Timestamp);

        // Act / Assert
        Assert.Throws<ArgumentNullException>(
            () => LoggingComposition.CreatePipeline(null!, sink, clock));
    }

    [Fact]
    public void CompositionRejectsNullSink()
    {
        // Arrange
        var clock = TestClocks.Fixed(LoggingFixtures.Timestamp);

        // Act / Assert
        Assert.Throws<ArgumentNullException>(
            () => LoggingComposition.CreatePipeline(Options(), null!, clock));
    }

    [Fact]
    public void CompositionRejectsNullClock()
    {
        // Arrange
        var sink = new TestLogSink();

        // Act / Assert
        Assert.Throws<ArgumentNullException>(
            () => LoggingComposition.CreatePipeline(Options(), sink, null!));
    }

    [Fact]
    public void CreateCollectorQueueStartsEmpty()
    {
        // Act
        var queue = LoggingComposition.CreateCollectorQueue();

        // Assert
        Assert.Equal(0, queue.Snapshot().Count);
        Assert.False(queue.IsSaturated);
    }

    [Fact]
    public async Task NullSinkCompletesAppend()
    {
        // Arrange
        var sink = new NullLogSink();
        var record = LoggingFixtures.Record();

        // Act
        var append = sink.AppendBatchAsync(new[] { record }, CancellationToken.None);

        // Assert
        await append;
        Assert.True(append.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task NullSinkCompletesFlush()
    {
        // Arrange
        var sink = new NullLogSink();

        // Act
        var flush = sink.FlushAsync(CancellationToken.None);

        // Assert
        await flush;
        Assert.True(flush.IsCompletedSuccessfully);
    }

    internal static LogEventSpec FlushSpec(LogLevel level = LogLevel.Info, int count = 1) =>
        new(
            "logging.pipeline.flush",
            level,
            fields: LoggingFixtures.Fields(("count", LogValue.FromInteger(count))));

    internal static LogPipelineOptions Options(
        LogLevel minimumLevel = LogLevel.Debug,
        int attempts = 3,
        TimeSpan? retryDelay = null,
        TimeSpan? retryBudget = null,
        TimeSpan? drainTimeout = null)
    {
        return new LogPipelineOptions
        {
            Instance = "9f2c1d7a4b6e8c019f2c1d7a4b6e8c01",
            Build = "0.8.23",
            MinimumLevel = minimumLevel,
            SinkRetryAttempts = attempts,
            SinkRetryDelay = retryDelay ?? TimeSpan.FromMilliseconds(1),
            SinkRetryBudget = retryBudget ?? TimeSpan.FromSeconds(1),
            DrainTimeout = drainTimeout ?? TimeSpan.FromMilliseconds(200),
        };
    }

    internal static LogPipeline CreatePipeline(
        ILogSink sink,
        LogPipelineOptions? options = null,
        ILogQueue? queue = null,
        LogCatalog? catalog = null,
        ILogRedactor? redactor = null)
    {
        return new LogPipeline(
            sink,
            queue ?? ProducerQueue(),
            catalog ?? LogCatalog.CreateCore(),
            redactor ?? new FleetRedactor(),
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

    private static BoundedLogQueue ProducerQueue() =>
        new(LogQueueLimits.Producer, new MonitorLogQueueGate());

    private static LogCatalog CountCatalog() =>
        new(
        [
            new LogEventDefinition(
                "logging.test",
                LogLevel.Info,
                LogSubsystem.Logging,
                [LogFieldDefinition.Number("count", 0)]),
        ]);

    private static LogEventSpec CountSpec() =>
        new(
            "logging.test",
            LogLevel.Info,
            fields: LoggingFixtures.Fields(("count", LogValue.FromInteger(1))));
}
