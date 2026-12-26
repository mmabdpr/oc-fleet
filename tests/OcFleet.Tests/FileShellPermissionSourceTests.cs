using OcFleet.Core;

#pragma warning disable CA1707 // Test names use underscores as readable separators

namespace OcFleet.Tests;

/// <summary>Contract tests for the adapter that reads shell rules through the file port.</summary>
public sealed class FileShellPermissionSourceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "oc-shell-" + Guid.NewGuid().ToString("N"));

    public FileShellPermissionSourceTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static FileShellPermissionSource Source() => new(new SystemFleetFileSystem());

    private void Write(string relative, string text)
    {
        var path = Path.Combine(_dir, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    [Fact]
    public void ReadGlobalRules_JsoncWithCommentsAndTrailingCommas_ReturnsShellRulesInOrder()
    {
        // Arrange
        Write("opencode.jsonc", """
            {
              // global policy
              "permissions": [
                { "action": "read", "resource": "*", "effect": "allow" },
                { "action": "shell", "resource": "*", "effect": "ask" },
                { "action": "shell", "resource": "git status *", "effect": "allow", },
                { "action": "shell", "effect": "allow" },
                "junk",
              ],
            }
            """);

        // Act
        ShellRulesRead read = Source().ReadGlobalRules(_dir);

        // Assert
        Assert.True(read.Found);
        Assert.Null(read.Error);
        Assert.Equal([new ShellRule("*", "ask"), new ShellRule("git status *", "allow")], read.Rules);
    }

    [Fact]
    public void ReadGlobalRules_JsonFallbackWithoutPermissions_ReturnsNoRules()
    {
        // Arrange
        Write("opencode.json", "{\"permissions\": 5}");

        // Act
        ShellRulesRead read = Source().ReadGlobalRules(_dir);

        // Assert
        Assert.True(read.Found);
        Assert.Empty(read.Rules);
    }

    [Fact]
    public void ReadGlobalRules_NonObjectRoot_ReturnsNoRules()
    {
        // Arrange
        Write("opencode.jsonc", "[]");

        // Act
        ShellRulesRead read = Source().ReadGlobalRules(_dir);

        // Assert
        Assert.True(read.Found);
        Assert.Empty(read.Rules);
    }

    [Fact]
    public void ReadGlobalRules_Missing_ReportsNotFound()
    {
        // Arrange / Act
        ShellRulesRead read = Source().ReadGlobalRules(_dir);

        // Assert
        Assert.False(read.Found);
        Assert.Empty(read.Rules);
        Assert.Null(read.Error);
    }

    [Fact]
    public void ReadGlobalRules_Malformed_ReportsErrorWithoutThrowing()
    {
        // Arrange
        Write("opencode.jsonc", "{ not json");

        // Act
        ShellRulesRead read = Source().ReadGlobalRules(_dir);

        // Assert
        Assert.True(read.Found);
        Assert.NotNull(read.Error);
        Assert.Empty(read.Rules);
    }

    [Fact]
    public void ReadWorkerRules_Missing_ReportsNotFound()
    {
        // Arrange / Act
        ShellRulesRead read = Source().ReadWorkerRules(_dir);

        // Assert
        Assert.False(read.Found);
    }

    [Fact]
    public void ReadWorkerRules_Unreadable_ReportsErrorWithoutThrowing()
    {
        // Arrange
        Write("agents/fleet-worker.md", "---\n---\n");
        var files = new RecordingFileSystem { BeforeReadAllText = _ => throw new UnauthorizedAccessException("denied") };

        // Act
        ShellRulesRead read = new FileShellPermissionSource(files).ReadWorkerRules(_dir);

        // Assert
        Assert.Equal("denied", read.Error);
    }

    [Fact]
    public void ReadWorkerRules_Frontmatter_ReturnsOnlyShellRulesBeforeBody()
    {
        // Arrange
        Write("agents/fleet-worker.md", "---\npermissions:\n  - action: read\n    resource: \"*\"\n    effect: allow\n"
            + "  - action: shell\n    resource: \"*\"\n    effect: allow\n"
            + "  - action: shell\n    resource: \"git push*\"\n    effect: deny\n"
            + "  - action: shell\n    effect: deny\n---\n  - action: shell\n    resource: \"body\"\n    effect: deny\n");

        // Act
        ShellRulesRead read = Source().ReadWorkerRules(_dir);

        // Assert
        Assert.Equal([new ShellRule("*", "allow"), new ShellRule("git push*", "deny")], read.Rules);
    }

    [Fact]
    public void ShippedWorkerAgent_AllowsCommitProbesAndDeniesPush()
    {
        // Arrange
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(directory.FullName, "OcFleet.slnx")))
        {
            directory = directory.Parent!;
        }

        Write("agents/fleet-worker.md", File.ReadAllText(Path.Combine(directory.FullName, "agents", "fleet-worker.md")));
        IReadOnlyList<ShellRule> rules = Source().ReadWorkerRules(_dir).Rules;

        // Act
        IReadOnlyList<ShellProbeResult> probes = WorkerShellPolicy.Evaluate([new ShellRule("*", "ask")], rules);
        ShellProbeResult push = WorkerShellPolicy.EvaluateCommand(rules, "git push origin main");
        ShellProbeResult pushWithDirectory = WorkerShellPolicy.EvaluateCommand(rules, "git -C /w push origin main");

        // Assert
        Assert.All(probes, probe => Assert.Equal("allow", probe.Effect));
        Assert.Equal("deny", push.Effect);
        Assert.Equal("deny", pushWithDirectory.Effect);
    }

    [Theory]
    [InlineData("git push origin main", "deny")]
    [InlineData("git -C d push origin", "deny")]
    [InlineData("git --no-pager push", "deny")]
    [InlineData("git -C repo commit -m \"fix: push the retry\"", "allow")]
    public void ShippedWorkerAgent_ResolvesPushVariants(string command, string expected)
    {
        // Arrange
        ShellRule[] rules = ShippedWorkerRules();

        // Act
        ShellProbeResult result = WorkerShellPolicy.EvaluateCommand(rules, command);

        // Assert
        Assert.Equal(expected, result.Effect);
    }

    [Fact]
    public void ShippedWorkerAgent_DoctorProbesGitDirectoryCommitWithPushInMessage()
    {
        // Arrange
        const string command = "git -C repo commit -m \"fix: push the retry\"";
        ShellRule[] rules = ShippedWorkerRules();

        // Act
        IReadOnlyList<ShellProbeResult> probes = WorkerShellPolicy.Evaluate([new ShellRule("*", "ask")], rules);

        // Assert
        Assert.Equal("allow", Assert.Single(probes, probe => probe.Command == command).Effect);
    }

    [Theory]
    [InlineData("git -c user.name=x push origin")]
    [InlineData("git --git-dir=x push origin")]
    public void ShippedWorkerAgent_DoesNotMatchUnanchoredPushForms(string command)
    {
        // Arrange: characterizes a documented limit; no anchored deny rule can match these forms.
        ShellRule[] rules = ShippedWorkerRules();

        // Act
        ShellProbeResult result = WorkerShellPolicy.EvaluateCommand(rules, command);

        // Assert
        Assert.Equal("allow", result.Effect);
        Assert.Null(result.BlockingRule);
    }

    private ShellRule[] ShippedWorkerRules()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(directory.FullName, "OcFleet.slnx")))
        {
            directory = directory.Parent!;
        }

        Write("agents/fleet-worker.md", File.ReadAllText(Path.Combine(directory.FullName, "agents", "fleet-worker.md")));
        return [new ShellRule("*", "ask"), .. Source().ReadWorkerRules(_dir).Rules];
    }
}
