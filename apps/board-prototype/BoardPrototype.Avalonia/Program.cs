using BoardPrototype.Core;

namespace BoardPrototype.Desktop;

public static class Program
{
    public static int Main(string[] args) =>
        BoardHostEntry.Run(args, Directory.GetCurrentDirectory(), new AvaloniaHostLauncher(), Console.Error);
}
