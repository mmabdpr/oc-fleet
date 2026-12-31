# Contributing to oc-fleet

Thanks for helping improve oc-fleet. This repository uses a two-branch model:

- `dev` is the integration branch and the default target for pull requests.
- `main` is the stable/release branch. It is intentionally minimal and must not
  receive implementation changes directly.

Create a short-lived branch from `dev`, keep the change focused, and open a pull
request back into `dev`.

## Prerequisites

- .NET SDK 11.0.101 (C# 15)
- Node.js 25+ and npm 11+
- git

The repository pins the exact .NET SDK in `global.json` with roll-forward
disabled, so hosts with a different 11.0.x SDK fail fast until 11.0.101 is
installed. Install that SDK from the official .NET downloads, then verify it
appears in `dotnet --list-sdks` before running restore or build. NuGet package
versions are centralized in `Directory.Packages.props`, and resolved
dependencies remain pinned in `packages.lock.json` files. Use the locked
restore command below; do not commit `bin/`, `obj/`, `node_modules/`,
`coverage/`, or `artifacts/` output.

## Local checks

Run the same checks CI runs before opening a pull request.

```sh
dotnet restore OcFleet.slnx --locked-mode
dotnet restore apps/board-prototype/BoardPrototype.slnx --locked-mode
dotnet restore docs/examples/boundary-skeleton/csharp/BoundarySkeleton/BoundarySkeleton.csproj --locked-mode
dotnet restore docs/examples/boundary-skeleton/csharp/BoundarySkeleton.Tests/BoundarySkeleton.Tests.csproj --locked-mode
dotnet restore docs/examples/cqrs-skeleton/csharp/CqrsSkeleton/CqrsSkeleton.csproj --locked-mode
dotnet restore docs/examples/cqrs-skeleton/csharp/CqrsSkeleton.Tests/CqrsSkeleton.Tests.csproj --locked-mode
dotnet format OcFleet.slnx --verify-no-changes --no-restore
dotnet format apps/board-prototype/BoardPrototype.slnx --verify-no-changes --no-restore
dotnet build OcFleet.slnx -c Release --no-restore -warnaserror
dotnet build apps/board-prototype/BoardPrototype.slnx -c Release --no-restore -warnaserror
dotnet build docs/examples/boundary-skeleton/csharp/BoundarySkeleton/BoundarySkeleton.csproj -c Release --no-restore -warnaserror
dotnet build docs/examples/boundary-skeleton/csharp/BoundarySkeleton.Tests/BoundarySkeleton.Tests.csproj -c Release --no-restore -warnaserror
dotnet build docs/examples/cqrs-skeleton/csharp/CqrsSkeleton/CqrsSkeleton.csproj -c Release --no-restore -warnaserror
dotnet build docs/examples/cqrs-skeleton/csharp/CqrsSkeleton.Tests/CqrsSkeleton.Tests.csproj -c Release --no-restore -warnaserror
rm -rf artifacts/coverage
dotnet test tests/OcFleet.Tests/OcFleet.Tests.csproj -c Release --no-build \
  --collect:"XPlat Code Coverage" --settings tests/OcFleet.Tests/coverlet.runsettings \
  --results-directory artifacts/coverage
dotnet test tests/OcFleet.VmRunner.Tests/OcFleet.VmRunner.Tests.csproj -c Release --no-build \
  --collect:"XPlat Code Coverage" \
  --settings tests/OcFleet.VmRunner.Tests/coverlet.runsettings \
  --results-directory artifacts/coverage
dotnet test apps/board-prototype/BoardPrototype.Tests/BoardPrototype.Tests.csproj -c Release --no-build \
  --collect:"XPlat Code Coverage" \
  --settings apps/board-prototype/coverlet.runsettings \
  --results-directory artifacts/coverage
bash scripts/oc-fleet-vm.sh coverage artifacts/coverage

cd plugin
npm ci
npm run lint
npm run format:check
npm run typecheck
npm test
```

Real UI, end-to-end, visual, and coverage suites launch a browser or terminal
UI, so they must run inside the disposable VM instead of on the host:

```sh
bash scripts/oc-fleet-vm.sh run --suite coverage
```

See [`docs/TESTING.md`](docs/TESTING.md) for the driver setup and evidence
locations.

CI also verifies that installation and tests leave tracked files unchanged.
The plugin GUI is zero-build CommonJS under `plugin/gui/`; there is no generated
bundle to commit.

## Repository fixtures and artifacts

Keep intentional test fixtures tracked and keep run, verification, review, and
design-input artifacts out of the repository:

- Maintained fixtures are reviewed inputs to the test suites: the visual
  baseline snapshots and manifest under
  `plugin/test/e2e/visual/baselines/` (GUI JSON, TUI TXT, `review.json`), seeded
  fixtures under `plugin/test/e2e/visual/fixtures/`, end-to-end host fixtures
  under `plugin/test/e2e/fixtures/`, and golden or spec fixtures such as
  `tests/OcFleet.Tests/golden-ingress-batch.v1.json` and `spec/`. The
  end-to-end `plugin-host.html` is the explicitly allowlisted non-prose fixture
  asset.
- Never commit transient testing, verification, or review artifacts: screenshots
  or captures, before/after review captures, VM or launch evidence, spike probes
  or reports, temporary verification evidence, or reference mockups and
  reference screenshots used as design inputs. Keep them in ignored paths such
  as `artifacts/`, `plugin/test/e2e/visual/artifacts/`,
  `apps/board-prototype/evidence/`, `plugin/test/e2e/spikes/`, or
  `docs/spike-*.md`, or outside the repository. `docs/design/` tracks authored
  Markdown design contracts and policy only; non-Markdown design inputs stay
  local and untracked.
- `.gitignore` ignores the common artifact locations, and
  `tests/OcFleet.Tests/RepositoryArtifactGuardrailTests.cs` classifies the full
  tracked-file listing so newly tracked artifacts, mockups, or reference design
  inputs fail the .NET test gate. Adding a new maintained fixture asset requires
  classifying it intentionally in the guardrail and explaining why it is a
  reviewed test input.

## Commit and pull request conventions

- Commit messages and pull request titles must follow
  [Conventional Commits](https://www.conventionalcommits.org/), for example
  `fix(plugin): handle an expired engine lease` or `docs: add contributing guide`.
- Describe the product change in plain language. Ordinary product words such as
  board, fleet, worktree, and kanban are allowed when they describe the change;
  never replace descriptive words with placeholders such as `[redacted]`.
- Keep commits focused. Do not mix formatting-only changes with behavior changes.
- Pull request bodies use four sections: **Summary**, **Changes**,
  **Verification**, and **Risk**. The repository template provides the structure.
- Do not include task IDs, `fleet/` branch names, `.fleet` or worktree paths,
  session or model identifiers, or other internal process metadata in commits,
  pull request titles, or pull request bodies.
- Do not add secrets, tokens, credentials, or private machine paths, or
  fabricated `Co-authored-by`, `Signed-off-by`, or invented bot/person identity
  trailers.

### Pull request title rule

CI enforces Conventional Commit pull request titles for pull requests that
target `dev` or `main`. The title must match:

```text
^(feat|fix|docs|chore|ci|test|refactor|perf|build|style|revert)(\([a-z0-9][a-z0-9._/-]*\))?!?: [^[:space:]].*$
```

The type must be lowercase and followed by `: `. The scope is optional and
lowercase; it may contain letters, digits, `.`, `_`, `/`, or `-`. Add `!` after
the scope for a breaking change. The description must be non-empty.

Accepted titles:

- `feat(plugin): handle an expired engine lease`
- `fix!: require a valid board configuration`
- `docs: explain the pull request title rule`

Rejected titles:

- `Feature: add a thing` (type is not lowercase)
- `fix plugin handle lease` (missing `: `)
- `feat(plugin) add lease` (missing `: `)
- `chore: ` (description is empty)

## Analyzer gates

C# builds enforce one analyzer profile through `Directory.Analyzers.props`, which
is imported by the root `Directory.Build.props` and by both standalone example
`Directory.Build.props` files when they are built inside this repository. It
references the centrally versioned analyzer packages and supplies the analyzer
configuration files:

- .NET SDK 11.0.101 built-in analyzers and IDE code style: `AnalysisLevel`
  `latest`, `AnalysisMode` `Recommended`, `EnableNETAnalyzers` and
  `EnforceCodeStyleInBuild` enabled, and `TreatWarningsAsErrors` enabled.
- `Roslynator.Analyzers` 5.0.1 (Apache-2.0), referenced with
  `PrivateAssets="all"`.
- `SonarAnalyzer.CSharp` 9.32.0.97167 (LGPL-3.0-only), referenced with
  `PrivateAssets="all"`. Sonar 10.x uses the Sonar Source-Available License and
  must not be adopted. All analyzer packages are compatible with the repository's
  `AGPL-3.0-or-later` license.

The example `Directory.Build.props` files also reference the same centrally
versioned analyzer packages when the shared import is absent, so a copied
example directory keeps its committed lock files valid and restores in locked
mode outside this repository. Standalone copies retain the analyzer packages and
their default rule settings, but not the repository-specific gates: the root
`CodeMetricsConfig.txt`, `SonarLint.xml`, and `.editorconfig` are not copied, so
the documented thresholds and severities do not apply there (for example
`CA1502` is disabled by default).

Thresholds and rule configuration live at the repository root:

| Gate | Configuration | Limit or severity |
| --- | --- | --- |
| Cyclomatic complexity | `CodeMetricsConfig.txt` (`CA1502`) | 10 (`error`) |
| Nesting depth | `SonarLint.xml` (`S134`) | 3 (`error`) |
| Correctness | `.editorconfig` (`CA2013`) | warning (fails with warnings as errors) |
| Security | `.editorconfig` (`CA5350`) | warning (fails with warnings as errors) |
| Performance | `.editorconfig` (`CA1827`) | warning (fails with warnings as errors) |
| Reliability | `.editorconfig` (`CA2016`) | warning (fails with warnings as errors) |
| Design | `.editorconfig` (`CA1051`) | error |
| Usage | `.editorconfig` (`CA2200`) | warning (fails with warnings as errors) |
| Maintainability | `.editorconfig` (`S1144`) | warning (fails with warnings as errors) |
| Style | `.editorconfig` (`IDE0161`, file-scoped namespaces) | error |
| Roslynator | `.editorconfig` (`RCS1075`) | warning (fails with warnings as errors) |

The cleanup inventory profile also keeps `CA2011`, `CA5394`, `CA1822`,
`CA2000`, `CA2208`, and `CA1508` at `error` in `.editorconfig`.

Warnings are build errors because `TreatWarningsAsErrors` is enabled, so every
explicit `warning` entry is a blocking gate. `tests/AnalyzerGate` contains
deliberately invalid compilation cases, one per gate category, and
`tests/OcFleet.VmRunner.Tests/AnalyzerGateTests.cs` launches a real `dotnet
build` for each case. The clean control must build with zero warnings and no
`AD0001` analyzer crash; each seeded case must fail with its own rule ID. Run the
gate directly with:

```sh
dotnet test tests/OcFleet.VmRunner.Tests/OcFleet.VmRunner.Tests.csproj \
  -c Release --no-build --filter "FullyQualifiedName~AnalyzerGateTests"
```

The VmRunner test suite runs this gate in CI. The `CI`, `CI macOS`, and
`Release` workflows restore both solutions and the four example projects in
locked mode and build them in Release with `-warnaserror`; the `CodeQL` workflow
restores and builds `OcFleet.slnx` and the four example projects the same way.

The analyzer contract tests in `AnalyzerGateTests` verify the central analyzer
package versions and `PrivateAssets="all"` references, the complexity and
nesting thresholds, the documented `.editorconfig` severities and file-scoped
namespace style, the analyzer profile settings in the root and example build
props, and the example shared-profile import and standalone analyzer references.
Their MSBuild build-file scan reads `.props`, `.targets`, and `.csproj` files
directly in the repository root and anywhere under `src`, `tests`, `apps`, and
`docs/examples`, skipping the excluded directories `.git`, `.fleet`, `artifacts`,
`bin`, `dist`, `node_modules`, and `obj`; build files outside that scope are not
scanned. Within that scope the tests reject any `NoWarn` or
`WarningsNotAsErrors` setting and any analyzer profile property set to a value
other than the documented one.

The `.editorconfig` severity scan enumerates files named `.editorconfig` anywhere
under the repository root except paths with any of the same excluded directory
segments (`.git`, `.fleet`, `artifacts`, `bin`, `dist`, `node_modules`, `obj`).
For each line it trims surrounding whitespace and inspects only lines whose
literal, case-sensitive prefix is `dotnet_diagnostic.`; it takes the text before
the first `=`, strips a `.severity` suffix only when the suffix matches that exact
lowercase spelling (case-sensitive), trims the value, and flags only the exact
lowercase values `none`, `silent`, and `suggestion`. The `.severity` suffix is
optional for detection: the value is checked whether or not the key ends with it,
so both `dotnet_diagnostic.CA1502 = none` and
`dotnet_diagnostic.CA1502.SEVERITY = none` are flagged (the second keeps
`CA1502.SEVERITY` as its rule ID and is still flagged by value). Case sensitivity
applies to prefix matching, suffix stripping, and value matching, not to the whole
key, so any key body after the exact `dotnet_diagnostic.` prefix is inspected.
This is a literal line scan, not an `.editorconfig` parser: because
`.editorconfig` keys and severity values are case-insensitive, other valid forms
such as a differently cased prefix, `dotnet_analyzer_diagnostic.severity`,
uppercase or mixed-case values (`NONE`, `Silent`, `Suggestion`), inline comments
after the value, or files in excluded directories are not detected. The full
prohibition on lowering severities is enforced in review, not by this scan alone.

They also scan hand-written C# files under `src`, `tests`, `apps`, and
`docs/examples` (excluding the generated EF Core `CompiledModels` files) for a
line whose first non-whitespace text starts with one of these literal prefixes:
`#pragma warning disable`, `[SuppressMessage`, `[assembly: SuppressMessage`,
`[System.Diagnostics.CodeAnalysis.SuppressMessage`,
`[assembly: System.Diagnostics.CodeAnalysis.SuppressMessage`,
`[ExcludeFromCodeCoverage`, or `[assembly: ExcludeFromCodeCoverage`. That scan
is a line-prefix heuristic, not a C# parser, so it misses other valid forms such
as `# pragma warning disable`, whitespace inside the attribute brackets, a fully
qualified `ExcludeFromCodeCoverage` or `global::` attribute name, an attribute
split across lines, or a directive that follows other text on the line. The full
prohibition on suppressions is enforced in review, not by the scan alone.

### Suppression policy

Do not lower warning levels, disable analyzers, or add suppressions to make CI
pass. The following are rejected in review: baseline files, adding analyzer
suppressions or coverage exclusions, and lowering `AnalysisLevel`,
`AnalysisMode`, `EnableNETAnalyzers`, `EnforceCodeStyleInBuild`, or
`TreatWarningsAsErrors`. In the MSBuild build files within the scan scope
described above, the analyzer contract tests reject `NoWarn` and
`WarningsNotAsErrors` and analyzer profile settings that differ from the
documented values; build files outside that scope are covered by review only.
The `.editorconfig` severity scan flags lines with the exact case-sensitive
`dotnet_diagnostic.` prefix and the exact lowercase values `none`, `silent`, or
`suggestion`, with or without a case-sensitively stripped `.severity` suffix,
within the scope described above; prefix matching, suffix stripping, and value
matching are case-sensitive, but the rest of the key is not. Other valid
`.editorconfig` spellings and placements, such as a differently cased prefix,
`dotnet_analyzer_diagnostic.severity`, mixed-case values, inline comments, or
files in excluded directories, are rejected in review. Their C# source
scan only flags the limited line-prefix forms listed above; other spellings and
placements of `#pragma warning disable`, `SuppressMessage`, and
`ExcludeFromCodeCoverage` are rejected in review rather than by the automated
check. Fix the code or track the cleanup separately. Add no new coverage
exclusions. The only existing exclusions
are generated code, documented in `docs/COVERAGE.md`: the local MSBuild/Coverlet
denominator in `Directory.Build.props` excludes EF Core generated
`CompiledModels` files (`**/CompiledModels/*.cs`), and the CI coverage checker
excludes two generated-code families, files in a `CompiledModels` directory and
generated source under `obj/`. Hand-written code has no coverage exclusions
anywhere.

## Code style

- C# formatting is enforced by `dotnet format` and `.editorconfig`. Analyzers
  run with `TreatWarningsAsErrors`; fix warnings instead of suppressing them.
- TypeScript is formatted with Prettier and linted with ESLint. Run
  `npm run format` and `npm run lint:fix` before committing.
- Do not lower warning levels, disable analyzers, or add broad suppressions to
  make CI pass. If a rule must be deferred, explain the exact reason in the
  configuration and the pull request.

## Tests and coverage

Add or update tests for behavior changes. Classify every new or changed test by
purpose — state-based unit/microtest, collaboration, contract, or true
external-boundary integration — and give the boundary rationale in the pull
request. The doctrine is in [`docs/TESTING.md`](docs/TESTING.md).

Coverage is enforced at 100% line, branch, and method for every hand-written .NET
assembly and at 100% statements, branches, functions, and lines for the plugin. CI runs the runtime `XPlat Code Coverage`
collector, then the C# `OcFleet.VmRunner` coverage command on Ubuntu; the plugin merge
step fails closed when any included file or total is below the floor. Only the
documented generated-code families are excluded; hand-written code has no
exclusions, ignores, or suppressions. See [`docs/COVERAGE.md`](docs/COVERAGE.md)
for the exact commands and the negative proof.

Bug fixes should include a regression test when the failure is reproducible.

## Architecture declarations: CQRS, boundaries, and active entries

Changes that touch state or an external boundary state the architecture in the
pull request under **Risk**. The canonical guidance is
[`docs/CQRS.md`](docs/CQRS.md),
[`docs/BOUNDARY-PLAYBOOK.md`](docs/BOUNDARY-PLAYBOOK.md), and
[`docs/ACTIVE-ENTRY-PLAYBOOK.md`](docs/ACTIVE-ENTRY-PLAYBOOK.md).

- `CQRS:` applies when a change adds or modifies command or query handlers,
  read or write ports, or persistence. Name the read path and the write path,
  and explain how they stay separate: queries return read models and never
  mutate state; commands change state only through their write port.
- `Boundary:` applies when a change adds or modifies an external (unowned)
  boundary or a layer dependency. Name the boundary owner, the dependency
  direction, and how it is verified (for example the narrow owned port, its
  adapter, and the contract or guardrail test).
- `Active-entry:` applies when a change touches runtime, user-facing, or
  externally loaded behavior. Name the shipped entrypoint or artifact the host
  or user loads and the exact proof command that exercises it; test that
  shipped surface rather than an unexported or parallel dead implementation.
  Submit evidence must include the exact proof command, which the gate runs in
  the task worktree; Finish and delivery revalidate and rerun it. A docs-only or
  otherwise non-runtime change records `Active-entry: not applicable — <reason>`.
- All three are risk-based. For a docs-only or otherwise local change, write
  `CQRS: not applicable`, `Boundary: not applicable`, and
  `Active-entry: not applicable — <reason>`, or omit them when the gate does not
  apply.

## CI and security automation

Checks that run on every pull request targeting `dev` or `main` and are the
intended required checks for merging:

| Check                  | Workflow            | What it covers                                                         |
| ---------------------- | ------------------- | ---------------------------------------------------------------------- |
| `.NET (ubuntu-latest)` | `CI`                | Locked restore, format, analyzer-gated Release build of solutions and examples, tests, 100% coverage, packaging |
| `Plugin`               | `CI`                | Plugin lint, format, typecheck, tests, 100% coverage                   |
| `Pull request title`   | `CI`                | Conventional Commit title rule                                         |
| `Analyze (<language>)` | `CodeQL`            | Static analysis for C# and JavaScript/TypeScript                       |
| `Dependency review`    | `Dependency review` | Blocks new high-severity vulnerable dependencies                       |

Other automation:

- `CI macOS` (`.github/workflows/ci-macos.yml`) runs the same .NET restore,
  format, build, architecture guardrail, test, VM runner test, benchmark, and
  board prototype steps on macOS (`macos-26-intel`), without the Linux-only
  packaging and coverage-checker steps. It runs on pushes to `dev` and `main`,
  nightly, and on demand, has no `pull_request` trigger, and has a hard
  15-minute timeout. A macOS runner outage therefore cannot block a merge, while
  macOS regressions are still caught shortly after they land.
- `CodeQL` also runs on pushes to `dev` and on a weekly schedule.
- `OpenSSF Scorecard` runs weekly and uploads SARIF results.
- `Release` builds release artifacts (see Releases below).
- Dependabot proposes NuGet, npm, and GitHub Actions updates. Grouped update
  pull requests still follow Conventional Commits.

Required status checks are configured on the hosting forge (branch protection
or rulesets), not in this repository. The required checks are
`.NET (ubuntu-latest)`, `Plugin`, `Pull request title`, `Analyze (<language>)`,
and `Dependency review`.

Do not weaken or skip these checks to merge a change. Fix the failure or explain
the exact platform limitation in the pull request.

## Releases

Releases are built from `v<version>` tags. The tag must match the version in
`plugin/package.json`. The release workflow publishes deterministic archives and
SBOMs to a GitHub Release. It does not publish packages to NuGet or npm.

`main` stays minimal until release management is explicitly enabled; do not
merge `dev` into `main` as part of normal development.

## Security reports

Do not open a public issue for a security problem. Follow
[`SECURITY.md`](SECURITY.md) and use GitHub's private vulnerability reporting.

## License

Contributions are accepted under the GNU Affero General Public License v3.0 or
later (`AGPL-3.0-or-later`). By opening a pull request you agree that your
contribution may be distributed under that license.
