"""Tests for the selected assigned-VM isolated UI-test runner.

Boundary classification (R-0003): policy, audit, guard, archive, model, and
record tests are state-based unit tests; guard/sink and runner/driver tests are
collaboration tests; the Parallels executor and fake CLI subprocess tests are
contract tests at the owned adapter boundary. No test contacts a real VM.
"""

from __future__ import annotations

import base64
import io
import json
import os
import re
import runpy
import shlex
import stat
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

from ui_vm import archive, audit, cli, commands, guard, guest, lock, model, parallels, policy, qemu, runner  # noqa: E402
from ui_vm.archive import extract_tar, tar_directory  # noqa: E402
from ui_vm.audit import (  # noqa: E402
    AuditSinkError,
    JsonlAuditLog,
    intent_record,
    outcome_record,
    run_audit_path,
    utc_timestamp,
)
from ui_vm.cli import build_config, build_parser, main, validate_configuration  # noqa: E402
from ui_vm.commands import (  # noqa: E402
    SubprocessCommandRunner,
    SubprocessProcessHandle,
    SubprocessProcessRunner,
    _as_bytes,
)
from ui_vm.guard import ParallelsGuard, VmGuardError, _validate_host_argv  # noqa: E402
from ui_vm.lock import VmRunLock  # noqa: E402
from ui_vm.model import (  # noqa: E402
    CommandFailure,
    CommandResult,
    DriverStatus,
    DriverUnavailableError,
    POWER_PAUSED,
    POWER_RUNNING,
    POWER_STOPPED,
    POWER_SUSPENDED,
    POWER_UNKNOWN,
    Suite,
    UiVmConfig,
    UiVmError,
    VmObservation,
    VmOperation,
)
from ui_vm.parallels import (  # noqa: E402
    HARDENING_OPTIONS,
    ParallelsDriver,
    ParallelsPrlctlExecutor,
    isolation_problems,
    parse_vm_info,
    power_state,
    query_power_state,
)
from ui_vm.policy import (  # noqa: E402
    PolicyFileReader,
    VmPolicyError,
    VmTargetPolicy,
    main_checkout_root,
    parse_policy,
    resolve_policy_path,
)
from ui_vm.qemu import QemuDriver, free_tcp_port, validate_qemu_setting  # noqa: E402
from ui_vm.runner import (  # noqa: E402
    BASELINES_RELATIVE_PATH,
    CHANNEL_SOCKET,
    UiVmRunner,
    default_run_id,
    guest_ui_env,
    isolation_channel_cleanup,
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


DEFAULT_ALLOWED = ("selected-vm", "allowed-two", "allowed-three")


def make_policy(
    *,
    selected: str = "selected-vm",
    allowed: Sequence[str] = DEFAULT_ALLOWED,
    driver: str = "parallels",
) -> VmTargetPolicy:
    return parse_policy({"driver": driver, "selected": selected, "allowed": list(allowed)})


class StaticPolicyReader:
    """Owned policy-reader double returning a fixed policy or error."""

    def __init__(
        self,
        policy: VmTargetPolicy | None = None,
        *,
        error: Exception | None = None,
    ) -> None:
        self.policy = policy if policy is not None else make_policy()
        self.error = error
        self.loads = 0

    def load(self) -> VmTargetPolicy:
        self.loads += 1
        if self.error is not None:
            raise self.error
        return self.policy


class RecordingAuditSink:
    """Owned audit-sink double retaining exact records and optional failures."""

    def __init__(self, *, fail_event: str | None = None, prepare_error: Exception | None = None) -> None:
        self.records: list[dict[str, object]] = []
        self.prepared = 0
        self.fail_event = fail_event
        self.prepare_error = prepare_error

    def prepare(self) -> None:
        if self.prepare_error is not None:
            raise self.prepare_error
        self.prepared += 1

    def record(self, record: Mapping[str, object]) -> None:
        if self.fail_event == record.get("event"):
            raise AuditSinkError("audit sink unavailable")
        self.records.append(dict(record))


class RecordingRunLock:
    """Owned run-lock double exposing acquire/release events."""

    def __init__(self, error: Exception | None = None) -> None:
        self.error = error
        self.acquired = 0
        self.released = 0

    def acquire(self) -> None:
        if self.error is not None:
            raise self.error
        self.acquired += 1

    def release(self) -> None:
        self.released += 1


class StubExecutor:
    """Owned executor double for guard collaboration and validation tests."""

    def __init__(
        self,
        results: Sequence[CommandResult | Exception] = (),
        *,
        host_builder: Callable[[VmOperation], Sequence[str]] | None = None,
    ) -> None:
        self._results = list(results)
        self._host_builder = host_builder
        self._formatter = ParallelsPrlctlExecutor(CommandScript())
        self.host_calls: list[VmOperation] = []
        self.calls: list[RecordedCall] = []

    def host_argv(self, operation: VmOperation) -> tuple[str, ...]:
        self.host_calls.append(operation)
        if self._host_builder is not None:
            return tuple(self._host_builder(operation))
        return self._formatter.host_argv(operation)

    def execute(
        self,
        argv: Sequence[str],
        *,
        stdin: bytes | None = None,
        timeout: float | None = None,
    ) -> CommandResult:
        self.calls.append(RecordedCall(tuple(argv), stdin, timeout, None))
        if not self._results:
            raise AssertionError(f"unexpected VM execute: {list(argv)}")
        value = self._results.pop(0)
        if isinstance(value, BaseException):
            raise value
        return value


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
        self.query = self
        self.observation = VmObservation(self.name, available, POWER_UNKNOWN, detail)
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
        self.inspections = 0
        self.active = False

    def inspect(self) -> VmObservation:
        self.inspections += 1
        if self._check_error is not None:
            raise self._check_error
        return VmObservation(
            self._status.driver,
            self._status.available,
            self.observation.power_state,
            self._status.detail,
        )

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
        if isinstance(value, BaseException):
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

    def make_started_for_destroy(self) -> object:
        return self.make_started(ok(), ok())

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
        status = driver.query.inspect()

        # Assert
        self.assertIsInstance(status, VmObservation)
        self.assertEqual(status.driver, driver.name)
        self.assertTrue(status.available)

    def test_check_reports_unavailable_when_the_backend_cannot_run(self) -> None:
        # Arrange
        driver = self.make_unavailable()

        # Act
        status = driver.query.inspect()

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
        driver = self.make_started_for_destroy()

        # Act
        driver.destroy()

        # Assert
        self.assertEqual(self.teardown_count(driver), 1)
        self.assertFalse(self.is_provisioned(driver))

    def test_destroy_is_idempotent(self) -> None:
        # Arrange
        driver = self.make_started_for_destroy()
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

    def test_rendered_cleanup_kills_recorded_agent_and_removes_channel_files(self) -> None:
        # Arrange / Act
        cleanup = isolation_channel_cleanup()

        # Assert
        parsed = subprocess.run(["sh", "-n", "-c", cleanup], capture_output=True, text=True)
        self.assertEqual(parsed.returncode, 0, parsed.stderr)
        self.assertIn("kill -TERM", cleanup)
        self.assertIn("kill -KILL", cleanup)
        self.assertIn("rm -f /var/run/oc-fleet-ui-isolation/agent.pid", cleanup)
        self.assertIn(
            "rm -f /var/run/oc-fleet-ui-isolation/attest.sock /var/run/oc-fleet-ui-isolation/ready",
            cleanup,
        )

    def test_rendered_launch_records_agent_pid_for_revocation(self) -> None:
        # Arrange / Act
        launch = isolation_channel_launch(
            self.AGENT,
            self.LOG_PATH,
            pid_path="/var/run/oc-fleet-ui-isolation/agent.pid",
        )

        # Assert
        parsed = subprocess.run(["sh", "-n", "-c", launch], capture_output=True, text=True)
        self.assertEqual(parsed.returncode, 0, parsed.stderr)
        self.assertIn("nohup /usr/local/bin/node", launch)
        self.assertIn(" echo $! > /var/run/oc-fleet-ui-isolation/agent.pid;", launch)


# ---------------------------------------------------------------------------
# Parallels adapter
# ---------------------------------------------------------------------------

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


def healthy_info(*, target: str = "selected-vm", state: str = "running") -> list[dict[str, object]]:
    info = json.loads(json.dumps(HEALTHY_INFO))
    info[0]["Name"] = target
    info[0]["State"] = state
    return info


def vm_info_payload(*, target: str = "selected-vm", state: str = "running") -> bytes:
    return json.dumps(healthy_info(target=target, state=state)).encode()


class ParallelsDriverContractTests(DriverContract, TempMixin, unittest.TestCase):
    """The guarded Parallels adapter and in-memory driver share the driver contract."""

    def make_driver(self) -> ParallelsDriver:
        self.commands = CommandScript()
        self.policy_reader = StaticPolicyReader()
        self.audit_sink = RecordingAuditSink()
        return ParallelsDriver(
            ParallelsPrlctlExecutor(self.commands),
            self.policy_reader,
            self.audit_sink,
            run_id="contract-run",
            ready_timeout_seconds=5,
            poll_interval_seconds=1,
        )

    def make_unavailable(self) -> ParallelsDriver:
        driver = self.make_driver()
        self.commands.queue(DriverUnavailableError("prlctl is not installed"))
        return driver

    def make_unprovisioned(self) -> ParallelsDriver:
        driver = self.make_driver()
        self.commands.queue(ok(vm_info_payload(state="running")))
        return driver

    def make_started(self, *results: CommandResult | Exception) -> ParallelsDriver:
        driver = self.make_driver()
        self.commands.queue(
            ok(vm_info_payload(state="stopped")),
            ok(),
            ok(vm_info_payload(state="stopped")),
            ok(),
            *results,
        )
        driver.provision()
        driver.start()
        return driver

    def make_ready(self, *results: CommandResult | Exception) -> ParallelsDriver:
        driver = self.make_started(ok(), *results)
        driver.wait_until_ready()
        return driver

    def make_started_for_destroy(self) -> ParallelsDriver:
        driver = self.make_driver()
        self.commands.queue(
            ok(vm_info_payload(state="stopped")),
            ok(),
            ok(vm_info_payload(state="stopped")),
            ok(),
            ok(vm_info_payload(state="running")),
            ok(),
            ok(vm_info_payload(state="stopped")),
        )
        driver.provision()
        driver.start()
        return driver

    def ready_probe_count(self, driver: ParallelsDriver) -> int:
        return len(
            [
                argv
                for argv in self.commands.commands()
                if argv[:3] == ("prlctl", "exec", "selected-vm") and argv[-1] == "true"
            ]
        )

    def teardown_count(self, driver: ParallelsDriver) -> int:
        return len([argv for argv in self.commands.commands() if argv[:2] == ("prlctl", "stop")])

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
        self.assertEqual(sent[:-1], ("prlctl", "exec", "selected-vm", "--current-user"))
        self.assertEqual(shlex.split(sent[-1]), expected)

    def assert_root_request(self, driver: ParallelsDriver, argv: Sequence[str]) -> None:
        expected = ["sudo", "-n", *guest.guest_command(argv)]
        sent = self.commands.commands()[-1]
        self.assertEqual(sent[:-1], ("prlctl", "exec", "selected-vm", "--current-user"))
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
    def make_executor(self, *results: CommandResult | Exception, user: str | None = None) -> tuple[ParallelsPrlctlExecutor, CommandScript]:
        commands_double = CommandScript(results)
        self.commands = commands_double
        return ParallelsPrlctlExecutor(commands_double, vm_user=user), commands_double

    def make_driver(
        self,
        *results: CommandResult | Exception,
        user: str | None = None,
        reader: StaticPolicyReader | None = None,
        audit: RecordingAuditSink | None = None,
        clock: FakeClock | None = None,
    ) -> tuple[ParallelsDriver, CommandScript]:
        self.commands = CommandScript(results)
        self.clock_double = clock if clock is not None else FakeClock()
        self.audit = audit if audit is not None else RecordingAuditSink()
        self.reader = reader if reader is not None else StaticPolicyReader()
        driver = ParallelsDriver(
            ParallelsPrlctlExecutor(self.commands, vm_user=user),
            self.reader,
            self.audit,
            run_id="run-1",
            ready_timeout_seconds=5,
            poll_interval_seconds=1,
            command_timeout_seconds=30,
            sleep=self.clock_double.sleep,
            clock=self.clock_double.clock,
            timestamp=lambda: "2026-01-01T00:00:00.000Z",
        )
        return driver, self.commands

    def provisioned(
        self,
        *,
        initial: str = POWER_STOPPED,
        current: str | None = None,
        restore_results: Sequence[CommandResult | Exception] = (),
    ) -> tuple[ParallelsDriver, CommandScript]:
        driver, commands = self.make_driver(
            ok(vm_info_payload(state=initial)),
            ok(),
            ok(vm_info_payload(state=initial)),
        )
        driver.provision()
        if current is not None:
            commands.queue(ok(vm_info_payload(state=current)), *restore_results)
            if current != initial:
                commands.queue(ok(vm_info_payload(state=initial)))
        return driver, commands

    # -- executor contract -------------------------------------------------

    def test_executor_renders_query_argv_for_selected_vm(self) -> None:
        # Arrange
        executor, _ = self.make_executor()

        # Act
        argv = executor.host_argv(VmOperation("query", "selected-vm"))

        # Assert
        self.assertEqual(argv, ("prlctl", "list", "--info", "--json", "selected-vm"))

    def test_executor_renders_harden_argv_for_selected_vm(self) -> None:
        # Arrange
        executor, _ = self.make_executor()

        # Act
        argv = executor.host_argv(VmOperation("harden", "selected-vm"))

        # Assert
        self.assertEqual(argv, ("prlctl", "set", "selected-vm", *HARDENING_OPTIONS))

    def test_executor_renders_power_argv_for_selected_vm(self) -> None:
        # Arrange
        executor, _ = self.make_executor()

        # Act
        argv = executor.host_argv(VmOperation("suspend", "selected-vm"))

        # Assert
        self.assertEqual(argv, ("prlctl", "suspend", "selected-vm"))

    def test_executor_renders_current_user_exec_argv(self) -> None:
        # Arrange
        executor, _ = self.make_executor()

        # Act
        argv = executor.host_argv(
            VmOperation("exec", "selected-vm", guest_argv=("node", "--version"))
        )

        # Assert
        self.assertEqual(
            argv,
            ("prlctl", "exec", "selected-vm", "--current-user", "node --version"),
        )

    def test_executor_renders_named_user_exec_argv_without_credentials(self) -> None:
        # Arrange
        executor, _ = self.make_executor(user="guest-user")

        # Act
        argv = executor.host_argv(
            VmOperation("exec", "selected-vm", guest_argv=("sudo", "-n", "id"))
        )

        # Assert
        self.assertEqual(
            argv,
            ("prlctl", "exec", "selected-vm", "--user", "guest-user", "sudo -n id"),
        )

    def test_executor_rejects_exec_without_a_guest_command(self) -> None:
        # Arrange
        executor, _ = self.make_executor()

        # Act
        with self.assertRaises(UiVmError) as caught:
            executor.host_argv(VmOperation("exec", "selected-vm"))

        # Assert
        self.assertIn("without a guest command", str(caught.exception))

    def test_executor_rejects_unsupported_operation_kind(self) -> None:
        # Arrange
        executor, _ = self.make_executor()

        # Act
        with self.assertRaises(UiVmError) as caught:
            executor.host_argv(VmOperation("delete", "selected-vm"))

        # Assert
        self.assertIn("unsupported Parallels operation", str(caught.exception))

    def test_executor_delegates_argv_stdin_and_timeout_to_command_runner(self) -> None:
        # Arrange
        executor, commands_double = self.make_executor(ok(b"result"))

        # Act
        result = executor.execute(("prlctl", "list"), stdin=b"input", timeout=7)

        # Assert
        self.assertEqual(result.stdout, b"result")
        self.assertEqual(commands_double.calls[0].argv, ("prlctl", "list"))
        self.assertEqual(commands_double.calls[0].stdin, b"input")
        self.assertEqual(commands_double.calls[0].timeout, 7)

    # -- structured VM state parsing --------------------------------------

    def test_parse_vm_info_accepts_one_selected_object(self) -> None:
        # Act
        info = parse_vm_info(vm_info_payload(state="stopped"), "selected-vm")

        # Assert
        self.assertEqual(info["Name"], "selected-vm")
        self.assertEqual(info["State"], "stopped")

    def test_parse_vm_info_rejects_invalid_utf8(self) -> None:
        # Act
        with self.assertRaises(UiVmError) as caught:
            parse_vm_info(b"\xff", "selected-vm")

        # Assert
        self.assertIn("valid UTF-8 JSON", str(caught.exception))

    def test_parse_vm_info_rejects_malformed_json(self) -> None:
        # Act
        with self.assertRaises(UiVmError) as caught:
            parse_vm_info(b"{not json", "selected-vm")

        # Assert
        self.assertIn("valid JSON", str(caught.exception))

    def test_parse_vm_info_rejects_non_array_payload(self) -> None:
        # Act
        with self.assertRaises(UiVmError) as caught:
            parse_vm_info(b"{}", "selected-vm")

        # Assert
        self.assertIn("VM object array", str(caught.exception))

    def test_parse_vm_info_rejects_multiple_vm_entries(self) -> None:
        # Arrange
        payload = json.dumps(healthy_info() + healthy_info()).encode()

        # Act
        with self.assertRaises(UiVmError) as caught:
            parse_vm_info(payload, "selected-vm")

        # Assert
        self.assertIn("2 VM entries instead of one", str(caught.exception))

    def test_parse_vm_info_rejects_non_object_vm_entry(self) -> None:
        # Act
        with self.assertRaises(UiVmError) as caught:
            parse_vm_info(b"[1]", "selected-vm")

        # Assert
        self.assertIn("non-object entry", str(caught.exception))

    def test_parse_vm_info_rejects_wrong_vm_name(self) -> None:
        # Arrange
        payload = json.dumps(healthy_info(target="other-vm")).encode()

        # Act
        with self.assertRaises(UiVmError) as caught:
            parse_vm_info(payload, "selected-vm")

        # Assert
        self.assertIn("instead of selected 'selected-vm'", str(caught.exception))

    def test_power_state_maps_running_alias(self) -> None:
        # Act
        state = power_state({"State": "running"})

        # Assert
        self.assertEqual(state, POWER_RUNNING)

    def test_power_state_maps_stopped_alias_case_insensitively(self) -> None:
        # Act
        state = power_state({"State": " Stopped "})

        # Assert
        self.assertEqual(state, POWER_STOPPED)

    def test_power_state_maps_suspended_alias(self) -> None:
        # Act
        state = power_state({"State": "suspended"})

        # Assert
        self.assertEqual(state, POWER_SUSPENDED)

    def test_power_state_maps_paused_alias(self) -> None:
        # Act
        state = power_state({"State": "paused"})

        # Assert
        self.assertEqual(state, POWER_PAUSED)

    def test_power_state_marks_missing_or_non_string_state_unknown(self) -> None:
        # Act
        state = power_state({"State": None})

        # Assert
        self.assertEqual(state, POWER_UNKNOWN)

    def test_power_state_marks_unexpected_state_unknown(self) -> None:
        # Act
        state = power_state({"State": "starting"})

        # Assert
        self.assertEqual(state, POWER_UNKNOWN)

    def test_query_power_state_parses_structurally_valid_info(self) -> None:
        # Arrange
        result = ok(vm_info_payload(state="running"))

        # Act
        state = query_power_state(result, "selected-vm")

        # Assert
        self.assertEqual(state, POWER_RUNNING)

    # -- check -------------------------------------------------------------

    def test_check_reports_selected_vm_available_when_state_is_known(self) -> None:
        # Arrange
        driver, commands_double = self.make_driver(ok(vm_info_payload(state="running")))

        # Act
        status = driver.query.inspect()

        # Assert
        self.assertTrue(status.available)
        self.assertIn("selected-vm", status.detail)
        self.assertIn("running", status.detail)
        self.assertEqual(commands_double.calls[0].argv, ("prlctl", "list", "--info", "--json", "selected-vm"))
        self.assertEqual(commands_double.calls[0].timeout, 30)
        self.assertEqual([record["event"] for record in self.audit.records], ["intent", "outcome"])

    def test_check_reports_unavailable_when_state_is_unknown(self) -> None:
        # Arrange
        driver, _ = self.make_driver(ok(vm_info_payload(state="mystery")))

        # Act
        status = driver.query.inspect()

        # Assert
        self.assertFalse(status.available)
        self.assertIn("power state is unknown", status.detail)

    def test_check_reports_unavailable_on_malformed_info_payload(self) -> None:
        # Arrange
        driver, _ = self.make_driver(ok(b"not-json"))

        # Act
        status = driver.query.inspect()

        # Assert
        self.assertFalse(status.available)
        self.assertIn("valid JSON", status.detail)

    def test_check_reports_unavailable_on_failed_query(self) -> None:
        # Arrange
        driver, _ = self.make_driver(failed(2, stderr=b"query failed"))

        # Act
        status = driver.query.inspect()

        # Assert
        self.assertFalse(status.available)
        self.assertIn("exit code 2", status.detail)
        self.assertIn("query failed", status.detail)

    def test_check_reports_unavailable_when_prlctl_cannot_run(self) -> None:
        # Arrange
        driver, _ = self.make_driver(DriverUnavailableError("prlctl missing"))

        # Act
        status = driver.query.inspect()

        # Assert
        self.assertFalse(status.available)
        self.assertIn("prlctl missing", status.detail)

    # -- provision and headless isolation ---------------------------------

    def test_provision_queries_hardens_and_verifies_only_selected_vm(self) -> None:
        # Arrange
        driver, commands_double = self.make_driver(
            ok(vm_info_payload(state="stopped")),
            ok(),
            ok(vm_info_payload(state="stopped")),
        )

        # Act
        driver.provision()

        # Assert
        self.assertTrue(driver._provisioned)
        self.assertEqual(driver._initial_power, POWER_STOPPED)
        self.assertEqual(
            commands_double.commands(),
            [
                ("prlctl", "list", "--info", "--json", "selected-vm"),
                ("prlctl", "set", "selected-vm", *HARDENING_OPTIONS),
                ("prlctl", "list", "--info", "--json", "selected-vm"),
            ],
        )
        self.assertNotIn("clone", " ".join(" ".join(argv) for argv in commands_double.commands()))
        self.assertNotIn("delete", " ".join(" ".join(argv) for argv in commands_double.commands()))

    def test_provision_rejects_already_prepared_selected_vm(self) -> None:
        # Arrange
        driver, commands_double = self.make_driver(
            ok(vm_info_payload(state="stopped")),
            ok(),
            ok(vm_info_payload(state="stopped")),
        )
        driver.provision()

        # Act
        with self.assertRaises(UiVmError) as caught:
            driver.provision()

        # Assert
        self.assertIn("already prepared", str(caught.exception))
        self.assertEqual(len(commands_double.calls), 3)

    def test_provision_refuses_unknown_initial_power_before_hardening(self) -> None:
        # Arrange
        driver, commands_double = self.make_driver(ok(vm_info_payload(state="mystery")))

        # Act
        with self.assertRaises(UiVmError) as caught:
            driver.provision()

        # Assert
        self.assertIn("power state is unknown", str(caught.exception))
        self.assertFalse(driver._provisioned)
        self.assertEqual(len(commands_double.calls), 1)

    def test_provision_propagates_failed_hardening_command(self) -> None:
        # Arrange
        driver, commands_double = self.make_driver(
            ok(vm_info_payload(state="stopped")),
            failed(1, stderr=b"harden failed"),
        )

        # Act
        with self.assertRaises(CommandFailure) as caught:
            driver.provision()

        # Assert
        self.assertIn("harden failed", str(caught.exception))
        self.assertFalse(driver._provisioned)
        self.assertEqual(len(commands_double.calls), 2)

    def test_provision_refuses_to_boot_when_isolation_verification_fails(self) -> None:
        # Arrange
        unhardened = healthy_info()
        unhardened[0]["Startup and Shutdown"] = {"Startup view": "window"}
        driver, commands_double = self.make_driver(
            ok(vm_info_payload(state="stopped")),
            ok(),
            ok(json.dumps(unhardened).encode()),
        )

        # Act
        with self.assertRaises(UiVmError) as caught:
            driver.provision()

        # Assert
        self.assertIn("could not be verified as fixed", str(caught.exception))
        self.assertFalse(driver._provisioned)
        self.assertEqual(len(commands_double.calls), 3)

    # -- power transitions ------------------------------------------------

    def test_start_requires_provision_before_power_transition(self) -> None:
        # Arrange
        driver, _ = self.make_driver()

        # Act
        with self.assertRaises(UiVmError) as caught:
            driver.start()

        # Assert
        self.assertIn("call provision before start", str(caught.exception))

    def test_start_starts_selected_vm_when_initially_stopped(self) -> None:
        # Arrange
        driver, commands_double = self.make_driver(
            ok(vm_info_payload(state="stopped")),
            ok(),
            ok(vm_info_payload(state="stopped")),
            ok(),
        )
        driver.provision()

        # Act
        driver.start()

        # Assert
        self.assertEqual(commands_double.commands()[-1], ("prlctl", "start", "selected-vm"))

    def test_start_resumes_selected_vm_when_initially_suspended(self) -> None:
        # Arrange
        driver, commands_double = self.make_driver(
            ok(vm_info_payload(state="suspended")),
            ok(),
            ok(vm_info_payload(state="suspended")),
            ok(),
        )
        driver.provision()

        # Act
        driver.start()

        # Assert
        self.assertEqual(commands_double.commands()[-1], ("prlctl", "resume", "selected-vm"))

    def test_start_keeps_already_running_selected_vm_without_power_command(self) -> None:
        # Arrange
        driver, commands_double = self.make_driver(
            ok(vm_info_payload(state="running")),
            ok(),
            ok(vm_info_payload(state="running")),
        )
        driver.provision()

        # Act
        driver.start()

        # Assert
        self.assertEqual(len(commands_double.calls), 3)
        self.assertEqual(driver._initial_power, POWER_RUNNING)

    def test_start_propagates_failed_power_command(self) -> None:
        # Arrange
        driver, _ = self.make_driver(
            ok(vm_info_payload(state="stopped")),
            ok(),
            ok(vm_info_payload(state="stopped")),
            failed(4, stderr=b"cannot start"),
        )
        driver.provision()

        # Act
        with self.assertRaises(CommandFailure) as caught:
            driver.start()

        # Assert
        self.assertIn("cannot start", str(caught.exception))

    # -- readiness, guest execution, and copies ---------------------------

    def test_wait_until_ready_retries_until_selected_vm_probe_succeeds(self) -> None:
        # Arrange
        driver, commands_double = self.make_driver(failed(1, stderr=b"not ready"), ok())

        # Act
        driver.wait_until_ready()

        # Assert
        self.assertEqual(len(commands_double.calls), 2)
        self.assertEqual(commands_double.calls[0].timeout, 30)
        self.assertIn("not ready", self.audit.records[1]["stderr"])

    def test_wait_until_ready_retries_after_transport_failure(self) -> None:
        # Arrange
        driver, commands_double = self.make_driver(DriverUnavailableError("temporary"), ok())

        # Act
        driver.wait_until_ready()

        # Assert
        self.assertEqual(len(commands_double.calls), 2)

    def test_wait_until_ready_times_out_with_last_stdout_or_stderr_detail(self) -> None:
        # Arrange
        driver, commands_double = self.make_driver(
            failed(1, stdout=b"stdout detail"),
            failed(1, stderr=b"stderr detail"),
            failed(1, stdout=b"final stdout"),
            failed(1, stderr=b"final stderr"),
            failed(1, stderr=b"final stderr"),
        )

        # Act
        with self.assertRaises(DriverUnavailableError) as caught:
            driver.wait_until_ready()

        # Assert
        self.assertIn("did not become ready within 5 seconds", str(caught.exception))
        self.assertIn("final", str(caught.exception))
        self.assertEqual(len(commands_double.calls), 5)

    def test_exec_runs_guest_command_with_current_user_and_command_timeout(self) -> None:
        # Arrange
        driver, commands_double = self.make_driver(ok(b"v24"))
        expected = guest.guest_command(["node", "--version"])

        # Act
        result = driver.exec(["node", "--version"])

        # Assert
        self.assertEqual(result.stdout, b"v24")
        self.assertEqual(commands_double.calls[0].argv[:4], ("prlctl", "exec", "selected-vm", "--current-user"))
        self.assertEqual(shlex.split(commands_double.calls[0].argv[-1]), expected)
        self.assertEqual(commands_double.calls[0].timeout, 30)

    def test_exec_uses_named_user_and_requested_cwd_env_and_timeout(self) -> None:
        # Arrange
        driver, commands_double = self.make_driver(ok(), user="guest-user")

        # Act
        driver.exec(["node", "--test"], cwd="/repo/plugin", env={"CI": "1"}, timeout=9)

        # Assert
        call = commands_double.calls[0]
        self.assertEqual(call.argv[:5], ("prlctl", "exec", "selected-vm", "--user", "guest-user"))
        self.assertEqual(shlex.split(call.argv[-1]), guest.guest_command(["node", "--test"], cwd="/repo/plugin", env={"CI": "1"}))
        self.assertEqual(call.timeout, 9)

    def test_exec_returns_nonzero_result_without_raising(self) -> None:
        # Arrange
        driver, _ = self.make_driver(failed(7, stderr=b"failed"))

        # Act
        result = driver.exec(["false"])

        # Assert
        self.assertEqual(result.returncode, 7)
        self.assertFalse(result.succeeded)

    def test_exec_root_wraps_guest_command_in_noninteractive_sudo(self) -> None:
        # Arrange
        driver, commands_double = self.make_driver(ok())
        expected = ["sudo", "-n", *guest.guest_command(["id", "-u"])]

        # Act
        driver.exec_root(["id", "-u"])

        # Assert
        self.assertEqual(shlex.split(commands_double.calls[0].argv[-1]), expected)

    def test_copy_in_streams_tar_into_selected_vm(self) -> None:
        # Arrange
        source = Path(self.make_temp()) / "source"
        source.mkdir()
        (source / "file.txt").write_text("payload", encoding="utf-8")
        driver, commands_double = self.make_driver(ok())

        # Act
        driver.copy_in(source, "/tmp/target path")

        # Assert
        call = commands_double.calls[0]
        self.assertEqual(call.argv[:4], ("prlctl", "exec", "selected-vm", "--current-user"))
        self.assertIn("/tmp/target path", call.argv[-1])
        self.assertIsNotNone(call.stdin)
        self.assertEqual(call.timeout, 30)

    def test_copy_in_propagates_failure(self) -> None:
        # Arrange
        source = Path(self.make_temp()) / "source"
        source.mkdir()
        (source / "file.txt").write_text("payload", encoding="utf-8")
        driver, _ = self.make_driver(failed(2, stderr=b"copy denied"))

        # Act
        with self.assertRaises(CommandFailure) as caught:
            driver.copy_in(source, "/tmp/dest")

        # Assert
        self.assertIn("copy denied", str(caught.exception))

    def test_copy_out_extracts_tar_from_selected_vm(self) -> None:
        # Arrange
        source = Path(self.make_temp()) / "source"
        source.mkdir()
        (source / "artifact.txt").write_text("result", encoding="utf-8")
        payload = tar_directory(source, ())
        destination = Path(self.make_temp()) / "destination"
        driver, commands_double = self.make_driver(ok(payload))

        # Act
        driver.copy_out("/tmp/results", destination)

        # Assert
        self.assertEqual((destination / "artifact.txt").read_text(encoding="utf-8"), "result")
        self.assertIn("/tmp/results", commands_double.calls[0].argv[-1])

    def test_copy_out_propagates_failure_without_extracting(self) -> None:
        # Arrange
        destination = Path(self.make_temp()) / "destination"
        driver, _ = self.make_driver(failed(2, stderr=b"read denied"))

        # Act
        with self.assertRaises(CommandFailure) as caught:
            driver.copy_out("/tmp/results", destination)

        # Assert
        self.assertIn("read denied", str(caught.exception))
        self.assertFalse(destination.exists())

    # -- teardown restores initial power without destructive VM operations

    def test_destroy_before_provision_does_not_touch_selected_vm(self) -> None:
        # Arrange
        driver, commands_double = self.make_driver()

        # Act
        driver.destroy()

        # Assert
        self.assertEqual(commands_double.calls, [])
        self.assertFalse(driver._provisioned)

    def test_destroy_no_restore_when_power_matches_initial(self) -> None:
        # Arrange
        driver, commands_double = self.provisioned(initial=POWER_STOPPED, current=POWER_STOPPED)

        # Act
        driver.destroy()

        # Assert
        self.assertEqual(len(commands_double.calls), 4)
        self.assertEqual(commands_double.commands()[-1], ("prlctl", "list", "--info", "--json", "selected-vm"))
        self.assertFalse(driver._provisioned)

    def test_destroy_stops_selected_vm_when_initially_stopped(self) -> None:
        # Arrange
        driver, commands_double = self.provisioned(initial=POWER_STOPPED, current=POWER_RUNNING, restore_results=[ok()])

        # Act
        driver.destroy()

        # Assert
        self.assertEqual(commands_double.commands()[-2], ("prlctl", "stop", "selected-vm"))
        self.assertEqual(commands_double.calls[-2].timeout, 120)
        self.assertEqual(commands_double.commands()[-1], ("prlctl", "list", "--info", "--json", "selected-vm"))
        self.assertFalse(driver._provisioned)

    def test_destroy_keeps_provisioned_when_restore_command_fails(self) -> None:
        # Arrange
        driver, _ = self.provisioned(
            initial=POWER_STOPPED,
            current=POWER_RUNNING,
            restore_results=[failed(4, stderr=b"stop failed")],
        )

        # Act
        with self.assertRaises(CommandFailure) as caught:
            driver.destroy()

        # Assert
        self.assertIn("stop failed", str(caught.exception))
        self.assertTrue(driver._provisioned)

    def test_destroy_restores_running_selected_vm_to_suspended(self) -> None:
        # Arrange
        driver, commands_double = self.provisioned(initial=POWER_SUSPENDED, current=POWER_RUNNING, restore_results=[ok()])

        # Act
        driver.destroy()

        # Assert
        self.assertEqual(commands_double.commands()[-2], ("prlctl", "suspend", "selected-vm"))
        self.assertEqual(commands_double.commands()[-1], ("prlctl", "list", "--info", "--json", "selected-vm"))

    def test_destroy_starts_then_suspends_stopped_selected_vm_initially_suspended(self) -> None:
        # Arrange
        driver, commands_double = self.provisioned(
            initial=POWER_SUSPENDED,
            current=POWER_STOPPED,
            restore_results=[ok(), ok()],
        )

        # Act
        driver.destroy()

        # Assert
        self.assertEqual(
            commands_double.commands()[-3:-1],
            [("prlctl", "start", "selected-vm"), ("prlctl", "suspend", "selected-vm")],
        )
        self.assertEqual(commands_double.commands()[-1], ("prlctl", "list", "--info", "--json", "selected-vm"))

    def test_destroy_resumes_suspended_selected_vm_initially_running(self) -> None:
        # Arrange
        driver, commands_double = self.provisioned(initial=POWER_RUNNING, current=POWER_SUSPENDED, restore_results=[ok()])

        # Act
        driver.destroy()

        # Assert
        self.assertEqual(commands_double.commands()[-2], ("prlctl", "resume", "selected-vm"))
        self.assertEqual(commands_double.commands()[-1], ("prlctl", "list", "--info", "--json", "selected-vm"))

    def test_destroy_starts_stopped_selected_vm_initially_running(self) -> None:
        # Arrange
        driver, commands_double = self.provisioned(initial=POWER_RUNNING, current=POWER_STOPPED, restore_results=[ok()])

        # Act
        driver.destroy()

        # Assert
        self.assertEqual(commands_double.commands()[-2], ("prlctl", "start", "selected-vm"))
        self.assertEqual(commands_double.commands()[-1], ("prlctl", "list", "--info", "--json", "selected-vm"))

    def test_destroy_refuses_unknown_current_power_and_keeps_provisioned(self) -> None:
        # Arrange
        driver, _ = self.provisioned(initial=POWER_STOPPED, current="mystery")

        # Act
        with self.assertRaises(UiVmError) as caught:
            driver.destroy()

        # Assert
        self.assertIn("power state is unknown", str(caught.exception))
        self.assertTrue(driver._provisioned)

    def test_constructor_refuses_invalid_policy_before_any_vm_call(self) -> None:
        # Arrange
        commands_double = CommandScript()
        reader = StaticPolicyReader(error=VmPolicyError("policy invalid"))

        # Act
        with self.assertRaises(VmPolicyError):
            ParallelsDriver(
                ParallelsPrlctlExecutor(commands_double),
                reader,
                RecordingAuditSink(),
                run_id="run-1",
            )

        # Assert
        self.assertEqual(commands_double.calls, [])

    def test_executor_renders_drop_state_stop_argv(self) -> None:
        # Arrange
        executor, _ = self.make_executor()

        # Act
        argv = executor.host_argv(VmOperation("stop", "selected-vm", drop_state=True))

        # Assert
        self.assertEqual(argv, ("prlctl", "stop", "selected-vm", "--drop-state"))

    def test_executor_rejects_drop_state_on_non_stop_operation(self) -> None:
        # Arrange
        executor, _ = self.make_executor()

        # Act
        with self.assertRaises(UiVmError) as caught:
            executor.host_argv(VmOperation("start", "selected-vm", drop_state=True))

        # Assert
        self.assertIn("drop_state is supported only for stop", str(caught.exception))

    def test_query_reports_paused_selected_vm_unavailable(self) -> None:
        # Arrange
        driver, _ = self.make_driver(ok(vm_info_payload(state="paused")))

        # Act
        observation = driver.query.inspect()

        # Assert
        self.assertFalse(observation.available)
        self.assertEqual(observation.power_state, POWER_PAUSED)
        self.assertIn("power state is paused", observation.detail)

    def test_provision_rejects_paused_selected_vm_before_hardening(self) -> None:
        # Arrange
        driver, commands_double = self.make_driver(ok(vm_info_payload(state="paused")))

        # Act
        with self.assertRaises(UiVmError) as caught:
            driver.provision()

        # Assert
        self.assertIn("power state is paused", str(caught.exception))
        self.assertEqual(len(commands_double.calls), 1)
        self.assertFalse(driver._provisioned)

    def test_destroy_refuses_paused_current_state_and_keeps_provisioned(self) -> None:
        # Arrange
        driver, _ = self.provisioned(initial=POWER_STOPPED, current=POWER_PAUSED)

        # Act
        with self.assertRaises(UiVmError) as caught:
            driver.destroy()

        # Assert
        self.assertIn("power state is paused", str(caught.exception))
        self.assertTrue(driver._provisioned)

    def test_destroy_restores_suspended_state_to_stopped_with_drop_state_and_verifies(self) -> None:
        # Arrange
        driver, commands_double = self.provisioned(
            initial=POWER_STOPPED,
            current=POWER_SUSPENDED,
            restore_results=[ok()],
        )

        # Act
        driver.destroy()

        # Assert
        self.assertEqual(commands_double.commands()[-2], ("prlctl", "stop", "selected-vm", "--drop-state"))
        self.assertEqual(commands_double.commands()[-1], ("prlctl", "list", "--info", "--json", "selected-vm"))
        self.assertFalse(driver._provisioned)

    def test_destroy_rejects_mismatched_verified_restore_state(self) -> None:
        # Arrange
        driver, commands_double = self.make_driver(
            ok(vm_info_payload(state="stopped")),
            ok(),
            ok(vm_info_payload(state="stopped")),
        )
        driver.provision()
        commands_double.queue(
            ok(vm_info_payload(state="running")),
            ok(),
            ok(vm_info_payload(state="running")),
        )

        # Act
        with self.assertRaises(UiVmError) as caught:
            driver.destroy()

        # Assert
        self.assertIn("after restore", str(caught.exception))
        self.assertTrue(driver._provisioned)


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
        self.assertIn("restored selected VM teardown power state", logger_lines)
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

    def test_run_revokes_guest_channel_even_with_keep(self) -> None:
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
        self.assertEqual(driver.root_executed[-1].argv, ("sh", "-c", isolation_channel_cleanup()))

    def test_run_audit_failure_during_suite_latches_and_stops_further_vm_commands(self) -> None:
        # Arrange
        workspace, artifacts = self.make_paths()
        exec_results, root_results = channel_queues()
        exec_results.append(AuditSinkError("audit unavailable during suite"))
        driver = FakeVmDriver(exec_results=exec_results, root_results=root_results)
        runner_object = UiVmRunner(driver, run_id_factory=lambda: "run-1")

        # Act
        with self.assertRaises(AuditSinkError) as caught:
            runner_object.run(make_config(workspace, artifacts))

        # Assert
        self.assertIn("audit unavailable during suite", str(caught.exception))
        self.assertEqual(len(driver.root_executed), 2)
        self.assertEqual(driver.copy_outs, [])
        self.assertEqual(driver.destroyed, 0)
        log = (artifacts / "run-1" / "run.log").read_text(encoding="utf-8")
        self.assertIn("audit failure latched", log)
        self.assertIn("unmatched intent", log)

    def test_run_audit_failure_during_cleanup_stops_collection_and_teardown(self) -> None:
        # Arrange
        workspace, artifacts = self.make_paths()
        exec_results, root_results = channel_queues()
        exec_results.extend([ok(), ok()])
        root_results.append(AuditSinkError("audit failure during cleanup"))
        driver = FakeVmDriver(exec_results=exec_results, root_results=root_results)
        runner_object = UiVmRunner(driver, run_id_factory=lambda: "run-1")

        # Act
        with self.assertRaises(AuditSinkError) as caught:
            runner_object.run(make_config(workspace, artifacts))

        # Assert
        self.assertIn("audit failure during cleanup", str(caught.exception))
        self.assertEqual(driver.copy_outs, [])
        self.assertEqual(driver.destroyed, 0)
        self.assertEqual(len(driver.root_executed), 3)

    def test_run_audit_failure_in_cleanup_preserves_earlier_suite_failure(self) -> None:
        # Arrange
        workspace, artifacts = self.make_paths()
        exec_results, root_results = channel_queues()
        exec_results.append(CommandFailure("suite", result(124)))
        root_results.append(AuditSinkError("audit failure during cleanup"))
        driver = FakeVmDriver(exec_results=exec_results, root_results=root_results)
        runner_object = UiVmRunner(driver, run_id_factory=lambda: "run-1")

        # Act
        with self.assertRaises(CommandFailure) as caught:
            runner_object.run(make_config(workspace, artifacts))

        # Assert
        self.assertIn("suite failed", str(caught.exception))
        self.assertEqual(driver.destroyed, 0)
        self.assertEqual(driver.copy_outs, [])

    def test_run_audit_failure_during_collection_stops_teardown_and_fails(self) -> None:
        # Arrange
        workspace, artifacts = self.make_paths()
        exec_results, root_results = channel_queues()
        exec_results.extend([ok(), AuditSinkError("audit failure during collection")])
        driver = FakeVmDriver(exec_results=exec_results, root_results=root_results)
        runner_object = UiVmRunner(driver, run_id_factory=lambda: "run-1")

        # Act
        with self.assertRaises(AuditSinkError) as caught:
            runner_object.run(make_config(workspace, artifacts))

        # Assert
        self.assertIn("audit failure during collection", str(caught.exception))
        self.assertEqual(driver.destroyed, 0)
        self.assertEqual(len(driver.root_executed), 3)

    def test_run_collection_audit_failure_preserves_earlier_suite_failure(self) -> None:
        # Arrange
        workspace, artifacts = self.make_paths()
        exec_results, root_results = channel_queues()
        exec_results.extend([CommandFailure("suite", result(124)), AuditSinkError("collection audit failed")])
        driver = FakeVmDriver(exec_results=exec_results, root_results=root_results)
        runner_object = UiVmRunner(driver, run_id_factory=lambda: "run-1")

        # Act
        with self.assertRaises(CommandFailure) as caught:
            runner_object.run(make_config(workspace, artifacts))

        # Assert
        self.assertIn("suite failed", str(caught.exception))
        self.assertEqual(driver.destroyed, 0)

    def test_run_audit_failure_during_teardown_latches_and_fails(self) -> None:
        # Arrange
        workspace, artifacts = self.make_paths()
        exec_results, root_results = channel_queues()
        exec_results.extend([ok(), ok()])
        driver = FakeVmDriver(
            exec_results=exec_results,
            root_results=root_results,
            destroy_error=AuditSinkError("audit failure during teardown"),
        )
        runner_object = UiVmRunner(driver, run_id_factory=lambda: "run-1")

        # Act
        with self.assertRaises(AuditSinkError) as caught:
            runner_object.run(make_config(workspace, artifacts))

        # Assert
        self.assertIn("audit failure during teardown", str(caught.exception))
        self.assertEqual(driver.destroyed, 1)
        log = (artifacts / "run-1" / "run.log").read_text(encoding="utf-8")
        self.assertIn("audit failure latched during teardown", log)

    def test_run_reports_channel_cleanup_command_failure(self) -> None:
        # Arrange
        workspace, artifacts = self.make_paths()
        exec_results, root_results = channel_queues()
        exec_results.extend([ok(), ok()])
        root_results.append(failed(5, stderr=b"kill denied"))
        driver = FakeVmDriver(exec_results=exec_results, root_results=root_results)
        runner_object = UiVmRunner(driver, run_id_factory=lambda: "run-1")

        # Act
        with self.assertRaises(UiVmError) as caught:
            runner_object.run(make_config(workspace, artifacts))

        # Assert
        self.assertIn("could not revoke the root-owned isolation channel", str(caught.exception))
        self.assertIn("kill denied", str(caught.exception))
        self.assertEqual(driver.destroyed, 1)

    def test_run_reports_cleanup_and_suite_failures_together(self) -> None:
        # Arrange
        workspace, artifacts = self.make_paths()
        exec_results, root_results = channel_queues()
        exec_results.extend([failed(3), ok()])
        root_results.append(failed(5, stderr=b"kill denied"))
        driver = FakeVmDriver(exec_results=exec_results, root_results=root_results)
        runner_object = UiVmRunner(driver, run_id_factory=lambda: "run-1")

        # Act
        with self.assertRaises(UiVmError) as caught:
            runner_object.run(make_config(workspace, artifacts))

        # Assert
        self.assertIn("suite failed with exit code 3; cleanup also failed", str(caught.exception))
        self.assertEqual(driver.destroyed, 1)

    def test_run_wraps_generic_channel_cleanup_failure(self) -> None:
        # Arrange
        workspace, artifacts = self.make_paths()
        exec_results, root_results = channel_queues()
        exec_results.extend([ok(), ok()])
        root_results.append(RuntimeError("cleanup transport broke"))
        driver = FakeVmDriver(exec_results=exec_results, root_results=root_results)
        runner_object = UiVmRunner(driver, run_id_factory=lambda: "run-1")

        # Act
        with self.assertRaises(UiVmError) as caught:
            runner_object.run(make_config(workspace, artifacts))

        # Assert
        self.assertIn("isolation channel cleanup failed", str(caught.exception))
        self.assertIn("cleanup transport broke", str(caught.exception))

    def test_run_propagates_base_exception_during_cleanup(self) -> None:
        # Arrange
        workspace, artifacts = self.make_paths()
        exec_results, root_results = channel_queues()
        exec_results.extend([ok(), ok()])
        root_results.append(KeyboardInterrupt("operator interrupted cleanup"))
        driver = FakeVmDriver(exec_results=exec_results, root_results=root_results)
        runner_object = UiVmRunner(driver, run_id_factory=lambda: "run-1")

        # Act
        with self.assertRaises(KeyboardInterrupt) as caught:
            runner_object.run(make_config(workspace, artifacts))

        # Assert
        self.assertIn("operator interrupted cleanup", str(caught.exception))

    def test_run_propagates_base_exception_during_collection(self) -> None:
        # Arrange
        workspace, artifacts = self.make_paths()
        exec_results, root_results = channel_queues()
        exec_results.extend([ok(), KeyboardInterrupt("operator interrupted collection")])
        driver = FakeVmDriver(exec_results=exec_results, root_results=root_results)
        runner_object = UiVmRunner(driver, run_id_factory=lambda: "run-1")

        # Act
        with self.assertRaises(KeyboardInterrupt) as caught:
            runner_object.run(make_config(workspace, artifacts))

        # Assert
        self.assertIn("operator interrupted collection", str(caught.exception))

    def test_run_propagates_base_exception_during_teardown(self) -> None:
        # Arrange
        workspace, artifacts = self.make_paths()
        exec_results, root_results = channel_queues()
        exec_results.extend([ok(), ok()])
        driver = FakeVmDriver(
            exec_results=exec_results,
            root_results=root_results,
            destroy_error=KeyboardInterrupt("operator interrupted teardown"),
        )
        runner_object = UiVmRunner(driver, run_id_factory=lambda: "run-1")

        # Act
        with self.assertRaises(KeyboardInterrupt) as caught:
            runner_object.run(make_config(workspace, artifacts))

        # Assert
        self.assertIn("operator interrupted teardown", str(caught.exception))

    def test_run_teardown_audit_failure_preserves_earlier_suite_failure(self) -> None:
        # Arrange
        workspace, artifacts = self.make_paths()
        exec_results, root_results = channel_queues()
        exec_results.append(CommandFailure("suite", result(124)))
        driver = FakeVmDriver(
            exec_results=exec_results,
            root_results=root_results,
            destroy_error=AuditSinkError("audit failure during teardown"),
        )
        runner_object = UiVmRunner(driver, run_id_factory=lambda: "run-1")

        # Act
        with self.assertRaises(CommandFailure) as caught:
            runner_object.run(make_config(workspace, artifacts, artifact_paths=()))

        # Assert
        self.assertIn("suite failed", str(caught.exception))
        self.assertEqual(driver.destroyed, 1)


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

    def write_policy(self, root: Path, **overrides: object) -> Path:
        document: dict[str, object] = {
            "driver": "parallels",
            "selected": "selected-vm",
            "allowed": list(DEFAULT_ALLOWED),
        }
        document.update(overrides)
        path = root / ".fleet" / "vm-targets.json"
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(json.dumps(document), encoding="utf-8")
        return path

    def test_validate_configuration_accepts_default_parallels_selection(self) -> None:
        # Arrange
        args = self.parse()

        # Act
        outcome = validate_configuration(args, {})

        # Assert
        self.assertIsNone(outcome)

    def test_validate_configuration_accepts_explicit_parallels_from_env(self) -> None:
        # Arrange
        args = self.parse()

        # Act
        outcome = validate_configuration(args, {"OC_FLEET_VM_DRIVER": "parallels"})

        # Assert
        self.assertIsNone(outcome)

    def test_validate_configuration_rejects_unsupported_driver_argument(self) -> None:
        # Arrange
        args = self.parse("--driver", "qemu")

        # Act
        with self.assertRaises(UiVmError) as caught:
            validate_configuration(args, {})

        # Assert
        self.assertIn("not allowed", str(caught.exception))

    def test_validate_configuration_rejects_unsupported_driver_environment(self) -> None:
        # Arrange
        args = self.parse()

        # Act
        with self.assertRaises(UiVmError) as caught:
            validate_configuration(args, {"OC_FLEET_VM_DRIVER": "auto"})

        # Assert
        self.assertIn("not allowed", str(caught.exception))

    def test_validate_configuration_rejects_base_argument(self) -> None:
        # Arrange
        args = self.parse("--base", "placeholder-base")

        # Act
        with self.assertRaises(UiVmError) as caught:
            validate_configuration(args, {})

        # Assert
        self.assertIn("base VM/image settings", str(caught.exception))

    def test_validate_configuration_rejects_base_environment(self) -> None:
        # Arrange
        args = self.parse()

        # Act
        with self.assertRaises(UiVmError) as caught:
            validate_configuration(args, {"OC_FLEET_VM_BASE": "placeholder-base"})

        # Assert
        self.assertIn("base VM/image settings", str(caught.exception))

    def test_validate_configuration_rejects_qemu_ssh_key(self) -> None:
        # Arrange
        args = self.parse("--ssh-key", "/tmp/placeholder-key")

        # Act
        with self.assertRaises(UiVmError) as caught:
            validate_configuration(args, {})

        # Assert
        self.assertIn("QEMU driver settings", str(caught.exception))

    def test_validate_configuration_rejects_nondefault_ssh_user(self) -> None:
        # Arrange
        args = self.parse("--ssh-user", "other-user")

        # Act
        with self.assertRaises(UiVmError) as caught:
            validate_configuration(args, {})

        # Assert
        self.assertIn("QEMU driver settings", str(caught.exception))

    def test_validate_configuration_rejects_qemu_binary(self) -> None:
        # Arrange
        args = self.parse("--qemu-binary", "placeholder-qemu")

        # Act
        with self.assertRaises(UiVmError) as caught:
            validate_configuration(args, {})

        # Assert
        self.assertIn("QEMU driver settings", str(caught.exception))

    def test_validate_configuration_rejects_nondefault_qemu_img(self) -> None:
        # Arrange
        args = self.parse("--qemu-img", "placeholder-img")

        # Act
        with self.assertRaises(UiVmError) as caught:
            validate_configuration(args, {})

        # Assert
        self.assertIn("QEMU driver settings", str(caught.exception))

    def test_validate_configuration_rejects_qemu_machine(self) -> None:
        # Arrange
        args = self.parse("--qemu-machine", "virt")

        # Act
        with self.assertRaises(UiVmError) as caught:
            validate_configuration(args, {})

        # Assert
        self.assertIn("QEMU driver settings", str(caught.exception))

    def test_validate_configuration_rejects_qemu_cpu(self) -> None:
        # Arrange
        args = self.parse("--qemu-cpu", "host")

        # Act
        with self.assertRaises(UiVmError) as caught:
            validate_configuration(args, {})

        # Assert
        self.assertIn("QEMU driver settings", str(caught.exception))

    def test_validate_configuration_rejects_qemu_firmware(self) -> None:
        # Arrange
        args = self.parse("--qemu-firmware", "/tmp/placeholder-firmware")

        # Act
        with self.assertRaises(UiVmError) as caught:
            validate_configuration(args, {})

        # Assert
        self.assertIn("QEMU driver settings", str(caught.exception))

    def test_validate_configuration_rejects_memory_override(self) -> None:
        # Arrange
        args = self.parse("--memory-mb", "2048")

        # Act
        with self.assertRaises(UiVmError) as caught:
            validate_configuration(args, {})

        # Assert
        self.assertIn("QEMU driver settings", str(caught.exception))

    def test_validate_configuration_rejects_cpu_override(self) -> None:
        # Arrange
        args = self.parse("--cpus", "2")

        # Act
        with self.assertRaises(UiVmError) as caught:
            validate_configuration(args, {})

        # Assert
        self.assertIn("QEMU driver settings", str(caught.exception))

    def test_main_rejects_base_before_policy_audit_or_driver_work(self) -> None:
        # Arrange
        root = self.make_temp()
        errors: list[str] = []

        # Act
        exit_code = main(
            ["--base", "placeholder-base"],
            env={},
            repo_root=root,
            driver_factory=lambda: (_ for _ in ()).throw(AssertionError("driver must not be created")),
            error=errors.append,
        )

        # Assert
        self.assertEqual(exit_code, 2)
        self.assertIn("base VM/image settings", errors[-1])
        self.assertFalse((root / ".fleet").exists())

    def test_main_fails_closed_when_local_policy_is_missing(self) -> None:
        # Arrange
        root = self.make_temp()
        errors: list[str] = []

        # Act
        exit_code = main(
            ["--check"],
            env={},
            repo_root=root,
            driver_factory=lambda: (_ for _ in ()).throw(AssertionError("driver must not be created")),
            error=errors.append,
        )

        # Assert
        self.assertEqual(exit_code, 2)
        self.assertIn("cannot read VM target policy", errors[-1])
        self.assertFalse((root / ".fleet").exists())

    def test_main_fails_closed_when_local_policy_json_is_malformed(self) -> None:
        # Arrange
        root = self.make_temp()
        policy_path = root / ".fleet" / "vm-targets.json"
        policy_path.parent.mkdir(parents=True)
        policy_path.write_text("{broken", encoding="utf-8")
        errors: list[str] = []

        # Act
        exit_code = main(["--check"], env={}, repo_root=root, error=errors.append)

        # Assert
        self.assertEqual(exit_code, 2)
        self.assertIn("not valid JSON", errors[-1])
        self.assertFalse((root / ".fleet" / "logs").exists())
        self.assertFalse((root / ".fleet" / "locks").exists())

    def test_main_fails_closed_when_selected_vm_is_not_allowed(self) -> None:
        # Arrange
        root = self.make_temp()
        self.write_policy(
            root,
            selected="selected-vm",
            allowed=["allowed-one", "allowed-two", "allowed-three"],
        )
        errors: list[str] = []

        # Act
        exit_code = main(["--check"], env={}, repo_root=root, error=errors.append)

        # Assert
        self.assertEqual(exit_code, 2)
        self.assertIn("selected VM must be one of the allowed VMs", errors[-1])
        self.assertFalse((root / ".fleet" / "logs").exists())

    def test_main_check_default_boundary_audits_selected_vm_before_and_after_query(self) -> None:
        # Arrange
        root = self.make_temp()
        self.write_policy(root)
        commands = CommandScript([ok(vm_info_payload(state="running"))])
        messages: list[str] = []

        # Act
        exit_code = main(
            ["--check"],
            env={},
            repo_root=root,
            command_runner=commands,
            run_id_factory=lambda: "run-check",
            logger=messages.append,
            error=lambda message: self.fail(message),
        )

        # Assert
        self.assertEqual(exit_code, 0)
        self.assertIn("available", messages[-1])
        self.assertEqual(
            commands.calls[0].argv,
            ("prlctl", "list", "--info", "--json", "selected-vm"),
        )
        audit_path = root / ".fleet" / "logs" / "ui-vm" / "run-check.jsonl"
        self.assertTrue(audit_path.is_file())
        self.assertEqual(stat.S_IMODE(audit_path.stat().st_mode), 0o600)
        records = [json.loads(line) for line in audit_path.read_text(encoding="utf-8").splitlines()]
        self.assertEqual([record["event"] for record in records], ["intent", "outcome"])
        self.assertEqual(records[0]["vm"], "selected-vm")
        self.assertEqual(records[0]["operation"], "query")
        self.assertEqual(records[0]["host_argv"], ["prlctl", "list", "--info", "--json", "selected-vm"])
        self.assertEqual(records[0]["pre_power"], "unknown")
        self.assertEqual(records[1]["exit_code"], 0)
        self.assertEqual(records[1]["pre_power"], "unknown")
        self.assertEqual(records[1]["post_power"], "running")
        self.assertEqual(records[1]["timed_out"], False)
        self.assertIsInstance(records[1]["duration_ms"], int)
        lock_path = VmRunLock(root / ".fleet" / "locks", "selected-vm").path
        self.assertTrue(lock_path.is_file())
        self.assertEqual(stat.S_IMODE(lock_path.stat().st_mode), 0o600)

    def test_main_check_returns_two_when_selected_vm_is_unavailable(self) -> None:
        # Arrange
        root = self.make_temp()
        self.write_policy(root)
        commands = CommandScript([failed(2, stderr=b"query failed")])
        messages: list[str] = []

        # Act
        exit_code = main(
            ["--check"],
            env={},
            repo_root=root,
            command_runner=commands,
            run_id_factory=lambda: "run-check",
            logger=messages.append,
            error=lambda message: self.fail(message),
        )

        # Assert
        self.assertEqual(exit_code, 2)
        self.assertIn("unavailable", messages[-1])
        audit_path = root / ".fleet" / "logs" / "ui-vm" / "run-check.jsonl"
        records = [json.loads(line) for line in audit_path.read_text(encoding="utf-8").splitlines()]
        self.assertEqual(records[1]["exit_code"], 2)
        self.assertEqual(records[1]["post_power"], "unknown")
        self.assertIn("query failed", records[1]["stderr"])

    def test_main_resolves_main_policy_and_audit_from_linked_worktree(self) -> None:
        # Arrange
        base = self.make_temp()
        main_root = base / "main"
        gitdir = main_root / ".git" / "worktrees" / "linked"
        gitdir.mkdir(parents=True)
        (gitdir / "commondir").write_text("../..\n", encoding="utf-8")
        policy_path = main_root / ".fleet" / "vm-targets.json"
        policy_path.parent.mkdir(parents=True)
        policy_path.write_text(
            json.dumps(
                {
                    "driver": "parallels",
                    "selected": "selected-vm",
                    "allowed": list(DEFAULT_ALLOWED),
                }
            ),
            encoding="utf-8",
        )
        worktree = base / "linked"
        worktree.mkdir()
        (worktree / ".git").write_text(
            "gitdir: ../main/.git/worktrees/linked\n",
            encoding="utf-8",
        )
        messages: list[str] = []
        driver = FakeVmDriver(detail="selected ready")

        # Act
        exit_code = main(
            ["--check"],
            env={},
            repo_root=worktree,
            driver_factory=lambda: driver,
            run_id_factory=lambda: "linked-run",
            logger=messages.append,
            error=lambda message: self.fail(message),
        )

        # Assert
        self.assertEqual(exit_code, 0)
        self.assertIn("available", messages[-1])
        self.assertTrue((main_root / ".fleet" / "logs" / "ui-vm" / "linked-run.jsonl").is_file())
        self.assertFalse((worktree / ".fleet").exists())

    def test_main_check_wires_owned_policy_audit_lock_and_read_only_query_ports(self) -> None:
        # Arrange
        root = self.make_temp()
        reader = StaticPolicyReader()
        sink = RecordingAuditSink()
        lock = RecordingRunLock()
        messages: list[str] = []
        driver = FakeVmDriver(detail="selected ready")

        # Act
        exit_code = main(
            ["--check"],
            env={},
            repo_root=root,
            driver_factory=lambda: driver,
            policy_reader=reader,
            audit_sink=sink,
            run_lock=lock,
            run_id_factory=lambda: "run-1",
            logger=messages.append,
            error=lambda message: self.fail(message),
        )

        # Assert
        self.assertEqual(exit_code, 0)
        self.assertEqual(messages[-1], "fake: available: selected ready")
        self.assertEqual(reader.loads, 1)
        self.assertEqual(sink.prepared, 1)
        self.assertEqual(lock.acquired, 1)
        self.assertEqual(lock.released, 1)
        self.assertEqual(driver.inspections, 1)
        self.assertEqual((driver.provisioned, driver.started, driver.destroyed), (0, 0, 0))

    def test_main_releases_lock_when_audit_prepare_fails(self) -> None:
        # Arrange
        root = self.make_temp()
        sink = RecordingAuditSink(prepare_error=AuditSinkError("audit unavailable"))
        lock = RecordingRunLock()
        errors: list[str] = []

        # Act
        exit_code = main(
            ["--check"],
            env={},
            repo_root=root,
            driver_factory=lambda: (_ for _ in ()).throw(AssertionError("driver must not be created")),
            policy_reader=StaticPolicyReader(),
            audit_sink=sink,
            run_lock=lock,
            error=errors.append,
        )

        # Assert
        self.assertEqual(exit_code, 2)
        self.assertIn("audit unavailable", errors[-1])
        self.assertEqual(sink.prepared, 0)
        self.assertEqual(lock.acquired, 1)
        self.assertEqual(lock.released, 1)

    def test_main_reports_locked_selected_vm_without_preparing_audit(self) -> None:
        # Arrange
        root = self.make_temp()
        sink = RecordingAuditSink()
        lock = RecordingRunLock(error=UiVmError("another UI VM run is active"))
        errors: list[str] = []

        # Act
        exit_code = main(
            ["--check"],
            env={},
            repo_root=root,
            policy_reader=StaticPolicyReader(),
            audit_sink=sink,
            run_lock=lock,
            error=errors.append,
        )

        # Assert
        self.assertEqual(exit_code, 2)
        self.assertIn("another UI VM run is active", errors[-1])
        self.assertEqual(sink.prepared, 0)
        self.assertEqual(lock.acquired, 0)
        self.assertEqual(lock.released, 0)

    def test_main_fails_closed_when_injected_policy_reader_raises(self) -> None:
        # Arrange
        root = self.make_temp()
        reader = StaticPolicyReader(error=VmPolicyError("policy rejected"))
        sink = RecordingAuditSink()
        lock = RecordingRunLock()
        errors: list[str] = []

        # Act
        exit_code = main(
            ["--check"],
            env={},
            repo_root=root,
            policy_reader=reader,
            audit_sink=sink,
            run_lock=lock,
            error=errors.append,
        )

        # Assert
        self.assertEqual(exit_code, 2)
        self.assertIn("policy rejected", errors[-1])
        self.assertEqual(sink.prepared, 0)
        self.assertEqual(lock.acquired, 0)

    def test_main_reports_configuration_error_after_preparing_audit(self) -> None:
        # Arrange
        root = self.make_temp()
        sink = RecordingAuditSink()
        lock = RecordingRunLock()
        errors: list[str] = []

        # Act
        exit_code = main(
            ["--update-baselines", "--review-note", "short"],
            env={},
            repo_root=root,
            driver_factory=lambda: FakeVmDriver(),
            policy_reader=StaticPolicyReader(),
            audit_sink=sink,
            run_lock=lock,
            error=errors.append,
        )

        # Assert
        self.assertEqual(exit_code, 2)
        self.assertIn("at least", errors[-1])
        self.assertEqual(sink.prepared, 1)
        self.assertEqual(lock.acquired, 1)
        self.assertEqual(lock.released, 1)

    def test_main_reports_driver_factory_error_and_releases_lock(self) -> None:
        # Arrange
        root = self.make_temp()
        sink = RecordingAuditSink()
        lock = RecordingRunLock()
        errors: list[str] = []

        # Act
        exit_code = main(
            ["--check"],
            env={},
            repo_root=root,
            policy_reader=StaticPolicyReader(),
            audit_sink=sink,
            run_lock=lock,
            driver_factory=lambda: (_ for _ in ()).throw(UiVmError("factory failed")),
            error=errors.append,
        )

        # Assert
        self.assertEqual(exit_code, 2)
        self.assertIn("factory failed", errors[-1])
        self.assertEqual(sink.prepared, 1)
        self.assertEqual(lock.released, 1)

    def test_main_runs_injected_driver_through_runner_with_owned_ports(self) -> None:
        # Arrange
        root = self.make_temp()
        exec_results, root_results = channel_queues()
        exec_results.append(ok())
        driver = FakeVmDriver(exec_results=exec_results, root_results=root_results)
        sink = RecordingAuditSink()
        lock = RecordingRunLock()
        errors: list[str] = []

        # Act
        exit_code = main(
            [
                "--skip-setup",
                "--workspace",
                str(root / "workspace"),
                "--artifacts",
                str(root / "artifacts"),
            ],
            env={},
            repo_root=root,
            driver_factory=lambda: driver,
            policy_reader=StaticPolicyReader(),
            audit_sink=sink,
            run_lock=lock,
            run_id_factory=lambda: "run-1",
            logger=lambda _message: None,
            error=errors.append,
        )

        # Assert
        self.assertEqual(exit_code, 0)
        self.assertEqual(errors, [])
        self.assertEqual(len(driver.copy_ins), 1)
        self.assertEqual(driver.destroyed, 1)
        self.assertEqual(sink.prepared, 1)
        self.assertEqual((lock.acquired, lock.released), (1, 1))

    def test_main_rejects_policy_path_override_before_lock_audit_or_driver(self) -> None:
        # Arrange
        root = self.make_temp()
        self.write_policy(root)
        errors: list[str] = []

        # Act
        exit_code = main(
            ["--check"],
            env={"OC_FLEET_VM_TARGETS": "local-targets.json"},
            repo_root=root,
            driver_factory=lambda: (_ for _ in ()).throw(AssertionError("driver must not be created")),
            error=errors.append,
        )

        # Assert
        self.assertEqual(exit_code, 2)
        self.assertIn("sole VM assignment authority", errors[-1])
        self.assertFalse((root / ".fleet" / "logs").exists())
        self.assertFalse((root / ".fleet" / "locks").exists())

    def test_main_rejects_non_parallels_snapshot_drift_before_dispatch(self) -> None:
        # Arrange
        root = self.make_temp()
        commands = CommandScript([ok(vm_info_payload(state="running"))])
        first_policy = VmTargetPolicy("parallels", "selected-vm", tuple(DEFAULT_ALLOWED))
        drifted_policy = VmTargetPolicy("parallels", "allowed-two", tuple(DEFAULT_ALLOWED))

        class DriftingPolicyReader:
            def __init__(self) -> None:
                self._policies = iter((first_policy, drifted_policy))
                self.loads = 0

            def load(self) -> VmTargetPolicy:
                self.loads += 1
                return next(self._policies)

        reader = DriftingPolicyReader()
        sink = RecordingAuditSink()
        messages: list[str] = []
        errors: list[str] = []

        # Act
        exit_code = main(
            ["--check"],
            env={},
            repo_root=root,
            command_runner=commands,
            policy_reader=reader,
            audit_sink=sink,
            run_id_factory=lambda: "drift-run",
            logger=messages.append,
            error=errors.append,
        )

        # Assert
        self.assertEqual(exit_code, 2)
        self.assertEqual(reader.loads, 2)
        self.assertIn("VM target policy drifted", errors[-1])
        self.assertEqual(commands.calls, [])
        self.assertEqual(sink.prepared, 1)
        self.assertEqual(sink.records, [])
        self.assertTrue(VmRunLock(root / ".fleet" / "locks", "selected-vm").path.is_file())
        self.assertFalse(VmRunLock(root / ".fleet" / "locks", "allowed-two").path.exists())

    def test_main_check_accepts_driver_exposing_only_query_inspect(self) -> None:
        # Arrange
        root = self.make_temp()
        observation = VmObservation("inspect-only", True, "running", "selected ready")
        messages: list[str] = []

        class QueryOnlyDriver:
            name = "inspect-only"

            def inspect(self) -> VmObservation:
                return observation

        # Act
        exit_code = main(
            ["--check"],
            env={},
            repo_root=root,
            driver_factory=lambda: QueryOnlyDriver(),
            policy_reader=StaticPolicyReader(),
            audit_sink=RecordingAuditSink(),
            run_lock=RecordingRunLock(),
            logger=messages.append,
            error=lambda message: self.fail(message),
        )

        # Assert
        self.assertEqual(exit_code, 0)
        self.assertEqual(messages[-1], "inspect-only: available: selected ready")

    def test_main_rejects_driver_without_a_query_port(self) -> None:
        # Arrange
        errors: list[str] = []

        # Act
        exit_code = main(
            ["--check"],
            env={},
            repo_root=self.make_temp(),
            driver_factory=lambda: object(),
            policy_reader=StaticPolicyReader(),
            audit_sink=RecordingAuditSink(),
            run_lock=RecordingRunLock(),
            error=errors.append,
        )

        # Assert
        self.assertEqual(exit_code, 2)
        self.assertIn("does not expose a read-only query port", errors[-1])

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
    def test_the_entry_point_fails_closed_when_local_policy_is_missing(self) -> None:
        # Arrange
        script = Path(__file__).with_name("run_ui_tests_vm.py")
        missing_root = self.make_temp()
        stderr = io.StringIO()

        # Act
        with mock.patch.object(sys, "argv", [str(script)]), mock.patch(
            "ui_vm.cli.main_checkout_root", return_value=missing_root
        ), redirect_stderr(stderr), self.assertRaises(SystemExit) as caught:
            runpy.run_path(str(script), run_name="__main__")

        # Assert
        self.assertEqual(caught.exception.code, 2)
        self.assertIn("cannot read VM target policy", stderr.getvalue())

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
        self.assertIn("selected assigned Parallels VM", stdout.getvalue())


if __name__ == "__main__":
    unittest.main()
