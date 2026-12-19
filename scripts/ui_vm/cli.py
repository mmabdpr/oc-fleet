"""Command-line composition root for the isolated UI-test VM runner."""

from __future__ import annotations

import argparse
import os
import platform
import sys
from pathlib import Path
from typing import Callable, Mapping, Sequence

from .commands import SubprocessCommandRunner, SubprocessProcessRunner
from .model import DriverStatus, DriverUnavailableError, Suite, UiVmConfig, UiVmError
from .parallels import ParallelsDriver
from .qemu import QemuDriver
from .runner import UiVmRunner, default_run_id
from .ports import CommandRunner, ProcessRunner, VmDriver

REPO_ROOT = Path(__file__).resolve().parents[2]
DEFAULT_ARTIFACTS = REPO_ROOT / "artifacts" / "ui-vm"
DEFAULT_READY_TIMEOUT_SECONDS = 300.0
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
            "suites inside a disposable Parallels or QEMU guest. Host UI processes are never launched."
        ),
    )
    parser.add_argument(
        "--driver",
        choices=("auto", "parallels", "qemu"),
        default=None,
        help="VM driver (default: OC_FLEET_VM_DRIVER or auto)",
    )
    parser.add_argument(
        "--base",
        default=None,
        help="Parallels base VM name or QEMU base qcow2 image (default: OC_FLEET_VM_BASE)",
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
    parser.add_argument("--keep", action="store_true", help="keep the disposable guest for inspection")
    parser.add_argument("--check", action="store_true", help="report driver/base availability without provisioning")
    parser.add_argument("--skip-setup", action="store_true", help="skip npm ci inside the guest")
    parser.add_argument("--ready-timeout", type=float, default=DEFAULT_READY_TIMEOUT_SECONDS)
    parser.add_argument(
        "--vm-user",
        default=None,
        help="Parallels guest user (default: the current host user via --current-user)",
    )
    parser.add_argument("--ssh-user", default="ocfleet", help="QEMU guest user (default: ocfleet)")
    parser.add_argument("--ssh-key", type=Path, default=None, help="QEMU SSH private key")
    parser.add_argument("--qemu-binary", default=None, help="qemu-system binary (default: host architecture)")
    parser.add_argument("--qemu-img", default="qemu-img")
    parser.add_argument(
        "--qemu-machine",
        default=None,
        help="QEMU machine type; only this structured setting is forwarded "
        "(for example virt,accel=hvf)",
    )
    parser.add_argument(
        "--qemu-cpu",
        default=None,
        help="QEMU CPU model; only this structured setting is forwarded (for example host)",
    )
    parser.add_argument(
        "--qemu-firmware",
        type=Path,
        default=None,
        help="QEMU firmware file passed as -bios for the base image",
    )
    parser.add_argument("--memory-mb", type=int, default=4096)
    parser.add_argument("--cpus", type=int, default=4)
    return parser


def default_qemu_binary(machine: str | None = None) -> str:
    current = platform.machine() if machine is None else machine
    return "qemu-system-aarch64" if current in ("arm64", "aarch64") else "qemu-system-x86_64"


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


def build_drivers(
    args: argparse.Namespace,
    env: Mapping[str, str],
    commands: CommandRunner,
    processes: ProcessRunner,
    run_id: str,
) -> list[VmDriver]:
    """Compose the driver candidates for the selection at the entry point."""
    selection = args.driver or env.get("OC_FLEET_VM_DRIVER") or "auto"
    if selection not in ("auto", "parallels", "qemu"):
        raise UiVmError(f"unknown VM driver '{selection}'; use auto, parallels, or qemu")
    base = args.base or env.get("OC_FLEET_VM_BASE")
    if not base:
        raise UiVmError("no base VM or image configured; pass --base or set OC_FLEET_VM_BASE")
    drivers: list[VmDriver] = []
    if selection in ("auto", "parallels"):
        drivers.append(
            ParallelsDriver(
                commands,
                base_vm=base,
                vm_name=f"oc-fleet-ui-{run_id}",
                vm_user=args.vm_user,
                ready_timeout_seconds=args.ready_timeout,
            )
        )
    if selection in ("auto", "qemu") and (selection == "qemu" or args.ssh_key is not None):
        if args.ssh_key is None:
            raise UiVmError("--ssh-key is required for the QEMU driver")
        overlay_root = args.artifacts / "qemu"
        drivers.append(
            QemuDriver(
                commands,
                processes,
                base_image=Path(base).expanduser().resolve(),
                overlay_path=overlay_root / f"{run_id}.qcow2",
                pid_path=overlay_root / f"{run_id}.pid",
                log_path=overlay_root / f"{run_id}-qemu.log",
                vm_name=f"oc-fleet-ui-{run_id}",
                qemu_binary=args.qemu_binary or default_qemu_binary(),
                qemu_img=args.qemu_img,
                ssh_user=args.ssh_user,
                ssh_key=args.ssh_key,
                memory_mb=args.memory_mb,
                cpus=args.cpus,
                machine=args.qemu_machine,
                cpu=args.qemu_cpu,
                firmware=args.qemu_firmware,
                ready_timeout_seconds=args.ready_timeout,
            )
        )
    return drivers


def select_driver(drivers: Sequence[VmDriver], logger: Callable[[str], None], error: Callable[[str], None]) -> VmDriver:
    details: list[str] = []
    for driver in drivers:
        status = driver.check()
        if status.available:
            logger(f"using {status.detail}")
            return driver
        details.append(status.detail)
        error(f"{status.driver} unavailable: {status.detail}")
    raise DriverUnavailableError("no usable VM driver: " + "; ".join(details))


def main(
    argv: Sequence[str] | None = None,
    *,
    env: Mapping[str, str] | None = None,
    command_runner: CommandRunner | None = None,
    process_runner: ProcessRunner | None = None,
    driver_factory: Callable[[], VmDriver] | None = None,
    logger: Callable[[str], None] = print,
    error: Callable[[str], None] | None = None,
    repo_root: Path = REPO_ROOT,
) -> int:
    """Entry point with injected process and driver ports for tests."""
    args = build_parser().parse_args(argv)
    environment = dict(os.environ if env is None else env)
    commands = command_runner if command_runner is not None else SubprocessCommandRunner()
    processes = process_runner if process_runner is not None else SubprocessProcessRunner()
    error_log = error if error is not None else (lambda message: print(message, file=sys.stderr))
    run_id = default_run_id()
    try:
        candidates = [driver_factory()] if driver_factory is not None else build_drivers(
            args, environment, commands, processes, run_id
        )
        if args.check:
            statuses = [_status(driver) for driver in candidates]
            for status in statuses:
                logger(f"{status.driver}: {'available' if status.available else 'unavailable'}: {status.detail}")
            return 0 if any(status.available for status in statuses) else 2
        driver = select_driver(candidates, logger, error_log)
        config = build_config(args, repo_root=repo_root)
        runner = UiVmRunner(driver, run_id_factory=lambda: run_id, logger=logger)
        return runner.run(config)
    except UiVmError as caught:
        error_log(f"ui-vm: {caught}")
        return 2


def _status(driver: VmDriver) -> DriverStatus:
    return driver.check()
