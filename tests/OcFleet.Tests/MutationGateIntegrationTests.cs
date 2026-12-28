using Microsoft.Data.Sqlite;
using OcFleet.Core;
using OcFleet.Engine;
using TaskStatus = OcFleet.Core.TaskStatus;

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
    private const string ActiveEntryProof = "echo plugin/gui/init.js";

    private const string ActiveEntryBody =
        "Active-entry:\n"
        + "Entry: plugin/gui/init.js\n"
        + "Proof: " + ActiveEntryProof + "\n";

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

    private const string ZeroMatchTest =
        "namespace FixtureTests;\n"
        + "\n"
        + "public sealed class AttemptBudgetTests\n"
        + "{\n"
        + "}\n";

    // Test kind: true external-boundary integration test through the engine
    // composition root over real git, SQLite, filesystem, and a recording
    // process runner.
    [Fact]
    public void CompositionOpenRejectsUnmappedChangedFileWithUnavailableAndLeavesStatusUnchanged()
    {
        // Arrange
        using var repo = new TempRepo();
        var runner = new RecordingProcessRunner();
        IEngineBoard board = OpenGateBoard(repo, runner);
        FleetTask task = AddClaimedTask(board);
        var head = TempRepo.CommitInWorktree(
            task.Worktree!,
            ("src/Unmapped.cs", AttemptBudgetSource));

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => board.Submit(task.Id, "summary", head, ActiveEntryProof, ["Submitted.BogusTests"]));

        // Assert
        Assert.Equal(MutationGateModes.Unavailable, error.Code);
        Assert.Contains("src/Unmapped.cs", error.Message, StringComparison.Ordinal);
        Assert.Empty(runner.RunCalls);
        Assert.Equal(TaskStatus.Doing, board.GetTask(task.Id, includeReviews: false, includeAttachments: false).Status);
    }

    // Test kind: true external-boundary integration test through the engine
    // composition root over real git, SQLite, filesystem, and a recording
    // process runner.
    [Fact]
    public void CompositionOpenIgnoresSubmittedTestNamesAndUsesEngineMappedFilter()
    {
        // Arrange
        using var repo = new TempRepo();
        RecordingProcessRunner runner = new RecordingProcessRunner()
            .Respond(new ProcessResult(0, string.Empty, string.Empty))
            .Respond(new ProcessResult(0, string.Empty, string.Empty))
            .Respond(new ProcessResult(0, string.Empty, string.Empty))
            .Respond(new ProcessResult(0, string.Empty, string.Empty))
            .Respond(new ProcessResult(1, string.Empty, string.Empty));
        IEngineBoard board = OpenGateBoard(repo, runner);
        FleetTask task = AddClaimedTask(board);
        var head = TempRepo.CommitInWorktree(
            task.Worktree!,
            ("src/AttemptBudget.cs", AttemptBudgetSource),
            ("tests/OcFleet.Tests/AttemptBudgetTests.cs", BehaviorTest));

        // Act
        FleetTask submitted = board.Submit(task.Id, "summary", head, ActiveEntryProof, ["Bogus.SubmittedTests"]);

        // Assert
        Assert.Equal(TaskStatus.Review, submitted.Status);
        FleetTask refreshed = board.GetTask(task.Id, includeReviews: true, includeAttachments: false);
        TaskEventRecord submittedEvent = refreshed.Events!.Single(item => item.Kind == "submitted");
        Assert.Equal(
            ["Bogus.SubmittedTests"],
            submittedEvent.Data.GetProperty("tests").EnumerateArray().Select(item => item.GetString()));
        Assert.Equal(4, runner.RunCalls.Count);
        ProcessRunCall[] testCalls = runner.RunCalls.Where(call => call.Arguments.Contains("test")).ToArray();
        Assert.Equal(2, testCalls.Length);
        Assert.All(testCalls, call =>
        {
            var filterIndex = Array.IndexOf(call.Arguments, "--filter");
            Assert.True(filterIndex >= 0);
            Assert.Equal("FullyQualifiedName~FixtureTests.AttemptBudgetTests.", call.Arguments[filterIndex + 1]);
        });
        Assert.DoesNotContain(
            runner.RunCalls,
            call => Array.Exists(call.Arguments, argument => argument.Contains("Bogus", StringComparison.Ordinal)));
    }

    // Test kind: true external-boundary integration test over git, filesystem,
    // and the dotnet test process.
    [Fact]
    public void SeededImplementationMirroringTestIsRejectedWithMutationSurvived()
    {
        // Arrange
        using var repo = new TempRepo();
        var head = repo.CommitAttemptBudget("T-1", MirroringTest);
        var reporter = new RecordingReporter();
        MutationGate gate = CreateGate(repo.Root, reporter);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => gate.Check("T-1", head));

        // Assert
        Assert.Equal(MutationGateModes.Survived, error.Code);
        Assert.Contains("T-1", error.Message, StringComparison.Ordinal);
        Assert.Contains("src/AttemptBudget.cs", error.Message, StringComparison.Ordinal);
        Assert.Contains("line 4", error.Message, StringComparison.Ordinal);
        Assert.Contains("< to <=", error.Message, StringComparison.Ordinal);
        Assert.Contains("FixtureTests.AttemptBudgetTests.", error.Message, StringComparison.Ordinal);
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
        MutationGate gate = CreateGate(repo.Root, reporter);

        // Act
        MutationGateReport? report = gate.Check("T-1", head);

        // Assert
        Assert.NotNull(report);
        Assert.Equal(["src/AttemptBudget.cs"], report.Files);
        Assert.Equal(1, report.Selected);
        Assert.Equal(1, report.Killed);
        Assert.Equal(0, report.Discarded);
        (string TaskId, MutationGateReport Report) reported = Assert.Single(reporter.Reports);
        Assert.Equal("T-1", reported.TaskId);
        Assert.Equal(report, reported.Report);
        Assert.Equal(1, repo.WorktreeCount());
    }

    // Test kind: true external-boundary integration test over git, filesystem,
    // and the dotnet test process.
    [Fact]
    public void ZeroMatchMappedFilterFailsUnavailable()
    {
        // Arrange
        using var repo = new TempRepo();
        var head = repo.CommitAttemptBudget("T-1", ZeroMatchTest);
        var reporter = new RecordingReporter();
        MutationGate gate = CreateGate(repo.Root, reporter);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => gate.Check("T-1", head));

        // Assert
        Assert.Equal(MutationGateModes.Unavailable, error.Code);
        Assert.Contains("baseline test", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(reporter.Reports);
        Assert.Equal(1, repo.WorktreeCount());
    }

    // Test kind: true external-boundary integration test over SQLite and the
    // filesystem through the board mutation-gate source.
    [Theory]
    [InlineData("fail", MutationGateMode.Fail)]
    [InlineData("off", MutationGateMode.Off)]
    public void BoardMutationGateSourceReadsModeFromBoardConfig(string configured, MutationGateMode expected)
    {
        // Arrange
        var root = Path.Combine(Path.GetTempPath(), "oc-fleet-mutation-source-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, ".fleet"));
        try
        {
            new FleetDbContextFactory(root, create: true).EnsureCreated();
            FleetBoard board = TestBoards.Open(root);
            board.BindConfig(new FleetConfig { MutationGate = configured });
            var source = new FleetBoardMutationGateSource(board);

            // Act
            MutationGateMode mode = source.Mode();

            // Assert
            Assert.Equal(expected, mode);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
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
        using IMutationFixture fixture = port.Create("T-2", head);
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
        using IMutationFixture fixture = port.Create("T-2", head);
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
        IMutationFixture fixture = port.Create("T-2", head);
        var root = fixture.Root;

        // Act
        fixture.Dispose();

        // Assert
        Assert.False(Directory.Exists(root));
        Assert.Equal(1, repo.WorktreeCount());
    }

    private static IEngineBoard OpenGateBoard(TempRepo repo, RecordingProcessRunner runner)
    {
        _ = FleetInitializer.Initialize(repo.Root, TestClocks.Real(), new SystemGitProbe(), TestFiles.FileSystem);
        var source = new FleetBoardSource(
            new FleetRootPaths(TestFiles.FileSystem),
            TestBoards.Source(new SystemGitProbe()),
            TestClocks.Real(),
            TestFiles.FileSystem,
            new SystemGitProbe(),
            runner);
        IEngineBoard board = source.Open(repo.Root) ?? throw new InvalidOperationException("board did not open");
        var config = FleetConfig.Load(repo.Root, TestFiles.FileSystem);
        config.MutationGate = "fail";
        config.TddEnabled = false;
        config.Wip.Doing = 4;
        config.ActiveEntry.Proofs["fixture-proof"] = ActiveEntryProof;
        config.ActiveEntry.ApprovedProofs.Add("fixture-proof");
        board.BindConfig(config);
        return board;
    }

    private static FleetTask AddClaimedTask(IEngineBoard board)
    {
        FleetTask task = board.AddTask(new AddTaskRequest
        {
            Title = "Mutation gate task",
            Body = ActiveEntryBody,
            Acceptance = "done",
            Size = TaskSize.S,
            Touches = ["src/AttemptBudget.cs"],
            Ready = true,
        });
        return board.ClaimTask(task.Id, "worker", null, null);
    }

    private static MutationGate CreateGate(string repoRoot, IMutationGateReporter reporter) =>
        new(
            new FixedSource(MutationGateMode.Fail),
            new GitMutationDiffSource(new SystemGitProbe(), repoRoot, () => "main"),
            new GitMutationTestMap(new SystemGitProbe(), repoRoot),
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
            Directory.CreateDirectory(Path.Combine(Root, "plugin", "gui"));
            File.WriteAllText(Path.Combine(Root, "plugin", "gui", "init.js"), "export const entry = true;\n");
            GitRunner.Ensure(Root, "add", "README.md", "plugin/gui/init.js");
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

        public static string CommitInWorktree(string worktree, params (string Path, string Content)[] files)
        {
            for (var index = 0; index < files.Length; index++)
            {
                var fullPath = Path.Combine(worktree, files[index].Path.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
                File.WriteAllText(fullPath, files[index].Content);
            }

            for (var index = 0; index < files.Length; index++)
            {
                GitRunner.Ensure(worktree, "add", "--", files[index].Path);
            }

            GitRunner.Ensure(worktree, "-c", "commit.gpgsign=false", "commit", "-q", "-m", "task");
            return GitRunner.Out(worktree, ["rev-parse", "HEAD"])
                   ?? throw new InvalidOperationException("commit head is missing");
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
