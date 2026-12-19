"""Tar archive helpers shared by the VM driver adapters.

The adapters move directory trees across a process boundary. Building and
validating the archive here keeps the path-traversal policy in one tested
place instead of duplicating it in every driver.
"""

from __future__ import annotations

import io
import tarfile
from pathlib import Path, PurePosixPath
from typing import Sequence

from .model import UiVmError


def _excluded(name: str, excludes: Sequence[PurePosixPath]) -> bool:
    normalized = name[2:] if name.startswith("./") else name
    if normalized in ("", "."):
        return False
    parts = PurePosixPath(normalized).parts
    return any(parts[: len(exclude.parts)] == exclude.parts for exclude in excludes)


def tar_directory(directory: Path, excludes: Sequence[str] = ()) -> bytes:
    """Return a gzip-free tar archive of ``directory`` with root-relative names."""
    if not directory.is_dir():
        raise UiVmError(f"cannot copy {directory}: it is not a directory")
    excluded = tuple(PurePosixPath(exclude.strip("/")) for exclude in excludes if exclude.strip("/"))
    buffer = io.BytesIO()
    try:
        with tarfile.open(fileobj=buffer, mode="w") as archive:
            archive.add(
                directory,
                arcname=".",
                filter=lambda info: None if _excluded(info.name, excluded) else info,
            )
    except OSError as error:
        raise UiVmError(f"cannot archive {directory}: {error}") from error
    return buffer.getvalue()


def extract_tar(payload: bytes, directory: Path) -> None:
    """Extract a trusted guest archive after rejecting absolute or climbing paths."""
    if not payload:
        raise UiVmError(f"cannot extract an empty archive into {directory}")
    try:
        with tarfile.open(fileobj=io.BytesIO(payload), mode="r:*") as archive:
            for member in archive.getmembers():
                member_path = PurePosixPath(member.name)
                if member_path.is_absolute() or ".." in member_path.parts:
                    raise UiVmError(f"refusing to extract archive member outside the destination: {member.name}")
            directory.mkdir(parents=True, exist_ok=True)
            archive.extractall(directory, filter="data")
    except (tarfile.TarError, OSError) as error:
        raise UiVmError(f"cannot extract archive into {directory}: {error}") from error
