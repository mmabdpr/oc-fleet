# Isolated VM runner and board guard

Part of the [testing guide](TESTING.md). All real UI, end-to-end, and
screenshot-capture tests run only inside the single selected, assigned test VM;
generic hosted CI runs headless suites only. The repository ships one C# .NET
tool in `src/OcFleet.VmRunner`, consistent with the core engine.
`scripts/oc-fleet-vm.sh` is a thin wrapper; CI, docs, and board scripts invoke
only this tool. There is no secondary script runtime and no alternate VM backend.

## Commands

- `check` reads and validates the local VM policy and driver, then reports the
  selected VM's run ownership records read-only without booting a VM or changing
  any record. Active runs are reported and left untouched; stale runs are
  reported with a read-only guest probe. It exits 0 after a successful policy and
  driver check.
- `run --suite <e2e|visual|coverage|all|board|installed-panel>` runs the suite inside the
  selected assigned VM with durable evidence under `artifacts/ui-vm/<run-id>/`.
  Multiple runs with distinct run ids can run concurrently on the same VM with
  isolated per-run resources.
- `recover` clears stale per-run ownership records that failed runs leave behind,
  but only for runs whose exclusive record it can acquire and only after the
  guest proves no agent is alive or stops the stale run's agent (see "Recovering
  from a stale ownership record"). Records held by active runs are reported and
  left untouched, and `recover` exits 0 when only active runs remain.
- `exec -- <command...>` runs one command in the selected VM.
- `provision [--plan|--dry-run|--apply]` plans (default) or installs the guest
  prerequisites in the selected VM; see "Provisioning the selected VM".
- `guard --surface <name>` enforces host fail-closed isolation for board launch,
  measurement, and packaged smoke paths.
- `coverage <directory>` enforces 100% line, branch, and method Cobertura
  coverage for all expected assemblies.
- `trx-count <directory>` counts executed TRX tests for CI zero-test guards.
- `board launch-check`, `board measure`, and `board package` implement the native
  board app window checks, measurements, and deterministic packaging.

## Selected VM policy and allowlist

The VM policy is local, gitignored configuration at the main project root:
`.fleet/vm-targets.json`, shaped
`{"driver":"parallels","selected":"<assigned VM>","selectedId":"<assigned VM UUID>","allowed":["<assigned VM>","<assigned VM>","<assigned VM>"]}`.
The tool loads the file without an existence probe; a missing, unreadable, or
invalid policy is a denial. The selected entry must match exactly one of the
three allowlisted assigned VM names, the driver must be `parallels`, and
`selectedId` must be the UUID assigned to that VM. No other VM name, target
override, clone, provisioning, deletion, discovery listing, alternate backend, or
host UI process can reach the Parallels adapter. Target-selection options such as
`--driver`, `--base`, `--vm`, `--target`, `--clone`, `--provision`, `--delete`,
and host UI flags are refused before any configuration or process dispatch.
Keep user-specific VM names and logs in gitignored local state; tracked files use
placeholders only.

## Policy template, migration, and dry run

Create `.fleet/vm-targets.json` (gitignored, machine-specific; never commit it)
from this placeholder-only template:

```json
{
  "driver": "parallels",
  "selected": "<assigned VM name>",
  "selectedId": "<assigned VM UUID>",
  "allowed": ["<assigned VM name>", "<assigned VM name>", "<assigned VM name>"]
}
```

Find the UUID with `prlctl list -a --info --json` and copy its `ID` value
(without braces) into `selectedId`.

Migration: a policy written before `selectedId` existed is denied with "VM policy
must bind the selected VM UUID in selectedId". Add the `selectedId` field; no
other change is needed.

Validate without starting anything:
`bash scripts/oc-fleet-vm.sh run --suite e2e --dry-run`. It loads the policy
through the same allowlist guard, prints `policy ok` with the selected VM name
(never the UUID), and exits 0 without contacting Parallels; a problem exits 2.

The runner drives only the already-provisioned selected VM; it never creates,
clones, hardens, or destroys VMs. Before boot it queries Parallels by the
assigned UUID from trusted local policy and verifies the exact ordinal name, the
UUID, and the headless/no-sharing settings from structured
`prlctl list --info --json` output; a missing or mismatched UUID, duplicate
same-name result, enabled sharing channel, host location, or non-headless startup
view is refused before boot.

## Owned ports, audit trail, and guest attestation

Parallels and OS process execution sit behind narrow owned ports in
`src/OcFleet.VmRunner`. Only `SystemProcessPort` spawns host processes; the
Parallels adapter accepts typed operations for the selected target and never
passes raw CLI input through. Fake-process and fake-`prlctl` tests cover argument
contracts, environment and standard-input forwarding, socket transport, and
refusal paths. An opt-in headless integration test runs only when
`OC_FLEET_VM_INTEGRATION=1` and verifies the selected VM from local policy.

Every VM run writes per-run JSONL audit records under the gitignored
`.fleet/vm-audit/<run-id>.jsonl`. Intent is appended and flushed before dispatch;
the result follows with UTC timestamp, run id, VM, action, sanitized command,
exit code, duration, output, and failure. Whole credential and
`Authorization`/`Proxy-Authorization` header values, tokens, and URL user info
are redacted. If an audit append fails, the VM operation is not dispatched.
Before boot, a recovery record reserving the stop is flushed to
`recovery-audit.jsonl` in the run evidence directory; while the primary sink is
unavailable, teardown intent and result fall back to that file so the VM is still
stopped. The audit path and evidence contain no product state writes.

The guest-side isolation guard requires the `OC_FLEET_UI_ISOLATION=vm` marker (no
other value), kernel-reported virtualization, an absolute root-owned Unix
isolation channel socket in a directory the non-root user cannot write, and a
live nonce handshake whose attestation matches the fresh challenge, run id, and
physical repository path. The runner starts the root-owned channel in the guest
and proves it with the same guard before any suite runs. Real UI suites and the
full plugin coverage gate run only through this gate; hosted CI jobs never
authorize a hosted UI route.

## Suites, evidence, and baseline updates

`run` supports:

- `--suite e2e` (default): `npm run test:e2e` in `plugin`.
- `--suite visual`: `npm run test:visual`.
- `--suite coverage`: `npm run test:coverage` (includes real UI suites).
- `--suite all`: e2e then coverage.
- `--suite board`: native board app launch check, measurement, and packaged smoke
  launch; setup dependency installation is skipped.
- `--suite installed-panel`: provisions nothing, but verifies the installed
  OpenCode Desktop package and drives the installed Fleet panel click-through in
  an isolated guest profile; setup dependency installation is skipped. See
  "OpenCode Desktop and installed-panel verification".
- `--skip-setup` omits `npm ci`; `--keep` leaves the selected VM running.

Evidence goes to a fresh `artifacts/ui-vm/<run-id>/` with `run.log`,
per-command `.stdout.txt`/`.stderr.txt` under `commands/`, and available copies
of `artifacts/e2e`, `plugin/coverage`, `plugin/test/e2e/visual/artifacts`,
`artifacts/board-prototype`, and `artifacts/installed-panel`. Reusing an evidence directory is refused. Each run
uses its own guest workspace, channel directory, temporary directory, log, and
agent process record, so concurrent runs on the same VM do not share workspace,
channel, temporary, log, or agent process-record paths and each run gets its own
`TMPDIR`. Port and home-cache isolation are not provided by the runner. Teardown
stops the run's own attestation agent, removes only that run's exact guest paths
(never a glob), and clears the run's ownership record only after the agent stop
is verified and the guest state is removed. When the launch outcome is unknown
(a timed-out launch, a launch failure without a registration report, or a
thrown guest exec), a missing agent pid record fails closed: teardown keeps the
ownership record, skips guest cleanup and VM stop, and reports a teardown
error. When the launch outcome is known, a missing pid record is accepted only
if no process carries the run marker, so repeating a verified stop is
idempotent.
Teardown stops only a VM the runner started or resumed itself (a VM that was
already running is left running, including one found running after a failed
start or resume command, which is logged as `start_recovered`), and only when
`--keep` is not set, this run's ownership record was cleared successfully,
no other active run record exists, and no cleanup-pending ownership record
remains for the selected VM; it does so after suite, collection, or log
failures. If clearing the run's own record fails, the VM is not stopped and the
run reports teardown failure with `cleanup=stop_skipped_uncleared_record`.
When another run's ownership record is still present, including a stale or
cleanup-pending record whose lease has already been released, the VM is not
stopped and the run logs `cleanup=stop_skipped_pending_cleanup`. The start
decision and the post-clear stop decision are serialized by the per-VM power
gate described below.

Reviewed visual baseline updates run only through
`bash scripts/oc-fleet-vm.sh run --update-baselines --review-note "..."` with a
trimmed note of at least 12 characters; the note cannot be combined with
`--suite board` or `--suite installed-panel`. Baselines are copied back only after the whole run succeeds. The
review manifest records only file hashes and is not visual evidence. When a
layout change adds keys, the VM visual gate rejects stale baselines until the
layout snapshots, screenshots, and manifest are regenerated together through this
runner; never hand-edit baseline JSON or manifest hashes. See
[visual regression](testing-visual-regression.md#running-the-gate-and-updating-baselines).

## Concurrent runs and active-run safety

The selected VM can host more than one test run at a time. Each run has a unique
run id and its own host-local ownership record, and the runner never takes a
VM-global exclusive lock, so distinct runs are bounded only by real VM capacity.
Guest resources are isolated per run: workspace
`/tmp/oc-fleet-ui/<run-id>/repo`, root-owned channel directory
`/var/run/oc-fleet-ui-isolation/<run-id>` holding the socket, ready file, pid
record, and the installed-panel cleanup hold and staging files, a per-run
temporary directory `/tmp/oc-fleet-ui-tmp-<run-id>`
exposed to suites as `TMPDIR` so snap-confined browsers can create their
profiles inside it, plus the agent log
`/tmp/oc-fleet-ui-attest-<run-id>.log`. Pass `--guest-root` (for example
`/var/tmp/oc-fleet-ui`) to place per-run workspaces on a larger guest
filesystem when the default `/tmp` tmpfs cannot hold two concurrent
dependency installs; the temporary directory and channel paths remain under
`/tmp` and `/var/run` so browser confinement is unchanged. The runner trims
trailing slashes and rejects any other unsafe `--guest-root` value before it
creates an ownership record. A valid guest root is stored in the run's
ownership record as one `guest_root=<path>` line, so recovery and a later start
sweep remove the workspace under the root that run actually used. The runner
makes the shared `/var/run/oc-fleet-ui-isolation` root traversable for the
non-root test user even when the root umask would create it restrictive. `check` and `recover`
classify records read-only: an active record is reported and its agent is never
signalled, stopped, or cleared, while only a stale record that recovery
exclusively acquires can be stopped and removed. A run stops the selected VM
only when it started or resumed that VM itself, its own ownership record was
cleared, and no other active or cleanup-pending run ownership record remains.
A short-lived per-VM power gate serializes only the run start decision (power
state read plus start or resume) and the teardown stop decision (post-clear
active-run and remaining-record checks plus stop); it is released before guest
work, so it does not serialize suites or agents. A concurrent run that arrives
while another run is deciding to stop waits on the gate and re-reads the power
state after the stop, instead of starting on a VM about to be stopped.

Clearing an ownership record treats an already missing path and proven contention
with another clearer as cleared, while permission and other I/O failures still
fail closed.

A stale record observed while the VM is stopped is not cleared blindly: it stays
cleanup-pending and exits 0 without guest commands, because the guest cannot be
inspected while stopped. When the VM is running again, recovery or a new run's
start sweep exclusively acquires that stale record, reads and validates its
recorded guest root, and removes only that run's exact guest paths (workspace
under the recorded root, channel directory, temporary directory, and log; never
a glob) before clearing the record. A record clears on a running VM only when
its trusted per-run channel directory survives and the existing checks pass; if
cleanup fails, the record is kept for a later attempt. After a guest boot,
volatile `/var/run` loses the per-run channel directory, so a stale record from
any suite in that state never clears through `recover` or a run start sweep: it
stays cleanup-pending until manual recovery and keeps blocking automatic
power-off. To recover it manually, keep the VM running, confirm no run-owned
process remains, restore the missing parent `/var/run/oc-fleet-ui-isolation` and
the per-run channel directory empty, both root-owned and mode 0755, then run
`recover` (see
[Recovering from a stale ownership record](#recovering-from-a-stale-ownership-record)).
A running-VM record with a missing, empty, truncated, malformed, unreadable, or
unsafe guest root keeps the record, sends no guest command, and reports the run
id so an operator can check the guest and remove the record manually.

## Board app native window checks

The scripts in `apps/board-prototype/scripts` wrap the C# tool:

- `scripts/launch-check.sh` builds the app and fixture, seeds temporary boards,
  launches the real native window in default and filtered/detail states,
  validates ready payloads and clean exits, checks decoded screenshot palettes
  and dimensions, confirms the two renders differ, and runs the refresh smoke
  (unchanged ready payload, mutated 9-card board, missing-board error state)
  without recreating the database. It writes normalized `ready.json` and
  screenshots only when their bytes differ.
- `scripts/measure.sh` publishes framework-dependent and self-contained Release
  artifacts under `BOARD_PROTOTYPE_ARTIFACTS` (default
  `apps/board-prototype/artifacts`), removes stale outputs, measures startup,
  settled idle, and 1 Hz active refresh, writes footprint and runtime
  measurements, and leaves the outputs for evidence collection.
- `scripts/package.sh` builds versioned self-contained archives for macOS, Linux,
  and Windows runtime identifiers from the locked solution, writes a
  deterministic manifest and `SHA-256` checksum file, verifies archives, and
  optionally smoke-launches the packaged host executable.

All three require the guest isolation guard before any build, seed, measurement,
or launch; a host invocation fails closed with an isolation message.

## Provisioning the selected VM

The real UI and coverage suites need Node.js 26.4 or newer built with TypeScript
support (some distribution builds report a new enough version but fail with
`ERR_NO_TYPESCRIPT`, so the node step installs the checksum-verified official
build into `/usr/local`), with npm and npx,
git, the .NET SDK (see below), a Chromium or Chrome executable, and a non-root guest user that can run
commands as root without a password (the runner's documented privileged
execution). `provision` installs them in the selected assigned VM only, after
the same gate order as every other verb: policy allowlist, tool check, then
isolation verification. A failed gate means no guest call is made.

```sh
bash scripts/oc-fleet-vm.sh provision            # plan: probes only, no guest changes
bash scripts/oc-fleet-vm.sh provision --apply    # run the missing steps as root
```

The VM must already be running and `selectedId` must be present in
`.fleet/vm-targets.json`; the operator adds it, the tool never discovers it.
Each versioned, ordered step (privileged user, git, Node.js with npm, .NET SDK, browser)
probes as the guest test user, runs its action as root through the driver's
root port (an exec against the pinned UUID as the root account, never `sudo`),
then probes again; satisfied steps are skipped, so the command is safe to
re-run after a partial failure. Packages come from the guest distribution's
package installer, except Node.js and the .NET SDK, which come from official release archives;
a version that is too old, or a build without TypeScript support, fails the re-probe. Every step
is written to the run audit log under `.fleet/vm-audit/` with its outcome,
exit code, duration, and redacted output. No credential is read or printed.
Verify afterwards with `exec -- node --version`, `exec -- git --version`, and
`run --suite coverage --dry-run`.

### The .NET SDK in the guest

The isolation channel proof runs `dotnet run --project src/OcFleet.VmRunner ... guard`
inside the guest, building the checkout under test, so the guest needs the exact SDK
pinned by `global.json` (`11.0.101`, with roll-forward disabled).
The `dotnet` step probes for an absolute `dotnet` whose `--list-sdks` output
contains exactly `11.0.101` (previews and other 11.0.x SDKs are rejected). When it
is missing, the root action:

1. maps `uname -m` to `x64` or `arm64` and fails clearly on any other architecture;
2. installs `curl`, `ca-certificates`, `tar`, and the native dependencies
   (`libicu-dev`, `libssl-dev`) with `apt-get` when it is available;
3. downloads the pinned official archive over HTTPS into a temporary directory;
4. verifies the pinned per-architecture SHA-512 with `sha512sum -c` **before**
   extracting anything;
5. extracts into a staging directory under `/opt/oc-fleet`, then moves it to
   `/opt/oc-fleet/dotnet`, so a partial install is never probed;
6. links `/usr/local/bin/dotnet` and removes the temporary directories on exit.

The guest needs network access to `builds.dotnet.microsoft.com` during
provisioning, and to the NuGet feed when the proof restores packages. There is
no piped installer script. Existing VMs that do not already have `11.0.101` fail
the probe and must be reprovisioned with `provision --apply`; reverting the SDK
pin rolls back that requirement. To bump the SDK, take the version and the two
`linux-x64`/`linux-arm64` `tar.gz` SHA-512 values from the official release
metadata (`releases.json` of the 11.0 channel), update them in the catalog and
`global.json`, and raise the catalog version.

### OpenCode Desktop and installed-panel verification

The installed-panel suite requires the selected assigned VM to be Ubuntu 26.04
arm64 with the official OpenCode Desktop 2.6.1 arm64 package installed. Confirm
the allowlisted guest target and baseline tooling through the guarded runner:

```sh
bash scripts/oc-fleet-vm.sh check
bash scripts/oc-fleet-vm.sh exec -- cat /etc/os-release
bash scripts/oc-fleet-vm.sh exec -- dpkg --print-architecture
bash scripts/oc-fleet-vm.sh provision --apply
bash scripts/oc-fleet-vm.sh exec -- sh -c 'for tool in dbus-run-session git node npm dotnet; do command -v "$tool" || exit 1; done'
```

The probe expects `ID=ubuntu`, `VERSION_ID="26.04"`, `arm64`, and all five
commands on `PATH`. A wrong distribution or release fails with the expected and
observed `ID`/`VERSION_ID`. If `dbus-run-session` is missing, install only the
distribution package that provides it in the selected VM through guarded root
exec. Keep the local UUID binding in `.fleet/vm-targets.json`; never add a
target override.

Install the official OpenCode Desktop 2.6.1 arm64 release inside the selected
VM only after verifying the publisher SHA-256, asset size, and package metadata.
The release asset is `opencode-desktop-linux-arm64.deb` from the official
OpenCode Desktop `v2.6.1` release, SHA-256
`c4a496af7d469dcb0e0a9f6477b55ab9a51ceb762842de192bc785b92b7764f1`, size
145911728 bytes. Verify and install inside one guarded root exec so no shared
fixed path, second invocation, or retry can let an unverified file reach
`apt-get`. The command uses a fail-fast shell, restrictive umask, a root-owned
`mktemp -d` staging directory, an EXIT trap that removes the staged directory
on success or failure, and the canonical pinned URL. It verifies SHA-256,
bytes, package, version, and architecture on the staged file, then passes that
exact absolute path to `apt-get`; do not split verification and installation:

```sh
bash scripts/oc-fleet-vm.sh exec --as-root -- bash -lc '
set -euo pipefail
umask 077
stage=$(mktemp -d /var/tmp/opencode-desktop.XXXXXX)
test "$(stat -c %u "$stage")" = 0
cleanup() { rm -rf -- "$stage"; }
trap cleanup EXIT
deb="$stage/opencode-desktop-linux-arm64.deb"
curl -fL -o "$deb" \
  https://github.com/anomalyco/opencode/releases/download/v2.6.1/opencode-desktop-linux-arm64.deb
printf "%s  %s\n" "c4a496af7d469dcb0e0a9f6477b55ab9a51ceb762842de192bc785b92b7764f1" "$deb" | sha256sum -c -
test "$(stat -c %s "$deb")" = 145911728
test "$(dpkg-deb -f "$deb" Package)" = opencode
test "$(dpkg-deb -f "$deb" Version)" = 2.6.1
test "$(dpkg-deb -f "$deb" Architecture)" = arm64
apt-get install -y "$deb"
'
```

Confirm the installed package and non-root launcher paths with read-only guarded
commands, and retain their audit records:

```sh
bash scripts/oc-fleet-vm.sh exec -- dpkg-query -W -f='${Status}|${Version}|${Architecture}\n' opencode
bash scripts/oc-fleet-vm.sh exec -- sh -c 'test -x /usr/bin/opencode && test -x /usr/share/opencode/opencode-cli'
```

The package query must print `install ok installed|2.6.1|arm64`. The guarded
runner records run identity, UTC time, commands, outputs, exit codes, and
durations under `.fleet/vm-audit/`; keep the provisioning command outputs and
the later run id as audit evidence.

Run the installed-panel verification through the guarded runner from a clean
worktree at the commit under test:

```sh
bash scripts/oc-fleet-vm.sh run --guest-root /var/tmp/oc-fleet-ui --suite installed-panel
```

The suite resolves the short commit stamp, copies the checkout into the guest,
and runs the C# guest harness with `OC_FLEET_BUILD_STAMP`. The harness requires
an attested `installed-panel` surface before any profile setup or UI process,
then probes Ubuntu, arm64, package status/version/architecture, both executable
paths, and the required desktop/build tools read-only. It allocates a fresh
private profile under the attested guest run root, creates the isolated
temporary `HOME`/XDG profile and generic git workspace there, runs
`bash install.sh` and `bash install.sh --verify` with the commit stamp, and
starts an isolated loopback OpenCode server plus the installed Desktop launcher
as the non-root guest user under `dbus-run-session`, each in its own `setsid`
session verified against the tracked launcher PID:

- `/usr/share/opencode/opencode-cli serve --hostname 127.0.0.1 --port 0` with a run-local
  `OPENCODE_SERVER_PASSWORD` and `OPENCODE_DISABLE_MODELS_FETCH=1`.
- `/usr/bin/opencode --server <server-url> --directory <generic-workspace>` with
  `RUNE_DIRS_ROOT` set to the isolated profile, `OPENCODE_DRIVE=oc-fleet-installed-panel`,
  `OPENCODE_SERVER_PASSWORD`, and `OPENCODE_DISABLE_MODELS_FETCH=1`.

The harness writes the Drive instance manifest under the isolated XDG state
directory and drives the built-in OpenCode Drive loopback WebSocket interface
(handshake, snapshot/state observations, input, resize, and capture).
The handshake must report role `ui`, server `opencode-rune` version 2.6.1, the
required UI capabilities, and the image surface. In the generic workspace it
verifies plugin consent, opens a composer prompt to create a routed session,
then uses the Desktop command palette `Rename session` command to open the
session header rename input, replaces it with the deterministic title
`Greeting`, confirms with Enter, and observes the selected session tab; model
auto-titling and model availability are never required. Default `Tabs` layout,
missing board guidance naming `fleet_init`, board creation through the
installed engine's `tool` request for `fleet_init` (no model turn required),
task seeding through the installed engine followed by the harness choosing
`Check again` when it is still shown or waiting for and choosing `Refresh` when
that button has replaced it, populated columns, task detail overlay dismissal,
vertical column and horizontal board scroll via card element positions, Settings
selection of `Sidebar`, and the explicit popup and narrow popup behaviors. Every
side case reads the selected session
entry for its layout (selected `tab` for `Tabs`, selected non-tab sidebar entry
for `Sidebar`) and accepts its action and Fleet board title only outside
dialogs; the selected entry is a route proxy, not a URL. Popup cases read the
selected route before opening and after closing, scope the action and Fleet
board title to a `role=dialog` ancestor chain (including a self-titled dialog),
reject an unselected route title inside the dialog, and log
`popup_route=hidden` when no route title is present in the dialog. The narrow
popup route is read at the wide `Tabs` checkpoints before resizing and after
restoring the wide layout because the narrow titlebar does not expose a selected
tab entry. Route and dialog observations come from Drive `ui.snapshot` and focusability from
`ui.state` (`UiElement.Focusable`); expected constants are never logged. It
records exact read values for all five current cases:

```text
observed=tabs layout=Tabs route_source=selected-tab route_before=Greeting popup_route=hidden route_after=Greeting view=side action=Popup focusable=true surface=fleet-board viewport=1600x1000
observed=tabs-popup layout=Tabs route_source=selected-tab route_before=Greeting popup_route=hidden route_after=Greeting view=popup action=Side panel focusable=true surface=fleet-board viewport=1600x1000
observed=narrow-popup layout=Tabs route_source=selected-tab route_before=Greeting popup_route=hidden route_after=Greeting view=popup action=Popup only focusable=false surface=fleet-board viewport=760x900
observed=sidebar layout=Sidebar route_source=selected-sidebar-entry route_before=Greeting popup_route=hidden route_after=Greeting view=side action=Popup focusable=true surface=fleet-board viewport=1600x1000
observed=sidebar-popup layout=Sidebar route_source=selected-sidebar-entry route_before=Greeting popup_route=hidden route_after=Greeting view=popup action=Side panel focusable=true surface=fleet-board viewport=1600x1000
```

If Drive exposes no selected session entry, no rename input or confirmation
showing the selected tab titled `Greeting`, no dialog ancestor for the popup
action and title, or an unselected popup route title, the harness fails closed
with a `failure=` line and visible nodes; there is no label-only fallback.
Malformed Drive replies, including non-object response envelopes or invalid
error and message shapes, fail as typed installed-panel failures instead of
escaping through teardown.

Preflight attestation and guest package/OS/architecture/tool probes run before
the evidence directory or isolated profile is created. A preflight denial fails
with an error diagnostic and creates no `failure=` record or evidence files; the
harness still emits the no-launch teardown receipt so the runner can discard its
owned guest state. Failures after preflight (server or Drive readiness or
handshake, required UI nodes or observations, scroll or task-overlay checks,
`fleet_init` not creating the board, installed engine rejecting `fleet_init` or
seeded tasks, missing or invalid screenshots, malformed Drive replies, or
required evidence collection) are recorded in `run.log` with `failure=` and
`cleanup_error=` lines. If failure evidence itself cannot be written, the run
fails with `write run evidence failed` and still reports no success.

The harness writes `run.log`, `app.log`, `server.log`, `opencode.log` (when
present), and screenshots to `artifacts/installed-panel`, which the runner
collects into `artifacts/ui-vm/<run-id>/artifacts/installed-panel`. Review the
screenshots and observed lines before accepting the run; a screenshot or input
alone is not proof. Do not substitute host UI, another VM, a headless browser,
or fixtures for a failed installed-panel run.

If the guest default `/tmp` tmpfs is too small for the isolated plugin build,
pass `--guest-root /var/tmp/oc-fleet-ui` so the per-run workspace and temporary
profile live on the larger guest filesystem; this is the same option used above.

Before dispatching the installed-panel suite, the runner arms a durable guest
cleanup hold file `.oc-fleet-cleanup-hold` and its atomic staging file
`.oc-fleet-cleanup-hold.tmp` inside the root-owned per-run channel directory
`/var/run/oc-fleet-ui-isolation/<run-id>`, never in the guest workspace or owned
run directory. Both the channel directory and its parent must exist, be real
directories, be owned by root, and not be writable by group or other users
before the runner writes, removes, or probes either marker; an unconfirmed arm
does not dispatch the suite. The runner logs `cleanup_hold=armed` and accepts
only one exact `installed-panel: teardown=verified` receipt line on the guarded
suite command result, independent of the command exit code or `run.log`. A
timed-out, lost, absent, malformed, or conflicting receipt is unverified.
Verified teardown permits artifact collection, verified channel stop, hold
release, exact guest run directory removal, ownership-record clearing, and
normal VM stop handling even when the UI verification failed. An unconfirmed
hold arm or unverified receipt keeps the guest run directory and ownership
record, suppresses automatic VM power-off, and records
`cleanup=retained_unverified_teardown`; a present hold marker stays in the
trusted channel directory so recovery treats the run as cleanup-pending.
Artifacts are still collected best-effort and the isolation channel agent is
stopped independently; stopping the channel agent preserves the trusted channel
directory and hold/staging files. Only a confirmed hold arm that is followed by
verified teardown releases the hold before cleanup and record clearing, and a
failed or untrusted hold release also retains guest state, the ownership
record, and suppresses power-off.

Teardown closes the Drive client, copies the profile logs directly into
evidence, and stops only the tracked server and Desktop/dbus handles and the
members of their verified `setsid` sessions. Only a missing file or directory
from opening an optional log source means that log is absent; read or
destination write failures are recorded as cleanup errors, while disposal,
evidence collection, teardown, and safe temporary cleanup are still attempted
independently. Each session is revalidated from a fresh
`ps -eo pid=,sid=` listing, signalled with bounded polling, and required to have
an exited handle and empty member scan before it is reported stopped. Unknown
ownership, listing failure, timeout, signal failure, surviving members, or a
process-port startup failure when launching `ps` or the signal helper is
recorded per owned session so every other owned session is still attempted,
reported, and skipped; the run fails and `teardown=owned-service-stopped` and
the verified teardown receipt are emitted only after every launched session is
proven stopped. A failed teardown retains only that temporary
profile for diagnosis and still writes `run.log` with any primary failure and
`cleanup_error=` lines; a successful teardown removes only that temporary
profile. File operation failures in profile, UI, or evidence work are converted
to a failed run so cleanup still runs and the primary failure is retained; a
failed temporary directory removal is recorded as `cleanup_error=remove-temp`.
If failure evidence itself cannot be written, the run fails without reporting
success. The selected VM profile and installed package are left untouched. No
user config, session, or database outside the disposable guest profile is read
or modified, and layouts are selected through the Desktop Settings UI, never by
editing config or database files.

Rollback is manual and only after all active runs on the selected VM have
finished (the runner reports and leaves active runs untouched): remove only the
package introduced by this procedure through guarded root exec. The guarded
install's `EXIT` trap removes its private staging directory and `.deb` on both
success and failure, so no shared staging path remains to delete:

```sh
bash scripts/oc-fleet-vm.sh exec --as-root -- apt-get remove -y opencode
```

Do not remove baseline packages installed by `provision --apply`, and do not
roll back while another installed-panel run owns the VM. If an earlier
installed-panel run retained or left cleanup-pending guest state because its
teardown or trusted hold check could not be verified, resolve that run as
described under stale ownership recovery before removing the package.

### Transient guest exec failures

Parallels occasionally fails a guest `prlctl exec` with exit code 255 and the
message `PrlJob_GetResult: Invalid argument` even though the guest is healthy.
The runner and driver retry only read-only probes (the guest user and root
identity checks, the Node.js lookup, artifact path existence probes, and every
provisioning probe and re-probe) and
commands explicitly classified as idempotent run-state commands (dependency
installation, agent stop, installed-panel cleanup hold arm and release, and
per-run guest cleanup) when they fail with exactly
that exit code and message, up to three attempts in total with a short pause
between them. If the third attempt fails the same way, the last result is
reported unchanged. The agent launch is fail-closed: it is retried only after a
read-only check proves the run has no live agent, and an unknown launch outcome
keeps its ownership record. File copies, provisioning actions, suite runs, and
timeouts are never retried.

## Coverage gate and local tests

```sh
bash scripts/oc-fleet-vm.sh coverage artifacts/coverage
dotnet test tests/OcFleet.VmRunner.Tests/OcFleet.VmRunner.Tests.csproj -c Release
```

The checker requires every expected assembly, including the VM runner, to be
present and every included package, class, and method to reach 100% line, branch,
and method coverage. It skips only the documented generated EF compiled models
and source-generator `obj/` output. The VM runner suite covers policy/redaction
units, audit and orchestration collaboration, Parallels and process adapter
contracts, guest guard policy and socket transport, board launch/measure/package
behavior, and static guardrails keeping the active VM paths free of alternate
runtimes or unguarded process calls.

### Diagnosing a channel that never becomes ready

When the guest isolation channel does not become ready in time, the runner reads
the last 4 KiB of the agent's output log before teardown removes it. The
redacted tail is recorded in `run.log` between `agent_log_begin` and
`agent_log_end` lines (or as `agent_log=no agent output` when the log is
missing or empty), and a shortened single-line form is part of the error text.

### Diagnosing a VM that never becomes ready

Before copying the workspace or starting the isolation channel, the runner
probes basic guest command execution (`true`) for its bounded readiness window.
When every attempt fails, the readiness error reports the last probe's exit code
and timeout state, a redacted bounded single-line tail of its standard error,
and the result of one read-only root probe (`true` with the probe timeout) made
after the final attempt:

- Root probe succeeded: the guest tools respond, so check whether the guest test
  user is logged in. Guest commands run as the current user, which requires a
  live user session; log the test user back in, ideally enabling automatic
  login.
- Root probe failed: the cause is undetermined; check that the guest tools are
  installed and the guest agent is running.
- Root probe unavailable: the driver raised an error while probing as root; the
  readiness error is kept and the root probe is reported as unavailable.

A successful root probe is guidance, not a diagnosis: a bad user session or
guest tools that respond only to root can produce the same pattern. The runner
never repairs, restarts, or stops a running VM on a readiness failure, so a
concurrent run cannot lose an active agent.

Manual recovery: confirm no run is active in the selected VM, then restart the
selected VM or log the test user back in from the hypervisor's console and retry
the guarded readiness check. If a stale ownership record remains from a failed run,
use `recover` as described below. The runner executes from source through
`scripts/oc-fleet-vm.sh`, so no install or reload is needed for changes to take
effect; revert the change to roll back.

### Recovering from a stale ownership record

Every run creates and exclusively holds a host-local ownership record keyed by
the selected VM identity and its unique run id, and holds it from before the
guest agent launches until its exit and guest cleanup are verified. While the
record handle is held the run is active; a record whose handle is gone is a
stale candidate.

When a run cannot verify that its guest agent stopped, its ownership record
stays behind and the stale run can be resolved with
`bash scripts/oc-fleet-vm.sh recover`:

1. It reads the selected VM's ownership records without mutating them. With no
   records it does nothing and exits 0.
2. A record whose exclusive handle is still held belongs to an active run. It is
   reported, its agent and record are never signalled or mutated, and the
   command continues; a registry containing only active runs exits 0. A stale
   candidate that becomes active before recovery acquires it is also skipped.
3. Each stale record is exclusively acquired before inspection, so only one
   recovery can process it. A record that does not name a valid run id is kept
   and reported. For a running VM, recovery reads the guest root from the
   exclusively held record and validates it as an absolute path other than the
   filesystem root with no empty, `.` or `..` segments, control characters, or
   Unicode replacement character. A missing, empty, truncated, malformed,
   unreadable, or unsafe guest root keeps the record and sends no guest
   command; the error names the run id so an operator can check the guest
   before removing the record manually.
4. When the VM is stopped, the guest cannot be inspected, so the record is
   reported as cleanup-pending and kept instead of cleared; the command exits 0
   without guest commands. A later running-VM recovery or run start sweep
   exclusively acquires that stale record, removes the run's exact guest paths
   using its recorded guest root, and clears it only when its trusted per-run
   channel directory survives and the existing checks pass. After a guest boot,
   volatile `/var/run` loses the per-run channel directory, so a stale record
   from any suite in that state stays cleanup-pending through `recover` and run
   start sweeps, keeps blocking automatic power-off, and needs manual recovery
   as described in step 5. A suspended, paused, or unknown VM cannot be verified
   and keeps the record.
5. A running VM is checked by a read-only trusted-channel probe that uses the
   same root read-only script for explicit recovery, stale run-start sweeps, and
   `check`. It sends no signal and writes nothing. First it verifies the per-run
   channel directory `/var/run/oc-fleet-ui-isolation/<run-id>` and its parent
   exist, are real directories, are owned by root, and are not writable by group
   or other users. A missing directory, non-directory or link, unexpected owner,
   guest-writable permission, or failed trust inspection is reported as
   cleanup-pending and kept without checking agent state, stopping an agent,
   deleting guest state, clearing the ownership record, or powering off the VM;
   it never falls back to a marker in the guest workspace or owned run directory.
   Only after the directory is trusted does the probe positively establish that
   both `.oc-fleet-cleanup-hold` and `.oc-fleet-cleanup-hold.tmp` are absent
   from a successful directory-entry listing of the channel directory, so a
   metadata lookup error cannot be mistaken for absence; a hold marker, staging
   residue, or unavailable directory-entry inspection is likewise reported as
   cleanup-pending and kept the same way, including across repeated recovery and
   run start sweeps. To resolve such a run manually, keep the VM running, confirm
   in the guest that no run-owned Desktop, server, channel, or shell process for
   the run remains, and then recover the trusted channel state: remove only the
   hold or staging files through guarded root exec, or, when the trusted
   directory is missing or untrusted, restore the missing parent
   `/var/run/oc-fleet-ui-isolation` and the per-run channel directory empty, both
   root-owned and mode 0755. Never add or copy hold markers, delete the ownership
   record by hand, or weaken the probe. Then run `recover`. With both marker
   names confirmed absent,
   the probe passes only when the recorded process id is confirmed absent (or
   now belongs to an unrelated process) and no process in the listing carries
   the run marker, so an agent with a missing pid record is still found. If no
   agent is alive, only that run's exact guest paths under its recorded guest
   root are removed. Only a verify exit of 1 that did not time out means an
   agent for that run is still alive; then an idempotent stop script re-probes
   ownership before every signal and stops only a process carrying the run
   marker, then removes the run's guest paths. A timed-out verify or any other
   verify exit (for example 255) keeps the record and sends no stop or cleanup;
   a driver failure also keeps the record and exits nonzero.
6. Only after the verified verdict is written to the run audit log (action
   `agent-verify`) is the acquired record cleared; a cleanup-pending stopped-VM
   verdict is audited without clearing. Records owned by active runs are
   reported with the `run-active-skip` audit action. There is no PID or
   authorization override.

### Transient failures when starting the channel

`prlctl exec` intermittently fails with exit 255 and `PrlJob_GetResult: Invalid
argument` (also seen as `PrlJob_GetRetCode: Invalid argument`). The agent launch
is not a read-only probe, so it is retried only for exactly this failure (exit
255, not timed out) and only after the same read-only guest check proves that
this run has no agent and no pid record, with at most three launch attempts.
Any other failure, an inconclusive check, or exhausted attempts fails the run
and keeps its ownership record, which `recover` then resolves.
