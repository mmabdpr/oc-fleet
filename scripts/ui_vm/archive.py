"""Tar archive helpers shared by the VM driver adapters.

The adapters move directory trees across a process boundary. Building and
validating the archive here keeps the path-traversal policy in one tested
place instead of duplicating it in every driver. Extraction never writes
through the destination path directly: every member is validated into a fresh
staging directory first, and only regular files and directories are published
after the destination path is checked for symlinked components.
"""

from __future__ import annotations

import io
import os
import shutil
import tarfile
import tempfile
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


def _lexists(path: Path) -> bool:
    try:
        os.lstat(path)
    except FileNotFoundError:
        return False
    return True


def _reject_symlinked_destination(directory: Path) -> None:
    """Refuse a destination whose nearest existing component is a symlink.

    Canonical OS aliases such as macOS ``/var`` are followed by the nearest
    component's parent, so they do not count as a local redirect. A symlink
    at the destination or at the nearest existing parent would publish outside
    the intended output tree, so it fails closed.
    """
    existing = directory.absolute()
    while not _lexists(existing):
        existing = existing.parent
    if existing.parent.resolve() / existing.name != existing.resolve():
        raise UiVmError(f"refusing to extract into a symlinked destination path: {existing}")


def _validated_members(archive: tarfile.TarFile) -> None:
    for member in archive.getmembers():
        member_path = PurePosixPath(member.name)
        if member_path.is_absolute() or ".." in member_path.parts:
            raise UiVmError(f"refusing to extract archive member outside the destination: {member.name}")
        if not (member.isdir() or member.isfile()):
            raise UiVmError(f"refusing to extract a non-regular archive member: {member.name}")


def _stage_archive(payload: bytes, staging: Path) -> None:
    with tarfile.open(fileobj=io.BytesIO(payload), mode="r:*") as archive:
        _validated_members(archive)
        archive.extractall(staging, filter="data")


def _publish(staging: Path, directory: Path) -> None:
    directory.mkdir(parents=True, exist_ok=True)
    for root, _, files in os.walk(staging, followlinks=False):
        relative = Path(root).relative_to(staging)
        target_root = directory / relative
        _reject_symlinked_destination(target_root)
        target_root.mkdir(parents=True, exist_ok=True)
        for name in files:
            os.replace(Path(root) / name, target_root / name)


def extract_tar(payload: bytes, directory: Path) -> None:
    """Extract a trusted guest archive after validating it in a fresh directory."""
    if not payload:
        raise UiVmError(f"cannot extract an empty archive into {directory}")
    try:
        _reject_symlinked_destination(directory)
        directory.parent.mkdir(parents=True, exist_ok=True)
        staging = Path(tempfile.mkdtemp(prefix=f".{directory.name}-extract-", dir=directory.parent))
        try:
            _stage_archive(payload, staging)
            _reject_symlinked_destination(directory)
            _publish(staging, directory)
        finally:
            shutil.rmtree(staging, ignore_errors=True)
    except UiVmError:
        raise
    except (tarfile.TarError, OSError) as error:
        raise UiVmError(f"cannot extract archive into {directory}: {error}") from error
