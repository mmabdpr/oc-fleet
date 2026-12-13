using System.Text.Json;
using OcFleet.Core;

namespace OcFleet.Tests;

public sealed class TickerTests
{
    [Fact]
    public void LeaseIsExclusiveAndCanBeReleased()
    {
        using var repo = new TestRepo();
        var ticker = new FleetTicker(repo.Root, TestClocks.Real(), TestFiles.FileSystem);

        Assert.True(ticker.Claim("first", 1));
        Assert.False(ticker.Claim("second", 2));
        Assert.False(ticker.Release("second"));

        Assert.True(ticker.Release("first"));
        Assert.True(ticker.Claim("second", 2));
    }

    [Fact]
    public void SameProcessCanTakeOverAfterPluginReload()
    {
        using var repo = new TestRepo();
        var ticker = new FleetTicker(repo.Root, TestClocks.Real(), TestFiles.FileSystem);

        Assert.True(ticker.Claim("old-plugin", 42));
        Assert.True(ticker.Claim("new-plugin", 42));
        Assert.False(ticker.Claim("other-process", 43));
        Assert.False(ticker.Release("old-plugin"));
        Assert.True(ticker.Release("new-plugin"));
    }

    [Fact]
    public void StaleLeaseCanBeClaimed()
    {
        using var repo = new TestRepo();
        Directory.CreateDirectory(FleetRoot.LoopDir(repo.Root));
        File.WriteAllText(
            FleetRoot.TickerPath(repo.Root),
            JsonSerializer.Serialize(new TickerLease
            {
                Owner = "stale",
                Pid = 1,
                Heartbeat = "2000-01-01T00:00:00Z",
            }, FleetJson.Options));

        var ticker = new FleetTicker(repo.Root, TestClocks.Real(), TestFiles.FileSystem);
        Assert.True(ticker.Claim("fresh", 2));
    }

    private sealed class TestRepo : IDisposable
    {
        public TestRepo()
        {
            Root = Path.Combine(
                Path.GetTempPath(),
                "oc-fleet-ticker-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
        }

        public string Root { get; }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Root, recursive: true);
            }
            catch (IOException)
            {
                // Best effort.
            }
        }
    }
}
