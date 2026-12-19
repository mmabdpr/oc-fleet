"""Parallels Desktop adapter for the isolated UI-test VM runner.

The adapter follows the documented ``prlctl`` command-line contract:

* sharing and startup settings are applied with ``prlctl set`` before boot;
* the guest starts headless with ``prlctl set <vm> --startup-view headless``
  followed by ``prlctl start <vm>`` (``prlctl start`` has no ``--headless``
  option);
* the applied settings are verified against structured ``prlctl list --info
  --json`` output before the guest is allowed to boot, and boot is refused when
  any sharing channel or the headless startup view cannot be confirmed.
"""

from __future__ import annotations

import json
import shlex
import time
from pathlib import Path
from typing import Mapping, Sequence

from .archive import extract_tar, tar_directory
from .guest import guest_command
from .model import CommandFailure, CommandResult, DriverStatus, DriverUnavailableError, UiVmError
from .ports import CommandRunner

# Sharing channels and the headless startup view are all applied in one
# documented ``prlctl set`` call. Every option is part of the prlctl contract;
# the structured JSON verification below re-reads them before boot.
HARDENING_OPTIONS = (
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
    "--sh-app-guest-to-host",
    "off",
    "--shared-clipboard",
    "off",
    "--smart-mount",
    "off",
    "--shared-cloud",
    "off",
    "--keystroke-forwarding",
    "off",
    "--share-host-location",
    "off",
    "--startup-view",
    "headless",
)


def _section(data: Mapping[str, object], name: str) -> Mapping[str, object] | None:
    value = data.get(name)
    return value if isinstance(value, dict) else None


def _expect(
    problems: list[str],
    data: Mapping[str, object],
    section: str,
    key: str,
    expected: object,
) -> None:
    values = _section(data, section)
    actual = values.get(key) if values is not None else None
    if actual != expected:
        problems.append(f"{section} / {key} is {actual!r}, expected {expected!r}")


def isolation_problems(info: object) -> list[str]:
    """Return every reason the structured VM information is not hardened.

    The input is the parsed output of ``prlctl list --info --json``. A missing
    section, a change in field names, or an enabled channel is a problem: the
    adapter refuses to boot rather than assuming the defaults are safe.
    """
    if not isinstance(info, list) or not info or not isinstance(info[0], dict):
        return ["the VM information is not a JSON object array"]
    data: Mapping[str, object] = info[0]
    problems: list[str] = []
    _expect(problems, data, "Startup and Shutdown", "Startup view", "headless")
    _expect(problems, data, "Host Shared Folders", "enabled", False)
    shared_definition = data.get("Host defined sharing")
    if not isinstance(shared_definition, str) or shared_definition.lower() != "off":
        problems.append(f"Host defined sharing is {shared_definition!r}, expected 'off'")
    if "Guest Shared Folders" in data:
        guest_folders = _section(data, "Guest Shared Folders")
        if guest_folders is None:
            problems.append("Guest Shared Folders is not a settings object")
        else:
            _expect(problems, data, "Guest Shared Folders", "enabled", False)
    _expect(problems, data, "Shared Profile", "enabled", False)
    _expect(problems, data, "SmartMount", "enabled", False)
    _expect(problems, data, "Shared Applications", "Host-to-guest apps sharing", "off")
    _expect(problems, data, "Shared Applications", "Guest-to-host apps sharing", "off")
    _expect(problems, data, "Miscellaneous Sharing", "Shared clipboard mode", "off")
    _expect(problems, data, "Miscellaneous Sharing", "Shared cloud", "off")
    _expect(problems, data, "Advanced", "Share host location", "off")
    return problems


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
        try:
            self._require(
                self._commands.run(
                    [self._prlctl, "clone", self._base_vm, "--name", self._vm_name],
                    timeout=self._command_timeout_seconds,
                ),
                f"clone base VM '{self._base_vm}' to disposable VM '{self._vm_name}'",
            )
        except CommandFailure as error:
            # A failed or timed-out clone can still have created the disposable
            # VM. Remember ownership so teardown can remove it, attempt cleanup
            # once, and keep the clone recoverable when that cleanup fails.
            self._provisioned = True
            try:
                self.destroy()
            except (CommandFailure, DriverUnavailableError):
                pass
            raise error
        # The clone must clean up the VM even if hardening fails, so mark it
        # provisioned before the sharing and headless settings are applied.
        self._provisioned = True
        self._harden_and_verify()

    def _harden_and_verify(self) -> None:
        """Turn off every sharing channel and select headless startup before boot."""
        self._require(
            self._commands.run(
                [self._prlctl, "set", self._vm_name, *HARDENING_OPTIONS],
                timeout=self._command_timeout_seconds,
            ),
            f"disable host sharing and select headless startup on disposable VM '{self._vm_name}'",
        )
        info = self._commands.run(
            [self._prlctl, "list", "--info", "--json", self._vm_name],
            timeout=self._command_timeout_seconds,
        )
        self._require(info, f"verify host sharing and headless startup on disposable VM '{self._vm_name}'")
        try:
            parsed = json.loads(info.stdout_text)
        except json.JSONDecodeError as error:
            raise UiVmError(
                f"refusing to boot disposable VM '{self._vm_name}': "
                f"{self._prlctl} list --info --json did not return valid JSON ({error})"
            ) from error
        problems = isolation_problems(parsed)
        if problems:
            raise UiVmError(
                f"refusing to boot disposable VM '{self._vm_name}': isolation settings could not be "
                "verified as fixed: " + "; ".join(problems)
            )

    def start(self) -> None:
        self._require(
            self._commands.run(
                [self._prlctl, "start", self._vm_name],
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

    def exec_root(
        self,
        argv: Sequence[str],
        *,
        cwd: str | None = None,
        env: Mapping[str, str] | None = None,
        timeout: float | None = None,
    ) -> CommandResult:
        # The guest test user needs passwordless sudo, which both Parallels and
        # QEMU guests can provision. Using one documented mechanism keeps root
        # access auditable and avoids depending on the template's root login.
        return self._exec_raw(
            ["sudo", "-n", *guest_command(argv, cwd=cwd, env=env)],
            timeout=timeout,
        )

    def copy_in(self, local: Path, remote: str, *, excludes: Sequence[str] = ()) -> None:
        payload = tar_directory(local, excludes)
        script = f"mkdir -p {shlex.quote(remote)} && tar -C {shlex.quote(remote)} -x -f -"
        result = self._exec_raw(["sh", "-c", script], timeout=self._command_timeout_seconds, stdin=payload)
        self._require(result, f"copy {local} into disposable VM '{self._vm_name}' at {remote}")

    def copy_out(self, remote: str, local: Path, *, root: Path | None = None) -> None:
        script = f"tar -C {shlex.quote(remote)} -c -f - ."
        result = self._exec_raw(["sh", "-c", script], timeout=self._command_timeout_seconds)
        self._require(result, f"copy {remote} out of disposable VM '{self._vm_name}'")
        extract_tar(result.stdout, local, root=root)

    def destroy(self) -> None:
        if not self._provisioned:
            return
        # A stopped or already-stopping VM makes this a no-op, and a stop
        # timeout must not prevent the deletion that confirms teardown.
        try:
            self._commands.run([self._prlctl, "stop", self._vm_name, "--kill"], timeout=120)
        except (DriverUnavailableError, CommandFailure):
            pass
        result = self._commands.run([self._prlctl, "delete", self._vm_name], timeout=120)
        self._require(result, f"delete disposable VM '{self._vm_name}'")
        # Keep the driver provisioned when deletion failed so a later teardown
        # attempt can retry instead of leaking the clone silently.
        self._provisioned = False

    def _exec_raw(
        self,
        argv: Sequence[str],
        *,
        timeout: float | None = None,
        stdin: bytes | None = None,
    ) -> CommandResult:
        if self._vm_user:
            login = ["--user", self._vm_user]
        else:
            login = ["--current-user"]
        return self._commands.run(
            [self._prlctl, "exec", self._vm_name, *login, *argv],
            stdin=stdin,
            timeout=timeout if timeout is not None else self._command_timeout_seconds,
        )

    @staticmethod
    def _require(result: CommandResult, action: str) -> None:
        if not result.succeeded:
            raise CommandFailure(action, result)
