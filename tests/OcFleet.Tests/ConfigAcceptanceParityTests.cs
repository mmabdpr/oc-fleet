using System.Text.Json;
using OcFleet.Core;

namespace OcFleet.Tests;

/// <summary>
/// Contract test pinning the engine acceptance decision to the shared vectors
/// that the plugin mirror is also tested against, so the two never diverge.
/// </summary>
public sealed class ConfigAcceptanceParityTests
{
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
