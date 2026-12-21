"""Shared values and errors for the isolated UI-test VM runner."""

from __future__ import annotations

from dataclasses import dataclass
from pathlib import Path
from typing import Callable


class UiVmError(RuntimeError):
    """Base class for runner failures with actionable messages."""


class DriverUnavailableError(UiVmError):
    """The requested VM driver, its CLI, or its base image is unavailable."""


class CommandFailure(UiVmError):
    """A host or guest command that the runner requires exited nonzero."""

    def __init__(self, action: str, result: "CommandResult", *, timed_out: bool = False) -> None:
        self.action = action
        self.result = result
        self.timed_out = timed_out
        detail = (result.stderr_text or result.stdout_text).strip()
        message = f"{action} failed with exit code {result.returncode}"
        super().__init__(f"{message}: {detail}" if detail else message)


@dataclass(frozen=True)
class CommandResult:
    """Captured output of one host or guest command.

    ``stdout`` and ``stderr`` stay as bytes because file copies move tar
    archives across the process boundary; text consumers use the decoding
    properties instead of re-encoding.
    """

    argv: tuple[str, ...]
    returncode: int
    stdout: bytes = b""
    stderr: bytes = b""

    @property
    def stdout_text(self) -> str:
        return self.stdout.decode("utf-8", errors="replace")

    @property
    def stderr_text(self) -> str:
        return self.stderr.decode("utf-8", errors="replace")

    @property
    def succeeded(self) -> bool:
        return self.returncode == 0


@dataclass(frozen=True)
class DriverStatus:
    """Read-only availability report for one driver and its base image."""

    driver: str
    available: bool
    detail: str


@dataclass(frozen=True)
class Suite:
    """One command sequence the runner executes inside the guest.

    ``cwd`` is a repository-relative directory. It defaults to ``plugin`` for
    the JavaScript UI suites; other gates pass ``.`` to run from the copied
    worktree root.
    """

    name: str
    argv: tuple[str, ...]
    cwd: str = "plugin"


@dataclass(frozen=True)
class UiVmConfig:
    """Everything the runner needs that is not a driver choice."""

    workspace: Path
    artifacts: Path
    setup_suites: tuple[Suite, ...]
    test_suites: tuple[Suite, ...]
    artifact_paths: tuple[str, ...]
    keep: bool = False
    update_baselines: bool = False


POWER_RUNNING = "running"
POWER_STOPPED = "stopped"
POWER_SUSPENDED = "suspended"
POWER_UNKNOWN = "unknown"
POWER_STATES = (POWER_RUNNING, POWER_STOPPED, POWER_SUSPENDED, POWER_UNKNOWN)


@dataclass(frozen=True)
class VmOperation:
    """One typed, allowlisted Parallels operation sent through the guard."""

    kind: str
    target: str
    guest_argv: tuple[str, ...] | None = None
    stdin: bytes | None = None
    timeout: float | None = None
    power_after: str | None = None
    power_parser: Callable[[CommandResult, str], str] | None = None
