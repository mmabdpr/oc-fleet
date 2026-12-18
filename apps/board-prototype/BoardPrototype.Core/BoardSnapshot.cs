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
/// One task card as the board renders it, including the read-only fields used
/// by sorting, filtering, and detail selection.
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
    bool Unmerged,
    string? Owner,
    IReadOnlyList<string> Touches,
    string CreatedAt,
    string UpdatedAt,
    string? CompletedAt,
    string? StartedAt);

/// <summary>
/// Narrow read-only port for the board screen. Implementations project the
/// authoritative board without mutating it.
/// </summary>
public interface IBoardSnapshotReadPort
{
    BoardSnapshot Read();
}

/// <summary>
/// Framework-neutral task detail projection read from the authoritative task
/// detail query.
/// </summary>
public sealed record BoardTaskDetailSnapshot(
    string Id,
    string Title,
    string Status,
    string Size,
    string Risk,
    int Priority,
    string? ParentId,
    string? Owner,
    string? LeaseUntil,
    string? CreatedAt,
    string? UpdatedAt,
    string? CompletedAt,
    string? IntegratedAt,
    string? SyncReference,
    string? HeadSha,
    string? Branch,
    IReadOnlyList<string> Touches,
    int Attempts,
    string? BlockedReason,
    string Acceptance,
    string Checkpoint,
    string Body,
    IReadOnlyList<string> Dependencies,
    IReadOnlyList<BoardTaskLinkSnapshot> Children,
    IReadOnlyList<BoardReviewSnapshot> Reviews,
    IReadOnlyList<BoardVerificationSnapshot> Verifications,
    IReadOnlyList<BoardAttachmentSnapshot> Attachments,
    IReadOnlyList<BoardActivitySnapshot> Activity,
    BoardDeliverySnapshot? Delivery);

public sealed record BoardTaskLinkSnapshot(string Id, string Title, string Status);

public sealed record BoardReviewSnapshot(
    string Verdict,
    string ModelFamily,
    string At,
    string Summary,
    string Findings);

public sealed record BoardVerificationSnapshot(string Status, string At, string Evidence);

public sealed record BoardAttachmentSnapshot(
    string DisplayName,
    string MediaType,
    long ByteSize,
    string StoragePath);

public sealed record BoardActivitySnapshot(string Kind, string? Actor, string At, string? Data);

public sealed record BoardDeliverySnapshot(
    int? PullRequestNumber,
    string? Url,
    string Branch,
    string ChecksState,
    int ChecksPassing,
    int ChecksTotal,
    string ReviewState,
    string? Mergeable,
    bool Merged);

/// <summary>
/// Narrow read-only port for one task detail.
/// </summary>
public interface IBoardTaskDetailReadPort
{
    BoardTaskDetailSnapshot Read(string taskId);
}
