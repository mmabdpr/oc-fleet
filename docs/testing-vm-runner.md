# Testing VM runner

The VM test runner (`scripts/oc-fleet-vm.sh`, implemented by `src/OcFleet.VmRunner`) runs browser, visual, board, installed-panel, coverage, and arbitrary guest commands inside an isolated macOS clone managed by `tart-ui`. The runner is fail-closed: it reads a gitignored local policy, verifies the reserved base clone and the selected clone before booting, owns every clone it creates through a durable local receipt, and records redacted intent and result audit records.

## Requirements

- A host with `tart-ui` on `PATH` and the reserved base VM `ui-test-base` present and stopped.
- A local policy file at `.fleet/vm-targets.json` in the repository root (gitignored).
- The guest clone is created from the immutable base with `tart-ui new SELECTED`; the runner never boots the base itself and never invokes raw `tart run`, `--dir`, host shares, or host UI.

## Selected clone policy and allowlist

The policy is local machine state, not tracked repository content. It must be a JSON object with exactly these fields:

```json
{
  "driver": "tart",
  "selected": "selected-clone",
  "selectedId": "ui-test-base",
  "allowed": ["selected-clone", "clone-a", "clone-b"]
}
```

Rules enforced by the policy parser:

- `driver` must be exactly `tart`.
- `selectedId` must name the reserved immutable base `ui-test-base`.
- `allowed` must contain exactly three distinct safe clone names.
- The reserved base name cannot appear in `allowed` or be selected.
- `selected` must be one of the three allowed clone names and a safe name (letters, digits, `.`, `_`, `-`, starting with an alphanumeric character).
- Malformed JSON, missing fields, duplicates, unsafe names, and base overrides are denied with a policy error.

Target overrides on the command line are refused before any dispatch, including driver, base, VM, target, clone, provision, delete, host UI, SSH, guest user, `--from`, and `--graphics` options.

## Commands

```text
oc-fleet-vm --help
oc-fleet-vm check
oc-fleet-vm run [--workspace DIR] [--suite e2e|visual|coverage|all|board|installed-panel]
                [--artifacts DIR] [--guest-root DIR] [--review-note TEXT]
                [--keep] [--update-baselines] [--skip-setup] [--dry-run]
oc-fleet-vm recover
oc-fleet-vm exec [--cwd DIR] [--as-root] -- <command...>
oc-fleet-vm provision [--plan|--dry-run]
oc-fleet-vm guard --surface NAME
oc-fleet-vm coverage [DIR]
oc-fleet-vm trx-count DIR
oc-fleet-vm board launch-check|measure|package ...
oc-fleet-vm installed-panel probe|run ...
```

- `--help`, `-h`, and `help` print usage and exit 0.
- `run --dry-run` validates the local policy and reports the selected clone and reserved base without creating a driver or mutating any VM.
- `check` never boots a clone. It checks the policy, driver availability, base/selected isolation, active ownership records, and stale guest records when the selected clone is running.
- `provision` is read-only and requires the selected clone to be running; it never boots a clone or changes the guest. `--apply` is not accepted.
- `exec` runs one command in the selected clone through the guarded guest command path.

## Clone lifecycle and ownership

All VM mutations go through the owned `IVmDriver` port. The Tart adapter talks only to `tart-ui` through the auditing process adapter; `SystemProcessPort` is the single process spawner.

1. **Verification**: before booting or touching the clone, the driver runs `tart-ui status` and verifies the listing is well-formed, the base `ui-test-base` exists exactly once and is stopped, and the selected clone is not duplicated or in an unknown state. The selected clone is bound to the allowed list from the policy.
2. **Power gate**: the per-selected-clone power gate serializes start and stop decisions across concurrent runs. Leases and the power gate are keyed by the selected clone name.
3. **Reuse**: a running selected clone is reused only when a durable local ownership receipt proves this runner created and isolation-started it. The VM listing alone is not proof of ownership. A running clone without a receipt is refused.
4. **Start**: a stopped clone that does not exist is created with `tart-ui new SELECTED`, which clones the immutable base and starts it headless with clipboard, USB accessories, audio, host sharing, and graphics disabled, using softnet with guest-to-host traffic blocked. A successful start writes the local ownership receipt durably.
5. **Stale owned clone**: a stopped clone that still exists is deleted first only when the receipt proves ownership and no other run ownership records are active or pending cleanup. Unowned existing clones are refused.
6. **Teardown**: after a run that started the clone, the clone is stopped only when the run is not kept, its ownership record was cleared, no other active run exists, no unresolved ownership records remain, and the ownership receipt is present. Active or pending leases and kept runs leave the clone untouched.
7. **Uncertain dispatch**: an audit failure after a VM operation is dispatched keeps the recovery record and is never silently treated as a clean failure. A failed start that finds the clone already running is reported as reused and is not stopped by that run.

Suspended, paused, and unknown power states are unsupported and fail closed; the runner never resumes a clone.

## Guest commands and transfers

Guest commands run as:

```text
tart-ui exec SELECTED -- zsh -lc COMMAND
```

- Arguments, starting directory, and environment variables are shell-quoted by the adapter.
- Root commands use `sudo -n` inside the guest; the guest test user must be non-root and have passwordless sudo.
- Workspace copy-in and artifact copy-out use base64-encoded tar archives over the process standard input/output and safe archive extraction. Raw `tart`, `--dir`, host shares, and host UI are never used.
- Archive payloads are never written to audit output. Copy-in and copy-out audit records keep exit status, duration, and stderr diagnostics only.
- The runner never marks arbitrary suite commands as retryable. Read-only probes and explicitly idempotent guest run-state commands (agent stop, stale cleanup, cleanup hold arm/release) use bounded transient retry of the identical request; unknown outcomes fail closed and leave recovery evidence.

## Isolation guard

Guest commands that run project suites must verify disposable-VM isolation:

- The `OC_FLEET_UI_ISOLATION=vm` marker is required.
- The guest must report a supported kernel virtualization signal (macOS hypervisor sysctl or Linux DMI/hypervisor/CPU signals). The legacy desktop hypervisor vendor is not accepted.
- The isolation channel socket must be a root-owned socket in a non-writable directory, and the current guest user must be non-root.
- A nonce challenge is sent over the channel and the returned attestation must match the nonce, the run id, and an absolute repository path.
- The command starting directory must be inside the canonical repository path.

Refusals exit with code 3 and print guidance; successful verification prints a short confirmation.

## Provisioning probes

`provision` checks the running selected clone with read-only probes only. There are no installers, root actions, or `--apply` mode. Missing prerequisites are reported and make the command exit non-zero without changing the guest:

- non-root guest user with passwordless `sudo -n`;
- `git`;
- Node.js 26.4 or newer with npm, npx, and `--experimental-strip-types` support;
- .NET SDK 11.0.101 at an absolute path;
- Chrome (GUI harness discovery order, including macOS application paths and Linux paths) with Playwright installed globally;
- `xcodegen`.

Every probe is audited as a provision step with a satisfied or missing outcome.

## Concurrency, recovery, and audit

- Each run acquires a unique ownership record keyed by the selected clone. Distinct runs on the same clone coexist and get distinct guest roots, temporary directories, and isolation channels; there is no global serialization.
- The power gate is held only around the start decision and the post-clear stop decision.
- `recover` inspects stale ownership records for the selected clone, leaves active runs untouched, exclusively acquires one stale record at a time, verifies the guest agent and cleanup state through the trusted channel, removes only that run's guest state, writes the recovery verdict, and clears the record only after the verdict.
- Cleanup holds and pending installed-panel teardown keep the ownership record and guest state; `recover` reports them as pending instead of clearing them.
- Audit logs are JSONL records with intent before dispatch and result afterwards. Secrets and authorization values are redacted. When the primary audit log fails for stop, delete, agent-stop, or run-cleanup, the record is written to the per-run recovery audit file so teardown evidence is retained.

## Verification

Run the VM runner test suite in Release:

```sh
dotnet test tests/OcFleet.VmRunner.Tests -c Release
```

Coverage and repository guardrails are enforced by the repository CI commands documented in `docs/COVERAGE.md`, including 100% line, branch, and method coverage for the runner and the static guardrail tests that keep process spawning, `tart-ui` access, and provisioning probes inside their owned adapters.
