using BoardPrototype.Core;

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

        // Assert
        Assert.Equal(temp.Root, startup.Options.Root);
        Assert.Equal(250, startup.Options.RefreshMilliseconds);
        Assert.Equal(Path.GetFileName(temp.Root), startup.InitialView.BoardName);
        Assert.Equal(8, startup.InitialView.Columns.Count);
        Assert.Equal(
            ["doing", "ready", "review", "blocked", "backlog", "done", "cancelled", "archived"],
            startup.InitialView.Columns.Select(column => column.AccentKey));
        Assert.Equal(10, startup.InitialView.Columns.Sum(column => column.Count));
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

        // Assert
        Assert.Null(startup.Options.Root);
        Assert.NotNull(startup.Client);
        Assert.Equal(Path.GetFileName(temp.Root), startup.InitialView.BoardName);
        Assert.Equal(10, startup.InitialView.Columns.Sum(column => column.Count));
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

        // Assert
        Assert.Equal("example-task-05", startup.InitialView.FilterQuery);
        Assert.True(startup.InitialView.HasFilter);
        Assert.Equal(1, startup.InitialView.Columns.Sum(column => column.Count));
        Assert.Equal("example-task-05", startup.InitialView.Detail!.Id);
        Assert.Equal("Sort: Title Asc ↑", startup.InitialView.SortSummary);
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

        // Assert
        Assert.Equal("Sort: Completed Desc ↓", startup.InitialView.SortSummary);
        Assert.True(startup.InitialView.SyncEnabled);
        Assert.All(
            startup.InitialView.Columns,
            column =>
            {
                Assert.Equal("Completed", column.SortLabel);
                Assert.Equal("Desc ↓", column.SortDirectionHint);
            });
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
        var exitCode = BoardHostEntry.Run(args, temp.Root, launcher, error);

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
        var exitCode = BoardHostEntry.Run(args, temp.Root, launcher, error);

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
        var exitCode = BoardHostEntry.Run(["--unknown"], temp.Root, launcher, error);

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
        var exitCode = BoardHostEntry.Run(["--root", temp.Root], temp.Root, launcher, error);

        // Assert
        Assert.Equal(1, exitCode);
        Assert.Equal(0, launcher.Calls);
        Assert.Contains("no fleet board", error.ToString(), StringComparison.Ordinal);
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
        var exitCode = BoardHostEntry.Run(args, temp.Root, launcher, error);

        // Assert
        Assert.Equal(1, exitCode);
        Assert.Contains("board read failed: launch channel unavailable", error.ToString(), StringComparison.Ordinal);
    }

    private sealed class RecordingLauncher(int exitCode) : IBoardHostLauncher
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
