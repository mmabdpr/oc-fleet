#!/usr/bin/env bash
# Package, verify, or smoke-launch standalone board app releases.
# See docs/BOARD_APP.md for the full packaging and installation workflow.
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
exec python3 "$SCRIPT_DIR/package.py" "$@"
