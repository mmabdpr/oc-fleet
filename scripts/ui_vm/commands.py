"""Host command adapter for the isolated UI-test VM runner."""

from __future__ import annotations

import subprocess
from typing import Mapping, Sequence

from .model import CommandFailure, CommandResult, DriverUnavailableError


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
            ) from error
        return CommandResult(
            tuple(command),
            completed.returncode,
            completed.stdout or b"",
            completed.stderr or b"",
        )


def _as_bytes(value: bytes | str | None) -> bytes:
    if value is None:
        return b""
    if isinstance(value, bytes):
        return value
    return value.encode("utf-8", errors="replace")
