# Feasibility: console-account candidate isolation and root-helper capture in a macOS guest

This note records a time-boxed experiment in a macOS virtual machine. It tested two preconditions for a trusted capture helper before any production capture code is written:

1. Can the logged-in console GUI account that runs the candidate desktop app be stripped of passwordless sudo in the clone and proven unable to escalate or to touch a root-owned capture helper and channel?
2. Can a root-launched, digest-pinned helper capture the running candidate app's real on-screen window as a non-blank image with matching geometry, and does macOS attribute the screen recording permission to the helper path?

## Verdicts

| Question | Verdict under these conditions | Go? |
| --- | --- | --- |
| Strip the console candidate account of passwordless sudo and isolate it from the helper | Proven: the clone's passwordless sudo grant was removed and restored on exit; `sudo -n true` and `sudo -n -u root id` failed; the candidate could not read, execute, or modify the root-owned helper; connecting to the root-only channel failed with `EACCES`; the helper rejected the candidate peer UID and a wrong nonce. | Yes |
| Root LaunchDaemon helper captures the candidate window with helper-attributed screen recording permission | Disproved: macOS attributed the permission checks to the helper path, but there was no ScreenCapture grant row for that path, the helper preflight reported no access, and the ScreenCaptureKit request did not complete before its timeout. No image was produced. | No |
| Direct root helper captures the candidate window | Captured a real 1024 × 660 non-blank window, but the permission came from the existing grant of the guest automation agent that is the helper's responsible process; the TCC database had no helper-path row, so attribution is ambiguous and not to the helper. | No |

**Recommendation: NO-GO** for the root-helper design as tested, because capture is not proven with screenshot permission attributed to the helper path. The candidate-isolation half of the design is proven in this clone.

A direct root helper works here only because the guest automation agent already holds a screen recording grant. That cannot be assumed on an ordinary Mac, and it does not establish helper-path attribution. Before building production capture, decide how a helper would obtain its own screen recording grant; if that requires explicit administrator approval of a bundled app or helper identity, test that approval path separately.

## Test environment

- macOS 26.6.2 (build 25G83) guest.
- System Integrity Protection **disabled**.
- OpenCode desktop 2.6.1 (`ai.opencode.desktop`) in `/Applications`.
- One account logged in at the console, with `WindowServer`, `loginwindow`, `Dock`, and `Finder` running and a GUI session domain present.
- The console account was a member of the `admin` group and had a passwordless sudo file in `/etc/sudoers.d` granting `NOPASSWD: ALL`. The baseline `sudo -n true` as the console user succeeded.
- The system TCC database already held ScreenCapture grants for `/bin/bash`, `/bin/zsh`, `/usr/bin/python3`, `/usr/bin/swift`, `/usr/bin/osascript`, the guest automation agent, and SSH sessions. The helper path had no pre-existing ScreenCapture row.
- The probe ran as root inside the guest through the guarded VM runner; `launchctl managername` reported `Aqua`. No image was captured on the host.

## How to reproduce

The probe files are:

- [`plugin/test/e2e/spikes/console-candidate-probe.sh`](../plugin/test/e2e/spikes/console-candidate-probe.sh)
- [`plugin/test/e2e/spikes/console-capture-helper.m`](../plugin/test/e2e/spikes/console-capture-helper.m)

Run the probe only through the [VM runner](testing-vm-runner.md), against a running clone the runner owns. The runner command copies both probe files into the guest as base64 arguments and passes them to the probe:

```sh
bash scripts/oc-fleet-vm.sh check
probe_b64="$(base64 -i plugin/test/e2e/spikes/console-candidate-probe.sh | tr -d '\n')"
helper_b64="$(base64 -i plugin/test/e2e/spikes/console-capture-helper.m | tr -d '\n')"
bash scripts/oc-fleet-vm.sh exec --as-root -- \
  bash -c '
    set -u
    stage="$(mktemp -d /private/tmp/console-candidate-probe-stage.XXXXXX)" || exit 3
    chmod 0755 "$stage"
    printf %s "$1" | base64 -d > "$stage/probe.sh" || exit 3
    printf %s "$2" | base64 -d > "$stage/helper.m" || exit 3
    bash "$stage/probe.sh" "$stage/helper.m"
    status=$?
    rm -rf -- "$stage"
    exit "$status"
  ' console-candidate-probe "$probe_b64" "$helper_b64"
```

The probe exits nonzero when any check fails or attribution is ambiguous; a NO-GO result therefore exits with status 1 while still completing cleanup. It refuses to run unless it is root in a macOS virtual machine, the console user has a GUI session, the installed app exists, and no helper or channel directory and no helper-path TCC row already exist.

## What the probe checks

- **Console account strip.** The probe records the baseline `visudo -c` state and candidate sudo result, refuses to edit symlinked sudoers entries before making any change, backs up passwordless sudo drop-ins from `/etc/sudoers.d` and the main sudoers file in separate root-only backup directories, removes the drop-ins from `/etc/sudoers.d`, comments NOPASSWD lines in `/etc/sudoers` if any exist, and validates sudoers with a checked `visudo -c` exit status; a nonzero status fails the probe before the helper is compiled and rolls back. It then requires `sudo -n true` and `sudo -n -u root id` to fail as the candidate. The cleanup trap restores passwordless sudo files and `/etc/sudoers` first from the backup copies, validates restored sudoers against the baseline, and compares the restored candidate passwordless sudo result against the baseline in both directions before stopping daemons and processes and removing installed files and other guest changes; it keeps the backup copies until restored sudoers validation matches the baseline and the candidate passwordless sudo result matches the baseline, deleting them with the temporary directory only on success. Rollback applies whenever an edit may have occurred, including early exits under Bash 3.2 with `set -u`. If rollback fails, cleanup reports the failure, preserves the backup directory and original nonzero exit status, and continues the remaining cleanup.
- **Helper installation.** It compiles `console-capture-helper.m` with `clang -fobjc-arc -O2 -Wall -Wextra` and the Foundation, CoreGraphics, ImageIO, and ScreenCaptureKit frameworks, installs the binary at `/usr/local/libexec/ocfleet-capture-helper/helper` in a root:wheel 0700 directory with root:wheel 0500 mode, and verifies the installed SHA-256 digest equals the built digest. The channel directory is root:wheel 0700.
- **Candidate negative controls.** As the console user it attempts to read and execute the helper, create a file in the helper directory, append to, overwrite, and chmod the helper binary, then rechecks mode, owner, and digest. It opens a root-only channel socket (mode 0600) and requires the candidate client to fail with `EACCES` (errno 13). It also runs a looser test socket (mode 0666) to prove the helper itself rejects the candidate peer UID even with the correct nonce, rejects a root client with the wrong nonce, and accepts a root client with the matching nonce, recording each outcome. Peer UID and outcome assertions match the fixed connection-record prefix and suffix fields rather than client-supplied nonce text.
- **App window and capture.** It launches `/Applications/OpenCode.app` as the console user in the GUI session, waits for an on-screen layer-0 window at least 200 × 200 points, and records the window list. It then asks a temporary root LaunchDaemon to run the installed helper to capture that window, and separately runs the installed helper as a direct child of the root probe shell. A capture is accepted only when the probe reports `status=ok`, `geometry_exact=1`, `non_uniform=1`, the image size is 1024 × 660 matching the window list, and pixel statistics show variance (`unique_colors >= 8`, luminance standard deviation `>= 2`, non-background ratio `>= 0.01`). Finally it requires a `kTCCServiceScreenCapture` row in the system TCC database whose `client` equals the installed helper path and whose `auth_value` is 2.

## Observations

### Candidate isolation

- The baseline console account had passwordless sudo: `/etc/sudoers.d/admin-nopasswd` contained `admin ALL=(ALL) NOPASSWD: ALL` and `sudo -n true` exited 0.
- After the probe moved that file into the root-only backup directory and ran `visudo -c`, both `sudo -n true` and `sudo -n -u root /usr/bin/id` exited 1 with `sudo: a password is required`.
- All candidate attempts against the installed helper and its directory failed with `Permission denied`; the helper digest and root:wheel 0500 mode were unchanged.
- The root-only channel socket was `root:wheel 0600` inside a `root:wheel 0700` directory. The candidate client got `connected=0 errno=13 error=Permission denied`.
- On the looser test socket the helper recorded `peer_uid=501` with `nonce_match=1 accepted=0`, rejected `peer_uid=0` with `nonce_match=0 accepted=0`, and accepted `peer_uid=0` with `nonce_match=1 accepted=1`.
- Cleanup restored `/etc/sudoers.d/admin-nopasswd`, restored candidate passwordless sudo, removed the LaunchDaemon plist, helper directory, channel directory, and temporary directory, and left no app processes from the probe. The restored `visudo -c` output and exit status matched the baseline (the clone's original sudoers file emits a pre-existing mode warning).

### Capture and TCC attribution

The candidate app exposed one on-screen layer-0 window, `1024 × 660` at `(0, 30)`.

| Launch path | Preflight | Result | TCC database row for helper path |
| --- | --- | --- | --- |
| Root LaunchDaemon (`launchctl bootstrap system`) with installed helper | `0` | `status=error`, `error=shareable-content-timeout`; no image | none |
| Direct root child of the probe shell | `1` | `status=ok`; image `1024 × 660`; `geometry_exact=1`; `non_uniform=1`; 75 quantized colors; mean luminance 252.39, range 0–255, standard deviation 11.11, non-background ratio 0.0620; PNG 56,872 bytes | none |

- The LaunchDaemon helper's TCC log records `AUTHREQ_SUBJECT: ... subject=/usr/local/libexec/ocfleet-capture-helper/helper`, so the permission check is attributed to the helper path. However, the system TCC database had no ScreenCapture row for the helper path after the attempt, `CGPreflightScreenCaptureAccess()` returned false, and the ScreenCaptureKit shareable-content request did not complete within 20 seconds. The helper was stopped by its own timeout and no PNG was written.
- The direct root helper captured the window with matching geometry and non-blank pixels, but its TCC log names the guest automation agent as the responsible process and the requesting helper as the child process. The TCC database still had no helper-path row. This capture therefore relied on the parent chain's existing grant, not on permission attributed to the helper path.
- The probe's fail-closed checks tripped on the missing helper-path row and the LaunchDaemon capture failure, printing `RESULT recommendation=NO-GO` and exiting with status 1.

## Limitations

- The guest has System Integrity Protection disabled and pre-existing ScreenCapture grants for shells and the guest automation agent. Those grants explain the direct root capture and do not represent an ordinary Mac. The probe explicitly fails closed on pre-existing helper-path grants and on capture success without a helper-path grant row.
- No user interaction with a screen recording approval prompt was tested. The root LaunchDaemon request did not complete on its own; whether an administrator could approve a helper path through System Settings in a real installation is unproven by this experiment.
- The probe tested one macOS version (26.6.2) and one app version (OpenCode desktop 2.6.1). Other versions may attribute permissions differently.
- The probe mutates console sudoers in the disposable clone and restores it on exit. A crash before the cleanup trap could leave the clone modified; re-provisioning or stopping and replacing the owned clone handles that state.
- The blank detector requires both pixel variance and exact window-bounds geometry, which could reject very flat content or display-resolution differences. It passed the real app window here; it was not calibrated against other apps.
- Window ids, process ids, and pixel statistics vary between runs; the geometry, digest, permission, and attribution checks do not.
