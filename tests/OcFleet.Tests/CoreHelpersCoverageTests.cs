using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using OcFleet.Core;
using TaskStatus = OcFleet.Core.TaskStatus;

namespace OcFleet.Tests;

// State-based tests cover path/config value behavior; collaboration tests drive
// the internal git, filesystem, and clock ports; real git and SQLite fixtures
// exercise the external boundaries at their edges.

public sealed class FleetRootCoverageTests
{
    [Fact]
    public void PathHelpersComposeTheFleetLayout()
    {
        var root = Path.Combine(Path.GetTempPath(), "fleet-path-root");

        Assert.Equal(Path.Combine(root, ".fleet", "board.sqlite3"), FleetRoot.BoardPath(root));
        Assert.Equal(Path.Combine(root, ".fleet", "rules.json"), FleetRoot.RulesPath(root));
        Assert.Equal(Path.Combine(root, ".fleet", "RULES.md"), FleetRoot.RulesMarkdownPath(root));
        Assert.Equal(Path.Combine(root, ".fleet", "rules-review.json"), FleetRoot.RuleReviewsPath(root));
        Assert.Equal(Path.Combine(root, ".fleet", "board-review.json"), FleetRoot.BoardReviewsPath(root));
        Assert.Equal(Path.Combine(root, ".fleet", "archives.json"), FleetRoot.ArchivesPath(root));
        Assert.Equal(Path.Combine(root, ".fleet", "deliveries.json"), FleetRoot.DeliveriesPath(root));
        Assert.Equal(Path.Combine(root, ".fleet", "deliveries.lock"), FleetRoot.DeliveriesLockPath(root));
        Assert.Equal(Path.Combine(root, ".fleet", "postmortems.json"), FleetRoot.PostmortemsPath(root));
        Assert.Equal(Path.Combine(root, ".fleet", "POSTMORTEMS.md"), FleetRoot.PostmortemsMarkdownPath(root));
        Assert.Equal(Path.Combine(root, ".fleet", "loop"), FleetRoot.LoopDir(root));
        Assert.Equal(Path.Combine(root, ".fleet", "loop", "state.json"), FleetRoot.LoopStatePath(root));
        Assert.Equal(Path.Combine(root, ".fleet", "loop", "paused"), FleetRoot.PausePath(root));
        Assert.Equal(Path.Combine(root, ".fleet", "loop", "ticker.json"), FleetRoot.TickerPath(root));
        Assert.Equal(Path.Combine(root, ".fleet", "loop", "ticker.lock"), FleetRoot.TickerLockPath(root));
        Assert.Equal(Path.Combine(root, ".fleet", "sync"), FleetRoot.SyncDir(root));
        Assert.Equal(Path.Combine(root, ".fleet", "sync", "config.json"), FleetRoot.SyncConfigPath(root));
        Assert.Equal(Path.Combine(root, ".fleet", "sync", "links.json"), FleetRoot.SyncLinksPath(root));
        Assert.Equal(Path.Combine(root, ".fleet", "sync", "events.jsonl"), FleetRoot.SyncEventsPath(root));
        Assert.Equal(Path.Combine(root, ".fleet", "sync", "state.json"), FleetRoot.SyncStatePath(root));
        Assert.Equal(Path.Combine(root, ".fleet", "sync", "sync.lock"), FleetRoot.SyncLockPath(root));
    }

    [Fact]
    public void HasBoardDetectsMissingEmptyInvalidAndValidBoards()
    {
        using var temp = new TempDirectory();

        Assert.False(FleetRoot.HasBoard(temp.Root, TestFiles.FileSystem));

        var board = FleetRoot.BoardPath(temp.Root);
        Directory.CreateDirectory(Path.GetDirectoryName(board)!);
        File.WriteAllText(board, string.Empty);
        Assert.False(FleetRoot.HasBoard(temp.Root, TestFiles.FileSystem));

        File.WriteAllText(board, "not a sqlite database");
        Assert.False(FleetRoot.HasBoard(temp.Root, TestFiles.FileSystem));

        File.Delete(board);
        CoreTestHelpers.CreateBoard(temp.Root);
        Assert.True(FleetRoot.HasBoard(temp.Root, TestFiles.FileSystem));
    }

    [Fact]
    public void HasBoardRequiresTheTasksTable()
    {
        using var temp = new TempDirectory();
        var board = FleetRoot.BoardPath(temp.Root);
        Directory.CreateDirectory(Path.GetDirectoryName(board)!);

        using (var connection = new SqliteConnection($"Data Source={board}"))
        {
            connection.Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = "CREATE TABLE other (id INTEGER)";
            _ = command.ExecuteNonQuery();
        }

        Assert.False(FleetRoot.HasBoard(temp.Root, TestFiles.FileSystem));
    }

    [Fact]
    public void ExpandHomeExpandsOnlyTildePrefixes()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        Assert.Equal(home, FleetRoot.ExpandHome("~"));
        Assert.Equal(Path.Combine(home, "nested", "path"), FleetRoot.ExpandHome("~/nested/path"));
        Assert.Equal("/absolute/path", FleetRoot.ExpandHome("/absolute/path"));
        Assert.Equal("relative/path", FleetRoot.ExpandHome("relative/path"));
        Assert.Equal(string.Empty, FleetRoot.ExpandHome(string.Empty));
    }

    [Fact]
    public void ResolveForInitUsesCurrentDirectoryAndExplicitRoots()
    {
        var current = Path.GetFullPath(Environment.CurrentDirectory);
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        Assert.Equal(current, FleetRoot.ResolveForInit());
        Assert.Equal(current, FleetRoot.ResolveForInit("   "));
        Assert.Equal(Path.GetFullPath("relative/path"), FleetRoot.ResolveForInit("relative/path"));
        Assert.Equal(Path.GetFullPath(home), FleetRoot.ResolveForInit("~"));
        Assert.Equal(Path.GetFullPath(Path.Combine(home, "nested")), FleetRoot.ResolveForInit("~/nested"));
    }

    [Fact]
    public void FindReturnsExplicitRootAndRejectsMissingBoard()
    {
        using var board = new TempDirectory();
        CoreTestHelpers.CreateBoard(board.Root);
        Assert.Equal(board.Root, FleetRoot.Find(board.Root, new SystemGitProbe(), TestFiles.FileSystem));

        using var empty = new TempDirectory();
        FleetException error = Assert.Throws<FleetException>(() => FleetRoot.Find(empty.Root, new SystemGitProbe(), TestFiles.FileSystem));
        Assert.Equal("not_initialized", error.Code);
    }

    [Fact]
    public void FindUsesEnvironmentRootWhenItHasBoard()
    {
        using var board = new TempDirectory();
        CoreTestHelpers.CreateBoard(board.Root);
        using var other = new TempDirectory();

        var found = FleetRoot.Find(null, board.Root, other.Root, new FakeGitProbe { CommonDir = null }, TestFiles.FileSystem);

        Assert.Equal(board.Root, found);
    }

    [Fact]
    public void FindIgnoresEnvironmentRootWithoutBoardAndWalksUp()
    {
        using var board = new TempDirectory();
        CoreTestHelpers.CreateBoard(board.Root);
        var nested = Path.Combine(board.Root, "nested", "deeper");
        Directory.CreateDirectory(nested);
        using var other = new TempDirectory();

        var found = FleetRoot.Find("   ", other.Root, nested, new FakeGitProbe { CommonDir = null }, TestFiles.FileSystem);

        Assert.Equal(board.Root, found);
    }

    [Fact]
    public void FindUsesGitCommonDirectoryWhenNoAncestorHasBoard()
    {
        using var board = new TempDirectory();
        CoreTestHelpers.CreateBoard(board.Root);
        using var current = new TempDirectory();

        var found = FleetRoot.Find(
            null,
            null,
            current.Root,
            new FakeGitProbe { CommonDir = Path.Combine(board.Root, ".git") },
            TestFiles.FileSystem);

        Assert.Equal(board.Root, found);
    }

    [Fact]
    public void FindRejectsGitCommonDirectoryWithoutBoard()
    {
        using var current = new TempDirectory();
        using var other = new TempDirectory();

        FleetException error = Assert.Throws<FleetException>(() => FleetRoot.Find(
            null,
            null,
            current.Root,
            new FakeGitProbe { CommonDir = Path.Combine(other.Root, ".git") },
            TestFiles.FileSystem));

        Assert.Equal("not_initialized", error.Code);
    }

    [Fact]
    public void FindRejectsGitCommonDirectoryWithoutParent()
    {
        using var current = new TempDirectory();

        FleetException error = Assert.Throws<FleetException>(() => FleetRoot.Find(
            null,
            null,
            current.Root,
            new FakeGitProbe { CommonDir = Path.GetPathRoot(current.Root) },
            TestFiles.FileSystem));

        Assert.Equal("not_initialized", error.Code);
    }

    [Fact]
    public void FindIgnoresBlankGitCommonDirectory()
    {
        using var current = new TempDirectory();

        Assert.Throws<FleetException>(() => FleetRoot.Find(
            null,
            null,
            current.Root,
            new FakeGitProbe { CommonDir = "   " },
            TestFiles.FileSystem));
        Assert.Throws<FleetException>(() => FleetRoot.Find(
            null,
            null,
            current.Root,
            new FakeGitProbe { CommonDir = null },
            TestFiles.FileSystem));
    }

    [Fact]
    public void CanonicalRootUsesGitCommonDirectoryParent()
    {
        using var root = new TempDirectory();

        var canonical = FleetRoot.CanonicalRoot(
            root.Root,
            new FakeGitProbe { CommonDir = Path.Combine(root.Root, ".git") });

        Assert.Equal(root.Root, canonical);
    }

    [Fact]
    public void CanonicalRootFallsBackWhenCommonDirectoryIsMissingOrRoot()
    {
        using var root = new TempDirectory();
        var expected = Path.GetFullPath(root.Root);

        Assert.Equal(expected, FleetRoot.CanonicalRoot(root.Root, new SystemGitProbe()));
        Assert.Equal(expected, FleetRoot.CanonicalRoot(root.Root, new FakeGitProbe { CommonDir = null }));
        Assert.Equal(
            expected,
            FleetRoot.CanonicalRoot(root.Root, new FakeGitProbe { CommonDir = Path.GetPathRoot(root.Root) }));
    }

    [Fact]
    public void SystemGitProbeReadsRealRepositoryState()
    {
        using var repo = new TestRepository();
        var probe = new SystemGitProbe();

        Assert.True(probe.IsInsideWorkTree(repo.Root));
        Assert.Equal("main", probe.CurrentBranch(repo.Root));
        var common = probe.Out(repo.Root, ["rev-parse", "--path-format=absolute", "--git-common-dir"]);
        Assert.NotNull(common);
        Assert.EndsWith(".git", common, StringComparison.Ordinal);

        using var plain = new TempDirectory();
        Assert.False(probe.IsInsideWorkTree(plain.Root));
        Assert.Null(probe.CurrentBranch(plain.Root));
        Assert.Null(probe.Out(plain.Root, ["rev-parse", "--path-format=absolute", "--git-common-dir"]));
    }
}

public sealed class FleetConfigCoverageTests
{
    // Test kind: state-based unit test of config defaults.
    [Fact]
    public void LoadTreatsNullDocumentAsDefaults()
    {
        // Arrange
        RecordingFileSystem files = InMemoryConfig("null");

        // Act
        var config = FleetConfig.Load(FakeRoot, files);

        // Assert
        Assert.Equal(1, config.Schema);
        Assert.NotNull(config.Wip);
        Assert.NotNull(config.QuotaStatusKeys);
        Assert.NotNull(config.ReviewModels);
        Assert.NotNull(config.AgentModels);
        Assert.Equal(["builtin"], config.QuotaProbe);
    }

    [Fact]
    public void LoadRestoresDefaultsForNullSections()
    {
        using var temp = new TempDirectory();
        var path = FleetConfigPath(temp.Root);
        File.WriteAllText(
            path,
            """
            {
              "wip": null,
              "quota_status_keys": null,
              "review_models": null,
              "agent_models": null,
              "quota_probe": null
            }
            """);

        var config = FleetConfig.Load(temp.Root, TestFiles.FileSystem);

        Assert.Equal(0, config.Wip.Doing);
        Assert.Equal("primary", config.QuotaStatusKeys.Primary);
        Assert.Equal("secondary", config.QuotaStatusKeys.Secondary);
        Assert.False(config.ReviewModels.IsConfigured);
        Assert.Null(config.AgentModels.Fleet);
        Assert.Empty(config.QuotaProbe);
    }

    // Test kind: state-based unit test of config defaults.
    [Fact]
    public void LoadAddsTheDefaultQuotaProbeWhenThePropertyIsAbsent()
    {
        // Arrange
        RecordingFileSystem files = InMemoryConfig("""{"schema": 2}""");

        // Act
        var config = FleetConfig.Load(FakeRoot, files);

        // Assert
        Assert.Equal(2, config.Schema);
        Assert.Equal(["builtin"], config.QuotaProbe);
    }

    [Fact]
    public void LoadRejectsInvalidJson()
    {
        using var temp = new TempDirectory();
        File.WriteAllText(FleetConfigPath(temp.Root), "{broken");

        FleetException error = Assert.Throws<FleetException>(() => FleetConfig.Load(temp.Root, TestFiles.FileSystem));

        Assert.Equal("invalid_config", error.Code);
    }

    // Test kind: collaboration test through the filesystem port; a missing
    // file (or a racing delete) is absence and never triggers an existence probe.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LoadTreatsMissingFilesAsDefaultsWithoutAnExistenceProbe(bool directoryMissing)
    {
        // Arrange
        var files = new RecordingFileSystem
        {
            BeforeReadAllText = path => throw (directoryMissing
                ? new DirectoryNotFoundException(path)
                : new FileNotFoundException(path)),
        };

        // Act
        var config = FleetConfig.Load(FakeRoot, files);

        // Assert
        Assert.Equal([FleetConfig.BuiltInQuotaProbe], config.QuotaProbe);
        Assert.DoesNotContain(files.Calls, call => call.StartsWith("exists:", StringComparison.Ordinal));
    }

    // Test kind: collaboration test through the filesystem port; permission
    // failures are not absence and surface as an invalid configuration.
    [Fact]
    public void LoadRejectsPermissionFailuresInsteadOfTreatingThemAsAbsence()
    {
        // Arrange
        var files = new RecordingFileSystem
        {
            BeforeReadAllText = _ => throw new UnauthorizedAccessException("denied"),
        };

        // Act
        FleetException error = Assert.Throws<FleetException>(() => FleetConfig.Load(FakeRoot, files));

        // Assert
        Assert.Equal("invalid_config", error.Code);
        Assert.Contains("denied", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void LoadTreatsAMissingConfigFileAsDefaults()
    {
        using var temp = new TempDirectory();
        Directory.CreateDirectory(Path.GetDirectoryName(FleetConfigPath(temp.Root))!);

        var config = FleetConfig.Load(temp.Root, TestFiles.FileSystem);

        Assert.Equal([FleetConfig.BuiltInQuotaProbe], config.QuotaProbe);
    }

    [Fact]
    public void LoadTreatsAMissingFleetDirectoryAsDefaults()
    {
        using var temp = new TempDirectory();

        var config = FleetConfig.Load(temp.Root, TestFiles.FileSystem);

        Assert.Equal([FleetConfig.BuiltInQuotaProbe], config.QuotaProbe);
    }

    [Fact]
    public void LoadSurfacesAConfigPathThatCannotBeReadAsAFile()
    {
        using var temp = new TempDirectory();
        Directory.CreateDirectory(FleetConfigPath(temp.Root));

        Assert.ThrowsAny<Exception>(() => FleetConfig.Load(temp.Root, TestFiles.FileSystem));
    }

    [Fact]
    public void LoadRejectsReadFailures()
    {
        using var temp = new TempDirectory();
        var path = FleetConfigPath(temp.Root);
        TestFiles.FileSystem.CreateDirectory(Path.GetDirectoryName(path)!);
        TestFiles.FileSystem.WriteAllText(path, "{}");
        var files = new RecordingFileSystem
        {
            BeforeReadAllText = _ => throw new IOException("simulated read failure"),
        };

        FleetException error = Assert.Throws<FleetException>(() => FleetConfig.Load(temp.Root, files));

        Assert.Equal("invalid_config", error.Code);
        Assert.Contains("simulated read failure", error.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test of in-memory legacy migration; the JSON
    // comes from a fake in-memory filesystem port and nothing is written back.
    [Theory]
    [InlineData("""{"quota_probe": ["/x/quota-check.py"]}""")]
    [InlineData("""{"quota_probe": ["C:\\scripts\\QUOTA-CHECK.PY"]}""")]
    [InlineData("""{"quota_probe": ["python", "/x/quota-check.py"]}""")]
    [InlineData("""{"quota_probe": ["/usr/bin/python3", "/x/quota-check.py"]}""")]
    [InlineData("""{"quota_probe": ["python3.12", "/x/quota-check.py"]}""")]
    [InlineData("""{"quota_probe": ["py", "C:\\x\\quota-check.py"]}""")]
    [InlineData("""{"quota_probe": ["PY.EXE", "/x/quota-check.py"]}""")]
    [InlineData("""{"quota_probe": ["env", "python3", "/x/quota-check.py"]}""")]
    [InlineData("""{"quota_probe": ["/usr/bin/env", "python", "/x/quota-check.py"]}""")]
    [InlineData("""{"quota_probe": ["python3", "/x/quota-check.py", "--gate", "intermediate", "--diagnostic", "--json"]}""")]
    [InlineData("""{"quota_probe": ["/home/u/.miniforge3/bin/python3", "/home/u/.config/opencode/scripts/quota-check.py", "--gate", "intermediate", "--diagnostic", "--json"]}""")]
    public void LoadMigratesLegacyScriptProbesToTheBuiltInProbeInMemory(string json)
    {
        // Arrange
        RecordingFileSystem files = InMemoryConfig(json);

        // Act
        var config = FleetConfig.Load(FakeRoot, files);

        // Assert
        Assert.Equal(["builtin"], config.QuotaProbe);
        Assert.DoesNotContain(files.Calls, call => !call.StartsWith("read:", StringComparison.Ordinal));
    }

    // Test kind: state-based unit test of custom-argv preservation from an
    // in-memory filesystem port; the script
    // name as an ordinary argument or an unrelated launcher is not the retired shape.
    [Theory]
    [InlineData("""{"quota_probe": ["probe", "--json"]}""")]
    [InlineData("""{"quota_probe": ["probe", "/x/quota-check.py", "--json"]}""")]
    [InlineData("""{"quota_probe": ["/x/quota-check.py", "--json"]}""")]
    [InlineData("""{"quota_probe": ["python3", "/x/quota-check.py", "--json"]}""")]
    [InlineData("""{"quota_probe": ["python3", "other.py", "/x/quota-check.py"]}""")]
    [InlineData("""{"quota_probe": ["python3", "python_probe.py"]}""")]
    [InlineData("""{"quota_probe": ["python3", "python_probe.py", "/x/quota-check.py"]}""")]
    [InlineData("""{"quota_probe": ["python3", "--", "-custom.py", "/x/quota-check.py"]}""")]
    [InlineData("""{"quota_probe": ["python3", "-u", "/x/quota-check.py"]}""")]
    [InlineData("""{"quota_probe": ["python3", "-c", "/x/quota-check.py"]}""")]
    [InlineData("""{"quota_probe": ["python4", "/x/quota-check.py"]}""")]
    [InlineData("""{"quota_probe": ["python3.x", "/x/quota-check.py"]}""")]
    [InlineData("""{"quota_probe": ["python3.", "/x/quota-check.py"]}""")]
    [InlineData("""{"quota_probe": ["python3x", "/x/quota-check.py"]}""")]
    [InlineData("""{"quota_probe": ["env", "python3", "python_probe.py", "/x/quota-check.py"]}""")]
    [InlineData("""{"quota_probe": ["env", "-u", "quota-check.py", "/x/custom-probe"]}""")]
    [InlineData("""{"quota_probe": ["env", "-S", "python3 /x/quota-check.py"]}""")]
    [InlineData("""{"quota_probe": ["/usr/bin/env", "-S", "python3", "/x/quota-check.py"]}""")]
    [InlineData("""{"quota_probe": ["env", "/x/quota-check.py"]}""")]
    [InlineData("""{"quota_probe": ["env", "uv", "run", "/x/quota-check.py"]}""")]
    [InlineData("""{"quota_probe": ["uv", "run", "/x/quota-check.py"]}""")]
    [InlineData("""{"quota_probe": ["python3", "-cprint('{}')#/quota-check.py"]}""")]
    [InlineData("""{"quota_probe": ["env", "MODE=/x/python3", "/x/quota-check.py"]}""")]
    [InlineData("""{"quota_probe": ["python3", "-x/quota-check.py"]}""")]
    [InlineData("""{"quota_probe": ["-x/quota-check.py"]}""")]
    [InlineData("""{"quota_probe": ["-python3", "/x/quota-check.py"]}""")]
    [InlineData("""{"quota_probe": ["-tools/env", "python3", "/x/quota-check.py"]}""")]
    [InlineData("""{"quota_probe": ["python3", "/x/quota-check.py", "--gate", "intermediate", "--diagnostic"]}""")]
    [InlineData("""{"quota_probe": ["python3", "/x/quota-check.py", "--gate", "full", "--diagnostic", "--json"]}""")]
    [InlineData("""{"quota_probe": ["python3", "/x/quota-check.py", "--gate", "intermediate", "--diagnostic", "--json", "--extra"]}""")]
    [InlineData("""{"quota_probe": ["python3", "/x/other.py", "--gate", "intermediate", "--diagnostic", "--json"]}""")]
    [InlineData("""{"quota_probe": ["-python3", "/x/quota-check.py", "--gate", "intermediate", "--diagnostic", "--json"]}""")]
    [InlineData("""{"quota_probe": ["python3", "-x/quota-check.py", "--gate", "intermediate", "--diagnostic", "--json"]}""")]
    [InlineData("""{"quota_probe": ["env", "-S"]}""")]
    [InlineData("""{"quota_probe": ["python3"]}""")]
    public void LoadKeepsCustomProbeArgvUnchanged(string json)
    {
        // Arrange
        RecordingFileSystem files = InMemoryConfig(json);
        List<string> expected = JsonSerializer.Deserialize<FleetConfig>(json, FleetJson.ConfigOptions)!.QuotaProbe;

        // Act
        var config = FleetConfig.Load(FakeRoot, files);

        // Assert
        Assert.Equal(expected, config.QuotaProbe);
    }

    // Test kind: state-based unit test of config validation from an in-memory port; a null argv
    // element is reported as invalid configuration rather than crashing.
    [Fact]
    public void LoadRejectsNullProbeElementsAsInvalidConfig()
    {
        // Arrange
        RecordingFileSystem files = InMemoryConfig("""{"quota_probe": ["probe", null]}""");

        // Act
        FleetException error = Assert.Throws<FleetException>(() => FleetConfig.Load(FakeRoot, files));

        // Assert
        Assert.Equal("invalid_config", error.Code);
        Assert.Contains("quota_probe", error.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test of the disabled-probe selector from an
    // in-memory filesystem port.
    [Fact]
    public void LoadTreatsAnEmptyProbeListAsDisabled()
    {
        // Arrange
        RecordingFileSystem files = InMemoryConfig("""{"quota_probe": []}""");

        // Act
        var config = FleetConfig.Load(FakeRoot, files);

        // Assert
        Assert.Empty(config.QuotaProbe);
    }

    private const string FakeRoot = "/fake/root";

    private static RecordingFileSystem InMemoryConfig(string json) =>
        new() { ReadAllTextOverride = _ => json };

    private static string FleetConfigPath(string root)
    {
        var path = Path.Combine(root, FleetRoot.FleetDir, FleetRoot.ConfigName);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return path;
    }
}

public sealed class FleetInitializerCoverageTests
{
    [Fact]
    public void InitializeRejectsNonGitRoot()
    {
        using var temp = new TempDirectory();

        FleetException error = Assert.Throws<FleetException>(() => FleetInitializer.Initialize(temp.Root, TestClocks.Real(), new SystemGitProbe(), TestFiles.FileSystem));

        Assert.Equal("not_git", error.Code);
    }

    [Fact]
    public void InitializeCreatesLayoutConfigAndBoard()
    {
        using var repo = new TestRepository();

        InitResult result = FleetInitializer.Initialize(repo.Root, TestClocks.Real(), new SystemGitProbe(), TestFiles.FileSystem);

        Assert.Equal(FleetRoot.BoardPath(result.Root), result.Board);
        Assert.True(File.Exists(result.Board));
        Assert.Equal("main", result.BaseBranch);
        Assert.Equal(0, result.WipDoing);

        var fleet = Path.Combine(result.Root, FleetRoot.FleetDir);
        foreach (var child in new[] { "worktrees", "cache", "loop", "artifacts" })
        {
            Assert.True(Directory.Exists(Path.Combine(fleet, child)), child);
        }

        Assert.Equal("*\n", File.ReadAllText(Path.Combine(fleet, ".gitignore")));

        var config = FleetConfig.Load(result.Root, TestFiles.FileSystem);
        Assert.Equal("main", config.BaseBranch);
        Assert.Equal(0, config.Wip.Doing);

        using FleetDbContext database = new FleetDbContextFactory(result.Root).Create();
        Assert.Equal("1", database.GetMeta("schema"));
        Assert.Equal("main", database.GetMeta("base_branch"));
        Assert.Equal("1", database.GetMeta("next_task"));
        Assert.Equal("1", database.GetMeta("current_iteration"));
        Assert.NotNull(database.GetMeta("initialized_at"));

        var common = GitRunner.Out(result.Root, ["rev-parse", "--path-format=absolute", "--git-common-dir"]);
        Assert.NotNull(common);
        Assert.Contains(
            ".fleet/",
            File.ReadAllText(Path.Combine(common, "info", "exclude")),
            StringComparison.Ordinal);
    }

    [Fact]
    public void InitializeHonorsExplicitBaseBranchAndWip()
    {
        using var repo = new TestRepository();

        InitResult result = FleetInitializer.Initialize(repo.Root, TestClocks.Real(), new SystemGitProbe(), TestFiles.FileSystem, "release", 4);

        Assert.Equal("release", result.BaseBranch);
        Assert.Equal(4, result.WipDoing);
        var config = FleetConfig.Load(result.Root, TestFiles.FileSystem);
        Assert.Equal("release", config.BaseBranch);
        Assert.Equal(4, config.Wip.Doing);

        InitResult forced = FleetInitializer.Initialize(repo.Root, TestClocks.Real(), new SystemGitProbe(), TestFiles.FileSystem, "release", -3, force: true);
        Assert.Equal(0, forced.WipDoing);
        Assert.Equal(0, FleetConfig.Load(result.Root, TestFiles.FileSystem).Wip.Doing);
    }

    [Fact]
    public void InitializeUsesConfiguredBaseBranch()
    {
        using var repo = new TestRepository();
        new FleetConfig { BaseBranch = "develop" }.Save(repo.Root, TestFiles.FileSystem);

        InitResult result = FleetInitializer.Initialize(repo.Root, TestClocks.Real(), new SystemGitProbe(), TestFiles.FileSystem);

        Assert.Equal("develop", result.BaseBranch);
    }

    [Fact]
    public void InitializeFallsBackWhenHeadIsDetached()
    {
        using var repo = new TestRepository();
        GitRunner.Ensure(repo.Root, "checkout", "-q", "--detach");

        InitResult result = FleetInitializer.Initialize(repo.Root, TestClocks.Real(), new SystemGitProbe(), TestFiles.FileSystem);

        Assert.Equal("main", result.BaseBranch);
    }

    [Fact]
    public void InitializeSeedsDeliveryBodyRuleOnceAcrossForcedReinit()
    {
        // Arrange
        using var repo = new TestRepository();
        var git = new SystemGitProbe();
        _ = FleetInitializer.Initialize(repo.Root, TestClocks.Real(), git, TestFiles.FileSystem);

        // Act
        _ = FleetInitializer.Initialize(repo.Root, TestClocks.Real(), git, TestFiles.FileSystem, force: true);

        // Assert
        ProjectRule rule = Assert.Single(
            new FleetRules(repo.Root, TestClocks.Real(), TestFiles.FileSystem).List(),
            static r => r.Text.Contains("only a list of changed files", StringComparison.Ordinal));
        Assert.Equal("prevention", rule.Kind);
    }

    [Fact]
    public void InitializeRejectsExistingBoardWithoutForce()
    {
        using var repo = new TestRepository();
        _ = FleetInitializer.Initialize(repo.Root, TestClocks.Real(), new SystemGitProbe(), TestFiles.FileSystem);

        FleetException error = Assert.Throws<FleetException>(() => FleetInitializer.Initialize(repo.Root, TestClocks.Real(), new SystemGitProbe(), TestFiles.FileSystem));
        Assert.Equal("already_initialized", error.Code);

        InitResult forced = FleetInitializer.Initialize(repo.Root, TestClocks.Real(), new SystemGitProbe(), TestFiles.FileSystem, force: true);
        Assert.Equal("main", forced.BaseBranch);
    }

    [Fact]
    public void InitializeWritesExcludeWhenFileIsMissing()
    {
        using var repo = new TestRepository();
        var exclude = ExcludePath(repo.Root);
        if (File.Exists(exclude))
        {
            File.Delete(exclude);
        }

        _ = FleetInitializer.Initialize(repo.Root, TestClocks.Real(), new SystemGitProbe(), TestFiles.FileSystem);

        Assert.Equal(".fleet/\n", File.ReadAllText(exclude));
    }

    [Fact]
    public void InitializePreservesExistingExcludeWithoutTrailingNewline()
    {
        using var repo = new TestRepository();
        var exclude = ExcludePath(repo.Root);
        File.WriteAllText(exclude, "foo");

        _ = FleetInitializer.Initialize(repo.Root, TestClocks.Real(), new SystemGitProbe(), TestFiles.FileSystem);

        Assert.Equal("foo\n.fleet/\n", File.ReadAllText(exclude));
    }

    [Fact]
    public void InitializeAppendsAfterTrailingNewline()
    {
        using var repo = new TestRepository();
        var exclude = ExcludePath(repo.Root);
        File.WriteAllText(exclude, "foo\n");

        _ = FleetInitializer.Initialize(repo.Root, TestClocks.Real(), new SystemGitProbe(), TestFiles.FileSystem);

        Assert.Equal("foo\n.fleet/\n", File.ReadAllText(exclude));
    }

    [Fact]
    public void InitializeLeavesExistingFleetEntryUntouched()
    {
        using var repo = new TestRepository();
        var exclude = ExcludePath(repo.Root);
        File.WriteAllText(exclude, "  .fleet/  \n");

        _ = FleetInitializer.Initialize(repo.Root, TestClocks.Real(), new SystemGitProbe(), TestFiles.FileSystem);

        Assert.Equal("  .fleet/  \n", File.ReadAllText(exclude));
    }

    [Fact]
    public void InitializeSkipsExcludeWhenCommonDirectoryIsBlank()
    {
        using var repo = new TestRepository();
        var probe = new FakeGitProbe { CommonDir = null, InsideWorkTree = true, Branch = "main" };

        InitResult result = FleetInitializer.Initialize(repo.Root, TestClocks.Real(), probe, TestFiles.FileSystem, null, null, false);

        Assert.True(File.Exists(result.Board));
        Assert.DoesNotContain(".fleet/", File.ReadAllText(ExcludePath(repo.Root)), StringComparison.Ordinal);
    }

    private static string ExcludePath(string root) => Path.Combine(root, ".git", "info", "exclude");
}

public sealed class FleetDbContextDesignFactoryTests
{
    [Fact]
    public void CreateDbContextBuildsSqliteContext()
    {
        var factory = new FleetDbContextDesignFactory();

        using FleetDbContext context = factory.CreateDbContext([]);

        Assert.Equal("Microsoft.EntityFrameworkCore.Sqlite", context.Database.ProviderName);
    }
}

public sealed class FleetArchivesCoverageTests
{
    [Fact]
    public void ArchiveTrimsReasonAndReturnsExistingRecord()
    {
        using var temp = new TempDirectory();
        var archives = new FleetArchives(temp.Root, TestClocks.Real(), TestFiles.FileSystem);

        Assert.Empty(archives.Ids());
        Assert.Null(archives.Find("T-0001"));

        ArchiveRecord record = archives.Archive("T-0001", TaskStatus.Done, "  cleanup  ", "tester");

        Assert.Equal("T-0001", record.Id);
        Assert.Equal("cleanup", record.Reason);
        Assert.Equal("done", record.PreviousStatus);
        Assert.Equal("tester", record.Actor);
        Assert.NotNull(record.ArchivedAt);
        Assert.Contains("T-0001", archives.Ids());
        Assert.Equal(record, archives.Find("T-0001"));

        ArchiveRecord again = archives.Archive("T-0001", TaskStatus.Cancelled, "other", "other");

        Assert.Equal(record, again);
        Assert.Single(archives.Ids());
    }

    [Fact]
    public void ArchiveRequiresReason()
    {
        using var temp = new TempDirectory();
        var archives = new FleetArchives(temp.Root, TestClocks.Real(), TestFiles.FileSystem);

        FleetException error = Assert.Throws<FleetException>(
            () => archives.Archive("T-0001", TaskStatus.Done, "   ", "tester"));

        Assert.Equal("invalid_archive", error.Code);
    }

    [Fact]
    public void ArchiveRejectsCorruptStateFile()
    {
        using var temp = new TempDirectory();
        var path = FleetRoot.ArchivesPath(temp.Root);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "{broken");

        FleetException error = Assert.Throws<FleetException>(() => new FleetArchives(temp.Root, TestClocks.Real(), TestFiles.FileSystem).Ids());

        Assert.Equal("invalid_archives", error.Code);
    }

    [Fact]
    public void LoadTreatsNullDocumentAsEmpty()
    {
        using var temp = new TempDirectory();
        var path = FleetRoot.ArchivesPath(temp.Root);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "null");

        Assert.Empty(new FleetArchives(temp.Root, TestClocks.Real(), TestFiles.FileSystem).Ids());
    }

    [Fact]
    public void RestoreRemovesOnlyMatchingTask()
    {
        using var temp = new TempDirectory();
        var archives = new FleetArchives(temp.Root, TestClocks.Real(), TestFiles.FileSystem);
        _ = archives.Archive("T-0001", TaskStatus.Done, "cleanup", "tester");
        _ = archives.Archive("T-0002", TaskStatus.Cancelled, "cleanup", "tester");

        Assert.True(archives.Restore("T-0001"));
        Assert.False(archives.Restore("T-0001"));
        Assert.Equal(["T-0002"], archives.Ids());
    }

    [Fact]
    public void ArchiveLockTimeoutThrows()
    {
        using var temp = new TempDirectory();
        var lockPath = Path.Combine(temp.Root, FleetRoot.FleetDir, "archives.lock");
        Directory.CreateDirectory(Path.GetDirectoryName(lockPath)!);
        DateTimeOffset now = DateTimeOffset.UnixEpoch;
        var archives = new FleetArchives(temp.Root, new FakeClock(now, now, now.AddMinutes(1)), TestFiles.FileSystem);

        using (var held = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            FleetException error = Assert.Throws<FleetException>(
                () => archives.Archive("T-0001", TaskStatus.Done, "cleanup", "tester"));

            Assert.Equal("archive_locked", error.Code);
        }

        Assert.False(File.Exists(FleetRoot.ArchivesPath(temp.Root)));
    }
}

public sealed class FleetBoardArchiveCoverageTests
{
    [Fact]
    public void CancelledTaskCanBeArchivedRestoredAndArchivedAgain()
    {
        using var temp = new TempDirectory();
        CoreTestHelpers.CreateBoard(temp.Root);
        FleetBoard board = TestBoards.Open(temp.Root);
        FleetTask task = CoreTestHelpers.AddReadyTask(temp.Root, "cancelled");
        _ = board.CancelTask(task.Id, "obsolete");

        FleetTask archived = board.ArchiveTask(task.Id, "cleanup");
        IReadOnlyList<BoardTask> boardAfterArchive = board.BoardTasks();
        FleetTask again = board.ArchiveTask(task.Id, "again");
        ArchiveRecord? record = new FleetArchives(temp.Root, TestClocks.Real(), TestFiles.FileSystem).Find(task.Id);
        FleetTask restored = board.RestoreTask(task.Id);
        FleetTask missing = board.RestoreTask(task.Id);

        Assert.NotNull(archived.ArchivedAt);
        Assert.Empty(boardAfterArchive);
        Assert.Equal(archived.ArchivedAt, again.ArchivedAt);
        Assert.NotNull(record);
        Assert.Equal("cancelled", record.PreviousStatus);
        Assert.Equal("cleanup", record.Reason);
        Assert.Null(restored.ArchivedAt);
        Assert.Null(missing.ArchivedAt);
    }

    [Fact]
    public void DoneTaskRequiresIntegrationBeforeArchive()
    {
        using var temp = new TempDirectory();
        CoreTestHelpers.CreateBoard(temp.Root);
        FleetBoard board = TestBoards.Open(temp.Root);
        FleetTask task = CoreTestHelpers.AddReadyTask(temp.Root, "done");
        CoreTestHelpers.SetTaskState(temp.Root, task.Id, TaskStatus.Done, integratedAt: null);

        FleetException error = Assert.Throws<FleetException>(() => board.ArchiveTask(task.Id, "cleanup"));

        Assert.Equal("not_integrated", error.Code);
    }

    [Fact]
    public void DoneIntegratedTaskCanBeArchived()
    {
        using var temp = new TempDirectory();
        CoreTestHelpers.CreateBoard(temp.Root);
        FleetBoard board = TestBoards.Open(temp.Root);
        FleetTask task = CoreTestHelpers.AddReadyTask(temp.Root, "done");
        CoreTestHelpers.SetTaskState(
            temp.Root,
            task.Id,
            TaskStatus.Done,
            integratedAt: "2026-01-01T00:00:00Z");

        FleetTask archived = board.ArchiveTask(task.Id, "cleanup");

        Assert.NotNull(archived.ArchivedAt);
        ArchiveRecord? record = new FleetArchives(temp.Root, TestClocks.Real(), TestFiles.FileSystem).Find(task.Id);
        Assert.NotNull(record);
        Assert.Equal("done", record.PreviousStatus);
    }

    [Fact]
    public void ActiveTaskCannotBeArchived()
    {
        using var temp = new TempDirectory();
        CoreTestHelpers.CreateBoard(temp.Root);
        FleetBoard board = TestBoards.Open(temp.Root);
        FleetTask task = CoreTestHelpers.AddReadyTask(temp.Root, "active");

        FleetException error = Assert.Throws<FleetException>(() => board.ArchiveTask(task.Id, "cleanup"));

        Assert.Equal("invalid_archive", error.Code);
    }
}

public sealed class FleetBoardReviewsCoverageTests
{
    private static readonly DateTimeOffset Now =
        DateTimeOffset.Parse("2026-06-01T00:00:00Z", CultureInfo.InvariantCulture);

    [Fact]
    public void StatusIsNotDueWithoutBoard()
    {
        using var temp = new TempDirectory();
        var reviews = new FleetBoardReviews(temp.Root, new FakeClock(Now), TestBoards.Source(new SystemGitProbe()), TestFiles.FileSystem);

        BoardReviewStatus status = reviews.Status();

        Assert.False(status.Due);
        Assert.Equal(7, status.IntervalDays);
        Assert.Null(status.NextReviewAt);
        Assert.Null(status.TaskId);
    }

    [Fact]
    public void StatusCarriesStateTaskIdWhenNoBoard()
    {
        using var temp = new TempDirectory();
        CoreTestHelpers.WriteJson(
            FleetRoot.BoardReviewsPath(temp.Root),
            new BoardReviewState { TaskId = "T-0001" });

        BoardReviewStatus status = new FleetBoardReviews(temp.Root, new FakeClock(Now), TestBoards.Source(new SystemGitProbe()), TestFiles.FileSystem).Status();

        Assert.False(status.Due);
        Assert.Equal("T-0001", status.TaskId);
    }

    [Fact]
    public void StatusIsNotDueForEmptyBoard()
    {
        using var temp = new TempDirectory();
        CoreTestHelpers.CreateBoard(temp.Root);

        BoardReviewStatus status = new FleetBoardReviews(temp.Root, new FakeClock(Now), TestBoards.Source(new SystemGitProbe()), TestFiles.FileSystem).Status();

        Assert.False(status.Due);
        Assert.Null(status.NextReviewAt);
    }

    [Fact]
    public void StatusIsDueForBoardWithTasks()
    {
        using var temp = new TempDirectory();
        CoreTestHelpers.CreateBoard(temp.Root);
        _ = CoreTestHelpers.AddReadyTask(temp.Root, "work");

        BoardReviewStatus status = new FleetBoardReviews(temp.Root, new FakeClock(Now), TestBoards.Source(new SystemGitProbe()), TestFiles.FileSystem).Status();

        Assert.True(status.Due);
        Assert.Null(status.LastReviewedAt);
        Assert.Equal("2026-06-01T00:00:00Z", status.NextReviewAt);
        Assert.Equal(7, status.IntervalDays);
    }

    [Fact]
    public void StatusUsesStoredIntervalAndLastReview()
    {
        using var temp = new TempDirectory();
        CoreTestHelpers.CreateBoard(temp.Root);
        _ = CoreTestHelpers.AddReadyTask(temp.Root, "work");
        var path = FleetRoot.BoardReviewsPath(temp.Root);
        var reviews = new FleetBoardReviews(temp.Root, new FakeClock(Now), TestBoards.Source(new SystemGitProbe()), TestFiles.FileSystem);

        CoreTestHelpers.WriteJson(
            path,
            new BoardReviewState
            {
                LastReviewedAt = "2026-05-01T00:00:00Z",
                IntervalDays = 3,
                TaskId = "T-0001",
            });
        BoardReviewStatus past = reviews.Status();
        Assert.True(past.Due);
        Assert.Equal("2026-05-01T00:00:00Z", past.LastReviewedAt);
        Assert.Equal("2026-05-04T00:00:00Z", past.NextReviewAt);
        Assert.Equal(3, past.IntervalDays);
        Assert.Equal("T-0001", past.TaskId);

        CoreTestHelpers.WriteJson(
            path,
            new BoardReviewState { LastReviewedAt = "2026-07-01T00:00:00Z", IntervalDays = 3 });
        BoardReviewStatus future = reviews.Status();
        Assert.False(future.Due);
        Assert.Equal("2026-07-04T00:00:00Z", future.NextReviewAt);

        CoreTestHelpers.WriteJson(
            path,
            new BoardReviewState { LastReviewedAt = "not-a-date", IntervalDays = 0 });
        BoardReviewStatus invalid = reviews.Status();
        Assert.True(invalid.Due);
        Assert.Equal(7, invalid.IntervalDays);
        Assert.Equal("2026-06-01T00:00:00Z", invalid.NextReviewAt);
        Assert.Equal("not-a-date", invalid.LastReviewedAt);

        CoreTestHelpers.WriteJson(
            path,
            new BoardReviewState { LastReviewedAt = "   ", IntervalDays = -1 });
        BoardReviewStatus blank = reviews.Status();
        Assert.True(blank.Due);
        Assert.Equal(7, blank.IntervalDays);
    }

    [Fact]
    public void MarkReviewedStoresTimestampAndInterval()
    {
        using var temp = new TempDirectory();
        CoreTestHelpers.CreateBoard(temp.Root);
        _ = CoreTestHelpers.AddReadyTask(temp.Root, "work");
        var reviews = new FleetBoardReviews(temp.Root, new FakeClock(Now), TestBoards.Source(new SystemGitProbe()), TestFiles.FileSystem);
        _ = reviews.SetTask("T-0001");

        BoardReviewStatus first = reviews.MarkReviewed();

        Assert.Equal("2026-06-01T00:00:00Z", first.LastReviewedAt);
        Assert.Equal(7, first.IntervalDays);
        Assert.Null(first.TaskId);

        Assert.Equal(10, reviews.MarkReviewed(10).IntervalDays);
        Assert.Equal(10, reviews.MarkReviewed(0).IntervalDays);
        Assert.Equal(10, reviews.MarkReviewed(-1).IntervalDays);
    }

    [Fact]
    public void SetTaskNormalizesBlank()
    {
        using var temp = new TempDirectory();
        var reviews = new FleetBoardReviews(temp.Root, new FakeClock(Now), TestBoards.Source(new SystemGitProbe()), TestFiles.FileSystem);

        Assert.Equal("T-0001", reviews.SetTask("T-0001").TaskId);
        Assert.Null(reviews.SetTask("   ").TaskId);
    }

    [Fact]
    public void LoadHandlesMissingNullAndCorruptState()
    {
        using var temp = new TempDirectory();
        var reviews = new FleetBoardReviews(temp.Root, new FakeClock(Now), TestBoards.Source(new SystemGitProbe()), TestFiles.FileSystem);

        Assert.Equal(7, reviews.Load().IntervalDays);

        var path = FleetRoot.BoardReviewsPath(temp.Root);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "null");
        BoardReviewState empty = reviews.Load();
        Assert.Equal(7, empty.IntervalDays);
        Assert.Null(empty.TaskId);

        File.WriteAllText(path, "{broken");
        FleetException error = Assert.Throws<FleetException>(() => reviews.Load());
        Assert.Equal("invalid_board_reviews", error.Code);
    }

    [Fact]
    public void UpdateFailsWhenLockIsHeld()
    {
        using var temp = new TempDirectory();
        var lockPath = Path.Combine(temp.Root, FleetRoot.FleetDir, "board-review.lock");
        Directory.CreateDirectory(Path.GetDirectoryName(lockPath)!);
        var reviews = new FleetBoardReviews(temp.Root, new FakeClock(Now, Now, Now.AddMinutes(1)), TestBoards.Source(new SystemGitProbe()), TestFiles.FileSystem);

        using (var held = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            FleetException error = Assert.Throws<FleetException>(() => reviews.MarkReviewed());

            Assert.Equal("board_review_locked", error.Code);
        }

        Assert.False(File.Exists(FleetRoot.BoardReviewsPath(temp.Root)));
    }
}

public sealed class FleetRuleReviewsCoverageTests
{
    private static readonly DateTimeOffset Now =
        DateTimeOffset.Parse("2026-06-01T00:00:00Z", CultureInfo.InvariantCulture);

    [Fact]
    public void StatusIsNotDueWithoutRules()
    {
        using var temp = new TempDirectory();
        var reviews = new FleetRuleReviews(temp.Root, new FakeClock(Now), TestFiles.FileSystem);

        RuleReviewStatus status = reviews.Status();

        Assert.False(status.Due);
        Assert.Equal(30, status.IntervalDays);
        Assert.Null(status.NextReviewAt);
        Assert.Null(status.TaskId);
    }

    [Fact]
    public void StatusCarriesStateTaskIdWhenNoRules()
    {
        using var temp = new TempDirectory();
        CoreTestHelpers.WriteJson(
            FleetRoot.RuleReviewsPath(temp.Root),
            new RuleReviewState { TaskId = "T-0001" });

        RuleReviewStatus status = new FleetRuleReviews(temp.Root, new FakeClock(Now), TestFiles.FileSystem).Status();

        Assert.False(status.Due);
        Assert.Equal("T-0001", status.TaskId);
    }

    [Fact]
    public void StatusIsDueForActiveRules()
    {
        using var temp = new TempDirectory();
        _ = new FleetRules(temp.Root, TestClocks.Real(), TestFiles.FileSystem).Add("Rule", "Text");

        RuleReviewStatus status = new FleetRuleReviews(temp.Root, new FakeClock(Now), TestFiles.FileSystem).Status();

        Assert.True(status.Due);
        Assert.Null(status.LastReviewedAt);
        Assert.Equal("2026-06-01T00:00:00Z", status.NextReviewAt);
        Assert.Equal(30, status.IntervalDays);
    }

    [Fact]
    public void StatusCountsInactiveRules()
    {
        using var temp = new TempDirectory();
        var rules = new FleetRules(temp.Root, TestClocks.Real(), TestFiles.FileSystem);
        ProjectRule rule = rules.Add("Rule", "Text");
        _ = rules.Archive(rule.Id);

        RuleReviewStatus status = new FleetRuleReviews(temp.Root, new FakeClock(Now), TestFiles.FileSystem).Status();

        Assert.True(status.Due);
    }

    [Fact]
    public void StatusUsesStoredIntervalAndLastReview()
    {
        using var temp = new TempDirectory();
        _ = new FleetRules(temp.Root, TestClocks.Real(), TestFiles.FileSystem).Add("Rule", "Text");
        var path = FleetRoot.RuleReviewsPath(temp.Root);
        var reviews = new FleetRuleReviews(temp.Root, new FakeClock(Now), TestFiles.FileSystem);

        CoreTestHelpers.WriteJson(
            path,
            new RuleReviewState
            {
                LastReviewedAt = "2026-05-01T00:00:00Z",
                IntervalDays = 3,
                TaskId = "T-0001",
            });
        RuleReviewStatus past = reviews.Status();
        Assert.True(past.Due);
        Assert.Equal("2026-05-01T00:00:00Z", past.LastReviewedAt);
        Assert.Equal("2026-05-04T00:00:00Z", past.NextReviewAt);
        Assert.Equal(3, past.IntervalDays);
        Assert.Equal("T-0001", past.TaskId);

        CoreTestHelpers.WriteJson(
            path,
            new RuleReviewState { LastReviewedAt = "2026-07-01T00:00:00Z", IntervalDays = 3 });
        RuleReviewStatus future = reviews.Status();
        Assert.False(future.Due);
        Assert.Equal("2026-07-04T00:00:00Z", future.NextReviewAt);

        CoreTestHelpers.WriteJson(
            path,
            new RuleReviewState { LastReviewedAt = "not-a-date", IntervalDays = 0 });
        RuleReviewStatus invalid = reviews.Status();
        Assert.True(invalid.Due);
        Assert.Equal(30, invalid.IntervalDays);
        Assert.Equal("2026-06-01T00:00:00Z", invalid.NextReviewAt);
        Assert.Equal("not-a-date", invalid.LastReviewedAt);

        CoreTestHelpers.WriteJson(
            path,
            new RuleReviewState { LastReviewedAt = "   ", IntervalDays = -1 });
        RuleReviewStatus blank = reviews.Status();
        Assert.True(blank.Due);
        Assert.Equal(30, blank.IntervalDays);
    }

    [Fact]
    public void MarkReviewedStoresTimestampAndInterval()
    {
        using var temp = new TempDirectory();
        _ = new FleetRules(temp.Root, TestClocks.Real(), TestFiles.FileSystem).Add("Rule", "Text");
        var reviews = new FleetRuleReviews(temp.Root, new FakeClock(Now), TestFiles.FileSystem);
        _ = reviews.SetTask("T-0001");

        RuleReviewStatus first = reviews.MarkReviewed();

        Assert.Equal("2026-06-01T00:00:00Z", first.LastReviewedAt);
        Assert.Equal(30, first.IntervalDays);
        Assert.Null(first.TaskId);

        Assert.Equal(10, reviews.MarkReviewed(10).IntervalDays);
        Assert.Equal(10, reviews.MarkReviewed(0).IntervalDays);
        Assert.Equal(10, reviews.MarkReviewed(-1).IntervalDays);
    }

    [Fact]
    public void SetTaskNormalizesBlank()
    {
        using var temp = new TempDirectory();
        var reviews = new FleetRuleReviews(temp.Root, new FakeClock(Now), TestFiles.FileSystem);

        Assert.Equal("T-0001", reviews.SetTask("T-0001").TaskId);
        Assert.Null(reviews.SetTask("   ").TaskId);
    }

    [Fact]
    public void LoadHandlesMissingNullAndCorruptState()
    {
        using var temp = new TempDirectory();
        var reviews = new FleetRuleReviews(temp.Root, new FakeClock(Now), TestFiles.FileSystem);

        Assert.Equal(30, reviews.Load().IntervalDays);

        var path = FleetRoot.RuleReviewsPath(temp.Root);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "null");
        RuleReviewState empty = reviews.Load();
        Assert.Equal(30, empty.IntervalDays);
        Assert.Null(empty.TaskId);

        File.WriteAllText(path, "{broken");
        FleetException error = Assert.Throws<FleetException>(() => reviews.Load());
        Assert.Equal("invalid_rule_reviews", error.Code);
    }

    [Fact]
    public void UpdateFailsWhenLockIsHeld()
    {
        using var temp = new TempDirectory();
        var lockPath = Path.Combine(temp.Root, FleetRoot.FleetDir, "rules-review.lock");
        Directory.CreateDirectory(Path.GetDirectoryName(lockPath)!);
        var reviews = new FleetRuleReviews(temp.Root, new FakeClock(Now, Now, Now.AddMinutes(1)), TestFiles.FileSystem);

        using (var held = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.ThrowsAny<IOException>(() => reviews.MarkReviewed());
        }

        Assert.False(File.Exists(FleetRoot.RuleReviewsPath(temp.Root)));
    }
}

file sealed class TempDirectory : IDisposable
{
    public TempDirectory()
    {
        Root = Path.Combine(Path.GetTempPath(), $"fleet-core-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Root);
    }

    public string Root { get; }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(Root))
            {
                Directory.Delete(Root, recursive: true);
            }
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

file sealed class TestRepository : IDisposable
{
    public TestRepository()
    {
        Root = Path.Combine(Path.GetTempPath(), $"fleet-core-repo-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Root);
        GitRunner.Ensure(Root, "init", "-q", "--initial-branch=main");
        GitRunner.Ensure(Root, "config", "user.email", "core@example.test");
        GitRunner.Ensure(Root, "config", "user.name", "Core Helpers Test");
        File.WriteAllText(Path.Combine(Root, "README.md"), "test\n");
        GitRunner.Ensure(Root, "add", "README.md");
        GitRunner.Ensure(Root, "-c", "commit.gpgsign=false", "commit", "-q", "-m", "initial");
    }

    public string Root { get; }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(Root))
            {
                Directory.Delete(Root, recursive: true);
            }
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

file sealed class FakeGitProbe : IGitProbe
{
    public string? CommonDir { get; init; }

    public bool InsideWorkTree { get; init; } = true;

    public string? Branch { get; init; } = "main";

    public string? Out(string root, IReadOnlyList<string> arguments) => CommonDir;

    public bool IsInsideWorkTree(string root) => InsideWorkTree;

    public string? CurrentBranch(string root) => Branch;
}

file sealed class FakeClock(params DateTimeOffset[] values) : IClock
{
    private int _index;

    public DateTimeOffset UtcNow => values[Math.Min(_index++, values.Length - 1)];

    public void Sleep(TimeSpan duration)
    {
    }
}

file static class CoreTestHelpers
{
    public static void CreateBoard(string root) =>
        new FleetDbContextFactory(root, create: true).EnsureCreated();

    public static FleetTask AddReadyTask(string root, string title) =>
        TestBoards.Open(root).AddTask(new AddTaskRequest
        {
            Title = title,
            Acceptance = "done",
            Size = TaskSize.Xs,
            Ready = true,
        });

    public static void SetTaskState(string root, string taskId, TaskStatus status, string? integratedAt)
    {
        using FleetDbContext database = new FleetDbContextFactory(root).Create();
        TaskEntity entity = database.Tasks.Single(task => task.Id == taskId);
        entity.Status = status;
        entity.IntegratedAt = integratedAt;
        entity.UpdatedAt = FleetTime.Format(DateTimeOffset.UtcNow);
        database.SaveChanges();
    }

    public static void WriteJson<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(value, FleetJson.Options));
    }
}
