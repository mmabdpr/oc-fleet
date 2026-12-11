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
    public List<string> QuotaProbe { get; set; } = DefaultQuotaProbe();
    public QuotaStatusKeys QuotaStatusKeys { get; set; } = new();
    public ReviewModels ReviewModels { get; set; } = new();
    public AgentModels AgentModels { get; set; } = new();
    public string OpencodeBin { get; set; } = "opencode";
    public string AgentName { get; set; } = "fleet";

    public static FleetConfig Load(string root) => Load(root, SystemConfigFile.Instance);

    internal static FleetConfig Load(string root, IConfigFile file)
    {
        var path = Path.Combine(root, FleetRoot.FleetDir, FleetRoot.ConfigName);
        if (!file.Exists(path))
        {
            return new FleetConfig();
        }

        try
        {
            var config = JsonSerializer.Deserialize<FleetConfig>(file.ReadAllText(path), FleetJson.ConfigOptions)
                         ?? new FleetConfig();
            config.Wip ??= new WipConfig();
            config.QuotaStatusKeys ??= new QuotaStatusKeys();
            config.ReviewModels ??= new ReviewModels();
            config.AgentModels ??= new AgentModels();
            config.QuotaProbe ??= [];
            return config;
        }
        catch (Exception exception) when (exception is IOException or JsonException)
        {
            throw new FleetException($"cannot read fleet config {path}: {exception.Message}", "invalid_config");
        }
    }

    public void Save(string root)
    {
        var path = Path.Combine(root, FleetRoot.FleetDir, FleetRoot.ConfigName);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(this, FleetJson.ConfigOptions) + Environment.NewLine);
    }

    private static List<string> DefaultQuotaProbe() =>
        DefaultQuotaProbe(
            Environment.GetEnvironmentVariable("FLEET_PYTHON"),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            File.Exists);

    internal static List<string> DefaultQuotaProbe(string? python, string home, Func<string, bool> fileExists)
    {
        if (string.IsNullOrWhiteSpace(python))
        {
            var known = Path.Combine(home, ".miniforge3", "bin", "python3");
            python = fileExists(known) ? known : "python3";
        }

        var script = Path.Combine(home, ".config", "opencode", "scripts", "quota-check.py");

        List<string> probe = [with(capacity: 8), python, script, "--gate", "intermediate", "--diagnostic", "--json"];
        return probe;
    }
}

internal interface IConfigFile
{
    bool Exists(string path);

    string ReadAllText(string path);
}

internal sealed class SystemConfigFile : IConfigFile
{
    public static SystemConfigFile Instance { get; } = new();

    public bool Exists(string path) => File.Exists(path);

    public string ReadAllText(string path) => File.ReadAllText(path);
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
}
