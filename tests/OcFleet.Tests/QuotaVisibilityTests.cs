using System.Text.Json;
using OcFleet.Core;

namespace OcFleet.Tests;

public sealed class QuotaVisibilityTests
{
    [Fact]
    public void BoardStatusOmitsQuotaWhenNotProbed()
    {
        var status = Status();

        Assert.Null(status.Quota);

        var json = JsonSerializer.Serialize(status, FleetJson.Options);
        Assert.DoesNotContain("\"quota\"", json, StringComparison.Ordinal);
    }

    [Fact]
    public void BoardStatusSerializesDegradedQuotaWhenPresent()
    {
        var status = Status() with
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
        var quota = document.RootElement.GetProperty("quota");

        Assert.True(quota.GetProperty("degraded").GetBoolean());
        Assert.True(quota.GetProperty("cached").GetBoolean());
        Assert.Equal("quota probe failed", quota.GetProperty("reason").GetString());
        Assert.Equal("probe unavailable", quota.GetProperty("probe_error").GetString());
    }

    private static BoardStatus Status() => new()
    {
        Root = "/tmp/fleet",
        Counts = new StatusCounts(),
        Wip = new WipStatus(),
        GeneratedAt = "2026-12-08T00:00:00Z",
    };
}
