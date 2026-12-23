using Microsoft.Data.Sqlite;
using OcFleet.Core;
using OcFleet.Engine;

namespace OcFleet.Tests;

/// <summary>
/// Test kinds: state-based unit for the review overloads, and external-boundary
/// integration for the read-only SQLite task probe.
/// </summary>
public sealed class BoardReviewTaskPresenceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "oc-fleet-presence-" + Guid.NewGuid().ToString("N"));

    public BoardReviewTaskPresenceTests()
    {
        Directory.CreateDirectory(_root);
        GitRunner.Ensure(_root, "init", "-q", "--initial-branch=main");
        GitRunner.Ensure(_root, "config", "user.email", "fleet@example.test");
        GitRunner.Ensure(_root, "config", "user.name", "Fleet Test");
        GitRunner.Ensure(_root, "config", "commit.gpgsign", "false");
        File.WriteAllText(Path.Combine(_root, "README.md"), "test\n");
        GitRunner.Ensure(_root, "add", "README.md");
        GitRunner.Ensure(_root, "-c", "commit.gpgsign=false", "commit", "-q", "-m", "initial");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // Best effort.
        }
    }

    private static SqliteBoardTaskProbe Probe() => new SqliteBoardTaskProbe(TestFiles.FileSystem, TestClocks.Real());

    private FleetBoardReviews Unbound() => new(_root, TestClocks.Real(), TestFiles.FileSystem);

    private FleetTask AddTask()
    {
        _ = FleetInitializer.Initialize(_root, TestClocks.Real(), new SystemGitProbe(), TestFiles.FileSystem);
        return TestBoards.Open(_root).AddTask(new AddTaskRequest { Title = "work", Acceptance = "done", Size = TaskSize.Xs, Ready = true });
    }

    [Fact]
    public void ProbeReportsNoTasksWhenTheBoardFileIsMissing()
    {
        // Arrange
        var probe = Probe();

        // Act
        var has = probe.HasTasks(_root);

        // Assert
        Assert.False(has);
    }

    [Fact]
    public void ProbeReportsNoTasksWhenTheBoardFileIsEmpty()
    {
        // Arrange
        Directory.CreateDirectory(Path.GetDirectoryName(FleetRoot.BoardPath(_root))!);
        File.WriteAllBytes(FleetRoot.BoardPath(_root), []);

        // Act
        var has = Probe().HasTasks(_root);

        // Assert
        Assert.False(has);
    }

    [Fact]
    public void ProbeReportsNoTasksWhenTheBoardFileIsCorrupt()
    {
        // Arrange
        Directory.CreateDirectory(Path.GetDirectoryName(FleetRoot.BoardPath(_root))!);
        File.WriteAllText(FleetRoot.BoardPath(_root), "not a database, just text padding padding padding");

        // Act
        var has = Probe().HasTasks(_root);

        // Assert
        Assert.False(has);
    }

    [Fact]
    public void ProbeReportsNoTasksOnAnInitializedEmptyBoard()
    {
        // Arrange
        _ = FleetInitializer.Initialize(_root, TestClocks.Real(), new SystemGitProbe(), TestFiles.FileSystem);

        // Act
        var has = Probe().HasTasks(_root);

        // Assert
        Assert.False(has);
    }

    [Fact]
    public void ProbeReportsTasksWhenAnActiveTaskExists()
    {
        // Arrange
        _ = AddTask();

        // Act
        var has = Probe().HasTasks(_root);

        // Assert
        Assert.True(has);
    }

    [Fact]
    public void ProbeIgnoresArchivedTasks()
    {
        // Arrange
        var task = AddTask();
        _ = new FleetArchives(_root, TestClocks.Real(), TestFiles.FileSystem)
            .Archive(task.Id, OcFleet.Core.TaskStatus.Ready, "done with it", "test");

        // Act
        var has = Probe().HasTasks(_root);

        // Assert
        Assert.False(has);
    }

    [Fact]
    public void UnboundReviewsRefuseToOpenTheBoardForAStatusQuery()
    {
        // Arrange
        var reviews = Unbound();

        // Act
        var error = Record.Exception(() => reviews.Status());

        // Assert
        Assert.Equal("board_not_bound", Assert.IsType<FleetException>(error).Code);
    }

    [Fact]
    public void SetTaskWithKnownPresenceLinksTheTaskAndReportsDue()
    {
        // Arrange
        var reviews = Unbound();

        // Act
        var status = reviews.SetTask("T-0001", hasTasks: true);

        // Assert
        Assert.Equal("T-0001", status.TaskId);
        Assert.True(status.Due);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void MarkReviewedWithKnownPresenceReportsTheReviewTimestampOnlyWhenTasksExist(bool hasTasks, bool reported)
    {
        // Arrange
        var reviews = Unbound();

        // Act
        var status = reviews.MarkReviewed(3, hasTasks);

        // Assert
        Assert.Equal(reported, status.LastReviewedAt is not null);
        Assert.Equal(3, status.IntervalDays);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PortMarkReviewedAsksTheReadOnlyProbeForTaskPresence(bool hasTasks)
    {
        // Arrange
        var port = new FleetBoardReviewsPort(_root, TestClocks.Real(), TestFiles.FileSystem, new FixedTaskProbe(hasTasks));

        // Act
        var status = port.MarkReviewed(null);

        // Assert
        Assert.Equal(hasTasks, status.LastReviewedAt is not null);
    }

    [Fact]
    public void PortSetTaskUsesTheSuppliedPresence()
    {
        // Arrange
        var port = new FleetBoardReviewsPort(_root, TestClocks.Real(), TestFiles.FileSystem, new FixedTaskProbe(false));

        // Act
        var status = port.SetTask("T-0009", hasTasks: true);

        // Assert
        Assert.True(status.Due);
        Assert.Equal("T-0009", status.TaskId);
    }

    // Test kind: contract (guardrail). Engine collaborators on routes must be
    // unable to reach a board source: neither port keeps one.
    [Theory]
    [InlineData(typeof(FleetBoardReviewsPort))]
    [InlineData(typeof(FleetSyncPort))]
    public void EngineRoutePortsHoldNoRawBoardSourceOrProbe(Type port)
    {
        // Arrange
        const System.Reflection.BindingFlags all = System.Reflection.BindingFlags.Instance
            | System.Reflection.BindingFlags.Static
            | System.Reflection.BindingFlags.Public
            | System.Reflection.BindingFlags.NonPublic;

        // Act
        var held = port.GetFields(all)
            .Select(field => field.FieldType)
            .Where(type => typeof(IBoardSource).IsAssignableFrom(type) || typeof(IBoardProbe).IsAssignableFrom(type))
            .Where(type => type != typeof(IBoardSource) || port != typeof(FleetSyncPort))
            .ToList();

        // Assert
        Assert.Empty(held);
    }

    [Fact]
    public void UnboundBoardSourceRefusesToOpen()
    {
        // Arrange
        var source = new UnboundBoardSource();

        // Act
        var error = Record.Exception(() => source.Open(_root));

        // Assert
        Assert.Equal("board_not_bound", Assert.IsType<FleetException>(error).Code);
    }

    private sealed class FixedTaskProbe(bool result) : IBoardTaskProbe
    {
        public bool HasTasks(string root) => result;
    }
}
