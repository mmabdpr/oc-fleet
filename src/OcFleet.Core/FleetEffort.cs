using System.Text.Json.Serialization;

namespace OcFleet.Core;

/// <summary>Roles whose model effort can be selected or pinned.</summary>
public static class EffortRoles
{
    public const string ReviewPrimary = "review_primary";
    public const string ReviewSecondary = "review_secondary";
    public const string ReviewFallback = "review_fallback";
    public const string Architect = "architect";

    public static string ForReviewFamily(string family) => family switch
    {
        "primary" => ReviewPrimary,
        "secondary" => ReviewSecondary,
        _ => ReviewFallback,
    };
}

/// <summary>
/// Objective task signals that drive effort selection. <see cref="DiffLines"/>
/// is only meaningful at review time and is ignored for architect design.
/// </summary>
public sealed record EffortSignals
{
    public required TaskSize Size { get; init; }
    public required TaskRisk Risk { get; init; }
    public int TouchCount { get; init; }
    public bool HasDeclaration { get; init; }
    public int DiffLines { get; init; }
    public int Reworks { get; init; }

    /// <summary>
    /// Builds signals from a task. A CQRS or Boundary declaration anywhere in
    /// the task body counts as a declaration; reworks are the BLOCK count.
    /// </summary>
    public static EffortSignals FromTask(FleetTask task, int diffLines = 0) => new()
    {
        Size = task.Size,
        Risk = task.Risk,
        TouchCount = task.Touches.Count,
        HasDeclaration = HasDeclarationMarker(task.Body),
        DiffLines = diffLines,
        Reworks = task.BlockCount,
    };

    private static bool HasDeclarationMarker(string body) =>
        body.Contains("CQRS:", StringComparison.Ordinal)
        || body.Contains("Boundary:", StringComparison.Ordinal);
}

/// <summary>A chosen effort level with a stable, redaction-safe reason code.</summary>
public sealed record EffortDecision
{
    public required string Role { get; init; }
    public required string Level { get; init; }
    public required string Reason { get; init; }
}

/// <summary>Configured effort range and per-role pins exposed in status.</summary>
public sealed record EffortSettings
{
    public required IReadOnlyList<string> Levels { get; init; }
    public required IReadOnlyDictionary<string, string> Pins { get; init; }
}

/// <summary>Owned port: whether a model accepts an effort variant.</summary>
public interface IEffortVariantSupport
{
    bool Supports(string model, string level);
}

/// <summary>Default support port that accepts every level.</summary>
public sealed class AnyEffortVariantSupport : IEffortVariantSupport
{
    public bool Supports(string model, string level) => true;
}

/// <summary>Write port recording one effort decision as a structured log event.</summary>
public interface IEffortDecisionLog
{
    void Record(string root, string? taskId, EffortDecision decision);
}

/// <summary>Optional per-role effort pins from the local configuration.</summary>
public sealed class EffortPins
{
    [JsonPropertyName("review_primary")]
    public string? ReviewPrimary { get; set; }

    [JsonPropertyName("review_secondary")]
    public string? ReviewSecondary { get; set; }

    [JsonPropertyName("review_fallback")]
    public string? ReviewFallback { get; set; }

    [JsonPropertyName("architect")]
    public string? Architect { get; set; }

    public string? For(string role) => role switch
    {
        EffortRoles.ReviewPrimary => ReviewPrimary,
        EffortRoles.ReviewSecondary => ReviewSecondary,
        EffortRoles.ReviewFallback => ReviewFallback,
        _ => Architect,
    };

    public IReadOnlyDictionary<string, string> ToDictionary()
    {
        var pins = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var role in EffortPolicy.Roles)
        {
            if (For(role) is { } level)
            {
                pins[role] = level;
            }
        }

        return pins;
    }
}

/// <summary>
/// Pure effort selection. Score = size (XS/S 0, M 1, L 2) + risk (trivial 0,
/// standard 1, risky 2) + 1 for five or more touches + 1 for a CQRS or
/// Boundary declaration + 1 for a diff over 400 lines (review only). Score 0-1
/// picks the lowest configured level, 2-3 the middle, 4 or more the highest;
/// each rework escalates one level, capped at the highest. A configured pin
/// overrides the score and escalation.
/// </summary>
public static class EffortPolicy
{
    public const int LargeTouchCount = 5;
    public const int LargeDiffLines = 400;

    internal static readonly string[] Roles =
    [
        EffortRoles.ReviewPrimary,
        EffortRoles.ReviewSecondary,
        EffortRoles.ReviewFallback,
        EffortRoles.Architect,
    ];

    private static readonly string[] KnownOrder = ["minimal", "low", "medium", "high", "xhigh", "max"];

    public static IReadOnlyList<string> DefaultLevels { get; } = ["low", "medium", "high"];

    /// <summary>Fail-closed validation of the configured range and pins.</summary>
    public static void Validate(IReadOnlyList<string> levels, EffortPins pins, string path)
    {
        var field = $"fleet config {path} effort_levels";
        if (levels.Count == 0)
        {
            throw new FleetException($"{field} must not be empty", "invalid_config");
        }

        HashSet<string> seen = ValidateLevels(levels, field);
        foreach (var role in Roles)
        {
            if (pins.For(role) is { } pin && !seen.Contains(pin))
            {
                throw new FleetException(
                    $"fleet config {path} effort_pins.{role} '{pin}' is not in effort_levels",
                    "invalid_config");
            }
        }
    }

    private static HashSet<string> ValidateLevels(IReadOnlyList<string> levels, string field)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var lastKnown = -1;
        foreach (var level in levels)
        {
            if (string.IsNullOrWhiteSpace(level) || level.Any(char.IsWhiteSpace) || level.Contains('#', StringComparison.Ordinal))
            {
                throw new FleetException(
                    $"{field} entries must be non-empty tokens without whitespace or '#'",
                    "invalid_config");
            }

            if (!seen.Add(level))
            {
                throw new FleetException($"{field} must not repeat '{level}'", "invalid_config");
            }

            var known = Array.IndexOf(KnownOrder, level);
            if (known >= 0)
            {
                if (known < lastKnown)
                {
                    throw new FleetException($"{field} must be ordered low to high", "invalid_config");
                }

                lastKnown = known;
            }
        }

        return seen;
    }

    public static int Score(EffortSignals signals, bool includeDiff)
    {
        var size = signals.Size switch
        {
            TaskSize.M => 1,
            TaskSize.L => 2,
            _ => 0,
        };
        var risk = signals.Risk switch
        {
            TaskRisk.Standard => 1,
            TaskRisk.Risky => 2,
            _ => 0,
        };
        return size
               + risk
               + (signals.TouchCount >= LargeTouchCount ? 1 : 0)
               + (signals.HasDeclaration ? 1 : 0)
               + (includeDiff && signals.DiffLines > LargeDiffLines ? 1 : 0);
    }

    public static EffortDecision Decide(
        string role,
        EffortSignals signals,
        IReadOnlyList<string> levels,
        EffortPins pins)
    {
        if (pins.For(role) is { } pin)
        {
            return new EffortDecision { Role = role, Level = pin, Reason = "pinned" };
        }

        var score = Score(signals, role != EffortRoles.Architect);
        var top = levels.Count - 1;
        var band = 0;
        if (score >= 4)
        {
            band = top;
        }
        else if (score >= 2)
        {
            band = top / 2;
        }

        var index = Math.Min(top, band + Math.Max(0, signals.Reworks));
        return new EffortDecision
        {
            Role = role,
            Level = levels[index],
            Reason = $"score={score};rework={Math.Max(0, signals.Reworks)}",
        };
    }

    /// <summary>
    /// Returns the nearest supported level for a model: the requested level if
    /// supported, otherwise the closest configured level, preferring the lower
    /// one on a tie. Null when the model supports none of the levels.
    /// </summary>
    public static string? NearestSupported(
        string model,
        string level,
        IReadOnlyList<string> levels,
        IEffortVariantSupport support)
    {
        var wanted = levels.ToList().IndexOf(level);
        string? best = null;
        var bestDistance = int.MaxValue;
        for (var index = 0; index < levels.Count; index++)
        {
            if (!support.Supports(model, levels[index]))
            {
                continue;
            }

            var distance = Math.Abs(index - wanted);
            if (distance < bestDistance)
            {
                best = levels[index];
                bestDistance = distance;
            }
        }

        return best;
    }

    /// <summary>
    /// Replaces only the <c>#variant</c> suffix of a model reference; the model
    /// family is never changed. A model supporting no level is returned as is.
    /// </summary>
    public static (string Model, EffortDecision Decision) ApplyVariant(
        string model,
        EffortDecision decision,
        IReadOnlyList<string> levels,
        IEffortVariantSupport support)
    {
        var supported = NearestSupported(model, decision.Level, levels, support);
        if (supported is null)
        {
            return (model, decision with { Level = "none", Reason = decision.Reason + ";unsupported" });
        }

        var hash = model.IndexOf('#', StringComparison.Ordinal);
        var spec = hash < 0 ? model : model[..hash];
        EffortDecision applied = string.Equals(supported, decision.Level, StringComparison.Ordinal)
            ? decision
            : decision with { Level = supported, Reason = decision.Reason + ";fallback" };
        return ($"{spec}#{supported}", applied);
    }
}
