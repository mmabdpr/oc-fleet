using OcFleet.Core;
using OcFleet.Diagnostics.LogStorage;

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
        var git = new SystemGitProbe();
        var fileSystem = new SystemFleetFileSystem();
        var paths = new FleetRootPaths(fileSystem);
        var engineGit = new FleetGitRunner(git);
        var processRunner = new SystemProcessRunner();
        var processes = new SystemEngineProcesses(processRunner);
        var delivery = new SystemDeliveryProcess(processRunner, git);
        var clock = new SystemClock();
        var capacity = new FleetCapacityProbe(git, fileSystem, clock);
        var logging = new EngineLoggingRuntime(LogStoreLayout.CreateDefault());
        var configs = new FleetConfigLoader(fileSystem, new EngineConfigReloadLog(logging));
        var receiptIngress = VmReceiptIngressSource.FromEnvironment(
            Environment.GetEnvironmentVariable,
            Environment.CurrentDirectory);
        var gate = new RootGate(
            EngineHost.RootComparer(environment),
            RootGate.DefaultBusyWait);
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
                new SqliteBoardSource(
                    git,
                    processRunner,
                    delivery,
                    fileSystem,
                    clock,
                    configs.Load,
                    receiptIngress),
                new SqliteBoardStoreFactory(),
                new SqliteBoardProbe(fileSystem),
                git,
                git,
                processRunner,
                fileSystem,
                root => FleetEngineFactory.CreateBackupPort(root, fileSystem),
                root => FleetEngineFactory.CreateImportPort(root, fileSystem, receiptIngress.PinFor(root)),
                logging,
                receiptIngress),
            logging,
            gate,
            ownedGate: gate);
    }
}
