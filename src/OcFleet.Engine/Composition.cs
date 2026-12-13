using OcFleet.Core;

namespace OcFleet.Engine;

internal static class Composition
{
    /// <summary>
    /// Composition root. Wires the real adapters around the process
    /// boundaries; contains no command logic.
    /// </summary>
    internal static EngineHost CreateHost()
    {
        var console = new SystemEngineConsole();
        var environment = new SystemEngineEnvironment();
        var paths = new FleetRootPaths();
        var git = new SystemGitProbe();
        var fileSystem = new SystemFleetFileSystem();
        var engineGit = new FleetGitRunner(git);
        var processRunner = new SystemProcessRunner();
        var processes = new SystemEngineProcesses(processRunner);
        var delivery = new SystemDeliveryProcess(processRunner, git);
        var clock = new SystemClock();
        var capacity = new FleetCapacityProbe(git, fileSystem, clock);
        var configs = new FleetConfigLoader();
        return new EngineHost(
            console,
            environment,
            paths,
            new FleetEngineFactory(
                paths,
                engineGit,
                processes,
                environment,
                capacity,
                configs,
                clock,
                new SqliteBoardSource(git, processRunner, delivery, fileSystem, clock),
                new SqliteBoardStoreFactory(),
                new SqliteBoardProbe(),
                git,
                git,
                processRunner,
                fileSystem));
    }
}
