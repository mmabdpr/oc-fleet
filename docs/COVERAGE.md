# Coverage

Coverage is enforced at 100% in CI for both the .NET assemblies and the plugin.
The CI workflow runs both gates on every pull request and on every push to
`dev`.

## .NET core coverage

### Command

```sh
dotnet restore --locked-mode
dotnet build OcFleet.slnx -c Release --no-restore
dotnet test tests/OcFleet.Tests/OcFleet.Tests.csproj -c Release --no-restore \
  -p:CollectCoverage=true \
  -p:Threshold=100 \
  -p:ThresholdType=line%2Cbranch%2Cmethod
```

Coverlet writes `artifacts/coverage/dotnet/coverage.cobertura.xml` and exits
nonzero when any hand-written assembly, or the merged total, is below 100% on
line, branch, or method. The test project defaults `ThresholdType` to
`line,branch,method`; on the MSBuild command line the commas must be escaped as
`%2C`, because MSBuild otherwise parses them as separate property assignments.

CI lets `dotnet test` build the test project (`--no-restore`, never
`--no-build`) so coverlet instruments `fleetctl`, `fleetd`, `oc-fleet-engine`,
and `OcFleet.Core` through its build path. With `--no-build`, coverlet
instruments project-reference assemblies through `InstrumentModulesNoBuild`
immediately before VSTest instead of during the build; on some runners that path
left `fleetd` and `oc-fleet-engine` at 0% even though every test passed. The
separate Release solution build still runs first in CI to validate warnings and
formatting.

### Results

Verified on 2026-12-11 with the threshold-enabled command. Every hand-written
file in the four assemblies is at 100% line, branch, and method coverage.

| Assembly | Line | Branch | Method |
| --- | --- | --- | --- |
| `OcFleet.Core` | 100% | 100% | 100% |
| `fleetctl` | 100% | 100% | 100% |
| `fleetd` | 100% | 100% | 100% |
| `oc-fleet-engine` | 100% | 100% | 100% |
| Total | 100% | 100% | 100% |

### Generated-code exclusions

Within the .NET report, the only coverage exclusions are generated code,
configured in `Directory.Build.props`:

- `src/OcFleet.Core/CompiledModels/*.cs` is EF Core compiled-model output.
- `**/*RegexGenerator.g.cs` is `System.Text.RegularExpressions` source-generator
  output. The repository does not use `GeneratedRegex` today; the pattern keeps
  future generated regex emission out of the denominator.

Hand-written C# code has no coverage exclusions, `[ExcludeFromCodeCoverage]`
attributes, or ignore pragmas.

### Negative proof

To confirm the gate is not vacuously green, raise the threshold above the
baseline and expect the command to fail:

```sh
dotnet test tests/OcFleet.Tests/OcFleet.Tests.csproj -c Release --no-restore \
  -p:CollectCoverage=true \
  -p:Threshold=101 \
  -p:ThresholdType=line%2Cbranch%2Cmethod
```

The proof run uses the same build path as the gate, so it measures the same four
assemblies. Coverlet reports that coverage is below the specified threshold and
exits nonzero, so the 100% gate can fail on a real regression.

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
