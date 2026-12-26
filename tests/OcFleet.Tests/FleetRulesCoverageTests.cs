using System.Text.Json;
using OcFleet.Core;

namespace OcFleet.Tests;

public sealed class FleetRulesCoverageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"fleet-rules-coverage-{Guid.NewGuid():N}");

    public FleetRulesCoverageTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void GetNormalizesIdsAndRejectsMissingRules()
    {
        var rules = new FleetRules(_root, TestClocks.Real(), TestFiles.FileSystem);
        ProjectRule rule = rules.Add("Keep tests deterministic", "Tests must not depend on wall-clock time.");

        Assert.Equal(rule.Id, rules.Get(rule.Id).Id);
        Assert.Equal(rule.Id, rules.Get("  r-0001  ").Id);
        Assert.Equal(rule.Id, rules.Get("0001").Id);

        FleetException invalid = Assert.Throws<FleetException>(() => rules.Get("  "));
        Assert.Equal("invalid_rule", invalid.Code);

        FleetException missing = Assert.Throws<FleetException>(() => rules.Get("R-0999"));
        Assert.Equal("rule_not_found", missing.Code);

        FleetException empty = Assert.Throws<FleetException>(() => rules.Get("R-X"));
        Assert.Equal("rule_not_found", empty.Code);
    }

    [Fact]
    public void LoadRepairsNextIdAndRejectsEmptyDocuments()
    {
        var path = FleetRoot.RulesPath(_root);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(
            path,
            """
            {
              // comments and trailing commas are accepted
              "schema": 1,
              "next_id": 0,
              "rules": [
                { "id": "R-0007", "title": "Seven", "text": "seven", "created_at": "x", "updated_at": "x" },
                { "id": "not-a-rule", "title": "Bad id", "text": "bad", "created_at": "x", "updated_at": "x" },
              ],
            }
            """);

        ProjectRule added = new FleetRules(_root, TestClocks.Real(), TestFiles.FileSystem).Add("Eight", "eight");
        Assert.Equal("R-0008", added.Id);

        File.WriteAllText(path, "null");
        FleetException empty = Assert.Throws<FleetException>(() => new FleetRules(_root, TestClocks.Real(), TestFiles.FileSystem).Load());
        Assert.Equal("invalid_rules", empty.Code);
    }

    [Fact]
    public void AddAppliesDefaultsAndBlankNormalization()
    {
        var rules = new FleetRules(_root, TestClocks.Real(), TestFiles.FileSystem);
        ProjectRule rule = rules.Add(
            "  Trim me  ",
            "  Body  ",
            check: "  dotnet test  ",
            sourceTask: "  ",
            preventionTask: "  ");

        Assert.Equal("Trim me", rule.Title);
        Assert.Equal("Body", rule.Text);
        Assert.Equal("requirement", rule.Kind);
        Assert.Equal("must", rule.Severity);
        Assert.Equal("review", rule.Enforcement);
        Assert.Equal("dotnet test", rule.Check);
        Assert.Empty(rule.Scope);
        Assert.Equal("user", rule.Source);
        Assert.Null(rule.SourceTask);
        Assert.Null(rule.PreventionTask);
        Assert.True(rule.Active);
        Assert.Equal(FleetTime.Format(DateTimeOffset.UtcNow)[..10], rule.CreatedAt[..10]);

        ProjectRule detailed = rules.Add(
            "Complete",
            "All fields set",
            kind: " Policy ",
            severity: " SHOULD ",
            enforcement: "COMMAND",
            check: "gate",
            scope: ["./src//", " docs/readme.md "],
            source: "Agent",
            sourceTask: "t-1",
            preventionTask: "t-2");
        Assert.Equal("policy", detailed.Kind);
        Assert.Equal("should", detailed.Severity);
        Assert.Equal("command", detailed.Enforcement);
        Assert.Equal(["docs/readme.md", "src//"], detailed.Scope);
        Assert.Equal("agent", detailed.Source);
        Assert.Equal("t-1", detailed.SourceTask);
        Assert.Equal("t-2", detailed.PreventionTask);
    }

    [Fact]
    public void AddRejectsInvalidFields()
    {
        var rules = new FleetRules(_root, TestClocks.Real(), TestFiles.FileSystem);

        AssertValidation(() => rules.Add(" ", "text"));
        AssertValidation(() => rules.Add("title", " "));
        AssertValidation(() => rules.Add("title", "text", kind: "unknown"));
        AssertValidation(() => rules.Add("title", "text", severity: "unknown"));
        AssertValidation(() => rules.Add("title", "text", enforcement: "unknown"));
        AssertValidation(() => rules.Add("title", "text", source: "unknown"));
    }

    [Fact]
    public void KindSetEqualsTheKindsOfferedByTheUserInterfaces()
    {
        // Arrange: shared literal, mirrored by the plugin option-set tests.
        var rules = new FleetRules(_root, TestClocks.Real(), TestFiles.FileSystem);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => rules.Add("title", "text", kind: "unknown"));

        // Assert
        Assert.Equal("kind must be one of policy, requirement, convention, prevention", error.Message);
    }

    [Theory]
    [InlineData("forbidden", "policy")]
    [InlineData(" Forbidden ", "policy")]
    [InlineData("requirement", "requirement")]
    [InlineData("policy", "policy")]
    [InlineData("convention", "convention")]
    [InlineData("prevention", "prevention")]
    public void AddStoresOnlyEngineKinds(string submitted, string stored)
    {
        // Arrange
        var rules = new FleetRules(_root, TestClocks.Real(), TestFiles.FileSystem);

        // Act
        ProjectRule rule = rules.Add("title", "text", kind: submitted);

        // Assert
        Assert.Equal(stored, rule.Kind);
        Assert.Equal(stored, rules.Get(rule.Id).Kind);
    }

    [Fact]
    public void UpdateMapsLegacyForbiddenKindToPolicy()
    {
        // Arrange
        var rules = new FleetRules(_root, TestClocks.Real(), TestFiles.FileSystem);
        ProjectRule rule = rules.Add("title", "text");

        // Act
        ProjectRule updated = rules.Update(rule.Id, new RuleUpdate { Kind = "forbidden" });

        // Assert
        Assert.Equal("policy", updated.Kind);
    }

    [Fact]
    public void ReadingStoredForbiddenRuleProjectsPolicyAndRecordsNoWrites()
    {
        // Arrange
        var path = FleetRoot.RulesPath(_root);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        const string legacy = """
            { "schema": 1, "next_id": 3, "rules": [
              { "id": "R-0001", "title": "Old", "text": "old", "kind": "forbidden", "created_at": "x", "updated_at": "x" },
              { "id": "R-0002", "title": "New", "text": "new", "kind": "convention", "created_at": "x", "updated_at": "x" } ] }
            """;
        File.WriteAllText(path, legacy);
        var files = new RecordingFileSystem();
        var rules = new FleetRules(_root, TestClocks.Real(), files);

        // Act
        IReadOnlyList<ProjectRule> listed = rules.List(includeInactive: true);

        // Assert
        Assert.Equal(["policy", "convention"], listed.Select(rule => rule.Kind).ToArray());
        Assert.DoesNotContain(files.Calls, call => call.StartsWith("write", StringComparison.Ordinal)
            || call.StartsWith("move", StringComparison.Ordinal)
            || call.StartsWith("lock", StringComparison.Ordinal));
        Assert.Equal(legacy, File.ReadAllText(path));
    }

    [Fact]
    public void UpdatePatchesEveryFieldAndCanClearOptionalValues()
    {
        var rules = new FleetRules(_root, TestClocks.Real(), TestFiles.FileSystem);
        ProjectRule rule = rules.Add("Original", "Original text");

        ProjectRule updated = rules.Update(
            "0001",
            new RuleUpdate
            {
                Title = " Updated ",
                Text = " Updated text ",
                Kind = "Convention",
                Severity = "Should",
                Enforcement = "Manual",
                Check = " Gate ",
                Scope = ["./src//"],
                PreventionTask = " T-9 ",
                Active = false,
            });

        Assert.Equal("Updated", updated.Title);
        Assert.Equal("Updated text", updated.Text);
        Assert.Equal("convention", updated.Kind);
        Assert.Equal("should", updated.Severity);
        Assert.Equal("manual", updated.Enforcement);
        Assert.Equal("Gate", updated.Check);
        Assert.Equal(["src//"], updated.Scope);
        Assert.Equal("T-9", updated.PreventionTask);
        Assert.False(updated.Active);

        ProjectRule cleared = rules.Update(
            rule.Id,
            new RuleUpdate
            {
                Check = " ",
                Scope = [],
                PreventionTask = "  ",
                Active = true,
            });

        Assert.Null(cleared.Check);
        Assert.Empty(cleared.Scope);
        Assert.Null(cleared.PreventionTask);
        Assert.True(cleared.Active);

        ProjectRule unchanged = rules.Update(rule.Id, new RuleUpdate());
        Assert.Equal(updated.Title, unchanged.Title);
        Assert.Equal(updated.Text, unchanged.Text);
        Assert.Equal(updated.Kind, unchanged.Kind);
        Assert.Equal(updated.Severity, unchanged.Severity);
        Assert.Equal(updated.Enforcement, unchanged.Enforcement);
        Assert.Equal(updated.Source, unchanged.Source);
    }

    [Fact]
    public void UpdateRejectsInvalidFieldsAndMissingRules()
    {
        var rules = new FleetRules(_root, TestClocks.Real(), TestFiles.FileSystem);
        ProjectRule rule = rules.Add("Original", "Original text");

        AssertValidation(() => rules.Update(rule.Id, new RuleUpdate { Title = " " }));
        AssertValidation(() => rules.Update(rule.Id, new RuleUpdate { Text = " " }));
        AssertValidation(() => rules.Update(rule.Id, new RuleUpdate { Kind = "unknown" }));
        AssertValidation(() => rules.Update(rule.Id, new RuleUpdate { Severity = "unknown" }));
        AssertValidation(() => rules.Update(rule.Id, new RuleUpdate { Enforcement = "unknown" }));

        FleetException missing = Assert.Throws<FleetException>(() => rules.Update("R-0999", new RuleUpdate()));
        Assert.Equal("rule_not_found", missing.Code);
    }

    [Fact]
    public void ListFiltersArchivedRulesAndScope()
    {
        var rules = new FleetRules(_root, TestClocks.Real(), TestFiles.FileSystem);
        ProjectRule scoped = rules.Add("Scoped", "Scoped text", scope: ["src/**"]);
        ProjectRule global = rules.Add("Global", "Global text");
        ProjectRule archived = rules.Add("Archived", "Archived text");

        _ = rules.Archive(archived.Id);

        Assert.Equal(new[] { scoped.Id, global.Id }, rules.List().Select(rule => rule.Id));
        Assert.Equal(
            new[] { scoped.Id, global.Id, archived.Id },
            rules.List(includeInactive: true).Select(rule => rule.Id));
        Assert.Equal(
            new[] { scoped.Id, global.Id },
            rules.List(touches: ["src/core/file.cs"]).Select(rule => rule.Id));
        Assert.Equal(new[] { global.Id }, rules.List(touches: ["docs/readme.md"]).Select(rule => rule.Id));
        Assert.Equal(new[] { scoped.Id, global.Id }, rules.List(touches: []).Select(rule => rule.Id));
    }

    [Fact]
    public void RenderMarkdownCoversEveryOptionalSection()
    {
        var rules = new FleetRules(_root, TestClocks.Real(), TestFiles.FileSystem);
        Assert.Contains("_No project rules yet._", rules.RenderMarkdown([]), StringComparison.Ordinal);

        ProjectRule scoped = rules.Add(
            "Scoped rule",
            "Scoped body",
            kind: "prevention",
            severity: "must",
            enforcement: "review",
            check: "dotnet test",
            scope: ["src/**"],
            source: "bug",
            sourceTask: "T-1",
            preventionTask: "T-2");
        ProjectRule global = rules.Add(
            "Global rule",
            "Global body",
            kind: "policy",
            severity: "should",
            enforcement: "manual");
        _ = rules.Archive(global.Id);

        var markdown = rules.RenderMarkdown();
        Assert.Contains("## Must", markdown, StringComparison.Ordinal);
        Assert.Contains("## Should", markdown, StringComparison.Ordinal);
        Assert.Contains("### R-0001 — Scoped rule", markdown, StringComparison.Ordinal);
        Assert.Contains("### R-0002 — Global rule (archived)", markdown, StringComparison.Ordinal);
        Assert.Contains("- Scope: `src/**`", markdown, StringComparison.Ordinal);
        Assert.Contains("- Scope: whole repository", markdown, StringComparison.Ordinal);
        Assert.Contains("- Check: `dotnet test`", markdown, StringComparison.Ordinal);
        Assert.Contains("- Source task: `T-1`", markdown, StringComparison.Ordinal);
        Assert.Contains("- Prevention task: `T-2`", markdown, StringComparison.Ordinal);

        var explicitRules = rules.RenderMarkdown([scoped]);
        Assert.DoesNotContain("Global rule", explicitRules, StringComparison.Ordinal);
    }

    [Fact]
    public void ConcurrentSaveFailsWithIOExceptionInsteadOfCorruptingRules()
    {
        var rules = new FleetRules(_root, TestClocks.Real(), TestFiles.FileSystem);
        var lockPath = Path.Combine(_root, FleetRoot.FleetDir, "rules.lock");
        Directory.CreateDirectory(Path.GetDirectoryName(lockPath)!);

        using (var held = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.ThrowsAny<IOException>(() => rules.Add("Blocked", "cannot save"));
        }

        Assert.False(File.Exists(FleetRoot.RulesPath(_root)));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static void AssertValidation(Action action)
    {
        FleetException error = Assert.Throws<FleetException>(action);
        Assert.Equal("invalid_rule", error.Code);
    }
}
