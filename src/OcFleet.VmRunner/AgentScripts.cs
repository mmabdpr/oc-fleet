namespace OcFleet.VmRunner;

/// <summary>
/// Builds the guest shell scripts that launch and stop the run-owned attestation agent. The
/// scripts are pure text so the exact shell behavior can be verified with a real interpreter.
/// </summary>
internal static class AgentScripts
{
    private const int StopGraceSeconds = 5;
    private const int RegistrationSeconds = 5;
    internal const string RegistrationFailedMessage = "agent registration failed";
    public const string ChannelRoot = "/var/run/oc-fleet-ui-isolation";
    public const string DefaultGuestRoot = "/tmp/oc-fleet-ui";

    /// <summary>
    /// True when a guest root is a safe absolute directory path that can be joined with a run
    /// identity: absolute, not the filesystem root, and with no empty, ".", or ".." segment,
    /// control character, or Unicode replacement character.
    /// </summary>
    public static bool IsValidGuestRoot(string guestRoot)
    {
        if (guestRoot.Length < 2
            || guestRoot[0] != '/'
            || guestRoot.Any(character => char.IsControl(character) || character == '\uFFFD'))
        {
            return false;
        }

        foreach (var segment in guestRoot[1..].Split('/'))
        {
            if (segment.Length == 0 || segment is "." or "..")
            {
                return false;
            }
        }

        return true;
    }

    // Fails unless the full process listing succeeds and shows no agent for the run. The match
    // string is assembled at run time so the script's own command line never matches itself.
    private const string NoMarkedProcess =
        "needle=\"--run $marker\"; "
        + "all=\"$(ps -ww -A -o args= 2>&1)\" || { echo \"cannot list processes: $all\" >&2; exit 1; }; "
        + "case \"$all\" in *\"$needle\"*) echo \"an agent for run $marker is still running\" >&2; exit 1;; esac";

    private const string Wrapper =
        "'echo $$ > \"$1.tmp\" && mv \"$1.tmp\" \"$1\" && shift && exec \"$@\"'";

    public static string PidPath(string channelDirectory, string runId) =>
        $"{channelDirectory}/agent-{runId}.pid";

    /// <summary>Per-run guest channel directory under the shared channel root.</summary>
    public static string ChannelDirectory(string runId) => $"{ChannelRoot}/{runId}";

    /// <summary>Per-run socket path inside the run's own channel directory.</summary>
    public static string SocketPath(string runId) => $"{ChannelDirectory(runId)}/attest.sock";

    /// <summary>Per-run readiness file inside the run's own channel directory.</summary>
    public static string ReadyPath(string runId) => $"{ChannelDirectory(runId)}/ready";

    /// <summary>Per-run agent pid record inside the run's own channel directory.</summary>
    public static string RunPidPath(string runId) => PidPath(ChannelDirectory(runId), runId);

    /// <summary>Per-run agent log path in the guest log directory.</summary>
    public static string LogPath(string runId) => $"/tmp/oc-fleet-ui-attest-{runId}.log";

    /// <summary>
    /// Per-run temporary directory exposed to the suite as TMPDIR. It lives under the guest's
    /// shared /tmp so snap-confined browsers can create profiles inside it, while remaining
    /// unique to each run.
    /// </summary>
    public static string TempPath(string runId) => $"/tmp/oc-fleet-ui-tmp-{runId}";

    /// <summary>
    /// Removes exactly the guest paths owned by one run identity: its workspace directory, its
    /// channel directory, its temporary directory, and its agent log. Before removing anything it
    /// reaps guest processes owned by that run: a process owns the run when its exact environment
    /// entry <c>OC_FLEET_UI_ISOLATION_RUN</c> equals the run id or its argv holds the run's
    /// temporary or workspace directory path at a path boundary, including the /private-prefixed
    /// form of a /tmp path when a macOS symlink is resolved. Ownership is never inferred from a
    /// process name, user, or age. The script assembles the full paths from separate root and run
    /// id pieces at run time so its own command line never carries them and cannot match itself.
    /// It excludes itself and its ancestors, rechecks ownership before each signal, escalates from
    /// TERM to KILL after a bounded wait, repeats the scan-and-signal round once more to catch
    /// processes spawned while waiting, and verifies no owned process remains before deleting any
    /// path. It prints only reaped and remaining counts and never environments. A listing failure,
    /// a failed ownership check, or a surviving owned process exits nonzero before any removal, so
    /// the caller keeps the ownership record. Every removal is idempotent, so repeating the
    /// command succeeds after a partial or complete cleanup.
    /// </summary>
    public static string RemoveStaleRun(string guestRoot, string channelRoot, string logDirectory, string runId, string procRoot = "/proc")
    {
        var guestRootArgument = ShellQuote.Quote(guestRoot);
        var channelRootArgument = ShellQuote.Quote(channelRoot);
        var logRootArgument = ShellQuote.Quote(logDirectory);
        var procRootArgument = ShellQuote.Quote(procRoot);
        return $$"""
            set -eu
            unset OC_FLEET_UI_ISOLATION_RUN
            run_id={{ShellQuote.Quote(runId)}}
            guest_root={{guestRootArgument}}
            channel_root={{channelRootArgument}}
            log_root={{logRootArgument}}
            proc_root={{procRootArgument}}
            temp_path="$log_root/oc-fleet-ui-tmp-$run_id"
            guest_run="$guest_root/$run_id"
            channel_dir="$channel_root/$run_id"
            log_path="$log_root/oc-fleet-ui-attest-$run_id.log"
            marker="OC_FLEET_UI_ISOLATION_RUN=$run_id"

            fail() {
              echo "$1" >&2
              exit 1
            }

            excluded=" $$ "
            cur=$$
            while :; do
              ppid_out="$(ps -ww -o ppid= -p "$cur" 2>/dev/null)" || fail "cannot inspect process ancestors"
              ppid="$(printf '%s' "$ppid_out" | tr -d '[:space:]')" || fail "cannot inspect process ancestors"
              if [ -z "$ppid" ]; then fail "cannot inspect process ancestors"; fi
              if printf '%s' "$ppid" | grep -E -q '^[0-9]+$'; then :; else fail "cannot inspect process ancestors"; fi
              excluded="$excluded$ppid "
              if [ "$ppid" -le 1 ] || [ "$ppid" = "$cur" ]; then break; fi
              cur="$ppid"
            done

            scan_plain_awk='
            function is_ws(c) { return c == " " || c == "\t" || c == "\r" }
            function ltrim(s,   i, n, c) {
              n = length(s)
              i = 1
              while (i <= n) {
                c = substr(s, i, 1)
                if (is_ws(c) == 0) break
                i = i + 1
              }
              return substr(s, i)
            }
            function is_before(c) {
              if (c == "") return 1
              if (is_ws(c)) return 1
              if (c == "\"" || c == "=" || c == ":" || c == "," || c == ";" || c == "(" || c == "[" || c == "{") return 1
              return 0
            }
            function is_after(c) {
              if (is_before(c)) return 1
              if (c == "/" || c == ")" || c == "]" || c == "}") return 1
              return 0
            }
            function has_path(hay, needle,   len, pos, before, after, rest, nxt) {
              len = length(needle)
              if (len == 0) return 0
              pos = index(hay, needle)
              while (pos > 0) {
                before = ""
                if (pos > 1) before = substr(hay, pos - 1, 1)
                after = substr(hay, pos + len, 1)
                if (is_before(before) == 1 && is_after(after) == 1) return 1
                rest = substr(hay, pos + 1)
                nxt = index(rest, needle)
                if (nxt == 0) return 0
                pos = pos + nxt
              }
              return 0
            }
            function is_number(s,   i, n, c) {
              n = length(s)
              if (n == 0) return 0
              i = 1
              while (i <= n) {
                c = substr(s, i, 1)
                if (index("0123456789", c) == 0) return 0
                i = i + 1
              }
              return 1
            }
            BEGIN {
              temp = ENVIRON["OC_REAP_TEMP"]
              guest = ENVIRON["OC_REAP_GUEST"]
              temp_private = ""
              if (substr(temp, 1, 5) == "/tmp/") temp_private = "/private" temp
              guest_private = ""
              if (substr(guest, 1, 5) == "/tmp/") guest_private = "/private" guest
              excluded = ENVIRON["OC_REAP_EXCLUDED"]
            }
            {
              line = ltrim($0)
              if (length(line) == 0) next
              n = length(line)
              i = 1
              while (i <= n) {
                c = substr(line, i, 1)
                if (is_ws(c) == 1) break
                i = i + 1
              }
              pid = substr(line, 1, i - 1)
              if (is_number(pid) == 0) {
                print "cannot parse process listing" > "/dev/stderr"
                exit 2
              }
              if (index(excluded, " " pid " ") > 0) next
              owned = 0
              if (has_path(line, temp) == 1 || has_path(line, guest) == 1 || has_path(line, temp_private) == 1 || has_path(line, guest_private) == 1) owned = 1
              print pid " " owned
            }
            '

            env_awk='
            function is_ws(c) { return c == " " || c == "\t" || c == "\r" }
            function ltrim(s,   i, n, c) {
              n = length(s)
              i = 1
              while (i <= n) {
                c = substr(s, i, 1)
                if (is_ws(c) == 0) break
                i = i + 1
              }
              return substr(s, i)
            }
            function is_number(s,   i, n, c) {
              n = length(s)
              if (n == 0) return 0
              i = 1
              while (i <= n) {
                c = substr(s, i, 1)
                if (index("0123456789", c) == 0) return 0
                i = i + 1
              }
              return 1
            }
            function has_token(hay, token,   len, pos, before, after, rest, nxt) {
              len = length(token)
              if (len == 0) return 0
              pos = index(hay, token)
              while (pos > 0) {
                before = ""
                if (pos > 1) before = substr(hay, pos - 1, 1)
                after = substr(hay, pos + len, 1)
                if ((before == "" || is_ws(before) == 1) && (after == "" || is_ws(after) == 1)) return 1
                rest = substr(hay, pos + 1)
                nxt = index(rest, token)
                if (nxt == 0) return 0
                pos = pos + nxt
              }
              return 0
            }
            BEGIN {
              marker = ENVIRON["OC_REAP_MARKER"]
              excluded = ENVIRON["OC_REAP_EXCLUDED"]
            }
            {
              line = ltrim($0)
              if (length(line) == 0) next
              n = length(line)
              i = 1
              while (i <= n) {
                c = substr(line, i, 1)
                if (is_ws(c) == 1) break
                i = i + 1
              }
              pid = substr(line, 1, i - 1)
              if (is_number(pid) == 0) {
                print "cannot parse process listing" > "/dev/stderr"
                exit 2
              }
              if (index(excluded, " " pid " ") > 0) next
              if (has_token(line, marker) == 1) print pid
            }
            '

            match_path_awk='
            function is_ws(c) { return c == " " || c == "\t" || c == "\r" }
            function is_before(c) {
              if (c == "") return 1
              if (is_ws(c)) return 1
              if (c == "\"" || c == "=" || c == ":" || c == "," || c == ";" || c == "(" || c == "[" || c == "{") return 1
              return 0
            }
            function is_after(c) {
              if (is_before(c)) return 1
              if (c == "/" || c == ")" || c == "]" || c == "}") return 1
              return 0
            }
            function has_path(hay, needle,   len, pos, before, after, rest, nxt) {
              len = length(needle)
              if (len == 0) return 0
              pos = index(hay, needle)
              while (pos > 0) {
                before = ""
                if (pos > 1) before = substr(hay, pos - 1, 1)
                after = substr(hay, pos + len, 1)
                if (is_before(before) == 1 && is_after(after) == 1) return 1
                rest = substr(hay, pos + 1)
                nxt = index(rest, needle)
                if (nxt == 0) return 0
                pos = pos + nxt
              }
              return 0
            }
            BEGIN {
              temp = ENVIRON["OC_REAP_TEMP"]
              guest = ENVIRON["OC_REAP_GUEST"]
              temp_private = ""
              if (substr(temp, 1, 5) == "/tmp/") temp_private = "/private" temp
              guest_private = ""
              if (substr(guest, 1, 5) == "/tmp/") guest_private = "/private" guest
              found = 0
            }
            {
              if (has_path($0, temp) == 1 || has_path($0, guest) == 1 || has_path($0, temp_private) == 1 || has_path($0, guest_private) == 1) found = 1
            }
            END {
              if (found == 1) exit 0
              exit 1
            }
            '

            dedupe_awk='
            {
              pid = $1
              if (pid == "") next
              if (!(pid in seen)) {
                seen[pid] = 1
                print pid
              }
            }
            '

            mac_env_awk='
            function is_ws(c) { return c == " " || c == "\t" || c == "\r" }
            function ltrim(s,   i, n, c) {
              n = length(s)
              i = 1
              while (i <= n) {
                c = substr(s, i, 1)
                if (is_ws(c) == 0) break
                i = i + 1
              }
              return substr(s, i)
            }
            function is_number(s,   i, n, c) {
              n = length(s)
              if (n == 0) return 0
              i = 1
              while (i <= n) {
                c = substr(s, i, 1)
                if (index("0123456789", c) == 0) return 0
                i = i + 1
              }
              return 1
            }
            BEGIN {
              marker = ENVIRON["OC_REAP_MARKER"]
              prefix = "OC_FLEET_UI_ISOLATION_RUN="
              plen = length(prefix)
              argv = ltrim(ENVIRON["OC_REAP_ARGV"])
              printed = 0
              failed = 0
            }
            {
              line = ltrim($0)
              if (length(line) == 0) next
              n = length(line)
              i = 1
              while (i <= n) {
                c = substr(line, i, 1)
                if (is_ws(c) == 1) break
                i = i + 1
              }
              pid = substr(line, 1, i - 1)
              if (is_number(pid) == 0) {
                print "cannot parse process environment" > "/dev/stderr"
                failed = 1
                next
              }
              rest = ltrim(substr(line, i))
              if (length(argv) == 0) {
                print "cannot separate process arguments" > "/dev/stderr"
                failed = 1
                next
              }
              if (rest == argv) {
                env_text = ""
              } else if (substr(rest, 1, length(argv) + 1) == argv " ") {
                env_text = substr(rest, length(argv) + 2)
              } else {
                print "cannot separate process environment" > "/dev/stderr"
                failed = 1
                next
              }
              own = 0
              foreign = 0
              m = length(env_text)
              j = 1
              while (j <= m) {
                while (j <= m && is_ws(substr(env_text, j, 1)) == 1) j = j + 1
                if (j > m) break
                start = j
                while (j <= m && is_ws(substr(env_text, j, 1)) == 0) j = j + 1
                token = substr(env_text, start, j - start)
                if (token == marker) {
                  own = 1
                } else if (substr(token, 1, plen) == prefix) {
                  foreign = 1
                }
              }
              if (foreign == 1) print "foreign"
              else if (own == 1) print "own"
              else print "none"
              printed = 1
            }
            END {
              if (failed == 1) exit 2
              if (printed == 0) exit 2
            }
            '

            proc_env_state() {
              _env_pid="$1"
              _env_file="$proc_root/$_env_pid/environ"
              if [ ! -d "$proc_root/$_env_pid" ]; then
                printf 'gone\n'
                return 0
              fi
              _env_rc=0
              _env_count="$(grep -z -E -x -c -- '^OC_FLEET_UI_ISOLATION_RUN=.+' "$_env_file" 2>/dev/null)" || _env_rc=$?
              if [ "$_env_rc" -eq 1 ] && [ "$_env_count" = "0" ]; then
                if [ ! -d "$proc_root/$_env_pid" ]; then printf 'gone\n'; return 0; fi
                printf 'none\n'
                return 0
              fi
              if [ "$_env_rc" -ne 0 ]; then
                if [ ! -d "$proc_root/$_env_pid" ]; then printf 'gone\n'; return 0; fi
                return 2
              fi
              if [ "$_env_count" -gt 1 ]; then
                if [ ! -d "$proc_root/$_env_pid" ]; then printf 'gone\n'; return 0; fi
                printf 'foreign\n'
                return 0
              fi
              if grep -z -F -x -q -- "$marker" "$_env_file" 2>/dev/null; then
                _env_rc=0
              else
                _env_rc=$?
              fi
              if [ "$_env_rc" -eq 0 ]; then
                printf 'own\n'
                return 0
              fi
              if [ "$_env_rc" -eq 1 ]; then
                if [ ! -d "$proc_root/$_env_pid" ]; then printf 'gone\n'; return 0; fi
                printf 'foreign\n'
                return 0
              fi
              if [ ! -d "$proc_root/$_env_pid" ]; then printf 'gone\n'; return 0; fi
              return 2
            }

            env_state_pid() {
              _state_pid="$1"
              if [ -r "$proc_root/self/environ" ]; then
                proc_env_state "$_state_pid"
                return $?
              fi
              _state_rc=0
              _state_argv="$(ps -ww -p "$_state_pid" -o args= 2>/dev/null)" || _state_rc=$?
              if [ "$_state_rc" -ne 0 ]; then
                if [ "$_state_rc" -eq 1 ] && [ -z "$_state_argv" ]; then printf 'gone\n'; return 0; fi
                return 2
              fi
              if [ -z "$_state_argv" ]; then printf 'gone\n'; return 0; fi
              _state_rc=0
              _state_combined="$(ps -Eww -p "$_state_pid" -o pid=,args= 2>/dev/null)" || _state_rc=$?
              if [ "$_state_rc" -ne 0 ]; then
                if [ "$_state_rc" -eq 1 ] && [ -z "$_state_combined" ]; then printf 'gone\n'; return 0; fi
                return 2
              fi
              if [ -z "$_state_combined" ]; then printf 'gone\n'; return 0; fi
              _state_out="$(printf '%s\n' "$_state_combined" | OC_REAP_ARGV="$_state_argv" OC_REAP_MARKER="$marker" awk "$mac_env_awk")" || return 2
              if [ "$_state_out" = "own" ] || [ "$_state_out" = "foreign" ] || [ "$_state_out" = "none" ] || [ "$_state_out" = "gone" ]; then
                printf '%s\n' "$_state_out"
              else
                return 2
              fi
            }

            scan_owned() {
              plain_out="$(ps -ww -A -o pid=,args= 2>/dev/null)" || return 2
              plain_scan="$(printf '%s\n' "$plain_out" | OC_REAP_TEMP="$temp_path" OC_REAP_GUEST="$guest_run" OC_REAP_EXCLUDED="$excluded" awk "$scan_plain_awk")" || return 2
              owned_raw=""
              if [ -r "$proc_root/self/environ" ]; then
                while IFS=' ' read -r scan_pid scan_flag; do
                  if [ -z "$scan_pid" ]; then continue; fi
                  env_state="$(env_state_pid "$scan_pid")" || return 2
                  if [ "$env_state" = "own" ]; then
                    owned_raw="$owned_raw$scan_pid
            "
                  elif [ "$env_state" = "none" ]; then
                    if [ "$scan_flag" = "1" ]; then
                      owned_raw="$owned_raw$scan_pid
            "
                    fi
                  elif [ "$env_state" = "foreign" ] || [ "$env_state" = "gone" ]; then
                    :
                  else
                    return 2
                  fi
                done <<EOF
            $plain_scan
            EOF
              else
                while IFS=' ' read -r scan_pid scan_flag; do
                  if [ -z "$scan_pid" ]; then continue; fi
                  if [ "$scan_flag" != "1" ]; then continue; fi
                  env_state="$(env_state_pid "$scan_pid")" || return 2
                  if [ "$env_state" = "own" ] || [ "$env_state" = "none" ]; then
                    owned_raw="$owned_raw$scan_pid
            "
                  elif [ "$env_state" = "foreign" ] || [ "$env_state" = "gone" ]; then
                    :
                  else
                    return 2
                  fi
                done <<EOF
            $plain_scan
            EOF
                env_list="$(ps -Eww -A -o pid=,args= 2>/dev/null)" || return 2
                env_candidates="$(printf '%s\n' "$env_list" | OC_REAP_MARKER="$marker" OC_REAP_EXCLUDED="$excluded" awk "$env_awk")" || return 2
                while IFS= read -r scan_pid; do
                  if [ -z "$scan_pid" ]; then continue; fi
                  env_state="$(env_state_pid "$scan_pid")" || return 2
                  if [ "$env_state" = "own" ]; then
                    owned_raw="$owned_raw$scan_pid
            "
                  fi
                done <<EOF
            $env_candidates
            EOF
              fi
              printf '%s\n' "$owned_raw" | awk "$dedupe_awk"
            }

            probe_pid() {
              _probe_pid="$1"
              _probe_rc=0
              _probe_out="$(ps -ww -p "$_probe_pid" -o args= 2>&1)" || _probe_rc=$?
              if [ "$_probe_rc" -ne 0 ]; then
                if [ "$_probe_rc" -eq 1 ] && [ -z "$_probe_out" ]; then return 1; fi
                return 2
              fi
              if [ -z "$_probe_out" ]; then return 1; fi
              _probe_state="$(env_state_pid "$_probe_pid")" || return 2
              if [ "$_probe_state" = "gone" ]; then return 1; fi
              if [ "$_probe_state" = "own" ]; then return 0; fi
              if [ "$_probe_state" = "foreign" ]; then return 1; fi
              if [ "$_probe_state" != "none" ]; then return 2; fi
              if printf '%s\n' "$_probe_out" | OC_REAP_TEMP="$temp_path" OC_REAP_GUEST="$guest_run" awk "$match_path_awk"; then
                return 0
              else
                _probe_rc=$?
              fi
              if [ "$_probe_rc" -ne 1 ]; then return 2; fi
              return 1
            }

            owned_list="$(scan_owned)" || fail "cannot list processes"
            initial_count=0
            if [ -n "$owned_list" ]; then
              while IFS= read -r owned_pid; do
                if [ -z "$owned_pid" ]; then continue; fi
                initial_count=$((initial_count + 1))
              done <<EOF
            $owned_list
            EOF
            fi

            round=0
            round_list="$owned_list"
            while [ "$round" -lt 2 ]; do
              if [ "$round" -gt 0 ]; then
                round_list="$(scan_owned)" || fail "cannot list processes"
              fi
              if [ -n "$round_list" ]; then
                signaled_list=""
                while IFS= read -r target_pid; do
                  if [ -z "$target_pid" ]; then continue; fi
                  if probe_pid "$target_pid"; then probe_state=0; else probe_state=$?; fi
                  if [ "$probe_state" -eq 2 ]; then fail "cannot verify process ownership"; fi
                  if [ "$probe_state" -eq 0 ]; then
                    kill -TERM "$target_pid" 2>/dev/null || true
                    signaled_list="$signaled_list$target_pid
            "
                  fi
                done <<EOF
            $round_list
            EOF
                if [ -n "$signaled_list" ]; then
                  waited=0
                  still_owned=1
                  while [ "$waited" -lt {{StopGraceSeconds}} ] && [ "$still_owned" -eq 1 ]; do
                    still_owned=0
                    while IFS= read -r wait_pid; do
                      if [ -z "$wait_pid" ]; then continue; fi
                      if probe_pid "$wait_pid"; then probe_state=0; else probe_state=$?; fi
                      if [ "$probe_state" -eq 2 ]; then fail "cannot verify process exit"; fi
                      if [ "$probe_state" -eq 0 ]; then still_owned=1; fi
                    done <<EOF
            $signaled_list
            EOF
                    if [ "$still_owned" -eq 1 ]; then sleep 1; waited=$((waited + 1)); fi
                  done
                  killed=0
                  while IFS= read -r target_pid; do
                    if [ -z "$target_pid" ]; then continue; fi
                    if probe_pid "$target_pid"; then probe_state=0; else probe_state=$?; fi
                    if [ "$probe_state" -eq 2 ]; then fail "cannot verify process ownership"; fi
                    if [ "$probe_state" -eq 0 ]; then
                      kill -KILL "$target_pid" 2>/dev/null || true
                      killed=1
                    fi
                  done <<EOF
            $signaled_list
            EOF
                  if [ "$killed" -eq 1 ]; then sleep 1; fi
                fi
              fi
              round=$((round + 1))
            done

            final_list="$(scan_owned)" || fail "cannot list processes"
            remaining_count=0
            if [ -n "$final_list" ]; then
              remaining_count="$(printf '%s\n' "$final_list" | wc -l | tr -d '[:space:]')" || fail "cannot count remaining processes"
            fi
            reaped_count=$((initial_count - remaining_count))
            if [ "$reaped_count" -lt 0 ]; then reaped_count=0; fi
            if [ "$remaining_count" -ne 0 ]; then
              printf 'reaped=%s remaining=%s\n' "$reaped_count" "$remaining_count"
              echo "owned processes still remain" >&2
              exit 1
            fi
            rm -rf "$guest_run"
            rm -rf "$channel_dir"
            rm -rf "$temp_path"
            rm -f "$log_path"
            printf 'reaped=%s remaining=%s\n' "$reaped_count" "$remaining_count"
            """;
    }

    /// <summary>
    /// Finishes all setup synchronously, then backgrounds a wrapper that durably records its own
    /// process id and only then replaces itself with the agent, so the recorded id is the agent's
    /// and the agent never runs unless registration succeeded. An empty pid file marks a launch
    /// that began but was not confirmed; the launch fails (and removes the agent) if the id is not
    /// registered in time.
    /// </summary>
    public static string Launch(
        string channelRoot,
        string channelDirectory,
        string tempDirectory,
        string socketPath,
        string readyPath,
        string pidPath,
        string logPath,
        IReadOnlyList<string> agentCommand)
    {
        var command = string.Join(' ', agentCommand.Select(ShellQuote.Quote));
        var pidFile = ShellQuote.Quote(pidPath);
        var staging = ShellQuote.Quote(pidPath + ".tmp");
        return "set -e; "
            + $"mkdir -p {ShellQuote.Quote(channelDirectory)}; "
            + $"chmod 0755 {ShellQuote.Quote(channelRoot)}; "
            + $"chmod 0755 {ShellQuote.Quote(channelDirectory)}; "
            + $"mkdir -p {ShellQuote.Quote(tempDirectory)}; "
            + $"chmod 1777 {ShellQuote.Quote(tempDirectory)}; "
            + $"rm -f {ShellQuote.Quote(socketPath)} {ShellQuote.Quote(readyPath)} {pidFile} {staging}; "
            + $": > {pidFile}; "
            + $"nohup sh -c {Wrapper} oc-fleet-agent {pidFile} {command} < /dev/null > {ShellQuote.Quote(logPath)} 2>&1 & "
            + "child=$!; "
            + $"i=0; while [ ! -s {pidFile} ] && [ \"$i\" -lt {RegistrationSeconds * 10} ]; do sleep 0.1; i=$((i+1)); done; "
            + $"if [ ! -s {pidFile} ]; then kill -9 \"$child\" 2>/dev/null || true; wait \"$child\" 2>/dev/null || true; rm -f {pidFile} {staging}; "
            + $"echo \"{RegistrationFailedMessage}\" >&2; exit 1; fi";
    }

    /// <summary>Largest number of trailing log bytes read back from the guest.</summary>
    internal const int LogTailBytes = 4096;

    /// <summary>
    /// Reads the last <see cref="LogTailBytes"/> bytes of the agent log. Read-only: it exits 0 with
    /// the text when the file exists and 1 (no output) when it is missing or unreadable.
    /// </summary>
    public static string ReadLogTail(string logPath)
    {
        var log = ShellQuote.Quote(logPath);
        return $"test -f {log} && tail -c {LogTailBytes} {log}";
    }

    /// <summary>
    /// Read-only check that no agent for this run is alive. It sends no signal and writes no file.
    /// It exits 0 only when the recorded process id is confirmed absent (or was reused by a
    /// process that does not carry the run marker) or there is no record, and no process in the
    /// full process listing carries the run marker, so an agent whose record is missing is still
    /// found. A live agent, an empty or invalid or unreadable record, a probe error, and a failing
    /// process listing all exit 1 with a reason on stderr. The run marker is matched as the agent
    /// argument pair "--run MARKER", assembled at run time so this script's own command line
    /// never matches itself.
    /// </summary>
    public static string Verify(string pidPath, string marker)
    {
        var pidFile = ShellQuote.Quote(pidPath);
        return $"marker={ShellQuote.Quote(marker)}; "
            + "probe() { out=\"$(ps -ww -p \"$pid\" -o args= 2>&1)\"; rc=$?; "
            + "if [ \"$rc\" -eq 0 ] && [ -n \"$out\" ]; then case \"$out\" in *\"$marker\"*) return 0;; *) return 3;; esac; "
            + "elif [ \"$rc\" -eq 1 ] && [ -z \"$out\" ]; then return 1; fi; return 2; }; "
            + $"if [ -e {pidFile} ]; then "
            + $"pid=\"$(cat {pidFile})\" || {{ echo \"cannot read the agent pid record\" >&2; exit 1; }}; "
            + "case \"$pid\" in ''|*[!0-9]*) echo \"agent pid record is empty or invalid\" >&2; exit 1;; esac; "
            + "probe; state=$?; "
            + "case \"$state\" in 1|3) ;; 0) echo \"agent $pid is still running\" >&2; exit 1;; "
            + "*) echo \"agent $pid state could not be verified: $out\" >&2; exit 1;; esac; fi; "
            + NoMarkedProcess;
    }

    /// <summary>
    /// Stops the agent recorded for this run. Each probe of the recorded process id has three
    /// outcomes: confirmed absent, confirmed alive (owned when its command line carries the run
    /// marker, otherwise the id was reused by an unrelated process), or an unverifiable probe
    /// error. Only confirmed absence or a confirmed reused id removes the record; a probe error,
    /// a surviving agent, or an empty or non-numeric record fails and keeps the record. Ownership
    /// is probed again right before every signal, including the forced kill. A missing record is
    /// accepted only when the launch outcome is known (the launch either registered the agent or
    /// reported that it removed it) and no process carries the run marker: a registered record is
    /// removed only by an earlier stop that verified the exit, so the script is safe to repeat.
    /// Otherwise it fails, because a launch cancelled midway may still register an agent later.
    /// A probe that exits 1 is confirmed absence only when it also wrote nothing to stderr.
    /// </summary>
    public static string Stop(
        string socketPath,
        string readyPath,
        string pidPath,
        string marker,
        bool launchOutcomeKnown = false)
    {
        var pidFile = ShellQuote.Quote(pidPath);
        var errFile = ShellQuote.Quote(pidPath + ".err");
        return $"marker={ShellQuote.Quote(marker)}; needle=\"--run $marker\"; "
            + $"probe() {{ out=\"$(ps -ww -p \"$pid\" -o args= 2>{errFile})\"; rc=$?; err=\"$(cat {errFile} 2>/dev/null)\"; "
            + "if [ \"$rc\" -eq 0 ] && [ -n \"$out\" ]; then case \"$out\" in *\"$marker\"*) return 0;; *) return 3;; esac; "
            + "elif [ \"$rc\" -eq 1 ] && [ -z \"$out\" ] && [ -z \"$err\" ]; then return 1; fi; return 2; }; "
            + $"if [ -e {pidFile} ]; then "
            + $"pid=\"$(cat {pidFile})\" || {{ echo \"cannot read the agent pid record\" >&2; exit 1; }}; "
            + "case \"$pid\" in ''|*[!0-9]*) echo \"agent pid record is empty or invalid\" >&2; exit 1;; esac; "
            + "probe; state=$?; "
            + "if [ \"$state\" -eq 0 ]; then "
            + "kill \"$pid\" 2>/dev/null || true; "
            + $"i=0; while [ \"$state\" -eq 0 ] && [ \"$i\" -lt {StopGraceSeconds} ]; do sleep 1; probe; state=$?; i=$((i+1)); done; "
            + "if [ \"$state\" -eq 0 ]; then kill -9 \"$pid\" 2>/dev/null || true; sleep 1; probe; state=$?; fi; "
            + "fi; "
            + "case \"$state\" in 1|3) ;; *) echo \"agent $pid exit could not be verified: $err\" >&2; exit 1;; esac; "
            + (launchOutcomeKnown
                ? $"else {NoMarkedProcess}; fi; "
                : "else echo \"agent pid record is missing and the launch outcome is unknown\" >&2; exit 1; fi; ")
            + $"rm -f {pidFile} {errFile} {ShellQuote.Quote(socketPath)} {ShellQuote.Quote(readyPath)}";
    }
}
