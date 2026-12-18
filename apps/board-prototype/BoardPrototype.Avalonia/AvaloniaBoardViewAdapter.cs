using System.Diagnostics.CodeAnalysis;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using BoardPrototype.Core;

namespace BoardPrototype.Desktop;

/// <summary>
/// Unavoidable Avalonia view platform shim from owned, framework-neutral board
/// view descriptors to Avalonia controls. All Avalonia types stay in this
/// host project; render behavior is covered through BoardViewBuilder tests and
/// the native launch check.
/// </summary>
[ExcludeFromCodeCoverage]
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

    public static Control BuildContent(BoardView view)
    {
        ArgumentNullException.ThrowIfNull(view);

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

        var columns = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 12,
            Children = { },
        };
        foreach (var column in view.Columns)
        {
            columns.Children.Add(BuildColumn(column));
        }

        var boardScroll = new ScrollViewer
        {
            Content = columns,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Margin = new Thickness(0, 14, 0, 12),
        };

        var footer = new TextBlock
        {
            Text = view.Footer,
            FontSize = 11,
            Foreground = Muted,
        };

        var layout = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*,Auto"),
            Children = { header, boardScroll, footer },
        };
        Grid.SetRow(header, 0);
        Grid.SetRow(boardScroll, 1);
        Grid.SetRow(footer, 2);

        return new Border
        {
            Background = Background,
            Padding = new Thickness(22),
            Child = layout,
        };
    }

    private static Border BuildColumn(BoardColumnView column)
    {
        var accent = AccentBrush(column.AccentKey);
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
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Children = { label, count },
        };
        Grid.SetColumn(count, 1);

        var stack = new StackPanel { Spacing = 8 };
        stack.Children.Add(new Border
        {
            Height = 3,
            CornerRadius = new CornerRadius(2),
            Background = accent,
            Margin = new Thickness(0, 0, 0, 4),
        });
        stack.Children.Add(header);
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
            foreach (var card in column.Cards)
            {
                stack.Children.Add(BuildCard(card, accent));
            }
        }

        return new Border
        {
            Width = 212,
            VerticalAlignment = VerticalAlignment.Top,
            Background = Panel,
            BorderBrush = Line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(10),
            Child = stack,
        };
    }

    private static Border BuildCard(BoardCardView card, IBrush accent)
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

        return new Border
        {
            Background = Card,
            BorderBrush = Line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10),
            Child = stack,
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
        _ => Muted,
    };
}
