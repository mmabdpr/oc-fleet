"""Orchestration for the disposable-VM real UI test run."""

from __future__ import annotations

import json
import os
import re
import tempfile
import time
from pathlib import Path, PurePosixPath
from typing import Callable

from .model import CommandFailure, DriverUnavailableError, Suite, UiVmConfig, UiVmError
from .ports import VmDriver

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
# be inspected after the guest is destroyed. The proof path and run id are
# added per run below, and the guest-side guard verifies the attestation file.
GUEST_UI_ENV = {
    "OC_FLEET_UI_ISOLATION": "vm",
    "OC_FLEET_E2E_KEEP_ARTIFACTS": "1",
}

BASELINES_RELATIVE_PATH = "plugin/test/e2e/visual/baselines"


def guest_ui_env(guest_root: str, run_id: str) -> dict[str, str]:
    """Environment for every suite command executed inside the guest."""
    return {
        **GUEST_UI_ENV,
        "OC_FLEET_UI_ISOLATION_PROOF": f"{guest_root}/{run_id}/isolation/proof.json",
        "OC_FLEET_UI_ISOLATION_RUN": run_id,
    }


def default_run_id() -> str:
    return f"run-{os.getpid()}-{int(time.time())}"


class UiVmRunner:
    """Provision, copy, run, collect, and tear down one isolated UI run."""

    def __init__(
        self,
        driver: VmDriver,
        *,
        guest_root: str = "/tmp/oc-fleet-ui",
        run_id_factory: Callable[[], str] = default_run_id,
        logger: Callable[[str], None] = print,
    ) -> None:
        self._driver = driver
        self._guest_root = guest_root.rstrip("/")
        self._run_id_factory = run_id_factory
        self._logger = logger
        self._lines: list[str] = []

    def run(self, config: UiVmConfig) -> int:
        status = self._driver.check()
        if not status.available:
            raise DriverUnavailableError(f"{status.driver} is unavailable: {status.detail}")
        self._log(f"using {status.detail}")

        run_id = self._run_id_factory()
        repo = f"{self._guest_root}/{run_id}/repo"
        copied = False
        exit_code = 0
        error: BaseException | None = None
        destroy_error: Exception | None = None
        collect_error: Exception | None = None
        try:
            self._artifact_root(config)
            self._driver.provision()
            self._log(f"provisioned disposable guest at {repo}")
            self._driver.start()
            self._driver.wait_until_ready()
            self._driver.copy_in(config.workspace, repo, excludes=COPY_EXCLUDES)
            copied = True
            self._attest_isolation(run_id)
            for index, suite in enumerate((*config.setup_suites, *config.test_suites)):
                self._log(f"running {suite.name}: {' '.join(suite.argv)}")
                try:
                    result = self._driver.exec(
                        suite.argv, cwd=f"{repo}/plugin", env=guest_ui_env(self._guest_root, run_id)
                    )
                except CommandFailure as failure:
                    self._record_command(config, index, suite, failure.result)
                    raise
                self._record_command(config, index, suite, result)
                self._log(f"{suite.name}: exit {result.returncode}")
                if not result.succeeded:
                    exit_code = result.returncode or 1
                    break
            if config.update_baselines and exit_code == 0:
                self._driver.copy_out(
                    f"{repo}/{BASELINES_RELATIVE_PATH}",
                    config.workspace / BASELINES_RELATIVE_PATH,
                )
                self._log("copied reviewed visual baselines back to the worktree")
        except BaseException as caught:
            error = caught
        finally:
            if copied:
                try:
                    self._collect_artifacts(config, repo)
                except Exception as caught:
                    collect_error = caught
                    self._log(f"artifact collection failed: {caught}")
            if not config.keep:
                try:
                    self._driver.destroy()
                    self._log("destroyed disposable guest")
                except Exception as caught:
                    destroy_error = caught
                    self._log(f"teardown failed: {caught}")
            self._write_log(config)

        if error is not None:
            if destroy_error is not None:
                raise UiVmError(f"{error}; teardown also failed: {destroy_error}") from error
            raise error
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
        return exit_code

    def _attest_isolation(self, run_id: str) -> None:
        """Copy the run-scoped attestation file into the guest before suites."""
        proof = {"marker": "vm", "run": run_id, "repo": f"{self._guest_root}/{run_id}/repo"}
        with tempfile.TemporaryDirectory(prefix="oc-fleet-ui-attest-") as directory:
            (Path(directory) / "proof.json").write_text(json.dumps(proof), encoding="utf-8")
            self._driver.copy_in(Path(directory), f"{self._guest_root}/{run_id}/isolation")
        self._log("attested guest isolation for this run")

    def _artifact_root(self, config: UiVmConfig) -> Path:
        """Canonicalize the evidence root and create it without following aliases."""
        root = Path(os.path.realpath(config.artifacts))
        root.mkdir(parents=True, exist_ok=True)
        return root

    def _evidence_directory(self, root: Path, name: str) -> Path:
        """Create one evidence subdirectory, refusing a pre-existing symlink."""
        directory = root / name
        if directory.is_symlink():
            raise OSError(f"refusing to write evidence through a symlink: {directory}")
        directory.mkdir(exist_ok=True)
        return directory

    def _write_evidence(self, path: Path, payload: bytes) -> None:
        """Write one evidence file without following a pre-existing symlink."""
        flags = os.O_WRONLY | os.O_CREAT | os.O_TRUNC | getattr(os, "O_NOFOLLOW", 0)
        descriptor = os.open(path, flags, 0o600)
        with os.fdopen(descriptor, "wb") as handle:
            handle.write(payload)

    def _record_command(self, config: UiVmConfig, index: int, suite: Suite, result) -> None:
        """Persist one command's output before teardown can hide diagnostics."""
        try:
            command_dir = self._evidence_directory(self._artifact_root(config), "commands")
            slug = re.sub(r"[^a-z0-9]+", "-", suite.name.lower()).strip("-") or "command"
            prefix = command_dir / f"{index:02d}-{slug}"
            self._write_evidence(Path(f"{prefix}.stdout.txt"), result.stdout)
            self._write_evidence(Path(f"{prefix}.stderr.txt"), result.stderr)
        except OSError as error:
            self._log(f"could not write command evidence for {suite.name}: {error}")

    def _collect_artifacts(self, config: UiVmConfig, repo: str) -> None:
        root = self._artifact_root(config)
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
            self._driver.copy_out(guest_path, root / relative)
            self._log(f"collected {relative}")

    @staticmethod
    def _safe_relative(relative: str) -> PurePosixPath:
        path = PurePosixPath(relative)
        if path.is_absolute() or ".." in path.parts:
            raise UiVmError(f"artifact path must stay under the guest workspace: {relative}")
        return path

    def _write_log(self, config: UiVmConfig) -> None:
        try:
            root = self._artifact_root(config)
            self._write_evidence(root / "run.log", ("\n".join(self._lines) + "\n").encode("utf-8"))
        except OSError as error:
            self._log(f"could not write run.log: {error}")

    def _log(self, message: str) -> None:
        self._lines.append(message)
        self._logger(message)
