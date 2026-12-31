#!/bin/bash
# Guest-only spike probe for helper-attributed ScreenCapture consent and capture.
#
# Runs only inside the disposable macOS guest selected by the guarded VM runner.
# It exercises negative controls first, then a grant-absent refusal, then a
# helper-only ScreenCapture grant through System Settings driven by scripted
# System Events automation (not a live operator; real operator consent without
# automation permissions remains unproven), helper-attributed capture of the
# candidate's real window, and cleanup/revocation. Because the acceptance
# criterion requires explicit helper-specific consent without an automation
# grant, the probe reports NO-GO for that criterion and exits nonzero even when
# the capture, refusal, attribution, geometry, and cleanup checks pass. It
# never edits TCC or uses an inherited automation grant for capture. The
# console account is temporarily demoted to a standard account; an ephemeral
# operator admin credential is fed over console-UID osascript stdin and then
# typed by System Events as synthetic keystrokes into the console GUI session's
# authorization sheet only while the OpenCode candidate process is stopped and
# verified absent (not a live operator or separate-session credential route).
set -u

usage() {
    cat <<'EOF'
usage: helper-attributed-capture-probe.sh <helper-attributed-capture.m> <helper-attributed-capture-Info.plist>
EOF
}

if [ "$#" -ne 2 ]; then
    usage >&2
    exit 2
fi

SOURCE_M="$1"
SOURCE_PLIST="$2"

BUNDLE_ID="org.ocfleet.spike.helper-attributed-capture"
RUN_TAG=$(openssl rand -hex 4 2>/dev/null || printf '%04x%04x' "$RANDOM" "$RANDOM")
BUNDLE_NAME="HelperAttributedCapture-$RUN_TAG.app"
CHECKBOX_NAME="${BUNDLE_NAME%.app}"
EXECUTABLE_NAME="helper-attributed-capture"
SPIKE_ROOT="/Library/Application Support/ocfleet-capture-spike"
APP="$SPIKE_ROOT/$BUNDLE_NAME"
HELPER_BIN="$APP/Contents/MacOS/$EXECUTABLE_NAME"
OUTPUT_DIR="$SPIKE_ROOT/output"
CHANNEL_DIR="$SPIKE_ROOT/channel"
CHANNEL_SOCKET="$CHANNEL_DIR/channel.sock"
CANDIDATE_APP="/Applications/OpenCode.app"
CANDIDATE_BIN="$CANDIDATE_APP/Contents/MacOS/OpenCode"
TCC_DB="/Library/Application Support/com.apple.TCC/TCC.db"
LSREGISTER="/System/Library/Frameworks/CoreServices.framework/Frameworks/LaunchServices.framework/Support/lsregister"
DAEMON_LABEL="org.ocfleet.spike.helper-attributed-capture.probe.$RUN_TAG"
DAEMON_PLIST="/Library/LaunchDaemons/$DAEMON_LABEL.plist"

LOCK_DIR="/var/db/ocfleet-helper-probe.lock"
BACKUP_ROOT="/var/db/ocfleet-helper-probe-backup-$RUN_TAG"
WORK=""
SUDO_BACKUP_DIR=""
PROBE_DIR=""
CONSOLE_USER=""
CONSOLE_UID=""
HUSER="ocfleetspike$RUN_TAG"
HGROUP="ocfleetspikeg$RUN_TAG"
OPUSER="ocfleetop$RUN_TAG"
OPERATOR_PASSWORD=""
HELPER_UID=""
CAND_PID=""
ACTIVE_SERVER_PID=""
SERVER_LABEL_SEQ=0
HELPER_INSTALLED=0
SUDO_DISABLED=0
CANDIDATE_LAUNCHED=0
CANDIDATE_LAUNCH_SEQ=0
CANDIDATE_ACTIVE_TOKEN=""
CANDIDATE_ACTIVE_PGID=""
CANDIDATE_LAUNCH_PID=""
CANDIDATE_LAUNCH_TOKENS=""
CLEANUP_OK=1
CLEANUP_DONE=0
OWNERSHIP_ACQUIRED=0
LOCK_OWNED=0
WORK_OWNED=0
BACKUP_OWNED=0
SPIKE_ROOT_OWNED=0
PROBE_DIR_OWNED=0
HUSER_CREATED=0
HGROUP_CREATED=0
OPUSER_CREATED=0
DAEMON_PLIST_OWNED=0
DAEMON_JOB_LOADED=0
UI_OPENED=0
CONSENT_REQUESTED=0
CONSENT_ALERT_PID=""
CONSENT_ALERT_START=""
SETTINGS_PID=""
SETTINGS_START=""
SETTINGS_LAUNCH_TOKEN=""
SETTINGS_LAUNCH_SEQ=0
REGRESSION_FOREIGN_SETTINGS_PID=""
REGRESSION_FOREIGN_SETTINGS_START=""
REGRESSION_FOREIGN_SETTINGS_TOKEN=""
CANDIDATE_ADMIN_BASELINE=0
CANDIDATE_DEMOTED=0
CANDIDATE_SHELL_BASELINE=""
BASELINE_SUDO_STATUS=1
BASELINE_SUDO_OUT=""
BASELINE_VISUDO_STATUS=1
PINNED_EXE_SHA=""
PINNED_CDHASH=""
NONCE=""
NONCE_FILE=""
HELPER_NONCE_FILE=""
LAST_HELPER_EXIT=1
LAST_HELPER_OUTPUT=""
LAST_SERVER_EXIT=1

log() {
    printf 'probe: %s\n' "$*"
}

flat() {
    tr '\n' ' ' | sed 's/[[:space:]]*$//'
}

die() {
    printf 'probe: FAIL: %s\n' "$*" >&2
    exit 1
}

run_as_console() {
    launchctl asuser "$CONSOLE_UID" sudo -u "$CONSOLE_USER" -H "$@"
}

run_as_console_quiet() {
    launchctl asuser "$CONSOLE_UID" sudo -u "$CONSOLE_USER" -H "$@" >/dev/null 2>&1
}

run_as_helper() {
    launchctl asuser "$CONSOLE_UID" sudo -u "$HUSER" -H "$@"
}

require_file() {
    [ -f "$1" ] || die "missing file: $1"
}

require_grep() {
    local file="$1" pattern="$2" message="$3"
    if ! grep -q -- "$pattern" "$file"; then
        die "$message (pattern '$pattern' absent from $file)"
    fi
}

remove_tree() {
    local target="$1"
    [ -n "$target" ] || return 0
    [ -e "$target" ] || [ -L "$target" ] || return 0
    chmod -R u+w "$target" 2>/dev/null || true
    rm -rf "$target" 2>/dev/null || true
}

sudoers_snapshot() {
    {
        shasum -a 256 /etc/sudoers 2>/dev/null
        local f
        for f in /etc/sudoers.d/*; do
            [ -f "$f" ] && shasum -a 256 "$f"
        done
    } | sort
}

backup_sudoers_dropins() {
    SUDO_BACKUP_DIR="$BACKUP_ROOT"
    [ ! -e "$SUDO_BACKUP_DIR" ] || die "sudoers backup directory already exists: $SUDO_BACKUP_DIR"
    mkdir "$SUDO_BACKUP_DIR" || die "cannot create sudoers backup dir"
    chmod 700 "$SUDO_BACKUP_DIR" || die "cannot protect sudoers backup dir"
    BACKUP_OWNED=1
    : > "$SUDO_BACKUP_DIR/manifest.txt" || die "cannot create sudoers backup manifest"
    local f base
    for f in /etc/sudoers.d/*; do
        [ -f "$f" ] || continue
        if grep -Eq "^[[:space:]]*$CONSOLE_USER([[:space:]]|,).*NOPASSWD" "$f"; then
            base=$(basename "$f")
            cp -p "$f" "$SUDO_BACKUP_DIR/$base" || die "cannot back up sudoers drop-in: $base"
            printf '%s|%s\n' "$base" "$f" >> "$SUDO_BACKUP_DIR/manifest.txt" || die "cannot record sudoers drop-in: $base"
            mv "$f" "$SUDO_BACKUP_DIR/moved-$base" || die "cannot disable candidate sudoers drop-in: $base"
            SUDO_DISABLED=1
        fi
    done
}

restore_sudoers_dropins() {
    [ "$SUDO_DISABLED" -eq 1 ] || return 0
    local ok=1 f base orig
    for f in "$SUDO_BACKUP_DIR"/*; do
        [ -f "$f" ] || continue
        base=$(basename "$f")
        case "$base" in
            moved-*)
                orig=${base#moved-}
                cp -p "$f" "/etc/sudoers.d/$orig" || ok=0
                ;;
        esac
    done
    if [ "$ok" -eq 1 ]; then
        SUDO_DISABLED=0
        return 0
    fi
    return 1
}

tcc_screen_rows() {
    sqlite3 -readonly "$TCC_DB" \
        "SELECT service||'|'||client||'|'||client_type||'|'||auth_value||'|'||auth_reason FROM access WHERE service='kTCCServiceScreenCapture' ORDER BY client,client_type;" 2>/dev/null
}

tcc_helper_rows_exact() {
    sqlite3 -readonly "$TCC_DB" \
        "SELECT service||'|'||client||'|'||client_type||'|'||auth_value||'|'||auth_reason FROM access WHERE service='kTCCServiceScreenCapture' AND client IN ('$APP','$BUNDLE_ID','$HELPER_BIN') ORDER BY client,client_type;" 2>/dev/null
}

tcc_screen_grants() {
    sqlite3 -readonly "$TCC_DB" \
        "SELECT client||'|'||client_type||'|'||auth_value FROM access WHERE service='kTCCServiceScreenCapture' AND auth_value=2 ORDER BY client,client_type;" 2>/dev/null
}

tcc_helper_has_grant() {
    tcc_helper_rows_exact | awk -F'|' '$4 == 2 { found = 1 } END { exit found ? 0 : 1 }'
}

decode_kcpassword() {
    local hex key b kb c i=0 out=""
    hex=$(/usr/bin/od -An -tx1 /etc/kcpassword 2>/dev/null | /usr/bin/tr -d ' \n')
    [ -n "$hex" ] || return 1
    # macOS kcpassword XORs the login password with the first 11 bytes of this key.
    key="7d895223d2bcddeaa3b91f"
    [ "${#key}" -eq 22 ] || return 1
    while [ $((i * 2)) -lt ${#hex} ]; do
        b=$((16#${hex:$((i * 2)):2}))
        kb=$((16#${key:$(((i % 11) * 2)):2}))
        c=$((b ^ kb))
        [ "$c" -eq 0 ] && break
        out="$out$(printf "\\$(printf '%03o' "$c")")"
        i=$((i + 1))
    done
    printf '%s' "$out"
}

verify_helper_integrity() {
    [ -x "$HELPER_BIN" ] || die "helper executable missing"
    local sha cdhash ident
    sha=$(shasum -a 256 "$HELPER_BIN" | awk '{print $1}')
    [ "$sha" = "$PINNED_EXE_SHA" ] || die "helper executable digest changed: $sha"
    codesign --verify --deep --strict "$APP" >/dev/null 2>&1 || die "helper bundle signature invalid"
    cdhash=$(codesign -dv --verbose=4 "$APP" 2>&1 | sed -n 's/^CDHash=//p' | head -1)
    [ -n "$PINNED_CDHASH" ] && [ "$cdhash" = "$PINNED_CDHASH" ] || die "helper CDHash changed: $cdhash"
    ident=$(codesign -dv --verbose=4 "$APP" 2>&1 | sed -n 's/^Identifier=//p' | head -1)
    [ "$ident" = "$BUNDLE_ID" ] || die "helper signing identifier mismatch: $ident"
    log "verify helper signature=valid identifier=$ident cdhash=$cdhash executable_sha256=$sha"
}

helper_output_for() {
    local name="$1"
    printf '%s/out/%s.out' "$OUTPUT_DIR" "$name"
}

run_helper_daemon() {
    local name="$1"
    shift
    verify_helper_integrity
    local out
    out=$(helper_output_for "$name")
    rm -f "$out"
    SERVER_LABEL_SEQ=$((SERVER_LABEL_SEQ + 1))
    local args=""
    local arg
    for arg in "$@"; do
        args="$args<string>$arg</string>"
    done
    DAEMON_PLIST_OWNED=1
    cat > "$DAEMON_PLIST" <<EOF
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>Label</key><string>$DAEMON_LABEL</string>
  <key>ProgramArguments</key>
  <array>
    <string>/bin/launchctl</string>
    <string>asuser</string>
    <string>$CONSOLE_UID</string>
    <string>/usr/bin/sudo</string>
    <string>-n</string>
    <string>-u</string>
    <string>$HUSER</string>
    <string>-H</string>
    <string>$HELPER_BIN</string>
    $args
    <string>--output</string>
    <string>$out</string>
  </array>
  <key>RunAtLoad</key><false/>
  <key>ThrottleInterval</key><integer>0</integer>
  <key>StandardOutPath</key><string>$WORK/daemon-stdout-$name.log</string>
  <key>StandardErrorPath</key><string>$WORK/daemon-stderr-$name.log</string>
</dict>
</plist>
EOF
    chown root:wheel "$DAEMON_PLIST" || die "cannot chown daemon plist"
    chmod 644 "$DAEMON_PLIST" || die "cannot chmod daemon plist"
    if [ "$DAEMON_JOB_LOADED" -eq 1 ]; then
        launchctl bootout "system/$DAEMON_LABEL" >/dev/null 2>&1 || true
        DAEMON_JOB_LOADED=0
    fi
    rm -f "$WORK/daemon-stdout-$name.log" "$WORK/daemon-stderr-$name.log"
    DAEMON_JOB_LOADED=1
    launchctl bootstrap system "$DAEMON_PLIST" || die "cannot bootstrap helper daemon job $name"
    launchctl kickstart -p "system/$DAEMON_LABEL" >/dev/null 2>&1 || true
    local i printout rc
    for i in $(seq 1 150); do
        if grep -q '^status=' "$out" 2>/dev/null; then
            break
        fi
        printout=$(launchctl print "system/$DAEMON_LABEL" 2>&1)
        if printf '%s\n' "$printout" | grep -q 'state = not running' && printf '%s\n' "$printout" | grep -q 'runs = 1'; then
            break
        fi
        sleep 0.2
    done
    printout=$(launchctl print "system/$DAEMON_LABEL" 2>&1)
    printf '%s\n' "$printout" > "$WORK/daemon-print-$name.out"
    rc=$(printf '%s\n' "$printout" | sed -n 's/^[[:space:]]*last exit code = //p' | tail -1)
    if [ -z "$rc" ]; then
        printf '%s\n' "$printout" >&2
        cat "$WORK/daemon-stderr-$name.log" >&2 2>/dev/null || true
        launchctl bootout "system/$DAEMON_LABEL" >/dev/null 2>&1 || true
        DAEMON_JOB_LOADED=0
        die "helper daemon job $name produced no exit code"
    fi
    launchctl bootout "system/$DAEMON_LABEL" >/dev/null 2>&1 || true
    if launchctl print "system/$DAEMON_LABEL" >/dev/null 2>&1; then
        die "helper daemon job $name remained loaded"
    fi
    DAEMON_JOB_LOADED=0
    if [ ! -f "$out" ]; then
        printf '%s\n' "$printout" >&2
        log "daemon job=$name state=$(printf '%s\n' "$printout" | sed -n 's/^[[:space:]]*state = //p' | head -1) last_exit=$rc"
        if [ -f "$WORK/daemon-stderr-$name.log" ]; then
            log "daemon stderr: $(flat < "$WORK/daemon-stderr-$name.log")"
        fi
        if [ -f "$WORK/daemon-stdout-$name.log" ]; then
            log "daemon stdout: $(flat < "$WORK/daemon-stdout-$name.log")"
        fi
        die "helper daemon job $name produced no output file"
    fi
    log "run helper job=$name exit=$rc output=$(helper_output_for "$name")"
    LAST_HELPER_EXIT="$rc"
    LAST_HELPER_OUTPUT="$out"
}

start_server() {
    local name="$1"
    local socket_path="$2"
    local log_path="$3"
    shift 3
    verify_helper_integrity
    local out="$WORK/server-$name.out"
    rm -f "$socket_path" "$out"
    "$HELPER_BIN" --serve "$socket_path" "$log_path" "$@" --nonce-file "$NONCE_FILE" > "$out" 2>&1 &
    ACTIVE_SERVER_PID=$!
    local i
    for i in $(seq 1 100); do
        if grep -q '^status=ready' "$out" 2>/dev/null && [ -S "$socket_path" ]; then
            log "server=$name ready socket=$socket_path pid=$ACTIVE_SERVER_PID"
            return 0
        fi
        sleep 0.1
    done
    cat "$out" >&2 || true
    die "server $name did not become ready"
}

wait_server() {
    local name="$1"
    local rc
    wait "$ACTIVE_SERVER_PID"
    rc=$?
    ACTIVE_SERVER_PID=""
    log "server=$name exit=$rc"
    grep -q '^status=ok' "$WORK/server-$name.out" 2>/dev/null || {
        cat "$WORK/server-$name.out" >&2 || true
        die "server $name did not report ok"
    }
    LAST_SERVER_EXIT=$rc
}

expect_candidate_denied() {
    local label="$1"
    shift
    local out="$WORK/candidate-deny-$label.out"
    local rc
    run_as_console "$@" > "$out" 2>&1
    rc=$?
    if [ "$rc" -eq 0 ]; then
        cat "$out" >&2 || true
        die "candidate action unexpectedly succeeded: $label"
    fi
    log "negative candidate action=$label exit=$rc result=denied"
}

expect_candidate_denied_with_input() {
    local label="$1"
    local input="$2"
    shift 2
    local out="$WORK/candidate-deny-$label.out"
    local rc
    printf '%s\n' "$input" | run_as_console /usr/bin/perl -e 'alarm 15; exec @ARGV' "$@" > "$out" 2>&1
    rc=$?
    if [ "$rc" -eq 0 ]; then
        cat "$out" >&2 || true
        die "candidate action unexpectedly succeeded: $label"
    fi
    log "negative candidate action=$label exit=$rc result=denied"
}

helper_path_digest() {
    shasum -a 256 "$1" | awk '{print $1}'
}

require_preflight() {
    local file="$1" expected="$2"
    require_grep "$file" "^preflight=$expected\$" "preflight mismatch expected $expected"
}

pid_alive() {
    local pid="$1" stat
    [ -n "$pid" ] || return 1
    stat=$(ps -p "$pid" -o stat= 2>/dev/null | tr -d ' ')
    [ -n "$stat" ] && [ "${stat#Z}" = "$stat" ]
}

process_start_epoch() {
    local pid="$1" lstart start
    lstart=$(ps -p "$pid" -o lstart= 2>/dev/null | sed 's/^[[:space:]]*//;s/[[:space:]]*$//')
    [ -n "$lstart" ] || return 1
    start=$(LC_ALL=C date -j -f "%a %b %d %H:%M:%S %Y" "$lstart" +%s 2>/dev/null) || return 1
    [ -n "$start" ] || return 1
    printf '%s\n' "$start"
}

settings_pids() {
    pgrep -f "System Settings.app/Contents/MacOS/System Settings" 2>/dev/null || true
}

pid_has_env_token() {
    local pid="$1" token="$2"
    [ -n "$pid" ] && [ -n "$token" ] || return 1
    ps eww -p "$pid" 2>/dev/null | grep -F -- "$token" >/dev/null 2>&1
}

settings_pids_for_token() {
    local token="$1" pid
    for pid in $(settings_pids); do
        if pid_has_env_token "$pid" "$token"; then
            printf '%s\n' "$pid"
        fi
    done
}

verify_settings_pid_owned() {
    [ -n "${SETTINGS_PID:-}" ] && [ -n "${SETTINGS_START:-}" ] && [ -n "${SETTINGS_LAUNCH_TOKEN:-}" ] || return 1
    pid_alive "$SETTINGS_PID" || return 1
    ps -p "$SETTINGS_PID" -o command= 2>/dev/null | grep -Fq "System Settings.app/Contents/MacOS/System Settings" || return 1
    pid_has_env_token "$SETTINGS_PID" "$SETTINGS_LAUNCH_TOKEN" || return 1
    local start
    start=$(process_start_epoch "$SETTINGS_PID" || true)
    [ -n "$start" ] && [ "$start" = "$SETTINGS_START" ]
}

require_owned_settings_pid() {
    case "${SETTINGS_PID:-}" in
        ''|*[!0-9]*) return 1 ;;
    esac
    verify_settings_pid_owned
}

verify_consent_alert_owned() {
    [ -n "${CONSENT_ALERT_PID:-}" ] && [ -n "${CONSENT_ALERT_START:-}" ] || return 1
    pid_alive "$CONSENT_ALERT_PID" || return 1
    ps -p "$CONSENT_ALERT_PID" -o command= 2>/dev/null | grep -Fq "universalAccessAuthWarn" || return 1
    local start
    start=$(process_start_epoch "$CONSENT_ALERT_PID" || true)
    [ -n "$start" ] && [ "$start" = "$CONSENT_ALERT_START" ]
}

claim_settings_owned() {
    local marker="$1" attempts="${2:-100}" i pids count pid start
    if [ -z "${SETTINGS_LAUNCH_TOKEN:-}" ]; then
        log "ui_ownership app=settings verified=0 reason=missing_launch_token"
        return 1
    fi
    for i in $(seq 1 "$attempts"); do
        pids=$(settings_pids_for_token "$SETTINGS_LAUNCH_TOKEN")
        count=$(printf '%s\n' "$pids" | awk 'NF {n++} END {print n+0}')
        if [ "$count" -eq 1 ]; then
            pid="$pids"
            start=$(process_start_epoch "$pid" || true)
            if [ -n "$start" ] && [ "$start" -ge "$marker" ] && \
                ps -p "$pid" -o command= 2>/dev/null | grep -Fq "System Settings.app/Contents/MacOS/System Settings"; then
                SETTINGS_PID="$pid"
                SETTINGS_START="$start"
                log "ui_ownership app=settings pid=$pid start_epoch=$start open_marker=$marker verified=1 method=launch_token"
                return 0
            fi
            log "ui_ownership app=settings pid=$pid start_epoch=${start:-unknown} open_marker=$marker verified=0 reason=launch_token_identity_mismatch"
            return 1
        fi
        if [ "$count" -gt 1 ]; then
            log "ui_ownership app=settings pids=$(printf '%s' "$pids" | tr '\n' ',') verified=0 reason=multiple_launch_token_processes"
            return 1
        fi
        sleep 0.2
    done
    log "ui_ownership app=settings verified=0 reason=launch_token_not_observed"
    return 1
}

open_settings_pane_owned() {
    local url="$1"
    if [ -n "${SETTINGS_PID:-}" ]; then
        if ! pid_alive "$SETTINGS_PID"; then
            SETTINGS_PID=""
            SETTINGS_START=""
            SETTINGS_LAUNCH_TOKEN=""
            UI_OPENED=0
        elif ! verify_settings_pid_owned; then
            log "ui_open app=settings pid=$SETTINGS_PID owned=0 reason=identity_changed signalled=0"
            return 1
        else
            run_as_console_quiet /usr/bin/open "$url" || true
            if ! verify_settings_pid_owned; then
                log "ui_open app=settings pid=$SETTINGS_PID owned=0 reason=identity_changed_after_reuse signalled=0"
                return 1
            fi
            log "ui_open app=settings pid=$SETTINGS_PID owned=1 reused=1"
            return 0
        fi
    fi
    local existing marker
    existing=$(settings_pids)
    if [ -n "$existing" ]; then
        log "ui_open app=settings refused=1 reason=existing_process pids=$(printf '%s' "$existing" | tr '\n' ',') owned=0 signalled=0"
        return 1
    fi
    SETTINGS_LAUNCH_SEQ=$((SETTINGS_LAUNCH_SEQ + 1))
    SETTINGS_LAUNCH_TOKEN="ocfleet-probe-settings-$RUN_TAG-$SETTINGS_LAUNCH_SEQ"
    SETTINGS_PID=""
    SETTINGS_START=""
    UI_OPENED=1
    marker=$(date +%s)
    if ! run_as_console /usr/bin/open -n --env "OCFLEET_PROBE_SETTINGS_TOKEN=$SETTINGS_LAUNCH_TOKEN" -a "System Settings" "$url" > "$WORK/open-settings.out" 2>&1; then
        log "ui_open app=settings failed=1 reason=open_command_failed owned=0 signalled=0"
        return 1
    fi
    if ! claim_settings_owned "$marker"; then
        log "ui_open app=settings owned=0 reason=ownership_unverified signalled=0"
        return 1
    fi
    log "ui_open app=settings pid=$SETTINGS_PID owned=1 opened=1 method=launch_token"
    return 0
}

collect_attribution() {
    local stage="$1" seconds="$2" require_ws="${3:-0}" required_pid="${4:-}"
    local raw="$WORK/tccd-$stage-raw.log"
    local excerpt="$WORK/tccd-$stage-excerpt.log"
    local ws="$WORK/windowserver-$stage.log"
    /usr/bin/log show --last "${seconds}s" --style compact --predicate 'process == "tccd" OR process == "WindowServer"' > "$raw" 2>/dev/null || true
    grep -F "$BUNDLE_ID" "$raw" | grep -E 'AUTHREQ_SUBJECT|AUTHREQ_ATTRIBUTION|static code for|checking access for accessor' > "$excerpt" 2>/dev/null || true
    log "attribution stage=$stage excerpt_lines=$(wc -l < "$excerpt" | tr -d ' ')"
    local source_excerpt="$excerpt"
    if [ -n "$required_pid" ]; then
        local pid_excerpt="$WORK/tccd-$stage-pid-excerpt.log"
        grep -F "pid=$required_pid," "$excerpt" > "$pid_excerpt" 2>/dev/null || true
        local pid_lines
        pid_lines=$(wc -l < "$pid_excerpt" | tr -d ' ')
        log "attribution stage=$stage pid_excerpt_lines=$pid_lines required_pid=$required_pid"
        if [ "$pid_lines" -gt 0 ]; then
            source_excerpt="$pid_excerpt"
        else
            log "attribution stage=$stage required_pid_lines=0 excerpt_label=historical"
        fi
    fi
    local i=0
    while IFS= read -r line; do
        i=$((i + 1))
        [ "$i" -le 8 ] || break
        if [ -n "$required_pid" ] && [ "$source_excerpt" = "$excerpt" ]; then
            log "attribution[$stage][historical] $line"
        else
            log "attribution[$stage] $line"
        fi
    done < "$source_excerpt"
    grep -F 'AUTHREQ_SUBJECT' "$excerpt" | grep -F "subject=$BUNDLE_ID" >/dev/null || die "missing helper tccd subject attribution at stage $stage"
    grep -F 'AUTHREQ_ATTRIBUTION' "$excerpt" | grep -F "identifier=$BUNDLE_ID" | grep -F "euid=$HELPER_UID" | grep -F "binary_path=$HELPER_BIN" >/dev/null || die "missing helper tccd process attribution at stage $stage"
    if [ -n "$required_pid" ]; then
        grep -F "$BUNDLE_ID" "$raw" | grep -F 'checking access for accessor' \
            | grep -F "accessor TCCDProcess: identifier=$BUNDLE_ID, pid=$required_pid," \
            | grep -F "euid=$HELPER_UID" | grep -F "binary_path=$HELPER_BIN" > "$ws" 2>/dev/null || true
    else
        grep -F "$BUNDLE_ID" "$raw" | grep -F 'checking access for accessor' | grep -F "euid=$HELPER_UID" > "$ws" 2>/dev/null || true
    fi
    local ws_count
    ws_count=$(wc -l < "$ws" | tr -d ' ')
    log "attribution stage=$stage window_server_accessor_matches=$ws_count required_pid=${required_pid:-any}"
    if [ -n "$required_pid" ]; then
        log "attribution stage=$stage window_server_accessor_pid=$required_pid matches=$ws_count"
    fi
    if [ "$ws_count" -gt 0 ]; then
        log "attribution[$stage] windowserver $(head -1 "$ws")"
    fi
    if [ "$require_ws" -eq 1 ] && [ "$ws_count" -eq 0 ]; then
        if [ -n "$required_pid" ]; then
            die "missing WindowServer accessor attribution for capture helper pid $required_pid at stage $stage"
        fi
        die "missing WindowServer accessor attribution for helper at stage $stage"
    fi
}

settings_checkboxes() {
    require_owned_settings_pid || return 1
    run_as_console /usr/bin/osascript <<EOF 2>/dev/null
tell application "System Events"
  set targetPID to $SETTINGS_PID
  set matchingProcs to (every application process whose unix id is targetPID)
  if (count of matchingProcs) is not 1 then return ""
  set targetProc to item 1 of matchingProcs
  if ((name of targetProc) as text) is not "System Settings" then return ""
  try
    tell targetProc
      set outputText to ""
      if (count of windows) is 0 then return ""
      set warmup to entire contents of window 1
      delay 0.3
      set allElements to entire contents of window 1
      repeat with e in allElements
        try
          if (role of e as text) is "AXCheckBox" then
            set outputText to outputText & (name of e as text) & "=" & ((value of e as text) as text) & linefeed
          end if
        end try
      end repeat
      return outputText
    end tell
  end try
  return ""
end tell
EOF
}

inspect_sheet() {
    local out="$1"
    if ! require_owned_settings_pid; then
        printf 'ERROR:target_unverified pid=%s\n' "${SETTINGS_PID:-none}" > "$out"
        return 1
    fi
    run_as_console /usr/bin/osascript > "$out" 2>&1 <<EOF
tell application "System Events"
  set targetPID to $SETTINGS_PID
  set matchingProcs to (every application process whose unix id is targetPID)
  if (count of matchingProcs) is not 1 then return "ERROR:target_pid_ambiguous"
  set targetProc to item 1 of matchingProcs
  if ((name of targetProc) as text) is not "System Settings" then return "ERROR:target_pid_name_mismatch"
  try
    tell targetProc
      if (count of windows) is 0 then return "NO_WINDOW"
      if (count of sheets of window 1) is 0 then return "NO_SHEET"
      set t to ""
      repeat with s in (every static text of sheet 1 of window 1)
        set t to t & (value of s as text) & "|"
      end repeat
      set b to ""
      repeat with btn in (every button of sheet 1 of window 1)
        set b to b & (name of btn as text) & "|"
      end repeat
      return t & "BUTTONS:" & b
    end tell
  on error errMsg
    return "ERROR:" & errMsg
  end try
end tell
EOF
}

submit_operator_auth() {
    local out="$1"
    local op_user="$OPUSER"
    local op_pass="$OPERATOR_PASSWORD"
    if [ -z "$op_user" ] || [ -z "$op_pass" ]; then
        log "operator_auth credential=missing"
        return 1
    fi
    if ! operator_auth_route_clear; then
        log "operator_auth refused candidate_processes_present=$(candidate_matching_pids | tr '\n' ',')"
        return 1
    fi
    if ! require_owned_settings_pid; then
        log "operator_auth refused reason=settings_target_unverified pid=${SETTINGS_PID:-none} sheet_expected=privacy_authorization"
        return 1
    fi
    local target_pid="$SETTINGS_PID"
    local escaped_user escaped_pass
    escaped_user=$(printf '%s' "$op_user" | sed 's/\\/\\\\/g; s/"/\\"/g')
    escaped_pass=$(printf '%s' "$op_pass" | sed 's/\\/\\\\/g; s/"/\\"/g')
    log "operator_auth credential_source=ephemeral-operator-admin printed=0 candidate_processes=0 candidate_stopped=1 route=console_uid_osascript_stdin system_events_synthetic_keystrokes=1 target_pid=$target_pid target_owned=1 sheet_expected=privacy_authorization pid_bound=1"
    # Feed the AppleScript through a root-shell builtin printf pipeline so the
    # credential is not written to a temp file, process arguments, or env; it
    # exists transiently in root-shell memory and the osascript stdin stream,
    # and System Events then sends it as synthetic keystroke events into the
    # console GUI session's authorization fields while the candidate is
    # stopped and verified absent. The script resolves System Settings by its
    # verified unix PID (never by process name), requires the expected Privacy
    # authorization sheet and exactly two fields, and aborts before entering
    # any credential if the target is ambiguous or changes.
    {
        printf '%s\n' 'tell application "System Events"'
        printf '  set targetPID to %s\n' "$target_pid"
        printf '%s\n' '  set matchingProcs to (every application process whose unix id is targetPID)'
        printf '%s\n' '  if (count of matchingProcs) is not 1 then error "target_pid_ambiguous count=" & (count of matchingProcs)'
        printf '%s\n' '  set targetProc to item 1 of matchingProcs'
        printf '%s\n' '  if ((name of targetProc) as text) is not "System Settings" then error "target_pid_name_mismatch"'
        printf '%s\n' '  tell targetProc'
        printf '%s\n' '    set frontmost to true'
        printf '%s\n' '    if (count of windows) is not 1 then error "expected_single_window count=" & (count of windows)'
        printf '%s\n' '    if (count of sheets of window 1) is not 1 then error "expected_single_sheet count=" & (count of sheets of window 1)'
        printf '%s\n' '    set targetSheet to sheet 1 of window 1'
        printf '%s\n' '    set warm to entire contents of targetSheet'
        printf '%s\n' '    delay 0.5'
        printf '%s\n' '    if (unix id of targetProc) is not targetPID then error "target_pid_changed_after_warm"'
        printf '%s\n' '    if ((name of targetProc) as text) is not "System Settings" then error "target_name_changed_after_warm"'
        printf '%s\n' '    if (count of windows of targetProc) is not 1 then error "expected_single_window_after_warm"'
        printf '%s\n' '    if (count of sheets of window 1 of targetProc) is not 1 then error "expected_single_sheet_after_warm"'
        printf '%s\n' '    set targetSheet to sheet 1 of window 1 of targetProc'
        printf '%s\n' '    set sheetText to ""'
        printf '%s\n' '    repeat with s in (every static text of targetSheet)'
        printf '%s\n' '      try'
        printf '%s\n' '        set sheetText to sheetText & (value of s as text) & "|"'
        printf '%s\n' '      end try'
        printf '%s\n' '    end repeat'
        printf '%s\n' '    if not (sheetText contains "Privacy") then error "target_sheet_not_privacy_authorization text=" & sheetText'
        printf '%s\n' '    set sheetButtonNames to ""'
        printf '%s\n' '    repeat with b in (every button of targetSheet)'
        printf '%s\n' '      try'
        printf '%s\n' '        set sheetButtonNames to sheetButtonNames & (name of b as text) & "|"'
        printf '%s\n' '      end try'
        printf '%s\n' '    end repeat'
        printf '%s\n' '    if not (sheetButtonNames contains "Modify Settings") then error "target_sheet_missing_modify_button buttons=" & sheetButtonNames'
        printf '%s\n' '    set sheetEls to entire contents of targetSheet'
        printf '%s\n' '    set fieldEls to {}'
        printf '%s\n' '    set rolesText to ""'
        printf '%s\n' '    set namesText to ""'
        printf '%s\n' '    repeat with e in sheetEls'
        printf '%s\n' '      try'
        printf '%s\n' '        set r to (role of e as text)'
        printf '%s\n' '        if r is "AXTextField" or r is "AXSecureTextField" then'
        printf '%s\n' '          set end of fieldEls to e'
        printf '%s\n' '          set rolesText to rolesText & r & ","'
        printf '%s\n' '          try'
        printf '%s\n' '            set namesText to namesText & (name of e as text) & ","'
        printf '%s\n' '          on error'
        printf '%s\n' '            set namesText to namesText & "<unnamed>,"'
        printf '%s\n' '          end try'
        printf '%s\n' '        end if'
        printf '%s\n' '      end try'
        printf '%s\n' '    end repeat'
        printf '%s\n' '    if (count of fieldEls) is not 2 then error "expected_authorization_fields count=" & (count of fieldEls) & " roles=" & rolesText'
        printf '%s\n' '    if (unix id of targetProc) is not targetPID then error "target_pid_changed_before_credential_entry"'
        printf '%s\n' '    if ((name of targetProc) as text) is not "System Settings" then error "target_name_changed_before_credential_entry"'
        printf '%s\n' '    if (count of windows of targetProc) is not 1 then error "target_window_changed_before_credential_entry"'
        printf '%s\n' '    if (count of sheets of window 1 of targetProc) is not 1 then error "target_sheet_changed_before_credential_entry"'
        printf '%s\n' '    set preEntrySheet to sheet 1 of window 1 of targetProc'
        printf '%s\n' '    set preEntryText to ""'
        printf '%s\n' '    repeat with s in (every static text of preEntrySheet)'
        printf '%s\n' '      try'
        printf '%s\n' '        set preEntryText to preEntryText & (value of s as text) & "|"'
        printf '%s\n' '      end try'
        printf '%s\n' '    end repeat'
        printf '%s\n' '    if not (preEntryText contains "Privacy") then error "target_sheet_changed_before_credential_entry text=" & preEntryText'
        printf '%s\n' '    set preEntryButtons to ""'
        printf '%s\n' '    repeat with b in (every button of preEntrySheet)'
        printf '%s\n' '      try'
        printf '%s\n' '        set preEntryButtons to preEntryButtons & (name of b as text) & "|"'
        printf '%s\n' '      end try'
        printf '%s\n' '    end repeat'
        printf '%s\n' '    if not (preEntryButtons contains "Modify Settings") then error "target_sheet_changed_before_credential_entry buttons=" & preEntryButtons'
        printf '%s\n' '    set userField to item 1 of fieldEls'
        printf '%s\n' '    set passField to item 2 of fieldEls'
        printf '%s\n' '    try'
        printf '%s\n' '      set focused of userField to true'
        printf '%s\n' '    end try'
        printf '%s\n' '    click userField'
        printf '%s\n' '    delay 0.4'
        printf '    keystroke "%s"\n' "$escaped_user"
        printf '%s\n' '    delay 0.4'
        printf '%s\n' '    if (unix id of targetProc) is not targetPID then error "target_pid_changed_before_password"'
        printf '%s\n' '    if ((name of targetProc) as text) is not "System Settings" then error "target_name_changed_before_password"'
        printf '%s\n' '    if (count of windows of targetProc) is not 1 then error "target_window_changed_before_password"'
        printf '%s\n' '    if (count of sheets of window 1 of targetProc) is not 1 then error "target_sheet_changed_before_password"'
        printf '%s\n' '    set prePassSheet to sheet 1 of window 1 of targetProc'
        printf '%s\n' '    set prePassText to ""'
        printf '%s\n' '    repeat with s in (every static text of prePassSheet)'
        printf '%s\n' '      try'
        printf '%s\n' '        set prePassText to prePassText & (value of s as text) & "|"'
        printf '%s\n' '      end try'
        printf '%s\n' '    end repeat'
        printf '%s\n' '    if not (prePassText contains "Privacy") then error "target_sheet_changed_before_password text=" & prePassText'
        printf '%s\n' '    set prePassButtons to ""'
        printf '%s\n' '    repeat with b in (every button of prePassSheet)'
        printf '%s\n' '      try'
        printf '%s\n' '        set prePassButtons to prePassButtons & (name of b as text) & "|"'
        printf '%s\n' '      end try'
        printf '%s\n' '    end repeat'
        printf '%s\n' '    if not (prePassButtons contains "Modify Settings") then error "target_sheet_changed_before_password buttons=" & prePassButtons'
        printf '%s\n' '    try'
        printf '%s\n' '      set focused of passField to true'
        printf '%s\n' '    end try'
        printf '%s\n' '    click passField'
        printf '%s\n' '    delay 0.4'
        printf '    keystroke "%s"\n' "$escaped_pass"
        printf '%s\n' '    delay 0.4'
        printf '%s\n' '    repeat with b in (every button of targetSheet)'
        printf '%s\n' '      try'
        printf '%s\n' '        if (name of b as text) contains "Modify Settings" then'
        printf '%s\n' '          click b'
        printf '%s\n' '          return "clicked_modify_settings fields=" & (count of fieldEls) & " roles=" & rolesText & " names=" & namesText & " target_pid=" & targetPID & " sheet_checked=privacy_authorization"'
        printf '%s\n' '        end if'
        printf '%s\n' '      end try'
        printf '%s\n' '    end repeat'
        printf '%s\n' '    repeat with b in (every button of window 1)'
        printf '%s\n' '      try'
        printf '%s\n' '        if (name of b as text) contains "Modify Settings" then'
        printf '%s\n' '          click b'
        printf '%s\n' '          return "clicked_modify_settings fields=" & (count of fieldEls) & " roles=" & rolesText & " names=" & namesText & " target_pid=" & targetPID & " sheet_checked=privacy_authorization"'
        printf '%s\n' '        end if'
        printf '%s\n' '      end try'
        printf '%s\n' '    end repeat'
        printf '%s\n' '    error "Modify Settings button not found"'
        printf '%s\n' '  end tell'
        printf '%s\n' 'end tell'
    } | run_as_console /usr/bin/osascript > "$out" 2>&1
    local rc=$?
    unset escaped_user escaped_pass op_pass
    return "$rc"
}

revoke_consent_ui() {
    if ! tcc_helper_has_grant; then
        log "revoke_ui already_revoked=1"
        return 0
    fi
    if [ "$HELPER_INSTALLED" -ne 1 ] || [ -z "${CONSOLE_UID:-}" ] || [ -z "$BUNDLE_NAME" ]; then
        log "revoke_ui preconditions=missing"
        return 1
    fi
    log "revoke_ui begin target=$BUNDLE_NAME"
    local pane_url="x-apple.systempreferences:com.apple.preference.security?Privacy_ScreenCapture"
    if ! open_settings_pane_owned "$pane_url"; then
        log "revoke_ui ui_ownership=unverified signalled=0"
        return 1
    fi
    local ready=0 i
    for i in $(seq 1 25); do
        settings_checkboxes > "$WORK/revoke-checkboxes.out" 2>/dev/null || true
        if grep -qx "$CHECKBOX_NAME=1" "$WORK/revoke-checkboxes.out" || grep -qx "$BUNDLE_NAME=1" "$WORK/revoke-checkboxes.out"; then
            ready=1
            break
        fi
        sleep 1
    done
    if [ "$ready" -ne 1 ]; then
        run_as_console_quiet /usr/bin/open "$pane_url" || true
        for i in $(seq 1 15); do
            settings_checkboxes > "$WORK/revoke-checkboxes.out" 2>/dev/null || true
            if grep -qx "$CHECKBOX_NAME=1" "$WORK/revoke-checkboxes.out" || grep -qx "$BUNDLE_NAME=1" "$WORK/revoke-checkboxes.out"; then
                ready=1
                break
            fi
            sleep 1
        done
    fi
    if [ "$ready" -ne 1 ]; then
        log "revoke_ui checkbox_not_found=1"
        return 1
    fi
    log "revoke_ui checkbox_before=1"
    if ! require_owned_settings_pid; then
        log "revoke_ui checkbox_click_failed=1 reason=settings_target_unverified"
        return 1
    fi

    local click_ok=0
    for i in $(seq 1 10); do
        run_as_console /usr/bin/osascript > "$WORK/revoke-click.out" 2>&1 <<EOF
tell application "System Events"
  set targetPID to $SETTINGS_PID
  set matchingProcs to (every application process whose unix id is targetPID)
  if (count of matchingProcs) is not 1 then return "click_error:target_pid_ambiguous"
  set targetProc to item 1 of matchingProcs
  if ((name of targetProc) as text) is not "System Settings" then return "click_error:target_pid_name_mismatch"
  try
    tell targetProc
      set frontmost to true
      if (count of windows) is 0 then return "click_error:no_window"
      set targetBase to "$CHECKBOX_NAME"
      set warm to entire contents of window 1
      delay 0.3
      set allElements to entire contents of window 1
      repeat with e in allElements
        try
          if (role of e as text) is "AXCheckBox" then
            set elementName to (name of e as text)
            if elementName is targetBase or elementName is (targetBase & ".app") then
              click e
              return "clicked_helper_toggle_off"
            end if
          end if
        end try
      end repeat
    end tell
  on error errMsg
    return "click_error:" & errMsg
  end try
  return "notfound"
end tell
EOF
        if grep -q 'clicked_helper_toggle_off' "$WORK/revoke-click.out"; then
            click_ok=1
            break
        fi
        sleep 0.5
    done
    if [ "$click_ok" -ne 1 ]; then
        log "revoke_ui checkbox_click_failed=1"
        return 1
    fi
    log "revoke_ui checkbox_clicked=1"

    local sheet_seen=0
    for i in $(seq 1 30); do
        if ! tcc_helper_has_grant; then
            log "revoke_ui toggle_revoked_directly=1"
            return 0
        fi
        inspect_sheet "$WORK/revoke-sheet-inspect.out" || true
        if grep -q 'Modify Settings' "$WORK/revoke-sheet-inspect.out" && grep -q 'Privacy' "$WORK/revoke-sheet-inspect.out"; then
            sheet_seen=1
            break
        fi
        sleep 0.5
    done
    if [ "$sheet_seen" -ne 1 ]; then
        log "revoke_ui sheet_missing=1"
        return 1
    fi
    log "revoke_ui sheet_present=1"
    if ! submit_operator_auth "$WORK/revoke-auth.out"; then
        log "revoke_ui auth_click_failed=1"
        return 1
    fi
    if ! grep -q 'clicked_modify_settings' "$WORK/revoke-auth.out"; then
        log "revoke_ui auth_click_failed=1"
        return 1
    fi
    log "revoke_ui auth_clicked=1"

    for i in $(seq 1 30); do
        if ! tcc_helper_has_grant; then
            log "revoke_ui status=ok"
            return 0
        fi
        sleep 0.5
    done
    log "revoke_ui status=failed grant_remained=1"
    return 1
}

candidate_matching_pids() {
    ps -axo pid=,uid=,stat=,command= | while read -r pid uid stat cmd; do
        [ -n "${pid:-}" ] || continue
        case "$stat" in Z*) continue ;; esac
        [ "$uid" = "$CONSOLE_UID" ] || continue
        case "$cmd" in
            *"$CANDIDATE_APP/Contents"*|*rune-opencode*|*opencode-cli*)
                printf '%s\n' "$pid"
                ;;
        esac
    done
}

operator_auth_route_clear() {
    [ -z "$(candidate_matching_pids)" ]
}

candidate_owned_pids_for_token() {
    local token="$1" pid uid stat cmd
    ps -axo pid=,uid=,stat=,command= | while read -r pid uid stat cmd; do
        [ -n "${pid:-}" ] || continue
        case "$stat" in Z*) continue ;; esac
        [ "$uid" = "$CONSOLE_UID" ] || continue
        if ps eww -p "$pid" 2>/dev/null | grep -F -- "$token" >/dev/null 2>&1; then
            printf '%s\n' "$pid"
        fi
    done
}

candidate_group_pids() {
    local pgid="$1" pid group stat
    ps -axo pid=,pgid=,stat= | while read -r pid group stat; do
        [ -n "${pid:-}" ] || continue
        case "$stat" in Z*) continue ;; esac
        [ "$group" = "$pgid" ] && printf '%s\n' "$pid"
    done
}

start_candidate_for_probe() {
    local tag="$1"
    CANDIDATE_LAUNCH_SEQ=$((CANDIDATE_LAUNCH_SEQ + 1))
    local token="ocfleet-probe-candidate-$RUN_TAG-$CANDIDATE_LAUNCH_SEQ"
    local pgid_file="$WORK/candidate-pgid-$CANDIDATE_LAUNCH_SEQ"
    local log_file="$WORK/candidate-$tag.log"
    rm -f "$pgid_file" "$log_file"
    /usr/bin/perl -e 'use POSIX (); POSIX::setsid(); open my $fh, ">", $ARGV[0] or die "open"; print $fh getpgrp(), "\n"; close $fh; exec @ARGV[1..$#ARGV] or exit 127;' \
        "$pgid_file" /bin/launchctl asuser "$CONSOLE_UID" /usr/bin/sudo -u "$CONSOLE_USER" -H \
        /usr/bin/env "OCFLEET_PROBE_CANDIDATE_TOKEN=$token" "$CANDIDATE_BIN" > "$log_file" 2>&1 &
    local launcher="$!"
    local i pgid=""
    for i in $(seq 1 50); do
        if [ -s "$pgid_file" ]; then
            pgid=$(tr -d ' \n' < "$pgid_file")
            break
        fi
        sleep 0.1
    done
    [ -n "$pgid" ] || die "candidate launch did not record process group"
    case "$pgid" in
        *[!0-9]*) die "invalid candidate process group: $pgid" ;;
    esac
    CANDIDATE_LAUNCHED=1
    CANDIDATE_ACTIVE_TOKEN="$token"
    CANDIDATE_ACTIVE_PGID="$pgid"
    CANDIDATE_LAUNCH_PID="$launcher"
    CANDIDATE_LAUNCH_TOKENS="$CANDIDATE_LAUNCH_TOKENS $token"
    log "candidate_launch tag=$tag pgid=$pgid launcher_pid=$launcher target=$CANDIDATE_BIN"
}

wait_for_candidate_process() {
    local i p cmd
    CAND_PID=""
    for i in $(seq 1 60); do
        for p in $(candidate_owned_pids_for_token "$CANDIDATE_ACTIVE_TOKEN"); do
            cmd=$(ps -p "$p" -o command= 2>/dev/null || true)
            case "$cmd" in
                "$CANDIDATE_BIN"|"$CANDIDATE_BIN "*)
                    CAND_PID="$p"
                    break 2
                    ;;
            esac
        done
        sleep 0.5
    done
    [ -n "$CAND_PID" ] || die "candidate process did not start"
    log "candidate_pid=$CAND_PID console_uid=$CONSOLE_UID pgid=$CANDIDATE_ACTIVE_PGID"
}

wait_for_candidate_window() {
    local label="$1" i
    WINDOW_READY=0
    for i in $(seq 1 40); do
        run_helper_daemon "candidate-window-poll" --list-windows "$CAND_PID"
        cp "$LAST_HELPER_OUTPUT" "$WORK/candidate-window.out"
        if grep -E '^window id=.* onscreen=1 layer=0 ' "$LAST_HELPER_OUTPUT" >/dev/null 2>&1; then
            WINDOW_READY=1
            log "candidate_window_ready label=$label poll=$i"
            break
        fi
        sleep 1
    done
    [ "$WINDOW_READY" -eq 1 ] || {
        cat "$WORK/candidate-window.out" >&2 || true
        die "candidate on-screen layer-0 window not observed"
    }
    grep '^window id=.* onscreen=1 layer=0 ' "$WORK/candidate-window.out"
}

stop_candidate_processes() {
    local reason="$1"
    if [ -z "${CANDIDATE_ACTIVE_TOKEN:-}" ]; then
        log "candidate_stop reason=$reason already_stopped=1"
        return 0
    fi
    local token="$CANDIDATE_ACTIVE_TOKEN" pgid="$CANDIDATE_ACTIVE_PGID" launcher="$CANDIDATE_LAUNCH_PID"
    local pid i
    log "candidate_stop_begin reason=$reason pgid=$pgid"
    kill -TERM -- "-$pgid" >/dev/null 2>&1 || true
    for pid in $(candidate_owned_pids_for_token "$token"); do
        kill -TERM "$pid" >/dev/null 2>&1 || true
    done
    for i in $(seq 1 30); do
        if [ -z "$(candidate_owned_pids_for_token "$token")" ] && [ -z "$(candidate_group_pids "$pgid")" ]; then
            break
        fi
        sleep 0.2
    done
    if [ -n "$(candidate_owned_pids_for_token "$token")" ] || [ -n "$(candidate_group_pids "$pgid")" ]; then
        kill -KILL -- "-$pgid" >/dev/null 2>&1 || true
        for pid in $(candidate_owned_pids_for_token "$token"); do
            kill -KILL "$pid" >/dev/null 2>&1 || true
        done
        for i in $(seq 1 20); do
            if [ -z "$(candidate_owned_pids_for_token "$token")" ] && [ -z "$(candidate_group_pids "$pgid")" ]; then
                break
            fi
            sleep 0.2
        done
    fi
    local owned_left group_left
    owned_left=$(candidate_owned_pids_for_token "$token" | tr '\n' ',' )
    group_left=$(candidate_group_pids "$pgid" | tr '\n' ',' )
    if [ -n "$owned_left" ] || [ -n "$group_left" ]; then
        log "candidate_stop_failed reason=$reason owned_pids=$owned_left group_pids=$group_left"
        return 1
    fi
    wait "$launcher" >/dev/null 2>&1 || true
    CANDIDATE_ACTIVE_TOKEN=""
    CANDIDATE_ACTIVE_PGID=""
    CANDIDATE_LAUNCH_PID=""
    CAND_PID=""
    log "candidate_stop reason=$reason owned_remaining=0 group_remaining=0"
    return 0
}

inspect_consent_alert() {
    local out="$1"
    run_as_console /usr/bin/osascript > "$out" 2>&1 <<'EOF'
tell application "System Events"
  set targetProcess to process "universalAccessAuthWarn"
  set processId to ((unix id of targetProcess) as text)
  tell targetProcess
    set frontmost to true
    if (count of windows) is 0 then return processId & "|NO_WINDOW"
    return processId & "|" & ((name of every window) as text) & "|" & ((value of every static text of window 1) as text) & "|" & ((name of every button of window 1) as text)
  end tell
end tell
EOF
}

close_consent_prompt() {
    if [ -z "${CONSENT_ALERT_PID:-}" ]; then
        if [ "$CONSENT_REQUESTED" -eq 1 ]; then
            local pids count
            pids=$(pgrep -x universalAccessAuthWarn 2>/dev/null || true)
            count=$(printf '%s\n' "$pids" | awk 'NF {n++} END {print n+0}')
            if [ "$count" -eq 0 ]; then
                log "ui_close app=consent-alert owned=0 no_process=1 signalled=0"
                return 0
            fi
            if [ "$count" -ne 1 ]; then
                log "ui_close app=consent-alert owned=0 pids=$(printf '%s' "$pids" | tr '\n' ',') ownership=unverified reason=multiple_processes signalled=0"
                return 1
            fi
            if inspect_consent_alert "$WORK/cleanup-prompt-inspect.out" \
                && grep -q 'Screen Recording' "$WORK/cleanup-prompt-inspect.out" \
                && grep -qF "$CHECKBOX_NAME" "$WORK/cleanup-prompt-inspect.out" \
                && grep -q 'Open System Settings' "$WORK/cleanup-prompt-inspect.out"; then
                local pid start
                pid=$(sed -n 's/^\([0-9][0-9]*\)|.*/\1/p' "$WORK/cleanup-prompt-inspect.out" | head -1)
                if [ -n "$pid" ] && [ "$pid" = "$pids" ]; then
                    start=$(process_start_epoch "$pid" || true)
                    if [ -n "$start" ] && pid_alive "$pid" && ps -p "$pid" -o command= 2>/dev/null | grep -Fq "universalAccessAuthWarn"; then
                        CONSENT_ALERT_PID="$pid"
                        CONSENT_ALERT_START="$start"
                        log "ui_ownership app=consent-alert pid=$pid start_epoch=$start verified=1 method=cleanup_prompt_names_run_bundle"
                    fi
                fi
            fi
            if [ -z "${CONSENT_ALERT_PID:-}" ]; then
                log "ui_close app=consent-alert owned=0 foreign_pids=$(printf '%s' "$pids" | tr '\n' ',') ownership=unverified signalled=0"
                return 1
            fi
        else
            return 0
        fi
    fi
    local pid="$CONSENT_ALERT_PID" i
    if ! pid_alive "$pid"; then
        log "ui_close app=consent-alert pid=$pid already_closed=1 owned=1 action=none signalled=0"
        CONSENT_ALERT_PID=""
        CONSENT_ALERT_START=""
        return 0
    fi
    if ! verify_consent_alert_owned; then
        log "ui_close app=consent-alert pid=$pid owned=0 reason=identity_changed signalled=0"
        return 1
    fi
    if ! inspect_consent_alert "$WORK/close-prompt-inspect.out"; then
        log "ui_close app=consent-alert pid=$pid owned=0 reason=inspect_failed signalled=0"
        return 1
    fi
    if ! sed -n 's/^\([0-9][0-9]*\)|.*/\1/p' "$WORK/close-prompt-inspect.out" | grep -qx "$pid"; then
        log "ui_close app=consent-alert pid=$pid owned=0 reason=pid_mismatch signalled=0"
        return 1
    fi
    if grep -qx "$pid|NO_WINDOW" "$WORK/close-prompt-inspect.out"; then
        log "ui_close app=consent-alert pid=$pid owned=0 reason=prompt_window_absent signalled=0 remaining=1 result=incomplete"
        return 1
    fi
    if ! grep -q 'Screen Recording' "$WORK/close-prompt-inspect.out" \
        || ! grep -qF "$CHECKBOX_NAME" "$WORK/close-prompt-inspect.out" \
        || ! grep -q 'Open System Settings' "$WORK/close-prompt-inspect.out"; then
        log "ui_close app=consent-alert pid=$pid owned=0 reason=prompt_identity_changed signalled=0"
        return 1
    fi
    if ! verify_consent_alert_owned; then
        log "ui_close app=consent-alert pid=$pid owned=0 reason=identity_changed_before_signal signalled=0"
        return 1
    fi
    kill -TERM "$pid" >/dev/null 2>&1 || true
    for i in $(seq 1 20); do
        if ! pid_alive "$pid"; then
            log "ui_close app=consent-alert pid=$pid owner=verified prompt_names_run_bundle=1 action=term remaining=0"
            CONSENT_ALERT_PID=""
            CONSENT_ALERT_START=""
            return 0
        fi
        sleep 0.2
    done
    log "ui_close app=consent-alert pid=$pid owner=verified prompt_names_run_bundle=1 action=term remaining=1 escalation=0"
    return 1
}

close_settings_ui() {
    if [ -z "${SETTINGS_PID:-}" ]; then
        if [ "$UI_OPENED" -eq 1 ]; then
            log "ui_close app=settings owned=0 reason=no_owned_pid ownership=unverified signalled=0"
            return 1
        fi
        local foreign
        foreign=$(settings_pids)
        if [ -n "$foreign" ]; then
            log "ui_close app=settings owned=0 foreign_pids=$(printf '%s' "$foreign" | tr '\n' ',') signalled=0"
        else
            log "ui_close app=settings owned=0 already_closed=1 signalled=0"
        fi
        return 0
    fi
    local pid="$SETTINGS_PID" i
    if ! pid_alive "$pid"; then
        log "ui_close app=settings pid=$pid already_closed=1 owned=1 action=none signalled=0"
        SETTINGS_PID=""
        SETTINGS_START=""
        SETTINGS_LAUNCH_TOKEN=""
        UI_OPENED=0
        return 0
    fi
    if ! verify_settings_pid_owned; then
        log "ui_close app=settings pid=$pid owned=0 reason=identity_changed signalled=0"
        return 1
    fi
    local others
    others=$(settings_pids | grep -vx "$pid" || true)
    if [ -n "$others" ]; then
        log "ui_close app=settings pid=$pid foreign_pids=$(printf '%s' "$others" | tr '\n' ',') signalled=0"
    fi
    if ! verify_settings_pid_owned; then
        log "ui_close app=settings pid=$pid owned=0 reason=identity_changed_before_signal signalled=0"
        return 1
    fi
    kill -TERM "$pid" >/dev/null 2>&1 || true
    for i in $(seq 1 25); do
        if ! pid_alive "$pid"; then
            log "ui_close app=settings pid=$pid owner=verified action=term remaining=0"
            SETTINGS_PID=""
            SETTINGS_START=""
            SETTINGS_LAUNCH_TOKEN=""
            UI_OPENED=0
            return 0
        fi
        sleep 0.2
    done
    log "ui_close app=settings pid=$pid owner=verified action=term remaining=1 escalation=0"
    return 1
}

ui_ownership_regression_launch_foreign_settings() {
    local marker="$1" fixture_token="$2" probe_token="$3" i pids count pid start
    if [ -z "$fixture_token" ] || [ -z "$probe_token" ]; then
        log "ui_ownership_regression launch failed=1 reason=missing_launch_token"
        return 1
    fi
    pids=""
    count=0
    for i in $(seq 1 100); do
        pids=$(settings_pids_for_token "$fixture_token")
        count=$(printf '%s\n' "$pids" | awk 'NF {n++} END {print n+0}')
        [ "$count" -ge 1 ] && break
        sleep 0.2
    done
    if [ "$count" -ne 1 ]; then
        log "ui_ownership_regression launch failed=1 process_count=$count reason=fixture_launch_token_process_count"
        return 1
    fi
    pid="$pids"
    if ! pid_has_env_token "$pid" "$fixture_token"; then
        log "ui_ownership_regression launch failed=1 pid=$pid reason=fixture_launch_token_missing"
        return 1
    fi
    if ! ps -p "$pid" -o command= 2>/dev/null | grep -Fq "System Settings.app/Contents/MacOS/System Settings"; then
        log "ui_ownership_regression launch failed=1 pid=$pid reason=fixture_command_mismatch"
        return 1
    fi
    start=$(process_start_epoch "$pid" || true)
    if [ -z "$start" ] || [ "$start" -lt "$marker" ]; then
        log "ui_ownership_regression launch failed=1 pid=$pid start_epoch=${start:-unknown} open_marker=$marker reason=fixture_start_before_marker"
        return 1
    fi
    if pid_has_env_token "$pid" "$probe_token"; then
        log "ui_ownership_regression launch failed=1 pid=$pid reason=foreign_has_probe_launch_token"
        return 1
    fi
    REGRESSION_FOREIGN_SETTINGS_PID="$pid"
    REGRESSION_FOREIGN_SETTINGS_START="$start"
    REGRESSION_FOREIGN_SETTINGS_TOKEN="$fixture_token"
    log "ui_ownership_regression foreign=settings pid=$pid start_epoch=$start open_marker=$marker launch_token=fixture_verified probe_launch_token=absent old_predicate_would_claim=1"
    return 0
}

ui_ownership_regression_log_remaining_fixture() {
    local fixture_token="$1" marker="$2" pids count pid start
    pids=$(settings_pids_for_token "$fixture_token")
    count=$(printf '%s\n' "$pids" | awk 'NF {n++} END {print n+0}')
    log "ui_ownership_regression fixture_verify_failed=1 possible_remaining_count=$count possible_remaining_pids=$(printf '%s' "$pids" | tr '\n' ',') launch_token=fixture"
    if [ "$count" -eq 1 ] && [ -n "$pids" ]; then
        pid="$pids"
        start=$(process_start_epoch "$pid" || true)
        REGRESSION_FOREIGN_SETTINGS_PID="$pid"
        REGRESSION_FOREIGN_SETTINGS_START="$start"
        REGRESSION_FOREIGN_SETTINGS_TOKEN="$fixture_token"
        log "ui_ownership_regression fixture_remaining_recorded=1 pid=$pid start_epoch=${start:-unknown} open_marker=$marker cleanup=token_verified"
    fi
}

ui_ownership_regression() {
    log "ui_ownership_regression_begin"
    local marker reg_token fixture_token foreign_pid foreign_start now_start
    if [ -n "$(settings_pids)" ]; then
        log "ui_ownership_regression existing_settings=1 result=fail"
        return 1
    fi
    marker=$(date +%s)
    fixture_token="ocfleet-probe-fixture-settings-$RUN_TAG-regression-1"
    reg_token="ocfleet-probe-settings-$RUN_TAG-regression"
    if ! run_as_console /usr/bin/open -n --env "OCFLEET_PROBE_FIXTURE_SETTINGS_TOKEN=$fixture_token" -a "System Settings" > "$WORK/regression-open-settings.out" 2>&1; then
        log "ui_ownership_regression open_command_failed=1 result=fail"
        return 1
    fi
    if ! ui_ownership_regression_launch_foreign_settings "$marker" "$fixture_token" "$reg_token"; then
        ui_ownership_regression_log_remaining_fixture "$fixture_token" "$marker"
        return 1
    fi
    foreign_pid="$REGRESSION_FOREIGN_SETTINGS_PID"
    foreign_start="$REGRESSION_FOREIGN_SETTINGS_START"
    SETTINGS_LAUNCH_TOKEN="$reg_token"
    SETTINGS_PID=""
    SETTINGS_START=""
    if claim_settings_owned "$marker" 5; then
        log "ui_ownership_regression foreign_claimed=1 result=fail"
        return 1
    fi
    if [ -n "${SETTINGS_PID:-}" ]; then
        log "ui_ownership_regression foreign_pid_recorded=1 result=fail"
        return 1
    fi
    if open_settings_pane_owned "x-apple.systempreferences:com.apple.preference.security?Privacy_ScreenCapture"; then
        log "ui_ownership_regression foreign_open_owned=1 result=fail"
        return 1
    fi
    if ! close_settings_ui; then
        log "ui_ownership_regression close_failed=1 result=fail"
        return 1
    fi
    if ! pid_alive "$foreign_pid"; then
        log "ui_ownership_regression foreign_died=1 pid=$foreign_pid result=fail"
        return 1
    fi
    now_start=$(process_start_epoch "$foreign_pid" || true)
    if [ "$now_start" != "$foreign_start" ] || ! pid_has_env_token "$foreign_pid" "$REGRESSION_FOREIGN_SETTINGS_TOKEN" || ! ps -p "$foreign_pid" -o command= 2>/dev/null | grep -Fq "System Settings.app/Contents/MacOS/System Settings"; then
        log "ui_ownership_regression foreign_identity_changed=1 pid=$foreign_pid result=fail"
        return 1
    fi
    log "ui_ownership_regression foreign=settings pid=$foreign_pid launch_token=fixture_verified claim_refused=1 open_refused=1 close_signalled=0 alive_after=1 result=pass"
    SETTINGS_LAUNCH_TOKEN=""
    SETTINGS_PID=""
    SETTINGS_START=""
    UI_OPENED=0
    return 0
}

ui_ownership_regression_fixture_cleanup() {
    local pid="${REGRESSION_FOREIGN_SETTINGS_PID:-}" start="${REGRESSION_FOREIGN_SETTINGS_START:-}" token="${REGRESSION_FOREIGN_SETTINGS_TOKEN:-}" i now_start
    [ -n "$pid" ] || return 0
    if ! pid_alive "$pid"; then
        log "ui_ownership_regression_fixture_cleanup pid=$pid already_gone=1 remaining=0 result=pass"
        REGRESSION_FOREIGN_SETTINGS_PID=""
        REGRESSION_FOREIGN_SETTINGS_START=""
        REGRESSION_FOREIGN_SETTINGS_TOKEN=""
        return 0
    fi
    if [ -z "$token" ] || ! pid_has_env_token "$pid" "$token"; then
        log "ui_ownership_regression_fixture_cleanup pid=$pid launch_token_verified=0 remaining=1 signalled=0 result=fail"
        return 1
    fi
    now_start=$(process_start_epoch "$pid" || true)
    if [ -z "$now_start" ] || [ "$now_start" != "$start" ] || ! ps -p "$pid" -o command= 2>/dev/null | grep -Fq "System Settings.app/Contents/MacOS/System Settings"; then
        log "ui_ownership_regression_fixture_cleanup pid=$pid identity_mismatch=1 launch_token_verified=1 remaining=1 signalled=0 result=fail"
        return 1
    fi
    if ! pid_has_env_token "$pid" "$token"; then
        log "ui_ownership_regression_fixture_cleanup pid=$pid launch_token_verified=0 reason=changed_before_signal remaining=1 signalled=0 result=fail"
        return 1
    fi
    kill -TERM "$pid" >/dev/null 2>&1 || true
    for i in $(seq 1 50); do
        if ! pid_alive "$pid"; then
            log "ui_ownership_regression_fixture_cleanup pid=$pid identity_verified=1 launch_token_verified=1 action=term remaining=0 result=pass"
            REGRESSION_FOREIGN_SETTINGS_PID=""
            REGRESSION_FOREIGN_SETTINGS_START=""
            REGRESSION_FOREIGN_SETTINGS_TOKEN=""
            return 0
        fi
        sleep 0.2
    done
    log "ui_ownership_regression_fixture_cleanup pid=$pid identity_verified=1 launch_token_verified=1 action=term remaining=1 escalation=0 result=fail"
    return 1
}

cleanup() {
    [ "$CLEANUP_DONE" -eq 1 ] && return 0
    CLEANUP_DONE=1
    if [ "$OWNERSHIP_ACQUIRED" -ne 1 ]; then
        log "cleanup skipped=no_owned_resources"
        return 0
    fi
    log "cleanup_begin"
    local ok=1

    # Stop only this probe's candidate tree before any operator credential
    # entry or UI revocation; report foreign matching processes without
    # signalling them.
    if [ "$CANDIDATE_LAUNCHED" -eq 1 ]; then
        if [ -n "${CANDIDATE_ACTIVE_TOKEN:-}" ]; then
            stop_candidate_processes "cleanup" || ok=0
        fi
        local tok pid owned_left="" other_pids other_count
        for tok in $CANDIDATE_LAUNCH_TOKENS; do
            for pid in $(candidate_owned_pids_for_token "$tok"); do
                owned_left="$owned_left $pid"
            done
        done
        if [ -n "$owned_left" ]; then
            log "cleanup candidate_owned_processes_remaining=1 pids=$owned_left"
            log "cleanup candidate_processes_remaining=1"
            ok=0
        else
            log "cleanup candidate_owned_processes_remaining=0"
            log "cleanup candidate_processes_remaining=0"
        fi
        other_pids=$(candidate_matching_pids | tr '\n' ' ')
        other_pids=${other_pids% }
        if [ -n "$other_pids" ]; then
            other_count=$(printf '%s\n' $other_pids | wc -l | tr -d ' ')
            log "cleanup other_candidate_processes=$other_count pids=$(printf '%s\n' $other_pids | tr ' ' ',') signalled=0"
        else
            log "cleanup other_candidate_processes=0 signalled=0"
        fi
    fi

    if [ "$HELPER_INSTALLED" -eq 1 ] && [ -n "${CONSOLE_UID:-}" ] && tcc_helper_has_grant; then
        if revoke_consent_ui; then
            log "cleanup ui_revoke_status=ok"
        else
            log "cleanup ui_revoke_status=failed"
            ok=0
        fi
    fi

    if [ -n "$ACTIVE_SERVER_PID" ]; then
        kill "$ACTIVE_SERVER_PID" >/dev/null 2>&1 || true
        wait "$ACTIVE_SERVER_PID" >/dev/null 2>&1 || true
        ACTIVE_SERVER_PID=""
    fi
    if [ "$HELPER_INSTALLED" -eq 1 ] && [ -n "$HELPER_BIN" ]; then
        pkill -f "$HELPER_BIN --serve" >/dev/null 2>&1 || true
    fi
    if [ "$HUSER_CREATED" -eq 1 ] && [ -n "${HUSER:-}" ] && id "$HUSER" >/dev/null 2>&1; then
        pkill -9 -U "$(id -u "$HUSER")" >/dev/null 2>&1 || true
    fi
    if [ -n "${CANDIDATE_APP:-}" ]; then
        if [ -d "$CANDIDATE_APP" ]; then
            log "cleanup candidate_app_present=1"
        else
            log "cleanup candidate_app_present=0"
            ok=0
        fi
    fi
    if [ -n "${CANDIDATE_BIN:-}" ]; then
        if [ -x "$CANDIDATE_BIN" ]; then
            log "cleanup candidate_executable_present=1"
        else
            log "cleanup candidate_executable_present=0"
            ok=0
        fi
    fi

    if [ "$DAEMON_JOB_LOADED" -eq 1 ]; then
        launchctl bootout "system/$DAEMON_LABEL" >/dev/null 2>&1 || true
        DAEMON_JOB_LOADED=0
    fi
    if [ "$DAEMON_PLIST_OWNED" -eq 1 ]; then
        rm -f "$DAEMON_PLIST" 2>/dev/null || true
        if launchctl print "system/$DAEMON_LABEL" >/dev/null 2>&1; then
            log "cleanup helper_job_loaded=1"
            ok=0
        else
            log "cleanup helper_job_loaded=0"
        fi
        if [ -e "$DAEMON_PLIST" ]; then
            log "cleanup helper_job_plist_present=1"
            ok=0
        else
            log "cleanup helper_job_plist_present=0"
        fi
    fi

    if [ "$CONSENT_REQUESTED" -eq 1 ] || [ "$UI_OPENED" -eq 1 ] || [ -n "${SETTINGS_PID:-}" ]; then
        local ui_close_ok=1
        if [ "$CONSENT_REQUESTED" -eq 1 ]; then
            if ! close_consent_prompt; then
                ui_close_ok=0
            fi
        fi
        if [ "$UI_OPENED" -eq 1 ] || [ -n "${SETTINGS_PID:-}" ]; then
            if ! close_settings_ui; then
                ui_close_ok=0
            fi
        fi
        local ui_owned_remaining=0
        if [ -n "${CONSENT_ALERT_PID:-}" ] && pid_alive "$CONSENT_ALERT_PID"; then
            ui_owned_remaining=1
        fi
        if [ -n "${SETTINGS_PID:-}" ] && pid_alive "$SETTINGS_PID"; then
            ui_owned_remaining=1
        fi
        local ui_foreign="" ui_pid
        for ui_pid in $(pgrep -x universalAccessAuthWarn 2>/dev/null || true) $(settings_pids); do
            [ -n "$ui_pid" ] || continue
            [ "${CONSENT_ALERT_PID:-}" = "$ui_pid" ] && continue
            [ "${SETTINGS_PID:-}" = "$ui_pid" ] && continue
            ui_foreign="$ui_foreign $ui_pid"
        done
        if [ -n "$ui_foreign" ]; then
            ui_foreign=$(printf '%s' "$ui_foreign" | sed 's/^ *//' | tr ' ' ',')
            log "cleanup ui_foreign_processes=1 pids=$ui_foreign signalled=0"
        else
            log "cleanup ui_foreign_processes=0 signalled=0"
        fi
        if [ "$ui_owned_remaining" -eq 1 ] || [ "$ui_close_ok" -ne 1 ]; then
            log "cleanup ui_processes_remaining=1"
            ok=0
        else
            log "cleanup ui_processes_remaining=0"
        fi
    fi
    if [ "$HUSER_CREATED" -eq 1 ] && [ -n "${HELPER_UID:-}" ]; then
        pkill -9 -U "$HELPER_UID" >/dev/null 2>&1 || true
        local hp_wait=0
        while [ "$hp_wait" -lt 20 ] && pgrep -U "$HELPER_UID" >/dev/null 2>&1; do
            sleep 0.1
            hp_wait=$((hp_wait + 1))
        done
        if pgrep -U "$HELPER_UID" >/dev/null 2>&1; then
            log "cleanup helper_processes_remaining=1 pids=$(pgrep -U "$HELPER_UID" | tr '\n' ',' )"
            ok=0
        else
            log "cleanup helper_processes_remaining=0"
        fi
    fi

    if [ "$HELPER_INSTALLED" -eq 1 ]; then
        local reset_out="$WORK/cleanup-tcc-reset.out"
        if tccutil reset ScreenCapture "$BUNDLE_ID" > "$reset_out" 2>&1; then
            log "cleanup tcc_reset_status=0"
        else
            local reset_rc=$?
            if [ -z "$(tcc_helper_rows_exact)" ]; then
                log "cleanup tcc_reset_not_needed=1 exit=$reset_rc"
            else
                log "cleanup tcc_reset_status=$reset_rc output=$(flat < "$reset_out" 2>/dev/null)"
                ok=0
            fi
        fi
        sleep 1
    fi
    if [ "$HELPER_INSTALLED" -eq 1 ] && [ -n "${CONSOLE_UID:-}" ]; then
        run_as_console_quiet "$LSREGISTER" -u "$APP" || true
    fi

    if [ "$HUSER_CREATED" -eq 1 ] && [ -n "${HUSER:-}" ] && id "$HUSER" >/dev/null 2>&1; then
        sysadminctl -deleteUser "$HUSER" >/dev/null 2>&1 || true
    fi
    if [ "$HUSER_CREATED" -eq 1 ] && [ -n "${HUSER:-}" ]; then
        if id "$HUSER" >/dev/null 2>&1; then
            log "cleanup helper_user_present=1"
            ok=0
        else
            log "cleanup helper_user_present=0"
        fi
    fi
    if [ "$HGROUP_CREATED" -eq 1 ] && [ -n "${HGROUP:-}" ]; then
        if dseditgroup -o read "$HGROUP" >/dev/null 2>&1; then
            dseditgroup -o edit -d "${HUSER:-}" -t user "$HGROUP" >/dev/null 2>&1 || true
            dseditgroup -o delete "$HGROUP" >/dev/null 2>&1 || true
        fi
        if dseditgroup -o read "$HGROUP" >/dev/null 2>&1; then
            log "cleanup helper_group_present=1"
            ok=0
        else
            log "cleanup helper_group_present=0"
        fi
    fi
    if [ "$HUSER_CREATED" -eq 1 ] && [ -n "${HUSER:-}" ] && [ -e "/Users/$HUSER" ]; then
        remove_tree "/Users/$HUSER"
    fi
    if [ "$OPUSER_CREATED" -eq 1 ] && [ -n "${OPUSER:-}" ] && id "$OPUSER" >/dev/null 2>&1; then
        sysadminctl -deleteUser "$OPUSER" >/dev/null 2>&1 || true
    fi
    if [ "$OPUSER_CREATED" -eq 1 ] && [ -n "${OPUSER:-}" ]; then
        if id "$OPUSER" >/dev/null 2>&1; then
            log "cleanup operator_user_present=1"
            ok=0
        else
            log "cleanup operator_user_present=0"
        fi
    fi
    if [ "$OPUSER_CREATED" -eq 1 ] && [ -n "${OPUSER:-}" ] && [ -e "/Users/$OPUSER" ]; then
        remove_tree "/Users/$OPUSER"
    fi
    if [ "$SPIKE_ROOT_OWNED" -eq 1 ]; then
        remove_tree "$SPIKE_ROOT"
        if [ -e "$SPIKE_ROOT" ]; then
            log "cleanup spike_root_present=1"
            ok=0
        else
            log "cleanup spike_root_present=0"
        fi
    fi
    if [ "$PROBE_DIR_OWNED" -eq 1 ] && [ -n "$PROBE_DIR" ]; then
        remove_tree "$PROBE_DIR"
        if [ -e "$PROBE_DIR" ]; then
            log "cleanup probe_dir_present=1"
            ok=0
        else
            log "cleanup probe_dir_present=0"
        fi
    fi

    local sudoers_restored=1
    if [ "$SUDO_DISABLED" -eq 1 ]; then
        if restore_sudoers_dropins; then
            log "cleanup sudoers_restore=ok"
        else
            log "cleanup sudoers_restore_failed=1 backup_retained=$SUDO_BACKUP_DIR"
            ok=0
            sudoers_restored=0
        fi
    fi
    if [ "$CANDIDATE_DEMOTED" -eq 1 ] && [ -n "${CONSOLE_USER:-}" ]; then
        dseditgroup -o edit -a "$CONSOLE_USER" -t user admin >/dev/null 2>&1 || true
        if id -Gn "$CONSOLE_USER" 2>/dev/null | tr ' ' '\n' | grep -qx 'admin'; then
            log "cleanup candidate_admin_group_restored=1"
            CANDIDATE_DEMOTED=0
        else
            log "cleanup candidate_admin_group_restored=0"
            ok=0
        fi
    fi
    if [ -n "${CONSOLE_USER:-}" ]; then
        local admin_expected admin_now
        if [ "$CANDIDATE_ADMIN_BASELINE" -eq 1 ]; then admin_expected=1; else admin_expected=0; fi
        if id -Gn "$CONSOLE_USER" 2>/dev/null | tr ' ' '\n' | grep -qx 'admin'; then admin_now=1; else admin_now=0; fi
        if [ "$admin_now" -eq "$admin_expected" ]; then
            log "cleanup candidate_admin_group_match=1 admin=$admin_now"
        else
            log "cleanup candidate_admin_group_match=0 admin=$admin_now baseline=$admin_expected"
            ok=0
        fi
    fi
    if [ -n "${WORK:-}" ] && [ -f "$WORK/sudoers-baseline.sha" ]; then
        local after_sudo
        after_sudo=$(sudoers_snapshot)
        if [ "$after_sudo" = "$(cat "$WORK/sudoers-baseline.sha")" ]; then
            log "cleanup sudoers_snapshot=baseline"
        else
            log "cleanup sudoers_snapshot=changed backup_retained=$SUDO_BACKUP_DIR"
            ok=0
            sudoers_restored=0
        fi
        if visudo -c >/dev/null 2>&1; then
            cleanup_visudo_status=0
        else
            cleanup_visudo_status=$?
        fi
        if [ "$cleanup_visudo_status" -eq "$BASELINE_VISUDO_STATUS" ]; then
            log "cleanup visudo_baseline_match=1 status=$cleanup_visudo_status"
        else
            log "cleanup visudo_baseline_match=0 status=$cleanup_visudo_status baseline=$BASELINE_VISUDO_STATUS"
            ok=0
        fi
        local sudo_out sudo_rc
        sudo_out=$(run_as_console /usr/bin/sudo -n /usr/bin/id -u 2>&1)
        sudo_rc=$?
        log "cleanup candidate_sudo_n_status=$sudo_rc"
        if [ "$BASELINE_SUDO_STATUS" -eq 0 ]; then
            if [ "$sudo_rc" -ne 0 ] || [ "$sudo_out" != "$BASELINE_SUDO_OUT" ]; then
                log "cleanup candidate_sudo_baseline_match=0"
                ok=0
            else
                log "cleanup candidate_sudo_baseline_match=1"
            fi
        else
            if [ "$sudo_rc" -eq 0 ]; then
                log "cleanup candidate_sudo_baseline_match=0"
                ok=0
            else
                log "cleanup candidate_sudo_baseline_match=1"
            fi
        fi
    fi
    if [ "$BACKUP_OWNED" -eq 1 ] && [ -n "$SUDO_BACKUP_DIR" ]; then
        if [ "$sudoers_restored" -eq 1 ] && [ "$SUDO_DISABLED" -eq 0 ]; then
            remove_tree "$SUDO_BACKUP_DIR"
            if [ -e "$SUDO_BACKUP_DIR" ]; then
                log "cleanup sudoers_backup_present=1 path=$SUDO_BACKUP_DIR"
                ok=0
            else
                log "cleanup sudoers_backup_present=0"
            fi
        else
            log "cleanup sudoers_backup_retained=1 path=$SUDO_BACKUP_DIR"
            ok=0
        fi
    fi

    if [ -n "${TCC_DB:-}" ] && [ -f "$TCC_DB" ]; then
        if tcc_helper_has_grant; then
            log "cleanup helper_grant_present=1"
            ok=0
        else
            log "cleanup helper_grant_present=0"
        fi
        local rows
        rows=$(tcc_helper_rows_exact)
        if [ -n "$rows" ]; then
            log "cleanup helper_tcc_rows=$(printf '%s\n' "$rows" | tr '\n' ';')"
        else
            log "cleanup helper_tcc_rows=none"
        fi
        if [ -f "$WORK/helper-tcc-baseline.txt" ]; then
            if [ "$(cat "$WORK/helper-tcc-baseline.txt")" = "$rows" ]; then
                log "cleanup helper_tcc_rows_match_baseline=1"
            else
                log "cleanup helper_tcc_rows_match_baseline=0"
            fi
        fi
    fi

    if [ -n "${CONSOLE_UID:-}" ]; then
        local console_check
        console_check=$(stat -f '%Su' /dev/console 2>/dev/null)
        if [ "$console_check" = "$CONSOLE_USER" ]; then
            log "cleanup console_user=$console_check"
        else
            log "cleanup console_user_changed=$console_check"
            ok=0
        fi
    fi
    if [ "$WORK_OWNED" -eq 1 ] && [ -n "${WORK:-}" ] && [ -d "$WORK" ]; then
        remove_tree "$WORK"
    fi
    if [ "$WORK_OWNED" -eq 1 ] && [ -n "${WORK:-}" ]; then
        if [ -e "$WORK" ]; then
            log "cleanup work_dir_present=1"
            ok=0
        else
            log "cleanup work_dir_present=0"
        fi
    fi
    if [ "$LOCK_OWNED" -eq 1 ] && [ -n "$LOCK_DIR" ]; then
        remove_tree "$LOCK_DIR"
        if [ -e "$LOCK_DIR" ]; then
            log "cleanup lock_present=1"
            ok=0
        else
            log "cleanup lock_present=0"
        fi
    fi
    unset OPERATOR_PASSWORD 2>/dev/null || true
    if [ "$ok" -eq 1 ]; then
        log "cleanup status=ok"
        CLEANUP_OK=1
    else
        log "cleanup status=failed"
        CLEANUP_OK=0
    fi
    log "cleanup_end"
}

trap cleanup EXIT

# ---------------------------------------------------------------- isolation --
uname_s=$(uname -s)
[ "$uname_s" = "Darwin" ] || die "guest must run on macOS"
hv=$(sysctl -n kern.hv_vmm_present 2>/dev/null || true)
[ "$hv" = "1" ] || die "not a virtual machine (kern.hv_vmm_present=$hv)"
[ "$(id -u)" -eq 0 ] || die "probe must execute as root"
CONSOLE_USER=$(stat -f '%Su' /dev/console 2>/dev/null || true)
[ -n "$CONSOLE_USER" ] && [ "$CONSOLE_USER" != "root" ] && [ "$CONSOLE_USER" != "loginwindow" ] || die "no console user"
CONSOLE_UID=$(id -u "$CONSOLE_USER" 2>/dev/null || true)
[ -n "$CONSOLE_UID" ] && [ "$CONSOLE_UID" -ne 0 ] || die "invalid console uid"
launchctl print "gui/$CONSOLE_UID" >/dev/null 2>&1 || die "no GUI session for console user"
pgrep -x WindowServer >/dev/null 2>&1 || die "WindowServer not running"
require_file "$SOURCE_M"
require_file "$SOURCE_PLIST"
[ -x "$CANDIDATE_BIN" ] || die "candidate app not installed at $CANDIDATE_APP"
if pgrep -U "$CONSOLE_UID" -f "/Applications/OpenCode.app/Contents" >/dev/null 2>&1; then
    die "candidate app is already running for console user"
fi
if pgrep -U "$CONSOLE_UID" -f 'rune-opencode|opencode-cli' >/dev/null 2>&1; then
    die "OpenCode service process is already running for console user"
fi
if pgrep -f "System Settings.app/Contents/MacOS/System Settings" >/dev/null 2>&1; then
    die "System Settings is already running"
fi
if pgrep -x universalAccessAuthWarn >/dev/null 2>&1; then
    die "Screen Recording consent alert is already running"
fi
[ ! -e "$SPIKE_ROOT" ] || die "spike root already exists: $SPIKE_ROOT"
[ ! -e "$LOCK_DIR" ] || die "probe lock already exists: $LOCK_DIR"
if dscl . -list /Users 2>/dev/null | grep -Eq '^ocfleet(spike|op)'; then
    die "existing spike helper or operator user present"
fi
if dscl . -list /Groups 2>/dev/null | grep -Eq '^ocfleetspike'; then
    die "existing spike helper group present"
fi
if [ ! -f "$TCC_DB" ]; then
    die "TCC database missing"
fi

mkdir "$LOCK_DIR" 2>/dev/null || die "cannot acquire probe lock: $LOCK_DIR"
LOCK_OWNED=1
OWNERSHIP_ACQUIRED=1
log "lock acquired path=$LOCK_DIR"

# Recheck mutable resources while holding the lock.
[ ! -e "$SPIKE_ROOT" ] || die "spike root appeared after lock acquisition"
[ ! -e "$BACKUP_ROOT" ] || die "sudoers backup directory already exists: $BACKUP_ROOT"
if pgrep -f "System Settings.app/Contents/MacOS/System Settings" >/dev/null 2>&1; then
    die "System Settings appeared after lock acquisition"
fi
if pgrep -x universalAccessAuthWarn >/dev/null 2>&1; then
    die "consent alert appeared after lock acquisition"
fi
if pgrep -U "$CONSOLE_UID" -f "/Applications/OpenCode.app/Contents" >/dev/null 2>&1; then
    die "candidate app appeared after lock acquisition"
fi
if pgrep -U "$CONSOLE_UID" -f 'rune-opencode|opencode-cli' >/dev/null 2>&1; then
    die "OpenCode service process appeared after lock acquisition"
fi

WORK=$(mktemp -d /private/tmp/ocfleet-helper-probe.XXXXXX) || die "cannot create work dir"
WORK_OWNED=1
chmod 700 "$WORK" || die "cannot chmod work dir"
mkdir -p "$WORK/out" || die "cannot create work output dir"

# Sudoers baseline before any changes.
visudo -c > "$WORK/visudo-baseline.out" 2>&1
BASELINE_VISUDO_STATUS=$?
log "baseline visudo_exit=$BASELINE_VISUDO_STATUS"
sudoers_snapshot > "$WORK/sudoers-baseline.sha" || die "cannot snapshot sudoers"
BASELINE_SUDO_OUT=$(run_as_console /usr/bin/sudo -n /usr/bin/id -u 2>&1)
BASELINE_SUDO_STATUS=$?
log "baseline candidate_passwordless_sudo_exit=$BASELINE_SUDO_STATUS"
if id -Gn "$CONSOLE_USER" 2>/dev/null | tr ' ' '\n' | grep -qx 'admin'; then
    CANDIDATE_ADMIN_BASELINE=1
else
    CANDIDATE_ADMIN_BASELINE=0
fi
log "baseline candidate_admin_group=$CANDIDATE_ADMIN_BASELINE"

if [ -n "$(grep -E "^[[:space:]]*$CONSOLE_USER([[:space:]]|,).*NOPASSWD" /etc/sudoers 2>/dev/null)" ]; then
    die "candidate has passwordless sudo in /etc/sudoers; refusing to edit base sudoers"
fi

tcc_screen_rows > "$WORK/tcc-screen-baseline-rows.txt" || die "cannot read TCC screen rows"
tcc_screen_grants > "$WORK/grants-baseline.txt" || die "cannot read TCC baseline grants"
tcc_helper_rows_exact > "$WORK/helper-tcc-baseline.txt" || die "cannot read helper TCC rows"
if [ -n "$(cat "$WORK/helper-tcc-baseline.txt")" ]; then
    cat "$WORK/helper-tcc-baseline.txt" >&2
    die "helper TCC rows already present before probe"
fi
log "baseline screen_capture_grants=$(wc -l < "$WORK/grants-baseline.txt" | tr -d ' ') helper_tcc_rows=0"
log "baseline tcc_screen_rows=$(wc -l < "$WORK/tcc-screen-baseline-rows.txt" | tr -d ' ')"
log "isolation check=ok guest_macos=$(sw_vers -productVersion) console_user=$CONSOLE_USER console_uid=$CONSOLE_UID"

# ------------------------------------------------------- build and install --
mkdir -p "$WORK/build" || die "cannot create build dir"
log "compile_start"
if ! xcrun clang -fobjc-arc -O2 -Wall -Wextra \
    -framework Foundation -framework CoreGraphics -framework ImageIO -framework ScreenCaptureKit \
    -o "$WORK/build/$EXECUTABLE_NAME" "$SOURCE_M" > "$WORK/compile.out" 2>&1; then
    cat "$WORK/compile.out" >&2 || true
    die "helper compile failed"
fi
log "compile_exit=0 warnings=$(wc -l < "$WORK/compile.out" | tr -d ' ')"

# Ephemeral operator admin: random credential is generated in root shell
# memory, passed to sysadminctl over stdin, and later fed through a root-shell
# builtin printf pipe to console-UID osascript stdin while the candidate is
# stopped. System Events then sends that credential as synthetic keystrokes
# into the console GUI session's authorization fields. The credential is not
# placed in argv, environment, logs, or probe-written files; plaintext exists
# transiently in root-shell memory, the osascript input stream, and the
# synthetic keyboard event route while the candidate is stopped and verified
# absent.
OPERATOR_PASSWORD=$(openssl rand -hex 16 2>/dev/null || true)
[ "${#OPERATOR_PASSWORD}" -eq 32 ] || die "cannot generate operator credential"
OPUSER_CREATED=1
if ! printf '%s\n' "$OPERATOR_PASSWORD" | sysadminctl -addUser "$OPUSER" -fullName "OCFleet Operator" -password - >/dev/null 2>&1; then
    die "cannot create ephemeral operator user $OPUSER"
fi
dseditgroup -o edit -a "$OPUSER" -t user admin >/dev/null 2>&1 || die "cannot add operator to admin group"
if ! id -Gn "$OPUSER" 2>/dev/null | tr ' ' '\n' | grep -qx 'admin'; then
    die "operator user is not in admin group"
fi
log "operator_identity user=$OPUSER admin=1 credential_source=random-stdin printed=0"

HGROUP_CREATED=1
dseditgroup -o create "$HGROUP" >/dev/null 2>&1 || die "cannot create helper group $HGROUP"
HELPER_PASSWORD=$(openssl rand -hex 24 2>/dev/null || true)
[ "${#HELPER_PASSWORD}" -eq 48 ] || die "cannot generate helper credential"
HUSER_CREATED=1
if ! printf '%s\n' "$HELPER_PASSWORD" | sysadminctl -addUser "$HUSER" -fullName "OCFleet Capture Helper" -shell /usr/bin/false -password - >/dev/null 2>&1; then
    unset HELPER_PASSWORD
    die "cannot create helper user $HUSER"
fi
unset HELPER_PASSWORD
createhomedir -c -u "$HUSER" >/dev/null 2>&1 || true
if [ -d "/Users/$HUSER" ]; then
    chown -R "$HUSER:staff" "/Users/$HUSER" || die "cannot own helper home"
    chmod 0700 "/Users/$HUSER" || die "cannot protect helper home"
fi
dseditgroup -o edit -a "$HUSER" -t user "$HGROUP" >/dev/null 2>&1 || die "cannot add helper to helper group"
HELPER_UID=$(id -u "$HUSER" 2>/dev/null || true)
[ -n "$HELPER_UID" ] || die "helper uid missing"
[ "$HELPER_UID" -ne 0 ] && [ "$HELPER_UID" -ne "$CONSOLE_UID" ] || die "helper uid is not distinct"
if ! id -Gn "$HUSER" 2>/dev/null | tr ' ' '\n' | grep -qx "$HGROUP"; then
    die "helper user is not in helper group"
fi
if id -Gn "$HUSER" 2>/dev/null | tr ' ' '\n' | grep -qx 'admin'; then
    die "helper user unexpectedly in admin group"
fi
if run_as_console /usr/bin/id -Gn 2>/dev/null | tr ' ' '\n' | grep -qx "$HGROUP"; then
    die "candidate unexpectedly in helper group"
fi
log "helper_identity user=$HUSER uid=$HELPER_UID group=$HGROUP gid=$(id -g "$HUSER") distinct_from_console=1 admin=0 credential_source=random-stdin printed=0"

SPIKE_ROOT_OWNED=1
mkdir -p "$APP/Contents/MacOS" "$OUTPUT_DIR/out" "$CHANNEL_DIR" || die "cannot create spike directories"
cp "$WORK/build/$EXECUTABLE_NAME" "$HELPER_BIN" || die "cannot install helper binary"
cp "$SOURCE_PLIST" "$APP/Contents/Info.plist" || die "cannot install helper Info.plist"
chmod 755 "$HELPER_BIN"
chmod 644 "$APP/Contents/Info.plist"
codesign --force --sign - --identifier "$BUNDLE_ID" --timestamp=none "$APP" > "$WORK/codesign.out" 2>&1 || {
    cat "$WORK/codesign.out" >&2 || true
    die "helper codesign failed"
}
codesign --verify --deep --strict --verbose=2 "$APP" > "$WORK/codesign-verify.out" 2>&1 || {
    cat "$WORK/codesign-verify.out" >&2 || true
    die "helper signature verification failed"
}
codesign -dv --verbose=4 "$APP" > "$WORK/codesign-dv.out" 2>&1 || true
PINNED_EXE_SHA=$(shasum -a 256 "$HELPER_BIN" | awk '{print $1}')
PINNED_CDHASH=$(sed -n 's/^CDHash=//p' "$WORK/codesign-dv.out" | head -1)
[ -n "$PINNED_EXE_SHA" ] && [ -n "$PINNED_CDHASH" ] || die "cannot pin helper digest and cdhash"
log "helper signed identifier=$BUNDLE_ID cdhash=$PINNED_CDHASH executable_sha256=$PINNED_EXE_SHA signature=adhoc"
HELPER_INSTALLED=1

chown -R root:wheel "$SPIKE_ROOT" || die "cannot chown spike root"
chmod -R a+rX "$SPIKE_ROOT" || die "cannot set install permissions"
run_as_console "$LSREGISTER" -f "$APP" > "$WORK/lsregister.out" 2>&1 || {
    cat "$WORK/lsregister.out" >&2 || true
    die "LaunchServices registration failed"
}
log "launchservices_registration=ok"
chown "root:$HGROUP" "$SPIKE_ROOT" || die "cannot chown spike root"
chmod 0711 "$SPIKE_ROOT" || die "cannot chmod spike root"
chown -R root:wheel "$APP" || die "cannot chown helper bundle"
find "$APP" -type d -exec chmod 0755 {} + || die "cannot chmod helper dirs"
chmod 0644 "$APP/Contents/Info.plist" || die "cannot chmod helper plist"
chown "root:$HGROUP" "$HELPER_BIN" || die "cannot chown helper binary"
chmod 0750 "$HELPER_BIN" || die "cannot chmod helper binary"
chown "$HUSER:$HGROUP" "$OUTPUT_DIR" "$OUTPUT_DIR/out" || die "cannot chown output dir"
chmod 0700 "$OUTPUT_DIR" "$OUTPUT_DIR/out" || die "cannot chmod output dir"
chown "root:$HGROUP" "$CHANNEL_DIR" || die "cannot chown channel dir"
chmod 0710 "$CHANNEL_DIR" || die "cannot chmod channel dir"
log "permissions spike_root=$(stat -f '%Su:%Sg %Lp' "$SPIKE_ROOT") helper_app=$(stat -f '%Su:%Sg %Lp' "$APP") helper_plist=$(stat -f '%Su:%Sg %Lp' "$APP/Contents/Info.plist") helper_bin=$(stat -f '%Su:%Sg %Lp' "$HELPER_BIN") channel_dir=$(stat -f '%Su:%Sg %Lp' "$CHANNEL_DIR") output_dir=$(stat -f '%Su:%Sg %Lp' "$OUTPUT_DIR")"

# ------------------------------------------------- candidate demotion ------
# The console account becomes a standard account for the run; operator auth
# uses the separate ephemeral admin account above. Restore admin membership on
# cleanup.
if [ "$CANDIDATE_ADMIN_BASELINE" -eq 1 ]; then
    dseditgroup -o edit -d "$CONSOLE_USER" -t user admin >/dev/null 2>&1 || die "cannot demote console candidate"
    CANDIDATE_DEMOTED=1
fi
if id -Gn "$CONSOLE_USER" 2>/dev/null | tr ' ' '\n' | grep -qx 'admin'; then
    die "console candidate is still in admin group"
fi
if dscl . -read /Groups/admin GroupMembership 2>/dev/null | tr ' ' '\n' | grep -qx "$CONSOLE_USER"; then
    die "console candidate is still listed in admin group membership"
fi
log "candidate_demoted admin_group=0 baseline_admin=$CANDIDATE_ADMIN_BASELINE"

# ------------------------------------------------- disable candidate sudo ----
backup_sudoers_dropins
log "escalation_disable candidate_sudo_dropins_moved=$(wc -l < "$SUDO_BACKUP_DIR/manifest.txt" | tr -d ' ')"
if visudo -c > "$WORK/visudo-after-disable.out" 2>&1; then
    log "visudo_after_disable_exit=0"
else
    visudo_after_rc=$?
    cat "$WORK/visudo-after-disable.out" >&2 || true
    die "sudoers invalid after disabling candidate passwordless drop-ins (exit $visudo_after_rc)"
fi

# ================================================ NEGATIVE CONTROLS FIRST ====
log "negative_controls_begin"

# Candidate escalation attempts must fail, including password-based attempts
# using the candidate's own console login credential. The credential is decoded
# in root memory; the dscl . -authonly verification passes it as an argument
# visible to ps while the candidate is stopped, and the sudo/su controls use
# stdin pipes.
CANDIDATE_LOGIN_PASSWORD=$(decode_kcpassword 2>/dev/null || true)
[ -n "$CANDIDATE_LOGIN_PASSWORD" ] || die "cannot read candidate login credential for escalation control"
if ! /usr/bin/dscl . -authonly "$CONSOLE_USER" "$CANDIDATE_LOGIN_PASSWORD" >/dev/null 2>&1; then
    die "decoded console login credential did not authenticate"
fi
log "candidate_login_credential verified=1"
expect_candidate_denied "sudo_self" /usr/bin/sudo -n /usr/bin/id -u
expect_candidate_denied "sudo_id" /usr/bin/sudo -n /usr/bin/id
expect_candidate_denied "sudo_root" /usr/bin/sudo -n -u root /usr/bin/id -u
expect_candidate_denied "sudo_helper" /usr/bin/sudo -n -u "$HUSER" /usr/bin/id -u
expect_candidate_denied_with_input "sudo_password_root" "$CANDIDATE_LOGIN_PASSWORD" /usr/bin/sudo -S -p '' /usr/bin/id -u
expect_candidate_denied_with_input "su_root_password" "$CANDIDATE_LOGIN_PASSWORD" /usr/bin/su -l root -c '/usr/bin/id -u'
unset CANDIDATE_LOGIN_PASSWORD
log "negative candidate escalation controls password_based=denied admin_group=0"
expect_candidate_denied "launchctl_asuser_root" /bin/launchctl asuser 0 /usr/bin/id -u
run_as_console /bin/launchctl asuser "$CONSOLE_UID" /usr/bin/id -u > "$WORK/candidate-launchctl-self.out" 2>&1
launchctl_self_rc=$?
[ "$launchctl_self_rc" -eq 0 ] || die "candidate launchctl same-uid context unexpectedly failed"
[ "$(tr -d '\n' < "$WORK/candidate-launchctl-self.out")" = "$CONSOLE_UID" ] || die "candidate launchctl context changed uid"
log "negative candidate action=launchctl_same_uid exit=$launchctl_self_rc uid=$CONSOLE_UID escalation=0"
expect_candidate_denied "helper_home_read" /bin/ls "/Users/$HUSER"
expect_candidate_denied "operator_user_plist_read" /bin/cat "/var/db/dslocal/nodes/Default/users/$OPUSER.plist"
expect_candidate_denied "tcc_db_write" /bin/sh -c "printf x >> '$TCC_DB'"
expect_candidate_denied "work_dir_list" /bin/ls "$WORK"

# Candidate cannot access, execute, or tamper with the helper/control surfaces.
expect_candidate_denied "spike_root_list" /bin/ls "$SPIKE_ROOT"
expect_candidate_denied "helper_plist_write" /bin/sh -c "printf x >> '$APP/Contents/Info.plist'"
expect_candidate_denied "helper_binary_read" /bin/cat "$HELPER_BIN"
expect_candidate_denied "helper_binary_exec" "$HELPER_BIN" --version
expect_candidate_denied "helper_binary_copy" /bin/cp "$HELPER_BIN" "/private/tmp/ocfleet-candidate-copy-$RUN_TAG"
expect_candidate_denied "helper_binary_append" /bin/sh -c "printf x >> '$HELPER_BIN'"
expect_candidate_denied "helper_binary_replace" /bin/sh -c "cp /etc/hosts '$HELPER_BIN'"
expect_candidate_denied "helper_binary_chmod" /bin/chmod 0777 "$HELPER_BIN"
expect_candidate_denied "helper_bundle_write" /usr/bin/touch "$APP/Contents/candidate-tamper"
expect_candidate_denied "helper_bundle_rmdir" /bin/rmdir "$APP"
run_as_console /bin/rm -rf "$APP" > "$WORK/candidate-deny-helper_bundle_rm_rf.out" 2>&1
rm_rf_rc=$?
[ -d "$APP" ] || die "candidate rm -rf unexpectedly removed helper bundle (exit $rm_rf_rc)"
log "negative candidate action=helper_bundle_rm_rf exit=$rm_rf_rc effect=none result=denied"
expect_candidate_denied "spike_root_replace" /bin/mkdir "$SPIKE_ROOT/candidate-replace"
expect_candidate_denied "channel_dir_list" /bin/ls "$CHANNEL_DIR"
expect_candidate_denied "channel_dir_write" /usr/bin/touch "$CHANNEL_DIR/candidate-file"

# Tampered copy must be rejected by codesign.
TAMPER_APP="$WORK/tamper.app"
cp -R "$APP" "$TAMPER_APP" || die "cannot copy helper for tamper check"
chown -R root:wheel "$TAMPER_APP"
chmod -R u+rwX "$TAMPER_APP"
printf 'tamper' >> "$TAMPER_APP/Contents/MacOS/$EXECUTABLE_NAME"
if codesign --verify --deep --strict "$TAMPER_APP" > "$WORK/tamper-verify.out" 2>&1; then
    die "tampered helper copy unexpectedly passed signature verification"
fi
log "negative helper_tamper_copy signature_verify_exit=nonzero result=rejected"
remove_tree "$TAMPER_APP"

verify_helper_integrity
log "negative controls helper integrity=unchanged"

# Nonce transport: generated in root memory, stored in root-only and
# helper-group-readable files, never in process arguments or plist.
NONCE=$(openssl rand -hex 32 2>/dev/null || true)
[ "${#NONCE}" -eq 64 ] || die "cannot generate nonce"
NONCE_FILE="$WORK/nonce"
( umask 077; printf '%s\n' "$NONCE" > "$NONCE_FILE" ) || die "cannot write root nonce file"
chmod 600 "$NONCE_FILE" || die "cannot protect root nonce file"
HELPER_NONCE_FILE="$CHANNEL_DIR/nonce"
( umask 077; printf '%s\n' "$NONCE" > "$HELPER_NONCE_FILE" ) || die "cannot write helper nonce file"
chown "root:$HGROUP" "$HELPER_NONCE_FILE" || die "cannot own helper nonce file"
chmod 0640 "$HELPER_NONCE_FILE" || die "cannot protect helper nonce file"
log "nonce_generated_hex_chars=${#NONCE} nonce_in_argv=0 root_nonce_mode=$(stat -f '%Lp' "$NONCE_FILE") helper_nonce_mode=$(stat -f '%Lp' "$HELPER_NONCE_FILE")"
expect_candidate_denied "root_nonce_file_read" /bin/cat "$NONCE_FILE"
expect_candidate_denied "helper_nonce_file_read" /bin/cat "$HELPER_NONCE_FILE"

# Separate probe socket: candidate UID rejected with valid nonce; trusted root
# rejected with wrong nonce; trusted root with valid nonce accepted.
PROBE_DIR=$(mktemp -d /private/tmp/ocfleet-probe.XXXXXX) || die "cannot create probe dir"
PROBE_DIR_OWNED=1
chmod 755 "$PROBE_DIR" || die "cannot chmod probe dir"
PROBE_SOCKET="$PROBE_DIR/probe.sock"
PROBE_CLIENT="$PROBE_DIR/probe-client"
cp "$HELPER_BIN" "$PROBE_CLIENT" || die "cannot copy probe client"
chown root:wheel "$PROBE_CLIENT"
chmod 0755 "$PROBE_CLIENT"
[ "$(helper_path_digest "$PROBE_CLIENT")" = "$PINNED_EXE_SHA" ] || die "probe client digest mismatch"

PROBE_SERVER_LOG="$WORK/probe-server.log"
start_server "probe" "$PROBE_SOCKET" "$PROBE_SERVER_LOG" 0 3 0666 20
PROBE_SOCKET_STAT_BEFORE=$(stat -f '%Su:%Sg %Lp %i' "$PROBE_SOCKET")

printf '%s\n' "$NONCE" | run_as_console "$PROBE_CLIENT" --connect "$PROBE_SOCKET" > "$WORK/probe-candidate.out" 2>&1
probe_candidate_rc=$?
cat "$WORK/probe-candidate.out"
[ "$probe_candidate_rc" -eq 70 ] || die "candidate UID was not rejected with expected exit 70 (got $probe_candidate_rc)"
require_grep "$WORK/probe-candidate.out" 'response=.*REJECT' "candidate probe response was not REJECT"
log "probe_socket candidate_uid=$CONSOLE_UID valid_nonce=1 exit=$probe_candidate_rc result=rejected"

printf '%s\n' "wrong-$NONCE" | "$HELPER_BIN" --connect "$PROBE_SOCKET" > "$WORK/probe-root-badnonce.out" 2>&1
probe_badnonce_rc=$?
cat "$WORK/probe-root-badnonce.out"
[ "$probe_badnonce_rc" -eq 70 ] || die "trusted UID with wrong nonce was not rejected (got $probe_badnonce_rc)"
require_grep "$WORK/probe-root-badnonce.out" 'response=.*REJECT' "root wrong-nonce response was not REJECT"
log "probe_socket trusted_uid=0 wrong_nonce=1 exit=$probe_badnonce_rc result=rejected"

printf '%s\n' "$NONCE" | "$HELPER_BIN" --connect "$PROBE_SOCKET" > "$WORK/probe-root-ok.out" 2>&1
probe_ok_rc=$?
cat "$WORK/probe-root-ok.out"
[ "$probe_ok_rc" -eq 0 ] || die "trusted UID authorized exchange failed (got $probe_ok_rc)"
require_grep "$WORK/probe-root-ok.out" 'response=.*OK' "authorized probe exchange was not OK"
require_grep "$WORK/probe-root-ok.out" 'token_match=1' "authorized probe token mismatch"
log "probe_socket trusted_uid=0 valid_nonce=1 exit=$probe_ok_rc result=accepted"

wait_server "probe"
[ "$LAST_SERVER_EXIT" -eq 0 ] || die "probe server exited $LAST_SERVER_EXIT"
cat "$WORK/server-probe.out"
cat "$PROBE_SERVER_LOG"
[ "$(stat -f '%Su:%Sg %Lp %i' "$PROBE_SOCKET" 2>/dev/null || true)" = "$PROBE_SOCKET_STAT_BEFORE" ] || log "probe socket removed after server exit"
require_grep "$PROBE_SERVER_LOG" "peer_uid=$CONSOLE_UID" "probe log missing candidate UID"
grep "peer_uid=$CONSOLE_UID" "$PROBE_SERVER_LOG" | grep -q 'nonce_match=1' || die "candidate probe connection missing valid nonce match"
grep "peer_uid=$CONSOLE_UID" "$PROBE_SERVER_LOG" | grep -q 'accepted=0' || die "candidate probe connection not logged as rejected"
grep "peer_uid=0" "$PROBE_SERVER_LOG" | grep -q 'nonce_match=0' || die "root wrong-nonce connection not logged"
grep "peer_uid=0" "$PROBE_SERVER_LOG" | grep -q 'nonce_match=1' || die "root valid-nonce connection missing nonce match"
grep "peer_uid=0" "$PROBE_SERVER_LOG" | grep -q 'accepted=1' || die "root authorized connection not logged"
if [ "$(grep -c 'accepted=1' "$PROBE_SERVER_LOG")" -ne 1 ]; then
    die "probe server accepted an unexpected number of connections"
fi
if grep -F -f "$NONCE_FILE" "$WORK"/probe-*.out "$PROBE_SERVER_LOG" "$WORK"/server-probe.out >/dev/null 2>&1; then
    die "raw nonce leaked into probe outputs or server log"
fi
if ps -axo command= | grep -F -f "$NONCE_FILE" >/dev/null 2>&1; then
    die "raw nonce visible in process arguments"
fi
log "probe_socket summary accepted_connections=1 candidate_rejected=1 wrong_nonce_rejected=1 raw_nonce_in_outputs=0"

# Protected channel: directory owned root:helper-group 0710, socket helper-only 0600.
PROTECTED_SOCKET="$CHANNEL_SOCKET"
PROTECTED_LOG="$WORK/channel-server.log"
start_server "protected" "$PROTECTED_SOCKET" "$PROTECTED_LOG" "$HELPER_UID" 1 0600 30 "$HELPER_BIN" "$PINNED_EXE_SHA"
chown "$HUSER:$HGROUP" "$PROTECTED_SOCKET" || die "cannot chown protected socket"
PROTECTED_SOCKET_STAT=$(stat -f '%Su:%Sg %Lp %i' "$PROTECTED_SOCKET")
log "protected_channel socket_stat=$PROTECTED_SOCKET_STAT"

printf '%s\n' "$NONCE" | run_as_console "$PROBE_CLIENT" --connect "$PROTECTED_SOCKET" > "$WORK/protected-candidate.out" 2>&1
protected_candidate_rc=$?
cat "$WORK/protected-candidate.out"
[ "$protected_candidate_rc" -eq 77 ] || die "candidate connect to protected channel did not fail with EACCES path (got $protected_candidate_rc)"
require_grep "$WORK/protected-candidate.out" '^connected=0 errno=13 ' "candidate protected-channel connect did not report EACCES errno=13"
log "protected_channel candidate_connect exit=$protected_candidate_rc errno=13 result=denied"

expect_candidate_denied "protected_socket_remove" /bin/rm -f "$PROTECTED_SOCKET"
expect_candidate_denied "protected_socket_move" /bin/mv "$PROTECTED_SOCKET" "$PROTECTED_SOCKET.moved"
expect_candidate_denied "protected_socket_replace" /bin/sh -c "printf x > '$PROTECTED_SOCKET'"
expect_candidate_denied "protected_socket_link" /bin/ln -s "$PROTECTED_SOCKET" "$PROBE_DIR/candidate-link"
PROTECTED_SOCKET_STAT_AFTER=$(stat -f '%Su:%Sg %Lp %i' "$PROTECTED_SOCKET")
[ "$PROTECTED_SOCKET_STAT_AFTER" = "$PROTECTED_SOCKET_STAT" ] || die "protected socket changed after candidate attempts"
log "protected_channel candidate_replace_attempts=4 socket_unchanged=1 stat=$PROTECTED_SOCKET_STAT_AFTER"

run_helper_daemon "protected-helper" --connect "$PROTECTED_SOCKET" 0 --nonce-file "$HELPER_NONCE_FILE"
cat "$LAST_HELPER_OUTPUT"
[ "$LAST_HELPER_EXIT" -eq 0 ] || die "helper authorized channel exchange failed exit=$LAST_HELPER_EXIT"
require_grep "$LAST_HELPER_OUTPUT" 'response=.*OK' "helper channel exchange not OK"
require_grep "$LAST_HELPER_OUTPUT" 'token_match=1' "helper channel token mismatch"

wait_server "protected"
[ "$LAST_SERVER_EXIT" -eq 0 ] || die "protected server exited $LAST_SERVER_EXIT"
cat "$PROTECTED_LOG"
grep "peer_uid=$HELPER_UID" "$PROTECTED_LOG" | grep -q 'accepted=1' || die "protected server missing accepted helper connection"
grep "peer_uid=$HELPER_UID" "$PROTECTED_LOG" | grep -q 'peer_path_match=1' || die "protected server missing peer path match"
grep "peer_uid=$HELPER_UID" "$PROTECTED_LOG" | grep -q 'peer_digest_match=1' || die "protected server missing peer digest match"
grep "peer_uid=$HELPER_UID" "$PROTECTED_LOG" | grep -q 'nonce_match=1' || die "protected server missing nonce match"
if grep -F -f "$NONCE_FILE" "$PROTECTED_LOG" "$WORK/server-protected.out" "$LAST_HELPER_OUTPUT" "$DAEMON_PLIST" >/dev/null 2>&1; then
    die "raw nonce leaked into protected channel output or daemon plist"
fi
if ps -axo command= | grep -F -f "$NONCE_FILE" >/dev/null 2>&1; then
    die "raw nonce visible in process arguments"
fi
if [ -e "$PROTECTED_SOCKET" ]; then
    die "protected socket still present after server exit"
fi
rm -f "$HELPER_NONCE_FILE"
log "protected_channel helper_connect=accepted peer_uid=$HELPER_UID peer_path_match=1 peer_digest_match=1 nonce_match=1 socket_removed=1"
log "protected_channel nonce_exposure=0 argv_exposure=0 plist_exposure=0"

# Pre-consent helper self-check and TCC state.
run_helper_daemon "self-before" --self-check "$HELPER_UID"
cp "$LAST_HELPER_OUTPUT" "$WORK/self-before.out"
cat "$LAST_HELPER_OUTPUT"
[ "$LAST_HELPER_EXIT" -eq 0 ] || die "helper self-check before consent failed exit=$LAST_HELPER_EXIT"
require_grep "$LAST_HELPER_OUTPUT" "^effective_uid=$HELPER_UID real_uid=$HELPER_UID process_pid=" "helper effective uid mismatch before consent"
require_grep "$LAST_HELPER_OUTPUT" "^bundle_id=$BUNDLE_ID\$" "helper bundle id mismatch"
require_grep "$LAST_HELPER_OUTPUT" "^bundle_path=\"$APP\"\$" "helper bundle path mismatch"
require_grep "$LAST_HELPER_OUTPUT" "^executable_path=\"$HELPER_BIN\"\$" "helper executable path mismatch"
require_grep "$LAST_HELPER_OUTPUT" '^window_server_access=1$' "helper lacks WindowServer access"
require_preflight "$LAST_HELPER_OUTPUT" 0
if tcc_helper_has_grant; then
    die "helper already has a ScreenCapture authorization before consent"
fi
log "before_consent helper_identity=verified effective_uid=$HELPER_UID window_server_access=1 preflight=0 tcc_helper_grant=0"

# Candidate real window must exist before pre-consent capture.
log "candidate_launch target=$CANDIDATE_BIN"
start_candidate_for_probe "pre-consent"
wait_for_candidate_process
wait_for_candidate_window "pre-consent"

# Before-consent refusal must be explicit, nonzero, attempt ScreenCaptureKit,
# and leave no image.
PRE_CAPTURE_OUT=$(helper_output_for "capture-before")
rm -f "$PRE_CAPTURE_OUT" "$OUTPUT_DIR/before.png"
# The grant-absent ScreenCaptureKit attempt can make the system raise its
# consent alert; allow cleanup to establish ownership from that prompt's text.
CONSENT_REQUESTED=1
run_helper_daemon "capture-before" --capture-window "$CAND_PID" "$OUTPUT_DIR/before.png"
cp "$LAST_HELPER_OUTPUT" "$WORK/capture-before.out"
cat "$LAST_HELPER_OUTPUT"
[ "$LAST_HELPER_EXIT" -eq 4 ] || die "before-consent refusal exit was $LAST_HELPER_EXIT, expected explicit refusal exit 4"
require_grep "$LAST_HELPER_OUTPUT" '^refused=1$' "before-consent capture did not report explicit refusal"
require_grep "$LAST_HELPER_OUTPUT" '^reason=screen-capture-authorization-absent$' "before-consent refusal reason missing"
require_grep "$LAST_HELPER_OUTPUT" '^status=refused$' "before-consent capture status not refused"
require_grep "$LAST_HELPER_OUTPUT" '^preflight=0$' "before-consent preflight was not false"
require_grep "$LAST_HELPER_OUTPUT" '^sck_attempted=1$' "before-consent capture did not attempt ScreenCaptureKit"
require_grep "$LAST_HELPER_OUTPUT" '^sck_denied=1$' "before-consent ScreenCaptureKit attempt was not denied"
require_grep "$LAST_HELPER_OUTPUT" '^sck_error_domain=com\.apple\.ScreenCaptureKit\.SCStreamErrorDomain code=-3801 ' "before-consent ScreenCaptureKit denial was not the authorization-denied error code -3801"
require_grep "$LAST_HELPER_OUTPUT" "^effective_uid=$HELPER_UID real_uid=$HELPER_UID process_pid=" "before-consent helper uid mismatch"
require_grep "$LAST_HELPER_OUTPUT" '^window_server_access=1$' "before-consent helper lacked WindowServer access"
if [ -e "$OUTPUT_DIR/before.png" ]; then
    die "before-consent refusal wrote an image"
fi
log "before_consent_capture exit=4 refused=1 preflight=0 sck_attempted=1 sck_denied=1 image_present=0"

# Negative control: the operator-credential route must refuse while the
# candidate is running, and the candidate must not observe the root work dir.
if operator_auth_route_clear; then
    die "negative control failed: operator auth route guard did not detect running candidate"
fi
log "negative candidate action=operator_auth_while_candidate_running guard=refused"
expect_candidate_denied "work_dir_list_while_running" /bin/ls "$WORK"
stop_candidate_processes "before-consent-operator-auth" || die "could not stop candidate before operator credential entry"
if ! operator_auth_route_clear; then
    log "operator_auth_route candidate_processes_present=$(candidate_matching_pids | tr '\n' ',')"
    die "candidate process remained before operator credential entry"
fi
log "operator_auth_route candidate_stopped=1 candidate_processes=0"

# ============================== SCRIPTED CONSENT (NO LIVE OPERATOR) =========
log "consent_request_begin"
CONSENT_REQUESTED=1
run_helper_daemon "request-consent" --request-consent
cp "$LAST_HELPER_OUTPUT" "$WORK/request-consent.out"
cat "$LAST_HELPER_OUTPUT"
[ "$LAST_HELPER_EXIT" -eq 0 ] || die "request-consent helper job exited $LAST_HELPER_EXIT"
require_grep "$LAST_HELPER_OUTPUT" "^effective_uid=$HELPER_UID real_uid=$HELPER_UID process_pid=" "request-consent helper uid mismatch"
require_grep "$LAST_HELPER_OUTPUT" '^window_server_access=1$' "request-consent helper lacked WindowServer access"
require_grep "$LAST_HELPER_OUTPUT" '^preflight_before=0$' "consent request did not start with preflight false"
require_grep "$LAST_HELPER_OUTPUT" '^preflight_after=0$' "consent request unexpectedly granted access"
if tcc_helper_has_grant; then
    die "helper obtained authorization without consent"
fi
log "consent_requested helper_preflight_after=0 helper_grant=0"

# The system consent alert must name the helper and be actionable. Record its
# PID from System Events together with the prompt text naming this run's unique
# bundle so teardown can dismiss only a verified probe-owned alert.
PROMPT_FOUND=0
PROMPT_PID=""
PROMPT_START=""
for i in $(seq 1 10); do
    if inspect_consent_alert "$WORK/prompt-inspect.out"; then
        PROMPT_PID=$(sed -n 's/^\([0-9][0-9]*\)|.*/\1/p' "$WORK/prompt-inspect.out" | head -1)
        PROMPT_START=""
        if [ -n "$PROMPT_PID" ] && pid_alive "$PROMPT_PID" && ps -p "$PROMPT_PID" -o command= 2>/dev/null | grep -Fq "universalAccessAuthWarn"; then
            PROMPT_START=$(process_start_epoch "$PROMPT_PID" || true)
        fi
        if [ -n "$PROMPT_PID" ] && [ -n "$PROMPT_START" ] && grep -q 'Screen Recording' "$WORK/prompt-inspect.out" && grep -qF "$CHECKBOX_NAME" "$WORK/prompt-inspect.out" && grep -q 'Open System Settings' "$WORK/prompt-inspect.out"; then
            PROMPT_FOUND=1
            CONSENT_ALERT_PID="$PROMPT_PID"
            CONSENT_ALERT_START="$PROMPT_START"
            break
        fi
    fi
    sleep 1
done
[ "$PROMPT_FOUND" -eq 1 ] || {
    cat "$WORK/prompt-inspect.out" >&2 || true
    die "helper-specific Screen Recording consent alert was not observed"
}
log "consent_alert_prompt=$(flat < "$WORK/prompt-inspect.out")"
log "ui_ownership app=consent-alert pid=$CONSENT_ALERT_PID start_epoch=$CONSENT_ALERT_START verified=1 method=prompt_names_run_bundle"

EXISTING_SETTINGS=$(settings_pids)
if [ -n "$EXISTING_SETTINGS" ]; then
    die "System Settings is already running before probe opened it"
fi
if ! open_settings_pane_owned "x-apple.systempreferences:com.apple.preference.security?Privacy_ScreenCapture"; then
    die "System Settings launch-specific ownership could not be established"
fi
log "consent_alert_action=opened_system_settings_owned"

CHECKBOX_FOUND=0
for i in $(seq 1 25); do
    settings_checkboxes > "$WORK/settings-checkboxes.out" 2>/dev/null || true
    if grep -qx "$CHECKBOX_NAME=0" "$WORK/settings-checkboxes.out" || grep -qx "$BUNDLE_NAME=0" "$WORK/settings-checkboxes.out"; then
        CHECKBOX_FOUND=1
        log "settings_checkboxes_ready poll=$i"
        break
    fi
    sleep 1
done
if [ "$CHECKBOX_FOUND" -ne 1 ]; then
    cat "$WORK/settings-checkboxes.out" >&2 || true
    die "helper checkbox not present in Screen Recording settings"
fi
log "settings_checkboxes_before=$(grep -v '^$' "$WORK/settings-checkboxes.out" | tr '\n' ',' )"
if ! grep -qx 'bash=1' "$WORK/settings-checkboxes.out" && ! grep -qx 'tart-guest-agent=1' "$WORK/settings-checkboxes.out"; then
    log "settings_baseline_grants_observed=0"
else
    log "settings_baseline_grants_observed=1"
fi

if ! require_owned_settings_pid; then
    die "System Settings target unverified before toggle click"
fi
run_as_console /usr/bin/osascript > "$WORK/click-toggle.out" 2>&1 <<EOF
tell application "System Events"
  set targetPID to $SETTINGS_PID
  set matchingProcs to (every application process whose unix id is targetPID)
  if (count of matchingProcs) is not 1 then error "target_pid_ambiguous"
  set targetProc to item 1 of matchingProcs
  if ((name of targetProc) as text) is not "System Settings" then error "target_pid_name_mismatch"
  tell targetProc
    set frontmost to true
    if (count of windows) is not 1 then error "expected_single_window"
    set targetBase to "$CHECKBOX_NAME"
    repeat 10 times
      try
        set warm to entire contents of window 1
        delay 0.3
        set allElements to entire contents of window 1
        repeat with e in allElements
          try
            set elementName to (name of e as text)
            if (role of e as text) is "AXCheckBox" and (elementName is targetBase or elementName is (targetBase & ".app")) then
              log "toggle_before=" & ((value of e as text) as text)
              click e
              log "clicked_helper_toggle"
              return
            end if
          end try
        end repeat
      end try
      delay 0.5
    end repeat
    error "helper checkbox not found while clicking"
  end tell
end tell
EOF
[ $? -eq 0 ] || { cat "$WORK/click-toggle.out" >&2; die "failed to click helper checkbox"; }
grep -q 'clicked_helper_toggle' "$WORK/click-toggle.out" || { cat "$WORK/click-toggle.out" >&2; die "helper checkbox click not confirmed"; }
log "consent_toggle clicked=1"

SHEET_FOUND=0
for i in $(seq 1 15); do
    inspect_sheet "$WORK/sheet-inspect.out" || true
    if grep -q 'Modify Settings' "$WORK/sheet-inspect.out" && grep -q 'Privacy' "$WORK/sheet-inspect.out"; then
        SHEET_FOUND=1
        break
    fi
    sleep 0.5
done
[ "$SHEET_FOUND" -eq 1 ] || { cat "$WORK/sheet-inspect.out" >&2 || true; die "system authorization sheet did not appear"; }
log "consent_sheet_present=1"

if ! submit_operator_auth "$WORK/sheet-auth.out"; then
    cat "$WORK/sheet-auth.out" >&2 || true
    die "authorization sheet submission failed"
fi
log "consent_sheet_auth_result=$(flat < "$WORK/sheet-auth.out")"
grep -q 'clicked_modify_settings' "$WORK/sheet-auth.out" || { cat "$WORK/sheet-auth.out" >&2; die "Modify Settings click not confirmed"; }
log "consent_sheet_confirm clicked=modify_settings"

SHEET_CLOSED=0
for i in $(seq 1 15); do
    sleep 0.5
    SHEET_STATE=$(inspect_sheet "$WORK/sheet-after-submit.out"; cat "$WORK/sheet-after-submit.out" 2>/dev/null || true)
    case "$SHEET_STATE" in
        NO_SHEET*|NO_WINDOW*)
            SHEET_CLOSED=1
            log "consent_sheet_after_submit_state=$(printf '%s' "$SHEET_STATE" | flat)"
            break
            ;;
    esac
done
if [ "$SHEET_CLOSED" -ne 1 ]; then
    log "consent_sheet_after_submit_state=$(printf '%s' "$SHEET_STATE" | flat)"
fi

GRANT_SEEN=0
for i in $(seq 1 20); do
    if tcc_helper_has_grant; then
        GRANT_SEEN=1
        break
    fi
    sleep 0.5
done
if [ "$GRANT_SEEN" -ne 1 ]; then
    sqlite3 -readonly "$TCC_DB" "SELECT service,client,client_type,auth_value,auth_reason FROM access WHERE client IN ('$APP','$BUNDLE_ID','$HELPER_BIN');" >&2 2>/dev/null || true
    die "scripted helper approval did not produce a helper ScreenCapture authorization"
fi
tcc_screen_grants > "$WORK/grants-after-approval.txt"
tcc_helper_rows_exact > "$WORK/helper-tcc-after-approval.txt"
log "approval helper_tcc_rows=$(tr '\n' ';' < "$WORK/helper-tcc-after-approval.txt")"

LC_ALL=C sort "$WORK/grants-baseline.txt" > "$WORK/grants-baseline.sorted"
LC_ALL=C sort "$WORK/grants-after-approval.txt" > "$WORK/grants-after-approval.sorted"
LC_ALL=C comm -13 "$WORK/grants-baseline.sorted" "$WORK/grants-after-approval.sorted" > "$WORK/grants-added.txt"
[ -s "$WORK/grants-added.txt" ] || die "approval did not add a ScreenCapture grant"
while IFS= read -r line; do
    [ -n "$line" ] || continue
    case "$line" in
        "$APP|"*|"$BUNDLE_ID|"*|"$HELPER_BIN|"*) ;;
        *) die "approval added an unexpected ScreenCapture grant: $line" ;;
    esac
done < "$WORK/grants-added.txt"
log "approval_grant_counts baseline=$(wc -l < "$WORK/grants-baseline.txt" | tr -d ' ') after=$(wc -l < "$WORK/grants-after-approval.txt" | tr -d ' ') added=$(wc -l < "$WORK/grants-added.txt" | tr -d ' ')"
log "approval_added_grants=$(tr '\n' ';' < "$WORK/grants-added.txt")"
REMOVED_GRANTS=$(LC_ALL=C comm -23 "$WORK/grants-baseline.sorted" "$WORK/grants-after-approval.sorted")
if [ -n "$REMOVED_GRANTS" ]; then
    printf '%s\n' "$REMOVED_GRANTS" >&2
    die "approval unexpectedly removed baseline ScreenCapture grants"
fi
log "approval_diff only_helper_identity=1 baseline_grants_preserved=1"
log "consent_method=scripted-system-events-automation live_operator=0 real_operator_consent=unproven consent_criterion=NO-GO"

SELF_AFTER_OK=0
for attempt in 1 2 3 4 5 6 7 8; do
    run_helper_daemon "self-after-approval" --self-check "$HELPER_UID"
    cp "$LAST_HELPER_OUTPUT" "$WORK/self-after-approval.out"
    cat "$LAST_HELPER_OUTPUT"
    if [ "$LAST_HELPER_EXIT" -eq 0 ] && grep -q '^preflight=1$' "$LAST_HELPER_OUTPUT"; then
        SELF_AFTER_OK=1
        log "self_after_approval attempt=$attempt preflight=1"
        break
    fi
    log "self_after_approval attempt=$attempt exit=$LAST_HELPER_EXIT preflight=$(sed -n 's/^preflight=//p' "$LAST_HELPER_OUTPUT" | head -1)"
    sleep 2
done
[ "$SELF_AFTER_OK" -eq 1 ] || die "helper self-check preflight did not become true after approval"
require_grep "$LAST_HELPER_OUTPUT" "^effective_uid=$HELPER_UID real_uid=$HELPER_UID process_pid=" "helper effective uid mismatch after approval"
require_grep "$LAST_HELPER_OUTPUT" '^window_server_access=1$' "helper lacks WindowServer access after approval"
require_preflight "$LAST_HELPER_OUTPUT" 1
SELF_AFTER_PID=$(sed -n 's/^effective_uid=[0-9][0-9]* real_uid=[0-9][0-9]* process_pid=\([0-9][0-9]*\).*$/\1/p' "$LAST_HELPER_OUTPUT" | head -1)
[ -n "$SELF_AFTER_PID" ] || die "post-approval self-check output missing helper pid"
collect_attribution "post-approval" 60 0 "$SELF_AFTER_PID"
log "after_approval helper_effective_uid=$HELPER_UID helper_window_server_access=1 helper_preflight=1 self_check_pid=$SELF_AFTER_PID"
if ! close_settings_ui; then
    die "could not close System Settings before relaunching candidate"
fi
log "settings_closed_after_approval=1"

# Relaunch the candidate only after the operator credential sheet is gone.
start_candidate_for_probe "capture"
wait_for_candidate_process
wait_for_candidate_window "capture"

# ============================================ HELPER-ATTRIBUTED CAPTURE ======
CAPTURE_PNG="$OUTPUT_DIR/capture.png"
rm -f "$CAPTURE_PNG"
run_helper_daemon "capture-after" --capture-window "$CAND_PID" "$CAPTURE_PNG"
cp "$LAST_HELPER_OUTPUT" "$WORK/capture-after.out"
cat "$LAST_HELPER_OUTPUT"
CAPTURE_RC=$LAST_HELPER_EXIT
[ "$CAPTURE_RC" -eq 0 ] || die "helper-attributed capture failed exit=$CAPTURE_RC"
require_grep "$WORK/capture-after.out" '^status=ok$' "capture status not ok"
require_grep "$WORK/capture-after.out" "^effective_uid=$HELPER_UID real_uid=$HELPER_UID process_pid=" "capture helper uid mismatch"
CAPTURE_HELPER_PID=$(sed -n 's/^.*process_pid=\([0-9][0-9]*\).*$/\1/p' "$WORK/capture-after.out" | head -1)
[ -n "$CAPTURE_HELPER_PID" ] || die "capture output missing helper process pid"
require_grep "$WORK/capture-after.out" "^bundle_id=$BUNDLE_ID\$" "capture helper bundle id mismatch"
require_grep "$WORK/capture-after.out" "^bundle_path=\"$APP\"\$" "capture helper bundle path mismatch"
require_grep "$WORK/capture-after.out" "^executable_path=\"$HELPER_BIN\"\$" "capture helper executable mismatch"
require_grep "$WORK/capture-after.out" '^window_server_access=1$' "capture helper lacked WindowServer access"
require_grep "$WORK/capture-after.out" "^pid=$CAND_PID\$" "capture candidate pid mismatch"
require_grep "$WORK/capture-after.out" '^preflight=1$' "capture preflight not true"
require_grep "$WORK/capture-after.out" "^shareable_owner_pid=$CAND_PID\$" "shareable window owner pid mismatch"
require_grep "$WORK/capture-after.out" '^shareable_owner_pid_match=1$' "shareable owner pid not corroborated"
require_grep "$WORK/capture-after.out" '^shareable_window_id_match=1$' "shareable window id not corroborated"
require_grep "$WORK/capture-after.out" '^shareable_frame_size_match=1$' "shareable frame size mismatch"
require_grep "$WORK/capture-after.out" '^point_pixel_scale_match=1$' "point-pixel scale mismatch"
require_grep "$WORK/capture-after.out" '^filter_pixels_match=1$' "filter content pixel size mismatch"
require_grep "$WORK/capture-after.out" '^shareable_pixels_match=1$' "shareable frame pixel size mismatch"
require_grep "$WORK/capture-after.out" '^geometry_precheck=1$' "capture geometry precheck failed"
CAPTURE_WINDOW_ID=$(sed -n 's/^window_id=\([0-9][0-9]*\)$/\1/p' "$WORK/capture-after.out" | head -1)
[ -n "$CAPTURE_WINDOW_ID" ] || die "capture output missing window id"
require_grep "$WORK/capture-after.out" '^geometry_exact=1$' "capture geometry not exact"
require_grep "$WORK/capture-after.out" '^non_uniform=1$' "capture image blank or uniform"
require_grep "$WORK/capture-after.out" '^content_stats_rect=0,[1-9][0-9]* ' "capture stats were not computed on content area below title bar"
CAPTURE_UNIQUE=$(sed -n 's/^unique_colors=\([0-9][0-9]*\)$/\1/p' "$WORK/capture-after.out" | head -1)
CAPTURE_STDDEV=$(sed -n 's/^luma_stddev=\([0-9.]*\)$/\1/p' "$WORK/capture-after.out" | head -1)
CAPTURE_NONBG=$(sed -n 's/^non_background_ratio=\([0-9.]*\)$/\1/p' "$WORK/capture-after.out" | head -1)
CAPTURE_EXPECT_W=$(sed -n 's/^expected_pixel_width=\([0-9][0-9]*\)$/\1/p' "$WORK/capture-after.out" | head -1)
CAPTURE_EXPECT_H=$(sed -n 's/^expected_pixel_height=\([0-9][0-9]*\)$/\1/p' "$WORK/capture-after.out" | head -1)
CAPTURE_IMAGE_W=$(sed -n 's/^image_width=\([0-9][0-9]*\)$/\1/p' "$WORK/capture-after.out" | head -1)
CAPTURE_IMAGE_H=$(sed -n 's/^image_height=\([0-9][0-9]*\)$/\1/p' "$WORK/capture-after.out" | head -1)
CAPTURE_SCALE=$(sed -n 's/^display_scale=//p' "$WORK/capture-after.out" | head -1)
CAPTURE_FILTER_RECT=$(sed -n 's/^filter_content_rect=//p' "$WORK/capture-after.out" | head -1)
CAPTURE_TITLE_BAR=$(sed -n 's/^content_title_bar_pixels=//p' "$WORK/capture-after.out" | head -1)
[ -n "$CAPTURE_UNIQUE" ] && [ "$CAPTURE_UNIQUE" -ge 8 ] || die "capture unique colors below threshold"
awk -v value="$CAPTURE_STDDEV" 'BEGIN { exit (value + 0 >= 2.0) ? 0 : 1 }' || die "capture luma stddev below threshold"
awk -v value="$CAPTURE_NONBG" 'BEGIN { exit (value + 0 >= 0.01) ? 0 : 1 }' || die "capture non-background ratio below threshold"
[ "$CAPTURE_EXPECT_W" = "$CAPTURE_IMAGE_W" ] && [ "$CAPTURE_EXPECT_H" = "$CAPTURE_IMAGE_H" ] || die "capture image dimensions do not match expected"
[ -f "$CAPTURE_PNG" ] || die "capture PNG missing at $CAPTURE_PNG"
CAPTURE_PNG_SHA=$(shasum -a 256 "$CAPTURE_PNG" | awk '{print $1}')
CAPTURE_PNG_BYTES=$(stat -f '%z' "$CAPTURE_PNG")
log "capture_ok window_id=$CAPTURE_WINDOW_ID owner_pid=$CAND_PID display_scale=$CAPTURE_SCALE filter_content_rect=$CAPTURE_FILTER_RECT expected=${CAPTURE_EXPECT_W}x${CAPTURE_EXPECT_H} image=${CAPTURE_IMAGE_W}x${CAPTURE_IMAGE_H} content_title_bar_pixels=$CAPTURE_TITLE_BAR unique_colors=$CAPTURE_UNIQUE luma_stddev=$CAPTURE_STDDEV non_background_ratio=$CAPTURE_NONBG png_bytes=$CAPTURE_PNG_BYTES png_sha256=$CAPTURE_PNG_SHA"
rm -f "$CAPTURE_PNG"

collect_attribution "post-capture" 60 1 "$CAPTURE_HELPER_PID"
if [ -n "$CAPTURE_HELPER_PID" ] && grep -q "pid=$CAPTURE_HELPER_PID" "$WORK/tccd-post-capture-excerpt.log" 2>/dev/null; then
    log "post_capture_attribution capture_helper_pid=$CAPTURE_HELPER_PID observed_in_tccd=1"
else
    log "post_capture_attribution capture_helper_pid=${CAPTURE_HELPER_PID:-none} observed_in_tccd=0 helper_identity_verified=1"
fi
if [ -f "$CAPTURE_PNG" ]; then
    die "capture PNG was not removed from guest output directory"
fi
log "capture_output_removed image_present=0"

stop_candidate_processes "before-revocation-operator-auth" || die "could not stop candidate before revocation"
if ! operator_auth_route_clear; then
    log "operator_auth_route candidate_processes_present=$(candidate_matching_pids | tr '\n' ',')"
    die "candidate process remained before revocation"
fi
log "operator_auth_route candidate_stopped=1 candidate_processes=0 phase=revocation"

# ============================================ REVOKE CONSENT AND VERIFY ======
log "revoke_consent_begin method=system-settings-ui"
if ! revoke_consent_ui; then
    die "supported System Settings consent revocation failed"
fi
REVOKED=0
for i in $(seq 1 20); do
    if ! tcc_helper_has_grant; then
        REVOKED=1
        break
    fi
    sleep 0.5
done
[ "$REVOKED" -eq 1 ] || die "helper ScreenCapture grant remained after UI revocation"
tcc_helper_rows_exact > "$WORK/helper-tcc-after-reset.txt"
if [ -n "$(cat "$WORK/helper-tcc-after-reset.txt")" ]; then
    log "revoke helper_tcc_rows=$(tr '\n' ';' < "$WORK/helper-tcc-after-reset.txt")"
else
    log "revoke helper_tcc_rows=none"
fi
log "revoke helper_grant_present=0 method=system-settings-ui ui_status=ok"

run_helper_daemon "self-after-revoke" --self-check "$HELPER_UID"
cp "$LAST_HELPER_OUTPUT" "$WORK/self-after-revoke.out"
cat "$LAST_HELPER_OUTPUT"
[ "$LAST_HELPER_EXIT" -eq 0 ] || die "helper self-check after revocation failed exit=$LAST_HELPER_EXIT"
require_preflight "$LAST_HELPER_OUTPUT" 0
log "after_revoke helper_preflight=0"
if ! close_settings_ui; then
    die "could not close System Settings after revocation"
fi
log "settings_closed_after_revoke=1"

start_candidate_for_probe "post-revoke"
wait_for_candidate_process
wait_for_candidate_window "post-revoke"

rm -f "$OUTPUT_DIR/revoked.png"
run_helper_daemon "capture-after-revoke" --capture-window "$CAND_PID" "$OUTPUT_DIR/revoked.png"
cp "$LAST_HELPER_OUTPUT" "$WORK/capture-after-revoke.out"
cat "$LAST_HELPER_OUTPUT"
[ "$LAST_HELPER_EXIT" -eq 4 ] || die "capture after revocation exit was $LAST_HELPER_EXIT, expected refusal 4"
require_grep "$WORK/capture-after-revoke.out" '^refused=1$' "post-revocation capture did not refuse"
require_grep "$WORK/capture-after-revoke.out" '^reason=screen-capture-authorization-absent$' "post-revocation refusal reason missing"
require_grep "$WORK/capture-after-revoke.out" '^status=refused$' "post-revocation status not refused"
require_grep "$WORK/capture-after-revoke.out" '^sck_attempted=1$' "post-revocation capture did not attempt ScreenCaptureKit"
require_grep "$WORK/capture-after-revoke.out" '^sck_denied=1$' "post-revocation ScreenCaptureKit attempt was not denied"
require_grep "$WORK/capture-after-revoke.out" '^sck_error_domain=com\.apple\.ScreenCaptureKit\.SCStreamErrorDomain code=-3801 ' "post-revocation ScreenCaptureKit denial was not the authorization-denied error code -3801"
if [ -e "$OUTPUT_DIR/revoked.png" ]; then
    die "post-revocation refusal wrote an image"
fi
log "after_revoke_capture exit=4 refused=1 sck_attempted=1 sck_denied=1 image_present=0"
stop_candidate_processes "after-post-revoke-capture" || die "could not stop candidate after post-revocation capture"

# Guarded regression: a foreign System Settings instance launched after the
# probe's absence check and after the open marker (as another run could do)
# must never be claimed or signalled by probe ownership or cleanup. The
# fixture is left alive through cleanup to prove it survives, then its
# launcher closes it with identity re-verification.
if ! ui_ownership_regression; then
    ui_ownership_regression_fixture_cleanup || true
    die "guarded foreign Settings ownership regression failed"
fi

# ================================================================== DONE =====
cleanup
FIXTURE_CLEANUP_OK=1
if ! ui_ownership_regression_fixture_cleanup; then
    FIXTURE_CLEANUP_OK=0
fi
if [ "$CLEANUP_OK" -ne 1 ] || [ "$FIXTURE_CLEANUP_OK" -ne 1 ]; then
    log "probe_result=NO-GO cleanup_failed=1 consent_criterion=NO-GO"
    exit 1
fi
# The acceptance criterion requires explicit helper-specific ScreenCapture
# consent without relying on pre-existing automation permissions. This harness
# drives System Settings through scripted System Events automation as the
# console user, so the consent criterion is not proven and the verdict is
# NO-GO even though the capture, refusal, attribution, geometry, cleanup, and
# guarded UI-ownership regression checks passed.
log "probe_result=NO-GO consent_criterion=unproven reason=scripted_system_events_automation_not_live_operator_consent cleanup=ok"
exit 1
