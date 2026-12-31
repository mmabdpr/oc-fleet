using OcFleet.Core;

namespace BoardPrototype.Core;

/// <summary>
/// Owned read-only board client state. It composes the snapshot and detail read
/// ports, holds only presentation state (sort, filter, selection, last error),
/// and turns every interaction or safe refresh into a new framework-neutral
/// view. It never calls a write path.
/// </summary>
public sealed class BoardClient(
    IBoardSnapshotReadPort snapshots,
    IBoardTaskDetailReadPort details)
{
    private readonly object gate = new();
    private BoardSnapshot? snapshot;
    private BoardSortState sort = BoardSortModel.Default();
    private string filter = string.Empty;
    private string? selectedTaskId;
    private BoardTaskDetailSnapshot? detail;
    private string? pendingDetailTaskId;
    private string? interactionError;
    private string? statusError;

    public BoardSnapshot? Snapshot
    {
        get
        {
            lock (gate)
            {
                return snapshot;
            }
        }
    }

    public string? Error
    {
        get
        {
            lock (gate)
            {
                return statusError;
            }
        }
    }

    /// <summary>
    /// Applies launch filter and sort immediately so reads never hold the state
    /// lock while the first snapshot is loading. A launch detail selection is
    /// recorded and read once the first snapshot arrives, including after a
    /// retry succeeds.
    /// </summary>
    public BoardView ConfigureLaunchState(
        string? filterQuery,
        string? sortChoice,
        string? sortDirection,
        string? detailTaskId)
    {
        lock (gate)
        {
            if (filterQuery is not null)
            {
                filter = filterQuery;
            }

            if (sortChoice is not null)
            {
                sort = BoardSortModel.ApplyShared(sort, sortChoice, sortDirection);
            }

            pendingDetailTaskId = detailTaskId;
            return Build();
        }
    }

    public BoardView LoadInitial()
    {
        BoardSnapshot next;
        try
        {
            next = snapshots.Read();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            throw AsReadFailure(exception);
        }

        lock (gate)
        {
            snapshot = next;
            interactionError = null;
            statusError = null;
            _ = ApplyPendingDetailLocked();
            return Build();
        }
    }

    public bool TryLoadInitial()
    {
        BoardSnapshot next;
        try
        {
            next = snapshots.Read();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            string message = AsReadFailure(exception).Message;
            lock (gate)
            {
                statusError = message;
                interactionError = message;
            }

            return false;
        }

        lock (gate)
        {
            snapshot = next;
            interactionError = null;
            statusError = null;
            _ = ApplyPendingDetailLocked();
            return true;
        }
    }

    public BoardView Refresh()
    {
        lock (gate)
        {
            if (snapshot is null && interactionError is null)
            {
                return Build();
            }
        }

        BoardSnapshot? next = null;
        string? failure = null;
        try
        {
            next = snapshots.Read();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            failure = AsReadFailure(exception).Message;
        }

        lock (gate)
        {
            if (next is not null)
            {
                snapshot = next;
                interactionError = null;
                statusError = null;
                bool pendingApplied = ApplyPendingDetailLocked();
                if (!pendingApplied)
                {
                    RefreshSelectedDetail(next);
                }
            }
            else
            {
                interactionError = failure;
                statusError = failure;
            }

            return Build();
        }
    }

    public BoardView OpenDetail(string taskId)
    {
        lock (gate)
        {
            pendingDetailTaskId = null;
            try
            {
                detail = details.Read(taskId);
                selectedTaskId = taskId;
                interactionError = null;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                selectedTaskId = null;
                detail = null;
                interactionError = AsReadFailure(exception).Message;
            }

            return Build();
        }
    }

    public BoardView CloseDetail()
    {
        lock (gate)
        {
            pendingDetailTaskId = null;
            selectedTaskId = null;
            detail = null;
            return Build();
        }
    }

    public BoardView SetFilter(string? query)
    {
        lock (gate)
        {
            filter = query ?? string.Empty;
            return Build();
        }
    }

    public BoardView ClearFilter()
    {
        lock (gate)
        {
            filter = string.Empty;
            return Build();
        }
    }

    public BoardView ChooseSharedSort(string choiceKey, string? direction = null)
    {
        lock (gate)
        {
            sort = BoardSortModel.ApplyShared(sort, choiceKey, direction);
            return Build();
        }
    }

    public BoardView ChooseSort(string column, string choiceKey, string? direction = null)
    {
        lock (gate)
        {
            sort = BoardSortModel.Apply(sort, column, choiceKey, direction);
            return Build();
        }
    }

    public BoardView FlipSort(string column)
    {
        lock (gate)
        {
            sort = BoardSortModel.Flip(sort, column);
            return Build();
        }
    }

    public BoardView ToggleSync()
    {
        lock (gate)
        {
            sort = BoardSortModel.ToggleSync(sort);
            return Build();
        }
    }

    internal BoardView CurrentView()
    {
        lock (gate)
        {
            return Build();
        }
    }

    private BoardView Build()
    {
        if (snapshot is not { } current)
        {
            return BoardViewBuilder.Placeholder(
                "Fleet",
                interactionError is null ? "Reading board…" : "Board read failed",
                interactionError,
                sort,
                filter);
        }

        return BoardViewBuilder.Build(current, sort, filter, detail, interactionError);
    }

    private bool ApplyPendingDetailLocked()
    {
        if (pendingDetailTaskId is not { } taskId)
        {
            return false;
        }

        pendingDetailTaskId = null;
        try
        {
            detail = details.Read(taskId);
            selectedTaskId = taskId;
            interactionError = null;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            selectedTaskId = null;
            detail = null;
            interactionError = AsReadFailure(exception).Message;
        }

        return true;
    }

    private void RefreshSelectedDetail(BoardSnapshot next)
    {
        if (selectedTaskId is null)
        {
            return;
        }

        if (!ContainsTask(next, selectedTaskId))
        {
            selectedTaskId = null;
            detail = null;
            return;
        }

        try
        {
            detail = details.Read(selectedTaskId);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            selectedTaskId = null;
            detail = null;
            interactionError = AsReadFailure(exception).Message;
        }
    }

    private static bool ContainsTask(BoardSnapshot board, string taskId) =>
        board.Columns
            .SelectMany(column => column.Cards)
            .Any(card => string.Equals(card.Id, taskId, StringComparison.Ordinal));

    private static FleetException AsReadFailure(Exception exception) =>
        exception as FleetException
        ?? new FleetException(
            $"board read failed: {exception.Message}",
            "board_read_failed");
}
