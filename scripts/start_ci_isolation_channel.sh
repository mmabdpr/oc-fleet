#!/usr/bin/env bash
# Start the root-owned isolation channel used by the real UI suites in CI.
#
# A GitHub-hosted runner is disposable, but caller-written environment
# variables and proof files are not proof of that. The guarded suites instead
# require a live Unix-socket channel owned by root in a directory the non-root
# test user cannot write. This script starts that channel with the run id and
# workspace from the CI environment and waits until it is ready.
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
run="${OC_FLEET_UI_ISOLATION_RUN:-${GITHUB_RUN_ID:-}}"
repo="${GITHUB_WORKSPACE:-$root}"
socket="/var/run/oc-fleet-ui-isolation/attest.sock"
ready="/var/run/oc-fleet-ui-isolation/ready"
log="/tmp/oc-fleet-ui-isolation-agent.log"

if [[ -z "$run" ]]; then
    echo "OC_FLEET_UI_ISOLATION_RUN or GITHUB_RUN_ID must name this isolated run" >&2
    exit 1
fi

node_bin="$(command -v node)"
if [[ -z "$node_bin" ]]; then
    echo "node must be on PATH to start the isolation agent" >&2
    exit 1
fi

sudo mkdir -p "$(dirname "$socket")"
sudo chmod 0755 "$(dirname "$socket")"
sudo rm -f "$socket" "$ready"
sudo nohup "$node_bin" --experimental-strip-types \
    "$root/plugin/test/e2e/harness/isolation-agent.ts" \
    --socket "$socket" \
    --run "$run" \
    --repo "$repo" \
    --ready "$ready" \
    >"$log" 2>&1 &

for _ in $(seq 1 30); do
    if [[ -S "$socket" && -f "$ready" ]]; then
        if [[ -n "${GITHUB_ENV:-}" ]]; then
            echo "OC_FLEET_UI_ISOLATION_CHANNEL=$socket" >>"$GITHUB_ENV"
        fi
        echo "root-owned isolation channel ready for run $run"
        exit 0
    fi
    sleep 1
done

echo "the root-owned isolation channel did not become ready" >&2
sudo cat "$log" >&2 || true
exit 1
