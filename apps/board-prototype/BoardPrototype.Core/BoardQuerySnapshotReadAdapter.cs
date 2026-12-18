using OcFleet.Core;

namespace BoardPrototype.Core;

/// <summary>
/// Read adapter from the core board query handler to the prototype's owned
/// snapshot port. It only calls query methods and never reaches a write path or
/// a persistence store directly.
/// </summary>
public sealed class BoardQuerySnapshotReadAdapter(BoardQueryHandler queries) : IBoardSnapshotReadPort
{
    public BoardSnapshot Read()
    {
        var status = queries.Status();
        var cards = queries.BoardCards();
        return BoardProjection.Create(status.Status, cards.Tasks);
    }
}
