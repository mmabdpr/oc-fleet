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
        Type[] productionTypes = typeof(PriceConverter).Assembly.GetTypes();

        // Act
        IReadOnlyList<string> violations = ArchitectureGuardrail.StaticMutableViolations(productionTypes);

        // Assert
        Assert.Empty(violations);
    }

    [Fact]
    public void ReferenceDoublesWrapOwnedPorts()
    {
        // Arrange
        // The catalog lists every double the fixture ships.

        // Act
        IReadOnlyList<string> violations = ArchitectureGuardrail.UnownedMockViolations(ReferenceDoubles);

        // Assert
        Assert.Empty(violations);
    }

    [Fact]
    public void UnownedTypeDoubleIsRejected()
    {
        // Arrange
        Type[] doubles = new[] { typeof(UnownedTypeDouble) };

        // Act
        IReadOnlyList<string> violations = ArchitectureGuardrail.UnownedMockViolations(doubles);

        // Assert
        var violation = Assert.Single(violations);
        Assert.Contains("ICloneable", violation, StringComparison.Ordinal);
    }

    [Fact]
    public void SingletonProbeIsRejected()
    {
        // Arrange
        Type[] types = new[] { typeof(SingletonProbe) };

        // Act
        IReadOnlyList<string> violations = ArchitectureGuardrail.StaticMutableViolations(types);

        // Assert
        var violation = Assert.Single(violations);
        Assert.Contains("Instance", violation, StringComparison.Ordinal);
    }

    [Fact]
    public void SingletonProbeConstructsItsStaticInstance()
    {
        // Arrange
        // The static property owns the instance behind a private constructor.

        // Act
        SingletonProbe instance = SingletonProbe.Instance;

        // Assert
        Assert.IsType<SingletonProbe>(instance);
    }

    [Fact]
    public void StaticMutableFieldIsRejectedAndConstantsAndReadOnlyFieldsAreNot()
    {
        // Arrange
        Type[] types = new[] { typeof(StaticStateProbe) };

        // Act
        IReadOnlyList<string> violations = ArchitectureGuardrail.StaticMutableViolations(types);

        // Assert
        var violation = Assert.Single(violations);
        Assert.Contains("Mutable", violation, StringComparison.Ordinal);
    }
}
