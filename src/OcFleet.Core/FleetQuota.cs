using System.Globalization;
using System.Text.Json;

namespace OcFleet.Core;

public static class FleetQuota
{
    private const string FallbackFamily = "fallback";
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

    public static QuotaPlan Probe(
        string root,
        IClock clock,
        IProcessRunner processes,
        bool refresh = false,
        int? maxAgeSeconds = null) =>
        Probe(root, clock, processes, new SystemFleetFileSystem(), refresh, maxAgeSeconds);

    public static QuotaPlan Probe(
        string root,
        IClock clock,
        IProcessRunner processes,
        IFleetFileSystem files,
        bool refresh = false,
        int? maxAgeSeconds = null)
    {
        var config = FleetConfig.Load(root, files);
        if (!config.ReviewModels.IsConfigured)
        {
            return UnconfiguredPlan(clock);
        }

        var cachePath = Path.Combine(root, FleetRoot.FleetDir, "cache", "quota.json");
        var maxAge = maxAgeSeconds ?? config.QuotaCacheSeconds;
        if (!refresh)
        {
            var cached = ReadCache(cachePath, files);
            if (cached is not null
                && FleetTime.Parse(cached.GeneratedAt) is { } cachedAt
                && (clock.UtcNow - cachedAt).TotalSeconds < maxAge)
            {
                return cached with { Cached = true };
            }
        }

        var command = config.QuotaProbe;
        JsonDocument? report = null;
        string? error = null;
        if (command.Count == 0)
        {
            error = "no quota probe configured";
        }
        else
        {
            try
            {
                var result = processes.Run(command[0], command.Skip(1), root, 45_000);
                if (result.ExitCode != 0)
                {
                    error = $"quota probe exited {result.ExitCode}";
                }

                report = ExtractJson(result.StdOut);
                if (report is null)
                {
                    error ??= "quota probe returned no JSON";
                }
            }
            catch (FleetException exception)
            {
                error = $"quota probe failed: {exception.Message}";
            }
        }

        var plan = BuildPlan(config, clock, report, error);
        plan = plan with
        {
            ProbeOk = report is not null && error is null,
            ProbeError = error,
            Cached = false,
        };
        if (report is not null)
        {
            report.Dispose();
        }

        WriteCache(cachePath, plan, files);
        return plan;
    }

    public static QuotaPlan Cached(string root, IClock clock) =>
        Cached(root, clock, new SystemFleetFileSystem());

    public static QuotaPlan Cached(string root, IClock clock, IFleetFileSystem files)
    {
        var config = FleetConfig.Load(root, files);
        if (!config.ReviewModels.IsConfigured)
        {
            return UnconfiguredPlan(clock);
        }

        var cachePath = Path.Combine(root, FleetRoot.FleetDir, "cache", "quota.json");
        var cached = ReadCache(cachePath, files);
        if (cached is not null)
        {
            return cached with { Cached = true };
        }

        return BuildPlan(config, clock, null, "quota has not been probed yet");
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

        if (chosen.Count < count && seen.Add(FallbackFamily) && plan.Fallback is not null)
        {
            chosen.Add(plan.Fallback with { Family = FallbackFamily });
        }

        return chosen;
    }

    private static QuotaPlan UnconfiguredPlan(IClock clock) => new()
    {
        GeneratedAt = FleetTime.Format(clock.UtcNow),
        Degraded = true,
        Reason = MissingModelsError,
        ProbeOk = false,
        ProbeError = MissingModelsError,
        Cached = false,
    };

    private static QuotaPlan BuildPlan(
        FleetConfig config,
        IClock clock,
        JsonDocument? report,
        string? error)
    {
        var smart = new List<ReviewerChoice>();
        if (report is not null)
        {
            foreach (var (family, selectModel, selectStatusKey) in SmartFamilies)
            {
                var model = selectModel(config.ReviewModels);
                if (string.IsNullOrWhiteSpace(model))
                {
                    continue;
                }

                var statusKey = selectStatusKey(config.QuotaStatusKeys);
                var status = ReadStatus(
                    report.RootElement,
                    string.IsNullOrWhiteSpace(statusKey) ? family : statusKey);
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
                });
            }
        }

        smart = smart.OrderBy(item => item.Rank).ToList();
        var healthy = smart.Where(static item => item.Rank == 0).ToArray();
        var degraded = healthy.Length == 0;
        var reason = error;
        if (string.IsNullOrWhiteSpace(reason))
        {
            if (smart.Count == 0)
            {
                reason = "no smart reviewer is usable";
            }
            else if (degraded)
            {
                reason = "smart reviewers are unknown or unavailable; fallback may be used";
            }
        }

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
                    Status = "fallback",
                },
            Degraded = degraded,
            Reason = reason,
            ProbeOk = false,
            ProbeError = error,
            Cached = false,
        };
    }

    private static string? ReadStatus(JsonElement report, string family)
    {
        if (!report.TryGetProperty("models", out var models)
            || !models.TryGetProperty(family, out var info)
            || !info.TryGetProperty("status", out var status))
        {
            return null;
        }

        return status.ValueKind == JsonValueKind.String ? status.GetString() : null;
    }

    private static int StatusRank(string? status) => status switch
    {
        "ok" or "low" => 0,
        "unknown" or "error" or "stale" or null => 1,
        "exhausted" => 2,
        _ => 1,
    };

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

    private static QuotaPlan? ReadCache(string path, IFleetFileSystem files)
    {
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

    private static void WriteCache(string path, QuotaPlan plan, IFleetFileSystem files)
    {
        files.CreateDirectory(Path.GetDirectoryName(path)!);
        files.WriteAllText(
            path,
            JsonSerializer.Serialize(plan with { Cached = false }, FleetJson.Options) + files.NewLine);
    }
}
