using OcFleet.Core;

namespace OcFleet.Cli;

internal static class Composition
{
    /// <summary>
    /// Composition root. Wires the real adapters around the process
    /// boundaries; contains no command logic.
    /// </summary>
    internal static CliHost CreateHost()
    {
        var console = new SystemConsole();
        var environment = new SystemEnvironment();
        var roots = new FleetRootLocator();
        var git = new SystemGitProbe();
        var boards = new SqliteBoardSource(git);
        var stores = new SqliteBoardStoreFactory();
        return new CliHost(
            console,
            environment,
            roots,
            new FleetBoardSource(roots, boards),
            new FleetInitializerAdapter(stores),
            new FleetQuotaProbe(),
            new SystemDoctorProbe());
    }
}
