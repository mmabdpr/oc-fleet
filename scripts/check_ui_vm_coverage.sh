#!/usr/bin/env bash
# Enforce 100% statement and branch coverage for the isolated UI-test VM runner.
#
# The measured source set is declared explicitly. Coverage only measures files
# that were imported, so a module that no test imports would silently drop out
# of the denominator; the declared set is checked against the report and a
# missing file fails the gate. The pinned coverage dependency is validated
# before an existing environment is reused, and a partially installed
# environment is repaired on the next run instead of being trusted.
set -euo pipefail

root="${UI_VM_COVERAGE_ROOT:-$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)}"
cd "$root"

expected_sources=(
    scripts/run_ui_tests_vm.py
    scripts/ui_vm/__init__.py
    scripts/ui_vm/archive.py
    scripts/ui_vm/cli.py
    scripts/ui_vm/commands.py
    scripts/ui_vm/guest.py
    scripts/ui_vm/model.py
    scripts/ui_vm/parallels.py
    scripts/ui_vm/ports.py
    scripts/ui_vm/qemu.py
    scripts/ui_vm/runner.py
)

for source in "${expected_sources[@]}"; do
    if [[ ! -f "$source" ]]; then
        echo "missing expected coverage source: $source" >&2
        exit 1
    fi
done

pinned_version="$(sed -n 's/^coverage==//p' "$root/scripts/requirements-ui-vm-test.txt")"
if [[ -z "$pinned_version" ]]; then
    echo "scripts/requirements-ui-vm-test.txt has no pinned coverage version" >&2
    exit 1
fi

python="${OC_FLEET_UI_VM_PYTHON:-}"
if [[ -z "$python" ]]; then
    venv="${OC_FLEET_UI_VM_VENV:-$root/artifacts/ui-vm-venv}"
    if [[ ! -x "$venv/bin/python" ]]; then
        python3 -m venv "$venv"
    fi
    if ! "$venv/bin/python" -c "import coverage, sys; sys.exit(0 if coverage.__version__ == sys.argv[1] else 1)" "$pinned_version"; then
        "$venv/bin/python" -m pip install --quiet --require-virtualenv -r "$root/scripts/requirements-ui-vm-test.txt"
    fi
    if ! "$venv/bin/python" -c "import coverage, sys; sys.exit(0 if coverage.__version__ == sys.argv[1] else 1)" "$pinned_version"; then
        echo "pinned coverage $pinned_version is not available after installation" >&2
        exit 1
    fi
    python="$venv/bin/python"
else
    if ! "$python" -c "import coverage, sys; sys.exit(0 if coverage.__version__ == sys.argv[1] else 1)" "$pinned_version"; then
        echo "the interpreter named by OC_FLEET_UI_VM_PYTHON does not provide pinned coverage $pinned_version" >&2
        exit 1
    fi
fi

coverage_file="${COVERAGE_FILE:-$root/artifacts/ui-vm.coverage}"
mkdir -p "$(dirname "$coverage_file")"

includes="$(IFS=,; echo "${expected_sources[*]}")"
COVERAGE_FILE="$coverage_file" "$python" -m coverage run --branch \
    --include="$includes" \
    -m unittest scripts.test_ui_vm

report="$(COVERAGE_FILE="$coverage_file" "$python" -m coverage report --show-missing --include="$includes")"
printf '%s\n' "$report"
COVERAGE_FILE="$coverage_file" "$python" -m coverage report --fail-under=100 --include="$includes" >/dev/null

for source in "${expected_sources[@]}"; do
    if ! grep -qE "^${source//./\\.}[[:space:]]" <<<"$report"; then
        echo "coverage report is missing expected source: $source" >&2
        exit 1
    fi
done
