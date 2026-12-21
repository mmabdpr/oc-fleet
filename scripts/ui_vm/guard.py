"""Fail-closed policy and audit guard around every selected-VM operation."""

from __future__ import annotations

import time
from typing import Callable, Sequence, cast

from .audit import AuditSinkError, intent_record, outcome_record, utc_timestamp
from .model import (
    CommandFailure,
    CommandResult,
    POWER_UNKNOWN,
    POWER_STATES,
    UiVmError,
    VmOperation,
)
from .ports import AuditSink, PrlctlExecutor, TargetPolicyReader

ALLOWED_OPERATIONS = frozenset(
    {"query", "harden", "start", "stop", "suspend", "resume", "exec"}
)
LIFECYCLE_OPERATIONS = frozenset({"start", "stop", "suspend", "resume"})


class VmGuardError(UiVmError):
    """An operation was rejected before any allowlisted host dispatch."""


def _validate_host_argv(operation: VmOperation, argv: Sequence[str], target: str) -> None:
    """Verify the executor rendered only the typed allowlisted operation."""
    if not argv or not argv[0]:
        raise VmGuardError("refusing an empty host command")
    kind = operation.kind
    if kind == "query":
        if len(argv) != 5 or tuple(argv[1:4]) != ("list", "--info", "--json") or argv[4] != target:
            raise VmGuardError("refusing a malformed selected-VM query command")
        return
    if kind == "harden":
        if len(argv) < 4 or argv[1] != "set" or argv[2] != target:
            raise VmGuardError("refusing a malformed selected-VM hardening command")
        return
    if kind in LIFECYCLE_OPERATIONS:
        if len(argv) != 3 or argv[1] != kind or argv[2] != target:
            raise VmGuardError(f"refusing a malformed selected-VM {kind} command")
        return
    if operation.guest_argv is None or not operation.guest_argv:
        raise VmGuardError("refusing an exec operation without a guest command")
    if len(argv) < 5 or argv[1] != "exec" or argv[2] != target:
        raise VmGuardError("refusing a malformed selected-VM exec command")
    if argv[3] == "--current-user":
        if len(argv) != 5:
            raise VmGuardError("refusing a malformed current-user exec command")
        return
    if argv[3] == "--user":
        if len(argv) != 6 or not argv[4]:
            raise VmGuardError("refusing a malformed named-user exec command")
        return
    raise VmGuardError("refusing an exec command without a supported guest login flag")


class ParallelsGuard:
    """Validate policy and target, durably log intent/outcome, then dispatch."""

    def __init__(
        self,
        policy_reader: TargetPolicyReader,
        executor: PrlctlExecutor,
        audit_sink: AuditSink,
        run_id: str,
        *,
        timestamp: Callable[[], str] = utc_timestamp,
        monotonic: Callable[[], float] = time.monotonic,
    ) -> None:
        if not run_id.strip():
            raise VmGuardError("refusing to build a VM guard without a run id")
        self._policy_reader = policy_reader
        self._executor = executor
        self._audit_sink = audit_sink
        self._run_id = run_id
        self._timestamp = timestamp
        self._monotonic = monotonic
        self._power = POWER_UNKNOWN
        self._sequence = 0

    @property
    def power_state(self) -> str:
        return self._power

    def dispatch(self, operation: VmOperation) -> CommandResult:
        policy = self._policy_reader.load()
        if operation.kind not in ALLOWED_OPERATIONS:
            raise VmGuardError(
                f"refusing unallowlisted Parallels operation {operation.kind!r}"
            )
        if operation.target != policy.selected or operation.target not in policy.allowed:
            raise VmGuardError(
                f"refusing VM target {operation.target!r}; only the selected allowed VM "
                f"{policy.selected!r} may be used"
            )
        target = policy.selected
        host_argv = tuple(self._executor.host_argv(operation))
        _validate_host_argv(operation, host_argv, target)
        pre_power = self._power
        self._sequence += 1
        intent_id = f"{self._sequence:04d}"
        guest_argv = None if operation.guest_argv is None else list(operation.guest_argv)
        intent = intent_record(
            timestamp=self._timestamp(),
            run_id=self._run_id,
            intent_id=intent_id,
            vm=target,
            operation=operation.kind,
            host_argv=host_argv,
            guest_argv=guest_argv,
            pre_power=pre_power,
            timeout=operation.timeout,
        )
        try:
            self._audit_sink.record(intent)
        except Exception as error:
            raise AuditSinkError(
                f"could not record audit intent {intent_id} before VM dispatch: {error}"
            ) from error

        started = self._monotonic()
        result: CommandResult | None = None
        command_failure: CommandFailure | None = None
        unexpected: Exception | None = None
        try:
            result = self._executor.execute(
                host_argv,
                stdin=operation.stdin,
                timeout=operation.timeout,
            )
        except CommandFailure as error:
            command_failure = error
            result = error.result
        except Exception as error:
            unexpected = error
        duration_ms = max(0, int((self._monotonic() - started) * 1000))
        post_power = POWER_UNKNOWN
        parse_failure: UiVmError | None = None
        exit_code: int | None = None
        timed_out = False
        error_text: str | None = None
        if command_failure is not None:
            exit_code = command_failure.result.returncode
            timed_out = command_failure.timed_out
            error_text = str(command_failure)
        elif unexpected is not None:
            error_text = str(unexpected)
        else:
            result = cast(CommandResult, result)
            exit_code = result.returncode
            if result.succeeded:
                if operation.power_parser is not None:
                    try:
                        post_power = operation.power_parser(result, target)
                    except Exception as error:
                        parse_failure = (
                            error if isinstance(error, UiVmError) else UiVmError(str(error))
                        )
                        post_power = POWER_UNKNOWN
                        error_text = str(parse_failure)
                    if post_power not in POWER_STATES and parse_failure is None:
                        parse_failure = UiVmError(
                            f"state parser returned unsupported power state {post_power!r}"
                        )
                        post_power = POWER_UNKNOWN
                        error_text = str(parse_failure)
                elif operation.power_after is not None:
                    post_power = operation.power_after
                else:
                    post_power = pre_power
            else:
                error_text = f"{operation.kind} exited with code {result.returncode}"
                if operation.kind == "exec":
                    post_power = pre_power

        outcome = outcome_record(
            timestamp=self._timestamp(),
            run_id=self._run_id,
            intent_id=intent_id,
            vm=target,
            operation=operation.kind,
            host_argv=host_argv,
            guest_argv=guest_argv,
            timeout=operation.timeout,
            pre_power=pre_power,
            post_power=post_power,
            exit_code=exit_code,
            duration_ms=duration_ms,
            timed_out=timed_out,
            result=result,
            error=error_text,
        )
        try:
            self._audit_sink.record(outcome)
        except Exception as error:
            raise AuditSinkError(
                f"could not record audit outcome for intent {intent_id} after VM dispatch; "
                f"unmatched intent requires recovery: {error}"
            ) from error
        self._power = post_power
        if command_failure is not None:
            raise command_failure
        if unexpected is not None:
            raise unexpected
        if parse_failure is not None:
            raise parse_failure
        return cast(CommandResult, result)
