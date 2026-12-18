namespace BoardPrototype.Core;

/// <summary>
/// Framework-neutral board projection read from the authoritative board query
/// path. The snapshot is immutable data; no UI framework type crosses this
/// boundary.
/// </summary>
public sealed record BoardSnapshot(
    string Root,
    string Subject,
    string Summary,
    IReadOnlyList<BoardColumnSnapshot> Columns);

/// <summary>
/// One board column in canonical display order.
/// </summary>
public sealed record BoardColumnSnapshot(
    string Key,
    string Label,
    IReadOnlyList<BoardCardSnapshot> Cards);

/// <summary>
/// One task card as the board renders it.
/// </summary>
public sealed record BoardCardSnapshot(
    string Id,
    string Title,
    string Size,
    string Risk,
    int Priority,
    int Approvals,
    int ReviewCount,
    IReadOnlyList<string> Dependencies,
    string? BlockedReason,
    bool LeaseExpired,
    bool Unmerged);

/// <summary>
/// Narrow read-only port for the board screen. Implementations project the
/// authoritative board without mutating it.
/// </summary>
public interface IBoardSnapshotReadPort
{
    BoardSnapshot Read();
}
