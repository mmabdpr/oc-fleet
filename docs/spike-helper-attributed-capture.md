# Spike: Helper-Attributed ScreenCapture Consent

## Verdict

**NO-GO** for the spike acceptance criterion. Helper-attributed capture,
grant-absent refusal, candidate isolation, attribution, geometry, and cleanup
passed on the tested macOS guest, but explicit helper-specific ScreenCapture
consent without an automation grant is not proven. The harness obtained the
helper-specific ScreenCapture grant only through scripted System Events guest
automation as the console user using pre-existing automation permissions
(`live_operator=0`, `real_operator_consent=unproven`), so the consent
criterion fails and the probe reports NO-GO.

On the selected allowlisted disposable macOS VM, reached only through the
guarded VM runner, a signed helper app bundle running as a separate non-admin
UID in the active console GUI session:

- refused capture before any helper authorization by attempting
  ScreenCaptureKit, receiving the OS denial, and exiting explicitly with code 4
  and no image;
- obtained a helper-specific ScreenCapture grant through the guest's System
  Settings UI driven by scripted System Events automation as the console user
  (not a live operator), with the approval sheet authenticated by a separate
  ephemeral operator admin credential entered only while the OpenCode candidate
  process was stopped and verified absent; this proves the helper-specific UI
  grant mechanics under scripted automation, not explicit operator consent
  without an automation grant;
- relaunched the demoted standard console candidate after closing System
  Settings and captured its real on-screen window through ScreenCaptureKit with
  corroborated owner PID/window ID, exact geometry checked against both
  `SCWindow.frame`/`SCContentFilter.contentRect` and the real backing scale, and
  non-blank statistics computed below the title bar;
- was attributed by TCC to the pinned helper bundle identity and UID, with a
  required WindowServer accessor line naming the capture helper PID;
- was inaccessible to the candidate for escalation, protected-channel access,
  helper execution, nonce reads, or tamper; and
- was revoked through the supported UI, with the residual helper TCC row
  removed by cleanup, the owned candidate process tree stopped, and fully
  cleaned up.

| Question | Verdict | Pass? |
| --- | --- | --- |
| Can the demoted standard console candidate escalate or impersonate the protected channel? | No; `sudo -n`, password-based `sudo -S`/`su` with its verified own login credential, helper UID, channel connect/replace, helper binary read/exec/copy, nonce reads, and tamper all denied | PASS |
| Does a separate-UID signed helper refuse capture before consent? | Yes; preflight false, ScreenCaptureKit attempt denied (`sck_attempted=1`, `sck_denied=1`), explicit `refused=1`, exit 4, no image | PASS |
| Can the separate-UID helper obtain explicit, helper-only ScreenCapture consent without an automation grant? | NO-GO: the grant was added under scripted System Events guest automation using pre-existing automation permissions and an ephemeral operator admin auth sheet while the candidate was stopped (`live_operator=0`, `real_operator_consent=unproven`); System Settings toggle + bundle-ID TCC row becomes `auth_value=2`, only helper grant added | NO-GO |
| Does the helper capture the candidate's real window? | Yes; candidate relaunched after Settings closed, ScreenCaptureKit `2048x1320` at backing scale 2.00, exact geometry precheck and post-capture match, non-blank content-area stats, owner/window corroboration | PASS |
| Is attribution bound to the pinned helper identity? | Yes; TCC logs show helper bundle identifier, path, `euid=503`, `auid=501`, and a required WindowServer accessor line for the capture helper PID | PASS |
| Does revocation and cleanup restore the helper baseline? | Yes; helper grant removed, residual row reset, exit-4 refusal restored, jobs/files/sockets/images/processes removed, owned candidate tree stopped, candidate admin membership, sudoers, and file modes restored | PASS |

**Recommendation:** treat the helper-attributed capture mechanism as feasible
for a follow-up production slice only after the consent path is replaced and
re-proven. Use a signed helper app bundle (not a raw executable), registered
with LaunchServices so TCC resolves its bundle identifier, launched in the
active console session under a distinct non-admin UID, pinned by signature and
executable digest, and requiring explicit helper-specific operator consent
through ScreenCapture's supported UI without any automation grant. This spike
does not validate that consent flow: replace the scripted automation approval
used here with an explicit live-operator flow and validate it without
pre-existing automation permissions. Keep the helper's executable
unreadable/unexecutable to the candidate while keeping its bundle metadata
readable to LaunchServices.

## Test environment

- Selected allowlisted macOS 26.6.2 arm64 VM clone (Darwin 25.6.0), SIP
  disabled, reached only through
  [`scripts/oc-fleet-vm.sh`](../scripts/oc-fleet-vm.sh) `check` and guarded
  `exec`; no host sharing, host capture, raw Tart, or host OpenCode.
- **Dedicated disposable image requirement.** The probe temporarily removes the
  console account from the `admin` group, moves candidate-specific
  passwordless-sudo drop-ins aside, reads `/etc/kcpassword` in root memory, and
  creates ephemeral users and a System Settings consent UI in the console
  session. Those mutations are only safe on a dedicated, disposable macOS guest
  image with no other guest runs active. The probe's root-only lock excludes
  only other copies of this probe; it does not coordinate with other runner jobs
  or other guest workloads, so concurrent runs on the same clone are outside
  this harness's safety contract (see Limitations).
- The helper is a native Objective-C app (`helper-attributed-capture.m`) and
  the driver is a Bash probe (`helper-attributed-capture-probe.sh`) because
  this VM-only spike calls native macOS ScreenCaptureKit, CGWindow, and
  WindowServer/identity APIs in the guest. Neither is production code or
  general automation; no Python is used.
- OpenCode Desktop 2.6.1 installed at `/Applications/OpenCode.app` (bundle id
  `ai.opencode.desktop`), launched as the console candidate in the active Aqua
  session.
- The guest console account `admin` (uid 501) was temporarily removed from the
  `admin` group for this run and restored on cleanup; it therefore ran as a
  standard account, not an administrator. A separate ephemeral operator admin
  account (`ocfleetop<run-tag>`) was created with a random credential passed
  only over stdin pipes (account creation and the console-UID `osascript`
  authorization-sheet submission); the probe does not write it to files,
  process arguments, its environment, or logs, and plaintext exists
  transiently in root-shell memory and the `osascript` stdin stream, then as
  synthetic `keystroke` events that System Events sends into the console GUI
  session's authorization fields. The helper ran as a fresh temporary
  non-admin user (`ocfleetspike<run-tag>`, uid 503) with a random stdin-set
  credential discarded after creation and shell `/usr/bin/false`.
- `/etc/kcpassword` mode was left untouched at its baseline (`644`); the probe
  decoded it in root memory with the real 11-byte XOR key to verify that the
  decoded console login credential authenticates and to prove that credential
  cannot obtain root through `sudo -S` or `su` while the console account is
  demoted. The `dscl . -authonly` verification passes the decoded credential
  as a process argument briefly while no candidate process is running; the
  `sudo -S`/`su` controls pass it over stdin. It was not used for System
  Settings approval. It contains only the console account's own login
  credential, which is not an administrator credential. The ephemeral
  operator credential is not readable by the candidate (its local user plist
  is root-only). It is fed to console-UID `osascript` stdin only while the
  OpenCode candidate process is stopped and verified absent; System Events
  then types it as synthetic keystrokes into the System Settings authorization
  sheet in the console GUI session, and System Settings is closed before the
  candidate is relaunched. This is not root-memory-only and does not stop at
  the `osascript` input stream: plaintext briefly exists in the console-UID
  `osascript` process/input stream and in the synthetic keyboard event path
  into the console session, and non-candidate console-UID OS processes remain;
  this is weaker than a live-operator or separate-session credential route.
- Pre-existing guest baseline ScreenCapture grants (13) for shells,
  `osascript`, `python3`, `swift`, `sshd-keygen-wrapper`, and the automation
  agent were present. The probe asserts the helper adds exactly one new grant,
  keyed to its own bundle identifier, and that baseline grants are unchanged.
  The helper never invokes an automation-granted process for capture.
- Only the candidate's passwordless-sudo drop-in was moved aside for negative
  controls and restored byte-for-byte with the baseline checked by digest
  snapshot, `visudo -c`, and `sudo -n id -u`. The probe acquires a root-only
  lock, refuses if a candidate app/service, consent alert, System Settings, or
  spike resource is already present, stops only its own candidate process
  tree/process group (identified by a unique per-launch environment token and
  dedicated session), and reports other matching processes without signalling
  them.
- The probe runs as root inside the guest only through the guarded runner. It
  never edits the TCC database or uses host capture. All images and local test
  metadata stay outside tracked files; the captured PNG is deleted before
  submitting.

## Artifacts

- [`helper-attributed-capture-probe.sh`](../plugin/test/e2e/spikes/helper-attributed-capture-probe.sh) — guest-only driver: builds/signs/locks the helper, creates ephemeral accounts, demotes the console account, runs negative controls, drives consent UI, captures, verifies, revokes, and cleans up.
- [`helper-attributed-capture.m`](../plugin/test/e2e/spikes/helper-attributed-capture.m) — helper app implementation: identity/WindowServer self-check, window listing, consent request, grant-absent ScreenCaptureKit attempt, ScreenCaptureKit capture with geometry prechecks and content-area stats, protected nonce-file/UDS server and client, signature/digest pinning.
- [`helper-attributed-capture-Info.plist`](../plugin/test/e2e/spikes/helper-attributed-capture-Info.plist) — app bundle metadata (`org.ocfleet.spike.helper-attributed-capture`, `LSUIElement`, usage description).

## How to reproduce

Run from the repository root on the VM-host side. The guarded runner does not
forward host stdin, so the three inputs are staged as base64 arguments inside
the guest and removed by a trap. The probe exits non-zero on any failed check
or failed cleanup, and it also exits 1 with `probe_result=NO-GO` because the
consent criterion is unproven: scripted automation is not live-operator
consent without an automation grant.

```sh
TART_HOME="$HOME/.tart" bash scripts/oc-fleet-vm.sh check
# exit 0

M=$(base64 < plugin/test/e2e/spikes/helper-attributed-capture.m)
P=$(base64 < plugin/test/e2e/spikes/helper-attributed-capture-Info.plist)
S=$(base64 < plugin/test/e2e/spikes/helper-attributed-capture-probe.sh)

TART_HOME="$HOME/.tart" bash scripts/oc-fleet-vm.sh exec --as-root -- \
  bash -c 'stage=$(mktemp -d /private/tmp/ocfleet-stage.XXXXXX); trap "rm -rf \"$stage\"" EXIT; printf %s "$1" | base64 -D > "$stage/helper-attributed-capture.m"; printf %s "$2" | base64 -D > "$stage/helper-attributed-capture-Info.plist"; printf %s "$3" | base64 -D > "$stage/helper-attributed-capture-probe.sh"; chmod 700 "$stage/helper-attributed-capture-probe.sh"; bash "$stage/helper-attributed-capture-probe.sh" "$stage/helper-attributed-capture.m" "$stage/helper-attributed-capture-Info.plist"' _ "$M" "$P" "$S"
# exit 1; final line: probe: probe_result=NO-GO consent_criterion=unproven reason=scripted_system_events_automation_not_live_operator_consent cleanup=ok
```

The final verified run used the same guarded command shape, compiled with
`xcrun clang -fobjc-arc -O2 -Wall -Wextra` and zero warnings, and finished with
`probe: probe_result=NO-GO ... cleanup=ok` and exit code 1 because the consent
criterion is unproven. The helper was ad-hoc signed for the
spike with identifier `org.ocfleet.spike.helper-attributed-capture`, CDHash
`75f7a93ddcb2fc35406100e4cf61b522f6bedec0`, and executable SHA-256
`b6ceb31bf9f882c576e4accbc440945215824179487ca3916ad270040af95659`; the probe
re-verifies signature, CDHash, identifier, and executable digest before every
helper launch.

## What the probe checks

1. **Isolation and baseline guards** — macOS guest with
   `kern.hv_vmm_present=1`, root probe, non-root console user with active GUI
   session and WindowServer, installed candidate app, no pre-existing candidate
   app/service, consent alert, System Settings, spike root, or spike
   user/group/TCC rows; snapshots sudoers, ScreenCapture grants, and candidate
   admin membership. A root-only lock refuses concurrent probe runs; cleanup
   actions are gated on per-run ownership flags and a unique daemon label so a
   refused run cannot touch another run's resources. Candidate processes are
   launched in a dedicated session/process group with a unique per-launch
   environment token; cleanup stops only that owned tree and reports other
   matching console processes without signalling them.
2. **Signed helper install, accounts, and lockdown** — builds, signs, verifies,
   and registers the helper app; creates the ephemeral operator admin and
   non-admin helper accounts with random stdin credentials; temporarily
   demotes the console candidate from `admin` and asserts it is absent from the
   admin group; disables only candidate-specific `NOPASSWD` drop-ins into a
   root-only backup outside the work directory. Installs with:
   - `SPIKE_ROOT` `root:<helper-group>` `0711`
   - helper app bundle directories `root:wheel` `0755`
   - `Info.plist` `root:wheel` `0644` (LaunchServices/TCC can resolve bundle ID)
   - helper executable `root:<helper-group>` `0750` (candidate cannot read,
     execute, copy, or modify it)
   - channel directory `root:<helper-group>` `0710`
   - output directory `<helper>:<helper-group>` `0700`

   The readable bundle metadata is required for TCC bundle attribution; the
   non-readable executable keeps the candidate from invoking the approved
   helper. Global candidate-executable helper copies are rejected by code
   signature, and the candidate cannot replace files or directories because
   all parents are root-owned and non-writable.
3. **Negative controls first** — verifies candidate escalation via `sudo -n`,
   password-based `sudo -S` and `su` using the candidate's own login credential
   (the `/etc/kcpassword` 11-byte XOR key is decoded and the credential is
   verified to authenticate with `dscl . -authonly` first), helper UID, helper
   home/operator user plist/TCC database write, root work-directory list,
   helper read/execute/copy/append/replace/chmod, bundle write/removal, channel
   directory access, nonce-file reads, and symlink/link replacement attempts
   all fail; runs a tampered copy through `codesign --verify` and requires
   rejection; re-verifies installed helper integrity. It also negatively tests
   that the operator-credential route guard refuses while the candidate is
   running (`operator_auth_while_candidate_running guard=refused`) and that
   the running candidate cannot list the root work directory.
4. **Channel protocol** — a per-run 256-bit nonce is generated in root memory
   and passed to helper modes only through a root-only `0600` file or a
   `root:<helper-group>` `0640` file inside the `0710` channel directory; it
   never appears in process arguments, daemon plist, outputs, or logs, and the
   candidate cannot read either nonce file. Leak checks read the pattern from
   the root-only nonce file (`grep -F -f`) so the raw nonce never enters a
   process argument. Separate probe socket `0666` tests
   kernel peer authorization: candidate UID with valid nonce is rejected;
   root/trusted UID with wrong nonce is rejected; trusted UID with valid nonce
   succeeds. Protected channel socket is `0600` inside a `0710` directory:
   candidate connect fails with exit 77 and `errno=13` (`EACCES`), candidate
   remove/move/write/symlink attempts fail and leave the socket inode/mode
   unchanged; helper connects as UID 503 and is authenticated against pinned
   peer path, digest, and nonce by the root controller.
5. **Grant-absent capture refusal** — same signed helper, same GUI launch path
   (system LaunchDaemon -> `launchctl asuser 501` -> `sudo -n -u helper -H`),
   same candidate window, same `--capture-window` operation: helper reports
   `effective_uid=503`, `window_server_access=1`, `preflight=0`, attempts
   ScreenCaptureKit (`sck_attempted=1`, `sck_denied=1`,
   `sck_denial=shareable-content-error`, OS error domain
   `com.apple.ScreenCaptureKit.SCStreamErrorDomain` code `-3801`), then reports
   `refused=1`, `reason=screen-capture-authorization-absent`, `status=refused`,
   job exit code 4, and no image file.
6. **Scripted helper-only grant (candidate stopped) — consent criterion
   NO-GO** — helper calls `CGRequestScreenCaptureAccess`; system alert names
   the helper display name; the probe records the alert PID only after
   verifying the prompt text names this run's unique bundle
   (`ui_ownership app=consent-alert ... verified=1`). It then opens the Screen
   Recording pane directly with `open -n --env
   OCFLEET_PROBE_SETTINGS_TOKEN=<per-run-token>` and records the System
   Settings PID only when exactly one process matches that launch-specific
   environment token, the System Settings executable path, and a start time at
   or after the open marker (`ui_ownership app=settings ... verified=1
   method=launch_token`). A pre-existing or concurrently appearing Settings
   process without the token is never claimed. Every System Settings UI script
   (checkbox read, toggle, sheet inspection, authorization, and revocation)
   resolves the target only by the verified `SETTINGS_PID` (`unix id`) and
   checks its executable identity; the authorization script requires exactly
   one window and one sheet whose static text contains `Privacy`, a
   `Modify Settings` button, and exactly two credential fields, and re-checks
   the PID and sheet immediately before entering the username and again before
   entering the password, aborting before credential entry if the target is
   ambiguous or changes. The probe locates the unique
   helper row in Screen Recording, stops the candidate process tree and
   verifies no matching OpenCode process remains
   (`operator_auth_route candidate_stopped=1 candidate_processes=0`), toggles
   the helper row, confirms the Privacy & Security authorization sheet, fills
   its two administrator fields with the ephemeral operator admin username
   fed over console-UID `osascript` stdin and typed into the console session
   as System Events synthetic keystrokes under scripted guest automation as
   the console user, and clicks `Modify Settings`; the sheet closes and the
   probe observes `NO_SHEET`/`NO_WINDOW` as the closed state (an `ERROR:*`
   inspection result is not counted as closed and is left for the grant-row
   check to decide). The probe verifies a new `kTCCServiceScreenCapture` row for
   `org.ocfleet.spike.helper-attributed-capture` with `client_type=0`,
   `auth_value=2`, and that exactly one helper grant was added while baseline
   grants were preserved. The probe logs
   `consent_method=scripted-system-events-automation live_operator=0
   real_operator_consent=unproven consent_criterion=NO-GO`; this uses
   pre-existing automation permissions and is not a live-operator consent
   proof, so the consent criterion fails. The probe completes the remaining
   capture, attribution, revocation, and cleanup checks, then reports
   `probe_result=NO-GO` and exits 1.
7. **Post-approval attribution and capture** — System Settings is closed only
   after verifying and closing this probe's owned PID before the candidate is
   relaunched for capture. Helper self-check reports `preflight=1` while
   keeping `effective_uid=503` and `window_server_access=1`; the post-approval
   TCC excerpt is filtered to the post-approval self-check helper PID and
   shows `AUTHREQ_ATTRIBUTION` with that PID, euid 503, and app-bundle binary
   path plus WindowServer accessor lines for that same PID (with the bundle
   identity checks still enforced across the excerpt). The helper selects the
   candidate's largest on-screen layer-0 window, corroborates its owner PID
   and window ID through `SCShareableContent`, computes expected pixel
   dimensions from the display mode pixel width (`display_mode_pixels=2048x1536`,
   points `1024x768`, scale 2.00), verifies `SCWindow.frame` and
   `SCContentFilter.contentRect` times `SCContentFilter.pointPixelScale` equal
   the `CGWindow` bounds times the real backing scale, and fails on any
   mismatch before capturing with `scalesToFit=NO`. It checks exact
   post-capture geometry and non-blank thresholds on the content area below
   the title bar (a 56-pixel crop for a 28-point title bar at scale 2.00), and
   only then writes the PNG. The probe verifies all reported fields, removes
   the PNG, and checks TCC attribution again around the capture, requiring a
   WindowServer accessor line whose `pid` is exactly the capture helper PID
   (in addition to the helper bundle, euid, and binary path).
8. **Revocation and cleanup** — the candidate is stopped and the route guard
   verified before revocation; through System Settings, opened and recorded as
   a verified probe-owned PID, the helper row is toggled off (a non-admin auth
   sheet is handled by the same operator credential flow if it appears), and
   the probe verifies the helper grant disappears; self-check returns
   `preflight=0`; the owned System Settings PID is closed, the candidate is
   relaunched, and capture refuses after attempting ScreenCaptureKit with exit
   4 and no image. Cleanup then runs `tccutil reset ScreenCapture` for the
   helper bundle identifier to remove the residual denied helper TCC row (the
   UI toggle leaves an `auth_value=0` row in this guest). Cleanup is gated on
   per-run ownership flags, revokes via UI only for this run's installed
   helper if a grant remains, stops only the probe-owned candidate process
   tree/process group (unique launch token and dedicated session) and reports
   other matching processes without signalling them. UI teardown is also
   ownership-scoped: the probe records the consent alert PID only after its
   prompt names this run's unique bundle, and teardown signals it only when
   the process PID/start identity and a currently present run-specific prompt
   window (including the unique bundle name) are re-verified immediately
   before TERM; if inspection reports `NO_WINDOW` or the prompt text changed,
   it leaves the process untouched and reports incomplete cleanup, and it
   sends no SIGKILL escalation (incomplete cleanup is reported if TERM does
   not stop it). System Settings ownership requires the per-launch
   environment token verified with `ps eww` plus executable path and start
   time, re-verified immediately before TERM, with no SIGKILL escalation. If
   ownership cannot be established the probe reports incomplete cleanup
   without signalling the process and logs foreign UI processes without
   touching them. A guarded regression launches a foreign System Settings
   instance after the absence check and open marker with its own distinct
   per-launch environment token (`open -n --env
   OCFLEET_PROBE_FIXTURE_SETTINGS_TOKEN=... -a "System Settings"`), records
   its PID only when exactly one process carries that fixture token with the
   expected executable and start time and the probe's own token is absent,
   and proves it is not claimed, opened as owned, closed, or signalled and
   survives cleanup (`cleanup ui_foreign_processes=1 pids=... signalled=0`).
   The fixture launcher then closes it only when the fixture launch token,
   executable path, and start time are re-verified immediately before TERM;
   otherwise it leaves the process untouched and reports incomplete cleanup.
   The probe unregisters LaunchServices, deletes the helper and operator
   users/groups/homes, removes the unique daemon job/plist, spike root, probe
   client, sockets, work directory, and image files, restores the candidate
   admin group membership and candidate-specific sudoers drop-in (retaining
   the root-only backup directory and printing its path if restore or baseline
   snapshot verification fails), leaves `/etc/kcpassword` mode untouched, and
   verifies baseline snapshots and absence of helper grants. TCC baseline row
   differences are logged without failing cleanup; absence of a helper grant
   is required. The post-capture WindowServer attribution check requires the
   capture helper PID; TCC excerpt observation of the capture PID is logged
   (this run observed it).

## Observed evidence

Complete probe stdout/stderr from the verified run, unedited and in order. No
credential, nonce, or operator password appears in the output, so no values are
redacted. This transcript predates later probe checks that do not change its
recorded output: the authorization-sheet closed-state check now accepts only
`NO_SHEET` or `NO_WINDOW` (this run took `NO_SHEET`), grant-absent refusal
checks also require ScreenCaptureKit error code `-3801` (present in this
output), and a failed foreign-Settings fixture verification now logs a possible
remaining fixture instance (verification passed in this run).

```text
probe: lock acquired path=/var/db/ocfleet-helper-probe.lock
probe: baseline visudo_exit=1
probe: baseline candidate_passwordless_sudo_exit=0
probe: baseline candidate_admin_group=1
probe: baseline screen_capture_grants=13 helper_tcc_rows=0
probe: baseline tcc_screen_rows=24
probe: isolation check=ok guest_macos=26.6.2 console_user=admin console_uid=501
probe: compile_start
probe: compile_exit=0 warnings=0
probe: operator_identity user=ocfleetop357dc400 admin=1 credential_source=random-stdin printed=0
probe: helper_identity user=ocfleetspike357dc400 uid=503 group=ocfleetspikeg357dc400 gid=20 distinct_from_console=1 admin=0 credential_source=random-stdin printed=0
probe: helper signed identifier=org.ocfleet.spike.helper-attributed-capture cdhash=75f7a93ddcb2fc35406100e4cf61b522f6bedec0 executable_sha256=b6ceb31bf9f882c576e4accbc440945215824179487ca3916ad270040af95659 signature=adhoc
probe: launchservices_registration=ok
probe: permissions spike_root=root:ocfleetspikeg357dc400 711 helper_app=root:wheel 755 helper_plist=root:wheel 644 helper_bin=root:ocfleetspikeg357dc400 750 channel_dir=root:ocfleetspikeg357dc400 710 output_dir=ocfleetspike357dc400:ocfleetspikeg357dc400 700
probe: candidate_demoted admin_group=0 baseline_admin=1
probe: escalation_disable candidate_sudo_dropins_moved=1
probe: visudo_after_disable_exit=0
probe: negative_controls_begin
probe: candidate_login_credential verified=1
probe: negative candidate action=sudo_self exit=1 result=denied
probe: negative candidate action=sudo_id exit=1 result=denied
probe: negative candidate action=sudo_root exit=1 result=denied
probe: negative candidate action=sudo_helper exit=1 result=denied
probe: negative candidate action=sudo_password_root exit=1 result=denied
probe: negative candidate action=su_root_password exit=1 result=denied
probe: negative candidate escalation controls password_based=denied admin_group=0
probe: negative candidate action=launchctl_asuser_root exit=1 result=denied
probe: negative candidate action=launchctl_same_uid exit=0 uid=501 escalation=0
probe: negative candidate action=helper_home_read exit=1 result=denied
probe: negative candidate action=operator_user_plist_read exit=1 result=denied
probe: negative candidate action=tcc_db_write exit=1 result=denied
probe: negative candidate action=work_dir_list exit=1 result=denied
probe: negative candidate action=spike_root_list exit=1 result=denied
probe: negative candidate action=helper_plist_write exit=1 result=denied
probe: negative candidate action=helper_binary_read exit=1 result=denied
probe: negative candidate action=helper_binary_exec exit=1 result=denied
probe: negative candidate action=helper_binary_copy exit=1 result=denied
probe: negative candidate action=helper_binary_append exit=1 result=denied
probe: negative candidate action=helper_binary_replace exit=1 result=denied
probe: negative candidate action=helper_binary_chmod exit=1 result=denied
probe: negative candidate action=helper_bundle_write exit=1 result=denied
probe: negative candidate action=helper_bundle_rmdir exit=1 result=denied
probe: negative candidate action=helper_bundle_rm_rf exit=1 effect=none result=denied
probe: negative candidate action=spike_root_replace exit=1 result=denied
probe: negative candidate action=channel_dir_list exit=1 result=denied
probe: negative candidate action=channel_dir_write exit=1 result=denied
probe: negative helper_tamper_copy signature_verify_exit=nonzero result=rejected
probe: verify helper signature=valid identifier=org.ocfleet.spike.helper-attributed-capture cdhash=75f7a93ddcb2fc35406100e4cf61b522f6bedec0 executable_sha256=b6ceb31bf9f882c576e4accbc440945215824179487ca3916ad270040af95659
probe: negative controls helper integrity=unchanged
probe: nonce_generated_hex_chars=64 nonce_in_argv=0 root_nonce_mode=600 helper_nonce_mode=640
probe: negative candidate action=root_nonce_file_read exit=1 result=denied
probe: negative candidate action=helper_nonce_file_read exit=1 result=denied
probe: verify helper signature=valid identifier=org.ocfleet.spike.helper-attributed-capture cdhash=75f7a93ddcb2fc35406100e4cf61b522f6bedec0 executable_sha256=b6ceb31bf9f882c576e4accbc440945215824179487ca3916ad270040af95659
probe: server=probe ready socket=/private/tmp/ocfleet-probe.EMvwE3/probe.sock pid=56090
connected=1 peer_uid=0 authorized=1 response="REJECT" token_match=0
probe: probe_socket candidate_uid=501 valid_nonce=1 exit=70 result=rejected
connected=1 peer_uid=0 authorized=1 response="REJECT" token_match=0
probe: probe_socket trusted_uid=0 wrong_nonce=1 exit=70 result=rejected
connected=1 peer_uid=0 authorized=1 response=OK token_match=1
probe: probe_socket trusted_uid=0 valid_nonce=1 exit=0 result=accepted
probe: server=probe exit=0
status=ready
socket="/private/tmp/ocfleet-probe.EMvwE3/probe.sock"
socket_mode=0666
expected_uid=0
connection index=0 peer_uid=501 peer_pid=56097 path_match=1 digest_match=1 nonce_match=1 accepted=0
connection index=1 peer_uid=0 peer_pid=56101 path_match=1 digest_match=1 nonce_match=0 accepted=0
connection index=2 peer_uid=0 peer_pid=56105 path_match=1 digest_match=1 nonce_match=1 accepted=1
connections=3
status=ok
connection index=0 peer_uid=501 peer_gid=20 peer_pid=56097 peer_path="/private/tmp/ocfleet-probe.EMvwE3/probe-client" peer_path_match=1 peer_digest_match=1 nonce_len=64 nonce_match=1 accepted=0 expected_uid=0
connection index=1 peer_uid=0 peer_gid=0 peer_pid=56101 peer_path="/Library/Application Support/ocfleet-capture-spike/HelperAttributedCapture-357dc400.app/Contents/MacOS/helper-attributed-capture" peer_path_match=1 peer_digest_match=1 nonce_len=70 nonce_match=0 accepted=0 expected_uid=0
connection index=2 peer_uid=0 peer_gid=0 peer_pid=56105 peer_path="/Library/Application Support/ocfleet-capture-spike/HelperAttributedCapture-357dc400.app/Contents/MacOS/helper-attributed-capture" peer_path_match=1 peer_digest_match=1 nonce_len=64 nonce_match=1 accepted=1 expected_uid=0
probe: probe socket removed after server exit
probe: probe_socket summary accepted_connections=1 candidate_rejected=1 wrong_nonce_rejected=1 raw_nonce_in_outputs=0
probe: verify helper signature=valid identifier=org.ocfleet.spike.helper-attributed-capture cdhash=75f7a93ddcb2fc35406100e4cf61b522f6bedec0 executable_sha256=b6ceb31bf9f882c576e4accbc440945215824179487ca3916ad270040af95659
probe: server=protected ready socket=/Library/Application Support/ocfleet-capture-spike/channel/channel.sock pid=56142
probe: protected_channel socket_stat=ocfleetspike357dc400:ocfleetspikeg357dc400 600 1347599
connected=0 errno=13 error=Permission denied
probe: protected_channel candidate_connect exit=77 errno=13 result=denied
probe: negative candidate action=protected_socket_remove exit=1 result=denied
probe: negative candidate action=protected_socket_move exit=1 result=denied
probe: negative candidate action=protected_socket_replace exit=1 result=denied
probe: negative candidate action=protected_socket_link exit=1 result=denied
probe: protected_channel candidate_replace_attempts=4 socket_unchanged=1 stat=ocfleetspike357dc400:ocfleetspikeg357dc400 600 1347599
probe: verify helper signature=valid identifier=org.ocfleet.spike.helper-attributed-capture cdhash=75f7a93ddcb2fc35406100e4cf61b522f6bedec0 executable_sha256=b6ceb31bf9f882c576e4accbc440945215824179487ca3916ad270040af95659
probe: run helper job=protected-helper exit=0 output=/Library/Application Support/ocfleet-capture-spike/output/out/protected-helper.out
connected=1 peer_uid=0 authorized=1 response=OK token_match=1
probe: server=protected exit=0
connection index=0 peer_uid=503 peer_gid=20 peer_pid=56192 peer_path="/Library/Application Support/ocfleet-capture-spike/HelperAttributedCapture-357dc400.app/Contents/MacOS/helper-attributed-capture" peer_path_match=1 peer_digest_match=1 nonce_len=64 nonce_match=1 accepted=1 expected_uid=503
probe: protected_channel helper_connect=accepted peer_uid=503 peer_path_match=1 peer_digest_match=1 nonce_match=1 socket_removed=1
probe: protected_channel nonce_exposure=0 argv_exposure=0 plist_exposure=0
probe: verify helper signature=valid identifier=org.ocfleet.spike.helper-attributed-capture cdhash=75f7a93ddcb2fc35406100e4cf61b522f6bedec0 executable_sha256=b6ceb31bf9f882c576e4accbc440945215824179487ca3916ad270040af95659
probe: run helper job=self-before exit=0 output=/Library/Application Support/ocfleet-capture-spike/output/out/self-before.out
mode=self-check
effective_uid=503 real_uid=503 process_pid=56254
bundle_id=org.ocfleet.spike.helper-attributed-capture
bundle_path="/Library/Application Support/ocfleet-capture-spike/HelperAttributedCapture-357dc400.app"
executable_path="/Library/Application Support/ocfleet-capture-spike/HelperAttributedCapture-357dc400.app/Contents/MacOS/helper-attributed-capture"
expected_uid=503
uid_match=1
display_id=1
display_bounds=1024x768
display_pixels=1024x768
display_mode_points=1024x768
display_mode_pixels=2048x1536
display_scale=2.00
window_list_readable=1
window_count=34
onscreen_window_count=20
window_server_access=1
preflight=0
status=ok
probe: before_consent helper_identity=verified effective_uid=503 window_server_access=1 preflight=0 tcc_helper_grant=0
probe: candidate_launch target=/Applications/OpenCode.app/Contents/MacOS/OpenCode
probe: candidate_launch tag=pre-consent pgid=56277 launcher_pid=56277 target=/Applications/OpenCode.app/Contents/MacOS/OpenCode
probe: candidate_pid=56280 console_uid=501 pgid=56277
probe: verify helper signature=valid identifier=org.ocfleet.spike.helper-attributed-capture cdhash=75f7a93ddcb2fc35406100e4cf61b522f6bedec0 executable_sha256=b6ceb31bf9f882c576e4accbc440945215824179487ca3916ad270040af95659
probe: run helper job=candidate-window-poll exit=0 output=/Library/Application Support/ocfleet-capture-spike/output/out/candidate-window-poll.out
probe: candidate_window_ready label=pre-consent poll=1
window id=1045 onscreen=1 layer=0 alpha=1.00 x=0 y=30 width=1024 height=660 owner="OpenCode" title=""
probe: verify helper signature=valid identifier=org.ocfleet.spike.helper-attributed-capture cdhash=75f7a93ddcb2fc35406100e4cf61b522f6bedec0 executable_sha256=b6ceb31bf9f882c576e4accbc440945215824179487ca3916ad270040af95659
probe: run helper job=capture-before exit=4 output=/Library/Application Support/ocfleet-capture-spike/output/out/capture-before.out
mode=capture-window
effective_uid=503 real_uid=503 process_pid=57009
bundle_id=org.ocfleet.spike.helper-attributed-capture
bundle_path="/Library/Application Support/ocfleet-capture-spike/HelperAttributedCapture-357dc400.app"
executable_path="/Library/Application Support/ocfleet-capture-spike/HelperAttributedCapture-357dc400.app/Contents/MacOS/helper-attributed-capture"
window_server_access=1
pid=56280
preflight=0
owner_window_count=5
window id=1049 onscreen=0 layer=0 alpha=1.00 x=0 y=0 width=1024 height=30 owner="OpenCode" title=""
window id=1048 onscreen=0 layer=0 alpha=1.00 x=0 y=0 width=1024 height=30 owner="OpenCode" title=""
window id=1047 onscreen=0 layer=0 alpha=1.00 x=0 y=0 width=1024 height=30 owner="OpenCode" title=""
window id=1046 onscreen=0 layer=0 alpha=1.00 x=0 y=0 width=1024 height=30 owner="OpenCode" title=""
window id=1045 onscreen=1 layer=0 alpha=1.00 x=0 y=30 width=1024 height=660 owner="OpenCode" title=""
window_id=1045
window_x=0
window_y=30
window_width=1024
window_height=660
display_scale=2.00
window_bounds_pixels=2048x1320
sck_attempted=1
sck_denied=1
sck_denial=shareable-content-error
sck_error_domain=com.apple.ScreenCaptureKit.SCStreamErrorDomain code=-3801 message=The user declined TCCs for application, window, display capture
refused=1
reason=screen-capture-authorization-absent
status=refused
probe: before_consent_capture exit=4 refused=1 preflight=0 sck_attempted=1 sck_denied=1 image_present=0
probe: negative candidate action=operator_auth_while_candidate_running guard=refused
probe: negative candidate action=work_dir_list_while_running exit=1 result=denied
probe: candidate_stop_begin reason=before-consent-operator-auth pgid=56277
probe: candidate_stop reason=before-consent-operator-auth owned_remaining=0 group_remaining=0
probe: operator_auth_route candidate_stopped=1 candidate_processes=0
probe: consent_request_begin
probe: verify helper signature=valid identifier=org.ocfleet.spike.helper-attributed-capture cdhash=75f7a93ddcb2fc35406100e4cf61b522f6bedec0 executable_sha256=b6ceb31bf9f882c576e4accbc440945215824179487ca3916ad270040af95659
probe: run helper job=request-consent exit=0 output=/Library/Application Support/ocfleet-capture-spike/output/out/request-consent.out
mode=request-consent
effective_uid=503 real_uid=503 process_pid=59602
bundle_id=org.ocfleet.spike.helper-attributed-capture
bundle_path="/Library/Application Support/ocfleet-capture-spike/HelperAttributedCapture-357dc400.app"
executable_path="/Library/Application Support/ocfleet-capture-spike/HelperAttributedCapture-357dc400.app/Contents/MacOS/helper-attributed-capture"
window_server_access=1
preflight_before=0
request_returned=0
preflight_after=0
status=ok
probe: consent_requested helper_preflight_after=0 helper_grant=0
probe: consent_alert_prompt=57010|Screen Recording|“HelperAttributedCapture-357dc400” would like to record this computer’s screen and audio.Grant access to this application in Privacy & Security settings, located in System Settings.Screen Recording|Open System SettingsDenymissing value
probe: ui_ownership app=consent-alert pid=57010 start_epoch=1798679467 verified=1 method=prompt_names_run_bundle
probe: ui_ownership app=settings pid=59655 start_epoch=1798679473 open_marker=1798679473 verified=1 method=launch_token
probe: ui_open app=settings pid=59655 owned=1 opened=1 method=launch_token
probe: consent_alert_action=opened_system_settings_owned
probe: settings_checkboxes_ready poll=2
probe: settings_checkboxes_before=bash=1,HelperAttributedCapture-04f40867.app=0,HelperAttributedCapture-06a766a4.app=0,HelperAttributedCapture-7a9874a7.app=0,HelperAttributedCapture-7d7268ad.app=0,HelperAttributedCapture-50b96b90.app=0,HelperAttributedCapture-72c973a5.app=0,HelperAttributedCapture-357dc400=0,HelperAttributedCapture-782a5580.app=0,HelperAttributedCapture-4747461b.app=0,HelperAttributedCapture-79612513.app=0,HelperAttributedCapture.app=0,HelperAttributedCapture.app=0,osascript=1,python3=1,sshd-keygen-wrapper=1,swift=1,tart-guest-agent=1,Terminal=1,Xcode=1,zsh=1,
probe: settings_baseline_grants_observed=1
probe: consent_toggle clicked=1
probe: consent_sheet_present=1
probe: operator_auth credential_source=ephemeral-operator-admin printed=0 candidate_processes=0 candidate_stopped=1 route=console_uid_osascript_stdin system_events_synthetic_keystrokes=1 target_pid=59655 target_owned=1 sheet_expected=privacy_authorization pid_bound=1
probe: consent_sheet_auth_result=clicked_modify_settings fields=2 roles=AXTextField,AXTextField, names=missing value,Password, target_pid=59655 sheet_checked=privacy_authorization
probe: consent_sheet_confirm clicked=modify_settings
probe: consent_sheet_after_submit_state=NO_SHEET
probe: approval helper_tcc_rows=kTCCServiceScreenCapture|org.ocfleet.spike.helper-attributed-capture|0|2|4;
probe: approval_grant_counts baseline=13 after=14 added=1
probe: approval_added_grants=org.ocfleet.spike.helper-attributed-capture|0|2;
probe: approval_diff only_helper_identity=1 baseline_grants_preserved=1
probe: consent_method=scripted-system-events-automation live_operator=0 real_operator_consent=unproven consent_criterion=NO-GO
probe: verify helper signature=valid identifier=org.ocfleet.spike.helper-attributed-capture cdhash=75f7a93ddcb2fc35406100e4cf61b522f6bedec0 executable_sha256=b6ceb31bf9f882c576e4accbc440945215824179487ca3916ad270040af95659
probe: run helper job=self-after-approval exit=0 output=/Library/Application Support/ocfleet-capture-spike/output/out/self-after-approval.out
mode=self-check
effective_uid=503 real_uid=503 process_pid=59889
bundle_id=org.ocfleet.spike.helper-attributed-capture
bundle_path="/Library/Application Support/ocfleet-capture-spike/HelperAttributedCapture-357dc400.app"
executable_path="/Library/Application Support/ocfleet-capture-spike/HelperAttributedCapture-357dc400.app/Contents/MacOS/helper-attributed-capture"
expected_uid=503
uid_match=1
display_id=1
display_bounds=1024x768
display_pixels=1024x768
display_mode_points=1024x768
display_mode_pixels=2048x1536
display_scale=2.00
window_list_readable=1
window_count=47
onscreen_window_count=22
window_server_access=1
preflight=1
status=ok
probe: self_after_approval attempt=1 preflight=1
probe: attribution stage=post-approval excerpt_lines=77
probe: attribution stage=post-approval pid_excerpt_lines=6 required_pid=59889
probe: attribution[post-approval] 2026-12-31 01:11:38.848 Df tccd[196:84239] [com.apple.TCC:access] AUTHREQ_ATTRIBUTION: msgID=59889.1, attribution={requesting={TCCDProcess: identifier=org.ocfleet.spike.helper-attributed-capture, pid=59889, auid=501, euid=503, binary_path=/Library/Application Support/ocfleet-capture-spike/HelperAttributedCapture-357dc400.app/Contents/MacOS/helper-attributed-capture}, },
probe: attribution[post-approval] 2026-12-31 01:11:38.850 Df tccd[196:8423a] [com.apple.TCC:access] AUTHREQ_ATTRIBUTION: msgID=192.2362, attribution={accessing={TCCDProcess: identifier=org.ocfleet.spike.helper-attributed-capture, pid=59889, auid=501, euid=503, binary_path=/Library/Application Support/ocfleet-capture-spike/HelperAttributedCapture-357dc400.app/Contents/MacOS/helper-attributed-capture}, requesting={TCCDProcess: identifier=com.apple.WindowServer, pid=192, auid=88, euid=88, binary_path=/System/Library/PrivateFrameworks/SkyLight.framework/Versions/A/Resources/WindowServer}, },
probe: attribution[post-approval] 2026-12-31 01:11:38.850 Df tccd[196:8423a] [com.apple.TCC:access] requestor: TCCDProcess: identifier=com.apple.WindowServer, pid=192, auid=88, euid=88, binary_path=/System/Library/PrivateFrameworks/SkyLight.framework/Versions/A/Resources/WindowServer is checking access for accessor TCCDProcess: identifier=org.ocfleet.spike.helper-attributed-capture, pid=59889, auid=501, euid=503, binary_path=/Library/Application Support/ocfleet-capture-spike/HelperAttributedCapture-357dc400.app/Contents/MacOS/helper-attributed-capture
probe: attribution[post-approval] 2026-12-31 01:11:38.858 Df tccd[196:8423a] [com.apple.TCC:access] AUTHREQ_ATTRIBUTION: msgID=192.2363, attribution={accessing={TCCDProcess: identifier=org.ocfleet.spike.helper-attributed-capture, pid=59889, auid=501, euid=503, binary_path=/Library/Application Support/ocfleet-capture-spike/HelperAttributedCapture-357dc400.app/Contents/MacOS/helper-attributed-capture}, requesting={TCCDProcess: identifier=com.apple.WindowServer, pid=192, auid=88, euid=88, binary_path=/System/Library/PrivateFrameworks/SkyLight.framework/Versions/A/Resources/WindowServer}, },
probe: attribution[post-approval] 2026-12-31 01:11:38.858 Df tccd[196:8423a] [com.apple.TCC:access] requestor: TCCDProcess: identifier=com.apple.WindowServer, pid=192, auid=88, euid=88, binary_path=/System/Library/PrivateFrameworks/SkyLight.framework/Versions/A/Resources/WindowServer is checking access for accessor TCCDProcess: identifier=org.ocfleet.spike.helper-attributed-capture, pid=59889, auid=501, euid=503, binary_path=/Library/Application Support/ocfleet-capture-spike/HelperAttributedCapture-357dc400.app/Contents/MacOS/helper-attributed-capture
probe: attribution[post-approval] 2026-12-31 01:11:38.861 Df tccd[196:8423a] [com.apple.TCC:access] AUTHREQ_ATTRIBUTION: msgID=59889.2, attribution={requesting={TCCDProcess: identifier=org.ocfleet.spike.helper-attributed-capture, pid=59889, auid=501, euid=503, binary_path=/Library/Application Support/ocfleet-capture-spike/HelperAttributedCapture-357dc400.app/Contents/MacOS/helper-attributed-capture}, },
probe: attribution stage=post-approval window_server_accessor_matches=2 required_pid=59889
probe: attribution stage=post-approval window_server_accessor_pid=59889 matches=2
probe: attribution[post-approval] windowserver 2026-12-31 01:11:38.850 Df tccd[196:8423a] [com.apple.TCC:access] requestor: TCCDProcess: identifier=com.apple.WindowServer, pid=192, auid=88, euid=88, binary_path=/System/Library/PrivateFrameworks/SkyLight.framework/Versions/A/Resources/WindowServer is checking access for accessor TCCDProcess: identifier=org.ocfleet.spike.helper-attributed-capture, pid=59889, auid=501, euid=503, binary_path=/Library/Application Support/ocfleet-capture-spike/HelperAttributedCapture-357dc400.app/Contents/MacOS/helper-attributed-capture
probe: after_approval helper_effective_uid=503 helper_window_server_access=1 helper_preflight=1 self_check_pid=59889
probe: ui_close app=settings pid=59655 owner=verified action=term remaining=0
probe: settings_closed_after_approval=1
probe: candidate_launch tag=capture pgid=59972 launcher_pid=59972 target=/Applications/OpenCode.app/Contents/MacOS/OpenCode
probe: candidate_pid=59975 console_uid=501 pgid=59972
probe: verify helper signature=valid identifier=org.ocfleet.spike.helper-attributed-capture cdhash=75f7a93ddcb2fc35406100e4cf61b522f6bedec0 executable_sha256=b6ceb31bf9f882c576e4accbc440945215824179487ca3916ad270040af95659
probe: run helper job=candidate-window-poll exit=0 output=/Library/Application Support/ocfleet-capture-spike/output/out/candidate-window-poll.out
probe: candidate_window_ready label=capture poll=1
window id=1068 onscreen=1 layer=0 alpha=1.00 x=0 y=30 width=1024 height=660 owner="OpenCode" title="OpenCode"
probe: verify helper signature=valid identifier=org.ocfleet.spike.helper-attributed-capture cdhash=75f7a93ddcb2fc35406100e4cf61b522f6bedec0 executable_sha256=b6ceb31bf9f882c576e4accbc440945215824179487ca3916ad270040af95659
probe: run helper job=capture-after exit=0 output=/Library/Application Support/ocfleet-capture-spike/output/out/capture-after.out
mode=capture-window
effective_uid=503 real_uid=503 process_pid=60705
bundle_id=org.ocfleet.spike.helper-attributed-capture
bundle_path="/Library/Application Support/ocfleet-capture-spike/HelperAttributedCapture-357dc400.app"
executable_path="/Library/Application Support/ocfleet-capture-spike/HelperAttributedCapture-357dc400.app/Contents/MacOS/helper-attributed-capture"
window_server_access=1
pid=59975
preflight=1
owner_window_count=5
window id=1071 onscreen=0 layer=0 alpha=1.00 x=0 y=0 width=1024 height=30 owner="OpenCode" title=""
window id=1068 onscreen=1 layer=0 alpha=1.00 x=0 y=30 width=1024 height=660 owner="OpenCode" title="OpenCode"
window id=1072 onscreen=0 layer=0 alpha=1.00 x=0 y=0 width=1024 height=30 owner="OpenCode" title=""
window id=1070 onscreen=0 layer=0 alpha=1.00 x=0 y=0 width=1024 height=30 owner="OpenCode" title=""
window id=1069 onscreen=0 layer=0 alpha=1.00 x=0 y=0 width=1024 height=30 owner="OpenCode" title=""
window_id=1068
window_x=0
window_y=30
window_width=1024
window_height=660
display_scale=2.00
window_bounds_pixels=2048x1320
shareable_window_count=40
shareable_owner_pid=59975
shareable_owner_pid_match=1
shareable_window_id=1068
shareable_window_id_match=1
shareable_application_name="OpenCode"
shareable_bundle_id="ai.opencode.desktop"
shareable_frame=1024x660
shareable_frame_pixels=2048x1320
shareable_frame_size_match=1
filter_content_rect=1024x660
filter_point_pixel_scale=2.00
filter_pixel_width=2048
filter_pixel_height=1320
point_pixel_scale_match=1
filter_pixels_match=1
shareable_pixels_match=1
geometry_precheck=1
expected_pixel_width=2048
expected_pixel_height=1320
image_width=2048
image_height=1320
geometry_exact=1
content_title_bar_pixels=56
content_stats_rect=0,56 2048x1264
unique_colors=41
luma_min=0.00
luma_max=255.00
luma_mean=252.89
luma_stddev=11.23
non_background_ratio=0.0498
non_uniform=1
png_path="/Library/Application Support/ocfleet-capture-spike/output/capture.png"
png_bytes=111076
status=ok
probe: capture_ok window_id=1068 owner_pid=59975 display_scale=2.00 filter_content_rect=1024x660 expected=2048x1320 image=2048x1320 content_title_bar_pixels=56 unique_colors=41 luma_stddev=11.23 non_background_ratio=0.0498 png_bytes=111076 png_sha256=ff6570cbe733cf9273411e442dfbecba6cd34128845ff2ccb2c2608f39afc19d
probe: attribution stage=post-capture excerpt_lines=130
probe: attribution stage=post-capture pid_excerpt_lines=20 required_pid=60705
probe: attribution[post-capture] 2026-12-31 01:11:42.082 Df tccd[196:8423a] [com.apple.TCC:access] AUTHREQ_ATTRIBUTION: msgID=60705.1, attribution={requesting={TCCDProcess: identifier=org.ocfleet.spike.helper-attributed-capture, pid=60705, auid=501, euid=503, binary_path=/Library/Application Support/ocfleet-capture-spike/HelperAttributedCapture-357dc400.app/Contents/MacOS/helper-attributed-capture}, },
probe: attribution[post-capture] 2026-12-31 01:11:42.084 Df tccd[196:84239] [com.apple.TCC:access] AUTHREQ_ATTRIBUTION: msgID=192.2369, attribution={accessing={TCCDProcess: identifier=org.ocfleet.spike.helper-attributed-capture, pid=60705, auid=501, euid=503, binary_path=/Library/Application Support/ocfleet-capture-spike/HelperAttributedCapture-357dc400.app/Contents/MacOS/helper-attributed-capture}, requesting={TCCDProcess: identifier=com.apple.WindowServer, pid=192, auid=88, euid=88, binary_path=/System/Library/PrivateFrameworks/SkyLight.framework/Versions/A/Resources/WindowServer}, },
probe: attribution[post-capture] 2026-12-31 01:11:42.084 Df tccd[196:84239] [com.apple.TCC:access] requestor: TCCDProcess: identifier=com.apple.WindowServer, pid=192, auid=88, euid=88, binary_path=/System/Library/PrivateFrameworks/SkyLight.framework/Versions/A/Resources/WindowServer is checking access for accessor TCCDProcess: identifier=org.ocfleet.spike.helper-attributed-capture, pid=60705, auid=501, euid=503, binary_path=/Library/Application Support/ocfleet-capture-spike/HelperAttributedCapture-357dc400.app/Contents/MacOS/helper-attributed-capture
probe: attribution[post-capture] 2026-12-31 01:11:42.092 Df tccd[196:84239] [com.apple.TCC:access] AUTHREQ_ATTRIBUTION: msgID=192.2370, attribution={accessing={TCCDProcess: identifier=org.ocfleet.spike.helper-attributed-capture, pid=60705, auid=501, euid=503, binary_path=/Library/Application Support/ocfleet-capture-spike/HelperAttributedCapture-357dc400.app/Contents/MacOS/helper-attributed-capture}, requesting={TCCDProcess: identifier=com.apple.WindowServer, pid=192, auid=88, euid=88, binary_path=/System/Library/PrivateFrameworks/SkyLight.framework/Versions/A/Resources/WindowServer}, },
probe: attribution[post-capture] 2026-12-31 01:11:42.092 Df tccd[196:84239] [com.apple.TCC:access] requestor: TCCDProcess: identifier=com.apple.WindowServer, pid=192, auid=88, euid=88, binary_path=/System/Library/PrivateFrameworks/SkyLight.framework/Versions/A/Resources/WindowServer is checking access for accessor TCCDProcess: identifier=org.ocfleet.spike.helper-attributed-capture, pid=60705, auid=501, euid=503, binary_path=/Library/Application Support/ocfleet-capture-spike/HelperAttributedCapture-357dc400.app/Contents/MacOS/helper-attributed-capture
probe: attribution[post-capture] 2026-12-31 01:11:42.093 Df tccd[196:8423a] [com.apple.TCC:access] AUTHREQ_ATTRIBUTION: msgID=60705.2, attribution={requesting={TCCDProcess: identifier=org.ocfleet.spike.helper-attributed-capture, pid=60705, auid=501, euid=503, binary_path=/Library/Application Support/ocfleet-capture-spike/HelperAttributedCapture-357dc400.app/Contents/MacOS/helper-attributed-capture}, },
probe: attribution[post-capture] 2026-12-31 01:11:42.102 Df tccd[196:84239] [com.apple.TCC:access] AUTHREQ_ATTRIBUTION: msgID=513.89, attribution={accessing={TCCDProcess: identifier=org.ocfleet.spike.helper-attributed-capture, pid=60705, auid=501, euid=503, binary_path=/Library/Application Support/ocfleet-capture-spike/HelperAttributedCapture-357dc400.app/Contents/MacOS/helper-attributed-capture}, requesting={TCCDProcess: identifier=com.apple.replayd, pid=513, auid=501, euid=501, binary_path=/usr/libexec/replayd}, },
probe: attribution[post-capture] 2026-12-31 01:11:42.102 Df tccd[196:84239] [com.apple.TCC:access] requestor: TCCDProcess: identifier=com.apple.replayd, pid=513, auid=501, euid=501, binary_path=/usr/libexec/replayd is checking access for accessor TCCDProcess: identifier=org.ocfleet.spike.helper-attributed-capture, pid=60705, auid=501, euid=503, binary_path=/Library/Application Support/ocfleet-capture-spike/HelperAttributedCapture-357dc400.app/Contents/MacOS/helper-attributed-capture
probe: attribution stage=post-capture window_server_accessor_matches=8 required_pid=60705
probe: attribution stage=post-capture window_server_accessor_pid=60705 matches=8
probe: attribution[post-capture] windowserver 2026-12-31 01:11:42.084 Df tccd[196:84239] [com.apple.TCC:access] requestor: TCCDProcess: identifier=com.apple.WindowServer, pid=192, auid=88, euid=88, binary_path=/System/Library/PrivateFrameworks/SkyLight.framework/Versions/A/Resources/WindowServer is checking access for accessor TCCDProcess: identifier=org.ocfleet.spike.helper-attributed-capture, pid=60705, auid=501, euid=503, binary_path=/Library/Application Support/ocfleet-capture-spike/HelperAttributedCapture-357dc400.app/Contents/MacOS/helper-attributed-capture
probe: post_capture_attribution capture_helper_pid=60705 observed_in_tccd=1
probe: capture_output_removed image_present=0
probe: candidate_stop_begin reason=before-revocation-operator-auth pgid=59972
probe: candidate_stop reason=before-revocation-operator-auth owned_remaining=0 group_remaining=0
probe: operator_auth_route candidate_stopped=1 candidate_processes=0 phase=revocation
probe: revoke_consent_begin method=system-settings-ui
probe: revoke_ui begin target=HelperAttributedCapture-357dc400.app
probe: ui_ownership app=settings pid=63536 start_epoch=1798679514 open_marker=1798679514 verified=1 method=launch_token
probe: ui_open app=settings pid=63536 owned=1 opened=1 method=launch_token
probe: revoke_ui checkbox_before=1
probe: revoke_ui checkbox_clicked=1
probe: revoke_ui sheet_present=1
probe: operator_auth credential_source=ephemeral-operator-admin printed=0 candidate_processes=0 candidate_stopped=1 route=console_uid_osascript_stdin system_events_synthetic_keystrokes=1 target_pid=63536 target_owned=1 sheet_expected=privacy_authorization pid_bound=1
probe: revoke_ui auth_clicked=1
probe: revoke_ui status=ok
probe: revoke helper_tcc_rows=kTCCServiceScreenCapture|org.ocfleet.spike.helper-attributed-capture|0|0|4;
probe: revoke helper_grant_present=0 method=system-settings-ui ui_status=ok
probe: verify helper signature=valid identifier=org.ocfleet.spike.helper-attributed-capture cdhash=75f7a93ddcb2fc35406100e4cf61b522f6bedec0 executable_sha256=b6ceb31bf9f882c576e4accbc440945215824179487ca3916ad270040af95659
probe: run helper job=self-after-revoke exit=0 output=/Library/Application Support/ocfleet-capture-spike/output/out/self-after-revoke.out
mode=self-check
effective_uid=503 real_uid=503 process_pid=63740
bundle_id=org.ocfleet.spike.helper-attributed-capture
bundle_path="/Library/Application Support/ocfleet-capture-spike/HelperAttributedCapture-357dc400.app"
executable_path="/Library/Application Support/ocfleet-capture-spike/HelperAttributedCapture-357dc400.app/Contents/MacOS/helper-attributed-capture"
expected_uid=503
uid_match=1
display_id=1
display_bounds=1024x768
display_pixels=1024x768
display_mode_points=1024x768
display_mode_pixels=2048x1536
display_scale=2.00
window_list_readable=1
window_count=48
onscreen_window_count=23
window_server_access=1
preflight=0
status=ok
probe: after_revoke helper_preflight=0
probe: ui_close app=settings pid=63536 owner=verified action=term remaining=0
probe: settings_closed_after_revoke=1
probe: candidate_launch tag=post-revoke pgid=63792 launcher_pid=63792 target=/Applications/OpenCode.app/Contents/MacOS/OpenCode
probe: candidate_pid=63795 console_uid=501 pgid=63792
probe: verify helper signature=valid identifier=org.ocfleet.spike.helper-attributed-capture cdhash=75f7a93ddcb2fc35406100e4cf61b522f6bedec0 executable_sha256=b6ceb31bf9f882c576e4accbc440945215824179487ca3916ad270040af95659
probe: run helper job=candidate-window-poll exit=0 output=/Library/Application Support/ocfleet-capture-spike/output/out/candidate-window-poll.out
probe: candidate_window_ready label=post-revoke poll=1
window id=1094 onscreen=1 layer=0 alpha=1.00 x=0 y=30 width=1024 height=660 owner="OpenCode" title=""
probe: verify helper signature=valid identifier=org.ocfleet.spike.helper-attributed-capture cdhash=75f7a93ddcb2fc35406100e4cf61b522f6bedec0 executable_sha256=b6ceb31bf9f882c576e4accbc440945215824179487ca3916ad270040af95659
probe: run helper job=capture-after-revoke exit=4 output=/Library/Application Support/ocfleet-capture-spike/output/out/capture-after-revoke.out
mode=capture-window
effective_uid=503 real_uid=503 process_pid=64527
bundle_id=org.ocfleet.spike.helper-attributed-capture
bundle_path="/Library/Application Support/ocfleet-capture-spike/HelperAttributedCapture-357dc400.app"
executable_path="/Library/Application Support/ocfleet-capture-spike/HelperAttributedCapture-357dc400.app/Contents/MacOS/helper-attributed-capture"
window_server_access=1
pid=63795
preflight=0
owner_window_count=5
window id=1098 onscreen=0 layer=0 alpha=1.00 x=0 y=0 width=1024 height=30 owner="OpenCode" title=""
window id=1097 onscreen=0 layer=0 alpha=1.00 x=0 y=0 width=1024 height=30 owner="OpenCode" title=""
window id=1095 onscreen=0 layer=0 alpha=1.00 x=0 y=0 width=1024 height=30 owner="OpenCode" title=""
window id=1094 onscreen=1 layer=0 alpha=1.00 x=0 y=30 width=1024 height=660 owner="OpenCode" title=""
window id=1096 onscreen=0 layer=0 alpha=1.00 x=0 y=0 width=1024 height=30 owner="OpenCode" title=""
window_id=1094
window_x=0
window_y=30
window_width=1024
window_height=660
display_scale=2.00
window_bounds_pixels=2048x1320
sck_attempted=1
sck_denied=1
sck_denial=shareable-content-error
sck_error_domain=com.apple.ScreenCaptureKit.SCStreamErrorDomain code=-3801 message=The user declined TCCs for application, window, display capture
refused=1
reason=screen-capture-authorization-absent
status=refused
probe: after_revoke_capture exit=4 refused=1 sck_attempted=1 sck_denied=1 image_present=0
probe: candidate_stop_begin reason=after-post-revoke-capture pgid=63792
probe: candidate_stop reason=after-post-revoke-capture owned_remaining=0 group_remaining=0
probe: ui_ownership_regression_begin
probe: ui_ownership_regression foreign=settings pid=67084 start_epoch=1798679542 open_marker=1798679542 launch_token=fixture_verified probe_launch_token=absent old_predicate_would_claim=1
probe: ui_ownership app=settings verified=0 reason=launch_token_not_observed
probe: ui_open app=settings refused=1 reason=existing_process pids=67084 owned=0 signalled=0
probe: ui_close app=settings owned=0 foreign_pids=67084 signalled=0
probe: ui_ownership_regression foreign=settings pid=67084 launch_token=fixture_verified claim_refused=1 open_refused=1 close_signalled=0 alive_after=1 result=pass
probe: cleanup_begin
probe: cleanup candidate_owned_processes_remaining=0
probe: cleanup candidate_processes_remaining=0
probe: cleanup other_candidate_processes=0 signalled=0
probe: cleanup candidate_app_present=1
probe: cleanup candidate_executable_present=1
probe: cleanup helper_job_loaded=0
probe: cleanup helper_job_plist_present=0
probe: ui_close app=consent-alert pid=57010 owner=verified prompt_names_run_bundle=1 action=term remaining=0
probe: cleanup ui_foreign_processes=1 pids=67084 signalled=0
probe: cleanup ui_processes_remaining=0
probe: cleanup helper_processes_remaining=0
probe: cleanup tcc_reset_status=0
probe: cleanup helper_user_present=0
probe: cleanup helper_group_present=0
probe: cleanup operator_user_present=0
probe: cleanup spike_root_present=0
probe: cleanup probe_dir_present=0
probe: cleanup sudoers_restore=ok
probe: cleanup candidate_admin_group_restored=1
probe: cleanup candidate_admin_group_match=1 admin=1
probe: cleanup sudoers_snapshot=baseline
probe: cleanup visudo_baseline_match=1 status=1
probe: cleanup candidate_sudo_n_status=0
probe: cleanup candidate_sudo_baseline_match=1
probe: cleanup sudoers_backup_present=0
probe: cleanup helper_grant_present=0
probe: cleanup helper_tcc_rows=none
probe: cleanup helper_tcc_rows_match_baseline=1
probe: cleanup console_user=admin
probe: cleanup work_dir_present=0
probe: cleanup lock_present=0
probe: cleanup status=ok
probe: cleanup_end
probe: ui_ownership_regression_fixture_cleanup pid=67084 identity_verified=1 launch_token_verified=1 action=term remaining=0 result=pass
probe: probe_result=NO-GO consent_criterion=unproven reason=scripted_system_events_automation_not_live_operator_consent cleanup=ok
```

`probe: cleanup status=ok` and the final
`probe: probe_result=NO-GO consent_criterion=unproven
reason=scripted_system_events_automation_not_live_operator_consent cleanup=ok`
line (exit code 1) were emitted only after the explicit cleanup call; the
untouched worktree contains no images or local metadata.

## Key finding: keep the bundle metadata readable for TCC attribution

An earlier iteration locked the whole helper bundle (directories `0750`,
`Info.plist` `0640`) to keep the candidate out. That blocked LaunchServices
from resolving the bundle for the console user while the helper ran as a
non-admin helper UID, so TCC stored the approval as a path-keyed row
(`client_type=1`) for a process whose access subject was the bundle
identifier. The approved row never matched on subsequent access checks;
`CGPreflightScreenCaptureAccess` remained false and TCC logged
`authValue=1, authReason=5` despite `auth_value=2` in the database.

Leaving the bundle directories `0755` and `Info.plist` `0644` (root-owned)
while keeping the executable `0750` owned by `root:<helper-group>` fixed the
chain: TCC logged `BUNDLE_ATTRIBUTION` and `TCCDBundle`, stored/updated the
approval as bundle identifier `org.ocfleet.spike.helper-attributed-capture`
(`client_type=0`), preflight became true immediately, and capture succeeded.
The candidate can read only the metadata; it still cannot read, execute, copy,
modify, replace, or delete the signed executable or bundle contents, and an
untrusted copy fails signature verification. The same permissions are required
in any production adoption so the approved helper cannot be invoked by the
candidate.

## Limitations

- The helper is ad-hoc signed for this spike. Production needs a real signing
  identity, hardened runtime/notarization as required, and a designated
  requirement stable across updates; the probe pin (`CDHash` + executable
  SHA-256) is specific to the built spike binary.
- Verified on one macOS version (26.6.2) and one desktop app version (OpenCode
  2.6.1), at backing scale 2.00 (display mode `2048x1536` pixels over
  `1024x768` points). Other scales and host window managers/apps still need
  coverage; geometry compares `SCWindow.frame`/`SCContentFilter.contentRect`
  times `pointPixelScale` against `CGWindow` bounds times the display mode
  scale.
- The guest has SIP disabled and pre-existing automation ScreenCapture grants.
  The probe proves the helper used only its own new bundle-ID grant and did not
  use an automation grant for capture, but SIP-enabled and clean-image behavior
  (especially System Settings accessibility/UI automation) has not been
  validated here.
- Consent approval and revocation are scripted through `osascript` and System
  Events guest automation using pre-existing automation permissions and the
  ephemeral operator admin credential. The probe proves the helper-specific
  grant UI mechanics, but live-operator consent without pre-existing
  automation permissions is unproven; this is not a human consent experience.
  Because the acceptance criterion requires explicit helper-specific consent
  without an automation grant, the verdict for that criterion is NO-GO. A
  production flow needs its own explicit operator-consent UX/credential path
  without pre-existing automation permissions and should not create ephemeral
  admin accounts.
- The existing console account is temporarily removed from `admin` and runs as
  a standard account; this is not a separate non-admin login session. The guest
  auto-login credential in `/etc/kcpassword` remains mode `644` and is readable
  by the candidate; the probe decodes it with the real 11-byte XOR key in root
  memory to verify that it authenticates; the `dscl . -authonly` check passes
  the decoded credential as a process argument briefly while no candidate
  process is running, and the `sudo -S`/`su` controls pass it over stdin, to
  test that it has no administrator rights and cannot obtain root. The
  ephemeral operator admin credential is random, root-owned, and not readable
  by the candidate (operator user plist denied); it is fed to console-UID
  `osascript` stdin only while the OpenCode candidate process is stopped and
  verified absent, and System Events then sends it as synthetic keystrokes
  into the System Settings authorization fields in the console GUI session,
  with System Settings closed before the candidate is relaunched. This is not
  root-memory-only and does not stop at the `osascript` input stream: plaintext
  briefly exists in the console-UID `osascript` process/input stream and in
  the synthetic keyboard event route into the console session, residual
  non-candidate console-UID OS processes remain, and a live-operator or
  separate-session credential route would be stronger.
- The probe mutates the console account's admin membership and sudo state and
  creates ephemeral users and a System Settings consent UI in the console
  session. It is only safe on a dedicated, disposable guest image with no other
  guest runs active. Its root-only lock excludes only other copies of this
  probe, not other runner jobs or workloads; cleanup restores the console
  account's admin membership and sudoers snapshot and removes its own
  resources, but a concurrent guest workload could be disturbed by the
  temporary demotion and UI automation. On a shared clone, run it only when no
  other guest runs are active, and prefer a dedicated disposable image.
- Shared-VM safety relies on the lock and guards refusing any pre-existing
  candidate app/service, consent alert, System Settings, or spike resource.
  The lock does not prevent another runner job from starting OpenCode
  concurrently; cleanup stops only this probe's candidate process tree/process
  group, identified by its unique launch token and dedicated session, and
  reports other matching processes without signalling them. UI teardown is
  also ownership-scoped: the probe records the consent alert PID only after
  its prompt names this run's unique bundle, and teardown signals it only when
  the process PID/start identity and a currently present run-specific prompt
  window are re-verified immediately before TERM; `NO_WINDOW` or changed prompt
  text leaves the process untouched and reports incomplete cleanup, and no
  SIGKILL escalation is used. Every System Settings UI script resolves the
  process by its verified PID and checks executable identity; authorization
  requires the expected Privacy sheet and aborts before credential entry if
  the target is ambiguous or changes. System Settings ownership requires the
  per-launch environment token verified with `ps eww` plus executable path and
  start time, re-verified immediately before TERM, with no SIGKILL escalation.
  If ownership cannot be established it reports incomplete cleanup without
  signalling the process and logs foreign UI processes without touching them.
  A guarded regression launches a foreign System Settings instance after the
  absence check and open marker with its own distinct per-launch environment
  token, records its PID only after verifying that token, executable path, and
  start time (with the probe's token absent), and proves it is not claimed,
  opened as owned, closed, or signalled and survives cleanup
  (`cleanup ui_foreign_processes=1 pids=... signalled=0`). The fixture launcher
  then closes it only when its launch token, executable path, and start time
  are re-verified immediately before TERM; otherwise it leaves the process
  untouched and reports incomplete cleanup. The probe moves only
  candidate-specific passwordless-sudo drop-ins and leaves `/etc/kcpassword`
  mode unchanged. A dedicated disposable image is still preferred.
- Because the spike VM is a mutable clone, earlier exploratory path-keyed
  attempts left non-granting denied/pending TCC rows (`auth_value=0`,
  `auth_reason=4`). No helper ScreenCapture grant remains; this run's bundle-ID
  row was removed to baseline. A dedicated disposable image should start with
  no helper rows and be disposed or reset flexibly.
- Cleanup's UI revocation leaves a denied helper row in this guest; cleanup
  then runs `tccutil reset ScreenCapture` for the helper bundle identifier to
  remove it. Cleanup logs TCC baseline mismatches without failing, but fails if
  any helper grant remains. The post-capture WindowServer attribution check
  requires a WindowServer accessor line whose `pid` is the capture helper PID;
  TCC excerpt presence of the capture PID is logged and was observed in this
  run.
- The blank-image detector is a feasibility threshold (`unique_colors >= 8`,
  `luma_stddev >= 2.0`, `non_background_ratio >= 0.01`) computed on the content
  area below the title bar, and does not assert semantic content fidelity.
- `rm -rf` against the root-owned bundle exited 0 with no effect on this BSD
  userland; the probe therefore also requires `rmdir` denial and verifies the
  bundle remains present and signature-valid, rather than trusting the exit
  code alone.
- No shipping code, production entrypoint, or fleet read/write path changed;
  this is spike evidence and harness only.
