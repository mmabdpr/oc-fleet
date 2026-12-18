using BoardPrototype.Desktop;
using OcFleet.Core;

namespace BoardPrototype.Desktop;

internal static class Program
{
    public static int Main(string[] args)
    {
        try
        {
            var options = BoardHostOptions.Parse(args);
            var root = Path.GetFullPath(options.Root ?? Directory.GetCurrentDirectory());
            var composition = BoardComposition.Create(root);
            var initialView = composition.Loader.Load();
            return AvaloniaBoardHost.Run(args, composition.Loader, initialView, options);
        }
        catch (FleetException exception)
        {
            Console.Error.WriteLine(exception.Message);
            return 1;
        }
        catch (ArgumentException exception)
        {
            Console.Error.WriteLine(exception.Message);
            return 2;
        }
    }
}
