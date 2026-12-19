using OcFleet.Core;

namespace OcFleet.Tests;

/// <summary>
/// Contract tests for the root-agent prompts. They assert the semantic boundary
/// the fleet relies on: the root agent coordinates and delegates, and never
/// regains open-ended latitude to investigate, debug, or edit product code.
/// The install-script test is a thin external-boundary integration test: it runs
/// the real install.sh against a temporary home to verify the rollout path.
/// </summary>
public sealed class AgentPromptTests
{
    private const string BoundaryStart = "<!-- root-agent-boundary:start -->";
    private const string BoundaryEnd = "<!-- root-agent-boundary:end -->";
    private static readonly string[] RootAgentPromptPaths = ["agents/fleet.md", "agents/fleet-loop.md"];
    private const string OrdinaryWordsGuidance =
        "ordinary product words such as board, fleet, worktree, and kanban are allowed when they describe the change; "
        + "never replace descriptive words with placeholders such as `[redacted]`";
    private static readonly string[] ForbiddenLatitudePhrases =
    [
        "may act directly whenever that is faster, safer, or necessary",
        "Delegation is the default, not a restriction",
        "You have full tool permission",
        "direct action is the exception for urgent, tiny, or coordination-critical work",
        "fix a small issue yourself",
        "shell is fully available",
        "Run real commands, pipelines, scripts, builds, tests, `git`, `gh`, `glab`, and package managers",
        "do it directly",
        "inspect its diff quickly yourself",
        "fix the workspace",
        "You have full capability",
        "almost always should delegate product work",
    ];

    [Theory]
    [InlineData("agents/fleet.md")]
    [InlineData("agents/fleet-loop.md")]
    public void RootAgentPromptDefinesCoordinatorOnlyBoundary(string relativePath)
    {
        // Arrange
        var path = Path.Combine(RepositoryRoot(), relativePath);

        // Act
        var prompt = NormalizeWhitespace(File.ReadAllText(path));

        // Assert
        Assert.Contains("coordinator, manager, and team lead", prompt, StringComparison.Ordinal);
        Assert.Contains(
            "must not investigate, debug, reproduce failures, analyze root causes, read logs or databases, or implement product code, tests, or fixes",
            prompt,
            StringComparison.Ordinal);
        Assert.Contains("board operations and dispatch", prompt, StringComparison.Ordinal);
        Assert.Contains("review assignment", prompt, StringComparison.Ordinal);
        Assert.Contains("integration, and delivery decisions", prompt, StringComparison.Ordinal);
        Assert.Contains(
            "unblocking, retrying, cancelling, or refining blocked and failed work",
            prompt,
            StringComparison.Ordinal);
        Assert.Contains("one bounded routing check", prompt, StringComparison.Ordinal);
        Assert.Contains("urgent safety or rollback", prompt, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("agents/fleet.md")]
    [InlineData("agents/fleet-loop.md")]
    public void RootAgentPromptRequiresDelegatingInvestigationAndFixes(string relativePath)
    {
        // Arrange
        var path = Path.Combine(RepositoryRoot(), relativePath);

        // Act
        var prompt = NormalizeWhitespace(File.ReadAllText(path));

        // Assert
        Assert.Contains(
            "Every investigation, debugging session, reproduction, root-cause analysis, code change, test change, and fix is delegated through a board task to a worker or scout.",
            prompt,
            StringComparison.Ordinal);
        Assert.Contains(
            "If a question or failure needs more than one bounded check, create a board task and dispatch it.",
            prompt,
            StringComparison.Ordinal);
        Assert.Contains(
            "Do not read logs, databases, or multiple production files to diagnose it yourself.",
            prompt,
            StringComparison.Ordinal);
        Assert.Contains(
            "\"Why did X fail?\" — create a task with the observed failure and dispatch it; do not open logs or the database.",
            prompt,
            StringComparison.Ordinal);
        Assert.Contains(
            "\"A check failed\" — create a fix task with the failing command as acceptance; do not debug it.",
            prompt,
            StringComparison.Ordinal);
        Assert.Contains(
            "\"Which file owns this symbol?\" — one grep is allowed; if it expands beyond that, delegate.",
            prompt,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("agents/fleet.md")]
    [InlineData("agents/fleet-loop.md")]
    public void RootAgentPromptRejectsOpenEndedDirectAction(string relativePath)
    {
        // Arrange
        var path = Path.Combine(RepositoryRoot(), relativePath);

        // Act
        var prompt = NormalizeWhitespace(File.ReadAllText(path));

        // Assert
        foreach (var phrase in ForbiddenLatitudePhrases)
        {
            Assert.DoesNotContain(phrase, prompt, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("You have full capability")]
    [InlineData("almost always should delegate product work")]
    public void CoordinatorBoundaryCheckRejectsLegacyRootAgentLatitude(string phrase)
    {
        // Arrange
        var prompt = "You are the coordinator, manager, and team lead. " + phrase;

        // Act
        var violations = FindForbiddenLatitudePhrases(prompt);

        // Assert
        Assert.Contains(phrase, violations);
    }

    [Fact]
    public void RootAgentBoundaryBlocksStayInSync()
    {
        // Arrange
        var root = RepositoryRoot();

        // Act
        var boundaries = RootAgentPromptPaths
            .Select(relativePath => NormalizeWhitespace(
                ExtractBoundary(File.ReadAllText(Path.Combine(root, relativePath)))))
            .ToArray();

        // Assert
        Assert.Equal(boundaries[0], boundaries[1]);
        Assert.Contains("coordinator, manager, and team lead", boundaries[0], StringComparison.Ordinal);
    }

    [Fact]
    public void InstallScriptInstallsRootPromptsWithCoordinatorBoundary()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        var repositoryRoot = RepositoryRoot();
        using var harness = new InstallHarness();

        // Act
        var result = harness.RunInstall(repositoryRoot);

        // Assert
        Assert.True(result.ExitCode == 0, result.StdErr);
        var installedAgents = Path.Combine(harness.Home, ".config", "opencode", "agents");
        foreach (var name in new[] { "fleet.md", "fleet-loop.md" })
        {
            var installed = Path.Combine(installedAgents, name);
            Assert.True(File.Exists(installed), $"install.sh did not link {name}");
            var prompt = NormalizeWhitespace(File.ReadAllText(installed));
            Assert.Contains("coordinator, manager, and team lead", prompt, StringComparison.Ordinal);
            Assert.Contains("must not investigate", prompt, StringComparison.Ordinal);
            Assert.DoesNotContain("Delegation is the default, not a restriction", prompt, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void InstallScriptStagesAndBacksUpOutsidePluginDiscoveryDirectory()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        var repositoryRoot = RepositoryRoot();
        using var harness = new InstallHarness();
        Directory.CreateDirectory(harness.PluginDirectory);
        var previousMarker = Path.Combine(harness.PluginDirectory, "previous.txt");
        File.WriteAllText(previousMarker, "previous-version");

        // Act
        var result = harness.RunInstall(repositoryRoot);

        // Assert
        Assert.True(result.ExitCode == 0, result.StdErr);
        Assert.True(File.Exists(Path.Combine(harness.PluginDirectory, "package.json")));
        Assert.False(File.Exists(previousMarker));
        Assert.Contains(
            ReadStubLog(harness.StubLog),
            path => path.Contains(".oc-fleet-backup.", StringComparison.Ordinal));
        AssertTransientPathsOutsidePluginDiscovery(harness);
    }

    [Fact]
    public void InstallScriptCopyFailurePreservesPreviousPluginAndCleansStaging()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        var repositoryRoot = RepositoryRoot();
        using var harness = new InstallHarness(failPluginCopy: true);
        Directory.CreateDirectory(harness.PluginDirectory);
        var previousMarker = Path.Combine(harness.PluginDirectory, "previous.txt");
        File.WriteAllText(previousMarker, "previous-version");

        // Act
        var result = harness.RunInstall(repositoryRoot);

        // Assert
        Assert.NotEqual(0, result.ExitCode);
        Assert.True(File.Exists(previousMarker));
        Assert.Equal("previous-version", File.ReadAllText(previousMarker));
        Assert.False(File.Exists(Path.Combine(harness.PluginDirectory, "package.json")));
        AssertTransientPathsOutsidePluginDiscovery(harness);
    }

    [Fact]
    public void InstallScriptSwapFailureRestoresPreviousPluginAndCleansStagingAndBackup()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        var repositoryRoot = RepositoryRoot();
        using var harness = new InstallHarness(failPluginSwap: true);
        Directory.CreateDirectory(harness.PluginDirectory);
        var previousMarker = Path.Combine(harness.PluginDirectory, "previous.txt");
        File.WriteAllText(previousMarker, "previous-version");

        // Act
        var result = harness.RunInstall(repositoryRoot);

        // Assert
        Assert.NotEqual(0, result.ExitCode);
        Assert.True(File.Exists(previousMarker));
        Assert.Equal("previous-version", File.ReadAllText(previousMarker));
        Assert.False(File.Exists(Path.Combine(harness.PluginDirectory, "package.json")));
        Assert.Contains(
            ReadStubLog(harness.StubLog),
            path => path.Contains(".oc-fleet-backup.", StringComparison.Ordinal));
        AssertTransientPathsOutsidePluginDiscovery(harness);
    }

    [Fact]
    public void InstallScriptStartupSweepRemovesStaleStagingDirectories()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        var repositoryRoot = RepositoryRoot();
        using var harness = new InstallHarness();
        var stalePaths = new[]
        {
            Path.Combine(harness.ConfigDirectory, ".oc-fleet-install.stale-config"),
            Path.Combine(harness.ConfigDirectory, "plugins", ".oc-fleet-install.stale-legacy"),
            Path.Combine(harness.DataDirectory, ".oc-fleet-install.stale-data"),
        };
        foreach (var stalePath in stalePaths)
        {
            Directory.CreateDirectory(stalePath);
            File.WriteAllText(Path.Combine(stalePath, "partial.txt"), "partial");
        }

        // Act
        var result = harness.RunInstall(repositoryRoot);

        // Assert
        Assert.True(result.ExitCode == 0, result.StdErr);
        foreach (var stalePath in stalePaths)
        {
            Assert.False(Directory.Exists(stalePath), $"stale staging directory remained: {stalePath}");
        }

        Assert.True(File.Exists(Path.Combine(harness.PluginDirectory, "package.json")));
        AssertNoTransientLeftovers(harness.Home);
    }

    [Theory]
    [InlineData("agents/fleet.md")]
    [InlineData("agents/fleet-loop.md")]
    [InlineData("agents/fleet-worker.md")]
    [InlineData("agents/fleet-reviewer.md")]
    [InlineData("agents/fleet-verifier.md")]
    [InlineData("CHARTER.md")]
    [InlineData("CONTRIBUTING.md")]
    [InlineData("README.md")]
    [InlineData("docs/DELIVERY.md")]
    [InlineData(".github/pull_request_template.md")]
    public void CommitGuidanceAllowsOrdinaryProductWordsAndForbidsPlaceholders(string relativePath)
    {
        // Arrange
        var path = Path.Combine(RepositoryRoot(), relativePath);

        // Act
        var guidance = NormalizeWhitespace(File.ReadAllText(path));

        // Assert
        Assert.Contains(OrdinaryWordsGuidance, guidance, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("task IDs", guidance, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("fleet/", guidance, StringComparison.Ordinal);
        Assert.Contains(".fleet", guidance, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("agents/fleet.md")]
    [InlineData("agents/fleet-loop.md")]
    [InlineData("agents/fleet-worker.md")]
    [InlineData("agents/fleet-reviewer.md")]
    [InlineData("agents/fleet-verifier.md")]
    [InlineData("CHARTER.md")]
    [InlineData("CONTRIBUTING.md")]
    [InlineData("README.md")]
    [InlineData("docs/DELIVERY.md")]
    [InlineData(".github/pull_request_template.md")]
    public void CommitGuidanceDoesNotBanOrdinaryProductWords(string relativePath)
    {
        // Arrange
        var path = Path.Combine(RepositoryRoot(), relativePath);
        string[] overBroadPhrases =
        [
            "the word `fleet`",
            "must not mention fleet",
            "board/status references",
            "task/board/worktree metadata",
        ];

        // Act
        var guidance = NormalizeWhitespace(File.ReadAllText(path));

        // Assert
        foreach (var phrase in overBroadPhrases)
        {
            Assert.DoesNotContain(phrase, guidance, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Theory]
    [InlineData("agents/fleet.md")]
    [InlineData("agents/fleet-loop.md")]
    [InlineData("agents/fleet-worker.md")]
    [InlineData("CHARTER.md")]
    [InlineData("CONTRIBUTING.md")]
    public void CommitGuidanceStillForbidsFabricatedIdentityTrailers(string relativePath)
    {
        // Arrange
        var path = Path.Combine(RepositoryRoot(), relativePath);

        // Act
        var guidance = NormalizeWhitespace(File.ReadAllText(path));

        // Assert
        Assert.Contains("Co-authored-by", guidance, StringComparison.Ordinal);
        Assert.Contains("Signed-off-by", guidance, StringComparison.Ordinal);
        Assert.Contains("fabricated", guidance, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("agents/fleet-reviewer.md")]
    [InlineData("agents/fleet-verifier.md")]
    public void ReviewCommitGuidanceStillBlocksFabricatedIdentityTrailers(string relativePath)
    {
        // Arrange
        var path = Path.Combine(RepositoryRoot(), relativePath);

        // Act
        var guidance = NormalizeWhitespace(File.ReadAllText(path));

        // Assert
        Assert.Contains("fabricated", guidance, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("co-author", guidance, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("sign-off", guidance, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("agents/fleet.md")]
    [InlineData("agents/fleet-loop.md")]
    [InlineData("agents/fleet-worker.md")]
    [InlineData("agents/fleet-reviewer.md")]
    [InlineData("agents/fleet-verifier.md")]
    [InlineData("agents/fleet-scout.md")]
    public void PublicAgentPromptsStayModelFree(string relativePath)
    {
        // Arrange
        var path = Path.Combine(RepositoryRoot(), relativePath);

        // Act
        var prompt = File.ReadAllText(path);

        // Assert
        Assert.DoesNotContain("model:", prompt, StringComparison.Ordinal);
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "OcFleet.slnx")))
        {
            directory = directory.Parent;
        }

        if (directory is null)
        {
            throw new InvalidOperationException("could not locate OcFleet.slnx");
        }

        return directory.FullName;
    }

    private static string NormalizeWhitespace(string value) =>
        string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static string[] FindForbiddenLatitudePhrases(string prompt) =>
        ForbiddenLatitudePhrases
            .Where(phrase => prompt.Contains(phrase, StringComparison.Ordinal))
            .ToArray();

    private static string ExtractBoundary(string prompt)
    {
        var start = prompt.IndexOf(BoundaryStart, StringComparison.Ordinal);
        var end = prompt.IndexOf(BoundaryEnd, StringComparison.Ordinal);
        if (start < 0 || end <= start)
        {
            throw new InvalidOperationException("root-agent-boundary markers are missing or out of order");
        }

        return prompt[(start + BoundaryStart.Length)..end];
    }

    private static void AssertTransientPathsOutsidePluginDiscovery(InstallHarness harness)
    {
        var transientPaths = ReadStubLog(harness.StubLog)
            .Where(path => path.Contains(".oc-fleet-install.", StringComparison.Ordinal)
                || path.Contains(".oc-fleet-backup.", StringComparison.Ordinal))
            .ToArray();
        var pluginDiscoveryDirectory = Path.Combine(harness.ConfigDirectory, "plugins");
        foreach (var path in transientPaths)
        {
            Assert.False(
                path.StartsWith(pluginDiscoveryDirectory + Path.DirectorySeparatorChar, StringComparison.Ordinal),
                $"transient install path appeared under plugin discovery: {path}");
            Assert.True(
                path.StartsWith(harness.ConfigDirectory + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                || path.StartsWith(harness.DataDirectory + Path.DirectorySeparatorChar, StringComparison.Ordinal),
                $"transient install path was outside config and data roots: {path}");
        }

        Assert.NotEmpty(transientPaths);
        AssertNoTransientLeftovers(harness.Home);
    }

    private static void AssertNoTransientLeftovers(string home)
    {
        var leftovers = Directory.EnumerateFileSystemEntries(home, "*", SearchOption.AllDirectories)
            .Where(path =>
            {
                var name = Path.GetFileName(path);
                return name.StartsWith(".oc-fleet-install.", StringComparison.Ordinal)
                    || name.StartsWith(".oc-fleet-backup.", StringComparison.Ordinal);
            })
            .ToArray();
        Assert.Empty(leftovers);
    }

    private static string[] ReadStubLog(string path) =>
        File.Exists(path) ? File.ReadAllLines(path) : [];

    private static void DeleteTree(string directory)
    {
        if (!Directory.Exists(directory))
        {
            return;
        }

        var installedAgents = Path.Combine(directory, ".config", "opencode", "agents");
        if (Directory.Exists(installedAgents))
        {
            foreach (var link in Directory.EnumerateFiles(installedAgents))
            {
                File.Delete(link);
            }
        }

        Directory.Delete(directory, recursive: true);
    }

    private sealed class InstallHarness : IDisposable
    {
        public InstallHarness(bool failPluginCopy = false, bool failPluginSwap = false)
        {
            Home = Path.Combine(Path.GetTempPath(), "oc-fleet-install-" + Guid.NewGuid().ToString("N"));
            ConfigDirectory = Path.Combine(Home, ".config", "opencode");
            PluginDirectory = Path.Combine(ConfigDirectory, "plugins", "oc-fleet");
            DataDirectory = Path.Combine(Home, ".local", "share", "oc-fleet");
            StubLog = Path.Combine(Home, "install-stub.log");
            BashEnv = Path.Combine(Home, "fake-tools.sh");
            Directory.CreateDirectory(Home);
            WriteFakeTools(failPluginCopy, failPluginSwap);
        }

        public string Home { get; }

        public string ConfigDirectory { get; }

        public string PluginDirectory { get; }

        public string DataDirectory { get; }

        public string StubLog { get; }

        public string BashEnv { get; }

        public ProcessResult RunInstall(string repositoryRoot)
        {
            var environment = new Dictionary<string, string?>
            {
                ["HOME"] = Home,
                ["XDG_CONFIG_HOME"] = string.Empty,
                ["OPENCODE_CONFIG_DIR"] = string.Empty,
                ["FLEET_BIN_DIR"] = Path.Combine(Home, "bin"),
                ["BASH_ENV"] = BashEnv,
                ["INSTALL_STUB_LOG"] = StubLog,
                ["PATH"] = Environment.GetEnvironmentVariable("PATH") ?? string.Empty,
            };
            return ProcessRunner.Run("/bin/bash", ["install.sh"], repositoryRoot, 60_000, environment);
        }

        public void Dispose() => DeleteTree(Home);

        private void WriteFakeTools(bool failPluginCopy, bool failPluginSwap)
        {
            var script = new List<string>
            {
                "dotnet() { return 0; }",
                "npm() { return 0; }",
                "record_install_arg() {",
                "  for arg in \"$@\"; do printf '%s\\n' \"$arg\" >> \"$INSTALL_STUB_LOG\"; done",
                "}",
                "cp() {",
                "  record_install_arg \"$@\"",
            };
            if (failPluginCopy)
            {
                script.Add("  case \"$*\" in");
                script.Add("    *\"/plugin/. \"*\".oc-fleet-install.\"*) return 1 ;;");
                script.Add("  esac");
            }

            script.Add("  command -p cp \"$@\"");
            script.Add("}");
            script.Add("mv() {");
            script.Add("  record_install_arg \"$@\"");
            if (failPluginSwap)
            {
                script.Add("  if [ \"$#\" -eq 2 ]; then");
                script.Add("    case \"$1\" in");
                script.Add("      *.oc-fleet-install.*)");
                script.Add("        case \"$2\" in");
                script.Add("          */plugins/oc-fleet) return 1 ;;");
                script.Add("        esac");
                script.Add("        ;;");
                script.Add("    esac");
                script.Add("  fi");
            }

            script.Add("  command -p mv \"$@\"");
            script.Add("}");
            File.WriteAllText(BashEnv, string.Join('\n', script) + "\n");
        }
    }
}
