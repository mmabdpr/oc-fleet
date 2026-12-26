# CQRS playbook for new and existing systems

Audience: software developers and reviewers designing, refactoring, or reviewing
read and write paths. This playbook is portable: it describes a design
discipline, not a framework or a library dependency, so the same rules apply to
any codebase. The examples are drawn from the oc-fleet reference slices and cite
the repository-relative file or test that demonstrates each claim.

CQRS here means a narrow, in-process separation of reads from writes:

- **Commands** express an intent to change state. A command handler mutates only
  through a narrow write port and returns the changed entity or status.
- **Queries** express a request for information. A query handler returns a read
  model through a narrow read port and never mutates state.
- **Read models** are immutable projections returned by queries. They are
  in-process projections by default, not a second source of truth.
- **Handlers** contain the use-case logic and depend only on their side's ports.
- **Adapters** implement ports over storage or third-party APIs.
- **Composition roots** choose the adapters and construct the handlers.

The discipline is adopted together with the boundary-testing and
Dependency-Inversion-Principle (DIP) practices, never as a parallel
architecture. Sections 7 through 10 connect the playbook to those practices and
cite the executable evidence.

## 1. The two paths

| Concern | Write path | Read path |
| --- | --- | --- |
| Intent | Change state | Observe state |
| Entry type | Command | Query |
| Handler dependency | At least one write port | Read ports only |
| Return value | Changed entity or status | Read model |
| Mutation allowed | Yes, through the port | Never |
| Default storage | The write model | An in-process projection |

The two paths may share a storage mechanism, but they never share a handler
dependency. An adapter can implement both halves; a handler receives only the
half it needs.

A decision procedure for every new operation:

1. If it changes state, it is a command. Define or extend a write port and a
   command handler.
2. If it only observes state, it is a query. Define or extend a read port and a
   query handler that returns a read model.
3. If an operation both changes state and returns a view, split it: the command
   performs the change, and a separate query returns the view.
4. Wire the handler at a composition root. Never construct a store inside a
   handler.

## 2. Commands

### Rules

- A command handler depends on at least one narrow write port.
- It may add coordination ports (a clock, a lock) that neither read a read model
  nor expose a write path.
- It must not depend on a query port, a concrete store, or a type that mixes
  reads and writes.
- Validation reads belong on the write port when the command needs them to
  decide a change. That is a deliberate exception, not licence for a query
  handler to reuse the write side.
- The handler delegates the mutation; it does not contain persistence logic.
- Return the changed entity or a status. Do not return a query read model.

### C# example

The board write slice defines a narrow port, a handler that depends only on that
port, and an adapter that maps the port onto the existing storage API
(`src/OcFleet.Core/FleetCommands.cs`):

```csharp
public interface IBoardWritePort
{
    FleetTask AddTask(AddTaskRequest request);
    FleetTask UpdateTask(string taskId, UpdateTaskRequest request);
    FleetTask Refine(string taskId, bool ready, string actor, UpdateTaskRequest changes);
    FleetTask? ClaimNext(string owner, string? session, int? leaseMinutes);
    FleetTask Claim(string taskId, string owner, string? session, int? leaseMinutes);
    FleetTask Submit(
        string taskId,
        string summary,
        string? head,
        string evidence,
        IReadOnlyList<string> tests);
    FleetTask Finish(string taskId, string summary, string? degradedReview, bool force);
    FleetTask Archive(string taskId, string reason, string actor);
    FleetTask Block(string taskId, string reason, string actor);
}

public sealed class BoardCommandHandler(IBoardWritePort write)
{
    public FleetTask Add(AddTaskRequest request) => write.AddTask(request);

    public FleetTask Update(string taskId, UpdateTaskRequest request) =>
        write.UpdateTask(taskId, request);

    public FleetTask Refine(
        string taskId,
        bool ready,
        UpdateTaskRequest changes,
        string actor = "fleetctl") =>
        write.Refine(taskId, ready, actor, changes);

    // The remaining methods follow the same one-line delegation shape.
}

public sealed class FleetBoardWriteAdapter(FleetBoard board) : IBoardWritePort
{
    public FleetTask AddTask(AddTaskRequest request) => board.AddTask(request);

    public FleetTask UpdateTask(string taskId, UpdateTaskRequest request) =>
        board.UpdateTask(taskId, request);

    // The remaining members forward to the board's write methods.
}
```

The handler has one constructor dependency, `IBoardWritePort`. The adapter maps
that port onto the concrete board; the handler sees only the port. It cannot
read: it has no read port and no board reference.

### TypeScript example

The plugin's session boundary splits its host contract into a query view (shown
in section 3) and a command view (`plugin/src/ports.ts`):

```ts
/** Session commands and effects that change or synchronize host state. */
export type SessionCommand = {
    switchAgent(sessionID: string, agent: string): Promise<void>
    update(sessionID: string, changes: { title?: string; archived?: boolean }): Promise<void>
    remove(sessionID: string): Promise<void>
    compact(sessionID: string): Promise<void>
    wait(sessionID: string): Promise<void>
    create(input: { title: string; agent: string; parentID: string }): Promise<SessionRecord>
    interrupt(sessionID: string): Promise<void>
    prompt(input: { sessionID: string; text: string; delivery: "queue" }): Promise<void>
}
```

A handler that only writes depends on `SessionCommand`. A handler that only
reads depends on `SessionQuery`. The adapter composes both views from one host
at the composition root, but a caller is not forced to see both.

## 3. Queries

### Rules

- A query handler depends only on read ports.
- It must not depend on a write port, a command handler, a concrete store, or a
  type that can mutate.
- Every operation on a read port is a read. Naming is not the guarantee; the
  dependency graph is.
- A query does not persist, migrate, upgrade, or repair state. If work must
  write, it is a command with a different name; split it.
- A query may compose several read ports when the projection genuinely needs
  them. Composition is fine; a write dependency is not.
- Return a read model. Do not return a live store or a mutable collection.

### C# example

The board read slice defines an immutable read model per query and a handler
that depends only on `IBoardReadPort` (`src/OcFleet.Core/FleetReadModels.cs`):

```csharp
public sealed record BoardStatusReadModel(BoardStatus Status);

public sealed record TaskListReadModel(IReadOnlyList<FleetTask> Tasks);

public sealed record TaskDetailReadModel(FleetTask Task);

public interface IBoardReadPort
{
    BoardStatus ReadStatus();
    IReadOnlyList<FleetTask> ReadTasks(
        TaskStatus? status,
        bool readyOnly,
        int? limit,
        bool includeArchived,
        int? offset);
    FleetTask ReadTask(string taskId, bool includeReviews, bool includeAttachments);
    IReadOnlyList<BoardTask> ReadBoardCards();
}

public sealed class BoardQueryHandler(IBoardReadPort read)
{
    public BoardStatusReadModel Status() => new(read.ReadStatus());

    public TaskListReadModel List(
        TaskStatus? status = null,
        bool readyOnly = false,
        int? limit = null,
        bool includeArchived = false,
        int? offset = null) =>
        new(read.ReadTasks(status, readyOnly, limit, includeArchived, offset));

    public TaskDetailReadModel Show(
        string taskId,
        bool includeReviews = false,
        bool includeAttachments = false) =>
        new(read.ReadTask(taskId, includeReviews, includeAttachments));
}
```

`BoardQueryHandler` has one constructor dependency, `IBoardReadPort`. The
state-based test `ReadPortExposesOnlyReadOperations` in
`tests/OcFleet.Tests/BoardQueryCoverageTests.cs` asserts that every method on
`IBoardReadPort` starts with `Read`, and
`QueryHandlerConstructorDependsOnlyOnReadPort` asserts the constructor's sole
parameter type.

### TypeScript example

The session query view returns plain records and lists, never a host handle
(`plugin/src/ports.ts`):

```ts
export type SessionQuery = {
    get(sessionID: string): Promise<SessionRecord>
    list(input: { directory: string; parentID?: null; archived?: boolean }): Promise<readonly SessionRecord[]>
    context(sessionID: string): Promise<readonly SessionMessage[]>
    forms(sessionID: string): Promise<readonly SessionForm[]>
}
```

The adapter performs the projection, including unwrapping the host's `data`
envelope for `list` and the nested form list (`plugin/src/ports.ts`,
`createSessionClient`). Callers see read models, not the host API.

## 4. Read models

A read model is an immutable projection: a record, a readonly object, or a
readonly list returned by a query. It may carry domain snapshots, but it must not
expose the write API, a mutable store, or a connection.

- **In-process projection is the default.** Build the read model from the
  write-side state on demand. This is what the board read slice does: the
  adapters in `src/OcFleet.Core/FleetReadModels.cs` project the board into
  `BoardStatus`, task listings, task detail, and board cards.
- **A read model is not a second source of truth.** It can be recomputed; it
  does not own lifecycle, migration, or consistency rules.
- **A read model does not repair state.** Loading a view must not create a
  missing record, upgrade a schema, or repair data.
- **Classify shared types deliberately.** A type that crosses the boundary (for
  example `FleetTask`, which appears in task results and read models) is a
  domain snapshot, not a shared mutable store. If a type exposes both read and
  write operations, split it before it crosses the boundary.

The TypeScript session records (`SessionRecord`, `SessionMessage`, `SessionForm`
in `plugin/src/ports.ts`) are structural read models of host state. They are
plain data; the host object stays behind the adapter.

## 5. Ports and adapters

A port is the narrowest interface the handler needs, expressed in the handler's
terms rather than the storage vendor's terms.

- **Read and write halves stay separate.** One adapter may implement both halves
  of one storage mechanism. `FleetDeliveries` implements `IDeliveryReadPort` and
  `IDeliveryWritePort` in `src/OcFleet.Core/FleetDeliveries.cs`, but handlers
  receive one half: `DeliveryQueryHandler` takes only `IDeliveryReadPort` and
  `DeliveryStateCommandHandler` takes only `IDeliveryWritePort`.
- **Wrap the concrete store.** `FleetBoard` is wrapped by
  `FleetBoardReadAdapter` and `FleetBoardWriteAdapter`
  (`src/OcFleet.Core/FleetReadModels.cs`,
  `src/OcFleet.Core/FleetCommands.cs`). Neither adapter gives a handler the
  other half.
- **Wrap third-party APIs.** The plugin wraps the OpenCode session host in
  `SessionHost` and exposes `SessionQuery` and `SessionCommand` through
  `createSessionClient` (`plugin/src/ports.ts`). Callers receive the narrow
  views; the host mapping stays in the adapter.
- **Do not mock types you do not own.** Put the unowned type behind a port, test
  the adapter at the real boundary, and use owned doubles for handlers.
- **Keep the port small.** A port that exposes every storage operation is a
  concrete store with an interface in front of it. Add the operations the use
  case needs, and make the classification explicit.

## 6. Composition roots

Handlers are constructed at composition roots. Entry points wire the object
graph and contain no business logic.

### C# composition

`FleetBoardSource.Open` in `src/OcFleet.Cli/Program.cs` constructs each handler
over its narrow adapter and passes the handlers to the dispatch facade:

```csharp
var queries = new BoardQueryHandler(new FleetBoardReadAdapter(board));
var commands = new BoardCommandHandler(new FleetBoardWriteAdapter(board));
var taskCommands = new BoardTaskCommandHandler(new FleetBoardTaskCommandAdapter(board));
var metrics = new BoardMetricsQueryHandler(new FleetBoardMetricsReadAdapter(board));
return new FleetBoardAdapter(board, queries, commands, taskCommands, metrics);
```

`src/OcFleet.Cli/Composition.cs` wires the process-level adapters (console,
environment, git probe, root locator, board source) in `CreateHost` and contains
no command logic. The dispatch facade is not a handler; it must not reach around
one to a store.

### TypeScript composition

`setupFleetServer` in `plugin/src/server.ts` creates the session client from the
host at the entry point:

```ts
const session = createSessionClient(ctx.session)
```

The module-level `serverDeps` object at the bottom of the same file supplies the
real adapters (`nodeEnginePorts`, `nodeClock`, `nodeIds`) to
`setupFleetServer`, so the entry point chooses the implementations and the rest
of the server consumes them.

### Anti-patterns

Do not use a service locator, a singleton, static mutable state, or
inheritance-based reuse to obtain a handler or a port. These hide the dependency
graph from the architecture guard and from the reader. Inject the collaborator
through the constructor and choose the implementation at the root.

## 7. Testing the boundary

Every new or changed test is classified as exactly one of four kinds. The full
definitions are in `docs/TESTING.md`; the CQRS application is:

| Kind | What it proves for a CQRS slice | C# example | TypeScript example |
| --- | --- | --- | --- |
| State-based unit / microtest | A port or handler shape is pinned, or a pure calculation is checked with deterministic inputs | `WritePortExposesOnlyWriteOperations` and `CommandHandlerConstructorDependsOnlyOnWritePort` in `tests/OcFleet.Tests/BoardCommandCoverageTests.cs`; `ReadPortExposesOnlyReadOperations` and `QueryHandlerConstructorDependsOnlyOnReadPort` in `tests/OcFleet.Tests/BoardQueryCoverageTests.cs`; the guardrail probes in `tests/OcFleet.Tests/ArchitectureGuardrailTests.cs` | Pure formatting and decision cases in `plugin/test/tui-format.test.ts` |
| Collaboration | The handler sends exactly one message to the narrow port and consumes the result | `HandlerAddDelegatesToWritePort` and its siblings over the recording `FakeWritePort` in `tests/OcFleet.Tests/BoardCommandCoverageTests.cs`; the CLI/engine adapter delegation tests in the same file; `StatusReturnsStatusReadModel` and its siblings over `FakeReadPort` in `tests/OcFleet.Tests/BoardQueryCoverageTests.cs` | Collaboration tests import `defineSessionClientContracts()` from `plugin/test/contracts/session-client.ts` |
| Contract | The port's semantic behavior holds for every implementation clients can receive | The thin `FleetBoardWriteAdapter` / `FleetBoardReadAdapter` tests over a real SQLite board in the same two coverage files | `defineSessionClientContracts()` runs the same cases against the OpenCode host adapter and `memorySessionClient` in `plugin/test/contracts/session-client.ts` |
| True external-boundary integration | The adapter works against a real third-party or system boundary | The store, probe, and source tests over real SQLite in `tests/OcFleet.Tests/BoardStoreTests.cs` | The real process and filesystem cases described in `plugin/test/contracts/README.md` |

Rules that keep the suite honest:

- **Contract semantics, not signatures.** A contract test asserts the behavior a
  client relies on. The session suite checks message forwarding, envelope
  unwrapping, return values, and failure propagation, not only that a method
  exists (`plugin/test/contracts/session-client.ts`).
- **Collaboration claims are backed by contracts.** A stub in a collaboration
  test is a claim about a contract result; an expectation is a claim about a
  contract action. If no contract case backs it, the assumption is unverified.
  `plugin/test/contracts/README.md` states this correspondence rule for the
  plugin, and `docs/TESTING.md` states it for the repository.
- **Integration tests stay thin.** A handler test that needs a real board, a
  real sync store, or a real remote provider is testing several non-trivial
  behaviors at once. Test the handler with an owned port double; test the
  adapter at the real boundary.
- **Do not mock unowned types.** The OpenCode host is faked through the owned
  `SessionHost` shape, and the structural `SessionSdkConformance` type in
  `plugin/test/contracts/session-client.ts` keeps that shape checked against the
  installed SDK at typecheck time.
- **Crash-test doubles cover failure responses.** `deniedSessionHost` rejects
  every host call so the adapter must propagate failures unchanged
  (`plugin/test/contracts/session-client.ts`). A crash-test double is not a
  working fake with one method overridden.

## 8. Guardrails

A written rule erodes without an executable guard. Two guard styles are in use:

### .NET: architecture guardrail

`tests/OcFleet.Tests/ArchitectureGuardrailTests.cs` uses reflection over the
production assemblies and enforces:

1. Every query handler's constructor dependencies are query ports.
2. Every command handler has at least one command port and may add only command
   or coordination ports.
3. The handler set and the coordination-port consumers are pinned. A production
   type is guardrail-relevant when its name ends in `CommandHandler` or
   `QueryHandler`, or when its constructor takes a query, command, or
   coordination port. A new handler cannot enter the codebase without being
   classified.
4. Every catalog port is implemented by a concrete production type, so the
   catalog cannot drift into a list of dead interfaces.

The dependency check is behavioral, not naming-based. The rule functions read
the constructor graph:

```csharp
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
        // ... one violation per disallowed dependency
        .ToList();

    if (!dependencies.Any(CommandPorts.Contains))
    {
        violations.Insert(0, $"{handler.Name} command handler has no command port dependency");
    }

    return violations.ToArray();
}
```

Deliberate probe types run through the same rule functions, so a weakened guard
fails first:

- `GuardrailRejectsAQueryHandlerThatDependsOnAWritePort`
- `GuardrailRejectsACommandHandlerThatBypassesItsWritePort`
- `GuardrailAcceptsAQueryHandlerThatDependsOnAReadPort`
- `GuardrailAcceptsACommandHandlerThatDependsOnAWritePort`
- `GuardrailRejectsACatalogPortWithNoConcreteImplementer`
- `GuardrailRejectsAnUnclassifiedHandlerShape`

The guard has a deliberate limit: it sees constructor wiring, not method bodies,
fields set outside the constructor, reflection, or a service locator. Those
cases remain review territory. Adding a port or handler is a design decision
that must be added to the catalog and to the slice documentation.

### TypeScript: contract suite, compile-time conformance, and the pure-core boundary

The plugin's executable boundary checks for this slice are:

- **Pure core versus adapters.** `plugin/boundary-manifest.json` classifies every
  source module as pure core or an adapter, and `plugin/eslint.config.js`
  applies `pureCoreBoundaryRules` to pure core. Pure core modules cannot import
  Node builtins, the OpenCode/OpenTUI/Effect/Solid host packages, or read
  ambient `process`, `console`, `fetch`, or timers; the effect must sit behind
  an adapter port. `plugin/test/boundary-guard.test.ts` proves every module is
  classified and drives the production rule set through ESLint's public
  `Linter` interface.
- **Shared contract suite.** The suite in
  `plugin/test/contracts/session-client.ts` runs identical semantic cases
  against the production adapter and the exported fake, so the fake cannot
  drift from the adapter.
- **Compile-time conformance.** `SessionSdkConformance` in the same file is a
  compile-time assertion that the installed `@opencode/plugin` host type still
  satisfies the narrow `SessionHost` methods the adapter calls. `npm run
  typecheck` fails if it does not.
- **Collaboration import.** The collaboration tests that import
  `defineSessionClientContracts()` keep the suite running under the normal test
  and coverage commands; see `plugin/test/contracts/README.md`.

### Guardrail checklist for a new slice

- The query handler's constructor takes only query ports.
- The command handler takes at least one command port, and every other
  dependency is a command or coordination port.
- The handler and any new port are added to the guardrail catalog.
- The port has a concrete production implementer.
- The guard's probe tests still pass; the pinned set still matches the
  composition roots.

### Reference skeleton

A runnable reference skeleton for both stacks lives in
`docs/examples/cqrs-skeleton/` ([README](examples/cqrs-skeleton/README.md)). The
C# fixture and the TypeScript fixture each contain a command handler over a
narrow write port, a query handler returning a read model, an in-memory adapter
shared at the composition root, and an architecture guard with negative probes.
Both fixtures run their own build, typecheck, test, and 100% coverage commands;
they are not part of the product solution or its coverage denominator.

## 9. When a separate read store is justified

The default is an in-process projection. A separate read store (a denormalized
database, a cache with its own lifecycle, a search index, or an out-of-process
projection) is a distinct design decision with its own consistency, migration,
and failure behavior. It is never an implementation detail of a handler.

Answer every question below before introducing one. A single "no" is a reason to
stay in-process until the design changes.

### Justification checklist

- **Query shape.** Does the read side need a shape the write model cannot serve
  efficiently: full-text search, graph traversal, cross-aggregate reporting, or
  precomputed aggregates?
- **Load and latency.** Is the read load or latency budget beyond what the write
  store can deliver without harming writes?
- **Scaling and availability.** Does the read side need independent scaling,
  replication, or availability from the write side?
- **Consumer count.** Are there multiple independent consumers, processes, or
  systems that need the projection?
- **Consistency contract.** Is eventual consistency acceptable for every
  consumer? State the maximum staleness and what a consumer does when the
  projection lags. If strong consistency is required, a separate store needs a
  synchronous write path and a recovery story, not a background projection.
- **Rebuild and replay.** Can the projection be rebuilt from the write model?
  How long does a rebuild take, and what serves reads during it?
- **Migration.** How is the projection schema versioned and migrated without
  losing events or serving a mixed shape?
- **Failure isolation.** What happens when the projection store is unavailable?
  Does the read path degrade, fail, or fall back to the write model?
- **Duplication and security.** Is duplicated data acceptable under the data
  classification and retention rules? Who can read the projection store?
- **Ownership and operations.** Who runs, monitors, backs up, and upgrades the
  new store? A separate store is a new operational dependency.
- **Cost versus benefit.** Does the justified benefit exceed the added
  infrastructure, consistency, and on-call cost?

If the consistency, rebuild, migration, or failure-isolation questions cannot be
answered, do not introduce the store. Write the projection in process instead.

### If the store is justified

Record it as its own design decision with:

- the read model and its consumers,
- the write-to-projection flow (including ordering and idempotency),
- the staleness bound and the fallback behavior,
- the rebuild procedure and its measured duration,
- the migration and schema-version policy,
- the failure and alerting behavior.

The decision is reviewed like any other boundary. A projection that appears
inside a handler without this record is a defect.

## 10. Requirement map

| Requirement | What it requires | Where this playbook applies it | Executable evidence |
| --- | --- | --- | --- |
| **Separate reads from writes with CQRS** | Commands mutate through narrow command handlers and write ports; queries return read models through separate query ports and never mutate; handlers are injected at composition roots; read models may be in-process projections; a separate read store requires its own decision | Sections 1-6 and 9 | `src/OcFleet.Core/FleetCommands.cs`, `src/OcFleet.Core/FleetReadModels.cs`, `src/OcFleet.Cli/Program.cs`, `plugin/src/ports.ts`, `plugin/src/server.ts`; `tests/OcFleet.Tests/ArchitectureGuardrailTests.cs` |
| **Depend on narrow abstractions and compose at entry points** | Production code depends on narrow abstractions at external boundaries; implementation choices live at composition roots; inject collaborators; no service locator, singleton, static mutable state, or inheritance-based reuse; wrap third-party APIs and test the adapter at the real boundary | Sections 5 and 6 | The ports and adapters in `src/OcFleet.Core/FleetReadModels.cs` and `src/OcFleet.Core/FleetCommands.cs`; the composition in `src/OcFleet.Cli/Composition.cs` and `src/OcFleet.Cli/Program.cs`; the wrapped host in `plugin/src/ports.ts`; the pure-core/adapter split in `plugin/boundary-manifest.json`, `plugin/eslint.config.js`, and `plugin/test/boundary-guard.test.ts`; the guardrail's concrete-implementer and dependency checks in `tests/OcFleet.Tests/ArchitectureGuardrailTests.cs` |
| **Classify boundary tests** | Every new or changed test is exactly one of state-based unit/microtest, collaboration, contract, or true external-boundary integration; integration tests stay thin; contract tests check semantics; do not mock unowned types | Section 7 | `tests/OcFleet.Tests/BoardCommandCoverageTests.cs`, `tests/OcFleet.Tests/BoardQueryCoverageTests.cs`, `tests/OcFleet.Tests/ArchitectureGuardrailTests.cs`, `plugin/test/contracts/session-client.ts`, `plugin/test/contracts/README.md` |

## 11. Applying the playbook to a new system

1. **Classify the operation.** Command or query. If both, split it.
2. **Name the port after the use case.** Keep the read and write halves separate
   even when one adapter will implement both.
3. **Write the handler.** One side's ports only. Delegate the work; do not
   construct a store.
4. **Return the right type.** A changed entity or status for a command; an
   immutable read model for a query.
5. **Wire it at the composition root.** Choose the adapter there, not in the
   handler.
6. **Test by kind.** State-based and collaboration tests over owned doubles;
   contract tests for every implementation clients can receive; a thin
   integration test only at a real boundary.
7. **Add the guard.** Pin the handler and port in the architecture test, or add
   the contract suite and compile-time conformance check in a typed language
   without reflection.
8. **Decide on a read store.** Default to in-process. Add a separate store only
   when Section 9 is satisfied and recorded.
9. **Document the slice.** Update the project's CQRS documentation with the new
   handler, port, and read model.

### Review checklist

- Can every handler be classified as a command handler or a query handler?
- Does every query handler depend only on read ports?
- Does every command handler have at least one write port, with no query or
  concrete-store dependency?
- Are the handlers constructed only at composition roots?
- Is each read model immutable and free of the write API?
- Is each new or changed test classified as exactly one boundary kind?
- Does every collaboration stub or expectation have a backing contract case?
- Was a separate read store introduced without the Section 9 decision?
- Did the guard's probe tests and pinned set stay green?

## 12. Evidence index

Repository-relative files that back the claims in this playbook:

- `src/OcFleet.Core/FleetCommands.cs` — `IBoardWritePort`,
  `BoardCommandHandler`, `FleetBoardWriteAdapter`.
- `src/OcFleet.Core/FleetReadModels.cs` — board read models,
  `IBoardReadPort`, `BoardQueryHandler`, `FleetBoardReadAdapter`.
- `src/OcFleet.Core/FleetDeliveries.cs` — `FleetDeliveries` implementing both
  delivery port halves; `DeliveryQueryHandler` and
  `DeliveryStateCommandHandler` receiving one half each.
- `src/OcFleet.Core/FleetSync.cs` — `SyncQueryHandler` over query ports and
  `SyncCommandHandler` over command plus coordination ports.
- `src/OcFleet.Cli/Composition.cs` and `src/OcFleet.Cli/Program.cs` — CLI
  composition roots and handler wiring.
- `src/OcFleet.Engine/Composition.cs` and `src/OcFleet.Engine/Program.cs` —
  engine composition roots.
- `plugin/src/ports.ts` — `SessionQuery`, `SessionCommand`, `SessionHost`,
  `createSessionClient`, and the Node adapters.
- `plugin/src/server.ts` — `setupFleetServer` and `serverDeps` composition.
- `plugin/boundary-manifest.json`, `plugin/eslint.config.js`, and
  `plugin/test/boundary-guard.test.ts` — pure-core versus adapter classification
  and the lint rule that keeps effects at the boundary.
- `tests/OcFleet.Tests/ArchitectureGuardrailTests.cs` — reflection guardrail,
  pinned handler set, and probe tests.
- `tests/OcFleet.Tests/BoardCommandCoverageTests.cs` and
  `tests/OcFleet.Tests/BoardQueryCoverageTests.cs` — collaboration, contract,
  and state-based tests for the board slices.
- `tests/OcFleet.Tests/BoardStoreTests.cs` — real SQLite boundary tests.
- `plugin/test/contracts/session-client.ts` and
  `plugin/test/contracts/README.md` — session contract suite, crash-test double,
  SDK conformance, and the collaboration/contract correspondence rule.
- `plugin/test/boundary-guard.test.ts` — contract tests for the boundary
  manifest and the production ESLint rule set.
- `docs/TESTING.md` — the four boundary test kinds and the DIP doctrine.
