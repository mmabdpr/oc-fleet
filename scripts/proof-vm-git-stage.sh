#!/usr/bin/env bash
# Proves the shipped VM entry point stages a pinned commit as a real Git checkout in the guest and
# refuses a dirty workspace before it contacts the VM. Uses a tart-ui double; no real VM is touched.
set -euo pipefail

ENTRY_SCRIPT="${1:-scripts/oc-fleet-vm.sh}"
if [[ ! -f "$ENTRY_SCRIPT" ]]; then
  printf 'proof: entry script not found: %s\n' "$ENTRY_SCRIPT" >&2
  exit 1
fi
ENTRY_SCRIPT="$(cd "$(dirname "$ENTRY_SCRIPT")" && pwd)/$(basename "$ENTRY_SCRIPT")"

temp_base="${TMPDIR:-/tmp}"
PROOF_TMP="$(mktemp -d "${temp_base%/}/oc-fleet-vm-git-stage.XXXXXX")"
trap 'rm -rf "$PROOF_TMP"' EXIT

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

mkdir -p "$root" "$workspace" "$guest_root" "$guest_tmp" "$artifacts" "$fake_bin" \
  "$proof_home/.local/share" "$proof_home/tmp" "$tart_home/vms/proof-clone" \
  "$PROOF_TMP/build" "$root/.fleet/vm-receipts"

git init -q --initial-branch=main "$root"
git init -q --initial-branch=main "$workspace"
printf 'pinned content\n' > "$workspace/marker.txt"
git -C "$workspace" add marker.txt
git -C "$workspace" -c user.name=proof -c user.email=proof@example.invalid -c commit.gpgsign=false \
  commit -q -m 'proof fixture'
commit="$(git -C "$workspace" rev-parse HEAD)"

cat > "$root/.fleet/vm-targets.json" <<'JSON'
{"driver":"tart","selected":"proof-clone","selectedId":"ui-test-base","allowed":["proof-clone","proof-clone-two","proof-clone-three"]}
JSON

identity="02:00:00:00:00:01"
printf '{"macAddress":"%s"}\n' "$identity" > "$tart_home/vms/proof-clone/config.json"
printf 'clone=proof-clone\nbase=ui-test-base\nhome=%s\nstate=started\nidentity=%s\n' \
  "$tart_home" "$identity" > "$root/.fleet/vm-receipts/clone-proof-clone.receipt"

cat > "$fake_bin/tart-ui" <<'FAKE'
#!/usr/bin/env bash
set -euo pipefail
printf '%s\n' "${1:-}" >> "$OC_FLEET_PROOF_COMMAND_LOG"

case "${1:-}" in
  --help) printf 'tart-ui proof double\n'; exit 0 ;;
  status)
    printf 'Source Name State\nlocal ui-test-base stopped\nlocal proof-clone running\n'
    exit 0 ;;
  exec) shift ;;
  *) printf 'fake tart-ui: unexpected command: %s\n' "$*" >&2; exit 1 ;;
esac

if [[ "${1:-}" == "-i" ]]; then
  shift
fi
command_line="${4:?fake tart-ui: unexpected exec arguments}"

case "$command_line" in
  *oc-fleet-git*) exec bash -c "$command_line" ;;
  *oc-fleet-copy*)
    exec bash -c "${command_line//\/tmp\/oc-fleet-copy-/${OC_FLEET_PROOF_STAGING_PREFIX}\/oc-fleet-copy-}" ;;
  *'test -e '*) exit 1 ;;
  *'sudo -n'*'id -u'*) printf '0\n' ;;
  *'id -u'*) printf '1000\n' ;;
  *'command -v node'*) printf '/usr/bin/node\n' ;;
  *'--version'*) printf 'v26.4.0\n' ;;
esac
exit 0
FAKE
chmod +x "$fake_bin/tart-ui"

nuget_packages="${NUGET_PACKAGES:-${HOME:-}/.nuget/packages}"

# GIT_DIR points at another repository on purpose: the pinned export must not follow it.
run_pinned() {
  env \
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
    UseArtifactsOutput=true \
    ArtifactsPath="$PROOF_TMP/build" \
    OC_FLEET_PROOF_STAGING_PREFIX="$guest_tmp" \
    OC_FLEET_PROOF_COMMAND_LOG="$command_log" \
    bash "$ENTRY_SCRIPT" run \
      --workspace "$workspace" \
      --commit "$commit" \
      --suite e2e \
      --skip-setup \
      --artifacts "$artifacts" \
      --guest-root "$guest_root" > "$run_output" 2>&1
}

fail() {
  printf 'proof: %s\n' "$1" >&2
  cat "$run_output" >&2
  exit 1
}

run_pinned || fail 'the pinned run of a clean workspace failed'

repo_dir="$(find "$guest_root" -mindepth 2 -maxdepth 2 -type d -name repo -print -quit)"
[[ -n "$repo_dir" ]] || fail 'no guest checkout was created'
guest_head="$(git -C "$repo_dir" rev-parse HEAD)"
[[ "$guest_head" == "$commit" ]] || fail "guest HEAD $guest_head differs from $commit"
cmp -s "$workspace/marker.txt" "$repo_dir/marker.txt" || fail 'guest content differs'

printf 'uncommitted\n' >> "$workspace/marker.txt"
calls_before="$(wc -l < "$command_log")"
status=0
run_pinned || status=$?
[[ "$status" -eq 1 ]] || fail "the dirty workspace run exited $status instead of 1"
grep -q 'vm_git_dirty' "$run_output" || fail 'the dirty workspace was not reported'
[[ "$(wc -l < "$command_log")" == "$calls_before" ]] || fail 'the VM was contacted for a dirty workspace'

printf 'vm git staging proof: guest HEAD %s; dirty workspace refused with vm_git_dirty before any VM call\n' \
  "$guest_head"
