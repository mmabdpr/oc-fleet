using System.Text.Json;
using OcFleet.Core.Logging;

namespace OcFleet.Tests;

/// <summary>Contract tests for the shared catalog manifest and wire fixtures.</summary>
public sealed class LoggingCatalogManifestTests
{
    [Fact]
    public void CatalogManifestStreamLoadMatchesTheCompiledCoreCatalog()
    {
        // Arrange
        var path = Path.Combine(RepositoryRoot(), LogCatalogJson.ManifestPath);
        var compiled = LogCatalog.CreateCore();

        // Act
        LogCatalog manifest = LoadManifestFromStream(path);

        // Assert
        Assert.True(
            CatalogsAreEquivalent(manifest, compiled),
            "the compiled catalog and the shared manifest drifted");
        Assert.Equal(compiled.Definitions.Count, manifest.Definitions.Count);
    }

    [Fact]
    public void CatalogManifestTextLoadMatchesTheCompiledCoreCatalog()
    {
        // Arrange
        var path = Path.Combine(RepositoryRoot(), LogCatalogJson.ManifestPath);
        var compiled = LogCatalog.CreateCore();

        // Act
        LogCatalog manifest = LogCatalogJson.Load(File.ReadAllText(path));

        // Assert
        Assert.True(
            CatalogsAreEquivalent(manifest, compiled),
            "the compiled catalog and the shared manifest drifted");
        Assert.Equal(compiled.Definitions.Count, manifest.Definitions.Count);
    }

    [Fact]
    public void CatalogManifestAppliesDefaultFieldBounds()
    {
        // Arrange
        const string json = """
            {
              "schema_version": 1,
              "events": [
                {
                  "code": "logging.test.defaults",
                  "default_level": "debug",
                  "subsystem": "logging",
                  "fields": [
                    { "name": "count", "kind": "number" },
                    { "name": "enabled", "kind": "boolean" },
                    { "name": "name", "kind": "token" },
                    { "name": "reason", "kind": "text", "allowed_values": ["one"] }
                  ]
                }
              ]
            }
            """;

        // Act
        LogCatalog catalog = LogCatalogJson.Load(json);

        // Assert
        Assert.True(catalog.TryGet("logging.test.defaults", out LogEventDefinition? definition));
        Assert.Equal(long.MinValue, definition.FieldRules["count"].Minimum);
        Assert.Equal(long.MaxValue, definition.FieldRules["count"].Maximum);
        Assert.Equal(LogValueKind.Boolean, definition.FieldRules["enabled"].Kind);
        Assert.Equal(64, definition.FieldRules["name"].MaxLength);
        Assert.Equal(["one"], definition.FieldRules["reason"].AllowedValues);
        Assert.Empty(definition.AllowedErrors);
        Assert.Empty(definition.AllowedOutcomes);
    }

    [Fact]
    public void CatalogManifestLoadRejectsNullJson()
    {
        // Act
        ArgumentNullException exception = Assert.Throws<ArgumentNullException>(() => LogCatalogJson.Load((string)null!));

        // Assert
        Assert.Equal("json", exception.ParamName);
    }

    [Fact]
    public void CatalogManifestLoadRejectsNullStream()
    {
        // Act
        ArgumentNullException exception = Assert.Throws<ArgumentNullException>(() => LogCatalogJson.Load((Stream)null!));

        // Assert
        Assert.Equal("stream", exception.ParamName);
    }

    [Fact]
    public void CatalogManifestRejectsDuplicateEventCodes()
    {
        // Arrange
        const string json = """
            {
              "schema_version": 1,
              "events": [
                { "code": "logging.test.duplicate", "default_level": "info", "subsystem": "logging", "fields": [] },
                { "code": "logging.test.duplicate", "default_level": "info", "subsystem": "logging", "fields": [] }
              ]
            }
            """;

        // Act
        ArgumentException exception = Assert.Throws<ArgumentException>(() => LogCatalogJson.Load(json));

        // Assert
        Assert.Equal("definitions", exception.ParamName);
    }

    [Theory]
    [InlineData(ManifestCase.EmptyJson)]
    [InlineData(ManifestCase.WrongSchemaVersion)]
    [InlineData(ManifestCase.MissingEvents)]
    [InlineData(ManifestCase.EmptyEvents)]
    [InlineData(ManifestCase.MissingFields)]
    [InlineData(ManifestCase.NullFields)]
    [InlineData(ManifestCase.MissingCode)]
    [InlineData(ManifestCase.MissingFieldName)]
    [InlineData(ManifestCase.TextWithoutAllowedValues)]
    [InlineData(ManifestCase.UnknownProperty)]
    [InlineData(ManifestCase.UnknownIntegerKind)]
    [InlineData(ManifestCase.UnknownKindName)]
    public void CatalogManifestRejectsMalformedJson(ManifestCase manifestCase)
    {
        // Arrange
        var json = MalformedManifest(manifestCase);

        // Act
        JsonException exception = Assert.Throws<JsonException>(() => LogCatalogJson.Load(json));

        // Assert
        Assert.NotNull(exception);
    }

    [Fact]
    public void CatalogManifestRejectsANumberRangeThatDoesNotExist()
    {
        // Arrange
        const string json = """
            {
              "schema_version": 1,
              "events": [
                {
                  "code": "logging.test.range",
                  "default_level": "info",
                  "subsystem": "logging",
                  "fields": [
                    { "name": "count", "kind": "number", "minimum": 5, "maximum": 1 }
                  ]
                }
              ]
            }
            """;

        // Act
        ArgumentOutOfRangeException exception = Assert.Throws<ArgumentOutOfRangeException>(() => LogCatalogJson.Load(json));

        // Assert
        Assert.Equal("minimum", exception.ParamName);
    }

    // Test kind: state-based unit test. Legacy codes stay catalog aliases of
    // their canonical events and keep their original schema.
    [Theory]
    [InlineData("engine.user.action", "ui.action.invoke")]
    [InlineData("logging.probe", "logging.write_probe")]
    public void LegacyCodesAreAliasesOfTheirCanonicalEvents(string legacy, string canonical)
    {
        // Arrange
        var catalog = LogCatalog.CreateCore();

        // Act
        var foundLegacy = catalog.TryGet(legacy, out LogEventDefinition? alias);
        var foundCanonical = catalog.TryGet(canonical, out LogEventDefinition? target);

        // Assert
        Assert.True(foundLegacy);
        Assert.True(foundCanonical);
        Assert.Equal(canonical, alias.AliasOf);
        Assert.Null(target.AliasOf);
    }

    // Test kind: state-based unit test. Persisted pre-rename records still
    // validate through the alias definition's original field and outcome rules.
    [Fact]
    public void LegacyUserActionRecordsStillValidateThroughTheAlias()
    {
        // Arrange
        var catalog = LogCatalog.CreateCore();
        var fields = LogFields.From(("method", LogValue.FromText("submit")));

        // Act
        var found = catalog.TryGet("engine.user.action", out LogEventDefinition? definition);

        // Assert
        Assert.True(found);
        Assert.True(definition.AcceptsFields(fields));
        Assert.True(definition.AllowsOutcome(LogOutcome.Degraded));
        Assert.False(definition.AcceptsFields(LogFields.From(("action", LogValue.FromText("submit")))));
    }

    // Test kind: state-based unit test.
    [Fact]
    public void LegacyProbeRecordsStillValidateThroughTheAlias()
    {
        // Arrange
        var catalog = LogCatalog.CreateCore();
        var fields = LogFields.From(("process", LogValue.FromText("engine")));

        // Act
        var found = catalog.TryGet("logging.probe", out LogEventDefinition? definition);

        // Assert
        Assert.True(found);
        Assert.True(definition.AcceptsFields(fields));
        Assert.True(definition.AllowsOutcome(null));
    }

    // Test kind: state-based unit test, table-driven over alias rejection rules
    // for the compiled definition type.
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    public void DefinitionRejectsBlankAliasTarget(string target)
    {
        // Arrange
        LogFieldDefinition[] fields = new[] { LogFieldDefinition.Token("method") };

        // Act
        ArgumentException exception = Assert.Throws<ArgumentException>(() => new LogEventDefinition(
            "logging.test.alias",
            LogLevel.Info,
            LogSubsystem.Logging,
            fields,
            aliasOf: target));

        // Assert
        Assert.Equal("aliasOf", exception.ParamName);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void DefinitionRejectsSelfAlias()
    {
        // Arrange
        LogFieldDefinition[] fields = new[] { LogFieldDefinition.Token("method") };

        // Act
        ArgumentException exception = Assert.Throws<ArgumentException>(() => new LogEventDefinition(
            "logging.test.alias",
            LogLevel.Info,
            LogSubsystem.Logging,
            fields,
            aliasOf: "logging.test.alias"));

        // Assert
        Assert.Contains("cannot alias itself", exception.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void CatalogRejectsUnknownAliasTarget()
    {
        // Arrange
        LogEventDefinition[] definitions = new[]
        {
            new LogEventDefinition("logging.test.a", LogLevel.Info, LogSubsystem.Logging, [], aliasOf: "logging.test.missing"),
        };

        // Act
        ArgumentException exception = Assert.Throws<ArgumentException>(() => new LogCatalog(definitions));

        // Assert
        Assert.Contains("unknown event", exception.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void CatalogRejectsChainedAliases()
    {
        // Arrange
        LogEventDefinition[] definitions = new[]
        {
            new LogEventDefinition("logging.test.a", LogLevel.Info, LogSubsystem.Logging, [], aliasOf: "logging.test.b"),
            new LogEventDefinition("logging.test.b", LogLevel.Info, LogSubsystem.Logging, [], aliasOf: "logging.test.c"),
            new LogEventDefinition("logging.test.c", LogLevel.Info, LogSubsystem.Logging, []),
        };

        // Act
        ArgumentException exception = Assert.Throws<ArgumentException>(() => new LogCatalog(definitions));

        // Assert
        Assert.Contains("itself an alias", exception.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test, table-driven over manifest alias errors.
    [Theory]
    [InlineData("\"alias_of\": \"\"", "aliasOf")]
    [InlineData("\"alias_of\": \"logging.test.base\"", null)]
    public void ManifestLoadAppliesAliasRules(string aliasProperty, string? expectedParam)
    {
        // Arrange
        var json = $$"""
            {
              "schema_version": 1,
              "events": [
                { "code": "logging.test.base", "default_level": "info", "subsystem": "logging", "fields": [] },
                { "code": "logging.test.legacy", {{aliasProperty}}, "default_level": "info", "subsystem": "logging", "fields": [] }
              ]
            }
            """;

        // Act
        Exception outcome = Record.Exception(() => LogCatalogJson.Load(json));

        // Assert
        if (expectedParam is null)
        {
            Assert.Null(outcome);
        }
        else
        {
            Assert.Equal(expectedParam, Assert.IsType<ArgumentException>(outcome).ParamName);
        }
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ManifestLoadRejectsUnknownSelfAndChainedAliases()
    {
        // Arrange
        string Manifest(string second) => $$"""
            {
              "schema_version": 1,
              "events": [
                { "code": "logging.test.a", "alias_of": "logging.test.b", "default_level": "info", "subsystem": "logging", "fields": [] },
                {{second}}
              ]
            }
            """;
        var unknown = Manifest("""{ "code": "logging.test.z", "default_level": "info", "subsystem": "logging", "fields": [] }""");
        var chained = Manifest("""{ "code": "logging.test.b", "alias_of": "logging.test.a", "default_level": "info", "subsystem": "logging", "fields": [] }""");
        var self = Manifest("""{ "code": "logging.test.b", "alias_of": "logging.test.b", "default_level": "info", "subsystem": "logging", "fields": [] }""");

        // Act
        var results = new[] { unknown, chained, self }
            .Select(json => Assert.Throws<ArgumentException>(() => LogCatalogJson.Load(json)).Message)
            .ToArray();

        // Assert
        Assert.Contains("unknown event", results[0], StringComparison.Ordinal);
        Assert.Contains("itself an alias", results[1], StringComparison.Ordinal);
        Assert.Contains("cannot alias itself", results[2], StringComparison.Ordinal);
    }

    [Fact]
    public void RecordJsonMatchesTheGoldenWireFixture()
    {
        // Arrange
        var path = Path.Combine(RepositoryRoot(), "spec/logging/golden-record.v1.json");
        var expected = File.ReadAllText(path).Trim();

        // Act
        var actual = LogRecordJson.SerializeToString(LoggingFixtures.CatalogRecord());

        // Assert
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void GoldenWireFixtureIsAdmittedByTheShippedCatalog()
    {
        // Arrange
        var path = Path.Combine(RepositoryRoot(), "spec/logging/golden-record.v1.json");
        LogRecord record = LogRecordJson.Deserialize(File.ReadAllText(path));
        var catalog = LogCatalog.CreateCore();

        // Act
        var admitted = catalog.TryGet(record.Event, out LogEventDefinition? definition)
            && definition.AcceptsFields(record.Attributes)
            && (record.ErrorCode is null || definition.AllowedErrors.Contains(record.ErrorCode))
            && definition.AllowsOutcome(record.Outcome);

        // Assert
        Assert.True(admitted, "the golden wire fixture is not admissible by the shipped catalog");
    }

    // Test kind: contract test. Reference hashes live in the record-level
    // pseudonym fields, so dispatch events expose only their method token and
    // no raw identifier or free-text attribute.
    [Fact]
    public void CatalogDispatchEventsModelOnlyTheMethodToken()
    {
        // Arrange
        var catalog = LogCatalog.CreateCore();
        LogEventDefinition command = catalog.Definitions.Single(
            definition => definition.Code == "engine.command.dispatch");
        LogEventDefinition query = catalog.Definitions.Single(
            definition => definition.Code == "engine.query.dispatch");
        LogEventDefinition action = catalog.Definitions.Single(
            definition => definition.Code == "engine.user.action");

        // Act
        var fields = new[]
        {
            string.Join(",", command.FieldRules.Keys.Order()),
            string.Join(",", query.FieldRules.Keys.Order()),
            string.Join(",", action.FieldRules.Keys.Order()),
        };

        // Assert
        Assert.Equal(["method", "method", "method"], fields);
    }

    // Test kind: contract test. Catalog v1.1 adds only the approved closed
    // events with closed origin values and no free-text or reference attrs.
    [Fact]
    public void CatalogV11AddsClosedApprovedEventsAndOriginAttrs()
    {
        // Arrange
        var catalog = LogCatalog.CreateCore();
        var approved = new[]
        {
            "plugin.rpc.call",
            "plugin.engine.lifecycle",
            "plugin.engine.rpc_failed",
            "plugin.started",
            "plugin.tick",
            "plugin.port.call",
            "ui.action.invoke",
            "ui.view.open",
            "ui.error",
            "logging.ingress.dropped",
        };

        // Act
        LogEventDefinition[] events = catalog.Definitions
            .Where(definition => approved.Contains(definition.Code, StringComparer.Ordinal))
            .ToArray();

        // Assert
        Assert.Equal(31, catalog.Definitions.Count);
        Assert.Equal(approved.Order(), events.Select(definition => definition.Code).Order());
        Assert.DoesNotContain(catalog.Definitions, definition => definition.Code.StartsWith("board.", StringComparison.Ordinal));
        Assert.Equal(LogLevel.Info, events.Single(def => def.Code == "plugin.rpc.call").DefaultLevel);
        Assert.Equal(LogLevel.Trace, events.Single(def => def.Code == "plugin.port.call").DefaultLevel);
        Assert.Equal(LogLevel.Error, events.Single(def => def.Code == "ui.error").DefaultLevel);
        Assert.Equal(LogSubsystem.Rpc, events.Single(def => def.Code == "plugin.rpc.call").Subsystem);
        Assert.Equal(LogSubsystem.Transport, events.Single(def => def.Code == "plugin.engine.lifecycle").Subsystem);
        Assert.Equal(LogSubsystem.Ui, events.Single(def => def.Code == "ui.action.invoke").Subsystem);
        Assert.Equal(LogSubsystem.Logging, events.Single(def => def.Code == "logging.ingress.dropped").Subsystem);
        Assert.All(events, definition =>
        {
            Assert.Empty(definition.AllowedErrors);
            Assert.Empty(definition.AllowedOutcomes);
            Assert.True(definition.FieldRules.TryGetValue("origin", out LogFieldDefinition? origin));
            Assert.Equal(LogValueKind.Text, origin!.Kind);
            Assert.Equal(
                ["gui", "plugin", "tui"],
                origin.AllowedValues.Order(StringComparer.Ordinal).ToArray());
            Assert.DoesNotContain("ws", definition.FieldRules.Keys);
            Assert.DoesNotContain("task", definition.FieldRules.Keys);
            Assert.DoesNotContain("session", definition.FieldRules.Keys);
            Assert.All(definition.FieldRules.Values, rule =>
                Assert.True(
                    rule.Kind != LogValueKind.Text
                    || rule.AllowedValues.Count > 0
                    || rule.MaxLength <= 64,
                    $"{definition.Code}.{rule.Name} must be a closed or bounded token field"));
        });
        LogEventDefinition dropped = events.Single(def => def.Code == "logging.ingress.dropped");
        Assert.Equal(0, dropped.FieldRules["count"].Minimum);
        Assert.Equal(
            [
                "engine_busy",
                "no_capability",
                "no_engine",
                "queue_full",
                "rejected",
                "store_unavailable",
                "transport_error",
            ],
            dropped.FieldRules["reason"].AllowedValues.Order(StringComparer.Ordinal).ToArray());
    }

    // Test kind: contract test. engine.loop.stall is a closed warn-level method
    // event with bounded decision fields and no session attribute; the session
    // reference stays in the record-level SessionRef field.
    [Fact]
    public void CatalogEngineLoopStallIsClosedAndCarriesNoSessionAttribute()
    {
        // Arrange
        var catalog = LogCatalog.CreateCore();

        // Act
        var found = catalog.TryGet("engine.loop.stall", out LogEventDefinition? definition);

        // Assert
        Assert.True(found);
        Assert.Equal(LogLevel.Warn, definition.DefaultLevel);
        Assert.Equal(LogSubsystem.Method, definition.Subsystem);
        Assert.Empty(definition.AllowedErrors);
        Assert.Empty(definition.AllowedOutcomes);
        Assert.Equal(
            ["action", "outcome", "silent_seconds", "state", "threshold_minutes"],
            definition.FieldRules.Keys.Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(
            ["outcome", "restart"],
            definition.FieldRules["action"].AllowedValues.Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(
            ["disabled", "idle", "stalled", "unknown", "watching"],
            definition.FieldRules["state"].AllowedValues.Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(
            ["already_replaced", "busy", "config-error", "failed", "no_session", "restarted"],
            definition.FieldRules["outcome"].AllowedValues.Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(LogValueKind.Number, definition.FieldRules["threshold_minutes"].Kind);
        Assert.Equal(0, definition.FieldRules["threshold_minutes"].Minimum);
        Assert.Equal(LogValueKind.Number, definition.FieldRules["silent_seconds"].Kind);
        Assert.Equal(0, definition.FieldRules["silent_seconds"].Minimum);
        Assert.DoesNotContain("session", definition.FieldRules.Keys);
        Assert.DoesNotContain("loop_session", definition.FieldRules.Keys);
    }

    // Test kind: contract test. The shared golden ingress fixture exercises
    // every approved catalog v1.1 event.
    [Fact]
    public void GoldenIngressBatchCoversEveryApprovedV11Event()
    {
        // Arrange
        var path = Path.Combine(RepositoryRoot(), "tests/OcFleet.Tests/golden-ingress-batch.v1.json");
        using var document = JsonDocument.Parse(File.ReadAllText(path));

        // Act
        var codes = document.RootElement
            .GetProperty("batches")
            .EnumerateArray()
            .SelectMany(batch => batch.GetProperty("records").EnumerateArray())
            .Select(record => record.GetProperty("event").GetString()!)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();

        // Assert
        Assert.Equal(
            [
                "logging.ingress.dropped",
                "plugin.engine.lifecycle",
                "plugin.engine.rpc_failed",
                "plugin.port.call",
                "plugin.rpc.call",
                "plugin.started",
                "plugin.tick",
                "ui.action.invoke",
                "ui.error",
                "ui.view.open",
            ],
            codes);
    }

    // Test kind: contract test. A closed text field rejects raw free-form text
    // even when the rest of the record is valid.
    [Fact]
    public void RecordValidationRejectsFreeTextInAClosedAttribute()
    {
        // Arrange
        var catalog = LogCatalog.CreateCore();
        LogRecord record = LoggingFixtures.CatalogRecord() with
        {
            Attributes = LogFields.From(
                ("count", LogValue.FromInteger(3)),
                ("reason", LogValue.FromText("raw task T-0001")),
                ("level", LogValue.FromText("warn"))),
        };

        // Act
        var valid = LogRecordValidator.IsValid(record, catalog);

        // Assert
        Assert.False(valid);
    }

    // Test kind: contract test. An unmodeled raw identifier attribute is
    // rejected by the catalog field allow-list.
    [Fact]
    public void RecordValidationRejectsAnUnmodeledRawIdentifierAttribute()
    {
        // Arrange
        var catalog = LogCatalog.CreateCore();
        LogRecord record = LoggingFixtures.CatalogRecord() with
        {
            Attributes = LogFields.From(
                ("count", LogValue.FromInteger(3)),
                ("reason", LogValue.FromText("queue_full")),
                ("level", LogValue.FromText("warn")),
                ("workspace", LogValue.FromText("/tmp/raw-workspace"))),
        };

        // Act
        var valid = LogRecordValidator.IsValid(record, catalog);

        // Assert
        Assert.False(valid);
    }

    public enum ManifestCase
    {
        EmptyJson,
        WrongSchemaVersion,
        MissingEvents,
        EmptyEvents,
        MissingFields,
        NullFields,
        MissingCode,
        MissingFieldName,
        TextWithoutAllowedValues,
        UnknownProperty,
        UnknownIntegerKind,
        UnknownKindName,
    }

    private static string MalformedManifest(ManifestCase manifestCase)
    {
        return manifestCase switch
        {
            ManifestCase.EmptyJson => "null",
            ManifestCase.WrongSchemaVersion => """
                { "schema_version": 2, "events": [] }
                """,
            ManifestCase.MissingEvents => """
                { "schema_version": 1 }
                """,
            ManifestCase.EmptyEvents => """
                { "schema_version": 1, "events": [] }
                """,
            ManifestCase.MissingFields =>
                """
                {
                  "schema_version": 1,
                  "events": [
                    { "code": "logging.test.missing", "default_level": "info", "subsystem": "logging" }
                  ]
                }
                """,
            ManifestCase.NullFields =>
                """
                {
                  "schema_version": 1,
                  "events": [
                    { "code": "logging.test.null", "default_level": "info", "subsystem": "logging", "fields": null }
                  ]
                }
                """,
            ManifestCase.MissingCode =>
                """
                {
                  "schema_version": 1,
                  "events": [
                    { "default_level": "info", "subsystem": "logging", "fields": [] }
                  ]
                }
                """,
            ManifestCase.MissingFieldName =>
                """
                {
                  "schema_version": 1,
                  "events": [
                    { "code": "logging.test.field", "default_level": "info", "subsystem": "logging", "fields": [ { "kind": "number" } ] }
                  ]
                }
                """,
            ManifestCase.TextWithoutAllowedValues =>
                """
                {
                  "schema_version": 1,
                  "events": [
                    {
                      "code": "logging.test.text",
                      "default_level": "info",
                      "subsystem": "logging",
                      "fields": [ { "name": "reason", "kind": "text" } ]
                    }
                  ]
                }
                """,
            ManifestCase.UnknownProperty =>
                """
                { "schema_version": 1, "events": [], "unexpected": true }
                """,
            ManifestCase.UnknownIntegerKind =>
                """
                {
                  "schema_version": 1,
                  "events": [
                    {
                      "code": "logging.test.kind",
                      "default_level": "info",
                      "subsystem": "logging",
                      "fields": [ { "name": "value", "kind": 99 } ]
                    }
                  ]
                }
                """,
            ManifestCase.UnknownKindName =>
                """
                {
                  "schema_version": 1,
                  "events": [
                    {
                      "code": "logging.test.kind",
                      "default_level": "info",
                      "subsystem": "logging",
                      "fields": [ { "name": "value", "kind": "symbol" } ]
                    }
                  ]
                }
                """,
            _ => throw new ArgumentOutOfRangeException(nameof(manifestCase)),
        };
    }

    private static LogCatalog LoadManifestFromStream(string path)
    {
        using FileStream stream = File.OpenRead(path);
        return LogCatalogJson.Load(stream);
    }

    private static bool CatalogsAreEquivalent(LogCatalog left, LogCatalog right)
    {
        if (left.Definitions.Count != right.Definitions.Count)
        {
            return false;
        }

        foreach (LogEventDefinition expected in right.Definitions)
        {
            if (!left.TryGet(expected.Code, out LogEventDefinition? actual)
                || !DefinitionsMatch(actual, expected))
            {
                return false;
            }
        }

        return true;
    }

    private static bool DefinitionsMatch(LogEventDefinition actual, LogEventDefinition expected)
    {
        return DefinitionMetadataMatches(actual, expected)
            && FieldRulesMatch(actual, expected);
    }

    private static bool DefinitionMetadataMatches(
        LogEventDefinition actual,
        LogEventDefinition expected)
    {
        return actual.AliasOf == expected.AliasOf
            && actual.DefaultLevel == expected.DefaultLevel
            && actual.Subsystem == expected.Subsystem
            && actual.AllowedErrors.SetEquals(expected.AllowedErrors)
            && actual.AllowedOutcomes.SetEquals(expected.AllowedOutcomes)
            && actual.FieldRules.Count == expected.FieldRules.Count;
    }

    private static bool FieldRulesMatch(LogEventDefinition actual, LogEventDefinition expected)
    {
        foreach (KeyValuePair<string, LogFieldDefinition> pair in expected.FieldRules)
        {
            if (!actual.FieldRules.TryGetValue(pair.Key, out LogFieldDefinition? rule)
                || rule.Name != pair.Value.Name
                || rule.Kind != pair.Value.Kind
                || rule.Minimum != pair.Value.Minimum
                || rule.Maximum != pair.Value.Maximum
                || rule.MaxLength != pair.Value.MaxLength
                || !rule.AllowedValues.SetEquals(pair.Value.AllowedValues))
            {
                return false;
            }
        }

        return true;
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "OcFleet.slnx")))
        {
            directory = directory.Parent;
        }

        if (directory is null)
        {
            throw new InvalidOperationException("could not locate the repository root");
        }

        return directory.FullName;
    }
}
