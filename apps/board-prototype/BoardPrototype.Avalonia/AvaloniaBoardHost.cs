using System.Diagnostics.CodeAnalysis;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using BoardPrototype.Core;

namespace BoardPrototype.Desktop;

/// <summary>
/// Native desktop window entry adapter. It creates the Avalonia window and
/// wires the measured host controller to the Avalonia surface and scheduler.
/// The platform lifetime launch below is the only member excluded because it
/// enters Avalonia's native message loop; the launch check exercises it at the
/// real external boundary.
/// </summary>
internal static class AvaloniaBoardHost
{
    [ExcludeFromCodeCoverage]
    public static int Run(
        string[] args,
        BoardClient client,
        BoardView initialView,
        BoardHostOptions options)
    {
        var builder = AppBuilder.Configure(() => new BoardApplication(client, initialView, options));
        builder.UsePlatformDetect();
        builder.WithInterFont();
        return builder.StartWithClassicDesktopLifetime(args);
    }

    public static Window CreateWindow(
        BoardClient client,
        BoardView initialView,
        BoardHostOptions options)
    {
        var window = new Window
        {
            Width = 1440,
            Height = 900,
            MinWidth = 960,
            MinHeight = 600,
            Background = Brush.Parse("#11131A"),
        };
        var surface = new AvaloniaBoardHostSurface(window);
        var controller = new BoardHostController(
            client,
            initialView,
            options,
            surface,
            new AvaloniaBoardHostScheduler(),
            new SystemBoardHostEnvironment(),
            new SystemBoardHostDiagnostics(Console.Error));
        controller.Attach();
        window.Opened += (_, _) => controller.Start();
        window.Closed += (_, _) => controller.Stop();
        return window;
    }
}

/// <summary>
/// Avalonia application adapter. It adds the framework theme, then hands the
/// initial view to the native window host.
/// </summary>
[ExcludeFromCodeCoverage]
internal sealed class BoardApplication(
    BoardClient client,
    BoardView initialView,
    BoardHostOptions options) : Application
{
    public override void Initialize()
    {
        Styles.Add(new FluentTheme());
        RequestedThemeVariant = ThemeVariant.Dark;
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.MainWindow = AvaloniaBoardHost.CreateWindow(client, initialView, options);
        }

        base.OnFrameworkInitializationCompleted();
    }
}
