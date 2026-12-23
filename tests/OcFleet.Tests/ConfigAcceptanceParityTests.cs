using System.Text.Json;
using OcFleet.Core;

namespace OcFleet.Tests;

/// <summary>
/// Contract test pinning the engine acceptance decision to the shared vectors
/// that the plugin mirror is also tested against, so the two never diverge.
/// </summary>
public sealed class ConfigAcceptanceParityTests
{
    private static JsonElement Cases()
    {
        var path = Path.Combine(RepositoryRoot(), "spec/config/acceptance.v1.json");
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        return document.RootElement.GetProperty("cases").Clone();
    }

    public static TheoryData<string, string, string> RoutingVectors()
    {
        var data = new TheoryData<string, string, string>();
        foreach (var entry in Cases().EnumerateArray())
        {
            if (entry.TryGetProperty("routing", out var routing))
            {
                data.Add(entry.GetProperty("name").GetString()!, entry.GetProperty("text").GetString()!, routing.GetString()!);
            }
        }

        return data;
    }

    public static TheoryData<string, string, bool> Vectors()
    {
        var path = Path.Combine(RepositoryRoot(), "spec/config/acceptance.v1.json");
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var data = new TheoryData<string, string, bool>();
        foreach (var entry in document.RootElement.GetProperty("cases").EnumerateArray())
        {
            data.Add(
                entry.GetProperty("name").GetString()!,
                entry.GetProperty("text").GetString()!,
                entry.GetProperty("accepted").GetBoolean());
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Vectors))]
    public void EngineDecisionMatchesTheSharedVector(string name, string text, bool accepted)
    {
        // Act
        var actual = Accepts(text);

        // Assert
        Assert.True(accepted == actual, $"{name}: engine accepted={actual}, vector says {accepted}");
    }

    [Theory]
    [MemberData(nameof(RoutingVectors))]
    public void EngineRoutingMatchesTheSharedVector(string name, string text, string routing)
    {
        // Act
        var models = FleetConfig.Parse(text, "config.json", TestFiles.FileSystem).AgentModels;
        var actual = Describe(models, text);

        // Assert
        Assert.True(routing == actual, $"{name}: engine routing={actual}, vector says {routing}");
    }

    private static string Describe(AgentModels models, string text)
    {
        // A section the engine reads as absent reports no routing at all.
        using var document = JsonDocument.Parse(
            text,
            new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        var last = document.RootElement.EnumerateObject()
            .LastOrDefault(property => string.Equals(property.Name, "agent_models", StringComparison.OrdinalIgnoreCase));
        if (last.Value.ValueKind != JsonValueKind.Object)
        {
            return "none";
        }

        string?[] roles = [models.Fleet, models.FleetLoop, models.Worker, models.Reviewer, models.Verifier, models.Scout];
        return string.Join('|', roles.Select(role => role ?? "~"));
    }

    private static bool Accepts(string text)
    {
        try
        {
            FleetConfig.Parse(text, "config.json", TestFiles.FileSystem);
            return true;
        }
        catch (FleetException)
        {
            return false;
        }
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "OcFleet.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("could not locate OcFleet.slnx");
    }
}
