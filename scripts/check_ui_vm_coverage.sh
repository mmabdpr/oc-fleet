#!/usr/bin/env bash
# Enforce 100% statement and branch coverage for the isolated UI-test VM runner.
#
# The host Python installation does not include the coverage package. This
# script uses an existing interpreter when OC_FLEET_UI_VM_PYTHON names one
# that has coverage installed, and otherwise creates an isolated environment in
# artifacts/ui-vm-venv (or OC_FLEET_UI_VM_VENV) from the pinned requirements.
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$root"

python="${OC_FLEET_UI_VM_PYTHON:-}"
if [[ -z "$python" ]]; then
    venv="${OC_FLEET_UI_VM_VENV:-$root/artifacts/ui-vm-venv}"
    if [[ ! -x "$venv/bin/python" ]]; then
        python3 -m venv "$venv"
        "$venv/bin/python" -m pip install --quiet -r "$root/scripts/requirements-ui-vm-test.txt"
    fi
    python="$venv/bin/python"
fi

coverage_file="${COVERAGE_FILE:-$root/artifacts/ui-vm.coverage}"
mkdir -p "$(dirname "$coverage_file")"

COVERAGE_FILE="$coverage_file" "$python" -m coverage run --branch \
    --include='scripts/ui_vm/*.py,scripts/run_ui_tests_vm.py' \
    -m unittest scripts.test_ui_vm
COVERAGE_FILE="$coverage_file" "$python" -m coverage report --fail-under=100 --show-missing
