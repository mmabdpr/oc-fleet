"""Tar archive helpers shared by the VM driver adapters.

The adapters move directory trees across a process boundary. Building and
validating the archive here keeps the path-traversal policy in one tested
place instead of duplicating it in every driver.

Extraction never writes through the destination path directly. The approved
destination root is canonicalized once with the operating system resolver (so
macOS aliases such as ``/tmp`` -> ``/private/tmp`` work), the guest-supplied
relative destination is derived from that approved root, every existing
component of the relative destination must be a real directory rather than a
symlink, and only regular files and directories are published from a fresh
staging directory after every archive member is validated.
"""

from __future__ import annotations

import io
import os
import shutil
import tarfile
import tempfile
from pathlib import Path, PurePosixPath
from typing import Callable, Sequence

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


def _canonical_destination(directory: Path) -> Path:
    """Resolve one approved root or alias so OS path aliases are not redirects."""
    return Path(os.path.realpath(directory))


def _relative_beneath(root: Path, directory: Path) -> Path:
    """Return ``directory`` relative to ``root`` using the caller's spelling.

    The approved root is canonicalized only once by the caller. The relative
    suffix is computed lexically so a symlink below the root is not resolved
    away before the component check can reject it.
    """
    root_absolute = Path(os.path.abspath(root))
    directory_absolute = Path(os.path.abspath(directory))
    try:
        relative = directory_absolute.relative_to(root_absolute)
    except ValueError as error:
        raise UiVmError(f"refusing to extract outside the approved destination root: {directory}") from error
    return Path(".") if not relative.parts else relative


def _reject_symlinked_component(destination: Path, target: Path) -> None:
    """Refuse to publish through a pre-existing symlink below the destination.

    The destination itself is already canonical, so only components created
    below it can redirect writes. Every existing component must be a real
    directory; a symlink fails closed before anything is moved.
    """
    relative = target.relative_to(destination)
    current = destination
    for part in relative.parts:
        current = current / part
        if _lexists(current) and current.is_symlink():
            raise UiVmError(f"refusing to extract through a symlinked destination component: {current}")


def _reject_symlinked_beneath(root: Path, relative: Path) -> None:
    """Reject every existing symlinked component of the relative destination."""
    current = root
    for part in relative.parts:
        current = current / part
        if not _lexists(current):
            continue
        if current.is_symlink():
            raise UiVmError(f"refusing to extract through a symlinked destination component: {current}")
        if not current.is_dir():
            raise UiVmError(f"refusing to extract over a non-directory destination component: {current}")


def _validated_members(archive: tarfile.TarFile) -> None:
    for member in archive.getmembers():
        member_path = PurePosixPath(member.name)
        if member_path.is_absolute() or ".." in member_path.parts:
            raise UiVmError(f"refusing to extract archive member outside the destination: {member.name}")
        if not (member.isdir() or member.isfile()):
            raise UiVmError(f"refusing to extract a non-regular archive member: {member.name}")


def _stage_archive(
    payload: bytes,
    staging: Path,
    content_filter: Callable[[bytes], bytes] | None,
) -> None:
    with tarfile.open(fileobj=io.BytesIO(payload), mode="r:*") as archive:
        _validated_members(archive)
        archive.extractall(staging, filter="data")
    if content_filter is not None:
        for root, _, files in os.walk(staging, followlinks=False):
            for name in files:
                path = Path(root) / name
                path.write_bytes(content_filter(path.read_bytes()))


def _publish(staging: Path, destination: Path) -> None:
    destination.mkdir(parents=True, exist_ok=True)
    for root, _, files in os.walk(staging, followlinks=False):
        relative = Path(root).relative_to(staging)
        target_root = destination / relative
        _reject_symlinked_component(destination, target_root)
        target_root.mkdir(parents=True, exist_ok=True)
        for name in files:
            os.replace(Path(root) / name, target_root / name)


def extract_tar(
    payload: bytes,
    directory: Path,
    *,
    root: Path | None = None,
    content_filter: Callable[[bytes], bytes] | None = None,
) -> None:
    """Extract a trusted guest archive after validating it in a fresh directory.

    ``root`` names the approved host directory the caller selected for this
    publication, and ``directory`` is the exact destination below it. When a
    root is supplied it is canonicalized once and every symlinked component in
    the relative destination is rejected before any file is published, so a
    pre-existing link cannot redirect guest evidence outside the approved
    directory.
    """
    if not payload:
        raise UiVmError(f"cannot extract an empty archive into {directory}")
    if root is None:
        destination = _canonical_destination(directory)
    else:
        approved_root = _canonical_destination(root)
        relative = _relative_beneath(root, directory)
        _reject_symlinked_beneath(approved_root, relative)
        destination = approved_root if relative == Path(".") else approved_root / relative
    try:
        destination.parent.mkdir(parents=True, exist_ok=True)
        staging = Path(tempfile.mkdtemp(prefix=f".{destination.name}-extract-", dir=destination.parent))
        try:
            _stage_archive(payload, staging, content_filter)
            _publish(staging, destination)
        finally:
            shutil.rmtree(staging, ignore_errors=True)
    except UiVmError:
        raise
    except (tarfile.TarError, OSError) as error:
        raise UiVmError(f"cannot extract archive into {directory}: {error}") from error
