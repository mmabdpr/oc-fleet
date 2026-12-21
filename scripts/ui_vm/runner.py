"""Orchestration for the selected assigned-VM real UI test run.

The runner prepares the selected assigned VM, copies the worktree in, starts a
root-owned live isolation channel inside the guest, runs the real UI suites as
a non-root user, revokes the guest attestation channel on suite exit even with
``--keep``, collects evidence, and restores the VM power state on teardown. The
channel is the run binding the host-execution guard requires: it is a Unix
socket created by a root process that the ordinary test user cannot create or
replace, it answers a fresh nonce, and it names the run and the guest
repository. A marker file, environment variable, or self-issued proof file
alone never authorizes a launch.
"""

from __future__ import annotations

import os
import re
import shlex
import time
from pathlib import Path, PurePosixPath
from typing import Callable, Sequence

from .audit import AuditSinkError, safe_stream_bytes
from .guard import VmGuardError
from .guest import background_shell_command
from .model import CommandFailure, DriverUnavailableError, Suite, UiVmConfig, UiVmError, redact_text
from .ports import VmDriver, VmGuardStatus, VmQueryPort

# Host-only state never leaves the machine; dependencies are reinstalled inside
# the guest and evidence directories are copied back explicitly. `.fleet` is
# the local board state directory, not product input for the test run.
COPY_EXCLUDES = (
    ".git",
    ".fleet",
    ".DS_Store",
    "node_modules",
    "plugin/node_modules",
    "coverage",
    "plugin/coverage",
    "artifacts",
    "plugin/artifacts",
    "plugin/test/e2e/visual/artifacts",
)

# The runner sets the marker and keeps click-through evidence so failures can
# be inspected after the guest is destroyed. The channel path and run id are
# added per run; the guest-side guard performs a live nonce handshake with the
# root-owned channel before any UI process is resolved or spawned.
GUEST_UI_ENV = {
    "OC_FLEET_UI_ISOLATION": "vm",
    "OC_FLEET_E2E_KEEP_ARTIFACTS": "1",
}

CHANNEL_DIRECTORY = "/var/run/oc-fleet-ui-isolation"
CHANNEL_SOCKET = f"{CHANNEL_DIRECTORY}/attest.sock"
CHANNEL_READY = f"{CHANNEL_DIRECTORY}/ready"
CHANNEL_PID = f"{CHANNEL_DIRECTORY}/agent.pid"
# Every guest attestation response is bounded by this per-run lease. If an
# audit latch stops the host from dispatching revocation, authorization for
# the guest UI run expires without requiring another VM command.
CHANNEL_LEASE_SECONDS = 4 * 60 * 60
AGENT_RELATIVE_PATH = "plugin/test/e2e/harness/isolation-agent.ts"

BASELINES_RELATIVE_PATH = "plugin/test/e2e/visual/baselines"


def guest_ui_env(run_id: str) -> dict[str, str]:
    """Environment for every suite command executed inside the guest."""
    return {
        **GUEST_UI_ENV,
        "OC_FLEET_UI_ISOLATION_CHANNEL": CHANNEL_SOCKET,
        "OC_FLEET_UI_ISOLATION_RUN": run_id,
    }


def default_run_id() -> str:
    return f"run-{os.getpid()}-{int(time.time())}"


def isolation_channel_launch(
    agent: Sequence[str], log_path: str, *, pid_path: str | None = None
) -> str:
    """Render the guest shell that starts the root-owned isolation channel.

    The channel-directory setup runs synchronously before the agent is
    detached so a readiness poll cannot accept a stale socket and ready file
    left in the base image. ``background_shell_command`` already ends with the
    ``&`` async-list terminator, so the readiness loop must follow it directly
    as a new list: appending ``;`` would render the invalid ``&;`` sequence and
    every ``sh -c`` launch would fail with a syntax error before any suite.
    """
    setup = (
        f"mkdir -p {CHANNEL_DIRECTORY} && chmod 0755 {CHANNEL_DIRECTORY} && "
        f"rm -f {CHANNEL_SOCKET} {CHANNEL_READY}"
    )
    background = background_shell_command(agent, log_path)
    if pid_path is not None:
        setup += f" && rm -f {shlex.quote(pid_path)}"
        background += f" echo $! > {shlex.quote(pid_path)};"
    return (
        f"{setup}; "
        f"{background} "
        "i=0; while [ \"$i\" -lt 60 ]; do "
        f"if [ -S {CHANNEL_SOCKET} ] && [ -f {CHANNEL_READY} ]; then exit 0; fi; "
        "sleep 1; i=$((i+1)); done; exit 4"
    )


def isolation_channel_cleanup(*, pid_path: str = CHANNEL_PID) -> str:
    """Render the root guest shell that revokes the live attestation channel."""
    pid = shlex.quote(pid_path)
    return (
        f"if [ -f {pid} ]; then "
        f"pid=$(cat {pid}); "
        "case \"$pid\" in ''|*[!0-9]*) ;; *) "
        "kill -TERM \"$pid\" 2>/dev/null || true; "
        "i=0; while kill -0 \"$pid\" 2>/dev/null && [ \"$i\" -lt 20 ]; do sleep 1; i=$((i+1)); done; "
        "kill -KILL \"$pid\" 2>/dev/null || true ;; esac; "
        f"rm -f {pid}; fi; rm -f {CHANNEL_SOCKET} {CHANNEL_READY}"
    )


class UiVmRunner:
    """Provision, copy, run, revoke, collect, and tear down one isolated UI run."""

    def __init__(
        self,
        driver: VmDriver,
        query: VmQueryPort,
        *,
        guest_root: str = "/tmp/oc-fleet-ui",
        run_id_factory: Callable[[], str] = default_run_id,
        logger: Callable[[str], None] = print,
        guard_status: VmGuardStatus | None = None,
    ) -> None:
        self._driver = driver
        if not hasattr(query, "inspect"):
            raise UiVmError("runner requires a separately injected read-only VmQueryPort")
        self._query: VmQueryPort = query
        self._guest_root = guest_root.rstrip("/")
        self._run_id_factory = run_id_factory
        self._logger = logger
        self._guard_status = guard_status
        self._lines: list[str] = []
        self._channel_launch_attempted = False

    def run(self, config: UiVmConfig) -> int:
        observation = self._query.inspect()
        if not observation.available:
            raise DriverUnavailableError(
                f"{observation.driver} is unavailable: {observation.detail}"
            )
        self._log(f"using {observation.detail}")

        self._channel_launch_attempted = False
        run_id = self._run_id_factory()
        workspace = self._canonical_path(config.workspace)
        repo = f"{self._guest_root}/{run_id}/repo"
        evidence_root = self._evidence_root(config, run_id)
        copied = False
        audit_failed = False
        halted = False
        exit_code = 0
        error: BaseException | None = None
        cleanup_error: Exception | None = None
        destroy_error: Exception | None = None
        collect_error: Exception | None = None
        log_error: Exception | None = None
        try:
            self._driver.provision()
            self._log(f"prepared selected VM for run at {repo}")
            self._driver.start()
            self._driver.wait_until_ready()
            self._driver.copy_in(workspace, repo, excludes=COPY_EXCLUDES)
            copied = True
            self._start_isolation_channel(run_id, repo)
            for index, suite in enumerate((*config.setup_suites, *config.test_suites)):
                self._log(f"running {suite.name}: {' '.join(suite.argv)}")
                try:
                    result = self._driver.exec(
                        suite.argv,
                        cwd=self._suite_workdir(repo, suite),
                        env=guest_ui_env(run_id),
                    )
                except CommandFailure as failure:
                    self._record_command(evidence_root, index, suite, failure.result)
                    raise
                self._record_command(evidence_root, index, suite, result)
                self._log(f"{suite.name}: exit {result.returncode}")
                if not result.succeeded:
                    exit_code = result.returncode or 1
                    break
            if config.update_baselines and exit_code == 0:
                omitted = self._driver.copy_out(
                    f"{repo}/{BASELINES_RELATIVE_PATH}",
                    workspace / BASELINES_RELATIVE_PATH,
                    root=workspace,
                ) or ()
                if omitted:
                    raise UiVmError(
                        "refusing to update reviewed visual baselines because unsafe or invalid "
                        "files were omitted: "
                        + ", ".join(redact_text(name) for name in omitted)
                    )
                self._log("copied reviewed visual baselines back to the worktree")
        except BaseException as caught:
            error = caught
            if isinstance(caught, (AuditSinkError, VmGuardError)):
                audit_failed = True
                halted = True
            elif not isinstance(caught, Exception) and self._guard_latched():
                # An interruption that follows an audit/guard outcome latch
                # must stop every later VM dispatch. A healthy audited
                # interruption still attempts revocation, collection, and
                # teardown before re-raising the original interruption.
                audit_failed = True
                halted = True
        finally:
            # Revoke the live guest attestation on every healthy suite exit,
            # including --keep, a partial channel launch, and an audited
            # interruption when the guard did not latch. A guard latch stops
            # all further VM dispatch; the guest lease bounds authorization
            # and its expiry is reported as pending.
            if self._channel_launch_attempted and not halted:
                try:
                    self._revoke_isolation_channel()
                    self._log("revoked guest isolation channel attestation")
                except BaseException as caught:
                    self._log(f"isolation channel cleanup failed: {caught}")
                    if isinstance(caught, (AuditSinkError, VmGuardError)):
                        audit_failed = True
                        halted = True
                        if error is None:
                            error = caught
                    elif isinstance(caught, Exception):
                        cleanup_error = caught
                    else:
                        halted = True
                        error = caught
            if copied:
                if halted:
                    self._log(
                        "audit or guard latch latched; skipping artifact collection and VM "
                        "teardown because no further VM command may be dispatched"
                    )
                else:
                    try:
                        self._collect_artifacts(evidence_root, config, repo)
                    except BaseException as caught:
                        if isinstance(caught, (AuditSinkError, VmGuardError)):
                            audit_failed = True
                            halted = True
                            if error is None:
                                error = caught
                            self._log(
                                "audit or guard latch during collection; stopping VM teardown"
                            )
                        elif isinstance(caught, Exception):
                            collect_error = caught
                            self._log(f"artifact collection failed: {caught}")
                        else:
                            halted = True
                            error = caught
            if not config.keep and not halted:
                try:
                    self._driver.destroy()
                    self._log("restored selected VM teardown power state")
                except BaseException as caught:
                    if isinstance(caught, (AuditSinkError, VmGuardError)):
                        audit_failed = True
                        halted = True
                        if error is None:
                            error = caught
                        self._log("audit or guard latch during teardown; skipping VM teardown")
                    elif isinstance(caught, Exception):
                        destroy_error = caught
                        self._log(f"teardown failed: {caught}")
                    else:
                        halted = True
                        error = caught
            if halted:
                if audit_failed:
                    self._log(
                        "audit failure latched; all VM dispatch stopped; guest run lease "
                        "expiry is pending and requires expiry confirmation"
                    )
                else:
                    self._log(
                        "run interrupted; all VM dispatch stopped; guest run lease expiry is "
                        "pending and requires expiry confirmation"
                    )
            try:
                self._write_log(evidence_root)
            except UiVmError as caught:
                log_error = caught
                self._log(f"could not write run.log: {caught}")

        first_failure = cleanup_error or destroy_error or collect_error
        if error is not None:
            if first_failure is not None:
                label = (
                    "cleanup"
                    if cleanup_error is not None
                    else "teardown"
                    if destroy_error is not None
                    else "artifact collection"
                )
                if not isinstance(error, Exception):
                    error.add_note(f"{label} also failed: {first_failure}")
                    raise error
                raise UiVmError(f"{error}; {label} also failed: {first_failure}") from error
            raise error
        if cleanup_error is not None:
            if exit_code != 0:
                raise UiVmError(
                    f"suite failed with exit code {exit_code}; cleanup also failed: {cleanup_error}"
                ) from cleanup_error
            if isinstance(cleanup_error, UiVmError):
                raise cleanup_error
            raise UiVmError(f"isolation channel cleanup failed: {cleanup_error}") from cleanup_error
        if destroy_error is not None:
            if exit_code != 0:
                raise UiVmError(
                    f"suite failed with exit code {exit_code}; teardown also failed: {destroy_error}"
                ) from destroy_error
            if isinstance(destroy_error, UiVmError):
                raise destroy_error
            raise UiVmError(f"teardown failed: {destroy_error}") from destroy_error
        if collect_error is not None and exit_code == 0:
            if isinstance(collect_error, UiVmError):
                raise collect_error
            raise UiVmError(f"artifact collection failed: {collect_error}") from collect_error
        if log_error is not None and exit_code == 0:
            raise log_error
        return exit_code

    def _start_isolation_channel(self, run_id: str, repo: str) -> None:
        """Start the root-owned live channel that proves this is a runner guest."""
        root_uid = self._driver.exec_root(["id", "-u"], timeout=30)
        if not root_uid.succeeded or root_uid.stdout_text.strip() != "0":
            raise UiVmError(
                "the selected guest cannot execute commands as root; configure passwordless sudo "
                "(sudo -n) for the guest test user so the isolation channel can be provisioned outside "
                "the test user's control"
            )
        test_uid = self._driver.exec(["id", "-u"], timeout=30)
        if not test_uid.succeeded or test_uid.stdout_text.strip() in ("", "0"):
            raise UiVmError(
                "the selected guest test user is missing or is root; create a non-root user for the real "
                "UI suites so the test process cannot replace the root-owned isolation channel"
            )
        node = self._driver.exec(["sh", "-c", "command -v node"], timeout=30)
        node_output = node.stdout_text.strip()
        node_path = node_output.splitlines()[0] if node_output else ""
        if not node.succeeded or not node_path.startswith("/"):
            raise UiVmError(
                "could not locate an absolute node executable inside the selected guest; install Node.js "
                "and npm in the selected assigned VM"
            )
        agent_path = f"{repo}/{AGENT_RELATIVE_PATH}"
        log_path = f"/tmp/oc-fleet-ui-attest-{run_id}.log"
        agent = [
            node_path,
            "--experimental-strip-types",
            agent_path,
            "--socket",
            CHANNEL_SOCKET,
            "--run",
            run_id,
            "--repo",
            repo,
            "--ready",
            CHANNEL_READY,
            "--lease-seconds",
            str(CHANNEL_LEASE_SECONDS),
        ]
        # Run the channel-directory setup synchronously before detaching the
        # agent: if setup were part of the backgrounded `&&` list, the
        # readiness poll could accept a stale socket and ready file from the
        # base image before the new run's files are removed and recreated.
        launch = isolation_channel_launch(agent, log_path, pid_path=CHANNEL_PID)
        # Mark the partial launch before dispatch: if the launch command fails
        # or its audit is interrupted after the guest shell may have started
        # the agent, teardown still attempts audited channel revocation.
        self._channel_launch_attempted = True
        result = self._driver.exec_root(["sh", "-c", launch], timeout=120)
        if not result.succeeded:
            detail = result.stderr_text.strip() or result.stdout_text.strip()
            raise UiVmError(
                "could not start the root-owned isolation channel inside the selected guest: "
                f"{detail or f'exit code {result.returncode}'}; inspect the guest log at {log_path}"
            )
        self._log("started root-owned isolation channel for this run")

    def _revoke_isolation_channel(self) -> None:
        """Stop the root-owned channel and remove its live attestation files."""
        result = self._driver.exec_root(
            ["sh", "-c", isolation_channel_cleanup()], timeout=60
        )
        if not result.succeeded:
            detail = result.stderr_text.strip() or result.stdout_text.strip()
            raise UiVmError(
                "could not revoke the root-owned isolation channel in the selected guest: "
                f"{detail or f'exit code {result.returncode}'}"
            )

    def _guard_latched(self) -> bool:
        return (
            self._guard_status is not None
            and self._guard_status.blocked_reason is not None
        )

    def _canonical_path(self, path: Path) -> Path:
        return Path(os.path.realpath(path))

    def _evidence_root(self, config: UiVmConfig, run_id: str) -> Path:
        """Create a fresh per-run evidence directory below the configured root.

        The configured root is canonicalized once, then the run directory is
        created exclusively. An existing directory, a symlink, or any other
        pre-existing entry is refused so stale evidence cannot be republished
        and a symlink cannot redirect the run's output outside the approved
        root.
        """
        if not run_id or run_id in (".", "..") or "/" in run_id or "\\" in run_id:
            raise UiVmError(f"refusing an evidence run id that is not one path component: {run_id!r}")
        approved = self._canonical_path(config.artifacts)
        approved.mkdir(parents=True, exist_ok=True)
        root = approved / run_id
        try:
            root.mkdir()
        except FileExistsError as error:
            raise UiVmError(
                f"refusing to reuse the existing evidence directory: {root}; each run must write a fresh directory"
            ) from error
        return root

    def _evidence_directory(self, root: Path, name: str) -> Path:
        """Create one evidence subdirectory, refusing a pre-existing symlink."""
        directory = root / name
        try:
            directory.mkdir()
        except FileExistsError:
            if directory.is_symlink() or not directory.is_dir():
                raise OSError(f"refusing to write evidence through a symlink: {directory}") from None
        return directory

    def _write_evidence(self, path: Path, payload: bytes) -> None:
        """Write one evidence file without following a pre-existing symlink."""
        flags = os.O_WRONLY | os.O_CREAT | os.O_TRUNC | getattr(os, "O_NOFOLLOW", 0)
        descriptor = os.open(path, flags, 0o600)
        with os.fdopen(descriptor, "wb") as handle:
            handle.write(payload)

    def _record_command(self, root: Path, index: int, suite: Suite, result) -> None:
        """Persist one command's safe output before teardown can hide diagnostics."""
        try:
            command_dir = self._evidence_directory(root, "commands")
            slug = re.sub(r"[^a-z0-9]+", "-", suite.name.lower()).strip("-") or "command"
            prefix = command_dir / f"{index:02d}-{slug}"
            self._write_evidence(
                Path(f"{prefix}.stdout.txt"), safe_stream_bytes(result.stdout)
            )
            self._write_evidence(
                Path(f"{prefix}.stderr.txt"), safe_stream_bytes(result.stderr)
            )
        except OSError as error:
            raise UiVmError(
                f"could not publish command evidence for {suite.name}: {error}"
            ) from error

    def _collect_artifacts(self, root: Path, config: UiVmConfig, repo: str) -> None:
        for relative in config.artifact_paths:
            guest_path = f"{repo}/{self._safe_relative(relative)}"
            try:
                probe = self._driver.exec(["test", "-e", guest_path])
            except CommandFailure as error:
                raise UiVmError(f"cannot probe evidence at {relative}: {error}") from error
            if probe.returncode == 1:
                self._log(f"no evidence at {relative}; skipped")
                continue
            if not probe.succeeded:
                raise UiVmError(
                    f"evidence probe for {relative} failed with exit code {probe.returncode}: "
                    f"{probe.stderr_text.strip()}"
                )
            omitted = self._driver.copy_out(guest_path, root / relative, root=root) or ()
            if omitted:
                self._log(
                    f"omitted unsafe or invalid artifact files from {relative}: "
                    + ", ".join(redact_text(name) for name in omitted)
                )
            self._log(f"collected {relative}")

    @staticmethod
    def _safe_relative(relative: str) -> PurePosixPath:
        path = PurePosixPath(relative)
        if path.is_absolute() or ".." in path.parts:
            raise UiVmError(f"path must stay under the guest workspace: {relative}")
        return path

    def _suite_workdir(self, repo: str, suite: Suite) -> str:
        """Resolve one suite's repository-relative working directory."""
        return str(PurePosixPath(repo) / self._safe_relative(suite.cwd))

    def _write_log(self, root: Path) -> None:
        try:
            self._write_evidence(root / "run.log", ("\n".join(self._lines) + "\n").encode("utf-8"))
        except OSError as error:
            raise UiVmError(f"could not publish the run log: {error}") from error

    def _log(self, message: str) -> None:
        safe = redact_text(message)
        self._lines.append(safe)
        self._logger(safe)
