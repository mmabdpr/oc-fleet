"""QEMU adapter for the isolated UI-test VM runner."""

from __future__ import annotations

import shlex
import socket
import time
from pathlib import Path
from typing import Callable, Mapping, Sequence

from .archive import extract_tar, tar_directory
from .guest import guest_shell_command
from .model import CommandFailure, CommandResult, DriverStatus, DriverUnavailableError, UiVmError
from .ports import CommandRunner


def free_tcp_port() -> int:
    """Ask the host for an unused loopback port for the QEMU SSH forward."""
    with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as sock:
        sock.bind(("127.0.0.1", 0))
        return int(sock.getsockname()[1])


class QemuDriver:
    """Owns the QEMU + SSH boundary for one disposable overlay VM."""

    name = "qemu"

    def __init__(
        self,
        commands: CommandRunner,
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
        extra_args: Sequence[str] = (),
        base_format: str = "qcow2",
        ready_timeout_seconds: float = 300.0,
        poll_interval_seconds: float = 2.0,
        command_timeout_seconds: float = 600.0,
        port_allocator: Callable[[], int] = free_tcp_port,
        sleep=time.sleep,
        clock=time.monotonic,
    ) -> None:
        self._commands = commands
        self._base_image = Path(base_image).expanduser().resolve()
        self._overlay_path = overlay_path
        self._pid_path = pid_path
        self._vm_name = vm_name
        self._qemu_binary = qemu_binary
        self._ssh_user = ssh_user
        self._ssh_key = ssh_key
        self._qemu_img = qemu_img
        self._memory_mb = memory_mb
        self._cpus = cpus
        self._extra_args = tuple(extra_args)
        self._base_format = base_format
        self._ready_timeout_seconds = ready_timeout_seconds
        self._poll_interval_seconds = poll_interval_seconds
        self._command_timeout_seconds = command_timeout_seconds
        self._port_allocator = port_allocator
        self._sleep = sleep
        self._clock = clock
        self._port: int | None = None
        self._provisioned = False
        self._started = False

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
        self._overlay_path.parent.mkdir(parents=True, exist_ok=True)
        self._overlay_path.unlink(missing_ok=True)
        self._pid_path.unlink(missing_ok=True)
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
            "-daemonize",
            "-pidfile",
            str(self._pid_path),
            "-drive",
            f"file={self._overlay_path},if=virtio",
            "-netdev",
            f"user,id=net0,hostfwd=tcp:127.0.0.1:{self._port}-:22",
            "-device",
            "virtio-net-pci,netdev=net0",
            *self._extra_args,
        ]
        # Own the process from launch onward. A failed or timed-out daemonize
        # can still leave a running guest without a PID file, so teardown must
        # search for this run's process instead of trusting the pidfile.
        self._started = True
        self._require(
            self._commands.run(args, timeout=self._command_timeout_seconds),
            f"start disposable QEMU VM '{self._vm_name}'",
        )

    def wait_until_ready(self) -> None:
        deadline = self._clock() + self._ready_timeout_seconds
        detail = "no command was attempted"
        while self._clock() < deadline:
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

    def copy_in(self, local: Path, remote: str, *, excludes: Sequence[str] = ()) -> None:
        payload = tar_directory(local, excludes)
        command = f"mkdir -p {shlex.quote(remote)} && tar -C {shlex.quote(remote)} -x -f -"
        result = self._ssh(command, timeout=self._command_timeout_seconds, stdin=payload)
        self._require(result, f"copy {local} into disposable QEMU VM '{self._vm_name}' at {remote}")

    def copy_out(self, remote: str, local: Path) -> None:
        command = f"tar -C {shlex.quote(remote)} -c -f - ."
        result = self._ssh(command, timeout=self._command_timeout_seconds)
        self._require(result, f"copy {remote} out of disposable QEMU VM '{self._vm_name}'")
        extract_tar(result.stdout, local)

    def destroy(self) -> None:
        if not self._provisioned:
            return
        self._stop_process()
        try:
            self._overlay_path.unlink(missing_ok=True)
            self._pid_path.unlink(missing_ok=True)
        except OSError as error:
            raise UiVmError(
                f"disposable QEMU VM '{self._vm_name}' stopped, but its recovery files could not be "
                f"removed: {error}"
            ) from error
        self._provisioned = False
        self._started = False

    def _stop_process(self) -> None:
        """Stop the guest and require proof that it exited before cleanup."""
        for pid in self._run_process_ids():
            self._terminate(pid)

    def _run_process_ids(self) -> list[int]:
        if self._pid_path.exists():
            try:
                return [int(self._pid_path.read_text().strip())]
            except (OSError, ValueError) as error:
                raise UiVmError(
                    f"refusing to report disposable QEMU VM '{self._vm_name}' destroyed: the PID file "
                    f"cannot be read ({error}); the overlay and PID file were kept for recovery"
                ) from error
        if not self._started:
            return []
        try:
            found = self._commands.run(["pgrep", "-f", str(self._overlay_path)], timeout=30)
        except (DriverUnavailableError, CommandFailure) as error:
            raise UiVmError(
                f"refusing to report disposable QEMU VM '{self._vm_name}' destroyed: cannot search "
                f"for its process ({error}); the overlay was kept for recovery"
            ) from error
        if found.returncode == 1:
            return []
        if not found.succeeded:
            raise UiVmError(
                f"refusing to report disposable QEMU VM '{self._vm_name}' destroyed: pgrep failed "
                f"with exit code {found.returncode}: {found.stderr_text.strip()}"
            )
        try:
            return [int(line) for line in found.stdout_text.split() if line]
        except ValueError as error:
            raise UiVmError(
                f"refusing to report disposable QEMU VM '{self._vm_name}' destroyed: pgrep returned "
                f"an unreadable process id: {found.stdout_text.strip()}"
            ) from error

    def _terminate(self, pid: int) -> None:
        if not self._owns_process(pid):
            return
        self._commands.run(["kill", "-TERM", str(pid)], timeout=30)
        if self._wait_for_exit(pid, self._clock() + 15):
            return
        self._commands.run(["kill", "-KILL", str(pid)], timeout=30)
        if self._wait_for_exit(pid, self._clock() + 15):
            return
        raise UiVmError(
            f"refusing to report disposable QEMU VM '{self._vm_name}' destroyed: process {pid} is "
            "still running after a forced kill; the overlay and PID file were kept for recovery"
        )

    def _wait_for_exit(self, pid: int, deadline: float) -> bool:
        while self._clock() < deadline:
            try:
                alive = self._commands.run(["kill", "-0", str(pid)], timeout=30)
            except (DriverUnavailableError, CommandFailure) as error:
                raise UiVmError(
                    f"refusing to report disposable QEMU VM '{self._vm_name}' destroyed: cannot "
                    f"verify process {pid} ({error}); the overlay and PID file were kept for recovery"
                ) from error
            if not alive.succeeded:
                if alive.returncode == 1:
                    return True
                raise UiVmError(
                    f"refusing to report disposable QEMU VM '{self._vm_name}' destroyed: checking "
                    f"process {pid} failed with exit code {alive.returncode}; recovery files were kept"
                )
            if not self._owns_process(pid):
                return True
            self._sleep(self._poll_interval_seconds)
        return False

    def _owns_process(self, pid: int) -> bool:
        """Only signal a process whose command line still names this run."""
        try:
            probe = self._commands.run(["ps", "-p", str(pid), "-o", "command="], timeout=30)
        except (DriverUnavailableError, CommandFailure) as error:
            raise UiVmError(
                f"refusing to report disposable QEMU VM '{self._vm_name}' destroyed: cannot inspect "
                f"process {pid} ({error}); the overlay and PID file were kept for recovery"
            ) from error
        if not probe.succeeded:
            if probe.returncode == 1:
                return False
            raise UiVmError(
                f"refusing to report disposable QEMU VM '{self._vm_name}' destroyed: inspecting "
                f"process {pid} failed with exit code {probe.returncode}; recovery files were kept"
            )
        command = probe.stdout_text
        return str(self._overlay_path) in command or self._vm_name in command

    def _ssh(
        self,
        remote_command: str,
        *,
        stdin: bytes | None = None,
        timeout: float | None = None,
    ) -> CommandResult:
        if self._port is None:
            raise UiVmError("QEMU driver must be provisioned before it can execute guest commands")
        return self._commands.run(
            [
                "ssh",
                "-o",
                "BatchMode=yes",
                "-o",
                "StrictHostKeyChecking=no",
                "-o",
                "UserKnownHostsFile=/dev/null",
                "-o",
                "ConnectTimeout=5",
                "-i",
                str(self._ssh_key),
                "-p",
                str(self._port),
                f"{self._ssh_user}@127.0.0.1",
                remote_command,
            ],
            stdin=stdin,
            timeout=timeout if timeout is not None else self._command_timeout_seconds,
        )

    @staticmethod
    def _require(result: CommandResult, action: str) -> None:
        if not result.succeeded:
            raise CommandFailure(action, result)
