#!/usr/bin/env python3
"""Package reproducible standalone releases of the Fleet board desktop app.

The script publishes the Avalonia host from locked dependencies for macOS,
Linux, and Windows runtime identifiers, normalizes archive metadata so repeated
builds produce identical artifacts, writes a versioned manifest with SHA-256
digests, and verifies the result. It can also smoke-launch the packaged
artifact for the current host platform inside the disposable VM runner; a host
smoke launch is refused by the shared isolation guard.
"""

from __future__ import annotations

import argparse
import dataclasses
import datetime
import gzip
import hashlib
import json
import os
import pathlib
import platform
import re
import subprocess
import sys
import tarfile
import tempfile
import time
import zipfile
from typing import Callable

APP_NAME = "oc-fleet-board"
DEFAULT_RIDS = ("osx-arm64", "osx-x64", "linux-arm64", "linux-x64", "win-x64")
PLATFORMS = {
    "osx-arm64": ("macOS", "arm64"),
    "osx-x64": ("macOS", "x64"),
    "linux-arm64": ("Linux", "arm64"),
    "linux-x64": ("Linux", "x64"),
    "win-x64": ("Windows", "x64"),
}
VERSION_PATTERN = re.compile(r"^[0-9]+\.[0-9]+\.[0-9]+(?:[-+][0-9A-Za-z][0-9A-Za-z.-]*)?$")
EXECUTABLE_NAMES = frozenset({"BoardPrototype", "BoardPrototype.exe", "createdump", "createdump.exe"})

SCRIPT_DIR = pathlib.Path(__file__).resolve().parent
APP_DIR = SCRIPT_DIR.parent
REPO_ROOT = APP_DIR.parent.parent
PROJECT_PATH = APP_DIR / "BoardPrototype.Avalonia" / "BoardPrototype.Avalonia.csproj"
SOLUTION_PATH = APP_DIR / "BoardPrototype.slnx"
FIXTURE_PROJECT_PATH = APP_DIR / "BoardPrototype.Fixture" / "BoardPrototype.Fixture.csproj"
PLUGIN_VERSION_PATH = REPO_ROOT / "plugin" / "package.json"
DEFAULT_OUTPUT_DIR = REPO_ROOT / "artifacts" / "board-app"
ISOLATION_GUARD_PATH = SCRIPT_DIR / "isolation_guard.py"


class PackageError(RuntimeError):
    """Raised when packaging, verification, or smoke launch fails."""


@dataclasses.dataclass(frozen=True)
class Artifact:
    rid: str
    platform: str
    architecture: str
    format: str
    file: str
    size_bytes: int
    sha256: str

    def to_json(self) -> dict:
        return {
            "rid": self.rid,
            "platform": self.platform,
            "architecture": self.architecture,
            "format": self.format,
            "file": self.file,
            "sizeBytes": self.size_bytes,
            "sha256": self.sha256,
        }


def validate_version(value: str) -> str:
    if not isinstance(value, str) or not VERSION_PATTERN.match(value):
        raise PackageError(
            f"invalid version {value!r}; expected a numeric dot-separated version such as 0.8.23"
        )
    return value


def read_default_version() -> str:
    try:
        data = json.loads(PLUGIN_VERSION_PATH.read_text(encoding="utf-8"))
    except (OSError, json.JSONDecodeError) as error:
        raise PackageError(f"cannot read version from {PLUGIN_VERSION_PATH}: {error}") from error
    version = data.get("version") if isinstance(data, dict) else None
    if not isinstance(version, str):
        raise PackageError(f"{PLUGIN_VERSION_PATH} does not contain a string version")
    return validate_version(version)


def parse_rids(value: str | None) -> list[str]:
    if value is None:
        return list(DEFAULT_RIDS)
    rids: list[str] = []
    for raw in value.split(","):
        rid = raw.strip()
        if not rid:
            continue
        if rid == "host":
            rid = host_rid()
        if rid not in PLATFORMS:
            supported = ", ".join(sorted(PLATFORMS))
            raise PackageError(f"unsupported runtime identifier {rid!r}; supported: {supported}")
        if rid not in rids:
            rids.append(rid)
    if not rids:
        raise PackageError("at least one runtime identifier is required")
    return rids


def artifact_stem(version: str, rid: str) -> str:
    return f"{APP_NAME}-{version}-{rid}"


def artifact_filename(version: str, rid: str) -> str:
    extension = ".zip" if rid.startswith("win-") else ".tar.gz"
    return artifact_stem(version, rid) + extension


def artifact_format(rid: str) -> str:
    return "zip" if rid.startswith("win-") else "tar.gz"


def manifest_filename(version: str) -> str:
    return f"{APP_NAME}-{version}-manifest.json"


def checksums_filename(version: str) -> str:
    return f"{APP_NAME}-{version}-SHA256SUMS"


def host_rid_for(system: str, machine: str) -> str:
    system_name = system.lower()
    normalized_machine = machine.lower()
    if system_name == "darwin":
        prefix = "osx"
    elif system_name == "linux":
        prefix = "linux"
    elif system_name == "windows":
        prefix = "win"
    else:
        raise PackageError(f"unsupported host platform for packaged smoke launch: {system} {machine}")
    if normalized_machine in {"arm64", "aarch64"}:
        architecture = "arm64"
    elif normalized_machine in {"x86_64", "amd64"}:
        architecture = "x64"
    else:
        raise PackageError(f"unsupported host architecture for packaged smoke launch: {machine}")
    rid = f"{prefix}-{architecture}"
    if rid not in PLATFORMS:
        raise PackageError(f"no packaged smoke launch target for host runtime identifier {rid}")
    return rid


def host_rid() -> str:
    return host_rid_for(platform.system(), platform.machine())


def resolve_source_date_epoch(explicit: int | None) -> int:
    if explicit is not None:
        if explicit < 0:
            raise PackageError("source date epoch must be non-negative")
        return explicit
    environment = os.environ.get("SOURCE_DATE_EPOCH")
    if environment:
        try:
            epoch = int(environment)
        except ValueError as error:
            raise PackageError(f"SOURCE_DATE_EPOCH is not an integer: {environment!r}") from error
        if epoch < 0:
            raise PackageError("SOURCE_DATE_EPOCH must be non-negative")
        return epoch
    try:
        output = subprocess.run(
            ["git", "-C", str(REPO_ROOT), "log", "-1", "--format=%ct", "HEAD"],
            check=True,
            capture_output=True,
            text=True,
        ).stdout.strip()
        return max(int(output), 0)
    except (OSError, subprocess.CalledProcessError, ValueError):
        return 0


def git_commit(repo_root: pathlib.Path = REPO_ROOT) -> str | None:
    try:
        commit = subprocess.run(
            ["git", "-C", str(repo_root), "rev-parse", "HEAD"],
            check=True,
            capture_output=True,
            text=True,
        ).stdout.strip()
        status = subprocess.run(
            ["git", "-C", str(repo_root), "status", "--porcelain", "--untracked-files=no"],
            check=True,
            capture_output=True,
            text=True,
        ).stdout.strip()
    except (OSError, subprocess.CalledProcessError):
        return None
    if not commit:
        return None
    if status:
        return f"{commit}-dirty"
    return commit


def normalized_mode(relative_path: pathlib.Path) -> int:
    name = relative_path.name
    if name in EXECUTABLE_NAMES or name.endswith((".dylib", ".exe")) or name.endswith(".so") or ".so." in name:
        return 0o755
    return 0o644


def _archive_files(source_dir: pathlib.Path) -> list[pathlib.Path]:
    return sorted((path for path in source_dir.rglob("*") if path.is_file()), key=lambda path: path.as_posix())


def create_archive(
    source_dir: pathlib.Path,
    destination: pathlib.Path,
    *,
    version: str,
    rid: str,
    source_date_epoch: int,
) -> None:
    stem = artifact_stem(version, rid)
    files = _archive_files(source_dir)
    if not files:
        raise PackageError(f"publish output is empty: {source_dir}")
    destination.parent.mkdir(parents=True, exist_ok=True)
    if rid.startswith("win-"):
        _create_zip(source_dir, destination, stem, files)
    else:
        _create_tar_gz(source_dir, destination, stem, files, source_date_epoch)


def _create_tar_gz(
    source_dir: pathlib.Path,
    destination: pathlib.Path,
    stem: str,
    files: list[pathlib.Path],
    source_date_epoch: int,
) -> None:
    with destination.open("wb") as raw:
        with gzip.GzipFile(filename="", mode="wb", fileobj=raw, mtime=0) as compressed:
            with tarfile.open(fileobj=compressed, mode="w", format=tarfile.GNU_FORMAT) as archive:
                for path in files:
                    relative = path.relative_to(source_dir)
                    info = tarfile.TarInfo(name=f"{stem}/{relative.as_posix()}")
                    info.size = path.stat().st_size
                    info.mtime = source_date_epoch
                    info.mode = normalized_mode(relative)
                    info.uid = 0
                    info.gid = 0
                    info.uname = ""
                    info.gname = ""
                    with path.open("rb") as handle:
                        archive.addfile(info, handle)


def _create_zip(
    source_dir: pathlib.Path,
    destination: pathlib.Path,
    stem: str,
    files: list[pathlib.Path],
) -> None:
    with zipfile.ZipFile(destination, "w", compression=zipfile.ZIP_DEFLATED) as archive:
        for path in files:
            relative = path.relative_to(source_dir)
            info = zipfile.ZipInfo(filename=f"{stem}/{relative.as_posix()}", date_time=(1980, 1, 1, 0, 0, 0))
            info.compress_type = zipfile.ZIP_DEFLATED
            info.create_system = 3
            info.external_attr = (0o100000 | normalized_mode(relative)) << 16
            archive.writestr(info, path.read_bytes(), compress_type=zipfile.ZIP_DEFLATED, compresslevel=9)


def build_artifact_record(rid: str, archive_path: pathlib.Path) -> Artifact:
    platform_name, architecture = PLATFORMS[rid]
    data = archive_path.read_bytes()
    return Artifact(
        rid=rid,
        platform=platform_name,
        architecture=architecture,
        format=artifact_format(rid),
        file=archive_path.name,
        size_bytes=len(data),
        sha256=hashlib.sha256(data).hexdigest(),
    )


def write_metadata(
    output_dir: pathlib.Path,
    version: str,
    artifacts: list[Artifact],
) -> tuple[pathlib.Path, pathlib.Path]:
    ordered = sorted(artifacts, key=lambda artifact: artifact.rid)
    manifest = {
        "schemaVersion": 1,
        "name": APP_NAME,
        "version": version,
        "configuration": "Release",
        "selfContained": True,
        "artifacts": [artifact.to_json() for artifact in ordered],
    }
    commit = git_commit()
    if commit is not None:
        manifest["commit"] = commit
    manifest_path = output_dir / manifest_filename(version)
    manifest_path.write_text(json.dumps(manifest, indent=2, sort_keys=True) + "\n", encoding="utf-8")

    checksum_lines = [
        f"{artifact.sha256}  {artifact.file}"
        for artifact in sorted(ordered, key=lambda artifact: artifact.file)
    ]
    checksum_path = output_dir / checksums_filename(version)
    checksum_path.write_text("\n".join(checksum_lines) + "\n", encoding="utf-8")
    return manifest_path, checksum_path


def _parse_manifest(path: pathlib.Path, version: str) -> tuple[dict, list[Artifact]]:
    try:
        manifest = json.loads(path.read_text(encoding="utf-8"))
    except (OSError, json.JSONDecodeError) as error:
        raise PackageError(f"cannot read package manifest {path}: {error}") from error
    if not isinstance(manifest, dict):
        raise PackageError(f"package manifest {path} must contain a JSON object")
    if manifest.get("name") != APP_NAME:
        raise PackageError(f"package manifest {path} has unexpected name {manifest.get('name')!r}")
    if manifest.get("version") != version:
        raise PackageError(
            f"package manifest {path} version {manifest.get('version')!r} does not match {version!r}"
        )
    entries = manifest.get("artifacts")
    if not isinstance(entries, list) or not entries:
        raise PackageError(f"package manifest {path} does not list any artifacts")
    artifacts: list[Artifact] = []
    seen_rids: set[str] = set()
    for entry in entries:
        if not isinstance(entry, dict):
            raise PackageError(f"package manifest {path} contains a non-object artifact entry")
        rid = entry.get("rid")
        if rid not in PLATFORMS:
            raise PackageError(f"package manifest {path} contains unsupported runtime identifier {rid!r}")
        if rid in seen_rids:
            raise PackageError(f"package manifest {path} repeats runtime identifier {rid}")
        seen_rids.add(rid)
        file_name = entry.get("file")
        expected_file = artifact_filename(version, rid)
        if file_name != expected_file:
            raise PackageError(
                f"package manifest {path} entry for {rid} names {file_name!r}; expected {expected_file!r}"
            )
        platform_name, architecture = PLATFORMS[rid]
        if entry.get("platform") != platform_name or entry.get("architecture") != architecture:
            raise PackageError(f"package manifest {path} entry for {rid} has inconsistent platform metadata")
        if entry.get("format") != artifact_format(rid):
            raise PackageError(f"package manifest {path} entry for {rid} has inconsistent format metadata")
        size = entry.get("sizeBytes")
        digest = entry.get("sha256")
        if isinstance(size, bool) or not isinstance(size, int) or size <= 0:
            raise PackageError(f"package manifest {path} entry for {rid} has invalid sizeBytes")
        if not isinstance(digest, str) or not re.fullmatch(r"[0-9a-f]{64}", digest):
            raise PackageError(f"package manifest {path} entry for {rid} has invalid sha256")
        artifacts.append(
            Artifact(
                rid=rid,
                platform=platform_name,
                architecture=architecture,
                format=artifact_format(rid),
                file=expected_file,
                size_bytes=size,
                sha256=digest,
            )
        )
    return manifest, artifacts


def _parse_checksums(path: pathlib.Path) -> dict[str, str]:
    try:
        lines = path.read_text(encoding="utf-8").splitlines()
    except OSError as error:
        raise PackageError(f"cannot read checksum file {path}: {error}") from error
    checksums: dict[str, str] = {}
    for line in lines:
        if not line.strip():
            continue
        match = re.fullmatch(r"([0-9a-f]{64})  ([^\s/]+)", line)
        if match is None:
            raise PackageError(f"checksum file {path} has unexpected line {line!r}")
        digest, file_name = match.groups()
        if file_name in checksums:
            raise PackageError(f"checksum file {path} repeats {file_name}")
        checksums[file_name] = digest
    if not checksums:
        raise PackageError(f"checksum file {path} is empty")
    return checksums


def verify_output_dir(output_dir: pathlib.Path, version: str) -> dict:
    manifest_path = output_dir / manifest_filename(version)
    checksum_path = output_dir / checksums_filename(version)
    manifest, artifacts = _parse_manifest(manifest_path, version)
    checksums = _parse_checksums(checksum_path)
    expected_names = {artifact.file for artifact in artifacts}
    if set(checksums) != expected_names:
        missing = sorted(expected_names - set(checksums))
        extra = sorted(set(checksums) - expected_names)
        raise PackageError(
            f"checksum file {checksum_path} does not match the manifest (missing: {missing}, extra: {extra})"
        )
    for artifact in artifacts:
        archive_path = output_dir / artifact.file
        if not archive_path.is_file():
            raise PackageError(f"packaged artifact is missing: {archive_path}")
        data = archive_path.read_bytes()
        if len(data) != artifact.size_bytes:
            raise PackageError(
                f"packaged artifact {artifact.file} has size {len(data)}; expected {artifact.size_bytes}"
            )
        digest = hashlib.sha256(data).hexdigest()
        if digest != artifact.sha256:
            raise PackageError(f"packaged artifact {artifact.file} SHA-256 does not match the manifest")
        if checksums[artifact.file] != artifact.sha256:
            raise PackageError(f"packaged artifact {artifact.file} SHA-256 does not match the checksum file")
    return manifest


def run_checked(arguments: list[str], *, cwd: pathlib.Path | None = None) -> str:
    try:
        result = subprocess.run(
            arguments,
            cwd=cwd,
            stdout=subprocess.PIPE,
            stderr=subprocess.STDOUT,
            text=True,
        )
    except OSError as error:
        raise PackageError(f"cannot run {arguments[0]}: {error}") from error
    if result.returncode != 0:
        sys.stderr.write(result.stdout)
        raise PackageError(f"command failed with exit code {result.returncode}: {' '.join(arguments)}")
    return result.stdout


def publish_artifact(rid: str, output_dir: pathlib.Path, version: str, epoch: int, work_dir: pathlib.Path) -> Artifact:
    staging_dir = work_dir / rid
    print(f"Publishing {APP_NAME} {version} for {rid} (Release, self-contained)")
    run_checked(
        [
            "dotnet",
            "publish",
            str(PROJECT_PATH),
            "-c",
            "Release",
            "-r",
            rid,
            "--self-contained",
            "true",
            "-o",
            str(staging_dir),
            "--nologo",
            "-p:ContinuousIntegrationBuild=true",
            "-p:Deterministic=true",
            "-p:NuGetLockFilePath=obj/packages.lock.json",
        ]
    )
    executable_name = "BoardPrototype.exe" if rid.startswith("win-") else "BoardPrototype"
    if not (staging_dir / executable_name).is_file():
        raise PackageError(f"publish output for {rid} does not contain {executable_name}")
    destination = output_dir / artifact_filename(version, rid)
    create_archive(staging_dir, destination, version=version, rid=rid, source_date_epoch=epoch)
    return build_artifact_record(rid, destination)


def build_packages(
    version: str,
    rids: list[str],
    output_dir: pathlib.Path,
    source_date_epoch: int,
) -> list[Artifact]:
    output_dir.mkdir(parents=True, exist_ok=True)
    print("Restoring locked dependencies")
    run_checked(["dotnet", "restore", str(SOLUTION_PATH), "--locked-mode", "--nologo"])
    artifacts: list[Artifact] = []
    with tempfile.TemporaryDirectory(prefix="oc-fleet-board-package-") as temp_name:
        work_dir = pathlib.Path(temp_name)
        for rid in rids:
            artifacts.append(publish_artifact(rid, output_dir, version, source_date_epoch, work_dir))
    write_metadata(output_dir, version, artifacts)
    return artifacts


def _extract_archive(archive_path: pathlib.Path, destination: pathlib.Path) -> None:
    destination.mkdir(parents=True, exist_ok=True)
    if archive_path.suffix == ".zip":
        with zipfile.ZipFile(archive_path) as archive:
            for member in archive.infolist():
                target = _safe_extract_target(destination, member.filename)
                if member.is_dir():
                    target.mkdir(parents=True, exist_ok=True)
                    continue
                target.parent.mkdir(parents=True, exist_ok=True)
                target.write_bytes(archive.read(member))
                mode = (member.external_attr >> 16) & 0o777
                if mode:
                    target.chmod(mode)
        return
    with tarfile.open(archive_path, "r:gz") as archive:
        for member in archive.getmembers():
            target = _safe_extract_target(destination, member.name)
            if member.isdir():
                target.mkdir(parents=True, exist_ok=True)
                continue
            if not member.isfile():
                raise PackageError(f"unexpected archive member type for {member.name}")
            source = archive.extractfile(member)
            if source is None:
                raise PackageError(f"cannot read archive member {member.name}")
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_bytes(source.read())
            target.chmod(member.mode & 0o777)


def _safe_extract_target(destination: pathlib.Path, member_name: str) -> pathlib.Path:
    relative = pathlib.PurePosixPath(member_name)
    if relative.is_absolute() or ".." in relative.parts:
        raise PackageError(f"archive member escapes the extraction directory: {member_name!r}")
    target = (destination / pathlib.Path(*relative.parts)).resolve()
    root = destination.resolve()
    if target != root and root not in target.parents:
        raise PackageError(f"archive member escapes the extraction directory: {member_name!r}")
    return target


def _wait_for_ready(ready_path: pathlib.Path, process: subprocess.Popen, timeout: float = 15.0) -> dict:
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        if ready_path.exists() and ready_path.stat().st_size > 0:
            try:
                return json.loads(ready_path.read_text(encoding="utf-8"))
            except json.JSONDecodeError:
                pass
        if process.poll() is not None:
            break
        time.sleep(0.05)
    if process.poll() is None:
        process.kill()
        process.wait(timeout=15)
    stderr = process.stderr.read() if process.stderr else ""
    raise PackageError(f"packaged app did not signal ready within {timeout:.0f} seconds: {stderr}")


def require_isolated_launch(
    surface: str,
    *,
    run: Callable[..., subprocess.CompletedProcess] = subprocess.run,
) -> None:
    """Refuse a real UI launch unless the shared isolation guard accepts this runtime.

    The packaged smoke launch starts the native board window, so it must run
    inside the disposable VM runner like the launch check and measurement
    paths. The guard is a separate process because packaging is also a
    standalone script; a nonzero verdict becomes a packaging error.
    """
    result = run(
        [sys.executable, str(ISOLATION_GUARD_PATH), "--surface", surface],
        check=False,
    )
    if result.returncode != 0:
        raise PackageError(
            f"{surface} requires the disposable VM runner; run it through "
            "python3 scripts/run_ui_tests_vm.py --suite board (see docs/TESTING.md)"
        )


def smoke_launch(
    output_dir: pathlib.Path,
    version: str,
    require_isolation: Callable[[str], None] = require_isolated_launch,
) -> None:
    require_isolation("packaged smoke launch")
    rid = host_rid()
    manifest = verify_output_dir(output_dir, version)
    entry = next((item for item in manifest["artifacts"] if item["rid"] == rid), None)
    if entry is None:
        raise PackageError(
            f"packaged smoke launch requires the host artifact for {rid}; describe available runtime identifiers with --rids"
        )
    archive_path = output_dir / entry["file"]
    with tempfile.TemporaryDirectory(prefix="oc-fleet-board-smoke-") as temp_name:
        temp_dir = pathlib.Path(temp_name)
        extract_dir = temp_dir / "extract"
        _extract_archive(archive_path, extract_dir)
        app_dir = extract_dir / artifact_stem(version, rid)
        executable_name = "BoardPrototype.exe" if rid.startswith("win-") else "BoardPrototype"
        executable = app_dir / executable_name
        if not executable.is_file():
            raise PackageError(f"packaged artifact does not contain {executable_name}")

        print("Restoring locked fixture dependencies")
        run_checked(["dotnet", "restore", str(FIXTURE_PROJECT_PATH), "--locked-mode", "--nologo"])
        print("Building demo fixture")
        run_checked(
            [
                "dotnet",
                "build",
                str(FIXTURE_PROJECT_PATH),
                "-c",
                "Release",
                "--no-restore",
                "--nologo",
            ]
        )
        fixture_dll = APP_DIR / "BoardPrototype.Fixture" / "bin" / "Release" / "net11.0" / "BoardFixture.dll"
        if not fixture_dll.is_file():
            raise PackageError(f"fixture build did not produce {fixture_dll}")
        root = temp_dir / "oc-fleet-demo"
        root.mkdir()
        run_checked(["dotnet", str(fixture_dll), "--root", str(root)])

        ready_path = temp_dir / "ready.json"
        screenshot_path = temp_dir / "screenshot.png"
        print(f"Smoke-launching packaged {APP_NAME} {version} ({rid})")
        try:
            process = subprocess.Popen(
                [
                    str(executable),
                    "--root",
                    str(root),
                    "--ready-file",
                    str(ready_path),
                    "--screenshot",
                    str(screenshot_path),
                    "--exit-after-ms",
                    "900",
                ],
                cwd=app_dir,
                stdout=subprocess.DEVNULL,
                stderr=subprocess.PIPE,
                text=True,
            )
        except OSError as error:
            raise PackageError(f"cannot launch packaged app {executable}: {error}") from error
        payload = _wait_for_ready(ready_path, process)
        try:
            status = process.wait(timeout=20)
        except subprocess.TimeoutExpired as error:
            process.kill()
            process.wait(timeout=15)
            raise PackageError("packaged app did not exit within the bounded interval") from error
        if status != 0:
            stderr = process.stderr.read() if process.stderr else ""
            raise PackageError(f"packaged app exited with status {status}: {stderr}")
        expected = {
            "board": "oc-fleet-demo",
            "columns": 6,
            "cards": 10,
            "filter": None,
            "detail": None,
            "sync": True,
            "error": None,
        }
        for key, value in expected.items():
            if payload.get(key) != value:
                raise PackageError(f"packaged ready signal has {key}={payload.get(key)!r}; expected {value!r}")
        process_id = payload.get("pid")
        if isinstance(process_id, bool) or not isinstance(process_id, int) or process_id <= 0:
            raise PackageError(f"packaged ready signal has invalid pid: {process_id!r}")
        ready_at = payload.get("readyAt")
        try:
            datetime.datetime.fromisoformat(ready_at.replace("Z", "+00:00"))
        except (AttributeError, TypeError, ValueError) as error:
            raise PackageError(f"packaged ready signal has invalid readyAt: {ready_at!r}") from error
        if not screenshot_path.is_file() or screenshot_path.stat().st_size < 1024:
            raise PackageError("packaged app did not write a screenshot")
        if not screenshot_path.read_bytes().startswith(b"\x89PNG\r\n\x1a\n"):
            raise PackageError("packaged app screenshot is not a PNG file")
        print(
            f"Packaged smoke launch passed: {payload['columns']} columns, {payload['cards']} cards, "
            f"{screenshot_path.stat().st_size} byte PNG screenshot"
        )


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--version", help="release version; defaults to plugin/package.json")
    parser.add_argument(
        "--rids",
        default=None,
        help=f"comma-separated runtime identifiers; defaults to all of {', '.join(DEFAULT_RIDS)}",
    )
    parser.add_argument(
        "--output-dir",
        default=str(DEFAULT_OUTPUT_DIR),
        help="directory for archives, manifest, and checksums; defaults to artifacts/board-app under the repository root",
    )
    parser.add_argument(
        "--source-date-epoch",
        type=int,
        default=None,
        help="timestamp applied to archive entries; defaults to SOURCE_DATE_EPOCH or the HEAD commit time",
    )
    parser.add_argument(
        "--verify",
        action="store_true",
        help="verify existing archives against the manifest and checksum file instead of building",
    )
    parser.add_argument(
        "--smoke",
        action="store_true",
        help="extract and smoke-launch the packaged artifact for the current host platform",
    )
    args = parser.parse_args(argv)

    try:
        if args.smoke:
            require_isolated_launch("packaged smoke launch")
        version = validate_version(args.version) if args.version is not None else read_default_version()
        output_dir = pathlib.Path(args.output_dir)
        if args.verify:
            manifest = verify_output_dir(output_dir, version)
            print(f"Package manifest verified: {len(manifest['artifacts'])} artifact(s) in {output_dir}")
            if args.smoke:
                smoke_launch(output_dir, version)
            return 0
        rids = parse_rids(args.rids)
        epoch = resolve_source_date_epoch(args.source_date_epoch)
        artifacts = build_packages(version, rids, output_dir, epoch)
        manifest = verify_output_dir(output_dir, version)
        for artifact in sorted(artifacts, key=lambda item: item.rid):
            print(f"  {artifact.file}  {artifact.sha256}  ({artifact.size_bytes} bytes)")
        print(f"Package manifest verified: {len(manifest['artifacts'])} artifact(s) in {output_dir}")
        if args.smoke:
            smoke_launch(output_dir, version)
        return 0
    except PackageError as error:
        print(f"package: {error}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main())
