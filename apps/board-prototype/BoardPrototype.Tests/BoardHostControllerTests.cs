using System.Globalization;
using BoardPrototype.Core;
using OcFleet.Core;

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
        ManualTimer timer = harness.Scheduler.Timers[0];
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
        ManualTimer timer = harness.Scheduler.Timers[0];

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
        ManualTimer timer = harness.Scheduler.Timers[0];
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
        ManualTimer timer = harness.Scheduler.Timers[0];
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
    public void RefreshTickAcrossAMinuteBoundaryUpdatesStatusWithoutRewritingReady()
    {
        // Arrange
        using var temp = new TempEvidence();
        var environment = new MutableEnvironment
        {
            UtcNow = DateTimeOffset.Parse("2026-01-01T12:00:00Z", CultureInfo.InvariantCulture),
        };
        var snapshots = new ScriptedSnapshotReadPort(Snapshot(), Snapshot());
        var harness = new Harness(
            BoardHostOptions.Parse(["--ready-file", temp.ReadyFile]),
            snapshots,
            environment: environment);
        using var status = NewStatusItemPort();
        harness.Controller.Attach();
        harness.Controller.AttachStatusItem(
            status,
            new ScriptedPauseReadPort(new LoopPauseState(), new LoopPauseState()),
            new RecordingWindowPort());
        harness.Controller.Start();
        harness.Scheduler.RunPosted();
        string initialReady = File.ReadAllText(temp.ReadyFile);
        environment.UtcNow = DateTimeOffset.Parse("2026-01-01T12:01:00Z", CultureInfo.InvariantCulture);
        ManualTimer timer = harness.Scheduler.Timers[0];

        // Act
        timer.Tick();

        // Assert
        Assert.Equal(2, status.Views.Count);
        Assert.Equal(
            $"Updated {environment.UtcNow.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture)}",
            status.Views[^1].UpdatedLabel);
        Assert.Equal(initialReady, File.ReadAllText(temp.ReadyFile));
    }

    // Test kind: collaboration test.
    [Fact]
    public void ApplyInitialReadUsesTheLatestFilterState()
    {
        // Arrange
        var snapshots = new ScriptedSnapshotReadPort(StatusSnapshot());
        var client = new BoardClient(snapshots, new ScriptedDetailReadPort());
        var harness = new Harness(
            BoardHostOptions.Parse([]),
            client: client,
            initialView: PlaceholderView());
        harness.Controller.Attach();
        _ = client.TryLoadInitial();
        BoardView stale = client.SetFilter(null);
        _ = client.SetFilter("Alpha");

        // Act
        bool applied = harness.Controller.ApplyInitialRead(stale);

        // Assert
        Assert.True(applied);
        Assert.Equal("Alpha", harness.Surface.Views[^1].FilterQuery);
        Assert.True(harness.Surface.Views[^1].HasFilter);
    }

    // Test kind: collaboration test.
    [Fact]
    public void StopHaltsTheRefreshTimer()
    {
        // Arrange
        var harness = new Harness(BoardHostOptions.Parse(["--ready-file", "unused.json"]));
        harness.Controller.Attach();
        harness.Controller.Start();
        ManualTimer timer = harness.Scheduler.Timers[0];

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
        ManualTimer timer = harness.Scheduler.Timers[0];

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

    // Test kind: collaboration test.
    [Fact]
    public void RefreshWithChangedPauseMarkerUpdatesTheStatusItem()
    {
        // Arrange
        using var temp = new TempEvidence();
        var snapshots = new ScriptedSnapshotReadPort(Snapshot(), Snapshot());
        var pause = new ScriptedPauseReadPort(new LoopPauseState(), new LoopPauseState { Paused = true });
        using var status = NewStatusItemPort();
        var window = new RecordingWindowPort();
        var harness = new Harness(
            BoardHostOptions.Parse(["--ready-file", temp.ReadyFile]),
            snapshots);
        harness.Controller.Attach();
        harness.Controller.AttachStatusItem(status, pause, window);
        harness.Controller.Start();
        harness.Scheduler.RunPosted();
        var initialReady = File.ReadAllText(temp.ReadyFile);
        ManualTimer timer = harness.Scheduler.Timers[0];

        // Act
        timer.Tick();

        // Assert
        Assert.Equal(2, status.Views.Count);
        Assert.Equal(BoardStatusItemState.Running, status.Views[0].State);
        Assert.Equal(BoardStatusItemState.Paused, status.Views[1].State);
        Assert.Equal("Fleet status: Paused. Opens Fleet popover.", status.Views[1].AccessibleLabel);
        Assert.Single(harness.Surface.Views);
        Assert.Equal(2, snapshots.ReadCalls);
        Assert.Equal(2, pause.ReadCalls);
        var updated = File.ReadAllText(temp.ReadyFile);
        Assert.NotEqual(initialReady, updated);
        Assert.Contains("\"status\":\"paused\"", updated, StringComparison.Ordinal);
    }

    // Test kind: collaboration test.
    [Fact]
    public void AttachStatusItemPublishesUnfilteredRunningCountsForAFilteredView()
    {
        // Arrange
        var snapshots = new ScriptedSnapshotReadPort(StatusSnapshot());
        var client = new BoardClient(snapshots, new ScriptedDetailReadPort());
        _ = client.LoadInitial();
        BoardView filtered = client.SetFilter("Alpha");
        var harness = new Harness(
            BoardHostOptions.Parse([]),
            client: client,
            initialView: filtered);
        using var status = NewStatusItemPort();
        var pause = new ScriptedPauseReadPort(new LoopPauseState());

        // Act
        harness.Controller.AttachStatusItem(status, pause, new RecordingWindowPort());

        // Assert
        Assert.True(harness.Controller.StatusItemInstalled);
        BoardStatusItemView shown = Assert.Single(status.Views);
        Assert.Equal(BoardStatusItemState.Running, shown.State);
        Assert.Equal(new BoardStatusCounts(3, 2, 2, 1), shown.Counts);
        Assert.Equal(
            "Fleet status: Running. 3 ready, 2 in progress, 2 in review, 1 blocked. Opens Fleet popover.",
            shown.AccessibleLabel);
    }

    // Test kind: collaboration test.
    [Fact]
    public void StatusOpenActionShowsTheBoardThroughTheWindowPort()
    {
        // Arrange
        var snapshots = new ScriptedSnapshotReadPort(StatusSnapshot());
        var harness = new Harness(BoardHostOptions.Parse([]), snapshots);
        using var status = NewStatusItemPort();
        var window = new RecordingWindowPort();
        harness.Controller.Attach();
        harness.Controller.AttachStatusItem(status, new ScriptedPauseReadPort(new LoopPauseState()), window);

        // Act
        status.Raise(BoardStatusAction.OpenBoard);

        // Assert
        Assert.Equal(1, window.OpenCalls);
        Assert.Equal(1, snapshots.ReadCalls);
        Assert.Single(harness.Surface.Views);
    }

    // Test kind: collaboration test.
    [Fact]
    public void StatusRefreshActionReadsTheBoardAndKeepsTheCurrentFilter()
    {
        // Arrange
        var snapshots = new ScriptedSnapshotReadPort(Snapshot(), Snapshot("Alpha refreshed"));
        var client = new BoardClient(snapshots, new ScriptedDetailReadPort());
        _ = client.LoadInitial();
        BoardView filtered = client.SetFilter("Alpha");
        var harness = new Harness(
            BoardHostOptions.Parse([]),
            client: client,
            initialView: filtered);
        using var status = NewStatusItemPort();
        var window = new RecordingWindowPort();
        harness.Controller.Attach();
        harness.Controller.AttachStatusItem(
            status,
            new ScriptedPauseReadPort(new LoopPauseState(), new LoopPauseState()),
            window);

        // Act
        status.Raise(BoardStatusAction.Refresh);

        // Assert
        Assert.Equal(2, snapshots.ReadCalls);
        Assert.Equal(2, harness.Surface.Views.Count);
        Assert.Equal("Alpha refreshed", Assert.Single(harness.Surface.Views[^1].Columns[0].Cards).Title);
        Assert.Equal("Alpha", harness.Surface.Views[^1].FilterQuery);
        Assert.Equal(0, window.OpenCalls);
    }

    // Test kind: collaboration test.
    [Fact]
    public void StatusRefreshActionRecoversTheIndicatorFromErrorToRunning()
    {
        // Arrange
        using var temp = new TempEvidence();
        var snapshots = new ScriptedSnapshotReadPort(
            new InvalidOperationException("database locked"),
            StatusSnapshot());
        var client = new BoardClient(snapshots, new ScriptedDetailReadPort());
        _ = client.TryLoadInitial();
        var harness = new Harness(
            BoardHostOptions.Parse(["--ready-file", temp.ReadyFile]),
            client: client,
            initialView: PlaceholderView());
        using var status = NewStatusItemPort();
        harness.Controller.Attach();
        harness.Controller.AttachStatusItem(
            status,
            new ScriptedPauseReadPort(new LoopPauseState(), new LoopPauseState()),
            new RecordingWindowPort());
        harness.Controller.Start();
        ManualTimer timer = harness.Scheduler.Timers[0];

        // Act
        timer.Tick();

        // Assert
        Assert.Equal(BoardStatusItemState.Running, status.Views[^1].State);
        Assert.Equal(new BoardStatusCounts(3, 2, 2, 1), status.Views[^1].Counts);
        Assert.Equal(2, snapshots.ReadCalls);
        Assert.Contains("\"status\":\"running\"", File.ReadAllText(temp.ReadyFile), StringComparison.Ordinal);
    }

    // Test kind: collaboration test.
    [Fact]
    public void TimerTickWithNoSnapshotAndAFailingReadKeepsTheRetryableErrorState()
    {
        // Arrange
        var snapshots = new ScriptedSnapshotReadPort(
            new InvalidOperationException("database locked"),
            new InvalidOperationException("still locked"));
        var client = new BoardClient(snapshots, new ScriptedDetailReadPort());
        _ = client.TryLoadInitial();
        var harness = new Harness(
            BoardHostOptions.Parse([]),
            client: client,
            initialView: PlaceholderView());
        using var status = NewStatusItemPort();
        harness.Controller.Attach();
        harness.Controller.AttachStatusItem(
            status,
            new ScriptedPauseReadPort(new LoopPauseState(), new LoopPauseState()),
            new RecordingWindowPort());
        harness.Controller.Start();
        ManualTimer timer = harness.Scheduler.Timers[0];

        // Act
        Exception? failure = Record.Exception(timer.Tick);

        // Assert
        Assert.Null(failure);
        Assert.Equal(BoardStatusItemState.Error, status.Views[^1].State);
        Assert.Null(status.Views[^1].Counts);
        Assert.Equal("Retry", status.Views[^1].RefreshLabel);
        Assert.Equal(2, snapshots.ReadCalls);
        Assert.Equal("Board read failed", harness.Surface.Views[^1].StatusLine);
    }

    // Test kind: collaboration test.
    [Fact]
    public void StatusRefreshActionAfterAnInitialFailureRecoversTheBoard()
    {
        // Arrange
        var snapshots = new ScriptedSnapshotReadPort(
            new InvalidOperationException("database locked"),
            StatusSnapshot());
        var client = new BoardClient(snapshots, new ScriptedDetailReadPort());
        _ = client.TryLoadInitial();
        var harness = new Harness(
            BoardHostOptions.Parse([]),
            client: client,
            initialView: PlaceholderView());
        using var status = NewStatusItemPort();
        harness.Controller.Attach();
        harness.Controller.AttachStatusItem(
            status,
            new ScriptedPauseReadPort(new LoopPauseState(), new LoopPauseState()),
            new RecordingWindowPort());

        // Act
        status.Raise(BoardStatusAction.Refresh);

        // Assert
        Assert.Equal(BoardStatusItemState.Running, status.Views[^1].State);
        Assert.Equal(9, harness.Surface.Views[^1].Columns.Sum(column => column.Count));
        Assert.Equal(2, snapshots.ReadCalls);
    }

    // Test kind: collaboration test.
    [Fact]
    public void PauseReadFailureKeepsTheBoardStatusAndReportsTheFailure()
    {
        // Arrange
        var snapshots = new ScriptedSnapshotReadPort(StatusSnapshot());
        var client = new BoardClient(snapshots, new ScriptedDetailReadPort());
        BoardView loaded = client.LoadInitial();
        var harness = new Harness(
            BoardHostOptions.Parse([]),
            client: client,
            initialView: loaded);
        using var status = NewStatusItemPort();

        // Act
        harness.Controller.AttachStatusItem(
            status,
            new ScriptedPauseReadPort(new InvalidOperationException("pause marker denied")),
            new RecordingWindowPort());

        // Assert
        BoardStatusItemView shown = Assert.Single(status.Views);
        Assert.Equal(BoardStatusItemState.Running, shown.State);
        Assert.Equal(new BoardStatusCounts(3, 2, 2, 1), shown.Counts);
        Assert.Contains("Pause state unavailable", shown.Detail, StringComparison.Ordinal);
        (string Message, Exception Error) report = Assert.Single(harness.Diagnostics.Reports);
        Assert.Contains("pause state read failed", report.Message, StringComparison.Ordinal);
        Assert.IsType<InvalidOperationException>(report.Error);
    }

    // Test kind: collaboration test.
    [Fact]
    public void PauseReadRecoveryPublishesThePausedStatusOnTheNextRefresh()
    {
        // Arrange
        var snapshots = new ScriptedSnapshotReadPort(StatusSnapshot(), StatusSnapshot());
        var client = new BoardClient(snapshots, new ScriptedDetailReadPort());
        BoardView loaded = client.LoadInitial();
        var harness = new Harness(
            BoardHostOptions.Parse([]),
            client: client,
            initialView: loaded);
        using var status = NewStatusItemPort();
        harness.Controller.Attach();
        harness.Controller.AttachStatusItem(
            status,
            new ScriptedPauseReadPort(
                new InvalidOperationException("pause marker denied"),
                new LoopPauseState { Paused = true }),
            new RecordingWindowPort());
        harness.Controller.Start();

        // Act
        status.Raise(BoardStatusAction.Refresh);

        // Assert
        Assert.Equal(BoardStatusItemState.Paused, status.Views[^1].State);
        Assert.DoesNotContain("Pause state unavailable", status.Views[^1].Detail, StringComparison.Ordinal);
        Assert.Single(harness.Diagnostics.Reports);
    }

    // Test kind: collaboration test.
    [Fact]
    public void OpenDetailActionBeforeTheSnapshotExistsIsDisabled()
    {
        // Arrange
        var snapshots = new ScriptedSnapshotReadPort();
        var details = new ScriptedDetailReadPort();
        var client = new BoardClient(snapshots, details);
        var harness = new Harness(
            BoardHostOptions.Parse([]),
            client: client,
            initialView: PlaceholderView());
        harness.Controller.Attach();

        // Act
        harness.Surface.LastActions.OpenDetail("sample-task-01");

        // Assert
        Assert.Empty(details.TaskIds);
        Assert.Single(harness.Surface.Views);
    }

    // Test kind: collaboration test.
    [Fact]
    public void NoWorkspaceWindowRefreshActionKeepsTheNoFleetView()
    {
        // Arrange
        var snapshots = new ScriptedSnapshotReadPort();
        var client = new BoardClient(snapshots, new ScriptedDetailReadPort());
        var harness = new Harness(
            BoardHostOptions.Parse([]),
            client: client,
            initialView: PlaceholderView());
        harness.Controller.WorkspaceOpen = false;
        harness.Controller.Attach();

        // Act
        harness.Surface.LastActions.Refresh();

        // Assert
        Assert.Equal(0, snapshots.ReadCalls);
        Assert.Single(harness.Surface.Views);
    }

    // Test kind: collaboration test.
    [Fact]
    public void NoWorkspaceStartSkipsTheRefreshTimer()
    {
        // Arrange
        var harness = new Harness(
            BoardHostOptions.Parse([]),
            initialView: PlaceholderView());
        harness.Controller.WorkspaceOpen = false;

        // Act
        harness.Controller.Start();

        // Assert
        Assert.Empty(harness.Scheduler.Timers);
        Assert.Single(harness.Scheduler.Posted);
    }

    // Test kind: collaboration test.
    [Fact]
    public void NoWorkspaceFilterActionKeepsTheNoFleetView()
    {
        // Arrange
        var snapshots = new ScriptedSnapshotReadPort();
        var client = new BoardClient(snapshots, new ScriptedDetailReadPort());
        var harness = new Harness(
            BoardHostOptions.Parse([]),
            client: client,
            initialView: PlaceholderView());
        harness.Controller.WorkspaceOpen = false;
        harness.Controller.Attach();

        // Act
        harness.Surface.LastActions.SetFilter("alpha");

        // Assert
        Assert.Equal(0, snapshots.ReadCalls);
        Assert.Single(harness.Surface.Views);
    }

    // Test kind: collaboration test.
    [Fact]
    public void NoWorkspaceRefreshActionKeepsTheNoFleetView()
    {
        // Arrange
        var snapshots = new ScriptedSnapshotReadPort();
        var client = new BoardClient(snapshots, new ScriptedDetailReadPort());
        var harness = new Harness(
            BoardHostOptions.Parse([]),
            client: client,
            initialView: PlaceholderView());
        harness.Controller.WorkspaceOpen = false;
        harness.Controller.Attach();
        using var status = NewStatusItemPort();
        harness.Controller.AttachStatusItem(
            status,
            new ScriptedPauseReadPort(new LoopPauseState()),
            new RecordingWindowPort());

        // Act
        status.Raise(BoardStatusAction.Refresh);

        // Assert
        Assert.Equal(0, snapshots.ReadCalls);
        Assert.Single(harness.Surface.Views);
    }

    // Test kind: collaboration test.
    [Fact]
    public void StatusBeforeFirstReadPublishesLoadingWithNoLastGoodTime()
    {
        // Arrange
        var snapshots = new ScriptedSnapshotReadPort(StatusSnapshot());
        var client = new BoardClient(snapshots, new ScriptedDetailReadPort());
        var harness = new Harness(
            BoardHostOptions.Parse([]),
            client: client,
            initialView: PlaceholderView());
        using var status = NewStatusItemPort();
        harness.Controller.AttachStatusItem(
            status,
            new ScriptedPauseReadPort(new LoopPauseState()),
            new RecordingWindowPort());

        // Act
        BoardStatusItemView shown = Assert.Single(status.Views);

        // Assert
        Assert.Equal(BoardStatusItemState.Loading, shown.State);
        Assert.Equal("Reading board…", shown.UpdatedLabel);
        Assert.False(shown.RefreshEnabled);
        Assert.True(shown.RefreshBusy);
        Assert.Equal(0, snapshots.ReadCalls);
    }

    // Test kind: collaboration test.
    [Fact]
    public void ApplyInitialReadPublishesRunningAndStampsTheLastGoodTime()
    {
        // Arrange
        var snapshots = new ScriptedSnapshotReadPort(StatusSnapshot());
        var client = new BoardClient(snapshots, new ScriptedDetailReadPort());
        var harness = new Harness(
            BoardHostOptions.Parse([]),
            client: client,
            initialView: PlaceholderView());
        using var status = NewStatusItemPort();
        harness.Controller.Attach();
        harness.Controller.AttachStatusItem(
            status,
            new ScriptedPauseReadPort(new LoopPauseState(), new LoopPauseState()),
            new RecordingWindowPort());

        // Act
        bool applied = ApplyInitialReadFromClient(harness.Controller, client);

        // Assert
        Assert.True(applied);
        Assert.Equal(2, status.Views.Count);
        BoardStatusItemView shown = status.Views[^1];
        Assert.Equal(BoardStatusItemState.Running, shown.State);
        Assert.Equal(
            $"Updated {DateTimeOffset.UnixEpoch.ToLocalTime():HH:mm}",
            shown.UpdatedLabel);
        Assert.Equal(2, harness.Surface.Views.Count);
    }

    // Test kind: collaboration test.
    [Fact]
    public void ApplyInitialReadFailurePublishesErrorWithoutSnapshot()
    {
        // Arrange
        var snapshots = new ScriptedSnapshotReadPort(new InvalidOperationException("database locked"));
        var client = new BoardClient(snapshots, new ScriptedDetailReadPort());
        var harness = new Harness(
            BoardHostOptions.Parse([]),
            client: client,
            initialView: PlaceholderView());
        using var status = NewStatusItemPort();
        harness.Controller.AttachStatusItem(
            status,
            new ScriptedPauseReadPort(new LoopPauseState(), new LoopPauseState()),
            new RecordingWindowPort());
        BoardView errorView = PlaceholderView() with { StatusLine = "Board read failed", Error = "database locked" };

        // Act
        bool applied = ApplyInitialReadFromClient(harness.Controller, client, errorView);

        // Assert
        Assert.True(applied);
        BoardStatusItemView shown = status.Views[^1];
        Assert.Equal(BoardStatusItemState.Error, shown.State);
        Assert.Null(shown.Counts);
        Assert.Equal("No snapshot", shown.UpdatedLabel);
        Assert.Equal("Board read failed", shown.NoticeTitle);
        Assert.Equal("board read failed: database locked", client.Error);
    }

    // Test kind: collaboration test.
    [Fact]
    public void ApplyInitialReadAfterStopIsIgnored()
    {
        // Arrange
        var harness = new Harness(BoardHostOptions.Parse([]));
        harness.Controller.Attach();
        harness.Controller.Stop();
        int views = harness.Surface.Views.Count;

        // Act
        bool applied = harness.Controller.ApplyInitialRead(harness.Surface.Views[^1]);

        // Assert
        Assert.False(applied);
        Assert.Equal(views, harness.Surface.Views.Count);
    }

    // Test kind: collaboration test.
    [Fact]
    public void NoFleetWorkspacePublishesNeutralNoFleetOpenStatus()
    {
        // Arrange
        var harness = new Harness(BoardHostOptions.Parse([]));
        harness.Controller.WorkspaceRoot = "/work/demo";
        harness.Controller.WorkspaceOpen = false;
        using var status = NewStatusItemPort();

        // Act
        harness.Controller.AttachStatusItem(
            status,
            new ScriptedPauseReadPort(new LoopPauseState()),
            new RecordingWindowPort());

        // Assert
        BoardStatusItemView shown = Assert.Single(status.Views);
        Assert.Equal(BoardStatusItemState.NoFleetOpen, shown.State);
        Assert.Equal("First launch", shown.UpdatedLabel);
        Assert.Equal("No Fleet open", shown.StatusLabel);
        Assert.Null(shown.Counts);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void TryLoadInitialReturnsFalseForFailureAndPreservesTheLastSnapshot()
    {
        // Arrange
        var snapshots = new ScriptedSnapshotReadPort(
            StatusSnapshot(),
            new InvalidOperationException("database locked"));
        var client = new BoardClient(snapshots, new ScriptedDetailReadPort());
        _ = client.LoadInitial();

        // Act
        bool loaded = client.TryLoadInitial();

        // Assert
        Assert.False(loaded);
        Assert.NotNull(client.Snapshot);
        Assert.Equal("board read failed: database locked", client.Error);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void TryLoadInitialClearsAPreviousFailure()
    {
        // Arrange
        var snapshots = new ScriptedSnapshotReadPort(
            new InvalidOperationException("database locked"),
            StatusSnapshot());
        var client = new BoardClient(snapshots, new ScriptedDetailReadPort());
        _ = client.TryLoadInitial();

        // Act
        bool loaded = client.TryLoadInitial();

        // Assert
        Assert.True(loaded);
        Assert.NotNull(client.Snapshot);
        Assert.Null(client.Error);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void TryLoadInitialPropagatesOutOfMemory()
    {
        // Arrange
        var client = new BoardClient(
            new ScriptedSnapshotReadPort(NewOutOfMemoryException("out of memory")),
            new ScriptedDetailReadPort());

        // Act
        Exception failure = Assert.Throws<OutOfMemoryException>(() => client.TryLoadInitial());

        // Assert
        Assert.Contains("out of memory", failure.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test.
    [Fact]
    public void StatusInstallFailureDoesNotPublishOrMarkInstalled()
    {
        // Arrange
        var harness = new Harness(BoardHostOptions.Parse([]));
        using var status = NewStatusItemPort(false);
        var pause = new ScriptedPauseReadPort(new LoopPauseState());

        // Act
        harness.Controller.AttachStatusItem(status, pause, new RecordingWindowPort());

        // Assert
        Assert.False(harness.Controller.StatusItemInstalled);
        Assert.Empty(status.Views);
        Assert.Equal(0, pause.ReadCalls);
    }

    // Test kind: collaboration test.
    [Fact]
    public void StopDisposesTheStatusItem()
    {
        // Arrange
        var harness = new Harness(BoardHostOptions.Parse([]));
        using var status = NewStatusItemPort();
        harness.Controller.Attach();
        harness.Controller.AttachStatusItem(
            status,
            new ScriptedPauseReadPort(new LoopPauseState()),
            new RecordingWindowPort());

        // Act
        harness.Controller.Stop();

        // Assert
        Assert.Equal(1, status.DisposeCalls);
        Assert.False(status.IsInstalled);
    }

    // Test kind: collaboration test.
    [Fact]
    public void UnknownStatusActionIsRejected()
    {
        // Arrange
        var harness = new Harness(BoardHostOptions.Parse([]));
        using var status = NewStatusItemPort();
        harness.Controller.Attach();
        harness.Controller.AttachStatusItem(
            status,
            new ScriptedPauseReadPort(new LoopPauseState()),
            new RecordingWindowPort());

        // Act
        ArgumentOutOfRangeException thrown = Assert.Throws<ArgumentOutOfRangeException>(
            () => status.Raise((BoardStatusAction)99));

        // Assert
        Assert.Equal("action", thrown.ParamName);
    }

    // Test kind: collaboration test.
    [Fact]
    public void PostedReadySignalIncludesTheAttachedStatusSummary()
    {
        // Arrange
        using var temp = new TempEvidence();
        var harness = new Harness(
            BoardHostOptions.Parse(["--ready-file", temp.ReadyFile]),
            new ScriptedSnapshotReadPort(StatusSnapshot()));
        using var status = NewStatusItemPort();
        harness.Controller.Attach();
        harness.Controller.AttachStatusItem(
            status,
            new ScriptedPauseReadPort(new LoopPauseState()),
            new RecordingWindowPort());
        harness.Controller.Start();

        // Act
        harness.Scheduler.RunPosted();

        // Assert
        Assert.Contains("\"status\":\"running\"", File.ReadAllText(temp.ReadyFile), StringComparison.Ordinal);
        Assert.Contains("\"ready\":3", File.ReadAllText(temp.ReadyFile), StringComparison.Ordinal);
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

    private static BoardSnapshot StatusSnapshot(string title = "Alpha task")
    {
        static BoardCardSnapshot StatusCard(string id, string cardTitle) => new(
            id,
            cardTitle,
            "S",
            "standard",
            10,
            0,
            1,
            [],
            null,
            false,
            false,
            null,
            [],
            "2026-01-01T08:00:00Z",
            "2026-01-01T12:00:00Z",
            null,
            null);

        return new BoardSnapshot(
            "/work/demo",
            "demo",
            "summary",
            [
                new BoardColumnSnapshot("ready", "READY", [StatusCard("ready-1", title), StatusCard("ready-2", "Second ready"), StatusCard("ready-3", "Third ready")]),
                new BoardColumnSnapshot("doing", "DOING", [StatusCard("doing-1", title), StatusCard("doing-2", "Second doing")]),
                new BoardColumnSnapshot("review", "REVIEW", [StatusCard("review-1", title), StatusCard("review-2", "Second review")]),
                new BoardColumnSnapshot("blocked", "BLOCKED", [StatusCard("blocked-1", title)]),
                new BoardColumnSnapshot("done", "DONE", [StatusCard("done-1", "Done task")]),
            ]);
    }

    private static bool ApplyInitialReadFromClient(
        BoardHostController controller,
        BoardClient client,
        BoardView? view = null)
    {
        bool loaded = client.TryLoadInitial();
        return controller.ApplyInitialRead(view ?? (loaded ? client.SetFilter(null) : PlaceholderView()));
    }

    private static BoardView PlaceholderView() => new(
        "Fleet board — demo",
        "demo",
        "Reading board…",
        "Read-only board snapshot",
        "Sort: Default order",
        "Link sorts: on",
        true,
        string.Empty,
        false,
        null,
        [],
        null);

    private static RecordingStatusItemPort NewStatusItemPort(bool installResult = true) =>
        new() { InstallResult = installResult };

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

    private sealed class MutableEnvironment : IBoardHostEnvironment
    {
        public int ProcessId => 4242;

        public DateTimeOffset UtcNow { get; set; } = DateTimeOffset.UnixEpoch;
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

        public List<string> TaskIds { get; } = [];

        public BoardTaskDetailSnapshot Read(string taskId)
        {
            TaskIds.Add(taskId);
            var response = queue.Dequeue();
            return response is Exception exception
                ? throw exception
                : (BoardTaskDetailSnapshot)response;
        }
    }

    private sealed class RecordingStatusItemPort : IStatusItemPort
    {
        public bool InstallResult { get; set; } = true;

        public bool IsInstalled { get; private set; }

        public bool TryInstallCalls { get; private set; }

        public List<BoardStatusItemView> Views { get; } = [];

        public int DisposeCalls { get; private set; }

        private Action<BoardStatusAction>? onAction;

        public bool TryInstall(Action<BoardStatusAction> onAction)
        {
            TryInstallCalls = true;
            if (!InstallResult)
            {
                return false;
            }

            this.onAction = onAction;
            IsInstalled = true;
            return true;
        }

        public void Show(BoardStatusItemView view)
        {
            if (!IsInstalled)
            {
                throw new InvalidOperationException("status item is not installed");
            }

            Views.Add(view);
        }

        public void Dispose()
        {
            DisposeCalls++;
            IsInstalled = false;
        }

        public void Raise(BoardStatusAction action) => onAction!(action);
    }

    private sealed class RecordingWindowPort : IBoardHostWindowPort
    {
        public int OpenCalls { get; private set; }

        public void OpenBoard() => OpenCalls++;
    }

    private sealed class ScriptedPauseReadPort(params object[] responses) : ILoopPauseReadPort
    {
        private readonly Queue<object> queue = new(responses);

        public int ReadCalls { get; private set; }

        public LoopPauseState Read()
        {
            ReadCalls++;
            object response = queue.Dequeue();
            return response is Exception exception
                ? throw exception
                : (LoopPauseState)response;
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
