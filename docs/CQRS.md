# Command/query separation (CQRS)

Audience: oc-fleet contributors, reviewers, and verifiers adding or changing
handlers, ports, or persistence. This document records how the oc-fleet
codebase separates read paths from write paths, how handlers are wired, and
how the guardrail in `tests/OcFleet.Tests/ArchitectureGuardrailTests.cs` keeps
the separation from eroding. It is normative for new and changed code, together
with [TESTING.md](TESTING.md). For a portable, project-neutral version of the
same practices, see [CQRS-PLAYBOOK.md](CQRS-PLAYBOOK.md); for a runnable C# and
TypeScript example, see
[the CQRS reference skeleton](examples/cqrs-skeleton/README.md).

CQRS here means a narrow, in-process split, not an event-sourced system and not
a second architecture layered beside the testing program. Commands mutate state
through command handlers and write ports. Queries return read models through
query handlers and read ports. A query handler has no write path at all. A
command handler reaches state only through a narrow write port; the deliberate
sync exception is described under "Ports and shared stores".

## The two paths

### Commands

A command changes state and returns the resulting entity or status. Every
command handler depends on a narrow write port and delegates the mutation to
it:

| Handler | Port | Mutation surface |
| --- | --- | --- |
| `BoardCommandHandler` | `IBoardWritePort` | add, update, refine, claim, submit, finish, archive, block |
| `DeliveryStateCommandHandler` | `IDeliveryWritePort` | save and update persisted delivery state |
| `DeliveryCommandHandler` | `IDeliveryCommandPort` | deliver, refresh, record review, merge |
| `BoardTaskCommandHandler` (CLI) | `IBoardTaskCommandPort` | dependency, session, lease, review, verification, integration, recovery, garbage collection, unblock, retry, assumptions |
| `BoardTaskCommandHandler` (engine) | `IBoardTaskCommandPort` | the CLI set plus attachments, cancel, restore |
| `SyncCommandHandler` | `ISyncCommandStore`, `ISyncWriterFactory`, `ISyncBoardWriter` | sync enable/disable/now, remote and local writes |

A command handler must have at least one command port. It may also receive the
cross-process coordination port (`ISyncLock`) that neither reads a read model
nor exposes a write path, plus the ambient `IClock` for timestamps. It must not
receive a query port or a concrete board, and no command port may extend a query
port, except for the deliberate sync ports described under "Ports and shared
stores".

### Queries

A query returns a read model and never mutates. Every query handler depends
only on query ports:

| Handler | Port | Read model |
| --- | --- | --- |
| `BoardQueryHandler` | `IBoardReadPort` | `BoardStatusReadModel`, `TaskListReadModel`, `TaskDetailReadModel`, `BoardTasksReadModel` |
| `DeliveryQueryHandler` | `IDeliveryReadPort` | `DeliveryStatusReadModel`, `DeliveryListReadModel` |
| `SyncQueryHandler` | `ISyncQueryStore`, `ISyncReaderFactory`, `ISyncBoardReader` | `SyncPlanReadModel`, `SyncStatusReadModel` |
| `BoardMetricsQueryHandler` (CLI) | `IBoardMetricsReadPort` | `StatsResult`, assumptions |
| `BoardDetailQueryHandler` (engine) | `IBoardDetailReadPort` | statistics, assumptions, attachments |

A query handler must not depend on a write port, a command handler, or a
concrete store. The rule is enforced on constructor dependencies, so a query
handler cannot acquire a write path by injection.

### Logging write path

Structured logging is a write-only command path, not a query path. Producers
depend on the owned `ILogWrite` port: `TryEmit` filters, validates, redacts, and
enqueues a bounded immutable record, and never performs sink I/O or waits on the
queue lock. The collector side depends on the owned `ILogSink` port. Concrete
queue, pipeline, and redaction adapters are wired only at the logging
composition root in `OcFleet.Diagnostics`.

A command or query handler must not take `ILogWrite`, `ILogSink`,
`ILogBuffer`, `ILogMaintenance`, `ILogRefHasher`, `IEngineLog`, or
`IEngineLogIngress`. Logging records are emitted by the producer pipeline
through the owned `ILogWrite` port; a handler is not a logging producer, and
handing it a logging port would let it emit outside its own command or query
path. The collector ports `ILogSink` and `ILogBuffer` remain owner-only as well.
The architecture guardrail rejects any handler that depends on a logging port
and pins `LogPipeline`, `NullLogSink`, `JsonlSegmentSink`, `EngineLog`, and
`EngineLogIngress` to the separate logging-producer rule.

`IEngineLogIngress` is the engine-owned write-only ingress port for external
log batches. It is the single engine holder of both `ILogWrite` and
`ILogRefHasher` for ingestion: `IEngineLogging.Ingest` delegates to it, it
validates a closed bounded request and records against the catalog, hashes raw
workspace/task/session references through `ILogRefHasher`, and calls
`ILogWrite.TryEmit` at most once per record. Query paths and handlers never
receive the ingress port, `ILogWrite`, or `ILogRefHasher`; `ILogQuery` remains
read-only.

#### Engine host composition root

`EngineHost` takes an engine-owned `IEngineLogging` facade, not `ILogWrite`,
`ILogSink`, `ILogBuffer`, `ILogRefHasher`, `IEngineLogIngress`, or
`ILogMaintenance`; the runtime behind the facade owns the one pipeline and the
JSONL store and is built by `Composition.CreateHost`. The `EngineLog` adapter
is the logging producer: it converts host lifecycle, dispatch outcome,
rejection, fallback, and drop accounting into cataloged `LogEventSpec` records
through `ILogWrite`.

The write-only `log_ingest` command is handled by the host request loop before
request dispatch classification, so it never reaches `FleetEngine.Dispatch`
and never emits dispatch, user-action, or rejection records of its own. It
returns counters only, validates the closed bounded batch against the catalog,
stamps engine-owned record fields, and emits records through the engine-owned
`IEngineLogIngress` behind `IEngineLogging.Ingest`; that port is the single
holder of `ILogWrite` and `ILogRefHasher` for ingress. `log_ingest` is not a
query method, and `ping` advertises it additively in its capabilities list
while the engine protocol stays at version 12. A second engine that cannot
acquire the store writer lease keeps its no-op sink, so its ingress reports
`stored: false` and drops records without forwarding or opening a second
writer.

The guardrail classifies `IEngineLog` and `IEngineLogIngress` as logging write
ports and `ILogRefHasher` as a logging port. A query or command handler that
takes any of them is rejected exactly like one that takes `ILogWrite`, and the
engine host composition root is checked separately: it may take `IEngineLogging`
but never a terminal logging port (`ILogWrite`, `ILogSink`, `ILogMaintenance`,
`ILogBuffer`, `ILogSegmentReader`, `ILogQuery`, `ILogRefHasher`, `IEngineLog`,
or `IEngineLogIngress`). `EngineLog` and `EngineLogIngress` are pinned as
logging producers, so they can reach only owned logging ports and the ambient
clock.

`EngineHost` reads requests and dispatches them, then labels each call as a
query or command and writes only the outcome. The generic `tool` wrapper is
labeled by its `params.name` (`fleet_*`) target, so wrapped commands still take
the command observation and wrapped reads stay queries; the wrapper token is
never used to hide a mutation. Each request gets its own correlation context,
and drop totals are reported after each request and at shutdown. The host never
passes the logging facade into the engine graph, so no handler can emit during a
query or mutate state to log. The `OcFleet.Engine` project keeps its reference
to `OcFleet.Core` and adds one approved reference to `OcFleet.Diagnostics` for
the composition root; `OcFleet.Cli` and `OcFleet.Daemon` remain Core-only, and
the entry-point guardrail discovers every executable project and rejects the
diagnostics reference from any project other than the approved engine root.

`ILogQuery` is a separate read-only port that returns immutable `LogPage`
records. It may not emit, start the collector, create or migrate storage, write
health, prune, or touch the board store or EF context. The guardrail in
`LoggingGuardrailTests` scans the query contract and its source, checks that the
producer pipeline implements only the write path, and rejects constructor
dependencies from a query implementation to any logging or board write
dependency. Drop and filter decisions are counted by level and reason; logging
delivery is never a correctness dependency.

#### Persistent store ports

The collector-side store separates three owned capabilities:

| Port | Direction | Allowed consumer |
| --- | --- | --- |
| `ILogSink` | append and flush | the logging pump only |
| `ILogMaintenance` | seal, retention, housekeeping | the JSONL sink and the collector composition root |
| `ILogSegmentReader` | list, open, read metadata/state | the read-only query adapter |

`ILogMaintenance` is a logging write port. It is never a command port and is
never injected into a command or query handler. `ILogSegmentReader` is a
storage-read adapter dependency, not a handler query port; it is classified in
a separate `QueryAdapterPorts` allowlist together with `LogCatalog` and the
ambient `IClock`. `QueryPorts` remains `ILogQuery` only, so a handler cannot
reach direct segment access or storage write paths through injection.

`JsonlLogQuery` reads `positions.state` before any segment metadata, scans only
durable position runs below the published watermark, and never writes. It may
take only `ILogSegmentReader`, `LogCatalog`, `IClock`, and its store handle.
`FileLogSegmentReader` contains read-only file access; it never creates,
repairs, truncates, renames, or prunes. `JsonlSegmentSink` is the sole writer
and holds the exclusive store lock. The architecture guardrail rejects a query
handler that takes `ILogSegmentReader` or `ILogMaintenance`, a command handler
that takes `ILogMaintenance` or any logging write port, a query adapter that
takes a write port, and a logging producer that reaches the board or a query
port.

### Ports and shared stores

Some adapters expose both halves of one storage mechanism, so each handler sees
only the narrow half it needs:

- `FleetDeliveries` implements `IDeliveryReadPort` and `IDeliveryWritePort`.
- `SyncStoreAccess` wraps `FleetSyncStore` and implements `ISyncCommandStore`,
  which extends `ISyncQueryStore`.
- `SyncBoardAccess` wraps the board source (`IBoardSource`) and implements
  `ISyncBoardWriter`, which extends `ISyncBoardReader`; it opens the concrete
  `FleetBoard` lazily on first use.

The concrete stores do not expose a combined port by themselves: `FleetBoard`
implements only `IDeliveryCommandPort`, and `FleetSyncStore` implements no port
at all. The read, write, task, metrics, and detail adapters used by the CLI and
engine wrap `FleetBoard` the same way. Outside the sync command path, handlers
never receive the concrete adapter or an interface that exposes both halves.

The one deliberate exception is the sync command path. `ISyncCommandStore`,
`ISyncWriterFactory`, and `ISyncBoardWriter` are write ports that extend
`ISyncQueryStore`, `ISyncReaderFactory`, and `ISyncBoardReader` respectively,
and `SyncCommandHandler` is the only handler that receives any of them. They are
still write ports because they expose mutation; a query handler may not depend
on them. The read members exist so the command can validate or discover its own
change without a second dependency, not so a query can reuse the command side.

## Read-model rules

- A read model is an immutable projection: a record or an `IReadOnlyList`
  returned by a query. The current read models are in-process projections built
  from the board, delivery, and sync state on demand.
- A read model may carry domain snapshots such as `FleetTask`, but it must not
  expose the write API, a mutable store, or a connection.
- Queries do not persist, upgrade, or repair state. A query that must write is
  a command with a different name; split it into a command and a query instead.
- Read models are projections, not a second source of truth. A separate read
  store (a denormalized database, a cache with its own lifecycle, or an
  out-of-process projection) is a distinct design decision with its own
  consistency, migration, and failure behavior. It is not introduced as an
  implementation detail of a handler.
- A query may compose several read ports when the projection genuinely needs
  them (`SyncQueryHandler` reads local config, remote state, and local board
  state). Composition is fine; a write dependency is not.

## Composition roots

Handlers are constructed at the composition roots, and the roots pass adapters
into the narrow ports. Entry points wire the object graph and contain no
business logic.

- `src/OcFleet.Core/BoardStore.cs` — `SqliteBoardSource.Open` creates the
  delivery adapter and constructs `DeliveryQueryHandler` and
  `DeliveryStateCommandHandler` over it before constructing `FleetBoard`.
- `src/OcFleet.Cli/Program.cs` — `FleetBoardSource.Open` constructs
  `BoardQueryHandler` over `FleetBoardReadAdapter`, `BoardCommandHandler` over
  `FleetBoardWriteAdapter`, `BoardTaskCommandHandler` over
  `FleetBoardTaskCommandAdapter`, and `BoardMetricsQueryHandler` over
  `FleetBoardMetricsReadAdapter`, then passes the handlers to the dispatch
  facade.
- `src/OcFleet.Engine/Program.cs` — the engine root constructs the same board
  handlers plus `DeliveryQueryHandler`, `DeliveryCommandHandler`, and
  `BoardDetailQueryHandler` over their adapters, then passes them to the engine
  dispatch facade.
- `src/OcFleet.Daemon/Program.cs` — the daemon's status read goes through
  `BoardQueryHandler` over `FleetBoardReadAdapter`; it has no board write path.
- `src/OcFleet.Core/FleetSync.cs` — `FleetSyncService` is the sync composition
  point: it creates `SyncStoreAccess`, a provider factory, and `SyncBoardAccess`,
  receives the injected `IClock` and the lock, then constructs
  `SyncQueryHandler` and `SyncCommandHandler`. Entry points may construct the
  handlers directly; the facade exists only to preserve the older service API.

The dispatch facades (`FleetBoardAdapter` in the CLI and engine) are not
handlers. They map each public operation to exactly one handler and keep reads
and writes on separate branches. A facade must not reach around a handler to a
store.

## Engine request concurrency

The engine host serves queries concurrently and serializes commands. The split
follows the command/query boundary described above.

- **Opt-in.** A request that carries `"concurrent":true` is served on its own
  task. A request without the flag is a barrier: the host first waits for every
  in-flight request, then serves it inline, so a client that predates the flag
  keeps strict first-in, first-out behavior. The `ping` reply advertises the
  `concurrent_requests` capability next to the existing capabilities; the
  protocol number is unchanged.
- **Queries are lock-free.** Every method that `EngineMethods.ClassifyRequest`
  classifies as a query, including `open_attachment`, runs on a fresh,
  short-lived engine from `IEngineFactory.CreateQuery`. That engine owns its
  board handle, revision counter, and peak-hour state, so nothing is shared
  between concurrent queries and the engine needs no locking. Its board is
  opened without a schema upgrade, so a query never takes a write lock; the
  first query for a root waits once, through the command lock, for the command
  engine to initialize the board.
  A restore or import may replace the board, so every root prepares again before
  its next query. The loop stall watchdog is the one piece of in-memory state
  that queries read: it is thread-safe and shared per root between the command
  engine and the query engines, so `status` and `doctor` report the stall the
  command engine recorded.
- **Commands are serialized.** Commands and unknown methods hold a per-root
  lock (`RootGate`) and share one cached engine per root. `restore` and
  `import` run exclusively: they wait for in-flight queries and commands and
  block new ones until they finish. Admission to run exclusively is bounded by one overall deadline, not one per
  permit. A command that cannot get the lock within
  the bounded wait fails with a `busy` error that names the method currently
  running.
- **One writer for output.** A `ResponseWriter` serializes stdout, so each
  response is one whole line even when responses complete out of order. Each
  response carries the request id, and clients match on it. Log ingest and the
  lifecycle tracker use the same gate or thread-safe counters. An unhandled
  exception in a request task still writes an error response, and on end of
  input the host drains in-flight requests before logging stops.

The guardrail tests live in `EngineTests.Concurrency.cs` and `RootGateTests.cs`:
a recording gate proves queries never take the lock and commands always do, a
slow command does not delay parallel queries, responses are whole and one per
id, restore and import wait for queries, and an unflagged request keeps
sequential behavior. `ReadOnlyBoardOpenTests` opens a board without a schema
upgrade beside a held write connection. A change that alters this routing must
update those tests deliberately.

## Guardrail

`ArchitectureGuardrailTests` enforces the boundary with reflection over the
production assemblies:

1. Every query handler's constructor dependencies must be query ports.
2. Every command handler must have at least one command port and may add only
   command or coordination ports; a logging port fails the handler rule.
   Logging ports include `ILogWrite`, `ILogSink`, `ILogMaintenance`, `ILogBuffer`,
   `ILogRedactor`, `ILogRefHasher`, `IEngineLog`, and `IEngineLogIngress`.
3. The handler set and the coordination-port consumers are pinned. A production
   type is guardrail-relevant when its name ends in `CommandHandler` or
   `QueryHandler`, or when its constructor takes a query, command, or
   coordination port. Every relevant type must be one of the classified
   handlers, or one of the pinned coordination consumers (`FleetSyncService`,
   `GithubKanbanProvider`). A type that declares its role by name suffix is
   discovered even when it takes only concrete stores, so a new
   `*CommandHandler` or `*QueryHandler` cannot enter unclassified. A type with
   neither shape, such as `FooHandler` taking only `FleetBoard`, is outside this
   check; the guard does not infer a handler role from method shapes. A pinned
   coordination consumer may take coordination ports but not query or command
   ports.
4. Every catalog port must be implemented by a concrete production type: the
   port interface itself and an abstract class do not count, so the catalog
   cannot become a list of dead types.
5. Composition roots are checked separately: the engine host may take the
   `IEngineLogging` facade but never a terminal logging port, including
   `IEngineLogIngress` and `ILogRefHasher`.

The dependency rule is behavior-based, not a naming convention. It inspects the
actual constructor dependency graph, and the deliberate probe types run through
the same rule functions: a query handler that depends on `IBoardWritePort`
fails, a command handler that depends on `FleetBoard` instead of a write port
fails, a pinned coordination consumer that depends on a query or command port
fails, a handler that depends on `ILogWrite`, `ILogSink`, or `ILogBuffer` fails,
a catalog port with no concrete implementer fails, and a type named
`*CommandHandler` whose constructor takes only a concrete store fails the
pinned-set check. Negative controls show that a query handler over a read port
and a command handler over a write port pass. Names are used only to recognize a
handler role for the pinned-set gate; the pass/fail dependency check reads the
constructor graph. If the guard is ever weakened, those probes fail first.

The guard has a deliberate limit: it sees constructor wiring, not method
bodies, fields set outside the constructor, reflection, or a service locator.
Those cases remain review territory, as they do for the other architecture
tests. The narrow catalog is also a review gate: a new port or handler is a
design decision that must be added to the catalog and to this document.

## Relationship to the boundary-testing and DIP program

CQRS is adopted with the boundary-testing and Dependency Inversion Principle
(DIP) program described in [TESTING.md](TESTING.md), not as a parallel
architecture. The same dependency direction serves both:

- **Ports at the boundary.** A handler depends on a narrow abstraction
  (`IBoardReadPort`, `IBoardWritePort`, and their siblings); the adapter owns
  the third-party or persistence detail. This is the DIP rule applied to the
  read and write sides.
- **Composition at the entry point.** The composition roots listed above are
  the only place that chooses concrete adapters and constructs handlers. This
  is the DIP rule that pushes implementation choices up the call stack.
- **Four boundary test kinds.** Handler behavior is tested with state-based
  microtests and collaboration tests over the narrow ports, with doubles that
  are backed by the shared contract suites under
  `tests/OcFleet.Tests/Contracts/`. Adapters are tested at the real boundary.
  The guardrail itself is a state-based unit test over the production metadata.
- **No integrated tests for basic correctness.** A handler test that needs a
  real board, a real sync store, or a real remote provider is not testing the
  handler; it is testing several non-trivial behaviors at once. Use the port
  doubles and the contract suites instead.

The same separation applies to any repository, not only oc-fleet. This document
describes the concrete oc-fleet implementation and
[CQRS-PLAYBOOK.md](CQRS-PLAYBOOK.md) is the portable, language-agnostic form.
Both share the vocabulary and the four test kinds.

## CQRS declarations for a change

The vocabulary and tools differ per language and framework, but the separation
is the same. A qualifying change records its boundary through a short
declaration instead of a separate design document. The runnable
[reference skeleton](examples/cqrs-skeleton/README.md) shows the ports,
handlers, and guardrails in C# and TypeScript.

### When the declaration is required

A change declares CQRS when it adds or changes a read path, a write path, or
persistent state in any system. That includes a new endpoint that persists, a
background job that repairs data, a migration, a cache, a queue consumer, and a
report that reads stored state.

A change records `CQRS: not applicable — <reason>` only when it changes no read
path, write path, or persistence: for example documentation, copy, styling,
build metadata, or a pure refactor that moves no state. An investigation that
changes no files takes the same exemption with a one-line reason. The reason
states why the change touches none of those paths; it is not a checklist. Do
not add a declaration to every change, and do not treat "not applicable" as a
judgment call that needs a reviewer debate when the diff plainly changes none
of them.

### The declaration

Put this block in the change description or task, next to its acceptance
criteria. Keep it to one line per field. All four fields are required for a
qualifying change. Use the repository's own words for handlers and ports; C#
is not required.

```text
CQRS:
Read/write impact: <state read; state mutated; external calls that read vs write>
Command/query boundary: <commands and their write port; queries and their read port>
Read-model plan: <projection shape and source; freshness; separate read store? no, or its own change>
Guardrail: <test or check that proves queries cannot write and commands use the write port>
```

- **Read/write impact** names the state, not the framework: the table, file,
  service, or queue that is read and the one that is mutated. "The dashboard
  reads order status" and "the checkout writes an order row" are enough.
- **Command/query boundary** names each command and the narrow write port it
  goes through, and each query and the read port it goes through. A module-level
  function, interface, trait, or protocol counts as a port when it is the only
  way the handler reaches the store. Queries may compose several read ports;
  they may not hold a write dependency.
- **Read-model plan** states the projection returned by the query, where it is
  built from, and whether it is fresh or derived. An in-process projection is
  the default. A separate read store, cache, or out-of-process projection is its
  own change with its own consistency and migration decisions; it is never
  added as a detail of a handler.
- **Guardrail** names the check that keeps the split from eroding. In a
  repository with architecture tests, that is the existing guardrail test plus
  any new assertion. In a repository without one, it is the smallest
  focused test that fails if a query gains a write dependency or a command
  bypasses its write port. A manual review is accepted only when no
  automatable check is practical, and the reviewer records why.

Use explicit entries when one side does not exist. A read-only endpoint still
fills all four fields: it names the state and read path, records "no write path"
(or "no commands") in the relevant fields, describes the read model, and names
the guardrail. A write-only job does the same in reverse. Risk changes how much
detail each line needs, not how many fields are present.

### Example declaration

A TypeScript storefront service adds an order-status endpoint and a cancellation
command. Its change description carries:

```text
CQRS:
Read/write impact: reads the order row and the fulfilment events; writes the
  order status and an audit row; the payment provider call is a write when
  cancelling.
Command/query boundary: CancelOrderCommand -> OrderWritePort (cancel, append
  audit); GetOrderStatusQuery -> OrderReadPort (order row, fulfilment events).
  The query handler takes only OrderReadPort.
Read-model plan: OrderStatusView { id, status, updatedAt, history } built from
  the order row and fulfilment events on demand; no separate read store.
Guardrail: tests/architecture/order-ports.test.ts fails if a query handler
  imports a write module, and the cancellation test asserts the write port is
  the only mutation path.
```

The same shape works in Go (`OrderWritePort` interface), Python (a protocol), or
Rust (a trait): the declaration names the boundary, not a framework.

### Reviewer and verifier responsibilities

#### Reviewer

A reviewer compares the declaration with the diff and records one of:

- **Accept**: the diff matches the declared boundary, the query path has no
  write dependency, the command path reaches state only through its write port,
  and the named guardrail exists and covers the split.
- **Block**: a query handler imports or injects a write port, repository,
  or store write method; a command handler writes through a concrete store,
  ORM session, or third-party client without its write port; the read model
  exposes mutation; or a change with a write path has no guardrail and no
  recorded reason.

Worked example. A pull request declares `GetOrderStatusQuery ->
OrderReadPort`, but the diff imports `orderRepository.save` inside the query
handler to backfill a missing status. That is a query-to-write dependency. The
reviewer blocks with the file and line, asks for the backfill to move to a
command (or to a migration), and does not accept "it only writes on a cache
miss" as an exception: a query that must write is a command with a different
name. A second example: a command handler is declared over `OrderWritePort`, but
the diff opens its own database client. The write port is bypassed, so the
reviewer blocks and points at the composition root where the port is wired.

#### Verifier

Verification does not re-review the design. It runs the declared guardrail
command and confirms the architecture test or focused test is present and
green, then reports the exact command and exit code. For a change that declares
a write path, a missing or skipped guardrail is a blocking failure, not a note.

## Changing a slice

When a new read or write operation is needed:

1. Decide whether it is a command or a query. A command mutates and returns the
   changed entity; a query returns a read model and does not mutate.
2. Add or extend a narrow port. Keep the read and write halves separate even
   when one adapter implements both.
3. Add the handler and wire it at the composition root. Do not construct a
   store inside a handler.
4. Test the handler with a port double, backed by a contract test for that
   port. Test the adapter at the real boundary.
5. Add the handler and any new port to the guardrail catalog and update this
   document.
6. Run the full gates: `dotnet restore --locked-mode`, the Release build,
   `dotnet format --verify-no-changes`, the test suite, and the coverage gate.

The [reference skeleton](examples/cqrs-skeleton/README.md) is a runnable
example of this sequence in C# and TypeScript with its own tests and coverage
thresholds. It is documentation, not part of the product solution or coverage
denominator.
