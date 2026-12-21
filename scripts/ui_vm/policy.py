"""Local selected-VM target policy for the isolated UI-test VM runner.

The policy is user-specific and lives only in gitignored local configuration.
Tracked code and documentation use placeholders; runtime reads the local file
from the main project checkout even when the runner is launched from a linked
worktree.
"""

from __future__ import annotations

import json

from dataclasses import dataclass
from pathlib import Path
from typing import Mapping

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
    selected = data["selected"]
    if not isinstance(selected, str) or not selected.strip():
        raise VmPolicyError("VM target policy selected must be a non-empty string")
    allowed = data["allowed"]
    if not isinstance(allowed, list) or len(allowed) != ASSIGNED_VM_COUNT:
        raise VmPolicyError(
            f"VM target policy allowed must list exactly {ASSIGNED_VM_COUNT} assigned VMs"
        )
    if any(not isinstance(name, str) or not name.strip() for name in allowed):
        raise VmPolicyError("VM target policy allowed entries must be non-empty strings")
    if len(set(allowed)) != ASSIGNED_VM_COUNT:
        raise VmPolicyError("VM target policy allowed VM names must be distinct")
    if selected not in allowed:
        raise VmPolicyError("VM target policy selected VM must be one of the allowed VMs")
    return VmTargetPolicy(driver=driver, selected=selected, allowed=tuple(allowed))


def _git_file_path(marker: Path) -> Path:
    try:
        contents = marker.read_text(encoding="utf-8")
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


def main_checkout_root(start: Path) -> Path:
    """Resolve the main checkout root from a checkout or linked worktree."""
    resolved = start.resolve()
    for candidate in (resolved, *resolved.parents):
        marker = candidate / ".git"
        if marker.is_dir():
            return candidate
        if marker.is_file():
            gitdir = _git_file_path(marker)
            common_file = gitdir / "commondir"
            if not common_file.is_file():
                raise VmPolicyError(
                    f"cannot resolve the main checkout from linked git directory {gitdir}"
                )
            try:
                raw = common_file.read_text(encoding="utf-8").strip()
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
    """Resolve the local policy path in the main checkout or documented override.

    ``OC_FLEET_VM_TARGETS`` selects an alternate local file path; policy
    validation is never bypassed for the override.
    """
    override = environment.get(POLICY_PATH_ENV, "").strip()
    if not override:
        return (main_root / POLICY_RELATIVE_PATH).resolve()
    candidate = Path(override).expanduser()
    if not candidate.is_absolute():
        candidate = main_root / candidate
    return candidate.resolve()


class PolicyFileReader:
    """Read and validate the local JSON policy file for every load."""

    def __init__(self, path: Path) -> None:
        self._path = path

    def load(self) -> VmTargetPolicy:
        try:
            text = self._path.read_text(encoding="utf-8")
        except (OSError, UnicodeDecodeError) as error:
            raise VmPolicyError(f"cannot read VM target policy {self._path}: {error}") from error
        try:
            data = json.loads(text)
        except json.JSONDecodeError as error:
            raise VmPolicyError(f"VM target policy {self._path} is not valid JSON: {error}") from error
        return parse_policy(data)
