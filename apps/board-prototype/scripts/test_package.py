#!/usr/bin/env python3
"""State-based unit tests for the standalone board app packaging script."""

from __future__ import annotations

import contextlib
import hashlib
import importlib.util
import io
import json
import os
import pathlib
import sys
import tarfile
import tempfile
import types
import unittest
import unittest.mock
import zipfile

SCRIPT_DIR = pathlib.Path(__file__).resolve().parent
SPEC = importlib.util.spec_from_file_location("board_package", SCRIPT_DIR / "package.py")
assert SPEC is not None and SPEC.loader is not None
board_package = importlib.util.module_from_spec(SPEC)
sys.modules[SPEC.name] = board_package
SPEC.loader.exec_module(board_package)


class PackageNamingTests(unittest.TestCase):
    def test_artifact_names_are_versioned_per_runtime_identifier(self) -> None:
        # Arrange
        version = "1.2.3"

        # Act
        osx_name = board_package.artifact_filename(version, "osx-arm64")
        linux_name = board_package.artifact_filename(version, "linux-x64")
        windows_name = board_package.artifact_filename(version, "win-x64")

        # Assert
        self.assertEqual(osx_name, "oc-fleet-board-1.2.3-osx-arm64.tar.gz")
        self.assertEqual(linux_name, "oc-fleet-board-1.2.3-linux-x64.tar.gz")
        self.assertEqual(windows_name, "oc-fleet-board-1.2.3-win-x64.zip")
        self.assertEqual(board_package.artifact_format("win-x64"), "zip")
        self.assertEqual(board_package.artifact_format("osx-arm64"), "tar.gz")

    def test_manifest_and_checksum_names_are_versioned(self) -> None:
        # Arrange
        version = "2.0.0"

        # Act
        manifest_name = board_package.manifest_filename(version)
        checksums_name = board_package.checksums_filename(version)

        # Assert
        self.assertEqual(manifest_name, "oc-fleet-board-2.0.0-manifest.json")
        self.assertEqual(checksums_name, "oc-fleet-board-2.0.0-SHA256SUMS")

    def test_validate_version_accepts_release_versions(self) -> None:
        # Arrange
        valid_versions = ["0.8.23", "1.0.0", "1.0.0-rc.1", "2.0.0+build.7"]

        # Act
        validated = [board_package.validate_version(value) for value in valid_versions]

        # Assert
        self.assertEqual(validated, valid_versions)

    def test_validate_version_rejects_unsafe_versions(self) -> None:
        # Arrange
        invalid_versions = ["v0.8.23", "0.8", "1.2.3/../../escape", "", "1.2.3 beta"]

        # Act
        outcomes = []
        for value in invalid_versions:
            try:
                board_package.validate_version(value)
            except board_package.PackageError as error:
                outcomes.append((value, str(error)))
            else:
                outcomes.append((value, None))

        # Assert
        for value, message in outcomes:
            with self.subTest(version=value):
                self.assertIsNotNone(message)
                self.assertIn("invalid version", message)

    def test_parse_rids_defaults_to_all_supported_targets(self) -> None:
        # Arrange
        expected = list(board_package.DEFAULT_RIDS)

        # Act
        rids = board_package.parse_rids(None)

        # Assert
        self.assertEqual(rids, expected)

    def test_parse_rids_deduplicates(self) -> None:
        # Arrange
        value = "win-x64, linux-x64, win-x64"

        # Act
        rids = board_package.parse_rids(value)

        # Assert
        self.assertEqual(rids, ["win-x64", "linux-x64"])

    def test_parse_rids_rejects_unknown_targets(self) -> None:
        # Arrange
        value = "plan9-mips"

        # Act
        try:
            board_package.parse_rids(value)
        except board_package.PackageError as error:
            raised = error
        else:
            raised = None

        # Assert
        self.assertIsNotNone(raised)
        self.assertIn("unsupported runtime identifier", str(raised))

    def test_parse_rids_accepts_the_current_host_target(self) -> None:
        # Arrange
        expected = board_package.host_rid()

        # Act
        rids = board_package.parse_rids("host")

        # Assert
        self.assertEqual(rids, [expected])

    def test_host_rid_maps_supported_hosts(self) -> None:
        # Arrange
        cases = [
            ("Darwin", "arm64", "osx-arm64"),
            ("Darwin", "x86_64", "osx-x64"),
            ("Linux", "x86_64", "linux-x64"),
            ("Linux", "aarch64", "linux-arm64"),
            ("Windows", "AMD64", "win-x64"),
        ]

        # Act
        actual = [board_package.host_rid_for(system, machine) for system, machine, _ in cases]

        # Assert
        for (system, machine, expected), rid in zip(cases, actual):
            with self.subTest(system=system, machine=machine):
                self.assertEqual(rid, expected)

    def test_host_rid_rejects_unsupported_host_system(self) -> None:
        # Arrange
        system = "FreeBSD"
        machine = "x86_64"

        # Act
        try:
            board_package.host_rid_for(system, machine)
        except board_package.PackageError as error:
            raised = error
        else:
            raised = None

        # Assert
        self.assertIsNotNone(raised)
        self.assertIn("unsupported host platform", str(raised))

    def test_host_rid_rejects_unsupported_host_architecture(self) -> None:
        # Arrange
        system = "Linux"
        machine = "riscv64"

        # Act
        try:
            board_package.host_rid_for(system, machine)
        except board_package.PackageError as error:
            raised = error
        else:
            raised = None

        # Assert
        self.assertIsNotNone(raised)
        self.assertIn("unsupported host architecture", str(raised))


class ArchiveTests(unittest.TestCase):
    def _write_source_tree(self, root: pathlib.Path) -> None:
        (root / "BoardPrototype").write_bytes(b"#!/bin/sh\necho board\n")
        (root / "libSkiaSharp.dylib").write_bytes(b"native library")
        (root / "BoardPrototype.dll").write_bytes(b"assembly bytes")
        nested = root / "runtimes" / "deep"
        nested.mkdir(parents=True)
        (nested / "config.json").write_text('{"ok":true}\n', encoding="utf-8")

    def test_tar_gz_archive_is_deterministic_and_normalized(self) -> None:
        # Arrange
        with tempfile.TemporaryDirectory() as temp_name:
            temp = pathlib.Path(temp_name)
            source = temp / "source"
            source.mkdir()
            self._write_source_tree(source)
            (source / "BoardPrototype").chmod(0o700)
            (source / "BoardPrototype.dll").chmod(0o600)
            os.utime(source / "BoardPrototype.dll", (1, 1))
            first = temp / "first.tar.gz"
            second = temp / "second.tar.gz"

            # Act
            board_package.create_archive(
                source, first, version="1.2.3", rid="osx-arm64", source_date_epoch=1700000000
            )
            os.utime(source / "BoardPrototype.dll", (999999999, 999999999))
            (source / "BoardPrototype").chmod(0o777)
            board_package.create_archive(
                source, second, version="1.2.3", rid="osx-arm64", source_date_epoch=1700000000
            )

            # Assert
            self.assertEqual(first.read_bytes(), second.read_bytes())
            header = first.read_bytes()[:10]
            self.assertEqual(int.from_bytes(header[4:8], "little"), 0)
            with tarfile.open(first, "r:gz") as archive:
                members = {member.name: member for member in archive.getmembers()}
            prefix = "oc-fleet-board-1.2.3-osx-arm64/"
            self.assertEqual(
                sorted(members),
                [
                    prefix + "BoardPrototype",
                    prefix + "BoardPrototype.dll",
                    prefix + "libSkiaSharp.dylib",
                    prefix + "runtimes/deep/config.json",
                ],
            )
            self.assertEqual(members[prefix + "BoardPrototype"].mode, 0o755)
            self.assertEqual(members[prefix + "BoardPrototype.dll"].mode, 0o644)
            self.assertEqual(members[prefix + "runtimes/deep/config.json"].mode, 0o644)
            for member in members.values():
                self.assertEqual(member.mtime, 1700000000)
                self.assertEqual(member.uid, 0)
                self.assertEqual(member.gid, 0)
                self.assertEqual(member.uname, "")
                self.assertEqual(member.gname, "")

    def test_zip_archive_is_deterministic_and_normalized(self) -> None:
        # Arrange
        with tempfile.TemporaryDirectory() as temp_name:
            temp = pathlib.Path(temp_name)
            source = temp / "source"
            source.mkdir()
            self._write_source_tree(source)
            (source / "BoardPrototype.dll").chmod(0o600)
            os.utime(source / "BoardPrototype.dll", (1, 1))
            first = temp / "first.zip"
            second = temp / "second.zip"

            # Act
            board_package.create_archive(
                source, first, version="1.2.3", rid="win-x64", source_date_epoch=1700000000
            )
            os.utime(source / "BoardPrototype.dll", (999999999, 999999999))
            (source / "BoardPrototype.dll").chmod(0o777)
            board_package.create_archive(
                source, second, version="1.2.3", rid="win-x64", source_date_epoch=1700000000
            )

            # Assert
            self.assertEqual(first.read_bytes(), second.read_bytes())
            with zipfile.ZipFile(first) as archive:
                infos = archive.infolist()
                names = [info.filename for info in infos]
                self.assertEqual(names, sorted(names))
                self.assertTrue(all(name.startswith("oc-fleet-board-1.2.3-win-x64/") for name in names))
                self.assertTrue(all(info.date_time == (1980, 1, 1, 0, 0, 0) for info in infos))
                self.assertTrue(all(info.create_system == 3 for info in infos))
                by_name = {info.filename: info for info in infos}
            prefix = "oc-fleet-board-1.2.3-win-x64/"
            self.assertEqual((by_name[prefix + "BoardPrototype"].external_attr >> 16) & 0o777, 0o755)
            self.assertEqual((by_name[prefix + "BoardPrototype.dll"].external_attr >> 16) & 0o777, 0o644)

    def test_tar_gz_archive_extracts_contents_and_permissions(self) -> None:
        # Arrange
        with tempfile.TemporaryDirectory() as temp_name:
            temp = pathlib.Path(temp_name)
            source = temp / "source"
            source.mkdir()
            self._write_source_tree(source)
            rid = "osx-arm64"
            archive = temp / board_package.artifact_filename("1.2.3", rid)
            board_package.create_archive(
                source, archive, version="1.2.3", rid=rid, source_date_epoch=1700000000
            )
            destination = temp / "extract"

            # Act
            board_package._extract_archive(archive, destination)

            # Assert
            extracted = destination / board_package.artifact_stem("1.2.3", rid)
            self.assertEqual((extracted / "BoardPrototype.dll").read_bytes(), b"assembly bytes")
            self.assertEqual(
                (extracted / "runtimes" / "deep" / "config.json").read_text(encoding="utf-8"),
                '{"ok":true}\n',
            )
            executable = extracted / "BoardPrototype"
            self.assertTrue(executable.stat().st_mode & 0o100)
            self.assertFalse((extracted / "BoardPrototype.dll").stat().st_mode & 0o100)

    def test_zip_archive_extracts_contents_and_permissions(self) -> None:
        # Arrange
        with tempfile.TemporaryDirectory() as temp_name:
            temp = pathlib.Path(temp_name)
            source = temp / "source"
            source.mkdir()
            self._write_source_tree(source)
            rid = "win-x64"
            archive = temp / board_package.artifact_filename("1.2.3", rid)
            board_package.create_archive(
                source, archive, version="1.2.3", rid=rid, source_date_epoch=1700000000
            )
            destination = temp / "extract"

            # Act
            board_package._extract_archive(archive, destination)

            # Assert
            extracted = destination / board_package.artifact_stem("1.2.3", rid)
            self.assertEqual((extracted / "BoardPrototype.dll").read_bytes(), b"assembly bytes")
            self.assertEqual(
                (extracted / "runtimes" / "deep" / "config.json").read_text(encoding="utf-8"),
                '{"ok":true}\n',
            )
            executable = extracted / "BoardPrototype"
            self.assertTrue(executable.stat().st_mode & 0o100)
            self.assertFalse((extracted / "BoardPrototype.dll").stat().st_mode & 0o100)

    def test_safe_extract_target_keeps_members_inside_destination(self) -> None:
        # Arrange
        with tempfile.TemporaryDirectory() as temp_name:
            destination = pathlib.Path(temp_name) / "extract"
            destination.mkdir()

            # Act
            target = board_package._safe_extract_target(destination, "prefix/file.txt")

            # Assert
            self.assertEqual(target.resolve(), (destination / "prefix" / "file.txt").resolve())

    def test_safe_extract_target_rejects_path_traversal_and_absolute_paths(self) -> None:
        # Arrange
        with tempfile.TemporaryDirectory() as temp_name:
            destination = pathlib.Path(temp_name) / "extract"
            destination.mkdir()
            names = ("../escape.txt", "prefix/../../escape.txt", "/etc/passwd")

            # Act
            outcomes = []
            for name in names:
                try:
                    board_package._safe_extract_target(destination, name)
                except board_package.PackageError as error:
                    outcomes.append((name, str(error)))
                else:
                    outcomes.append((name, None))

            # Assert
            self.assertEqual(len(outcomes), len(names))
            for name, message in outcomes:
                with self.subTest(member=name):
                    self.assertIsNotNone(message)
                    self.assertIn("escapes the extraction directory", message)


class ManifestTests(unittest.TestCase):
    def _write_fake_output(self, root: pathlib.Path, version: str = "1.2.3") -> tuple[pathlib.Path, list]:
        artifacts = []
        for rid in ("win-x64", "osx-arm64"):
            archive = root / board_package.artifact_filename(version, rid)
            archive.write_bytes(f"archive bytes for {rid}".encode("utf-8"))
            artifacts.append(board_package.build_artifact_record(rid, archive))
        board_package.write_metadata(root, version, artifacts)
        return root, artifacts

    def test_write_metadata_is_deterministic(self) -> None:
        # Arrange
        with tempfile.TemporaryDirectory() as temp_name:
            root = pathlib.Path(temp_name)
            root, artifacts = self._write_fake_output(root)
            manifest_path = root / board_package.manifest_filename("1.2.3")
            checksum_path = root / board_package.checksums_filename("1.2.3")
            first_manifest = manifest_path.read_bytes()
            first_checksums = checksum_path.read_bytes()

            # Act
            board_package.write_metadata(root, "1.2.3", artifacts)

            # Assert
            self.assertEqual(manifest_path.read_bytes(), first_manifest)
            self.assertEqual(checksum_path.read_bytes(), first_checksums)

    def test_write_metadata_verifies(self) -> None:
        # Arrange
        with tempfile.TemporaryDirectory() as temp_name:
            root = pathlib.Path(temp_name)
            root, _ = self._write_fake_output(root)
            checksum_path = root / board_package.checksums_filename("1.2.3")

            # Act
            manifest = board_package.verify_output_dir(root, "1.2.3")

            # Assert
            self.assertEqual(manifest["name"], "oc-fleet-board")
            self.assertEqual(manifest["version"], "1.2.3")
            self.assertEqual([entry["rid"] for entry in manifest["artifacts"]], ["osx-arm64", "win-x64"])
            osx_entry = manifest["artifacts"][0]
            self.assertEqual(osx_entry["platform"], "macOS")
            self.assertEqual(osx_entry["architecture"], "arm64")
            self.assertEqual(osx_entry["format"], "tar.gz")
            self.assertEqual(
                osx_entry["sha256"],
                hashlib.sha256((root / osx_entry["file"]).read_bytes()).hexdigest(),
            )
            checksum_lines = checksum_path.read_text(encoding="utf-8").splitlines()
            self.assertEqual(len(checksum_lines), 2)
            self.assertTrue(all(line.split("  ")[0] == line.split("  ")[0].lower() for line in checksum_lines))

    def test_main_verify_is_headless_and_never_consults_guard(self) -> None:
        # Arrange
        with tempfile.TemporaryDirectory() as temp_name:
            root = pathlib.Path(temp_name)
            self._write_fake_output(root)
            stdout = io.StringIO()

            def forbidden(_surface: str) -> None:
                raise AssertionError("manifest verification must not launch or consult the guard")

            with unittest.mock.patch.object(
                board_package, "require_isolated_launch", forbidden
            ), contextlib.redirect_stdout(stdout):
                # Act
                exit_code = board_package.main(
                    ["--verify", "--version", "1.2.3", "--output-dir", str(root)]
                )

        # Assert
        self.assertEqual(exit_code, 0)
        self.assertIn("Package manifest verified", stdout.getvalue())

    def test_verify_rejects_tampered_archive(self) -> None:
        # Arrange
        with tempfile.TemporaryDirectory() as temp_name:
            root = pathlib.Path(temp_name)
            root, artifacts = self._write_fake_output(root)
            archive = root / artifacts[0].file
            tampered = bytearray(archive.read_bytes())
            tampered[0] ^= 0xFF
            archive.write_bytes(bytes(tampered))

            # Act
            try:
                board_package.verify_output_dir(root, "1.2.3")
            except board_package.PackageError as error:
                raised = error
            else:
                raised = None

            # Assert
            self.assertIsNotNone(raised)
            self.assertIn("SHA-256", str(raised))

    def test_verify_rejects_missing_archive(self) -> None:
        # Arrange
        with tempfile.TemporaryDirectory() as temp_name:
            root = pathlib.Path(temp_name)
            root, artifacts = self._write_fake_output(root)
            (root / artifacts[0].file).unlink()

            # Act
            try:
                board_package.verify_output_dir(root, "1.2.3")
            except board_package.PackageError as error:
                raised = error
            else:
                raised = None

            # Assert
            self.assertIsNotNone(raised)
            self.assertIn("missing", str(raised))

    def test_verify_rejects_missing_checksum_entry(self) -> None:
        # Arrange
        with tempfile.TemporaryDirectory() as temp_name:
            root = pathlib.Path(temp_name)
            root, _ = self._write_fake_output(root)
            checksum_path = root / board_package.checksums_filename("1.2.3")
            lines = checksum_path.read_text(encoding="utf-8").splitlines()
            checksum_path.write_text("\n".join(lines[:-1]) + "\n", encoding="utf-8")

            # Act
            try:
                board_package.verify_output_dir(root, "1.2.3")
            except board_package.PackageError as error:
                raised = error
            else:
                raised = None

            # Assert
            self.assertIsNotNone(raised)
            self.assertIn("does not match the manifest", str(raised))

    def test_verify_rejects_version_mismatch(self) -> None:
        # Arrange
        with tempfile.TemporaryDirectory() as temp_name:
            root = pathlib.Path(temp_name)
            root, _ = self._write_fake_output(root)

            # Act
            try:
                board_package.verify_output_dir(root, "9.9.9")
            except board_package.PackageError as error:
                raised = error
            else:
                raised = None

            # Assert
            self.assertIsNotNone(raised)
            self.assertIn("manifest", str(raised))

    def test_verify_rejects_manifest_with_wrong_artifact_name(self) -> None:
        # Arrange
        with tempfile.TemporaryDirectory() as temp_name:
            root = pathlib.Path(temp_name)
            root, _ = self._write_fake_output(root)
            manifest_path = root / board_package.manifest_filename("1.2.3")
            manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
            manifest["artifacts"][0]["file"] = "oc-fleet-board-1.2.3-evil.tar.gz"
            manifest_path.write_text(json.dumps(manifest), encoding="utf-8")

            # Act
            try:
                board_package.verify_output_dir(root, "1.2.3")
            except board_package.PackageError as error:
                raised = error
            else:
                raised = None

            # Assert
            self.assertIsNotNone(raised)
            self.assertIn("expected", str(raised))


class SmokeIsolationTests(unittest.TestCase):
    """Contract tests for the packaged smoke launch's fail-closed guard."""

    def test_require_isolated_launch_accepts_a_zero_verdict(self) -> None:
        # Arrange
        calls: list[tuple[list[str], bool]] = []

        def run(argv: list[str], *, check: bool) -> types.SimpleNamespace:
            calls.append((argv, check))
            return types.SimpleNamespace(returncode=0)

        # Act
        board_package.require_isolated_launch("packaged smoke launch", run=run)

        # Assert
        self.assertEqual(
            calls,
            [
                (
                    [
                        sys.executable,
                        str(board_package.ISOLATION_GUARD_PATH),
                        "--surface",
                        "packaged smoke launch",
                    ],
                    False,
                )
            ],
        )

    def test_require_isolated_launch_rejects_a_nonzero_verdict(self) -> None:
        # Arrange
        def run(argv: list[str], *, check: bool) -> types.SimpleNamespace:
            return types.SimpleNamespace(returncode=3)

        # Act
        try:
            board_package.require_isolated_launch("packaged smoke launch", run=run)
        except board_package.PackageError as error:
            raised = error
        else:
            raised = None

        # Assert
        self.assertIsNotNone(raised)
        self.assertIn("requires the disposable VM runner", str(raised))

    def test_smoke_launch_checks_isolation_before_reading_the_package(self) -> None:
        # Arrange
        surfaces: list[str] = []

        def reject(surface: str) -> None:
            surfaces.append(surface)
            raise board_package.PackageError("isolation required")

        # Act
        try:
            board_package.smoke_launch(
                pathlib.Path("/nonexistent-board-package"),
                "1.2.3",
                require_isolation=reject,
            )
        except board_package.PackageError as error:
            raised = error
        else:
            raised = None

        # Assert
        self.assertIsNotNone(raised)
        self.assertEqual(surfaces, ["packaged smoke launch"])


    def test_main_refuses_a_smoke_launch_before_packaging(self) -> None:
        # Arrange
        stderr = io.StringIO()

        def refuse(surface: str) -> None:
            raise board_package.PackageError(
                f"{surface} requires the disposable VM runner"
            )

        with tempfile.TemporaryDirectory() as temp:
            output_dir = pathlib.Path(temp, "packages")
            with unittest.mock.patch.object(
                board_package, "require_isolated_launch", refuse
            ), contextlib.redirect_stderr(stderr):
                # Act
                exit_code = board_package.main(
                    ["--smoke", "--version", "1.2.3", "--output-dir", str(output_dir)]
                )

            # Assert
            self.assertEqual(exit_code, 1)
            self.assertIn(
                "packaged smoke launch requires the disposable VM runner",
                stderr.getvalue(),
            )
            self.assertFalse(output_dir.exists())


class CommitMetadataTests(unittest.TestCase):
    def _create_repo(self, root: pathlib.Path) -> tuple[pathlib.Path, str]:
        board_package.run_checked(["git", "init", "-q", str(root)])
        board_package.run_checked(["git", "-C", str(root), "config", "user.name", "Test Author"])
        board_package.run_checked(["git", "-C", str(root), "config", "user.email", "test@example.invalid"])
        (root / "file.txt").write_text("first\n", encoding="utf-8")
        board_package.run_checked(["git", "-C", str(root), "add", "file.txt"])
        board_package.run_checked(
            ["git", "-C", str(root), "-c", "commit.gpgsign=false", "commit", "-q", "-m", "initial"]
        )
        head = board_package.run_checked(["git", "-C", str(root), "rev-parse", "HEAD"]).strip()
        return root, head

    def test_git_commit_returns_head_for_clean_worktree(self) -> None:
        # Arrange
        with tempfile.TemporaryDirectory() as temp_name:
            repo, head = self._create_repo(pathlib.Path(temp_name))

            # Act
            commit = board_package.git_commit(repo)

            # Assert
            self.assertEqual(commit, head)

    def test_git_commit_marks_uncommitted_tracked_changes(self) -> None:
        # Arrange
        with tempfile.TemporaryDirectory() as temp_name:
            repo, head = self._create_repo(pathlib.Path(temp_name))
            (repo / "file.txt").write_text("changed\n", encoding="utf-8")

            # Act
            commit = board_package.git_commit(repo)

            # Assert
            self.assertEqual(commit, f"{head}-dirty")

    def test_git_commit_ignores_untracked_files(self) -> None:
        # Arrange
        with tempfile.TemporaryDirectory() as temp_name:
            repo, head = self._create_repo(pathlib.Path(temp_name))
            (repo / "scratch.txt").write_text("untracked\n", encoding="utf-8")

            # Act
            commit = board_package.git_commit(repo)

            # Assert
            self.assertEqual(commit, head)


if __name__ == "__main__":
    unittest.main()
