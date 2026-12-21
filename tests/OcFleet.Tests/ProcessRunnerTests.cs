using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Text;
using OcFleet.Core;

namespace OcFleet.Tests;

public sealed class ProcessRunnerTests
{
    private static readonly string[] Arguments = ["a", "b"];
    private static readonly int[] SuccessWaitCalls = [5_000];
    private static readonly string[] Sample = ["a.cs"];
    private static readonly string[] ListPathsArguments = ["-C", "/repo", "ls-files", "-z"];
    private static readonly string[] ReadmeSample = ["README.md"];
    private static readonly bool[] SingleTrueResult = [true];

    [Fact]
    public void CombinedAppendsStdErrOnlyWhenPresent()
    {
        Assert.Equal("out", new ProcessResult(0, "out", string.Empty).Combined);
        Assert.Equal("out", new ProcessResult(0, "out", " \n").Combined);
        Assert.Equal("out\nerr", new ProcessResult(0, "out", "err").Combined);
    }

    [Fact]
    public void RunCapturesStreamsExitCodeAndStartInfo()
    {
        var session = new FakeProcessSession(Encoding.UTF8.GetBytes("hello"), "warning", exitCode: 3);
        var starter = new FakeProcessStarter(_ => session);
        var environment = new Dictionary<string, string?> { ["K"] = "V" };

        var result = ProcessRunner.Run("tool", ["a", "b"], "/work", 5_000, environment, 1_000, starter);

        Assert.Equal(3, result.ExitCode);
        Assert.Equal("hello", result.StdOut);
        Assert.Equal("warning", result.StdErr);
        Assert.False(result.TimedOut);
        var startInfo = Assert.Single(starter.StartInfos);
        Assert.Equal("tool", startInfo.FileName);
        Assert.Equal(Arguments, startInfo.ArgumentList);
        Assert.Equal("/work", startInfo.WorkingDirectory);
        Assert.Equal("V", startInfo.Environment["K"]);
        Assert.Equal(SuccessWaitCalls, session.WaitCalls);
        Assert.True(session.Disposed);
    }

    [Fact]
    public void RunCancelsProcessAfterTimeout()
    {
        var session = new FakeProcessSession(
            Encoding.UTF8.GetBytes("out"),
            "err",
            exitCode: 9,
            exitResults: [false, true]);
        var starter = new FakeProcessStarter(_ => session);

        var result = ProcessRunner.Run("tool", [], "/work", 250, null, 1_000, starter);

        Assert.True(result.TimedOut);
        Assert.Equal(-1, result.ExitCode);
        Assert.Equal("out", result.StdOut);
        Assert.Equal("err", result.StdErr);
        Assert.True(session.Killed);
        Assert.Equal(2, session.WaitCalls.Count);
        Assert.Equal(250, session.WaitCalls[0]);
        Assert.InRange(session.WaitCalls[1], 0, 250);
    }

    // Test kind: contract test for the process adapter's bounded cleanup when
    // the killed process never reports exit within the cleanup window.
    [Fact]
    public void RunTimeoutBoundsCleanupWhenTheProcessStillDoesNotReportExit()
    {
        // Arrange
        var session = new FakeProcessSession(
            Encoding.UTF8.GetBytes("partial"),
            "err",
            exitCode: 9,
            exitResults: [false, false]);
        var starter = new FakeProcessStarter(_ => session);

        // Act
        var result = ProcessRunner.Run("tool", [], "/work", 250, null, 1_000, starter);

        // Assert
        Assert.True(result.TimedOut);
        Assert.Equal(-1, result.ExitCode);
        Assert.Equal("partial", result.StdOut);
        Assert.Equal("err", result.StdErr);
        Assert.True(session.Killed);
        Assert.Equal(2, session.WaitCalls.Count);
        Assert.Equal(250, session.WaitCalls[0]);
        Assert.InRange(session.WaitCalls[1], 0, 250);
    }

    // Test kind: contract test for the process adapter's bounded cleanup when
    // tree termination stalls. The timeout result must return within the
    // cleanup plus drain bound, preserve partial output, and defer disposing
    // the owned process session until the stalled termination finishes.
    [Fact]
    public void RunTimeoutBoundsStalledTreeTerminationAndPreservesPartialOutput()
    {
        // Arrange
        using var killEntered = new ManualResetEventSlim();
        using var killRelease = new ManualResetEventSlim();
        using var disposed = new ManualResetEventSlim();
        var stdout = new StallingStream("partial");
        var stderr = new StallingStream("stalled-error");
        var session = new FakeProcessSession(stdout, stderr, exitCode: 0, exitResults: [false])
        {
            KillEntered = killEntered,
            KillRelease = killRelease,
            DisposedSignal = disposed,
        };
        var starter = new FakeProcessStarter(_ => session);

        // Act
        var stopwatch = Stopwatch.StartNew();
        var result = ProcessRunner.Run("tool", [], "/work", 250, null, 1_000, starter);
        stopwatch.Stop();
        var disposedBeforeRelease = session.Disposed;
        killRelease.Set();
        var terminationDisposed = disposed.Wait(TimeSpan.FromSeconds(5));

        // Assert
        Assert.True(result.TimedOut);
        Assert.Equal(-1, result.ExitCode);
        Assert.Equal("partial", result.StdOut);
        Assert.Equal("stalled-error", result.StdErr);
        Assert.True(result.OutputIncomplete);
        Assert.True(result.OutputCaptureStopped);
        Assert.True(killEntered.IsSet);
        Assert.True(session.Killed);
        Assert.Equal([250], session.WaitCalls);
        Assert.False(disposedBeforeRelease);
        Assert.True(terminationDisposed, "stalled termination completion was not disposed");
        Assert.True(
            stopwatch.Elapsed < TimeSpan.FromSeconds(2),
            $"stalled termination exceeded its bound: {stopwatch.Elapsed}");
    }

    // Test kind: contract test for the process adapter preserving the timeout
    // and partial output when tree termination itself fails.
    [Fact]
    public void RunTimeoutPreservesPartialOutputWhenTreeTerminationFails()
    {
        // Arrange
        var session = new FakeProcessSession(
            Encoding.UTF8.GetBytes("partial"),
            "err",
            exitCode: 0,
            exitResults: [false])
        {
            KillFailure = new IOException("tree termination denied"),
        };
        var starter = new FakeProcessStarter(_ => session);

        // Act
        var result = ProcessRunner.Run("tool", [], "/work", 250, null, 1_000, starter);

        // Assert
        Assert.True(result.TimedOut);
        Assert.Equal(-1, result.ExitCode);
        Assert.Equal("partial", result.StdOut);
        Assert.Equal("err", result.StdErr);
        Assert.False(result.OutputIncomplete);
        Assert.True(result.OutputCaptureStopped);
        Assert.True(session.Killed);
        Assert.Equal(2, session.WaitCalls.Count);
        Assert.Equal(250, session.WaitCalls[0]);
        Assert.InRange(session.WaitCalls[1], 0, 250);
        Assert.True(session.Disposed);
    }

    // Test kind: contract test for the process adapter confirming that both
    // owned captures stopped within the drain bound. An uncooperative reader
    // that ignores cancellation leaves the result marked incomplete and not
    // stopped, while preserving the partial output already captured.
    [Fact]
    public async Task RunReportsUnconfirmedCaptureShutdownWhenAReaderCannotBeCancelled()
    {
        // Arrange
        using var reading = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var completed = new ManualResetEventSlim();
        var stdout = new UncancellableStream("partial", reading, release, completed);
        var stderr = new MemoryStream(Encoding.UTF8.GetBytes("err"));
        var session = new FakeProcessSession(stdout, stderr, exitCode: 0, exitResults: [true]);
        var starter = new FakeProcessStarter(_ => session);
        var stopwatch = Stopwatch.StartNew();
        var runTask = Task.Run(
            () => ProcessRunner.Run("tool", [], "/work", 1_000, null, 1_000, starter));
        var readingStarted = reading.Wait(TimeSpan.FromSeconds(5));

        // Act
        var result = await runTask.WaitAsync(TimeSpan.FromSeconds(5));
        stopwatch.Stop();
        release.Set();
        var readCompleted = completed.Wait(TimeSpan.FromSeconds(5));

        // Assert
        Assert.True(readingStarted, "stalled reader did not start");
        Assert.True(readCompleted, "uncooperative reader did not finish after release");
        Assert.Equal("partial", result.StdOut);
        Assert.Equal("err", result.StdErr);
        Assert.Equal(-1, result.ExitCode);
        Assert.False(result.TimedOut);
        Assert.True(result.OutputIncomplete);
        Assert.False(result.OutputCaptureStopped);
        Assert.True(stdout.Disposed);
        Assert.True(
            stopwatch.Elapsed < TimeSpan.FromSeconds(3),
            $"capture shutdown exceeded its bound: {stopwatch.Elapsed}");
    }

    // Test kind: contract test for the process adapter's bounded pipe drain.
    // Incomplete capture is fail-closed for shared callers, preserves partial
    // output, and terminates both readers even when EOF never arrives.
    [Fact]
    public void RunBoundsPipeDrainAndReturnsPartialOutput()
    {
        // Arrange
        var stdout = new StallingStream("partial");
        var stderr = new StallingStream("stalled-error");
        var session = new FakeProcessSession(stdout, stderr, exitCode: 0, exitResults: [true]);
        var starter = new FakeProcessStarter(_ => session);

        // Act
        var stopwatch = Stopwatch.StartNew();
        var result = ProcessRunner.Run("tool", [], "/work", 1_000, null, 1_000, starter);
        stopwatch.Stop();

        // Assert
        Assert.Equal("partial", result.StdOut);
        Assert.Equal("stalled-error", result.StdErr);
        Assert.Equal(-1, result.ExitCode);
        Assert.False(result.TimedOut);
        Assert.True(result.OutputIncomplete);
        Assert.True(stdout.Disposed);
        Assert.True(stderr.Disposed);
        Assert.Equal(0, stdout.ActiveReads);
        Assert.Equal(0, stderr.ActiveReads);
        Assert.Equal(stdout.Reads, stdout.CompletedReads);
        Assert.Equal(stderr.Reads, stderr.CompletedReads);
        Assert.True(result.OutputCaptureStopped);
        Assert.True(
            stopwatch.Elapsed < TimeSpan.FromSeconds(2),
            $"drain exceeded its bound: {stopwatch.Elapsed}");
    }

    // Test kind: contract test for the process adapter's cancellation-aware
    // pipe reads against a real OS pipe whose writer remains open. Disposing
    // the reader alone does not complete a pending read on every platform, so
    // both reader tasks must observe cancellation and terminate within the
    // drain bound.
    [Fact]
    public async Task RunCancelsRealPipeReadersWhileTheWriterStaysOpen()
    {
        // Arrange
        using var stdoutServer = new AnonymousPipeServerStream(
            PipeDirection.In,
            HandleInheritability.None);
        using var stdoutClient = new AnonymousPipeClientStream(
            PipeDirection.Out,
            stdoutServer.GetClientHandleAsString());
        using var stderrServer = new AnonymousPipeServerStream(
            PipeDirection.In,
            HandleInheritability.None);
        using var stderrClient = new AnonymousPipeClientStream(
            PipeDirection.Out,
            stderrServer.GetClientHandleAsString());
        var stdoutBytes = Encoding.UTF8.GetBytes("partial");
        await stdoutClient.WriteAsync(stdoutBytes);
        await stdoutClient.FlushAsync();
        await stderrClient.WriteAsync(Encoding.UTF8.GetBytes("stalled-error"));
        await stderrClient.FlushAsync();
        var stdout = new TrackingPipeStream(stdoutServer);
        var stderr = new TrackingPipeStream(stderrServer);
        var session = new FakeProcessSession(stdout, stderr, exitCode: 0, exitResults: [true]);
        var starter = new FakeProcessStarter(_ => session);

        // Act
        var stopwatch = Stopwatch.StartNew();
        var result = ProcessRunner.Run("tool", [], "/work", 1_000, null, 1_000, starter);
        stopwatch.Stop();

        // Assert
        Assert.Equal("partial", result.StdOut);
        Assert.Equal("stalled-error", result.StdErr);
        Assert.Equal(-1, result.ExitCode);
        Assert.False(result.TimedOut);
        Assert.True(result.OutputIncomplete);
        Assert.Equal(0, stdout.ActiveReads);
        Assert.Equal(0, stderr.ActiveReads);
        Assert.Equal(stdout.Reads, stdout.CompletedReads);
        Assert.Equal(stderr.Reads, stderr.CompletedReads);
        Assert.True(result.OutputCaptureStopped);
        Assert.True(
            stopwatch.Elapsed < TimeSpan.FromSeconds(2),
            $"drain exceeded its bound: {stopwatch.Elapsed}");
    }

    // Test kind: contract test for the process adapter preserving partial
    // output while reporting incomplete capture when a pipe read fails.
    [Fact]
    public void RunReturnsIncompleteOutputWhenAPipeReadFails()
    {
        // Arrange
        var stream = new FailingReadStream("partial");
        var session = new FakeProcessSession(stream, exitResults: [true]);
        var starter = new FakeProcessStarter(_ => session);

        // Act
        var result = ProcessRunner.Run("tool", [], "/work", 1_000, null, 1_000, starter);

        // Assert
        Assert.Equal("partial", result.StdOut);
        Assert.Equal(-1, result.ExitCode);
        Assert.False(result.TimedOut);
        Assert.True(result.OutputIncomplete);
    }

    [Fact]
    public void RunIgnoresKillFailureAfterExit()
    {
        var session = new FakeProcessSession([], exitResults: [false]) { KillThrows = true };
        var starter = new FakeProcessStarter(_ => session);

        var result = ProcessRunner.Run("tool", [], "/work", 250, null, 1_000, starter);

        Assert.True(result.TimedOut);
        Assert.True(session.Killed);
    }

    [Fact]
    public void RunReportsStartFailureAsFleetException()
    {
        var session = new FakeProcessSession([]) { StartResult = false };

        var exception = Assert.Throws<FleetException>(
            () => ProcessRunner.Run("missing-tool", [], "/work", 1_000, null, 1_000, new FakeProcessStarter(_ => session)));

        Assert.Equal("process_failed", exception.Code);
        Assert.Contains("cannot start missing-tool", exception.Message, StringComparison.Ordinal);
        Assert.True(session.Disposed);
    }

    [Fact]
    public void RunWrapsStartExceptions()
    {
        var session = new FakeProcessSession([]) { StartThrows = true };

        var exception = Assert.Throws<FleetException>(
            () => ProcessRunner.Run("broken", [], "/work", 1_000, null, 1_000, new FakeProcessStarter(_ => session)));

        Assert.Equal("process_failed", exception.Code);
        Assert.Contains("cannot run broken: boom", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RunTruncatesOutputBeyondLimit()
    {
        var stdout = Encoding.UTF8.GetBytes(new string('a', 20_000));
        var starter = new FakeProcessStarter(_ => new FakeProcessSession(stdout));

        var result = ProcessRunner.Run("tool", [], "/work", 1_000, null, 4, starter);

        Assert.Equal("aaaa\n… output truncated", result.StdOut);
    }

    [Theory]
    [InlineData(false, "/bin/sh", "-c")]
    [InlineData(true, "cmd.exe", "/c")]
    public void RunShellSelectsThePlatformShell(bool windows, string fileName, string flag)
    {
        var session = new FakeProcessSession(Encoding.UTF8.GetBytes("ok"));
        var starter = new FakeProcessStarter(_ => session);

        var result = ProcessRunner.RunShell("echo ok", "/work", 1_000, null, windows, starter);

        Assert.Equal("ok", result.StdOut);
        var startInfo = Assert.Single(starter.StartInfos);
        Assert.Equal(fileName, startInfo.FileName);
        Assert.Equal(new[] { flag, "echo ok" }, startInfo.ArgumentList);
        Assert.Equal("/work", startInfo.WorkingDirectory);
    }

    [Fact]
    public void RunShellExecutesARealCommand()
    {
        var result = ProcessRunner.RunShell("exit 0", Path.GetTempPath());

        Assert.Equal(0, result.ExitCode);
        Assert.False(result.TimedOut);
    }

    [Fact]
    public void SystemProcessRunnerForwardsShellCommandsAtTheRealBoundary()
    {
        // Contract test: the adapter's only behavior is delegation to the real
        // shell runner, which is a true external boundary.
        var runner = new SystemProcessRunner();

        var result = runner.RunShell("exit 0", Path.GetTempPath());

        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public void WhichRejectsBlankCommands()
    {
        Assert.Null(ProcessRunner.Which(string.Empty));
        Assert.Null(ProcessRunner.Which(" "));
    }

    [Fact]
    public void WhichFindsRootedAndPathCommands()
    {
        var directory = CreateTempDirectory();
        try
        {
            var tool = Path.Combine(directory, "tool");
            File.WriteAllText(tool, string.Empty);

            Assert.Equal(tool, ProcessRunner.Which(tool));
            Assert.Null(ProcessRunner.Which(Path.Combine(directory, "missing")));

            var path = string.Join(Path.PathSeparator, new[] { Path.Combine(directory, "missing"), directory });
            Assert.Equal(tool, ProcessRunner.Which("tool", path, File.Exists));
            Assert.Null(ProcessRunner.Which("missing", path, File.Exists));
            Assert.Null(ProcessRunner.Which("tool", null, File.Exists));
            Assert.Null(ProcessRunner.Which("tool", string.Empty, File.Exists));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void ListPathsParsesDelimitedPathsAndSamplesWithinLimit()
    {
        var session = new FakeProcessSession(Encoding.UTF8.GetBytes("a.cs\0b.cs\0"));
        var starter = new FakeProcessStarter(_ => session);

        var listing = GitRunner.ListPaths("/repo", 1, 1_000, starter);

        Assert.Equal(2, listing.Count);
        Assert.Equal(Sample, listing.Sample);
        var startInfo = Assert.Single(starter.StartInfos);
        Assert.Equal("git", startInfo.FileName);
        Assert.Equal(ListPathsArguments, startInfo.ArgumentList);
        Assert.Equal("/repo", startInfo.WorkingDirectory);
    }

    [Fact]
    public void ListPathsHandlesBufferedOverflowAndTrailingPath()
    {
        var bytes = new List<byte>();
        bytes.AddRange(Encoding.UTF8.GetBytes(new string('x', 200_000)));
        bytes.Add(0);
        bytes.AddRange(Encoding.UTF8.GetBytes("tail"));
        var session = new FakeProcessSession(bytes.ToArray());
        var starter = new FakeProcessStarter(_ => session);

        var listing = GitRunner.ListPaths("/repo", 0, 1_000, starter);

        Assert.Equal(2, listing.Count);
        Assert.Empty(listing.Sample);
    }

    [Fact]
    public void ListPathsHandlesEmptyOutput()
    {
        var listing = GitRunner.ListPaths("/repo", 2, 1_000, new FakeProcessStarter(_ => new FakeProcessSession([])));

        Assert.Equal(0, listing.Count);
        Assert.Empty(listing.Sample);
    }

    [Fact]
    public void ListPathsReportsGitFailure()
    {
        var session = new FakeProcessSession([], "fatal: boom", exitCode: 2);

        var exception = Assert.Throws<FleetException>(
            () => GitRunner.ListPaths("/repo", 0, 1_000, new FakeProcessStarter(_ => session)));

        Assert.Equal("git_failed", exception.Code);
        Assert.Contains("fatal: boom", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ListPathsReportsStartFailure()
    {
        var session = new FakeProcessSession([]) { StartResult = false };

        var exception = Assert.Throws<FleetException>(
            () => GitRunner.ListPaths("/repo", 0, 1_000, new FakeProcessStarter(_ => session)));

        Assert.Equal("process_failed", exception.Code);
        Assert.Contains("cannot start git ls-files", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ListPathsReportsTimeout()
    {
        var session = new FakeProcessSession([], exitResults: [false]);

        var exception = Assert.Throws<FleetException>(
            () => GitRunner.ListPaths("/repo", 0, 1_000, new FakeProcessStarter(_ => session)));

        Assert.Equal("process_failed", exception.Code);
        Assert.Contains("timed out", exception.Message, StringComparison.Ordinal);
        Assert.True(session.Killed);
    }

    [Fact]
    public void ListPathsIgnoresKillFailureAfterExit()
    {
        var session = new FakeProcessSession([], exitResults: [false]) { KillThrows = true };

        var exception = Assert.Throws<FleetException>(
            () => GitRunner.ListPaths("/repo", 0, 1_000, new FakeProcessStarter(_ => session)));

        Assert.Equal("process_failed", exception.Code);
        Assert.True(session.Killed);
    }

    [Fact]
    public void GitResultExposesStatusAndFailureDetails()
    {
        var success = new GitResult(0, "out", " ");
        Assert.True(success.Ok);
        Assert.Equal("out", success.Detail);

        var failure = new GitResult(1, "out", "err");
        Assert.False(failure.Ok);
        Assert.Equal("err", failure.Detail);

        GitRunner.EnsureSuccess(success, "merge");
        var exception = Assert.Throws<FleetException>(() => GitRunner.EnsureSuccess(failure, "merge"));
        Assert.Equal("git_failed", exception.Code);
    }

    [Fact]
    public void GitHelpersUseTheRealGitBoundary()
    {
        using var repository = new TempGitRepo();

        Assert.NotNull(GitRunner.Out(repository.Root, "fallback", "rev-parse", "HEAD"));
        Assert.Equal("fallback", GitRunner.Out(repository.Root, "fallback", "rev-parse", "--verify", "missing-ref"));
        var exception = Assert.Throws<FleetException>(
            () => GitRunner.Ensure(repository.Root, "rev-parse", "--verify", "missing-ref"));
        Assert.Equal("git_failed", exception.Code);
        Assert.True(GitRunner.IsInsideWorkTree(repository.Root));
        Assert.False(GitRunner.BranchExists(repository.Root, "missing-branch"));
        Assert.False(GitRunner.RefExists(repository.Root, "refs/heads/missing"));

        var listing = GitRunner.ListPaths(repository.Root, 1);
        Assert.Equal(1, listing.Count);
        Assert.Equal(ReadmeSample, listing.Sample);
    }

    [Fact]
    public async Task SystemProcessStarterRunsWithEnvironment()
    {
        var directory = CreateTempDirectory();
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sh",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = directory,
                CreateNoWindow = true,
            };
            if (OperatingSystem.IsWindows())
            {
                startInfo.ArgumentList.Add("/c");
                startInfo.ArgumentList.Add("echo %OCFLEET_TEST_VALUE%");
            }
            else
            {
                startInfo.ArgumentList.Add("-c");
                startInfo.ArgumentList.Add("printf '%s' \"$OCFLEET_TEST_VALUE\"");
            }

            startInfo.Environment["OCFLEET_TEST_VALUE"] = "expected";
            using var session = new SystemProcessStarter().Create(startInfo);

            Assert.True(session.Start());
            var stdout = await session.Output.ReadToEndAsync();
            var stderr = await session.Error.ReadToEndAsync();
            Assert.True(session.WaitForExit(10_000));
            Assert.Equal(0, session.ExitCode);
            Assert.Equal("expected", stdout.Trim());
            Assert.Equal(string.Empty, stderr);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void SystemProcessSessionKillRequiresAStartedProcess()
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "ocfleet-never-started",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetTempPath(),
            CreateNoWindow = true,
        };
        using var session = new SystemProcessStarter().Create(startInfo);

        Assert.Throws<InvalidOperationException>(session.Kill);
    }

    // Test kind: contract test for the system process starter at the real
    // operating-system pipe boundary. The spawned shell exits while its
    // background descendant keeps the inherited stdout and stderr writers
    // open, so the drain must cancel both polls within its bound instead of
    // blocking until the descendant exits.
    [Fact]
    public void SystemProcessStarterCancelsPipeReadersWhenADescendantKeepsThemOpen()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        var starter = new SystemProcessStarter();
        var stopwatch = Stopwatch.StartNew();
        int backgroundProcessId = 0;

        try
        {
            // Act
            var result = ProcessRunner.Run(
                "/bin/sh",
                ["-c", "sleep 30 & echo $!; exit 0"],
                Path.GetTempPath(),
                5_000,
                null,
                1_000,
                starter);
            stopwatch.Stop();
            var output = result.StdOut.Trim();
            backgroundProcessId = int.TryParse(output, out var parsed) ? parsed : 0;

            // Assert
            Assert.False(result.TimedOut);
            Assert.Equal(-1, result.ExitCode);
            Assert.True(result.OutputIncomplete);
            Assert.True(result.OutputCaptureStopped);
            Assert.Matches("^[0-9]+$", output);
            Assert.True(
                stopwatch.Elapsed < TimeSpan.FromSeconds(2),
                $"inherited pipe writers held the drain past its bound: {stopwatch.Elapsed}");
        }
        finally
        {
            KillProcessIfRunning(backgroundProcessId);
        }
    }

    // Test kind: state-based unit test of the Windows process-session reader
    // selection using a real process at the OS boundary.
    [Fact]
    public void SystemProcessSessionUsesBlockingReadersWhenWindowsIsSelected()
    {
        // Arrange
        var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sh",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            },
        };
        process.StartInfo.ArgumentList.Add(OperatingSystem.IsWindows() ? "/c" : "-c");
        process.StartInfo.ArgumentList.Add(OperatingSystem.IsWindows() ? "echo windows-reader" : "printf windows-reader");
        Assert.True(process.Start());
        using var session = new SystemProcessSession(process, windows: true);

        // Act
        var output = session.Output.ReadToEnd();

        // Assert
        Assert.True(session.WaitForExit(10_000));
        Assert.Equal("windows-reader", output.Trim());
    }

    // Test kind: contract test for the system process session at the real
    // process boundary. Access to Process.StandardOutput/StandardError transfers
    // ownership of the original readers to the session, so disposing the session
    // must explicitly dispose both originals rather than leaving their pipe
    // descriptors open.
    [Fact]
    public void SystemProcessSessionDisposesOwnedStdoutAndStderrReaders()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "/bin/sh",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            },
        };
        process.StartInfo.ArgumentList.Add("-c");
        process.StartInfo.ArgumentList.Add("printf out; printf err >&2");
        Assert.True(process.Start());
        var session = new SystemProcessSession(process, windows: false);
        try
        {
            _ = session.Output.ReadToEnd();
            _ = session.Error.ReadToEnd();
            Assert.True(session.WaitForExit(10_000));
            var originalOutput = process.StandardOutput;
            var originalError = process.StandardError;

            // Act
            session.Dispose();

            // Assert
            Assert.Throws<ObjectDisposedException>(() => originalOutput.Read());
            Assert.Throws<ObjectDisposedException>(() => originalError.Read());
        }
        finally
        {
            session.Dispose();
        }
    }

    // Test kind: contract test for the system process starter at the real
    // process boundary. A producer that keeps stdout continuously readable must
    // not starve the exit timeout or the independent stderr capture.
    [Fact]
    public async Task ProcessRunnerTimesOutWhileStdoutStaysContinuouslyReadable()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        var directory = CreateTempDirectory();
        var pidFile = Path.Combine(directory, "producer.pid");
        var command =
            $"echo $$ > '{pidFile}'; printf 'stderr-ready' >&2; exec dd if=/dev/zero bs=1048576 2>/dev/null";
        var stopwatch = new Stopwatch();
        var produced = 0;
        var run = Task.Run(() =>
        {
            stopwatch.Start();
            return ProcessRunner.Run(
                "/bin/sh",
                ["-c", command],
                directory,
                500,
                null,
                200_000,
                new DelayedStartProcessStarter(new SystemProcessStarter(), TimeSpan.FromMilliseconds(1_500)));
        });

        try
        {
            await WaitForNonEmptyFileAsync(pidFile, TimeSpan.FromSeconds(5));
            produced = int.Parse(File.ReadAllText(pidFile).Trim(), CultureInfo.InvariantCulture);

            // Act
            var result = await run.WaitAsync(TimeSpan.FromSeconds(5));
            stopwatch.Stop();

            // Assert
            Assert.True(result.TimedOut);
            Assert.Equal(-1, result.ExitCode);
            Assert.NotEmpty(result.StdOut);
            Assert.Contains("stderr-ready", result.StdErr, StringComparison.Ordinal);
            Assert.True(
                stopwatch.Elapsed < TimeSpan.FromSeconds(4),
                $"continuously readable stdout delayed the timeout: {stopwatch.Elapsed}");
        }
        finally
        {
            KillProcessIfRunning(produced);
            if (!run.IsCompleted)
            {
                try
                {
                    await run.WaitAsync(TimeSpan.FromSeconds(5));
                }
                catch (TimeoutException)
                {
                    // The test already failed; avoid masking the assertion.
                }
            }

            Directory.Delete(directory, recursive: true);
        }
    }

    // Test kind: contract test for the process-runner capture lifecycle at
    // the injected process boundary. A stdout reader that always completes
    // reads synchronously must not delay stderr capture or WaitForExit.
    [Fact]
    public async Task ProcessRunnerStartsBothCapturesWhenStdoutIsContinuouslyReadable()
    {
        // Arrange
        var stdout = new EndlessSynchronousStream("abcdefghijklmnopqrstuvwxyz0123456789");
        var session = new FakeProcessSession(
            stdout,
            new MemoryStream(Encoding.UTF8.GetBytes("stderr-ready")),
            exitResults: [false]);
        var starter = new FakeProcessStarter(_ => session);
        var run = Task.Run(() =>
            ProcessRunner.Run(
                "fake-producer",
                [],
                Path.GetTempPath(),
                500,
                null,
                200_000,
                starter));

        try
        {
            // Act
            var result = await run.WaitAsync(TimeSpan.FromSeconds(3));

            // Assert
            Assert.True(result.TimedOut);
            Assert.Equal(-1, result.ExitCode);
            Assert.NotEmpty(result.StdOut);
            Assert.Contains("stderr-ready", result.StdErr, StringComparison.Ordinal);
            Assert.NotEmpty(session.WaitCalls);
            Assert.Equal(500, session.WaitCalls[0]);
        }
        finally
        {
            stdout.Stop();
            if (!run.IsCompleted)
            {
                await run.WaitAsync(TimeSpan.FromSeconds(3));
            }
        }
    }

    // Test kind: state-based unit test of the process-session reader cache.
    [Fact]
    public void SystemProcessSessionCachesThePipeReaders()
    {
        // Arrange
        var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sh",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            },
        };
        process.StartInfo.ArgumentList.Add(OperatingSystem.IsWindows() ? "/c" : "-c");
        process.StartInfo.ArgumentList.Add(OperatingSystem.IsWindows() ? "exit 0" : "exit 0");
        Assert.True(process.Start());
        using var session = new SystemProcessSession(process, windows: true);

        // Act
        var readers = (
            Output: session.Output,
            RepeatedOutput: session.Output,
            Error: session.Error,
            RepeatedError: session.Error);

        // Assert
        Assert.Same(readers.Output, readers.RepeatedOutput);
        Assert.Same(readers.Error, readers.RepeatedError);
    }

    [Fact]
    public async Task UnixPipeReadStreamReadsAvailableBytesAsync()
    {
        // Arrange
        var system = new FakePipeSystem()
            .AddPoll(1, 0)
            .AddRead(3, 0, "abc");
        using var stream = CreateUnixPipeReadStream(system);
        var buffer = new byte[8];

        // Act
        var read = await stream.ReadAsync(buffer);

        // Assert
        Assert.Equal(3, read);
        Assert.Equal("abc", Encoding.UTF8.GetString(buffer, 0, read));
        Assert.Equal(17, system.LastDescriptor);
    }

    [Fact]
    public void UnixPipeReadStreamReadsAvailableBytesSynchronously()
    {
        // Arrange
        var system = new FakePipeSystem()
            .AddPoll(1, 0)
            .AddRead(2, 0, "ok");
        using var stream = CreateUnixPipeReadStream(system);
        var buffer = new byte[4];

        // Act
        var read = stream.Read(buffer, 0, buffer.Length);

        // Assert
        Assert.Equal(2, read);
        Assert.Equal("ok", Encoding.UTF8.GetString(buffer, 0, read));
    }

    [Fact]
    public async Task UnixPipeReadStreamWaitsForReadyData()
    {
        // Arrange
        var system = new FakePipeSystem()
            .AddPoll(0, 0)
            .AddPoll(1, 0)
            .AddRead(1, 0, "x");
        using var stream = CreateUnixPipeReadStream(system);
        var buffer = new byte[4];

        // Act
        var read = await stream.ReadAsync(buffer);

        // Assert
        Assert.Equal(1, read);
        Assert.Equal("x", Encoding.UTF8.GetString(buffer, 0, read));
        Assert.Equal(2, system.PollCalls);
        Assert.Equal(1, system.ReadCalls);
    }

    // Test kind: state-based unit test of the Unix pipe reader's synchronous
    // poll wait. Capture workers must be able to read and cancel without
    // depending on thread-pool continuations that a saturated caller pool can
    // delay past the drain bound.
    [Fact]
    public async Task UnixPipeReadStreamPollsSynchronouslyUntilDataIsReady()
    {
        // Arrange
        var system = new FakePipeSystem()
            .AddPoll(0, 0)
            .AddPoll(1, 0)
            .AddRead(2, 0, "ok");
        using var stream = CreateUnixPipeReadStream(system);
        var buffer = new byte[4];

        // Act
        var read = stream.ReadAsync(buffer);

        // Assert
        Assert.True(read.IsCompletedSuccessfully);
        var count = await read;
        Assert.Equal(2, count);
        Assert.Equal("ok", Encoding.UTF8.GetString(buffer, 0, count));
        Assert.Equal(2, system.PollCalls);
    }

    [Fact]
    public async Task UnixPipeReadStreamRetriesInterruptedPollAndRead()
    {
        // Arrange
        var system = new FakePipeSystem()
            .AddPoll(-1, 4)
            .AddPoll(1, 0)
            .AddPoll(1, 0)
            .AddRead(-1, 4, string.Empty)
            .AddRead(2, 0, "ok");
        using var stream = CreateUnixPipeReadStream(system);
        var buffer = new byte[4];

        // Act
        var read = await stream.ReadAsync(buffer);

        // Assert
        Assert.Equal(2, read);
        Assert.Equal("ok", Encoding.UTF8.GetString(buffer, 0, read));
        Assert.Equal(3, system.PollCalls);
        Assert.Equal(2, system.ReadCalls);
    }

    [Fact]
    public async Task UnixPipeReadStreamThrowsWhenPollFails()
    {
        // Arrange
        var system = new FakePipeSystem().AddPoll(-1, 5);
        using var stream = CreateUnixPipeReadStream(system);
        var buffer = new byte[4];

        // Act
        var exception = await Assert.ThrowsAsync<IOException>(() => stream.ReadAsync(buffer).AsTask());

        // Assert
        Assert.Contains("process pipe poll failed (errno 5)", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnixPipeReadStreamThrowsWhenReadFails()
    {
        // Arrange
        var system = new FakePipeSystem()
            .AddPoll(1, 0)
            .AddRead(-1, 5, string.Empty);
        using var stream = CreateUnixPipeReadStream(system);
        var buffer = new byte[4];

        // Act
        var exception = await Assert.ThrowsAsync<IOException>(() => stream.ReadAsync(buffer).AsTask());

        // Assert
        Assert.Contains("process pipe read failed (errno 5)", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnixPipeReadStreamReturnsEndOfFile()
    {
        // Arrange
        var system = new FakePipeSystem()
            .AddPoll(1, 0)
            .AddRead(0, 0, string.Empty);
        using var stream = CreateUnixPipeReadStream(system);
        var buffer = new byte[4];

        // Act
        var read = await stream.ReadAsync(buffer);

        // Assert
        Assert.Equal(0, read);
    }

    [Fact]
    public async Task UnixPipeReadStreamReturnsZeroForAnEmptyBuffer()
    {
        // Arrange
        var system = new FakePipeSystem();
        using var stream = CreateUnixPipeReadStream(system);

        // Act
        var read = await stream.ReadAsync(Memory<byte>.Empty);

        // Assert
        Assert.Equal(0, read);
        Assert.Equal(0, system.PollCalls);
    }

    // Test kind: state-based unit test of the Unix pipe reader's native read
    // bound. Passing the rented array's length instead of the caller's requested
    // capped count silently drops bytes the next read can never retrieve.
    [Fact]
    public async Task UnixPipeReadStreamCapsNativeReadsToRequestedOddSizedBufferAndPreservesRemainingBytes()
    {
        // Arrange
        var system = new ChunkedPipeSystem("abcdefghijklmnopqrstuvwxyz0123456789ABCD");
        using var stream = CreateUnixPipeReadStream(system);

        // Act
        var result = await ReadChunksAsync(stream, chunkSize: 17, reads: 3);

        // Assert
        Assert.Equal([17, 17, 6], result.Counts);
        Assert.Equal("abcdefghijklmnopqrstuvwxyz0123456789ABCD", result.Text);
        Assert.Equal([17, 17, 17], system.RequestedCounts);
    }

    // Test kind: state-based unit test of original-reader ownership while a
    // native read is in flight. Disposing the wrapper and the session lease must
    // keep the original reader open until the active read releases it.
    [Fact]
    public async Task UnixPipeReadStreamKeepsOriginalReaderOpenDuringInFlightNativeRead()
    {
        // Arrange
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pipe = new BlockingReadPipeSystem(entered, release);
        var rawStream = new StallingStream(string.Empty);
        var rawReader = new StreamReader(rawStream);
        var lease = new PipeReaderLease(rawReader);
        var stream = new UnixPipeReadStream(17, pipe, lease);
        var buffer = new byte[3];
        var reading = Task.Run(async () => await stream.ReadAsync(buffer).ConfigureAwait(false));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        try
        {
            // Act
            stream.Dispose();
            lease.Dispose();

            // Assert
            Assert.False(rawStream.Disposed);
        }
        finally
        {
            release.TrySetResult();
            _ = await reading.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    // Test kind: state-based unit test of original-reader release after an
    // in-flight native read completes following disposal.
    [Fact]
    public async Task UnixPipeReadStreamReleasesOriginalReaderWhenDisposedInFlightReadCompletes()
    {
        // Arrange
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pipe = new BlockingReadPipeSystem(entered, release);
        var rawStream = new StallingStream(string.Empty);
        var rawReader = new StreamReader(rawStream);
        var lease = new PipeReaderLease(rawReader);
        var stream = new UnixPipeReadStream(17, pipe, lease);
        var buffer = new byte[3];
        var reading = Task.Run(async () => await stream.ReadAsync(buffer).ConfigureAwait(false));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        stream.Dispose();
        lease.Dispose();

        // Act
        release.SetResult();
        var count = await reading.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal(3, count);
        Assert.Equal("abc", Encoding.UTF8.GetString(buffer, 0, count));
        Assert.True(rawStream.Disposed);
    }

    // Test kind: state-based unit test of repeated disposal of the Unix pipe
    // reader wrapper and its lease reference.
    [Fact]
    public void UnixPipeReadStreamDisposesItsLeaseReferenceOnce()
    {
        // Arrange
        var system = new FakePipeSystem();
        var rawStream = new StallingStream(string.Empty);
        var rawReader = new StreamReader(rawStream);
        var lease = new PipeReaderLease(rawReader);
        var stream = new UnixPipeReadStream(17, system, lease);

        // Act
        stream.Dispose();
        stream.Dispose();
        lease.Dispose();

        // Assert
        Assert.True(rawStream.Disposed);
    }

    [Fact]
    public async Task UnixPipeReadStreamCancelsAWaitingRead()
    {
        // Arrange
        using var polled = new ManualResetEventSlim();
        var system = new FakePipeSystem { Polled = polled };
        using var stream = CreateUnixPipeReadStream(system);
        using var cancellation = new CancellationTokenSource();
        var buffer = new byte[4];
        var reading = Task.Run(() => stream.ReadAsync(buffer, cancellation.Token).AsTask());
        var polledInTime = polled.Wait(TimeSpan.FromSeconds(5));

        // Act
        cancellation.Cancel();

        // Assert
        Assert.True(polledInTime, "reader poll did not start");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await reading.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task UnixPipeReadStreamRejectsReadsAfterDispose()
    {
        // Arrange
        var system = new FakePipeSystem();
        var stream = CreateUnixPipeReadStream(system);
        stream.Dispose();
        var buffer = new byte[4];

        // Act
        await Assert.ThrowsAsync<ObjectDisposedException>(() => stream.ReadAsync(buffer).AsTask());

        // Assert
        Assert.Equal(0, system.PollCalls);
    }

    [Fact]
    public void UnixPipeReadStreamExposesReadOnlyCapabilities()
    {
        // Arrange
        var system = new FakePipeSystem();
        using var stream = CreateUnixPipeReadStream(system);

        // Act
        var capabilities = (CanRead: stream.CanRead, CanSeek: stream.CanSeek, CanWrite: stream.CanWrite);

        // Assert
        Assert.True(capabilities.CanRead);
        Assert.False(capabilities.CanSeek);
        Assert.False(capabilities.CanWrite);
    }

    [Theory]
    [InlineData("length")]
    [InlineData("position")]
    [InlineData("set-position")]
    [InlineData("flush")]
    [InlineData("seek")]
    [InlineData("set-length")]
    [InlineData("write")]
    public void UnixPipeReadStreamRejectsUnsupportedStreamOperations(string operation)
    {
        // Arrange
        var system = new FakePipeSystem();
        using var stream = CreateUnixPipeReadStream(system);

        // Act
        var exception = Record.Exception(() =>
        {
            switch (operation)
            {
                case "length":
                    _ = stream.Length;
                    break;
                case "position":
                    _ = stream.Position;
                    break;
                case "set-position":
                    stream.Position = 0;
                    break;
                case "flush":
                    stream.Flush();
                    break;
                case "seek":
                    stream.Seek(0, SeekOrigin.Begin);
                    break;
                case "set-length":
                    stream.SetLength(0);
                    break;
                case "write":
                    stream.Write([], 0, 0);
                    break;
            }
        });

        // Assert
        Assert.IsType<NotSupportedException>(exception);
    }

    private static UnixPipeReadStream CreateUnixPipeReadStream(IPipeSystem system) =>
        new(17, system);

    private static async Task<(int[] Counts, string Text)> ReadChunksAsync(Stream stream, int chunkSize, int reads)
    {
        var buffer = new byte[chunkSize];
        var counts = new int[reads];
        using var output = new MemoryStream();
        for (var index = 0; index < reads; index++)
        {
            var count = await stream.ReadAsync(buffer);
            counts[index] = count;
            output.Write(buffer, 0, count);
        }

        return (counts, Encoding.UTF8.GetString(output.ToArray()));
    }

    private static async Task WaitForNonEmptyFileAsync(string path, TimeSpan timeout)
    {
        var elapsed = Stopwatch.StartNew();
        while (!File.Exists(path) || new FileInfo(path).Length == 0)
        {
            if (elapsed.Elapsed >= timeout)
            {
                throw new TimeoutException($"timed out waiting for {path}");
            }

            await Task.Delay(10);
        }
    }

    // Test kind: state-based unit test of descriptor extraction for the stream
    // wrappers .NET uses behind redirected Unix process pipes.
    [Fact]
    public void UnixPipeReadStreamReadsDescriptorsFromFileStreams()
    {
        // Arrange
        var path = Path.GetTempFileName();
        using var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        try
        {
            // Act
            var descriptor = UnixPipeReadStream.GetDescriptor(file);

            // Assert
            Assert.Equal(file.SafeFileHandle.DangerousGetHandle().ToInt32(), descriptor);
        }
        finally
        {
            File.Delete(path);
        }
    }

    // Test kind: state-based unit test of descriptor extraction for the stream
    // wrappers .NET uses behind redirected Unix process pipes.
    [Fact]
    public void UnixPipeReadStreamReadsDescriptorsFromPipeStreams()
    {
        // Arrange
        using var pipe = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.None);

        // Act
        var descriptor = UnixPipeReadStream.GetDescriptor(pipe);

        // Assert
        Assert.Equal(pipe.SafePipeHandle.DangerousGetHandle().ToInt32(), descriptor);
    }

    // Test kind: state-based unit test of descriptor extraction rejecting a
    // stream that is not a process pipe handle.
    [Fact]
    public void UnixPipeReadStreamRejectsUnsupportedStreamDescriptors()
    {
        // Arrange
        using var stream = new MemoryStream();

        // Act
        var exception = Assert.Throws<NotSupportedException>(() => UnixPipeReadStream.GetDescriptor(stream));

        // Assert
        Assert.Contains("unsupported process pipe stream", exception.Message, StringComparison.Ordinal);
    }

    private static void KillProcessIfRunning(int processId)
    {
        if (processId <= 0)
        {
            return;
        }

        try
        {
            using var process = Process.GetProcessById(processId);
            process.Kill();
            process.WaitForExit(5_000);
        }
        catch (ArgumentException)
        {
            // The process already exited.
        }
        catch (InvalidOperationException)
        {
            // The process already exited.
        }
    }

    private sealed class FakePipeSystem : IPipeSystem
    {
        private readonly Queue<(int Result, int Error)> _polls = new();
        private readonly Queue<(int Result, int Error, string Data)> _reads = new();

        public ManualResetEventSlim? Polled { get; init; }

        public int PollCalls { get; private set; }

        public int ReadCalls { get; private set; }

        public int LastDescriptor { get; private set; }

        public FakePipeSystem AddPoll(int result, int error)
        {
            _polls.Enqueue((result, error));
            return this;
        }

        public FakePipeSystem AddRead(int result, int error, string data)
        {
            _reads.Enqueue((result, error, data));
            return this;
        }

        public int Poll(int fileDescriptor, out int error)
        {
            PollCalls++;
            LastDescriptor = fileDescriptor;
            Polled?.Set();
            if (_polls.Count == 0)
            {
                error = 0;
                return 0;
            }

            var next = _polls.Dequeue();
            error = next.Error;
            return next.Result;
        }

        public int Read(int fileDescriptor, byte[] buffer, int offset, int count, out int error)
        {
            ReadCalls++;
            var next = _reads.Dequeue();
            error = next.Error;
            if (next.Result > 0)
            {
                var bytes = Encoding.UTF8.GetBytes(next.Data);
                var copied = Math.Min(bytes.Length, count);
                bytes.AsSpan(0, copied).CopyTo(buffer.AsSpan(offset));
            }

            return next.Result;
        }
    }

    private sealed class EndlessSynchronousStream(string payload) : Stream
    {
        private readonly byte[] _payload = Encoding.UTF8.GetBytes(payload);
        private volatile bool _stopped;

        public void Stop() => _stopped = true;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_stopped)
            {
                return 0;
            }

            var copied = Math.Min(count, _payload.Length);
            _payload.AsSpan(0, copied).CopyTo(buffer.AsSpan(offset));
            return copied;
        }

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            if (_stopped)
            {
                return ValueTask.FromResult(0);
            }

            var copied = Math.Min(buffer.Length, _payload.Length);
            _payload.AsSpan(0, copied).CopyTo(buffer.Span);
            return new ValueTask<int>(copied);
        }

        public override Task<int> ReadAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class ChunkedPipeSystem(string data) : IPipeSystem
    {
        private readonly byte[] _data = Encoding.UTF8.GetBytes(data);
        private readonly List<int> _requestedCounts = [];
        private int _offset;

        public IReadOnlyList<int> RequestedCounts => _requestedCounts;

        public int Poll(int fileDescriptor, out int error)
        {
            error = 0;
            return 1;
        }

        public int Read(int fileDescriptor, byte[] buffer, int offset, int count, out int error)
        {
            _requestedCounts.Add(count);
            error = 0;
            var remaining = _data.Length - _offset;
            if (remaining <= 0)
            {
                return 0;
            }

            var copied = Math.Min(remaining, count);
            _data.AsMemory(_offset, copied).CopyTo(buffer.AsMemory(offset));
            _offset += copied;
            return copied;
        }
    }

    private sealed class BlockingReadPipeSystem(
        TaskCompletionSource entered,
        TaskCompletionSource release) : IPipeSystem
    {
        private readonly byte[] _data = Encoding.UTF8.GetBytes("abc");

        public int Poll(int fileDescriptor, out int error)
        {
            error = 0;
            return 1;
        }

        public int Read(int fileDescriptor, byte[] buffer, int offset, int count, out int error)
        {
            entered.TrySetResult();
            release.Task.GetAwaiter().GetResult();
            error = 0;
            var copied = Math.Min(_data.Length, count);
            _data.AsMemory(0, copied).CopyTo(buffer.AsMemory(offset));
            return copied;
        }
    }

    private static string CreateTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "oc-fleet-process-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private sealed class FakeProcessStarter(Func<ProcessStartInfo, IProcessSession> create) : IProcessStarter
    {
        public List<ProcessStartInfo> StartInfos { get; } = [];

        public IProcessSession Create(ProcessStartInfo startInfo)
        {
            StartInfos.Add(startInfo);
            return create(startInfo);
        }
    }

    private sealed class DelayedStartProcessStarter(IProcessStarter inner, TimeSpan delay) : IProcessStarter
    {
        public IProcessSession Create(ProcessStartInfo startInfo) =>
            new DelayedStartProcessSession(inner.Create(startInfo), delay);
    }

    private sealed class DelayedStartProcessSession(IProcessSession inner, TimeSpan delay) : IProcessSession
    {
        public StreamReader Output => inner.Output;

        public StreamReader Error => inner.Error;

        public int ExitCode => inner.ExitCode;

        public bool Start()
        {
            var started = inner.Start();
            if (started)
            {
                Thread.Sleep(delay);
            }

            return started;
        }

        public bool WaitForExit(int milliseconds) => inner.WaitForExit(milliseconds);

        public void Kill() => inner.Kill();

        public void Dispose() => inner.Dispose();
    }

    private sealed class StallingStream(string prefix) : Stream
    {
        private readonly byte[] _prefix = Encoding.UTF8.GetBytes(prefix);
        private readonly TaskCompletionSource<bool> _released =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _offset;
        private int _reads;
        private int _completedReads;
        private int _activeReads;
        private int _disposed;

        public bool Disposed => Volatile.Read(ref _disposed) == 1;

        public int Reads => Volatile.Read(ref _reads);

        public int CompletedReads => Volatile.Read(ref _completedReads);

        public int ActiveReads => Volatile.Read(ref _activeReads);

        public void Release() => _released.TrySetResult(true);

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_offset < _prefix.Length)
            {
                var prefixCount = Math.Min(count, _prefix.Length - _offset);
                _prefix.AsMemory(_offset, prefixCount).CopyTo(buffer.AsMemory(offset, prefixCount));
                _offset += prefixCount;
                return prefixCount;
            }

            Interlocked.Increment(ref _reads);
            Interlocked.Increment(ref _activeReads);
            try
            {
                _released.Task.GetAwaiter().GetResult();
                return 0;
            }
            finally
            {
                Interlocked.Decrement(ref _activeReads);
                Interlocked.Increment(ref _completedReads);
            }
        }

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            if (_offset < _prefix.Length)
            {
                var prefixCount = Math.Min(buffer.Length, _prefix.Length - _offset);
                _prefix.AsMemory(_offset, prefixCount).CopyTo(buffer);
                _offset += prefixCount;
                return prefixCount;
            }

            Interlocked.Increment(ref _reads);
            Interlocked.Increment(ref _activeReads);
            try
            {
                await _released.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                return 0;
            }
            finally
            {
                Interlocked.Decrement(ref _activeReads);
                Interlocked.Increment(ref _completedReads);
            }
        }

        public override Task<int> ReadAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Volatile.Write(ref _disposed, 1);
            }

            base.Dispose(disposing);
        }
    }

    private sealed class TrackingPipeStream(Stream inner) : Stream
    {
        private int _reads;
        private int _completedReads;
        private int _activeReads;

        public int Reads => Volatile.Read(ref _reads);

        public int CompletedReads => Volatile.Read(ref _completedReads);

        public int ActiveReads => Volatile.Read(ref _activeReads);

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _reads);
            Interlocked.Increment(ref _activeReads);
            try
            {
                return await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Decrement(ref _activeReads);
                Interlocked.Increment(ref _completedReads);
            }
        }

        public override Task<int> ReadAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) =>
            inner.Read(buffer, offset, count);

        public override bool CanRead => inner.CanRead;

        public override bool CanSeek => inner.CanSeek;

        public override bool CanWrite => inner.CanWrite;

        public override long Length => inner.Length;

        public override long Position
        {
            get => inner.Position;
            set => inner.Position = value;
        }

        public override void Flush() => inner.Flush();

        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);

        public override void SetLength(long value) => inner.SetLength(value);

        public override void Write(byte[] buffer, int offset, int count) =>
            inner.Write(buffer, offset, count);

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    private sealed class UncancellableStream(
        string prefix,
        ManualResetEventSlim reading,
        ManualResetEventSlim release,
        ManualResetEventSlim completed) : Stream
    {
        private readonly byte[] _prefix = Encoding.UTF8.GetBytes(prefix);
        private int _offset;
        private int _disposed;

        public bool Disposed => Volatile.Read(ref _disposed) == 1;

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            if (_offset < _prefix.Length)
            {
                var count = Math.Min(buffer.Length, _prefix.Length - _offset);
                _prefix.AsMemory(_offset, count).CopyTo(buffer);
                _offset += count;
                return count;
            }

            reading.Set();
            await Task.Run(() => release.Wait(), CancellationToken.None).ConfigureAwait(false);
            completed.Set();
            return 0;
        }

        public override Task<int> ReadAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Volatile.Write(ref _disposed, 1);
            }

            base.Dispose(disposing);
        }
    }

    private sealed class FailingReadStream(string prefix) : Stream
    {
        private readonly byte[] _prefix = Encoding.UTF8.GetBytes(prefix);
        private int _offset;

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            if (_offset < _prefix.Length)
            {
                var count = Math.Min(buffer.Length, _prefix.Length - _offset);
                _prefix.AsMemory(_offset, count).CopyTo(buffer);
                _offset += count;
                return ValueTask.FromResult(count);
            }

            throw new IOException("simulated pipe failure");
        }

        public override Task<int> ReadAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class FakeProcessSession : IProcessSession
    {
        private readonly Queue<bool> _exitResults;

        public FakeProcessSession(byte[] stdout, string stderr = "", int exitCode = 0, params bool[] exitResults)
            : this(
                new MemoryStream(stdout),
                new MemoryStream(Encoding.UTF8.GetBytes(stderr)),
                exitCode,
                exitResults)
        {
        }

        public FakeProcessSession(Stream stdout, Stream? stderr = null, int exitCode = 0, params bool[] exitResults)
        {
            Output = new StreamReader(stdout);
            Error = new StreamReader(stderr ?? new MemoryStream());
            ExitCode = exitCode;
            _exitResults = new Queue<bool>(exitResults.Length == 0 ? SingleTrueResult : exitResults);
        }

        public bool StartResult { get; init; } = true;

        public bool StartThrows { get; init; }

        public bool KillThrows { get; init; }

        public Exception? KillFailure { get; init; }

        public ManualResetEventSlim? KillEntered { get; init; }

        public ManualResetEventSlim? KillRelease { get; init; }

        public ManualResetEventSlim? DisposedSignal { get; init; }

        public bool Killed { get; private set; }

        public bool Disposed { get; private set; }

        public StreamReader Output { get; }

        public StreamReader Error { get; }

        public int ExitCode { get; }

        public List<int> WaitCalls { get; } = [];

        public bool Start()
        {
            if (StartThrows)
            {
                throw new InvalidOperationException("boom");
            }

            return StartResult;
        }

        public bool WaitForExit(int milliseconds)
        {
            WaitCalls.Add(milliseconds);
            return _exitResults.Count > 0 ? _exitResults.Dequeue() : true;
        }

        public void Kill()
        {
            Killed = true;
            KillEntered?.Set();
            KillRelease?.Wait();
            if (KillFailure is not null)
            {
                throw KillFailure;
            }

            if (KillThrows)
            {
                throw new InvalidOperationException("already exited");
            }
        }

        public void Dispose()
        {
            Disposed = true;
            DisposedSignal?.Set();
        }
    }

    private sealed class TempGitRepo : IDisposable
    {
        public TempGitRepo()
        {
            Root = CreateTempDirectory();
            GitRunner.Ensure(Root, "init", "-q", "--initial-branch=main");
            GitRunner.Ensure(Root, "config", "user.email", "fleet@example.test");
            GitRunner.Ensure(Root, "config", "user.name", "Fleet Test");
            GitRunner.Ensure(Root, "config", "commit.gpgsign", "false");
            File.WriteAllText(Path.Combine(Root, "README.md"), "test\n");
            GitRunner.Ensure(Root, "add", "README.md");
            GitRunner.Ensure(Root, "-c", "commit.gpgsign=false", "commit", "-q", "-m", "initial");
        }

        public string Root { get; }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Root, recursive: true);
            }
            catch (IOException)
            {
                // Best effort.
            }
        }
    }
}
