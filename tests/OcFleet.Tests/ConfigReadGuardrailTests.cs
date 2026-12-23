namespace OcFleet.Tests;

public sealed class ConfigReadGuardrailTests
{
    [Fact]
    public void EngineConfigReadsGoThroughTheSnapshotPort()
    {
        // Arrange
        var engine = Path.Combine(RepositoryRoot(), "src", "OcFleet.Engine");
        var allowed = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["ConfigSnapshots.cs"] = 2,
            ["Program.cs"] = 1,
        };

        // Act
        var offenders = Directory.GetFiles(engine, "*.cs", SearchOption.AllDirectories)
            .Select(path => (Name: Path.GetFileName(path), Text: File.ReadAllText(path)))
            .Select(file => (file.Name, Count: CountDirectReads(file.Text)))
            .Where(file => file.Count > allowed.GetValueOrDefault(file.Name))
            .Select(file => file.Name)
            .ToArray();

        // Assert
        Assert.Empty(offenders);
    }

    private static int CountDirectReads(string text) =>
        new[] { "FleetConfig.Load(", "FleetConfig.Parse(", "new FleetQuotaConfigReader(" }
            .Sum(token => text.Split(token).Length - 1);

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
