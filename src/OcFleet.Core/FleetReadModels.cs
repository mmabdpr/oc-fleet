namespace OcFleet.Core;

/// <summary>
/// Read model for the board status query. It projects the board's current
/// counts, work in progress, and next actions without exposing the writable
/// board API.
/// </summary>
public sealed record BoardStatusReadModel(BoardStatus Status);

/// <summary>
/// Read model for a task list query.
/// </summary>
public sealed record TaskListReadModel(IReadOnlyList<FleetTask> Tasks);

/// <summary>
/// Read model for a task detail (show) query.
/// </summary>
public sealed record TaskDetailReadModel(FleetTask Task);

/// <summary>
/// Read model for the board card query used by the renderer.
/// </summary>
public sealed record BoardTasksReadModel(IReadOnlyList<BoardTask> Tasks);

/// <summary>
/// The only port a query handler may depend on. Every member reads board state
/// and none of them mutate it.
/// </summary>
public interface IBoardReadPort
{
    BoardStatus ReadStatus();

    IReadOnlyList<FleetTask> ReadTasks(
        TaskStatus? status,
        bool readyOnly,
        int? limit,
        bool includeArchived,
        int? offset);

    FleetTask ReadTask(string taskId, bool includeReviews, bool includeAttachments);

    IReadOnlyList<BoardTask> ReadBoardCards();
}

/// <summary>
/// Query handler for board status, task lists, and task detail. It depends only
/// on <see cref="IBoardReadPort"/>, so it cannot mutate the board.
/// </summary>
public sealed class BoardQueryHandler(IBoardReadPort read)
{
    public BoardStatusReadModel Status() => new(read.ReadStatus());

    public TaskListReadModel List(
        TaskStatus? status = null,
        bool readyOnly = false,
        int? limit = null,
        bool includeArchived = false,
        int? offset = null) =>
        new(read.ReadTasks(status, readyOnly, limit, includeArchived, offset));

    public TaskDetailReadModel Show(
        string taskId,
        bool includeReviews = false,
        bool includeAttachments = false) =>
        new(read.ReadTask(taskId, includeReviews, includeAttachments));

    public BoardTasksReadModel BoardCards() => new(read.ReadBoardCards());
}

/// <summary>
/// Adapter that implements the read port over the existing board read methods.
/// The board still owns writes until the command slice; this adapter exposes
/// only the read half to query handlers.
/// </summary>
public sealed class FleetBoardReadAdapter(FleetBoard board) : IBoardReadPort
{
    public BoardStatus ReadStatus() => board.StatusSummary();

    public IReadOnlyList<FleetTask> ReadTasks(
        TaskStatus? status,
        bool readyOnly,
        int? limit,
        bool includeArchived,
        int? offset) =>
        board.ListTasks(status, readyOnly, limit, includeArchived, offset);

    public FleetTask ReadTask(string taskId, bool includeReviews, bool includeAttachments) =>
        board.GetTask(taskId, includeReviews, includeAttachments);

    public IReadOnlyList<BoardTask> ReadBoardCards() => board.BoardTasks();
}
