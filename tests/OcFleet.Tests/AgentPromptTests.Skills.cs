using System.Text.RegularExpressions;
using OcFleet.Core;

namespace OcFleet.Tests;

/// <summary>
/// Contract and external-boundary tests for the repository-tracked OpenCode
/// skills: the skill catalog, role prompt triggers and permissions, installer
/// links, verification, uninstall, and public documentation.
/// </summary>
public sealed partial class AgentPromptTests
{
    private const string SkillsBlockStart = "<!-- fleet-skills:start -->";
    private const string SkillsBlockEnd = "<!-- fleet-skills:end -->";
    private static readonly string[] FleetSkillIds =
        ["fleet-cqrs", "fleet-testing", "fleet-ui-design"];

    // Test kind: contract test of the skill catalog and frontmatter.
    [Fact]
    public void FleetSkillCatalogContainsOnlyTheThreeCanonicalSkills()
    {
        // Arrange
        var skillsRoot = Path.Combine(RepositoryRoot(), "skills");

        // Act
        var catalog = Directory.GetDirectories(skillsRoot)
            .Select(directory => Path.GetFileName(directory))
            .Order(StringComparer.Ordinal)
            .ToArray();

        // Assert
        Assert.Equal(FleetSkillIds, catalog);
        foreach (var id in FleetSkillIds)
        {
            var files = Directory.GetFileSystemEntries(Path.Combine(skillsRoot, id))
                .Select(entry => Path.GetFileName(entry))
                .Order(StringComparer.Ordinal)
                .ToArray();
            Assert.Equal(["SKILL.md"], files);
        }
    }

    // Test kind: contract test of skill frontmatter advertisement.
    [Fact]
    public void FleetSkillFrontmatterMatchesIdsWithMinimalKeys()
    {
        // Arrange
        var root = RepositoryRoot();

        // Act
        var frontmatters = FleetSkillIds.ToDictionary(
            id => id,
            id => ParseSkillFrontmatter(File.ReadAllText(Path.Combine(root, "skills", id, "SKILL.md"))),
            StringComparer.Ordinal);

        // Assert
        foreach (var (id, frontmatter) in frontmatters)
        {
            Assert.Equal(["description", "name"], frontmatter.Keys.Order(StringComparer.Ordinal).ToArray());
            Assert.Equal(id, frontmatter["name"]);
            Assert.False(string.IsNullOrWhiteSpace(frontmatter["description"]));
        }
    }

    // Test kind: contract test. A skill description advertises its trigger to
    // the host so the model knows when to load it.
    [Theory]
    [InlineData("fleet-testing", "Boundary:")]
    [InlineData("fleet-testing", "red evidence")]
    [InlineData("fleet-cqrs", "CQRS:")]
    [InlineData("fleet-cqrs", "read path")]
    [InlineData("fleet-cqrs", "write path")]
    [InlineData("fleet-ui-design", "visual")]
    [InlineData("fleet-ui-design", "UI")]
    public void FleetSkillDescriptionsStateTheirTriggers(string id, string trigger)
    {
        // Arrange
        var path = Path.Combine(RepositoryRoot(), "skills", id, "SKILL.md");

        // Act
        var description = ParseSkillFrontmatter(File.ReadAllText(path))["description"];

        // Assert
        Assert.Contains(trigger, description, StringComparison.Ordinal);
    }

    // Test kind: contract test of the canonical standing engineering directions.
    [Theory]
    [InlineData("fleet-testing", "State-based unit test")]
    [InlineData("fleet-testing", "Collaboration test")]
    [InlineData("fleet-testing", "Contract test")]
    [InlineData("fleet-testing", "True external-boundary integration test")]
    [InlineData("fleet-testing", "red run or reverted-fix failure")]
    [InlineData("fleet-testing", "exact failing command")]
    [InlineData("fleet-testing", "observed failure reason")]
    [InlineData("fleet-testing", "Arrange-Act-Assert")]
    [InlineData("fleet-testing", "hermetic")]
    [InlineData("fleet-testing", "never mock unowned types")]
    [InlineData("fleet-cqrs", "query never mutates state")]
    [InlineData("fleet-cqrs", "never calls the write path")]
    [InlineData("fleet-cqrs", "narrow command handler")]
    [InlineData("fleet-cqrs", "owned write port")]
    [InlineData("fleet-cqrs", "composition root")]
    [InlineData("fleet-cqrs", "in-process read model")]
    [InlineData("fleet-cqrs", "guardrail test")]
    [InlineData("fleet-ui-design", "visual hierarchy")]
    [InlineData("fleet-ui-design", "default, hover, focus, active, disabled, loading, empty, and error")]
    [InlineData("fleet-ui-design", "4.5:1")]
    [InlineData("fleet-ui-design", "3:1")]
    [InlineData("fleet-ui-design", "keyboard operation")]
    [InlineData("fleet-ui-design", "Accessibility and visual review")]
    public void FleetSkillBodiesCoverTheirStandingDirection(string id, string expected)
    {
        // Arrange
        var path = Path.Combine(RepositoryRoot(), "skills", id, "SKILL.md");

        // Act
        var body = NormalizeWhitespace(SkillBody(File.ReadAllText(path)));

        // Assert
        Assert.Contains(expected, body, StringComparison.Ordinal);
    }

    // Test kind: contract test. Skill assets are pure Markdown with no scripts,
    // Python, shebangs, or embedded secrets.
    [Fact]
    public void FleetSkillsContainNoScriptsPythonOrSecrets()
    {
        // Arrange
        var skillsRoot = Path.Combine(RepositoryRoot(), "skills");

        // Act
        var files = Directory.GetFiles(skillsRoot, "*", SearchOption.AllDirectories);
        var contents = FleetSkillIds
            .Select(id => File.ReadAllText(Path.Combine(skillsRoot, id, "SKILL.md")))
            .ToArray();

        // Assert
        Assert.All(files, file => Assert.Equal("SKILL.md", Path.GetFileName(file)));
        foreach (var content in contents)
        {
            Assert.DoesNotContain("#!", content, StringComparison.Ordinal);
            Assert.False(Regex.IsMatch(content, @"\bpython3?\b", RegexOptions.IgnoreCase));
            Assert.False(Regex.IsMatch(content, @"(?:api[_-]?key|password|secret)\s*[:=]", RegexOptions.IgnoreCase));
            Assert.DoesNotContain("<script", content, StringComparison.OrdinalIgnoreCase);
        }
    }

    // Test kind: contract guardrail. Every role knows the exact skill IDs and
    // when to load them, and the two orchestrator prompts share one block.
    [Theory]
    [InlineData("agents/fleet.md")]
    [InlineData("agents/fleet-loop.md")]
    [InlineData("agents/fleet-architect.md")]
    [InlineData("agents/fleet-worker.md")]
    [InlineData("agents/fleet-reviewer.md")]
    [InlineData("agents/fleet-verifier.md")]
    [InlineData("agents/fleet-scout.md")]
    public void RolePromptsNameFleetSkillsAndTriggers(string relativePath)
    {
        // Arrange
        var path = Path.Combine(RepositoryRoot(), relativePath);

        // Act
        var prompt = NormalizeWhitespace(File.ReadAllText(path));

        // Assert
        Assert.Contains("`skill` tool", prompt, StringComparison.Ordinal);
        foreach (var id in FleetSkillIds)
        {
            Assert.Contains($"`{id}`", prompt, StringComparison.Ordinal);
        }

        Assert.Contains("Boundary:", prompt, StringComparison.Ordinal);
        Assert.Contains("CQRS:", prompt, StringComparison.Ordinal);
        Assert.Contains("visual", prompt, StringComparison.Ordinal);
        Assert.Contains("UI", prompt, StringComparison.Ordinal);
    }

    // Test kind: contract guardrail against prompt/skill drift.
    [Fact]
    public void RootAgentPromptsShareTheSameFleetSkillsBlock()
    {
        // Arrange
        var root = RepositoryRoot();

        // Act
        var blocks = RootAgentPromptPaths
            .Select(relativePath => NormalizeWhitespace(
                ExtractMarkedBlock(
                    File.ReadAllText(Path.Combine(root, relativePath)),
                    SkillsBlockStart,
                    SkillsBlockEnd,
                    "fleet-skills")))
            .ToArray();

        // Assert
        Assert.Equal(2, blocks.Length);
        Assert.NotEmpty(blocks[0]);
        Assert.Equal(blocks[0], blocks[1]);
    }

    // Test kind: contract test of the per-agent skill permission. Every role
    // may load only fleet skills; unrestricted roles remain explicit.
    [Theory]
    [InlineData("agents/fleet.md")]
    [InlineData("agents/fleet-loop.md")]
    [InlineData("agents/fleet-architect.md")]
    [InlineData("agents/fleet-worker.md")]
    [InlineData("agents/fleet-reviewer.md")]
    [InlineData("agents/fleet-verifier.md")]
    [InlineData("agents/fleet-scout.md")]
    public void RolePromptsAllowFleetSkills(string relativePath)
    {
        // Arrange
        var path = Path.Combine(RepositoryRoot(), relativePath);

        // Act
        var permissions = NormalizeWhitespace(Frontmatter(File.ReadAllText(path)));

        // Assert
        Assert.Contains("action: skill resource: \"fleet-*\" effect: allow", permissions, StringComparison.Ordinal);
    }

    // Test kind: contract test of restricted role permissions.
    [Theory]
    [InlineData("agents/fleet-architect.md")]
    [InlineData("agents/fleet-verifier.md")]
    [InlineData("agents/fleet-scout.md")]
    public void RestrictedRolePromptsDoNotAllowArbitrarySkills(string relativePath)
    {
        // Arrange
        var path = Path.Combine(RepositoryRoot(), relativePath);

        // Act
        var permissions = NormalizeWhitespace(Frontmatter(File.ReadAllText(path)));

        // Assert
        Assert.DoesNotContain("action: skill resource: \"*\" effect: allow", permissions, StringComparison.Ordinal);
    }

    // Test kind: contract test. Worker and reviewer fleet-skill access must not
    // remove the host browser and computer-use denials.
    [Theory]
    [InlineData("agents/fleet-worker.md")]
    [InlineData("agents/fleet-reviewer.md")]
    public void WorkerAndReviewerKeepRestrictedSkillDenials(string relativePath)
    {
        // Arrange
        var path = Path.Combine(RepositoryRoot(), relativePath);

        // Act
        var permissions = NormalizeWhitespace(Frontmatter(File.ReadAllText(path)));

        // Assert
        Assert.Contains("action: skill resource: \"*browser*\" effect: deny", permissions, StringComparison.Ordinal);
        Assert.Contains("action: skill resource: \"computer-use*\" effect: deny", permissions, StringComparison.Ordinal);
    }

    // Test kind: contract guardrail. Prompts reference skills by ID and trigger
    // instead of copying the canonical skill body.
    [Theory]
    [InlineData("agents/fleet.md")]
    [InlineData("agents/fleet-loop.md")]
    [InlineData("agents/fleet-architect.md")]
    [InlineData("agents/fleet-worker.md")]
    [InlineData("agents/fleet-reviewer.md")]
    [InlineData("agents/fleet-verifier.md")]
    [InlineData("agents/fleet-scout.md")]
    public void RolePromptsDoNotCopySkillBodies(string relativePath)
    {
        // Arrange
        var root = RepositoryRoot();
        var prompt = NormalizeWhitespace(File.ReadAllText(Path.Combine(root, relativePath)));
        var skillBodies = FleetSkillIds
            .Select(id => SkillBody(File.ReadAllText(Path.Combine(root, "skills", id, "SKILL.md"))))
            .ToArray();

        // Act
        var copied = skillBodies
            .SelectMany(SkillBodyUnits)
            .Select(NormalizeWhitespace)
            .Where(unit => unit.Length >= 60 && prompt.Contains(unit, StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        // Assert
        Assert.Empty(copied);
    }

    // Test kind: true external-boundary integration. The real installer
    // packages skills and links each installed SKILL.md into global discovery.
    [Fact]
    public void InstallScriptPackagesAndLinksFleetSkills()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        var root = RepositoryRoot();
        using var harness = new InstallHarness();

        // Act
        ProcessResult result = harness.RunInstall(root);

        // Assert
        Assert.True(result.ExitCode == 0, result.StdErr);
        foreach (var id in FleetSkillIds)
        {
            var source = Path.Combine(root, "skills", id, "SKILL.md");
            var installed = Path.Combine(harness.DataDirectory, "skills", id, "SKILL.md");
            var link = Path.Combine(harness.ConfigDirectory, "skills", id, "SKILL.md");
            Assert.True(File.Exists(installed), $"install.sh did not install skills/{id}/SKILL.md");
            Assert.Equal(File.ReadAllText(source), File.ReadAllText(installed));
            var linkInfo = new FileInfo(link);
            Assert.True(linkInfo.Exists, $"install.sh did not link skills/{id}/SKILL.md");
            Assert.False(string.IsNullOrEmpty(linkInfo.LinkTarget), $"install.sh copied skills/{id}/SKILL.md instead of linking it");
            Assert.Equal(
                Path.GetFullPath(installed),
                Path.GetFullPath(linkInfo.LinkTarget!, Path.GetDirectoryName(link)!));
        }
    }

    // Test kind: true external-boundary integration. Installing fleet skills
    // preserves user-owned skills, links, and OpenCode configuration.
    [Fact]
    public void InstallScriptPreservesUserSkillsAndConfig()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        var root = RepositoryRoot();
        using var harness = new InstallHarness();
        var userSkill = Path.Combine(harness.ConfigDirectory, "skills", "user-skill", "SKILL.md");
        Directory.CreateDirectory(Path.GetDirectoryName(userSkill)!);
        File.WriteAllText(userSkill, "user skill\n");
        var userLink = Path.Combine(harness.ConfigDirectory, "skills", "fleet-custom", "SKILL.md");
        Directory.CreateDirectory(Path.GetDirectoryName(userLink)!);
        File.CreateSymbolicLink(userLink, userSkill);
        var config = Path.Combine(harness.ConfigDirectory, "opencode.jsonc");
        File.WriteAllText(config, "{ \"plugins\": [] }\n");

        // Act
        ProcessResult result = harness.RunInstall(root);

        // Assert
        Assert.True(result.ExitCode == 0, result.StdErr);
        Assert.Equal("user skill\n", File.ReadAllText(userSkill));
        Assert.Equal(Path.GetFullPath(userSkill), Path.GetFullPath(new FileInfo(userLink).LinkTarget!));
        Assert.Equal("{ \"plugins\": [] }\n", File.ReadAllText(config));
    }

    // Test kind: true external-boundary integration. A non-symlink collision
    // at a managed skill link path is refused before the plugin is installed.
    [Fact]
    public void InstallScriptRefusesNonSymlinkSkillCollision()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        var root = RepositoryRoot();
        using var harness = new InstallHarness();
        var collision = Path.Combine(harness.ConfigDirectory, "skills", "fleet-testing", "SKILL.md");
        Directory.CreateDirectory(Path.GetDirectoryName(collision)!);
        File.WriteAllText(collision, "user-owned skill\n");

        // Act
        ProcessResult result = harness.RunInstall(root);

        // Assert
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("install: refusing to overwrite non-symlink", result.StdErr, StringComparison.Ordinal);
        Assert.Contains(collision, result.StdErr, StringComparison.Ordinal);
        Assert.Equal("user-owned skill\n", File.ReadAllText(collision));
        Assert.False(Directory.Exists(harness.PluginDirectory), "a refused skill collision must not install the plugin");
    }

    // Test kind: true external-boundary integration. --verify compares the
    // installed skill payload with the checkout and reports stale data.
    [Fact]
    public void VerifyScriptFailsWhenInstalledSkillIsStale()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        var root = RepositoryRoot();
        using var harness = new InstallHarness();
        InstallForTest(harness, root);
        var installed = Path.Combine(harness.DataDirectory, "skills", "fleet-testing", "SKILL.md");
        File.AppendAllText(installed, "\n// stale\n");

        // Act
        ProcessResult result = harness.RunVerify(root);

        // Assert
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("installed skills do not match this checkout; run ./install.sh to reinstall", result.StdErr, StringComparison.Ordinal);
    }

    // Test kind: true external-boundary integration. --verify catches a managed
    // skill link that is missing or no longer points at the installed skill.
    [Fact]
    public void VerifyScriptFailsWhenManagedSkillLinkIsStale()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        var root = RepositoryRoot();
        using var harness = new InstallHarness();
        InstallForTest(harness, root);
        var link = Path.Combine(harness.ConfigDirectory, "skills", "fleet-cqrs", "SKILL.md");
        var userSkill = Path.Combine(harness.ConfigDirectory, "skills", "user-skill", "SKILL.md");
        Directory.CreateDirectory(Path.GetDirectoryName(userSkill)!);
        File.WriteAllText(userSkill, "user skill\n");
        File.Delete(link);
        File.CreateSymbolicLink(link, userSkill);

        // Act
        ProcessResult result = harness.RunVerify(root);

        // Assert
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("installed skill link is missing or stale", result.StdErr, StringComparison.Ordinal);
        Assert.Contains("run ./install.sh to reinstall", result.StdErr, StringComparison.Ordinal);
    }

    // Test kind: true external-boundary integration. Uninstall removes only
    // managed fleet skill links and leaves user skills, custom links, config,
    // sibling files, and installed skill data untouched.
    [Fact]
    public void UninstallScriptRemovesOnlyManagedSkillLinks()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        var root = RepositoryRoot();
        using var harness = new InstallHarness();
        InstallForTest(harness, root);
        var userSkill = Path.Combine(harness.ConfigDirectory, "skills", "user-skill", "SKILL.md");
        Directory.CreateDirectory(Path.GetDirectoryName(userSkill)!);
        File.WriteAllText(userSkill, "user skill\n");
        var userLink = Path.Combine(harness.ConfigDirectory, "skills", "fleet-custom", "SKILL.md");
        Directory.CreateDirectory(Path.GetDirectoryName(userLink)!);
        File.CreateSymbolicLink(userLink, userSkill);
        var notes = Path.Combine(harness.ConfigDirectory, "skills", "fleet-testing", "notes.md");
        File.WriteAllText(notes, "keep notes\n");
        var config = Path.Combine(harness.ConfigDirectory, "opencode.jsonc");
        File.WriteAllText(config, "{ \"plugins\": [] }\n");

        // Act
        ProcessResult result = harness.RunUninstall(root);

        // Assert
        Assert.True(result.ExitCode == 0, result.StdErr);
        foreach (var id in FleetSkillIds)
        {
            var link = Path.Combine(harness.ConfigDirectory, "skills", id, "SKILL.md");
            Assert.Null(new FileInfo(link).LinkTarget);
            Assert.True(
                File.Exists(Path.Combine(harness.DataDirectory, "skills", id, "SKILL.md")),
                $"uninstall.sh must keep installed skill data for {id}");
        }

        Assert.Equal("user skill\n", File.ReadAllText(userSkill));
        Assert.Equal(Path.GetFullPath(userSkill), Path.GetFullPath(new FileInfo(userLink).LinkTarget!));
        Assert.Equal("keep notes\n", File.ReadAllText(notes));
        Assert.Equal("{ \"plugins\": [] }\n", File.ReadAllText(config));
    }

    // Test kind: true external-boundary integration. The installer refuses a
    // checkout missing a required skill before installing the plugin.
    [Fact]
    public void InstallScriptFailsWhenRequiredSkillIsMissing()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var harness = new InstallHarness();
        string? checkout = null;

        try
        {
            checkout = CreateInstallCheckout(string.Empty, missingSkill: "fleet-cqrs");

            // Act
            ProcessResult result = harness.RunInstall(checkout);

            // Assert
            Assert.NotEqual(0, result.ExitCode);
            Assert.Contains("install: missing required skill: fleet-cqrs", result.StdErr, StringComparison.Ordinal);
            Assert.False(Directory.Exists(harness.PluginDirectory), "a failed install must not install the plugin");
        }
        finally
        {
            if (checkout is not null)
            {
                DeleteTree(checkout);
            }
        }
    }

    // Test kind: contract test of the public skills documentation.
    [Theory]
    [InlineData("docs/SKILLS.md")]
    [InlineData("docs/INSTALL.md")]
    [InlineData("README.md")]
    public void FleetSkillsDocsCoverCatalogPathsPermissionsPrecedenceAndRollback(string relativePath)
    {
        // Arrange
        var path = Path.Combine(RepositoryRoot(), relativePath);

        // Act
        var docs = NormalizeWhitespace(File.ReadAllText(path));

        // Assert
        foreach (var id in FleetSkillIds)
        {
            Assert.Contains(id, docs, StringComparison.Ordinal);
        }

        Assert.Contains("$HOME/.local/share/oc-fleet/skills", docs, StringComparison.Ordinal);
        Assert.Contains("skills/fleet-*/SKILL.md", docs, StringComparison.Ordinal);
        Assert.Contains("`skill` permission", docs, StringComparison.Ordinal);
        Assert.Contains("precedence", docs, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("./install.sh", docs, StringComparison.Ordinal);
        Assert.Contains("./install.sh --verify", docs, StringComparison.Ordinal);
        Assert.Contains("/reload", docs, StringComparison.Ordinal);
        Assert.Contains("rollback", docs, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("uninstall", docs, StringComparison.OrdinalIgnoreCase);
    }

    // Test kind: contract test of the public glossary term.
    [Fact]
    public void SkillsGlossaryDefinesSkillTerm()
    {
        // Arrange
        var path = Path.Combine(RepositoryRoot(), "docs", "GLOSSARY.md");

        // Act
        var glossary = NormalizeWhitespace(File.ReadAllText(path));

        // Assert
        Assert.Contains("| skill |", glossary, StringComparison.Ordinal);
        Assert.Contains("SKILL.md", glossary, StringComparison.Ordinal);
    }

    // Test kind: contract test of public-facing assets.
    [Fact]
    public void FleetSkillsAssetsAndDocsStayPublic()
    {
        // Arrange
        var root = RepositoryRoot();
        var files = FleetSkillIds
            .Select(id => Path.Combine(root, "skills", id, "SKILL.md"))
            .Append(Path.Combine(root, "docs", "SKILLS.md"));

        // Act
        var leaks = files
            .Select(file => (File: Path.GetRelativePath(root, file), Text: File.ReadAllText(file)))
            .Where(item => Regex.IsMatch(
                item.Text,
                @"T-\d{4}|fleet/T-|/Users/|\.fleet/worktrees|owner_session",
                RegexOptions.CultureInvariant))
            .Select(item => item.File)
            .ToArray();

        // Assert
        Assert.Empty(leaks);
    }

    private static Dictionary<string, string> ParseSkillFrontmatter(string content)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in Frontmatter(content).Split('\n'))
        {
            var colon = line.IndexOf(':', StringComparison.Ordinal);
            if (colon <= 0)
            {
                continue;
            }

            var key = line[..colon].Trim();
            var value = line[(colon + 1)..].Trim();
            if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
            {
                value = value[1..^1];
            }

            values[key] = value;
        }

        return values;
    }

    private static string SkillBody(string content)
    {
        var normalized = content.Replace("\r\n", "\n", StringComparison.Ordinal);
        var end = normalized.IndexOf("\n---", 3, StringComparison.Ordinal);
        if (end < 0)
        {
            throw new InvalidOperationException("skill frontmatter is not closed");
        }

        return normalized[(end + 4)..].Trim();
    }

    private static IEnumerable<string> SkillBodyUnits(string body)
    {
        var units = new List<string>();
        var current = new List<string>();
        void Flush()
        {
            if (current.Count > 0)
            {
                units.Add(string.Join('\n', current));
                current.Clear();
            }
        }

        foreach (var line in body.Split('\n'))
        {
            if (line.StartsWith('#'))
            {
                Flush();
                continue;
            }

            if (line.TrimStart().StartsWith("- ", StringComparison.Ordinal))
            {
                Flush();
                current.Add(line);
                continue;
            }

            if (string.IsNullOrWhiteSpace(line))
            {
                Flush();
                continue;
            }

            current.Add(line);
        }

        Flush();
        return units;
    }

    private static void InstallForTest(InstallHarness harness, string repositoryRoot)
    {
        var result = harness.RunInstall(repositoryRoot);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"install.sh failed: {result.StdErr}");
        }
    }
}
