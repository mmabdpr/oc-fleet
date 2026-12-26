using CqrsSkeleton;

namespace CqrsSkeleton.Tests;

/// <summary>
/// State-based unit tests over the handler wiring. The reference types pass and
/// the deliberate probes fail, so the guard cannot be weakened without a failure.
/// </summary>
public sealed class ArchitectureGuardrailTests
{
    [Fact]
    public void ReferenceQueryHandlerDependsOnlyOnReadPort()
    {
        // Arrange
        Type handler = typeof(ListOrdersHandler);

        // Act
        IReadOnlyList<string> violations = ArchitectureGuardrail.QueryHandlerViolations(handler);

        // Assert
        Assert.Empty(violations);
    }

    [Fact]
    public void QueryHandlerThatDependsOnWritePortIsRejected()
    {
        // Arrange
        Type handler = typeof(QueryHandlerDependingOnWriteStore);

        // Act
        IReadOnlyList<string> violations = ArchitectureGuardrail.QueryHandlerViolations(handler);

        // Assert
        var violation = Assert.Single(violations);
        Assert.Contains("IOrderWriteStore", violation, StringComparison.Ordinal);
    }

    [Fact]
    public void ReferenceCommandHandlerDependsOnWritePort()
    {
        // Arrange
        Type handler = typeof(PlaceOrderHandler);

        // Act
        IReadOnlyList<string> violations = ArchitectureGuardrail.CommandHandlerViolations(handler);

        // Assert
        Assert.Empty(violations);
    }

    [Fact]
    public void CommandHandlerWithoutWritePortIsRejected()
    {
        // Arrange
        Type handler = typeof(CommandHandlerWithoutWriteStore);

        // Act
        IReadOnlyList<string> violations = ArchitectureGuardrail.CommandHandlerViolations(handler);

        // Assert
        Assert.Contains(violations, violation =>
            violation.Contains("has no write port dependency", StringComparison.Ordinal));
        Assert.Contains(violations, violation =>
            violation.Contains("IOrderReadStore", StringComparison.Ordinal));
    }
}
