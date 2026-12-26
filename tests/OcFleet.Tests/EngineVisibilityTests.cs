using System.Text.Json;
using OcFleet.Core;

namespace OcFleet.Tests;

public sealed class EngineVisibilityTests
{
    [Fact]
    public void BoardStatusOmitsEngineFieldsUntilPopulated()
    {
        BoardStatus status = Status();

        Assert.Null(status.EngineVersion);
        Assert.Null(status.EngineProtocol);

        var json = JsonSerializer.Serialize(status, FleetJson.Options);
        Assert.DoesNotContain("\"engine_version\"", json, StringComparison.Ordinal);
        Assert.DoesNotContain("\"engine_protocol\"", json, StringComparison.Ordinal);
    }

    [Fact]
    public void BoardStatusSerializesEngineVersionAndProtocol()
    {
        BoardStatus status = Status() with
        {
            EngineVersion = "0.8.0",
            EngineProtocol = 12,
        };

        var json = JsonSerializer.Serialize(status, FleetJson.Options);
        using var document = JsonDocument.Parse(json);
        Assert.Equal("0.8.0", document.RootElement.GetProperty("engine_version").GetString());
        Assert.Equal(12, document.RootElement.GetProperty("engine_protocol").GetInt32());
    }

    private static BoardStatus Status() => new()
    {
        Root = "/tmp/fleet",
        Counts = new StatusCounts(),
        Wip = new WipStatus(),
        GeneratedAt = "2026-12-08T00:00:00Z",
    };
}
