using System.Globalization;

namespace BoardPrototype.Core;

/// <summary>
/// Pure render mapping from a board snapshot and read-only view state to
/// framework-neutral view descriptors. Hosts only translate the descriptors, so
/// view behavior stays testable without a UI framework.
/// </summary>
public static class BoardViewBuilder
{
    public static BoardView Build(BoardSnapshot snapshot) =>
        Build(snapshot, BoardSortModel.Default(), null, null, null);

    public static BoardView Build(
        BoardSnapshot snapshot,
        BoardSortState sort,
        string? filter,
        BoardTaskDetailSnapshot? detail,
        string? error)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(sort);

        var filterQuery = filter ?? string.Empty;
        var trimmedFilter = filterQuery.Trim();
        var hasFilter = trimmedFilter.Length > 0;
        (TopologicalSortResult? topological, string? sortWarning) = BuildTopologicalOrdering(snapshot, sort);
        BoardColumnView[] columns = snapshot.Columns
            .Select(column => BuildColumn(column, sort, filter, topological))
            .ToArray();
        var visibleCount = columns.Sum(static column => column.Count);
        var totalCount = snapshot.Columns.Sum(static column => column.Cards.Count);
        var footer = hasFilter
            ? string.Create(
                CultureInfo.InvariantCulture,
                $"Read-only board snapshot · {visibleCount} {CardLabel(visibleCount)} {MatchVerb(visibleCount)} '{trimmedFilter}' of {totalCount} in {columns.Length} {ColumnLabel(columns.Length)}")
            : string.Create(
                CultureInfo.InvariantCulture,
                $"Read-only board snapshot · {visibleCount} {CardLabel(visibleCount)} in {columns.Length} {ColumnLabel(columns.Length)}");

        return new BoardView(
            $"Fleet board — {snapshot.Subject}",
            snapshot.Subject,
            snapshot.Summary,
            footer,
            SortSummary(sort),
            BoardSortModel.LinkSortsLabel(sort.Sync),
            sort.Sync,
            filterQuery,
            hasFilter,
            string.IsNullOrWhiteSpace(error) ? null : error,
            columns,
            detail is null ? null : BuildDetail(detail),
            sortWarning);
    }

    private static (TopologicalSortResult? Topological, string? Warning) BuildTopologicalOrdering(
        BoardSnapshot snapshot,
        BoardSortState sort)
    {
        var anyTopological = sort.Active?.Key == BoardSortModel.TopologicalKey
            || snapshot.Columns.Any(column =>
                BoardSortModel.Effective(sort, column.Key)?.Key == BoardSortModel.TopologicalKey);
        if (!anyTopological)
        {
            return (null, null);
        }

        TopologicalSortResult topological = BoardSortModel.TopologicalOrder(
            snapshot.Columns.SelectMany(column => column.Cards).ToArray());
        var warning = topological.HasCycle ? BoardSortModel.TopologicalCycleWarning : null;
        return (topological, warning);
    }

    public static BoardView Placeholder(
        string boardName,
        string statusLine,
        string? error,
        BoardSortState? sort = null,
        string? filter = null)
    {
        ArgumentNullException.ThrowIfNull(boardName);
        ArgumentNullException.ThrowIfNull(statusLine);
        BoardSortState currentSort = sort ?? BoardSortModel.Default();
        string filterQuery = filter ?? string.Empty;
        string trimmedFilter = filterQuery.Trim();
        return new BoardView(
            $"Fleet board — {boardName}",
            boardName,
            statusLine,
            "Read-only board snapshot",
            SortSummary(currentSort),
            BoardSortModel.LinkSortsLabel(currentSort.Sync),
            currentSort.Sync,
            filterQuery,
            trimmedFilter.Length > 0,
            string.IsNullOrWhiteSpace(error) ? null : error,
            [],
            null);
    }

    private static BoardColumnView BuildColumn(
        BoardColumnSnapshot column,
        BoardSortState sort,
        string? filter,
        TopologicalSortResult? topological)
    {
        BoardSort? effective = BoardSortModel.Effective(sort, column.Key);
        IReadOnlyList<BoardCardSnapshot> visible = BoardFilter.Cards(column.Cards, filter);
        IReadOnlyList<BoardCardSnapshot> sorted = effective?.Key == BoardSortModel.TopologicalKey
            && topological is not null
            ? BoardSortModel.SortCardsByTopological(visible, topological)
            : BoardSortModel.SortCards(visible, effective);
        var selectedKey = effective?.Key ?? BoardSortModel.DefaultChoice;
        var sortLabel = effective is null ? "Sort" : BoardSortModel.Label(effective.Key);
        var fixedDirection = effective is not null && BoardSortModel.IsFixedDirection(effective.Key);
        var directionHint = effective is null || fixedDirection
            ? string.Empty
            : BoardSortModel.DirectionHint(effective.Direction);
        BoardSortOptionView[] options = BoardSortModel.ChoicesFor(column.Key)
            .Select(choice => new BoardSortOptionView(
                choice.Key,
                choice.Label,
                string.Equals(choice.Key, selectedKey, StringComparison.Ordinal)))
            .ToArray();

        return new BoardColumnView(
            column.Key,
            column.Label,
            sorted.Count,
            BoardSortModel.DialogTitle(column.Key),
            sortLabel,
            directionHint,
            options,
            sorted.Select(Card).ToArray(),
            !fixedDirection);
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

    private static string SortSummary(BoardSortState sort)
    {
        if (sort.Active is null)
        {
            return $"Sort: {BoardSortModel.Label(BoardSortModel.DefaultChoice)}";
        }

        if (BoardSortModel.IsFixedDirection(sort.Active.Key))
        {
            return $"Sort: {BoardSortModel.Label(sort.Active.Key)}";
        }

        return $"Sort: {BoardSortModel.Label(sort.Active.Key)} {BoardSortModel.DirectionHint(sort.Active.Direction)}";
    }

    private static string CardLabel(int count) => count == 1 ? "card" : "cards";

    private static string MatchVerb(int count) => count == 1 ? "matches" : "match";

    private static string ColumnLabel(int count) => count == 1 ? "column" : "columns";

    private static BoardTaskDetailView BuildDetail(BoardTaskDetailSnapshot detail)
    {
        BoardDetailMetaGroupView[] metaGroups = BuildMetaGroups(detail);
        List<BoardDetailSectionView> sections = [];
        AddTextSections(sections, detail);
        AddRelationSections(sections, detail);
        AddHistorySections(sections, detail);
        AddTrackingSections(sections, detail);
        return new BoardTaskDetailView(detail.Id, detail.Status, detail.Title, metaGroups, sections);
    }

    private static BoardDetailMetaGroupView[] BuildMetaGroups(BoardTaskDetailSnapshot detail)
    {
        BoardDetailFieldView[] fields = new[]
        {
            new BoardDetailFieldView("Priority", $"P{detail.Priority.ToString(CultureInfo.InvariantCulture)}"),
            new BoardDetailFieldView("Size", ValueOrDash(detail.Size)),
            new BoardDetailFieldView("Risk", ValueOrDash(detail.Risk)),
            new BoardDetailFieldView("Parent", ValueOrDash(detail.ParentId)),
            new BoardDetailFieldView("Owner", ValueOrDash(detail.Owner)),
            new BoardDetailFieldView("Lease", FormatWhen(detail.LeaseUntil)),
            new BoardDetailFieldView("Created", FormatWhen(detail.CreatedAt)),
            new BoardDetailFieldView("Updated", FormatWhen(detail.UpdatedAt)),
            new BoardDetailFieldView("Completed", FormatWhen(detail.CompletedAt)),
            new BoardDetailFieldView("Integrated", FormatWhen(detail.IntegratedAt)),
            new BoardDetailFieldView("Head", HeadValue(detail.HeadSha)),
            new BoardDetailFieldView("Branch", ValueOrDash(detail.Branch)),
            new BoardDetailFieldView("Touches", ValueOrDash(string.Join(", ", detail.Touches))),
            new BoardDetailFieldView("Attempts", detail.Attempts.ToString(CultureInfo.InvariantCulture)),
            new BoardDetailFieldView("Remote reference", ValueOrDash(detail.SyncReference)),
        };
        BoardDetailMetaGroupView[] metaGroups = new[]
        {
            new BoardDetailMetaGroupView("task", "Task", fields[..6]),
            new BoardDetailMetaGroupView("timeline", "Timeline", fields[6..10]),
            new BoardDetailMetaGroupView("code", "Code", fields[10..13]),
            new BoardDetailMetaGroupView("tracking", "Tracking", fields[13..]),
        };
        return metaGroups;
    }

    private static void AddTextSections(
        List<BoardDetailSectionView> sections,
        BoardTaskDetailSnapshot detail)
    {
        if (!string.IsNullOrWhiteSpace(detail.BlockedReason))
        {
            sections.Add(new BoardDetailSectionView("blocked", "BLOCKED", [detail.BlockedReason]));
        }

        if (!string.IsNullOrWhiteSpace(detail.Acceptance))
        {
            sections.Add(new BoardDetailSectionView("acceptance", "Acceptance criteria", [detail.Acceptance]));
        }

        if (!string.IsNullOrWhiteSpace(detail.Checkpoint))
        {
            sections.Add(new BoardDetailSectionView("checkpoint", "Checkpoint", [detail.Checkpoint]));
        }

        if (!string.IsNullOrWhiteSpace(detail.Body))
        {
            sections.Add(new BoardDetailSectionView("description", "Description", [detail.Body]));
        }
    }

    private static void AddRelationSections(
        List<BoardDetailSectionView> sections,
        BoardTaskDetailSnapshot detail)
    {
        if (detail.Attachments.Count > 0)
        {
            sections.Add(new BoardDetailSectionView(
                "attachments",
                $"Attachments ({detail.Attachments.Count.ToString(CultureInfo.InvariantCulture)})",
                detail.Attachments
                    .Select(attachment => string.Create(
                        CultureInfo.InvariantCulture,
                        $"{attachment.DisplayName} · {attachment.MediaType} · {attachment.ByteSize} bytes · {attachment.StoragePath}"))
                    .ToArray()));
        }

        if (detail.Dependencies.Count > 0)
        {
            sections.Add(new BoardDetailSectionView(
                "dependencies",
                $"Dependencies ({detail.Dependencies.Count.ToString(CultureInfo.InvariantCulture)})",
                detail.Dependencies.Select(dependency => "depends on " + dependency).ToArray()));
        }

        if (detail.Children.Count > 0)
        {
            sections.Add(new BoardDetailSectionView(
                "children",
                $"Children ({detail.Children.Count.ToString(CultureInfo.InvariantCulture)})",
                detail.Children
                    .Select(child => $"{child.Id} · {child.Status} · {child.Title}")
                    .ToArray()));
        }
    }

    private static void AddHistorySections(
        List<BoardDetailSectionView> sections,
        BoardTaskDetailSnapshot detail)
    {
        if (detail.Reviews.Count > 0)
        {
            sections.Add(new BoardDetailSectionView(
                "reviews",
                $"Reviews ({detail.Reviews.Count.ToString(CultureInfo.InvariantCulture)})",
                ReviewLines(detail.Reviews)));
        }

        if (detail.Verifications.Count > 0)
        {
            sections.Add(new BoardDetailSectionView(
                "verification",
                $"Verification ({detail.Verifications.Count.ToString(CultureInfo.InvariantCulture)})",
                detail.Verifications
                    .Select(verification => $"{verification.Status} · {verification.At} · {verification.Evidence}")
                    .ToArray()));
        }
    }

    private static List<string> ReviewLines(IReadOnlyList<BoardReviewSnapshot> reviews)
    {
        List<string> lines = [];
        foreach (BoardReviewSnapshot review in reviews)
        {
            lines.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"{review.Verdict} · {review.ModelFamily} · {review.At} · {review.Summary}"));
            if (!string.IsNullOrWhiteSpace(review.Findings))
            {
                lines.Add("findings: " + review.Findings);
            }
        }

        return lines;
    }

    private static void AddTrackingSections(
        List<BoardDetailSectionView> sections,
        BoardTaskDetailSnapshot detail)
    {
        if (detail.SyncReference is not null)
        {
            sections.Add(new BoardDetailSectionView("sync", "Remote sync", [ValueOrDash(detail.SyncReference)]));
        }

        if (detail.Delivery is not null)
        {
            sections.Add(new BoardDetailSectionView("delivery", "Delivery", DeliveryLines(detail.Delivery)));
        }

        if (detail.Activity.Count > 0)
        {
            sections.Add(new BoardDetailSectionView(
                "activity",
                $"Activity ({detail.Activity.Count.ToString(CultureInfo.InvariantCulture)})",
                detail.Activity
                    .Select(activity =>
                    {
                        var actor = activity.Actor ?? "system";
                        var line = $"{activity.Kind} · {actor} · {activity.At}";
                        return string.IsNullOrWhiteSpace(activity.Data)
                            ? line
                            : string.Create(CultureInfo.InvariantCulture, $"{line} · {activity.Data}");
                    })
                    .ToArray()));
        }
    }

    private static string HeadValue(string? headSha)
    {
        var value = ValueOrDash(headSha);
        return value.Length <= 16 ? value : $"{value.AsSpan(0, 15)}…";
    }

    private static IReadOnlyList<string> DeliveryLines(BoardDeliverySnapshot delivery)
    {
        var parts = new List<string>();
        if (delivery.PullRequestNumber is int number)
        {
            parts.Add("PR/MR #" + number.ToString(CultureInfo.InvariantCulture));
        }

        if (!string.IsNullOrWhiteSpace(delivery.Url))
        {
            parts.Add(delivery.Url);
        }

        parts.Add("branch " + delivery.Branch);
        parts.Add(string.Create(
            CultureInfo.InvariantCulture,
            $"checks {delivery.ChecksPassing}/{delivery.ChecksTotal} {delivery.ChecksState}"));
        parts.Add("review " + delivery.ReviewState);
        if (!string.IsNullOrWhiteSpace(delivery.Mergeable))
        {
            parts.Add("mergeable " + delivery.Mergeable);
        }

        parts.Add(delivery.Merged ? "merged" : "unmerged");
        return [string.Join(" · ", parts)];
    }

    private static string ValueOrDash(string? value) =>
        string.IsNullOrWhiteSpace(value) ? "—" : value;

    private static string FormatWhen(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "—";
        }

        var formatted = value.Trim().Replace('T', ' ');
        return formatted[^1] == 'Z' ? formatted[..^1] : formatted;
    }
}
