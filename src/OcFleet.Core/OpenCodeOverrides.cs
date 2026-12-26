using System.Text.Json;
using System.Text.Json.Serialization;

namespace OcFleet.Core;

/// <summary>One agent model pin found in an OpenCode configuration file.</summary>
public sealed record AgentModelPin(string Role, string Model, string SourcePath);

/// <summary>An OpenCode configuration file that could not be read or parsed.</summary>
public sealed record UnreadableOverrideFile(string SourcePath, string Error);

/// <summary>Result of scanning user-level and project-level OpenCode configuration.</summary>
public sealed record OpenCodeOverrideScan(
    IReadOnlyList<AgentModelPin> Pins,
    IReadOnlyList<UnreadableOverrideFile> Unreadable);

/// <summary>Read-only query port for OpenCode agent model pins.</summary>
public interface IOpenCodeOverrideReader
{
    OpenCodeOverrideScan Read(string projectRoot);
}

/// <summary>A competing pin or unreadable file, reported with its source file.</summary>
public sealed record ModelOverrideConflict
{
    public required string SourcePath { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Role { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Model { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Error { get; init; }
}

/// <summary>Effective model for one agent role; the fleet config always wins.</summary>
public sealed record RoleModelStatus(
    string Role,
    string Agent,
    string? Effective,
    IReadOnlyList<ModelOverrideConflict> Conflicts);

public sealed record OverrideReport(
    IReadOnlyList<RoleModelStatus> Roles,
    IReadOnlyList<ModelOverrideConflict> Conflicts)
{
    public bool Clean => Conflicts.Count == 0;
}

/// <summary>Reads OpenCode user-level and project-level agent model pins through the file port.</summary>
public sealed class OpenCodeOverrideReader(IFleetFileSystem files, Func<string, string?> environment)
    : IOpenCodeOverrideReader
{
    private static readonly string[] ConfigNames = ["opencode.jsonc", "opencode.json"];

    private static readonly JsonDocumentOptions JsoncOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public OpenCodeOverrideScan Read(string projectRoot)
    {
        var pins = new List<AgentModelPin>();
        var unreadable = new List<UnreadableOverrideFile>();
        foreach (var directory in ConfigDirectories(projectRoot))
        {
            foreach (var name in ConfigNames)
            {
                var path = Path.Combine(directory, name);
                if (files.FileExists(path))
                {
                    ReadFile(path, pins, unreadable);
                }
            }
        }

        return new OpenCodeOverrideScan(pins, unreadable);
    }

    private List<string> ConfigDirectories(string projectRoot)
    {
        var configured = environment("XDG_CONFIG_HOME")?.Trim();
        var baseDirectory = string.IsNullOrEmpty(configured)
            ? Path.Combine(files.HomeDirectory, ".config")
            : configured;
        var directories = new List<string> { Path.Combine(baseDirectory, "opencode") };
        var custom = environment("OPENCODE_CONFIG_DIR")?.Trim();
        if (!string.IsNullOrEmpty(custom))
        {
            directories.Add(custom);
        }

        directories.Add(projectRoot);
        return directories;
    }

    private void ReadFile(string path, List<AgentModelPin> pins, List<UnreadableOverrideFile> unreadable)
    {
        try
        {
            using var document = JsonDocument.Parse(files.ReadAllText(path), JsoncOptions);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("agent", out JsonElement agents) ||
                agents.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            foreach ((string? role, string? agent) in OpenCodeOverrideDetector.AgentIds)
            {
                if (agents.TryGetProperty(agent, out JsonElement section) &&
                    section.ValueKind == JsonValueKind.Object &&
                    section.TryGetProperty("model", out JsonElement model) &&
                    model.ValueKind == JsonValueKind.String &&
                    model.GetString() is { Length: > 0 } value)
                {
                    pins.Add(new AgentModelPin(role, value, path));
                }
            }
        }
        catch (JsonException exception)
        {
            unreadable.Add(new UnreadableOverrideFile(path, exception.Message));
        }
        catch (IOException exception)
        {
            unreadable.Add(new UnreadableOverrideFile(path, exception.Message));
        }
        catch (UnauthorizedAccessException exception)
        {
            unreadable.Add(new UnreadableOverrideFile(path, exception.Message));
        }
    }
}

/// <summary>Pure query: decides the effective model per role and the competing pins.</summary>
public static class OpenCodeOverrideDetector
{
    internal static readonly IReadOnlyList<KeyValuePair<string, string>> AgentIds =
    [
        new("fleet", "fleet"),
        new("fleet-loop", "fleet-loop"),
        new("worker", "fleet-worker"),
        new("verifier", "fleet-verifier"),
        new("scout", "fleet-scout"),
        new("architect", "fleet-architect"),
    ];

    public static OverrideReport Detect(AgentModels models, OpenCodeOverrideScan scan)
    {
        var roles = AgentIds
            .Select(entry =>
            {
                var effective = Configured(models, entry.Key);
                List<ModelOverrideConflict> conflicts = effective is null
                    ? []
                    : scan.Pins
                        .Where(pin => pin.Role == entry.Key && pin.Model != effective)
                        .Select(pin => new ModelOverrideConflict
                        {
                            SourcePath = pin.SourcePath,
                            Role = entry.Key,
                            Model = pin.Model,
                        })
                        .ToList();
                return new RoleModelStatus(entry.Key, entry.Value, effective, conflicts);
            })
            .ToList();
        var conflicts = roles
            .SelectMany(static role => role.Conflicts)
            .Concat(scan.Unreadable.Select(static file => new ModelOverrideConflict
            {
                SourcePath = file.SourcePath,
                Error = file.Error,
            }))
            .ToList();
        return new OverrideReport(roles, conflicts);
    }

    private static string? Configured(AgentModels models, string role) => role switch
    {
        "fleet" => models.Fleet,
        "fleet-loop" => models.FleetLoop,
        "worker" => models.Worker,
        "verifier" => models.Verifier,
        "architect" => models.Architect,
        _ => models.Scout,
    };
}
