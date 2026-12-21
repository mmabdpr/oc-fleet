# Testing doctrine

Audience: oc-fleet contributors and reviewers writing or changing production
code and tests. This document records the testing and dependency-inversion
doctrine the project uses. It is normative for new and changed tests and for
production code that those tests exercise. It follows J.B. Rainsberger's
boundary-test series and Dependency Inversion Principle (DIP) series; the
primary sources are listed at the end.

The short version:

- Write programmer tests for programmer confidence and design feedback; write
  customer tests for customer confidence. Do not ask one suite to do both jobs.
- Prefer microtests, collaboration tests, and contract tests. Keep true
  external-boundary integration tests thin.
- Do not use integrated tests to check the basic correctness of our own code.
- Do not mock types we do not own; wrap them in narrow ports and test the
  adapter at the real boundary.
- Inject collaborators at the composition root. Do not use service locators,
  singletons, static mutable state, or inheritance-based reuse.
- One hundred percent metric coverage is a floor, not a substitute for behavior
  coverage.

## Programmer tests and customer tests

Tests are classified by purpose, not by scope or tooling.

**Programmer tests** give the programmers confidence that the code does what
they think they asked it to do. They are where design feedback comes from:
awkward setup, hidden dependencies, and hard-to-name assertions are signals
about the production design. Microtests, collaboration tests, and contract
tests are programmer tests.

**Customer tests** give the customer confidence that the features they asked
for are present. They are allowed to run end to end, because their purpose is
acceptance and shared understanding, not design feedback. A failing customer
test should usually mean a difference in understanding about the business
problem, not an undetected defect in our own basic correctness.

Do not use the same suite for both purposes. A suite optimized for customer
confidence is too coarse and too slow to drive the design; a suite optimized
for programmer feedback does not prove that the feature is the one the customer
wanted.

## Integrated tests versus integration tests

The words are not interchangeable.

- An **integration test** exercises the integration between parts or layers of
  the system. It is a legitimate test at a real boundary.
- An **integrated test** is a test whose success or failure depends on more
  than one non-trivial behavior. Using integrated tests to check the basic
  correctness of our own components is the integrated tests scam: it hides
  design problems, duplicates setup, makes failures hard to localize, and
  produces slow, brittle suites that still miss behavior.

Programmer confidence comes from microtests, collaboration tests, and contract
tests. Customer tests may be end to end, but they are not evidence that our
components are basically correct. A small number of true external-boundary
integration tests is expected and healthy; an ever-growing integrated suite used
as a safety net for our own code is not.

## The four boundary test kinds

Every new or changed test must be classified as one of these kinds. A test file
or suite may contain several kinds, but each test has one purpose.

### 1. State-based unit test (microtest)

Exercises one behavior of one subject through its public interface. Inputs go
in, observable outcomes come out. Collaborators are either absent or replaced
with simple, deterministic doubles whose behavior is irrelevant to the
assertion. The test asserts on returned values or observable state, not on
which internal methods were called.

Use microtests for calculations, decisions, parsing, validation, state
transitions, and error mapping that can be exercised without crossing a
boundary. This is the default kind.

### 2. Collaboration test

Exercises how a client talks to its collaborators. The subject under test is
the client; its neighbors are replaced with stubs, expectations, spies, or
lightweight implementations. The test documents the client's side of the
conversation: which messages it sends, with which inputs, and how it reacts to
the results it receives.

A collaboration test does not prove that the supplier behaves as assumed. That
is the contract test's job. A stub or expectation in a collaboration test is a
claim about a contract, and the claim must be backed by a corresponding contract
test.

### 3. Contract test

Documents the semantic behavior that clients rely on from a supplier. The
contract includes both syntax (names, parameter and return types, declared
errors) and semantics (how inputs map to outputs, which side effects are
expected or permitted, and when errors are raised). Syntax is often checked by
the compiler; contract tests must check the semantics, not merely that a method
exists.

Run contract tests against every implementation that clients can receive,
including production adapters and the test doubles used in collaboration tests.
A contract test should be written so that the same expectations apply to all
implementations of the port. A test that only passes for one implementation is
an implementation test, not a contract test.

### 4. True external-boundary integration test

Exercises a real third-party or system boundary: a database driver, an HTTP
client, a filesystem API, a process boundary, a message broker, or a platform
SDK. These tests are thin. They exist to prove that our adapter and our
understanding of the external system are correct, not to prove our business
logic.

Wrap the third-party API in a narrow port owned by the project, implement the
port in an adapter, and keep the integration test at the adapter. The rest of
the system depends on the port and is tested with microtests, collaboration
tests, and contract tests. Integration tests are not a substitute for those,
and they are never added merely to raise coverage.

An **integrated test** is not a fifth kind to reach for when the four kinds feel
inconvenient. If a test's result depends on several non-trivial behaviors of our
own code, split it until each behavior has its own focused test.

## The collaboration/contract correspondence rule

Collaboration tests and contract tests check each other. Maintain the
correspondence by hand; no tool can infer the semantics for us.

- A **stub** in a collaboration test corresponds to the **expected result of an
  assertion** in a contract test. When a collaboration test stubs a supplier to
  return a value, a contract test should assert that the supplier returns that
  value for the same class of input.
- An **expectation** in a collaboration test corresponds to the **action** of a
  contract test. When a collaboration test expects a supplier to receive a
  message, a contract test should describe what happens when the supplier
  receives that message with those inputs.
- The correspondence works in both directions. A contract test's asserted
  result is safe to stub; a contract test's action is safe to expect.

Parameters do not have to match byte for byte, but they must come from the same
equivalence class. When unsure, start by matching the contract test's values
exactly.

If you cannot state the contract test that corresponds to a stub or an
expectation, you have found an unverified assumption. Write the contract test,
or record the risk explicitly. Do not let test doubles drift away from the real
supplier's behavior.

## Types we do not own, and crash-test dummies

**Do not mock types we do not own.** Third-party interfaces are often wide,
internally inconsistent, or free to change. Mocking them couples our tests to
their implementation details and produces brittle tests that fail for reasons
unrelated to our behavior. Instead:

1. Define a narrow port that expresses only the behavior our code needs.
2. Implement it in an adapter that calls the third-party API.
3. Test the adapter with a thin integration test at the real boundary.
4. Test the rest of the system against the port with collaboration and contract
   tests.

For failure paths, use a **crash-test dummy**: a test double whose methods
intentionally raise the errors the real supplier can raise. An in-memory
supplier cannot fail the way a database or network supplier can, so do not
distort it to simulate failure. Use a separate dummy for the failure path.

No single double must implement the entire contract. The doubles used across a
suite must collectively cover the parts of the contract that clients rely on.
Happy-path and failure-path doubles should be disjoint and must not contradict
each other. Prefer a purpose-built dummy over subclassing a working double and
overriding one method to throw.

## Contracts are negotiated understandings

A software contract is a record of an understanding about what each part of the
system can expect from the others. It is not a legal weapon and it is not
permanent. It documents the most recent decision and gives the next change a
starting point.

A good contract makes the stable parts of the design visible, exposes
unhealthy dependencies, and shows the cost of changing a boundary. When the
understanding changes, update the contract test and the collaboration tests
together. Treating a contract as an unchangeable commitment turns a design aid
into a source of unplanned work.

## Coverage is a floor, not behavior coverage

Coverage is enforced at 100% for every metric on hand-written product code:
line, statement, branch, function, and method as applicable to the language.
The exact commands, the documented generated-code exclusions, and the negative
proof live in [COVERAGE.md](COVERAGE.md).

Metric coverage is a separate floor. It proves that a line or branch executed,
not that the behavior is correct, meaningful, or protected against regression.
A suite can reach 100% while asserting almost nothing. Conversely, behavior
coverage can be strong while a metric gap points at dead or untested code.

Therefore:

- Write tests for behavior first; use coverage to find gaps, not to define the
  test list.
- Never add an integrated test solely to raise a coverage number.
- Prefer refactoring production code to make behavior testable over adding
  coverage exclusions. Exclusions are limited to documented generated code and
  unavoidable platform shims, never hand-written code.
- Every test follows Arrange-Act-Assert: arrange the fixture and inputs, perform
  exactly the behavior under test in one Act, and assert the observable outcome.
  Split a test when it needs more than one Act or asserts unrelated behaviors.

## Dependency inversion principles

The project follows the Dependency Inversion Principle: high-level policy does
not depend on low-level detail; both depend on abstractions. Details are pushed
up toward the client and generic patterns down toward the supplier.

### Composition roots and injection

Entry points are **composition roots**. They wire the object graph, choose
implementations, and contain no business logic. Everything below the entry point
receives its collaborators through its interface; it does not construct
services, look them up, or reach for global state.

Push `new` up the call stack until implementation choices collect at the entry
point. This makes duplication visible, keeps dependencies explicit, and leaves
a loosely coupled network of narrow abstractions with well-understood contracts.

Do not use:

- **service locators** — they hide dependencies and make behavior depend on
  ambient state;
- **singletons or static mutable state** — they hide lifetime and coupling, and
  make tests order-dependent;
- **inheritance-based reuse** — subclassing to share code couples the subclass
  to the superclass's implementation and creates fragile hierarchies. Compose
  instead.

### Narrow ports and adapters

Depend on the narrowest abstraction that expresses what the code needs, not on
a wide third-party interface. Put the adapter at the boundary, test it at the
real boundary, and keep the port small enough that contract tests can describe
its semantics completely.

### The granularity ladder

When deciding where a dependency should enter, use this ladder in order:

1. **Inject at the method when in doubt.** Pass the dependency directly to the
   method that needs it. This is the smallest commitment and the easiest to
   change.
2. **Promote to the constructor when shared.** Move the parameter to the
   constructor only when multiple methods of the same class use the same
   dependency.
3. **Split the class rather than bundle a context object.** If the constructor
   parameter list becomes uncomfortable, or the same dependency arrives through
   two object-graph routes, or the class uses groups of dependencies at
   different times, split the class so that each new class receives only its
   own cohesive group. Do not create a grab-bag context object to avoid the
   split.

**Setter injection is a transient refactoring step**, not a destination. It can
help while moving a dependency from a hidden construction site to a method or
constructor parameter, but leaving it in place hides the dependency and permits
invalid object states.

### The container is optional

A dependency injection container is an optional, emergent artifact of
deduplicating the entry point: first push `new` to the composition root, then
remove duplication there by instantiating common objects once, extracting
implementation choices into a lookup table, and externalizing that table if
useful. The container may never be called from production code; it is a
composition-root detail, not a service locator. A project can compose its graph
by hand and remain entirely healthy.

### Inheritance extraction is a design probe

Extracting a superclass can be a useful temporary probe: it reveals what the
subclasses have in common, which parameters differ, which hooks are empty, and
where the abstraction wants to go. It is not a reuse mechanism. Once the probe
has shown the real abstraction, replace the hierarchy with composition,
delegation, or an event/listener mechanism. Do not keep an inheritance
relationship whose only purpose is sharing code.

### No test-only singleton setters as a final design

Making a singleton's instance writable only for tests, or adding a test-only
setter to swap a global dependency, is not a design. It complicates the
production type to work around hidden coupling. At most it is an intermediate
refactoring step; the destination is an injected collaborator at the
composition root.

### Assertion independence and the missing-abstraction heuristic

Multiple assertions in one test are acceptable only when they check one tightly
related outcome. When assertions check loosely related things, they act as
integrated tests for multiple behaviors.

Use this heuristic:

1. Look for a test with multiple assertions.
2. Move the assertions to the bottom of the test. If they cannot all go at the
   bottom, the test has more than one Act; split it.
3. Extract the assertions into one method and count the objects it uses.
4. If it uses more than one object, the assertions are probably unrelated;
   split them and split the test.
5. If it uses one object, try to name the value or concept the assertions
   collectively check. A good name means you have found a missing abstraction in
   the production design. No good name means the assertions are too loosely
   related; split them.

The heuristic is a design tool, not a style rule. Its purpose is to surface
missing abstractions and to keep each test focused on one behavior.

## Applying the doctrine in this repository

- C# tests live under `tests/`; plugin tests live under `plugin/test`.
- Every new or changed test is classified as state-based unit/microtest,
  collaboration, contract, or true external-boundary integration.
- Contract tests describe semantics that clients rely on. Signature-only tests
  are not contract tests.
- Tests that use a test double state which contract test backs the stub or
  expectation.
- Integration tests are thin and live at real boundaries. They do not verify our
  own components' basic correctness.
- Every test follows Arrange-Act-Assert with one Act.
- Production code that is hard to test is refactored toward injected
  collaborators and narrow ports; it is not hidden behind coverage exclusions.

The pull request template asks for the test kind and the boundary rationale.
Reviewers reject a test that cannot be classified, a collaboration test whose
stub has no corresponding contract test, a mock of an unowned type, and an
integrated test used for our own basic correctness.

### Logging gates and process verification

The logging test suite applies those boundary rules as follows:

- `LoggingRealSinkStressTests` uses real adapters on temporary roots:
  `LoggingComposition.CreatePipeline` writes through `LogStoreComposition.Create`
  and reads back through `ILogQuery.ReadPage`. Its concurrent producers,
  mixed-severity ordering, bounded queue, drop counters, and read-path byte
  stability tests are collaboration/stress tests. Its read-only directory,
  store-root-replaced-by-file, and tiny-retention-pressure cases are true
  external-boundary integration tests because they inject real filesystem
  faults and assert only that the producer path does not throw while the sink
  failure is counted. No unowned filesystem or process type is mocked.
- `LoggingBenchmarkTests` and `LogStorageBenchmarkTests` are benchmark tests.
  They assert CPU, memory, queue, segment, and throughput budgets under the
  `Category=Benchmark` trait. CI runs the default ceilings and requires at
  least one recorded test; the strict budgets run only on the dedicated
  performance runner behind `OC_FLEET_STRICT_PERF=1` and
  `OC_FLEET_STRICT_STORAGE_PERF=1`.
- `EngineLoggingProcessTests` is a true external-boundary integration test. It
  starts the built `oc-fleet-engine.dll` over stdio with isolated `HOME` and
  `XDG_STATE_HOME`, sends one query and one command, asserts exit zero, and
  reopens the resolved default store through `LogStoreComposition.Create(...)`
  and `ILogQuery.ReadPage` to assert the persisted debug dispatch record. It
  proves the default local engine logging path without inventing a query
  command; the process case is skipped on Windows where the default root is
  local application data.

The plugin logging suites run in the host-safe `npm test` gate.
`plugin-log.test.ts` is a state-based unit suite for catalog validation and the
bounded `PluginLog` producer, plus token normalization and `tracedPort`
decorator behavior. `logging-boundary-manifest.test.ts` is a contract suite that
derives every registered RPC method and GUI/TUI UI action, fails on a missing or
stale manifest entry, and validates each mapped catalog event; negative probes
prove missing RPC/UI entries and newly emitted actions are detected.
`logging-guardrails.test.ts` adds a collaboration test proving a query RPC stays
mutation-free and logs only through `PluginLog`, and a contract source
guardrail rejecting manual `plugin.port.call` emissions and direct engine port
calls that bypass `tracedPort`. `boundary-guard.test.ts` keeps the pure-core
boundary explicit: every source module is classified, ESLint rejects Node and
host imports, and a contract guardrail rejects pure-core runtime imports
outside the pure-core set while allowing only type-only references to owned
ports. Negative probes cover both unowned package imports and runtime adapter
coupling.

The blocked-sink logging benchmark uses the owned `TestLogSink` double, whose
append failure, gate, and flush behavior is backed by the existing logging
pipeline contract suite; the new tests add no unowned doubles and no new fake
sink behavior. See `docs/LOGGING.md` for the budgets, failure accounting,
retention controls, and exact CI and strict gate commands.

## Real TUI interaction harness

The TUI interaction harness drives the actual plugin TUI through a real
pseudoterminal and terminal emulator. It exists for interaction behavior that a
jsdom render test cannot observe: mouse press and release routing, host dialog
dismissal, keyboard dispatch through the OpenTUI key handler, focus changes, and
layout-dependent clicks. Mouse, keyboard, focus, popover, panel, and sorting
changes need interaction-level coverage here; unit and component tests remain
the first place for state and collaboration coverage.

The harness lives under `plugin/test/e2e/`:

- `harness/input.ts` encodes terminal keyboard bytes and SGR mouse press/release
  sequences (`M` for press, `m` for release) at 1-based terminal cells.
- `harness/pty.ts` defines the owned `TerminalProcess` port and the
  `@lydell/node-pty` adapter that spawns a process on a real PTY. The port takes
  a `graceful` or `force` termination mode. On POSIX the adapter spawns a small
  supervisor process through node-pty and gives it a per-spawn Unix-domain
  control socket in a private temporary directory whose path is kept under the
  platform socket-path limit, falling back to short system temp roots when the
  configured temp directory is too long. On Windows the same supervisor runs
  over a per-spawn named pipe. The supervisor owns the target process through
  Node's `ChildProcess` handle, which is acquired at spawn while ownership is
  guaranteed, and libuv serializes exit and reaping with the event loop. The
  harness sends a single-character command over the control channel, the
  supervisor maps it to `SIGTERM` or `SIGKILL` on its directly owned child
  handle, and reports the target's actual exit code or terminating signal back
  over the channel. Reporting the status over the channel preserves signal
  terminations such as `SIGPIPE` even when Node's own signal disposition would
  ignore a re-raised signal. The harness never signals a numeric node-pty PID,
  so there is no observation-to-signal window in which a native reap and PID
  reuse can redirect the signal. Once the child or supervisor has exited, writes
  on the closed control channel cannot reach a reused process, and a termination
  request after the wrapper recorded exit is a no-op. If the supervisor never
  connects, termination commands remain queued and teardown fails when exit
  cannot be confirmed rather than falling back to a numeric PID; if the
  supervisor disconnects without reporting a status, the wrapper falls back to
  the node-pty child exit. The control server handles bind errors and rejects
  channel creation before the PTY launches, and a synchronous PTY launch failure
  unwinds the acquired channel and temporary directory. On Windows the adapter
  selects node-pty's bundled ConPTY path with `useConptyDll: true` for the
  supervisor process; termination reaches the target through the supervisor's
  `ChildProcess` handle, which works before the target emits any output and
  avoids the pinned Windows terminal's deferred `kill()` path. The adapter
  records the target status as soon as the supervisor reports it so later
  termination requests are no-ops, but reports terminal completion only after
  the PTY child exits so node-pty can drain trailing output before consumers
  observe the exit or release their subscriptions. It also exposes `dispose()`
  to release the underlying exit subscription, control channel, and temporary
  socket directory.
- `harness/pty-supervisor.ts` owns the supervisor control protocol: the
  harness-side socket or named-pipe channel that queues or writes termination
  commands and parses reported exit statuses, the supervisor-side control
  client, the adapter around Node's `ChildProcess` handle that maps spawn
  failures to a deterministic exit status, and the supervisor loop that
  translates control commands, forwards signals to its directly owned child,
  kills the child if the control channel closes, stops signaling once the child
  has exited, and reports the child exit status over the control channel before
  closing the channel and exiting. Keeping this protocol in its own owned module
  lets collaboration tests cover the channel and loop deterministically,
  including bind failure, connection loss, status parsing, spawn failures, and
  a child that exits during signal delivery. The supervisor is spawned with the
  Node.js executable that runs the tests and loads this module through Node's
  built-in TypeScript stripping.
- `harness/screen.ts` defines the owned `TerminalScreen` port and the
  `@xterm/headless` adapter that parses PTY output into a readable screen,
  answers terminal capability queries, and locates text with 1-based cell
  coordinates.
- `harness/terminal-host.ts` is the composition root: it launches the host
  fixture with the native Bun executable from the local `bun` package
  (`node_modules/bun/bin/bun.exe`, which is a native executable on every
  platform rather than a shell or batch shim), connects the PTY and terminal
  emulator, buffers terminal query replies produced while the process spawns,
  and exposes `press`, `release`, `click`, `key`, `sync`, `waitForText`, and
  `waitForTextGone` helpers. `sync` sends a synchronization marker and waits
  until the fixture acknowledges that the input was processed and a frame
  painted after that input was presented. Teardown skips termination signals
  once exit is recorded, otherwise asks the process to exit gracefully,
  escalates to a forced kill after the graceful deadline, and fails if exit
  still cannot be confirmed; repeated `dispose()` calls return the same
  shutdown promise, and shutdown releases the process and screen resources.
  `supportsRealTerminalHost` reports whether
  the full real-terminal fixture suite is verified on a platform: macOS and
  Linux are supported, while Windows runs the harness unit, collaboration, and
  adapter contract tests and skips the full OpenTUI/ConPTY fixture suite.
- `harness/sync.ts` owns the OSC request/acknowledgment markers and strips
  acknowledgments from PTY output, holding a split marker until the next chunk.
- `harness/board-data.ts` owns the deterministic read-only board data port used
  by the fixture (tasks, status, loop, stats, quota, and sync data), the mutable
  isolated `createWorkflowBoardPort` fixture used by click-through workflows,
  and the fetch adapter that serves the real OpenCode client's RPC requests
  from those ports without network access.
- `fixtures/tui-host.tsx` is the terminal host fixture. It creates a real
  OpenTUI/Solid renderer, mounts the real OpenCode host providers and context
  factory from the vendored host bundle in `fixtures/opencode-host/`, runs the
  real plugin `setup`, and renders the plugin's `session.panel` slot through the
  upstream slot renderer and `PanelHost` session-panel component. The fixture
  feeds plugin slot registrations into the same reactive registration store
  shape and `resolveSlots` resolver used by the upstream plugin provider, so
  placement selection, slot mounting, and panel lifecycle run the host
  implementation rather than a fixture copy. The fixture opens the initial
  board panel through the plugin context's panel API, and the real
  `PanelProvider` tracks presentation changes requested by the plugin; a
  host-owned status line displays the live panel presentation from `usePanel()`
  so terminal tests can assert the host state alongside plugin output. The
  vendored bundle is a build of OpenCode v2.5.1 `packages/tui/src` (MIT; see
  `fixtures/opencode-host/README.md` and `LICENSE`), so dialog dismissal,
  dialog selection, keymap layers, slot rendering, and panel presentation run
  the host implementation rather than a fixture copy. The fixture supplies
  deterministic board data through the owned read-only port by default and
  through the mutable workflow port when `TUI_HOST_STATE_PATH` is set, plus
  typed adapters for the remaining host services; it does not reimplement board
  rendering or sorting. When `TUI_HOST_STATE_PATH` is set (through the
  `statePath` launch option), the fixture atomically persists its workflow
  snapshot after each port operation so click-through tests can assert
  observable fixture state next to the terminal screen.
  It answers `sync` requests by recording the renderer frame id when the
  request arrives and acknowledging only after a strictly newer frame has been
  presented, so the acknowledged paint started after the input was processed.
- `tui-interaction.test.tsx` contains the true external-boundary integration
  tests. The suite is scoped to the platforms reported by
  `supportsRealTerminalHost` (macOS and Linux), so the documented gates stay
  runnable on Windows while the adapter contract tests still exercise the real
  PTY and terminal emulator there. The integration tests synchronize on the
  frame acknowledgment between a mouse press and its release, and assert
  observable terminal output: the sort dialog stays open after a full press and
  release, a press alone does not open it, selecting an option with the mouse
  or keyboard applies the named sort label and exact card order, and a keyboard
  shortcut toggles both the board view label and the host panel presentation.
  The full-click regression test waits for a frame painted after the release
  before asserting that the dialog remains visible, so a dialog that opens on
  press and is dismissed by the matching release cannot pass on the pre-release
  frame. The keyboard test arranges focus on the intended option, sends Enter
  as its single Act, and checks the resulting sort label and card order. Each
  test uses a 45-second budget above the 15-second PTY wait so a slow failure
  reports the captured terminal screen instead of a generic test timeout.
- `adapters.test.tsx` contains contract tests for the `TerminalScreen` adapter
  against the real headless terminal emulator, including mapping text after a
  wide glyph to its terminal cell column and preserving cursor-created blank
  cells as spaces; collaboration tests for the owned PTY wrapper and spawner,
  including that a termination request is forwarded to the stable termination
  port instead of signaling the node-pty child, that a kill after a confirmed
  exit is a no-op, that an exit during termination delivers one request, that
  supervisor status overrides the supervisor process exit while falling back to
  the PTY child exit when the supervisor disconnects or never connects, that
  Windows launches the supervisor with the bundled ConPTY path and routes
  termination through the supervisor channel, that POSIX launches a supervisor
  with a bounded control-socket path, that a bind failure prevents the PTY
  launch, and that a synchronous launch failure unwinds the channel and
  temporary directory; and true external-boundary integration tests for the
  `TerminalProcess` adapter against a real PTY process, including input/output,
  graceful termination of a child that handles `SIGTERM` with its distinct exit
  code, forced termination of a child that ignores `SIGTERM`, termination of a
  process that stalls before writing any output after the target writes a
  readiness marker outside the PTY (asserting the mapped `SIGKILL` signal exit
  on every platform, since Node reports a successful kill as a signal exit on
  Windows and the supervisor forwards that status), and signal termination of a
  process killed by `SIGPIPE` on POSIX. The mapping unit tests use portable
  `SIGTERM` signal names on every platform, while the real PTY test covers
  `SIGPIPE` on POSIX.
  These thin adapter tests keep the owned adapters covered on every platform,
  including where the full TUI fixture suite is skipped.
- `harness.test.tsx` contains state-based unit tests for input encoding
  (including each named key as its own case), screen text lookup, frame
  acknowledgment scanning, terminal platform support, node-pty spawn option
  platform selection, control-socket path bounding, endpoint cleanup, and
  platform fallback temp-root selection (including deleting an oversized
  directory under a unique test-owned root through the default remover),
  terminal exit status mapping, supervisor configuration parsing, supervisor
  exit-status wire encoding (asserting the newline-terminated wire line) and
  decoding (from literal wire lines), control-command mapping, and deterministic
  board data port fixture queries; and collaboration tests for the board fetch
  adapter against an injected port stub whose `list` result is a
  contract-backed task array.
  `supervisor.test.tsx` contains contract tests for the socket peer fixture;
  collaboration tests for the supervisor control channel (including bind
  failure through the injected server factory, connection loss, status parsing
  from literal wire lines, and disposal), the supervised child adapter
  (including spawn-error mapping), runtime wiring, and the process loop
  (including status reporting asserted as literal newline-terminated wire
  output, that child exit leaves the control channel open until write completion
  closes it and exits the supervisor, and the deterministic regression where the
  child exits during signal delivery); and true external-boundary integration
  tests for the real control socket and supervisor control client. The wire
  format is pinned by the literal encoder and decoder tests in
  `harness.test.tsx`, so the channel and
  loop collaboration tests feed and assert literal wire lines instead of
  round-tripping the production encode and parse helpers. The real-socket
  channel cases (delivering a termination command over a real control socket
  and rejecting channel creation when the endpoint is already bound) live in
  their own real-socket boundary describe, separate from the collaboration
  tests. The real-socket integration
  tests cover control-command delivery, control-data flush, socket bind
  failure, environment removal, spawn failure, child termination, and a kill
  after child exit. The real socket tests use the
  owned `fixtures/socket-peer.ts` peer adapter instead of handling `net.Socket`
  directly, and the adapter allocates its endpoint through the same bounded
  control-socket allocator as the harness, so long temp directories cannot break
  the gate. The bind-failure tests use the peer server to occupy a bounded
  control endpoint and assert that a second bind rejects on both Unix-domain
  sockets and Windows named pipes, so the real bind-error path runs on every
  platform; the peer adapter also cleans up its endpoint when its own bind
  fails. `terminal-host.test.tsx` contains collaboration tests for the
  harness composition root using the owned process and screen ports, including
  idempotent shutdown and screen disposal when process launch fails; the real
  adapters are exercised by the adapter tests and the integration tests above.

The sort-menu mouse-release regression is reproduced by the host dialog
contract: dialog-opening controls must act on mouse release. If a control opens
a dialog on mouse press, the matching release lands on the newly opened dialog
or its backdrop and dismisses it, so the dialog is gone after a full click. The
integration test clicks the column sort label, waits for the frame painted
after the release, and asserts the dialog remains visible. Deterministic
press-only and press-plus-release coverage for the same behavior lives in
`plugin/test/tui.test.tsx` as collaboration and state-based render tests, so the
fast plugin suite localizes the behavior while the PTY test proves the real
terminal path.

## Real Desktop GUI interaction harness

The Desktop GUI interaction harness drives the actual packaged Psychoscript GUI
modules inside a real Chromium-family browser through the Chrome DevTools
Protocol. It complements the jsdom component tests for interactions that depend
on real browser event ordering: opening the board panel through the command
palette, and mouse press/release sorting and dialog interactions.

- `plugin/test/e2e/harness/chrome-host.ts` defines the owned `DesktopGuiHost`
  port and its CDP browser adapter. It launches an isolated browser profile in
  a temporary directory, allocates a loopback debugging port, probes page
  targets, dispatches real CDP mouse press/release/click events, inserts text
  through the browser input path, captures page screenshots, and tears down
  deterministically by closing the socket, waiting for process exit with
  SIGTERM-to-SIGKILL escalation, and removing the profile directory with
  retries.
- `plugin/test/e2e/harness/plugin-host-server.ts` serves the fixture page, the
  actual packaged `plugin/gui` modules, and deterministic board RPC responses
  from the owned board data port over loopback.
- `plugin/test/e2e/fixtures/plugin-host.js` is the browser-side Psychoscript
  host adapter. It emulates the host services the packaged GUI modules expect
  (including prompt, confirm, alert, select, toast, layout, sessions, dialogs,
  and tabs) and loads those modules directly; it is not a replacement for the
  real Desktop host. It renders the task detail dialog as a host-owned overlay
  (`host-dialog-task` with a centered scrollable `host-dialog-task-frame`)
  independent of the board panel, keeps the board mounted for the side layout,
  and exposes a host-dismissal path that clears the dialog and invokes the
  registered dialog `onDismiss` callback, mirroring the Desktop host closing a
  dialog. Its declared plugin contract version is checked against
  `plugin/gui/plugin.toml` so host drift fails the suite. The emulated host
  service surface follows the pinned Psychoscript host contract fixtures under
  `plugin/test/contracts/psychoscript.ts` and
  `plugin/test/support/psychoscript.ts`, including `AddDialog` dialog specs and
  the optional `onDismiss` callback; the registration suite asserts the task
  dialog registers `onDismiss` and the browser fixture host contract suite
  covers host dismissal and reopening without stale detail. Any new host
  service used by the GUI modules needs matching contract coverage.
- `plugin/test/e2e/fixtures/fake-browser.cjs` is a test-only browser process
  double for adapter contract and failure-class coverage (startup failures,
  socket errors, command timeouts, socket close, mouse dispatch validation,
  text input, and screenshot capture), so the browser adapter stays covered even
  on hosts without a browser. `plugin/test/e2e/harness.test.tsx` also covers the
  browser fixture host adapter's observable host-service contract (opening the
  board panel, the sort choices dialog, prompt input/cancel, confirm
  confirm/cancel, alert dismissal, and toast rendering) in jsdom without a
  browser.
- `plugin/test/e2e/desktop-interaction.test.tsx` holds the true
  external-boundary interaction tests. They use the isolated temporary profile
  and loopback fixture host and never change the user's OpenCode layout or
  edit drafts.sqlite. They cover opening the Fleet board panel through the
  command palette, the narrow popup path without a session shell tab,
  press-only not changing sort, mouse release/click flipping sort, and the sort
  choices dialog. They also cover task detail as a host dialog overlay while
  the board stays mounted, closing it through the UI close control and through
  host-managed dismissal, and restoring the board popup in the narrow layout
  when the host dismisses the task dialog. `plugin/test/e2e/desktop-workflow.test.tsx`
  extends the same real-browser path into full click-through user journeys with
  fixture-state assertions and artifacts, described under
  [End-to-end click-through UI workflow suite](#end-to-end-click-through-ui-workflow-suite).

Set `OPENCODE_GUI_BROWSER` (or `CHROME_PATH`, with `OPENCODE_GUI_BROWSER` taking
precedence) to a Chrome or Chromium executable on Windows or when the browser
is not in a standard macOS or Linux location. The real-browser integration suite
requires a browser host and fails with a clear unavailability message instead of
silently skipping when none is available; the adapter contract and
failure-class tests in `harness.test.tsx` still run without a browser.

The fixture emulation should be reviewed whenever the GUI modules start using
new Desktop host services; the contract-version drift check catches plugin
contract bumps, and the pinned Psychoscript contract suite remains the source
of truth for host service semantics.

### Running the harness

The harness uses dev dependencies installed by `npm ci` in `plugin/`: the
`bun` package supplies a native Bun executable
(`node_modules/bun/bin/bun.exe`) on every platform (OpenTUI requires a runtime
with its native FFI support; the harness does not require a global Bun install),
`@lydell/node-pty` supplies the PTY adapter, `@xterm/headless` supplies the
terminal emulator, and the OpenTUI/OpenCode host packages support the real host
bundle. No terminal application or display server is needed. The vendored host
bundle records its upstream revision and regeneration command in
`plugin/test/e2e/fixtures/opencode-host/README.md`.

Coverage boundary: `npm run test:coverage` merges the Vitest V8 report and the
`node:test` c8 report, then enforces 100% statements, branches, functions, and
lines for every file in the merged report and for the total.
`npm run test:coverage:headless` validates the same merge and thresholds over
the headless-only JSX selection for host and CI gates; the full real-UI
selection remains VM-only. Both runners are
restricted to the hand-written product roots `plugin/src` and `plugin/gui` (the
source roots listed in `plugin/scripts/coverage-merge.mjs`): the Vitest command
passes the same two roots as explicit `--coverage.include` patterns and the c8
command passes them as `--src`/`--include`, and the merge rejects any file that
appears outside them. Its expected-file completeness check fails when an
expected product file is absent from the merged report. The hand-written
harness modules under `plugin/test/e2e/harness/` have two complete source
boundaries enforced at 100% on all four metrics. `test:harness:coverage` runs
the headless harness, terminal-host, visual-harness, adapter, and supervisor
suites and measures `board-data.ts`, `chrome-host.ts`, `design-tokens.ts`,
`input.ts`, `plugin-host-server.ts`, `pty.ts`, `pty-supervisor.ts`,
`screen.ts`, `sync.ts`, `terminal-host.ts`, `visual-baseline.ts`,
`visual-layout.ts`, and `visual-review.ts`. `test:guard:coverage` measures the
isolation guard, channel, CLI, agent, probe, and runtime attestation modules.
Neither boundary depends on which files a test run happened to import, so a
module cannot drop out of the denominator when a suite stops loading it, and a
state-based test fails when a harness module of any hand-written extension
(`.ts`, `.tsx`, `.js`, `.mjs`, or `.cjs`) is assigned to neither gate. `c8`
replaces its default exclusion list whenever any `--exclude` is supplied, and
its defaults exclude `test/**`; the guard command therefore passes an explicit
`--exclude "**/node_modules/**"` so the declared files under `test/` are
measured while the `--src`/`--include` boundary still limits the report to
exactly those files. The subprocess fixture
`plugin/test/e2e/fixtures/tui-host.tsx` runs inside a spawned Bun process; Bun
does not emit V8 coverage for a spawned script, and the fixture is test-only
rather than product code, so it is outside the metric coverage report. Its
behavior is exercised by the real-terminal integration tests, and it is checked
by the typecheck, lint, and formatting gates. The browser fixture scripts
`plugin/test/e2e/fixtures/plugin-host.js` and
`plugin/test/e2e/fixtures/fake-browser.cjs` are test-only adapters exercised
through harness contract tests and real browser interaction and workflow tests,
and checked by the lint gate, but they are plain JavaScript/CJS files outside
the typecheck and formatting gates. The static browser fixture page
`plugin/test/e2e/fixtures/plugin-host.html` and the visual baselines,
screenshots, and seeded broken-frame data under `plugin/test/e2e/visual/` are
test data rather than product code; they are read or served by the visual tests
but are not checked by the typecheck, lint, or formatting gates. The generated
vendored host bundle and its build inputs under
`plugin/test/e2e/fixtures/opencode-host/` (`host.js`, `host-entry.jsx`,
`slot-provider.jsx`, and `build.mjs`) are generated or test-build inputs rather
than hand-written product code and are outside the metric coverage report. The
product-code coverage floor is unaffected by these boundaries.

Platform scope: the full real-terminal OpenTUI fixture suites in
`tui-interaction.test.tsx` and `tui-workflow.test.tsx` are scoped to macOS and
Linux via `supportsRealTerminalHost`. Windows skips those suites while the harness unit
tests, collaboration tests, real PTY/screen adapter contract tests, and the
control-channel bind-failure integration test still run, so the documented
gates stay runnable on every supported platform. The control-socket allocator
uses POSIX fallback roots (`/tmp`, `/var/tmp`) on Unix and the Windows system
temp directory on Windows so synthetic Unix-socket tests do not fall back to
POSIX-only paths. The harness itself launches the native Bun executable; on
Windows the PTY adapter launches the supervisor through node-pty's bundled
ConPTY path and routes termination through the supervisor's handle-based child
termination, while on POSIX it routes termination through the supervisor's
Unix-domain control socket.

Headless plugin gates (safe to run on the host):

```sh
cd plugin
npm ci
node scripts/gen-log-catalog.mjs
npm run typecheck
npm run lint
npm run lint:boundaries
npm run format:check
npm run test
npm run test:jsx:headless
npm run test:coverage:headless
npm run test:guard:coverage
npm run test:harness:coverage
npm run test:logging:coverage
npm run build:gui
git status --short
```

The catalog generator must be idempotent: rerunning
`node scripts/gen-log-catalog.mjs` leaves `src/log-catalog.generated.ts`
unchanged, which `git status --short` after the build must confirm as clean.
`test:logging:coverage` enforces 100% line, branch, function, and statement
coverage for the logging producer modules `src/plugin-log.ts` and
`src/log-catalog.generated.ts` on the host. The same host-safe suite includes
the boundary-event manifest contract tests (registered RPC methods and GUI/TUI
actions must map to a catalog event, with missing or stale entries failing) and
the logging guardrails (query paths stay mutation-free and log only through
`PluginLog`, manual or direct port-call bypasses are rejected, and pure-core
runtime imports stay inside the pure-core boundary).

CLI, daemon, and standalone board-application logging are not part of catalog
v1.1 or these gates. They are deferred to a separate follow-up collector/spool
owner, with no `board.*` events; `FatalSpool` and other unused limits remain
outside the current logging scope until that owner defines them.

`npm test` runs the `node:test` suite, and `test:jsx:headless` runs every
headless JSX suite: the component, GUI, and harness tests plus the adapter,
supervisor, terminal-host, fake-browser adapter, and visual-harness tests that
inject fake processes or fixtures. It excludes only the suites that launch a
real browser or real TUI (`desktop-interaction`, `desktop-workflow`,
`gui-presentation-regression`, `tui-interaction`, `tui-workflow`, and
`visual-regression`). The complete `npm run test:jsx` selection includes those
real UI suites and must run only through the selected-VM isolated runner; there
is no hosted fallback.

The isolated VM runner's Python fixtures and the board app's fail-closed
isolation guard have their own enforced branch coverage gate at the repository
root:

```sh
scripts/check_ui_vm_coverage.sh
```

The base Python installation does not include the `coverage` package. The
script uses an interpreter named by `OC_FLEET_UI_VM_PYTHON` when it already has
the pinned tool, and otherwise creates an isolated environment from
`scripts/requirements-ui-vm-test.txt` in `artifacts/ui-vm-venv` (or the
directory named by `OC_FLEET_UI_VM_VENV`) without touching the system Python.
A reused environment is trusted only after the pinned `coverage` version is
imported successfully; a partially installed environment is repaired on the
next run. The gate declares every measured source file explicitly, fails when
a declared file is missing, and fails when the report does not contain every
declared file, so a module that no test imports cannot silently disappear from
the denominator. It runs the VM runner fixtures and the board guard tests, then
fails below 100% on statements or branches for both measured sets. Python's
`coverage.py` has no function metric, so this gate enforces the two metrics the
tool measures; the TypeScript guard and harness gates enforce all four
(statements, branches, functions, lines).

The headless plugin gate list above is host-safe and is the complete plugin CI
and release path. The real UI gates (`test:e2e`, `test:jsx`, `test:visual`, and
`test:coverage`, which includes the Vitest suite) launch a browser, a
PTY-backed terminal UI, or both, so they are VM-only gates and must not run
against the host desktop. The harness launch composition roots require the
single isolation marker `OC_FLEET_UI_ISOLATION=vm` and a live runner-owned
isolation channel; a marker, environment variable, or self-issued proof file
alone is refused, and hosted CI markers are not accepted as a fallback. The
guard fails with `HostUiExecutionError` or `HostUiIsolationUnverifiedError`
asynchronously before resolving any executable or spawning anything. Run those
gates only through the selected-VM isolated runner described below. CI and
release workflows run only headless gates and never launch real UI.

## Isolated VM runner for real UI and end-to-end tests

`scripts/run_ui_tests_vm.py` is the reproducible local gate for the real TUI,
Desktop GUI, visual-regression, click-through, and native board suites. It
drives only the single selected VM from the local assigned-VM policy over
Parallels. The selected VM must already exist: the runner never creates,
clones, deletes, or renames a VM, never falls back to QEMU or another
environment, and never targets a base template, another assigned VM, or an
unassigned VM. It copies the worktree into the selected VM, starts a
root-owned live isolation channel there, installs dependencies, runs the
selected suite as a non-root user with `OC_FLEET_UI_ISOLATION=vm`, copies
evidence back, and restores the VM's initial power state on teardown. The host
process only drives the guarded Parallels adapter; it never launches a browser,
Desktop app, terminal TUI, or native board window. The guest receives only the
copied worktree rather than host home, OpenCode profile, layout, session,
`drafts.sqlite`, or host credentials.

### Selected-VM policy

The runner reads a gitignored local policy file from the main project checkout:

```json
{
  "driver": "parallels",
  "selected": "selected-assigned-vm",
  "allowed": [
    "selected-assigned-vm",
    "assigned-vm-two",
    "assigned-vm-three"
  ]
}
```

Place it at `.fleet/vm-targets.json` in the main checkout. The schema is exact:
`driver` must be `parallels`; `allowed` must contain exactly three distinct,
non-empty VM names, which are the user's assigned VMs for this workstation;
and `selected` must be one of those three names. Use the real local names only
in the gitignored policy file, never in tracked files, documentation, commit
messages, test fixtures, or logs committed to the repository. The file is
resolved to the main checkout even when the runner is launched from a linked
git worktree, using the worktree's git directory and common git directory.

The main checkout's `.fleet/vm-targets.json` is the sole assignment authority.
`OC_FLEET_VM_TARGETS` path overrides are rejected before policy load, locking,
audit preparation, or driver construction. VM names must be normal non-empty
names without leading dashes, surrounding whitespace, control characters,
non-space internal whitespace, or base-template markers; ordinary internal
ASCII spaces are allowed because the assigned VM names contain them. Every
policy load opens the authoritative `.fleet` directory and `vm-targets.json`
fresh with no-follow and regular-file checks, so a symlinked directory, a
symlinked policy file, a non-regular path, or a path replaced during a run is
rejected or observed on the next load. The exact three-name inventory plus one
selected member is re-read before a command is rendered, again after the
synchronous intent record is synced, and immediately before execution. Drift
from the snapshot bound by the composition root latches the guard, records the
already-synced intent with a matching not-dispatched outcome, and blocks all
further VM commands before `prlctl` is invoked.
`OC_FLEET_VM_DRIVER` may be unset or `parallels`, and `OC_FLEET_VM_BASE` must
be unset. `--driver` accepts only `parallels` (or omission); `--base`, `auto`,
QEMU driver settings, SSH keys, and legacy QEMU options are rejected before
any policy, audit, or VM work.

Every operation fails closed before invoking `prlctl` when:

- the policy path is overridden through the environment, its directory or file
  is a symlink or non-regular path, the policy is missing, unreadable, invalid
  UTF-8, invalid JSON, has missing or extra keys, uses a
  driver other than `parallels`, contains option-like names, surrounding or
  non-space internal whitespace, control characters, or template names, does
  not list exactly three distinct non-empty allowed names, or selects a name
  outside `allowed`;
- the requested target is not the selected VM, even if it is another allowed
  assigned VM;
- an operation is a clone, create, delete, rename, global probe, base-template
  operation, or any other operation outside the fixed allowlist;
- the exact host command for the selected VM is malformed;
- the durable audit intent record cannot be written, or the checkout-wide run
  lock is already held by another runner.

### Prerequisites for the selected assigned VM

The operator prepares the selected assigned VM ahead of time. The runner does
not provision or clone it.

- Node.js 22.6 or newer and npm in the guest (the runner runs `npm ci` by
  default and the guest-side channel uses `--experimental-strip-types`).
- Parallels Tools installed so `prlctl exec` works, and `prlctl` on the host
  PATH.
- A POSIX-capable guest: the runner copies files with `tar` and executes
  commands through `sh`, so Windows guests are not supported for the real UI
  gates.
- A Chrome/Chromium-family browser reachable by the Desktop harness (or
  `OPENCODE_GUI_BROWSER`/`CHROME_PATH` inside the guest).
- The .NET SDK 11 and `python3` in the guest for `--suite board`; Avalonia's
  native libraries and fonts must be present in the guest. The board suite
  publishes its own artifacts and does not use a browser.
- A non-root guest test user with passwordless sudo (`sudo -n true` succeeds)
  so the runner can start the channel agent as root. The guest user is the
  current host user through `prlctl exec --current-user` unless `--vm-user`
  names another account. The runner refuses to run as root and fails closed
  with setup guidance when the account or root access is missing.
- If a guest login or sudo flow requires a credential, retrieve it only at
  runtime from the operator's OS login keychain. Never put a password or other
  secret in repository files, the policy file, command-line arguments, logs,
  audit records, evidence artifacts, or exceptions.

Parallels isolation is verified before boot: the runner issues one guarded
hardening call against only the selected VM with the fixed headless settings
(`--shf-host off`, host-defined sharing off, guest folders off, shared profile
off, both application-sharing directions off, clipboard off, smart mount off,
cloud off, keystroke forwarding off, share-host-location off, and
`--startup-view headless`). It then re-reads structured
`prlctl list --info --json` output for the selected VM and refuses to boot
unless the startup view is headless and every sharing field reports disabled.
Unknown or malformed power states are recorded explicitly as `unknown` and
fail closed before any power-changing call. Guest commands are rendered as
shell-quoted command text because `prlctl exec` forwards that text to the guest
shell; tar copies stream over standard input.

```sh
python3 scripts/run_ui_tests_vm.py --check
python3 scripts/run_ui_tests_vm.py
python3 scripts/run_ui_tests_vm.py --suite all
python3 scripts/run_ui_tests_vm.py --suite board
```

`--check` performs only a guarded state query of the selected VM and reports
whether its power state is known and available; it does not harden, start,
stop, or suspend the VM. It exits nonzero when the policy is invalid, the
selected VM cannot be queried, or its state is unknown.

### Guarded dispatch and serialization

Only `scripts/ui_vm/parallels.py` dispatches `prlctl`, through a typed
allowlisted executor. The operation set is limited to selected-VM state query,
hardening, start, stop, suspend, resume, and guest exec. The guard reloads and
validates the local policy before rendering a command, after synchronously
syncing its intent record, and immediately before execution; it requires the
exact selected target, validates the complete host argv for that operation,
and rejects any other target or command before the executor is touched. A
static regression test scans tracked production files, executable harness
code, and shell scripts (excluding fixtures, test cases, and baselines) and
fails if `prlctl` is invoked outside the guarded adapter.

`stop --drop-state` is authorized only after a fresh audited read-only query
observed the selected VM in `suspended` state. Unknown, paused, running, or
stale observations — including a previously suspended observation invalidated
by any later mutating dispatch — reject the command before intent or executor
dispatch. A query observation becomes fresh only after its own outcome record
is durably synced.

Runs are serialized by one checkout-wide lock file at
`.fleet/locks/ui-vm-run.lock` (the lock directory is private and the file is
`0600`). The lock is acquired before the policy is bound and is held through
teardown, so a policy selection change cannot let a second runner lock or
dispatch a newly selected VM while the first run still controls VM state,
audit, or evidence. A second runner exits nonzero before policy binding,
audit preparation, driver construction, or invoking `prlctl`. The lock is
independent of the selected VM name and releases when the run exits; a
leftover empty lock file is harmless.

### Durable per-run audit log

Each run writes an append-only JSON Lines audit file in the main checkout at:

```text
.fleet/logs/ui-vm/<run-id>.jsonl
```

The `.fleet` directory is gitignored local state. Preparing the audit log
happens before the first VM interaction: the runner creates the directory with
private permissions and opens a fresh log file with exclusive create, no
follow, append-only, and `0600` permissions. Existing files are never
truncated or reused. If the directory or file cannot be prepared, or if writing
or syncing a record fails, the run fails closed and stops.

Every VM operation, including read-only status probes, writes two complete
JSON records:

- `intent` is written and synced synchronously **before** dispatch. It contains
  the UTC timestamp, run id, sequence `intent_id`, selected VM name, operation,
  host argv, guest argv when applicable, timeout, and pre-dispatch power state.
  If this record cannot be written, `prlctl` is never invoked.
- `outcome` is written and synced after dispatch, including failures, timeouts,
  and interrupted dispatch (including `BaseException` before re-raising). It
  contains the UTC timestamp, run id, matching `intent_id`, selected VM name,
  operation, host and guest argv, exit code, duration in milliseconds, timeout
  flag, error message when any, pre- and post-power states, and safe captured
  stdout and stderr. Credential-bearing structured argv, error text, and text
  streams are redacted before rendering, including quoted and multiword
  credential values and JSON string values containing escaped quotes or
  multiple words. Complete valid JSON documents are redacted recursively by
  credential-bearing key; JSON fragments use escape-aware matching. Safe UTF-8
  text without NUL bytes is stored as `stdout`/`stderr` (redacted as needed).
  Opaque streams with invalid UTF-8 or NUL bytes, and ambiguous
  credential-bearing JSON output (for example an unparseable fragment whose
  credential key holds a nested value or has no safely matchable value), are
  withheld rather than logged, including no base64 copy, with
  `stdout_withheld`/`stderr_withheld`, byte counts in
  `stdout_bytes`/`stderr_bytes`, redaction flags in
  `stdout_redacted`/`stderr_redacted`, and null base64 fields. Command
  evidence `.stdout.txt`/`.stderr.txt` files use the same withholding notice
  for unsafe streams. Collected guest artifacts preserve required binary
  screenshots: a `.png` file is published only when it is a structurally valid
  PNG (signature, IHDR/IDAT/IEND chunk framing, CRC checks, and no trailing
  bytes), in which case its exact bytes are kept; other artifacts must be
  UTF-8 text without NUL bytes and are credential-redacted. Opaque files,
  malformed PNGs, and ambiguous credential-bearing artifacts are omitted
  instead of being published as notices under their original filenames, and
  the omitted relative paths are logged. Credentials are retrieved at runtime
  only and never written to logs, argv records, or evidence.

Preparing the log creates missing local directories privately and fsyncs each
new directory entry, the containing directory, and the new private audit file
before any dispatch is allowed; each appended record is synced. State probes
use the separately injected read-only query port and are audited at the
transport boundary without changing the mutation guard's shared power state;
mutation dispatch rejects query operations, and query probes reject mutation
operations without dispatch. Lifecycle outcomes record post-power as
`"unknown"` until a separate guarded query actually observes the VM; the
requested power transition is never recorded as an observation. An
unrecognized or malformed state is recorded explicitly as `"unknown"` and
never treated as healthy. Failures and timeouts include their exit code
(`124` for a timeout), safe partial captured streams, and error detail. If
writing or constructing an intent fails, the guard latches and no VM command
is dispatched. If constructing or writing an outcome fails or is interrupted
after dispatch, there may be a dispatched command with only an `intent`
record: the guard latches, preserves the original interruption, and the
runner stops all further VM work, including channel revocation, collection,
and teardown, flags the unmatched `intent_id` for recovery, reports that
guest run lease expiry is pending without claiming it has already expired,
and exits nonzero. If an interrupted dispatch also fails while constructing
or recording its outcome, the guard latches and reports the audit failure
while preserving the original interruption as the raised exception with the
audit failure as its cause. If the guard records an interrupted command
outcome successfully and does not latch, the runner treats it as a healthy
audited interruption: it still attempts audited channel revocation, artifact
collection, and teardown, then re-raises the original interruption.

Inspect the latest log and find unmatched intents with any JSON-lines tool:

```sh
ls -1t .fleet/logs/ui-vm/*.jsonl | head -n 1
tail -n 20 .fleet/logs/ui-vm/<run-id>.jsonl
grep -c '"event":"intent"' .fleet/logs/ui-vm/<run-id>.jsonl
grep -c '"event":"outcome"' .fleet/logs/ui-vm/<run-id>.jsonl
```

For recovery, do not edit, truncate, or delete the log. Pair each outcome with
its `intent_id`; an `intent` without a matching `outcome` means the selected
VM command may have been dispatched but its result could not be persisted. A
sink failure latches the guard for that run and no further VM commands,
collection, or teardown are attempted; inspect the selected VM's power state
with a new guarded `--check` run, check evidence/guest state through guarded
runs only, and then rerun. Preserve the original log as local diagnostic
history. A run started with `--keep` still attempts audited revocation on a
healthy suite exit or partial channel launch; it leaves only VM power for
inspection and never intentionally preserves a live guest channel. The guest
attestation agent enforces a bounded per-run lease on every request, so if an
audit latch prevents revocation dispatching, guest authorization expires on
its own without another VM dispatch and the runner reports that expiry as
pending. Use later guarded runner invocations only to inspect or restore power
before a subsequent run; do not use unaudited direct VM controls.

### Suites, evidence, and power restoration

- `--suite e2e` (default) runs `npm run test:e2e`.
- `--suite visual` runs `npm run test:visual`.
- `--suite coverage` runs `npm run test:coverage` (includes the real UI suites);
  host/CI gates use the headless-only `npm run test:coverage:headless`.
- `--suite all` runs e2e then coverage.
- `--suite board` runs the native board app launch check, measurement, and
  packaged smoke launch in the selected VM. It skips the plugin dependency
  install, writes evidence under `artifacts/board-prototype`, and is described
  under Board app native window checks below.
- `--skip-setup` skips `npm ci` when the guest is prepared to resolve
  dependencies another way (the default copy excludes `node_modules`).
- Evidence is written to a fresh `artifacts/ui-vm/<run-id>/` directory for each
  run, including `run.log`, one `.stdout.txt`/`.stderr.txt` pair per setup or
  test command under `commands/`, and any available `artifacts/e2e`,
  `plugin/coverage`, visual, or board evidence. A command log or run log that
  cannot be published fails the run even when the suite itself passed, while
  teardown still completes. The guest runs with `OC_FLEET_E2E_KEEP_ARTIFACTS=1`
  so click-through evidence survives a successful run.
- The runner queries the selected VM's initial power state through the
  read-only audited query port before hardening. `running`, `stopped`, and
  `suspended` are accepted; `paused`, unknown, or malformed states fail before
  mutation. Start resumes a suspended VM or starts a stopped VM, and is a
  no-op when already running. On teardown the runner queries the current state
  with a guarded probe, restores the initial state, and verifies the restored
  state with an audited query. Restoring an initially stopped VM that is
  currently suspended uses the exact guarded `prlctl stop <selected-vm>
  --drop-state` transition; that flag is accepted only after a fresh audited
  query observed the selected VM in suspended state, and any later mutating
  dispatch invalidates that observation. Unknown, paused, running, stale, or
  mismatched restored states fail teardown and are recorded in the audit log.
- `--keep` skips VM power teardown and leaves the selected VM in its post-run
  power state for inspection, but the runner still attempts audited revocation
  of the guest attestation channel on a healthy suite exit or partial channel
  launch; there is no direct guest shell or kept-channel fallback. Use later
  guarded runner invocations only (for example `--check`) to inspect power,
  and remember that the next run treats the then-current power state as its
  initial state. Do not use unaudited direct VM controls.
- Reviewed visual baseline updates run only inside the selected VM through:
  `python3 scripts/run_ui_tests_vm.py --update-baselines --review-note "..."`.
  On success the reviewed baselines are copied back to the worktree only if
  every baseline artifact can be safely published; an invalid PNG, opaque
  file, or ambiguous credential-bearing file is omitted and fails the baseline
  update instead of overwriting tracked baselines with a notice.

### Board app native window checks

The standalone Avalonia board app in `apps/board-prototype` has its own real
window checks: `scripts/launch-check.sh` renders the default and
filtered/detail boards and verifies decoded screenshot palettes, `measure.sh`
samples startup, idle, and refresh resource use, and `package.py --smoke`
launches a packaged release archive. All three start a native window, so they
are subject to the same selected-VM-only rule as the browser and terminal
suites.

Each path begins with `apps/board-prototype/scripts/isolation_guard.py`, which
mirrors the plugin guard: it accepts only live `vm` guest attestation, rejects
hosted CI markers, requires the kernel to report a virtualized machine,
requires an absolute channel path whose root-owned Unix socket lives in a
directory the non-root user cannot write, and performs a live nonce handshake
that must match the run id and the physical repository containing the working
directory. `package.py --verify` validates the manifest and checksums without
launching a window or consulting a VM. A host invocation exits nonzero
(the guard itself returns status 3; the packaged smoke path reports status 1
through its packaging error) and prints the isolation reason plus the runner
command before any build, fixture seed, publish, measurement sample, or window
process starts. A marker variable alone is not accepted: the same launch is
refused unless the kernel report and live channel handshake also pass.

The headless contract tests run every launch path on the host with a recording
fake `dotnet` on PATH and assert the isolation error, the nonzero exit, and the
empty tool log, so they prove the fail-closed behavior without opening a
window. Run the guard policy, real-socket transport, and launch-path contract
tests with:

```sh
python3 apps/board-prototype/scripts/test_isolation_guard.py
```

With the pinned coverage environment installed, measure the guard itself:

```sh
coverage run --branch \
  --include=apps/board-prototype/scripts/isolation_guard.py \
  apps/board-prototype/scripts/test_isolation_guard.py
coverage report --fail-under=100
```

`coverage` is not part of the base Python installation; the isolated
environment created by `scripts/check_ui_vm_coverage.sh` (or another isolated
environment with the pinned `coverage` version) can run the same commands. The
repository coverage gate described above runs these guard tests and enforces
100% statements and branches for the guard alongside the VM runner sources.

Run the real window checks through the selected-VM isolated runner:

```sh
python3 scripts/run_ui_tests_vm.py --check
python3 scripts/run_ui_tests_vm.py --suite board
```

The board suite executes from the copied worktree root with the runner's
marker, channel, and run id already exported:

1. `bash apps/board-prototype/scripts/launch-check.sh --evidence-dir artifacts/board-prototype/evidence`
2. `BOARD_PROTOTYPE_ARTIFACTS=artifacts/board-prototype/publish bash apps/board-prototype/scripts/measure.sh artifacts/board-prototype/measurements.json`
3. `bash apps/board-prototype/scripts/package.sh --rids host --smoke --output-dir artifacts/board-prototype/package`

The runner collects `artifacts/board-prototype` from the guest into
`artifacts/ui-vm/<run-id>/artifacts/board-prototype/` alongside the command
logs, `run.log`, and the durable local audit log. Evidence is real guest
output; a failed or skipped suite does not produce fabricated screenshots or
measurements. Without a valid local selected-VM policy, `--check` exits nonzero
with fail-closed policy guidance and no VM is contacted.

### Offline contract tests and headless gates

Host unit, contract, and headless gates never contact a real VM. The offline
VM runner suite uses owned doubles for the policy reader, executor, audit sink,
run lock, and subprocess command runner. It covers:

- state-based unit tests for policy validation, main-checkout resolution from
  linked worktrees, audit record building and append-only private JSONL
  storage, and per-VM locks;
- collaboration tests proving rejected targets and disallowed operations
  produce zero executor calls and zero audit records, and every allowed call
  writes intent then outcome; they also cover checkout-lock selection swaps,
  policy drift after intent sync and immediately before execution, combined
  interruption plus audit faults, fresh suspended observations for
  `--drop-state`, and healthy-interruption revocation;
- fake `prlctl` subprocess contract tests for exit codes, stderr and partial
  output, timeouts, malformed JSON, unexpected or unknown state, spaced VM
  names as one argv element, credential-redacted and withheld escaped JSON
  streams, valid PNG preservation and unsafe artifact omission, exact
  suspended-state restoration, and zero-invocation assertions for rejected
  targets;
- a static production-file scan (including executable harness code and shell
  scripts while excluding fixtures, tests, and baselines) and adapter AST check
  proving `prlctl` is dispatched only by `scripts/ui_vm/parallels.py`; and
- the `scripts/check_ui_vm_coverage.sh` gate enforcing 100% statements and
  branches for every declared runner module and the board isolation guard.

No real UI interaction, end-to-end, screenshot, or native-window test may run
on the host desktop, and there is no hosted CI fallback. Run them only inside
the selected assigned VM through the runner. A development host without
Parallels or a prepared selected VM can still run all headless and offline
gates; do not claim a real VM UI run unless the guarded runner actually ran the
suite in the selected VM and produced its evidence and audit log.

The runner sets `OC_FLEET_UI_ISOLATION=vm`, `OC_FLEET_UI_ISOLATION_RUN`, and
`OC_FLEET_UI_ISOLATION_CHANNEL` inside the guest, and starts the root-owned
channel on `/var/run/oc-fleet-ui-isolation/attest.sock` before any suite runs.
On every suite exit the runner revokes the guest attestation with an audited
root cleanup command that stops the agent and removes its socket, ready file,
and pid file; this cleanup runs even with `--keep`. The guard accepts only the
`vm` marker and requires the operating system to report a virtualized kernel
(on macOS `kern.hv_vmm_present`, on Linux the DMI vendor, hypervisor type, or
the CPU hypervisor flag), the channel socket owned by root in a directory the
non-root test user cannot write, a fresh random nonce answered by the channel,
a matching run id, and the test process running inside the repository the
channel names. Native board guard and plugin guard both reject hosted CI
markers and have no hosted fallback. Paths are compared in their physical canonical
form, so a macOS `/tmp` -> `/private/tmp` alias does not make a valid guest
directory look foreign. A virtualized workstation with a self-issued marker and
hand-written proof file fails the channel check. Deliberate root-level forgery
is outside this accidental-execution guard; the channel removes the ordinary
manual-invocation path. If a real suite is started on the host without verified
isolation, the guard refuses before any executable is resolved or process is
spawned. Harness tests that inject fake process doubles use
`permitUiExecutionGuard` explicitly; production composition roots default to
the environment guard. The guard is asynchronous because it performs a live
socket handshake, and both launch composition roots await it before resolving
an executable. The board app's native launch check, measurement, and packaged
smoke paths use the same marker, kernel, channel, nonce, run, and repository
checks through `apps/board-prototype/scripts/isolation_guard.py`; the runner's
board suite supplies the same guest environment, so no separate VM mechanism or
host fallback exists.

Hosted CI and release workflows are headless only. They never set a UI
isolation marker, never start a hosted isolation channel, never run real UI
suites, and never contact a VM or guest; they run typecheck, lint, boundaries,
formatting, plugin unit and headless JSX tests, `test:coverage:headless`
(covering production modules and the logging boundary), `test:guard:coverage`,
`test:harness:coverage`, the offline VM-runner and native-guard coverage gate,
headless board packaging and manifest verification (`package.py --verify`),
and the GUI bundle build. The
native guard and plugin guard accept live guest attestation from the selected
assigned VM only. Package smoke launch also requires that live attestation and
runs only through the selected-VM board suite; manifest verification alone is
headless. Rollback disables the runner; no hosted or host-UI fallback is
provided.

## End-to-end click-through UI workflow suite

The workflow suite drives complete user journeys through the real Desktop GUI
and real TUI host paths, exercising controls, menus, dialogs, and actions while
asserting both the visible UI and the isolated fixture state. It complements
the interaction harness tests (which focus on input mechanics) and the separate
visual/layout regression checks (which own screenshot baselines and geometry
assertions); it does not replace either.

### Workflow fixtures and isolation

- `plugin/test/e2e/harness/board-data.ts` exports `createWorkflowBoardPort`, a
  mutable isolated board fixture built on the same deterministic task, status,
  loop, quota, and sync seed data as the read-only port. It also returns a
  deterministic project-rules response (`{ count, rules, markdown }`) with a
  non-empty fixture rule (`R-0001`) so the rules panel renders a real row.
  Each instance owns its task list, loop controls, call journal, and
  `snapshot()` accessor; `add`, `claim`, `tick`, `pause`, and `resume` mutate
  only that instance and notify an optional observer after each port
  operation. Query read models are cached until a mutation invalidates them,
  so unchanged silent refreshes keep the same object identities as the
  read-only port and do not recreate rendered cards while a test clicks them;
  `snapshot()` still returns isolated copies.
- Desktop GUI workflow tests start a fresh loopback fixture server with a fresh
  workflow port per scenario. The real browser loads the packaged GUI modules
  through the owned browser host adapter; the fixture host renders host-owned
  prompt, confirm, alert, select, and toast surfaces and drives the real plugin
  code. The fixture query string selects the host layout mode: `?mode=side`
  (default, routed session with a shell tab), `?mode=popup` (narrow layout with
  no session tab), `?mode=inbox` (routed session without a shell tab in a
  non-narrow layout), and `?mode=no-session` (no routed session). Interaction
  tests cover the narrow popup and no-session paths, while workflow tests
  exercise the side panel and the Inbox forced-popup path. `DesktopGuiHost`
  additionally exposes `typeText` (`Input.insertText`) and `screenshot`
  (`Page.captureScreenshot`) through the owned CDP adapter.
- TUI workflow tests launch the real OpenTUI/Solid host fixture in a new PTY per
  scenario with a temporary state snapshot path (`TUI_HOST_STATE_PATH`), which
  selects the mutable workflow board port instead of the read-only interaction
  port. The fixture persists its isolated workflow snapshot atomically after
  each port operation, so tests assert the rendered terminal screen and the
  observable fixture state (tasks, counts, controls, loop) together.
- Every test uses its own deterministic fixture workspace/board and temporary
  files/directories, and cleans them up in `finally` or after-scenario teardown.
  Neither surface depends on the user's OpenCode Interface layout or
  `drafts.sqlite`, and no test edits user layout files or opens the user's real
  session storage. The side-panel workflows run in a generic workspace fixture
  with an available shell tab; the Inbox workflow fixture models a generic
  workspace whose routed session has no shell tab and therefore opens the Fleet
  board through the supported layout-independent popup path without requiring a
  user layout change.

### Scenarios

`plugin/test/e2e/desktop-workflow.test.tsx` (real Chromium via CDP):

- opens the Fleet board side panel from the command palette in a routed-session
  workspace with a shell tab and renders the isolated fixture cards;
- opens a task detail card and checks visible title, status, metadata, and
  acceptance/description sections;
- filters tasks through the search prompt and shows only matching cards;
- clears the filter through the clear-filter action and restores the board;
- adds a task through the add-task prompt dialogs and checks the new card,
  toast, and fixture task/status counts;
- runs a forced tick from the toolbar and checks the notice plus fixture tick
  and loop counters;
- pauses the fleet from the toolbar and checks the Resume label, paused counts
  and tick line, and fixture pause state;
- claims a task through the Fleet actions menu, task-actions select dialog, and
  owner prompt and checks the moved card, flags, toast, and fixture task state;
- switches between the side panel and popup view with the view control and
  checks the fixture state is unchanged;
- opens the Fleet board as a forced popup from the Inbox layout (a routed
  session without a shell tab), checks the disabled `Popup only` view control,
  card order, and unchanged fixture state without editing user layout or
  session storage;
- opens the project rules panel from the Fleet actions menu and checks the
  rendered fixture rule row (`R-0001`) and rules query arguments.

`plugin/test/e2e/tui-workflow.test.tsx` (real PTY, macOS and Linux):

- opens a task detail card and checks its header, status, owner, metadata, and
  acceptance section plus unchanged persisted fixture state;
- filters the board through the host filter prompt and checks the filter
  indicator, hidden/shown cards, and unchanged persisted fixture state;
- runs a tick from the toolbar and checks the rendered loop tick count and
  fixture tick state;
- pauses and resumes the fleet from the toolbar and checks the rendered
  controls/header plus fixture pause state;
- claims a task through the task-actions select dialog and owner prompt and
  checks the updated detail header/status/owner plus fixture task and counts;
- toggles between panel and popup views with the keyboard shortcut and checks
  unchanged persisted fixture state.

### Artifacts, cleanup, and regeneration

The workflow tests write per-scenario artifacts under `artifacts/e2e/` at the
repository root (`desktop-workflow/<scenario>/` and
`tui-workflow/<scenario>/`). Set `OC_FLEET_E2E_ARTIFACTS` to override the root
(for example in CI). Desktop scenarios capture PNG screenshots at meaningful
stages and write `workflow.log`; TUI scenarios write rendered terminal text
snapshots and `workflow.log`. A failed scenario keeps its artifacts and also
captures a failure screenshot (`failure.png`) or failure terminal snapshot
(`failure.txt`) where the host can still be read; desktop failure capture and
artifact cleanup run in a nested `finally` even if closing the fixture server
fails. Successful scenarios remove their own artifact directory after teardown
unless `OC_FLEET_E2E_KEEP_ARTIFACTS=1` is set, which keeps successful stage
artifacts for local inspection.

Each run removes and recreates its scenario directory at the start, so stale
artifacts do not accumulate. To clean everything manually, delete
`artifacts/e2e/`; to regenerate artifacts, rerun the workflow command (optionally
with `OC_FLEET_E2E_KEEP_ARTIFACTS=1` to keep passing screenshots/logs).

### Running the workflow suite

From the repository root, run the suite through the selected-VM isolated runner:

```sh
python3 scripts/run_ui_tests_vm.py --suite e2e
```

The runner validates local selected-VM policy, binds the lock and driver to
the same policy snapshot, prepares its durable audit log, hardens and verifies
the selected assigned VM, runs `npm ci`, executes `npm run test:e2e` with
`OC_FLEET_UI_ISOLATION=vm`, copies evidence to `artifacts/ui-vm/<run-id>/`,
revokes guest attestation via audited cleanup, and restores the VM's initial
power state. Rerun the selected workflow suite through the runner (for example
`python3 scripts/run_ui_tests_vm.py --suite e2e` or `--suite all`); do not
start a direct Vite/Vitest UI command in a kept guest or on the host. The
plugin CI and release gates are headless only and run `npm run test:jsx:headless`
and `npm run test:coverage:headless` plus `npm run typecheck`,
`npm run lint`, `npm run lint:boundaries`, `npm run format:check`,
`npm run test`, `npm run test:guard:coverage`, `npm run test:harness:coverage`,
`scripts/check_ui_vm_coverage.sh`, and `npm run build:gui`; they never run real
workflow tests. Desktop workflows require Chrome or Chromium (or
`OPENCODE_GUI_BROWSER`/`CHROME_PATH`) inside the guest; TUI workflows skip on
platforms where `supportsRealTerminalHost` is false, while the harness contract
and collaboration tests still run. Workflow tests are
classified as true external-boundary integration tests; their deterministic
fixture ports and contract cases back the assertions without mocking unowned
host APIs.

## Automated visual and layout regression checks

The visual/layout regression gate catches the class of defects that interaction
tests do not: horizontal overflow, clipped or cut-off columns and headers, card
text spilling outside card borders, overlapping controls or text, and broken
layout geometry at representative panel and terminal sizes. It captures real
rendered frames and screenshots for both the OpenCode Desktop Fleet GUI and the
Fleet TUI, runs deterministic geometry assertions, and compares reviewed
baselines. It uses isolated browser profiles and fixture host adapters only; it
never asks the user to change OpenCode's Interface layout or edits
`drafts.sqlite`.

### Harness and fixtures

- `plugin/test/e2e/harness/visual-layout.ts` owns the deterministic layout
  analyzers and review-artifact rendering. `GUI_GEOMETRY_EXPRESSION` runs in
  the real browser page and records element rectangles, scroll/client sizes,
  computed `overflowX` and `flexWrap`, text color, and ancestor keys.
  `analyzeGuiLayout` checks document and container horizontal overflow,
  viewport overflow, the structural column contract (`column-layout` when the
  column row is not a horizontal `auto`/`scroll` scroller or columns are not
  ordered left to right, and `column-wrap` when the row wraps or a column moves
  off the first column's row), clipped columns and headers, card bounds and
  text spill, column/card overlap, and overlapping leaf controls/text. It also
  rejects a rendered `fleet-detail` element that is not descended from both
  `host-dialog-task` and `host-dialog-task-frame` (`task-detail-overlay`), so
  inline task detail at the page bottom fails even when it fits inside the
  panel bounds.
  Container overflow checks cover the board panel, board dialog, select dialog,
  task dialog overlay, and task dialog frame.
  `analyzeTuiLayout` parses the captured terminal frame and checks row bounds,
  lane and card box borders and padding, lane header integrity, popup border and
  footer overlap, and content rendered outside the popup. `normalizeTuiFrame`
  makes terminal text snapshots diffable, and `renderTerminalFrameSvg` renders
  a captured terminal frame as a standalone reviewable monochrome SVG image.
  Captured terminal frames are plain text without ANSI color attributes, so the
  SVG paints every glyph in one high-contrast fill on a dark background; color
  and contrast quality review uses the captured GUI PNG screenshots instead.
- `plugin/test/e2e/harness/visual-baseline.ts` extracts the platform-tolerant
  GUI layout fingerprint (scenario, viewport width, container width, column
  widths and card order, and sorted rendered element keys) and compares GUI and
  TUI baselines. The container width is taken from the host panel, board dialog,
  or task dialog frame/overlay so task-detail baselines record the overlay
  geometry without treating the overlay as a board layout.
- `plugin/test/e2e/harness/design-tokens.ts` owns the reviewed card design-token
  probes and diffing. `DESIGN_TOKEN_PROBES` addresses the size badge and its
  `XS`/`S`/`M`/`L` text, the risk badge and its
  trivial/standard/risky/unclassified text, and the priority badge and value
  through stable `[data-key]` selectors.
  `GUI_DESIGN_TOKEN_EXPRESSION` runs in the real browser and records exact
  computed `text`, `color`, `fontSize`, `borderTopWidth`, `borderTopStyle`,
  `borderTopColor`, `borderRadius`, and `padding` values for each probe.
  `diffDesignTokens` reports unexpected or missing probes and every mismatched
  property as `probe.field: expected ..., got ...`; design-token comparison is
  exact, with no pixel or color tolerance.
- `plugin/test/e2e/harness/visual-review.ts` owns the baseline review manifest.
  `collectBaselineEntries` walks `plugin/test/e2e/visual/baselines/`, hashes
  every baseline file except the manifest itself with SHA-256, and sorts paths
  with forward slashes. `normalizeBaselineReviewNote` requires a non-empty
  review note of at least 12 trimmed characters. `createReviewManifest` writes
  version 1 with `reviewed: true`, the note, and the hashed entry list;
  `diffReviewManifest` reports malformed manifests, short or missing notes,
  missing or extra baseline files, and hash mismatches. The normal visual gate
  compares the repository baselines against this manifest, while update mode
  requires an explicit review note before writing a new manifest.
- `plugin/test/e2e/visual-regression.test.tsx` contains the true
  external-boundary visual checks. The Desktop GUI scenarios drive the actual
  packaged `plugin/gui` modules in a real Chromium-family browser through the
  owned `DesktopGuiHost` adapter and capture PNG screenshots through CDP. They
  compare GUI layout fingerprints, exact card design-token snapshots, and the
  reviewed baseline manifest. The TUI scenarios launch the real OpenTUI host
  fixture through the real PTY and capture the rendered terminal frame.
  `visual-harness.test.tsx` contains the state-based unit and contract tests for
  the analyzers, baseline diffing, design-token diffing, manifest hashing and
  validation, SVG rendering, and fixture board states.
- `plugin/test/e2e/fixtures/plugin-host.js` maps the `@opencode/ui` layout
  props used by the packaged GUI to browser layout styles: `"full"` and numeric
  pixel widths and heights, percentage widths, `minW`, `shrink`, `grow`, `gap`,
  `pad`, `border`, `radius`, `clip`, `scrollX` (horizontal `auto` overflow),
  `scrollY`, `wrap`, `align`, text properties including `textAlign`, and button
  variant, pressed, and loading styles. It passes the requested panel width and
  placement into the panel, and supports deterministic fixture states through
  query parameters: `mode=side|popup|inbox|no-session|error`, `width=<px>`
  (default 623), `placement=mobile`, `state=loading|error`, `layout=broken` or
  `layout=stacked` for seeded column-layout regression fixtures,
  `detail=inline` for the seeded inline task-detail regression fixture, and
  `design=legacy` for the seeded pre-fix card styling regression fixture. The
  fixture emulates browser CSS box layout for the packaged view's layout props;
  it does not measure host fonts, so font metrics and text height are
  intentionally excluded from baseline geometry. Presentational props not used
  by the packaged GUI are ignored. The task detail dialog is rendered by the
  fixture as the host-owned overlay and scrollable frame described above; the
  fixture exposes
  `dismissDialog()` for host-managed dismissal tests and never calls the task
  dialog callback from `Dialog.Close()`.
  `plugin/test/e2e/fixtures/tui-host.tsx` reads `TUI_HOST_STATE`
  (`populated`, `empty`, `loading`, `error`, or `blocked`) and serves
  deterministic board data through the owned board data port.
- `plugin/test/e2e/harness/board-data.ts` owns the deterministic fixture data:
  populated tasks, an empty board, a blocked board with a blocked reason, and a
  token-variant board whose four tasks cover `XS`/`S`/`M`/`L` sizes and
  trivial/standard/risky/unclassified risk labels. The real host fixtures never
  touch the user's board, OpenCode layout, or `drafts.sqlite`.

### Covered scenarios and assertions

The Desktop GUI scenarios capture screenshots and geometry at the side panel
width (~623px) in populated, empty, loading, error, and blocked states plus an
open sort choices dialog. The narrow 360px side panel, 500px mobile placement,
wide popup dialog (~623px), and narrow Inbox popup (~360px, without a session
tab) are each covered in the populated state. The mobile placement scenario
explicitly asserts the rendered panel is placed as `mobile` at 500px and keeps
the board columns in one fixed-width horizontal row: each column is 230px wide,
columns share the same vertical position and are ordered left to right, the
column row uses `overflowX: auto` with `scrollWidth > clientWidth`, and the
column row does not wrap. Two task-detail overlay scenarios run through the
same rendered GUI: the side panel scenario opens a card into the host-owned
`host-dialog-task` overlay while the board stays mounted (`fleet-columns` and
`host-dialog-task-frame` remain present), and the narrow Inbox popup scenario
opens the task detail while the board dialog and columns are unmounted
(`host-dialog-board` and `fleet-columns` are absent, `host-dialog-task` is
present). These are the `gui-side-task-detail` and `gui-inbox-task-detail`
baselines; both capture the full-size task detail overlay screenshot and
baseline. The token fixture scenario (`gui-tokens`) runs the side panel against
the token-variant board and compares both the reviewed layout baseline and the
exact card design-token baseline. Four seeded regression fixtures run through
the real rendered plugin and are asserted directly rather than compared to
baselines: the side layout with `layout=broken` reports `horizontal-overflow`
and `card-spill`; `layout=stacked` reports `column-layout` on `fleet-columns`
and `column-wrap`; `detail=inline` opens a populated card and reports
`task-detail-overlay` on `fleet-detail` because the detail sits in the panel
instead of the host task dialog; and `design=legacy` reports design-token
differences for the size badge border, size text font size, and all four risk
tone colors.
The TUI scenarios capture the 150x45 populated panel, empty, loading, error,
and blocked states, and the open sort dialog; the narrow 80x50 panel and the
150x45 popup view are covered in the populated state only.

### Structural design contracts and root-cause audit

The automated checks assert the structural design contracts directly rather
than relying only on generic overflow bounds. `plugin/test/e2e/gui-presentation-regression.test.tsx`
holds the true-browser design-contract checks, `plugin/test/e2e/visual-harness.test.tsx`
holds the state-based analyzer and baseline tests, and the visual regression
scenarios exercise the full rendered layouts:

- Board columns stay in one horizontally scrollable row. The analyzer rejects a
  column row that is not a horizontal `auto`/`scroll` scroller
  (`column-layout`), a wrapped row or columns at different vertical positions
  (`column-wrap`), and columns out of left-to-right order (`column-layout`).
  The real-browser mobile and side scenarios assert 230px fixed-width columns,
  the same row, increasing horizontal positions, `overflowX: auto`, no wrap,
  and `scrollWidth > clientWidth`; the browser presentation suite additionally
  probes all seven columns in the row and asserts `flexWrap: nowrap` and the
  overflow geometry.
- Task detail is a host-owned modal overlay, not inline content at the page
  bottom. The real-browser interaction and presentation suites assert
  `host-dialog-task` and `host-dialog-task-frame` exist while the board remains
  mounted (`fleet-columns` present) in the side layout, and the Inbox visual
  scenario asserts the board dialog and columns are absent while the task
  overlay is present. Host-managed dismissal tests verify the registered dialog
  `onDismiss` callback clears the open detail state, removes the overlay, and
  restores the board popup in the narrow layout.
- Risk indicators use semantic color tokens and badge affordances. The browser
  presentation suite asserts standard risk text resolves to the semantic link
  color (`rgb(77, 163, 255)`), risky risk text resolves to the semantic danger
  color (`rgb(224, 108, 117)`), and risk badges render a visible border; the
  state-based view tests assert the CSS token fallbacks and color mapping. The
  token fixture additionally checks the reviewed design-token baseline: 10px
  metadata text, bordered/rounded/padded badge rows, size text in the weak
  text token, priority text in the base text token, and the trivial
  (`rgb(152, 195, 121)`), standard (`rgb(77, 163, 255)`), risky
  (`rgb(224, 108, 117)`), and unclassified (`rgb(136, 136, 136)`) risk tones.

### Root-cause audit: why earlier gates missed the regressions

The audit compares the parent of the layout/overlay fix commit `e9efee8` with
the current implementation. Run from the repository root:

```sh
git show e9efee8^:plugin/gui/view.js | grep -nE "DEFAULT_LAYOUT|columnWidth|wrap: true|scrollX|model.detail|fleet-card-(size|risk|priority)"
git show e9efee8^:plugin/gui/board-model.js | grep -n -A9 "function riskColor"
git show e9efee8^:plugin/test/e2e/harness/visual-layout.ts | grep -nE "column-layout|column-wrap|fleet-detail|task-detail"
git show e9efee8^:plugin/test/e2e/harness/visual-baseline.ts | grep -nE "interface GuiLayoutBaseline|keys:|function diffGuiBaseline"
git log --oneline -- plugin/test/e2e/visual/baselines/gui/gui-side-populated.json
```

The third command has no output and exits 1: the earlier analyzer had no
column-structure or task-detail-overlay checks. The evidence explains each
missed regression class:

- **Wrapped/stacked board columns.** The earlier `view.js` default layout was
  `{ columnsPerRow: 2, columnWidth: "48%", gap: 8, width: 0 }` and the column
  row passed `wrap: true` with no `scrollX`. The earlier
  `gui-side-populated.json` recorded each column at width `287` (48% of the
  623px panel) with only `id`, `width`, and `cardIds`; the layout fingerprint
  had no row positions or wrap/size constraints. Generic overflow and bounds
  analysis still passed because every wrapped column fit inside the panel.
  The visual gate was added after that renderer change, so those wrapped
  baselines simply recorded the broken layout, and baseline history shows the
  file was rewritten again during later visual/theme changes with no review
  gate. The current analyzer adds `column-layout` and `column-wrap`,
  baselines retain column widths and rendered element keys, and the seeded
  `layout=stacked` fixture reproduces the wrapped row and must report both
  rules.
- **Inline task detail at the page bottom.** Earlier `view.js` appended
  `detailNode(...)` directly into the board panel children when `model.detail`
  was present instead of opening the host task dialog. The generic analyzer
  accepted in-panel content that stayed within bounds, and baseline diffing
  compared only a sorted unique key list, so the same detail keys passed where
  they were mounted. The current analyzer adds `task-detail-overlay` whenever
  `fleet-detail` lacks both the `host-dialog-task` and
  `host-dialog-task-frame` ancestors, and the seeded `detail=inline` fixture
  renders the detail into the board panel and must report that violation.
- **Changed severity, size, and risk visuals.** Earlier cards rendered size,
  risk, and priority as plain 11px text (`fleet-card-size-*`,
  `fleet-card-risk-*`, `fleet-card-priority-*`). Earlier `riskColor` resolved
  only `danger` to `status-danger`, `neutral` to `text-weak`, and everything
  else to `text-base`. The layout baseline stored container and column widths
  plus sorted element keys but no text, font size, color, border, radius, or
  padding, so replacing plain
  metadata with badge rows and changing risk tones left the fingerprint
  unchanged. Baseline history shows the fingerprint was refreshed in the
  theme/risk-tone change and again in the fix. The current
  `design-tokens.ts` probe records exact computed styles for size, risk, and
  priority badges and values, compares them against the reviewed
  `gui/design-tokens.json`, and the seeded `design=legacy` fixture restores
  the 11px plain metadata, missing badge border, and legacy risk colors; the
  test requires the diff to report `size-badge.borderTopWidth`,
  `size-badge.borderTopStyle`, `size-s.fontSize`, and every risk tone color.
- **Silent baseline acceptance.** Earlier `run-visual-regression.mjs` treated
  any `--update` argument as `VISUAL_UPDATE=1`, and the visual test wrote the
  baseline files whenever that variable was set, with no review note or
  integrity manifest. The current runner rejects `--update` without a
  `--review-note` of at least 12 trimmed characters, records that note in the
  tracked baseline manifest, and normal runs verify SHA-256 hashes for every
  baseline file. A layout, token, screenshot, or manifest-only edit now either
  fails the gate or appears as an explicit tracked manifest diff with a
  review note; it cannot silently become the new accepted baseline.

The analyzer, design-token, and manifest modules are covered by
`visual-harness.test.tsx` and remain subject to the 100% coverage gate; the
seeded regression fixtures prove the failure paths through the real rendered
plugin and browser. The remaining coverage gap is that the plugin test suite
cannot launch the real OpenCode Desktop host: it loads the actual packaged GUI
modules in a real Chromium browser through the isolated fixture host adapter,
and screenshots are explicitly identified as browser-fixture renders rather
than Desktop application captures. Direct Desktop host verification remains
manual until a launchable host harness exists.

Geometry thresholds are deterministic and platform tolerant:

- GUI layout assertions use `LAYOUT_TOLERANCE_PX = 1` CSS pixel for subpixel
  rounding and platform font metrics. Viewport, panel, and column widths are
  compared within the 1px tolerance; the scenario name, column ids and order,
  card order within each column, and the sorted rendered element keys must
  match exactly. Font-dependent heights and exact text widths are not compared
  across platforms. The browser fixture emulates the packaged view's layout
  props (fixed-width columns with `minW`, disabled shrink, `scrollX`, and
  wrapping controls are mapped to CSS flex/overflow rules), so reviewed column
  widths and baselines are driven by those CSS layout rules rather than system
  font measurements. The layout analyzer itself also rejects a wrapped column
  row, a non-scrolling column row, columns that do not share one row, and
  columns ordered right to left, in addition to generic overflow and clipping
  checks.
- Card design-token assertions are exact with no tolerance. Each probe compares
  the computed `text`, `color`, `fontSize`, border width/style/color,
  `borderRadius`, and `padding` values observed in the browser for size, risk,
  and priority badges and metadata text. Because the fixture maps the packaged
  view's layout and text props deterministically to CSS, these computed values
  are stable across platforms; any changed color token, font size, border,
  radius, or padding fails with a field-level diff.
- TUI assertions operate on terminal cells and require complete lane/card boxes
  to preserve their borders and inner padding. Lane and card widths are derived
  from the captured boxes rather than hardcoded: complete lanes must agree with
  the first lane's width and header geometry, complete cards must match the
  lane's inner width and stay inside the lane, and populated/blocked panel
  captures must contain at least one complete lane and card box so an empty
  analysis cannot pass. The board columns live in a horizontal scrollbox, so a
  lane clipped at the viewport edge is expected horizontal scrolling; every
  fully visible lane and card is validated. The open sort dialog is an
  intentional modal overlay, so its frame check verifies row bounds without
  treating the overlay occlusion as a layout defect.

### Reviewed baselines and screenshots

Reviewed baselines live under `plugin/test/e2e/visual/baselines/`:

- `gui/<scenario>.json` holds the reviewed GUI layout fingerprint. Viewport,
  panel, and column widths are compared with the 1px tolerance; the scenario
  name, column ids and order, card order within each column, and rendered
  element keys must match exactly.
- `gui/design-tokens.json` holds the reviewed exact computed design-token
  snapshot for the token-variant board's size, risk, and priority badges and
  metadata text, including all four size labels and all four risk tones.
- `tui/<scenario>.txt` holds the normalized terminal frame snapshot compared
  line by line.
- `review.json` is the reviewed baseline manifest. It records the manifest
  version, `reviewed: true`, the review note, and a sorted entry with the
  relative path and SHA-256 digest of every file under
  `plugin/test/e2e/visual/baselines/` except `review.json` itself. Normal runs
  recompute those digests and fail on a missing, changed, or unexpected
  baseline file or a malformed manifest; update runs rewrite the manifest with
  the supplied review note.
- `screenshots/gui/<scenario>.png` holds the reviewed full-resolution PNG
  screenshot captured from the actual packaged GUI modules rendered in a real
  Chromium-family browser through the isolated fixture host adapter. These are
  browser-fixture renders, not screenshots of an OpenCode Desktop application
  session; the Desktop host cannot be launched by the plugin test suite, so
  direct Desktop verification remains a manual, out-of-band check. The browser
  fixture uses an isolated temporary profile and loopback server, so it never
  edits the user's layout or `drafts.sqlite`.
- `screenshots/tui/<scenario>.svg` holds the reviewed monochrome SVG rendering
  of the captured terminal frame.

The screenshots are reviewable visual artifacts. A reviewer (human or agent)
can inspect the GUI PNGs for hierarchy, spacing, alignment, contrast, wrapping,
clipping, overflow, overlap, and affordance clarity, and the TUI SVGs for
hierarchy, spacing, alignment, wrapping, clipping, overflow, overlap, and
affordance clarity in addition to the deterministic geometry assertions. The
TUI SVGs intentionally render plain terminal text in one high-contrast fill
because captured frames carry no ANSI color attributes; TUI color and contrast
review is therefore out of scope for the SVG artifact. Every baseline-checked
scenario writes fresh screenshots, geometry reports, and normalized frames to
the gitignored `plugin/test/e2e/visual/artifacts/` directory before its layout
and baseline assertions run, so even a failing baseline capture can be
inspected locally without modifying tracked files. Extra host-attribute and
rectangle assertions for the mobile placement scenario run before it writes
that scenario's artifacts, and seeded regression captures are asserted
directly rather than persisted as baseline artifacts.

### Seeded layout and design regression fixtures

The gate is proven against seeded regression fixtures:

- The Desktop GUI fixture supports `?layout=broken`, which applies the seeded
  pre-fix failure mode to the real rendered plugin: a non-scrollable column row
  (`overflow: visible`), 400px fixed-width columns that exceed the panel, and
  card titles that overflow their card box. The visual test asserts that
  `analyzeGuiLayout` reports `horizontal-overflow` and `card-spill` for this
  fixture. If a future change removes the real layout constraints, the normal
  populated scenarios fail the column-layout, column-wrap, or card-spill
  assertions.
- `?layout=stacked` applies the pre-fix wrapped-column layout to the real
  rendered plugin: the column row uses `overflow: visible` with
  `flex-wrap: wrap`, and columns take 48% width instead of a fixed 230px
  horizontal row. The visual test asserts `column-layout` on `fleet-columns`
  and `column-wrap`, proving the analyzer rejects folded columns that still fit
  inside the panel.
- `?detail=inline` opens a populated task card but appends the detail into the
  board panel instead of mounting the host task dialog overlay. The visual test
  asserts `task-detail-overlay` on `fleet-detail` with the message that task
  detail must render inside the host task dialog overlay.
- `?design=legacy` restores the pre-fix card styling to the real rendered
  plugin: badge borders, radius, and padding are removed, metadata text uses
  11px fonts, and risk colors use the legacy plain-text palette. The visual
  test compares the captured token probe against `gui/design-tokens.json` and
  requires differences for the size badge border width and style, the size
  text font size, and the risky, standard, trivial, and unclassified risk
  colors.
- `plugin/test/e2e/visual/fixtures/broken-tui-panel.txt` and
  `broken-tui-popup.txt` contain seeded broken terminal frames with card text
  spilling past card borders, a clipped lane header/border, footer text
  overlapping a popup border, and content rendered outside the popup. The
  visual tests assert that `analyzeTuiLayout` reports `clipped-column`,
  `card-spill`, `border-overlap`, and `popup-overflow`.

### Running the visual gate and updating baselines

Run the visual/layout regression gate from the repository root through the
selected-VM isolated runner:

```sh
python3 scripts/run_ui_tests_vm.py --suite visual
```

The runner executes the gate inside the guest with
`OC_FLEET_UI_ISOLATION=vm` and the root-owned run channel; the same real visual
tests run only through guarded VM suites such as `--suite visual`,
`--suite e2e`, `--suite all`, or `--suite coverage`. CI and release workflows
run headless gates only and never authorize real UI. The Desktop GUI scenarios
require a Chrome or Chromium executable (or
`OPENCODE_GUI_BROWSER`/`CHROME_PATH`) inside the guest; the TUI scenarios
require macOS or Linux via `supportsRealTerminalHost` and skip on unsupported
platforms while the analyzer unit/contract tests still run.

When a layout, design, or visual change is intentional, update and review the
baselines from the repository root with an explicit review note:

```sh
python3 scripts/run_ui_tests_vm.py \
  --update-baselines \
  --review-note "Reviewed refreshed GUI/TUI screenshots and card badge tokens"
```

The runner executes `plugin/test/e2e/run-visual-regression.mjs --update` with
the `--review-note` argument inside the guest, then copies the reviewed
baselines back to the worktree only when the whole update run succeeds. The
script accepts only `--update` and `--review-note <text>`, requires a non-empty
note of at least 12 trimmed characters when updating, rejects unknown arguments
with a nonzero exit, and sets `VISUAL_UPDATE=1` plus the trimmed
`VISUAL_REVIEW_NOTE` for the same visual test files. Update mode rewrites the
reviewed GUI layout fingerprints, token snapshots, TUI text snapshots, and
PNG/SVG screenshot artifacts under `plugin/test/e2e/visual/baselines/`; the
final manifest test writes `plugin/test/e2e/visual/baselines/review.json` with
the review note and SHA-256 hashes for every baseline file. If any deterministic
layout assertion or test fails, the command exits nonzero; fix the regression
first and do not commit baselines from a failing run.

There is no direct invocation path in a kept guest: `--keep` still revokes the
guest attestation channel on suite exit, and all real visual/baseline commands
must go through the guarded audited runner. The visual test module requires a
valid `VISUAL_REVIEW_NOTE` whenever `VISUAL_UPDATE=1` and fails rather than
overwriting baselines without one. A normal visual run deletes both
`VISUAL_UPDATE` and `VISUAL_REVIEW_NOTE`, so stale shell values cannot
overwrite baselines, and its manifest test fails if any baseline file was
changed, removed, or added without a matching reviewed `review.json`.

Update mode is allowed only for reviewed intentional changes. Before
committing, inspect the refreshed PNG and SVG screenshots and the
`git diff -- plugin/test/e2e/visual/baselines` for visual quality and design
correctness: hierarchy, spacing, alignment, contrast, wrapping, clipping,
overflow, overlap, affordance clarity, layout fingerprints, token values, and
the review note/hash changes in `review.json`. Commit the layout change, the
reviewed baseline files, and the updated manifest together.

Never update baselines to hide a layout violation: if the deterministic layout
assertions fail, fix the layout first, then update the reviewed baselines. After
committing, run `python3 scripts/run_ui_tests_vm.py --suite visual` without the
update trigger and confirm it passes without modifying tracked files.

## Primary sources

Both series are by J.B. Rainsberger and are hosted on
[The Code Whisperer](https://blog.thecodewhisperer.com/).

### Boundary-test series

- [Beware the Integrated Tests Scam (was Integrated Tests Are a Scam)](https://blog.thecodewhisperer.com/series#beware-the-integrated-tests-scam-was-integrated-tests-are-a-scam)
  — series index.
- [Beware the Integrated Tests Scam](https://blog.thecodewhisperer.com/permalink/integrated-tests-are-a-scam)
- [Clearing Up the Integrated Tests Scam](https://blog.thecodewhisperer.com/permalink/clearing-up-the-integrated-tests-scam)
  — integrated versus integration, programmer versus customer tests, and the
  limits of mocking unowned types.
- [Interlude: Basic Correctness](https://blog.thecodewhisperer.com/permalink/interlude-basic-correctness)
- [Which Kinds of Tests Should I Write? Revisited](https://blog.thecodewhisperer.com/permalink/which-kinds-of-tests-should-i-write-revisited)
  — programmer tests versus customer tests.
- [Who Tests the Contract Tests?](https://blog.thecodewhisperer.com/permalink/who-tests-the-contract-tests)
  — syntax and semantics, and the correspondence between collaboration stubs
  and expectations and contract results.
- [A Contract Is Just An Understanding](https://blog.thecodewhisperer.com/permalink/a-contract-is-just-an-understanding)
  — contracts as records of negotiated understanding.
- [Simulating Failure in Collaboration Tests](https://blog.thecodewhisperer.com/permalink/limiting-beliefs-and-unstated-assumptions)
  — crash-test dummies for failure paths.
- [Getting Started with Contract Tests](https://blog.thecodewhisperer.com/permalink/getting-started-with-contract-tests)
- [Contract Tests: An Example](https://blog.thecodewhisperer.com/permalink/contract-tests-an-example)

### Dependency Inversion Principle series

- [Dependency Inversion Principle (DIP)](https://blog.thecodewhisperer.com/series#dependency-inversion-principle-dip)
  — series index.
- [Demystifying the Dependency Inversion Principle](https://blog.thecodewhisperer.com/permalink/consequences-of-dependency-inversion-principle)
  — push implementation choices up the call stack; never call the container
  from production code.
- [Injecting dependencies doesn't have to hurt](https://blog.thecodewhisperer.com/permalink/injecting-dependencies-doesnt-have-to-hurt)
  — the granularity ladder, no service locator, split the class instead of
  bundling a context object, and setter injection as a transient step.
- [Refactor Your Way to a Dependency Injection Container](https://blog.thecodewhisperer.com/permalink/refactor-your-way-to-a-dependency-injection-container)
  — the container as an emergent artifact of deduplicating the entry point.
- [Keep Dependency Injection Simple](https://blog.thecodewhisperer.com/permalink/keep-dependency-injection-simple)
  — dependency injection without a required container or factory layer.
- [Designing the Entry Point](https://blog.thecodewhisperer.com/permalink/designing-the-entry-point)
  — composition at the entry point.
- [Code Rejects Inheritance-Based Reuse: An Example](https://blog.thecodewhisperer.com/permalink/code-rejects-inheritance-based-reuse-an-example)
  — inheritance extraction as a temporary design probe, not a reuse mechanism.
- [Use Your Singletons Wisely: Ten Years Later](https://blog.thecodewhisperer.com/permalink/use-your-singletons-wisely-ten-years-later)
  — rejection of test-only singleton setters as a final design.
- [From dependent tests to independent tests to independent assertions](https://blog.thecodewhisperer.com/permalink/from-dependent-tests-to-independent-tests-to-independent-assertions)
  — assertion independence and the missing-abstraction heuristic.
