using OcFleet.Core;

namespace BoardPrototype.Core;

/// <summary>
/// Application composition root for the read-only board app. It wires the
/// existing core query path over the real SQLite board and exposes only the
/// owned board client to the loader and UI host.
/// </summary>
public sealed class BoardReadComposition
{
    private BoardReadComposition(BoardClient client)
    {
        Client = client;
    }

    public BoardClient Client { get; }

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
        FleetBoard board = boards.Open(root);
        var queries = new BoardQueryHandler(new FleetBoardReadAdapter(board));
        var snapshots = new BoardFileSnapshotReadGuard(
            new BoardQuerySnapshotReadAdapter(queries),
            root);
        var details = new BoardFileDetailReadGuard(
            new BoardQueryDetailReadAdapter(queries),
            root);
        return new BoardReadComposition(new BoardClient(snapshots, details));
    }
}
