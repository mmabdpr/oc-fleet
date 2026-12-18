namespace BoardPrototype.Core;

/// <summary>
/// Loads the board screen through the injected read port and maps it to the
/// framework-neutral view. Host adapters call this once at startup and on
/// refresh, then render only the returned descriptors.
/// </summary>
public sealed class BoardScreenLoader(IBoardSnapshotReadPort snapshots)
{
    public BoardView Load() => BoardViewBuilder.Build(snapshots.Read());
}
