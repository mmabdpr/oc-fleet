using System.Reflection;
using System.Runtime.CompilerServices;
using OcFleet.Core;
using CliTaskCommandPort = OcFleet.Cli.IBoardTaskCommandPort;
using EngineTaskCommandPort = OcFleet.Engine.IBoardTaskCommandPort;

namespace OcFleet.Tests;

/// <summary>
/// CQRS architecture guardrail. The guard enforces the dependency direction that
/// the board, delivery, sync, CLI, and engine slices established:
///
/// - a query handler may depend only on query ports, so it cannot reach a write
///   port, a command handler, or a concrete read/write store;
/// - a command handler must depend on at least one command port and may add only
///   command ports or coordination ports, so it cannot bypass its write port
///   through a read port or a concrete store;
/// - the handler set is pinned to the handlers the composition roots wire, so a
///   new handler cannot be added without being classified here;
/// - every catalog port is implemented by production code, so the catalog
///   cannot drift into a list of dead types.
///
/// The rule is behavior-based: it inspects the constructor dependency graph of
/// the actual production types, and the deliberate probe types at the bottom of
/// this file run through the same rule functions to prove that a query-to-write
/// dependency and a command bypass both fail. Naming is used only to label the
/// violation message; it is not the check.
///
/// The catalog is intentionally narrow and explicit. Adding a handler or a port
/// is a design decision that must be reflected here and in docs/CQRS.md; the
/// guard does not guess the role of an unknown dependency.
/// </summary>
public sealed class ArchitectureGuardrailTests
{
    private static readonly Assembly[] ProductionAssemblies =
    [
        typeof(FleetBoard).Assembly,
        Assembly.Load("fleetctl"),
        Assembly.Load("fleetd"),
        Assembly.Load("oc-fleet-engine"),
    ];

    private static readonly string[] ExcludedTypePrefixes =
    [
        "Coverlet.Core.Instrumentation",
        "OcFleet.Core.CompiledModels",
    ];

    // Read-side ports. Query handlers may depend on these and nothing else.
    private static readonly Type[] QueryPorts =
    [
        typeof(IBoardReadPort),
        typeof(IDeliveryReadPort),
        typeof(ISyncQueryStore),
        typeof(ISyncReaderFactory),
        typeof(ISyncBoardReader),
        typeof(OcFleet.Cli.IBoardMetricsReadPort),
        typeof(OcFleet.Engine.IBoardDetailReadPort),
    ];

    // Write-side ports. A command handler must depend on at least one of these.
    private static readonly Type[] CommandPorts =
    [
        typeof(IBoardWritePort),
        typeof(IDeliveryWritePort),
        typeof(IDeliveryCommandPort),
        typeof(CliTaskCommandPort),
        typeof(EngineTaskCommandPort),
        typeof(ISyncCommandStore),
        typeof(ISyncWriterFactory),
        typeof(ISyncBoardWriter),
    ];

    // Non-store ports a command handler may use to coordinate: the clock and the
    // cross-process lock. They neither read a read model nor expose a write path.
    private static readonly Type[] CoordinationPorts =
    [
        typeof(ISyncClock),
        typeof(ISyncLock),
    ];

    // Pinned to the composition-root wiring. Discovery below compares this set
    // against every production type whose constructor takes a catalog port.
    private static readonly Type[] QueryHandlers =
    [
        typeof(BoardQueryHandler),
        typeof(DeliveryQueryHandler),
        typeof(SyncQueryHandler),
        typeof(OcFleet.Cli.BoardMetricsQueryHandler),
        typeof(OcFleet.Engine.BoardDetailQueryHandler),
    ];

    private static readonly Type[] CommandHandlers =
    [
        typeof(BoardCommandHandler),
        typeof(DeliveryStateCommandHandler),
        typeof(DeliveryCommandHandler),
        typeof(SyncCommandHandler),
        typeof(OcFleet.Cli.BoardTaskCommandHandler),
        typeof(OcFleet.Engine.BoardTaskCommandHandler),
    ];

    // Boundary kind (R-0003): state-based unit test. It reads the production
    // dependency graph through reflection; no collaborator is involved.
    [Fact]
    public void QueryHandlersDependOnlyOnQueryPorts()
    {
        // Arrange
        var handlers = QueryHandlers;

        // Act
        var violations = handlers
            .SelectMany(QueryHandlerViolations)
            .ToArray();

        // Assert
        Assert.Empty(violations);
    }

    // Boundary kind (R-0003): state-based unit test.
    [Fact]
    public void CommandHandlersDependOnCommandPortsAndCoordinationPorts()
    {
        // Arrange
        var handlers = CommandHandlers;

        // Act
        var violations = handlers
            .SelectMany(CommandHandlerViolations)
            .ToArray();

        // Assert
        Assert.Empty(violations);
    }

    // Boundary kind (R-0003): state-based unit test. The pinned set is the
    // review gate for new handlers; dependency inspection is the rule.
    [Fact]
    public void CqrsHandlerSetIsPinnedToTheCompositionRootWiring()
    {
        // Arrange
        var expected = QueryHandlers
            .Concat(CommandHandlers)
            .Select(type => type.FullName)
            .Order(StringComparer.Ordinal)
            .ToArray();

        // Act
        var discovered = ProductionTypes()
            .Where(type => ConstructorDependencies(type)
                .Any(dependency => QueryPorts.Contains(dependency) || CommandPorts.Contains(dependency)))
            .Select(type => type.FullName)
            .Order(StringComparer.Ordinal)
            .ToArray();

        // Assert
        Assert.Equal(expected, discovered);
    }

    // Boundary kind (R-0003): state-based unit test.
    [Fact]
    public void EveryCatalogPortIsImplementedByProductionCode()
    {
        // Arrange
        var ports = QueryPorts
            .Concat(CommandPorts)
            .Concat(CoordinationPorts)
            .ToArray();
        var productionTypes = ProductionTypes().ToArray();

        // Act
        var unimplemented = ports
            .Where(port => !productionTypes.Any(type => port.IsAssignableFrom(type)))
            .Select(port => port.Name)
            .ToArray();

        // Assert
        Assert.Empty(unimplemented);
    }

    // Boundary kind (R-0003): state-based unit test. The deliberate probe runs
    // through the same rule that guards production, so it proves the guard
    // fails on a query-to-write dependency.
    [Fact]
    public void GuardrailRejectsAQueryHandlerThatDependsOnAWritePort()
    {
        // Arrange
        var probe = typeof(DeliberateQueryWithWritePort);

        // Act
        var violations = QueryHandlerViolations(probe);

        // Assert
        Assert.Equal(
            ["DeliberateQueryWithWritePort query handler depends on IBoardWritePort, which is not a query port"],
            violations);
    }

    // Boundary kind (R-0003): state-based unit test. The deliberate probe runs
    // through the same rule that guards production, so it proves the guard
    // fails on a command handler that bypasses its write port.
    [Fact]
    public void GuardrailRejectsACommandHandlerThatBypassesItsWritePort()
    {
        // Arrange
        var probe = typeof(DeliberateCommandWithConcreteStore);

        // Act
        var violations = CommandHandlerViolations(probe);

        // Assert
        Assert.Equal(
            [
                "DeliberateCommandWithConcreteStore command handler has no command port dependency",
                "DeliberateCommandWithConcreteStore command handler depends on FleetBoard, " +
                "which is not a command or coordination port",
            ],
            violations);
    }

    // Boundary kind (R-0003): state-based unit test. Negative control: a narrow
    // read port must not be flagged as a write dependency.
    [Fact]
    public void GuardrailAcceptsAQueryHandlerThatDependsOnAReadPort()
    {
        // Arrange
        var probe = typeof(DeliberateQueryWithReadPort);

        // Act
        var violations = QueryHandlerViolations(probe);

        // Assert
        Assert.Empty(violations);
    }

    // Boundary kind (R-0003): state-based unit test. Negative control: a narrow
    // write port is the shape the command rule requires.
    [Fact]
    public void GuardrailAcceptsACommandHandlerThatDependsOnAWritePort()
    {
        // Arrange
        var probe = typeof(DeliberateCommandWithWritePort);

        // Act
        var violations = CommandHandlerViolations(probe);

        // Assert
        Assert.Empty(violations);
    }

    private static string[] QueryHandlerViolations(Type handler)
    {
        return ConstructorDependencies(handler)
            .Where(dependency => !QueryPorts.Contains(dependency))
            .Select(dependency =>
                $"{handler.Name} query handler depends on {dependency.Name}, which is not a query port")
            .ToArray();
    }

    private static string[] CommandHandlerViolations(Type handler)
    {
        var dependencies = ConstructorDependencies(handler);
        var violations = dependencies
            .Where(dependency => !CommandPorts.Contains(dependency) && !CoordinationPorts.Contains(dependency))
            .Select(dependency =>
                $"{handler.Name} command handler depends on {dependency.Name}, " +
                "which is not a command or coordination port")
            .ToList();

        if (!dependencies.Any(CommandPorts.Contains))
        {
            violations.Insert(
                0,
                $"{handler.Name} command handler has no command port dependency");
        }

        return violations.ToArray();
    }

    private static Type[] ConstructorDependencies(Type type)
    {
        return type
            .GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            .SelectMany(constructor => constructor.GetParameters())
            .Select(parameter => parameter.ParameterType)
            .Distinct()
            .ToArray();
    }

    private static IEnumerable<Type> ProductionTypes()
    {
        return ProductionAssemblies
            .SelectMany(assembly => assembly.GetTypes())
            .Where(type => !type.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false))
            .Where(type => type.FullName is null ||
                !ExcludedTypePrefixes.Any(prefix =>
                    type.FullName.StartsWith(prefix, StringComparison.Ordinal)));
    }

    private sealed class DeliberateQueryWithWritePort(IBoardWritePort write)
    {
        public FleetTask Add(AddTaskRequest request) => write.AddTask(request);
    }

    private sealed class DeliberateQueryWithReadPort(IBoardReadPort read)
    {
        public BoardStatusReadModel Status() => new(read.ReadStatus());
    }

    private sealed class DeliberateCommandWithWritePort(IBoardWritePort write)
    {
        public FleetTask Add(AddTaskRequest request) => write.AddTask(request);
    }

    private sealed class DeliberateCommandWithConcreteStore(FleetBoard board)
    {
        public FleetTask Add(AddTaskRequest request) => board.AddTask(request);
    }
}
