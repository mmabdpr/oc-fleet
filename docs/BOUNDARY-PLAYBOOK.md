# Boundary testing and dependency-inversion playbook

Audience: software developers and reviewers who want a practical,
language-agnostic guide to boundary testing and dependency inversion. This
playbook is portable: the vocabulary and decisions apply to C#, TypeScript, and
any other stack.

The examples are taken from this repository so every excerpt can be checked
against current code; the file paths are repository-relative. Fixture values
inside the excerpts, such as `/repo` or
`file:///tmp/pkg/package.json`, are the literal strings the tests use as data,
not locations in this checkout.

The oc-fleet project applies the same testing program, described in
[TESTING.md](TESTING.md), and the same read/write separation, described in
[CQRS.md](CQRS.md). The portable companion
[CQRS-PLAYBOOK.md](CQRS-PLAYBOOK.md) applies the same dependency direction to
read and write paths. Use this playbook to set up a new system, review an
existing one, or explain a decision to a team that does not work in this
repository.

## 1. Purpose: confidence without the integrated-tests scam

Write **programmer tests** for programmer confidence and design feedback. Write
**customer tests** for customer confidence. Do not ask one suite to do both.
Programmer tests are microtests, collaboration tests, and contract tests.
Customer tests may run end to end because their job is acceptance, not proof
that our own components are basically correct.

Do not use **integrated tests** to check our own components' correctness. An
integrated test is a test whose result depends on more than one non-trivial
behavior of our own code. It hides design problems, duplicates setup, makes a
failure hard to localize, and produces a slow suite that still misses behavior.
An **integration test** is different: it exercises one real external boundary.
Keep true integration tests thin, and add unit, collaboration, or contract
coverage first.

The working rule is simple:

- If the test result changes when two of our own components change, it is an
  integrated test. Split it until each behavior has its own focused test.
- If the test depends on an unowned API, move that API behind a narrow port and
  test the adapter at the real boundary.

## 2. The four test kinds

Every new or changed test is classified as exactly one of these kinds. A test
file may contain several kinds, but each test has one purpose. Record the kind
in the test name, the file header, or the review evidence.

| Kind | Subject | Collaborators | Use it for |
| --- | --- | --- | --- |
| State-based unit (microtest) | One behavior of one subject through its public interface | None, or deterministic doubles whose behavior is irrelevant | Calculations, decisions, parsing, validation, state transitions, error mapping |
| Collaboration | How a client talks to its collaborators | Stubs, expectations, spies, or lightweight fakes | The client's side of a conversation and its reaction to results |
| Contract | The semantic behavior clients rely on from a supplier | Every implementation clients can receive | Port semantics, including fakes and crash-test doubles |
| True external-boundary integration | One real third-party or system boundary reached through the production wiring | The production wiring and the real boundary | Proving the wiring reaches the adapter and our understanding of the external system |

### 2.1 State-based unit test (microtest)

A microtest drives one behavior through a public interface and asserts on an
observable outcome: a returned value, a state transition, or a mapped error. It
asserts on outcomes, not on which internal methods were called. This is the
default kind.

```csharp
// tests/OcFleet.Tests/BoardCommandCoverageTests.cs
[Fact]
public void CommandHandlerConstructorDependsOnlyOnWritePort()
{
    // Arrange
    var constructor = typeof(BoardCommandHandler).GetConstructors().Single();

    // Act
    var parameterTypes = constructor.GetParameters()
        .Select(parameter => parameter.ParameterType)
        .ToArray();

    // Assert
    Assert.Equal([typeof(IBoardWritePort)], parameterTypes);
}
```

```ts
// plugin/test/plugin-version.test.ts
test("pluginVersion returns a valid version string", () => {
    // Arrange
    const source = new URL("file:///tmp/pkg/package.json")

    // Act
    const version = pluginVersion({ version: "1.2.3" }, source)

    // Assert
    assert.equal(version, "1.2.3")
})
```

A microtest must not reach across a boundary to prove a business rule. If it
needs a database, a network call, or a process to answer a question about our
own decision, the production code is coupled to a detail; inject a port
instead.

### 2.2 Collaboration test

A collaboration test exercises how a client talks to its collaborators. The
subject is the client; its neighbors are replaced. The test documents the
client's side of the conversation: which messages it sends, with which inputs,
and how it reacts to the results it receives.

```csharp
// tests/OcFleet.Tests/BoardCommandCoverageTests.cs
[Fact]
public void HandlerAddDelegatesToWritePort()
{
    // Arrange
    var port = new FakeWritePort();
    var handler = new BoardCommandHandler(port);
    var request = new AddTaskRequest { Title = "New task", Actor = "worker" };

    // Act
    var task = handler.Add(request);

    // Assert
    Assert.Same(port.Result, task);
    Assert.Equal(["AddTask:New task"], port.Calls);
}
```

```ts
// plugin/test/gui-ipc.test.ts (excerpt)
test("callServer posts the input to the sidecar RPC and unwraps output", async () => {
    const { http, calls } = fakeHttp(() => Response.json({ output: { ok: true, root: "/repo" } }))
    const result = await callServer(
        context(() => endpoint()),
        "/repo",
        "call",
        {
            method: "fleet_status",
            params: { ready: true },
        },
        http,
    )

    assert.deepEqual(result, { ok: true, root: "/repo" })
    assert.equal(calls.length, 1)
    // ... assertions on the recorded URL, method, headers, and JSON body
})
```

The setup and the `fakeHttp` collaborator are Arrange, the single `callServer`
call is Act, and the assertions on the returned value and the recorded request
are Assert.

A collaboration test does not prove that the supplier behaves as assumed. A
stub is a claim about a contract result; an expectation is a claim about a
contract action. Both claims must be backed by a contract test for that port.

### 2.3 Contract test

A contract test documents the **semantic** behavior clients rely on from a
supplier. Syntax (names, parameter and return types, declared errors) is often
checked by the compiler. The contract test checks semantics: how inputs map to
outputs, which side effects are permitted, and when errors are raised. A test
that only checks that a method exists is not a contract test.

Run the same contract against every implementation clients can receive: the
production adapter and every fake used by collaboration tests. A crash-test
double either runs through the same suite or has its own contract test that
pins the failure class it mirrors (see section 5). A test that passes for only
one implementation is an implementation test, not a contract test.

```csharp
// tests/OcFleet.Tests/Contracts/BoardSourceContract.cs
[Fact]
public void OpensTheInitializedBoard()
{
    // Arrange
    ArrangeInitializedBoard(Root);
    var source = CreateSource();

    // Act
    var board = source.Open(Root);

    // Assert
    Assert.Equal(Root, board.Root);
    Assert.Equal(FleetRoot.BoardPath(Root), board.DatabasePath);
}
```

The abstract suite is the contract; each concrete subclass supplies one
implementation and its fixture:

```csharp
// tests/OcFleet.Tests/Contracts/BoardSourceContract.cs
public sealed class SqliteBoardSourceContract : BoardSourceContract
{
    protected override IBoardSource CreateSource() =>
        new SqliteBoardSource(new SystemGitProbe());

    protected override void ArrangeInitializedBoard(string root) =>
        new SqliteBoardStore(root, create: true).EnsureCreated();

    protected override void ArrangeMissingBoard(string root)
    {
        // No file is created; absence is the state under test.
    }
}
```

The TypeScript suites use the same idea with a factory function. The suite
infrastructure registers one case per implementation:

```ts
// plugin/test/contracts/contract-suite.ts
export function defineContractSuite<T>(
    port: string,
    implementations: readonly ContractImplementation<T>[],
    cases: readonly ContractCase<T>[],
): void {
    for (const implementation of implementations) {
        for (const contractCase of cases) {
            test(`${port} contract [${implementation.name}]: ${contractCase.name}`, async (t) => {
                const subject = implementation.create(t)
                await contractCase.run(t, subject)
            })
        }
    }
}
```

```ts
// plugin/test/contracts/filesystem.ts
{
    name: "mkdir creates the directory and its missing parents",
    run(_t, subject) {
        // Arrange
        const directory = subject.filesystem.join(subject.root, "nested", "logs")

        // Act
        subject.filesystem.mkdir(directory)

        // Assert
        assert.equal(subject.filesystem.exists(directory), true)
    },
}
```

The contract is the understanding, not a legal weapon. When the understanding
changes, update the contract suite and the collaboration tests together.

### 2.4 True external-boundary integration test

An integration test exercises one real third-party or system boundary: a
database driver, an HTTP client, a filesystem API, a process boundary, a
message broker, or a platform SDK. It is thin. Its purpose is to prove that the
production wiring reaches the external system and that our understanding of
that system is correct, not to prove our business logic.

Running the contract suite against the real adapter does not make that run an
integration test. It stays a Contract test: it proves the adapter honors the
port's semantics, but it does not prove that the composition root chooses that
adapter. Keep one thin true-boundary case at the composition root, where the
production adapter is wired and driven against the real system:

```csharp
// tests/Example.Tests/CompositionRootTests.cs
[Fact]
public void WiresTheFileRateSourceIntoTheConverter()
{
    // Arrange
    var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.json");
    File.WriteAllText(path, """{"USD":1.25}""");
    var converter = CompositionRoot.Create(path);

    // Act
    var result = converter.ConvertToBase(4m, "USD");

    // Assert
    Assert.Equal(5m, result);
}
```

The shared contract suite still runs against every implementation clients can
receive, including the real adapter; that run is classified as Contract
(section 2.3). The composition-root test is the single true external-boundary
integration for the slice: it covers the real filesystem and JSON boundary
together with the wiring, which the port double cannot exercise.

The TypeScript package-version test is a thin check of the real filesystem
adapter and the manifest the plugin ships with:

```ts
// plugin/test/plugin-version.test.ts
test("plugin version comes from the real package metadata", () => {
    // Arrange
    const filesystem = nodeFilesystem

    // Act
    const version = loadPluginVersion(filesystem)

    // Assert
    assert.equal(version, pkg.version)
    assert.match(version, /^\d+\.\d+\.\d+$/)
})
```

Every retained integration test documents **why it is a true boundary** in its
file header or review evidence. "It was easier" and "it raised coverage" are
not reasons. If the test depends on more than one of our own non-trivial
behaviors, it is an integrated test and must be split.

## 3. Ports and adapters: wrap what we do not own

Do not mock types we do not own. Third-party interfaces are wide, internally
inconsistent, and free to change. Mocking them couples our tests to their
implementation and produces brittle failures unrelated to our behavior. Instead:

1. Define a narrow port that expresses only the behavior our code needs.
2. Implement the port in an adapter that calls the third-party API.
3. Test the adapter at the real boundary by running the shared contract suite
   against it (section 5).
4. Test the rest of the system against the port with microtests, collaboration
   tests, and contract tests.

The port belongs to us even when the implementation is third-party. Keep it
small enough that the contract suite can describe its semantics completely. Do
not expose a wide SDK, a raw connection, or an implementation type through the
port.

```csharp
// src/OcFleet.Core/BoardStore.cs
public interface IBoardSource
{
    FleetBoard Open(string root);
}
```

```ts
// plugin/src/ports.ts
export type PluginFilesystem = {
    resolve(...segments: string[]): string
    join(...segments: string[]): string
    dirname(path: string): string
    exists(path: string): boolean
    stat(path: string): { size: number; mtimeMs: number }
    read(path: string | URL): string
    append(path: string, data: string): void
    writeNew(path: string, data: string): void
    mkdir(path: string): void
    rename(from: string, to: string): void
    link(from: string, to: string): void
    unlink(path: string): void
    remove(path: string): void
}
```

The adapter is the only place that knows the third-party API. In this
repository the SQLite adapter is `SqliteBoardSource` in
`src/OcFleet.Core/BoardStore.cs` and the Node adapter is `nodeFilesystem` in
`plugin/src/ports.ts`. The corresponding contract suites live under
`tests/OcFleet.Tests/Contracts/` and `plugin/test/contracts/`.

Avoid a wide port that exposes both reading and writing when clients need only
one half. Split it. The CQRS section below makes that concrete.

## 4. Composition roots and injection

An entry point is a **composition root**. It wires the object graph, chooses
implementations, and contains no business logic. Everything below the entry
point receives collaborators through an interface. It does not construct
services, look them up, or reach for global state.

Push `new` up the call stack until the implementation choices collect at the
entry point. This makes duplication visible, keeps dependencies explicit, and
leaves a loose network of narrow abstractions with understood contracts.

```csharp
// src/OcFleet.Cli/Composition.cs
internal static class Composition
{
    /// <summary>
    /// Composition root. Wires the real adapters around the process
    /// boundaries; contains no command logic.
    /// </summary>
    internal static CliHost CreateHost()
    {
        var console = new SystemConsole();
        var environment = new SystemEnvironment();
        var git = new SystemGitProbe();
        var roots = new FleetRootLocator(git);
        var boards = new SqliteBoardSource(git);
        return new CliHost(
            console,
            environment,
            roots,
            new FleetBoardSource(roots, boards),
            new FleetInitializerAdapter(git),
            new FleetQuotaProbe(),
            new SystemDoctorProbe(git));
    }
}
```

```ts
// plugin/src/server.ts (excerpt)
const pluginVersion = loadPluginVersion(nodeEnginePorts.filesystem)
const nodePluginLog = new PluginLog({
    clock: { now: () => nodeClock.now() },
    timer: nodeLogTimer,
    transport: {
        ingest: async (records, origin, batchRoot) => {
            const port = engineFor(batchRoot, { ports: nodeEnginePorts, pluginLog: nodePluginLog })
            return await port.ingest(records, origin, batchRoot)
        },
    },
})

const serverDeps: FleetServerDeps = {
    engine: (projectRoot) => engineFor(projectRoot, { ports: nodeEnginePorts, pluginLog: nodePluginLog }),
    pluginLog: nodePluginLog,
    maintenanceLease: createFileMaintenanceLease(nodeEnginePorts.filesystem, nodeClock, (line) => console.warn(line)),
    ids: nodeIds,
    clock: nodeClock,
    pid: process.pid,
    setInterval,
    clearInterval,
    defer: setTimeout,
    console,
}
```

The process boundary ports are collected in one object and passed to
`setupFleetServer`, so the server never reaches for `console`, timers, or the
filesystem itself. Only the fields a test needs are shown.

The composition root may be covered by a state-based unit test over fakes. When
it wires a production adapter against a real system, cover that slice with the
single thin true-boundary integration case (section 2.4). It should not grow
business rules: if a decision appears in the root, move it down into a subject
that can be tested without the whole graph.

### Injection order

When deciding where a dependency enters, use the smallest commitment first:

1. **Method parameter** when in doubt.
2. **Constructor parameter** when several methods of the same class use it.
3. **Split the class** when the constructor becomes uncomfortable or the class
   uses groups of dependencies at different times. Do not create a grab-bag
   context object to avoid the split.

Setter injection is a transient refactoring step, not a destination. A
dependency injection container is an optional artifact of deduplicating the
entry point; production code must never call it. Hand-written composition is a
healthy default.

## 5. Contract suites and crash-test doubles

A contract suite is shared infrastructure, not a copy-pasted test. It has two
parts:

- **Implementations** that clients can receive, each with a fixture.
- **Semantic cases** that every implementation must satisfy.

The .NET suites use an abstract base class with `[Fact]` methods and a concrete
subclass per implementation. The plugin suites use `defineContractSuite` and a
factory per implementation. Both patterns make the fake run the same cases as
the adapter, so the fake cannot drift.

### Crash-test doubles

A **crash-test double** is a test double whose only job is to raise the errors
the real supplier can raise. It is not a working fake with one method
overridden to throw. Failure paths matter because an in-memory fake usually
cannot fail the way a network, filesystem, or database supplier can.

Rules for crash doubles:

- One double per failure class, not one double for every method.
- No single double must implement the whole contract; the set covers it
  collectively.
- Happy-path and failure-path doubles are disjoint and must not contradict
  each other.
- Every crash double runs through the same contract suite, or has its own
  contract test that pins the failure class it mirrors.
- A collaboration test may use a crash double only when a contract case states
  the same failure response.

| Language | Port | Working fake | Crash-test doubles | Contract suite |
| --- | --- | --- | --- | --- |
| C# | `IBoardSource` | `RecordingBoardSource` spy | `CrashBoardSource` | `tests/OcFleet.Tests/Contracts/BoardSourceContract.cs` |
| C# | `IBoardStoreFactory` | `RecordingBoardStoreFactory` spy | `CrashBoardStoreFactory` | `tests/OcFleet.Tests/Contracts/BoardStoreFactoryContract.cs` |
| TypeScript | `PluginFilesystem` | `memoryFilesystem` | `missingFileFilesystem`, `existingLeaseFilesystem`, `readOnlyFilesystem` | `plugin/test/contracts/filesystem.ts` |
| TypeScript | `SessionQuery` / `SessionCommand` | `memorySessionClient` | `deniedSessionHost` | `plugin/test/contracts/session-client.ts` |

The repository-level rationale and the known gaps are recorded under
`tests/OcFleet.Tests/Contracts/README.md` and
`plugin/test/contracts/README.md`. Read them before adding a double; a private
fixture that disagrees with a contract case is a fixture defect, not a missing
implementation.

### Collaboration/contract correspondence

Maintain the correspondence by hand:

- A **stub** corresponds to a contract test's **asserted result**. When a
  collaboration test stubs a supplier to return a value, a contract test states
  that value for the same class of input.
- An **expectation** corresponds to a contract test's **action**. When a
  collaboration test expects a supplier to receive a message, a contract test
  describes what happens when the supplier receives it.

If a stub or expectation has no matching contract case, the assumption is
unverified. Write the case or record the risk. Do not let doubles drift.

## 6. Arrange-Act-Assert

Every test follows Arrange-Act-Assert:

- **Arrange** builds the fixture and inputs.
- **Act** performs exactly one behavior under test.
- **Assert** checks the observable outcome.

Rules:

- One behavior per test and one Act.
- No logic in the arrange or assert phases. A loop that computes an expected
  value, an `if` that chooses the assertion, or a conditional in the arrange
  is a sign the test is doing too much.
- Multiple assertions are acceptable only when they check one tightly related
  outcome. If they cannot all move to the bottom after the Act, the test has
  more than one Act; split it.
- An exception assertion is still one Act: capture the attempt, then assert on
  the error type or code.

The existing suites in this repository label the phases explicitly. Two
concrete patterns to copy:

- `BoardSourceContract.OpensTheInitializedBoard` in
  `tests/OcFleet.Tests/Contracts/BoardSourceContract.cs` (quoted in section
  2.3): one Arrange block, one `Open` Act, assertions that read the outcome.
- The `mkdir creates the directory and its missing parents` case in
  `plugin/test/contracts/filesystem.ts` (quoted in section 2.3): the directory
  path is arranged, `mkdir` is the only Act, and the assertion checks the
  observable result.

Follow that style for new tests.

## 7. Commands, queries, and shared boundary types

Every system should separate read paths from write paths (CQRS in the narrow,
in-process sense). This is not a second architecture beside the testing
program; it is the same dependency direction applied to reads and writes.

- **Commands** mutate state through narrow command handlers and write ports.
  A command handler does not receive a query port or a concrete store.
- **Queries** return read models through separate query handlers and read
  ports. A query handler has no write path at all.
- Do not share a mutable read/write model where separation is practical. A
  read model is an immutable projection; it may carry a domain snapshot, but it
  must not expose the write API, a mutable store, or a connection.
- Command and query handlers are injected at composition roots.
- A shared type crossing the boundary is classified deliberately. If the same
  type is a write request and a read model, split it or state why the shared
  shape is safe.

The board slice shows the shape. `IBoardReadPort` in
`src/OcFleet.Core/FleetReadModels.cs` exposes only read members;
`IBoardWritePort` in `src/OcFleet.Core/FleetCommands.cs` exposes only mutating
members. Each composition root constructs its handlers over the matching
adapters. For the CLI, `FleetBoardSource.Open` in
`src/OcFleet.Cli/Program.cs` (lines 890-897) creates `BoardQueryHandler` over
`FleetBoardReadAdapter` and `BoardCommandHandler` over
`FleetBoardWriteAdapter`; the engine's `FleetBoardSource.Open` in
`src/OcFleet.Engine/Program.cs` (lines 1859-1860) does the same, and the
daemon's `FleetBoardStatusReadPort.ReadStatus` in
`src/OcFleet.Daemon/Program.cs` (line 955) uses the read handler alone.

The narrow-port wiring does not live in `src/OcFleet.Cli/Composition.cs` or
`src/OcFleet.Core/BoardStore.cs`. `Composition.CreateHost` wires only the
process-level adapters — console, environment, git probe, root locator, and the
SQLite board source — and contains no command logic. `SqliteBoardSource.Open`
in `src/OcFleet.Core/BoardStore.cs` implements the storage adapter and
constructs the delivery handlers it opens with; it never chooses an
`IBoardReadPort` or `IBoardWritePort` implementation. The port wiring lives in
the `*Source` classes at each entry point.

Test each side with its own port double:

- `tests/OcFleet.Tests/BoardQueryCoverageTests.cs` uses a fake read port and
  asserts the read model returned by each query.
- `tests/OcFleet.Tests/BoardCommandCoverageTests.cs` uses a recording write
  port and asserts each write is forwarded exactly once.
- `QueryHandlersDependOnlyOnQueryPorts` and
  `GuardrailRejectsAQueryHandlerThatDependsOnAWritePort` in
  `tests/OcFleet.Tests/ArchitectureGuardrailTests.cs` pin that a query handler
  can reach only read ports and a command handler only write ports.

For the full rule and the guardrail, see [CQRS.md](CQRS.md); the portable
form is [CQRS-PLAYBOOK.md](CQRS-PLAYBOOK.md).

## 8. Coverage is a floor, not behavior coverage

Metric coverage is enforced at 100% for every metric on hand-written product
code: line, branch, and method for the .NET projects; statements, branches,
functions, and lines for the plugin. The exact commands, exclusions, and
negative proof live in [COVERAGE.md](COVERAGE.md).

Coverage proves that a line or branch executed. It does not prove that the
behavior is correct, meaningful, or protected. A suite can reach 100% while
asserting almost nothing.

Therefore:

- Write tests for behavior first; use coverage to find gaps, not to define the
  test list.
- Never lower a threshold, add an exclusion for hand-written code, or skip a
  test to reach the floor.
- Never add an integrated test solely to raise a number.
- Prefer refactoring toward an injected collaborator or a narrow port over
  hiding the hard-to-test code behind an exclusion.
- Generated-code exclusions are limited to documented generated code and
  unavoidable platform shims.

## 9. Anti-patterns and the replacement

| Anti-pattern | Why it fails | Replace with |
| --- | --- | --- |
| Integrated test used as our safety net | Couples several of our behaviors; failure does not localize | Microtests, collaboration tests, contract tests; keep integration thin |
| Mocking a type we do not own | Couples tests to a third-party implementation | Narrow owned port plus an adapter tested at the real boundary |
| Service locator | Hides dependencies and makes behavior depend on ambient state | Constructor or method injection from the composition root |
| Singleton or static mutable state | Hides lifetime and coupling; makes tests order-dependent | One instance created at the composition root and injected |
| Test-only singleton setter | Works around hidden coupling instead of fixing it | Inject the collaborator; at most a transient refactoring step |
| Inheritance-based reuse | Couples the subclass to the superclass implementation | Composition and delegation; use inheritance only as a temporary design probe |
| Signature-only contract test | Proves a method exists, not what clients rely on | Assert semantic results, side effects, and error classes |
| Coverage-driven test | Exercises code without stating behavior | Write the behavior first and let coverage report gaps |
| Wide port exposing the whole SDK | Makes the boundary hard to fake and hard to describe | Narrow port with only the behavior clients need |
| Business logic in the entry point | Cannot be tested without the whole graph | Move the decision down to an injected subject |
| Shared mutable read/write model | A query can accidentally mutate and hide coupling | Separate read models and write requests |
| Private double that drifts from the adapter | Collaboration tests pass while production fails | Run the double through the shared contract suite |

## 10. Requirement map

| Requirement | What the playbook requires | Where this document covers it |
| --- | --- | --- |
| Full coverage | 100% line, branch, and method coverage for .NET and 100% statements, branches, functions, and lines for the plugin; never lower thresholds, add hand-written exclusions, or skip tests | Section 8; the commands and exclusions stay in [COVERAGE.md](COVERAGE.md) |
| Test classification and boundaries | Classify every test as state-based unit, collaboration, contract, or true external-boundary integration; do not use integrated tests for our own correctness; document why each integration test is a true boundary; contract tests check semantics; do not mock unowned types | Sections 1, 2, 3, and 5; the four-kind table in section 2 and the contract/crash-double rules in section 5 |
| Narrow abstractions and composition | Depend on narrow abstractions at boundaries; push implementation choices to composition roots; inject collaborators; no service locators, singletons, static mutable state, or inheritance-based reuse; wrap third-party APIs in adapters and test the adapter at the real boundary; no mocking unowned types | Sections 3, 4, and 9 |
| Arrange-Act-Assert | Arrange-Act-Assert, one behavior per test, no logic in the arrange or assert phases | Section 6; concrete evidence: `BoardSourceContract.OpensTheInitializedBoard` in `tests/OcFleet.Tests/Contracts/BoardSourceContract.cs` and the `mkdir creates the directory and its missing parents` case in `plugin/test/contracts/filesystem.ts` |
| Read/write separation | Commands write through narrow command handlers and write ports; queries read through separate query ports and never mutate; handlers injected at composition roots; shared boundary types classified deliberately | Section 7; the full guardrail is in [CQRS.md](CQRS.md) |

## 11. Adoption checklist

Use this list when starting a system or reviewing one that already exists.

1. List every unowned boundary: database, network, filesystem, process,
   platform SDK, clock, identity source.
2. Define one narrow owned port per boundary. Keep read and write halves
   separate.
3. Implement each port in an adapter and run the shared contract suite against
   it at the real boundary (section 5).
4. Create the composition root. Wire all adapters there; keep business logic
   out of it, and add one thin true external-boundary integration test with a
   stated reason.
5. Add a contract suite per port. Run it against the production adapter and
   every exported fake.
6. Add crash-test doubles for the failure classes clients rely on, and pin each
   one with the matching contract case.
7. Classify every test. Delete or split any test that depends on more than one
   of our own non-trivial behaviors.
8. Make every test follow Arrange-Act-Assert with one Act.
9. Split commands and queries. Test each side with its own port double.
10. Turn on the coverage floor. Fix behavior gaps by writing behavior tests or
    refactoring; never by excluding hand-written code.

## 12. Boundary declarations for a change

For a concrete change, the playbook can be recorded through a short, risk-based
declaration. It is not a design document, and it is not required for every
change.

### When the declaration is required

A change declares its boundary when it adds or changes production code that
reaches an unowned boundary — a database, network, filesystem, process,
platform SDK, clock, queue, or identity source — or when it adds or changes
tests around such a boundary. That includes a new endpoint that calls a
provider, a migration, a filesystem writer, a background job, and an adapter for
a third-party API.

A change records `Boundary: not applicable — <reason>` when it changes no
production code, no test, and no unowned boundary: docs, copy, styling, build
metadata, a read-only investigation, or a pure rename that moves no behavior.
The reason is one line. Do not require a declaration for a change that plainly
touches none of these, and do not treat "not applicable" as a judgment call
that needs a reviewer debate.

### The declaration

Put this block in the change description or task, next to its acceptance
criteria. Keep it to one line per field, and use the repository's own words for
ports, adapters, and tests. C# is not required: a TypeScript interface, a Go
interface, a Python protocol, or a Rust trait is a port.

```text
Boundary:
Test kinds: <each new or changed test and its kind; why each integration test is a true boundary>
Ports/adapters: <each unowned boundary -> narrow owned port -> adapter; no unowned mocks>
Composition root: <entry point that wires adapters and injected collaborators>
Contract tests: <suite/case that backs each port fake; crash doubles and the failure class each mirrors>
AAA: <how the tests keep one Arrange, one Act, one Assert block>
Guardrail: <architecture test or focused check; "none — <reason>" when no automatable check applies>
```

- **Test kinds** classifies every new or changed test as state-based unit,
  collaboration, contract, or true external-boundary integration. List the
  behavior, not the file count. An integration test is listed only with the real
  boundary it crosses and why that adapter cannot be proved without it. If the
  change adds no tests, say "no new tests — <why>", for example because the
  change is a rename with no behavior difference.
- **Ports/adapters** names each unowned boundary the change reaches, the narrow
  owned port that replaces it, and the adapter that implements it. "Mock the
  HTTP client" is not a port; an unowned SDK imported below its adapter is a
  defect. Omit boundaries the change does not reach instead of listing the whole
  system.
- **Composition root** names the entry point that chooses adapters and injects
  collaborators. Business logic in that entry point is a defect: move the
  decision down into a subject that can be tested without the whole graph.
- **Contract tests** names the shared suite that every fake and crash double
  runs through, or the focused contract case that backs each stub or
  expectation used by a collaboration test. A failure-path double mirrors a
  named failure class, not "an error". Say "none — <reason>" when the change
  uses no test double and reaches no port.
- **AAA** states how the changed tests keep one Arrange block, one Act, and one
  Assert block, with no logic in the arrange or assert phases. "Existing suite
  already AAA" is enough when no test changes.
- **Guardrail** names the architecture test or focused check that fails when an
  integrated test is used for our own correctness, an unowned type is mocked, a
  collaborator is constructed below the composition root, or the read and write
  paths blur. When no automatable check is practical, record why and keep the
  item in review.

Risk decides depth. A single adapter can state all six lines in a few
sentences. A migration, a multi-writer service, or an authentication boundary
needs every line plus a real guardrail.

### Example declaration

A TypeScript storefront service adds a webhook receiver that verifies a
provider signature and writes a delivery row. Its change description carries:

```text
Boundary:
Test kinds: state-based unit for signature validation from provider-format
  fixtures (valid, invalid, stale); collaboration for the receiver-to-pipeline
  call; contract for SignatureVerifier (adapter and fakes) and
  DeliveryWritePort; one thin true external-boundary integration for the real
  database driver: the receiver built by the src/server.ts composition root
  writes through SqliteDeliveryAdapter, because a port double cannot prove the
  production wiring reaches the real database. The provider-format fixture
  check is not an integration test: it stays a unit or contract test because it
  never reaches the provider system.
Ports/adapters: provider signature -> SignatureVerifier -> ProviderSignatureAdapter;
  delivery row -> DeliveryWritePort -> SqliteDeliveryAdapter. The provider SDK is
  imported only by the adapter and is never mocked.
Composition root: src/server.ts constructs ProviderSignatureAdapter,
  SqliteDeliveryAdapter, and the receiver; it contains no request branch.
Contract tests: test/contracts/signature-verifier.ts runs against the adapter and
  StaleSignatureDummy; test/contracts/delivery-write.ts runs against the SQLite
  adapter and MemoryDeliveryWritePort.
AAA: receiver tests arrange one signed payload, act with one call, assert the
  stored row; no assertion inside the fake.
Guardrail: test/architecture/boundaries.test.ts fails if a handler imports the
  provider SDK or if a test imports the SDK outside an adapter test.
```

The same shape works in C# (`ISignatureVerifier`), Go (a `SignatureVerifier`
interface), Python (a protocol), or Rust (a trait). The declaration names the
boundary, not a framework.

### Reviewing a declaration

A reviewer compares the declaration with the diff and records one of:

- **Accept**: every changed test has one of the four kinds; each collaboration
  stub or expectation is backed by a contract case; each true integration test
  names its real boundary; adapters sit behind owned ports; the composition root
  wires them; the tests are AAA; and the named guardrail exists and covers the
  risk.
- **Block**: an integrated test is used to verify our own component's basic
  correctness; an unowned type is mocked or imported below its adapter; a
  collaboration stub or expectation has no contract case and no recorded risk; a
  changed test is not AAA; a service locator, singleton, static mutable state, or
  inheritance-based reuse appears; business logic sits in the composition root;
  or a declared test or guardrail is missing, skipped, or excluded.

Worked example. A pull request declares `SignatureVerifier` over
`ProviderSignatureAdapter` and four kinds of tests. The diff instead builds the
receiver test around a real HTTP server, the real database, and the real
provider SDK, then asserts the stored row. The result depends on several
non-trivial behaviors of our own code, so it is an integrated test, not a
boundary test. The reviewer blocks, names the test, and asks for a microtest of
signature validation, a collaboration test over `SignatureVerifier`, contract
cases for the port, and one thin integration test per real boundary.

A second example: the diff mocks the provider SDK's client and injects the mock
into the receiver to simulate a bad signature. The SDK is a type we do not own;
mocking it couples the test to a third-party implementation. The reviewer blocks
and points at the declared `SignatureVerifier` port and its `StaleSignatureDummy`
contract case. A third example: the composition root validates the signature
before calling the adapter, so the rule lives where only a full graph can test
it. The reviewer asks for the decision to move into the receiver subject.

Verification does not re-review the design. It runs every declared test kind and
any named guardrail command, confirms that each declared contract suite and each
named crash double is present and green, and reports the exact commands and exit
codes. Every declared test kind remains mandatory: for a change that declares
boundary tests, a missing, skipped, or excluded test is a blocking failure, not
a note. Only the checks for declared contract suites, crash doubles, and
guardrails are conditional on the declaration: when the declaration records
"none — <reason>" because the change reaches no port, uses no test double, or
has no automatable check, verification confirms the reason instead of demanding
that check. A declared contract suite, crash double, or guardrail that is
missing, skipped, or excluded still blocks.

## 13. Reference skeleton

A runnable reference skeleton for both stacks lives in
`docs/examples/boundary-skeleton/` ([README](examples/boundary-skeleton/README.md)).
The C# fixture and the TypeScript fixture each contain a narrow port, a pure
state-based subject, an application class that receives its collaborator from a
composition root, a file adapter wrapped in the port and tested at its real
boundary, a shared contract suite, and an architecture guard with negative
probes for unowned-type doubles and static mutable state. Both fixtures run
their own build, typecheck, test, and 100% coverage commands; they are not part
of the product solution or its coverage denominator.

The fixtures follow section 2.4 literally: the shared contract suite is
classified as Contract in both stacks, including the run against the real file
adapter, and the composition-root test is the single true external-boundary
integration for the slice.

## Primary sources

The boundary-testing and Dependency Inversion Principle vocabulary in this
playbook follows J.B. Rainsberger's series on
[The Code Whisperer](https://blog.thecodewhisperer.com/). The primary-source
links are collected at the end of [TESTING.md](TESTING.md).
