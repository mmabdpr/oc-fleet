using System.Text.Json;

namespace OcFleet.Core.Engine;

/// <summary>
/// The durable loop lifecycle record: which loop session currently holds the
/// loop placement and which session, if any, is the replacement candidate.
/// Both fields are always stored and read together.
/// </summary>
/// <param name="Placement">The session that currently holds the loop placement, or null when none.</param>
/// <param name="Candidate">The session proposed to replace it, or null when no replacement is pending.</param>
public sealed record LoopLifecycleCheckpoint(string? Placement = null, string? Candidate = null);

/// <summary>Owned persistence port for the loop lifecycle checkpoint.</summary>
public interface ILoopLifecycleStore
{
    /// <summary>Reads the stored checkpoint without writing; an empty checkpoint when none exists.</summary>
    LoopLifecycleCheckpoint Read();

    /// <summary>Stores both fields of <paramref name="checkpoint"/> in one write.</summary>
    void Save(LoopLifecycleCheckpoint checkpoint);
}

/// <summary>
/// File-backed lifecycle store. A missing, unreadable-as-JSON, or legacy file
/// that lacks the candidate reads back with the absent fields set to null, so
/// a legacy record never selects a replacement.
/// </summary>
public sealed class FileLoopLifecycleStore(string root, IFleetFileSystem files) : ILoopLifecycleStore
{
    private readonly string _path = Path.Combine(FleetRoot.LoopDir(root), "lifecycle.json");

    /// <inheritdoc />
    public LoopLifecycleCheckpoint Read()
    {
        if (!files.FileExists(_path))
        {
            return new LoopLifecycleCheckpoint();
        }

        try
        {
            return JsonSerializer.Deserialize<LoopLifecycleCheckpoint>(files.ReadAllText(_path), FleetJson.Options)
                ?? new LoopLifecycleCheckpoint();
        }
        catch (JsonException)
        {
            return new LoopLifecycleCheckpoint();
        }
    }

    /// <inheritdoc />
    public void Save(LoopLifecycleCheckpoint checkpoint)
    {
        files.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temporary = $"{_path}.{files.ProcessId}.tmp";
        files.WriteAllText(temporary, JsonSerializer.Serialize(checkpoint, FleetJson.Options));
        files.Move(temporary, _path);
    }
}

/// <summary>
/// Holds the loop placement and replacement candidate. Construction restores
/// both from the store without writing or recomputing. Every change is a
/// compare-and-swap on the placement and persists both fields in a single
/// checkpoint before the in-memory value changes; a stale expectation changes
/// and writes nothing. It performs no host effects.
/// </summary>
public sealed class LoopLifecycle
{
    private readonly ILoopLifecycleStore _store;
    private readonly object _gate = new();
    private LoopLifecycleCheckpoint _current;

    /// <summary>Restores the lifecycle from <paramref name="store"/>.</summary>
    public LoopLifecycle(ILoopLifecycleStore store)
    {
        _store = store;
        _current = Normalize(store.Read());
    }

    /// <summary>The session that currently holds the loop placement, or null.</summary>
    public string? Placement => Snapshot().Placement;

    /// <summary>The pending replacement candidate, or null.</summary>
    public string? Candidate => Snapshot().Candidate;

    /// <summary>
    /// Replaces the placement and candidate together when the live placement
    /// still equals <paramref name="expectedPlacement"/>.
    /// </summary>
    /// <returns>True when the transition was stored; false when the expectation was stale.</returns>
    public bool Transition(string? expectedPlacement, string? placement, string? candidate)
    {
        var expected = Clean(expectedPlacement);
        lock (_gate)
        {
            if (!string.Equals(_current.Placement, expected, StringComparison.Ordinal))
            {
                return false;
            }

            var next = new LoopLifecycleCheckpoint(Clean(placement), Clean(candidate));
            _store.Save(next);
            _current = next;
            return true;
        }
    }

    private LoopLifecycleCheckpoint Snapshot()
    {
        lock (_gate)
        {
            return _current;
        }
    }

    private static LoopLifecycleCheckpoint Normalize(LoopLifecycleCheckpoint stored) =>
        new(Clean(stored.Placement), Clean(stored.Candidate));

    private static string? Clean(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
