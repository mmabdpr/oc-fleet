namespace OcFleet.Core;

/// <summary>Reasons a configured reviewer model can be excluded from the smart list.</summary>
public static class ExclusionReasons
{
    public const string Unlisted = "unlisted";
    public const string Exhausted = "exhausted";
    public const string ProbeError = "probe_error";
    public const string StaleCache = "stale_cache";
    public const string Timeout = "timeout";

    /// <summary>
    /// Reasons that do not prove the model is unavailable: the probe failed or
    /// its answer is out of date, so the model stays preferred over fallback.
    /// </summary>
    internal static bool IsUnproven(string reason) =>
        reason is ProbeError or Timeout or StaleCache;
}

/// <summary>Helpers over <c>provider/model#variant</c> references.</summary>
public static class ModelReference
{
    /// <summary>
    /// Returns the <c>provider/model</c> part: the model listing never carries
    /// the variant, so listing checks compare on this part while launches keep
    /// the full value.
    /// </summary>
    public static string WithoutVariant(string model)
    {
        var hash = model.IndexOf('#', StringComparison.Ordinal);
        return hash < 0 ? model : model[..hash];
    }
}

/// <summary>
/// Pure, deterministic choice of the model to launch for architect, reviewer
/// and verifier. It reads a quota plan and never writes the cache or logs.
/// A usable smart model always outranks the fallback; the fallback is chosen
/// only when every smart model is proven unavailable.
/// </summary>
public static class ModelSelector
{
    public static readonly IReadOnlyList<string> Roles = ["architect", "reviewer", "verifier"];

    public static IReadOnlyList<RoleSelection> SelectAll(QuotaPlan plan, FleetConfig config, DateTimeOffset now)
    {
        var stale = IsStale(plan, config.QuotaCacheSeconds, now);
        var selections = new List<RoleSelection>();
        foreach (var role in Roles)
        {
            if (Select(role, plan, stale) is { } selection)
            {
                selections.Add(selection);
            }
        }

        return selections;
    }

    private static RoleSelection? Select(string role, QuotaPlan plan, bool stale)
    {
        if (plan.Smart.Count > 0)
        {
            ReviewerChoice smart = plan.Smart[0];
            var reason = smart.Rank == 0
                ? $"{smart.Family} model is usable (status {smart.Status})"
                : $"{smart.Family} model status {smart.Status} is unproven; preferred over fallback";
            return new RoleSelection(role, smart.Family, smart.Model, reason);
        }

        ExcludedModel? unproven = plan.ExcludedModels.FirstOrDefault(item =>
            ExclusionReasons.IsUnproven(item.Reason) || (stale && item.Reason == ExclusionReasons.Exhausted));
        if (unproven is not null)
        {
            var reason = stale && unproven.Reason == ExclusionReasons.Exhausted
                ? $"{unproven.Family} model was exhausted only in a stale cache; fallback is used only when unavailability is proven"
                : $"{unproven.Family} model {unproven.Reason} does not prove it unavailable; fallback is used only when unavailability is proven";
            return new RoleSelection(role, unproven.Family, unproven.Model, reason);
        }

        if (plan.Fallback is { } fallback)
        {
            var excluded = plan.ExcludedModels.Count == 0
                ? "no smart model is configured or reported"
                : string.Join(", ", plan.ExcludedModels.Select(static item => $"{item.Family} {item.Reason}"));
            return new RoleSelection(role, fallback.Family, fallback.Model, $"smart models are unavailable ({excluded})");
        }

        return null;
    }

    private static bool IsStale(QuotaPlan plan, int maxAgeSeconds, DateTimeOffset now) =>
        plan.Cached
        && !(FleetTime.Parse(plan.GeneratedAt) is { } generated && (now - generated).TotalSeconds < maxAgeSeconds);
}
