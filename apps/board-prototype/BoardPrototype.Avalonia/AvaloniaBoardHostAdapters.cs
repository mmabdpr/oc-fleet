using Avalonia;
using Avalonia.Controls;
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
internal sealed class AvaloniaBoardHostSurface(Window window) : IBoardHostSurface
{
    private sealed record FocusState(
        string Tag,
        int CaretIndex,
        int SelectionStart,
        int SelectionEnd);

    public void SetTitle(string title) => window.Title = title;

    public void ShowView(BoardView view, BoardViewActions actions)
    {
        var focus = CaptureFocus();
        var offsets = CaptureScrollOffsets();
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

    public void Close() => window.Close();

    private FocusState? CaptureFocus()
    {
        var focusManager = window.FocusManager;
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
        foreach (var scroll in Descendants(content).OfType<ScrollViewer>())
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
        var scrollers = Descendants(content).OfType<ScrollViewer>().ToArray();
        foreach (var (tag, offset) in offsets)
        {
            var target = scrollers.FirstOrDefault(scroll => Equals(scroll.Tag, tag));
            if (target is not null)
            {
                target.Offset = offset;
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
        var target = Descendants(content)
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
        foreach (var child in root.GetLogicalChildren().OfType<Control>())
        {
            foreach (var descendant in Descendants(child))
            {
                yield return descendant;
            }
        }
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
