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

from scripts.test_ui_vm import (  # noqa: E402
    RecordingAuditSink,
    StaticPolicyReader,
    TempMixin,
    vm_info_payload,
)
from ui_vm.commands import SubprocessCommandRunner  # noqa: E402
from ui_vm.guard import ParallelsGuard, VmGuardError  # noqa: E402
from ui_vm.model import CommandFailure, UiVmError, VmOperation  # noqa: E402
from ui_vm.parallels import ParallelsPrlctlExecutor, query_power_state  # noqa: E402


FAKE_PRLCTL_SCRIPT = '''#!{python}
import base64
import json
import os
import pathlib
import sys
import time

here = pathlib.Path(__file__).resolve().parent
control = json.loads((here / "control.json").read_text(encoding="utf-8"))
stdin = sys.stdin.buffer.read() if control.get("read_stdin") else b""
with (here / "calls.jsonl").open("a", encoding="utf-8") as log:
    log.write(json.dumps({{"argv": sys.argv[1:], "stdin_b64": base64.b64encode(stdin).decode("ascii")}}) + "\\n")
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
    ) -> tuple[ParallelsGuard, RecordingAuditSink]:
        audit_sink = audit_sink if audit_sink is not None else RecordingAuditSink()
        guard_object = ParallelsGuard(
            StaticPolicyReader(),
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
        result = guard_object.dispatch(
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
        self.assertEqual(guard_object.power_state, "running")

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
        result = guard_object.dispatch(VmOperation("query", "selected-vm", timeout=5.0))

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
            guard_object.dispatch(VmOperation("query", "selected-vm", timeout=0.4))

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
            guard_object.dispatch(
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
        result = guard_object.dispatch(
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

        def is_production(relative: str) -> bool:
            if relative.startswith(("docs/", "plugin/test/", "tests/", "scripts/test_")):
                return False
            if relative.endswith(".md") or ".test." in relative:
                return False
            return True

        # Act
        offenders = []
        scanned_adapter = False
        command_literal = re.compile(r"""["']prlctl["']""")
        for relative in tracked:
            if not is_production(relative):
                continue
            text = (root / relative).read_text(encoding="utf-8", errors="ignore")
            if command_literal.search(text):
                if relative == "scripts/ui_vm/parallels.py":
                    scanned_adapter = True
                else:
                    offenders.append(relative)

        # Assert
        self.assertEqual(offenders, [])
        self.assertTrue(scanned_adapter)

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
