using System.Diagnostics;

namespace OcFleet.VmRunner.Tests;

public sealed class StaleRunCleanupTests
{
    private const string RunA = "20261224T120000Z-aaaaaaaaaaaa";
    private const string RunB = "20261224T120001Z-bbbbbbbbbbbb";

    // Test kind: contract test running the exact-path cleanup script through a real shell over a
    // temporary tree.
    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void RemoveStaleRunRemovesOnlyTheNamedRunPathsAndPreservesSiblings()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        var temp = Directory.CreateTempSubdirectory("oc-fleet-clean-").FullName;
        try
        {
            var guestRoot = Path.Combine(temp, "guest");
            var channelRoot = Path.Combine(temp, "channel");
            var logs = Path.Combine(temp, "logs");
            Directory.CreateDirectory(Path.Combine(guestRoot, RunA, "repo"));
            Directory.CreateDirectory(Path.Combine(guestRoot, RunB, "repo"));
            Directory.CreateDirectory(Path.Combine(guestRoot, "keep-me"));
            Directory.CreateDirectory(Path.Combine(channelRoot, RunA));
            Directory.CreateDirectory(Path.Combine(channelRoot, RunB));
            Directory.CreateDirectory(logs);
            Directory.CreateDirectory(Path.Combine(logs, $"oc-fleet-ui-tmp-{RunA}"));
            Directory.CreateDirectory(Path.Combine(logs, $"oc-fleet-ui-tmp-{RunB}"));
            File.WriteAllText(Path.Combine(guestRoot, RunB, "repo", "keep.txt"), "b");
            File.WriteAllText(Path.Combine(channelRoot, RunB, "attest.sock"), "b");
            File.WriteAllText(Path.Combine(logs, $"oc-fleet-ui-attest-{RunA}.log"), "a");
            File.WriteAllText(Path.Combine(logs, $"oc-fleet-ui-attest-{RunB}.log"), "b");
            File.WriteAllText(Path.Combine(logs, "unrelated.log"), "other");
            var script = AgentScripts.RemoveStaleRun(guestRoot, channelRoot, logs, RunA);

            // Act
            var exit = RunShell(script);

            // Assert
            Assert.Equal(0, exit);
            Assert.False(Directory.Exists(Path.Combine(guestRoot, RunA)));
            Assert.False(Directory.Exists(Path.Combine(channelRoot, RunA)));
            Assert.False(Directory.Exists(Path.Combine(logs, $"oc-fleet-ui-tmp-{RunA}")));
            Assert.False(File.Exists(Path.Combine(logs, $"oc-fleet-ui-attest-{RunA}.log")));
            Assert.True(File.Exists(Path.Combine(guestRoot, RunB, "repo", "keep.txt")));
            Assert.True(File.Exists(Path.Combine(channelRoot, RunB, "attest.sock")));
            Assert.True(Directory.Exists(Path.Combine(logs, $"oc-fleet-ui-tmp-{RunB}")));
            Assert.True(Directory.Exists(Path.Combine(guestRoot, "keep-me")));
            Assert.True(File.Exists(Path.Combine(logs, $"oc-fleet-ui-attest-{RunB}.log")));
            Assert.True(File.Exists(Path.Combine(logs, "unrelated.log")));
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    // Test kind: contract test; an absent guest, channel, and log directory is not an error.
    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void RemoveStaleRunSucceedsWhenNothingExists()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        var script = AgentScripts.RemoveStaleRun(
            "/nonexistent-oc-fleet-root",
            "/nonexistent-oc-fleet-channel",
            "/nonexistent-oc-fleet-logs",
            RunA);

        // Act
        var exit = RunShell(script);

        // Assert
        Assert.Equal(0, exit);
    }

    // Test kind: contract test; repeating the cleanup after it already ran is safe.
    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void RemoveStaleRunCanBeRepeatedSafely()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        var temp = Directory.CreateTempSubdirectory("oc-fleet-clean-repeat-").FullName;
        try
        {
            var guestRoot = Path.Combine(temp, "guest");
            var channelRoot = Path.Combine(temp, "channel");
            var logs = Path.Combine(temp, "logs");
            Directory.CreateDirectory(Path.Combine(guestRoot, RunA, "repo"));
            Directory.CreateDirectory(Path.Combine(channelRoot, RunA));
            Directory.CreateDirectory(logs);
            File.WriteAllText(Path.Combine(logs, $"oc-fleet-ui-attest-{RunA}.log"), "a");
            var script = AgentScripts.RemoveStaleRun(guestRoot, channelRoot, logs, RunA);
            RunShell(script);

            // Act
            var exit = RunShell(script);

            // Assert
            Assert.Equal(0, exit);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    // Test kind: contract test; a removal failure exits nonzero instead of reporting success.
    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void RemoveStaleRunFailsWhenTheLogPathCannotBeRemoved()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        var temp = Directory.CreateTempSubdirectory("oc-fleet-clean-fail-").FullName;
        try
        {
            var guestRoot = Path.Combine(temp, "guest");
            var channelRoot = Path.Combine(temp, "channel");
            var logs = Path.Combine(temp, "logs");
            Directory.CreateDirectory(Path.Combine(logs, $"oc-fleet-ui-attest-{RunA}.log", "child"));
            var script = AgentScripts.RemoveStaleRun(guestRoot, channelRoot, logs, RunA);

            // Act
            var exit = RunShell(script);

            // Assert
            Assert.NotEqual(0, exit);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    private static int RunShell(string script)
    {
        var info = new ProcessStartInfo("/bin/sh") { RedirectStandardOutput = true, RedirectStandardError = true };
        info.ArgumentList.Add("-c");
        info.ArgumentList.Add(script);
        using Process process = Process.Start(info)
            ?? throw new InvalidOperationException("the shell process did not start");
        process.StandardOutput.ReadToEnd();
        process.StandardError.ReadToEnd();
        process.WaitForExit();
        return process.ExitCode;
    }
}
