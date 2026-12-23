# Continuous integration

This document describes the automated checks that run on GitHub and which of
them gate pull requests.

## Checks that run on every pull request

These checks run on pull requests targeting `dev` or `main` and are the
intended required checks for merging:

| Check                      | Workflow            | What it covers                                                                 |
| -------------------------- | ------------------- | ------------------------------------------------------------------------------ |
| `.NET (ubuntu-latest)`     | `CI`                | Locked restore, format, Release build, tests, 100% coverage, packaging         |
| `Plugin`                   | `CI`                | Plugin lint, format, typecheck, tests, 100% coverage, GUI build                |
| `Pull request title`       | `CI`                | Conventional Commit title rule                                                 |
| `Analyze (<language>)`     | `CodeQL`            | Static analysis for C# and JavaScript/TypeScript                               |
| `Dependency review`        | `Dependency review` | Blocks new high-severity vulnerable dependencies                               |

## macOS coverage is non-gating

The .NET build and tests also run on macOS (`macos-26-intel`), but in a
separate workflow, `CI macOS` (`.github/workflows/ci-macos.yml`). It is
intentionally not part of the pull request checks:

- It runs on pushes to `dev` and `main`, on a nightly schedule, and on demand
  through `workflow_dispatch`. It has no `pull_request` trigger.
- The job has a hard `timeout-minutes: 15`, so a hung macOS runner is cancelled
  instead of occupying the runner for the default six hours.
- A macOS failure or runner outage therefore cannot block a merge, while macOS
  regressions are still caught shortly after they land.

The macOS job runs the same restore, format, build, architecture guardrail,
main test, VM runner test, benchmark, and board prototype test steps as the
Linux job, with the same coverage runsettings files; only the Linux-only
packaging and coverage-checker steps are omitted.

## Branch protection note for repository administrators

Required status checks are configured on the hosting forge (GitHub branch
protection or rulesets), not in this repository, so a commit cannot change
them. If `.NET (macos-26-intel)` is currently a required check on `dev` or
`main`, a repository administrator must remove it from the required checks.
Otherwise pull requests will wait forever for a check that no longer runs on
pull requests, and merges will stay blocked.

## Other workflows

- `OpenSSF Scorecard` runs weekly and uploads SARIF results.
- `Release` builds release artifacts.
- `CodeQL` also runs on pushes to `dev` and on a weekly schedule.
