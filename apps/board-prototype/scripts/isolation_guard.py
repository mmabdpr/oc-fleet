#!/usr/bin/env python3
"""Fail-closed isolation guard for the board app's real UI launch paths.

Every launch check, measurement run, and packaged smoke launch that starts the
native board window must run inside the disposable VM runner. This guard is the
first action of those paths: it accepts the runtime only when the runner's
marker is present, the kernel reports a virtualized machine, and a live
root-owned isolation channel attests the current run and repository with a
fresh nonce. A host invocation, a missing marker, or a self-issued marker on a
persistent workstation is refused before any UI process is spawned.

The guard mirrors the plugin's TypeScript runtime isolation guard. The VM
runner starts the root-owned channel agent inside the guest and exports the
marker, channel path, and run id, so the same runner covers both kinds of real
UI test. The operating-system facts and the channel transport are injected at
the command-line composition root and unit-tested through the owned ports.
"""

from __future__ import annotations

import argparse
import json
import os
import platform
import re
import secrets
import socket
import stat
import subprocess
import sys
from dataclasses import dataclass
from typing import Callable, Mapping, Protocol, Sequence, TextIO

MARKER_ENV = "OC_FLEET_UI_ISOLATION"
CHANNEL_ENV = "OC_FLEET_UI_ISOLATION_CHANNEL"
RUN_ENV = "OC_FLEET_UI_ISOLATION_RUN"
MARKERS = ("vm", "ci")
EXIT_REFUSED = 3
COMMAND_TIMEOUT_SECONDS = 5.0
SOCKET_TIMEOUT_SECONDS = 5.0
VIRTUALIZATION_VENDORS = (
    "parallels",
    "qemu",
    "vmware",
    "virtualbox",
    "kvm",
    "google compute",
    "virtual machine",
)
GUIDANCE = (
    "real board UI launches must run inside the disposable VM runner "
    "(python3 scripts/run_ui_tests_vm.py --suite board); see docs/TESTING.md"
)


@dataclass(frozen=True)
class SocketInfo:
    """The part of a socket's file metadata the ownership policy checks."""

    is_socket: bool
    uid: int


class ChannelFacts(Protocol):
    """Owned port over the file and user facts of the isolation channel."""

    def lstat(self, path: str) -> SocketInfo:
        """Return the socket type and owner of ``path``."""

    def current_uid(self) -> int | None:
        """Return the effective user id, or None when the platform has none."""

    def can_write(self, path: str) -> bool:
        """Return whether the current user may write inside ``path``."""


class SystemChannelFacts:
    """Production adapter over the operating system's file and user facts."""

    def lstat(self, path: str) -> SocketInfo:
        info = os.lstat(path)
        return SocketInfo(stat.S_ISSOCK(info.st_mode), info.st_uid)

    def current_uid(self) -> int | None:
        return getattr(os, "getuid", lambda: None)()

    def can_write(self, path: str) -> bool:
        return os.access(path, os.W_OK)


def read_system_file(path: str) -> str | None:
    """Read an operating-system fact, treating a missing file as no fact."""
    try:
        with open(path, "r", encoding="utf-8", errors="replace") as handle:
            return handle.read()
    except OSError:
        return None


def read_mac_virtualization(sysctl: str = "/usr/sbin/sysctl") -> str | None:
    """Read the macOS kernel's hypervisor report, or None when unavailable."""
    try:
        result = subprocess.run(
            [sysctl, "-n", "kern.hv_vmm_present"],
            check=False,
            capture_output=True,
            text=True,
            timeout=COMMAND_TIMEOUT_SECONDS,
        )
    except (OSError, subprocess.SubprocessError):
        return None
    return "hypervisor" if result.returncode == 0 and result.stdout.strip() == "1" else None


def detect_virtualization(
    system: str,
    read_file: Callable[[str], str | None],
    read_mac: Callable[[], str | None],
) -> str | None:
    """Detect a virtualized kernel from operating-system facts only.

    No caller-owned environment variable or marker file participates, so a
    self-issued marker cannot satisfy this check. Windows guests are
    unsupported because the runner's disposable integration gate covers macOS
    and Linux guests only. The platform name is compared case-insensitively so
    the real ``platform.system()`` spellings ("Darwin" and "Linux") work.
    """
    system = system.lower()
    if system == "darwin":
        return read_mac()
    if system != "linux":
        return None
    product = (read_file("/sys/class/dmi/id/product_name") or "").strip().lower()
    for vendor in VIRTUALIZATION_VENDORS:
        if vendor in product:
            return f"dmi:{vendor}"
    hypervisor_type = (read_file("/sys/hypervisor/type") or "").strip()
    if hypervisor_type:
        return hypervisor_type
    cpuinfo = read_file("/proc/cpuinfo") or ""
    if re.search(r"(^|\s)hypervisor(\s|$)", cpuinfo, re.MULTILINE):
        return "hypervisor"
    return None


def current_virtualization(
    system: Callable[[], str] = platform.system,
    read_file: Callable[[str], str | None] = read_system_file,
    read_mac: Callable[[], str | None] = read_mac_virtualization,
) -> str | None:
    """Production probe wired by the command-line composition root."""
    return detect_virtualization(system(), read_file, read_mac)


def canonical_path(path: str | os.PathLike[str]) -> str:
    """Resolve a path to its physical form, anchoring a missing suffix.

    Existing paths go through the operating system's resolver so aliases such
    as the macOS ``/tmp`` -> ``/private/tmp`` link compare equal. A path that
    does not exist yet is anchored to its nearest existing ancestor.
    """
    absolute = os.path.abspath(os.fspath(path))
    suffix: list[str] = []
    existing = absolute
    while not os.path.exists(existing):
        suffix.insert(0, os.path.basename(existing))
        existing = os.path.dirname(existing)
    physical = os.path.realpath(existing)
    return os.path.join(physical, *suffix) if suffix else physical


def is_inside(child: str | os.PathLike[str], parent: str | os.PathLike[str]) -> bool:
    """Return whether ``child`` is equal to or below ``parent`` physically."""
    nested = os.path.relpath(canonical_path(child), canonical_path(parent))
    return nested == os.curdir or (not nested.startswith(f"..{os.sep}") and nested != os.pardir)


def socket_problem(path: str, facts: ChannelFacts) -> str | None:
    """Return why ``path`` is not a live runner-owned channel, or None.

    The channel socket must be a Unix socket owned by root in a directory the
    non-root test user cannot write, and the inspecting process must not be
    root itself (root could replace the socket).
    """
    try:
        info = facts.lstat(path)
    except OSError:
        return "the isolation channel socket is missing"
    if not info.is_socket:
        return "the isolation channel path is not a Unix socket"
    if info.uid != 0:
        return "the isolation channel socket is not owned by root"
    uid = facts.current_uid()
    if uid is None:
        return "the current user cannot be determined"
    if uid == 0:
        return "the test process runs as root"
    if facts.can_write(os.path.dirname(path)):
        return "the isolation channel directory is writable by the test user"
    return None


def read_channel(path: str, nonce: str, timeout: float = SOCKET_TIMEOUT_SECONDS) -> str | None:
    """Send ``nonce`` to the Unix socket and return its newline-terminated reply."""
    try:
        with socket.socket(socket.AF_UNIX, socket.SOCK_STREAM) as connection:
            connection.settimeout(timeout)
            connection.connect(path)
            connection.sendall((nonce + "\n").encode("utf-8"))
            data = b""
            while not data.endswith(b"\n") and len(data) < 65536:
                chunk = connection.recv(4096)
                if not chunk:
                    break
                data += chunk
    except (OSError, ValueError):
        return None
    return data.decode("utf-8", errors="replace") if data else None


def parse_attestation(text: str | None) -> dict[str, object] | None:
    """Parse the channel's JSON answer, requiring a JSON object."""
    if text is None:
        return None
    try:
        parsed = json.loads(text)
    except ValueError:
        return None
    if not isinstance(parsed, dict):
        return None
    return parsed


def attest_channel(
    path: str,
    nonce: str,
    *,
    facts: ChannelFacts | None = None,
    reader: Callable[[str, str], str | None] = read_channel,
) -> dict[str, object] | None:
    """Check the socket ownership policy and then perform the live handshake."""
    channel_facts = SystemChannelFacts() if facts is None else facts
    if socket_problem(path, channel_facts) is not None:
        return None
    return parse_attestation(reader(path, nonce))


def new_nonce() -> str:
    """Return a fresh challenge that only the live channel can echo."""
    return secrets.token_hex(16)


def verification_problem(
    marker: str,
    env: Mapping[str, str],
    cwd: str,
    virtualization: str | None,
    channel: Callable[[str, str], dict[str, object] | None],
) -> str | None:
    """Return why the marked runtime is not a verified isolated guest."""
    if marker not in MARKERS:
        return f"the runtime isolation marker is missing or unknown ({MARKER_ENV}); set it to vm inside the disposable VM runner"
    if not virtualization:
        return "the operating system does not report a virtualized kernel; a self-issued isolation marker is not proof"
    channel_path = env.get(CHANNEL_ENV)
    if not channel_path:
        return f"runtime isolation channel is missing ({CHANNEL_ENV})"
    if not os.path.isabs(channel_path):
        return "runtime isolation channel path is not absolute"
    challenge = new_nonce()
    attestation = channel(channel_path, challenge)
    if attestation is None:
        return "the runner-owned isolation channel did not attest this run"
    if attestation.get("nonce") != challenge:
        return "the isolation channel answered a different challenge"
    run = env.get(RUN_ENV)
    if not run:
        return f"runtime isolation channel has no expected run ({RUN_ENV})"
    if attestation.get("run") != run:
        return "the isolation channel names a different run"
    repo = attestation.get("repo")
    if not isinstance(repo, str) or not os.path.isabs(repo):
        return "the isolation channel does not name an absolute repository"
    if not is_inside(cwd, repo):
        return "the test process is not running inside the attested repository"
    if marker == "ci":
        if (
            env.get("CI") != "true"
            or env.get("GITHUB_ACTIONS") != "true"
            or env.get("RUNNER_ENVIRONMENT") != "github-hosted"
        ):
            return "the runtime is not a GitHub-hosted disposable runner"
        if env.get("GITHUB_RUN_ID") != run:
            return "the isolation channel does not match the GitHub run id"
        workspace = env.get("GITHUB_WORKSPACE")
        if not workspace or canonical_path(workspace) != canonical_path(repo):
            return "the isolation channel does not match GITHUB_WORKSPACE"
    return None


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(
        prog="isolation_guard.py",
        description="Refuse to launch the native board UI outside the disposable VM runner.",
    )
    parser.add_argument("--surface", required=True, help="human-readable launch path name")
    return parser


def main(
    argv: Sequence[str] | None = None,
    *,
    env: Mapping[str, str] | None = None,
    cwd: str | os.PathLike[str] | None = None,
    detect: Callable[[], str | None] | None = None,
    channel: Callable[[str, str], dict[str, object] | None] | None = None,
    stdout: TextIO = sys.stdout,
    stderr: TextIO = sys.stderr,
) -> int:
    """Entry point with injected environment, filesystem, and channel ports."""
    args = build_parser().parse_args(argv)
    environment = os.environ if env is None else env
    working_directory = os.getcwd() if cwd is None else os.fspath(cwd)
    detect_vm = current_virtualization if detect is None else detect
    attest = attest_channel if channel is None else channel
    problem = verification_problem(
        environment.get(MARKER_ENV, ""),
        environment,
        working_directory,
        detect_vm(),
        attest,
    )
    if problem is not None:
        print(f"board-prototype: refusing to run {args.surface} on the host: {problem}", file=stderr)
        print(f"board-prototype: {GUIDANCE}", file=stderr)
        return EXIT_REFUSED
    print(f"board-prototype: verified disposable-VM isolation for {args.surface}", file=stdout)
    return 0


if __name__ == "__main__":
    sys.exit(main())
