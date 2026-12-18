using System.Reflection;
using BoardPrototype.Core;
using OcFleet.Core;

namespace BoardPrototype.Tests;

/// <summary>
/// CQRS and dependency-direction guardrails for the prototype's read-only
/// client boundary. They fail if the snapshot port gains a mutation, the read
/// adapter depends on anything except the query handler, or the owned core
/// starts referencing a UI framework.
/// </summary>
public sealed class BoardPrototypeArchitectureTests
{
    // Test kind: state-based unit/microtest.
    [Fact]
    public void SnapshotReadPortExposesOnlyTheReadOperation()
    {
        // Arrange
        var port = typeof(IBoardSnapshotReadPort);

        // Act
        var methods = port.GetMethods();
        var properties = port.GetProperties();

        // Assert
        var method = Assert.Single(methods);
        Assert.Equal("Read", method.Name);
        Assert.Empty(method.GetParameters());
        Assert.Equal(typeof(BoardSnapshot), method.ReturnType);
        Assert.Empty(properties);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void SnapshotReadAdapterDependsOnlyOnTheBoardQueryHandler()
    {
        // Arrange
        var adapter = typeof(BoardQuerySnapshotReadAdapter);

        // Act
        var constructor = Assert.Single(adapter.GetConstructors());
        var parameterTypes = constructor.GetParameters()
            .Select(parameter => parameter.ParameterType)
            .ToArray();

        // Assert
        Assert.Equal([typeof(BoardQueryHandler)], parameterTypes);
        Assert.Equal([typeof(IBoardSnapshotReadPort)], adapter.GetInterfaces());
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void BoardQueryHandlerDependsOnlyOnTheBoardReadPort()
    {
        // Arrange
        var handler = typeof(BoardQueryHandler);

        // Act
        var constructor = Assert.Single(handler.GetConstructors());
        var parameterTypes = constructor.GetParameters()
            .Select(parameter => parameter.ParameterType)
            .ToArray();

        // Assert
        Assert.Equal([typeof(IBoardReadPort)], parameterTypes);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void OwnedCoreAssemblyDoesNotReferenceUiFrameworks()
    {
        // Arrange
        var assembly = typeof(BoardSnapshot).Assembly;

        // Act
        var references = assembly.GetReferencedAssemblies()
            .Select(reference => reference.Name ?? string.Empty)
            .ToArray();

        // Assert
        Assert.DoesNotContain(references, name =>
            name.Contains("Avalonia", StringComparison.OrdinalIgnoreCase)
            || name.Contains("AwAUI", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Uno", StringComparison.OrdinalIgnoreCase));
    }
}
