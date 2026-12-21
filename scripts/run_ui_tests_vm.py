#!/usr/bin/env python3
"""Run the real UI suites inside the locally selected assigned Parallels VM.

The host process reads the gitignored target policy, records durable audit
intent/outcome records, and only drives allowlisted operations on that one
selected VM. The real TUI, Desktop GUI, visual-regression, and click-through
suites execute inside the guest with ``OC_FLEET_UI_ISOLATION=vm`` set by the
runner.
"""

from __future__ import annotations

import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))

from ui_vm.cli import main  # noqa: E402

if __name__ == "__main__":
    raise SystemExit(main())
