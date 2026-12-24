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
    /// Minutes an owner session may sit idle before its in-progress task is
    /// treated as abandoned and requeued.
    /// </summary>
    public int OwnerIdleGraceMinutes { get; set; } = 10;
    public int PollSeconds { get; set; } = 30;
    public int TickMinutes { get; set; } = 5;
    public int MaxTickMinutes { get; set; } = 30;
    public int MaxSessionTicks { get; set; } = 50;
    public bool AutoPromoteLocal { get; set; } = true;
    public string? IntegrationTest { get; set; }
    public bool VerifyRisky { get; set; } = true;
    public int MaxOutputChars { get; set; } = 12000;
    public string WorktreeDir { get; set; } = ".fleet/worktrees";
    public string IntegrationDir { get; set; } = ".fleet/integration";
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
    public static FleetConfig Defaults(IFleetFileSystem files) =>
        new();

    /// <summary>
    /// Parses and validates raw config text. Shared by the file loader and the
    /// engine snapshot port so both accept exactly the same documents.
    /// </summary>
    public static FleetConfig Parse(string json, string path, IFleetFileSystem files)
    {
        try
        {
            var config = JsonSerializer.Deserialize<FleetConfig>(json, FleetJson.ConfigOptions)
                         ?? new FleetConfig();
            config.Wip ??= new WipConfig();
            config.QuotaStatusKeys ??= new QuotaStatusKeys();
            config.ReviewModels ??= new ReviewModels();
            config.AgentModels ??= new AgentModels();
            config.DeliveryBody ??= new DeliveryBodyConfig();
            config.DeliveryBody.PlaceholderPatterns ??= [];
            config.DeliveryBody.PathPatterns ??= [];
            config.PeakHourAutoPause ??= new PeakHourPauseConfig();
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
            if (config.QuotaProbe?.Any(static part => part is null) == true)
            {
                throw new FleetException(
                    $"invalid fleet config {path}: quota_probe elements must be strings",
                    "invalid_config");
            }

            config.QuotaProbe = NormalizeQuotaProbe(config.QuotaProbe, HasQuotaProbeProperty(json));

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

    private static bool HasQuotaProbeProperty(string json)
    {
        using var document = JsonDocument.Parse(
            json,
            new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            });
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        foreach (var property in document.RootElement.EnumerateObject())
        {
            if (string.Equals(property.Name, "quota_probe", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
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

    private static bool IsInterpreter(string part)
    {
        var name = BaseName(part);
        return name.StartsWith("python", StringComparison.OrdinalIgnoreCase)
               || string.Equals(name, "py", StringComparison.OrdinalIgnoreCase)
               || string.Equals(name, "py.exe", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsEnvLauncher(string part) =>
        string.Equals(BaseName(part), "env", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True only for the retired shape: the script itself as the executable,
    /// or an interpreter/launcher followed by the script as its first
    /// non-option operand. The script name elsewhere is an ordinary argument.
    /// </summary>
    private static bool IsRetiredProbeInvocation(List<string> probe)
    {
        static bool IsScript(string part) =>
            string.Equals(BaseName(part), LegacyQuotaProbeScript, StringComparison.OrdinalIgnoreCase);

        if (IsScript(probe[0]))
        {
            return true;
        }

        // The outer env launcher is parsed on its own: its options are
        // skipped and the next token is the command it runs.
        var commandIndex = 0;
        if (IsEnvLauncher(probe[0]))
        {
            commandIndex = 1;
            while (commandIndex < probe.Count && probe[commandIndex].StartsWith('-'))
            {
                commandIndex++;
            }

            if (commandIndex >= probe.Count)
            {
                return false;
            }

            if (IsScript(probe[commandIndex]))
            {
                return true;
            }
        }

        if (!IsInterpreter(probe[commandIndex]))
        {
            return false;
        }

        // Only the interpreter's first script operand counts; later
        // occurrences of the script name are ordinary arguments.
        var operand = probe.Skip(commandIndex + 1).FirstOrDefault(static part => !part.StartsWith('-'));
        return operand is not null && IsScript(operand);
    }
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
