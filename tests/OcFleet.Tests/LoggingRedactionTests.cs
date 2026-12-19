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
        Assert.Equal("plain text", redactor.SanitizeText("plain text"));
        Assert.Throws<ArgumentNullException>(() => redactor.SanitizeText(null!));
    }

    [Fact]
    public void RedactorRecursesThroughArraysAndPreservesScalarKinds()
    {
        // Arrange
        var redactor = new FleetRedactor();
        var fields = LoggingFixtures.Fields(
            ("url", LogValue.FromArray(
                LogValue.FromText("https://example.com/x"),
                LogValue.FromArray(LogValue.FromText("secret=value")))),
            ("count", LogValue.FromInteger(3)),
            ("enabled", LogValue.FromBoolean(false)),
            ("empty", LogValue.FromArray()));

        // Act
        var sanitized = redactor.Sanitize(fields);

        // Assert
        var url = sanitized.Values["url"];
        Assert.Equal(LogValueKind.Array, url.Kind);
        Assert.Equal("[redacted]", url.Items![0].Text);
        Assert.Equal("secret=[redacted]", url.Items[1].Items![0].Text);
        Assert.Equal(3, sanitized.Values["count"].IntegerValue);
        Assert.False(sanitized.Values["enabled"].BooleanValue);
        Assert.Empty(sanitized.Values["empty"].Items!);
        Assert.Equal(["count", "empty", "enabled", "url"], sanitized.Values.Keys);
        Assert.Throws<ArgumentNullException>(() => redactor.Sanitize((LogFields)null!));
        Assert.Throws<ArgumentNullException>(() => redactor.Sanitize((LogValue)null!));
    }

    [Fact]
    public void RedactorLeavesShortSecretsAloneButStillRedactsSecretPairs()
    {
        // Arrange
        var redactor = new FleetRedactor();
        var text = "secret=short";

        // Act
        var sanitized = redactor.SanitizeText(text);

        // Assert
        Assert.Equal("secret=[redacted]", sanitized);
        Assert.Equal("nothing to redact", redactor.SanitizeText("nothing to redact"));
    }

    [Fact]
    public void DropCountersTrackEveryLevelAndReason()
    {
        // Arrange
        var counters = new LogDropCounters();

        // Act
        foreach (var level in Enum.GetValues<LogLevel>())
        {
            counters.Filtered(level, LogDropReason.BelowMinimumLevel);
            counters.Dropped(level, LogDropReason.QueueFull);
        }

        var telemetry = counters.Snapshot();

        // Assert
        Assert.Equal(Enum.GetValues<LogLevel>().Length, telemetry.TotalFiltered);
        Assert.Equal(Enum.GetValues<LogLevel>().Length, telemetry.TotalDropped);
        Assert.Equal(1, telemetry.Filtered(LogLevel.Info));
        Assert.Equal(Enum.GetValues<LogLevel>().Length, telemetry.Filtered(LogDropReason.BelowMinimumLevel));
        Assert.Equal(1, telemetry.Dropped(LogLevel.Warn));
        Assert.Equal(Enum.GetValues<LogLevel>().Length, telemetry.Dropped(LogDropReason.QueueFull));
    }
}
