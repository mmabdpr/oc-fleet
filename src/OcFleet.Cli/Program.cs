using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using OcFleet.Core;
using TaskStatus = OcFleet.Core.TaskStatus;

[assembly: InternalsVisibleTo("OcFleet.Tests")]

namespace OcFleet.Cli;

internal static class Program
{
    internal const string Version = "0.2.0";

    internal static int Main(string[] args) => Composition.CreateHost().Run(args);
}

/// <summary>Parses arguments, dispatches commands, and renders results.</summary>
internal sealed class CliHost(
    ICliConsole console,
    ICliEnvironment environment,
    IRootLocator roots,
    IBoardSource boards,
    IFleetInitializerPort initializer,
    IQuotaPort quota,
    IDoctorPort doctor,
    IBackupQueryPort backupQueries,
    IBackupCommandPort backupCommands)
{
    private static readonly HashSet<string> ValueOptions = new(StringComparer.Ordinal)
    {
        "root", "base-branch", "wip", "dep", "parent", "accept", "touches", "size",
        "risk", "priority", "iteration", "review", "verify", "body", "status", "limit",
        "format", "write", "owner", "session", "lease", "minutes", "note", "next",
        "summary", "head", "evidence", "test", "family", "model", "verdict",
        "findings", "degraded-review", "task", "reason", "text", "why", "max-age", "for-review",
    };

    private static readonly HashSet<string> FlagOptions = new(StringComparer.Ordinal)
    {
        "json", "force", "ready", "no-ready", "reviews", "auto", "promote",
        "no-promote", "no-conflict-tasks", "dry-run", "irreversible", "list",
        "refresh", "help", "version", "no-extend", "include-config", "replace", "verify-only",
    };

    internal int Run(string[] args)
    {
        try
        {
            var parsed = Parse(args);
            if (parsed.GetFlag("version"))
            {
                console.WriteLine($"fleetctl {Program.Version}");
                return 0;
            }

            if (string.IsNullOrWhiteSpace(parsed.Command) || parsed.GetFlag("help"))
            {
                PrintHelp();
                return 0;
            }

            return parsed.Command switch
            {
                "init" => Init(parsed),
                "add" => Add(parsed),
                "refine" => Refine(parsed),
                "dep" => Dependency(parsed),
                "list" => List(parsed),
                "show" => Show(parsed),
                "board" => Board(parsed),
                "claim-next" => ClaimNext(parsed),
                "claim" => Claim(parsed),
                "attach" => Attach(parsed),
                "heartbeat" => Heartbeat(parsed),
                "checkpoint" => Checkpoint(parsed),
                "handoff" => Handoff(parsed),
                "submit" => Submit(parsed),
                "review" => Review(parsed),
                "verify" => Verify(parsed),
                "finish" => Finish(parsed),
                "integrate" => Integrate(parsed),
                "gc" => GarbageCollect(parsed),
                "block" => Block(parsed),
                "unblock" => Unblock(parsed),
                "retry" => Retry(parsed),
                "recover" => Recover(parsed),
                "assume" => Assume(parsed),
                "stats" => Stats(parsed),
                "quota" => Quota(parsed),
                "status" => Status(parsed),
                "doctor" => Doctor(parsed),
                "export" => Export(parsed),
                "import" => Import(parsed),
                _ => throw new FleetException($"unknown command {parsed.Command}", "unknown_command"),
            };
        }
        catch (FleetException exception)
        {
            if (HasJson(args))
            {
                EmitJson(new { error = exception.Message, code = exception.Code, codes = exception.AlsoCodes.Prepend(exception.Code) });
            }
            else
            {
                console.WriteErrorLine($"fleetctl: {exception.Message}");
            }

            return 1;
        }
        catch (JsonException exception)
        {
            console.WriteErrorLine($"fleetctl: invalid JSON input: {exception.Message}");
            return 1;
        }
    }

    private int Init(Parsed parsed)
    {
        var root = parsed.Get("root") is { } explicitRoot
            ? Path.GetFullPath(FleetRoot.ExpandHome(explicitRoot))
            : Path.GetFullPath(environment.CurrentDirectory);
        var result = initializer.Initialize(
            root,
            parsed.Get("base-branch"),
            parsed.GetInt("wip"),
            parsed.GetFlag("force"));
        var wip = result.WipDoing == 0 ? "auto" : result.WipDoing.ToString(CultureInfo.InvariantCulture);
        Emit(
            parsed,
            result,
            $"Initialized fleet at {result.Root} (base {result.BaseBranch}, WIP {wip}).");
        return 0;
    }

    private int Add(Parsed parsed)
    {
        var board = OpenBoard(parsed);
        var task = board.AddTask(new AddTaskRequest
        {
            Title = parsed.Positional(0, "title"),
            Body = parsed.Get("body") ?? string.Empty,
            Acceptance = parsed.Get("accept") ?? string.Empty,
            Touches = parsed.Get("touches") is { } touchText
                ? FleetValues.NormalizeTouches(touchText)
                : null,
            Size = parsed.Get("size") is { } size ? FleetValues.ParseSize(size) : TaskSize.S,
            Risk = parsed.Get("risk") is { } risk ? FleetValues.ParseRisk(risk) : TaskRisk.Standard,
            Priority = parsed.GetInt("priority") ?? 50,
            Iteration = parsed.GetInt("iteration"),
            ParentId = parsed.Get("parent"),
            DependsOn = parsed.GetMany("dep"),
            ReviewCount = parsed.GetInt("review"),
            VerifyRequired = parsed.GetInt("verify") is { } verify ? verify != 0 : null,
            Ready = parsed.GetFlag("ready"),
        });
        Emit(parsed, task, $"{task.Id} created ({task.Status.ToDb()}): {task.Title}");
        return 0;
    }

    private int Refine(Parsed parsed)
    {
        var board = OpenBoard(parsed);
        var id = parsed.Positional(0, "id");
        var changes = new UpdateTaskRequest
        {
            Acceptance = parsed.Get("accept"),
            Touches = parsed.Get("touches") is { } touches ? FleetValues.NormalizeTouches(touches) : null,
            Size = parsed.Get("size") is { } size ? FleetValues.ParseSize(size) : null,
            Risk = parsed.Get("risk") is { } risk ? FleetValues.ParseRisk(risk) : null,
            Priority = parsed.GetInt("priority"),
            Iteration = parsed.GetInt("iteration"),
            ReviewCount = parsed.GetInt("review"),
            VerifyRequired = parsed.GetInt("verify") is { } verify ? verify != 0 : null,
            Body = parsed.Get("body"),
        };
        var task = board.Refine(id, !parsed.GetFlag("no-ready"), changes: changes);
        Emit(parsed, task, TaskHuman(task));
        return 0;
    }

    private int Dependency(Parsed parsed)
    {
        var board = OpenBoard(parsed);
        var task = board.AddDependency(parsed.Positional(0, "id"), parsed.Positional(1, "depends_on"));
        Emit(parsed, task, $"{task.Id} now depends on {parsed.Positional(1, "depends_on")}");
        return 0;
    }

    private int List(Parsed parsed)
    {
        var board = OpenBoard(parsed);
        TaskStatus? status = parsed.Get("status") is { } value ? FleetValues.ParseStatus(value) : null;
        var tasks = board.ListTasks(status, parsed.GetFlag("ready"), parsed.GetInt("limit"));
        if (parsed.GetFlag("json"))
        {
            EmitJson(tasks);
        }
        else
        {
            console.WriteLine(string.Join(
                Environment.NewLine,
                tasks.Select(task => $"{task.Id}  {task.Status.ToDb(),-8} {task.Title}")));
        }

        return 0;
    }

    private int Show(Parsed parsed)
    {
        var board = OpenBoard(parsed);
        var reviews = parsed.GetFlag("reviews");
        var task = board.GetTask(parsed.Positional(0, "id"), reviews);
        Emit(parsed, task, TaskHuman(task, reviews));
        return 0;
    }

    private int Board(Parsed parsed)
    {
        var board = OpenBoard(parsed);
        var text = board.Render(parsed.Get("format") ?? "text");
        if (parsed.Get("write") is { } write)
        {
            var path = Path.IsPathRooted(write)
                ? write
                : Path.Combine(board.Root, write);
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            File.WriteAllText(path, text + Environment.NewLine);
            console.WriteLine(path);
        }
        else
        {
            console.WriteLine(text);
        }

        return 0;
    }

    private int ClaimNext(Parsed parsed)
    {
        var board = OpenBoard(parsed);
        var task = board.ClaimNext(
            parsed.Get("owner") ?? "fleet-worker",
            parsed.Get("session"),
            parsed.GetInt("lease"));
        if (task is null)
        {
            Emit(
                parsed,
                new { claimed = (FleetTask?)null, reason = "no eligible ready task" },
                "no eligible ready task");
            return 0;
        }

        Emit(parsed, task, $"claimed {task.Id} -> {task.Worktree} ({task.Branch})");
        return 0;
    }

    private int Claim(Parsed parsed)
    {
        var board = OpenBoard(parsed);
        var task = board.ClaimTask(
            parsed.Positional(0, "id"),
            parsed.Get("owner") ?? "fleet-worker",
            parsed.Get("session"),
            parsed.GetInt("lease"));
        Emit(parsed, task, $"claimed {task.Id} -> {task.Worktree}");
        return 0;
    }

    private int Attach(Parsed parsed)
    {
        var board = OpenBoard(parsed);
        var task = board.AttachSession(
            parsed.Positional(0, "id"),
            parsed.Required("session"));
        Emit(parsed, task, $"attached {parsed.Required("session")} to {task.Id}");
        return 0;
    }

    private int Heartbeat(Parsed parsed)
    {
        var board = OpenBoard(parsed);
        var task = board.Heartbeat(parsed.Positional(0, "id"), parsed.GetInt("minutes"));
        Emit(parsed, task, $"{task.Id} lease until {task.LeaseUntil}");
        return 0;
    }

    private int Checkpoint(Parsed parsed)
    {
        var board = OpenBoard(parsed);
        var task = board.Checkpoint(
            parsed.Positional(0, "id"),
            parsed.Required("note"),
            parsed.Get("next") ?? string.Empty,
            extendLease: !parsed.GetFlag("no-extend"));
        Emit(parsed, task, $"checkpoint saved for {task.Id}");
        return 0;
    }

    private int Handoff(Parsed parsed)
    {
        var board = OpenBoard(parsed);
        var next = parsed.Required("next");
        var task = board.Handoff(parsed.Positional(0, "id"), parsed.Required("note"), next);
        Emit(parsed, task, $"{task.Id} handed off; next: {next}");
        return 0;
    }

    private int Submit(Parsed parsed)
    {
        var board = OpenBoard(parsed);
        var task = board.Submit(
            parsed.Positional(0, "id"),
            parsed.Get("summary") ?? string.Empty,
            parsed.Get("head"),
            parsed.Get("evidence") ?? string.Empty,
            parsed.GetMany("test") ?? []);
        Emit(parsed, task, $"{task.Id} submitted for review ({task.HeadSha})");
        return 0;
    }

    private int Review(Parsed parsed)
    {
        var board = OpenBoard(parsed);
        var verdict = FleetValues.ParseVerdict(parsed.Required("verdict"));
        var task = board.RecordReview(
            parsed.Positional(0, "id"),
            parsed.Required("family"),
            verdict,
            parsed.Get("model"),
            parsed.Get("summary") ?? string.Empty,
            parsed.Get("findings") ?? string.Empty,
            parsed.Get("session"));
        Emit(
            parsed,
            task,
            $"{task.Id} review recorded: {verdict.ToDb()} ({task.Approvals}/{task.ReviewCount})");
        return 0;
    }

    private int Verify(Parsed parsed)
    {
        var board = OpenBoard(parsed);
        var status = FleetValues.ParseVerification(parsed.Required("status"));
        var task = board.RecordVerification(
            parsed.Positional(0, "id"),
            status,
            parsed.Get("evidence") ?? string.Empty,
            parsed.Get("session"));
        Emit(parsed, task, $"{task.Id} verification recorded: {status.ToDb()}");
        return 0;
    }

    private int Finish(Parsed parsed)
    {
        var board = OpenBoard(parsed);
        var task = board.Finish(
            parsed.Positional(0, "id"),
            parsed.Get("summary") ?? string.Empty,
            parsed.Get("degraded-review"),
            parsed.GetFlag("force"));
        Emit(parsed, task, $"{task.Id} done");
        return 0;
    }

    private int Integrate(Parsed parsed)
    {
        var board = OpenBoard(parsed);
        bool? promote = parsed.GetFlag("no-promote")
            ? false
            : parsed.GetFlag("promote")
                ? true
                : null;
        var result = board.Integrate(
            parsed.GetMany("task"),
            parsed.GetFlag("auto"),
            parsed.Get("test"),
            promote,
            !parsed.GetFlag("no-conflict-tasks"));
        var human = new List<string>();
        if (result.Merged.Count > 0)
        {
            human.Add("merged: " + string.Join(", ", result.Merged.Select(item => item.Id)));
        }

        if (result.Conflicts.Count > 0)
        {
            human.Add("conflicts: " + string.Join(", ", result.Conflicts.Select(item => item.Id)));
        }

        if (result.Test is not null)
        {
            human.Add($"integration test exit {result.Test.ExitCode}");
        }

        if (result.Promoted is not null)
        {
            human.Add(result.Promoted.Ok ? "promoted" : $"not promoted: {result.Promoted.Reason}");
        }

        Emit(parsed, result, string.Join(Environment.NewLine, human) is { Length: > 0 } text
            ? text
            : result.Message ?? "nothing to integrate");
        return 0;
    }

    private int GarbageCollect(Parsed parsed)
    {
        var board = OpenBoard(parsed);
        var result = board.GarbageCollect(parsed.GetFlag("force"), parsed.GetFlag("dry-run"));
        Emit(parsed, result, $"removed {result.Removed.Count} worktree(s), skipped {result.Skipped.Count}");
        return 0;
    }

    private int Block(Parsed parsed)
    {
        var board = OpenBoard(parsed);
        var reason = parsed.Required("reason");
        var task = board.BlockTask(parsed.Positional(0, "id"), reason);
        Emit(parsed, task, $"{task.Id} blocked: {reason}");
        return 0;
    }

    private int Unblock(Parsed parsed)
    {
        var board = OpenBoard(parsed);
        var task = board.Unblock(parsed.Positional(0, "id"));
        Emit(parsed, task, $"{task.Id} ready");
        return 0;
    }

    private int Retry(Parsed parsed)
    {
        var board = OpenBoard(parsed);
        var task = board.Retry(parsed.Positional(0, "id"));
        Emit(parsed, task, $"{task.Id} retry scheduled");
        return 0;
    }

    private int Recover(Parsed parsed)
    {
        var board = OpenBoard(parsed);
        var recovered = board.Recover();
        Emit(parsed, new { recovered }, $"recovered {recovered.Count} task(s)");
        return 0;
    }

    private int Assume(Parsed parsed)
    {
        var board = OpenBoard(parsed);
        if (parsed.GetFlag("list"))
        {
            var assumptions = board.ListAssumptions();
            Emit(
                parsed,
                assumptions,
                string.Join(Environment.NewLine, assumptions.Select(item => $"A{item.Id}  {item.Text}")) is
                { Length: > 0 } text
                    ? text
                    : "no active assumptions");
            return 0;
        }

        var assumption = board.AddAssumption(
            parsed.Get("text") ?? string.Empty,
            parsed.Get("why") ?? string.Empty,
            parsed.Get("task"),
            !parsed.GetFlag("irreversible"));
        Emit(parsed, assumption, $"assumption A{assumption.Id} recorded");
        return 0;
    }

    private int Stats(Parsed parsed)
    {
        var board = OpenBoard(parsed);
        var stats = board.Stats();
        Emit(parsed, stats, JsonSerializer.Serialize(stats, FleetJson.Options));
        return 0;
    }

    private int Quota(Parsed parsed)
    {
        var root = roots.Find(parsed.Get("root"));
        var plan = quota.Probe(root, parsed.GetFlag("refresh"), parsed.GetInt("max-age"));
        if (parsed.GetInt("for-review") is { } count)
        {
            plan = plan with { Selected = quota.PickReviewers(plan, count) };
        }

        var lines = new List<string>
        {
            $"degraded: {plan.Degraded}  cached: {plan.Cached}",
            "smart: " + (plan.Smart.Count == 0
                ? "none"
                : string.Join(", ", plan.Smart.Select(item => $"{item.Family}={item.Status}"))),
            "fallback: " + plan.Fallback?.Model,
        };
        if (plan.Selected is not null)
        {
            lines.Add("selected: " + string.Join(", ", plan.Selected.Select(item => item.Model)));
        }

        if (!string.IsNullOrWhiteSpace(plan.Reason))
        {
            lines.Add("reason: " + plan.Reason);
        }

        Emit(parsed, plan, string.Join(Environment.NewLine, lines));
        return 0;
    }

    private int Status(Parsed parsed)
    {
        var board = OpenBoard(parsed);
        var status = board.StatusSummary();
        Emit(parsed, status, StatusHuman(status));
        return 0;
    }

    private int Doctor(Parsed parsed)
    {
        var root = parsed.Get("root") is { } explicitRoot
            ? roots.Find(explicitRoot)
            : environment.DirectoryExists(Path.Combine(environment.CurrentDirectory, FleetRoot.FleetDir))
                ? Path.GetFullPath(environment.CurrentDirectory)
                : environment.CurrentDirectory;
        var opencodePath = doctor.Which("opencode");
        var agentPath = Path.Combine(ConfigDir(), "agents", "fleet.md");
        var checks = new List<DoctorCheck>
        {
            new()
            {
                Check = "git",
                Ok = doctor.IsGitWorkTree(root),
            },
            new()
            {
                Check = "board",
                Ok = doctor.HasBoard(root),
                Path = FleetRoot.BoardPath(root),
            },
            new()
            {
                Check = "opencode",
                Ok = opencodePath is not null,
                Path = opencodePath,
            },
            new()
            {
                Check = "fleet agent",
                Ok = doctor.FileExists(agentPath),
                Path = agentPath,
            },
        };
        checks.Add(WorkerShellCheck(ConfigDir()));
        if (doctor.HasBoard(root))
        {
            var config = doctor.LoadConfig(root);
            var worktree = Path.Combine(root, config.WorktreeDir);
            checks.Add(new DoctorCheck
            {
                Check = "worktree dir",
                Ok = environment.DirectoryExists(Path.GetDirectoryName(worktree)),
                Path = worktree,
            });
            var capacity = doctor.PlanCapacity(root, config);
            checks.Add(new DoctorCheck
            {
                Check = "capacity",
                Ok = !capacity.HardBlock,
                Detail = capacity.Reason,
            });
        }

        var ok = checks
            .Where(check => check.Check is "git" or "board" or "opencode" or "fleet agent" or "capacity")
            .All(check => check.Ok);
        var result = new DoctorResult { Ok = ok, Checks = checks };
        Emit(
            parsed,
            result,
            string.Join(
                Environment.NewLine,
                checks.Select(check => $"{(check.Ok ? "ok " : "FAIL")} {check.Check}: {check.Detail ?? check.Path}")));
        return ok ? 0 : 1;
    }

    private DoctorCheck WorkerShellCheck(string configDirectory)
    {
        var global = doctor.ReadGlobalRules(configDirectory);
        var worker = doctor.ReadWorkerRules(configDirectory);
        var failure = global.Error ?? worker.Error;
        if (failure is not null)
        {
            return new DoctorCheck
            {
                Check = "worker shell",
                Ok = false,
                Detail = $"warning: shell permission config unreadable, effective worker access unknown ({failure})",
            };
        }

        var blocked = WorkerShellPolicy.Evaluate(global.Rules, worker.Rules)
            .Where(probe => probe.Effect != "allow")
            .ToList();
        return blocked.Count == 0
            ? new DoctorCheck { Check = "worker shell", Ok = true, Detail = "worker git add and commit are allowed" }
            : new DoctorCheck
            {
                Check = "worker shell",
                Ok = false,
                Detail = "warning: workers would be " + string.Join(
                    "; ",
                    blocked.Select(probe =>
                        $"{(probe.Effect == "deny" ? "denied" : "asked")} on `{probe.Command}` by rule "
                        + (probe.BlockingRule is null ? "(no matching rule)" : $"`{probe.BlockingRule}`")))
                    + ". Put an allow rule for shell commands after the blocking rule in the worker agent;"
                    + " the global config is never edited.",
            };
    }

    private int Export(Parsed parsed)
    {
        var archive = parsed.Positional(0, "archive");
        var root = roots.Find(parsed.Get("root"));
        var result = backupQueries.Export(root, archive, parsed.GetFlag("include-config"));
        Emit(parsed, result, BackupHuman("exported", result.Archive, result.Entries.Count, result.Warnings));
        return 0;
    }

    private int Import(Parsed parsed)
    {
        var archive = parsed.Positional(0, "archive");
        if (parsed.GetFlag("verify-only"))
        {
            var verification = backupQueries.Verify(archive);
            Emit(parsed, verification, VerifyHuman(verification));
            return 0;
        }

        var root = parsed.Get("root") is { } explicitRoot
            ? Path.GetFullPath(FleetRoot.ExpandHome(explicitRoot))
            : Path.GetFullPath(environment.CurrentDirectory);
        var result = parsed.GetFlag("replace")
            ? backupCommands.Replace(root, archive)
            : backupCommands.Import(root, archive);
        Emit(parsed, result, BackupHuman("imported", result.Archive, result.Entries.Count, result.Warnings));
        return 0;
    }

    private IBoard OpenBoard(Parsed parsed) => boards.Open(parsed.Get("root"));

    private void Emit(Parsed parsed, object data, string human)
    {
        if (parsed.GetFlag("json"))
        {
            EmitJson(data);
        }
        else
        {
            console.WriteLine(human);
        }
    }

    private void EmitJson(object data) =>
        console.WriteLine(JsonSerializer.Serialize(data, FleetJson.Options));

    private static string BackupHuman(
        string action,
        string archive,
        int entries,
        IReadOnlyList<string> warnings)
    {
        var lines = new List<string> { $"{action} {entries} entries: {archive}" };
        lines.AddRange(warnings.Select(static warning => $"warning: {warning}"));
        return string.Join(Environment.NewLine, lines);
    }

    private static string VerifyHuman(VerifyFleetResult result)
    {
        var lines = new List<string>
        {
            $"verified {result.Archive}: schema {result.Schema}, format {result.Format}",
            $"manifest: {result.Status.Manifest}  checksums: {result.Status.Checksums}  "
            + $"attachments: {result.Status.Attachments} ({result.Attachments.Count})",
        };
        lines.AddRange(result.Warnings.Select(static warning => $"warning: {warning}"));
        return string.Join(Environment.NewLine, lines);
    }

    private static string TaskHuman(FleetTask task, bool reviews = false)
    {
        var lines = new List<string>
        {
            $"{task.Id}  {task.Title}",
            $"status: {task.Status.ToDb()}  size: {task.Size.ToDb()}  risk: {task.Risk.ToDb()}  "
            + $"priority: {task.Priority}  iteration: {task.Iteration}",
            $"reviews: {task.Approvals}/{task.ReviewCount}  verified: {task.Verified}  "
            + $"attempts: {task.Attempts}",
        };
        if (!string.IsNullOrWhiteSpace(task.Acceptance))
        {
            lines.Add("acceptance:\n" + task.Acceptance);
        }

        if (task.Touches.Count > 0)
        {
            lines.Add("touches: " + string.Join(", ", task.Touches));
        }

        if (task.Deps.Count > 0)
        {
            lines.Add("deps: " + string.Join(", ", task.Deps));
        }

        if (!string.IsNullOrWhiteSpace(task.Worktree))
        {
            lines.Add($"worktree: {task.Worktree}");
        }

        if (!string.IsNullOrWhiteSpace(task.Branch))
        {
            lines.Add($"branch: {task.Branch}");
        }

        if (!string.IsNullOrWhiteSpace(task.HeadSha))
        {
            lines.Add($"head: {task.HeadSha}");
        }

        if (!string.IsNullOrWhiteSpace(task.BlockedReason))
        {
            lines.Add($"blocked: {task.BlockedReason}");
        }

        if (!string.IsNullOrWhiteSpace(task.Checkpoint))
        {
            lines.Add("checkpoint:" + task.Checkpoint.TrimEnd());
        }

        if (reviews)
        {
            foreach (var review in task.Reviews ?? [])
            {
                lines.Add(
                    $"review {review.Id}: {review.Verdict.ToDb()} by {review.ModelFamily} "
                    + $"({(string.IsNullOrWhiteSpace(review.Summary) ? "no summary" : review.Summary)})");
            }

            foreach (var verification in task.Verifications ?? [])
            {
                lines.Add(
                    $"verify {verification.Id}: {verification.Status.ToDb()} "
                    + $"({FleetValues.Shorten(verification.Evidence, 200)})");
            }
        }

        return string.Join(Environment.NewLine, lines);
    }

    private static string StatusHuman(BoardStatus status)
    {
        var lines = new List<string>
        {
            $"doing {status.Wip.Doing}/{status.Wip.Max}  load {status.Wip.Load}/{status.Wip.MaxLoad} "
            + $"({status.Wip.Mode})  ready {status.Counts.Ready}  "
            + $"review {status.Counts.Review}  blocked {status.Counts.Blocked}  backlog {status.Counts.Backlog}  "
            + $"done {status.Counts.Done} ({status.DoneUnintegrated.Count} unmerged)",
            $"capacity: {status.Capacity?.Reason ?? "unknown"}",
            $"needs_tick: {status.NeedsTick}",
        };
        if (status.Reasons.Count > 0)
        {
            lines.Add("reasons: " + string.Join("; ", status.Reasons));
        }

        foreach (var task in status.InFlight)
        {
            lines.Add(
                $"  doing {task.Id} [{task.Size.ToDb()}]  {task.Title}  owner={task.Owner ?? "-"}  "
                + $"lease={task.LeaseUntil ?? "-"}");
        }

        return string.Join(Environment.NewLine, lines);
    }

    private string ConfigDir()
    {
        var explicitDirectory = environment.GetEnvironmentVariable("OPENCODE_CONFIG_DIR");
        if (!string.IsNullOrWhiteSpace(explicitDirectory))
        {
            return Path.GetFullPath(FleetRoot.ExpandHome(explicitDirectory));
        }

        var xdg = environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        var home = environment.HomeDirectory;
        return Path.Combine(string.IsNullOrWhiteSpace(xdg) ? Path.Combine(home, ".config") : xdg, "opencode");
    }

    private static bool HasJson(string[] args) => args.Contains("--json", StringComparer.Ordinal);

    private static Parsed Parse(string[] args)
    {
        var options = new Dictionary<string, List<string?>>(StringComparer.Ordinal);
        var positionals = new List<string>();
        string? command = null;
        for (var index = 0; index < args.Length; index++)
        {
            var arg = args[index];
            if (arg == "--")
            {
                positionals.AddRange(args[(index + 1)..]);
                break;
            }

            if (!arg.StartsWith("--", StringComparison.Ordinal))
            {
                if (command is null)
                {
                    command = arg;
                }
                else
                {
                    positionals.Add(arg);
                }

                continue;
            }

            var equal = arg.IndexOf('=', StringComparison.Ordinal);
            var name = equal >= 0 ? arg[2..equal] : arg[2..];
            string? value = null;
            if (equal >= 0)
            {
                value = arg[(equal + 1)..];
            }
            else if (ValueOptions.Contains(name)
                     && index + 1 < args.Length
                     && !args[index + 1].StartsWith("--", StringComparison.Ordinal))
            {
                value = args[++index];
            }

            if (!ValueOptions.Contains(name) && !FlagOptions.Contains(name))
            {
                throw new FleetException($"unknown option --{name}", "usage");
            }

            if (!options.TryGetValue(name, out var values))
            {
                values = [];
                options[name] = values;
            }

            values.Add(value ?? "true");
        }

        return new Parsed(command, options, positionals);
    }

    private void PrintHelp() =>
        console.WriteLine(
            """
            fleetctl — durable parallel kanban board for an agent fleet

            usage: fleetctl [--root PATH] [--json] <command> [options]

            commands:
              init add refine dep list show board
              claim-next claim attach heartbeat checkpoint handoff submit
              review verify finish integrate gc block unblock retry recover
              assume stats quota status doctor export import

            export options: [--include-config]
            import options: [--replace] [--verify-only]
            import/verify-only operate on the archive alone when verifying; import
            writes to --root PATH (default current directory).

            run `fleetctl init` in a git repository to create .fleet/board.sqlite3.
            """);

    private sealed class Parsed(
        string? command,
        Dictionary<string, List<string?>> options,
        List<string> positionals)
    {
        public string? Command { get; } = command;

        public string Positional(int index, string name) =>
            positionals.Count > index
                ? positionals[index]
                : throw new FleetException($"missing {name}", "usage");

        public string? Get(string name) =>
            options.TryGetValue(name, out var values) ? values[^1] : null;

        public string Required(string name) =>
            Get(name) ?? throw new FleetException($"missing --{name}", "usage");

        public int? GetInt(string name)
        {
            var value = Get(name);
            if (string.IsNullOrWhiteSpace(value))
            {
                return null;
            }

            return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : throw new FleetException($"--{name} must be an integer", "usage");
        }

        public string[]? GetMany(string name)
        {
            if (!options.TryGetValue(name, out var values))
            {
                return null;
            }

            return values.Where(value => !string.IsNullOrWhiteSpace(value)).Select(value => value!).ToArray();
        }

        public bool GetFlag(string name) => options.ContainsKey(name);
    }
}

internal interface ICliConsole
{
    void WriteLine(string text);

    void WriteErrorLine(string text);
}

internal sealed class SystemConsole : ICliConsole
{
    public void WriteLine(string text) => Console.WriteLine(text);

    public void WriteErrorLine(string text) => Console.Error.WriteLine(text);
}

internal interface ICliEnvironment
{
    string CurrentDirectory { get; }

    string HomeDirectory { get; }

    string? GetEnvironmentVariable(string name);

    bool DirectoryExists(string? path);
}

internal sealed class SystemEnvironment : ICliEnvironment
{
    public string CurrentDirectory => Environment.CurrentDirectory;

    public string HomeDirectory => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    public string? GetEnvironmentVariable(string name) => Environment.GetEnvironmentVariable(name);

    public bool DirectoryExists(string? path) => Directory.Exists(path);
}

internal interface IRootLocator
{
    string Find(string? explicitRoot);
}

internal sealed class FleetRootLocator(IGitProbe git, IFleetFileSystem files) : IRootLocator
{
    public string Find(string? explicitRoot) => FleetRoot.Find(explicitRoot, git, files);
}

internal interface IBoardSource
{
    IBoard Open(string? explicitRoot);
}

internal sealed class FleetBoardSource(IRootLocator roots, OcFleet.Core.IBoardSource boards) : IBoardSource
{
    public IBoard Open(string? explicitRoot)
    {
        var board = boards.Open(roots.Find(explicitRoot));
        var queries = new BoardQueryHandler(new FleetBoardReadAdapter(board));
        var commands = new BoardCommandHandler(
            new VisualEvidenceBoardWritePort(
                new FleetBoardWriteAdapter(board),
                new VisualEvidenceGate(new FleetBoardVisualEvidenceSource(board))));
        var taskCommands = new BoardTaskCommandHandler(new FleetBoardTaskCommandAdapter(board));
        var metrics = new BoardMetricsQueryHandler(new FleetBoardMetricsReadAdapter(board));
        return new FleetBoardAdapter(board, queries, commands, taskCommands, metrics);
    }
}

internal interface IFleetInitializerPort
{
    InitResult Initialize(string root, string? baseBranch, int? wipDoing, bool force);
}

internal sealed class FleetInitializerAdapter(
    IBoardStoreFactory stores,
    IGitProbe git,
    IFleetFileSystem files,
    IClock clock) : IFleetInitializerPort
{
    public FleetInitializerAdapter(IGitProbe git, IFleetFileSystem files, IClock clock)
        : this(new SqliteBoardStoreFactory(), git, files, clock)
    {
    }

    public InitResult Initialize(string root, string? baseBranch, int? wipDoing, bool force) =>
        FleetInitializer.Initialize(root, clock, git, files, baseBranch, wipDoing, force, stores);
}

internal interface IQuotaPort
{
    QuotaPlan Probe(string root, bool refresh, int? maxAgeSeconds);

    IReadOnlyList<ReviewerChoice> PickReviewers(QuotaPlan plan, int count);
}

internal sealed class FleetQuotaProbe(IProcessRunner processes, IClock clock, IFleetFileSystem files) : IQuotaPort
{
    public QuotaPlan Probe(string root, bool refresh, int? maxAgeSeconds) =>
        FleetQuota.Probe(root, clock, processes, files, refresh, maxAgeSeconds);

    public IReadOnlyList<ReviewerChoice> PickReviewers(QuotaPlan plan, int count) =>
        FleetQuota.PickReviewers(plan, count);
}

internal interface IDoctorPort : IShellPermissionSource
{
    bool IsGitWorkTree(string root);

    bool HasBoard(string root);

    string? Which(string command);

    bool FileExists(string path);

    FleetConfig LoadConfig(string root);

    CapacityPlan PlanCapacity(string root, FleetConfig config);
}

internal sealed class SystemDoctorProbe(
    IGit git,
    IFleetFileSystem files,
    IClock clock,
    IShellPermissionSource shellRules) : IDoctorPort
{
    public ShellRulesRead ReadGlobalRules(string configDirectory) => shellRules.ReadGlobalRules(configDirectory);

    public ShellRulesRead ReadWorkerRules(string configDirectory) => shellRules.ReadWorkerRules(configDirectory);

    public bool IsGitWorkTree(string root) => git.IsInsideWorkTree(root);

    public bool HasBoard(string root) => FleetRoot.HasBoard(root, files);

    public string? Which(string command) => ProcessRunner.Which(command);

    public bool FileExists(string path) => files.FileExists(path);

    public FleetConfig LoadConfig(string root) => FleetConfig.Load(root, files);

    public CapacityPlan PlanCapacity(string root, FleetConfig config) =>
        FleetCapacity.Plan(config, CapacitySnapshot.Detect(root, git, files, clock), []);
}

internal interface IBackupQueryPort
{
    ExportFleetResult Export(string root, string archive, bool includeConfig);

    VerifyFleetResult Verify(string archive);
}

internal sealed class FleetBackupQueryAdapter(
    ExportFleetHandler export,
    VerifyFleetHandler verify,
    IBackupArchiveWriter writer,
    IBackupLock locks,
    IBackupRestoreJournalStore journal) : IBackupQueryPort
{
    public ExportFleetResult Export(string root, string archive, bool includeConfig) =>
        FleetBackupExport.Execute(
            archive,
            new ExportFleetQuery { Root = root, IncludeConfig = includeConfig },
            export,
            writer,
            locks,
            journal);

    public VerifyFleetResult Verify(string archive) => FleetBackupVerify.Execute(archive, verify);
}

internal interface IBackupCommandPort
{
    ImportFleetResult Import(string root, string archive);

    ImportFleetResult Replace(string root, string archive);
}

internal sealed class FleetBackupCommandAdapter(
    ImportFleetHandler import,
    RestoreFleetHandler replace) : IBackupCommandPort
{
    public ImportFleetResult Import(string root, string archive) =>
        FleetBackupImport.Execute(archive, new ImportFleetQuery { Root = root }, import);

    public ImportFleetResult Replace(string root, string archive) =>
        FleetBackupRestore.Execute(
            archive,
            new RestoreFleetQuery { Root = root, Replace = true },
            replace);
}

internal interface IBoard
{
    string Root { get; }

    FleetTask AddTask(AddTaskRequest request);

    FleetTask Refine(string id, bool ready, UpdateTaskRequest changes);

    FleetTask AddDependency(string id, string dependsOn);

    IReadOnlyList<FleetTask> ListTasks(TaskStatus? status, bool ready, int? limit);

    FleetTask GetTask(string id, bool includeReviews);

    BoardStatus StatusSummary();

    FleetTask? ClaimNext(string owner, string? session, int? leaseMinutes);

    FleetTask ClaimTask(string id, string owner, string? session, int? leaseMinutes);

    FleetTask AttachSession(string id, string session);

    FleetTask Heartbeat(string id, int? minutes);

    FleetTask Checkpoint(string id, string note, string next, bool extendLease);

    FleetTask Handoff(string id, string note, string next);

    FleetTask Submit(string id, string summary, string? head, string evidence, string[] tests);

    FleetTask RecordReview(
        string id,
        string family,
        ReviewVerdict verdict,
        string? model,
        string summary,
        string findings,
        string? session);

    FleetTask RecordVerification(string id, VerificationStatus status, string evidence, string? session);

    FleetTask Finish(string id, string summary, string? degradedReview, bool force);

    IntegrationResult Integrate(
        IReadOnlyList<string>? tasks,
        bool auto,
        string? test,
        bool? promote,
        bool createConflictTasks);

    GcResult GarbageCollect(bool force, bool dryRun);

    FleetTask BlockTask(string id, string reason);

    FleetTask Unblock(string id);

    FleetTask Retry(string id);

    IReadOnlyList<RecoveredTask> Recover();

    IReadOnlyList<AssumptionRecord> ListAssumptions();

    AssumptionRecord AddAssumption(string text, string why, string? taskId, bool reversible);

    StatsResult Stats();

    string Render(string format);
}

/// <summary>
/// Write port for the task lifecycle, integration, and assumption commands
/// that the core board write port does not expose. Every member mutates board
/// state; the command handler depends on this port alone.
/// </summary>
internal interface IBoardTaskCommandPort
{
    FleetTask AddDependency(string id, string dependsOn);

    FleetTask AttachSession(string id, string session);

    FleetTask Heartbeat(string id, int? minutes);

    FleetTask Checkpoint(string id, string note, string next, bool extendLease);

    FleetTask Handoff(string id, string note, string next);

    FleetTask RecordReview(
        string id,
        string family,
        ReviewVerdict verdict,
        string? model,
        string summary,
        string findings,
        string? session);

    FleetTask RecordVerification(string id, VerificationStatus status, string evidence, string? session);

    IntegrationResult Integrate(
        IReadOnlyList<string>? tasks,
        bool auto,
        string? test,
        bool? promote,
        bool createConflictTasks);

    GcResult GarbageCollect(bool force, bool dryRun);

    FleetTask Unblock(string id);

    FleetTask Retry(string id);

    IReadOnlyList<RecoveredTask> Recover();

    AssumptionRecord AddAssumption(string text, string why, string? taskId, bool reversible);
}

/// <summary>
/// Command handler for task lifecycle, integration, and assumption writes. It
/// depends only on <see cref="IBoardTaskCommandPort"/>, so callers cannot use
/// it to read or mutate a read model.
/// </summary>
internal sealed class BoardTaskCommandHandler(IBoardTaskCommandPort write)
{
    public FleetTask AddDependency(string id, string dependsOn) => write.AddDependency(id, dependsOn);

    public FleetTask AttachSession(string id, string session) => write.AttachSession(id, session);

    public FleetTask Heartbeat(string id, int? minutes) => write.Heartbeat(id, minutes);

    public FleetTask Checkpoint(string id, string note, string next, bool extendLease) =>
        write.Checkpoint(id, note, next, extendLease);

    public FleetTask Handoff(string id, string note, string next) => write.Handoff(id, note, next);

    public FleetTask RecordReview(
        string id,
        string family,
        ReviewVerdict verdict,
        string? model,
        string summary,
        string findings,
        string? session) =>
        write.RecordReview(id, family, verdict, model, summary, findings, session);

    public FleetTask RecordVerification(string id, VerificationStatus status, string evidence, string? session) =>
        write.RecordVerification(id, status, evidence, session);

    public IntegrationResult Integrate(
        IReadOnlyList<string>? tasks,
        bool auto,
        string? test,
        bool? promote,
        bool createConflictTasks) =>
        write.Integrate(tasks, auto, test, promote, createConflictTasks);

    public GcResult GarbageCollect(bool force, bool dryRun) => write.GarbageCollect(force, dryRun);

    public FleetTask Unblock(string id) => write.Unblock(id);

    public FleetTask Retry(string id) => write.Retry(id);

    public IReadOnlyList<RecoveredTask> Recover() => write.Recover();

    public AssumptionRecord AddAssumption(string text, string why, string? taskId, bool reversible) =>
        write.AddAssumption(text, why, taskId, reversible);
}

/// <summary>
/// Adapter that implements the task command port over the existing board write
/// methods. The board still owns the persistence details; this adapter exposes
/// only the write half to command handlers.
/// </summary>
internal sealed class FleetBoardTaskCommandAdapter(FleetBoard board) : IBoardTaskCommandPort
{
    public FleetTask AddDependency(string id, string dependsOn) => board.AddDependency(id, dependsOn);

    public FleetTask AttachSession(string id, string session) => board.AttachSession(id, session);

    public FleetTask Heartbeat(string id, int? minutes) => board.Heartbeat(id, minutes);

    public FleetTask Checkpoint(string id, string note, string next, bool extendLease) =>
        board.Checkpoint(id, note, next, extendLease: extendLease);

    public FleetTask Handoff(string id, string note, string next) => board.Handoff(id, note, next);

    public FleetTask RecordReview(
        string id,
        string family,
        ReviewVerdict verdict,
        string? model,
        string summary,
        string findings,
        string? session) =>
        board.RecordReview(id, family, verdict, model, summary, findings, session);

    public FleetTask RecordVerification(string id, VerificationStatus status, string evidence, string? session) =>
        board.RecordVerification(id, status, evidence, session);

    public IntegrationResult Integrate(
        IReadOnlyList<string>? tasks,
        bool auto,
        string? test,
        bool? promote,
        bool createConflictTasks) =>
        board.Integrate(tasks, auto, test, promote, createConflictTasks);

    public GcResult GarbageCollect(bool force, bool dryRun) => board.GarbageCollect(force, dryRun);

    public FleetTask Unblock(string id) => board.Unblock(id);

    public FleetTask Retry(string id) => board.Retry(id);

    public IReadOnlyList<RecoveredTask> Recover() => board.Recover();

    public AssumptionRecord AddAssumption(string text, string why, string? taskId, bool reversible) =>
        board.AddAssumption(text, why, taskId, reversible);
}

/// <summary>
/// The only port a metrics query handler may depend on. Every member reads
/// board state and none of them mutate it.
/// </summary>
internal interface IBoardMetricsReadPort
{
    StatsResult ReadStats();

    IReadOnlyList<AssumptionRecord> ReadAssumptions();
}

/// <summary>
/// Query handler for board statistics and active assumptions. It depends only
/// on <see cref="IBoardMetricsReadPort"/>, so it cannot mutate the board.
/// </summary>
internal sealed class BoardMetricsQueryHandler(IBoardMetricsReadPort read)
{
    public StatsResult Stats() => read.ReadStats();

    public IReadOnlyList<AssumptionRecord> Assumptions() => read.ReadAssumptions();
}

/// <summary>
/// Adapter that implements the metrics read port over the existing board read
/// methods, exposing only the read half to query handlers.
/// </summary>
internal sealed class FleetBoardMetricsReadAdapter(FleetBoard board) : IBoardMetricsReadPort
{
    public StatsResult ReadStats() => board.Stats();

    public IReadOnlyList<AssumptionRecord> ReadAssumptions() => board.ListAssumptions();
}

/// <summary>
/// Dispatch facade over the CLI board. Every member maps to exactly one
/// handler: reads go through query handlers and writes go through command
/// handlers, so a read command never reaches a write store.
/// </summary>
internal sealed class FleetBoardAdapter(
    FleetBoard board,
    BoardQueryHandler queries,
    BoardCommandHandler commands,
    BoardTaskCommandHandler taskCommands,
    BoardMetricsQueryHandler metrics) : IBoard
{
    public string Root => board.Root;

    public FleetTask AddTask(AddTaskRequest request) => commands.Add(request);

    public FleetTask Refine(string id, bool ready, UpdateTaskRequest changes) =>
        commands.Refine(id, ready, changes);

    public FleetTask AddDependency(string id, string dependsOn) => taskCommands.AddDependency(id, dependsOn);

    public IReadOnlyList<FleetTask> ListTasks(TaskStatus? status, bool ready, int? limit) =>
        queries.List(status, ready, limit).Tasks;

    public FleetTask GetTask(string id, bool includeReviews) =>
        queries.Show(id, includeReviews).Task;

    public BoardStatus StatusSummary() => queries.Status().Status;

    public FleetTask? ClaimNext(string owner, string? session, int? leaseMinutes) =>
        commands.ClaimNext(owner, session, leaseMinutes);

    public FleetTask ClaimTask(string id, string owner, string? session, int? leaseMinutes) =>
        commands.Claim(id, owner, session, leaseMinutes);

    public FleetTask AttachSession(string id, string session) => taskCommands.AttachSession(id, session);

    public FleetTask Heartbeat(string id, int? minutes) => taskCommands.Heartbeat(id, minutes);

    public FleetTask Checkpoint(string id, string note, string next, bool extendLease) =>
        taskCommands.Checkpoint(id, note, next, extendLease);

    public FleetTask Handoff(string id, string note, string next) => taskCommands.Handoff(id, note, next);

    public FleetTask Submit(string id, string summary, string? head, string evidence, string[] tests) =>
        commands.Submit(id, summary, head, evidence, tests);

    public FleetTask RecordReview(
        string id,
        string family,
        ReviewVerdict verdict,
        string? model,
        string summary,
        string findings,
        string? session) =>
        taskCommands.RecordReview(id, family, verdict, model, summary, findings, session);

    public FleetTask RecordVerification(string id, VerificationStatus status, string evidence, string? session) =>
        taskCommands.RecordVerification(id, status, evidence, session);

    public FleetTask Finish(string id, string summary, string? degradedReview, bool force) =>
        commands.Finish(id, summary, degradedReview, force);

    public IntegrationResult Integrate(
        IReadOnlyList<string>? tasks,
        bool auto,
        string? test,
        bool? promote,
        bool createConflictTasks) =>
        taskCommands.Integrate(tasks, auto, test, promote, createConflictTasks);

    public GcResult GarbageCollect(bool force, bool dryRun) => taskCommands.GarbageCollect(force, dryRun);

    public FleetTask BlockTask(string id, string reason) => commands.Block(id, reason);

    public FleetTask Unblock(string id) => taskCommands.Unblock(id);

    public FleetTask Retry(string id) => taskCommands.Retry(id);

    public IReadOnlyList<RecoveredTask> Recover() => taskCommands.Recover();

    public IReadOnlyList<AssumptionRecord> ListAssumptions() => metrics.Assumptions();

    public AssumptionRecord AddAssumption(string text, string why, string? taskId, bool reversible) =>
        taskCommands.AddAssumption(text, why, taskId, reversible);

    public StatsResult Stats() => metrics.Stats();

    public string Render(string format) =>
        FleetBoardRenderer.Render(queries.Status(), board.Root, queries.BoardCards(), format);
}
