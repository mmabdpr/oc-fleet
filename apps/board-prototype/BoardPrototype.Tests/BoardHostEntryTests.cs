using System.Text;
using BoardPrototype.Core;
using BoardPrototype.Desktop;
using OcFleet.Core;

namespace BoardPrototype.Tests;

/// <summary>
/// Collaboration tests for the pure startup/entry orchestration and contract
/// coverage for the prepared startup over a real fixture board. The launcher
/// is a narrow owned port; the test double belongs to this test project.
/// </summary>
public sealed class BoardHostEntryTests
{
    // Test kind: contract test.
    [Fact]
    public void CreateUsesTheExplicitRootAndLoadsTheFixtureBoard()
    {
        // Arrange
        using var temp = new TestBoardRoot();
        temp.SeedWithFixture();
        string[] args = ["--root", temp.Root, "--refresh-ms", "250"];

        // Act
        var startup = BoardHostStartup.Create(args, "/unused-current-directory");
        BoardView view = startup.TryLoadInitialView();

        // Assert
        Assert.Equal(temp.Root, startup.Options.Root);
        Assert.Equal(250, startup.Options.RefreshMilliseconds);
        Assert.Equal(Path.GetFileName(temp.Root), view.BoardName);
        Assert.Equal(8, view.Columns.Count);
        Assert.Equal(
            ["doing", "ready", "review", "blocked", "backlog", "done", "cancelled", "archived"],
            view.Columns.Select(column => column.AccentKey));
        Assert.Equal(10, view.Columns.Sum(column => column.Count));
        Assert.NotNull(startup.Client);
    }

    // Test kind: contract test.
    [Fact]
    public void CreateFallsBackToTheCurrentDirectoryWhenRootIsAbsent()
    {
        // Arrange
        using var temp = new TestBoardRoot();
        temp.SeedWithFixture();
        string[] args = [];

        // Act
        var startup = BoardHostStartup.Create(args, temp.Root);
        BoardView view = startup.TryLoadInitialView();

        // Assert
        Assert.Null(startup.Options.Root);
        Assert.NotNull(startup.Client);
        Assert.Equal(Path.GetFileName(temp.Root), view.BoardName);
        Assert.Equal(10, view.Columns.Sum(column => column.Count));
    }

    // Test kind: contract test.
    [Fact]
    public void CreateAppliesInitialFilterSortAndDetailFromOptions()
    {
        // Arrange
        using var temp = new TestBoardRoot();
        temp.SeedWithFixture();
        string[] args =
        [
            "--root", temp.Root,
            "--filter", "example-task-05",
            "--detail", "example-task-05",
            "--sort", "title",
            "--sort-direction", "asc",
        ];

        // Act
        var startup = BoardHostStartup.Create(args, temp.Root);
        BoardView view = startup.TryLoadInitialView();

        // Assert
        Assert.Equal("example-task-05", view.FilterQuery);
        Assert.True(view.HasFilter);
        Assert.Equal(1, view.Columns.Sum(column => column.Count));
        Assert.Equal("example-task-05", view.Detail!.Id);
        Assert.Equal("Sort: Title Asc ↑", view.SortSummary);
    }

    // Test kind: contract test.
    [Fact]
    public void CreateAppliesASharedSortChoiceThatOnlyTheDoneColumnOffers()
    {
        // Arrange
        using var temp = new TestBoardRoot();
        temp.SeedWithFixture();
        string[] args =
        [
            "--root", temp.Root,
            "--sort", "completed",
        ];

        // Act
        var startup = BoardHostStartup.Create(args, temp.Root);
        BoardView view = startup.TryLoadInitialView();

        // Assert
        Assert.Equal("Sort: Completed Desc ↓", view.SortSummary);
        Assert.True(view.SyncEnabled);
        Assert.All(
            view.Columns,
            column =>
            {
                Assert.Equal("Completed", column.SortLabel);
                Assert.Equal("Desc ↓", column.SortDirectionHint);
            });
    }

    // Test kind: contract test.
    [Fact]
    public void FailedInitialReadPreservesLaunchFilterAndSort()
    {
        // Arrange
        using var temp = new TestBoardRoot();
        temp.SeedWithFixture();
        string[] args =
        [
            "--root", temp.Root,
            "--filter", "stream",
            "--sort", "title",
            "--sort-direction", "asc",
        ];
        var startup = BoardHostStartup.Create(args, temp.Root);
        File.Delete(Path.Combine(temp.Root, ".fleet", "board.sqlite3"));

        // Act
        BoardView view = startup.TryLoadInitialView();

        // Assert
        Assert.Equal($"Fleet board — {Path.GetFileName(temp.Root)}", view.Heading);
        Assert.Equal("Board read failed", view.StatusLine);
        Assert.Equal("stream", view.FilterQuery);
        Assert.True(view.HasFilter);
        Assert.Equal("Sort: Title Asc ↑", view.SortSummary);
        Assert.Contains("no fleet board", view.Error, StringComparison.Ordinal);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void WorkspaceNameFallsBackToFleetWhenTheRootHasNoName()
    {
        // Act
        string name = BoardHostStartup.WorkspaceNameFor("/");

        // Assert
        Assert.Equal("Fleet", name);
    }

    // Test kind: collaboration test.
    [Fact]
    public void RunWritesInvalidSortErrorsAndReturnsTwoWithoutLaunching()
    {
        // Arrange
        using var temp = new TestBoardRoot();
        temp.SeedWithFixture();
        var launcher = new RecordingLauncher(0);
        using var error = new StringWriter();
        string[] args = ["--root", temp.Root, "--sort", "unknown"];

        // Act
        var exitCode = BoardHostEntry.Run(args, temp.Root, null, new InMemoryFleetFileSystem(), launcher, error);

        // Assert
        Assert.Equal(2, exitCode);
        Assert.Equal(0, launcher.Calls);
        Assert.Contains("unknown sort choice 'unknown'", error.ToString(), StringComparison.Ordinal);
    }

    // Test kind: collaboration test.
    [Fact]
    public void RunInvokesTheOwnedLauncherWithPreparedStartup()
    {
        // Arrange
        using var temp = new TestBoardRoot();
        temp.SeedWithFixture();
        var launcher = new RecordingLauncher(7);
        using var error = new StringWriter();
        string[] args = ["--root", temp.Root];

        // Act
        var exitCode = BoardHostEntry.Run(args, temp.Root, null, new InMemoryFleetFileSystem(), launcher, error);

        // Assert
        Assert.Equal(7, exitCode);
        Assert.Equal(1, launcher.Calls);
        Assert.Same(args, launcher.Args);
        Assert.NotNull(launcher.Startup);
        Assert.Equal(temp.Root, launcher.Startup!.Options.Root);
        Assert.NotNull(launcher.Startup.Client);
        Assert.Equal(string.Empty, error.ToString());
    }

    // Test kind: collaboration test.
    [Fact]
    public void RunWritesArgumentErrorsAndReturnsTwoWithoutLaunching()
    {
        // Arrange
        using var temp = new TestBoardRoot();
        var launcher = new RecordingLauncher(0);
        using var error = new StringWriter();

        // Act
        var exitCode = BoardHostEntry.Run(["--unknown"], temp.Root, null, new InMemoryFleetFileSystem(), launcher, error);

        // Assert
        Assert.Equal(2, exitCode);
        Assert.Equal(0, launcher.Calls);
        Assert.Contains("unknown option '--unknown'", error.ToString(), StringComparison.Ordinal);
    }

    // Test kind: collaboration test.
    [Fact]
    public void RunWritesBoardErrorsAndReturnsOneWithoutLaunching()
    {
        // Arrange
        using var temp = new TestBoardRoot();
        var launcher = new RecordingLauncher(0);
        using var error = new StringWriter();

        // Act
        var exitCode = BoardHostEntry.Run(["--root", temp.Root], temp.Root, null, new InMemoryFleetFileSystem(), launcher, error);

        // Assert
        Assert.Equal(1, exitCode);
        Assert.Equal(0, launcher.Calls);
        Assert.Contains("no fleet board", error.ToString(), StringComparison.Ordinal);
    }

    // Test kind: collaboration test.
    [Fact]
    public void RunUsesTheBundledRootWhenRootIsOmitted()
    {
        // Arrange
        using var temp = new TestBoardRoot();
        temp.SeedWithFixture();
        var bundle = new TestBundle();
        bundle.PutRoot(temp.Root);
        var launcher = new BoardHostEntryTests.RecordingLauncher(9);
        using var error = new StringWriter();

        // Act
        var exitCode = BoardHostEntry.Run(
            [],
            "/unrelated-current-directory",
            bundle.ProcessPath,
            bundle.Files,
            launcher,
            error);

        // Assert
        Assert.Equal(9, exitCode);
        Assert.Equal(1, launcher.Calls);
        Assert.NotNull(launcher.Startup);
        Assert.Null(launcher.Startup!.Options.Root);
        Assert.Equal(Path.GetFileName(temp.Root), launcher.Startup.TryLoadInitialView().BoardName);
        Assert.Equal(string.Empty, error.ToString());
    }

    // Test kind: collaboration test.
    [Fact]
    public void RunKeepsTheOriginDevFooterWhenTheBundleCarriesAStamp()
    {
        // Arrange
        using var temp = new TestBoardRoot();
        temp.SeedWithFixture();
        var bundle = new TestBundle();
        bundle.PutRoot(temp.Root);
        bundle.PutVersion("1.2.3+abc1234");
        var launcher = new BoardHostEntryTests.RecordingLauncher(0);
        using var error = new StringWriter();

        // Act
        var exitCode = BoardHostEntry.Run(
            [],
            "/unrelated-current-directory",
            bundle.ProcessPath,
            bundle.Files,
            launcher,
            error);

        // Assert
        Assert.Equal(0, exitCode);
        Assert.Equal(
            "Read-only board snapshot · 10 cards in 8 columns",
            launcher.Startup!.TryLoadInitialView().Footer);
    }

    // Test kind: collaboration test.
    [Fact]
    public void RunWritesUnexpectedFailuresAndReturnsOne()
    {
        // Arrange
        using var temp = new TestBoardRoot();
        temp.SeedWithFixture();
        var launcher = new ThrowingLauncher(new IOException("launch channel unavailable"));
        using var error = new StringWriter();
        string[] args = ["--root", temp.Root];

        // Act
        var exitCode = BoardHostEntry.Run(args, temp.Root, null, new InMemoryFleetFileSystem(), launcher, error);

        // Assert
        Assert.Equal(1, exitCode);
        Assert.Contains("board read failed: launch channel unavailable", error.ToString(), StringComparison.Ordinal);
    }

    internal sealed class RecordingLauncher(int exitCode) : IBoardHostLauncher
    {
        public int Calls { get; private set; }

        public string[]? Args { get; private set; }

        public BoardHostStartup? Startup { get; private set; }

        public int Launch(string[] args, BoardHostStartup startup)
        {
            Calls++;
            Args = args;
            Startup = startup;
            return exitCode;
        }
    }

    private sealed class ThrowingLauncher(Exception failure) : IBoardHostLauncher
    {
        public int Launch(string[] args, BoardHostStartup startup) => throw failure;
    }
}

/// <summary>
/// Collaboration and state-based tests for the reserved host-safe proof mode
/// and the Program boundary that runs it before constructing a launcher.
/// </summary>
public sealed class BoardHostProofTests
{
    // Test kind: state-based unit/microtest.
    [Fact]
    public void TryRunProofReturnsNullForNormalArguments()
    {
        // Arrange
        using var output = new StringWriter();
        using var error = new StringWriter();
        string[] args = ["--root", "/workspace"];

        // Act
        var exitCode = BoardHostEntry.TryRunProof(args, output, error);

        // Assert
        Assert.Null(exitCode);
        Assert.Equal(string.Empty, output.ToString());
        Assert.Equal(string.Empty, error.ToString());
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void TryRunProofPrintsTheMarkerForTheReservedPreUiMode()
    {
        // Arrange
        using var output = new StringWriter();
        using var error = new StringWriter();
        string[] args = [BoardHostEntry.ProofOption, BoardHostEntry.ProofMode];

        // Act
        var exitCode = BoardHostEntry.TryRunProof(args, output, error);

        // Assert
        Assert.Equal(0, exitCode);
        Assert.Equal(BoardHostEntry.ProofMarker + Environment.NewLine, output.ToString());
        Assert.Equal(string.Empty, error.ToString());
    }

    // Test kind: state-based unit/microtest.
    [Theory]
    [InlineData("--board-app-proof")]
    [InlineData("--board-app-proof", "other")]
    [InlineData("--board-app-proof=pre-ui")]
    [InlineData("--root", "/workspace", "--board-app-proof", "pre-ui")]
    [InlineData("--board-app-proof", "pre-ui", "--extra")]
    public void TryRunProofFailsClosedForMalformedProofArguments(params string[] args)
    {
        // Arrange
        using var output = new StringWriter();
        using var error = new StringWriter();

        // Act
        var exitCode = BoardHostEntry.TryRunProof(args, output, error);

        // Assert
        Assert.Equal(2, exitCode);
        Assert.Equal(string.Empty, output.ToString());
        Assert.Contains("invalid board app proof", error.ToString(), StringComparison.Ordinal);
    }

    // Test kind: collaboration test.
    [Fact]
    public void ProgramRunHandlesProofModeWithoutConstructingTheUiLauncher()
    {
        // Arrange
        using var output = new StringWriter();
        using var error = new StringWriter();
        var constructed = false;
        Func<IBoardHostLauncher> launcher = () =>
        {
            constructed = true;
            return new BoardHostEntryTests.RecordingLauncher(0);
        };
        string[] args = [BoardHostEntry.ProofOption, BoardHostEntry.ProofMode];

        // Act
        var exitCode = Program.Run(args, launcher, output, error);

        // Assert
        Assert.Equal(0, exitCode);
        Assert.False(constructed);
        Assert.Contains(BoardHostEntry.ProofMarker, output.ToString(), StringComparison.Ordinal);
        Assert.Equal(string.Empty, error.ToString());
    }

    // Test kind: collaboration test.
    [Fact]
    public void ProgramRunRejectsMalformedProofModeWithoutConstructingTheUiLauncher()
    {
        // Arrange
        using var output = new StringWriter();
        using var error = new StringWriter();
        var constructed = false;
        Func<IBoardHostLauncher> launcher = () =>
        {
            constructed = true;
            return new BoardHostEntryTests.RecordingLauncher(0);
        };
        string[] args = [BoardHostEntry.ProofOption, "not-a-mode"];

        // Act
        var exitCode = Program.Run(args, launcher, output, error);

        // Assert
        Assert.Equal(2, exitCode);
        Assert.False(constructed);
        Assert.Equal(string.Empty, output.ToString());
        Assert.Contains("invalid board app proof", error.ToString(), StringComparison.Ordinal);
    }
}

public sealed class BoardDefaultRootTests
{
    public static TheoryData<string?> UnavailableProcessPaths => new()
    {
        null,
        string.Empty,
        "   ",
        Path.GetPathRoot(Path.GetTempPath()),
    };

    // Test kind: state-based unit/microtest.
    [Fact]
    public void ResolveUsesAnExplicitRootRelativeToTheSuppliedCurrentDirectory()
    {
        // Arrange
        var bundle = new TestBundle();
        bundle.PutRoot("/bundled/workspace");
        string cwd = Path.Combine(Path.GetTempPath(), "board-cwd-" + Guid.NewGuid().ToString("N"));
        bundle.Files.Put(Path.Combine(cwd, "Resources", "board-root"), "/decoy/workspace");

        // Act
        string root = BoardDefaultRoot.Resolve("relative/board", bundle.ProcessPath, cwd, bundle.Files);

        // Assert
        Assert.Equal(Path.GetFullPath(Path.Combine(cwd, "relative", "board")), root);
        Assert.Empty(bundle.Files.Reads);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void ResolvePrefersTheUsableBundledRootOverTheCurrentDirectoryAndIgnoresCwdDecoys()
    {
        // Arrange
        var bundle = new TestBundle();
        string workspace = Path.Combine(Path.GetTempPath(), "board-workspace-" + Guid.NewGuid().ToString("N"));
        bundle.PutRoot("  " + workspace + " \n");
        string cwd = Path.Combine(Path.GetTempPath(), "board-cwd-" + Guid.NewGuid().ToString("N"));
        bundle.Files.Put(Path.Combine(cwd, "Resources", "board-root"), "/decoy/workspace");
        bundle.Files.Put(Path.Combine(cwd, "board-root"), "/decoy/workspace");

        // Act
        string root = BoardDefaultRoot.Resolve(null, bundle.ProcessPath, cwd, bundle.Files);

        // Assert
        Assert.Equal(Path.GetFullPath(workspace), root);
        Assert.Equal([bundle.RootPath], bundle.Files.Reads);
    }

    // Test kind: state-based unit/microtest.
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   \n")]
    [InlineData("relative/workspace")]
    public void ResolveFallsBackToTheCurrentDirectoryWhenBundledRootIsMissingOrUnusable(string? contents)
    {
        // Arrange
        var bundle = new TestBundle();
        if (contents is not null)
        {
            bundle.PutRoot(contents);
        }

        string cwd = Path.Combine(Path.GetTempPath(), "board-cwd-" + Guid.NewGuid().ToString("N"));
        bundle.Files.Put(Path.Combine(cwd, "Resources", "board-root"), "/decoy/workspace");

        // Act
        string root = BoardDefaultRoot.Resolve(null, bundle.ProcessPath, cwd, bundle.Files);

        // Assert
        Assert.Equal(Path.GetFullPath(cwd), root);
        Assert.Equal([bundle.RootPath], bundle.Files.Reads);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void ResolveFallsBackToTheCurrentDirectoryWhenAnAbsoluteBundledRootIsInvalid()
    {
        // Arrange
        var bundle = new TestBundle();
        bundle.PutRoot("/workspace\0invalid");
        string cwd = Path.Combine(Path.GetTempPath(), "board-cwd-" + Guid.NewGuid().ToString("N"));

        // Act
        string root = BoardDefaultRoot.Resolve(null, bundle.ProcessPath, cwd, bundle.Files);

        // Assert
        Assert.Equal(Path.GetFullPath(cwd), root);
        Assert.Equal([bundle.RootPath], bundle.Files.Reads);
    }

    // Test kind: state-based unit/microtest.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ResolveFallsBackToTheCurrentDirectoryWhenBundledRootCannotBeRead(bool unauthorized)
    {
        // Arrange
        var bundle = new TestBundle();
        Exception failure = unauthorized
            ? new UnauthorizedAccessException("denied")
            : new IOException("unavailable");
        bundle.Files.Fail(bundle.RootPath, failure);
        string cwd = Path.Combine(Path.GetTempPath(), "board-cwd-" + Guid.NewGuid().ToString("N"));

        // Act
        string root = BoardDefaultRoot.Resolve(null, bundle.ProcessPath, cwd, bundle.Files);

        // Assert
        Assert.Equal(Path.GetFullPath(cwd), root);
        Assert.Equal([bundle.RootPath], bundle.Files.Reads);
    }

    // Test kind: state-based unit/microtest.
    [Theory]
    [MemberData(nameof(UnavailableProcessPaths))]
    public void ResolveIgnoresMetadataWhenProcessPathIsUnavailable(string? processPath)
    {
        // Arrange
        var files = new InMemoryFleetFileSystem();
        string cwd = Path.Combine(Path.GetTempPath(), "board-cwd-" + Guid.NewGuid().ToString("N"));
        files.Put(Path.Combine(cwd, "Resources", "board-root"), "/decoy/workspace");

        // Act
        string root = BoardDefaultRoot.Resolve(null, processPath, cwd, files);

        // Assert
        Assert.Equal(Path.GetFullPath(cwd), root);
        Assert.Empty(files.Reads);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void ResolveRejectsABlankExplicitRoot()
    {
        // Arrange
        var files = new InMemoryFleetFileSystem();
        var bundle = new TestBundle();

        // Act
        Exception? exception = Record.Exception(
            () => BoardDefaultRoot.Resolve("   ", bundle.ProcessPath, "/cwd", files));

        // Assert
        Assert.IsType<ArgumentException>(exception);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void ReadBundledVersionReadsOnceFromTheBundleResourcesAndTrimsTheStamp()
    {
        // Arrange
        var bundle = new TestBundle();
        bundle.PutVersion(" 0.8.23+3b8fd2b \n");
        string cwd = Path.Combine(Path.GetTempPath(), "board-cwd-" + Guid.NewGuid().ToString("N"));
        bundle.Files.Put(Path.Combine(cwd, "Resources", "board-version"), "9.9.9+decoy");

        // Act
        string? version = BoardDefaultRoot.ReadBundledVersion(bundle.ProcessPath, bundle.Files);

        // Assert
        Assert.Equal("0.8.23+3b8fd2b", version);
        Assert.Equal([bundle.VersionPath], bundle.Files.Reads);
    }

    // Test kind: state-based unit/microtest.
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" \n")]
    public void ReadBundledVersionOmitsMissingOrBlankStamps(string? contents)
    {
        // Arrange
        var bundle = new TestBundle();
        if (contents is not null)
        {
            bundle.PutVersion(contents);
        }

        // Act
        string? version = BoardDefaultRoot.ReadBundledVersion(bundle.ProcessPath, bundle.Files);

        // Assert
        Assert.Null(version);
        Assert.Equal([bundle.VersionPath], bundle.Files.Reads);
    }

    // Test kind: state-based unit/microtest.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReadBundledVersionOmitsUnreadableStamps(bool unauthorized)
    {
        // Arrange
        var bundle = new TestBundle();
        Exception failure = unauthorized
            ? new UnauthorizedAccessException("denied")
            : new IOException("unavailable");
        bundle.Files.Fail(bundle.VersionPath, failure);

        // Act
        string? version = BoardDefaultRoot.ReadBundledVersion(bundle.ProcessPath, bundle.Files);

        // Assert
        Assert.Null(version);
        Assert.Equal([bundle.VersionPath], bundle.Files.Reads);
    }

    // Test kind: state-based unit/microtest.
    [Theory]
    [MemberData(nameof(UnavailableProcessPaths))]
    public void ReadBundledVersionIgnoresMetadataWhenProcessPathIsUnavailable(string? processPath)
    {
        // Arrange
        var files = new InMemoryFleetFileSystem();
        string cwd = Path.Combine(Path.GetTempPath(), "board-cwd-" + Guid.NewGuid().ToString("N"));
        files.Put(Path.Combine(cwd, "Resources", "board-version"), "9.9.9+decoy");

        // Act
        string? version = BoardDefaultRoot.ReadBundledVersion(processPath, files);

        // Assert
        Assert.Null(version);
        Assert.Empty(files.Reads);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void ReadBundledVersionIgnoresCwdMetadataDecoys()
    {
        // Arrange
        var bundle = new TestBundle();
        string cwd = Path.Combine(Path.GetTempPath(), "board-cwd-" + Guid.NewGuid().ToString("N"));
        bundle.Files.Put(Path.Combine(cwd, "Resources", "board-version"), "9.9.9+decoy");

        // Act
        string? version = BoardDefaultRoot.ReadBundledVersion(bundle.ProcessPath, bundle.Files);

        // Assert
        Assert.Null(version);
        Assert.Equal([bundle.VersionPath], bundle.Files.Reads);
    }
}

internal sealed class TestBundle
{
    public TestBundle()
    {
        BaseDirectory = Path.Combine(
            Path.GetTempPath(),
            "board-bundle-" + Guid.NewGuid().ToString("N"));
        ProcessPath = Path.Combine(
            BaseDirectory,
            "BoardPrototype.app",
            "Contents",
            "MacOS",
            "BoardPrototype");
        ResourcesDirectory = Path.Combine(
            BaseDirectory,
            "BoardPrototype.app",
            "Contents",
            "Resources");
        RootPath = Path.Combine(ResourcesDirectory, "board-root");
        VersionPath = Path.Combine(ResourcesDirectory, "board-version");
    }

    public string BaseDirectory { get; }

    public string ProcessPath { get; }

    public string ResourcesDirectory { get; }

    public string RootPath { get; }

    public string VersionPath { get; }

    public InMemoryFleetFileSystem Files { get; } = new();

    public void PutRoot(string contents) => Files.Put(RootPath, contents);

    public void PutVersion(string contents) => Files.Put(VersionPath, contents);
}

internal sealed class InMemoryFleetFileSystem : IFleetFileSystem
{
    private readonly Dictionary<string, string> files = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Exception> failures = new(StringComparer.Ordinal);

    public List<string> Reads { get; } = [];

    public int ProcessId => 0;

    public string NewLine => "\n";

    public string HomeDirectory => "/";

    public void Put(string path, string contents) => files[Path.GetFullPath(path)] = contents;

    public void Fail(string path, Exception failure) => failures[Path.GetFullPath(path)] = failure;

    public bool FileExists(string path) => files.ContainsKey(Path.GetFullPath(path));

    public bool DirectoryExists(string path) => false;

    public string ReadAllText(string path)
    {
        string fullPath = Path.GetFullPath(path);
        Reads.Add(fullPath);
        if (failures.TryGetValue(fullPath, out Exception? failure))
        {
            throw failure;
        }

        if (files.TryGetValue(fullPath, out string? contents))
        {
            return contents;
        }

        throw new FileNotFoundException("missing file", fullPath);
    }

    public string ReadAllText(string path, Encoding encoding) => ReadAllText(path);

    public long GetFileLength(string path) => throw new NotSupportedException();

    public void WriteAllText(string path, string contents) => throw new NotSupportedException();

    public void WriteAllText(string path, string contents, Encoding encoding) => throw new NotSupportedException();

    public void AppendAllText(string path, string contents, Encoding encoding) => throw new NotSupportedException();

    public byte[] ReadAllBytes(string path) => throw new NotSupportedException();

    public byte[] ReadAllBytesShared(string path) => throw new NotSupportedException();

    public void WriteAllBytes(string path, byte[] content) => throw new NotSupportedException();

    public void Move(string source, string destination) => throw new NotSupportedException();

    public void MoveWithoutOverwrite(string source, string destination) => throw new NotSupportedException();

    public void MoveDirectory(string source, string destination) => throw new NotSupportedException();

    public void DeleteFile(string path) => throw new NotSupportedException();

    public void DeleteDirectory(string path, bool recursive) => throw new NotSupportedException();

    public void CreateDirectory(string path) => throw new NotSupportedException();

    public string NewTemporaryPath(string prefix, string extension) => throw new NotSupportedException();

    public IReadOnlyList<string> GetFileSystemEntries(string path) => throw new NotSupportedException();

    public void CreatePrivateDirectory(string path) => throw new NotSupportedException();

    public Stream OpenExclusive(string path) => throw new NotSupportedException();
}
