using System.Text.Json;

namespace OcFleet.Core;

/// <summary>What the host reports about a worker session.</summary>
public enum SessionLivenessState
{
    /// <summary>The session is busy, or the host gave no sign it stopped.</summary>
    Alive,

    /// <summary>The host no longer knows the session.</summary>
    Missing,

    /// <summary>The session exists but is not busy and has been idle since a known time.</summary>
    Idle,

    /// <summary>The host could not tell; the lookup failed or was not attempted.</summary>
    Unknown,
}

/// <summary>One liveness reading for a worker session.</summary>
public sealed record SessionLiveness(SessionLivenessState State, DateTimeOffset? IdleSince = null)
{
    public static SessionLiveness Alive { get; } = new(SessionLivenessState.Alive);

    public static SessionLiveness Missing { get; } = new(SessionLivenessState.Missing);

    public static SessionLiveness Unknown { get; } = new(SessionLivenessState.Unknown);

    public static SessionLiveness IdleFor(DateTimeOffset since) => new(SessionLivenessState.Idle, since);

    /// <summary>The lower-case word reported to operators and the loop agent.</summary>
    public string Word => State switch
    {
        SessionLivenessState.Alive => "alive",
        SessionLivenessState.Missing => "missing",
        SessionLivenessState.Idle => "idle",
        _ => "unknown",
    };

    /// <summary>
    /// Whether the owner is dead: its session is gone, or it has been idle
    /// longer than <paramref name="grace"/>. Alive and unknown readings never
    /// qualify, so a transient lookup failure cannot preempt a live worker.
    /// </summary>
    public bool IsDead(DateTimeOffset now, TimeSpan grace) => State switch
    {
        SessionLivenessState.Missing => true,
        SessionLivenessState.Idle => IdleSince is { } since && now - since > grace,
        _ => false,
    };
}

/// <summary>Read port that answers how alive the owner session of a task is.</summary>
public interface ISessionLiveness
{
    SessionLiveness Read(string taskId);
}

/// <summary>
/// Liveness readings supplied by the host adapter, keyed by task id. A task
/// with no reading is <see cref="SessionLiveness.Unknown"/>.
/// </summary>
public sealed class SessionLivenessMap(IReadOnlyDictionary<string, SessionLiveness> readings) : ISessionLiveness
{
    public static SessionLivenessMap Empty { get; } = new(new Dictionary<string, SessionLiveness>());

    public SessionLiveness Read(string taskId) =>
        readings.TryGetValue(taskId, out var reading) ? reading : SessionLiveness.Unknown;

    /// <summary>
    /// Parse <c>{ "&lt;task id&gt;": { "state": "alive|missing|idle|unknown",
    /// "idle_since": "&lt;UTC timestamp&gt;" } }</c>. Anything malformed becomes
    /// unknown, which never preempts a worker.
    /// </summary>
    public static SessionLivenessMap Parse(JsonElement element)
    {
        var readings = new Dictionary<string, SessionLiveness>(StringComparer.Ordinal);
        if (element.ValueKind != JsonValueKind.Object)
        {
            return new SessionLivenessMap(readings);
        }

        foreach (var property in element.EnumerateObject())
        {
            readings[property.Name] = ParseReading(property.Value);
        }

        return new SessionLivenessMap(readings);
    }

    private static SessionLiveness ParseReading(JsonElement value)
    {
        var state = value.ValueKind == JsonValueKind.Object
                    && value.TryGetProperty("state", out var raw)
                    && raw.ValueKind == JsonValueKind.String
            ? raw.GetString()
            : null;
        return state switch
        {
            "alive" => SessionLiveness.Alive,
            "missing" => SessionLiveness.Missing,
            "idle" => ParseIdle(value),
            _ => SessionLiveness.Unknown,
        };
    }

    private static SessionLiveness ParseIdle(JsonElement value)
    {
        var since = value.TryGetProperty("idle_since", out var raw) && raw.ValueKind == JsonValueKind.String
            ? FleetTime.Parse(raw.GetString())
            : null;
        return since is { } parsed ? SessionLiveness.IdleFor(parsed) : SessionLiveness.Unknown;
    }
}

/// <summary>Read model projection that stamps owner liveness onto in-flight tasks.</summary>
public static class OwnerLivenessReport
{
    /// <summary>
    /// Return <paramref name="status"/> with each in-flight task carrying the
    /// liveness reading for its owner session. This is a pure projection and
    /// never changes board state.
    /// </summary>
    public static BoardStatus Annotate(BoardStatus status, ISessionLiveness liveness) =>
        status with
        {
            InFlight = status.InFlight
                .Select(task => Annotate(task, liveness.Read(task.Id)))
                .ToArray(),
        };

    private static InFlightTask Annotate(InFlightTask task, SessionLiveness reading) =>
        task with
        {
            OwnerLiveness = reading.Word,
            OwnerIdleSince = reading.IdleSince is { } since ? FleetTime.Format(since) : null,
        };
}
