using OcFleet.Core;

namespace OcFleet.Tests;

// Test kind: state-based unit test; the git repository is a real boundary and is created hermetically.
public sealed class FleetInitializerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"fleet-init-rules-{Guid.NewGuid():N}");

    public FleetInitializerTests()
    {
        Directory.CreateDirectory(_root);
        GitRunner.Ensure(_root, "init", "--initial-branch=main", "-q");
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private FleetRules Rules() => new(_root, TestClocks.Real(), TestFiles.FileSystem);

    private void Init(bool force = false) =>
        _ = FleetInitializer.Initialize(_root, TestClocks.Real(), new SystemGitProbe(), TestFiles.FileSystem, force: force);

    [Fact]
    public void FreshInitSeedsTheTestFirstRule()
    {
        // Arrange
        FleetRules rules = Rules();

        // Act
        Init();

        // Assert
        ProjectRule rule = Assert.Single(rules.List(), static r => r.Title.Contains("red/green", StringComparison.Ordinal));
        Assert.Equal("prevention", rule.Kind);
        Assert.Equal("must", rule.Severity);
        Assert.Contains("failing test (red)", rule.Text, StringComparison.Ordinal);
        Assert.Contains("passing (green)", rule.Text, StringComparison.Ordinal);
        Assert.Contains("tdd_enabled", rule.Text, StringComparison.Ordinal);
        Assert.Contains(".fleet/config.json", rule.Text, StringComparison.Ordinal);
    }

    // Test kind: contract test of the rule book fresh init publishes.
    [Fact]
    public void FreshInitSeedsARuleRequiringOutcomeBasedTestsMappedToEveryAcceptanceCriterion()
    {
        // Arrange
        FleetRules rules = Rules();

        // Act
        Init();

        // Assert
        ProjectRule rule = Assert.Single(rules.List(), static r => r.Title.Contains("red/green", StringComparison.Ordinal));
        Assert.Equal("prevention", rule.Kind);
        Assert.Equal("must", rule.Severity);
        Assert.Contains("black-box", rule.Text, StringComparison.Ordinal);
        Assert.Contains("outcome-based", rule.Text, StringComparison.Ordinal);
        Assert.Contains("observable public outcomes", rule.Text, StringComparison.Ordinal);
        Assert.Contains("Map every acceptance criterion to at least one test", rule.Text, StringComparison.Ordinal);
        Assert.Contains("fleet_tdd_map", rule.Text, StringComparison.Ordinal);
        Assert.Contains("fleet_tdd_revert", rule.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void FreshInitSeedsBothDefaultRules()
    {
        // Arrange
        FleetRules rules = Rules();

        // Act
        Init();

        // Assert
        Assert.Equal(2, rules.List().Count);
    }

    [Fact]
    public void ForcedReinitAfterFreshInitDoesNotDuplicateRules()
    {
        // Arrange
        Init();
        var before = Rules().List().Select(static r => r.Id).ToArray();

        // Act
        Init(force: true);

        // Assert
        Assert.Equal(before, Rules().List().Select(static r => r.Id).ToArray());
    }

    [Fact]
    public void ForcedReinitKeepsACustomOnlyRuleBook()
    {
        // Arrange
        Init();
        FleetRules rules = Rules();
        foreach (ProjectRule seeded in rules.List())
        {
            _ = rules.Archive(seeded.Id);
        }

        _ = rules.Add("Custom", "Custom text.");
        var before = rules.List(includeInactive: true).Select(static r => r.Id).ToArray();

        // Act
        Init(force: true);

        // Assert
        Assert.Equal(before, rules.List(includeInactive: true).Select(static r => r.Id).ToArray());
    }
}
