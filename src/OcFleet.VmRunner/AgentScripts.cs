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

    /// <summary>
    /// Removes the run directories and agent logs that earlier runs left in the guest (their names
    /// start with a UTC run id), keeping the current run's. The caller holds the run lock, so no other
    /// run can be using them; without this the guest tmpfs fills up and dependency installs fail.
    /// </summary>
    public static string CleanStaleRuns(string guestRoot, string logDirectory, string currentRunId)
    {
        var current = ShellQuote.Quote(currentRunId);
        return $"for p in {ShellQuote.Quote(guestRoot)}/[0-9]*Z-*; do "
            + $"[ -d \"$p\" ] && [ \"${{p##*/}}\" != {current} ] && rm -rf \"$p\"; done; "
            + $"for f in {ShellQuote.Quote(logDirectory)}/oc-fleet-ui-attest-[0-9]*Z-*.log; do "
            + $"[ -f \"$f\" ] && case \"$f\" in *{current}.log) ;; *) rm -f \"$f\";; esac; done; true";
    }

    /// <summary>
    /// Finishes all setup synchronously, then backgrounds a wrapper that durably records its own
    /// process id and only then replaces itself with the agent, so the recorded id is the agent's
    /// and the agent never runs unless registration succeeded. An empty pid file marks a launch
    /// that began but was not confirmed; the launch fails (and removes the agent) if the id is not
    /// registered in time.
    /// </summary>
    public static string Launch(
        string channelDirectory,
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
            + $"chmod 0755 {ShellQuote.Quote(channelDirectory)}; "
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
        return $"marker={ShellQuote.Quote(marker)}; "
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
