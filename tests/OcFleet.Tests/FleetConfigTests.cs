using OcFleet.Core;

namespace OcFleet.Tests;

public sealed class FleetConfigTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"fleet-config-{Guid.NewGuid():N}");

    public FleetConfigTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void MissingConfigUsesDefaultsWithoutModelIds()
    {
        var config = FleetConfig.Load(_root, TestFiles.FileSystem);

        Assert.False(config.ReviewModels.IsConfigured);
        Assert.Null(config.ReviewModels.Primary);
        Assert.Null(config.ReviewModels.Secondary);
        Assert.Null(config.ReviewModels.Fallback);
        Assert.NotNull(config.AgentModels);
        Assert.Null(config.AgentModels.Fleet);
        Assert.Equal("primary", config.QuotaStatusKeys.Primary);
        Assert.Equal("secondary", config.QuotaStatusKeys.Secondary);
    }

    [Fact]
    public void ConfigRoundTripsRoleAndAgentModelSettings()
    {
        var config = new FleetConfig
        {
            QuotaStatusKeys = new QuotaStatusKeys
            {
                Primary = "probe-primary",
                Secondary = "probe-secondary",
            },
            ReviewModels = new ReviewModels
            {
                Primary = "review-primary",
                Secondary = "review-secondary",
                Fallback = "review-fallback",
            },
            AgentModels = new AgentModels
            {
                Fleet = "agent-fleet",
                FleetLoop = "agent-loop",
                Worker = "agent-worker",
                Reviewer = "agent-reviewer",
                Verifier = "agent-verifier",
                Scout = "agent-scout",
            },
        };

        config.Save(_root, TestFiles.FileSystem);
        var loaded = FleetConfig.Load(_root, TestFiles.FileSystem);

        Assert.True(loaded.ReviewModels.IsConfigured);
        Assert.Equal("probe-primary", loaded.QuotaStatusKeys.Primary);
        Assert.Equal("probe-secondary", loaded.QuotaStatusKeys.Secondary);
        Assert.Equal("review-primary", loaded.ReviewModels.Primary);
        Assert.Equal("review-secondary", loaded.ReviewModels.Secondary);
        Assert.Equal("review-fallback", loaded.ReviewModels.Fallback);
        Assert.Equal("agent-fleet", loaded.AgentModels.Fleet);
        Assert.Equal("agent-loop", loaded.AgentModels.FleetLoop);
        Assert.Equal("agent-worker", loaded.AgentModels.Worker);
        Assert.Equal("agent-reviewer", loaded.AgentModels.Reviewer);
        Assert.Equal("agent-verifier", loaded.AgentModels.Verifier);
        Assert.Equal("agent-scout", loaded.AgentModels.Scout);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}
