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
/// Deterministic topological order of task ids plus whether the snapshot
/// contains at least one dependency cycle or self-loop.
/// </summary>
public sealed record TopologicalSortResult(IReadOnlyList<string> Ids, bool HasCycle);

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
    public const string TopologicalKey = "topological";
    public const string TopologicalCycleWarning = "Dependency cycle detected; order within the cycle uses priority";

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

    public static IReadOnlyList<BoardSortChoice> All { get; } =
    [
        new("default", "Default order", "Sort"),
        new("priority", "Priority", "P"),
        new("created", "Created", "Created"),
        new("updated", "Last changed", "Changed"),
        new("completed", "Completed", "Done"),
        new("started", "Started", "Started"),
        new("title", "Title", "Title"),
        new("size", "Size", "Size"),
        new(TopologicalKey, "Topological sort", "Topo"),
    ];

    private static readonly Dictionary<string, BoardSortChoice> ChoicesByKey =
        All.ToDictionary(choice => choice.Key, StringComparer.Ordinal);

    private static readonly Dictionary<string, string> ColumnTitles =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["backlog"] = "Backlog",
            ["ready"] = "Ready",
            ["doing"] = "In progress",
            ["review"] = "Review",
            ["blocked"] = "Blocked",
            ["done"] = "Done",
            ["cancelled"] = "Cancelled",
            ["archived"] = "Archived",
            ["all"] = "All",
        };

    private static readonly string[] BacklogReadyChoices =
        [DefaultChoice, "priority", "created", "updated", "title", "size", TopologicalKey];

    private static readonly string[] ActiveColumnChoices =
        [DefaultChoice, "priority", "created", "updated", "started", "title", "size", TopologicalKey];

    private static readonly string[] CompletedColumnChoices =
        [DefaultChoice, "priority", "created", "updated", "completed", "started", "title", "size", TopologicalKey];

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
            _ => All.Select(choice => choice.Key).ToArray(),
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
        "title" or "size" or TopologicalKey => "asc",
        _ => throw new ArgumentException($"unknown sort key '{key}'", nameof(key)),
    };

    /// <summary>Whether the key's direction is fixed and cannot be flipped.</summary>
    public static bool IsFixedDirection(string? key) => key == TopologicalKey;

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

        string resolvedDirection;
        if (choiceKey == TopologicalKey)
        {
            if (direction is not (null or "asc"))
            {
                throw new ArgumentException($"sort choice '{choiceKey}' has a fixed direction", nameof(direction));
            }

            resolvedDirection = "asc";
        }
        else
        {
            resolvedDirection = direction ?? DefaultDirection(choiceKey);
            if (resolvedDirection is not ("asc" or "desc"))
            {
                throw new ArgumentException($"unknown sort direction '{resolvedDirection}'", nameof(direction));
            }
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
        BoardSort? current = Effective(state, column);
        if (current is null || IsFixedDirection(current.Key))
        {
            return state;
        }

        BoardSort flipped = current with { Direction = current.Direction == "asc" ? "desc" : "asc" };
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
        BoardCardSnapshot[] copy = cards.ToArray();
        if (sort is null)
        {
            return copy;
        }

        if (sort.Key == TopologicalKey)
        {
            return SortCardsByTopological(copy, TopologicalOrder(copy));
        }

        Array.Sort(copy, (left, right) => CompareCards(left, right, sort));
        return copy;
    }

    /// <summary>
    /// Orders cards by a precomputed full-snapshot topological result while
    /// preserving every input card and original order for unmatched ids.
    /// </summary>
    public static IReadOnlyList<BoardCardSnapshot> SortCardsByTopological(
        IReadOnlyList<BoardCardSnapshot> cards,
        TopologicalSortResult order)
    {
        ArgumentNullException.ThrowIfNull(cards);
        ArgumentNullException.ThrowIfNull(order);
        var rank = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var index = 0; index < order.Ids.Count; index++)
        {
            rank.TryAdd(order.Ids[index], index);
        }

        return cards
            .Select((card, index) => (
                Card: card,
                Index: index,
                Rank: rank.TryGetValue(card.Id, out var value) ? value : int.MaxValue))
            .OrderBy(entry => entry.Rank)
            .ThenBy(entry => entry.Index)
            .Select(entry => entry.Card)
            .ToArray();
    }

    /// <summary>
    /// Orders every card prerequisites-first using iterative strongly connected
    /// components followed by Kahn's algorithm over the condensation graph.
    /// Ready components are picked by highest priority then smallest ordinal id;
    /// cycle members use the same ordering keys.
    /// </summary>
    public static TopologicalSortResult TopologicalOrder(IReadOnlyList<BoardCardSnapshot> cards)
    {
        ArgumentNullException.ThrowIfNull(cards);
        var count = cards.Count;
        if (count == 0)
        {
            return new TopologicalSortResult([], false);
        }

        TopologyGraph graph = BuildTopologyGraph(cards);
        List<int> finishOrder = FinishOrder(count, graph.Adjacency);
        (int[] component, List<List<int>> members) = Components(count, finishOrder, graph.Reverse);
        ComponentKeys keys = ComputeComponentKeys(cards, members, graph.SelfLoops);
        (HashSet<int>[] adjacency, int[] indegree) = Condensation(count, members.Count, component, graph.Adjacency);
        var ready = new SortedSet<int>(
            Comparer<int>.Create((left, right) => CompareComponents(left, right, keys.Priority, keys.MinId)));
        for (var componentId = 0; componentId < members.Count; componentId++)
        {
            if (indegree[componentId] == 0)
            {
                ready.Add(componentId);
            }
        }

        var ids = new List<string>(count);
        while (ready.Count > 0)
        {
            var componentId = ready.Min;
            ready.Remove(componentId);
            AddComponentIds(ids, members[componentId], cards);
            ReleaseNeighbors(ready, adjacency[componentId], indegree);
        }

        return new TopologicalSortResult(ids, keys.HasCycle);
    }

    private static TopologyGraph BuildTopologyGraph(IReadOnlyList<BoardCardSnapshot> cards)
    {
        var count = cards.Count;
        var idToIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var index = 0; index < count; index++)
        {
            idToIndex.TryAdd(cards[index].Id, index);
        }

        HashSet<int>[] adjacency = CreateSets(count);
        HashSet<int>[] reverse = CreateSets(count);
        var selfLoops = new bool[count];
        for (var index = 0; index < count; index++)
        {
            AddDependencies(index, cards[index], idToIndex, adjacency, reverse, selfLoops);
        }

        return new TopologyGraph(adjacency, reverse, selfLoops);
    }

    private static HashSet<int>[] CreateSets(int count)
    {
        var sets = new HashSet<int>[count];
        for (var index = 0; index < count; index++)
        {
            sets[index] = [];
        }

        return sets;
    }

    private static void AddDependencies(
        int index,
        BoardCardSnapshot card,
        Dictionary<string, int> idToIndex,
        HashSet<int>[] adjacency,
        HashSet<int>[] reverse,
        bool[] selfLoops)
    {
        foreach (var dependency in card.Dependencies)
        {
            if (string.Equals(dependency, card.Id, StringComparison.Ordinal))
            {
                selfLoops[index] = true;
            }

            if (!idToIndex.TryGetValue(dependency, out var prerequisite) || prerequisite == index)
            {
                continue;
            }

            adjacency[prerequisite].Add(index);
            reverse[index].Add(prerequisite);
        }
    }

    private static List<int> FinishOrder(int count, HashSet<int>[] adjacency)
    {
        var visited = new bool[count];
        var finishOrder = new List<int>(count);
        for (var start = 0; start < count; start++)
        {
            if (visited[start])
            {
                continue;
            }

            VisitDepthFirst(start, adjacency, visited, finishOrder);
        }

        return finishOrder;
    }

    private static void VisitDepthFirst(
        int start,
        HashSet<int>[] adjacency,
        bool[] visited,
        List<int> finishOrder)
    {
        var stack = new Stack<(int Node, int[] Neighbors, int Next)>();
        visited[start] = true;
        stack.Push((start, adjacency[start].ToArray(), 0));
        while (stack.Count > 0)
        {
            (var node, int[] neighbors, var next) = stack.Pop();
            if (next >= neighbors.Length)
            {
                finishOrder.Add(node);
                continue;
            }

            stack.Push((node, neighbors, next + 1));
            var neighbor = neighbors[next];
            if (visited[neighbor])
            {
                continue;
            }

            visited[neighbor] = true;
            stack.Push((neighbor, adjacency[neighbor].ToArray(), 0));
        }
    }

    private static (int[] Component, List<List<int>> Members) Components(
        int count,
        List<int> finishOrder,
        HashSet<int>[] reverse)
    {
        var component = new int[count];
        Array.Fill(component, -1);
        var members = new List<List<int>>();
        for (var cursor = finishOrder.Count - 1; cursor >= 0; cursor--)
        {
            var start = finishOrder[cursor];
            if (component[start] != -1)
            {
                continue;
            }

            members.Add(CollectComponent(start, members.Count, reverse, component));
        }

        return (component, members);
    }

    private static List<int> CollectComponent(
        int start,
        int componentId,
        HashSet<int>[] reverse,
        int[] component)
    {
        var group = new List<int>();
        var stack = new Stack<int>();
        stack.Push(start);
        component[start] = componentId;
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            group.Add(node);
            foreach (var neighbor in reverse[node])
            {
                if (component[neighbor] != -1)
                {
                    continue;
                }

                component[neighbor] = componentId;
                stack.Push(neighbor);
            }
        }

        return group;
    }

    private static ComponentKeys ComputeComponentKeys(
        IReadOnlyList<BoardCardSnapshot> cards,
        List<List<int>> members,
        bool[] selfLoops)
    {
        var priority = new double[members.Count];
        var minId = new string[members.Count];
        var hasCycle = false;
        for (var componentId = 0; componentId < members.Count; componentId++)
        {
            List<int> group = members[componentId];
            if (group.Count > 1 || group.Exists(member => selfLoops[member]))
            {
                hasCycle = true;
            }

            priority[componentId] = double.NegativeInfinity;
            minId[componentId] = cards[group[0]].Id;
            foreach (var member in group)
            {
                BoardCardSnapshot card = cards[member];
                priority[componentId] = Math.Max(priority[componentId], card.Priority);
                if (string.CompareOrdinal(card.Id, minId[componentId]) < 0)
                {
                    minId[componentId] = card.Id;
                }
            }
        }

        return new ComponentKeys(priority, minId, hasCycle);
    }

    private static (HashSet<int>[] Adjacency, int[] Indegree) Condensation(
        int count,
        int componentCount,
        int[] component,
        HashSet<int>[] adjacency)
    {
        HashSet<int>[] componentAdjacency = CreateSets(componentCount);
        var indegree = new int[componentCount];
        for (var node = 0; node < count; node++)
        {
            var from = component[node];
            foreach (var neighbor in adjacency[node])
            {
                var to = component[neighbor];
                if (from == to || !componentAdjacency[from].Add(to))
                {
                    continue;
                }

                indegree[to]++;
            }
        }

        return (componentAdjacency, indegree);
    }

    private static int CompareComponents(int left, int right, double[] priority, string[] minId)
    {
        var byPriority = priority[right].CompareTo(priority[left]);
        if (byPriority != 0)
        {
            return byPriority;
        }

        var byId = StringComparer.Ordinal.Compare(minId[left], minId[right]);
        return byId != 0 ? byId : left.CompareTo(right);
    }

    private static void AddComponentIds(
        List<string> ids,
        List<int> members,
        IReadOnlyList<BoardCardSnapshot> cards)
    {
        foreach (var member in members
                     .Select(index => (Index: index, Card: cards[index]))
                     .OrderByDescending(entry => entry.Card.Priority)
                     .ThenBy(entry => entry.Card.Id, StringComparer.Ordinal)
                     .ThenBy(entry => entry.Index))
        {
            ids.Add(member.Card.Id);
        }
    }

    private static void ReleaseNeighbors(SortedSet<int> ready, HashSet<int> neighbors, int[] indegree)
    {
        foreach (var neighbor in neighbors)
        {
            indegree[neighbor]--;
            if (indegree[neighbor] == 0)
            {
                ready.Add(neighbor);
            }
        }
    }

    private sealed record TopologyGraph(HashSet<int>[] Adjacency, HashSet<int>[] Reverse, bool[] SelfLoops);

    private sealed record ComponentKeys(double[] Priority, string[] MinId, bool HasCycle);

    private static Dictionary<string, BoardSort> SortedColumns(
        BoardSort sort,
        IReadOnlyDictionary<string, BoardSort> existing)
    {
        var columns = new Dictionary<string, BoardSort>(StringComparer.Ordinal);
        foreach (var column in ColumnOrder)
        {
            columns[column] = sort;
        }

        foreach (KeyValuePair<string, BoardSort> pair in existing)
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
        SortValue leftValue = Value(left, sort.Key);
        SortValue rightValue = Value(right, sort.Key);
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
        value?.ToLowerInvariant().Contains(normalized, StringComparison.Ordinal) is true;
}
