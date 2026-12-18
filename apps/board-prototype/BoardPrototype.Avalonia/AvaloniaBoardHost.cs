using System.Globalization;
using System.Text.Json;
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
/// Thin native host adapter over Avalonia's desktop lifetime. It owns window
/// startup, the render adapter handoff, and optional evidence hooks.
/// </summary>
internal static class AvaloniaBoardHost
{
    public static int Run(
        string[] args,
        BoardScreenLoader loader,
        BoardView initialView,
        BoardHostOptions options)
    {
        var builder = AppBuilder.Configure(() => new BoardApplication(loader, initialView, options));
        builder.UsePlatformDetect();
        builder.WithInterFont();
        return builder.StartWithClassicDesktopLifetime(args);
    }

    public static Window CreateWindow(
        BoardScreenLoader loader,
        BoardView initialView,
        BoardHostOptions options)
    {
        var window = new Window
        {
            Title = initialView.Heading,
            Width = 1440,
            Height = 900,
            MinWidth = 960,
            MinHeight = 600,
            Background = Brush.Parse("#11131A"),
            Content = AvaloniaBoardViewAdapter.BuildContent(initialView),
        };
        Attach(window, loader, initialView, options);
        return window;
    }

    private static void Attach(
        Window window,
        BoardScreenLoader loader,
        BoardView initialView,
        BoardHostOptions options)
    {
        DispatcherTimer? refresh = null;
        window.Opened += (_, _) =>
        {
            if (options.RefreshMilliseconds is int refreshMs)
            {
                refresh = new DispatcherTimer
                {
                    Interval = TimeSpan.FromMilliseconds(refreshMs),
                };
                refresh.Tick += (_, _) =>
                {
                    var view = loader.Load();
                    window.Title = view.Heading;
                    window.Content = AvaloniaBoardViewAdapter.BuildContent(view);
                };
                refresh.Start();
            }

            Dispatcher.UIThread.Post(
                () => SignalReady(window, initialView, options),
                DispatcherPriority.Background);
        };
        window.Closed += (_, _) =>
        {
            refresh?.Stop();
            refresh = null;
        };
        if (options.ExitAfterMilliseconds is int exitAfterMs)
        {
            window.Opened += (_, _) =>
            {
                DispatcherTimer.RunOnce(
                    () => window.Close(),
                    TimeSpan.FromMilliseconds(exitAfterMs));
            };
        }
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

        var payload = new
        {
            board = view.BoardName,
            columns = view.Columns.Count,
            cards = view.Columns.Sum(static column => column.Count),
            pid = Environment.ProcessId,
            readyAt = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            screenshot = options.ScreenshotPath is null
                ? null
                : Path.GetFileName(options.ScreenshotPath),
        };
        File.WriteAllText(path, JsonSerializer.Serialize(payload));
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
internal sealed class BoardApplication(
    BoardScreenLoader loader,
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
            desktop.MainWindow = AvaloniaBoardHost.CreateWindow(loader, initialView, options);
        }

        base.OnFrameworkInitializationCompleted();
    }
}
