using System.Globalization;
using System.Text.Json;
using OcFleet.Core;
using TaskStatus = OcFleet.Core.TaskStatus;

namespace OcFleet.Engine;

internal static class Program
{
    private static readonly JsonSerializerOptions JsonOptions = new(FleetJson.Options)
    {
        WriteIndented = false,
    };
    private static readonly JsonSerializerOptions ToolJsonOptions = new(FleetJson.Options)
    {
        WriteIndented = true,
    };
    private static readonly Stream Output = Console.OpenStandardOutput();

    private static async Task<int> Main(string[] args)
    {
        string? root = null;
        for (var index = 0; index < args.Length; index++)
        {
            if (args[index] == "--root" && index + 1 < args.Length)
            {
                root = args[++index];
            }
            else if (args[index].StartsWith("--root=", StringComparison.Ordinal))
            {
                root = args[index]["--root=".Length..];
            }
            else if (args[index] is "--help" or "-h")
            {
                Console.Error.WriteLine("oc-fleet-engine [--root PATH]");
                return 0;
            }
        }

        var defaultRoot = ResolveRoot(root ?? Environment.CurrentDirectory);
        var engines = new Dictionary<string, FleetEngine>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        string? line;
        while ((line = Console.ReadLine()) is not null)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            using var request = Parse(line);
            var id = ReadId(request.RootElement);
            try
            {
                var method = RequiredString(request.RootElement, "method");
                var parameters = request.RootElement.TryGetProperty("params", out var value)
                    ? value
                    : default;
                var requestRoot = ResolveRequestRoot(request.RootElement, parameters, defaultRoot);
                var engine = EngineFor(engines, requestRoot);
                var result = engine.Dispatch(method, parameters);
                await WriteAsync(new { id, result });
            }
            catch (FleetException exception)
            {
                await WriteAsync(new { id, error = new { message = exception.Message, code = exception.Code } });
            }
            catch (JsonException exception)
            {
                await WriteAsync(new { id, error = new { message = $"invalid request: {exception.Message}", code = "invalid_request" } });
            }
            catch (Exception exception)
            {
                await WriteAsync(new { id, error = new { message = exception.Message, code = "engine_error" } });
            }
        }

        return 0;
    }

    private static string ResolveRoot(string root) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(FleetRoot.ExpandHome(root)));

    private static string ResolveRequestRoot(
        JsonElement request,
        JsonElement parameters,
        string defaultRoot)
    {
        var requested = ReadRoot(parameters) ?? ReadRoot(request);
        return requested is null ? defaultRoot : ResolveRoot(requested);
    }

    private static string? ReadRoot(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object
            || !element.TryGetProperty("root", out var root)
            || root.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var value = root.GetString();
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private static FleetEngine EngineFor(Dictionary<string, FleetEngine> engines, string root)
    {
        if (!engines.TryGetValue(root, out var engine))
        {
            engine = new FleetEngine(root);
            engines[root] = engine;
        }

        return engine;
    }

    private static JsonDocument Parse(string line)
    {
        try
        {
            return JsonDocument.Parse(line);
        }
        catch (JsonException)
        {
            throw new FleetException("request must be a JSON object", "invalid_request");
        }
    }

    private static string? ReadId(JsonElement request) =>
        request.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String
            ? id.GetString()
            : null;

    private static string RequiredString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString() ?? throw new FleetException($"missing {name}", "invalid_request")
            : throw new FleetException($"missing {name}", "invalid_request");

    private static async Task WriteAsync(object payload)
    {
        await JsonSerializer.SerializeAsync(Output, payload, JsonOptions).ConfigureAwait(false);
        Output.WriteByte((byte)'\n');
        await Output.FlushAsync().ConfigureAwait(false);
    }
}

internal sealed class FleetEngine(string root)
{
    private const string EngineVersion = "0.8.1";
    private const int EngineProtocol = 12;

    private static readonly JsonSerializerOptions EngineJsonOptions = new(FleetJson.Options)
    {
        WriteIndented = false,
    };
    private static readonly JsonSerializerOptions ToolJsonOptions = new(FleetJson.Options)
    {
        WriteIndented = true,
    };
    private readonly string _root = root;
    private FleetBoard? _board;

    public object Dispatch(string method, JsonElement parameters) => method switch
    {
        "ping" => new
        {
            ok = true,
            root = _root,
            initialized = FleetRoot.HasBoard(_root),
            version = EngineVersion,
            protocol = EngineProtocol,
        },
        "init" => Init(parameters),
        "status" => Status(parameters),
        "board_tasks" => BoardTasks(),
        "context" => Context(),
        "needs_tick" => NeedsTick(parameters),
        "loop_preflight" => LoopPreflight(),
        "loop_decision" => LoopDecide(parameters),
        "loop_tick" => LoopTick(parameters),
        "loop_status" => LoopStatus(parameters),
        "loop_reset" => LoopReset(),
        "loop_pause" => LoopPause(),
        "loop_resume" => LoopResume(),
        "loop_ticker" => LoopTicker(parameters),
        "sync_plan" => SyncPlan(parameters),
        "sync_enable" => SyncEnable(parameters),
        "sync_status" => SyncStatus(parameters),
        "sync_now" => SyncNow(parameters),
        "sync_disable" => SyncDisable(parameters),
        "tool" => Tool(parameters),
        "board" => Board(parameters),
        "list" => List(parameters),
        "show" => Show(parameters),
        "add" => Add(parameters),
        "refine" => Refine(parameters),
        "dep" => Dependency(parameters),
        "claim_next" => ClaimNext(parameters),
        "claim" => Claim(parameters),
        "attach" => Attach(parameters),
        "heartbeat" => Heartbeat(parameters),
        "checkpoint" => Checkpoint(parameters),
        "handoff" => Handoff(parameters),
        "submit" => Submit(parameters),
        "review" => Review(parameters),
        "verify" => Verify(parameters),
        "finish" => Finish(parameters),
        "deliver" => Deliver(parameters),
        "delivery" => Delivery(parameters),
        "delivery_review" => DeliveryReview(parameters),
        "merge_pr" => MergeDelivery(parameters),
        "integrate" => Integrate(parameters),
        "gc" => GarbageCollect(parameters),
        "block" => Block(parameters),
        "cancel" => Cancel(parameters),
        "unblock" => Unblock(parameters),
        "retry" => Retry(parameters),
        "recover" => Recover(parameters),
        "assume" => Assume(parameters),
        "rules" => Rules(parameters),
        "rule_show" => RuleShow(parameters),
        "rule_add" => RuleAdd(parameters),
        "rule_update" => RuleUpdate(parameters),
        "rule_archive" => RuleArchive(parameters),
        "postmortems" => Postmortems(parameters),
        "postmortem_show" => PostmortemShow(parameters),
        "postmortem_add" => PostmortemAdd(parameters),
        "postmortem_update" => PostmortemEdit(parameters),
        "postmortem_close" => PostmortemClose(parameters),
        "rules_review" => RuleReview(parameters),
        "rules_review_status" => RuleReviewStatus(parameters),
        "rules_review_complete" => RuleReviewComplete(parameters),
        "board_review" => BoardReview(parameters),
        "board_review_status" => BoardReviewStatus(parameters),
        "board_review_complete" => BoardReviewComplete(parameters),
        "archive" => Archive(parameters),
        "restore" => Restore(parameters),
        "stats" => Board().Stats(),
        "quota" => Quota(parameters),
        "doctor" => Doctor(),
        _ => throw new FleetException($"unknown method {method}", "unknown_method"),
    };

    private InitResult Init(JsonElement parameters)
    {
        var result = FleetInitializer.Initialize(
            _root,
            Param(parameters, "base_branch"),
            ParamInt(parameters, "wip"),
            ParamBool(parameters, "force") ?? false);
        _board = null;
        return result;
    }

    private BoardStatus Status(JsonElement parameters)
    {
        _ = parameters;
        return EffectiveStatus() with
        {
            Quota = StatusQuota(),
            EngineVersion = EngineVersion,
            EngineProtocol = EngineProtocol,
        };
    }

    private QuotaPlan StatusQuota()
    {
        try
        {
            return FleetQuota.Cached(_root);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return new QuotaPlan
            {
                GeneratedAt = FleetTime.UtcNow(),
                Degraded = true,
                Reason = "quota probe failed",
                ProbeOk = false,
                ProbeError = exception.Message,
                Cached = false,
            };
        }
    }

    private bool Paused()
    {
        return File.Exists(FleetRoot.PausePath(_root));
    }

    private BoardStatus EffectiveStatus()
    {
        var status = Board().StatusSummary();
        return Paused()
            ? status with
            {
                Paused = true,
                NeedsTick = false,
                Reasons = ["paused"],
            }
            : status;
    }

    private object BoardTasks()
    {
        return Board().BoardTasks();
    }

    private object Context()
    {
        var initialized = FleetRoot.HasBoard(_root);
        BoardStatus? status = initialized ? EffectiveStatus() : null;
        var branch = SafeGit(["branch", "--show-current"]);
        var head = SafeGit(["rev-parse", "--short", "HEAD"]);
        var porcelain = SafeGit(["status", "--short", "--branch"]);
        var log = SafeGit(["log", "--oneline", "-15"]);
        var lastCommit = SafeGit(["log", "-1", "--pretty=format:%h%x09%an%x09%ar%x09%s"]);
        var diffStat = SafeGit(["diff", "--stat"]);
        var files = SafePaths();
        var goalPath = Path.Combine(_root, FleetRoot.FleetDir, "GOAL.md");
        var goal = File.Exists(goalPath)
            ? Truncate(File.ReadAllText(goalPath), 8_000)
            : null;
        var ruleList = FleetRoot.HasBoard(_root) ? new FleetRules(_root).List() : [];
        var rules = ruleList.Select(rule => new
        {
            id = rule.Id,
            title = rule.Title,
            kind = rule.Kind,
            severity = rule.Severity,
            enforcement = rule.Enforcement,
            check = rule.Check,
            scope = rule.Scope,
            prevention_task = rule.PreventionTask,
        }).ToArray();

        var postmortemList = FleetRoot.HasBoard(_root) ? new FleetPostmortems(_root).List(includeClosed: false) : [];
        var postmortems = postmortemList.Select(item => new
        {
            id = item.Id,
            title = item.Title,
            severity = item.Severity,
            status = item.Status,
            root_cause = item.RootCause,
            prevention = item.Prevention,
            source_task = item.SourceTask,
            rule_ids = item.RuleIds,
            gate_task_ids = item.GateTaskIds,
            created_at = item.CreatedAt,
        }).ToArray();
        var ruleReview = FleetRoot.HasBoard(_root) ? new FleetRuleReviews(_root).Status() : null;
        var boardReview = FleetRoot.HasBoard(_root) ? new FleetBoardReviews(_root).Status() : null;
        var text = ContextText(
            initialized,
            status,
            branch,
            head,
            lastCommit,
            porcelain,
            diffStat,
            log,
            files.Count,
            goal);

        return new
        {
            root = _root,
            initialized,
            board = status,
            rules,
            rule_count = rules.Length,
            postmortems,
            postmortem_count = postmortems.Length,
            rule_review = ruleReview,
            board_review = boardReview,
            git = new
            {
                branch = string.IsNullOrWhiteSpace(branch) ? null : branch.Trim(),
                head = string.IsNullOrWhiteSpace(head) ? null : head.Trim(),
                status = string.IsNullOrWhiteSpace(porcelain) ? null : porcelain.Trim(),
                last_commit = string.IsNullOrWhiteSpace(lastCommit) ? null : lastCommit.Trim(),
                diff_stat = string.IsNullOrWhiteSpace(diffStat) ? null : Truncate(diffStat, 4_000),
                recent_commits = string.IsNullOrWhiteSpace(log)
                    ? []
                    : log.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            },
            repo = new
            {
                tracked_files = files.Count,
                sample_files = files.Sample,
            },
            goal,
            text,
        };
    }

    private string ContextText(
        bool initialized,
        BoardStatus? status,
        string branch,
        string head,
        string lastCommit,
        string porcelain,
        string diffStat,
        string log,
        int trackedFiles,
        string? goal)
    {
        var counts = status?.Counts;
        var countsLine = counts is null
            ? string.Empty
            : string.Join(
                " · ",
                new (string Name, int Value)[]
                {
                    ("backlog", counts.Backlog),
                    ("ready", counts.Ready),
                    ("doing", counts.Doing),
                    ("review", counts.Review),
                    ("done", counts.Done),
                    ("blocked", counts.Blocked),
                    ("cancelled", counts.Cancelled),
                }
                    .Where(static item => item.Value > 0)
                    .Select(static item => $"{item.Name} {item.Value}"));

        var boardLine = !initialized
            ? "not initialized (no fleet record)"
            : countsLine.Length > 0
                ? countsLine
                : "empty board";
        var recent = string.IsNullOrWhiteSpace(log)
            ? "none"
            : string.Join(
                "\n",
                log.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        var lines = new List<string>
        {
            $"Root: {_root}",
            $"Board: {boardLine}",
            $"Branch: {(string.IsNullOrWhiteSpace(branch) ? "unknown" : branch.Trim())} @ {(string.IsNullOrWhiteSpace(head) ? "unknown" : head.Trim())}",
            $"Last commit: {(string.IsNullOrWhiteSpace(lastCommit) ? "none" : lastCommit.Trim())}",
            $"Working tree:\n{(string.IsNullOrWhiteSpace(porcelain) ? "clean" : porcelain.Trim())}",
            $"Diff stat:\n{(string.IsNullOrWhiteSpace(diffStat) ? "none" : Truncate(diffStat, 4_000))}",
            $"Recent commits:\n{recent}",
            $"Tracked files: {trackedFiles}",
        };
        if (!string.IsNullOrWhiteSpace(status?.Capacity?.Reason))
        {
            lines.Add($"Capacity: {status.Capacity.Reason}");
        }

        if (!string.IsNullOrWhiteSpace(goal))
        {
            lines.Add($"Goal:\n{goal}");
        }

        return string.Join("\n\n", lines);
    }

    private string SafeGit(string[] args)
    {
        try
        {
            return GitRunner.Out(_root, args) ?? string.Empty;
        }
        catch (Exception exception) when (exception is FleetException or InvalidOperationException)
        {
            return string.Empty;
        }
    }

    private PathListing SafePaths()
    {
        try
        {
            return GitRunner.ListPaths(_root, 200);
        }
        catch (Exception exception) when (exception is FleetException or InvalidOperationException)
        {
            return new PathListing(0, []);
        }
    }

    private static string Truncate(string value, int max)
    {
        return value.Length <= max ? value : string.Concat(value.AsSpan(0, max), "\n…");
    }

    private object NeedsTick(JsonElement parameters)
    {
        var force = ParamBool(parameters, "force") ?? false;
        var loop = new FleetLoop(_root);
        var status = loop.Status(force);
        return new
        {
            needs_tick = status.NeedsTick,
            reasons = status.Reasons,
            paused = loop.Paused(),
            status,
        };
    }

    private OcFleet.Core.LoopDecision LoopDecide(JsonElement parameters)
    {
        return new FleetLoop(_root).Decide(ParseObservation(parameters));
    }

    private OcFleet.Core.LoopStatusInfo LoopTick(JsonElement parameters)
    {
        var error = Param(parameters, "error");
        var observation = ParseObservation(parameters);
        return new FleetLoop(_root).RecordTick(
            ParamBool(parameters, "success") ?? false,
            ParamBool(parameters, "waiting_for_user") ?? observation.PendingForms > 0,
            ParamBool(parameters, "context_error") ?? LooksLikeContextError(error),
            error);
    }

    private OcFleet.Core.LoopStatusInfo LoopStatus(JsonElement parameters) =>
        new FleetLoop(_root).StatusInfo(ParseObservation(parameters));

    private OcFleet.Core.LoopStatusInfo LoopReset() => new FleetLoop(_root).Reset();

    private object LoopPreflight() => new
    {
        initialized = FleetRoot.HasBoard(_root),
        paused = new FleetLoop(_root).Paused(),
    };

    private object LoopPause()
    {
        _ = new FleetLoop(_root).Pause();
        return new { paused = true };
    }

    private object LoopResume()
    {
        _ = new FleetLoop(_root).Resume();
        return new { paused = false };
    }

    private bool LoopTicker(JsonElement parameters)
    {
        var action = Required(parameters, "action");
        if (action == "claim" && !FleetRoot.HasBoard(_root))
        {
            return false;
        }

        var ticker = new FleetTicker(_root);
        var owner = Required(parameters, "owner");
        return action switch
        {
            "claim" => ticker.Claim(owner, ParamInt(parameters, "pid") ?? Environment.ProcessId),
            "release" => ticker.Release(owner),
            _ => throw new FleetException("ticker action must be claim or release", "invalid_params"),
        };
    }

    private SyncPlan SyncPlan(JsonElement parameters)
    {
        var (config, explicitConfig) = ParseSyncConfig(parameters);
        return new FleetSyncService(_root).Plan(explicitConfig ? config : null);
    }

    private SyncStatus SyncEnable(JsonElement parameters)
    {
        var (config, _) = ParseSyncConfig(parameters);
        var confirmed = ParamBool(parameters, "confirmed") ?? false;
        return new FleetSyncService(_root).Enable(config, confirmed);
    }

    private SyncStatus SyncStatus(JsonElement parameters)
    {
        _ = parameters;
        return new FleetSyncService(_root).Status();
    }

    private SyncRunResult SyncNow(JsonElement parameters) =>
        new FleetSyncService(_root).Now(ParamBool(parameters, "dry_run") ?? false);

    private SyncStatus SyncDisable(JsonElement parameters)
    {
        _ = parameters;
        return new FleetSyncService(_root).Disable();
    }

    /// <summary>
    /// The sync tools send a flat snake_case payload. A nested `config` object is
    /// also accepted for callers that already build one; flat keys win.
    /// </summary>
    private static (FleetSyncConfig Config, bool Explicit) ParseSyncConfig(JsonElement parameters)
    {
        if (parameters.ValueKind != JsonValueKind.Object)
        {
            return (new FleetSyncConfig(), false);
        }

        var hasNested = parameters.TryGetProperty("config", out var nested)
                        && nested.ValueKind == JsonValueKind.Object;
        FleetSyncConfig config;
        SyncConfigInput? flat;
        try
        {
            config = hasNested
                ? nested.Deserialize<FleetSyncConfig>(FleetJson.ConfigOptions) ?? new FleetSyncConfig()
                : new FleetSyncConfig();
            config = config with { Mapping = NormalizeSyncMapping(config.Mapping) };
            flat = parameters.Deserialize<SyncConfigInput>(FleetJson.ConfigOptions);
        }
        catch (JsonException)
        {
            throw new FleetException("invalid sync configuration", "invalid_params");
        }

        var explicitConfig = hasNested;
        if (flat is null)
        {
            return (config, explicitConfig);
        }

        if (flat.Provider is { } provider)
        {
            config = config with { Provider = NormalizeSyncProvider(provider) };
            explicitConfig = true;
        }

        if (flat.Mode is { } mode)
        {
            config = config with { Mode = NormalizeSyncMode(mode) };
            explicitConfig = true;
        }

        if (flat.Board is { } board)
        {
            var current = config.Board ?? new SyncBoardRef();
            config = config with
            {
                Board = new SyncBoardRef
                {
                    Owner = board.Owner ?? current.Owner,
                    Repo = board.Repo ?? current.Repo,
                    Number = board.Number ?? current.Number,
                    Name = board.Name ?? current.Name,
                    Url = board.Url ?? current.Url,
                },
            };
            explicitConfig = true;
        }

        if (flat.Mapping is { Count: > 0 } mapping)
        {
            var merged = new Dictionary<string, string>(
                config.Mapping ?? new Dictionary<string, string>(StringComparer.Ordinal),
                StringComparer.Ordinal);
            foreach (var pair in mapping)
            {
                if (!string.IsNullOrWhiteSpace(pair.Key))
                {
                    merged[pair.Key.Trim().ToLowerInvariant()] = pair.Value;
                }
            }

            config = config with { Mapping = merged };
            explicitConfig = true;
        }

        if (flat.ImportNew is { } importNew)
        {
            config = config with { ImportNew = importNew };
            explicitConfig = true;
        }

        if (flat.ExportNew is { } exportNew)
        {
            config = config with { ExportNew = exportNew };
            explicitConfig = true;
        }

        if (flat.CloseRemoteOnDone is { } closeRemoteOnDone)
        {
            config = config with { CloseRemoteOnDone = closeRemoteOnDone };
            explicitConfig = true;
        }

        if (flat.ConflictPolicy is { } conflictPolicy)
        {
            config = config with { ConflictPolicy = conflictPolicy };
            explicitConfig = true;
        }

        if (flat.Enabled is { } enabled)
        {
            config = config with { Enabled = enabled };
            explicitConfig = true;
        }

        return (config, explicitConfig);
    }

    private static Dictionary<string, string> NormalizeSyncMapping(Dictionary<string, string>? mapping)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (mapping is null)
        {
            return result;
        }

        foreach (var pair in mapping)
        {
            if (!string.IsNullOrWhiteSpace(pair.Key))
            {
                result[pair.Key.Trim().ToLowerInvariant()] = pair.Value?.Trim() ?? string.Empty;
            }
        }

        return result;
    }

    private static string NormalizeSyncProvider(string provider)
    {
        var value = provider.Trim().ToLowerInvariant();
        return value switch
        {
            "" or "github" => "github",
            "gitlab" => "gitlab",
            _ => throw new FleetException(
                $"unsupported kanban provider '{provider}'; expected github or gitlab",
                "sync_unsupported"),
        };
    }

    private static string NormalizeSyncMode(string mode) =>
        mode.Trim().ToLowerInvariant() switch
        {
            "" or "bidirectional" or "plan" => "bidirectional",
            "pull" or "import" => "import",
            "push" or "export" => "export",
            _ => throw new FleetException(
                "sync mode must be plan, pull, push, or bidirectional",
                "invalid_params"),
        };

    private sealed record SyncConfigInput
    {
        public string? Provider { get; init; }
        public string? Mode { get; init; }
        public SyncBoardRef? Board { get; init; }
        public Dictionary<string, string>? Mapping { get; init; }
        public bool? ImportNew { get; init; }
        public bool? ExportNew { get; init; }
        public bool? CloseRemoteOnDone { get; init; }
        public string? ConflictPolicy { get; init; }
        public bool? Enabled { get; init; }
    }

    private object Tool(JsonElement parameters)
    {
        var name = Required(parameters, "name");
        if (!name.StartsWith("fleet_", StringComparison.Ordinal))
        {
            throw new FleetException("tool name must start with fleet_", "invalid_params");
        }

        var method = name["fleet_".Length..];
        var input = parameters.TryGetProperty("input", out var value)
                    && value.ValueKind == JsonValueKind.Object
            ? value
            : default;
        var merged = MergeToolInput(input, Param(parameters, "session"));
        var result = Dispatch(method, merged);
        if (method == "board" && result is BoardRenderResult board)
        {
            return new { content = board.Text };
        }

        return new { content = JsonSerializer.Serialize(result, ToolJsonOptions) };
    }

    private static JsonElement MergeToolInput(JsonElement input, string? session)
    {
        var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (input.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in input.EnumerateObject())
            {
                values[property.Name] = property.Value.Clone();
            }
        }

        if (!string.IsNullOrWhiteSpace(session)
            && !values.ContainsKey("session"))
        {
            values["session"] = JsonSerializer.SerializeToElement(session);
        }

        return JsonSerializer.SerializeToElement(values, EngineJsonOptions);
    }

    private static LoopObservation ParseObservation(JsonElement parameters)
    {
        var session = parameters.ValueKind == JsonValueKind.Object
                      && parameters.TryGetProperty("session", out var value)
                      && value.ValueKind == JsonValueKind.Object
            ? value
            : default;
        return new LoopObservation
        {
            Force = ParamBool(parameters, "force") ?? false,
            ContextTokens = ParamInt(parameters, "context_tokens"),
            CompactionFailed = ParamBool(parameters, "compaction_failed") ?? false,
            SessionExists = ParamBool(session, "exists") ?? true,
            SessionBusyAt = ParamLong(session, "busy"),
            SessionIdleAt = ParamLong(session, "idle"),
            PendingForms = ParamInt(session, "pending_forms") ?? 0,
            FormTitle = Param(session, "form_title"),
            LastMessageType = Param(session, "last_message_type"),
            LastMessageText = Param(session, "last_message_text"),
        };
    }

    private static bool LooksLikeContextError(string? error)
    {
        if (string.IsNullOrWhiteSpace(error))
        {
            return false;
        }

        string[] terms = ["context", "token", "too long", "maximum", "compact", "overflow", "length"];
        return terms.Any(term => error.Contains(term, StringComparison.OrdinalIgnoreCase));
    }

    private BoardRenderResult Board(JsonElement parameters)
    {
        var format = Param(parameters, "format") ?? "markdown";
        return new BoardRenderResult(format, FleetBoardRenderer.Render(Board(), format));
    }

    private sealed record BoardRenderResult(string Format, string Text);

    private object List(JsonElement parameters)
    {
        TaskStatus? status = Param(parameters, "status") is { } value
            ? FleetValues.ParseStatus(value)
            : null;
        return Board().ListTasks(
            status,
            ParamBool(parameters, "ready") ?? false,
            ParamInt(parameters, "limit"),
            ParamBool(parameters, "include_archived") ?? false,
            ParamInt(parameters, "offset"));
    }

    private FleetTask Show(JsonElement parameters) =>
        Board().GetTask(
            Required(parameters, "id"),
            ParamBool(parameters, "reviews") ?? false);

    private FleetTask Add(JsonElement parameters)
    {
        var touches = ParamStrings(parameters, "touches");
        return Board().AddTask(new AddTaskRequest
        {
            Title = Required(parameters, "title"),
            Body = Param(parameters, "body") ?? string.Empty,
            Acceptance = Param(parameters, "acceptance") ?? string.Empty,
            Touches = touches is null ? null : FleetValues.NormalizeTouches(touches),
            Size = Param(parameters, "size") is { } size ? FleetValues.ParseSize(size) : TaskSize.S,
            Risk = Param(parameters, "risk") is { } risk ? FleetValues.ParseRisk(risk) : TaskRisk.Standard,
            Priority = ParamInt(parameters, "priority") ?? 50,
            Iteration = ParamInt(parameters, "iteration"),
            ParentId = Param(parameters, "parent_id"),
            DependsOn = ParamStrings(parameters, "depends_on"),
            ReviewCount = ParamInt(parameters, "review_count"),
            VerifyRequired = ParamBool(parameters, "verify_required"),
            Ready = ParamBool(parameters, "ready") ?? false,
            Actor = Param(parameters, "actor") ?? "opencode",
        });
    }

    private FleetTask Refine(JsonElement parameters)
    {
        var changes = new UpdateTaskRequest
        {
            Title = Param(parameters, "title"),
            Acceptance = Param(parameters, "acceptance"),
            Touches = ParamStrings(parameters, "touches") is { } touches
                ? FleetValues.NormalizeTouches(touches)
                : null,
            Size = Param(parameters, "size") is { } size ? FleetValues.ParseSize(size) : null,
            Risk = Param(parameters, "risk") is { } risk ? FleetValues.ParseRisk(risk) : null,
            Priority = ParamInt(parameters, "priority"),
            Iteration = ParamInt(parameters, "iteration"),
            ReviewCount = ParamInt(parameters, "review_count"),
            VerifyRequired = ParamBool(parameters, "verify_required"),
            Body = Param(parameters, "body"),
            Actor = Param(parameters, "actor") ?? "opencode",
        };
        return Board().Refine(
            Required(parameters, "id"),
            ParamBool(parameters, "ready") ?? true,
            Param(parameters, "actor") ?? "opencode",
            changes);
    }

    private FleetTask Dependency(JsonElement parameters) =>
        Board().AddDependency(
            Required(parameters, "id"),
            Required(parameters, "depends_on"));

    private object ClaimNext(JsonElement parameters)
    {
        var task = Board().ClaimNext(
            Param(parameters, "owner") ?? "fleet-worker",
            Param(parameters, "session"),
            ParamInt(parameters, "lease_minutes"));
        return new
        {
            task,
            reason = task is null ? "no eligible ready task" : null,
        };
    }

    private FleetTask Claim(JsonElement parameters) =>
        Board().ClaimTask(
            Required(parameters, "id"),
            Param(parameters, "owner") ?? "fleet-worker",
            Param(parameters, "session"),
            ParamInt(parameters, "lease_minutes"));

    private FleetTask Attach(JsonElement parameters) =>
        Board().AttachSession(
            Required(parameters, "id"),
            Required(parameters, "session"));

    private FleetTask Heartbeat(JsonElement parameters) =>
        Board().Heartbeat(
            Required(parameters, "id"),
            ParamInt(parameters, "minutes"));

    private FleetTask Checkpoint(JsonElement parameters) =>
        Board().Checkpoint(
            Required(parameters, "id"),
            Required(parameters, "note"),
            Param(parameters, "next") ?? string.Empty,
            Param(parameters, "actor") ?? "worker",
            ParamBool(parameters, "extend_lease") ?? true);

    private FleetTask Handoff(JsonElement parameters) =>
        Board().Handoff(
            Required(parameters, "id"),
            Required(parameters, "note"),
            Required(parameters, "next"));

    private FleetTask Submit(JsonElement parameters) =>
        Board().Submit(
            Required(parameters, "id"),
            Param(parameters, "summary") ?? string.Empty,
            Param(parameters, "head"),
            Param(parameters, "evidence") ?? string.Empty,
            ParamStrings(parameters, "tests") ?? []);

    private FleetTask Review(JsonElement parameters) =>
        Board().RecordReview(
            Required(parameters, "id"),
            Required(parameters, "family"),
            FleetValues.ParseVerdict(Required(parameters, "verdict")),
            Param(parameters, "model"),
            Param(parameters, "summary") ?? string.Empty,
            Param(parameters, "findings") ?? string.Empty,
            Param(parameters, "session"));

    private FleetTask Verify(JsonElement parameters) =>
        Board().RecordVerification(
            Required(parameters, "id"),
            FleetValues.ParseVerification(Required(parameters, "status")),
            Param(parameters, "evidence") ?? string.Empty,
            Param(parameters, "session"));

    private FleetTask Finish(JsonElement parameters) =>
        Board().Finish(
            Required(parameters, "id"),
            Param(parameters, "summary") ?? string.Empty,
            Param(parameters, "degraded_review"),
            ParamBool(parameters, "force") ?? false);

    private DeliveryRecord Deliver(JsonElement parameters) =>
        Board().Deliver(
            Required(parameters, "id"),
            Param(parameters, "actor") ?? "opencode");

    private DeliveryRecord Delivery(JsonElement parameters) =>
        Board().RefreshDelivery(
            Required(parameters, "id"),
            Param(parameters, "actor") ?? "opencode");

    private DeliveryRecord DeliveryReview(JsonElement parameters) =>
        Board().RecordDeliveryReview(
            Required(parameters, "id"),
            FleetValues.ParseVerdict(Required(parameters, "verdict")),
            Required(parameters, "reviewer"),
            Param(parameters, "summary") ?? string.Empty,
            Param(parameters, "actor") ?? "opencode");

    private FleetTask MergeDelivery(JsonElement parameters) =>
        Board().MergeDelivery(
            Required(parameters, "id"),
            Param(parameters, "actor") ?? "opencode");

    private IntegrationResult Integrate(JsonElement parameters) =>
        Board().Integrate(
            ParamStrings(parameters, "tasks"),
            ParamBool(parameters, "auto") ?? false,
            Param(parameters, "test"),
            ParamBool(parameters, "promote"),
            ParamBool(parameters, "create_conflict_tasks") ?? true,
            Param(parameters, "actor") ?? "opencode");

    private GcResult GarbageCollect(JsonElement parameters) =>
        Board().GarbageCollect(
            ParamBool(parameters, "force") ?? false,
            ParamBool(parameters, "dry_run") ?? false,
            Param(parameters, "actor") ?? "opencode");

    private FleetTask Block(JsonElement parameters) =>
        Board().BlockTask(
            Required(parameters, "id"),
            Required(parameters, "reason"),
            Param(parameters, "actor") ?? "opencode");

    private FleetTask Cancel(JsonElement parameters) =>
        Board().CancelTask(
            Required(parameters, "id"),
            Required(parameters, "reason"),
            Param(parameters, "actor") ?? "opencode");

    private FleetTask Unblock(JsonElement parameters) =>
        Board().Unblock(Required(parameters, "id"), Param(parameters, "actor") ?? "opencode");

    private FleetTask Retry(JsonElement parameters) =>
        Board().Retry(Required(parameters, "id"), Param(parameters, "actor") ?? "opencode");

    private IReadOnlyList<RecoveredTask> Recover(JsonElement parameters) =>
        Board().Recover(Param(parameters, "actor") ?? "opencode");

    private object Assume(JsonElement parameters)
    {
        if (ParamBool(parameters, "list") ?? false)
        {
            return Board().ListAssumptions();
        }

        return Board().AddAssumption(
            Required(parameters, "text"),
            Param(parameters, "why") ?? string.Empty,
            Param(parameters, "task_id"),
            ParamBool(parameters, "reversible") ?? true,
            Param(parameters, "actor") ?? "opencode");
    }

    private object Rules(JsonElement parameters)
    {
        var rules = new FleetRules(_root);
        var list = rules.List(
            ParamBool(parameters, "include_inactive") ?? false,
            ParamStrings(parameters, "touches"));
        return new
        {
            count = list.Count,
            rules = list,
            markdown = rules.RenderMarkdown(list),
        };
    }

    private ProjectRule RuleShow(JsonElement parameters) =>
        new FleetRules(_root).Get(Required(parameters, "id"));

    private ProjectRule RuleAdd(JsonElement parameters) =>
        new FleetRules(_root).Add(
            Required(parameters, "title"),
            Required(parameters, "text"),
            Param(parameters, "kind") ?? "requirement",
            Param(parameters, "severity") ?? "must",
            Param(parameters, "enforcement") ?? "review",
            Param(parameters, "check"),
            ParamStrings(parameters, "scope") ?? [],
            Param(parameters, "source") ?? "user",
            Param(parameters, "source_task"),
            Param(parameters, "prevention_task"));

    private ProjectRule RuleUpdate(JsonElement parameters)
    {
        var update = new RuleUpdate
        {
            Title = Has(parameters, "title") ? Param(parameters, "title") : null,
            Text = Has(parameters, "text") ? Param(parameters, "text") : null,
            Kind = Has(parameters, "kind") ? Param(parameters, "kind") : null,
            Severity = Has(parameters, "severity") ? Param(parameters, "severity") : null,
            Enforcement = Has(parameters, "enforcement") ? Param(parameters, "enforcement") : null,
            Check = Has(parameters, "check") ? Param(parameters, "check") ?? string.Empty : null,
            Scope = Has(parameters, "scope") ? ParamStrings(parameters, "scope") ?? [] : null,
            PreventionTask = Has(parameters, "prevention_task")
                ? Param(parameters, "prevention_task") ?? string.Empty
                : null,
            Active = ParamBool(parameters, "active"),
        };
        return new FleetRules(_root).Update(Required(parameters, "id"), update);
    }

    private ProjectRule RuleArchive(JsonElement parameters) =>
        new FleetRules(_root).Archive(Required(parameters, "id"));

    private object Postmortems(JsonElement parameters)
    {
        var store = new FleetPostmortems(_root);
        var items = store.List(ParamBool(parameters, "include_closed") ?? true);
        return new
        {
            count = items.Count,
            postmortems = items,
            markdown = store.RenderMarkdown(items),
        };
    }

    private Postmortem PostmortemShow(JsonElement parameters) =>
        new FleetPostmortems(_root).Get(Required(parameters, "id"));

    private Postmortem PostmortemAdd(JsonElement parameters) =>
        new FleetPostmortems(_root).Add(new PostmortemInput
        {
            Title = Required(parameters, "title"),
            Summary = Param(parameters, "summary") ?? string.Empty,
            Impact = Param(parameters, "impact") ?? string.Empty,
            RootCause = Required(parameters, "root_cause"),
            Detection = Param(parameters, "detection") ?? string.Empty,
            Resolution = Required(parameters, "resolution"),
            Prevention = Param(parameters, "prevention") ?? string.Empty,
            Severity = Param(parameters, "severity") ?? "major",
            Status = Param(parameters, "status") ?? "open",
            SourceTask = Param(parameters, "source_task"),
            RuleIds = ParamStrings(parameters, "rule_ids") ?? [],
            GateTaskIds = ParamStrings(parameters, "gate_task_ids") ?? [],
        });

    private Postmortem PostmortemEdit(JsonElement parameters)
    {
        var update = new PostmortemUpdate
        {
            Title = Has(parameters, "title") ? Param(parameters, "title") : null,
            Summary = Has(parameters, "summary") ? Param(parameters, "summary") : null,
            Impact = Has(parameters, "impact") ? Param(parameters, "impact") : null,
            RootCause = Has(parameters, "root_cause") ? Param(parameters, "root_cause") : null,
            Detection = Has(parameters, "detection") ? Param(parameters, "detection") : null,
            Resolution = Has(parameters, "resolution") ? Param(parameters, "resolution") : null,
            Prevention = Has(parameters, "prevention") ? Param(parameters, "prevention") : null,
            Severity = Has(parameters, "severity") ? Param(parameters, "severity") : null,
            Status = Has(parameters, "status") ? Param(parameters, "status") : null,
            SourceTask = Has(parameters, "source_task") ? Param(parameters, "source_task") : null,
            RuleIds = Has(parameters, "rule_ids") ? ParamStrings(parameters, "rule_ids") : null,
            GateTaskIds = Has(parameters, "gate_task_ids") ? ParamStrings(parameters, "gate_task_ids") : null,
        };
        return new FleetPostmortems(_root).Update(Required(parameters, "id"), update);
    }

    private Postmortem PostmortemClose(JsonElement parameters) =>
        new FleetPostmortems(_root).Update(Required(parameters, "id"), new PostmortemUpdate { Status = "closed" });

    private object RuleReview(JsonElement parameters)
    {
        var reviews = new FleetRuleReviews(_root);
        var status = reviews.Status();
        if (!status.Due)
        {
            return new { due = false, status, task_id = (string?)null, created = false };
        }

        if (status.TaskId is { Length: > 0 } existingId)
        {
            try
            {
                var existing = Board().GetTask(existingId);
                if (existing.Status is not (TaskStatus.Done or TaskStatus.Cancelled))
                {
                    return new { due = true, status, task_id = existingId, created = false };
                }
            }
            catch (FleetException)
            {
                // The linked review task is gone; create a fresh one.
            }
        }

        var task = Board().AddTask(new AddTaskRequest
        {
            Title = "Review project rules and post-mortems",
            Body = "Review every active project rule and open post-mortem. Merge duplicates, archive rules that no longer apply, resolve contradictions, tighten scopes, and update or add enforcement checks. Convert unresolved prevention into linked board tasks. Do not change product code in this task. Call fleet_rules_review_complete when the review is finished.",
            Acceptance = "Every rule and open post-mortem was reviewed; duplicates merged, stale rules archived, contradictions resolved, and remaining prevention work linked to board tasks; fleet_rules_review_complete was called.",
            Touches = [],
            Size = TaskSize.Xs,
            Risk = TaskRisk.Standard,
            Priority = 80,
            Ready = true,
            Actor = "fleet",
        });
        reviews.SetTask(task.Id);
        return new { due = true, status = reviews.Status(), task_id = task.Id, created = true };
    }

    private RuleReviewStatus RuleReviewStatus(JsonElement parameters) =>
        new FleetRuleReviews(_root).Status();

    private RuleReviewStatus RuleReviewComplete(JsonElement parameters) =>
        new FleetRuleReviews(_root).MarkReviewed(ParamInt(parameters, "interval_days"));

    private object BoardReview(JsonElement parameters)
    {
        var reviews = new FleetBoardReviews(_root);
        var status = reviews.Status();
        if (!status.Due)
        {
            return new { due = false, status, task_id = (string?)null, created = false };
        }

        if (status.TaskId is { Length: > 0 } existingId)
        {
            try
            {
                var existing = Board().GetTask(existingId);
                if (existing.Status is not (TaskStatus.Done or TaskStatus.Cancelled))
                {
                    return new { due = true, status, task_id = existingId, created = false };
                }
            }
            catch (FleetException)
            {
                // The linked review task is gone; create a fresh one.
            }
        }

        var task = Board().AddTask(new AddTaskRequest
        {
            Title = "Review and prune the fleet board",
            Body = "Run the normal hygiene first: fleet_recover, fleet_integrate with auto, and fleet_gc. Then review every active task: make ready work actually claimable (acceptance, size, risk, touches, dependencies, priority), split oversized work, cancel obsolete tasks with a precise reason, refresh stale blocked reasons, and archive integrated done or cancelled tasks that no longer need board space. Use fleet_archive and fleet_restore. Do not change product code in this task. Call fleet_board_review_complete when the review is finished.",
            Acceptance = "Expired leases recovered, integrated work merged and collected, every active task is in the correct column with valid metadata, obsolete tasks are cancelled, integrated done and cancelled tasks are archived when appropriate, and fleet_board_review_complete was called.",
            Touches = [],
            Size = TaskSize.Xs,
            Risk = TaskRisk.Standard,
            Priority = 60,
            Ready = true,
            Actor = "fleet",
        });
        reviews.SetTask(task.Id);
        return new { due = true, status = reviews.Status(), task_id = task.Id, created = true };
    }

    private BoardReviewStatus BoardReviewStatus(JsonElement parameters) =>
        new FleetBoardReviews(_root).Status();

    private BoardReviewStatus BoardReviewComplete(JsonElement parameters) =>
        new FleetBoardReviews(_root).MarkReviewed(ParamInt(parameters, "interval_days"));

    private FleetTask Archive(JsonElement parameters) =>
        Board().ArchiveTask(
            Required(parameters, "id"),
            Required(parameters, "reason"),
            Param(parameters, "actor") ?? "fleet");

    private FleetTask Restore(JsonElement parameters) =>
        Board().RestoreTask(
            Required(parameters, "id"),
            Param(parameters, "actor") ?? "fleet");

    private static bool Has(JsonElement parameters, string name) =>
        parameters.ValueKind == JsonValueKind.Object && parameters.TryGetProperty(name, out _);

    private QuotaPlan Quota(JsonElement parameters)
    {
        var plan = FleetQuota.Probe(
            _root,
            ParamBool(parameters, "refresh") ?? false,
            ParamInt(parameters, "max_age"));
        return ParamInt(parameters, "for_review") is { } count
            ? plan with { Selected = FleetQuota.PickReviewers(plan, count) }
            : plan;
    }

    private DoctorResult Doctor()
    {
        var checks = new List<DoctorCheck>
        {
            new()
            {
                Check = "git",
                Ok = GitRunner.IsInsideWorkTree(_root),
                Detail = _root,
            },
            new()
            {
                Check = "board",
                Ok = FleetRoot.HasBoard(_root),
                Path = FleetRoot.BoardPath(_root),
            },
            new()
            {
                Check = "engine",
                Ok = true,
                Detail = "in-process C# engine",
            },
        };
        if (FleetRoot.HasBoard(_root))
        {
            var config = FleetConfig.Load(_root);
            var capacity = FleetCapacity.Plan(
                config,
                CapacitySnapshot.Detect(_root),
                []);
            checks.Add(new DoctorCheck
            {
                Check = "capacity",
                Ok = !capacity.HardBlock,
                Detail = capacity.Reason,
            });
        }

        var services = OpenCodeServices();
        checks.Add(new DoctorCheck
        {
            Check = "opencode_services",
            Ok = services.Count <= 1,
            Detail = services.Count == 0
                ? "no opencode serve --service process detected"
                : $"{services.Count} service process(es): {string.Join(" | ", services)}",
        });

        return new DoctorResult
        {
            Ok = checks.Where(static check => check.Check is "git" or "board" or "engine" or "capacity" or "opencode_services")
                .All(static check => check.Ok),
            Checks = checks,
        };
    }

    private static List<string> OpenCodeServices()
    {
        if (OperatingSystem.IsWindows())
        {
            return [];
        }

        try
        {
            var result = ProcessRunner.Run(
                "/bin/ps",
                ["-axo", "pid=,command="],
                Environment.CurrentDirectory,
                3_000);
            if (result.ExitCode != 0)
            {
                return [];
            }

            return result.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(static line => line.Trim())
                .Where(static line =>
                    line.Contains("opencode", StringComparison.OrdinalIgnoreCase) &&
                    line.Contains("serve --service", StringComparison.Ordinal))
                .Select(static line => line.Length <= 300 ? line : string.Concat(line.AsSpan(0, 300), "…"))
                .ToList();
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return [];
        }
    }

    private FleetBoard Board() =>
        _board ??= FleetRoot.HasBoard(_root)
            ? FleetBoard.Open(_root)
            : throw new FleetException(
                $"fleet is not initialized at {_root}",
                "not_initialized");

    private static string Required(JsonElement parameters, string name) =>
        Param(parameters, name) ?? throw new FleetException($"missing {name}", "invalid_params");

    private static string? Param(JsonElement parameters, string name)
    {
        if (parameters.ValueKind != JsonValueKind.Object
            || !parameters.TryGetProperty(name, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.ToString(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => value.GetRawText(),
        };
    }

    private static int? ParamInt(JsonElement parameters, string name)
    {
        var value = Param(parameters, name);
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : throw new FleetException($"{name} must be an integer", "invalid_params");
    }

    private static long? ParamLong(JsonElement parameters, string name)
    {
        var value = Param(parameters, name);
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : throw new FleetException($"{name} must be an integer", "invalid_params");
    }

    private static bool? ParamBool(JsonElement parameters, string name)
    {
        var value = Param(parameters, name);
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return value switch
        {
            "1" or "true" or "yes" => true,
            "0" or "false" or "no" => false,
            _ => throw new FleetException($"{name} must be a boolean", "invalid_params"),
        };
    }

    private static IReadOnlyList<string>? ParamStrings(JsonElement parameters, string name)
    {
        if (parameters.ValueKind != JsonValueKind.Object
            || !parameters.TryGetProperty(name, out var value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Array)
        {
            return value.EnumerateArray()
                .Where(static item => item.ValueKind == JsonValueKind.String)
                .Select(static item => item.GetString() ?? string.Empty)
                .Where(static item => item.Length > 0)
                .ToArray();
        }

        if (value.ValueKind == JsonValueKind.String)
        {
            return FleetValues.NormalizeTouches(value.GetString());
        }

        return null;
    }
}
