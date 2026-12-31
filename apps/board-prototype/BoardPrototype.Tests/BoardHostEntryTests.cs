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
        Assert.NotNull(startup.LoopPause);
        Assert.Null(startup.FleetOpen);
    }

    // Test kind: contract test.
    [Fact]
    public void CreateWithoutRootStartsTheOpenWorkflowWithoutReadingOrWritingTheCurrentDirectory()
    {
        // Arrange
        using var temp = new TestBoardRoot();
        temp.SeedWithFixture();
        string before = temp.DirectorySnapshot();
        string[] args = [];

        // Act
        var startup = BoardHostStartup.Create(args, temp.Root);

        // Assert
        Assert.Null(startup.Options.Root);
        Assert.Null(startup.Client);
        Assert.Null(startup.LoopPause);
        Assert.NotNull(startup.FleetOpen);
        Assert.NotNull(startup.FleetOpen.Preferences);
        Assert.NotNull(startup.FleetOpen.Inspector);
        Assert.NotNull(startup.FleetOpen.Import);
        Assert.Equal(before, temp.DirectorySnapshot());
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
        var exitCode = BoardHostEntry.Run(args, temp.Root, launcher, error);

        // Assert
        Assert.Equal(2, exitCode);
        Assert.Equal(0, launcher.Calls);
        Assert.Contains("unknown sort choice 'unknown'", error.ToString(), StringComparison.Ordinal);
    }

    // Test kind: collaboration test.
    [Fact]
    public void RunWithoutArgumentsLaunchesTheOpenWorkflowWithoutTouchingTheCurrentDirectory()
    {
        // Arrange
        using var temp = new TestBoardRoot();
        temp.SeedWithFixture();
        string before = temp.DirectorySnapshot();
        var launcher = new RecordingLauncher(3);
        using var error = new StringWriter();
        string[] args = [];

        // Act
        var exitCode = BoardHostEntry.Run(args, temp.Root, launcher, error);

        // Assert
        Assert.Equal(3, exitCode);
        Assert.Same(args, launcher.Args);
        Assert.NotNull(launcher.Startup);
        Assert.Null(launcher.Startup!.Client);
        Assert.NotNull(launcher.Startup.FleetOpen);
        Assert.Equal(before, temp.DirectorySnapshot());
        Assert.Equal(string.Empty, error.ToString());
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
