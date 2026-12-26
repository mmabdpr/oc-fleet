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
/// The desktop lifetime starter is injected through an owned delegate so the
/// launch composition is testable without entering the native message loop.
/// </summary>
internal static class AvaloniaBoardHost
{
    internal delegate int DesktopStarter(
        AppBuilder builder,
        string[] args,
        Action<IClassicDesktopStyleApplicationLifetime>? configure);

    public static int Run(
        string[] args,
        BoardClient client,
        BoardView initialView,
        BoardHostOptions options,
        DesktopStarter start)
    {
        var factory = new BoardApplicationFactory(client, initialView, options);
        var builder = AppBuilder.Configure(factory.Create);
        builder.UsePlatformDetect();
        builder.WithInterFont();
        return start(builder, args, null);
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
/// Creates the Avalonia application for one board client and initial view.
/// The factory method group is the application builder's configuration seam.
/// </summary>
internal sealed class BoardApplicationFactory(
    BoardClient client,
    BoardView initialView,
    BoardHostOptions options)
{
    public BoardApplication Create() => new(client, initialView, options);
}

/// <summary>
/// Avalonia application adapter. It adds the framework theme, then hands the
/// initial view to the native window host.
/// </summary>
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
