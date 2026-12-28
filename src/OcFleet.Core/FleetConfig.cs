using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace OcFleet.Core;

public sealed class FleetConfig
{
    public int Schema { get; set; } = 1;
    public string? BaseBranch { get; set; }
    public string? BaseRef { get; set; }
    public WipConfig Wip { get; set; } = new();
    public int LeaseMinutes { get; set; } = 90;
    public int MaxAttempts { get; set; } = 3;

    /// <summary>
    /// Per-project test-first switch. On by default and written by init; a project
    /// may set it to false to relax the red/green workflow.
    /// </summary>
    public bool TddEnabled { get; set; } = true;

    /// <summary>
    /// Minutes an owner session may sit idle before its in-progress task is
    /// treated as abandoned and requeued.
    /// </summary>
    public int OwnerIdleGraceMinutes { get; set; } = 10;

    /// <summary>
    /// Minutes a busy loop session may show no tool activity while work waits and
    /// nothing runs before the engine asks the plugin to restart it. 0 or less disables.
    /// </summary>
    public int LoopStallMinutes { get; set; } = 10;

    /// <summary>
    /// Minutes a loop context may live before it counts as stale and is replaced at
    /// the next safe point. 0 or less disables the age limit.
    /// </summary>
    public int LoopRefreshAgeMinutes { get; set; } = 240;

    /// <summary>
    /// Tokens a loop context may hold before it counts as stale and is replaced at
    /// the next safe point. 0 or less disables the size limit.
    /// </summary>
    public long LoopRefreshMaxTokens { get; set; } = 150_000;

    /// <summary>
    /// Minutes a stale loop context may be deferred before status warns that the
    /// refresh is stuck. 0 or less disables the warning.
    /// </summary>
    public int LoopRefreshMaxDeferralMinutes { get; set; } = 60;
    public int PollSeconds { get; set; } = 30;
    public int TickMinutes { get; set; } = 5;
    public int MaxTickMinutes { get; set; } = 30;
    public int MaxSessionTicks { get; set; } = 50;
    public bool AutoPromoteLocal { get; set; } = true;
    public string? IntegrationTest { get; set; }

    /// <summary>
    /// Deprecated read-only alias of <c>integration_test</c> (config key <c>integrate_test</c>).
    /// It is never written back by <see cref="Save"/>.
    /// </summary>
    public string? IntegrateTest { private get; set; }
    public bool VerifyRisky { get; set; } = true;
    public int MaxOutputChars { get; set; } = 12000;
    public string WorktreeDir { get; set; } = ".fleet/worktrees";
    public string IntegrationDir { get; set; } = ".fleet/integration";

    /// <summary>
    /// Deprecated read-only alias of <c>integration_dir</c> (config key <c>integrate_dir</c>).
    /// It is never written back by <see cref="Save"/>.
    /// </summary>
    public string? IntegrateDir { private get; set; }

    public int QuotaCacheSeconds { get; set; } = 300;
    /// <summary>Reserved selector for the built-in OpenCode model-list probe.</summary>
    public const string BuiltInQuotaProbe = "builtin";

    /// <summary>Basename of the retired external probe script that is migrated in memory.</summary>
    private const string LegacyQuotaProbeScript = "quota-check.py";

    /// <summary>
    /// Quota probe argv. The single reserved element <c>builtin</c> selects the
    /// built-in probe; an empty list disables probing.
    /// </summary>
    public List<string> QuotaProbe { get; set; } = [BuiltInQuotaProbe];
    public QuotaStatusKeys QuotaStatusKeys { get; set; } = new();
    public ReviewModels ReviewModels { get; set; } = new();
    public AgentModels AgentModels { get; set; } = new();
    public List<string> EffortLevels { get; set; } = [.. EffortPolicy.DefaultLevels];
    public EffortPins EffortPins { get; set; } = new();
    public string OpencodeBin { get; set; } = "opencode";
    public string AgentName { get; set; } = "fleet";

    /// <summary>
    /// Banned-alias check on the task diff at submit and deliver: off, warn, or
    /// fail. Absent or unrecognized values behave as warn.
    /// </summary>
    public string GlossaryAliasCheck { get; set; } = "warn";

    /// <summary>
    /// Opt-in deterministic mutation gate on the task diff at submit: off or
    /// fail. Absent or unrecognized values keep the gate off.
    /// </summary>
    public string MutationGate { get; set; } = "off";

    /// <summary>Active-entry declaration and shipped-entry proof gate settings.</summary>
    public ActiveEntryConfig ActiveEntry { get; set; } = new();

    /// <summary>Public delivery-body gate settings (enabled by default).</summary>
    public DeliveryBodyConfig DeliveryBody { get; set; } = new();

    /// <summary>
    /// Opt-in automatic pause during UTC weekday peak hours. Disabled by
    /// default; <c>true</c> enables the default schedule.
    /// </summary>
    [JsonConverter(typeof(PeakHourPauseConfigConverter))]
    public PeakHourPauseConfig PeakHourAutoPause { get; set; } = new();

    /// <summary>The validated peak-hour schedule for this config.</summary>
    public PeakHourSchedule PeakHours(string path) => PeakHourSchedule.FromConfig(PeakHourAutoPause, path);

    public static FleetConfig Load(string root, IFleetFileSystem files)
    {
        var path = Path.Combine(root, FleetRoot.FleetDir, FleetRoot.ConfigName);
        string json;
        try
        {
            json = files.ReadAllText(path);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            // Only a genuinely absent file means "no config"; access and other I/O
            // failures must surface rather than silently disabling settings.
            return Defaults(files);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new FleetException($"cannot read fleet config {path}: {exception.Message}", "invalid_config");
        }

        return Parse(json, path, files);
    }

    /// <summary>The config used when no config file exists for a root.</summary>
    public static FleetConfig Defaults(IFleetFileSystem files)
    {
        _ = files;
        return new();
    }

    /// <summary>
    /// Parses and validates raw config text. Shared by the file loader and the
    /// engine snapshot port so both accept exactly the same documents.
    /// </summary>
    public static FleetConfig Parse(string json, string path, IFleetFileSystem files)
    {
        _ = files;
        try
        {
            FleetConfig config = JsonSerializer.Deserialize<FleetConfig>(json, FleetJson.ConfigOptions)
                         ?? new FleetConfig();
            config.Wip ??= new WipConfig();
            config.QuotaStatusKeys ??= new QuotaStatusKeys();
            config.ReviewModels ??= new ReviewModels();
            config.AgentModels ??= new AgentModels();
            config.ActiveEntry ??= new ActiveEntryConfig();
            config.ActiveEntry.RuntimePatterns ??= [.. ActiveEntryPolicy.DefaultRuntimePatterns];
            config.ActiveEntry.ShippedPatterns ??= [.. ActiveEntryPolicy.DefaultShippedPatterns];
            config.ActiveEntry.Proofs ??= [];
            config.ActiveEntry.ApprovedProofs ??= [];
            config.ActiveEntry.PackageManifests ??= [];
            ActiveEntryPolicy.ValidateConfig(config.ActiveEntry);
            config.DeliveryBody ??= new DeliveryBodyConfig();
            config.DeliveryBody.PlaceholderPatterns ??= [];
            config.DeliveryBody.PathPatterns ??= [];
            config.PeakHourAutoPause ??= new PeakHourPauseConfig();
            ApplyKeyAliases(config, PropertyNames(json), path);
            config.AgentModels.Validate(path);
            if (config.OwnerIdleGraceMinutes < 1)
            {
                throw new FleetException(
                    $"invalid fleet config {path}: owner_idle_grace_minutes must be at least 1",
                    "invalid_config");
            }

            config.EffortLevels ??= [.. EffortPolicy.DefaultLevels];
            config.EffortPins ??= new EffortPins();
            EffortPolicy.Validate(config.EffortLevels, config.EffortPins, path);
            if (config.QuotaProbe?.Exists(static part => part is null) == true)
            {
                throw new FleetException(
                    $"invalid fleet config {path}: quota_probe elements must be strings",
                    "invalid_config");
            }

            config.QuotaProbe = NormalizeQuotaProbe(config.QuotaProbe, PropertyNames(json).Contains("quota_probe"));

            return config;
        }
        catch (JsonException exception)
        {
            throw new FleetException($"cannot read fleet config {path}: {exception.Message}", "invalid_config");
        }
    }

    public void Save(string root, IFleetFileSystem files)
    {
        var path = Path.Combine(root, FleetRoot.FleetDir, FleetRoot.ConfigName);
        files.CreateDirectory(Path.GetDirectoryName(path)!);
        files.WriteAllText(path, JsonSerializer.Serialize(this, FleetJson.ConfigOptions) + files.NewLine);
    }

    private static HashSet<string> PropertyNames(string json)
    {
        using var document = JsonDocument.Parse(
            json,
            new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            });
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (document.RootElement.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty property in document.RootElement.EnumerateObject())
            {
                names.Add(property.Name);
            }
        }

        return names;
    }

    /// <summary>
    /// Resolves the deprecated <c>integrate_*</c> keys onto their canonical
    /// <c>integration_*</c> settings. An alias alone supplies the value; both keys
    /// with different values fail closed so neither silently wins.
    /// </summary>
    private static void ApplyKeyAliases(FleetConfig config, HashSet<string> names, string path)
    {
        if (names.Contains("integrate_dir"))
        {
            if (names.Contains("integration_dir"))
            {
                RequireSameValue(config.IntegrationDir, config.IntegrateDir, "integration_dir", "integrate_dir", path);
            }
            else
            {
                config.IntegrationDir = config.IntegrateDir ?? config.IntegrationDir;
            }
        }

        if (names.Contains("integrate_test"))
        {
            if (names.Contains("integration_test"))
            {
                RequireSameValue(config.IntegrationTest, config.IntegrateTest, "integration_test", "integrate_test", path);
            }
            else
            {
                config.IntegrationTest = config.IntegrateTest;
            }
        }
    }

    private static void RequireSameValue(string? canonical, string? alias, string canonicalKey, string aliasKey, string path)
    {
        if (!string.Equals(canonical, alias, StringComparison.Ordinal))
        {
            throw new FleetException(
                $"invalid fleet config {path}: {canonicalKey} and its deprecated alias {aliasKey} are both set to different values; remove {aliasKey}",
                "invalid_config");
        }
    }

    internal static List<string> NormalizeQuotaProbe(List<string>? probe, bool present)
    {
        if (!present)
        {
            return [BuiltInQuotaProbe];
        }

        if (probe is null || probe.Count == 0)
        {
            return [];
        }

        return IsRetiredProbeInvocation(probe) ? [BuiltInQuotaProbe] : probe;
    }

    private static string BaseName(string part) =>
        Path.GetFileName(part.Replace('\\', '/'));

    // A plain path never looks like an option.
    private static bool IsPlainPath(string part) => !part.StartsWith('-');

    private static bool IsScript(string part) =>
        IsPlainPath(part)
        && string.Equals(BaseName(part), LegacyQuotaProbeScript, StringComparison.OrdinalIgnoreCase);

    // An interpreter is a plain path and never an environment assignment.
    private static bool IsInterpreter(string part)
    {
        if (!IsPlainPath(part) || part.Contains('='))
        {
            return false;
        }

        var name = BaseName(part);
        return name.Equals("python", StringComparison.OrdinalIgnoreCase)
               || name.Equals("py", StringComparison.OrdinalIgnoreCase)
               || name.Equals("py.exe", StringComparison.OrdinalIgnoreCase)
               || IsPythonThree(name);
    }

    // The interpreter name with an optional dotted numeric minor version.
    private static bool IsPythonThree(string name)
    {
        const string Prefix = "python3";
        if (!name.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        ReadOnlySpan<char> rest = name.AsSpan(Prefix.Length);
        return rest.IsEmpty
               || (rest[0] == '.' && rest.Length > 1 && rest[1..].IndexOfAnyExceptInRange('0', '9') < 0);
    }

    /// <summary>
    /// True only for four exact argv shapes, with no option handling:
    /// <c>[script]</c>, <c>[interpreter, script]</c>,
    /// <c>["env", interpreter, script]</c>, and the persisted default of earlier
    /// versions, <c>[launcher, script, "--gate", "intermediate", "--diagnostic", "--json"]</c>. Anything else is a custom probe.
    /// </summary>
    private static bool IsRetiredProbeInvocation(List<string> probe) =>
        probe switch
        {
            [var script] => IsScript(script),
            [var interpreter, var script] => IsInterpreter(interpreter) && IsScript(script),
            [var launcher, var script, "--gate", "intermediate", "--diagnostic", "--json"] =>
                IsPlainPath(launcher) && IsScript(script),
            [var launcher, var interpreter, var script] =>
                IsPlainPath(launcher)
                && string.Equals(BaseName(launcher), "env", StringComparison.OrdinalIgnoreCase)
                && IsInterpreter(interpreter)
                && IsScript(script),
            _ => false,
        };
}

public sealed class WipConfig
{
    /// <summary>
    /// Optional hard cap on active task count. Zero means automatic,
    /// size-aware capacity derived from the machine and task sizes.
    /// </summary>
    public int Doing { get; set; }
}

public sealed class QuotaStatusKeys
{
    /// <summary>
    /// Key used by the local quota probe report for the primary reviewer role.
    /// Defaults to the role name.
    /// </summary>
    public string? Primary { get; set; } = "primary";

    /// <summary>
    /// Key used by the local quota probe report for the secondary reviewer role.
    /// Defaults to the role name.
    /// </summary>
    public string? Secondary { get; set; } = "secondary";
}

public sealed class ReviewModels
{
    public string? Primary { get; set; }
    public string? Secondary { get; set; }
    public string? Fallback { get; set; }

    [JsonIgnore]
    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(Primary)
        || !string.IsNullOrWhiteSpace(Secondary)
        || !string.IsNullOrWhiteSpace(Fallback);
}

public sealed class AgentModels
{
    public string? Fleet { get; set; }

    [JsonPropertyName("fleet-loop")]
    public string? FleetLoop { get; set; }

    public string? Worker { get; set; }
    public string? Reviewer { get; set; }
    public string? Verifier { get; set; }
    public string? Scout { get; set; }

    public string? Architect { get; set; }

    /// <summary>
    /// Reject malformed configured references while allowing a section that
    /// omits roles. Local configuration uses <c>provider/model</c> with an
    /// optional <c>#variant</c> suffix.
    /// </summary>
    internal void Validate(string path)
    {
        ValidateRole("fleet", Fleet, path);
        ValidateRole("fleet-loop", FleetLoop, path);
        ValidateRole("worker", Worker, path);
        ValidateRole("reviewer", Reviewer, path);
        ValidateRole("verifier", Verifier, path);
        ValidateRole("scout", Scout, path);
        ValidateRole("architect", Architect, path);
    }

    private static void ValidateRole(string role, string? value, string path)
    {
        if (value is null)
        {
            return;
        }

        var field = $"fleet config {path} agent_models.{role}";
        if (value.Length == 0 || value.Any(char.IsWhiteSpace))
        {
            throw new FleetException(
                $"{field} must not be empty or contain whitespace",
                "invalid_config");
        }

        var hash = value.IndexOf('#', StringComparison.Ordinal);
        var spec = hash < 0 ? value : value[..hash];
        var variant = hash < 0 ? null : value[(hash + 1)..];
        if (variant is { Length: 0 })
        {
            throw new FleetException(
                $"{field} has an empty variant; use provider/model#variant",
                "invalid_config");
        }

        var slash = spec.IndexOf('/', StringComparison.Ordinal);
        if (slash <= 0 || slash == spec.Length - 1)
        {
            throw new FleetException(
                $"{field} must be a provider/model reference",
                "invalid_config");
        }
    }
}
