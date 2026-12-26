using BoardPrototype.Fixture;
using OcFleet.Core;
using TaskStatus = OcFleet.Core.TaskStatus;

namespace BoardPrototype.Tests;

/// <summary>
/// Contract tests for the fixture seeder. They execute the real .NET SQLite
/// schema, then assert the task/dependency/review data that the prototype's
/// launch checks and screenshots rely on. Card and head IDs are deliberately
/// synthetic so tracked fixture files cannot be mistaken for real board data.
/// </summary>
public sealed class BoardFixtureContractTests
{
    private static readonly string[] ExpectedTaskIds =
    [
        "example-task-01",
        "example-task-02",
        "example-task-03",
        "example-task-04",
        "example-task-05",
        "example-task-06",
        "example-task-07",
        "example-task-08",
        "example-task-09",
        "example-task-10",
    ];

    // Test kind: contract test.
    [Fact]
    public void MainSeedsTheVisibleFixtureBoardIntoRealSqlite()
    {
        // Arrange
        using var temp = new TestBoardRoot();
        string[] args = ["--root", temp.Root];

        // Act
        var exitCode = Program.Main(args);

        // Assert
        Assert.Equal(0, exitCode);
        var store = new SqliteBoardStore(temp.Root);
        using FleetDbContext database = store.Create();
        Assert.Equal(
            ExpectedTaskIds,
            database.Tasks
                .AsEnumerable()
                .Select(task => task.Id)
                .Order(StringComparer.Ordinal)
                .ToArray());
        Assert.Equal(
            [
                (TaskStatus.Doing, 2),
                (TaskStatus.Ready, 2),
                (TaskStatus.Review, 1),
                (TaskStatus.Blocked, 2),
                (TaskStatus.Backlog, 1),
                (TaskStatus.Done, 2),
            ],
            database.Tasks
                .AsEnumerable()
                .GroupBy(task => task.Status)
                .OrderBy(group => Array.IndexOf(
                    new[] { TaskStatus.Doing, TaskStatus.Ready, TaskStatus.Review, TaskStatus.Blocked, TaskStatus.Backlog, TaskStatus.Done },
                    group.Key))
                .Select(group => (group.Key, group.Count()))
                .ToArray());
        Assert.Equal(3, database.Dependencies.Count());
        Assert.Equal(4, database.Reviews.Count());
        Assert.Equal("main", database.GetMeta("base_branch"));
        Assert.Equal("1", database.GetMeta("current_iteration"));
    }

    // Test kind: contract test.
    [Fact]
    public void MainIgnoresOtherArgumentsBeforeRootAndStillSeedsTheBoard()
    {
        // Arrange
        using var temp = new TestBoardRoot();
        string[] args = ["--ignored", "--root", temp.Root];

        // Act
        var exitCode = Program.Main(args);

        // Assert
        Assert.Equal(0, exitCode);
        Assert.True(File.Exists(FleetRoot.BoardPath(temp.Root)));
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void MainReturnsTwoWhenRootIsMissing()
    {
        // Arrange
        string[] args = [];

        // Act
        var exitCode = Program.Main(args);

        // Assert
        Assert.Equal(2, exitCode);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void MainReturnsTwoWhenRootFlagHasNoValue()
    {
        // Arrange
        string[] args = ["--root"];

        // Act
        var exitCode = Program.Main(args);

        // Assert
        Assert.Equal(2, exitCode);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void FixtureClockStaysAtTheDeterministicTimestampWhenSleepIsCalled()
    {
        // Arrange
        var clock = new BoardPrototype.Fixture.FixtureClock();

        // Act
        clock.Sleep(TimeSpan.FromHours(1));

        // Assert
        Assert.Equal(
            DateTimeOffset.Parse("2026-01-01T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture),
            clock.UtcNow);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void MainReturnsTwoWhenRootIsWhitespace()
    {
        // Arrange
        string[] args = ["--root", "   "];

        // Act
        var exitCode = Program.Main(args);

        // Assert
        Assert.Equal(2, exitCode);
    }
}
