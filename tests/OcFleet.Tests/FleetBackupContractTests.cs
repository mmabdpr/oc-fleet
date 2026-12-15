using System.Text.Json;
using OcFleet.Core;

namespace OcFleet.Tests;

/// <summary>
/// Contract coverage for the portable archive format and the source-boundary
/// guardrails. Manifest keys, schema version, durable-state allowlist, and the
/// adapter construction boundary are pinned as stable contracts for later
/// import work.
/// </summary>
public sealed class FleetBackupContractTests
{
    // Boundary kind (R-0003): contract format test.
    [Fact]
    public void ManifestUsesTheStableSchemaVersionAndSnakeCaseFields()
    {
        // Arrange
        BackupArchiveEntry[] entries =
        [
            new("rules.json", "rules"u8.ToArray()),
            new("board.sqlite3", "board"u8.ToArray()),
        ];

        // Act
        var plan = BackupArchivePlan.Create(entries, includesConfig: false, warnings: []);
        using var document = JsonDocument.Parse(plan.ManifestBytes);

        // Assert
        Assert.Equal(1, FleetBackupFormat.Schema);
        Assert.Equal("oc-fleet-backup", FleetBackupFormat.Format);
        Assert.Equal("manifest.json", FleetBackupFormat.ManifestPath);
        Assert.Equal(
            ["schema", "format", "includes_config", "warnings", "entries"],
            document.RootElement.EnumerateObject().Select(property => property.Name));
        Assert.Equal(
            ["path", "byte_size", "sha256"],
            document.RootElement.GetProperty("entries")[0].EnumerateObject().Select(property => property.Name));
        Assert.Equal(
            ["board.sqlite3", "rules.json"],
            plan.Manifest.Entries.Select(entry => entry.Path));
    }

    // Boundary kind (R-0003): contract format test.
    [Fact]
    public void DurableStateAllowlistCoversEveryRequiredStateArtifact()
    {
        // Arrange
        var expected = new[]
        {
            "rules.json",
            "RULES.md",
            "rules-review.json",
            "board-review.json",
            "archives.json",
            "deliveries.json",
            "postmortems.json",
            "POSTMORTEMS.md",
            "sync/config.json",
            "sync/links.json",
            "sync/events.jsonl",
            "sync/state.json",
        };

        // Act
        var actual = FleetBackupFormat.DurableFiles;

        // Assert
        Assert.Equal(expected, actual);
        Assert.DoesNotContain(actual, path =>
            path.Contains("worktrees", StringComparison.Ordinal)
            || path.Contains("integration", StringComparison.Ordinal)
            || path.Contains("loop/", StringComparison.Ordinal)
            || path.Contains("cache", StringComparison.Ordinal)
            || path.Contains("logs", StringComparison.Ordinal)
            || path.EndsWith(".lock", StringComparison.Ordinal));
    }

    // Boundary kind (R-0003): state-based unit test source guard.
    [Fact]
    public void PlannerAndHandlerSourceContainNoDirectIoOrCompression()
    {
        // Arrange
        var source = ReadSource("src/OcFleet.Core/FleetBackups.cs");
        var forbidden = new[]
        {
            "System.IO",
            "ZipArchive",
            "CompressionLevel",
            "File.",
            "Directory.",
            "FileStream",
            "Path.",
        };

        // Act
        var violations = forbidden
            .Where(token => source.Contains(token, StringComparison.Ordinal))
            .ToArray();

        // Assert
        Assert.Empty(violations);
    }

    // Boundary kind (R-0003): state-based unit test source guard.
    [Fact]
    public void SnapshotAdapterSourceContainsNoDirectFileIo()
    {
        // Arrange
        var source = ReadSource("src/OcFleet.Core/BoardStore.cs");
        var forbidden = new[]
        {
            "System.IO.Compression",
            "ZipArchive",
            "File.",
            "Directory.",
            "FileStream",
            "FileInfo",
            "DirectoryInfo",
            "Path.GetTempPath",
        };

        // Act
        var violations = forbidden
            .Where(token => source.Contains(token, StringComparison.Ordinal))
            .ToArray();

        // Assert
        Assert.Empty(violations);
    }

    // Boundary kind (R-0003): state-based unit test source guard.
    [Fact]
    public void CompressionApiIsConfinedToTheBackupArchiveAdapter()
    {
        // Arrange
        var files = ProductionSources();

        // Act
        var owners = files
            .Where(path =>
            {
                var source = File.ReadAllText(path);
                return source.Contains("System.IO.Compression", StringComparison.Ordinal)
                       || source.Contains("ZipArchive", StringComparison.Ordinal);
            })
            .Select(RelativePath)
            .ToArray();

        // Assert
        Assert.Equal(["src/OcFleet.Core/FleetBackupArchive.cs"], owners);
    }

    // Boundary kind (R-0003): state-based unit test source guard.
    [Fact]
    public void BackupAdaptersAreConstructedOnlyAtTheEngineCompositionRoot()
    {
        // Arrange
        var files = ProductionSources();
        var constructorTokens = new[]
        {
            "new FleetBackupSource(",
            "new SqliteBoardSnapshotPort(",
            "new SqliteBackupAttachmentReader(",
            "new ZipBackupArchive(",
        };

        // Act
        var owners = files
            .Where(path =>
            {
                var source = File.ReadAllText(path);
                return constructorTokens.Any(token => source.Contains(token, StringComparison.Ordinal));
            })
            .Select(RelativePath)
            .ToArray();

        // Assert
        Assert.Equal(["src/OcFleet.Engine/Program.cs"], owners);
    }

    private static string[] ProductionSources()
    {
        var root = RepositoryRoot();
        var sources = Path.Combine(root, "src");
        return Directory.EnumerateFiles(sources, "*.cs", SearchOption.AllDirectories)
            .Where(path =>
            {
                var relative = RelativePath(path);
                return !relative.Contains("/obj/", StringComparison.Ordinal)
                       && !relative.Contains("/bin/", StringComparison.Ordinal);
            })
            .ToArray();
    }

    private static string ReadSource(string relativePath) =>
        File.ReadAllText(Path.Combine(RepositoryRoot(), relativePath));

    private static string RelativePath(string path) =>
        Path.GetRelativePath(RepositoryRoot(), path).Replace('\\', '/');

    private static string RepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory);
             directory is not null;
             directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "OcFleet.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException(
            $"Could not find OcFleet.slnx above {AppContext.BaseDirectory}.");
    }
}
