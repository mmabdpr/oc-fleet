"""Parallels Desktop adapter for the isolated UI-test VM runner."""

from __future__ import annotations

import shlex
import time
from pathlib import Path
from typing import Mapping, Sequence

from .archive import extract_tar, tar_directory
from .guest import guest_command
from .model import CommandFailure, CommandResult, DriverStatus, DriverUnavailableError, UiVmError
from .ports import CommandRunner


class ParallelsDriver:
    """Owns the ``prlctl`` boundary for one disposable cloned VM."""

    name = "parallels"

    def __init__(
        self,
        commands: CommandRunner,
        *,
        base_vm: str,
        vm_name: str,
        prlctl: str = "prlctl",
        vm_user: str | None = None,
        ready_timeout_seconds: float = 300.0,
        poll_interval_seconds: float = 2.0,
        command_timeout_seconds: float = 600.0,
        sleep=time.sleep,
        clock=time.monotonic,
    ) -> None:
        self._commands = commands
        self._base_vm = base_vm
        self._vm_name = vm_name
        self._prlctl = prlctl
        self._vm_user = vm_user
        self._ready_timeout_seconds = ready_timeout_seconds
        self._poll_interval_seconds = poll_interval_seconds
        self._command_timeout_seconds = command_timeout_seconds
        self._sleep = sleep
        self._clock = clock
        self._provisioned = False

    def check(self) -> DriverStatus:
        try:
            version = self._commands.run([self._prlctl, "--version"], timeout=30)
        except (DriverUnavailableError, CommandFailure) as error:
            return DriverStatus(self.name, False, str(error))
        if not version.succeeded:
            return DriverStatus(
                self.name,
                False,
                f"{self._prlctl} --version failed with exit code {version.returncode}: {version.stderr_text.strip()}",
            )
        try:
            listing = self._commands.run(
                [self._prlctl, "list", "--all", "--no-header", "-o", "name"],
                timeout=30,
            )
        except (DriverUnavailableError, CommandFailure) as error:
            return DriverStatus(self.name, False, str(error))
        if not listing.succeeded:
            return DriverStatus(
                self.name,
                False,
                f"{self._prlctl} list failed with exit code {listing.returncode}: {listing.stderr_text.strip()}",
            )
        names = {line.strip() for line in listing.stdout_text.splitlines() if line.strip()}
        if self._base_vm not in names:
            return DriverStatus(
                self.name,
                False,
                f"base VM '{self._base_vm}' not found; create a clean macOS or Linux template VM with "
                "Node.js, npm, and a Chromium-family browser, then pass its name with --base or OC_FLEET_VM_BASE",
            )
        return DriverStatus(
            self.name,
            True,
            f"Parallels {version.stdout_text.strip()} with base VM '{self._base_vm}'",
        )

    def provision(self) -> None:
        self._require(
            self._commands.run(
                [self._prlctl, "clone", self._base_vm, "--name", self._vm_name],
                timeout=self._command_timeout_seconds,
            ),
            f"clone base VM '{self._base_vm}' to disposable VM '{self._vm_name}'",
        )
        # The clone must clean up the VM even if hardening fails, so mark it
        # provisioned before the sharing checks.
        self._provisioned = True
        self._disable_host_sharing()

    def _disable_host_sharing(self) -> None:
        """Turn off every host-side sharing channel before the guest boots."""
        self._require(
            self._commands.run(
                [
                    self._prlctl,
                    "set",
                    self._vm_name,
                    "--shf-host",
                    "off",
                    "--shf-host-defined",
                    "off",
                    "--shf-guest",
                    "off",
                    "--shared-profile",
                    "off",
                    "--sh-app-host-to-guest",
                    "off",
                    "--shared-clipboard",
                    "off",
                    "--smart-mount",
                    "off",
                ],
                timeout=self._command_timeout_seconds,
            ),
            f"disable host sharing on disposable VM '{self._vm_name}'",
        )
        info = self._commands.run(
            [self._prlctl, "list", "--info", self._vm_name],
            timeout=self._command_timeout_seconds,
        )
        self._require(info, f"verify host sharing is disabled on disposable VM '{self._vm_name}'")
        expected = {
            "Host Shared Folders:": ("off", "(-)"),
            "Host defined sharing:": ("off", "(-)"),
            "Guest Shared Folders:": ("off", "(-)"),
            "Shared Profile:": ("off", "(-)"),
            "Shared Applications:": ("off", "(-)"),
            "Shared Clipboard:": ("off", "(-)"),
            "SmartMount:": ("off", "(-)"),
        }
        lines = {line.strip() for line in info.stdout_text.splitlines()}
        for label, states in expected.items():
            if not any(line.startswith(label) and line.endswith(states) for line in lines):
                raise UiVmError(
                    f"refusing to boot disposable VM '{self._vm_name}': host sharing could not be "
                    f"verified as disabled ({label} expected off); "
                    f"{self._prlctl} list --info output did not confirm it"
                )

    def start(self) -> None:
        self._require(
            self._commands.run(
                [self._prlctl, "start", self._vm_name, "--headless"],
                timeout=self._command_timeout_seconds,
            ),
            f"start disposable VM '{self._vm_name}'",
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
            f"disposable VM '{self._vm_name}' did not become ready within "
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
        return self._exec_raw(guest_command(argv, cwd=cwd, env=env), timeout=timeout)

    def copy_in(self, local: Path, remote: str, *, excludes: Sequence[str] = ()) -> None:
        payload = tar_directory(local, excludes)
        script = f"mkdir -p {shlex.quote(remote)} && tar -C {shlex.quote(remote)} -x -f -"
        result = self._exec_raw(["sh", "-c", script], timeout=self._command_timeout_seconds, stdin=payload)
        self._require(result, f"copy {local} into disposable VM '{self._vm_name}' at {remote}")

    def copy_out(self, remote: str, local: Path) -> None:
        script = f"tar -C {shlex.quote(remote)} -c -f - ."
        result = self._exec_raw(["sh", "-c", script], timeout=self._command_timeout_seconds)
        self._require(result, f"copy {remote} out of disposable VM '{self._vm_name}'")
        extract_tar(result.stdout, local)

    def destroy(self) -> None:
        if not self._provisioned:
            return
        # A stopped or already-stopping VM makes this a no-op; deletion is the
        # operation that must succeed for the disposable contract.
        self._commands.run([self._prlctl, "stop", self._vm_name, "--kill"], timeout=120)
        result = self._commands.run([self._prlctl, "delete", self._vm_name], timeout=120)
        self._provisioned = False
        self._require(result, f"delete disposable VM '{self._vm_name}'")

    def _exec_raw(
        self,
        argv: Sequence[str],
        *,
        timeout: float | None = None,
        stdin: bytes | None = None,
    ) -> CommandResult:
        login = ["--user", self._vm_user] if self._vm_user else ["--current-user"]
        return self._commands.run(
            [self._prlctl, "exec", self._vm_name, *login, *argv],
            stdin=stdin,
            timeout=timeout if timeout is not None else self._command_timeout_seconds,
        )

    @staticmethod
    def _require(result: CommandResult, action: str) -> None:
        if not result.succeeded:
            raise CommandFailure(action, result)
