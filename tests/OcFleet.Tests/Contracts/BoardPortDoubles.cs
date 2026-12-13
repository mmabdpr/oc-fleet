using OcFleet.Core;

namespace OcFleet.Tests.Contracts;

// Fakes and crash-test doubles shared by the contract suites. Each double is
// purpose-built for one role: a faithful lightweight implementation, a spy, or
// a supplier that raises the failure response the real adapter raises. Do not
// add a working fake and override one method to throw.

/// <summary>
/// In-memory probe fake: the set of initialized roots is explicit. It passes
/// the same probe contract as the SQLite adapter.
/// </summary>
public sealed class MemoryBoardProbe : IBoardProbe
{
    private readonly HashSet<string> _initialized = new(StringComparer.Ordinal);

    public List<string> Roots { get; } = [];

    public void MarkInitialized(string root) => _initialized.Add(root);

    public bool HasBoard(string root)
    {
        Roots.Add(root);
        return _initialized.Contains(root);
    }
}

/// <summary>
/// Spy source that delegates to a real source and records each open. It passes
/// the same source contract as the adapter it wraps.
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
/// Spy store factory that delegates to the real factory and records each root.
/// It passes the same factory contract as the adapter it wraps.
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
