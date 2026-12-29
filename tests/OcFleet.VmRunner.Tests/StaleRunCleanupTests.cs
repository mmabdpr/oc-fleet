using System.Diagnostics;
using System.Globalization;
using System.Text;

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

    // Test kind: true external-boundary test; cleanup reaps a marked detached child tree,
    // including a TERM-ignoring child, before removing the run paths.
    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public async Task RemoveStaleRunReapsMarkedDetachedTreeIncludingTermIgnoringChild()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        var temp = Directory.CreateTempSubdirectory("oc-fleet-reap-tree-").FullName;
        Process? parent = null;
        int? childPid = null;
        DateTime? childStarted = null;
        try
        {
            var guestRoot = Path.Combine(temp, "guest");
            var channelRoot = Path.Combine(temp, "channel");
            var logs = Path.Combine(temp, "logs");
            CreateRunPaths(guestRoot, channelRoot, logs, RunA);
            parent = StartNodeWithCode(
                RunA,
                """
                const { spawn } = require('node:child_process');
                const child = spawn(process.execPath, ['-e', 'process.on("SIGTERM", () => {}); console.log("ready"); setInterval(() => {}, 1000);'], { detached: true, stdio: ['ignore', 'inherit', 'ignore'] });
                console.log(child.pid);
                setInterval(() => {}, 1000);
                """);
            var childPidSeen = false;
            var readySeen = false;
            while (!childPidSeen || !readySeen)
            {
                var line = await ReadLineAsync(parent);
                if (line == "ready")
                {
                    readySeen = true;
                }
                else if (int.TryParse(line, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
                {
                    childPid = parsed;
                    childPidSeen = true;
                }
            }

            using Process child = Process.GetProcessById(childPid!.Value);
            childStarted = child.StartTime;
            var observedChildPid = childPid.Value;
            var tempPath = Path.Combine(logs, $"oc-fleet-ui-tmp-{RunA}");
            var removalObservation = Path.Combine(temp, "child-at-removal");
            var expectedTempPathFile = Path.Combine(temp, "expected-temp-path");
            await File.WriteAllTextAsync(expectedTempPathFile, tempPath);
            var rmShim = "rm() { _rm_target=\"$(cat "
                + ShellQuote.Quote(expectedTempPathFile)
                + " 2>/dev/null)\"; "
                + "if [ \"$1\" = \"-rf\" ] && [ \"$2\" = \"$_rm_target\" ]; then "
                + $"if kill -0 '{observedChildPid}' 2>/dev/null; then printf 'alive\\n' > {ShellQuote.Quote(removalObservation)}; else printf 'dead\\n' > {ShellQuote.Quote(removalObservation)}; fi; "
                + "fi; command rm \"$@\"; }; ";
            var script = AgentScripts.RemoveStaleRun(guestRoot, channelRoot, logs, RunA);

            // Act
            ShellResult result = RunShellCapture(rmShim + script);

            // Assert
            Assert.True(result.ExitCode == 0, $"exit={result.ExitCode} stdout={result.StdOut} stderr={result.StdErr}");
            Assert.Contains("reaped=2 remaining=0", result.StdOut, StringComparison.Ordinal);
            Assert.True(File.Exists(removalObservation));
            Assert.Equal("dead", (await File.ReadAllTextAsync(removalObservation)).Trim());
            Assert.True(parent.WaitForExit(5000));
            await WaitUntilGoneAsync(childPid.Value, TimeSpan.FromSeconds(10));
            Assert.False(IsProcessAlive(childPid.Value));
            Assert.False(Directory.Exists(Path.Combine(guestRoot, RunA)));
            Assert.False(Directory.Exists(Path.Combine(channelRoot, RunA)));
            Assert.False(Directory.Exists(tempPath));
            Assert.False(File.Exists(Path.Combine(logs, $"oc-fleet-ui-attest-{RunA}.log")));
        }
        finally
        {
            KillIfAlive(parent);
            if (childPid is int pid && childStarted is DateTime started)
            {
                KillIfAlive(pid, started);
            }

            Directory.Delete(temp, recursive: true);
        }
    }

    // Test kind: true external-boundary test; another run and a run identity with a shared prefix
    // keep their processes and paths.
    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public async Task RemoveStaleRunPreservesAnotherRunAndPrefixRunProcessesAndPaths()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        const string runA = "run-1";
        const string runB = "run-10";
        var temp = Directory.CreateTempSubdirectory("oc-fleet-reap-prefix-").FullName;
        Process? processA = null;
        Process? processB = null;
        try
        {
            var guestRoot = Path.Combine(temp, "guest");
            var channelRoot = Path.Combine(temp, "channel");
            var logs = Path.Combine(temp, "logs");
            CreateRunPaths(guestRoot, channelRoot, logs, runA);
            CreateRunPaths(guestRoot, channelRoot, logs, runB);
            var tempB = Path.Combine(logs, $"oc-fleet-ui-tmp-{runB}");
            var guestB = Path.Combine(guestRoot, runB);
            processA = StartNode(runA);
            processB = StartNode(runB, tempB, guestB);
            await Task.Delay(300);
            var script = AgentScripts.RemoveStaleRun(guestRoot, channelRoot, logs, runA);

            // Act
            ShellResult result = RunShellCapture(script);

            // Assert
            Assert.Equal(0, result.ExitCode);
            Assert.Contains("reaped=1 remaining=0", result.StdOut, StringComparison.Ordinal);
            Assert.True(processA.WaitForExit(5000));
            Assert.True(IsProcessAlive(processB.Id));
            Assert.False(Directory.Exists(Path.Combine(guestRoot, runA)));
            Assert.False(Directory.Exists(Path.Combine(channelRoot, runA)));
            Assert.False(Directory.Exists(Path.Combine(logs, $"oc-fleet-ui-tmp-{runA}")));
            Assert.False(File.Exists(Path.Combine(logs, $"oc-fleet-ui-attest-{runA}.log")));
            Assert.True(Directory.Exists(guestB));
            Assert.True(Directory.Exists(Path.Combine(channelRoot, runB)));
            Assert.True(Directory.Exists(tempB));
            Assert.True(File.Exists(Path.Combine(logs, $"oc-fleet-ui-attest-{runB}.log")));
        }
        finally
        {
            KillIfAlive(processA);
            KillIfAlive(processB);
            Directory.Delete(temp, recursive: true);
        }
    }

    // Test kind: true external-boundary test; owners identified only by an argv path are reaped.
    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public async Task RemoveStaleRunReapsArgvPathOnlyOwners()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        const string runId = "run-argv-001";
        var temp = Directory.CreateTempSubdirectory("oc-fleet-reap-argv-").FullName;
        Process? tempOwner = null;
        Process? guestOwner = null;
        try
        {
            var guestRoot = Path.Combine(temp, "guest");
            var channelRoot = Path.Combine(temp, "channel");
            var logs = Path.Combine(temp, "logs");
            CreateRunPaths(guestRoot, channelRoot, logs, runId);
            var tempPath = Path.Combine(logs, $"oc-fleet-ui-tmp-{runId}");
            var guestPath = Path.Combine(guestRoot, runId);
            tempOwner = StartNode(null, tempPath);
            guestOwner = StartNode(null, guestPath);
            await Task.Delay(300);
            var script = AgentScripts.RemoveStaleRun(guestRoot, channelRoot, logs, runId);

            // Act
            ShellResult result = RunShellCapture(script);

            // Assert
            Assert.Equal(0, result.ExitCode);
            Assert.Contains("reaped=2 remaining=0", result.StdOut, StringComparison.Ordinal);
            Assert.True(tempOwner.WaitForExit(5000));
            Assert.True(guestOwner.WaitForExit(5000));
            Assert.False(Directory.Exists(guestPath));
            Assert.False(Directory.Exists(Path.Combine(channelRoot, runId)));
            Assert.False(Directory.Exists(tempPath));
            Assert.False(File.Exists(Path.Combine(logs, $"oc-fleet-ui-attest-{runId}.log")));
        }
        finally
        {
            KillIfAlive(tempOwner);
            KillIfAlive(guestOwner);
            Directory.Delete(temp, recursive: true);
        }
    }

    // Test kind: true external-boundary test; repeated cleanup after reaping owners succeeds.
    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public async Task RemoveStaleRunRepeatedAfterReapingOwnersSucceeds()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        const string runId = "run-argv-002";
        var temp = Directory.CreateTempSubdirectory("oc-fleet-reap-repeat-owner-").FullName;
        Process? owner = null;
        try
        {
            var guestRoot = Path.Combine(temp, "guest");
            var channelRoot = Path.Combine(temp, "channel");
            var logs = Path.Combine(temp, "logs");
            CreateRunPaths(guestRoot, channelRoot, logs, runId);
            owner = StartNode(null, Path.Combine(logs, $"oc-fleet-ui-tmp-{runId}"));
            await Task.Delay(300);
            var script = AgentScripts.RemoveStaleRun(guestRoot, channelRoot, logs, runId);
            _ = RunShellCapture(script);
            _ = owner.WaitForExit(5000);

            // Act
            ShellResult result = RunShellCapture(script);

            // Assert
            Assert.Equal(0, result.ExitCode);
            Assert.Contains("reaped=0 remaining=0", result.StdOut, StringComparison.Ordinal);
            Assert.True(owner.HasExited);
            Assert.False(Directory.Exists(Path.Combine(guestRoot, runId)));
            Assert.False(Directory.Exists(Path.Combine(channelRoot, runId)));
            Assert.False(Directory.Exists(Path.Combine(logs, $"oc-fleet-ui-tmp-{runId}")));
            Assert.False(File.Exists(Path.Combine(logs, $"oc-fleet-ui-attest-{runId}.log")));
        }
        finally
        {
            KillIfAlive(owner);
            Directory.Delete(temp, recursive: true);
        }
    }

    // Test kind: contract test with a shimmed ps that renders newlines as spaces, matching
    // Linux procps; cleanup must not match its own command line and must still remove paths.
    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void RemoveStaleRunDoesNotMatchItsOwnCommandLineWhenPsRendersNewlinesAsSpaces()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        var temp = Directory.CreateTempSubdirectory("oc-fleet-reap-linux-ps-").FullName;
        try
        {
            var guestRoot = Path.Combine(temp, "guest");
            var channelRoot = Path.Combine(temp, "channel");
            var logs = Path.Combine(temp, "logs");
            CreateRunPaths(guestRoot, channelRoot, logs, RunA);
            var psShim = "ps() { command ps \"$@\" | sed 's/\\\\012/ /g'; }; ";
            var script = AgentScripts.RemoveStaleRun(guestRoot, channelRoot, logs, RunA);

            // Act
            ShellResult result = RunShellCapture(psShim + script);

            // Assert
            Assert.Equal(0, result.ExitCode);
            Assert.Contains("reaped=0 remaining=0", result.StdOut, StringComparison.Ordinal);
            Assert.False(Directory.Exists(Path.Combine(guestRoot, RunA)));
            Assert.False(Directory.Exists(Path.Combine(channelRoot, RunA)));
            Assert.False(Directory.Exists(Path.Combine(logs, $"oc-fleet-ui-tmp-{RunA}")));
            Assert.False(File.Exists(Path.Combine(logs, $"oc-fleet-ui-attest-{RunA}.log")));
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    // Test kind: true external-boundary test; argv-only owners whose paths start with /tmp/ are
    // also reaped when the process listing resolves the /tmp symlink to /private/tmp.
    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public async Task RemoveStaleRunReapsArgvOwnersUsingPrivatePrefixedTmpPaths()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        const string runId = "run-private-001";
        var root = Path.Combine("/tmp", $"oc-fleet-reap-private-{Guid.NewGuid():N}");
        Process? tempOwner = null;
        Process? guestOwner = null;
        try
        {
            var guestRoot = Path.Combine(root, "guest");
            var channelRoot = Path.Combine(root, "channel");
            var logs = Path.Combine(root, "logs");
            CreateRunPaths(guestRoot, channelRoot, logs, runId);
            var tempPath = Path.Combine(logs, $"oc-fleet-ui-tmp-{runId}");
            var guestPath = Path.Combine(guestRoot, runId);
            tempOwner = StartNode(null, $"/private{tempPath}");
            guestOwner = StartNode(null, $"/private{guestPath}");
            await Task.Delay(300);
            var script = AgentScripts.RemoveStaleRun(guestRoot, channelRoot, logs, runId);

            // Act
            ShellResult result = RunShellCapture(script);

            // Assert
            Assert.Equal(0, result.ExitCode);
            Assert.Contains("reaped=2 remaining=0", result.StdOut, StringComparison.Ordinal);
            Assert.True(tempOwner.WaitForExit(5000));
            Assert.True(guestOwner.WaitForExit(5000));
            Assert.False(Directory.Exists(guestPath));
            Assert.False(Directory.Exists(Path.Combine(channelRoot, runId)));
            Assert.False(Directory.Exists(tempPath));
            Assert.False(File.Exists(Path.Combine(logs, $"oc-fleet-ui-attest-{runId}.log")));
        }
        finally
        {
            KillIfAlive(tempOwner);
            KillIfAlive(guestOwner);
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    // Test kind: true external-boundary test; an owned process spawned during the TERM wait is
    // reaped by an additional scan-and-kill round before the final verification.
    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public async Task RemoveStaleRunReapsOwnedProcessSpawnedDuringTermWait()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        var temp = Directory.CreateTempSubdirectory("oc-fleet-reap-late-").FullName;
        Process? parent = null;
        int? childPid = null;
        DateTime? childStarted = null;
        try
        {
            var guestRoot = Path.Combine(temp, "guest");
            var channelRoot = Path.Combine(temp, "channel");
            var logs = Path.Combine(temp, "logs");
            CreateRunPaths(guestRoot, channelRoot, logs, RunA);
            parent = StartNodeWithCode(
                RunA,
                """
                const { spawn } = require('node:child_process');
                process.on('SIGTERM', () => {
                  const child = spawn(process.execPath, ['-e', 'setInterval(() => {}, 1000);'], { detached: true, stdio: ['ignore', 'ignore', 'ignore'] });
                  console.log(child.pid);
                });
                console.log('ready');
                setInterval(() => {}, 1000);
                """);
            var ready = await ReadLineAsync(parent);
            if (ready != "ready")
            {
                throw new InvalidOperationException($"unexpected startup output: {ready}");
            }

            var script = AgentScripts.RemoveStaleRun(guestRoot, channelRoot, logs, RunA);

            // Act
            (ShellResult result, string childLine) = await RunShellCaptureWhileReadingLineAsync(script, parent);

            // Capture and track the detached child before any assertion so teardown always reaps it.
            if (int.TryParse(childLine, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedChild))
            {
                childPid = parsedChild;
                try
                {
                    using Process child = Process.GetProcessById(childPid.Value);
                    childStarted = child.StartTime;
                }
                catch (ArgumentException)
                {
                    childStarted = null;
                }
                catch (InvalidOperationException)
                {
                    childStarted = null;
                }
            }

            // Assert
            Assert.Equal(0, result.ExitCode);
            Assert.Contains("reaped=1 remaining=0", result.StdOut, StringComparison.Ordinal);
            Assert.True(parent.WaitForExit(5000));
            Assert.True(childPid.HasValue);
            await WaitUntilGoneAsync(childPid.Value, TimeSpan.FromSeconds(10));
            Assert.False(IsProcessAlive(childPid.Value));
            Assert.False(Directory.Exists(Path.Combine(guestRoot, RunA)));
            Assert.False(Directory.Exists(Path.Combine(channelRoot, RunA)));
            Assert.False(Directory.Exists(Path.Combine(logs, $"oc-fleet-ui-tmp-{RunA}")));
            Assert.False(File.Exists(Path.Combine(logs, $"oc-fleet-ui-attest-{RunA}.log")));
        }
        finally
        {
            KillIfAlive(parent);
            if (childPid is int pid && childStarted is DateTime started)
            {
                KillIfAlive(pid, started);
            }

            Directory.Delete(temp, recursive: true);
        }
    }

    // Test kind: contract test with shimmed ps and kill; a failed process listing leaves every path.
    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void RemoveStaleRunLeavesAllPathsWhenProcessListingFails()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        var temp = Directory.CreateTempSubdirectory("oc-fleet-reap-listfail-").FullName;
        try
        {
            var guestRoot = Path.Combine(temp, "guest");
            var channelRoot = Path.Combine(temp, "channel");
            var logs = Path.Combine(temp, "logs");
            CreateRunPaths(guestRoot, channelRoot, logs, RunA);
            var killLog = Path.Combine(temp, "kill.log");
            var psShim = "ps() { "
                + "if [ \"$#\" -ge 5 ] && [ \"$3\" = \"ppid=\" ]; then command ps \"$@\"; return $?; fi; "
                + "echo 'ps: cannot list processes' >&2; return 7; }; ";
            var killShim = $"kill() {{ printf '%s\\n' \"$*\" >> {ShellQuote.Quote(killLog)}; return 0; }}; ";
            var script = AgentScripts.RemoveStaleRun(guestRoot, channelRoot, logs, RunA);

            // Act
            ShellResult result = RunShellCapture(psShim + killShim + script);

            // Assert
            Assert.NotEqual(0, result.ExitCode);
            Assert.Contains("cannot list processes", result.StdErr, StringComparison.Ordinal);
            Assert.False(File.Exists(killLog));
            Assert.True(Directory.Exists(Path.Combine(guestRoot, RunA)));
            Assert.True(Directory.Exists(Path.Combine(channelRoot, RunA)));
            Assert.True(Directory.Exists(Path.Combine(logs, $"oc-fleet-ui-tmp-{RunA}")));
            Assert.True(File.Exists(Path.Combine(logs, $"oc-fleet-ui-attest-{RunA}.log")));
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    // Test kind: contract test with shimmed ps and kill; a surviving owned process leaves every
    // path and reports only counts.
    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void RemoveStaleRunLeavesAllPathsWhenAnOwnedProcessSurvives()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        const string fakePid = "424242";
        var temp = Directory.CreateTempSubdirectory("oc-fleet-reap-survivor-").FullName;
        try
        {
            var guestRoot = Path.Combine(temp, "guest");
            var channelRoot = Path.Combine(temp, "channel");
            var logs = Path.Combine(temp, "logs");
            CreateRunPaths(guestRoot, channelRoot, logs, RunA);
            var tempPath = Path.Combine(logs, $"oc-fleet-ui-tmp-{RunA}");
            var fakeProc = CreateFakeProcRoot(temp);
            var fakeProcEntry = Path.Combine(fakeProc, fakePid);
            Directory.CreateDirectory(fakeProcEntry);
            File.WriteAllBytes(Path.Combine(fakeProcEntry, "environ"), Encoding.UTF8.GetBytes($"OC_FLEET_UI_ISOLATION_RUN={RunA}\0"));
            var killLog = Path.Combine(temp, "kill.log");
            var psShim = "ps() { "
                + "if [ \"$#\" -ge 5 ] && [ \"$3\" = \"ppid=\" ]; then command ps \"$@\"; return $?; fi; "
                + $"if [ \"$1\" = \"-ww\" ] && [ \"$2\" = \"-A\" ]; then printf '%s\\n' {ShellQuote.Quote($"{fakePid} node {tempPath}")}; return 0; fi; "
                + $"if [ \"$1\" = \"-Eww\" ] && [ \"$2\" = \"-A\" ]; then printf '%s\\n' {ShellQuote.Quote($"{fakePid} node {tempPath}")}; return 0; fi; "
                + $"if [ \"$1\" = \"-ww\" ] && [ \"$2\" = \"-p\" ] && [ \"$3\" = {ShellQuote.Quote(fakePid)} ]; then printf '%s\\n' {ShellQuote.Quote($"node {tempPath}")}; return 0; fi; "
                + $"if [ \"$1\" = \"-Eww\" ] && [ \"$2\" = \"-p\" ] && [ \"$3\" = {ShellQuote.Quote(fakePid)} ]; then printf '%s\\n' {ShellQuote.Quote($"{fakePid} node {tempPath}")}; return 0; fi; "
                + "echo \"unexpected ps $*\" >&2; return 99; }; ";
            var killShim = $"kill() {{ printf '%s\\n' \"$*\" >> {ShellQuote.Quote(killLog)}; return 0; }}; sleep() {{ return 0; }}; ";
            var script = AgentScripts.RemoveStaleRun(guestRoot, channelRoot, logs, RunA, fakeProc);

            // Act
            ShellResult result = RunShellCapture(psShim + killShim + script);

            // Assert
            Assert.NotEqual(0, result.ExitCode);
            Assert.Contains("reaped=0 remaining=1", result.StdOut, StringComparison.Ordinal);
            Assert.DoesNotContain(tempPath, result.StdOut, StringComparison.Ordinal);
            Assert.True(File.Exists(killLog));
            var kills = File.ReadAllText(killLog);
            Assert.Contains($"-TERM {fakePid}", kills, StringComparison.Ordinal);
            Assert.Contains($"-KILL {fakePid}", kills, StringComparison.Ordinal);
            Assert.True(Directory.Exists(Path.Combine(guestRoot, RunA)));
            Assert.True(Directory.Exists(Path.Combine(channelRoot, RunA)));
            Assert.True(Directory.Exists(tempPath));
            Assert.True(File.Exists(Path.Combine(logs, $"oc-fleet-ui-attest-{RunA}.log")));
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    // Test kind: true external-boundary test; a process whose environment marks another run is
    // preserved even when its argv carries this run's marker text or temporary path.
    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public async Task RemoveStaleRunPreservesProcessMarkedForAnotherRunWhenArgvClaimsThisRun()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        var temp = Directory.CreateTempSubdirectory("oc-fleet-reap-conflict-").FullName;
        Process? owned = null;
        Process? conflictingMarker = null;
        Process? conflictingPath = null;
        try
        {
            var guestRoot = Path.Combine(temp, "guest");
            var channelRoot = Path.Combine(temp, "channel");
            var logs = Path.Combine(temp, "logs");
            CreateRunPaths(guestRoot, channelRoot, logs, RunA);
            var tempPath = Path.Combine(logs, $"oc-fleet-ui-tmp-{RunA}");
            owned = StartNode(RunA);
            conflictingMarker = StartNode(RunB, $"OC_FLEET_UI_ISOLATION_RUN={RunA}");
            conflictingPath = StartNode(RunB, tempPath, $"OC_FLEET_UI_ISOLATION_RUN={RunA}");
            await Task.Delay(300);
            var script = AgentScripts.RemoveStaleRun(guestRoot, channelRoot, logs, RunA);

            // Act
            ShellResult result = RunShellCapture(script);

            // Assert
            Assert.Equal(0, result.ExitCode);
            Assert.Contains("reaped=1 remaining=0", result.StdOut, StringComparison.Ordinal);
            Assert.True(owned.WaitForExit(5000));
            Assert.True(IsProcessAlive(conflictingMarker.Id));
            Assert.True(IsProcessAlive(conflictingPath.Id));
            Assert.False(Directory.Exists(tempPath));
            Assert.False(Directory.Exists(Path.Combine(guestRoot, RunA)));
            Assert.False(Directory.Exists(Path.Combine(channelRoot, RunA)));
            Assert.False(File.Exists(Path.Combine(logs, $"oc-fleet-ui-attest-{RunA}.log")));
        }
        finally
        {
            KillIfAlive(owned);
            KillIfAlive(conflictingMarker);
            KillIfAlive(conflictingPath);
            Directory.Delete(temp, recursive: true);
        }
    }

    // Test kind: true external-boundary test; marker text in argv alone is not environment
    // ownership and must not cause a process to be reaped.
    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public async Task RemoveStaleRunDoesNotTreatPlainArgumentMarkerAsOwnership()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        var temp = Directory.CreateTempSubdirectory("oc-fleet-reap-argmarker-").FullName;
        Process? decoy = null;
        try
        {
            var guestRoot = Path.Combine(temp, "guest");
            var channelRoot = Path.Combine(temp, "channel");
            var logs = Path.Combine(temp, "logs");
            CreateRunPaths(guestRoot, channelRoot, logs, RunA);
            decoy = StartNode(null, $"OC_FLEET_UI_ISOLATION_RUN={RunA}");
            await Task.Delay(300);
            var script = AgentScripts.RemoveStaleRun(guestRoot, channelRoot, logs, RunA);

            // Act
            ShellResult result = RunShellCapture(script);

            // Assert
            Assert.Equal(0, result.ExitCode);
            Assert.Contains("reaped=0 remaining=0", result.StdOut, StringComparison.Ordinal);
            Assert.True(IsProcessAlive(decoy.Id));
            Assert.False(Directory.Exists(Path.Combine(guestRoot, RunA)));
            Assert.False(Directory.Exists(Path.Combine(channelRoot, RunA)));
            Assert.False(Directory.Exists(Path.Combine(logs, $"oc-fleet-ui-tmp-{RunA}")));
            Assert.False(File.Exists(Path.Combine(logs, $"oc-fleet-ui-attest-{RunA}.log")));
        }
        finally
        {
            KillIfAlive(decoy);
            Directory.Delete(temp, recursive: true);
        }
    }

    // Test kind: true external-boundary test; marker-like text inside an unrelated environment
    // value with spaces, or a marker entry whose value is not exactly the run id, is not ownership.
    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public async Task RemoveStaleRunPreservesProcessWhoseEnvironmentValueContainsMarkerLikeText()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        var temp = Directory.CreateTempSubdirectory("oc-fleet-reap-envspace-").FullName;
        Process? valueDecoy = null;
        Process? suffixDecoy = null;
        try
        {
            var guestRoot = Path.Combine(temp, "guest");
            var channelRoot = Path.Combine(temp, "channel");
            var logs = Path.Combine(temp, "logs");
            CreateRunPaths(guestRoot, channelRoot, logs, RunA);
            valueDecoy = StartNodeWithEnvironment(
                new Dictionary<string, string> { ["NOTE"] = $"prefix OC_FLEET_UI_ISOLATION_RUN={RunA} suffix" });
            suffixDecoy = StartNodeWithEnvironment(
                new Dictionary<string, string> { ["OC_FLEET_UI_ISOLATION_RUN"] = $"{RunA} suffix" });
            await Task.Delay(300);
            var script = AgentScripts.RemoveStaleRun(guestRoot, channelRoot, logs, RunA);

            // Act
            ShellResult result = RunShellCapture(script);

            // Assert
            Assert.Equal(0, result.ExitCode);
            Assert.Contains("reaped=0 remaining=0", result.StdOut, StringComparison.Ordinal);
            Assert.True(IsProcessAlive(valueDecoy.Id));
            Assert.True(IsProcessAlive(suffixDecoy.Id));
            Assert.False(Directory.Exists(Path.Combine(guestRoot, RunA)));
            Assert.False(Directory.Exists(Path.Combine(channelRoot, RunA)));
            Assert.False(Directory.Exists(Path.Combine(logs, $"oc-fleet-ui-tmp-{RunA}")));
            Assert.False(File.Exists(Path.Combine(logs, $"oc-fleet-ui-attest-{RunA}.log")));
        }
        finally
        {
            KillIfAlive(valueDecoy);
            KillIfAlive(suffixDecoy);
            Directory.Delete(temp, recursive: true);
        }
    }

    // Test kind: contract test with a fake Linux proc tree and shimmed ps/kill; the Linux
    // environment probe reads NUL-delimited entries so a newline inside another entry does not
    // fabricate ownership, while an exact marker entry is reaped.
    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void RemoveStaleRunMatchesExactNulDelimitedLinuxEnvironmentEntries()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        const string ownedPid = "424244";
        const string decoyPid = "424245";
        var temp = Directory.CreateTempSubdirectory("oc-fleet-reap-linux-env-").FullName;
        try
        {
            var guestRoot = Path.Combine(temp, "guest");
            var channelRoot = Path.Combine(temp, "channel");
            var logs = Path.Combine(temp, "logs");
            CreateRunPaths(guestRoot, channelRoot, logs, RunA);
            var fakeProc = CreateFakeProcRoot(temp);
            var ownedProc = Path.Combine(fakeProc, ownedPid);
            Directory.CreateDirectory(ownedProc);
            File.WriteAllBytes(
                Path.Combine(ownedProc, "environ"),
                Encoding.UTF8.GetBytes($"FOO=bar\0OC_FLEET_UI_ISOLATION_RUN={RunA}\0"));
            var decoyProc = Path.Combine(fakeProc, decoyPid);
            Directory.CreateDirectory(decoyProc);
            File.WriteAllBytes(
                Path.Combine(decoyProc, "environ"),
                Encoding.UTF8.GetBytes($"NOTE=x\nOC_FLEET_UI_ISOLATION_RUN={RunA}\0"));
            var killLog = Path.Combine(temp, "kill.log");
            var killedFlag = Path.Combine(temp, "killed");
            var psShim = "ps() { "
                + "if [ \"$#\" -ge 5 ] && [ \"$3\" = \"ppid=\" ]; then command ps \"$@\"; return $?; fi; "
                + "if [ \"$1\" = \"-ww\" ] && [ \"$2\" = \"-A\" ]; then "
                + $"if [ -f {ShellQuote.Quote(killedFlag)} ]; then printf '%s\\n' '{decoyPid} node'; else printf '%s\\n' '{ownedPid} node' '{decoyPid} node'; fi; return 0; fi; "
                + "if [ \"$1\" = \"-ww\" ] && [ \"$2\" = \"-p\" ]; then "
                + $"if [ \"$3\" = '{ownedPid}' ] && [ -f {ShellQuote.Quote(killedFlag)} ]; then return 1; fi; printf '%s\\n' 'node'; return 0; fi; "
                + "echo \"unexpected ps $*\" >&2; return 99; }; ";
            var killShim = "kill() { "
                + $"printf '%s\\n' \"$*\" >> {ShellQuote.Quote(killLog)}; "
                + $"if [ \"$2\" = '{ownedPid}' ]; then : > {ShellQuote.Quote(killedFlag)}; fi; "
                + "return 0; }; sleep() { return 0; }; ";
            var script = AgentScripts.RemoveStaleRun(guestRoot, channelRoot, logs, RunA, fakeProc);

            // Act
            ShellResult result = RunShellCapture(psShim + killShim + script);

            // Assert
            Assert.True(result.ExitCode == 0, $"exit={result.ExitCode} stdout={result.StdOut} stderr={result.StdErr}");
            Assert.Contains("reaped=1 remaining=0", result.StdOut, StringComparison.Ordinal);
            Assert.True(File.Exists(killLog));
            var kills = File.ReadAllText(killLog);
            Assert.Contains($"-TERM {ownedPid}", kills, StringComparison.Ordinal);
            Assert.DoesNotContain(decoyPid, kills, StringComparison.Ordinal);
            Assert.False(Directory.Exists(Path.Combine(guestRoot, RunA)));
            Assert.False(Directory.Exists(Path.Combine(channelRoot, RunA)));
            Assert.False(Directory.Exists(Path.Combine(logs, $"oc-fleet-ui-tmp-{RunA}")));
            Assert.False(File.Exists(Path.Combine(logs, $"oc-fleet-ui-attest-{RunA}.log")));
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    // Test kind: contract test with a fake Linux proc tree and shimmed ps/kill; an environment
    // read error fails closed before any signal or path removal.
    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void RemoveStaleRunFailsClosedWhenLinuxEnvironmentReadFails()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        const string fakePid = "424246";
        var temp = Directory.CreateTempSubdirectory("oc-fleet-reap-linux-readfail-").FullName;
        try
        {
            var guestRoot = Path.Combine(temp, "guest");
            var channelRoot = Path.Combine(temp, "channel");
            var logs = Path.Combine(temp, "logs");
            CreateRunPaths(guestRoot, channelRoot, logs, RunA);
            var fakeProc = CreateFakeProcRoot(temp);
            var procDir = Path.Combine(fakeProc, fakePid);
            Directory.CreateDirectory(procDir);
            Directory.CreateDirectory(Path.Combine(procDir, "environ"));
            var killLog = Path.Combine(temp, "kill.log");
            var psShim = "ps() { "
                + "if [ \"$#\" -ge 5 ] && [ \"$3\" = \"ppid=\" ]; then command ps \"$@\"; return $?; fi; "
                + $"if [ \"$1\" = \"-ww\" ] && [ \"$2\" = \"-A\" ]; then printf '%s\\n' '{fakePid} node'; return 0; fi; "
                + "echo \"unexpected ps $*\" >&2; return 99; }; ";
            var killShim = $"kill() {{ printf '%s\\n' \"$*\" >> {ShellQuote.Quote(killLog)}; return 0; }}; sleep() {{ return 0; }}; ";
            var script = AgentScripts.RemoveStaleRun(guestRoot, channelRoot, logs, RunA, fakeProc);

            // Act
            ShellResult result = RunShellCapture(psShim + killShim + script);

            // Assert
            Assert.NotEqual(0, result.ExitCode);
            Assert.Contains("cannot list processes", result.StdErr, StringComparison.Ordinal);
            Assert.False(File.Exists(killLog));
            Assert.True(Directory.Exists(Path.Combine(guestRoot, RunA)));
            Assert.True(Directory.Exists(Path.Combine(channelRoot, RunA)));
            Assert.True(Directory.Exists(Path.Combine(logs, $"oc-fleet-ui-tmp-{RunA}")));
            Assert.True(File.Exists(Path.Combine(logs, $"oc-fleet-ui-attest-{RunA}.log")));
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    // Test kind: contract test with a fake Linux proc tree and shimmed ps; a listed process
    // whose proc entry is gone is treated as absent rather than as an unreadable environment.
    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void RemoveStaleRunIgnoresListedLinuxProcessWhoseProcEntryIsGone()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        const string fakePid = "424247";
        var temp = Directory.CreateTempSubdirectory("oc-fleet-reap-linux-gone-").FullName;
        try
        {
            var guestRoot = Path.Combine(temp, "guest");
            var channelRoot = Path.Combine(temp, "channel");
            var logs = Path.Combine(temp, "logs");
            CreateRunPaths(guestRoot, channelRoot, logs, RunA);
            var fakeProc = CreateFakeProcRoot(temp);
            var killLog = Path.Combine(temp, "kill.log");
            var psShim = "ps() { "
                + "if [ \"$#\" -ge 5 ] && [ \"$3\" = \"ppid=\" ]; then command ps \"$@\"; return $?; fi; "
                + $"if [ \"$1\" = \"-ww\" ] && [ \"$2\" = \"-A\" ]; then printf '%s\\n' '{fakePid} node'; return 0; fi; "
                + "echo \"unexpected ps $*\" >&2; return 99; }; ";
            var killShim = $"kill() {{ printf '%s\\n' \"$*\" >> {ShellQuote.Quote(killLog)}; return 0; }}; sleep() {{ return 0; }}; ";
            var script = AgentScripts.RemoveStaleRun(guestRoot, channelRoot, logs, RunA, fakeProc);

            // Act
            ShellResult result = RunShellCapture(psShim + killShim + script);

            // Assert
            Assert.Equal(0, result.ExitCode);
            Assert.Contains("reaped=0 remaining=0", result.StdOut, StringComparison.Ordinal);
            Assert.False(File.Exists(killLog));
            Assert.False(Directory.Exists(Path.Combine(guestRoot, RunA)));
            Assert.False(Directory.Exists(Path.Combine(channelRoot, RunA)));
            Assert.False(Directory.Exists(Path.Combine(logs, $"oc-fleet-ui-tmp-{RunA}")));
            Assert.False(File.Exists(Path.Combine(logs, $"oc-fleet-ui-attest-{RunA}.log")));
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    private static string CreateFakeProcRoot(string temp)
    {
        var procRoot = Path.Combine(temp, "proc");
        Directory.CreateDirectory(Path.Combine(procRoot, "self"));
        File.WriteAllText(Path.Combine(procRoot, "self", "environ"), string.Empty);
        return procRoot;
    }

    private static void CreateRunPaths(string guestRoot, string channelRoot, string logs, string runId)
    {
        Directory.CreateDirectory(Path.Combine(guestRoot, runId, "repo"));
        Directory.CreateDirectory(Path.Combine(channelRoot, runId));
        Directory.CreateDirectory(logs);
        Directory.CreateDirectory(Path.Combine(logs, $"oc-fleet-ui-tmp-{runId}"));
        File.WriteAllText(Path.Combine(logs, $"oc-fleet-ui-attest-{runId}.log"), runId);
    }

    private static Process StartNode(string? marker, params string[] arguments) =>
        StartNodeWithCode(marker, "setInterval(() => {}, 1000);", arguments);

    private static Process StartNodeWithEnvironment(
        IReadOnlyDictionary<string, string> environment,
        params string[] arguments)
    {
        var info = new ProcessStartInfo("node")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        info.ArgumentList.Add("-e");
        info.ArgumentList.Add("setInterval(() => {}, 1000);");
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        info.Environment.Remove("OC_FLEET_UI_ISOLATION_RUN");
        foreach (KeyValuePair<string, string> pair in environment)
        {
            info.Environment[pair.Key] = pair.Value;
        }

        return Process.Start(info) ?? throw new InvalidOperationException("the node process did not start");
    }

    private static Process StartNodeWithCode(string? marker, string code, params string[] arguments)
    {
        var info = new ProcessStartInfo("node")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        info.ArgumentList.Add("-e");
        info.ArgumentList.Add(code);
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        info.Environment.Remove("OC_FLEET_UI_ISOLATION_RUN");
        if (marker is not null)
        {
            info.Environment["OC_FLEET_UI_ISOLATION_RUN"] = marker;
        }

        return Process.Start(info) ?? throw new InvalidOperationException("the node process did not start");
    }

    private static async Task<string> ReadLineAsync(Process process)
    {
        string? line = await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15));
        return line ?? throw new InvalidOperationException("the node process produced no output");
    }

    private static bool IsProcessAlive(int pid)
    {
        try
        {
            using Process process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static async Task WaitUntilGoneAsync(int pid, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (!IsProcessAlive(pid))
            {
                return;
            }

            await Task.Delay(50);
        }
    }

    private static void KillIfAlive(Process? process)
    {
        if (process is null)
        {
            return;
        }

        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(5000);
            }
        }
        catch (InvalidOperationException exception)
        {
            _ = exception;
        }
        catch (System.ComponentModel.Win32Exception exception)
        {
            _ = exception;
        }
    }

    private static void KillIfAlive(int pid, DateTime startedAt)
    {
        try
        {
            using Process process = Process.GetProcessById(pid);
            if (!process.HasExited && Math.Abs((process.StartTime - startedAt).TotalSeconds) < 1)
            {
                process.Kill();
                process.WaitForExit(5000);
            }
        }
        catch (ArgumentException exception)
        {
            _ = exception;
        }
        catch (InvalidOperationException exception)
        {
            _ = exception;
        }
        catch (System.ComponentModel.Win32Exception exception)
        {
            _ = exception;
        }
    }

    private sealed record ShellResult(int ExitCode, string StdOut, string StdErr);

    private static int RunShell(string script) => RunShellCapture(script).ExitCode;

    private static ShellResult RunShellCapture(string script)
    {
        var info = new ProcessStartInfo("/bin/sh") { RedirectStandardOutput = true, RedirectStandardError = true };
        info.ArgumentList.Add("-c");
        info.ArgumentList.Add(script);
        using Process process = Process.Start(info)
            ?? throw new InvalidOperationException("the shell process did not start");
        Task<string> stdout = process.StandardOutput.ReadToEndAsync();
        Task<string> stderr = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        Task.WaitAll(stdout, stderr);
        return new ShellResult(process.ExitCode, stdout.Result, stderr.Result);
    }

    private static async Task<(ShellResult Result, string Line)> RunShellCaptureWhileReadingLineAsync(
        string script,
        Process lineSource)
    {
        var info = new ProcessStartInfo("/bin/sh") { RedirectStandardOutput = true, RedirectStandardError = true };
        info.ArgumentList.Add("-c");
        info.ArgumentList.Add(script);
        using Process process = Process.Start(info)
            ?? throw new InvalidOperationException("the shell process did not start");
        Task<string> stdout = process.StandardOutput.ReadToEndAsync();
        Task<string> stderr = process.StandardError.ReadToEndAsync();
        Task<string> line = ReadLineAsync(lineSource);
        await process.WaitForExitAsync();
        await Task.WhenAll(stdout, stderr);
        return (new ShellResult(process.ExitCode, stdout.Result, stderr.Result), await line);
    }
}
