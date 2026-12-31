using System.Collections.Frozen;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using BoardPrototype.Core;
using BoardPrototype.Desktop;

namespace BoardPrototype.Tests;

/// <summary>
/// Collaboration tests for the macOS status item adapter. The adapter owns a
/// narrow Objective-C API surface of delegates; the fake behind that API
/// records selectors, object lifetimes, layer styling, drawing, button wiring,
/// focus, and keyboard order so the adapter is verified without touching the
/// host status bar.
/// </summary>
public sealed class MacStatusItemAdapterTests
{
    // Test kind: collaboration test.
    [Fact]
    public void TryInstallCreatesASizedStatusItemWiredToTheNativeButton()
    {
        // Arrange
        var fake = new FakeObjc();
        using var adapter = Adapter(fake, true);

        // Act
        bool installed = adapter.TryInstall(_ => { });

        // Assert
        Assert.True(installed);
        Assert.True(adapter.IsInstalled);
        Assert.Equal(44d, Assert.Single(fake.StatusItemLengths));
        Assert.NotEqual(IntPtr.Zero, fake.StatusItem);
        Assert.NotEqual(IntPtr.Zero, fake.StatusButton);
        Assert.Equal(fake.TargetInstance, fake.ObjectValue(fake.StatusButton, "setTarget:"));
        Assert.Equal("togglePopover:", fake.SelectorName(fake.ObjectValue(fake.StatusButton, "setAction:")));
        Assert.Equal(1, fake.LongValue(fake.StatusButton, "setImagePosition:"));
        Assert.NotEqual(IntPtr.Zero, fake.TargetClass);
        Assert.Contains(fake.TargetClass, fake.RegisteredClasses);
        Assert.Contains(fake.Calls, call => call.Contains("addMethod:togglePopover:", StringComparison.Ordinal));
        Assert.Contains(fake.Calls, call => call.Contains("addMethod:openBoardAction:", StringComparison.Ordinal));
        Assert.Contains(fake.Calls, call => call.Contains("addMethod:refreshAction:", StringComparison.Ordinal));
        Assert.Contains(fake.Calls, call => call.Contains("addMethod:popoverDidClose:", StringComparison.Ordinal));
        Assert.Contains(fake.Calls, call => call.Contains("addMethod:drawRect:", StringComparison.Ordinal));
        Assert.DoesNotContain(fake.Calls, call => call.Contains("addMethod:focusOpenBoard:", StringComparison.Ordinal));
        Assert.DoesNotContain(fake.Calls, call => call.Contains("quitAction:", StringComparison.Ordinal));
    }

    // Test kind: collaboration test.
    [Fact]
    public void SecondInstallReturnsTrueWithoutCreatingAnotherStatusItem()
    {
        // Arrange
        var fake = new FakeObjc();
        using var adapter = Adapter(fake, true);
        _ = adapter.TryInstall(_ => { });

        // Act
        bool installed = adapter.TryInstall(_ => { });

        // Assert
        Assert.True(installed);
        Assert.Single(fake.StatusItemLengths);
    }

    // Test kind: collaboration test.
    [Theory]
    [InlineData(BoardStatusItemState.Running, BoardStatusGlyph.FilledCircle, 4, 1, 0)]
    [InlineData(BoardStatusItemState.Paused, BoardStatusGlyph.TwoBars, 6, 0, 0)]
    [InlineData(BoardStatusItemState.Error, BoardStatusGlyph.Exclamation, 5, 2, 1)]
    [InlineData(BoardStatusItemState.Loading, BoardStatusGlyph.Spinner, 4, 2, 1)]
    [InlineData(BoardStatusItemState.Empty, BoardStatusGlyph.HollowRing, 4, 1, 1)]
    [InlineData(BoardStatusItemState.NoFleetOpen, BoardStatusGlyph.Dot, 5, 0, 0)]
    public void ShowSetsTemplateComposedFleetMarkAndStateIndicator(
        BoardStatusItemState state,
        BoardStatusGlyph glyph,
        int roundedPaths,
        int ovalPaths,
        int strokedPaths)
    {
        // Arrange
        var fake = new FakeObjc();
        using var adapter = Adapter(fake, true);
        _ = adapter.TryInstall(_ => { });
        BoardStatusItemView view = View(state: state, glyph: glyph, accessibleLabel: $"Accessible {state}");

        // Act
        adapter.Show(view);

        // Assert
        Assert.Equal(fake.StatusItem, adapter.StatusItemHandle);
        Assert.Equal(fake.StatusButton, adapter.StatusButtonHandle);
        IntPtr image = fake.ObjectValue(fake.StatusButton, "setImage:");
        Assert.Equal(new MacSize(32, 18), fake.ImageSizes[image]);
        Assert.True(fake.BoolValues[(image, "setTemplate:")]);
        Assert.Contains(image, fake.FocusLockedImages);
        Assert.Contains(image, fake.FocusUnlockedImages);
        Assert.Contains(image, fake.Released);
        Assert.Equal(roundedPaths, fake.RoundedPaths.Count);
        Assert.Equal(ovalPaths, fake.OvalPaths.Count);
        Assert.Equal(strokedPaths, fake.StrokedPaths.Count);
        Assert.DoesNotContain(fake.Calls, call => call.Contains("imageWithSystemSymbolName", StringComparison.Ordinal));
        Assert.Equal(view.AccessibleLabel, fake.AccessibilityLabels[fake.StatusButton]);
        Assert.Equal(view.AccessibleLabel, fake.Tooltips[fake.StatusButton]);
        AssertImageInkInsideBounds(fake, 32, 18);
    }

    // Test kind: collaboration test.
    [Fact]
    public void ShowRejectsAnUnsupportedGlyph()
    {
        // Arrange
        var fake = new FakeObjc();
        using var adapter = Adapter(fake, true);
        _ = adapter.TryInstall(_ => { });
        BoardStatusItemView invalid = View(glyph: (BoardStatusGlyph)99);

        // Act
        Exception exception = Record.Exception(() => adapter.Show(invalid));

        // Assert
        Assert.IsType<ArgumentOutOfRangeException>(exception);
    }

    // Test kind: collaboration test.
    [Fact]
    public void ToggleRejectsAnUnsupportedState()
    {
        // Arrange
        var fake = new FakeObjc();
        using var adapter = Adapter(fake, true);
        _ = adapter.TryInstall(_ => { });
        adapter.Show(View(state: (BoardStatusItemState)99));

        // Act
        Exception exception = Record.Exception(
            () => fake.InvokeCallback(fake.TargetInstance, "togglePopover:"));

        // Assert
        Assert.IsType<ArgumentOutOfRangeException>(exception?.InnerException);
    }

    // Test kind: collaboration test.
    [Fact]
    public void ShowRejectsNullView()
    {
        // Arrange
        var fake = new FakeObjc();
        using var adapter = Adapter(fake, true);
        _ = adapter.TryInstall(_ => { });

        // Act
        Exception exception = Record.Exception(() => adapter.Show(null!));

        // Assert
        Assert.IsType<ArgumentNullException>(exception);
    }

    // Test kind: collaboration test.
    [Fact]
    public void ShowBeforeInstallIsANoOpOnTheObjcSurface()
    {
        // Arrange
        var fake = new FakeObjc();
        using var adapter = Adapter(fake, true);

        // Act
        adapter.Show(View());

        // Assert
        Assert.Empty(fake.ObjectValues);
        Assert.Empty(fake.Calls);
    }

    // Test kind: collaboration test.
    [Fact]
    public void TogglingStatusItemShowsTransientPopoverWithContentFocusAndKeyboardOrder()
    {
        // Arrange
        var fake = new FakeObjc();
        using var adapter = Adapter(fake, true);
        _ = adapter.TryInstall(_ => { });
        adapter.Show(View());

        // Act
        fake.InvokeCallback(fake.TargetInstance, "togglePopover:");

        // Assert
        IntPtr popover = Assert.Single(fake.Popovers);
        Assert.Equal(popover, adapter.PopoverHandle);
        IntPtr controller = fake.ObjectValue(popover, "setContentViewController:");
        IntPtr content = fake.ObjectValue(controller, "setView:");
        Assert.Equal(content, adapter.ContentViewHandle);
        Assert.Equal(fake.ButtonByAction("openBoardAction:"), adapter.OpenButtonHandle);
        Assert.Equal(fake.ButtonByAction("refreshAction:"), adapter.RefreshButtonHandle);
        Assert.Equal(1, fake.LongValue(popover, "setBehavior:"));
        Assert.True(fake.BoolValues[(popover, "setAnimates:")]);
        Assert.Equal(fake.TargetInstance, fake.ObjectValue(popover, "setDelegate:"));
        (IntPtr Popover, MacRect Rect, IntPtr View, nint Edge) show = Assert.Single(fake.ShowCalls);
        Assert.Equal(popover, show.Popover);
        Assert.Equal(44, show.Rect.Width);
        Assert.Equal(22, show.Rect.Height);
        Assert.Equal(fake.StatusButton, show.View);
        Assert.Equal(1, show.Edge);
        Assert.NotNull(fake.ContentSize);
        Assert.Equal(360, fake.ContentSize.Value.Width);
        Assert.True(fake.ContentSize.Value.Height > 0);

        IntPtr contentView = adapter.ContentViewHandle;
        Assert.NotEqual(IntPtr.Zero, contentView);
        Assert.Equal("Fleet status for Alder Workspace", fake.AccessibilityLabels[contentView]);

        IntPtr open = fake.ButtonByAction("openBoardAction:");
        IntPtr refresh = fake.ButtonByAction("refreshAction:");
        Assert.NotEqual(IntPtr.Zero, open);
        Assert.NotEqual(IntPtr.Zero, refresh);
        Assert.Equal(2, fake.Buttons.Count);
        Assert.Equal(IntPtr.Zero, fake.ButtonByTitle("Quit"));
        Assert.Equal("Open Board", fake.ButtonTitle(open));
        Assert.Equal("Refresh", fake.ButtonTitle(refresh));
        Assert.Equal(fake.TargetInstance, fake.ButtonTargets[open]);
        Assert.Equal("openBoardAction:", fake.ButtonActions[open]);
        Assert.Equal(fake.TargetInstance, fake.ButtonTargets[refresh]);
        Assert.Equal("refreshAction:", fake.ButtonActions[refresh]);

        Assert.Equal(open, fake.NextKeyViews[contentView]);
        Assert.Equal(refresh, fake.NextKeyViews[open]);
        Assert.Equal(open, fake.NextKeyViews[refresh]);
        Assert.Equal(open, fake.FirstResponders[^1]);

        Assert.Contains("Alder Workspace", fake.LabelTexts, StringComparer.Ordinal);
        Assert.Contains("~/Fleets/alder", fake.LabelTexts, StringComparer.Ordinal);
        Assert.Contains("Updated just now", fake.LabelTexts, StringComparer.Ordinal);
        Assert.Contains("Fleet loop not paused · 10 tasks", fake.LabelTexts, StringComparer.Ordinal);
        Assert.Contains("Ready", fake.LabelTexts, StringComparer.Ordinal);
        Assert.Contains("In progress", fake.LabelTexts, StringComparer.Ordinal);
        Assert.Contains("Review", fake.LabelTexts, StringComparer.Ordinal);
        Assert.Contains("Blocked", fake.LabelTexts, StringComparer.Ordinal);
        Assert.Contains("3", fake.LabelTexts, StringComparer.Ordinal);
        Assert.Contains("2", fake.LabelTexts, StringComparer.Ordinal);
        Assert.Contains("1", fake.LabelTexts, StringComparer.Ordinal);
        Assert.True(fake.Frames[open].Height >= 40);
        Assert.True(fake.Frames[refresh].Height >= 40);
        Assert.Equal(328, fake.Frames[open].Width);
    }

    // Test kind: collaboration test.
    [Fact]
    public void OpenBoardButtonRaisesOpenBoardAndClosesThePopover()
    {
        // Arrange
        List<BoardStatusAction> actions = [];
        (FakeObjc fake, MacStatusItemAdapter _) = OpenPopover(actions, View());
        IntPtr popover = fake.Popovers[0];

        // Act
        fake.InvokeCallback(fake.TargetInstance, "openBoardAction:");

        // Assert
        Assert.Equal([BoardStatusAction.OpenBoard], actions);
        Assert.Equal([popover], fake.ClosedPopovers);
    }

    // Test kind: collaboration test.
    [Fact]
    public void RefreshButtonRaisesRefreshWithoutClosingThePopover()
    {
        // Arrange
        List<BoardStatusAction> actions = [];
        (FakeObjc fake, MacStatusItemAdapter _) = OpenPopover(actions, View());

        // Act
        fake.InvokeCallback(fake.TargetInstance, "refreshAction:");

        // Assert
        Assert.Equal([BoardStatusAction.Refresh], actions);
        Assert.Empty(fake.ClosedPopovers);
    }

    // Test kind: collaboration test.
    [Fact]
    public void PopoverDidCloseRestoresFocusToTheStatusItemButton()
    {
        // Arrange
        var fake = new FakeObjc();
        using var adapter = Adapter(fake, true);
        _ = adapter.TryInstall(_ => { });
        adapter.Show(View());
        fake.InvokeCallback(fake.TargetInstance, "togglePopover:");

        // Act
        fake.InvokeCallback(fake.TargetInstance, "popoverDidClose:");

        // Assert
        Assert.Equal(fake.StatusButton, fake.FirstResponders[^1]);
    }

    // Test kind: collaboration test.
    [Fact]
    public void PopoverCanReopenAfterClosing()
    {
        // Arrange
        var fake = new FakeObjc();
        using var adapter = Adapter(fake, true);
        _ = adapter.TryInstall(_ => { });
        adapter.Show(View());
        fake.InvokeCallback(fake.TargetInstance, "togglePopover:");
        fake.InvokeCallback(fake.TargetInstance, "popoverDidClose:");

        // Act
        fake.InvokeCallback(fake.TargetInstance, "togglePopover:");

        // Assert
        Assert.Equal(2, fake.ShowCalls.Count);
        Assert.Single(fake.Popovers);
    }

    // Test kind: collaboration test.
    [Fact]
    public void ToggleClosesAnAlreadyOpenPopover()
    {
        // Arrange
        var fake = new FakeObjc();
        using var adapter = Adapter(fake, true);
        _ = adapter.TryInstall(_ => { });
        adapter.Show(View());
        fake.InvokeCallback(fake.TargetInstance, "togglePopover:");

        // Act
        fake.InvokeCallback(fake.TargetInstance, "togglePopover:");

        // Assert
        Assert.Equal([fake.Popovers[0]], fake.ClosedPopovers);
        Assert.Single(fake.ShowCalls);
    }

    // Test kind: collaboration test.
    [Fact]
    public void ToggleBeforeAnyViewIsPublishedDoesNotShowAPopover()
    {
        // Arrange
        var fake = new FakeObjc();
        using var adapter = Adapter(fake, true);
        _ = adapter.TryInstall(_ => { });

        // Act
        fake.InvokeCallback(fake.TargetInstance, "togglePopover:");

        // Assert
        Assert.Empty(fake.Popovers);
        Assert.Empty(fake.ShowCalls);
    }

    // Test kind: collaboration test.
    [Fact]
    public void ShowWhileOpenRebuildsThePopoverContentAndUpdatesTheIndicator()
    {
        // Arrange
        List<BoardStatusAction> actions = [];
        BoardStatusItemView paused = View(
            state: BoardStatusItemState.Paused,
            glyph: BoardStatusGlyph.TwoBars,
            statusLabel: "Paused",
            accessibleLabel: "Fleet status: Paused. Opens Fleet popover.",
            detail: "Fleet loop paused by user. No ticks run while paused.");
        (FakeObjc fake, MacStatusItemAdapter adapter) = OpenPopover(actions, View());
        IntPtr popover = fake.Popovers[0];
        IntPtr oldController = fake.ObjectValue(popover, "setContentViewController:");

        // Act
        adapter.Show(paused);

        // Assert
        IntPtr newController = fake.ObjectValue(popover, "setContentViewController:");
        Assert.NotEqual(oldController, newController);
        Assert.Contains(oldController, fake.Released);
        Assert.Contains(paused.Detail, fake.LabelTexts, StringComparer.Ordinal);
        IntPtr pausedChipLabel = fake.LabelTextByView.Single(pair => pair.Value == "Paused").Key;
        Assert.Equal(57, fake.Frames[pausedChipLabel].Width);
        IntPtr image = fake.ObjectValue(fake.StatusButton, "setImage:");
        Assert.True(fake.BoolValues[(image, "setTemplate:")]);
        Assert.Equal(new MacSize(32, 18), fake.ImageSizes[image]);
        Assert.Equal(paused.AccessibleLabel, fake.AccessibilityLabels[fake.StatusButton]);
    }

    // Test kind: collaboration test.
    [Fact]
    public void ErrorStateRendersTheBannerAndRetryAction()
    {
        // Arrange
        BoardStatusItemView error = ErrorView();

        // Act
        (FakeObjc fake, _) = OpenPopover([], error);

        // Assert
        Assert.Contains("Board read failed", fake.LabelTexts, StringComparer.Ordinal);
        Assert.Contains("Showing the last good snapshot. The board file could not be read.", fake.LabelTexts, StringComparer.Ordinal);
        IntPtr retry = fake.ButtonByAction("refreshAction:");
        Assert.NotEqual(IntPtr.Zero, retry);
        Assert.Equal("Retry", fake.ButtonTitle(retry));
        Assert.Equal(IntPtr.Zero, fake.ButtonByTitle("Refresh"));
        Assert.Contains("Ready", fake.LabelTexts, StringComparer.Ordinal);
    }

    // Test kind: collaboration test.
    [Fact]
    public void ErrorBannerIsPlacedAboveStatTiles()
    {
        // Arrange
        BoardStatusItemView error = ErrorView();

        // Act
        (FakeObjc fake, _) = OpenPopover([], error);

        // Assert
        IntPtr popover = fake.Popovers[0];
        IntPtr controller = fake.ObjectValue(popover, "setContentViewController:");
        IntPtr root = fake.ObjectValue(controller, "setView:");
        IntPtr errorCard = ParentOfLabel(fake, "Board read failed");
        IntPtr statsCard = ParentOfLabel(fake, "Ready");
        List<IntPtr> children = fake.Subviews[root];
        Assert.True(children.IndexOf(errorCard) < children.IndexOf(statsCard));
    }

    private static IntPtr ParentOfLabel(FakeObjc fake, string text)
    {
        IntPtr label = fake.LabelTextByView.Single(pair => pair.Value == text).Key;
        return fake.Subviews.Single(pair => pair.Value.Contains(label)).Key;
    }

    // Test kind: collaboration test.
    [Fact]
    public void ErrorWithoutSnapshotOmitsStatTilesAndShowsNoCountsDetail()
    {
        // Arrange
        BoardStatusItemView error = View(
            state: BoardStatusItemState.Error,
            glyph: BoardStatusGlyph.Exclamation,
            statusLabel: "Read error",
            accessibleLabel: "Fleet status: Board read failed. Opens Fleet popover.",
            updatedLabel: "No snapshot",
            counts: null,
            detail: "No counts are shown until a snapshot is read. No files were modified.",
            noticeTitle: "Board read failed",
            noticeText: "No previous snapshot is available.",
            refreshLabel: "Retry",
            includeCounts: false);

        // Act
        (FakeObjc fake, _) = OpenPopover([], error);

        // Assert
        Assert.DoesNotContain("Ready", fake.LabelTexts, StringComparer.Ordinal);
        Assert.Contains("No counts are shown until a snapshot is read. No files were modified.", fake.LabelTexts, StringComparer.Ordinal);
        Assert.NotEqual(IntPtr.Zero, fake.ButtonByAction("refreshAction:"));
    }

    // Test kind: collaboration test.
    [Fact]
    public void EmptyStateRendersTheEmptyNoticeWithoutStatTiles()
    {
        // Arrange
        BoardStatusItemView empty = View(
            state: BoardStatusItemState.Empty,
            glyph: BoardStatusGlyph.HollowRing,
            accessibleLabel: "Fleet status: Empty board. Opens Fleet popover.",
            counts: new BoardStatusCounts(0, 0, 0, 0),
            detail: "Fleet loop not paused · 0 tasks",
            noticeTitle: "No tasks yet",
            noticeText: "This workspace has no tasks on its board. Open the board to see the empty workspace.");

        // Act
        (FakeObjc fake, _) = OpenPopover([], empty);

        // Assert
        Assert.Contains("No tasks yet", fake.LabelTexts, StringComparer.Ordinal);
        Assert.Contains(
            "This workspace has no tasks on its board. Open the board to see the empty workspace.",
            fake.LabelTexts,
            StringComparer.Ordinal);
        Assert.DoesNotContain("Ready", fake.LabelTexts, StringComparer.Ordinal);
        Assert.Equal(2, fake.Buttons.Count);
    }

    // Test kind: collaboration test.
    [Fact]
    public void LoadingStateDisablesRefreshWhileKeepingOpenBoardEnabled()
    {
        // Arrange
        BoardStatusItemView loading = View(
            state: BoardStatusItemState.Loading,
            glyph: BoardStatusGlyph.Spinner,
            statusLabel: "Loading",
            accessibleLabel: "Fleet status: Loading board snapshot. Opens Fleet popover.",
            updatedLabel: "Reading board…",
            counts: null,
            detail: "Reading the latest board snapshot…",
            refreshEnabled: false,
            refreshBusy: true,
            includeCounts: false);

        // Act
        (FakeObjc fake, _) = OpenPopover([], loading);

        // Assert
        IntPtr open = fake.ButtonByAction("openBoardAction:");
        IntPtr refresh = fake.ButtonByAction("refreshAction:");
        Assert.True(fake.BoolValues[(open, "setEnabled:")]);
        Assert.False(fake.BoolValues[(refresh, "setEnabled:")]);
        Assert.Contains("Reading the latest board snapshot…", fake.LabelTexts, StringComparer.Ordinal);
        Assert.DoesNotContain("Ready", fake.LabelTexts, StringComparer.Ordinal);
        IntPtr spinner = Assert.Single(fake.StartedSpinners);
        Assert.Contains(spinner, fake.Released);
        IntPtr refreshLayer = fake.ObjectValue(refresh, "layer");
        Assert.Equal((255, 255, 255), fake.Rgb255(refreshLayer, "setBackgroundColor:"));
        Assert.Equal((111, 124, 140), fake.Rgb255(refreshLayer, "setBorderColor:"));
        Assert.Equal((66, 78, 94), fake.Color255(fake.LabelColor(refresh)));
        Assert.Equal(4, fake.Frames.Values.Count(frame => Math.Abs(frame.Height - 56) < 0.01));
    }

    // Test kind: collaboration test.
    [Fact]
    public void NoFleetOpenStateShowsOnlyOpenBoardAndNeutralChip()
    {
        // Arrange
        BoardStatusItemView noFleet = View(
            state: BoardStatusItemState.NoFleetOpen,
            glyph: BoardStatusGlyph.Dot,
            statusLabel: "No Fleet open",
            accessibleLabel: "Fleet status: No Fleet open. Opens Fleet popover.",
            updatedLabel: "First launch",
            counts: null,
            detail: "Status appears here after a workspace is open.",
            noticeTitle: "No Fleet open yet",
            noticeText: "Restoring a Fleet, opening a workspace folder, and importing an archive are not available yet.",
            refreshEnabled: false,
            includeCounts: false);

        // Act
        (FakeObjc fake, _) = OpenPopover([], noFleet);

        // Assert
        IntPtr open = Assert.Single(fake.Buttons);
        Assert.Equal("openBoardAction:", fake.ButtonActions[open]);
        Assert.Equal(IntPtr.Zero, fake.ButtonByAction("refreshAction:"));
        Assert.Contains("No Fleet open yet", fake.LabelTexts, StringComparer.Ordinal);
        Assert.Contains("First launch", fake.LabelTexts, StringComparer.Ordinal);
        Assert.DoesNotContain("Ready", fake.LabelTexts, StringComparer.Ordinal);
        IntPtr root = RootOf(fake);
        Assert.Equal("Fleet status, no Fleet open", fake.AccessibilityLabels[root]);
        IntPtr chip = ParentOfLabel(fake, "No Fleet open");
        IntPtr chipLayer = fake.ObjectValue(chip, "layer");
        IntPtr chipLabel = fake.LabelTextByView.Single(pair => pair.Value == "No Fleet open").Key;
        Assert.Equal((234, 239, 245), fake.Rgb255(chipLayer, "setBackgroundColor:"));
        Assert.Equal((66, 78, 94), fake.Color255(fake.ObjectValue(chipLabel, "setTextColor:")));
    }

    // Test kind: collaboration test.
    [Theory]
    [InlineData("NSAppearanceNameAqua", 255, 255, 255, 227, 244, 230, 20, 109, 52)]
    [InlineData("NSAppearanceNameDarkAqua", 16, 22, 31, 21, 48, 27, 124, 221, 147)]
    [InlineData("NSAppearanceNameVibrantDark", 16, 22, 31, 21, 48, 27, 124, 221, 147)]
    public void PopoverUsesExplicitLightAndDarkPalettes(
        string appearance,
        int panelR,
        int panelG,
        int panelB,
        int backgroundR,
        int backgroundG,
        int backgroundB,
        int foregroundR,
        int foregroundG,
        int foregroundB)
    {
        // Arrange
        var fake = new FakeObjc { AppearanceName = appearance };
        (int, int, int) panel = (panelR, panelG, panelB);
        (int, int, int) chipBackground = (backgroundR, backgroundG, backgroundB);
        (int, int, int) chipForeground = (foregroundR, foregroundG, foregroundB);

        // Act
        _ = OpenPopover(fake, [], View());

        // Assert
        IntPtr root = RootOf(fake);
        IntPtr rootLayer = fake.ObjectValue(root, "layer");
        Assert.Equal(panel, fake.Rgb255(rootLayer, "setBackgroundColor:"));
        IntPtr chip = ParentOfLabel(fake, "Running");
        IntPtr chipLayer = fake.ObjectValue(chip, "layer");
        IntPtr chipLabel = fake.LabelTextByView.Single(pair => pair.Value == "Running").Key;
        Assert.Equal(chipBackground, fake.Rgb255(chipLayer, "setBackgroundColor:"));
        Assert.Equal(chipForeground, fake.Color255(fake.ObjectValue(chipLabel, "setTextColor:")));
    }

    // Test kind: collaboration test.
    [Theory]
    [InlineData("NSAppearanceNameAqua")]
    [InlineData("NSAppearanceNameDarkAqua")]
    public void StatusChipAndTextColorsMeetWcagContrastInBothAppearances(string appearance)
    {
        // Arrange
        BoardStatusItemView[] views =
        [
            View(),
            View(
                state: BoardStatusItemState.Paused,
                glyph: BoardStatusGlyph.TwoBars,
                statusLabel: "Paused",
                accessibleLabel: "Fleet status: Paused. Opens Fleet popover."),
            ErrorView(),
            View(
                state: BoardStatusItemState.Loading,
                glyph: BoardStatusGlyph.Spinner,
                statusLabel: "Loading",
                accessibleLabel: "Fleet status: Loading board snapshot. Opens Fleet popover.",
                updatedLabel: "Reading board…",
                counts: null,
                detail: "Reading the latest board snapshot…",
                refreshEnabled: false,
                refreshBusy: true,
                includeCounts: false),
            View(
                state: BoardStatusItemState.NoFleetOpen,
                glyph: BoardStatusGlyph.Dot,
                statusLabel: "No Fleet open",
                accessibleLabel: "Fleet status: No Fleet open. Opens Fleet popover.",
                updatedLabel: "First launch",
                counts: null,
                detail: "Status appears here after a workspace is open.",
                noticeTitle: "No Fleet open yet",
                noticeText: "Restoring a Fleet, opening a workspace folder, and importing an archive are not available yet.",
                refreshEnabled: false,
                includeCounts: false),
        ];

        // Act
        List<double> contrasts = [];
        foreach (BoardStatusItemView view in views)
        {
            var fake = new FakeObjc { AppearanceName = appearance };
            (_, _) = OpenPopover(fake, [], view);
            IntPtr chip = ParentOfLabel(fake, view.StatusLabel);
            IntPtr chipLayer = fake.ObjectValue(chip, "layer");
            IntPtr chipLabel = fake.LabelTextByView.Single(pair => pair.Value == view.StatusLabel).Key;
            contrasts.Add(Contrast(
                fake.Rgb255(chipLayer, "setBackgroundColor:"),
                fake.Color255(fake.ObjectValue(chipLabel, "setTextColor:"))));
        }

        // Assert
        Assert.All(contrasts, contrast => Assert.True(contrast >= 4.5, $"contrast {contrast:F2}"));
    }

    // Test kind: collaboration test.
    [Fact]
    public void StatMarksAreSixPointLayerCirclesWithSemanticColors()
    {
        // Arrange
        var fake = new FakeObjc();

        // Act
        _ = OpenPopover(fake, [], View());

        // Assert
        Assert.DoesNotContain("●", fake.LabelTexts, StringComparer.Ordinal);
        Assert.DoesNotContain(fake.Calls, call => call.EndsWith(".setLineBreakMode:1", StringComparison.Ordinal));
        (string Label, (int, int, int) Color)[] expected =
        [
            ("Ready", (66, 78, 94)),
            ("In progress", (0, 91, 210)),
            ("Review", (0, 95, 173)),
            ("Blocked", (158, 44, 44)),
        ];
        IntPtr[] cards = expected.Select(item => ParentOfLabel(fake, item.Label)).ToArray();
        Assert.Equal(2, cards.Select(card => fake.Frames[card].X).Distinct().Count());
        Assert.Equal(2, cards.Select(card => fake.Frames[card].Y).Distinct().Count());
        foreach ((string label, (int, int, int) color) in expected)
        {
            IntPtr card = ParentOfLabel(fake, label);
            IntPtr mark = fake.Subviews[card].Single(
                child => Math.Abs(fake.Frames[child].Width - 6) < 0.01 && Math.Abs(fake.Frames[child].Height - 6) < 0.01);
            Assert.Equal(6, fake.Frames[mark].Width);
            Assert.Equal(6, fake.Frames[mark].Height);
            IntPtr markLayer = fake.ObjectValue(mark, "layer");
            Assert.Equal(3, fake.DoubleValue(markLayer, "setCornerRadius:"));
            Assert.Equal(color, fake.Rgb255(markLayer, "setBackgroundColor:"));
            IntPtr labelView = fake.LabelTextByView.Single(pair => pair.Value == label).Key;
            Assert.Equal(160, fake.Frames[card].Width);
            Assert.Equal(129, fake.Frames[labelView].Width);
            Assert.Equal(19, fake.Frames[labelView].X);
            Assert.Equal(fake.Frames[card].Width - 12, fake.Frames[labelView].X + fake.Frames[labelView].Width);
            Assert.Equal(18, fake.Frames[labelView].Height);
            Assert.Equal(8 + 18 + 4 + 24 + 8, fake.Frames[card].Height);
        }
    }

    // Test kind: collaboration test.
    [Fact]
    public void NarrowStatCardsUseContentHeightInsteadOfAFixedMinimum()
    {
        // Arrange
        var fake = new FakeObjc { ScreenFrame = new MacRect(0, 0, 640, 900) };

        // Act
        (fake, _) = OpenPopover(fake, [], View());

        // Assert
        IntPtr card = ParentOfLabel(fake, "In progress");
        IntPtr label = fake.LabelTextByView.Single(pair => pair.Value == "In progress").Key;
        Assert.Equal(140, fake.Frames[card].Width);
        Assert.Equal(109, fake.Frames[label].Width);
        Assert.Equal(18, fake.Frames[label].Height);
        Assert.Equal(140 - 12, fake.Frames[label].X + fake.Frames[label].Width);
        Assert.Equal(8 + 18 + 4 + 24 + 8, fake.Frames[card].Height);
    }

    // Test kind: collaboration test.
    [Fact]
    public void ButtonsUseFortyPointLayerBackedBodiesWithVisibleBorders()
    {
        // Arrange
        var fake = new FakeObjc();

        // Act
        _ = OpenPopover(fake, [], View());

        // Assert
        IntPtr open = fake.ButtonByAction("openBoardAction:");
        IntPtr refresh = fake.ButtonByAction("refreshAction:");
        AssertButtonGeometry(fake, open);
        AssertButtonGeometry(fake, refresh);
        Assert.Equal(40, fake.Frames[open].Height);
        Assert.Equal(40, fake.Frames[refresh].Height);
        IntPtr openLayer = fake.ObjectValue(open, "layer");
        Assert.Equal((0, 91, 210), fake.Rgb255(openLayer, "setBackgroundColor:"));
        Assert.Equal((0, 91, 210), fake.Rgb255(openLayer, "setBorderColor:"));
        Assert.Equal(1, fake.DoubleValue(openLayer, "setBorderWidth:"));
        Assert.Equal((255, 255, 255), fake.Color255(fake.LabelColor(open)));
        IntPtr refreshLayer = fake.ObjectValue(refresh, "layer");
        Assert.Equal((255, 255, 255), fake.Rgb255(refreshLayer, "setBackgroundColor:"));
        Assert.Equal((111, 124, 140), fake.Rgb255(refreshLayer, "setBorderColor:"));
        Assert.Equal(1, fake.DoubleValue(refreshLayer, "setBorderWidth:"));
        Assert.Equal((18, 27, 40), fake.Color255(fake.LabelColor(refresh)));
        Assert.Equal(2, fake.DrawViews.Count(view =>
            fake.Subviews.TryGetValue(open, out List<IntPtr>? openChildren) && openChildren.Contains(view) ||
            fake.Subviews.TryGetValue(refresh, out List<IntPtr>? refreshChildren) && refreshChildren.Contains(view)));
    }

    // Test kind: collaboration test.
    [Fact]
    public void InitialOpenFocusesOpenBoardWithAnOutsideFocusRing()
    {
        // Arrange
        var fake = new FakeObjc();
        using MacStatusItemAdapter adapter = Adapter(fake, true);
        _ = adapter.TryInstall(_ => { });
        adapter.Show(View());

        // Act
        fake.InvokeCallback(fake.TargetInstance, "togglePopover:");

        // Assert
        IntPtr openRing = adapter.OpenRingHandle;
        IntPtr refreshRing = adapter.RefreshRingHandle;
        Assert.NotEqual(IntPtr.Zero, openRing);
        Assert.NotEqual(IntPtr.Zero, refreshRing);
        Assert.False(fake.BoolValues[(openRing, "setHidden:")]);
        Assert.True(fake.BoolValues[(refreshRing, "setHidden:")]);
        Assert.Equal(adapter.OpenButtonHandle, fake.FirstResponders[^1]);
        Assert.Equal(336, fake.Frames[openRing].Width);
        Assert.Equal(48, fake.Frames[openRing].Height);
    }

    // Test kind: collaboration test.
    [Fact]
    public void FocusedButtonResignHidesItsFocusRing()
    {
        // Arrange
        var fake = new FakeObjc();
        using MacStatusItemAdapter adapter = Adapter(fake, true);
        _ = adapter.TryInstall(_ => { });
        adapter.Show(View());
        fake.InvokeCallback(fake.TargetInstance, "togglePopover:");
        IntPtr open = adapter.OpenButtonHandle;
        IntPtr ring = adapter.OpenRingHandle;

        // Act
        fake.InvokeBoolCallback(open, "resignFirstResponder");

        // Assert
        Assert.True(fake.BoolValues[(ring, "setHidden:")]);
        IntPtr layer = fake.ObjectValue(open, "layer");
        Assert.Equal((0, 91, 210), fake.Rgb255(layer, "setBorderColor:"));
        Assert.Equal(1, fake.DoubleValue(layer, "setBorderWidth:"));
    }

    // Test kind: collaboration test.
    [Fact]
    public void UnfocusedButtonBecomeShowsItsFocusRingAndHidesTheOther()
    {
        // Arrange
        var fake = new FakeObjc();
        using MacStatusItemAdapter adapter = Adapter(fake, true);
        _ = adapter.TryInstall(_ => { });
        adapter.Show(View());
        fake.InvokeCallback(fake.TargetInstance, "togglePopover:");
        IntPtr refresh = adapter.RefreshButtonHandle;
        IntPtr refreshRing = adapter.RefreshRingHandle;
        IntPtr openRing = adapter.OpenRingHandle;

        // Act
        fake.InvokeBoolCallback(refresh, "becomeFirstResponder");

        // Assert
        Assert.False(fake.BoolValues[(refreshRing, "setHidden:")]);
        Assert.True(fake.BoolValues[(openRing, "setHidden:")]);
        IntPtr layer = fake.ObjectValue(refresh, "layer");
        Assert.Equal((111, 124, 140), fake.Rgb255(layer, "setBorderColor:"));
        Assert.Equal(1, fake.DoubleValue(layer, "setBorderWidth:"));
    }

    // Test kind: collaboration test.
    [Theory]
    [InlineData("NSAppearanceNameAqua")]
    [InlineData("NSAppearanceNameDarkAqua")]
    public void BothButtonFocusRingsContrastAtLeastThreeToOneAgainstThePanel(string appearance)
    {
        // Arrange
        var fake = new FakeObjc { AppearanceName = appearance };
        using MacStatusItemAdapter adapter = Adapter(fake, true);
        _ = adapter.TryInstall(_ => { });
        adapter.Show(View());
        fake.InvokeCallback(fake.TargetInstance, "togglePopover:");
        IntPtr root = RootOf(fake);
        (int R, int G, int B) panel = fake.Rgb255(fake.ObjectValue(root, "layer"), "setBackgroundColor:");
        IntPtr openRing = adapter.OpenRingHandle;
        IntPtr refreshRing = adapter.RefreshRingHandle;

        // Act
        (int R, int G, int B) openColor = fake.Rgb255(
            fake.ObjectValue(openRing, "layer"),
            "setBorderColor:");
        (int R, int G, int B) refreshColor = fake.Rgb255(
            fake.ObjectValue(refreshRing, "layer"),
            "setBorderColor:");

        // Assert
        Assert.True(Contrast(openColor, panel) >= 3.0, $"open ring contrast {Contrast(openColor, panel):F2}");
        Assert.True(Contrast(refreshColor, panel) >= 3.0, $"refresh ring contrast {Contrast(refreshColor, panel):F2}");
    }

    // Test kind: collaboration test.
    [Fact]
    public void PopoverButtonsRetainBorderColorsAcrossAutoreleasePools()
    {
        // Arrange
        var fake = new FakeObjc();

        // Act
        _ = OpenPopover(fake, [], View());

        // Assert
        Assert.Equal(12, fake.RetainedCgColors.Count);
        Assert.Empty(fake.ReleasedCgColors);
        IntPtr openLayer = fake.ObjectValue(fake.ButtonByAction("openBoardAction:"), "layer");
        Assert.Contains(fake.ObjectValue(openLayer, "setBorderColor:"), fake.RetainedCgColors);
        Assert.Equal((0, 91, 210), fake.Rgb255(openLayer, "setBorderColor:"));
    }

    // Test kind: collaboration test.
    [Fact]
    public void RebuildingPopoverContentReleasesPreviousButtonBorderColors()
    {
        // Arrange
        var fake = new FakeObjc();
        using MacStatusItemAdapter adapter = Adapter(fake, true);
        _ = adapter.TryInstall(_ => { });
        adapter.Show(View());
        fake.InvokeCallback(fake.TargetInstance, "togglePopover:");
        IntPtr[] previous = fake.RetainedCgColors.ToArray();

        // Act
        adapter.Show(View(state: BoardStatusItemState.Paused, glyph: BoardStatusGlyph.TwoBars, statusLabel: "Paused"));

        // Assert
        Assert.Equal(previous.Length, previous.Count(fake.ReleasedCgColors.Contains));
        Assert.Equal(previous.Length * 2, fake.RetainedCgColors.Count);
        Assert.Equal(12, fake.RetainedCgColors.Except(previous).Count());
    }

    // Test kind: collaboration test.
    [Fact]
    public void DisposeReleasesRetainedButtonBorderColors()
    {
        // Arrange
        var fake = new FakeObjc();
        MacStatusItemAdapter adapter = Adapter(fake, true);
        _ = adapter.TryInstall(_ => { });
        adapter.Show(View());
        fake.InvokeCallback(fake.TargetInstance, "togglePopover:");
        IntPtr[] retained = fake.RetainedCgColors.ToArray();

        // Act
        DisposePort(adapter);

        // Assert
        Assert.Equal(retained.Length, retained.Count(fake.ReleasedCgColors.Contains));
        Assert.Equal(retained.Length, fake.ReleasedCgColors.Count);
    }

    // Test kind: collaboration test.
    [Fact]
    public void FocusRingCallbacksForAnUnknownButtonLeaveLayersUntouched()
    {
        // Arrange
        var fake = new FakeObjc();
        using MacStatusItemAdapter adapter = Adapter(fake, true);
        _ = adapter.TryInstall(_ => { });
        adapter.Show(View());
        fake.InvokeCallback(fake.TargetInstance, "togglePopover:");
        IntPtr open = adapter.OpenButtonHandle;
        IntPtr ring = adapter.OpenRingHandle;
        IntPtr layer = fake.ObjectValue(open, "layer");
        Delegate callback = fake.Methods[(fake.ButtonClass, fake.SelectorId("resignFirstResponder"))];

        // Act
        _ = callback.DynamicInvoke(IntPtr.Zero, fake.SelectorId("resignFirstResponder"));

        // Assert
        Assert.False(fake.BoolValues[(ring, "setHidden:")]);
        Assert.Equal(1, fake.DoubleValue(layer, "setBorderWidth:"));
        Assert.Equal((0, 91, 210), fake.Rgb255(layer, "setBorderColor:"));
    }

    // Test kind: collaboration test.
    [Fact]
    public void DisabledRefreshUsesInsetStylingWithoutSpinner()
    {
        // Arrange
        var fake = new FakeObjc();
        BoardStatusItemView view = View(refreshEnabled: false, refreshBusy: false);

        // Act
        _ = OpenPopover(fake, [], view);

        // Assert
        IntPtr refresh = fake.ButtonByAction("refreshAction:");
        IntPtr refreshLayer = fake.ObjectValue(refresh, "layer");
        Assert.False(fake.BoolValues[(refresh, "setEnabled:")]);
        Assert.Equal((234, 239, 245), fake.Rgb255(refreshLayer, "setBackgroundColor:"));
        Assert.Equal((208, 216, 225), fake.Rgb255(refreshLayer, "setBorderColor:"));
        Assert.Equal((88, 100, 116), fake.Color255(fake.LabelColor(refresh)));
        Assert.Empty(fake.StartedSpinners);
    }

    private static void AssertButtonGeometry(FakeObjc fake, IntPtr button)
    {
        Assert.Equal(328, fake.Frames[button].Width);
        Assert.False(fake.BoolValues[(button, "setBordered:")]);
        Assert.Equal(2, fake.LongValue(button, "setFocusRingType:"));
        IntPtr layer = fake.ObjectValue(button, "layer");
        Assert.Equal(8, fake.DoubleValue(layer, "setCornerRadius:"));
        Assert.Contains(1d, fake.BorderWidths[layer]);
        Assert.NotEqual(IntPtr.Zero, fake.LabelColor(button));
    }

    // Test kind: collaboration test.
    [Fact]
    public void AllOwnedSurfaceViewsAndNativeObjectsAreReleasedOnDispose()
    {
        // Arrange
        var fake = new FakeObjc();
        MacStatusItemAdapter adapter = Adapter(fake, true);
        _ = adapter.TryInstall(_ => { });
        BoardStatusItemView loading = View(
            state: BoardStatusItemState.Loading,
            glyph: BoardStatusGlyph.Spinner,
            statusLabel: "Loading",
            accessibleLabel: "Fleet status: Loading board snapshot. Opens Fleet popover.",
            updatedLabel: "Reading board…",
            counts: null,
            detail: "Reading the latest board snapshot…",
            refreshEnabled: false,
            refreshBusy: true,
            includeCounts: false);
        adapter.Show(loading);
        fake.InvokeCallback(fake.TargetInstance, "togglePopover:");

        // Act
        DisposePort(adapter);

        // Assert
        Assert.NotEmpty(fake.OwnedLayerViews);
        Assert.NotEmpty(fake.OwnedAllocations);
        Assert.All(
            fake.OwnedLayerViews,
            view => Assert.Equal(1, fake.Released.Count(released => released == view)));
        Assert.All(
            fake.OwnedAllocations,
            owned => Assert.Equal(1, fake.Released.Count(released => released == owned)));
    }

    // Test kind: collaboration test.
    [Fact]
    public void TryInstallFailsWithoutAPlatformApiWhenNotOnMacOS()
    {
        // Arrange
        var fake = new FakeObjc();
        using var adapter = Adapter(fake, false);

        // Act
        bool installed = adapter.TryInstall(_ => { });

        // Assert
        Assert.False(installed);
        Assert.False(adapter.IsInstalled);
        Assert.Empty(fake.Calls);
    }

    // Test kind: collaboration test.
    [Fact]
    public void OffMacOSShowIsANoOp()
    {
        // Arrange
        var fake = new FakeObjc();
        using var adapter = Adapter(fake, false);
        _ = adapter.TryInstall(_ => { });

        // Act
        adapter.Show(View());

        // Assert
        Assert.False(adapter.IsInstalled);
        Assert.Empty(fake.Calls);
    }

    // Test kind: collaboration test.
    [Fact]
    public void OffMacOSDisposeIsANoOp()
    {
        // Arrange
        var fake = new FakeObjc();
        MacStatusItemAdapter adapter = Adapter(fake, false);
        _ = adapter.TryInstall(_ => { });

        // Act
        DisposePort(adapter);

        // Assert
        Assert.False(adapter.IsInstalled);
        Assert.Empty(fake.Calls);
    }

    // Test kind: collaboration test.
    [Theory]
    [InlineData("allocate")]
    [InlineData("drawViewAllocate")]
    [InlineData("targetAllocate")]
    [InlineData("instance")]
    [InlineData("statusItem")]
    public void TryInstallFailureCleansUpPartiallyCreatedNativeObjects(string failure)
    {
        // Arrange
        var fake = new FakeObjc
        {
            FailAllocateClass = failure == "allocate",
            FailDrawViewClass = failure == "drawViewAllocate",
            FailTargetClass = failure == "targetAllocate",
            FailCreateInstance = failure == "instance",
            FailStatusItem = failure == "statusItem",
        };
        using var adapter = Adapter(fake, true);

        // Act
        bool installed = adapter.TryInstall(_ => { });

        // Assert
        Assert.False(installed);
        Assert.False(adapter.IsInstalled);
        if (failure == "instance")
        {
            Assert.Contains(fake.TargetClass, fake.DisposedClasses);
        }
        else if (failure == "statusItem")
        {
            Assert.Contains(fake.TargetInstance, fake.Released);
            Assert.Contains(fake.TargetClass, fake.DisposedClasses);
        }
        else if (failure is "drawViewAllocate" or "targetAllocate")
        {
            Assert.Contains(fake.ButtonClass, fake.DisposedClasses);
        }
        else
        {
            Assert.Empty(fake.DisposedClasses);
            Assert.Empty(fake.Released);
        }
    }

    // Test kind: collaboration test.
    [Fact]
    public void DisposeRemovesStatusItemReleasesNativeObjectsAndDisposesTheDynamicClass()
    {
        // Arrange
        var fake = new FakeObjc();
        MacStatusItemAdapter adapter = Adapter(fake, true);
        _ = adapter.TryInstall(_ => { });
        adapter.Show(View());
        fake.InvokeCallback(fake.TargetInstance, "togglePopover:");
        IntPtr popover = fake.Popovers[0];
        IntPtr controller = fake.ObjectValue(popover, "setContentViewController:");

        // Act
        DisposePort(adapter);

        // Assert
        Assert.False(adapter.IsInstalled);
        Assert.Contains(fake.StatusItem, fake.RemovedStatusItems);
        Assert.Contains(fake.TargetInstance, fake.Released);
        Assert.Contains(controller, fake.Released);
        Assert.Contains(popover, fake.Released);
        Assert.Contains(fake.TargetClass, fake.DisposedClasses);
        Assert.Contains(fake.ButtonClass, fake.DisposedClasses);
        Assert.Equal(IntPtr.Zero, fake.ObjectValue(popover, "setDelegate:"));
        Assert.Equal(IntPtr.Zero, fake.ObjectValue(popover, "setDelegate:"));
        Assert.False(fake.BoolValues[(popover, "setAnimates:")]);
        Assert.Contains(popover, fake.ClosedPopovers);
        Assert.DoesNotContain(
            fake.Calls,
            call => call.Contains("performSelector:withObject:afterDelay:@close", StringComparison.Ordinal));
    }

    // Test kind: collaboration test.
    [Fact]
    public void DisposeIsIdempotentAfterInstallOnly()
    {
        // Arrange
        var fake = new FakeObjc();
        MacStatusItemAdapter adapter = Adapter(fake, true);
        _ = adapter.TryInstall(_ => { });
        DisposePort(adapter);
        int releases = fake.Released.Count;

        // Act
        DisposePort(adapter);

        // Assert
        Assert.Equal(releases, fake.Released.Count);
        Assert.Single(fake.RemovedStatusItems);
    }

    // Test kind: collaboration test.
    [Fact]
    public void BackgroundUpdatePreservesFocusOnRefreshAndUpdatesTheKeyViewLoop()
    {
        // Arrange
        var fake = new FakeObjc();
        using MacStatusItemAdapter adapter = Adapter(fake, true);
        _ = adapter.TryInstall(_ => { });
        adapter.Show(View());
        fake.InvokeCallback(fake.TargetInstance, "togglePopover:");
        fake.Focus(adapter.RefreshButtonHandle);

        // Act
        adapter.Show(View(
            state: BoardStatusItemState.Paused,
            glyph: BoardStatusGlyph.TwoBars,
            statusLabel: "Paused",
            accessibleLabel: "Fleet status: Paused. Opens Fleet popover."));

        // Assert
        IntPtr newRefresh = adapter.RefreshButtonHandle;
        IntPtr newOpen = adapter.OpenButtonHandle;
        Assert.Equal(newRefresh, fake.FirstResponders[^1]);
        Assert.False(fake.BoolValues[(adapter.RefreshRingHandle, "setHidden:")]);
        Assert.True(fake.BoolValues[(adapter.OpenRingHandle, "setHidden:")]);
        Assert.Equal(newRefresh, fake.NextKeyViews[newOpen]);
        Assert.Equal(newOpen, fake.NextKeyViews[newRefresh]);
    }

    // Test kind: collaboration test.
    [Fact]
    public void BackgroundUpdateFallsBackToOpenBoardWhenTheFocusedRefreshBecomesBusy()
    {
        // Arrange
        var fake = new FakeObjc();
        using MacStatusItemAdapter adapter = Adapter(fake, true);
        _ = adapter.TryInstall(_ => { });
        adapter.Show(View());
        fake.InvokeCallback(fake.TargetInstance, "togglePopover:");
        fake.Focus(adapter.RefreshButtonHandle);
        BoardStatusItemView loading = View(
            state: BoardStatusItemState.Loading,
            glyph: BoardStatusGlyph.Spinner,
            statusLabel: "Loading",
            accessibleLabel: "Fleet status: Loading board snapshot. Opens Fleet popover.",
            updatedLabel: "Reading board…",
            counts: null,
            detail: "Reading the latest board snapshot…",
            refreshEnabled: false,
            refreshBusy: true,
            includeCounts: false);

        // Act
        adapter.Show(loading);

        // Assert
        IntPtr newOpen = adapter.OpenButtonHandle;
        Assert.Equal(newOpen, fake.FirstResponders[^1]);
        Assert.False(fake.BoolValues[(adapter.OpenRingHandle, "setHidden:")]);
    }

    // Test kind: collaboration test.
    [Fact]
    public void NoFleetFocusLoopLinksOpenBoardToItself()
    {
        // Arrange
        var fake = new FakeObjc();
        using MacStatusItemAdapter adapter = Adapter(fake, true);
        _ = adapter.TryInstall(_ => { });
        BoardStatusItemView noFleet = View(
            state: BoardStatusItemState.NoFleetOpen,
            glyph: BoardStatusGlyph.Dot,
            statusLabel: "No Fleet open",
            accessibleLabel: "Fleet status: No Fleet open. Opens Fleet popover.",
            updatedLabel: "First launch",
            counts: null,
            detail: "Status appears here after a workspace is open.",
            noticeTitle: "No Fleet open yet",
            noticeText: "Restoring a Fleet, opening a workspace folder, and importing an archive are not available yet.",
            refreshEnabled: false,
            includeCounts: false);
        adapter.Show(noFleet);

        // Act
        fake.InvokeCallback(fake.TargetInstance, "togglePopover:");

        // Assert
        IntPtr open = fake.ButtonByAction("openBoardAction:");
        IntPtr root = RootOf(fake);
        Assert.Equal(open, fake.NextKeyViews[root]);
        Assert.Equal(open, fake.NextKeyViews[open]);
        Assert.Equal(open, fake.FirstResponders[^1]);
    }

    // Test kind: collaboration test.
    [Fact]
    public void ReopenFocusesOpenBoardEvenIfRefreshHadFocusBeforeClosing()
    {
        // Arrange
        var fake = new FakeObjc();
        using MacStatusItemAdapter adapter = Adapter(fake, true);
        _ = adapter.TryInstall(_ => { });
        adapter.Show(View());
        fake.InvokeCallback(fake.TargetInstance, "togglePopover:");
        fake.Focus(adapter.RefreshButtonHandle);
        fake.InvokeCallback(fake.TargetInstance, "popoverDidClose:");

        // Act
        fake.InvokeCallback(fake.TargetInstance, "togglePopover:");

        // Assert
        Assert.Equal(adapter.OpenButtonHandle, fake.FirstResponders[^1]);
        Assert.False(fake.BoolValues[(adapter.OpenRingHandle, "setHidden:")]);
    }

    // Test kind: collaboration test.
    [Fact]
    public void NarrowScreenUses320WidthAndTwoByTwoStatCards()
    {
        // Arrange
        var fake = new FakeObjc { ScreenFrame = new MacRect(0, 0, 320, 900) };

        // Act
        (fake, _) = OpenPopover(fake, [], View());

        // Assert
        Assert.Equal(320, fake.ContentSize!.Value.Width);
        IntPtr[] cards =
        [
            ParentOfLabel(fake, "Ready"),
            ParentOfLabel(fake, "In progress"),
            ParentOfLabel(fake, "Review"),
            ParentOfLabel(fake, "Blocked"),
        ];
        Assert.Equal(2, cards.Select(card => fake.Frames[card].X).Distinct().Count());
        Assert.Equal(2, cards.Select(card => fake.Frames[card].Y).Distinct().Count());
        Assert.All(cards, card => Assert.Equal(140, fake.Frames[card].Width));
        IntPtr inProgress = fake.LabelTextByView.Single(pair => pair.Value == "In progress").Key;
        Assert.Equal(109, fake.Frames[inProgress].Width);
        Assert.Equal(18, fake.Frames[inProgress].Height);
    }

    // Test kind: collaboration test.
    [Fact]
    public void NarrowLoadingStateUsesTwoByTwoSkeletons()
    {
        // Arrange
        var fake = new FakeObjc { ScreenFrame = new MacRect(0, 0, 320, 900) };
        BoardStatusItemView loading = View(
            state: BoardStatusItemState.Loading,
            glyph: BoardStatusGlyph.Spinner,
            statusLabel: "Loading",
            accessibleLabel: "Fleet status: Loading board snapshot. Opens Fleet popover.",
            updatedLabel: "Reading board…",
            counts: null,
            detail: "Reading the latest board snapshot…",
            refreshEnabled: false,
            refreshBusy: true,
            includeCounts: false);

        // Act
        (fake, _) = OpenPopover(fake, [], loading);

        // Assert
        IntPtr root = RootOf(fake);
        IntPtr[] skeletons = fake.Subviews[root]
            .Where(view => Math.Abs(fake.Frames[view].Height - 56) < 0.01)
            .ToArray();
        Assert.Equal(4, skeletons.Length);
        Assert.All(skeletons, skeleton => Assert.Equal(140, fake.Frames[skeleton].Width));
        Assert.Equal(2, skeletons.Select(skeleton => fake.Frames[skeleton].X).Distinct().Count());
        Assert.Equal(2, skeletons.Select(skeleton => fake.Frames[skeleton].Y).Distinct().Count());
    }

    // Test kind: collaboration test.
    [Fact]
    public void BackgroundUpdateUsesLastFocusedButtonWhenResponderMovedElsewhere()
    {
        // Arrange
        var fake = new FakeObjc();
        using MacStatusItemAdapter adapter = Adapter(fake, true);
        _ = adapter.TryInstall(_ => { });
        adapter.Show(View());
        fake.InvokeCallback(fake.TargetInstance, "togglePopover:");
        fake.Focus(adapter.RefreshButtonHandle);
        fake.Focus(fake.StatusButton);

        // Act
        adapter.Show(View(
            state: BoardStatusItemState.Paused,
            glyph: BoardStatusGlyph.TwoBars,
            statusLabel: "Paused",
            accessibleLabel: "Fleet status: Paused. Opens Fleet popover."));

        // Assert
        Assert.Equal(adapter.RefreshButtonHandle, fake.FirstResponders[^1]);
    }

    // Test kind: collaboration test.
    [Fact]
    public void ScreenNarrowerThan900PointsUses320Width()
    {
        // Arrange
        var fake = new FakeObjc { ScreenFrame = new MacRect(0, 0, 800, 600) };

        // Act
        (fake, _) = OpenPopover(fake, [], View());

        // Assert
        Assert.Equal(320, fake.ContentSize!.Value.Width);
    }

    // Test kind: collaboration test.
    [Fact]
    public void ScreenAt900PointsKeeps360Width()
    {
        // Arrange
        var fake = new FakeObjc { ScreenFrame = new MacRect(0, 0, 900, 900) };

        // Act
        (fake, _) = OpenPopover(fake, [], View());

        // Assert
        Assert.Equal(360, fake.ContentSize!.Value.Width);
    }

    // Test kind: collaboration test.
    [Fact]
    public void ZeroWidthScreenFallsBackToDefaultPopoverWidth()
    {
        // Arrange
        var fake = new FakeObjc { ScreenFrame = new MacRect(0, 0, 0, 900) };

        // Act
        (fake, _) = OpenPopover(fake, [], View());

        // Assert
        Assert.Equal(360, fake.ContentSize!.Value.Width);
    }

    // Test kind: collaboration test.
    [Fact]
    public void HoveringThePrimaryButtonAppliesAccentHoverInDarkAppearance()
    {
        // Arrange
        var fake = new FakeObjc { AppearanceName = "NSAppearanceNameDarkAqua" };
        (fake, _) = OpenPopover(fake, [], View());
        IntPtr open = fake.ButtonByAction("openBoardAction:");

        // Act
        fake.InvokeMouseEntered(open);

        // Assert
        IntPtr layer = fake.ObjectValue(open, "layer");
        Assert.Equal((0, 82, 189), fake.Rgb255(layer, "setBackgroundColor:"));
        Assert.Equal((0, 82, 189), fake.Rgb255(layer, "setBorderColor:"));
        Assert.Equal((252, 252, 252), fake.Color255(fake.LabelColor(open)));
    }

    // Test kind: collaboration test.
    [Fact]
    public void HoveringTheSecondaryButtonUsesHoverSurfaceAndStrongBorder()
    {
        // Arrange
        var fake = new FakeObjc();
        (fake, _) = OpenPopover(fake, [], View());
        IntPtr refresh = fake.ButtonByAction("refreshAction:");

        // Act
        fake.InvokeMouseEntered(refresh);

        // Assert
        IntPtr layer = fake.ObjectValue(refresh, "layer");
        Assert.Equal((234, 239, 245), fake.Rgb255(layer, "setBackgroundColor:"));
        Assert.Equal((72, 86, 106), fake.Rgb255(layer, "setBorderColor:"));
        Assert.Equal((18, 27, 40), fake.Color255(fake.LabelColor(refresh)));
    }

    // Test kind: collaboration test.
    [Fact]
    public void LeavingAButtonRestoresItsNormalAppearance()
    {
        // Arrange
        var fake = new FakeObjc();
        (fake, _) = OpenPopover(fake, [], View());
        IntPtr refresh = fake.ButtonByAction("refreshAction:");
        fake.InvokeMouseEntered(refresh);

        // Act
        fake.InvokeMouseExited(refresh);

        // Assert
        IntPtr layer = fake.ObjectValue(refresh, "layer");
        Assert.Equal((255, 255, 255), fake.Rgb255(layer, "setBackgroundColor:"));
        Assert.Equal((111, 124, 140), fake.Rgb255(layer, "setBorderColor:"));
    }

    // Test kind: collaboration test.
    [Fact]
    public void PressingThePrimaryButtonShowsActiveColorsDuringTrackingAndRestoresAfterward()
    {
        // Arrange
        var fake = new FakeObjc();
        (fake, _) = OpenPopover(fake, [], View());
        IntPtr open = fake.ButtonByAction("openBoardAction:");

        // Act
        fake.InvokeMouseDown(open);

        // Assert
        (IntPtr Button, string Selector, IntPtr Background, IntPtr Border) press = Assert.Single(fake.SuperPresses);
        Assert.Equal(open, press.Button);
        Assert.Equal("mouseDown:", press.Selector);
        Assert.Equal((227, 235, 255), fake.Color255(press.Background));
        Assert.Equal((0, 91, 210), fake.Color255(press.Border));
        IntPtr layer = fake.ObjectValue(open, "layer");
        Assert.Equal((0, 91, 210), fake.Rgb255(layer, "setBackgroundColor:"));
        Assert.Equal((0, 91, 210), fake.Rgb255(layer, "setBorderColor:"));
    }

    // Test kind: collaboration test.
    [Fact]
    public void RebuildingThePopoverDuringMouseDownRetainsTheButtonAndSkipsRestylingIt()
    {
        // Arrange
        var fake = new FakeObjc();
        using MacStatusItemAdapter adapter = Adapter(fake, true);
        _ = adapter.TryInstall(_ => { });
        adapter.Show(View());
        fake.InvokeCallback(fake.TargetInstance, "togglePopover:");
        IntPtr oldRefresh = fake.ButtonByAction("refreshAction:");
        IntPtr oldLayer = fake.ObjectValue(oldRefresh, "layer");
        fake.SuperMouseDown = () => adapter.Show(View(
            state: BoardStatusItemState.Paused,
            glyph: BoardStatusGlyph.TwoBars,
            statusLabel: "Paused",
            accessibleLabel: "Fleet status: Paused. Opens Fleet popover."));

        // Act
        fake.InvokeMouseDown(oldRefresh);

        // Assert
        (IntPtr Button, string Selector, IntPtr Background, IntPtr Border) press = Assert.Single(fake.SuperPresses);
        Assert.Equal(oldRefresh, press.Button);
        Assert.NotEqual(oldRefresh, adapter.RefreshButtonHandle);
        Assert.Equal(press.Background, fake.ObjectValue(oldLayer, "setBackgroundColor:"));
        Assert.Equal(press.Border, fake.ObjectValue(oldLayer, "setBorderColor:"));
        Assert.Contains(oldRefresh, fake.Retained);
        Assert.Contains(oldRefresh, fake.Released);
    }

    // Test kind: collaboration test.
    [Fact]
    public void PrimaryButtonIconDrawsThreeBars()
    {
        // Arrange
        var fake = new FakeObjc();
        (fake, _) = OpenPopover(fake, [], View());
        IntPtr open = fake.ButtonByAction("openBoardAction:");
        IntPtr icon = fake.Subviews[open].Single(fake.DrawViews.Contains);
        int before = fake.FilledPaths.Count;

        // Act
        fake.InvokeRectCallback(icon, "drawRect:", new MacRect(0, 0, 16, 16));

        // Assert
        Assert.Equal(before + 3, fake.FilledPaths.Count);
    }

    // Test kind: collaboration test.
    [Fact]
    public void SecondaryButtonIconDrawsARefreshArcAndArrow()
    {
        // Arrange
        var fake = new FakeObjc();
        (fake, _) = OpenPopover(fake, [], View());
        IntPtr refresh = fake.ButtonByAction("refreshAction:");
        IntPtr icon = fake.Subviews[refresh].Single(fake.DrawViews.Contains);
        int before = fake.StrokedPaths.Count;

        // Act
        fake.InvokeRectCallback(icon, "drawRect:", new MacRect(0, 0, 16, 16));

        // Assert
        Assert.Equal(before + 2, fake.StrokedPaths.Count);
    }

    // Test kind: collaboration test.
    [Fact]
    public void EmptyStateUsesADashedRoundedBorder()
    {
        // Arrange
        var fake = new FakeObjc();
        BoardStatusItemView empty = View(
            state: BoardStatusItemState.Empty,
            glyph: BoardStatusGlyph.HollowRing,
            accessibleLabel: "Fleet status: Empty board. Opens Fleet popover.",
            counts: new BoardStatusCounts(0, 0, 0, 0),
            detail: "Fleet loop not paused · 0 tasks",
            noticeTitle: "No tasks yet",
            noticeText: "This workspace has no tasks on its board. Open the board to see the empty workspace.");
        (fake, _) = OpenPopover(fake, [], empty);
        IntPtr dashed = fake.DrawViews[0];
        (IntPtr Path, double[] Pattern, double Phase) dash = fake.LineDashCalls[0];

        // Act
        fake.InvokeRectCallback(dashed, "drawRect:", new MacRect(0, 0, 328, 118));

        // Assert
        Assert.Single(fake.LineDashCalls);
        Assert.Equal([4, 3], dash.Pattern);
        Assert.Equal(0, dash.Phase);
        Assert.Contains(dash.Path, fake.StrokedPaths);
        Assert.Equal(1, fake.LineWidths[dash.Path]);
    }

    // Test kind: collaboration test.
    [Fact]
    public void LoadingMarkUsesTheHoverPlaceholderFill()
    {
        // Arrange
        var fake = new FakeObjc();
        BoardStatusItemView loading = View(
            state: BoardStatusItemState.Loading,
            glyph: BoardStatusGlyph.Spinner,
            statusLabel: "Loading",
            accessibleLabel: "Fleet status: Loading board snapshot. Opens Fleet popover.",
            updatedLabel: "Reading board…",
            counts: null,
            detail: "Reading the latest board snapshot…",
            refreshEnabled: false,
            refreshBusy: true,
            includeCounts: false);

        // Act
        (fake, _) = OpenPopover(fake, [], loading);

        // Assert
        IntPtr root = RootOf(fake);
        IntPtr mark = fake.Subviews[root].Single(
            view => Math.Abs(fake.Frames[view].Width - 32) < 0.01 &&
                Math.Abs(fake.Frames[view].Height - 32) < 0.01);
        IntPtr layer = fake.ObjectValue(mark, "layer");
        Assert.Equal((234, 239, 245), fake.Rgb255(layer, "setBackgroundColor:"));
    }

    // Test kind: collaboration test.
    [Fact]
    public void DrawCallbackForARemovedViewIsIgnored()
    {
        // Arrange
        var fake = new FakeObjc();
        MacStatusItemAdapter adapter = Adapter(fake, true);
        _ = adapter.TryInstall(_ => { });
        adapter.Show(View());
        fake.InvokeCallback(fake.TargetInstance, "togglePopover:");
        IntPtr icon = fake.DrawViews[0];
        DisposePort(adapter);

        // Act
        Exception? failure = Record.Exception(
            () => fake.InvokeRectCallback(icon, "drawRect:", new MacRect(0, 0, 16, 16)));

        // Assert
        Assert.Null(failure);
    }

    // Test kind: collaboration test.
    [Fact]
    public void RingHandlesAreZeroBeforeThePopoverIsBuilt()
    {
        // Arrange
        var fake = new FakeObjc();
        using MacStatusItemAdapter adapter = Adapter(fake, true);
        _ = adapter.TryInstall(_ => { });
        adapter.Show(View());

        // Act
        IntPtr openRing = adapter.OpenRingHandle;
        IntPtr refreshRing = adapter.RefreshRingHandle;

        // Assert
        Assert.Equal(IntPtr.Zero, openRing);
        Assert.Equal(IntPtr.Zero, refreshRing);
    }

    // Test kind: collaboration test.
    [Fact]
    public void BackgroundUpdateToNoFleetFallsBackToOpenBoardWhenRefreshIsRemoved()
    {
        // Arrange
        var fake = new FakeObjc();
        using MacStatusItemAdapter adapter = Adapter(fake, true);
        _ = adapter.TryInstall(_ => { });
        adapter.Show(View());
        fake.InvokeCallback(fake.TargetInstance, "togglePopover:");
        fake.Focus(adapter.RefreshButtonHandle);
        BoardStatusItemView noFleet = View(
            state: BoardStatusItemState.NoFleetOpen,
            glyph: BoardStatusGlyph.Dot,
            statusLabel: "No Fleet open",
            accessibleLabel: "Fleet status: No Fleet open. Opens Fleet popover.",
            updatedLabel: "First launch",
            counts: null,
            detail: "Status appears here after a workspace is open.",
            noticeTitle: "No Fleet open yet",
            noticeText: "Restoring a Fleet, opening a workspace folder, and importing an archive are not available yet.",
            refreshEnabled: false,
            includeCounts: false);

        // Act
        adapter.Show(noFleet);

        // Assert
        Assert.Equal(adapter.OpenButtonHandle, fake.FirstResponders[^1]);
        Assert.Equal(IntPtr.Zero, adapter.RefreshButtonHandle);
        Assert.Equal(IntPtr.Zero, adapter.RefreshRingHandle);
    }

    // Test kind: collaboration test.
    [Fact]
    public void MouseDownOnAnUnknownButtonForwardsToTheSuperclass()
    {
        // Arrange
        var fake = new FakeObjc();
        _ = OpenPopover(fake, [], View());
        Delegate callback = fake.Methods[(fake.ButtonClass, fake.SelectorId("mouseDown:"))];

        // Act
        _ = callback.DynamicInvoke(IntPtr.Zero, fake.SelectorId("mouseDown:"), IntPtr.Zero);

        // Assert
        (IntPtr Button, string Selector, IntPtr Background, IntPtr Border) press = Assert.Single(fake.SuperPresses);
        Assert.Equal(IntPtr.Zero, press.Button);
        Assert.Equal("mouseDown:", press.Selector);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void SystemPlatformReportsTheCurrentOperatingSystem()
    {
        // Arrange
        var platform = new SystemMacStatusPlatform();

        // Act
        bool isMacOS = platform.IsMacOS;

        // Assert
        Assert.Equal(OperatingSystem.IsMacOS(), isMacOS);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void DefaultObjcApiProvidesNativeDelegatesAndFunctionPointerConversion()
    {
        // Arrange
        MacObjcApi api = MacObjcApi.Platform();
        Action callback = static () => { };

        // Act
        IntPtr pointer = api.GetFunctionPointer(callback);

        // Assert
        Assert.NotEqual(IntPtr.Zero, pointer);
        Assert.NotNull(api.GetClass);
        Assert.NotNull(api.Selector);
        Assert.NotNull(api.AutoreleasePoolPush);
        Assert.NotNull(api.RetainCgColor);
        Assert.NotNull(api.ReleaseCgColor);
        Assert.NotNull(api.SendPtrSize);
        Assert.NotNull(api.SendPtrRectDoubleDouble);
        Assert.NotNull(api.SendPtrDoubleDouble);
        Assert.NotNull(api.SendPtr4Double);
        Assert.NotNull(api.SendBoolPtr);
        Assert.NotNull(api.SendBool0);
        Assert.NotNull(api.SendRect0);
        GC.KeepAlive(callback);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void RectReturningObjectiveCMessageSendUsesStretOnIntelX64AndPlainSendOnArm()
    {
        // Act
        MacObjcApi.SendRect0Delegate intel = MacObjcApi.SelectSendRect0(isIntelX64: true);
        MacObjcApi.SendRect0Delegate arm = MacObjcApi.SelectSendRect0(isIntelX64: false);

        // Assert
        Assert.Equal("SendRect0Native", arm.Method.Name);
        Assert.Contains("Stret", intel.Method.Name, StringComparison.Ordinal);
        MethodInfo armMethod = typeof(MacObjcApi).GetMethod(
            arm.Method.Name,
            BindingFlags.NonPublic | BindingFlags.Static)!;
        MethodInfo intelMethod = typeof(MacObjcApi).GetMethod(
            intel.Method.Name,
            BindingFlags.NonPublic | BindingFlags.Static)!;
        Assert.Equal("objc_msgSend", armMethod.GetCustomAttribute<DllImportAttribute>()!.EntryPoint);
        Assert.Equal("objc_msgSend_stret", intelMethod.GetCustomAttribute<DllImportAttribute>()!.EntryPoint);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void CreateDefaultReturnsAnUninstalledAdapterThatCanBeDisposed()
    {
        // Arrange
        MacStatusItemAdapter port = MacStatusItemAdapter.CreateDefault();

        // Act
        DisposePort(port);

        // Assert
        Assert.False(port.IsInstalled);
    }


    // Test kind: state-based unit/microtest.
    [Fact]
    public void AppKitContractTestsUseAMacOSRequiringVmFactAttribute()
    {
        // Arrange
        MethodInfo[] methods = typeof(MacStatusItemAdapterTests).GetMethods()
            .Where(method => method.Name.StartsWith("RealAppKit", StringComparison.Ordinal))
            .ToArray();

        // Act
        string?[] attributeNames = methods
            .Select(method => method.GetCustomAttribute<FactAttribute>()?.GetType().Name)
            .ToArray();

        // Assert
        Assert.NotEmpty(methods);
        Assert.All(attributeNames, name => Assert.Equal("MacVmFactAttribute", name));
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void MacVmFactSkipsWithoutVmIsolation()
    {
        // Act
        var attribute = new MacVmFactAttribute(isMacOS: true, isVmGuest: false);

        // Assert
        Assert.NotNull(attribute.Skip);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void MacVmFactSkipsOffMacOS()
    {
        // Act
        var attribute = new MacVmFactAttribute(isMacOS: false, isVmGuest: true);

        // Assert
        Assert.NotNull(attribute.Skip);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void MacVmFactRunsInsideMacVm()
    {
        // Act
        var attribute = new MacVmFactAttribute(isMacOS: true, isVmGuest: true);

        // Assert
        Assert.Null(attribute.Skip);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void VmFactSkipsWithoutVmIsolation()
    {
        // Act
        var attribute = new VmFactAttribute(isVmGuest: false);

        // Assert
        Assert.NotNull(attribute.Skip);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void VmFactRunsInsideTheVm()
    {
        // Act
        var attribute = new VmFactAttribute(isVmGuest: true);

        // Assert
        Assert.Null(attribute.Skip);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void ShippedBoardAppLaunchTestUsesVmFact()
    {
        // Arrange
        MethodInfo method = typeof(ShippedBoardAppInteractionTests).GetMethod(
            nameof(ShippedBoardAppInteractionTests.ShippedBoardAppLaunchesWithPlatformStatusAndReadyOutput))!;

        // Act
        FactAttribute attribute = method.GetCustomAttribute<FactAttribute>()!;

        // Assert
        Assert.Equal("VmFactAttribute", attribute.GetType().Name);
    }

    private static readonly object ContractHelperLock = new();
    private static string? contractHelperPath;

    // Test kind: real external-boundary contract test (macOS VM only).
    [MacVmFact]
    public void RealAppKitContractStatusItemShowPresentsTemplateImageAndAccessibleLabel()
    {
        // Arrange
        string appDirectory = ShippedAppDirectory();
        string helper = EnsureContractHelper(appDirectory);

        // Act
        ProcessResult run = RunContractHelper(appDirectory, helper, "status-item");

        // Assert
        AssertContract(run, "status-item");
    }

    // Test kind: real external-boundary contract test (macOS VM only).
    [MacVmFact]
    public void RealAppKitContractStatusClickOpensPopoverWithAccessibleControlsAndOpenBoardFocus()
    {
        // Arrange
        string appDirectory = ShippedAppDirectory();
        string helper = EnsureContractHelper(appDirectory);

        // Act
        ProcessResult run = RunContractHelper(appDirectory, helper, "click-opens-focused");

        // Assert
        AssertContract(run, "click-opens-focused");
    }

    // Test kind: real external-boundary contract test (macOS VM only).
    [MacVmFact]
    public void RealAppKitContractKeyboardTabMovesFocusAndRingsToRefresh()
    {
        // Arrange
        string appDirectory = ShippedAppDirectory();
        string helper = EnsureContractHelper(appDirectory);

        // Act
        ProcessResult run = RunContractHelper(appDirectory, helper, "keyboard-tab");

        // Assert
        AssertContract(run, "keyboard-tab");
    }

    // Test kind: real external-boundary contract test (macOS VM only).
    [MacVmFact]
    public void RealAppKitContractKeyboardTabLoopsFocusBackToOpenBoard()
    {
        // Arrange
        string appDirectory = ShippedAppDirectory();
        string helper = EnsureContractHelper(appDirectory);

        // Act
        ProcessResult run = RunContractHelper(appDirectory, helper, "keyboard-loop");

        // Assert
        AssertContract(run, "keyboard-loop");
    }

    // Test kind: real external-boundary contract test (macOS VM only).
    [MacVmFact]
    public void RealAppKitContractBackgroundUpdatePreservesRefreshFocus()
    {
        // Arrange
        string appDirectory = ShippedAppDirectory();
        string helper = EnsureContractHelper(appDirectory);

        // Act
        ProcessResult run = RunContractHelper(appDirectory, helper, "background-focus");

        // Assert
        AssertContract(run, "background-focus");
    }

    // Test kind: real external-boundary contract test (macOS VM only).
    [MacVmFact]
    public void RealAppKitContractRefreshActionKeepsThePopoverOpen()
    {
        // Arrange
        string appDirectory = ShippedAppDirectory();
        string helper = EnsureContractHelper(appDirectory);

        // Act
        ProcessResult run = RunContractHelper(appDirectory, helper, "refresh-action");

        // Assert
        AssertContract(run, "refresh-action");
    }

    // Test kind: real external-boundary contract test (macOS VM only).
    [MacVmFact]
    public void RealAppKitContractOpenBoardActionClosesPopoverAndReturnsFocusToStatusItem()
    {
        // Arrange
        string appDirectory = ShippedAppDirectory();
        string helper = EnsureContractHelper(appDirectory);

        // Act
        ProcessResult run = RunContractHelper(appDirectory, helper, "open-action");

        // Assert
        AssertContract(run, "open-action");
    }

    // Test kind: real external-boundary contract test (macOS VM only).
    [MacVmFact]
    public void RealAppKitContractStatusClickReopensWithOpenBoardFocused()
    {
        // Arrange
        string appDirectory = ShippedAppDirectory();
        string helper = EnsureContractHelper(appDirectory);

        // Act
        ProcessResult run = RunContractHelper(appDirectory, helper, "reopen-focus");

        // Assert
        AssertContract(run, "reopen-focus");
    }

    // Test kind: real external-boundary contract test (macOS VM only).
    [MacVmFact]
    public void RealAppKitContractDisposeClosesOpenPopoverAndRemovesStatusItem()
    {
        // Arrange
        string appDirectory = ShippedAppDirectory();
        string helper = EnsureContractHelper(appDirectory);

        // Act
        ProcessResult run = RunContractHelper(appDirectory, helper, "dispose");

        // Assert
        AssertContract(run, "dispose");
    }

    private static string ShippedAppDirectory()
    {
        string appDirectory = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory,
            "..",
            "..",
            "..",
            "..",
            "BoardPrototype.Avalonia",
            "bin",
            "Release",
            "net11.0"));
        string shippedAssembly = Path.Combine(appDirectory, "BoardPrototype.dll");
        if (!File.Exists(shippedAssembly))
        {
            throw new InvalidOperationException("the shipped board assembly is missing: " + shippedAssembly);
        }

        return appDirectory;
    }

    private static string EnsureContractHelper(string appDirectory)
    {
        lock (ContractHelperLock)
        {
            if (contractHelperPath is not null)
            {
                return contractHelperPath;
            }

            string work = Path.Combine(Path.GetTempPath(), "board-appkit-contract-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(work);
            File.WriteAllText(
                Path.Combine(work, "AppKitContract.csproj"),
                AppKitContractProject(appDirectory));
            File.WriteAllText(Path.Combine(work, "Program.cs"), AppKitContractProgram);
            ProcessResult build = RunProcess(
                "dotnet",
                ["build", Path.Combine(work, "AppKitContract.csproj"), "-c", "Release", "--nologo", "-v", "q"],
                work);
            if (build.ExitCode != 0)
            {
                throw new InvalidOperationException("contract helper build failed: " + build.Output);
            }

            contractHelperPath = Path.Combine(work, "bin", "Release", "net11.0", "AppKitContract.dll");
            return contractHelperPath;
        }
    }

    private static ProcessResult RunContractHelper(string appDirectory, string helper, string scenario) =>
        RunProcess(
            "dotnet",
            [
                "exec",
                "--runtimeconfig",
                Path.Combine(appDirectory, "BoardPrototype.runtimeconfig.json"),
                "--depsfile",
                Path.Combine(appDirectory, "BoardPrototype.deps.json"),
                helper,
                appDirectory,
                scenario,
            ],
            appDirectory);

    private static void AssertContract(ProcessResult run, string scenario)
    {
        Assert.True(run.ExitCode == 0, run.Output);
        Assert.Contains("REAL_APPKIT_CONTRACT_OK " + scenario, run.Output, StringComparison.Ordinal);
    }

    // Test kind: real external-boundary contract test (macOS VM only).
    [MacVmFact]
    public void RealAppKitCaptureHarnessWritesMenuBarScreenshots()
    {
        // Arrange
        string captureDirectory = Environment.GetEnvironmentVariable("OC_FLEET_CAPTURE_DIR")
            ?? throw new InvalidOperationException("OC_FLEET_CAPTURE_DIR is required for the menu bar capture harness");
        Directory.CreateDirectory(captureDirectory);
        string appDirectory = ShippedAppDirectory();
        string harnessSource = FindCaptureHarnessSource();
        string work = Path.Combine(Path.GetTempPath(), "board-appkit-capture-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            File.WriteAllText(
                Path.Combine(work, "AppKitCapture.csproj"),
                CaptureHarnessProject());
            File.WriteAllText(Path.Combine(work, "Program.cs"), File.ReadAllText(harnessSource));
            ProcessResult build = RunProcess(
                "dotnet",
                ["build", Path.Combine(work, "AppKitCapture.csproj"), "-c", "Release", "--nologo", "-v", "q"],
                work, 180000);

            // Act
            ProcessResult run = build.ExitCode == 0
                ? RunProcess(
                    "dotnet",
                    [
                        "exec",
                        "--runtimeconfig",
                        Path.Combine(appDirectory, "BoardPrototype.runtimeconfig.json"),
                        "--depsfile",
                        Path.Combine(appDirectory, "BoardPrototype.deps.json"),
                        Path.Combine(work, "bin", "Release", "net11.0", "AppKitCapture.dll"),
                        appDirectory,
                        captureDirectory,
                    ],
                    appDirectory, 180000)
                : build;

            // Assert
            Assert.True(build.ExitCode == 0, build.Output);
            Assert.True(run.ExitCode == 0, run.Output);
            Assert.Contains("CAPTURE_OK", run.Output, StringComparison.Ordinal);
            string[] expected =
            [
                "after-popover-running.png",
                "after-menubar-running.png",
                "after-keyboard-focus-refresh.png",
                "after-menubar-focus.png",
                "after-popover-running-dark.png",
                "after-popover-running-narrow.png",
                "after-menubar-running-narrow.png",
                "after-popover-paused.png",
                "after-menubar-paused.png",
                "after-popover-paused-scheduled.png",
                "after-popover-empty.png",
                "after-menubar-empty.png",
                "after-popover-loading.png",
                "after-menubar-loading.png",
                "after-popover-read-error.png",
                "after-menubar-read-error.png",
                "after-popover-error-no-snapshot.png",
                "after-window-welcome.png",
                "after-popover-restored.png",
                "after-menubar-restored.png",
                "capture-metadata.json",
            ];
            Assert.All(expected, name =>
            {
                string path = Path.Combine(captureDirectory, name);
                Assert.True(File.Exists(path), "missing capture " + name);
                if (name.EndsWith(".png", StringComparison.Ordinal))
                {
                    byte[] header = File.ReadAllBytes(path)[..4];
                    Assert.Equal([0x89, 0x50, 0x4E, 0x47], header);
                }
            });
            string metadata = File.ReadAllText(Path.Combine(captureDirectory, "capture-metadata.json"));
            Assert.Contains("\"harness\": \"RealBoardPrototypeAppCapture\"", metadata, StringComparison.Ordinal);
            Assert.Contains("\"commit\":", metadata, StringComparison.Ordinal);
            Assert.Contains("\"tree\":", metadata, StringComparison.Ordinal);
            string? runId = Environment.GetEnvironmentVariable("OC_FLEET_UI_ISOLATION_RUN");
            if (!string.IsNullOrEmpty(runId))
            {
                Assert.Contains(runId, metadata, StringComparison.Ordinal);
            }
        }
        finally
        {
            try
            {
                Directory.Delete(work, recursive: true);
            }
            catch (IOException)
            {
                // A leftover temporary helper directory is harmless.
            }
            catch (UnauthorizedAccessException)
            {
                // A leftover temporary helper directory is harmless.
            }
        }
    }

    private static string CaptureHarnessProject() =>
        """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <OutputType>Exe</OutputType>
            <TargetFramework>net11.0</TargetFramework>
            <Nullable>enable</Nullable>
            <ImplicitUsings>enable</ImplicitUsings>
          </PropertyGroup>
        </Project>
        """;

    private static string FindCaptureHarnessSource()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null)
        {
            string candidate = Path.Combine(
                directory.FullName,
                "apps",
                "board-prototype",
                "scripts",
                "AppKitCaptureHarness.cs");
            if (File.Exists(candidate))
            {
                return candidate;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException("menu bar capture harness source was not found");
    }

    private static string AppKitContractProject(string appDirectory) =>
        $$"""
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <OutputType>Exe</OutputType>
            <TargetFramework>net11.0</TargetFramework>
            <Nullable>enable</Nullable>
            <ImplicitUsings>enable</ImplicitUsings>
          </PropertyGroup>
          <ItemGroup>
            <Reference Include="BoardPrototype.Core">
              <HintPath>{{appDirectory}}/BoardPrototype.Core.dll</HintPath>
            </Reference>
          </ItemGroup>
        </Project>
        """;

    private static ProcessResult RunProcess(string fileName, IReadOnlyList<string> arguments, string workingDirectory, int timeoutMs = 60000)
    {
        var start = new ProcessStartInfo(fileName)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start) ?? throw new InvalidOperationException("process failed to start");
        Task<string> stdout = process.StandardOutput.ReadToEndAsync();
        Task<string> stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(timeoutMs))
        {
            process.Kill(entireProcessTree: true);
            process.WaitForExit();
            Task.WaitAll(stdout, stderr);
            return new ProcessResult(-1, "process timed out: " + stdout.Result + stderr.Result);
        }

        Task.WaitAll(stdout, stderr);
        return new ProcessResult(process.ExitCode, stdout.Result + stderr.Result);
    }

    private readonly record struct ProcessResult(int ExitCode, string Output);

    private const string AppKitContractProgram =
        """
        using System.Reflection;
        using System.Runtime.InteropServices;
        using System.Runtime.Loader;
        using BoardPrototype.Core;

        internal static class Program
        {
            [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "dlopen", CallingConvention = CallingConvention.Cdecl)]
            private static extern IntPtr DlOpen([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int mode);

            [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_getClass", CallingConvention = CallingConvention.Cdecl)]
            private static extern IntPtr GetClass([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

            [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "sel_registerName", CallingConvention = CallingConvention.Cdecl)]
            private static extern IntPtr Selector([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

            [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend", CallingConvention = CallingConvention.Cdecl)]
            private static extern IntPtr SendPtr0(IntPtr receiver, IntPtr selector);

            [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend", CallingConvention = CallingConvention.Cdecl)]
            private static extern IntPtr SendPtrDouble(IntPtr receiver, IntPtr selector, double value);

            [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend", CallingConvention = CallingConvention.Cdecl)]
            private static extern void SendVoid0(IntPtr receiver, IntPtr selector);

            [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend", CallingConvention = CallingConvention.Cdecl)]
            private static extern void SendVoid1(IntPtr receiver, IntPtr selector, IntPtr argument);

            [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend", CallingConvention = CallingConvention.Cdecl)]
            private static extern void SendVoidBool(IntPtr receiver, IntPtr selector, byte value);

            [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend", CallingConvention = CallingConvention.Cdecl)]
            private static extern void SendVoidLong(IntPtr receiver, IntPtr selector, nint value);

            [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend", CallingConvention = CallingConvention.Cdecl)]
            private static extern byte SendBool0(IntPtr receiver, IntPtr selector);

            private static int Main(string[] args)
            {
                try
                {
                    Contract contract = Contract.Create(args[0]);
                    Run(contract, args[1]);
                    Console.WriteLine("REAL_APPKIT_CONTRACT_OK " + args[1]);
                    return 0;
                }
                catch (Exception exception)
                {
                    Console.Error.WriteLine(exception);
                    return 1;
                }
            }

            private static void Run(Contract contract, string scenario)
            {
                switch (scenario)
                {
                    case "status-item":
                        contract.Show(contract.RunningView);
                        IntPtr button = contract.StatusButton;
                        IntPtr image = SendPtr0(button, Selector("image"));
                        Require(image != IntPtr.Zero, "status image");
                        Require(SendBool0(image, Selector("isTemplate")) != 0, "template image");
                        Require(
                            ReadString(SendPtr0(button, Selector("accessibilityLabel"))) ==
                                contract.RunningView.AccessibleLabel,
                            "status accessibility label");
                        Require(contract.Popover == IntPtr.Zero, "popover not created before click");
                        return;
                    case "click-opens-focused":
                        contract.Show(contract.RunningView);
                        contract.ClickStatus();
                        IntPtr popover = contract.Popover;
                        Handles opened = contract.Handles();
                        Require(popover != IntPtr.Zero && opened.Root != IntPtr.Zero &&
                            opened.Open != IntPtr.Zero && opened.Refresh != IntPtr.Zero,
                            "popover handles");
                        Require(SendBool0(popover, Selector("isShown")) != 0, "popover shown after click");
                        Require(
                            ReadString(SendPtr0(opened.Root, Selector("accessibilityLabel"))) ==
                                "Fleet status for Alder Workspace",
                            "root accessibility label");
                        Require(
                            ReadString(SendPtr0(opened.Open, Selector("accessibilityLabel"))) == "Open Board",
                            "open accessibility label");
                        Require(
                            ReadString(SendPtr0(opened.Refresh, Selector("accessibilityLabel"))) == "Refresh",
                            "refresh accessibility label");
                        Require(SendPtr0(opened.Root, Selector("nextKeyView")) == opened.Open, "root next key view");
                        Require(SendPtr0(opened.Open, Selector("nextKeyView")) == opened.Refresh, "open next key view");
                        Require(SendPtr0(opened.Refresh, Selector("nextKeyView")) == opened.Open, "refresh next key view");
                        Require(SendPtr0(opened.Window, Selector("firstResponder")) == opened.Open, "focus starts on Open Board");
                        Require(SendBool0(opened.OpenRing, Selector("isHidden")) == 0, "open focus ring visible");
                        Require(SendBool0(opened.RefreshRing, Selector("isHidden")) != 0, "refresh focus ring hidden");
                        return;
                    case "keyboard-tab":
                        contract.Show(contract.RunningView);
                        contract.ClickStatus();
                        contract.SelectNext();
                        Handles tabbed = contract.Handles();
                        Require(SendPtr0(tabbed.Window, Selector("firstResponder")) == tabbed.Refresh, "tab moves focus to Refresh");
                        Require(SendBool0(tabbed.RefreshRing, Selector("isHidden")) == 0, "refresh focus ring visible");
                        Require(SendBool0(tabbed.OpenRing, Selector("isHidden")) != 0, "open focus ring hidden");
                        return;
                    case "keyboard-loop":
                        contract.Show(contract.RunningView);
                        contract.ClickStatus();
                        contract.SelectNext();
                        contract.SelectNext();
                        Handles looped = contract.Handles();
                        Require(SendPtr0(looped.Window, Selector("firstResponder")) == looped.Open, "tab loops focus to Open Board");
                        Require(SendBool0(looped.OpenRing, Selector("isHidden")) == 0, "open focus ring visible");
                        Require(SendBool0(looped.RefreshRing, Selector("isHidden")) != 0, "refresh focus ring hidden");
                        return;
                    case "background-focus":
                        contract.Show(contract.RunningView);
                        contract.ClickStatus();
                        contract.SelectNext();
                        Handles before = contract.Handles();
                        contract.Show(contract.RunningView with
                        {
                            State = BoardStatusItemState.Paused,
                            Glyph = BoardStatusGlyph.TwoBars,
                            AccessibleLabel = "Fleet status: Paused. Opens Fleet popover.",
                            StatusLabel = "Paused",
                            Detail = "Fleet loop paused by user. No ticks run while paused.",
                        });
                        Handles after = contract.Handles();
                        Require(after.Window != IntPtr.Zero && after.Refresh != before.Refresh, "content rebuilt");
                        Require(SendPtr0(after.Window, Selector("firstResponder")) == after.Refresh, "background update preserves refresh focus");
                        Require(SendBool0(after.RefreshRing, Selector("isHidden")) == 0, "preserved refresh ring visible");
                        return;
                    case "refresh-action":
                        contract.Show(contract.RunningView);
                        contract.ClickStatus();
                        Handles refresh = contract.Handles();
                        SendVoid1(refresh.Refresh, Selector("performClick:"), IntPtr.Zero);
                        Require(contract.Actions.Count == 1 && contract.Actions[0] == BoardStatusAction.Refresh, "refresh action");
                        Require(SendBool0(contract.Popover, Selector("isShown")) != 0, "refresh keeps popover open");
                        return;
                    case "open-action":
                        contract.Show(contract.RunningView);
                        contract.ClickStatus();
                        Handles open = contract.Handles();
                        SendVoid1(open.Open, Selector("performClick:"), IntPtr.Zero);
                        Pump(0.8);
                        Require(contract.Actions.Count == 1 && contract.Actions[0] == BoardStatusAction.OpenBoard, "open action");
                        Require(SendBool0(contract.Popover, Selector("isShown")) == 0, "open closes popover");
                        IntPtr statusWindow = SendPtr0(contract.StatusButton, Selector("window"));
                        Require(
                            statusWindow != IntPtr.Zero &&
                                SendPtr0(statusWindow, Selector("firstResponder")) == contract.StatusButton,
                            "focus returns to status item");
                        return;
                    case "reopen-focus":
                        contract.Show(contract.RunningView);
                        contract.ClickStatus();
                        Handles reopenedFrom = contract.Handles();
                        SendVoid1(reopenedFrom.Open, Selector("performClick:"), IntPtr.Zero);
                        Pump(0.8);
                        contract.ClickStatus();
                        Require(SendBool0(contract.Popover, Selector("isShown")) != 0, "popover reopens");
                        Handles reopened = contract.Handles();
                        Require(
                            reopened.Window != IntPtr.Zero &&
                                SendPtr0(reopened.Window, Selector("firstResponder")) == reopened.Open,
                            "focus starts on Open Board after reopen");
                        return;
                    case "dispose":
                        contract.Show(contract.RunningView);
                        contract.ClickStatus();
                        contract.Adapter.Dispose();
                        Require(!contract.Adapter.IsInstalled, "dispose while popover open");
                        return;
                    default:
                        throw new InvalidOperationException("unknown scenario: " + scenario);
                }
            }

            private sealed class Contract
            {
                private Contract(Type adapterType, IStatusItemPort adapter, List<BoardStatusAction> actions)
                {
                    AdapterType = adapterType;
                    Adapter = adapter;
                    Actions = actions;
                }

                public Type AdapterType { get; }

                public IStatusItemPort Adapter { get; }

                public List<BoardStatusAction> Actions { get; }

                public BoardStatusItemView RunningView => new(
                    BoardStatusItemState.Running,
                    BoardStatusGlyph.FilledCircle,
                    "Fleet status: Running. 3 ready, 2 in progress, 2 review, 1 blocked. Opens Fleet popover.",
                    "Running",
                    "Alder Workspace",
                    "~/Fleets/alder",
                    "Updated 09:41",
                    new BoardStatusCounts(3, 2, 2, 1),
                    "Fleet loop not paused · 10 tasks",
                    null,
                    null,
                    "Refresh",
                    true,
                    false);

                public IntPtr StatusButton => Handle("StatusButtonHandle");

                public IntPtr Popover => Handle("PopoverHandle");

                public static Contract Create(string appDirectory)
                {
                    AssemblyLoadContext.Default.Resolving += (_, name) =>
                    {
                        string candidate = Path.Combine(appDirectory, name.Name + ".dll");
                        return File.Exists(candidate)
                            ? AssemblyLoadContext.Default.LoadFromAssemblyPath(candidate)
                            : null;
                    };
                    Assembly app = Assembly.LoadFrom(Path.Combine(appDirectory, "BoardPrototype.dll"));
                    Type adapterType = app.GetType("BoardPrototype.Desktop.MacStatusItemAdapter", throwOnError: true)!;
                    object adapterObject = adapterType
                        .GetMethod("CreateDefault", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!
                        .Invoke(null, null)!;
                    DlOpen("/System/Library/Frameworks/AppKit.framework/AppKit", 2);
                    IntPtr application = SendPtr0(GetClass("NSApplication"), Selector("sharedApplication"));
                    SendVoidLong(application, Selector("setActivationPolicy:"), 1);
                    SendVoid0(application, Selector("finishLaunching"));
                    SendVoidBool(application, Selector("activateIgnoringOtherApps:"), 1);
                    Pump(0.5);
                    var adapter = (IStatusItemPort)adapterObject;
                    List<BoardStatusAction> actions = [];
                    Require(adapter.TryInstall(actions.Add), "install");
                    return new Contract(adapterType, adapter, actions);
                }

                public void Show(BoardStatusItemView view)
                {
                    Adapter.Show(view);
                    Pump(0.2);
                }

                public void ClickStatus()
                {
                    SendVoid1(StatusButton, Selector("performClick:"), IntPtr.Zero);
                    Pump(0.4);
                }

                public void SelectNext()
                {
                    IntPtr window = Handles().Window;
                    SendVoid1(window, Selector("selectNextKeyView:"), IntPtr.Zero);
                    Pump(0.05);
                }

                public Handles Handles()
                {
                    IntPtr root = Handle("ContentViewHandle");
                    IntPtr open = Handle("OpenButtonHandle");
                    IntPtr refresh = Handle("RefreshButtonHandle");
                    return new Handles(
                        root,
                        root == IntPtr.Zero ? IntPtr.Zero : SendPtr0(root, Selector("window")),
                        open,
                        refresh,
                        Handle("OpenRingHandle"),
                        Handle("RefreshRingHandle"));
                }

                private IntPtr Handle(string property) =>
                    (IntPtr)AdapterType.GetProperty(property, BindingFlags.Instance | BindingFlags.NonPublic)!
                        .GetValue(Adapter)!;
            }

            private sealed record Handles(
                IntPtr Root,
                IntPtr Window,
                IntPtr Open,
                IntPtr Refresh,
                IntPtr OpenRing,
                IntPtr RefreshRing);

            private static string? ReadString(IntPtr nsString)
            {
                if (nsString == IntPtr.Zero)
                {
                    return null;
                }

                IntPtr utf8 = SendPtr0(nsString, Selector("UTF8String"));
                return utf8 == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(utf8);
            }

            private static void Pump(double seconds)
            {
                IntPtr runLoop = SendPtr0(GetClass("NSRunLoop"), Selector("currentRunLoop"));
                IntPtr date = SendPtrDouble(GetClass("NSDate"), Selector("dateWithTimeIntervalSinceNow:"), seconds);
                SendVoid1(runLoop, Selector("runUntilDate:"), date);
            }

            private static void Require(bool condition, string label)
            {
                if (!condition)
                {
                    throw new InvalidOperationException("contract failed: " + label);
                }
            }
        }
        """;

    private static double Contrast((int R, int G, int B) first, (int R, int G, int B) second)
    {
        double a = RelativeLuminance(first);
        double b = RelativeLuminance(second);
        double lighter = Math.Max(a, b);
        double darker = Math.Min(a, b);
        return (lighter + 0.05) / (darker + 0.05);
    }

    private static double RelativeLuminance((int R, int G, int B) color)
    {
        static double Channel(int value)
        {
            double c = value / 255.0;
            return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }

        return (0.2126 * Channel(color.R)) + (0.7152 * Channel(color.G)) + (0.0722 * Channel(color.B));
    }

    private static IntPtr RootOf(FakeObjc fake)
    {
        IntPtr popover = fake.Popovers[0];
        IntPtr controller = fake.ObjectValue(popover, "setContentViewController:");
        return fake.ObjectValue(controller, "setView:");
    }

    private static BoardStatusItemView ErrorView() => View(
        state: BoardStatusItemState.Error,
        glyph: BoardStatusGlyph.Exclamation,
        statusLabel: "Read error",
        accessibleLabel: "Fleet status: Board read failed. Opens Fleet popover.",
        updatedLabel: "Last good 09:41",
        detail: string.Empty,
        noticeTitle: "Board read failed",
        noticeText: "Showing the last good snapshot. The board file could not be read.",
        refreshLabel: "Retry");

    private static MacStatusItemAdapter Adapter(FakeObjc fake, bool isMacOS) =>
        new(new FakeStatusPlatform(isMacOS), fake.Api);

    private static void AssertImageInkInsideBounds(FakeObjc fake, double width, double height)
    {
        foreach ((_, (MacRect rect, _, _)) in fake.RoundedPaths)
        {
            AssertInside(rect, 0);
        }

        foreach ((IntPtr path, MacRect rect) in fake.OvalPaths)
        {
            double half = fake.LineWidths.TryGetValue(path, out double lineWidth) ? lineWidth / 2 : 0;
            AssertInside(rect, half);
        }

        void AssertInside(MacRect rect, double strokeHalf)
        {
            Assert.True(rect.X - strokeHalf >= 0, $"ink left {rect.X - strokeHalf}");
            Assert.True(rect.Y - strokeHalf >= 0, $"ink bottom {rect.Y - strokeHalf}");
            Assert.True(rect.X + rect.Width + strokeHalf <= width, $"ink right {rect.X + rect.Width + strokeHalf}");
            Assert.True(rect.Y + rect.Height + strokeHalf <= height, $"ink top {rect.Y + rect.Height + strokeHalf}");
        }
    }

    private static void DisposePort(MacStatusItemAdapter port) => port.Dispose();

    private static (FakeObjc Fake, MacStatusItemAdapter Adapter) OpenPopover(
        List<BoardStatusAction> actions,
        BoardStatusItemView view)
    {
        var fake = new FakeObjc();
        return OpenPopover(fake, actions, view);
    }

    private static (FakeObjc Fake, MacStatusItemAdapter Adapter) OpenPopover(
        FakeObjc fake,
        List<BoardStatusAction> actions,
        BoardStatusItemView view)
    {
        var adapter = Adapter(fake, true);
        _ = adapter.TryInstall(actions.Add);
        adapter.Show(view);
        fake.InvokeCallback(fake.TargetInstance, "togglePopover:");
        return (fake, adapter);
    }

    private static BoardStatusItemView View(
        BoardStatusItemState state = BoardStatusItemState.Running,
        BoardStatusGlyph glyph = BoardStatusGlyph.FilledCircle,
        string statusLabel = "Running",
        string accessibleLabel = "Fleet status: Running. 3 ready, 2 in progress, 2 review, 1 blocked. Opens Fleet popover.",
        string updatedLabel = "Updated just now",
        BoardStatusCounts? counts = null,
        string detail = "Fleet loop not paused · 10 tasks",
        string? noticeTitle = null,
        string? noticeText = null,
        string refreshLabel = "Refresh",
        bool refreshEnabled = true,
        bool refreshBusy = false,
        bool includeCounts = true) =>
        new(
            state,
            glyph,
            accessibleLabel,
            statusLabel,
            "Alder Workspace",
            "~/Fleets/alder",
            updatedLabel,
            includeCounts ? counts ?? new BoardStatusCounts(3, 2, 2, 1) : null,
            detail,
            noticeTitle,
            noticeText,
            refreshLabel,
            refreshEnabled,
            refreshBusy);
}
