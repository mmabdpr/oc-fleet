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
        Type port = typeof(IBoardSnapshotReadPort);

        // Act
        MethodInfo[] methods = port.GetMethods();
        PropertyInfo[] properties = port.GetProperties();

        // Assert
        MethodInfo method = Assert.Single(methods);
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
        Type port = typeof(IBoardTaskDetailReadPort);

        // Act
        MethodInfo[] methods = port.GetMethods();
        PropertyInfo[] properties = port.GetProperties();

        // Assert
        MethodInfo method = Assert.Single(methods);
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
        Type adapter = typeof(BoardQuerySnapshotReadAdapter);

        // Act
        ConstructorInfo constructor = Assert.Single(adapter.GetConstructors());
        Type[] parameterTypes = constructor.GetParameters()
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
        Type adapter = typeof(BoardQueryDetailReadAdapter);

        // Act
        ConstructorInfo constructor = Assert.Single(adapter.GetConstructors());
        Type[] parameterTypes = constructor.GetParameters()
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
        Type client = typeof(BoardClient);

        // Act
        ConstructorInfo constructor = Assert.Single(client.GetConstructors());
        Type[] parameterTypes = constructor.GetParameters()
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
        Type handler = typeof(BoardQueryHandler);

        // Act
        ConstructorInfo constructor = Assert.Single(handler.GetConstructors());
        Type[] parameterTypes = constructor.GetParameters()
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
        Type controller = typeof(BoardHostController);

        // Act
        ConstructorInfo constructor = Assert.Single(controller.GetConstructors());
        Type[] parameterTypes = constructor.GetParameters()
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
        Type snapshotGuard = typeof(BoardFileSnapshotReadGuard);
        Type detailGuard = typeof(BoardFileDetailReadGuard);

        // Act
        Type[] snapshotParameters = Assert.Single(snapshotGuard.GetConstructors())
            .GetParameters()
            .Select(parameter => parameter.ParameterType)
            .ToArray();
        Type[] detailParameters = Assert.Single(detailGuard.GetConstructors())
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
        Assembly assembly = typeof(BoardSnapshot).Assembly;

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
