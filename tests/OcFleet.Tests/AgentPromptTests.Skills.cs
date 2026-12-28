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
    private const string SkillPrecedenceGuidance =
        "OpenCode registers skill sources from lowest to highest precedence: built-in skills, `.claude/skills`, `.agents/skills`, global config skills (`$config_dir/skills`), project `.opencode/skills`, and explicit `skills` entries in `opencode.json(c)`; a later source wins.";
    private const string SkillPermissionGuidance =
        "All seven fleet prompts add the `skill` permission for `fleet-*` resources: worker and reviewer retain `skill *` access with `*browser*` and `computer-use*` denies, while architect, verifier, and scout allow only `fleet-*` skills.";
    private static readonly string[] FleetSkillIds =
        ["fleet-cqrs", "fleet-testing", "fleet-ui-design"];
    private static readonly string[] FleetAgentFiles =
        [
            "fleet.md",
            "fleet-loop.md",
            "fleet-architect.md",
            "fleet-worker.md",
            "fleet-reviewer.md",
            "fleet-verifier.md",
            "fleet-scout.md",
        ];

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

    // Test kind: contract guardrail. OpenCode skill rules are evaluated with the
    // last match winning, so the managed fleet allow must precede the browser and
    // computer-use denials or those denials would stop applying.
    [Theory]
    [InlineData("agents/fleet-worker.md")]
    [InlineData("agents/fleet-reviewer.md")]
    public void WorkerAndReviewerFleetSkillAllowPrecedesRestrictedSkillDenies(string relativePath)
    {
        // Arrange
        var path = Path.Combine(RepositoryRoot(), relativePath);
        const string fleetAllow = "action: skill resource: \"fleet-*\" effect: allow";
        const string browserDeny = "action: skill resource: \"*browser*\" effect: deny";
        const string computerUseDeny = "action: skill resource: \"computer-use*\" effect: deny";

        // Act
        var permissions = NormalizeWhitespace(Frontmatter(File.ReadAllText(path)));
        var fleetAllowIndex = permissions.IndexOf(fleetAllow, StringComparison.Ordinal);
        var browserDenyIndex = permissions.IndexOf(browserDeny, StringComparison.Ordinal);
        var computerUseDenyIndex = permissions.IndexOf(computerUseDeny, StringComparison.Ordinal);

        // Assert
        Assert.True(fleetAllowIndex >= 0, $"{relativePath} must allow fleet-* skills");
        Assert.True(browserDenyIndex >= 0, $"{relativePath} must deny *browser* skills");
        Assert.True(computerUseDenyIndex >= 0, $"{relativePath} must deny computer-use* skills");
        Assert.True(
            fleetAllowIndex < browserDenyIndex && fleetAllowIndex < computerUseDenyIndex,
            $"{relativePath} must place the fleet-* allow before the *browser* and computer-use* denials");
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

    // Test kind: true external-boundary integration. A file where the global
    // skills parent directory belongs is refused before release archives are
    // rotated or the plugin is installed.
    [Fact]
    public void InstallScriptRefusesNonDirectorySkillsParentBeforeReleaseArchiveMutation()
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
            checkout = CreateInstallCheckout(string.Empty);
            var skillsParent = Path.Combine(harness.ConfigDirectory, "skills");
            Directory.CreateDirectory(harness.ConfigDirectory);
            File.WriteAllText(skillsParent, "user-owned file\n");
            var (version, buildReleases, installedReleases) = SeedReleaseArchives(
                checkout,
                harness,
                "old build archive\n",
                "old installed archive\n");

            // Act
            ProcessResult result = harness.RunInstall(checkout);

            // Assert
            Assert.NotEqual(0, result.ExitCode);
            Assert.Contains("install: refusing to overwrite non-directory", result.StdErr, StringComparison.Ordinal);
            Assert.Contains(skillsParent, result.StdErr, StringComparison.Ordinal);
            Assert.Equal("user-owned file\n", File.ReadAllText(skillsParent));
            AssertReleaseArchivesUnchanged(buildReleases, installedReleases, version, "old build archive\n", "old installed archive\n");
            AssertNoReleaseMutation(checkout, harness, version);
        }
        finally
        {
            if (checkout is not null)
            {
                DeleteTree(checkout);
            }
        }
    }

    // Test kind: true external-boundary integration. A file where a managed
    // fleet skill directory belongs is refused before release archives are
    // rotated or the plugin is installed.
    [Fact]
    public void InstallScriptRefusesNonDirectorySkillEntryBeforeReleaseArchiveMutation()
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
            checkout = CreateInstallCheckout(string.Empty);
            var skillDirectory = Path.Combine(harness.ConfigDirectory, "skills", "fleet-testing");
            Directory.CreateDirectory(Path.GetDirectoryName(skillDirectory)!);
            File.WriteAllText(skillDirectory, "user-owned skill file\n");
            var (version, buildReleases, installedReleases) = SeedReleaseArchives(
                checkout,
                harness,
                "old build archive\n",
                "old installed archive\n");

            // Act
            ProcessResult result = harness.RunInstall(checkout);

            // Assert
            Assert.NotEqual(0, result.ExitCode);
            Assert.Contains("install: refusing to overwrite non-directory", result.StdErr, StringComparison.Ordinal);
            Assert.Contains(skillDirectory, result.StdErr, StringComparison.Ordinal);
            Assert.Equal("user-owned skill file\n", File.ReadAllText(skillDirectory));
            AssertReleaseArchivesUnchanged(buildReleases, installedReleases, version, "old build archive\n", "old installed archive\n");
            AssertNoReleaseMutation(checkout, harness, version);
        }
        finally
        {
            if (checkout is not null)
            {
                DeleteTree(checkout);
            }
        }
    }

    // Test kind: true external-boundary integration. A file where the OpenCode
    // config directory belongs is refused before release archives are rotated
    // or the plugin is installed.
    [Fact]
    public void InstallScriptRefusesNonDirectoryConfigDirectoryBeforeReleaseArchiveMutation()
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
            checkout = CreateInstallCheckout(string.Empty);
            Directory.CreateDirectory(Path.GetDirectoryName(harness.ConfigDirectory)!);
            File.WriteAllText(harness.ConfigDirectory, "user-owned config file\n");
            var (version, buildReleases, installedReleases) = SeedReleaseArchives(
                checkout,
                harness,
                "old build archive\n",
                "old installed archive\n");

            // Act
            ProcessResult result = harness.RunInstall(checkout);

            // Assert
            Assert.NotEqual(0, result.ExitCode);
            Assert.Contains("install: refusing to overwrite non-directory", result.StdErr, StringComparison.Ordinal);
            Assert.Contains(harness.ConfigDirectory, result.StdErr, StringComparison.Ordinal);
            Assert.Equal("user-owned config file\n", File.ReadAllText(harness.ConfigDirectory));
            AssertReleaseArchivesUnchanged(buildReleases, installedReleases, version, "old build archive\n", "old installed archive\n");
            AssertNoReleaseMutation(checkout, harness, version);
        }
        finally
        {
            if (checkout is not null)
            {
                DeleteTree(checkout);
            }
        }
    }

    // Test kind: contract test of install.sh --help. The help text must not
    // promise verification of installed agent prompts that --verify does not
    // compare.
    [Fact]
    public void InstallHelpDoesNotClaimVerifyChecksAgents()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        var root = RepositoryRoot();
        using var harness = new InstallHarness();

        // Act
        ProcessResult result = harness.RunHelp(root);

        // Assert
        Assert.Equal(0, result.ExitCode);
        var help = NormalizeWhitespace(result.StdOut);
        Assert.Contains("Check that the installed plugin, engine, and skills match this checkout", help, StringComparison.Ordinal);
        Assert.DoesNotContain("agents", help, StringComparison.OrdinalIgnoreCase);
    }

    // Test kind: true external-boundary integration. A file where the global
    // agents parent directory belongs is refused before release archives are
    // rotated or the plugin is installed.
    [Fact]
    public void InstallScriptRefusesNonDirectoryAgentsDirectoryBeforeReleaseArchiveMutation()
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
            checkout = CreateInstallCheckout(string.Empty);
            var agentsParent = Path.Combine(harness.ConfigDirectory, "agents");
            Directory.CreateDirectory(harness.ConfigDirectory);
            File.WriteAllText(agentsParent, "user-owned agents file\n");
            var (version, buildReleases, installedReleases) = SeedReleaseArchives(
                checkout,
                harness,
                "old build archive\n",
                "old installed archive\n");

            // Act
            ProcessResult result = harness.RunInstall(checkout);

            // Assert
            Assert.NotEqual(0, result.ExitCode);
            Assert.Contains("install: refusing to overwrite non-directory", result.StdErr, StringComparison.Ordinal);
            Assert.Contains(agentsParent, result.StdErr, StringComparison.Ordinal);
            Assert.Equal("user-owned agents file\n", File.ReadAllText(agentsParent));
            AssertReleaseArchivesUnchanged(buildReleases, installedReleases, version, "old build archive\n", "old installed archive\n");
            AssertNoReleaseMutation(checkout, harness, version);
        }
        finally
        {
            if (checkout is not null)
            {
                DeleteTree(checkout);
            }
        }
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

    // Test kind: true external-boundary integration. Uninstall removes managed
    // agent links pointing at installed agents or this checkout while preserving
    // user agents, custom links, and installed agent data.
    [Fact]
    public void UninstallScriptRemovesManagedAgentLinksAndPreservesUserAgents()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        var root = RepositoryRoot();
        using var harness = new InstallHarness();
        InstallForTest(harness, root);
        var userAgent = Path.Combine(harness.ConfigDirectory, "agents", "custom.md");
        var userAgentLink = Path.Combine(harness.ConfigDirectory, "agents", "custom-link.md");
        File.WriteAllText(userAgent, "custom agent\n");
        File.CreateSymbolicLink(userAgentLink, userAgent);

        // Act
        ProcessResult result = harness.RunUninstall(root);

        // Assert
        Assert.True(result.ExitCode == 0, result.StdErr);
        foreach (var agent in FleetAgentFiles)
        {
            var link = Path.Combine(harness.ConfigDirectory, "agents", agent);
            Assert.Null(new FileInfo(link).LinkTarget);
            Assert.False(File.Exists(link), $"uninstall.sh did not remove managed agent link {agent}");
            Assert.True(
                File.Exists(Path.Combine(harness.DataDirectory, "agents", agent)),
                $"uninstall.sh must keep installed agent data for {agent}");
        }

        Assert.Equal("custom agent\n", File.ReadAllText(userAgent));
        Assert.Equal(Path.GetFullPath(userAgent), Path.GetFullPath(new FileInfo(userAgentLink).LinkTarget!));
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

    // Test kind: contract test of the documented OpenCode skill precedence.
    [Theory]
    [InlineData("docs/SKILLS.md")]
    [InlineData("docs/INSTALL.md")]
    [InlineData("README.md")]
    public void FleetSkillsDocsStateOpenCodePrecedenceOrder(string relativePath)
    {
        // Arrange
        var path = Path.Combine(RepositoryRoot(), relativePath);

        // Act
        var docs = NormalizeWhitespace(File.ReadAllText(path));

        // Assert
        Assert.Contains(SkillPrecedenceGuidance, docs, StringComparison.Ordinal);
    }

    // Test kind: contract test of the public role skill permission description.
    [Theory]
    [InlineData("docs/SKILLS.md")]
    [InlineData("docs/INSTALL.md")]
    [InlineData("README.md")]
    public void FleetSkillsDocsStateRoleSkillPermissions(string relativePath)
    {
        // Arrange
        var path = Path.Combine(RepositoryRoot(), relativePath);

        // Act
        var docs = NormalizeWhitespace(File.ReadAllText(path));

        // Assert
        Assert.Contains(SkillPermissionGuidance, docs, StringComparison.Ordinal);
    }

    // Test kind: contract test of current public skills documentation.
    [Fact]
    public void FleetSkillsDocsDescribeVersioningAndTestsWithoutPendingWork()
    {
        // Arrange
        var path = Path.Combine(RepositoryRoot(), "docs", "SKILLS.md");

        // Act
        var docs = NormalizeWhitespace(File.ReadAllText(path));

        // Assert
        Assert.DoesNotContain("Follow-up work", docs, StringComparison.Ordinal);
        Assert.DoesNotContain("UI design principles guidance links", docs, StringComparison.Ordinal);
        Assert.Contains("## Versioning and tests", docs, StringComparison.Ordinal);
        Assert.Contains("The skills version with the release and the checkout", docs, StringComparison.Ordinal);
        Assert.Contains(
            "`./install.sh --verify` compares the installed skill payload with the checkout and checks that every managed `skills/fleet-*/SKILL.md` link resolves to the installed file.",
            docs,
            StringComparison.Ordinal);
        Assert.Contains("Contract, role, installer, and package tests guard the skill assets", docs, StringComparison.Ordinal);
    }

    // Test kind: contract test of the documented fleet skill ID prefix purpose.
    [Fact]
    public void FleetSkillsDocsDescribePrefixAsCollisionReduction()
    {
        // Arrange
        var path = Path.Combine(RepositoryRoot(), "docs", "SKILLS.md");

        // Act
        var docs = NormalizeWhitespace(File.ReadAllText(path));

        // Assert
        Assert.Contains("reduce accidental collisions with unrelated project skills", docs, StringComparison.Ordinal);
        Assert.DoesNotContain("do not collide with project skills", docs, StringComparison.Ordinal);
    }

    // Test kind: contract test of the manual uninstall instructions.
    [Fact]
    public void FleetSkillsDocsDescribeManualUninstallSkillLinks()
    {
        // Arrange
        var path = Path.Combine(RepositoryRoot(), "docs", "INSTALL.md");

        // Act
        var docs = NormalizeWhitespace(File.ReadAllText(path));

        // Assert
        Assert.Contains(
            "To uninstall locally without the script, remove the installed plugin directory, the managed `fleet*.md` agent links from the OpenCode config `agents/` directory, and the managed `skills/fleet-*/SKILL.md` skill links from the OpenCode config `skills/` directory.",
            docs,
            StringComparison.Ordinal);
    }

    // Test kind: contract test of the documented skill frontmatter conventions.
    [Fact]
    public void FleetSkillsDocsDescribeNameAsFleetConvention()
    {
        // Arrange
        var path = Path.Combine(RepositoryRoot(), "docs", "SKILLS.md");

        // Act
        var docs = NormalizeWhitespace(File.ReadAllText(path));

        // Assert
        Assert.Contains(
            "`name` is the display label OpenCode advertises, and matching it to the directory-derived ID is a fleet asset convention enforced by repository contract tests",
            docs,
            StringComparison.Ordinal);
        Assert.DoesNotContain("`name` must match the directory-derived ID", docs, StringComparison.Ordinal);
    }

    // Test kind: contract test that public docs describe managed link uninstall.
    [Theory]
    [InlineData("docs/SKILLS.md")]
    [InlineData("docs/INSTALL.md")]
    [InlineData("README.md")]
    public void FleetSkillsDocsDescribeUninstallOfManagedAgentAndSkillLinks(string relativePath)
    {
        // Arrange
        var path = Path.Combine(RepositoryRoot(), relativePath);

        // Act
        var docs = NormalizeWhitespace(File.ReadAllText(path));

        // Assert
        Assert.Contains("managed `fleet*.md` agent links", docs, StringComparison.Ordinal);
        Assert.Contains("`skills/fleet-*/SKILL.md` skill links", docs, StringComparison.Ordinal);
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

    private static (string Version, string BuildReleases, string InstalledReleases) SeedReleaseArchives(
        string checkout,
        InstallHarness harness,
        string buildContent,
        string installedContent)
    {
        var version = ReadPackageVersion(File.ReadAllText(Path.Combine(checkout, "plugin", "package.json")));
        var buildReleases = Path.Combine(checkout, "artifacts", "releases");
        var installedReleases = Path.Combine(harness.DataDirectory, "releases");
        Directory.CreateDirectory(buildReleases);
        Directory.CreateDirectory(installedReleases);
        File.WriteAllText(Path.Combine(buildReleases, $"oc-fleet-{version}.tar.gz"), buildContent);
        File.WriteAllText(Path.Combine(installedReleases, $"oc-fleet-{version}.tar.gz"), installedContent);
        return (version, buildReleases, installedReleases);
    }

    private static void AssertReleaseArchivesUnchanged(
        string buildReleases,
        string installedReleases,
        string version,
        string buildContent,
        string installedContent)
    {
        var archiveName = $"oc-fleet-{version}.tar.gz";
        Assert.Equal(
            [archiveName],
            Directory.GetFiles(buildReleases).Select(path => Path.GetFileName(path) ?? string.Empty).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(
            [archiveName],
            Directory.GetFiles(installedReleases).Select(path => Path.GetFileName(path) ?? string.Empty).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(buildContent, File.ReadAllText(Path.Combine(buildReleases, archiveName)));
        Assert.Equal(installedContent, File.ReadAllText(Path.Combine(installedReleases, archiveName)));
    }

    private static void AssertNoReleaseMutation(string checkout, InstallHarness harness, string version)
    {
        Assert.False(
            Directory.Exists(harness.PluginDirectory),
            "a refused collision must not install the plugin");
        Assert.False(
            Directory.Exists(Path.Combine(checkout, "artifacts", "releases", $"oc-fleet-{version}")),
            "a refused collision must not create a release directory");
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
