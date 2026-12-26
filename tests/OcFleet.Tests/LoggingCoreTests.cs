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
    private static readonly JsonSerializerOptions ValueJsonOptions = new()
    {
        Converters = { new LogValueJsonConverter() },
    };

    [Fact]
    public void LogValueFactoriesRoundTripTypedValues()
    {
        // Arrange
        LogValue[] values = new[]
        {
            LogValue.FromInteger(7),
            LogValue.FromBoolean(true),
            LogValue.FromText("hello"),
            LogValue.FromArray(LogValue.FromInteger(1), LogValue.FromText("two")),
        };
        JsonSerializerOptions options = ValueJsonOptions;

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
    public void LogValueTextKeepsTheMaximumLength()
    {
        // Arrange
        var maximum = new string('a', 400);

        // Act
        var value = LogValue.FromText(maximum);

        // Assert
        Assert.Equal(maximum, value.Text);
    }

    [Fact]
    public void LogValueTextRejectsAnOverlongValue()
    {
        // Act
        ArgumentOutOfRangeException exception = Assert.Throws<ArgumentOutOfRangeException>(
            () => LogValue.FromText(new string('a', 401)));

        // Assert
        Assert.Equal("value", exception.ParamName);
    }

    [Fact]
    public void LogValueTextRejectsNull()
    {
        // Act
        ArgumentNullException exception = Assert.Throws<ArgumentNullException>(() => LogValue.FromText(null!));

        // Assert
        Assert.Equal("value", exception.ParamName);
    }

    [Fact]
    public void LogValueArrayCopiesItsInput()
    {
        // Arrange
        LogValue[] source = new[] { LogValue.FromInteger(1), LogValue.FromInteger(2) };

        // Act
        var value = LogValue.FromArray(source);
        source[0] = LogValue.FromInteger(9);

        // Assert
        Assert.NotSame(source, value.Items);
        Assert.Equal(1, value.Items![0].IntegerValue);
    }

    [Fact]
    public void LogValueArrayRejectsMoreThanTwentyItems()
    {
        // Act
        ArgumentOutOfRangeException exception = Assert.Throws<ArgumentOutOfRangeException>(
            () => LogValue.FromArray([.. Enumerable.Repeat(LogValue.FromInteger(1), 21)]));

        // Assert
        Assert.Equal("items", exception.ParamName);
    }

    [Fact]
    public void LogValueArrayRejectsNullItems()
    {
        // Act
        ArgumentNullException exception = Assert.Throws<ArgumentNullException>(() => LogValue.FromArray(null!));

        // Assert
        Assert.Equal("items", exception.ParamName);
    }

    [Fact]
    public void LogValueArrayRejectsANullElement()
    {
        // Act
        ArgumentException exception = Assert.Throws<ArgumentException>(
            () => LogValue.FromArray(LogValue.FromInteger(1), null!));

        // Assert
        Assert.Equal("items", exception.ParamName);
    }

    [Fact]
    public void LogFieldsSortsTheMap()
    {
        // Arrange
        var scalar = LogValue.FromInteger(1);
        var depth3 = LogValue.FromArray(LogValue.FromArray(LogValue.FromInteger(1)));

        // Act
        LogFields valid = LoggingFixtures.Fields(
            ("count", scalar),
            ("deep", depth3),
            ("pair", LogValue.FromArray(LogValue.FromInteger(1), LogValue.FromInteger(2))));

        // Assert
        Assert.Equal(["count", "deep", "pair"], valid.Values.Keys);
    }

    [Theory]
    [InlineData(FieldPairCase.UppercaseName, "values")]
    [InlineData(FieldPairCase.NullValue, "values")]
    [InlineData(FieldPairCase.TooDeep, "values")]
    [InlineData(FieldPairCase.Duplicate, null)]
    public void LogFieldsConstructorRejectsInvalidPairs(FieldPairCase pairCase, string? paramName)
    {
        // Arrange
        KeyValuePair<string, LogValue>[] entries = InvalidFieldEntries(pairCase);

        // Act
        ArgumentException exception = Assert.Throws<ArgumentException>(() => new LogFields(entries));

        // Assert
        Assert.Equal(paramName, exception.ParamName);
    }

    [Theory]
    [InlineData(FieldPairCase.UppercaseName, "values")]
    [InlineData(FieldPairCase.NullValue, "values")]
    [InlineData(FieldPairCase.TooDeep, "values")]
    [InlineData(FieldPairCase.Duplicate, null)]
    public void LogFieldsFromRejectsInvalidPairs(FieldPairCase pairCase, string? paramName)
    {
        // Arrange
        (string Key, LogValue Value)[] pairs = InvalidFieldPairs(pairCase);

        // Act
        ArgumentException exception = Assert.Throws<ArgumentException>(() => LogFields.From(pairs));

        // Assert
        Assert.Equal(paramName, exception.ParamName);
    }

    [Fact]
    public void LogFieldsConstructorRejectsNullEntries()
    {
        // Act
        ArgumentNullException exception = Assert.Throws<ArgumentNullException>(
            () => new LogFields((IEnumerable<KeyValuePair<string, LogValue>>)null!));

        // Assert
        Assert.Equal("values", exception.ParamName);
    }

    [Fact]
    public void LogFieldsFromRejectsNullPairs()
    {
        // Act
        ArgumentNullException exception = Assert.Throws<ArgumentNullException>(() => LogFields.From(null!));

        // Assert
        Assert.Equal("fields", exception.ParamName);
    }

    [Fact]
    public void LogFieldsSupportsEmptyMaps()
    {
        // Act
        IEnumerable<string> keys = LogFields.From().Values.Keys;

        // Assert
        Assert.Empty(keys);
        Assert.Empty(LogFields.Empty.Values);
    }

    [Fact]
    public void LogFieldsRejectsATrailingNewlineInTheConstructor()
    {
        // Arrange
        var value = LogValue.FromInteger(1);

        // Act
        ArgumentException exception = Assert.Throws<ArgumentException>(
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
        ArgumentException exception = Assert.Throws<ArgumentException>(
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
        ArgumentException exception = Assert.Throws<ArgumentException>(
            () => JsonSerializer.Deserialize<LogFields>("{\"count\\n\":3}", options));

        // Assert
        Assert.Equal("values", exception.ParamName);
    }


    [Fact]
    public void LogValueJsonRejectsAnEmptyObjectToken()
    {
        // Arrange
        JsonSerializerOptions options = ValueJsonOptions;

        // Act
        JsonException exception = Assert.Throws<JsonException>(
            () => JsonSerializer.Deserialize<LogValue>("{}", options));

        // Assert
        Assert.Contains("unsupported", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void LogValueJsonDeserializesABooleanToken()
    {
        // Arrange
        JsonSerializerOptions options = ValueJsonOptions;

        // Act
        LogValue value = JsonSerializer.Deserialize<LogValue>("false", options)!;

        // Assert
        Assert.Equal(LogValueKind.Boolean, value.Kind);
        Assert.False(value.BooleanValue);
    }

    [Fact]
    public void LogValueJsonRejectsAnOversizedArray()
    {
        // Arrange
        JsonSerializerOptions options = ValueJsonOptions;
        var oversized = $"[{string.Join(',', Enumerable.Repeat("1", 21))}]";

        // Act
        JsonException exception = Assert.Throws<JsonException>(
            () => JsonSerializer.Deserialize<LogValue>(oversized, options));

        // Assert
        Assert.Contains("20", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void LogValueJsonRejectsUnknownRuntimeKind()
    {
        // Arrange
        ConstructorInfo constructor = typeof(LogValue).GetConstructor(
            BindingFlags.Instance | BindingFlags.NonPublic,
            binder: null,
            [typeof(LogValueKind), typeof(long), typeof(bool), typeof(string), typeof(IReadOnlyList<LogValue>)],
            modifiers: null)!;
        var invalid = (LogValue)constructor.Invoke([(LogValueKind)99, 0L, false, null, null]);
        JsonSerializerOptions options = ValueJsonOptions;

        // Act
        JsonException exception = Assert.Throws<JsonException>(
            () => JsonSerializer.Serialize(invalid, options));

        // Assert
        Assert.Contains("unsupported", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void LogFieldsJsonDeserializesAValidObject()
    {
        // Arrange
        JsonSerializerOptions options = FieldsJsonOptions();

        // Act
        LogFields parsed = JsonSerializer.Deserialize<LogFields>("{\"count\":3}", options)!;

        // Assert
        Assert.Equal(3, parsed.Values["count"].IntegerValue);
    }

    [Fact]
    public void LogFieldsJsonRejectsANonObjectPayload()
    {
        // Arrange
        JsonSerializerOptions options = FieldsJsonOptions();

        // Act
        JsonException exception = Assert.Throws<JsonException>(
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
        JsonSerializerOptions options = FieldsJsonOptions();

        // Act
        ArgumentException exception = Assert.Throws<ArgumentException>(
            () => JsonSerializer.Deserialize<LogFields>(json, options));

        // Assert
        Assert.NotNull(exception);
    }

    [Fact]
    public void LogFieldsJsonSerializesAnEmptyFieldSetAsAnObject()
    {
        // Arrange
        JsonSerializerOptions options = FieldsJsonOptions();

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
        Func<object?> create = InvalidContext(contextCase);

        // Act
        ArgumentException exception = Assert.ThrowsAny<ArgumentException>(() => create());

        // Assert
        Assert.NotNull(exception);
    }

    [Fact]
    public void EventSpecExposesCatalogShapedInput()
    {
        // Arrange
        LogFields fields = LoggingFixtures.Fields(("count", LogValue.FromInteger(1)));
        var minimal = new LogEventSpec("logging.pipeline.flush", LogLevel.Info);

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
        Assert.Same(LogFields.Empty, minimal.Fields);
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
        Func<object?> create = InvalidSpec(specCase);

        // Act
        ArgumentException exception = Assert.ThrowsAny<ArgumentException>(() => create());

        // Assert
        Assert.NotNull(exception);
    }

    // Test kind: state-based unit test. Pins the exception type, parameter name,
    // actual value, and message of a negative duration before validation is refactored.
    [Fact]
    public void EventSpecRejectsANegativeDurationWithItsPinnedExceptionShape()
    {
        // Arrange
        const long durationMicroseconds = -1;

        // Act
        var exception = Assert.Throws<ArgumentOutOfRangeException>(
            () => new LogEventSpec(
                "logging.pipeline.flush",
                LogLevel.Info,
                durationMicroseconds: durationMicroseconds));

        // Assert
        Assert.Equal("durationMicroseconds", exception.ParamName);
        Assert.Equal(durationMicroseconds, Assert.IsType<long>(exception.ActualValue));
        Assert.Equal(
            "durationMicroseconds ('-1') must be a non-negative value. (Parameter 'durationMicroseconds')"
                + Environment.NewLine
                + "Actual value was -1.",
            exception.Message);
    }

    [Fact]
    public void CatalogFindsAKnownEventAndItsRules()
    {
        // Arrange
        var definition = new LogEventDefinition(
            "logging.pipeline.flush",
            LogLevel.Debug,
            LogSubsystem.Logging,
            [LogFieldDefinition.Number("count", 0)],
            ["error_code"]);
        var catalog = new LogCatalog([definition]);

        // Act
        var found = catalog.TryGet("logging.pipeline.flush", out LogEventDefinition? match);

        // Assert
        Assert.True(found);
        Assert.Same(definition, match);
        Assert.Equal(LogLevel.Debug, match.DefaultLevel);
        Assert.Contains("count", definition.AllowedFields);
        Assert.Contains("error_code", definition.AllowedErrors);
    }

    [Fact]
    public void CatalogMissesAnUnknownEvent()
    {
        // Arrange
        var definition = new LogEventDefinition(
            "logging.pipeline.flush",
            LogLevel.Debug,
            LogSubsystem.Logging,
            []);
        var catalog = new LogCatalog([definition]);

        // Act
        var found = catalog.TryGet("missing.event", out _);

        // Assert
        Assert.False(found);
    }

    [Fact]
    public void CoreCatalogExposesTheStopEvent()
    {
        // Arrange
        var catalog = LogCatalog.CreateCore();

        // Act
        var found = catalog.TryGet("logging.pipeline.stop", out _);

        // Assert
        Assert.True(found);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(LogOutcome.Ok, true)]
    [InlineData(LogOutcome.Error, true)]
    public void CatalogUnrestrictedOutcomeAllowsEveryValue(LogOutcome? outcome, bool expected)
    {
        // Arrange
        var definition = new LogEventDefinition(
            "logging.pipeline.flush",
            LogLevel.Debug,
            LogSubsystem.Logging,
            []);

        // Act
        var allowed = definition.AllowsOutcome(outcome);

        // Assert
        Assert.Equal(expected, allowed);
        Assert.Empty(definition.AllowedOutcomes);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(LogOutcome.Ok, true)]
    [InlineData(LogOutcome.Error, false)]
    public void CatalogRestrictedOutcomeRejectsValuesOutsideTheDomain(LogOutcome? outcome, bool expected)
    {
        // Arrange
        var definition = new LogEventDefinition(
            "logging.pipeline.flush",
            LogLevel.Debug,
            LogSubsystem.Logging,
            [],
            allowedOutcomes: [LogOutcome.Ok]);

        // Act
        var allowed = definition.AllowsOutcome(outcome);

        // Assert
        Assert.Equal(expected, allowed);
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
        Func<object?> create = InvalidCatalog(catalogCase);

        // Act
        ArgumentException exception = Assert.ThrowsAny<ArgumentException>(() => create());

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
        (LogFieldDefinition? rule, LogValue? value) = FieldValueProbe(valueCase);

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
        Func<object?> create = InvalidFieldRule(ruleCase);

        // Act
        ArgumentException exception = Assert.ThrowsAny<ArgumentException>(() => create());

        // Assert
        Assert.NotNull(exception);
    }

    [Theory]
    [InlineData(EventFieldsCase.ValidCount, true)]
    [InlineData(EventFieldsCase.EmptyFields, true)]
    [InlineData(EventFieldsCase.BelowMinimum, false)]
    [InlineData(EventFieldsCase.WrongType, false)]
    [InlineData(EventFieldsCase.UnknownField, false)]
    [InlineData(EventFieldsCase.NullFields, false)]
    public void EventDefinitionValidatesTypedFields(EventFieldsCase fieldsCase, bool expected)
    {
        // Arrange
        var definition = new LogEventDefinition(
            "logging.pipeline.flush",
            LogLevel.Debug,
            LogSubsystem.Logging,
            [LogFieldDefinition.Number("count", 0)],
            ["error_code"]);
        LogFields? fields = FieldsForCase(fieldsCase);

        // Act
        var accepted = definition.AcceptsFields(fields!);

        // Assert
        Assert.Equal(expected, accepted);
    }

    [Fact]
    public void EventDefinitionExposesItsCatalogIdentity()
    {
        // Arrange
        var definition = new LogEventDefinition(
            "logging.pipeline.flush",
            LogLevel.Debug,
            LogSubsystem.Logging,
            [LogFieldDefinition.Number("count", 0)],
            ["error_code"]);

        // Act
        (string Code, LogSubsystem Subsystem, int Count) identity = (definition.Code, definition.Subsystem, definition.FieldRules.Count);

        // Assert
        Assert.Equal(("logging.pipeline.flush", LogSubsystem.Logging, 1), identity);
        Assert.Contains("error_code", definition.AllowedErrors);
    }

    [Fact]
    public void LogFieldsFromSortsTheMap()
    {
        // Arrange
        var scalar = LogValue.FromInteger(1);

        // Act
        var fields = LogFields.From(("z", scalar), ("a", scalar));

        // Assert
        Assert.Equal(["a", "z"], fields.Values.Keys);
    }

    [Fact]
    public void LogFieldsValuesAreReadOnly()
    {
        // Arrange
        var scalar = LogValue.FromInteger(1);
        var fields = LogFields.From(("count", scalar));
        var dictionary = (IDictionary<string, LogValue>)fields.Values;

        // Act
        NotSupportedException add = Assert.Throws<NotSupportedException>(() => dictionary.Add("b", scalar));

        // Assert
        Assert.True(dictionary.IsReadOnly);
        Assert.NotNull(add);
        Assert.Single(fields.Values);
    }

    [Fact]
    public void RecordSizingCoversTheSerializedRecordAndSequenceReserve()
    {
        // Arrange
        LogRecord record = LoggingFixtures.Record();
        var measured = LogRecordJson.Measure(record);

        // Act
        var wireBytes = LogRecordSizing.WireBytes(record);

        // Assert
        Assert.True(wireBytes >= measured + LogLimits.RecordSequenceReserveBytes);
    }

    [Fact]
    public void RecordSizingChargesRetainedMemory()
    {
        // Arrange
        LogRecord record = LoggingFixtures.Record();
        LogRecord sparse = record with
        {
            ParentSpanId = null,
            ErrorCode = null,
            WorkspaceRef = null,
            TaskRef = null,
            SessionRef = null,
        };

        // Act
        (int Retained, int Sparse) sizes = (
            Retained: LogRecordSizing.RetainedBytes(record),
            Sparse: LogRecordSizing.RetainedBytes(sparse));

        // Assert
        Assert.True(sizes.Retained > 0);
        Assert.True(sizes.Sparse < sizes.Retained);
    }

    [Theory]
    [InlineData(RecordSizingCase.Wire)]
    [InlineData(RecordSizingCase.Retained)]
    public void RecordSizingRejectsNullRecords(RecordSizingCase sizingCase)
    {
        // Arrange
        Func<int> measure = sizingCase switch
        {
            RecordSizingCase.Wire => () => LogRecordSizing.WireBytes(null!),
            RecordSizingCase.Retained => () => LogRecordSizing.RetainedBytes(null!),
            _ => throw new ArgumentOutOfRangeException(nameof(sizingCase)),
        };

        // Act
        Exception exception = Record.Exception(() => measure());

        // Assert
        Assert.Equal("record", Assert.IsType<ArgumentNullException>(exception).ParamName);
    }

    [Fact]
    public void RecordSizingRejectsAnUnknownAttributeKind()
    {
        // Arrange
        LogRecord record = LoggingFixtures.Record(
            attributes: LogFields.From(("count", InvalidLogValue.Value)));

        // Act
        ArgumentOutOfRangeException exception = Assert.Throws<ArgumentOutOfRangeException>(
            () => LogRecordSizing.WireBytes(record));

        // Assert
        Assert.Equal("value", exception.ParamName);
    }

    [Fact]
    public void RecordJsonUsesTheVersionOneFieldContract()
    {
        // Arrange
        LogRecord record = LoggingFixtures.Record();

        // Act
        var json = LogRecordJson.SerializeToString(record);
        using var document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;

        // Assert
        Assert.Equal(1, root.GetProperty("v").GetInt32());
        Assert.Matches(
            "^2026-01-02T03:04:05\\.123456Z$",
            root.GetProperty("ts").GetString());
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
        LogRecord record = LoggingFixtures.Record();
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
        LogRecord noReceipt = LoggingFixtures.Record() with { ReceiptTimestamp = null };

        // Act
        var noReceiptJson = LogRecordJson.SerializeToString(noReceipt);

        // Assert
        Assert.DoesNotContain("\"rt\"", noReceiptJson, StringComparison.Ordinal);
    }

    [Fact]
    public void RecordJsonMeasureReturnsPositiveBytesForAValidRecord()
    {
        // Arrange
        LogRecord record = LoggingFixtures.Record();

        // Act
        var measured = LogRecordJson.Measure(record);

        // Assert
        Assert.True(measured > 0);
    }

    [Fact]
    public void RecordJsonSerializeRejectsNull()
    {
        // Act
        ArgumentNullException exception = Assert.Throws<ArgumentNullException>(() => LogRecordJson.Serialize(null!));

        // Assert
        Assert.Equal("record", exception.ParamName);
    }

    [Fact]
    public void RecordJsonDeserializeRejectsNullText()
    {
        // Act
        ArgumentNullException exception = Assert.Throws<ArgumentNullException>(() => LogRecordJson.Deserialize(null!));

        // Assert
        Assert.Equal("json", exception.ParamName);
    }

    [Fact]
    public void RecordJsonDeserializeRejectsAJsonNullRecord()
    {
        // Act
        JsonException exception = Assert.Throws<JsonException>(() => LogRecordJson.Deserialize("null"));

        // Assert
        Assert.NotNull(exception);
    }

    // Test kind: state-based unit test. A late validation failure after the
    // catalog lookup still reports the matched definition.
    [Fact]
    public void RecordValidatorKeepsTheMatchedDefinitionAfterALateFailure()
    {
        // Arrange
        var catalog = LogCatalog.CreateCore();
        var record = LoggingFixtures.CatalogRecord() with { CorrelationId = "xyz" };

        // Act
        var valid = LogRecordValidator.IsValid(record, catalog, out var definition);

        // Assert
        Assert.False(valid);
        Assert.NotNull(definition);
        Assert.Equal("logging.pipeline.dropped", definition.Code);
    }

    // Test kind: state-based unit test. An early validation failure before the
    // catalog lookup leaves the definition unset.
    [Fact]
    public void RecordValidatorLeavesTheDefinitionUnsetAfterAnEarlyFailure()
    {
        // Arrange
        var catalog = LogCatalog.CreateCore();
        var record = LoggingFixtures.CatalogRecord() with { Version = 2 };

        // Act
        var valid = LogRecordValidator.IsValid(record, catalog, out var definition);

        // Assert
        Assert.False(valid);
        Assert.Null(definition);
    }

    [Fact]
    public void TimestampConverterRejectsNull()
    {
        // Arrange
        var options = new JsonSerializerOptions { Converters = { new LogTimestampConverter() } };

        // Act
        JsonException exception = Assert.Throws<JsonException>(
            () => JsonSerializer.Deserialize<DateTimeOffset>("null", options));

        // Assert
        Assert.Contains("timestamp", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void QueryModelsExposeOnlyImmutableReadState()
    {
        // Arrange
        DateTimeOffset since = LoggingFixtures.Timestamp.AddMinutes(-1);
        DateTimeOffset until = LoggingFixtures.Timestamp.AddMinutes(1);
        var filter = new LogFilter(
            LogLevel.Warn,
            LogSubsystem.Rpc,
            "0123456789abcdef0123456789abcdef",
            "fedcba9876543210fedcba9876543210",
            since,
            until);
        var cursor = new LogCursor(7);
        LogRecord record = LoggingFixtures.Record();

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
    public void QueueLimitsExposeProducerAndCollectorProfiles()
    {
        // Arrange
        var limits = new LogQueueLimits(10, 1_000, 2, 100);

        // Act
        (int NormalRecords, int NormalBytes, LogQueueLimits Producer, LogQueueLimits Collector, LogBatchLimits Batch) profiles = (
            NormalRecords: limits.NormalRecords,
            NormalBytes: limits.NormalBytes,
            Producer: LogQueueLimits.Producer,
            Collector: LogQueueLimits.Collector,
            Batch: LogBatchLimits.Default);

        // Assert
        Assert.Equal(8, profiles.NormalRecords);
        Assert.Equal(900, profiles.NormalBytes);
        Assert.Equal(512, profiles.Producer.MaxRecords);
        Assert.Equal(1_048_576, profiles.Producer.MaxBytes);
        Assert.Equal(2_048, profiles.Collector.MaxRecords);
        Assert.Equal(4_194_304, profiles.Collector.MaxBytes);
        Assert.Equal(64, profiles.Batch.MaxRecords);
        Assert.Equal(65_532, profiles.Batch.MaxPayloadBytes);
    }

    [Theory]
    [InlineData(QueueLimitsCase.ZeroRecords)]
    [InlineData(QueueLimitsCase.ZeroBytes)]
    [InlineData(QueueLimitsCase.NegativeReservedRecords)]
    [InlineData(QueueLimitsCase.ReservedRecordsAtMaximum)]
    [InlineData(QueueLimitsCase.NegativeReservedBytes)]
    [InlineData(QueueLimitsCase.ReservedBytesAtMaximum)]
    public void QueueLimitsRejectInvalidCapacity(QueueLimitsCase limitsCase)
    {
        // Arrange
        Func<object?> create = InvalidQueueLimits(limitsCase);

        // Act
        ArgumentOutOfRangeException exception = Assert.Throws<ArgumentOutOfRangeException>(() => create());

        // Assert
        Assert.NotNull(exception);
    }

    [Fact]
    public void PipelineOptionsAcceptsAValidBudgetConfiguration()
    {
        // Arrange
        LogPipelineOptions options = ValidPipelineOptions();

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
        LogPipelineOptions options = ValidPipelineOptions() with { Build = build };

        // Act
        options.Validate();

        // Assert
        Assert.Equal(build, options.Build);
    }

    [Fact]
    public void PipelineOptionsGenerateOpaqueInstanceIdentifiers()
    {
        // Act
        var identifiers = Enumerable.Range(0, 2).Select(_ => LogPipelineOptions.NewInstanceId()).ToArray();

        // Assert
        Assert.All(identifiers, identifier => Assert.Matches("\\A[0-9a-f]{32}\\z", identifier));
        Assert.NotEqual(identifiers[0], identifiers[1]);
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
    [InlineData(OptionsCase.MissingDrainTimeProvider)]
    public void PipelineOptionsRejectInvalidBudgetConfiguration(OptionsCase optionsCase)
    {
        // Arrange
        LogPipelineOptions options = InvalidPipelineOptions(optionsCase);

        // Act
        ArgumentException exception = Assert.ThrowsAny<ArgumentException>(() => options.Validate());

        // Assert
        Assert.NotNull(exception);
    }

    [Fact]
    public void LogFlushExceptionCarriesAMessageAndInnerException()
    {
        // Arrange
        var inner = new IOException("sink failure");

        // Act
        var exception = new LogFlushException("flush failed", inner);

        // Assert
        Assert.Equal("flush failed", exception.Message);
        Assert.Same(inner, exception.InnerException);
    }

    [Fact]
    public void LogFlushExceptionCarriesAnExplicitMessage()
    {
        // Act
        var exception = new LogFlushException("flush failed");

        // Assert
        Assert.Equal("flush failed", exception.Message);
        Assert.Null(exception.InnerException);
    }

    [Fact]
    public void LogFlushExceptionDefaultsItsMessage()
    {
        // Act
        var exception = new LogFlushException();

        // Assert
        Assert.Equal("the logging pipeline could not complete a sink flush", exception.Message);
        Assert.Null(exception.InnerException);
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

    public enum FieldPairCase
    {
        UppercaseName,
        NullValue,
        TooDeep,
        Duplicate,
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
        MissingDrainTimeProvider,
    }

    public enum QueueLimitsCase
    {
        ZeroRecords,
        ZeroBytes,
        NegativeReservedRecords,
        ReservedRecordsAtMaximum,
        NegativeReservedBytes,
        ReservedBytesAtMaximum,
    }

    public enum RecordSizingCase
    {
        Wire,
        Retained,
    }

    public enum EventFieldsCase
    {
        ValidCount,
        EmptyFields,
        BelowMinimum,
        WrongType,
        UnknownField,
        NullFields,
    }

    private static LogFields? FieldsForCase(EventFieldsCase fieldsCase) => fieldsCase switch
    {
        EventFieldsCase.ValidCount => LoggingFixtures.Fields(("count", LogValue.FromInteger(2))),
        EventFieldsCase.EmptyFields => LogFields.Empty,
        EventFieldsCase.BelowMinimum => LoggingFixtures.Fields(("count", LogValue.FromInteger(-1))),
        EventFieldsCase.WrongType => LoggingFixtures.Fields(("count", LogValue.FromText("2"))),
        EventFieldsCase.UnknownField => LoggingFixtures.Fields(("unknown", LogValue.FromInteger(2))),
        EventFieldsCase.NullFields => null,
        _ => throw new ArgumentOutOfRangeException(nameof(fieldsCase)),
    };

    private static Func<object?> InvalidQueueLimits(QueueLimitsCase limitsCase) => limitsCase switch
    {
        QueueLimitsCase.ZeroRecords => () => new LogQueueLimits(0, 1, 0, 0),
        QueueLimitsCase.ZeroBytes => () => new LogQueueLimits(1, 0, 0, 0),
        QueueLimitsCase.NegativeReservedRecords => () => new LogQueueLimits(2, 10, -1, 0),
        QueueLimitsCase.ReservedRecordsAtMaximum => () => new LogQueueLimits(2, 10, 2, 0),
        QueueLimitsCase.NegativeReservedBytes => () => new LogQueueLimits(2, 10, 0, -1),
        QueueLimitsCase.ReservedBytesAtMaximum => () => new LogQueueLimits(2, 10, 0, 10),
        _ => throw new ArgumentOutOfRangeException(nameof(limitsCase)),
    };

    private static (string Key, LogValue Value)[] InvalidFieldPairs(FieldPairCase pairCase)
    {
        var scalar = LogValue.FromInteger(1);
        return pairCase switch
        {
            FieldPairCase.UppercaseName => [("Bad", scalar)],
            FieldPairCase.NullValue => [("count", null!)],
            FieldPairCase.TooDeep =>
                [("deep", LogValue.FromArray(LogValue.FromArray(LogValue.FromArray(scalar))))],
            FieldPairCase.Duplicate => [("count", scalar), ("count", scalar)],
            _ => throw new ArgumentOutOfRangeException(nameof(pairCase)),
        };
    }

    private static KeyValuePair<string, LogValue>[] InvalidFieldEntries(FieldPairCase pairCase) =>
        [.. InvalidFieldPairs(pairCase).Select(pair => new KeyValuePair<string, LogValue>(pair.Key, pair.Value))];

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
        LogPipelineOptions valid = ValidPipelineOptions();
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
            OptionsCase.MissingDrainTimeProvider => valid with { DrainTimeProvider = null! },
            _ => throw new ArgumentOutOfRangeException(nameof(optionsCase)),
        };
    }
}
