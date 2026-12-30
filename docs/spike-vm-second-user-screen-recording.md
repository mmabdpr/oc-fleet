# Feasibility: second-user app launch and screen capture in a macOS guest

This note records a time-boxed experiment in a macOS virtual machine. It asked two questions before any capture helper is built:

1. Can the installed OpenCode desktop app run under a second user account?
2. Can a capture helper obtain screen recording permission there?

## Verdicts

| Question | Verdict | Go? |
| --- | --- | --- |
| Run the app under a second account that has no graphical login | Disproved under these conditions: the app exited with status 1 because that account had no window server session. | No |
| Capture the screen from that second account | Disproved under these conditions: `screencapture` failed with `could not create image from display`. | No |
| A separately installed helper obtains screen recording permission | Unproven: the permission checks were attributed to the process chain that started the probe, which already held a grant. | No |

**Recommendation:** do not build a capture helper that depends on a second account started with `launchctl asuser`.

A possible next experiment, not tested here, is to capture inside the desktop session that is already logged in. It would need to check the image content and establish which executable macOS holds responsible for the capture.

A second account with its own graphical login was also not tested. The probe does not log anyone in or restart the guest.

## Test environment

- macOS 26.6.2 (build 25G83) guest.
- System Integrity Protection **disabled**.
- OpenCode desktop 2.6.1 (`ai.opencode.desktop`) in `/Applications`.
- One account logged in at the console, with `WindowServer`, `loginwindow`, `Dock`, and `Finder` running.
- Probe process chain: `tart-guest-agent` → `sudo` → `bash`, running as root.

## How to reproduce

The probe is [`plugin/test/e2e/spikes/second-user-probe.sh`](../plugin/test/e2e/spikes/second-user-probe.sh). Run it only through the [VM runner](testing-vm-runner.md), against a running clone that the runner owns:

```sh
bash scripts/oc-fleet-vm.sh check
bash scripts/oc-fleet-vm.sh exec --as-root -- \
  bash -c "$(git show HEAD:plugin/test/e2e/spikes/second-user-probe.sh)" second-user-probe
```

The script refuses to run unless it is root inside a macOS virtual machine. It creates an account with a random name, and on exit removes that account, its home directory, and its processes.

The experiment was run twice with the same verdicts. Both `check` and `exec` exited with status 0. An `exec` status of 0 means the probe finished and cleaned up, not that either question was answered with yes.

## Observations

### App launch

The launch command, run by the probe:

```text
launchctl asuser <uid> sudo -u <account> -H /Applications/OpenCode.app/Contents/MacOS/OpenCode
```

The app process existed after 2 seconds and was gone at the 30-second check. The launch command exited with status 1, and the app printed:

```text
opencode-rune: starting local OpenCode background service (pid <pid>)
event loop: no window server session (no one is logged in to this Mac)
```

- `launchctl print gui/<uid>` failed (no graphical session domain); `launchctl print user/<uid>` succeeded.
- A window list query for the app process returned no windows. The second account could not read the window list at all.
- The background service that the app started **kept running after the app exited**. A harness that launches the app must stop it.

### Screen capture

Each row ran `CGPreflightScreenCaptureAccess()` from a small program compiled by the probe, then `/usr/sbin/screencapture -x <file>`.

| Ran as | Preflight | `screencapture` | Image |
| --- | --- | --- | --- |
| root | `true` | exit 0 | 2048 × 1536 |
| Logged-in console account | `true` | exit 0 | 2048 × 1536 |
| Second account | `true` | exit 1, `could not create image from display` | none |

- The preflight reported `true` for the second account even though its capture failed, so the preflight alone does not show that capture works.
- A read-only query of the system permission database listed screen capture grants for `tart-guest-agent`, the shells, and other automation tools. This explains why a program started by this chain passes the preflight.

## Limitations

- **Image content was not inspected.** The images stayed in the guest and were deleted. An exit status of 0 and an image of the right size do not show that application windows are visible in it.
- **The helper was a stand-in.** It was compiled and started by the probe, so it says nothing about an installed, signed helper with its own permission entry.
- **Disabled System Integrity Protection** and the existing grants mean the permission results cannot be applied to an ordinary Mac.
- **One guest, one app version.** Other macOS or app versions may behave differently.
