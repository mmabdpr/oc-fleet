using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using BoardPrototype.Core;
using BoardPrototype.Desktop;

namespace BoardPrototype.Tests;

public sealed class HeadlessTestApplication : Application
{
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
public sealed class AvaloniaBoardViewAdapterRenderTests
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
            var view = RichView();

            // Act
            var content = AvaloniaBoardViewAdapter.BuildContent(view, recorder.Actions);

            // Assert
            var root = Assert.IsType<Border>(content);
            Assert.Equal(Color.Parse("#11131A"), ((ISolidColorBrush)root.Background!).Color);
            Assert.Contains(Descendants(content).OfType<TextBlock>(), text => text.Text == "Fleet board — demo");
            Assert.Contains(Descendants(content).OfType<TextBlock>(), text => text.Text == "Doing 1/2 · Ready 0");
            Assert.Contains(Descendants(content).OfType<TextBlock>(), text => text.Text == "Read-only board snapshot · 2 cards in 7 columns");
            Assert.Equal("alpha", ByTag<TextBox>(content, "filter").Text);
            Assert.NotNull(ByTag<Button>(content, "clear-filter"));
            Assert.Equal("Sync: on", ByTag<Button>(content, "sync").Content);
            Assert.Equal("Sort: Last changed ↓", ByTag<TextBlock>(content, "sort-summary").Text);
            Assert.NotNull(ByTag<Button>(content, "refresh"));
            Assert.Equal("Refresh failed: offline", ByTag<TextBlock>(content, "error-banner").Text);

            var combo = ByTag<ComboBox>(content, "sort-choice:doing");
            Assert.Equal(1, combo.SelectedIndex);
            Assert.Equal(2, combo.ItemCount);
            var direction = ByTag<Button>(content, "sort-direction:doing");
            Assert.Equal("P ↑", direction.Content);
            Assert.NotNull(ByTag<Button>(content, "card:sample-task-01"));
            Assert.NotNull(ByTag<Button>(content, "card:sample-task-02"));
            Assert.Contains(Descendants(content).OfType<TextBlock>(), text => text.Text == "sample-task-01");
            Assert.Contains(Descendants(content).OfType<TextBlock>(), text => text.Text == "Ship the board app");
            Assert.Contains(Descendants(content).OfType<TextBlock>(), text => text.Text == "S · standard · P10 · reviews 1/2");
            Assert.Contains(Descendants(content).OfType<TextBlock>(), text => text.Text == "blocked: waiting on review");
            Assert.Contains(Descendants(content).OfType<TextBlock>(), text => text.Text == "lease expired");
            Assert.Contains(Descendants(content).OfType<TextBlock>(), text => text.Text == "empty");

            var blockedText = Descendants(content).OfType<TextBlock>()
                .Single(text => text.Text == "blocked: waiting on review");
            Assert.Equal(Color.Parse("#F7768E"), ((ISolidColorBrush)blockedText.Foreground!).Color);
            var detailClose = ByTag<Button>(content, "detail-close");
            Assert.NotNull(detailClose);
            Assert.Contains(Descendants(content).OfType<TextBlock>(), text => text.Text == "sample-task-01 · doing");
            Assert.Contains(Descendants(content).OfType<TextBlock>(), text => text.Text == "Ship the board app");
            Assert.Contains(Descendants(content).OfType<TextBlock>(), text => text.Text == "Priority");
            Assert.Contains(Descendants(content).OfType<TextBlock>(), text => text.Text == "P10");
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
            var view = MinimalView() with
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
                        "Sort",
                        "↕",
                        [new BoardSortOptionView("default", "Default order", false)],
                        []),
                ],
            };

            // Act
            var content = AvaloniaBoardViewAdapter.BuildContent(view, new ActionRecorder().Actions);

            // Assert
            Assert.DoesNotContain(Descendants(content).OfType<Control>(), control => Equals(control.Tag, "clear-filter"));
            Assert.DoesNotContain(Descendants(content).OfType<Control>(), control => Equals(control.Tag, "error-banner"));
            Assert.DoesNotContain(Descendants(content).OfType<Control>(), control => Equals(control.Tag, "detail-close"));
            var combo = ByTag<ComboBox>(content, "sort-choice:unknown");
            Assert.Equal(-1, combo.SelectedIndex);
            Assert.Contains(Descendants(content).OfType<TextBlock>(), text => text.Text == "empty");
        });
    }

    // Test kind: state-based unit/microtest.
    [Theory]
    [InlineData("doing")]
    [InlineData("ready")]
    [InlineData("review")]
    [InlineData("blocked")]
    [InlineData("backlog")]
    [InlineData("done")]
    [InlineData("other")]
    public void BuildContentUsesTheColumnAccentPalette(string accentKey)
    {
        RunUi(() =>
        {
            // Arrange
            var view = MinimalView() with
            {
                Columns =
                [
                    new BoardColumnView(
                        accentKey,
                        accentKey.ToUpperInvariant(),
                        0,
                        "Sort",
                        "↕",
                        [new BoardSortOptionView("default", "Default order", true)],
                        []),
                ],
            };

            // Act
            var content = AvaloniaBoardViewAdapter.BuildContent(view, new ActionRecorder().Actions);

            // Assert
            var count = Descendants(content).OfType<TextBlock>()
                .Single(text => text.Text == "0");
            Assert.NotNull(count.Foreground);
        });
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void BuildContentRejectsNullView()
    {
        RunUi(() =>
        {
            // Arrange
            var actions = new ActionRecorder().Actions;

            // Act
            var exception = Record.Exception(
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
            var view = MinimalView();

            // Act
            var exception = Record.Exception(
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
            var content = AvaloniaBoardViewAdapter.BuildContent(MinimalView(), recorder.Actions);
            var filter = ByTag<TextBox>(content, "filter");

            // Act
            filter.Text = "beta";

            // Assert
            Assert.Equal(["beta"], recorder.SetFilters);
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
            var view = MinimalView() with { FilterQuery = "alpha", HasFilter = true };
            var content = AvaloniaBoardViewAdapter.BuildContent(view, recorder.Actions);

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
            var content = AvaloniaBoardViewAdapter.BuildContent(MinimalView(), recorder.Actions);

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
            var content = AvaloniaBoardViewAdapter.BuildContent(MinimalView(), recorder.Actions);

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
            var content = AvaloniaBoardViewAdapter.BuildContent(MinimalView(), recorder.Actions);
            var combo = ByTag<ComboBox>(content, "sort-choice:doing");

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
            var content = AvaloniaBoardViewAdapter.BuildContent(MinimalView(), recorder.Actions);
            var combo = ByTag<ComboBox>(content, "sort-choice:doing");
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
            var content = AvaloniaBoardViewAdapter.BuildContent(MinimalView(), recorder.Actions);

            // Act
            Click(ByTag<Button>(content, "sort-direction:doing"));

            // Assert
            Assert.Equal(["doing"], recorder.FlipSortCalls);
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
            var content = AvaloniaBoardViewAdapter.BuildContent(RichView(), recorder.Actions);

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
            var content = AvaloniaBoardViewAdapter.BuildContent(RichView(), recorder.Actions);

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
            var view = RichView();
            var content = AvaloniaBoardViewAdapter.BuildContent(view, new ActionRecorder().Actions);
            var window = new Window
            {
                Width = 1440,
                Height = 900,
                Content = content,
            };
            window.Show();

            // Act
            var frame = window.CaptureRenderedFrame();

            // Assert
            Assert.NotNull(frame);
            Assert.True(frame!.PixelSize.Width >= 1200);
            Assert.True(frame.PixelSize.Height >= 800);
            window.Close();
        });
    }

    private static void RunUi(Action action) => Session.Dispatch(action, CancellationToken.None);

    private static BoardView RichView() => new(
        "Fleet board — demo",
        "demo",
        "Doing 1/2 · Ready 0",
        "Read-only board snapshot · 2 cards in 7 columns",
        "Sort: Last changed ↓",
        "Sync: on",
        true,
        "alpha",
        true,
        "offline",
        [
            new BoardColumnView(
                "doing",
                "DOING",
                2,
                "P",
                "↑",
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
            new BoardColumnView("ready", "READY", 0, "Sort", "↕", [new BoardSortOptionView("default", "Default order", true)], []),
            new BoardColumnView("review", "REVIEW", 0, "Sort", "↕", [new BoardSortOptionView("default", "Default order", true)], []),
            new BoardColumnView("blocked", "BLOCKED", 0, "Sort", "↕", [new BoardSortOptionView("default", "Default order", true)], []),
            new BoardColumnView("backlog", "BACKLOG", 0, "Sort", "↕", [new BoardSortOptionView("default", "Default order", true)], []),
            new BoardColumnView("done", "DONE", 0, "Sort", "↕", [new BoardSortOptionView("default", "Default order", true)], []),
            new BoardColumnView("other", "OTHER", 0, "Sort", "↕", [new BoardSortOptionView("default", "Default order", true)], []),
        ],
        new BoardTaskDetailView(
            "sample-task-01",
            "doing",
            "Ship the board app",
            [new BoardDetailFieldView("Priority", "P10")],
            [
                new BoardDetailSectionView("blocked", "BLOCKED", ["waiting on review"]),
                new BoardDetailSectionView("acceptance", "Acceptance", ["Acceptance criteria"]),
            ]));

    private static BoardView MinimalView() => new(
        "Fleet board — demo",
        "demo",
        "summary",
        "Read-only board snapshot · 0 cards in 1 columns",
        "Sort: Last changed ↓",
        "Sync: on",
        true,
        string.Empty,
        false,
        null,
        [
            new BoardColumnView(
                "doing",
                "DOING",
                0,
                "Changed",
                "↓",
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
        foreach (var child in children)
        {
            foreach (var descendant in Descendants(child))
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
