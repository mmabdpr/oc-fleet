using OcFleet.Core;

namespace BoardPrototype.Core;

/// <summary>
/// Guards the read ports against a board file that disappeared after startup.
/// The core read connection uses SQLite ReadWriteCreate mode, so opening the
/// store after an external delete could recreate an empty database file. This
/// guard fails before the core query path opens a connection, preserving the
/// previous view and keeping the filesystem unchanged.
/// </summary>
public static class BoardReadGuard
{
    public static void EnsureBoardExists(string root)
    {
        var path = FleetRoot.BoardPath(root);
        if (!File.Exists(path))
        {
            throw new FleetException(
                $"no fleet board at {path}; run `fleetctl init`",
                "not_initialized");
        }
    }
}

/// <summary>
/// Read-only snapshot port decorator that requires the board file to still
/// exist before delegating to the core query adapter.
/// </summary>
public sealed class BoardFileSnapshotReadGuard(IBoardSnapshotReadPort inner, string root)
    : IBoardSnapshotReadPort
{
    public BoardSnapshot Read()
    {
        BoardReadGuard.EnsureBoardExists(root);
        return inner.Read();
    }
}

/// <summary>
/// Read-only detail port decorator that requires the board file to still
/// exist before delegating to the core query adapter.
/// </summary>
public sealed class BoardFileDetailReadGuard(IBoardTaskDetailReadPort inner, string root)
    : IBoardTaskDetailReadPort
{
    public BoardTaskDetailSnapshot Read(string taskId)
    {
        BoardReadGuard.EnsureBoardExists(root);
        return inner.Read(taskId);
    }
}
