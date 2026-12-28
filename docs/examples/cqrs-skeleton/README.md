# CQRS reference skeleton

Audience: developers adopting read/write separation in a new system, or checking
the CQRS playbook's recommendations against runnable code.

A small, self-contained skeleton for the design in
[`docs/CQRS-PLAYBOOK.md`](../../CQRS-PLAYBOOK.md). Copy the stack you need into
a new system; nothing here references an oc-fleet project, NuGet package, or
runtime.

The skeleton is deliberately a fixture, not a library:

- It is not part of `OcFleet.slnx`, so it does not change the product build or
  the product coverage denominator.
- Each stack owns its build, typecheck, test, and coverage command.
- The guard tests contain negative probes, so a weakened guard fails before a
  real query-to-write dependency slips through.

## What is here

| Path | Contents |
| --- | --- |
| `csharp/` | .NET 11 / C# 15 fixture: read model, write command, narrow read and write ports, handlers, an in-memory adapter, a composition root, and a reflection-based architecture guard |
| `typescript/` | TypeScript fixture: the same slice, a composition root, and a source-import architecture guard |

The domain is intentionally trivial: place an order and list order summaries.

- `PlaceOrderHandler` depends on `IOrderWriteStore` / `OrderWriteStore` and
  mutates through it. It has no read method.
- `ListOrdersHandler` depends on `IOrderReadStore` / `OrderReadStore` and returns
  the `OrderSummary` read model. It has no write method.
- `InMemoryOrderStore` implements both narrow ports, but the composition root
  passes only the half each handler needs.
- `CompositionRoot.Create()` / `compose()` is the only place that constructs the
  store and handlers.

## C#

```sh
cd docs/examples/cqrs-skeleton/csharp
dotnet test CqrsSkeleton.Tests/CqrsSkeleton.Tests.csproj
```

The full gate, including the 100% line/branch/method threshold:

```sh
dotnet test CqrsSkeleton.Tests/CqrsSkeleton.Tests.csproj \
  -p:CollectCoverage=true \
  -p:Threshold=100 \
  -p:ThresholdType=line%2Cbranch%2Cmethod \
  -p:ThresholdStat=total
```

`Directory.Build.props` in the fixture sets the .NET 11 / C# 15 stack (net11.0,
C# 15, nullable enabled, warnings as errors) without importing the
repository's build props. The package lock files pin the test toolchain.

The architecture guard is `ArchitectureGuardrail` in the test project. It reads
the constructor dependency graph with reflection:

- Every query handler dependency must be in the read-port catalog.
- Every command handler must depend on a write port and may use only write
  ports.

`QueryHandlerDependingOnWriteStore` and `CommandHandlerWithoutWriteStore` are
deliberate negative controls. `QueryHandlerThatDependsOnWritePortIsRejected`
proves the guard reports the first one; if the guard is weakened, the test
fails. To see the real guard fail, change `ListOrdersHandler` in
`CqrsSkeleton/Handlers.cs` to take an `IOrderWriteStore` and rerun the test: the
`ReferenceQueryHandlerDependsOnlyOnReadPort` case fails.

Add each new port to the `ReadPorts` or `WritePorts` catalog. The guard does not
guess an unknown type's side. It sees constructor wiring only; method bodies,
reflection, and service locators remain review concerns.

## TypeScript

```sh
cd docs/examples/cqrs-skeleton/typescript
npm ci
npm run check
```

The package pins its ESLint, Prettier, and TypeScript toolchain so the fixture
runs the same strict type-aware lint, style, and formatting checks on its own.
`npm run check` runs the strict ESLint gate (`--no-inline-config` and
`--max-warnings 0`), the Prettier check, `tsc --noEmit`, and the Node test
runner with 100% line, function, and branch thresholds. Tests import `.ts`
files directly through Node's type stripping, so there is no build output and
no bundler.

The architecture guard is `src/architecture.ts`. It extracts static imports from
a handler source file and classifies module specifiers:

- A query handler source file may import only read-side modules.
- A command handler source file must import at least one write-side module and
  no read-side module.

`test/architecture.test.ts` runs the guard against the real
`src/query-handler.ts` and `src/command-handler.ts`, and against a deliberate
query-to-write snippet. To see the real guard fail, add
`import type { OrderWriteStore } from "./ports/write.ts"` to
`src/query-handler.ts` and rerun `npm test`: the "accepts the reference query
handler" case fails.

The source-import guard is deliberately shallow, matching the playbook's
TypeScript guidance: it catches a handler that reaches across the read/write
module boundary, but not a dependency passed through a shared barrel file. In a
larger system, add the same classification to ESLint `no-restricted-imports` or
a boundary manifest, as the plugin does.

## Test classification

Every test is exactly one boundary kind:

- **State-based unit / microtest** — the architecture guard rules and their
  negative controls.
- **Collaboration** — each handler test uses an owned fake port and asserts the
  one message or read model that crosses the boundary. The composition-root test
  is a collaboration test: it asserts that the root supplies both handlers with
  the same owned adapter.
- **Contract** — not present because the fixture has one adapter per port. Add a
  contract suite when a second implementation can be handed to clients.
- **True external-boundary integration** — not present because the in-memory
  adapter is owned code and there is no third-party or system boundary.

## Adapting the skeleton

1. Rename the domain types and ports. Keep read and write ports separate even
   when one adapter implements both.
2. Keep the handler constructors to the narrow half each side needs.
3. Wire the concrete adapter only in the composition root.
4. Update the architecture guard's port catalog and the module classification
   lists.
5. Keep the negative probes. They are the evidence that the guard still works.
6. Decide whether a separate read store is justified with the checklist in the
   playbook; the default remains an in-process projection.
7. Put the guard in the project's normal test command and keep it at 100%
   coverage. Do not exclude the handler or guard source to reach the threshold.
