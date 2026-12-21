"""Fake prlctl subprocess contracts and static no-unguarded-prlctl regression tests."""

from __future__ import annotations

import ast
import base64
import json
import re
import subprocess
import sys
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
if str(ROOT) not in sys.path:
    sys.path.insert(0, str(ROOT))

VALID_PNG = base64.b64decode(
    "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="
)

from scripts.test_ui_vm import (  # noqa: E402
    RecordingAuditSink,
    StaticPolicyReader,
    TempMixin,
    make_tar,
    vm_info_payload,
)
from ui_vm.commands import SubprocessCommandRunner  # noqa: E402
from ui_vm.guard import ParallelsGuard, VmGuardError  # noqa: E402
from ui_vm.model import CommandFailure, UiVmError, VmOperation  # noqa: E402
from ui_vm.parallels import ParallelsDriver, ParallelsPrlctlExecutor, query_power_state  # noqa: E402
from ui_vm.policy import parse_policy  # noqa: E402


FAKE_PRLCTL_SCRIPT = '''#!{python}
import base64
import json
import os
import pathlib
import sys
import time

here = pathlib.Path(__file__).resolve().parent
control = json.loads((here / "control.json").read_text(encoding="utf-8"))
calls_path = here / "calls.jsonl"
index = len(calls_path.read_text(encoding="utf-8").splitlines()) if calls_path.exists() else 0
responses = control.get("responses")
if isinstance(responses, list) and responses:
    chosen = responses[min(index, len(responses) - 1)]
    if isinstance(chosen, dict):
        control = {{**control, **chosen}}
stdin = sys.stdin.buffer.read() if control.get("read_stdin") else b""
with calls_path.open("a", encoding="utf-8") as log:
    log.write(json.dumps({{"argv": sys.argv[1:], "stdin_b64": base64.b64encode(stdin).decode("ascii")}}) + "\\n")
if control.get("signal_parent"):
    import signal
    os.kill(os.getppid(), signal.SIGINT)
    time.sleep(0.05)
    sys.exit(0)
if "stdout_b64" in control:
    stdout = base64.b64decode(control["stdout_b64"])
else:
    stdout = control.get("stdout", "").encode("utf-8")
if "stderr_b64" in control:
    stderr = base64.b64decode(control["stderr_b64"])
else:
    stderr = control.get("stderr", "").encode("utf-8")
if stdout:
    os.write(1, stdout)
if stderr:
    os.write(2, stderr)
if control.get("sleep"):
    time.sleep(float(control["sleep"]))
sys.exit(int(control.get("exit", 0)))
'''


class FakeParallelsCliContractTests(TempMixin, unittest.TestCase):
    def install_fake_prlctl(self, **control: object) -> tuple[Path, Path]:
        directory = self.make_temp() / "fake-parallels"
        directory.mkdir()
        script = directory / "fake-prlctl"
        script.write_text(FAKE_PRLCTL_SCRIPT.format(python=sys.executable), encoding="utf-8")
        script.chmod(0o755)
        defaults: dict[str, object] = {"stdout": "", "stderr": "", "exit": 0}
        defaults.update(control)
        (directory / "control.json").write_text(json.dumps(defaults), encoding="utf-8")
        return script, directory / "calls.jsonl"

    def make_cli_guard(
        self,
        script: Path,
        *,
        audit_sink: RecordingAuditSink | None = None,
        policy: object | None = None,
    ) -> tuple[ParallelsGuard, RecordingAuditSink]:
        audit_sink = audit_sink if audit_sink is not None else RecordingAuditSink()
        guard_object = ParallelsGuard(
            StaticPolicyReader(policy),
            ParallelsPrlctlExecutor(SubprocessCommandRunner(), prlctl=str(script)),
            audit_sink,
            "run-fake",
            timestamp=lambda: "2026-01-01T00:00:00.000Z",
            monotonic=iter([5.0, 5.125]).__next__,
        )
        return guard_object, audit_sink

    def test_fake_prlctl_query_contract_records_exit_output_and_audit(self) -> None:
        # Arrange
        payload = vm_info_payload(state="running")
        script, calls_path = self.install_fake_prlctl(stdout=payload.decode("utf-8"))
        audit_sink = RecordingAuditSink()
        guard_object, audit_sink = self.make_cli_guard(script, audit_sink=audit_sink)

        # Act
        result = guard_object.probe(
            VmOperation("query", "selected-vm", timeout=5.0, power_parser=query_power_state)
        )

        # Assert
        self.assertEqual(result.returncode, 0)
        recorded_call = json.loads(calls_path.read_text(encoding="utf-8"))
        self.assertEqual(recorded_call["argv"], ["list", "--info", "--json", "selected-vm"])
        self.assertEqual([record["event"] for record in audit_sink.records], ["intent", "outcome"])
        outcome = audit_sink.records[1]
        self.assertEqual(outcome["exit_code"], 0)
        self.assertEqual(outcome["duration_ms"], 125)
        self.assertEqual(outcome["post_power"], "running")
        self.assertEqual(outcome["stdout"], payload.decode("utf-8"))
        self.assertEqual(guard_object.power_state, "unknown")

    def test_fake_prlctl_exec_contract_passes_stdin_and_logs_guest_argv(self) -> None:
        # Arrange
        script, calls_path = self.install_fake_prlctl(read_stdin=True, stdout="copied")
        guard_object, audit_sink = self.make_cli_guard(script)

        # Act
        result = guard_object.dispatch(
            VmOperation(
                "exec",
                "selected-vm",
                guest_argv=("sh", "-c", "tar -x -f -"),
                stdin=b"archive-bytes",
                timeout=5.0,
            )
        )

        # Assert
        self.assertEqual(result.stdout, b"copied")
        recorded_call = json.loads(calls_path.read_text(encoding="utf-8"))
        self.assertEqual(recorded_call["argv"][:3], ["exec", "selected-vm", "--current-user"])
        self.assertEqual(base64.b64decode(recorded_call["stdin_b64"]), b"archive-bytes")
        outcome = audit_sink.records[1]
        self.assertEqual(outcome["operation"], "exec")
        self.assertEqual(outcome["guest_argv"], ["sh", "-c", "tar -x -f -"])
        self.assertEqual(outcome["stdout"], "copied")
        self.assertEqual(outcome["pre_power"], "unknown")
        self.assertEqual(outcome["post_power"], "unknown")

    def test_fake_prlctl_nonzero_exit_contract_records_full_stderr_in_audit(self) -> None:
        # Arrange
        script, calls_path = self.install_fake_prlctl(
            exit=7,
            stdout="partial stdout",
            stderr="full stderr detail",
        )
        guard_object, audit_sink = self.make_cli_guard(script)

        # Act
        result = guard_object.probe(VmOperation("query", "selected-vm", timeout=5.0))

        # Assert
        self.assertEqual(result.returncode, 7)
        self.assertTrue(calls_path.is_file())
        outcome = audit_sink.records[1]
        self.assertEqual(outcome["exit_code"], 7)
        self.assertFalse(outcome["timed_out"])
        self.assertEqual(outcome["error"], "query exited with code 7")
        self.assertEqual(outcome["stdout"], "partial stdout")
        self.assertEqual(outcome["stderr"], "full stderr detail")
        self.assertEqual(outcome["post_power"], "unknown")

    def test_fake_prlctl_timeout_contract_preserves_partial_outputs(self) -> None:
        # Arrange
        script, calls_path = self.install_fake_prlctl(
            sleep=2.0,
            stdout="partial before timeout",
            stderr="warning before timeout",
        )
        guard_object, audit_sink = self.make_cli_guard(script)

        # Act
        with self.assertRaises(CommandFailure) as caught:
            guard_object.probe(VmOperation("query", "selected-vm", timeout=0.4))

        # Assert
        self.assertTrue(caught.exception.timed_out)
        self.assertEqual(caught.exception.result.returncode, 124)
        self.assertEqual(caught.exception.result.stdout, b"partial before timeout")
        self.assertEqual(caught.exception.result.stderr, b"warning before timeout")
        self.assertTrue(calls_path.is_file())
        outcome = audit_sink.records[1]
        self.assertEqual(outcome["exit_code"], 124)
        self.assertTrue(outcome["timed_out"])
        self.assertIn("timed out", outcome["error"])
        self.assertEqual(outcome["stdout"], "partial before timeout")
        self.assertEqual(outcome["stderr"], "warning before timeout")
        self.assertEqual(outcome["post_power"], "unknown")

    def test_fake_prlctl_malformed_state_contract_records_parse_failure(self) -> None:
        # Arrange
        script, _ = self.install_fake_prlctl(stdout="{not valid JSON")
        guard_object, audit_sink = self.make_cli_guard(script)

        # Act
        with self.assertRaises(UiVmError) as caught:
            guard_object.probe(
                VmOperation("query", "selected-vm", timeout=5.0, power_parser=query_power_state)
            )

        # Assert
        self.assertIn("valid JSON", str(caught.exception))
        outcome = audit_sink.records[1]
        self.assertEqual(outcome["exit_code"], 0)
        self.assertEqual(outcome["post_power"], "unknown")
        self.assertIn("valid JSON", outcome["error"])
        self.assertEqual(outcome["stdout"], "{not valid JSON")
        self.assertEqual(guard_object.power_state, "unknown")

    def test_fake_prlctl_unexpected_state_contract_marks_power_unknown_explicitly(self) -> None:
        # Arrange
        payload = json.dumps([{"Name": "selected-vm", "State": "hibernating"}])
        script, _ = self.install_fake_prlctl(stdout=payload)
        guard_object, audit_sink = self.make_cli_guard(script)

        # Act
        result = guard_object.probe(
            VmOperation("query", "selected-vm", timeout=5.0, power_parser=query_power_state)
        )

        # Assert
        self.assertTrue(result.succeeded)
        outcome = audit_sink.records[1]
        self.assertEqual(outcome["pre_power"], "unknown")
        self.assertEqual(outcome["post_power"], "unknown")
        self.assertIsNone(outcome["error"])
        self.assertEqual(guard_object.power_state, "unknown")

    def test_fake_prlctl_is_not_invoked_for_unselected_allowed_vm(self) -> None:
        # Arrange
        script, calls_path = self.install_fake_prlctl(stdout="should never run")
        guard_object, audit_sink = self.make_cli_guard(script)

        # Act
        with self.assertRaises(VmGuardError) as caught:
            guard_object.dispatch(
                VmOperation("exec", "allowed-two", guest_argv=("true",))
            )

        # Assert
        self.assertIn("only the selected allowed VM", str(caught.exception))
        self.assertFalse(calls_path.exists())
        self.assertEqual(audit_sink.records, [])

    def test_fake_prlctl_is_not_invoked_for_base_template_target(self) -> None:
        # Arrange
        script, calls_path = self.install_fake_prlctl(stdout="should never run")
        guard_object, audit_sink = self.make_cli_guard(script)

        # Act
        with self.assertRaises(VmGuardError) as caught:
            guard_object.dispatch(VmOperation("start", "placeholder-base-template"))

        # Assert
        self.assertIn("only the selected allowed VM", str(caught.exception))
        self.assertFalse(calls_path.exists())
        self.assertEqual(audit_sink.records, [])

    def test_fake_prlctl_read_only_probe_rejects_mutation_without_dispatch(self) -> None:
        # Arrange
        script, calls_path = self.install_fake_prlctl(stdout="should never run")
        guard_object, audit_sink = self.make_cli_guard(script)

        # Act
        with self.assertRaises(VmGuardError) as caught:
            guard_object.probe(VmOperation("start", "selected-vm"))

        # Assert
        self.assertIn("read-only port", str(caught.exception))
        self.assertFalse(calls_path.exists())
        self.assertEqual(audit_sink.records, [])

    def test_fake_prlctl_is_not_invoked_for_global_probe(self) -> None:
        # Arrange
        script, calls_path = self.install_fake_prlctl(stdout="should never run")
        guard_object, audit_sink = self.make_cli_guard(script)

        # Act
        with self.assertRaises(VmGuardError) as caught:
            guard_object.dispatch(VmOperation("global", "selected-vm"))

        # Assert
        self.assertIn("unallowlisted Parallels operation 'global'", str(caught.exception))
        self.assertFalse(calls_path.exists())
        self.assertEqual(audit_sink.records, [])

    def test_fake_prlctl_is_not_invoked_for_delete_operation(self) -> None:
        # Arrange
        script, calls_path = self.install_fake_prlctl(stdout="should never run")
        guard_object, audit_sink = self.make_cli_guard(script)

        # Act
        with self.assertRaises(VmGuardError) as caught:
            guard_object.dispatch(VmOperation("delete", "selected-vm"))

        # Assert
        self.assertIn("unallowlisted Parallels operation 'delete'", str(caught.exception))
        self.assertFalse(calls_path.exists())
        self.assertEqual(audit_sink.records, [])

    def test_fake_prlctl_accepts_spaced_selected_vm_as_one_argv_element(self) -> None:
        # Arrange
        names = ("Assigned VM One", "Assigned VM Two", "Assigned VM Three")
        policy = parse_policy({"driver": "parallels", "selected": names[0], "allowed": list(names)})
        script, calls_path = self.install_fake_prlctl(stdout="ok")
        guard_object, audit_sink = self.make_cli_guard(script, policy=policy)

        # Act
        result = guard_object.probe(VmOperation("query", names[0], timeout=5.0))

        # Assert
        self.assertTrue(result.succeeded)
        recorded_call = json.loads(calls_path.read_text(encoding="utf-8"))
        self.assertEqual(
            recorded_call["argv"],
            ["list", "--info", "--json", "Assigned VM One"],
        )
        self.assertEqual(audit_sink.records[1]["vm"], "Assigned VM One")

    def test_fake_prlctl_interruption_contract_records_outcome_without_exit_code(self) -> None:
        # Arrange
        script, calls_path = self.install_fake_prlctl(signal_parent=True)
        guard_object, audit_sink = self.make_cli_guard(script)

        # Act
        with self.assertRaises(KeyboardInterrupt):
            guard_object.probe(VmOperation("query", "selected-vm", timeout=5.0))

        # Assert
        self.assertTrue(calls_path.is_file())
        self.assertEqual([record["event"] for record in audit_sink.records], ["intent", "outcome"])
        outcome = audit_sink.records[1]
        self.assertIsNone(outcome["exit_code"])
        self.assertIn("interrupted during VM dispatch", outcome["error"])
        self.assertEqual(outcome["post_power"], "unknown")

    def test_fake_prlctl_credential_streams_are_redacted_before_audit(self) -> None:
        # Arrange
        script, _ = self.install_fake_prlctl(
            stdout=(
                "tool --password 'multi word secret' TOKEN=\"env secret\"\n"
                '{"password": "alpha \\"beta\\" gamma"}\n'
                'prefix {"token": "multi \\"fieldmarker\\" secret"}'
            ),
            stderr="password: label secret\n--api-key=\"quoted api secret\"",
        )
        guard_object, audit_sink = self.make_cli_guard(script)

        # Act
        result = guard_object.dispatch(
            VmOperation(
                "exec",
                "selected-vm",
                guest_argv=("tool", "--password", "structured secret", "--token", "flag secret"),
                timeout=5.0,
            )
        )

        # Assert
        self.assertTrue(result.succeeded)
        serialized = json.dumps(audit_sink.records)
        for secret in (
            "multi word secret",
            "env secret",
            "label secret",
            "quoted api secret",
            "structured secret",
            "flag secret",
        ):
            self.assertNotIn(secret, serialized)
        outcome = audit_sink.records[1]
        self.assertIn("<redacted>", outcome["stdout"])
        self.assertIn("<redacted>", outcome["stderr"])
        for escaped_secret in ("alpha", "beta", "gamma", "multi", "fieldmarker", "secret"):
            self.assertNotIn(escaped_secret, outcome["stdout"])
        self.assertEqual(outcome["guest_argv"][0], "tool")

    def test_fake_prlctl_ambiguous_credential_json_stream_is_withheld(self) -> None:
        # Arrange
        script, _ = self.install_fake_prlctl(
            stdout='prefix {"password": {"nested": "hidden-secret"}}'
        )
        guard_object, audit_sink = self.make_cli_guard(script)

        # Act
        result = guard_object.dispatch(
            VmOperation("exec", "selected-vm", guest_argv=("tool",), timeout=5.0)
        )

        # Assert
        self.assertTrue(result.succeeded)
        outcome = audit_sink.records[1]
        self.assertIsNone(outcome["stdout"])
        self.assertTrue(outcome["stdout_withheld"])
        self.assertFalse(outcome["stdout_redacted"])
        self.assertNotIn("hidden-secret", json.dumps(audit_sink.records))

    def test_fake_prlctl_copy_out_publishes_safe_artifacts_and_omits_unsafe_files(self) -> None:
        # Arrange
        archive = make_tar(
            [
                ("artifact.txt", b"measured value\npassword=artifact-secret\n"),
                (
                    "evidence.json",
                    b'{"password": "multi \\"fieldmarker\\" secret"}',
                ),
                ("ambiguous.txt", b'prefix {"password": {"nested": "secret"}}'),
                ("screenshots/shot.png", VALID_PNG),
                ("screenshots/bad.png", b"not-a-png"),
                ("opaque.bin", b"\x00\xff\xfe"),
            ]
        )
        script, _ = self.install_fake_prlctl(stdout_b64=base64.b64encode(archive).decode("ascii"))
        audit_sink = RecordingAuditSink()
        driver = ParallelsDriver(
            ParallelsPrlctlExecutor(SubprocessCommandRunner(), prlctl=str(script)),
            StaticPolicyReader(),
            audit_sink,
            run_id="run-fake",
            ready_timeout_seconds=5,
            poll_interval_seconds=1,
            command_timeout_seconds=5,
        )
        base = self.make_temp()
        destination = base / "collected"

        # Act
        omitted = driver.copy_out("/guest/artifacts", destination, root=base)

        # Assert
        self.assertEqual(set(omitted), {"ambiguous.txt", "opaque.bin", "screenshots/bad.png"})
        text = (destination / "artifact.txt").read_text(encoding="utf-8")
        self.assertNotIn("artifact-secret", text)
        self.assertIn("<redacted>", text)
        evidence = json.loads((destination / "evidence.json").read_text(encoding="utf-8"))
        self.assertEqual(evidence["password"], "<redacted>")
        for escaped_secret in ("multi", "fieldmarker", "secret"):
            self.assertNotIn(escaped_secret, json.dumps(evidence))
        self.assertEqual((destination / "screenshots" / "shot.png").read_bytes(), VALID_PNG)
        for missing in ("ambiguous.txt", "opaque.bin", "screenshots/bad.png"):
            self.assertFalse((destination / missing).exists())
        self.assertEqual(audit_sink.records[1]["operation"], "exec")

    def make_cli_driver(self, script: Path) -> tuple[ParallelsDriver, RecordingAuditSink]:
        audit_sink = RecordingAuditSink()
        driver = ParallelsDriver(
            ParallelsPrlctlExecutor(SubprocessCommandRunner(), prlctl=str(script)),
            StaticPolicyReader(),
            audit_sink,
            run_id="run-fake",
            ready_timeout_seconds=5,
            poll_interval_seconds=1,
            command_timeout_seconds=5,
            sleep=lambda _seconds: None,
            timestamp=lambda: "2026-01-01T00:00:00.000Z",
        )
        return driver, audit_sink

    def test_fake_prlctl_power_restoration_contract_uses_exact_drop_state_and_verifies(self) -> None:
        # Arrange
        stopped = vm_info_payload(state="stopped").decode("utf-8")
        suspended = vm_info_payload(state="suspended").decode("utf-8")
        script, calls_path = self.install_fake_prlctl(
            responses=[
                {"stdout": stopped},
                {},
                {"stdout": stopped},
                {"stdout": suspended},
                {},
                {"stdout": stopped},
            ]
        )
        driver, audit_sink = self.make_cli_driver(script)
        driver.provision()

        # Act
        driver.destroy()

        # Assert
        calls = [json.loads(line)["argv"] for line in calls_path.read_text(encoding="utf-8").splitlines()]
        self.assertEqual(calls[4], ["stop", "selected-vm", "--drop-state"])
        lifecycle = [record for record in audit_sink.records if record.get("event") == "outcome" and record.get("operation") == "stop"]
        self.assertEqual(len(lifecycle), 1)
        self.assertEqual(lifecycle[0]["exit_code"], 0)
        self.assertEqual(lifecycle[0]["post_power"], "unknown")
        self.assertEqual(audit_sink.records[-1]["operation"], "query")
        self.assertEqual(audit_sink.records[-1]["post_power"], "stopped")

    def test_fake_prlctl_mismatched_power_observation_after_successful_lifecycle_fails(self) -> None:
        # Arrange
        stopped = vm_info_payload(state="stopped").decode("utf-8")
        suspended = vm_info_payload(state="suspended").decode("utf-8")
        script, calls_path = self.install_fake_prlctl(
            responses=[
                {"stdout": stopped},
                {},
                {"stdout": stopped},
                {"stdout": suspended},
                {},
                {"stdout": suspended},
            ]
        )
        driver, audit_sink = self.make_cli_driver(script)
        driver.provision()

        # Act
        with self.assertRaises(UiVmError) as caught:
            driver.destroy()

        # Assert
        self.assertIn("power state is 'suspended' after restore; expected 'stopped'", str(caught.exception))
        calls = [json.loads(line)["argv"] for line in calls_path.read_text(encoding="utf-8").splitlines()]
        self.assertEqual(calls[4], ["stop", "selected-vm", "--drop-state"])
        lifecycle = [record for record in audit_sink.records if record.get("event") == "outcome" and record.get("operation") == "stop"]
        self.assertEqual(lifecycle[0]["exit_code"], 0)
        self.assertEqual(lifecycle[0]["post_power"], "unknown")


_PRLCTL_TOKEN = re.compile(r"(?<![A-Za-z0-9_])prlctl(?![A-Za-z0-9_])")
_PRLCTL_SHELL = re.compile(
    r"(?:shell\s*=\s*True|os\.system|os\.popen|"
    r"subprocess\.(?:run|Popen|call|check_call|check_output)|"
    r"\bsh\s+-c[^\n]*prlctl)",
    re.IGNORECASE,
)
_PRIVILEGED_EXECUTOR_METHODS = frozenset({"execute", "host_argv"})


def static_vm_dispatch_offenders(relative: str, source: str) -> list[str]:
    """Return fail-closed guardrail violations for one production source file."""
    issues: list[str] = []
    has_prlctl = bool(_PRLCTL_TOKEN.search(source))
    if relative != "scripts/ui_vm/parallels.py" and has_prlctl:
        issues.append("prlctl reference outside the guarded Parallels adapter")
    if has_prlctl and _PRLCTL_SHELL.search(source):
        issues.append("shell invocation of prlctl is forbidden")
    try:
        tree = ast.parse(source)
    except SyntaxError:
        if has_prlctl:
            issues.append("unparseable prlctl invocation or shell script")
        return issues

    allowed_calls: set[tuple[int, int]] = set()
    if relative == "scripts/ui_vm/guard.py":
        for node in tree.body:
            if not (isinstance(node, ast.ClassDef) and node.name == "ParallelsGuard"):
                continue
            for method in node.body:
                if not (isinstance(method, ast.FunctionDef) and method.name == "_run"):
                    continue
                for call in ast.walk(method):
                    if (
                        isinstance(call, ast.Call)
                        and isinstance(call.func, ast.Attribute)
                        and call.func.attr in _PRIVILEGED_EXECUTOR_METHODS
                        and isinstance(call.func.value, ast.Attribute)
                        and call.func.value.attr == "_executor"
                        and isinstance(call.func.value.value, ast.Name)
                        and call.func.value.value.id == "self"
                    ):
                        allowed_calls.add((call.lineno, call.col_offset))

    for node in ast.walk(tree):
        if (
            isinstance(node, ast.Call)
            and isinstance(node.func, ast.Attribute)
            and node.func.attr in _PRIVILEGED_EXECUTOR_METHODS
            and (node.lineno, node.col_offset) not in allowed_calls
        ):
            issues.append(
                f"direct ParallelsPrlctlExecutor.{node.func.attr} caller outside guarded _run"
            )
    return issues


def is_production_source(relative: str) -> bool:
    if relative.startswith(("docs/", "tests/", "scripts/test_")):
        return False
    if relative.endswith(".md") or ".test." in relative or ".spec." in relative:
        return False
    if relative.startswith(
        (
            "plugin/test/e2e/fixtures/",
            "plugin/test/e2e/visual/fixtures/",
            "plugin/test/e2e/visual/baselines/",
        )
    ):
        return False
    return True


class StaticVmDispatchGuardTests(unittest.TestCase):
    def test_no_production_file_invokes_prlctl_outside_guarded_parallels_adapter(self) -> None:
        # Arrange
        root = Path(__file__).resolve().parents[1]
        listed = subprocess.run(
            ["git", "ls-files", "-z"],
            cwd=root,
            capture_output=True,
            check=True,
            text=False,
        )
        tracked = [name for name in listed.stdout.decode("utf-8").split("\0") if name]

        # Act
        offenders: list[str] = []
        scanned_adapter = False
        for relative in tracked:
            if not is_production_source(relative):
                continue
            path = root / relative
            if not path.is_file():
                continue
            if relative == "scripts/ui_vm/parallels.py":
                scanned_adapter = True
            text = path.read_text(encoding="utf-8", errors="ignore")
            for issue in static_vm_dispatch_offenders(relative, text):
                offenders.append(f"{relative}: {issue}")

        # Assert
        self.assertEqual(offenders, [])
        self.assertTrue(scanned_adapter)

    def test_static_scan_includes_guest_harness_code_and_scripts(self) -> None:
        # Arrange
        harness = "plugin/test/e2e/harness/isolation-agent.ts"
        visual_runner = "plugin/test/e2e/run-visual-regression.mjs"

        # Act
        included = (is_production_source(harness), is_production_source(visual_runner))

        # Assert
        self.assertEqual(included, (True, True))

    def test_static_scan_excludes_fixtures_test_cases_and_baselines(self) -> None:
        # Arrange
        excluded = (
            "plugin/test/e2e/fixtures/fake-browser.cjs",
            "plugin/test/e2e/visual/fixtures/broken-tui-panel.txt",
            "plugin/test/e2e/visual/baselines/screenshot.png",
            "plugin/test/ui-model.test.ts",
            "plugin/test/e2e/harness.spec.ts",
        )

        # Act
        included = tuple(is_production_source(relative) for relative in excluded)

        # Assert
        self.assertEqual(included, (False, False, False, False, False))

    def test_static_guard_rejects_prlctl_call_in_plugin_harness_script_fixture(self) -> None:
        # Arrange
        source = "#!/bin/sh\nprlctl list --info --json selected-vm\n"

        # Act
        offenders = static_vm_dispatch_offenders("plugin/test/e2e/harness/fixture.sh", source)

        # Assert
        self.assertTrue(offenders)
        self.assertIn("prlctl", " ".join(offenders))

    def test_static_guard_rejects_unquoted_bare_shell_prlctl_invocation_fixture(self) -> None:
        # Arrange
        source = "#!/bin/sh\nprlctl list --info --json selected-vm\n"

        # Act
        offenders = static_vm_dispatch_offenders("scripts/ui_vm/fixture.sh", source)

        # Assert
        self.assertTrue(offenders)
        self.assertIn("prlctl", " ".join(offenders))

    def test_static_guard_rejects_shell_true_prlctl_fixture(self) -> None:
        # Arrange
        source = "import subprocess\nsubprocess.run('sh -c prlctl list', shell=True)\n"

        # Act
        offenders = static_vm_dispatch_offenders("scripts/ui_vm/fixture.py", source)

        # Assert
        self.assertTrue(any("shell invocation" in issue for issue in offenders))

    def test_static_guard_rejects_direct_executor_execute_fixture(self) -> None:
        # Arrange
        source = "executor = ParallelsPrlctlExecutor(runner)\nexecutor.execute(('prlctl', 'list'))\n"

        # Act
        offenders = static_vm_dispatch_offenders("scripts/ui_vm/fixture.py", source)

        # Assert
        self.assertTrue(any("direct ParallelsPrlctlExecutor.execute" in issue for issue in offenders))

    def test_static_guard_rejects_direct_executor_execute_without_prlctl_literal(self) -> None:
        # Arrange
        source = "executor = ParallelsPrlctlExecutor(runner)\nexecutor.execute(argv)\n"

        # Act
        offenders = static_vm_dispatch_offenders("scripts/ui_vm/fixture.py", source)

        # Assert
        self.assertTrue(any("direct ParallelsPrlctlExecutor.execute" in issue for issue in offenders))

    def test_static_cqrs_split_separates_read_only_query_from_vm_mutation_port(self) -> None:
        # Arrange
        root = Path(__file__).resolve().parents[1]
        ports_tree = ast.parse((root / "scripts/ui_vm/ports.py").read_text(encoding="utf-8"))
        parallels_tree = ast.parse((root / "scripts/ui_vm/parallels.py").read_text(encoding="utf-8"))
        guard_tree = ast.parse((root / "scripts/ui_vm/guard.py").read_text(encoding="utf-8"))

        def protocol_methods(tree: ast.AST, class_name: str) -> set[str]:
            for node in tree.body:
                if isinstance(node, ast.ClassDef) and node.name == class_name:
                    return {
                        item.name
                        for item in node.body
                        if isinstance(item, (ast.FunctionDef, ast.AsyncFunctionDef))
                    }
            return set()

        driver_methods = protocol_methods(ports_tree, "VmDriver")
        query_methods = protocol_methods(ports_tree, "VmQueryPort")
        parallels_driver_methods = protocol_methods(parallels_tree, "ParallelsDriver")
        parallel_query_calls: list[str] = []
        for class_node in parallels_tree.body:
            if not (isinstance(class_node, ast.ClassDef) and class_node.name == "ParallelsQuery"):
                continue
            for method in class_node.body:
                if not (isinstance(method, ast.FunctionDef) and method.name == "observe_info"):
                    continue
                for node in ast.walk(method):
                    if (
                        isinstance(node, ast.Call)
                        and isinstance(node.func, ast.Attribute)
                        and isinstance(node.func.value, ast.Attribute)
                        and node.func.value.attr == "_guard"
                    ):
                        parallel_query_calls.append(node.func.attr)
        guard_methods = protocol_methods(guard_tree, "ParallelsGuard")

        # Act
        violations: list[str] = []
        if "check" in driver_methods:
            violations.append("VmDriver exposes mutation-path check")
        if "inspect" not in query_methods:
            violations.append("VmQueryPort lacks read-only inspect")
        if "check" in parallels_driver_methods:
            violations.append("ParallelsDriver still exposes check")
        if "dispatch" in parallel_query_calls or "probe" not in parallel_query_calls:
            violations.append("ParallelsQuery must use guard.probe, not dispatch")
        if not {"dispatch", "probe"} <= guard_methods:
            violations.append("ParallelsGuard must split dispatch and probe")

        # Assert
        self.assertEqual(violations, [])

    def test_parallels_adapter_dispatches_commands_only_in_the_executor_adapter(self) -> None:
        # Arrange
        source_path = Path(__file__).resolve().parents[1] / "scripts" / "ui_vm" / "parallels.py"
        tree = ast.parse(source_path.read_text(encoding="utf-8"))
        adapter_class = next(
            node
            for node in tree.body
            if isinstance(node, ast.ClassDef) and node.name == "ParallelsPrlctlExecutor"
        )
        execute_method = next(
            node
            for node in adapter_class.body
            if isinstance(node, ast.FunctionDef) and node.name == "execute"
        )
        execute_run_calls = [
            node
            for node in ast.walk(execute_method)
            if isinstance(node, ast.Call)
            and isinstance(node.func, ast.Attribute)
            and node.func.attr == "run"
            and isinstance(node.func.value, ast.Attribute)
            and node.func.value.attr == "_commands"
        ]
        all_run_calls = [
            node
            for node in ast.walk(tree)
            if isinstance(node, ast.Call)
            and isinstance(node.func, ast.Attribute)
            and node.func.attr == "run"
            and isinstance(node.func.value, ast.Attribute)
            and node.func.value.attr == "_commands"
        ]

        # Act
        executor_dispatch_count = len(execute_run_calls)
        total_dispatch_count = len(all_run_calls)

        # Assert
        self.assertEqual(executor_dispatch_count, 1)
        self.assertEqual(total_dispatch_count, 1)

    def test_static_guard_rejects_qemu_module_and_driver_query_fallbacks(self) -> None:
        # Arrange
        root = Path(__file__).resolve().parents[1]
        cli_source = (root / "scripts/ui_vm/cli.py").read_text(encoding="utf-8")
        runner_source = (root / "scripts/ui_vm/runner.py").read_text(encoding="utf-8")
        parallels_source = (root / "scripts/ui_vm/parallels.py").read_text(encoding="utf-8")
        runner_tree = ast.parse(runner_source)
        cli_tree = ast.parse(cli_source)

        def function_args(tree: ast.Module, class_name: str, method_name: str) -> ast.arguments | None:
            if not class_name:
                for item in tree.body:
                    if isinstance(item, ast.FunctionDef) and item.name == method_name:
                        return item.args
                return None
            for node in ast.walk(tree):
                if isinstance(node, ast.ClassDef) and node.name == class_name:
                    for item in node.body:
                        if isinstance(item, ast.FunctionDef) and item.name == method_name:
                            return item.args
            return None

        runner_init = function_args(runner_tree, "UiVmRunner", "__init__")
        cli_main = function_args(cli_tree, "", "main")

        # Act
        violations: list[str] = []
        if (root / "scripts/ui_vm/qemu.py").exists():
            violations.append("legacy QEMU driver module is present")
        if "getattr(driver" in runner_source or "hasattr(driver" in runner_source:
            violations.append("runner still falls back to a driver query attribute")
        if "getattr(driver" in cli_source or "hasattr(driver" in cli_source:
            violations.append("composition root still falls back to a driver query attribute")
        if runner_init is None or [arg.arg for arg in runner_init.args] != ["self", "driver", "query"]:
            violations.append("UiVmRunner requires a separately injected positional query port")
        if cli_main is None or not any(arg.arg == "query_port" for arg in cli_main.kwonlyargs):
            violations.append("CLI composition root lacks injected query_port dependency")

        # Assert
        self.assertEqual(violations, [])
