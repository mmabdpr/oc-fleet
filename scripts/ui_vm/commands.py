"""Host command and process adapters for the isolated UI-test VM runner."""

from __future__ import annotations

import subprocess
from pathlib import Path
from typing import Mapping, Sequence

from .model import CommandFailure, CommandResult, DriverUnavailableError
from .ports import ProcessHandle, ProcessRunner


class SubprocessCommandRunner:
    """``CommandRunner`` adapter over ``subprocess.run`` without a shell."""

    def run(
        self,
        argv: Sequence[str],
        *,
        stdin: bytes | None = None,
        timeout: float | None = None,
        env: Mapping[str, str] | None = None,
    ) -> CommandResult:
        command = list(argv)
        try:
            completed = subprocess.run(
                command,
                input=stdin,
                stdout=subprocess.PIPE,
                stderr=subprocess.PIPE,
                timeout=timeout,
                env=None if env is None else dict(env),
                check=False,
            )
        except FileNotFoundError as error:
            raise DriverUnavailableError(
                f"required host command not found: {command[0]}; install it or select another VM driver"
            ) from error
        except subprocess.TimeoutExpired as error:
            raise CommandFailure(
                f"host command {command[0]} timed out after {timeout} seconds",
                CommandResult(
                    tuple(command),
                    124,
                    _as_bytes(error.stdout),
                    _as_bytes(error.stderr),
                ),
                timed_out=True,
            ) from error
        return CommandResult(
            tuple(command),
            completed.returncode,
            completed.stdout or b"",
            completed.stderr or b"",
        )


class SubprocessProcessHandle:
    """``ProcessHandle`` wrapper around exactly one ``subprocess.Popen`` child."""

    def __init__(self, process: subprocess.Popen[bytes]) -> None:
        self._process = process

    @property
    def pid(self) -> int:
        return self._process.pid

    def poll(self) -> int | None:
        return self._process.poll()

    def terminate(self) -> None:
        self._process.terminate()

    def kill(self) -> None:
        self._process.kill()

    def wait(self, timeout: float | None = None) -> int | None:
        try:
            return self._process.wait(timeout=timeout)
        except subprocess.TimeoutExpired:
            return None


class SubprocessProcessRunner:
    """``ProcessRunner`` adapter that starts a child in the foreground.

    The child is never daemonized, so teardown can wait for this exact process
    object instead of rediscovering a numeric PID. Standard output and standard
    error are redirected to ``log_path`` when given so a boot failure is still
    diagnosable after the guest is destroyed.
    """

    def start(
        self,
        argv: Sequence[str],
        *,
        log_path: Path | None = None,
        env: Mapping[str, str] | None = None,
    ) -> ProcessHandle:
        command = list(argv)
        try:
            if log_path is None:
                process = subprocess.Popen(
                    command,
                    stdin=subprocess.DEVNULL,
                    stdout=subprocess.DEVNULL,
                    stderr=subprocess.DEVNULL,
                    env=None if env is None else dict(env),
                )
            else:
                with open(log_path, "ab") as log:
                    process = subprocess.Popen(
                        command,
                        stdin=subprocess.DEVNULL,
                        stdout=log,
                        stderr=subprocess.STDOUT,
                        env=None if env is None else dict(env),
                    )
        except FileNotFoundError as error:
            raise DriverUnavailableError(
                f"required host command not found: {command[0]}; install it or select another VM driver"
            ) from error
        return SubprocessProcessHandle(process)


def _as_bytes(value: bytes | str | None) -> bytes:
    if value is None:
        return b""
    if isinstance(value, bytes):
        return value
    return value.encode("utf-8", errors="replace")
