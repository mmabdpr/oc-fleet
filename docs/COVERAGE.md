# Coverage

Audience: oc-fleet contributors and maintainers of its CI. This guide explains
the 100% coverage gates for the .NET assemblies and the OpenCode plugin, how to
run them locally, and the limited generated-code and test-support exclusions.

Coverage is enforced at 100% in CI for both the .NET assemblies and the plugin.
The CI workflow runs both gates on every pull request and on every push to
`dev`.

## .NET core coverage

### Command

CI builds the solution first, then runs the test project without building and
collects coverage through the runtime `XPlat Code Coverage` data collector:

```sh
dotnet restore OcFleet.slnx --locked-mode
dotnet restore apps/board-prototype/BoardPrototype.slnx --locked-mode
dotnet build OcFleet.slnx -c Release --no-restore
dotnet build apps/board-prototype/BoardPrototype.slnx -c Release --no-restore
rm -rf artifacts/coverage
dotnet test tests/OcFleet.Tests/OcFleet.Tests.csproj -c Release --no-build \
  --collect:"XPlat Code Coverage" \
  --settings tests/OcFleet.Tests/coverlet.runsettings \
  --results-directory artifacts/coverage
dotnet test apps/board-prototype/BoardPrototype.Tests/BoardPrototype.Tests.csproj -c Release --no-build \
  --collect:"XPlat Code Coverage" \
  --settings apps/board-prototype/coverlet.runsettings \
  --results-directory artifacts/coverage
dotnet test tests/OcFleet.VmRunner.Tests/OcFleet.VmRunner.Tests.csproj -c Release --no-build \
  --collect:"XPlat Code Coverage" \
  --settings tests/OcFleet.VmRunner.Tests/coverlet.runsettings \
  --results-directory artifacts/coverage
bash scripts/oc-fleet-vm.sh coverage artifacts/coverage
```

The separate Release solution builds validate warnings and compilation; each
test run uses `--no-build`, so tests cannot silently rebuild different
assemblies. `coverlet.collector` writes one Cobertura XML file per test run
under `artifacts/coverage/<run-id>/coverage.cobertura.xml`. The three .NET test
suites pass runsettings files: the core suite uses
`tests/OcFleet.Tests/coverlet.runsettings` to measure the core engine
assemblies while excluding the VM runner and core test assemblies, the VM
runner suite uses `tests/OcFleet.VmRunner.Tests/coverlet.runsettings` to
measure only `OcFleet.VmRunner`, and the board app suite uses
`apps/board-prototype/coverlet.runsettings` to measure the app assemblies and
exclude only the app test assembly.

On ubuntu CI, the C# `OcFleet.VmRunner` tool's `coverage` command is the
authoritative gate. It recursively reads every `*.cobertura.xml` under the
results directory and fails when no report exists, when the reports parse to no
packages or classes, when any expected assembly (`OcFleet.VmRunner`,
`OcFleet.Core`, `OcFleet.Diagnostics`, `fleetctl`, `fleetd`, `oc-fleet-engine`,
`BoardPrototype.Core`, `BoardPrototype`, or `BoardFixture`) is absent from the
reports, or when any included package, class, or method is below 100% line or
branch coverage. The expected assembly set is defined explicitly in the
checker, so a collector that omits an assembly fails the gate instead of
producing a partial 100% report. A method with at least one `<line>` must also
have a hit on every line, so rounding cannot hide an uncovered method. Failure
output lists each failing package, class, or method with its uncovered lines or
branches.

### Results

Verified with the collector and checker commands above. Every hand-written
file in the nine assemblies is at 100% line, branch, and method coverage.

| Assembly | Line | Branch | Method |
| --- | --- | --- | --- |
| `OcFleet.VmRunner` | 100% | 100% | 100% |
| `OcFleet.Core` | 100% | 100% | 100% |
| `OcFleet.Diagnostics` | 100% | 100% | 100% |
| `fleetctl` | 100% | 100% | 100% |
| `fleetd` | 100% | 100% | 100% |
| `oc-fleet-engine` | 100% | 100% | 100% |
| `BoardPrototype.Core` | 100% | 100% | 100% |
| `BoardPrototype` | 100% | 100% | 100% |
| `BoardFixture` | 100% | 100% | 100% |
| Total | 100% | 100% | 100% |

### Generated-code exclusions

The checker ignores exactly two documented generated-code families:

- files inside a directory segment named `CompiledModels` — EF Core
  compiled-model output. This is a segment match, not a substring match, so a
  hand-written file such as `src/MyCompiledModels/Foo.cs` is still counted;
- files whose path contains `/obj/` or starts with `obj/` — source-generator
  output, including generated regex types.

Ignored generated files are removed from the per-package and total
denominators. There are no coverage attributes or other coverage exclusions on
hand-written code anywhere in the repository: the Avalonia native host's launch
composition is exercised through owned seams and headless state and
collaboration tests, so `AvaloniaBoardHost.Run`, `AvaloniaHostLauncher`, and
`BoardApplication` are counted in the measured coverage denominator like every
other hand-written member. The board app's measured Core, fixture,
view-adapter, controller, host-adapter, and native-host composition logic is
included and must reach 100%. There are no ignore pragmas, per-file thresholds,
or lower per-assembly thresholds. A threshold or exclusion cannot hide
hand-written code: every remaining line and branch is measured and must reach
100%.

The Avalonia launch seams are covered without opening a native window on the
host. `AvaloniaBoardHost.Run` takes an owned `DesktopStarter` delegate;
`AvaloniaHostLauncher` injects that delegate through its `Start` property and
its parameterless constructor passes the framework
`StartWithClassicDesktopLifetime` method group, whose declaring type, name,
parameters, and null target are checked by a contract test without invoking
it. `BoardApplicationFactory.Create` is passed as a method group to
`AppBuilder.Configure`. Headless state tests in the existing Avalonia headless
session exercise theme initialization, desktop-lifetime window assignment, null
lifetime completion, and the factory result; collaboration tests use a
recording starter to observe the builder, arguments, null lifetime callback,
and returned exit code. The real launch still runs only in the selected VM:
run `bash scripts/oc-fleet-vm.sh check` and then
`bash scripts/oc-fleet-vm.sh run --suite board` for the boundary launch check,
measurement, and packaged smoke launch. Headless tests do not replace that VM
launch check.

### Negative proof

The checker's Arrange-Act-Assert fixtures prove the gate fails closed:

```sh
dotnet test tests/OcFleet.VmRunner.Tests/OcFleet.VmRunner.Tests.csproj -c Release --filter "FullyQualifiedName~CoverageTests"
```

They cover a below-100 line rate, a below-100 branch rate, a method with an
unhit line, an empty report with no packages, an ignored generated
`CompiledModels` class, a hand-written path containing `CompiledModels` in its
directory name, a report missing one of the nine expected assemblies, a report
missing an app assembly, and a missing report. CI runs the VmRunner test project
next to the coverage gate, so a checker regression cannot silently weaken the
gate.

### Local debugging

The `coverlet.msbuild` path remains available for local debugging of the core
test suite only:

```sh
dotnet test tests/OcFleet.Tests/OcFleet.Tests.csproj -p:CollectCoverage=true
```

It writes `artifacts/coverage/dotnet/coverage.cobertura.xml` and uses the
default `Threshold=0`; it is not the CI gate and contains only the core
assemblies. To run the repository checker, combine it with the board app
coverage reports as shown in the command above. The checker can read such a
combined directory directly:

```sh
bash scripts/oc-fleet-vm.sh coverage artifacts/coverage
```

## Plugin coverage

The complete plugin coverage gate includes the real UI suites, so run it
through the selected assigned-VM gate from the repository root:

```sh
bash scripts/oc-fleet-vm.sh run --suite coverage
```

The runner installs dependencies in the guest, starts the root-owned isolation
channel, executes `npm run test:coverage`, copies the coverage report to the
run's evidence directory under `artifacts/ui-vm/<run-id>/`, and removes the
guest. Generic hosted CI jobs run the headless subset through
`npm run test:coverage:headless`, which uses the same product coverage roots
and 100% merge check without launching real UI suites. Running
`npm run test:coverage` directly on the host is refused by the UI execution
guard.

The plugin gate runs the Vitest V8 report for the JSX/TUI surfaces and the c8
report for the `node:test` suite, then merges them in
`plugin/scripts/coverage-merge.mjs`. Both runners are restricted to the
hand-written product roots `plugin/src` and `plugin/gui` with explicit include
patterns, so the merged report has a complete, closed product source boundary
rather than admitting whichever tooling or test-support files a runner happened
to load. The merge fails when a product source file is absent from both
authoritative reports and when any file outside the two product roots leaks
into the merged report. Each file is taken from the runner that exercised it;
ties fall back to c8 because it carries the complete `src/**/*.ts(x)`
denominator. Harness and isolation tooling under `plugin/test/e2e/harness` has
separate complete boundaries in `npm run test:harness:coverage` and
`npm run test:guard:coverage`, each enforced at 100% on all four metrics.

The one product file excluded from the merged denominator is the deterministic
emitted copy `plugin/gui/settings.generated.js`. Its TypeScript source
`plugin/src/psychoscript-settings.ts` and the shared Settings modules it binds
remain in the 100% boundary; `npm run build:gui` verifies the checked-in copy
matches the generator byte-for-byte without rewriting it, and the packaged
module tests exercise the emitted CommonJS file. The merge excludes only that
exact path from the denominator; every other module under `plugin/src` and
`plugin/gui` is counted.

### Test-support coverage boundary

The merged 100% gate measures hand-written product code only. The following
hand-written test-support sources under `plugin/test` are intentionally outside
the merged product denominator and have no metric coverage threshold:

- `plugin/test/e2e/fixtures/socket-peer.ts`
- `plugin/test/contracts/*.ts`
- `plugin/test/setup.ts`
- `plugin/test/support/*.ts`

These modules are test-only fixtures, contract suites, shared helpers and test
doubles, and the Vitest DOM setup hook. They are not shipped in the plugin
package (its `files` list publishes `src`, `dist`, `gui`, and
`boundary-manifest.json`), and they are not part of the product boundary that
`plugin/scripts/coverage-merge.mjs` declares. Keeping them out of the merged
denominator makes that product boundary complete and closed: a test-support
module cannot enter the merged report and be mistaken for product code, and
the merge rejects it if it leaks into either runner's report. Their behavior
remains exercised by the host-safe `npm test` suite and the headless Vitest
suites, and the real UI suites and their assertions still execute inside the
disposable VM gate described above; typecheck, lint, and format checks still
apply to them. Before the product roots were declared explicitly, the merged
report counted whatever test-support modules a runner happened to load, so
test-support metric accounting depended on runner discovery and could change
when suites changed. This exclusion is intentional and documented rather than
a coverage gap: the 100% guarantee applies to the declared hand-written
product roots, the harness modules, and the isolation tooling, not to these
test-support sources.

Within the declared product boundary, the merged all-source report is enforced
at 100% statements, branches, functions, and lines. The check compares covered
counts to totals rather than rounded percentages, so a value that displays as
100% still fails when even one statement, branch, function, or line is
uncovered. Every included file and the total must reach 100%; otherwise the
coverage gate exits nonzero. The threshold logic has Arrange-Act-Assert
regression tests in `plugin/test/coverage-merge.test.ts`: a below-100 report
fails, an at-100 report passes, and a missing-file report fails.

A module is treated as declaration-only only when both conditions hold:

- the merged report contains c8's synthetic all-source entry, meaning neither
  runner executed the module; and
- the TypeScript emitter produces no runtime statements for the module, so it
  contains only interfaces, type aliases, `declare` declarations, and type-only
  imports/exports.

Declaration-only modules are printed as omitted, with the reason `no executable
statements emitted`, and are removed from the merged denominator. They are
reported as omitted, never as covered: they contribute no statements, branches,
functions, or lines to the totals. A module that emits even one runtime
statement stays in the denominator and must be covered. Within the merged
product report, this is the only omission, it is limited to modules with no
executable code, and it is not a per-file ignore pragma or a reduction of
hand-written runtime coverage.
