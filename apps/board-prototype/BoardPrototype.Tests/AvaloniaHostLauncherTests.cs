using System.Reflection;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Headless;
using Avalonia.Threading;
using BoardPrototype.Core;
using BoardPrototype.Desktop;
using OcFleet.Core;

namespace BoardPrototype.Tests;

/// <summary>
/// Collaboration and launch-wiring tests for the native desktop launcher. A
/// recording desktop starter observes the composed builder, arguments, and
/// callback and returns a chosen exit code, so the launch composition is
/// verified without entering the Avalonia native message loop.
/// </summary>
public sealed class AvaloniaHostLauncherTests
{
    private static readonly HeadlessUnitTestSession Session =
        (HeadlessUnitTestSession)typeof(AvaloniaBoardViewAdapterRenderTests)
            .GetField("Session", BindingFlags.NonPublic | BindingFlags.Static)!
            .GetValue(null)!;
    // Test kind: collaboration test.
    [Fact]
    public void LaunchPassesTheComposedBuilderArgsAndNullCallbackToTheStarter()
    {
        // Arrange
        using var temp = new TestBoardRoot();
        temp.SeedWithFixture();
        string[] args = ["--root", temp.Root, "--refresh-ms", "50"];
        BoardHostStartup startup = BoardHostStartup.Create(args, temp.Root);
        var recorder = new RecordingDesktopStarter(42);
        var launcher = new AvaloniaHostLauncher(recorder.Start);

        // Act
        var exitCode = launcher.Launch(args, startup);

        // Assert
        Assert.Equal(42, exitCode);
        Assert.Equal(1, recorder.Calls);
        Assert.Same(args, recorder.Args);
        Assert.Null(recorder.Callback);
        Assert.NotNull(recorder.Builder);
        Assert.Equal(typeof(BoardApplication), recorder.Builder.ApplicationType);
        Assert.NotNull(recorder.Builder.WindowingSubsystemInitializer);
        Assert.NotNull(recorder.Builder.RenderingSubsystemInitializer);
    }

    // Test kind: collaboration test (launch-wiring contract).
    [Fact]
    public void LaunchWithOpenServicesRoutesToTheFleetOpenApplication()
    {
        // Arrange
        string[] args = [];
        BoardHostStartup startup = BoardHostStartup.Create(args, "/unused-current-directory");
        var recorder = new RecordingDesktopStarter(9);
        var launcher = new AvaloniaHostLauncher(recorder.Start);

        // Act
        var exitCode = launcher.Launch(args, startup);

        // Assert
        Assert.Equal(9, exitCode);
        Assert.NotNull(recorder.Builder);
        Assert.Equal(typeof(FleetOpenApplication), recorder.Builder!.ApplicationType);
        Assert.Same(args, recorder.Args);
        Assert.Null(recorder.Callback);
        Assert.NotNull(recorder.Builder.WindowingSubsystemInitializer);
        Assert.NotNull(recorder.Builder.RenderingSubsystemInitializer);
    }

    // Test kind: collaboration test (launch-wiring contract).
    [Fact]
    public void DefaultConstructorWiresTheAvaloniaClassicDesktopStarterMethodGroup()
    {
        // Arrange
        var launcher = new AvaloniaHostLauncher();

        // Act
        AvaloniaBoardHost.DesktopStarter start = launcher.Start;

        // Assert
        Assert.Null(start.Target);
        Assert.Equal(
            "Avalonia.ClassicDesktopStyleApplicationLifetimeExtensions",
            start.Method.DeclaringType?.FullName);
        Assert.Equal("StartWithClassicDesktopLifetime", start.Method.Name);
        Assert.Equal(
            [typeof(AppBuilder), typeof(string[]), typeof(Action<IClassicDesktopStyleApplicationLifetime>)],
            start.Method.GetParameters().Select(parameter => parameter.ParameterType).ToArray());
    }

    // Test kind: collaboration test.
    [Fact]
    public void CreateWindowWithStatusExtrasInstallsAndPublishesTheInitialStatus()
    {
        RunUi(() =>
        {
            // Arrange
            using var temp = new TestBoardRoot();
            temp.SeedWithFixture();
            BoardHostStartup startup = BoardHostStartup.Create(["--root", temp.Root], temp.Root);
            using var status = new RecordingStatusPort();
            var extras = new BoardHostExtras(new NoPauseReadPort(), status);

            // Act
            _ = AvaloniaBoardHost.CreateWindow(startup, extras);

            // Assert
            Assert.True(status.IsInstalled);
            BoardStatusItemView shown = Assert.Single(status.Views);
            Assert.Equal(BoardStatusItemState.Loading, shown.State);
        });
    }

    // Test kind: collaboration test.
    [Fact]
    public void UserCloseHidesTheBoardWindowWhileTheStatusItemIsInstalled()
    {
        RunUi(() =>
        {
            // Arrange
            using var temp = new TestBoardRoot();
            temp.SeedWithFixture();
            BoardHostStartup startup = BoardHostStartup.Create(["--root", temp.Root], temp.Root);
            using var status = new RecordingStatusPort();
            var extras = new BoardHostExtras(new NoPauseReadPort(), status);
            Window window = AvaloniaBoardHost.CreateWindow(startup, extras);
            window.Show();
            Dispatcher.UIThread.RunJobs();

            // Act
            window.Close();

            // Assert
            Assert.False(window.IsVisible);
            Assert.Equal(0, status.DisposeCalls);
            Assert.True(status.IsInstalled);
        });
    }

    // Test kind: collaboration test.
    [Fact]
    public void InstallFailureAllowsUserCloseToExitAndDisposeThePort()
    {
        RunUi(() =>
        {
            // Arrange
            using var temp = new TestBoardRoot();
            temp.SeedWithFixture();
            BoardHostStartup startup = BoardHostStartup.Create(["--root", temp.Root], temp.Root);
            using var status = new RecordingStatusPort { InstallResult = false };
            var extras = new BoardHostExtras(new NoPauseReadPort(), status);
            Window window = AvaloniaBoardHost.CreateWindow(startup, extras);
            var closed = false;
            window.Closed += (_, _) => closed = true;
            window.Show();
            Dispatcher.UIThread.RunJobs();

            // Act
            window.Close();

            // Assert
            Assert.True(closed);
            Assert.False(window.IsVisible);
            Assert.Equal(1, status.DisposeCalls);
        });
    }

    // Test kind: collaboration test.
    [Fact]
    public void OpenBoardReopensAHiddenWindow()
    {
        RunUi(() =>
        {
            // Arrange
            using var temp = new TestBoardRoot();
            temp.SeedWithFixture();
            BoardHostStartup startup = BoardHostStartup.Create(["--root", temp.Root], temp.Root);
            using var status = new RecordingStatusPort();
            var extras = new BoardHostExtras(new NoPauseReadPort(), status);
            Window window = AvaloniaBoardHost.CreateWindow(startup, extras);
            window.Show();
            Dispatcher.UIThread.RunJobs();
            window.Close();

            // Act
            status.Raise(BoardStatusAction.OpenBoard);

            // Assert
            Assert.True(window.IsVisible);
        });
    }

    // Test kind: collaboration test.
    [Fact]
    public void OpenBoardRestoresAMinimizedWindow()
    {
        RunUi(() =>
        {
            // Arrange
            using var temp = new TestBoardRoot();
            temp.SeedWithFixture();
            BoardHostStartup startup = BoardHostStartup.Create(["--root", temp.Root], temp.Root);
            using var status = new RecordingStatusPort();
            var extras = new BoardHostExtras(new NoPauseReadPort(), status);
            Window window = AvaloniaBoardHost.CreateWindow(startup, extras);
            window.Show();
            Dispatcher.UIThread.RunJobs();
            window.WindowState = WindowState.Minimized;

            // Act
            status.Raise(BoardStatusAction.OpenBoard);

            // Assert
            Assert.Equal(WindowState.Normal, window.WindowState);
        });
    }

    // Test kind: collaboration test.
    [Fact]
    public void SurfaceCloseExitsEvenWhenTheStatusItemPolicyIsInstalled()
    {
        RunUi(() =>
        {
            // Arrange
            var window = new Window { Width = 400, Height = 300 };
            var closed = false;
            window.Closed += (_, _) => closed = true;
            var lifecycle = new AvaloniaBoardWindowLifecycle(window);
            var surface = new AvaloniaBoardHostSurface(window, lifecycle.CloseSurface);
            window.Show();
            Dispatcher.UIThread.RunJobs();

            // Act
            surface.Close();

            // Assert
            Assert.True(closed);
            Assert.True(lifecycle.Quitting);
        });
    }

    // Test kind: collaboration test.
    [Fact]
    public void StartupWindowCreationPublishesLoadingBeforeTheFirstRead()
    {
        RunUi(() =>
        {
            // Arrange
            using var temp = new TestBoardRoot();
            temp.SeedWithFixture();
            BoardHostStartup startup = BoardHostStartup.Create(["--root", temp.Root], temp.Root);
            using var status = new RecordingStatusPort();
            var extras = new BoardHostExtras(startup.LoopPause!, status);

            // Act
            _ = AvaloniaBoardHost.CreateWindow(startup, extras);

            // Assert
            Assert.Single(status.Views);
            Assert.Equal(BoardStatusItemState.Loading, status.Views[0].State);
            Assert.Null(startup.Client!.Snapshot);
        });
    }

    // Test kind: collaboration test.
    [Fact]
    public void StartupWindowShowPublishesRunningAfterTheFirstRead()
    {
        RunUi(() =>
        {
            // Arrange
            using var temp = new TestBoardRoot();
            temp.SeedWithFixture();
            BoardHostStartup startup = BoardHostStartup.Create(["--root", temp.Root], temp.Root);
            using var status = new RecordingStatusPort();
            var extras = new BoardHostExtras(startup.LoopPause!, status);
            Window window = AvaloniaBoardHost.CreateWindow(startup, extras);

            // Act
            window.Show();

            // Assert
            WaitUntil(() => status.Views.Count >= 2, "the deferred initial read never published");
            Assert.Equal(BoardStatusItemState.Running, status.Views[^1].State);
            Assert.NotNull(startup.Client!.Snapshot);
            Assert.Equal(0, status.DisposeCalls);
        });
    }

    // Test kind: collaboration test.
    [Fact]
    public void ReopeningAHiddenWindowDoesNotRepeatTheInitialBoardRead()
    {
        RunUi(() =>
        {
            // Arrange
            using var temp = new TestBoardRoot();
            temp.SeedWithFixture();
            BoardHostStartup startup = BoardHostStartup.Create(
                ["--root", temp.Root, "--refresh-ms", "60000"],
                temp.Root);
            using var status = new RecordingStatusPort();
            var extras = new BoardHostExtras(new NoPauseReadPort(), status);
            Window window = AvaloniaBoardHost.CreateWindow(startup, extras);
            window.Show();
            WaitUntil(
                () => status.Views.Exists(view => view.State == BoardStatusItemState.Running),
                "the initial read never published");
            File.Delete(Path.Combine(temp.Root, ".fleet", "board.sqlite3"));
            window.Hide();
            Dispatcher.UIThread.RunJobs();

            // Act
            window.Show();

            // Assert
            DateTime deadline = DateTime.UtcNow.AddMilliseconds(400);
            while (DateTime.UtcNow < deadline)
            {
                Dispatcher.UIThread.RunJobs();
                _ = SpinWait.SpinUntil(static () => false, 10);
            }

            Assert.DoesNotContain(status.Views, view => view.State == BoardStatusItemState.Error);
            Assert.Equal(BoardStatusItemState.Running, status.Views[^1].State);
            Assert.Null(startup.Client!.Error);
        });
    }

    // Test kind: collaboration test.
    [Fact]
    public void StartupWindowWithReadFailurePublishesErrorWithoutSnapshot()
    {
        RunUi(() =>
        {
            // Arrange
            using var temp = new TestBoardRoot();
            temp.SeedWithFixture();
            BoardHostStartup startup = BoardHostStartup.Create(["--root", temp.Root], temp.Root);
            string board = Path.Combine(temp.Root, ".fleet", "board.sqlite3");
            File.Delete(board);
            using var status = new RecordingStatusPort();
            var extras = new BoardHostExtras(startup.LoopPause!, status);
            Window window = AvaloniaBoardHost.CreateWindow(startup, extras);

            // Act
            window.Show();

            // Assert
            WaitUntil(() => status.Views.Exists(view => view.State == BoardStatusItemState.Error), "the read failure never published");
            BoardStatusItemView shown = status.Views[^1];
            Assert.Equal(BoardStatusItemState.Error, shown.State);
            Assert.Null(shown.Counts);
            Assert.Equal("No snapshot", shown.UpdatedLabel);
            Assert.Equal("Board read failed", shown.NoticeTitle);
            Assert.Equal(0, status.DisposeCalls);
        });
    }

    // Test kind: collaboration test.
    [Theory]
    [InlineData(WindowCloseReason.ApplicationShutdown)]
    [InlineData(WindowCloseReason.OSShutdown)]
    public void ApplicationAndOsShutdownCloseTheWindowEvenWhileTheStatusItemIsInstalled(WindowCloseReason reason)
    {
        RunUi(() =>
        {
            // Arrange
            using var temp = new TestBoardRoot();
            temp.SeedWithFixture();
            BoardHostStartup startup = BoardHostStartup.Create(["--root", temp.Root], temp.Root);
            using var status = new RecordingStatusPort();
            var extras = new BoardHostExtras(new NoPauseReadPort(), status);
            Window window = AvaloniaBoardHost.CreateWindow(startup, extras);
            window.Closed += (_, _) => { };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            // Act
            bool cancelled = HandleClosing(window, reason);
            Dispatcher.UIThread.RunJobs();

            // Assert
            Assert.False(cancelled);
            Assert.Equal(1, status.DisposeCalls);
            Assert.False(status.IsInstalled);
        });
    }

    // Test kind: collaboration test.
    [Fact]
    public void ClosingAStartupWindowBeforeTheReadCompletesDoesNotRestartIt()
    {
        RunUi(() =>
        {
            // Arrange
            using var temp = new TestBoardRoot();
            temp.SeedWithFixture();
            BoardHostStartup startup = BoardHostStartup.Create(["--root", temp.Root], temp.Root);
            Window window = AvaloniaBoardHost.CreateWindow(startup, extras: null);
            window.Show();

            // Act
            window.Close();

            // Assert
            WaitUntil(() => startup.Client!.Snapshot is not null, "the initial read never completed");
            Assert.False(window.IsVisible);
        });
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void StartupWithCorruptBoardSurfacesReadFailureOnInitialLoad()
    {
        // Arrange
        using var temp = new TestBoardRoot();
        Directory.CreateDirectory(Path.Combine(temp.Root, ".fleet"));
        File.WriteAllText(Path.Combine(temp.Root, ".fleet", "board.sqlite3"), "not a sqlite database");
        BoardHostStartup startup = BoardHostStartup.Create(["--root", temp.Root], temp.Root);

        // Act
        BoardView view = startup.TryLoadInitialView();

        // Assert
        Assert.NotNull(startup.Client!.Error);
        Assert.Equal("Board read failed", view.StatusLine);
        Assert.Contains("board read failed", view.Error, StringComparison.OrdinalIgnoreCase);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void StartupCreateRejectsNullArguments()
    {
        // Act
        Exception[] failures =
        [
            Record.Exception(() => BoardHostStartup.Create(null!, "root")),
            Record.Exception(() => BoardHostStartup.Create([], null!)),
        ];

        // Assert
        Assert.All(failures, failure => Assert.IsType<ArgumentNullException>(failure));
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void BoardApplicationStartupConstructorBuildsTheWindowForAConfiguredLifetime()
    {
        RunUi(() =>
        {
            // Arrange
            using var temp = new TestBoardRoot();
            temp.SeedWithFixture();
            BoardHostStartup startup = BoardHostStartup.Create(["--root", temp.Root], temp.Root);
            var factory = new BoardApplicationFactory(startup, extras: null);
            BoardApplication application = factory.Create();
            application.Initialize();
            using var lifetime = new ClassicDesktopStyleApplicationLifetime();
            application.ApplicationLifetime = lifetime;

            // Act
            application.OnFrameworkInitializationCompleted();

            // Assert
            Window window = Assert.IsType<Window>(lifetime.MainWindow);
            Assert.Equal($"Fleet board — {Path.GetFileName(temp.Root)}", window.Title);
        });
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void AttachReopenHandlerWithoutAnActivatableLifetimeDoesNothing()
    {
        // Arrange
        using var lifetime = new ClassicDesktopStyleApplicationLifetime();

        // Act
        Exception? failure = Record.Exception(() => AvaloniaBoardHost.AttachReopenHandler(null, lifetime));

        // Assert
        Assert.Null(failure);
    }

    // Test kind: collaboration test.
    [Fact]
    public void ReopenActivationShowsAHiddenMainWindow()
    {
        RunUi(() =>
        {
            // Arrange
            using var lifetime = new ClassicDesktopStyleApplicationLifetime();
            var window = new Window { Width = 400, Height = 300 };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            window.Hide();
            lifetime.MainWindow = window;
            IActivatableLifetime activatable = ReopenLifetimeProxy.Create();
            var control = (ReopenLifetimeProxy)(object)activatable;
            AvaloniaBoardHost.AttachReopenHandler(activatable, lifetime);

            // Act
            control.Raise(ActivationKind.Reopen);

            // Assert
            Assert.True(window.IsVisible);
        });
    }

    // Test kind: collaboration test.
    [Fact]
    public void NonReopenActivationLeavesAHiddenMainWindowHidden()
    {
        RunUi(() =>
        {
            // Arrange
            using var lifetime = new ClassicDesktopStyleApplicationLifetime();
            var window = new Window { Width = 400, Height = 300 };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            window.Hide();
            lifetime.MainWindow = window;
            IActivatableLifetime activatable = ReopenLifetimeProxy.Create();
            var control = (ReopenLifetimeProxy)(object)activatable;
            AvaloniaBoardHost.AttachReopenHandler(activatable, lifetime);

            // Act
            control.Raise(ActivationKind.Background);

            // Assert
            Assert.False(window.IsVisible);
        });
    }

    // Test kind: collaboration test.
    [Fact]
    public void ReopenActivationWithoutAMainWindowDoesNothing()
    {
        // Arrange
        using var lifetime = new ClassicDesktopStyleApplicationLifetime();
        IActivatableLifetime activatable = ReopenLifetimeProxy.Create();
        var control = (ReopenLifetimeProxy)(object)activatable;
        AvaloniaBoardHost.AttachReopenHandler(activatable, lifetime);

        // Act
        Exception? failure = Record.Exception(() => control.Raise(ActivationKind.Reopen));

        // Assert
        Assert.Null(failure);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void ApplicationFactoryAndApplicationRejectNullStartup()
    {
        // Act
        Exception[] failures =
        [
            Record.Exception(() => new BoardApplicationFactory(null!, null)),
            Record.Exception(() => new BoardApplication(null!, null)),
        ];

        // Assert
        Assert.All(failures, failure => Assert.IsType<ArgumentNullException>(failure));
    }

    private static bool HandleClosing(Window window, WindowCloseReason reason) =>
        (bool)typeof(Window)
            .GetMethod("HandleClosing", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
            .Invoke(window, [reason])!;

    private static void WaitUntil(Func<bool> condition, string failure)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new InvalidOperationException(failure);
            }

            Dispatcher.UIThread.RunJobs();
        }

        Dispatcher.UIThread.RunJobs();
    }

    private static void RunUi(Action action) =>
        Session.Dispatch(action, CancellationToken.None).GetAwaiter().GetResult();

    private sealed class RecordingDesktopStarter(int exitCode)
    {
        public int Calls { get; private set; }

        public AppBuilder? Builder { get; private set; }

        public string[]? Args { get; private set; }

        public Action<IClassicDesktopStyleApplicationLifetime>? Callback { get; private set; }

        public int Start(
            AppBuilder builder,
            string[] args,
            Action<IClassicDesktopStyleApplicationLifetime>? configure)
        {
            Calls++;
            Builder = builder;
            Args = args;
            Callback = configure;
            return exitCode;
        }
    }

    private sealed class NoPauseReadPort : ILoopPauseReadPort
    {
        public LoopPauseState Read() => new();
    }

    public class ReopenLifetimeProxy : DispatchProxy
    {
        private IActivatableLifetime? owner;
        private EventHandler<ActivatedEventArgs>? activated;

        public static IActivatableLifetime Create()
        {
            var proxy = DispatchProxy.Create<IActivatableLifetime, ReopenLifetimeProxy>();
            var control = (ReopenLifetimeProxy)(object)proxy;
            control.owner = proxy;
            return proxy;
        }

        public void Raise(ActivationKind kind) =>
            activated?.Invoke(owner, new ActivatedEventArgs(kind));

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            switch (targetMethod?.Name)
            {
                case "add_Activated":
                    activated += (EventHandler<ActivatedEventArgs>)args![0]!;
                    return null;
                case "TryLeaveBackground":
                case "TryEnterBackground":
                    return false;
                default:
                    throw new NotSupportedException(targetMethod?.Name);
            }
        }
    }

    private sealed class RecordingStatusPort : IStatusItemPort
    {
        private Action<BoardStatusAction>? onAction;

        public bool InstallResult { get; init; } = true;

        public bool IsInstalled { get; private set; }

        public int DisposeCalls { get; private set; }

        public List<BoardStatusItemView> Views { get; } = [];

        public bool TryInstall(Action<BoardStatusAction> onAction)
        {
            if (!InstallResult)
            {
                return false;
            }

            this.onAction = onAction;
            IsInstalled = true;
            return true;
        }

        public void Show(BoardStatusItemView view) => Views.Add(view);

        public void Dispose()
        {
            DisposeCalls++;
            IsInstalled = false;
        }

        public void Raise(BoardStatusAction action) => onAction!(action);
    }
}

/// <summary>
/// Shipped host active-entry composition tests in the render suite class so
/// the active-entry proof filter directly exercises the startup/status-item
/// wiring and proves the macOS status item is attached before the first read.
/// </summary>
public sealed partial class AvaloniaBoardViewAdapterRenderTests
{
    // Test kind: collaboration test (shipped host active-entry composition).
    [Fact]
    public void ShippedHostWiresTheProductionStatusAdapterIntoTheBoardWindowBeforeTheFirstRead()
    {
        RunUi(
            () =>
            {
                // Arrange
                using var temp = new TestBoardRoot();
                temp.SeedWithFixture();
                BoardHostStartup startup = BoardHostStartup.Create(["--root", temp.Root], temp.Root);
                var fake = new FakeObjc();
                using MacStatusItemAdapter statusItem = new(new FakeStatusPlatform(true), fake.Api);
                var extras = new BoardHostExtras(startup.LoopPause!, statusItem);

                // Act
                _ = AvaloniaBoardHost.CreateWindow(startup, extras);

                // Assert
                Assert.True(statusItem.IsInstalled);
                Assert.NotEqual(IntPtr.Zero, fake.StatusItem);
                Assert.Equal(
                    "Fleet status: Loading board snapshot. Opens Fleet popover.",
                    fake.AccessibilityLabels[fake.StatusButton]);
                Assert.Null(startup.Client!.Snapshot);
            });
    }

    // Test kind: collaboration test (shipped host active-entry composition).
    [Fact]
    public void ShippedHostPublishesRunningThroughTheProductionStatusAdapterAfterTheFirstRead()
    {
        RunUi(
            () =>
            {
                // Arrange
                using var temp = new TestBoardRoot();
                temp.SeedWithFixture();
                BoardHostStartup startup = BoardHostStartup.Create(["--root", temp.Root], temp.Root);
                var fake = new FakeObjc();
                using MacStatusItemAdapter statusItem = new(new FakeStatusPlatform(true), fake.Api);
                var extras = new BoardHostExtras(startup.LoopPause!, statusItem);
                Window window = AvaloniaBoardHost.CreateWindow(startup, extras);

                // Act
                window.Show();

                // Assert
                WaitUntil(
                    () => startup.Client!.Snapshot is not null &&
                        fake.AccessibilityLabels.TryGetValue(fake.StatusButton, out string? label) &&
                        label.StartsWith("Fleet status: Running.", StringComparison.Ordinal),
                    "the production status adapter never received the running board summary");
                Assert.True(statusItem.IsInstalled);
                Assert.NotNull(startup.Client!.Snapshot);
                Assert.Contains(
                    "Fleet status: Running.",
                    fake.AccessibilityLabels[fake.StatusButton],
                    StringComparison.Ordinal);
            });
    }

    // Test kind: collaboration test (shipped host active-entry composition).
    [Fact]
    public void ShippedHostAppliesLaunchFilterSortAndDetailThroughTheProductionStatusComposition()
    {
        RunUi(
            () =>
            {
                // Arrange
                using var temp = new TestBoardRoot();
                temp.SeedWithFixture();
                string readyPath = Path.Combine(temp.Root, "ready.json");
                BoardHostStartup startup = BoardHostStartup.Create(
                    [
                        "--root",
                        temp.Root,
                        "--filter",
                        "stream",
                        "--sort",
                        "title",
                        "--sort-direction",
                        "asc",
                        "--detail",
                        "example-task-01",
                        "--ready-file",
                        readyPath,
                    ],
                    temp.Root);
                var fake = new FakeObjc();
                using MacStatusItemAdapter statusItem = new(new FakeStatusPlatform(true), fake.Api);
                var extras = new BoardHostExtras(startup.LoopPause!, statusItem);
                Window window = AvaloniaBoardHost.CreateWindow(startup, extras);

                // Act
                window.Show();

                // Assert
                WaitUntil(
                    () => File.Exists(readyPath) &&
                        fake.AccessibilityLabels.TryGetValue(fake.StatusButton, out string? label) &&
                        label.StartsWith("Fleet status: Running.", StringComparison.Ordinal),
                    "the shipped host never published ready state and running status");
                using JsonDocument ready = JsonDocument.Parse(File.ReadAllText(readyPath));
                Assert.Equal(8, ready.RootElement.GetProperty("columns").GetInt32());
                Assert.Equal(1, ready.RootElement.GetProperty("cards").GetInt32());
                Assert.Equal("stream", ready.RootElement.GetProperty("filter").GetString());
                Assert.Equal("example-task-01", ready.RootElement.GetProperty("detail").GetString());
                Assert.Equal("running", ready.RootElement.GetProperty("status").GetString());
                Assert.True(statusItem.IsInstalled);
            });
    }

    private static void WaitUntil(Func<bool> condition, string failure)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new InvalidOperationException(failure);
            }

            Dispatcher.UIThread.RunJobs();
        }

        Dispatcher.UIThread.RunJobs();
    }
}
