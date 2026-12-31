using OcFleet.Core;

namespace BoardPrototype.Core;

/// <summary>
/// Framework-neutral host policy for the read-only board window. It renders
/// only when the view fingerprint changes, wires every read-only interaction
/// through the client, starts and stops the refresh timer, captures the first
/// rendered screenshot, and writes the ready payload. Native host adapters
/// implement the surface, scheduler, and environment ports.
/// </summary>
public sealed class BoardHostController
{
    private readonly BoardClient client;
    private readonly BoardHostOptions options;
    private readonly IBoardHostSurface surface;
    private readonly IBoardHostScheduler scheduler;
    private readonly IBoardHostEnvironment environment;
    private readonly IBoardHostDiagnostics diagnostics;
    private readonly BoardView initialView;
    private readonly BoardViewActions actions;

    private string fingerprint = string.Empty;
    private BoardView current;
    private IBoardHostTimer? refresh;
    private bool opened;
    private bool stopped;
    private bool screenshotCaptured;
    private IStatusItemPort? statusPort;
    private ILoopPauseReadPort? pausePort;
    private BoardStatusItemView? currentStatus;
    private BoardReadyPayload? lastReadyPayload;
    private bool statusInstalled;
    private DateTimeOffset? lastGoodAt;

    public BoardHostController(
        BoardClient client,
        BoardView initialView,
        BoardHostOptions options,
        IBoardHostSurface surface,
        IBoardHostScheduler scheduler,
        IBoardHostEnvironment environment,
        IBoardHostDiagnostics diagnostics)
    {
        this.client = client;
        this.initialView = initialView;
        this.options = options;
        this.surface = surface;
        this.scheduler = scheduler;
        this.environment = environment;
        this.diagnostics = diagnostics;
        WorkspaceRoot = options.Root ?? string.Empty;
        WorkspaceOpen = true;
        current = initialView;
        actions = new(
            ChooseSort: (column, choice) => Apply(() => client.ChooseSort(column, choice)),
            FlipSort: column => Apply(() => client.FlipSort(column)),
            ToggleSync: () => Apply(client.ToggleSync),
            SetFilter: query => Apply(() => client.SetFilter(query)),
            ClearFilter: () => Apply(client.ClearFilter),
            Refresh: () => Render(RefreshBoard()),
            OpenDetail: taskId =>
            {
                if (WorkspaceOpen && client.Snapshot is not null)
                {
                    Render(client.OpenDetail(taskId));
                }
            },
            CloseDetail: () => Apply(client.CloseDetail));
    }

    public bool StatusItemInstalled => statusInstalled;

    public string WorkspaceRoot { get; set; }

    public bool WorkspaceOpen { get; set; }

    public void Attach() => Render(initialView);

    /// <summary>
    /// Applies the deferred initial read after the status item is attached and
    /// returns false when the host has already stopped.
    /// </summary>
    public bool ApplyInitialRead(BoardView view)
    {
        ArgumentNullException.ThrowIfNull(view);
        if (stopped)
        {
            return false;
        }

        BoardView currentView = view;
        if (client.Error is not null)
        {
            currentView = client.CurrentView() with { Heading = view.Heading, BoardName = view.BoardName };
        }
        else if (client.Snapshot is not null)
        {
            currentView = client.CurrentView();
        }

        if (client.Snapshot is not null && client.Error is null)
        {
            lastGoodAt = environment.UtcNow;
        }

        Render(currentView);
        return true;
    }

    public void AttachStatusItem(
        IStatusItemPort statusItem,
        ILoopPauseReadPort loopPause,
        IBoardHostWindowPort window)
    {
        ArgumentNullException.ThrowIfNull(statusItem);
        ArgumentNullException.ThrowIfNull(loopPause);
        ArgumentNullException.ThrowIfNull(window);

        statusPort = statusItem;
        pausePort = loopPause;
        statusInstalled = statusItem.TryInstall(action => HandleStatusAction(action, window));
        if (!statusInstalled)
        {
            return;
        }

        if (client.Snapshot is not null && client.Error is null)
        {
            lastGoodAt = environment.UtcNow;
        }

        _ = UpdateStatus();
    }

    public void Start()
    {
        if (opened || stopped)
        {
            return;
        }

        opened = true;
        if (WorkspaceOpen)
        {
            refresh = scheduler.Schedule(
                TimeSpan.FromMilliseconds(options.EffectiveRefreshMilliseconds),
                () => Render(RefreshBoard()));
            refresh.Start();
        }

        scheduler.Post(SignalReady);
        if (options.ExitAfterMilliseconds is int exitAfterMs)
        {
            scheduler.RunOnce(TimeSpan.FromMilliseconds(exitAfterMs), surface.Close);
        }
    }

    public void Stop()
    {
        stopped = true;
        refresh?.Halt();
        refresh = null;
        opened = false;
        statusPort?.Dispose();
    }

    private void Apply(Func<BoardView> action)
    {
        if (WorkspaceOpen)
        {
            Render(action());
        }
    }

    private BoardView RefreshBoard()
    {
        if (!WorkspaceOpen)
        {
            return current;
        }

        BoardView view = client.Refresh();
        if (client.Snapshot is not null && client.Error is null)
        {
            lastGoodAt = environment.UtcNow;
        }

        return view;
    }

    private bool UpdateStatus()
    {
        if (statusPort is null || !statusInstalled)
        {
            return false;
        }

        LoopPauseState pause;
        bool pauseUnavailable = false;
        try
        {
            pause = pausePort!.Read();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            diagnostics.Report("loop pause state read failed", exception);
            pause = new LoopPauseState();
            pauseUnavailable = true;
        }

        BoardStatusItemView next = BoardStatusPresenter.Present(
            client.Snapshot,
            client.Error,
            pause,
            WorkspaceRoot,
            lastGoodAt,
            WorkspaceOpen,
            pauseUnavailable);
        bool changed = !Equals(currentStatus, next);
        currentStatus = next;
        if (changed)
        {
            statusPort.Show(next);
        }

        return changed;
    }

    private void HandleStatusAction(BoardStatusAction action, IBoardHostWindowPort window)
    {
        switch (action)
        {
            case BoardStatusAction.OpenBoard:
                window.OpenBoard();
                break;
            case BoardStatusAction.Refresh:
                if (WorkspaceOpen)
                {
                    Render(RefreshBoard());
                }

                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(action), action, "unsupported status item action");
        }
    }

    private void Render(BoardView view)
    {
        bool statusChanged = UpdateStatus();
        var next = BoardViewFingerprint.Compute(view);
        bool viewChanged = !string.Equals(next, fingerprint, StringComparison.Ordinal);
        if (!viewChanged && !statusChanged)
        {
            return;
        }

        if (viewChanged)
        {
            fingerprint = next;
            current = view;
            surface.SetTitle(view.Heading);
            surface.ShowView(view, actions);
        }

        if (opened)
        {
            WriteReady();
        }
    }

    private void SignalReady()
    {
        if (!opened)
        {
            return;
        }

        if (!screenshotCaptured && options.ScreenshotPath is { } screenshot)
        {
            screenshotCaptured = true;
            CaptureScreenshot(screenshot);
        }

        WriteReady();
    }

    private void CaptureScreenshot(string path)
    {
        try
        {
            surface.CaptureScreenshot(path);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            diagnostics.Report($"screenshot capture to '{path}' failed", exception);
        }
    }

    private void WriteReady()
    {
        if (options.ReadyFile is null)
        {
            return;
        }

        try
        {
            WriteReadyFile(options.ReadyFile);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            diagnostics.Report($"ready file write to '{options.ReadyFile}' failed", exception);
        }
    }

    private void WriteReadyFile(string readyFile)
    {
        var path = Path.GetFullPath(readyFile);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var payload = BoardReadyPayload.Create(
            current,
            environment.ProcessId,
            environment.UtcNow,
            options.ScreenshotPath,
            currentStatus);
        BoardReadyPayload identity = payload with { ReadyAt = string.Empty };
        if (Equals(identity, lastReadyPayload))
        {
            return;
        }

        File.WriteAllText(path, payload.ToJson());
        lastReadyPayload = identity;
    }
}
