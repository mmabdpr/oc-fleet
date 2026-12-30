using OcFleet.Core;

namespace OcFleet.Daemon;

internal static class Composition
{
    /// <summary>
    /// Composition root. Wires the real adapters around the process
    /// boundaries; contains no command logic.
    /// </summary>
    internal static DaemonHost CreateHost()
    {
        var fileSystem = new SystemFileSystem();
        var fleetFiles = new SystemFleetFileSystem();
        var clock = new SystemClock();
        var stop = new StopRequestState();
        var store = new DaemonStore(fileSystem, clock);
        var diagnostics = new DaemonDiagnostics(store, clock);
        var git = new SystemGitProbe();
        var processRunner = new SystemProcessRunner();
        var roots = new FleetRootLocator(git, fleetFiles);
        var boardSource = new SqliteBoardSource(
            git,
            processRunner,
            new SystemDeliveryProcess(processRunner, git),
            fleetFiles,
            clock);
        var boardReads = new FleetBoardStatusReadPort(boardSource);
        var boards = new FleetBoardStatusSource(boardSource, boardReads, fleetFiles, clock);
        var configs = new FleetConfigLoader(fleetFiles);
        var processes = new SystemProcessPort();
        return new DaemonHost(
            new SystemConsole(),
            new SystemEnvironment(),
            roots,
            fileSystem,
            processes,
            clock,
            stop,
            new SystemSignalSource(),
            configs,
            boards,
            new DaemonTickRunner(
                fileSystem,
                processes,
                clock,
                new SystemElapsedTimerFactory(),
                stop,
                boards,
                configs,
                store,
                diagnostics),
            store);
    }
}
