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
        var home = Path.Combine(Path.GetTempPath(), "oc-fleet-install-" + Guid.NewGuid().ToString("N"));
        var stubBin = Path.Combine(home, "stub-bin");
        Directory.CreateDirectory(stubBin);
        WriteExecutable(stubBin, "dotnet");
        WriteExecutable(stubBin, "npm");
        var environment = new Dictionary<string, string?>
        {
            ["HOME"] = home,
            ["XDG_CONFIG_HOME"] = string.Empty,
            ["OPENCODE_CONFIG_DIR"] = string.Empty,
            ["FLEET_BIN_DIR"] = Path.Combine(home, "bin"),
            ["PATH"] = stubBin + Path.PathSeparator + (Environment.GetEnvironmentVariable("PATH") ?? string.Empty),
        };

        try
        {
            // Act
            var result = ProcessRunner.Run("/bin/bash", ["install.sh"], repositoryRoot, 60_000, environment);

            // Assert
            Assert.True(result.ExitCode == 0, result.StdErr);
            var installedAgents = Path.Combine(home, ".config", "opencode", "agents");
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
        finally
        {
            DeleteTree(home);
        }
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

    private static void WriteExecutable(string directory, string name)
    {
        var path = Path.Combine(directory, name);
        File.WriteAllText(path, "#!/bin/sh\nexit 0\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                path,
                UnixFileMode.UserRead
                | UnixFileMode.UserWrite
                | UnixFileMode.UserExecute
                | UnixFileMode.GroupRead
                | UnixFileMode.GroupExecute
                | UnixFileMode.OtherRead
                | UnixFileMode.OtherExecute);
        }
    }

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
}
