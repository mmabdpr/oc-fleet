namespace BoardPrototype.Core;

/// <summary>
/// Framework-neutral description of the board screen. Host adapters translate
/// these descriptors into their own UI controls.
/// </summary>
public sealed record BoardView(
    string Heading,
    string BoardName,
    string StatusLine,
    string Footer,
    string SortSummary,
    string SyncLabel,
    bool SyncEnabled,
    string FilterQuery,
    bool HasFilter,
    string? Error,
    IReadOnlyList<BoardColumnView> Columns,
    BoardTaskDetailView? Detail,
    string? SortWarning = null);

/// <summary>
/// One column of the board view.
/// </summary>
public sealed record BoardColumnView(
    string AccentKey,
    string Heading,
    int Count,
    string SortDialogTitle,
    string SortLabel,
    string SortDirectionHint,
    IReadOnlyList<BoardSortOptionView> SortOptions,
    IReadOnlyList<BoardCardView> Cards,
    bool CanFlipSort = true);

/// <summary>
/// One selectable sort option shown in a column header.
/// </summary>
public sealed record BoardSortOptionView(string Key, string Label, bool Selected);

/// <summary>
/// One card of the board view with display-ready text.
/// </summary>
public sealed record BoardCardView(
    string Id,
    string Title,
    string Meta,
    IReadOnlyList<string> Details,
    IReadOnlyList<string> Warnings);

/// <summary>
/// Framework-neutral description of the task detail panel.
/// </summary>
public sealed record BoardTaskDetailView(
    string Id,
    string Status,
    string Title,
    IReadOnlyList<BoardDetailMetaGroupView> MetaGroups,
    IReadOnlyList<BoardDetailSectionView> Sections);

public sealed record BoardDetailMetaGroupView(
    string Key,
    string Title,
    IReadOnlyList<BoardDetailFieldView> Fields);

public sealed record BoardDetailFieldView(string Label, string Value);

public sealed record BoardDetailSectionView(
    string Key,
    string Heading,
    IReadOnlyList<string> Lines);

/// <summary>
/// Host wiring for read-only view interactions. The host adapts these owned
/// callbacks to its own control events.
/// </summary>
public sealed record BoardViewActions(
    Action<string, string> ChooseSort,
    Action<string> FlipSort,
    Action ToggleSync,
    Action<string?> SetFilter,
    Action ClearFilter,
    Action Refresh,
    Action<string> OpenDetail,
    Action CloseDetail);
