namespace BoundarySkeleton.Tests;

/// <summary>
/// State-based microtest: one pure calculation, no collaborators. This is the
/// canonical Arrange-Act-Assert example in the fixture.
/// </summary>
public sealed class MoneyTests
{
    [Fact]
    public void ConvertToBaseRoundsToTwoDecimals()
    {
        // Arrange
        const decimal amount = 9.99m;
        const decimal rate = 1.25m;

        // Act
        var result = Money.ConvertToBase(amount, rate);

        // Assert
        Assert.Equal(12.49m, result);
    }

    [Fact]
    public void ConvertToBaseKeepsAnExactResult()
    {
        // Arrange
        const decimal amount = 4m;
        const decimal rate = 1m;

        // Act
        var result = Money.ConvertToBase(amount, rate);

        // Assert
        Assert.Equal(4m, result);
    }
}
