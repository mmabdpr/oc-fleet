using OcFleet.Core;

namespace OcFleet.Tests;

/// <summary>
/// True external-boundary integration tests: a hermetic temporary git
/// repository, the real git diff and worktree fixture adapters, the real
/// filesystem, and the real dotnet build/test process boundary. The seeded
/// AttemptBudget fixture proves that an implementation-mirroring test lets the
/// mutant survive and is rejected, while a behavior test kills the defect.
/// </summary>
public sealed class MutationGateIntegrationTests
{
    private const string AttemptBudgetSource =
        "namespace Fixture;\n"
        + "public static class AttemptBudget\n"
        + "{\n"
        + "    public static bool CanRetry(int attempt) => attempt < 3;\n"
        + "}\n";

    private const string TestProject =
        "<Project Sdk=\"Microsoft.NET.Sdk\">\n"
        + "  <PropertyGroup>\n"
        + "    <TargetFramework>net11.0</TargetFramework>\n"
        + "    <Nullable>enable</Nullable>\n"
        + "    <ImplicitUsings>enable</ImplicitUsings>\n"
        + "    <IsPackable>false</IsPackable>\n"
        + "    <IsTestProject>true</IsTestProject>\n"
        + "    <NuGetAudit>false</NuGetAudit>\n"
        + "  </PropertyGroup>\n"
        + "  <ItemGroup>\n"
        + "    <PackageReference Include=\"Microsoft.NET.Test.Sdk\" Version=\"17.14.1\" />\n"
        + "    <PackageReference Include=\"xunit\" Version=\"2.9.3\" />\n"
        + "    <PackageReference Include=\"xunit.runner.visualstudio\" Version=\"3.1.5\" />\n"
        + "  </ItemGroup>\n"
        + "  <ItemGroup>\n"
        + "    <Compile Include=\"../../src/AttemptBudget.cs\" Link=\"AttemptBudget.cs\" />\n"
        + "  </ItemGroup>\n"
        + "</Project>\n";

    private const string MirroringTest =
        "using Fixture;\n"
        + "using Xunit;\n"
        + "\n"
        + "namespace FixtureTests;\n"
        + "\n"
        + "public sealed class AttemptBudgetTests\n"
        + "{\n"
        + "    [Theory]\n"
        + "    [InlineData(0)]\n"
        + "    [InlineData(1)]\n"
        + "    [InlineData(2)]\n"
        + "    public void CanRetryMirrorsTheImplementationComparison(int attempt)\n"
        + "    {\n"
        + "        var expected = attempt < 3;\n"
        + "        Assert.Equal(expected, AttemptBudget.CanRetry(attempt));\n"
        + "    }\n"
        + "}\n";

    private const string BehaviorTest =
        "using Fixture;\n"
        + "using Xunit;\n"
        + "\n"
        + "namespace FixtureTests;\n"
        + "\n"
        + "public sealed class AttemptBudgetTests\n"
        + "{\n"
        + "    [Theory]\n"
        + "    [InlineData(0, true)]\n"
        + "    [InlineData(1, true)]\n"
        + "    [InlineData(2, true)]\n"
        + "    [InlineData(3, false)]\n"
        + "    public void CanRetryAllowsThreeAttemptsAndRejectsTheFourth(int attempt, bool expected)\n"
        + "    {\n"
        + "        Assert.Equal(expected, AttemptBudget.CanRetry(attempt));\n"
        + "    }\n"
        + "}\n";

    // Test kind: true external-boundary integration test over git, filesystem,
    // and the dotnet test process.
    [Fact]
    public void SeededImplementationMirroringTestIsRejectedWithMutationSurvived()
    {
        // Arrange
        using var repo = new TempRepo();
        var head = repo.CommitAttemptBudget("T-1", MirroringTest);
        var reporter = new RecordingReporter();
        var gate = CreateGate(repo.Root, reporter);

        // Act
        var error = Assert.Throws<FleetException>(
            () => gate.Check("T-1", head, ["FixtureTests.AttemptBudgetTests"]));

        // Assert
        Assert.Equal(MutationGateModes.Survived, error.Code);
        Assert.Contains("T-1", error.Message, StringComparison.Ordinal);
        Assert.Contains("src/AttemptBudget.cs", error.Message, StringComparison.Ordinal);
        Assert.Contains("line 4", error.Message, StringComparison.Ordinal);
        Assert.Contains("< to <=", error.Message, StringComparison.Ordinal);
        Assert.Contains("FixtureTests.AttemptBudgetTests", error.Message, StringComparison.Ordinal);
        Assert.Empty(reporter.Reports);
        Assert.Equal(1, repo.WorktreeCount());
    }

    // Test kind: true external-boundary integration test over git, filesystem,
    // and the dotnet test process.
    [Fact]
    public void BehaviorTestKillsTheSeededMutant()
    {
        // Arrange
        using var repo = new TempRepo();
        var head = repo.CommitAttemptBudget("T-1", BehaviorTest);
        var reporter = new RecordingReporter();
        var gate = CreateGate(repo.Root, reporter);

        // Act
        var report = gate.Check("T-1", head, ["FixtureTests.AttemptBudgetTests"]);

        // Assert
        Assert.NotNull(report);
        Assert.Equal(["src/AttemptBudget.cs"], report.Files);
        Assert.Equal(1, report.Selected);
        Assert.Equal(1, report.Killed);
        Assert.Equal(0, report.Discarded);
        var reported = Assert.Single(reporter.Reports);
        Assert.Equal("T-1", reported.TaskId);
        Assert.Equal(report, reported.Report);
        Assert.Equal(1, repo.WorktreeCount());
    }

    // Test kind: true external-boundary integration test over git and the
    // real worktree fixture.
    [Fact]
    public void RealWorktreeFixtureChecksOutHeadAndAppliesOneLine()
    {
        // Arrange
        using var repo = new TempRepo();
        var head = repo.CommitFile("T-2", "src/Sample.cs", "line one\nline two\nline three\n");
        var port = new GitWorktreeMutationFixture(new SystemGitProbe(), new SystemFleetFileSystem(), repo.Root);
        using var fixture = port.Create("T-2", head);
        var path = Path.Combine(fixture.Root, "src", "Sample.cs");

        // Act
        fixture.Apply("src/Sample.cs", 2, "changed two");

        // Assert
        Assert.NotEqual(repo.Root, fixture.Root);
        Assert.Equal("line one\nchanged two\nline three\n", File.ReadAllText(path));
    }

    // Test kind: true external-boundary integration test over git and the
    // real worktree fixture.
    [Fact]
    public void RealWorktreeFixtureRestoresOneLine()
    {
        // Arrange
        using var repo = new TempRepo();
        var head = repo.CommitFile("T-2", "src/Sample.cs", "line one\nline two\nline three\n");
        var port = new GitWorktreeMutationFixture(new SystemGitProbe(), new SystemFleetFileSystem(), repo.Root);
        using var fixture = port.Create("T-2", head);
        var path = Path.Combine(fixture.Root, "src", "Sample.cs");
        fixture.Apply("src/Sample.cs", 2, "changed two");

        // Act
        fixture.Restore();

        // Assert
        Assert.Equal("line one\nline two\nline three\n", File.ReadAllText(path));
    }

    // Test kind: true external-boundary integration test over git and the
    // real worktree fixture.
    [Fact]
    public void RealWorktreeFixtureDisposeRemovesTheWorktree()
    {
        // Arrange
        using var repo = new TempRepo();
        var head = repo.CommitFile("T-2", "src/Sample.cs", "line one\nline two\nline three\n");
        var port = new GitWorktreeMutationFixture(new SystemGitProbe(), new SystemFleetFileSystem(), repo.Root);
        var fixture = port.Create("T-2", head);
        var root = fixture.Root;

        // Act
        fixture.Dispose();

        // Assert
        Assert.False(Directory.Exists(root));
        Assert.Equal(1, repo.WorktreeCount());
    }

    private static MutationGate CreateGate(string repoRoot, IMutationGateReporter reporter) =>
        new(
            new FixedSource(MutationGateMode.Fail),
            new GitMutationDiffSource(new SystemGitProbe(), repoRoot, () => "main"),
            new GitWorktreeMutationFixture(new SystemGitProbe(), new SystemFleetFileSystem(), repoRoot),
            new DotnetMutationTestProcess(new SystemProcessRunner()),
            reporter,
            TestClocks.Real());

    private sealed class FixedSource(MutationGateMode mode) : IMutationGateSource
    {
        public MutationGateMode Mode() => mode;
    }

    private sealed class RecordingReporter : IMutationGateReporter
    {
        public List<(string TaskId, MutationGateReport Report)> Reports { get; } = [];

        public void Report(string taskId, MutationGateReport report) => Reports.Add((taskId, report));
    }

    private sealed class TempRepo : IDisposable
    {
        public TempRepo()
        {
            Root = Path.Combine(
                Path.GetTempPath(),
                "oc-fleet-mutation-gate-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            GitRunner.Ensure(Root, "init", "-q", "--initial-branch=main");
            GitRunner.Ensure(Root, "config", "user.email", "fleet@example.test");
            GitRunner.Ensure(Root, "config", "user.name", "Fleet Test");
            GitRunner.Ensure(Root, "config", "commit.gpgsign", "false");
            File.WriteAllText(Path.Combine(Root, "README.md"), "base\n");
            GitRunner.Ensure(Root, "add", "README.md");
            GitRunner.Ensure(Root, "-c", "commit.gpgsign=false", "commit", "-q", "-m", "initial");
        }

        public string Root { get; }

        public string CommitAttemptBudget(string taskId, string testSource)
        {
            GitRunner.Ensure(Root, "checkout", "-q", "-b", FleetBoard.BranchName(taskId));
            Write("src/AttemptBudget.cs", AttemptBudgetSource);
            Write("tests/OcFleet.Tests/OcFleet.Tests.csproj", TestProject);
            Write("tests/OcFleet.Tests/AttemptBudgetTests.cs", testSource);
            return Commit();
        }

        public string CommitFile(string taskId, string path, string content)
        {
            GitRunner.Ensure(Root, "checkout", "-q", "-b", FleetBoard.BranchName(taskId));
            Write(path, content);
            return Commit();
        }

        public int WorktreeCount() =>
            GitRunner.Run(Root, "worktree", "list", "--porcelain")
                .StdOut
                .Split('\n')
                .Count(line => line.StartsWith("worktree ", StringComparison.Ordinal));

        public void Dispose()
        {
            try
            {
                Directory.Delete(Root, recursive: true);
            }
            catch (IOException)
            {
                // A leftover temporary repository is harmless.
            }
            catch (UnauthorizedAccessException)
            {
                // A leftover temporary repository is harmless.
            }
        }

        private void Write(string relativePath, string content)
        {
            var path = Path.Combine(Root, relativePath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }

        private string Commit()
        {
            GitRunner.Ensure(Root, "add", ".");
            GitRunner.Ensure(Root, "-c", "commit.gpgsign=false", "commit", "-q", "-m", "task");
            return GitRunner.Out(Root, ["rev-parse", "HEAD"])
                   ?? throw new InvalidOperationException("commit head is missing");
        }
    }
}
