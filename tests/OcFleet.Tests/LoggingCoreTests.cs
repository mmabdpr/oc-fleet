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
            Instance = "9f2c1d7a4b6e8c019f2c1d7a4b6e8c01",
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

    public static LogRecord CatalogRecord()
    {
        return new LogRecord
        {
            Timestamp = Timestamp,
            ReceiptTimestamp = Timestamp.AddMilliseconds(1),
            Sequence = 7,
            Instance = "9f2c1d7a4b6e8c019f2c1d7a4b6e8c01",
            Process = LogProcess.Engine,
            Build = "0.8.23",
            Level = LogLevel.Warn,
            Subsystem = LogSubsystem.Logging,
            Event = "logging.pipeline.dropped",
            CorrelationId = "0123456789abcdef0123456789abcdef",
            SpanId = "0123456789abcdef",
            Attributes = LogFields.From(
                ("count", LogValue.FromInteger(3)),
                ("reason", LogValue.FromText("queue_full")),
                ("level", LogValue.FromText("warn"))),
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
    public void LogFieldsRejectsATrailingNewlineInTheConstructor()
    {
        // Arrange
        var value = LogValue.FromInteger(1);

        // Act
        var exception = Assert.Throws<ArgumentException>(
            () => new LogFields([new KeyValuePair<string, LogValue>("count\n", value)]));

        // Assert
        Assert.Equal("values", exception.ParamName);
    }

    [Fact]
    public void LogFieldsRejectsATrailingNewlineInTheFactory()
    {
        // Arrange
        var value = LogValue.FromInteger(1);

        // Act
        var exception = Assert.Throws<ArgumentException>(
            () => LogFields.From(("count\n", value)));

        // Assert
        Assert.Equal("values", exception.ParamName);
    }

    [Fact]
    public void LogFieldsJsonRejectsATrailingNewlineInAFieldName()
    {
        // Arrange
        var options = new JsonSerializerOptions
        {
            Converters = { new LogFieldsJsonConverter(), new LogValueJsonConverter() },
        };

        // Act
        var exception = Assert.Throws<ArgumentException>(
            () => JsonSerializer.Deserialize<LogFields>("{\"count\\n\":3}", options));

        // Assert
        Assert.Equal("values", exception.ParamName);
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
    public void LogFieldsJsonDeserializesAValidObject()
    {
        // Arrange
        var options = FieldsJsonOptions();

        // Act
        var parsed = JsonSerializer.Deserialize<LogFields>("{\"count\":3}", options)!;

        // Assert
        Assert.Equal(3, parsed.Values["count"].IntegerValue);
    }

    [Fact]
    public void LogFieldsJsonRejectsANonObjectPayload()
    {
        // Arrange
        var options = FieldsJsonOptions();

        // Act
        var exception = Assert.Throws<JsonException>(
            () => JsonSerializer.Deserialize<LogFields>("[]", options));

        // Assert
        Assert.Contains("object", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("{\"Bad\":3}")]
    [InlineData("{\"count\":3,\"count\":4}")]
    public void LogFieldsJsonRejectsInvalidFieldNames(string json)
    {
        // Arrange
        var options = FieldsJsonOptions();

        // Act
        var exception = Assert.Throws<ArgumentException>(
            () => JsonSerializer.Deserialize<LogFields>(json, options));

        // Assert
        Assert.NotNull(exception);
    }

    [Fact]
    public void LogFieldsJsonSerializesAnEmptyFieldSetAsAnObject()
    {
        // Arrange
        var options = FieldsJsonOptions();

        // Act
        var json = JsonSerializer.Serialize(LogFields.Empty, options);

        // Assert
        Assert.Equal("{}", json);
    }

    [Fact]
    public void OperationContextExposesTraceSpanAndPseudonyms()
    {
        // Arrange
        const string trace = "0123456789abcdef0123456789abcdef";
        const string span = "0123456789abcdef";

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
    }

    [Fact]
    public void OperationContextLeavesOptionalIdentifiersUnset()
    {
        // Arrange
        const string trace = "0123456789abcdef0123456789abcdef";
        const string span = "0123456789abcdef";

        // Act
        var context = new OperationContext(trace, span);

        // Assert
        Assert.Null(context.ParentSpanId);
        Assert.Null(context.WorkspaceRef);
        Assert.Null(context.TaskRef);
        Assert.Null(context.SessionRef);
    }

    [Theory]
    [InlineData(OperationContextCase.NullTrace)]
    [InlineData(OperationContextCase.UppercaseTrace)]
    [InlineData(OperationContextCase.AllZeroTrace)]
    [InlineData(OperationContextCase.NullSpan)]
    [InlineData(OperationContextCase.UppercaseSpan)]
    [InlineData(OperationContextCase.AllZeroSpan)]
    [InlineData(OperationContextCase.ShortParent)]
    [InlineData(OperationContextCase.ShortWorkspace)]
    [InlineData(OperationContextCase.AllZeroTask)]
    [InlineData(OperationContextCase.UppercaseSession)]
    [InlineData(OperationContextCase.TrailingNewlineTrace)]
    [InlineData(OperationContextCase.TrailingNewlineSpan)]
    [InlineData(OperationContextCase.TrailingNewlineParent)]
    [InlineData(OperationContextCase.TrailingNewlineWorkspace)]
    [InlineData(OperationContextCase.TrailingNewlineTask)]
    [InlineData(OperationContextCase.TrailingNewlineSession)]
    public void OperationContextRejectsInvalidIdentifiers(OperationContextCase contextCase)
    {
        // Arrange
        var create = InvalidContext(contextCase);

        // Act
        var exception = Assert.ThrowsAny<ArgumentException>(() => create());

        // Assert
        Assert.NotNull(exception);
    }

    [Fact]
    public void EventSpecExposesCatalogShapedInput()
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
    }

    [Theory]
    [InlineData(EventSpecCase.BlankCode)]
    [InlineData(EventSpecCase.OverlongCode)]
    [InlineData(EventSpecCase.UnknownLevel)]
    [InlineData(EventSpecCase.UnknownOutcome)]
    [InlineData(EventSpecCase.NegativeDuration)]
    [InlineData(EventSpecCase.ZeroAttempt)]
    [InlineData(EventSpecCase.EmptyErrorCode)]
    [InlineData(EventSpecCase.OverlongErrorCode)]
    public void EventSpecRejectsInvalidInput(EventSpecCase specCase)
    {
        // Arrange
        var create = InvalidSpec(specCase);

        // Act
        var exception = Assert.ThrowsAny<ArgumentException>(() => create());

        // Assert
        Assert.NotNull(exception);
    }

    [Fact]
    public void CatalogExposesKnownEventsAndTheirRules()
    {
        // Arrange
        var definition = new LogEventDefinition(
            "logging.pipeline.flush",
            LogLevel.Debug,
            LogSubsystem.Logging,
            [LogFieldDefinition.Number("count", 0)],
            ["error_code"]);

        // Act
        var catalog = new LogCatalog([definition]);

        // Assert
        Assert.True(catalog.TryGet("logging.pipeline.flush", out var found));
        Assert.Same(definition, found);
        Assert.Equal(LogLevel.Debug, found.DefaultLevel);
        Assert.False(catalog.TryGet("missing.event", out _));
        Assert.Contains("count", definition.AllowedFields);
        Assert.Contains("error_code", definition.AllowedErrors);
        Assert.True(LogCatalog.CreateCore().TryGet("logging.pipeline.stop", out _));
    }

    [Fact]
    public void CatalogUnrestrictedOutcomeAllowsEveryValue()
    {
        // Arrange
        var definition = new LogEventDefinition(
            "logging.pipeline.flush",
            LogLevel.Debug,
            LogSubsystem.Logging,
            []);

        // Act
        var allowed = new[]
        {
            definition.AllowsOutcome(null),
            definition.AllowsOutcome(LogOutcome.Ok),
            definition.AllowsOutcome(LogOutcome.Error),
        };

        // Assert
        Assert.Equal([true, true, true], allowed);
        Assert.Empty(definition.AllowedOutcomes);
    }

    [Fact]
    public void CatalogRestrictedOutcomeRejectsValuesOutsideTheDomain()
    {
        // Arrange
        var definition = new LogEventDefinition(
            "logging.pipeline.flush",
            LogLevel.Debug,
            LogSubsystem.Logging,
            [],
            allowedOutcomes: [LogOutcome.Ok]);

        // Act
        var rejected = definition.AllowsOutcome(LogOutcome.Error);

        // Assert
        Assert.False(rejected);
        Assert.True(definition.AllowsOutcome(LogOutcome.Ok));
        Assert.True(definition.AllowsOutcome(null));
        Assert.Contains(LogOutcome.Ok, definition.AllowedOutcomes);
    }

    [Theory]
    [InlineData(CatalogCase.BlankCode)]
    [InlineData(CatalogCase.OverlongCode)]
    [InlineData(CatalogCase.UnknownLevel)]
    [InlineData(CatalogCase.UnknownSubsystem)]
    [InlineData(CatalogCase.NullFields)]
    [InlineData(CatalogCase.DuplicateFields)]
    [InlineData(CatalogCase.NullCatalog)]
    [InlineData(CatalogCase.EmptyCatalog)]
    [InlineData(CatalogCase.DuplicateEvents)]
    public void CatalogRejectsInvalidDefinitions(CatalogCase catalogCase)
    {
        // Arrange
        var create = InvalidCatalog(catalogCase);

        // Act
        var exception = Assert.ThrowsAny<ArgumentException>(() => create());

        // Assert
        Assert.NotNull(exception);
    }

    [Fact]
    public void LogFieldDefinitionsExposeTheirRules()
    {
        // Arrange
        var number = LogFieldDefinition.Number("count", 1, 3);
        var closed = LogFieldDefinition.Text("process", "plugin", "engine");
        var token = LogFieldDefinition.Token("name", 4);

        // Act
        var rules = new object[]
        {
            number.Name,
            number.Kind,
            number.Minimum,
            number.Maximum,
            closed.AllowedValues.Count,
            token.MaxLength,
        };

        // Assert
        Assert.Equal(["count", LogValueKind.Number, 1L, 3L, 2, 4], rules);
    }

    [Theory]
    [InlineData(FieldValueCase.NumberBelowMinimum, false)]
    [InlineData(FieldValueCase.NumberAtMinimum, true)]
    [InlineData(FieldValueCase.NumberAtMaximum, true)]
    [InlineData(FieldValueCase.NumberAboveMaximum, false)]
    [InlineData(FieldValueCase.NumberAsText, false)]
    [InlineData(FieldValueCase.BooleanFalse, true)]
    [InlineData(FieldValueCase.BooleanAsNumber, false)]
    [InlineData(FieldValueCase.ClosedAllowed, true)]
    [InlineData(FieldValueCase.ClosedUnknown, false)]
    [InlineData(FieldValueCase.ClosedAsNumber, false)]
    [InlineData(FieldValueCase.TokenSymbols, true)]
    [InlineData(FieldValueCase.TokenUppercase, false)]
    [InlineData(FieldValueCase.TokenOverlong, false)]
    [InlineData(FieldValueCase.TokenAsBoolean, false)]
    public void LogFieldDefinitionAppliesItsTypeAndDomain(FieldValueCase valueCase, bool expected)
    {
        // Arrange
        var (rule, value) = FieldValueProbe(valueCase);

        // Act
        var accepted = rule.Accepts(value);

        // Assert
        Assert.Equal(expected, accepted);
    }

    [Theory]
    [InlineData(FieldRuleCase.NumberUppercaseName)]
    [InlineData(FieldRuleCase.NumberEmptyName)]
    [InlineData(FieldRuleCase.NumberReversedRange)]
    [InlineData(FieldRuleCase.BooleanInvalidName)]
    [InlineData(FieldRuleCase.TextNullValues)]
    [InlineData(FieldRuleCase.TextNoValues)]
    [InlineData(FieldRuleCase.TextEmptyValue)]
    [InlineData(FieldRuleCase.TextOverlongValue)]
    [InlineData(FieldRuleCase.TokenZeroLength)]
    [InlineData(FieldRuleCase.TokenOverlongLength)]
    public void LogFieldDefinitionFactoriesRejectInvalidRules(FieldRuleCase ruleCase)
    {
        // Arrange
        var create = InvalidFieldRule(ruleCase);

        // Act
        var exception = Assert.ThrowsAny<ArgumentException>(() => create());

        // Assert
        Assert.NotNull(exception);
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
        var dictionary = (IDictionary<string, LogValue>)fields.Values;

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
    public void RecordSizingRejectsAnUnknownAttributeKind()
    {
        // Arrange
        var record = LoggingFixtures.Record(
            attributes: LogFields.From(("count", InvalidLogValue.Value)));

        // Act
        var exception = Assert.Throws<ArgumentOutOfRangeException>(
            () => LogRecordSizing.WireBytes(record));

        // Assert
        Assert.Equal("value", exception.ParamName);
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
        Assert.Equal("9f2c1d7a4b6e8c019f2c1d7a4b6e8c01", root.GetProperty("inst").GetString());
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
    public void RecordJsonRoundTripsAStampedRecord()
    {
        // Arrange
        var record = LoggingFixtures.Record();
        var json = LogRecordJson.SerializeToString(record);

        // Act
        var roundTripJson = LogRecordJson.SerializeToString(LogRecordJson.Deserialize(json));

        // Assert
        Assert.Equal(json, roundTripJson);
    }

    [Fact]
    public void RecordJsonOmitsReceiptWhenNotStamped()
    {
        // Arrange
        var noReceipt = LoggingFixtures.Record() with { ReceiptTimestamp = null };

        // Act
        var noReceiptJson = LogRecordJson.SerializeToString(noReceipt);

        // Assert
        Assert.DoesNotContain("\"rt\"", noReceiptJson, StringComparison.Ordinal);
    }

    [Fact]
    public void RecordJsonMeasureReturnsPositiveBytesForAValidRecord()
    {
        // Arrange
        var record = LoggingFixtures.Record();

        // Act
        var measured = LogRecordJson.Measure(record);

        // Assert
        Assert.True(measured > 0);
    }

    [Fact]
    public void RecordJsonSerializeRejectsNull()
    {
        // Act
        var exception = Assert.Throws<ArgumentNullException>(() => LogRecordJson.Serialize(null!));

        // Assert
        Assert.Equal("record", exception.ParamName);
    }

    [Fact]
    public void RecordJsonDeserializeRejectsNullText()
    {
        // Act
        var exception = Assert.Throws<ArgumentNullException>(() => LogRecordJson.Deserialize(null!));

        // Assert
        Assert.Equal("json", exception.ParamName);
    }

    [Fact]
    public void RecordJsonDeserializeRejectsAJsonNullRecord()
    {
        // Act
        var exception = Assert.Throws<JsonException>(() => LogRecordJson.Deserialize("null"));

        // Assert
        Assert.NotNull(exception);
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
    public void PipelineOptionsAcceptsAValidBudgetConfiguration()
    {
        // Arrange
        var options = ValidPipelineOptions();

        // Act
        options.Validate();

        // Assert
        Assert.Equal(32, options.Instance.Length);
        Assert.Equal("0.8.23", options.Build);
    }

    [Theory]
    [InlineData("1.4.0")]
    [InlineData("1.4.0-alpha.1")]
    [InlineData("1.4.0-beta.12")]
    [InlineData("1.4.0-rc.1")]
    [InlineData("0.8.23+abcdef1")]
    public void PipelineOptionsAcceptsKnownVersionQualifiers(string build)
    {
        // Arrange
        var options = ValidPipelineOptions() with { Build = build };

        // Act
        options.Validate();

        // Assert
        Assert.Equal(build, options.Build);
    }

    [Fact]
    public void PipelineOptionsGenerateOpaqueInstanceIdentifiers()
    {
        // Act
        var first = LogPipelineOptions.NewInstanceId();
        var second = LogPipelineOptions.NewInstanceId();

        // Assert
        Assert.Matches("\\A[0-9a-f]{32}\\z", first);
        Assert.Matches("\\A[0-9a-f]{32}\\z", second);
        Assert.NotEqual(first, second);
    }

    [Theory]
    [InlineData(OptionsCase.BlankInstance)]
    [InlineData(OptionsCase.ShortInstance)]
    [InlineData(OptionsCase.UppercaseInstance)]
    [InlineData(OptionsCase.NewlineInstance)]
    [InlineData(OptionsCase.PathInstance)]
    [InlineData(OptionsCase.BlankBuild)]
    [InlineData(OptionsCase.PathBuild)]
    [InlineData(OptionsCase.NewlineBuild)]
    [InlineData(OptionsCase.TruncatedVersion)]
    [InlineData(OptionsCase.LeadingZeroVersion)]
    [InlineData(OptionsCase.EmptyPrerelease)]
    [InlineData(OptionsCase.CredentialPrerelease)]
    [InlineData(OptionsCase.UnknownPrerelease)]
    [InlineData(OptionsCase.UppercaseBuildMetadata)]
    [InlineData(OptionsCase.ShortBuildMetadata)]
    [InlineData(OptionsCase.UnknownProcess)]
    [InlineData(OptionsCase.UnknownMinimumLevel)]
    [InlineData(OptionsCase.ZeroBatchRecords)]
    [InlineData(OptionsCase.OverlargeBatchRecords)]
    [InlineData(OptionsCase.SmallBatchPayload)]
    [InlineData(OptionsCase.OverlargeBatchPayload)]
    [InlineData(OptionsCase.ZeroRetryAttempts)]
    [InlineData(OptionsCase.ZeroRetryDelay)]
    [InlineData(OptionsCase.ZeroRetryBudget)]
    [InlineData(OptionsCase.OverlargeRetryBudget)]
    [InlineData(OptionsCase.RetryDelayEqualsBudget)]
    [InlineData(OptionsCase.ZeroDrainTimeout)]
    [InlineData(OptionsCase.OverlargeDrainTimeout)]
    public void PipelineOptionsRejectInvalidBudgetConfiguration(OptionsCase optionsCase)
    {
        // Arrange
        var options = InvalidPipelineOptions(optionsCase);

        // Act
        var exception = Assert.ThrowsAny<ArgumentException>(() => options.Validate());

        // Assert
        Assert.NotNull(exception);
    }

    [Fact]
    public void LogFlushExceptionCarriesMessagesAndInnerExceptions()
    {
        // Arrange
        var inner = new IOException("sink failure");

        // Act
        var exception = new LogFlushException("flush failed", inner);

        // Assert
        Assert.Equal("flush failed", exception.Message);
        Assert.Same(inner, exception.InnerException);
        Assert.Equal("flush failed", new LogFlushException("flush failed").Message);
        Assert.Equal(
            "the logging pipeline could not complete a sink flush",
            new LogFlushException().Message);
    }

    public enum OperationContextCase
    {
        NullTrace,
        UppercaseTrace,
        AllZeroTrace,
        NullSpan,
        UppercaseSpan,
        AllZeroSpan,
        ShortParent,
        ShortWorkspace,
        AllZeroTask,
        UppercaseSession,
        TrailingNewlineTrace,
        TrailingNewlineSpan,
        TrailingNewlineParent,
        TrailingNewlineWorkspace,
        TrailingNewlineTask,
        TrailingNewlineSession,
    }

    public enum EventSpecCase
    {
        BlankCode,
        OverlongCode,
        UnknownLevel,
        UnknownOutcome,
        NegativeDuration,
        ZeroAttempt,
        EmptyErrorCode,
        OverlongErrorCode,
    }

    public enum CatalogCase
    {
        BlankCode,
        OverlongCode,
        UnknownLevel,
        UnknownSubsystem,
        NullFields,
        DuplicateFields,
        NullCatalog,
        EmptyCatalog,
        DuplicateEvents,
    }

    public enum FieldValueCase
    {
        NumberBelowMinimum,
        NumberAtMinimum,
        NumberAtMaximum,
        NumberAboveMaximum,
        NumberAsText,
        BooleanFalse,
        BooleanAsNumber,
        ClosedAllowed,
        ClosedUnknown,
        ClosedAsNumber,
        TokenSymbols,
        TokenUppercase,
        TokenOverlong,
        TokenAsBoolean,
    }

    public enum FieldRuleCase
    {
        NumberUppercaseName,
        NumberEmptyName,
        NumberReversedRange,
        BooleanInvalidName,
        TextNullValues,
        TextNoValues,
        TextEmptyValue,
        TextOverlongValue,
        TokenZeroLength,
        TokenOverlongLength,
    }

    public enum OptionsCase
    {
        BlankInstance,
        ShortInstance,
        UppercaseInstance,
        NewlineInstance,
        PathInstance,
        BlankBuild,
        PathBuild,
        NewlineBuild,
        TruncatedVersion,
        LeadingZeroVersion,
        EmptyPrerelease,
        CredentialPrerelease,
        UnknownPrerelease,
        UppercaseBuildMetadata,
        ShortBuildMetadata,
        UnknownProcess,
        UnknownMinimumLevel,
        ZeroBatchRecords,
        OverlargeBatchRecords,
        SmallBatchPayload,
        OverlargeBatchPayload,
        ZeroRetryAttempts,
        ZeroRetryDelay,
        ZeroRetryBudget,
        OverlargeRetryBudget,
        RetryDelayEqualsBudget,
        ZeroDrainTimeout,
        OverlargeDrainTimeout,
    }

    private static Func<object?> InvalidContext(OperationContextCase contextCase)
    {
        const string trace = "0123456789abcdef0123456789abcdef";
        const string span = "0123456789abcdef";
        const string zeros = "00000000000000000000000000000000";
        return contextCase switch
        {
            OperationContextCase.NullTrace => () => new OperationContext(null!, span),
            OperationContextCase.UppercaseTrace =>
                () => new OperationContext(trace.ToUpperInvariant(), span),
            OperationContextCase.AllZeroTrace => () => new OperationContext(zeros, span),
            OperationContextCase.NullSpan => () => new OperationContext(trace, null!),
            OperationContextCase.UppercaseSpan =>
                () => new OperationContext(trace, span.ToUpperInvariant()),
            OperationContextCase.AllZeroSpan =>
                () => new OperationContext(trace, "0000000000000000"),
            OperationContextCase.ShortParent => () => new OperationContext(trace, span, "short"),
            OperationContextCase.ShortWorkspace =>
                () => new OperationContext(trace, span, workspaceRef: "short"),
            OperationContextCase.AllZeroTask =>
                () => new OperationContext(trace, span, taskRef: zeros),
            OperationContextCase.UppercaseSession =>
                () => new OperationContext(trace, span, sessionRef: "ABC"),
            OperationContextCase.TrailingNewlineTrace =>
                () => new OperationContext(trace + "\n", span),
            OperationContextCase.TrailingNewlineSpan =>
                () => new OperationContext(trace, span + "\n"),
            OperationContextCase.TrailingNewlineParent =>
                () => new OperationContext(trace, span, "fedcba9876543210\n"),
            OperationContextCase.TrailingNewlineWorkspace =>
                () => new OperationContext(trace, span, workspaceRef: trace + "\n"),
            OperationContextCase.TrailingNewlineTask =>
                () => new OperationContext(trace, span, taskRef: trace + "\n"),
            OperationContextCase.TrailingNewlineSession =>
                () => new OperationContext(trace, span, sessionRef: trace + "\n"),
            _ => throw new ArgumentOutOfRangeException(nameof(contextCase)),
        };
    }

    private static Func<object?> InvalidSpec(EventSpecCase specCase)
    {
        return specCase switch
        {
            EventSpecCase.BlankCode => () => new LogEventSpec(" ", LogLevel.Info),
            EventSpecCase.OverlongCode => () => new LogEventSpec(new string('a', 121), LogLevel.Info),
            EventSpecCase.UnknownLevel =>
                () => new LogEventSpec("logging.pipeline.flush", (LogLevel)99),
            EventSpecCase.UnknownOutcome =>
                () => new LogEventSpec("logging.pipeline.flush", LogLevel.Info, (LogOutcome)99),
            EventSpecCase.NegativeDuration => () => new LogEventSpec(
                "logging.pipeline.flush",
                LogLevel.Info,
                durationMicroseconds: -1),
            EventSpecCase.ZeroAttempt =>
                () => new LogEventSpec("logging.pipeline.flush", LogLevel.Info, attempt: 0),
            EventSpecCase.EmptyErrorCode => () => new LogEventSpec(
                "logging.pipeline.flush",
                LogLevel.Info,
                errorCode: string.Empty),
            EventSpecCase.OverlongErrorCode => () => new LogEventSpec(
                "logging.pipeline.flush",
                LogLevel.Info,
                errorCode: new string('e', 65)),
            _ => throw new ArgumentOutOfRangeException(nameof(specCase)),
        };
    }

    private static Func<object?> InvalidCatalog(CatalogCase catalogCase)
    {
        static LogEventDefinition Definition() => new(
            "logging.pipeline.flush",
            LogLevel.Debug,
            LogSubsystem.Logging,
            [LogFieldDefinition.Number("count", 0)]);

        return catalogCase switch
        {
            CatalogCase.BlankCode =>
                () => new LogEventDefinition(" ", LogLevel.Info, LogSubsystem.Logging, []),
            CatalogCase.OverlongCode => () => new LogEventDefinition(
                new string('e', 121),
                LogLevel.Info,
                LogSubsystem.Logging,
                []),
            CatalogCase.UnknownLevel => () => new LogEventDefinition(
                "event",
                (LogLevel)99,
                LogSubsystem.Logging,
                []),
            CatalogCase.UnknownSubsystem => () => new LogEventDefinition(
                "event",
                LogLevel.Info,
                (LogSubsystem)99,
                []),
            CatalogCase.NullFields => () => new LogEventDefinition(
                "event",
                LogLevel.Info,
                LogSubsystem.Logging,
                null!),
            CatalogCase.DuplicateFields => () => new LogEventDefinition(
                "event",
                LogLevel.Info,
                LogSubsystem.Logging,
                [LogFieldDefinition.Number("count"), LogFieldDefinition.Boolean("count")]),
            CatalogCase.NullCatalog => () => new LogCatalog(null!),
            CatalogCase.EmptyCatalog => () => new LogCatalog([]),
            CatalogCase.DuplicateEvents => () => new LogCatalog([Definition(), Definition()]),
            _ => throw new ArgumentOutOfRangeException(nameof(catalogCase)),
        };
    }

    private static (LogFieldDefinition Rule, LogValue Value) FieldValueProbe(
        FieldValueCase valueCase)
    {
        return valueCase switch
        {
            FieldValueCase.NumberBelowMinimum => (
                LogFieldDefinition.Number("count", 1, 3),
                LogValue.FromInteger(0)),
            FieldValueCase.NumberAtMinimum => (
                LogFieldDefinition.Number("count", 1, 3),
                LogValue.FromInteger(1)),
            FieldValueCase.NumberAtMaximum => (
                LogFieldDefinition.Number("count", 1, 3),
                LogValue.FromInteger(3)),
            FieldValueCase.NumberAboveMaximum => (
                LogFieldDefinition.Number("count", 1, 3),
                LogValue.FromInteger(4)),
            FieldValueCase.NumberAsText => (
                LogFieldDefinition.Number("count", 1, 3),
                LogValue.FromText("2")),
            FieldValueCase.BooleanFalse => (
                LogFieldDefinition.Boolean("enabled"),
                LogValue.FromBoolean(false)),
            FieldValueCase.BooleanAsNumber => (
                LogFieldDefinition.Boolean("enabled"),
                LogValue.FromInteger(0)),
            FieldValueCase.ClosedAllowed => (
                LogFieldDefinition.Text("process", "plugin", "engine"),
                LogValue.FromText("engine")),
            FieldValueCase.ClosedUnknown => (
                LogFieldDefinition.Text("process", "plugin", "engine"),
                LogValue.FromText("other")),
            FieldValueCase.ClosedAsNumber => (
                LogFieldDefinition.Text("process", "plugin", "engine"),
                LogValue.FromInteger(1)),
            FieldValueCase.TokenSymbols => (
                LogFieldDefinition.Token("name", 7),
                LogValue.FromText("a_b-c.d")),
            FieldValueCase.TokenUppercase => (
                LogFieldDefinition.Token("name", 4),
                LogValue.FromText("UPPER")),
            FieldValueCase.TokenOverlong => (
                LogFieldDefinition.Token("name", 4),
                LogValue.FromText("abcdefgh")),
            FieldValueCase.TokenAsBoolean => (
                LogFieldDefinition.Token("name", 4),
                LogValue.FromBoolean(true)),
            _ => throw new ArgumentOutOfRangeException(nameof(valueCase)),
        };
    }

    private static Func<object?> InvalidFieldRule(FieldRuleCase ruleCase)
    {
        return ruleCase switch
        {
            FieldRuleCase.NumberUppercaseName => () => LogFieldDefinition.Number("Bad"),
            FieldRuleCase.NumberEmptyName => () => LogFieldDefinition.Number(string.Empty),
            FieldRuleCase.NumberReversedRange => () => LogFieldDefinition.Number("count", 2, 1),
            FieldRuleCase.BooleanInvalidName => () => LogFieldDefinition.Boolean("1bad"),
            FieldRuleCase.TextNullValues => () => LogFieldDefinition.Text("text", null!),
            FieldRuleCase.TextNoValues => () => LogFieldDefinition.Text("text"),
            FieldRuleCase.TextEmptyValue => () => LogFieldDefinition.Text("text", string.Empty),
            FieldRuleCase.TextOverlongValue =>
                () => LogFieldDefinition.Text("text", new string('a', 401)),
            FieldRuleCase.TokenZeroLength => () => LogFieldDefinition.Token("token", 0),
            FieldRuleCase.TokenOverlongLength => () => LogFieldDefinition.Token("token", 401),
            _ => throw new ArgumentOutOfRangeException(nameof(ruleCase)),
        };
    }

    private static JsonSerializerOptions FieldsJsonOptions() => new()
    {
        Converters = { new LogFieldsJsonConverter(), new LogValueJsonConverter() },
    };

    private static LogPipelineOptions ValidPipelineOptions() => new()
    {
        Instance = "9f2c1d7a4b6e8c019f2c1d7a4b6e8c01",
        Build = "0.8.23",
        Process = LogProcess.Cli,
        MinimumLevel = LogLevel.Trace,
        BatchMaxRecords = 8,
        BatchMaxPayloadBytes = 4_096,
        SinkRetryAttempts = 2,
        SinkRetryDelay = TimeSpan.FromMilliseconds(1),
        SinkRetryBudget = TimeSpan.FromMilliseconds(100),
        DrainTimeout = TimeSpan.FromMilliseconds(5),
    };

    private static LogPipelineOptions InvalidPipelineOptions(OptionsCase optionsCase)
    {
        var valid = ValidPipelineOptions();
        return optionsCase switch
        {
            OptionsCase.BlankInstance => valid with { Instance = "" },
            OptionsCase.ShortInstance => valid with { Instance = "9f2c1d7a4b6e8c01" },
            OptionsCase.UppercaseInstance => valid with
            {
                Instance = "9F2C1D7A4B6E8C019F2C1D7A4B6E8C01",
            },
            OptionsCase.NewlineInstance => valid with
            {
                Instance = "9f2c1d7a4b6e8c019f2c1d7a4b6e8c01\n",
            },
            OptionsCase.PathInstance => valid with { Instance = "/tmp/instance" },
            OptionsCase.BlankBuild => valid with { Build = "" },
            OptionsCase.PathBuild => valid with { Build = "/usr/bin/build" },
            OptionsCase.NewlineBuild => valid with { Build = "1.2.3\n" },
            OptionsCase.TruncatedVersion => valid with { Build = "1.2" },
            OptionsCase.LeadingZeroVersion => valid with { Build = "01.2.3" },
            OptionsCase.EmptyPrerelease => valid with { Build = "1.2.3-" },
            OptionsCase.CredentialPrerelease => valid with
            {
                Build = "1.2.3-sk-abcdefghijklmnopqrst",
            },
            OptionsCase.UnknownPrerelease => valid with { Build = "1.2.3-preview.1" },
            OptionsCase.UppercaseBuildMetadata => valid with { Build = "1.2.3+ABCDEF1" },
            OptionsCase.ShortBuildMetadata => valid with { Build = "1.2.3+abc" },
            OptionsCase.UnknownProcess => valid with { Process = (LogProcess)99 },
            OptionsCase.UnknownMinimumLevel => valid with { MinimumLevel = (LogLevel)99 },
            OptionsCase.ZeroBatchRecords => valid with { BatchMaxRecords = 0 },
            OptionsCase.OverlargeBatchRecords => valid with { BatchMaxRecords = 65 },
            OptionsCase.SmallBatchPayload => valid with { BatchMaxPayloadBytes = 2_047 },
            OptionsCase.OverlargeBatchPayload => valid with { BatchMaxPayloadBytes = 65_533 },
            OptionsCase.ZeroRetryAttempts => valid with { SinkRetryAttempts = 0 },
            OptionsCase.ZeroRetryDelay => valid with { SinkRetryDelay = TimeSpan.Zero },
            OptionsCase.ZeroRetryBudget => valid with { SinkRetryBudget = TimeSpan.Zero },
            OptionsCase.OverlargeRetryBudget => valid with
            {
                SinkRetryBudget = TimeSpan.FromSeconds(2),
            },
            OptionsCase.RetryDelayEqualsBudget => valid with
            {
                SinkRetryDelay = TimeSpan.FromMilliseconds(100),
                SinkRetryBudget = TimeSpan.FromMilliseconds(100),
            },
            OptionsCase.ZeroDrainTimeout => valid with { DrainTimeout = TimeSpan.Zero },
            OptionsCase.OverlargeDrainTimeout => valid with
            {
                DrainTimeout = TimeSpan.FromSeconds(6),
            },
            _ => throw new ArgumentOutOfRangeException(nameof(optionsCase)),
        };
    }
}
