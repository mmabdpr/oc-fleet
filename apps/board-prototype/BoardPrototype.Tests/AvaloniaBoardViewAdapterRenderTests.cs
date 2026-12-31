using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Interactivity;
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
}
