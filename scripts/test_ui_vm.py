"""Tests for the isolated UI-test VM runner.

Boundary classification (R-0003): most tests are state-based unit tests for the
owned runner, drivers, archive policy, and CLI composition root. Driver and
process adapter tests that touch a real host process, Unix socket, or the real
``prlctl``/``qemu`` command line are true external-boundary integration tests and
are marked in their docstrings. The opt-in lifecycle test is the only suite that
provisions a real VM; it is skipped unless the operator explicitly enables it.
"""

from __future__ import annotations

import io
import json
import os
import re
import runpy
import shlex
import subprocess
import shutil
import sys
import tarfile
import tempfile
import time
import unittest
from contextlib import redirect_stderr, redirect_stdout
from dataclasses import dataclass, field
from pathlib import Path
from typing import Callable, Mapping, Sequence
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parent))

from ui_vm import archive, cli, commands, guest, model, parallels, qemu, runner  # noqa: E402
from ui_vm.archive import extract_tar, tar_directory  # noqa: E402
from ui_vm.cli import build_config, build_drivers, build_parser, default_qemu_binary, main, select_driver  # noqa: E402
from ui_vm.commands import (  # noqa: E402
    SubprocessCommandRunner,
    SubprocessProcessHandle,
    SubprocessProcessRunner,
    _as_bytes,
)
from ui_vm.model import (  # noqa: E402
    CommandFailure,
    CommandResult,
    DriverStatus,
    DriverUnavailableError,
    Suite,
    UiVmConfig,
    UiVmError,
)
from ui_vm.parallels import HARDENING_OPTIONS, ParallelsDriver, isolation_problems  # noqa: E402
from ui_vm.qemu import QemuDriver, free_tcp_port, validate_qemu_setting  # noqa: E402
from ui_vm.runner import (  # noqa: E402
    BASELINES_RELATIVE_PATH,
    CHANNEL_SOCKET,
    UiVmRunner,
    default_run_id,
    guest_ui_env,
    isolation_channel_launch,
)


def result(
    returncode: int = 0,
    stdout: bytes = b"",
    stderr: bytes = b"",
    argv: tuple[str, ...] = ("cmd",),
) -> CommandResult:
    return CommandResult(argv, returncode, stdout, stderr)


def ok(stdout: bytes = b"") -> CommandResult:
    return result(0, stdout)


def failed(returncode: int = 1, stderr: bytes = b"failed", stdout: bytes = b"") -> CommandResult:
    return result(returncode, stdout, stderr)


@dataclass
class RecordedCall:
    argv: tuple[str, ...]
    stdin: bytes | None
    timeout: float | None
    env: Mapping[str, str] | None


class CommandScript:
    """Owned ``CommandRunner`` double that returns queued results and records calls."""

    def __init__(self, results: Sequence[CommandResult | Exception] = ()) -> None:
        self._results = list(results)
        self.calls: list[RecordedCall] = []

    def run(
        self,
        argv: Sequence[str],
        *,
        stdin: bytes | None = None,
        timeout: float | None = None,
        env: Mapping[str, str] | None = None,
    ) -> CommandResult:
        self.calls.append(RecordedCall(tuple(argv), stdin, timeout, env))
        if not self._results:
            raise AssertionError(f"unexpected command: {list(argv)}")
        value = self._results.pop(0)
        if isinstance(value, Exception):
            raise value
        return CommandResult(tuple(argv), value.returncode, value.stdout, value.stderr)

    def commands(self) -> list[tuple[str, ...]]:
        return [call.argv for call in self.calls]

    def queue(self, *results: CommandResult | Exception) -> None:
        self._results.extend(results)


class FakeClock:
    def __init__(self) -> None:
        self.now = 0.0

    def clock(self) -> float:
        return self.now

    def sleep(self, seconds: float) -> None:
        self.now += seconds


class FakeProcessHandle:
    """Owned ``ProcessHandle`` double with scripted exit outcomes."""

    def __init__(
        self,
        *,
        pid: int = 4242,
        polls: Sequence[int | None] = (None,),
        waits: Sequence[int | None] = (0,),
        terminate_error: Exception | None = None,
        kill_error: Exception | None = None,
    ) -> None:
        self.pid = pid
        self._polls = list(polls)
        self._waits = list(waits)
        self._terminate_error = terminate_error
        self._kill_error = kill_error
        self.terminated = 0
        self.killed = 0
        self.waits: list[float | None] = []

    def poll(self) -> int | None:
        return self._polls.pop(0) if len(self._polls) > 1 else self._polls[0]

    def terminate(self) -> None:
        self.terminated += 1
        if self._terminate_error is not None:
            raise self._terminate_error

    def kill(self) -> None:
        self.killed += 1
        if self._kill_error is not None:
            raise self._kill_error

    def wait(self, timeout: float | None = None) -> int | None:
        self.waits.append(timeout)
        return self._waits.pop(0) if len(self._waits) > 1 else self._waits[0]


@dataclass
class ProcessStart:
    argv: tuple[str, ...]
    log_path: Path | None
    env: Mapping[str, str] | None


class FakeProcesses:
    """Owned ``ProcessRunner`` double."""

    def __init__(self, handle: FakeProcessHandle | None = None, error: Exception | None = None) -> None:
        self.handle = handle or FakeProcessHandle()
        self.error = error
        self.starts: list[ProcessStart] = []

    def start(
        self,
        argv: Sequence[str],
        *,
        log_path: Path | None = None,
        env: Mapping[str, str] | None = None,
    ) -> FakeProcessHandle:
        self.starts.append(ProcessStart(tuple(argv), log_path, env))
        if self.error is not None:
            raise self.error
        return self.handle


@dataclass
class Executed:
    argv: tuple[str, ...]
    cwd: str | None
    env: Mapping[str, str] | None
    timeout: float | None


class FakeVmDriver:
    """Owned ``VmDriver`` double for runner orchestration tests."""

    name = "fake"

    def __init__(
        self,
        *,
        available: bool = True,
        detail: str = "fake disposable guest",
        exec_results: Sequence[CommandResult | Exception] = (),
        root_results: Sequence[CommandResult | Exception] = (),
        check_error: Exception | None = None,
        copy_in_error: Exception | None = None,
        copy_out_error: Exception | None = None,
        destroy_error: Exception | None = None,
        exec_hook: Callable[[], None] | None = None,
    ) -> None:
        self._status = DriverStatus(self.name, available, detail)
        self._exec_results = list(exec_results)
        self._root_results = list(root_results)
        self._check_error = check_error
        self._copy_in_error = copy_in_error
        self._copy_out_error = copy_out_error
        self._destroy_error = destroy_error
        self._exec_hook = exec_hook
        self.executed: list[Executed] = []
        self.root_executed: list[Executed] = []
        self.copy_ins: list[tuple[Path, str, tuple[str, ...]]] = []
        self.copy_outs: list[tuple[str, Path, Path | None]] = []
        self.destroyed = 0
        self.provisioned = 0
        self.started = 0
        self.ready_waits = 0
        self.active = False

    def check(self) -> DriverStatus:
        if self._check_error is not None:
            raise self._check_error
        return self._status

    def provision(self) -> None:
        self.provisioned += 1
        self.active = True

    def start(self) -> None:
        self.started += 1

    def wait_until_ready(self) -> None:
        self.ready_waits += 1

    def _next(self, queue: list[CommandResult | Exception], argv: Sequence[str]) -> CommandResult:
        if not queue:
            return ok()
        value = queue.pop(0)
        if isinstance(value, Exception):
            raise value
        return value

    def exec(
        self,
        argv: Sequence[str],
        *,
        cwd: str | None = None,
        env: Mapping[str, str] | None = None,
        timeout: float | None = None,
    ) -> CommandResult:
        self.executed.append(Executed(tuple(argv), cwd, env, timeout))
        if self._exec_hook is not None:
            self._exec_hook()
        return self._next(self._exec_results, argv)

    def exec_root(
        self,
        argv: Sequence[str],
        *,
        cwd: str | None = None,
        env: Mapping[str, str] | None = None,
        timeout: float | None = None,
    ) -> CommandResult:
        self.root_executed.append(Executed(tuple(argv), cwd, env, timeout))
        return self._next(self._root_results, argv)

    def copy_in(self, local: Path, remote: str, *, excludes: Sequence[str] = ()) -> None:
        self.copy_ins.append((local, remote, tuple(excludes)))
        if self._copy_in_error is not None:
            raise self._copy_in_error

    def copy_out(self, remote: str, local: Path, *, root: Path | None = None) -> None:
        self.copy_outs.append((remote, local, root))
        if self._copy_out_error is not None:
            raise self._copy_out_error

    def destroy(self) -> None:
        if not self.active:
            return
        self.destroyed += 1
        if self._destroy_error is not None:
            raise self._destroy_error
        self.active = False


def make_config(
    workspace: Path,
    artifacts: Path,
    *,
    setup_suites: Sequence[Suite] = (),
    test_suites: Sequence[Suite] = (Suite("e2e", ("npm", "run", "test:e2e")),),
    artifact_paths: Sequence[str] = ("artifacts/e2e",),
    keep: bool = False,
    update_baselines: bool = False,
) -> UiVmConfig:
    return UiVmConfig(
        workspace=workspace,
        artifacts=artifacts,
        setup_suites=tuple(setup_suites),
        test_suites=tuple(test_suites),
        artifact_paths=tuple(artifact_paths),
        keep=keep,
        update_baselines=update_baselines,
    )


LISTEN_LINE = b"qemu-system 4242 user 5u IPv4 0x0 0t0 TCP 127.0.0.1:2222 (LISTEN)\n"
HOST_KEY_LINE = b"[127.0.0.1]:2222 ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIContract\n"


def qemu_endpoint_results() -> list[CommandResult]:
    """Results the QEMU readiness check consumes for its verified endpoint.

    Ownership is checked before and after the host-key scan, so each verified
    endpoint consumes two listener-ownership results and one key scan.
    """
    return [ok(LISTEN_LINE), ok(HOST_KEY_LINE), ok(LISTEN_LINE)]


def make_tar(members: Sequence[tuple[str, bytes | None]], *, symlink: bool = False) -> bytes:
    buffer = io.BytesIO()
    with tarfile.open(fileobj=buffer, mode="w") as tar:
        for name, payload in members:
            info = tarfile.TarInfo(name)
            if payload is None:
                info.type = tarfile.DIRTYPE
                tar.addfile(info)
            elif symlink:
                info.type = tarfile.SYMTYPE
                info.linkname = payload.decode()
                tar.addfile(info)
            else:
                info.size = len(payload)
                tar.addfile(info, io.BytesIO(payload))
    return buffer.getvalue()


class TempMixin:
    def make_temp(self) -> Path:
        directory = Path(tempfile.mkdtemp(prefix="oc-fleet-test-"))
        self.addCleanup(shutil.rmtree, directory, ignore_errors=True)
        return directory


# ---------------------------------------------------------------------------
# Shared contract suites for the owned ports
#
# The doubles used by collaboration tests make claims about the same ports the
# production adapters implement. The contract cases below are written once and
# run against every implementation (in-memory double, production adapter, and
# the real operating-system adapter), so a stub cannot drift from the semantics
# its clients rely on. Each case performs exactly one Act.
# ---------------------------------------------------------------------------


class DriverContract:
    """Semantic contract every ``VmDriver`` implementation must satisfy."""

    def make_unavailable(self) -> object:
        raise NotImplementedError

    def make_unprovisioned(self) -> object:
        raise NotImplementedError

    def make_started(self, *results: CommandResult | Exception) -> object:
        raise NotImplementedError

    def make_ready(self, *results: CommandResult | Exception) -> object:
        raise NotImplementedError

    def ready_probe_count(self, driver: object) -> int:
        raise NotImplementedError

    def teardown_count(self, driver: object) -> int:
        raise NotImplementedError

    def is_provisioned(self, driver: object) -> bool:
        raise NotImplementedError

    def assert_exec_request(
        self,
        driver: object,
        argv: Sequence[str],
        cwd: str | None,
        env: Mapping[str, str] | None,
    ) -> None:
        raise NotImplementedError

    def assert_root_request(self, driver: object, argv: Sequence[str]) -> None:
        raise NotImplementedError

    def test_check_reports_a_status_for_a_healthy_backend(self) -> None:
        # Arrange
        driver = self.make_unprovisioned()

        # Act
        status = driver.check()

        # Assert
        self.assertIsInstance(status, DriverStatus)
        self.assertEqual(status.driver, driver.name)
        self.assertTrue(status.available)

    def test_check_reports_unavailable_when_the_backend_cannot_run(self) -> None:
        # Arrange
        driver = self.make_unavailable()

        # Act
        status = driver.check()

        # Assert
        self.assertFalse(status.available)
        self.assertTrue(status.detail.strip())

    def test_destroy_before_provision_is_a_no_op(self) -> None:
        # Arrange
        driver = self.make_unprovisioned()

        # Act
        driver.destroy()

        # Assert
        self.assertEqual(self.teardown_count(driver), 0)
        self.assertFalse(self.is_provisioned(driver))

    def test_wait_until_ready_probes_the_started_guest(self) -> None:
        # Arrange
        driver = self.make_started(ok())

        # Act
        driver.wait_until_ready()

        # Assert
        self.assertEqual(self.ready_probe_count(driver), 1)

    def test_exec_returns_stdout_and_a_zero_exit(self) -> None:
        # Arrange
        driver = self.make_ready(ok(b"contract-stdout"))

        # Act
        result = driver.exec(["true"])

        # Assert
        self.assertTrue(result.succeeded)
        self.assertEqual(result.stdout, b"contract-stdout")

    def test_exec_returns_a_nonzero_exit_and_stderr_without_raising(self) -> None:
        # Arrange
        driver = self.make_ready(failed(7, stderr=b"contract-stderr"))

        # Act
        result = driver.exec(["false"])

        # Assert
        self.assertFalse(result.succeeded)
        self.assertEqual(result.returncode, 7)
        self.assertEqual(result.stderr, b"contract-stderr")

    def test_exec_applies_the_requested_working_directory_and_environment(self) -> None:
        # Arrange
        driver = self.make_ready(ok())

        # Act
        driver.exec(["node", "--version"], cwd="/repo/plugin", env={"CI": "1"})

        # Assert
        self.assert_exec_request(driver, ["node", "--version"], "/repo/plugin", {"CI": "1"})

    def test_exec_root_runs_the_command_through_the_privileged_path(self) -> None:
        # Arrange
        driver = self.make_ready(ok())

        # Act
        driver.exec_root(["id", "-u"])

        # Assert
        self.assert_root_request(driver, ["id", "-u"])

    def test_destroy_tears_the_guest_down_once(self) -> None:
        # Arrange
        driver = self.make_started(ok(), ok())

        # Act
        driver.destroy()

        # Assert
        self.assertEqual(self.teardown_count(driver), 1)
        self.assertFalse(self.is_provisioned(driver))

    def test_destroy_is_idempotent(self) -> None:
        # Arrange
        driver = self.make_started(ok(), ok())
        driver.destroy()

        # Act
        driver.destroy()

        # Assert
        self.assertEqual(self.teardown_count(driver), 1)


class FakeVmDriverContractTests(DriverContract, unittest.TestCase):
    """The in-memory driver used by runner tests satisfies the driver contract."""

    def make_unavailable(self) -> FakeVmDriver:
        return FakeVmDriver(available=False)

    def make_unprovisioned(self) -> FakeVmDriver:
        return FakeVmDriver()

    def make_started(self, *results: CommandResult | Exception) -> FakeVmDriver:
        driver = FakeVmDriver(exec_results=results)
        driver.provision()
        driver.start()
        return driver

    def make_ready(self, *results: CommandResult | Exception) -> FakeVmDriver:
        driver = FakeVmDriver(exec_results=results)
        driver.provision()
        driver.start()
        driver.wait_until_ready()
        return driver

    def ready_probe_count(self, driver: FakeVmDriver) -> int:
        return driver.ready_waits

    def teardown_count(self, driver: FakeVmDriver) -> int:
        return driver.destroyed

    def is_provisioned(self, driver: FakeVmDriver) -> bool:
        return driver.active

    def assert_exec_request(
        self,
        driver: FakeVmDriver,
        argv: Sequence[str],
        cwd: str | None,
        env: Mapping[str, str] | None,
    ) -> None:
        request = driver.executed[-1]
        self.assertEqual(request.argv, tuple(argv))
        self.assertEqual(request.cwd, cwd)
        self.assertEqual(request.env, env)

    def assert_root_request(self, driver: FakeVmDriver, argv: Sequence[str]) -> None:
        self.assertEqual(driver.root_executed[-1].argv, tuple(argv))


class CommandRunnerContract:
    """Semantic contract every ``CommandRunner`` implementation must satisfy."""

    def make_runner(self) -> object:
        raise NotImplementedError

    def prepare_success(self) -> tuple[Sequence[str], bytes]:
        raise NotImplementedError

    def prepare_failure(self) -> tuple[Sequence[str], bytes]:
        raise NotImplementedError

    def prepare_stdin(self) -> Sequence[str]:
        raise NotImplementedError

    def prepare_env(self, value: str) -> Sequence[str]:
        raise NotImplementedError

    def prepare_missing(self) -> Sequence[str]:
        raise NotImplementedError

    def assert_stdin_observed(self, runner: object, result: CommandResult, payload: bytes) -> None:
        raise NotImplementedError

    def assert_env_observed(self, runner: object, result: CommandResult, value: str) -> None:
        raise NotImplementedError

    def test_run_returns_stdout_and_the_executed_argv(self) -> None:
        # Arrange
        runner = self.make_runner()
        argv, stdout = self.prepare_success()

        # Act
        result = runner.run(argv)

        # Assert
        self.assertEqual(result.argv, tuple(argv))
        self.assertTrue(result.succeeded)
        self.assertEqual(result.stdout, stdout)

    def test_run_returns_a_nonzero_exit_with_stderr_without_raising(self) -> None:
        # Arrange
        runner = self.make_runner()
        argv, stderr = self.prepare_failure()

        # Act
        result = runner.run(argv)

        # Assert
        self.assertEqual(result.returncode, 7)
        self.assertEqual(result.stderr, stderr)

    def test_run_pipes_stdin_to_the_child(self) -> None:
        # Arrange
        runner = self.make_runner()
        argv = self.prepare_stdin()
        payload = b"contract-payload"

        # Act
        result = runner.run(argv, stdin=payload)

        # Assert
        self.assert_stdin_observed(runner, result, payload)

    def test_run_applies_the_requested_environment(self) -> None:
        # Arrange
        runner = self.make_runner()
        value = "contract-value"
        argv = self.prepare_env(value)

        # Act
        result = runner.run(argv, env={"OC_FLEET_CONTRACT": value})

        # Assert
        self.assert_env_observed(runner, result, value)

    def test_run_maps_a_missing_executable_to_driver_unavailable(self) -> None:
        # Arrange
        runner = self.make_runner()
        argv = self.prepare_missing()

        # Act
        launch = lambda: runner.run(argv)

        # Assert
        with self.assertRaises(DriverUnavailableError):
            launch()


class SubprocessCommandRunnerContractTests(CommandRunnerContract, unittest.TestCase):
    """True external-boundary contract cases for the real host command adapter."""

    def make_runner(self) -> SubprocessCommandRunner:
        return SubprocessCommandRunner()

    def prepare_success(self) -> tuple[Sequence[str], bytes]:
        return (
            [sys.executable, "-c", "import sys; sys.stdout.write('contract-stdout\\n')"],
            b"contract-stdout\n",
        )

    def prepare_failure(self) -> tuple[Sequence[str], bytes]:
        return (
            [sys.executable, "-c", "import sys; sys.stderr.write('contract-stderr\\n'); sys.exit(7)"],
            b"contract-stderr\n",
        )

    def prepare_stdin(self) -> Sequence[str]:
        return [sys.executable, "-c", "import sys; sys.stdout.buffer.write(sys.stdin.buffer.read())"]

    def prepare_env(self, value: str) -> Sequence[str]:
        return [sys.executable, "-c", "import os; print(os.environ['OC_FLEET_CONTRACT'])"]

    def prepare_missing(self) -> Sequence[str]:
        return ["oc-fleet-contract-missing-command"]

    def assert_stdin_observed(self, runner: object, result: CommandResult, payload: bytes) -> None:
        self.assertEqual(result.stdout, payload)

    def assert_env_observed(self, runner: object, result: CommandResult, value: str) -> None:
        self.assertEqual(result.stdout_text.strip(), value)


class CommandScriptContractTests(CommandRunnerContract, unittest.TestCase):
    """The scripted command double used by adapter tests satisfies the port contract."""

    def make_runner(self) -> CommandScript:
        self.runner = CommandScript()
        return self.runner

    def prepare_success(self) -> tuple[Sequence[str], bytes]:
        self.runner.queue(ok(b"contract-stdout\n"))
        return ("contract-success",), b"contract-stdout\n"

    def prepare_failure(self) -> tuple[Sequence[str], bytes]:
        self.runner.queue(failed(7, stderr=b"contract-stderr\n"))
        return ("contract-failure",), b"contract-stderr\n"

    def prepare_stdin(self) -> Sequence[str]:
        self.runner.queue(ok())
        return ("contract-stdin",)

    def prepare_env(self, value: str) -> Sequence[str]:
        self.runner.queue(ok())
        return ("contract-env",)

    def prepare_missing(self) -> Sequence[str]:
        self.runner.queue(DriverUnavailableError("required host command not found"))
        return ("oc-fleet-contract-missing-command",)

    def assert_stdin_observed(self, runner: CommandScript, result: CommandResult, payload: bytes) -> None:
        self.assertEqual(runner.calls[-1].stdin, payload)

    def assert_env_observed(self, runner: CommandScript, result: CommandResult, value: str) -> None:
        self.assertEqual(runner.calls[-1].env, {"OC_FLEET_CONTRACT": value})


class ProcessRunnerContract:
    """Semantic contract every ``ProcessRunner`` implementation must satisfy."""

    def make_runner(self) -> object:
        raise NotImplementedError

    def prepare_running(self) -> Sequence[str]:
        raise NotImplementedError

    def prepare_finished(self) -> Sequence[str]:
        raise NotImplementedError

    def prepare_timeout(self) -> Sequence[str]:
        raise NotImplementedError

    def prepare_missing(self) -> Sequence[str]:
        raise NotImplementedError

    def test_start_returns_a_running_owned_process(self) -> None:
        # Arrange
        runner = self.make_runner()
        argv = self.prepare_running()

        # Act
        handle = runner.start(argv)

        # Assert
        try:
            self.assertGreater(handle.pid, 0)
            self.assertIsNone(handle.poll())
        finally:
            handle.terminate()
            handle.wait(10)

    def test_wait_returns_the_exit_code_of_a_finished_process(self) -> None:
        # Arrange
        runner = self.make_runner()
        handle = runner.start(self.prepare_finished())

        # Act
        code = handle.wait(10)

        # Assert
        self.assertEqual(code, 3)

    def test_wait_times_out_while_the_owned_process_runs(self) -> None:
        # Arrange
        runner = self.make_runner()
        handle = runner.start(self.prepare_timeout())

        # Act
        code = handle.wait(0.01)

        # Assert
        try:
            self.assertIsNone(code)
        finally:
            handle.terminate()
            handle.wait(10)

    def test_start_maps_a_missing_executable_to_driver_unavailable(self) -> None:
        # Arrange
        runner = self.make_runner()

        # Act
        launch = lambda: runner.start(self.prepare_missing())

        # Assert
        with self.assertRaises(DriverUnavailableError):
            launch()


class SubprocessProcessRunnerContractTests(ProcessRunnerContract, unittest.TestCase):
    """True external-boundary contract cases for the real host process adapter."""

    def make_runner(self) -> SubprocessProcessRunner:
        return SubprocessProcessRunner()

    def prepare_running(self) -> Sequence[str]:
        return [sys.executable, "-c", "import time; time.sleep(30)"]

    def prepare_finished(self) -> Sequence[str]:
        return [sys.executable, "-c", "import sys; sys.exit(3)"]

    def prepare_timeout(self) -> Sequence[str]:
        return [sys.executable, "-c", "import time; time.sleep(30)"]

    def prepare_missing(self) -> Sequence[str]:
        return ["oc-fleet-contract-missing-command"]


class FakeProcessesContractTests(ProcessRunnerContract, unittest.TestCase):
    """The scripted process double used by QEMU tests satisfies the port contract."""

    def make_runner(self) -> FakeProcesses:
        self.runner = FakeProcesses(FakeProcessHandle(polls=(None,), waits=(0,)))
        return self.runner

    def prepare_running(self) -> Sequence[str]:
        return ("qemu-system-contract",)

    def prepare_finished(self) -> Sequence[str]:
        self.runner.handle = FakeProcessHandle(polls=(3,), waits=(3,))
        return ("qemu-system-contract",)

    def prepare_timeout(self) -> Sequence[str]:
        self.runner.handle = FakeProcessHandle(polls=(None,), waits=(None,))
        return ("qemu-system-contract",)

    def prepare_missing(self) -> Sequence[str]:
        self.runner.error = DriverUnavailableError("required host command not found")
        return ("oc-fleet-contract-missing-command",)



# ---------------------------------------------------------------------------
# Command and process adapters (true external-boundary integration)
# ---------------------------------------------------------------------------


class SubprocessCommandRunnerTests(unittest.TestCase):
    """True external-boundary integration tests for the real process adapter."""

    def test_runs_a_real_command_and_captures_output(self) -> None:
        # Arrange
        runner = SubprocessCommandRunner()

        # Act
        outcome = runner.run([sys.executable, "-c", "print('hello')"], timeout=30)

        # Assert
        self.assertEqual(outcome.returncode, 0)
        self.assertEqual(outcome.stdout_text.strip(), "hello")

    def test_maps_a_missing_executable_to_driver_unavailable(self) -> None:
        # Arrange
        runner = SubprocessCommandRunner()

        # Act
        with self.assertRaises(DriverUnavailableError) as caught:
            runner.run(["/nonexistent/oc-fleet-command"], timeout=30)

        # Assert
        self.assertIn("required host command not found", str(caught.exception))

    def test_maps_a_timeout_to_command_failure_with_partial_output(self) -> None:
        # Arrange
        runner = SubprocessCommandRunner()

        # Act
        with self.assertRaises(CommandFailure) as caught:
            runner.run(
                [sys.executable, "-c", "import sys,time; sys.stdout.write('partial'); sys.stdout.flush(); time.sleep(5)"],
                timeout=1.0,
            )

        # Assert
        self.assertEqual(caught.exception.result.returncode, 124)
        self.assertEqual(caught.exception.result.stdout_text, "partial")

    def test_decodes_none_as_empty_bytes(self) -> None:
        # Act
        value = _as_bytes(None)

        # Assert
        self.assertEqual(value, b"")

    def test_keeps_bytes_unchanged(self) -> None:
        # Act
        value = _as_bytes(b"bytes")

        # Assert
        self.assertEqual(value, b"bytes")

    def test_encodes_text_as_utf8(self) -> None:
        # Act
        value = _as_bytes("téxt")

        # Assert
        self.assertEqual(value, "téxt".encode("utf-8", errors="replace"))


class SubprocessProcessRunnerTests(unittest.TestCase):
    """True external-boundary integration tests for the real process adapter."""

    def test_terminates_the_owned_child_and_reaps_it(self) -> None:
        # Arrange
        runner = SubprocessProcessRunner()
        handle = runner.start([sys.executable, "-c", "import time; time.sleep(30)"])

        try:
            # Act
            handle.terminate()
            code = handle.wait(10)

            # Assert
            self.assertIsNotNone(code)
            self.assertEqual(handle.poll(), code)
        finally:
            if handle.poll() is None:
                handle.kill()
                handle.wait(5)

    def test_forces_a_child_that_ignores_termination(self) -> None:
        # Arrange
        runner = SubprocessProcessRunner()
        handle = runner.start(
            [
                sys.executable,
                "-c",
                "import signal,time; signal.signal(signal.SIGTERM, signal.SIG_IGN); time.sleep(30)",
            ]
        )

        try:
            time.sleep(0.3)

            # Act
            handle.terminate()
            timed_out = handle.wait(0.5)
            handle.kill()
            code = handle.wait(10)

            # Assert
            self.assertIsNone(timed_out)
            self.assertIsNotNone(code)
        finally:
            if handle.poll() is None:
                handle.kill()
                handle.wait(5)

    def test_reports_the_owned_pid(self) -> None:
        # Arrange
        runner = SubprocessProcessRunner()
        handle = runner.start([sys.executable, "-c", "pass"])

        # Act
        pid = handle.pid
        handle.wait(10)

        # Assert
        self.assertIsInstance(pid, int)
        self.assertGreater(pid, 0)

    def test_redirects_output_to_a_log_file(self) -> None:
        # Arrange
        directory = Path(tempfile.mkdtemp(prefix="oc-fleet-log-"))
        self.addCleanup(shutil.rmtree, directory, ignore_errors=True)
        log_path = directory / "process.log"
        runner = SubprocessProcessRunner()

        # Act
        handle = runner.start([sys.executable, "-c", "print('logged')"], log_path=log_path)
        handle.wait(10)

        # Assert
        self.assertIn("logged", log_path.read_text(encoding="utf-8"))

    def test_maps_a_missing_executable_to_driver_unavailable(self) -> None:
        # Arrange
        runner = SubprocessProcessRunner()

        # Act
        with self.assertRaises(DriverUnavailableError):
            runner.start(["/nonexistent/oc-fleet-process"])

    def test_handle_exposes_an_already_exited_child(self) -> None:
        # Arrange
        runner = SubprocessProcessRunner()
        handle = runner.start([sys.executable, "-c", "pass"])
        handle.wait(10)

        # Act
        code = handle.poll()

        # Assert
        self.assertEqual(code, 0)


# ---------------------------------------------------------------------------
# Archive policy
# ---------------------------------------------------------------------------


class ArchiveTests(TempMixin, unittest.TestCase):
    def test_tar_directory_skips_excluded_prefixes(self) -> None:
        # Arrange
        directory = self.make_temp()
        (directory / "keep.txt").write_text("keep", encoding="utf-8")
        (directory / "node_modules").mkdir()
        (directory / "node_modules" / "skip.txt").write_text("skip", encoding="utf-8")
        (directory / "sub").mkdir()
        (directory / "sub" / "nested.txt").write_text("nested", encoding="utf-8")

        # Act
        payload = tar_directory(directory, ["node_modules"])

        # Assert
        with tarfile.open(fileobj=io.BytesIO(payload)) as tar:
            names = {member.name for member in tar.getmembers()}
        self.assertIn("./keep.txt", names)
        self.assertIn("./sub/nested.txt", names)
        self.assertNotIn("./node_modules/skip.txt", names)

    def test_tar_directory_reports_an_unreadable_file(self) -> None:
        # Arrange
        if os.geteuid() == 0:
            self.skipTest("file permissions do not block the root user")
        directory = self.make_temp()
        unreadable = directory / "secret.txt"
        unreadable.write_text("secret", encoding="utf-8")
        unreadable.chmod(0o000)
        self.addCleanup(unreadable.chmod, 0o600)

        # Act
        with self.assertRaises(UiVmError) as caught:
            tar_directory(directory)

        # Assert
        self.assertIn("cannot archive", str(caught.exception))

    def test_tar_directory_refuses_a_file(self) -> None:
        # Arrange
        directory = self.make_temp()
        file_path = directory / "file.txt"
        file_path.write_text("x", encoding="utf-8")

        # Act
        with self.assertRaises(UiVmError) as caught:
            tar_directory(file_path)

        # Assert
        self.assertIn("not a directory", str(caught.exception))

    def test_extract_tar_publishes_regular_files(self) -> None:
        # Arrange
        directory = self.make_temp()
        payload = make_tar([("file.txt", b"payload"), ("sub", None), ("sub/nested.txt", b"nested")])

        # Act
        extract_tar(payload, directory)

        # Assert
        self.assertEqual((directory / "file.txt").read_text(encoding="utf-8"), "payload")
        self.assertEqual((directory / "sub" / "nested.txt").read_text(encoding="utf-8"), "nested")

    def test_extract_tar_refuses_an_empty_archive(self) -> None:
        # Arrange
        directory = self.make_temp()

        # Act
        with self.assertRaises(UiVmError) as caught:
            extract_tar(b"", directory)

        # Assert
        self.assertIn("empty archive", str(caught.exception))

    def test_extract_tar_refuses_an_absolute_member(self) -> None:
        # Arrange
        directory = self.make_temp()
        payload = make_tar([("/etc/passwd", b"no")])

        # Act
        with self.assertRaises(UiVmError) as caught:
            extract_tar(payload, directory)

        # Assert
        self.assertIn("outside the destination", str(caught.exception))

    def test_extract_tar_refuses_a_parent_traversal_member(self) -> None:
        # Arrange
        directory = self.make_temp()
        payload = make_tar([("../escape.txt", b"no")])

        # Act
        with self.assertRaises(UiVmError) as caught:
            extract_tar(payload, directory)

        # Assert
        self.assertIn("outside the destination", str(caught.exception))

    def test_extract_tar_refuses_a_non_regular_member(self) -> None:
        # Arrange
        directory = self.make_temp()
        payload = make_tar([("link", b"/etc/passwd")], symlink=True)

        # Act
        with self.assertRaises(UiVmError) as caught:
            extract_tar(payload, directory)

        # Assert
        self.assertIn("non-regular archive member", str(caught.exception))

    def test_extract_tar_refuses_invalid_tar_bytes(self) -> None:
        # Arrange
        directory = self.make_temp()

        # Act
        with self.assertRaises(UiVmError) as caught:
            extract_tar(b"not a tar archive", directory)

        # Assert
        self.assertIn("cannot extract archive", str(caught.exception))

    def test_extract_tar_merges_into_an_existing_destination(self) -> None:
        # Arrange
        directory = self.make_temp()
        (directory / "old.txt").write_text("old", encoding="utf-8")
        payload = make_tar([("new.txt", b"new")])

        # Act
        extract_tar(payload, directory)

        # Assert
        self.assertEqual((directory / "old.txt").read_text(encoding="utf-8"), "old")
        self.assertEqual((directory / "new.txt").read_text(encoding="utf-8"), "new")

    def test_extract_tar_uses_the_approved_root_for_a_relative_destination(self) -> None:
        # Arrange
        root = self.make_temp()
        payload = make_tar([("file.txt", b"payload")])

        # Act
        extract_tar(payload, root / "plugin" / "coverage", root=root)

        # Assert
        self.assertEqual((root / "plugin" / "coverage" / "file.txt").read_text(encoding="utf-8"), "payload")

    def test_extract_tar_accepts_the_approved_root_itself_as_destination(self) -> None:
        # Arrange
        root = self.make_temp()
        payload = make_tar([("file.txt", b"payload")])

        # Act
        extract_tar(payload, root, root=root)

        # Assert
        self.assertEqual((root / "file.txt").read_text(encoding="utf-8"), "payload")

    def test_extract_tar_refuses_a_destination_outside_the_approved_root(self) -> None:
        # Arrange
        root = self.make_temp()
        outside = self.make_temp()
        payload = make_tar([("file.txt", b"payload")])

        # Act
        with self.assertRaises(UiVmError) as caught:
            extract_tar(payload, outside, root=root)

        # Assert
        self.assertIn("outside the approved destination root", str(caught.exception))

    def test_extract_tar_refuses_a_symlinked_destination_component(self) -> None:
        # Arrange
        root = self.make_temp()
        outside = self.make_temp()
        (root / "plugin").mkdir()
        (root / "plugin" / "coverage").symlink_to(outside, target_is_directory=True)
        payload = make_tar([("file.txt", b"payload")])

        # Act
        with self.assertRaises(UiVmError) as caught:
            extract_tar(payload, root / "plugin" / "coverage", root=root)

        # Assert
        self.assertIn("symlinked destination component", str(caught.exception))
        self.assertEqual(list(outside.iterdir()), [])

    def test_extract_tar_refuses_a_symlinked_intermediate_component(self) -> None:
        # Arrange
        root = self.make_temp()
        outside = self.make_temp()
        (root / "plugin").symlink_to(outside, target_is_directory=True)
        payload = make_tar([("file.txt", b"payload")])

        # Act
        with self.assertRaises(UiVmError) as caught:
            extract_tar(payload, root / "plugin" / "coverage", root=root)

        # Assert
        self.assertIn("symlinked destination component", str(caught.exception))
        self.assertEqual(list(outside.iterdir()), [])

    def test_extract_tar_refuses_a_non_directory_destination_component(self) -> None:
        # Arrange
        root = self.make_temp()
        (root / "plugin").write_text("file", encoding="utf-8")
        payload = make_tar([("file.txt", b"payload")])

        # Act
        with self.assertRaises(UiVmError) as caught:
            extract_tar(payload, root / "plugin" / "coverage", root=root)

        # Assert
        self.assertIn("non-directory destination component", str(caught.exception))

    def test_extract_tar_accepts_a_canonical_root_alias(self) -> None:
        # Arrange
        base = self.make_temp()
        real = base / "real"
        real.mkdir()
        alias = base / "alias"
        alias.symlink_to(real, target_is_directory=True)
        payload = make_tar([("file.txt", b"payload")])

        # Act
        extract_tar(payload, alias / "evidence", root=alias)

        # Assert
        self.assertEqual((real / "evidence" / "file.txt").read_text(encoding="utf-8"), "payload")

    def test_publish_refuses_a_symlinked_nested_destination(self) -> None:
        # Arrange
        staging = self.make_temp()
        (staging / "sub").mkdir()
        (staging / "sub" / "file.txt").write_text("payload", encoding="utf-8")
        destination = self.make_temp()
        outside = self.make_temp()
        (destination / "sub").symlink_to(outside, target_is_directory=True)

        # Act
        with self.assertRaises(UiVmError) as caught:
            archive._publish(staging, destination)

        # Assert
        self.assertIn("symlinked destination component", str(caught.exception))


# ---------------------------------------------------------------------------
# Guest command construction
# ---------------------------------------------------------------------------


class GuestCommandTests(unittest.TestCase):
    def test_leaves_a_plain_command_untouched(self) -> None:
        # Act
        command = guest.guest_command(["npm", "run", "test:e2e"])

        # Assert
        self.assertEqual(command, ["npm", "run", "test:e2e"])

    def test_wraps_a_working_directory_and_environment(self) -> None:
        # Act
        command = guest.guest_command(
            ["npm", "run", "test:e2e"],
            cwd="/guest/repo/plugin",
            env={"B": "2", "A": "1"},
        )

        # Assert
        self.assertEqual(
            command,
            [
                "sh",
                "-c",
                'cd /guest/repo/plugin && exec "$@"',
                "oc-fleet-ui",
                "env",
                "A=1",
                "B=2",
                "npm",
                "run",
                "test:e2e",
            ],
        )

    def test_wraps_environment_without_a_working_directory(self) -> None:
        # Act
        command = guest.guest_command(["true"], env={"A": "1"})

        # Assert
        self.assertEqual(command, ["sh", "-c", 'exec "$@"', "oc-fleet-ui", "env", "A=1", "true"])

    def test_renders_a_shell_command(self) -> None:
        # Act
        command = guest.guest_shell_command(["sh", "-c", "echo 'quoted'"], cwd="/repo")

        # Assert
        self.assertIn("cd /repo", command)
        self.assertIn("echo", command)

    def test_backgrounds_a_command_with_a_log(self) -> None:
        # Act
        command = guest.background_shell_command(["node", "agent.ts", "--run", "a b"], "/tmp/agent log.txt")

        # Assert
        self.assertTrue(command.startswith("nohup node agent.ts --run 'a b' >"))
        self.assertIn("'/tmp/agent log.txt'", command)
        self.assertTrue(command.endswith(" 2>&1 &"))


class IsolationChannelLaunchTests(unittest.TestCase):
    """The rendered guest launch must parse as valid POSIX shell.

    Both adapters run this string through ``sh -c``, so a syntax error here
    aborts every real VM suite before any test starts. The cases below are
    state-based unit tests of the rendered script, not of a VM run.
    """

    AGENT = (
        "/usr/local/bin/node",
        "--experimental-strip-types",
        "agent.ts",
        "--run",
        "run-1",
    )
    LOG_PATH = "/tmp/oc-fleet-ui-attest-run-1.log"

    def test_rendered_launch_is_valid_posix_shell(self) -> None:
        # Arrange / Act
        launch = isolation_channel_launch(self.AGENT, self.LOG_PATH)

        # Assert
        parsed = subprocess.run(["sh", "-n", "-c", launch], capture_output=True, text=True)
        self.assertEqual(parsed.returncode, 0, parsed.stderr)
        self.assertNotIn("&;", launch)

    def test_setup_runs_synchronously_before_the_detached_agent(self) -> None:
        # Arrange / Act
        launch = isolation_channel_launch(self.AGENT, self.LOG_PATH)

        # Assert
        detached_at = launch.index("nohup /usr/local/bin/node")
        self.assertEqual(launch[detached_at - 2 : detached_at], "; ")
        self.assertLess(launch.index("rm -f /var/run/oc-fleet-ui-isolation/attest.sock"), detached_at)
        self.assertIn("2>&1 & i=0; while", launch)
        self.assertTrue(launch.endswith("done; exit 4"))


# ---------------------------------------------------------------------------
# Parallels adapter
# ---------------------------------------------------------------------------

PARALLELS_LISTING = b'[{"ID": "base-id", "Name": "template"}]'
HEALTHY_INFO = [
    {
        "Startup and Shutdown": {"Startup view": "headless"},
        "Host Shared Folders": {"enabled": False},
        "Host defined sharing": "Off",
        "Guest Shared Folders": {"enabled": False},
        "Shared Profile": {"enabled": False},
        "Shared Applications": {"Host-to-guest apps sharing": "off", "Guest-to-host apps sharing": "off"},
        "SmartMount": {"enabled": False},
        "Miscellaneous Sharing": {"Shared clipboard mode": "off", "Shared cloud": "off"},
        "Advanced": {"Share host location": "off"},
    }
]


def healthy_info() -> list[dict[str, object]]:
    return json.loads(json.dumps(HEALTHY_INFO))


class ParallelsDriverContractTests(DriverContract, TempMixin, unittest.TestCase):
    """The Parallels adapter and the in-memory driver pass the same contract cases."""

    def make_driver(self) -> ParallelsDriver:
        self.commands = CommandScript()
        return ParallelsDriver(
            self.commands,
            base_vm="template",
            vm_name="ui-run",
            ready_timeout_seconds=5,
            poll_interval_seconds=1,
        )

    def make_unavailable(self) -> ParallelsDriver:
        driver = self.make_driver()
        self.commands.queue(DriverUnavailableError("prlctl is not installed"))
        return driver

    def make_unprovisioned(self) -> ParallelsDriver:
        driver = self.make_driver()
        self.commands.queue(ok(b"Parallels Desktop 27\n"), ok(b"template\n"))
        return driver

    def make_started(self, *results: CommandResult | Exception) -> ParallelsDriver:
        driver = self.make_driver()
        self.commands.queue(
            ok(PARALLELS_LISTING),
            ok(),
            ok(),
            ok(json.dumps(healthy_info()).encode()),
            ok(),
            *results,
        )
        driver.provision()
        driver.start()
        return driver

    def make_ready(self, *results: CommandResult | Exception) -> ParallelsDriver:
        driver = self.make_driver()
        self.commands.queue(
            ok(PARALLELS_LISTING),
            ok(),
            ok(),
            ok(json.dumps(healthy_info()).encode()),
            ok(),
            ok(),
            *results,
        )
        driver.provision()
        driver.start()
        driver.wait_until_ready()
        return driver

    def ready_probe_count(self, driver: ParallelsDriver) -> int:
        return len(
            [
                argv
                for argv in self.commands.commands()
                if argv[:3] == ("prlctl", "exec", "ui-run") and argv[-1] == "true"
            ]
        )

    def teardown_count(self, driver: ParallelsDriver) -> int:
        return len([argv for argv in self.commands.commands() if argv[:2] == ("prlctl", "delete")])

    def is_provisioned(self, driver: ParallelsDriver) -> bool:
        return driver._provisioned

    def assert_exec_request(
        self,
        driver: ParallelsDriver,
        argv: Sequence[str],
        cwd: str | None,
        env: Mapping[str, str] | None,
    ) -> None:
        expected = guest.guest_command(argv, cwd=cwd, env=env)
        sent = self.commands.commands()[-1]
        self.assertEqual(sent[:-1], ("prlctl", "exec", "ui-run", "--current-user"))
        self.assertEqual(shlex.split(sent[-1]), expected)

    def assert_root_request(self, driver: ParallelsDriver, argv: Sequence[str]) -> None:
        expected = ["sudo", "-n", *guest.guest_command(argv)]
        sent = self.commands.commands()[-1]
        self.assertEqual(sent[:-1], ("prlctl", "exec", "ui-run", "--current-user"))
        self.assertEqual(shlex.split(sent[-1]), expected)


class ParallelsIsolationPolicyTests(unittest.TestCase):
    def test_accepts_fully_hardened_vm_information(self) -> None:
        # Act
        problems = isolation_problems(healthy_info())

        # Assert
        self.assertEqual(problems, [])

    def test_rejects_non_list_information(self) -> None:
        # Act
        problems = isolation_problems({"Startup and Shutdown": {}})

        # Assert
        self.assertEqual(problems, ["the VM information is not a JSON object array"])

    def test_rejects_empty_information(self) -> None:
        # Act
        problems = isolation_problems([])

        # Assert
        self.assertEqual(problems, ["the VM information is not a JSON object array"])

    def test_rejects_a_non_object_entry(self) -> None:
        # Act
        problems = isolation_problems([42])

        # Assert
        self.assertEqual(problems, ["the VM information is not a JSON object array"])

    def test_rejects_a_windowed_startup_view(self) -> None:
        # Arrange
        info = healthy_info()
        info[0]["Startup and Shutdown"] = {"Startup view": "window"}

        # Act
        problems = isolation_problems(info)

        # Assert
        self.assertTrue(any("Startup view" in problem for problem in problems))

    def test_rejects_missing_startup_section(self) -> None:
        # Arrange
        info = healthy_info()
        del info[0]["Startup and Shutdown"]

        # Act
        problems = isolation_problems(info)

        # Assert
        self.assertTrue(any("Startup view is None" in problem for problem in problems))

    def test_rejects_enabled_host_shared_folders(self) -> None:
        # Arrange
        info = healthy_info()
        info[0]["Host Shared Folders"] = {"enabled": True}

        # Act
        problems = isolation_problems(info)

        # Assert
        self.assertTrue(any("Host Shared Folders" in problem for problem in problems))

    def test_rejects_enabled_host_defined_sharing(self) -> None:
        # Arrange
        info = healthy_info()
        info[0]["Host defined sharing"] = "On"

        # Act
        problems = isolation_problems(info)

        # Assert
        self.assertTrue(any("Host defined sharing" in problem for problem in problems))

    def test_rejects_non_string_host_defined_sharing(self) -> None:
        # Arrange
        info = healthy_info()
        info[0]["Host defined sharing"] = None

        # Act
        problems = isolation_problems(info)

        # Assert
        self.assertTrue(any("Host defined sharing" in problem for problem in problems))

    def test_rejects_enabled_guest_shared_folders(self) -> None:
        # Arrange
        info = healthy_info()
        info[0]["Guest Shared Folders"] = {"enabled": True}

        # Act
        problems = isolation_problems(info)

        # Assert
        self.assertTrue(any("Guest Shared Folders" in problem for problem in problems))

    def test_rejects_a_non_mapping_guest_shared_folders_section(self) -> None:
        # Arrange
        info = healthy_info()
        info[0]["Guest Shared Folders"] = "off"

        # Act
        problems = isolation_problems(info)

        # Assert
        self.assertTrue(any("Guest Shared Folders is not a settings object" in problem for problem in problems))

    def test_accepts_a_missing_guest_shared_folders_section(self) -> None:
        # Arrange
        info = healthy_info()
        del info[0]["Guest Shared Folders"]

        # Act
        problems = isolation_problems(info)

        # Assert
        self.assertEqual(problems, [])

    def test_rejects_enabled_shared_profile(self) -> None:
        # Arrange
        info = healthy_info()
        info[0]["Shared Profile"] = {"enabled": True}

        # Act
        problems = isolation_problems(info)

        # Assert
        self.assertTrue(any("Shared Profile" in problem for problem in problems))

    def test_rejects_enabled_smart_mount(self) -> None:
        # Arrange
        info = healthy_info()
        info[0]["SmartMount"] = {"enabled": True}

        # Act
        problems = isolation_problems(info)

        # Assert
        self.assertTrue(any("SmartMount" in problem for problem in problems))

    def test_rejects_host_to_guest_application_sharing(self) -> None:
        # Arrange
        info = healthy_info()
        info[0]["Shared Applications"] = {
            "Host-to-guest apps sharing": "on",
            "Guest-to-host apps sharing": "off",
        }

        # Act
        problems = isolation_problems(info)

        # Assert
        self.assertTrue(any("Host-to-guest apps sharing" in problem for problem in problems))

    def test_rejects_guest_to_host_application_sharing(self) -> None:
        # Arrange
        info = healthy_info()
        info[0]["Shared Applications"] = {
            "Host-to-guest apps sharing": "off",
            "Guest-to-host apps sharing": "on",
        }

        # Act
        problems = isolation_problems(info)

        # Assert
        self.assertTrue(any("Guest-to-host apps sharing" in problem for problem in problems))

    def test_rejects_a_non_mapping_shared_applications_section(self) -> None:
        # Arrange
        info = healthy_info()
        info[0]["Shared Applications"] = "off"

        # Act
        problems = isolation_problems(info)

        # Assert
        self.assertTrue(any("Shared Applications" in problem for problem in problems))

    def test_rejects_enabled_clipboard_sharing(self) -> None:
        # Arrange
        info = healthy_info()
        info[0]["Miscellaneous Sharing"] = {"Shared clipboard mode": "on", "Shared cloud": "off"}

        # Act
        problems = isolation_problems(info)

        # Assert
        self.assertTrue(any("Shared clipboard mode" in problem for problem in problems))

    def test_rejects_enabled_cloud_sharing(self) -> None:
        # Arrange
        info = healthy_info()
        info[0]["Miscellaneous Sharing"] = {"Shared clipboard mode": "off", "Shared cloud": "on"}

        # Act
        problems = isolation_problems(info)

        # Assert
        self.assertTrue(any("Shared cloud" in problem for problem in problems))

    def test_rejects_host_location_sharing(self) -> None:
        # Arrange
        info = healthy_info()
        info[0]["Advanced"] = {"Share host location": "on"}

        # Act
        problems = isolation_problems(info)

        # Assert
        self.assertTrue(any("Share host location" in problem for problem in problems))


class ParallelsDriverTests(TempMixin, unittest.TestCase):
    def make_driver(self, *results: CommandResult | Exception, user: str | None = None) -> tuple[ParallelsDriver, CommandScript]:
        commands_double = CommandScript(results)
        driver = ParallelsDriver(
            commands_double,
            base_vm="template",
            vm_name="ui-run",
            vm_user=user,
            ready_timeout_seconds=5,
            poll_interval_seconds=1,
        )
        return driver, commands_double

    def test_check_reports_the_base_vm(self) -> None:
        # Arrange
        driver, _ = self.make_driver(ok(b"Parallels Desktop 27\n"), ok(b"template\nother\n"))

        # Act
        status = driver.check()

        # Assert
        self.assertTrue(status.available)
        self.assertIn("template", status.detail)

    def test_check_reports_a_missing_base(self) -> None:
        # Arrange
        driver, _ = self.make_driver(ok(b"Parallels Desktop 27\n"), ok(b"other\n"))

        # Act
        status = driver.check()

        # Assert
        self.assertFalse(status.available)
        self.assertIn("not found", status.detail)

    def test_check_reports_a_missing_cli(self) -> None:
        # Arrange
        driver, _ = self.make_driver(DriverUnavailableError("missing prlctl"))

        # Act
        status = driver.check()

        # Assert
        self.assertFalse(status.available)

    def test_check_reports_a_failed_version_command(self) -> None:
        # Arrange
        driver, _ = self.make_driver(failed(stderr=b"broken version"))

        # Act
        status = driver.check()

        # Assert
        self.assertFalse(status.available)
        self.assertIn("broken version", status.detail)

    def test_check_reports_a_listing_transport_error(self) -> None:
        # Arrange
        driver, _ = self.make_driver(ok(), DriverUnavailableError("list missing"))

        # Act
        status = driver.check()

        # Assert
        self.assertFalse(status.available)
        self.assertIn("list missing", status.detail)

    def test_check_reports_a_failed_listing(self) -> None:
        # Arrange
        driver, _ = self.make_driver(ok(), failed(stderr=b"listing failed"))

        # Act
        status = driver.check()

        # Assert
        self.assertFalse(status.available)
        self.assertIn("listing failed", status.detail)

    def test_provision_clones_hardens_with_the_documented_contract_and_verifies(self) -> None:
        # Arrange
        driver, commands_double = self.make_driver(
            ok(PARALLELS_LISTING),
            ok(),
            ok(),
            ok(json.dumps(healthy_info()).encode()),
        )

        # Act
        driver.provision()

        # Assert
        self.assertEqual(commands_double.commands()[0], ("prlctl", "list", "--all", "--info", "--json"))
        self.assertEqual(
            commands_double.commands()[1],
            ("prlctl", "clone", "template", "--name", "ui-run"),
        )
        self.assertEqual(
            commands_double.commands()[2],
            ("prlctl", "set", "ui-run", *HARDENING_OPTIONS),
        )
        self.assertEqual(
            commands_double.commands()[3],
            ("prlctl", "list", "--info", "--json", "ui-run"),
        )

    def test_provision_refuses_an_existing_vm_name(self) -> None:
        # Arrange
        existing = b'[{"ID": "old-id", "Name": "ui-run"}]'
        driver, commands_double = self.make_driver(ok(existing))

        # Act
        with self.assertRaises(UiVmError) as caught:
            driver.provision()

        # Assert
        self.assertIn("already exists", str(caught.exception))
        self.assertEqual(commands_double.commands(), [("prlctl", "list", "--all", "--info", "--json")])

    def test_provision_skips_non_mapping_and_incomplete_listing_entries(self) -> None:
        # Arrange
        listing = (
            b'[42, {"Name": "incomplete"}, {"ID": 7, "Name": "bad-id"}, '
            b'{"ID": "base-id", "Name": "template"}]'
        )
        driver, commands_double = self.make_driver(
            ok(listing),
            ok(),
            ok(),
            ok(json.dumps(healthy_info()).encode()),
        )

        # Act
        driver.provision()

        # Assert
        self.assertEqual(commands_double.commands()[1], ("prlctl", "clone", "template", "--name", "ui-run"))

    def test_provision_refuses_an_unreadable_vm_listing(self) -> None:
        # Arrange
        driver, _ = self.make_driver(ok(b"not-json"))

        # Act
        with self.assertRaises(UiVmError) as caught:
            driver.provision()

        # Assert
        self.assertIn("did not return valid JSON", str(caught.exception))

    def test_provision_refuses_a_vm_listing_that_is_not_an_array(self) -> None:
        # Arrange
        driver, _ = self.make_driver(ok(b'{"Name": "ui-run"}'))

        # Act
        with self.assertRaises(UiVmError) as caught:
            driver.provision()

        # Assert
        self.assertIn("did not return a VM array", str(caught.exception))

    def test_provision_fails_when_hardening_cannot_be_verified(self) -> None:
        # Arrange
        info = healthy_info()
        info[0]["Miscellaneous Sharing"] = {"Shared clipboard mode": "on", "Shared cloud": "off"}
        driver, _ = self.make_driver(ok(PARALLELS_LISTING), ok(), ok(), ok(json.dumps(info).encode()))

        # Act
        with self.assertRaises(UiVmError) as caught:
            driver.provision()

        # Assert
        self.assertIn("Shared clipboard mode", str(caught.exception))

    def test_provision_fails_when_the_setting_command_fails(self) -> None:
        # Arrange
        driver, _ = self.make_driver(ok(PARALLELS_LISTING), ok(), failed(stderr=b"set denied"))

        # Act
        with self.assertRaises(CommandFailure):
            driver.provision()

        # Assert
        self.assertTrue(driver._provisioned)

    def test_provision_fails_on_invalid_verification_json(self) -> None:
        # Arrange
        driver, _ = self.make_driver(ok(PARALLELS_LISTING), ok(), ok(), ok(b"not-json"))

        # Act
        with self.assertRaises(UiVmError) as caught:
            driver.provision()

        # Assert
        self.assertIn("did not return valid JSON", str(caught.exception))

    def test_provision_fails_when_verification_command_fails(self) -> None:
        # Arrange
        driver, _ = self.make_driver(ok(PARALLELS_LISTING), ok(), ok(), failed(stderr=b"info failed"))

        # Act
        with self.assertRaises(CommandFailure):
            driver.provision()

        # Assert
        self.assertTrue(driver._provisioned)

    def test_provision_reconciles_a_failed_clone_and_removes_it(self) -> None:
        # Arrange
        created = b'[{"ID": "new-id", "Name": "ui-run"}]'
        driver, commands_double = self.make_driver(
            ok(PARALLELS_LISTING),
            failed(stderr=b"clone timed out"),
            ok(created),
            ok(),
        )

        # Act
        with self.assertRaises(CommandFailure):
            driver.provision()

        # Assert
        self.assertFalse(driver._provisioned)
        self.assertEqual(commands_double.commands()[-1], ("prlctl", "delete", "new-id"))

    def test_provision_reconciles_after_an_incomplete_clone_listing(self) -> None:
        # Arrange
        created = b'[{"ID": "new-id", "Name": "ui-run"}]'
        clock = FakeClock()
        driver, commands_double = self.make_driver(
            ok(PARALLELS_LISTING),
            failed(stderr=b"clone timed out"),
            ok(PARALLELS_LISTING),
            ok(created),
            ok(),
        )
        driver._sleep = clock.sleep
        driver._clock = clock.clock

        # Act
        with self.assertRaises(CommandFailure):
            driver.provision()

        # Assert
        self.assertEqual(clock.now, 1.0)
        self.assertEqual(commands_double.commands()[-1], ("prlctl", "delete", "new-id"))

    def test_provision_reconciles_a_clone_that_becomes_visible_late(self) -> None:
        # Arrange
        created = b'[{"ID": "new-id", "Name": "ui-run"}]'
        clock = FakeClock()
        driver, commands_double = self.make_driver(
            ok(PARALLELS_LISTING),
            failed(stderr=b"clone timed out"),
            ok(PARALLELS_LISTING),
            ok(PARALLELS_LISTING),
            ok(PARALLELS_LISTING),
            ok(created),
            ok(),
        )
        driver._sleep = clock.sleep
        driver._clock = clock.clock
        driver._clone_visibility_timeout_seconds = 5.0

        # Act
        with self.assertRaises(CommandFailure):
            driver.provision()

        # Assert
        self.assertEqual(clock.now, 3.0)
        self.assertEqual(commands_double.commands()[-1], ("prlctl", "delete", "new-id"))

    def test_provision_leaves_an_unlisted_clone_to_the_operator(self) -> None:
        # Arrange
        clock = FakeClock()
        driver, commands_double = self.make_driver(
            ok(PARALLELS_LISTING),
            failed(stderr=b"clone timed out"),
            ok(PARALLELS_LISTING),
            ok(PARALLELS_LISTING),
            ok(PARALLELS_LISTING),
        )
        driver._sleep = clock.sleep
        driver._clock = clock.clock
        driver._clone_visibility_timeout_seconds = 2.0

        # Act
        with self.assertRaises(CommandFailure):
            driver.provision()

        # Assert
        self.assertEqual(clock.now, 2.0)
        self.assertFalse(driver._provisioned)
        self.assertNotIn("delete", [command[1] for command in commands_double.commands()])

    def test_provision_does_not_delete_a_vm_that_predates_the_attempt(self) -> None:
        # Arrange
        existing = b'[{"ID": "known-id", "Name": "other"}]'
        reused = b'[{"ID": "known-id", "Name": "ui-run"}]'
        driver, commands_double = self.make_driver(
            ok(existing),
            failed(stderr=b"clone timed out"),
            ok(reused),
        )

        # Act
        with self.assertRaises(CommandFailure):
            driver.provision()

        # Assert
        self.assertFalse(driver._provisioned)
        self.assertEqual(commands_double.commands()[-1], ("prlctl", "list", "--all", "--info", "--json"))

    def test_provision_keeps_a_failed_clone_recoverable_when_cleanup_fails(self) -> None:
        # Arrange
        created = b'[{"ID": "new-id", "Name": "ui-run"}]'
        driver, commands_double = self.make_driver(
            ok(PARALLELS_LISTING),
            failed(stderr=b"clone timed out"),
            ok(created),
            failed(stderr=b"delete failed"),
        )

        # Act
        with self.assertRaises(CommandFailure):
            driver.provision()

        # Assert
        self.assertTrue(driver._provisioned)
        self.assertEqual(commands_double.commands()[-1], ("prlctl", "delete", "new-id"))

    def test_provision_keeps_a_failed_clone_recoverable_when_reconciliation_cannot_list(self) -> None:
        # Arrange
        driver, commands_double = self.make_driver(
            ok(PARALLELS_LISTING),
            failed(stderr=b"clone timed out"),
            DriverUnavailableError("listing unavailable"),
        )

        # Act
        with self.assertRaises(CommandFailure):
            driver.provision()

        # Assert
        self.assertFalse(driver._provisioned)
        self.assertEqual(commands_double.commands()[-1], ("prlctl", "list", "--all", "--info", "--json"))

    def test_destroy_uses_the_reconciled_backend_identity(self) -> None:
        # Arrange
        created = b'[{"ID": "new-id", "Name": "ui-run"}]'
        driver, commands_double = self.make_driver(
            ok(PARALLELS_LISTING),
            failed(stderr=b"clone timed out"),
            ok(created),
            failed(stderr=b"delete failed"),
            ok(),
            ok(),
        )
        with self.assertRaises(CommandFailure):
            driver.provision()

        # Act
        driver.destroy()

        # Assert
        self.assertFalse(driver._provisioned)
        self.assertEqual(
            commands_double.commands()[-2:],
            [("prlctl", "stop", "new-id", "--kill"), ("prlctl", "delete", "new-id")],
        )

    def test_start_uses_the_documented_start_command_without_headless_flag(self) -> None:
        # Arrange
        driver, commands_double = self.make_driver(ok())

        # Act
        driver.start()

        # Assert
        self.assertEqual(commands_double.commands(), [("prlctl", "start", "ui-run")])

    def test_exec_defaults_to_the_current_user(self) -> None:
        # Arrange
        driver, commands_double = self.make_driver(ok())

        # Act
        outcome = driver.exec(["npm", "test"], cwd="/repo/plugin", env={"A": "1"}, timeout=12)

        # Assert
        self.assertTrue(outcome.succeeded)
        command_line = shlex.join(
            ["sh", "-c", 'cd /repo/plugin && exec "$@"', "oc-fleet-ui", "env", "A=1", "npm", "test"]
        )
        self.assertEqual(
            commands_double.commands()[0],
            ("prlctl", "exec", "ui-run", "--current-user", command_line),
        )
        self.assertEqual(shlex.split(commands_double.commands()[0][-1])[0:3], ["sh", "-c", 'cd /repo/plugin && exec "$@"'])
        self.assertEqual(commands_double.calls[0].timeout, 12)

    def test_exec_uses_the_configured_user(self) -> None:
        # Arrange
        driver, commands_double = self.make_driver(ok(), user="tester")

        # Act
        driver.exec(["true"])

        # Assert
        self.assertEqual(commands_double.commands()[0], ("prlctl", "exec", "ui-run", "--user", "tester", "true"))

    def test_exec_root_uses_the_root_user(self) -> None:
        # Arrange
        driver, commands_double = self.make_driver(ok())

        # Act
        driver.exec_root(["id", "-u"])

        # Assert
        self.assertEqual(
            commands_double.commands()[0],
            ("prlctl", "exec", "ui-run", "--current-user", "sudo -n id -u"),
        )

    def test_exec_preserves_shell_payload_boundaries_for_the_guest(self) -> None:
        # Arrange
        driver, commands_double = self.make_driver(ok())
        payload = 'printf "%s\\n" "a b"'

        # Act
        driver.exec(["sh", "-c", payload])

        # Assert
        command_line = commands_double.commands()[0][-1]
        self.assertEqual(shlex.split(command_line), ["sh", "-c", payload])

    def test_copy_in_streams_a_tar_archive(self) -> None:
        # Arrange
        directory = self.make_temp()
        (directory / "file.txt").write_text("payload", encoding="utf-8")
        driver, commands_double = self.make_driver(ok())

        # Act
        driver.copy_in(directory, "/guest/repo", excludes=(".git",))

        # Assert
        self.assertIn(b"file.txt", commands_double.calls[0].stdin or b"")
        script = "mkdir -p /guest/repo && tar -C /guest/repo -x -f -"
        self.assertEqual(
            commands_double.commands()[0],
            ("prlctl", "exec", "ui-run", "--current-user", shlex.join(["sh", "-c", script])),
        )

    def test_copy_in_reports_failure_without_a_destination_side_effect(self) -> None:
        # Arrange
        directory = self.make_temp()
        (directory / "file.txt").write_text("payload", encoding="utf-8")
        destination = directory / "guest-repo"
        driver, commands_double = self.make_driver(failed())

        # Act
        with self.assertRaises(CommandFailure):
            driver.copy_in(directory, str(destination))

        # Assert
        self.assertEqual(len(commands_double.calls), 1)
        self.assertFalse(destination.exists())
        self.assertEqual((directory / "file.txt").read_text(encoding="utf-8"), "payload")

    def test_copy_out_extracts_into_the_approved_root(self) -> None:
        # Arrange
        root = self.make_temp()
        driver, _ = self.make_driver(ok(make_tar([("file.txt", b"payload")])))

        # Act
        driver.copy_out("/guest/evidence", root / "artifacts" / "e2e", root=root)

        # Assert
        self.assertEqual((root / "artifacts" / "e2e" / "file.txt").read_text(encoding="utf-8"), "payload")

    def test_copy_out_reports_failure(self) -> None:
        # Arrange
        root = self.make_temp()
        driver, _ = self.make_driver(failed())

        # Act
        with self.assertRaises(CommandFailure):
            driver.copy_out("/guest/evidence", root / "e2e", root=root)

        # Assert
        self.assertFalse((root / "e2e").exists())

    def test_destroy_stops_and_deletes_the_clone(self) -> None:
        # Arrange
        driver, commands_double = self.make_driver(
            ok(PARALLELS_LISTING),
            ok(),
            ok(),
            ok(json.dumps(healthy_info()).encode()),
            ok(),
            ok(),
        )
        driver.provision()

        # Act
        driver.destroy()

        # Assert
        self.assertEqual(
            commands_double.commands()[-2:],
            [("prlctl", "stop", "ui-run", "--kill"), ("prlctl", "delete", "ui-run")],
        )
        self.assertFalse(driver._provisioned)

    def test_destroy_keeps_the_driver_provisioned_when_delete_fails(self) -> None:
        # Arrange
        driver, commands_double = self.make_driver(
            ok(PARALLELS_LISTING),
            ok(),
            ok(),
            ok(json.dumps(healthy_info()).encode()),
            ok(),
            failed(stderr=b"delete failed"),
        )
        driver.provision()

        # Act
        with self.assertRaises(CommandFailure):
            driver.destroy()

        # Assert
        self.assertTrue(driver._provisioned)
        self.assertEqual(commands_double.commands()[-1], ("prlctl", "delete", "ui-run"))

    def test_destroy_is_a_no_op_before_provisioning(self) -> None:
        # Arrange
        driver, commands_double = self.make_driver()

        # Act
        driver.destroy()

        # Assert
        self.assertEqual(commands_double.commands(), [])

    def test_wait_until_ready_polls_until_the_probe_succeeds(self) -> None:
        # Arrange
        clock = FakeClock()
        commands_double = CommandScript([failed(), ok()])
        driver = ParallelsDriver(
            commands_double,
            base_vm="template",
            vm_name="ui-run",
            ready_timeout_seconds=5,
            poll_interval_seconds=1,
            sleep=clock.sleep,
            clock=clock.clock,
        )

        # Act
        driver.wait_until_ready()

        # Assert
        self.assertEqual(clock.now, 1.0)

    def test_wait_until_ready_times_out(self) -> None:
        # Arrange
        clock = FakeClock()
        commands_double = CommandScript([failed(stderr=b"not ready")] * 10)
        driver = ParallelsDriver(
            commands_double,
            base_vm="template",
            vm_name="ui-run",
            ready_timeout_seconds=2,
            poll_interval_seconds=1,
            sleep=clock.sleep,
            clock=clock.clock,
        )

        # Act
        with self.assertRaises(DriverUnavailableError) as caught:
            driver.wait_until_ready()

        # Assert
        self.assertIn("did not become ready", str(caught.exception))

    def test_wait_until_ready_reports_transport_errors(self) -> None:
        # Arrange
        clock = FakeClock()
        commands_double = CommandScript([DriverUnavailableError("no tools")] * 10)
        driver = ParallelsDriver(
            commands_double,
            base_vm="template",
            vm_name="ui-run",
            ready_timeout_seconds=2,
            poll_interval_seconds=1,
            sleep=clock.sleep,
            clock=clock.clock,
        )

        # Act
        with self.assertRaises(DriverUnavailableError) as caught:
            driver.wait_until_ready()

        # Assert
        self.assertIn("no tools", str(caught.exception))


# ---------------------------------------------------------------------------
# QEMU adapter
# ---------------------------------------------------------------------------


    def test_destroy_attempts_deletion_when_stop_fails(self) -> None:
        # Arrange
        driver, commands_double = self.make_driver(
            ok(PARALLELS_LISTING),
            ok(),
            ok(),
            ok(json.dumps(healthy_info()).encode()),
            CommandFailure("prlctl stop timed out", result(124)),
            ok(),
        )
        driver.provision()

        # Act
        driver.destroy()

        # Assert
        self.assertFalse(driver._provisioned)
        self.assertEqual(commands_double.commands()[-1], ("prlctl", "delete", "ui-run"))


class QemuSettingTests(unittest.TestCase):
    def test_accepts_a_structured_machine_setting(self) -> None:
        # Act
        value = validate_qemu_setting("machine", "virt,highmem=on")

        # Assert
        self.assertEqual(value, "virt,highmem=on")

    def test_accepts_the_accelerated_apple_silicon_machine_setting(self) -> None:
        # Act
        value = validate_qemu_setting("machine", "virt,accel=hvf")

        # Assert
        self.assertEqual(value, "virt,accel=hvf")

    def test_accepts_an_absent_setting(self) -> None:
        # Act
        value = validate_qemu_setting("cpu", None)

        # Assert
        self.assertIsNone(value)

    def test_rejects_an_empty_setting(self) -> None:
        # Act
        with self.assertRaises(UiVmError) as caught:
            validate_qemu_setting("cpu", "   ")

        # Assert
        self.assertIn("must not be empty", str(caught.exception))

    def test_rejects_a_setting_that_looks_like_an_option(self) -> None:
        # Act
        with self.assertRaises(UiVmError) as caught:
            validate_qemu_setting("machine", "-display gtk")

        # Assert
        self.assertIn("must not start with", str(caught.exception))

    def test_rejects_a_setting_with_shell_characters(self) -> None:
        # Act
        with self.assertRaises(UiVmError) as caught:
            validate_qemu_setting("machine", "virt;rm -rf /")

        # Assert
        self.assertIn("characters that are not allowed", str(caught.exception))


class QemuDriverTests(TempMixin, unittest.TestCase):
    def make_driver(
        self,
        *results: CommandResult | Exception,
        handle: FakeProcessHandle | None = None,
        process_error: Exception | None = None,
        machine: str | None = None,
        cpu: str | None = None,
        firmware: Path | None = None,
        log_path: Path | None = None,
    ) -> tuple[QemuDriver, CommandScript, FakeProcesses, Path]:
        base_directory = self.make_temp()
        base = base_directory / "base.qcow2"
        base.write_bytes(b"base")
        key = base_directory / "id_ed25519"
        key.write_text("key", encoding="utf-8")
        commands_double = CommandScript(results)
        processes = FakeProcesses(handle, process_error)
        driver = QemuDriver(
            commands_double,
            processes,
            base_image=base,
            overlay_path=base_directory / "overlay.qcow2",
            pid_path=base_directory / "qemu.pid",
            log_path=log_path,
            vm_name="ui-run",
            qemu_binary="qemu-system-aarch64",
            ssh_user="ocfleet",
            ssh_key=key,
            machine=machine,
            cpu=cpu,
            firmware=firmware,
            ready_timeout_seconds=5,
            poll_interval_seconds=1,
            port_allocator=lambda: 2222,
            stop_timeout_seconds=5,
        )
        return driver, commands_double, processes, base_directory

    def provisioned(self, *results: CommandResult | Exception, **kwargs) -> tuple[QemuDriver, CommandScript, FakeProcesses, Path]:
        driver, commands_double, processes, directory = self.make_driver(ok(), *results, **kwargs)
        driver.provision()
        return driver, commands_double, processes, directory

    def started(self, *results: CommandResult | Exception, **kwargs) -> tuple[QemuDriver, CommandScript, FakeProcesses, Path]:
        """Provision and start a guest whose endpoint has already been pinned."""
        driver, commands_double, processes, directory = self.provisioned(*results, **kwargs)
        driver.start()
        (directory / "qemu.known_hosts").write_bytes(b"pinned\n")
        return driver, commands_double, processes, directory

    def test_free_tcp_port_returns_a_loopback_port(self) -> None:
        # Act
        port = free_tcp_port()

        # Assert
        self.assertGreater(port, 0)
        self.assertLess(port, 65536)

    def test_init_validates_the_machine_setting(self) -> None:
        # Act
        with self.assertRaises(UiVmError) as caught:
            self.make_driver(machine="-display")

        # Assert
        self.assertIn("must not start with", str(caught.exception))

    def test_check_reports_a_missing_base_image(self) -> None:
        # Arrange
        driver, _, _, directory = self.make_driver()
        driver._base_image = directory / "missing.qcow2"

        # Act
        status = driver.check()

        # Assert
        self.assertFalse(status.available)
        self.assertIn("base image", status.detail)

    def test_check_reports_a_missing_ssh_key(self) -> None:
        # Arrange
        driver, _, _, directory = self.make_driver()
        driver._ssh_key = directory / "missing-key"

        # Act
        status = driver.check()

        # Assert
        self.assertFalse(status.available)
        self.assertIn("SSH key", status.detail)

    def test_check_reports_missing_firmware(self) -> None:
        # Arrange
        directory = self.make_temp()
        driver, _, _, _ = self.make_driver(firmware=directory / "missing.fd")

        # Act
        status = driver.check()

        # Assert
        self.assertFalse(status.available)
        self.assertIn("firmware", status.detail)

    def test_check_reports_a_failed_binary_probe(self) -> None:
        # Arrange
        driver, _, _, _ = self.make_driver(failed(stderr=b"no qemu"))

        # Act
        status = driver.check()

        # Assert
        self.assertFalse(status.available)
        self.assertIn("no qemu", status.detail)

    def test_check_reports_a_missing_binary(self) -> None:
        # Arrange
        driver, _, _, _ = self.make_driver(DriverUnavailableError("missing binary"))

        # Act
        status = driver.check()

        # Assert
        self.assertFalse(status.available)

    def test_check_reports_the_qemu_version(self) -> None:
        # Arrange
        driver, _, _, _ = self.make_driver(ok(), ok(b"QEMU emulator version 9\n"))

        # Act
        status = driver.check()

        # Assert
        self.assertTrue(status.available)
        self.assertIn("QEMU emulator version 9", status.detail)

    def test_check_tolerates_empty_version_output(self) -> None:
        # Arrange
        driver, _, _, _ = self.make_driver(ok(), ok(b""))

        # Act
        status = driver.check()

        # Assert
        self.assertTrue(status.available)
        self.assertIn("qemu-system-aarch64", status.detail)

    def test_provision_creates_an_overlay_from_the_absolute_base(self) -> None:
        # Arrange
        driver, commands_double, _, directory = self.make_driver(ok())
        (directory / "overlay.qcow2").write_bytes(b"stale")
        (directory / "qemu.pid").write_text("1", encoding="utf-8")

        # Act
        driver.provision()

        # Assert
        command = commands_double.commands()[0]
        self.assertEqual(command[0], "qemu-img")
        self.assertEqual(command[1], "create")
        self.assertEqual(Path(command[-1]), directory / "overlay.qcow2")
        self.assertFalse((directory / "overlay.qcow2").exists())
        self.assertFalse((directory / "qemu.pid").exists())

    def test_provision_clears_a_stale_qemu_log(self) -> None:
        # Arrange
        directory = self.make_temp()
        log_path = directory / "qemu.log"
        log_path.write_text("old", encoding="utf-8")
        driver, _, _, _ = self.make_driver(ok(), log_path=log_path)

        # Act
        driver.provision()

        # Assert
        self.assertFalse(log_path.exists())

    def test_provision_reports_overlay_creation_failure(self) -> None:
        # Arrange
        driver, _, _, _ = self.make_driver(failed(stderr=b"cannot create"))

        # Act
        with self.assertRaises(CommandFailure):
            driver.provision()

        # Assert
        # The overlay is owned before qemu-img runs so a partial file from the
        # failed create is still cleaned up by teardown.
        self.assertTrue(driver._provisioned)

    def test_destroy_cleans_a_partial_overlay_after_a_failed_create(self) -> None:
        # Arrange
        driver, _, _, directory = self.make_driver(failed(stderr=b"cannot create"))
        with self.assertRaises(CommandFailure):
            driver.provision()
        (directory / "overlay.qcow2").write_bytes(b"partial")

        # Act
        driver.destroy()

        # Assert
        self.assertFalse((directory / "overlay.qcow2").exists())
        self.assertFalse(driver._provisioned)

    def test_start_requires_provisioning(self) -> None:
        # Arrange
        driver, _, _, _ = self.make_driver()

        # Act
        with self.assertRaises(UiVmError) as caught:
            driver.start()

        # Assert
        self.assertIn("provisioned", str(caught.exception))

    def test_start_runs_qemu_in_the_foreground_with_structured_settings(self) -> None:
        # Arrange
        firmware = self.make_temp() / "firmware.fd"
        firmware.write_bytes(b"firmware")
        driver, _, processes, directory = self.provisioned(machine="virt", cpu="host", firmware=firmware)

        # Act
        driver.start()

        # Assert
        argv = processes.starts[0].argv
        self.assertNotIn("-daemonize", argv)
        self.assertEqual(argv[argv.index("-display") + 1], "none")
        self.assertEqual(argv[argv.index("-machine") + 1], "virt")
        self.assertEqual(argv[argv.index("-cpu") + 1], "host")
        self.assertEqual(argv[argv.index("-bios") + 1], str(firmware))
        self.assertEqual(argv[argv.index("-pidfile") + 1], str(directory / "qemu.pid"))
        self.assertEqual(argv[argv.index("-netdev") + 1], "user,id=net0,hostfwd=tcp:127.0.0.1:2222-:22")
        self.assertEqual(processes.starts[0].log_path, None)

    def test_start_reports_a_process_launch_failure(self) -> None:
        # Arrange
        directory = self.make_temp()
        driver, _, _, _ = self.provisioned(
            process_error=OSError("cannot exec"),
            log_path=directory / "qemu.log",
        )

        # Act
        with self.assertRaises(UiVmError) as caught:
            driver.start()

        # Assert
        message = str(caught.exception)
        self.assertIn("could not start", message)
        self.assertIn(str(directory / "qemu.log"), message)
        self.assertIn("removed with the guest on teardown", message)
        self.assertNotIn("was kept", message)

    def test_start_reports_a_launch_failure_without_a_configured_log(self) -> None:
        # Arrange
        driver, _, _, _ = self.provisioned(process_error=OSError("cannot exec"))

        # Act
        with self.assertRaises(UiVmError) as caught:
            driver.start()

        # Assert
        self.assertIn("no QEMU log path was configured", str(caught.exception))

    def test_start_preserves_a_missing_executable_error(self) -> None:
        # Arrange
        driver, _, _, _ = self.provisioned(process_error=DriverUnavailableError("missing qemu"))

        # Act
        with self.assertRaises(DriverUnavailableError):
            driver.start()

        # Assert
        self.assertFalse(driver._started)

    def test_exec_requires_provisioning(self) -> None:
        # Arrange
        driver, _, _, _ = self.make_driver()

        # Act
        with self.assertRaises(UiVmError) as caught:
            driver.exec(["true"])

        # Assert
        self.assertIn("provisioned", str(caught.exception))

    def test_exec_refuses_before_the_guest_process_starts(self) -> None:
        # Arrange
        driver, _, _, _ = self.provisioned()

        # Act
        with self.assertRaises(UiVmError) as caught:
            driver.exec(["true"])

        # Assert
        self.assertIn("guest is not running", str(caught.exception))

    def test_exec_builds_an_ssh_command_with_cwd_and_environment(self) -> None:
        # Arrange
        driver, commands_double, _, _ = self.started(ok())

        # Act
        driver.exec(["npm", "test"], cwd="/repo/plugin", env={"A": "1"}, timeout=7)

        # Assert
        command = commands_double.commands()[-1]
        self.assertEqual(command[0], "ssh")
        self.assertIn("BatchMode=yes", command)
        self.assertIn("/dev/null", command)
        self.assertIn("StrictHostKeyChecking=yes", command)
        self.assertIn("ControlMaster=no", command)
        self.assertIn("ocfleet@127.0.0.1", command)
        self.assertIn("cd /repo/plugin", command[-1])
        self.assertEqual(commands_double.calls[-1].timeout, 7)

    def test_exec_root_wraps_the_command_with_sudo(self) -> None:
        # Arrange
        driver, commands_double, _, _ = self.started(ok())

        # Act
        driver.exec_root(["id", "-u"])

        # Assert
        remote = commands_double.commands()[-1][-1]
        self.assertTrue(remote.startswith("sudo -n sh -c "))
        self.assertIn("id -u", remote)

    def test_copy_in_streams_a_tar_archive(self) -> None:
        # Arrange
        directory = self.make_temp()
        (directory / "file.txt").write_text("payload", encoding="utf-8")
        driver, commands_double, _, _ = self.started(ok())

        # Act
        driver.copy_in(directory, "/guest/repo")

        # Assert
        self.assertIn(b"file.txt", commands_double.calls[-1].stdin or b"")
        self.assertIn("mkdir -p /guest/repo && tar", commands_double.commands()[-1][-1])

    def test_copy_in_reports_failure(self) -> None:
        # Arrange
        directory = self.make_temp()
        (directory / "file.txt").write_text("payload", encoding="utf-8")
        driver, _, _, _ = self.started(failed())

        # Act
        with self.assertRaises(CommandFailure) as caught:
            driver.copy_in(directory, "/guest/repo")

        # Assert
        self.assertIn("copy", caught.exception.action)

    def test_copy_out_extracts_into_the_approved_root(self) -> None:
        # Arrange
        root = self.make_temp()
        driver, _, _, _ = self.started(ok(make_tar([("file.txt", b"payload")])))

        # Act
        driver.copy_out("/guest/evidence", root / "artifacts" / "e2e", root=root)

        # Assert
        self.assertEqual((root / "artifacts" / "e2e" / "file.txt").read_text(encoding="utf-8"), "payload")

    def test_copy_out_reports_failure(self) -> None:
        # Arrange
        root = self.make_temp()
        driver, _, _, _ = self.started(failed())

        # Act
        with self.assertRaises(CommandFailure) as caught:
            driver.copy_out("/guest/evidence", root / "e2e", root=root)

        # Assert
        self.assertIn("copy", caught.exception.action)

    def test_copy_out_propagates_extraction_policy_errors(self) -> None:
        # Arrange
        root = self.make_temp()
        (root / "e2e").symlink_to(self.make_temp(), target_is_directory=True)
        driver, _, _, _ = self.started(ok(make_tar([("file.txt", b"payload")])))

        # Act
        with self.assertRaises(UiVmError) as caught:
            driver.copy_out("/guest/evidence", root / "e2e", root=root)

        # Assert
        self.assertIn("symlinked destination component", str(caught.exception))

    def test_destroy_is_a_no_op_before_provisioning(self) -> None:
        # Arrange
        driver, _, processes, _ = self.make_driver()

        # Act
        driver.destroy()

        # Assert
        self.assertEqual(processes.starts, [])

    def test_destroy_removes_recovery_files_when_the_child_already_exited(self) -> None:
        # Arrange
        handle = FakeProcessHandle(polls=(0,))
        driver, _, _, directory = self.provisioned(handle=handle)
        driver.start()
        overlay = directory / "overlay.qcow2"
        pid = directory / "qemu.pid"
        overlay.write_bytes(b"overlay")
        pid.write_text("42", encoding="utf-8")

        # Act
        driver.destroy()

        # Assert
        self.assertFalse(overlay.exists())
        self.assertFalse(pid.exists())
        self.assertEqual(handle.terminated, 0)

    def test_destroy_removes_files_when_the_guest_was_never_started(self) -> None:
        # Arrange
        driver, _, processes, directory = self.provisioned()
        (directory / "overlay.qcow2").write_bytes(b"overlay")
        (directory / "qemu.pid").write_text("42", encoding="utf-8")

        # Act
        driver.destroy()

        # Assert
        self.assertEqual(processes.starts, [])
        self.assertFalse((directory / "overlay.qcow2").exists())
        self.assertFalse((directory / "qemu.pid").exists())

    def test_destroy_removes_the_qemu_log(self) -> None:
        # Arrange
        log_path = self.make_temp() / "qemu.log"
        driver, _, _, _ = self.provisioned(log_path=log_path)
        log_path.write_text("qemu output", encoding="utf-8")

        # Act
        driver.destroy()

        # Assert
        self.assertFalse(log_path.exists())

    def test_destroy_terminates_and_waits_for_the_owned_child(self) -> None:
        # Arrange
        handle = FakeProcessHandle(polls=(None,), waits=(0,))
        driver, _, _, directory = self.provisioned(handle=handle)
        driver.start()
        (directory / "overlay.qcow2").write_bytes(b"overlay")
        (directory / "qemu.pid").write_text("42", encoding="utf-8")

        # Act
        driver.destroy()

        # Assert
        self.assertEqual(handle.terminated, 1)
        self.assertEqual(handle.killed, 0)
        self.assertEqual(handle.waits, [5])

    def test_destroy_forces_a_child_that_does_not_stop(self) -> None:
        # Arrange
        handle = FakeProcessHandle(polls=(None,), waits=(None, 0))
        driver, _, _, directory = self.provisioned(handle=handle)
        driver.start()
        (directory / "overlay.qcow2").write_bytes(b"overlay")

        # Act
        driver.destroy()

        # Assert
        self.assertEqual(handle.killed, 1)

    def test_destroy_keeps_recovery_files_when_the_child_survives_a_forced_kill(self) -> None:
        # Arrange
        handle = FakeProcessHandle(polls=(None,), waits=(None, None))
        driver, _, _, directory = self.provisioned(handle=handle)
        driver.start()
        (directory / "overlay.qcow2").write_bytes(b"overlay")
        (directory / "qemu.pid").write_text("42", encoding="utf-8")

        # Act
        with self.assertRaises(UiVmError) as caught:
            driver.destroy()

        # Assert
        self.assertIn("still running", str(caught.exception))
        self.assertTrue((directory / "overlay.qcow2").exists())
        self.assertTrue((directory / "qemu.pid").exists())

    def test_destroy_treats_a_process_that_already_exited_as_gone(self) -> None:
        # Arrange
        handle = FakeProcessHandle(polls=(None,), terminate_error=ProcessLookupError())
        driver, _, _, directory = self.provisioned(handle=handle)
        driver.start()
        (directory / "overlay.qcow2").write_bytes(b"overlay")

        # Act
        driver.destroy()

        # Assert
        self.assertFalse((directory / "overlay.qcow2").exists())

    def test_destroy_keeps_recovery_files_when_signalling_fails(self) -> None:
        # Arrange
        handle = FakeProcessHandle(polls=(None,), terminate_error=OSError("permission denied"))
        driver, _, _, directory = self.provisioned(handle=handle)
        driver.start()
        (directory / "overlay.qcow2").write_bytes(b"overlay")

        # Act
        with self.assertRaises(UiVmError) as caught:
            driver.destroy()

        # Assert
        self.assertIn("could not be stopped", str(caught.exception))
        self.assertTrue((directory / "overlay.qcow2").exists())

    def test_destroy_reports_unremovable_recovery_files(self) -> None:
        # Arrange
        handle = FakeProcessHandle(polls=(0,))
        driver, _, _, directory = self.provisioned(handle=handle)
        driver.start()
        overlay = directory / "overlay.qcow2"
        overlay.mkdir()

        # Act
        with self.assertRaises(UiVmError) as caught:
            driver.destroy()

        # Assert
        self.assertIn("recovery files could not be removed", str(caught.exception))

    def wait_ready(
        self,
        *results: CommandResult | Exception,
        handle: FakeProcessHandle | None = None,
    ) -> tuple[QemuDriver, CommandScript, FakeProcesses, Path]:
        driver, commands_double, processes, directory = self.make_driver(ok(), *results, handle=handle)
        driver.provision()
        driver.start()
        return driver, commands_double, processes, directory

    def test_wait_until_ready_verifies_the_owned_forward_and_pins_the_host_key(self) -> None:
        # Arrange
        clock = FakeClock()
        driver, commands_double, _, directory = self.wait_ready(
            *qemu_endpoint_results(), failed(), ok()
        )
        driver._sleep = clock.sleep
        driver._clock = clock.clock
        driver._poll_interval_seconds = 1

        # Act
        driver.wait_until_ready()

        # Assert
        self.assertEqual(clock.now, 1.0)
        self.assertEqual((directory / "qemu.known_hosts").read_bytes(), HOST_KEY_LINE)
        probe = commands_double.commands()[-1]
        self.assertEqual(probe[0], "ssh")
        self.assertIn("/dev/null", probe)
        self.assertIn("StrictHostKeyChecking=yes", probe)
        self.assertIn(f"UserKnownHostsFile={directory / 'qemu.known_hosts'}", probe)
        self.assertIn("ControlMaster=no", probe)
        verification = [call.argv[0] for call in commands_double.calls if call.argv[0] in ("lsof", "ssh-keyscan")]
        self.assertEqual(verification, ["lsof", "ssh-keyscan", "lsof"])

    def test_wait_until_ready_retries_until_the_owned_forward_appears(self) -> None:
        # Arrange
        clock = FakeClock()
        driver, commands_double, _, _ = self.wait_ready(failed(stderr=b"no listener"), *qemu_endpoint_results(), ok())
        driver._sleep = clock.sleep
        driver._clock = clock.clock
        driver._poll_interval_seconds = 1

        # Act
        driver.wait_until_ready()

        # Assert
        self.assertEqual(clock.now, 1.0)
        self.assertEqual(len([call for call in commands_double.calls if call.argv[0] == "lsof"]), 3)

    def test_wait_until_ready_times_out_when_the_owned_forward_never_appears(self) -> None:
        # Arrange
        clock = FakeClock()
        driver, _, _, _ = self.wait_ready(*([failed(stderr=b"no listener")] * 2))
        driver._sleep = clock.sleep
        driver._clock = clock.clock
        driver._poll_interval_seconds = 1
        driver._ready_timeout_seconds = 2

        # Act
        with self.assertRaises(DriverUnavailableError) as caught:
            driver.wait_until_ready()

        # Assert
        self.assertIn("not owned by the started QEMU process", str(caught.exception))

    def test_wait_until_ready_times_out_when_the_host_key_cannot_be_scanned(self) -> None:
        # Arrange
        clock = FakeClock()
        driver, _, _, _ = self.wait_ready(
            ok(LISTEN_LINE),
            failed(stderr=b"scan failed"),
            ok(LISTEN_LINE),
            failed(stderr=b"scan failed"),
        )
        driver._sleep = clock.sleep
        driver._clock = clock.clock
        driver._poll_interval_seconds = 1
        driver._ready_timeout_seconds = 2

        # Act
        with self.assertRaises(DriverUnavailableError) as caught:
            driver.wait_until_ready()

        # Assert
        self.assertIn("could not read the disposable guest host key", str(caught.exception))

    def test_wait_until_ready_times_out_when_the_owned_process_exited(self) -> None:
        # Arrange
        clock = FakeClock()
        driver, _, _, _ = self.wait_ready(handle=FakeProcessHandle(polls=(1,)))
        driver._sleep = clock.sleep
        driver._clock = clock.clock
        driver._poll_interval_seconds = 1
        driver._ready_timeout_seconds = 2

        # Act
        with self.assertRaises(DriverUnavailableError) as caught:
            driver.wait_until_ready()

        # Assert
        self.assertIn("exited with code 1", str(caught.exception))

    def test_wait_until_ready_rejects_a_guest_that_was_not_started(self) -> None:
        # Arrange
        clock = FakeClock()
        driver, _, _, _ = self.make_driver()
        driver._sleep = clock.sleep
        driver._clock = clock.clock
        driver._poll_interval_seconds = 1
        driver._ready_timeout_seconds = 2

        # Act
        with self.assertRaises(DriverUnavailableError) as caught:
            driver.wait_until_ready()

        # Assert
        self.assertIn("has not been started", str(caught.exception))

    def test_wait_until_ready_reports_transport_errors(self) -> None:
        # Arrange
        clock = FakeClock()
        driver, _, _, _ = self.wait_ready(
            *qemu_endpoint_results(),
            DriverUnavailableError("no ssh"),
            DriverUnavailableError("no ssh"),
        )
        driver._sleep = clock.sleep
        driver._clock = clock.clock
        driver._poll_interval_seconds = 1
        driver._ready_timeout_seconds = 2

        # Act
        with self.assertRaises(DriverUnavailableError) as caught:
            driver.wait_until_ready()

        # Assert
        self.assertIn("no ssh", str(caught.exception))

    def test_verify_endpoint_refuses_when_the_listener_is_lost_during_the_key_scan(self) -> None:
        # Arrange
        driver, _, _, directory = self.wait_ready(
            ok(LISTEN_LINE),
            ok(HOST_KEY_LINE),
            failed(stderr=b"listener gone"),
        )

        # Act
        with self.assertRaises(UiVmError) as caught:
            driver._verify_endpoint()

        # Assert
        self.assertIn("not owned by the started QEMU process", str(caught.exception))
        self.assertFalse((directory / "qemu.known_hosts").exists())

    def test_exec_requires_a_pinned_guest_host_key(self) -> None:
        # Arrange
        driver, _, _, _ = self.wait_ready()

        # Act
        with self.assertRaises(UiVmError) as caught:
            driver.exec(["true"])

        # Assert
        self.assertIn("before the disposable guest host key is pinned", str(caught.exception))

    def test_exec_refuses_after_the_owned_process_exited(self) -> None:
        # Arrange
        handle = FakeProcessHandle(polls=(None, None, None, 9))
        driver, _, _, _ = self.wait_ready(*qemu_endpoint_results(), ok(), handle=handle)
        driver.wait_until_ready()

        # Act
        with self.assertRaises(UiVmError) as caught:
            driver.exec(["true"])

        # Assert
        self.assertIn("exited with code 9", str(caught.exception))


class QemuDriverContractTests(DriverContract, TempMixin, unittest.TestCase):
    """The QEMU adapter and the in-memory driver pass the same contract cases."""

    def make_driver(self, *results: CommandResult | Exception) -> QemuDriver:
        directory = self.make_temp()
        base = directory / "base.qcow2"
        base.write_bytes(b"base")
        key = directory / "id_ed25519"
        key.write_text("key", encoding="utf-8")
        self.commands = CommandScript(results)
        self.processes = FakeProcesses()
        return QemuDriver(
            self.commands,
            self.processes,
            base_image=base,
            overlay_path=directory / "overlay.qcow2",
            pid_path=directory / "qemu.pid",
            vm_name="ui-run",
            qemu_binary="qemu-system-aarch64",
            ssh_user="ocfleet",
            ssh_key=key,
            ready_timeout_seconds=6,
            poll_interval_seconds=1,
            port_allocator=lambda: 2222,
            stop_timeout_seconds=5,
        )

    @staticmethod
    def endpoint_results() -> list[CommandResult]:
        return qemu_endpoint_results()

    def make_unavailable(self) -> QemuDriver:
        driver = self.make_driver()
        self.commands.queue(DriverUnavailableError("qemu is not installed"))
        return driver

    def make_unprovisioned(self) -> QemuDriver:
        driver = self.make_driver()
        self.commands.queue(ok(), ok(b"QEMU emulator version 9\n"))
        return driver

    def make_started(self, *results: CommandResult | Exception) -> QemuDriver:
        driver = self.make_driver()
        self.commands.queue(ok(), *self.endpoint_results(), *results)
        driver.provision()
        driver.start()
        return driver

    def make_ready(self, *results: CommandResult | Exception) -> QemuDriver:
        driver = self.make_driver()
        self.commands.queue(ok(), *self.endpoint_results(), ok(), *results)
        driver.provision()
        driver.start()
        driver.wait_until_ready()
        return driver

    def ready_probe_count(self, driver: QemuDriver) -> int:
        return len(
            [
                argv
                for argv in self.commands.commands()
                if argv[0] == "ssh" and argv[-1] == "true"
            ]
        )

    def teardown_count(self, driver: QemuDriver) -> int:
        return self.processes.handle.terminated

    def is_provisioned(self, driver: QemuDriver) -> bool:
        return driver._provisioned

    def assert_exec_request(
        self,
        driver: QemuDriver,
        argv: Sequence[str],
        cwd: str | None,
        env: Mapping[str, str] | None,
    ) -> None:
        expected = guest.guest_shell_command(argv, cwd=cwd, env=env)
        self.assertEqual(self.commands.commands()[-1][0], "ssh")
        self.assertEqual(self.commands.commands()[-1][-1], expected)

    def assert_root_request(self, driver: QemuDriver, argv: Sequence[str]) -> None:
        expected = f"sudo -n sh -c {shlex.quote(guest.guest_shell_command(argv))}"
        self.assertEqual(self.commands.commands()[-1][0], "ssh")
        self.assertEqual(self.commands.commands()[-1][-1], expected)


# ---------------------------------------------------------------------------
# Runner orchestration
# ---------------------------------------------------------------------------


def channel_queues(
    *,
    root_uid: CommandResult | Exception | None = None,
    launch: CommandResult | Exception | None = None,
    user_uid: CommandResult | Exception | None = None,
    node: CommandResult | Exception | None = None,
) -> tuple[list[CommandResult | Exception], list[CommandResult | Exception]]:
    return (
        [
            ok(b"501\n") if user_uid is None else user_uid,
            ok(b"/usr/local/bin/node\n") if node is None else node,
        ],
        [
            ok(b"0\n") if root_uid is None else root_uid,
            ok() if launch is None else launch,
        ],
    )


class RunnerTests(TempMixin, unittest.TestCase):
    def make_paths(self) -> tuple[Path, Path]:
        base = self.make_temp()
        workspace = base / "workspace"
        workspace.mkdir()
        artifacts = base / "evidence"
        return workspace, artifacts

    def run_happy(
        self,
        *,
        config: UiVmConfig | None = None,
        exec_results: Sequence[CommandResult | Exception] | None = None,
        root_results: Sequence[CommandResult | Exception] | None = None,
        **driver_kwargs,
    ) -> tuple[int, FakeVmDriver, Path]:
        workspace, artifacts = self.make_paths()
        actual_exec, actual_root = channel_queues()
        actual_exec.extend(exec_results or [ok(), ok()])
        actual_root.extend(root_results or [])
        driver = FakeVmDriver(
            exec_results=actual_exec,
            root_results=actual_root,
            **driver_kwargs,
        )
        runner_object = UiVmRunner(driver, guest_root="/tmp/oc-fleet-ui", run_id_factory=lambda: "run-1")
        exit_code = runner_object.run(config or make_config(workspace, artifacts))
        return exit_code, driver, artifacts

    def test_guest_ui_env_names_the_live_channel_and_run(self) -> None:
        # Act
        env = guest_ui_env("run-1")

        # Assert
        self.assertEqual(env["OC_FLEET_UI_ISOLATION"], "vm")
        self.assertEqual(env["OC_FLEET_UI_ISOLATION_CHANNEL"], CHANNEL_SOCKET)
        self.assertEqual(env["OC_FLEET_UI_ISOLATION_RUN"], "run-1")
        self.assertEqual(env["OC_FLEET_E2E_KEEP_ARTIFACTS"], "1")

    def test_default_run_id_is_a_stable_run_name(self) -> None:
        # Act
        run_id = default_run_id()

        # Assert
        self.assertRegex(run_id, r"^run-\d+-\d+$")

    def test_run_provisions_starts_copies_attests_runs_and_destroys(self) -> None:
        # Arrange
        workspace, artifacts = self.make_paths()
        exec_results, root_results = channel_queues()
        exec_results.extend([ok(), ok()])
        driver = FakeVmDriver(exec_results=exec_results, root_results=root_results)
        logger_lines: list[str] = []
        runner_object = UiVmRunner(
            driver,
            guest_root="/tmp/oc-fleet-ui",
            run_id_factory=lambda: "run-1",
            logger=logger_lines.append,
        )
        config = make_config(
            workspace,
            artifacts,
            setup_suites=(Suite("install", ("npm", "ci")),),
            test_suites=(Suite("e2e", ("npm", "run", "test:e2e")),),
        )

        # Act
        exit_code = runner_object.run(config)

        # Assert
        self.assertEqual(exit_code, 0)
        self.assertEqual((driver.provisioned, driver.started, driver.destroyed), (1, 1, 1))
        self.assertEqual(driver.copy_ins[0][0], Path(os.path.realpath(workspace)))
        self.assertEqual(driver.copy_ins[0][1], "/tmp/oc-fleet-ui/run-1/repo")
        suite_calls = [call for call in driver.executed if call.argv[:2] == ("npm", "ci") or call.argv[:3] == ("npm", "run", "test:e2e")]
        self.assertEqual(suite_calls[0].argv, ("npm", "ci"))
        self.assertEqual(suite_calls[1].argv, ("npm", "run", "test:e2e"))
        self.assertEqual(suite_calls[0].cwd, "/tmp/oc-fleet-ui/run-1/repo/plugin")
        self.assertEqual(suite_calls[0].env, guest_ui_env("run-1"))
        self.assertEqual(driver.root_executed[1].argv[:2], ("sh", "-c"))
        launch = driver.root_executed[1].argv[2]
        self.assertIn("mkdir -p /var/run/oc-fleet-ui-isolation", launch)
        self.assertIn("chmod 0755", launch)
        self.assertIn("nohup /usr/local/bin/node --experimental-strip-types", launch)
        self.assertIn("isolation-agent.ts --socket", launch)
        self.assertIn("--run run-1", launch)
        self.assertIn("--repo /tmp/oc-fleet-ui/run-1/repo", launch)
        self.assertIn("[ -S /var/run/oc-fleet-ui-isolation/attest.sock ]", launch)
        # The setup chain ends before the detached agent starts, so readiness
        # cannot observe a stale base-image socket or ready file.
        self.assertIn("; nohup /usr/local/bin/node", launch)
        self.assertNotIn("&& nohup", launch)
        self.assertNotIn("&;", launch)
        self.assertTrue((artifacts / "run-1" / "run.log").exists())
        self.assertIn("destroyed disposable guest", logger_lines)
        self.assertIn("/tmp/oc-fleet-ui/run-1/repo", logger_lines[1])

    def test_run_uses_the_suite_working_directory(self) -> None:
        # Arrange
        workspace, artifacts = self.make_paths()
        exec_results, root_results = channel_queues()
        exec_results.append(ok())
        driver = FakeVmDriver(exec_results=exec_results, root_results=root_results)
        runner_object = UiVmRunner(driver, run_id_factory=lambda: "run-1")
        config = make_config(
            workspace,
            artifacts,
            test_suites=(
                Suite(
                    "board launch check",
                    ("bash", "apps/board-prototype/scripts/launch-check.sh"),
                    cwd=".",
                ),
            ),
            artifact_paths=(),
        )

        # Act
        runner_object.run(config)

        # Assert
        suite_call = driver.executed[-1]
        self.assertEqual(suite_call.argv, ("bash", "apps/board-prototype/scripts/launch-check.sh"))
        self.assertEqual(suite_call.cwd, "/tmp/oc-fleet-ui/run-1/repo")

    def test_run_refuses_a_suite_working_directory_outside_the_guest_repository(self) -> None:
        # Arrange
        workspace, artifacts = self.make_paths()
        exec_results, root_results = channel_queues()
        driver = FakeVmDriver(exec_results=exec_results, root_results=root_results)
        runner_object = UiVmRunner(driver, run_id_factory=lambda: "run-1")
        config = make_config(
            workspace,
            artifacts,
            test_suites=(Suite("escape", ("bash", "run.sh"), cwd="../escape"),),
            artifact_paths=(),
        )

        # Act
        with self.assertRaises(UiVmError) as caught:
            runner_object.run(config)

        # Assert
        self.assertIn("must stay under the guest workspace", str(caught.exception))

    def test_run_records_each_command_output_before_teardown(self) -> None:
        # Arrange
        workspace, artifacts = self.make_paths()
        exec_results, root_results = channel_queues()
        exec_results.extend(
            [
                result(0, stdout=b"suite output", stderr=b"suite warning"),
                ok(),
            ]
        )
        driver = FakeVmDriver(exec_results=exec_results, root_results=root_results)
        runner_object = UiVmRunner(driver, run_id_factory=lambda: "run-1")

        # Act
        runner_object.run(make_config(workspace, artifacts))

        # Assert
        self.assertEqual((artifacts / "run-1" / "commands" / "00-e2e.stdout.txt").read_bytes(), b"suite output")
        self.assertEqual((artifacts / "run-1" / "commands" / "00-e2e.stderr.txt").read_bytes(), b"suite warning")

    def test_run_returns_the_suite_exit_code_and_stops_after_the_first_failure(self) -> None:
        # Arrange
        workspace, artifacts = self.make_paths()
        exec_results, root_results = channel_queues()
        exec_results.extend([failed(3), ok()])
        driver = FakeVmDriver(exec_results=exec_results, root_results=root_results)
        runner_object = UiVmRunner(driver, run_id_factory=lambda: "run-1")
        config = make_config(
            workspace,
            artifacts,
            test_suites=(Suite("first", ("npm", "one")), Suite("second", ("npm", "two"))),
        )

        # Act
        exit_code = runner_object.run(config)

        # Assert
        self.assertEqual(exit_code, 3)
        self.assertEqual([call.argv for call in driver.executed[2:4]], [("npm", "one"), ("test", "-e", "/tmp/oc-fleet-ui/run-1/repo/artifacts/e2e")])
        self.assertEqual(driver.destroyed, 1)

    def test_run_records_partial_output_when_the_suite_transport_fails(self) -> None:
        # Arrange
        workspace, artifacts = self.make_paths()
        failure = CommandFailure(
            "suite",
            result(124, stdout=b"partial", stderr=b"timed out"),
        )
        exec_results, root_results = channel_queues()
        exec_results.extend([failure, ok()])
        driver = FakeVmDriver(exec_results=exec_results, root_results=root_results)
        runner_object = UiVmRunner(driver, run_id_factory=lambda: "run-1")

        # Act
        with self.assertRaises(CommandFailure):
            runner_object.run(make_config(workspace, artifacts))

        # Assert
        self.assertEqual((artifacts / "run-1" / "commands" / "00-e2e.stdout.txt").read_bytes(), b"partial")
        self.assertEqual((artifacts / "run-1" / "commands" / "00-e2e.stderr.txt").read_bytes(), b"timed out")
        self.assertEqual(driver.destroyed, 1)

    def test_run_reports_a_suite_and_teardown_failure_together(self) -> None:
        # Arrange
        workspace, artifacts = self.make_paths()
        exec_results, root_results = channel_queues()
        exec_results.extend([failed(2), ok()])
        driver = FakeVmDriver(
            exec_results=exec_results,
            root_results=root_results,
            destroy_error=UiVmError("destroy failed"),
        )
        runner_object = UiVmRunner(driver, run_id_factory=lambda: "run-1")

        # Act
        with self.assertRaises(UiVmError) as caught:
            runner_object.run(make_config(workspace, artifacts))

        # Assert
        self.assertIn("suite failed with exit code 2", str(caught.exception))
        self.assertIn("teardown also failed", str(caught.exception))

    def test_run_reports_the_original_error_when_teardown_also_fails(self) -> None:
        # Arrange
        workspace, artifacts = self.make_paths()
        exec_results, root_results = channel_queues()
        exec_results.extend([CommandFailure("suite", result(124)), ok()])
        driver = FakeVmDriver(
            exec_results=exec_results,
            root_results=root_results,
            destroy_error=RuntimeError("destroy failed"),
        )
        runner_object = UiVmRunner(driver, run_id_factory=lambda: "run-1")

        # Act
        with self.assertRaises(UiVmError) as caught:
            runner_object.run(make_config(workspace, artifacts))

        # Assert
        self.assertIn("exit code 124", str(caught.exception))
        self.assertIn("teardown also failed", str(caught.exception))

    def test_run_wraps_a_generic_teardown_failure_after_a_successful_suite(self) -> None:
        # Arrange
        workspace, artifacts = self.make_paths()
        exec_results, root_results = channel_queues()
        exec_results.extend([ok(), ok()])
        driver = FakeVmDriver(
            exec_results=exec_results,
            root_results=root_results,
            destroy_error=RuntimeError("destroy failed"),
        )
        runner_object = UiVmRunner(driver, run_id_factory=lambda: "run-1")

        # Act
        with self.assertRaises(UiVmError) as caught:
            runner_object.run(make_config(workspace, artifacts))

        # Assert
        self.assertIn("teardown failed: destroy failed", str(caught.exception))

    def test_run_raises_a_teardown_error_directly(self) -> None:
        # Arrange
        workspace, artifacts = self.make_paths()
        exec_results, root_results = channel_queues()
        exec_results.extend([ok(), ok()])
        driver = FakeVmDriver(
            exec_results=exec_results,
            root_results=root_results,
            destroy_error=UiVmError("destroy failed"),
        )
        runner_object = UiVmRunner(driver, run_id_factory=lambda: "run-1")

        # Act
        with self.assertRaises(UiVmError) as caught:
            runner_object.run(make_config(workspace, artifacts))

        # Assert
        self.assertEqual(str(caught.exception), "destroy failed")

    def test_run_raises_collection_errors_after_a_successful_suite(self) -> None:
        # Arrange
        workspace, artifacts = self.make_paths()
        exec_results, root_results = channel_queues()
        exec_results.extend([ok(), ok()])
        driver = FakeVmDriver(
            exec_results=exec_results,
            root_results=root_results,
            copy_out_error=UiVmError("copy failed"),
        )
        runner_object = UiVmRunner(driver, run_id_factory=lambda: "run-1")

        # Act
        with self.assertRaises(UiVmError) as caught:
            runner_object.run(make_config(workspace, artifacts))

        # Assert
        self.assertIn("copy failed", str(caught.exception))

    def test_run_wraps_generic_collection_errors(self) -> None:
        # Arrange
        workspace, artifacts = self.make_paths()
        exec_results, root_results = channel_queues()
        exec_results.extend([ok(), ok()])
        driver = FakeVmDriver(
            exec_results=exec_results,
            root_results=root_results,
            copy_out_error=RuntimeError("copy failed"),
        )
        runner_object = UiVmRunner(driver, run_id_factory=lambda: "run-1")

        # Act
        with self.assertRaises(UiVmError) as caught:
            runner_object.run(make_config(workspace, artifacts))

        # Assert
        self.assertIn("artifact collection failed: copy failed", str(caught.exception))

    def test_run_keeps_collection_failure_from_hiding_a_suite_failure(self) -> None:
        # Arrange
        workspace, artifacts = self.make_paths()
        exec_results, root_results = channel_queues()
        exec_results.extend([failed(4), ok()])
        driver = FakeVmDriver(
            exec_results=exec_results,
            root_results=root_results,
            copy_out_error=RuntimeError("copy failed"),
        )
        runner_object = UiVmRunner(driver, run_id_factory=lambda: "run-1")

        # Act
        exit_code = runner_object.run(make_config(workspace, artifacts))

        # Assert
        self.assertEqual(exit_code, 4)

    def test_run_keeps_a_disposable_guest_when_requested(self) -> None:
        # Arrange
        workspace, artifacts = self.make_paths()
        exec_results, root_results = channel_queues()
        exec_results.extend([ok(), ok()])
        driver = FakeVmDriver(exec_results=exec_results, root_results=root_results)
        runner_object = UiVmRunner(driver, run_id_factory=lambda: "run-1")

        # Act
        runner_object.run(make_config(workspace, artifacts, keep=True))

        # Assert
        self.assertEqual(driver.destroyed, 0)

    def test_run_reports_a_copy_failure_before_attestation(self) -> None:
        # Arrange
        workspace, artifacts = self.make_paths()
        exec_results, root_results = channel_queues()
        driver = FakeVmDriver(
            exec_results=exec_results,
            root_results=root_results,
            copy_in_error=UiVmError("copy in failed"),
        )
        runner_object = UiVmRunner(driver, run_id_factory=lambda: "run-1")

        # Act
        with self.assertRaises(UiVmError) as caught:
            runner_object.run(make_config(workspace, artifacts))

        # Assert
        self.assertIn("copy in failed", str(caught.exception))
        self.assertEqual(driver.root_executed, [])
        self.assertEqual(driver.destroyed, 1)

    def test_run_reports_an_unavailable_driver(self) -> None:
        # Arrange
        workspace, artifacts = self.make_paths()
        driver = FakeVmDriver(available=False, detail="no base")
        runner_object = UiVmRunner(driver, run_id_factory=lambda: "run-1")

        # Act
        with self.assertRaises(DriverUnavailableError) as caught:
            runner_object.run(make_config(workspace, artifacts))

        # Assert
        self.assertIn("no base", str(caught.exception))

    def test_run_reports_a_driver_check_error(self) -> None:
        # Arrange
        workspace, artifacts = self.make_paths()
        driver = FakeVmDriver(check_error=DriverUnavailableError("check failed"))
        runner_object = UiVmRunner(driver, run_id_factory=lambda: "run-1")

        # Act
        with self.assertRaises(DriverUnavailableError) as caught:
            runner_object.run(make_config(workspace, artifacts))

        # Assert
        self.assertIn("check failed", str(caught.exception))

    def test_run_refuses_a_guest_without_root_execution(self) -> None:
        # Arrange
        workspace, artifacts = self.make_paths()
        exec_results, root_results = channel_queues(root_uid=failed())
        driver = FakeVmDriver(exec_results=exec_results, root_results=root_results)
        runner_object = UiVmRunner(driver, run_id_factory=lambda: "run-1")

        # Act
        with self.assertRaises(UiVmError) as caught:
            runner_object.run(make_config(workspace, artifacts))

        # Assert
        self.assertIn("cannot execute commands as root", str(caught.exception))

    def test_run_refuses_a_guest_root_identity_that_is_not_zero(self) -> None:
        # Arrange
        workspace, artifacts = self.make_paths()
        exec_results, root_results = channel_queues(root_uid=ok(b"1000\n"))
        driver = FakeVmDriver(exec_results=exec_results, root_results=root_results)
        runner_object = UiVmRunner(driver, run_id_factory=lambda: "run-1")

        # Act
        with self.assertRaises(UiVmError) as caught:
            runner_object.run(make_config(workspace, artifacts))

        # Assert
        self.assertIn("cannot execute commands as root", str(caught.exception))

    def test_run_refuses_a_missing_test_user(self) -> None:
        # Arrange
        workspace, artifacts = self.make_paths()
        exec_results, root_results = channel_queues(user_uid=failed())
        driver = FakeVmDriver(exec_results=exec_results, root_results=root_results)
        runner_object = UiVmRunner(driver, run_id_factory=lambda: "run-1")

        # Act
        with self.assertRaises(UiVmError) as caught:
            runner_object.run(make_config(workspace, artifacts))

        # Assert
        self.assertIn("test user is missing or is root", str(caught.exception))

    def test_run_refuses_a_root_test_user(self) -> None:
        # Arrange
        workspace, artifacts = self.make_paths()
        exec_results, root_results = channel_queues(user_uid=ok(b"0\n"))
        driver = FakeVmDriver(exec_results=exec_results, root_results=root_results)
        runner_object = UiVmRunner(driver, run_id_factory=lambda: "run-1")

        # Act
        with self.assertRaises(UiVmError) as caught:
            runner_object.run(make_config(workspace, artifacts))

        # Assert
        self.assertIn("test user is missing or is root", str(caught.exception))

    def test_run_refuses_a_guest_without_node(self) -> None:
        # Arrange
        workspace, artifacts = self.make_paths()
        exec_results, root_results = channel_queues(node=failed())
        driver = FakeVmDriver(exec_results=exec_results, root_results=root_results)
        runner_object = UiVmRunner(driver, run_id_factory=lambda: "run-1")

        # Act
        with self.assertRaises(UiVmError) as caught:
            runner_object.run(make_config(workspace, artifacts))

        # Assert
        self.assertIn("could not locate an absolute node executable", str(caught.exception))

    def test_run_refuses_an_empty_node_probe(self) -> None:
        # Arrange
        workspace, artifacts = self.make_paths()
        exec_results, root_results = channel_queues(node=ok(b""))
        driver = FakeVmDriver(exec_results=exec_results, root_results=root_results)
        runner_object = UiVmRunner(driver, run_id_factory=lambda: "run-1")

        # Act
        with self.assertRaises(UiVmError) as caught:
            runner_object.run(make_config(workspace, artifacts))

        # Assert
        self.assertIn("absolute node executable", str(caught.exception))

    def test_run_refuses_a_relative_node_executable(self) -> None:
        # Arrange
        workspace, artifacts = self.make_paths()
        exec_results, root_results = channel_queues(node=ok(b"node\n"))
        driver = FakeVmDriver(exec_results=exec_results, root_results=root_results)
        runner_object = UiVmRunner(driver, run_id_factory=lambda: "run-1")

        # Act
        with self.assertRaises(UiVmError) as caught:
            runner_object.run(make_config(workspace, artifacts))

        # Assert
        self.assertIn("absolute node executable", str(caught.exception))

    def test_run_reports_a_channel_launch_failure(self) -> None:
        # Arrange
        workspace, artifacts = self.make_paths()
        exec_results, root_results = channel_queues(launch=failed(stderr=b"sudo denied"))
        driver = FakeVmDriver(exec_results=exec_results, root_results=root_results)
        runner_object = UiVmRunner(driver, run_id_factory=lambda: "run-1")

        # Act
        with self.assertRaises(UiVmError) as caught:
            runner_object.run(make_config(workspace, artifacts))

        # Assert
        self.assertIn("could not start the root-owned isolation channel", str(caught.exception))
        self.assertIn("sudo denied", str(caught.exception))
        self.assertIn("/tmp/oc-fleet-ui-attest-run-1.log", str(caught.exception))

    def test_run_collects_each_artifact_with_the_approved_root(self) -> None:
        # Arrange
        workspace, artifacts = self.make_paths()
        exec_results, root_results = channel_queues()
        exec_results.extend([ok(), ok(), ok()])
        driver = FakeVmDriver(exec_results=exec_results, root_results=root_results)
        runner_object = UiVmRunner(driver, run_id_factory=lambda: "run-1")
        config = make_config(workspace, artifacts, artifact_paths=("artifacts/e2e", "plugin/coverage"))

        # Act
        runner_object.run(config)

        # Assert
        root = Path(os.path.realpath(artifacts)) / "run-1"
        self.assertEqual(
            [(remote, local, approved) for remote, local, approved in driver.copy_outs],
            [
                ("/tmp/oc-fleet-ui/run-1/repo/artifacts/e2e", root / "artifacts/e2e", root),
                ("/tmp/oc-fleet-ui/run-1/repo/plugin/coverage", root / "plugin/coverage", root),
            ],
        )

    def test_run_skips_missing_evidence(self) -> None:
        # Arrange
        workspace, artifacts = self.make_paths()
        exec_results, root_results = channel_queues()
        exec_results.extend([ok(), failed(1)])
        driver = FakeVmDriver(exec_results=exec_results, root_results=root_results)
        runner_object = UiVmRunner(driver, run_id_factory=lambda: "run-1")

        # Act
        runner_object.run(make_config(workspace, artifacts))

        # Assert
        self.assertEqual(driver.copy_outs, [])

    def test_run_reports_an_evidence_probe_failure(self) -> None:
        # Arrange
        workspace, artifacts = self.make_paths()
        exec_results, root_results = channel_queues()
        exec_results.extend([ok(), failed(2, stderr=b"probe broken")])
        driver = FakeVmDriver(exec_results=exec_results, root_results=root_results)
        runner_object = UiVmRunner(driver, run_id_factory=lambda: "run-1")

        # Act
        with self.assertRaises(UiVmError) as caught:
            runner_object.run(make_config(workspace, artifacts))

        # Assert
        self.assertIn("evidence probe", str(caught.exception))

    def test_run_reports_an_evidence_probe_transport_error(self) -> None:
        # Arrange
        workspace, artifacts = self.make_paths()
        failure = CommandFailure("probe", result(124))
        exec_results, root_results = channel_queues()
        exec_results.extend([ok(), failure])
        driver = FakeVmDriver(exec_results=exec_results, root_results=root_results)
        runner_object = UiVmRunner(driver, run_id_factory=lambda: "run-1")

        # Act
        with self.assertRaises(UiVmError) as caught:
            runner_object.run(make_config(workspace, artifacts))

        # Assert
        self.assertIn("cannot probe evidence", str(caught.exception))

    def test_run_refuses_an_artifact_path_outside_the_guest_repository(self) -> None:
        # Arrange
        workspace, artifacts = self.make_paths()
        exec_results, root_results = channel_queues()
        exec_results.extend([ok(), ok()])
        driver = FakeVmDriver(exec_results=exec_results, root_results=root_results)
        runner_object = UiVmRunner(driver, run_id_factory=lambda: "run-1")
        config = make_config(workspace, artifacts, artifact_paths=("../escape",))

        # Act
        with self.assertRaises(UiVmError) as caught:
            runner_object.run(config)

        # Assert
        self.assertIn("must stay under the guest workspace", str(caught.exception))

    def test_run_refuses_an_absolute_artifact_path(self) -> None:
        # Arrange
        workspace, artifacts = self.make_paths()
        exec_results, root_results = channel_queues()
        exec_results.extend([ok(), ok()])
        driver = FakeVmDriver(exec_results=exec_results, root_results=root_results)
        runner_object = UiVmRunner(driver, run_id_factory=lambda: "run-1")
        config = make_config(workspace, artifacts, artifact_paths=("/etc/passwd",))

        # Act
        with self.assertRaises(UiVmError) as caught:
            runner_object.run(config)

        # Assert
        self.assertIn("must stay under the guest workspace", str(caught.exception))

    def test_run_copies_updated_baselines_only_after_success(self) -> None:
        # Arrange
        workspace, artifacts = self.make_paths()
        workspace = Path(os.path.realpath(workspace))
        exec_results, root_results = channel_queues()
        exec_results.extend([ok()])
        driver = FakeVmDriver(exec_results=exec_results, root_results=root_results)
        runner_object = UiVmRunner(driver, run_id_factory=lambda: "run-1")
        config = make_config(
            workspace,
            artifacts,
            test_suites=(Suite("baseline update", ("npm", "run", "test:visual:update")),),
            artifact_paths=(),
            update_baselines=True,
        )

        # Act
        runner_object.run(config)

        # Assert
        self.assertEqual(
            driver.copy_outs,
            [
                (
                    f"/tmp/oc-fleet-ui/run-1/repo/{BASELINES_RELATIVE_PATH}",
                    workspace / BASELINES_RELATIVE_PATH,
                    workspace,
                )
            ],
        )

    def test_run_does_not_copy_baselines_after_a_failed_suite(self) -> None:
        # Arrange
        workspace, artifacts = self.make_paths()
        exec_results, root_results = channel_queues()
        exec_results.extend([failed()])
        driver = FakeVmDriver(exec_results=exec_results, root_results=root_results)
        runner_object = UiVmRunner(driver, run_id_factory=lambda: "run-1")
        config = make_config(
            workspace,
            artifacts,
            test_suites=(Suite("baseline update", ("npm", "run", "test:visual:update")),),
            artifact_paths=(),
            update_baselines=True,
        )

        # Act
        runner_object.run(config)

        # Assert
        self.assertEqual(driver.copy_outs, [])

    def test_run_reports_a_baseline_copy_failure(self) -> None:
        # Arrange
        workspace, artifacts = self.make_paths()
        exec_results, root_results = channel_queues()
        exec_results.extend([ok()])
        driver = FakeVmDriver(
            exec_results=exec_results,
            root_results=root_results,
            copy_out_error=RuntimeError("baseline copy failed"),
        )
        runner_object = UiVmRunner(driver, run_id_factory=lambda: "run-1")
        config = make_config(
            workspace,
            artifacts,
            test_suites=(Suite("baseline update", ("npm", "run", "test:visual:update")),),
            artifact_paths=(),
            update_baselines=True,
        )

        # Act
        with self.assertRaises(RuntimeError) as caught:
            runner_object.run(config)

        # Assert
        self.assertIn("baseline copy failed", str(caught.exception))

    def test_run_canonicalizes_a_symlinked_workspace_and_evidence_root(self) -> None:
        # Arrange
        base = self.make_temp()
        real_workspace = base / "real-workspace"
        real_workspace.mkdir()
        workspace_link = base / "workspace-link"
        workspace_link.symlink_to(real_workspace, target_is_directory=True)
        real_artifacts = base / "real-evidence"
        real_artifacts.mkdir()
        artifacts_link = base / "evidence-link"
        artifacts_link.symlink_to(real_artifacts, target_is_directory=True)
        exec_results, root_results = channel_queues()
        exec_results.extend([ok(), ok()])
        driver = FakeVmDriver(exec_results=exec_results, root_results=root_results)
        runner_object = UiVmRunner(driver, run_id_factory=lambda: "run-1")

        # Act
        runner_object.run(make_config(workspace_link, artifacts_link))

        # Assert
        self.assertEqual(driver.copy_ins[0][0], Path(os.path.realpath(real_workspace)))
        self.assertEqual(driver.copy_outs[0][2], Path(os.path.realpath(real_artifacts)) / "run-1")
        self.assertTrue((real_artifacts / "run-1" / "run.log").exists())

    def test_run_fails_when_command_evidence_cannot_be_published(self) -> None:
        # Arrange
        workspace, artifacts = self.make_paths()
        outside = self.make_temp()
        exec_results, root_results = channel_queues()
        exec_results.extend([ok(), ok()])

        def plant_symlink() -> None:
            commands = artifacts / "run-1" / "commands"
            if not commands.is_symlink():
                commands.symlink_to(outside, target_is_directory=True)

        driver = FakeVmDriver(exec_results=exec_results, root_results=root_results, exec_hook=plant_symlink)
        runner_object = UiVmRunner(driver, run_id_factory=lambda: "run-1")

        # Act
        with self.assertRaises(UiVmError) as caught:
            runner_object.run(make_config(workspace, artifacts))

        # Assert
        self.assertIn("could not publish command evidence", str(caught.exception))
        self.assertEqual(driver.destroyed, 1)

    def test_run_fails_when_the_run_log_cannot_be_published(self) -> None:
        # Arrange
        workspace, artifacts = self.make_paths()
        exec_results, root_results = channel_queues()
        exec_results.extend([ok(), ok()])

        def plant_symlink() -> None:
            log = artifacts / "run-1" / "run.log"
            if not log.is_symlink():
                log.symlink_to(self.make_temp() / "target.log")

        driver = FakeVmDriver(exec_results=exec_results, root_results=root_results, exec_hook=plant_symlink)
        runner_object = UiVmRunner(driver, run_id_factory=lambda: "run-1")

        # Act
        with self.assertRaises(UiVmError) as caught:
            runner_object.run(make_config(workspace, artifacts))

        # Assert
        self.assertIn("could not publish the run log", str(caught.exception))
        self.assertEqual(driver.destroyed, 1)

    def test_run_refuses_an_existing_evidence_directory(self) -> None:
        # Arrange
        workspace, artifacts = self.make_paths()
        (artifacts / "run-1").mkdir(parents=True)
        driver = FakeVmDriver()
        runner_object = UiVmRunner(driver, run_id_factory=lambda: "run-1")

        # Act
        with self.assertRaises(UiVmError) as caught:
            runner_object.run(make_config(workspace, artifacts))

        # Assert
        self.assertIn("refusing to reuse the existing evidence directory", str(caught.exception))
        self.assertEqual(driver.provisioned, 0)

    def test_run_refuses_a_symlinked_evidence_run_directory(self) -> None:
        # Arrange
        workspace, artifacts = self.make_paths()
        artifacts.mkdir(parents=True)
        (artifacts / "run-1").symlink_to(self.make_temp(), target_is_directory=True)
        driver = FakeVmDriver()
        runner_object = UiVmRunner(driver, run_id_factory=lambda: "run-1")

        # Act
        with self.assertRaises(UiVmError) as caught:
            runner_object.run(make_config(workspace, artifacts))

        # Assert
        self.assertIn("refusing to reuse the existing evidence directory", str(caught.exception))

    def test_run_refuses_an_evidence_run_id_with_a_path_separator(self) -> None:
        # Arrange
        workspace, artifacts = self.make_paths()
        driver = FakeVmDriver()
        runner_object = UiVmRunner(driver, run_id_factory=lambda: "../escape")

        # Act
        with self.assertRaises(UiVmError) as caught:
            runner_object.run(make_config(workspace, artifacts))

        # Assert
        self.assertIn("not one path component", str(caught.exception))


# ---------------------------------------------------------------------------
# Command-line composition root
# ---------------------------------------------------------------------------


class CliTests(TempMixin, unittest.TestCase):
    def parse(self, *argv: str):
        return build_parser().parse_args(list(argv))

    def make_paths(self) -> tuple[Path, Path, Path]:
        base = self.make_temp()
        return base, base / "workspace", base / "artifacts"

    def test_default_config_runs_the_end_to_end_suite_after_installing_dependencies(self) -> None:
        # Arrange
        repo_root = self.make_temp()

        # Act
        config = build_config(self.parse(), repo_root=repo_root)

        # Assert
        self.assertEqual(config.workspace, repo_root)
        self.assertEqual([suite.argv for suite in config.setup_suites], [("npm", "ci")])
        self.assertEqual([suite.argv for suite in config.test_suites], [("npm", "run", "test:e2e")])
        self.assertEqual(config.artifact_paths, cli.ARTIFACT_PATHS)

    def test_skip_setup_omits_the_dependency_install(self) -> None:
        # Act
        config = build_config(self.parse("--skip-setup"))

        # Assert
        self.assertEqual(config.setup_suites, ())

    def test_visual_suite_config(self) -> None:
        # Act
        config = build_config(self.parse("--suite", "visual"))

        # Assert
        self.assertEqual([suite.argv for suite in config.test_suites], [("npm", "run", "test:visual")])

    def test_coverage_suite_config(self) -> None:
        # Act
        config = build_config(self.parse("--suite", "coverage"))

        # Assert
        self.assertEqual([suite.argv for suite in config.test_suites], [("npm", "run", "test:coverage")])

    def test_all_suite_config(self) -> None:
        # Act
        config = build_config(self.parse("--suite", "all"))

        # Assert
        self.assertEqual(
            [suite.argv for suite in config.test_suites],
            [("npm", "run", "test:e2e"), ("npm", "run", "test:coverage")],
        )

    def test_board_suite_config(self) -> None:
        # Act
        config = build_config(self.parse("--suite", "board"))

        # Assert
        self.assertEqual(config.setup_suites, ())
        self.assertEqual(config.test_suites, cli.BOARD_SUITES)
        self.assertEqual(config.artifact_paths, cli.BOARD_ARTIFACT_PATHS)
        self.assertEqual(
            [suite.cwd for suite in config.test_suites],
            [".", ".", "."],
        )

    def test_board_suite_does_not_run_the_plugin_dependency_install(self) -> None:
        # Act
        config = build_config(self.parse("--suite", "board", "--skip-setup"))

        # Assert
        self.assertEqual(config.setup_suites, ())
        self.assertEqual(
            [suite.name for suite in config.test_suites],
            ["board launch check", "board measurement", "board packaged smoke"],
        )

    def test_board_suite_rejects_a_visual_baseline_update(self) -> None:
        # Act
        with self.assertRaises(UiVmError) as caught:
            build_config(
                self.parse("--suite", "board", "--update-baselines", "--review-note", "reviewed spacing fix")
            )

        # Assert
        self.assertIn("cannot be combined with --suite board", str(caught.exception))

    def test_baseline_update_requires_a_review_note(self) -> None:
        # Act
        with self.assertRaises(UiVmError) as caught:
            build_config(self.parse("--update-baselines", "--review-note", "short"))

        # Assert
        self.assertIn("at least", str(caught.exception))

    def test_baseline_update_runs_the_reviewed_command(self) -> None:
        # Act
        config = build_config(self.parse("--update-baselines", "--review-note", "reviewed spacing fix"))

        # Assert
        self.assertEqual(
            [suite.argv for suite in config.test_suites],
            [("npm", "run", "test:visual:update", "--", "--review-note", "reviewed spacing fix")],
        )
        self.assertTrue(config.update_baselines)

    def test_workspace_is_resolved(self) -> None:
        # Arrange
        base = self.make_temp()
        (base / "workspace").mkdir()

        # Act
        config = build_config(self.parse("--workspace", str(base / "workspace")))

        # Assert
        self.assertEqual(config.workspace, (base / "workspace").resolve())

    def test_build_drivers_requires_a_base(self) -> None:
        # Act
        with self.assertRaises(UiVmError) as caught:
            build_drivers(self.parse(), {}, CommandScript(), FakeProcesses(), "run-1")

        # Assert
        self.assertIn("no base VM", str(caught.exception))

    def test_build_drivers_rejects_an_unknown_selection(self) -> None:
        # Arrange
        args = self.parse("--base", "vm")
        args.driver = "virtualbox"

        # Act
        with self.assertRaises(UiVmError) as caught:
            build_drivers(args, {}, CommandScript(), FakeProcesses(), "run-1")

        # Assert
        self.assertIn("unknown VM driver", str(caught.exception))

    def test_build_drivers_reads_driver_and_base_from_the_environment(self) -> None:
        # Act
        drivers = build_drivers(
            self.parse(),
            {"OC_FLEET_VM_DRIVER": "parallels", "OC_FLEET_VM_BASE": "template"},
            CommandScript(),
            FakeProcesses(),
            "run-1",
        )

        # Assert
        self.assertEqual(len(drivers), 1)
        self.assertIsInstance(drivers[0], ParallelsDriver)

    def test_build_drivers_composes_only_parallels_by_default(self) -> None:
        # Act
        drivers = build_drivers(self.parse("--base", "vm"), {}, CommandScript(), FakeProcesses(), "run-1")

        # Assert
        self.assertEqual([driver.name for driver in drivers], ["parallels"])

    def test_qemu_guest_user_defaults_to_ocfleet(self) -> None:
        # Act
        drivers = build_drivers(
            self.parse("--driver", "qemu", "--base", "base.qcow2", "--ssh-key", "key"),
            {},
            CommandScript(),
            FakeProcesses(),
            "run-1",
        )

        # Assert
        self.assertEqual(drivers[0]._ssh_user, "ocfleet")

    def test_parallels_guest_user_defaults_to_the_current_host_user(self) -> None:
        # Act
        drivers = build_drivers(
            self.parse("--driver", "parallels", "--base", "template"),
            {},
            CommandScript(),
            FakeProcesses(),
            "run-1",
        )

        # Assert
        self.assertIsNone(drivers[0]._vm_user)

    def test_build_drivers_honours_guest_user_overrides(self) -> None:
        # Act
        parallels = build_drivers(
            self.parse("--driver", "parallels", "--base", "template", "--vm-user", "tester"),
            {},
            CommandScript(),
            FakeProcesses(),
            "run-1",
        )
        qemu = build_drivers(
            self.parse(
                "--driver", "qemu", "--base", "base.qcow2", "--ssh-key", "key", "--ssh-user", "builder"
            ),
            {},
            CommandScript(),
            FakeProcesses(),
            "run-1",
        )

        # Assert
        self.assertEqual(parallels[0]._vm_user, "tester")
        self.assertEqual(qemu[0]._ssh_user, "builder")

    def test_build_drivers_composes_parallels_and_qemu_for_auto_with_a_key(self) -> None:
        # Arrange
        key = self.make_temp() / "id_ed25519"
        key.write_text("key", encoding="utf-8")

        # Act
        drivers = build_drivers(
            self.parse("--base", "base.qcow2", "--ssh-key", str(key)),
            {},
            CommandScript(),
            FakeProcesses(),
            "run-1",
        )

        # Assert
        self.assertEqual([driver.name for driver in drivers], ["parallels", "qemu"])

    def test_build_drivers_requires_a_key_for_qemu(self) -> None:
        # Act
        with self.assertRaises(UiVmError) as caught:
            build_drivers(
                self.parse("--driver", "qemu", "--base", "base.qcow2"),
                {},
                CommandScript(),
                FakeProcesses(),
                "run-1",
            )

        # Assert
        self.assertIn("--ssh-key is required", str(caught.exception))

    def test_build_drivers_passes_structured_qemu_settings(self) -> None:
        # Arrange
        key = self.make_temp() / "id_ed25519"
        key.write_text("key", encoding="utf-8")

        # Act
        drivers = build_drivers(
            self.parse(
                "--driver",
                "qemu",
                "--base",
                "base.qcow2",
                "--ssh-key",
                str(key),
                "--qemu-machine",
                "virt",
                "--qemu-cpu",
                "host",
            ),
            {},
            CommandScript(),
            FakeProcesses(),
            "run-1",
        )

        # Assert
        qemu_driver = drivers[0]
        self.assertIsInstance(qemu_driver, QemuDriver)
        self.assertEqual(qemu_driver._machine, "virt")
        self.assertEqual(qemu_driver._cpu, "host")

    def test_build_drivers_rejects_a_qemu_setting_that_looks_like_an_option(self) -> None:
        # Arrange
        key = self.make_temp() / "id_ed25519"
        key.write_text("key", encoding="utf-8")

        # Act
        with self.assertRaises(UiVmError) as caught:
            build_drivers(
                self.parse(
                    "--driver",
                    "qemu",
                    "--base",
                    "base.qcow2",
                    "--ssh-key",
                    str(key),
                    "--qemu-machine=-display",
                ),
                {},
                CommandScript(),
                FakeProcesses(),
                "run-1",
            )

        # Assert
        self.assertIn("must not start with", str(caught.exception))

    def test_default_qemu_binary_uses_aarch64_for_arm_hosts(self) -> None:
        # Act
        binary = default_qemu_binary("arm64")

        # Assert
        self.assertEqual(binary, "qemu-system-aarch64")

    def test_default_qemu_binary_uses_x86_64_for_other_hosts(self) -> None:
        # Act
        binary = default_qemu_binary("riscv64")

        # Assert
        self.assertEqual(binary, "qemu-system-x86_64")

    def test_default_qemu_binary_uses_x86_64_for_x86_hosts(self) -> None:
        # Act
        binary = default_qemu_binary("x86_64")

        # Assert
        self.assertEqual(binary, "qemu-system-x86_64")

    def test_select_driver_uses_the_first_available_candidate(self) -> None:
        # Arrange
        first = FakeVmDriver(available=False, detail="no base")
        second = FakeVmDriver(detail="ready")
        logged: list[str] = []
        errors: list[str] = []

        # Act
        selected = select_driver([first, second], logged.append, errors.append)

        # Assert
        self.assertIs(selected, second)
        self.assertEqual(errors, ["fake unavailable: no base"])
        self.assertEqual(logged, ["using ready"])

    def test_select_driver_reports_every_unavailable_candidate(self) -> None:
        # Arrange
        first = FakeVmDriver(available=False, detail="no base")
        second = FakeVmDriver(available=False, detail="no qemu")

        # Act
        with self.assertRaises(DriverUnavailableError) as caught:
            select_driver([first, second], lambda message: None, lambda message: None)

        # Assert
        self.assertIn("no base", str(caught.exception))
        self.assertIn("no qemu", str(caught.exception))

    def test_main_check_reports_available_driver(self) -> None:
        # Arrange
        messages: list[str] = []

        # Act
        exit_code = main(
            ["--check", "--base", "vm"],
            driver_factory=lambda: FakeVmDriver(detail="ready"),
            logger=messages.append,
        )

        # Assert
        self.assertEqual(exit_code, 0)
        self.assertIn("available", messages[-1])

    def test_main_check_reports_unavailable_driver(self) -> None:
        # Arrange
        messages: list[str] = []

        # Act
        exit_code = main(
            ["--check", "--base", "vm"],
            driver_factory=lambda: FakeVmDriver(available=False, detail="no base"),
            logger=messages.append,
        )

        # Assert
        self.assertEqual(exit_code, 2)
        self.assertIn("unavailable", messages[-1])

    def test_main_reports_a_missing_base(self) -> None:
        # Arrange
        errors: list[str] = []

        # Act
        exit_code = main([], env={}, error=errors.append)

        # Assert
        self.assertEqual(exit_code, 2)
        self.assertIn("no base VM", errors[-1])

    def test_main_reports_a_configuration_error(self) -> None:
        # Arrange
        errors: list[str] = []

        # Act
        exit_code = main(
            ["--update-baselines", "--review-note", "short"],
            env={"OC_FLEET_VM_BASE": "vm"},
            driver_factory=lambda: FakeVmDriver(),
            error=errors.append,
        )

        # Assert
        self.assertEqual(exit_code, 2)
        self.assertIn("at least", errors[-1])

    def test_main_runs_the_runner_and_returns_its_exit_code(self) -> None:
        # Arrange
        base, workspace, artifacts = self.make_paths()
        exec_results, root_results = channel_queues()
        exec_results.extend([ok(), ok(), ok(), ok()])
        driver = FakeVmDriver(exec_results=exec_results, root_results=root_results)
        messages: list[str] = []

        # Act
        exit_code = main(
            [
                "--base",
                "vm",
                "--skip-setup",
                "--workspace",
                str(workspace),
                "--artifacts",
                str(artifacts),
            ],
            driver_factory=lambda: driver,
            logger=messages.append,
            process_runner=FakeProcesses(),
        )

        # Assert
        self.assertEqual(exit_code, 0)
        self.assertEqual(driver.destroyed, 1)
        self.assertTrue(list(artifacts.glob("run-*/run.log")))
        self.assertTrue(base.exists())

    def test_main_reports_a_driver_factory_error(self) -> None:
        # Arrange
        errors: list[str] = []

        # Act
        exit_code = main(
            ["--check"],
            driver_factory=lambda: (_ for _ in ()).throw(UiVmError("factory failed")),
            error=errors.append,
        )

        # Assert
        self.assertEqual(exit_code, 2)
        self.assertIn("factory failed", errors[-1])

    def test_every_runner_module_is_declared_in_the_coverage_manifest(self) -> None:
        # Arrange
        script = Path(__file__).with_name("check_ui_vm_coverage.sh").read_text(encoding="utf-8")
        block = script.split("expected_sources=(", 1)[1].split(")", 1)[0]
        declared = set(re.findall(r"^\s*(scripts/\S+\.py)\s*$", block, flags=re.MULTILINE))
        actual = {"scripts/run_ui_tests_vm.py"}
        actual.update(f"scripts/ui_vm/{path.name}" for path in Path(__file__).with_name("ui_vm").glob("*.py"))

        # Act
        missing = actual - declared
        extra = declared - actual

        # Assert
        self.assertEqual(missing, set())
        self.assertEqual(extra, set())


class CoverageGateFailureTests(TempMixin, unittest.TestCase):
    def test_the_gate_fails_when_a_declared_source_file_is_missing(self) -> None:
        # Arrange
        fixture_root = self.make_temp()
        shutil.copy(Path(__file__).with_name("check_ui_vm_coverage.sh"), fixture_root / "check_ui_vm_coverage.sh")
        (fixture_root / "scripts").mkdir()
        shutil.copy(
            Path(__file__).with_name("requirements-ui-vm-test.txt"),
            fixture_root / "scripts" / "requirements-ui-vm-test.txt",
        )

        # Act
        outcome = subprocess.run(
            ["bash", str(fixture_root / "check_ui_vm_coverage.sh")],
            env={**os.environ, "UI_VM_COVERAGE_ROOT": str(fixture_root)},
            capture_output=True,
            text=True,
            timeout=60,
        )

        # Assert
        self.assertNotEqual(outcome.returncode, 0)
        self.assertIn("missing expected coverage source", outcome.stderr)


class EntryPointTests(TempMixin, unittest.TestCase):
    def test_the_entry_point_exits_with_guidance_when_no_base_is_configured(self) -> None:
        # Arrange
        script = Path(__file__).with_name("run_ui_tests_vm.py")
        stderr = io.StringIO()

        # Act
        with mock.patch.object(sys, "argv", [str(script)]), redirect_stderr(stderr), self.assertRaises(SystemExit) as caught:
            runpy.run_path(str(script), run_name="__main__")

        # Assert
        self.assertEqual(caught.exception.code, 2)
        self.assertIn("no base VM", stderr.getvalue())

    def test_the_entry_module_can_be_imported_without_running(self) -> None:
        # Arrange
        script = Path(__file__).with_name("run_ui_tests_vm.py")

        # Act
        namespace = runpy.run_path(str(script))

        # Assert
        self.assertIn("main", namespace)

    def test_the_entry_point_prints_help(self) -> None:
        # Arrange
        script = Path(__file__).with_name("run_ui_tests_vm.py")
        stdout = io.StringIO()

        # Act
        with mock.patch.object(sys, "argv", [str(script), "--help"]), redirect_stdout(stdout), self.assertRaises(SystemExit) as caught:
            runpy.run_path(str(script), run_name="__main__")

        # Assert
        self.assertEqual(caught.exception.code, 0)
        self.assertIn("disposable Parallels or QEMU guest", stdout.getvalue())


@unittest.skipUnless(
    os.environ.get("OC_FLEET_VM_INTEGRATION") == "1",
    "set OC_FLEET_VM_INTEGRATION=1, OC_FLEET_VM_BASE, and (for QEMU) OC_FLEET_VM_SSH_KEY "
    "to provision a real disposable guest",
)
class RealVmLifecycleTests(TempMixin, unittest.TestCase):
    """The opt-in true lifecycle gate: provision, copy, run, collect, verify removal."""

    def test_real_guest_runs_a_suite_collects_generated_evidence_and_is_removed(self) -> None:
        # Arrange
        base = os.environ.get("OC_FLEET_VM_BASE")
        if not base:
            self.skipTest("OC_FLEET_VM_BASE is not set")
        run_id = f"lifecycle-{os.getpid()}-{int(time.time())}"
        workspace = self.make_temp() / "workspace"
        harness = Path(__file__).resolve().parent.parent / "plugin" / "test" / "e2e" / "harness"
        guest_harness = workspace / "plugin" / "test" / "e2e" / "harness"
        guest_harness.mkdir(parents=True)
        for name in ("isolation-agent.ts", "isolation-cli.ts", "isolation-probe.ts"):
            shutil.copy2(harness / name, guest_harness / name)
        (workspace / "plugin" / "marker.txt").write_text("guest evidence", encoding="utf-8")
        artifacts = self.make_temp() / "evidence"
        argv = [
            "--driver",
            os.environ.get("OC_FLEET_VM_DRIVER", "parallels"),
            "--base",
            base,
            "--artifacts",
            str(artifacts),
        ]
        key = os.environ.get("OC_FLEET_VM_SSH_KEY")
        if key:
            argv.extend(["--ssh-key", key])
        # The QEMU adapter only forwards structured machine, CPU, and firmware
        # settings, so the documented Apple Silicon boot settings can only reach
        # the fixture through these flags.
        for variable, flag in (
            ("OC_FLEET_VM_QEMU_BINARY", "--qemu-binary"),
            ("OC_FLEET_VM_QEMU_MACHINE", "--qemu-machine"),
            ("OC_FLEET_VM_QEMU_CPU", "--qemu-cpu"),
            ("OC_FLEET_VM_QEMU_FIRMWARE", "--qemu-firmware"),
            ("OC_FLEET_VM_SSH_USER", "--ssh-user"),
            ("OC_FLEET_VM_PARALLELS_USER", "--vm-user"),
        ):
            value = os.environ.get(variable)
            if value:
                argv.extend([flag, value])
        parsed = build_parser().parse_args(argv)
        commands = SubprocessCommandRunner()
        drivers = build_drivers(parsed, {}, commands, SubprocessProcessRunner(), run_id)
        driver = select_driver(drivers, lambda message: None, lambda message: None)
        status = driver.check()
        if not status.available:
            self.skipTest(status.detail)
        runner_object = UiVmRunner(driver, run_id_factory=lambda: run_id)
        nonce = f"{run_id}-nonce"
        handshake = (
            "mkdir -p evidence && cat marker.txt > evidence/generated.txt && "
            f"node --experimental-strip-types test/e2e/harness/isolation-probe.ts {CHANNEL_SOCKET} {nonce} "
            "> evidence/handshake.json"
        )
        config = make_config(
            workspace,
            artifacts,
            test_suites=(Suite("generate guest evidence", ("sh", "-c", handshake)),),
            artifact_paths=("plugin/evidence",),
        )

        # Act
        exit_code = runner_object.run(config)

        # Assert
        evidence_root = artifacts / run_id
        self.assertEqual(exit_code, 0)
        self.assertEqual(
            (evidence_root / "plugin" / "evidence" / "generated.txt").read_text(encoding="utf-8"),
            "guest evidence",
        )
        attestation = json.loads(
            (evidence_root / "plugin" / "evidence" / "handshake.json").read_text(encoding="utf-8")
        )
        self.assertEqual(attestation["run"], run_id)
        self.assertEqual(attestation["repo"], f"/tmp/oc-fleet-ui/{run_id}/repo")
        self.assertEqual(attestation["nonce"], nonce)
        self.assertIn("destroyed disposable guest", (evidence_root / "run.log").read_text(encoding="utf-8"))
        self.assertFalse(driver._provisioned)
        # Teardown is proven on the backend itself: the disposable clone no
        # longer exists, or the owned QEMU process and its overlay are gone.
        if driver.name == "parallels":
            listing = commands.run(
                ["prlctl", "list", "--all", "--no-header", "-o", "name"],
                timeout=60,
            )
            self.assertTrue(listing.succeeded, listing.stderr_text)
            self.assertNotIn(f"oc-fleet-ui-{run_id}", listing.stdout_text.splitlines())
        else:
            qemu_root = artifacts / "qemu"
            self.assertIsNone(driver._process)
            for name in (f"{run_id}.qcow2", f"{run_id}.pid", f"{run_id}.known_hosts", f"{run_id}-qemu.log"):
                self.assertFalse((qemu_root / name).exists(), name)


if __name__ == "__main__":
    unittest.main()
