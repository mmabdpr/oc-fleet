using System.Reflection;
using BoardPrototype.Core;
using OcFleet.Core;

namespace BoardPrototype.Tests;

/// <summary>
/// CQRS and dependency-direction guardrails for the read-only board client
/// boundary. They fail if an owned port gains a write operation, a read
/// adapter depends on anything except the query handler, the client depends on
/// concrete stores, or the owned core starts referencing a UI framework.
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
    public void DetailReadPortExposesOnlyTheReadOperation()
    {
        // Arrange
        var port = typeof(IBoardTaskDetailReadPort);

        // Act
        var methods = port.GetMethods();
        var properties = port.GetProperties();

        // Assert
        var method = Assert.Single(methods);
        Assert.Equal("Read", method.Name);
        Assert.Equal([typeof(string)], method.GetParameters().Select(parameter => parameter.ParameterType));
        Assert.Equal(typeof(BoardTaskDetailSnapshot), method.ReturnType);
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
    public void DetailReadAdapterDependsOnlyOnTheBoardQueryHandler()
    {
        // Arrange
        var adapter = typeof(BoardQueryDetailReadAdapter);

        // Act
        var constructor = Assert.Single(adapter.GetConstructors());
        var parameterTypes = constructor.GetParameters()
            .Select(parameter => parameter.ParameterType)
            .ToArray();

        // Assert
        Assert.Equal([typeof(BoardQueryHandler)], parameterTypes);
        Assert.Equal([typeof(IBoardTaskDetailReadPort)], adapter.GetInterfaces());
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void BoardClientDependsOnlyOnOwnedReadPorts()
    {
        // Arrange
        var client = typeof(BoardClient);

        // Act
        var constructor = Assert.Single(client.GetConstructors());
        var parameterTypes = constructor.GetParameters()
            .Select(parameter => parameter.ParameterType)
            .ToArray();

        // Assert
        Assert.Equal(
            [typeof(IBoardSnapshotReadPort), typeof(IBoardTaskDetailReadPort)],
            parameterTypes);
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
    public void BoardHostControllerDependsOnlyOnOwnedPortsAndClient()
    {
        // Arrange
        var controller = typeof(BoardHostController);

        // Act
        var constructor = Assert.Single(controller.GetConstructors());
        var parameterTypes = constructor.GetParameters()
            .Select(parameter => parameter.ParameterType)
            .ToArray();

        // Assert
        Assert.Equal(
            [
                typeof(BoardClient),
                typeof(BoardView),
                typeof(BoardHostOptions),
                typeof(IBoardHostSurface),
                typeof(IBoardHostScheduler),
                typeof(IBoardHostEnvironment),
                typeof(IBoardHostDiagnostics),
            ],
            parameterTypes);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void BoardFileReadGuardsWrapOnlyTheOwnedReadPorts()
    {
        // Arrange
        var snapshotGuard = typeof(BoardFileSnapshotReadGuard);
        var detailGuard = typeof(BoardFileDetailReadGuard);

        // Act
        var snapshotParameters = Assert.Single(snapshotGuard.GetConstructors())
            .GetParameters()
            .Select(parameter => parameter.ParameterType)
            .ToArray();
        var detailParameters = Assert.Single(detailGuard.GetConstructors())
            .GetParameters()
            .Select(parameter => parameter.ParameterType)
            .ToArray();

        // Assert
        Assert.Equal([typeof(IBoardSnapshotReadPort), typeof(string)], snapshotParameters);
        Assert.Equal([typeof(IBoardTaskDetailReadPort), typeof(string)], detailParameters);
        Assert.Equal([typeof(IBoardSnapshotReadPort)], snapshotGuard.GetInterfaces());
        Assert.Equal([typeof(IBoardTaskDetailReadPort)], detailGuard.GetInterfaces());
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
