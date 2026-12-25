using System.Diagnostics;

namespace OcFleet.VmRunner.Tests;

public sealed class AgentScriptsTests
{
    private readonly string Marker = $"run-{Guid.NewGuid():N}"[..16];

    // A long-lived agent whose command line keeps the run marker, like the real agent does.
    private const string Idle = "exec sh -c 'while :; do sleep 1; done' agent \"$@\"";

    // A ps that cuts each line to a narrow terminal width unless asked for unlimited width (-ww),
    // so the behavior does not depend on how the host ps sizes output for a pipe.
    private const string NarrowPs =
        "COLUMNS=40; export COLUMNS; ps() { case \" $* \" in *\" -ww \"*) command ps \"$@\";; *) command ps \"$@\" | cut -c1-40;; esac; }; ";

    // Test kind: state-based unit test for the run-specific pid path.
    [Fact]
    public void PidPathIsSpecificToTheRun()
    {
        // Arrange
        // Act
        var path = AgentScripts.PidPath("/channel", "run-1");

        // Assert
        Assert.Equal("/channel/agent-run-1.pid", path);
    }

    // Test kind: true external-boundary test running the launch script through a real shell.
    [Fact]
    public void LaunchRecordsTheAgentProcessIdAfterSetupCompletes()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var state = new TestWorkspace();
        var paths = new ScriptPaths(state.Root);
        var reported = state.PathFor("reported-pid");
        var launch = Launch(paths, $"echo $$ > '{reported}'; {Idle}");
        try
        {
            // Act
            var exit = RunShell(launch);

            // Assert
            Assert.Equal(0, exit);
            var recorded = WaitForText(paths.Pid);
            Assert.Equal(WaitForText(reported), recorded);
            Assert.Equal(0, RunShell($"kill -0 {recorded}"));
        }
        finally
        {
            RunShell(Stop(paths));
        }
    }

    // Test kind: true external-boundary test that setup finishes before the pid file is written.
    [Fact]
    public void LaunchCreatesTheChannelDirectoryBeforeRecordingThePid()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var state = new TestWorkspace();
        var paths = new ScriptPaths(state.PathFor("fresh-channel"));
        var launch = Launch(paths, Idle);
        try
        {
            // Act
            var exit = RunShell(launch);

            // Assert
            Assert.Equal(0, exit);
            Assert.True(File.Exists(paths.Pid));
        }
        finally
        {
            RunShell(Stop(paths));
        }
    }

    // Test kind: true external-boundary test that the agent never runs when registration fails.
    [Fact]
    public void LaunchFailsAndNeverRunsTheAgentWhenTheProcessIdCannotBeRegistered()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var state = new TestWorkspace();
        var paths = new ScriptPaths(state.Root);
        var ran = state.PathFor("agent-ran");
        Directory.CreateDirectory(paths.Directory);
        Directory.CreateDirectory(paths.Pid + ".tmp");
        var launch = Launch(paths, $"echo ran > '{ran}'; exec sleep 30");

        // Act
        var exit = RunShell(launch);

        // Assert
        Assert.NotEqual(0, exit);
        Thread.Sleep(300);
        Assert.False(File.Exists(ran));
        Assert.False(File.Exists(paths.Pid));
    }

    // Test kind: true external-boundary test that stop terminates the agent and clears state.
    [Fact]
    public void StopTerminatesTheRecordedAgentAndRemovesChannelState()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var state = new TestWorkspace();
        var paths = new ScriptPaths(state.Root);
        RunShell(Launch(paths, Idle));
        var pid = WaitForText(paths.Pid);
        File.WriteAllText(paths.Socket, string.Empty);
        File.WriteAllText(paths.Ready, string.Empty);

        // Act
        var exit = RunShell(Stop(paths));

        // Assert
        Assert.Equal(0, exit);
        Assert.NotEqual(0, RunShell($"kill -0 {pid}"));
        Assert.False(File.Exists(paths.Pid));
        Assert.False(File.Exists(paths.Socket));
        Assert.False(File.Exists(paths.Ready));
    }

    // Test kind: true external-boundary test that an agent ignoring termination is force-killed.
    [Fact]
    public void StopForceKillsAnAgentThatIgnoresTermination()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var state = new TestWorkspace();
        var paths = new ScriptPaths(state.Root);
        var ready = state.PathFor("trap-installed");
        RunShell(Launch(paths, $"trap '' TERM; echo up > '{ready}'; while :; do sleep 1; done"));
        var pid = WaitForText(paths.Pid);
        WaitForText(ready);

        // Act
        var exit = RunShell(Stop(paths));

        // Assert
        Assert.Equal(0, exit);
        Assert.NotEqual(0, RunShell($"kill -0 {pid}"));
    }

    // Test kind: true external-boundary test that an empty pid record after launch is a failure.
    [Fact]
    public void StopFailsWhenThePidRecordIsEmpty()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var state = new TestWorkspace();
        var paths = new ScriptPaths(state.Root);
        File.WriteAllText(paths.Pid, string.Empty);

        // Act
        var exit = RunShell(Stop(paths));

        // Assert
        Assert.NotEqual(0, exit);
        Assert.True(File.Exists(paths.Pid));
    }

    // Test kind: true external-boundary test that a non-numeric pid record is a failure.
    [Fact]
    public void StopFailsWhenThePidRecordIsNotNumeric()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var state = new TestWorkspace();
        var paths = new ScriptPaths(state.Root);
        File.WriteAllText(paths.Pid, "12; rm -rf /");

        // Act
        var exit = RunShell(Stop(paths));

        // Assert
        Assert.NotEqual(0, exit);
    }

    // Test kind: true external-boundary test that an unrelated process is never signaled.
    [Fact]
    public void StopDoesNotSignalAProcessThatDoesNotCarryTheRunMarker()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var state = new TestWorkspace();
        var paths = new ScriptPaths(state.Root);
        using var unrelated = StartShell("exec sleep 30");
        File.WriteAllText(paths.Pid, unrelated.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
        try
        {
            // Act
            var exit = RunShell(Stop(paths));

            // Assert
            Assert.Equal(0, exit);
            Assert.False(unrelated.HasExited);
            Assert.False(File.Exists(paths.Pid));
        }
        finally
        {
            unrelated.Kill();
            unrelated.WaitForExit();
        }
    }

    // Test kind: true external-boundary test that a long command line is not truncated by the probe.
    [Fact]
    public void StopRecognizesTheRunMarkerOnACommandLineLongerThanTheTerminalWidth()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var state = new TestWorkspace();
        var paths = new ScriptPaths(state.Root);
        var padding = new string('x', 400);
        using var agent = StartShell($"exec sh -c 'while :; do sleep 1; done' agent {padding} {Marker}");
        File.WriteAllText(paths.Pid, Pid(agent));
        try
        {
            // Act
            var exit = RunShell(NarrowPs + Stop(paths));

            // Assert
            Assert.Equal(0, exit);
            Assert.True(agent.WaitForExit(10_000));
            Assert.False(File.Exists(paths.Pid));
        }
        finally
        {
            if (!agent.HasExited)
            {
                agent.Kill();
                agent.WaitForExit();
            }
        }
    }

    // Test kind: true external-boundary test that a failed process probe keeps the record and fails.
    [Fact]
    public void StopFailsAndKeepsTheRecordWhenTheProcessProbeErrors()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var state = new TestWorkspace();
        var paths = new ScriptPaths(state.Root);
        using var agent = StartIdleProcess();
        File.WriteAllText(paths.Pid, Pid(agent));
        try
        {
            // Act
            var exit = RunShell("ps() { return 7; }; " + Stop(paths));

            // Assert
            Assert.NotEqual(0, exit);
            Assert.True(File.Exists(paths.Pid));
            Assert.False(agent.HasExited);
        }
        finally
        {
            agent.Kill();
            agent.WaitForExit();
        }
    }

    // Test kind: true external-boundary test that a confirmed absent process clears the record.
    [Fact]
    public void StopRemovesTheRecordWhenTheProcessIsConfirmedAbsent()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var state = new TestWorkspace();
        var paths = new ScriptPaths(state.Root);
        File.WriteAllText(paths.Pid, "4242");

        // Act
        var exit = RunShell("ps() { return 1; }; " + Stop(paths));

        // Assert
        Assert.Equal(0, exit);
        Assert.False(File.Exists(paths.Pid));
    }

    // Test kind: true external-boundary test that ownership is re-probed before the forced kill.
    [Fact]
    public void StopDoesNotForceKillAProcessThatStoppedCarryingTheRunMarker()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var state = new TestWorkspace();
        var paths = new ScriptPaths(state.Root);
        using var stubborn = StartIdleProcess("trap '' TERM; ");
        File.WriteAllText(paths.Pid, Pid(stubborn));
        var counter = state.PathFor("probe-count");
        var fakeProbe = $"ps() {{ n=$(cat '{counter}' 2>/dev/null || echo 0); echo $((n+1)) > '{counter}'; "
            + $"if [ \"$n\" -lt 1 ]; then echo \"agent {Marker}\"; else echo unrelated; fi; }}; ";
        try
        {
            // Act
            var exit = RunShell(fakeProbe + Stop(paths));

            // Assert
            Assert.Equal(0, exit);
            Assert.False(stubborn.HasExited);
            Assert.False(File.Exists(paths.Pid));
        }
        finally
        {
            stubborn.Kill();
            stubborn.WaitForExit();
        }
    }

    // Test kind: true external-boundary test that a probe error after the signal is not treated as exit.
    [Fact]
    public void StopFailsWhenTheProbeErrorsAfterTheSignal()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var state = new TestWorkspace();
        var paths = new ScriptPaths(state.Root);
        using var agent = StartIdleProcess("trap '' TERM; ");
        File.WriteAllText(paths.Pid, Pid(agent));
        var counter = state.PathFor("probe-count");
        var fakeProbe = $"ps() {{ n=$(cat '{counter}' 2>/dev/null || echo 0); echo $((n+1)) > '{counter}'; "
            + $"if [ \"$n\" -lt 1 ]; then echo \"agent {Marker}\"; else return 7; fi; }}; ";
        try
        {
            // Act
            var exit = RunShell(fakeProbe + Stop(paths));

            // Assert
            Assert.NotEqual(0, exit);
            Assert.True(File.Exists(paths.Pid));
        }
        finally
        {
            agent.Kill();
            agent.WaitForExit();
        }
    }

    // Test kind: true external-boundary test that a probe error with the absent-process exit status is not absence.
    [Fact]
    public void StopFailsAndKeepsTheRecordWhenTheProbeExitsOneWithStderrOutput()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var state = new TestWorkspace();
        var paths = new ScriptPaths(state.Root);
        File.WriteAllText(paths.Pid, "4242");

        // Act
        var exit = RunShell("ps() { echo \"ps: cannot access process table\" >&2; return 1; }; " + Stop(paths));

        // Assert
        Assert.NotEqual(0, exit);
        Assert.True(File.Exists(paths.Pid));
    }

    // Test kind: true external-boundary test that a missing record fails closed when the launch outcome is unknown.
    [Fact]
    public void StopFailsWhenTheRecordIsMissingAndTheLaunchOutcomeIsUnknown()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var state = new TestWorkspace();
        var paths = new ScriptPaths(state.Root);
        File.WriteAllText(paths.Socket, string.Empty);

        // Act
        var exit = RunShell(Stop(paths));

        // Assert
        Assert.NotEqual(0, exit);
        Assert.True(File.Exists(paths.Socket));
    }

    // Test kind: true external-boundary test that a missing record is accepted once the launch proved no agent started.
    [Fact]
    public void StopAcceptsAMissingRecordWhenTheLaunchProvedNoAgentStarted()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var state = new TestWorkspace();
        var paths = new ScriptPaths(state.Root);
        File.WriteAllText(paths.Socket, string.Empty);

        // Act
        var exit = RunShell(AgentScripts.Stop(paths.Socket, paths.Ready, paths.Pid, Marker, launchOutcomeKnown: true));

        // Assert
        Assert.Equal(0, exit);
        Assert.False(File.Exists(paths.Socket));
    }

    // Test kind: true external-boundary test running the real stop script through a shell. A
    // missing record must not hide an agent that is still alive.
    [Fact]
    public void StopFailsWhenTheRecordIsMissingButAnAgentStillCarriesTheRunMarker()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var state = new TestWorkspace();
        var paths = new ScriptPaths(state.Root);
        File.WriteAllText(paths.Socket, string.Empty);
        using var agent = StartIdleProcess($": --run {Marker}; ");
        try
        {
            // Act
            var exit = RunShell(AgentScripts.Stop(paths.Socket, paths.Ready, paths.Pid, Marker, launchOutcomeKnown: true));

            // Assert
            Assert.NotEqual(0, exit);
            Assert.True(File.Exists(paths.Socket));
        }
        finally
        {
            agent.Kill(entireProcessTree: true);
            agent.WaitForExit();
        }
    }

    // Test kind: true external-boundary test that the stop script can be repeated. The runner
    // retries it when the result of an attempt that already ran is lost in transport.
    [Fact]
    public void StopSucceedsWhenRepeatedAfterItAlreadyStoppedTheAgent()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var state = new TestWorkspace();
        var paths = new ScriptPaths(state.Root);
        RunShell(Launch(paths, Idle));
        var stop = AgentScripts.Stop(paths.Socket, paths.Ready, paths.Pid, Marker, launchOutcomeKnown: true);
        RunShell(stop);

        // Act
        var exit = RunShell(stop);

        // Assert
        Assert.Equal(0, exit);
    }

    // Test kind: true external-boundary test that a missing record fails closed when the
    // processes cannot be listed.
    [Fact]
    public void StopFailsWhenTheRecordIsMissingAndTheProcessListingFails()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var state = new TestWorkspace();
        var paths = new ScriptPaths(state.Root);
        File.WriteAllText(paths.Socket, string.Empty);

        // Act
        var exit = RunShell("ps() { return 7; }; " + AgentScripts.Stop(paths.Socket, paths.Ready, paths.Pid, Marker, launchOutcomeKnown: true));

        // Assert
        Assert.NotEqual(0, exit);
        Assert.True(File.Exists(paths.Socket));
    }

    private static Process StartIdleProcess(string prefix = "") =>
        StartShell(prefix + "while :; do sleep 1; done");

    private static Process StartShell(string script) =>
        Process.Start(new ProcessStartInfo("/bin/sh") { ArgumentList = { "-c", script } })
            ?? throw new InvalidOperationException("the shell process did not start");

    private static string Pid(Process process) =>
        process.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private string Launch(ScriptPaths paths, string agentBody) =>
        AgentScripts.Launch(
            paths.Directory,
            paths.Socket,
            paths.Ready,
            paths.Pid,
            paths.Log,
            ["/bin/sh", "-c", agentBody, "agent", "--run", Marker]);

    private string Stop(ScriptPaths paths) =>
        AgentScripts.Stop(paths.Socket, paths.Ready, paths.Pid, Marker);

    // Test kind: true external-boundary test reading the log tail through a real shell; this is
    // also the contract the fake guest relies on: exit 0 with text, exit 1 when the log is missing.
    [Fact]
    public void ReadLogTailPrintsOnlyTheLastBytesAndExitsZero()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var state = new TestWorkspace();
        var log = state.PathFor("agent with space.log");
        File.WriteAllText(log, new string('a', 5000) + "TAIL-MARK");
        var script = AgentScripts.ReadLogTail(log);

        // Act
        var (exit, output) = RunShellCapturing(script);

        // Assert
        Assert.Equal(0, exit);
        Assert.Equal(AgentScripts.LogTailBytes, output.Length);
        Assert.EndsWith("TAIL-MARK", output, StringComparison.Ordinal);
    }

    // Test kind: true external-boundary test of the missing-log contract.
    [Fact]
    public void ReadLogTailExitsOneWithoutOutputWhenTheLogIsMissing()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var state = new TestWorkspace();
        var script = AgentScripts.ReadLogTail(state.PathFor("absent.log"));

        // Act
        var (exit, output) = RunShellCapturing(script);

        // Assert
        Assert.Equal(1, exit);
        Assert.Equal(string.Empty, output);
    }

    private static (int Exit, string Output) RunShellCapturing(string script)
    {
        var info = new ProcessStartInfo("/bin/sh") { RedirectStandardOutput = true, RedirectStandardError = true };
        info.ArgumentList.Add("-c");
        info.ArgumentList.Add(script);
        using var process = Process.Start(info)
            ?? throw new InvalidOperationException("the shell process did not start");
        var output = process.StandardOutput.ReadToEnd();
        process.StandardError.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output);
    }

    private static int RunShell(string script)
    {
        var info = new ProcessStartInfo("/bin/sh") { RedirectStandardOutput = true, RedirectStandardError = true };
        info.ArgumentList.Add("-c");
        info.ArgumentList.Add(script);
        using var process = Process.Start(info)
            ?? throw new InvalidOperationException("the shell process did not start");
        process.StandardOutput.ReadToEnd();
        process.StandardError.ReadToEnd();
        process.WaitForExit();
        return process.ExitCode;
    }

    private static string WaitForText(string path)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            if (File.Exists(path))
            {
                var text = File.ReadAllText(path).Trim();
                if (text.Length > 0)
                {
                    return text;
                }
            }

            Thread.Sleep(50);
        }

        throw new TimeoutException($"{path} was not written");
    }

    private sealed record ScriptPaths(string Directory)
    {
        public string Socket => Path.Combine(Directory, "attest.sock");

        public string Ready => Path.Combine(Directory, "ready");

        public string Pid => Path.Combine(Directory, "agent.pid");

        public string Log => Path.Combine(Directory, "agent.log");
    }
}
