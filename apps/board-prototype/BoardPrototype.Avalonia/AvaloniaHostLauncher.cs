using BoardPrototype.Core;

namespace BoardPrototype.Desktop;

/// <summary>
/// Native desktop platform launcher shim. Startup policy and evidence payload
/// logic are owned and covered in BoardPrototype.Core.
/// </summary>
internal sealed class AvaloniaHostLauncher : IBoardHostLauncher
{
    public int Launch(string[] args, BoardHostStartup startup) =>
        AvaloniaBoardHost.Run(args, startup.Client, startup.InitialView, startup.Options);
}
