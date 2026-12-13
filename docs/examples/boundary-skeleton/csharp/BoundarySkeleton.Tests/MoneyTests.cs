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

    public static TheoryData<decimal, decimal> MidpointCases =>
        new() { { 0.125m, 0.13m }, { -0.125m, -0.13m } };

    [Theory]
    [MemberData(nameof(MidpointCases))]
    public void ConvertToBaseRoundsMidpointsAwayFromZero(decimal amount, decimal expected)
    {
        // Arrange
        const decimal rate = 1m;

        // Act
        var result = Money.ConvertToBase(amount, rate);

        // Assert
        Assert.Equal(expected, result);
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
