using System.Text.Json;

namespace BoundarySkeleton.Tests;

/// <summary>
/// Contract suite: the semantic behavior every <see cref="IExchangeRateSource"/>
/// implementation must honor. The fake and the real file adapter both run it.
/// </summary>
public abstract class ExchangeRateSourceContract : IDisposable
{
    private readonly string root = Path.Combine(
        Path.GetTempPath(),
        $"boundary-skeleton-{Guid.NewGuid():N}");

    protected ExchangeRateSourceContract() => Directory.CreateDirectory(root);

    protected string Root => root;

    protected abstract IExchangeRateSource ArrangeSource(IReadOnlyDictionary<string, decimal>? rates);

    public void Dispose()
    {
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ReturnsTheRateForAKnownCurrency()
    {
        // Arrange
        var source = ArrangeSource(new Dictionary<string, decimal> { ["USD"] = 1.25m });

        // Act
        var rate = source.RateFor("USD");

        // Assert
        Assert.Equal(1.25m, rate);
    }

    [Fact]
    public void RejectsACurrencyWithNoRate()
    {
        // Arrange
        var source = ArrangeSource(new Dictionary<string, decimal> { ["USD"] = 1.25m });

        // Act
        var exception = Record.Exception(() => source.RateFor("EUR"));

        // Assert
        var thrown = Assert.IsType<KeyNotFoundException>(exception);
        Assert.Contains("EUR", thrown.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RejectsAMissingRateTable()
    {
        // Arrange
        var source = ArrangeSource(null);

        // Act
        var exception = Record.Exception(() => source.RateFor("USD"));

        // Assert
        var thrown = Assert.IsType<InvalidDataException>(exception);
        Assert.Contains("no rate table", thrown.Message, StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>Runs the contract against the owned fake used by collaboration tests.</summary>
public sealed class FakeExchangeRateSourceContract : ExchangeRateSourceContract
{
    protected override IExchangeRateSource ArrangeSource(IReadOnlyDictionary<string, decimal>? rates) =>
        new FakeExchangeRateSource(rates);
}

/// <summary>
/// Runs the contract suite against the real file adapter. This remains a
/// contract test: it proves the adapter honors the port's semantics. The
/// composition-root wiring is covered separately by
/// <see cref="CompositionRootTests"/>, the one true external-boundary case.
/// </summary>
public sealed class FileExchangeRateSourceContract : ExchangeRateSourceContract
{
    protected override IExchangeRateSource ArrangeSource(IReadOnlyDictionary<string, decimal>? rates)
    {
        var path = Path.Combine(Root, $"{Guid.NewGuid():N}.json");
        File.WriteAllText(path, rates is null ? "null" : JsonSerializer.Serialize(rates));
        return new FileExchangeRateSource(path);
    }
}
