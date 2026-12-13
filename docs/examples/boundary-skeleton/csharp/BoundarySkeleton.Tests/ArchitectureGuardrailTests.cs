using System.Reflection;

namespace BoundarySkeleton.Tests;

/// <summary>
/// State-based tests over the guard. The reference wiring passes and each
/// deliberate negative control is rejected, so the guard cannot be weakened
/// without a failure.
/// </summary>
public sealed class ArchitectureGuardrailTests
{
    // Limitation: the unowned-double guard scans only this list, so a double
    // added to another test file is not detected until it is registered here.
    private static readonly Type[] ReferenceDoubles =
        [typeof(FakeExchangeRateSource), typeof(RecordingExchangeRateSource)];

    [Fact]
    public void ReferenceProductionTypesHaveNoStaticMutableState()
    {
        // Arrange
        var productionTypes = typeof(PriceConverter).Assembly.GetTypes();

        // Act
        var violations = ArchitectureGuardrail.StaticMutableViolations(productionTypes);

        // Assert
        Assert.Empty(violations);
    }

    [Fact]
    public void ReferenceDoublesWrapOwnedPorts()
    {
        // Arrange
        // The catalog lists every double the fixture ships.

        // Act
        var violations = ArchitectureGuardrail.UnownedMockViolations(ReferenceDoubles);

        // Assert
        Assert.Empty(violations);
    }

    [Fact]
    public void UnownedTypeDoubleIsRejected()
    {
        // Arrange
        var doubles = new[] { typeof(UnownedTypeDouble) };

        // Act
        var violations = ArchitectureGuardrail.UnownedMockViolations(doubles);

        // Assert
        var violation = Assert.Single(violations);
        Assert.Contains("ICloneable", violation, StringComparison.Ordinal);
    }

    [Fact]
    public void SingletonProbeIsRejected()
    {
        // Arrange
        var types = new[] { typeof(SingletonProbe) };

        // Act
        var violations = ArchitectureGuardrail.StaticMutableViolations(types);

        // Assert
        var violation = Assert.Single(violations);
        Assert.Contains("Instance", violation, StringComparison.Ordinal);
    }

    [Fact]
    public void StaticMutableFieldIsRejectedAndConstantsAndReadOnlyFieldsAreNot()
    {
        // Arrange
        var types = new[] { typeof(StaticStateProbe) };

        // Act
        var violations = ArchitectureGuardrail.StaticMutableViolations(types);

        // Assert
        var violation = Assert.Single(violations);
        Assert.Contains("Mutable", violation, StringComparison.Ordinal);
    }
}
