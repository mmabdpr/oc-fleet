namespace OcFleet.VmRunner;

/// <summary>
/// Builds the guest shell scripts that launch and stop the run-owned attestation agent. The
/// scripts are pure text so the exact shell behavior can be verified with a real interpreter.
/// </summary>
internal static class AgentScripts
{
    private const int StopGraceSeconds = 5;
    private const int RegistrationSeconds = 5;

    private const string Wrapper =
        "'echo $$ > \"$1.tmp\" && mv \"$1.tmp\" \"$1\" && shift && exec \"$@\"'";

    public static string PidPath(string channelDirectory, string runId) =>
        $"{channelDirectory}/agent-{runId}.pid";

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
            + "echo \"agent registration failed\" >&2; exit 1; fi";
    }

    /// <summary>
    /// Stops the agent recorded for this run only if the recorded process still carries the run
    /// marker in its command line, escalates to a forced kill, and fails unless the process is
    /// gone. A missing pid file means the launch never began; an empty or non-numeric one means
    /// the agent state is unknown and is a failure.
    /// </summary>
    public static string Stop(string socketPath, string readyPath, string pidPath, string marker)
    {
        var pidFile = ShellQuote.Quote(pidPath);
        return $"marker={ShellQuote.Quote(marker)}; "
            + $"if [ -e {pidFile} ]; then "
            + $"pid=\"$(cat {pidFile})\"; "
            + "case \"$pid\" in ''|*[!0-9]*) echo \"agent pid record is empty or invalid\" >&2; exit 1;; esac; "
            + "if kill -0 \"$pid\" 2>/dev/null; then "
            + "case \"$(ps -p \"$pid\" -o args= 2>/dev/null)\" in *\"$marker\"*) "
            + "kill \"$pid\" 2>/dev/null || true; "
            + $"i=0; while kill -0 \"$pid\" 2>/dev/null && [ \"$i\" -lt {StopGraceSeconds} ]; do sleep 1; i=$((i+1)); done; "
            + "if kill -0 \"$pid\" 2>/dev/null; then kill -9 \"$pid\" 2>/dev/null || true; sleep 1; fi; "
            + "if kill -0 \"$pid\" 2>/dev/null; then echo \"agent $pid is still running\" >&2; exit 1; fi;; "
            + "esac; fi; "
            + "fi; "
            + $"rm -f {pidFile} {ShellQuote.Quote(socketPath)} {ShellQuote.Quote(readyPath)}";
    }
}
