using OcFleet.Core.Logging;
using OcFleet.Diagnostics;

namespace OcFleet.Tests;

/// <summary>State-based unit and contract tests for redaction and telemetry adapters.</summary>
public sealed class LoggingRedactionTests
{
    [Fact]
    public void RedactorScrubsSecretUrlsAndAbsolutePaths()
    {
        // Arrange
        var redactor = new FleetRedactor();
        var secret = "ghp_" + new string('a', 30);
        var text = $"token={secret} Bearer abcdefgh https://example.com/private /home/example/secret";

        // Act
        var sanitized = redactor.SanitizeText(text);

        // Assert
        Assert.DoesNotContain(secret, sanitized, StringComparison.Ordinal);
        Assert.DoesNotContain("https://", sanitized, StringComparison.Ordinal);
        Assert.DoesNotContain("/home/example", sanitized, StringComparison.Ordinal);
        Assert.Contains("token=[redacted]", sanitized, StringComparison.Ordinal);
        Assert.Contains("[redacted]", sanitized, StringComparison.Ordinal);
    }

    [Fact]
    public void RedactorRecursesThroughArraysAndPreservesScalarKinds()
    {
        // Arrange
        var redactor = new FleetRedactor();
        LogFields fields = LoggingFixtures.Fields(
            ("url", LogValue.FromArray(
                LogValue.FromText("https://example.com/x"),
                LogValue.FromArray(LogValue.FromText("secret=value")))),
            ("count", LogValue.FromInteger(3)),
            ("enabled", LogValue.FromBoolean(false)),
            ("empty", LogValue.FromArray()));

        // Act
        LogFields sanitized = redactor.Sanitize(fields);

        // Assert
        LogValue url = sanitized.Values["url"];
        Assert.Equal(LogValueKind.Array, url.Kind);
        Assert.Equal("[redacted]", url.Items![0].Text);
        Assert.Equal("secret=[redacted]", url.Items[1].Items![0].Text);
        Assert.Equal(3, sanitized.Values["count"].IntegerValue);
        Assert.False(sanitized.Values["enabled"].BooleanValue);
        Assert.Empty(sanitized.Values["empty"].Items!);
        Assert.Equal(["count", "empty", "enabled", "url"], sanitized.Values.Keys);
    }

    [Fact]
    public void RedactorLeavesShortSecretsAloneButStillRedactsSecretPairs()
    {
        // Arrange
        var redactor = new FleetRedactor();
        const string text = "secret=short";

        // Act
        var sanitized = redactor.SanitizeText(text);

        // Assert
        Assert.Equal("secret=[redacted]", sanitized);
    }

    [Fact]
    public void RedactorLeavesPlainTextAlone()
    {
        // Arrange
        var redactor = new FleetRedactor();

        // Act
        var sanitized = redactor.SanitizeText("nothing to redact");

        // Assert
        Assert.Equal("nothing to redact", sanitized);
    }

    [Fact]
    public void RedactorRejectsNullText()
    {
        // Arrange
        var redactor = new FleetRedactor();

        // Act / Assert
        Assert.Throws<ArgumentNullException>(() => redactor.SanitizeText(null!));
    }

    [Fact]
    public void RedactorRejectsNullFields()
    {
        // Arrange
        var redactor = new FleetRedactor();

        // Act / Assert
        Assert.Throws<ArgumentNullException>(() => redactor.Sanitize((LogFields)null!));
    }

    [Fact]
    public void RedactorRejectsNullValue()
    {
        // Arrange
        var redactor = new FleetRedactor();

        // Act / Assert
        Assert.Throws<ArgumentNullException>(() => redactor.Sanitize((LogValue)null!));
    }

    [Fact]
    public void RedactorLeavesSafeValuesReferenceIdentical()
    {
        // Arrange
        var redactor = new FleetRedactor();
        var safeText = LogValue.FromText("plain");
        var safeArray = LogValue.FromArray(LogValue.FromInteger(1), LogValue.FromText("plain"));
        LogFields fields = LoggingFixtures.Fields(
            ("text", safeText),
            ("items", safeArray),
            ("count", LogValue.FromInteger(3)));

        // Act
        LogFields sanitized = redactor.Sanitize(fields);

        // Assert
        Assert.Same(fields, sanitized);
        Assert.Same(safeText, sanitized.Values["text"]);
        Assert.Same(safeArray, sanitized.Values["items"]);
    }

    [Fact]
    public void RedactorCopiesSafeItemsBeforeAChangedArrayItem()
    {
        // Arrange
        var redactor = new FleetRedactor();
        var safe = LogValue.FromText("plain");
        var unsafeValue = LogValue.FromText("https://example.com/x");
        var value = LogValue.FromArray(safe, unsafeValue);

        // Act
        LogValue sanitized = redactor.Sanitize(value);

        // Assert
        Assert.Equal("plain", sanitized.Items![0].Text);
        Assert.Equal("[redacted]", sanitized.Items[1].Text);
    }

    [Fact]
    public void RedactorBoundsExpandingSecretPairReplacements()
    {
        // Arrange
        var redactor = new FleetRedactor();
        var text = string.Join(' ', Enumerable.Repeat("secret=x", 44));

        // Act
        var sanitized = redactor.SanitizeText(text);

        // Assert
        Assert.Equal("[redacted]", sanitized);
        Assert.True(sanitized.Length <= LogLimits.TextMaxLength);
    }

    [Fact]
    public void RedactorScrubsAuthorizationSchemes()
    {
        // Arrange
        var redactor = new FleetRedactor();

        // Act
        var sanitized = redactor.SanitizeText("Authorization: Basic dXNlcjpwYXNz");

        // Assert
        Assert.Equal("Authorization=[redacted]", sanitized);
        Assert.DoesNotContain("dXNlcjpwYXNz", sanitized, StringComparison.Ordinal);
    }

    [Fact]
    public void RedactorScrubsFileUncRelativePathsAndTokenShapes()
    {
        // Arrange
        var redactor = new FleetRedactor();
        var corpus = new[]
        {
            "file://server/share/private.log",
            @"\\server\share\private.log",
            "src/private/file.cs",
            "AKIAABCDEFGHIJKLMNOP",
            "xoxb-1234567890-abcdefghij",
            "npm_1234567890abcdefghij",
            "sk_live_1234567890abcdef",
            "eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.signature123",
        };

        // Act
        var sanitized = corpus.Select(redactor.SanitizeText).ToArray();

        // Assert
        Assert.All(sanitized, value => Assert.Contains("[redacted]", value, StringComparison.Ordinal));
        Assert.All(sanitized, value => Assert.True(value.Length <= LogLimits.TextMaxLength));
        Assert.DoesNotContain(sanitized, value => value.Contains("private.log", StringComparison.Ordinal));
        Assert.DoesNotContain(sanitized, value => value.Contains("AKIA", StringComparison.Ordinal));
        Assert.DoesNotContain(sanitized, value => value.Contains("xoxb", StringComparison.Ordinal));
        Assert.DoesNotContain(sanitized, value => value.Contains("npm_", StringComparison.Ordinal));
        Assert.DoesNotContain(sanitized, value => value.Contains("sk_live", StringComparison.Ordinal));
        Assert.DoesNotContain(sanitized, value => value.Contains("eyJ", StringComparison.Ordinal));
    }

    // Test kind: contract test. Raw workspace, task, and session identifiers
    // are rejected wherever the record schema expects a 32-hex pseudonym.
    [Theory]
    [InlineData("workspace", "/tmp/raw-workspace")]
    [InlineData("task", "T-0001")]
    [InlineData("session", "session-raw")]
    public void RecordValidationRejectsRawReferenceIdentifiers(string kind, string raw)
    {
        // Arrange
        var catalog = LogCatalog.CreateCore();
        LogRecord record = LoggingFixtures.CatalogRecord();
        record = kind switch
        {
            "workspace" => record with { WorkspaceRef = raw },
            "task" => record with { TaskRef = raw },
            _ => record with { SessionRef = raw },
        };

        // Act
        var valid = LogRecordValidator.IsValid(record, catalog);

        // Assert
        Assert.False(valid);
    }

    [Fact]
    public void DropCountersTrackEveryLevelAndReason()
    {
        // Arrange
        var counters = new LogDropCounters();

        // Act
        foreach (LogLevel level in Enum.GetValues<LogLevel>())
        {
            counters.Filtered(level, LogDropReason.BelowMinimumLevel);
            counters.Dropped(level, LogDropReason.QueueFull);
        }

        LogDropTelemetry telemetry = counters.Snapshot();

        // Assert
        Assert.Equal(Enum.GetValues<LogLevel>().Length, telemetry.TotalFiltered);
        Assert.Equal(Enum.GetValues<LogLevel>().Length, telemetry.TotalDropped);
        Assert.Equal(1, telemetry.Filtered(LogLevel.Info));
        Assert.Equal(Enum.GetValues<LogLevel>().Length, telemetry.Filtered(LogDropReason.BelowMinimumLevel));
        Assert.Equal(1, telemetry.Dropped(LogLevel.Warn));
        Assert.Equal(Enum.GetValues<LogLevel>().Length, telemetry.Dropped(LogDropReason.QueueFull));
    }
}
