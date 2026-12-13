using BoundarySkeleton;

namespace BoundarySkeleton.Tests;

/// <summary>
/// Collaboration test: the subject is <see cref="PriceConverter"/> and the
/// double records the conversation the client has with its port.
/// </summary>
public sealed class PriceConverterTests
{
    [Fact]
    public void LooksUpTheCurrencyAndConvertsTheAmount()
    {
        // Arrange
        var rates = new RecordingExchangeRateSource(new Dictionary<string, decimal> { ["USD"] = 1.25m });
        var converter = new PriceConverter(rates);

        // Act
        var result = converter.ConvertToBase(9.99m, "USD");

        // Assert
        Assert.Equal(12.49m, result);
        Assert.Equal(["USD"], rates.RequestedCurrencies);
    }
}
