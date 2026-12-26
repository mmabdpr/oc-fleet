namespace BoardPrototype.Core;

/// <summary>
/// One selectable sort option matching the shared board model.
/// </summary>
public sealed record BoardSortChoice(string Key, string Label, string ShortLabel);

/// <summary>
/// One active sort key and direction.
/// </summary>
public sealed record BoardSort(string Key, string Direction);

/// <summary>
/// Sorting state for the board: one shared sort while synchronized, or a
/// per-column sort map when synchronization is off.
/// </summary>
public sealed record BoardSortState(
    bool Sync,
    BoardSort? Active,
    IReadOnlyDictionary<string, BoardSort> Columns);

/// <summary>
/// Pure sorting and synced-sorting model mirroring the shared board UI logic.
/// </summary>
public static class BoardSortModel
{
    public const string DefaultChoice = "default";

    private static readonly string[] ColumnOrder =
    [
        "doing",
        "ready",
        "review",
        "blocked",
        "backlog",
        "done",
        "cancelled",
        "archived",
    ];

    private static readonly IReadOnlyList<BoardSortChoice> AllChoices =
    [
        new("default", "Default order", "Sort"),
        new("priority", "Priority", "P"),
        new("created", "Created", "Created"),
        new("updated", "Last changed", "Changed"),
        new("completed", "Completed", "Done"),
        new("started", "Started", "Started"),
        new("title", "Title", "Title"),
        new("size", "Size", "Size"),
    ];

    private static readonly Dictionary<string, BoardSortChoice> ChoicesByKey =
        AllChoices.ToDictionary(choice => choice.Key, StringComparer.Ordinal);

    private static readonly Dictionary<string, string> ColumnTitles =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["backlog"] = "Backlog",
            ["ready"] = "Ready",
            ["doing"] = "Doing",
            ["review"] = "Review",
            ["blocked"] = "Blocked",
            ["done"] = "Done",
            ["cancelled"] = "Cancelled",
            ["archived"] = "Archived",
            ["all"] = "All",
        };

    private static readonly string[] BacklogReadyChoices =
        [DefaultChoice, "priority", "created", "updated", "title", "size"];

    private static readonly string[] ActiveColumnChoices =
        [DefaultChoice, "priority", "created", "updated", "started", "title", "size"];

    private static readonly string[] CompletedColumnChoices =
        [DefaultChoice, "priority", "created", "updated", "completed", "started", "title", "size"];

    public static IReadOnlyList<BoardSortChoice> All => AllChoices;

    public static BoardSortState Default()
    {
        var active = new BoardSort("updated", "desc");
        return new BoardSortState(true, active, SortedColumns(active, new Dictionary<string, BoardSort>()));
    }

    public static IReadOnlyList<BoardSortChoice> ChoicesFor(string column)
    {
        var keys = column switch
        {
            "backlog" or "ready" => BacklogReadyChoices,
            "done" or "archived" => CompletedColumnChoices,
            "doing" or "review" or "blocked" or "cancelled" => ActiveColumnChoices,
            _ => AllChoices.Select(choice => choice.Key).ToArray(),
        };
        return keys.Select(key => ChoicesByKey[key]).ToArray();
    }

    public static string Label(string key) => ChoicesByKey[key].Label;

    public static string ShortLabel(string key) => ChoicesByKey[key].ShortLabel;

    public static string DialogTitle(string column)
    {
        var title = ColumnTitles.TryGetValue(column, out var known)
            ? known
            : Capitalize(column);
        return $"Sort {title}";
    }

    public static string DirectionHint(string direction) =>
        direction == "asc" ? "Asc ↑" : "Desc ↓";

    public static string LinkSortsLabel(bool sync) =>
        sync ? "Link sorts: on" : "Link sorts: off";

    private static string Capitalize(string column) =>
        column.Length == 0 ? string.Empty : char.ToUpperInvariant(column[0]) + column[1..];

    public static string DefaultDirection(string key) => key switch
    {
        "priority" or "created" or "updated" or "completed" or "started" => "desc",
        "title" or "size" => "asc",
        _ => throw new ArgumentException($"unknown sort key '{key}'", nameof(key)),
    };

    public static BoardSortState Apply(
        BoardSortState state,
        string column,
        string choiceKey,
        string? direction = null)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (!ChoicesByKey.ContainsKey(choiceKey))
        {
            throw new ArgumentException($"unknown sort choice '{choiceKey}'", nameof(choiceKey));
        }

        if (choiceKey == DefaultChoice)
        {
            if (state.Sync)
            {
                return state with { Active = null, Columns = new Dictionary<string, BoardSort>() };
            }

            var withoutColumn = state.Columns
                .Where(pair => pair.Key != column)
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
            return state with { Active = null, Columns = withoutColumn };
        }

        var resolvedDirection = direction ?? DefaultDirection(choiceKey);
        if (resolvedDirection is not ("asc" or "desc"))
        {
            throw new ArgumentException($"unknown sort direction '{resolvedDirection}'", nameof(direction));
        }

        var sort = new BoardSort(choiceKey, resolvedDirection);
        if (state.Sync)
        {
            return state with { Active = sort, Columns = SortedColumns(sort, state.Columns) };
        }

        return state with { Active = sort, Columns = WithColumnSort(state.Columns, column, sort) };
    }

    /// <summary>
    /// Applies the launch-time shared sort choice across every column and
    /// enables synchronized sorting. The chosen key is validated by the same
    /// rules as interactive column choices; the default choice clears sorting.
    /// </summary>
    public static BoardSortState ApplyShared(
        BoardSortState state,
        string choiceKey,
        string? direction = null)
    {
        ArgumentNullException.ThrowIfNull(state);
        return Apply(state with { Sync = true }, "shared", choiceKey, direction);
    }

    public static BoardSortState Flip(BoardSortState state, string column)
    {
        ArgumentNullException.ThrowIfNull(state);
        var current = Effective(state, column);
        if (current is null)
        {
            return state;
        }

        var flipped = current with { Direction = current.Direction == "asc" ? "desc" : "asc" };
        return state.Sync
            ? state with { Active = flipped, Columns = SortedColumns(flipped, state.Columns) }
            : state with { Active = flipped, Columns = WithColumnSort(state.Columns, column, flipped) };
    }

    public static BoardSortState ToggleSync(BoardSortState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (state.Sync)
        {
            return state with { Sync = false };
        }

        if (state.Active is null)
        {
            return state with { Sync = true, Columns = new Dictionary<string, BoardSort>() };
        }

        return state with { Sync = true, Columns = SortedColumns(state.Active, state.Columns) };
    }

    public static BoardSort? Effective(BoardSortState state, string column)
    {
        ArgumentNullException.ThrowIfNull(state);
        return state.Sync ? state.Active : state.Columns.GetValueOrDefault(column);
    }

    public static IReadOnlyList<BoardCardSnapshot> SortCards(
        IReadOnlyList<BoardCardSnapshot> cards,
        BoardSort? sort)
    {
        ArgumentNullException.ThrowIfNull(cards);
        var copy = cards.ToArray();
        if (sort is null)
        {
            return copy;
        }

        Array.Sort(copy, (left, right) => CompareCards(left, right, sort));
        return copy;
    }

    private static Dictionary<string, BoardSort> SortedColumns(
        BoardSort sort,
        IReadOnlyDictionary<string, BoardSort> existing)
    {
        var columns = new Dictionary<string, BoardSort>(StringComparer.Ordinal);
        foreach (var column in ColumnOrder)
        {
            columns[column] = sort;
        }

        foreach (var pair in existing)
        {
            columns[pair.Key] = sort;
        }

        return columns;
    }

    private static Dictionary<string, BoardSort> WithColumnSort(
        IReadOnlyDictionary<string, BoardSort> columns,
        string column,
        BoardSort sort)
    {
        var copy = columns.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        copy[column] = sort;
        return copy;
    }

    private static int CompareCards(BoardCardSnapshot left, BoardCardSnapshot right, BoardSort sort)
    {
        var leftValue = Value(left, sort.Key);
        var rightValue = Value(right, sort.Key);
        if (!leftValue.Present && !rightValue.Present)
        {
            return StringComparer.Ordinal.Compare(left.Id, right.Id);
        }

        if (!leftValue.Present)
        {
            return 1;
        }

        if (!rightValue.Present)
        {
            return -1;
        }

        var comparison = leftValue.Numeric
            ? leftValue.Number.CompareTo(rightValue.Number)
            : StringComparer.Ordinal.Compare(leftValue.Text, rightValue.Text);
        if (comparison == 0)
        {
            return StringComparer.Ordinal.Compare(left.Id, right.Id);
        }

        var normalized = Math.Sign(comparison);
        return sort.Direction == "desc" ? -normalized : normalized;
    }

    private static SortValue Value(BoardCardSnapshot card, string key) => key switch
    {
        "priority" => SortValue.FromNumber(card.Priority),
        "created" => SortValue.FromText(card.CreatedAt),
        "updated" => SortValue.FromText(card.UpdatedAt),
        "completed" => SortValue.FromText(card.CompletedAt),
        "started" => SortValue.FromText(card.StartedAt),
        "title" => SortValue.FromText(card.Title.ToLowerInvariant()),
        "size" => SortValue.FromSize(card.Size),
        _ => throw new ArgumentException($"unknown sort key '{key}'", nameof(key)),
    };

    private readonly record struct SortValue(bool Present, bool Numeric, long Number, string Text)
    {
        public static SortValue FromNumber(long value) => new(true, true, value, string.Empty);

        public static SortValue FromText(string? value) =>
            string.IsNullOrWhiteSpace(value)
                ? default
                : new SortValue(true, false, 0, value);

        public static SortValue FromSize(string value)
        {
            var rank = value.ToUpperInvariant() switch
            {
                "XS" => 0,
                "S" => 1,
                "M" => 2,
                "L" => 3,
                _ => -1,
            };
            return rank < 0
                ? default
                : new SortValue(true, true, rank, string.Empty);
        }
    }
}

/// <summary>
/// Pure read-only card filter. The read-only contract matches task id, title,
/// owner, and touches case-insensitively. The list read model does not include
/// a task's sync reference; the sync reference remains visible in filtered
/// task detail reads.
/// </summary>
public static class BoardFilter
{
    public static IReadOnlyList<BoardCardSnapshot> Cards(
        IReadOnlyList<BoardCardSnapshot> cards,
        string? query)
    {
        ArgumentNullException.ThrowIfNull(cards);
        var normalized = query?.Trim().ToLowerInvariant() ?? string.Empty;
        if (normalized.Length == 0)
        {
            return cards.ToArray();
        }

        return cards.Where(card => Matches(card, normalized)).ToArray();
    }

    public static bool Matches(BoardCardSnapshot card, string? query)
    {
        ArgumentNullException.ThrowIfNull(card);
        var normalized = query?.Trim().ToLowerInvariant() ?? string.Empty;
        if (normalized.Length == 0)
        {
            return true;
        }

        return FieldMatches(card.Id, normalized)
            || FieldMatches(card.Title, normalized)
            || FieldMatches(card.Owner, normalized)
            || card.Touches.Any(touch => FieldMatches(touch, normalized));
    }

    private static bool FieldMatches(string? value, string normalized) =>
        value is not null && value.ToLowerInvariant().Contains(normalized, StringComparison.Ordinal);
}
