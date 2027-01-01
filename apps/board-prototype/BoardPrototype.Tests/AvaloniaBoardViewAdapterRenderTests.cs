using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using BoardPrototype.Core;
using BoardPrototype.Desktop;
using OcFleet.Core;

namespace BoardPrototype.Tests;

public sealed class HeadlessTestApplication : Application
{
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<HeadlessTestApplication>()
            .UseSkia()
            .WithInterFont()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });

    public override void Initialize()
    {
        Styles.Add(new FluentTheme());
        RequestedThemeVariant = ThemeVariant.Dark;
    }
}

/// <summary>
/// Deterministic headless render and interaction tests for the owned Avalonia
/// view adapter. The adapter translates framework-neutral views to Avalonia
/// controls; these tests assert the control tree and callback wiring without a
/// native window, and one test captures a rendered headless frame.
/// </summary>
public sealed partial class AvaloniaBoardViewAdapterRenderTests
{
    private static readonly string[] OpenSheetButtonKeys =
    [
        "cancel", "back", "choose-folder", "choose-archive", "restore-last", "try-again",
        "open-read-only", "change-destination", "confirm-import", "open-imported", "done", "unknown",
    ];

    private static readonly string[] ChoiceButtonTags = ["open-folder", "choose-archive"];

    private static readonly HeadlessUnitTestSession Session =
        HeadlessUnitTestSession.StartNew(
            typeof(HeadlessTestApplication),
            AvaloniaTestIsolationLevel.PerAssembly);

    // Test kind: state-based unit/microtest (render projection).
    [Fact]
    public void BuildContentMapsHeaderToolbarFilterErrorColumnsCardsAndDetail()
    {
        RunUi(() =>
        {
            // Arrange
            var recorder = new ActionRecorder();
            BoardView view = RichView();

            // Act
            Control content = AvaloniaBoardViewAdapter.BuildContent(view, recorder.Actions);

            // Assert
            Border root = Assert.IsType<Border>(content);
            Assert.Equal(Color.Parse("#11131A"), ((ISolidColorBrush)root.Background!).Color);
            Assert.Contains(Descendants(content).OfType<TextBlock>(), text => text.Text == "Fleet board — demo");
            Assert.Contains(Descendants(content).OfType<TextBlock>(), text => text.Text == "Doing 1/2 · Ready 0");
            Assert.Contains(Descendants(content).OfType<TextBlock>(), text => text.Text == "Read-only board snapshot · 2 cards in 7 columns");
            Assert.Equal("alpha", ByTag<TextBox>(content, "filter").Text);
            Assert.NotNull(ByTag<Button>(content, "clear-filter"));
            Assert.Equal("Link sorts: on", ByTag<Button>(content, "sync").Content);
            Assert.Equal("Sort: Priority Asc ↑", ByTag<TextBlock>(content, "sort-summary").Text);
            Assert.NotNull(ByTag<Button>(content, "refresh"));
            Assert.Equal("Board read failed: offline", ByTag<TextBlock>(content, "error-banner").Text);

            ComboBox combo = ByTag<ComboBox>(content, "sort-choice:doing");
            Assert.Equal(1, combo.SelectedIndex);
            Assert.Equal(2, combo.ItemCount);
            Assert.Equal("Sort In progress", ToolTip.GetTip(combo));
            Button direction = ByTag<Button>(content, "sort-direction:doing");
            Assert.Equal("Priority Asc ↑", direction.Content);
            Assert.NotNull(ByTag<Button>(content, "card:sample-task-01"));
            Assert.NotNull(ByTag<Button>(content, "card:sample-task-02"));
            Assert.Contains(Descendants(content).OfType<TextBlock>(), text => text.Text == "sample-task-01");
            Assert.Contains(Descendants(content).OfType<TextBlock>(), text => text.Text == "Ship the board app");
            Assert.Contains(Descendants(content).OfType<TextBlock>(), text => text.Text == "S · standard · P10 · reviews 1/2");
            Assert.Contains(Descendants(content).OfType<TextBlock>(), text => text.Text == "blocked: waiting on review");
            Assert.Contains(Descendants(content).OfType<TextBlock>(), text => text.Text == "lease expired");
            Assert.Contains(Descendants(content).OfType<TextBlock>(), text => text.Text == "empty");

            TextBlock blockedText = Descendants(content).OfType<TextBlock>()
                .Single(text => text.Text == "blocked: waiting on review");
            Assert.Equal(Color.Parse("#F7768E"), ((ISolidColorBrush)blockedText.Foreground!).Color);
            Button detailClose = ByTag<Button>(content, "detail-close");
            Assert.NotNull(detailClose);
            Assert.Contains(Descendants(content).OfType<TextBlock>(), text => text.Text == "sample-task-01 · doing");
            Assert.Contains(Descendants(content).OfType<TextBlock>(), text => text.Text == "Ship the board app");
            Assert.Equal("Task", ByTag<TextBlock>(content, "detail-meta-group:task").Text);
            Assert.Equal("Timeline", ByTag<TextBlock>(content, "detail-meta-group:timeline").Text);
            Assert.Equal("Code", ByTag<TextBlock>(content, "detail-meta-group:code").Text);
            Assert.Equal("Tracking", ByTag<TextBlock>(content, "detail-meta-group:tracking").Text);
            Assert.Contains(Descendants(content).OfType<TextBlock>(), text => text.Text == "Priority");
            Assert.Contains(Descendants(content).OfType<TextBlock>(), text => text.Text == "P10");
            Assert.Contains(Descendants(content).OfType<TextBlock>(), text => text.Text == "Head");
            Assert.Contains(Descendants(content).OfType<TextBlock>(), text => text.Text == "abcdef123456789…");
            Assert.Contains(Descendants(content).OfType<TextBlock>(), text => text.Text == "Touches");
            Assert.Contains(Descendants(content).OfType<TextBlock>(), text => text.Text == "plugin/src/a.ts, plugin/src/b.ts");
            Assert.Contains(Descendants(content).OfType<TextBlock>(), text => text.Text == "BLOCKED");
            Assert.Contains(Descendants(content).OfType<TextBlock>(), text => text.Text == "Acceptance");
        });
    }

    // Test kind: state-based unit/microtest (render projection).
    [Fact]
    public void BuildContentOmitsConditionalFilterErrorAndDetailSections()
    {
        RunUi(() =>
        {
            // Arrange
            BoardView view = MinimalView() with
            {
                FilterQuery = string.Empty,
                HasFilter = false,
                Error = null,
                Detail = null,
                Columns =
                [
                    new BoardColumnView(
                        "unknown",
                        "OTHER",
                        0,
                        "Sort Unknown",
                        "Sort",
                        string.Empty,
                        [new BoardSortOptionView("default", "Default order", false)],
                        []),
                ],
            };

            // Act
            Control content = AvaloniaBoardViewAdapter.BuildContent(view, new ActionRecorder().Actions);

            // Assert
            Assert.DoesNotContain(Descendants(content).OfType<Control>(), control => Equals(control.Tag, "clear-filter"));
            Assert.DoesNotContain(Descendants(content).OfType<Control>(), control => Equals(control.Tag, "error-banner"));
            Assert.DoesNotContain(Descendants(content).OfType<Control>(), control => Equals(control.Tag, "detail-close"));
            ComboBox combo = ByTag<ComboBox>(content, "sort-choice:unknown");
            Assert.Equal(-1, combo.SelectedIndex);
            Assert.Contains(Descendants(content).OfType<TextBlock>(), text => text.Text == "empty");
        });
    }

    // Test kind: state-based unit/microtest.
    [Theory]
    [InlineData("doing", "#7AA2F7")]
    [InlineData("ready", "#9ECE6A")]
    [InlineData("review", "#BB9AF7")]
    [InlineData("blocked", "#F7768E")]
    [InlineData("backlog", "#7DCFFF")]
    [InlineData("done", "#9AA5CE")]
    [InlineData("cancelled", "#D19A66")]
    [InlineData("archived", "#7A8199")]
    [InlineData("other", "#98A0B3")]
    public void BuildContentUsesTheColumnAccentPalette(string accentKey, string expectedColor)
    {
        RunUi(() =>
        {
            // Arrange
            BoardView view = MinimalView() with
            {
                Columns =
                [
                    new BoardColumnView(
                        accentKey,
                        accentKey.ToUpperInvariant(),
                        0,
                        "Sort In progress",
                        "Default order",
                        string.Empty,
                        [new BoardSortOptionView("default", "Default order", true)],
                        []),
                ],
            };

            // Act
            Control content = AvaloniaBoardViewAdapter.BuildContent(view, new ActionRecorder().Actions);

            // Assert
            TextBlock count = Descendants(content).OfType<TextBlock>()
                .Single(text => text.Text == "0");
            ISolidColorBrush brush = Assert.IsType<ISolidColorBrush>(count.Foreground, exactMatch: false);
            Assert.Equal(Color.Parse(expectedColor), brush.Color);
        });
    }

    // Test kind: state-based unit/microtest (render adapter).
    [Fact]
    public void BuildContentRendersTerminalLaneHeadersCountsAndCards()
    {
        RunUi(() =>
        {
            // Arrange
            BoardView view = TerminalLaneView();

            // Act
            Control content = AvaloniaBoardViewAdapter.BuildContent(view, new ActionRecorder().Actions);

            // Assert
            Assert.Contains(Descendants(content).OfType<TextBlock>(), text => text.Text == "CANCELLED");
            Assert.Contains(Descendants(content).OfType<TextBlock>(), text => text.Text == "ARCHIVED");
            Assert.Equal(2, Descendants(content).OfType<TextBlock>().Count(text => text.Text == "1"));
            Assert.Contains(Descendants(content).OfType<TextBlock>(), text => text.Text == "sample-task-06");
            Assert.Contains(Descendants(content).OfType<TextBlock>(), text => text.Text == "Cancelled card");
            Assert.Contains(Descendants(content).OfType<TextBlock>(), text => text.Text == "sample-task-08");
            Assert.Contains(Descendants(content).OfType<TextBlock>(), text => text.Text == "Archived card");
            Assert.NotNull(ByTag<Button>(content, "card:sample-task-06"));
            Assert.NotNull(ByTag<Button>(content, "card:sample-task-08"));
        });
    }

    // Test kind: state-based unit/microtest (render adapter).
    [Fact]
    public void BuildContentRendersEmptyTerminalLanesLikeOtherEmptyLanes()
    {
        RunUi(() =>
        {
            // Arrange
            BoardView view = BoardViewBuilder.Build(
                new BoardSnapshot(
                    "/work/demo",
                    "demo",
                    "summary",
                    [
                        new BoardColumnSnapshot("doing", "DOING", []),
                        new BoardColumnSnapshot("ready", "READY", []),
                        new BoardColumnSnapshot("review", "REVIEW", []),
                        new BoardColumnSnapshot("blocked", "BLOCKED", []),
                        new BoardColumnSnapshot("backlog", "BACKLOG", []),
                        new BoardColumnSnapshot("done", "DONE", []),
                        new BoardColumnSnapshot("cancelled", "CANCELLED", []),
                        new BoardColumnSnapshot("archived", "ARCHIVED", []),
                    ]));

            // Act
            Control content = AvaloniaBoardViewAdapter.BuildContent(view, new ActionRecorder().Actions);

            // Assert
            Assert.Contains(Descendants(content).OfType<TextBlock>(), text => text.Text == "CANCELLED");
            Assert.Contains(Descendants(content).OfType<TextBlock>(), text => text.Text == "ARCHIVED");
            Assert.Equal(8, Descendants(content).OfType<TextBlock>().Count(text => text.Text == "empty"));
            Assert.Equal(8, Descendants(content).OfType<TextBlock>().Count(text => text.Text == "0"));
        });
    }

    // Test kind: collaboration test.
    [Theory]
    [InlineData("sample-task-06")]
    [InlineData("sample-task-08")]
    public void TerminalCardButtonInvokesOpenDetail(string taskId)
    {
        RunUi(() =>
        {
            // Arrange
            var recorder = new ActionRecorder();
            Control content = AvaloniaBoardViewAdapter.BuildContent(TerminalLaneView(), recorder.Actions);

            // Act
            Click(ByTag<Button>(content, "card:" + taskId));

            // Assert
            Assert.Equal([taskId], recorder.OpenDetailCalls);
        });
    }

    // Test kind: collaboration test (headless layout).
    [Fact]
    public void EightColumnBoardFitsTheDefaultViewportWithoutHorizontalScroll()
    {
        RunUi(() =>
        {
            // Arrange
            BoardView view = EightColumnView();
            var window = new Window
            {
                Width = 1440,
                Height = 900,
                Content = AvaloniaBoardViewAdapter.BuildContent(view, new ActionRecorder().Actions),
            };

            // Act
            window.Show();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            // Assert
            ScrollViewer scroll = ByTag<ScrollViewer>(window, "board-scroll");
            Assert.True(
                scroll.Extent.Width <= scroll.Viewport.Width,
                $"eight columns need {scroll.Extent.Width} but default viewport is {scroll.Viewport.Width}");
            Assert.Equal(ScrollBarVisibility.Auto, scroll.HorizontalScrollBarVisibility);
            window.Close();
        });
    }

    // Test kind: collaboration test (headless layout).
    [Fact]
    public void EightColumnBoardKeepsHorizontalScrollAtTheMinimumWindowWidth()
    {
        RunUi(() =>
        {
            // Arrange
            BoardView view = EightColumnView();
            var window = new Window
            {
                Width = 960,
                Height = 600,
                Content = AvaloniaBoardViewAdapter.BuildContent(view, new ActionRecorder().Actions),
            };

            // Act
            window.Show();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            // Assert
            ScrollViewer scroll = ByTag<ScrollViewer>(window, "board-scroll");
            Assert.True(
                scroll.Extent.Width > scroll.Viewport.Width,
                $"eight columns need {scroll.Extent.Width} but minimum viewport is {scroll.Viewport.Width}");
            Assert.Equal(ScrollBarVisibility.Auto, scroll.HorizontalScrollBarVisibility);
            window.Close();
        });
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void BuildContentRejectsNullView()
    {
        RunUi(() =>
        {
            // Arrange
            BoardViewActions actions = new ActionRecorder().Actions;

            // Act
            Exception exception = Record.Exception(
                () => AvaloniaBoardViewAdapter.BuildContent(null!, actions));

            // Assert
            Assert.IsType<ArgumentNullException>(exception);
        });
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void BuildContentRejectsNullActions()
    {
        RunUi(() =>
        {
            // Arrange
            BoardView view = MinimalView();

            // Act
            Exception exception = Record.Exception(
                () => AvaloniaBoardViewAdapter.BuildContent(view, null!));

            // Assert
            Assert.IsType<ArgumentNullException>(exception);
        });
    }

    // Test kind: collaboration test.
    [Fact]
    public void FilterTextBoxChangesInvokeSetFilter()
    {
        RunUi(() =>
        {
            // Arrange
            var recorder = new ActionRecorder();
            Control content = AvaloniaBoardViewAdapter.BuildContent(MinimalView(), recorder.Actions);
            var window = new Window { Width = 600, Height = 400, Content = content };
            window.Show();
            TextBox filter = ByTag<TextBox>(window, "filter");

            // Act
            filter.Text = "beta";
            Dispatcher.UIThread.RunJobs();

            // Assert
            Assert.Equal(["beta"], recorder.SetFilters);
            window.Close();
        });
    }

    // Test kind: collaboration test.
    [Fact]
    public void FilterTextBoxIgnoresRedundantTextChangedWithUnchangedQuery()
    {
        RunUi(() =>
        {
            // Arrange
            var recorder = new ActionRecorder();
            Control content = AvaloniaBoardViewAdapter.BuildContent(MinimalView(), recorder.Actions);
            var window = new Window { Width = 600, Height = 400, Content = content };
            window.Show();
            TextBox filter = ByTag<TextBox>(window, "filter");

            // Act
            filter.RaiseEvent(new TextChangedEventArgs(TextBox.TextChangedEvent));

            // Assert
            Assert.Empty(recorder.SetFilters);
            window.Close();
        });
    }

    // Test kind: collaboration test.
    [Fact]
    public void ClearFilterButtonInvokesClearFilter()
    {
        RunUi(() =>
        {
            // Arrange
            var recorder = new ActionRecorder();
            BoardView view = MinimalView() with { FilterQuery = "alpha", HasFilter = true };
            Control content = AvaloniaBoardViewAdapter.BuildContent(view, recorder.Actions);

            // Act
            Click(ByTag<Button>(content, "clear-filter"));

            // Assert
            Assert.Equal(1, recorder.ClearFilterCalls);
        });
    }

    // Test kind: collaboration test.
    [Fact]
    public void SyncButtonInvokesToggleSync()
    {
        RunUi(() =>
        {
            // Arrange
            var recorder = new ActionRecorder();
            Control content = AvaloniaBoardViewAdapter.BuildContent(MinimalView(), recorder.Actions);

            // Act
            Click(ByTag<Button>(content, "sync"));

            // Assert
            Assert.Equal(1, recorder.ToggleSyncCalls);
        });
    }

    // Test kind: collaboration test.
    [Fact]
    public void RefreshButtonInvokesRefresh()
    {
        RunUi(() =>
        {
            // Arrange
            var recorder = new ActionRecorder();
            Control content = AvaloniaBoardViewAdapter.BuildContent(MinimalView(), recorder.Actions);

            // Act
            Click(ByTag<Button>(content, "refresh"));

            // Assert
            Assert.Equal(1, recorder.RefreshCalls);
        });
    }

    // Test kind: collaboration test.
    [Fact]
    public void SortComboSelectionInvokesChooseSort()
    {
        RunUi(() =>
        {
            // Arrange
            var recorder = new ActionRecorder();
            Control content = AvaloniaBoardViewAdapter.BuildContent(MinimalView(), recorder.Actions);
            ComboBox combo = ByTag<ComboBox>(content, "sort-choice:doing");

            // Act
            combo.SelectedIndex = 1;

            // Assert
            Assert.Equal([("doing", "priority")], recorder.ChooseSortCalls);
        });
    }

    // Test kind: collaboration test.
    [Fact]
    public void ClearingSortComboSelectionDoesNotInvokeChooseSort()
    {
        RunUi(() =>
        {
            // Arrange
            var recorder = new ActionRecorder();
            Control content = AvaloniaBoardViewAdapter.BuildContent(MinimalView(), recorder.Actions);
            ComboBox combo = ByTag<ComboBox>(content, "sort-choice:doing");
            combo.SelectedIndex = 1;

            // Act
            combo.SelectedIndex = -1;

            // Assert
            Assert.Equal([("doing", "priority")], recorder.ChooseSortCalls);
        });
    }

    // Test kind: collaboration test.
    [Fact]
    public void SortDirectionButtonInvokesFlipSort()
    {
        RunUi(() =>
        {
            // Arrange
            var recorder = new ActionRecorder();
            Control content = AvaloniaBoardViewAdapter.BuildContent(MinimalView(), recorder.Actions);

            // Act
            Click(ByTag<Button>(content, "sort-direction:doing"));

            // Assert
            Assert.Equal(["doing"], recorder.FlipSortCalls);
        });
    }

    // Test kind: state-based unit/microtest (render projection).
    [Fact]
    public void BuildContentShowsTopologicalSortWithoutDirectionAndRendersCycleWarning()
    {
        RunUi(() =>
        {
            // Arrange
            BoardView view = MinimalView() with
            {
                Error = "offline",
                SortWarning = BoardSortModel.TopologicalCycleWarning,
                Columns =
                [
                    new BoardColumnView(
                        "doing",
                        "DOING",
                        1,
                        "Sort In progress",
                        "Topological sort",
                        string.Empty,
                        [
                            new BoardSortOptionView("default", "Default order", false),
                            new BoardSortOptionView("topological", "Topological sort", true),
                        ],
                        [],
                        CanFlipSort: false),
                ],
            };

            // Act
            Control content = AvaloniaBoardViewAdapter.BuildContent(view, new ActionRecorder().Actions);

            // Assert
            Assert.Equal("Board read failed: offline", ByTag<TextBlock>(content, "error-banner").Text);
            TextBlock warning = ByTag<TextBlock>(content, "sort-warning-banner");
            Assert.Equal(BoardSortModel.TopologicalCycleWarning, warning.Text);
            Assert.Equal(Color.Parse("#E0AF68"), ((ISolidColorBrush)warning.Foreground!).Color);
            ComboBox combo = ByTag<ComboBox>(content, "sort-choice:doing");
            Assert.Equal(1, combo.SelectedIndex);
            Assert.Equal(2, combo.ItemCount);
            Assert.Equal("Topological sort", combo.Items[1]);
            Assert.DoesNotContain(
                Descendants(content).OfType<Control>(),
                control => Equals(control.Tag, "sort-direction:doing"));
        });
    }

    // Test kind: collaboration test.
    [Fact]
    public void CardButtonInvokesOpenDetail()
    {
        RunUi(() =>
        {
            // Arrange
            var recorder = new ActionRecorder();
            Control content = AvaloniaBoardViewAdapter.BuildContent(RichView(), recorder.Actions);

            // Act
            Click(ByTag<Button>(content, "card:sample-task-01"));

            // Assert
            Assert.Equal(["sample-task-01"], recorder.OpenDetailCalls);
        });
    }

    // Test kind: collaboration test.
    [Fact]
    public void DetailCloseButtonInvokesCloseDetail()
    {
        RunUi(() =>
        {
            // Arrange
            var recorder = new ActionRecorder();
            Control content = AvaloniaBoardViewAdapter.BuildContent(RichView(), recorder.Actions);

            // Act
            Click(ByTag<Button>(content, "detail-close"));

            // Assert
            Assert.Equal(1, recorder.CloseDetailCalls);
        });
    }

    // Test kind: state-based unit/microtest (render frame).
    [Fact]
    public void RichViewRendersANonEmptyHeadlessFrame()
    {
        RunUi(() =>
        {
            // Arrange
            BoardView view = RichView();
            Control content = AvaloniaBoardViewAdapter.BuildContent(view, new ActionRecorder().Actions);
            var window = new Window
            {
                Width = 1440,
                Height = 900,
                Content = content,
            };
            window.Show();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            // Act
            WriteableBitmap? frame = window.CaptureRenderedFrame();

            // Assert
            Assert.NotNull(frame);
            Assert.True(frame!.PixelSize.Width >= 1200);
            Assert.True(frame.PixelSize.Height >= 800);
            window.Close();
        });
    }

    // Test kind: collaboration test.
    [Fact]
    public async Task HostSchedulerTimerTickInvokesTheScheduledCallback()
    {
        await Session.Dispatch(
            async () =>
            {
                // Arrange
                var scheduler = new AvaloniaBoardHostScheduler();
                var ticked = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                IBoardHostTimer timer = scheduler.Schedule(
                    TimeSpan.FromMilliseconds(10),
                    () => ticked.TrySetResult(true));

                try
                {
                    // Act
                    timer.Start();

                    // Assert
                    Assert.True(await ticked.Task.WaitAsync(TimeSpan.FromSeconds(2)));
                }
                finally
                {
                    timer.Halt();
                }

                return true;
            },
            CancellationToken.None);
    }

    // Test kind: collaboration test.
    [Fact]
    public async Task HostSchedulerPostInvokesTheQueuedCallback()
    {
        await Session.Dispatch(
            async () =>
            {
                // Arrange
                var scheduler = new AvaloniaBoardHostScheduler();
                var posted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

                // Act
                scheduler.Post(() => posted.TrySetResult(true));

                // Assert
                Assert.True(await posted.Task.WaitAsync(TimeSpan.FromSeconds(2)));
                return true;
            },
            CancellationToken.None);
    }

    // Test kind: collaboration test.
    [Fact]
    public async Task HostSchedulerRunOnceInvokesTheDelayedCallback()
    {
        await Session.Dispatch(
            async () =>
            {
                // Arrange
                var scheduler = new AvaloniaBoardHostScheduler();
                var once = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

                // Act
                scheduler.RunOnce(TimeSpan.FromMilliseconds(10), () => once.TrySetResult(true));

                // Assert
                Assert.True(await once.Task.WaitAsync(TimeSpan.FromSeconds(2)));
                return true;
            },
            CancellationToken.None);
    }

    // Test kind: state-based unit/microtest (render adapter).
    [Fact]
    public void HostSurfaceSetsWindowTitle()
    {
        RunUi(() =>
        {
            // Arrange
            var window = new Window();
            var surface = new AvaloniaBoardHostSurface(window);

            // Act
            surface.SetTitle("Board title");

            // Assert
            Assert.Equal("Board title", window.Title);
            window.Close();
        });
    }

    // Test kind: state-based unit/microtest (render adapter).
    [Fact]
    public void HostSurfaceCapturesAScreenshotIntoANewDirectory()
    {
        RunUi(() =>
        {
            // Arrange
            var directory = Path.Combine(
                Path.GetTempPath(),
                "board-surface-test-" + Guid.NewGuid().ToString("N"));
            var path = Path.Combine(directory, "shots", "board.png");
            var window = new Window
            {
                Width = 1440,
                Height = 900,
                Content = AvaloniaBoardViewAdapter.BuildContent(RichView(), new ActionRecorder().Actions),
            };
            window.Show();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            var surface = new AvaloniaBoardHostSurface(window);

            try
            {
                // Act
                surface.CaptureScreenshot(path);

                // Assert
                Assert.True(File.Exists(path));
                var bytes = File.ReadAllBytes(path);
                Assert.True(bytes.Length > 1024, $"captured PNG was only {bytes.Length} bytes");
                Assert.Equal([0x89, 0x50, 0x4E, 0x47], bytes[..4]);
            }
            finally
            {
                window.Close();
                if (Directory.Exists(directory))
                {
                    Directory.Delete(directory, recursive: true);
                }
            }
        });
    }

    // Test kind: state-based unit/microtest (render adapter).
    [Fact]
    public void HostSurfaceRejectsScreenshotWithoutContent()
    {
        RunUi(() =>
        {
            // Arrange
            var window = new Window();
            var surface = new AvaloniaBoardHostSurface(window);

            // Act
            Exception exception = Record.Exception(() => surface.CaptureScreenshot("unused.png"));

            // Assert
            Assert.IsType<InvalidOperationException>(exception);
            window.Close();
        });
    }

    // Test kind: collaboration test.
    [Fact]
    public void HostSurfaceClosesTheWindow()
    {
        RunUi(() =>
        {
            // Arrange
            var window = new Window { Width = 400, Height = 300 };
            window.Show();
            var closed = false;
            window.Closed += (_, _) => closed = true;
            var surface = new AvaloniaBoardHostSurface(window);

            // Act
            surface.Close();

            // Assert
            Assert.True(closed);
        });
    }

    // Test kind: state-based unit/microtest (render adapter).
    [Fact]
    public void HostSurfaceRestoresScrollOffsetsFocusCaretAndSelectionAcrossRebuilds()
    {
        RunUi(() =>
        {
            // Arrange
            var recorder = new ActionRecorder();
            BoardView tall = TallView();
            var window = new Window { Width = 1200, Height = 800 };
            var surface = new AvaloniaBoardHostSurface(window);
            surface.ShowView(tall, recorder.Actions);
            window.Show();
            window.UpdateLayout();
            ScrollViewer oldBoardScroll = ByTag<ScrollViewer>(window, "board-scroll");
            oldBoardScroll.Offset = new Vector(0, 100);
            ByTag<ScrollViewer>(window, "detail-scroll").Offset = new Vector(0, 40);
            TextBox oldFilter = ByTag<TextBox>(window, "filter");
            oldFilter.Focus();
            oldFilter.CaretIndex = 2;
            oldFilter.SelectionStart = 1;
            oldFilter.SelectionEnd = 2;
            Dispatcher.UIThread.RunJobs();
            BoardView next = MinimalView() with
            {
                Columns = tall.Columns,
                FilterQuery = "alpha",
                HasFilter = true,
            };

            // Act
            surface.ShowView(next, recorder.Actions);

            // Assert
            ScrollViewer restoredScroll = ByTag<ScrollViewer>(window, "board-scroll");
            Assert.Equal(100, restoredScroll.Offset.Y);
            Assert.DoesNotContain(
                Descendants(window).OfType<ScrollViewer>(),
                scroll => Equals(scroll.Tag, "detail-scroll"));
            TextBox restoredFilter = ByTag<TextBox>(window, "filter");
            Assert.True(restoredFilter.IsFocused);
            Assert.Equal(2, restoredFilter.CaretIndex);
            Assert.Equal(1, restoredFilter.SelectionStart);
            Assert.Equal(2, restoredFilter.SelectionEnd);
            window.Close();
        });
    }

    // Test kind: state-based unit/microtest (render adapter).
    [Fact]
    public void HostSurfaceRestoresFocusForNonTextControls()
    {
        RunUi(() =>
        {
            // Arrange
            var recorder = new ActionRecorder();
            var window = new Window { Width = 1000, Height = 700 };
            var surface = new AvaloniaBoardHostSurface(window);
            surface.ShowView(MinimalView(), recorder.Actions);
            window.Show();
            Button oldSync = ByTag<Button>(window, "sync");
            oldSync.Focus();
            Dispatcher.UIThread.RunJobs();
            BoardView next = MinimalView() with { SyncLabel = "Link sorts: off", SyncEnabled = false };

            // Act
            surface.ShowView(next, recorder.Actions);

            // Assert
            Button restoredSync = ByTag<Button>(window, "sync");
            Assert.True(restoredSync.IsFocused);
            window.Close();
        });
    }

    // Test kind: state-based unit/microtest (render adapter).
    [Fact]
    public void HostSurfaceSkipsFocusRestorationWhenTheFocusedControlIsGone()
    {
        RunUi(() =>
        {
            // Arrange
            var recorder = new ActionRecorder();
            BoardView filtered = MinimalView() with { FilterQuery = "alpha", HasFilter = true };
            var window = new Window { Width = 1000, Height = 700 };
            var surface = new AvaloniaBoardHostSurface(window);
            surface.ShowView(filtered, recorder.Actions);
            window.Show();
            ByTag<Button>(window, "clear-filter").Focus();
            Dispatcher.UIThread.RunJobs();

            // Act
            surface.ShowView(MinimalView(), recorder.Actions);

            // Assert
            Assert.DoesNotContain(
                Descendants(window).OfType<Control>(),
                control => Equals(control.Tag, "clear-filter"));
            window.Close();
        });
    }

    // Test kind: state-based unit/microtest (render adapter).
    [Fact]
    public void HostSurfaceIgnoresFocusedControlsWithoutATag()
    {
        RunUi(() =>
        {
            // Arrange
            var recorder = new ActionRecorder();
            var untagged = new Button { Content = "Untitled" };
            var window = new Window { Width = 1000, Height = 700, Content = untagged };
            window.Show();
            untagged.Focus();
            Dispatcher.UIThread.RunJobs();
            var surface = new AvaloniaBoardHostSurface(window);

            // Act
            surface.ShowView(MinimalView(), recorder.Actions);

            // Assert
            Assert.NotNull(ByTag<TextBox>(window, "filter"));
            window.Close();
        });
    }

    // Test kind: collaboration test (headless host loop).
    [Fact]
    public void HostLoopKeepsFilterFocusAndCaretWhileTypingTwoCharacters()
    {
        RunUi(() =>
        {
            // Arrange
            var directory = Path.Combine(
                Path.GetTempPath(),
                "board-typing-test-" + Guid.NewGuid().ToString("N"));
            var readyPath = Path.Combine(directory, "ready.json");
            var snapshots = new HostSnapshotPort(HostSnapshot());
            var client = new BoardClient(snapshots, new HostDetailPort());
            BoardView view = client.LoadInitial();
            var options = BoardHostOptions.Parse(["--ready-file", readyPath]);
            var window = new Window { Width = 1200, Height = 800 };
            var surface = new AvaloniaBoardHostSurface(window);
            var scheduler = new ManualHostScheduler();
            var controller = new BoardHostController(
                client,
                view,
                options,
                surface,
                scheduler,
                new FixedHostEnvironment(),
                new FixedHostDiagnostics());
            controller.Attach();
            window.Show();
            controller.Start();
            scheduler.RunPosted();
            TextBox filter = ByTag<TextBox>(window, "filter");
            filter.Focus();
            Dispatcher.UIThread.RunJobs();

            try
            {
                // Act
                window.KeyTextInput("a");
                window.KeyTextInput("l");

                // Assert
                TextBox current = ByTag<TextBox>(window, "filter");
                Assert.Equal("al", current.Text);
                Assert.True(current.IsFocused);
                Assert.Equal(2, current.CaretIndex);
                using var ready = JsonDocument.Parse(File.ReadAllText(readyPath));
                Assert.Equal("al", ready.RootElement.GetProperty("filter").GetString());
                Assert.Equal(1, ready.RootElement.GetProperty("cards").GetInt32());
            }
            finally
            {
                controller.Stop();
                window.Close();
                if (Directory.Exists(directory))
                {
                    Directory.Delete(directory, recursive: true);
                }
            }
        });
    }

    // Test kind: collaboration test (headless host composition).
    [Fact]
    public void CreateWindowWiresTheHostControllerToTheWindowEvents()
    {
        RunUi(() =>
        {
            // Arrange
            using var fixture = CreateStartupFixture();

            // Act
            Window window = AvaloniaBoardHost.CreateWindow(fixture.Startup, extras: null);
            window.Show();
            Dispatcher.UIThread.RunJobs();

            // Assert
            Assert.Equal(1440, window.Width);
            Assert.Equal(900, window.Height);
            Assert.Equal(960, window.MinWidth);
            Assert.Equal(600, window.MinHeight);
            Assert.Equal($"Fleet board — {Path.GetFileName(fixture.Temp.Root)}", window.Title);
            Assert.NotNull(ByTag<TextBox>(window, "filter"));
            window.Close();
        });
    }

    // Test kind: state-based unit/microtest (application composition).
    [Fact]
    public void BoardApplicationInitializeAddsFluentThemeAndSelectsDarkVariant()
    {
        RunUi(() =>
        {
            // Arrange
            using var fixture = CreateStartupFixture();
            var application = new BoardApplication(fixture.Startup, extras: null);

            // Act
            application.Initialize();

            // Assert
            Assert.Contains(application.Styles, style => style is FluentTheme);
            Assert.Equal(ThemeVariant.Dark, application.RequestedThemeVariant);
        });
    }

    // Test kind: state-based unit/microtest (application composition).
    [Fact]
    public void BoardApplicationInitializationCompletedAssignsTheBoardWindowToTheDesktopLifetime()
    {
        RunUi(() =>
        {
            // Arrange
            using var fixture = CreateStartupFixture();
            var application = new BoardApplication(fixture.Startup, extras: null);
            application.Initialize();
            using var lifetime = new ClassicDesktopStyleApplicationLifetime();
            application.ApplicationLifetime = lifetime;

            // Act
            application.OnFrameworkInitializationCompleted();

            // Assert
            Window window = Assert.IsType<Window>(lifetime.MainWindow);
            Assert.Equal($"Fleet board — {Path.GetFileName(fixture.Temp.Root)}", window.Title);
            Assert.NotNull(ByTag<TextBox>(window, "filter"));
        });
    }

    // Test kind: state-based unit/microtest (application composition).
    [Fact]
    public void BoardApplicationInitializationCompletedWithoutLifetimeCompletesWithNullLifetime()
    {
        RunUi(() =>
        {
            // Arrange
            using var fixture = CreateStartupFixture();
            var application = new BoardApplication(fixture.Startup, extras: null);
            application.Initialize();

            // Act
            Exception? exception = Record.Exception(application.OnFrameworkInitializationCompleted);

            // Assert
            Assert.Null(exception);
            Assert.Null(application.ApplicationLifetime);
        });
    }

    // Test kind: state-based unit/microtest (application factory).
    [Fact]
    public void ApplicationFactoryCreatesABoardApplication()
    {
        RunUi(() =>
        {
            // Arrange
            using var fixture = CreateStartupFixture();
            var factory = new BoardApplicationFactory(fixture.Startup, extras: null);

            // Act
            Application application = factory.Create();

            // Assert
            Assert.IsType<BoardApplication>(application);
        });
    }

    // Test kind: state-based unit/microtest (application factory).
    [Fact]
    public void ApplicationFactoryBuildsTheBoardWindowFromTheStartupComposition()
    {
        RunUi(() =>
        {
            // Arrange
            using var fixture = CreateStartupFixture();
            var factory = new BoardApplicationFactory(fixture.Startup, extras: null);
            using var lifetime = new ClassicDesktopStyleApplicationLifetime();
            BoardApplication application = factory.Create();
            application.ApplicationLifetime = lifetime;

            // Act
            application.OnFrameworkInitializationCompleted();

            // Assert
            Window window = Assert.IsType<Window>(lifetime.MainWindow);
            Assert.Equal($"Fleet board — {Path.GetFileName(fixture.Temp.Root)}", window.Title);
            Assert.NotNull(ByTag<TextBox>(window, "filter"));
        });
    }

    private static StartupFixture CreateStartupFixture() => new();

    private sealed class StartupFixture : IDisposable
    {
        public StartupFixture()
        {
            Temp = new TestBoardRoot();
            Temp.SeedWithFixture();
            Startup = BoardHostStartup.Create(
                ["--root", Temp.Root, "--refresh-ms", "50"],
                Temp.Root);
        }

        public TestBoardRoot Temp { get; }

        public BoardHostStartup Startup { get; }

        public void Dispose() => Temp.Dispose();
    }

    private static void RunUi(Action action) =>
        Session.Dispatch(action, CancellationToken.None).GetAwaiter().GetResult();

    private static BoardView RichView() => new(
        "Fleet board — demo",
        "demo",
        "Doing 1/2 · Ready 0",
        "Read-only board snapshot · 2 cards in 7 columns",
        "Sort: Priority Asc ↑",
        "Link sorts: on",
        true,
        "alpha",
        true,
        "offline",
        [
            new BoardColumnView(
                "doing",
                "DOING",
                2,
                "Sort In progress",
                "Priority",
                "Asc ↑",
                [
                    new BoardSortOptionView("default", "Default order", false),
                    new BoardSortOptionView("priority", "Priority", true),
                ],
                [
                    new BoardCardView(
                        "sample-task-01",
                        "Ship the board app",
                        "S · standard · P10 · reviews 1/2",
                        ["deps: sample-task-02", "blocked: waiting on review"],
                        ["lease expired"]),
                    new BoardCardView(
                        "sample-task-02",
                        "Second task",
                        "M · risky · P20 · reviews 0/1",
                        [],
                        []),
                ]),
            new BoardColumnView("ready", "READY", 0, "Sort Ready", "Sort", "", [new BoardSortOptionView("default", "Default order", true)], []),
            new BoardColumnView("review", "REVIEW", 0, "Sort Review", "Sort", "", [new BoardSortOptionView("default", "Default order", true)], []),
            new BoardColumnView("blocked", "BLOCKED", 0, "Sort Blocked", "Sort", "", [new BoardSortOptionView("default", "Default order", true)], []),
            new BoardColumnView("backlog", "BACKLOG", 0, "Sort Backlog", "Sort", "", [new BoardSortOptionView("default", "Default order", true)], []),
            new BoardColumnView("done", "DONE", 0, "Sort Done", "Sort", "", [new BoardSortOptionView("default", "Default order", true)], []),
            new BoardColumnView("other", "OTHER", 0, "Sort Other", "Sort", "", [new BoardSortOptionView("default", "Default order", true)], []),
        ],
        new BoardTaskDetailView(
            "sample-task-01",
            "doing",
            "Ship the board app",
            [
                new BoardDetailMetaGroupView(
                    "task",
                    "Task",
                    [new BoardDetailFieldView("Priority", "P10"), new BoardDetailFieldView("Size", "S")]),
                new BoardDetailMetaGroupView(
                    "timeline",
                    "Timeline",
                    [new BoardDetailFieldView("Created", "2026-01-01 08:00:00")]),
                new BoardDetailMetaGroupView(
                    "code",
                    "Code",
                    [
                        new BoardDetailFieldView("Head", "abcdef123456789…"),
                        new BoardDetailFieldView("Branch", "fleet/sample-task-01"),
                        new BoardDetailFieldView("Touches", "plugin/src/a.ts, plugin/src/b.ts"),
                    ]),
                new BoardDetailMetaGroupView(
                    "tracking",
                    "Tracking",
                    [new BoardDetailFieldView("Attempts", "1"), new BoardDetailFieldView("Remote reference", "—")]),
            ],
            [
                new BoardDetailSectionView("blocked", "BLOCKED", ["waiting on review"]),
                new BoardDetailSectionView("acceptance", "Acceptance", ["Acceptance criteria"]),
            ]));

    private static BoardView TerminalLaneView() => new(
        "Fleet board — demo",
        "demo",
        "summary",
        "Read-only board snapshot · 2 cards in 8 columns",
        "Sort: Last changed Desc ↓",
        "Link sorts: on",
        true,
        string.Empty,
        false,
        null,
        [
            new BoardColumnView("doing", "DOING", 0, "Sort In progress", "Last changed", "Desc ↓", [new BoardSortOptionView("updated", "Last changed", true)], []),
            new BoardColumnView("ready", "READY", 0, "Sort Ready", "Last changed", "Desc ↓", [new BoardSortOptionView("updated", "Last changed", true)], []),
            new BoardColumnView("review", "REVIEW", 0, "Sort Review", "Last changed", "Desc ↓", [new BoardSortOptionView("updated", "Last changed", true)], []),
            new BoardColumnView("blocked", "BLOCKED", 0, "Sort Blocked", "Last changed", "Desc ↓", [new BoardSortOptionView("updated", "Last changed", true)], []),
            new BoardColumnView("backlog", "BACKLOG", 0, "Sort Backlog", "Last changed", "Desc ↓", [new BoardSortOptionView("updated", "Last changed", true)], []),
            new BoardColumnView("done", "DONE", 0, "Sort Done", "Last changed", "Desc ↓", [new BoardSortOptionView("updated", "Last changed", true)], []),
            new BoardColumnView(
                "cancelled",
                "CANCELLED",
                1,
                "Sort Cancelled",
                "Last changed",
                "Desc ↓",
                [new BoardSortOptionView("updated", "Last changed", true)],
                [new BoardCardView("sample-task-06", "Cancelled card", "S · standard · P10 · reviews 0/1", [], [])]),
            new BoardColumnView(
                "archived",
                "ARCHIVED",
                1,
                "Sort Archived",
                "Last changed",
                "Desc ↓",
                [new BoardSortOptionView("updated", "Last changed", true)],
                [new BoardCardView("sample-task-08", "Archived card", "S · standard · P20 · reviews 0/1", [], [])]),
        ],
        null);

    private static BoardView EightColumnView() => BoardViewBuilder.Build(
        new BoardSnapshot(
            "/work/demo",
            "demo",
            "summary",
            [
                new BoardColumnSnapshot("doing", "DOING", [HostCard("sample-task-01", "Doing task")]),
                new BoardColumnSnapshot("ready", "READY", []),
                new BoardColumnSnapshot("review", "REVIEW", []),
                new BoardColumnSnapshot("blocked", "BLOCKED", []),
                new BoardColumnSnapshot("backlog", "BACKLOG", []),
                new BoardColumnSnapshot("done", "DONE", []),
                new BoardColumnSnapshot("cancelled", "CANCELLED", []),
                new BoardColumnSnapshot("archived", "ARCHIVED", []),
            ]));

    private static BoardView MinimalView() => new(
        "Fleet board — demo",
        "demo",
        "summary",
        "Read-only board snapshot · 0 cards in 1 columns",
        "Sort: Default order",
        "Link sorts: on",
        true,
        string.Empty,
        false,
        null,
        [
            new BoardColumnView(
                "doing",
                "DOING",
                0,
                "Sort In progress",
                "Default order",
                string.Empty,
                [
                    new BoardSortOptionView("default", "Default order", true),
                    new BoardSortOptionView("priority", "Priority", false),
                ],
                []),
        ],
        null);

    private static IEnumerable<Control> Descendants(Control root)
    {
        yield return root;
        IEnumerable<Control> children = root switch
        {
            Panel panel => panel.Children.OfType<Control>(),
            Decorator decorator when decorator.Child is not null => [decorator.Child],
            ContentControl content when content.Content is Control child => [child],
            _ => [],
        };
        foreach (Control child in children)
        {
            foreach (Control descendant in Descendants(child))
            {
                yield return descendant;
            }
        }
    }

    private static T ByTag<T>(Control root, string tag)
        where T : Control =>
        Assert.Single(
            Descendants(root).OfType<T>(),
            control => Equals(control.Tag, tag));

    private static void Click(Button button) =>
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static BoardView TallView()
    {
        BoardCardView[] cards = Enumerable.Range(1, 30)
            .Select(index => new BoardCardView(
                $"sample-task-{index:00}",
                $"Task {index}",
                "S · standard · P10 · reviews 0/1",
                ["deps: sample-task-01"],
                []))
            .ToArray();
        BoardTaskDetailView detail = RichView().Detail! with
        {
            Sections =
            [
                new BoardDetailSectionView(
                    "acceptance",
                    "Acceptance",
                    Enumerable.Repeat("Acceptance criterion line", 40).ToArray()),
            ],
        };
        return RichView() with
        {
            Columns =
            [
                new BoardColumnView(
                    "doing",
                    "DOING",
                    30,
                    "Sort In progress",
                    "Last changed",
                    "Desc ↓",
                    [
                        new BoardSortOptionView("default", "Default order", false),
                        new BoardSortOptionView("updated", "Last changed", true),
                    ],
                    cards),
            ],
            Detail = detail,
        };
    }

    private static BoardSnapshot HostSnapshot() =>
        new(
            "/work/demo",
            "demo",
            "Doing 2/2 · Ready 0",
            [
                new BoardColumnSnapshot(
                    "doing",
                    "DOING",
                    [
                        HostCard("sample-task-01", "Alpha task"),
                        HostCard("sample-task-02", "Zeta task"),
                    ]),
            ]);

    private static BoardCardSnapshot HostCard(string id, string title) =>
        new(
            id,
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
            "worker",
            [],
            "2026-01-01T08:00:00Z",
            "2026-01-01T12:00:00Z",
            null,
            null);

    private sealed class HostSnapshotPort(BoardSnapshot snapshot) : IBoardSnapshotReadPort
    {
        public BoardSnapshot Read() => snapshot;
    }

    private sealed class HostDetailPort : IBoardTaskDetailReadPort
    {
        public BoardTaskDetailSnapshot Read(string taskId) =>
            throw new InvalidOperationException("detail not configured in this host test");
    }

    private sealed class ManualHostScheduler : IBoardHostScheduler
    {
        public List<Action> Posted { get; } = [];

        public IBoardHostTimer Schedule(TimeSpan interval, Action tick) => new NoOpTimer();

        public void Post(Action action) => Posted.Add(action);

        public void RunOnce(TimeSpan delay, Action action)
        {
        }

        public void RunPosted()
        {
            foreach (Action action in Posted.ToArray())
            {
                action();
            }
        }
    }

    private sealed class NoOpTimer : IBoardHostTimer
    {
        public void Start()
        {
        }

        public void Halt()
        {
        }
    }

    private sealed class FixedHostEnvironment : IBoardHostEnvironment
    {
        public int ProcessId => 5151;

        public DateTimeOffset UtcNow => new(2026, 1, 2, 0, 0, 0, TimeSpan.Zero);
    }

    private sealed class FixedHostDiagnostics : IBoardHostDiagnostics
    {
        public void Report(string message, Exception exception)
        {
        }
    }

    private sealed class ActionRecorder
    {
        public List<string?> SetFilters { get; } = [];

        public int ClearFilterCalls { get; private set; }

        public int ToggleSyncCalls { get; private set; }

        public int RefreshCalls { get; private set; }

        public int CloseDetailCalls { get; private set; }

        public List<(string Column, string Choice)> ChooseSortCalls { get; } = [];

        public List<string> FlipSortCalls { get; } = [];

        public List<string> OpenDetailCalls { get; } = [];

        public BoardViewActions Actions => new(
            ChooseSort: (column, choice) => ChooseSortCalls.Add((column, choice)),
            FlipSort: column => FlipSortCalls.Add(column),
            ToggleSync: () => ToggleSyncCalls++,
            SetFilter: query => SetFilters.Add(query),
            ClearFilter: () => ClearFilterCalls++,
            Refresh: () => RefreshCalls++,
            OpenDetail: taskId => OpenDetailCalls.Add(taskId),
            CloseDetail: () => CloseDetailCalls++);
    }

    // Test kind: state-based unit/microtest (open/import render projection).
    [Fact]
    public void OpenAdapterRendersWelcomeChoicesRestoreCardAndEmptyRecents()
    {
        RunUi(() =>
        {
            // Arrange
            var recorder = new FleetOpenActionRecorder();
            FleetOpenView view = OpenWelcomeView(restoreEnabled: false, []);

            // Act
            Control content = AvaloniaFleetOpenAdapter.BuildContent(view, recorder.Actions);

            // Assert
            Grid root = Assert.IsType<Grid>(content);
            Assert.Same(AvaloniaThemePalettes.Dark.Canvas, root.Background);
            Assert.Equal("Welcome to Fleet", ByTag<TextBlock>(content, "welcome-heading").Text);
            Assert.Contains("No last Fleet yet", ByTag<TextBlock>(content, "restore-description").Text, StringComparison.Ordinal);
            Assert.NotNull(ByTag<Border>(content, "recent-empty"));
            Assert.NotNull(ByTag<Border>(content, "restore-card"));
            Button preferences = ByTag<Button>(content, "preferences");
            Assert.True(preferences.IsEnabled);
            Button chooseFolder = ByTag<Button>(content, "open-folder");
            Assert.Equal("Choose Folder…", chooseFolder.Content);
            Assert.Equal("Choose Archive…", ByTag<Button>(content, "choose-archive").Content);
        });
    }

    // Test kind: state-based unit/microtest (open/import render projection).
    [Fact]
    public void OpenAdapterWelcomePreferencesButtonInvokesShowPreferences()
    {
        RunUi(() =>
        {
            // Arrange
            var recorder = new FleetOpenActionRecorder();
            FleetOpenView view = OpenWelcomeView(restoreEnabled: false, []);
            Control content = AvaloniaFleetOpenAdapter.BuildContent(view, recorder.Actions);

            // Act
            Click(ByTag<Button>(content, "preferences"));

            // Assert
            Assert.Equal(1, recorder.ShowPreferencesCalls);
            Assert.Equal(0, recorder.ChooseFolderCalls);
            Assert.Equal(0, recorder.ChooseArchiveCalls);
        });
    }

    // Test kind: state-based unit/microtest (open/import render projection).
    [Fact]
    public void OpenAdapterWelcomeOpenFolderButtonInvokesChooseFolder()
    {
        RunUi(() =>
        {
            // Arrange
            var recorder = new FleetOpenActionRecorder();
            FleetOpenView view = OpenWelcomeView(restoreEnabled: false, []);
            Control content = AvaloniaFleetOpenAdapter.BuildContent(view, recorder.Actions);

            // Act
            Click(ByTag<Button>(content, "open-folder"));

            // Assert
            Assert.Equal(1, recorder.ChooseFolderCalls);
            Assert.Equal(0, recorder.ShowPreferencesCalls);
            Assert.Equal(0, recorder.ChooseArchiveCalls);
        });
    }

    // Test kind: state-based unit/microtest (open/import render projection).
    [Fact]
    public void OpenAdapterWelcomeChooseArchiveButtonInvokesChooseArchive()
    {
        RunUi(() =>
        {
            // Arrange
            var recorder = new FleetOpenActionRecorder();
            FleetOpenView view = OpenWelcomeView(restoreEnabled: false, []);
            Control content = AvaloniaFleetOpenAdapter.BuildContent(view, recorder.Actions);

            // Act
            Click(ByTag<Button>(content, "choose-archive"));

            // Assert
            Assert.Equal(1, recorder.ChooseArchiveCalls);
            Assert.Equal(0, recorder.ShowPreferencesCalls);
            Assert.Equal(0, recorder.ChooseFolderCalls);
        });
    }
    // Test kind: state-based unit/microtest (open/import render projection).
    [Fact]
    public void OpenAdapterRendersEnabledRestoreAndRecentStatusRows()
    {
        RunUi(() =>
        {
            // Arrange
            var recorder = new FleetOpenActionRecorder();
            FleetOpenRecentView available = new("/workspace/alder", "Alder", "~/alder", "4 tasks", "Available", FleetOpenTone.Success, true, false);
            FleetOpenRecentView empty = new("/workspace/empty", "Empty", "~/empty", "0 tasks", "Empty board", FleetOpenTone.Neutral, true, false);
            FleetOpenRecentView readOnly = new("/workspace/ro", "RO", "~/ro", "1 tasks · Read-only", "Read-only", FleetOpenTone.Warning, true, false);
            FleetOpenRecentView missing = new("/workspace/missing", "Missing", "~/missing", "no board", "Folder missing", FleetOpenTone.Danger, false, true);
            FleetOpenRecentView corrupt = new("/workspace/corrupt", "Corrupt", "~/corrupt", "bad", "Board unreadable", FleetOpenTone.Danger, false, false);
            FleetOpenView view = OpenWelcomeView(
                restoreEnabled: true,
                [available, empty, readOnly, missing, corrupt]);

            // Act
            Control content = AvaloniaFleetOpenAdapter.BuildContent(view, recorder.Actions);

            // Assert
            Assert.Contains("Reopen the workspace", ByTag<TextBlock>(content, "restore-description").Text, StringComparison.Ordinal);
            Assert.Equal("Restore Alder", ByTag<Button>(content, "restore-last").Content);
            Assert.Equal("✓ Available", Descendants(content).OfType<TextBlock>().Single(text => text.Text == "✓ Available").Text);
            Assert.Equal("○ Empty board", Descendants(content).OfType<TextBlock>().Single(text => text.Text == "○ Empty board").Text);
            Assert.Equal("▲ Read-only", Descendants(content).OfType<TextBlock>().Single(text => text.Text == "▲ Read-only").Text);
            Assert.Equal("! Folder missing", Descendants(content).OfType<TextBlock>().Single(text => text.Text == "! Folder missing").Text);
            Assert.NotNull(ByTag<TextBlock>(content, "recent-note:/workspace/missing"));
            Assert.NotNull(ByTag<TextBlock>(content, "recent-path:/workspace/alder"));
            Assert.NotNull(ByTag<Button>(content, "recent-open:/workspace/alder"));
            Assert.DoesNotContain(Descendants(content).OfType<Button>(), button => Equals(button.Tag, "recent-remove:/workspace/alder"));
            Assert.NotNull(ByTag<Button>(content, "recent-remove:/workspace/missing"));
            Assert.NotNull(ByTag<Button>(content, "recent-locate:/workspace/missing"));
            Assert.NotNull(ByTag<Button>(content, "recent-remove:/workspace/corrupt"));
            Assert.NotNull(ByTag<Button>(content, "recent-locate:/workspace/corrupt"));
            Assert.Same(AvaloniaThemePalettes.Dark.StatusDanger, ByTag<Border>(content, "recent-row:/workspace/missing").BorderBrush);
            Assert.Same(AvaloniaThemePalettes.Dark.BorderSubtle, ByTag<Border>(content, "recent-row:/workspace/alder").BorderBrush);
        });
    }

    // Test kind: state-based unit/microtest (open/import render projection).
    [Theory]
    [InlineData("restore-last")]
    [InlineData("recent-open:/workspace/alder")]
    [InlineData("recent-remove:/workspace/missing")]
    [InlineData("recent-locate:/workspace/missing")]
    public void OpenAdapterWelcomeActionButtonsInvokeOnlyTheirCallback(string tag)
    {
        RunUi(() =>
        {
            // Arrange
            var recorder = new FleetOpenActionRecorder();
            FleetOpenRecentView available = new("/workspace/alder", "Alder", "~/alder", "4 tasks", "Available", FleetOpenTone.Success, true, false);
            FleetOpenRecentView missing = new("/workspace/missing", "Missing", "~/missing", "no board", "Folder missing", FleetOpenTone.Danger, false, true);
            FleetOpenView view = OpenWelcomeView(restoreEnabled: true, [available, missing]);
            Control content = AvaloniaFleetOpenAdapter.BuildContent(view, recorder.Actions);

            // Act
            Click(ByTag<Button>(content, tag));

            // Assert
            Assert.Equal(tag == "restore-last" ? 1 : 0, recorder.RestoreLastCalls);
            Assert.Equal(tag == "recent-open:/workspace/alder" ? ["/workspace/alder"] : [], recorder.OpenRecentCalls);
            Assert.Equal(tag == "recent-remove:/workspace/missing" ? ["/workspace/missing"] : [], recorder.RemoveRecentCalls);
            Assert.Equal(tag == "recent-locate:/workspace/missing" ? ["/workspace/missing"] : [], recorder.LocateRecentCalls);
        });
    }
    // Test kind: state-based unit/microtest (open/import mockup parity).
    [Fact]
    public void OpenAdapterWelcomeDisabledMatchesMockupIconsLayoutEmptyStateAndElevations()
    {
        RunUi(() =>
        {
            // Arrange
            var recorder = new FleetOpenActionRecorder();
            FleetOpenView disabled = OpenWelcomeView(restoreEnabled: false, []);

            // Act
            Control content = AvaloniaFleetOpenAdapter.BuildContent(disabled, recorder.Actions);

            // Assert
            AvaloniaThemeTokens tokens = AvaloniaThemePalettes.Dark;
            Assert.NotNull(ByTag<Border>(content, "choice-icon:restore"));
            Assert.NotNull(ByTag<Border>(content, "choice-icon:open-folder"));
            Assert.NotNull(ByTag<Border>(content, "choice-icon:import"));
            Assert.NotNull(ByTag<Border>(content, "recent-empty-icon"));
            Assert.Equal(32, ByTag<Border>(content, "choice-icon:restore").Width);
            Assert.Equal(32, ByTag<Border>(content, "choice-icon:restore").Height);
            Assert.Equal("No recent Fleets yet", ByTag<TextBlock>(content, "recent-empty-title").Text);
            Assert.Contains(
                "Open a folder or import an archive to get started",
                ByTag<TextBlock>(content, "recent-empty-description").Text,
                StringComparison.Ordinal);
            Avalonia.Controls.Shapes.Rectangle emptyBorder = ByTag<Avalonia.Controls.Shapes.Rectangle>(content, "recent-empty-border");
            Assert.NotNull(emptyBorder.StrokeDashArray);
            Assert.Equal(2, emptyBorder.StrokeDashArray.Count);
            Assert.Same(tokens.BorderSubtle, emptyBorder.Stroke);
            Assert.Contains(Descendants(content).OfType<TextBlock>(), text => text.Text == "CONTINUE · UNAVAILABLE");
            Assert.Contains(Descendants(content).OfType<TextBlock>(), text => text.Text == "OPEN EXISTING");
            Assert.Contains(Descendants(content).OfType<TextBlock>(), text => text.Text == "IMPORT");
            Assert.DoesNotContain(
                Descendants(content).OfType<TextBlock>(),
                text => text.Text is not null && (text.Text.Contains("Rank", StringComparison.Ordinal)
                    || text.Text.Contains("WithoutSchemaUpgrade", StringComparison.Ordinal)));
            Grid restoreLayout = ByTag<Grid>(content, "restore-layout");
            Assert.Equal(3, restoreLayout.ColumnDefinitions.Count);
            Button restore = ByTag<Button>(content, "restore-last");
            Border restoreOutline = Assert.IsType<Border>(restore.Parent);
            Assert.Equal(2, Grid.GetColumn(restoreOutline));
            Assert.Equal(HorizontalAlignment.Right, restoreOutline.HorizontalAlignment);
            Border disabledCard = ByTag<Border>(content, "restore-card");
            Assert.Same(tokens.Inset, disabledCard.Background);
            Assert.Equal(0, disabledCard.BoxShadow.Count);
            Assert.True(ByTag<Border>(content, "choice-open-folder").BoxShadow.Count > 0);
            Assert.True(ByTag<Border>(content, "choice-import").BoxShadow.Count > 0);
            Button preferences = ByTag<Button>(content, "preferences");
            Assert.Equal(Colors.Transparent, Assert.IsAssignableFrom<ISolidColorBrush>(preferences.Background).Color);
            Assert.Equal(Colors.Transparent, Assert.IsAssignableFrom<ISolidColorBrush>(preferences.BorderBrush).Color);
            Assert.Same(tokens.TextWeak, preferences.Foreground);
            Assert.Equal(AvaloniaDesign.Space12, preferences.Padding.Left);
            foreach (string tag in ChoiceButtonTags)
            {
                Button action = ByTag<Button>(content, tag);
                Border outline = Assert.IsType<Border>(action.Parent);
                Assert.Equal(HorizontalAlignment.Stretch, outline.HorizontalAlignment);
                Assert.Equal(HorizontalAlignment.Stretch, action.HorizontalAlignment);
            }
        });
    }

    // Test kind: state-based unit/microtest (open/import mockup parity).
    [Fact]
    public void OpenAdapterWelcomeEnabledRestoreUsesElevatedPanelAndContinueEyebrow()
    {
        RunUi(() =>
        {
            // Arrange
            var recorder = new FleetOpenActionRecorder();
            FleetOpenRecentView recent = new(
                "/workspace/alder",
                "Alder",
                "~/alder",
                "4 tasks",
                "Available",
                FleetOpenTone.Success,
                true,
                false);
            FleetOpenView enabled = OpenWelcomeView(restoreEnabled: true, [recent]);

            // Act
            Control enabledContent = AvaloniaFleetOpenAdapter.BuildContent(enabled, recorder.Actions);

            // Assert
            Border enabledCard = ByTag<Border>(enabledContent, "restore-card");
            Assert.Same(AvaloniaThemePalettes.Dark.Panel, enabledCard.Background);
            Assert.True(enabledCard.BoxShadow.Count > 0);
            Assert.Equal(0, ByTag<Border>(enabledContent, "recent-row:/workspace/alder").BoxShadow.Count);
            Assert.Contains(Descendants(enabledContent).OfType<TextBlock>(), text => text.Text == "CONTINUE");
        });
    }
    // Test kind: state-based unit/microtest (open/import light confirmation parity).
    [Fact]
    public void OpenAdapterRendersLightImportConfirmationWithSheetElevation()
    {
        RunUi(() =>
        {
            // Arrange
            var recorder = new FleetOpenActionRecorder();
            FleetOpenView confirm = FleetOpenPreviewViews.Create(FleetOpenPreviewViews.ImportConfirm);

            // Act
            Control content = AvaloniaFleetOpenAdapter.BuildContent(
                confirm,
                recorder.Actions,
                AvaloniaThemePalettes.Light);

            // Assert
            Grid root = Assert.IsType<Grid>(content);
            Assert.Same(AvaloniaThemePalettes.Light.Canvas, root.Background);
            Border sheet = ByTag<Border>(content, "sheet");
            Assert.Same(AvaloniaThemePalettes.Light.Panel, sheet.Background);
            Assert.True(sheet.BoxShadow.Count >= 2);
            Assert.NotNull(ByTag<Button>(content, "cancel"));
            Assert.NotNull(ByTag<Button>(content, "change-destination"));
            Assert.NotNull(ByTag<Button>(content, "confirm-import"));
            Assert.DoesNotContain(Descendants(content).OfType<TextBlock>(), text =>
                text.Text is not null && text.Text.Contains("Rank", StringComparison.Ordinal));
        });
    }

    // Test kind: state-based unit/microtest (open/import render projection).
    [Fact]
    public void OpenAdapterRendersOpeningLoadingWithIndeterminateProgressAndDisabledActions()
    {
        RunUi(() =>
        {
            // Arrange
            var recorder = new FleetOpenActionRecorder();
            FleetOpenView view = new(
                FleetOpenPage.Opening,
                "Fleet",
                "Open Folder · Opening",
                "Opening Alder…",
                "Reading the workspace without upgrading its schema. Nothing is written.",
                true,
                false,
                [],
                [],
                DisabledOpenRestore(),
                [],
                null,
                [
                    OpenButton("cancel", "Cancel", FleetOpenButtonKind.Secondary, false, false, false),
                    OpenButton("opening", "Opening…", FleetOpenButtonKind.Primary, false, true, false),
                ],
                string.Empty,
                null);

            // Act
            Control content = AvaloniaFleetOpenAdapter.BuildContent(view, recorder.Actions);

            // Assert
            Assert.Equal("Opening Alder…", ByTag<TextBlock>(content, "opening-heading").Text);
            ProgressBar progress = ByTag<ProgressBar>(content, "opening-progress");
            Assert.True(progress.IsIndeterminate);
            Assert.False(ByTag<Button>(content, "cancel").IsEnabled);
            Button busy = ByTag<Button>(content, "opening");
            Assert.Equal("◌ Opening…", busy.Content);
            Assert.False(busy.IsEnabled);
            Assert.False(ByTag<Button>(content, "preferences").IsEnabled);
            Click(busy);
            Assert.Equal(0, recorder.CancelCalls);
        });
    }

    // Test kind: state-based unit/microtest (open/import render projection).
    [Theory]
    [InlineData(FleetOpenPage.Verifying, "Checking archive…")]
    [InlineData(FleetOpenPage.RecentInspection, "Checking recent Fleets…")]
    public void OpenAdapterRendersLoadingStatesForArchiveVerificationAndRecentInspection(
        FleetOpenPage page,
        string heading)
    {
        RunUi(() =>
        {
            // Arrange
            var recorder = new FleetOpenActionRecorder();
            FleetOpenView view = new(
                page,
                "Fleet",
                "Loading",
                heading,
                "Checking without writing anything.",
                true,
                false,
                [],
                [],
                DisabledOpenRestore(),
                [],
                null,
                [
                    OpenButton("cancel", "Cancel", FleetOpenButtonKind.Secondary, false, false, false),
                    OpenButton("checking", "Checking…", FleetOpenButtonKind.Primary, false, true, false),
                ],
                string.Empty,
                null);

            // Act
            Control content = AvaloniaFleetOpenAdapter.BuildContent(view, recorder.Actions);

            // Assert
            Assert.Equal(heading, ByTag<TextBlock>(content, "loading-heading").Text);
            Assert.True(ByTag<ProgressBar>(content, "loading-progress").IsIndeterminate);
            Assert.False(ByTag<Button>(content, "cancel").IsEnabled);
            Button busy = ByTag<Button>(content, "checking");
            Assert.Equal("◌ Checking…", busy.Content);
            Assert.False(busy.IsEnabled);
        });
    }

    // Test kind: state-based unit/microtest (welcome default viewport).
    [Fact]
    public void OpenAdapterWelcomeEmptyRecentsFitsTheDefaultWindowViewport()
    {
        RunUi(() =>
        {
            // Arrange
            var recorder = new FleetOpenActionRecorder();
            FleetOpenView view = OpenWelcomeView(false, []);
            var window = new Window
            {
                Width = 700,
                Height = 660,
                Content = AvaloniaFleetOpenAdapter.BuildContent(view, recorder.Actions),
            };
            window.Show();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            // Act
            ScrollViewer scroll = ByTag<ScrollViewer>(window, "open-scroll");
            window.UpdateLayout();

            // Assert
            Assert.True(
                scroll.Extent.Height <= scroll.Viewport.Height,
                $"Welcome content extent {scroll.Extent.Height} exceeds viewport {scroll.Viewport.Height}.");
            Border empty = ByTag<Border>(window, "recent-empty");
            Assert.True(empty.IsEffectivelyVisible);
            Assert.True(empty.Bounds.Height > 0);
            window.Close();
        });
    }

    // Test kind: state-based unit/microtest (open/import render projection).
    [Fact]
    public void OpenAdapterRendersImportingSheetWithNoticesSummaryProgressAndActionNote()
    {
        RunUi(() =>
        {
            // Arrange
            var recorder = new FleetOpenActionRecorder();
            FleetOpenView importing = OpenSheetView(
                FleetOpenPage.Importing,
                "Import Archive · In progress",
                "Importing alder.zip…",
                isBusy: true,
                notices:
                [
                    new FleetOpenNotice(FleetOpenTone.Info, "Info", "info text"),
                    new FleetOpenNotice(FleetOpenTone.Success, "Success", "success text"),
                    new FleetOpenNotice(FleetOpenTone.Warning, "Warning", "warning text"),
                    new FleetOpenNotice(FleetOpenTone.Danger, "Danger", "danger text"),
                    new FleetOpenNotice(FleetOpenTone.Neutral, "Neutral", "neutral text"),
                ],
                summary:
                [
                    new FleetOpenSummaryRow("Destination", "/tmp/alder", "New folder"),
                    new FleetOpenSummaryRow("Writes", "Creates files"),
                ],
                import: new FleetOpenImportView(
                    "alder.zip",
                    "/tmp/alder.zip",
                    "schema 1 · 1 manifest entries, including .fleet/board.sqlite3.",
                    "/tmp/alder",
                    "New folder",
                    "Creates files",
                    false,
                    [],
                    [".fleet/board.sqlite3"],
                    "Importing archive into a new Fleet workspace…",
                    "Cancel is disabled while applying."),
                actionNote: "Cancel is disabled while applying.");

            // Act
            Control content = AvaloniaFleetOpenAdapter.BuildContent(importing, recorder.Actions);

            // Assert
            Assert.Equal("Importing alder.zip…", ByTag<TextBlock>(content, "sheet-heading").Text);
            Assert.Equal("◌ Importing archive into a new Fleet workspace…", ByTag<TextBlock>(content, "progress-label").Text);
            Assert.True(ByTag<ProgressBar>(content, "import-progress").IsIndeterminate);
            Assert.Equal("Cancel is disabled while applying.", ByTag<TextBlock>(content, "action-note").Text);
            Assert.Equal(5, Descendants(content).OfType<Border>().Count(border => border.Tag is string tag && tag.StartsWith("banner:", StringComparison.Ordinal)));
            Assert.NotNull(ByTag<Border>(content, "badge:Destination"));
            Assert.Equal(AvaloniaDesign.Mono, ByTag<TextBlock>(content, "summary:Destination").FontFamily);
            Assert.NotEqual(AvaloniaDesign.Mono, ByTag<TextBlock>(content, "summary:Writes").FontFamily);
        });
    }

    // Test kind: state-based unit/microtest (open/import render projection).
    [Fact]
    public void OpenAdapterRendersConfirmSheetWithoutProgressBannerNoteOrBadge()
    {
        RunUi(() =>
        {
            // Arrange
            var recorder = new FleetOpenActionRecorder();
            FleetOpenView confirm = OpenSheetView(
                FleetOpenPage.ImportConfirm,
                "Import Archive · Confirm",
                "Import “alder.zip”?",
                isBusy: false,
                notices: [],
                summary: [],
                import: new FleetOpenImportView(
                    "alder.zip",
                    "/tmp/alder.zip",
                    "contents",
                    "/tmp/alder",
                    "New folder",
                    "writes",
                    false,
                    [],
                    [],
                    string.Empty,
                    null));

            // Act
            Control confirmContent = AvaloniaFleetOpenAdapter.BuildContent(confirm, recorder.Actions);

            // Assert
            Assert.DoesNotContain(Descendants(confirmContent).OfType<TextBlock>(), text => Equals(text.Tag, "progress-label"));
            Assert.DoesNotContain(Descendants(confirmContent).OfType<Border>(), border => border.Tag is string tag && tag.StartsWith("banner:", StringComparison.Ordinal));
            Assert.DoesNotContain(Descendants(confirmContent).OfType<TextBlock>(), text => Equals(text.Tag, "action-note"));
            Assert.DoesNotContain(Descendants(confirmContent).OfType<Border>(), border => Equals(border.Tag, "badge:Destination"));
        });
    }

    // Test kind: state-based unit/microtest (open/import mockup parity).
    [Fact]
    public void OpenAdapterRendersSummaryBeforeNoticesOnImportConfirmAndBlockedSheets()
    {
        RunUi(() =>
        {
            // Arrange
            var recorder = new FleetOpenActionRecorder();
            FleetOpenView confirm = FleetOpenPreviewViews.Create(FleetOpenPreviewViews.ImportConfirm);
            FleetOpenView blocked = FleetOpenPreviewViews.Create(FleetOpenPreviewViews.ImportBlocked);

            // Act
            Control confirmContent = AvaloniaFleetOpenAdapter.BuildContent(confirm, recorder.Actions);
            Control blockedContent = AvaloniaFleetOpenAdapter.BuildContent(blocked, recorder.Actions);

            // Assert
            Assert.True(confirm.SummaryBeforeNotices);
            Assert.True(blocked.SummaryBeforeNotices);
            foreach (Control content in new[] { confirmContent, blockedContent })
            {
                Border sheet = ByTag<Border>(content, "sheet");
                var stack = Assert.IsType<StackPanel>(sheet.Child);
                List<Control> children = [.. stack.Children];
                int summaryIndex = children.FindIndex(child => child is Border border && Equals(border.Tag, "summary"));
                int noticeIndex = children.FindIndex(child => child is Border border && border.Tag is string tag && tag.StartsWith("banner:", StringComparison.Ordinal));
                Assert.True(summaryIndex >= 0);
                Assert.True(noticeIndex > summaryIndex);
            }
        });
    }
    // Test kind: state-based unit/microtest (open/import render projection).
    [Theory]
    [InlineData(FleetOpenPage.Welcome, FleetOpenTone.Neutral)]
    [InlineData(FleetOpenPage.Opening, FleetOpenTone.Info)]
    [InlineData(FleetOpenPage.Verifying, FleetOpenTone.Info)]
    [InlineData(FleetOpenPage.RecentInspection, FleetOpenTone.Info)]
    [InlineData(FleetOpenPage.Preferences, FleetOpenTone.Info)]
    [InlineData(FleetOpenPage.FolderValidation, FleetOpenTone.Danger)]
    [InlineData(FleetOpenPage.BoardReadFailure, FleetOpenTone.Danger)]
    [InlineData(FleetOpenPage.ReadOnly, FleetOpenTone.Warning)]
    [InlineData(FleetOpenPage.ImportConfirm, FleetOpenTone.Info)]
    [InlineData(FleetOpenPage.ImportBlocked, FleetOpenTone.Warning)]
    [InlineData(FleetOpenPage.Importing, FleetOpenTone.Info)]
    [InlineData(FleetOpenPage.ImportSuccess, FleetOpenTone.Success)]
    [InlineData(FleetOpenPage.ImportError, FleetOpenTone.Danger)]
    public void PageToneMapsEveryPageToItsSemanticTone(FleetOpenPage page, FleetOpenTone expected)
    {
        Assert.Equal(expected, AvaloniaFleetOpenAdapter.PageTone(page));
    }

    // Test kind: state-based unit/microtest (open/import render projection).
    [Theory]
    [InlineData(FleetOpenPage.Preferences, FleetOpenTone.Info, "●")]
    [InlineData(FleetOpenPage.ReadOnly, FleetOpenTone.Warning, "!")]
    [InlineData(FleetOpenPage.ImportSuccess, FleetOpenTone.Success, "✓")]
    [InlineData(FleetOpenPage.FolderValidation, FleetOpenTone.Danger, "!")]
    [InlineData(FleetOpenPage.BoardReadFailure, FleetOpenTone.Danger, "!")]
    [InlineData(FleetOpenPage.ImportConfirm, FleetOpenTone.Info, "")]
    [InlineData(FleetOpenPage.ImportBlocked, FleetOpenTone.Warning, "!")]
    [InlineData(FleetOpenPage.Importing, FleetOpenTone.Info, "◌")]
    [InlineData(FleetOpenPage.ImportError, FleetOpenTone.Danger, "!")]
    [InlineData((FleetOpenPage)999, FleetOpenTone.Danger, "!")]
    public void OpenAdapterRendersSheetPageTonesAndPreferencesCopy(
        FleetOpenPage page,
        FleetOpenTone expectedTone,
        string expectedGlyph)
    {
        RunUi(() =>
        {
            // Arrange
            var recorder = new FleetOpenActionRecorder();
            FleetOpenView view = OpenSheetView(page, "Eyebrow", "Heading", false, [], [], null);
            AvaloniaThemeTokens tokens = AvaloniaThemePalettes.Dark;
            (IBrush foreground, IBrush background) = expectedTone switch
            {
                FleetOpenTone.Info => (tokens.StatusInfo, tokens.StatusInfoBg),
                FleetOpenTone.Success => (tokens.StatusSuccess, tokens.StatusSuccessBg),
                FleetOpenTone.Warning => (tokens.StatusWarn, tokens.StatusWarnBg),
                FleetOpenTone.Neutral => (tokens.StatusNeutral, tokens.Inset),
                _ => (tokens.StatusDanger, tokens.StatusDangerBg),
            };

            // Act
            Control content = AvaloniaFleetOpenAdapter.BuildContent(view, recorder.Actions);

            // Assert
            Assert.Equal("Heading", ByTag<TextBlock>(content, "sheet-heading").Text);
            Assert.False(ByTag<Button>(content, "preferences").IsEnabled);
            Assert.Equal(
                page == FleetOpenPage.Preferences,
                Descendants(content).OfType<TextBlock>().Any(text => text.Text == "Saved outside every workspace repository."));
            Border icon = ByTag<Border>(content, "sheet-icon");
            Assert.Same(background, icon.Background);
            Assert.Same(foreground, icon.BorderBrush);
            Control glyphControl = ByTag<Control>(content, "sheet-glyph");
            if (page == FleetOpenPage.ImportConfirm)
            {
                Avalonia.Controls.Shapes.Path download = Assert.IsType<Avalonia.Controls.Shapes.Path>(glyphControl);
                Assert.Same(foreground, download.Stroke);
            }
            else
            {
                TextBlock glyph = Assert.IsType<TextBlock>(glyphControl);
                Assert.Equal(expectedGlyph, glyph.Text);
                Assert.Same(foreground, glyph.Foreground);
            }
        });
    }
    // Test kind: collaboration test (open/import button wiring).
    [Fact]
    public void OpenAdapterWiresEverySheetButtonKeyAndFocusRingLifecycle()
    {
        RunUi(() =>
        {
            // Arrange
            var recorder = new FleetOpenActionRecorder();
            FleetOpenView view = OpenSheetView(
                FleetOpenPage.FolderValidation,
                "Eyebrow",
                "Validation",
                false,
                [],
                [],
                null) with
            {
                Buttons =
                [
                    OpenButton("cancel", "Cancel", FleetOpenButtonKind.Secondary, true, false, false),
                    OpenButton("back", "Back", FleetOpenButtonKind.Secondary, true, false, false),
                    OpenButton("choose-folder", "Another folder", FleetOpenButtonKind.Primary, true, false, false),
                    OpenButton("choose-archive", "Another archive", FleetOpenButtonKind.Secondary, true, false, false),
                    OpenButton("restore-last", "Restore", FleetOpenButtonKind.Secondary, true, false, false),
                    OpenButton("try-again", "Retry", FleetOpenButtonKind.Primary, true, false, false),
                    OpenButton("open-read-only", "Open read-only", FleetOpenButtonKind.Primary, true, false, false),
                    OpenButton("change-destination", "Change", FleetOpenButtonKind.Secondary, true, false, false),
                    OpenButton("confirm-import", "Import", FleetOpenButtonKind.Primary, true, false, false),
                    OpenButton("open-imported", "Open", FleetOpenButtonKind.Primary, true, false, false),
                    OpenButton("done", "Done", FleetOpenButtonKind.Secondary, true, false, false),
                    OpenButton("unknown", "Unknown", FleetOpenButtonKind.Secondary, true, false, false),
                ],
            };
            var window = new Window { Width = 900, Height = 800, Content = AvaloniaFleetOpenAdapter.BuildContent(view, recorder.Actions) };
            window.Show();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            // Act
            Button cancel = ByTag<Button>(window, "cancel");
            Border cancelOutline = Assert.IsType<Border>(cancel.Parent);
            cancel.Focus();
            Dispatcher.UIThread.RunJobs();
            Assert.Same(AvaloniaThemePalettes.Dark.FocusRing, cancelOutline.BorderBrush);
            Assert.Equal(2, cancelOutline.BorderThickness.Left);
            Assert.Equal(2, cancelOutline.Padding.Left);
            Assert.Same(AvaloniaThemePalettes.Dark.BorderControl, cancel.BorderBrush);
            Assert.Equal(1, cancel.BorderThickness.Left);
            ByTag<Button>(window, "back").Focus();
            Dispatcher.UIThread.RunJobs();

            // Assert
            Assert.Same(Brushes.Transparent, cancelOutline.BorderBrush);
            Assert.Same(AvaloniaThemePalettes.Dark.BorderControl, cancel.BorderBrush);
            Assert.Equal(1, cancel.BorderThickness.Left);
            foreach (string key in OpenSheetButtonKeys)
            {
                Click(ByTag<Button>(window, key));
            }

            Assert.Equal(1, recorder.CancelCalls);
            Assert.Equal(1, recorder.BackCalls);
            Assert.Equal(1, recorder.ChooseAnotherFolderCalls);
            Assert.Equal(1, recorder.ChooseAnotherArchiveCalls);
            Assert.Equal(1, recorder.RestoreLastCalls);
            Assert.Equal(1, recorder.RetryImportCalls);
            Assert.Equal(0, recorder.TryAgainCalls);
            Assert.Equal(1, recorder.OpenReadOnlyCalls);
            Assert.Equal(1, recorder.ChangeDestinationCalls);
            Assert.Equal(1, recorder.ConfirmImportCalls);
            Assert.Equal(1, recorder.OpenImportedCalls);
            Assert.Equal(1, recorder.DoneCalls);
            window.Close();
        });
    }

    // Test kind: collaboration test (open/import primary focus outline in light appearance).
    [Fact]
    public void OpenAdapterDrawsOutsideFocusOutlineForPrimaryButtonInLightAppearance()
    {
        RunUi(() =>
        {
            // Arrange
            var recorder = new FleetOpenActionRecorder();
            FleetOpenView view = OpenSheetView(
                FleetOpenPage.ImportConfirm,
                "Import Archive · Confirm",
                "Import “alder.zip”?",
                false,
                [],
                [],
                null) with
            {
                Buttons =
                [
                    OpenButton("cancel", "Cancel", FleetOpenButtonKind.Secondary, true, false, false),
                    OpenButton("confirm-import", "Import Archive", FleetOpenButtonKind.Primary, true, false, false),
                ],
            };
            var window = new Window
            {
                Width = 900,
                Height = 800,
                Content = AvaloniaFleetOpenAdapter.BuildContent(
                    view,
                    recorder.Actions,
                    AvaloniaThemePalettes.Light),
            };
            window.Show();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            Button primary = ByTag<Button>(window, "confirm-import");
            Border outline = Assert.IsType<Border>(primary.Parent);
            Assert.Same(Brushes.Transparent, outline.BorderBrush);

            // Act
            primary.Focus();
            Dispatcher.UIThread.RunJobs();

            // Assert
            Assert.Same(AvaloniaThemePalettes.Light.FocusRing, outline.BorderBrush);
            Assert.NotSame(AvaloniaThemePalettes.Light.Accent, outline.BorderBrush);
            Assert.Same(AvaloniaThemePalettes.Light.Accent, primary.Background);
            Assert.Equal(2, outline.BorderThickness.Left);
            Assert.Equal(2, outline.Padding.Left);
            Assert.Equal(1, primary.BorderThickness.Left);
            window.Close();
        });
    }

    // Test kind: collaboration test (open/import button wiring).
    [Fact]
    public void OpenAdapterRoutesReadFailureTryAgainAndTreeFallback()
    {
        RunUi(() =>
        {
            // Arrange
            var recorder = new FleetOpenActionRecorder();
            FleetOpenView view = OpenSheetView(
                FleetOpenPage.BoardReadFailure,
                "Open · Read failed",
                "Couldn’t read",
                false,
                [],
                [],
                null) with
            {
                Buttons = [OpenButton("try-again", "Try Again", FleetOpenButtonKind.Primary, true, false, false)],
            };

            // Act
            Control content = AvaloniaFleetOpenAdapter.BuildContent(view, recorder.Actions);
            Click(ByTag<Button>(content, "try-again"));

            // Assert
            Assert.Equal(1, recorder.TryAgainCalls);
            Assert.Equal(0, recorder.RetryImportCalls);
        });
    }

    // Test kind: state-based unit/microtest (light parity and palette conversion).
    [Fact]
    public void OpenAdapterRendersWithTheLightPaletteAndOklchConversionProducesRgb()
    {
        RunUi(() =>
        {
            // Arrange
            var recorder = new FleetOpenActionRecorder();
            FleetOpenView view = OpenWelcomeView(restoreEnabled: false, []);

            // Act
            Control content = AvaloniaFleetOpenAdapter.BuildContent(view, recorder.Actions, AvaloniaThemePalettes.Light);

            // Assert
            Grid root = Assert.IsType<Grid>(content);
            Assert.Same(AvaloniaThemePalettes.Light.Canvas, root.Background);
            var color = Assert.IsType<SolidColorBrush>(AvaloniaThemePalettes.Light.TextBase).Color;
            Assert.InRange(color.R, (byte)1, (byte)254);
        });
    }

    // Test kind: state-based unit/microtest (picker adapters).
    [Fact]
    public async Task AvaloniaFleetPickerMapsCancelledSelectedAndNonLocalOutcomes()
    {
        await Session.Dispatch(
            async () =>
            {
                var window = new Window();
                window.Show();
                var picker = new AvaloniaFleetPicker(window);
                FleetPickResult folder = await picker.PickFolderAsync(null);
                FleetPickResult archive = await picker.PickArchiveAsync("/tmp");
                Assert.Equal(FleetPickOutcome.Cancelled, folder.Outcome);
                Assert.Equal(FleetPickOutcome.Cancelled, archive.Outcome);
                window.Close();
                return true;
            },
            CancellationToken.None);

        var selectedPicker = new AvaloniaFleetPicker(
            _ => Task.FromResult<IReadOnlyList<string?>>(["/tmp/alder"]),
            _ => Task.FromResult<IReadOnlyList<string?>>([null]));
        FleetPickResult selected = await selectedPicker.PickFolderAsync("/tmp");
        FleetPickResult notLocal = await selectedPicker.PickArchiveAsync("/tmp");
        Assert.Equal(FleetPickOutcome.Selected, selected.Outcome);
        Assert.Equal("/tmp/alder", selected.Path);
        Assert.Equal(FleetPickOutcome.NotLocal, notLocal.Outcome);

        var cancelledPicker = new AvaloniaFleetPicker(
            _ => Task.FromResult<IReadOnlyList<string?>>([]),
            _ => Task.FromResult<IReadOnlyList<string?>>([string.Empty]));
        FleetPickResult folderCancelled = await cancelledPicker.PickFolderAsync(null);
        FleetPickResult archiveNotLocal = await cancelledPicker.PickArchiveAsync(null);
        Assert.Equal(FleetPickOutcome.Cancelled, folderCancelled.Outcome);
        Assert.Equal(FleetPickOutcome.NotLocal, archiveNotLocal.Outcome);
    }

    // Test kind: collaboration test (headless open window).
    [Fact]
    public async Task OpenWindowPicksAFolderInspectsOffThreadAndShowsTheBoard()
    {
        await Session.Dispatch(
            async () =>
            {
                // Arrange
                var temp = new TestBoardRoot();
                temp.SeedWithFixture();
                var harness = new OpenWindowHarness(temp.Root, withBoard: true);
                harness.Preferences.LoadResult = new FleetPreferencesLoad(FleetPreferences.Empty, null);
                harness.Picker.QueueFolder(FleetPickResult.Selected(temp.Root));
                AvaloniaFleetOpenWindow host = new(harness.Services, BoardHostOptions.Parse([]), harness.Picker, new ManualHostScheduler());
                host.Window.Show();
                host.Window.UpdateLayout();
                Dispatcher.UIThread.RunJobs();

                // Act
                Click(ByTag<Button>(host.Window, "open-folder"));
                await host.ActiveOperation;
                Dispatcher.UIThread.RunJobs();

                // Assert
                Assert.NotNull(ByTag<TextBox>(host.Window, "filter"));
                Assert.Equal(1440, host.Window.Width);
                Assert.StartsWith("Fleet board", host.Window.Title, StringComparison.Ordinal);
                Assert.Single(harness.Preferences.Saved);
                Assert.Equal(temp.Root, harness.Preferences.Saved[0].LastOpenedRoot);
                host.Window.Close();
                return true;
            },
            CancellationToken.None);
    }

    // Test kind: collaboration test (headless open window status lifecycle).
    [Fact]
    public async Task OpenWindowWelcomeDoesNotInstallAStatusItem()
    {
        await Session.Dispatch(
            async () =>
            {
                // Arrange
                var harness = new OpenWindowHarness("/missing", withBoard: false);
                var status = new OpenStatusPort();
                AvaloniaFleetOpenWindow host = new(
                    harness.Services,
                    BoardHostOptions.Parse([]),
                    harness.Picker,
                    new ManualHostScheduler(),
                    status);
                host.Window.Show();
                await host.ActiveOperation;
                Dispatcher.UIThread.RunJobs();

                // Assert
                Assert.Equal(FleetOpenPage.Welcome, host.Workflow.View.Page);
                Assert.Equal(0, status.TryInstallCalls);
                Assert.False(status.IsInstalled);
                Assert.Empty(status.Views);
                host.Window.Close();
                return true;
            },
            CancellationToken.None);
    }

    // Test kind: collaboration test (headless open window status lifecycle).
    [Fact]
    public async Task OpenWindowValidationDoesNotInstallAStatusItem()
    {
        await Session.Dispatch(
            async () =>
            {
                // Arrange
                var harness = new OpenWindowHarness("/missing/workspace", withBoard: false);
                harness.Picker.QueueFolder(FleetPickResult.Selected("/missing/workspace"));
                var status = new OpenStatusPort();
                AvaloniaFleetOpenWindow host = new(
                    harness.Services,
                    BoardHostOptions.Parse([]),
                    harness.Picker,
                    new ManualHostScheduler(),
                    status);
                host.Window.Show();
                await host.ActiveOperation;
                Dispatcher.UIThread.RunJobs();

                // Act
                Click(ByTag<Button>(host.Window, "open-folder"));
                await host.ActiveOperation;
                Dispatcher.UIThread.RunJobs();

                // Assert
                Assert.Equal(FleetOpenPage.FolderValidation, host.Workflow.View.Page);
                Assert.Equal(0, status.TryInstallCalls);
                Assert.False(status.IsInstalled);
                Assert.Empty(status.Views);
                host.Window.Close();
                return true;
            },
            CancellationToken.None);
    }

    // Test kind: collaboration test (headless open window status lifecycle).
    [Fact]
    public async Task OpenWindowCancelDoesNotInstallAStatusItem()
    {
        await Session.Dispatch(
            async () =>
            {
                // Arrange
                var harness = new OpenWindowHarness("/missing/workspace", withBoard: false);
                harness.Picker.QueueFolder(FleetPickResult.Selected("/missing/workspace"));
                var status = new OpenStatusPort();
                AvaloniaFleetOpenWindow host = new(
                    harness.Services,
                    BoardHostOptions.Parse([]),
                    harness.Picker,
                    new ManualHostScheduler(),
                    status);
                host.Window.Show();
                await host.ActiveOperation;
                Dispatcher.UIThread.RunJobs();
                Click(ByTag<Button>(host.Window, "open-folder"));
                await host.ActiveOperation;
                Dispatcher.UIThread.RunJobs();

                // Act
                host.Window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
                await host.ActiveOperation;
                Dispatcher.UIThread.RunJobs();

                // Assert
                Assert.Equal(FleetOpenPage.Welcome, host.Workflow.View.Page);
                Assert.Equal(0, status.TryInstallCalls);
                Assert.False(status.IsInstalled);
                Assert.Empty(status.Views);
                host.Window.Close();
                return true;
            },
            CancellationToken.None);
    }

    // Test kind: collaboration test (headless open window status lifecycle).
    [Fact]
    public async Task OpenWindowRestoreInstallsAStatusItemOnceAndShowsRunningWorkspace()
    {
        await Session.Dispatch(
            async () =>
            {
                // Arrange
                using var temp = new TestBoardRoot();
                var harness = new OpenWindowHarness(temp.Root, withBoard: true);
                harness.Preferences.LoadResult = new FleetPreferencesLoad(
                    new FleetPreferences(temp.Root, [temp.Root]),
                    null);
                var status = new OpenStatusPort();
                var scheduler = new CapturingHostScheduler();
                AvaloniaFleetOpenWindow host = new(
                    harness.Services,
                    BoardHostOptions.Parse(["--exit-after-ms", "25"]),
                    harness.Picker,
                    scheduler,
                    status);

                // Act
                host.Window.Show();
                await host.ActiveOperation;
                Dispatcher.UIThread.RunJobs();

                // Assert
                Assert.Equal(1, status.TryInstallCalls);
                Assert.True(status.IsInstalled);
                BoardStatusItemView shown = Assert.Single(status.Views);
                Assert.Equal(BoardStatusItemState.Running, shown.State);
                Assert.Equal(Path.GetFileName(temp.Root), shown.WorkspaceName);
                Assert.Equal(temp.Root, shown.WorkspacePath);
                Assert.True(harness.Inspector.Pause.ReadCalls > 0);
                scheduler.RunDelayed();
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(1, status.DisposeCalls);
                return true;
            },
            CancellationToken.None);
    }

    // Test kind: collaboration test (headless open window status lifecycle).
    [Fact]
    public async Task OpenWindowFolderPickInstallsAStatusItemOnceAndShowsRunningWorkspace()
    {
        await Session.Dispatch(
            async () =>
            {
                // Arrange
                using var temp = new TestBoardRoot();
                var harness = new OpenWindowHarness(temp.Root, withBoard: true);
                harness.Picker.QueueFolder(FleetPickResult.Selected(temp.Root));
                var status = new OpenStatusPort();
                var scheduler = new CapturingHostScheduler();
                AvaloniaFleetOpenWindow host = new(
                    harness.Services,
                    BoardHostOptions.Parse(["--exit-after-ms", "25"]),
                    harness.Picker,
                    scheduler,
                    status);
                host.Window.Show();
                await host.ActiveOperation;
                Dispatcher.UIThread.RunJobs();

                // Act
                Click(ByTag<Button>(host.Window, "open-folder"));
                await host.ActiveOperation;
                Dispatcher.UIThread.RunJobs();

                // Assert
                Assert.Equal(1, status.TryInstallCalls);
                Assert.True(status.IsInstalled);
                BoardStatusItemView shown = Assert.Single(status.Views);
                Assert.Equal(BoardStatusItemState.Running, shown.State);
                Assert.Equal(Path.GetFileName(temp.Root), shown.WorkspaceName);
                Assert.Equal(temp.Root, shown.WorkspacePath);
                scheduler.RunDelayed();
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(1, status.DisposeCalls);
                return true;
            },
            CancellationToken.None);
    }

    // Test kind: collaboration test (headless open window status lifecycle).
    [Fact]
    public async Task OpenWindowCloseHidesWindowWithoutDisposingInstalledStatus()
    {
        await Session.Dispatch(
            async () =>
            {
                // Arrange
                using var temp = new TestBoardRoot();
                var harness = new OpenWindowHarness(temp.Root, withBoard: true);
                harness.Preferences.LoadResult = new FleetPreferencesLoad(
                    new FleetPreferences(temp.Root, [temp.Root]),
                    null);
                var status = new OpenStatusPort();
                var scheduler = new CapturingHostScheduler();
                AvaloniaFleetOpenWindow host = new(
                    harness.Services,
                    BoardHostOptions.Parse(["--exit-after-ms", "25"]),
                    harness.Picker,
                    scheduler,
                    status);
                host.Window.Show();
                await host.ActiveOperation;
                Dispatcher.UIThread.RunJobs();
                bool closed = false;
                host.Window.Closed += (_, _) => closed = true;

                // Act
                host.Window.Close();
                Dispatcher.UIThread.RunJobs();

                // Assert
                Assert.False(host.Window.IsVisible);
                Assert.False(closed);
                Assert.True(status.IsInstalled);
                Assert.Equal(0, status.DisposeCalls);
                scheduler.RunDelayed();
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(1, status.DisposeCalls);
                return true;
            },
            CancellationToken.None);
    }

    // Test kind: collaboration test (headless open window status lifecycle).
    [Fact]
    public async Task OpenBoardStatusActionRestoresHiddenWindowWhileStatusInstalled()
    {
        await Session.Dispatch(
            async () =>
            {
                // Arrange
                using var temp = new TestBoardRoot();
                var harness = new OpenWindowHarness(temp.Root, withBoard: true);
                harness.Preferences.LoadResult = new FleetPreferencesLoad(
                    new FleetPreferences(temp.Root, [temp.Root]),
                    null);
                var status = new OpenStatusPort();
                var scheduler = new CapturingHostScheduler();
                AvaloniaFleetOpenWindow host = new(
                    harness.Services,
                    BoardHostOptions.Parse(["--exit-after-ms", "25"]),
                    harness.Picker,
                    scheduler,
                    status);
                host.Window.Show();
                await host.ActiveOperation;
                Dispatcher.UIThread.RunJobs();
                host.Window.Close();
                Dispatcher.UIThread.RunJobs();

                // Act
                status.Raise(BoardStatusAction.OpenBoard);
                Dispatcher.UIThread.RunJobs();

                // Assert
                Assert.True(host.Window.IsVisible);
                Assert.True(status.IsInstalled);
                scheduler.RunDelayed();
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(1, status.DisposeCalls);
                return true;
            },
            CancellationToken.None);
    }
    // Test kind: collaboration test (headless open window status lifecycle).
    [Fact]
    public async Task OpenWindowCloseHidesAndDockReopenRestoresWhileStatusInstalled()
    {
        await Session.Dispatch(
            async () =>
            {
                // Arrange
                using var temp = new TestBoardRoot();
                var harness = new OpenWindowHarness(temp.Root, withBoard: true);
                harness.Preferences.LoadResult = new FleetPreferencesLoad(
                    new FleetPreferences(temp.Root, [temp.Root]),
                    null);
                var status = new OpenStatusPort();
                var scheduler = new CapturingHostScheduler();
                AvaloniaFleetOpenWindow host = new(
                    harness.Services,
                    BoardHostOptions.Parse(["--exit-after-ms", "25"]),
                    harness.Picker,
                    scheduler,
                    status);
                host.Window.Show();
                await host.ActiveOperation;
                Dispatcher.UIThread.RunJobs();
                host.Window.Close();
                Dispatcher.UIThread.RunJobs();
                using var lifetime = new ClassicDesktopStyleApplicationLifetime();
                lifetime.MainWindow = host.Window;
                IActivatableLifetime activatable = AvaloniaHostLauncherTests.ReopenLifetimeProxy.Create();
                var proxy = (AvaloniaHostLauncherTests.ReopenLifetimeProxy)(object)activatable;
                AvaloniaBoardHost.AttachReopenHandler(activatable, lifetime);

                // Act
                proxy.Raise(ActivationKind.Reopen);
                Dispatcher.UIThread.RunJobs();

                // Assert
                Assert.True(host.Window.IsVisible);
                scheduler.RunDelayed();
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(1, status.DisposeCalls);
                return true;
            },
            CancellationToken.None);
    }

    // Test kind: collaboration test (headless open window status lifecycle).
    [Fact]
    public async Task OpenWindowExitTimerClosesThroughTheLifecycleAndDisposesOnce()
    {
        await Session.Dispatch(
            async () =>
            {
                // Arrange
                using var temp = new TestBoardRoot();
                var harness = new OpenWindowHarness(temp.Root, withBoard: true);
                harness.Preferences.LoadResult = new FleetPreferencesLoad(
                    new FleetPreferences(temp.Root, [temp.Root]),
                    null);
                var status = new OpenStatusPort();
                var scheduler = new CapturingHostScheduler();
                AvaloniaFleetOpenWindow host = new(
                    harness.Services,
                    BoardHostOptions.Parse(["--exit-after-ms", "25"]),
                    harness.Picker,
                    scheduler,
                    status);
                host.Window.Show();
                await host.ActiveOperation;
                Dispatcher.UIThread.RunJobs();

                // Act
                scheduler.RunDelayed();
                Dispatcher.UIThread.RunJobs();

                // Assert
                Assert.False(host.Window.IsVisible);
                Assert.False(status.IsInstalled);
                Assert.Equal(1, status.DisposeCalls);
                return true;
            },
            CancellationToken.None);
    }

    // Test kind: collaboration test (headless open window status lifecycle).
    [Fact]
    public async Task OpenWindowInstallFailureAllowsCloseAndDisposesOnce()
    {
        await Session.Dispatch(
            async () =>
            {
                // Arrange
                using var temp = new TestBoardRoot();
                var harness = new OpenWindowHarness(temp.Root, withBoard: true);
                harness.Preferences.LoadResult = new FleetPreferencesLoad(
                    new FleetPreferences(temp.Root, [temp.Root]),
                    null);
                var status = new OpenStatusPort { InstallResult = false };
                AvaloniaFleetOpenWindow host = new(
                    harness.Services,
                    BoardHostOptions.Parse([]),
                    harness.Picker,
                    new ManualHostScheduler(),
                    status);
                host.Window.Show();
                await host.ActiveOperation;
                Dispatcher.UIThread.RunJobs();

                // Act
                host.Window.Close();
                Dispatcher.UIThread.RunJobs();

                // Assert
                Assert.Equal(1, status.TryInstallCalls);
                Assert.False(status.IsInstalled);
                Assert.Empty(status.Views);
                Assert.False(host.Window.IsVisible);
                Assert.Equal(1, status.DisposeCalls);
                return true;
            },
            CancellationToken.None);
    }

    // Test kind: collaboration test (headless open window status guardrail).
    [Fact]
    public async Task OpenWindowStatusInstallAndRefreshLeaveWorkspaceBytesUnchanged()
    {
        await Session.Dispatch(
            async () =>
            {
                // Arrange
                using var temp = new TestBoardRoot();
                temp.SeedWithFixture();
                string before = temp.DirectorySnapshot();
                var preferences = new OpenPreferencesFake
                {
                    LoadResult = new FleetPreferencesLoad(
                        new FleetPreferences(temp.Root, [temp.Root]),
                        null),
                };
                var services = new FleetOpenServices(
                    preferences,
                    new SqliteFleetInspector(new SystemFleetFileSystem()),
                    new OpenImportFake());
                var status = new OpenStatusPort();
                var scheduler = new CapturingHostScheduler();
                AvaloniaFleetOpenWindow host = new(
                    services,
                    BoardHostOptions.Parse(["--exit-after-ms", "25"]),
                    new OpenPickerFake(),
                    scheduler,
                    status);
                host.Window.Show();
                await host.ActiveOperation;
                Dispatcher.UIThread.RunJobs();

                // Act
                status.Raise(BoardStatusAction.Refresh);
                Dispatcher.UIThread.RunJobs();

                // Assert
                Assert.Equal(1, status.TryInstallCalls);
                Assert.Equal(BoardStatusItemState.Running, status.Views[^1].State);
                Assert.Equal(Path.GetFileName(temp.Root), status.Views[^1].WorkspaceName);
                Assert.Equal(before, temp.DirectorySnapshot());
                scheduler.RunDelayed();
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(1, status.DisposeCalls);
                return true;
            },
            CancellationToken.None);
    }

    // Test kind: collaboration test (headless open window).
    [Fact]
    public async Task OpenWindowOpenFolderValidationShowsSheetAndDisablesPreferences()
    {
        await Session.Dispatch(
            async () =>
            {
                // Arrange
                var harness = new OpenWindowHarness("/missing/workspace", withBoard: false);
                harness.Picker.QueueFolder(FleetPickResult.Selected("/missing/workspace"));
                AvaloniaFleetOpenWindow host = new(harness.Services, BoardHostOptions.Parse([]), harness.Picker, new ManualHostScheduler());
                host.Window.Show();
                host.Window.UpdateLayout();
                Dispatcher.UIThread.RunJobs();

                // Act
                Click(ByTag<Button>(host.Window, "open-folder"));
                await host.ActiveOperation;
                Dispatcher.UIThread.RunJobs();

                // Assert
                Assert.Equal(FleetOpenPage.FolderValidation, host.Workflow.View.Page);
                Assert.Equal("Can’t open “workspace”", ByTag<TextBlock>(host.Window, "sheet-heading").Text);
                Assert.False(ByTag<Button>(host.Window, "preferences").IsEnabled);
                host.Window.Close();
                return true;
            },
            CancellationToken.None);
    }

    // Test kind: collaboration test (headless open window).
    [Fact]
    public async Task OpenWindowChooseAnotherFolderCancelKeepsValidationSheet()
    {
        await Session.Dispatch(
            async () =>
            {
                // Arrange
                var harness = new OpenWindowHarness("/missing/workspace", withBoard: false);
                harness.Picker.QueueFolder(FleetPickResult.Selected("/missing/workspace"));
                harness.Picker.QueueFolder(FleetPickResult.Cancelled);
                AvaloniaFleetOpenWindow host = new(harness.Services, BoardHostOptions.Parse([]), harness.Picker, new ManualHostScheduler());
                host.Window.Show();
                host.Window.UpdateLayout();
                Dispatcher.UIThread.RunJobs();
                Click(ByTag<Button>(host.Window, "open-folder"));
                await host.ActiveOperation;
                Dispatcher.UIThread.RunJobs();

                // Act
                Click(ByTag<Button>(host.Window, "choose-folder"));
                await host.ActiveOperation;
                Dispatcher.UIThread.RunJobs();

                // Assert
                Assert.Equal(FleetOpenPage.FolderValidation, host.Workflow.View.Page);
                Assert.Equal("choose-folder", host.Workflow.View.FocusKey);
                host.Window.Close();
                return true;
            },
            CancellationToken.None);
    }

    // Test kind: collaboration test (headless open window).
    [Fact]
    public async Task OpenWindowEscapeDismissesValidationSheetToWelcome()
    {
        await Session.Dispatch(
            async () =>
            {
                // Arrange
                var harness = new OpenWindowHarness("/missing/workspace", withBoard: false);
                harness.Picker.QueueFolder(FleetPickResult.Selected("/missing/workspace"));
                AvaloniaFleetOpenWindow host = new(harness.Services, BoardHostOptions.Parse([]), harness.Picker, new ManualHostScheduler());
                host.Window.Show();
                host.Window.UpdateLayout();
                Dispatcher.UIThread.RunJobs();
                Click(ByTag<Button>(host.Window, "open-folder"));
                await host.ActiveOperation;
                Dispatcher.UIThread.RunJobs();

                // Act
                host.Window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
                await host.ActiveOperation;
                Dispatcher.UIThread.RunJobs();

                // Assert
                Assert.Equal(FleetOpenPage.Welcome, host.Workflow.View.Page);
                Assert.True(ByTag<Button>(host.Window, "preferences").IsEnabled);
                host.Window.Close();
                return true;
            },
            CancellationToken.None);
    }

    // Test kind: collaboration test (headless open window).
    [Fact]
    public async Task OpenWindowPreferencesButtonShowsPreferences()
    {
        await Session.Dispatch(
            async () =>
            {
                // Arrange
                var harness = new OpenWindowHarness("/missing/workspace", withBoard: false);
                AvaloniaFleetOpenWindow host = new(harness.Services, BoardHostOptions.Parse([]), harness.Picker, new ManualHostScheduler());
                host.Window.Show();
                host.Window.UpdateLayout();
                Dispatcher.UIThread.RunJobs();

                // Act
                Click(ByTag<Button>(host.Window, "preferences"));
                await host.ActiveOperation;
                Dispatcher.UIThread.RunJobs();

                // Assert
                Assert.Equal(FleetOpenPage.Preferences, host.Workflow.View.Page);
                host.Window.Close();
                return true;
            },
            CancellationToken.None);
    }

    // Test kind: collaboration test (headless open window).
    [Fact]
    public async Task OpenWindowBackButtonReturnsFromPreferencesToWelcome()
    {
        await Session.Dispatch(
            async () =>
            {
                // Arrange
                var harness = new OpenWindowHarness("/missing/workspace", withBoard: false);
                AvaloniaFleetOpenWindow host = new(harness.Services, BoardHostOptions.Parse([]), harness.Picker, new ManualHostScheduler());
                host.Window.Show();
                host.Window.UpdateLayout();
                Dispatcher.UIThread.RunJobs();
                Click(ByTag<Button>(host.Window, "preferences"));
                await host.ActiveOperation;
                Dispatcher.UIThread.RunJobs();

                // Act
                Click(ByTag<Button>(host.Window, "back"));
                await host.ActiveOperation;
                Dispatcher.UIThread.RunJobs();

                // Assert
                Assert.Equal(FleetOpenPage.Welcome, host.Workflow.View.Page);
                host.Window.Close();
                return true;
            },
            CancellationToken.None);
    }
    // Test kind: collaboration test (headless open window).
    [Fact]
    public async Task OpenWindowImportConfirmBlocksCloseWhileApplyingThenSuccessOpensBoard()
    {
        await Session.Dispatch(
            async () =>
            {
                // Arrange
                using var temp = new TestBoardRoot();
                temp.SeedWithFixture();
                var archive = new FleetImportPreview(
                    "/tmp/alder.zip",
                    "alder.zip",
                    1,
                    "oc-fleet-backup",
                    false,
                    [],
                    [".fleet/board.sqlite3"],
                    [],
                    1);
                var harness = new OpenWindowHarness(temp.Root, withBoard: true);
                harness.Picker.QueueArchive(FleetPickResult.Selected("/tmp/alder.zip"));
                harness.Import.PreviewResult = archive;
                harness.Import.CheckResult = new FleetDestinationCheck(FleetDestinationStatus.New, "New folder", []);
                harness.Import.ImportGate = new ManualResetEventSlim(false);
                AvaloniaFleetOpenWindow host = new(harness.Services, BoardHostOptions.Parse([]), harness.Picker, new ManualHostScheduler());
                host.Window.Show();
                host.Window.UpdateLayout();
                Dispatcher.UIThread.RunJobs();

                // Act
                Click(ByTag<Button>(host.Window, "choose-archive"));
                await host.ActiveOperation;
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("Import “alder.zip”?", ByTag<TextBlock>(host.Window, "sheet-heading").Text);
                Click(ByTag<Button>(host.Window, "confirm-import"));
                Assert.True(harness.Import.ImportStarted.Wait(TimeSpan.FromSeconds(5)));
                Dispatcher.UIThread.RunJobs();

                // Assert
                Assert.Equal(FleetOpenPage.Importing, host.Workflow.View.Page);
                Assert.NotNull(ByTag<TextBlock>(host.Window, "progress-label"));
                Assert.False(ByTag<Button>(host.Window, "cancel").IsEnabled);
                host.Window.Close();
                Dispatcher.UIThread.RunJobs();
                Assert.True(host.Window.IsVisible);
                harness.Import.ImportGate.Set();
                await host.ActiveOperation;
                Dispatcher.UIThread.RunJobs();

                // Assert
                Assert.Equal(FleetOpenPage.ImportSuccess, host.Workflow.View.Page);
                Click(ByTag<Button>(host.Window, "open-imported"));
                await host.ActiveOperation;
                Dispatcher.UIThread.RunJobs();
                Assert.NotNull(ByTag<TextBox>(host.Window, "filter"));
                Assert.Equal(1440, host.Window.Width);
                host.Window.Close();
                return true;
            },
            CancellationToken.None);
    }

    // Test kind: collaboration test (headless open window).
    [Fact]
    public async Task OpenWindowImportFailureShowsErrorAndCancelReturnsWelcome()
    {
        await Session.Dispatch(
            async () =>
            {
                // Arrange
                var harness = new OpenWindowHarness("/missing", withBoard: false);
                harness.Picker.QueueArchive(FleetPickResult.Selected("/tmp/bad.zip"));
                harness.Import.PreviewResult = new FleetImportPreview(
                    "/tmp/bad.zip", "bad.zip", 1, "oc-fleet-backup", false, [], [], [], 0);
                harness.Import.CheckResult = new FleetDestinationCheck(FleetDestinationStatus.New, "New folder", []);
                harness.Import.ImportFailure = new FleetException("checksum mismatch", "backup_checksum_mismatch");
                AvaloniaFleetOpenWindow host = new(harness.Services, BoardHostOptions.Parse([]), harness.Picker, new ManualHostScheduler());
                host.Window.Show();
                host.Window.UpdateLayout();
                Dispatcher.UIThread.RunJobs();

                // Act
                Click(ByTag<Button>(host.Window, "choose-archive"));
                await host.ActiveOperation;
                Click(ByTag<Button>(host.Window, "confirm-import"));
                await host.ActiveOperation;
                Dispatcher.UIThread.RunJobs();

                // Assert
                Assert.Equal(FleetOpenPage.ImportError, host.Workflow.View.Page);
                Assert.Equal("Import failed — destination untouched", ByTag<TextBlock>(host.Window, "sheet-heading").Text);
                Click(ByTag<Button>(host.Window, "cancel"));
                await host.ActiveOperation;
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(FleetOpenPage.Welcome, host.Workflow.View.Page);
                host.Window.Close();
                return true;
            },
            CancellationToken.None);
    }

    // Test kind: collaboration test (headless open window).
    [Fact]
    public async Task OpenWindowRestoreLastReadsReadOnlyWithoutWritingAndQueuesBoard()
    {
        await Session.Dispatch(
            async () =>
            {
                // Arrange
                var temp = new TestBoardRoot();
                temp.SeedWithFixture();
                var harness = new OpenWindowHarness(temp.Root, withBoard: true);
                harness.Preferences.LoadResult = new FleetPreferencesLoad(
                    new FleetPreferences(temp.Root, [temp.Root]),
                    null);
                harness.Inspector.ReadOnly = true;
                AvaloniaFleetOpenWindow host = new(harness.Services, BoardHostOptions.Parse([]), harness.Picker, new ManualHostScheduler());
                host.Window.Show();
                await host.ActiveOperation;
                Dispatcher.UIThread.RunJobs();

                // Assert
                Assert.Equal(FleetOpenPage.ReadOnly, host.Workflow.View.Page);
                Click(ByTag<Button>(host.Window, "open-read-only"));
                await host.ActiveOperation;
                Dispatcher.UIThread.RunJobs();
                Assert.NotNull(ByTag<TextBox>(host.Window, "filter"));
                Assert.Equal(temp.Root, Assert.Single(harness.Preferences.Saved).LastOpenedRoot);
                host.Window.Close();
                return true;
            },
            CancellationToken.None);
    }

    // Test kind: collaboration test (headless open window preview evidence).
    [Fact]
    public async Task OpenWindowPreviewWritesReadyAndScreenshotAndExitAfterFires()
    {
        await Session.Dispatch(
            async () =>
            {
                // Arrange
                string directory = Path.Combine(Path.GetTempPath(), "fleet-open-preview-" + Guid.NewGuid().ToString("N"));
                string readyFile = Path.Combine(directory, "welcome-ready.json");
                string screenshot = Path.Combine(directory, "welcome.png");
                var harness = new OpenWindowHarness("/missing", withBoard: false);
                var scheduler = new CapturingHostScheduler();
                AvaloniaFleetOpenWindow host = new(
                    harness.Services,
                    BoardHostOptions.Parse(["--ready-file", readyFile, "--screenshot", screenshot, "--exit-after-ms", "25"]),
                    harness.Picker,
                    scheduler);
                host.Window.Show();
                host.Window.UpdateLayout();
                Dispatcher.UIThread.RunJobs();
                Assert.Single(scheduler.Posted);
                Assert.Single(scheduler.Delayed);
                scheduler.RunPosted();
                Dispatcher.UIThread.RunJobs();
                try
                {
                    // Assert
                    Assert.True(File.Exists(readyFile));
                    Assert.True(File.Exists(screenshot));
                    using JsonDocument ready = JsonDocument.Parse(await File.ReadAllTextAsync(readyFile));
                    Assert.Equal("Welcome", ready.RootElement.GetProperty("page").GetString());
                    Assert.Equal("Welcome to Fleet", ready.RootElement.GetProperty("heading").GetString());
                    Assert.Equal("welcome.png", ready.RootElement.GetProperty("screenshot").GetString());
                    byte[] png = await File.ReadAllBytesAsync(screenshot);
                    Assert.Equal([0x89, 0x50, 0x4E, 0x47], png[..4]);
                    string before = await File.ReadAllTextAsync(readyFile);
                    Click(ByTag<Button>(host.Window, "preferences"));
                    await host.ActiveOperation;
                    scheduler.RunPosted();
                    Assert.Equal(before, await File.ReadAllTextAsync(readyFile));
                    scheduler.RunDelayed();
                    Dispatcher.UIThread.RunJobs();
                }
                finally
                {
                    if (Directory.Exists(directory))
                    {
                        Directory.Delete(directory, recursive: true);
                    }
                }

                return true;
            },
            CancellationToken.None);
    }

    // Test kind: collaboration test (headless open window preview evidence).
    [Fact]
    public void OpenWindowPreviewWithoutScreenshotWritesReadyOnlyAndExitOnlyCloses()
    {
        RunUi(() =>
        {
            // Arrange
            string directory = Path.Combine(Path.GetTempPath(), "fleet-open-preview-" + Guid.NewGuid().ToString("N"));
            string readyFile = Path.Combine(directory, "ready.json");
            var harness = new OpenWindowHarness("/missing", withBoard: false);
            var scheduler = new CapturingHostScheduler();
            AvaloniaFleetOpenWindow readyHost = new(
                harness.Services,
                BoardHostOptions.Parse(["--ready-file", readyFile]),
                harness.Picker,
                scheduler);
            readyHost.Window.Show();
            readyHost.Window.UpdateLayout();
            scheduler.RunPosted();
            try
            {
                Assert.True(File.Exists(readyFile));
                using JsonDocument ready = JsonDocument.Parse(File.ReadAllText(readyFile));
                Assert.Equal(JsonValueKind.Null, ready.RootElement.GetProperty("screenshot").ValueKind);
            }
            finally
            {
                readyHost.Window.Close();
            }

            // Arrange
            var closeScheduler = new CapturingHostScheduler();
            AvaloniaFleetOpenWindow closeHost = new(
                harness.Services,
                BoardHostOptions.Parse(["--exit-after-ms", "10"]),
                harness.Picker,
                closeScheduler);
            closeHost.Window.Show();
            closeHost.Window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            Assert.Single(closeScheduler.Delayed);
            closeScheduler.RunDelayed();
            Assert.False(closeHost.Window.IsVisible);
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        });
    }

    // Test kind: collaboration test (headless open window archive verification failure).
    [Fact]
    public async Task OpenWindowArchivePreviewFailureShowsLiveErrorWithoutStartingImport()
    {
        await Session.Dispatch(
            async () =>
            {
                // Arrange
                var harness = new OpenWindowHarness("/missing", withBoard: false);
                harness.Picker.QueueArchive(FleetPickResult.Selected("/tmp/broken.zip"));
                harness.Import.PreviewFailure = new IOException("archive could not be read");
                AvaloniaFleetOpenWindow host = new(
                    harness.Services,
                    BoardHostOptions.Parse([]),
                    harness.Picker,
                    new ManualHostScheduler());
                host.Window.Show();
                await host.ActiveOperation;
                Dispatcher.UIThread.RunJobs();

                // Act
                Click(ByTag<Button>(host.Window, "choose-archive"));
                await host.ActiveOperation;
                Dispatcher.UIThread.RunJobs();

                // Assert
                Assert.Equal(FleetOpenPage.ImportError, host.Workflow.View.Page);
                Assert.Equal(1, harness.Import.PreviewCalls);
                Assert.Equal(0, harness.Import.ImportCalls);
                Assert.Equal(
                    "Import failed — destination untouched",
                    ByTag<TextBlock>(host.Window, "sheet-heading").Text);
                Assert.Contains(
                    Descendants(host.Window).OfType<TextBlock>(),
                    text => text.Text == "Import could not finish");
                host.Window.Close();
                return true;
            },
            CancellationToken.None);
    }

    // Test kind: collaboration test (headless open window recent inspection loading state).
    [Fact]
    public async Task OpenWindowShowsRecentInspectionLoadingWhileInspecting()
    {
        await Session.Dispatch(
            async () =>
            {
                // Arrange
                var harness = new OpenWindowHarness("/workspace/recent", withBoard: false);
                harness.Preferences.LoadResult = new FleetPreferencesLoad(
                    new FleetPreferences(null, ["/workspace/recent"]),
                    null);
                using var gate = new ManualResetEventSlim(false);
                harness.Inspector.Gate = gate;
                AvaloniaFleetOpenWindow host = new(
                    harness.Services,
                    BoardHostOptions.Parse([]),
                    harness.Picker,
                    new ManualHostScheduler());
                host.Window.Show();
                if (!harness.Inspector.Started.Wait(TimeSpan.FromSeconds(5)))
                {
                    throw new TimeoutException("recent inspection did not start");
                }

                try
                {
                    // Act
                    Dispatcher.UIThread.RunJobs();

                    // Assert
                    Assert.Equal(
                        "Checking recent Fleets…",
                        ByTag<TextBlock>(host.Window, "loading-heading").Text);
                    Assert.True(ByTag<ProgressBar>(host.Window, "loading-progress").IsIndeterminate);
                    Assert.False(ByTag<Button>(host.Window, "cancel").IsEnabled);
                }
                finally
                {
                    gate.Set();
                    await host.ActiveOperation;
                    Dispatcher.UIThread.RunJobs();
                    host.Window.Close();
                }

                return true;
            },
            CancellationToken.None);
    }

    // Test kind: collaboration test (headless open window close during inspect).
    [Fact]
    public async Task OpenWindowClosedDuringInspectionDoesNotRenderAfterClose()
    {
        await Session.Dispatch(
            async () =>
            {
                // Arrange
                var harness = new OpenWindowHarness("/workspace/slow", withBoard: true);
                harness.Picker.QueueFolder(FleetPickResult.Selected("/workspace/slow"));
                using var gate = new ManualResetEventSlim(false);
                harness.Inspector.Gate = gate;
                AvaloniaFleetOpenWindow host = new(harness.Services, BoardHostOptions.Parse([]), harness.Picker, new ManualHostScheduler());
                host.Window.Show();
                host.Window.UpdateLayout();
                Dispatcher.UIThread.RunJobs();

                // Act
                Click(ByTag<Button>(host.Window, "open-folder"));
                Assert.True(harness.Inspector.Started.Wait(TimeSpan.FromSeconds(5)));
                host.Window.Close();
                gate.Set();
                await host.ActiveOperation;

                // Assert
                Assert.False(host.Window.IsVisible);
                return true;
            },
            CancellationToken.None);
    }

    // Test kind: collaboration test (headless open window Escape guard).
    [Fact]
    public async Task OpenWindowEscapeDuringOpeningIsIgnoredAndRunsExactlyOneInspection()
    {
        await Session.Dispatch(
            async () =>
            {
                // Arrange
                using var temp = new TestBoardRoot();
                temp.SeedWithFixture();
                var harness = new OpenWindowHarness(temp.Root, withBoard: true);
                harness.Picker.QueueFolder(FleetPickResult.Selected(temp.Root));
                using var gate = new ManualResetEventSlim(false);
                harness.Inspector.Gate = gate;
                AvaloniaFleetOpenWindow host = new(
                    harness.Services,
                    BoardHostOptions.Parse([]),
                    harness.Picker,
                    new ManualHostScheduler());
                host.Window.Show();
                await host.ActiveOperation;
                Dispatcher.UIThread.RunJobs();

                Click(ByTag<Button>(host.Window, "open-folder"));
                if (!harness.Inspector.Started.Wait(TimeSpan.FromSeconds(5)))
                {
                    throw new TimeoutException("inspection did not start");
                }

                Dispatcher.UIThread.RunJobs();

                // Act
                host.Window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
                host.Window.KeyRelease(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
                Dispatcher.UIThread.RunJobs();
                gate.Set();
                await host.ActiveOperation;
                Dispatcher.UIThread.RunJobs();

                // Assert
                Assert.Equal(1, harness.Inspector.InspectCalls);
                Assert.NotNull(ByTag<TextBox>(host.Window, "filter"));
                host.Window.Close();
                return true;
            },
            CancellationToken.None);
    }

    // Test kind: collaboration test (headless open window Escape guard).
    [Fact]
    public async Task OpenWindowEscapeDuringImportIsIgnoredAndRunsExactlyOneImport()
    {
        await Session.Dispatch(
            async () =>
            {
                // Arrange
                var harness = new OpenWindowHarness("/missing", withBoard: false);
                harness.Picker.QueueArchive(FleetPickResult.Selected("/tmp/alder.zip"));
                harness.Import.PreviewResult = new FleetImportPreview(
                    "/tmp/alder.zip",
                    "alder.zip",
                    1,
                    "oc-fleet-backup",
                    false,
                    [],
                    ["board.sqlite3"],
                    [],
                    1);
                harness.Import.CheckResult = new FleetDestinationCheck(FleetDestinationStatus.New, "New folder", []);
                using var gate = new ManualResetEventSlim(false);
                harness.Import.ImportGate = gate;
                AvaloniaFleetOpenWindow host = new(
                    harness.Services,
                    BoardHostOptions.Parse([]),
                    harness.Picker,
                    new ManualHostScheduler());
                host.Window.Show();
                await host.ActiveOperation;
                Dispatcher.UIThread.RunJobs();
                Click(ByTag<Button>(host.Window, "choose-archive"));
                await host.ActiveOperation;
                Dispatcher.UIThread.RunJobs();

                Click(ByTag<Button>(host.Window, "confirm-import"));
                if (!harness.Import.ImportStarted.Wait(TimeSpan.FromSeconds(5)))
                {
                    throw new TimeoutException("import did not start");
                }

                Dispatcher.UIThread.RunJobs();

                // Act
                host.Window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
                host.Window.KeyRelease(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
                Dispatcher.UIThread.RunJobs();
                gate.Set();
                await host.ActiveOperation;
                Dispatcher.UIThread.RunJobs();

                // Assert
                Assert.Equal(1, harness.Import.ImportCalls);
                Assert.Equal(FleetOpenPage.ImportSuccess, host.Workflow.View.Page);
                Assert.Equal("open-imported", host.Workflow.View.FocusKey);
                host.Window.Close();
                return true;
            },
            CancellationToken.None);
    }

    // Test kind: collaboration test (headless open window in-flight guard).
    [Fact]
    public async Task OpenWindowPendingGuardCoalescesConcurrentPickerCompletionsIntoOneInspection()
    {
        await Session.Dispatch(
            async () =>
            {
                // Arrange
                using var temp = new TestBoardRoot();
                temp.SeedWithFixture();
                var harness = new OpenWindowHarness(temp.Root, withBoard: true);
                var firstPick = new TaskCompletionSource<FleetPickResult>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                var secondPick = new TaskCompletionSource<FleetPickResult>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                harness.Picker.QueueFolderGate(firstPick);
                harness.Picker.QueueFolderGate(secondPick);
                using var gate = new ManualResetEventSlim(false);
                harness.Inspector.Gate = gate;
                AvaloniaFleetOpenWindow host = new(
                    harness.Services,
                    BoardHostOptions.Parse([]),
                    harness.Picker,
                    new ManualHostScheduler());
                host.Window.Show();
                await host.ActiveOperation;
                Dispatcher.UIThread.RunJobs();

                // Act
                Click(ByTag<Button>(host.Window, "open-folder"));
                Task firstOperation = host.ActiveOperation;
                Click(ByTag<Button>(host.Window, "open-folder"));
                Task secondOperation = host.ActiveOperation;
                firstPick.SetResult(FleetPickResult.Selected(temp.Root));
                await Task.Run(() => Assert.True(harness.Inspector.Started.Wait(TimeSpan.FromSeconds(5))));
                Dispatcher.UIThread.RunJobs();
                Click(ByTag<Button>(host.Window, "preferences"));
                secondPick.SetResult(FleetPickResult.Selected(temp.Root));
                await secondOperation;
                Dispatcher.UIThread.RunJobs();
                gate.Set();
                await firstOperation;
                Dispatcher.UIThread.RunJobs();

                // Assert
                Assert.Equal(1, harness.Inspector.InspectCalls);
                Assert.NotNull(ByTag<TextBox>(host.Window, "filter"));
                host.Window.Close();
                return true;
            },
            CancellationToken.None);
    }

    // Test kind: state-based unit/microtest (theme selection).
    [Fact]
    public void TokensForResolvesExplicitAndSystemAppearance()
    {
        RunUi(() =>
        {
            // Arrange
            Application application = Application.Current!;
            ThemeVariant? previous = application.RequestedThemeVariant;

            // Act
            AvaloniaThemeTokens dark = AvaloniaFleetOpenAdapter.TokensFor("dark");
            AvaloniaThemeTokens light = AvaloniaFleetOpenAdapter.TokensFor("light");
            application.RequestedThemeVariant = ThemeVariant.Light;
            Dispatcher.UIThread.RunJobs();
            AvaloniaThemeTokens systemLight = AvaloniaFleetOpenAdapter.TokensFor(null);
            AvaloniaThemeTokens explicitSystemLight = AvaloniaFleetOpenAdapter.TokensFor("system");
            application.RequestedThemeVariant = ThemeVariant.Dark;
            Dispatcher.UIThread.RunJobs();
            AvaloniaThemeTokens systemDark = AvaloniaFleetOpenAdapter.TokensFor(null);

            // Assert
            Assert.Same(AvaloniaThemePalettes.Dark, dark);
            Assert.Same(AvaloniaThemePalettes.Light, light);
            Assert.Same(AvaloniaThemePalettes.Light, systemLight);
            Assert.Same(AvaloniaThemePalettes.Light, explicitSystemLight);
            Assert.Same(AvaloniaThemePalettes.Dark, systemDark);
            application.RequestedThemeVariant = previous;
            Dispatcher.UIThread.RunJobs();
        });
    }

    // Test kind: collaboration test (headless open window light appearance).
    [Fact]
    public async Task OpenWindowLightAppearanceUsesTheLightPalette()
    {
        await Session.Dispatch(
            async () =>
            {
                // Arrange
                var harness = new OpenWindowHarness("/missing", withBoard: false);

                // Act
                AvaloniaFleetOpenWindow host = new(
                    harness.Services,
                    BoardHostOptions.Parse(["--appearance", "light"]),
                    harness.Picker,
                    new ManualHostScheduler());
                host.Window.Show();
                await host.ActiveOperation;
                Dispatcher.UIThread.RunJobs();

                // Assert
                Grid root = Assert.IsType<Grid>(host.Window.Content);
                Assert.Same(AvaloniaThemePalettes.Light.Canvas, root.Background);
                Assert.Same(AvaloniaThemePalettes.Light.Canvas, host.Window.Background);
                host.Window.Close();
                return true;
            },
            CancellationToken.None);
    }

    // Test kind: collaboration test (headless open window light appearance).
    [Fact]
    public async Task OpenWindowOpeningBoardFromLightWelcomeSwitchesWindowToDarkTheme()
    {
        await Session.Dispatch(
            async () =>
            {
                // Arrange
                using var temp = new TestBoardRoot();
                temp.SeedWithFixture();
                var harness = new OpenWindowHarness(temp.Root, withBoard: true);
                harness.Picker.QueueFolder(FleetPickResult.Selected(temp.Root));
                AvaloniaFleetOpenWindow host = new(
                    harness.Services,
                    BoardHostOptions.Parse(["--appearance", "light"]),
                    harness.Picker,
                    new ManualHostScheduler());
                host.Window.Show();
                await host.ActiveOperation;
                Dispatcher.UIThread.RunJobs();
                Assert.Same(AvaloniaThemePalettes.Light.Canvas, host.Window.Background);
                Assert.Equal(FleetOpenPage.Welcome, host.Workflow.View.Page);

                // Act
                Click(ByTag<Button>(host.Window, "open-folder"));
                await host.ActiveOperation;
                Dispatcher.UIThread.RunJobs();

                // Assert
                Assert.Equal(ThemeVariant.Dark, host.Window.RequestedThemeVariant);
                Assert.Same(AvaloniaThemePalettes.Dark.Canvas, host.Window.Background);
                Assert.NotNull(ByTag<TextBox>(host.Window, "filter"));
                Assert.Equal(1440, host.Window.Width);
                host.Window.Close();
                return true;
            },
            CancellationToken.None);
    }

    // Test kind: collaboration test (headless open window light appearance).
    [Fact]
    public async Task OpenWindowWelcomeChoiceButtonsAndOutlinesStretchAcrossCards()
    {
        await Session.Dispatch(
            async () =>
            {
                // Arrange
                var harness = new OpenWindowHarness("/missing", withBoard: false);
                AvaloniaFleetOpenWindow host = new(
                    harness.Services,
                    BoardHostOptions.Parse(["--appearance", "light"]),
                    harness.Picker,
                    new ManualHostScheduler());
                host.Window.Show();
                await host.ActiveOperation;
                host.Window.UpdateLayout();
                Dispatcher.UIThread.RunJobs();

                // Act
                host.Window.UpdateLayout();

                // Assert
                foreach (string tag in ChoiceButtonTags)
                {
                    Button button = ByTag<Button>(host.Window, tag);
                    Border outline = Assert.IsType<Border>(button.Parent);
                    Assert.Equal(HorizontalAlignment.Stretch, outline.HorizontalAlignment);
                    Assert.Equal(HorizontalAlignment.Stretch, button.HorizontalAlignment);
                    Assert.True(outline.Bounds.Width > 200);
                    Assert.True(button.Bounds.Width > 200);
                    Assert.True(button.Bounds.Width >= outline.Bounds.Width - 8.5);
                    Assert.True(button.Bounds.Width <= outline.Bounds.Width);
                }

                host.Window.Close();
                return true;
            },
            CancellationToken.None);
    }

    // Test kind: collaboration test (headless preview state rendering).
    [Fact]
    public async Task OpenWindowPreviewRendersSelectedImportStateWithoutCallingWorkflowPorts()
    {
        await Session.Dispatch(
            async () =>
            {
                // Arrange
                string directory = Path.Combine(Path.GetTempPath(), "fleet-import-preview-" + Guid.NewGuid().ToString("N"));
                string readyFile = Path.Combine(directory, "ready.json");
                var harness = new OpenWindowHarness("/missing", withBoard: false);
                var scheduler = new CapturingHostScheduler();
                AvaloniaFleetOpenWindow host = new(
                    harness.Services,
                    BoardHostOptions.Parse(
                    [
                        "--preview", "import-confirm",
                        "--appearance", "light",
                        "--ready-file", readyFile,
                        "--exit-after-ms", "10",
                    ]),
                    harness.Picker,
                    scheduler);
                host.Window.Show();
                host.Window.UpdateLayout();
                scheduler.RunPosted();
                try
                {
                    // Act
                    await host.ActiveOperation;
                    using JsonDocument ready = JsonDocument.Parse(await File.ReadAllTextAsync(readyFile));

                    // Assert
                    Assert.Equal("ImportConfirm", ready.RootElement.GetProperty("page").GetString());
                    Assert.Equal("cancel", ready.RootElement.GetProperty("focus").GetString());
                    Grid root = Assert.IsType<Grid>(host.Window.Content);
                    Assert.Same(AvaloniaThemePalettes.Light.Canvas, root.Background);
                    Assert.Equal(0, harness.Inspector.InspectCalls);
                    Assert.Equal(0, harness.Import.ImportCalls);
                    scheduler.RunDelayed();
                    Assert.False(host.Window.IsVisible);
                }
                finally
                {
                    host.Window.Close();
                    if (Directory.Exists(directory))
                    {
                        Directory.Delete(directory, recursive: true);
                    }
                }

                return true;
            },
            CancellationToken.None);
    }

    // Test kind: collaboration test (headless open window).
    [Fact]
    public async Task OpenWindowImportSuccessDoneReturnsToWelcome()
    {
        await Session.Dispatch(
            async () =>
            {
                // Arrange
                var harness = new OpenWindowHarness("/missing", withBoard: false);
                harness.Picker.QueueArchive(FleetPickResult.Selected("/tmp/alder.zip"));
                harness.Import.PreviewResult = new FleetImportPreview(
                    "/tmp/alder.zip", "alder.zip", 1, "oc-fleet-backup", false, [], [".fleet/board.sqlite3"], [], 1);
                harness.Import.CheckResult = new FleetDestinationCheck(FleetDestinationStatus.New, "New folder", []);
                AvaloniaFleetOpenWindow host = new(harness.Services, BoardHostOptions.Parse([]), harness.Picker, new ManualHostScheduler());
                host.Window.Show();
                await host.ActiveOperation;
                Dispatcher.UIThread.RunJobs();

                // Act
                Click(ByTag<Button>(host.Window, "choose-archive"));
                await host.ActiveOperation;
                Click(ByTag<Button>(host.Window, "confirm-import"));
                await host.ActiveOperation;
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(FleetOpenPage.ImportSuccess, host.Workflow.View.Page);
                Click(ByTag<Button>(host.Window, "done"));
                await host.ActiveOperation;
                Dispatcher.UIThread.RunJobs();

                // Assert
                Assert.Equal(FleetOpenPage.Welcome, host.Workflow.View.Page);
                host.Window.Close();
                return true;
            },
            CancellationToken.None);
    }

    // Test kind: collaboration test (headless open window restore options).
    [Fact]
    public async Task OpenWindowRestoreAppliesInitialFilterSortAndDetailOptions()
    {
        await Session.Dispatch(
            async () =>
            {
                // Arrange
                using var temp = new TestBoardRoot();
                temp.SeedWithFixture();
                var harness = new OpenWindowHarness(temp.Root, withBoard: true);
                harness.Preferences.LoadResult = new FleetPreferencesLoad(
                    new FleetPreferences(temp.Root, [temp.Root]),
                    null);
                var options = BoardHostOptions.Parse(
                [
                    "--filter", "sample-task-01",
                    "--sort", "title",
                    "--sort-direction", "asc",
                    "--detail", "sample-task-01",
                ]);
                AvaloniaFleetOpenWindow host = new(harness.Services, options, harness.Picker, new ManualHostScheduler());
                host.Window.Show();
                await host.ActiveOperation;
                Dispatcher.UIThread.RunJobs();

                // Assert
                Assert.Equal("sample-task-01", ByTag<TextBox>(host.Window, "filter").Text);
                Assert.Contains("Sort: Title Asc", ByTag<TextBlock>(host.Window, "sort-summary").Text, StringComparison.Ordinal);
                Assert.NotNull(ByTag<TextBlock>(host.Window, "error-banner"));
                host.Window.Close();
                return true;
            },
            CancellationToken.None);
    }

    // Test kind: state-based unit/microtest (open application composition).
    [Fact]
    public void OpenApplicationFactoryAndApplicationComposeMainWindowAndTheme()
    {
        RunUi(() =>
        {
            var harness = new OpenWindowHarness("/missing", withBoard: false);
            var options = BoardHostOptions.Parse([]);
            var factory = new FleetOpenApplicationFactory(harness.Services, options);
            FleetOpenApplication application = factory.Create();
            application.Initialize();
            Assert.Contains(application.Styles, style => style is FluentTheme);
            Assert.Null(application.RequestedThemeVariant);

            using var lifetime = new ClassicDesktopStyleApplicationLifetime();
            application.ApplicationLifetime = lifetime;
            application.OnFrameworkInitializationCompleted();
            Window window = Assert.IsType<Window>(lifetime.MainWindow);
            Assert.Equal("Fleet", window.Title);
            Assert.Equal(700, window.Width);

            var lightFactory = new FleetOpenApplicationFactory(
                harness.Services,
                BoardHostOptions.Parse(["--appearance", "light"]));
            FleetOpenApplication lightApplication = lightFactory.Create();
            lightApplication.Initialize();
            Assert.Equal(ThemeVariant.Light, lightApplication.RequestedThemeVariant);

            var darkFactory = new FleetOpenApplicationFactory(
                harness.Services,
                BoardHostOptions.Parse(["--appearance", "dark"]));
            FleetOpenApplication darkApplication = darkFactory.Create();
            darkApplication.Initialize();
            Assert.Equal(ThemeVariant.Dark, darkApplication.RequestedThemeVariant);

            var noLifetime = factory.Create();
            noLifetime.Initialize();
            Assert.Null(Record.Exception(noLifetime.OnFrameworkInitializationCompleted));
        });
    }

    private static FleetOpenButtonView OpenButton(
        string key,
        string label,
        FleetOpenButtonKind kind,
        bool enabled,
        bool busy,
        bool focused) => new(key, label, kind, enabled, busy, focused);

    private static FleetOpenRestoreView DisabledOpenRestore() =>
        new(false, string.Empty, string.Empty, "No Fleet to Restore", "No last Fleet yet.");

    private static FleetOpenView OpenWelcomeView(
        bool restoreEnabled,
        IReadOnlyList<FleetOpenRecentView> recents) => new(
        FleetOpenPage.Welcome,
        "Fleet",
        "Welcome",
        "Welcome to Fleet",
        "Open a Fleet workspace to view its board, or import a portable archive into a new folder.",
        false,
        false,
        [],
        [],
        restoreEnabled
            ? new FleetOpenRestoreView(true, "Alder", "4 tasks · ~/alder", "Restore Alder", string.Empty)
            : new FleetOpenRestoreView(
                false,
                string.Empty,
                string.Empty,
                "No Fleet to Restore",
                "No last Fleet yet. This choice becomes available after you open a folder or import an archive."),
        recents,
        null,
        [
            OpenButton(
                "restore-last",
                restoreEnabled ? "Restore Alder" : "No Fleet to Restore",
                FleetOpenButtonKind.Primary,
                restoreEnabled,
                false,
                restoreEnabled),
            OpenButton(
                "choose-folder",
                "Choose Folder…",
                restoreEnabled ? FleetOpenButtonKind.Secondary : FleetOpenButtonKind.Primary,
                true,
                false,
                !restoreEnabled),
            OpenButton("choose-archive", "Choose Archive…", FleetOpenButtonKind.Secondary, true, false, false),
        ],
        restoreEnabled ? "restore-last" : "open-folder",
        null);

    private static FleetOpenView OpenSheetView(
        FleetOpenPage page,
        string eyebrow,
        string heading,
        bool isBusy,
        IReadOnlyList<FleetOpenNotice> notices,
        IReadOnlyList<FleetOpenSummaryRow> summary,
        FleetOpenImportView? import,
        string? actionNote = null) => new(
        page,
        "Fleet",
        eyebrow,
        heading,
        "Description text.",
        isBusy,
        true,
        notices,
        summary,
        DisabledOpenRestore(),
        [],
        import,
        [
            OpenButton("cancel", "Cancel", FleetOpenButtonKind.Secondary, true, false, false),
            OpenButton("close-action", "Close", FleetOpenButtonKind.Primary, true, isBusy, false),
        ],
        "cancel",
        actionNote);

    private sealed class FleetOpenActionRecorder
    {
        public int ShowPreferencesCalls { get; private set; }

        public int RestoreLastCalls { get; private set; }

        public int ChooseFolderCalls { get; private set; }

        public int ChooseArchiveCalls { get; private set; }

        public List<string> OpenRecentCalls { get; } = [];

        public List<string> RemoveRecentCalls { get; } = [];

        public List<string> LocateRecentCalls { get; } = [];

        public int CancelCalls { get; private set; }

        public int TryAgainCalls { get; private set; }

        public int ChooseAnotherFolderCalls { get; private set; }

        public int ChooseAnotherArchiveCalls { get; private set; }

        public int OpenReadOnlyCalls { get; private set; }

        public int ConfirmImportCalls { get; private set; }

        public int ChangeDestinationCalls { get; private set; }

        public int RetryImportCalls { get; private set; }

        public int OpenImportedCalls { get; private set; }

        public int DoneCalls { get; private set; }

        public int BackCalls { get; private set; }

        public FleetOpenActions Actions => new(
            ShowPreferences: () => ShowPreferencesCalls++,
            RestoreLast: () => RestoreLastCalls++,
            ChooseFolder: () => ChooseFolderCalls++,
            ChooseArchive: () => ChooseArchiveCalls++,
            OpenRecent: root => OpenRecentCalls.Add(root),
            RemoveRecent: root => RemoveRecentCalls.Add(root),
            LocateRecent: root => LocateRecentCalls.Add(root),
            Cancel: () => CancelCalls++,
            TryAgain: () => TryAgainCalls++,
            ChooseAnotherFolder: () => ChooseAnotherFolderCalls++,
            ChooseAnotherArchive: () => ChooseAnotherArchiveCalls++,
            OpenReadOnly: () => OpenReadOnlyCalls++,
            ConfirmImport: () => ConfirmImportCalls++,
            ChangeDestination: () => ChangeDestinationCalls++,
            RetryImport: () => RetryImportCalls++,
            OpenImported: () => OpenImportedCalls++,
            Done: () => DoneCalls++,
            Back: () => BackCalls++);
    }

    private sealed class OpenWindowHarness
    {
        public OpenWindowHarness(string root, bool withBoard)
        {
            Root = root;
            Inspector = new OpenInspectorFake(root, withBoard);
        }

        public string Root { get; set; }

        public OpenPreferencesFake Preferences { get; } = new();

        public OpenInspectorFake Inspector { get; }

        public OpenImportFake Import { get; } = new();

        public OpenPickerFake Picker { get; } = new();

        public FleetOpenServices Services => new(Preferences, Inspector, Import);
    }

    private sealed class OpenPreferencesFake : IFleetPreferences
    {
        public FleetPreferencesLoad LoadResult { get; set; } = new(FleetPreferences.Empty, null);

        public List<FleetPreferences> Saved { get; } = [];

        public string Location => "/tmp/fleet-preferences.json";

        public FleetPreferencesLoad Load() => LoadResult;

        public void Save(FleetPreferences preferences) => Saved.Add(preferences);
    }

    private sealed class OpenInspectorFake : IFleetInspector
    {
        public OpenInspectorFake(string root, bool withBoard)
        {
            Root = root;
            WithBoard = withBoard;
        }

        public string Root { get; set; }

        public bool WithBoard { get; }

        public bool ReadOnly { get; set; }

        public string? MissingRoot { get; set; }

        public FleetInspectionStatus? StatusOverride { get; set; }

        public ManualResetEventSlim? Gate { get; set; }

        public ManualResetEventSlim Started { get; } = new(false);

        public int InspectCalls { get; private set; }

        public OpenPauseReadPort Pause { get; } = new();

        public FleetInspection Inspect(string root)
        {
            InspectCalls++;
            Started.Set();
            Gate?.Wait();
            if (root == MissingRoot || !WithBoard || (StatusOverride is not null && root == Root))
            {
                string name = Path.GetFileName(root.TrimEnd(Path.DirectorySeparatorChar));
                return new FleetInspection(
                    StatusOverride ?? FleetInspectionStatus.Missing,
                    root,
                    string.IsNullOrEmpty(name) ? root : name,
                    "not a fleet workspace",
                    null);
            }

            var client = new BoardClient(
                new HostSnapshotPort(
                    new BoardSnapshot(
                        root,
                        Path.GetFileName(root),
                        "summary",
                        [
                            new BoardColumnSnapshot(
                                "doing",
                                "DOING",
                                [HostCard("sample-task-01", "Alpha task")]),
                        ])),
                new HostDetailPort());
            BoardView view = client.LoadInitial();
            return new FleetInspection(
                ReadOnly ? FleetInspectionStatus.ReadOnly : FleetInspectionStatus.Available,
                root,
                Path.GetFileName(root),
                null,
                new FleetBoardSession(root, Path.GetFileName(root), client, view, false, ReadOnly, Pause));
        }
    }

    private sealed class OpenPauseReadPort : ILoopPauseReadPort
    {
        public int ReadCalls { get; private set; }

        public LoopPauseState Read()
        {
            ReadCalls++;
            return new LoopPauseState();
        }
    }

    private sealed class OpenStatusPort : IStatusItemPort
    {
        private Action<BoardStatusAction>? _onAction;

        public bool InstallResult { get; init; } = true;

        public bool IsInstalled { get; private set; }

        public int TryInstallCalls { get; private set; }

        public int DisposeCalls { get; private set; }

        public List<BoardStatusItemView> Views { get; } = [];

        public bool TryInstall(Action<BoardStatusAction> onAction)
        {
            TryInstallCalls++;
            if (!InstallResult)
            {
                return false;
            }

            _onAction = onAction;
            IsInstalled = true;
            return true;
        }

        public void Show(BoardStatusItemView view) => Views.Add(view);

        public void Dispose()
        {
            DisposeCalls++;
            IsInstalled = false;
        }

        public void Raise(BoardStatusAction action) => _onAction!(action);
    }

    private sealed class OpenImportFake : IFleetImport
    {
        public FleetImportPreview? PreviewResult { get; set; }

        public FleetDestinationCheck CheckResult { get; set; } =
            new(FleetDestinationStatus.New, "New folder", []);

        public Exception? PreviewFailure { get; set; }

        public Exception? ImportFailure { get; set; }

        public int PreviewCalls { get; private set; }

        public ManualResetEventSlim? ImportGate { get; set; }

        public ManualResetEventSlim ImportStarted { get; } = new(false);

        public int ImportCalls { get; private set; }

        public FleetImportPreview Preview(string archive)
        {
            PreviewCalls++;
            if (PreviewFailure is not null)
            {
                throw PreviewFailure;
            }

            return PreviewResult ?? new FleetImportPreview(
                archive,
                Path.GetFileName(archive),
                1,
                "oc-fleet-backup",
                false,
                [],
                [".fleet/board.sqlite3"],
                [],
                1);
        }

        public FleetDestinationCheck CheckDestination(string destinationRoot) => CheckResult;

        public ImportFleetResult Import(string archive, string destinationRoot)
        {
            ImportCalls++;
            ImportStarted.Set();
            ImportGate?.Wait();
            if (ImportFailure is not null)
            {
                throw ImportFailure;
            }

            return new ImportFleetResult
            {
                Archive = archive,
                Schema = 1,
                Format = "oc-fleet-backup",
                Entries =
                [
                    new BackupManifestEntry
                    {
                        Path = ".fleet/board.sqlite3",
                        ByteSize = 1,
                        Sha256 = new string('a', 64),
                    },
                ],
            };
        }
    }

    private sealed class OpenPickerFake : IFleetPicker
    {
        private readonly Queue<FleetPickResult> _folder = new();
        private readonly Queue<FleetPickResult> _archive = new();
        private readonly Queue<TaskCompletionSource<FleetPickResult>> _folderGates = new();

        public void QueueFolder(FleetPickResult result) => _folder.Enqueue(result);

        public void QueueFolderGate(TaskCompletionSource<FleetPickResult> gate) => _folderGates.Enqueue(gate);

        public void QueueArchive(FleetPickResult result) => _archive.Enqueue(result);

        public Task<FleetPickResult> PickFolderAsync(string? startingDirectory)
        {
            if (_folderGates.Count > 0)
            {
                return _folderGates.Dequeue().Task;
            }

            FleetPickResult result = _folder.Count == 0 ? FleetPickResult.Cancelled : _folder.Dequeue();
            return Task.FromResult(result);
        }

        public Task<FleetPickResult> PickArchiveAsync(string? startingDirectory) =>
            Task.FromResult(_archive.Count == 0 ? FleetPickResult.Cancelled : _archive.Dequeue());
    }

    private sealed class CapturingHostScheduler : IBoardHostScheduler
    {
        public List<Action> Posted { get; } = [];

        public List<Action> Delayed { get; } = [];

        public IBoardHostTimer Schedule(TimeSpan interval, Action tick) => new NoOpTimer();

        public void Post(Action action) => Posted.Add(action);

        public void RunOnce(TimeSpan delay, Action action) => Delayed.Add(action);

        public void RunPosted()
        {
            foreach (Action action in Posted.ToArray())
            {
                Posted.Clear();
                action();
            }
        }

        public void RunDelayed()
        {
            foreach (Action action in Delayed.ToArray())
            {
                Delayed.Clear();
                action();
            }
        }
    }

    // Test kind: state-based unit/microtest (theme tokens).
    [Fact]
    public void ThemeTokenPropertiesExposeEverySemanticRoleForBothPalettes()
    {
        // Arrange
        AvaloniaThemeTokens[] palettes = [AvaloniaThemePalettes.Dark, AvaloniaThemePalettes.Light];

        // Act
        IBrush[] values = palettes.SelectMany(palette => new[]
        {
            palette.Canvas, palette.Panel, palette.Raised, palette.Hover, palette.Inset,
            palette.BorderSubtle, palette.BorderControl, palette.BorderStrong, palette.TextBase,
            palette.TextWeak, palette.TextMuted, palette.TextInverse, palette.Accent,
            palette.AccentHover, palette.AccentSoft, palette.FocusRing, palette.StatusInfo,
            palette.StatusSuccess, palette.StatusDanger, palette.StatusWarn, palette.StatusNeutral,
            palette.StatusInfoBg, palette.StatusSuccessBg, palette.StatusDangerBg,
            palette.StatusWarnBg, palette.StatusOnFill, palette.Scrim,
        }).ToArray();

        // Assert
        Assert.Equal(54, values.Length);
        Assert.All(values, value => Assert.IsType<SolidColorBrush>(value));
    }

    // Test kind: collaboration test (headless open window).
    [Fact]
    public async Task OpenWindowWelcomeRecentRestoreAndImportRecoveryActionsAreWired()
    {
        await Session.Dispatch(
            async () =>
            {
                // Arrange
                var temp = new TestBoardRoot();
                temp.SeedWithFixture();
                var harness = new OpenWindowHarness(temp.Root, withBoard: true);
                harness.Preferences.LoadResult = new FleetPreferencesLoad(
                    new FleetPreferences(null, [temp.Root, "/missing/recent"]),
                    null);
                harness.Inspector.MissingRoot = "/missing/recent";
                harness.Picker.QueueFolder(FleetPickResult.Selected(temp.Root));
                harness.Picker.QueueFolder(FleetPickResult.Cancelled);
                harness.Picker.QueueFolder(FleetPickResult.Selected("/tmp/other-destination"));
                harness.Picker.QueueArchive(FleetPickResult.Selected("/tmp/bad.zip"));
                harness.Import.PreviewResult = new FleetImportPreview(
                    "/tmp/bad.zip", "bad.zip", 1, "oc-fleet-backup", false, [], [".fleet/board.sqlite3"], [], 1);
                harness.Import.CheckResult = new FleetDestinationCheck(FleetDestinationStatus.New, "New folder", []);
                harness.Import.ImportFailure = new FleetException("disk full", "backup_import_failed");
                AvaloniaFleetOpenWindow host = new(harness.Services, BoardHostOptions.Parse([]), harness.Picker, new ManualHostScheduler());
                host.Window.Show();
                await host.ActiveOperation;
                Dispatcher.UIThread.RunJobs();

                // Act: recent open + cancel back to welcome via preferences
                Click(ByTag<Button>(host.Window, "recent-open:" + temp.Root));
                await host.ActiveOperation;
                Dispatcher.UIThread.RunJobs();
                Assert.NotNull(ByTag<TextBox>(host.Window, "filter"));
                host.Window.Close();

                // Arrange fresh host for missing-recent locate/remove/restore/error paths
                var second = new OpenWindowHarness("/missing/recent", withBoard: false);
                second.Preferences.LoadResult = new FleetPreferencesLoad(
                    new FleetPreferences("/missing/recent", ["/missing/recent"]),
                    null);
                second.Inspector.MissingRoot = "/missing/recent";
                second.Inspector.StatusOverride = FleetInspectionStatus.Unreadable;
                second.Picker.QueueFolder(FleetPickResult.Selected("/missing/located"));
                second.Picker.QueueFolder(FleetPickResult.Cancelled);
                second.Picker.QueueArchive(FleetPickResult.Selected("/tmp/bad.zip"));
                second.Import.PreviewResult = new FleetImportPreview(
                    "/tmp/bad.zip", "bad.zip", 1, "oc-fleet-backup", false, [], [".fleet/board.sqlite3"], [], 1);
                second.Import.CheckResult = new FleetDestinationCheck(FleetDestinationStatus.New, "New folder", []);
                second.Import.ImportFailure = new FleetException("disk full", "backup_import_failed");
                AvaloniaFleetOpenWindow secondHost = new(second.Services, BoardHostOptions.Parse([]), second.Picker, new ManualHostScheduler());
                secondHost.Window.Show();
                await secondHost.ActiveOperation;
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(FleetOpenPage.BoardReadFailure, secondHost.Workflow.View.Page);
                Click(ByTag<Button>(secondHost.Window, "try-again"));
                await secondHost.ActiveOperation;
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(FleetOpenPage.BoardReadFailure, secondHost.Workflow.View.Page);
                Click(ByTag<Button>(secondHost.Window, "cancel"));
                await secondHost.ActiveOperation;
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(FleetOpenPage.Welcome, secondHost.Workflow.View.Page);
                second.Inspector.StatusOverride = null;
                Click(ByTag<Button>(secondHost.Window, "recent-locate:/missing/recent"));
                await secondHost.ActiveOperation;
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(FleetOpenPage.FolderValidation, secondHost.Workflow.View.Page);
                Click(ByTag<Button>(secondHost.Window, "cancel"));
                await secondHost.ActiveOperation;
                Click(ByTag<Button>(secondHost.Window, "recent-remove:/missing/recent"));
                await secondHost.ActiveOperation;
                Assert.Empty(secondHost.Workflow.View.Recents);
                secondHost.Window.Close();

                // Arrange restore-last and import error recovery/destination/retry/done paths
                var third = new OpenWindowHarness(temp.Root, withBoard: true);
                third.Preferences.LoadResult = new FleetPreferencesLoad(
                    new FleetPreferences(temp.Root, [temp.Root]),
                    null);
                third.Inspector.Root = temp.Root;
                third.Picker.QueueArchive(FleetPickResult.Selected("/tmp/bad.zip"));
                third.Picker.QueueFolder(FleetPickResult.Selected("/tmp/other-destination"));
                third.Import.PreviewResult = new FleetImportPreview(
                    "/tmp/bad.zip", "bad.zip", 1, "oc-fleet-backup", false, [], [".fleet/board.sqlite3"], [], 1);
                third.Import.CheckResult = new FleetDestinationCheck(FleetDestinationStatus.New, "New folder", []);
                third.Import.ImportFailure = new FleetException("disk full", "backup_import_failed");
                third.Inspector.StatusOverride = FleetInspectionStatus.Missing;
                AvaloniaFleetOpenWindow thirdHost = new(third.Services, BoardHostOptions.Parse([]), third.Picker, new ManualHostScheduler());
                thirdHost.Window.Show();
                await thirdHost.ActiveOperation;
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(FleetOpenPage.FolderValidation, thirdHost.Workflow.View.Page);
                Click(ByTag<Button>(thirdHost.Window, "cancel"));
                await thirdHost.ActiveOperation;
                Dispatcher.UIThread.RunJobs();
                third.Inspector.StatusOverride = null;
                // start board open path from welcome restore
                Click(ByTag<Button>(thirdHost.Window, "restore-last"));
                await thirdHost.ActiveOperation;
                Dispatcher.UIThread.RunJobs();
                Assert.NotNull(ByTag<TextBox>(thirdHost.Window, "filter"));
                thirdHost.Window.Close();

                var fourth = new OpenWindowHarness("/missing", withBoard: false);
                fourth.Picker.QueueArchive(FleetPickResult.Selected("/tmp/bad.zip"));
                fourth.Picker.QueueFolder(FleetPickResult.Selected("/tmp/other-destination"));
                fourth.Import.PreviewResult = new FleetImportPreview(
                    "/tmp/bad.zip", "bad.zip", 1, "oc-fleet-backup", false, [], [".fleet/board.sqlite3"], [], 1);
                fourth.Import.CheckResult = new FleetDestinationCheck(FleetDestinationStatus.New, "New folder", []);
                fourth.Import.ImportFailure = new FleetException("disk full", "backup_import_failed");
                AvaloniaFleetOpenWindow fourthHost = new(fourth.Services, BoardHostOptions.Parse([]), fourth.Picker, new ManualHostScheduler());
                fourthHost.Window.Show();
                await fourthHost.ActiveOperation;
                Dispatcher.UIThread.RunJobs();
                Click(ByTag<Button>(fourthHost.Window, "choose-archive"));
                await fourthHost.ActiveOperation;
                Click(ByTag<Button>(fourthHost.Window, "change-destination"));
                await fourthHost.ActiveOperation;
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(FleetOpenPage.ImportConfirm, fourthHost.Workflow.View.Page);
                Click(ByTag<Button>(fourthHost.Window, "confirm-import"));
                await fourthHost.ActiveOperation;
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(FleetOpenPage.ImportError, fourthHost.Workflow.View.Page);
                Click(ByTag<Button>(fourthHost.Window, "try-again"));
                await fourthHost.ActiveOperation;
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(FleetOpenPage.ImportError, fourthHost.Workflow.View.Page);
                Click(ByTag<Button>(fourthHost.Window, "choose-archive"));
                await fourthHost.ActiveOperation;
                // cancelled archive picker -> stays import error, then done path via direct success not reachable; close
                fourthHost.Window.Close();
                temp.Dispose();
                return true;
            },
            CancellationToken.None);
    }
}
