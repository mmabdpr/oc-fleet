# Coverage

Audience: oc-fleet contributors and maintainers of its CI. This guide explains
the 100% coverage gates for the .NET assemblies and the OpenCode plugin, how to
run them locally, and the limited generated-code exclusions.

Coverage is enforced at 100% in CI for both the .NET assemblies and the plugin.
The CI workflow runs both gates on every pull request and on every push to
`dev`.

## .NET core coverage

### Command

CI builds the solution first, then runs the test project without building and
collects coverage through the runtime `XPlat Code Coverage` data collector:

```sh
dotnet restore --locked-mode
dotnet build OcFleet.slnx -c Release --no-restore
dotnet test tests/OcFleet.Tests/OcFleet.Tests.csproj -c Release --no-build \
  --collect:"XPlat Code Coverage" \
  --results-directory artifacts/coverage
python3 scripts/check_dotnet_coverage.py artifacts/coverage
```

The separate Release solution build validates warnings, formatting, and
compilation; the test run uses `--no-build`, so tests cannot silently rebuild
different assemblies. `coverlet.collector` writes one Cobertura XML file per
test run under `artifacts/coverage/<run-id>/coverage.cobertura.xml`.

On ubuntu CI, `scripts/check_dotnet_coverage.py` is the authoritative gate. It
recursively reads every `*.cobertura.xml` under the results directory and fails
when no report exists, when the reports parse to no packages or classes, when
any expected assembly (`OcFleet.Core`, `fleetctl`, `fleetd`, or
`oc-fleet-engine`) is absent from the reports, or when any included package,
class, or method is below 100% line or branch coverage. The expected assembly
set is defined explicitly in the checker, so a collector that omits an assembly
fails the gate instead of producing a partial 100% report. A method with at
least one `<line>` must also have a hit on every line, so rounding cannot hide
an uncovered method. Failure output lists each failing package, class, or
method with its uncovered lines or branches.

### Results

Verified with the collector and checker command above. Every hand-written file
in the four assemblies is at 100% line, branch, and method coverage.

| Assembly | Line | Branch | Method |
| --- | --- | --- | --- |
| `OcFleet.Core` | 100% | 100% | 100% |
| `fleetctl` | 100% | 100% | 100% |
| `fleetd` | 100% | 100% | 100% |
| `oc-fleet-engine` | 100% | 100% | 100% |
| Total | 100% | 100% | 100% |

### Generated-code exclusions

The checker ignores exactly two documented generated-code families:

- files inside a directory segment named `CompiledModels` — EF Core
  compiled-model output. This is a segment match, not a substring match, so a
  hand-written file such as `src/MyCompiledModels/Foo.cs` is still counted;
- files whose path contains `/obj/` or starts with `obj/` — source-generator
  output, including generated regex types.

Ignored generated files are removed from the per-package and total
denominators. No hand-written assembly, namespace, class, or method is
excluded. There are no `[ExcludeFromCodeCoverage]` attributes, ignore pragmas,
per-file thresholds, or lower per-assembly thresholds. A threshold or exclusion
cannot hide hand-written code: every remaining line and branch is measured and
must reach 100%.

### Negative proof

The checker's Arrange-Act-Assert fixtures prove the gate fails closed:

```sh
python3 -m unittest scripts/test_check_dotnet_coverage.py
```

They cover a below-100 line rate, a below-100 branch rate, a method with an
unhit line, an empty report with no packages, an ignored generated
`CompiledModels` class, a hand-written path containing `CompiledModels` in its
directory name, a report missing one of the four expected assemblies, and a
missing report. CI runs the same command on the .NET ubuntu job next to the
coverage gate, so a checker regression cannot silently weaken the gate.

### Local debugging

The `coverlet.msbuild` path remains available for local debugging only:

```sh
dotnet test tests/OcFleet.Tests/OcFleet.Tests.csproj -p:CollectCoverage=true
```

It writes `artifacts/coverage/dotnet/coverage.cobertura.xml` and uses the
default `Threshold=0`; it is not the CI gate. The checker can also read that
output directly:

```sh
python3 scripts/check_dotnet_coverage.py artifacts/coverage/dotnet
```

## Plugin coverage

```sh
cd plugin
npm run test:coverage
```

The plugin gate runs the Vitest V8 report for the JSX/TUI surfaces and the c8
all-source report for the `node:test` suite, then merges them in
`plugin/scripts/coverage-merge.mjs`. Each file is taken from the runner that
exercised it; ties fall back to c8 because it carries the complete
`src/**/*.ts(x)` denominator. The merge fails closed when any source file is
absent from both authoritative reports.

The merged all-source report is enforced at 100% statements, branches,
functions, and lines. The check compares covered counts to totals rather than
rounded percentages, so a value that displays as 100% still fails when even one
statement, branch, function, or line is uncovered. Every included file and the
total must reach 100%; otherwise `npm run test:coverage` exits nonzero. The
threshold logic has Arrange-Act-Assert regression tests in
`plugin/test/coverage-merge.test.ts`: a below-100 report fails, an at-100 report
passes, and a missing-file report fails.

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
statement stays in the denominator and must be covered. This is the only plugin
omission, it is limited to modules with no executable code, and it is not a
per-file ignore pragma or a reduction of hand-written runtime coverage.
