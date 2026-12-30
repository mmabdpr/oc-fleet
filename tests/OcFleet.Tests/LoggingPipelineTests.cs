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
        BoundedLogBuffer queue = ProducerQueue();
        var catalog = LogCatalog.CreateCore();
        var redactor = new FleetRedactor();
        TestClock clock = TestClocks.Fixed(LoggingFixtures.Timestamp);

        // Act / Assert
        Assert.Throws<ArgumentNullException>(
            () => new LogPipeline(null!, queue, catalog, redactor, clock, new ManualLogTimeSource(), Options()));
    }

    [Fact]
    public void ConstructorRejectsNullQueue()
    {
        // Arrange
        var sink = new TestLogSink();
        var catalog = LogCatalog.CreateCore();
        var redactor = new FleetRedactor();
        TestClock clock = TestClocks.Fixed(LoggingFixtures.Timestamp);

        // Act / Assert
        Assert.Throws<ArgumentNullException>(
            () => new LogPipeline(sink, null!, catalog, redactor, clock, new ManualLogTimeSource(), Options()));
    }

    [Fact]
    public void ConstructorRejectsNullCatalog()
    {
        // Arrange
        var sink = new TestLogSink();
        BoundedLogBuffer queue = ProducerQueue();
        var redactor = new FleetRedactor();
        TestClock clock = TestClocks.Fixed(LoggingFixtures.Timestamp);

        // Act / Assert
        Assert.Throws<ArgumentNullException>(
            () => new LogPipeline(sink, queue, null!, redactor, clock, new ManualLogTimeSource(), Options()));
    }

    [Fact]
    public void ConstructorRejectsNullRedactor()
    {
        // Arrange
        var sink = new TestLogSink();
        BoundedLogBuffer queue = ProducerQueue();
        var catalog = LogCatalog.CreateCore();
        TestClock clock = TestClocks.Fixed(LoggingFixtures.Timestamp);

        // Act / Assert
        Assert.Throws<ArgumentNullException>(
            () => new LogPipeline(sink, queue, catalog, null!, clock, new ManualLogTimeSource(), Options()));
    }

    [Fact]
    public void ConstructorRejectsNullClock()
    {
        // Arrange
        var sink = new TestLogSink();
        BoundedLogBuffer queue = ProducerQueue();
        var catalog = LogCatalog.CreateCore();
        var redactor = new FleetRedactor();

        // Act / Assert
        Assert.Throws<ArgumentNullException>(
            () => new LogPipeline(sink, queue, catalog, redactor, null!, new ManualLogTimeSource(), Options()));
    }

    [Fact]
    public void ConstructorRejectsNullTimeSource()
    {
        // Arrange
        var sink = new TestLogSink();
        BoundedLogBuffer queue = ProducerQueue();
        var catalog = LogCatalog.CreateCore();
        var redactor = new FleetRedactor();
        TestClock clock = TestClocks.Fixed(LoggingFixtures.Timestamp);

        // Act / Assert
        Assert.Throws<ArgumentNullException>(
            () => new LogPipeline(sink, queue, catalog, redactor, clock, null!, Options()));
    }

    [Fact]
    public void ConstructorRejectsNullOptions()
    {
        // Arrange
        var sink = new TestLogSink();
        BoundedLogBuffer queue = ProducerQueue();
        var catalog = LogCatalog.CreateCore();
        var redactor = new FleetRedactor();
        TestClock clock = TestClocks.Fixed(LoggingFixtures.Timestamp);

        // Act / Assert
        Assert.Throws<ArgumentNullException>(
            () => new LogPipeline(sink, queue, catalog, redactor, clock, new ManualLogTimeSource(), null!));
    }

    [Fact]
    public void ConstructorRejectsInvalidOptions()
    {
        // Arrange
        var sink = new TestLogSink();
        BoundedLogBuffer queue = ProducerQueue();
        var catalog = LogCatalog.CreateCore();
        var redactor = new FleetRedactor();
        TestClock clock = TestClocks.Fixed(LoggingFixtures.Timestamp);

        // Act / Assert
        Assert.Throws<ArgumentException>(
            () => new LogPipeline(
                sink,
                queue,
                catalog,
                redactor,
                clock,
                new ManualLogTimeSource(),
                Options() with { Instance = "" }));
    }

    [Fact]
    public async Task TryEmitFiltersNullSpec()
    {
        // Arrange
        await using LogPipeline pipeline = CreatePipeline(new TestLogSink());
        OperationContext context = LoggingFixtures.Context();

        // Act
        LogAdmission admission = pipeline.TryEmit(null!, context);

        // Assert
        Assert.Equal(LogAdmission.Filtered, admission);
        Assert.Equal(1, pipeline.Stats().Drops.Filtered(LogDropReason.InvalidEvent));
        Assert.Equal(1, pipeline.Stats().Filtered);
    }

    [Fact]
    public async Task FlushWithNoAcceptedRecordsReturnsImmediately()
    {
        // Arrange
        await using LogPipeline pipeline = CreatePipeline(new TestLogSink());

        // Act
        Task flush = pipeline.FlushAsync();

        // Assert
        Assert.True(flush.IsCompletedSuccessfully);
        await flush;
    }

    [Fact]
    public async Task TryEmitFiltersNullContext()
    {
        // Arrange
        await using LogPipeline pipeline = CreatePipeline(new TestLogSink());

        // Act
        LogAdmission admission = pipeline.TryEmit(FlushSpec(), null!);

        // Assert
        Assert.Equal(LogAdmission.Filtered, admission);
        Assert.Equal(1, pipeline.Stats().Drops.Filtered(LogDropReason.InvalidEvent));
    }

    [Fact]
    public async Task TryEmitFiltersBelowMinimumLevel()
    {
        // Arrange
        await using LogPipeline pipeline = CreatePipeline(
            new TestLogSink(),
            options: Options(minimumLevel: LogLevel.Warn));

        // Act
        LogAdmission admission = pipeline.TryEmit(FlushSpec(), LoggingFixtures.Context());

        // Assert
        Assert.Equal(LogAdmission.Filtered, admission);
        Assert.Equal(1, pipeline.Stats().Drops.Filtered(LogDropReason.BelowMinimumLevel));
    }

    [Fact]
    public async Task TryEmitFiltersUnknownEvent()
    {
        // Arrange
        await using LogPipeline pipeline = CreatePipeline(new TestLogSink());
        var spec = new LogEventSpec("logging.missing", LogLevel.Info);

        // Act
        LogAdmission admission = pipeline.TryEmit(spec, LoggingFixtures.Context());

        // Assert
        Assert.Equal(LogAdmission.Filtered, admission);
        Assert.Equal(1, pipeline.Stats().Drops.Filtered(LogDropReason.InvalidEvent));
    }

    [Fact]
    public async Task TryEmitFiltersUnknownField()
    {
        // Arrange
        await using LogPipeline pipeline = CreatePipeline(new TestLogSink());

        // Act
        LogAdmission admission = pipeline.TryEmit(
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
        await using LogPipeline pipeline = CreatePipeline(
            new TestLogSink(),
            catalog: new LogCatalog([definition]));
        var spec = new LogEventSpec("logging.test", LogLevel.Info, errorCode: "unknown_error");

        // Act
        LogAdmission admission = pipeline.TryEmit(spec, LoggingFixtures.Context());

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
        await using LogPipeline pipeline = CreatePipeline(
            new TestLogSink(),
            catalog: new LogCatalog([definition]));
        var spec = new LogEventSpec(
            "logging.test",
            LogLevel.Info,
            errorCode: "known_error",
            fields: LoggingFixtures.Fields(("count", LogValue.FromInteger(1))));

        // Act
        LogAdmission admission = pipeline.TryEmit(spec, LoggingFixtures.Context());

        // Assert
        Assert.Equal(LogAdmission.Accepted, admission);
    }

    [Fact]
    public async Task TryEmitFiltersWrongFieldKind()
    {
        // Arrange
        await using LogPipeline pipeline = CreatePipeline(new TestLogSink(), catalog: CountCatalog());

        // Act
        LogAdmission admission = pipeline.TryEmit(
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
        await using LogPipeline pipeline = CreatePipeline(new TestLogSink(), catalog: CountCatalog());

        // Act
        LogAdmission admission = pipeline.TryEmit(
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
        await using LogPipeline pipeline = CreatePipeline(
            new TestLogSink(),
            catalog: new LogCatalog([definition]));
        var spec = new LogEventSpec(
            "logging.test",
            LogLevel.Info,
            fields: LoggingFixtures.Fields(("process", LogValue.FromText("other"))));

        // Act
        LogAdmission admission = pipeline.TryEmit(spec, LoggingFixtures.Context());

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
        await using LogPipeline pipeline = CreatePipeline(
            new TestLogSink(),
            catalog: new LogCatalog([definition]));
        var spec = new LogEventSpec(
            "logging.test",
            LogLevel.Info,
            fields: LoggingFixtures.Fields(("name", LogValue.FromText("abcdef"))));

        // Act
        LogAdmission admission = pipeline.TryEmit(spec, LoggingFixtures.Context());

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
        await using LogPipeline pipeline = CreatePipeline(sink, catalog: new LogCatalog([definition]));
        var spec = new LogEventSpec(
            "logging.test",
            LogLevel.Info,
            fields: LoggingFixtures.Fields(
                ("detail", LogValue.FromText("Authorization: Basic dXNlcjpwYXNz"))));

        // Act
        LogAdmission admission = pipeline.TryEmit(spec, LoggingFixtures.Context());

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
        await using LogPipeline pipeline = CreatePipeline(sink, catalog: new LogCatalog([definition]));
        var spec = new LogEventSpec(
            "logging.test",
            LogLevel.Info,
            fields: LoggingFixtures.Fields(("blob", LogValue.FromText(new string('x', 400)))));
        LogAdmission admission = pipeline.TryEmit(spec, LoggingFixtures.Context());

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
        LogFieldDefinition[] rules = Enumerable.Range(0, 20)
            .Select(index => LogFieldDefinition.Token($"f{index:00}", 400))
            .ToArray();
        (string, LogValue)[] values = Enumerable.Range(0, 20)
            .Select(index => ($"f{index:00}", LogValue.FromText(new string('x', 400))))
            .ToArray();
        var definition = new LogEventDefinition(
            "logging.test",
            LogLevel.Info,
            LogSubsystem.Logging,
            rules);
        await using LogPipeline pipeline = CreatePipeline(
            new TestLogSink(),
            catalog: new LogCatalog([definition]));
        var spec = new LogEventSpec(
            "logging.test",
            LogLevel.Info,
            fields: LogFields.From(values));

        // Act
        LogAdmission admission = pipeline.TryEmit(spec, LoggingFixtures.Context());

        // Assert
        Assert.Equal(LogAdmission.Filtered, admission);
        Assert.Equal(1, pipeline.Stats().Drops.Filtered(LogDropReason.InvalidRecord));
    }

    [Fact]
    public async Task TryEmitAcceptsSchemaValidRecord()
    {
        // Arrange
        await using LogPipeline pipeline = CreatePipeline(new TestLogSink());

        // Act
        LogAdmission admission = pipeline.TryEmit(FlushSpec(), LoggingFixtures.Context());

        // Assert
        Assert.Equal(LogAdmission.Accepted, admission);
        Assert.Equal(1, pipeline.Stats().Accepted);
    }

    [Fact]
    public async Task FlushDeliversTheAcceptedRecord()
    {
        // Arrange
        var sink = new TestLogSink();
        await using LogPipeline pipeline = CreatePipeline(sink);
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
        LogRecord record = Assert.Single(sink.Snapshot());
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
        await using LogPipeline pipeline = CreatePipeline(sink, catalog: new LogCatalog([definition]));
        var spec = new LogEventSpec(
            "logging.test",
            LogLevel.Info,
            fields: LoggingFixtures.Fields(("text", LogValue.FromText("token=secret"))));

        // Act
        LogAdmission admission = pipeline.TryEmit(spec, LoggingFixtures.Context());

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
        await using LogPipeline pipeline = CreatePipeline(sink, catalog: new LogCatalog([definition]));
        var spec = new LogEventSpec(
            "logging.test",
            LogLevel.Info,
            fields: LoggingFixtures.Fields(("text", LogValue.FromText(payload))));

        // Act
        LogAdmission admission = pipeline.TryEmit(spec, LoggingFixtures.Context());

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
        await using LogPipeline pipeline = CreatePipeline(sink, catalog: new LogCatalog([definition]));
        var spec = new LogEventSpec(
            "logging.test",
            LogLevel.Info,
            fields: LoggingFixtures.Fields(("detail", LogValue.FromText("https://example.com/private"))));

        // Act
        LogAdmission admission = pipeline.TryEmit(spec, LoggingFixtures.Context());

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
        await using LogPipeline pipeline = CreatePipeline(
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
        LogRecord record = Assert.Single(sink.Snapshot());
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
        await using LogPipeline pipeline = CreatePipeline(
            new TestLogSink(),
            catalog: new LogCatalog([definition]));
        var spec = new LogEventSpec(
            "logging.test",
            LogLevel.Info,
            outcome: LogOutcome.Error,
            fields: LoggingFixtures.Fields(("count", LogValue.FromInteger(1))));

        // Act
        LogAdmission admission = pipeline.TryEmit(spec, LoggingFixtures.Context());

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
        await using LogPipeline pipeline = CreatePipeline(
            new TestLogSink(),
            catalog: new LogCatalog([definition]));
        var spec = new LogEventSpec(
            "logging.test",
            LogLevel.Info,
            outcome: LogOutcome.Ok,
            fields: LoggingFixtures.Fields(("count", LogValue.FromInteger(1))));

        // Act
        LogAdmission admission = pipeline.TryEmit(spec, LoggingFixtures.Context());

        // Assert
        Assert.Equal(LogAdmission.Accepted, admission);
    }

    [Fact]
    public async Task TryEmitUsesExplicitFieldsOverSpecFields()
    {
        // Arrange
        var sink = new TestLogSink();
        await using LogPipeline pipeline = CreatePipeline(sink, catalog: CountCatalog());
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
        await using LogPipeline pipeline = CreatePipeline(sink, redactor: redactor);

        // Act
        LogAdmission admission = pipeline.TryEmit(FlushSpec(), LoggingFixtures.Context());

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
        await using LogPipeline pipeline = CreatePipeline(new TestLogSink(), redactor: redactor);

        // Act
        LogAdmission admission = pipeline.TryEmit(FlushSpec(), LoggingFixtures.Context());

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
        await using LogPipeline pipeline = CreatePipeline(
            new TestLogSink(),
            queue: queue,
            redactor: redactor);

        // Act
        LogAdmission admission = pipeline.TryEmit(FlushSpec(), LoggingFixtures.Context());

        // Assert
        Assert.Equal(LogAdmission.Dropped, admission);
        Assert.Equal(0, redactor.Calls);
        Assert.Equal(1, pipeline.Stats().Drops.Dropped(LogDropReason.QueueFull));
    }

    [Fact]
    public async Task TryEmitDropsWhenThePipelineHasStopped()
    {
        // Arrange
        LogPipeline pipeline = CreatePipeline(new TestLogSink());
        await pipeline.DisposeAsync();

        // Act
        LogAdmission admission = pipeline.TryEmit(FlushSpec(), LoggingFixtures.Context());

        // Assert
        Assert.Equal(LogAdmission.Dropped, admission);
        Assert.Equal(1, pipeline.Stats().Drops.Dropped(LogDropReason.Stopped));
    }

    [Fact]
    public async Task MinimumLevelSetterChangesEnablement()
    {
        // Arrange
        await using LogPipeline pipeline = CreatePipeline(new TestLogSink());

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
        await using LogPipeline pipeline = CreatePipeline(new TestLogSink());

        // Act / Assert
        Assert.Throws<ArgumentOutOfRangeException>(() => pipeline.MinimumLevel = (LogLevel)99);
    }

    [Fact]
    public async Task QueueFullAdmissionIsDropped()
    {
        // Arrange
        await using LogPipeline pipeline = CreatePipeline(
            new TestLogSink(),
            queue: new StubLogQueue { Admission = LogQueueAdmission.Full });

        // Act
        LogAdmission admission = pipeline.TryEmit(FlushSpec(), LoggingFixtures.Context());

        // Assert
        Assert.Equal(LogAdmission.Dropped, admission);
        Assert.Equal(1, pipeline.Stats().Drops.Dropped(LogDropReason.QueueFull));
    }

    [Fact]
    public async Task QueueContentionAdmissionIsDropped()
    {
        // Arrange
        await using LogPipeline pipeline = CreatePipeline(
            new TestLogSink(),
            queue: new StubLogQueue { Admission = LogQueueAdmission.Contention });

        // Act
        LogAdmission admission = pipeline.TryEmit(FlushSpec(), LoggingFixtures.Context());

        // Assert
        Assert.Equal(LogAdmission.Dropped, admission);
        Assert.Equal(1, pipeline.Stats().Drops.Dropped(LogDropReason.QueueContention));
    }

    [Fact]
    public async Task QueueClosedAdmissionIsDropped()
    {
        // Arrange
        await using LogPipeline pipeline = CreatePipeline(
            new TestLogSink(),
            queue: new StubLogQueue { Admission = LogQueueAdmission.Closed });

        // Act
        LogAdmission admission = pipeline.TryEmit(FlushSpec(), LoggingFixtures.Context());

        // Assert
        Assert.Equal(LogAdmission.Dropped, admission);
        Assert.Equal(1, pipeline.Stats().Drops.Dropped(LogDropReason.Stopped));
    }

    [Fact]
    public async Task UnknownQueueAdmissionIsDropped()
    {
        // Arrange
        await using LogPipeline pipeline = CreatePipeline(
            new TestLogSink(),
            queue: new StubLogQueue { Admission = (LogQueueAdmission)99 });

        // Act
        LogAdmission admission = pipeline.TryEmit(FlushSpec(), LoggingFixtures.Context());

        // Assert
        Assert.Equal(LogAdmission.Dropped, admission);
        Assert.Equal(1, pipeline.Stats().Drops.Dropped(LogDropReason.QueueFull));
    }

    [Fact]
    public async Task EmptyBatchFromQueueIsSkipped()
    {
        // Arrange
        var queue = new StubLogQueue { Count = 1, ClearCountOnDequeue = true };
        await using LogPipeline pipeline = CreatePipeline(new TestLogSink(), queue: queue);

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
        await using LogPipeline pipeline = CreatePipeline(sink, options: Options(attempts: 2));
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
        await using LogPipeline pipeline = CreatePipeline(sink, options: Options(attempts: 2));
        pipeline.TryEmit(FlushSpec(), LoggingFixtures.Context());

        // Act
        await pipeline.FlushAsync().WaitAsync(TimeSpan.FromSeconds(10));

        // Assert
        Assert.Empty(sink.Snapshot());
        Assert.Equal(1, sink.MaxConcurrentAppends);
        Assert.Equal(2, pipeline.Stats().SinkFailures);
        Assert.Equal(1, pipeline.Stats().Drops.Dropped(LogDropReason.SinkFailure));
    }

    [Fact]
    public async Task SinkFailureElapsedBudgetExhaustionDropsTheBatchAsATimeout()
    {
        // Arrange
        var sink = new TestLogSink { FailAppends = 10 };
        await using LogPipeline pipeline = CreatePipeline(
            sink,
            options: Options(
                attempts: 1_000,
                retryDelay: TimeSpan.FromMilliseconds(40),
                retryBudget: TimeSpan.FromMilliseconds(80)));
        pipeline.TryEmit(FlushSpec(), LoggingFixtures.Context());

        // Act
        await pipeline.FlushAsync().WaitAsync(TimeSpan.FromSeconds(10));

        // Assert
        Assert.Empty(sink.Snapshot());
        Assert.Equal(2, sink.AppendCalls);
        Assert.Equal(1, sink.MaxConcurrentAppends);
        Assert.Equal(2, pipeline.Stats().SinkFailures);
        Assert.Equal(1, pipeline.Stats().Drops.Dropped(LogDropReason.SinkTimeout));
    }

    [Fact]
    public async Task FlushFailureIsReportedAndCounted()
    {
        // Arrange
        var sink = new TestLogSink { FailFlushes = 1 };
        await using LogPipeline pipeline = CreatePipeline(sink);
        pipeline.TryEmit(FlushSpec(), LoggingFixtures.Context());

        // Act
        LogFlushException exception = await Assert.ThrowsAsync<LogFlushException>(
            () => pipeline.FlushAsync().WaitAsync(TimeSpan.FromSeconds(10)));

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
        await using LogPipeline pipeline = CreatePipeline(sink);
        pipeline.TryEmit(FlushSpec(), LoggingFixtures.Context());
        await FlushIgnoringFailureAsync(pipeline);

        // Act
        await pipeline.FlushAsync().WaitAsync(TimeSpan.FromSeconds(10));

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
        await using LogPipeline pipeline = CreatePipeline(sink, options: Options(drainTimeout: TimeSpan.FromSeconds(2)));
        pipeline.TryEmit(FlushSpec(), LoggingFixtures.Context());
        await sink.AppendEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        using var cancellation = new CancellationTokenSource();
        Task flush = pipeline.FlushAsync(cancellation.Token);

        // Act
        await cancellation.CancelAsync();

        Exception exception = await Record.ExceptionAsync(() => flush);
        var pendingAfterCancel = pipeline.PendingFlushWaiters;
        sink.AppendGate.TrySetResult();
        await pipeline.FlushAsync().WaitAsync(TimeSpan.FromSeconds(10));
        var pendingAfterDrain = pipeline.PendingFlushWaiters;

        // Assert
        Assert.IsType<OperationCanceledException>(exception, exactMatch: false);
        Assert.Equal(1, pendingAfterCancel);
        Assert.Equal(0, pendingAfterDrain);
    }

    [Fact]
    public async Task FlushCoversOnlyRecordsAdmittedBeforeTheCall()
    {
        // Arrange
        var flushGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sink = new TestLogSink { FlushGate = flushGate };
        await using LogPipeline pipeline = CreatePipeline(sink);
        OperationContext context = LoggingFixtures.Context();
        pipeline.TryEmit(FlushSpec(count: 1), context);
        await WaitUntilAsync(() => sink.Snapshot().Count == 1);
        Task flushTask = pipeline.FlushAsync();
        await sink.FlushEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Act
        pipeline.TryEmit(FlushSpec(count: 2), context);

        IReadOnlyList<LogRecord> duringFlush = sink.Snapshot();
        var completedWhileFlushing = flushTask.IsCompleted;
        flushGate.TrySetResult();
        await flushTask.WaitAsync(TimeSpan.FromSeconds(10));

        // Assert
        LogRecord record = Assert.Single(duringFlush);
        Assert.Equal(1, record.Attributes.Values["count"].IntegerValue);
        Assert.False(completedWhileFlushing);
    }

    [Fact]
    public async Task RecordsAdmittedAfterAFlushAreDeliveredByTheNextFlush()
    {
        // Arrange
        var sink = new TestLogSink();
        await using LogPipeline pipeline = CreatePipeline(sink);
        OperationContext context = LoggingFixtures.Context();
        pipeline.TryEmit(FlushSpec(count: 1), context);
        await pipeline.FlushAsync().WaitAsync(TimeSpan.FromSeconds(10));
        pipeline.TryEmit(FlushSpec(count: 2), context);

        // Act
        await pipeline.FlushAsync().WaitAsync(TimeSpan.FromSeconds(10));

        // Assert
        IReadOnlyList<LogRecord> delivered = sink.Snapshot();
        Assert.Equal([1, 2], delivered.Select(record => record.Attributes.Values["count"].IntegerValue));
        Assert.Equal([1L, 2L], delivered.Select(record => record.Sequence));
    }

    [Fact]
    public async Task ALaterFlushJoinsTheBoundedSuccessorGeneration()
    {
        // Arrange
        var flushGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sink = new TestLogSink { FlushGate = flushGate };
        await using LogPipeline pipeline = CreatePipeline(sink);
        OperationContext context = LoggingFixtures.Context();
        pipeline.TryEmit(FlushSpec(count: 1), context);
        await WaitUntilAsync(() => sink.Snapshot().Count == 1);
        Task firstFlush = pipeline.FlushAsync();
        await sink.FlushEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        pipeline.TryEmit(FlushSpec(count: 2), context);

        // Act
        Task secondFlush = pipeline.FlushAsync();

        var pending = pipeline.PendingFlushWaiters;
        flushGate.TrySetResult();
        await Task.WhenAll(firstFlush, secondFlush).WaitAsync(TimeSpan.FromSeconds(10));
        var remaining = pipeline.PendingFlushWaiters;

        // Assert
        Assert.Equal(2, pending);
        Assert.Equal(0, remaining);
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
        await using LogPipeline pipeline = CreatePipeline(
            sink,
            options: Options(drainTimeout: TimeSpan.FromSeconds(2)));
        OperationContext context = LoggingFixtures.Context();
        pipeline.TryEmit(FlushSpec(count: 1), context);
        await sink.AppendEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Task firstFlush = pipeline.FlushAsync();
        pipeline.TryEmit(FlushSpec(count: 2), context);
        Task secondFlush = pipeline.FlushAsync();
        pipeline.TryEmit(FlushSpec(count: 3), context);

        // Act
        Task thirdFlush = pipeline.FlushAsync();

        var pending = pipeline.PendingFlushWaiters;
        appendGate.TrySetResult();
        await Task.WhenAll(firstFlush, secondFlush, thirdFlush).WaitAsync(TimeSpan.FromSeconds(10));
        var remaining = pipeline.PendingFlushWaiters;

        // Assert
        Assert.Equal(3, pending);
        Assert.Equal(0, remaining);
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
        await using LogPipeline pipeline = CreatePipeline(
            sink,
            options: Options(drainTimeout: TimeSpan.FromMilliseconds(20)));
        pipeline.TryEmit(FlushSpec(), LoggingFixtures.Context());
        await sink.AppendEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await pipeline.DisposeAsync();

        // Act
        LogFlushException exception = await Assert.ThrowsAsync<LogFlushException>(() => pipeline.FlushAsync());

        appendGate.TrySetResult();

        // Assert
        Assert.Contains("shut down", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CancelledFlushWaitersCoalesceIntoOneGeneration()
    {
        // Arrange
        var appendGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sink = new TestLogSink { AppendGate = appendGate };
        await using LogPipeline pipeline = CreatePipeline(
            sink,
            options: Options(drainTimeout: TimeSpan.FromSeconds(2)));
        pipeline.TryEmit(FlushSpec(count: 1), LoggingFixtures.Context());
        await sink.AppendEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        CancellationTokenSource[] sources = Enumerable.Range(0, 20)
            .Select(_ => new CancellationTokenSource())
            .ToArray();
        Task[] flushes = sources.Select(source => pipeline.FlushAsync(source.Token)).ToArray();

        // Act
        foreach (CancellationTokenSource? source in sources)
        {
            await source.CancelAsync();
        }

        Exception[] exceptions = await Task.WhenAll(
            flushes.Select(flush => Record.ExceptionAsync(() => flush)));
        var pendingAfterCancel = pipeline.PendingFlushWaiters;
        appendGate.TrySetResult();
        foreach (CancellationTokenSource? source in sources)
        {
            source.Dispose();
        }

        // Assert
        Assert.All(exceptions, exception => Assert.IsType<OperationCanceledException>(exception, exactMatch: false));
        Assert.Equal(20, exceptions.Length);
        Assert.Equal(1, pendingAfterCancel);
    }

    [Fact]
    public async Task CancelledFlushWaitersDoNotAccumulateAfterTheDrain()
    {
        // Arrange
        var appendGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sink = new TestLogSink { AppendGate = appendGate };
        await using LogPipeline pipeline = CreatePipeline(
            sink,
            options: Options(drainTimeout: TimeSpan.FromSeconds(2)));
        pipeline.TryEmit(FlushSpec(count: 1), LoggingFixtures.Context());
        await sink.AppendEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        CancellationTokenSource[] sources = Enumerable.Range(0, 20)
            .Select(_ => new CancellationTokenSource())
            .ToArray();
        Task[] flushes = sources.Select(source => pipeline.FlushAsync(source.Token)).ToArray();
        foreach (CancellationTokenSource? source in sources)
        {
            await source.CancelAsync();
        }

        _ = await Task.WhenAll(flushes.Select(flush => Record.ExceptionAsync(() => flush)));
        appendGate.TrySetResult();

        // Act
        await pipeline.FlushAsync().WaitAsync(TimeSpan.FromSeconds(10));

        var pendingAfterDrain = pipeline.PendingFlushWaiters;
        foreach (CancellationTokenSource? source in sources)
        {
            source.Dispose();
        }

        // Assert
        Assert.Equal(0, pendingAfterDrain);
    }

    [Fact]
    public async Task ShutdownAbandonsQueuedRecordsAndCountsTheInFlightBatchAsUnknown()
    {
        // Arrange
        var appendGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sink = new TestLogSink
        {
            AppendGate = appendGate,
            IgnoreCancellation = true,
        };
        LogPipeline pipeline = CreatePipeline(
            sink,
            options: Options(drainTimeout: TimeSpan.FromMilliseconds(20)));
        pipeline.TryEmit(FlushSpec(count: 1), LoggingFixtures.Context());
        await sink.AppendEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        pipeline.TryEmit(FlushSpec(count: 2), LoggingFixtures.Context());

        // Act
        await pipeline.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

        LogPipelineStats stats = pipeline.Stats();
        appendGate.TrySetResult();

        // Assert
        Assert.Equal(1, stats.Drops.Dropped(LogDropReason.ShutdownAbandoned));
        Assert.Equal(1, stats.Drops.Dropped(LogDropReason.ShutdownInFlight));
        Assert.Equal(0, stats.Queue.Count);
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
        LogPipeline pipeline = CreatePipeline(
            sink,
            options: Options(drainTimeout: TimeSpan.FromMilliseconds(20)));
        pipeline.TryEmit(FlushSpec(), LoggingFixtures.Context());
        await sink.AppendEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await pipeline.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

        // Act
        LogAdmission admission = pipeline.TryEmit(FlushSpec(), LoggingFixtures.Context());

        var stoppedDrops = pipeline.Stats().Drops.Dropped(LogDropReason.Stopped);
        appendGate.TrySetResult();

        // Assert
        Assert.Equal(LogAdmission.Dropped, admission);
        Assert.Equal(1, stoppedDrops);
    }

    [Fact]
    public async Task ReleasedInFlightBatchAfterShutdownIsDeliveredAndCountedOnceAsUnknown()
    {
        // Arrange
        var appendGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sink = new TestLogSink
        {
            AppendGate = appendGate,
            IgnoreCancellation = true,
        };
        LogPipeline pipeline = CreatePipeline(
            sink,
            options: Options(drainTimeout: TimeSpan.FromMilliseconds(20)));
        pipeline.TryEmit(FlushSpec(), LoggingFixtures.Context());
        await sink.AppendEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await pipeline.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

        // Act
        appendGate.TrySetResult();
        await WaitUntilAsync(() => sink.Snapshot().Count == 1);

        // Assert
        Assert.Equal(0, pipeline.Stats().Drops.Dropped(LogDropReason.ShutdownAbandoned));
        Assert.Equal(1, pipeline.Stats().Drops.Dropped(LogDropReason.ShutdownInFlight));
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
        LogPipeline pipeline = CreatePipeline(
            sink,
            options: Options(drainTimeout: TimeSpan.FromMilliseconds(20)));
        pipeline.TryEmit(FlushSpec(), LoggingFixtures.Context());
        await sink.AppendEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Task flush = pipeline.FlushAsync();

        // Act
        await pipeline.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

        Exception exception = await Record.ExceptionAsync(() => flush);
        var pending = pipeline.PendingFlushWaiters;
        LogPipelineStats stats = pipeline.Stats();
        appendGate.TrySetResult();

        // Assert
        LogFlushException failure = Assert.IsType<LogFlushException>(exception);
        Assert.Equal(0, pending);
        Assert.Equal(0, stats.Drops.Dropped(LogDropReason.ShutdownAbandoned));
        Assert.Equal(1, stats.Drops.Dropped(LogDropReason.ShutdownInFlight));
        Assert.Equal(
            "the logging pipeline shut down before the flush boundary was reached",
            failure.Message);
    }

    [Fact]
    public async Task DisposeFailsEveryPendingFlushGenerationAtTheDrainDeadline()
    {
        // Arrange
        var appendGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sink = new TestLogSink { AppendGate = appendGate, IgnoreCancellation = true };
        LogPipeline pipeline = CreatePipeline(
            sink,
            options: Options(drainTimeout: TimeSpan.FromMilliseconds(20)));
        pipeline.TryEmit(FlushSpec(count: 1), LoggingFixtures.Context());
        await sink.AppendEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Task active = pipeline.FlushAsync();
        pipeline.TryEmit(FlushSpec(count: 2), LoggingFixtures.Context());
        Task next = pipeline.FlushAsync();

        // Act
        await pipeline.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

        Exception activeFailure = await Record.ExceptionAsync(() => active);
        Exception nextFailure = await Record.ExceptionAsync(() => next);
        var pending = pipeline.PendingFlushWaiters;
        LogPipelineStats stats = pipeline.Stats();
        appendGate.TrySetResult();

        // Assert
        Assert.Equal(0, pending);
        Assert.Equal(1, stats.Drops.Dropped(LogDropReason.ShutdownAbandoned));
        Assert.Equal(1, stats.Drops.Dropped(LogDropReason.ShutdownInFlight));
        Assert.Equal(
            "the logging pipeline shut down before the flush boundary was reached",
            Assert.IsType<LogFlushException>(activeFailure).Message);
        Assert.Equal(
            "the logging pipeline shut down before the flush boundary was reached",
            Assert.IsType<LogFlushException>(nextFailure).Message);
    }

    [Fact]
    public async Task ShutdownCancelsAFlushDueThatHonorsTheAbortToken()
    {
        // Arrange
        var sink = new CancellationAwareFlushSink();
        LogPipeline pipeline = CreatePipeline(
            sink,
            options: Options(drainTimeout: TimeSpan.FromMilliseconds(20)));
        pipeline.TryEmit(FlushSpec(), LoggingFixtures.Context());
        Task flush = pipeline.FlushAsync();
        await sink.FlushEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Act
        await pipeline.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

        await sink.FlushCancelled.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Exception failure = await Record.ExceptionAsync(() => flush);
        var sinkFailures = pipeline.Stats().SinkFailures;

        // Assert
        Assert.IsType<LogFlushException>(failure);
        Assert.Equal(1, sinkFailures);
    }

    [Fact]
    public async Task ShutdownCancelsAFinalFlushThatHonorsTheAbortToken()
    {
        // Arrange
        var sink = new CancellationAwareFlushSink();
        var drainClock = new ManualDrainTimeProvider();
        LogPipeline pipeline = CreatePipeline(
            sink,
            options: Options(drainTimeout: TimeSpan.FromMilliseconds(20)) with
            {
                DrainTimeProvider = drainClock,
            });
        Task disposing = pipeline.DisposeAsync().AsTask();
        await sink.FlushEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Act
        drainClock.FireAll();
        await disposing.WaitAsync(TimeSpan.FromSeconds(10));

        await sink.FlushCancelled.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var sinkFailures = pipeline.Stats().SinkFailures;

        // Assert
        Assert.Equal(1, sinkFailures);
    }

    [Fact]
    public async Task ShutdownCountsAnInFlightBatchOnceAsUnknownAtTheCutoff()
    {
        // Arrange
        var appendGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sink = new TestLogSink
        {
            AppendGate = appendGate,
            IgnoreCancellation = true,
            FailAppends = 10,
        };
        LogPipeline pipeline = CreatePipeline(
            sink,
            options: Options(
                attempts: 100,
                retryDelay: TimeSpan.FromMilliseconds(5),
                retryBudget: TimeSpan.FromMilliseconds(20),
                drainTimeout: TimeSpan.FromMilliseconds(20)));
        pipeline.TryEmit(FlushSpec(), LoggingFixtures.Context());
        await sink.AppendEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Act
        await pipeline.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

        LogPipelineStats stats = pipeline.Stats();
        appendGate.TrySetResult();

        // Assert
        Assert.Equal(1, stats.SinkFailures);
        Assert.Equal(0, stats.Drops.Dropped(LogDropReason.SinkFailure));
        Assert.Equal(0, stats.Drops.Dropped(LogDropReason.ShutdownAbandoned));
        Assert.Equal(1, stats.Drops.Dropped(LogDropReason.ShutdownInFlight));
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
        LogPipeline pipeline = CreatePipeline(
            sink,
            options: Options(drainTimeout: TimeSpan.FromMilliseconds(20)));
        pipeline.TryEmit(FlushSpec(), LoggingFixtures.Context());
        await sink.AppendEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Act
        ValueTask firstDispose = pipeline.DisposeAsync();
        Task firstDisposeTask = firstDispose.AsTask();
        ValueTask secondDispose = DisposeAgainAsync(pipeline);
        Task secondDisposeTask = secondDispose.AsTask();
        await Task.WhenAll(firstDisposeTask, secondDisposeTask).WaitAsync(TimeSpan.FromSeconds(10));

        LogPipelineStats stats = pipeline.Stats();
        appendGate.TrySetResult();
        await WaitUntilAsync(() => sink.Snapshot().Count == 1);

        // Assert
        Assert.Equal(0, stats.Drops.Dropped(LogDropReason.ShutdownAbandoned));
        Assert.Equal(1, stats.Drops.Dropped(LogDropReason.ShutdownInFlight));
    }

    [Fact]
    public async Task DisposeCountsFinalFlushFailure()
    {
        // Arrange
        var sink = new TestLogSink();
        LogPipeline pipeline = CreatePipeline(sink);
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
        LogPipeline pipeline = CreatePipeline(new TestLogSink());
        await pipeline.DisposeAsync();

        // Act
        await pipeline.FlushAsync().WaitAsync(TimeSpan.FromSeconds(10));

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
        LogPipeline pipeline = CreatePipeline(
            sink,
            options: Options(drainTimeout: TimeSpan.FromMilliseconds(20)));
        pipeline.TryEmit(FlushSpec(), LoggingFixtures.Context());
        await sink.AppendEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Act
        await pipeline.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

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
        var drainClock = new ManualDrainTimeProvider();
        LogPipeline pipeline = CreatePipeline(
            sink,
            options: Options(drainTimeout: TimeSpan.FromMilliseconds(20)) with
            {
                DrainTimeProvider = drainClock,
            });
        // The drain deadline is manual, so it cannot fire before the pump reaches the stalled flush.
        Task disposing = pipeline.DisposeAsync().AsTask();
        await sink.FlushEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Act
        drainClock.FireAll();
        await disposing.WaitAsync(TimeSpan.FromSeconds(10));

        var flushCalls = sink.FlushCalls;
        var sinkFailures = pipeline.Stats().SinkFailures;
        sink.FlushGate.TrySetResult();

        // Assert
        Assert.Equal(1, flushCalls);
        Assert.Equal(1, sinkFailures);
    }

    // Test kind: collaboration. Pins the ordering contract behind the stalled
    // flush test: when the drain deadline fires while the pump is still held
    // before the final flush, the sink-call gate closes first, so the sink never
    // sees a flush call and the cutoff is counted exactly once.
    [Fact]
    public async Task DisposeCutoffBeforeThePumpReachesTheFinalFlushNeverCallsTheSink()
    {
        // Arrange
        var appendGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sink = new TestLogSink
        {
            AppendGate = appendGate,
            IgnoreCancellation = true,
        };
        var drainClock = new ManualDrainTimeProvider();
        LogPipeline pipeline = CreatePipeline(
            sink,
            options: Options(drainTimeout: TimeSpan.FromMilliseconds(20)) with
            {
                DrainTimeProvider = drainClock,
            });
        pipeline.TryEmit(FlushSpec(), LoggingFixtures.Context());
        await sink.AppendEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Task disposing = pipeline.DisposeAsync().AsTask();

        // Act
        drainClock.FireAll();
        await disposing.WaitAsync(TimeSpan.FromSeconds(10));

        var flushCalls = sink.FlushCalls;
        var sinkFailures = pipeline.Stats().SinkFailures;
        appendGate.TrySetResult();

        // Assert
        Assert.Equal(0, flushCalls);
        Assert.Equal(1, sinkFailures);
    }

    // Test kind: collaboration. The drain deadline is manual, so it can only
    // fire after the pump is already blocked inside the synchronous flush.
    [Fact]
    public async Task DisposeDoesNotWaitForASinkThatBlocksSynchronouslyInFlush()
    {
        // Arrange
        var sink = new SynchronousBlockingSink();
        var drainClock = new ManualDrainTimeProvider();
        LogPipeline pipeline = CreatePipeline(
            sink,
            options: Options(drainTimeout: TimeSpan.FromMilliseconds(20)) with
            {
                DrainTimeProvider = drainClock,
            });

        // Releases the sink if dispose blocks the calling thread, so a
        // regression fails the assertions instead of hanging the test run.
        using var hangGuard = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using CancellationTokenRegistration release = hangGuard.Token.Register(sink.Gate.Set);
        try
        {
            Task dispose = pipeline.DisposeAsync().AsTask();
            var enteredFlush = sink.Entered.Wait(TimeSpan.FromSeconds(30));

            // Act
            drainClock.FireAll();
            await dispose.WaitAsync(TimeSpan.FromSeconds(30));

            var releasedBeforeDisposeCompleted = sink.Gate.IsSet;
            var flushes = sink.Flushes;
            var sinkFailures = pipeline.Stats().SinkFailures;

            // Assert
            Assert.True(enteredFlush);
            Assert.False(releasedBeforeDisposeCompleted);
            Assert.Equal(1, flushes);
            Assert.Equal(1, sinkFailures);
        }
        finally
        {
            sink.Gate.Set();
        }
    }

    [Fact]
    public async Task DisposeIsIdempotent()
    {
        // Arrange
        LogPipeline pipeline = CreatePipeline(new TestLogSink());

        // Act
        await pipeline.DisposeAsync();
        await DisposeAgainAsync(pipeline);

        // Assert
        Assert.Equal(0, pipeline.Stats().Queue.Count);
    }

    private static ValueTask DisposeAgainAsync(LogPipeline pipeline) => pipeline.DisposeAsync();

    [Fact]
    public async Task CompositionWiresDefaults()
    {
        // Arrange
        var sink = new TestLogSink();
        await using LogPipeline pipeline = LoggingComposition.CreatePipeline(
            Options(),
            sink,
            TestClocks.Fixed(LoggingFixtures.Timestamp));
        pipeline.TryEmit(FlushSpec(), LoggingFixtures.Context());

        // Act
        await pipeline.FlushAsync();

        // Assert
        Assert.Single(sink.Snapshot());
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
        await using LogPipeline pipeline = LoggingComposition.CreatePipeline(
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
    }

    [Fact]
    public void CompositionRejectsNullOptions()
    {
        // Arrange
        var sink = new TestLogSink();
        TestClock clock = TestClocks.Fixed(LoggingFixtures.Timestamp);

        // Act / Assert
        Assert.Throws<ArgumentNullException>(
            () => LoggingComposition.CreatePipeline(null!, sink, clock));
    }

    [Fact]
    public void CompositionRejectsNullSink()
    {
        // Arrange
        TestClock clock = TestClocks.Fixed(LoggingFixtures.Timestamp);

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
        BoundedLogBuffer queue = LoggingComposition.CreateCollectorQueue();

        // Assert
        Assert.Equal(0, queue.Snapshot().Count);
        Assert.False(queue.IsSaturated);
    }

    [Fact]
    public async Task NullSinkCompletesAppend()
    {
        // Arrange
        var sink = new NullLogSink();
        LogRecord record = LoggingFixtures.Record();

        // Act
        ValueTask append = sink.AppendBatchAsync(new[] { record }, CancellationToken.None);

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
        ValueTask flush = sink.FlushAsync(CancellationToken.None);

        // Assert
        await flush;
        Assert.True(flush.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task SinkBoundaryCarriesOnlyATrustedVersionQualifier()
    {
        // Arrange
        var sink = new TestLogSink();
        await using LogPipeline pipeline = CreatePipeline(
            sink,
            options: Options() with { Build = "1.2.3-rc.1" });
        pipeline.TryEmit(FlushSpec(), LoggingFixtures.Context());

        // Act
        await pipeline.FlushAsync().WaitAsync(TimeSpan.FromSeconds(10));

        // Assert
        var wire = string.Join(
            "\n",
            sink.Snapshot().Select(LogRecordJson.SerializeToString));
        Assert.Contains("\"build\":\"1.2.3-rc.1\"", wire, StringComparison.Ordinal);
        Assert.DoesNotContain("sk-", wire, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SystemTimeSourceReportsMonotonicTimeAndDelays()
    {
        // Arrange
        var source = new SystemLogTimeSource();
        var start = source.GetTimestamp();

        // Act
        await source.DelayAsync(TimeSpan.Zero, CancellationToken.None);

        // Assert
        Assert.True(source.GetElapsedTime(start) >= TimeSpan.Zero);
    }

    [Fact]
    public async Task PumpFaultPropagatesFromDispose()
    {
        // Arrange
        LogPipeline pipeline = CreatePipeline(
            new TestLogSink(),
            queue: new StubLogQueue { SnapshotException = new IOException("snapshot failed") });

        try
        {
            // Act
            IOException exception = await Assert.ThrowsAsync<IOException>(
                () => pipeline.DisposeAsync().AsTask());

            // Assert
            Assert.Equal("snapshot failed", exception.Message);
        }
        finally
        {
            await pipeline.DisposeAsync();
        }
    }

    [Fact]
    public async Task PumpFaultAfterTheDrainDeadlineIsPreservedForTheNextFlush()
    {
        // Arrange
        var snapshotEntered = new ManualResetEventSlim();
        var snapshotGate = new ManualResetEventSlim();
        var queue = new StubLogQueue
        {
            NormalAdmitted = 1,
            SnapshotException = new IOException("snapshot failed"),
            ThrowSnapshotOnce = true,
            SnapshotEntered = snapshotEntered,
            SnapshotGate = snapshotGate,
        };
        LogPipeline pipeline = CreatePipeline(
            new TestLogSink(),
            options: Options(drainTimeout: TimeSpan.FromMilliseconds(20)),
            queue: queue);
        snapshotEntered.Wait(TimeSpan.FromSeconds(10));

        // Act
        await pipeline.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

        snapshotGate.Set();
        Exception? exception = await WaitForFlushFailureAsync(pipeline, TimeSpan.FromSeconds(10));

        // Assert
        LogFlushException failure = Assert.IsType<LogFlushException>(exception);
        Assert.Equal("the logging pipeline shut down before the flush boundary was reached", failure.Message);
        Assert.IsType<IOException>(failure.InnerException);
    }

    [Fact]
    public async Task FinalFlushCompletesAPendingFlushWaiter()
    {
        // Arrange
        var queue = new StubLogQueue { NormalAdmitted = 1 };
        var sink = new TestLogSink();
        LogPipeline pipeline = CreatePipeline(sink, queue: queue);
        Task flush = pipeline.FlushAsync();

        // Act
        await Task.WhenAll(pipeline.DisposeAsync().AsTask(), flush).WaitAsync(TimeSpan.FromSeconds(10));

        // Assert
        Assert.True(flush.IsCompletedSuccessfully);
        Assert.Equal(1, sink.FlushCalls);
    }

    [Fact]
    public async Task FinalFlushFailureFaultsAPendingFlushWaiter()
    {
        // Arrange
        var queue = new StubLogQueue { NormalAdmitted = 1 };
        var sink = new TestLogSink { FailFlushes = 1 };
        LogPipeline pipeline = CreatePipeline(sink, queue: queue);
        Task flush = pipeline.FlushAsync();
        Task disposing = pipeline.DisposeAsync().AsTask();

        // Act
        LogFlushException exception = await Assert.ThrowsAsync<LogFlushException>(
            () => Task.WhenAll(disposing, flush));

        // Assert
        Assert.IsType<IOException>(exception.InnerException);
        Assert.Equal(1, sink.FlushCalls);
    }

    [Fact]
    public async Task LostSettlementDoesNotCountDropsForAnInFlightBatch()
    {
        // Arrange
        LogRecord record = LoggingFixtures.Record();
        var queue = new StubLogQueue
        {
            Count = 1,
            ClearCountOnDequeue = true,
            SettlementAccepted = false,
            Batch = new LogBatch(new[] { record }, 100, 1, 0),
        };
        var sink = new TestLogSink { FailAppends = 1 };
        await using LogPipeline pipeline = CreatePipeline(
            sink,
            options: Options(attempts: 1),
            queue: queue);

        // Act
        await WaitUntilAsync(() => queue.Settled.Count == 1);

        // Assert
        Assert.Equal(0, pipeline.Stats().Dropped);
        Assert.Equal(1, pipeline.Stats().SinkFailures);
    }

    [Fact]
    public async Task RetryDelayIsClampedToTheRemainingBudget()
    {
        // Arrange
        var time = new ManualLogTimeSource();
        var sink = new TestLogSink { FailAppends = 10 };
        await using LogPipeline pipeline = CreatePipeline(
            sink,
            options: Options(
                attempts: 3,
                retryDelay: TimeSpan.FromMilliseconds(30),
                retryBudget: TimeSpan.FromMilliseconds(50)),
            timeSource: time);
        pipeline.TryEmit(FlushSpec(), LoggingFixtures.Context());

        // Act
        await pipeline.FlushAsync().WaitAsync(TimeSpan.FromSeconds(10));

        // Assert
        Assert.Equal(
            [TimeSpan.FromMilliseconds(30), TimeSpan.FromMilliseconds(20)],
            time.Delays);
        Assert.Equal(2, sink.AppendCalls);
        Assert.Equal(1, pipeline.Stats().Drops.Dropped(LogDropReason.SinkTimeout));
    }

    // Test kind: collaboration. With a time source whose elapsed time stays
    // below the retry budget, exhausting the attempt cap must classify the
    // drop as a sink failure and never as a budget timeout, whatever the host
    // load. The budget-exceeded variant above keeps the other classification.
    [Fact]
    public async Task ExhaustedAttemptsBelowTheBudgetDropAsSinkFailure()
    {
        // Arrange
        var time = new ManualLogTimeSource();
        var sink = new TestLogSink { FailAppends = 10 };
        await using LogPipeline pipeline = CreatePipeline(
            sink,
            options: Options(
                attempts: 2,
                retryDelay: TimeSpan.FromMilliseconds(1),
                retryBudget: TimeSpan.FromSeconds(1)),
            timeSource: time);
        pipeline.TryEmit(FlushSpec(), LoggingFixtures.Context());

        // Act
        await pipeline.FlushAsync().WaitAsync(TimeSpan.FromSeconds(10));
        LogPipelineStats stats = pipeline.Stats();

        // Assert
        Assert.Equal(2, sink.AppendCalls);
        Assert.Equal(1, stats.Drops.Dropped(LogDropReason.SinkFailure));
        Assert.Equal(0, stats.Drops.Dropped(LogDropReason.SinkTimeout));
    }

    [Fact]
    public async Task ShutdownDuringRetryDelayStopsWithoutAnotherAppend()
    {
        // Arrange
        var time = new StalledLogTimeSource();
        var sink = new TestLogSink { FailAppends = 10 };
        LogPipeline pipeline = CreatePipeline(
            sink,
            options: Options(
                attempts: 10,
                retryDelay: TimeSpan.FromMilliseconds(10),
                drainTimeout: TimeSpan.FromMilliseconds(20)),
            timeSource: time);
        pipeline.TryEmit(FlushSpec(), LoggingFixtures.Context());
        await time.DelayEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Act
        await Task.WhenAll(pipeline.DisposeAsync().AsTask(), time.DelayCancelled.Task)
            .WaitAsync(TimeSpan.FromSeconds(10));

        // Assert
        Assert.Equal(1, sink.AppendCalls);
        Assert.Equal(0, pipeline.Stats().Drops.Dropped(LogDropReason.SinkTimeout));
        Assert.Equal(1, pipeline.Stats().Drops.Dropped(LogDropReason.ShutdownInFlight));
    }

    [Fact]
    public async Task RetryDelayDeadlineClassifiesTheBatchAsATimeout()
    {
        // Arrange
        var time = new StalledLogTimeSource();
        var sink = new TestLogSink { FailAppends = 1 };
        await using LogPipeline pipeline = CreatePipeline(
            sink,
            options: Options(
                attempts: 10,
                retryDelay: TimeSpan.FromMilliseconds(10),
                retryBudget: TimeSpan.FromMilliseconds(30)),
            timeSource: time);
        pipeline.TryEmit(FlushSpec(), LoggingFixtures.Context());

        // Act
        await pipeline.FlushAsync().WaitAsync(TimeSpan.FromSeconds(10));

        // Assert
        Assert.Equal(1, sink.AppendCalls);
        Assert.Equal(1, pipeline.Stats().Drops.Dropped(LogDropReason.SinkTimeout));
        Assert.Equal(0, pipeline.Stats().Drops.Dropped(LogDropReason.SinkFailure));
    }

    [Fact]
    public async Task FlushAfterShutdownAbandonmentDoesNotResumeThePipeline()
    {
        // Arrange
        var flushGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sink = new TestLogSink { FlushGate = flushGate };
        LogPipeline pipeline = CreatePipeline(
            sink,
            options: Options(drainTimeout: TimeSpan.FromMilliseconds(20)));
        pipeline.TryEmit(FlushSpec(), LoggingFixtures.Context());
        await WaitUntilAsync(() => sink.Snapshot().Count == 1);
        Task flush = pipeline.FlushAsync();
        await sink.FlushEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await pipeline.DisposeAsync();
        flushGate.TrySetResult();
        await sink.FlushExited.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Yield();

        // Act
        Exception exception = await Record.ExceptionAsync(() => flush);
        var flushCalls = sink.FlushCalls;

        // Assert
        LogFlushException failure = Assert.IsType<LogFlushException>(exception);
        Assert.Contains("shut down", failure.Message, StringComparison.Ordinal);
        Assert.Equal(1, flushCalls);
    }

    [Fact]
    public async Task FlushAfterAFailedFinalFlushReportsThePreservedFailure()
    {
        // Arrange
        var sink = new TestLogSink { FailFlushes = 1 };
        LogPipeline pipeline = CreatePipeline(sink);
        LogAdmission admission = pipeline.TryEmit(FlushSpec(), LoggingFixtures.Context());
        await pipeline.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        LogPipelineStats stats = pipeline.Stats();

        // Act
        Task flush = pipeline.FlushAsync();

        Exception exception = await Record.ExceptionAsync(() => flush);

        // Assert
        LogFlushException failure = Assert.IsType<LogFlushException>(exception);
        Assert.IsType<IOException>(failure.InnerException);
        Assert.Equal(1, stats.SinkFailures);
        Assert.Equal(LogAdmission.Accepted, admission);
        Assert.Equal(1, stats.Accepted);
    }

    [Fact]
    public async Task FlushAfterADrainedShutdownSucceedsForDeliveredRecords()
    {
        // Arrange
        var sink = new TestLogSink();
        LogPipeline pipeline = CreatePipeline(sink);
        pipeline.TryEmit(FlushSpec(), LoggingFixtures.Context());
        await pipeline.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

        // Act
        await pipeline.FlushAsync().WaitAsync(TimeSpan.FromSeconds(10));

        // Assert
        Assert.Single(sink.Snapshot());
    }

    [Fact]
    public async Task AFlushBeyondTheBoundedGenerationsFailsFast()
    {
        // Arrange
        var appendGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sink = new TestLogSink { AppendGate = appendGate };
        await using LogPipeline pipeline = CreatePipeline(
            sink,
            options: Options(drainTimeout: TimeSpan.FromSeconds(2)));
        OperationContext context = LoggingFixtures.Context();
        var flushes = new List<Task>();
        pipeline.TryEmit(FlushSpec(count: 1), context);
        await sink.AppendEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        flushes.Add(pipeline.FlushAsync());
        for (var count = 2; count <= 4; count++)
        {
            pipeline.TryEmit(FlushSpec(count: count), context);
            flushes.Add(pipeline.FlushAsync());
        }

        pipeline.TryEmit(FlushSpec(count: 5), context);

        // Act
        Task fifth = pipeline.FlushAsync();

        Exception exception = await Record.ExceptionAsync(() => fifth);
        var pending = pipeline.PendingFlushWaiters;
        appendGate.TrySetResult();
        await Task.WhenAll(flushes).WaitAsync(TimeSpan.FromSeconds(10));
        await WaitUntilAsync(() => sink.Snapshot().Count == 5);
        var delivered = sink.Snapshot().Count;

        // Assert
        LogFlushException failure = Assert.IsType<LogFlushException>(exception);
        Assert.Contains("too many pending flush requests", failure.Message, StringComparison.Ordinal);
        Assert.Equal(4, pending);
        Assert.Equal(5, delivered);
    }

    [Fact]
    public async Task SinkRetryElapsedBudgetIncludesTheAppendCall()
    {
        // Arrange
        var timeSource = new ManualLogTimeSource();
        var sink = new TestLogSink { FailAppends = 10 };
        sink.OnAppend = () => timeSource.Advance(TimeSpan.FromMilliseconds(90));
        await using LogPipeline pipeline = CreatePipeline(
            sink,
            options: Options(
                attempts: 1_000,
                retryDelay: TimeSpan.FromMilliseconds(10),
                retryBudget: TimeSpan.FromMilliseconds(80)),
            timeSource: timeSource);
        pipeline.TryEmit(FlushSpec(), LoggingFixtures.Context());

        // Act
        await pipeline.FlushAsync().WaitAsync(TimeSpan.FromSeconds(10));

        // Assert
        Assert.Equal(1, sink.AppendCalls);
        Assert.Equal(1, pipeline.Stats().SinkFailures);
        Assert.Equal(1, pipeline.Stats().Drops.Dropped(LogDropReason.SinkTimeout));
        Assert.Equal(0, pipeline.Stats().Drops.Dropped(LogDropReason.SinkFailure));
    }

    [Fact]
    public async Task DeadlineTokenCancelsACooperativeAppendAsATimeout()
    {
        // Arrange
        var sink = new CancellationAwareAppendSink();
        await using LogPipeline pipeline = CreatePipeline(
            sink,
            options: Options(
                attempts: 10,
                retryDelay: TimeSpan.FromMilliseconds(10),
                retryBudget: TimeSpan.FromMilliseconds(50)));
        pipeline.TryEmit(FlushSpec(), LoggingFixtures.Context());

        // Act
        await pipeline.FlushAsync().WaitAsync(TimeSpan.FromSeconds(10));

        // Assert
        Assert.Equal(1, sink.AppendCalls);
        Assert.True(sink.AppendCancelled.Task.IsCompletedSuccessfully);
        Assert.Equal(1, pipeline.Stats().Drops.Dropped(LogDropReason.SinkTimeout));
        Assert.Equal(0, pipeline.Stats().Drops.Dropped(LogDropReason.SinkFailure));
    }

    [Fact]
    public async Task FlushBoundaryDrainDoesNotStarveBehindNewReservedTraffic()
    {
        // Arrange
        var appendGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var flushGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sink = new TestLogSink { AppendGate = appendGate, FlushGate = flushGate };
        var queue = new BoundedLogBuffer(
            new LogQueueLimits(32, 1_000_000, 16, 100_000),
            new SerializedLogQueueGate());
        await using LogPipeline pipeline = CreatePipeline(
            sink,
            options: Options(drainTimeout: TimeSpan.FromSeconds(2)) with { BatchMaxRecords = 2 },
            queue: queue);
        OperationContext context = LoggingFixtures.Context();
        pipeline.TryEmit(FlushSpec(LogLevel.Warn, count: 1), context);
        await sink.AppendEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        pipeline.TryEmit(FlushSpec(LogLevel.Info, count: 2), context);
        Task flush = pipeline.FlushAsync();
        for (var count = 3; count <= 10; count++)
        {
            pipeline.TryEmit(FlushSpec(LogLevel.Fatal, count: count), context);
        }

        appendGate.TrySetResult();
        await sink.FlushEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Act
        IReadOnlyList<LogRecord> duringFlush = sink.Snapshot();
        var appendCallsDuringFlush = sink.AppendCalls;

        flushGate.TrySetResult();
        await flush.WaitAsync(TimeSpan.FromSeconds(10));

        // Assert
        Assert.Equal(
            [1, 2],
            duringFlush.Select(record => record.Attributes.Values["count"].IntegerValue));
        Assert.Equal(2, appendCallsDuringFlush);
    }

    [Fact]
    public async Task SinkCallsStopAtTheShutdownCutoff()
    {
        // Arrange
        var appendGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sink = new TestLogSink { AppendGate = appendGate, IgnoreCancellation = true };
        LogPipeline pipeline = CreatePipeline(
            sink,
            options: Options(drainTimeout: TimeSpan.FromMilliseconds(20)));
        pipeline.TryEmit(FlushSpec(), LoggingFixtures.Context());
        await sink.AppendEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await pipeline.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        var appendsAtCutoff = sink.AppendCalls;
        var flushesAtCutoff = sink.FlushCalls;

        // Act
        appendGate.TrySetResult();

        await WaitUntilAsync(() => sink.Snapshot().Count == 1);
        var appendsAfterCutoff = sink.AppendCalls;
        var flushesAfterCutoff = sink.FlushCalls;
        var shutdownInFlight = pipeline.Stats().Drops.Dropped(LogDropReason.ShutdownInFlight);

        // Assert
        Assert.Equal(appendsAtCutoff, appendsAfterCutoff);
        Assert.Equal(flushesAtCutoff, flushesAfterCutoff);
        Assert.Equal(1, shutdownInFlight);
    }

    [Fact]
    public async Task LateAppendAfterShutdownNeverSurfacesAnObjectDisposedFailure()
    {
        // Arrange
        var appendGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sink = new TestLogSink
        {
            AppendGate = appendGate,
            IgnoreCancellation = true,
            FailAppends = 1,
        };
        LogPipeline pipeline = CreatePipeline(
            sink,
            options: Options(drainTimeout: TimeSpan.FromMilliseconds(20)));
        pipeline.TryEmit(FlushSpec(), LoggingFixtures.Context());
        await sink.AppendEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await pipeline.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        appendGate.TrySetResult();
        await Task.Yield();

        // Act
        Task flush = pipeline.FlushAsync();

        Exception exception = await Record.ExceptionAsync(() => flush);
        var sinkFailures = pipeline.Stats().SinkFailures;

        // Assert
        LogFlushException failure = Assert.IsType<LogFlushException>(exception);
        Assert.Contains("shut down", failure.Message, StringComparison.Ordinal);
        Assert.Null(failure.InnerException);
        Assert.Equal(1, sinkFailures);
    }

    internal static async Task FlushIgnoringFailureAsync(LogPipeline pipeline)
    {
        try
        {
            await pipeline.FlushAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch (LogFlushException)
        {
            // The shutdown flush failure is expected and ignored.
        }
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
        ILogBuffer? queue = null,
        LogCatalog? catalog = null,
        ILogRedactor? redactor = null,
        ILogTimeSource? timeSource = null)
    {
        return new LogPipeline(
            sink,
            queue ?? ProducerQueue(),
            catalog ?? LogCatalog.CreateCore(),
            redactor ?? new FleetRedactor(),
            TestClocks.Fixed(LoggingFixtures.Timestamp),
            timeSource ?? new ManualLogTimeSource(),
            options ?? Options());
    }

    internal static async Task WaitUntilAsync(Func<bool> condition)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(5);
        }

        Assert.True(condition(), "condition did not become true before the deadline");
    }

    private static async Task<Exception?> WaitForFlushFailureAsync(LogPipeline pipeline, TimeSpan timeout)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        Exception? latest = null;
        while (DateTime.UtcNow < deadline)
        {
            latest = await Record.ExceptionAsync(() => pipeline.FlushAsync());
            if (latest?.InnerException is IOException)
            {
                return latest;
            }

            await Task.Delay(10);
        }

        return latest;
    }

    private static BoundedLogBuffer ProducerQueue() =>
        new(LogQueueLimits.Producer, new SerializedLogQueueGate());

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
