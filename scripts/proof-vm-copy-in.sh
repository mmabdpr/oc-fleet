#!/usr/bin/env bash
# Proves the shipped VM entry point copies a large workspace through the real guest copy-in
# scripts and records copy-in audit entries without touching the main checkout or a real VM.
set -euo pipefail

ENTRY_SCRIPT="${1:-scripts/oc-fleet-vm.sh}"
if [[ ! -f "$ENTRY_SCRIPT" ]]; then
  printf 'proof: entry script not found: %s\n' "$ENTRY_SCRIPT" >&2
  exit 1
fi
ENTRY_SCRIPT="$(cd "$(dirname "$ENTRY_SCRIPT")" && pwd)/$(basename "$ENTRY_SCRIPT")"

temp_base="${TMPDIR:-/tmp}"
temp_base="${temp_base%/}"
PROOF_TMP="$(mktemp -d "$temp_base/oc-fleet-vm-copy-in.XXXXXX")"
cleanup() {
  rm -rf "$PROOF_TMP"
}
trap cleanup EXIT

root="$PROOF_TMP/root"
workspace="$PROOF_TMP/workspace"
guest_root="$PROOF_TMP/guest/root"
guest_tmp="$PROOF_TMP/guest/tmp"
artifacts="$PROOF_TMP/artifacts"
proof_home="$PROOF_TMP/home"
fake_bin="$PROOF_TMP/bin"
tart_home="$PROOF_TMP/tart"
command_log="$PROOF_TMP/tart-ui-commands.log"
run_output="$PROOF_TMP/run-output.txt"
proof_build="$PROOF_TMP/build"

mkdir -p "$root" "$workspace" "$guest_root" "$guest_tmp" "$artifacts" "$fake_bin" \
  "$proof_home/.local/share" "$proof_home/tmp" "$tart_home/vms/proof-clone" \
  "$proof_build" "$root/.fleet/vm-receipts"

git init -q --initial-branch=main "$root"
git -C "$root" config commit.gpgsign false

cat > "$root/.fleet/vm-targets.json" <<'JSON'
{"driver":"tart","selected":"proof-clone","selectedId":"ui-test-base","allowed":["proof-clone","proof-clone-two","proof-clone-three"]}
JSON

identity="02:00:00:00:00:01"
printf '{"macAddress":"%s"}\n' "$identity" > "$tart_home/vms/proof-clone/config.json"
printf 'clone=proof-clone\nbase=ui-test-base\nhome=%s\nstate=started\nidentity=%s\n' \
  "$tart_home" "$identity" > "$root/.fleet/vm-receipts/clone-proof-clone.receipt"

source_size=$((19 * 1024 * 1024))
dd if=/dev/zero of="$workspace/large.bin" bs=1048576 count=19 2>/dev/null
printf 'copy-in proof marker\n' > "$workspace/marker.txt"
if [[ "$(wc -c < "$workspace/large.bin" | tr -d '[:space:]')" -ne "$source_size" ]]; then
  printf 'proof: failed to create the deterministic large source file\n' >&2
  exit 1
fi
source_checksum="$(cksum < "$workspace/large.bin")"

cat > "$fake_bin/tart-ui" <<'FAKE'
#!/usr/bin/env bash
set -euo pipefail
printf '%s\n' "$*" >> "$OC_FLEET_PROOF_COMMAND_LOG"

if [[ "${1:-}" == "--help" ]]; then
  printf 'tart-ui proof double\n'
  exit 0
fi

if [[ "${1:-}" == "status" ]]; then
  printf 'Source Name State\n'
  printf 'local ui-test-base stopped\n'
  printf 'local proof-clone running\n'
  exit 0
fi

if [[ "${1:-}" != "exec" ]]; then
  printf 'fake tart-ui: unexpected command: %s\n' "$*" >&2
  exit 1
fi

shift
if [[ "${1:-}" == "-i" ]]; then
  shift
fi
if [[ $# -ne 4 ]]; then
  printf 'fake tart-ui: unexpected exec arguments\n' >&2
  exit 1
fi

clone="$1"
shell_name="$2"
shell_flag="$3"
command_line="$4"
if [[ "$clone" != "proof-clone" || "$shell_name" != "zsh" || "$shell_flag" != "-lc" ]]; then
  printf 'fake tart-ui: unexpected guest target: %s %s %s\n' "$clone" "$shell_name" "$shell_flag" >&2
  exit 1
fi

if [[ "$command_line" == *"oc-fleet-copy"* ]]; then
  translated="${command_line//\/tmp\/oc-fleet-copy-/${OC_FLEET_PROOF_STAGING_PREFIX}\/oc-fleet-copy-}"
  exec bash -c "$translated"
fi

case "$command_line" in
  *'test -e '*)
    exit 1
    ;;
  *'sudo -n'*'id -u'*)
    printf '0\n'
    exit 0
    ;;
  *'id -u'*)
    printf '1000\n'
    exit 0
    ;;
  *'command -v node'*)
    printf '/usr/bin/node\n'
    exit 0
    ;;
  *'--version'*)
    printf 'v26.4.0\n'
    exit 0
    ;;
esac

exit 0
FAKE
chmod +x "$fake_bin/tart-ui"

real_home="${HOME:-}"
nuget_packages="${NUGET_PACKAGES:-$real_home/.nuget/packages}"

if ! env \
  PATH="$fake_bin:$PATH" \
  GIT_DIR="$root/.git" \
  GIT_WORK_TREE="$root" \
  TART_HOME="$tart_home" \
  HOME="$proof_home" \
  TMPDIR="$proof_home/tmp" \
  XDG_DATA_HOME="$proof_home/.local/share" \
  NUGET_PACKAGES="$nuget_packages" \
  DOTNET_CLI_HOME="$proof_home" \
  DOTNET_CLI_TELEMETRY_OPTOUT=1 \
  DOTNET_NOLOGO=1 \
  MSBUILDDISABLENODEREUSE=1 \
  DOTNET_CLI_USE_MSBUILD_SERVER=0 \
  DOTNET_CLI_RUN_MSBUILD_OUTOFPROC=0 \
  UseArtifactsOutput=true \
  ArtifactsPath="$proof_build" \
  OC_FLEET_PROOF_STAGING_PREFIX="$guest_tmp" \
  OC_FLEET_PROOF_COMMAND_LOG="$command_log" \
  bash "$ENTRY_SCRIPT" run \
    --workspace "$workspace" \
    --suite e2e \
    --skip-setup \
    --artifacts "$artifacts" \
    --guest-root "$guest_root" > "$run_output" 2>&1; then
  printf 'proof: shipped VM runner failed\n' >&2
  cat "$run_output" >&2
  exit 1
fi

repo_dir="$(find "$guest_root" -mindepth 2 -maxdepth 2 -type d -name repo -print -quit)"
if [[ -z "$repo_dir" || ! -d "$repo_dir" ]]; then
  printf 'proof: the guest workspace was not extracted\n' >&2
  cat "$run_output" >&2
  exit 1
fi

extracted="$repo_dir/large.bin"
if [[ ! -f "$extracted" ]]; then
  printf 'proof: the large workspace file was not extracted\n' >&2
  exit 1
fi
extracted_size="$(wc -c < "$extracted" | tr -d '[:space:]')"
if [[ "$extracted_size" -ne "$source_size" ]]; then
  printf 'proof: extracted size %s does not match source size %s\n' "$extracted_size" "$source_size" >&2
  exit 1
fi
if ! cmp -s "$workspace/large.bin" "$extracted" \
  || ! cmp -s "$workspace/marker.txt" "$repo_dir/marker.txt" \
  || [[ "$(cksum < "$extracted")" != "$source_checksum" ]]; then
  printf 'proof: extracted workspace bytes do not match the source\n' >&2
  exit 1
fi

remaining_staging="$(find "$guest_tmp" -mindepth 1 -maxdepth 1 -name 'oc-fleet-copy-*' -print -quit)"
if [[ -n "$remaining_staging" ]]; then
  printf 'proof: staging directory was not cleaned up: %s\n' "$remaining_staging" >&2
  exit 1
fi

audit_file="$(find "$root/.fleet/vm-audit" -maxdepth 1 -type f -name '*.jsonl' -print -quit)"
if [[ -z "$audit_file" || ! -s "$audit_file" ]]; then
  printf 'proof: no VM audit log was written in the temporary root\n' >&2
  exit 1
fi

copy_in_counts="$(awk '
  /"action":"copy-in"/ && /"phase":"intent"/ { intents++ }
  /"action":"copy-in"/ && /"phase":"result"/ { results++ }
  END { print intents + 0, results + 0 }
' "$audit_file")"
intent_count="${copy_in_counts%% *}"
result_count="${copy_in_counts##* }"
if [[ "$intent_count" -lt 9 || "$intent_count" -ne "$result_count" ]]; then
  printf 'proof: copy-in audit records are incomplete (intent=%s result=%s)\n' \
    "$intent_count" "$result_count" >&2
  exit 1
fi

zero_results="$(awk '
  /"action":"copy-in"/ && /"phase":"result"/ && /"exitCode":0/ { count++ }
  END { print count + 0 }
' "$audit_file")"
if [[ "$zero_results" -ne "$result_count" ]]; then
  printf 'proof: copy-in audit results did not all succeed\n' >&2
  exit 1
fi
if ! grep -q 'umask 077; mkdir' "$audit_file" \
  || ! grep -q 'base64 -d | tar -C' "$audit_file"; then
  printf 'proof: copy-in audit records do not show the shipped staging and extract scripts\n' >&2
  exit 1
fi
audit_size="$(wc -c < "$audit_file" | tr -d '[:space:]')"
if [[ "$audit_size" -gt $((4 * 1024 * 1024)) ]]; then
  printf 'proof: audit log is unexpectedly large (%s bytes)\n' "$audit_size" >&2
  exit 1
fi

cat "$run_output"
printf 'vm copy-in proof: extracted %s bytes; copy-in audit intent=%s result=%s; staging cleaned\n' \
  "$extracted_size" "$intent_count" "$result_count"
