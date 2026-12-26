using OcFleet.Core;

namespace OcFleet.Tests;

public sealed class RuleTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "oc-fleet-rules-" + Guid.NewGuid().ToString("N"));

    public RuleTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void AddListScopeArchiveAndLinkPersist()
    {
        var rules = new FleetRules(_root, TestClocks.Real(), TestFiles.FileSystem);
        ProjectRule scoped = rules.Add(
            "No avoidable allocations",
            "Do not introduce unnecessary heap allocations in hot paths.",
            kind: "prevention",
            severity: "must",
            enforcement: "review",
            scope: ["src/**"],
            source: "bug",
            sourceTask: "T-0007");
        ProjectRule global = rules.Add(
            "Keep public APIs compatible",
            "Do not break existing callers.",
            kind: "policy",
            severity: "should",
            scope: []);

        Assert.Equal("R-0001", scoped.Id);
        Assert.Equal("R-0002", global.Id);
        Assert.True(File.Exists(FleetRoot.RulesPath(_root)));
        Assert.True(File.Exists(FleetRoot.RulesMarkdownPath(_root)));

        IReadOnlyList<ProjectRule> reloaded = new FleetRules(_root, TestClocks.Real(), TestFiles.FileSystem).List();
        Assert.Equal(2, reloaded.Count);
        Assert.Equal("R-0002", Assert.Single(new FleetRules(_root, TestClocks.Real(), TestFiles.FileSystem).List(touches: ["docs/readme.md"])).Id);
        Assert.Equal(2, new FleetRules(_root, TestClocks.Real(), TestFiles.FileSystem).List(touches: ["src/core/Board.cs"]).Count);

        ProjectRule updated = rules.Update(
            scoped.Id,
            new RuleUpdate
            {
                Severity = "should",
                PreventionTask = "T-0010",
            });
        Assert.Equal("should", updated.Severity);
        Assert.Equal("T-0010", updated.PreventionTask);

        var markdown = File.ReadAllText(FleetRoot.RulesMarkdownPath(_root));
        Assert.Contains("R-0001", markdown, StringComparison.Ordinal);
        Assert.Contains("Prevention task", markdown, StringComparison.Ordinal);
        Assert.Contains("src/**", markdown, StringComparison.Ordinal);

        _ = rules.Archive(global.Id);
        Assert.Single(rules.List());
        Assert.Equal(2, rules.List(includeInactive: true).Count);
    }

    [Fact]
    public void UpdatedDotDirectoryScopePersistsLiterally()
    {
        var rules = new FleetRules(_root, TestClocks.Real(), TestFiles.FileSystem);
        ProjectRule rule = rules.Add("Workflow hygiene", "Keep workflows tidy.", scope: ["docs/**"]);

        _ = rules.Update(rule.Id, new RuleUpdate { Scope = [".github/workflows/ci.yml", "./.fleet/config.json"] });

        Assert.Equal(
            [".fleet/config.json", ".github/workflows/ci.yml"],
            new FleetRules(_root, TestClocks.Real(), TestFiles.FileSystem).Get(rule.Id).Scope);
    }

    [Theory]
    [InlineData(".github/workflows/ci.yml", 1)]
    [InlineData("./.github/workflows/ci.yml", 1)]
    [InlineData("github/workflows/ci.yml", 0)]
    public void PersistedDotDirectoryScopeMatchesOnlyDottedTouches(string touch, int expected)
    {
        var seeded = new FleetRules(_root, TestClocks.Real(), TestFiles.FileSystem);
        _ = seeded.Add("Workflow hygiene", "Keep workflows tidy.", scope: [".github/workflows/ci.yml"]);
        var fresh = new FleetRules(_root, TestClocks.Real(), TestFiles.FileSystem);

        IReadOnlyList<ProjectRule> matches = fresh.List(touches: [touch]);

        Assert.Equal(expected, matches.Count);
    }

    [Fact]
    public void CorruptRuleFileFailsWithoutOverwriting()
    {
        Directory.CreateDirectory(Path.Combine(_root, FleetRoot.FleetDir));
        var path = FleetRoot.RulesPath(_root);
        File.WriteAllText(path, "{not-json");

        FleetException error = Assert.Throws<FleetException>(() => new FleetRules(_root, TestClocks.Real(), TestFiles.FileSystem).List());
        Assert.Equal("invalid_rules", error.Code);
        Assert.Equal("{not-json", File.ReadAllText(path));
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // Best effort cleanup.
        }
        catch (UnauthorizedAccessException)
        {
            // Best effort cleanup.
        }
    }
}
