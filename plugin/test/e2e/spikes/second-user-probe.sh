#!/usr/bin/env bash
# Feasibility probe for a macOS virtual machine guest, run as root in the guest.
#
# It checks whether the installed OpenCode desktop app stays running under a new,
# temporary user account, and what the screen capture permission checks report.
# It never runs the OpenCode command line, creates no session, and does not edit
# the permission database. On exit it removes the account and files it created.
set -u -o pipefail

readonly APP="/Applications/OpenCode.app"
readonly SURVIVE_SECONDS=30
readonly TCC_DB="/Library/Application Support/com.apple.TCC/TCC.db"

probe_user=""
probe_uid=""
work=""
created=0

section() { printf '\n== %s ==\n' "$1"; }

# Run a command, then print its output and exit code.
show() {
  printf '$ %s\n' "$*"
  "$@" 2>&1
  printf '(exit %d)\n' "$?"
}

# Like show, but stop the command after a number of seconds.
bounded() {
  local limit="$1" waited=0 pid
  shift
  printf '$ %s\n' "$*"
  "$@" 2>&1 &
  pid=$!
  while kill -0 "$pid" 2>/dev/null && ((waited < limit)); do
    sleep 1
    waited=$((waited + 1))
  done
  if kill -0 "$pid" 2>/dev/null; then
    printf '(still running after %ss, stopped)\n' "$limit"
    kill -KILL "$pid" 2>/dev/null
  fi
  wait "$pid"
  printf '(exit %d)\n' "$?"
}

as_probe_user() {
  launchctl asuser "$probe_uid" sudo -u "$probe_user" -H "$@"
}

cleanup() {
  local status=$?
  trap - EXIT INT TERM
  section "cleanup"
  if ((created == 1)); then
    if [[ -n "$probe_uid" ]]; then
      pkill -TERM -U "$probe_uid" 2>/dev/null
      sleep 3
      pkill -KILL -U "$probe_uid" 2>/dev/null
      show launchctl bootout "user/$probe_uid"
    fi
    show sysadminctl -deleteUser "$probe_user"
    sleep 2
    if dscl . -read "/Users/$probe_user" >/dev/null 2>&1; then
      echo "LEFTOVER account record"
      status=1
    else
      echo "account record removed"
    fi
    if [[ -e "/Users/$probe_user" ]]; then
      echo "LEFTOVER home directory"
      status=1
    else
      echo "home directory removed"
    fi
    if [[ -n "$probe_uid" ]] && pgrep -U "$probe_uid" >/dev/null 2>&1; then
      echo "LEFTOVER processes:"
      ps -o pid=,comm= -U "$probe_uid"
      status=1
    else
      echo "no processes left for the temporary account"
    fi
  fi
  if [[ -n "$work" ]]; then
    rm -rf -- "$work"
    echo "temporary directory removed"
  fi
  echo "probe exit status: $status"
  exit "$status"
}

section "isolation guard"
if [[ "$(uname -s)" != "Darwin" || "$(sysctl -n kern.hv_vmm_present 2>/dev/null)" != "1" || "$(id -u)" != "0" ]]; then
  echo "refused: requires root inside a macOS virtual machine" >&2
  exit 3
fi
echo "macOS virtual machine, running as root"

suffix="$(openssl rand -hex 3)" || exit 3
probe_user="ocfprobe$suffix"
if dscl . -read "/Users/$probe_user" >/dev/null 2>&1 || [[ -e "/Users/$probe_user" ]]; then
  echo "refused: account name $probe_user is already in use" >&2
  exit 3
fi
echo "unused temporary account name: $probe_user"

trap cleanup EXIT
trap 'exit 130' INT TERM
work="$(mktemp -d /private/tmp/second-user-probe.XXXXXX)" || exit 3
chmod 755 "$work"

section "baseline"
show sw_vers
show csrutil status
console_user="$(stat -f %Su /dev/console)"
echo "console owner: $console_user"
show who
runner_user="${SUDO_USER:-}"
echo "runner user: ${runner_user:-unknown}"
show launchctl managername
show ps -axo user=,pid=,comm= -c -U "${runner_user:-root}" -p "$(pgrep -d, -x 'WindowServer|loginwindow|Dock|Finder' || echo $$)"

section "parent process chain of this probe"
pid=$$
while ((pid > 1)); do
  ps -o pid=,ppid=,user=,comm= -p "$pid"
  pid="$(ps -o ppid= -p "$pid" | tr -d ' ')"
done

section "installed app"
exe=""
if [[ -d "$APP" ]]; then
  show stat -f '%Su:%Sg %Sp %N' "$APP"
  name="$(/usr/libexec/PlistBuddy -c 'Print :CFBundleExecutable' "$APP/Contents/Info.plist")"
  show /usr/libexec/PlistBuddy -c 'Print :CFBundleIdentifier' "$APP/Contents/Info.plist"
  show /usr/libexec/PlistBuddy -c 'Print :CFBundleShortVersionString' "$APP/Contents/Info.plist"
  echo "CFBundleExecutable: $name"
  exe="$APP/Contents/MacOS/$name"
else
  echo "not present: $APP"
  show find /Applications /Users -maxdepth 4 -iname '*opencode*.app'
fi

section "build capture helper stand-in"
helper=""
cat >"$work/helper.swift" <<'SWIFT'
import CoreGraphics

let arguments = CommandLine.arguments
if arguments.count > 1, let owner = Int(arguments[1]) {
    let list = CGWindowListCopyWindowInfo([.optionAll], kCGNullWindowID) as? [[String: Any]]
    let owned = list?.filter { ($0[kCGWindowOwnerPID as String] as? Int) == owner }
    let onScreen = owned?.filter { ($0[kCGWindowIsOnscreen as String] as? Bool) == true }
    print("window list readable: \(list != nil), windows: \(owned?.count ?? 0), on screen: \(onScreen?.count ?? 0)")
} else {
    print("CGPreflightScreenCaptureAccess: \(CGPreflightScreenCaptureAccess())")
}
SWIFT
if xcode-select -p >/dev/null 2>&1; then
  show xcrun swiftc -o "$work/helper" "$work/helper.swift"
  if [[ -x "$work/helper" ]]; then
    chmod 755 "$work/helper"
    helper="$work/helper"
  fi
else
  echo "no developer tools selected; the permission preflight cannot run"
fi

section "create temporary account"
password="$(openssl rand -base64 24)"
created=1
sysadminctl -addUser "$probe_user" -password "$password" -home "/Users/$probe_user" 2>&1
printf '(exit %d)\n' "$?"
unset password
probe_uid="$(id -u "$probe_user")" || exit 1
echo "account $probe_user has uid $probe_uid"
show createhomedir -c -u "$probe_user"
show stat -f '%Su:%Sg %Sp %N' "/Users/$probe_user"
show as_probe_user id

section "second-user app launch"
if [[ -n "$exe" && -x "$exe" ]]; then
  # Start from a directory the temporary account can read.
  cd "/Users/$probe_user" || cd / || exit 1
  printf '$ launchctl asuser %s sudo -u %s -H %s\n' "$probe_uid" "$probe_user" "$exe"
  as_probe_user "$exe" >"$work/app.log" 2>&1 &
  launcher=$!
  sleep 2
  app_pid="$(pgrep -U "$probe_uid" -f "^$exe" | head -n 1)"
  echo "app process after 2s: ${app_pid:-none}"
  sleep "$SURVIVE_SECONDS"
  if [[ -n "$app_pid" ]] && kill -0 "$app_pid" 2>/dev/null; then
    echo "RESULT app process $app_pid still alive after more than ${SURVIVE_SECONDS}s"
    show ps -o pid=,ppid=,user=,etime=,comm= -p "$app_pid"
  else
    echo "RESULT app process did not survive ${SURVIVE_SECONDS}s"
    if ! kill -0 "$launcher" 2>/dev/null; then
      wait "$launcher"
      echo "launcher exit: $?"
    fi
  fi
  section "processes of the temporary account"
  ps -o pid=,ppid=,etime=,comm= -U "$probe_uid"
  section "window and GUI session evidence"
  printf 'gui domain: '
  if launchctl print "gui/$probe_uid" >/dev/null 2>&1; then echo "present"; else echo "absent"; fi
  printf 'user domain: '
  if launchctl print "user/$probe_uid" >/dev/null 2>&1; then echo "present"; else echo "absent"; fi
  if [[ -n "$helper" && -n "${app_pid:-}" ]]; then
    echo "-- asked as the temporary account"
    bounded 20 launchctl asuser "$probe_uid" sudo -u "$probe_user" -H "$helper" "$app_pid"
    if [[ -n "$runner_user" ]]; then
      echo "-- asked as the runner user"
      bounded 20 sudo -u "$runner_user" -H "$helper" "$app_pid"
    fi
  fi
  section "app output (first 30 lines)"
  head -n 30 "$work/app.log"
else
  echo "RESULT app launch not attempted: no bundle executable"
fi

section "screen capture permission"
cd / || exit 1
capture_as() {
  local label="$1" user="$2" uid dir
  shift 2
  uid="$(id -u "$user")"
  dir="$work/shot-$label"
  mkdir -p "$dir"
  chown "$user" "$dir"
  echo "-- as $label ($user, uid $uid)"
  if [[ -n "$helper" ]]; then
    bounded 20 "$@" "$helper"
  fi
  bounded 20 "$@" /usr/sbin/screencapture -x "$dir/shot.png"
  if [[ -f "$dir/shot.png" ]]; then
    show stat -f '%z bytes' "$dir/shot.png"
    show sips -g pixelWidth -g pixelHeight "$dir/shot.png"
    rm -f -- "$dir/shot.png"
  else
    echo "no image file written"
  fi
}
capture_as root root env
if [[ -n "$runner_user" ]]; then
  capture_as runner "$runner_user" sudo -u "$runner_user" -H
fi
capture_as temporary "$probe_user" launchctl asuser "$probe_uid" sudo -u "$probe_user" -H

section "recorded screen capture grants (read only)"
show sqlite3 -readonly "$TCC_DB" \
  "select client, client_type, auth_value from access where service='kTCCServiceScreenCapture';"
