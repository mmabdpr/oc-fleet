using System.Text.Json;

namespace OcFleet.Core.Engine;

/// <summary>
/// The durable loop lifecycle record: which loop session currently holds the
/// loop placement and which session, if any, is the replacement candidate.
/// Both fields and the generation are always stored and read together.
/// </summary>
/// <param name="Placement">The session that currently holds the loop placement, or null when none.</param>
/// <param name="Candidate">The session proposed to replace it, or null when no replacement is pending.</param>
/// <param name="Generation">
/// Counts stored transitions so a writer holding an old view cannot overwrite
/// a newer record even when the placement has returned to the same session.
/// A legacy record without it reads as generation zero.
/// </param>
public sealed record LoopLifecycleCheckpoint(string? Placement = null, string? Candidate = null, long Generation = 0);

/// <summary>Query port for the loop lifecycle checkpoint.</summary>
public interface ILoopLifecycleReader
{
    /// <summary>Reads the stored checkpoint without writing; an empty checkpoint when none exists.</summary>
    LoopLifecycleCheckpoint Read();
}

/// <summary>Command port for the loop lifecycle checkpoint.</summary>
public interface ILoopLifecycleWriter
{
    /// <summary>Stores every field of <paramref name="checkpoint"/> in one write.</summary>
    void Save(LoopLifecycleCheckpoint checkpoint);
}

/// <summary>Owned persistence port: the read and write ports on one adapter.</summary>
public interface ILoopLifecycleStore : ILoopLifecycleReader, ILoopLifecycleWriter;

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
/// compare-and-swap on the generation and persists both fields in a single
/// checkpoint before the in-memory value changes; a stale expectation changes
/// and writes nothing. It performs no host effects.
/// </summary>
public sealed class LoopLifecycle
{
    private readonly ILoopLifecycleWriter _writer;
    private readonly object _gate = new();
    private LoopLifecycleCheckpoint _current;

    /// <summary>Restores the lifecycle from <paramref name="reader"/>; later changes go through <paramref name="writer"/>.</summary>
    public LoopLifecycle(ILoopLifecycleReader reader, ILoopLifecycleWriter writer)
    {
        _writer = writer;
        _current = Normalize(reader.Read());
    }

    /// <summary>The number of stored transitions; pass it as the expectation of the next one.</summary>
    public long Generation => Snapshot().Generation;

    /// <summary>The session that currently holds the loop placement, or null.</summary>
    public string? Placement => Snapshot().Placement;

    /// <summary>The pending replacement candidate, or null.</summary>
    public string? Candidate => Snapshot().Candidate;

    /// <summary>
    /// Replaces the placement and candidate together when the live generation
    /// still equals <paramref name="expectedGeneration"/>.
    /// </summary>
    /// <returns>True when the transition was stored; false when the expectation was stale.</returns>
    public bool Transition(long expectedGeneration, string? placement, string? candidate)
    {
        lock (_gate)
        {
            if (_current.Generation != expectedGeneration)
            {
                return false;
            }

            var next = new LoopLifecycleCheckpoint(Clean(placement), Clean(candidate), _current.Generation + 1);
            _writer.Save(next);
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
        new(Clean(stored.Placement), Clean(stored.Candidate), stored.Generation);

    private static string? Clean(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
