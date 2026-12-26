namespace OcFleet.Core;

/// <summary>
/// The roles whose model (and, for some, effort) can be selected. Agent roles
/// live in <c>agent_models</c>; reviewer tiers live in <c>review_models</c>.
/// </summary>
public static class ModelSelectionRoles
{
    public static IReadOnlyList<string> AgentRoles { get; } =
        ["fleet", "fleet-loop", "architect", "worker", "reviewer", "verifier", "scout"];

    public static IReadOnlyList<string> ReviewTiers { get; } = ["primary", "secondary", "fallback"];

    /// <summary>All ten selectable roles: agent roles followed by reviewer tiers.</summary>
    public static IReadOnlyList<string> All { get; } = [.. AgentRoles, .. ReviewTiers];

    /// <summary>Roles that carry an effort pin, keyed by the role names used in a request.</summary>
    public static IReadOnlyList<string> EffortRoles { get; } = ["primary", "secondary", "fallback", "architect"];

    internal static string EffortKey(string role) =>
        role == "architect" ? role : $"review_{role}";
}

/// <summary>A requested change: only the listed roles change, every other value is kept.</summary>
/// <param name="Models">Role to <c>provider/model#variant</c> reference.</param>
/// <param name="Efforts">Effort role (primary, secondary, fallback, architect) to effort level.</param>
public sealed record ModelSelectionRequest(
    IReadOnlyDictionary<string, string> Models,
    IReadOnlyDictionary<string, string> Efforts);

/// <summary>One reason a request is rejected, naming the role it concerns.</summary>
public sealed record ModelSelectionProblem(string Role, string Reason);

/// <summary>
/// The complete content of the three config sections a selection owns, keyed by
/// the config file keys. Only set values are present.
/// </summary>
public sealed record ModelSelectionEdit(
    IReadOnlyDictionary<string, string> AgentModels,
    IReadOnlyDictionary<string, string> ReviewModels,
    IReadOnlyDictionary<string, string> EffortPins)
{
    /// <summary>Reads the current selections from an accepted config.</summary>
    public static ModelSelectionEdit From(FleetConfig config)
    {
        AgentModels agents = config.AgentModels;
        var agentValues = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["fleet"] = agents.Fleet,
            ["fleet-loop"] = agents.FleetLoop,
            ["architect"] = agents.Architect,
            ["worker"] = agents.Worker,
            ["reviewer"] = agents.Reviewer,
            ["verifier"] = agents.Verifier,
            ["scout"] = agents.Scout,
        };
        ReviewModels reviews = config.ReviewModels;
        var reviewValues = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["primary"] = reviews.Primary,
            ["secondary"] = reviews.Secondary,
            ["fallback"] = reviews.Fallback,
        };
        EffortPins pins = config.EffortPins;
        var pinValues = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["review_primary"] = pins.ReviewPrimary,
            ["review_secondary"] = pins.ReviewSecondary,
            ["review_fallback"] = pins.ReviewFallback,
            ["architect"] = pins.Architect,
        };
        return new ModelSelectionEdit(Set(agentValues), Set(reviewValues), Set(pinValues));
    }

    /// <summary>The configured model of a role, or null when the role is unset.</summary>
    public string? ModelOf(string role) =>
        (ModelSelectionRoles.ReviewTiers.Contains(role) ? ReviewModels : AgentModels).GetValueOrDefault(role);

    /// <summary>The configured effort of a role, or null when it has no pin.</summary>
    public string? EffortOf(string role) =>
        ModelSelectionRoles.EffortRoles.Contains(role)
            ? EffortPins.GetValueOrDefault(ModelSelectionRoles.EffortKey(role))
            : null;

    /// <summary>Applies a validated request on top of these selections.</summary>
    public ModelSelectionEdit Apply(ModelSelectionRequest request)
    {
        var agents = new Dictionary<string, string>(AgentModels, StringComparer.Ordinal);
        var reviews = new Dictionary<string, string>(ReviewModels, StringComparer.Ordinal);
        var pins = new Dictionary<string, string>(EffortPins, StringComparer.Ordinal);
        foreach ((var role, var model) in request.Models)
        {
            (ModelSelectionRoles.ReviewTiers.Contains(role) ? reviews : agents)[role] = model;
        }

        foreach ((var role, var level) in request.Efforts)
        {
            pins[ModelSelectionRoles.EffortKey(role)] = level;
        }

        return new ModelSelectionEdit(agents, reviews, pins);
    }

    /// <summary>The agent models in the shape the override detector compares against.</summary>
    public AgentModels ToAgentModels() => new()
    {
        Fleet = AgentModels.GetValueOrDefault("fleet"),
        FleetLoop = AgentModels.GetValueOrDefault("fleet-loop"),
        Architect = AgentModels.GetValueOrDefault("architect"),
        Worker = AgentModels.GetValueOrDefault("worker"),
        Reviewer = AgentModels.GetValueOrDefault("reviewer"),
        Verifier = AgentModels.GetValueOrDefault("verifier"),
        Scout = AgentModels.GetValueOrDefault("scout"),
    };

    private static Dictionary<string, string> Set(Dictionary<string, string?> values) =>
        values
            .Where(static pair => pair.Value is not null)
            .ToDictionary(static pair => pair.Key, static pair => pair.Value!, StringComparer.Ordinal);
}

/// <summary>
/// Pure validation of a selection request. It decides from its arguments alone,
/// so an invalid request is rejected before any write is attempted.
/// </summary>
public static class ModelSelectionValidator
{
    public static IReadOnlyList<ModelSelectionProblem> Validate(
        ModelSelectionRequest request,
        IReadOnlyCollection<string> catalog,
        IReadOnlyCollection<string> effortLevels)
    {
        var problems = new List<ModelSelectionProblem>();
        if (request.Models.Count == 0 && request.Efforts.Count == 0)
        {
            problems.Add(new ModelSelectionProblem("request", "names no model or effort to change"));
        }

        var known = catalog.Select(ModelReference.WithoutVariant).ToHashSet(StringComparer.Ordinal);
        foreach ((var role, var model) in request.Models)
        {
            if (ModelProblem(role, model, known) is { } problem)
            {
                problems.Add(problem);
            }
        }

        foreach ((var role, var level) in request.Efforts)
        {
            if (!ModelSelectionRoles.EffortRoles.Contains(role))
            {
                problems.Add(new ModelSelectionProblem(role, "does not support an effort selection"));
            }
            else if (!effortLevels.Contains(level))
            {
                problems.Add(new ModelSelectionProblem(
                    role,
                    $"effort {level} is not one of {string.Join(", ", effortLevels)}"));
            }
        }

        return problems;
    }

    private static ModelSelectionProblem? ModelProblem(
        string role,
        string model,
        HashSet<string> known)
    {
        if (!ModelSelectionRoles.All.Contains(role))
        {
            return new ModelSelectionProblem(role, "is not a selectable role");
        }

        if (ReferenceProblem(model) is { } malformed)
        {
            return new ModelSelectionProblem(role, malformed);
        }

        if (known.Count == 0)
        {
            return new ModelSelectionProblem(role, "cannot be checked because the model catalog is empty");
        }

        if (!known.Contains(ModelReference.WithoutVariant(model)))
        {
            return new ModelSelectionProblem(role, $"model {model} is not in the model catalog");
        }

        return null;
    }

    /// <summary>The same <c>provider/model#variant</c> rules the config loader enforces.</summary>
    private static string? ReferenceProblem(string value)
    {
        if (value.Length == 0 || value.Any(char.IsWhiteSpace))
        {
            return "model must not be empty or contain whitespace";
        }

        var hash = value.IndexOf('#', StringComparison.Ordinal);
        if (hash >= 0 && hash == value.Length - 1)
        {
            return "model has an empty variant; use provider/model#variant";
        }

        var spec = ModelReference.WithoutVariant(value);
        var slash = spec.IndexOf('/', StringComparison.Ordinal);
        return slash <= 0 || slash == spec.Length - 1 ? "model must be a provider/model reference" : null;
    }
}

/// <summary>The effective selection of one role.</summary>
/// <param name="Model">The model the role runs on, or null when unset; never a host default.</param>
/// <param name="Source"><c>repo_config</c> when set in the repo config, otherwise <c>unset</c>.</param>
/// <param name="Conflicts">Global pins that disagree with <paramref name="Model"/>; the repo config wins.</param>
public sealed record RoleSelectionView(
    string Role,
    string? Model,
    string? Effort,
    string Source,
    IReadOnlyList<ModelOverrideConflict> Conflicts);

/// <summary>Read model of all role selections, their conflicts, and loop recovery state.</summary>
public sealed record ModelSelectionsView(
    IReadOnlyList<RoleSelectionView> Roles,
    IReadOnlyList<ModelOverrideConflict> Conflicts,
    IReadOnlyList<string> EffortLevels,
    bool NeedsRecovery,
    string? RecoveryHint);

/// <summary>Pure resolution of the effective model per role. The repo config outranks global pins.</summary>
public static class ModelSelectionResolver
{
    public static ModelSelectionsView Resolve(
        ModelSelectionEdit selections,
        IReadOnlyList<string> effortLevels,
        OverrideReport? overrides,
        string? loopModel)
    {
        var roles = ModelSelectionRoles.All
            .Select(role =>
            {
                var model = selections.ModelOf(role);
                IReadOnlyList<ModelOverrideConflict> conflicts =
                    overrides?.Roles.FirstOrDefault(status => status.Role == role)?.Conflicts ?? [];
                return new RoleSelectionView(
                    role,
                    model,
                    selections.EffortOf(role),
                    model is null ? "unset" : "repo_config",
                    conflicts);
            })
            .ToList();
        var resolved = selections.ModelOf("fleet-loop");
        var needsRecovery = loopModel is not null && !string.Equals(loopModel, resolved, StringComparison.Ordinal);
        string? hint = null;
        if (needsRecovery)
        {
            hint = resolved is null
                ? "the live loop session runs a model but fleet-loop is unset; set fleet-loop, then run fleet_model_recover"
                : $"the live loop session runs {loopModel} but fleet-loop resolves to {resolved}; run fleet_model_recover to retarget it";
        }

        return new ModelSelectionsView(roles, overrides?.Conflicts ?? [], effortLevels, needsRecovery, hint);
    }
}
