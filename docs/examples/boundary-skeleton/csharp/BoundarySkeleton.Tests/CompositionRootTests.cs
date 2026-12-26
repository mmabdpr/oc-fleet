namespace BoundarySkeleton.Tests;

/// <summary>
/// True external-boundary integration: the composition root must wire the real
/// file adapter, so this test writes a real rates file and reads it back through
/// the production adapter. It is one behavior and covers a filesystem boundary
/// that the port double cannot exercise.
/// </summary>
public sealed class CompositionRootTests : IDisposable
{
    private readonly string root = Path.Combine(
        Path.GetTempPath(),
        $"boundary-skeleton-{Guid.NewGuid():N}");

    public CompositionRootTests() => Directory.CreateDirectory(root);

    public void Dispose()
    {
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }

        GC.SuppressFinalize(this);
    }

    [Fact]
    public void WiresTheFileAdapterIntoTheConverter()
    {
        // Arrange
        var path = Path.Combine(root, "rates.json");
        File.WriteAllText(path, """{"USD":1.25}""");
        PriceConverter converter = CompositionRoot.Create(path);

        // Act
        var result = converter.ConvertToBase(4m, "USD");

        // Assert
        Assert.Equal(5m, result);
    }
}
