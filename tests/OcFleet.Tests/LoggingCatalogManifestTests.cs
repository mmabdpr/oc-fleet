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
        var manifest = LoadManifestFromStream(path);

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
        var manifest = LogCatalogJson.Load(File.ReadAllText(path));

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
        var catalog = LogCatalogJson.Load(json);

        // Assert
        Assert.True(catalog.TryGet("logging.test.defaults", out var definition));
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
        var exception = Assert.Throws<ArgumentNullException>(() => LogCatalogJson.Load((string)null!));

        // Assert
        Assert.Equal("json", exception.ParamName);
    }

    [Fact]
    public void CatalogManifestLoadRejectsNullStream()
    {
        // Act
        var exception = Assert.Throws<ArgumentNullException>(() => LogCatalogJson.Load((Stream)null!));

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
        var exception = Assert.Throws<ArgumentException>(() => LogCatalogJson.Load(json));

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
        var exception = Assert.Throws<JsonException>(() => LogCatalogJson.Load(json));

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
        var exception = Assert.Throws<ArgumentOutOfRangeException>(() => LogCatalogJson.Load(json));

        // Assert
        Assert.Equal("minimum", exception.ParamName);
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
        var record = LogRecordJson.Deserialize(File.ReadAllText(path));
        var catalog = LogCatalog.CreateCore();

        // Act
        var admitted = catalog.TryGet(record.Event, out var definition)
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
        var command = catalog.Definitions.Single(
            definition => definition.Code == "engine.command.dispatch");
        var query = catalog.Definitions.Single(
            definition => definition.Code == "engine.query.dispatch");
        var action = catalog.Definitions.Single(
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

    // Test kind: contract test. A closed text field rejects raw free-form text
    // even when the rest of the record is valid.
    [Fact]
    public void RecordValidationRejectsFreeTextInAClosedAttribute()
    {
        // Arrange
        var catalog = LogCatalog.CreateCore();
        var record = LoggingFixtures.CatalogRecord() with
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
        var record = LoggingFixtures.CatalogRecord() with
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
        using var stream = File.OpenRead(path);
        return LogCatalogJson.Load(stream);
    }

    private static bool CatalogsAreEquivalent(LogCatalog left, LogCatalog right)
    {
        if (left.Definitions.Count != right.Definitions.Count)
        {
            return false;
        }

        foreach (var expected in right.Definitions)
        {
            if (!left.TryGet(expected.Code, out var actual))
            {
                return false;
            }

            if (actual.DefaultLevel != expected.DefaultLevel
                || actual.Subsystem != expected.Subsystem
                || !actual.AllowedErrors.SetEquals(expected.AllowedErrors)
                || !actual.AllowedOutcomes.SetEquals(expected.AllowedOutcomes)
                || actual.FieldRules.Count != expected.FieldRules.Count)
            {
                return false;
            }

            foreach (var pair in expected.FieldRules)
            {
                if (!actual.FieldRules.TryGetValue(pair.Key, out var rule)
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
