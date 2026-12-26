namespace OcFleet.Core;

/// <summary>
/// One active task's priority before a rescale, with the deterministic
/// tie-break keys needed to order tasks that share a priority.
/// </summary>
public sealed record PriorityScaleEntry(string Id, int Priority, string CreatedAt);

/// <summary>
/// The clamped target priority and the resulting priority for every existing
/// active task passed to <see cref="PriorityScale.Rescale"/>.
/// </summary>
public sealed record PriorityScaleResult(
    int TargetPriority,
    IReadOnlyDictionary<string, int> Priorities);

/// <summary>
/// Deterministic priority rescaling for the board: higher numeric priority is
/// more urgent, the scale is bounded to 0..100, and a high-priority task takes
/// its target slot while existing active tasks shift only as far as needed to
/// free that slot. Allocation is top-down by priority group: values are never
/// raised, distinct priority levels keep a reserved slot so low-end saturation
/// cannot reverse their order, and overflow ties stay tied in deterministic
/// creation-time and identifier order.
/// </summary>
public static class PriorityScale
{
    public const int Min = 0;
    public const int Max = 100;
    public const int Default = 50;
    public const int HighPriorityThreshold = 80;

    /// <summary>Clamps any input or stored priority into the bounded scale.</summary>
    public static int Clamp(int priority) => Math.Clamp(priority, Min, Max);

    /// <summary>Whether the clamped priority is at or above the high-priority threshold.</summary>
    public static bool IsHighPriority(int priority) =>
        Clamp(priority) >= HighPriorityThreshold;

    /// <summary>
    /// Rescales existing active tasks for a task entering at
    /// <paramref name="targetPriority"/>.
    /// </summary>
    public static PriorityScaleResult Rescale(
        int targetPriority,
        IReadOnlyList<PriorityScaleEntry> existing)
    {
        ArgumentNullException.ThrowIfNull(existing);
        var target = Clamp(targetPriority);
        PriorityScaleEntry[] sorted = existing
            .Select(static entry => entry with { Priority = Clamp(entry.Priority) })
            .OrderByDescending(static entry => entry.Priority)
            .ThenBy(static entry => entry.CreatedAt, StringComparer.Ordinal)
            .ThenBy(static entry => entry.Id, StringComparer.Ordinal)
            .ToArray();
        var priorities = new Dictionary<string, int>(sorted.Length, StringComparer.Ordinal);
        if (!IsHighPriority(target))
        {
            foreach (PriorityScaleEntry? entry in sorted)
            {
                priorities[entry.Id] = entry.Priority;
            }

            return new PriorityScaleResult(target, priorities);
        }

        PriorityScaleEntry[] above = sorted.Where(entry => entry.Priority > target).ToArray();
        PriorityScaleEntry[] below = sorted.Where(entry => entry.Priority <= target).ToArray();
        AllocateAbove(target, above, priorities);
        AllocateBelow(target, below, priorities);
        return new PriorityScaleResult(target, priorities);
    }

    private static void AllocateAbove(
        int target,
        PriorityScaleEntry[] entries,
        Dictionary<string, int> priorities)
    {
        if (entries.Length == 0)
        {
            return;
        }

        List<(int Start, int Count)> groups = GroupBoundaries(entries);
        var floor = target + 1;
        var ceiling = Max;
        for (var index = 0; index < groups.Count; index++)
        {
            (int start, int count) = groups[index];
            var remainingGroups = groups.Count - index - 1;
            var top = Math.Min(entries[start].Priority, ceiling);
            var lowest = Math.Min(top, floor + remainingGroups);
            var separate = Math.Min(count, top - lowest + 1);
            for (var offset = 0; offset < separate; offset++)
            {
                priorities[entries[start + offset].Id] = top - offset;
            }

            for (var offset = separate; offset < count; offset++)
            {
                priorities[entries[start + offset].Id] = lowest;
            }

            ceiling = top - separate;
        }
    }

    private static void AllocateBelow(
        int target,
        PriorityScaleEntry[] entries,
        Dictionary<string, int> priorities)
    {
        if (entries.Length == 0)
        {
            return;
        }

        List<(int Start, int Count)> groups = GroupBoundaries(entries);
        var cap = target - 1;
        for (var index = 0; index < groups.Count; index++)
        {
            (int start, int count) = groups[index];
            var remainingGroups = groups.Count - index - 1;
            var top = Math.Min(entries[start].Priority, cap);
            if (top < Min)
            {
                top = Min;
            }

            var lowest = Math.Min(top, remainingGroups);
            var separate = Math.Min(count, top - lowest + 1);
            for (var offset = 0; offset < separate; offset++)
            {
                priorities[entries[start + offset].Id] = top - offset;
            }

            for (var offset = separate; offset < count; offset++)
            {
                priorities[entries[start + offset].Id] = lowest;
            }

            cap = top - separate;
        }
    }

    private static List<(int Start, int Count)> GroupBoundaries(PriorityScaleEntry[] entries)
    {
        var groups = new List<(int Start, int Count)>();
        var start = 0;
        while (start < entries.Length)
        {
            var end = start + 1;
            while (end < entries.Length && entries[end].Priority == entries[start].Priority)
            {
                end++;
            }

            groups.Add((start, end - start));
            start = end;
        }

        return groups;
    }
}
