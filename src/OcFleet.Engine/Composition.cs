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
        var engineGit = new FleetGitRunner(git);
        var processes = new SystemEngineProcesses();
        var capacity = new FleetCapacityProbe(git);
        var configs = new FleetConfigLoader();
        var clock = new SystemEngineClock();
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
                new SqliteBoardSource(git),
                new SqliteBoardStoreFactory(),
                new SqliteBoardProbe(),
                git,
                git));
    }
}
