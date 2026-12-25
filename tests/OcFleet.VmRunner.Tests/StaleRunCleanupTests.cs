using System.Diagnostics;

namespace OcFleet.VmRunner.Tests;

public sealed class StaleRunCleanupTests
{
    private const string CurrentRun = "20261224T130000Z-cccccccccccc";

    // Test kind: contract test running the cleanup script through a real shell over a temporary tree.
    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void CleanStaleRunsRemovesOnlyEarlierRunDirectoriesAndLogs()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        var temp = Directory.CreateTempSubdirectory("oc-fleet-clean-").FullName;
        try
        {
            var root = Path.Combine(temp, "root");
            var logs = Path.Combine(temp, "logs");
            Directory.CreateDirectory(Path.Combine(root, "20261224T120000Z-aaaaaaaaaaaa", "repo"));
            Directory.CreateDirectory(Path.Combine(root, CurrentRun, "repo"));
            Directory.CreateDirectory(Path.Combine(root, "keep-me"));
            Directory.CreateDirectory(logs);
            File.WriteAllText(Path.Combine(root, "20261224T120001Z-bbbbbbbbbbbb"), "a file, not a run directory");
            File.WriteAllText(Path.Combine(logs, "oc-fleet-ui-attest-20261224T120000Z-aaaaaaaaaaaa.log"), "old");
            File.WriteAllText(Path.Combine(logs, $"oc-fleet-ui-attest-{CurrentRun}.log"), "current");
            File.WriteAllText(Path.Combine(logs, "unrelated.log"), "other");
            var script = AgentScripts.CleanStaleRuns(root, logs, CurrentRun);

            // Act
            var exit = RunShell(script);

            // Assert
            Assert.Equal(0, exit);
            Assert.False(Directory.Exists(Path.Combine(root, "20261224T120000Z-aaaaaaaaaaaa")));
            Assert.True(Directory.Exists(Path.Combine(root, CurrentRun, "repo")));
            Assert.True(Directory.Exists(Path.Combine(root, "keep-me")));
            Assert.True(File.Exists(Path.Combine(root, "20261224T120001Z-bbbbbbbbbbbb")));
            Assert.False(File.Exists(Path.Combine(logs, "oc-fleet-ui-attest-20261224T120000Z-aaaaaaaaaaaa.log")));
            Assert.True(File.Exists(Path.Combine(logs, $"oc-fleet-ui-attest-{CurrentRun}.log")));
            Assert.True(File.Exists(Path.Combine(logs, "unrelated.log")));
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    // Test kind: contract test; an absent root and log directory is not an error.
    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void CleanStaleRunsSucceedsWhenNothingExists()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        var script = AgentScripts.CleanStaleRuns("/nonexistent-oc-fleet-root", "/nonexistent-oc-fleet-logs", CurrentRun);

        // Act
        var exit = RunShell(script);

        // Assert
        Assert.Equal(0, exit);
    }

    // Test kind: contract test running the cleanup script through a real shell twice over the
    // same temporary tree; the retried command is safe to repeat.
    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void CleanStaleRunsSucceedsWhenRepeated()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        var temp = Directory.CreateTempSubdirectory("oc-fleet-clean-repeat-").FullName;
        try
        {
            var root = Path.Combine(temp, "root");
            var logs = Path.Combine(temp, "logs");
            Directory.CreateDirectory(Path.Combine(root, "20261224T120000Z-aaaaaaaaaaaa", "repo"));
            Directory.CreateDirectory(Path.Combine(root, CurrentRun, "repo"));
            Directory.CreateDirectory(Path.Combine(root, "keep-me"));
            Directory.CreateDirectory(logs);
            File.WriteAllText(Path.Combine(logs, "oc-fleet-ui-attest-20261224T120000Z-aaaaaaaaaaaa.log"), "old");
            File.WriteAllText(Path.Combine(logs, $"oc-fleet-ui-attest-{CurrentRun}.log"), "current");
            File.WriteAllText(Path.Combine(logs, "unrelated.log"), "other");
            var script = AgentScripts.CleanStaleRuns(root, logs, CurrentRun);
            var firstExit = RunShell(script);

            // Act
            var secondExit = RunShell(script);

            // Assert
            Assert.Equal(0, firstExit);
            Assert.Equal(0, secondExit);
            Assert.False(Directory.Exists(Path.Combine(root, "20261224T120000Z-aaaaaaaaaaaa")));
            Assert.False(File.Exists(Path.Combine(logs, "oc-fleet-ui-attest-20261224T120000Z-aaaaaaaaaaaa.log")));
            Assert.True(Directory.Exists(Path.Combine(root, CurrentRun, "repo")));
            Assert.True(Directory.Exists(Path.Combine(root, "keep-me")));
            Assert.True(File.Exists(Path.Combine(logs, $"oc-fleet-ui-attest-{CurrentRun}.log")));
            Assert.True(File.Exists(Path.Combine(logs, "unrelated.log")));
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
        using var process = Process.Start(info)
            ?? throw new InvalidOperationException("the shell process did not start");
        process.StandardOutput.ReadToEnd();
        process.StandardError.ReadToEnd();
        process.WaitForExit();
        return process.ExitCode;
    }
}
