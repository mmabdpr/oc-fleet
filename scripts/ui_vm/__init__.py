"""Disposable-VM runner for the real UI test suites.

See ``docs/TESTING.md`` for the supported local and CI workflows. The runner
never launches a host browser, terminal TUI, or Desktop application; it only
drives a disposable Parallels or QEMU guest through the owned driver ports.
"""

from .model import DriverStatus, DriverUnavailableError, Suite, UiVmConfig, UiVmError
from .ports import CommandRunner, ProcessHandle, ProcessRunner, VmDriver, VmDriverFactory
from .runner import GUEST_UI_ENV, UiVmRunner

__all__ = [
    "CommandRunner",
    "DriverStatus",
    "DriverUnavailableError",
    "GUEST_UI_ENV",
    "ProcessHandle",
    "ProcessRunner",
    "Suite",
    "UiVmConfig",
    "UiVmError",
    "UiVmRunner",
    "VmDriver",
    "VmDriverFactory",
]
