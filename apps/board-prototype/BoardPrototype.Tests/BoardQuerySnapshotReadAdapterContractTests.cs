using BoardPrototype.Core;
using OcFleet.Core;

namespace BoardPrototype.Tests;

/// <summary>
/// Contract tests for the production snapshot read adapter. They compose the
/// real core SQLite board, the real board read adapter, the query handler, and
/// the prototype adapter, then assert the semantic snapshot the native UI
/// relies on.
/// </summary>
public sealed class BoardQuerySnapshotReadAdapterContractTests
{
    // Test kind: contract test.
    [Fact]
    public void ReadProjectsTheRealSqliteBoardThroughTheQueryHandler()
    {
        // Arrange
        using var temp = new TempBoard();
        var board = temp.Open();
        var ready = board.AddTask(new AddTaskRequest
        {
            Title = "First ready task",
            Acceptance = "Snapshot shows the ready card.",
            Ready = true,
            Size = TaskSize.S,
            Risk = TaskRisk.Standard,
            Priority = 10,
        });
        var blocked = board.AddTask(new AddTaskRequest
        {
            Title = "Blocked follow-up",
            Acceptance = "Snapshot shows the blocked reason.",
            Ready = true,
            DependsOn = [ready.Id],
            Size = TaskSize.M,
            Risk = TaskRisk.Risky,
            Priority = 20,
            ReviewCount = 2,
        });
        _ = board.BlockTask(blocked.Id, "waiting on review");
        _ = board.AddTask(new AddTaskRequest
        {
            Title = "Later backlog task",
            Size = TaskSize.Xs,
            Priority = 80,
        });
        var queries = new BoardQueryHandler(new FleetBoardReadAdapter(board));
        var adapter = new BoardQuerySnapshotReadAdapter(queries);

        // Act
        var snapshot = adapter.Read();

        // Assert
        Assert.Equal(temp.Root, snapshot.Root);
        Assert.Equal(Path.GetFileName(temp.Root), snapshot.Subject);
        Assert.Contains(" · Ready 1 · Review 0 · Blocked 1 · Done 0 (0 unmerged)", snapshot.Summary, StringComparison.Ordinal);
        Assert.Equal(
            ["doing", "ready", "review", "blocked", "backlog", "done"],
            snapshot.Columns.Select(column => column.Key));
        Assert.Equal(
            ["DOING", "READY", "REVIEW", "BLOCKED", "BACKLOG", "DONE"],
            snapshot.Columns.Select(column => column.Label));

        var readyCard = Assert.Single(snapshot.Columns[1].Cards);
        Assert.Equal(ready.Id, readyCard.Id);
        Assert.Equal("First ready task", readyCard.Title);
        Assert.Equal("S", readyCard.Size);
        Assert.Equal("standard", readyCard.Risk);
        Assert.Equal(10, readyCard.Priority);
        Assert.Equal(0, readyCard.Approvals);
        Assert.Equal(1, readyCard.ReviewCount);
        Assert.Empty(readyCard.Dependencies);

        var blockedCard = Assert.Single(snapshot.Columns[3].Cards);
        Assert.Equal(blocked.Id, blockedCard.Id);
        Assert.Equal("Blocked follow-up", blockedCard.Title);
        Assert.Equal("M", blockedCard.Size);
        Assert.Equal("risky", blockedCard.Risk);
        Assert.Equal([ready.Id], blockedCard.Dependencies);
        Assert.Equal("waiting on review", blockedCard.BlockedReason);

        var backlogCard = Assert.Single(snapshot.Columns[4].Cards);
        Assert.Equal("Later backlog task", backlogCard.Title);
        Assert.Equal("XS", backlogCard.Size);
    }

    // Test kind: contract test.
    [Fact]
    public void ReadDoesNotChangeTheBoardListing()
    {
        // Arrange
        using var temp = new TempBoard();
        var board = temp.Open();
        _ = board.AddTask(new AddTaskRequest { Title = "Backlog task", Size = TaskSize.Xs });
        var before = board.ListTasks().Select(task => (task.Id, task.Title, task.Status)).ToArray();
        var adapter = new BoardQuerySnapshotReadAdapter(
            new BoardQueryHandler(new FleetBoardReadAdapter(board)));

        // Act
        var snapshot = adapter.Read();

        // Assert
        Assert.Equal("Backlog task", Assert.Single(snapshot.Columns[4].Cards).Title);
        Assert.Equal(
            before,
            board.ListTasks().Select(task => (task.Id, task.Title, task.Status)).ToArray());
    }

    // Test kind: contract test.
    [Fact]
    public void ReadLeavesTheRealSqliteBoardFilesByteIdentical()
    {
        // Arrange
        using var temp = new TempBoard();
        var board = temp.Open();
        _ = board.AddTask(new AddTaskRequest { Title = "Read-only task", Size = TaskSize.Xs });
        var adapter = new BoardQuerySnapshotReadAdapter(
            new BoardQueryHandler(new FleetBoardReadAdapter(board)));
        var before = temp.Snapshot();

        // Act
        var snapshot = adapter.Read();

        // Assert
        Assert.Equal("Read-only task", Assert.Single(snapshot.Columns[4].Cards).Title);
        Assert.Equal(before, temp.Snapshot());
    }

    private sealed class TempBoard : IDisposable
    {
        public TempBoard()
        {
            Root = Path.Combine(
                Path.GetTempPath(),
                "board-prototype-contract-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            var store = new SqliteBoardStore(Root, create: true);
            store.EnsureCreated();
        }

        public string Root { get; }

        public string Snapshot() => BoardFileSnapshot.Capture(Root);

        public FleetBoard Open()
        {
            var git = new SystemGitProbe();
            var processes = new SystemProcessRunner();
            var files = new SystemFleetFileSystem();
            var clock = new SystemClock();
            var source = new SqliteBoardSource(
                git,
                processes,
                new SystemDeliveryProcess(processes, git),
                files,
                clock);
            return source.Open(Root);
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Root, recursive: true);
            }
            catch (IOException)
            {
                // A leftover temporary directory is harmless.
            }
            catch (UnauthorizedAccessException)
            {
                // A leftover temporary directory is harmless.
            }
        }
    }
}
