"""Durable append-only JSONL audit records for selected-VM operations."""

from __future__ import annotations

import json
import os
from datetime import datetime, timezone
from pathlib import Path
from typing import Mapping, Protocol, Sequence

from .model import CommandResult, UiVmError, redact_argv, redact_text, redact_text_status


class AuditSinkError(UiVmError):
    """The durable audit log could not be prepared or recorded."""


class AuditFileSystem(Protocol):
    """Narrow owned durable-file port for the append-only audit sink."""

    def exists(self, path: Path) -> bool:
        """Return whether a path exists."""
        ...

    def is_dir(self, path: Path) -> bool:
        """Return whether a path is a directory."""
        ...

    def mkdir(self, path: Path, mode: int) -> None:
        """Create one directory."""
        ...

    def fsync_directory(self, path: Path) -> None:
        """Fsync a directory entry."""
        ...

    def open_exclusive(self, path: Path) -> int:
        """Open a fresh append-only private file, refusing existing paths."""
        ...

    def write(self, descriptor: int, payload: memoryview) -> int:
        """Write bytes to the already-open log descriptor."""
        ...

    def fsync(self, descriptor: int) -> None:
        """Fsync one descriptor."""
        ...

    def close(self, descriptor: int) -> None:
        """Close one descriptor."""
        ...


class OsAuditFileSystem:
    """Operating-system durable audit storage adapter."""

    def exists(self, path: Path) -> bool:
        return path.exists()

    def is_dir(self, path: Path) -> bool:
        return path.is_dir()

    def mkdir(self, path: Path, mode: int) -> None:
        path.mkdir(mode=mode)

    def fsync_directory(self, path: Path) -> None:
        flags = os.O_RDONLY | getattr(os, "O_DIRECTORY", 0) | getattr(os, "O_NOFOLLOW", 0)
        descriptor = os.open(path, flags)
        try:
            os.fsync(descriptor)
        finally:
            os.close(descriptor)

    def open_exclusive(self, path: Path) -> int:
        flags = (
            os.O_WRONLY
            | os.O_CREAT
            | os.O_EXCL
            | os.O_APPEND
            | getattr(os, "O_NOFOLLOW", 0)
        )
        return os.open(path, flags, 0o600)

    def write(self, descriptor: int, payload: memoryview) -> int:
        return os.write(descriptor, payload)

    def fsync(self, descriptor: int) -> None:
        os.fsync(descriptor)

    def close(self, descriptor: int) -> None:
        os.close(descriptor)


def utc_timestamp() -> str:
    """Return the current UTC timestamp in ISO-8601 form with a Z suffix."""
    return datetime.now(timezone.utc).isoformat(timespec="milliseconds").replace("+00:00", "Z")


def run_audit_path(root: Path, run_id: str) -> Path:
    """Return the fresh per-run JSONL path below the local audit root."""
    if not run_id or run_id in (".", "..") or "/" in run_id or "\\" in run_id:
        raise AuditSinkError(f"refusing an audit run id that is not one path component: {run_id!r}")
    return root / f"{run_id}.jsonl"


def _encode_stream(payload: bytes) -> tuple[str | None, bool, bool]:
    """Return safe text, withheld flag, and redacted flag for one stream.

    Opaque bytes (invalid UTF-8 or NUL-containing output) are never copied into
    the durable log, not even base64-encoded; only byte-count metadata is
    retained. Text is credential-redacted before logging.
    """
    if b"\x00" in payload:
        return None, True, False
    try:
        text = payload.decode("utf-8")
    except UnicodeDecodeError:
        return None, True, False
    safe, ambiguous = redact_text_status(text)
    if ambiguous:
        return None, True, False
    return safe, False, safe != text


def _empty_stream_fields() -> dict[str, object]:
    return {
        "stdout": None,
        "stdout_base64": None,
        "stdout_withheld": False,
        "stdout_bytes": 0,
        "stdout_redacted": False,
        "stderr": None,
        "stderr_base64": None,
        "stderr_withheld": False,
        "stderr_bytes": 0,
        "stderr_redacted": False,
    }


def safe_stream_bytes(payload: bytes) -> bytes:
    """Return log-safe bytes for evidence files; opaque bytes become metadata."""
    text, withheld, _ = _encode_stream(payload)
    if withheld:
        return f"[withheld opaque output: {len(payload)} bytes]\n".encode("utf-8")
    return (text or "").encode("utf-8")


def _stream_fields(result: CommandResult | None) -> dict[str, object]:
    if result is None:
        return _empty_stream_fields()
    fields: dict[str, object] = {}
    for name, payload in (("stdout", result.stdout), ("stderr", result.stderr)):
        text, withheld, redacted = _encode_stream(payload)
        fields[name] = text
        fields[f"{name}_base64"] = None
        fields[f"{name}_withheld"] = withheld
        fields[f"{name}_bytes"] = len(payload)
        fields[f"{name}_redacted"] = redacted
    return fields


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
    record: dict[str, object] = {
        "event": "intent",
        "timestamp": timestamp,
        "run_id": run_id,
        "intent_id": intent_id,
        "vm": vm,
        "operation": operation,
        "host_argv": redact_argv(host_argv),
        "guest_argv": None if guest_argv is None else redact_argv(guest_argv),
        "timeout_seconds": timeout,
        "pre_power": pre_power,
        "post_power": None,
        "exit_code": None,
        "duration_ms": None,
        "timed_out": False,
        "error": None,
    }
    record.update(_empty_stream_fields())
    return record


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
    """Build the post-dispatch outcome record with safe streams."""
    record: dict[str, object] = {
        "event": "outcome",
        "timestamp": timestamp,
        "run_id": run_id,
        "intent_id": intent_id,
        "vm": vm,
        "operation": operation,
        "host_argv": redact_argv(host_argv),
        "guest_argv": None if guest_argv is None else redact_argv(guest_argv),
        "timeout_seconds": timeout,
        "pre_power": pre_power,
        "post_power": post_power,
        "exit_code": exit_code,
        "duration_ms": duration_ms,
        "timed_out": timed_out,
        "error": None if error is None else redact_text(error),
    }
    record.update(_stream_fields(result))
    return record


def _sanitize_record(record: Mapping[str, object]) -> dict[str, object]:
    """Defense-in-depth sanitization at the durable sink boundary."""
    sanitized: dict[str, object] = {}
    for key, value in record.items():
        if key in ("host_argv", "guest_argv") and isinstance(value, (list, tuple)):
            sanitized[key] = redact_argv([str(part) for part in value])
        elif isinstance(value, str):
            sanitized[key] = redact_text(value)
        else:
            sanitized[key] = value
    return sanitized


class JsonlAuditLog:
    """Private append-only JSONL sink for one fresh run."""

    def __init__(self, path: Path, *, files: AuditFileSystem | None = None) -> None:
        self._path = path
        self._files: AuditFileSystem = files if files is not None else OsAuditFileSystem()
        self._fd: int | None = None

    @property
    def path(self) -> Path:
        return self._path

    def _ensure_parent_directories(self) -> None:
        parent = self._path.parent
        missing: list[Path] = []
        candidate = parent
        while not self._files.exists(candidate):
            missing.append(candidate)
            candidate = candidate.parent
        for directory in reversed(missing):
            self._files.mkdir(directory, 0o700)
            # Persist the new directory entry in its parent before any child
            # file or record can be considered durable.
            self._files.fsync_directory(directory.parent)

    def prepare(self) -> None:
        try:
            if self._files.exists(self._path.parent) and not self._files.is_dir(self._path.parent):
                raise NotADirectoryError(
                    f"audit log parent {self._path.parent} is not a directory"
                )
            self._ensure_parent_directories()
        except OSError as error:
            raise AuditSinkError(
                f"cannot create audit log directory {self._path.parent}: {error}"
            ) from error
        try:
            self._fd = self._files.open_exclusive(self._path)
            # Make the new file's own inode/data and its directory entry durable
            # before the caller is allowed to dispatch the first VM command.
            self._files.fsync(self._fd)
            self._files.fsync_directory(self._path.parent)
        except OSError as error:
            if self._fd is not None:
                try:
                    self._files.close(self._fd)
                except OSError:
                    pass
                self._fd = None
            raise AuditSinkError(
                f"cannot create fresh audit log {self._path}: {error}"
            ) from error

    def record(self, record: Mapping[str, object]) -> None:
        if self._fd is None:
            raise AuditSinkError("audit log must be prepared before recording")
        try:
            line = json.dumps(
                _sanitize_record(record),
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
                written = self._files.write(self._fd, view)
                if written <= 0:
                    raise OSError("audit write made no progress")
                view = view[written:]
            self._files.fsync(self._fd)
        except OSError as error:
            raise AuditSinkError(
                f"could not durably append audit log {self._path}: {error}"
            ) from error
