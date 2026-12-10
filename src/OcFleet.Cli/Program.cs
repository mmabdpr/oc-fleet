using System.Globalization;
using System.Text.Json;
using OcFleet.Core;
using TaskStatus = OcFleet.Core.TaskStatus;

namespace OcFleet.Cli;

internal static class Program
{
    private const string Version = "0.2.0";

    private static readonly HashSet<string> ValueOptions = new(StringComparer.Ordinal)
    {
        "root", "base-branch", "wip", "dep", "parent", "accept", "touches", "size",
        "risk", "priority", "iteration", "review", "verify", "body", "status", "limit",
        "format", "write", "owner", "session", "lease", "minutes", "note", "next",
        "summary", "head", "evidence", "test", "family", "model", "verdict",
        "degraded-review", "task", "reason", "text", "why", "max-age", "for-review",
    };

    private static readonly HashSet<string> FlagOptions = new(StringComparer.Ordinal)
    {
        "json", "force", "ready", "no-ready", "reviews", "auto", "promote",
        "no-promote", "no-conflict-tasks", "dry-run", "irreversible", "list",
        "refresh", "help", "version", "no-extend",
    };

    private static int Main(string[] args)
    {
        try
        {
            var parsed = Parse(args);
            if (parsed.GetFlag("version"))
            {
                Console.WriteLine($"fleetctl {Version}");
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
                _ => throw new FleetException($"unknown command {parsed.Command}", "unknown_command"),
            };
        }
        catch (FleetException exception)
        {
            if (HasJson(args))
            {
                EmitJson(new { error = exception.Message, code = exception.Code });
            }
            else
            {
                Console.Error.WriteLine($"fleetctl: {exception.Message}");
            }

            return 1;
        }
        catch (JsonException exception)
        {
            Console.Error.WriteLine($"fleetctl: invalid JSON input: {exception.Message}");
            return 1;
        }
    }

    private static int Init(Parsed parsed)
    {
        var root = parsed.Get("root") is { } explicitRoot
            ? Path.GetFullPath(FleetRoot.ExpandHome(explicitRoot))
            : Path.GetFullPath(Environment.CurrentDirectory);
        var result = FleetInitializer.Initialize(
            root,
            parsed.Get("base-branch"),
            parsed.GetInt("wip"),
            parsed.GetFlag("force"));
        var wip = result.WipDoing == 0 ? "auto" : result.WipDoing.ToString(System.Globalization.CultureInfo.InvariantCulture);
        Emit(
            parsed,
            result,
            $"Initialized fleet at {result.Root} (base {result.BaseBranch}, WIP {wip}).");
        return 0;
    }

    private static int Add(Parsed parsed)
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

    private static int Refine(Parsed parsed)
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

    private static int Dependency(Parsed parsed)
    {
        var board = OpenBoard(parsed);
        var task = board.AddDependency(parsed.Positional(0, "id"), parsed.Positional(1, "depends_on"));
        Emit(parsed, task, $"{task.Id} now depends on {parsed.Positional(1, "depends_on")}");
        return 0;
    }

    private static int List(Parsed parsed)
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
            Console.WriteLine(string.Join(
                Environment.NewLine,
                tasks.Select(task => $"{task.Id}  {task.Status.ToDb(),-8} {task.Title}")));
        }

        return 0;
    }

    private static int Show(Parsed parsed)
    {
        var board = OpenBoard(parsed);
        var reviews = parsed.GetFlag("reviews");
        var task = board.GetTask(parsed.Positional(0, "id"), reviews);
        Emit(parsed, task, TaskHuman(task, reviews));
        return 0;
    }

    private static int Board(Parsed parsed)
    {
        var board = OpenBoard(parsed);
        var text = FleetBoardRenderer.Render(board, parsed.Get("format") ?? "text");
        if (parsed.Get("write") is { } write)
        {
            var path = Path.IsPathRooted(write)
                ? write
                : Path.Combine(board.Root, write);
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            File.WriteAllText(path, text + Environment.NewLine);
            Console.WriteLine(path);
        }
        else
        {
            Console.WriteLine(text);
        }

        return 0;
    }

    private static int ClaimNext(Parsed parsed)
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

    private static int Claim(Parsed parsed)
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

    private static int Attach(Parsed parsed)
    {
        var board = OpenBoard(parsed);
        var task = board.AttachSession(
            parsed.Positional(0, "id"),
            parsed.Required("session"));
        Emit(parsed, task, $"attached {parsed.Required("session")} to {task.Id}");
        return 0;
    }

    private static int Heartbeat(Parsed parsed)
    {
        var board = OpenBoard(parsed);
        var task = board.Heartbeat(parsed.Positional(0, "id"), parsed.GetInt("minutes"));
        Emit(parsed, task, $"{task.Id} lease until {task.LeaseUntil}");
        return 0;
    }

    private static int Checkpoint(Parsed parsed)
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

    private static int Handoff(Parsed parsed)
    {
        var board = OpenBoard(parsed);
        var next = parsed.Required("next");
        var task = board.Handoff(parsed.Positional(0, "id"), parsed.Required("note"), next);
        Emit(parsed, task, $"{task.Id} handed off; next: {next}");
        return 0;
    }

    private static int Submit(Parsed parsed)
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

    private static int Review(Parsed parsed)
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

    private static int Verify(Parsed parsed)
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

    private static int Finish(Parsed parsed)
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

    private static int Integrate(Parsed parsed)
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

    private static int GarbageCollect(Parsed parsed)
    {
        var board = OpenBoard(parsed);
        var result = board.GarbageCollect(parsed.GetFlag("force"), parsed.GetFlag("dry-run"));
        Emit(parsed, result, $"removed {result.Removed.Count} worktree(s), skipped {result.Skipped.Count}");
        return 0;
    }

    private static int Block(Parsed parsed)
    {
        var board = OpenBoard(parsed);
        var reason = parsed.Required("reason");
        var task = board.BlockTask(parsed.Positional(0, "id"), reason);
        Emit(parsed, task, $"{task.Id} blocked: {reason}");
        return 0;
    }

    private static int Unblock(Parsed parsed)
    {
        var board = OpenBoard(parsed);
        var task = board.Unblock(parsed.Positional(0, "id"));
        Emit(parsed, task, $"{task.Id} ready");
        return 0;
    }

    private static int Retry(Parsed parsed)
    {
        var board = OpenBoard(parsed);
        var task = board.Retry(parsed.Positional(0, "id"));
        Emit(parsed, task, $"{task.Id} retry scheduled");
        return 0;
    }

    private static int Recover(Parsed parsed)
    {
        var board = OpenBoard(parsed);
        var recovered = board.Recover();
        Emit(parsed, new { recovered }, $"recovered {recovered.Count} task(s)");
        return 0;
    }

    private static int Assume(Parsed parsed)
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

    private static int Stats(Parsed parsed)
    {
        var board = OpenBoard(parsed);
        var stats = board.Stats();
        Emit(parsed, stats, JsonSerializer.Serialize(stats, FleetJson.Options));
        return 0;
    }

    private static int Quota(Parsed parsed)
    {
        var root = FleetRoot.Find(parsed.Get("root"));
        var plan = FleetQuota.Probe(root, parsed.GetFlag("refresh"), parsed.GetInt("max-age"));
        if (parsed.GetInt("for-review") is { } count)
        {
            plan = plan with { Selected = FleetQuota.PickReviewers(plan, count) };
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

    private static int Status(Parsed parsed)
    {
        var board = OpenBoard(parsed);
        var status = board.StatusSummary();
        Emit(parsed, status, StatusHuman(status));
        return 0;
    }

    private static int Doctor(Parsed parsed)
    {
        var root = parsed.Get("root") is { } explicitRoot
            ? FleetRoot.Find(explicitRoot)
            : Directory.Exists(Path.Combine(Environment.CurrentDirectory, FleetRoot.FleetDir))
                ? Path.GetFullPath(Environment.CurrentDirectory)
                : Environment.CurrentDirectory;
        var checks = new List<DoctorCheck>
        {
            new()
            {
                Check = "git",
                Ok = GitRunner.IsInsideWorkTree(root),
            },
            new()
            {
                Check = "board",
                Ok = FleetRoot.HasBoard(root),
                Path = FleetRoot.BoardPath(root),
            },
            new()
            {
                Check = "opencode",
                Ok = ProcessRunner.Which("opencode") is not null,
                Path = ProcessRunner.Which("opencode"),
            },
            new()
            {
                Check = "fleet agent",
                Ok = File.Exists(Path.Combine(ConfigDir(), "agents", "fleet.md")),
                Path = Path.Combine(ConfigDir(), "agents", "fleet.md"),
            },
        };
        if (FleetRoot.HasBoard(root))
        {
            var config = FleetConfig.Load(root);
            var worktree = Path.Combine(root, config.WorktreeDir);
            checks.Add(new DoctorCheck
            {
                Check = "worktree dir",
                Ok = Directory.Exists(Path.GetDirectoryName(worktree)),
                Path = worktree,
            });
            var capacity = FleetCapacity.Plan(
                config,
                CapacitySnapshot.Detect(root),
                Array.Empty<TaskSize>());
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

    private static FleetBoard OpenBoard(Parsed parsed) =>
        FleetBoard.Open(FleetRoot.Find(parsed.Get("root")));

    private static void Emit(Parsed parsed, object data, string human)
    {
        if (parsed.GetFlag("json"))
        {
            EmitJson(data);
        }
        else
        {
            Console.WriteLine(human);
        }
    }

    private static void EmitJson(object data) =>
        Console.WriteLine(JsonSerializer.Serialize(data, FleetJson.Options));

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

    private static string ConfigDir()
    {
        var explicitDirectory = Environment.GetEnvironmentVariable("OPENCODE_CONFIG_DIR");
        if (!string.IsNullOrWhiteSpace(explicitDirectory))
        {
            return Path.GetFullPath(FleetRoot.ExpandHome(explicitDirectory));
        }

        var xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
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

    private static void PrintHelp() =>
        Console.WriteLine(
            """
            fleetctl — durable parallel kanban board for an agent fleet

            usage: fleetctl [--root PATH] [--json] <command> [options]

            commands:
              init add refine dep list show board
              claim-next claim attach heartbeat checkpoint handoff submit
              review verify finish integrate gc block unblock retry recover
              assume stats quota status doctor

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
