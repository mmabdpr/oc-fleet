"""Durable append-only JSONL audit records for selected-VM operations."""

from __future__ import annotations

import base64
import json
import os
from datetime import datetime, timezone
from pathlib import Path
from typing import Mapping, Sequence

from .model import CommandResult, UiVmError


class AuditSinkError(UiVmError):
    """The durable audit log could not be prepared or recorded."""


def utc_timestamp() -> str:
    """Return the current UTC timestamp in ISO-8601 form with a Z suffix."""
    return datetime.now(timezone.utc).isoformat(timespec="milliseconds").replace("+00:00", "Z")


def run_audit_path(root: Path, run_id: str) -> Path:
    """Return the fresh per-run JSONL path below the local audit root."""
    if not run_id or run_id in (".", "..") or "/" in run_id or "\\" in run_id:
        raise AuditSinkError(f"refusing an audit run id that is not one path component: {run_id!r}")
    return root / f"{run_id}.jsonl"


def _encode_stream(payload: bytes) -> tuple[str | None, str | None]:
    try:
        text = payload.decode("utf-8")
    except UnicodeDecodeError:
        return None, base64.b64encode(payload).decode("ascii")
    if "\x00" in text:
        return None, base64.b64encode(payload).decode("ascii")
    return text, None


def _stream_fields(result: CommandResult | None) -> dict[str, object]:
    if result is None:
        return {
            "stdout": None,
            "stdout_base64": None,
            "stderr": None,
            "stderr_base64": None,
        }
    stdout, stdout_base64 = _encode_stream(result.stdout)
    stderr, stderr_base64 = _encode_stream(result.stderr)
    return {
        "stdout": stdout,
        "stdout_base64": stdout_base64,
        "stderr": stderr,
        "stderr_base64": stderr_base64,
    }


def intent_record(
    *,
    timestamp: str,
    run_id: str,
    intent_id: str,
    vm: str,
    operation: str,
    host_argv: Sequence[str],
    guest_argv: Sequence[str] | None,
    pre_power: str,
    timeout: float | None,
) -> dict[str, object]:
    """Build the synchronous pre-dispatch intent record."""
    return {
        "event": "intent",
        "timestamp": timestamp,
        "run_id": run_id,
        "intent_id": intent_id,
        "vm": vm,
        "operation": operation,
        "host_argv": list(host_argv),
        "guest_argv": None if guest_argv is None else list(guest_argv),
        "timeout_seconds": timeout,
        "pre_power": pre_power,
        "post_power": None,
        "exit_code": None,
        "duration_ms": None,
        "timed_out": False,
        "error": None,
        "stdout": None,
        "stdout_base64": None,
        "stderr": None,
        "stderr_base64": None,
    }


def outcome_record(
    *,
    timestamp: str,
    run_id: str,
    intent_id: str,
    vm: str,
    operation: str,
    host_argv: Sequence[str],
    guest_argv: Sequence[str] | None,
    timeout: float | None,
    pre_power: str,
    post_power: str,
    exit_code: int | None,
    duration_ms: int,
    timed_out: bool,
    result: CommandResult | None,
    error: str | None,
) -> dict[str, object]:
    """Build the post-dispatch outcome record with full safe streams."""
    record: dict[str, object] = {
        "event": "outcome",
        "timestamp": timestamp,
        "run_id": run_id,
        "intent_id": intent_id,
        "vm": vm,
        "operation": operation,
        "host_argv": list(host_argv),
        "guest_argv": None if guest_argv is None else list(guest_argv),
        "timeout_seconds": timeout,
        "pre_power": pre_power,
        "post_power": post_power,
        "exit_code": exit_code,
        "duration_ms": duration_ms,
        "timed_out": timed_out,
        "error": error,
    }
    record.update(_stream_fields(result))
    return record


class JsonlAuditLog:
    """Private append-only JSONL sink for one fresh run."""

    def __init__(self, path: Path) -> None:
        self._path = path
        self._fd: int | None = None

    @property
    def path(self) -> Path:
        return self._path

    def prepare(self) -> None:
        try:
            self._path.parent.mkdir(parents=True, exist_ok=True, mode=0o700)
        except OSError as error:
            raise AuditSinkError(f"cannot create audit log directory {self._path.parent}: {error}") from error
        flags = (
            os.O_WRONLY
            | os.O_CREAT
            | os.O_EXCL
            | os.O_APPEND
            | getattr(os, "O_NOFOLLOW", 0)
        )
        try:
            self._fd = os.open(self._path, flags, 0o600)
        except OSError as error:
            raise AuditSinkError(
                f"cannot create fresh audit log {self._path}: {error}"
            ) from error

    def record(self, record: Mapping[str, object]) -> None:
        if self._fd is None:
            raise AuditSinkError("audit log must be prepared before recording")
        try:
            line = json.dumps(
                dict(record),
                sort_keys=True,
                separators=(",", ":"),
                ensure_ascii=False,
            ) + "\n"
        except (TypeError, ValueError) as error:
            raise AuditSinkError(f"audit record is not JSON-serializable: {error}") from error
        payload = line.encode("utf-8")
        view = memoryview(payload)
        try:
            while view:
                written = os.write(self._fd, view)
                if written <= 0:
                    raise OSError("audit write made no progress")
                view = view[written:]
            os.fsync(self._fd)
        except OSError as error:
            raise AuditSinkError(
                f"could not durably append audit log {self._path}: {error}"
            ) from error
