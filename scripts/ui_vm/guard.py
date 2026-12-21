"""Fail-closed policy and audit guard around every selected-VM operation."""

from __future__ import annotations

import time
from typing import Callable, Sequence, cast

from .audit import AuditSinkError, intent_record, outcome_record, utc_timestamp
from .model import (
    CommandFailure,
    CommandResult,
    POWER_SUSPENDED,
    POWER_UNKNOWN,
    POWER_STATES,
    UiVmError,
    VmOperation,
    redact_text,
)
from .policy import VmTargetPolicy
from .ports import AuditSink, PrlctlExecutor, TargetPolicyReader

MUTATION_OPERATIONS = frozenset({"harden", "start", "stop", "suspend", "resume", "exec"})
QUERY_OPERATIONS = frozenset({"query"})
ALLOWED_OPERATIONS = MUTATION_OPERATIONS | QUERY_OPERATIONS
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
        if operation.drop_state:
            if kind != "stop" or len(argv) != 4 or argv[1] != kind or argv[2] != target or argv[3] != "--drop-state":
                raise VmGuardError("refusing a malformed selected-VM stop --drop-state command")
            return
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
        policy: VmTargetPolicy | None = None,
        timestamp: Callable[[], str] = utc_timestamp,
        monotonic: Callable[[], float] = time.monotonic,
    ) -> None:
        if not run_id.strip():
            raise VmGuardError("refusing to build a VM guard without a run id")
        self._policy_reader = policy_reader
        self._executor = executor
        self._audit_sink = audit_sink
        self._run_id = run_id
        self._bound_policy = policy
        self._timestamp = timestamp
        self._monotonic = monotonic
        self._power = POWER_UNKNOWN
        self._observed_power = POWER_UNKNOWN
        self._sequence = 0
        self._blocked_reason: str | None = None

    @property
    def power_state(self) -> str:
        return self._power

    @property
    def observed_power_state(self) -> str:
        """The last fresh audited query observation, or unknown."""
        return self._observed_power

    @property
    def blocked_reason(self) -> str | None:
        """The latched failure that permanently blocks this guard, if any."""
        return self._blocked_reason

    @property
    def target(self) -> str:
        """The bound selected target name."""
        if self._bound_policy is None:
            raise VmGuardError("VM guard has no loaded policy snapshot")
        return self._bound_policy.selected

    def _latch(self, reason: str) -> None:
        if self._blocked_reason is None:
            self._blocked_reason = reason

    def _ensure_operational(self) -> None:
        if self._blocked_reason is not None:
            raise VmGuardError(
                f"refusing VM operation after guard latch: {self._blocked_reason}"
            )

    def _check_policy(self) -> VmTargetPolicy:
        self._ensure_operational()
        try:
            current = self._policy_reader.load()
        except BaseException as error:
            reason = f"policy cannot be reloaded before VM dispatch: {error}"
            self._latch(reason)
            raise
        if self._bound_policy is None:
            self._bound_policy = current
        elif current != self._bound_policy:
            reason = (
                "VM target policy drifted after the run was bound: "
                f"bound {self._bound_policy!r}, observed {current!r}"
            )
            self._latch(reason)
            raise VmGuardError(reason)
        return current

    def _record_or_latch(
        self,
        record: dict[str, object],
        *,
        phase: str,
        intent_id: str,
        after_dispatch: bool,
    ) -> None:
        try:
            self._audit_sink.record(record)
        except BaseException as error:
            detail = f"could not record audit {phase} for intent {intent_id}"
            if after_dispatch:
                detail += "; unmatched intent requires recovery"
            else:
                detail += " before VM dispatch"
            detail += f": {error}"
            self._latch(detail)
            if isinstance(error, Exception):
                raise AuditSinkError(detail) from error
            raise

    def _build_or_latch(
        self,
        build: Callable[[], dict[str, object]],
        *,
        phase: str,
        intent_id: str,
        after_dispatch: bool,
    ) -> dict[str, object]:
        try:
            return build()
        except BaseException as error:
            detail = f"could not construct audit {phase} for intent {intent_id}"
            if after_dispatch:
                detail += "; unmatched intent requires recovery"
            else:
                detail += " before VM dispatch"
            detail += f": {type(error).__name__}: {error}"
            self._latch(detail)
            if isinstance(error, Exception):
                raise AuditSinkError(detail) from error
            raise

    def _record_not_dispatched(
        self,
        *,
        drift: BaseException,
        intent_id: str,
        target: str,
        operation: VmOperation,
        host_argv: tuple[str, ...],
        guest_argv: list[str] | None,
        pre_power: str,
    ) -> None:
        error_text = f"not dispatched before VM execution: {drift}"
        try:
            outcome = self._build_or_latch(
                lambda: outcome_record(
                    timestamp=self._timestamp(),
                    run_id=self._run_id,
                    intent_id=intent_id,
                    vm=target,
                    operation=operation.kind,
                    host_argv=host_argv,
                    guest_argv=guest_argv,
                    timeout=operation.timeout,
                    pre_power=pre_power,
                    post_power=POWER_UNKNOWN,
                    exit_code=None,
                    duration_ms=0,
                    timed_out=False,
                    result=None,
                    error=redact_text(error_text),
                ),
                phase="outcome",
                intent_id=intent_id,
                after_dispatch=False,
            )
            self._record_or_latch(
                outcome,
                phase="outcome",
                intent_id=intent_id,
                after_dispatch=False,
            )
        except BaseException as audit_error:
            if not isinstance(drift, Exception):
                raise drift from audit_error
            raise
        raise drift

    def _run(self, operation: VmOperation, *, read_only: bool) -> CommandResult:
        policy = self._check_policy()
        if read_only:
            if operation.kind not in QUERY_OPERATIONS:
                raise VmGuardError(
                    f"refusing non-query Parallels operation {operation.kind!r} on the read-only port"
                )
        else:
            if operation.kind not in ALLOWED_OPERATIONS:
                raise VmGuardError(
                    f"refusing unallowlisted Parallels operation {operation.kind!r}"
                )
            if operation.kind in QUERY_OPERATIONS:
                raise VmGuardError(
                    "refusing a query operation on the mutation dispatch port; use the read-only query port"
                )
        if operation.target != policy.selected or operation.target not in policy.allowed:
            raise VmGuardError(
                f"refusing VM target {operation.target!r}; only the selected allowed VM "
                f"{policy.selected!r} may be used"
            )
        target = policy.selected
        if operation.drop_state and self._observed_power != POWER_SUSPENDED:
            raise VmGuardError(
                f"refusing selected-VM stop --drop-state on '{target}': a fresh audited "
                f"suspended observation is required; observed power state is "
                f"{self._observed_power!r}"
            )
        host_argv = tuple(self._executor.host_argv(operation))
        _validate_host_argv(operation, host_argv, target)
        pre_power = self._power
        self._sequence += 1
        intent_id = f"{self._sequence:04d}"
        guest_argv = None if operation.guest_argv is None else list(operation.guest_argv)
        intent = self._build_or_latch(
            lambda: intent_record(
                timestamp=self._timestamp(),
                run_id=self._run_id,
                intent_id=intent_id,
                vm=target,
                operation=operation.kind,
                host_argv=host_argv,
                guest_argv=guest_argv,
                pre_power=pre_power,
                timeout=operation.timeout,
            ),
            phase="intent",
            intent_id=intent_id,
            after_dispatch=False,
        )
        self._record_or_latch(
            intent, phase="intent", intent_id=intent_id, after_dispatch=False
        )

        # Policy may change while the synchronous intent record is syncing.
        # Re-open the authoritative policy after that sync and immediately
        # before execution; drift is latched and audited as not dispatched.
        try:
            self._check_policy()
        except BaseException as drift:
            self._record_not_dispatched(
                drift=drift,
                intent_id=intent_id,
                target=target,
                operation=operation,
                host_argv=host_argv,
                guest_argv=guest_argv,
                pre_power=pre_power,
            )
        try:
            self._check_policy()
        except BaseException as drift:
            self._record_not_dispatched(
                drift=drift,
                intent_id=intent_id,
                target=target,
                operation=operation,
                host_argv=host_argv,
                guest_argv=guest_argv,
                pre_power=pre_power,
            )
        self._observed_power = POWER_UNKNOWN
        started = self._monotonic()
        result: CommandResult | None = None
        command_failure: CommandFailure | None = None
        unexpected: Exception | None = None
        interrupted: BaseException | None = None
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
        except BaseException as error:
            interrupted = error

        parse_failure: UiVmError | None = None
        post_power_after: str = POWER_UNKNOWN

        def build_outcome() -> dict[str, object]:
            nonlocal parse_failure, post_power_after
            duration_ms = max(0, int((self._monotonic() - started) * 1000))
            post_power = POWER_UNKNOWN
            parse_failure = None
            exit_code: int | None = None
            timed_out = False
            error_text: str | None = None
            if interrupted is not None:
                exit_code = None
                timed_out = False
                error_text = f"interrupted during VM dispatch: {type(interrupted).__name__}: {interrupted}"
            elif command_failure is not None:
                exit_code = command_failure.result.returncode
                timed_out = command_failure.timed_out
                error_text = str(command_failure)
            elif unexpected is not None:
                error_text = f"{type(unexpected).__name__}: {unexpected}"
            else:
                completed = cast(CommandResult, result)
                exit_code = completed.returncode
                if completed.succeeded:
                    if operation.power_parser is not None:
                        try:
                            post_power = operation.power_parser(completed, target)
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
                    elif operation.kind == "exec":
                        # Exec never changes guest power; the last verified
                        # state remains valid for a successful command.
                        post_power = pre_power
                    else:
                        # Lifecycle commands leave power unknown until a
                        # separate guarded query observes the VM.
                        post_power = POWER_UNKNOWN
                else:
                    error_text = f"{operation.kind} exited with code {completed.returncode}"
                    if operation.kind == "exec":
                        post_power = pre_power
            post_power_after = post_power
            return outcome_record(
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
                error=None if error_text is None else redact_text(error_text),
            )

        try:
            outcome = self._build_or_latch(
                build_outcome,
                phase="outcome",
                intent_id=intent_id,
                after_dispatch=True,
            )
            self._record_or_latch(
                outcome, phase="outcome", intent_id=intent_id, after_dispatch=True
            )
        except BaseException as audit_failure:
            if interrupted is not None:
                raise interrupted from audit_failure
            raise
        if read_only:
            self._observed_power = post_power_after
        else:
            self._power = post_power_after
        if interrupted is not None:
            raise interrupted
        if command_failure is not None:
            raise command_failure
        if unexpected is not None:
            raise unexpected
        if parse_failure is not None:
            raise parse_failure
        return cast(CommandResult, result)

    def dispatch(self, operation: VmOperation) -> CommandResult:
        """Dispatch one guard-allowed mutation operation with durable audit."""
        return self._run(operation, read_only=False)

    def probe(self, operation: VmOperation) -> CommandResult:
        """Dispatch one audited read-only selected-VM query without mutating state."""
        return self._run(operation, read_only=True)
