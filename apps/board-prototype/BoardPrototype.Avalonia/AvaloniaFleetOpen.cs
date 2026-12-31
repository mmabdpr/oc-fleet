using System.Globalization;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using BoardPrototype.Core;
using OcFleet.Core;

namespace BoardPrototype.Desktop;

/// <summary>
/// Quantized design tokens for the board prototype. Spacing uses the 4/8/12/16/24/32/48/64
/// scale, type uses the 12/14/16/20/25/31 scale, radii use 4/8/12, targets are
/// 40px desktop / 44px touch, and colors are semantic OKLCH roles for dark and
/// light parity.
/// </summary>
internal static class AvaloniaDesign
{
    public const double Space4 = 4;
    public const double Space8 = 8;
    public const double Space12 = 12;
    public const double Space16 = 16;
    public const double Space24 = 24;
    public const double Space32 = 32;
    public const double Space48 = 48;
    public const double Space64 = 64;

    public const double Type12 = 12;
    public const double Type14 = 14;
    public const double Type16 = 16;
    public const double Type20 = 20;
    public const double Type25 = 25;
    public const double Type31 = 31;

    public const double Radius4 = 4;
    public const double Radius8 = 8;
    public const double Radius12 = 12;
    public const double TargetDesktop = 40;
    public const double TargetTouch = 44;
    public const double FocusRingWidth = 2;

    public static readonly FontFamily Mono = new("Menlo, Consolas, monospace");
}

internal sealed record AvaloniaThemeTokens(
    IBrush Canvas,
    IBrush Panel,
    IBrush Raised,
    IBrush Hover,
    IBrush Inset,
    IBrush BorderSubtle,
    IBrush BorderControl,
    IBrush BorderStrong,
    IBrush TextBase,
    IBrush TextWeak,
    IBrush TextMuted,
    IBrush TextInverse,
    IBrush Accent,
    IBrush AccentHover,
    IBrush AccentSoft,
    IBrush FocusRing,
    IBrush StatusInfo,
    IBrush StatusSuccess,
    IBrush StatusDanger,
    IBrush StatusWarn,
    IBrush StatusNeutral,
    IBrush StatusInfoBg,
    IBrush StatusSuccessBg,
    IBrush StatusDangerBg,
    IBrush StatusWarnBg,
    IBrush StatusOnFill,
    IBrush Scrim);

internal static class AvaloniaThemePalettes
{
    public static readonly AvaloniaThemeTokens Dark = new(
        Oklch(0.16, 0.02, 258),
        Oklch(0.20, 0.02, 258),
        Oklch(0.24, 0.022, 258),
        Oklch(0.28, 0.025, 258),
        Oklch(0.13, 0.018, 258),
        Oklch(0.36, 0.025, 258),
        Oklch(0.60, 0.04, 255),
        Oklch(0.72, 0.04, 250),
        Oklch(0.95, 0.01, 250),
        Oklch(0.80, 0.02, 252),
        Oklch(0.70, 0.025, 252),
        Oklch(0.99, 0, 0),
        Oklch(0.52, 0.20, 258),
        Oklch(0.47, 0.19, 258),
        Oklch(0.30, 0.06, 258),
        Oklch(0.78, 0.13, 245),
        Oklch(0.80, 0.12, 240),
        Oklch(0.82, 0.14, 150),
        Oklch(0.78, 0.15, 20),
        Oklch(0.85, 0.15, 85),
        Oklch(0.80, 0.02, 252),
        Oklch(0.28, 0.05, 240),
        Oklch(0.28, 0.05, 150),
        Oklch(0.28, 0.06, 20),
        Oklch(0.28, 0.05, 85),
        Oklch(0.13, 0.018, 258),
        Oklch(0.08, 0.015, 258));

    public static readonly AvaloniaThemeTokens Light = new(
        Oklch(0.97, 0.008, 250),
        Oklch(1, 0, 0),
        Oklch(1, 0, 0),
        Oklch(0.95, 0.01, 250),
        Oklch(0.95, 0.01, 250),
        Oklch(0.88, 0.015, 250),
        Oklch(0.58, 0.03, 255),
        Oklch(0.45, 0.03, 255),
        Oklch(0.22, 0.03, 258),
        Oklch(0.42, 0.03, 255),
        Oklch(0.50, 0.03, 255),
        Oklch(1, 0, 0),
        Oklch(0.50, 0.20, 258),
        Oklch(0.50, 0.20, 258),
        Oklch(0.94, 0.03, 255),
        Oklch(0.48, 0.19, 258),
        Oklch(0.48, 0.15, 250),
        Oklch(0.47, 0.12, 150),
        Oklch(0.47, 0.15, 25),
        Oklch(0.47, 0.11, 65),
        Oklch(0.42, 0.03, 255),
        Oklch(0.95, 0.025, 250),
        Oklch(0.95, 0.025, 150),
        Oklch(0.95, 0.02, 25),
        Oklch(0.95, 0.025, 85),
        Oklch(1, 0, 0),
        Oklch(0.22, 0.03, 258));

    public static IBrush Oklch(double lightness, double chroma, double hueDegrees)
    {
        double hue = hueDegrees * Math.PI / 180.0;
        double a = chroma * Math.Cos(hue);
        double b = chroma * Math.Sin(hue);
        double l = lightness + 0.3963377774 * a + 0.2158037573 * b;
        double m = lightness - 0.1055613458 * a - 0.0638541728 * b;
        double s = lightness - 0.0894841775 * a - 1.2914855480 * b;
        double l3 = l * l * l;
        double m3 = m * m * m;
        double s3 = s * s * s;
        double red = 4.0767416621 * l3 - 3.3077115913 * m3 + 0.2309699292 * s3;
        double green = -1.2684380046 * l3 + 2.6097574011 * m3 - 0.3413193965 * s3;
        double blue = -0.0041960863 * l3 - 0.7034186147 * m3 + 1.7076147010 * s3;
        return new SolidColorBrush(Color.FromRgb(ToSrgb(red), ToSrgb(green), ToSrgb(blue)));
    }

    private static byte ToSrgb(double linear)
    {
        double value = Math.Clamp(linear, 0, 1);
        double encoded = value <= 0.0031308
            ? 12.92 * value
            : (1.055 * Math.Pow(value, 1.0 / 2.4)) - 0.055;
        return (byte)Math.Round(Math.Clamp(encoded, 0, 1) * 255);
    }
}

/// <summary>Action callbacks wired by the Avalonia open/import host.</summary>
internal sealed record FleetOpenActions(
    Action ShowPreferences,
    Action RestoreLast,
    Action ChooseFolder,
    Action ChooseArchive,
    Action<string> OpenRecent,
    Action<string> RemoveRecent,
    Action<string> LocateRecent,
    Action Cancel,
    Action TryAgain,
    Action ChooseAnotherFolder,
    Action ChooseAnotherArchive,
    Action OpenReadOnly,
    Action ConfirmImport,
    Action ChangeDestination,
    Action RetryImport,
    Action OpenImported,
    Action Done,
    Action Back);

/// <summary>
/// Avalonia adapter for the open/import welcome and sheet screens. It maps the
/// framework-neutral FleetOpenView directly to controls and preserves all
/// status as text, glyph, and semantic color.
/// </summary>
internal static class AvaloniaFleetOpenAdapter
{
    public static Control BuildContent(FleetOpenView view, FleetOpenActions actions) =>
        BuildContent(view, actions, AvaloniaThemePalettes.Dark);

    internal static Control BuildContent(
        FleetOpenView view,
        FleetOpenActions actions,
        AvaloniaThemeTokens tokens)
    {
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(actions);
        ArgumentNullException.ThrowIfNull(tokens);

        var grid = new Grid
        {
            RowDefinitions = [with("Auto,*")],
            Background = tokens.Canvas,
        };
        Control titleBar = BuildTitleBar(view, actions, tokens);
        Control body = BuildBody(view, actions, tokens);
        grid.Children.Add(titleBar);
        grid.Children.Add(body);
        Grid.SetRow(body, 1);
        return grid;
    }

    private static Border BuildTitleBar(
        FleetOpenView view,
        FleetOpenActions actions,
        AvaloniaThemeTokens tokens)
    {
        var title = new TextBlock
        {
            Text = view.WindowTitle,
            FontSize = AvaloniaDesign.Type14,
            FontWeight = FontWeight.SemiBold,
            Foreground = tokens.TextWeak,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var preferences = MakeButton(
            "preferences",
            "Preferences…",
            FleetOpenButtonKind.Secondary,
            view.Page == FleetOpenPage.Welcome,
            false,
            actions.ShowPreferences,
            tokens);
        preferences.HorizontalAlignment = HorizontalAlignment.Right;
        var bar = new Grid
        {
            ColumnDefinitions = [with("*,Auto")],
            MinHeight = AvaloniaDesign.Space48,
            Background = tokens.Panel,
            Margin = new Thickness(0),
        };
        var border = new Border
        {
            Background = tokens.Panel,
            BorderBrush = tokens.BorderSubtle,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(AvaloniaDesign.Space16, AvaloniaDesign.Space4),
            Child = bar,
        };
        bar.Children.Add(title);
        bar.Children.Add(preferences);
        Grid.SetColumn(preferences, 1);
        return border;
    }

    private static Control BuildBody(
        FleetOpenView view,
        FleetOpenActions actions,
        AvaloniaThemeTokens tokens)
    {
        if (view.Page == FleetOpenPage.Welcome)
        {
            return BuildWelcome(view, actions, tokens);
        }

        if (view.Page == FleetOpenPage.Opening)
        {
            return BuildOpening(view, actions, tokens);
        }

        return BuildSheet(view, actions, tokens);
    }

    private static ScrollViewer BuildWelcome(
        FleetOpenView view,
        FleetOpenActions actions,
        AvaloniaThemeTokens tokens)
    {
        var stack = new StackPanel { Spacing = AvaloniaDesign.Space24 };
        stack.Children.Add(new StackPanel
        {
            Spacing = AvaloniaDesign.Space8,
            Children =
            {
                new TextBlock
                {
                    Text = view.Heading,
                    Tag = "welcome-heading",
                    FontSize = AvaloniaDesign.Type25,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = tokens.TextBase,
                    TextWrapping = TextWrapping.Wrap,
                },
                new TextBlock
                {
                    Text = view.Description,
                    FontSize = AvaloniaDesign.Type14,
                    Foreground = tokens.TextWeak,
                    TextWrapping = TextWrapping.Wrap,
                },
            },
        });
        stack.Children.Add(BuildRestoreCard(view, actions, tokens));
        stack.Children.Add(BuildChoiceGrid(view, actions, tokens));
        stack.Children.Add(BuildRecents(view, actions, tokens));
        return new ScrollViewer
        {
            Tag = "open-scroll",
            Content = new Border
            {
                Padding = new Thickness(AvaloniaDesign.Space24),
                Child = stack,
            },
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
    }

    private static Border BuildRestoreCard(
        FleetOpenView view,
        FleetOpenActions actions,
        AvaloniaThemeTokens tokens)
    {
        FleetOpenButtonView button = ButtonFor(view, "restore-last");
        var text = new StackPanel
        {
            Spacing = AvaloniaDesign.Space8,
            Children =
            {
                Eyebrow("Continue · Rank 1", tokens),
                new TextBlock
                {
                    Text = "Restore last Fleet",
                    FontSize = AvaloniaDesign.Type16,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = tokens.TextBase,
                },
                new TextBlock
                {
                    Text = view.Restore.IsEnabled
                        ? "Reopen the workspace you used most recently. Opening reads the board as-is and never upgrades its schema."
                        : view.Restore.DisabledReason,
                    Tag = "restore-description",
                    FontSize = AvaloniaDesign.Type12,
                    Foreground = tokens.TextWeak,
                    TextWrapping = TextWrapping.Wrap,
                },
            },
        };
        text.Children.Add(new TextBlock
        {
            Text = view.Restore.Meta,
            Tag = "restore-meta",
            FontSize = AvaloniaDesign.Type12,
            Foreground = tokens.TextMuted,
            TextWrapping = TextWrapping.Wrap,
        });
        Button action = BuildButton(button, actions, view.Page, tokens);
        action.HorizontalAlignment = HorizontalAlignment.Left;
        var stack = new StackPanel
        {
            Spacing = AvaloniaDesign.Space12,
            Children = { text, action },
        };
        return new Border
        {
            Tag = "restore-card",
            Background = tokens.Panel,
            BorderBrush = tokens.BorderSubtle,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(AvaloniaDesign.Radius12),
            Padding = new Thickness(AvaloniaDesign.Space16),
            Child = stack,
        };
    }

    private static Grid BuildChoiceGrid(
        FleetOpenView view,
        FleetOpenActions actions,
        AvaloniaThemeTokens tokens)
    {
        FleetOpenButtonView folder = ButtonFor(view, "choose-folder");
        FleetOpenButtonView archive = ButtonFor(view, "choose-archive");
        var grid = new Grid
        {
            ColumnDefinitions = [new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Star)],
            ColumnSpacing = AvaloniaDesign.Space16,
        };
        Control open = BuildChoiceCard(
            "Open existing · Rank 2",
            "Open Folder…",
            "Choose an existing Fleet workspace folder on this computer. The folder opens in place; opening creates and modifies nothing.",
            "Native folder picker · WithoutSchemaUpgrade",
            folder,
            actions,
            view.Page,
            tokens,
            "open-folder");
        Control import = BuildChoiceCard(
            "Import · Rank 3",
            "Import Archive…",
            "Restore a portable Fleet archive into a new or empty folder. You review a confirmation before anything is written.",
            "Native file picker · explicit confirmation · .zip",
            archive,
            actions,
            view.Page,
            tokens,
            "choose-archive");
        grid.Children.Add(open);
        grid.Children.Add(import);
        Grid.SetColumn(import, 1);
        return grid;
    }

    private static Border BuildChoiceCard(
        string eyebrow,
        string title,
        string description,
        string meta,
        FleetOpenButtonView button,
        FleetOpenActions actions,
        FleetOpenPage page,
        AvaloniaThemeTokens tokens,
        string tag)
    {
        Button action = BuildButton(button, actions, page, tokens);
        action.HorizontalAlignment = HorizontalAlignment.Stretch;
        action.Tag = tag;
        return new Border
        {
            Background = tokens.Panel,
            BorderBrush = tokens.BorderSubtle,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(AvaloniaDesign.Radius12),
            Padding = new Thickness(AvaloniaDesign.Space16),
            Child = new StackPanel
            {
                Spacing = AvaloniaDesign.Space8,
                Children =
                {
                    Eyebrow(eyebrow, tokens),
                    new TextBlock
                    {
                        Text = title,
                        FontSize = AvaloniaDesign.Type16,
                        FontWeight = FontWeight.SemiBold,
                        Foreground = tokens.TextBase,
                    },
                    new TextBlock
                    {
                        Text = description,
                        FontSize = AvaloniaDesign.Type12,
                        Foreground = tokens.TextWeak,
                        TextWrapping = TextWrapping.Wrap,
                    },
                    new TextBlock
                    {
                        Text = meta,
                        FontSize = AvaloniaDesign.Type12,
                        Foreground = tokens.TextMuted,
                        TextWrapping = TextWrapping.Wrap,
                    },
                    action,
                },
            },
        };
    }

    private static StackPanel BuildRecents(
        FleetOpenView view,
        FleetOpenActions actions,
        AvaloniaThemeTokens tokens)
    {
        var stack = new StackPanel { Spacing = AvaloniaDesign.Space8 };
        var heading = new Grid
        {
            ColumnDefinitions = [with("*,Auto")],
            Children =
            {
                new TextBlock
                {
                    Text = "Recent Fleets",
                    FontSize = AvaloniaDesign.Type16,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = tokens.TextBase,
                },
            },
        };
        var count = new TextBlock
        {
            Text = view.Recents.Count.ToString(CultureInfo.InvariantCulture) + " workspaces",
            FontSize = AvaloniaDesign.Type12,
            Foreground = tokens.TextMuted,
            VerticalAlignment = VerticalAlignment.Center,
        };
        heading.Children.Add(count);
        Grid.SetColumn(count, 1);
        stack.Children.Add(heading);
        if (view.Recents.Count == 0)
        {
            stack.Children.Add(new Border
            {
                Tag = "recent-empty",
                Background = tokens.Inset,
                BorderBrush = tokens.BorderSubtle,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(AvaloniaDesign.Radius8),
                Padding = new Thickness(AvaloniaDesign.Space16),
                Child = new TextBlock
                {
                    Text = "Open a folder or import an archive to get started. Workspaces you open appear here with their path, task count, and availability.",
                    FontSize = AvaloniaDesign.Type12,
                    Foreground = tokens.TextWeak,
                    TextWrapping = TextWrapping.Wrap,
                },
            });
            return stack;
        }

        foreach (FleetOpenRecentView recent in view.Recents)
        {
            stack.Children.Add(BuildRecentRow(recent, actions, tokens));
        }

        return stack;
    }

    private static Border BuildRecentRow(
        FleetOpenRecentView recent,
        FleetOpenActions actions,
        AvaloniaThemeTokens tokens)
    {
        var main = new StackPanel
        {
            Spacing = AvaloniaDesign.Space4,
            Children =
            {
                new TextBlock
                {
                    Text = recent.Name,
                    FontSize = AvaloniaDesign.Type14,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = tokens.TextBase,
                },
                new TextBlock
                {
                    Text = recent.DisplayPath,
                    Tag = "recent-path:" + recent.Root,
                    FontFamily = AvaloniaDesign.Mono,
                    FontSize = AvaloniaDesign.Type12,
                    Foreground = tokens.TextMuted,
                },
            },
        };
        var actionsRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = AvaloniaDesign.Space8,
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (recent.CanOpen)
        {
            Button open = MakeButton(
                "recent-open:" + recent.Root,
                "Open",
                FleetOpenButtonKind.Secondary,
                true,
                false,
                () => actions.OpenRecent(recent.Root),
                tokens);
            actionsRow.Children.Add(open);
        }
        else
        {
            Button remove = MakeButton(
                "recent-remove:" + recent.Root,
                "Remove",
                FleetOpenButtonKind.Secondary,
                true,
                false,
                () => actions.RemoveRecent(recent.Root),
                tokens);
            Button locate = MakeButton(
                "recent-locate:" + recent.Root,
                "Locate…",
                FleetOpenButtonKind.Secondary,
                true,
                false,
                () => actions.LocateRecent(recent.Root),
                tokens);
            actionsRow.Children.Add(remove);
            actionsRow.Children.Add(locate);
        }

        var content = new StackPanel { Spacing = AvaloniaDesign.Space8 };
        content.Children.Add(new Grid
        {
            ColumnDefinitions = [new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Auto)],
            Children = { main, actionsRow },
        });
        Grid.SetColumn(actionsRow, 1);
        content.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = AvaloniaDesign.Space8,
            Children =
            {
                new TextBlock
                {
                    Text = recent.Meta,
                    Tag = "recent-meta:" + recent.Root,
                    FontSize = AvaloniaDesign.Type12,
                    Foreground = tokens.TextMuted,
                },
                BuildStatusChip(recent.StatusLabel, recent.Tone, tokens),
            },
        });
        if (recent.IsMissing)
        {
            content.Children.Add(new TextBlock
            {
                Text = "This folder is no longer at that location. Locate it with the folder picker, or remove the entry from Recent Fleets.",
                Tag = "recent-note:" + recent.Root,
                FontSize = AvaloniaDesign.Type12,
                Foreground = tokens.TextWeak,
                TextWrapping = TextWrapping.Wrap,
            });
        }

        return new Border
        {
            Tag = "recent-row:" + recent.Root,
            Background = tokens.Panel,
            BorderBrush = recent.Tone == FleetOpenTone.Danger ? tokens.StatusDanger : tokens.BorderSubtle,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(AvaloniaDesign.Radius8),
            Padding = new Thickness(AvaloniaDesign.Space16),
            Child = content,
        };
    }

    private static Border BuildStatusChip(
        string label,
        FleetOpenTone tone,
        AvaloniaThemeTokens tokens)
    {
        (IBrush foreground, IBrush background) = ToneBrushes(tone, tokens);
        return new Border
        {
            Background = background,
            BorderBrush = foreground,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(AvaloniaDesign.Radius4),
            Padding = new Thickness(AvaloniaDesign.Space8, AvaloniaDesign.Space4),
            Child = new TextBlock
            {
                Text = ToneGlyph(tone) + " " + label,
                FontSize = AvaloniaDesign.Type12,
                FontWeight = FontWeight.SemiBold,
                Foreground = foreground,
            },
        };
    }

    private static Border BuildOpening(
        FleetOpenView view,
        FleetOpenActions actions,
        AvaloniaThemeTokens tokens)
    {
        var stack = new StackPanel
        {
            Spacing = AvaloniaDesign.Space16,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            MaxWidth = 480,
            Children =
            {
                new ProgressBar
                {
                    Tag = "opening-progress",
                    IsIndeterminate = true,
                    Height = AvaloniaDesign.Space4,
                },
                new TextBlock
                {
                    Text = view.Heading,
                    Tag = "opening-heading",
                    FontSize = AvaloniaDesign.Type25,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = tokens.TextBase,
                    HorizontalAlignment = HorizontalAlignment.Center,
                },
                new TextBlock
                {
                    Text = view.Description,
                    FontSize = AvaloniaDesign.Type14,
                    Foreground = tokens.TextWeak,
                    TextWrapping = TextWrapping.Wrap,
                    TextAlignment = TextAlignment.Center,
                },
                BuildButtons(view, actions, tokens),
            },
        };
        return new Border
        {
            Background = tokens.Canvas,
            Padding = new Thickness(AvaloniaDesign.Space24),
            Child = stack,
        };
    }

    private static ScrollViewer BuildSheet(
        FleetOpenView view,
        FleetOpenActions actions,
        AvaloniaThemeTokens tokens)
    {
        FleetOpenTone tone = PageTone(view.Page);
        (IBrush toneForeground, IBrush toneBackground) = ToneBrushes(tone, tokens);
        var header = new Grid
        {
            ColumnDefinitions = [new ColumnDefinition(GridLength.Auto), new ColumnDefinition(GridLength.Star)],
            ColumnSpacing = AvaloniaDesign.Space12,
        };
        var icon = new Border
        {
            Width = AvaloniaDesign.Space32,
            Height = AvaloniaDesign.Space32,
            Background = toneBackground,
            BorderBrush = toneForeground,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(AvaloniaDesign.Radius8),
            Child = new TextBlock
            {
                Text = ToneGlyph(tone),
                FontSize = AvaloniaDesign.Type14,
                FontWeight = FontWeight.Bold,
                Foreground = toneForeground,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        var headingStack = new StackPanel
        {
            Spacing = AvaloniaDesign.Space4,
            Children =
            {
                Eyebrow(view.Eyebrow, tokens),
                new TextBlock
                {
                    Text = view.Heading,
                    Tag = "sheet-heading",
                    FontSize = AvaloniaDesign.Type20,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = tokens.TextBase,
                    TextWrapping = TextWrapping.Wrap,
                },
            },
        };
        header.Children.Add(icon);
        header.Children.Add(headingStack);
        Grid.SetColumn(headingStack, 1);
        var stack = new StackPanel
        {
            Spacing = AvaloniaDesign.Space16,
            Children =
            {
                header,
                new TextBlock
                {
                    Text = view.Description,
                    FontSize = AvaloniaDesign.Type14,
                    Foreground = tokens.TextWeak,
                    TextWrapping = TextWrapping.Wrap,
                },
            },
        };
        if (view.Page == FleetOpenPage.Preferences)
        {
            stack.Children.Add(new TextBlock
            {
                Text = "Saved outside every workspace repository.",
                FontSize = AvaloniaDesign.Type12,
                Foreground = tokens.TextMuted,
                TextWrapping = TextWrapping.Wrap,
            });
        }

        AddNotices(stack, view.Notices, tokens);
        if (view.Summary.Count > 0)
        {
            stack.Children.Add(BuildSummary(view.Summary, tokens));
        }

        if (view.Import is { } import && view.Page == FleetOpenPage.Importing)
        {
            stack.Children.Add(BuildProgress(import, tokens));
        }

        if (view.ActionNote is not null)
        {
            stack.Children.Add(new TextBlock
            {
                Text = view.ActionNote,
                Tag = "action-note",
                FontSize = AvaloniaDesign.Type12,
                Foreground = tokens.TextWeak,
                TextWrapping = TextWrapping.Wrap,
            });
        }

        stack.Children.Add(BuildButtons(view, actions, tokens));
        var sheet = new Border
        {
            Tag = "sheet",
            Focusable = true,
            Width = 480,
            VerticalAlignment = VerticalAlignment.Top,
            HorizontalAlignment = HorizontalAlignment.Center,
            Background = tokens.Panel,
            BorderBrush = tokens.BorderSubtle,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(AvaloniaDesign.Radius12),
            Padding = new Thickness(AvaloniaDesign.Space24),
            Child = stack,
        };
        return new ScrollViewer
        {
            Background = tokens.Canvas,
            Padding = new Thickness(AvaloniaDesign.Space24),
            Content = sheet,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
    }

    private static void AddNotices(
        StackPanel stack,
        IReadOnlyList<FleetOpenNotice> notices,
        AvaloniaThemeTokens tokens)
    {
        for (var index = 0; index < notices.Count; index++)
        {
            FleetOpenNotice notice = notices[index];
            (IBrush foreground, IBrush background) = ToneBrushes(notice.Tone, tokens);
            var body = new StackPanel
            {
                Spacing = AvaloniaDesign.Space4,
                Children =
                {
                    new TextBlock
                    {
                        Text = notice.Title,
                        FontSize = AvaloniaDesign.Type14,
                        FontWeight = FontWeight.SemiBold,
                        Foreground = tokens.TextBase,
                    },
                    new TextBlock
                    {
                        Text = notice.Text,
                        FontSize = AvaloniaDesign.Type12,
                        Foreground = tokens.TextWeak,
                        TextWrapping = TextWrapping.Wrap,
                    },
                },
            };
            var banner = new Border
            {
                Tag = "banner:" + index.ToString(CultureInfo.InvariantCulture),
                Background = background,
                BorderBrush = foreground,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(AvaloniaDesign.Radius8),
                Padding = new Thickness(AvaloniaDesign.Space12),
                Child = new Grid
                {
                    ColumnDefinitions = [new ColumnDefinition(GridLength.Auto), new ColumnDefinition(GridLength.Star)],
                    ColumnSpacing = AvaloniaDesign.Space8,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = ToneGlyph(notice.Tone),
                            FontWeight = FontWeight.Bold,
                            Foreground = foreground,
                            VerticalAlignment = VerticalAlignment.Top,
                        },
                        body,
                    },
                },
            };
            Grid.SetColumn(body, 1);
            stack.Children.Add(banner);
        }
    }

    private static Border BuildSummary(
        IReadOnlyList<FleetOpenSummaryRow> rows,
        AvaloniaThemeTokens tokens)
    {
        var stack = new StackPanel { Spacing = AvaloniaDesign.Space8 };
        foreach (FleetOpenSummaryRow row in rows)
        {
            var value = new TextBlock
            {
                Text = row.Value,
                Tag = "summary:" + row.Label,
                FontSize = AvaloniaDesign.Type12,
                Foreground = tokens.TextBase,
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center,
            };
            if (row.Label is "Selected folder" or "Destination" or "Existing files")
            {
                value.FontFamily = AvaloniaDesign.Mono;
            }

            var valueGrid = new Grid
            {
                ColumnDefinitions = [new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Auto)],
                ColumnSpacing = AvaloniaDesign.Space8,
            };
            valueGrid.Children.Add(value);
            if (row.Badge is not null)
            {
                var badge = new Border
                {
                    Tag = "badge:" + row.Label,
                    Background = tokens.Inset,
                    BorderBrush = tokens.BorderControl,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(AvaloniaDesign.Radius4),
                    Padding = new Thickness(AvaloniaDesign.Space8, AvaloniaDesign.Space4),
                    VerticalAlignment = VerticalAlignment.Top,
                    Child = new TextBlock
                    {
                        Text = row.Badge,
                        FontSize = AvaloniaDesign.Type12,
                        Foreground = tokens.TextMuted,
                    },
                };
                valueGrid.Children.Add(badge);
                Grid.SetColumn(badge, 1);
            }

            var grid = new Grid
            {
                ColumnDefinitions = [new ColumnDefinition(new GridLength(140)), new ColumnDefinition(GridLength.Star)],
                ColumnSpacing = AvaloniaDesign.Space12,
                Children =
                {
                    new TextBlock
                    {
                        Text = row.Label,
                        FontSize = AvaloniaDesign.Type12,
                        Foreground = tokens.TextMuted,
                        VerticalAlignment = VerticalAlignment.Top,
                    },
                    valueGrid,
                },
            };
            Grid.SetColumn(valueGrid, 1);
            stack.Children.Add(grid);
        }

        return new Border
        {
            Background = tokens.Inset,
            BorderBrush = tokens.BorderSubtle,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(AvaloniaDesign.Radius8),
            Padding = new Thickness(AvaloniaDesign.Space12),
            Child = stack,
        };
    }

    private static Border BuildProgress(FleetOpenImportView import, AvaloniaThemeTokens tokens)
    {
        var stack = new StackPanel
        {
            Spacing = AvaloniaDesign.Space8,
            Children =
            {
                new TextBlock
                {
                    Text = "◌ " + import.ProgressLabel,
                    Tag = "progress-label",
                    FontSize = AvaloniaDesign.Type14,
                    Foreground = tokens.TextBase,
                    TextWrapping = TextWrapping.Wrap,
                },
                new ProgressBar
                {
                    Tag = "import-progress",
                    IsIndeterminate = true,
                    Height = AvaloniaDesign.Space4,
                },
            },
        };
        return new Border
        {
            Background = tokens.Inset,
            BorderBrush = tokens.BorderSubtle,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(AvaloniaDesign.Radius8),
            Padding = new Thickness(AvaloniaDesign.Space12),
            Child = stack,
        };
    }

    private static StackPanel BuildButtons(
        FleetOpenView view,
        FleetOpenActions actions,
        AvaloniaThemeTokens tokens)
    {
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = AvaloniaDesign.Space8,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        foreach (FleetOpenButtonView button in view.Buttons)
        {
            row.Children.Add(BuildButton(button, actions, view.Page, tokens));
        }

        return row;
    }

    private static Button BuildButton(
        FleetOpenButtonView button,
        FleetOpenActions actions,
        FleetOpenPage page,
        AvaloniaThemeTokens tokens)
    {
        string label = button.IsBusy ? "◌ " + button.Label : button.Label;
        return MakeButton(
            button.Key,
            label,
            button.Kind,
            button.IsEnabled,
            button.IsBusy,
            ResolveAction(button.Key, page, actions),
            tokens);
    }

    private static Action ResolveAction(string key, FleetOpenPage page, FleetOpenActions actions) => key switch
    {
        "cancel" => actions.Cancel,
        "back" => actions.Back,
        "choose-folder" => page == FleetOpenPage.Welcome
            ? actions.ChooseFolder
            : actions.ChooseAnotherFolder,
        "choose-archive" => page == FleetOpenPage.Welcome
            ? actions.ChooseArchive
            : actions.ChooseAnotherArchive,
        "restore-last" => actions.RestoreLast,
        "try-again" => page == FleetOpenPage.BoardReadFailure ? actions.TryAgain : actions.RetryImport,
        "open-read-only" => actions.OpenReadOnly,
        "change-destination" => actions.ChangeDestination,
        "confirm-import" => actions.ConfirmImport,
        "open-imported" => actions.OpenImported,
        "done" => actions.Done,
        _ => () => { }
        ,
    };

    private static Button MakeButton(
        string tag,
        string label,
        FleetOpenButtonKind kind,
        bool enabled,
        bool busy,
        Action onClick,
        AvaloniaThemeTokens tokens)
    {
        IBrush background = kind == FleetOpenButtonKind.Primary ? tokens.Accent : tokens.Raised;
        IBrush border = kind == FleetOpenButtonKind.Primary ? tokens.Accent : tokens.BorderControl;
        IBrush foreground = kind == FleetOpenButtonKind.Primary ? tokens.TextInverse : tokens.TextBase;
        var button = new Button
        {
            Tag = tag,
            Content = label,
            IsEnabled = enabled,
            MinHeight = AvaloniaDesign.TargetDesktop,
            MinWidth = AvaloniaDesign.TargetDesktop,
            Padding = new Thickness(AvaloniaDesign.Space16, 0),
            FontSize = AvaloniaDesign.Type14,
            FontWeight = FontWeight.SemiBold,
            Foreground = foreground,
            Background = background,
            BorderBrush = border,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(AvaloniaDesign.Radius8),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        button.Classes.Set("busy", busy);
        button.Click += (_, _) => onClick();
        button.GotFocus += (_, _) =>
        {
            button.BorderBrush = tokens.FocusRing;
            button.BorderThickness = new Thickness(AvaloniaDesign.FocusRingWidth);
        };
        button.LostFocus += (_, _) =>
        {
            button.BorderBrush = border;
            button.BorderThickness = new Thickness(1);
        };
        return button;
    }

    private static TextBlock Eyebrow(string text, AvaloniaThemeTokens tokens) => new()
    {
        Text = text,
        FontFamily = AvaloniaDesign.Mono,
        FontSize = AvaloniaDesign.Type12,
        FontWeight = FontWeight.SemiBold,
        Foreground = tokens.TextMuted,
        TextWrapping = TextWrapping.Wrap,
    };

    private static FleetOpenButtonView ButtonFor(FleetOpenView view, string key) =>
        view.Buttons.First(button => string.Equals(button.Key, key, StringComparison.Ordinal));

    private static FleetOpenTone PageTone(FleetOpenPage page) => page switch
    {
        FleetOpenPage.Preferences => FleetOpenTone.Info,
        FleetOpenPage.ReadOnly => FleetOpenTone.Warning,
        FleetOpenPage.ImportConfirm => FleetOpenTone.Info,
        FleetOpenPage.ImportSuccess => FleetOpenTone.Success,
        _ => FleetOpenTone.Danger,
    };

    private static (IBrush Foreground, IBrush Background) ToneBrushes(
        FleetOpenTone tone,
        AvaloniaThemeTokens tokens) => tone switch
        {
            FleetOpenTone.Info => (tokens.StatusInfo, tokens.StatusInfoBg),
            FleetOpenTone.Success => (tokens.StatusSuccess, tokens.StatusSuccessBg),
            FleetOpenTone.Warning => (tokens.StatusWarn, tokens.StatusWarnBg),
            FleetOpenTone.Danger => (tokens.StatusDanger, tokens.StatusDangerBg),
            _ => (tokens.StatusNeutral, tokens.Inset),
        };

    private static string ToneGlyph(FleetOpenTone tone) => tone switch
    {
        FleetOpenTone.Info => "●",
        FleetOpenTone.Success => "✓",
        FleetOpenTone.Warning => "▲",
        FleetOpenTone.Danger => "!",
        _ => "○",
    };
}

/// <summary>
/// Avalonia storage-provider picker adapter. Async picker calls run from the
/// UI thread; selected items map through owned string delegates so cancel and
/// non-local outcomes remain explicit and testable without native dialogs.
/// </summary>
internal sealed class AvaloniaFleetPicker : IFleetPicker
{
    internal delegate Task<IReadOnlyList<string?>> PickPaths(string? startingDirectory);

    private readonly PickPaths _folder;
    private readonly PickPaths _archive;

    public AvaloniaFleetPicker(TopLevel window)
        : this(
            starting => PickFolderFromProvider(window, starting),
            starting => PickArchiveFromProvider(window, starting))
    {
    }

    internal AvaloniaFleetPicker(PickPaths folder, PickPaths archive)
    {
        _folder = folder;
        _archive = archive;
    }

    public async Task<FleetPickResult> PickFolderAsync(string? startingDirectory)
    {
        IReadOnlyList<string?> paths = await _folder(startingDirectory).ConfigureAwait(true);
        return Map(paths);
    }

    public async Task<FleetPickResult> PickArchiveAsync(string? startingDirectory)
    {
        IReadOnlyList<string?> paths = await _archive(startingDirectory).ConfigureAwait(true);
        return Map(paths);
    }

    private static FleetPickResult Map(IReadOnlyList<string?> paths)
    {
        if (paths.Count == 0)
        {
            return FleetPickResult.Cancelled;
        }

        string? path = paths[0];
        return string.IsNullOrEmpty(path) ? FleetPickResult.NotLocal : FleetPickResult.Selected(path);
    }

    private static async Task<IReadOnlyList<string?>> PickFolderFromProvider(
        TopLevel window,
        string? startingDirectory)
    {
        _ = startingDirectory;
        IReadOnlyList<IStorageFolder> folders = await window.StorageProvider.OpenFolderPickerAsync(
            new FolderPickerOpenOptions
            {
                Title = "Open Fleet workspace",
                AllowMultiple = false,
            }).ConfigureAwait(true);
        return folders.Select(static folder => folder.TryGetLocalPath()).ToArray();
    }

    private static async Task<IReadOnlyList<string?>> PickArchiveFromProvider(
        TopLevel window,
        string? startingDirectory)
    {
        _ = startingDirectory;
        FilePickerFileType zip = new("Fleet archive")
        {
            Patterns = ["*.zip"],
            MimeTypes = ["application/zip"],
            AppleUniformTypeIdentifiers = ["public.zip-archive"],
        };
        IReadOnlyList<IStorageFile> files = await window.StorageProvider.OpenFilePickerAsync(
            new FilePickerOpenOptions
            {
                Title = "Import Fleet archive",
                AllowMultiple = false,
                FileTypeFilter = [zip],
            }).ConfigureAwait(true);
        return files.Select(static file => file.TryGetLocalPath()).ToArray();
    }
}

/// <summary>Ready payload written by preview launches without a workspace root.</summary>
internal sealed record FleetOpenReadyPayload(
    string Page,
    string Heading,
    string Focus,
    string? Screenshot,
    int Pid,
    string ReadyAt)
{
    public static FleetOpenReadyPayload Create(
        FleetOpenView view,
        int processId,
        DateTimeOffset readyAt,
        string? screenshotPath)
    {
        ArgumentNullException.ThrowIfNull(view);
        return new FleetOpenReadyPayload(
            view.Page.ToString(),
            view.Heading,
            view.FocusKey,
            screenshotPath is null ? null : Path.GetFileName(screenshotPath),
            processId,
            readyAt.ToString("O", CultureInfo.InvariantCulture));
    }

    public string ToJson() => JsonSerializer.Serialize(new
    {
        board = Page,
        columns = 0,
        cards = 0,
        filter = (string?)null,
        detail = (string?)null,
        sync = false,
        error = (string?)null,
        page = Page,
        heading = Heading,
        focus = Focus,
        screenshot = Screenshot,
        pid = Pid,
        readyAt = ReadyAt,
    });
}

/// <summary>
/// Native open/import window host. It renders the owned workflow, performs
/// inspection and import off the UI thread, blocks close while import is
/// running, handles Escape cancel, and switches to the board host controller
/// after a successful open.
/// </summary>
internal sealed class AvaloniaFleetOpenWindow
{
    private readonly BoardHostOptions _options;
    private readonly FleetOpenWorkflow _workflow;
    private readonly IBoardHostScheduler _scheduler;
    private readonly IStatusItemPort? _statusItem;
    private readonly FleetOpenActions _actions;
    private BoardHostController? _boardController;
    private bool _started;
    private bool _closed;
    private bool _previewReady;

    public AvaloniaFleetOpenWindow(
        FleetOpenServices services,
        BoardHostOptions options,
        IFleetPicker? picker = null,
        IBoardHostScheduler? scheduler = null,
        IStatusItemPort? statusItem = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        _options = options;
        _scheduler = scheduler ?? new AvaloniaBoardHostScheduler();
        _statusItem = statusItem;
        Window = new Window
        {
            Width = 700,
            Height = 840,
            MinWidth = 560,
            MinHeight = 600,
            Title = "Fleet",
            Background = AvaloniaThemePalettes.Dark.Canvas,
        };
        _workflow = new FleetOpenWorkflow(
            picker ?? new AvaloniaFleetPicker(Window),
            services.Preferences,
            services.Inspector,
            services.Import);
        _actions = CreateActions();
        Window.Opened += (_, _) => OnOpened();
        Window.Closed += (_, _) => OnClosed();
        Window.KeyDown += OnKeyDown;
        Window.Closing += OnClosing;
    }

    public Window Window { get; }

    public FleetOpenWorkflow Workflow => _workflow;

    public Task ActiveOperation { get; private set; } = Task.CompletedTask;

    internal void ShowBoard(FleetBoardSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        Window.Width = 1440;
        Window.Height = 900;
        Window.MinWidth = 960;
        Window.MinHeight = 600;
        BoardView view = session.InitialView;
        if (_options.Filter is not null)
        {
            view = session.Client.SetFilter(_options.Filter);
        }

        if (_options.SortChoice is not null)
        {
            view = session.Client.ChooseSharedSort(_options.SortChoice, _options.SortDirection);
        }

        if (_options.DetailTaskId is not null)
        {
            view = session.Client.OpenDetail(_options.DetailTaskId);
        }

        _boardController = AvaloniaBoardHost.AttachBoardWindow(
            Window,
            session.Client,
            view,
            _options,
            session.Root,
            session.LoopPause,
            _statusItem,
            _scheduler);
        _boardController.Start();
    }

    private FleetOpenActions CreateActions() => new(
        ShowPreferences: () => RunAction(() => { _ = _workflow.ShowPreferences(); }),
        RestoreLast: () => RunAction(() => { _ = _workflow.RestoreLast(); }),
        ChooseFolder: () => RunAsyncAction(_workflow.ChooseFolderAsync),
        ChooseArchive: () => RunAsyncAction(_workflow.ChooseArchiveAsync),
        OpenRecent: root => RunAction(() => { _ = _workflow.OpenRecent(root); }),
        RemoveRecent: root => RunAction(() => { _ = _workflow.RemoveRecent(root); }),
        LocateRecent: root => RunAsyncAction(() => _workflow.LocateRecentAsync(root)),
        Cancel: () => RunAction(() => { _ = _workflow.Cancel(); }),
        TryAgain: () => RunAction(() => { _ = _workflow.TryAgain(); }),
        ChooseAnotherFolder: () => RunAsyncAction(_workflow.ChooseAnotherFolderAsync),
        ChooseAnotherArchive: () => RunAsyncAction(_workflow.ChooseAnotherArchiveAsync),
        OpenReadOnly: () => RunAction(() => { _ = _workflow.OpenReadOnly(); }),
        ConfirmImport: () => RunAction(() => { _ = _workflow.ConfirmImport(); }),
        ChangeDestination: () => RunAsyncAction(_workflow.ChangeDestinationAsync),
        RetryImport: () => RunAction(() => { _ = _workflow.RetryImport(); }),
        OpenImported: () => RunAction(() => { _ = _workflow.OpenImported(); }),
        Done: () => RunAction(() => { _ = _workflow.Done(); }),
        Back: () => RunAction(() => { _ = _workflow.Cancel(); }));

    private void OnOpened()
    {
        if (_started)
        {
            return;
        }

        _started = true;
        _workflow.Start();
        ActiveOperation = HandlePendingAsync();
    }

    private void OnClosed()
    {
        _closed = true;
    }

    private void OnClosing(object? sender, WindowClosingEventArgs args)
    {
        if (_workflow.View.Page == FleetOpenPage.Importing)
        {
            args.Cancel = true;
        }
    }

    private void OnKeyDown(object? sender, KeyEventArgs args)
    {
        if (args.Key == Key.Escape && _boardController is null)
        {
            RunAction(() => { _ = _workflow.Cancel(); });
            args.Handled = true;
        }
    }

    private void RunAction(Action action)
    {
        ActiveOperation = ExecuteActionAsync(action);
    }

    private void RunAsyncAction(Func<Task<FleetOpenView>> action)
    {
        ActiveOperation = ExecuteAsyncActionAsync(action);
    }

    private async Task ExecuteActionAsync(Action action)
    {
        action();
        await HandlePendingAsync().ConfigureAwait(true);
    }

    private async Task ExecuteAsyncActionAsync(Func<Task<FleetOpenView>> action)
    {
        _ = await action().ConfigureAwait(true);
        await HandlePendingAsync().ConfigureAwait(true);
    }

    private async Task HandlePendingAsync()
    {
        if (_closed)
        {
            return;
        }

        if (_workflow.TakePendingBoard() is { } board)
        {
            ShowBoard(board);
            return;
        }

        RenderOpenView();
        if (_workflow.PendingOpenRoot is { } root)
        {
            FleetInspection inspection = await Task.Run(() => _workflow.Inspect(root)).ConfigureAwait(true);
            _workflow.CompleteOpen(inspection);
            await HandlePendingAsync().ConfigureAwait(true);
            return;
        }

        if (_workflow.PendingImport is { } request)
        {
            _ = request;
            await RunImportAsync().ConfigureAwait(true);
            await HandlePendingAsync().ConfigureAwait(true);
            return;
        }

        SignalPreviewReadyIfConfigured();
    }

    private async Task RunImportAsync()
    {
        try
        {
            ImportFleetResult result = await Task.Run(() => _workflow.PerformPendingImport()!).ConfigureAwait(true);
            _workflow.CompleteImport(result);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _workflow.FailImport(exception);
        }
    }

    private void RenderOpenView()
    {
        Window.Title = _workflow.View.WindowTitle;
        Window.Content = AvaloniaFleetOpenAdapter.BuildContent(_workflow.View, _actions);
        Window.UpdateLayout();
        FocusByKey(_workflow.View.FocusKey);
    }

    private void FocusByKey(string focusKey)
    {
        if (focusKey.Length == 0)
        {
            return;
        }

        var root = (Control)Window.Content!;
        Control? target = root.GetLogicalDescendants()
            .OfType<Control>()
            .Prepend(root)
            .FirstOrDefault(control => string.Equals(control.Tag as string, focusKey, StringComparison.Ordinal));
        target!.Focus();
    }

    private void SignalPreviewReadyIfConfigured()
    {
        if (_options.ReadyFile is null && _options.ScreenshotPath is null && _options.ExitAfterMilliseconds is null)
        {
            return;
        }

        if (_previewReady)
        {
            return;
        }

        _previewReady = true;
        _scheduler.Post(SignalPreviewReady);
        if (_options.ExitAfterMilliseconds is int exitAfterMs)
        {
            _scheduler.RunOnce(TimeSpan.FromMilliseconds(exitAfterMs), () => Window.Close());
        }
    }

    private void SignalPreviewReady()
    {
        if (_options.ScreenshotPath is { } screenshot)
        {
            new AvaloniaBoardHostSurface(Window).CaptureScreenshot(screenshot);
        }

        if (_options.ReadyFile is { } readyFile)
        {
            WritePreviewReady(readyFile);
        }
    }

    private void WritePreviewReady(string readyFile)
    {
        var path = Path.GetFullPath(readyFile);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        FleetOpenReadyPayload payload = FleetOpenReadyPayload.Create(
            _workflow.View,
            Environment.ProcessId,
            DateTimeOffset.UtcNow,
            _options.ScreenshotPath);
        File.WriteAllText(path, payload.ToJson());
    }
}

/// <summary>Creates the Avalonia application for the open/import workflow.</summary>
internal sealed class FleetOpenApplicationFactory(
    FleetOpenServices services,
    BoardHostOptions options,
    IStatusItemPort? statusItem = null)
{
    public FleetOpenApplication Create() => new(services, options, statusItem);
}

/// <summary>Avalonia application adapter for a no-root open/import launch.</summary>
internal sealed class FleetOpenApplication(
    FleetOpenServices services,
    BoardHostOptions options,
    IStatusItemPort? statusItem = null) : Application
{
    public override void Initialize()
    {
        Styles.Add(new FluentTheme());
        RequestedThemeVariant = ThemeVariant.Dark;
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.MainWindow = AvaloniaBoardHost.CreateOpenWindow(services, options, statusItem);
            AvaloniaBoardHost.AttachReopenHandler(
                TryGetFeature(typeof(IActivatableLifetime)) as IActivatableLifetime,
                desktop);
        }

        base.OnFrameworkInitializationCompleted();
    }
}
