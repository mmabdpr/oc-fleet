using System.Text.Json;
using System.Text.Json.Serialization;

namespace OcFleet.Core.Engine;

/// <summary>
/// A journaled request to retire a stale loop session after a quota stop signal.
/// </summary>
/// <param name="Id">The correlation identifier; replays and the acknowledgement carry the same value.</param>
/// <param name="Session">The stale session the intent targets; a replay never touches any other session.</param>
public sealed record QuotaStopIntent(string Id, string Session);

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
/// <param name="PendingCreate">
/// The identifier reserved for a host session create that has started but not
/// resolved, or null. A legacy record without it reads as null. While set, no
/// second create may be reserved.
/// </param>
/// <param name="Fenced">
/// Loop sessions retired by a restart or recovery, most recent last. A fenced
/// session may never claim tasks or report ticks again. A legacy record
/// without it reads as empty.
/// </param>
/// <param name="PendingQuotaStop">
/// The quota stop intent journaled but not yet acknowledged, or null. A legacy
/// record without it reads as no intent.
/// </param>
public sealed record LoopLifecycleCheckpoint(
    string? Placement = null,
    string? Candidate = null,
    long Generation = 0,
    string? PendingCreate = null,
    IReadOnlyList<string>? Fenced = null,
    QuotaStopIntent? PendingQuotaStop = null)
{
    /// <summary>
    /// The fixed repair instruction when the stored record could not be read,
    /// or null when it was usable. Never serialized.
    /// </summary>
    [JsonIgnore]
    public string? Diagnostic { get; init; }
}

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
/// File-backed lifecycle store. A missing or legacy file reads back with the
/// absent fields set to null, so a legacy record never selects a replacement.
/// A corrupt record reads as empty with a fixed repair diagnostic and is left
/// unchanged on disk.
/// </summary>
public sealed class FileLoopLifecycleStore(string root, IFleetFileSystem files) : ILoopLifecycleStore
{
    private const string CorruptDiagnostic =
        "loop/lifecycle.json is corrupt; repair it and restart the engine";

    private readonly string _path = Path.Combine(FleetRoot.LoopDir(root), "lifecycle.json");

    /// <inheritdoc />
    public LoopLifecycleCheckpoint Read()
    {
        if (OptionalReads.ReadAllText(files, _path) is not { } text)
        {
            return new LoopLifecycleCheckpoint();
        }

        try
        {
            return JsonSerializer.Deserialize<LoopLifecycleCheckpoint>(text, FleetJson.Options)
                ?? new LoopLifecycleCheckpoint { Diagnostic = CorruptDiagnostic };
        }
        catch (JsonException)
        {
            return new LoopLifecycleCheckpoint { Diagnostic = CorruptDiagnostic };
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

/// <summary>Volatile store for an engine built without a file-backed lifecycle (for example in tests).</summary>
public sealed class MemoryLoopLifecycleStore : ILoopLifecycleStore
{
    private LoopLifecycleCheckpoint _stored = new();

    /// <inheritdoc />
    public LoopLifecycleCheckpoint Read() => _stored;

    /// <inheritdoc />
    public void Save(LoopLifecycleCheckpoint checkpoint) => _stored = checkpoint;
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
    private readonly string? _diagnostic;
    private LoopLifecycleCheckpoint _current;

    /// <summary>Restores the lifecycle from <paramref name="reader"/>; later changes go through <paramref name="writer"/>.</summary>
    public LoopLifecycle(ILoopLifecycleReader reader, ILoopLifecycleWriter writer)
    {
        _writer = writer;
        LoopLifecycleCheckpoint stored = reader.Read();
        _diagnostic = stored.Diagnostic;
        _current = Normalize(stored);
    }

    /// <summary>
    /// The fixed repair instruction when the stored record was corrupt, or null
    /// when it was readable. A corrupt lifecycle refuses every change.
    /// </summary>
    public string? Diagnostic => _diagnostic;

    /// <summary>The number of stored transitions; pass it as the expectation of the next one.</summary>
    public long Generation => Snapshot().Generation;

    /// <summary>The session that currently holds the loop placement, or null.</summary>
    public string? Placement => Snapshot().Placement;

    /// <summary>The pending replacement candidate, or null.</summary>
    public string? Candidate => Snapshot().Candidate;

    /// <summary>The reserved identifier of an unresolved session create, or null.</summary>
    public string? PendingCreate => Snapshot().PendingCreate;

    /// <summary>
    /// Replaces the placement and candidate together when the live generation
    /// still equals <paramref name="expectedGeneration"/>. An unresolved create
    /// reservation is kept.
    /// </summary>
    /// <returns>True when the transition was stored; false when the expectation was stale.</returns>
    public bool Transition(long expectedGeneration, string? placement, string? candidate) =>
        Apply(expectedGeneration, current => current with { Placement = Clean(placement), Candidate = Clean(candidate) }) is not null;

    /// <summary>
    /// Persists the reservation of <paramref name="id"/> before the host create
    /// is attempted. Refused, writing nothing, when the expectation is stale,
    /// the identifier is blank, or another create is still unresolved.
    /// </summary>
    /// <returns>The generation after the reservation, to pass to resolve or release; null when refused.</returns>
    public long? Reserve(long expectedGeneration, string id)
    {
        var reserved = Clean(id);
        return reserved is null
            ? null
            : Apply(expectedGeneration, current => current.PendingCreate is null ? current with { PendingCreate = reserved } : null);
    }

    /// <summary>
    /// Completes the reservation <paramref name="id"/>: records
    /// <paramref name="candidate"/> and clears the reservation. A delayed
    /// success whose generation has since advanced is stale and changes nothing,
    /// so it can neither replace the stored candidate nor drop the reservation.
    /// </summary>
    /// <returns>True when stored; false when stale, blank, or the reservation does not match.</returns>
    public bool Resolve(long expectedGeneration, string id, string candidate)
    {
        var created = Clean(candidate);
        return created is not null && Apply(expectedGeneration, current =>
            Matches(current, id) ? current with { Candidate = created, PendingCreate = null } : null) is not null;
    }

    /// <summary>
    /// Clears the reservation <paramref name="id"/> only on an explicit release;
    /// a missing session on a probe is not a release.
    /// </summary>
    /// <returns>True when stored; false when stale or the reservation does not match.</returns>
    public bool Release(long expectedGeneration, string id) =>
        Apply(expectedGeneration, current => Matches(current, id) ? current with { PendingCreate = null } : null) is not null;

    /// <summary>
    /// Drops the replacement candidate only when the live generation still equals
    /// <paramref name="expectedGeneration"/>. The placement and any unresolved
    /// create reservation are kept. Nothing is written when the expectation is
    /// stale or no candidate is stored, so a retry after a reload is idempotent.
    /// </summary>
    /// <returns>True when the candidate was cleared and stored; false when stale or already empty.</returns>
    public bool ClearCandidate(long expectedGeneration) =>
        Apply(expectedGeneration, current => current.Candidate is null ? null : current with { Candidate = null }) is not null;

    /// <summary>The number of retired sessions remembered; older entries are dropped first.</summary>
    public const int FencedCapacity = 64;

    /// <summary>Whether <paramref name="session"/> was retired and must be refused.</summary>
    public bool IsFenced(string? session) =>
        Clean(session) is { } id && (Snapshot().Fenced?.Contains(id) ?? false);

    /// <summary>The retired sessions, oldest first.</summary>
    public IReadOnlyList<string> Fenced => Snapshot().Fenced ?? [];

    /// <summary>
    /// Retires <paramref name="session"/> at the live generation in one atomic
    /// write: it joins the fenced list and is dropped as the placement or
    /// candidate when it held either. Idempotent: an already fenced or blank
    /// session writes nothing.
    /// </summary>
    /// <returns>True when newly fenced; false when blank or already fenced.</returns>
    public bool Fence(string session) =>
        Clean(session) is { } id && ApplyLive(current =>
            current.Fenced?.Contains(id) == true
                ? null
                : FenceLive(current, id));

    private static LoopLifecycleCheckpoint FenceLive(LoopLifecycleCheckpoint current, string id) =>
        current with
        {
            Placement = ClearPlacement(current.Placement, id),
            Candidate = ClearPlacement(current.Candidate, id),
            Fenced = [.. (current.Fenced ?? []).Append(id).TakeLast(FencedCapacity)],
        };

    private static string? ClearPlacement(string? value, string id) =>
        value == id ? null : value;

    /// <summary>
    /// Records <paramref name="session"/> as the loop placement at the live
    /// generation. A fenced or blank session is refused and nothing is written.
    /// </summary>
    /// <returns>True when stored; false when refused.</returns>
    public bool Place(string session) =>
        Clean(session) is { } id && ApplyLive(current =>
            current.Fenced?.Contains(id) == true ? null : current with { Placement = id });

    private bool ApplyLive(Func<LoopLifecycleCheckpoint, LoopLifecycleCheckpoint?> change)
    {
        lock (_gate)
        {
            return Apply(_current.Generation, change) is not null;
        }
    }

    /// <summary>The unacknowledged quota stop intent, or null.</summary>
    public QuotaStopIntent? PendingQuotaStop => Snapshot().PendingQuotaStop;

    /// <summary>
    /// Persists the intent to retire <paramref name="session"/> before any host
    /// effect. Refused, writing nothing, when the expectation is stale, the
    /// identifier or session is blank, or an intent is already pending.
    /// </summary>
    /// <returns>The generation after the write, to pass to the acknowledgement; null when refused.</returns>
    public long? RecordQuotaStop(long expectedGeneration, string id, string session)
    {
        QuotaStopIntent? intent = CleanIntent(id, session);
        return intent is null
            ? null
            : Apply(expectedGeneration, current => current.PendingQuotaStop is null ? current with { PendingQuotaStop = intent } : null);
    }

    /// <summary>
    /// Clears the intent <paramref name="id"/> once it has been delivered or
    /// found moot. Nothing is written when the expectation is stale or no
    /// pending intent carries that identifier, so a repeated acknowledgement is idempotent.
    /// </summary>
    /// <returns>True when the intent was cleared and stored; false when stale or not pending.</returns>
    public bool AckQuotaStop(long expectedGeneration, string id) =>
        Apply(expectedGeneration, current =>
            current.PendingQuotaStop is { } pending && pending.Id == Clean(id) ? current with { PendingQuotaStop = null } : null) is not null;

    private static QuotaStopIntent? CleanIntent(string? id, string? session) =>
        Clean(id) is { } cleanId && Clean(session) is { } cleanSession ? new QuotaStopIntent(cleanId, cleanSession) : null;

    private static bool Matches(LoopLifecycleCheckpoint current, string id) =>
        current.PendingCreate is not null && current.PendingCreate == Clean(id);

    private long? Apply(long expectedGeneration, Func<LoopLifecycleCheckpoint, LoopLifecycleCheckpoint?> change)
    {
        lock (_gate)
        {
            if (_diagnostic is not null)
            {
                throw new FleetException(_diagnostic, "loop_lifecycle_corrupt");
            }

            if (_current.Generation != expectedGeneration)
            {
                return null;
            }

            if (change(_current) is not { } changed)
            {
                return null;
            }

            LoopLifecycleCheckpoint next = changed with { Generation = _current.Generation + 1 };
            _writer.Save(next);
            _current = next;
            return next.Generation;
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
        new(
            Clean(stored.Placement),
            Clean(stored.Candidate),
            stored.Generation,
            Clean(stored.PendingCreate),
            CleanFenced(stored.Fenced),
            CleanIntent(stored.PendingQuotaStop?.Id, stored.PendingQuotaStop?.Session));

    private static string[]? CleanFenced(IReadOnlyList<string>? stored) =>
        (stored ?? []).Select(Clean).OfType<string>().Distinct().TakeLast(FencedCapacity).ToArray() is { Length: > 0 } kept ? kept : null;

    private static string? Clean(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
