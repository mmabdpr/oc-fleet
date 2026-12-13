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
        var git = new SystemGitProbe();
        var roots = new FleetRootLocator(git);
        var boards = new SqliteBoardSource(git);
        return new CliHost(
            console,
            environment,
            roots,
            new FleetBoardSource(roots, boards),
            new FleetInitializerAdapter(git),
            new FleetQuotaProbe(),
            new SystemDoctorProbe(git));
    }
}
