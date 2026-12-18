using System.Diagnostics.CodeAnalysis;
using BoardPrototype.Core;

namespace BoardPrototype.Desktop;

/// <summary>
/// Native desktop platform launcher shim. Startup policy and evidence payload
/// logic are owned and covered in BoardPrototype.Core; only the native launch
/// handoff is excluded and the real launch check exercises it at the external
/// boundary.
/// </summary>
[ExcludeFromCodeCoverage]
internal sealed class AvaloniaHostLauncher : IBoardHostLauncher
{
    public int Launch(string[] args, BoardHostStartup startup) =>
        AvaloniaBoardHost.Run(args, startup.Client, startup.InitialView, startup.Options);
}
