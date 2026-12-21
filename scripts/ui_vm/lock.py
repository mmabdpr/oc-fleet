"""Serialized per-VM run lock for the isolated UI-test VM runner."""

from __future__ import annotations

import fcntl
import hashlib
import os
from pathlib import Path

from .model import UiVmError


class VmRunLock:
    """Advisory exclusive lock keyed by the selected VM name."""

    def __init__(self, directory: Path, vm_name: str) -> None:
        digest = hashlib.sha256(vm_name.encode("utf-8")).hexdigest()[:32]
        self._path = directory / f"vm-{digest}.lock"
        self._fd: int | None = None

    @property
    def path(self) -> Path:
        return self._path

    def acquire(self) -> None:
        flags = os.O_RDWR | os.O_CREAT | getattr(os, "O_NOFOLLOW", 0)
        try:
            self._path.parent.mkdir(parents=True, exist_ok=True, mode=0o700)
            fd = os.open(self._path, flags, 0o600)
        except OSError as error:
            raise UiVmError(f"could not open the selected-VM run lock {self._path}: {error}") from error
        try:
            fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except BlockingIOError as error:
            os.close(fd)
            raise UiVmError(
                "another UI VM run is active for the selected VM; wait for it to finish"
            ) from error
        except OSError as error:
            os.close(fd)
            raise UiVmError(f"could not acquire the selected-VM run lock {self._path}: {error}") from error
        self._fd = fd

    def release(self) -> None:
        fd = self._fd
        if fd is None:
            return
        self._fd = None
        try:
            fcntl.flock(fd, fcntl.LOCK_UN)
        except OSError as error:
            raise UiVmError(f"could not release the selected-VM run lock {self._path}: {error}") from error
        finally:
            os.close(fd)
