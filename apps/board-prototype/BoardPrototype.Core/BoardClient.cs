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
    private BoardSnapshot? snapshot;
    private BoardSortState sort = BoardSortModel.Default();
    private string filter = string.Empty;
    private string? selectedTaskId;
    private BoardTaskDetailSnapshot? detail;
    private string? error;

    public BoardView LoadInitial()
    {
        try
        {
            snapshot = snapshots.Read();
            error = null;
            return Build();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            throw AsReadFailure(exception);
        }
    }

    public BoardView Refresh()
    {
        try
        {
            var next = snapshots.Read();
            snapshot = next;
            error = null;
            if (selectedTaskId is not null)
            {
                if (!ContainsTask(next, selectedTaskId))
                {
                    selectedTaskId = null;
                    detail = null;
                }
                else
                {
                    try
                    {
                        detail = details.Read(selectedTaskId);
                    }
                    catch (Exception exception) when (exception is not OutOfMemoryException)
                    {
                        selectedTaskId = null;
                        detail = null;
                        error = AsReadFailure(exception).Message;
                    }
                }
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            error = AsReadFailure(exception).Message;
        }

        return Build();
    }

    public BoardView OpenDetail(string taskId)
    {
        try
        {
            detail = details.Read(taskId);
            selectedTaskId = taskId;
            error = null;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            selectedTaskId = null;
            detail = null;
            error = AsReadFailure(exception).Message;
        }

        return Build();
    }

    public BoardView CloseDetail()
    {
        selectedTaskId = null;
        detail = null;
        return Build();
    }

    public BoardView SetFilter(string? query)
    {
        filter = query ?? string.Empty;
        return Build();
    }

    public BoardView ClearFilter()
    {
        filter = string.Empty;
        return Build();
    }

    public BoardView ChooseSharedSort(string choiceKey, string? direction = null)
    {
        sort = BoardSortModel.ApplyShared(sort, choiceKey, direction);
        return Build();
    }

    public BoardView ChooseSort(string column, string choiceKey, string? direction = null)
    {
        sort = BoardSortModel.Apply(sort, column, choiceKey, direction);
        return Build();
    }

    public BoardView FlipSort(string column)
    {
        sort = BoardSortModel.Flip(sort, column);
        return Build();
    }

    public BoardView ToggleSync()
    {
        sort = BoardSortModel.ToggleSync(sort);
        return Build();
    }

    internal BoardView CurrentView() => Build();

    private BoardView Build()
    {
        var current = snapshot
            ?? throw new InvalidOperationException("the board has not been loaded");
        return BoardViewBuilder.Build(current, sort, filter, detail, error);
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
