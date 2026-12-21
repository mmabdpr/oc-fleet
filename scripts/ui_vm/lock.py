"""Single checkout-wide exclusive run lock for the isolated UI-test VM runner.

The lock is deliberately independent of the selected VM name. Selection can
change while a long guest command is running; a single lock held from policy
binding through teardown prevents a second runner from binding the new target
while the first run still controls VM state, audit, or evidence.
"""

from __future__ import annotations

import fcntl
import os
from pathlib import Path
from typing import Protocol

from .model import UiVmError

RUN_LOCK_FILENAME = "ui-vm-run.lock"


class LockFileSystem(Protocol):
    """Narrow owned file/lock port so failures never patch unowned OS modules."""

    def ensure_parent(self, directory: Path) -> None:
        """Create the private lock directory when missing."""
        ...

    def open_lock(self, path: Path) -> int:
        """Open the private lock file without following symlinks."""
        ...

    def try_lock(self, descriptor: int) -> None:
        """Take a non-blocking exclusive advisory lock."""
        ...

    def unlock(self, descriptor: int) -> None:
        """Release the advisory lock."""
        ...

    def close(self, descriptor: int) -> None:
        """Close the descriptor."""
        ...


class OsLockFileSystem:
    """Operating-system lock file adapter owned at the composition root."""

    def ensure_parent(self, directory: Path) -> None:
        directory.mkdir(parents=True, exist_ok=True, mode=0o700)

    def open_lock(self, path: Path) -> int:
        flags = os.O_RDWR | os.O_CREAT | getattr(os, "O_NOFOLLOW", 0)
        return os.open(path, flags, 0o600)

    def try_lock(self, descriptor: int) -> None:
        fcntl.flock(descriptor, fcntl.LOCK_EX | fcntl.LOCK_NB)

    def unlock(self, descriptor: int) -> None:
        fcntl.flock(descriptor, fcntl.LOCK_UN)

    def close(self, descriptor: int) -> None:
        os.close(descriptor)


class VmRunLock:
    """One checkout-wide exclusive lock held while any run is active."""

    def __init__(
        self,
        directory: Path,
        vm_name: str | None = None,
        *,
        files: LockFileSystem | None = None,
    ) -> None:
        del vm_name  # the checkout-wide lock is intentionally independent of selection
        self._path = directory / RUN_LOCK_FILENAME
        self._files: LockFileSystem = files if files is not None else OsLockFileSystem()
        self._fd: int | None = None

    @property
    def path(self) -> Path:
        return self._path

    def acquire(self) -> None:
        try:
            self._files.ensure_parent(self._path.parent)
            descriptor = self._files.open_lock(self._path)
        except OSError as error:
            raise UiVmError(f"could not open the checkout UI VM run lock {self._path}: {error}") from error
        try:
            self._files.try_lock(descriptor)
        except BlockingIOError as error:
            self._files.close(descriptor)
            raise UiVmError(
                "another UI VM run is active in this checkout; wait for it to finish before starting another"
            ) from error
        except OSError as error:
            self._files.close(descriptor)
            raise UiVmError(f"could not acquire the checkout UI VM run lock {self._path}: {error}") from error
        self._fd = descriptor

    def release(self) -> None:
        descriptor = self._fd
        if descriptor is None:
            return
        self._fd = None
        try:
            self._files.unlock(descriptor)
        except OSError as error:
            raise UiVmError(f"could not release the checkout UI VM run lock {self._path}: {error}") from error
        finally:
            self._files.close(descriptor)
