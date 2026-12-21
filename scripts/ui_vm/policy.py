"""Local selected-VM target policy for the isolated UI-test VM runner.

The policy is user-specific and lives only in gitignored local configuration.
Tracked code and documentation use placeholders; runtime reads the local file
from the main project checkout even when the runner is launched from a linked
worktree.
"""

from __future__ import annotations

import errno
import json
import os
import stat

from dataclasses import dataclass
from pathlib import Path
from typing import Mapping, Protocol

from .model import UiVmError

POLICY_DRIVER = "parallels"
POLICY_RELATIVE_PATH = Path(".fleet") / "vm-targets.json"
POLICY_PATH_ENV = "OC_FLEET_VM_TARGETS"
EXPECTED_POLICY_KEYS = frozenset({"driver", "selected", "allowed"})
ASSIGNED_VM_COUNT = 3


class VmPolicyError(UiVmError):
    """The local selected-VM policy is missing, unreadable, or invalid."""


@dataclass(frozen=True)
class VmTargetPolicy:
    """Validated local policy: one selected VM among exactly three allowed VMs."""

    driver: str
    selected: str
    allowed: tuple[str, ...]


def _validate_vm_name(name: object, label: str) -> str:
    if not isinstance(name, str) or not name.strip():
        raise VmPolicyError(f"VM target policy {label} must be a non-empty string")
    if name.startswith("-"):
        raise VmPolicyError(
            f"VM target policy {label} rejects option-like VM name {name!r}"
        )
    if name != name.strip() or any(
        ord(char) < 32 or ord(char) == 127 for char in name
    ):
        raise VmPolicyError(
            f"VM target policy {label} rejects whitespace or control characters in VM name {name!r}"
        )
    if any(char.isspace() and char != " " for char in name):
        raise VmPolicyError(
            f"VM target policy {label} rejects whitespace or control characters in VM name {name!r}"
        )
    if "template" in name.lower():
        raise VmPolicyError(
            f"VM target policy {label} rejects template VM name {name!r}"
        )
    return name


def parse_policy(data: object) -> VmTargetPolicy:
    """Validate a decoded policy object fail-closed."""
    if not isinstance(data, dict):
        raise VmPolicyError("VM target policy must be a JSON object")
    keys = set(data)
    if keys != EXPECTED_POLICY_KEYS:
        raise VmPolicyError(
            "VM target policy must contain exactly driver, selected, and allowed"
        )
    driver = data["driver"]
    if driver != POLICY_DRIVER:
        raise VmPolicyError(
            f"VM target policy driver must be {POLICY_DRIVER!r}, got {driver!r}"
        )
    selected = _validate_vm_name(data["selected"], "selected")
    allowed = data["allowed"]
    if not isinstance(allowed, list) or len(allowed) != ASSIGNED_VM_COUNT:
        raise VmPolicyError(
            f"VM target policy allowed must list exactly {ASSIGNED_VM_COUNT} assigned VMs"
        )
    allowed_names: list[str] = []
    for entry in allowed:
        try:
            allowed_names.append(_validate_vm_name(entry, "allowed entries"))
        except VmPolicyError as error:
            # Preserve the stable diagnostic for blank/non-string entries.
            if not isinstance(entry, str) or not entry.strip():
                raise VmPolicyError(
                    "VM target policy allowed entries must be non-empty strings"
                ) from error
            raise
    if len(set(allowed_names)) != ASSIGNED_VM_COUNT:
        raise VmPolicyError("VM target policy allowed VM names must be distinct")
    if selected not in allowed_names:
        raise VmPolicyError("VM target policy selected VM must be one of the allowed VMs")
    return VmTargetPolicy(driver=driver, selected=selected, allowed=tuple(allowed_names))


class CheckoutFileReader(Protocol):
    """Narrow owned byte-to-text file reader for checkout metadata."""

    def read_text(self, path: Path) -> str:
        """Read one UTF-8 checkout metadata file."""
        ...


class OsCheckoutFileReader:
    """Operating-system checkout metadata reader used at the composition root."""

    def read_text(self, path: Path) -> str:
        return path.read_text(encoding="utf-8")


def _git_file_path(marker: Path, files: CheckoutFileReader | None = None) -> Path:
    reader = files if files is not None else OsCheckoutFileReader()
    try:
        contents = reader.read_text(marker)
    except (OSError, UnicodeDecodeError) as error:
        raise VmPolicyError(f"cannot read git marker {marker}: {error}") from error
    first_line = contents.splitlines()[0] if contents.splitlines() else ""
    prefix = "gitdir:"
    if not first_line.startswith(prefix):
        raise VmPolicyError(f"git marker {marker} does not contain a gitdir path")
    raw = first_line[len(prefix) :].strip()
    if not raw:
        raise VmPolicyError(f"git marker {marker} has an empty gitdir path")
    path = Path(raw).expanduser()
    if not path.is_absolute():
        path = marker.parent / path
    return path.resolve()


def main_checkout_root(start: Path, *, files: CheckoutFileReader | None = None) -> Path:
    """Resolve the main checkout root from a checkout or linked worktree."""
    reader = files if files is not None else OsCheckoutFileReader()
    resolved = start.resolve()
    for candidate in (resolved, *resolved.parents):
        marker = candidate / ".git"
        if marker.is_dir():
            return candidate
        if marker.is_file():
            gitdir = _git_file_path(marker, reader)
            common_file = gitdir / "commondir"
            if not common_file.is_file():
                raise VmPolicyError(
                    f"cannot resolve the main checkout from linked git directory {gitdir}"
                )
            try:
                raw = reader.read_text(common_file).strip()
            except (OSError, UnicodeDecodeError) as error:
                raise VmPolicyError(f"cannot read git commondir {common_file}: {error}") from error
            if not raw:
                raise VmPolicyError(f"git commondir {common_file} is empty")
            common = Path(raw).expanduser()
            if not common.is_absolute():
                common = gitdir / common
            common = common.resolve()
            if common.name != ".git":
                raise VmPolicyError(
                    f"linked worktree common git directory {common} is not a .git directory"
                )
            return common.parent
    return resolved


def resolve_policy_path(main_root: Path, environment: Mapping[str, str]) -> Path:
    """Return the sole authoritative local policy path in the main checkout.

    The main checkout's ``.fleet/vm-targets.json`` is the only assignment
    authority. Environment overrides, including alternate relative or
    absolute paths, are rejected before any policy load or VM dispatch.
    """
    override = environment.get(POLICY_PATH_ENV)
    if override is not None and override != "":
        raise VmPolicyError(
            f"{POLICY_PATH_ENV} overrides are not allowed; the main checkout's "
            f"{POLICY_RELATIVE_PATH.as_posix()} file is the sole VM assignment authority"
        )
    return main_root / POLICY_RELATIVE_PATH


class PolicyFileReader:
    """Read and validate the local JSON policy file for every load."""

    def __init__(self, path: Path) -> None:
        self._path = path

    def _open_regular(self) -> int:
        parent = self._path.parent
        parent_stat = os.lstat(parent)
        if stat.S_ISLNK(parent_stat.st_mode):
            raise VmPolicyError(
                f"VM target policy directory {parent} must not be a symlink"
            )
        if not stat.S_ISDIR(parent_stat.st_mode):
            raise VmPolicyError(
                f"VM target policy parent {parent} is not a directory"
            )
        directory_fd = os.open(
            parent,
            os.O_RDONLY
            | getattr(os, "O_DIRECTORY", 0)
            | getattr(os, "O_NOFOLLOW", 0)
            | getattr(os, "O_CLOEXEC", 0),
        )
        try:
            try:
                descriptor = os.open(
                    self._path.name,
                    os.O_RDONLY
                    | getattr(os, "O_NOFOLLOW", 0)
                    | getattr(os, "O_NONBLOCK", 0)
                    | getattr(os, "O_CLOEXEC", 0),
                    dir_fd=directory_fd,
                )
            except OSError as error:
                if error.errno == errno.ELOOP:
                    raise VmPolicyError(
                        f"VM target policy path {self._path} must not be a symlink"
                    ) from error
                raise
        finally:
            os.close(directory_fd)
        try:
            info = os.fstat(descriptor)
            if not stat.S_ISREG(info.st_mode):
                raise VmPolicyError(
                    f"VM target policy path {self._path} must be a regular file"
                )
        except BaseException:
            os.close(descriptor)
            raise
        return descriptor

    def _read_text(self) -> str:
        descriptor = self._open_regular()
        chunks: list[bytes] = []
        try:
            while True:
                chunk = os.read(descriptor, 65536)
                if not chunk:
                    break
                chunks.append(chunk)
        finally:
            os.close(descriptor)
        return b"".join(chunks).decode("utf-8")

    def load(self) -> VmTargetPolicy:
        try:
            text = self._read_text()
        except VmPolicyError:
            raise
        except (OSError, UnicodeDecodeError) as error:
            raise VmPolicyError(f"cannot read VM target policy {self._path}: {error}") from error
        try:
            data = json.loads(text)
        except json.JSONDecodeError as error:
            raise VmPolicyError(f"VM target policy {self._path} is not valid JSON: {error}") from error
        return parse_policy(data)
