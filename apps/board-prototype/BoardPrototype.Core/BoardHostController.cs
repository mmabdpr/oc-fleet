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
    private bool screenshotCaptured;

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
        current = initialView;
        actions = new(
            ChooseSort: (column, choice) => Render(client.ChooseSort(column, choice)),
            FlipSort: column => Render(client.FlipSort(column)),
            ToggleSync: () => Render(client.ToggleSync()),
            SetFilter: query => Render(client.SetFilter(query)),
            ClearFilter: () => Render(client.ClearFilter()),
            Refresh: () => Render(client.Refresh()),
            OpenDetail: taskId => Render(client.OpenDetail(taskId)),
            CloseDetail: () => Render(client.CloseDetail()));
    }

    public void Attach() => Render(initialView);

    public void Start()
    {
        if (opened)
        {
            return;
        }

        opened = true;
        refresh = scheduler.Schedule(
            TimeSpan.FromMilliseconds(options.EffectiveRefreshMilliseconds),
            () => Render(client.Refresh()));
        refresh.Start();
        scheduler.Post(SignalReady);
        if (options.ExitAfterMilliseconds is int exitAfterMs)
        {
            scheduler.RunOnce(TimeSpan.FromMilliseconds(exitAfterMs), surface.Close);
        }
    }

    public void Stop()
    {
        refresh?.Halt();
        refresh = null;
        opened = false;
    }

    private void Render(BoardView view)
    {
        var next = BoardViewFingerprint.Compute(view);
        if (string.Equals(next, fingerprint, StringComparison.Ordinal))
        {
            return;
        }

        fingerprint = next;
        current = view;
        surface.SetTitle(view.Heading);
        surface.ShowView(view, actions);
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
            options.ScreenshotPath);
        File.WriteAllText(path, payload.ToJson());
    }
}
