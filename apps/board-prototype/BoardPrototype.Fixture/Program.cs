using System.Globalization;
using OcFleet.Core;
using TaskStatus = OcFleet.Core.TaskStatus;

return FixtureProgram.Run(args);

/// <summary>
/// Creates a deterministic demo board database for launch checks, screenshots,
/// and performance measurements. It uses the documented core SQLite schema and
/// entity types; the prototype application itself never invokes this tool and
/// only reads an existing board.
/// </summary>
internal static class FixtureProgram
{
    private const string Now = "2026-01-01T12:00:00Z";
    private const string Earlier = "2026-01-01T09:00:00Z";
    private const string Past = "2026-01-01T00:00:00Z";

    public static int Run(IReadOnlyList<string> args)
    {
        string? root = null;
        for (var index = 0; index < args.Count; index++)
        {
            if (args[index] == "--root" && index + 1 < args.Count)
            {
                root = args[++index];
            }
        }

        if (string.IsNullOrWhiteSpace(root))
        {
            Console.Error.WriteLine("usage: BoardFixture --root <dir>");
            return 2;
        }

        var fullRoot = Path.GetFullPath(root);
        Directory.CreateDirectory(fullRoot);
        var store = new SqliteBoardStore(fullRoot, create: true);
        store.EnsureCreated();
        using var database = store.Create();
        database.Tasks.AddRange(
            Task("T-0101", "Stream board snapshots into the native shell", TaskStatus.Doing, TaskSize.S, TaskRisk.Standard, 10, 2, now: "2026-01-01T08:00:00Z", owner: "worker", leaseUntil: Past, attempts: 1, headSha: "a101"),
            Task("T-0102", "Measure idle RSS and CPU on macOS", TaskStatus.Doing, TaskSize.M, TaskRisk.Standard, 20, 2, now: "2026-01-01T08:10:00Z", owner: "worker", headSha: "a102"),
            Task("T-0105", "Compare AOT and trimming support", TaskStatus.Review, TaskSize.M, TaskRisk.Standard, 15, 2, now: "2026-01-01T08:20:00Z", owner: "worker", headSha: "a105"),
            Task("T-0103", "Add startup timing to the launch check", TaskStatus.Ready, TaskSize.Xs, TaskRisk.Trivial, 30, 1, now: "2026-01-01T08:30:00Z"),
            Task("T-0104", "Render empty columns cleanly", TaskStatus.Ready, TaskSize.S, TaskRisk.Standard, 40, 2, now: "2026-01-01T08:40:00Z"),
            Task("T-0106", "Package a signed macOS app bundle", TaskStatus.Blocked, TaskSize.M, TaskRisk.Standard, 25, 2, now: "2026-01-01T08:50:00Z", blockedReason: "signing identity is not configured"),
            Task("T-0107", "Capture a Linux window smoke test", TaskStatus.Blocked, TaskSize.S, TaskRisk.Standard, 45, 2, now: "2026-01-01T09:00:00Z", blockedReason: "no Linux runner is available"),
            Task("T-0108", "Add a refresh interval preference", TaskStatus.Backlog, TaskSize.S, TaskRisk.Trivial, 60, 1, now: "2026-01-01T09:10:00Z"),
            Task("T-0109", "Add the read-only snapshot projection", TaskStatus.Done, TaskSize.S, TaskRisk.Standard, 35, 1, now: "2026-01-01T09:20:00Z", completedAt: "2026-01-01T11:00:00Z", integratedAt: "2026-01-01T11:15:00Z", headSha: "a109"),
            Task("T-0110", "Document measured board budgets", TaskStatus.Done, TaskSize.S, TaskRisk.Standard, 50, 1, now: "2026-01-01T09:30:00Z", completedAt: "2026-01-01T11:30:00Z", headSha: "a110"));
        database.Dependencies.AddRange(
            new DependencyEntity { TaskId = "T-0102", DependsOn = "T-0101" },
            new DependencyEntity { TaskId = "T-0103", DependsOn = "T-0102" },
            new DependencyEntity { TaskId = "T-0107", DependsOn = "T-0103" });
        database.Reviews.AddRange(
            Review("T-0105", "a105", "primary"),
            Review("T-0105", "a105", "secondary"),
            Review("T-0109", "a109", "primary"),
            Review("T-0110", "a110", "primary"));
        database.SetMeta("schema", FleetInitializer.SchemaVersion.ToString(CultureInfo.InvariantCulture));
        database.SetMeta("base_branch", "main");
        database.SetMeta("next_task", "111");
        database.SetMeta("current_iteration", "1");
        database.SetMeta("initialized_at", Earlier);
        database.LogEvent(new FixedClock(), null, "init", "fixture", new { base_branch = "main" });
        database.SaveChanges();

        Console.WriteLine("fixture board ready with 10 tasks");
        return 0;
    }

    private static TaskEntity Task(
        string id,
        string title,
        TaskStatus status,
        TaskSize size,
        TaskRisk risk,
        int priority,
        int reviewCount,
        string now,
        string? owner = null,
        string? leaseUntil = null,
        int attempts = 0,
        string? blockedReason = null,
        string? completedAt = null,
        string? integratedAt = null,
        string? headSha = null) =>
        new()
        {
            Id = id,
            Title = title,
            Body = string.Empty,
            Status = status,
            Priority = priority,
            Size = size,
            Risk = risk,
            ReviewCount = reviewCount,
            VerifyRequired = false,
            Iteration = 1,
            Acceptance = "Acceptance criteria recorded for the demo task.",
            TouchesJson = "[]",
            CreatedAt = now,
            UpdatedAt = Now,
            Owner = owner,
            LeaseUntil = leaseUntil,
            Attempts = attempts,
            BlockedReason = blockedReason,
            CompletedAt = completedAt,
            IntegratedAt = integratedAt,
            HeadSha = headSha,
        };

    private static ReviewEntity Review(string taskId, string headSha, string family) =>
        new()
        {
            TaskId = taskId,
            At = Now,
            ModelFamily = family,
            ModelId = null,
            Verdict = ReviewVerdict.Approve,
            Summary = "Approved for the demo board.",
            Findings = string.Empty,
            HeadSha = headSha,
        };

    private sealed class FixedClock : IClock
    {
        public DateTimeOffset UtcNow => DateTimeOffset.Parse(Now, CultureInfo.InvariantCulture);

        public void Sleep(TimeSpan duration)
        {
        }
    }
}
