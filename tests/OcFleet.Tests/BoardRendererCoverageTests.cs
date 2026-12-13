using OcFleet.Core;
using TaskStatus = OcFleet.Core.TaskStatus;

namespace OcFleet.Tests;

public sealed class BoardRendererCoverageTests
{
    [Fact]
    public void TextEmptyBoardRendersOnlyHeader()
    {
        var text = FleetBoardRenderer.Render(Status(), "/board", []);

        Assert.Equal(
            "Fleet — /board\n"
            + "Doing 0/0 · load 0/0 (auto) · Ready 0 · Review 0 · Blocked 0 · Done 0 (0 unmerged)",
            text);
    }

    [Fact]
    public void TextBoardRendersEveryColumnFlagsDependenciesAndBlockedReasons()
    {
        var status = Status(
            counts: new StatusCounts
            {
                Doing = 2,
                Ready = 1,
                Review = 1,
                Blocked = 1,
                Backlog = 1,
                Done = 1,
                Cancelled = 1,
            },
            wip: new WipStatus { Doing = 2, Max = 4, Load = 3, MaxLoad = 8, Mode = "auto" },
            capacity: Capacity("capacity ok"),
            reasons: ["tick needed", "two ready"],
            done: [new DoneTask { Id = "T-0007", Title = "Done one" }]);
        var tasks = new[]
        {
            Item(
                "T-0001",
                "Doing one",
                TaskStatus.Doing,
                size: TaskSize.M,
                priority: 10,
                deps: ["T-0000"],
                leaseExpired: true),
            Item(
                "T-0002",
                "Doing two",
                TaskStatus.Doing,
                size: TaskSize.Xs,
                risk: TaskRisk.Trivial,
                priority: 20,
                approvals: 1,
                reviewCount: 2),
            Item("T-0003", "Ready one", TaskStatus.Ready, priority: 30),
            Item(
                "T-0004",
                "Review one",
                TaskStatus.Review,
                size: TaskSize.M,
                risk: TaskRisk.Risky,
                priority: 40,
                approvals: 1,
                reviewCount: 2),
            Item(
                "T-0005",
                "Blocked one",
                TaskStatus.Blocked,
                priority: 50,
                blockedReason: "waiting on CI",
                deps: ["T-0003"]),
            Item(
                "T-0006",
                "Backlog one",
                TaskStatus.Backlog,
                size: TaskSize.L,
                risk: TaskRisk.Trivial,
                priority: 60,
                reviewCount: 0),
            Item(
                "T-0007",
                "Done one",
                TaskStatus.Done,
                size: TaskSize.Xs,
                priority: 70,
                approvals: 2,
                reviewCount: 2,
                integratedAt: DateTimeOffset.UnixEpoch),
            Item("T-0008", "Cancelled one", TaskStatus.Cancelled, blockedReason: "obsolete"),
        };

        var text = FleetBoardRenderer.Render(status, "/board", tasks);

        Assert.Equal(
            string.Join(
                '\n',
                [
                    "Fleet — /board",
                    "Doing 2/4 · load 3/8 (auto) · Ready 1 · Review 1 · Blocked 1 · Done 1 (1 unmerged)",
                    "Capacity: capacity ok",
                    "Next: tick needed; two ready",
                    string.Empty,
                    "DOING (2)",
                    TextRow("T-0001", "Doing one", "M", "standard", 0, 1, " [lease-expired; deps T-0000]"),
                    TextRow("T-0002", "Doing two", "XS", "trivial", 1, 2),
                    string.Empty,
                    "READY (1)",
                    TextRow("T-0003", "Ready one", "S", "standard", 0, 1),
                    string.Empty,
                    "REVIEW (1)",
                    TextRow("T-0004", "Review one", "M", "risky", 1, 2),
                    string.Empty,
                    "BLOCKED (1)",
                    TextRow("T-0005", "Blocked one", "S", "standard", 0, 1, " [deps T-0003]"),
                    "        blocked: waiting on CI",
                    string.Empty,
                    "BACKLOG (1)",
                    TextRow("T-0006", "Backlog one", "L", "trivial", 0, 0),
                    string.Empty,
                    "DONE (1)",
                    TextRow("T-0007", "Done one", "XS", "standard", 2, 2),
                ]),
            text);
        Assert.DoesNotContain("T-0008", text, StringComparison.Ordinal);
    }

    [Fact]
    public void TextBlockedTasksWithoutUsableReasonOmitTheBlockedLine()
    {
        var tasks = new[]
        {
            Item("T-0001", "No reason", TaskStatus.Blocked, blockedReason: null),
            Item("T-0002", "Blank reason", TaskStatus.Blocked, blockedReason: "   "),
        };

        var text = FleetBoardRenderer.Render(Status(), "/board", tasks);

        Assert.Contains("BLOCKED (2)", text, StringComparison.Ordinal);
        Assert.DoesNotContain("blocked:", text, StringComparison.Ordinal);
    }

    [Fact]
    public void MarkdownEmptyBoardListsEveryColumnAsEmpty()
    {
        var markdown = FleetBoardRenderer.Render(Status(), "/repo", [], "md");

        Assert.StartsWith("# Fleet board — `repo`\n\n> Doing 0/0", markdown, StringComparison.Ordinal);
        foreach (var label in new[] { "DOING", "READY", "REVIEW", "BLOCKED", "BACKLOG", "DONE" })
        {
            Assert.Contains($"## {label} (0)\n\n_empty_", markdown, StringComparison.Ordinal);
        }

        Assert.DoesNotContain("Capacity:", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public void MarkdownBoardRendersDetailsAndSkipsCancelledTasks()
    {
        var status = Status(
            counts: new StatusCounts
            {
                Doing = 1,
                Ready = 1,
                Review = 1,
                Blocked = 2,
                Backlog = 1,
                Done = 1,
                Cancelled = 1,
            },
            wip: new WipStatus { Doing = 1, Max = 3, Load = 2, MaxLoad = 6, Mode = "auto" },
            capacity: Capacity("capacity ok"),
            done: [new DoneTask { Id = "T-0007", Title = "Done one" }]);
        var tasks = new[]
        {
            Item(
                "T-0001",
                "Doing one",
                TaskStatus.Doing,
                size: TaskSize.M,
                priority: 10,
                deps: ["T-0000"],
                leaseExpired: true),
            Item("T-0002", "Ready one", TaskStatus.Ready, priority: 20),
            Item(
                "T-0003",
                "Review one",
                TaskStatus.Review,
                size: TaskSize.M,
                risk: TaskRisk.Risky,
                priority: 30,
                approvals: 1,
                reviewCount: 2),
            Item(
                "T-0004",
                "Blocked one",
                TaskStatus.Blocked,
                priority: 40,
                blockedReason: "waiting on CI",
                deps: ["T-0002"]),
            Item("T-0005", "Blocked silent", TaskStatus.Blocked, priority: 50, blockedReason: null),
            Item(
                "T-0006",
                "Backlog one",
                TaskStatus.Backlog,
                size: TaskSize.L,
                risk: TaskRisk.Trivial,
                priority: 60,
                reviewCount: 0),
            Item(
                "T-0007",
                "Done one",
                TaskStatus.Done,
                size: TaskSize.Xs,
                priority: 70,
                approvals: 2,
                reviewCount: 2,
                integratedAt: DateTimeOffset.UnixEpoch),
            Item("T-0008", "Cancelled one", TaskStatus.Cancelled, blockedReason: "obsolete"),
        };

        var markdown = FleetBoardRenderer.Render(status, "/repo", tasks, "md");

        Assert.Equal(
            string.Join(
                '\n',
                [
                    "# Fleet board — `repo`",
                    string.Empty,
                    "> Doing 1/3 · load 2/6 (auto) · Ready 1 · Review 1 · Blocked 2 · Done 1 (1 unmerged)",
                    "> Capacity: capacity ok",
                    string.Empty,
                    "## DOING (1)",
                    string.Empty,
                    "- **T-0001** Doing one · `M` · standard · P10 · reviews 0/1 ⚠",
                    "  - deps: T-0000",
                    string.Empty,
                    "## READY (1)",
                    string.Empty,
                    "- **T-0002** Ready one · `S` · standard · P20 · reviews 0/1",
                    string.Empty,
                    "## REVIEW (1)",
                    string.Empty,
                    "- **T-0003** Review one · `M` · risky · P30 · reviews 1/2",
                    string.Empty,
                    "## BLOCKED (2)",
                    string.Empty,
                    "- **T-0004** Blocked one · `S` · standard · P40 · reviews 0/1",
                    "  - blocked: waiting on CI",
                    "  - deps: T-0002",
                    "- **T-0005** Blocked silent · `S` · standard · P50 · reviews 0/1",
                    string.Empty,
                    "## BACKLOG (1)",
                    string.Empty,
                    "- **T-0006** Backlog one · `L` · trivial · P60 · reviews 0/0",
                    string.Empty,
                    "## DONE (1)",
                    string.Empty,
                    "- **T-0007** Done one · `XS` · standard · P70 · reviews 2/2",
                ]),
            markdown);
        Assert.DoesNotContain("T-0008", markdown, StringComparison.Ordinal);
        Assert.DoesNotContain("cancelled", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public void SubjectFallsBackToTheRootWhenItHasNoName()
    {
        var markdown = FleetBoardRenderer.Render(Status(), "/", [], "md");
        var html = FleetBoardRenderer.Render(Status(), "/", [], "html");

        Assert.StartsWith("# Fleet board — `/`", markdown, StringComparison.Ordinal);
        Assert.Contains("<title>Fleet board — /</title>", html, StringComparison.Ordinal);
    }

    [Fact]
    public void HtmlEmptyBoardRendersSixEmptyColumns()
    {
        var html = FleetBoardRenderer.Render(Status(), "/repo", [], "html");

        Assert.StartsWith("<!doctype html>", html, StringComparison.Ordinal);
        Assert.Contains("<title>Fleet board — repo</title>", html, StringComparison.Ordinal);
        Assert.Contains(
            "Doing 0/0 · load 0/0 (auto) · Ready 0 · Review 0 · Blocked 0 · Done 0 (0 unmerged) · generated 2026-01-02T03:04:05Z",
            html,
            StringComparison.Ordinal);
        Assert.Equal(6, Occurrences(html, "<section class='column'>"));
        Assert.Equal(6, Occurrences(html, "<p class='empty'>empty</p>"));
    }

    [Fact]
    public void HtmlBoardRendersCardsBadgesDependenciesAndBlockedReasons()
    {
        var status = Status(
            counts: new StatusCounts
            {
                Doing = 1,
                Ready = 1,
                Blocked = 2,
                Done = 2,
            },
            wip: new WipStatus { Doing = 1, Max = 4, Load = 3, MaxLoad = 8, Mode = "auto" },
            done: [new DoneTask { Id = "T-0002", Title = "Done unmerged" }]);
        var tasks = new[]
        {
            Item(
                "T-0001",
                "Doing one",
                TaskStatus.Doing,
                priority: 10,
                deps: ["T-0000"],
                leaseExpired: true),
            Item(
                "T-0002",
                "Done unmerged",
                TaskStatus.Done,
                size: TaskSize.M,
                risk: TaskRisk.Risky,
                priority: 20,
                integratedAt: null),
            Item(
                "T-0003",
                "Done merged",
                TaskStatus.Done,
                size: TaskSize.Xs,
                risk: TaskRisk.Trivial,
                priority: 30,
                integratedAt: DateTimeOffset.UnixEpoch),
            Item(
                "T-0004",
                "Blocked one",
                TaskStatus.Blocked,
                priority: 40,
                blockedReason: "waiting on CI"),
            Item("T-0005", "Blocked silent", TaskStatus.Blocked, priority: 50, blockedReason: null),
            Item("T-0006", "Cancelled one", TaskStatus.Cancelled, blockedReason: "obsolete"),
            Item("T-0007", "Ready one", TaskStatus.Ready, size: TaskSize.L, priority: 60),
        };

        var html = FleetBoardRenderer.Render(status, "/repo", tasks, "html");

        Assert.Contains(
            "Doing 1/4 · load 3/8 (auto) · Ready 1 · Review 0 · Blocked 2 · Done 2 (1 unmerged) · generated 2026-01-02T03:04:05Z",
            html,
            StringComparison.Ordinal);
        Assert.Contains(
            "<article class='card'><div class='id'>T-0001 <span class='prio'>P10</span></div><h3>Doing one</h3>"
            + "<div class='badges'><span class='badge'>S</span><span class='badge risk-standard'>standard</span>"
            + "<span class='badge warn'>lease expired</span></div><div class='meta'>reviews 0/1</div>"
            + "<div class='meta'>deps: T-0000</div></article>",
            html,
            StringComparison.Ordinal);
        Assert.Contains(
            "<article class='card'><div class='id'>T-0002 <span class='prio'>P20</span></div><h3>Done unmerged</h3>"
            + "<div class='badges'><span class='badge'>M</span><span class='badge risk-risky'>risky</span>"
            + "<span class='badge warn'>unmerged</span></div><div class='meta'>reviews 0/1</div></article>",
            html,
            StringComparison.Ordinal);
        Assert.Contains(
            "<article class='card'><div class='id'>T-0003 <span class='prio'>P30</span></div><h3>Done merged</h3>"
            + "<div class='badges'><span class='badge'>XS</span><span class='badge risk-trivial'>trivial</span>"
            + "</div><div class='meta'>reviews 0/1</div></article>",
            html,
            StringComparison.Ordinal);
        Assert.Contains(
            "<article class='card'><div class='id'>T-0004 <span class='prio'>P40</span></div><h3>Blocked one</h3>"
            + "<div class='badges'><span class='badge'>S</span><span class='badge risk-standard'>standard</span>"
            + "</div><div class='meta'>reviews 0/1</div><div class='blocked'>blocked: waiting on CI</div></article>",
            html,
            StringComparison.Ordinal);
        Assert.Contains(
            "<article class='card'><div class='id'>T-0005 <span class='prio'>P50</span></div><h3>Blocked silent</h3>"
            + "<div class='badges'><span class='badge'>S</span><span class='badge risk-standard'>standard</span>"
            + "</div><div class='meta'>reviews 0/1</div><div class='blocked'>blocked: </div></article>",
            html,
            StringComparison.Ordinal);
        Assert.Contains(
            "<header><span>REVIEW</span><b>0</b></header><p class='empty'>empty</p>",
            html,
            StringComparison.Ordinal);
        Assert.Contains("<header><span>DONE</span><b>2</b></header>", html, StringComparison.Ordinal);
        Assert.DoesNotContain("T-0006", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Cancelled one", html, StringComparison.Ordinal);
    }

    [Fact]
    public void HtmlEncodesSubjectTitleDependenciesAndBlockedReason()
    {
        var tasks = new[]
        {
            Item(
                "T-<1>",
                "<b>\"Tom & Jerry\"</b>'",
                TaskStatus.Blocked,
                deps: ["<dep>"],
                blockedReason: "<script>alert('x')</script>"),
        };

        var html = FleetBoardRenderer.Render(Status(), "/repo<&>", tasks, "html");

        Assert.Contains("<title>Fleet board — repo&lt;&amp;&gt;</title>", html, StringComparison.Ordinal);
        Assert.Contains(
            "<h3>&lt;b&gt;&quot;Tom &amp; Jerry&quot;&lt;/b&gt;&#39;</h3>",
            html,
            StringComparison.Ordinal);
        Assert.Contains(
            "<div class='id'>T-&lt;1&gt; <span class='prio'>P50</span></div>",
            html,
            StringComparison.Ordinal);
        Assert.Contains("<div class='meta'>deps: &lt;dep&gt;</div>", html, StringComparison.Ordinal);
        Assert.Contains(
            "<div class='blocked'>blocked: &lt;script&gt;alert(&#39;x&#39;)&lt;/script&gt;</div>",
            html,
            StringComparison.Ordinal);
    }

    [Fact]
    public void PublicRenderDelegatesBoardStateAndOmitsArchivedTasks()
    {
        using var repo = new TempRepo();
        var board = TestBoards.Open(repo.Root);
        _ = board.AddTask(new AddTaskRequest
        {
            Title = "Render me",
            Acceptance = "rendered",
            Touches = ["README.md"],
            Ready = true,
        });
        var archived = board.AddTask(new AddTaskRequest
        {
            Title = "Archived me",
            Acceptance = "archived",
            Touches = ["README.md"],
        });
        _ = board.CancelTask(archived.Id, "obsolete");
        _ = board.ArchiveTask(archived.Id, "obsolete");

        var text = FleetBoardRenderer.Render(board);
        Assert.Contains($"Fleet — {repo.Root}", text, StringComparison.Ordinal);
        Assert.Contains("READY (1)", text, StringComparison.Ordinal);
        Assert.Contains("Render me", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Archived me", text, StringComparison.Ordinal);

        var markdown = FleetBoardRenderer.Render(board, "md");
        Assert.StartsWith("# Fleet board — `", markdown, StringComparison.Ordinal);
        Assert.Contains("## READY (1)", markdown, StringComparison.Ordinal);
        Assert.DoesNotContain(archived.Id, markdown, StringComparison.Ordinal);

        var html = FleetBoardRenderer.Render(board, "html");
        Assert.StartsWith("<!doctype html>", html, StringComparison.Ordinal);
        Assert.Contains("Render me", html, StringComparison.Ordinal);
        Assert.DoesNotContain(archived.Id, html, StringComparison.Ordinal);
        Assert.DoesNotContain("Archived me", html, StringComparison.Ordinal);
    }

    private static BoardStatus Status(
        StatusCounts? counts = null,
        WipStatus? wip = null,
        CapacityStatus? capacity = null,
        IReadOnlyList<string>? reasons = null,
        IReadOnlyList<DoneTask>? done = null) => new()
        {
            Root = "/board",
            Counts = counts ?? new StatusCounts(),
            Wip = wip ?? new WipStatus(),
            Capacity = capacity,
            Reasons = reasons ?? [],
            DoneUnintegrated = done ?? [],
            GeneratedAt = "2026-01-02T03:04:05Z",
        };

    private static CapacityStatus Capacity(string reason) => new()
    {
        Mode = "auto",
        Reason = reason,
    };

    private static BoardTask Item(
        string id,
        string title,
        TaskStatus status,
        TaskSize size = TaskSize.S,
        TaskRisk risk = TaskRisk.Standard,
        int priority = 50,
        int approvals = 0,
        int reviewCount = 1,
        IReadOnlyList<string>? deps = null,
        string? blockedReason = null,
        bool leaseExpired = false,
        DateTimeOffset? integratedAt = null) => new(
            id,
            title,
            status,
            size,
            risk,
            priority,
            approvals,
            reviewCount,
            deps ?? [],
            blockedReason,
            leaseExpired,
            integratedAt,
            null,
            "2026-01-02T03:04:05Z");

    private static string TextRow(
        string id,
        string title,
        string size,
        string risk,
        int approvals,
        int reviews,
        string suffix = "") =>
        $"  {id}  {title.PadRight(58)}  {size.PadRight(2)}  {risk.PadRight(8)}  r{approvals}/{reviews}{suffix}";

    private static int Occurrences(string value, string fragment) =>
        value.Split(fragment, StringSplitOptions.None).Length - 1;

    private sealed class TempRepo : IDisposable
    {
        public TempRepo()
        {
            Root = Path.Combine(Path.GetTempPath(), "oc-fleet-render-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            GitRunner.Ensure(Root, "init", "-q", "--initial-branch=main");
            GitRunner.Ensure(Root, "config", "user.email", "fleet@example.test");
            GitRunner.Ensure(Root, "config", "user.name", "Fleet Test");
            _ = FleetInitializer.Initialize(Root, TestClocks.Real(), new SystemGitProbe(), TestFiles.FileSystem);
        }

        public string Root { get; }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Root, recursive: true);
            }
            catch (IOException)
            {
                // Best effort.
            }
        }
    }
}
