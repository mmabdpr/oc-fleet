using OcFleet.Core;

namespace OcFleet.Tests.Contracts;

// Fakes and crash-test doubles shared by the contract suites. Each double is
// purpose-built for one role: a faithful lightweight implementation, a spy, or
// a supplier that raises the failure response the real adapter raises. Do not
// add a working fake and override one method to throw.

/// <summary>
/// Observable states an <see cref="IBoardProbe"/> must distinguish. Only
/// <see cref="MemoryBoardState.Initialized"/> is a board clients can open.
/// </summary>
public enum MemoryBoardState
{
    Missing,
    Empty,
    Corrupt,
    Initialized,
}

/// <summary>
/// In-memory probe fake: each root records the state the test arranged, so the
/// missing, empty, and corrupt arrangements are explicit rather than no-ops.
/// It passes the same probe contract as the SQLite adapter.
/// </summary>
public sealed class MemoryBoardProbe : IBoardProbe
{
    private readonly Dictionary<string, MemoryBoardState> _states = [with(StringComparer.Ordinal)];

    public List<string> Roots { get; } = [];

    public void MarkMissing(string root) => _states[root] = MemoryBoardState.Missing;

    public void MarkEmpty(string root) => _states[root] = MemoryBoardState.Empty;

    public void MarkCorrupt(string root) => _states[root] = MemoryBoardState.Corrupt;

    public void MarkInitialized(string root) => _states[root] = MemoryBoardState.Initialized;

    /// <summary>
    /// The state recorded for <paramref name="root"/>, or <see langword="null"/>
    /// when no arrangement recorded one. Clients only see <see cref="HasBoard(string)"/>,
    /// so the shared probe contract asserts this state to prove each arrangement
    /// is explicit rather than a no-op.
    /// </summary>
    public MemoryBoardState? State(string root) =>
        _states.TryGetValue(root, out MemoryBoardState state) ? state : null;

    public bool HasBoard(string root)
    {
        Roots.Add(root);
        return _states.TryGetValue(root, out MemoryBoardState state) && state == MemoryBoardState.Initialized;
    }
}

/// <summary>
/// Spy source used as a contract subject: it delegates to a real source and
/// records each open, so the shared suite proves delegation preserves the
/// source contract. No collaboration test consumes it yet.
/// </summary>
public sealed class RecordingBoardSource(IBoardSource inner) : IBoardSource
{
    public List<string> Opened { get; } = [];

    public FleetBoard Open(string root)
    {
        Opened.Add(root);
        return inner.Open(root);
    }
}

/// <summary>
/// Spy store factory used as a contract subject: it delegates to the real
/// factory and records each root, so the shared suite proves delegation
/// preserves the factory contract. No collaboration test consumes it yet.
/// </summary>
public sealed class RecordingBoardStoreFactory : IBoardStoreFactory
{
    private readonly SqliteBoardStoreFactory _inner = new();

    public List<string> Created { get; } = [];

    public IBoardStore Create(string root)
    {
        Created.Add(root);
        return _inner.Create(root);
    }
}

/// <summary>
/// Crash-test double: creating a store for a root whose storage is unavailable
/// raises <see cref="IOException"/>, the failure class the real factory raises
/// when a parent path blocks the board directory.
/// </summary>
public sealed class CrashBoardStoreFactory : IBoardStoreFactory
{
    public IBoardStore Create(string root) => throw new IOException($"board storage unavailable for {root}");
}

/// <summary>
/// Crash-test double: opening a board that was never initialized raises the
/// same <see cref="FleetException"/> code the real source raises.
/// </summary>
public sealed class CrashBoardSource : IBoardSource
{
    public FleetBoard Open(string root) =>
        throw new FleetException(
            $"no fleet board at {FleetRoot.BoardPath(root)}; run `fleetctl init`",
            "not_initialized");
}
