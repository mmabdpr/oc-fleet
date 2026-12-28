using OcFleet.Core;

namespace BoardPrototype.Core;

/// <summary>
/// Read adapter from the core board query handler to the owned snapshot port.
/// It only calls query methods and never reaches a write path or a persistence
/// store directly.
/// </summary>
public sealed class BoardQuerySnapshotReadAdapter(BoardQueryHandler queries) : IBoardSnapshotReadPort
{
    public BoardSnapshot Read()
    {
        BoardStatusReadModel status = queries.Status();
        TaskListReadModel tasks = queries.List(includeArchived: true);
        return BoardProjection.Create(status.Status, tasks.Tasks);
    }
}

/// <summary>
/// Read adapter from the core task detail query to the owned detail port.
/// </summary>
public sealed class BoardQueryDetailReadAdapter(BoardQueryHandler queries) : IBoardTaskDetailReadPort
{
    public BoardTaskDetailSnapshot Read(string taskId)
    {
        TaskDetailReadModel detail = queries.Show(taskId, includeReviews: true, includeAttachments: true);
        return BoardDetailProjection.Create(detail.Task);
    }
}
