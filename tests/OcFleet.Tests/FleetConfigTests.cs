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
        FleetException error = Assert.Throws<FleetException>(() => FleetConfig.Load(_root, TestFiles.FileSystem));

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
        FleetException error = Assert.Throws<FleetException>(() => FleetConfig.Load(_root, TestFiles.FileSystem));

        // Assert
        Assert.Equal("invalid_config", error.Code);
        Assert.Contains("owner_idle_grace_minutes", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DeprecatedIntegrateKeysLoadIntoTheIntegrationSettings()
    {
        // Arrange
        const string json = """{ "integrate_dir": ".fleet/merge", "integrate_test": "make test" }""";

        // Act
        var config = FleetConfig.Parse(json, "fleet.json", TestFiles.FileSystem);

        // Assert
        Assert.Equal(".fleet/merge", config.IntegrationDir);
        Assert.Equal("make test", config.IntegrationTest);
    }

    [Fact]
    public void DeprecatedIntegrateKeysMatchingTheCanonicalKeysAreAccepted()
    {
        // Arrange
        const string json = """{ "integration_dir": "a", "integrate_dir": "a", "integration_test": "t", "integrate_test": "t" }""";

        // Act
        var config = FleetConfig.Parse(json, "fleet.json", TestFiles.FileSystem);

        // Assert
        Assert.Equal("a", config.IntegrationDir);
        Assert.Equal("t", config.IntegrationTest);
    }

    [Fact]
    public void NullDeprecatedIntegrateDirKeepsTheDefault()
    {
        // Arrange
        const string json = """{ "integrate_dir": null }""";

        // Act
        var config = FleetConfig.Parse(json, "fleet.json", TestFiles.FileSystem);

        // Assert
        Assert.Equal(".fleet/integration", config.IntegrationDir);
    }

    [Theory]
    [InlineData("""{ "integration_dir": "a", "integrate_dir": "b" }""", "integrate_dir")]
    [InlineData("""{ "integration_test": "a", "integrate_test": "b" }""", "integrate_test")]
    public void ConflictingDeprecatedIntegrateKeyIsRejectedNamingBothKeys(string json, string aliasKey)
    {
        // Arrange
        var canonicalKey = aliasKey.Replace("integrate_", "integration_", StringComparison.Ordinal);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => FleetConfig.Parse(json, "fleet.json", TestFiles.FileSystem));

        // Assert
        Assert.Equal("invalid_config", error.Code);
        Assert.Contains(aliasKey, error.Message, StringComparison.Ordinal);
        Assert.Contains(canonicalKey, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void SaveWritesOnlyTheCanonicalIntegrationKeys()
    {
        // Arrange
        var config = FleetConfig.Parse("""{ "integrate_dir": "x", "integrate_test": "y" }""", "fleet.json", TestFiles.FileSystem);

        // Act
        config.Save(_root, TestFiles.FileSystem);

        // Assert
        var text = File.ReadAllText(Path.Combine(_root, ".fleet", "config.json"));
        Assert.DoesNotContain("integrate_", text, StringComparison.Ordinal);
        Assert.Contains("\"integration_dir\": \"x\"", text, StringComparison.Ordinal);
        Assert.Contains("\"integration_test\": \"y\"", text, StringComparison.Ordinal);
    }

    /// <summary>True external-boundary integration: a pre-alias config read from a real file.</summary>
    [Fact]
    public void PreAliasConfigFileLoadsUnchangedAndIsNotRewritten()
    {
        // Arrange
        var path = Path.Combine(_root, ".fleet", "config.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        const string json = """{ "base_branch": "dev", "base_ref": "origin/dev", "integration_dir": ".fleet/int", "integration_test": "make", "auto_promote_local": false }""";
        File.WriteAllText(path, json);

        // Act
        var config = FleetConfig.Load(_root, TestFiles.FileSystem);

        // Assert
        Assert.Equal("dev", config.BaseBranch);
        Assert.Equal("origin/dev", config.BaseRef);
        Assert.Equal(".fleet/int", config.IntegrationDir);
        Assert.Equal("make", config.IntegrationTest);
        Assert.False(config.AutoPromoteLocal);
        Assert.Equal(json, File.ReadAllText(path));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}
