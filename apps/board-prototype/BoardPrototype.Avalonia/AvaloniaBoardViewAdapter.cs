using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using BoardPrototype.Core;

namespace BoardPrototype.Desktop;

/// <summary>
/// Avalonia adapter from owned, framework-neutral board view descriptors to
/// Avalonia controls. All Avalonia control construction and event wiring stays
/// in this host project; deterministic headless tests and the native launch
/// check cover the rendering and interaction behavior.
/// </summary>
internal static class AvaloniaBoardViewAdapter
{
    private static readonly IBrush Background = Brush.Parse("#11131A");
    private static readonly IBrush Panel = Brush.Parse("#1A1D27");
    private static readonly IBrush Card = Brush.Parse("#222634");
    private static readonly IBrush Line = Brush.Parse("#2B3040");
    private static readonly IBrush Text = Brush.Parse("#E6E8EF");
    private static readonly IBrush Muted = Brush.Parse("#98A0B3");
    private static readonly IBrush Accent = Brush.Parse("#7AA2F7");
    private static readonly IBrush Warning = Brush.Parse("#E0AF68");
    private static readonly IBrush Danger = Brush.Parse("#F7768E");

    public static Control BuildContent(BoardView view, BoardViewActions actions)
    {
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(actions);

        var heading = new TextBlock
        {
            Text = view.Heading,
            FontSize = 22,
            FontWeight = FontWeight.Bold,
            Foreground = Text,
        };
        var statusLine = new TextBlock
        {
            Text = view.StatusLine,
            FontSize = 13,
            Foreground = Muted,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 0),
        };
        var header = new StackPanel { Children = { heading, statusLine } };

        var filterBox = new TextBox
        {
            Text = view.FilterQuery,
            Width = 260,
            Tag = "filter",
            PlaceholderText = "Filter tasks",
        };
        var lastFilter = view.FilterQuery;
        filterBox.TextChanged += (_, _) =>
        {
            var query = filterBox.Text;
            if (string.Equals(query, lastFilter, StringComparison.Ordinal))
            {
                return;
            }

            lastFilter = query;
            actions.SetFilter(query);
        };
        var toolbar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children = { filterBox },
        };

        if (view.HasFilter)
        {
            var clear = new Button
            {
                Content = "Clear filter",
                Tag = "clear-filter",
            };
            clear.Click += (_, _) => actions.ClearFilter();
            toolbar.Children.Add(clear);
        }

        var sync = new Button
        {
            Content = view.SyncLabel,
            Tag = "sync",
        };
        sync.Click += (_, _) => actions.ToggleSync();
        toolbar.Children.Add(sync);

        var sortSummary = new TextBlock
        {
            Text = view.SortSummary,
            Tag = "sort-summary",
            Foreground = Muted,
            VerticalAlignment = VerticalAlignment.Center,
        };
        toolbar.Children.Add(sortSummary);

        var refresh = new Button
        {
            Content = "Refresh",
            Tag = "refresh",
        };
        refresh.Click += (_, _) => actions.Refresh();
        toolbar.Children.Add(refresh);

        var top = new StackPanel { Spacing = 8, Children = { toolbar } };
        if (view.Error is not null)
        {
            var errorText = new TextBlock
            {
                Text = "Board read failed: " + view.Error,
                Tag = "error-banner",
                FontSize = 12,
                Foreground = Danger,
                TextWrapping = TextWrapping.Wrap,
            };
            top.Children.Add(new Border
            {
                Background = Panel,
                BorderBrush = Danger,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12),
                Child = errorText,
            });
        }

        if (view.SortWarning is not null)
        {
            var warningText = new TextBlock
            {
                Text = view.SortWarning,
                Tag = "sort-warning-banner",
                FontSize = 12,
                Foreground = Warning,
                TextWrapping = TextWrapping.Wrap,
            };
            top.Children.Add(new Border
            {
                Background = Panel,
                BorderBrush = Warning,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12),
                Child = warningText,
            });
        }

        var columns = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 12,
        };
        foreach (BoardColumnView column in view.Columns)
        {
            columns.Children.Add(BuildColumn(column, actions));
        }

        var boardScroll = new ScrollViewer
        {
            Content = columns,
            Tag = "board-scroll",
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        var body = new Grid
        {
            ColumnDefinitions = view.Detail is null
                ? [with("*")]
                : [with("*,Auto")],
        };
        body.Children.Add(boardScroll);
        if (view.Detail is { } detail)
        {
            Border panel = BuildDetail(detail, actions);
            Grid.SetColumn(panel, 1);
            body.Children.Add(panel);
        }

        var footer = new TextBlock
        {
            Text = view.Footer,
            FontSize = 11,
            Foreground = Muted,
        };

        var layout = new Grid
        {
            RowDefinitions = [with("Auto,Auto,*,Auto")],
            RowSpacing = 12,
        };
        layout.Children.Add(header);
        layout.Children.Add(top);
        layout.Children.Add(body);
        layout.Children.Add(footer);
        Grid.SetRow(header, 0);
        Grid.SetRow(top, 1);
        Grid.SetRow(body, 2);
        Grid.SetRow(footer, 3);

        return new Border
        {
            Background = Background,
            Padding = new Thickness(22),
            Child = layout,
        };
    }

    private static Border BuildColumn(BoardColumnView column, BoardViewActions actions)
    {
        IBrush accent = AccentBrush(column.AccentKey);
        var label = new TextBlock
        {
            Text = column.Heading,
            FontSize = 12,
            FontWeight = FontWeight.SemiBold,
            Foreground = Muted,
        };
        var count = new TextBlock
        {
            Text = column.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
            FontSize = 12,
            FontWeight = FontWeight.SemiBold,
            Foreground = accent,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        var header = new Grid
        {
            ColumnDefinitions = [with("*,Auto")],
            Children = { label, count },
        };
        Grid.SetColumn(count, 1);

        IReadOnlyList<BoardSortOptionView> options = column.SortOptions;
        var combo = new ComboBox
        {
            ItemsSource = options.Select(option => option.Label).ToArray(),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            FontSize = 11,
            Padding = new Thickness(6, 2),
            Tag = "sort-choice:" + column.AccentKey,
        };
        var selectedIndex = -1;
        for (var index = 0; index < options.Count; index++)
        {
            if (options[index].Selected)
            {
                selectedIndex = index;
                break;
            }
        }

        combo.SelectedIndex = selectedIndex;
        combo.SelectionChanged += (_, _) =>
        {
            var index = combo.SelectedIndex;
            if (index == -1)
            {
                return;
            }

            actions.ChooseSort(column.AccentKey, options[index].Key);
        };
        ToolTip.SetTip(combo, column.SortDialogTitle);
        var direction = new Button
        {
            Content = column.SortDirectionHint.Length == 0
                ? column.SortLabel
                : column.SortLabel + " " + column.SortDirectionHint,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            FontSize = 11,
            Padding = new Thickness(2, 2),
            Tag = "sort-direction:" + column.AccentKey,
        };
        direction.Click += (_, _) => actions.FlipSort(column.AccentKey);
        var sortRow = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Spacing = 4,
        };
        sortRow.Children.Add(combo);
        if (column.CanFlipSort)
        {
            sortRow.Children.Add(direction);
        }

        var stack = new StackPanel { Spacing = 8 };
        stack.Children.Add(new Border
        {
            Height = 3,
            CornerRadius = new CornerRadius(2),
            Background = accent,
            Margin = new Thickness(0, 0, 0, 4),
        });
        stack.Children.Add(header);
        stack.Children.Add(sortRow);
        if (column.Cards.Count == 0)
        {
            stack.Children.Add(new TextBlock
            {
                Text = "empty",
                FontSize = 12,
                Foreground = Muted,
            });
        }
        else
        {
            foreach (BoardCardView card in column.Cards)
            {
                stack.Children.Add(BuildCard(card, accent, actions));
            }
        }

        return new Border
        {
            Width = 160,
            VerticalAlignment = VerticalAlignment.Top,
            Background = Panel,
            BorderBrush = Line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(10),
            Child = stack,
        };
    }

    private static Border BuildCard(BoardCardView card, IBrush accent, BoardViewActions actions)
    {
        var stack = new StackPanel { Spacing = 5 };
        stack.Children.Add(new TextBlock
        {
            Text = card.Id,
            FontSize = 12,
            FontWeight = FontWeight.SemiBold,
            Foreground = accent,
        });
        stack.Children.Add(new TextBlock
        {
            Text = card.Title,
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
            Foreground = Text,
            TextWrapping = TextWrapping.Wrap,
        });
        stack.Children.Add(new TextBlock
        {
            Text = card.Meta,
            FontSize = 11,
            Foreground = Muted,
            TextWrapping = TextWrapping.Wrap,
        });
        foreach (var detail in card.Details)
        {
            var blocked = detail.StartsWith("blocked:", StringComparison.Ordinal);
            stack.Children.Add(new TextBlock
            {
                Text = detail,
                FontSize = 11,
                Foreground = blocked ? Danger : Muted,
                TextWrapping = TextWrapping.Wrap,
            });
        }

        if (card.Warnings.Count > 0)
        {
            stack.Children.Add(new TextBlock
            {
                Text = string.Join(" · ", card.Warnings),
                FontSize = 11,
                FontWeight = FontWeight.SemiBold,
                Foreground = Warning,
                TextWrapping = TextWrapping.Wrap,
            });
        }

        var button = new Button
        {
            Content = stack,
            Tag = "card:" + card.Id,
            Padding = new Thickness(0),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
        };
        button.Click += (_, _) => actions.OpenDetail(card.Id);
        return new Border
        {
            Background = Card,
            BorderBrush = Line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10),
            Child = button,
        };
    }

    private static Border BuildDetail(BoardTaskDetailView detail, BoardViewActions actions)
    {
        var stack = new StackPanel { Spacing = 8 };
        var close = new Button
        {
            Content = "Close",
            Tag = "detail-close",
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        close.Click += (_, _) => actions.CloseDetail();
        stack.Children.Add(close);
        stack.Children.Add(new TextBlock
        {
            Text = detail.Id + " · " + detail.Status,
            FontSize = 12,
            FontWeight = FontWeight.SemiBold,
            Foreground = Accent,
        });
        stack.Children.Add(new TextBlock
        {
            Text = detail.Title,
            FontSize = 18,
            FontWeight = FontWeight.Bold,
            Foreground = Text,
            TextWrapping = TextWrapping.Wrap,
        });

        foreach (BoardDetailMetaGroupView group in detail.MetaGroups)
        {
            stack.Children.Add(new TextBlock
            {
                Text = group.Title,
                Tag = "detail-meta-group:" + group.Key,
                FontSize = 12,
                FontWeight = FontWeight.SemiBold,
                Foreground = Muted,
            });
            foreach (BoardDetailFieldView field in group.Fields)
            {
                var row = new Grid
                {
                    ColumnDefinitions = [with("108,*")],
                };
                var label = new TextBlock
                {
                    Text = field.Label,
                    FontSize = 11,
                    Foreground = Muted,
                };
                var value = new TextBlock
                {
                    Text = field.Value,
                    FontSize = 11,
                    Foreground = Text,
                    TextWrapping = TextWrapping.Wrap,
                };
                row.Children.Add(label);
                row.Children.Add(value);
                Grid.SetColumn(value, 1);
                stack.Children.Add(row);
            }
        }

        foreach (BoardDetailSectionView section in detail.Sections)
        {
            var sectionStack = new StackPanel { Spacing = 4 };
            sectionStack.Children.Add(new TextBlock
            {
                Text = section.Heading,
                FontSize = 12,
                FontWeight = FontWeight.SemiBold,
                Foreground = section.Key == "blocked" ? Danger : Accent,
            });
            foreach (var line in section.Lines)
            {
                sectionStack.Children.Add(new TextBlock
                {
                    Text = line,
                    FontSize = 11,
                    Foreground = Text,
                    TextWrapping = TextWrapping.Wrap,
                });
            }

            stack.Children.Add(sectionStack);
        }

        return new Border
        {
            Width = 400,
            Background = Panel,
            BorderBrush = Line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12),
            Child = new ScrollViewer { Tag = "detail-scroll", Content = stack },
        };
    }

    private static IBrush AccentBrush(string key) => key switch
    {
        "doing" => Accent,
        "ready" => Brush.Parse("#9ECE6A"),
        "review" => Brush.Parse("#BB9AF7"),
        "blocked" => Danger,
        "backlog" => Brush.Parse("#7DCFFF"),
        "done" => Brush.Parse("#9AA5CE"),
        "cancelled" => Brush.Parse("#D19A66"),
        "archived" => Brush.Parse("#7A8199"),
        _ => Muted,
    };
}
