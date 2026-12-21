"""Owned ports for the isolated UI-test VM runner.

The runner depends only on these narrow abstractions. The Parallels adapter
owns every unowned CLI interaction, with separate read-only query and
mutation ports; the in-memory driver, command runner, and process runner in
the test suite implement the same contracts so orchestration is covered
without a real VM.
"""

from __future__ import annotations

from pathlib import Path
from typing import TYPE_CHECKING, Mapping, Protocol, Sequence

from .model import CommandResult, VmObservation, VmOperation

if TYPE_CHECKING:
    from .policy import VmTargetPolicy


class CommandRunner(Protocol):
    """Runs one short-lived host process with no shell interpretation."""

    def run(
        self,
        argv: Sequence[str],
        *,
        stdin: bytes | None = None,
        timeout: float | None = None,
        env: Mapping[str, str] | None = None,
    ) -> CommandResult:
        """Execute ``argv`` and return its captured result.

        Raises ``DriverUnavailableError`` when the executable does not exist and
        ``CommandFailure`` on timeout; a normal nonzero exit is returned in the
        result so callers can choose whether the exit is fatal.
        """
        ...


class ProcessHandle(Protocol):
    """One owned long-running child process.

    The handle identifies exactly the OS process the runner created. Teardown
    signals this handle, never a numeric PID rediscovered from a file or a
    process search, so an unrelated process that reuses a PID can never be
    signalled.
    """

    @property
    def pid(self) -> int:
        """The operating-system process id of this child."""
        ...

    def poll(self) -> int | None:
        """Return the exit code when the child has exited, otherwise ``None``."""
        ...

    def terminate(self) -> None:
        """Ask the child to stop.

        Raises ``ProcessLookupError`` when the child already exited.
        """
        ...

    def kill(self) -> None:
        """Force the child to stop.

        Raises ``ProcessLookupError`` when the child already exited.
        """
        ...

    def wait(self, timeout: float | None = None) -> int | None:
        """Wait for the child to exit.

        Returns the exit code, or ``None`` when ``timeout`` elapsed first.
        """
        ...


class ProcessRunner(Protocol):
    """Starts one long-running host process owned by the caller."""

    def start(
        self,
        argv: Sequence[str],
        *,
        log_path: Path | None = None,
        env: Mapping[str, str] | None = None,
    ) -> ProcessHandle:
        """Start ``argv`` in the foreground and return its handle.

        Raises ``DriverUnavailableError`` when the executable does not exist and
        ``OSError`` when the process cannot be started or its log cannot be
        opened.
        """
        ...


class VmQueryPort(Protocol):
    """Read-only status port for the selected assigned VM.

    ``inspect`` returns an immutable observation and must never change VM
    power state, hardening state, or run control state. Probes are audited by
    the adapter at the transport boundary.
    """

    def inspect(self) -> VmObservation:
        """Observe the selected assigned VM without changing its state."""
        ...


class VmGuardStatus(Protocol):
    """Narrow read-only view of a guard latch for runner orchestration."""

    @property
    def blocked_reason(self) -> str | None:
        """Return the latched failure reason, or ``None`` while healthy."""
        ...


class VmDriver(Protocol):
    """Mutation-capable port for one selected assigned guest.

    This port intentionally has no availability/status check; status belongs
    exclusively to ``VmQueryPort`` so read paths cannot invoke mutation logic.
    """

    name: str

    def provision(self) -> None:
        """Inspect and harden the existing selected assigned VM."""

    def start(self) -> None:
        """Bring the prepared selected VM into the running state."""

    def wait_until_ready(self) -> None:
        """Block until the guest can execute commands."""

    def exec(
        self,
        argv: Sequence[str],
        *,
        cwd: str | None = None,
        env: Mapping[str, str] | None = None,
        timeout: float | None = None,
    ) -> CommandResult:
        """Run one command inside the guest as the ordinary test user."""
        ...

    def exec_root(
        self,
        argv: Sequence[str],
        *,
        cwd: str | None = None,
        env: Mapping[str, str] | None = None,
        timeout: float | None = None,
    ) -> CommandResult:
        """Run one command inside the guest as root.

        Only the isolation-channel agent uses this path; the tests themselves
        always run as a non-root user so the channel cannot be forged by the
        process under test.
        """
        ...

    def copy_in(self, local: Path, remote: str, *, excludes: Sequence[str] = ()) -> None:
        """Copy a host directory tree into the guest directory."""
        ...

    def copy_out(self, remote: str, local: Path, *, root: Path | None = None) -> tuple[str, ...]:
        """Copy a guest directory tree onto the host and report omitted files.

        ``root`` is the canonical approved destination root; when supplied the
        driver must reject a destination whose components below ``root`` are
        symlinks so guest evidence cannot be published outside it. Unsafe,
        opaque, or malformed files are omitted rather than published under
        their original names; their relative paths are returned.
        """
        ...

    def destroy(self) -> None:
        """Restore the selected VM's initial power state; never delete it."""


class VmDriverFactory(Protocol):
    """Composition-root factory selected by the CLI."""

    def create(self) -> VmDriver:
        """Build the driver for one run."""
        ...


class TargetPolicyReader(Protocol):
    """Reads and validates the local selected-VM target policy."""

    def load(self) -> "VmTargetPolicy":
        """Return a validated policy or raise ``UiVmError``."""
        ...


class AuditSink(Protocol):
    """Durable append-only record destination for one run."""

    def prepare(self) -> None:
        """Create a fresh private log, refusing to reuse or truncate one."""
        ...

    def record(self, record: Mapping[str, object]) -> None:
        """Synchronously append and flush one JSON audit record."""
        ...


class PrlctlExecutor(Protocol):
    """Owned adapter port for the typed Parallels command vocabulary."""

    def host_argv(self, operation: VmOperation) -> tuple[str, ...]:
        """Render one allowlisted operation as an exact host argv vector."""
        ...

    def execute(
        self,
        argv: Sequence[str],
        *,
        stdin: bytes | None = None,
        timeout: float | None = None,
    ) -> CommandResult:
        """Run one validated host argv vector and return its result."""
        ...


class RunLock(Protocol):
    """Serializes real VM runs for one selected VM."""

    def acquire(self) -> None:
        """Acquire the exclusive run lock or raise ``UiVmError``."""
        ...

    def release(self) -> None:
        """Release the lock; repeated calls are no-ops."""
        ...
