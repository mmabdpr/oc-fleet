using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OcFleet.Core;

/// <summary>Per-model quota probe result parsed from the external JSON contract.</summary>
public sealed record QuotaProbeModelSnapshot(
    string? Status,
    string? Error,
    IReadOnlyList<string> Warnings);

/// <summary>Quota probe report snapshot with top-level errors for diagnostics and retry detection.</summary>
public sealed record QuotaProbeReport(
    IReadOnlyDictionary<string, QuotaProbeModelSnapshot> Models,
    IReadOnlyList<string> Errors,
    bool KeyedByModelId = false);

/// <summary>
/// Settings for one probe attempt: the configured argv for a custom probe, or
/// the built-in selector together with the OpenCode executable and the
/// reviewer model IDs whose listing is verified.
/// </summary>
public sealed record QuotaProbeRequest(
    IReadOnlyList<string> Command,
    string Executable,
    IReadOnlyList<string> ModelIds)
{
    public bool IsBuiltIn =>
        Command.Count == 1 && string.Equals(Command[0], FleetConfig.BuiltInQuotaProbe, StringComparison.Ordinal);

    public static QuotaProbeRequest Custom(IReadOnlyList<string> command) => new(command, string.Empty, []);
}

/// <summary>Result of one quota probe attempt.</summary>
public sealed record QuotaProbeExecution(
    QuotaProbeReport? Report,
    string? Error,
    bool TransientFailure);

/// <summary>Bounded diagnostics emitted through the owned quota log port.</summary>
public sealed record QuotaProbeDiagnostics(QuotaPlan Plan, int Attempts);

/// <summary>Bounded diagnostics for one model selection: the plan and the per-role choices made from it.</summary>
public sealed record QuotaSelectionDiagnostics(QuotaPlan Plan, IReadOnlyList<RoleSelection> Selections);

/// <summary>Read port for fleet configuration.</summary>
public interface IQuotaConfigReader
{
    FleetConfig Load(string root);
}

/// <summary>Narrow boundary over the external quota probe process and JSON contract.</summary>
public interface IQuotaProbeSource
{
    QuotaProbeExecution Execute(string root, QuotaProbeRequest request, int timeoutMilliseconds);
}

/// <summary>Read port for a previously cached quota plan.</summary>
public interface IQuotaPlanCacheReader
{
    /// <summary>Returns the cached plan only when it was built under the same quota settings identity.</summary>
    QuotaPlan? Read(string root, string settingsKey);
}

/// <summary>Write port for the cached quota plan; only the probe command takes this port.</summary>
public interface IQuotaPlanCacheWriter
{
    void Write(string root, QuotaPlan plan, string settingsKey);
}

/// <summary>Owned structured diagnostics write port for quota probe commands.</summary>
public interface IQuotaDiagnosticsLog
{
    void Record(string root, QuotaProbeDiagnostics diagnostics);

    /// <summary>Records one line per role selection with its reason; never touches the plan cache.</summary>
    void RecordSelections(string root, QuotaSelectionDiagnostics diagnostics);
}

/// <summary>Configuration adapter over the owned filesystem port.</summary>
public sealed class FleetQuotaConfigReader(IFleetFileSystem files) : IQuotaConfigReader
{
    public FleetConfig Load(string root) => FleetConfig.Load(root, files);
}

/// <summary>No-op diagnostics sink used by compatibility entry points and tests.</summary>
public sealed class NullQuotaDiagnosticsLog : IQuotaDiagnosticsLog
{
    public void Record(string root, QuotaProbeDiagnostics diagnostics)
    {
    }

    public void RecordSelections(string root, QuotaSelectionDiagnostics diagnostics)
    {
    }
}

/// <summary>File-backed quota plan cache behind the owned read/write ports.</summary>
public sealed class QuotaPlanFileCache(IFleetFileSystem files) : IQuotaPlanCacheReader, IQuotaPlanCacheWriter
{
    private const string SettingsKeyProperty = "settings_key";

    public QuotaPlan? Read(string root, string settingsKey)
    {
        var path = CachePath(root);
        string text;
        try
        {
            text = files.ReadAllText(path);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            // Only a genuinely absent cache is a miss; access and other I/O
            // failures surface to the caller instead of hiding as a miss.
            return null;
        }

        try
        {
            return JsonNode.Parse(text) is JsonObject entry
                   && entry[SettingsKeyProperty]?.GetValue<string>() == settingsKey
                ? entry.Deserialize<QuotaPlan>(FleetJson.Options)
                : null;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    public void Write(string root, QuotaPlan plan, string settingsKey)
    {
        var path = CachePath(root);
        files.CreateDirectory(Path.GetDirectoryName(path)!);
        var entry = (JsonObject)JsonSerializer.SerializeToNode(plan with { Cached = false }, FleetJson.Options)!;
        entry[SettingsKeyProperty] = settingsKey;
        files.WriteAllText(path, entry.ToJsonString(FleetJson.Options) + files.NewLine);
    }

    private static string CachePath(string root) =>
        Path.Combine(root, FleetRoot.FleetDir, "cache", "quota.json");
}

/// <summary>
/// Owns the external quota probe process invocation and its JSON contract. The
/// adapter preserves per-model status, error code, and warnings, translates a
/// missing/timed-out process into explicit errors, and identifies transient
/// timeout codes that are safe to retry within the shared deadline budget.
/// </summary>
public sealed class QuotaProbeProcessSource(IProcessRunner processes) : IQuotaProbeSource
{
    private static readonly string[] TransientErrorCodes =
    [
        "claude_timeout",
        "ocx_timeout",
        "checker_deadline_exceeded",
    ];

    public QuotaProbeExecution Execute(string root, QuotaProbeRequest request, int timeoutMilliseconds) =>
        request.IsBuiltIn
            ? ExecuteBuiltIn(root, request, timeoutMilliseconds)
            : ExecuteCustom(root, request.Command, timeoutMilliseconds);

    private QuotaProbeExecution ExecuteBuiltIn(string root, QuotaProbeRequest request, int timeoutMilliseconds)
    {
        ProcessResult result;
        try
        {
            result = processes.Run(request.Executable, ["models"], root, timeoutMilliseconds);
        }
        catch (FleetException exception)
        {
            return new QuotaProbeExecution(null, $"quota probe failed: {exception.Message}", false);
        }

        if (result.TimedOut)
        {
            return new QuotaProbeExecution(null, "quota probe timed out", true);
        }

        if (result.ExitCode != 0)
        {
            return new QuotaProbeExecution(null, $"quota probe exited {result.ExitCode}", false);
        }

        var listed = result.StdOut
            .Split('\n')
            .Select(static line => line.Trim())
            .Where(static line => line.Length > 0)
            .ToHashSet(StringComparer.Ordinal);
        var models = new Dictionary<string, QuotaProbeModelSnapshot>(StringComparer.Ordinal);
        foreach (var id in request.ModelIds)
        {
            models[id] = listed.Contains(ModelReference.WithoutVariant(id))
                ? new QuotaProbeModelSnapshot("ok", null, [])
                : new QuotaProbeModelSnapshot("unlisted", null, []);
        }

        var report = new QuotaProbeReport(models, [], KeyedByModelId: true);
        return new QuotaProbeExecution(
            report,
            listed.Count == 0 ? "quota probe output has no models" : null,
            false);
    }

    private QuotaProbeExecution ExecuteCustom(string root, IReadOnlyList<string> command, int timeoutMilliseconds)
    {
        ProcessResult result;
        try
        {
            result = processes.Run(command[0], command.Skip(1), root, timeoutMilliseconds);
        }
        catch (FleetException exception)
        {
            return new QuotaProbeExecution(null, $"quota probe failed: {exception.Message}", false);
        }

        QuotaProbeReport? report = ParseReport(result.StdOut);
        string? error = null;
        if (result.TimedOut)
        {
            error = "quota probe timed out";
        }
        else if (result.ExitCode != 0)
        {
            error = $"quota probe exited {result.ExitCode}";
        }
        else if (report is null)
        {
            error = "quota probe returned no JSON";
        }
        else if (report.Models.Count == 0)
        {
            error = "quota probe output has no models";
        }

        var transient = result.TimedOut || (report is not null && HasTransientError(report));
        return new QuotaProbeExecution(report, error, transient);
    }

    private static QuotaProbeReport? ParseReport(string stdout)
    {
        using JsonDocument? document = ExtractJson(stdout);
        if (document is null)
        {
            return null;
        }

        JsonElement root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            return new QuotaProbeReport(
                new Dictionary<string, QuotaProbeModelSnapshot>(StringComparer.Ordinal),
                []);
        }

        var errors = new List<string>();
        if (root.TryGetProperty("errors", out JsonElement errorsElement)
            && errorsElement.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in errorsElement.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    errors.Add(item.GetString()!);
                }
            }
        }

        var models = new Dictionary<string, QuotaProbeModelSnapshot>(StringComparer.Ordinal);
        if (root.TryGetProperty("models", out JsonElement modelsElement)
            && modelsElement.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty property in modelsElement.EnumerateObject())
            {
                models[property.Name] = ParseModel(property.Value);
            }
        }

        return new QuotaProbeReport(models, errors);
    }

    private static QuotaProbeModelSnapshot ParseModel(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return new QuotaProbeModelSnapshot(null, null, []);
        }

        var warnings = new List<string>();
        if (element.TryGetProperty("warnings", out JsonElement warningsElement)
            && warningsElement.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement warning in warningsElement.EnumerateArray())
            {
                if (warning.ValueKind == JsonValueKind.String)
                {
                    warnings.Add(warning.GetString()!);
                }
            }
        }

        return new QuotaProbeModelSnapshot(
            ReadString(element, "status"),
            ReadString(element, "error"),
            warnings);
    }

    private static string? ReadString(JsonElement element, string name) =>
        element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool HasTransientError(QuotaProbeReport report) =>
        report.Models.Values.Any(model => IsTransientCode(model.Error))
        || report.Errors.Any(entry => IsTransientCode(ErrorCode(entry)));

    private static string ErrorCode(string entry)
    {
        var trimmed = entry.Trim();
        var colon = trimmed.LastIndexOf(':', StringComparison.Ordinal);
        return colon < 0 ? trimmed : trimmed[(colon + 1)..].Trim();
    }

    private static bool IsTransientCode(string? error) =>
        !string.IsNullOrWhiteSpace(error)
        && TransientErrorCodes.Contains(error.Trim(), StringComparer.Ordinal);

    private static JsonDocument? ExtractJson(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.Length == 0)
        {
            return null;
        }

        try
        {
            return JsonDocument.Parse(trimmed);
        }
        catch (JsonException)
        {
            var start = trimmed.IndexOf('{', StringComparison.Ordinal);
            var end = trimmed.LastIndexOf('}', StringComparison.Ordinal);
            if (start < 0 || end <= start)
            {
                return null;
            }

            try
            {
                return JsonDocument.Parse(trimmed[start..(end + 1)]);
            }
            catch (JsonException)
            {
                return null;
            }
        }
    }
}

/// <summary>
/// Quota probe command: refreshes or reads a fresh cache, performs at most one
/// bounded transient retry within the shared process budget, persists the plan
/// through the cache write port, and records diagnostics through the log port.
/// </summary>
public sealed class FleetQuotaProbeCommand(
    IClock clock,
    IQuotaConfigReader configs,
    IQuotaProbeSource probe,
    IQuotaPlanCacheReader cacheReader,
    IQuotaPlanCacheWriter cacheWriter,
    IQuotaDiagnosticsLog diagnostics)
{
    public const int TotalProbeBudgetMilliseconds = 45_000;

    public QuotaPlan Execute(string root, bool refresh = false, int? maxAgeSeconds = null)
    {
        FleetConfig config = configs.Load(root);
        if (!config.ReviewModels.IsConfigured)
        {
            return QuotaPlanBuilder.UnconfiguredPlan(clock);
        }

        var maxAge = maxAgeSeconds ?? config.QuotaCacheSeconds;
        if (!refresh)
        {
            QuotaPlan? cached = cacheReader.Read(root, QuotaSettings.KeyOf(config));
            if (cached is not null
                && FleetTime.Parse(cached.GeneratedAt) is { } cachedAt
                && (clock.UtcNow - cachedAt).TotalSeconds < maxAge)
            {
                return cached with { Cached = true };
            }
        }

        List<string> command = config.QuotaProbe;
        var request = new QuotaProbeRequest(command, config.OpencodeBin, ReviewerModelIds(config.ReviewModels));
        var attempts = 0;
        QuotaProbeExecution final;
        if (command.Count == 0)
        {
            final = new QuotaProbeExecution(null, "no quota probe configured", false);
        }
        else
        {
            attempts = 1;
            DateTimeOffset started = clock.UtcNow;
            QuotaProbeExecution first = probe.Execute(root, request, TotalProbeBudgetMilliseconds);
            final = first;
            if (first.TransientFailure)
            {
                var elapsedMilliseconds = (clock.UtcNow - started).TotalMilliseconds;
                if (elapsedMilliseconds < TotalProbeBudgetMilliseconds)
                {
                    var remaining = (int)Math.Max(1, TotalProbeBudgetMilliseconds - elapsedMilliseconds);
                    QuotaProbeExecution retry = probe.Execute(root, request, remaining);
                    attempts = 2;
                    final = SelectFinalAttempt(first, retry);
                }
            }
        }

        QuotaPlan plan = QuotaPlanBuilder.BuildPlan(config, clock, final.Report, final.Error, attempts);
        cacheWriter.Write(root, plan, QuotaSettings.KeyOf(config));
        diagnostics.Record(root, new QuotaProbeDiagnostics(plan, attempts));
        return plan;
    }

    private static string[] ReviewerModelIds(ReviewModels models) =>
        new[] { models.Primary, models.Secondary }
            .Where(static id => !string.IsNullOrWhiteSpace(id))
            .Select(static id => id!)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

    private static QuotaProbeExecution SelectFinalAttempt(
        QuotaProbeExecution first,
        QuotaProbeExecution retry) =>
        first.Report is { Models.Count: > 0 }
        && (retry.Report is null || retry.Report.Models.Count == 0)
            ? first
            : retry;
}

/// <summary>
/// Quota cache query: depends only on read ports and never writes cache or
/// structured logs.
/// </summary>
public sealed class FleetQuotaQuery(
    IClock clock,
    IQuotaConfigReader configs,
    IQuotaPlanCacheReader cacheReader)
{
    public QuotaPlan Execute(string root)
    {
        FleetConfig config = configs.Load(root);
        if (!config.ReviewModels.IsConfigured)
        {
            return QuotaPlanBuilder.UnconfiguredPlan(clock);
        }

        QuotaPlan? cached = cacheReader.Read(root, QuotaSettings.KeyOf(config));
        if (cached is not null)
        {
            QuotaPlan plan = cached with { Cached = true };
            var fresh = FleetTime.Parse(plan.GeneratedAt) is { } generated
                && (clock.UtcNow - generated).TotalSeconds < config.QuotaCacheSeconds;
            return fresh ? plan : MarkSmartStale(plan);
        }

        return QuotaPlanBuilder.BuildPlan(config, clock, null, "quota has not been probed yet", 0);
    }

    /// <summary>
    /// A stale cache no longer proves any smart model usable: move each smart
    /// entry (primary first) into the visible exclusions as unproven, so a
    /// stale primary still outranks the fallback.
    /// </summary>
    private static QuotaPlan MarkSmartStale(QuotaPlan plan)
    {
        IEnumerable<ExcludedModel> stale = plan.Smart
            .Select(static item => new ExcludedModel(
                item.Family,
                item.Model,
                ExclusionReasons.StaleCache,
                "cached quota plan is older than the cache window"));
        return plan with
        {
            Smart = [],
            Healthy = [],
            Degraded = true,
            ExcludedModels = plan.ExcludedModels
                .Concat(stale)
                .OrderBy(static item => item.Family == "primary" ? 0 : 1)
                .ToArray(),
        };
    }
}

internal static class QuotaPlanBuilder
{
    internal const string FallbackFamily = "fallback";
    private const string MissingModelsError =
        "no review models are configured; copy config/fleet.example.json to .fleet/config.json and set review_models";

    private static readonly (
        string Family,
        Func<ReviewModels, string?> Model,
        Func<QuotaStatusKeys, string?> StatusKey)[] SmartFamilies =
    [
        ("primary", static models => models.Primary, static keys => keys.Primary),
        ("secondary", static models => models.Secondary, static keys => keys.Secondary),
    ];

    internal static QuotaPlan UnconfiguredPlan(IClock clock) => new()
    {
        GeneratedAt = FleetTime.Format(clock.UtcNow),
        Degraded = true,
        Reason = MissingModelsError,
        ProbeOk = false,
        ProbeError = MissingModelsError,
        Cached = false,
    };

    internal static QuotaPlan BuildPlan(
        FleetConfig config,
        IClock clock,
        QuotaProbeReport? report,
        string? error,
        int attempts)
    {
        var smart = new List<ReviewerChoice>();
        var configErrors = new List<string>();
        var excluded = new List<ExcludedModel>();
        if (report is null)
        {
            AddProbeFailureExclusions(config, error, excluded);
        }
        else
        {
            AddReportedChoices(config, report, smart, configErrors, excluded);
        }

        smart = smart.OrderBy(static item => item.Rank).ToList();
        ReviewerChoice[] healthy = smart.Where(static item => item.Rank == 0).ToArray();
        var degraded = healthy.Length == 0;
        var reason = BuildReason(error, configErrors, smart, degraded);

        var fallbackModel = config.ReviewModels.Fallback;
        return new QuotaPlan
        {
            GeneratedAt = FleetTime.Format(clock.UtcNow),
            Smart = smart,
            Healthy = healthy,
            Fallback = string.IsNullOrWhiteSpace(fallbackModel)
                ? null
                : new ReviewerChoice
                {
                    Family = FallbackFamily,
                    Model = fallbackModel,
                    Status = FallbackFamily,
                },
            Degraded = degraded,
            Reason = reason,
            ProbeOk = report is not null && error is null,
            ProbeError = error,
            Cached = false,
            ConfigErrors = configErrors,
            ProbeAttempts = attempts,
            ExcludedModels = excluded,
        };
    }

    private static void AddProbeFailureExclusions(
        FleetConfig config,
        string? error,
        List<ExcludedModel> excluded)
    {
        var probeReason = error?.Contains("timed out", StringComparison.Ordinal) == true
            ? ExclusionReasons.Timeout
            : ExclusionReasons.ProbeError;
        foreach ((var family, Func<ReviewModels, string?> selectModel, Func<QuotaStatusKeys, string?> _) in SmartFamilies)
        {
            if (selectModel(config.ReviewModels) is { } model && !string.IsNullOrWhiteSpace(model))
            {
                excluded.Add(new ExcludedModel(family, model, probeReason, error));
            }
        }
    }

    private static void AddReportedChoices(
        FleetConfig config,
        QuotaProbeReport report,
        List<ReviewerChoice> smart,
        List<string> configErrors,
        List<ExcludedModel> excluded)
    {
        var modelKeys = report.Models.Keys.OrderBy(static key => key, StringComparer.Ordinal).ToArray();
        var availableKeys = modelKeys.Length == 0 ? "none" : string.Join(", ", modelKeys);
        foreach ((var family, Func<ReviewModels, string?> selectModel, Func<QuotaStatusKeys, string?> selectStatusKey) in SmartFamilies)
        {
            AddReportedChoice(
                config,
                report,
                family,
                selectModel,
                selectStatusKey,
                smart,
                configErrors,
                excluded,
                availableKeys);
        }
    }

    private static void AddReportedChoice(
        FleetConfig config,
        QuotaProbeReport report,
        string family,
        Func<ReviewModels, string?> selectModel,
        Func<QuotaStatusKeys, string?> selectStatusKey,
        List<ReviewerChoice> smart,
        List<string> configErrors,
        List<ExcludedModel> excluded,
        string availableKeys)
    {
        var model = selectModel(config.ReviewModels);
        if (string.IsNullOrWhiteSpace(model))
        {
            return;
        }

        var configuredKey = selectStatusKey(config.QuotaStatusKeys);
        string statusKey;
        if (report.KeyedByModelId)
        {
            statusKey = model;
        }
        else
        {
            statusKey = string.IsNullOrWhiteSpace(configuredKey) ? family : configuredKey;
        }

        string? status;
        string? modelError = null;
        IReadOnlyList<string> warnings = [];
        if (report.Models.TryGetValue(statusKey, out QuotaProbeModelSnapshot? snapshot))
        {
            status = snapshot.Status;
            modelError = string.IsNullOrWhiteSpace(snapshot.Error) ? null : snapshot.Error;
            warnings = snapshot.Warnings;
        }
        else
        {
            configErrors.Add(
                report.KeyedByModelId
                    ? $"{family} reviewer model is not reported by the quota probe"
                    : $"quota_status_keys.{family} '{statusKey}' is not emitted by the quota probe (emitted models: {availableKeys})");
            status = null;
        }

        var rank = StatusRank(status, report.KeyedByModelId);
        if (rank == 2)
        {
            excluded.Add(new ExcludedModel(
                family,
                model,
                status == "unlisted" ? ExclusionReasons.Unlisted : ExclusionReasons.Exhausted,
                modelError));
            return;
        }

        smart.Add(new ReviewerChoice
        {
            Family = family,
            Model = model,
            Status = status ?? "unknown",
            Rank = rank,
            Error = modelError,
            Warnings = warnings,
        });
    }

    private static string? BuildReason(
        string? error,
        List<string> configErrors,
        List<ReviewerChoice> smart,
        bool degraded)
    {
        if (!string.IsNullOrWhiteSpace(error))
        {
            return error;
        }

        if (configErrors.Count > 0)
        {
            return string.Join("; ", configErrors);
        }

        var modelErrors = smart
            .Where(static item => item.Error is not null)
            .Select(static item => $"{item.Family}: {item.Error}")
            .ToArray();
        if (modelErrors.Length > 0)
        {
            return string.Join("; ", modelErrors);
        }

        if (smart.Count == 0)
        {
            return "no smart reviewer is usable";
        }

        return degraded ? "smart reviewers are unknown or unavailable; fallback may be used" : null;
    }

    private static int StatusRank(string? status, bool builtIn) => status switch
    {
        "ok" or "low" => 0,
        "unknown" or "error" or "stale" or null => 1,
        "exhausted" => 2,
        "unlisted" when builtIn => 2,
        _ => 1,
    };
}

public static class FleetQuota
{
    public static QuotaPlan Probe(
        string root,
        IClock clock,
        IProcessRunner processes,
        IFleetFileSystem files,
        bool refresh = false,
        int? maxAgeSeconds = null) =>
        Probe(root, clock, processes, files, new NullQuotaDiagnosticsLog(), refresh, maxAgeSeconds);

    public static QuotaPlan Probe(
        string root,
        IClock clock,
        IProcessRunner processes,
        IFleetFileSystem files,
        IQuotaDiagnosticsLog diagnostics,
        bool refresh = false,
        int? maxAgeSeconds = null)
    {
        var cache = new QuotaPlanFileCache(files);
        var configs = new FleetQuotaConfigReader(files);
        var command = new FleetQuotaProbeCommand(
            clock,
            configs,
            new QuotaProbeProcessSource(processes),
            cache,
            cache,
            diagnostics);
        return command.Execute(root, refresh, maxAgeSeconds);
    }

    public static QuotaPlan Cached(string root, IClock clock, IFleetFileSystem files)
    {
        var cache = new QuotaPlanFileCache(files);
        var configs = new FleetQuotaConfigReader(files);
        return new FleetQuotaQuery(clock, configs, cache).Execute(root);
    }

    public static IReadOnlyList<ReviewerChoice> PickReviewers(QuotaPlan plan, int count)
    {
        count = Math.Max(0, count);
        var chosen = new List<ReviewerChoice>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        AddHealthy(plan.Healthy, count, chosen, seen);

        foreach (ReviewerChoice item in plan.Smart)
        {
            if (chosen.Count >= count)
            {
                break;
            }

            if (item.Rank == 0 || !seen.Add(item.Family))
            {
                continue;
            }

            chosen.Add(item);
        }

        if (chosen.Count < count && seen.Add(QuotaPlanBuilder.FallbackFamily) && plan.Fallback is not null)
        {
            chosen.Add(plan.Fallback with { Family = QuotaPlanBuilder.FallbackFamily });
        }

        return chosen;
    }

    private static void AddHealthy(
        IReadOnlyList<ReviewerChoice> healthy,
        int count,
        List<ReviewerChoice> chosen,
        HashSet<string> seen)
    {
        foreach (ReviewerChoice item in healthy)
        {
            if (chosen.Count >= count)
            {
                break;
            }

            if (seen.Add(item.Family))
            {
                chosen.Add(item);
            }
        }
    }
}

/// <summary>
/// Stable identity of the quota-relevant settings (review models, status keys,
/// probe command). A cached plan is reusable only when built under the same
/// identity; legacy cache files without one are misses.
/// </summary>
internal static class QuotaSettings
{
    internal static string KeyOf(FleetConfig config)
    {
        var canonical = JsonSerializer.Serialize(
            new { review = config.ReviewModels, keys = config.QuotaStatusKeys, probe = config.QuotaProbe },
            FleetJson.Options);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }
}
