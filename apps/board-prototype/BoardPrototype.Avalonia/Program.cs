using BoardPrototype.Core;
using OcFleet.Core;

namespace BoardPrototype.Desktop;

public static class Program
{
    public static int Main(string[] args) =>
        Run(args, () => new AvaloniaHostLauncher(), Console.Out, Console.Error);

    internal static int Run(
        string[] args,
        Func<IBoardHostLauncher> launcher,
        TextWriter output,
        TextWriter error)
    {
        if (BoardHostEntry.TryRunProof(args, output, error) is { } proofExit)
        {
            return proofExit;
        }

        return BoardHostEntry.Run(
            args,
            Directory.GetCurrentDirectory(),
            Environment.ProcessPath,
            new SystemFleetFileSystem(),
            launcher(),
            error);
    }
}
