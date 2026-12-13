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
        var processes = new SystemProcessRunner();
        var delivery = new SystemDeliveryProcess(processes, git);
        var roots = new FleetRootLocator(git);
        var boards = new SqliteBoardSource(git, processes, delivery);
        return new CliHost(
            console,
            environment,
            roots,
            new FleetBoardSource(roots, boards),
            new FleetInitializerAdapter(git),
            new FleetQuotaProbe(processes),
            new SystemDoctorProbe(git));
    }
}
