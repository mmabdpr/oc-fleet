namespace OcFleet.VmRunner;

/// <summary>
/// Builds the guest shell scripts that launch and stop the run-owned attestation agent. The
/// scripts are pure text so the exact shell behavior can be verified with a real interpreter.
/// </summary>
internal static class AgentScripts
{
    private const int StopGraceSeconds = 5;

    public static string PidPath(string channelDirectory, string runId) =>
        $"{channelDirectory}/agent-{runId}.pid";

    /// <summary>
    /// Finishes all setup synchronously, then backgrounds only the agent so its process id, not a
    /// wrapper shell's, is recorded in a run-specific file.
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
        return "set -e; "
            + $"mkdir -p {ShellQuote.Quote(channelDirectory)}; "
            + $"chmod 0755 {ShellQuote.Quote(channelDirectory)}; "
            + $"rm -f {ShellQuote.Quote(socketPath)} {ShellQuote.Quote(readyPath)} {ShellQuote.Quote(pidPath)}; "
            + $"nohup {command} < /dev/null > {ShellQuote.Quote(logPath)} 2>&1 & "
            + $"echo $! > {ShellQuote.Quote(pidPath)}";
    }

    /// <summary>
    /// Stops the agent recorded for this run, escalates to a forced kill, and fails unless the
    /// process is gone before any state files are removed.
    /// </summary>
    public static string Stop(string socketPath, string readyPath, string pidPath)
    {
        var pidFile = ShellQuote.Quote(pidPath);
        return $"if [ -f {pidFile} ]; then "
            + $"pid=\"$(cat {pidFile})\"; "
            + "kill \"$pid\" 2>/dev/null || true; "
            + $"i=0; while kill -0 \"$pid\" 2>/dev/null && [ \"$i\" -lt {StopGraceSeconds} ]; do sleep 1; i=$((i+1)); done; "
            + "if kill -0 \"$pid\" 2>/dev/null; then kill -9 \"$pid\" 2>/dev/null || true; sleep 1; fi; "
            + "if kill -0 \"$pid\" 2>/dev/null; then echo \"agent $pid is still running\" >&2; exit 1; fi; "
            + "fi; "
            + $"rm -f {pidFile} {ShellQuote.Quote(socketPath)} {ShellQuote.Quote(readyPath)}";
    }
}
