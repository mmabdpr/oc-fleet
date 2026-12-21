"""Command-line composition root for the selected-VM isolated test runner."""

from __future__ import annotations

import argparse
import os
import sys
from pathlib import Path
from typing import Callable, Mapping, Sequence

from .audit import JsonlAuditLog, run_audit_path
from .commands import SubprocessCommandRunner
from .guard import ParallelsGuard
from .lock import VmRunLock
from .model import Suite, UiVmConfig, UiVmError
from .parallels import ParallelsDriver, ParallelsPrlctlExecutor, ParallelsQuery
from .policy import (
    PolicyFileReader,
    VmTargetPolicy,
    main_checkout_root,
    resolve_policy_path,
)
from .ports import (
    AuditSink,
    CommandRunner,
    RunLock,
    TargetPolicyReader,
    VmDriver,
    VmGuardStatus,
    VmQueryPort,
)
from .runner import UiVmRunner, default_run_id

REPO_ROOT = Path(__file__).resolve().parents[2]
DEFAULT_ARTIFACTS = REPO_ROOT / "artifacts" / "ui-vm"
DEFAULT_READY_TIMEOUT_SECONDS = 300.0
DEFAULT_DRIVER = "parallels"
DRIVER_UNSUPPORTED_MESSAGE = (
    "only the selected assigned Parallels VM may be used; base VM/image settings "
    "and QEMU driver settings are rejected"
)
ARTIFACT_PATHS = ("artifacts/e2e", "plugin/coverage", "plugin/test/e2e/visual/artifacts")
BOARD_ARTIFACT_PATHS = ("artifacts/board-prototype",)
BOARD_SUITES = (
    Suite(
        "board launch check",
        (
            "bash",
            "apps/board-prototype/scripts/launch-check.sh",
            "--evidence-dir",
            "artifacts/board-prototype/evidence",
        ),
        cwd=".",
    ),
    Suite(
        "board measurement",
        (
            "env",
            "BOARD_PROTOTYPE_ARTIFACTS=artifacts/board-prototype/publish",
            "bash",
            "apps/board-prototype/scripts/measure.sh",
            "artifacts/board-prototype/measurements.json",
        ),
        cwd=".",
    ),
    Suite(
        "board packaged smoke",
        (
            "bash",
            "apps/board-prototype/scripts/package.sh",
            "--rids",
            "host",
            "--smoke",
            "--output-dir",
            "artifacts/board-prototype/package",
        ),
        cwd=".",
    ),
)
MIN_REVIEW_NOTE_LENGTH = 12


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(
        prog="run_ui_tests_vm.py",
        description=(
            "Run the real TUI, Desktop GUI, native board app, visual-regression, and click-through UI "
            "suites inside the selected assigned Parallels VM. Host UI processes are never launched."
        ),
    )
    parser.add_argument(
        "--driver",
        choices=("auto", "parallels", "qemu"),
        default=None,
        help="accepted only as parallels or omitted; other selections are rejected",
    )
    parser.add_argument(
        "--base",
        default=None,
        help="rejected legacy base VM/image option; the selected assigned VM comes from local policy",
    )
    parser.add_argument("--workspace", type=Path, default=None, help="worktree copied into the guest")
    parser.add_argument(
        "--artifacts",
        type=Path,
        default=DEFAULT_ARTIFACTS,
        help="host evidence root; each run writes into a fresh <root>/<run-id> directory",
    )
    parser.add_argument(
        "--suite",
        choices=("e2e", "visual", "coverage", "all", "board"),
        default="e2e",
        help="real UI suite to run in the guest (default: e2e; board runs the native board app checks)",
    )
    parser.add_argument("--update-baselines", action="store_true", help="run the reviewed visual baseline update")
    parser.add_argument("--review-note", default="", help="review note required with --update-baselines")
    parser.add_argument(
        "--keep",
        action="store_true",
        help="keep the selected VM running after the run instead of restoring its initial power state",
    )
    parser.add_argument(
        "--check",
        action="store_true",
        help="report selected-VM availability without hardening or changing power state",
    )
    parser.add_argument("--skip-setup", action="store_true", help="skip npm ci inside the guest")
    parser.add_argument("--ready-timeout", type=float, default=DEFAULT_READY_TIMEOUT_SECONDS)
    parser.add_argument(
        "--vm-user",
        default=None,
        help="Parallels guest user (default: the current host user via --current-user)",
    )
    parser.add_argument("--ssh-user", default="ocfleet", help="rejected legacy QEMU option")
    parser.add_argument("--ssh-key", type=Path, default=None, help="rejected legacy QEMU option")
    parser.add_argument("--qemu-binary", default=None, help="rejected legacy QEMU option")
    parser.add_argument("--qemu-img", default="qemu-img", help="rejected legacy QEMU option")
    parser.add_argument("--qemu-machine", default=None, help="rejected legacy QEMU option")
    parser.add_argument("--qemu-cpu", default=None, help="rejected legacy QEMU option")
    parser.add_argument("--qemu-firmware", type=Path, default=None, help="rejected legacy QEMU option")
    parser.add_argument("--memory-mb", type=int, default=4096, help="rejected legacy QEMU option")
    parser.add_argument("--cpus", type=int, default=4, help="rejected legacy QEMU option")
    return parser


def validate_configuration(args: argparse.Namespace, environment: Mapping[str, str]) -> None:
    """Reject base/QEMU/fallback settings before any policy, audit, or VM work."""
    selected_driver = args.driver if args.driver is not None else environment.get("OC_FLEET_VM_DRIVER", "")
    selected_driver = selected_driver.strip()
    if selected_driver and selected_driver != DEFAULT_DRIVER:
        raise UiVmError(
            f"VM driver selection {selected_driver!r} is not allowed; "
            f"only {DEFAULT_DRIVER!r} may be selected by local policy"
        )
    if args.base is not None or environment.get("OC_FLEET_VM_BASE", "").strip():
        raise UiVmError(DRIVER_UNSUPPORTED_MESSAGE)
    qemu_override = (
        args.ssh_key is not None
        or args.ssh_user != "ocfleet"
        or args.qemu_binary is not None
        or args.qemu_img != "qemu-img"
        or args.qemu_machine is not None
        or args.qemu_cpu is not None
        or args.qemu_firmware is not None
        or args.memory_mb != 4096
        or args.cpus != 4
    )
    if qemu_override:
        raise UiVmError(DRIVER_UNSUPPORTED_MESSAGE)


def build_config(args: argparse.Namespace, *, repo_root: Path = REPO_ROOT) -> UiVmConfig:
    """Translate parsed arguments into the runner's request."""
    note = args.review_note.strip()
    if args.update_baselines and args.suite == "board":
        raise UiVmError(
            "--update-baselines applies to visual baselines and cannot be combined with --suite board"
        )
    if args.update_baselines and len(note) < MIN_REVIEW_NOTE_LENGTH:
        raise UiVmError(
            f"--update-baselines requires --review-note with at least {MIN_REVIEW_NOTE_LENGTH} characters"
        )
    if args.update_baselines:
        test_suites = (
            Suite(
                "reviewed visual baseline update",
                ("npm", "run", "test:visual:update", "--", "--review-note", note),
            ),
        )
    elif args.suite == "board":
        test_suites = BOARD_SUITES
    elif args.suite == "visual":
        test_suites = (Suite("visual regression", ("npm", "run", "test:visual")),)
    elif args.suite == "coverage":
        test_suites = (Suite("full coverage", ("npm", "run", "test:coverage")),)
    elif args.suite == "all":
        test_suites = (
            Suite("end-to-end real UI", ("npm", "run", "test:e2e")),
            Suite("full coverage", ("npm", "run", "test:coverage")),
        )
    else:
        test_suites = (Suite("end-to-end real UI", ("npm", "run", "test:e2e")),)
    setup_suites = ()
    artifact_paths = ARTIFACT_PATHS
    if args.suite == "board":
        artifact_paths = BOARD_ARTIFACT_PATHS
    elif not args.skip_setup:
        setup_suites = (Suite("install dependencies", ("npm", "ci")),)
    return UiVmConfig(
        workspace=args.workspace.resolve() if args.workspace else repo_root,
        artifacts=args.artifacts,
        setup_suites=setup_suites,
        test_suites=test_suites,
        artifact_paths=artifact_paths,
        keep=args.keep,
        update_baselines=args.update_baselines,
    )


def main(
    argv: Sequence[str] | None = None,
    *,
    env: Mapping[str, str] | None = None,
    command_runner: CommandRunner | None = None,
    driver_factory: Callable[[], VmDriver] | None = None,
    policy_reader: TargetPolicyReader | None = None,
    query_port: VmQueryPort | None = None,
    audit_sink: AuditSink | None = None,
    run_lock: RunLock | None = None,
    run_id_factory: Callable[[], str] = default_run_id,
    logger: Callable[[str], None] = print,
    error: Callable[[str], None] | None = None,
    repo_root: Path = REPO_ROOT,
) -> int:
    """Entry point with injected policy, audit, lock, command, and driver ports."""
    args = build_parser().parse_args(argv)
    environment = dict(os.environ if env is None else env)
    commands = command_runner if command_runner is not None else SubprocessCommandRunner()
    error_log = error if error is not None else (lambda message: print(message, file=sys.stderr))
    try:
        validate_configuration(args, environment)
        main_root = main_checkout_root(Path(repo_root))
        policy_path = resolve_policy_path(main_root, environment)
        reader = policy_reader if policy_reader is not None else PolicyFileReader(policy_path)
        lock = run_lock if run_lock is not None else VmRunLock(main_root / ".fleet" / "locks")
        # Hold one checkout-wide lock from before policy binding through
        # teardown. Selection changes cannot let a second runner lock and
        # dispatch a different VM while the first run still owns VM state.
        lock.acquire()
        try:
            policy = reader.load()
            run_id = run_id_factory()
            audit_root = main_root / ".fleet" / "logs" / "ui-vm"
            audit = audit_sink if audit_sink is not None else JsonlAuditLog(
                run_audit_path(audit_root, run_id)
            )
            audit.prepare()
            if not args.check:
                config = build_config(args, repo_root=repo_root)
            guard_status: VmGuardStatus | None = None
            if driver_factory is not None:
                if query_port is None:
                    raise UiVmError(
                        "a driver factory requires a separately injected read-only query port"
                    )
                driver = driver_factory()
                query = query_port
            else:
                executor = ParallelsPrlctlExecutor(commands, vm_user=args.vm_user)
                guard = ParallelsGuard(
                    reader,
                    executor,
                    audit,
                    run_id,
                    policy=policy,
                )
                guard_status = guard
                driver = ParallelsDriver(
                    executor,
                    reader,
                    audit,
                    policy=policy,
                    run_id=run_id,
                    ready_timeout_seconds=args.ready_timeout,
                    guard=guard,
                )
                query = query_port if query_port is not None else ParallelsQuery(guard)
            if args.check:
                observation = query.inspect()
                availability = "available" if observation.available else "unavailable"
                logger(f"{observation.driver}: {availability}: {observation.detail}")
                return 0 if observation.available else 2
            runner = UiVmRunner(
                driver,
                query,
                run_id_factory=lambda: run_id,
                logger=logger,
                guard_status=guard_status,
            )
            return runner.run(config)
        finally:
            lock.release()
    except UiVmError as caught:
        error_log(f"ui-vm: {caught}")
        return 2
