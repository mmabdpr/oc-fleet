namespace OcFleet.Tests;

/// <summary>
/// Guardrail: product code under src reads the fleet config file only at the
/// listed places. Every request-scoped engine read goes through the engine
/// snapshot port, so a live edit is seen once per request and a rejected edit
/// keeps the last good config. Each allowed place states why it is not a
/// request-scoped engine read; a new read anywhere else fails this test.
/// </summary>
public sealed class ConfigReadGuardrailTests
{
    private static readonly string[] ReadTokens =
    [
        "FleetConfig.Load(",
        "FleetConfig.Parse(",
        "new FleetQuotaConfigReader(",
        "FleetRoot.ConfigName",
    ];

    // Relative path -> number of read tokens allowed, with the reason.
    private static readonly Dictionary<string, int> Allowed = new(StringComparer.Ordinal)
    {
        // The snapshot port itself: path join plus Defaults/Parse.
        ["OcFleet.Engine/ConfigSnapshots.cs"] = 2,

        // Config type: file loader and the path used by the save helper.
        ["OcFleet.Core/FleetConfig.cs"] = 2,

        // Quota adapter for hosts without the engine snapshot port (CLI/daemon
        // one-shot reads) and its two static helpers; the engine wires the
        // snapshot-backed reader in Composition instead.
        ["OcFleet.Core/FleetQuota.cs"] = 3,

        // Engine quota port constructor kept for hosts that build the port directly.
        ["OcFleet.Engine/Program.cs"] = 1,

        // Board policy default when no loader is injected; the engine injects
        // the snapshot loader and rebinds policy on revision change.
        ["OcFleet.Core/BoardStore.cs"] = 1,

        // One-shot initialization writes the config it just read.
        ["OcFleet.Core/FleetInitializer.cs"] = 1,

        // Raw live text read (fail-closed exception to the pinned snapshot) so every configured model value is sanitized from delivery output.
        ["OcFleet.Core/FleetBoard.Delivery.cs"] = 1,

        // Peak-hour pause evaluation reads the live file for tick admission; it
        // only derives the pause state and never routes models or board policy.
        ["OcFleet.Core/FleetLoop.cs"] = 2,

        // Model selection write port: resolves the config path to replace it atomically (temp file then rename); it never routes models from the file.
        ["OcFleet.Engine/ModelSelectionOperation.cs"] = 1,

        // Backup archive copies the config file bytes verbatim.
        ["OcFleet.Core/FleetBackupArchive.cs"] = 1,

        // Separate one-shot host processes with their own config port.
        ["OcFleet.Cli/Program.cs"] = 1,
        ["OcFleet.Daemon/Program.cs"] = 1,
    };

    [Fact]
    public void ProductConfigReadsStayAtTheDocumentedPlaces()
    {
        // Arrange
        var src = Path.Combine(RepositoryRoot(), "src");

        // Act
        var offenders = Directory.GetFiles(src, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Select(path => (Name: Path.GetRelativePath(src, path).Replace('\\', '/'), Text: File.ReadAllText(path)))
            .Select(file => (file.Name, Count: CountDirectReads(file.Text)))
            .Where(file => file.Count > Allowed.GetValueOrDefault(file.Name))
            .Select(file => file.Name)
            .ToArray();

        // Assert
        Assert.Empty(offenders);
    }

    private static int CountDirectReads(string text) =>
        ReadTokens.Sum(token => text.Split(token).Length - 1);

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
