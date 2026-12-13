# .NET contract suites

These files hold the reusable contract suites for the shared board ports. They
are ordinary xUnit test classes under the test project, so the SDK glob includes
them automatically and `dotnet test` runs them in CI. The plugin equivalents
live in `plugin/test/contracts`.

## The abstract-suite pattern

Each port has an abstract base class with `[Fact]` methods that state the
semantic behavior clients rely on. A concrete subclass supplies the factory for
one implementation. xUnit runs the inherited facts once per concrete subclass,
so every implementation passes through the exact same assertions.

| Port | Production adapters | Fakes and doubles | Contract suite |
| --- | --- | --- | --- |
| `IBoardStore` | `SqliteBoardStore`, `FleetDbContextFactory` | none in this directory | `BoardStoreContract.cs` |
| `IBoardStoreFactory` | `SqliteBoardStoreFactory` | `RecordingBoardStoreFactory` spy (contract subject); `CrashBoardStoreFactory` double | `BoardStoreFactoryContract.cs` |
| `IBoardProbe` | `SqliteBoardProbe` | `MemoryBoardProbe` | `BoardProbeContract.cs` |
| `IBoardSource` | `SqliteBoardSource` | `RecordingBoardSource` spy (contract subject); `CrashBoardSource` double | `BoardSourceContract.cs` |

The concrete suites arrange the same state in the way their implementation can
observe it: the SQLite suites create real database files in a temporary root;
the in-memory probe suite records the missing, empty, corrupt, or initialized
state explicitly. The shared probe facts assert both the boolean probe result
and the observed arranged state, so the memory arrangements cannot become
no-ops. The contract assertions do not change between implementations.

The spies are contract subjects, not collaboration helpers: no collaboration
test consumes them yet. Running them through the shared suite proves that
delegating to a real adapter preserves the port contract.

The real SQLite suites are thin true external-boundary checks. They prove the
adapter and our understanding of SQLite; the port semantics they assert are the
same ones the fakes run.

## Crash-test doubles

A crash-test double raises the errors the real supplier can raise. It is not a
working fake with one method overridden: each double exists only for a failure
path, and the set covers the contract collectively.

| Double | Failure response | Contract case it mirrors |
| --- | --- | --- |
| `CrashBoardSource` | `FleetException` with code `not_initialized` | `BoardSourceContract.RejectsAMissingBoard` |
| `CrashBoardStoreFactory` | `IOException` when storage cannot be created | `BoardStoreFactoryContract.CreateRaisesTheStorageFailureWhenTheRootIsBlocked` |

The crash doubles have their own contract tests asserting the same failure
class or code the real adapter produces. A collaboration test may therefore
use them without contradicting the supplier.

## Collaboration/contract correspondence

Collaboration tests and contract tests check each other:

- A **stub** in a collaboration test is a claim about a contract **result**.
  When a collaboration test stubs a probe to report no board, the probe contract
  states that result for a missing board.
- An **expectation** in a collaboration test is a claim about a contract
  **action**. When a collaboration test expects a source to be opened, the
  source contract describes what happens when `Open` receives an initialized
  root.

If a stub or expectation has no matching contract case, the assumption is
unverified: write the case or record the risk. Do not let doubles drift.

## What runs in CI

The .NET CI job runs `dotnet restore OcFleet.slnx --locked-mode`,
`dotnet format OcFleet.slnx --verify-no-changes --no-restore`,
`dotnet build OcFleet.slnx -c Release --no-restore`, an architecture-guardrail
`dotnet test` filtered to
`FullyQualifiedName~OcFleet.Tests.ArchitectureTests`, the full coverage run
`dotnet test tests/OcFleet.Tests/OcFleet.Tests.csproj -c Release --no-build
--collect:"XPlat Code Coverage" --results-directory artifacts/coverage`, and
`python3 scripts/check_dotnet_coverage.py artifacts/coverage`.

The test project includes `tests/OcFleet.Tests/**/*.cs` by default, so these
suites run with the full coverage run above. The architecture filter does not
match `OcFleet.Tests.Contracts`, so the contract suites are not part of the
architecture-guardrail step. They exercise production code that already has
100% line, branch, and method coverage, so they raise behavior coverage without
changing the metric floor.

## Known gaps

- The private fakes in `BoardStoreTests.cs` (`RecordingProbe`, `CountingSource`)
  cannot be reused here without changing that existing test file. They are
  private collaboration fixtures, not shared contract subjects. The shared
  contract subjects in this directory are `MemoryBoardProbe`,
  `RecordingBoardSource`, and `RecordingBoardStoreFactory`; new collaboration
  tests should use those.
- There is no faithful in-memory `IBoardStore`. `IBoardStore.Create` returns the
  concrete EF Core `FleetDbContext`, and the shared contract also asserts the
  file-backed `FleetRoot.HasBoard` state. A fake would have to replace EF Core
  or the store port itself, which is a product change outside this directory.
  The store contract therefore runs against both production adapters
  (`SqliteBoardStore` and `FleetDbContextFactory`).
- `SqliteBoardStore` rejects a missing board in its constructor while
  `FleetDbContextFactory` does not. That difference is construction behavior,
  not `IBoardStore` behavior, so the shared suite does not assert it; the
  adapter-specific test keeps it visible.
