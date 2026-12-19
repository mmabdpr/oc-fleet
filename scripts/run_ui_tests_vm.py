#!/usr/bin/env python3
"""Run the real UI suites inside a disposable Parallels or QEMU guest.

The host process only drives VM CLI commands through the runner's owned ports;
the real TUI, Desktop GUI, visual-regression, and click-through suites execute
inside the guest with ``OC_FLEET_UI_ISOLATION=vm`` set by the runner.
"""

from __future__ import annotations

import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))

from ui_vm.cli import main  # noqa: E402

if __name__ == "__main__":
    raise SystemExit(main())
