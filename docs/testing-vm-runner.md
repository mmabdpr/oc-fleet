# Testing VM runner

The VM test runner (`scripts/oc-fleet-vm.sh`, implemented by `src/OcFleet.VmRunner`) runs browser, visual, board, installed-panel, coverage, and arbitrary guest commands inside an isolated macOS clone managed by `tart-ui`. The runner is fail-closed: it reads a gitignored local policy, verifies the reserved base clone and the selected clone before booting, owns every clone it creates through a durable local receipt, and records redacted intent and result audit records.

## Requirements

- A host with `tart-ui` on `PATH` and the reserved base VM `ui-test-base` present and stopped.
- A local policy file at `.fleet/vm-targets.json` in the repository root (gitignored).
- The guest clone is created from the immutable base with `tart-ui new SELECTED`; the runner never boots the base itself and never invokes raw `tart run`, `--dir`, host shares, or host UI.
- The selected guest workflow is the macOS Tart clone created from the reserved base. Linux guest notes and earlier Linux results in this document are historical; they are not current proof or a required guest.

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

Selection is resolved from the repository root policy; the runner has no command-line override for the clone, base, driver, or guest user. Target overrides are refused before any dispatch, including driver, base, VM, target, clone, provision, delete, host UI, SSH, guest user, `--from`, and `--graphics` options. Run ownership records and the per-selected-clone power gate are keyed by the selected clone name from the policy.

## Commands

```text
oc-fleet-vm --help
oc-fleet-vm check
oc-fleet-vm run [--workspace DIR] [--suite e2e|visual|coverage|all|board|installed-panel]
                [--artifacts DIR] [--guest-root DIR] [--review-note TEXT]
                [--keep] [--update-baselines] [--skip-setup] [--dry-run] [--commit SHA]
oc-fleet-vm recover
oc-fleet-vm exec [--cwd DIR] [--as-root] -- <command...>
oc-fleet-vm provision [--plan|--dry-run]
oc-fleet-vm guard --surface NAME
oc-fleet-vm coverage [DIR]
oc-fleet-vm trx-count DIR
oc-fleet-vm board launch-check|measure|package ...
oc-fleet-vm installed-panel probe|run ...
oc-fleet-vm receipt verify DIR --pin FILE
```

- `--help`, `-h`, and `help` print usage and exit 0.
- `run --dry-run` validates the local policy and reports the selected clone and reserved base without creating a driver or mutating any VM.
- `check` never boots a clone. It checks the policy, driver availability, base/selected isolation, active ownership records, and stale guest records when the selected clone is running. Before any stale guest probe it requires the durable ownership receipt.
- `provision` is read-only and requires the selected clone to be running and owned by this runner; start it with `run --keep` because a normal `run` stops a clone it started at teardown. It never boots a clone or changes the guest.
- `exec` runs one command in the selected clone through the guarded guest command path and requires the durable ownership receipt.
- `recover` clears stale run ownership records only for a clone this runner owns; it never executes guest recovery commands without the receipt.

## Clone lifecycle and ownership

All VM mutations go through the owned `IVmDriver` port. The Tart adapter talks only to `tart-ui` through the auditing process adapter; `SystemProcessPort` is the single process spawner. The adapter never calls raw `tart` directly.

1. **Verification**: before booting or touching the clone, the driver runs `tart-ui status` and verifies the listing is well-formed, the base `ui-test-base` exists exactly once and is stopped, and the selected clone is not duplicated or in an unknown state. The selected clone is bound to the allowed list from the policy. Target status queries also require this successful isolation verification before dispatching `tart-ui`.
2. **Power gate**: the per-selected-clone power gate serializes start and stop decisions across concurrent runs. Leases and the power gate are keyed by the selected clone name.
3. **Ownership receipt**: the runner records a durable local receipt in `.fleet/vm-receipts/clone-<selected>.receipt` (gitignored local state). A pending receipt is written before `tart-ui new` is dispatched. A successful start reads the clone's host configuration identity (its MAC address) and marks the receipt started with that identity. Clone identity is read from the resolved Tart home's `vms/<clone>/config.json`. The driver resolves one absolute `TART_HOME` per instance: an unset or blank value uses `~/.tart` from the user profile, a relative value resolves against the CLI invocation directory, and an explicit absolute value is preserved. The same resolved `TART_HOME` is passed to every `tart-ui` request (including start and guest exec) and used for identity reads; start also sets `TART_UI_BASE` to the reserved base. A successful stop marks a started receipt stopped while keeping the identity; when `QueryState` observes an existing stopped clone, it also demotes a started receipt to stopped so the receipt no longer authorizes reuse. Delete removes the receipt. The receipt is bound to the resolved Tart home, clone/base names, and identity, so a recreated clone under the same name or a same-named clone in another Tart home does not match and is refused. A receipt held for another resolved Tart home is never overwritten or removed: a start attempt in a different home refuses before dispatching or changing the receipt, so the original home keeps its ownership evidence. A pending or stopped receipt permits cleanup stop/delete, but only a started receipt whose identity matches the current clone permits reuse, guest execution, provisioning, or recovery. An unobserved external stop followed by a restart, or a crash-left pending receipt for a clone later recreated under the same name, can still match the stored evidence; such clones require manual inspection and cleanup.
4. **Reuse**: a running selected clone is reused only when the durable started receipt proves this runner created and isolation-started that clone. The VM listing alone is not proof of ownership. A running clone without a started receipt is refused; a clone stopped by the runner and later restarted outside the runner is not reusable.
5. **Start**: `tart-ui new` creates an absent selected clone; the runner first checks the VM listing and refuses when a local VM with the selected name already exists, dropping any receipt so cleanup cannot claim that clone. When the selected clone is absent, the runner writes the pending receipt before dispatching `tart-ui new SELECTED`, which clones the immutable base and starts it headless with clipboard, USB accessories, audio, host sharing, and graphics disabled, using softnet with guest-to-host traffic blocked. The pending receipt is dropped when nothing was dispatched or no clone was created: on a spawn failure, an undispatched audit failure, a non-timeout failure whose follow-up listing shows the clone absent, the wrapper's exact `local VM '<name>' already exists` refusal, or Tart's own `VM "<name>" already exists` or `VM '<name>' already exists` refusal; a recognized name-conflict refusal never runs the follow-up listing probe. The pending receipt is kept on a timeout, a dispatched audit failure without a definitive name-conflict refusal, a failure whose follow-up listing still shows the clone, or when that follow-up listing cannot be read; when the result audit fails but preserves a non-timeout name-conflict refusal, the pending receipt is still dropped so teardown cannot stop the conflicting clone. The original error is surfaced and cleanup stop/delete remains permitted when the receipt was kept. After a successful `new`, clone identity requires the clone `config.json` to be a JSON object with a non-blank string `macAddress`; missing, malformed, or non-object JSON yields no identity, while other I/O or permission errors surface as a driver failure. In either case the pending receipt remains and the start fails closed so teardown can still stop the clone.
6. **Stale owned clone**: an existing stopped clone is deleted first only when a pending/started/stopped receipt matches it and no other non-active run ownership records are pending cleanup. An active peer run waiting for or holding the power gate does not block replacement, because the power gate serializes the delete and start; only stale records that are still pending cleanup block it. Unowned existing clones, and recreated clones whose identity does not match the receipt, are refused. When a stale ownership record for a stopped clone stays pending cleanup, runs fail closed; inspect the guest state and remove the stale record manually from the host-local registry (`oc-fleet/vm-locks/vm-<selected>/run-<runId>.lock` under the local application data directory) before retrying.
7. **Teardown**: after a run that started the clone, the clone is stopped only when the run is not kept, its ownership record was cleared, no other active run exists, no unresolved ownership records remain, and a matching receipt (including a pending receipt from a failed start) is present. Active or pending leases and kept runs leave the clone untouched.
8. **Uncertain dispatch**: an audit failure after a VM operation is dispatched keeps the recovery record and the pending/started receipt evidence, and is never silently treated as a clean failure. The exception is a preserved definitive name-conflict refusal, which still drops the pending receipt because no clone was created by that start. A failed start is never re-queried and reused as if another actor had started it; the original failure is surfaced and teardown stops the pending clone when the receipt was kept and teardown is permitted.

Suspended, paused, and unknown power states are unsupported and fail closed; the runner never resumes a clone.

## Guest commands and transfers

Guest commands run as:

```text
tart-ui exec SELECTED zsh -lc COMMAND
```

When a request carries standard input, the adapter passes the Tart interactive flag before the clone name:

```text
tart-ui exec -i SELECTED zsh -lc COMMAND
```

`tart-ui exec` forwards its arguments to `tart exec`, and Tart parses `-i` before the VM name to attach host standard input to the remote command. No `--` separator is passed: `tart-ui` does not remove a leading `--` from its arguments, and Tart would try to run `--` as the program. The argument order is pinned by `ProcessTartTests`.

- Arguments, starting directory, and environment variables are shell-quoted by the adapter.
- Root commands use `sudo -n` inside the guest; the guest test user must be non-root and have passwordless sudo.
- Workspace copy-in and artifact copy-out use base64-encoded tar archives over the process standard input/output with the interactive flag for copy-in and safe archive extraction. Raw `tart`, `--dir`, host shares, and host UI are never used.
- A guest path probe treats exit 0 as present and exit 1 with no stderr as a confirmed missing path. An exit 1 with diagnostic stderr or a timeout is a failed probe, so artifact collection retries the probe and reports the error instead of silently skipping an artifact.
- Archive payloads are never written to audit output. Copy-in and copy-out audit records keep exit status, duration, and stderr diagnostics only.
- The runner never marks arbitrary suite commands as retryable. Read-only probes and explicitly idempotent guest run-state commands (agent stop, stale cleanup, cleanup hold arm/release) use bounded transient retry of the identical request: up to three attempts after the observed Tart control-socket connection failure (`Failed to connect to the VM using its control socket: ..., is the Tart Guest Agent running?`) on a nonzero exit without timeout. Other failures, timeouts, and arbitrary exits fail closed without retry.

## Pinned commit runs

By default `run` copies the workspace files into the guest without Git history. `run --commit SHA` instead stages that one commit as a real Git checkout, so the code the suites run is exactly the committed tree. There is no fallback to the file copy.

```sh
bash scripts/oc-fleet-vm.sh run --workspace "$PWD" --commit "$(git rev-parse HEAD)" --suite e2e
```

On the host, before any run record is written or the VM is touched:

- `SHA` must be the full lowercase hexadecimal name of a commit, and the workspace `HEAD`.
- The workspace must be the top directory of its checkout, with no staged, unstaged, or untracked changes.
- Shallow repositories and commits that contain submodules are refused.
- The commit and its history are written to a Git bundle in a private temporary directory, which is removed when the run ends.

In the guest, only the bundle is copied in. It is cloned into a new directory, the commit is checked out detached, and `git fsck --full`, the `HEAD` commit, its tree, and a clean status are all verified before any repository code runs. The two guest steps are not retried.

Git runs on both sides without inherited `GIT_*` variables, system or global configuration, global ignore files, replace refs, hooks, or a file system monitor. `--dry-run` does not check the commit.

| Code | Meaning |
| --- | --- |
| `vm_git_commit` | The commit name is incomplete, unknown, or not `HEAD`, or a signed receipt was requested without `--commit`. |
| `vm_git_dirty` | The workspace has uncommitted paths, which the message lists, or its status cannot be read. |
| `vm_git_unsupported` | Not the top of a Git checkout, a shallow repository, or a commit with submodules. |
| `vm_git_bundle` | The bundle cannot be created or does not hold the requested commit. |
| `vm_git_checkout` | The guest cannot clone or check out the bundle. |
| `vm_git_mismatch` | The guest checkout failed verification. |

Limits:

- Global Git configuration and global ignore files are not used, so a file hidden only by them counts as untracked. The repository's `.gitignore` and `.git/info/exclude` rules still apply, and ignored files are not staged.
- The host status check honors the configuration of the workspace repository, including content filters that run commands. Use it only on workspaces you trust.
- Git LFS content is not staged; the guest sees the committed pointer files.
- The bundle carries the full history of the commit and is held in memory while it is copied, so very large repositories may fail to transfer.
- A signed [run receipt](#run-receipts) records the pinned commit as `headSha`.

## Isolation guard

Guest commands that run project suites must verify disposable-VM isolation:

- The `OC_FLEET_UI_ISOLATION=vm` marker is required.
- The guest must report a supported kernel virtualization signal (macOS hypervisor sysctl or Linux DMI/hypervisor/CPU signals). For Linux DMI, the C# runner isolation guard and the TypeScript harness guard (`plugin/test/e2e/harness/runtime-isolation.ts`) match the same fixed list of virtualization vendor phrases in `product_name`. Both the C# runner and TypeScript harness guards recognize `Apple Virtualization Generic Platform` via the `apple virtualization` DMI phrase. This DMI value has not been verified in a live Linux guest. A non-virtual DMI value does not match. The kernel-signal check fails when none of the supported signals is present, and the root-owned channel and nonce attestation below are still required; a recognized DMI value alone does not authorize a run. A guest without a matching DMI phrase can still pass the kernel-signal check through a supported hypervisor file or CPU flag; otherwise the guard refuses.
- The isolation channel socket must be a root-owned socket in a non-writable directory, and the current guest user must be non-root.
- A nonce challenge is sent over the channel and the returned attestation must match the nonce, the run id, and an absolute repository path.
- The command starting directory must be inside the canonical repository path.

Refusals exit with code 3 and print guidance; successful verification prints a short confirmation.

## Provisioning probes

`provision` checks the running selected clone with read-only probes only. There are no installers or root actions. Missing prerequisites are reported and make the command exit non-zero without changing the guest:

- non-root guest user with passwordless `sudo -n`;
- `git`;
- Node.js 26.4 or newer with npm, npx, and `--experimental-strip-types` support;
- .NET SDK 11.0.101 at an absolute path;
- Chrome (GUI harness discovery order, including macOS application paths and Linux paths) with Playwright installed globally;
- `xcodegen`.

Every probe is audited as a provision step with a satisfied or missing outcome.

## Installed-panel suite

`run --suite installed-panel` verifies the installed Desktop host in the guest and must never run against the host. The maintained selected guest is an arm64 macOS 13 or later Tart clone with OpenCode Desktop 2.6.1; install the app first by following [macOS guest provisioning](testing-tui-harness.md#macos-guest-provisioning). Earlier Ubuntu 26.04 guest notes and results are historical and are not a current proof or a required guest.

The full suite has passed live on a macOS 26.6.2 arm64 guest with OpenCode Desktop 2.6.1. The standalone `installed-panel probe` command has no live run of its own; the suite performs the same checks before it starts. The installed-panel suite uses the C# runner isolation guard. On Linux, a matching DMI vendor phrase, a supported hypervisor file, or a hypervisor CPU flag can satisfy the kernel-signal check. Run attestation is still required. See [the isolation guard](#isolation-guard) for the shared isolation checks. Historically, no live pass was recorded on an Ubuntu guest, and the Linux guard behavior above describes that historical guest path rather than a current proof or required guest.

## Installed-host spawn suite

`run --suite e2e` also runs `plugin/test/e2e/spawn-host.test.tsx`, which checks the installed task-agent broker against a real served host. The harness requires the provisioned macOS guest app at `/Applications/OpenCode.app` with `Contents/Resources/opencode-cli` version `2.6.1`; it fails rather than skips when the app or version is absent and never falls back to the host. See [macOS guest provisioning](testing-tui-harness.md#macos-guest-provisioning).

Before launching the scripted loopback model or the host, the harness verifies the disposable-VM isolation guard. It then installs the committed checkout into an isolated `HOME` and XDG profile with `install.sh`, checks the installed plugin, engine, and skills with `install.sh --verify`, starts `opencode-cli serve` on loopback with a scripted model, and drives real Fleet sessions. The scenario covers parent identity, role placement and permissions, replies, active liveness, concurrent spawns, rejected dispatch, raw subagent input keys, and leaves the installed artifacts under `artifacts/e2e/spawn-host`. Like the other e2e scenarios, it runs only through the guarded VM runner and never on the host.

## Run receipts

A run receipt is a signed statement that a run's suites passed, its artifacts were collected, and its guest state was removed, for one task and one commit. `receipt verify` checks one offline, without a virtual machine, a policy file, or git.

### Current state

Publishing is opt-in and not yet usable from the shipped runner: it has no source of screenshot artifacts. Setting `OC_FLEET_VM_SIGNING_KEY` therefore makes `run` refuse with an error before anything boots; leave it unset. A build that does have a source also requires `--commit SHA` and `--task ID`, checked before anything boots. The publisher and the verifier are complete, so receipts can be verified as soon as a source is added.

### Verifying

```text
oc-fleet-vm receipt verify DIR --pin FILE
```

`DIR` is the `receipt` directory of a run (`<artifacts>/<run-id>/receipt`) or a copy of it. `FILE` is the trusted PEM P-256 public key. Keep it outside `DIR` and outside the checkout you run the command from; a pin in either place is refused. `scripts/oc-fleet-vm.sh` changes to the repository root first, so pass absolute paths through it.

A valid receipt exits 0 and prints the run, task, head commit, suite, VM, and file count. Verification does not know which task or commit you expect, so a genuine receipt of another run also passes: compare the printed task and head with the ones you expect. A rejected receipt exits 1 with one of these codes, and a malformed command exits 2.

| Code | Meaning |
| --- | --- |
| `vm_receipt_pin` | The pin is missing, unreadable, misplaced, or not a P-256 public key. |
| `vm_receipt_missing` | The directory or a required file is missing. |
| `vm_receipt_io` | A file exists but cannot be read. |
| `vm_receipt_unsafe_entry` | An entry is a symbolic link or has the wrong type. |
| `vm_receipt_size` | A file is empty or over its size limit (64 KiB per JSON document, 16 MiB per artifact). |
| `vm_receipt_signature` | The signature does not match the pin. |
| `vm_receipt_schema` | Unknown schema or version, or an unknown, repeated, missing, null, or mistyped field. |
| `vm_receipt_binding` | The signed task ID or head commit is malformed. |
| `vm_receipt_task` | `run` only: a signed receipt was requested without a well-formed `--task`. |
| `vm_receipt_selection` | The selection file differs from the signed digest. |
| `vm_receipt_teardown` | The receipt does not state a verified teardown. |
| `vm_receipt_mismatch` | The receipt and selection name different runs or VMs. |
| `vm_receipt_files`, `vm_receipt_name` | The file list is empty, longer than 32, or has an unsafe, role-less, or repeated name. |
| `vm_receipt_unexpected` | The directory holds something the receipt does not list. |
| `vm_receipt_digest` | An artifact differs from its signed length or digest. |
| `vm_receipt_content` | An artifact is not a PNG image. |

### Format (version 2)

A receipt directory holds exactly:

- `receipt.json`: `schema` (`oc-fleet.vm-receipt`), `version` (2), `runId`, `suite`, `vm`, `completedAtUtc`, `teardownVerified`, `selectionSha256`, `files` (each with `name`, `length`, `sha256`), `taskId`, and `headSha`.
- `receipt.sig`: a DER ECDSA P-256 signature with SHA-256 over the exact bytes of `receipt.json`.
- `selection.json`: `schema` (`oc-fleet.vm-selection`), `version` (1), `runId`, `driver`, `base`, `selected`, and `allowed`.
- `files/`: the listed artifacts. Names start with their role, `before` or `after`, use lowercase letters, digits, and inner hyphens, and end in `.png`.

`taskId` is `T-` followed by at least four digits (64 characters at most). `headSha` is 40 or 64 lowercase hexadecimal characters. Both come from the host command line (`--task` and `--commit`), never from the guest. The task ID is the operator's statement; the runner does not look it up.

A source of artifacts must take each name, and so its role, from its own capture step on the host, never from a file name the guest chose. `headSha` is always the commit the run was for, also for a `before` image that was rendered from the base code.

### Signing

`OC_FLEET_VM_SIGNING_KEY` names an unencrypted PEM P-256 private key. The path must be absolute, must not be a symbolic link, must resolve outside the project and the workspace, and on macOS and Linux must be accessible to its owner only (`chmod 600`). The key is checked before the VM boots.

The receipt is published after teardown succeeds and before the VM stops. It is written to a temporary sibling, verified, and renamed into place; an existing receipt is never overwritten. A run that fails, or cannot publish, exits nonzero and publishes no receipt.

### Limits

- The parent directory is not flushed after the rename, so a power loss can lose a just-published receipt. A killed process can leave a temporary `.receipt-*` directory, which is never a valid published receipt.
- The receipt says nothing about whether the VM stopped afterwards, and `run.log` is not signed.
- Any process running as the same user can read the signing key.
- The runner builds against the core library, including its database packages. A guest build of the runner, as the installed-panel suite performs, must restore them; this has succeeded in a live macOS guest and is unverified in a Linux guest.

### Trying the verifier

This builds a receipt by hand with `openssl` and verifies it. Run it from the repository root.

```sh
demo="$(mktemp -d)"
mkdir -p "$demo/receipt/files"
openssl ecparam -name prime256v1 -genkey -noout -out "$demo/key.pem"
openssl ec -in "$demo/key.pem" -pubout -out "$demo/pin.pem"
printf '\211PNG\r\n\032\n\001' > "$demo/receipt/files/after-panel.png"
sha() { openssl dgst -sha256 -r "$1" | cut -d' ' -f1; }
printf '{"schema":"oc-fleet.vm-selection","version":1,"runId":"demo","driver":"tart","base":"ui-test-base","selected":"demo-vm","allowed":["demo-vm"]}' \
  > "$demo/receipt/selection.json"
printf '{"schema":"oc-fleet.vm-receipt","version":2,"runId":"demo","suite":"e2e","vm":"demo-vm","completedAtUtc":"2026-01-01T12:00:00+00:00","teardownVerified":true,"selectionSha256":"%s","files":[{"name":"after-panel.png","length":9,"sha256":"%s"}],"taskId":"T-0001","headSha":"0123456789abcdef0123456789abcdef01234567"}' \
  "$(sha "$demo/receipt/selection.json")" "$(sha "$demo/receipt/files/after-panel.png")" \
  > "$demo/receipt/receipt.json"
openssl dgst -sha256 -sign "$demo/key.pem" -out "$demo/receipt/receipt.sig" "$demo/receipt/receipt.json"
bash scripts/oc-fleet-vm.sh receipt verify "$demo/receipt" --pin "$demo/pin.pem"
```

## Concurrency, recovery, and audit

- Each run acquires a unique ownership record keyed by the selected clone. Distinct runs on the same clone coexist and get distinct guest roots, temporary directories, and isolation channels; there is no global serialization.
- The power gate is held around the start decision (including deleting a stopped owned clone and starting a fresh one), the post-clear stop decision, and each stale record's acquisition and recovery during `recover`.
- `check` requires ownership before probing stale guest state; `exec`, `provision`, `recover`, and stale-run cleanup require the same started ownership receipt before any guest execution. Refusal leaves the run ownership record and guest state untouched.
- `recover` inspects stale ownership records for the selected clone, leaves active runs untouched, exclusively acquires one stale record at a time while holding the power gate, verifies the guest agent and cleanup state through the trusted channel, removes only that run's guest state, writes the recovery verdict, and clears the record only after the verdict. If a stopped clone's stale record cannot be cleared, `recover` keeps it cleanup-pending; inspect the guest and remove the stale record manually from the host-local registry before replacing the clone.
- A stale ownership record is still recoverable when its per-run channel directory is provably absent. `recover` accepts absence only after the trusted channel root passes ownership and mode checks, listing that root succeeds without the run entry, and the run directory itself fails both existence and symlink checks. It then skips hold-marker checks, still verifies that no agent for the run is alive through the agent pid record and process listing, and runs cleanup, which reaps any other run-owned guest processes and removes the run's guest state before clearing the record. A missing or untrusted channel root, a failed parent listing, a listed entry that cannot be inspected, a symlink, a non-directory or guest-writable child, and a live agent, marker, or cleanup hold all keep the record cleanup-pending. A missing channel root (for example after a reboot) intentionally remains pending rather than being treated as absent; a later run recreates the channel root, after which `recover` can clear the record.
- Cleanup holds and pending installed-panel teardown keep the ownership record and guest state; `recover` reports them as pending instead of clearing them. If a per-run channel directory vanished, any installed-panel cleanup hold stored inside it vanished with it, so recovery treats the hold as absent and removes that run's retained state only after the remaining process and ownership checks pass. If cleanup cannot verify process ownership, the record stays cleanup-pending for a later retry.
- Run cleanup reaps the run's guest processes before removing any of its paths. A process belongs to a run when its exact `OC_FLEET_UI_ISOLATION_RUN=<runId>` environment entry matches or, when no run marker is present in its environment, one of its NUL-delimited argv operands or option values is the run's temporary or workspace directory path or a descendant path, including the `/private`-prefixed form of a `/tmp` path when the guest `/tmp` is a symlink to `/private/tmp`, as it is on macOS. Marker text that merely appears in argv is not environment ownership, an argument that only starts with the path plus other text is not a path match, and an environment entry naming a different run vetoes the argv path fallback. Process name, user, and age are never used. The cleanup assembles its full paths from separate root and run id pieces at run time so its own command line never carries them and cannot match itself, and it excludes itself and its ancestors. A C# ownership probe executed through the existing guest shell port reads NUL-delimited environment entries and arguments from `/proc/PID/environ` and `/proc/PID/cmdline` when `/proc` is present and otherwise from the macOS kernel process-arguments buffer (`KERN_PROCARGS2`); it never splits space-rendered `ps` output for ownership and does not depend on Perl. A failed environment or argument read is not treated as a non-match and fails closed unless the process id is confirmed gone. Removing the staged probe is repeatable, so a transient guest control-connection failure retries it up to three attempts in total. It rechecks ownership immediately before TERM and again before KILL after a bounded wait, repeats the scan-and-signal round once more to catch processes spawned while waiting, and verifies no owned process remains. It prints only `reaped=N remaining=M` counts, never environments. A process-listing, environment-read, or ownership-check failure, or a surviving owned process, exits nonzero before deleting anything so the temp directory and ownership record remain for a retry; repeating cleanup after success is safe.
- Install or deploy the Release runner together with its `reapprobe` directory. Cleanup sends the built probe and its runtime configuration through the guarded driver using stdin, validates the bytes in a private root-owned staging directory, and runs the probe with the guest .NET runtime. It does not compile source in the guest. A missing or invalid payload fails cleanup without removing run state. Only whole absolute operands and valid `--name=value` options before `--` can establish path ownership; traversal and symlink escapes do not qualify.
- Every guest suite command sets `MSBUILDDISABLENODEREUSE=1`, `DOTNET_CLI_USE_MSBUILD_SERVER=0`, and `UseSharedCompilation=false` so concurrent or successive runs never share reusable build servers or compiler servers. Retained installed-panel state and the read-only `check` and `verify` probes send no signal and delete nothing.
- Audit logs are JSONL records under `.fleet/vm-audit/<runId>.jsonl` with intent before dispatch and result afterwards. Secrets and authorization values are redacted. When the primary audit log fails for stop, stop-verify, delete, agent-stop, run-cleanup, or run-cleanup-probe (the steps that stage, validate, and remove the cleanup ownership probe), the record is written to the per-run recovery audit file so teardown evidence is retained. Only the post-stop status query uses the recovery-eligible `stop-verify` action; ordinary status queries use `state` and are not recovery-eligible, so an audit failure refuses dispatch before the process runs. The run recovery log reserves the stop operation before boot so teardown evidence survives a primary audit failure.

## Verification

Run the VM runner test suite in Release:

```sh
dotnet test tests/OcFleet.VmRunner.Tests -c Release
```

Coverage and repository guardrails are enforced by the repository CI commands documented in `docs/COVERAGE.md`, including 100% line, branch, and method coverage for the runner and the static guardrail tests that keep process spawning, `tart-ui` access, and provisioning probes inside their owned adapters.

The static guardrail tests also enforce the repository scanner contract for removed hypervisor backends. The scanner checks tracked symlink names and stored link text without following link targets, validates each ancestor directory without following links, and its executable ancestor-walk code must check a non-null `DirectoryInfo.LinkTarget` and skip before reading `DirectoryInfo.Attributes` on the same ancestor, so a symlinked parent cannot cause a referent metadata probe. A source contract test rejects comments, token-only mentions, guards in other methods, guards on a different receiver, attribute reads before the guard, and guards that do not dominate the read; it also fails closed on jumps such as `goto` or `switch` in the inspected ancestor-walk methods because the analyzer cannot prove that a jump cannot bypass the guard. It rejects `#if`, `#elif`, `#else`, and `#endif` directives, including those with leading whitespace, in or enclosing the inspected ancestor-walk methods because it does not evaluate preprocessor symbols, while directive-like text inside comments and literals is ignored. Method boundaries for the contract are located in offset-preserving masked source, so a brace inside a comment or literal cannot end the inspected method early and hide a later directive or attribute read. Directive matching and comment masking recognize every C# line terminator (CR, LF, CRLF, NEL, U+2028, and U+2029), so a directive cannot hide behind a non-LF line start. The filesystem regressions cover tracked files beneath a symlinked parent, including a forbidden tracked child name that is reported before ancestor resolution without reading through the link.

### Opt-in selected-clone transfer smoke

The automated tests pin copy-in and copy-out argument construction and archive handling, but they do not prove live transfer bytes or stop timing against a running clone. On a stopped or absent allowlisted clone with valid `.fleet/vm-targets.json` in the repository root, an operator can opt in to one dependency-free transfer smoke from a scratch checkout. The smoke reuses the `coverage` suite slot only as a carrier for a marker round trip; it does not run the repository coverage suite, does not exercise Vitest or c8, and does not establish the coverage gate. An idle but already-running clone is reused rather than started and is not stopped at teardown, so it cannot prove stop timing.

`--skip-setup` omits `npm ci`, and workspace copy-in excludes `node_modules`, `plugin/node_modules`, `coverage`, `plugin/coverage`, and `artifacts`. The scratch fixture therefore supplies a `plugin/package.json` whose `test:coverage` script only copies a binary marker from the non-excluded `vm-smoke/` directory into `plugin/coverage`; it needs npm but no installed dependencies:

```sh
scratch="$(mktemp -d)"
artifacts="$(mktemp -d)"
git archive HEAD | tar -x -C "$scratch"
mkdir -p "$scratch/vm-smoke"
printf 'OC-FLEET-SMOKE\000\001\377\n' > "$scratch/vm-smoke/marker.bin"
cat > "$scratch/plugin/package.json" <<'JSON'
{
  "name": "oc-fleet-vm-smoke",
  "private": true,
  "scripts": {
    "test:coverage": "mkdir -p coverage && cp ../vm-smoke/marker.bin coverage/marker.bin"
  }
}
JSON
bash scripts/oc-fleet-vm.sh run --workspace "$scratch" --suite coverage --skip-setup --artifacts "$artifacts"
run_id="$(ls "$artifacts")"
cmp "$scratch/vm-smoke/marker.bin" "$artifacts/$run_id/plugin/coverage/marker.bin"
```

Verify the successful stop and stop-verify result records in the primary audit `.fleet/vm-audit/<run-id>.jsonl`; stop records go to `$artifacts/$run_id/recovery-audit.jsonl` only when the primary append fails, so use the recovery file as the fallback for stop entries when that happens. Confirm `cleanup=stop` in `$artifacts/$run_id/run.log` with the clone stopped. A byte mismatch, missing returned marker file, absent successful stop or stop-verify result, or kept clone fails the smoke. Do not pass `--keep`; the run must stop the clone on teardown.

This smoke requires a stopped or absent allowlisted clone and live guest transfer, so it stays opt-in; automated argv tests do not claim verified transfer or stop timing. For repository coverage acceptance, run the unmodified checkout with `bash scripts/oc-fleet-vm.sh run --suite coverage`; the runner executes `npm run test:coverage` in the guest and copies the merged coverage report into the run's ignored evidence directory under `artifacts/ui-vm/<run-id>/`, which must be retained with the run's audit and teardown records. A marker transfer smoke is not a substitute for that full coverage run.

### Opt-in selected-guest integration test

The selected-guest integration test is an opt-in true external-boundary check against the selected clone. It launches the shipped Release executable `src/OcFleet.VmRunner/bin/Release/net11.0/OcFleet.VmRunner` as `exec -- printf %s <unique marker>` and asserts both a zero exit and that the executable's standard output contains the generated marker, so a help path or an entry point that drops the guest command cannot pass. It requires the durable ownership receipt and therefore needs a running, owned clone: start one with `oc-fleet-vm run --keep`, or reuse a clone that a normal run has already started. Build the runner in Release before running the test so that executable is current. The ownership receipt is bound to the resolved `TART_HOME`, so the test passes `TART_HOME` from the host environment to the executable; the live invocation must set the same receipt-bound `TART_HOME` that the runner used to create the receipt and read the clone identity, because an unset or different value resolves another Tart home and fails closed without an ownership receipt. Set `RECEIPT_BOUND_TART_HOME` to the quoted receipt-bound home path before running the command, then pass it as `TART_HOME` with `OC_FLEET_VM_INTEGRATION=1` to run it; without the opt-in flag it returns without touching any clone. Run only this test in Release:

```sh
RECEIPT_BOUND_TART_HOME="/path/to/receipt-bound-tart-home"
TART_HOME="$RECEIPT_BOUND_TART_HOME" OC_FLEET_VM_INTEGRATION=1 dotnet test tests/OcFleet.VmRunner.Tests -c Release --filter "FullyQualifiedName~SelectedAssignedGuestIsHeadlessAndAcceptsACommandWhenOptedIn"
```

The non-default forwarding path is also covered by the always-on collaboration regression `SelectedGuestExecForwardsNonDefaultTartHome` in the same test class. It arranges a temporary absolute Tart home distinct from the default `~/.tart`, a matching started receipt and clone identity in a temporary workspace, and scripted Git and Tart responses on the owned process port, then calls `CliApplication.Run` in-process with the forwarded environment once and asserts success, the selected guest exec request, and the exact `TART_HOME` on every recorded Tart request. It needs no live VM and is not gated by `OC_FLEET_VM_INTEGRATION`; run it with:

```sh
dotnet test tests/OcFleet.VmRunner.Tests -c Release --filter "FullyQualifiedName~SelectedGuestExecForwardsNonDefaultTartHome"
```

A clone kept with `oc-fleet-vm run --keep` remains running after this check because kept runs leave the clone untouched. Do not stop a clone with a guest-wide shutdown through generic `exec`: `exec` checks the ownership receipt but does not acquire the per-selected-clone power gate or inspect active run leases, so a guest shutdown can terminate another active run sharing the clone. Teardown must use the runner's power-gated stop path. A normal (non-`--keep`) run that started the clone stops it at teardown only after acquiring the per-selected-clone power gate, verifying that its ownership record is cleared, that no other active run exists, that no unresolved ownership records remain, and that a matching ownership receipt is present, and it then verifies the stopped state with `stop` and `stop-verify` audit records. To get that guarded stop for this check, run the opt-in test while a normal run that started the clone is active (for example, start the coverage or board suite without `--keep` and run the opt-in test before that run finishes), so its teardown stops the clone after the check; otherwise reuse the kept clone for later guarded runs. Confirm the stopped state with `oc-fleet-vm check`, the ownership receipt state, and the `stop` and `stop-verify` result records in the audit log; `oc-fleet-vm provision --plan` requires a running owned clone, so it cannot confirm a stopped clone.
