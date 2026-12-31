using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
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
        BoardHostStartup startup,
        DesktopStarter start)
    {
        using MacStatusItemAdapter statusItem = MacStatusItemAdapter.CreateDefault();
        var extras = new BoardHostExtras(startup.LoopPause!, statusItem);
        var factory = new BoardApplicationFactory(startup, extras);
        var builder = AppBuilder.Configure(factory.Create);
        builder.UsePlatformDetect();
        builder.WithInterFont();
        return start(builder, args, null);
    }

    public static int RunOpenWorkflow(
        string[] args,
        FleetOpenServices services,
        BoardHostOptions options,
        DesktopStarter start)
    {
        using MacStatusItemAdapter statusItem = MacStatusItemAdapter.CreateDefault();
        var factory = new FleetOpenApplicationFactory(services, options, statusItem);
        var builder = AppBuilder.Configure(factory.Create);
        builder.UsePlatformDetect();
        builder.WithInterFont();
        return start(builder, args, null);
    }

    public static Window CreateOpenWindow(
        FleetOpenServices services,
        BoardHostOptions options,
        IStatusItemPort? statusItem = null) =>
        new AvaloniaFleetOpenWindow(services, options, statusItem: statusItem).Window;

    public static Window CreateWindow(BoardHostStartup startup, BoardHostExtras? extras)
    {
        ArgumentNullException.ThrowIfNull(startup);
        Window window = CreateEmptyWindow();
        BoardHostController controller = AttachBoardWindow(
            window,
            startup.Client!,
            startup.InitialPlaceholderView,
            startup.Options,
            startup.WorkspaceRoot,
            extras?.LoopPause,
            extras?.StatusItem);

        bool initialReadStarted = false;
        window.Opened += (_, _) =>
        {
            if (initialReadStarted)
            {
                return;
            }

            initialReadStarted = true;
            StartInitialRead(startup, controller);
        };
        return window;
    }

    internal static BoardHostController AttachBoardWindow(
        Window window,
        BoardClient client,
        BoardView initialView,
        BoardHostOptions options,
        string workspaceRoot,
        ILoopPauseReadPort? loopPause,
        IStatusItemPort? statusItem,
        IBoardHostScheduler? scheduler = null)
    {
        var lifecycle = new AvaloniaBoardWindowLifecycle(window);
        var surface = new AvaloniaBoardHostSurface(window, lifecycle.CloseSurface);
        var controller = new BoardHostController(
            client,
            initialView,
            options,
            surface,
            scheduler ?? new AvaloniaBoardHostScheduler(),
            new SystemBoardHostEnvironment(),
            new SystemBoardHostDiagnostics(Console.Error));
        controller.WorkspaceRoot = workspaceRoot;
        controller.Attach();
        if (statusItem is not null)
        {
            controller.AttachStatusItem(statusItem, loopPause!, lifecycle);
        }

        WireWindowEvents(window, lifecycle, controller);
        return controller;
    }

    internal static void AttachReopenHandler(
        IActivatableLifetime? activatable,
        IClassicDesktopStyleApplicationLifetime desktop)
    {
        if (activatable is null)
        {
            return;
        }

        activatable.Activated += (_, args) =>
        {
            if (args.Kind == ActivationKind.Reopen && desktop.MainWindow is Window main)
            {
                AvaloniaBoardWindowLifecycle.ShowBoardWindow(main);
            }
        };
    }

    private static Window CreateEmptyWindow() => new()
    {
        Width = 1440,
        Height = 900,
        MinWidth = 960,
        MinHeight = 600,
        Background = Brush.Parse("#11131A"),
    };

    private static void StartInitialRead(BoardHostStartup startup, BoardHostController controller)
    {
        _ = LoadInitialAsync(startup, controller);
    }

    private static async Task LoadInitialAsync(BoardHostStartup startup, BoardHostController controller)
    {
        BoardView view = await Task.Run(startup.TryLoadInitialView).ConfigureAwait(false);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (controller.ApplyInitialRead(view))
            {
                controller.Start();
            }
        });
    }

    private static void WireWindowEvents(
        Window window,
        AvaloniaBoardWindowLifecycle lifecycle,
        BoardHostController controller)
    {
        window.Closing += (_, args) =>
        {
            if (!lifecycle.Quitting
                && controller.StatusItemInstalled
                && args.CloseReason == WindowCloseReason.WindowClosing)
            {
                args.Cancel = true;
                window.Hide();
            }
        };
        window.Closed += (_, _) => controller.Stop();
    }
}

/// <summary>Owned status item and loop pause projection wired into the host.</summary>
internal sealed record BoardHostExtras(
    ILoopPauseReadPort LoopPause,
    IStatusItemPort StatusItem);

/// <summary>
/// Creates the Avalonia application for one startup composition. The factory
/// method group is the application builder's configuration seam.
/// </summary>
internal sealed class BoardApplicationFactory
{
    private readonly BoardHostStartup startup;
    private readonly BoardHostExtras? extras;

    public BoardApplicationFactory(BoardHostStartup startup, BoardHostExtras? extras)
    {
        ArgumentNullException.ThrowIfNull(startup);
        this.startup = startup;
        this.extras = extras;
    }

    public BoardApplication Create() => new(startup, extras);
}

/// <summary>
/// Avalonia application adapter. It adds the framework theme, then hands the
/// initial view to the native window host and reopens a hidden window when
/// macOS asks the application to reopen from the Dock.
/// </summary>
internal sealed class BoardApplication : Application
{
    private readonly BoardHostStartup startup;
    private readonly BoardHostExtras? extras;

    public BoardApplication(BoardHostStartup startup, BoardHostExtras? extras)
    {
        ArgumentNullException.ThrowIfNull(startup);
        this.startup = startup;
        this.extras = extras;
    }

    public override void Initialize()
    {
        Styles.Add(new FluentTheme());
        RequestedThemeVariant = ThemeVariant.Dark;
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            Window window = AvaloniaBoardHost.CreateWindow(startup, extras);
            desktop.MainWindow = window;
            AvaloniaBoardHost.AttachReopenHandler(
                TryGetFeature(typeof(IActivatableLifetime)) as IActivatableLifetime,
                desktop);
        }

        base.OnFrameworkInitializationCompleted();
    }
}
