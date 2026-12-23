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
                Fleet = "provider-a/fleet-agent",
                FleetLoop = "provider-a/loop-agent",
                Worker = "provider-a/worker-agent",
                Reviewer = "provider-a/reviewer-agent",
                Verifier = "provider-a/verifier-agent",
                Scout = "provider-a/scout-agent",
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
        Assert.Equal("provider-a/fleet-agent", loaded.AgentModels.Fleet);
        Assert.Equal("provider-a/loop-agent", loaded.AgentModels.FleetLoop);
        Assert.Equal("provider-a/worker-agent", loaded.AgentModels.Worker);
        Assert.Equal("provider-a/reviewer-agent", loaded.AgentModels.Reviewer);
        Assert.Equal("provider-a/verifier-agent", loaded.AgentModels.Verifier);
        Assert.Equal("provider-a/scout-agent", loaded.AgentModels.Scout);
    }

    [Fact]
    public void AgentModelValidationAcceptsProviderModelVariants()
    {
        // Arrange
        var config = new FleetConfig
        {
            AgentModels = new AgentModels { FleetLoop = "provider-a/group/loop-agent#fast" },
        };

        // Act
        config.Save(_root, TestFiles.FileSystem);
        var loaded = FleetConfig.Load(_root, TestFiles.FileSystem);

        // Assert
        Assert.Equal("provider-a/group/loop-agent#fast", loaded.AgentModels.FleetLoop);
    }

    [Fact]
    public void LoadRestoresDefaultsForANullDeliveryBodySection()
    {
        // Arrange
        var config = new FleetConfig { DeliveryBody = null! };
        config.Save(_root, TestFiles.FileSystem);

        // Act
        var loaded = FleetConfig.Load(_root, TestFiles.FileSystem);

        // Assert
        Assert.True(loaded.DeliveryBody.Enabled);
        Assert.Empty(loaded.DeliveryBody.PlaceholderPatterns);
        Assert.Empty(loaded.DeliveryBody.PathPatterns);
    }

    [Fact]
    public void LoadRestoresEmptyListsForNullDeliveryBodyPatterns()
    {
        // Arrange
        var config = new FleetConfig
        {
            DeliveryBody = new DeliveryBodyConfig { PlaceholderPatterns = null!, PathPatterns = null! },
        };
        config.Save(_root, TestFiles.FileSystem);

        // Act
        var loaded = FleetConfig.Load(_root, TestFiles.FileSystem);

        // Assert
        Assert.Empty(loaded.DeliveryBody.PlaceholderPatterns);
        Assert.Empty(loaded.DeliveryBody.PathPatterns);
    }

    [Theory]
    [InlineData("")]
    [InlineData("provider-a/model b")]
    [InlineData("provider-a/model#")]
    [InlineData("model-without-provider")]
    [InlineData("/model")]
    [InlineData("provider-a/")]
    public void ConfigRejectsMalformedAgentModelReferences(string value)
    {
        // Arrange
        var config = new FleetConfig
        {
            AgentModels = new AgentModels { Worker = value },
        };
        config.Save(_root, TestFiles.FileSystem);

        // Act
        var error = Assert.Throws<FleetException>(() => FleetConfig.Load(_root, TestFiles.FileSystem));

        // Assert
        Assert.Equal("invalid_config", error.Code);
        Assert.Contains("agent_models.worker", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void ConfigRejectsAnOwnerIdleGraceBelowOneMinute(int minutes)
    {
        // Arrange
        new FleetConfig { OwnerIdleGraceMinutes = minutes }.Save(_root, TestFiles.FileSystem);

        // Act
        var error = Assert.Throws<FleetException>(() => FleetConfig.Load(_root, TestFiles.FileSystem));

        // Assert
        Assert.Equal("invalid_config", error.Code);
        Assert.Contains("owner_idle_grace_minutes", error.Message, StringComparison.Ordinal);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}
