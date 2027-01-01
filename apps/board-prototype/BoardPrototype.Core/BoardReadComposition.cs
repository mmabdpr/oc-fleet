using OcFleet.Core;

namespace BoardPrototype.Core;

/// <summary>
/// Application composition root for the read-only board app. It wires the
/// existing core query path over the real SQLite board and exposes only the
/// owned board client to the loader and UI host.
/// </summary>
public sealed class BoardReadComposition
{
    private BoardReadComposition(BoardClient client, ILoopPauseReadPort loopPause)
    {
        Client = client;
        LoopPause = loopPause;
    }

    public BoardClient Client { get; }

    public ILoopPauseReadPort LoopPause { get; }

    public static BoardReadComposition Create(string root) => Create(root, upgradeSchema: true);

    /// <summary>
    /// Opens a board through the read-only query path with schema upgrades
    /// disabled. The open is byte-preserving for a current-schema board.
    /// </summary>
    public static BoardReadComposition CreateReadOnly(string root) =>
        Create(root, upgradeSchema: false);

    private static BoardReadComposition Create(string root, bool upgradeSchema)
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
        FleetBoard board = (upgradeSchema ? boards : boards.WithoutSchemaUpgrade()).Open(root);
        var queries = new BoardQueryHandler(new FleetBoardReadAdapter(board));
        var snapshots = new BoardFileSnapshotReadGuard(
            new BoardQuerySnapshotReadAdapter(queries),
            root);
        var details = new BoardFileDetailReadGuard(
            new BoardQueryDetailReadAdapter(queries),
            root);
        ILoopPauseReadPort loopPause = new FleetLoopPauseReadAdapter(
            new FleetLoop(root, clock, files));
        return new BoardReadComposition(new BoardClient(snapshots, details), loopPause);
    }

    public static BoardReadComposition CreateNoWorkspace() =>
        new(
            new BoardClient(new UnavailableSnapshotPort(), new UnavailableDetailPort()),
            new NoWorkspacePauseReadPort());

    private sealed class UnavailableSnapshotPort : IBoardSnapshotReadPort
    {
        public BoardSnapshot Read() =>
            throw new InvalidOperationException("no workspace is open");
    }

    private sealed class UnavailableDetailPort : IBoardTaskDetailReadPort
    {
        public BoardTaskDetailSnapshot Read(string taskId) =>
            throw new InvalidOperationException("no workspace is open");
    }

    private sealed class NoWorkspacePauseReadPort : ILoopPauseReadPort
    {
        public LoopPauseState Read() => new();
    }
}
