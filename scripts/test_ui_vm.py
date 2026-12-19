"""Tests for the isolated UI-test VM runner.

The suite mixes the four boundary kinds required by the project testing
doctrine:

- state-based unit tests for archives, guest command construction, runner
  orchestration, and CLI configuration;
- collaboration tests for the Parallels and QEMU adapters against the owned
  host command port;
- a contract suite shared by the in-memory driver and both production driver
  adapters;
- true external-boundary integration tests for the subprocess command adapter.

No test provisions or boots a real VM. The adapters' integration check can be
run explicitly with ``OC_FLEET_VM_INTEGRATION=1`` on a host that has a
provisioned base image; otherwise it is reported as skipped so the offline
suite stays deterministic.
"""

from __future__ import annotations

import io
import os
import runpy
import shutil
import sys
import tarfile
import tempfile
import unittest
from unittest import mock
from contextlib import redirect_stderr, redirect_stdout
from dataclasses import dataclass, field
from pathlib import Path
from typing import Callable, Mapping, Sequence

sys.path.insert(0, str(Path(__file__).resolve().parent))

from ui_vm.archive import extract_tar, tar_directory
from ui_vm.cli import build_config, build_drivers, build_parser, default_qemu_binary, main, select_driver
from ui_vm.commands import SubprocessCommandRunner, _as_bytes
from ui_vm.guest import guest_command, guest_shell_command
from ui_vm.model import (
    CommandFailure,
    CommandResult,
    DriverStatus,
    DriverUnavailableError,
    Suite,
    UiVmConfig,
    UiVmError,
)
from ui_vm.parallels import ParallelsDriver
from ui_vm.qemu import QemuDriver
from ui_vm.runner import COPY_EXCLUDES, guest_ui_env, UiVmRunner


@dataclass
class CommandCall:
    argv: tuple[str, ...]
    stdin: bytes | None
    timeout: float | None
    env: Mapping[str, str] | None


@dataclass
class ScriptRule:
    prefix: tuple[str, ...]
    result: CommandResult
    error: Exception | None = None


class ScriptedCommandRunner:
    """Collaboration-test double for the owned host command port."""

    def __init__(self) -> None:
        self.calls: list[CommandCall] = []
        self._rules: list[ScriptRule] = []

    def when(
        self,
        prefix: Sequence[str],
        *,
        returncode: int = 0,
        stdout: str | bytes = b"",
        stderr: str | bytes = b"",
        error: Exception | None = None,
    ) -> "ScriptedCommandRunner":
        payload = stdout.encode() if isinstance(stdout, str) else stdout
        failure = stderr.encode() if isinstance(stderr, str) else stderr
        self._rules.append(
            ScriptRule(tuple(prefix), CommandResult(tuple(prefix), returncode, payload, failure), error)
        )
        return self

    def when_first(
        self,
        prefix: Sequence[str],
        *,
        returncode: int = 0,
        stdout: str | bytes = b"",
        stderr: str | bytes = b"",
    ) -> "ScriptedCommandRunner":
        payload = stdout.encode() if isinstance(stdout, str) else stdout
        failure = stderr.encode() if isinstance(stderr, str) else stderr
        self._rules.insert(
            0, ScriptRule(tuple(prefix), CommandResult(tuple(prefix), returncode, payload, failure), None)
        )
        return self

    def run(
        self,
        argv: Sequence[str],
        *,
        stdin: bytes | None = None,
        timeout: float | None = None,
        env: Mapping[str, str] | None = None,
    ) -> CommandResult:
        command = tuple(argv)
        self.calls.append(CommandCall(command, stdin, timeout, env))
        for rule in self._rules:
            if command[: len(rule.prefix)] == rule.prefix:
                if rule.error is not None:
                    raise rule.error
                return CommandResult(command, rule.result.returncode, rule.result.stdout, rule.result.stderr)
        return CommandResult(command, 0)

    def commands_for(self, prefix: Sequence[str]) -> list[CommandCall]:
        normalized = tuple(prefix)
        return [call for call in self.calls if call.argv[: len(normalized)] == normalized]


class SequencedCommandRunner(ScriptedCommandRunner):
    """Returns a prepared sequence of exit codes for one command prefix."""

    def __init__(self) -> None:
        super().__init__()
        self._sequences: dict[tuple[str, ...], list[int]] = {}

    def sequence(self, prefix: Sequence[str], returncodes: Sequence[int]) -> "SequencedCommandRunner":
        self._sequences[tuple(prefix)] = list(returncodes)
        return self

    def run(
        self,
        argv: Sequence[str],
        *,
        stdin: bytes | None = None,
        timeout: float | None = None,
        env: Mapping[str, str] | None = None,
    ) -> CommandResult:
        command = tuple(argv)
        for prefix, returncodes in self._sequences.items():
            if returncodes and command[: len(prefix)] == prefix:
                self.calls.append(CommandCall(command, stdin, timeout, env))
                return CommandResult(command, returncodes.pop(0))
        return super().run(argv, stdin=stdin, timeout=timeout, env=env)


class ReusedPidCommandRunner(ScriptedCommandRunner):
    """Changes the process owner after TERM, simulating PID reuse."""

    def __init__(self) -> None:
        super().__init__()
        self.terminated = False

    def run(
        self,
        argv: Sequence[str],
        *,
        stdin: bytes | None = None,
        timeout: float | None = None,
        env: Mapping[str, str] | None = None,
    ) -> CommandResult:
        command = tuple(argv)
        if command[:2] == ("kill", "-TERM"):
            self.terminated = True
        if command[:2] == ("ps", "-p") and self.terminated:
            self.calls.append(CommandCall(command, stdin, timeout, env))
            return CommandResult(command, 0, b"unrelated-host-process", b"")
        return super().run(argv, stdin=stdin, timeout=timeout, env=env)


class FakeClock:
    def __init__(self, start: float = 100.0) -> None:
        self.now = start

    def __call__(self) -> float:
        return self.now

    def sleep(self, seconds: float) -> None:
        self.now += seconds


class FakeVmDriver:
    """In-memory implementation of the VmDriver contract used by runner tests."""

    name = "fake"

    def __init__(
        self,
        *,
        available: bool = True,
        detail: str = "in-memory disposable guest",
        artifact_paths: Sequence[str] = (),
        failing_suites: Sequence[Sequence[str]] = (),
        outputs: Mapping[Sequence[str], tuple[bytes, bytes]] | None = None,
        failures: Mapping[Sequence[str], Exception] | None = None,
        probe_failures: Mapping[str, CommandResult] | None = None,
        return_codes: Mapping[Sequence[str], int] | None = None,
    ) -> None:
        self.calls: list[tuple] = []
        self.provisioned = False
        self.destroyed = False
        self.destroy_calls = 0
        self.failing_suites = [tuple(command) for command in failing_suites]
        self.outputs = {tuple(command): output for command, output in (outputs or {}).items()}
        self.failures = {tuple(command): error for command, error in (failures or {}).items()}
        self.probe_failures = dict(probe_failures or {})
        self.return_codes = {tuple(command): code for command, code in (return_codes or {}).items()}
        self.artifact_paths = set(artifact_paths)
        self.available = available
        self.detail = detail

    def check(self) -> DriverStatus:
        self.calls.append(("check",))
        return DriverStatus(self.name, self.available, self.detail)

    def provision(self) -> None:
        self.calls.append(("provision",))
        self.provisioned = True

    def start(self) -> None:
        self.calls.append(("start",))

    def wait_until_ready(self) -> None:
        self.calls.append(("wait_until_ready",))

    def exec(
        self,
        argv: Sequence[str],
        *,
        cwd: str | None = None,
        env: Mapping[str, str] | None = None,
        timeout: float | None = None,
    ) -> CommandResult:
        command = tuple(argv)
        self.calls.append(("exec", command, cwd, dict(env or {})))
        if command in self.failures:
            raise self.failures[command]
        if command[:2] == ("test", "-e"):
            path = command[2]
            if path in self.probe_failures:
                return self.probe_failures[path]
            return CommandResult(command, 0 if path in self.artifact_paths else 1)
        code = self.return_codes.get(command, 1 if command in self.failing_suites else 0)
        stdout, stderr = self.outputs.get(command, (b"", b""))
        return CommandResult(command, code, stdout, stderr)

    def copy_in(self, local: Path, remote: str, *, excludes: Sequence[str] = ()) -> None:
        self.calls.append(("copy_in", str(local), remote, tuple(excludes)))

    def copy_out(self, remote: str, local: Path) -> None:
        self.calls.append(("copy_out", remote, str(local)))
        local.mkdir(parents=True, exist_ok=True)
        (local / "evidence.txt").write_text("captured", encoding="utf-8")

    def destroy(self) -> None:
        if not self.provisioned:
            return
        self.calls.append(("destroy",))
        self.destroy_calls += 1
        self.destroyed = True
        self.provisioned = False

    def executed(self) -> list[tuple[str, ...]]:
        return [call[1] for call in self.calls if call[0] == "exec"]


def make_config(tmp_path: Path, **overrides) -> UiVmConfig:
    values = dict(
        workspace=tmp_path / "workspace",
        artifacts=tmp_path / "artifacts",
        setup_suites=(Suite("install", ("npm", "ci")),),
        test_suites=(Suite("e2e", ("npm", "run", "test:e2e")),),
        artifact_paths=("artifacts/e2e",),
    )
    values.update(overrides)
    return UiVmConfig(**values)


SHARING_DISABLED_INFO = "\n".join(
    (
        "Host Shared Folders: off",
        "Host defined sharing: off",
        "Guest Shared Folders: off",
        "Shared Profile: off",
        "Shared Applications: off",
        "Shared Clipboard: off",
        "SmartMount: off",
    )
)


class DriverContract:
    """Semantic contract every VmDriver implementation must satisfy."""

    def make_driver(self) -> object:
        raise NotImplementedError

    def assert_ready_probe(self, driver: object) -> None:
        raise NotImplementedError

    def assert_no_teardown(self, driver: object) -> None:
        raise NotImplementedError

    def assert_destroyed_once(self, driver: object) -> None:
        raise NotImplementedError

    def prime_exec_result(self, driver: object) -> None:
        raise NotImplementedError

    def assert_guest_command(self, driver: object, argv, cwd: str, env) -> None:
        raise NotImplementedError

    def arrange_teardown(self, driver: object) -> None:
        """Create the run state teardown must remove, when the driver has any."""

    def test_check_reports_a_driver_status(self) -> None:
        # Arrange
        driver = self.make_driver()

        # Act
        status = driver.check()

        # Assert
        self.assertIsInstance(status, DriverStatus)
        self.assertEqual(status.driver, driver.name)
        self.assertIsInstance(status.available, bool)

    def test_destroy_before_provision_is_a_no_op(self) -> None:
        # Arrange
        driver = self.make_driver()

        # Act
        driver.destroy()

        # Assert
        self.assert_no_teardown(driver)

    def test_wait_until_ready_reaches_a_usable_guest(self) -> None:
        # Arrange
        driver = self.make_driver()
        driver.provision()
        driver.start()

        # Act
        driver.wait_until_ready()

        # Assert
        self.assert_ready_probe(driver)

    def test_exec_returns_the_guest_exit_and_streams(self) -> None:
        # Arrange
        driver = self.make_driver()
        driver.provision()
        driver.start()
        driver.wait_until_ready()
        self.prime_exec_result(driver)

        # Act
        result = driver.exec(["guest-probe"])

        # Assert
        self.assertEqual((result.returncode, result.stdout, result.stderr), (7, b"out", b"err"))

    def test_exec_forwards_cwd_and_environment(self) -> None:
        # Arrange
        driver = self.make_driver()
        driver.provision()
        driver.start()
        driver.wait_until_ready()
        self.prime_exec_result(driver)

        # Act
        driver.exec(["guest-probe"], cwd="/repo/plugin", env={"B": "2", "A": "1"})

        # Assert
        self.assert_guest_command(driver, ["guest-probe"], "/repo/plugin", {"A": "1", "B": "2"})

    def test_destroy_tears_the_guest_down(self) -> None:
        # Arrange
        driver = self.make_driver()
        driver.provision()
        driver.start()
        driver.wait_until_ready()
        self.arrange_teardown(driver)

        # Act
        driver.destroy()

        # Assert
        self.assert_destroyed_once(driver)

    def test_destroy_is_idempotent(self) -> None:
        # Arrange
        driver = self.make_driver()
        driver.provision()
        driver.start()
        driver.wait_until_ready()
        driver.destroy()

        # Act
        driver.destroy()

        # Assert
        self.assert_destroyed_once(driver)


class FakeVmDriverContractTests(DriverContract, unittest.TestCase):
    """The in-memory driver also satisfies the shared VmDriver contract."""

    def make_driver(self) -> FakeVmDriver:
        return FakeVmDriver()

    def assert_ready_probe(self, driver: FakeVmDriver) -> None:
        self.assertIn(("wait_until_ready",), driver.calls)

    def assert_no_teardown(self, driver: FakeVmDriver) -> None:
        self.assertFalse(driver.provisioned)
        self.assertFalse(driver.destroyed)

    def assert_destroyed_once(self, driver: FakeVmDriver) -> None:
        self.assertEqual(driver.destroy_calls, 1)
        self.assertFalse(driver.provisioned)

    def prime_exec_result(self, driver: FakeVmDriver) -> None:
        driver.outputs[("guest-probe",)] = (b"out", b"err")
        driver.return_codes[("guest-probe",)] = 7

    def assert_guest_command(self, driver: FakeVmDriver, argv, cwd: str, env) -> None:
        calls = [call for call in driver.calls if call[0] == "exec" and call[1] == tuple(argv)]
        self.assertEqual(calls[-1][2], cwd)
        self.assertEqual(calls[-1][3], env)


def copy_tree(source: Path, target: Path) -> None:
    """Copy a directory through the tar boundary."""
    extract_tar(tar_directory(source), target)


class SubprocessCommandRunnerTests(unittest.TestCase):
    """True external-boundary integration tests for the host command adapter."""

    def setUp(self) -> None:
        self.runner = SubprocessCommandRunner()

    def test_returns_stdout_and_a_zero_exit(self) -> None:
        # Arrange
        argv = [sys.executable, "-c", "print('runner-ok')"]

        # Act
        result = self.runner.run(argv)

        # Assert
        self.assertEqual(result.returncode, 0)
        self.assertEqual(result.stdout_text.strip(), "runner-ok")
        self.assertTrue(result.succeeded)

    def test_returns_a_nonzero_exit_without_raising(self) -> None:
        # Arrange
        argv = [sys.executable, "-c", "import sys; sys.exit(7)"]

        # Act
        result = self.runner.run(argv)

        # Assert
        self.assertEqual(result.returncode, 7)
        self.assertFalse(result.succeeded)

    def test_pipes_stdin_to_the_child(self) -> None:
        # Arrange
        argv = [sys.executable, "-c", "import sys; sys.stdout.write(sys.stdin.read())"]

        # Act
        result = self.runner.run(argv, stdin=b"payload")

        # Assert
        self.assertEqual(result.stdout, b"payload")

    def test_maps_a_missing_executable_to_a_driver_error(self) -> None:
        # Arrange
        argv = ["oc-fleet-command-that-does-not-exist"]

        # Act
        launch = lambda: self.runner.run(argv)

        # Assert
        with self.assertRaises(DriverUnavailableError):
            launch()

    def test_maps_a_timeout_to_a_command_failure(self) -> None:
        # Arrange
        argv = [sys.executable, "-c", "import time; time.sleep(5)"]

        # Act
        launch = lambda: self.runner.run(argv, timeout=0.05)

        # Assert
        with self.assertRaises(CommandFailure) as raised:
            launch()
        self.assertEqual(raised.exception.result.returncode, 124)


class CommandOutputDecodingTests(unittest.TestCase):
    """State-based unit tests for the timeout-output decoder."""

    def test_maps_none_to_empty_bytes(self) -> None:
        # Arrange
        value = None

        # Act
        decoded = _as_bytes(value)

        # Assert
        self.assertEqual(decoded, b"")

    def test_keeps_bytes_unchanged(self) -> None:
        # Arrange
        value = b"payload"

        # Act
        decoded = _as_bytes(value)

        # Assert
        self.assertEqual(decoded, b"payload")

    def test_encodes_a_string_value(self) -> None:
        # Arrange
        value = "payload"

        # Act
        decoded = _as_bytes(value)

        # Assert
        self.assertEqual(decoded, b"payload")


class ArchiveTests(unittest.TestCase):
    """State-based unit tests for the tar boundary helper."""

    def test_archives_nested_files_and_applies_excludes(self) -> None:
        # Arrange
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            (root / "keep").mkdir()
            (root / "keep" / "file.txt").write_text("kept", encoding="utf-8")
            (root / "plugin" / "node_modules").mkdir(parents=True)
            (root / "plugin" / "node_modules" / "huge.bin").write_text("skip", encoding="utf-8")
            (root / ".git").mkdir()
            (root / ".git" / "HEAD").write_text("skip", encoding="utf-8")

            # Act
            payload = tar_directory(root, ("plugin/node_modules", ".git"))
            names = _tar_names(payload)

            # Assert
            self.assertIn("./keep/file.txt", names)
            self.assertNotIn("./plugin/node_modules/huge.bin", names)
            self.assertNotIn("./.git/HEAD", names)

    def test_round_trips_a_directory_tree(self) -> None:
        # Arrange
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            source = root / "source"
            target = root / "target"
            source.mkdir()
            (source / "file.txt").write_text("content", encoding="utf-8")

            # Act
            copy_tree(source, target)

            # Assert
            self.assertEqual((target / "file.txt").read_text(encoding="utf-8"), "content")

    def test_round_trips_nested_directories(self) -> None:
        # Arrange
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            source = root / "source"
            target = root / "target"
            (source / "nested" / "deeper").mkdir(parents=True)
            (source / "nested" / "deeper" / "file.txt").write_text("content", encoding="utf-8")

            # Act
            copy_tree(source, target)

            # Assert
            self.assertEqual((target / "nested" / "deeper" / "file.txt").read_text(encoding="utf-8"), "content")

    def test_replaces_an_existing_regular_file(self) -> None:
        # Arrange
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            target = root / "target"
            target.mkdir()
            (target / "file.txt").write_text("old", encoding="utf-8")
            payload = _tar_with_file("file.txt", "new")

            # Act
            extract_tar(payload, target)

            # Assert
            self.assertEqual((target / "file.txt").read_text(encoding="utf-8"), "new")

    def test_extracts_into_a_canonical_destination_directory(self) -> None:
        # Arrange
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            outside = root / "outside"
            outside.mkdir()
            link = root / "target"
            link.symlink_to(outside)
            payload = _tar_with_file("file.txt", "content")

            # Act
            extract_tar(payload, link)

            # Assert
            self.assertEqual((outside / "file.txt").read_text(encoding="utf-8"), "content")

    def test_extracts_through_a_canonical_symlinked_destination_parent(self) -> None:
        # Arrange
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            outside = root / "outside"
            outside.mkdir()
            link = root / "link"
            link.symlink_to(outside)
            payload = _tar_with_file("file.txt", "content")

            # Act
            extract_tar(payload, link / "target")

            # Assert
            self.assertEqual((outside / "target" / "file.txt").read_text(encoding="utf-8"), "content")

    def test_extracts_through_a_system_alias_ancestor(self) -> None:
        # Arrange
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            real = root / "real"
            real.mkdir()
            alias = root / "tmp"
            alias.symlink_to(real)
            payload = _tar_with_file("file.txt", "content")

            # Act
            extract_tar(payload, alias / "ui-artifacts")

            # Assert
            self.assertEqual((real / "ui-artifacts" / "file.txt").read_text(encoding="utf-8"), "content")

    def test_rejects_a_symlinked_subdirectory_inside_the_destination(self) -> None:
        # Arrange
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            outside = root / "outside"
            outside.mkdir()
            target = root / "target"
            target.mkdir()
            (target / "sub").symlink_to(outside)
            payload = _tar_with_file("sub/file.txt", "content")

            # Act
            extract = lambda: extract_tar(payload, target)

            # Assert
            with self.assertRaises(UiVmError):
                extract()
            self.assertFalse((outside / "file.txt").exists())

    def test_rejects_an_absolute_archive_member(self) -> None:
        # Arrange
        with tempfile.TemporaryDirectory() as directory:
            payload = _tar_with_file("/absolute.txt", "content")

            # Act
            extract = lambda: extract_tar(payload, Path(directory) / "target")

            # Assert
            with self.assertRaises(UiVmError):
                extract()

    def test_rejects_a_symlink_archive_member(self) -> None:
        # Arrange
        with tempfile.TemporaryDirectory() as directory:
            payload = _tar_with_link("link.txt", "target.txt")

            # Act
            extract = lambda: extract_tar(payload, Path(directory) / "target")

            # Assert
            with self.assertRaises(UiVmError):
                extract()

    def test_rejects_a_corrupt_archive(self) -> None:
        # Arrange
        with tempfile.TemporaryDirectory() as directory:
            # Act
            extract = lambda: extract_tar(b"not-a-tar-archive", Path(directory) / "target")

            # Assert
            with self.assertRaises(UiVmError):
                extract()

    def test_rejects_an_archive_member_that_climbs_out_of_the_destination(self) -> None:
        # Arrange
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            payload = _tar_with_member("../escape.txt")

            # Act
            extract = lambda: extract_tar(payload, root / "target")

            # Assert
            with self.assertRaises(UiVmError):
                extract()

    def test_rejects_an_empty_archive(self) -> None:
        # Arrange
        with tempfile.TemporaryDirectory() as directory:
            # Act
            extract = lambda: extract_tar(b"", Path(directory))

            # Assert
            with self.assertRaises(UiVmError):
                extract()

    def test_rejects_a_missing_source_directory(self) -> None:
        # Arrange
        with tempfile.TemporaryDirectory() as directory:
            missing = Path(directory) / "missing"

            # Act
            archive = lambda: tar_directory(missing)

            # Assert
            with self.assertRaises(UiVmError):
                archive()

    @unittest.skipIf(hasattr(os, "geteuid") and os.geteuid() == 0, "root can read every directory")
    def test_reports_an_unreadable_source_directory(self) -> None:
        # Arrange
        with tempfile.TemporaryDirectory() as directory:
            blocked = Path(directory) / "blocked"
            blocked.mkdir()
            blocked.chmod(0)
            try:
                # Act
                archive = lambda: tar_directory(blocked)

                # Assert
                with self.assertRaises(UiVmError):
                    archive()
            finally:
                blocked.chmod(0o700)


class GuestCommandTests(unittest.TestCase):
    """State-based unit tests for guest command construction."""

    def test_returns_the_command_unchanged_without_cwd_or_environment(self) -> None:
        # Arrange
        argv = ("npm", "run", "test:e2e")

        # Act
        command = guest_command(argv)

        # Assert
        self.assertEqual(command, ["npm", "run", "test:e2e"])

    def test_wraps_the_command_with_cwd_and_sorted_environment(self) -> None:
        # Arrange
        argv = ("npm", "run", "test:e2e")

        # Act
        command = guest_command(argv, cwd="/repo/plugin", env={"B": "2", "A": "1"})

        # Assert
        self.assertEqual(
            command,
            ["sh", "-c", 'cd /repo/plugin && exec "$@"', "oc-fleet-ui", "env", "A=1", "B=2", "npm", "run", "test:e2e"],
        )

    def test_renders_one_shell_quoted_string_for_ssh(self) -> None:
        # Arrange
        argv = ("npm", "run", "--", "a b")

        # Act
        command = guest_shell_command(argv, cwd="/repo")

        # Assert
        self.assertEqual(command, "sh -c 'cd /repo && exec \"$@\"' oc-fleet-ui npm run -- 'a b'")


class ParallelsDriverContractTests(DriverContract, unittest.TestCase):
    def make_driver(self) -> ParallelsDriver:
        commands = ScriptedCommandRunner()
        commands.when(["prlctl", "--version"], stdout="prlctl 27.0\n")
        commands.when(
            ["prlctl", "list", "--all", "--no-header", "-o", "name"],
            stdout="base\nother\n",
        )
        commands.when(["prlctl", "list", "--info", "run-vm"], stdout=SHARING_DISABLED_INFO)
        self.commands = commands
        return ParallelsDriver(
            commands,
            base_vm="base",
            vm_name="run-vm",
            sleep=FakeClock().sleep,
            clock=FakeClock(),
        )

    def assert_ready_probe(self, driver: ParallelsDriver) -> None:
        probes = self.commands.commands_for(["prlctl", "exec", "run-vm", "--current-user", "true"])
        self.assertEqual(len(probes), 1)

    def assert_no_teardown(self, driver: ParallelsDriver) -> None:
        self.assertEqual(self.commands.commands_for(["prlctl", "delete"]), [])
        self.assertEqual(self.commands.commands_for(["prlctl", "stop"]), [])

    def assert_destroyed_once(self, driver: ParallelsDriver) -> None:
        self.assertEqual(len(self.commands.commands_for(["prlctl", "delete"])), 1)

    def prime_exec_result(self, driver: ParallelsDriver) -> None:
        self.commands.when(["prlctl", "exec"], returncode=7, stdout=b"out", stderr=b"err")

    def assert_guest_command(self, driver: ParallelsDriver, argv, cwd: str, env) -> None:
        calls = self.commands.commands_for(["prlctl", "exec", "run-vm"])
        self.assertEqual(
            calls[-1].argv,
            ("prlctl", "exec", "run-vm", "--current-user", *guest_command(argv, cwd=cwd, env=env)),
        )


class ParallelsDriverTests(unittest.TestCase):
    def make_driver(self, commands: ScriptedCommandRunner | None = None, **overrides) -> ParallelsDriver:
        runner = commands or ScriptedCommandRunner()
        vm_name = overrides.pop("vm_name", "run-vm")
        runner.when(["prlctl", "list", "--info", vm_name], stdout=SHARING_DISABLED_INFO)
        return ParallelsDriver(
            runner,
            base_vm=overrides.pop("base_vm", "base"),
            vm_name=vm_name,
            **overrides,
        )

    def test_check_reports_the_cli_and_base_template(self) -> None:
        # Arrange
        commands = ScriptedCommandRunner()
        commands.when(["prlctl", "--version"], stdout="Parallels 27\n")
        commands.when(["prlctl", "list"], stdout="base\nother\n")
        driver = self.make_driver(commands)

        # Act
        status = driver.check()

        # Assert
        self.assertTrue(status.available)
        self.assertIn("base", status.detail)

    def test_check_reports_a_missing_base_template(self) -> None:
        # Arrange
        commands = ScriptedCommandRunner()
        commands.when(["prlctl", "--version"], stdout="Parallels 27\n")
        commands.when(["prlctl", "list"], stdout="other\n")
        driver = self.make_driver(commands)

        # Act
        status = driver.check()

        # Assert
        self.assertFalse(status.available)
        self.assertIn("base VM 'base' not found", status.detail)

    def test_check_maps_a_missing_cli_to_unavailable(self) -> None:
        # Arrange
        commands = ScriptedCommandRunner().when(
            ["prlctl", "--version"], error=DriverUnavailableError("required host command not found: prlctl")
        )
        driver = self.make_driver(commands)

        # Act
        status = driver.check()

        # Assert
        self.assertFalse(status.available)
        self.assertIn("prlctl", status.detail)

    def test_check_reports_a_failed_version_command(self) -> None:
        # Arrange
        commands = ScriptedCommandRunner().when(["prlctl", "--version"], returncode=1, stderr="boom")
        driver = self.make_driver(commands)

        # Act
        status = driver.check()

        # Assert
        self.assertFalse(status.available)
        self.assertIn("boom", status.detail)

    def test_check_maps_a_missing_listing_cli(self) -> None:
        # Arrange
        commands = ScriptedCommandRunner()
        commands.when(["prlctl", "--version"], stdout="Parallels 27\n")
        commands.when(["prlctl", "list"], error=DriverUnavailableError("listing unavailable"))
        driver = self.make_driver(commands)

        # Act
        status = driver.check()

        # Assert
        self.assertFalse(status.available)
        self.assertIn("listing unavailable", status.detail)

    def test_check_reports_a_failed_listing_command(self) -> None:
        # Arrange
        commands = ScriptedCommandRunner()
        commands.when(["prlctl", "--version"], stdout="Parallels 27\n")
        commands.when(["prlctl", "list"], returncode=1, stderr="denied")
        driver = self.make_driver(commands)

        # Act
        status = driver.check()

        # Assert
        self.assertFalse(status.available)
        self.assertIn("denied", status.detail)

    def test_provisions_a_named_clone(self) -> None:
        # Arrange
        commands = ScriptedCommandRunner()
        driver = self.make_driver(commands)

        # Act
        driver.provision()

        # Assert
        self.assertEqual(
            commands.commands_for(["prlctl", "clone"])[0].argv,
            ("prlctl", "clone", "base", "--name", "run-vm"),
        )

    def test_provision_disables_host_sharing_before_boot(self) -> None:
        # Arrange
        commands = ScriptedCommandRunner()
        driver = self.make_driver(commands)

        # Act
        driver.provision()

        # Assert
        hardening = commands.commands_for(["prlctl", "set"])[0].argv
        for option in (
            "--shf-host",
            "--shf-host-defined",
            "--shf-guest",
            "--shared-profile",
            "--sh-app-host-to-guest",
            "--shared-clipboard",
            "--smart-mount",
        ):
            self.assertIn(option, hardening)
        self.assertNotIn("--shf-host-automount", hardening)
        self.assertEqual(commands.commands_for(["prlctl", "start"]), [])

    def test_provision_fails_closed_when_host_sharing_cannot_be_verified(self) -> None:
        # Arrange
        commands = ScriptedCommandRunner().when(
            ["prlctl", "list", "--info", "run-vm"],
            stdout="Host Shared Folders: (+)\nHost defined sharing: home\n",
        )
        driver = self.make_driver(commands)

        # Act
        provision = driver.provision

        # Assert
        with self.assertRaises(UiVmError) as raised:
            provision()
        self.assertIn("host sharing could not be verified", str(raised.exception))

    def test_provision_fails_closed_when_host_sharing_cannot_be_disabled(self) -> None:
        # Arrange
        commands = ScriptedCommandRunner().when(["prlctl", "set"], returncode=1, stderr="unsupported")
        driver = self.make_driver(commands)

        # Act
        provision = driver.provision

        # Assert
        with self.assertRaises(CommandFailure):
            provision()
        self.assertEqual(commands.commands_for(["prlctl", "start"]), [])

    def test_starts_the_disposable_clone(self) -> None:
        # Arrange
        commands = ScriptedCommandRunner()
        driver = self.make_driver(commands)
        driver.provision()

        # Act
        driver.start()

        # Assert
        self.assertEqual(
            commands.commands_for(["prlctl", "start"])[0].argv,
            ("prlctl", "start", "run-vm", "--headless"),
        )

    def test_exec_wraps_cwd_and_environment_for_the_current_guest_user(self) -> None:
        # Arrange
        commands = ScriptedCommandRunner()
        driver = self.make_driver(commands)

        # Act
        driver.exec(("npm", "run", "test:e2e"), cwd="/repo/plugin", env={"OC_FLEET_UI_ISOLATION": "vm"})

        # Assert
        self.assertEqual(
            commands.calls[-1].argv,
            (
                "prlctl",
                "exec",
                "run-vm",
                "--current-user",
                "sh",
                "-c",
                'cd /repo/plugin && exec "$@"',
                "oc-fleet-ui",
                "env",
                "OC_FLEET_UI_ISOLATION=vm",
                "npm",
                "run",
                "test:e2e",
            ),
        )

    def test_exec_uses_the_configured_guest_user(self) -> None:
        # Arrange
        commands = ScriptedCommandRunner()
        driver = self.make_driver(commands, vm_user="runner")

        # Act
        driver.exec(("true",))

        # Assert
        self.assertEqual(
            commands.calls[-1].argv,
            ("prlctl", "exec", "run-vm", "--user", "runner", "true"),
        )

    def test_copy_in_streams_a_tar_archive_into_the_guest(self) -> None:
        # Arrange
        commands = ScriptedCommandRunner()
        driver = self.make_driver(commands)
        with tempfile.TemporaryDirectory() as directory:
            source = Path(directory)
            (source / "file.txt").write_text("payload", encoding="utf-8")

            # Act
            driver.copy_in(source, "/tmp/repo", excludes=(".git",))

            # Assert
            call = commands.calls[-1]
            self.assertEqual(call.argv[-3], "sh")
            self.assertEqual(call.argv[-2], "-c")
            self.assertIn("tar -C /tmp/repo -x -f -", call.argv[-1])
            self.assertIn(b"file.txt", call.stdin or b"")

    def test_copy_out_extracts_the_guest_tar_archive(self) -> None:
        # Arrange
        commands = ScriptedCommandRunner().when(
            ["prlctl", "exec", "run-vm", "--current-user", "sh", "-c", "tar -C /tmp/evidence -c -f - ."],
            stdout=_tar_with_file("evidence.txt", "captured"),
        )
        driver = self.make_driver(commands)
        with tempfile.TemporaryDirectory() as directory:
            target = Path(directory) / "evidence"

            # Act
            driver.copy_out("/tmp/evidence", target)

            # Assert
            self.assertEqual((target / "evidence.txt").read_text(encoding="utf-8"), "captured")

    def test_destroy_stops_then_deletes_the_disposable_vm(self) -> None:
        # Arrange
        commands = ScriptedCommandRunner()
        driver = self.make_driver(commands)
        driver.provision()

        # Act
        driver.destroy()

        # Assert
        self.assertEqual(commands.commands_for(["prlctl", "stop"])[0].argv, ("prlctl", "stop", "run-vm", "--kill"))
        self.assertEqual(commands.commands_for(["prlctl", "delete"])[0].argv, ("prlctl", "delete", "run-vm"))

    def test_destroy_reports_a_failed_delete(self) -> None:
        # Arrange
        commands = ScriptedCommandRunner().when(["prlctl", "delete"], returncode=1, stderr="in use")
        driver = self.make_driver(commands)
        driver.provision()

        # Act
        destroy = driver.destroy

        # Assert
        with self.assertRaises(CommandFailure) as raised:
            destroy()
        self.assertEqual(raised.exception.result.returncode, 1)

    def test_wait_until_ready_times_out_with_the_last_probe_error(self) -> None:
        # Arrange
        clock = FakeClock()
        commands = ScriptedCommandRunner().when(
            ["prlctl", "exec", "run-vm", "--current-user", "true"], returncode=1, stderr="not ready"
        )
        driver = self.make_driver(commands, clock=clock, sleep=clock.sleep, ready_timeout_seconds=3)

        # Act
        wait = driver.wait_until_ready

        # Assert
        with self.assertRaises(DriverUnavailableError) as raised:
            wait()
        self.assertIn("not ready", str(raised.exception))

    def test_wait_until_ready_survives_a_probe_exception(self) -> None:
        # Arrange
        clock = FakeClock()
        commands = ScriptedCommandRunner().when(
            ["prlctl", "exec", "run-vm", "--current-user", "true"],
            error=DriverUnavailableError("guest did not answer"),
        )
        driver = self.make_driver(commands, clock=clock, sleep=clock.sleep, ready_timeout_seconds=3)

        # Act
        wait = driver.wait_until_ready

        # Assert
        with self.assertRaises(DriverUnavailableError) as raised:
            wait()
        self.assertIn("guest did not answer", str(raised.exception))


class QemuDriverContractTests(DriverContract, unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        cls._directory = tempfile.TemporaryDirectory()
        cls.root = Path(cls._directory.name)
        cls.base = cls.root / "base.qcow2"
        cls.base.write_text("base", encoding="utf-8")
        cls.key = cls.root / "id"
        cls.key.write_text("key", encoding="utf-8")

    @classmethod
    def tearDownClass(cls) -> None:
        cls._directory.cleanup()

    def make_driver(self) -> QemuDriver:
        commands = ScriptedCommandRunner()
        commands.when(["qemu-img", "--version"], stdout="qemu-img 9\n")
        commands.when(["qemu-system-aarch64", "--version"], stdout="QEMU 9\n")
        commands.when(["ssh"], stdout=b"")
        self.commands = commands
        return QemuDriver(
            commands,
            base_image=self.base,
            overlay_path=self.root / "overlay.qcow2",
            pid_path=self.root / "run.pid",
            vm_name="run-vm",
            qemu_binary="qemu-system-aarch64",
            ssh_user="runner",
            ssh_key=self.key,
            port_allocator=lambda: 2222,
            sleep=FakeClock().sleep,
            clock=FakeClock(),
        )

    def assert_ready_probe(self, driver: QemuDriver) -> None:
        probes = self.commands.commands_for(["ssh"])
        self.assertTrue(any(call.argv[-1].endswith("true") for call in probes))

    def assert_no_teardown(self, driver: QemuDriver) -> None:
        self.assertEqual(self.commands.commands_for(["kill"]), [])
        self.assertEqual(self.commands.commands_for(["pgrep"]), [])
        self.assertFalse((self.root / "overlay.qcow2").exists())

    def assert_destroyed_once(self, driver: QemuDriver) -> None:
        self.assertFalse((self.root / "overlay.qcow2").exists())
        self.assertFalse((self.root / "run.pid").exists())

    def prime_exec_result(self, driver: QemuDriver) -> None:
        self.commands.when_first(["ssh"], returncode=7, stdout=b"out", stderr=b"err")

    def assert_guest_command(self, driver: QemuDriver, argv, cwd: str, env) -> None:
        calls = self.commands.commands_for(["ssh"])
        self.assertEqual(calls[-1].argv[-1], guest_shell_command(argv, cwd=cwd, env=env))

    def arrange_teardown(self, driver: QemuDriver) -> None:
        (self.root / "overlay.qcow2").write_text("overlay", encoding="utf-8")
        (self.root / "run.pid").write_text("4242", encoding="utf-8")


class QemuDriverTests(unittest.TestCase):
    def setUp(self) -> None:
        self.directory = tempfile.TemporaryDirectory()
        self.root = Path(self.directory.name)
        self.base = self.root / "base.qcow2"
        self.base.write_text("base", encoding="utf-8")
        self.key = self.root / "id"
        self.key.write_text("key", encoding="utf-8")
        self.commands = ScriptedCommandRunner()
        self.commands.when(["qemu-img", "--version"], stdout="qemu-img 9\n")
        self.commands.when(["qemu-system-aarch64", "--version"], stdout="QEMU 9\n")

    def tearDown(self) -> None:
        self.directory.cleanup()

    def make_driver(self, **overrides) -> QemuDriver:
        values = dict(
            base_image=self.base,
            overlay_path=self.root / "overlay.qcow2",
            pid_path=self.root / "run.pid",
            vm_name="run-vm",
            qemu_binary="qemu-system-aarch64",
            ssh_user="runner",
            ssh_key=self.key,
            port_allocator=lambda: 2222,
        )
        values.update(overrides)
        return QemuDriver(self.commands, **values)

    def test_check_reports_a_usable_base_and_key(self) -> None:
        # Arrange
        driver = self.make_driver()

        # Act
        status = driver.check()

        # Assert
        self.assertTrue(status.available)
        self.assertIn("QEMU 9", status.detail)

    def test_check_reports_a_missing_base_image(self) -> None:
        # Arrange
        driver = self.make_driver(base_image=self.root / "missing.qcow2")

        # Act
        status = driver.check()

        # Assert
        self.assertFalse(status.available)
        self.assertIn("base image", status.detail)

    def test_check_reports_a_missing_ssh_key(self) -> None:
        # Arrange
        driver = self.make_driver(ssh_key=self.root / "missing-key")

        # Act
        status = driver.check()

        # Assert
        self.assertFalse(status.available)
        self.assertIn("SSH key", status.detail)

    def test_check_maps_a_missing_qemu_binary(self) -> None:
        # Arrange
        self.commands = ScriptedCommandRunner().when(
            ["qemu-img", "--version"], error=DriverUnavailableError("qemu-img missing")
        )
        driver = self.make_driver()

        # Act
        status = driver.check()

        # Assert
        self.assertFalse(status.available)
        self.assertIn("qemu-img missing", status.detail)

    def test_check_reports_a_failed_qemu_version(self) -> None:
        # Arrange
        self.commands = ScriptedCommandRunner()
        self.commands.when(["qemu-img", "--version"], stdout="qemu-img 9\n")
        self.commands.when(["qemu-system-aarch64", "--version"], returncode=1, stderr="broken")
        driver = self.make_driver()

        # Act
        status = driver.check()

        # Assert
        self.assertFalse(status.available)
        self.assertIn("broken", status.detail)

    def test_provisions_an_overlay(self) -> None:
        # Arrange
        driver = self.make_driver()

        # Act
        driver.provision()

        # Assert
        create = self.commands.commands_for(["qemu-img", "create"])[0].argv
        self.assertEqual(create[-1], str(self.root / "overlay.qcow2"))

    def test_provisions_with_an_absolute_backing_path_for_a_relative_base(self) -> None:
        # Arrange
        previous = os.getcwd()
        os.chdir(self.root)
        try:
            driver = self.make_driver(base_image=Path("base.qcow2"))

            # Act
            driver.provision()

            # Assert
            create = self.commands.commands_for(["qemu-img", "create"])[0].argv
            self.assertEqual(create[create.index("-b") + 1], str(self.base.resolve()))
        finally:
            os.chdir(previous)

    def test_boots_a_headless_ssh_forward(self) -> None:
        # Arrange
        driver = self.make_driver()
        driver.provision()

        # Act
        driver.start()

        # Assert
        boot = self.commands.commands_for(["qemu-system-aarch64", "-name"])[0].argv
        self.assertIn("hostfwd=tcp:127.0.0.1:2222-:22", " ".join(boot))
        self.assertIn("-daemonize", boot)

    def test_start_requires_provisioning_first(self) -> None:
        # Arrange
        driver = self.make_driver()

        # Act
        start = driver.start

        # Assert
        with self.assertRaises(UiVmError):
            start()

    def test_exec_requires_provisioning_first(self) -> None:
        # Arrange
        driver = self.make_driver()

        # Act
        run = driver.exec

        # Assert
        with self.assertRaises(UiVmError):
            run(["true"])

    def test_start_reports_a_failed_boot(self) -> None:
        # Arrange
        driver = self.make_driver()
        driver.provision()
        self.commands.when(["qemu-system-aarch64", "-name"], returncode=1, stderr="boot failed")

        # Act
        start = driver.start

        # Assert
        with self.assertRaises(CommandFailure):
            start()

    def test_exec_runs_the_command_over_ssh_with_cwd_and_environment(self) -> None:
        # Arrange
        driver = self.make_driver()
        driver.provision()

        # Act
        driver.exec(("npm", "run", "test:e2e"), cwd="/repo/plugin", env={"OC_FLEET_UI_ISOLATION": "vm"})

        # Assert
        argv = self.commands.calls[-1].argv
        self.assertEqual(argv[0], "ssh")
        self.assertIn("runner@127.0.0.1", argv)
        self.assertEqual(
            argv[-1],
            "sh -c 'cd /repo/plugin && exec \"$@\"' oc-fleet-ui env OC_FLEET_UI_ISOLATION=vm npm run test:e2e",
        )

    def test_copy_in_streams_a_tar_archive_over_ssh(self) -> None:
        # Arrange
        driver = self.make_driver()
        driver.provision()
        source = self.root / "source"
        source.mkdir()
        (source / "file.txt").write_text("payload", encoding="utf-8")

        # Act
        driver.copy_in(source, "/tmp/repo")

        # Assert
        copy_in = self.commands.commands_for(["ssh"])[-1]
        self.assertIn("tar -C /tmp/repo -x -f -", copy_in.argv[-1])
        self.assertIn(b"file.txt", copy_in.stdin or b"")

    def test_copy_out_extracts_the_guest_tree(self) -> None:
        # Arrange
        driver = self.make_driver()
        driver.provision()
        target = self.root / "evidence"
        self.commands.when(["ssh"], stdout=_tar_with_file("evidence.txt", "captured"))

        # Act
        driver.copy_out("/tmp/repo/evidence", target)

        # Assert
        self.assertEqual((target / "evidence.txt").read_text(encoding="utf-8"), "captured")

    def test_wait_until_ready_survives_a_probe_exception(self) -> None:
        # Arrange
        clock = FakeClock()
        driver = self.make_driver(clock=clock, sleep=clock.sleep, ready_timeout_seconds=3)
        driver.provision()
        self.commands.when(["ssh"], error=DriverUnavailableError("ssh not ready"))

        # Act
        wait = driver.wait_until_ready

        # Assert
        with self.assertRaises(DriverUnavailableError) as raised:
            wait()
        self.assertIn("ssh not ready", str(raised.exception))

    def test_wait_until_ready_times_out_with_the_last_probe_error(self) -> None:
        # Arrange
        clock = FakeClock()
        driver = self.make_driver(clock=clock, sleep=clock.sleep, ready_timeout_seconds=3)
        driver.provision()
        self.commands.when(["ssh"], returncode=1, stderr="booting")

        # Act
        wait = driver.wait_until_ready

        # Assert
        with self.assertRaises(DriverUnavailableError) as raised:
            wait()
        self.assertIn("booting", str(raised.exception))

    def test_destroy_stops_the_pid_and_removes_the_overlay(self) -> None:
        # Arrange
        driver = self.make_driver()
        driver.provision()
        pid_path = self.root / "run.pid"
        pid_path.write_text("4242", encoding="utf-8")
        self.commands.when(
            ["ps", "-p", "4242", "-o", "command="],
            stdout=f"qemu-system-aarch64 -name run-vm -drive file={self.root / 'overlay.qcow2'}",
        )
        self.commands.when(["kill", "-0", "4242"], returncode=1)

        # Act
        driver.destroy()

        # Assert
        self.assertEqual(self.commands.commands_for(["kill", "-TERM"])[0].argv, ("kill", "-TERM", "4242"))
        self.assertFalse((self.root / "overlay.qcow2").exists())
        self.assertFalse(pid_path.exists())

    def test_destroy_leaves_a_reused_pid_alone(self) -> None:
        # Arrange
        driver = self.make_driver()
        driver.provision()
        pid_path = self.root / "run.pid"
        pid_path.write_text("4242", encoding="utf-8")
        self.commands.when(["ps", "-p", "4242", "-o", "command="], stdout="unrelated-host-process")

        # Act
        driver.destroy()

        # Assert
        self.assertEqual(self.commands.commands_for(["kill", "-TERM"]), [])
        self.assertFalse(pid_path.exists())

    def test_destroy_without_a_pid_file_still_removes_the_overlay(self) -> None:
        # Arrange
        driver = self.make_driver()
        driver.provision()

        # Act
        driver.destroy()

        # Assert
        self.assertFalse((self.root / "overlay.qcow2").exists())

    def test_destroy_keeps_recovery_files_when_a_forced_kill_is_unverified(self) -> None:
        # Arrange
        clock = FakeClock()
        driver = self.make_driver(clock=clock, sleep=clock.sleep)
        driver.provision()
        driver.start()
        pid_path = self.root / "run.pid"
        pid_path.write_text("4242", encoding="utf-8")
        self.commands.when(
            ["ps", "-p", "4242", "-o", "command="],
            stdout=f"qemu-system-aarch64 -name run-vm -drive file={self.root / 'overlay.qcow2'}",
        )
        self.commands.when(["kill", "-0", "4242"], returncode=0)
        overlay = self.root / "overlay.qcow2"
        overlay.write_text("overlay", encoding="utf-8")

        # Act
        destroy = driver.destroy

        # Assert
        with self.assertRaises(UiVmError) as raised:
            destroy()
        self.assertIn("still running after a forced kill", str(raised.exception))
        self.assertTrue(overlay.exists())
        self.assertTrue(pid_path.exists())
        self.assertEqual(len(self.commands.commands_for(["kill", "-KILL"])), 1)

    def test_destroy_keeps_recovery_files_when_inspection_cannot_run(self) -> None:
        # Arrange
        driver = self.make_driver()
        driver.provision()
        pid_path = self.root / "run.pid"
        pid_path.write_text("4242", encoding="utf-8")
        self.commands.when(
            ["ps", "-p", "4242", "-o", "command="],
            error=DriverUnavailableError("ps is unavailable"),
        )
        overlay = self.root / "overlay.qcow2"
        overlay.write_text("overlay", encoding="utf-8")

        # Act
        destroy = driver.destroy

        # Assert
        with self.assertRaises(UiVmError) as raised:
            destroy()
        self.assertIn("cannot inspect process", str(raised.exception))
        self.assertTrue(overlay.exists())
        self.assertTrue(pid_path.exists())

    def test_destroy_keeps_recovery_files_when_the_pid_file_is_unreadable(self) -> None:
        # Arrange
        driver = self.make_driver()
        driver.provision()
        pid_path = self.root / "run.pid"
        pid_path.write_text("not-a-pid", encoding="utf-8")
        overlay = self.root / "overlay.qcow2"
        overlay.write_text("overlay", encoding="utf-8")

        # Act
        destroy = driver.destroy

        # Assert
        with self.assertRaises(UiVmError) as raised:
            destroy()
        self.assertIn("PID file cannot be read", str(raised.exception))
        self.assertTrue(overlay.exists())
        self.assertTrue(pid_path.exists())

    def test_destroy_finds_and_stops_a_started_process_without_a_pid_file(self) -> None:
        # Arrange
        driver = self.make_driver()
        driver.provision()
        driver.start()
        self.commands.when(["pgrep", "-f"], stdout="4242\n")
        self.commands.when(
            ["ps", "-p", "4242", "-o", "command="],
            stdout=f"qemu-system-aarch64 -name run-vm -drive file={self.root / 'overlay.qcow2'}",
        )
        self.commands.when(["kill", "-0", "4242"], returncode=1)
        overlay = self.root / "overlay.qcow2"
        overlay.write_text("overlay", encoding="utf-8")

        # Act
        driver.destroy()

        # Assert
        self.assertEqual(self.commands.commands_for(["kill", "-TERM"])[0].argv, ("kill", "-TERM", "4242"))
        self.assertFalse(overlay.exists())

    def test_a_failed_start_still_finds_and_stops_the_guest(self) -> None:
        # Arrange
        driver = self.make_driver()
        driver.provision()
        self.commands.when(["qemu-system-aarch64", "-name"], returncode=1, stderr="failed to launch")
        start = driver.start
        with self.assertRaises(CommandFailure):
            start()
        self.commands.when(["pgrep", "-f"], stdout="5555\n")
        self.commands.when(
            ["ps", "-p", "5555", "-o", "command="],
            stdout=f"qemu-system-aarch64 -name run-vm -drive file={self.root / 'overlay.qcow2'}",
        )
        self.commands.when(["kill", "-0", "5555"], returncode=1)
        overlay = self.root / "overlay.qcow2"
        overlay.write_text("overlay", encoding="utf-8")

        # Act
        driver.destroy()

        # Assert
        self.assertEqual(self.commands.commands_for(["kill", "-TERM"])[0].argv, ("kill", "-TERM", "5555"))
        self.assertFalse(overlay.exists())
        self.assertFalse((self.root / "run.pid").exists())

    def test_destroy_does_not_signal_a_pid_that_was_reused_after_exit(self) -> None:
        # Arrange
        self.commands = ReusedPidCommandRunner()
        driver = self.make_driver()
        driver.provision()
        driver.start()
        pid_path = self.root / "run.pid"
        pid_path.write_text("4242", encoding="utf-8")
        self.commands.when(
            ["ps", "-p", "4242", "-o", "command="],
            stdout=f"qemu-system-aarch64 -name run-vm -drive file={self.root / 'overlay.qcow2'}",
        )
        self.commands.when(["kill", "-0", "4242"], returncode=0)
        overlay = self.root / "overlay.qcow2"
        overlay.write_text("overlay", encoding="utf-8")

        # Act
        driver.destroy()

        # Assert
        self.assertEqual(self.commands.commands_for(["kill", "-KILL"]), [])
        self.assertFalse(overlay.exists())
        self.assertFalse(pid_path.exists())

    def test_destroy_without_a_pid_file_accepts_an_empty_process_search(self) -> None:
        # Arrange
        driver = self.make_driver()
        driver.provision()
        driver.start()
        self.commands.when(["pgrep", "-f"], returncode=1)
        overlay = self.root / "overlay.qcow2"
        overlay.write_text("overlay", encoding="utf-8")

        # Act
        driver.destroy()

        # Assert
        self.assertFalse(overlay.exists())

    def test_destroy_escalates_to_a_forced_kill_and_confirms_exit(self) -> None:
        # Arrange
        clock = FakeClock()
        self.commands = SequencedCommandRunner()
        driver = self.make_driver(clock=clock, sleep=clock.sleep)
        driver.provision()
        driver.start()
        pid_path = self.root / "run.pid"
        pid_path.write_text("4242", encoding="utf-8")
        self.commands.when(
            ["ps", "-p", "4242", "-o", "command="],
            stdout=f"qemu-system-aarch64 -name run-vm -drive file={self.root / 'overlay.qcow2'}",
        )
        self.commands.sequence(("kill", "-0", "4242"), [0] * 8 + [1])
        overlay = self.root / "overlay.qcow2"
        overlay.write_text("overlay", encoding="utf-8")

        # Act
        driver.destroy()

        # Assert
        self.assertEqual(len(self.commands.commands_for(["kill", "-KILL"])), 1)
        self.assertFalse(overlay.exists())
        self.assertFalse(pid_path.exists())

    def test_destroy_reports_a_failed_process_search(self) -> None:
        # Arrange
        driver = self.make_driver()
        driver.provision()
        driver.start()
        self.commands.when(["pgrep", "-f"], returncode=2, stderr="search failed")
        overlay = self.root / "overlay.qcow2"
        overlay.write_text("overlay", encoding="utf-8")

        # Act
        destroy = driver.destroy

        # Assert
        with self.assertRaises(UiVmError) as raised:
            destroy()
        self.assertIn("pgrep failed", str(raised.exception))
        self.assertTrue(overlay.exists())

    def test_destroy_reports_a_missing_process_search_tool(self) -> None:
        # Arrange
        driver = self.make_driver()
        driver.provision()
        driver.start()
        self.commands.when(["pgrep", "-f"], error=DriverUnavailableError("pgrep missing"))

        # Act
        destroy = driver.destroy

        # Assert
        with self.assertRaises(UiVmError) as raised:
            destroy()
        self.assertIn("cannot search for its process", str(raised.exception))

    def test_destroy_rejects_an_unreadable_process_search_result(self) -> None:
        # Arrange
        driver = self.make_driver()
        driver.provision()
        driver.start()
        self.commands.when(["pgrep", "-f"], stdout="not-a-pid\n")

        # Act
        destroy = driver.destroy

        # Assert
        with self.assertRaises(UiVmError) as raised:
            destroy()
        self.assertIn("unreadable process id", str(raised.exception))

    def test_destroy_treats_a_gone_pid_as_an_exited_process(self) -> None:
        # Arrange
        driver = self.make_driver()
        driver.provision()
        pid_path = self.root / "run.pid"
        pid_path.write_text("4242", encoding="utf-8")
        self.commands.when(["ps", "-p", "4242", "-o", "command="], returncode=1)
        overlay = self.root / "overlay.qcow2"
        overlay.write_text("overlay", encoding="utf-8")

        # Act
        driver.destroy()

        # Assert
        self.assertEqual(self.commands.commands_for(["kill", "-TERM"]), [])
        self.assertFalse(overlay.exists())

    def test_destroy_reports_a_failed_process_inspection(self) -> None:
        # Arrange
        driver = self.make_driver()
        driver.provision()
        pid_path = self.root / "run.pid"
        pid_path.write_text("4242", encoding="utf-8")
        self.commands.when(["ps", "-p", "4242", "-o", "command="], returncode=2, stderr="inspect failed")

        # Act
        destroy = driver.destroy

        # Assert
        with self.assertRaises(UiVmError) as raised:
            destroy()
        self.assertIn("inspecting process 4242 failed", str(raised.exception))

    def test_destroy_keeps_recovery_files_when_exit_cannot_be_checked(self) -> None:
        # Arrange
        clock = FakeClock()
        driver = self.make_driver(clock=clock, sleep=clock.sleep)
        driver.provision()
        pid_path = self.root / "run.pid"
        pid_path.write_text("4242", encoding="utf-8")
        self.commands.when(
            ["ps", "-p", "4242", "-o", "command="],
            stdout=f"qemu-system-aarch64 -name run-vm -drive file={self.root / 'overlay.qcow2'}",
        )
        self.commands.when(["kill", "-0", "4242"], error=DriverUnavailableError("kill missing"))

        # Act
        destroy = driver.destroy

        # Assert
        with self.assertRaises(UiVmError) as raised:
            destroy()
        self.assertIn("cannot verify process 4242", str(raised.exception))
        self.assertTrue(pid_path.exists())

    def test_destroy_keeps_recovery_files_when_exit_check_fails(self) -> None:
        # Arrange
        clock = FakeClock()
        driver = self.make_driver(clock=clock, sleep=clock.sleep)
        driver.provision()
        pid_path = self.root / "run.pid"
        pid_path.write_text("4242", encoding="utf-8")
        self.commands.when(
            ["ps", "-p", "4242", "-o", "command="],
            stdout=f"qemu-system-aarch64 -name run-vm -drive file={self.root / 'overlay.qcow2'}",
        )
        self.commands.when(["kill", "-0", "4242"], returncode=2, stderr="check failed")

        # Act
        destroy = driver.destroy

        # Assert
        with self.assertRaises(UiVmError) as raised:
            destroy()
        self.assertIn("checking process 4242 failed", str(raised.exception))
        self.assertTrue(pid_path.exists())

    def test_destroy_reports_recovery_files_that_cannot_be_removed(self) -> None:
        # Arrange
        driver = self.make_driver()
        driver.provision()
        overlay = self.root / "overlay.qcow2"
        overlay.mkdir()
        (overlay / "blocked").write_text("blocked", encoding="utf-8")

        # Act
        destroy = driver.destroy

        # Assert
        with self.assertRaises(UiVmError) as raised:
            destroy()
        self.assertIn("recovery files could not be removed", str(raised.exception))
        self.assertTrue(overlay.exists())


class RunnerTests(unittest.TestCase):
    def setUp(self) -> None:
        self.directory = tempfile.TemporaryDirectory()
        self.root = Path(self.directory.name)
        self.workspace = self.root / "workspace"
        self.workspace.mkdir()
        self.artifacts = self.root / "artifacts"
        self.logs: list[str] = []

    def tearDown(self) -> None:
        self.directory.cleanup()

    def make_runner(self, driver: FakeVmDriver) -> UiVmRunner:
        return UiVmRunner(driver, run_id_factory=lambda: "run-1", logger=self.logs.append)

    def make_config(self, **overrides) -> UiVmConfig:
        return make_config(self.root, workspace=self.workspace, artifacts=self.artifacts, **overrides)

    def test_runs_setup_and_suite_inside_the_guest_then_collects_and_tears_down(self) -> None:
        # Arrange
        artifact = "/tmp/oc-fleet-ui/run-1/repo/artifacts/e2e"
        driver = FakeVmDriver(artifact_paths=(artifact,))
        runner = self.make_runner(driver)

        # Act
        exit_code = runner.run(self.make_config())

        # Assert
        self.assertEqual(exit_code, 0)
        self.assertEqual(
            driver.executed(),
            [
                ("npm", "ci"),
                ("npm", "run", "test:e2e"),
                ("test", "-e", artifact),
            ],
        )
        exec_calls = [call for call in driver.calls if call[0] == "exec"]
        self.assertEqual(exec_calls[0][2], "/tmp/oc-fleet-ui/run-1/repo/plugin")
        self.assertEqual(exec_calls[0][3], guest_ui_env("/tmp/oc-fleet-ui", "run-1"))
        self.assertIn(("copy_in", str(self.workspace), "/tmp/oc-fleet-ui/run-1/repo", COPY_EXCLUDES), driver.calls)
        attestation = [call for call in driver.calls if call[0] == "copy_in" and call[2] == "/tmp/oc-fleet-ui/run-1/isolation"]
        self.assertEqual(len(attestation), 1)
        self.assertIn(("copy_out", artifact, str(Path(os.path.realpath(self.artifacts / "artifacts/e2e")))), driver.calls)
        self.assertTrue((self.artifacts / "commands" / "00-install.stdout.txt").is_file())
        self.assertTrue((self.artifacts / "commands" / "01-e2e.stderr.txt").is_file())
        self.assertTrue((self.artifacts / "run.log").is_file())
        self.assertTrue(driver.destroyed)

    def test_a_failing_suite_still_collects_evidence_and_tears_down(self) -> None:
        # Arrange
        artifact = "/tmp/oc-fleet-ui/run-1/repo/artifacts/e2e"
        driver = FakeVmDriver(
            artifact_paths=(artifact,),
            failing_suites=(("npm", "run", "test:e2e"),),
            outputs={("npm", "run", "test:e2e"): (b"suite stdout", b"suite stderr")},
        )
        runner = self.make_runner(driver)

        # Act
        exit_code = runner.run(self.make_config())

        # Assert
        self.assertEqual(exit_code, 1)
        self.assertEqual(driver.executed()[:2], [("npm", "ci"), ("npm", "run", "test:e2e")])
        self.assertIn(("copy_out", artifact, str(Path(os.path.realpath(self.artifacts / "artifacts/e2e")))), driver.calls)
        self.assertEqual(
            (self.artifacts / "commands" / "01-e2e.stdout.txt").read_text(encoding="utf-8"),
            "suite stdout",
        )
        self.assertEqual(
            (self.artifacts / "commands" / "01-e2e.stderr.txt").read_text(encoding="utf-8"),
            "suite stderr",
        )
        self.assertTrue(driver.destroyed)

    def test_an_unavailable_driver_fails_before_provisioning(self) -> None:
        # Arrange
        driver = FakeVmDriver(available=False, detail="base VM is missing")
        runner = self.make_runner(driver)

        # Act
        run = lambda: runner.run(self.make_config())

        # Assert
        with self.assertRaises(DriverUnavailableError) as raised:
            run()
        self.assertIn("base VM is missing", str(raised.exception))
        self.assertNotIn(("provision",), driver.calls)

    def test_keep_skips_teardown(self) -> None:
        # Arrange
        driver = FakeVmDriver()
        runner = self.make_runner(driver)

        # Act
        runner.run(self.make_config(keep=True))

        # Assert
        self.assertFalse(driver.destroyed)
        self.assertNotIn(("destroy",), driver.calls)

    def test_missing_evidence_is_skipped_without_failing_the_run(self) -> None:
        # Arrange
        driver = FakeVmDriver()
        runner = self.make_runner(driver)

        # Act
        exit_code = runner.run(self.make_config())

        # Assert
        self.assertEqual(exit_code, 0)
        self.assertTrue(any("no evidence at artifacts/e2e" in line for line in self.logs))

    def test_a_timed_out_command_saves_partial_streams_before_teardown(self) -> None:
        # Arrange
        command = ("npm", "run", "test:e2e")
        failure = CommandFailure(
            "guest command timed out",
            CommandResult(command, 124, b"partial stdout", b"partial stderr"),
        )
        driver = FakeVmDriver(failures={command: failure})
        runner = self.make_runner(driver)

        # Act
        run = lambda: runner.run(self.make_config())

        # Assert
        with self.assertRaises(CommandFailure):
            run()
        self.assertEqual(
            (self.artifacts / "commands" / "01-e2e.stdout.txt").read_text(encoding="utf-8"),
            "partial stdout",
        )
        self.assertEqual(
            (self.artifacts / "commands" / "01-e2e.stderr.txt").read_text(encoding="utf-8"),
            "partial stderr",
        )
        self.assertTrue(driver.destroyed)

    def test_a_failed_evidence_probe_is_reported_instead_of_skipped(self) -> None:
        # Arrange
        guest_path = "/tmp/oc-fleet-ui/run-1/repo/artifacts/e2e"
        driver = FakeVmDriver(
            probe_failures={
                guest_path: CommandResult(("test", "-e", guest_path), 2, b"", b"permission denied"),
            },
        )
        runner = self.make_runner(driver)

        # Act
        run = lambda: runner.run(self.make_config())

        # Assert
        with self.assertRaises(UiVmError) as raised:
            run()
        self.assertIn("evidence probe for artifacts/e2e failed with exit code 2", str(raised.exception))
        self.assertIn("permission denied", str(raised.exception))
        self.assertTrue(driver.destroyed)

    def test_a_failed_evidence_probe_command_is_reported(self) -> None:
        # Arrange
        guest_path = "/tmp/oc-fleet-ui/run-1/repo/artifacts/e2e"
        driver = FakeVmDriver(
            failures={("test", "-e", guest_path): CommandFailure("transport failed", CommandResult((), 1))},
        )
        runner = self.make_runner(driver)

        # Act
        run = lambda: runner.run(self.make_config())

        # Assert
        with self.assertRaises(UiVmError) as raised:
            run()
        self.assertIn("cannot probe evidence at artifacts/e2e", str(raised.exception))

    def test_refuses_to_write_command_evidence_through_a_symlink(self) -> None:
        # Arrange
        outside = self.root / "outside"
        outside.mkdir()
        self.artifacts.mkdir()
        (self.artifacts / "commands").symlink_to(outside)
        driver = FakeVmDriver()
        runner = self.make_runner(driver)

        # Act
        exit_code = runner.run(self.make_config())

        # Assert
        self.assertEqual(exit_code, 0)
        self.assertEqual(list(outside.iterdir()), [])
        self.assertTrue(any("could not write command evidence" in line for line in self.logs))

    def test_refuses_to_write_the_run_log_through_a_symlink(self) -> None:
        # Arrange
        outside = self.root / "outside"
        outside.mkdir()
        self.artifacts.mkdir()
        (self.artifacts / "run.log").symlink_to(outside / "run.log")
        driver = FakeVmDriver()
        runner = self.make_runner(driver)

        # Act
        exit_code = runner.run(self.make_config())

        # Assert
        self.assertEqual(exit_code, 0)
        self.assertFalse((outside / "run.log").exists())
        self.assertTrue(any("could not write run.log" in line for line in self.logs))

    def test_collects_evidence_under_a_symlinked_artifact_root(self) -> None:
        # Arrange
        real = self.root / "real-artifacts"
        real.mkdir()
        self.artifacts.symlink_to(real)
        artifact = "/tmp/oc-fleet-ui/run-1/repo/artifacts/e2e"
        driver = FakeVmDriver(artifact_paths=(artifact,))
        runner = self.make_runner(driver)

        # Act
        exit_code = runner.run(self.make_config())

        # Assert
        self.assertEqual(exit_code, 0)
        self.assertTrue((real / "commands" / "01-e2e.stdout.txt").is_file())
        self.assertTrue((real / "run.log").is_file())
        self.assertTrue((real / "artifacts/e2e/evidence.txt").is_file())

    def test_guest_environment_attests_the_run_and_keeps_click_through_evidence(self) -> None:
        # Arrange
        environment = guest_ui_env("/tmp/oc-fleet-ui", "run-7")

        # Act
        marker = environment["OC_FLEET_UI_ISOLATION"]

        # Assert
        self.assertEqual(marker, "vm")
        self.assertEqual(environment["OC_FLEET_UI_ISOLATION_RUN"], "run-7")
        self.assertEqual(
            environment["OC_FLEET_UI_ISOLATION_PROOF"],
            "/tmp/oc-fleet-ui/run-7/isolation/proof.json",
        )
        self.assertEqual(environment["OC_FLEET_E2E_KEEP_ARTIFACTS"], "1")

    def test_a_command_evidence_write_failure_is_logged_without_failing_the_run(self) -> None:
        # Arrange
        driver = FakeVmDriver()
        original_exec = driver.exec

        def exec_then_block_evidence(argv, **kwargs):
            (self.artifacts / "commands").write_text("blocked", encoding="utf-8")
            return original_exec(argv, **kwargs)

        driver.exec = exec_then_block_evidence  # type: ignore[method-assign]
        runner = self.make_runner(driver)

        # Act
        exit_code = runner.run(self.make_config())

        # Assert
        self.assertEqual(exit_code, 0)
        self.assertTrue(any("could not write command evidence" in line for line in self.logs))

    def test_a_run_log_write_failure_is_logged_without_failing_a_successful_run(self) -> None:
        # Arrange
        driver = FakeVmDriver()

        def destroy_then_block_log() -> None:
            driver.calls.append(("destroy",))
            shutil.rmtree(self.artifacts, ignore_errors=True)
            self.artifacts.write_text("blocked", encoding="utf-8")

        driver.destroy = destroy_then_block_log  # type: ignore[method-assign]
        runner = self.make_runner(driver)

        # Act
        exit_code = runner.run(self.make_config())

        # Assert
        self.assertEqual(exit_code, 0)
        self.assertTrue(any("could not write run.log" in line for line in self.logs))

    def test_a_copy_failure_still_destroys_the_guest(self) -> None:
        # Arrange
        driver = FakeVmDriver()
        driver.copy_in = lambda *args, **kwargs: (_ for _ in ()).throw(RuntimeError("copy failed"))  # type: ignore[method-assign]
        runner = self.make_runner(driver)

        # Act
        run = lambda: runner.run(self.make_config())

        # Assert
        with self.assertRaises(RuntimeError):
            run()
        self.assertTrue(driver.destroyed)

    def test_a_suite_failure_and_teardown_failure_raise_one_combined_error(self) -> None:
        # Arrange
        driver = FakeVmDriver(failing_suites=(("npm", "run", "test:e2e"),))
        driver.destroy = lambda: (_ for _ in ()).throw(RuntimeError("delete failed"))  # type: ignore[method-assign]
        runner = self.make_runner(driver)

        # Act
        run = lambda: runner.run(self.make_config())

        # Assert
        with self.assertRaises(UiVmError) as raised:
            run()
        self.assertIn("delete failed", str(raised.exception))

    def test_a_teardown_failure_after_success_is_reported_as_a_runner_error(self) -> None:
        # Arrange
        driver = FakeVmDriver()
        driver.destroy = lambda: (_ for _ in ()).throw(RuntimeError("stop failed"))  # type: ignore[method-assign]
        runner = self.make_runner(driver)

        # Act
        run = lambda: runner.run(self.make_config())

        # Assert
        with self.assertRaises(UiVmError) as raised:
            run()
        self.assertIn("teardown failed: stop failed", str(raised.exception))

    def test_a_teardown_error_after_success_is_raised_unchanged(self) -> None:
        # Arrange
        driver = FakeVmDriver()
        driver.destroy = lambda: (_ for _ in ()).throw(UiVmError("guest is still running"))  # type: ignore[method-assign]
        runner = self.make_runner(driver)

        # Act
        run = lambda: runner.run(self.make_config())

        # Assert
        with self.assertRaises(UiVmError) as raised:
            run()
        self.assertIn("guest is still running", str(raised.exception))

    def test_a_copy_failure_and_teardown_failure_raise_one_combined_error(self) -> None:
        # Arrange
        driver = FakeVmDriver()
        driver.copy_in = lambda *args, **kwargs: (_ for _ in ()).throw(RuntimeError("copy failed"))  # type: ignore[method-assign]
        driver.destroy = lambda: (_ for _ in ()).throw(RuntimeError("delete failed"))  # type: ignore[method-assign]
        runner = self.make_runner(driver)

        # Act
        run = lambda: runner.run(self.make_config())

        # Assert
        with self.assertRaises(UiVmError) as raised:
            run()
        self.assertIn("copy failed; teardown also failed: delete failed", str(raised.exception))

    def test_an_artifact_collection_error_is_reported_as_a_runner_error(self) -> None:
        # Arrange
        artifact = "/tmp/oc-fleet-ui/run-1/repo/artifacts/e2e"
        driver = FakeVmDriver(artifact_paths=(artifact,))
        driver.copy_out = lambda *args, **kwargs: (_ for _ in ()).throw(RuntimeError("copy out failed"))  # type: ignore[method-assign]
        runner = self.make_runner(driver)

        # Act
        run = lambda: runner.run(self.make_config())

        # Assert
        with self.assertRaises(UiVmError) as raised:
            run()
        self.assertIn("artifact collection failed: copy out failed", str(raised.exception))

    def test_an_artifact_collection_runner_error_is_raised_unchanged(self) -> None:
        # Arrange
        artifact = "/tmp/oc-fleet-ui/run-1/repo/artifacts/e2e"
        driver = FakeVmDriver(artifact_paths=(artifact,))
        driver.copy_out = lambda *args, **kwargs: (_ for _ in ()).throw(UiVmError("unsafe evidence"))  # type: ignore[method-assign]
        runner = self.make_runner(driver)

        # Act
        run = lambda: runner.run(self.make_config())

        # Assert
        with self.assertRaises(UiVmError) as raised:
            run()
        self.assertIn("unsafe evidence", str(raised.exception))

    def test_baseline_update_copies_reviewed_baselines_back_only_after_success(self) -> None:
        # Arrange
        driver = FakeVmDriver()
        runner = self.make_runner(driver)

        # Act
        exit_code = runner.run(self.make_config(update_baselines=True))

        # Assert
        self.assertEqual(exit_code, 0)
        self.assertIn(
            (
                "copy_out",
                "/tmp/oc-fleet-ui/run-1/repo/plugin/test/e2e/visual/baselines",
                str(self.workspace / "plugin/test/e2e/visual/baselines"),
            ),
            driver.calls,
        )
        self.assertTrue((self.workspace / "plugin/test/e2e/visual/baselines/evidence.txt").is_file())

    def test_baseline_update_does_not_touch_the_worktree_after_failure(self) -> None:
        # Arrange
        driver = FakeVmDriver(failing_suites=(("npm", "run", "test:e2e"),))
        runner = self.make_runner(driver)

        # Act
        runner.run(self.make_config(update_baselines=True))

        # Assert
        self.assertFalse((self.workspace / "plugin/test/e2e/visual/baselines").exists())

    def test_rejects_an_artifact_path_outside_the_guest_workspace(self) -> None:
        # Arrange
        driver = FakeVmDriver()
        runner = self.make_runner(driver)

        # Act
        run = lambda: runner.run(self.make_config(artifact_paths=("../escape",)))

        # Assert
        with self.assertRaises(UiVmError):
            run()
        self.assertTrue(driver.destroyed)


class CliTests(unittest.TestCase):
    def setUp(self) -> None:
        self.directory = tempfile.TemporaryDirectory()
        self.root = Path(self.directory.name)

    def tearDown(self) -> None:
        self.directory.cleanup()

    def parse(self, *argv: str):
        return build_parser().parse_args(list(argv))

    def test_default_config_installs_dependencies_and_runs_the_e2e_suite(self) -> None:
        # Arrange
        args = self.parse("--workspace", str(self.root), "--artifacts", str(self.root / "artifacts"))

        # Act
        config = build_config(args)

        # Assert
        self.assertEqual(config.setup_suites, (Suite("install dependencies", ("npm", "ci")),))
        self.assertEqual(config.test_suites, (Suite("end-to-end real UI", ("npm", "run", "test:e2e")),))

    def test_skip_setup_and_coverage_selection(self) -> None:
        # Arrange
        args = self.parse("--skip-setup", "--suite", "coverage")

        # Act
        config = build_config(args)

        # Assert
        self.assertEqual(config.setup_suites, ())
        self.assertEqual(config.test_suites, (Suite("full coverage", ("npm", "run", "test:coverage")),))

    def test_all_selection_runs_e2e_and_coverage(self) -> None:
        # Arrange
        args = self.parse("--suite", "all")

        # Act
        config = build_config(args)

        # Assert
        self.assertEqual(
            [suite.argv for suite in config.test_suites],
            [("npm", "run", "test:e2e"), ("npm", "run", "test:coverage")],
        )

    def test_visual_selection_runs_the_visual_gate(self) -> None:
        # Arrange
        args = self.parse("--suite", "visual")

        # Act
        config = build_config(args)

        # Assert
        self.assertEqual(config.test_suites[0].argv, ("npm", "run", "test:visual"))

    def test_baseline_update_requires_a_review_note(self) -> None:
        # Arrange
        args = self.parse("--update-baselines", "--review-note", "short")

        # Act
        config = lambda: build_config(args)

        # Assert
        with self.assertRaises(UiVmError):
            config()

    def test_baseline_update_builds_the_reviewed_update_command(self) -> None:
        # Arrange
        args = self.parse("--update-baselines", "--review-note", "Reviewed visual baselines")

        # Act
        config = build_config(args)

        # Assert
        self.assertTrue(config.update_baselines)
        self.assertEqual(
            config.test_suites[0].argv,
            (
                "npm",
                "run",
                "test:visual:update",
                "--",
                "--review-note",
                "Reviewed visual baselines",
            ),
        )

    def test_maps_the_host_architecture_to_a_qemu_system_binary(self) -> None:
        # Arrange
        machines = ("arm64", "aarch64", "x86_64")

        # Act
        binaries = [default_qemu_binary(machine) for machine in machines]

        # Assert
        self.assertEqual(binaries, ["qemu-system-aarch64", "qemu-system-aarch64", "qemu-system-x86_64"])

    def test_build_drivers_requires_a_base(self) -> None:
        # Arrange
        args = self.parse()

        # Act
        build = lambda: build_drivers(args, {}, ScriptedCommandRunner(), "run-1")

        # Assert
        with self.assertRaises(UiVmError):
            build()

    def test_build_drivers_rejects_an_unknown_environment_driver(self) -> None:
        # Arrange
        args = self.parse()
        env = {"OC_FLEET_VM_DRIVER": "vmware", "OC_FLEET_VM_BASE": "base"}

        # Act
        build = lambda: build_drivers(args, env, ScriptedCommandRunner(), "run-1")

        # Assert
        with self.assertRaises(UiVmError) as raised:
            build()
        self.assertIn("unknown VM driver", str(raised.exception))

    def test_select_driver_reports_every_unavailable_candidate(self) -> None:
        # Arrange
        unavailable = FakeVmDriver(available=False, detail="not provisioned")
        errors: list[str] = []

        # Act
        select = lambda: select_driver([unavailable], lambda message: None, errors.append)

        # Assert
        with self.assertRaises(DriverUnavailableError) as raised:
            select()
        self.assertIn("no usable VM driver", str(raised.exception))
        self.assertEqual(errors, ["fake unavailable: not provisioned"])

    def test_build_drivers_selects_parallels_from_the_environment(self) -> None:
        # Arrange
        args = self.parse()
        env = {"OC_FLEET_VM_DRIVER": "parallels", "OC_FLEET_VM_BASE": "base"}

        # Act
        drivers = build_drivers(args, env, ScriptedCommandRunner(), "run-1")

        # Assert
        self.assertEqual([driver.name for driver in drivers], ["parallels"])

    def test_build_drivers_requires_an_ssh_key_for_qemu(self) -> None:
        # Arrange
        args = self.parse("--driver", "qemu", "--base", str(self.root / "base.qcow2"))

        # Act
        build = lambda: build_drivers(args, {}, ScriptedCommandRunner(), "run-1")

        # Assert
        with self.assertRaises(UiVmError):
            build()

    def test_build_drivers_composes_both_candidates_for_auto_with_a_key(self) -> None:
        # Arrange
        args = self.parse(
            "--base",
            str(self.root / "base.qcow2"),
            "--ssh-key",
            str(self.root / "id"),
            "--artifacts",
            str(self.root / "artifacts"),
        )

        # Act
        drivers = build_drivers(args, {}, ScriptedCommandRunner(), "run-1")

        # Assert
        self.assertEqual([driver.name for driver in drivers], ["parallels", "qemu"])

    def test_build_drivers_resolves_a_relative_qemu_base_for_the_overlay(self) -> None:
        # Arrange
        previous = os.getcwd()
        os.chdir(self.root)
        try:
            args = self.parse(
                "--driver",
                "qemu",
                "--base",
                "images/base.qcow2",
                "--ssh-key",
                str(self.root / "id"),
                "--artifacts",
                str(self.root / "artifacts"),
            )
            commands = ScriptedCommandRunner()

            # Act
            driver = build_drivers(args, {}, commands, "run-1")[0]
            driver.provision()

            # Assert
            create = commands.commands_for(["qemu-img", "create"])[0].argv
            self.assertEqual(create[create.index("-b") + 1], str((self.root / "images/base.qcow2").resolve()))
        finally:
            os.chdir(previous)

    def test_main_check_reports_driver_availability(self) -> None:
        # Arrange
        driver = FakeVmDriver()
        output: list[str] = []

        # Act
        code = main(
            ["--check"],
            env={"OC_FLEET_VM_BASE": "base"},
            driver_factory=lambda: driver,
            logger=output.append,
            error=output.append,
        )

        # Assert
        self.assertEqual(code, 0)
        self.assertIn("fake: available: in-memory disposable guest", output)

    def test_main_check_returns_two_when_the_driver_is_unavailable(self) -> None:
        # Arrange
        driver = FakeVmDriver(available=False, detail="not provisioned")
        output: list[str] = []

        # Act
        code = main(
            ["--check"],
            driver_factory=lambda: driver,
            logger=output.append,
            error=output.append,
        )

        # Assert
        self.assertEqual(code, 2)
        self.assertIn("fake: unavailable: not provisioned", output)

    def test_main_runs_the_runner_with_the_injected_driver(self) -> None:
        # Arrange
        driver = FakeVmDriver()
        output: list[str] = []

        # Act
        code = main(
            [
                "--workspace",
                str(self.root),
                "--artifacts",
                str(self.root / "artifacts"),
                "--skip-setup",
            ],
            driver_factory=lambda: driver,
            logger=output.append,
            error=output.append,
            repo_root=self.root,
        )

        # Assert
        self.assertEqual(code, 0)
        self.assertTrue(driver.destroyed)
        self.assertTrue((self.root / "artifacts" / "run.log").is_file())

    def test_main_maps_configuration_errors_to_exit_two(self) -> None:
        # Arrange
        output: list[str] = []

        # Act
        code = main(
            ["--update-baselines", "--review-note", "short"],
            driver_factory=lambda: FakeVmDriver(),
            logger=output.append,
            error=output.append,
            repo_root=self.root,
        )

        # Assert
        self.assertEqual(code, 2)
        self.assertTrue(any("at least 12 characters" in line for line in output))


def _tar_names(payload: bytes) -> list[str]:
    with tarfile.open(fileobj=io.BytesIO(payload), mode="r:*") as archive:
        return archive.getnames()


def _tar_with_file(name: str, content: str) -> bytes:
    buffer = io.BytesIO()
    with tarfile.open(fileobj=buffer, mode="w") as archive:
        data = content.encode("utf-8")
        info = tarfile.TarInfo(name)
        info.size = len(data)
        archive.addfile(info, io.BytesIO(data))
    return buffer.getvalue()


def _tar_with_member(name: str) -> bytes:
    buffer = io.BytesIO()
    with tarfile.open(fileobj=buffer, mode="w") as archive:
        info = tarfile.TarInfo(name)
        info.size = 0
        archive.addfile(info, io.BytesIO(b""))
    return buffer.getvalue()


def _tar_with_link(name: str, target: str) -> bytes:
    buffer = io.BytesIO()
    with tarfile.open(fileobj=buffer, mode="w") as archive:
        info = tarfile.TarInfo(name)
        info.type = tarfile.SYMTYPE
        info.linkname = target
        archive.addfile(info)
    return buffer.getvalue()


class ParallelsIntegrationTests(unittest.TestCase):
    """Opt-in real Parallels boundary check; skipped without a provisioned base."""

    @unittest.skipUnless(
        os.environ.get("OC_FLEET_VM_INTEGRATION") == "1",
        "set OC_FLEET_VM_INTEGRATION=1 on a host with a provisioned Parallels base VM to run",
    )
    def test_parallels_cli_reports_the_configured_base(self) -> None:
        # Arrange
        base = os.environ.get("OC_FLEET_VM_BASE", "")
        driver = ParallelsDriver(SubprocessCommandRunner(), base_vm=base, vm_name="oc-fleet-ui-probe")

        # Act
        status = driver.check()

        # Assert
        self.assertTrue(status.available, status.detail)


if __name__ == "__main__":
    unittest.main()


class EntryPointTests(unittest.TestCase):
    """State-based unit tests for the documented one-command entry point."""

    def test_entry_point_runs_the_cli_main(self) -> None:
        # Arrange
        path = Path(__file__).with_name("run_ui_tests_vm.py")
        original_argv = sys.argv
        sys.argv = [str(path)]
        try:
            # Act
            with mock.patch("ui_vm.cli.main", return_value=0) as cli_main:
                run = lambda: runpy.run_path(str(path), run_name="__main__")

                # Assert
                with self.assertRaises(SystemExit) as raised:
                    run()
                self.assertEqual(raised.exception.code, 0)
                cli_main.assert_called_once_with()
        finally:
            sys.argv = original_argv

    def test_entry_point_imports_without_running_the_cli(self) -> None:
        # Arrange
        path = Path(__file__).with_name("run_ui_tests_vm.py")

        # Act
        namespace = runpy.run_path(str(path))

        # Assert
        self.assertIn("main", namespace)
        self.assertTrue(callable(namespace["main"]))


class RealVmLifecycleTests(unittest.TestCase):
    """Opt-in true external-boundary integration test for a real VM backend.

    The offline suite never provisions a guest. On a host with a disposable
    Parallels template or QEMU base image, set ``OC_FLEET_VM_INTEGRATION=1``,
    ``OC_FLEET_VM_DRIVER`` to ``parallels`` or ``qemu``, and
    ``OC_FLEET_VM_BASE`` to the template name or base image. QEMU additionally
    needs ``OC_FLEET_VM_SSH_KEY``. The documented runbook in
    ``docs/TESTING.md`` shows the exact command.
    """

    @unittest.skipUnless(
        os.environ.get("OC_FLEET_VM_INTEGRATION") == "1",
        "set OC_FLEET_VM_INTEGRATION=1 with a provisioned base to run the real VM lifecycle gate",
    )
    def test_real_vm_lifecycle_copies_runs_collects_and_tears_down(self) -> None:
        # Arrange
        driver_name = os.environ.get("OC_FLEET_VM_DRIVER", "")
        base = os.environ.get("OC_FLEET_VM_BASE")
        if driver_name not in ("parallels", "qemu") or not base:
            self.skipTest("OC_FLEET_VM_DRIVER and OC_FLEET_VM_BASE are required for the lifecycle gate")
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            workspace = root / "workspace"
            workspace.mkdir()
            (workspace / "marker.txt").write_text("lifecycle", encoding="utf-8")
            artifacts = root / "artifacts"
            run_id = f"lifecycle-{os.getpid()}-{int(time.time())}"
            commands = SubprocessCommandRunner()
            qemu_paths: tuple[Path, Path] | None = None
            vm_name = f"oc-fleet-ui-{run_id}"
            if driver_name == "parallels":
                driver = ParallelsDriver(commands, base_vm=base, vm_name=vm_name)
            else:
                key = os.environ.get("OC_FLEET_VM_SSH_KEY")
                if not key:
                    self.skipTest("OC_FLEET_VM_SSH_KEY is required for the QEMU lifecycle gate")
                overlay = root / "overlay.qcow2"
                pid_path = root / "run.pid"
                qemu_paths = (overlay, pid_path)
                driver = QemuDriver(
                    commands,
                    base_image=Path(base),
                    overlay_path=overlay,
                    pid_path=pid_path,
                    vm_name=vm_name,
                    qemu_binary=default_qemu_binary(),
                    ssh_user=os.environ.get("OC_FLEET_VM_SSH_USER", "ocfleet"),
                    ssh_key=Path(key),
                )
            runner = UiVmRunner(driver, run_id_factory=lambda: run_id)
            config = UiVmConfig(
                workspace=workspace,
                artifacts=artifacts,
                setup_suites=(),
                test_suites=(Suite("lifecycle probe", ("sh", "-c", "cat marker.txt")),),
                artifact_paths=("marker.txt",),
            )

            # Act
            exit_code = runner.run(config)

            # Assert
            self.assertEqual(exit_code, 0)
            self.assertEqual(
                (artifacts / "commands" / "00-lifecycle-probe.stdout.txt").read_text(encoding="utf-8"),
                "lifecycle",
            )
            self.assertEqual((artifacts / "marker.txt").read_text(encoding="utf-8"), "lifecycle")
            self.assertTrue((artifacts / "run.log").is_file())
            if qemu_paths is not None:
                self.assertFalse(qemu_paths[0].exists())
                self.assertFalse(qemu_paths[1].exists())
            else:
                listing = commands.run(["prlctl", "list", "--all", "--no-header", "-o", "name"], timeout=30)
                self.assertNotIn(vm_name, listing.stdout_text)
