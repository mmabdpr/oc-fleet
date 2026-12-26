using BoardPrototype.Core;

namespace BoardPrototype.Tests;

/// <summary>
/// Collaboration tests for the framework-neutral host controller. The
/// controller drives only owned surface, scheduler, environment, and read
/// ports; scripted doubles in this test project stand in for the native host
/// adapters.
/// </summary>
public sealed class BoardHostControllerTests
{
    // Test kind: collaboration test.
    [Fact]
    public void AttachRendersTheInitialViewWithoutWritingReady()
    {
        // Arrange
        using var temp = new TempEvidence();
        var harness = new Harness(BoardHostOptions.Parse(["--ready-file", temp.ReadyFile]));

        // Act
        harness.Controller.Attach();

        // Assert
        Assert.Equal(["Fleet board — demo"], harness.Surface.Titles);
        BoardView shown = Assert.Single(harness.Surface.Views);
        Assert.Equal("Alpha task", Assert.Single(shown.Columns[0].Cards).Title);
        Assert.False(File.Exists(temp.ReadyFile));
    }

    // Test kind: collaboration test.
    [Fact]
    public void AttachSkipsAnUnchangedSecondRender()
    {
        // Arrange
        var harness = new Harness(BoardHostOptions.Parse([]));
        harness.Controller.Attach();

        // Act
        harness.Controller.Attach();

        // Assert
        Assert.Single(harness.Surface.Views);
        Assert.Single(harness.Surface.Titles);
    }

    // Test kind: collaboration test.
    [Fact]
    public void StartSchedulesTheRefreshTimerReadyPostAndExitDelay()
    {
        // Arrange
        using var temp = new TempEvidence();
        var options = BoardHostOptions.Parse(
        [
            "--ready-file", temp.ReadyFile,
            "--screenshot", temp.ScreenshotPath,
            "--refresh-ms", "250",
            "--exit-after-ms", "900",
        ]);
        var harness = new Harness(options);
        harness.Controller.Attach();

        // Act
        harness.Controller.Start();

        // Assert
        ManualTimer timer = Assert.Single(harness.Scheduler.Timers);
        Assert.Equal(TimeSpan.FromMilliseconds(250), timer.Interval);
        Assert.Equal(1, timer.StartCalls);
        Assert.Single(harness.Scheduler.Posted);
        (TimeSpan Delay, Action Action) delayed = Assert.Single(harness.Scheduler.Delayed);
        Assert.Equal(TimeSpan.FromMilliseconds(900), delayed.Delay);
        Assert.False(File.Exists(temp.ReadyFile));
    }

    // Test kind: collaboration test.
    [Fact]
    public void PostedReadySignalCapturesTheScreenshotAndWritesTheReadyPayload()
    {
        // Arrange
        using var temp = new TempEvidence();
        var options = BoardHostOptions.Parse(
        [
            "--ready-file", temp.ReadyFile,
            "--screenshot", temp.ScreenshotPath,
            "--exit-after-ms", "900",
        ]);
        var harness = new Harness(options);
        harness.Controller.Attach();
        harness.Controller.Start();

        // Act
        harness.Scheduler.RunPosted();

        // Assert
        Assert.Equal([temp.ScreenshotPath], harness.Surface.Screenshots);
        Assert.True(File.Exists(temp.ReadyFile));
        var expected = BoardReadyPayload.Create(
            harness.Surface.Views[^1],
            4242,
            DateTimeOffset.UnixEpoch,
            temp.ScreenshotPath);
        Assert.Equal(expected.ToJson(), File.ReadAllText(temp.ReadyFile));
    }

    // Test kind: collaboration test.
    [Fact]
    public void ExitDelayCallbackClosesTheSurface()
    {
        // Arrange
        var options = BoardHostOptions.Parse(["--exit-after-ms", "900"]);
        var harness = new Harness(options);
        harness.Controller.Attach();
        harness.Controller.Start();
        (TimeSpan Delay, Action Action) delayed = Assert.Single(harness.Scheduler.Delayed);

        // Act
        delayed.Action();

        // Assert
        Assert.Equal(1, harness.Surface.CloseCalls);
    }

    // Test kind: collaboration test.
    [Fact]
    public void StartIsIdempotentWhileTheWindowRemainsOpen()
    {
        // Arrange
        var harness = new Harness(BoardHostOptions.Parse([]));
        harness.Controller.Attach();
        harness.Controller.Start();

        // Act
        harness.Controller.Start();

        // Assert
        Assert.Single(harness.Scheduler.Timers);
        Assert.Single(harness.Scheduler.Posted);
        Assert.Empty(harness.Scheduler.Delayed);
    }

    // Test kind: collaboration test.
    [Fact]
    public void PostedReadySignalWithNoEvidenceOptionsWritesNoFiles()
    {
        // Arrange
        var harness = new Harness(BoardHostOptions.Parse([]));
        harness.Controller.Attach();
        harness.Controller.Start();

        // Act
        harness.Scheduler.RunPosted();

        // Assert
        Assert.Single(harness.Scheduler.Timers);
        Assert.Single(harness.Scheduler.Posted);
        Assert.Empty(harness.Surface.Screenshots);
        Assert.Empty(harness.Scheduler.Delayed);
    }

    // Test kind: collaboration test.
    [Fact]
    public void PostedReadySignalWithReadyFileOnlyWritesReadyWithoutCapturingScreenshot()
    {
        // Arrange
        using var temp = new TempEvidence();
        var harness = new Harness(BoardHostOptions.Parse(["--ready-file", temp.ReadyFile]));
        harness.Controller.Attach();
        harness.Controller.Start();

        // Act
        harness.Scheduler.RunPosted();

        // Assert
        Assert.Empty(harness.Surface.Screenshots);
        var ready = File.ReadAllText(temp.ReadyFile);
        Assert.Contains("\"board\":\"demo\"", ready, StringComparison.Ordinal);
        Assert.Contains("\"cards\":1", ready, StringComparison.Ordinal);
    }

    // Test kind: collaboration test.
    [Fact]
    public void RepeatedReadySignalCapturesTheScreenshotOnlyOnce()
    {
        // Arrange
        using var temp = new TempEvidence();
        var options = BoardHostOptions.Parse(
            ["--ready-file", temp.ReadyFile, "--screenshot", temp.ScreenshotPath]);
        var harness = new Harness(options);
        harness.Controller.Attach();
        harness.Controller.Start();
        harness.Scheduler.RunPosted();

        // Act
        harness.Scheduler.RunPosted();

        // Assert
        Assert.Equal([temp.ScreenshotPath], harness.Surface.Screenshots);
        Assert.Single(harness.Surface.Views);
    }

    // Test kind: collaboration test.
    [Fact]
    public void PostedReadySignalStillWritesReadyWhenScreenshotCaptureFails()
    {
        // Arrange
        using var temp = new TempEvidence();
        var failure = new InvalidOperationException("capture failed");
        var options = BoardHostOptions.Parse(
            ["--ready-file", temp.ReadyFile, "--screenshot", temp.ScreenshotPath]);
        var harness = new Harness(options);
        harness.Surface.ScreenshotFailure = failure;
        harness.Controller.Attach();
        harness.Controller.Start();

        // Act
        Exception exception = Record.Exception(() => harness.Scheduler.RunPosted());

        // Assert
        Assert.Null(exception);
        Assert.Equal([temp.ScreenshotPath], harness.Surface.Screenshots);
        (string Message, Exception Error) report = Assert.Single(harness.Diagnostics.Reports);
        Assert.Contains("screenshot capture", report.Message, StringComparison.Ordinal);
        Assert.Same(failure, report.Error);
        Assert.True(File.Exists(temp.ReadyFile));
    }

    // Test kind: collaboration test.
    [Fact]
    public void PostedReadySignalRethrowsOutOfMemoryFromScreenshotCapture()
    {
        // Arrange
        using var temp = new TempEvidence();
        Exception failure = NewOutOfMemoryException("capture exhausted");
        var options = BoardHostOptions.Parse(
            ["--ready-file", temp.ReadyFile, "--screenshot", temp.ScreenshotPath]);
        var harness = new Harness(options);
        harness.Surface.ScreenshotFailure = failure;
        harness.Controller.Attach();
        harness.Controller.Start();

        // Act
        OutOfMemoryException thrown = Assert.Throws<OutOfMemoryException>(() => harness.Scheduler.RunPosted());

        // Assert
        Assert.Same(failure, thrown);
        Assert.Empty(harness.Diagnostics.Reports);
        Assert.False(File.Exists(temp.ReadyFile));
    }

    // Test kind: collaboration test.
    [Fact]
    public void PostedReadySignalReportsAnUnwritableReadyFileWithoutThrowing()
    {
        // Arrange
        using var temp = new TempEvidence();
        var readyFile = ReadyFileInsideARegularFile(temp);
        var harness = new Harness(BoardHostOptions.Parse(["--ready-file", readyFile]));
        harness.Controller.Attach();
        harness.Controller.Start();

        // Act
        Exception exception = Record.Exception(() => harness.Scheduler.RunPosted());

        // Assert
        Assert.Null(exception);
        (string Message, Exception Error) report = Assert.Single(harness.Diagnostics.Reports);
        Assert.Contains("ready file write", report.Message, StringComparison.Ordinal);
        Assert.True(report.Error is IOException or UnauthorizedAccessException);
        Assert.False(File.Exists(readyFile));
    }

    // Test kind: collaboration test.
    [Fact]
    public void RefreshTickReportsAnUnwritableReadyFileAndStillRendersTheChangedView()
    {
        // Arrange
        using var temp = new TempEvidence();
        var readyFile = ReadyFileInsideARegularFile(temp);
        var snapshots = new ScriptedSnapshotReadPort(Snapshot(), Snapshot(title: "Refreshed alpha"));
        var harness = new Harness(
            BoardHostOptions.Parse(["--ready-file", readyFile]),
            snapshots);
        harness.Controller.Attach();
        harness.Controller.Start();
        ManualTimer timer = Assert.Single(harness.Scheduler.Timers);

        // Act
        Exception exception = Record.Exception(timer.Tick);

        // Assert
        Assert.Null(exception);
        Assert.Equal(2, harness.Surface.Views.Count);
        Assert.Equal("Refreshed alpha", Assert.Single(harness.Surface.Views[^1].Columns[0].Cards).Title);
        (string Message, Exception Error) report = Assert.Single(harness.Diagnostics.Reports);
        Assert.Contains("ready file write", report.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test.
    [Fact]
    public void PostedReadySignalRethrowsOutOfMemoryFromReadyPayloadCreation()
    {
        // Arrange
        using var temp = new TempEvidence();
        Exception failure = NewOutOfMemoryException("ready payload exhausted");
        var harness = new Harness(
            BoardHostOptions.Parse(["--ready-file", temp.ReadyFile]),
            environment: new ThrowingEnvironment(failure));
        harness.Controller.Attach();
        harness.Controller.Start();

        // Act
        OutOfMemoryException thrown = Assert.Throws<OutOfMemoryException>(() => harness.Scheduler.RunPosted());

        // Assert
        Assert.Same(failure, thrown);
        Assert.Empty(harness.Diagnostics.Reports);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void SystemDiagnosticsWritesTheMessageAndErrorToItsWriter()
    {
        // Arrange
        var writer = new StringWriter();
        var diagnostics = new SystemBoardHostDiagnostics(writer);
        var failure = new InvalidOperationException("disk full");

        // Act
        diagnostics.Report("ready write", failure);

        // Assert
        Assert.Equal(
            $"board host: ready write: disk full{Environment.NewLine}",
            writer.ToString());
    }

    // Test kind: collaboration test.
    [Fact]
    public void RefreshTickWithUnchangedContentSkipsRenderingAndReadyWrites()
    {
        // Arrange
        using var temp = new TempEvidence();
        var snapshots = new ScriptedSnapshotReadPort(Snapshot(), Snapshot());
        var harness = new Harness(
            BoardHostOptions.Parse(["--ready-file", temp.ReadyFile]),
            snapshots);
        harness.Controller.Attach();
        harness.Controller.Start();
        harness.Scheduler.RunPosted();
        ManualTimer timer = Assert.Single(harness.Scheduler.Timers);
        var initialReady = File.ReadAllText(temp.ReadyFile);

        // Act
        timer.Tick();

        // Assert
        Assert.Equal(initialReady, File.ReadAllText(temp.ReadyFile));
        Assert.Single(harness.Surface.Views);
        Assert.Equal(2, snapshots.ReadCalls);
    }

    // Test kind: collaboration test.
    [Fact]
    public void RefreshTickWithChangedContentRendersAndUpdatesTheReadyPayload()
    {
        // Arrange
        using var temp = new TempEvidence();
        var snapshots = new ScriptedSnapshotReadPort(Snapshot(), Snapshot(includeTask: false));
        var harness = new Harness(
            BoardHostOptions.Parse(["--ready-file", temp.ReadyFile]),
            snapshots);
        harness.Controller.Attach();
        harness.Controller.Start();
        harness.Scheduler.RunPosted();
        ManualTimer timer = Assert.Single(harness.Scheduler.Timers);
        var initialReady = File.ReadAllText(temp.ReadyFile);

        // Act
        timer.Tick();

        // Assert
        Assert.Equal(2, harness.Surface.Views.Count);
        Assert.Empty(harness.Surface.Views[^1].Columns[0].Cards);
        var updated = File.ReadAllText(temp.ReadyFile);
        Assert.NotEqual(initialReady, updated);
        Assert.Contains("\"cards\":0", updated, StringComparison.Ordinal);
        Assert.Equal(2, snapshots.ReadCalls);
    }

    // Test kind: collaboration test.
    [Fact]
    public void StopHaltsTheRefreshTimer()
    {
        // Arrange
        var harness = new Harness(BoardHostOptions.Parse(["--ready-file", "unused.json"]));
        harness.Controller.Attach();
        harness.Controller.Start();
        ManualTimer timer = Assert.Single(harness.Scheduler.Timers);

        // Act
        harness.Controller.Stop();

        // Assert
        Assert.Equal(1, timer.HaltCalls);
    }

    // Test kind: collaboration test.
    [Fact]
    public void StopIsIdempotent()
    {
        // Arrange
        var harness = new Harness(BoardHostOptions.Parse([]));
        harness.Controller.Attach();
        harness.Controller.Start();
        harness.Controller.Stop();
        ManualTimer timer = Assert.Single(harness.Scheduler.Timers);

        // Act
        harness.Controller.Stop();

        // Assert
        Assert.Equal(1, timer.HaltCalls);
    }

    // Test kind: collaboration test.
    [Fact]
    public void PostedReadySignalAfterStopDoesNothing()
    {
        // Arrange
        using var temp = new TempEvidence();
        var options = BoardHostOptions.Parse(
            ["--ready-file", temp.ReadyFile, "--screenshot", temp.ScreenshotPath]);
        var harness = new Harness(options);
        harness.Controller.Attach();
        harness.Controller.Start();
        harness.Controller.Stop();

        // Act
        harness.Scheduler.RunPosted();

        // Assert
        Assert.Empty(harness.Surface.Screenshots);
        Assert.False(File.Exists(temp.ReadyFile));
    }

    // Test kind: collaboration test.
    [Fact]
    public void WiredChooseSortUpdatesTheSurfaceThroughTheClient()
    {
        // Arrange
        var harness = new Harness(BoardHostOptions.Parse([]));
        harness.Controller.Attach();

        // Act
        harness.Surface.LastActions.ChooseSort("doing", "priority");

        // Assert
        Assert.Equal(2, harness.Surface.Views.Count);
        Assert.Equal("Sort: Priority Desc ↓", harness.Surface.Views[^1].SortSummary);
    }

    // Test kind: collaboration test.
    [Fact]
    public void WiredFlipSortUpdatesTheSurfaceThroughTheClient()
    {
        // Arrange
        var harness = new Harness(BoardHostOptions.Parse([]));
        harness.Controller.Attach();

        // Act
        harness.Surface.LastActions.FlipSort("doing");

        // Assert
        Assert.Equal(2, harness.Surface.Views.Count);
        Assert.Equal("Sort: Last changed Asc ↑", harness.Surface.Views[^1].SortSummary);
    }

    // Test kind: collaboration test.
    [Fact]
    public void WiredToggleSyncUpdatesTheSurfaceThroughTheClient()
    {
        // Arrange
        var harness = new Harness(BoardHostOptions.Parse([]));
        harness.Controller.Attach();

        // Act
        harness.Surface.LastActions.ToggleSync();

        // Assert
        Assert.Equal(2, harness.Surface.Views.Count);
        Assert.Equal("Link sorts: off", harness.Surface.Views[^1].SyncLabel);
    }

    // Test kind: collaboration test.
    [Fact]
    public void WiredSetFilterUpdatesTheSurfaceThroughTheClient()
    {
        // Arrange
        var harness = new Harness(BoardHostOptions.Parse([]));
        harness.Controller.Attach();

        // Act
        harness.Surface.LastActions.SetFilter("alpha");

        // Assert
        Assert.Equal(2, harness.Surface.Views.Count);
        Assert.Equal("alpha", harness.Surface.Views[^1].FilterQuery);
    }

    // Test kind: collaboration test.
    [Fact]
    public void WiredClearFilterUpdatesTheSurfaceThroughTheClient()
    {
        // Arrange
        BoardClient client = LoadedClient();
        BoardView initial = client.SetFilter("alpha");
        var harness = new Harness(BoardHostOptions.Parse([]), client: client, initialView: initial);
        harness.Controller.Attach();

        // Act
        harness.Surface.LastActions.ClearFilter();

        // Assert
        Assert.Equal(2, harness.Surface.Views.Count);
        Assert.False(harness.Surface.Views[^1].HasFilter);
    }

    // Test kind: collaboration test.
    [Fact]
    public void WiredRefreshUpdatesTheSurfaceThroughTheClient()
    {
        // Arrange
        var snapshots = new ScriptedSnapshotReadPort(Snapshot(), Snapshot(title: "Refreshed alpha"));
        var harness = new Harness(BoardHostOptions.Parse([]), snapshots);
        harness.Controller.Attach();

        // Act
        harness.Surface.LastActions.Refresh();

        // Assert
        Assert.Equal(2, harness.Surface.Views.Count);
        Assert.Equal("Refreshed alpha", Assert.Single(harness.Surface.Views[^1].Columns[0].Cards).Title);
    }

    // Test kind: collaboration test.
    [Fact]
    public void WiredOpenDetailUpdatesTheSurfaceThroughTheClient()
    {
        // Arrange
        var details = new ScriptedDetailReadPort(Detail("sample-task-01", "Alpha detail"));
        var harness = new Harness(BoardHostOptions.Parse([]), details: details);
        harness.Controller.Attach();

        // Act
        harness.Surface.LastActions.OpenDetail("sample-task-01");

        // Assert
        Assert.Equal(2, harness.Surface.Views.Count);
        Assert.Equal("Alpha detail", harness.Surface.Views[^1].Detail!.Title);
    }

    // Test kind: collaboration test.
    [Fact]
    public void WiredCloseDetailUpdatesTheSurfaceThroughTheClient()
    {
        // Arrange
        var details = new ScriptedDetailReadPort(Detail("sample-task-01", "Alpha detail"));
        BoardClient client = LoadedClient(details: details);
        BoardView initial = client.OpenDetail("sample-task-01");
        var harness = new Harness(BoardHostOptions.Parse([]), client: client, initialView: initial);
        harness.Controller.Attach();

        // Act
        harness.Surface.LastActions.CloseDetail();

        // Assert
        Assert.Equal(2, harness.Surface.Views.Count);
        Assert.Null(harness.Surface.Views[^1].Detail);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void SystemEnvironmentReportsTheCurrentProcess()
    {
        // Arrange
        var environment = new SystemBoardHostEnvironment();

        // Act
        var processId = environment.ProcessId;

        // Assert
        Assert.Equal(Environment.ProcessId, processId);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void SystemEnvironmentReportsTheUtcClock()
    {
        // Arrange
        var environment = new SystemBoardHostEnvironment();
        DateTimeOffset before = DateTimeOffset.UtcNow;

        // Act
        DateTimeOffset now = environment.UtcNow;

        // Assert
        Assert.InRange(now, before, DateTimeOffset.UtcNow);
    }

    private static Exception NewOutOfMemoryException(string message) =>
        (OutOfMemoryException)Activator.CreateInstance(typeof(OutOfMemoryException), message)!;

    private static string ReadyFileInsideARegularFile(TempEvidence temp)
    {
        Directory.CreateDirectory(temp.DirectoryPath);
        var blocker = Path.Combine(temp.DirectoryPath, "blocker");
        File.WriteAllText(blocker, "not a directory");
        return Path.Combine(blocker, "ready.json");
    }

    private static BoardClient LoadedClient(
        ScriptedSnapshotReadPort? snapshots = null,
        ScriptedDetailReadPort? details = null)
    {
        var client = new BoardClient(
            snapshots ?? new ScriptedSnapshotReadPort(Snapshot()),
            details ?? new ScriptedDetailReadPort());
        _ = client.LoadInitial();
        return client;
    }

    private static BoardSnapshot Snapshot(string title = "Alpha task", bool includeTask = true) =>
        new(
            "/work/demo",
            "demo",
            "summary",
            [
                new BoardColumnSnapshot(
                    "doing",
                    "DOING",
                    includeTask
                        ? [
                            new BoardCardSnapshot(
                                "sample-task-01",
                                title,
                                "S",
                                "standard",
                                10,
                                0,
                                1,
                                [],
                                null,
                                false,
                                false,
                                "worker-a",
                                [],
                                "2026-01-01T08:00:00Z",
                                "2026-01-01T12:00:00Z",
                                null,
                                null),
                        ]
                        : []),
            ]);

    private static BoardTaskDetailSnapshot Detail(string id, string title) =>
        new(
            id,
            title,
            "doing",
            "S",
            "standard",
            10,
            null,
            "worker-a",
            null,
            "2026-01-01T08:00:00Z",
            "2026-01-01T12:00:00Z",
            null,
            null,
            null,
            null,
            null,
            [],
            0,
            null,
            string.Empty,
            string.Empty,
            string.Empty,
            [],
            [],
            [],
            [],
            [],
            [],
            null);

    private sealed class Harness
    {
        public Harness(
            BoardHostOptions options,
            ScriptedSnapshotReadPort? snapshots = null,
            ScriptedDetailReadPort? details = null,
            BoardClient? client = null,
            BoardView? initialView = null,
            IBoardHostEnvironment? environment = null)
        {
            BoardClient boardClient = client ?? new BoardClient(
                snapshots ?? new ScriptedSnapshotReadPort(Snapshot()),
                details ?? new ScriptedDetailReadPort());
            BoardView view = initialView ?? boardClient.LoadInitial();
            Surface = new RecordingSurface();
            Scheduler = new ManualScheduler();
            Diagnostics = new RecordingDiagnostics();
            Controller = new BoardHostController(
                boardClient,
                view,
                options,
                Surface,
                Scheduler,
                environment ?? new FixedEnvironment(),
                Diagnostics);
        }

        public RecordingSurface Surface { get; }

        public ManualScheduler Scheduler { get; }

        public RecordingDiagnostics Diagnostics { get; }

        public BoardHostController Controller { get; }
    }

    private sealed class FixedEnvironment : IBoardHostEnvironment
    {
        public int ProcessId => 4242;

        public DateTimeOffset UtcNow => DateTimeOffset.UnixEpoch;
    }

    private sealed class ThrowingEnvironment(Exception processIdFailure) : IBoardHostEnvironment
    {
        public int ProcessId => throw processIdFailure;

        public DateTimeOffset UtcNow => DateTimeOffset.UnixEpoch;
    }

    private sealed class RecordingDiagnostics : IBoardHostDiagnostics
    {
        public List<(string Message, Exception Error)> Reports { get; } = [];

        public void Report(string message, Exception exception) => Reports.Add((message, exception));
    }

    private sealed class RecordingSurface : IBoardHostSurface
    {
        public List<string> Titles { get; } = [];

        public List<BoardView> Views { get; } = [];

        public List<BoardViewActions> Actions { get; } = [];

        public List<string> Screenshots { get; } = [];

        public Exception? ScreenshotFailure { get; set; }

        public int CloseCalls { get; private set; }

        public BoardViewActions LastActions => Actions[^1];

        public void SetTitle(string title) => Titles.Add(title);

        public void ShowView(BoardView view, BoardViewActions actions)
        {
            Views.Add(view);
            Actions.Add(actions);
        }

        public void CaptureScreenshot(string path)
        {
            Screenshots.Add(path);
            if (ScreenshotFailure is { } failure)
            {
                throw failure;
            }
        }

        public void Close() => CloseCalls++;
    }

    private sealed class ManualScheduler : IBoardHostScheduler
    {
        public List<ManualTimer> Timers { get; } = [];

        public List<Action> Posted { get; } = [];

        public List<(TimeSpan Delay, Action Action)> Delayed { get; } = [];

        public IBoardHostTimer Schedule(TimeSpan interval, Action tick)
        {
            var timer = new ManualTimer(interval, tick);
            Timers.Add(timer);
            return timer;
        }

        public void Post(Action action) => Posted.Add(action);

        public void RunOnce(TimeSpan delay, Action action) => Delayed.Add((delay, action));

        public void RunPosted()
        {
            foreach (Action action in Posted.ToArray())
            {
                action();
            }
        }
    }

    private sealed class ManualTimer(TimeSpan interval, Action tick) : IBoardHostTimer
    {
        public TimeSpan Interval { get; } = interval;

        public int StartCalls { get; private set; }

        public int HaltCalls { get; private set; }

        public void Tick() => tick();

        public void Start() => StartCalls++;

        public void Halt() => HaltCalls++;
    }

    private sealed class ScriptedSnapshotReadPort(params object[] responses) : IBoardSnapshotReadPort
    {
        private readonly Queue<object> queue = new(responses);

        public int ReadCalls { get; private set; }

        public BoardSnapshot Read()
        {
            ReadCalls++;
            var response = queue.Dequeue();
            return response is Exception exception
                ? throw exception
                : (BoardSnapshot)response;
        }
    }

    private sealed class ScriptedDetailReadPort(params object[] responses) : IBoardTaskDetailReadPort
    {
        private readonly Queue<object> queue = new(responses);

        public BoardTaskDetailSnapshot Read(string taskId)
        {
            var response = queue.Dequeue();
            return response is Exception exception
                ? throw exception
                : (BoardTaskDetailSnapshot)response;
        }
    }

    private sealed class TempEvidence : IDisposable
    {
        public TempEvidence()
        {
            DirectoryPath = Path.Combine(
                Path.GetTempPath(),
                "board-controller-test-" + Guid.NewGuid().ToString("N"));
            ReadyFile = Path.Combine(DirectoryPath, "ready.json");
            ScreenshotPath = Path.Combine(DirectoryPath, "board.png");
        }

        public string DirectoryPath { get; }

        public string ReadyFile { get; }

        public string ScreenshotPath { get; }

        public void Dispose()
        {
            if (Directory.Exists(DirectoryPath))
            {
                Directory.Delete(DirectoryPath, recursive: true);
            }
        }
    }
}
