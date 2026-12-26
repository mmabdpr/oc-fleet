using System.Reflection;
using OcFleet.Core;
using OcFleet.Core.Logging;
using OcFleet.Diagnostics;
using OcFleet.Diagnostics.LogStorage;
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
        typeof(ILogMaintenance),
        typeof(ILogQueue),
        typeof(ILogRedactor),
        typeof(ILogRefHasher),
        typeof(OcFleet.Engine.IEngineLog),
        typeof(OcFleet.Engine.IEngineLogIngress),
    ];

    // Owned read ports that only the read-only query adapter may take. They are
    // deliberately not handler query ports: a query handler never receives
    // direct segment access.
    private static readonly Type[] QueryAdapterPorts =
    [
        typeof(ILogSegmentReader),
        typeof(LogCatalog),
        typeof(IClock),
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

    // Owned read ports used only by the mutation gate. They are not handler
    // query ports: the gate resolves mapped test classes at a pinned commit and
    // never exposes a general board read path.
    private static readonly Type[] MutationGateReadPorts =
    [
        typeof(IMutationTestMap),
    ];

    // Non-store ports a command handler may use to coordinate: the cross-process
    // lock. The clock is an ambient dependency, not a coordination port: every
    // service that stamps a row takes it, so it is allowed for command handlers
    // without becoming a guardrail-relevant catalog port.
    private static readonly Type[] CoordinationPorts =
    [
        typeof(ISyncLock),
        typeof(IVisualEvidenceGate),
        typeof(IGlossaryAliasGate),
        typeof(IMutationGate),
    ];

    private static readonly Type[] AmbientPorts =
    [
        typeof(IClock),
    ];

    // Terminal logging write ports that a composition root must not accept
    // directly. The engine host takes the engine-owned IEngineLogging facade,
    // which the composition root builds; it never takes the sink or the write
    // port itself.
    private static readonly Type[] TerminalLoggingPorts =
    [
        typeof(ILogWrite),
        typeof(ILogSink),
        typeof(ILogMaintenance),
        typeof(ILogQueue),
        typeof(ILogSegmentReader),
        typeof(ILogQuery),
        typeof(ILogRefHasher),
        typeof(OcFleet.Engine.IEngineLog),
        typeof(OcFleet.Engine.IEngineLogIngress),
    ];

    // ILogTimeSource is an owned ambient port used only by the retry budget.
    // the pipeline may not reach a real clock or timer through any other type.
    private static readonly Type[] LoggingProducerDependencies =
    [
        .. LoggingPorts,
        typeof(ILogTimeSource),
        typeof(ILogStoreLayout),
        typeof(ILogStoreLock),
        typeof(LogRetentionPolicy),
        typeof(LogStorageCounters),
        typeof(LogStoreLeases),
        typeof(LogCatalog),
        typeof(LogPipelineOptions),
        .. AmbientPorts,
    ];

    private static readonly Type[] CatalogPorts =
    [
        .. QueryPorts,
        .. CommandPorts,
        .. LoggingPorts,
        .. CoordinationPorts,
        .. MutationGateReadPorts,
    ];

    // Owned concrete logging producers pinned to the composition roots. A new
    // producer cannot appear without being classified and dependency-checked.
    private static readonly Type[] LoggingProducers =
    [
        typeof(LogPipeline),
        typeof(NullLogSink),
        typeof(JsonlSegmentSink),
        typeof(OcFleet.Engine.EngineLog),
        typeof(OcFleet.Engine.EngineLogIngress),
    ];

    // The write probe is the one owned type allowed to hold both the write
    // port and the query port: it writes a marker only through ILogWrite and
    // reads it back only through ILogQuery.
    private static readonly Type[] LoggingProbes =
    [
        typeof(LogWriteProbe),
    ];

    // Concrete read-only query adapters pinned to the query-adapter allowlist.
    private static readonly Type[] QueryAdapters =
    [
        typeof(JsonlLogQuery),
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
        typeof(VisualEvidenceBoardWritePort),
        typeof(VisualEvidenceDeliveryPort),
        typeof(GlossaryAliasBoardWritePort),
        typeof(GlossaryAliasDeliveryPort),
        typeof(MutationBoardWritePort),
        typeof(SyncCommandHandler),
        typeof(OcFleet.Cli.BoardTaskCommandHandler),
        typeof(OcFleet.Engine.BoardTaskCommandHandler),
    ];

    // Non-handler production types that take a coordination port. They are
    // classified here instead of being left invisible to the pinned set: the
    // sync facade owns the lock handshake and the mutation gate owns its
    // pinned test-map read port. They may take coordination ports, never query
    // or command ports.
    private static readonly Type[] CoordinationConsumers =
    [
        typeof(FleetSyncService),
        typeof(MutationGate),
    ];

    // Test kind: state-based unit test. It reads the production
    // dependency graph through reflection; no collaborator is involved.
    [Fact]
    public void QueryHandlersDependOnlyOnQueryPorts()
    {
        // Arrange
        Type[] handlers = QueryHandlers;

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
        Type[] handlers = CommandHandlers;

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
        Type[] consumers = CoordinationConsumers;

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
        Type[] producers = LoggingProducers;

        // Act
        var violations = producers
            .SelectMany(LoggingProducerViolations)
            .ToArray();

        // Assert
        Assert.Empty(violations);
    }

    // Test kind: state-based unit test. The write probe may depend only on the
    // write port and the query port, never on a sink or segment reader.
    [Fact]
    public void LoggingProbesDependOnlyOnTheWriteAndQueryPorts()
    {
        // Arrange
        Type[] probes = LoggingProbes;

        // Act
        var violations = probes
            .SelectMany(probe => ConstructorDependencies(probe))
            .Where(dependency => dependency != typeof(ILogWrite)
                && dependency != typeof(ILogQuery)
                && dependency != typeof(string)
                && dependency != typeof(Func<CancellationToken, Task>))
            .Select(dependency => dependency.Name)
            .ToArray();

        // Assert
        Assert.Empty(violations);
    }

    // Test kind: state-based unit test. The read-only query adapter may take
    // owned segment, catalog, and ambient clock dependencies, and those are not
    // handler query ports.
    [Fact]
    public void QueryAdaptersDependOnlyOnTheQueryAdapterAllowlist()
    {
        // Arrange
        Type[] adapters = QueryAdapters;

        // Act
        var violations = adapters
            .SelectMany(QueryAdapterViolations)
            .ToArray();

        // Assert
        Assert.Empty(violations);
        Assert.DoesNotContain(typeof(ILogSegmentReader), QueryPorts);
        Assert.Contains(typeof(ILogQuery), QueryPorts);
    }

    // Test kind: state-based unit test. A read-only adapter probe that takes a
    // sink is rejected by the same query-adapter rule.
    [Fact]
    public void GuardrailRejectsAQueryAdapterThatTakesAWritePort()
    {
        // Arrange
        Type probe = typeof(DeliberateQueryAdapterWithSink);

        // Act
        var violations = QueryAdapterViolations(probe);

        // Assert
        Assert.Equal(
            [
                "DeliberateQueryAdapterWithSink query adapter depends on ILogSink, " +
                "which is not a query-adapter port",
            ],
            violations);
    }

    // Test kind: state-based unit test. A query handler must not take direct
    // segment read access or collector maintenance.
    [Theory]
    [InlineData(typeof(DeliberateQueryWithSegmentReader), "ILogSegmentReader")]
    [InlineData(typeof(DeliberateQueryWithLogMaintenance), "ILogMaintenance")]
    public void GuardrailRejectsAQueryHandlerThatTakesAStoragePort(Type probe, string port)
    {
        // Arrange
        Type handler = probe;

        // Act
        var violations = QueryHandlerViolations(handler);

        // Assert
        Assert.Contains(
            $"{probe.Name} query handler depends on {port}, which is not a query port",
            violations);
    }

    // Test kind: state-based unit test. A command handler must not take the
    // collector maintenance port.
    [Fact]
    public void GuardrailRejectsACommandHandlerThatTakesLogMaintenance()
    {
        // Arrange
        Type probe = typeof(DeliberateCommandWithLogMaintenance);

        // Act
        var violations = CommandHandlerViolations(probe);

        // Assert
        Assert.Contains(
            "DeliberateCommandWithLogMaintenance command handler depends on ILogMaintenance, " +
            "which is a logging port reserved for the logging producer pipeline",
            violations);
    }

    // Test kind: state-based unit test. A command handler must not take direct
    // segment read access either.
    [Fact]
    public void GuardrailRejectsACommandHandlerThatTakesSegmentReader()
    {
        // Arrange
        Type probe = typeof(DeliberateCommandWithSegmentReader);

        // Act
        var violations = CommandHandlerViolations(probe);

        // Assert
        Assert.Contains(
            "DeliberateCommandWithSegmentReader command handler depends on ILogSegmentReader, " +
            "which is not a command or coordination port",
            violations);
    }

    // Test kind: state-based unit test. The deliberate probe runs through the
    // same rule, proving a producer cannot reach the board write path.
    [Fact]
    public void GuardrailRejectsALoggingProducerThatDependsOnABoardPort()
    {
        // Arrange
        Type probe = typeof(DeliberateLoggingProducerWithBoardPort);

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
        Type probe = typeof(DeliberateLoggingProducerWithQueryPort);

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
        Type probe = typeof(DeliberateLoggingProducerWithWritePort);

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
        Type probe = typeof(DeliberateQueryWithLogWritePort);

        // Act
        var violations = QueryHandlerViolations(probe);

        // Assert
        Assert.Equal(
            ["DeliberateQueryWithLogWritePort query handler depends on ILogWrite, which is not a query port"],
            violations);
    }

    // Test kind: state-based unit test. The engine logging facade is a logging
    // write path, so a query handler may not depend on it.
    [Fact]
    public void GuardrailRejectsAQueryHandlerThatDependsOnTheEngineLogFacade()
    {
        // Arrange
        Type probe = typeof(DeliberateQueryWithEngineLog);

        // Act
        var violations = QueryHandlerViolations(probe);

        // Assert
        Assert.Equal(
            ["DeliberateQueryWithEngineLog query handler depends on IEngineLog, which is not a query port"],
            violations);
    }

    // Test kind: state-based unit test. A command handler must not take the
    // engine logging facade either; logging belongs to the producer pipeline.
    [Fact]
    public void GuardrailRejectsACommandHandlerThatDependsOnTheEngineLogFacade()
    {
        // Arrange
        Type probe = typeof(DeliberateCommandWithEngineLog);

        // Act
        var violations = CommandHandlerViolations(probe);

        // Assert
        Assert.Contains(
            "DeliberateCommandWithEngineLog command handler depends on IEngineLog, " +
            "which is a logging port reserved for the logging producer pipeline",
            violations);
    }

    // Test kind: state-based unit test. The write-only ingress port is a
    // logging write path, so a query handler may not depend on it.
    [Fact]
    public void GuardrailRejectsAQueryHandlerThatDependsOnTheEngineIngressPort()
    {
        // Arrange
        Type probe = typeof(DeliberateQueryWithEngineLogIngress);

        // Act
        var violations = QueryHandlerViolations(probe);

        // Assert
        Assert.Equal(
            [
                "DeliberateQueryWithEngineLogIngress query handler depends on " +
                "IEngineLogIngress, which is not a query port",
            ],
            violations);
    }

    // Test kind: state-based unit test. A command handler must not take the
    // write-only ingress port; only the logging producer owns it.
    [Fact]
    public void GuardrailRejectsACommandHandlerThatDependsOnTheEngineIngressPort()
    {
        // Arrange
        Type probe = typeof(DeliberateCommandWithEngineLogIngress);

        // Act
        var violations = CommandHandlerViolations(probe);

        // Assert
        Assert.Contains(
            "DeliberateCommandWithEngineLogIngress command handler depends on " +
            "IEngineLogIngress, which is a logging port reserved for the logging producer pipeline",
            violations);
    }

    // Test kind: state-based unit test. The engine host is the composition-root
    // observer: it may hold the engine logging facade but never the ingress port.
    [Fact]
    public void GuardrailAcceptsTheEngineHostCompositionRoot()
    {
        // Arrange
        Type host = typeof(OcFleet.Engine.EngineHost);

        // Act
        var violations = CompositionRootLoggingViolations(host);

        // Assert
        Assert.Empty(violations);
        Assert.Contains(typeof(OcFleet.Engine.IEngineLogging), ConstructorDependencies(host));
    }

    // Test kind: state-based unit test. A composition root that takes a
    // terminal logging write port instead of the facade is rejected.
    [Fact]
    public void GuardrailRejectsACompositionRootThatTakesATerminalLoggingPort()
    {
        // Arrange
        Type probe = typeof(DeliberateCompositionRootWithLogWrite);

        // Act
        var violations = CompositionRootLoggingViolations(probe);

        // Assert
        Assert.Equal(
            ["DeliberateCompositionRootWithLogWrite composition root depends on ILogWrite"],
            violations);
    }

    // Test kind: state-based unit test. A composition root that takes the
    // write-only ingress port instead of the facade is rejected.
    [Fact]
    public void GuardrailRejectsACompositionRootThatTakesTheEngineIngressPort()
    {
        // Arrange
        Type probe = typeof(DeliberateCompositionRootWithEngineLogIngress);

        // Act
        var violations = CompositionRootLoggingViolations(probe);

        // Assert
        Assert.Equal(
            ["DeliberateCompositionRootWithEngineLogIngress composition root depends on IEngineLogIngress"],
            violations);
    }

    // Test kind: state-based unit test. The deliberate probe runs
    // through the same rule that guards production, so it proves the guard
    // fails on a pinned coordination consumer that reaches a command port.
    [Fact]
    public void GuardrailRejectsACoordinationConsumerThatDependsOnACommandPort()
    {
        // Arrange
        Type probe = typeof(DeliberateCoordinationConsumerWithCommandPort);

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
            .Concat(LoggingProbes)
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
        Type[] ports = CatalogPorts;
        Type[] productionTypes = ProductionCode.Types().ToArray();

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
        Type probe = typeof(DeliberateQueryWithWritePort);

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
        Type probe = typeof(DeliberateCommandWithConcreteStore);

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
        Type probe = typeof(DeliberateQueryWithReadPort);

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
        Type probe = typeof(DeliberateCommandWithWritePort);

        // Act
        var violations = CommandHandlerViolations(probe);

        // Assert
        Assert.Empty(violations);
    }

    // Test kind: state-based unit test. Mutation-style probe: a command handler
    // must not take a logging port. Logging records are emitted by the producer
    // pipeline through ILogWrite; a handler is not a logging producer, so even a
    // handler with a valid command port fails when it adds the logging write
    // path. The sink and queue remain owner-only for the same reason.
    [Theory]
    [InlineData(typeof(DeliberateCommandWithLogWritePort), "ILogWrite")]
    [InlineData(typeof(DeliberateCommandWithWritePortAndLogWrite), "ILogWrite")]
    [InlineData(typeof(DeliberateCommandWithLogSink), "ILogSink")]
    [InlineData(typeof(DeliberateCommandWithLogQueue), "ILogQueue")]
    public void GuardrailRejectsACommandHandlerThatDependsOnALoggingPort(
        Type probe,
        string port)
    {
        // Arrange
        Type handler = probe;

        // Act
        var violations = CommandHandlerViolations(handler);

        // Assert
        Assert.Contains(
            $"{probe.Name} command handler depends on {port}, " +
            "which is a logging port reserved for the logging producer pipeline",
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
        Type port = typeof(IDeliberateUnimplementedPort);
        Type[] candidates = new[] { port };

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
        Type probe = typeof(DeliberateUndiscoveredCommandHandler);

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
        Type[] dependencies = ConstructorDependencies(handler);
        var violations = dependencies
            .Where(LoggingPorts.Contains)
            .Select(dependency =>
                $"{handler.Name} command handler depends on {dependency.Name}, " +
                "which is a logging port reserved for the logging producer pipeline")
            .Concat(dependencies
                .Where(dependency =>
                    !CommandPorts.Contains(dependency)
                    && !CoordinationPorts.Contains(dependency)
                    && !AmbientPorts.Contains(dependency)
                    && !LoggingPorts.Contains(dependency))
                .Select(dependency =>
                    $"{handler.Name} command handler depends on {dependency.Name}, " +
                    "which is not a command or coordination port"))
            .ToList();

        if (!Array.Exists(dependencies, CommandPorts.Contains))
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

    private static string[] QueryAdapterViolations(Type adapter)
    {
        return ConstructorDependencies(adapter)
            .Where(dependency => !QueryAdapterPorts.Contains(dependency)
                && dependency != typeof(LogStoreDescriptor))
            .Select(dependency =>
                $"{adapter.Name} query adapter depends on {dependency.Name}, " +
                "which is not a query-adapter port")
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

    private static string[] CompositionRootLoggingViolations(Type compositionRoot)
    {
        return ConstructorDependencies(compositionRoot)
            .Where(TerminalLoggingPorts.Contains)
            .Select(dependency =>
                $"{compositionRoot.Name} composition root depends on {dependency.Name}")
            .ToArray();
    }

    private static string[] UnclassifiedGuardrailTypes(IEnumerable<Type> types)
    {
        var classified = QueryHandlers
            .Concat(CommandHandlers)
            .Concat(CoordinationConsumers)
            .Concat(LoggingProducers)
            .Concat(LoggingProbes)
            .Concat(QueryAdapters)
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
            || LoggingProbes.Contains(type)
            || type.Name.EndsWith("CommandHandler", StringComparison.Ordinal)
            || type.Name.EndsWith("QueryHandler", StringComparison.Ordinal)
            || Array.Exists(ConstructorDependencies(type), CatalogPorts.Contains);
    }

    private static string[] UnimplementedPorts(
        IEnumerable<Type> ports,
        IEnumerable<Type> productionTypes)
    {
        Type[] types = productionTypes.ToArray();
        return ports
            .Where(port => !Array.Exists(types, type =>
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

    internal sealed class DeliberateQueryWithWritePort(IBoardWritePort write)
    {
        public FleetTask Add(AddTaskRequest request) => write.AddTask(request);
    }

    internal sealed class DeliberateQueryWithReadPort(IBoardReadPort read)
    {
        public BoardStatusReadModel Status() => new(read.ReadStatus());
    }

    internal sealed class DeliberateCommandWithWritePort(IBoardWritePort write)
    {
        public FleetTask Add(AddTaskRequest request) => write.AddTask(request);
    }

    internal sealed class DeliberateCommandWithConcreteStore(FleetBoard board)
    {
        public FleetTask Add(AddTaskRequest request) => board.AddTask(request);
    }

    internal sealed class DeliberateCoordinationConsumerWithCommandPort(
        IClock clock,
        IBoardWritePort write)
    {
        public string Now() => FleetTime.Format(clock.UtcNow);

        public FleetTask Add(AddTaskRequest request) => write.AddTask(request);
    }

    internal sealed class DeliberateLoggingProducerWithBoardPort(ILogSink sink, IBoardWritePort write)
    {
        public ValueTask AppendAsync(ReadOnlyMemory<LogRecord> records, CancellationToken token) =>
            sink.AppendBatchAsync(records, token);

        public FleetTask Add(AddTaskRequest request) => write.AddTask(request);
    }

    internal sealed class DeliberateLoggingProducerWithQueryPort(ILogQueue queue, ILogQuery query)
    {
        public LogQueueSnapshot Snapshot() => queue.Snapshot();

        public LogPage Page() => query.ReadPage(new LogFilter(), null, 10);
    }

    internal sealed class DeliberateLoggingProducerWithWritePort(ILogSink sink)
    {
        public ValueTask AppendAsync(ReadOnlyMemory<LogRecord> records, CancellationToken token) =>
            sink.AppendBatchAsync(records, token);
    }

    internal sealed class DeliberateQueryWithLogWritePort(ILogWrite write)
    {
        public LogAdmission Emit(LogEventSpec spec, OperationContext context) =>
            write.TryEmit(spec, context);
    }

    internal sealed class DeliberateCommandWithLogWritePort(ILogWrite write)
    {
        public LogAdmission Emit(LogEventSpec spec, OperationContext context) =>
            write.TryEmit(spec, context);
    }

    internal sealed class DeliberateCommandWithLogSink(ILogSink sink)
    {
        public ValueTask AppendAsync(ReadOnlyMemory<LogRecord> records, CancellationToken token) =>
            sink.AppendBatchAsync(records, token);
    }

    internal sealed class DeliberateCommandWithLogQueue(ILogQueue queue)
    {
        public LogQueueSnapshot Snapshot() => queue.Snapshot();
    }

    internal sealed class DeliberateCommandWithWritePortAndLogWrite(
        IBoardWritePort write,
        ILogWrite log)
    {
        public IBoardWritePort Port => write;

        public LogAdmission Emit(LogEventSpec spec, OperationContext context) =>
            log.TryEmit(spec, context);
    }

    private interface IDeliberateUnimplementedPort;

    internal sealed class DeliberateUndiscoveredCommandHandler(FleetBoard board)
    {
        public FleetTask Add(AddTaskRequest request) => board.AddTask(request);
    }

    internal sealed class DeliberateQueryAdapterWithSink(ILogSegmentReader reader, ILogSink sink)
    {
        public Stream Open(LogSegmentInfo segment) => reader.OpenRead(segment);

        public ValueTask AppendAsync(ReadOnlyMemory<LogRecord> records, CancellationToken token) =>
            sink.AppendBatchAsync(records, token);
    }

    internal sealed class DeliberateQueryWithSegmentReader(ILogSegmentReader reader)
    {
        public IReadOnlyList<LogSegmentInfo> Segments() =>
            reader.List(new LogStoreDescriptor("root"));
    }

    internal sealed class DeliberateQueryWithLogMaintenance(ILogMaintenance maintenance)
    {
        public ValueTask Run(CancellationToken token) => maintenance.RunOnceAsync(token);
    }

    internal sealed class DeliberateCommandWithLogMaintenance(
        IBoardWritePort write,
        ILogMaintenance maintenance)
    {
        public FleetTask Add(AddTaskRequest request) => write.AddTask(request);

        public ValueTask Run(CancellationToken token) => maintenance.RunOnceAsync(token);
    }

    internal sealed class DeliberateCommandWithSegmentReader(
        IBoardWritePort write,
        ILogSegmentReader reader)
    {
        public FleetTask Add(AddTaskRequest request) => write.AddTask(request);

        public IReadOnlyList<LogSegmentInfo> Segments() =>
            reader.List(new LogStoreDescriptor("root"));
    }

    internal sealed class DeliberateQueryWithEngineLog(OcFleet.Engine.IEngineLog log)
    {
        public void Started() => log.HostStarted(1);
    }

    internal sealed class DeliberateCommandWithEngineLog(
        IBoardWritePort write,
        OcFleet.Engine.IEngineLog log)
    {
        public FleetTask Add(AddTaskRequest request) => write.AddTask(request);

        public void Started() => log.HostStarted(1);
    }

    internal sealed class DeliberateCompositionRootWithLogWrite(ILogWrite log)
    {
        public LogAdmission Emit(LogEventSpec spec, OperationContext context) =>
            log.TryEmit(spec, context);
    }

    internal sealed class DeliberateQueryWithEngineLogIngress(
        OcFleet.Engine.IEngineLogIngress ingress)
    {
        public OcFleet.Engine.IEngineLogIngress Port => ingress;
    }

    internal sealed class DeliberateCommandWithEngineLogIngress(
        IBoardWritePort write,
        OcFleet.Engine.IEngineLogIngress ingress)
    {
        public FleetTask Add(AddTaskRequest request) => write.AddTask(request);

        public OcFleet.Engine.IEngineLogIngress Port => ingress;
    }

    internal sealed class DeliberateCompositionRootWithEngineLogIngress(
        OcFleet.Engine.IEngineLogIngress ingress)
    {
        public OcFleet.Engine.IEngineLogIngress Port => ingress;
    }
}
