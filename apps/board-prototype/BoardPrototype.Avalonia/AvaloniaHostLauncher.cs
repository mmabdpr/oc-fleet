using System.Diagnostics.CodeAnalysis;
using BoardPrototype.Core;

namespace BoardPrototype.Desktop;

/// <summary>
/// Unavoidable Avalonia platform shim that hands the prepared startup state to
/// the native desktop lifetime. Startup policy and evidence payload logic are
/// owned and covered in BoardPrototype.Core; launch-check.sh is the real
/// external-boundary integration check for this adapter.
/// </summary>
[ExcludeFromCodeCoverage]
internal sealed class AvaloniaHostLauncher : IBoardHostLauncher
{
    public int Launch(string[] args, BoardHostStartup startup) =>
        AvaloniaBoardHost.Run(args, startup.Loader, startup.InitialView, startup.Options);
}
