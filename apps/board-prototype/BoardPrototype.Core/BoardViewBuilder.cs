using System.Globalization;

namespace BoardPrototype.Core;

/// <summary>
/// Pure render mapping from a board snapshot to framework-neutral view
/// descriptors. Hosts only translate the descriptors, so view behavior stays
/// testable without a UI framework.
/// </summary>
public static class BoardViewBuilder
{
    public static BoardView Build(BoardSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var columns = snapshot.Columns
            .Select(column => new BoardColumnView(
                column.Key,
                column.Label,
                column.Cards.Count,
                column.Cards.Select(Card).ToArray()))
            .ToArray();
        var cardCount = columns.Sum(static column => column.Count);
        var cardLabel = cardCount == 1 ? "card" : "cards";

        return new BoardView(
            $"Fleet board — {snapshot.Subject}",
            snapshot.Subject,
            snapshot.Summary,
            string.Create(
                CultureInfo.InvariantCulture,
                $"Read-only board snapshot · {cardCount} {cardLabel} in {columns.Length} columns"),
            columns);
    }

    private static BoardCardView Card(BoardCardSnapshot card)
    {
        var meta = string.Create(
            CultureInfo.InvariantCulture,
            $"{card.Size} · {card.Risk} · P{card.Priority} · reviews {card.Approvals}/{card.ReviewCount}");
        var details = new List<string>();
        if (card.Dependencies.Count > 0)
        {
            details.Add("deps: " + string.Join(", ", card.Dependencies));
        }

        if (!string.IsNullOrWhiteSpace(card.BlockedReason))
        {
            details.Add("blocked: " + card.BlockedReason);
        }

        var warnings = new List<string>();
        if (card.LeaseExpired)
        {
            warnings.Add("lease expired");
        }

        if (card.Unmerged)
        {
            warnings.Add("unmerged");
        }

        return new BoardCardView(
            card.Id,
            card.Title,
            meta,
            details,
            warnings);
    }
}
