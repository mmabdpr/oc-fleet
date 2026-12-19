using System.Reflection;
using System.Text.Json;
using OcFleet.Core;
using OcFleet.Core.Logging;
using OcFleet.Diagnostics;

namespace OcFleet.Tests;

/// <summary>Test kind: shared fixtures for state-based unit and contract tests.</summary>
internal static class LoggingFixtures
{
    public static readonly DateTimeOffset Timestamp =
        new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero).AddTicks(1_234_560);

    public static OperationContext Context(
        string? workspaceRef = "0123456789abcdef0123456789abcdef",
        string? taskRef = "fedcba9876543210fedcba9876543210",
        string? sessionRef = "00112233445566778899aabbccddeeff")
    {
        return new OperationContext(
            "0123456789abcdef0123456789abcdef",
            "0123456789abcdef",
            parentSpanId: null,
            workspaceRef,
            taskRef,
            sessionRef);
    }

    public static LogFields Fields(params (string Key, LogValue Value)[] values) =>
        LogFields.From(values);

    public static LogRecord Record(LogFields? attributes = null)
    {
        return new LogRecord
        {
            Timestamp = Timestamp,
            ReceiptTimestamp = Timestamp.AddMilliseconds(1),
            Sequence = 42,
            Instance = "9f2c1d7a4b6e8c01",
            Process = LogProcess.Engine,
            Build = "0.8.23",
            Level = LogLevel.Info,
            Subsystem = LogSubsystem.Board,
            Event = "board.claim.ok",
            Outcome = LogOutcome.Ok,
            DurationMicroseconds = 123,
            Attempt = 2,
            ErrorCode = "engine_unavailable",
            CorrelationId = "0123456789abcdef0123456789abcdef",
            SpanId = "0123456789abcdef",
            ParentSpanId = "fedcba9876543210",
            WorkspaceRef = "0123456789abcdef0123456789abcdef",
            TaskRef = "fedcba9876543210fedcba9876543210",
            SessionRef = "00112233445566778899aabbccddeeff",
            Attributes = attributes ?? LogFields.From(
                ("attempt", LogValue.FromInteger(2)),
                ("enabled", LogValue.FromBoolean(true)),
                ("name", LogValue.FromText("claim")),
                ("tags", LogValue.FromArray(
                    LogValue.FromText("a"),
                    LogValue.FromArray(LogValue.FromInteger(3))))),
        };
    }
}

/// <summary>State-based unit and contract tests for the Core logging schema.</summary>
public sealed class LoggingCoreTests
{
    [Fact]
    public void LogValueFactoriesRoundTripTypedValues()
    {
        // Arrange
        var values = new[]
        {
            LogValue.FromInteger(7),
            LogValue.FromBoolean(true),
            LogValue.FromText("hello"),
            LogValue.FromArray(LogValue.FromInteger(1), LogValue.FromText("two")),
        };
        var options = new JsonSerializerOptions { Converters = { new LogValueJsonConverter() } };

        // Act
        var json = values.Select(value => JsonSerializer.Serialize(value, options)).ToArray();

        // Assert
        Assert.Equal("[7,true,\"hello\",[1,\"two\"]]", $"[{string.Join(',', json)}]");
        Assert.All(values, value => Assert.NotNull(value));
        Assert.Equal(LogValueKind.Number, values[0].Kind);
        Assert.Equal(LogValueKind.Boolean, values[1].Kind);
        Assert.Equal(LogValueKind.Text, values[2].Kind);
        Assert.Equal(LogValueKind.Array, values[3].Kind);
    }

    [Fact]
    public void LogValueTextIsLimitedToFourHundredCharacters()
    {
        // Arrange
        var maximum = new string('a', 400);

        // Act
        var value = LogValue.FromText(maximum);

        // Assert
        Assert.Equal(maximum, value.Text);
        Assert.Throws<ArgumentOutOfRangeException>(() => LogValue.FromText(new string('a', 401)));
        Assert.Throws<ArgumentNullException>(() => LogValue.FromText(null!));
    }

    [Fact]
    public void LogValueArrayIsLimitedToTwentyItemsAndCopiesTheInput()
    {
        // Arrange
        var source = new[] { LogValue.FromInteger(1), LogValue.FromInteger(2) };

        // Act
        var value = LogValue.FromArray(source);
        source[0] = LogValue.FromInteger(9);

        // Assert
        Assert.Equal(1, value.Items![0].IntegerValue);
        Assert.Throws<ArgumentOutOfRangeException>(
            () => LogValue.FromArray([.. Enumerable.Repeat(LogValue.FromInteger(1), 21)]));
        Assert.Throws<ArgumentNullException>(
            () => LogValue.FromArray(null!));
        Assert.Throws<ArgumentException>(
            () => LogValue.FromArray([LogValue.FromInteger(1), null!]));
    }

    [Fact]
    public void LogFieldsRejectsInvalidNamesNullValuesDepthAndDuplicates()
    {
        // Arrange
        var scalar = LogValue.FromInteger(1);
        var depth3 = LogValue.FromArray(LogValue.FromArray(LogValue.FromInteger(1)));
        var depth4 = LogValue.FromArray(depth3);

        // Act
        var valid = LoggingFixtures.Fields(
            ("count", scalar),
            ("deep", depth3),
            ("pair", LogValue.FromArray(LogValue.FromInteger(1), LogValue.FromInteger(2))));

        // Assert
        Assert.Equal(["count", "deep", "pair"], valid.Values.Keys);
        Assert.Throws<ArgumentException>(
            () => new LogFields([new KeyValuePair<string, LogValue>("Bad", scalar)]));
        Assert.Throws<ArgumentException>(
            () => new LogFields([new KeyValuePair<string, LogValue>("count", null!)]));
        Assert.Throws<ArgumentException>(
            () => new LogFields([new KeyValuePair<string, LogValue>("deep", depth4)]));
        Assert.Throws<ArgumentException>(
            () => new LogFields(
            [
                new KeyValuePair<string, LogValue>("count", scalar),
                new KeyValuePair<string, LogValue>("count", scalar),
            ]));
        Assert.Throws<ArgumentNullException>(() => new LogFields((IEnumerable<KeyValuePair<string, LogValue>>)null!));
    }

    [Fact]
    public void LogFieldsSupportsEmptyAndSortedMaps()
    {
        // Arrange
        var fields = LoggingFixtures.Fields(("z", LogValue.FromInteger(1)), ("a", LogValue.FromInteger(2)));

        // Act
        var keys = fields.Values.Keys.ToArray();

        // Assert
        Assert.Equal(["a", "z"], keys);
        Assert.Empty(LogFields.Empty.Values);
        Assert.Throws<ArgumentNullException>(() => LogFields.From(null!));
    }

    [Fact]
    public void LogValueJsonRejectsUnsupportedTokensAndOversizedArrays()
    {
        // Arrange
        var options = new JsonSerializerOptions { Converters = { new LogValueJsonConverter() } };
        var oversized = $"[{string.Join(',', Enumerable.Repeat("1", 21))}]";

        // Act
        var exception = Assert.Throws<JsonException>(
            () => JsonSerializer.Deserialize<LogValue>("{}", options));

        // Assert
        Assert.Contains("unsupported", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(JsonSerializer.Deserialize<LogValue>("false", options)!.BooleanValue);
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<LogValue>(oversized, options));
    }

    [Fact]
    public void LogValueJsonRejectsUnknownRuntimeKind()
    {
        // Arrange
        var constructor = typeof(LogValue).GetConstructor(
            BindingFlags.Instance | BindingFlags.NonPublic,
            binder: null,
            [typeof(LogValueKind), typeof(long), typeof(bool), typeof(string), typeof(IReadOnlyList<LogValue>)],
            modifiers: null)!;
        var invalid = (LogValue)constructor.Invoke([(LogValueKind)99, 0L, false, null, null]);
        var options = new JsonSerializerOptions { Converters = { new LogValueJsonConverter() } };

        // Act
        var exception = Assert.Throws<JsonException>(
            () => JsonSerializer.Serialize(invalid, options));

        // Assert
        Assert.Contains("unsupported", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void LogFieldsJsonRequiresAnObjectAndValidNames()
    {
        // Arrange
        var options = new JsonSerializerOptions
        {
            Converters = { new LogFieldsJsonConverter(), new LogValueJsonConverter() },
        };

        // Act
        var parsed = JsonSerializer.Deserialize<LogFields>("{\"count\":3}", options)!;

        // Assert
        Assert.Equal(3, parsed.Values["count"].IntegerValue);
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<LogFields>("[]", options));
        Assert.Throws<ArgumentException>(
            () => JsonSerializer.Deserialize<LogFields>("{\"Bad\":3}", options));
        Assert.Throws<ArgumentException>(
            () => JsonSerializer.Deserialize<LogFields>("{\"count\":3,\"count\":4}", options));
        Assert.Equal("{}", JsonSerializer.Serialize(LogFields.Empty, options));
    }

    [Fact]
    public void OperationContextValidatesTraceSpanAndPseudonyms()
    {
        // Arrange
        const string trace = "0123456789abcdef0123456789abcdef";
        const string span = "0123456789abcdef";
        const string zeros = "00000000000000000000000000000000";

        // Act
        var context = new OperationContext(
            trace,
            span,
            "fedcba9876543210",
            trace,
            trace,
            trace);

        // Assert
        Assert.Equal(trace, context.CorrelationId);
        Assert.Equal(span, context.SpanId);
        Assert.Equal("fedcba9876543210", context.ParentSpanId);
        Assert.Equal(trace, context.WorkspaceRef);
        Assert.Equal(trace, context.TaskRef);
        Assert.Equal(trace, context.SessionRef);
        Assert.Null(new OperationContext(trace, span).ParentSpanId);
        Assert.Null(new OperationContext(trace, span).WorkspaceRef);
        Assert.Null(new OperationContext(trace, span).TaskRef);
        Assert.Null(new OperationContext(trace, span).SessionRef);
        Assert.Throws<ArgumentException>(() => new OperationContext(null!, span));
        Assert.Throws<ArgumentException>(() => new OperationContext(trace.ToUpperInvariant(), span));
        Assert.Throws<ArgumentException>(() => new OperationContext(zeros, span));
        Assert.Throws<ArgumentException>(() => new OperationContext(trace, null!));
        Assert.Throws<ArgumentException>(() => new OperationContext(trace, span.ToUpperInvariant()));
        Assert.Throws<ArgumentException>(() => new OperationContext(trace, "0000000000000000"));
        Assert.Throws<ArgumentException>(() => new OperationContext(trace, span, "short"));
        Assert.Throws<ArgumentException>(() => new OperationContext(trace, span, workspaceRef: "short"));
        Assert.Throws<ArgumentException>(() => new OperationContext(trace, span, taskRef: zeros));
        Assert.Throws<ArgumentException>(() => new OperationContext(trace, span, sessionRef: "ABC"));
        Assert.Throws<ArgumentException>(() => new OperationContext(trace + "\n", span));
        Assert.Throws<ArgumentException>(() => new OperationContext(trace, span + "\n"));
        Assert.Throws<ArgumentException>(() => new OperationContext(trace, span, "fedcba9876543210\n"));
        Assert.Throws<ArgumentException>(
            () => new OperationContext(trace, span, workspaceRef: trace + "\n"));
        Assert.Throws<ArgumentException>(
            () => new OperationContext(trace, span, taskRef: trace + "\n"));
        Assert.Throws<ArgumentException>(
            () => new OperationContext(trace, span, sessionRef: trace + "\n"));
    }

    [Fact]
    public void EventSpecValidatesCatalogShapedInput()
    {
        // Arrange
        var fields = LoggingFixtures.Fields(("count", LogValue.FromInteger(1)));

        // Act
        var spec = new LogEventSpec(
            "logging.pipeline.flush",
            LogLevel.Debug,
            LogOutcome.Ok,
            12,
            2,
            "error_code",
            fields);

        // Assert
        Assert.Equal("logging.pipeline.flush", spec.EventCode);
        Assert.Equal(LogLevel.Debug, spec.Level);
        Assert.Equal(LogOutcome.Ok, spec.Outcome);
        Assert.Equal(12, spec.DurationMicroseconds);
        Assert.Equal(2, spec.Attempt);
        Assert.Equal("error_code", spec.ErrorCode);
        Assert.Same(fields, spec.Fields);
        Assert.Same(LogFields.Empty, new LogEventSpec("logging.pipeline.flush", LogLevel.Info).Fields);
        Assert.Throws<ArgumentException>(() => new LogEventSpec(" ", LogLevel.Info));
        Assert.Throws<ArgumentException>(() => new LogEventSpec(new string('a', 121), LogLevel.Info));
        Assert.Throws<ArgumentOutOfRangeException>(() => new LogEventSpec("logging.pipeline.flush", (LogLevel)99));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new LogEventSpec("logging.pipeline.flush", LogLevel.Info, (LogOutcome)99));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new LogEventSpec("logging.pipeline.flush", LogLevel.Info, durationMicroseconds: -1));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new LogEventSpec("logging.pipeline.flush", LogLevel.Info, attempt: 0));
        Assert.Throws<ArgumentException>(
            () => new LogEventSpec("logging.pipeline.flush", LogLevel.Info, errorCode: string.Empty));
        Assert.Throws<ArgumentException>(
            () => new LogEventSpec("logging.pipeline.flush", LogLevel.Info, errorCode: new string('e', 65)));
    }

    [Fact]
    public void EventDefinitionsAndCatalogRejectDuplicateAndUnknownEvents()
    {
        // Arrange
        var definition = new LogEventDefinition(
            "logging.pipeline.flush",
            LogLevel.Debug,
            LogSubsystem.Logging,
            [LogFieldDefinition.Number("count", 0)],
            ["error_code"]);
        var duplicate = new LogEventDefinition(
            "logging.pipeline.flush",
            LogLevel.Debug,
            LogSubsystem.Logging,
            []);

        // Act
        var catalog = new LogCatalog([definition]);

        // Assert
        Assert.True(catalog.TryGet("logging.pipeline.flush", out var found));
        Assert.Same(definition, found);
        Assert.Equal(LogLevel.Debug, found.DefaultLevel);
        Assert.False(catalog.TryGet("missing.event", out _));
        Assert.Contains("count", definition.AllowedFields);
        Assert.Contains("error_code", definition.AllowedErrors);
        Assert.Throws<ArgumentException>(
            () => new LogEventDefinition(" ", LogLevel.Info, LogSubsystem.Logging, []));
        Assert.Throws<ArgumentException>(
            () => new LogEventDefinition(new string('e', 121), LogLevel.Info, LogSubsystem.Logging, []));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new LogEventDefinition("event", (LogLevel)99, LogSubsystem.Logging, []));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new LogEventDefinition("event", LogLevel.Info, (LogSubsystem)99, []));
        Assert.Throws<ArgumentNullException>(
            () => new LogEventDefinition("event", LogLevel.Info, LogSubsystem.Logging, null!));
        Assert.Throws<ArgumentException>(
            () => new LogEventDefinition(
                "event",
                LogLevel.Info,
                LogSubsystem.Logging,
                [LogFieldDefinition.Number("count"), LogFieldDefinition.Boolean("count")]));
        Assert.Throws<ArgumentNullException>(() => new LogCatalog(null!));
        Assert.Throws<ArgumentException>(() => new LogCatalog([]));
        Assert.Throws<ArgumentException>(() => new LogCatalog([definition, duplicate]));
        Assert.True(LogCatalog.CreateCore().TryGet("logging.pipeline.stop", out _));
    }

    [Fact]
    public void LogFieldDefinitionsEnforceNamesTypesAndDomains()
    {
        // Arrange
        var number = LogFieldDefinition.Number("count", 1, 3);
        var boolean = LogFieldDefinition.Boolean("enabled");
        var closed = LogFieldDefinition.Text("process", "plugin", "engine");
        var token = LogFieldDefinition.Token("name", 4);

        // Act
        var accepted = new[]
        {
            number.Accepts(LogValue.FromInteger(2)),
            number.Accepts(LogValue.FromInteger(1)),
            number.Accepts(LogValue.FromInteger(3)),
            number.Accepts(LogValue.FromInteger(0)),
            number.Accepts(LogValue.FromInteger(4)),
            number.Accepts(LogValue.FromText("2")),
            boolean.Accepts(LogValue.FromBoolean(false)),
            boolean.Accepts(LogValue.FromInteger(0)),
            closed.Accepts(LogValue.FromText("engine")),
            closed.Accepts(LogValue.FromText("other")),
            closed.Accepts(LogValue.FromInteger(1)),
            token.Accepts(LogValue.FromText("a_b-c.d")),
            token.Accepts(LogValue.FromText("a_b")),
            token.Accepts(LogValue.FromText("UPPER")),
            token.Accepts(LogValue.FromText("abcdefgh")),
            token.Accepts(LogValue.FromBoolean(true)),
        };

        // Assert
        Assert.Equal(
            [true, true, true, false, false, false, true, false, true, false, false, false, true, false, false, false],
            accepted);
        Assert.Equal("count", number.Name);
        Assert.Equal(LogValueKind.Number, number.Kind);
        Assert.Equal(1, number.Minimum);
        Assert.Equal(3, number.Maximum);
        Assert.Equal(2, closed.AllowedValues.Count);
        Assert.Equal(4, token.MaxLength);
        Assert.Throws<ArgumentException>(() => LogFieldDefinition.Number("Bad"));
        Assert.Throws<ArgumentException>(() => LogFieldDefinition.Number(string.Empty));
        Assert.Throws<ArgumentOutOfRangeException>(() => LogFieldDefinition.Number("count", 2, 1));
        Assert.Throws<ArgumentException>(() => LogFieldDefinition.Boolean("1bad"));
        Assert.Throws<ArgumentNullException>(() => LogFieldDefinition.Text("text", null!));
        Assert.Throws<ArgumentException>(() => LogFieldDefinition.Text("text"));
        Assert.Throws<ArgumentException>(() => LogFieldDefinition.Text("text", string.Empty));
        Assert.Throws<ArgumentException>(
            () => LogFieldDefinition.Text("text", new string('a', 401)));
        Assert.Throws<ArgumentOutOfRangeException>(() => LogFieldDefinition.Token("token", 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => LogFieldDefinition.Token("token", 401));
    }

    [Fact]
    public void EventDefinitionValidatesTypedFieldsAndErrorCodes()
    {
        // Arrange
        var definition = new LogEventDefinition(
            "logging.pipeline.flush",
            LogLevel.Debug,
            LogSubsystem.Logging,
            [LogFieldDefinition.Number("count", 0)],
            ["error_code"]);
        var valid = LoggingFixtures.Fields(("count", LogValue.FromInteger(2)));

        // Act
        var accepted = new[]
        {
            definition.AcceptsFields(valid),
            definition.AcceptsFields(LogFields.Empty),
            definition.AcceptsFields(LoggingFixtures.Fields(("count", LogValue.FromInteger(-1)))),
            definition.AcceptsFields(LoggingFixtures.Fields(("count", LogValue.FromText("2")))),
            definition.AcceptsFields(LoggingFixtures.Fields(("unknown", LogValue.FromInteger(2)))),
            definition.AcceptsFields(null!),
        };

        // Assert
        Assert.Equal([true, true, false, false, false, false], accepted);
        Assert.Equal("logging.pipeline.flush", definition.Code);
        Assert.Equal(LogSubsystem.Logging, definition.Subsystem);
        Assert.Same(definition.FieldRules["count"], definition.FieldRules["count"]);
    }

    [Fact]
    public void LogFieldsFromValidatesAndExposesReadOnlyValues()
    {
        // Arrange
        var scalar = LogValue.FromInteger(1);
        var depth4 = LogValue.FromArray(LogValue.FromArray(LogValue.FromArray(LogValue.FromInteger(1))));

        // Act
        var fields = LogFields.From(("z", scalar), ("a", scalar));
        var dictionary = Assert.IsAssignableFrom<IDictionary<string, LogValue>>(fields.Values);

        // Assert
        Assert.Equal(["a", "z"], dictionary.Keys);
        Assert.True(dictionary.IsReadOnly);
        Assert.Throws<NotSupportedException>(() => dictionary.Add("b", scalar));
        Assert.Throws<ArgumentException>(() => LogFields.From(("Bad", scalar)));
        Assert.Throws<ArgumentException>(() => LogFields.From(("deep", depth4)));
        Assert.Throws<ArgumentException>(() => LogFields.From(("count", null!)));
        Assert.Empty(LogFields.From().Values);
    }

    [Fact]
    public void RecordSizingChargesRetainedMemoryAndTheSequenceReserve()
    {
        // Arrange
        var record = LoggingFixtures.Record();
        var sparse = record with
        {
            ParentSpanId = null,
            ErrorCode = null,
            WorkspaceRef = null,
            TaskRef = null,
            SessionRef = null,
        };

        // Act
        var wireBytes = LogRecordSizing.WireBytes(record);
        var retainedBytes = LogRecordSizing.RetainedBytes(record);
        var sparseRetainedBytes = LogRecordSizing.RetainedBytes(sparse);

        // Assert
        Assert.True(wireBytes >= LogRecordJson.Measure(record) + LogLimits.RecordSequenceReserveBytes);
        Assert.True(retainedBytes > 0);
        Assert.True(sparseRetainedBytes < retainedBytes);
        Assert.Throws<ArgumentNullException>(() => LogRecordSizing.WireBytes(null!));
        Assert.Throws<ArgumentNullException>(() => LogRecordSizing.RetainedBytes(null!));
    }

    [Fact]
    public void RecordJsonUsesTheVersionOneFieldContract()
    {
        // Arrange
        var record = LoggingFixtures.Record();

        // Act
        var json = LogRecordJson.SerializeToString(record);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        // Assert
        Assert.Equal(1, root.GetProperty("v").GetInt32());
        Assert.Matches(
            "^2026-01-02T03:04:05\\.123456Z$",
            root.GetProperty("ts").GetString()!);
        Assert.Equal(42, root.GetProperty("seq").GetInt64());
        Assert.Equal("9f2c1d7a4b6e8c01", root.GetProperty("inst").GetString());
        Assert.Equal("engine", root.GetProperty("proc").GetString());
        Assert.Equal("0.8.23", root.GetProperty("build").GetString());
        Assert.Equal("info", root.GetProperty("lvl").GetString());
        Assert.Equal("board", root.GetProperty("sub").GetString());
        Assert.Equal("board.claim.ok", root.GetProperty("evt").GetString());
        Assert.Equal("ok", root.GetProperty("out").GetString());
        Assert.Equal(123, root.GetProperty("dur_us").GetInt64());
        Assert.Equal(2, root.GetProperty("try").GetInt32());
        Assert.Equal("engine_unavailable", root.GetProperty("err").GetString());
        Assert.Equal("0123456789abcdef0123456789abcdef", root.GetProperty("corr").GetString());
        Assert.Equal("0123456789abcdef", root.GetProperty("span").GetString());
        Assert.Equal("fedcba9876543210", root.GetProperty("parent").GetString());
        Assert.Equal("0123456789abcdef0123456789abcdef", root.GetProperty("ws").GetString());
        Assert.Equal("fedcba9876543210fedcba9876543210", root.GetProperty("task").GetString());
        Assert.Equal("00112233445566778899aabbccddeeff", root.GetProperty("session").GetString());
        Assert.Equal(4, root.GetProperty("attrs").EnumerateObject().Count());
        Assert.Equal(2, root.GetProperty("attrs").GetProperty("attempt").GetInt64());
        Assert.True(root.GetProperty("attrs").GetProperty("enabled").GetBoolean());
        Assert.Equal("claim", root.GetProperty("attrs").GetProperty("name").GetString());
        Assert.Equal(2, root.GetProperty("attrs").GetProperty("tags").GetArrayLength());
        Assert.DoesNotContain("Exception", json, StringComparison.Ordinal);
    }

    [Fact]
    public void RecordJsonRoundTripsAndOmitsReceiptWhenNotStamped()
    {
        // Arrange
        var record = LoggingFixtures.Record();
        var noReceipt = record with { ReceiptTimestamp = null };

        // Act
        var json = LogRecordJson.SerializeToString(record);
        var roundTrip = LogRecordJson.Deserialize(json);
        var noReceiptJson = LogRecordJson.SerializeToString(noReceipt);

        // Assert
        Assert.Equal(json, LogRecordJson.SerializeToString(roundTrip));
        Assert.DoesNotContain("\"rt\"", noReceiptJson, StringComparison.Ordinal);
        Assert.True(LogRecordJson.Measure(record) > 0);
        Assert.Throws<ArgumentNullException>(() => LogRecordJson.Serialize(null!));
        Assert.Throws<ArgumentNullException>(() => LogRecordJson.Deserialize(null!));
        Assert.Throws<JsonException>(() => LogRecordJson.Deserialize("null"));
    }

    [Fact]
    public void TimestampConverterRejectsNull()
    {
        // Arrange
        var options = new JsonSerializerOptions { Converters = { new LogTimestampConverter() } };

        // Act
        var exception = Assert.Throws<JsonException>(
            () => JsonSerializer.Deserialize<DateTimeOffset>("null", options));

        // Assert
        Assert.Contains("timestamp", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void QueryModelsExposeOnlyImmutableReadState()
    {
        // Arrange
        var since = LoggingFixtures.Timestamp.AddMinutes(-1);
        var until = LoggingFixtures.Timestamp.AddMinutes(1);
        var filter = new LogFilter(
            LogLevel.Warn,
            LogSubsystem.Rpc,
            "0123456789abcdef0123456789abcdef",
            "fedcba9876543210fedcba9876543210",
            since,
            until);
        var cursor = new LogCursor(7);
        var record = LoggingFixtures.Record();

        // Act
        var page = new LogPage([record], cursor, LogPageStatus.Available);

        // Assert
        Assert.Equal(LogLevel.Warn, filter.MinimumLevel);
        Assert.Equal(LogSubsystem.Rpc, filter.Subsystem);
        Assert.Equal("0123456789abcdef0123456789abcdef", filter.CorrelationId);
        Assert.Equal("fedcba9876543210fedcba9876543210", filter.TaskRef);
        Assert.Equal(since, filter.Since);
        Assert.Equal(until, filter.Until);
        Assert.Equal(7, cursor.Position);
        Assert.Same(record, Assert.Single(page.Records));
        Assert.Equal(cursor, page.Next);
        Assert.Equal(LogPageStatus.Available, page.Status);
    }

    [Fact]
    public void QueueLimitsValidateCapacityAndExposeProducerAndCollectorProfiles()
    {
        // Arrange
        var limits = new LogQueueLimits(10, 1_000, 2, 100);

        // Act
        var normalRecords = limits.NormalRecords;
        var normalBytes = limits.NormalBytes;

        // Assert
        Assert.Equal(8, normalRecords);
        Assert.Equal(900, normalBytes);
        Assert.Equal(512, LogQueueLimits.Producer.MaxRecords);
        Assert.Equal(1_048_576, LogQueueLimits.Producer.MaxBytes);
        Assert.Equal(2_048, LogQueueLimits.Collector.MaxRecords);
        Assert.Equal(4_194_304, LogQueueLimits.Collector.MaxBytes);
        Assert.Equal(64, LogBatchLimits.Default.MaxRecords);
        Assert.Equal(65_532, LogBatchLimits.Default.MaxPayloadBytes);
        Assert.Throws<ArgumentOutOfRangeException>(() => new LogQueueLimits(0, 1, 0, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new LogQueueLimits(1, 0, 0, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new LogQueueLimits(2, 10, -1, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new LogQueueLimits(2, 10, 2, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new LogQueueLimits(2, 10, 0, -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new LogQueueLimits(2, 10, 0, 10));
    }

    [Fact]
    public void PipelineOptionsValidateEveryBudget()
    {
        // Arrange
        var valid = new LogPipelineOptions
        {
            Instance = "9f2c1d7a4b6e8c01",
            Build = "0.8.23",
            Process = LogProcess.Cli,
            MinimumLevel = LogLevel.Trace,
            BatchMaxRecords = 8,
            BatchMaxPayloadBytes = 4_096,
            SinkRetryAttempts = 2,
            SinkRetryDelay = TimeSpan.FromMilliseconds(1),
            DrainTimeout = TimeSpan.FromMilliseconds(5),
        };

        // Act
        valid.Validate();

        // Assert
        Assert.Throws<ArgumentException>(() => (valid with { Instance = "" }).Validate());
        Assert.Throws<ArgumentException>(() => (valid with { Build = "" }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (valid with { Process = (LogProcess)99 }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (valid with { MinimumLevel = (LogLevel)99 }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (valid with { BatchMaxRecords = 0 }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (valid with { BatchMaxRecords = 65 }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (valid with { BatchMaxPayloadBytes = 2_047 }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (valid with { BatchMaxPayloadBytes = 65_533 }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (valid with { SinkRetryAttempts = 0 }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (valid with { SinkRetryDelay = TimeSpan.Zero }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (valid with { DrainTimeout = TimeSpan.Zero }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(
            () => (valid with
            {
                SinkRetryAttempts = 21,
                SinkRetryDelay = TimeSpan.FromMilliseconds(50),
            }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(
            () => (valid with { SinkRetryDelay = TimeSpan.FromSeconds(2) }).Validate());
        (valid with
        {
            SinkRetryAttempts = 20,
            SinkRetryDelay = TimeSpan.FromMilliseconds(50),
        }).Validate();
    }
}
