using BoardPrototype.Core;
using OcFleet.Core;

namespace BoardPrototype.Desktop;

/// <summary>
/// Application composition root. It wires the existing core read path over the
/// real SQLite board and exposes only the owned snapshot read port to the UI.
/// </summary>
internal sealed class BoardComposition
{
    private BoardComposition(BoardScreenLoader loader)
    {
        Loader = loader;
    }

    public BoardScreenLoader Loader { get; }

    public static BoardComposition Create(string root)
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
        return new BoardComposition(new BoardScreenLoader(snapshots));
    }
}
