using System.Diagnostics;
using System.Text.Json;

namespace OcFleet.Core;

/// <summary>Per-model quota probe result parsed from the external JSON contract.</summary>
public sealed record QuotaProbeModelSnapshot(
    string? Status,
    string? Error,
    IReadOnlyList<string> Warnings);

/// <summary>Quota probe report snapshot with top-level errors for diagnostics and retry detection.</summary>
public sealed record QuotaProbeReport(
    IReadOnlyDictionary<string, QuotaProbeModelSnapshot> Models,
    IReadOnlyList<string> Errors);

/// <summary>Result of one quota probe attempt.</summary>
public sealed record QuotaProbeExecution(
    QuotaProbeReport? Report,
    string? Error,
    bool TransientFailure);

/// <summary>Bounded diagnostics emitted through the owned quota log port.</summary>
public sealed record QuotaProbeDiagnostics(QuotaPlan Plan, int Attempts);

/// <summary>Read port for fleet configuration.</summary>
public interface IQuotaConfigReader
{
    FleetConfig Load(string root);
}

/// <summary>Narrow boundary over the external quota probe process and JSON contract.</summary>
public interface IQuotaProbeSource
{
    QuotaProbeExecution Execute(string root, IReadOnlyList<string> command, int timeoutMilliseconds);
}

/// <summary>Read port for a previously cached quota plan.</summary>
public interface IQuotaPlanCacheReader
{
    QuotaPlan? Read(string root);
}

/// <summary>Write port for the cached quota plan; only the probe command takes this port.</summary>
public interface IQuotaPlanCacheWriter
{
    void Write(string root, QuotaPlan plan);
}

/// <summary>Owned structured diagnostics write port for quota probe commands.</summary>
public interface IQuotaDiagnosticsLog
{
    void Record(string root, QuotaProbeDiagnostics diagnostics);
}

/// <summary>Monotonic elapsed-time port used for shared probe deadlines.</summary>
public interface IMonotonicClock
{
    TimeSpan Elapsed { get; }
}

/// <summary>System monotonic clock adapter backed by <see cref="Stopwatch"/>.</summary>
public sealed class SystemMonotonicClock : IMonotonicClock
{
    private readonly long _origin = Stopwatch.GetTimestamp();

    public TimeSpan Elapsed => Stopwatch.GetElapsedTime(_origin);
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
}

/// <summary>File-backed quota plan cache behind the owned read/write ports.</summary>
public sealed class QuotaPlanFileCache(IFleetFileSystem files) : IQuotaPlanCacheReader, IQuotaPlanCacheWriter
{
    public QuotaPlan? Read(string root)
    {
        var path = CachePath(root);
        if (!files.FileExists(path))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<QuotaPlan>(files.ReadAllText(path), FleetJson.Options);
        }
        catch (Exception exception) when (exception is IOException or JsonException)
        {
            return null;
        }
    }

    public void Write(string root, QuotaPlan plan)
    {
        var path = CachePath(root);
        files.CreateDirectory(Path.GetDirectoryName(path)!);
        files.WriteAllText(
            path,
            JsonSerializer.Serialize(plan with { Cached = false }, FleetJson.Options) + files.NewLine);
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

    public QuotaProbeExecution Execute(string root, IReadOnlyList<string> command, int timeoutMilliseconds)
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

        var report = ParseReport(result.StdOut);
        var error = result.TimedOut
            ? "quota probe timed out"
            : result.OutputIncomplete
                ? "quota probe output was incomplete"
                : result.ExitCode != 0
                    ? $"quota probe exited {result.ExitCode}"
                    : report is null
                        ? "quota probe returned no JSON"
                        : report.Models.Count == 0
                            ? "quota probe output has no models"
                            : null;
        var transient = result.TimedOut
                        || result.OutputIncomplete
                        || (report is not null && HasTransientError(report));
        return new QuotaProbeExecution(report, error, transient);
    }

    private static QuotaProbeReport? ParseReport(string stdout)
    {
        using var document = ExtractJson(stdout);
        if (document is null)
        {
            return null;
        }

        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            return new QuotaProbeReport(
                new Dictionary<string, QuotaProbeModelSnapshot>(StringComparer.Ordinal),
                []);
        }

        var errors = new List<string>();
        if (root.TryGetProperty("errors", out var errorsElement)
            && errorsElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in errorsElement.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    errors.Add(item.GetString()!);
                }
            }
        }

        var models = new Dictionary<string, QuotaProbeModelSnapshot>(StringComparer.Ordinal);
        if (root.TryGetProperty("models", out var modelsElement)
            && modelsElement.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in modelsElement.EnumerateObject())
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
        if (element.TryGetProperty("warnings", out var warningsElement)
            && warningsElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var warning in warningsElement.EnumerateArray())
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
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool HasTransientError(QuotaProbeReport report)
    {
        foreach (var model in report.Models.Values)
        {
            if (IsTransientCode(model.Error))
            {
                return true;
            }
        }

        foreach (var entry in report.Errors)
        {
            if (IsTransientCode(ErrorCode(entry)))
            {
                return true;
            }
        }

        return false;
    }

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
/// bounded transient retry within the shared monotonic process budget, persists
/// the plan through the cache write port, and records diagnostics through the
/// log port.
/// </summary>
public sealed class FleetQuotaProbeCommand(
    IClock clock,
    IMonotonicClock monotonic,
    IQuotaConfigReader configs,
    IQuotaProbeSource probe,
    IQuotaPlanCacheReader cacheReader,
    IQuotaPlanCacheWriter cacheWriter,
    IQuotaDiagnosticsLog diagnostics)
{
    public const int TotalProbeBudgetMilliseconds = 45_000;
    public const int ReplyHeadroomMilliseconds = 2_000;
    public const int AttemptBudgetMilliseconds = TotalProbeBudgetMilliseconds - ReplyHeadroomMilliseconds;
    public const int FirstAttemptTimeoutMilliseconds = 30_000;

    public QuotaPlan Execute(string root, bool refresh = false, int? maxAgeSeconds = null)
    {
        var started = monotonic.Elapsed;
        var config = configs.Load(root);
        if (!config.ReviewModels.IsConfigured)
        {
            return QuotaPlanBuilder.UnconfiguredPlan(clock);
        }

        var maxAge = maxAgeSeconds ?? config.QuotaCacheSeconds;
        if (!refresh)
        {
            var cached = cacheReader.Read(root);
            if (cached is not null
                && FleetTime.Parse(cached.GeneratedAt) is { } cachedAt
                && (clock.UtcNow - cachedAt).TotalSeconds < maxAge)
            {
                return cached with { Cached = true };
            }
        }

        var command = config.QuotaProbe;
        var attempts = 0;
        QuotaProbeExecution final;
        if (command.Count == 0)
        {
            final = new QuotaProbeExecution(null, "no quota probe configured", false);
        }
        else
        {
            var elapsedBeforeProbe = (monotonic.Elapsed - started).TotalMilliseconds;
            if (elapsedBeforeProbe >= AttemptBudgetMilliseconds)
            {
                final = new QuotaProbeExecution(
                    null,
                    "quota probe budget exhausted before launch",
                    false);
            }
            else
            {
                attempts = 1;
                var firstTimeout = (int)Math.Max(
                    1,
                    Math.Min(
                        FirstAttemptTimeoutMilliseconds,
                        AttemptBudgetMilliseconds - elapsedBeforeProbe));
                var first = probe.Execute(root, command, firstTimeout);
                final = first;
                if (first.TransientFailure)
                {
                    var elapsedMilliseconds = (monotonic.Elapsed - started).TotalMilliseconds;
                    if (elapsedMilliseconds < AttemptBudgetMilliseconds)
                    {
                        var remaining = (int)Math.Max(1, AttemptBudgetMilliseconds - elapsedMilliseconds);
                        var retry = probe.Execute(root, command, remaining);
                        attempts = 2;
                        final = SelectFinalAttempt(first, retry);
                    }
                }
            }
        }

        var plan = QuotaPlanBuilder.BuildPlan(config, clock, final.Report, final.Error, attempts);
        cacheWriter.Write(root, plan);
        diagnostics.Record(root, new QuotaProbeDiagnostics(plan, attempts));
        return plan;
    }

    // A retry is authoritative for every model that resolves to a healthy or
    // exhausted status or supplies a replacement error. A status-only error or
    // empty retry entry is inconclusive and must not discard the first attempt's
    // exact timeout, warnings, or healthy status.
    private static QuotaProbeExecution SelectFinalAttempt(
        QuotaProbeExecution first,
        QuotaProbeExecution retry)
    {
        if (retry.Report is null || retry.Report.Models.Count == 0)
        {
            return first.Report is { Models.Count: > 0 } ? first : retry;
        }

        if (first.Report is null || first.Report.Models.Count == 0)
        {
            return retry;
        }

        var models = new Dictionary<string, QuotaProbeModelSnapshot>(
            retry.Report.Models,
            StringComparer.Ordinal);
        foreach (var (key, snapshot) in first.Report.Models)
        {
            if (!models.TryGetValue(key, out var retrySnapshot)
                || ShouldRetainFirstAttempt(snapshot, retrySnapshot))
            {
                models[key] = snapshot;
            }
        }

        return retry with
        {
            Report = new QuotaProbeReport(models, retry.Report.Errors),
        };
    }

    private static bool ShouldRetainFirstAttempt(
        QuotaProbeModelSnapshot first,
        QuotaProbeModelSnapshot retry) =>
        !HasResolvingModelEvidence(retry) && HasAnyModelEvidence(first);

    private static bool HasResolvingModelEvidence(QuotaProbeModelSnapshot snapshot) =>
        !string.IsNullOrWhiteSpace(snapshot.Error)
        || QuotaPlanBuilder.IsResolvingStatus(snapshot.Status);

    private static bool HasAnyModelEvidence(QuotaProbeModelSnapshot snapshot) =>
        !string.IsNullOrWhiteSpace(snapshot.Status)
        || !string.IsNullOrWhiteSpace(snapshot.Error)
        || snapshot.Warnings.Count > 0;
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
        var config = configs.Load(root);
        if (!config.ReviewModels.IsConfigured)
        {
            return QuotaPlanBuilder.UnconfiguredPlan(clock);
        }

        var cached = cacheReader.Read(root);
        if (cached is not null)
        {
            return cached with { Cached = true };
        }

        return QuotaPlanBuilder.BuildPlan(config, clock, null, "quota has not been probed yet", 0);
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
        if (report is not null)
        {
            var modelKeys = report.Models.Keys.OrderBy(static key => key, StringComparer.Ordinal).ToArray();
            var availableKeys = modelKeys.Length == 0 ? "none" : string.Join(", ", modelKeys);
            foreach (var (family, selectModel, selectStatusKey) in SmartFamilies)
            {
                var model = selectModel(config.ReviewModels);
                if (string.IsNullOrWhiteSpace(model))
                {
                    continue;
                }

                var configuredKey = selectStatusKey(config.QuotaStatusKeys);
                var statusKey = string.IsNullOrWhiteSpace(configuredKey) ? family : configuredKey;
                string? status;
                string? modelError = null;
                IReadOnlyList<string> warnings = [];
                if (report.Models.TryGetValue(statusKey, out var snapshot))
                {
                    status = snapshot.Status;
                    modelError = string.IsNullOrWhiteSpace(snapshot.Error) ? null : snapshot.Error;
                    warnings = snapshot.Warnings;
                }
                else
                {
                    configErrors.Add(
                        $"quota_status_keys.{family} '{statusKey}' is not emitted by the quota probe (emitted models: {availableKeys})");
                    status = null;
                }

                var rank = StatusRank(status);
                if (rank == 2)
                {
                    continue;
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
        }

        smart = smart.OrderBy(static item => item.Rank).ToList();
        var healthy = smart.Where(static item => item.Rank == 0).ToArray();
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
        };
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

    // Retry merging and plan ranking must interpret raw status values the same
    // way; only these exact statuses resolve a model to healthy or exhausted.
    internal static bool IsResolvingStatus(string? status) =>
        status is "ok" or "low" or "exhausted";

    private static int StatusRank(string? status) => status switch
    {
        "exhausted" => 2,
        _ when IsResolvingStatus(status) => 0,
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
            new SystemMonotonicClock(),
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
        foreach (var item in plan.Healthy)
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

        foreach (var item in plan.Smart)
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
}
