"""Orchestration for the disposable-VM real UI test run."""

from __future__ import annotations

import os
import time
from pathlib import Path, PurePosixPath
from typing import Callable

from .model import DriverUnavailableError, UiVmConfig, UiVmError
from .ports import VmDriver

# Host-only state never leaves the machine; dependencies are reinstalled inside
# the guest and evidence directories are copied back explicitly.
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

# The real UI suites' host guard requires this marker. It is set only for
# commands executed inside the disposable guest, never for the runner's host
# process.
GUEST_UI_ENV = {"OC_FLEET_UI_ISOLATION": "vm"}

BASELINES_RELATIVE_PATH = "plugin/test/e2e/visual/baselines"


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

        repo = f"{self._guest_root}/{self._run_id_factory()}/repo"
        copied = False
        exit_code = 0
        error: BaseException | None = None
        destroy_error: Exception | None = None
        collect_error: Exception | None = None
        try:
            config.artifacts.mkdir(parents=True, exist_ok=True)
            self._driver.provision()
            self._log(f"provisioned disposable guest at {repo}")
            self._driver.start()
            self._driver.wait_until_ready()
            self._driver.copy_in(config.workspace, repo, excludes=COPY_EXCLUDES)
            copied = True
            for suite in (*config.setup_suites, *config.test_suites):
                result = self._driver.exec(suite.argv, cwd=f"{repo}/plugin", env=GUEST_UI_ENV)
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

    def _collect_artifacts(self, config: UiVmConfig, repo: str) -> None:
        for relative in config.artifact_paths:
            guest_path = f"{repo}/{self._safe_relative(relative)}"
            probe = self._driver.exec(["test", "-e", guest_path])
            if not probe.succeeded:
                self._log(f"no evidence at {relative}; skipped")
                continue
            self._driver.copy_out(guest_path, config.artifacts / relative)
            self._log(f"collected {relative}")

    @staticmethod
    def _safe_relative(relative: str) -> PurePosixPath:
        path = PurePosixPath(relative)
        if path.is_absolute() or ".." in path.parts:
            raise UiVmError(f"artifact path must stay under the guest workspace: {relative}")
        return path

    def _write_log(self, config: UiVmConfig) -> None:
        try:
            config.artifacts.mkdir(parents=True, exist_ok=True)
            (config.artifacts / "run.log").write_text("\n".join(self._lines) + "\n", encoding="utf-8")
        except OSError as error:
            self._log(f"could not write run.log: {error}")

    def _log(self, message: str) -> None:
        self._lines.append(message)
        self._logger(message)
