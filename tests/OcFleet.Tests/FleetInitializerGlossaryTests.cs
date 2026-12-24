using OcFleet.Core;

namespace OcFleet.Tests;

// Test kind: state-based unit test; the git repository is a real boundary and is created hermetically.
public sealed class FleetInitializerGlossaryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"fleet-init-glossary-{Guid.NewGuid():N}");

    public FleetInitializerGlossaryTests()
    {
        Directory.CreateDirectory(_root);
        GitRunner.Ensure(_root, "init", "--initial-branch=main", "-q");
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void InitSeedsAnEmptyGlossary()
    {
        // Arrange
        var path = FleetRoot.GlossaryPath(_root);

        // Act
        _ = FleetInitializer.Initialize(_root, TestClocks.Real(), new SystemGitProbe(), TestFiles.FileSystem);

        // Assert
        Assert.True(File.Exists(path));
        Assert.Empty(new FleetGlossary(_root, TestClocks.Real(), TestFiles.FileSystem).List(includeArchived: true));
    }

    [Fact]
    public void ForcedReinitKeepsExistingTerms()
    {
        // Arrange
        _ = FleetInitializer.Initialize(_root, TestClocks.Real(), new SystemGitProbe(), TestFiles.FileSystem);
        var store = new FleetGlossary(_root, TestClocks.Real(), TestFiles.FileSystem);
        store.Add("Order", "A purchase");

        // Act
        _ = FleetInitializer.Initialize(_root, TestClocks.Real(), new SystemGitProbe(), TestFiles.FileSystem, force: true);

        // Assert
        Assert.Single(store.List());
    }
}
