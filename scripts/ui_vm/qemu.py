"""QEMU adapter for the isolated UI-test VM runner.

QEMU runs in the foreground behind an owned process handle: teardown asks the
operating system to stop exactly the child the runner started and waits for
that child to exit. A numeric PID is never rediscovered and signalled, so a
reused PID cannot target an unrelated host process. Recovery files are removed
only after the owned process has exited; if exit cannot be confirmed they are
kept for manual inspection.

Only structured machine, CPU, and firmware settings are accepted. Arbitrary
extra QEMU arguments are not forwarded, so no caller can add host directory
sharing or a display device to a guest that the host-execution guard accepted.

The SSH forward is tied to the owned child before the first guest command: the
listening socket on the forwarded loopback port must belong to that process, and
the guest host key is read once and pinned into a run-scoped known-hosts file.
Every SSH invocation ignores system and per-user configuration, so ambient
routing or key-verification settings cannot redirect guest commands.
"""

from __future__ import annotations

import re
import shlex
import socket
import time
from pathlib import Path
from typing import Callable, Mapping, Sequence

from .archive import extract_tar, tar_directory
from .guest import guest_shell_command
from .model import (
    CommandFailure,
    CommandResult,
    DriverStatus,
    DriverUnavailableError,
    POWER_UNKNOWN,
    UiVmError,
    VmObservation,
)
from .ports import CommandRunner, ProcessHandle, ProcessRunner, VmQueryPort

_ALLOWED_SETTING = re.compile(r"^[A-Za-z0-9._=,+\-/]+$")


def free_tcp_port() -> int:
    """Ask the host for an unused loopback port for the QEMU SSH forward."""
    with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as sock:
        sock.bind(("127.0.0.1", 0))
        return int(sock.getsockname()[1])


def validate_qemu_setting(name: str, value: str | None) -> str | None:
    """Validate one structured QEMU setting before it reaches the command line.

    Only the whitelisted QEMU machine, CPU, and firmware values are exposed by
    the CLI, and each value must be a single non-empty token without whitespace
    or shell-significant characters. This keeps display and host-sharing
    options out of the launch entirely.
    """
    if value is None:
        return None
    candidate = value.strip()
    if not candidate:
        raise UiVmError(f"--qemu-{name} must not be empty")
    if candidate.startswith("-"):
        raise UiVmError(f"--qemu-{name} must not start with '-': {value}")
    if _ALLOWED_SETTING.fullmatch(candidate) is None:
        raise UiVmError(
            f"--qemu-{name} contains characters that are not allowed in a structured QEMU setting: {value}"
        )
    return candidate


class QemuQuery:
    """Read-only query port wrapper for the rejected legacy QEMU adapter."""

    name = "qemu"

    def __init__(self, driver: "QemuDriver") -> None:
        self._driver = driver

    def inspect(self) -> VmObservation:
        status = self._driver.check()
        return VmObservation(status.driver, status.available, POWER_UNKNOWN, status.detail)


class QemuDriver:
    """Owns the QEMU + SSH boundary for one disposable overlay VM."""

    name = "qemu"

    def __init__(
        self,
        commands: CommandRunner,
        processes: ProcessRunner,
        *,
        base_image: Path,
        overlay_path: Path,
        pid_path: Path,
        vm_name: str,
        qemu_binary: str,
        ssh_user: str,
        ssh_key: Path,
        qemu_img: str = "qemu-img",
        memory_mb: int = 4096,
        cpus: int = 4,
        machine: str | None = None,
        cpu: str | None = None,
        firmware: Path | None = None,
        log_path: Path | None = None,
        base_format: str = "qcow2",
        known_hosts_path: Path | None = None,
        ready_timeout_seconds: float = 300.0,
        poll_interval_seconds: float = 2.0,
        command_timeout_seconds: float = 600.0,
        stop_timeout_seconds: float = 15.0,
        port_allocator: Callable[[], int] = free_tcp_port,
        sleep=time.sleep,
        clock=time.monotonic,
    ) -> None:
        self._commands = commands
        self._processes = processes
        self._base_image = Path(base_image).expanduser().resolve()
        self._overlay_path = overlay_path
        self._pid_path = pid_path
        self._known_hosts_path = known_hosts_path or pid_path.with_name(f"{pid_path.stem}.known_hosts")
        self._log_path = log_path
        self._vm_name = vm_name
        self._qemu_binary = qemu_binary
        self._ssh_user = ssh_user
        self._ssh_key = ssh_key
        self._qemu_img = qemu_img
        self._memory_mb = memory_mb
        self._cpus = cpus
        self._machine = validate_qemu_setting("machine", machine)
        self._cpu = validate_qemu_setting("cpu", cpu)
        self._firmware = validate_qemu_setting("firmware", str(firmware)) if firmware is not None else None
        self._base_format = base_format
        self._ready_timeout_seconds = ready_timeout_seconds
        self._poll_interval_seconds = poll_interval_seconds
        self._command_timeout_seconds = command_timeout_seconds
        self._stop_timeout_seconds = stop_timeout_seconds
        self._port_allocator = port_allocator
        self._sleep = sleep
        self._clock = clock
        self._port: int | None = None
        self._provisioned = False
        self._started = False
        self._process: ProcessHandle | None = None
        self.query: VmQueryPort = QemuQuery(self)

    def check(self) -> DriverStatus:
        if not self._base_image.is_file():
            return DriverStatus(
                self.name,
                False,
                f"base image '{self._base_image}' not found; build a clean qcow2 image with Node.js, npm, "
                "sshd, and a Chromium-family browser, then pass it with --base or OC_FLEET_VM_BASE",
            )
        if not self._ssh_key.is_file():
            return DriverStatus(
                self.name,
                False,
                f"SSH key '{self._ssh_key}' not found; pass --ssh-key with the key trusted by the base image",
            )
        if self._firmware is not None and not Path(self._firmware).is_file():
            return DriverStatus(
                self.name,
                False,
                f"firmware '{self._firmware}' not found; pass --qemu-firmware with the firmware file used by "
                "the base image",
            )
        for label, binary in (("qemu-img", self._qemu_img), ("QEMU", self._qemu_binary)):
            try:
                version = self._commands.run([binary, "--version"], timeout=30)
            except (DriverUnavailableError, CommandFailure) as error:
                return DriverStatus(self.name, False, str(error))
            if not version.succeeded:
                return DriverStatus(
                    self.name,
                    False,
                    f"{binary} --version failed with exit code {version.returncode}: {version.stderr_text.strip()}",
                )
            if label == "QEMU":
                first_line = version.stdout_text.splitlines()
                label_text = first_line[0].strip() if first_line else binary
                detail = f"{label_text} with base image '{self._base_image}'"
        return DriverStatus(self.name, True, detail)

    def provision(self) -> None:
        self._port = self._port_allocator()
        self._started = False
        self._process = None
        self._overlay_path.parent.mkdir(parents=True, exist_ok=True)
        self._overlay_path.unlink(missing_ok=True)
        self._pid_path.unlink(missing_ok=True)
        self._known_hosts_path.unlink(missing_ok=True)
        if self._log_path is not None:
            self._log_path.unlink(missing_ok=True)
        # Own the overlay before qemu-img runs: a failed create can leave a
        # partial file behind, and destroy must still remove it.
        self._provisioned = True
        self._require(
            self._commands.run(
                [
                    self._qemu_img,
                    "create",
                    "-f",
                    "qcow2",
                    "-F",
                    self._base_format,
                    "-b",
                    str(self._base_image),
                    str(self._overlay_path),
                ],
                timeout=self._command_timeout_seconds,
            ),
            f"create disposable QEMU overlay from '{self._base_image}'",
        )
        self._provisioned = True

    def start(self) -> None:
        if self._port is None:
            raise UiVmError("QEMU driver must be provisioned before it can start")
        args = [
            self._qemu_binary,
            "-name",
            self._vm_name,
            "-m",
            str(self._memory_mb),
            "-smp",
            str(self._cpus),
            "-display",
            "none",
            "-no-reboot",
        ]
        if self._machine is not None:
            args.extend(["-machine", self._machine])
        if self._cpu is not None:
            args.extend(["-cpu", self._cpu])
        if self._firmware is not None:
            args.extend(["-bios", self._firmware])
        # The PID file exists only so a developer who keeps a guest with
        # --keep can stop that guest manually. Teardown never reads it: it waits
        # for the owned process handle instead.
        args.extend(
            [
                "-pidfile",
                str(self._pid_path),
                "-drive",
                f"file={self._overlay_path},if=virtio",
                "-netdev",
                f"user,id=net0,hostfwd=tcp:127.0.0.1:{self._port}-:22",
                "-device",
                "virtio-net-pci,netdev=net0",
            ]
        )
        try:
            self._process = self._processes.start(args, log_path=self._log_path)
        except DriverUnavailableError:
            raise
        except OSError as error:
            detail = (
                f"the QEMU log at '{self._log_path}' is removed with the guest on teardown unless "
                "--keep is used"
                if self._log_path is not None
                else "no QEMU log path was configured for this run"
            )
            raise UiVmError(f"could not start disposable QEMU VM '{self._vm_name}' ({error}); {detail}") from error
        self._started = True

    def wait_until_ready(self) -> None:
        deadline = self._clock() + self._ready_timeout_seconds
        detail = "no command was attempted"
        verified = False
        while self._clock() < deadline:
            if not verified:
                try:
                    self._verify_endpoint()
                except UiVmError as error:
                    detail = str(error)
                    self._sleep(self._poll_interval_seconds)
                    continue
                verified = True
            try:
                probe = self.exec(["true"], timeout=30)
            except (DriverUnavailableError, CommandFailure) as error:
                detail = str(error)
            else:
                if probe.succeeded:
                    return
                detail = probe.stderr_text.strip() or probe.stdout_text.strip()
            self._sleep(self._poll_interval_seconds)
        raise DriverUnavailableError(
            f"disposable QEMU VM '{self._vm_name}' did not become ready within "
            f"{self._ready_timeout_seconds} seconds: {detail}"
        )

    def _verify_endpoint(self) -> None:
        """Tie the SSH endpoint to the QEMU process this driver started.

        The readiness probe must not reach an unrelated listener that grabbed
        the loopback port before QEMU bound it. The listener must belong to the
        owned child, and its host key is pinned into a run-scoped known-hosts
        file before any guest command runs. Ownership is checked again after
        the key scan: if the owned child exits while the scan runs, the scan
        may have read another listener's key, so the key is not pinned and the
        endpoint is retried on the next readiness poll.
        """
        handle = self._process
        if handle is None or self._port is None:
            raise UiVmError("the disposable QEMU guest has not been started")
        self._assert_owned_process_running(handle)
        self._assert_listener_owned(handle)
        scan = self._commands.run(
            ["ssh-keyscan", "-T", "5", "-p", str(self._port), "127.0.0.1"],
            timeout=30,
        )
        if not scan.succeeded or not scan.stdout_text.strip():
            raise UiVmError(f"could not read the disposable guest host key from 127.0.0.1:{self._port}")
        self._assert_owned_process_running(handle)
        self._assert_listener_owned(handle)
        self._known_hosts_path.parent.mkdir(parents=True, exist_ok=True)
        self._known_hosts_path.write_bytes(scan.stdout)

    def _assert_owned_process_running(self, handle: ProcessHandle) -> None:
        exit_code = handle.poll()
        if exit_code is not None:
            raise UiVmError(
                f"the owned QEMU process exited with code {exit_code} before the guest became ready; "
                f"inspect the QEMU log at '{self._log_path}'"
            )

    def _assert_listener_owned(self, handle: ProcessHandle) -> None:
        ownership = self._commands.run(
            ["lsof", "-nP", f"-iTCP:{self._port}", "-sTCP:LISTEN", "-a", "-p", str(handle.pid)],
            timeout=30,
        )
        if not ownership.succeeded or not ownership.stdout_text.strip():
            raise UiVmError(
                f"the SSH forward on 127.0.0.1:{self._port} is not owned by the started QEMU "
                f"process {handle.pid}"
            )

    def exec(
        self,
        argv: Sequence[str],
        *,
        cwd: str | None = None,
        env: Mapping[str, str] | None = None,
        timeout: float | None = None,
    ) -> CommandResult:
        remote = guest_shell_command(argv, cwd=cwd, env=env)
        return self._ssh(remote, timeout=timeout)

    def exec_root(
        self,
        argv: Sequence[str],
        *,
        cwd: str | None = None,
        env: Mapping[str, str] | None = None,
        timeout: float | None = None,
    ) -> CommandResult:
        remote = guest_shell_command(argv, cwd=cwd, env=env)
        return self._ssh(remote, timeout=timeout, root=True)

    def copy_in(self, local: Path, remote: str, *, excludes: Sequence[str] = ()) -> None:
        payload = tar_directory(local, excludes)
        command = f"mkdir -p {shlex.quote(remote)} && tar -C {shlex.quote(remote)} -x -f -"
        result = self._ssh(command, timeout=self._command_timeout_seconds, stdin=payload)
        self._require(result, f"copy {local} into disposable QEMU VM '{self._vm_name}' at {remote}")

    def copy_out(self, remote: str, local: Path, *, root: Path | None = None) -> None:
        command = f"tar -C {shlex.quote(remote)} -c -f - ."
        result = self._ssh(command, timeout=self._command_timeout_seconds)
        self._require(result, f"copy {remote} out of disposable QEMU VM '{self._vm_name}'")
        extract_tar(result.stdout, local, root=root)

    def destroy(self) -> None:
        if not self._provisioned:
            return
        self._stop_process()
        try:
            self._overlay_path.unlink(missing_ok=True)
            self._pid_path.unlink(missing_ok=True)
            self._known_hosts_path.unlink(missing_ok=True)
            if self._log_path is not None:
                self._log_path.unlink(missing_ok=True)
        except OSError as error:
            raise UiVmError(
                f"disposable QEMU VM '{self._vm_name}' stopped, but its recovery files could not be "
                f"removed: {error}"
            ) from error
        self._provisioned = False
        self._started = False

    def _stop_process(self) -> None:
        """Stop and wait for the exact owned QEMU child before cleanup."""
        handle = self._process
        if handle is None:
            return
        try:
            if handle.poll() is None:
                handle.terminate()
                if handle.wait(self._stop_timeout_seconds) is None:
                    handle.kill()
                    if handle.wait(self._stop_timeout_seconds) is None:
                        raise UiVmError(
                            f"refusing to report disposable QEMU VM '{self._vm_name}' destroyed: process "
                            f"{handle.pid} is still running after a forced kill; the overlay and PID file "
                            "were kept for recovery"
                        )
        except ProcessLookupError:
            # The owned child exited between the poll and the signal; there is
            # no process to stop and the handle is still ours to reap.
            pass
        except OSError as error:
            raise UiVmError(
                f"refusing to report disposable QEMU VM '{self._vm_name}' destroyed: it could not be "
                f"stopped ({error}); the overlay and PID file were kept for recovery"
            ) from error
        self._process = None

    def _ssh(
        self,
        remote_command: str,
        *,
        stdin: bytes | None = None,
        timeout: float | None = None,
        root: bool = False,
    ) -> CommandResult:
        if self._port is None:
            raise UiVmError("QEMU driver must be provisioned before it can execute guest commands")
        handle = self._process
        if handle is None:
            raise UiVmError("the disposable QEMU guest is not running")
        # Every guest command is tied to the owned child and to the host key
        # pinned from that child's listener. If the child exited after the
        # endpoint was verified, a different listener on the same loopback port
        # cannot satisfy the pinned host key, and this liveness check rejects
        # the command before it is sent.
        self._assert_owned_process_running(handle)
        if not self._known_hosts_path.is_file():
            raise UiVmError(
                "refusing to run a guest command before the disposable guest host key is pinned"
            )
        remote = (
            f"sudo -n sh -c {shlex.quote(remote_command)}" if root else remote_command
        )
        return self._commands.run(
            [
                "ssh",
                # -F with an explicit file drops the system and per-user
                # configuration, so ambient ProxyCommand, Include, or
                # multiplexing settings cannot route a guest command elsewhere.
                "-F",
                "/dev/null",
                "-o",
                "BatchMode=yes",
                "-o",
                "IdentitiesOnly=yes",
                "-o",
                "IdentityAgent=none",
                "-o",
                "ControlMaster=no",
                "-o",
                "ControlPath=none",
                "-o",
                "CanonicalizeHostname=no",
                "-o",
                "UpdateHostKeys=no",
                "-o",
                "StrictHostKeyChecking=yes",
                "-o",
                f"UserKnownHostsFile={self._known_hosts_path}",
                "-o",
                "GlobalKnownHostsFile=/dev/null",
                "-o",
                "ConnectTimeout=5",
                "-i",
                str(self._ssh_key),
                "-p",
                str(self._port),
                f"{self._ssh_user}@127.0.0.1",
                remote,
            ],
            stdin=stdin,
            timeout=timeout if timeout is not None else self._command_timeout_seconds,
        )

    @staticmethod
    def _require(result: CommandResult, action: str) -> None:
        if not result.succeeded:
            raise CommandFailure(action, result)
