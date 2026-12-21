"""Selected assigned-VM runner for the real UI test suites.

See ``docs/TESTING.md`` for the supported local and CI workflows. The runner
never launches a host browser, terminal TUI, or Desktop application; it only
drives the locally selected assigned Parallels VM through the owned driver
ports with fail-closed policy and durable audit logging.
"""

from .model import (
    DriverStatus,
    DriverUnavailableError,
    Suite,
    UiVmConfig,
    UiVmError,
    VmObservation,
)
from .ports import (
    CommandRunner,
    ProcessHandle,
    ProcessRunner,
    VmDriver,
    VmDriverFactory,
    VmQueryPort,
)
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
    "VmObservation",
    "VmQueryPort",
]
