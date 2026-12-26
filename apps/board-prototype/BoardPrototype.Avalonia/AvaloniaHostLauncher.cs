using Avalonia;
using BoardPrototype.Core;

namespace BoardPrototype.Desktop;

/// <summary>
/// Native desktop platform launcher shim. Startup policy and evidence payload
/// logic are owned and covered in BoardPrototype.Core. The desktop starter is
/// injected through an owned delegate; the parameterless constructor binds the
/// Avalonia classic desktop lifetime launch.
/// </summary>
internal sealed class AvaloniaHostLauncher : IBoardHostLauncher
{
    public AvaloniaHostLauncher()
        : this(ClassicDesktopStyleApplicationLifetimeExtensions.StartWithClassicDesktopLifetime)
    {
    }

    public AvaloniaHostLauncher(AvaloniaBoardHost.DesktopStarter start)
    {
        Start = start;
    }

    internal AvaloniaBoardHost.DesktopStarter Start { get; }

    public int Launch(string[] args, BoardHostStartup startup) =>
        AvaloniaBoardHost.Run(args, startup.Client, startup.InitialView, startup.Options, Start);
}
