using System.Diagnostics.CodeAnalysis;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using BoardPrototype.Core;

namespace BoardPrototype.Desktop;

/// <summary>
/// Native desktop lifetime shim over Avalonia. It owns window startup and the
/// evidence hooks; all view construction lives in the measured view adapter
/// and all state transitions live in the measured Core client. The real
/// launch-check script exercises this external boundary.
/// </summary>
[ExcludeFromCodeCoverage]
internal static class AvaloniaBoardHost
{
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
        Attach(window, client, initialView, options);
        return window;
    }

    private static void Attach(
        Window window,
        BoardClient client,
        BoardView initialView,
        BoardHostOptions options)
    {
        var fingerprint = string.Empty;
        var current = initialView;
        Action<BoardView> render = null!;
        render = view =>
        {
            var next = BoardViewFingerprint.Compute(view);
            if (string.Equals(next, fingerprint, StringComparison.Ordinal))
            {
                return;
            }

            fingerprint = next;
            current = view;
            window.Title = view.Heading;
            var actions = new BoardViewActions(
                ChooseSort: (column, choice) => render(client.ChooseSort(column, choice)),
                FlipSort: column => render(client.FlipSort(column)),
                ToggleSync: () => render(client.ToggleSync()),
                SetFilter: query => render(client.SetFilter(query)),
                ClearFilter: () => render(client.ClearFilter()),
                Refresh: () => render(client.Refresh()),
                OpenDetail: taskId => render(client.OpenDetail(taskId)),
                CloseDetail: () => render(client.CloseDetail()));
            window.Content = AvaloniaBoardViewAdapter.BuildContent(view, actions);
        };
        render(initialView);

        DispatcherTimer? refresh = null;
        window.Opened += (_, _) =>
        {
            refresh = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(options.EffectiveRefreshMilliseconds),
            };
            refresh.Tick += (_, _) => render(client.Refresh());
            refresh.Start();
            Dispatcher.UIThread.Post(
                () => SignalReady(window, current, options),
                DispatcherPriority.Background);
            if (options.ExitAfterMilliseconds is int exitAfterMs)
            {
                DispatcherTimer.RunOnce(
                    () => window.Close(),
                    TimeSpan.FromMilliseconds(exitAfterMs));
            }
        };
        window.Closed += (_, _) =>
        {
            refresh?.Stop();
            refresh = null;
        };
    }

    private static void SignalReady(Window window, BoardView view, BoardHostOptions options)
    {
        if (options.ScreenshotPath is not null)
        {
            CaptureScreenshot(window, options.ScreenshotPath);
        }

        if (options.ReadyFile is null)
        {
            return;
        }

        var path = Path.GetFullPath(options.ReadyFile);
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var payload = BoardReadyPayload.Create(
            view,
            Environment.ProcessId,
            DateTimeOffset.UtcNow,
            options.ScreenshotPath);
        File.WriteAllText(path, payload.ToJson());
    }

    private static void CaptureScreenshot(Window window, string path)
    {
        var width = (int)Math.Ceiling(window.Bounds.Width);
        var height = (int)Math.Ceiling(window.Bounds.Height);
        if (width <= 0 || height <= 0 || window.Content is not Visual content)
        {
            throw new InvalidOperationException("the board window has no rendered content to capture");
        }

        using var bitmap = new RenderTargetBitmap(new PixelSize(width, height));
        bitmap.Render(content);
        var fullPath = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        bitmap.Save(fullPath, new PngBitmapEncoderOptions());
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
