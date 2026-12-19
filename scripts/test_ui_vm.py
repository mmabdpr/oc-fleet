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
import sys
import tarfile
import tempfile
import unittest
from contextlib import redirect_stderr, redirect_stdout
from dataclasses import dataclass, field
from pathlib import Path
from typing import Callable, Mapping, Sequence

sys.path.insert(0, str(Path(__file__).resolve().parent))

from ui_vm.archive import extract_tar, tar_directory
from ui_vm.cli import build_config, build_drivers, build_parser, default_qemu_binary, main
from ui_vm.commands import SubprocessCommandRunner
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
from ui_vm.runner import COPY_EXCLUDES, GUEST_UI_ENV, UiVmRunner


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
    ) -> None:
        self.calls: list[tuple] = []
        self.provisioned = False
        self.destroyed = False
        self.failing_suites = [tuple(command) for command in failing_suites]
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
        if command[:2] == ("test", "-e"):
            path = command[2]
            return CommandResult(command, 0 if path in self.artifact_paths else 1)
        code = 1 if command in self.failing_suites else 0
        return CommandResult(command, code)

    def copy_in(self, local: Path, remote: str, *, excludes: Sequence[str] = ()) -> None:
        self.calls.append(("copy_in", str(local), remote, tuple(excludes)))

    def copy_out(self, remote: str, local: Path) -> None:
        self.calls.append(("copy_out", remote, str(local)))
        local.mkdir(parents=True, exist_ok=True)
        (local / "evidence.txt").write_text("captured", encoding="utf-8")

    def destroy(self) -> None:
        self.calls.append(("destroy",))
        self.destroyed = True

    def executed(self) -> list[tuple[str, ...]]:
        return [call[1] for call in self.calls if call[0] == "exec"]


def make_config(tmp_path: Path, **overrides) -> UiVmConfig:
    values = dict(
        workspace=tmp_path / "workspace",
        artifacts=tmp_path / "artifacts",
        setup_suites=(Suite("install", ("npm", "ci")),),
        test_suites=(Suite("e2e", ("npm", "run", "test:e2e")),),
        artifact_paths=("artifacts/e2e",),
        ready_timeout_seconds=10.0,
        poll_interval_seconds=1.0,
    )
    values.update(overrides)
    return UiVmConfig(**values)


def exercise_driver_lifecycle(driver: object) -> CommandResult:
    """Run the provision-to-teardown contract as one scenario act."""
    driver.provision()
    driver.start()
    driver.wait_until_ready()
    result = driver.exec(["true"])
    driver.destroy()
    driver.destroy()
    return result


def copy_tree(source: Path, target: Path) -> None:
    """Copy a directory through the tar boundary as one scenario act."""
    extract_tar(tar_directory(source), target)


class DriverContract:
    """Semantic contract every VmDriver implementation must satisfy."""

    def make_driver(self) -> object:
        raise NotImplementedError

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
        self.assertFalse(getattr(driver, "provisioned", False))
        self.assertFalse(getattr(driver, "destroyed", False))

    def test_lifecycle_reaches_ready_and_is_idempotently_destroyed(self) -> None:
        # Arrange
        driver = self.make_driver()

        # Act
        result = exercise_driver_lifecycle(driver)

        # Assert
        self.assertTrue(result.succeeded)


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
        return ParallelsDriver(
            commands,
            base_vm="base",
            vm_name="run-vm",
            sleep=FakeClock().sleep,
            clock=FakeClock(),
        )

    def test_lifecycle_reaches_ready_and_is_idempotently_destroyed(self) -> None:
        # Arrange
        commands = ScriptedCommandRunner()
        driver = ParallelsDriver(commands, base_vm="base", vm_name="run-vm")

        # Act
        result = exercise_driver_lifecycle(driver)

        # Assert
        self.assertTrue(result.succeeded)
        self.assertEqual(len(commands.commands_for(["prlctl", "clone"])), 1)
        self.assertEqual(len(commands.commands_for(["prlctl", "delete"])), 1)


class ParallelsDriverTests(unittest.TestCase):
    def make_driver(self, commands: ScriptedCommandRunner | None = None, **overrides) -> ParallelsDriver:
        return ParallelsDriver(
            commands or ScriptedCommandRunner(),
            base_vm=overrides.pop("base_vm", "base"),
            vm_name=overrides.pop("vm_name", "run-vm"),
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

    def test_starts_the_disposable_clone(self) -> None:
        # Arrange
        commands = ScriptedCommandRunner()
        driver = self.make_driver(commands)
        driver.provision()

        # Act
        driver.start()

        # Assert
        self.assertEqual(commands.commands_for(["prlctl", "start"])[0].argv, ("prlctl", "start", "run-vm"))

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
        )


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

    def test_provisions_an_overlay(self) -> None:
        # Arrange
        driver = self.make_driver()

        # Act
        driver.provision()

        # Assert
        create = self.commands.commands_for(["qemu-img", "create"])[0].argv
        self.assertEqual(create[-1], str(self.root / "overlay.qcow2"))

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
        self.assertEqual(exec_calls[0][3], GUEST_UI_ENV)
        self.assertIn(("copy_in", str(self.workspace), "/tmp/oc-fleet-ui/run-1/repo", COPY_EXCLUDES), driver.calls)
        self.assertIn(("copy_out", artifact, str(self.artifacts / "artifacts/e2e")), driver.calls)
        self.assertTrue((self.artifacts / "run.log").is_file())
        self.assertTrue(driver.destroyed)

    def test_a_failing_suite_still_collects_evidence_and_tears_down(self) -> None:
        # Arrange
        artifact = "/tmp/oc-fleet-ui/run-1/repo/artifacts/e2e"
        driver = FakeVmDriver(artifact_paths=(artifact,), failing_suites=(("npm", "run", "test:e2e"),))
        runner = self.make_runner(driver)

        # Act
        exit_code = runner.run(self.make_config())

        # Assert
        self.assertEqual(exit_code, 1)
        self.assertEqual(driver.executed()[:2], [("npm", "ci"), ("npm", "run", "test:e2e")])
        self.assertIn(("copy_out", artifact, str(self.artifacts / "artifacts/e2e")), driver.calls)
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
