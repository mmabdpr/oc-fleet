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
dotnet format OcFleet.slnx --verify-no-changes --no-restore
dotnet format apps/board-prototype/BoardPrototype.slnx --verify-no-changes --no-restore
dotnet build OcFleet.slnx -c Release --no-restore
dotnet build apps/board-prototype/BoardPrototype.slnx -c Release --no-restore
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
npm run build:gui
```

Real UI, end-to-end, visual, and coverage suites launch a browser or terminal
UI, so they must run inside the disposable VM instead of on the host:

```sh
bash scripts/oc-fleet-vm.sh run --suite coverage
```

See [`docs/TESTING.md`](docs/TESTING.md) for the driver setup and evidence
locations.

CI also verifies that the build leaves tracked files unchanged. If a build
generates `plugin/dist/gui-experimental.cjs`, commit the regenerated file.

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
- `fix!: drop the legacy config key`
- `docs: explain the pull request title rule`

Rejected titles:

- `Feature: add a thing` (type is not lowercase)
- `fix plugin handle lease` (missing `: `)
- `feat(plugin) add lease` (missing `: `)
- `chore: ` (description is empty)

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

Coverage is enforced at 100% line and branch for every hand-written .NET
assembly and at 100% statements, branches, functions, and lines for the plugin. CI runs the runtime `XPlat Code Coverage`
collector, then the C# `OcFleet.VmRunner` coverage command on Ubuntu; the plugin merge
step fails closed when any included file or total is below the floor. Only the
documented generated-code families are excluded; hand-written code has no
exclusions, ignores, or suppressions. See [`docs/COVERAGE.md`](docs/COVERAGE.md)
for the exact commands and the negative proof.

Bug fixes should include a regression test when the failure is reproducible.

## Architecture declarations: CQRS and boundaries

Changes that touch state or an external boundary state the architecture in the
pull request under **Risk**. The canonical guidance is
[`docs/CQRS.md`](docs/CQRS.md) and
[`docs/BOUNDARY-PLAYBOOK.md`](docs/BOUNDARY-PLAYBOOK.md).

- `CQRS:` applies when a change adds or modifies command or query handlers,
  read or write ports, or persistence. Name the read path and the write path,
  and explain how they stay separate: queries return read models and never
  mutate state; commands change state only through their write port.
- `Boundary:` applies when a change adds or modifies an external (unowned)
  boundary or a layer dependency. Name the boundary owner, the dependency
  direction, and how it is verified (for example the narrow owned port, its
  adapter, and the contract or guardrail test).
- Both are risk-based. For a docs-only or otherwise local change, write
  `CQRS: not applicable` and `Boundary: not applicable`, or omit them.

## CI and security automation

Checks that run on every pull request targeting `dev` or `main` and are the
intended required checks for merging:

| Check                  | Workflow            | What it covers                                                         |
| ---------------------- | ------------------- | ---------------------------------------------------------------------- |
| `.NET (ubuntu-latest)` | `CI`                | Locked restore, format, Release build, tests, 100% coverage, packaging |
| `Plugin`               | `CI`                | Plugin lint, format, typecheck, tests, 100% coverage, GUI build        |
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
or rulesets), not in this repository. If `.NET (macos-26-intel)` is still a
required check on `dev` or `main`, a repository administrator must remove it;
otherwise pull requests wait forever for a check that no longer runs on them.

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
