using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using BoardPrototype.Core;

namespace BoardPrototype.Desktop;

/// <summary>
/// Avalonia adapter for the host surface port. It replaces the control tree
/// when the view changes and restores focus, caret/selection, and scroll
/// offsets so interactive filtering and refresh keep the user's place.
/// </summary>
internal sealed class AvaloniaBoardHostSurface(Window window, Action? close = null) : IBoardHostSurface
{
    private sealed record FocusState(
        string Tag,
        int CaretIndex,
        int SelectionStart,
        int SelectionEnd);

    public void SetTitle(string title) => window.Title = title;

    public void ShowView(BoardView view, BoardViewActions actions)
    {
        FocusState? focus = CaptureFocus();
        List<(string Tag, Vector Offset)> offsets = CaptureScrollOffsets();
        window.Content = AvaloniaBoardViewAdapter.BuildContent(view, actions);
        window.UpdateLayout();
        RestoreScrollOffsets(offsets);
        RestoreFocus(focus);
    }

    public void CaptureScreenshot(string path)
    {
        if (window.Content is not Visual content)
        {
            throw new InvalidOperationException("the board window has no rendered content to capture");
        }

        var width = Math.Max(1, (int)Math.Ceiling(window.Bounds.Width));
        var height = Math.Max(1, (int)Math.Ceiling(window.Bounds.Height));
        using var bitmap = new RenderTargetBitmap(new PixelSize(width, height));
        bitmap.Render(content);
        var fullPath = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        bitmap.Save(fullPath, new PngBitmapEncoderOptions());
    }

    public void Close() => (close ?? window.Close)();

    private FocusState? CaptureFocus()
    {
        IFocusManager focusManager = window.FocusManager;
        ArgumentNullException.ThrowIfNull(focusManager);
        var focused = focusManager.GetFocusedElement() as Control;
        if (focused?.Tag is not string tag)
        {
            return null;
        }

        return focused is TextBox textBox
            ? new FocusState(tag, textBox.CaretIndex, textBox.SelectionStart, textBox.SelectionEnd)
            : new FocusState(tag, 0, 0, 0);
    }

    private List<(string Tag, Vector Offset)> CaptureScrollOffsets()
    {
        if (window.Content is not Control content)
        {
            return [];
        }

        var offsets = new List<(string Tag, Vector Offset)>();
        foreach (ScrollViewer scroll in Descendants(content).OfType<ScrollViewer>())
        {
            if (scroll.Tag is string tag)
            {
                offsets.Add((tag, scroll.Offset));
            }
        }

        return offsets;
    }

    private void RestoreScrollOffsets(IReadOnlyList<(string Tag, Vector Offset)> offsets)
    {
        var content = (Control)window.Content!;
        ScrollViewer[] scrollers = Descendants(content).OfType<ScrollViewer>().ToArray();
        foreach ((string Tag, Vector Offset) entry in offsets)
        {
            ScrollViewer? target = Array.Find(scrollers, scroll => Equals(scroll.Tag, entry.Tag));
            if (target is not null)
            {
                target.Offset = entry.Offset;
            }
        }
    }

    private void RestoreFocus(FocusState? focus)
    {
        if (focus is null)
        {
            return;
        }

        var content = (Control)window.Content!;
        Control? target = Descendants(content)
            .OfType<Control>()
            .FirstOrDefault(control => Equals(control.Tag, focus.Tag));
        if (target is null)
        {
            return;
        }

        target.Focus();
        if (target is TextBox textBox)
        {
            textBox.CaretIndex = focus.CaretIndex;
            textBox.SelectionStart = focus.SelectionStart;
            textBox.SelectionEnd = focus.SelectionEnd;
        }
    }

    private static IEnumerable<Control> Descendants(Control root)
    {
        yield return root;
        foreach (Control child in root.GetLogicalChildren().OfType<Control>())
        {
            foreach (Control descendant in Descendants(child))
            {
                yield return descendant;
            }
        }
    }
}

/// <summary>
/// Owned window lifecycle for the status item host. It coordinates showing the
/// board window, explicit surface exits, and the user-close hide policy so a
/// visible status item survives closing the window while Quit and timed exits
/// still close and dispose the host.
/// </summary>
internal sealed class AvaloniaBoardWindowLifecycle(Window window) : IBoardHostWindowPort
{
    public bool Quitting { get; private set; }

    public void OpenBoard() => ShowBoardWindow(window);

    public void CloseSurface() => Quit();

    public void Quit()
    {
        Quitting = true;
        window.Close();
    }

    internal static void ShowBoardWindow(Window window)
    {
        window.Show();
        if (window.WindowState == WindowState.Minimized)
        {
            window.WindowState = WindowState.Normal;
        }

        window.Activate();
    }
}

/// <summary>
/// Avalonia adapter for the host scheduler port.
/// </summary>
internal sealed class AvaloniaBoardHostScheduler : IBoardHostScheduler
{
    public IBoardHostTimer Schedule(TimeSpan interval, Action tick)
    {
        var timer = new DispatcherTimer { Interval = interval };
        timer.Tick += (_, _) => tick();
        return new AvaloniaBoardHostTimer(timer);
    }

    public void Post(Action action) =>
        Dispatcher.UIThread.Post(action, DispatcherPriority.Background);

    public void RunOnce(TimeSpan delay, Action action) =>
        DispatcherTimer.RunOnce(action, delay);
}

/// <summary>
/// Avalonia timer handle adapter for the host scheduler port.
/// </summary>
internal sealed class AvaloniaBoardHostTimer(DispatcherTimer timer) : IBoardHostTimer
{
    public void Start() => timer.Start();

    public void Halt() => timer.Stop();
}
