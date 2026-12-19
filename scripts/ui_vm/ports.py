"""Owned ports for the isolated UI-test VM runner.

The runner depends only on these narrow abstractions. The Parallels and QEMU
adapters own every unowned CLI interaction; the in-memory driver and command
runner in the test suite implement the same contracts so the orchestration is
covered without a real VM.
"""

from __future__ import annotations

from pathlib import Path
from typing import Mapping, Protocol, Sequence

from .model import CommandResult, DriverStatus


class CommandRunner(Protocol):
    """Runs one host process with no shell interpretation."""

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


class VmDriver(Protocol):
    """One disposable guest bound to a provisioned run."""

    name: str

    def check(self) -> DriverStatus:
        """Report whether the driver CLI and its configured base are usable."""
        ...

    def provision(self) -> None:
        """Create the disposable clone or overlay from the clean base."""

    def start(self) -> None:
        """Boot the disposable guest."""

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
        """Run one command inside the guest."""
        ...

    def copy_in(self, local: Path, remote: str, *, excludes: Sequence[str] = ()) -> None:
        """Copy a host directory tree into the guest directory."""
        ...

    def copy_out(self, remote: str, local: Path) -> None:
        """Copy a guest directory tree onto the host."""
        ...

    def destroy(self) -> None:
        """Stop and permanently remove the disposable guest."""
        ...


class VmDriverFactory(Protocol):
    """Composition-root factory selected by the CLI."""

    def create(self) -> VmDriver:
        """Build the driver for one run."""
        ...
