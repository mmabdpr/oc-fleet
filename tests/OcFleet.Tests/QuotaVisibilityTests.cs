using System.Text.Json;
using OcFleet.Core;

namespace OcFleet.Tests;

public sealed class QuotaVisibilityTests
{
    [Fact]
    public void BoardStatusOmitsQuotaWhenNotProbed()
    {
        BoardStatus status = Status();

        Assert.Null(status.Quota);

        var json = JsonSerializer.Serialize(status, FleetJson.Options);
        Assert.DoesNotContain("\"quota\"", json, StringComparison.Ordinal);
    }

    [Fact]
    public void BoardStatusSerializesDegradedQuotaWhenPresent()
    {
        BoardStatus status = Status() with
        {
            Quota = new QuotaPlan
            {
                GeneratedAt = "2026-12-08T00:00:00Z",
                Degraded = true,
                Reason = "quota probe failed",
                ProbeOk = false,
                ProbeError = "probe unavailable",
                Cached = true,
            },
        };

        var json = JsonSerializer.Serialize(status, FleetJson.Options);
        using var document = JsonDocument.Parse(json);
        JsonElement quota = document.RootElement.GetProperty("quota");

        Assert.True(quota.GetProperty("degraded").GetBoolean());
        Assert.True(quota.GetProperty("cached").GetBoolean());
        Assert.Equal("quota probe failed", quota.GetProperty("reason").GetString());
        Assert.Equal("probe unavailable", quota.GetProperty("probe_error").GetString());
    }

    // Test kind: state-based unit test for serialized quota diagnostics.
    [Fact]
    public void BoardStatusSerializesQuotaModelDiagnosticsAndProbeAttempts()
    {
        // Arrange
        BoardStatus status = Status() with
        {
            Quota = new QuotaPlan
            {
                GeneratedAt = "2026-12-08T00:00:00Z",
                Degraded = true,
                Reason = "primary: claude_timeout",
                ProbeOk = true,
                ProbeAttempts = 2,
                ConfigErrors = ["quota_status_keys.primary 'primary' is missing"],
                Smart =
                [
                    new ReviewerChoice
                    {
                        Family = "primary",
                        Model = "primary-model",
                        Status = "unknown",
                        Rank = 1,
                        Error = "claude_timeout",
                        Warnings = ["slow window"],
                    },
                ],
            },
        };

        // Act
        var json = JsonSerializer.Serialize(status, FleetJson.Options);

        // Assert
        using var document = JsonDocument.Parse(json);
        JsonElement quota = document.RootElement.GetProperty("quota");
        Assert.Equal(2, quota.GetProperty("probe_attempts").GetInt32());
        Assert.Equal(
            "quota_status_keys.primary 'primary' is missing",
            Assert.Single(quota.GetProperty("config_errors").EnumerateArray()).GetString());
        JsonElement choice = Assert.Single(quota.GetProperty("smart").EnumerateArray());
        Assert.Equal("claude_timeout", choice.GetProperty("error").GetString());
        Assert.Equal("slow window", Assert.Single(choice.GetProperty("warnings").EnumerateArray()).GetString());
    }

    private static BoardStatus Status() => new()
    {
        Root = "/tmp/fleet",
        Counts = new StatusCounts(),
        Wip = new WipStatus(),
        GeneratedAt = "2026-12-08T00:00:00Z",
    };
}
