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

    // Boundary-preserving process ownership probe executed on the guest through the existing
    // guest shell port. It reads NUL-delimited environments and arguments from /proc on Linux or
    // from the kernel process-arguments buffer (KERN_PROCARGS2) on macOS, classifies ownership
    // without printing any environment value, and matches argv paths only as whole operands or
    // option values, allowing descendants.
    private const string ReapProbeSource = """
        #nullable enable
        using System;
        using System.Collections.Generic;
        using System.Globalization;
        using System.IO;
        using System.Runtime.InteropServices;
        using System.Text;

        internal static class ReapProbe
        {
            private const string MarkerPrefix = "OC_FLEET_UI_ISOLATION_RUN=";
            private const int SysCtlKern = 1;
            private const int SysCtlKernProcArgs2 = 49;

            [DllImport("libc", SetLastError = true)]
            private static extern int sysctl(int[] name, uint namelen, IntPtr oldp, ref IntPtr oldlenp, IntPtr newp, IntPtr newlen);

            [DllImport("libc", SetLastError = true)]
            private static extern int kill(int pid, int sig);

            public static int Main()
            {
                try
                {
                    return Run();
                }
                catch (Exception)
                {
                    return 2;
                }
            }

            private static int Run()
            {
                string marker = Environment.GetEnvironmentVariable("OC_REAP_MARKER") ?? string.Empty;
                string temp = Environment.GetEnvironmentVariable("OC_REAP_TEMP") ?? string.Empty;
                string guest = Environment.GetEnvironmentVariable("OC_REAP_GUEST") ?? string.Empty;
                string procRoot = Environment.GetEnvironmentVariable("OC_REAP_PROC") ?? "/proc";
                if (marker.Length == 0)
                {
                    return 2;
                }

                bool procMode = Directory.Exists(Path.Combine(procRoot, "self"));
                var output = new StringBuilder();
                while (true)
                {
                    string? line = Console.In.ReadLine();
                    if (line is null)
                    {
                        break;
                    }

                    string trimmed = line.Trim();
                    if (trimmed.Length == 0)
                    {
                        continue;
                    }

                    if (!int.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out int pid) || pid <= 0)
                    {
                        return 2;
                    }

                    string state = procMode
                        ? InspectProc(procRoot, pid, marker, temp, guest)
                        : InspectDarwin(pid, marker, temp, guest);
                    output.Append(pid.ToString(CultureInfo.InvariantCulture));
                    output.Append(' ');
                    output.Append(state);
                    output.Append('\n');
                }

                Console.Out.Write(output.ToString());
                return 0;
            }

            private static string InspectProc(string procRoot, int pid, string marker, string temp, string guest)
            {
                string pidDirectory = Path.Combine(procRoot, pid.ToString(CultureInfo.InvariantCulture));
                if (!Directory.Exists(pidDirectory))
                {
                    return "gone";
                }

                byte[]? environ = ReadProcFile(Path.Combine(pidDirectory, "environ"), pidDirectory);
                if (environ is null)
                {
                    return "gone";
                }

                string environmentState = ClassifyEnvironment(SplitNul(environ), marker);
                if (environmentState == "own" || environmentState == "foreign")
                {
                    return environmentState;
                }

                byte[]? cmdline = ReadProcFile(Path.Combine(pidDirectory, "cmdline"), pidDirectory);
                if (cmdline is null)
                {
                    return "gone";
                }

                return MatchesAnyPath(SplitNul(cmdline), temp, guest) ? "path" : "none";
            }

            private static byte[]? ReadProcFile(string path, string pidDirectory)
            {
                try
                {
                    return File.ReadAllBytes(path);
                }
                catch (Exception error) when (error is IOException || error is UnauthorizedAccessException)
                {
                    if (!Directory.Exists(pidDirectory))
                    {
                        return null;
                    }

                    throw new IOException("cannot read process metadata");
                }
            }

            private static string InspectDarwin(int pid, string marker, string temp, string guest)
            {
                byte[]? buffer = ReadProcessArguments(pid);
                if (buffer is null)
                {
                    return "gone";
                }

                if (buffer.Length < 4)
                {
                    throw new IOException("process arguments buffer is truncated");
                }

                int argc = BitConverter.ToInt32(buffer, 0);
                if (argc < 0)
                {
                    throw new IOException("process arguments count is invalid");
                }

                int offset = 4;
                int terminator = Array.IndexOf(buffer, (byte)0, offset);
                if (terminator < 0)
                {
                    throw new IOException("process arguments buffer is malformed");
                }

                offset = terminator + 1;
                while (offset < buffer.Length && buffer[offset] == 0)
                {
                    offset++;
                }

                var arguments = new List<string>();
                for (int index = 0; index < argc; index++)
                {
                    terminator = Array.IndexOf(buffer, (byte)0, offset);
                    if (terminator < 0)
                    {
                        throw new IOException("process arguments buffer is malformed");
                    }

                    arguments.Add(Encoding.UTF8.GetString(buffer, offset, terminator - offset));
                    offset = terminator + 1;
                }

                var environment = new List<string>();
                while (offset < buffer.Length)
                {
                    terminator = Array.IndexOf(buffer, (byte)0, offset);
                    if (terminator < 0)
                    {
                        break;
                    }

                    if (terminator > offset)
                    {
                        environment.Add(Encoding.UTF8.GetString(buffer, offset, terminator - offset));
                    }

                    offset = terminator + 1;
                }

                string environmentState = ClassifyEnvironment(environment, marker);
                if (environmentState == "own" || environmentState == "foreign")
                {
                    return environmentState;
                }

                return MatchesAnyPath(arguments, temp, guest) ? "path" : "none";
            }

            private static byte[]? ReadProcessArguments(int pid)
            {
                int[] mib = [SysCtlKern, SysCtlKernProcArgs2, pid];
                IntPtr size = IntPtr.Zero;
                int result = sysctl(mib, 3, IntPtr.Zero, ref size, IntPtr.Zero, IntPtr.Zero);
                if (result != 0)
                {
                    if (ProcessExists(pid))
                    {
                        throw new IOException("cannot read process arguments size");
                    }

                    return null;
                }

                long length = size.ToInt64();
                if (length <= 0 || length > int.MaxValue)
                {
                    if (ProcessExists(pid))
                    {
                        throw new IOException("process arguments size is invalid");
                    }

                    return null;
                }

                IntPtr buffer = Marshal.AllocHGlobal((int)length);
                try
                {
                    IntPtr requested = size;
                    result = sysctl(mib, 3, buffer, ref requested, IntPtr.Zero, IntPtr.Zero);
                    if (result != 0)
                    {
                        if (ProcessExists(pid))
                        {
                            throw new IOException("cannot read process arguments");
                        }

                        return null;
                    }

                    long actual = requested.ToInt64();
                    if (actual <= 0 || actual > length)
                    {
                        if (ProcessExists(pid))
                        {
                            throw new IOException("process arguments length is invalid");
                        }

                        return null;
                    }

                    byte[] data = new byte[actual];
                    Marshal.Copy(buffer, data, 0, (int)actual);
                    return data;
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }

            private static bool ProcessExists(int pid)
            {
                if (pid <= 0)
                {
                    return false;
                }

                if (kill(pid, 0) == 0)
                {
                    return true;
                }

                return Marshal.GetLastPInvokeError() != 3;
            }

            private static string ClassifyEnvironment(List<string> entries, string marker)
            {
                int count = 0;
                bool exact = false;
                foreach (string entry in entries)
                {
                    if (entry.StartsWith(MarkerPrefix, StringComparison.Ordinal))
                    {
                        count++;
                        if (entry == marker)
                        {
                            exact = true;
                        }
                    }
                }

                if (count > 1)
                {
                    return "foreign";
                }

                if (count == 1)
                {
                    return exact ? "own" : "foreign";
                }

                return "none";
            }

            private static List<string> SplitNul(byte[] data)
            {
                var entries = new List<string>();
                int start = 0;
                for (int index = 0; index < data.Length; index++)
                {
                    if (data[index] == 0)
                    {
                        if (index > start)
                        {
                            entries.Add(Encoding.UTF8.GetString(data, start, index - start));
                        }

                        start = index + 1;
                    }
                }

                if (start < data.Length)
                {
                    entries.Add(Encoding.UTF8.GetString(data, start, data.Length - start));
                }

                return entries;
            }

            private static bool MatchesAnyPath(List<string> arguments, string temp, string guest)
            {
                foreach (string argument in arguments)
                {
                    if (MatchesPath(argument, temp) || MatchesPath(argument, guest))
                    {
                        return true;
                    }

                    if (temp.StartsWith("/tmp/", StringComparison.Ordinal) && MatchesPath(argument, "/private" + temp))
                    {
                        return true;
                    }

                    if (guest.StartsWith("/tmp/", StringComparison.Ordinal) && MatchesPath(argument, "/private" + guest))
                    {
                        return true;
                    }
                }

                return false;
            }

            private static bool MatchesPath(string argument, string path)
            {
                if (path.Length == 0 || argument.Length == 0)
                {
                    return false;
                }

                if (MatchesWholePath(argument, 0, path))
                {
                    return true;
                }

                for (int index = 0; index < argument.Length; index++)
                {
                    char current = argument[index];
                    if (current == '=' || current == ':')
                    {
                        if (MatchesWholePath(argument, index + 1, path))
                        {
                            return true;
                        }
                    }
                }

                return false;
            }

            private static bool MatchesWholePath(string argument, int start, string path)
            {
                if (argument.Length - start < path.Length)
                {
                    return false;
                }

                if (string.CompareOrdinal(argument, start, path, 0, path.Length) != 0)
                {
                    return false;
                }

                int after = start + path.Length;
                return after == argument.Length || argument[after] == '/';
            }
        }
        """;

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
    /// entry <c>OC_FLEET_UI_ISOLATION_RUN</c> equals the run id or, when no run marker is present,
    /// one of its NUL-delimited argv operands or option values is the run's temporary or workspace
    /// directory path or a descendant path, including the /private-prefixed form of a /tmp path
    /// when a macOS symlink is resolved. Ownership is never inferred from a process name, user, or
    /// age, and marker text in argv is not environment ownership. A C# probe executed through the
    /// guest shell reads NUL-delimited environment entries and arguments from /proc on Linux or
    /// the kernel process-arguments buffer on macOS, never by splitting space-rendered ps output;
    /// a conflicting run marker vetoes the argv path fallback and a failed read fails closed unless
    /// the process is confirmed gone.
    /// The script assembles the full paths from separate root and run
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

            dotnet_bin="$(command -v dotnet 2>/dev/null || true)"
            if [ -z "$dotnet_bin" ]; then
              for candidate in /usr/local/bin/dotnet /usr/share/dotnet/dotnet /usr/bin/dotnet /var/root/.dotnet/dotnet; do
                if [ -x "$candidate" ]; then
                  dotnet_bin="$candidate"
                  break
                fi
              done
            fi
            if [ -z "$dotnet_bin" ]; then fail "cannot locate dotnet for process ownership probe"; fi

            probe_dir="$(mktemp -d "${TMPDIR:-/tmp}/oc-fleet-ui-reap-probe.XXXXXX")" || fail "cannot prepare process ownership probe"
            probe_source="$probe_dir/reap-probe.cs"
            probe_error="$probe_dir/error"
            cleanup_probe() {
              rm -rf "$probe_dir"
            }
            trap cleanup_probe EXIT

            cat > "$probe_source" <<'OC_FLEET_REAP_PROBE'
            {{ReapProbeSource}}
            OC_FLEET_REAP_PROBE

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

            scan_pids_awk='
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
              print pid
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

            run_probe() {
              OC_REAP_MARKER="$marker" \
              OC_REAP_TEMP="$temp_path" \
              OC_REAP_GUEST="$guest_run" \
              OC_REAP_PROC="$proc_root" \
              TMPDIR="$probe_dir/" \
              DOTNET_CLI_TELEMETRY_OPTOUT=1 \
              DOTNET_NOLOGO=1 \
              DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1 \
              MSBUILDDISABLENODEREUSE=1 \
              DOTNET_CLI_USE_MSBUILD_SERVER=0 \
              UseSharedCompilation=false \
              "$dotnet_bin" run "$probe_source" -p:UseSharedCompilation=false 2>"$probe_error"
            }

            scan_owned() {
              plain_out="$(ps -ww -A -o pid=,args= 2>/dev/null)" || return 2
              pid_list="$(printf '%s\n' "$plain_out" | OC_REAP_EXCLUDED="$excluded" awk "$scan_pids_awk")" || return 2
              if [ -z "$pid_list" ]; then
                return 0
              fi
              probe_out="$(printf '%s\n' "$pid_list" | run_probe)" || return 2
              owned_raw=""
              while IFS=' ' read -r scan_pid scan_state; do
                if [ -z "$scan_pid" ]; then continue; fi
                if [ "$scan_state" = "own" ] || [ "$scan_state" = "path" ]; then
                  owned_raw="$owned_raw$scan_pid
            "
                elif [ "$scan_state" = "foreign" ] || [ "$scan_state" = "none" ] || [ "$scan_state" = "gone" ]; then
                  :
                else
                  return 2
                fi
              done <<EOF
            $probe_out
            EOF
              printf '%s\n' "$owned_raw" | awk "$dedupe_awk"
            }

            probe_pid() {
              _probe_pid="$1"
              _probe_out="$(printf '%s\n' "$_probe_pid" | run_probe)" || return 2
              _probe_state=""
              while IFS=' ' read -r _probe_result_pid _probe_result_state; do
                if [ -z "$_probe_result_pid" ]; then continue; fi
                if [ "$_probe_result_pid" != "$_probe_pid" ]; then return 2; fi
                if [ -n "$_probe_state" ]; then return 2; fi
                _probe_state="$_probe_result_state"
              done <<EOF
            $_probe_out
            EOF
              if [ "$_probe_state" = "own" ] || [ "$_probe_state" = "path" ]; then return 0; fi
              if [ "$_probe_state" = "foreign" ] || [ "$_probe_state" = "none" ] || [ "$_probe_state" = "gone" ]; then return 1; fi
              return 2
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
