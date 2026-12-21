"""Parallels adapter for the isolated UI-test VM runner.

Only this adapter renders the typed allowlisted operations into host argv
vectors for the selected assigned VM. It never probes globally, creates, clones,
renames, or deletes any VM. Every query, hardening change, power transition,
and guest command is dispatched through the fail-closed policy and audit guard.
"""

from __future__ import annotations

import json
import shlex
import time
from pathlib import Path
from typing import Callable, Mapping, Sequence

from .archive import extract_tar, safe_publication_bytes, tar_directory
from .audit import AuditSinkError, utc_timestamp
from .guard import ParallelsGuard, VmGuardError
from .guest import guest_command
from .model import (
    CommandFailure,
    CommandResult,
    DriverUnavailableError,
    POWER_PAUSED,
    POWER_RUNNING,
    POWER_STOPPED,
    POWER_SUSPENDED,
    POWER_UNKNOWN,
    UiVmError,
    VmObservation,
    VmOperation,
)
from .policy import VmTargetPolicy
from .ports import AuditSink, CommandRunner, PrlctlExecutor, TargetPolicyReader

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

_POWER_ALIASES = {
    "running": POWER_RUNNING,
    "stopped": POWER_STOPPED,
    "suspended": POWER_SUSPENDED,
    "paused": POWER_PAUSED,
}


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
    adapter refuses to operate rather than assuming the defaults are safe.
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


def parse_vm_info(payload: bytes, target: str) -> dict[str, object]:
    """Parse one selected-VM info response and require the exact target name."""
    try:
        text = payload.decode("utf-8")
    except UnicodeDecodeError as error:
        raise UiVmError(
            f"selected VM query for '{target}' did not return valid UTF-8 JSON ({error})"
        ) from error
    try:
        parsed = json.loads(text)
    except json.JSONDecodeError as error:
        raise UiVmError(
            f"selected VM query for '{target}' did not return valid JSON ({error})"
        ) from error
    if not isinstance(parsed, list):
        raise UiVmError(f"selected VM query for '{target}' did not return a VM object array")
    if len(parsed) != 1:
        raise UiVmError(
            f"selected VM query for '{target}' returned {len(parsed)} VM entries instead of one"
        )
    info = parsed[0]
    if not isinstance(info, dict):
        raise UiVmError(f"selected VM query for '{target}' returned a non-object entry")
    if info.get("Name") != target:
        raise UiVmError(
            f"selected VM query returned VM {info.get('Name')!r} instead of selected '{target}'"
        )
    return info


def power_state(info: Mapping[str, object]) -> str:
    """Map structured VM state to a canonical value or explicit ``unknown``."""
    raw = info.get("State")
    if not isinstance(raw, str):
        return POWER_UNKNOWN
    return _POWER_ALIASES.get(raw.strip().lower(), POWER_UNKNOWN)


def query_power_state(result: CommandResult, target: str) -> str:
    """Guard power parser for a successful selected-VM query result."""
    return power_state(parse_vm_info(result.stdout, target))


class ParallelsPrlctlExecutor:
    """Owned ``PrlctlExecutor`` adapter; the only dispatcher of ``prlctl``."""

    def __init__(
        self,
        commands: CommandRunner,
        *,
        prlctl: str = "prlctl",
        vm_user: str | None = None,
    ) -> None:
        self._commands = commands
        self._prlctl = prlctl
        self._vm_user = vm_user

    def host_argv(self, operation: VmOperation) -> tuple[str, ...]:
        target = operation.target
        kind = operation.kind
        if kind == "query":
            return (self._prlctl, "list", "--info", "--json", target)
        if kind == "harden":
            return (self._prlctl, "set", target, *HARDENING_OPTIONS)
        if kind in ("start", "stop", "suspend", "resume"):
            if operation.drop_state:
                if kind != "stop":
                    raise UiVmError("drop_state is supported only for stop operations")
                return (self._prlctl, "stop", target, "--drop-state")
            return (self._prlctl, kind, target)
        if kind == "exec":
            if not operation.guest_argv:
                raise UiVmError("refusing an exec operation without a guest command")
            if self._vm_user:
                login = ("--user", self._vm_user)
            else:
                login = ("--current-user",)
            return (
                self._prlctl,
                "exec",
                target,
                *login,
                shlex.join(operation.guest_argv),
            )
        raise UiVmError(f"refusing unsupported Parallels operation {kind!r}")

    def execute(
        self,
        argv: Sequence[str],
        *,
        stdin: bytes | None = None,
        timeout: float | None = None,
    ) -> CommandResult:
        return self._commands.run(argv, stdin=stdin, timeout=timeout)


class ParallelsQuery:
    """Read-only selected-VM status port sharing the guarded transport."""

    name = "parallels"

    def __init__(self, guard: ParallelsGuard) -> None:
        self._guard = guard

    def observe_info(
        self,
        action: str = "inspect selected VM availability",
        *,
        timeout: float | None = 30,
    ) -> tuple[dict[str, object], str]:
        """Run one audited read-only query and return parsed info and power."""
        target = self._guard.target
        operation = VmOperation(
            kind="query",
            target=target,
            timeout=timeout,
            power_parser=query_power_state,
        )
        result = self._guard.probe(operation)
        if not result.succeeded:
            raise CommandFailure(action, result)
        info = parse_vm_info(result.stdout, target)
        return info, power_state(info)

    def inspect(self) -> VmObservation:
        """Observe availability without mutating VM or guard power state."""
        try:
            _, state = self.observe_info()
        except (AuditSinkError, VmGuardError):
            raise
        except UiVmError as error:
            return VmObservation(
                self.name,
                False,
                POWER_UNKNOWN,
                str(error),
            )
        target = self._guard.target
        if state == POWER_UNKNOWN:
            return VmObservation(
                self.name,
                False,
                state,
                f"selected Parallels VM '{target}' power state is unknown",
            )
        if state == POWER_PAUSED:
            return VmObservation(
                self.name,
                False,
                state,
                f"selected Parallels VM '{target}' power state is paused; "
                "no VM command is dispatched until a guarded inspection confirms a safe state",
            )
        return VmObservation(
            self.name,
            True,
            state,
            f"selected Parallels VM '{target}' is {state}",
        )


class ParallelsDriver:
    """Selected-VM driver bound to the guarded typed Parallels executor."""

    name = "parallels"

    def __init__(
        self,
        executor: PrlctlExecutor,
        policy_reader: TargetPolicyReader,
        audit_sink: AuditSink,
        *,
        policy: VmTargetPolicy | None = None,
        run_id: str,
        ready_timeout_seconds: float = 300.0,
        poll_interval_seconds: float = 2.0,
        command_timeout_seconds: float = 600.0,
        sleep: Callable[[float], None] = time.sleep,
        clock: Callable[[], float] = time.monotonic,
        timestamp: Callable[[], str] = utc_timestamp,
        guard: ParallelsGuard | None = None,
    ) -> None:
        bound_policy = policy if policy is not None else policy_reader.load()
        self._target = bound_policy.selected
        self._executor = executor
        self._guard = (
            guard
            if guard is not None
            else ParallelsGuard(
                policy_reader,
                executor,
                audit_sink,
                run_id,
                policy=bound_policy,
                timestamp=timestamp,
                monotonic=clock,
            )
        )
        if self._guard.target != self._target:
            raise UiVmError(
                "selected VM guard target does not match the composition-root policy snapshot"
            )
        self._query = ParallelsQuery(self._guard)
        self._ready_timeout_seconds = ready_timeout_seconds
        self._poll_interval_seconds = poll_interval_seconds
        self._command_timeout_seconds = command_timeout_seconds
        self._sleep = sleep
        self._clock = clock
        self._provisioned = False
        self._initial_power = POWER_UNKNOWN

    @property
    def query(self) -> ParallelsQuery:
        """Return the read-only query port composed over the shared guard."""
        return self._query

    def _query_selected(
        self,
        action: str,
        *,
        timeout: float | None = None,
    ) -> dict[str, object]:
        info, _ = self._query.observe_info(
            action,
            timeout=timeout if timeout is not None else self._command_timeout_seconds,
        )
        return info

    def provision(self) -> None:
        if self._provisioned:
            raise UiVmError(
                f"selected VM '{self._target}' is already prepared for this run"
            )
        info = self._query_selected("inspect selected VM before hardening")
        initial = power_state(info)
        if initial == POWER_UNKNOWN:
            raise UiVmError(
                f"refusing to operate on selected VM '{self._target}': power state is unknown"
            )
        if initial == POWER_PAUSED:
            raise UiVmError(
                f"refusing to operate on selected VM '{self._target}': power state is paused; "
                "no VM command is dispatched until a guarded inspection confirms a safe state"
            )
        self._initial_power = initial
        self._harden_and_verify()
        self._provisioned = True

    def _harden_and_verify(self) -> None:
        result = self._guard.dispatch(
            VmOperation(
                kind="harden",
                target=self._target,
                timeout=self._command_timeout_seconds,
            )
        )
        self._require(
            result,
            f"disable host sharing and select headless startup on selected VM '{self._target}'",
        )
        info = self._query_selected("verify host sharing and headless startup on selected VM")
        problems = isolation_problems([info])
        if problems:
            raise UiVmError(
                f"refusing to boot selected VM '{self._target}': isolation settings "
                "could not be verified as fixed: " + "; ".join(problems)
            )

    def start(self) -> None:
        if not self._provisioned:
            raise UiVmError(
                "selected VM has not been prepared; call provision before start"
            )
        if self._initial_power == POWER_STOPPED:
            self._power_command(
                "start",
                f"start selected VM '{self._target}'",
                timeout=self._command_timeout_seconds,
            )
        elif self._initial_power == POWER_SUSPENDED:
            self._power_command(
                "resume",
                f"resume selected VM '{self._target}'",
                timeout=self._command_timeout_seconds,
            )

    def _power_command(
        self,
        kind: str,
        action: str,
        *,
        timeout: float,
        drop_state: bool = False,
    ) -> None:
        result = self._guard.dispatch(
            VmOperation(
                kind=kind,
                target=self._target,
                timeout=timeout,
                drop_state=drop_state,
            )
        )
        self._require(result, action)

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
            f"selected VM '{self._target}' did not become ready within "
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
        return self._exec_raw(
            ["sudo", "-n", *guest_command(argv, cwd=cwd, env=env)],
            timeout=timeout,
        )

    def copy_in(self, local: Path, remote: str, *, excludes: Sequence[str] = ()) -> None:
        payload = tar_directory(local, excludes)
        script = f"mkdir -p {shlex.quote(remote)} && tar -C {shlex.quote(remote)} -x -f -"
        result = self._exec_raw(
            ["sh", "-c", script],
            timeout=self._command_timeout_seconds,
            stdin=payload,
        )
        self._require(result, f"copy {local} into selected VM '{self._target}' at {remote}")

    def copy_out(self, remote: str, local: Path, *, root: Path | None = None) -> tuple[str, ...]:
        script = f"tar -C {shlex.quote(remote)} -c -f - ."
        result = self._exec_raw(
            ["sh", "-c", script],
            timeout=self._command_timeout_seconds,
        )
        self._require(result, f"copy {remote} out of selected VM '{self._target}'")
        return extract_tar(
            result.stdout,
            local,
            root=root,
            content_filter=safe_publication_bytes,
        )

    def destroy(self) -> None:
        if not self._provisioned:
            return
        info = self._query_selected("inspect selected VM before restoring power")
        current = power_state(info)
        if current == POWER_UNKNOWN:
            raise UiVmError(
                f"refusing to restore selected VM '{self._target}': power state is unknown"
            )
        if current == POWER_PAUSED:
            raise UiVmError(
                f"refusing to restore selected VM '{self._target}': power state is paused; "
                "no VM command is dispatched until a guarded inspection confirms a safe state"
            )
        if current != self._initial_power:
            self._restore_power(current)
            self._verify_restored_power()
        self._provisioned = False

    def _verify_restored_power(self) -> None:
        info = self._query_selected("verify selected VM restored power state")
        observed = power_state(info)
        if observed != self._initial_power:
            raise UiVmError(
                f"selected VM '{self._target}' power state is {observed!r} after restore; "
                f"expected {self._initial_power!r}"
            )

    def _restore_power(self, current: str) -> None:
        if self._initial_power == POWER_STOPPED:
            if current == POWER_SUSPENDED:
                self._power_command(
                    "stop",
                    f"drop suspended state on selected VM '{self._target}' to restore stopped",
                    timeout=120,
                    drop_state=True,
                )
            else:
                self._power_command(
                    "stop",
                    f"restore selected VM '{self._target}' to stopped",
                    timeout=120,
                )
            return
        if self._initial_power == POWER_SUSPENDED:
            if current == POWER_STOPPED:
                self._power_command(
                    "start",
                    f"start selected VM '{self._target}' before restoring suspension",
                    timeout=120,
                )
            self._power_command(
                "suspend",
                f"restore selected VM '{self._target}' to suspended",
                timeout=120,
            )
            return
        if current == POWER_SUSPENDED:
            self._power_command(
                "resume",
                f"resume selected VM '{self._target}' to restore running",
                timeout=120,
            )
            return
        self._power_command(
            "start",
            f"restore selected VM '{self._target}' to running",
            timeout=120,
        )

    def _exec_raw(
        self,
        argv: Sequence[str],
        *,
        timeout: float | None = None,
        stdin: bytes | None = None,
    ) -> CommandResult:
        operation = VmOperation(
            kind="exec",
            target=self._target,
            guest_argv=tuple(argv),
            stdin=stdin,
            timeout=timeout if timeout is not None else self._command_timeout_seconds,
        )
        return self._guard.dispatch(operation)

    @staticmethod
    def _require(result: CommandResult, action: str) -> None:
        if not result.succeeded:
            raise CommandFailure(action, result)
