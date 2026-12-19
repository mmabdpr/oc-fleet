"""Guest command construction shared by the VM driver adapters."""

from __future__ import annotations

import shlex
from typing import Mapping, Sequence


def guest_command(
    argv: Sequence[str],
    *,
    cwd: str | None = None,
    env: Mapping[str, str] | None = None,
) -> list[str]:
    """Wrap one guest command with its working directory and environment.

    Parallels forwards an argv vector and QEMU forwards a remote shell string;
    both drivers use this wrapper so the suite sees the same environment inside
    the guest regardless of driver.
    """
    command = list(argv)
    if cwd is None and not env:
        return command
    script = f"cd {shlex.quote(cwd)} && exec \"$@\"" if cwd is not None else 'exec "$@"'
    wrapped = ["sh", "-c", script, "oc-fleet-ui"]
    if env:
        wrapped.extend(["env", *[f"{key}={value}" for key, value in sorted(env.items())]])
    return wrapped + command


def guest_shell_command(
    argv: Sequence[str],
    *,
    cwd: str | None = None,
    env: Mapping[str, str] | None = None,
) -> str:
    """Render ``guest_command`` as one shell-quoted string for SSH."""
    return shlex.join(guest_command(argv, cwd=cwd, env=env))
