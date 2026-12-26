using OcFleet.Core;

namespace OcFleet.Tests;

public sealed class RuleReviewTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"fleet-rule-review-{Guid.NewGuid():N}");

    public RuleReviewTests()
    {
        Directory.CreateDirectory(_root);
    }

    [Fact]
    public void ReviewBecomesDueAndCanBeMarkedReviewed()
    {
        var rules = new FleetRules(_root, TestClocks.Real(), TestFiles.FileSystem);
        rules.Add("Memory discipline", "Do not introduce unnecessary allocations.");
        var reviews = new FleetRuleReviews(_root, TestClocks.Real(), TestFiles.FileSystem);

        RuleReviewStatus initial = reviews.Status();
        Assert.True(initial.Due);
        Assert.Null(initial.LastReviewedAt);
        Assert.NotNull(initial.NextReviewAt);

        reviews.SetTask("T-0001");
        Assert.Equal("T-0001", reviews.Status().TaskId);

        RuleReviewStatus reviewed = reviews.MarkReviewed();
        Assert.False(reviewed.Due);
        Assert.NotNull(reviewed.LastReviewedAt);
        Assert.Null(reviewed.TaskId);

        RuleReviewStatus reloaded = new FleetRuleReviews(_root, TestClocks.Real(), TestFiles.FileSystem).Status();
        Assert.False(reloaded.Due);
        Assert.Equal(reviewed.NextReviewAt, reloaded.NextReviewAt);
    }

    [Fact]
    public void CorruptReviewFileFailsWithoutOverwriting()
    {
        var path = FleetRoot.RuleReviewsPath(_root);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "{broken");

        FleetException error = Assert.Throws<FleetException>(() => new FleetRuleReviews(_root, TestClocks.Real(), TestFiles.FileSystem).Status());
        Assert.Equal("invalid_rule_reviews", error.Code);
        Assert.Equal("{broken", File.ReadAllText(path));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}
