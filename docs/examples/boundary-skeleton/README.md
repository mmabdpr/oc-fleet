# Boundary-testing and DIP reference skeleton

A small, self-contained skeleton for the design in
[`docs/BOUNDARY-PLAYBOOK.md`](../../BOUNDARY-PLAYBOOK.md). Copy the stack you
need into a new system; nothing here references an oc-fleet project, package, or
runtime.

The skeleton is deliberately a fixture, not a library:

- It is not part of `OcFleet.slnx`, so it does not change the product build or
  the product coverage denominator.
- Each stack owns its build, typecheck, test, and coverage command.
- The architecture guard contains negative probes, so a weakened guard fails
  before a real unowned-type double or singleton slips through.

## What is here

| Path | Contents |
| --- | --- |
| `csharp/` | .NET 11 / C# 15 fixture: a narrow port, a pure calculation, an application class over the port, a file adapter, a composition root, state-based/collaboration/contract tests, and a reflection-based architecture guard |
| `typescript/` | TypeScript fixture: the same slice, the same test kinds, a composition root, and a source-import architecture guard |

The domain is intentionally trivial: convert an amount to the base currency
using an exchange rate.

- `IExchangeRateSource` / `ExchangeRateSource` is the narrow port. It exposes one
  method and no implementation detail.
- `PriceConverter` depends on the port and receives its collaborator from the
  composition root. It never constructs an adapter.
- `FileExchangeRateSource` is the adapter over the real filesystem boundary.
  File access, JSON parsing, and error translation stay inside it.
- `CompositionRoot.Create()` / `compose()` is the only place that chooses the
  file adapter.
- `Money` / `convertToBase` is a pure calculation with no collaborators.

## Test kinds

Every test is exactly one boundary kind, and every test is arranged, acted, and
asserted in that order.

| Kind | Fixture example |
| --- | --- |
| State-based unit / microtest | `MoneyTests` / `money.test.ts` (canonical AAA example), and the guard tests |
| Collaboration | `PriceConverterTests` uses an owned recording double and asserts the message sent and the result; `price-converter.test.ts` does the same |
| Contract | `ExchangeRateSourceContract` / the `exchange rate source contract` suites run the same semantic cases against the fake and the file adapter |
| True external-boundary integration | `CompositionRootTests` and `FileExchangeRateSourceContract` / their TypeScript equivalents. Each writes a real rates file and reads it through the production adapter. The stated reason: proving the adapter and the composition root against the filesystem and JSON format, a boundary the port double cannot exercise. |

The fake and the recording double implement our port, never a third-party type.
That is what keeps them inside the contract and inside the guard.

## C#

```sh
cd docs/examples/boundary-skeleton/csharp
dotnet test BoundarySkeleton.Tests/BoundarySkeleton.Tests.csproj
```

The full gate, including the 100% line/branch/method threshold:

```sh
dotnet test BoundarySkeleton.Tests/BoundarySkeleton.Tests.csproj \
  -p:CollectCoverage=true \
  -p:Threshold=100 \
  -p:ThresholdType=line%2Cbranch%2Cmethod \
  -p:ThresholdStat=total
```

`Directory.Build.props` in the fixture sets the fleet C# stack (net11.0, C# 15,
nullable enabled, warnings as errors) without importing the repository's build
props. The package lock files pin the test toolchain.

The architecture guard is `ArchitectureGuardrail` in the test project. It reads
type metadata:

- `UnownedMockViolations` reports a test double for any interface outside the
  owned-port catalog. `FakeExchangeRateSource` passes; `UnownedTypeDouble`
  (which implements `ICloneable`) is rejected.
- `StaticMutableViolations` reports a mutable static field or a static setter.
  The reference production assembly has none; `SingletonProbe` and
  `StaticStateProbe` are rejected.

The guard skips compiler-generated backing fields and the unnamespaced
`<assembly>_<guid>` type that the coverage tool injects, so the coverage command
does not turn tool instrumentation into a false violation.

`UnownedTypeDouble`, `SingletonProbe`, and `StaticStateProbe` are deliberate
negative controls. They are inputs to the guard tests only and are never part of
the reference wiring, so the passing path stays clean. To see the real guard
fail, add `public static int Calls;` to `PriceConverter` and rerun
`dotnet test`: `ReferenceProductionTypesHaveNoStaticMutableState` fails. Remove
it afterward. The probe tests will keep rejecting the same shapes.

Add each new port to the `OwnedPorts` catalog and each new double to
`ReferenceDoubles`. The guard reads metadata only; method bodies, reflection, and
service locators remain review concerns.

## TypeScript

```sh
cd docs/examples/boundary-skeleton/typescript
npm install
npm run check
```

`npm run check` runs `tsc --noEmit` and the Node test runner with 100% line,
function, and branch thresholds. Tests import `.ts` files directly through
Node's type stripping, so there is no build output and no bundler.

The architecture guard is `src/architecture.ts`:

- `unownedMockViolations` extracts `implements <Name>` declarations from a
  source file and rejects any name outside the owned-port list. `test/fakes.ts`
  passes; a probe that implements `EventEmitter` is rejected.
- `staticMutableViolations` rejects a non-readonly static field or static
  accessor. The reference production sources pass; a probe with
  `static instance` or a static getter is rejected.

`test/architecture.test.ts` runs the guard against the reference sources and the
deliberate probe strings. To see the real guard fail, add
`static instance: PriceConverter | null = null` to `src/price-converter.ts` and
rerun `npm test`: "accepts the reference production sources" fails. Remove it
afterward. The probe cases will keep rejecting the same shapes.

The source-text guard is deliberately shallow, matching the playbook's
TypeScript guidance: it catches a static member or an `implements` declaration,
but not a dependency hidden behind a barrel file or a dynamic mock helper. In a
larger system, add the same classification to ESLint `no-restricted-syntax` or
`no-restricted-imports`.

## Adapting the skeleton

1. Rename the domain types and the port. Keep the port to the behavior clients
   actually need.
2. Keep the application class depending on the port only; construct the adapter
   in the composition root.
3. Give the adapter one contract suite shared with its fake, plus one thin
   true-boundary integration case when it touches a real external system.
4. Run the contract suite against every implementation clients can receive.
5. Keep the negative probes. They are the evidence that the guard still works.
6. Update the owned-port catalog and the reference-double list when the wiring
   changes.
7. Keep the guard in the project's normal test command and keep it at 100%
   coverage. Do not exclude the guard or the application source to reach the
   threshold.
