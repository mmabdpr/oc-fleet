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
    IReadOnlyList<BoardColumnView> Columns);

/// <summary>
/// One column of the board view.
/// </summary>
public sealed record BoardColumnView(
    string AccentKey,
    string Heading,
    int Count,
    IReadOnlyList<BoardCardView> Cards);

/// <summary>
/// One card of the board view with display-ready text.
/// </summary>
public sealed record BoardCardView(
    string Id,
    string Title,
    string Meta,
    IReadOnlyList<string> Details,
    IReadOnlyList<string> Warnings);
