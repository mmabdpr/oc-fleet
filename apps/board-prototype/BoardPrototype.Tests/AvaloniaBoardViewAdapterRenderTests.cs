using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Documents;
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
    private static readonly string[] ChoiceButtonTags = ["open-folder", "choose-archive"];
    private static readonly string[] SummaryLabels =
    [
        "Workspace",
        "Archive",
        "Source archive",
        "Location",
        "Selected folder",
        "Destination",
        "Existing files",
        "Writes",
    ];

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
            try
            {
                // Act
                ShowWindow(window);

                // Assert
                ScrollViewer scroll = ByTag<ScrollViewer>(window, "board-scroll");
                Assert.True(
                    scroll.Extent.Width <= scroll.Viewport.Width,
                    $"eight columns need {scroll.Extent.Width} but default viewport is {scroll.Viewport.Width}");
                Assert.Equal(ScrollBarVisibility.Auto, scroll.HorizontalScrollBarVisibility);
            }
            finally
            {
                window.Close();
            }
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
            try
            {
                // Act
                ShowWindow(window);

                // Assert
                ScrollViewer scroll = ByTag<ScrollViewer>(window, "board-scroll");
                Assert.True(
                    scroll.Extent.Width > scroll.Viewport.Width,
                    $"eight columns need {scroll.Extent.Width} but minimum viewport is {scroll.Viewport.Width}");
                Assert.Equal(ScrollBarVisibility.Auto, scroll.HorizontalScrollBarVisibility);
            }
            finally
            {
                window.Close();
            }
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
            try
            {
                // Act
                SetFilterTextAndPump(filter, "beta");

                // Assert
                Assert.Equal(["beta"], recorder.SetFilters);
            }
            finally
            {
                window.Close();
            }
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
            try
            {
                // Act
                filter.RaiseEvent(new TextChangedEventArgs(TextBox.TextChangedEvent));

                // Assert
                Assert.Empty(recorder.SetFilters);
            }
            finally
            {
                window.Close();
            }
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
            ShowWindow(window);
            try
            {
                // Act
                WriteableBitmap? frame = window.CaptureRenderedFrame();

                // Assert
                Assert.NotNull(frame);
                Assert.True(frame!.PixelSize.Width >= 1200);
                Assert.True(frame.PixelSize.Height >= 800);
            }
            finally
            {
                window.Close();
            }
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
            try
            {
                // Act
                surface.SetTitle("Board title");

                // Assert
                Assert.Equal("Board title", window.Title);
            }
            finally
            {
                window.Close();
            }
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
            ShowWindow(window);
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
                CleanupDirectory(directory);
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
            try
            {
                // Act
                Exception exception = Record.Exception(() => surface.CaptureScreenshot("unused.png"));

                // Assert
                Assert.IsType<InvalidOperationException>(exception);
            }
            finally
            {
                window.Close();
            }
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

            try
            {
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
            }
            finally
            {
                window.Close();
            }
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

            try
            {
                // Act
                surface.ShowView(next, recorder.Actions);

                // Assert
                Button restoredSync = ByTag<Button>(window, "sync");
                Assert.True(restoredSync.IsFocused);
            }
            finally
            {
                window.Close();
            }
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

            try
            {
                // Act
                surface.ShowView(MinimalView(), recorder.Actions);

                // Assert
                Assert.DoesNotContain(
                    Descendants(window).OfType<Control>(),
                    control => Equals(control.Tag, "clear-filter"));
            }
            finally
            {
                window.Close();
            }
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

            try
            {
                // Act
                surface.ShowView(MinimalView(), recorder.Actions);

                // Assert
                Assert.NotNull(ByTag<TextBox>(window, "filter"));
            }
            finally
            {
                window.Close();
            }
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
                TypeText(window, "al");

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
                CleanupDirectory(directory);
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
            Window? created = null;
            try
            {
                // Act
                created = AvaloniaBoardHost.CreateWindow(fixture.Startup, extras: null);

                // Assert
                Assert.Equal(1440, created.Width);
                Assert.Equal(900, created.Height);
                Assert.Equal(960, created.MinWidth);
                Assert.Equal(600, created.MinHeight);
                Assert.Equal($"Fleet board — {Path.GetFileName(fixture.Temp.Root)}", created.Title);
                Assert.NotNull(ByTag<TextBox>(created, "filter"));
            }
            finally
            {
                created?.Close();
            }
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

    private static void ShowWindow(Window window)
    {
        window.Show();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
    }

    private static void ClickAndPump(Button button)
    {
        Click(button);
        Dispatcher.UIThread.RunJobs();
    }

    private static void FocusAndPump(Control control)
    {
        control.Focus();
        Dispatcher.UIThread.RunJobs();
    }

    private static void SetFilterTextAndPump(TextBox filter, string text)
    {
        filter.Text = text;
        Dispatcher.UIThread.RunJobs();
    }

    private static void TypeText(Window window, string text)
    {
        foreach (char character in text)
        {
            window.KeyTextInput(character.ToString());
        }
    }

    private static async Task ShowAndWaitAsync(AvaloniaFleetOpenWindow host)
    {
        host.Window.Show();
        host.Window.UpdateLayout();
        await host.ActiveOperation;
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task StartConfirmImportAsync(AvaloniaFleetOpenWindow host, OpenImportFake import)
    {
        Click(ByTag<Button>(host.Window, "confirm-import"));
        if (!import.ImportStarted.Wait(TimeSpan.FromSeconds(5)))
        {
            throw new TimeoutException("import did not start");
        }

        Dispatcher.UIThread.RunJobs();
        await Task.CompletedTask;
    }

    private static async Task CloseWhileInspectionAsync(
        AvaloniaFleetOpenWindow host,
        OpenWindowHarness harness,
        ManualResetEventSlim gate)
    {
        Click(ByTag<Button>(host.Window, "open-folder"));
        if (!harness.Inspector.Started.Wait(TimeSpan.FromSeconds(5)))
        {
            throw new TimeoutException("inspection did not start");
        }

        CloseAndPump(host.Window);
        gate.Set();
        await host.ActiveOperation;
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task PressEscapeDuringOpeningAsync(
        AvaloniaFleetOpenWindow host,
        ManualResetEventSlim gate)
    {
        host.Window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        host.Window.KeyRelease(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        Dispatcher.UIThread.RunJobs();
        gate.Set();
        await host.ActiveOperation;
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task RunPendingGuardScenarioAsync(
        AvaloniaFleetOpenWindow host,
        OpenWindowHarness harness,
        TaskCompletionSource<FleetPickResult> firstPick,
        TaskCompletionSource<FleetPickResult> secondPick,
        ManualResetEventSlim gate,
        string root)
    {
        Click(ByTag<Button>(host.Window, "open-folder"));
        Task firstOperation = host.ActiveOperation;
        Click(ByTag<Button>(host.Window, "open-folder"));
        Task secondOperation = host.ActiveOperation;
        firstPick.SetResult(FleetPickResult.Selected(root));
        await Task.Run(() =>
        {
            if (!harness.Inspector.Started.Wait(TimeSpan.FromSeconds(5)))
            {
                throw new TimeoutException("inspection did not start");
            }
        });
        Dispatcher.UIThread.RunJobs();
        Click(ByTag<Button>(host.Window, "preferences"));
        secondPick.SetResult(FleetPickResult.Selected(root));
        await secondOperation;
        Dispatcher.UIThread.RunJobs();
        gate.Set();
        await firstOperation;
        Dispatcher.UIThread.RunJobs();
    }

    private static void RaiseReopenAndPump(AvaloniaHostLauncherTests.ReopenLifetimeProxy proxy)
    {
        proxy.Raise(ActivationKind.Reopen);
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task ClickAndWaitAsync(AvaloniaFleetOpenWindow host, string tag)
    {
        Click(ByTag<Button>(host.Window, tag));
        await host.ActiveOperation;
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task PressEscapeAndWaitAsync(AvaloniaFleetOpenWindow host)
    {
        host.Window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        host.Window.KeyRelease(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        await host.ActiveOperation;
        Dispatcher.UIThread.RunJobs();
    }

    private static void CloseAndPump(Window window)
    {
        window.Close();
        Dispatcher.UIThread.RunJobs();
    }

    private static void RaiseStatusAndPump(OpenStatusPort status, BoardStatusAction action)
    {
        status.Raise(action);
        Dispatcher.UIThread.RunJobs();
    }

    private static void RunDelayedAndPump(CapturingHostScheduler scheduler)
    {
        scheduler.RunDelayed();
        Dispatcher.UIThread.RunJobs();
    }

    private static void RunPostedAndPump(CapturingHostScheduler scheduler)
    {
        scheduler.RunPosted();
        Dispatcher.UIThread.RunJobs();
    }

    private static void CleanupDirectory(string directory)
    {
        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static void AssertSummaryBeforeNotices(Control content)
    {
        Border sheet = ByTag<Border>(content, "sheet");
        var stack = Assert.IsType<StackPanel>(sheet.Child);
        List<Control> children = [.. stack.Children];
        int summaryIndex = children.FindIndex(child => child is Border border && Equals(border.Tag, "summary"));
        int noticeIndex = children.FindIndex(
            child => child is Border border && border.Tag is string tag && tag.StartsWith("banner:", StringComparison.Ordinal));
        Assert.True(summaryIndex >= 0);
        Assert.True(noticeIndex > summaryIndex);
    }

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
    public void OpenAdapterRendersOpeningLoadingWithSpinnerSkeletonAndDisabledActions()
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
            Assert.Equal(20, ByTag<TextBlock>(content, "opening-heading").FontSize);
            Assert.Equal(TextAlignment.Left, ByTag<TextBlock>(content, "opening-description").TextAlignment);
            Assert.NotNull(ByTag<Border>(content, "opening-spinner"));
            Assert.NotNull(ByTag<StackPanel>(content, "opening-skeleton"));
            Assert.DoesNotContain(Descendants(content).OfType<ProgressBar>(), bar => Equals(bar.Tag, "opening-progress"));
            Assert.False(ByTag<Button>(content, "cancel").IsEnabled);
            Button busy = ByTag<Button>(content, "opening");
            Assert.Equal("◌ Opening…", busy.Content);
            Assert.False(busy.IsEnabled);
            Assert.False(ByTag<Button>(content, "preferences").IsEnabled);
        });
    }

    // Test kind: state-based unit/microtest (render projection).
    [Fact]
    public void OpenAdapterBusyOpeningButtonIgnoresClicks()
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
            Control content = AvaloniaFleetOpenAdapter.BuildContent(view, recorder.Actions);
            Button busy = ByTag<Button>(content, "opening");

            // Act
            Click(busy);

            // Assert
            Assert.Equal(0, recorder.CancelCalls);
            Assert.Equal(0, recorder.TryAgainCalls);
        });
    }
    // Test kind: state-based unit/microtest (open/import render projection).
    [Fact]
    public void OpenAdapterRendersReadOnlySummaryModeAsSingleWarningChip()
    {
        RunUi(() =>
        {
            // Arrange
            var recorder = new FleetOpenActionRecorder();
            FleetOpenView view = OpenSheetView(
                FleetOpenPage.ReadOnly,
                "Open Folder · Archive",
                "Opened read-only",
                false,
                [],
                [
                    new FleetOpenSummaryRow("Workspace", "Archive · ~/archive"),
                    new FleetOpenSummaryRow("Mode", string.Empty, "Read-only", true),
                ],
                null);

            // Act
            Control content = AvaloniaFleetOpenAdapter.BuildContent(view, recorder.Actions);

            // Assert
            Assert.NotNull(ByTag<Border>(content, "summary-chip:Mode"));
            Assert.DoesNotContain(Descendants(content).OfType<TextBlock>(), text => text.Text == "Read-only" && text.Tag is null);
            Assert.Contains(Descendants(ByTag<Border>(content, "summary-chip:Mode")).OfType<TextBlock>(), text => text.Text == "▲ Read-only");
        });
    }

    // Test kind: state-based unit/microtest (open/import render projection).
    [Fact]
    public void OpenAdapterRendersSummaryLabelsSemiboldAndMonospaceValues()
    {
        RunUi(() =>
        {
            // Arrange
            var recorder = new FleetOpenActionRecorder();
            FleetOpenView view = OpenSheetView(
                FleetOpenPage.ImportConfirm,
                "Import Archive · Confirm",
                "Import “alder-backup.zip”?",
                false,
                [],
                [
                    new FleetOpenSummaryRow("Workspace", "Archive Workspace · ~/Fleets/archive"),
                    new FleetOpenSummaryRow("Archive", "alder-backup.zip"),
                    new FleetOpenSummaryRow("Source archive", "alder-backup.zip"),
                    new FleetOpenSummaryRow("Location", "/Users/alex/Fleets/preferences.json"),
                    new FleetOpenSummaryRow("Selected folder", "~/Fleets/alder"),
                    new FleetOpenSummaryRow("Destination", "/tmp/alder"),
                    new FleetOpenSummaryRow("Existing files", "notes.txt"),
                    new FleetOpenSummaryRow("Writes", "Creates files"),
                ],
                null);

            // Act
            Control content = AvaloniaFleetOpenAdapter.BuildContent(view, recorder.Actions);

            // Assert
            foreach (string label in SummaryLabels)
            {
                Assert.Equal(
                    FontWeight.SemiBold,
                    ByTag<TextBlock>(content, "summary-label:" + label).FontWeight);
            }

            Assert.Equal(AvaloniaDesign.Mono, ByTag<TextBlock>(content, "summary:Archive").FontFamily);
            Assert.Equal(AvaloniaDesign.Mono, ByTag<TextBlock>(content, "summary:Source archive").FontFamily);
            Assert.Equal(AvaloniaDesign.Mono, ByTag<TextBlock>(content, "summary:Location").FontFamily);
            Assert.Equal(AvaloniaDesign.Mono, ByTag<TextBlock>(content, "summary:Selected folder").FontFamily);
            Assert.Equal(AvaloniaDesign.Mono, ByTag<TextBlock>(content, "summary:Destination").FontFamily);
            Assert.Equal(AvaloniaDesign.Mono, ByTag<TextBlock>(content, "summary:Existing files").FontFamily);
            Assert.NotEqual(AvaloniaDesign.Mono, ByTag<TextBlock>(content, "summary:Writes").FontFamily);
            TextBlock workspace = ByTag<TextBlock>(content, "summary:Workspace");
            Assert.NotNull(workspace.Inlines);
            List<Run> runs = workspace.Inlines!.OfType<Run>().ToList();
            Assert.Equal(2, runs.Count);
            Assert.Equal("Archive Workspace · ", runs[0].Text);
            Assert.NotEqual(AvaloniaDesign.Mono, runs[0].FontFamily);
            Assert.Equal("~/Fleets/archive", runs[1].Text);
            Assert.Equal(AvaloniaDesign.Mono, runs[1].FontFamily);
        });
    }

    // Test kind: state-based unit/microtest (open/import render projection).
    [Fact]
    public void OpenAdapterRendersWorkspaceSummaryWithoutPathAsPlainTextAndInlineReadOnlyChip()
    {
        RunUi(() =>
        {
            // Arrange
            var recorder = new FleetOpenActionRecorder();
            FleetOpenView view = OpenSheetView(
                FleetOpenPage.ReadOnly,
                "Open Folder · Archive",
                "Opened read-only",
                false,
                [],
                [
                    new FleetOpenSummaryRow("Workspace", "Archive Workspace"),
                    new FleetOpenSummaryRow("Mode", string.Empty, "Read-only", true),
                ],
                null);

            // Act
            Control content = AvaloniaFleetOpenAdapter.BuildContent(view, recorder.Actions);

            // Assert
            TextBlock workspace = ByTag<TextBlock>(content, "summary:Workspace");
            Assert.Equal("Archive Workspace", workspace.Text);
            Assert.NotEqual(AvaloniaDesign.Mono, workspace.FontFamily);
            Border chip = ByTag<Border>(content, "summary-chip:Mode");
            Assert.Equal(HorizontalAlignment.Left, chip.HorizontalAlignment);
        });
    }

    // Test kind: state-based unit/microtest (open/import render projection).
    [Fact]
    public void OpenAdapterWelcomeUsesMockupBodyAndCardSpacing()
    {
        RunUi(() =>
        {
            // Arrange
            var recorder = new FleetOpenActionRecorder();
            FleetOpenView view = OpenWelcomeView(restoreEnabled: true, []);

            // Act
            Control content = AvaloniaFleetOpenAdapter.BuildContent(view, recorder.Actions);

            // Assert
            Border body = ByTag<Border>(content, "open-body");
            Assert.Equal(24, body.Padding.Left);
            Assert.Equal(24, body.Padding.Top);
            Assert.Equal(24, body.Padding.Right);
            Assert.Equal(24, body.Padding.Bottom);
            Assert.Equal(16, ByTag<Border>(content, "restore-card").Padding.Left);
            Assert.Equal(16, ByTag<Border>(content, "restore-card").Padding.Top);
            Assert.Equal(16, ByTag<Border>(content, "choice-open-folder").Padding.Left);
            Assert.Equal(16, ByTag<Border>(content, "choice-import").Padding.Left);
        });
    }

    // Test kind: state-based unit/microtest (open/import render projection).
    [Fact]
    public void OpenAdapterRendersOpeningAsLeftAlignedSpinnerAndSkeleton()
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
            Assert.Equal(AvaloniaDesign.Type20, ByTag<TextBlock>(content, "opening-heading").FontSize);
            Assert.Equal(TextAlignment.Left, ByTag<TextBlock>(content, "opening-description").TextAlignment);
            Assert.NotNull(ByTag<Border>(content, "opening-spinner"));
            StackPanel skeleton = ByTag<StackPanel>(content, "opening-skeleton");
            Assert.Equal(2, Descendants(skeleton).OfType<Border>().Count(border => Equals(border.Tag, "opening-skeleton-row")));
            Assert.Equal(2, Descendants(skeleton).OfType<Border>().Count(border => Equals(border.Tag, "opening-skeleton-line")));
            Assert.DoesNotContain(Descendants(content).OfType<ProgressBar>(), bar => Equals(bar.Tag, "opening-progress"));
            Assert.False(ByTag<Button>(content, "cancel").IsEnabled);
            Assert.Equal("◌ Opening…", ByTag<Button>(content, "opening").Content);
        });
    }

    // Test kind: state-based unit/microtest (open/import render projection).
    [Fact]
    public void OpenAdapterRendersRecentRowRemoveAsGhostAndDistinguishesExistingFolderWithoutBoard()
    {
        RunUi(() =>
        {
            // Arrange
            var recorder = new FleetOpenActionRecorder();
            FleetOpenRecentView missingFolder = new(
                "/workspace/missing",
                "Missing",
                "~/missing",
                "Last opened last week",
                "Folder missing",
                FleetOpenTone.Danger,
                false,
                true,
                FolderMissing: true);
            FleetOpenRecentView noBoard = new(
                "/workspace/noboard",
                "No board",
                "~/noboard",
                "Last opened last week",
                "Folder missing",
                FleetOpenTone.Danger,
                false,
                true,
                FolderMissing: false);
            FleetOpenView view = OpenWelcomeView(restoreEnabled: true, [missingFolder, noBoard]);

            // Act
            Control content = AvaloniaFleetOpenAdapter.BuildContent(view, recorder.Actions);

            // Assert
            Button remove = ByTag<Button>(content, "recent-remove:/workspace/missing");
            Assert.Equal(Colors.Transparent, Assert.IsAssignableFrom<ISolidColorBrush>(remove.Background).Color);
            Assert.Equal(Colors.Transparent, Assert.IsAssignableFrom<ISolidColorBrush>(remove.BorderBrush).Color);
            Assert.Equal(AvaloniaDesign.Space12, remove.Padding.Left);
            Assert.Contains("no longer at that location", ByTag<TextBlock>(content, "recent-note:/workspace/missing").Text, StringComparison.Ordinal);
            Assert.Contains("doesn’t contain a Fleet board", ByTag<TextBlock>(content, "recent-note:/workspace/noboard").Text, StringComparison.Ordinal);
        });
    }

    // Test kind: collaboration test (headless preview state rendering).
    [Fact]
    public async Task OpenWindowPreviewWelcomeRecentsRemoveActionIsNoOp()
    {
        await Session.Dispatch(
            async () =>
            {
                // Arrange
                string directory = Path.Combine(Path.GetTempPath(), "fleet-open-preview-" + Guid.NewGuid().ToString("N"));
                string readyFile = Path.Combine(directory, "ready.json");
                var harness = new OpenWindowHarness("/missing", withBoard: false);
                AvaloniaFleetOpenWindow host = new(
                    harness.Services,
                    BoardHostOptions.Parse(["--preview", "welcome-recents", "--ready-file", readyFile]),
                    harness.Picker,
                    new CapturingHostScheduler());
                await ShowAndWaitAsync(host);
                try
                {
                    // Act
                    await ClickAndWaitAsync(host, "recent-remove:/Users/alex/Fleets/previous");

                    // Assert
                    Assert.Empty(harness.Preferences.Saved);
                    Assert.Equal(0, harness.Inspector.InspectCalls);
                    Assert.Equal(FleetOpenPage.Welcome, host.Workflow.View.Page);
                }
                finally
                {
                    host.Window.Close();
                    CleanupDirectory(directory);
                }

                return true;
            },
            CancellationToken.None);
    }

    // Test kind: state-based unit/microtest (window workflow).
    [Fact]
    public async Task OpenWindowPreviewWelcomeRecentsChooseFolderActionIsNoOp()
    {
        await Session.Dispatch(
            async () =>
            {
                // Arrange
                string directory = Path.Combine(Path.GetTempPath(), "fleet-open-preview-" + Guid.NewGuid().ToString("N"));
                string readyFile = Path.Combine(directory, "ready.json");
                var harness = new OpenWindowHarness("/missing", withBoard: false);
                AvaloniaFleetOpenWindow host = new(
                    harness.Services,
                    BoardHostOptions.Parse(["--preview", "welcome-recents", "--ready-file", readyFile]),
                    harness.Picker,
                    new CapturingHostScheduler());
                await ShowAndWaitAsync(host);
                try
                {
                    // Act
                    await ClickAndWaitAsync(host, "open-folder");

                    // Assert
                    Assert.Equal(0, harness.Picker.FolderCalls);
                    Assert.Equal(0, harness.Picker.ArchiveCalls);
                    Assert.Equal(0, harness.Inspector.InspectCalls);
                    Assert.Equal(FleetOpenPage.Welcome, host.Workflow.View.Page);
                }
                finally
                {
                    host.Window.Close();
                    CleanupDirectory(directory);
                }

                return true;
            },
            CancellationToken.None);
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
            TextBlock headingBlock = ByTag<TextBlock>(content, "loading-heading");
            Assert.Equal(heading, headingBlock.Text);
            Assert.Equal(AvaloniaDesign.Type20, headingBlock.FontSize);
            Assert.Equal(HorizontalAlignment.Left, headingBlock.HorizontalAlignment);
            Assert.Equal(TextAlignment.Left, headingBlock.TextAlignment);
            TextBlock description = ByTag<TextBlock>(content, "loading-description");
            Assert.Equal(TextAlignment.Left, description.TextAlignment);
            Assert.Equal(HorizontalAlignment.Left, description.HorizontalAlignment);
            Assert.NotNull(ByTag<Border>(content, "loading-spinner"));
            Assert.NotNull(ByTag<Border>(content, "loading-spinner-accent"));
            Assert.NotNull(ByTag<StackPanel>(content, "loading-skeleton"));
            Assert.DoesNotContain(Descendants(content).OfType<ProgressBar>(), bar => Equals(bar.Tag, "loading-progress"));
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
                Height = 720,
                Content = AvaloniaFleetOpenAdapter.BuildContent(view, recorder.Actions),
            };
            try
            {
                // Act
                ShowWindow(window);

                // Assert
                ScrollViewer scroll = ByTag<ScrollViewer>(window, "open-scroll");
                Assert.True(
                    scroll.Extent.Height <= scroll.Viewport.Height,
                    $"Welcome content extent {scroll.Extent.Height} exceeds viewport {scroll.Viewport.Height}.");
                Border empty = ByTag<Border>(window, "recent-empty");
                Assert.True(empty.IsEffectivelyVisible);
                Assert.True(empty.Bounds.Height > 0);
            }
            finally
            {
                window.Close();
            }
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
    public void OpenAdapterRendersSummaryBeforeNoticesOnImportConfirmSheet()
    {
        RunUi(() =>
        {
            // Arrange
            var recorder = new FleetOpenActionRecorder();
            FleetOpenView confirm = FleetOpenPreviewViews.Create(FleetOpenPreviewViews.ImportConfirm);

            // Act
            Control content = AvaloniaFleetOpenAdapter.BuildContent(confirm, recorder.Actions);

            // Assert
            Assert.True(confirm.SummaryBeforeNotices);
            AssertSummaryBeforeNotices(content);
        });
    }

    // Test kind: state-based unit/microtest (render projection).
    [Fact]
    public void OpenAdapterRendersSummaryBeforeNoticesOnImportBlockedSheet()
    {
        RunUi(() =>
        {
            // Arrange
            var recorder = new FleetOpenActionRecorder();
            FleetOpenView blocked = FleetOpenPreviewViews.Create(FleetOpenPreviewViews.ImportBlocked);

            // Act
            Control content = AvaloniaFleetOpenAdapter.BuildContent(blocked, recorder.Actions);

            // Assert
            Assert.True(blocked.SummaryBeforeNotices);
            AssertSummaryBeforeNotices(content);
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
        // Arrange

        // Act
        FleetOpenTone tone = AvaloniaFleetOpenAdapter.PageTone(page);

        // Assert
        Assert.Equal(expected, tone);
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
    public void OpenAdapterFocusedSheetButtonShowsFocusRing()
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
            ShowWindow(window);
            Button cancel = ByTag<Button>(window, "cancel");
            try
            {
                // Act
                FocusAndPump(cancel);

                // Assert
                Border cancelOutline = Assert.IsType<Border>(cancel.Parent);
                Assert.Same(AvaloniaThemePalettes.Dark.FocusRing, cancelOutline.BorderBrush);
                Assert.Equal(2, cancelOutline.BorderThickness.Left);
                Assert.Equal(2, cancelOutline.Padding.Left);
                Assert.Same(AvaloniaThemePalettes.Dark.BorderControl, cancel.BorderBrush);
                Assert.Equal(1, cancel.BorderThickness.Left);
            }
            finally
            {
                window.Close();
            }
        });
    }

    // Test kind: state-based unit/microtest (render projection).
    [Fact]
    public void OpenAdapterBlurredSheetButtonClearsFocusRing()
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
            ShowWindow(window);
            Button cancel = ByTag<Button>(window, "cancel");
            Button back = ByTag<Button>(window, "back");
            FocusAndPump(cancel);
            try
            {
                // Act
                FocusAndPump(back);

                // Assert
                Border cancelOutline = Assert.IsType<Border>(cancel.Parent);
                Assert.Same(Brushes.Transparent, cancelOutline.BorderBrush);
                Assert.Same(AvaloniaThemePalettes.Dark.BorderControl, cancel.BorderBrush);
                Assert.Equal(1, cancel.BorderThickness.Left);
                Border backOutline = Assert.IsType<Border>(back.Parent);
                Assert.Same(AvaloniaThemePalettes.Dark.FocusRing, backOutline.BorderBrush);
            }
            finally
            {
                window.Close();
            }
        });
    }

    // Test kind: state-based unit/microtest (render projection).
    [Fact]
    public void OpenAdapterSheetButtonCancelRoutesToItsAction()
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
            ShowWindow(window);
            try
            {
                // Act
                ClickAndPump(ByTag<Button>(window, "cancel"));

                // Assert
                Assert.Equal(1, recorder.TotalCalls);
                Assert.Equal(1, recorder.CancelCalls);
            }
            finally
            {
                window.Close();
            }
        });
    }

    // Test kind: state-based unit/microtest (render projection).
    [Fact]
    public void OpenAdapterSheetButtonBackRoutesToItsAction()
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
            ShowWindow(window);
            try
            {
                // Act
                ClickAndPump(ByTag<Button>(window, "back"));

                // Assert
                Assert.Equal(1, recorder.TotalCalls);
                Assert.Equal(1, recorder.BackCalls);
            }
            finally
            {
                window.Close();
            }
        });
    }

    // Test kind: state-based unit/microtest (render projection).
    [Fact]
    public void OpenAdapterSheetButtonChooseFolderRoutesToItsAction()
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
            ShowWindow(window);
            try
            {
                // Act
                ClickAndPump(ByTag<Button>(window, "choose-folder"));

                // Assert
                Assert.Equal(1, recorder.TotalCalls);
                Assert.Equal(1, recorder.ChooseAnotherFolderCalls);
            }
            finally
            {
                window.Close();
            }
        });
    }

    // Test kind: state-based unit/microtest (render projection).
    [Fact]
    public void OpenAdapterSheetButtonChooseArchiveRoutesToItsAction()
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
            ShowWindow(window);
            try
            {
                // Act
                ClickAndPump(ByTag<Button>(window, "choose-archive"));

                // Assert
                Assert.Equal(1, recorder.TotalCalls);
                Assert.Equal(1, recorder.ChooseAnotherArchiveCalls);
            }
            finally
            {
                window.Close();
            }
        });
    }

    // Test kind: state-based unit/microtest (render projection).
    [Fact]
    public void OpenAdapterSheetButtonRestoreLastRoutesToItsAction()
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
            ShowWindow(window);
            try
            {
                // Act
                ClickAndPump(ByTag<Button>(window, "restore-last"));

                // Assert
                Assert.Equal(1, recorder.TotalCalls);
                Assert.Equal(1, recorder.RestoreLastCalls);
            }
            finally
            {
                window.Close();
            }
        });
    }

    // Test kind: state-based unit/microtest (render projection).
    [Fact]
    public void OpenAdapterSheetButtonTryAgainRoutesToItsAction()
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
            ShowWindow(window);
            try
            {
                // Act
                ClickAndPump(ByTag<Button>(window, "try-again"));

                // Assert
                Assert.Equal(1, recorder.TotalCalls);
                Assert.Equal(1, recorder.RetryImportCalls);
            }
            finally
            {
                window.Close();
            }
        });
    }

    // Test kind: state-based unit/microtest (render projection).
    [Fact]
    public void OpenAdapterSheetButtonOpenReadOnlyRoutesToItsAction()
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
            ShowWindow(window);
            try
            {
                // Act
                ClickAndPump(ByTag<Button>(window, "open-read-only"));

                // Assert
                Assert.Equal(1, recorder.TotalCalls);
                Assert.Equal(1, recorder.OpenReadOnlyCalls);
            }
            finally
            {
                window.Close();
            }
        });
    }

    // Test kind: state-based unit/microtest (render projection).
    [Fact]
    public void OpenAdapterSheetButtonChangeDestinationRoutesToItsAction()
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
            ShowWindow(window);
            try
            {
                // Act
                ClickAndPump(ByTag<Button>(window, "change-destination"));

                // Assert
                Assert.Equal(1, recorder.TotalCalls);
                Assert.Equal(1, recorder.ChangeDestinationCalls);
            }
            finally
            {
                window.Close();
            }
        });
    }

    // Test kind: state-based unit/microtest (render projection).
    [Fact]
    public void OpenAdapterSheetButtonConfirmImportRoutesToItsAction()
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
            ShowWindow(window);
            try
            {
                // Act
                ClickAndPump(ByTag<Button>(window, "confirm-import"));

                // Assert
                Assert.Equal(1, recorder.TotalCalls);
                Assert.Equal(1, recorder.ConfirmImportCalls);
            }
            finally
            {
                window.Close();
            }
        });
    }

    // Test kind: state-based unit/microtest (render projection).
    [Fact]
    public void OpenAdapterSheetButtonOpenImportedRoutesToItsAction()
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
            ShowWindow(window);
            try
            {
                // Act
                ClickAndPump(ByTag<Button>(window, "open-imported"));

                // Assert
                Assert.Equal(1, recorder.TotalCalls);
                Assert.Equal(1, recorder.OpenImportedCalls);
            }
            finally
            {
                window.Close();
            }
        });
    }

    // Test kind: state-based unit/microtest (render projection).
    [Fact]
    public void OpenAdapterSheetButtonDoneRoutesToItsAction()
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
            ShowWindow(window);
            try
            {
                // Act
                ClickAndPump(ByTag<Button>(window, "done"));

                // Assert
                Assert.Equal(1, recorder.TotalCalls);
                Assert.Equal(1, recorder.DoneCalls);
            }
            finally
            {
                window.Close();
            }
        });
    }

    // Test kind: state-based unit/microtest (render projection).
    [Fact]
    public void OpenAdapterSheetButtonUnknownKeyHasNoAction()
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
            ShowWindow(window);
            try
            {
                // Act
                ClickAndPump(ByTag<Button>(window, "unknown"));

                // Assert
                Assert.Equal(0, recorder.TotalCalls);
            }
            finally
            {
                window.Close();
            }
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
            ShowWindow(window);
            Button primary = ByTag<Button>(window, "confirm-import");
            try
            {
                // Act
                FocusAndPump(primary);

                // Assert
                Border outline = Assert.IsType<Border>(primary.Parent);
                Assert.Same(AvaloniaThemePalettes.Light.FocusRing, outline.BorderBrush);
                Assert.NotSame(AvaloniaThemePalettes.Light.Accent, outline.BorderBrush);
                Assert.Same(AvaloniaThemePalettes.Light.Accent, primary.Background);
                Assert.Equal(2, outline.BorderThickness.Left);
                Assert.Equal(2, outline.Padding.Left);
                Assert.Equal(1, primary.BorderThickness.Left);
            }
            finally
            {
                window.Close();
            }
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
            Control content = AvaloniaFleetOpenAdapter.BuildContent(view, recorder.Actions);

            // Act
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
    public async Task AvaloniaFleetPickerWindowPickerFolderCancelledMapsToCancelled()
    {
        await Session.Dispatch(
            async () =>
            {
                // Arrange
                var window = new Window();
                window.Show();
                var picker = new AvaloniaFleetPicker(window);
                try
                {
                    // Act
                    FleetPickResult result = await picker.PickFolderAsync(null);

                    // Assert
                    Assert.Equal(FleetPickOutcome.Cancelled, result.Outcome);
                }
                finally
                {
                    window.Close();
                }
                return true;
            },
            CancellationToken.None);
    }

    // Test kind: contract test (adapter mapping).
    [Fact]
    public async Task AvaloniaFleetPickerWindowPickerArchiveCancelledMapsToCancelled()
    {
        await Session.Dispatch(
            async () =>
            {
                // Arrange
                var window = new Window();
                window.Show();
                var picker = new AvaloniaFleetPicker(window);
                try
                {
                    // Act
                    FleetPickResult result = await picker.PickArchiveAsync("/tmp");

                    // Assert
                    Assert.Equal(FleetPickOutcome.Cancelled, result.Outcome);
                }
                finally
                {
                    window.Close();
                }
                return true;
            },
            CancellationToken.None);
    }

    // Test kind: contract test (adapter mapping).
    [Fact]
    public async Task AvaloniaFleetPickerSelectedPickerFolderMapsSelectedPath()
    {
        await Session.Dispatch(
            async () =>
            {
                // Arrange
                var picker = new AvaloniaFleetPicker(
                    _ => Task.FromResult<IReadOnlyList<string?>>(["/tmp/alder"]),
                    _ => Task.FromResult<IReadOnlyList<string?>>([null]));

                // Act
                FleetPickResult result = await picker.PickFolderAsync("/tmp");

                // Assert
                Assert.Equal(FleetPickOutcome.Selected, result.Outcome);
                Assert.Equal("/tmp/alder", result.Path);
                return true;
            },
            CancellationToken.None);
    }

    // Test kind: contract test (adapter mapping).
    [Fact]
    public async Task AvaloniaFleetPickerSelectedPickerArchiveNullPathMapsNotLocal()
    {
        await Session.Dispatch(
            async () =>
            {
                // Arrange
                var picker = new AvaloniaFleetPicker(
                    _ => Task.FromResult<IReadOnlyList<string?>>(["/tmp/alder"]),
                    _ => Task.FromResult<IReadOnlyList<string?>>([null]));

                // Act
                FleetPickResult result = await picker.PickArchiveAsync("/tmp");

                // Assert
                Assert.Equal(FleetPickOutcome.NotLocal, result.Outcome);
                return true;
            },
            CancellationToken.None);
    }

    // Test kind: contract test (adapter mapping).
    [Fact]
    public async Task AvaloniaFleetPickerCancelledPickerFolderEmptySelectionMapsCancelled()
    {
        await Session.Dispatch(
            async () =>
            {
                // Arrange
                var picker = new AvaloniaFleetPicker(
                    _ => Task.FromResult<IReadOnlyList<string?>>([]),
                    _ => Task.FromResult<IReadOnlyList<string?>>([string.Empty]));

                // Act
                FleetPickResult result = await picker.PickFolderAsync(null);

                // Assert
                Assert.Equal(FleetPickOutcome.Cancelled, result.Outcome);
                return true;
            },
            CancellationToken.None);
    }

    // Test kind: contract test (adapter mapping).
    [Fact]
    public async Task AvaloniaFleetPickerCancelledPickerArchiveEmptyPathMapsNotLocal()
    {
        await Session.Dispatch(
            async () =>
            {
                // Arrange
                var picker = new AvaloniaFleetPicker(
                    _ => Task.FromResult<IReadOnlyList<string?>>([]),
                    _ => Task.FromResult<IReadOnlyList<string?>>([string.Empty]));

                // Act
                FleetPickResult result = await picker.PickArchiveAsync(null);

                // Assert
                Assert.Equal(FleetPickOutcome.NotLocal, result.Outcome);
                return true;
            },
            CancellationToken.None);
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
                await ShowAndWaitAsync(host);
                try
                {
                    // Act
                    await ClickAndWaitAsync(host, "open-folder");

                    // Assert
                    Assert.NotNull(ByTag<TextBox>(host.Window, "filter"));
                    Assert.Equal(1440, host.Window.Width);
                    Assert.StartsWith("Fleet board", host.Window.Title, StringComparison.Ordinal);
                    Assert.Single(harness.Preferences.Saved);
                    Assert.Equal(temp.Root, harness.Preferences.Saved[0].LastOpenedRoot);
                }
                finally
                {
                    host.Window.Close();
                    temp.Dispose();
                }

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
                try
                {
                    // Act
                    await ShowAndWaitAsync(host);

                    // Assert
                    Assert.Equal(FleetOpenPage.Welcome, host.Workflow.View.Page);
                    Assert.Equal(0, status.TryInstallCalls);
                    Assert.False(status.IsInstalled);
                    Assert.Empty(status.Views);
                }
                finally
                {
                    host.Window.Close();
                }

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
                await ShowAndWaitAsync(host);
                try
                {
                    // Act
                    await ClickAndWaitAsync(host, "open-folder");

                    // Assert
                    Assert.Equal(FleetOpenPage.FolderValidation, host.Workflow.View.Page);
                    Assert.Equal(0, status.TryInstallCalls);
                    Assert.False(status.IsInstalled);
                    Assert.Empty(status.Views);
                }
                finally
                {
                    host.Window.Close();
                }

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
                await ShowAndWaitAsync(host);
                await ClickAndWaitAsync(host, "open-folder");
                try
                {
                    // Act
                    await PressEscapeAndWaitAsync(host);

                    // Assert
                    Assert.Equal(FleetOpenPage.Welcome, host.Workflow.View.Page);
                    Assert.Equal(0, status.TryInstallCalls);
                    Assert.False(status.IsInstalled);
                    Assert.Empty(status.Views);
                }
                finally
                {
                    host.Window.Close();
                }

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
                try
                {
                    // Act
                    await ShowAndWaitAsync(host);

                    // Assert
                    Assert.Equal(1, status.TryInstallCalls);
                    Assert.True(status.IsInstalled);
                    BoardStatusItemView shown = Assert.Single(status.Views);
                    Assert.Equal(BoardStatusItemState.Running, shown.State);
                    Assert.Equal(Path.GetFileName(temp.Root), shown.WorkspaceName);
                    Assert.Equal(temp.Root, shown.WorkspacePath);
                    Assert.True(harness.Inspector.Pause.ReadCalls > 0);
                }
                finally
                {
                    RunDelayedAndPump(scheduler);
                    host.Window.Close();
                }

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
                await ShowAndWaitAsync(host);
                try
                {
                    // Act
                    await ClickAndWaitAsync(host, "open-folder");

                    // Assert
                    Assert.Equal(1, status.TryInstallCalls);
                    Assert.True(status.IsInstalled);
                    BoardStatusItemView shown = Assert.Single(status.Views);
                    Assert.Equal(BoardStatusItemState.Running, shown.State);
                    Assert.Equal(Path.GetFileName(temp.Root), shown.WorkspaceName);
                    Assert.Equal(temp.Root, shown.WorkspacePath);
                }
                finally
                {
                    RunDelayedAndPump(scheduler);
                    host.Window.Close();
                }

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
                await ShowAndWaitAsync(host);
                bool closed = false;
                host.Window.Closed += (_, _) => closed = true;
                try
                {
                    // Act
                    CloseAndPump(host.Window);

                    // Assert
                    Assert.False(host.Window.IsVisible);
                    Assert.False(closed);
                    Assert.True(status.IsInstalled);
                    Assert.Equal(0, status.DisposeCalls);
                }
                finally
                {
                    RunDelayedAndPump(scheduler);
                }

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
                await ShowAndWaitAsync(host);
                CloseAndPump(host.Window);
                try
                {
                    // Act
                    RaiseStatusAndPump(status, BoardStatusAction.OpenBoard);

                    // Assert
                    Assert.True(host.Window.IsVisible);
                    Assert.True(status.IsInstalled);
                }
                finally
                {
                    RunDelayedAndPump(scheduler);
                }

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
                await ShowAndWaitAsync(host);
                CloseAndPump(host.Window);
                using var lifetime = new ClassicDesktopStyleApplicationLifetime();
                lifetime.MainWindow = host.Window;
                IActivatableLifetime activatable = AvaloniaHostLauncherTests.ReopenLifetimeProxy.Create();
                var proxy = (AvaloniaHostLauncherTests.ReopenLifetimeProxy)(object)activatable;
                AvaloniaBoardHost.AttachReopenHandler(activatable, lifetime);
                try
                {
                    // Act
                    RaiseReopenAndPump(proxy);

                    // Assert
                    Assert.True(host.Window.IsVisible);
                }
                finally
                {
                    RunDelayedAndPump(scheduler);
                    host.Window.Close();
                }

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
                await ShowAndWaitAsync(host);

                // Act
                RunDelayedAndPump(scheduler);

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
                await ShowAndWaitAsync(host);

                // Act
                CloseAndPump(host.Window);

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
                await ShowAndWaitAsync(host);
                try
                {
                    // Act
                    RaiseStatusAndPump(status, BoardStatusAction.Refresh);

                    // Assert
                    Assert.Equal(1, status.TryInstallCalls);
                    Assert.Equal(BoardStatusItemState.Running, status.Views[^1].State);
                    Assert.Equal(Path.GetFileName(temp.Root), status.Views[^1].WorkspaceName);
                    Assert.Equal(before, temp.DirectorySnapshot());
                }
                finally
                {
                    RunDelayedAndPump(scheduler);
                    host.Window.Close();
                }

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
                await ShowAndWaitAsync(host);
                try
                {
                    // Act
                    await ClickAndWaitAsync(host, "open-folder");

                    // Assert
                    Assert.Equal(FleetOpenPage.FolderValidation, host.Workflow.View.Page);
                    Assert.Equal("Can’t open “workspace”", ByTag<TextBlock>(host.Window, "sheet-heading").Text);
                    Assert.False(ByTag<Button>(host.Window, "preferences").IsEnabled);
                }
                finally
                {
                    host.Window.Close();
                }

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
                await ShowAndWaitAsync(host);
                await ClickAndWaitAsync(host, "open-folder");
                try
                {
                    // Act
                    await ClickAndWaitAsync(host, "choose-folder");

                    // Assert
                    Assert.Equal(FleetOpenPage.FolderValidation, host.Workflow.View.Page);
                    Assert.Equal("choose-folder", host.Workflow.View.FocusKey);
                }
                finally
                {
                    host.Window.Close();
                }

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
                await ShowAndWaitAsync(host);
                await ClickAndWaitAsync(host, "open-folder");
                try
                {
                    // Act
                    await PressEscapeAndWaitAsync(host);

                    // Assert
                    Assert.Equal(FleetOpenPage.Welcome, host.Workflow.View.Page);
                    Assert.True(ByTag<Button>(host.Window, "preferences").IsEnabled);
                }
                finally
                {
                    host.Window.Close();
                }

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
                await ShowAndWaitAsync(host);
                try
                {
                    // Act
                    await ClickAndWaitAsync(host, "preferences");

                    // Assert
                    Assert.Equal(FleetOpenPage.Preferences, host.Workflow.View.Page);
                }
                finally
                {
                    host.Window.Close();
                }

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
                await ShowAndWaitAsync(host);
                await ClickAndWaitAsync(host, "preferences");
                try
                {
                    // Act
                    await ClickAndWaitAsync(host, "back");

                    // Assert
                    Assert.Equal(FleetOpenPage.Welcome, host.Workflow.View.Page);
                }
                finally
                {
                    host.Window.Close();
                }

                return true;
            },
            CancellationToken.None);
    }
    // Test kind: collaboration test (headless open window).
    [Fact]
    public async Task OpenWindowImportConfirmStartsImportingAndDisablesCancel()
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
                using var gate = new ManualResetEventSlim(false);
                harness.Import.ImportGate = gate;
                AvaloniaFleetOpenWindow host = new(harness.Services, BoardHostOptions.Parse([]), harness.Picker, new ManualHostScheduler());
                await ShowAndWaitAsync(host);
                await ClickAndWaitAsync(host, "choose-archive");
                try
                {
                    // Act
                    await StartConfirmImportAsync(host, harness.Import);

                    // Assert
                    Assert.Equal(FleetOpenPage.Importing, host.Workflow.View.Page);
                    Assert.NotNull(ByTag<TextBlock>(host.Window, "progress-label"));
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

    // Test kind: collaboration test (headless open window).
    [Fact]
    public async Task OpenWindowCloseIsBlockedWhileImportIsApplying()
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
                using var gate = new ManualResetEventSlim(false);
                harness.Import.ImportGate = gate;
                AvaloniaFleetOpenWindow host = new(harness.Services, BoardHostOptions.Parse([]), harness.Picker, new ManualHostScheduler());
                await ShowAndWaitAsync(host);
                await ClickAndWaitAsync(host, "choose-archive");
                await StartConfirmImportAsync(host, harness.Import);
                try
                {
                    // Act
                    CloseAndPump(host.Window);

                    // Assert
                    Assert.True(host.Window.IsVisible);
                    Assert.Equal(FleetOpenPage.Importing, host.Workflow.View.Page);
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

    // Test kind: collaboration test (headless open window).
    [Fact]
    public async Task OpenWindowImportSuccessOpensImportedBoard()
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
                AvaloniaFleetOpenWindow host = new(harness.Services, BoardHostOptions.Parse([]), harness.Picker, new ManualHostScheduler());
                await ShowAndWaitAsync(host);
                await ClickAndWaitAsync(host, "choose-archive");
                await ClickAndWaitAsync(host, "confirm-import");
                try
                {
                    // Act
                    await ClickAndWaitAsync(host, "open-imported");

                    // Assert
                    Assert.NotNull(ByTag<TextBox>(host.Window, "filter"));
                    Assert.Equal(1440, host.Window.Width);
                }
                finally
                {
                    host.Window.Close();
                }

                return true;
            },
            CancellationToken.None);
    }

    // Test kind: collaboration test (headless open window).
    [Fact]
    public async Task OpenWindowImportFailureShowsErrorSheet()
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
                await ShowAndWaitAsync(host);
                await ClickAndWaitAsync(host, "choose-archive");
                try
                {
                    // Act
                    await ClickAndWaitAsync(host, "confirm-import");

                    // Assert
                    Assert.Equal(FleetOpenPage.ImportError, host.Workflow.View.Page);
                    Assert.Equal("Import failed — destination untouched", ByTag<TextBlock>(host.Window, "sheet-heading").Text);
                }
                finally
                {
                    host.Window.Close();
                }

                return true;
            },
            CancellationToken.None);
    }

    // Test kind: collaboration test (headless open window).
    [Fact]
    public async Task OpenWindowImportErrorCancelReturnsWelcome()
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
                await ShowAndWaitAsync(host);
                await ClickAndWaitAsync(host, "choose-archive");
                await ClickAndWaitAsync(host, "confirm-import");
                try
                {
                    // Act
                    await ClickAndWaitAsync(host, "cancel");

                    // Assert
                    Assert.Equal(FleetOpenPage.Welcome, host.Workflow.View.Page);
                }
                finally
                {
                    host.Window.Close();
                }

                return true;
            },
            CancellationToken.None);
    }

    // Test kind: collaboration test (headless open window).
    [Fact]
    public async Task OpenWindowRestoreActionWithNoLastRootIsNoOp()
    {
        await Session.Dispatch(
            async () =>
            {
                // Arrange
                var harness = new OpenWindowHarness("/missing", withBoard: false);
                AvaloniaFleetOpenWindow host = new(harness.Services, BoardHostOptions.Parse([]), harness.Picker, new ManualHostScheduler());
                await ShowAndWaitAsync(host);
                try
                {
                    // Act
                    Click(ByTag<Button>(host.Window, "restore-last"));

                    // Assert
                    Assert.Equal(0, harness.Inspector.InspectCalls);
                    Assert.Equal(FleetOpenPage.Welcome, host.Workflow.View.Page);
                }
                finally
                {
                    host.Window.Close();
                }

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
                using var temp = new TestBoardRoot();
                temp.SeedWithFixture();
                var harness = new OpenWindowHarness(temp.Root, withBoard: true);
                harness.Preferences.LoadResult = new FleetPreferencesLoad(
                    new FleetPreferences(temp.Root, [temp.Root]),
                    null);
                harness.Inspector.ReadOnly = true;
                AvaloniaFleetOpenWindow host = new(harness.Services, BoardHostOptions.Parse([]), harness.Picker, new ManualHostScheduler());
                await ShowAndWaitAsync(host);
                try
                {
                    // Act
                    await ClickAndWaitAsync(host, "open-read-only");

                    // Assert
                    Assert.NotNull(ByTag<TextBox>(host.Window, "filter"));
                    Assert.Equal(temp.Root, Assert.Single(harness.Preferences.Saved).LastOpenedRoot);
                }
                finally
                {
                    host.Window.Close();
                }

                return true;
            },
            CancellationToken.None);
    }

    // Test kind: collaboration test (headless open window preview evidence).
    [Fact]
    public async Task OpenWindowPreviewWritesReadyAndScreenshot()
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
                try
                {
                    // Act
                    RunPostedAndPump(scheduler);

                    // Assert
                    Assert.True(File.Exists(readyFile));
                    Assert.True(File.Exists(screenshot));
                    using JsonDocument ready = JsonDocument.Parse(await File.ReadAllTextAsync(readyFile));
                    Assert.Equal("Welcome", ready.RootElement.GetProperty("page").GetString());
                    Assert.Equal("Welcome to Fleet", ready.RootElement.GetProperty("heading").GetString());
                    Assert.Equal("welcome.png", ready.RootElement.GetProperty("screenshot").GetString());
                    byte[] png = await File.ReadAllBytesAsync(screenshot);
                    Assert.Equal([0x89, 0x50, 0x4E, 0x47], png[..4]);
                }
                finally
                {
                    RunDelayedAndPump(scheduler);
                    host.Window.Close();
                    CleanupDirectory(directory);
                }

                return true;
            },
            CancellationToken.None);
    }

    // Test kind: collaboration test (headless open window).
    [Fact]
    public async Task OpenWindowPreviewReadyPayloadStaysAfterPreferencesClick()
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
                RunPostedAndPump(scheduler);
                string before = await File.ReadAllTextAsync(readyFile);
                try
                {
                    // Act
                    await ClickAndWaitAsync(host, "preferences");

                    // Assert
                    Assert.Equal(before, await File.ReadAllTextAsync(readyFile));
                }
                finally
                {
                    RunDelayedAndPump(scheduler);
                    host.Window.Close();
                    CleanupDirectory(directory);
                }

                return true;
            },
            CancellationToken.None);
    }

    // Test kind: collaboration test (headless open window).
    [Fact]
    public async Task OpenWindowPreviewExitTimerClosesWindow()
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
                RunPostedAndPump(scheduler);
                try
                {
                    // Act
                    RunDelayedAndPump(scheduler);

                    // Assert
                    Assert.False(host.Window.IsVisible);
                }
                finally
                {
                    host.Window.Close();
                    CleanupDirectory(directory);
                }

                return true;
            },
            CancellationToken.None);
    }

    // Test kind: collaboration test (headless open window preview evidence).
    [Fact]
    public void OpenWindowPreviewWithoutScreenshotWritesReadyFile()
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
            try
            {
                // Act
                RunPostedAndPump(scheduler);

                // Assert
                Assert.True(File.Exists(readyFile));
                using JsonDocument ready = JsonDocument.Parse(File.ReadAllText(readyFile));
                Assert.Equal(JsonValueKind.Null, ready.RootElement.GetProperty("screenshot").ValueKind);
            }
            finally
            {
                readyHost.Window.Close();
                CleanupDirectory(directory);
            }
        });
    }

    // Test kind: collaboration test (headless open window).
    [Fact]
    public void OpenWindowPreviewExitOnlyClosesWindow()
    {
        RunUi(() =>
        {
            // Arrange
            var harness = new OpenWindowHarness("/missing", withBoard: false);
            var closeScheduler = new CapturingHostScheduler();
            AvaloniaFleetOpenWindow closeHost = new(
                harness.Services,
                BoardHostOptions.Parse(["--exit-after-ms", "10"]),
                harness.Picker,
                closeScheduler);
            closeHost.Window.Show();
            closeHost.Window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            try
            {
                // Act
                RunDelayedAndPump(closeScheduler);

                // Assert
                Assert.False(closeHost.Window.IsVisible);
            }
            finally
            {
                closeHost.Window.Close();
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
                await ShowAndWaitAsync(host);
                try
                {
                    // Act
                    await ClickAndWaitAsync(host, "choose-archive");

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
                }
                finally
                {
                    host.Window.Close();
                }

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
                    TextBlock heading = ByTag<TextBlock>(host.Window, "loading-heading");
                    Assert.Equal("Checking recent Fleets…", heading.Text);
                    Assert.Equal(AvaloniaDesign.Type20, heading.FontSize);
                    Assert.Equal(HorizontalAlignment.Left, heading.HorizontalAlignment);
                    Assert.NotNull(ByTag<Border>(host.Window, "loading-spinner"));
                    Assert.DoesNotContain(Descendants(host.Window).OfType<ProgressBar>(), bar => Equals(bar.Tag, "loading-progress"));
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
                await ShowAndWaitAsync(host);
                try
                {
                    // Act
                    await CloseWhileInspectionAsync(host, harness, gate);

                    // Assert
                    Assert.False(host.Window.IsVisible);
                }
                finally
                {
                    host.Window.Close();
                }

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
                await ShowAndWaitAsync(host);
                Click(ByTag<Button>(host.Window, "open-folder"));
                if (!harness.Inspector.Started.Wait(TimeSpan.FromSeconds(5)))
                {
                    throw new TimeoutException("inspection did not start");
                }

                Dispatcher.UIThread.RunJobs();
                try
                {
                    // Act
                    await PressEscapeDuringOpeningAsync(host, gate);

                    // Assert
                    Assert.Equal(1, harness.Inspector.InspectCalls);
                    Assert.NotNull(ByTag<TextBox>(host.Window, "filter"));
                }
                finally
                {
                    host.Window.Close();
                }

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
                await ShowAndWaitAsync(host);
                await ClickAndWaitAsync(host, "choose-archive");
                Click(ByTag<Button>(host.Window, "confirm-import"));
                if (!harness.Import.ImportStarted.Wait(TimeSpan.FromSeconds(5)))
                {
                    throw new TimeoutException("import did not start");
                }

                Dispatcher.UIThread.RunJobs();
                try
                {
                    // Act
                    await PressEscapeDuringOpeningAsync(host, gate);

                    // Assert
                    Assert.Equal(1, harness.Import.ImportCalls);
                    Assert.Equal(FleetOpenPage.ImportSuccess, host.Workflow.View.Page);
                    Assert.Equal("open-imported", host.Workflow.View.FocusKey);
                }
                finally
                {
                    host.Window.Close();
                }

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
                await ShowAndWaitAsync(host);
                try
                {
                    // Act
                    await RunPendingGuardScenarioAsync(host, harness, firstPick, secondPick, gate, temp.Root);

                    // Assert
                    Assert.Equal(1, harness.Inspector.InspectCalls);
                    Assert.NotNull(ByTag<TextBox>(host.Window, "filter"));
                }
                finally
                {
                    host.Window.Close();
                }

                return true;
            },
            CancellationToken.None);
    }

    // Test kind: state-based unit/microtest (theme selection).
    [Fact]
    public void TokensForResolvesExplicitDarkAppearance()
    {
        RunUi(() =>
        {
            // Arrange

            // Act
            AvaloniaThemeTokens dark = AvaloniaFleetOpenAdapter.TokensFor("dark");

            // Assert
            Assert.Same(AvaloniaThemePalettes.Dark, dark);
        });
    }

    // Test kind: state-based unit/microtest (render projection).
    [Fact]
    public void TokensForResolvesExplicitLightAppearance()
    {
        RunUi(() =>
        {
            // Arrange

            // Act
            AvaloniaThemeTokens light = AvaloniaFleetOpenAdapter.TokensFor("light");

            // Assert
            Assert.Same(AvaloniaThemePalettes.Light, light);
        });
    }

    // Test kind: state-based unit/microtest (render projection).
    [Fact]
    public void TokensForResolvesSystemAppearanceFromLightTheme()
    {
        RunUi(() =>
        {
            // Arrange
            Application application = Application.Current!;
            ThemeVariant? previous = application.RequestedThemeVariant;
            application.RequestedThemeVariant = ThemeVariant.Light;
            Dispatcher.UIThread.RunJobs();
            try
            {
                // Act
                AvaloniaThemeTokens systemLight = AvaloniaFleetOpenAdapter.TokensFor(null);

                // Assert
                Assert.Same(AvaloniaThemePalettes.Light, systemLight);
            }
            finally
            {
                application.RequestedThemeVariant = previous;
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    // Test kind: state-based unit/microtest (render projection).
    [Fact]
    public void TokensForResolvesExplicitSystemFromLightTheme()
    {
        RunUi(() =>
        {
            // Arrange
            Application application = Application.Current!;
            ThemeVariant? previous = application.RequestedThemeVariant;
            application.RequestedThemeVariant = ThemeVariant.Light;
            Dispatcher.UIThread.RunJobs();
            try
            {
                // Act
                AvaloniaThemeTokens explicitSystemLight = AvaloniaFleetOpenAdapter.TokensFor("system");

                // Assert
                Assert.Same(AvaloniaThemePalettes.Light, explicitSystemLight);
            }
            finally
            {
                application.RequestedThemeVariant = previous;
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    // Test kind: state-based unit/microtest (render projection).
    [Fact]
    public void TokensForResolvesSystemAppearanceFromDarkTheme()
    {
        RunUi(() =>
        {
            // Arrange
            Application application = Application.Current!;
            ThemeVariant? previous = application.RequestedThemeVariant;
            application.RequestedThemeVariant = ThemeVariant.Dark;
            Dispatcher.UIThread.RunJobs();
            try
            {
                // Act
                AvaloniaThemeTokens systemDark = AvaloniaFleetOpenAdapter.TokensFor(null);

                // Assert
                Assert.Same(AvaloniaThemePalettes.Dark, systemDark);
            }
            finally
            {
                application.RequestedThemeVariant = previous;
                Dispatcher.UIThread.RunJobs();
            }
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
                AvaloniaFleetOpenWindow host = new(
                    harness.Services,
                    BoardHostOptions.Parse(["--appearance", "light"]),
                    harness.Picker,
                    new ManualHostScheduler());
                try
                {
                    // Act
                    await ShowAndWaitAsync(host);

                    // Assert
                    Grid root = Assert.IsType<Grid>(host.Window.Content);
                    Assert.Same(AvaloniaThemePalettes.Light.Canvas, root.Background);
                    Assert.Same(AvaloniaThemePalettes.Light.Canvas, host.Window.Background);
                }
                finally
                {
                    host.Window.Close();
                }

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
                await ShowAndWaitAsync(host);
                try
                {
                    // Act
                    await ClickAndWaitAsync(host, "open-folder");

                    // Assert
                    Assert.Equal(ThemeVariant.Dark, host.Window.RequestedThemeVariant);
                    Assert.Same(AvaloniaThemePalettes.Dark.Canvas, host.Window.Background);
                    Assert.NotNull(ByTag<TextBox>(host.Window, "filter"));
                    Assert.Equal(1440, host.Window.Width);
                }
                finally
                {
                    host.Window.Close();
                }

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
                await ShowAndWaitAsync(host);
                try
                {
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
                }
                finally
                {
                    host.Window.Close();
                }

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

                    // Assert
                    using JsonDocument ready = JsonDocument.Parse(await File.ReadAllTextAsync(readyFile));
                    Assert.Equal("ImportConfirm", ready.RootElement.GetProperty("page").GetString());
                    Assert.Equal("cancel", ready.RootElement.GetProperty("focus").GetString());
                    Grid root = Assert.IsType<Grid>(host.Window.Content);
                    Assert.Same(AvaloniaThemePalettes.Light.Canvas, root.Background);
                    Assert.Equal(0, harness.Inspector.InspectCalls);
                    Assert.Equal(0, harness.Import.ImportCalls);
                }
                finally
                {
                    RunDelayedAndPump(scheduler);
                    host.Window.Close();
                    CleanupDirectory(directory);
                }

                return true;
            },
            CancellationToken.None);
    }

    // Test kind: collaboration test (headless open window).
    [Fact]
    public async Task OpenWindowImportConfirmReachesSuccess()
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
                await ShowAndWaitAsync(host);
                await ClickAndWaitAsync(host, "choose-archive");
                try
                {
                    // Act
                    await ClickAndWaitAsync(host, "confirm-import");

                    // Assert
                    Assert.Equal(FleetOpenPage.ImportSuccess, host.Workflow.View.Page);
                }
                finally
                {
                    host.Window.Close();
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
                await ShowAndWaitAsync(host);
                await ClickAndWaitAsync(host, "choose-archive");
                await ClickAndWaitAsync(host, "confirm-import");
                try
                {
                    // Act
                    await ClickAndWaitAsync(host, "done");

                    // Assert
                    Assert.Equal(FleetOpenPage.Welcome, host.Workflow.View.Page);
                }
                finally
                {
                    host.Window.Close();
                }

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
                try
                {
                    // Act
                    await ShowAndWaitAsync(host);

                    // Assert
                    Assert.Equal("sample-task-01", ByTag<TextBox>(host.Window, "filter").Text);
                    Assert.Contains("Sort: Title Asc", ByTag<TextBlock>(host.Window, "sort-summary").Text, StringComparison.Ordinal);
                    Assert.NotNull(ByTag<TextBlock>(host.Window, "error-banner"));
                }
                finally
                {
                    host.Window.Close();
                }

                return true;
            },
            CancellationToken.None);
    }

    // Test kind: state-based unit/microtest (open application composition).
    [Fact]
    public void OpenApplicationInitializeAddsFluentThemeWithoutForcingTheme()
    {
        RunUi(() =>
        {
            // Arrange
            var harness = new OpenWindowHarness("/missing", withBoard: false);
            var factory = new FleetOpenApplicationFactory(harness.Services, BoardHostOptions.Parse([]));
            FleetOpenApplication application = factory.Create();

            // Act
            application.Initialize();

            // Assert
            Assert.Contains(application.Styles, style => style is FluentTheme);
            Assert.Null(application.RequestedThemeVariant);
        });
    }

    // Test kind: state-based unit/microtest (window workflow).
    [Fact]
    public void OpenApplicationComposeMainWindowSetsTitleAndSize()
    {
        RunUi(() =>
        {
            // Arrange
            var harness = new OpenWindowHarness("/missing", withBoard: false);
            var factory = new FleetOpenApplicationFactory(harness.Services, BoardHostOptions.Parse([]));
            FleetOpenApplication application = factory.Create();
            application.Initialize();
            using var lifetime = new ClassicDesktopStyleApplicationLifetime();
            application.ApplicationLifetime = lifetime;

            // Act
            application.OnFrameworkInitializationCompleted();

            // Assert
            Window window = Assert.IsType<Window>(lifetime.MainWindow);
            Assert.Equal("Fleet", window.Title);
            Assert.Equal(700, window.Width);
        });
    }

    // Test kind: state-based unit/microtest (window workflow).
    [Fact]
    public void OpenApplicationComposeExplicitLightTheme()
    {
        RunUi(() =>
        {
            // Arrange
            var harness = new OpenWindowHarness("/missing", withBoard: false);
            FleetOpenApplication application = new FleetOpenApplicationFactory(
                harness.Services,
                BoardHostOptions.Parse(["--appearance", "light"])).Create();

            // Act
            application.Initialize();

            // Assert
            Assert.Equal(ThemeVariant.Light, application.RequestedThemeVariant);
        });
    }

    // Test kind: state-based unit/microtest (window workflow).
    [Fact]
    public void OpenApplicationComposeExplicitDarkTheme()
    {
        RunUi(() =>
        {
            // Arrange
            var harness = new OpenWindowHarness("/missing", withBoard: false);
            FleetOpenApplication application = new FleetOpenApplicationFactory(
                harness.Services,
                BoardHostOptions.Parse(["--appearance", "dark"])).Create();

            // Act
            application.Initialize();

            // Assert
            Assert.Equal(ThemeVariant.Dark, application.RequestedThemeVariant);
        });
    }

    // Test kind: state-based unit/microtest (window workflow).
    [Fact]
    public void OpenApplicationWithoutLifetimeInitializationIsSafe()
    {
        RunUi(() =>
        {
            // Arrange
            var harness = new OpenWindowHarness("/missing", withBoard: false);
            FleetOpenApplication application = new FleetOpenApplicationFactory(
                harness.Services,
                BoardHostOptions.Parse([])).Create();
            application.Initialize();

            // Act
            Exception? exception = Record.Exception(application.OnFrameworkInitializationCompleted);

            // Assert
            Assert.Null(exception);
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

        public int TotalCalls =>
            ShowPreferencesCalls + RestoreLastCalls + ChooseFolderCalls + ChooseArchiveCalls +
            OpenRecentCalls.Count + RemoveRecentCalls.Count + LocateRecentCalls.Count + CancelCalls +
            TryAgainCalls + ChooseAnotherFolderCalls + ChooseAnotherArchiveCalls + OpenReadOnlyCalls +
            ConfirmImportCalls + ChangeDestinationCalls + RetryImportCalls + OpenImportedCalls +
            DoneCalls + BackCalls;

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

    // Test kind: collaboration test (headless open window).
    [Theory]
    [InlineData("ShowPreferences")]
    [InlineData("RestoreLast")]
    [InlineData("ChooseFolder")]
    [InlineData("ChooseArchive")]
    [InlineData("OpenRecent")]
    [InlineData("RemoveRecent")]
    [InlineData("LocateRecent")]
    [InlineData("Cancel")]
    [InlineData("TryAgain")]
    [InlineData("ChooseAnotherFolder")]
    [InlineData("ChooseAnotherArchive")]
    [InlineData("OpenReadOnly")]
    [InlineData("ConfirmImport")]
    [InlineData("ChangeDestination")]
    [InlineData("RetryImport")]
    [InlineData("OpenImported")]
    [InlineData("Done")]
    [InlineData("Back")]
    public void PreviewActionsIgnoreEveryCallback(string action)
    {
        // Arrange
        FleetOpenActions actions = AvaloniaFleetOpenWindow.PreviewActions;

        // Act
        Exception? exception = Record.Exception(() => InvokePreviewAction(actions, action));

        // Assert
        Assert.Null(exception);
    }

    private static void InvokePreviewAction(FleetOpenActions actions, string action)
    {
        object? callback = typeof(FleetOpenActions).GetProperty(action)!.GetValue(actions);
        switch (callback)
        {
            case Action<string> withRoot:
                withRoot("/tmp/root");
                break;
            case Action parameterless:
                parameterless();
                break;
            default:
                throw new InvalidOperationException(action);
        }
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

        public int FolderCalls { get; private set; }

        public int ArchiveCalls { get; private set; }

        public void QueueFolder(FleetPickResult result) => _folder.Enqueue(result);

        public void QueueFolderGate(TaskCompletionSource<FleetPickResult> gate) => _folderGates.Enqueue(gate);

        public void QueueArchive(FleetPickResult result) => _archive.Enqueue(result);

        public Task<FleetPickResult> PickFolderAsync(string? startingDirectory)
        {
            FolderCalls++;
            if (_folderGates.Count > 0)
            {
                return _folderGates.Dequeue().Task;
            }

            FleetPickResult result = _folder.Count == 0 ? FleetPickResult.Cancelled : _folder.Dequeue();
            return Task.FromResult(result);
        }

        public Task<FleetPickResult> PickArchiveAsync(string? startingDirectory)
        {
            ArchiveCalls++;
            return Task.FromResult(_archive.Count == 0 ? FleetPickResult.Cancelled : _archive.Dequeue());
        }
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
    public async Task OpenWindowRecentOpenOpensTheBoard()
    {
        await Session.Dispatch(
            async () =>
            {
                // Arrange
                using var temp = new TestBoardRoot();
                temp.SeedWithFixture();
                var harness = new OpenWindowHarness(temp.Root, withBoard: true);
                harness.Preferences.LoadResult = new FleetPreferencesLoad(
                    new FleetPreferences(null, [temp.Root]),
                    null);
                AvaloniaFleetOpenWindow host = new(harness.Services, BoardHostOptions.Parse([]), harness.Picker, new ManualHostScheduler());
                await ShowAndWaitAsync(host);
                try
                {
                    // Act
                    await ClickAndWaitAsync(host, "recent-open:" + temp.Root);

                    // Assert
                    Assert.NotNull(ByTag<TextBox>(host.Window, "filter"));
                }
                finally
                {
                    host.Window.Close();
                }

                return true;
            },
            CancellationToken.None);
    }

    // Test kind: collaboration test (headless open window).
    [Fact]
    public async Task OpenWindowRecentReadFailureTryAgainStaysOnFailure()
    {
        await Session.Dispatch(
            async () =>
            {
                // Arrange
                var harness = new OpenWindowHarness("/missing/recent", withBoard: false);
                harness.Preferences.LoadResult = new FleetPreferencesLoad(
                    new FleetPreferences("/missing/recent", ["/missing/recent"]),
                    null);
                harness.Inspector.MissingRoot = "/missing/recent";
                harness.Inspector.StatusOverride = FleetInspectionStatus.Unreadable;
                AvaloniaFleetOpenWindow host = new(harness.Services, BoardHostOptions.Parse([]), harness.Picker, new ManualHostScheduler());
                await ShowAndWaitAsync(host);
                try
                {
                    // Act
                    await ClickAndWaitAsync(host, "try-again");

                    // Assert
                    Assert.Equal(FleetOpenPage.BoardReadFailure, host.Workflow.View.Page);
                }
                finally
                {
                    host.Window.Close();
                }

                return true;
            },
            CancellationToken.None);
    }

    // Test kind: collaboration test (headless open window).
    [Fact]
    public async Task OpenWindowRecentReadFailureCancelReturnsWelcome()
    {
        await Session.Dispatch(
            async () =>
            {
                // Arrange
                var harness = new OpenWindowHarness("/missing/recent", withBoard: false);
                harness.Preferences.LoadResult = new FleetPreferencesLoad(
                    new FleetPreferences("/missing/recent", ["/missing/recent"]),
                    null);
                harness.Inspector.MissingRoot = "/missing/recent";
                harness.Inspector.StatusOverride = FleetInspectionStatus.Unreadable;
                AvaloniaFleetOpenWindow host = new(harness.Services, BoardHostOptions.Parse([]), harness.Picker, new ManualHostScheduler());
                await ShowAndWaitAsync(host);
                try
                {
                    // Act
                    await ClickAndWaitAsync(host, "cancel");

                    // Assert
                    Assert.Equal(FleetOpenPage.Welcome, host.Workflow.View.Page);
                }
                finally
                {
                    host.Window.Close();
                }

                return true;
            },
            CancellationToken.None);
    }

    // Test kind: collaboration test (headless open window).
    [Fact]
    public async Task OpenWindowRecentLocateShowsValidation()
    {
        await Session.Dispatch(
            async () =>
            {
                // Arrange
                var harness = new OpenWindowHarness("/missing/recent", withBoard: false);
                harness.Preferences.LoadResult = new FleetPreferencesLoad(
                    new FleetPreferences(null, ["/missing/recent"]),
                    null);
                harness.Inspector.MissingRoot = "/missing/recent";
                harness.Picker.QueueFolder(FleetPickResult.Selected("/missing/located"));
                AvaloniaFleetOpenWindow host = new(harness.Services, BoardHostOptions.Parse([]), harness.Picker, new ManualHostScheduler());
                await ShowAndWaitAsync(host);
                try
                {
                    // Act
                    await ClickAndWaitAsync(host, "recent-locate:/missing/recent");

                    // Assert
                    Assert.Equal(FleetOpenPage.FolderValidation, host.Workflow.View.Page);
                }
                finally
                {
                    host.Window.Close();
                }

                return true;
            },
            CancellationToken.None);
    }

    // Test kind: collaboration test (headless open window).
    [Fact]
    public async Task OpenWindowRecentRemoveRemovesEntry()
    {
        await Session.Dispatch(
            async () =>
            {
                // Arrange
                var harness = new OpenWindowHarness("/missing/recent", withBoard: false);
                harness.Preferences.LoadResult = new FleetPreferencesLoad(
                    new FleetPreferences(null, ["/missing/recent"]),
                    null);
                harness.Inspector.MissingRoot = "/missing/recent";
                AvaloniaFleetOpenWindow host = new(harness.Services, BoardHostOptions.Parse([]), harness.Picker, new ManualHostScheduler());
                await ShowAndWaitAsync(host);
                try
                {
                    // Act
                    await ClickAndWaitAsync(host, "recent-remove:/missing/recent");

                    // Assert
                    Assert.Empty(host.Workflow.View.Recents);
                }
                finally
                {
                    host.Window.Close();
                }

                return true;
            },
            CancellationToken.None);
    }

    // Test kind: collaboration test (headless open window).
    [Fact]
    public async Task OpenWindowRestoreLastFailureShowsValidation()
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
                harness.Inspector.StatusOverride = FleetInspectionStatus.Missing;
                AvaloniaFleetOpenWindow host = new(harness.Services, BoardHostOptions.Parse([]), harness.Picker, new ManualHostScheduler());
                try
                {
                    // Act
                    await ShowAndWaitAsync(host);

                    // Assert
                    Assert.Equal(FleetOpenPage.FolderValidation, host.Workflow.View.Page);
                }
                finally
                {
                    host.Window.Close();
                }

                return true;
            },
            CancellationToken.None);
    }

    // Test kind: collaboration test (headless open window).
    [Fact]
    public async Task OpenWindowRestoreLastValidationCancelReturnsWelcome()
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
                harness.Inspector.StatusOverride = FleetInspectionStatus.Missing;
                AvaloniaFleetOpenWindow host = new(harness.Services, BoardHostOptions.Parse([]), harness.Picker, new ManualHostScheduler());
                await ShowAndWaitAsync(host);
                try
                {
                    // Act
                    await ClickAndWaitAsync(host, "cancel");

                    // Assert
                    Assert.Equal(FleetOpenPage.Welcome, host.Workflow.View.Page);
                }
                finally
                {
                    host.Window.Close();
                }

                return true;
            },
            CancellationToken.None);
    }

    // Test kind: collaboration test (headless open window).
    [Fact]
    public async Task OpenWindowRestoreLastOpensBoard()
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
                AvaloniaFleetOpenWindow host = new(harness.Services, BoardHostOptions.Parse([]), harness.Picker, new ManualHostScheduler());
                try
                {
                    // Act
                    await ShowAndWaitAsync(host);

                    // Assert
                    Assert.NotNull(ByTag<TextBox>(host.Window, "filter"));
                }
                finally
                {
                    host.Window.Close();
                }

                return true;
            },
            CancellationToken.None);
    }

    // Test kind: collaboration test (headless open window).
    [Fact]
    public async Task OpenWindowImportErrorChangeDestinationReturnsToConfirm()
    {
        await Session.Dispatch(
            async () =>
            {
                // Arrange
                var harness = new OpenWindowHarness("/missing", withBoard: false);
                harness.Picker.QueueArchive(FleetPickResult.Selected("/tmp/bad.zip"));
                harness.Picker.QueueFolder(FleetPickResult.Selected("/tmp/other-destination"));
                harness.Import.PreviewResult = new FleetImportPreview(
                    "/tmp/bad.zip", "bad.zip", 1, "oc-fleet-backup", false, [], [".fleet/board.sqlite3"], [], 1);
                harness.Import.CheckResult = new FleetDestinationCheck(FleetDestinationStatus.New, "New folder", []);
                AvaloniaFleetOpenWindow host = new(harness.Services, BoardHostOptions.Parse([]), harness.Picker, new ManualHostScheduler());
                await ShowAndWaitAsync(host);
                await ClickAndWaitAsync(host, "choose-archive");
                try
                {
                    // Act
                    await ClickAndWaitAsync(host, "change-destination");

                    // Assert
                    Assert.Equal(FleetOpenPage.ImportConfirm, host.Workflow.View.Page);
                    Assert.Equal(1, harness.Picker.FolderCalls);
                }
                finally
                {
                    host.Window.Close();
                }

                return true;
            },
            CancellationToken.None);
    }

    // Test kind: collaboration test (headless open window).
    [Fact]
    public async Task OpenWindowImportErrorTryAgainRetriesImport()
    {
        await Session.Dispatch(
            async () =>
            {
                // Arrange
                var harness = new OpenWindowHarness("/missing", withBoard: false);
                harness.Picker.QueueArchive(FleetPickResult.Selected("/tmp/bad.zip"));
                harness.Import.PreviewResult = new FleetImportPreview(
                    "/tmp/bad.zip", "bad.zip", 1, "oc-fleet-backup", false, [], [".fleet/board.sqlite3"], [], 1);
                harness.Import.CheckResult = new FleetDestinationCheck(FleetDestinationStatus.New, "New folder", []);
                harness.Import.ImportFailure = new FleetException("disk full", "backup_import_failed");
                AvaloniaFleetOpenWindow host = new(harness.Services, BoardHostOptions.Parse([]), harness.Picker, new ManualHostScheduler());
                await ShowAndWaitAsync(host);
                await ClickAndWaitAsync(host, "choose-archive");
                await ClickAndWaitAsync(host, "confirm-import");
                try
                {
                    // Act
                    await ClickAndWaitAsync(host, "try-again");

                    // Assert
                    Assert.Equal(FleetOpenPage.ImportError, host.Workflow.View.Page);
                    Assert.Equal(2, harness.Import.ImportCalls);
                }
                finally
                {
                    host.Window.Close();
                }

                return true;
            },
            CancellationToken.None);
    }

    // Test kind: collaboration test (headless open window).
    [Fact]
    public async Task OpenWindowImportErrorCancelledArchivePickerStaysOnError()
    {
        await Session.Dispatch(
            async () =>
            {
                // Arrange
                var harness = new OpenWindowHarness("/missing", withBoard: false);
                harness.Picker.QueueArchive(FleetPickResult.Selected("/tmp/bad.zip"));
                harness.Picker.QueueArchive(FleetPickResult.Cancelled);
                harness.Import.PreviewResult = new FleetImportPreview(
                    "/tmp/bad.zip", "bad.zip", 1, "oc-fleet-backup", false, [], [".fleet/board.sqlite3"], [], 1);
                harness.Import.CheckResult = new FleetDestinationCheck(FleetDestinationStatus.New, "New folder", []);
                harness.Import.ImportFailure = new FleetException("disk full", "backup_import_failed");
                AvaloniaFleetOpenWindow host = new(harness.Services, BoardHostOptions.Parse([]), harness.Picker, new ManualHostScheduler());
                await ShowAndWaitAsync(host);
                await ClickAndWaitAsync(host, "choose-archive");
                await ClickAndWaitAsync(host, "confirm-import");
                try
                {
                    // Act
                    await ClickAndWaitAsync(host, "choose-archive");

                    // Assert
                    Assert.Equal(FleetOpenPage.ImportError, host.Workflow.View.Page);
                }
                finally
                {
                    host.Window.Close();
                }

                return true;
            },
            CancellationToken.None);
    }
}
