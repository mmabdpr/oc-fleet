using BoardPrototype.Core;
using OcFleet.Core;
using TaskStatus = OcFleet.Core.TaskStatus;

namespace BoardPrototype.Tests;

/// <summary>
/// Contract tests for the production snapshot and detail read adapters. They
/// compose the real core SQLite board, the real board read adapter, the query
/// handler, and the owned adapters, then assert the semantic projections the
/// native UI relies on.
/// </summary>
public sealed class BoardQuerySnapshotReadAdapterContractTests
{
    // Test kind: contract test.
    [Fact]
    public void ReadProjectsTheRealSqliteBoardThroughTheQueryHandler()
    {
        // Arrange
        using var temp = new TempBoard();
        FleetBoard board = temp.Open();
        FleetTask ready = board.AddTask(new AddTaskRequest
        {
            Title = "First ready task",
            Acceptance = "Snapshot shows the ready card.",
            Ready = true,
            Size = TaskSize.S,
            Risk = TaskRisk.Standard,
            Priority = 10,
            Touches = ["apps/board"],
        });
        FleetTask blocked = board.AddTask(new AddTaskRequest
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
        BoardSnapshot snapshot = adapter.Read();

        // Assert
        Assert.Equal(temp.Root, snapshot.Root);
        Assert.Equal(Path.GetFileName(temp.Root), snapshot.Subject);
        Assert.Contains(" · Ready 1 · Review 0 · Blocked 1 · Done 0 (0 unmerged)", snapshot.Summary, StringComparison.Ordinal);
        Assert.Equal(
            ["doing", "ready", "review", "blocked", "backlog", "done", "cancelled", "archived"],
            snapshot.Columns.Select(column => column.Key));
        Assert.Equal(
            ["DOING", "READY", "REVIEW", "BLOCKED", "BACKLOG", "DONE", "CANCELLED", "ARCHIVED"],
            snapshot.Columns.Select(column => column.Label));

        BoardCardSnapshot readyCard = Assert.Single(snapshot.Columns[1].Cards);
        Assert.Equal(ready.Id, readyCard.Id);
        Assert.Equal("First ready task", readyCard.Title);
        Assert.Equal("S", readyCard.Size);
        Assert.Equal("standard", readyCard.Risk);
        Assert.Equal(10, readyCard.Priority);
        Assert.Equal(0, readyCard.Approvals);
        Assert.Equal(1, readyCard.ReviewCount);
        Assert.Empty(readyCard.Dependencies);
        Assert.Equal(["apps/board"], readyCard.Touches);
        Assert.False(string.IsNullOrWhiteSpace(readyCard.CreatedAt));
        Assert.False(string.IsNullOrWhiteSpace(readyCard.UpdatedAt));

        BoardCardSnapshot blockedCard = Assert.Single(snapshot.Columns[3].Cards);
        Assert.Equal(blocked.Id, blockedCard.Id);
        Assert.Equal("Blocked follow-up", blockedCard.Title);
        Assert.Equal("M", blockedCard.Size);
        Assert.Equal("risky", blockedCard.Risk);
        Assert.Equal([ready.Id], blockedCard.Dependencies);
        Assert.Equal("waiting on review", blockedCard.BlockedReason);

        BoardCardSnapshot backlogCard = Assert.Single(snapshot.Columns[4].Cards);
        Assert.Equal("Later backlog task", backlogCard.Title);
        Assert.Equal("XS", backlogCard.Size);
        Assert.Equal(80, backlogCard.Priority);
    }

    // Test kind: contract test.
    [Fact]
    public void ReadDoesNotChangeTheBoardListing()
    {
        // Arrange
        using var temp = new TempBoard();
        FleetBoard board = temp.Open();
        _ = board.AddTask(new AddTaskRequest { Title = "Backlog task", Size = TaskSize.Xs });
        (string Id, string Title, TaskStatus Status)[] before = board.ListTasks().Select(task => (task.Id, task.Title, task.Status)).ToArray();
        var adapter = new BoardQuerySnapshotReadAdapter(
            new BoardQueryHandler(new FleetBoardReadAdapter(board)));

        // Act
        BoardSnapshot snapshot = adapter.Read();

        // Assert
        Assert.Equal("Backlog task", Assert.Single(snapshot.Columns[4].Cards).Title);
        Assert.Equal(
            before,
            board.ListTasks().Select(task => (task.Id, task.Title, task.Status)).ToArray());
    }

    // Test kind: contract test.
    [Fact]
    public void ReadRoutesTerminalTasksToCancelledAndArchivedLanesWithoutChangingActiveCounts()
    {
        // Arrange
        using var temp = new TempBoard();
        FleetBoard board = temp.Open();
        _ = board.AddTask(new AddTaskRequest
        {
            Title = "Active ready task",
            Acceptance = "Still active work.",
            Ready = true,
            Size = TaskSize.S,
            Risk = TaskRisk.Standard,
            Priority = 10,
        });
        FleetTask cancelled = board.AddTask(new AddTaskRequest
        {
            Title = "Cancelled task",
            Acceptance = "Unarchived cancellation.",
            Size = TaskSize.Xs,
            Risk = TaskRisk.Trivial,
            Priority = 20,
        });
        _ = board.CancelTask(cancelled.Id, "superseded");
        FleetTask archivedCancelled = board.AddTask(new AddTaskRequest
        {
            Title = "Archived cancellation",
            Acceptance = "Archived cancellation.",
            Size = TaskSize.Xs,
            Risk = TaskRisk.Trivial,
            Priority = 30,
        });
        _ = board.CancelTask(archivedCancelled.Id, "obsolete");
        _ = board.ArchiveTask(archivedCancelled.Id, "cleanup");
        FleetTask archivedDone = board.AddTask(new AddTaskRequest
        {
            Title = "Archived done task",
            Acceptance = "Integrated work archived after done.",
            Size = TaskSize.S,
            Risk = TaskRisk.Standard,
            Priority = 40,
        });
        var store = new SqliteBoardStore(temp.Root);
        using (FleetDbContext database = store.Create())
        {
            TaskEntity entity = database.Tasks.Single(item => item.Id == archivedDone.Id);
            entity.Status = TaskStatus.Done;
            entity.CompletedAt = "2026-01-01T11:00:00Z";
            entity.IntegratedAt = "2026-01-01T11:15:00Z";
            database.SaveChanges();
        }

        _ = board.ArchiveTask(archivedDone.Id, "cleanup");
        var adapter = new BoardQuerySnapshotReadAdapter(
            new BoardQueryHandler(new FleetBoardReadAdapter(board)));

        // Act
        BoardSnapshot snapshot = adapter.Read();

        // Assert
        Assert.Equal(
            ["doing", "ready", "review", "blocked", "backlog", "done", "cancelled", "archived"],
            snapshot.Columns.Select(column => column.Key));
        Assert.Equal(
            ["DOING", "READY", "REVIEW", "BLOCKED", "BACKLOG", "DONE", "CANCELLED", "ARCHIVED"],
            snapshot.Columns.Select(column => column.Label));
        Assert.Equal(
            [0, 1, 0, 0, 0, 0, 1, 2],
            snapshot.Columns.Select(column => column.Cards.Count));
        Assert.Contains(
            "Ready 1 · Review 0 · Blocked 0 · Done 0 (0 unmerged)",
            snapshot.Summary,
            StringComparison.Ordinal);
        Assert.Equal([cancelled.Id], snapshot.Columns[6].Cards.Select(card => card.Id));
        Assert.Equal(
            new[] { archivedCancelled.Id, archivedDone.Id }.Order(StringComparer.Ordinal),
            snapshot.Columns[7].Cards.Select(card => card.Id).Order(StringComparer.Ordinal));
        Assert.DoesNotContain(
            snapshot.Columns.Take(6).SelectMany(column => column.Cards),
            card => card.Id == archivedCancelled.Id || card.Id == archivedDone.Id);
    }

    // Test kind: contract test.
    [Fact]
    public void ReadWithArchivedAndCancelledTasksLeavesTheRealSqliteBoardFilesByteIdentical()
    {
        // Arrange
        using var temp = new TempBoard();
        FleetBoard board = temp.Open();
        FleetTask cancelled = board.AddTask(new AddTaskRequest
        {
            Title = "Read-only cancellation",
            Size = TaskSize.Xs,
        });
        _ = board.CancelTask(cancelled.Id, "obsolete");
        FleetTask archived = board.AddTask(new AddTaskRequest
        {
            Title = "Read-only archived task",
            Size = TaskSize.Xs,
        });
        _ = board.CancelTask(archived.Id, "superseded");
        _ = board.ArchiveTask(archived.Id, "cleanup");
        var adapter = new BoardQuerySnapshotReadAdapter(
            new BoardQueryHandler(new FleetBoardReadAdapter(board)));
        var before = temp.Snapshot();

        // Act
        BoardSnapshot snapshot = adapter.Read();

        // Assert
        Assert.Equal(cancelled.Id, Assert.Single(snapshot.Columns[6].Cards).Id);
        Assert.Equal(archived.Id, Assert.Single(snapshot.Columns[7].Cards).Id);
        Assert.Equal(before, temp.Snapshot());
    }

    // Test kind: contract test.
    [Fact]
    public void DetailAdapterReadsUnarchivedCancellationWithStoredStatusHistoryAndNoWrites()
    {
        // Arrange
        using var temp = new TempBoard();
        FleetBoard board = temp.Open();
        FleetTask task = board.AddTask(new AddTaskRequest
        {
            Title = "Cancelled detail task",
            Acceptance = "Detail keeps stored status.",
            Size = TaskSize.S,
            Risk = TaskRisk.Standard,
            Priority = 10,
        });
        _ = board.CancelTask(task.Id, "no longer needed");
        var adapter = new BoardQueryDetailReadAdapter(
            new BoardQueryHandler(new FleetBoardReadAdapter(board)));
        var before = temp.Snapshot();

        // Act
        BoardTaskDetailSnapshot detail = adapter.Read(task.Id);

        // Assert
        Assert.Equal(task.Id, detail.Id);
        Assert.Equal("cancelled", detail.Status);
        Assert.Equal("no longer needed", detail.BlockedReason);
        Assert.Contains(detail.Activity, activity => activity.Kind == "cancelled");
        Assert.Equal(before, temp.Snapshot());
    }

    // Test kind: contract test.
    [Fact]
    public void DetailAdapterReadsArchivedCancellationWithStoredStatusHistoryAndNoWrites()
    {
        // Arrange
        using var temp = new TempBoard();
        FleetBoard board = temp.Open();
        FleetTask task = board.AddTask(new AddTaskRequest
        {
            Title = "Archived detail task",
            Acceptance = "Detail keeps stored status.",
            Size = TaskSize.S,
            Risk = TaskRisk.Standard,
            Priority = 10,
        });
        _ = board.CancelTask(task.Id, "obsolete");
        _ = board.ArchiveTask(task.Id, "cleanup");
        var adapter = new BoardQueryDetailReadAdapter(
            new BoardQueryHandler(new FleetBoardReadAdapter(board)));
        var before = temp.Snapshot();

        // Act
        BoardTaskDetailSnapshot detail = adapter.Read(task.Id);

        // Assert
        Assert.Equal(task.Id, detail.Id);
        Assert.Equal("cancelled", detail.Status);
        Assert.Contains(detail.Activity, activity => activity.Kind == "cancelled");
        Assert.Contains(detail.Activity, activity => activity.Kind == "archived");
        Assert.Equal(before, temp.Snapshot());
    }

    // Test kind: contract test.
    [Fact]
    public void ReadLeavesTheRealSqliteBoardFilesByteIdentical()
    {
        // Arrange
        using var temp = new TempBoard();
        FleetBoard board = temp.Open();
        _ = board.AddTask(new AddTaskRequest { Title = "Read-only task", Size = TaskSize.Xs });
        var adapter = new BoardQuerySnapshotReadAdapter(
            new BoardQueryHandler(new FleetBoardReadAdapter(board)));
        var before = temp.Snapshot();

        // Act
        BoardSnapshot snapshot = adapter.Read();

        // Assert
        Assert.Equal("Read-only task", Assert.Single(snapshot.Columns[4].Cards).Title);
        Assert.Equal(before, temp.Snapshot());
    }

    // Test kind: contract test.
    [Fact]
    public void DetailAdapterProjectsTheRealTaskDetailThroughTheQueryHandler()
    {
        // Arrange
        using var temp = new TempBoard();
        FleetBoard board = temp.Open();
        FleetTask task = board.AddTask(new AddTaskRequest
        {
            Title = "Detail contract task",
            Acceptance = "Detail shows acceptance.",
            Ready = true,
            Size = TaskSize.M,
            Risk = TaskRisk.Risky,
            Priority = 7,
            Touches = ["apps/board"],
        });
        var store = new SqliteBoardStore(temp.Root);
        using (FleetDbContext database = store.Create())
        {
            TaskEntity entity = database.Tasks.Single(item => item.Id == task.Id);
            entity.Status = TaskStatus.Doing;
            entity.Owner = "worker-a";
            entity.Attempts = 1;
            database.SaveChanges();
        }

        _ = board.Checkpoint(task.Id, "checkpoint note", "next step");
        using (FleetDbContext database = store.Create())
        {
            TaskEntity entity = database.Tasks.Single(item => item.Id == task.Id);
            entity.Status = TaskStatus.Review;
            database.SaveChanges();
        }

        _ = board.RecordReview(
            task.Id,
            "primary",
            ReviewVerdict.Approve,
            modelId: null,
            summary: "looks good",
            findings: "none");
        FleetAttachment attachment = board.AddAttachment(new AddAttachmentRequest
        {
            TaskId = task.Id,
            FileName = "note.txt",
            MediaType = "text/plain",
            Content = "hello"u8.ToArray(),
        });
        var adapter = new BoardQueryDetailReadAdapter(
            new BoardQueryHandler(new FleetBoardReadAdapter(board)));

        // Act
        BoardTaskDetailSnapshot detail = adapter.Read(task.Id);

        // Assert
        Assert.Equal(task.Id, detail.Id);
        Assert.Equal("Detail contract task", detail.Title);
        Assert.Equal("review", detail.Status);
        Assert.Equal("M", detail.Size);
        Assert.Equal("risky", detail.Risk);
        Assert.Equal(7, detail.Priority);
        Assert.Equal("worker-a", detail.Owner);
        Assert.Equal("Detail shows acceptance.", detail.Acceptance);
        Assert.Contains("checkpoint note", detail.Checkpoint, StringComparison.Ordinal);
        Assert.Null(detail.Branch);
        Assert.Equal(1, detail.Attempts);
        BoardReviewSnapshot review = Assert.Single(detail.Reviews);
        Assert.Equal("APPROVE", review.Verdict);
        Assert.Equal("primary", review.ModelFamily);
        Assert.Equal("looks good", review.Summary);
        Assert.Equal("none", review.Findings);
        BoardAttachmentSnapshot stored = Assert.Single(detail.Attachments);
        Assert.Equal(attachment.DisplayName, stored.DisplayName);
        Assert.Equal("text/plain", stored.MediaType);
        Assert.Equal(5, stored.ByteSize);
        Assert.NotEmpty(detail.Activity);
        Assert.Null(detail.Delivery);
    }

    // Test kind: contract test.
    [Fact]
    public void DetailAdapterMissingTaskFailsWithoutChangingBoardFiles()
    {
        // Arrange
        using var temp = new TempBoard();
        FleetBoard board = temp.Open();
        _ = board.AddTask(new AddTaskRequest { Title = "Existing task", Size = TaskSize.Xs });
        var adapter = new BoardQueryDetailReadAdapter(
            new BoardQueryHandler(new FleetBoardReadAdapter(board)));
        var before = temp.Snapshot();

        // Act
        Exception exception = Record.Exception(() => adapter.Read("missing-task"));

        // Assert
        Assert.IsType<FleetException>(exception);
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
