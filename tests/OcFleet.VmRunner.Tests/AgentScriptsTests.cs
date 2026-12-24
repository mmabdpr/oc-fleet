using System.Diagnostics;

namespace OcFleet.VmRunner.Tests;

public sealed class AgentScriptsTests
{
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
        var launch = AgentScripts.Launch(
            paths.Directory,
            paths.Socket,
            paths.Ready,
            paths.Pid,
            paths.Log,
            ["/bin/sh", "-c", $"echo $$ > '{reported}'; exec sleep 30", "agent"]);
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
            RunShell(AgentScripts.Stop(paths.Socket, paths.Ready, paths.Pid));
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
        var launch = AgentScripts.Launch(paths.Directory, paths.Socket, paths.Ready, paths.Pid, paths.Log, ["/bin/sh", "-c", "exec sleep 30", "agent"]);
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
            RunShell(AgentScripts.Stop(paths.Socket, paths.Ready, paths.Pid));
        }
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
        RunShell(AgentScripts.Launch(paths.Directory, paths.Socket, paths.Ready, paths.Pid, paths.Log, ["/bin/sh", "-c", "exec sleep 30", "agent"]));
        var pid = WaitForText(paths.Pid);
        File.WriteAllText(paths.Socket, string.Empty);
        File.WriteAllText(paths.Ready, string.Empty);

        // Act
        var exit = RunShell(AgentScripts.Stop(paths.Socket, paths.Ready, paths.Pid));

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
        RunShell(AgentScripts.Launch(
            paths.Directory,
            paths.Socket,
            paths.Ready,
            paths.Pid,
            paths.Log,
            ["/bin/sh", "-c", $"trap '' TERM; echo up > '{ready}'; while :; do sleep 1; done", "agent"]));
        var pid = WaitForText(paths.Pid);
        WaitForText(ready);

        // Act
        var exit = RunShell(AgentScripts.Stop(paths.Socket, paths.Ready, paths.Pid));

        // Assert
        Assert.Equal(0, exit);
        Assert.NotEqual(0, RunShell($"kill -0 {pid}"));
    }

    // Test kind: true external-boundary test that stop is a no-op cleanup when no agent was recorded.
    [Fact]
    public void StopSucceedsWhenNoAgentWasRecorded()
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
        var exit = RunShell(AgentScripts.Stop(paths.Socket, paths.Ready, paths.Pid));

        // Assert
        Assert.Equal(0, exit);
        Assert.False(File.Exists(paths.Socket));
    }

    private static int RunShell(string script)
    {
        var info = new ProcessStartInfo("/bin/sh") { RedirectStandardOutput = true, RedirectStandardError = true };
        info.ArgumentList.Add("-c");
        info.ArgumentList.Add(script);
        using var process = Process.Start(info)!;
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
