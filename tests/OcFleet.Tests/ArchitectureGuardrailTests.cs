using System.Reflection;
using OcFleet.Core;
using OcFleet.Core.Logging;
using OcFleet.Diagnostics;
using CliTaskCommandPort = OcFleet.Cli.IBoardTaskCommandPort;
using EngineTaskCommandPort = OcFleet.Engine.IBoardTaskCommandPort;

namespace OcFleet.Tests;

/// <summary>
/// CQRS architecture guardrail. The guard enforces the dependency direction
/// across the board, delivery, sync, CLI, and engine components:
///
/// - a query handler may depend only on query ports, so it cannot reach a write
///   port, a command handler, or a concrete read/write store;
/// - a command handler must depend on at least one command port and may add only
///   command ports or coordination ports, so it cannot bypass its write port
///   through a read port or a concrete store;
/// - the handler set and the coordination-port consumers are pinned to the
///   composition-root wiring: a production type is guardrail-relevant when its
///   name declares a handler role or when its constructor takes a query or
///   command port, so a new type with either shape cannot be added without
///   being classified here;
/// - a pinned coordination-port consumer may not depend on a query or command
///   port, so pinning it cannot become a loophole around the handler rules;
/// - every catalog port is implemented by a concrete production type, so the
///   catalog cannot drift into a list of dead types.
///
/// The rule is behavior-based: it inspects the constructor dependency graph of
/// the actual production types, and the deliberate probe types at the bottom of
/// this file run through the same rule functions to prove that a query-to-write
/// dependency, a command bypass, a coordination consumer that reaches a command
/// port, an unimplemented catalog port, and an unclassified handler shape all
/// fail. Naming is used only to label the violation message and to recognize a
/// handler role; it is not the dependency check.
///
/// The catalog is intentionally narrow and explicit. The clock is an ambient
/// dependency allowed for command handlers, not a coordination port: every
/// service that stamps a row takes it, so cataloging it would turn ordinary
/// clock injection into a guardrail-relevant shape. Adding a handler or a port
/// is a design decision that must be reflected here and in docs/CQRS.md; the
/// guard does not guess the role of an unknown dependency.
/// </summary>
public sealed class ArchitectureGuardrailTests
{
    // Read-side ports. Query handlers may depend on these and nothing else.
    private static readonly Type[] QueryPorts =
    [
        typeof(IBoardReadPort),
        typeof(IDeliveryReadPort),
        typeof(ISyncQueryStore),
        typeof(ISyncReaderFactory),
        typeof(ISyncBoardReader),
        typeof(ILogQuery),
        typeof(OcFleet.Cli.IBoardMetricsReadPort),
        typeof(OcFleet.Engine.IBoardDetailReadPort),
    ];

    // Owned logging ports. They are command-side: a query handler or read model
    // may not depend on them, and a logging producer may not reach the board,
    // a query, or a concrete store through them.
    private static readonly Type[] LoggingPorts =
    [
        typeof(ILogWrite),
        typeof(ILogSink),
        typeof(ILogQueue),
        typeof(ILogRedactor),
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

    // Non-store ports a command handler may use to coordinate: the cross-process
    // lock. The clock is an ambient dependency, not a coordination port: every
    // service that stamps a row takes it, so it is allowed for command handlers
    // without becoming a guardrail-relevant catalog port.
    private static readonly Type[] CoordinationPorts =
    [
        typeof(ISyncLock),
    ];

    private static readonly Type[] AmbientPorts =
    [
        typeof(IClock),
    ];

    // ILogTimeSource is an owned ambient port used only by the retry budget;
    // the pipeline may not reach a real clock or timer through any other type.
    private static readonly Type[] LoggingProducerDependencies =
    [
        .. LoggingPorts,
        typeof(ILogTimeSource),
        typeof(LogCatalog),
        typeof(LogPipelineOptions),
        .. AmbientPorts,
    ];

    private static readonly Type[] CatalogPorts =
    [
        // ILogQuery is deliberately absent: the read port is declared here so
        // handlers and probes cannot depend on a write path through it, but a
        // concrete query implementation arrives with the persistent collector
        // slice. Adding it now would make the implementation-completeness gate
        // fail for a port that is intentionally declared without an adapter.
        .. QueryPorts.Where(port => port != typeof(ILogQuery)),
        .. CommandPorts,
        .. LoggingPorts,
        .. CoordinationPorts,
    ];

    // Owned concrete logging producers pinned to the composition roots. A new
    // producer cannot appear without being classified and dependency-checked.
    private static readonly Type[] LoggingProducers =
    [
        typeof(LogPipeline),
        typeof(NullLogSink),
    ];

    // Pinned to the composition-root wiring. Discovery below compares this set
    // against every production type whose constructor takes a catalog port or
    // whose name declares a handler role.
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

    // Non-handler production types that take a coordination port. They are
    // classified here instead of being left invisible to the pinned set: the
    // sync facade owns the lock handshake. They may take coordination ports,
    // never query or command ports.
    private static readonly Type[] CoordinationConsumers =
    [
        typeof(FleetSyncService),
    ];

    // Test kind: state-based unit test. It reads the production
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

    // Test kind: state-based unit test.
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

    // Test kind: state-based unit test. Pinning a coordination
    // consumer must not become a loophole around the handler rules.
    [Fact]
    public void CoordinationConsumersDoNotDependOnQueryOrCommandPorts()
    {
        // Arrange
        var consumers = CoordinationConsumers;

        // Act
        var violations = consumers
            .SelectMany(CoordinationConsumerViolations)
            .ToArray();

        // Assert
        Assert.Empty(violations);
    }

    // Test kind: state-based unit test. The pinned logging producers must stay
    // on owned logging ports, the catalog, options, and the ambient clock.
    [Fact]
    public void LoggingProducersDependOnlyOnOwnedLoggingPorts()
    {
        // Arrange
        var producers = LoggingProducers;

        // Act
        var violations = producers
            .SelectMany(LoggingProducerViolations)
            .ToArray();

        // Assert
        Assert.Empty(violations);
    }

    // Test kind: state-based unit test. The deliberate probe runs through the
    // same rule, proving a producer cannot reach the board write path.
    [Fact]
    public void GuardrailRejectsALoggingProducerThatDependsOnABoardPort()
    {
        // Arrange
        var probe = typeof(DeliberateLoggingProducerWithBoardPort);

        // Act
        var violations = LoggingProducerViolations(probe);

        // Assert
        Assert.Equal(
            [
                "DeliberateLoggingProducerWithBoardPort logging producer depends on " +
                "IBoardWritePort, which is not an owned logging port",
            ],
            violations);
    }

    // Test kind: state-based unit test. A logging producer must not depend on
    // the read side either.
    [Fact]
    public void GuardrailRejectsALoggingProducerThatDependsOnAQueryPort()
    {
        // Arrange
        var probe = typeof(DeliberateLoggingProducerWithQueryPort);

        // Act
        var violations = LoggingProducerViolations(probe);

        // Assert
        Assert.Equal(
            [
                "DeliberateLoggingProducerWithQueryPort logging producer depends on " +
                "ILogQuery, which is not an owned logging port",
            ],
            violations);
    }

    // Test kind: state-based unit test. Negative control: a producer over owned
    // logging ports is accepted.
    [Fact]
    public void GuardrailAcceptsAnOwnedLoggingProducer()
    {
        // Arrange
        var probe = typeof(DeliberateLoggingProducerWithWritePort);

        // Act
        var violations = LoggingProducerViolations(probe);

        // Assert
        Assert.Empty(violations);
    }

    // Test kind: state-based unit test. Logging write ports are command-side,
    // so a query handler may not depend on them.
    [Fact]
    public void GuardrailRejectsAQueryHandlerThatDependsOnALoggingWritePort()
    {
        // Arrange
        var probe = typeof(DeliberateQueryWithLogWritePort);

        // Act
        var violations = QueryHandlerViolations(probe);

        // Assert
        Assert.Equal(
            ["DeliberateQueryWithLogWritePort query handler depends on ILogWrite, which is not a query port"],
            violations);
    }

    // Test kind: state-based unit test. The deliberate probe runs
    // through the same rule that guards production, so it proves the guard
    // fails on a pinned coordination consumer that reaches a command port.
    [Fact]
    public void GuardrailRejectsACoordinationConsumerThatDependsOnACommandPort()
    {
        // Arrange
        var probe = typeof(DeliberateCoordinationConsumerWithCommandPort);

        // Act
        var violations = CoordinationConsumerViolations(probe);

        // Assert
        Assert.Equal(
            [
                "DeliberateCoordinationConsumerWithCommandPort coordination consumer depends on " +
                "IBoardWritePort, which is a query or command port",
            ],
            violations);
    }

    // Test kind: state-based unit test. The pinned set is the
    // review gate for new handlers; dependency inspection is the rule.
    [Fact]
    public void CqrsHandlerPortConsumerAndProducerSetIsPinnedToTheCompositionRoots()
    {
        // Arrange
        var expected = QueryHandlers
            .Concat(CommandHandlers)
            .Concat(CoordinationConsumers)
            .Concat(LoggingProducers)
            .Select(type => type.FullName)
            .Order(StringComparer.Ordinal)
            .ToArray();

        // Act
        var discovered = ProductionCode.Types()
            .Where(IsGuardrailRelevant)
            .Select(type => type.FullName)
            .Order(StringComparer.Ordinal)
            .ToArray();

        // Assert
        Assert.Equal(expected, discovered);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void EveryCatalogPortIsImplementedByConcreteProductionCode()
    {
        // Arrange
        var ports = CatalogPorts;
        var productionTypes = ProductionCode.Types().ToArray();

        // Act
        var unimplemented = UnimplementedPorts(ports, productionTypes);

        // Assert
        Assert.Empty(unimplemented);
    }

    // Test kind: state-based unit test. The deliberate probe runs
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

    // Test kind: state-based unit test. The deliberate probe runs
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

    // Test kind: state-based unit test. Negative control: a narrow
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

    // Test kind: state-based unit test. Negative control: a narrow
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

    // Test kind: state-based unit test. A command handler may emit through the
    // narrow ILogWrite port; command handlers are part of the write path and
    // the logging pipeline is a separate sink behind that port.
    [Fact]
    public void GuardrailAcceptsACommandHandlerThatEmitsThroughTheLogWritePort()
    {
        // Arrange
        var probe = typeof(DeliberateCommandWithWritePortAndLogWrite);

        // Act
        var violations = CommandHandlerViolations(probe);

        // Assert
        Assert.Empty(violations);
    }

    // Test kind: state-based unit test. Mutation-style probe: the collector
    // ports stay owner-only; a command handler must not take the sink or queue.
    [Theory]
    [InlineData(typeof(DeliberateCommandWithLogSink), "ILogSink")]
    [InlineData(typeof(DeliberateCommandWithLogQueue), "ILogQueue")]
    public void GuardrailRejectsACommandHandlerThatDependsOnACollectorPort(
        Type probe,
        string port)
    {
        // Arrange
        var handler = probe;

        // Act
        var violations = CommandHandlerViolations(handler);

        // Assert
        Assert.Contains(
            $"{probe.Name} command handler depends on {port}, which is a collector-only logging port",
            violations);
        Assert.DoesNotContain(
            $"{probe.Name} command handler depends on {port}, " +
            "which is not a command or coordination port",
            violations);
    }

    // Test kind: state-based unit test. Mutation-style probe: the
    // port itself is not a concrete implementer, so a catalog entry with no
    // implementer must be reported instead of passing through
    // Type.IsAssignableFrom.
    [Fact]
    public void GuardrailRejectsACatalogPortWithNoConcreteImplementer()
    {
        // Arrange
        var port = typeof(IDeliberateUnimplementedPort);
        var candidates = new[] { port };

        // Act
        var unimplemented = UnimplementedPorts([port], candidates);

        // Assert
        Assert.Equal([port.Name], unimplemented);
    }

    // Test kind: state-based unit test. Mutation-style probe: a
    // handler-shaped type whose constructor takes a concrete store instead of a
    // catalog port must still be discovered and reported as unclassified.
    [Fact]
    public void GuardrailRejectsAnUnclassifiedHandlerShape()
    {
        // Arrange
        var probe = typeof(DeliberateUndiscoveredCommandHandler);

        // Act
        var unclassified = UnclassifiedGuardrailTypes([probe]);

        // Assert
        Assert.Equal([probe.FullName!], unclassified);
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
        var collectorOnly = new[] { typeof(ILogSink), typeof(ILogQueue) };
        var violations = dependencies
            .Where(collectorOnly.Contains)
            .Select(dependency =>
                $"{handler.Name} command handler depends on {dependency.Name}, " +
                "which is a collector-only logging port")
            .Concat(dependencies
                .Where(dependency => dependency == typeof(ILogRedactor))
                .Select(dependency =>
                    $"{handler.Name} command handler depends on {dependency.Name}, " +
                    "which is a logging producer dependency"))
            .Concat(dependencies
                .Where(dependency =>
                    !CommandPorts.Contains(dependency)
                    && !CoordinationPorts.Contains(dependency)
                    && !AmbientPorts.Contains(dependency)
                    && !LoggingPorts.Contains(dependency)
                    && dependency != typeof(ILogWrite))
                .Select(dependency =>
                    $"{handler.Name} command handler depends on {dependency.Name}, " +
                    "which is not a command or coordination port"))
            .ToList();

        if (!dependencies.Any(CommandPorts.Contains))
        {
            violations.Insert(
                0,
                $"{handler.Name} command handler has no command port dependency");
        }

        return violations.ToArray();
    }

    private static string[] CoordinationConsumerViolations(Type consumer)
    {
        return ConstructorDependencies(consumer)
            .Where(dependency => QueryPorts.Contains(dependency) || CommandPorts.Contains(dependency))
            .Select(dependency =>
                $"{consumer.Name} coordination consumer depends on {dependency.Name}, " +
                "which is a query or command port")
            .ToArray();
    }

    private static string[] LoggingProducerViolations(Type producer)
    {
        return ConstructorDependencies(producer)
            .Where(dependency => !LoggingProducerDependencies.Contains(dependency))
            .Select(dependency =>
                $"{producer.Name} logging producer depends on {dependency.Name}, " +
                "which is not an owned logging port")
            .ToArray();
    }

    private static string[] UnclassifiedGuardrailTypes(IEnumerable<Type> types)
    {
        var classified = QueryHandlers
            .Concat(CommandHandlers)
            .Concat(CoordinationConsumers)
            .Concat(LoggingProducers)
            .ToHashSet();

        return types
            .Where(IsGuardrailRelevant)
            .Where(type => !classified.Contains(type))
            .Select(type => type.FullName ?? type.Name)
            .Order(StringComparer.Ordinal)
            .ToArray();
    }

    // A type is guardrail-relevant when its name declares a handler role or its
    // constructor takes a catalog port. Both shapes must be classified.
    private static bool IsGuardrailRelevant(Type type)
    {
        return LoggingProducers.Contains(type)
            || type.Name.EndsWith("CommandHandler", StringComparison.Ordinal)
            || type.Name.EndsWith("QueryHandler", StringComparison.Ordinal)
            || ConstructorDependencies(type).Any(CatalogPorts.Contains);
    }

    private static string[] UnimplementedPorts(
        IEnumerable<Type> ports,
        IEnumerable<Type> productionTypes)
    {
        var types = productionTypes.ToArray();
        return ports
            .Where(port => !types.Any(type =>
                type != port &&
                !type.IsInterface &&
                !type.IsAbstract &&
                port.IsAssignableFrom(type)))
            .Select(port => port.Name)
            .Order(StringComparer.Ordinal)
            .ToArray();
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

    private sealed class DeliberateCoordinationConsumerWithCommandPort(
        IClock clock,
        IBoardWritePort write)
    {
        public string Now() => FleetTime.Format(clock.UtcNow);

        public FleetTask Add(AddTaskRequest request) => write.AddTask(request);
    }

    private sealed class DeliberateLoggingProducerWithBoardPort(ILogSink sink, IBoardWritePort write)
    {
        public ValueTask AppendAsync(ReadOnlyMemory<LogRecord> records, CancellationToken token) =>
            sink.AppendBatchAsync(records, token);

        public FleetTask Add(AddTaskRequest request) => write.AddTask(request);
    }

    private sealed class DeliberateLoggingProducerWithQueryPort(ILogQueue queue, ILogQuery query)
    {
        public LogQueueSnapshot Snapshot() => queue.Snapshot();

        public LogPage Page() => query.ReadPage(new LogFilter(), null, 10);
    }

    private sealed class DeliberateLoggingProducerWithWritePort(ILogSink sink)
    {
        public ValueTask AppendAsync(ReadOnlyMemory<LogRecord> records, CancellationToken token) =>
            sink.AppendBatchAsync(records, token);
    }

    private sealed class DeliberateQueryWithLogWritePort(ILogWrite write)
    {
        public LogAdmission Emit(LogEventSpec spec, OperationContext context) =>
            write.TryEmit(spec, context);
    }

    private sealed class DeliberateCommandWithLogWritePort(ILogWrite write)
    {
        public LogAdmission Emit(LogEventSpec spec, OperationContext context) =>
            write.TryEmit(spec, context);
    }

    private sealed class DeliberateCommandWithLogSink(ILogSink sink)
    {
        public ValueTask AppendAsync(ReadOnlyMemory<LogRecord> records, CancellationToken token) =>
            sink.AppendBatchAsync(records, token);
    }

    private sealed class DeliberateCommandWithLogQueue(ILogQueue queue)
    {
        public LogQueueSnapshot Snapshot() => queue.Snapshot();
    }

    private sealed class DeliberateCommandWithWritePortAndLogWrite(
        IBoardWritePort write,
        ILogWrite log)
    {
        public IBoardWritePort Port => write;

        public LogAdmission Emit(LogEventSpec spec, OperationContext context) =>
            log.TryEmit(spec, context);
    }

    private interface IDeliberateUnimplementedPort
    {
    }

    private sealed class DeliberateUndiscoveredCommandHandler(FleetBoard board)
    {
        public FleetTask Add(AddTaskRequest request) => board.AddTask(request);
    }
}
