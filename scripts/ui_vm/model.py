"""Shared values and errors for the isolated UI-test VM runner."""

from __future__ import annotations

import json
import re
from dataclasses import dataclass
from pathlib import Path
from typing import Callable, Sequence

_SECRET_NAMES = r"(?:password|passwd|passphrase|secret|token|api[_-]?key|access[_-]?key|private[_-]?key|credentials?|authorization|auth)"
_SECRET_VALUE = (
    r"(?:'(?:[^'\\\n]|\\.)*'|\"(?:[^\"\\\n]|\\.)*\"|"
    r"[^\s;&|\n]+(?:\s+(?!-{1,2}[A-Za-z0-9])[^\s;&|\n]+)*)"
)
_FLAG_SECRET = re.compile(
    rf"(?i)(--?[a-z0-9_-]*{_SECRET_NAMES}[a-z0-9_-]*(?:=|\s+))({_SECRET_VALUE})"
)
_ENV_SECRET = re.compile(
    rf"(?i)(\b[a-z0-9_]*{_SECRET_NAMES}[a-z0-9_]*\s*=\s*)({_SECRET_VALUE})"
)
_JSON_STRING = r'"(?:[^"\\\r\n]|\\.)*"'
_JSON_SECRET = re.compile(
    rf'(?i)("(?:[^"\\\r\n]|\\.)*{_SECRET_NAMES}(?:[^"\\\r\n]|\\.)*"\s*:\s*)'
    rf'({_JSON_STRING}|[^,}}\s]+)'
)
_QUERY_SECRET = re.compile(
    rf"(?i)([?&]{_SECRET_NAMES}=)([^&\s]+)"
)
_LABEL_SECRET = re.compile(
    rf"(?i)(\b[a-z0-9_-]*{_SECRET_NAMES}[a-z0-9_-]*\s*:\s*)({_SECRET_VALUE})"
)
_URL_USERINFO = re.compile(r"([a-zA-Z][a-zA-Z0-9+.-]*://)([^/\s:@]+):([^/\s@]+)@")
_BEARER = re.compile(r"(?i)\b(Bearer|Basic)\s+[A-Za-z0-9._~+/=-]+")
_OPTION_SECRET_NAME = re.compile(
    rf"(?i)^-{{1,2}}[a-z0-9_-]*{_SECRET_NAMES}[a-z0-9_-]*$"
)
REDACTED = "<redacted>"
_SECRET_KEY = re.compile(rf"(?i){_SECRET_NAMES}")
_UNREDACTED_JSON_SECRET = re.compile(
    rf'(?i)"(?:[^"\\\r\n]|\\.)*{_SECRET_NAMES}(?:[^"\\\r\n]|\\.)*"\s*:'
    rf'(?!\s*"{re.escape(REDACTED)}")'
)
_JSON_NESTED_SECRET = re.compile(
    rf'(?i)"(?:[^"\\\r\n]|\\.)*{_SECRET_NAMES}(?:[^"\\\r\n]|\\.)*"\s*:\s*[\[{{]'
)


def _redact_patterns(text: str) -> str:
    redacted = _URL_USERINFO.sub(rf"\1{REDACTED}@", text)
    redacted = _BEARER.sub(rf"\1 {REDACTED}", redacted)
    redacted = _JSON_SECRET.sub(lambda match: f'{match.group(1)}"{REDACTED}"', redacted)
    redacted = _ENV_SECRET.sub(rf"\1{REDACTED}", redacted)
    redacted = _LABEL_SECRET.sub(rf"\1{REDACTED}", redacted)
    redacted = _QUERY_SECRET.sub(rf"\1{REDACTED}", redacted)
    redacted = _FLAG_SECRET.sub(rf"\1{REDACTED}", redacted)
    return redacted


def redact_text_status(text: str) -> tuple[str, bool]:
    """Return redacted text and whether credential-bearing output is ambiguous."""
    stripped = text.strip()
    if stripped and stripped[0] in "[{":
        try:
            parsed = json.loads(stripped)
        except json.JSONDecodeError:
            parsed = None
        if parsed is not None:
            redacted = _redact_json_value(parsed)
            if redacted == parsed:
                return text, False
            safe = json.dumps(redacted, ensure_ascii=False, separators=(",", ":"))
            return safe, False
    nested = bool(_JSON_NESTED_SECRET.search(text))
    redacted = _redact_patterns(text)
    return redacted, nested or bool(_UNREDACTED_JSON_SECRET.search(redacted))


def _redact_json_value(value: object) -> object:
    if isinstance(value, dict):
        return {
            key: REDACTED if _SECRET_KEY.search(key) else _redact_json_value(item)
            for key, item in value.items()
        }
    if isinstance(value, list):
        return [_redact_json_value(item) for item in value]
    if isinstance(value, str):
        safe, ambiguous = redact_text_status(value)
        return REDACTED if ambiguous else safe
    return value


def redact_text(text: str) -> str:
    """Mask credential-bearing values before text enters logs or errors."""
    safe, ambiguous = redact_text_status(text)
    return REDACTED if ambiguous else safe


def redact_argv(argv: Sequence[str]) -> list[str]:
    """Redact credential-bearing arguments while preserving command shape."""
    result: list[str] = []
    expect_secret_value = False
    in_secret_value = False
    for argument in argv:
        if expect_secret_value:
            result.append(REDACTED)
            expect_secret_value = False
            in_secret_value = True
            continue
        if in_secret_value:
            if argument.startswith("-"):
                in_secret_value = False
            else:
                result.append(REDACTED)
                continue
        redacted = redact_text(argument)
        result.append(redacted)
        if _OPTION_SECRET_NAME.fullmatch(argument):
            expect_secret_value = True
    return result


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
        detail = redact_text(result.stderr_text or result.stdout_text).strip()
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
class VmObservation:
    """Immutable selected-VM status returned by the read-only query port."""

    driver: str
    available: bool
    power_state: str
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
POWER_PAUSED = "paused"
POWER_UNKNOWN = "unknown"
POWER_STATES = (POWER_RUNNING, POWER_STOPPED, POWER_SUSPENDED, POWER_PAUSED, POWER_UNKNOWN)


@dataclass(frozen=True)
class VmOperation:
    """One typed, allowlisted Parallels operation sent through the guard."""

    kind: str
    target: str
    guest_argv: tuple[str, ...] | None = None
    stdin: bytes | None = None
    timeout: float | None = None
    power_parser: Callable[[CommandResult, str], str] | None = None
    drop_state: bool = False
