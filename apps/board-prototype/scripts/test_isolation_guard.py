#!/usr/bin/env python3
"""Tests for the board app fail-closed VM isolation guard.

Policy tests are state-based unit or collaboration tests over the owned
filesystem, process, and channel ports. The real Unix-socket transport, the
macOS sysctl adapter, and the launch scripts themselves are exercised only at
their external process or socket boundary; no native board window is launched.
"""

from __future__ import annotations

import contextlib
import importlib.util
import io
import os
import pathlib
import runpy
import shlex
import shutil
import socket
import subprocess
import sys
import tempfile
import threading
import unittest
import unittest.mock

SCRIPT_DIR = pathlib.Path(__file__).resolve().parent
REPO_ROOT = SCRIPT_DIR.parents[2]
SPEC = importlib.util.spec_from_file_location("board_isolation_guard", SCRIPT_DIR / "isolation_guard.py")
assert SPEC is not None and SPEC.loader is not None
guard = importlib.util.module_from_spec(SPEC)
sys.modules[SPEC.name] = guard
SPEC.loader.exec_module(guard)


class FakeFacts:
    """Controllable channel-facts double for the ownership policy."""

    def __init__(
        self,
        *,
        info: guard.SocketInfo | None = None,
        error: OSError | None = None,
        uid: int | None = 501,
        writable: bool = False,
    ) -> None:
        self.info = info
        self.error = error
        self.uid = uid
        self.writable = writable

    def lstat(self, path: str) -> guard.SocketInfo:
        if self.error is not None:
            raise self.error
        assert self.info is not None
        return self.info

    def current_uid(self) -> int | None:
        return self.uid

    def can_write(self, path: str) -> bool:
        return self.writable


class ChannelServer:
    """A one-shot real Unix-socket server for the channel transport test."""

    def __init__(self, path: pathlib.Path, response: bytes | None) -> None:
        self._listener = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
        self._listener.bind(str(path))
        self._listener.listen(1)
        self._response = response
        self._thread = threading.Thread(target=self._serve, daemon=True)
        self._thread.start()

    def _serve(self) -> None:
        connection, _ = self._listener.accept()
        with connection:
            connection.recv(4096)
            if self._response is not None:
                connection.sendall(self._response)
        self._listener.close()

    def close(self) -> None:
        self._thread.join(timeout=5)
        self._listener.close()


class VirtualizationDetectionTests(unittest.TestCase):
    """State-based unit tests with injected kernel fact readers."""

    def test_system_file_reader_returns_file_contents(self) -> None:
        # Arrange
        with tempfile.TemporaryDirectory() as temp:
            path = pathlib.Path(temp, "product_name")
            path.write_text("QEMU\n", encoding="utf-8")

            # Act
            result = guard.read_system_file(str(path))

        # Assert
        self.assertEqual(result, "QEMU\n")

    def test_system_file_reader_treats_a_missing_file_as_no_fact(self) -> None:
        # Act
        result = guard.read_system_file("/nonexistent/board-prototype-fact")

        # Assert
        self.assertIsNone(result)

    def test_macos_hypervisor_report_accepts_one(self) -> None:
        # Arrange
        with tempfile.TemporaryDirectory() as temp:
            sysctl = pathlib.Path(temp, "sysctl")
            sysctl.write_text("#!/bin/sh\necho 1\n", encoding="utf-8")
            sysctl.chmod(0o755)

            # Act
            result = guard.read_mac_virtualization(str(sysctl))

        # Assert
        self.assertEqual(result, "hypervisor")

    def test_macos_hypervisor_report_treats_zero_as_bare_metal(self) -> None:
        # Arrange
        with tempfile.TemporaryDirectory() as temp:
            sysctl = pathlib.Path(temp, "sysctl")
            sysctl.write_text("#!/bin/sh\necho 0\n", encoding="utf-8")
            sysctl.chmod(0o755)

            # Act
            result = guard.read_mac_virtualization(str(sysctl))

        # Assert
        self.assertIsNone(result)

    def test_macos_hypervisor_report_treats_a_failed_command_as_unknown(self) -> None:
        # Arrange
        with tempfile.TemporaryDirectory() as temp:
            sysctl = pathlib.Path(temp, "sysctl")
            sysctl.write_text("#!/bin/sh\nexit 1\n", encoding="utf-8")
            sysctl.chmod(0o755)

            # Act
            result = guard.read_mac_virtualization(str(sysctl))

        # Assert
        self.assertIsNone(result)

    def test_macos_hypervisor_report_treats_a_missing_command_as_unknown(self) -> None:
        # Act
        result = guard.read_mac_virtualization("/nonexistent/board-prototype-sysctl")

        # Assert
        self.assertIsNone(result)

    def test_darwin_uses_the_macos_reader(self) -> None:
        # Act
        result = guard.detect_virtualization(
            "darwin",
            lambda path: None,
            lambda: "hypervisor",
        )

        # Assert
        self.assertEqual(result, "hypervisor")

    def test_the_real_macos_platform_name_is_recognized(self) -> None:
        # Act
        result = guard.detect_virtualization(
            "Darwin",
            lambda path: None,
            lambda: "hypervisor",
        )

        # Assert
        self.assertEqual(result, "hypervisor")

    def test_the_real_linux_platform_name_is_recognized(self) -> None:
        # Act
        result = guard.detect_virtualization(
            "Linux",
            lambda path: "QEMU Standard PC\n" if path.endswith("product_name") else None,
            lambda: None,
        )

        # Assert
        self.assertEqual(result, "dmi:qemu")

    def test_an_unsupported_platform_reports_no_virtualization(self) -> None:
        # Act
        result = guard.detect_virtualization("windows", lambda path: None, lambda: "hypervisor")

        # Assert
        self.assertIsNone(result)

    def test_linux_dmi_vendor_is_a_virtualization_signal(self) -> None:
        # Act
        result = guard.detect_virtualization(
            "linux",
            lambda path: "QEMU Standard PC\n" if path.endswith("product_name") else None,
            lambda: None,
        )

        # Assert
        self.assertEqual(result, "dmi:qemu")

    def test_linux_hypervisor_type_is_a_virtualization_signal(self) -> None:
        # Arrange
        facts = {"/sys/hypervisor/type": "xen\n"}

        # Act
        result = guard.detect_virtualization(
            "linux",
            lambda path: facts.get(path),
            lambda: None,
        )

        # Assert
        self.assertEqual(result, "xen")

    def test_linux_cpuinfo_hypervisor_flag_is_a_virtualization_signal(self) -> None:
        # Arrange
        facts = {"/proc/cpuinfo": "flags : fpu hypervisor vmx\n"}

        # Act
        result = guard.detect_virtualization(
            "linux",
            lambda path: facts.get(path),
            lambda: None,
        )

        # Assert
        self.assertEqual(result, "hypervisor")

    def test_linux_without_any_hypervisor_fact_is_bare_metal(self) -> None:
        # Act
        result = guard.detect_virtualization("linux", lambda path: "", lambda: None)

        # Assert
        self.assertIsNone(result)

    def test_current_virtualization_reads_a_macos_hypervisor_report(self) -> None:
        # Arrange
        with tempfile.TemporaryDirectory() as temp:
            sysctl = pathlib.Path(temp, "sysctl")
            sysctl.write_text("#!/bin/sh\necho 1\n", encoding="utf-8")
            sysctl.chmod(0o755)

            # Act
            result = guard.current_virtualization(
                lambda: "Darwin",
                lambda path: None,
                lambda: guard.read_mac_virtualization(str(sysctl)),
            )

        # Assert
        self.assertEqual(result, "hypervisor")

    def test_current_virtualization_reads_linux_kernel_facts(self) -> None:
        # Arrange
        facts = {"/sys/hypervisor/type": "xen\n"}

        # Act
        result = guard.current_virtualization(
            lambda: "Linux",
            lambda path: facts.get(path),
            lambda: None,
        )

        # Assert
        self.assertEqual(result, "xen")


class PathContainmentTests(unittest.TestCase):
    """State-based unit tests for physical path containment."""

    def test_existing_path_resolves_physically(self) -> None:
        # Arrange
        with tempfile.TemporaryDirectory() as temp:
            directory = pathlib.Path(temp, "repo")
            directory.mkdir()

            # Act
            result = guard.canonical_path(directory)

        # Assert
        self.assertEqual(result, os.path.realpath(directory))

    def test_missing_path_is_anchored_to_its_existing_ancestor(self) -> None:
        # Arrange
        with tempfile.TemporaryDirectory() as temp:
            directory = pathlib.Path(temp, "repo")
            directory.mkdir()

            # Act
            result = guard.canonical_path(directory / "not" / "yet")

        # Assert
        self.assertEqual(result, os.path.join(os.path.realpath(directory), "not", "yet"))

    def test_equal_paths_are_inside_each_other(self) -> None:
        # Arrange
        with tempfile.TemporaryDirectory() as temp:

            # Act
            result = guard.is_inside(temp, temp)

        # Assert
        self.assertTrue(result)

    def test_a_nested_path_is_inside_its_parent(self) -> None:
        # Arrange
        with tempfile.TemporaryDirectory() as temp:
            child = pathlib.Path(temp, "repo", "plugin")
            child.mkdir(parents=True)

            # Act
            result = guard.is_inside(child, temp)

        # Assert
        self.assertTrue(result)

    def test_a_sibling_path_is_outside_its_parent(self) -> None:
        # Arrange
        with tempfile.TemporaryDirectory() as temp:
            parent = pathlib.Path(temp, "repo")
            sibling = pathlib.Path(temp, "other")
            parent.mkdir()
            sibling.mkdir()

            # Act
            result = guard.is_inside(sibling, parent)

        # Assert
        self.assertFalse(result)


class ChannelSocketPolicyTests(unittest.TestCase):
    """State-based unit tests for the root-owned channel policy."""

    def test_missing_socket_is_refused(self) -> None:
        # Arrange
        facts = FakeFacts(error=FileNotFoundError("missing"))

        # Act
        result = guard.socket_problem("/var/run/oc-fleet-ui-isolation/attest.sock", facts)

        # Assert
        self.assertEqual(result, "the isolation channel socket is missing")

    def test_a_regular_file_is_refused(self) -> None:
        # Arrange
        facts = FakeFacts(info=guard.SocketInfo(False, 0))

        # Act
        result = guard.socket_problem("/var/run/oc-fleet-ui-isolation/attest.sock", facts)

        # Assert
        self.assertEqual(result, "the isolation channel path is not a Unix socket")

    def test_a_socket_not_owned_by_root_is_refused(self) -> None:
        # Arrange
        facts = FakeFacts(info=guard.SocketInfo(True, 501))

        # Act
        result = guard.socket_problem("/var/run/oc-fleet-ui-isolation/attest.sock", facts)

        # Assert
        self.assertEqual(result, "the isolation channel socket is not owned by root")

    def test_an_unknown_current_user_is_refused(self) -> None:
        # Arrange
        facts = FakeFacts(info=guard.SocketInfo(True, 0), uid=None)

        # Act
        result = guard.socket_problem("/var/run/oc-fleet-ui-isolation/attest.sock", facts)

        # Assert
        self.assertEqual(result, "the current user cannot be determined")

    def test_a_root_test_process_is_refused(self) -> None:
        # Arrange
        facts = FakeFacts(info=guard.SocketInfo(True, 0), uid=0)

        # Act
        result = guard.socket_problem("/var/run/oc-fleet-ui-isolation/attest.sock", facts)

        # Assert
        self.assertEqual(result, "the test process runs as root")

    def test_a_test_user_writable_directory_is_refused(self) -> None:
        # Arrange
        facts = FakeFacts(info=guard.SocketInfo(True, 0), writable=True)

        # Act
        result = guard.socket_problem("/var/run/oc-fleet-ui-isolation/attest.sock", facts)

        # Assert
        self.assertEqual(result, "the isolation channel directory is writable by the test user")

    def test_a_root_owned_socket_in_a_read_only_directory_is_accepted(self) -> None:
        # Arrange
        facts = FakeFacts(info=guard.SocketInfo(True, 0), writable=False)

        # Act
        result = guard.socket_problem("/var/run/oc-fleet-ui-isolation/attest.sock", facts)

        # Assert
        self.assertIsNone(result)


class SystemChannelFactsTests(unittest.TestCase):
    """True external-boundary integration tests for the filesystem adapter."""

    def test_real_socket_metadata_reports_the_socket_and_owner(self) -> None:
        # Arrange
        with tempfile.TemporaryDirectory() as temp:
            path = pathlib.Path(temp, "attest.sock")
            listener = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
            listener.bind(str(path))
            facts = guard.SystemChannelFacts()
            try:
                # Act
                info = facts.lstat(str(path))
            finally:
                listener.close()

        # Assert
        self.assertTrue(info.is_socket)
        self.assertEqual(info.uid, os.getuid())

    def test_real_regular_file_is_not_a_socket(self) -> None:
        # Arrange
        with tempfile.TemporaryDirectory() as temp:
            path = pathlib.Path(temp, "attest.sock")
            path.write_text("not a socket\n", encoding="utf-8")
            facts = guard.SystemChannelFacts()

            # Act
            info = facts.lstat(str(path))

        # Assert
        self.assertFalse(info.is_socket)

    def test_current_uid_matches_the_process_uid(self) -> None:
        # Act
        uid = guard.SystemChannelFacts().current_uid()

        # Assert
        self.assertEqual(uid, os.getuid())

    def test_can_write_checks_the_real_directory(self) -> None:
        # Arrange
        with tempfile.TemporaryDirectory() as temp:
            facts = guard.SystemChannelFacts()

            # Act
            writable = facts.can_write(temp)
            missing = facts.can_write(str(pathlib.Path(temp, "missing")))

        # Assert
        self.assertTrue(writable)
        self.assertFalse(missing)


class ChannelTransportTests(unittest.TestCase):
    """True external-boundary integration tests for the Unix-socket transport."""

    def test_live_socket_returns_the_attestation_line(self) -> None:
        # Arrange
        with tempfile.TemporaryDirectory() as temp:
            path = pathlib.Path(temp, "attest.sock")
            server = ChannelServer(path, b'{"run":"run-1","repo":"/repo","nonce":"nonce"}\n')
            try:
                # Act
                text = guard.read_channel(str(path), "nonce")
            finally:
                server.close()

        # Assert
        self.assertEqual(text, '{"run":"run-1","repo":"/repo","nonce":"nonce"}\n')

    def test_a_socket_that_closes_without_a_reply_returns_none(self) -> None:
        # Arrange
        with tempfile.TemporaryDirectory() as temp:
            path = pathlib.Path(temp, "attest.sock")
            server = ChannelServer(path, None)
            try:
                # Act
                text = guard.read_channel(str(path), "nonce")
            finally:
                server.close()

        # Assert
        self.assertIsNone(text)

    def test_a_missing_socket_returns_none(self) -> None:
        # Arrange
        with tempfile.TemporaryDirectory() as temp:
            path = pathlib.Path(temp, "missing.sock")

            # Act
            text = guard.read_channel(str(path), "nonce")

        # Assert
        self.assertIsNone(text)

    def test_missing_attestation_text_is_rejected(self) -> None:
        # Act
        result = guard.parse_attestation(None)

        # Assert
        self.assertIsNone(result)

    def test_invalid_json_is_rejected(self) -> None:
        # Act
        result = guard.parse_attestation("{not json")

        # Assert
        self.assertIsNone(result)

    def test_a_non_object_attestation_is_rejected(self) -> None:
        # Act
        result = guard.parse_attestation('["run-1"]')

        # Assert
        self.assertIsNone(result)

    def test_an_object_attestation_is_parsed(self) -> None:
        # Act
        result = guard.parse_attestation('{"run":"run-1"}')

        # Assert
        self.assertEqual(result, {"run": "run-1"})


class ChannelCompositionTests(unittest.TestCase):
    """Collaboration tests for the policy-plus-transport channel adapter."""

    def test_a_rejected_socket_never_probes_the_transport(self) -> None:
        # Arrange
        probed: list[str] = []
        facts = FakeFacts(error=FileNotFoundError("missing"))

        def reader(path: str, nonce: str) -> str:
            probed.append(path)
            return '{"run":"run-1"}'

        # Act
        result = guard.attest_channel(
            "/var/run/oc-fleet-ui-isolation/attest.sock",
            "nonce",
            facts=facts,
            reader=reader,
        )

        # Assert
        self.assertIsNone(result)
        self.assertEqual(probed, [])

    def test_an_accepted_socket_returns_the_parsed_transport_reply(self) -> None:
        # Arrange
        facts = FakeFacts(info=guard.SocketInfo(True, 0), writable=False)

        def reader(path: str, nonce: str) -> str:
            return '{"run":"run-1","repo":"/repo","nonce":"nonce"}\n'

        # Act
        result = guard.attest_channel(
            "/var/run/oc-fleet-ui-isolation/attest.sock",
            "nonce",
            facts=facts,
            reader=reader,
        )

        # Assert
        self.assertEqual(result, {"run": "run-1", "repo": "/repo", "nonce": "nonce"})

    def test_the_default_system_facts_reject_a_missing_socket(self) -> None:
        # Arrange
        with tempfile.TemporaryDirectory() as temp:
            path = str(pathlib.Path(temp, "missing.sock"))

            # Act
            result = guard.attest_channel(path, "nonce")

        # Assert
        self.assertIsNone(result)


class VerificationPolicyTests(unittest.TestCase):
    """State-based unit tests for the runtime attestation policy."""

    def setUp(self) -> None:
        self._temp = tempfile.TemporaryDirectory()
        self.repo = pathlib.Path(self._temp.name, "repo")
        self.repo.mkdir()
        self.channel_path = "/var/run/oc-fleet-ui-isolation/attest.sock"

    def tearDown(self) -> None:
        self._temp.cleanup()

    def env(self, **overrides: str) -> dict[str, str]:
        values = {
            guard.MARKER_ENV: "vm",
            guard.CHANNEL_ENV: self.channel_path,
            guard.RUN_ENV: "run-1",
        }
        values.update(overrides)
        return values

    def echo(self, **values: object):
        def attest(path: str, nonce: str) -> dict[str, object]:
            return {"nonce": nonce, **values}

        return attest

    def test_a_missing_or_unknown_marker_is_refused(self) -> None:
        # Act
        problem = guard.verification_problem("", self.env(), str(self.repo), "hypervisor", self.echo())

        # Assert
        self.assertIn("marker is missing or unknown", problem or "")

    def test_a_missing_virtualization_report_is_refused(self) -> None:
        # Act
        problem = guard.verification_problem("vm", self.env(), str(self.repo), None, self.echo())

        # Assert
        self.assertIn("does not report a virtualized kernel", problem or "")

    def test_a_missing_channel_path_is_refused(self) -> None:
        # Arrange
        env = self.env()
        del env[guard.CHANNEL_ENV]

        # Act
        problem = guard.verification_problem("vm", env, str(self.repo), "hypervisor", self.echo())

        # Assert
        self.assertIn("channel is missing", problem or "")

    def test_a_relative_channel_path_is_refused(self) -> None:
        # Arrange
        env = self.env(**{guard.CHANNEL_ENV: "relative.sock"})

        # Act
        problem = guard.verification_problem("vm", env, str(self.repo), "hypervisor", self.echo())

        # Assert
        self.assertIn("channel path is not absolute", problem or "")

    def test_an_unanswered_challenge_is_refused(self) -> None:
        # Act
        problem = guard.verification_problem(
            "vm", self.env(), str(self.repo), "hypervisor", lambda path, nonce: None
        )

        # Assert
        self.assertIn("did not attest this run", problem or "")

    def test_a_mismatched_nonce_is_refused(self) -> None:
        # Arrange
        channel = lambda path, nonce: {"nonce": "different", "run": "run-1", "repo": str(self.repo)}

        # Act
        problem = guard.verification_problem("vm", self.env(), str(self.repo), "hypervisor", channel)

        # Assert
        self.assertIn("answered a different challenge", problem or "")

    def test_a_missing_expected_run_is_refused(self) -> None:
        # Arrange
        env = self.env()
        del env[guard.RUN_ENV]

        # Act
        problem = guard.verification_problem(
            "vm", env, str(self.repo), "hypervisor", self.echo(run="run-1", repo=str(self.repo))
        )

        # Assert
        self.assertIn("no expected run", problem or "")

    def test_a_mismatched_run_is_refused(self) -> None:
        # Act
        problem = guard.verification_problem(
            "vm", self.env(), str(self.repo), "hypervisor", self.echo(run="run-2", repo=str(self.repo))
        )

        # Assert
        self.assertIn("names a different run", problem or "")

    def test_a_non_string_repository_is_refused(self) -> None:
        # Act
        problem = guard.verification_problem(
            "vm", self.env(), str(self.repo), "hypervisor", self.echo(run="run-1", repo=42)
        )

        # Assert
        self.assertIn("does not name an absolute repository", problem or "")

    def test_a_relative_repository_is_refused(self) -> None:
        # Act
        problem = guard.verification_problem(
            "vm", self.env(), str(self.repo), "hypervisor", self.echo(run="run-1", repo="relative/repo")
        )

        # Assert
        self.assertIn("does not name an absolute repository", problem or "")

    def test_a_working_directory_outside_the_repository_is_refused(self) -> None:
        # Arrange
        outside = pathlib.Path(self._temp.name, "outside")
        outside.mkdir()

        # Act
        problem = guard.verification_problem(
            "vm",
            self.env(),
            str(outside),
            "hypervisor",
            self.echo(run="run-1", repo=str(self.repo)),
        )

        # Assert
        self.assertIn("not running inside the attested repository", problem or "")

    def test_ci_without_provider_facts_is_refused(self) -> None:
        # Act
        problem = guard.verification_problem(
            "ci",
            self.env(),
            str(self.repo),
            "hypervisor",
            self.echo(run="run-1", repo=str(self.repo)),
        )

        # Assert
        self.assertIn("not a GitHub-hosted disposable runner", problem or "")

    def test_ci_with_a_mismatched_run_id_is_refused(self) -> None:
        # Arrange
        env = self.env(
            CI="true",
            GITHUB_ACTIONS="true",
            RUNNER_ENVIRONMENT="github-hosted",
            GITHUB_RUN_ID="different",
            GITHUB_WORKSPACE=str(self.repo),
        )

        # Act
        problem = guard.verification_problem(
            "ci", env, str(self.repo), "hypervisor", self.echo(run="run-1", repo=str(self.repo))
        )

        # Assert
        self.assertIn("does not match the GitHub run id", problem or "")

    def test_ci_without_a_workspace_is_refused(self) -> None:
        # Arrange
        env = self.env(
            CI="true",
            GITHUB_ACTIONS="true",
            RUNNER_ENVIRONMENT="github-hosted",
            GITHUB_RUN_ID="run-1",
        )

        # Act
        problem = guard.verification_problem(
            "ci", env, str(self.repo), "hypervisor", self.echo(run="run-1", repo=str(self.repo))
        )

        # Assert
        self.assertIn("does not match GITHUB_WORKSPACE", problem or "")

    def test_ci_with_a_different_workspace_is_refused(self) -> None:
        # Arrange
        other = pathlib.Path(self._temp.name, "other")
        other.mkdir()
        env = self.env(
            CI="true",
            GITHUB_ACTIONS="true",
            RUNNER_ENVIRONMENT="github-hosted",
            GITHUB_RUN_ID="run-1",
            GITHUB_WORKSPACE=str(other),
        )

        # Act
        problem = guard.verification_problem(
            "ci", env, str(self.repo), "hypervisor", self.echo(run="run-1", repo=str(self.repo))
        )

        # Assert
        self.assertIn("does not match GITHUB_WORKSPACE", problem or "")

    def test_a_verified_vm_runtime_is_accepted(self) -> None:
        # Act
        problem = guard.verification_problem(
            "vm",
            self.env(),
            str(self.repo),
            "hypervisor",
            self.echo(run="run-1", repo=str(self.repo)),
        )

        # Assert
        self.assertIsNone(problem)

    def test_a_verified_github_hosted_runtime_is_accepted(self) -> None:
        # Arrange
        env = self.env(
            CI="true",
            GITHUB_ACTIONS="true",
            RUNNER_ENVIRONMENT="github-hosted",
            GITHUB_RUN_ID="run-1",
            GITHUB_WORKSPACE=str(self.repo),
        )

        # Act
        problem = guard.verification_problem(
            "ci", env, str(self.repo), "hypervisor", self.echo(run="run-1", repo=str(self.repo))
        )

        # Assert
        self.assertIsNone(problem)


class GuardCommandTests(unittest.TestCase):
    """State-based unit tests for the command-line composition root."""

    def test_a_host_launch_is_refused_with_clear_guidance(self) -> None:
        # Arrange
        stdout = io.StringIO()
        stderr = io.StringIO()

        # Act
        code = guard.main(
            ["--surface", "measure.sh"],
            env={},
            cwd="/repo",
            detect=lambda: "hypervisor",
            channel=lambda path, nonce: None,
            stdout=stdout,
            stderr=stderr,
        )

        # Assert
        self.assertEqual(code, guard.EXIT_REFUSED)
        self.assertIn("refusing to run measure.sh on the host", stderr.getvalue())
        self.assertIn("marker is missing or unknown", stderr.getvalue())
        self.assertIn("run_ui_tests_vm.py --suite board", stderr.getvalue())
        self.assertEqual(stdout.getvalue(), "")

    def test_a_verified_launch_is_accepted(self) -> None:
        # Arrange
        stdout = io.StringIO()
        stderr = io.StringIO()
        with tempfile.TemporaryDirectory() as temp:
            env = {
                guard.MARKER_ENV: "vm",
                guard.CHANNEL_ENV: "/var/run/oc-fleet-ui-isolation/attest.sock",
                guard.RUN_ENV: "run-1",
            }

            def channel(path: str, nonce: str) -> dict[str, object]:
                return {"nonce": nonce, "run": "run-1", "repo": temp}

            # Act
            code = guard.main(
                ["--surface", "launch-check.sh"],
                env=env,
                cwd=temp,
                detect=lambda: "hypervisor",
                channel=channel,
                stdout=stdout,
                stderr=stderr,
            )

        # Assert
        self.assertEqual(code, 0)
        self.assertIn("verified disposable-VM isolation for launch-check.sh", stdout.getvalue())
        self.assertEqual(stderr.getvalue(), "")

    def test_the_module_entry_point_refuses_a_host_launch(self) -> None:
        # Arrange
        stdout = io.StringIO()
        stderr = io.StringIO()

        # Act
        with unittest.mock.patch.object(
            sys, "argv", [str(SCRIPT_DIR / "isolation_guard.py"), "--surface", "launch-check.sh"]
        ), unittest.mock.patch.dict(os.environ, {}, clear=True), contextlib.redirect_stdout(
            stdout
        ), contextlib.redirect_stderr(stderr):
            with self.assertRaises(SystemExit) as caught:
                runpy.run_path(str(SCRIPT_DIR / "isolation_guard.py"), run_name="__main__")

        # Assert
        self.assertEqual(caught.exception.code, guard.EXIT_REFUSED)
        self.assertIn("refusing to run launch-check.sh on the host", stderr.getvalue())


class LaunchPathContractTests(unittest.TestCase):
    """Contract tests for the documented launch paths at the process boundary.

    Each case runs the real entry-point script with the isolation variables
    absent and a recording fake ``dotnet`` on PATH. A nonzero exit with the
    guard message and an empty tool log proves the path failed closed before a
    build, publish, fixture seed, or native window launch.
    """

    def setUp(self) -> None:
        self._temp = tempfile.TemporaryDirectory()
        self.root = pathlib.Path(self._temp.name)
        self.bin = self.root / "bin"
        self.bin.mkdir()
        self.tool_log = self.root / "tools.log"
        self._write_recorder("dotnet")
        self._write_recorder("ps")

    def tearDown(self) -> None:
        self._temp.cleanup()

    def _write_recorder(self, name: str) -> None:
        script = self.bin / name
        script.write_text(
            "#!/bin/sh\n"
            f"printf '%s %s\\n' {shlex.quote(name)} \"$*\" >> {shlex.quote(str(self.tool_log))}\n"
            "exit 0\n",
            encoding="utf-8",
        )
        script.chmod(0o755)

    def _environment(self, **overrides: str) -> dict[str, str]:
        python = shutil.which("python3") or sys.executable
        env = {
            "PATH": os.pathsep.join([str(self.bin), str(pathlib.Path(python).parent), "/usr/bin", "/bin"]),
            "HOME": str(self.root),
            "TMPDIR": str(self.root),
        }
        env.update(overrides)
        return env

    def _run(self, argv: list[str], **overrides: str) -> subprocess.CompletedProcess[str]:
        return subprocess.run(
            argv,
            cwd=REPO_ROOT,
            env=self._environment(**overrides),
            capture_output=True,
            text=True,
            timeout=120,
        )

    def test_launch_check_refuses_a_host_invocation_before_any_build(self) -> None:
        # Act
        result = self._run(["bash", str(SCRIPT_DIR / "launch-check.sh")])

        # Assert
        self.assertEqual(result.returncode, guard.EXIT_REFUSED)
        self.assertIn("refusing to run launch-check.sh on the host", result.stderr)
        self.assertNotIn("Building board app", result.stdout)
        self.assertFalse(self.tool_log.exists())

    def test_measurement_script_refuses_a_host_invocation_before_any_publish(self) -> None:
        # Act
        result = self._run(["bash", str(SCRIPT_DIR / "measure.sh")])

        # Assert
        self.assertEqual(result.returncode, guard.EXIT_REFUSED)
        self.assertIn("refusing to run measure.sh on the host", result.stderr)
        self.assertFalse(self.tool_log.exists())

    def test_measurement_module_refuses_a_host_invocation_before_sampling(self) -> None:
        # Arrange
        output = self.root / "measurements.json"
        argv = [
            sys.executable,
            str(SCRIPT_DIR / "measure.py"),
            "--app",
            str(self.root / "BoardPrototype"),
            "--root",
            str(self.root),
            "--publish-dir",
            str(self.root),
            "--self-contained-dir",
            str(self.root),
            "--output",
            str(output),
        ]

        # Act
        result = self._run(argv)

        # Assert
        self.assertEqual(result.returncode, guard.EXIT_REFUSED)
        self.assertIn("refusing to run measure.py on the host", result.stderr)
        self.assertFalse(output.exists())
        self.assertFalse(self.tool_log.exists())

    def test_packaged_smoke_refuses_a_host_invocation_before_any_build(self) -> None:
        # Arrange
        output_dir = self.root / "packages"
        argv = [
            sys.executable,
            str(SCRIPT_DIR / "package.py"),
            "--smoke",
            "--version",
            "1.2.3",
            "--output-dir",
            str(output_dir),
        ]

        # Act
        result = self._run(argv)

        # Assert
        self.assertEqual(result.returncode, 1)
        self.assertIn("refusing to run packaged smoke launch on the host", result.stderr)
        self.assertIn("requires the disposable VM runner", result.stderr)
        self.assertFalse(output_dir.exists())
        self.assertFalse(self.tool_log.exists())

    def test_package_wrapper_refuses_a_host_smoke_before_any_build(self) -> None:
        # Arrange
        output_dir = self.root / "wrapper-packages"
        argv = [
            "bash",
            str(SCRIPT_DIR / "package.sh"),
            "--smoke",
            "--version",
            "1.2.3",
            "--output-dir",
            str(output_dir),
        ]

        # Act
        result = self._run(argv)

        # Assert
        self.assertEqual(result.returncode, 1)
        self.assertIn("refusing to run packaged smoke launch on the host", result.stderr)
        self.assertFalse(output_dir.exists())
        self.assertFalse(self.tool_log.exists())

    def test_a_marker_without_a_live_channel_still_fails_closed(self) -> None:
        # Act
        result = self._run(
            ["bash", str(SCRIPT_DIR / "launch-check.sh")],
            **{guard.MARKER_ENV: "vm"},
        )

        # Assert
        self.assertEqual(result.returncode, guard.EXIT_REFUSED)
        self.assertIn("refusing to run launch-check.sh on the host", result.stderr)
        self.assertTrue(
            "channel is missing" in result.stderr
            or "does not report a virtualized kernel" in result.stderr
        )
        self.assertFalse(self.tool_log.exists())


if __name__ == "__main__":
    unittest.main()
