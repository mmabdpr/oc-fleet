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

    public static string Render(FleetBoard board, string format = "text") =>
        Render(board.StatusSummary(), board.Root, board.BoardTasks(), format);

    public static string Render(
        BoardStatusReadModel status,
        string root,
        BoardTasksReadModel tasks,
        string format = "text") =>
        Render(status.Status, root, tasks.Tasks, format);

    internal static string Render(
        BoardStatus status,
        string root,
        IReadOnlyList<BoardTask> tasks,
        string format = "text") => format switch
        {
            "md" => RenderMarkdown(status, root, tasks),
            "html" => RenderHtml(status, root, tasks),
            _ => RenderText(status, root, tasks),
        };

    private static string RenderMarkdown(
        BoardStatus status,
        string root,
        IReadOnlyList<BoardTask> tasks)
    {
        var builder = new StringBuilder();
        builder.Append("# Fleet board — `").Append(Subject(root)).AppendLine("`");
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
        foreach ((TaskStatus column, var label) in Columns)
        {
            BoardTask[] items = tasks.Where(task => task.Status == column).ToArray();
            builder.Append("## ").Append(label).Append(" (").Append(items.Length).AppendLine(")");
            builder.AppendLine();
            if (items.Length == 0)
            {
                builder.AppendLine("_empty_");
            }

            foreach (BoardTask? task in items)
            {
                var marker = task.LeaseExpired ? " ⚠" : string.Empty;
                builder.Append("- **").Append(task.Id).Append("** ").Append(task.Title)
                    .Append(" · `").Append(task.Size.ToDb()).Append("` · ")
                    .Append(task.Risk.ToDb())
                    .Append(" · P").Append(task.Priority)
                    .Append(" · reviews ").Append(task.Approvals).Append('/')
                    .Append(task.ReviewCount).AppendLine(marker);
                if (column == TaskStatus.Blocked && !string.IsNullOrWhiteSpace(task.BlockedReason))
                {
                    builder.Append("  - blocked: ").AppendLine(task.BlockedReason);
                }

                if (task.Deps.Count > 0)
                {
                    builder.Append("  - deps: ").AppendJoin(", ", task.Deps).AppendLine();
                }
            }

            builder.AppendLine();
        }

        return builder.ToString().TrimEnd();
    }

    private static string RenderText(
        BoardStatus status,
        string root,
        IReadOnlyList<BoardTask> tasks)
    {
        var builder = new StringBuilder();
        builder.Append("Fleet — ").AppendLine(root);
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
            builder.Append("Next: ").AppendJoin("; ", status.Reasons).AppendLine();
        }

        foreach ((TaskStatus column, var label) in Columns)
        {
            BoardTask[] items = tasks.Where(task => task.Status == column).ToArray();
            if (items.Length == 0)
            {
                continue;
            }

            builder.AppendLine();
            builder.Append(label).Append(" (").Append(items.Length).AppendLine(")");
            foreach (BoardTask? task in items)
            {
                var suffix = TaskSuffix(task);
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

    private static string TaskSuffix(BoardTask task)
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

        return flags.Count > 0 ? " [" + string.Join("; ", flags) + "]" : string.Empty;
    }

    private static string RenderHtml(
        BoardStatus status,
        string root,
        IReadOnlyList<BoardTask> tasks)
    {
        var cards = new Dictionary<TaskStatus, List<string>>(
            Columns.ToDictionary(column => column.Status, _ => new List<string>()));
        foreach (BoardTask task in tasks)
        {
            if (!cards.TryGetValue(task.Status, out List<string>? list))
            {
                continue;
            }

            list.Add(Card(task));
        }

        var columnHtml = new StringBuilder();
        foreach ((TaskStatus column, var label) in Columns)
        {
            List<string> items = cards[column];
            columnHtml.Append("<section class='column'><header><span>")
                .Append(label)
                .Append("</span><b>")
                .Append(items.Count)
                .Append("</b></header>")
                .Append(items.Count == 0 ? "<p class='empty'>empty</p>" : string.Concat(items))
                .Append("</section>");
        }

        var title = Encode(Subject(root));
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

    private static string Card(BoardTask task)
    {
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
        var blocked = task.Status == TaskStatus.Blocked
            ? $"<div class='blocked'>blocked: {Encode(task.BlockedReason ?? string.Empty)}</div>"
            : string.Empty;
        return
            "<article class='card'>"
            + $"<div class='id'>{Encode(task.Id)} <span class='prio'>P{task.Priority}</span></div>"
            + $"<h3>{Encode(task.Title)}</h3>"
            + $"<div class='badges'>{string.Concat(badges)}</div>"
            + $"<div class='meta'>reviews {task.Approvals}/{task.ReviewCount}</div>"
            + deps
            + blocked
            + "</article>";
    }

    private static string Subject(string root)
    {
        var name = Path.GetFileName(root.TrimEnd(Path.DirectorySeparatorChar));
        return string.IsNullOrWhiteSpace(name) ? root : name;
    }

    private static string Encode(string value) => System.Net.WebUtility.HtmlEncode(value);
}
