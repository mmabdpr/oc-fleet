using System.Text;

namespace OcFleet.Core;

public static class FleetBoardRenderer
{
    private static readonly (TaskStatus Status, string Label)[] Columns =
    [
        (TaskStatus.Doing, "DOING"),
        (TaskStatus.Ready, "READY"),
        (TaskStatus.Review, "REVIEW"),
        (TaskStatus.Blocked, "BLOCKED"),
        (TaskStatus.Backlog, "BACKLOG"),
        (TaskStatus.Done, "DONE"),
    ];

    public static string Render(FleetBoard board, string format = "text")
    {
        var status = board.StatusSummary();
        var tasks = board.BoardTasks();
        return format switch
        {
            "md" => RenderMarkdown(board, status, tasks),
            "html" => RenderHtml(board, status, tasks),
            _ => RenderText(board, status, tasks),
        };
    }

    private static string RenderMarkdown(
        FleetBoard board,
        BoardStatus status,
        IReadOnlyList<BoardTask> tasks)
    {
        var builder = new StringBuilder();
        builder.Append("# Fleet board — `").Append(Subject(board)).AppendLine("`");
        builder.AppendLine();
        builder.Append("> ")
            .Append("Doing ").Append(status.Wip.Doing).Append('/').Append(status.Wip.Max)
            .Append(" · load ").Append(status.Wip.Load).Append('/').Append(status.Wip.MaxLoad)
            .Append(" (").Append(status.Wip.Mode).Append(')')
            .Append(" · Ready ").Append(status.Counts.Ready)
            .Append(" · Review ").Append(status.Counts.Review)
            .Append(" · Blocked ").Append(status.Counts.Blocked)
            .Append(" · Done ").Append(status.Counts.Done)
            .Append(" (").Append(status.DoneUnintegrated.Count).AppendLine(" unmerged)");
        if (status.Capacity is not null)
        {
            builder.Append("> Capacity: ").AppendLine(status.Capacity.Reason);
        }

        builder.AppendLine();
        foreach (var (column, label) in Columns)
        {
            var items = tasks.Where(task => task.Status == column).ToArray();
            builder.Append("## ").Append(label).Append(" (").Append(items.Length).AppendLine(")");
            builder.AppendLine();
            if (items.Length == 0)
            {
                builder.AppendLine("_empty_");
            }

            foreach (var task in items)
            {
                var marker = task.LeaseExpired ? " ⚠" : string.Empty;
                builder.Append("- **").Append(task.Id).Append("** ").Append(task.Title)
                    .Append(" · `").Append(task.Size.ToDb()).Append("` · ")
                    .Append(task.Risk.ToDb())
                    .Append(" · P").Append(task.Priority)
                    .Append(" · reviews ").Append(task.Approvals).Append('/')
                    .Append(task.ReviewCount).AppendLine(marker);
                if ((column == TaskStatus.Blocked || column == TaskStatus.Cancelled)
                    && !string.IsNullOrWhiteSpace(task.BlockedReason))
                {
                    builder.Append("  - ")
                        .Append(column == TaskStatus.Cancelled ? "cancelled" : "blocked")
                        .Append(": ")
                        .AppendLine(task.BlockedReason);
                }

                if (task.Deps.Count > 0)
                {
                    builder.Append("  - deps: ").AppendLine(string.Join(", ", task.Deps));
                }
            }

            builder.AppendLine();
        }

        return builder.ToString().TrimEnd();
    }

    private static string RenderText(
        FleetBoard board,
        BoardStatus status,
        IReadOnlyList<BoardTask> tasks)
    {
        var builder = new StringBuilder();
        builder.Append("Fleet — ").AppendLine(board.Root);
        builder.Append("Doing ").Append(status.Wip.Doing).Append('/').Append(status.Wip.Max)
            .Append(" · load ").Append(status.Wip.Load).Append('/').Append(status.Wip.MaxLoad)
            .Append(" (").Append(status.Wip.Mode).Append(')')
            .Append(" · Ready ").Append(status.Counts.Ready)
            .Append(" · Review ").Append(status.Counts.Review)
            .Append(" · Blocked ").Append(status.Counts.Blocked)
            .Append(" · Done ").Append(status.Counts.Done)
            .Append(" (").Append(status.DoneUnintegrated.Count).AppendLine(" unmerged)");
        if (status.Capacity is not null)
        {
            builder.Append("Capacity: ").AppendLine(status.Capacity.Reason);
        }

        if (status.Reasons.Count > 0)
        {
            builder.Append("Next: ").AppendLine(string.Join("; ", status.Reasons));
        }

        foreach (var (column, label) in Columns)
        {
            var items = tasks.Where(task => task.Status == column).ToArray();
            if (items.Length == 0)
            {
                continue;
            }

            builder.AppendLine();
            builder.Append(label).Append(" (").Append(items.Length).AppendLine(")");
            foreach (var task in items)
            {
                var flags = new List<string>();
                if (task.LeaseExpired)
                {
                    flags.Add("lease-expired");
                }

                if (task.Deps.Count > 0)
                {
                    flags.Add("deps " + string.Join(",", task.Deps));
                }

                var suffix = flags.Count > 0 ? " [" + string.Join("; ", flags) + "]" : string.Empty;
                builder.Append("  ").Append(task.Id).Append("  ")
                    .Append(FleetValues.Shorten(task.Title, 58).PadRight(58)).Append("  ")
                    .Append(task.Size.ToDb().PadRight(2)).Append("  ")
                    .Append(task.Risk.ToDb().PadRight(8)).Append("  r")
                    .Append(task.Approvals).Append('/').Append(task.ReviewCount).AppendLine(suffix);
                if (column == TaskStatus.Blocked && !string.IsNullOrWhiteSpace(task.BlockedReason))
                {
                    builder.Append("        blocked: ")
                        .AppendLine(FleetValues.Shorten(task.BlockedReason, 90));
                }
            }
        }

        return builder.ToString().TrimEnd();
    }

    private static string RenderHtml(
        FleetBoard board,
        BoardStatus status,
        IReadOnlyList<BoardTask> tasks)
    {
        var cards = new Dictionary<TaskStatus, List<string>>(
            Columns.ToDictionary(column => column.Status, _ => new List<string>()));
        foreach (var task in tasks)
        {
            if (!cards.TryGetValue(task.Status, out var list))
            {
                continue;
            }

            var badges = new List<string>
            {
                $"<span class='badge'>{Encode(task.Size.ToDb())}</span>",
                $"<span class='badge risk-{Encode(task.Risk.ToDb())}'>{Encode(task.Risk.ToDb())}</span>",
            };
            if (task.LeaseExpired)
            {
                badges.Add("<span class='badge warn'>lease expired</span>");
            }

            if (task.Status == TaskStatus.Done && task.IntegratedAt is null)
            {
                badges.Add("<span class='badge warn'>unmerged</span>");
            }

            var deps = task.Deps.Count > 0
                ? $"<div class='meta'>deps: {Encode(string.Join(", ", task.Deps))}</div>"
                : string.Empty;
            var blocked = task.Status is TaskStatus.Blocked or TaskStatus.Cancelled
                ? $"<div class='blocked'>{Encode(task.Status == TaskStatus.Cancelled ? "cancelled" : "blocked")}: {Encode(task.BlockedReason ?? string.Empty)}</div>"
                : string.Empty;
            list.Add(
                "<article class='card'>"
                + $"<div class='id'>{Encode(task.Id)} <span class='prio'>P{task.Priority}</span></div>"
                + $"<h3>{Encode(task.Title)}</h3>"
                + $"<div class='badges'>{string.Join(string.Empty, badges)}</div>"
                + $"<div class='meta'>reviews {task.Approvals}/{task.ReviewCount}</div>"
                + deps
                + blocked
                + "</article>");
        }

        var columnHtml = new StringBuilder();
        foreach (var (column, label) in Columns)
        {
            var items = cards.GetValueOrDefault(column) ?? [];
            columnHtml.Append("<section class='column'><header><span>")
                .Append(label)
                .Append("</span><b>")
                .Append(items.Count)
                .Append("</b></header>")
                .Append(items.Count == 0 ? "<p class='empty'>empty</p>" : string.Concat(items))
                .Append("</section>");
        }

        var title = Encode(Subject(board));
        var generated = Encode(status.GeneratedAt);
        return $$"""
            <!doctype html>
            <html lang="en">
            <head>
            <meta charset="utf-8">
            <meta http-equiv="refresh" content="30">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <title>Fleet board — {{title}}</title>
            <style>
            :root { color-scheme: dark; --bg:#11131a; --panel:#1a1d27; --line:#2b3040; --text:#e6e8ef; --muted:#98a0b3; --accent:#7aa2f7; }
            * { box-sizing:border-box; }
            body { margin:0; font:14px/1.45 -apple-system,BlinkMacSystemFont,"Segoe UI",sans-serif; background:var(--bg); color:var(--text); }
            main { padding:22px; }
            h1 { font-size:20px; margin:0 0 4px; }
            .sub { color:var(--muted); margin-bottom:18px; }
            .board { display:grid; grid-template-columns:repeat(6,minmax(180px,1fr)); gap:12px; align-items:start; overflow-x:auto; }
            .column { background:var(--panel); border:1px solid var(--line); border-radius:10px; padding:10px; min-height:120px; }
            .column header { display:flex; justify-content:space-between; color:var(--muted); font-size:12px; text-transform:uppercase; letter-spacing:.08em; margin-bottom:10px; }
            .card { background:#222634; border:1px solid var(--line); border-radius:8px; padding:10px; margin-bottom:8px; }
            .card h3 { font-size:13px; font-weight:600; margin:4px 0 8px; }
            .id { font:12px ui-monospace,SFMono-Regular,Menlo,monospace; color:var(--accent); }
            .prio { float:right; color:var(--muted); }
            .badges { display:flex; flex-wrap:wrap; gap:4px; margin-bottom:6px; }
            .badge { font-size:10px; padding:1px 5px; border-radius:4px; background:#2c3244; color:var(--muted); }
            .risk-risky { color:#f7768e; } .risk-standard { color:#e0af68; } .risk-trivial { color:#9ece6a; }
            .warn { color:#e0af68; }
            .meta { color:var(--muted); font-size:11px; }
            .blocked { color:#f7768e; font-size:11px; margin-top:4px; }
            .empty { color:#555c70; font-size:12px; }
            @media (max-width:1100px) { .board { grid-template-columns:repeat(3,minmax(180px,1fr)); } }
            </style>
            </head>
            <body><main>
            <h1>Fleet board — {{title}}</h1>
            <div class="sub">Doing {{status.Wip.Doing}}/{{status.Wip.Max}} · load {{status.Wip.Load}}/{{status.Wip.MaxLoad}} ({{status.Wip.Mode}}) · Ready {{status.Counts.Ready}} · Review {{status.Counts.Review}} · Blocked {{status.Counts.Blocked}} · Done {{status.Counts.Done}} ({{status.DoneUnintegrated.Count}} unmerged) · generated {{generated}}</div>
            <div class="board">{{columnHtml}}</div>
            </main></body></html>
            """;
    }

    private static string Subject(FleetBoard board)
    {
        var name = Path.GetFileName(board.Root.TrimEnd(Path.DirectorySeparatorChar));
        return string.IsNullOrWhiteSpace(name) ? board.Root : name;
    }

    private static string Encode(string value) => System.Net.WebUtility.HtmlEncode(value);
}
