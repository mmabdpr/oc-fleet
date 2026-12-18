using OcFleet.Core;

namespace BoardPrototype.Core;

/// <summary>
/// Application composition root for the read-only prototype. It wires the
/// existing core query path over the real SQLite board and exposes only the
/// owned snapshot read port to the loader and UI host.
/// </summary>
public sealed class BoardReadComposition
{
    private BoardReadComposition(BoardScreenLoader loader)
    {
        Loader = loader;
    }

    public BoardScreenLoader Loader { get; }

    public static BoardReadComposition Create(string root)
    {
        ArgumentNullException.ThrowIfNull(root);

        var git = new SystemGitProbe();
        var processes = new SystemProcessRunner();
        var files = new SystemFleetFileSystem();
        var clock = new SystemClock();
        var boards = new SqliteBoardSource(
            git,
            processes,
            new SystemDeliveryProcess(processes, git),
            files,
            clock);
        var board = boards.Open(root);
        var queries = new BoardQueryHandler(new FleetBoardReadAdapter(board));
        var snapshots = new BoardQuerySnapshotReadAdapter(queries);
        return new BoardReadComposition(new BoardScreenLoader(snapshots));
    }
}
