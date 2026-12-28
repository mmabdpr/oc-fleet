# Boundary-testing and DIP reference skeleton

Audience: developers adopting boundary testing and dependency inversion in a
new system, or checking the playbook's recommendations against runnable code.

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
- `Money` / `convertToBase` is a pure calculation with no collaborators. Both
  stacks round to two decimals with midpoints away from zero
  (`MidpointRounding.AwayFromZero` in C#, sign plus `Math.round` on the absolute
  value in TypeScript). The policy is explicit because C# defaults to banker's
  rounding and `Math.round` alone rounds negative midpoints up.

## Test kinds

Every test is exactly one boundary kind, and every test is arranged, acted, and
asserted in that order.

| Kind | Fixture example |
| --- | --- |
| State-based unit / microtest | `MoneyTests` / `money.test.ts` (canonical AAA example), and the guard tests |
| Collaboration | `PriceConverterTests` uses an owned recording double and asserts the message sent and the result; `price-converter.test.ts` does the same |
| Contract | `ExchangeRateSourceContract` / the `exchange rate source contract` suites run the same semantic cases against the fake and the file adapter. Both runs are contract tests: they pin the semantics every implementation of the port must honor. |
| True external-boundary integration | `CompositionRootTests` / `composition-root.test.ts` only. Each test writes a real rates file and asserts through the production adapter the composition root wired. The stated reason: the composition root plus the production file adapter against the real filesystem and JSON format, a boundary the port double cannot exercise. |

The file adapter participates in the contract suite as one implementation of the
port. That run stays a contract test. It proves the adapter honors the port's
semantics; it does not prove that the composition root wires the adapter, which
is the one true external-boundary case.

The fake and the recording double implement our port, never a third-party type.
That is what keeps them inside the contract and inside the guard.

## C#

```sh
cd docs/examples/boundary-skeleton/csharp
dotnet test BoundarySkeleton.Tests/BoundarySkeleton.Tests.csproj
```

The full gate over the reference production assembly, including the 100%
line/branch/method threshold:

```sh
dotnet test BoundarySkeleton.Tests/BoundarySkeleton.Tests.csproj \
  -p:CollectCoverage=true \
  -p:Threshold=100 \
  -p:ThresholdType=line%2Cbranch%2Cmethod \
  -p:ThresholdStat=total
```

`Directory.Build.props` in the fixture sets the repository's C# stack (net11.0,
C# 15, nullable enabled, warnings as errors) without importing the repository's
build props. The package lock files pin the test toolchain.

The architecture guard is `ArchitectureGuardrail` in the test project. It reads
type metadata:

- `UnownedMockViolations` reports a test double for any interface outside the
  owned-port catalog. `FakeExchangeRateSource` passes; `UnownedTypeDouble`
  (which implements `ICloneable`) is rejected.
- `StaticMutableViolations` reports a mutable static field or a static setter.
  The reference production assembly has none; `SingletonProbe` and
  `StaticStateProbe` are rejected.

The guard skips compiler-generated backing fields and the coverage tracker that
coverlet injects: a type named `<assembly>_<guid>` in the
`Coverlet.Core.Instrumentation.Tracker` namespace, so a coverage run does not
turn tool instrumentation into a false violation.

`UnownedTypeDouble`, `SingletonProbe`, and `StaticStateProbe` are deliberate
negative controls. They are inputs to the guard tests only and are never part of
the reference wiring, so the passing path stays clean. To see the real guard
fail, add `public static int Calls;` to `PriceConverter` and rerun
`dotnet test`: `ReferenceProductionTypesHaveNoStaticMutableState` fails. Remove
it afterward. The probe tests will keep rejecting the same shapes.

Add each new port to the `OwnedPorts` catalog and each new double to
`ReferenceDoubles`. Limitation: the unowned-double guard inspects only the
doubles listed in `ReferenceDoubles`, so a double added to another test file is
not scanned until it is registered there. Keep the list current in review; the
static-mutable scan reads every type in the production assembly and needs no
registration. The guard reads metadata only; method bodies, reflection, and
service locators remain review concerns.

## TypeScript

```sh
cd docs/examples/boundary-skeleton/typescript
npm ci
npm run check
```

`npm run check` runs `tsc --noEmit`, strict ESLint with `--no-inline-config
--max-warnings 0`, Prettier's format check, and the Node test runner with 100%
line, function, and branch thresholds. The ESLint and Prettier configuration is
standalone to this fixture: TypeScript files use the strict type-aware profile
with Node globals, and `eslint.config.js` is type-checked with the same
security and unicorn rules. Tests import `.ts` files directly through Node's
type stripping, so there is no build output and no bundler.

Both guard readers strip line comments, block comments, and string literals
before scanning, so prose that mentions `implements` or `static` is never
mistaken for a declaration.

The architecture guard is `src/architecture.ts`:

- `unownedMockViolations` reads the whole `implements` clause of each class in a
  source file, splits it on commas, and rejects any name outside the owned-port
  list regardless of its position. `test/fakes.ts` passes; a probe that
  implements `EventEmitter`, and a two-interface probe that lists an owned port
  first, are both rejected. Limitation: the clause ends at the first `{`, so an
  object type literal inside a type argument would truncate the scan; keep type
  arguments to named types.
- `staticMutableViolations` rejects a non-readonly static field or static
  accessor. It accepts `static readonly` and `readonly static` in either order
  and treats `static #instance` as a field. The reference production sources
  pass; probes with `static instance`, a private static field, or a static
  getter are rejected.

`test/architecture.test.ts` runs the guard against the reference sources and the
deliberate probe strings. To see the real guard fail, add
`static instance: PriceConverter | null = null` to `src/price-converter.ts` and
rerun `npm test`: "accepts the reference production sources" fails. Remove it
afterward. The probe cases will keep rejecting the same shapes.

The source-text guard is deliberately shallow, matching the playbook's
TypeScript guidance: it catches a static member or an `implements` declaration,
but not a dependency hidden behind a barrel file or a dynamic mock helper. Its
comment and string stripping is lexical, not a TypeScript parse. In a larger
system, add the same classification to ESLint `no-restricted-syntax` or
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
7. Keep the guard in the project's normal test command. coverlet does not
   instrument the test assembly by default, so the C# guard sits outside the
   measured denominator unless `IncludeTestAssembly=true`; the TypeScript guard
   lives in `src/`, so it is measured. Do not exclude the application source to
   reach the threshold.
