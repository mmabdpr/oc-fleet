namespace OcFleet.Core;

/// <summary>A directed dependency edge: <see cref="TaskId"/> depends on <see cref="DependsOn"/>.</summary>
public sealed record DependencyEdge(string TaskId, string DependsOn);

/// <summary>
/// Pure dependency graph validation shared by every task write path, archive
/// validation, and the doctor diagnostic. Cycle discovery is iterative and
/// ordinal-deterministic so the reported path does not depend on insertion or
/// dictionary enumeration order.
/// </summary>
public static class DependencyGraph
{
    /// <summary>
    /// Returns the first cycle found as an ordered path that repeats its start
    /// node (for example <c>A -> B -> A</c>), or <c>null</c> for an acyclic graph.
    /// </summary>
    public static IReadOnlyList<string>? FindCycle(IEnumerable<DependencyEdge> edges)
    {
        ArgumentNullException.ThrowIfNull(edges);
        Dictionary<string, SortedSet<string>> adjacency = BuildAdjacency(edges, out SortedSet<string> nodes);
        var state = new Dictionary<string, byte>(StringComparer.Ordinal);
        foreach (var node in nodes)
        {
            state[node] = 0;
        }

        var path = new List<string>();
        var stack = new Stack<Frame>();
        foreach (var start in nodes)
        {
            if (state[start] != 0)
            {
                continue;
            }

            state[start] = 1;
            path.Add(start);
            stack.Push(new Frame(start, NeighborsFor(adjacency, start)));
            while (stack.Count > 0)
            {
                Frame frame = stack.Pop();
                if (frame.Index >= frame.Neighbors.Length)
                {
                    state[frame.Node] = 2;
                    path.RemoveAt(path.Count - 1);
                    continue;
                }

                var next = frame.Neighbors[frame.Index];
                stack.Push(frame with { Index = frame.Index + 1 });
                if (state[next] == 1)
                {
                    return [.. path.Skip(path.IndexOf(next)), next];
                }

                if (state[next] == 2)
                {
                    continue;
                }

                state[next] = 1;
                path.Add(next);
                stack.Push(new Frame(next, NeighborsFor(adjacency, next)));
            }
        }

        return null;
    }

    /// <summary>Formats a cycle path with the stable arrow separator.</summary>
    public static string FormatCycle(IReadOnlyList<string> cycle) => string.Join(" -> ", cycle);

    /// <summary>Builds the stable rejection for a cycle.</summary>
    public static FleetException CycleException(IReadOnlyList<string> cycle) =>
        new($"dependency cycle: {FormatCycle(cycle)}", "dependency_cycle");

    /// <summary>Throws the stable rejection when any cycle exists in the edges.</summary>
    public static void EnsureAcyclic(IEnumerable<DependencyEdge> edges)
    {
        IReadOnlyList<string>? cycle = FindCycle(edges);
        if (cycle is not null)
        {
            throw CycleException(cycle);
        }
    }

    /// <summary>Builds the actionable doctor diagnostic for an existing cycle.</summary>
    public static string Diagnostic(IReadOnlyList<string> cycle) =>
        $"dependency cycle: {FormatCycle(cycle)}; stop the fleet, copy the board database as a backup, and remove one dependency row from the deps table";

    private static Dictionary<string, SortedSet<string>> BuildAdjacency(
        IEnumerable<DependencyEdge> edges,
        out SortedSet<string> nodes)
    {
        var adjacency = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        nodes = new SortedSet<string>(StringComparer.Ordinal);
        foreach (DependencyEdge edge in edges)
        {
            if (!adjacency.TryGetValue(edge.TaskId, out SortedSet<string>? targets))
            {
                targets = new SortedSet<string>(StringComparer.Ordinal);
                adjacency.Add(edge.TaskId, targets);
            }

            _ = targets.Add(edge.DependsOn);
            _ = nodes.Add(edge.TaskId);
            _ = nodes.Add(edge.DependsOn);
        }

        return adjacency;
    }

    private static string[] NeighborsFor(Dictionary<string, SortedSet<string>> adjacency, string node) =>
        adjacency.TryGetValue(node, out SortedSet<string>? targets) ? [.. targets] : [];

    private readonly record struct Frame(string Node, string[] Neighbors, int Index = 0);
}
