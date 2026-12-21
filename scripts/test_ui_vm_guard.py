"""Collaboration and state-based tests for the guarded Parallels operation boundary."""

from __future__ import annotations

import json
import os
import sys
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
if str(ROOT) not in sys.path:
    sys.path.insert(0, str(ROOT))

from scripts.test_ui_vm import (  # noqa: E402
    RecordingAuditSink,
    StaticPolicyReader,
    StubExecutor,
    TempMixin,
    failed,
    ok,
    vm_info_payload,
)
from ui_vm import guard  # noqa: E402
from ui_vm.audit import AuditSinkError  # noqa: E402
from ui_vm.guard import ParallelsGuard, VmGuardError  # noqa: E402
from ui_vm.model import (  # noqa: E402
    CommandFailure,
    CommandResult,
    DriverUnavailableError,
    POWER_PAUSED,
    POWER_RUNNING,
    POWER_STOPPED,
    POWER_SUSPENDED,
    POWER_UNKNOWN,
    UiVmError,
    VmOperation,
)
from ui_vm.parallels import query_power_state  # noqa: E402
from ui_vm.policy import PolicyFileReader, VmPolicyError, VmTargetPolicy  # noqa: E402


class ParallelsGuardTests(TempMixin, unittest.TestCase):
    def make_guard(
        self,
        *,
        policy: VmTargetPolicy | None = None,
        results: list[CommandResult | BaseException] | tuple[CommandResult | BaseException, ...] = (),
        host_builder=None,
        audit: RecordingAuditSink | None = None,
        monotonic_times: tuple[float, ...] = (10.0, 10.25),
        timestamp: str = "2026-01-01T00:00:00.000Z",
    ) -> ParallelsGuard:
        self.reader = StaticPolicyReader(policy)
        self.executor = StubExecutor(results, host_builder=host_builder)
        self.audit = audit if audit is not None else RecordingAuditSink()
        times = iter(monotonic_times)
        return ParallelsGuard(
            self.reader,
            self.executor,
            self.audit,
            "run-1",
            timestamp=lambda: timestamp,
            monotonic=lambda: next(times),
        )

    def test_guard_rejects_blank_run_id(self) -> None:
        # Act
        with self.assertRaises(VmGuardError) as caught:
            ParallelsGuard(StaticPolicyReader(), StubExecutor(), RecordingAuditSink(), "  ")

        # Assert
        self.assertIn("without a run id", str(caught.exception))

    def test_dispatch_rejects_policy_load_failure_before_dispatch_or_audit(self) -> None:
        # Arrange
        policy_reader = StaticPolicyReader(error=VmPolicyError("missing local policy"))
        executor = StubExecutor([ok()])
        audit_sink = RecordingAuditSink()
        guard_object = ParallelsGuard(policy_reader, executor, audit_sink, "run-1")

        # Act
        with self.assertRaises(VmPolicyError) as caught:
            guard_object.dispatch(VmOperation("query", "selected-vm"))

        # Assert
        self.assertIn("missing local policy", str(caught.exception))
        self.assertEqual(executor.host_calls, [])
        self.assertEqual(executor.calls, [])
        self.assertEqual(audit_sink.records, [])

    def test_dispatch_rejects_clone_operation_before_dispatch_or_audit(self) -> None:
        # Arrange
        guard_object = self.make_guard(results=[ok()])

        # Act
        with self.assertRaises(VmGuardError) as caught:
            guard_object.dispatch(VmOperation("clone", "selected-vm"))

        # Assert
        self.assertIn("unallowlisted Parallels operation 'clone'", str(caught.exception))
        self.assertEqual(self.executor.host_calls, [])
        self.assertEqual(self.executor.calls, [])
        self.assertEqual(self.audit.records, [])

    def test_dispatch_rejects_create_operation_before_dispatch_or_audit(self) -> None:
        # Arrange
        guard_object = self.make_guard(results=[ok()])

        # Act
        with self.assertRaises(VmGuardError) as caught:
            guard_object.dispatch(VmOperation("create", "selected-vm"))

        # Assert
        self.assertIn("unallowlisted Parallels operation 'create'", str(caught.exception))
        self.assertEqual(self.executor.host_calls, [])
        self.assertEqual(self.executor.calls, [])
        self.assertEqual(self.audit.records, [])

    def test_dispatch_rejects_delete_operation_before_dispatch_or_audit(self) -> None:
        # Arrange
        guard_object = self.make_guard(results=[ok()])

        # Act
        with self.assertRaises(VmGuardError) as caught:
            guard_object.dispatch(VmOperation("delete", "selected-vm"))

        # Assert
        self.assertIn("unallowlisted Parallels operation 'delete'", str(caught.exception))
        self.assertEqual(self.executor.host_calls, [])
        self.assertEqual(self.executor.calls, [])
        self.assertEqual(self.audit.records, [])

    def test_dispatch_rejects_global_probe_before_dispatch_or_audit(self) -> None:
        # Arrange
        guard_object = self.make_guard(results=[ok()])

        # Act
        with self.assertRaises(VmGuardError) as caught:
            guard_object.dispatch(VmOperation("global", "selected-vm"))

        # Assert
        self.assertIn("unallowlisted Parallels operation 'global'", str(caught.exception))
        self.assertEqual(self.executor.calls, [])
        self.assertEqual(self.audit.records, [])

    def test_dispatch_rejects_unselected_allowed_vm_before_dispatch_or_audit(self) -> None:
        # Arrange
        guard_object = self.make_guard(results=[ok()])

        # Act
        with self.assertRaises(VmGuardError) as caught:
            guard_object.dispatch(VmOperation("start", "allowed-two"))

        # Assert
        self.assertIn("only the selected allowed VM 'selected-vm'", str(caught.exception))
        self.assertEqual(self.executor.host_calls, [])
        self.assertEqual(self.executor.calls, [])
        self.assertEqual(self.audit.records, [])

    def test_dispatch_rejects_base_template_name_before_dispatch_or_audit(self) -> None:
        # Arrange
        guard_object = self.make_guard(results=[ok()])

        # Act
        with self.assertRaises(VmGuardError) as caught:
            guard_object.dispatch(VmOperation("start", "placeholder-base-template"))

        # Assert
        self.assertIn("only the selected allowed VM 'selected-vm'", str(caught.exception))
        self.assertEqual(self.executor.calls, [])
        self.assertEqual(self.audit.records, [])

    def test_dispatch_rejects_selected_target_missing_from_custom_allowed_policy(self) -> None:
        # Arrange
        policy_object = VmTargetPolicy("parallels", "selected-vm", ("allowed-two",))
        guard_object = self.make_guard(policy=policy_object, results=[ok()])

        # Act
        with self.assertRaises(VmGuardError) as caught:
            guard_object.dispatch(VmOperation("start", "selected-vm"))

        # Assert
        self.assertIn("only the selected allowed VM", str(caught.exception))
        self.assertEqual(self.executor.host_calls, [])
        self.assertEqual(self.audit.records, [])

    def test_validate_host_argv_rejects_empty_tuple(self) -> None:
        # Act
        with self.assertRaises(VmGuardError) as caught:
            guard._validate_host_argv(VmOperation("query", "selected-vm"), (), "selected-vm")

        # Assert
        self.assertIn("empty host command", str(caught.exception))

    def test_validate_host_argv_rejects_empty_executable(self) -> None:
        # Act
        with self.assertRaises(VmGuardError) as caught:
            guard._validate_host_argv(VmOperation("query", "selected-vm"), ("",), "selected-vm")

        # Assert
        self.assertIn("empty host command", str(caught.exception))

    def test_validate_host_argv_rejects_malformed_query(self) -> None:
        # Act
        with self.assertRaises(VmGuardError) as caught:
            guard._validate_host_argv(
                VmOperation("query", "selected-vm"),
                ("prlctl", "list", "--info", "--json", "other-vm"),
                "selected-vm",
            )

        # Assert
        self.assertIn("malformed selected-VM query", str(caught.exception))

    def test_validate_host_argv_rejects_malformed_harden(self) -> None:
        # Act
        with self.assertRaises(VmGuardError) as caught:
            guard._validate_host_argv(
                VmOperation("harden", "selected-vm"),
                ("prlctl", "set", "other-vm", "--startup-view", "headless"),
                "selected-vm",
            )

        # Assert
        self.assertIn("malformed selected-VM hardening", str(caught.exception))

    def test_validate_host_argv_rejects_malformed_lifecycle(self) -> None:
        # Act
        with self.assertRaises(VmGuardError) as caught:
            guard._validate_host_argv(
                VmOperation("start", "selected-vm"),
                ("prlctl", "stop", "selected-vm"),
                "selected-vm",
            )

        # Assert
        self.assertIn("malformed selected-VM start", str(caught.exception))

    def test_validate_host_argv_rejects_exec_without_guest_command(self) -> None:
        # Act
        with self.assertRaises(VmGuardError) as caught:
            guard._validate_host_argv(
                VmOperation("exec", "selected-vm"),
                ("prlctl", "exec", "selected-vm", "--current-user", "true"),
                "selected-vm",
            )

        # Assert
        self.assertIn("without a guest command", str(caught.exception))

    def test_validate_host_argv_rejects_malformed_exec_target(self) -> None:
        # Act
        with self.assertRaises(VmGuardError) as caught:
            guard._validate_host_argv(
                VmOperation("exec", "selected-vm", guest_argv=("true",)),
                ("prlctl", "exec", "other-vm", "--current-user", "true"),
                "selected-vm",
            )

        # Assert
        self.assertIn("malformed selected-VM exec", str(caught.exception))

    def test_validate_host_argv_rejects_malformed_current_user_exec(self) -> None:
        # Act
        with self.assertRaises(VmGuardError) as caught:
            guard._validate_host_argv(
                VmOperation("exec", "selected-vm", guest_argv=("true",)),
                ("prlctl", "exec", "selected-vm", "--current-user", "true", "extra"),
                "selected-vm",
            )

        # Assert
        self.assertIn("malformed current-user exec", str(caught.exception))

    def test_validate_host_argv_rejects_empty_named_user(self) -> None:
        # Act
        with self.assertRaises(VmGuardError) as caught:
            guard._validate_host_argv(
                VmOperation("exec", "selected-vm", guest_argv=("true",)),
                ("prlctl", "exec", "selected-vm", "--user", "", "true"),
                "selected-vm",
            )

        # Assert
        self.assertIn("malformed named-user exec", str(caught.exception))

    def test_validate_host_argv_rejects_wrong_named_user_length(self) -> None:
        # Act
        with self.assertRaises(VmGuardError) as caught:
            guard._validate_host_argv(
                VmOperation("exec", "selected-vm", guest_argv=("true",)),
                ("prlctl", "exec", "selected-vm", "--user", "guest-user"),
                "selected-vm",
            )

        # Assert
        self.assertIn("malformed named-user exec", str(caught.exception))

    def test_validate_host_argv_rejects_unknown_login_flag(self) -> None:
        # Act
        with self.assertRaises(VmGuardError) as caught:
            guard._validate_host_argv(
                VmOperation("exec", "selected-vm", guest_argv=("true",)),
                ("prlctl", "exec", "selected-vm", "--login", "true"),
                "selected-vm",
            )

        # Assert
        self.assertIn("without a supported guest login flag", str(caught.exception))

    def test_validate_host_argv_accepts_named_user_exec(self) -> None:
        # Act
        outcome = guard._validate_host_argv(
            VmOperation("exec", "selected-vm", guest_argv=("true",)),
            ("prlctl", "exec", "selected-vm", "--user", "guest-user", "true"),
            "selected-vm",
        )

        # Assert
        self.assertIsNone(outcome)

    def test_dispatch_records_synchronous_intent_and_full_outcome_for_query(self) -> None:
        # Arrange
        payload = vm_info_payload(state="running")
        guard_object = self.make_guard(results=[ok(payload)])

        # Act
        result = guard_object.probe(
            VmOperation(
                "query",
                "selected-vm",
                timeout=30.0,
                power_parser=query_power_state,
            )
        )

        # Assert
        self.assertEqual(result.stdout, payload)
        self.assertEqual(self.reader.loads, 3)
        self.assertEqual(len(self.audit.records), 2)
        intent, outcome = self.audit.records
        self.assertEqual(intent["event"], "intent")
        self.assertEqual(intent["timestamp"], "2026-01-01T00:00:00.000Z")
        self.assertEqual(intent["run_id"], "run-1")
        self.assertEqual(intent["intent_id"], "0001")
        self.assertEqual(intent["vm"], "selected-vm")
        self.assertEqual(intent["operation"], "query")
        self.assertEqual(
            intent["host_argv"],
            ["prlctl", "list", "--info", "--json", "selected-vm"],
        )
        self.assertIsNone(intent["guest_argv"])
        self.assertEqual(intent["pre_power"], "unknown")
        self.assertEqual(intent["timeout_seconds"], 30.0)
        self.assertEqual(outcome["event"], "outcome")
        self.assertEqual(outcome["intent_id"], "0001")
        self.assertEqual(outcome["pre_power"], "unknown")
        self.assertEqual(outcome["post_power"], "running")
        self.assertEqual(outcome["exit_code"], 0)
        self.assertEqual(outcome["duration_ms"], 250)
        self.assertFalse(outcome["timed_out"])
        self.assertIsNone(outcome["error"])
        self.assertEqual(outcome["stdout"], payload.decode("utf-8"))
        self.assertEqual(outcome["stderr"], "")
        self.assertEqual(guard_object.power_state, "unknown")
        self.assertEqual(
            self.executor.calls[0].argv,
            ("prlctl", "list", "--info", "--json", "selected-vm"),
        )
        self.assertEqual(self.executor.calls[0].timeout, 30.0)

    def test_dispatch_records_guest_argv_and_preserves_power_for_exec(self) -> None:
        # Arrange
        guard_object = self.make_guard(results=[ok(b"v24")])
        guard_object._power = POWER_RUNNING

        # Act
        result = guard_object.dispatch(
            VmOperation(
                "exec",
                "selected-vm",
                guest_argv=("node", "--version"),
                timeout=7.0,
            )
        )

        # Assert
        self.assertEqual(result.stdout, b"v24")
        intent, outcome = self.audit.records
        self.assertEqual(intent["operation"], "exec")
        self.assertEqual(intent["guest_argv"], ["node", "--version"])
        self.assertEqual(intent["pre_power"], "running")
        self.assertEqual(outcome["pre_power"], "running")
        self.assertEqual(outcome["post_power"], "running")
        self.assertEqual(outcome["stdout"], "v24")
        self.assertEqual(outcome["guest_argv"], ["node", "--version"])
        self.assertEqual(self.executor.calls[0].timeout, 7.0)
        self.assertEqual(guard_object.power_state, POWER_RUNNING)

    def test_dispatch_accepts_valid_named_user_exec_host_argv(self) -> None:
        # Arrange
        guard_object = self.make_guard(
            results=[ok()],
            host_builder=lambda operation: (
                "prlctl",
                "exec",
                "selected-vm",
                "--user",
                "guest-user",
                "true",
            ),
        )

        # Act
        result = guard_object.dispatch(
            VmOperation("exec", "selected-vm", guest_argv=("true",))
        )

        # Assert
        self.assertTrue(result.succeeded)
        self.assertEqual(
            self.audit.records[1]["host_argv"][3:5],
            ["--user", "guest-user"],
        )

    def test_dispatch_records_lifecycle_power_as_unknown_until_observed(self) -> None:
        # Arrange
        guard_object = self.make_guard(results=[ok()])

        # Act
        result = guard_object.dispatch(
            VmOperation("start", "selected-vm", timeout=5.0)
        )

        # Assert
        self.assertTrue(result.succeeded)
        outcome = self.audit.records[1]
        self.assertEqual(outcome["pre_power"], "unknown")
        self.assertEqual(outcome["post_power"], "unknown")
        self.assertEqual(outcome["host_argv"], ["prlctl", "start", "selected-vm"])
        self.assertEqual(guard_object.power_state, "unknown")

    def test_dispatch_returns_nonzero_lifecycle_result_and_records_failure(self) -> None:
        # Arrange
        guard_object = self.make_guard(results=[failed(3, stderr=b"bad state")])

        # Act
        result = guard_object.dispatch(
            VmOperation("stop", "selected-vm", timeout=5.0)
        )

        # Assert
        self.assertEqual(result.returncode, 3)
        outcome = self.audit.records[1]
        self.assertEqual(outcome["exit_code"], 3)
        self.assertEqual(outcome["error"], "stop exited with code 3")
        self.assertEqual(outcome["stderr"], "bad state")
        self.assertEqual(outcome["post_power"], "unknown")
        self.assertEqual(guard_object.power_state, "unknown")

    def test_dispatch_records_nonzero_exec_result_and_keeps_known_power(self) -> None:
        # Arrange
        guard_object = self.make_guard(results=[failed(7, stdout=b"partial", stderr=b"err")])
        guard_object._power = POWER_RUNNING

        # Act
        result = guard_object.dispatch(
            VmOperation("exec", "selected-vm", guest_argv=("false",))
        )

        # Assert
        self.assertEqual(result.returncode, 7)
        outcome = self.audit.records[1]
        self.assertEqual(outcome["error"], "exec exited with code 7")
        self.assertEqual(outcome["pre_power"], "running")
        self.assertEqual(outcome["post_power"], "running")
        self.assertEqual(outcome["stdout"], "partial")
        self.assertEqual(outcome["stderr"], "err")

    def test_dispatch_records_timeout_with_partial_streams_and_reraises_failure(self) -> None:
        # Arrange
        failure = CommandFailure(
            "host command prlctl timed out after 1 seconds",
            CommandResult(("prlctl",), 124, b"partial out", b"partial err"),
            timed_out=True,
        )
        guard_object = self.make_guard(results=[failure])

        # Act
        with self.assertRaises(CommandFailure) as caught:
            guard_object.probe(
                VmOperation(
                    "query",
                    "selected-vm",
                    timeout=1.0,
                    power_parser=query_power_state,
                )
            )

        # Assert
        self.assertTrue(caught.exception.timed_out)
        self.assertEqual(caught.exception.result.returncode, 124)
        outcome = self.audit.records[1]
        self.assertEqual(outcome["exit_code"], 124)
        self.assertTrue(outcome["timed_out"])
        self.assertIn("timed out", outcome["error"])
        self.assertEqual(outcome["stdout"], "partial out")
        self.assertEqual(outcome["stderr"], "partial err")
        self.assertEqual(outcome["post_power"], "unknown")
        self.assertEqual(guard_object.power_state, "unknown")

    def test_dispatch_records_unexpected_transport_exception_and_reraises(self) -> None:
        # Arrange
        guard_object = self.make_guard(results=[DriverUnavailableError("transport failed")])

        # Act
        with self.assertRaises(DriverUnavailableError) as caught:
            guard_object.dispatch(
                VmOperation("exec", "selected-vm", guest_argv=("true",))
            )

        # Assert
        self.assertIn("transport failed", str(caught.exception))
        outcome = self.audit.records[1]
        self.assertIsNone(outcome["exit_code"])
        self.assertEqual(outcome["error"], "DriverUnavailableError: transport failed")
        self.assertIsNone(outcome["stdout"])
        self.assertEqual(outcome["post_power"], "unknown")

    def test_dispatch_records_parser_error_and_marks_power_unknown(self) -> None:
        # Arrange
        def fail_parser(result: CommandResult, target: str) -> str:
            raise UiVmError("malformed selected state")

        guard_object = self.make_guard(results=[ok(b"{}")])

        # Act
        with self.assertRaises(UiVmError) as caught:
            guard_object.probe(
                VmOperation("query", "selected-vm", power_parser=fail_parser)
            )

        # Assert
        self.assertIn("malformed selected state", str(caught.exception))
        outcome = self.audit.records[1]
        self.assertEqual(outcome["exit_code"], 0)
        self.assertEqual(outcome["error"], "malformed selected state")
        self.assertEqual(outcome["post_power"], "unknown")
        self.assertEqual(guard_object.power_state, "unknown")

    def test_dispatch_wraps_generic_parser_error_as_ui_vm_error(self) -> None:
        # Arrange
        def fail_parser(result: CommandResult, target: str) -> str:
            raise ValueError("parser exploded")

        guard_object = self.make_guard(results=[ok(b"{}")])

        # Act
        with self.assertRaises(UiVmError) as caught:
            guard_object.probe(
                VmOperation("query", "selected-vm", power_parser=fail_parser)
            )

        # Assert
        self.assertIn("parser exploded", str(caught.exception))
        self.assertEqual(self.audit.records[1]["post_power"], "unknown")

    def test_dispatch_rejects_unsupported_state_returned_by_parser(self) -> None:
        # Arrange
        def warp_parser(result: CommandResult, target: str) -> str:
            return "warp"

        guard_object = self.make_guard(results=[ok()])

        # Act
        with self.assertRaises(UiVmError) as caught:
            guard_object.probe(
                VmOperation("query", "selected-vm", power_parser=warp_parser)
            )

        # Assert
        self.assertIn("unsupported power state 'warp'", str(caught.exception))
        outcome = self.audit.records[1]
        self.assertEqual(outcome["post_power"], "unknown")
        self.assertEqual(
            outcome["error"],
            "state parser returned unsupported power state 'warp'",
        )

    def test_dispatch_fails_closed_without_vm_call_when_intent_cannot_be_recorded(self) -> None:
        # Arrange
        audit_sink = RecordingAuditSink(fail_event="intent")
        guard_object = self.make_guard(results=[ok()], audit=audit_sink)

        # Act
        with self.assertRaises(AuditSinkError) as caught:
            guard_object.probe(VmOperation("query", "selected-vm"))

        # Assert
        self.assertIn("before VM dispatch", str(caught.exception))
        self.assertEqual(self.executor.calls, [])
        self.assertEqual(audit_sink.records, [])

    def test_dispatch_stops_and_flags_unmatched_intent_when_outcome_cannot_be_recorded(self) -> None:
        # Arrange
        audit_sink = RecordingAuditSink(fail_event="outcome")
        guard_object = self.make_guard(results=[ok()], audit=audit_sink)

        # Act
        with self.assertRaises(AuditSinkError) as caught:
            guard_object.probe(VmOperation("query", "selected-vm"))

        # Assert
        self.assertIn("intent 0001", str(caught.exception))
        self.assertIn("unmatched intent requires recovery", str(caught.exception))
        self.assertEqual(len(self.executor.calls), 1)
        self.assertEqual(
            [record["event"] for record in audit_sink.records],
            ["intent"],
        )
        self.assertEqual(guard_object.power_state, "unknown")

    def test_validate_host_argv_rejects_non_stop_drop_state(self) -> None:
        # Act
        with self.assertRaises(VmGuardError) as caught:
            guard._validate_host_argv(
                VmOperation("start", "selected-vm", drop_state=True),
                ("prlctl", "start", "selected-vm", "--drop-state"),
                "selected-vm",
            )

        # Assert
        self.assertIn("malformed selected-VM stop --drop-state", str(caught.exception))

    def test_probe_rejects_mutation_operation_on_read_only_port(self) -> None:
        # Arrange
        guard_object = self.make_guard(results=[ok()])

        # Act
        with self.assertRaises(VmGuardError) as caught:
            guard_object.probe(VmOperation("exec", "selected-vm", guest_argv=("true",)))

        # Assert
        self.assertIn("read-only port", str(caught.exception))
        self.assertEqual(self.executor.host_calls, [])
        self.assertEqual(self.executor.calls, [])
        self.assertEqual(self.audit.records, [])

    def test_dispatch_rejects_query_on_mutation_port(self) -> None:
        # Arrange
        guard_object = self.make_guard(results=[ok()])

        # Act
        with self.assertRaises(VmGuardError) as caught:
            guard_object.dispatch(VmOperation("query", "selected-vm"))

        # Assert
        self.assertIn("use the read-only query port", str(caught.exception))
        self.assertEqual(self.executor.host_calls, [])
        self.assertEqual(self.executor.calls, [])
        self.assertEqual(self.audit.records, [])

    def test_target_property_requires_a_bound_policy_snapshot(self) -> None:
        # Arrange
        guard_object = self.make_guard()

        # Act
        with self.assertRaises(VmGuardError) as caught:
            _ = guard_object.target

        # Assert
        self.assertIn("no loaded policy snapshot", str(caught.exception))
        self.assertEqual(self.reader.loads, 0)

    def test_latch_preserves_the_first_blocking_reason(self) -> None:
        # Arrange
        guard_object = self.make_guard()
        guard_object._blocked_reason = "first failure"

        # Act
        guard_object._latch("second failure")

        # Assert
        self.assertEqual(guard_object.blocked_reason, "first failure")

    def test_latched_guard_blocks_dispatch_before_policy_or_executor(self) -> None:
        # Arrange
        guard_object = self.make_guard(results=[ok()])
        guard_object._blocked_reason = "audit failure latched"

        # Act
        with self.assertRaises(VmGuardError) as caught:
            guard_object.dispatch(VmOperation("start", "selected-vm"))

        # Assert
        self.assertIn("after guard latch", str(caught.exception))
        self.assertEqual(self.executor.host_calls, [])
        self.assertEqual(self.executor.calls, [])
        self.assertEqual(self.audit.records, [])

    def test_dispatch_records_outcome_for_interrupted_base_exception_before_reraising(self) -> None:
        # Arrange
        guard_object = self.make_guard(results=[KeyboardInterrupt("operator stopped")])

        # Act
        with self.assertRaises(KeyboardInterrupt) as caught:
            guard_object.dispatch(VmOperation("exec", "selected-vm", guest_argv=("true",)))

        # Assert
        self.assertIn("operator stopped", str(caught.exception))
        outcome = self.audit.records[1]
        self.assertEqual(outcome["event"], "outcome")
        self.assertIsNone(outcome["exit_code"])
        self.assertFalse(outcome["timed_out"])
        self.assertEqual(outcome["post_power"], "unknown")
        self.assertIn("interrupted during VM dispatch", outcome["error"])
        self.assertIn("KeyboardInterrupt", outcome["error"])
        self.assertEqual(guard_object.power_state, "unknown")
        self.assertIsNone(guard_object.blocked_reason)

    def test_dispatch_interruption_during_outcome_persistence_latches_before_reraising(self) -> None:
        # Arrange
        class InterruptingAudit(RecordingAuditSink):
            def record(self, record) -> None:
                if record.get("event") == "outcome":
                    raise KeyboardInterrupt("interrupted while syncing outcome")
                super().record(record)

        audit_sink = InterruptingAudit()
        guard_object = self.make_guard(results=[ok()], audit=audit_sink)

        # Act
        with self.assertRaises(KeyboardInterrupt) as caught:
            guard_object.dispatch(VmOperation("start", "selected-vm", timeout=5.0))

        # Assert
        self.assertIn("interrupted while syncing outcome", str(caught.exception))
        self.assertEqual(len(self.executor.calls), 1)
        self.assertEqual([record["event"] for record in audit_sink.records], ["intent"])
        self.assertIn("unmatched intent requires recovery", guard_object.blocked_reason)

    def test_dispatch_interruption_during_outcome_construction_latches_and_preserves_interruption(self) -> None:
        # Arrange
        timestamps = iter(("2026-01-01T00:00:00.000Z", KeyboardInterrupt("interrupted during outcome build")))

        def timestamp() -> str:
            value = next(timestamps)
            if isinstance(value, BaseException):
                raise value
            return value

        self.reader = StaticPolicyReader()
        self.executor = StubExecutor([ok()])
        self.audit = RecordingAuditSink()
        guard_object = ParallelsGuard(
            self.reader,
            self.executor,
            self.audit,
            "run-1",
            timestamp=timestamp,
            monotonic=lambda: 10.0,
        )

        # Act
        with self.assertRaises(KeyboardInterrupt) as caught:
            guard_object.dispatch(VmOperation("start", "selected-vm", timeout=5.0))

        # Assert
        self.assertIn("interrupted during outcome build", str(caught.exception))
        self.assertEqual(len(self.executor.calls), 1)
        self.assertEqual([record["event"] for record in self.audit.records], ["intent"])
        self.assertIn("could not construct audit outcome", guard_object.blocked_reason)

    def test_dispatch_construction_error_latches_as_audit_failure(self) -> None:
        # Arrange
        timestamps = iter(("2026-01-01T00:00:00.000Z", RuntimeError("timestamp failed")))

        def timestamp() -> str:
            value = next(timestamps)
            if isinstance(value, BaseException):
                raise value
            return value

        self.reader = StaticPolicyReader()
        self.executor = StubExecutor([ok()])
        self.audit = RecordingAuditSink()
        guard_object = ParallelsGuard(
            self.reader,
            self.executor,
            self.audit,
            "run-1",
            timestamp=timestamp,
            monotonic=lambda: 10.0,
        )

        # Act
        with self.assertRaises(AuditSinkError) as caught:
            guard_object.dispatch(VmOperation("start", "selected-vm", timeout=5.0))

        # Assert
        self.assertIn("could not construct audit outcome", str(caught.exception))
        self.assertEqual(len(self.executor.calls), 1)
        self.assertIn("unmatched intent requires recovery", guard_object.blocked_reason)

    def test_policy_reload_interruption_latches_guard_and_preserves_interruption(self) -> None:
        # Arrange
        self.reader = StaticPolicyReader(error=KeyboardInterrupt("policy read interrupted"))
        self.executor = StubExecutor([ok()])
        self.audit = RecordingAuditSink()
        guard_object = ParallelsGuard(
            self.reader,
            self.executor,
            self.audit,
            "run-1",
            timestamp=lambda: "2026-01-01T00:00:00.000Z",
            monotonic=lambda: 10.0,
        )

        # Act
        with self.assertRaises(KeyboardInterrupt) as caught:
            guard_object.dispatch(VmOperation("start", "selected-vm", timeout=5.0))

        # Assert
        self.assertIn("policy read interrupted", str(caught.exception))
        self.assertEqual(self.executor.host_calls, [])
        self.assertEqual(self.executor.calls, [])
        self.assertIn("policy cannot be reloaded", guard_object.blocked_reason)

    def test_dispatch_intent_construction_error_latches_before_dispatch(self) -> None:
        # Arrange
        def fail_timestamp() -> str:
            raise RuntimeError("intent timestamp failed")

        self.reader = StaticPolicyReader()
        self.executor = StubExecutor([ok()])
        self.audit = RecordingAuditSink()
        guard_object = ParallelsGuard(
            self.reader,
            self.executor,
            self.audit,
            "run-1",
            timestamp=fail_timestamp,
            monotonic=lambda: 10.0,
        )

        # Act
        with self.assertRaises(AuditSinkError) as caught:
            guard_object.dispatch(VmOperation("start", "selected-vm", timeout=5.0))

        # Assert
        self.assertIn("could not construct audit intent", str(caught.exception))
        self.assertIn("before VM dispatch", str(caught.exception))
        self.assertEqual(self.executor.calls, [])
        self.assertEqual(self.audit.records, [])
        self.assertIn("could not construct audit intent", guard_object.blocked_reason)

    def test_dispatch_revalidates_policy_after_intent_sync_and_audits_not_dispatched(self) -> None:
        # Arrange
        bound = VmTargetPolicy("parallels", "selected-vm", ("selected-vm", "allowed-two", "allowed-three"))
        drifted = VmTargetPolicy("parallels", "allowed-two", ("selected-vm", "allowed-two", "allowed-three"))

        class HookReader:
            def __init__(self) -> None:
                self.policy = bound
                self.drift_now = False
                self.loads = 0

            def load(self) -> VmTargetPolicy:
                self.loads += 1
                return drifted if self.drift_now else self.policy

        reader = HookReader()
        executor = StubExecutor([ok()])

        class MutatingAudit(RecordingAuditSink):
            def record(self, record) -> None:
                super().record(record)
                if record.get("event") == "intent":
                    reader.drift_now = True

        audit_sink = MutatingAudit()
        guard_object = ParallelsGuard(
            reader,
            executor,
            audit_sink,
            "run-1",
            timestamp=lambda: "2026-01-01T00:00:00.000Z",
            monotonic=lambda: 10.0,
        )
        operation = VmOperation("start", "selected-vm", timeout=5.0)

        # Act
        with self.assertRaises(VmGuardError) as caught:
            guard_object.dispatch(operation)

        # Assert
        self.assertIn("policy drifted after the run was bound", str(caught.exception))
        self.assertEqual(reader.loads, 2)
        self.assertEqual(len(executor.host_calls), 1)
        self.assertEqual(executor.calls, [])
        self.assertEqual([record["event"] for record in audit_sink.records], ["intent", "outcome"])
        outcome = audit_sink.records[1]
        self.assertIsNone(outcome["exit_code"])
        self.assertFalse(outcome["timed_out"])
        self.assertEqual(outcome["post_power"], "unknown")
        self.assertIn("not dispatched before VM execution", outcome["error"])
        self.assertIn("policy drifted", outcome["error"])
        self.assertIn("policy drifted", guard_object.blocked_reason or "")

    def test_dispatch_revalidates_immediately_before_execution_and_audits_not_dispatched(self) -> None:
        # Arrange
        bound = VmTargetPolicy("parallels", "selected-vm", ("selected-vm", "allowed-two", "allowed-three"))
        drifted = VmTargetPolicy("parallels", "selected-vm", ("allowed-two", "allowed-three", "allowed-four"))

        class SequencedReader:
            def __init__(self) -> None:
                self._values = [bound, bound, drifted]
                self.loads = 0

            def load(self) -> VmTargetPolicy:
                value = self._values[min(self.loads, len(self._values) - 1)]
                self.loads += 1
                return value

        reader = SequencedReader()
        executor = StubExecutor([ok()])
        audit_sink = RecordingAuditSink()
        guard_object = ParallelsGuard(
            reader,
            executor,
            audit_sink,
            "run-1",
            timestamp=lambda: "2026-01-01T00:00:00.000Z",
            monotonic=lambda: 10.0,
        )

        # Act
        with self.assertRaises(VmGuardError) as caught:
            guard_object.dispatch(VmOperation("start", "selected-vm", timeout=5.0))

        # Assert
        self.assertIn("policy drifted after the run was bound", str(caught.exception))
        self.assertEqual(reader.loads, 3)
        self.assertEqual(len(executor.host_calls), 1)
        self.assertEqual(executor.calls, [])
        self.assertEqual([record["event"] for record in audit_sink.records], ["intent", "outcome"])
        outcome = audit_sink.records[1]
        self.assertEqual(outcome["exit_code"], None)
        self.assertIn("not dispatched before VM execution", outcome["error"])
        self.assertIn("policy drifted", guard_object.blocked_reason or "")

    def test_dispatch_detects_authoritative_policy_path_replacement_after_intent(self) -> None:
        # Arrange
        base = self.make_temp()
        path = base / "vm-targets.json"
        path.write_text(
            json.dumps(
                {
                    "driver": "parallels",
                    "selected": "selected-vm",
                    "allowed": ["selected-vm", "allowed-two", "allowed-three"],
                }
            ),
            encoding="utf-8",
        )
        reader = PolicyFileReader(path)
        executor = StubExecutor([ok()])

        class ReplacingAudit(RecordingAuditSink):
            def record(self, record) -> None:
                super().record(record)
                if record.get("event") == "intent":
                    replacement = base / "replacement.json"
                    replacement.write_text(
                        json.dumps(
                            {
                                "driver": "parallels",
                                "selected": "allowed-two",
                                "allowed": ["selected-vm", "allowed-two", "allowed-three"],
                            }
                        ),
                        encoding="utf-8",
                    )
                    os.replace(replacement, path)

        audit_sink = ReplacingAudit()
        guard_object = ParallelsGuard(
            reader,
            executor,
            audit_sink,
            "run-1",
            timestamp=lambda: "2026-01-01T00:00:00.000Z",
            monotonic=lambda: 10.0,
        )

        # Act
        with self.assertRaises(VmGuardError) as caught:
            guard_object.dispatch(VmOperation("start", "selected-vm", timeout=5.0))

        # Assert
        self.assertIn("policy drifted after the run was bound", str(caught.exception))
        self.assertEqual(executor.calls, [])
        self.assertEqual([record["event"] for record in audit_sink.records], ["intent", "outcome"])
        self.assertIn("not dispatched before VM execution", audit_sink.records[1]["error"])
        self.assertIn("policy drifted", guard_object.blocked_reason or "")

    def test_dispatch_preserves_interruption_when_outcome_recording_also_fails(self) -> None:
        # Arrange
        audit_sink = RecordingAuditSink(fail_event="outcome")
        guard_object = self.make_guard(
            results=[KeyboardInterrupt("operator stopped")],
            audit=audit_sink,
        )

        # Act
        with self.assertRaises(KeyboardInterrupt) as caught:
            guard_object.dispatch(
                VmOperation("exec", "selected-vm", guest_argv=("true",))
            )

        # Assert
        self.assertEqual(str(caught.exception), "operator stopped")
        self.assertIsInstance(caught.exception.__cause__, AuditSinkError)
        self.assertIn("could not record audit outcome", str(caught.exception.__cause__))
        self.assertIn("unmatched intent requires recovery", guard_object.blocked_reason or "")
        self.assertEqual(len(self.executor.calls), 1)
        self.assertEqual([record["event"] for record in audit_sink.records], ["intent"])
        self.assertEqual(guard_object.power_state, "unknown")

    def test_dispatch_rejects_drop_state_without_any_audited_observation(self) -> None:
        # Arrange
        guard_object = self.make_guard(results=[ok()])

        # Act
        with self.assertRaises(VmGuardError) as caught:
            guard_object.dispatch(VmOperation("stop", "selected-vm", drop_state=True))

        # Assert
        self.assertIn("fresh audited suspended observation", str(caught.exception))
        self.assertEqual(self.executor.host_calls, [])
        self.assertEqual(self.executor.calls, [])
        self.assertEqual(self.audit.records, [])

    def test_dispatch_rejects_drop_state_after_audited_paused_observation(self) -> None:
        # Arrange
        guard_object = self.make_guard(
            results=[ok(vm_info_payload(state="paused")), ok()],
            monotonic_times=(10.0, 10.25, 20.0, 20.25),
        )
        guard_object.probe(
            VmOperation("query", "selected-vm", power_parser=query_power_state)
        )

        # Act
        with self.assertRaises(VmGuardError) as caught:
            guard_object.dispatch(VmOperation("stop", "selected-vm", drop_state=True))

        # Assert
        self.assertIn("fresh audited suspended observation", str(caught.exception))
        self.assertEqual(guard_object.observed_power_state, POWER_PAUSED)
        self.assertEqual(len(self.executor.calls), 1)
        self.assertEqual(len(self.audit.records), 2)

    def test_dispatch_rejects_drop_state_after_audited_running_observation(self) -> None:
        # Arrange
        guard_object = self.make_guard(
            results=[ok(vm_info_payload(state="running")), ok()],
            monotonic_times=(10.0, 10.25, 20.0, 20.25),
        )
        guard_object.probe(
            VmOperation("query", "selected-vm", power_parser=query_power_state)
        )

        # Act
        with self.assertRaises(VmGuardError) as caught:
            guard_object.dispatch(VmOperation("stop", "selected-vm", drop_state=True))

        # Assert
        self.assertIn("fresh audited suspended observation", str(caught.exception))
        self.assertEqual(guard_object.observed_power_state, POWER_RUNNING)
        self.assertEqual(len(self.executor.calls), 1)
        self.assertEqual(len(self.audit.records), 2)

    def test_dispatch_rejects_drop_state_after_a_later_mutation_invalidates_observation(self) -> None:
        # Arrange
        guard_object = self.make_guard(
            results=[ok(vm_info_payload(state="suspended")), ok()],
            monotonic_times=(10.0, 10.25, 20.0, 20.25),
        )
        guard_object.probe(
            VmOperation("query", "selected-vm", power_parser=query_power_state)
        )
        guard_object.dispatch(
            VmOperation("exec", "selected-vm", guest_argv=("true",))
        )

        # Act
        with self.assertRaises(VmGuardError) as caught:
            guard_object.dispatch(VmOperation("stop", "selected-vm", drop_state=True))

        # Assert
        self.assertIn("fresh audited suspended observation", str(caught.exception))
        self.assertEqual(guard_object.observed_power_state, POWER_UNKNOWN)
        self.assertEqual(len(self.executor.calls), 2)
        self.assertEqual(len(self.audit.records), 4)

    def test_dispatch_accepts_drop_state_after_fresh_audited_suspended_observation(self) -> None:
        # Arrange
        guard_object = self.make_guard(
            results=[ok(vm_info_payload(state="suspended")), ok()],
            monotonic_times=(10.0, 10.25, 20.0, 20.25),
        )
        guard_object.probe(
            VmOperation("query", "selected-vm", power_parser=query_power_state)
        )

        # Act
        result = guard_object.dispatch(
            VmOperation("stop", "selected-vm", drop_state=True)
        )

        # Assert
        self.assertTrue(result.succeeded)
        self.assertEqual(
            self.executor.calls[1].argv,
            ("prlctl", "stop", "selected-vm", "--drop-state"),
        )
        self.assertEqual(len(self.audit.records), 4)
        self.assertEqual(self.audit.records[-1]["operation"], "stop")
        self.assertEqual(self.audit.records[-1]["post_power"], "unknown")
        self.assertEqual(guard_object.observed_power_state, POWER_UNKNOWN)

    def test_dispatch_drift_with_unrecordable_not_dispatched_outcome_raises_audit_error(self) -> None:
        # Arrange
        bound = VmTargetPolicy("parallels", "selected-vm", ("selected-vm", "allowed-two", "allowed-three"))
        drifted = VmTargetPolicy("parallels", "allowed-two", ("selected-vm", "allowed-two", "allowed-three"))

        class DriftingReader:
            def __init__(self) -> None:
                self.loads = 0

            def load(self) -> VmTargetPolicy:
                self.loads += 1
                return bound if self.loads == 1 else drifted

        reader = DriftingReader()
        executor = StubExecutor([ok()])
        audit_sink = RecordingAuditSink(fail_event="outcome")
        guard_object = ParallelsGuard(
            reader,
            executor,
            audit_sink,
            "run-1",
            timestamp=lambda: "2026-01-01T00:00:00.000Z",
            monotonic=lambda: 10.0,
        )

        # Act
        with self.assertRaises(AuditSinkError) as caught:
            guard_object.dispatch(VmOperation("start", "selected-vm", timeout=5.0))

        # Assert
        self.assertIn("could not record audit outcome", str(caught.exception))
        self.assertEqual(executor.calls, [])
        self.assertEqual([record["event"] for record in audit_sink.records], ["intent"])
        self.assertIn("VM target policy drifted", guard_object.blocked_reason or "")

    def test_dispatch_preserves_policy_reload_interruption_when_outcome_recording_fails(self) -> None:
        # Arrange
        bound = VmTargetPolicy("parallels", "selected-vm", ("selected-vm", "allowed-two", "allowed-three"))

        class InterruptingReader:
            def __init__(self) -> None:
                self.loads = 0

            def load(self) -> VmTargetPolicy:
                self.loads += 1
                if self.loads == 1:
                    return bound
                raise KeyboardInterrupt("policy reload interrupted")

        reader = InterruptingReader()
        executor = StubExecutor([ok()])
        audit_sink = RecordingAuditSink(fail_event="outcome")
        guard_object = ParallelsGuard(
            reader,
            executor,
            audit_sink,
            "run-1",
            timestamp=lambda: "2026-01-01T00:00:00.000Z",
            monotonic=lambda: 10.0,
        )

        # Act
        with self.assertRaises(KeyboardInterrupt) as caught:
            guard_object.dispatch(VmOperation("start", "selected-vm", timeout=5.0))

        # Assert
        self.assertEqual(str(caught.exception), "policy reload interrupted")
        self.assertIsInstance(caught.exception.__cause__, AuditSinkError)
        self.assertIn("could not record audit outcome", str(caught.exception.__cause__))
        self.assertEqual(executor.calls, [])
        self.assertEqual([record["event"] for record in audit_sink.records], ["intent"])
        self.assertIn("policy cannot be reloaded", guard_object.blocked_reason or "")
