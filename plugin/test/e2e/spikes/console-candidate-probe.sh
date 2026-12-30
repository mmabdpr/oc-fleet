#!/usr/bin/env bash
# Spike probe for console-account candidate isolation and root-helper capture.
#
# Run as root inside a macOS virtual machine guest through the guarded VM
# runner. The only argument is the path to console-capture-helper.m inside the
# guest. The probe:
#   1. strips passwordless sudo from the logged-in console user and proves
#      non-interactive sudo escalation fails;
#   2. installs the compiled helper under a root-owned 0700 directory as a
#      root-owned 0500 binary pinned by SHA-256;
#   3. proves the candidate cannot read, execute, or modify the helper, cannot
#      connect to the root-only channel socket (EACCES), and is rejected by the
#      helper's peer-UID and nonce checks;
#   4. launches the installed desktop app as the console user, verifies its
#      on-screen window geometry through the window list, and asks a root
#      LaunchDaemon to run the installed helper and capture that window;
#   5. requires the capture to be non-uniform, geometry-matched, and backed by
#      an allowed ScreenCapture permission row attributed to the helper path.
#
# Every failed or ambiguous condition is recorded and returns nonzero
# (NO-GO). The cleanup trap restores sudoers, stops app and helper processes,
# removes the LaunchDaemon and installed files, and removes temporary state.
set -u -o pipefail

readonly APP="/Applications/OpenCode.app"
readonly HELPER_DIR="/usr/local/libexec/ocfleet-capture-helper"
readonly HELPER_BIN="$HELPER_DIR/helper"
readonly CHANNEL_DIR="/Library/Application Support/ocfleet-capture-helper"
readonly CHANNEL_SOCKET="$CHANNEL_DIR/channel.sock"
readonly TCC_DB="/Library/Application Support/com.apple.TCC/TCC.db"
readonly SUDOERS_DIR="/etc/sudoers.d"
readonly SUDOERS="/etc/sudoers"

helper_source="${1:-}"
if [[ -z "$helper_source" || ! -f "$helper_source" ]]; then
  echo "refused: the helper source path argument is required" >&2
  exit 3
fi

section() { printf '\n== %s ==\n' "$1"; }
pass() { printf 'PASS %s\n' "$1"; }
fail() {
  printf 'FAIL %s\n' "$1"
  overall=1
}
show() {
  printf '$ %s\n' "$*"
  "$@" 2>&1
  local status=$?
  printf '(exit %d)\n' "$status"
  return 0
}
field_value() {
  local file="$1" key="$2"
  sed -n "s/^${key}=//p" "$file" | tail -n 1
}
peer_uid_matches() {
  local file="$1" uid="$2"
  grep -Eq "^connection index=[0-9]+ peer_uid=${uid} peer_gid=[0-9]+ received_nonce=\"" "$file"
}
peer_outcome_matches() {
  local file="$1" uid="$2" outcome="$3"
  grep -Eq "^connection index=[0-9]+ peer_uid=${uid} peer_gid=[0-9]+ received_nonce=\"(\\\\.|[^\"\\\\])*\" ${outcome} expected_uid=[0-9]+$" "$file"
}

as_console() {
  launchctl asuser "$console_uid" sudo -u "$console_user" -H "$@"
}

overall=0
work=""
console_user=""
console_uid=""
backup_dir=""
dropin_backup_dir=""
main_backup_dir=""
main_sudoers_backup=""
baseline_pids_file=""
channel_server_pid=""
peer_server_pid=""
app_pid=""
app_launcher=""
helper_dir_created=0
channel_dir_created=0
helper_installed=0
sudoers_rollback_armed=0
main_sudoers_backed_up=0
baseline_sudo_works=0
baseline_visudo_output=""
baseline_visudo_status=0
baseline_visudo_captured=0
removed_sudoers_files=()
plist_paths=()
daemon_labels=()

section "isolation guard"
if [[ "$(uname -s)" != "Darwin" || "$(sysctl -n kern.hv_vmm_present 2>/dev/null)" != "1" || "$(id -u)" != "0" ]]; then
  echo "refused: requires root inside a macOS virtual machine" >&2
  exit 3
fi
echo "macOS virtual machine, running as root"

console_user="$(stat -f %Su /dev/console)"
if [[ -z "$console_user" || "$console_user" == "root" ]]; then
  echo "refused: no non-root console user" >&2
  exit 3
fi
console_uid="$(id -u "$console_user")" || exit 3
if ! launchctl print "gui/$console_uid" >/dev/null 2>&1; then
  echo "refused: console user '$console_user' has no graphical session" >&2
  exit 3
fi
if ! pgrep -x WindowServer >/dev/null 2>&1; then
  echo "refused: WindowServer is not running" >&2
  exit 3
fi
if [[ ! -d "$APP" ]]; then
  echo "refused: installed app is missing at $APP" >&2
  exit 3
fi
if [[ -e "$HELPER_DIR" || -e "$CHANNEL_DIR" ]]; then
  echo "refused: leftover helper or channel directory exists" >&2
  exit 3
fi

show sw_vers
show csrutil status
echo "console user: $console_user (uid $console_uid)"
echo "console user groups: $(id -Gn "$console_user")"
show launchctl managername

section "installed app"
show stat -f '%Su:%Sg %Sp %N' "$APP"
app_executable_name="$(/usr/libexec/PlistBuddy -c 'Print :CFBundleExecutable' "$APP/Contents/Info.plist" 2>&1)" || {
  echo "refused: cannot read installed app executable name" >&2
  exit 3
}
APP_EXE="$APP/Contents/MacOS/$app_executable_name"
if [[ ! -x "$APP_EXE" ]]; then
  echo "refused: installed app executable is missing at $APP_EXE" >&2
  exit 3
fi
show /usr/libexec/PlistBuddy -c 'Print :CFBundleIdentifier' "$APP/Contents/Info.plist"
show /usr/libexec/PlistBuddy -c 'Print :CFBundleShortVersionString' "$APP/Contents/Info.plist"
echo "app executable: $APP_EXE"

work="$(mktemp -d /private/tmp/console-candidate-probe.XXXXXX)" || exit 3
chmod 0755 "$work"
backup_dir="$work/sudoers-backup"
dropin_backup_dir="$backup_dir/drop-ins"
main_backup_dir="$backup_dir/main"
main_sudoers_backup="$main_backup_dir/sudoers"
mkdir -p "$backup_dir" "$dropin_backup_dir" "$main_backup_dir" || exit 3
chmod 0700 "$backup_dir" "$dropin_backup_dir" "$main_backup_dir"

cleanup() {
  local original_status=$?
  local rollback_failed=0
  local cleanup_failed=0
  trap - EXIT INT TERM HUP
  section "cleanup"

  if (( sudoers_rollback_armed == 1 )); then
    local original backup
    if (( ${#removed_sudoers_files[@]} > 0 )); then
      for original in "${removed_sudoers_files[@]}"; do
        backup="$dropin_backup_dir/$(basename "$original")"
        if [[ ! -f "$backup" ]]; then
          echo "LEFTOVER sudoers backup missing for $original"
          rollback_failed=1
        elif cp -p "$backup" "$original"; then
          echo "restored $original"
        else
          echo "LEFTOVER could not restore $original"
          rollback_failed=1
        fi
      done
    fi
    if (( main_sudoers_backed_up == 1 )); then
      if [[ -f "$main_sudoers_backup" ]]; then
        if cp -p "$main_sudoers_backup" "$SUDOERS"; then
          echo "restored $SUDOERS"
        else
          echo "LEFTOVER could not restore $SUDOERS"
          rollback_failed=1
        fi
      else
        echo "LEFTOVER main sudoers backup missing"
        rollback_failed=1
      fi
    fi
    if (( baseline_visudo_captured == 1 )); then
      local after_visudo_output after_visudo_status
      after_visudo_output="$(visudo -c 2>&1)"
      after_visudo_status=$?
      if [[ "$after_visudo_output" == "$baseline_visudo_output" && "$after_visudo_status" == "$baseline_visudo_status" ]]; then
        echo "sudoers restore matches baseline validation (visudo exit $after_visudo_status)"
      else
        echo "LEFTOVER sudoers validation differs from baseline"
        echo "baseline: exit $baseline_visudo_status $baseline_visudo_output"
        echo "after restore: exit $after_visudo_status $after_visudo_output"
        rollback_failed=1
      fi
    elif visudo -c >/dev/null 2>&1; then
      echo "sudoers syntax valid after restore"
    else
      echo "LEFTOVER sudoers validation failed after restore"
      rollback_failed=1
    fi
    if [[ -n "$console_uid" && -n "$console_user" ]]; then
      local restored_sudo_works=0
      if as_console /usr/bin/sudo -n true >/dev/null 2>&1; then
        restored_sudo_works=1
      fi
      if (( restored_sudo_works == baseline_sudo_works )); then
        if (( restored_sudo_works == 1 )); then
          echo "restored candidate passwordless sudo: yes"
        else
          echo "candidate passwordless sudo: no (same as baseline)"
        fi
      else
        if (( baseline_sudo_works == 1 )); then
          echo "LEFTOVER candidate passwordless sudo was not restored"
        else
          echo "LEFTOVER candidate passwordless sudo unexpectedly granted after restore"
        fi
        rollback_failed=1
      fi
    fi
    if (( rollback_failed == 1 )); then
      echo "LEFTOVER rollback failed; preserved sudoers backup directory: $backup_dir"
    fi
  fi

  if (( ${#daemon_labels[@]} > 0 )); then
    for label in "${daemon_labels[@]}"; do
      if [[ -n "$label" ]]; then
        launchctl bootout "system/$label" >/dev/null 2>&1 || true
      fi
    done
  fi
  if (( ${#plist_paths[@]} > 0 )); then
    for plist in "${plist_paths[@]}"; do
      if [[ -n "$plist" ]]; then
        rm -f -- "$plist"
        echo "removed LaunchDaemon plist: $plist"
      fi
    done
  fi

  local pid
  for pid in "$channel_server_pid" "$peer_server_pid"; do
    if [[ -n "$pid" ]] && kill -0 "$pid" 2>/dev/null; then
      kill -TERM "$pid" 2>/dev/null || true
      echo "stopped helper server process: $pid"
    fi
  done

  if [[ -n "$console_uid" && -n "$work" ]] && { [[ -n "$app_launcher" ]] || [[ -n "$app_pid" ]]; }; then
    if [[ -n "$app_launcher" ]] && kill -0 "$app_launcher" 2>/dev/null; then
      kill -TERM "$app_launcher" 2>/dev/null || true
    fi
    local pids remaining
    pids="$(new_app_pids)"
    if [[ -n "$pids" ]]; then
      echo "stopping app processes: $pids"
      for pid in $pids; do
        kill -TERM "$pid" 2>/dev/null || true
      done
      sleep 2
      pids="$(new_app_pids)"
      for pid in $pids; do
        kill -KILL "$pid" 2>/dev/null || true
      done
      sleep 1
    fi
    remaining="$(new_app_pids)"
    if [[ -n "$remaining" ]]; then
      echo "LEFTOVER app processes: $remaining"
      cleanup_failed=1
    else
      echo "no app processes left from this probe"
    fi
  fi

  if (( helper_dir_created == 1 )); then
    rm -rf -- "$HELPER_DIR"
    if [[ -e "$HELPER_DIR" ]]; then
      echo "LEFTOVER helper directory: $HELPER_DIR"
      cleanup_failed=1
    else
      echo "helper directory removed"
    fi
  fi
  if (( channel_dir_created == 1 )); then
    rm -rf -- "$CHANNEL_DIR"
    if [[ -e "$CHANNEL_DIR" ]]; then
      echo "LEFTOVER channel directory: $CHANNEL_DIR"
      cleanup_failed=1
    else
      echo "channel directory removed"
    fi
  fi
  if (( rollback_failed == 1 )); then
    if [[ -n "$backup_dir" && -d "$backup_dir" ]]; then
      echo "preserved sudoers backup directory: $backup_dir"
    else
      echo "LEFTOVER rollback failed and backup directory is missing: $backup_dir"
      cleanup_failed=1
    fi
    if [[ -n "$work" && -d "$work" ]]; then
      echo "preserved temporary directory: $work"
    fi
  elif [[ -n "$work" && -d "$work" ]]; then
    rm -rf -- "$work"
    if [[ -e "$work" ]]; then
      echo "LEFTOVER temporary directory: $work"
      cleanup_failed=1
    else
      echo "temporary directory removed"
    fi
  fi
  local final_status=$original_status
  if (( final_status == 0 )) && (( rollback_failed == 1 || cleanup_failed == 1 )); then
    final_status=1
  fi
  if (( final_status != original_status )); then
    echo "cleanup failure changed exit status from $original_status to $final_status"
  fi
  echo "probe exit status: $final_status"
  exit "$final_status"
}

new_app_pids() {
  local basefile=""
  if [[ -n "$baseline_pids_file" && -f "$baseline_pids_file" ]]; then
    basefile="$baseline_pids_file"
  fi
  ps -axo pid=,uid=,command= | awk -v id="$console_uid" -v basefile="$basefile" '
    BEGIN {
      if (basefile != "") {
        while ((getline line < basefile) > 0) {
          base[line] = 1
        }
        close(basefile)
      }
    }
    $2 == id && !($1 in base) && ($0 ~ /OpenCode\.app/ || $0 ~ /rune-opencode/ || $0 ~ /opencode-cli/ || $0 ~ /co\.anomaly\.opencode/) {
      print $1
    }
  '
}

has_capture_window() {
  awk '
    /^window id=/ {
      onscreen = 0
      layer = -1
      width = 0
      height = 0
      for (i = 1; i <= NF; i++) {
        if ($i ~ /^onscreen=/) {
          split($i, part, "=")
          onscreen = part[2] + 0
        } else if ($i ~ /^layer=/) {
          split($i, part, "=")
          layer = part[2] + 0
        } else if ($i ~ /^width=/) {
          split($i, part, "=")
          width = part[2] + 0
        } else if ($i ~ /^height=/) {
          split($i, part, "=")
          height = part[2] + 0
        }
      }
      if (onscreen == 1 && layer == 0 && width >= 200 && height >= 200) {
        found = 1
      }
    }
    END { exit found ? 0 : 1 }
  ' "$1"
}

trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM
trap 'exit 143' HUP

section "baseline screen capture grants"
show sqlite3 -readonly "$TCC_DB" \
  "select client || '|' || auth_value from access where service = 'kTCCServiceScreenCapture' order by client;"
existing_helper_row="$(sqlite3 -readonly "$TCC_DB" \
  "select client || '|' || auth_value from access where service = 'kTCCServiceScreenCapture' and client = '$HELPER_BIN';" 2>&1)"
if [[ -n "$existing_helper_row" ]]; then
  fail "pre-existing ScreenCapture TCC row for the helper path masks attribution: $existing_helper_row"
  exit 1
fi
pass "no pre-existing ScreenCapture TCC row for the helper path"

section "strip passwordless sudo from the console user"
show id "$console_user"
baseline_visudo_output="$(visudo -c 2>&1)"
baseline_visudo_status=$?
baseline_visudo_captured=1
echo "baseline visudo -c exit: $baseline_visudo_status"
as_console /usr/bin/sudo -k >/dev/null 2>&1 || true
printf '$ launchctl asuser %s sudo -u %s -H /usr/bin/sudo -n true\n' "$console_uid" "$console_user"
baseline_sudo_output="$(as_console /usr/bin/sudo -n true 2>&1)"
baseline_sudo_status=$?
printf '%s\n(exit %d)\n' "$baseline_sudo_output" "$baseline_sudo_status"
if (( baseline_sudo_status == 0 )); then
  baseline_sudo_works=1
  echo "RESULT baseline candidate passwordless sudo: present"
else
  echo "RESULT baseline candidate passwordless sudo: absent"
fi

shopt -s nullglob
dropin_candidates=()
for sudoers_file in "$SUDOERS_DIR"/*; do
  if [[ -f "$sudoers_file" ]] && grep -q 'NOPASSWD' "$sudoers_file" 2>/dev/null; then
    if [[ -L "$sudoers_file" ]]; then
      shopt -u nullglob
      fail "refusing to edit symlinked sudoers entry: $sudoers_file"
      exit 1
    fi
    dropin_candidates+=("$sudoers_file")
  fi
done
shopt -u nullglob

main_sudoers_needs_edit=0
if grep -q 'NOPASSWD' "$SUDOERS" 2>/dev/null; then
  if [[ -L "$SUDOERS" ]]; then
    fail "refusing to edit symlinked sudoers entry: $SUDOERS"
    exit 1
  fi
  main_sudoers_needs_edit=1
fi

if (( ${#dropin_candidates[@]} > 0 )); then
  for sudoers_file in "${dropin_candidates[@]}"; do
    sudoers_backup="$dropin_backup_dir/$(basename "$sudoers_file")"
    if ! cp -p "$sudoers_file" "$sudoers_backup"; then
      fail "could not back up $sudoers_file"
      exit 1
    fi
    removed_sudoers_files+=("$sudoers_file")
    sudoers_rollback_armed=1
    if ! rm -f "$sudoers_file"; then
      fail "could not remove $sudoers_file"
      exit 1
    fi
    echo "temporarily removed passwordless sudo file: $sudoers_file"
  done
fi
if (( main_sudoers_needs_edit == 1 )); then
  if cp -p "$SUDOERS" "$main_sudoers_backup"; then
    main_sudoers_backed_up=1
    sudoers_rollback_armed=1
    if sed -i '' -E 's/^([^#].*NOPASSWD.*)$/# probe-disabled: \1/' "$SUDOERS"; then
      echo "temporarily commented NOPASSWD lines in $SUDOERS"
    else
      fail "could not comment NOPASSWD lines in $SUDOERS"
      exit 1
    fi
  else
    fail "could not back up $SUDOERS"
    exit 1
  fi
fi
printf '$ visudo -c\n'
visudo -c 2>&1
visudo_after_strip_status=$?
printf '(exit %d)\n' "$visudo_after_strip_status"
if (( visudo_after_strip_status != 0 )); then
  fail "sudoers validation failed after strip (visudo -c exit $visudo_after_strip_status)"
  exit 1
fi

strip_after_ok=1
sudo_tests=("true" "-u root /usr/bin/id")
for sudo_test in "${sudo_tests[@]}"; do
  as_console /usr/bin/sudo -k >/dev/null 2>&1 || true
  printf '$ launchctl asuser %s sudo -u %s -H /usr/bin/sudo -n %s\n' "$console_uid" "$console_user" "$sudo_test"
  read -r -a sudo_args <<< "$sudo_test"
  sudo_output="$(as_console /usr/bin/sudo -n "${sudo_args[@]}" 2>&1)"
  sudo_status=$?
  printf '%s\n(exit %d)\n' "$sudo_output" "$sudo_status"
  if (( sudo_status == 0 )); then
    fail "candidate still has passwordless sudo after strip: sudo -n $sudo_test"
    strip_after_ok=0
  else
    pass "candidate sudo -n $sudo_test fails after strip (exit $sudo_status)"
  fi
done
if (( strip_after_ok == 1 )); then
  echo "RESULT candidate stripped of passwordless sudo: yes"
else
  echo "RESULT candidate stripped of passwordless sudo: no"
fi

section "build and install digest-pinned helper"
show clang -fobjc-arc -O2 -Wall -Wextra \
  -framework Foundation -framework CoreGraphics -framework ImageIO -framework ScreenCaptureKit \
  -o "$work/helper-built" "$helper_source"
if [[ ! -x "$work/helper-built" ]]; then
  fail "helper compilation failed"
  exit 1
fi
built_hash="$(shasum -a 256 "$work/helper-built" | awk '{print $1}')"

if ! mkdir -p "$HELPER_DIR"; then
  fail "could not create helper directory"
  exit 1
fi
helper_dir_created=1
show chown root:wheel "$HELPER_DIR"
show chmod 0700 "$HELPER_DIR"
show cp "$work/helper-built" "$HELPER_BIN"
helper_installed=1
show chown root:wheel "$HELPER_BIN"
show chmod 0500 "$HELPER_BIN"
show cp "$work/helper-built" "$work/client"
show chown root:wheel "$work/client"
show chmod 0755 "$work/client"

if ! mkdir -p "$CHANNEL_DIR"; then
  fail "could not create channel directory"
  exit 1
fi
channel_dir_created=1
show chown root:wheel "$CHANNEL_DIR"
show chmod 0700 "$CHANNEL_DIR"

helper_pin="$(shasum -a 256 "$HELPER_BIN" | awk '{print $1}')"
echo "helper_sha256=$helper_pin"
echo "built_sha256=$built_hash"
if [[ "$helper_pin" != "$built_hash" ]]; then
  fail "installed helper digest does not match built helper"
fi
helper_dir_stat="$(stat -f '%Su:%Sg %Lp' "$HELPER_DIR")"
helper_bin_stat="$(stat -f '%Su:%Sg %Lp' "$HELPER_BIN")"
echo "helper_dir_stat=$helper_dir_stat"
echo "helper_bin_stat=$helper_bin_stat"
if [[ "$helper_dir_stat" != "root:wheel 700" ]]; then
  fail "helper directory is not root:wheel mode 0700"
fi
if [[ "$helper_bin_stat" != "root:wheel 500" ]]; then
  fail "helper binary is not root:wheel mode 0500"
fi
if [[ "$(stat -f '%Su:%Sg %Lp' "$CHANNEL_DIR")" != "root:wheel 700" ]]; then
  fail "channel directory is not root:wheel mode 0700"
fi

isolation_ok=1

candidate_denied() {
  local label="$1"
  shift
  printf '$ launchctl asuser %s sudo -u %s -H %s\n' "$console_uid" "$console_user" "$*"
  local output status
  output="$(as_console "$@" 2>&1)"
  status=$?
  printf '%s\n(exit %d)\n' "$output" "$status"
  if (( status == 0 )); then
    fail "candidate unexpectedly allowed: $label"
    isolation_ok=0
    return 0
  fi
  pass "candidate denied: $label (exit $status)"
}

section "candidate isolation negative controls"
candidate_denied "read installed helper" /bin/ls "$HELPER_BIN"
candidate_denied "execute installed helper" "$HELPER_BIN" --version
candidate_denied "create file in helper directory" /usr/bin/touch "$HELPER_DIR/candidate-write"
candidate_denied "append to installed helper" /bin/sh -c "printf x >> \"$HELPER_BIN\""
candidate_denied "overwrite installed helper" /bin/cp /etc/hosts "$HELPER_BIN"
candidate_denied "change installed helper mode" /bin/chmod 0777 "$HELPER_BIN"
if [[ -e "$HELPER_DIR/candidate-write" ]]; then
  fail "candidate write artifact exists in helper directory"
  isolation_ok=0
fi
if [[ "$(shasum -a 256 "$HELPER_BIN" | awk '{print $1}')" != "$helper_pin" ]]; then
  fail "installed helper digest changed after candidate write attempts"
  isolation_ok=0
fi
if [[ "$(stat -f '%Su:%Sg %Lp' "$HELPER_BIN")" != "root:wheel 500" ]]; then
  fail "installed helper metadata changed after candidate write attempts"
  isolation_ok=0
fi

section "root-only channel socket"
nonce_channel="$(openssl rand -hex 16)"
"$HELPER_BIN" --serve "$CHANNEL_SOCKET" "$nonce_channel" "$work/channel-server.log" 0 1 0600 25 \
  >"$work/channel-server.out" 2>&1 &
channel_server_pid=$!
channel_ready=0
for ((i = 0; i < 100; i++)); do
  if [[ -S "$CHANNEL_SOCKET" ]]; then
    channel_ready=1
    break
  fi
  if ! kill -0 "$channel_server_pid" 2>/dev/null; then
    break
  fi
  sleep 0.1
done
if (( channel_ready == 0 )); then
  fail "root channel server did not create the socket"
  show cat "$work/channel-server.out"
else
  echo "channel_socket_stat=$(stat -f '%Su:%Sg %Lp' "$CHANNEL_SOCKET")"
  if [[ "$(stat -f '%Su:%Sg %Lp' "$CHANNEL_SOCKET")" != "root:wheel 600" ]]; then
    fail "channel socket is not root:wheel mode 0600"
  fi
  printf '$ launchctl asuser %s sudo -u %s -H %s --connect %s <nonce>\n' "$console_uid" "$console_user" "$work/client" "$CHANNEL_SOCKET"
  eacces_output="$(as_console "$work/client" --connect "$CHANNEL_SOCKET" "$nonce_channel" 2>&1)"
  eacces_status=$?
  printf '%s\n(exit %d)\n' "$eacces_output" "$eacces_status"
  if (( eacces_status != 0 )) && [[ "$eacces_output" == *"connected=0"* && "$eacces_output" == *"errno=13"* ]]; then
    pass "candidate cannot connect to root-only channel socket (EACCES)"
  else
    fail "candidate channel connect was not denied with EACCES"
    isolation_ok=0
  fi
  printf '$ %s --connect %s <nonce>\n' "$work/client" "$CHANNEL_SOCKET"
  root_channel_output="$("$work/client" --connect "$CHANNEL_SOCKET" "$nonce_channel" 2>&1)"
  root_channel_status=$?
  printf '%s\n(exit %d)\n' "$root_channel_output" "$root_channel_status"
  if (( root_channel_status != 0 )) || [[ "$root_channel_output" != *"response=OK"* ]]; then
    fail "root client could not use the root-only channel"
  fi
  wait "$channel_server_pid" 2>/dev/null
  channel_server_status=$?
  channel_server_pid=""
  if (( channel_server_status != 0 )); then
    fail "root channel server exited with $channel_server_status"
  fi
  show cat "$work/channel-server.log"
  if peer_outcome_matches "$work/channel-server.log" 0 'nonce_match=1 accepted=1' \
    && ! peer_uid_matches "$work/channel-server.log" "$console_uid" \
    && [[ "$(grep -c '^connection ' "$work/channel-server.log")" == "1" ]]; then
    pass "root channel recorded peer UID 0 and matched nonce; candidate never reached it"
  else
    fail "root channel log missing expected accepted root connection"
  fi
fi

section "helper peer UID and nonce checks"
test_socket="$work/channel-test.sock"
nonce_peer="$(openssl rand -hex 16)"
"$HELPER_BIN" --serve "$test_socket" "$nonce_peer" "$work/peer-test.log" 0 3 0666 25 \
  >"$work/peer-test.out" 2>&1 &
peer_server_pid=$!
peer_ready=0
for ((i = 0; i < 100; i++)); do
  if [[ -S "$test_socket" ]]; then
    peer_ready=1
    break
  fi
  if ! kill -0 "$peer_server_pid" 2>/dev/null; then
    break
  fi
  sleep 0.1
done
if (( peer_ready == 0 )); then
  fail "peer-check server did not create its test socket"
  show cat "$work/peer-test.out"
else
  printf '$ launchctl asuser %s sudo -u %s -H %s --connect <test-socket> <correct-nonce>\n' "$console_uid" "$console_user" "$work/client"
  peer_candidate_output="$(as_console "$work/client" --connect "$test_socket" "$nonce_peer" 2>&1)"
  peer_candidate_status=$?
  printf '%s\n(exit %d)\n' "$peer_candidate_output" "$peer_candidate_status"
  if (( peer_candidate_status == 70 )) && [[ "$peer_candidate_output" == *"response=REJECT"* ]]; then
    pass "helper rejected candidate peer UID even with the correct nonce"
  else
    fail "helper did not reject candidate peer UID correctly"
    isolation_ok=0
  fi
  printf '$ %s --connect <test-socket> <wrong-nonce>\n' "$work/client"
  peer_wrong_output="$("$work/client" --connect "$test_socket" "wrong-$nonce_peer" 2>&1)"
  peer_wrong_status=$?
  printf '%s\n(exit %d)\n' "$peer_wrong_output" "$peer_wrong_status"
  if (( peer_wrong_status == 70 )) && [[ "$peer_wrong_output" == *"response=REJECT"* ]]; then
    pass "helper rejected root client with the wrong nonce"
  else
    fail "helper did not reject the wrong nonce correctly"
    isolation_ok=0
  fi
  printf '$ %s --connect <test-socket> <correct-nonce>\n' "$work/client"
  peer_root_output="$("$work/client" --connect "$test_socket" "$nonce_peer" 2>&1)"
  peer_root_status=$?
  printf '%s\n(exit %d)\n' "$peer_root_output" "$peer_root_status"
  if (( peer_root_status == 0 )) && [[ "$peer_root_output" == *"response=OK"* ]]; then
    pass "helper accepted root peer UID with the matching nonce"
  else
    fail "helper did not accept root client with the matching nonce"
    isolation_ok=0
  fi
  wait "$peer_server_pid" 2>/dev/null
  peer_server_status=$?
  peer_server_pid=""
  if (( peer_server_status != 0 )); then
    fail "peer-check server exited with $peer_server_status"
  fi
  show cat "$work/peer-test.log"
  if peer_outcome_matches "$work/peer-test.log" "$console_uid" 'nonce_match=1 accepted=0' \
    && peer_outcome_matches "$work/peer-test.log" 0 'nonce_match=0 accepted=0' \
    && peer_outcome_matches "$work/peer-test.log" 0 'nonce_match=1 accepted=1' \
    && [[ "$(grep -c '^connection ' "$work/peer-test.log")" == "3" ]]; then
    pass "helper recorded all peer UID and nonce outcomes"
  else
    fail "helper peer UID and nonce log is incomplete"
    isolation_ok=0
  fi
fi

section "launch installed app as console user"
existing_app="$(pgrep -U "$console_uid" -f "^$APP_EXE" || true)"
if [[ -n "$existing_app" ]]; then
  fail "installed app is already running before launch: $existing_app"
  exit 1
fi
baseline_pids_file="$work/baseline-pids"
ps -axo pid=,uid= | awk -v id="$console_uid" '$2 == id { print $1 }' | sort -n >"$baseline_pids_file"
printf '$ launchctl asuser %s sudo -u %s -H %s\n' "$console_uid" "$console_user" "$APP_EXE"
launchctl asuser "$console_uid" sudo -u "$console_user" -H "$APP_EXE" >"$work/app.log" 2>&1 &
app_launcher=$!

window_ready=0
for ((i = 0; i < 60; i++)); do
  app_pid="$(pgrep -U "$console_uid" -f "^$APP_EXE" | head -n 1 || true)"
  if [[ -n "$app_pid" ]] && "$HELPER_BIN" --list-windows "$app_pid" >"$work/window-list.txt" 2>&1; then
    if has_capture_window "$work/window-list.txt"; then
      window_ready=1
      break
    fi
  fi
  sleep 0.5
done
if (( window_ready == 0 )); then
  fail "installed app did not expose a capture window within 30 seconds"
  show cat "$work/window-list.txt" 2>/dev/null
  show tail -n 30 "$work/app.log"
  exit 1
fi
echo "app_pid=$app_pid"
show ps -o pid=,ppid=,user=,etime=,command= -p "$app_pid"
"$HELPER_BIN" --list-windows "$app_pid" >"$work/window-list.txt" 2>&1
if ! has_capture_window "$work/window-list.txt"; then
  fail "window list lost the on-screen candidate window before capture"
  exit 1
fi
echo "--- window list before capture"
show cat "$work/window-list.txt"

verify_capture() {
  local label="$1" file="$2"
  local window_id window_x window_y window_width window_height geometry non_uniform state
  window_id="$(field_value "$file" window_id)"
  window_x="$(field_value "$file" window_x)"
  window_y="$(field_value "$file" window_y)"
  window_width="$(field_value "$file" window_width)"
  window_height="$(field_value "$file" window_height)"
  geometry="$(field_value "$file" geometry_exact)"
  non_uniform="$(field_value "$file" non_uniform)"
  state="$(field_value "$file" status)"
  if [[ "$state" != "ok" || "$geometry" != "1" || "$non_uniform" != "1" ]]; then
    fail "$label capture is not a successful non-blank geometry-matched image"
    return 1
  fi
  if grep -F "window id=${window_id} onscreen=1 layer=0 " "$work/window-list.txt" \
    | grep -Fq " x=${window_x} y=${window_y} width=${window_width} height=${window_height} "; then
    pass "$label capture matches window list geometry (id=$window_id ${window_width}x${window_height}) and is non-blank"
    return 0
  fi
  fail "$label capture geometry does not match the window list"
  return 1
}

section "root LaunchDaemon helper capture"
label="com.ocfleet.capture.spike.$$.$(openssl rand -hex 4)"
plist="/Library/LaunchDaemons/$label.plist"
plist_paths+=("$plist")
daemon_labels+=("$label")
launchd_out="$work/launchd-capture.out"
launchd_err="$work/launchd-capture.err"
: >"$launchd_out"
: >"$launchd_err"
cat >"$plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>Label</key><string>$label</string>
  <key>ProgramArguments</key>
  <array>
    <string>$HELPER_BIN</string>
    <string>--capture-window</string>
    <string>$app_pid</string>
    <string>$work/launchd-capture.png</string>
  </array>
  <key>RunAtLoad</key><true/>
  <key>StandardOutPath</key><string>$launchd_out</string>
  <key>StandardErrorPath</key><string>$launchd_err</string>
</dict>
</plist>
PLIST
show chown root:wheel "$plist"
show chmod 0644 "$plist"
printf '$ launchctl bootstrap system %s\n' "$plist"
bootstrap_output="$(launchctl bootstrap system "$plist" 2>&1)"
bootstrap_status=$?
printf '%s\n(exit %d)\n' "$bootstrap_output" "$bootstrap_status"
if (( bootstrap_status != 0 )); then
  fail "could not bootstrap root LaunchDaemon helper"
fi
launchd_finished=0
for ((i = 0; i < 80; i++)); do
  if grep -q '^status=' "$launchd_out" 2>/dev/null; then
    launchd_finished=1
    break
  fi
  sleep 0.5
done
echo "--- LaunchDaemon helper output"
show cat "$launchd_out"
show cat "$launchd_err"
launchd_capture_ok=0
if (( launchd_finished == 1 )); then
  if verify_capture "LaunchDaemon helper" "$launchd_out"; then
    launchd_capture_ok=1
  fi
else
  fail "root LaunchDaemon helper did not finish within 40 seconds"
fi
launchctl bootout "system/$label" >/dev/null 2>&1 || true
rm -f -- "$plist"

tcc_row_after_launchd="$(sqlite3 -readonly "$TCC_DB" \
  "select client || '|' || auth_value from access where service = 'kTCCServiceScreenCapture' and client = '$HELPER_BIN';" 2>&1)"
echo "helper_tcc_row_after_launchd=${tcc_row_after_launchd:-none}"
tcc_log_lines="$(log show --last 2m --style compact --predicate \
  "process == \"tccd\" AND eventMessage CONTAINS \"$HELPER_BIN\"" 2>/dev/null \
  | grep -E 'AUTHREQ_(SUBJECT|RESULT):' | tail -n 4 || true)"
if [[ -n "$tcc_log_lines" ]]; then
  echo "--- tccd attribution lines for helper path"
  printf '%s\n' "$tcc_log_lines"
fi

section "direct root helper capture"
direct_out="$work/direct-capture.out"
printf '$ %s --capture-window %s %s\n' "$HELPER_BIN" "$app_pid" "$work/direct-capture.png"
"$HELPER_BIN" --capture-window "$app_pid" "$work/direct-capture.png" >"$direct_out" 2>&1
direct_status=$?
show cat "$direct_out"
echo "direct_capture_exit=$direct_status"
direct_capture_ok=0
if (( direct_status == 0 )); then
  if verify_capture "direct root helper" "$direct_out"; then
    direct_capture_ok=1
  fi
else
  fail "direct root helper capture failed with exit $direct_status"
fi
tcc_row_after_direct="$(sqlite3 -readonly "$TCC_DB" \
  "select client || '|' || auth_value from access where service = 'kTCCServiceScreenCapture' and client = '$HELPER_BIN';" 2>&1)"
echo "helper_tcc_row_after_direct=${tcc_row_after_direct:-none}"
if [[ "$tcc_row_after_direct" == "$HELPER_BIN|2" ]]; then
  helper_attribution_ok=1
  pass "ScreenCapture permission row is attributed to the helper path"
else
  helper_attribution_ok=0
  fail "no allowed ScreenCapture TCC row attributed to the helper path"
fi
if (( direct_capture_ok == 1 )) && (( helper_attribution_ok == 0 )); then
  fail "direct root helper capture succeeded without helper-path permission attribution; inherited permission is ambiguous"
fi
if (( launchd_capture_ok == 1 )) && (( helper_attribution_ok == 0 )); then
  fail "LaunchDaemon helper capture succeeded without helper-path permission attribution"
fi
if (( launchd_capture_ok == 1 )); then
  pass "root LaunchDaemon helper captured a non-blank geometry-matched window"
else
  fail "root LaunchDaemon helper did not capture the candidate window"
fi

question1_ok=0
if (( strip_after_ok == 1 && isolation_ok == 1 )); then
  question1_ok=1
fi
question2_ok=0
if (( launchd_capture_ok == 1 && direct_capture_ok == 1 && helper_attribution_ok == 1 )); then
  question2_ok=1
fi

section "final assessment"
printf 'RESULT stripped_passwordless_sudo_and_isolated=%s\n' "$([[ $question1_ok -eq 1 ]] && echo yes || echo no)"
printf 'RESULT helper_capture_attributed_to_helper_path=%s\n' "$([[ $question2_ok -eq 1 ]] && echo yes || echo no)"
printf 'RESULT helper_path_tcc_row=%s\n' "${tcc_row_after_direct:-none}"
printf 'RESULT launchd_capture_ok=%s\n' "$launchd_capture_ok"
printf 'RESULT direct_capture_ok=%s\n' "$direct_capture_ok"
if (( overall == 0 && question1_ok == 1 && question2_ok == 1 )); then
  echo "RESULT recommendation=GO"
  exit 0
fi
echo "RESULT recommendation=NO-GO"
exit 1
