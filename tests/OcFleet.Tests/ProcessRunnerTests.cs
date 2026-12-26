using System.Diagnostics;
using System.Text;
using OcFleet.Core;

namespace OcFleet.Tests;

public sealed class ProcessRunnerTests
{
    private static readonly string[] Arguments = ["a", "b"];
    private static readonly int[] SuccessWaitCalls = [5_000];
    private static readonly int[] TimeoutWaitCalls = [250, 5_000];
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
        using var session = new FakeProcessSession(Encoding.UTF8.GetBytes("hello"), "warning", exitCode: 3);
        var starter = new FakeProcessStarter(_ => session);
        var environment = new Dictionary<string, string?> { ["K"] = "V" };

        ProcessResult result = ProcessRunner.Run("tool", ["a", "b"], "/work", 5_000, environment, 1_000, starter);

        Assert.Equal(3, result.ExitCode);
        Assert.Equal("hello", result.StdOut);
        Assert.Equal("warning", result.StdErr);
        Assert.False(result.TimedOut);
        ProcessStartInfo startInfo = Assert.Single(starter.StartInfos);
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
        using var session = new FakeProcessSession(
            Encoding.UTF8.GetBytes("out"),
            "err",
            exitCode: 9,
            exitResults: [false, true]);
        var starter = new FakeProcessStarter(_ => session);

        ProcessResult result = ProcessRunner.Run("tool", [], "/work", 250, null, 1_000, starter);

        Assert.True(result.TimedOut);
        Assert.Equal(-1, result.ExitCode);
        Assert.Equal("out", result.StdOut);
        Assert.Equal("err", result.StdErr);
        Assert.True(session.Killed);
        Assert.Equal(TimeoutWaitCalls, session.WaitCalls);
    }

    [Fact]
    public void RunIgnoresKillFailureAfterExit()
    {
        using var session = new FakeProcessSession([], exitResults: [false]) { KillThrows = true };
        var starter = new FakeProcessStarter(_ => session);

        ProcessResult result = ProcessRunner.Run("tool", [], "/work", 250, null, 1_000, starter);

        Assert.True(result.TimedOut);
        Assert.True(session.Killed);
    }

    [Fact]
    public void RunReportsStartFailureAsFleetException()
    {
        using var session = new FakeProcessSession([]) { StartResult = false };

        FleetException exception = Assert.Throws<FleetException>(
            () => ProcessRunner.Run("missing-tool", [], "/work", 1_000, null, 1_000, new FakeProcessStarter(_ => session)));

        Assert.Equal("process_failed", exception.Code);
        Assert.Contains("cannot start missing-tool", exception.Message, StringComparison.Ordinal);
        Assert.True(session.Disposed);
    }

    [Fact]
    public void RunWrapsStartExceptions()
    {
        using var session = new FakeProcessSession([]) { StartThrows = true };

        FleetException exception = Assert.Throws<FleetException>(
            () => ProcessRunner.Run("broken", [], "/work", 1_000, null, 1_000, new FakeProcessStarter(_ => session)));

        Assert.Equal("process_failed", exception.Code);
        Assert.Contains("cannot run broken: boom", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RunTruncatesOutputBeyondLimit()
    {
        var stdout = Encoding.UTF8.GetBytes(new string('a', 20_000));
        var starter = new FakeProcessStarter(_ => new FakeProcessSession(stdout));

        ProcessResult result = ProcessRunner.Run("tool", [], "/work", 1_000, null, 4, starter);

        Assert.Equal("aaaa\n… output truncated", result.StdOut);
    }

    [Theory]
    [InlineData(false, "/bin/sh", "-c")]
    [InlineData(true, "cmd.exe", "/c")]
    public void RunShellSelectsThePlatformShell(bool windows, string fileName, string flag)
    {
        using var session = new FakeProcessSession(Encoding.UTF8.GetBytes("ok"));
        var starter = new FakeProcessStarter(_ => session);

        ProcessResult result = ProcessRunner.RunShell("echo ok", "/work", 1_000, null, windows, starter);

        Assert.Equal("ok", result.StdOut);
        ProcessStartInfo startInfo = Assert.Single(starter.StartInfos);
        Assert.Equal(fileName, startInfo.FileName);
        Assert.Equal(new[] { flag, "echo ok" }, startInfo.ArgumentList);
        Assert.Equal("/work", startInfo.WorkingDirectory);
    }

    [Fact]
    public void RunShellExecutesARealCommand()
    {
        ProcessResult result = ProcessRunner.RunShell("exit 0", Path.GetTempPath());

        Assert.Equal(0, result.ExitCode);
        Assert.False(result.TimedOut);
    }

    [Fact]
    public void SystemProcessRunnerForwardsShellCommandsAtTheRealBoundary()
    {
        // Contract test: the adapter's only behavior is delegation to the real
        // shell runner, which is a true external boundary.
        var runner = new SystemProcessRunner();

        ProcessResult result = runner.RunShell("exit 0", Path.GetTempPath());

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

            var path = string.Join(Path.PathSeparator, Path.Combine(directory, "missing"), directory);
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
        using var session = new FakeProcessSession(Encoding.UTF8.GetBytes("a.cs\0b.cs\0"));
        var starter = new FakeProcessStarter(_ => session);

        PathListing listing = GitRunner.ListPaths("/repo", 1, 1_000, starter);

        Assert.Equal(2, listing.Count);
        Assert.Equal(Sample, listing.Sample);
        ProcessStartInfo startInfo = Assert.Single(starter.StartInfos);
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
        using var session = new FakeProcessSession(bytes.ToArray());
        var starter = new FakeProcessStarter(_ => session);

        PathListing listing = GitRunner.ListPaths("/repo", 0, 1_000, starter);

        Assert.Equal(2, listing.Count);
        Assert.Empty(listing.Sample);
    }

    [Fact]
    public void ListPathsHandlesEmptyOutput()
    {
        PathListing listing = GitRunner.ListPaths("/repo", 2, 1_000, new FakeProcessStarter(_ => new FakeProcessSession([])));

        Assert.Equal(0, listing.Count);
        Assert.Empty(listing.Sample);
    }

    [Fact]
    public void ListPathsReportsGitFailure()
    {
        using var session = new FakeProcessSession([], "fatal: boom", exitCode: 2);

        FleetException exception = Assert.Throws<FleetException>(
            () => GitRunner.ListPaths("/repo", 0, 1_000, new FakeProcessStarter(_ => session)));

        Assert.Equal("git_failed", exception.Code);
        Assert.Contains("fatal: boom", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ListPathsReportsStartFailure()
    {
        using var session = new FakeProcessSession([]) { StartResult = false };

        FleetException exception = Assert.Throws<FleetException>(
            () => GitRunner.ListPaths("/repo", 0, 1_000, new FakeProcessStarter(_ => session)));

        Assert.Equal("process_failed", exception.Code);
        Assert.Contains("cannot start git ls-files", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ListPathsReportsTimeout()
    {
        using var session = new FakeProcessSession([], exitResults: [false]);

        FleetException exception = Assert.Throws<FleetException>(
            () => GitRunner.ListPaths("/repo", 0, 1_000, new FakeProcessStarter(_ => session)));

        Assert.Equal("process_failed", exception.Code);
        Assert.Contains("timed out", exception.Message, StringComparison.Ordinal);
        Assert.True(session.Killed);
    }

    [Fact]
    public void ListPathsIgnoresKillFailureAfterExit()
    {
        using var session = new FakeProcessSession([], exitResults: [false]) { KillThrows = true };

        FleetException exception = Assert.Throws<FleetException>(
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
        FleetException exception = Assert.Throws<FleetException>(() => GitRunner.EnsureSuccess(failure, "merge"));
        Assert.Equal("git_failed", exception.Code);
    }

    [Fact]
    public void GitHelpersUseTheRealGitBoundary()
    {
        using var repository = new TempGitRepo();

        Assert.NotNull(GitRunner.Out(repository.Root, "fallback", "rev-parse", "HEAD"));
        Assert.Equal("fallback", GitRunner.Out(repository.Root, "fallback", "rev-parse", "--verify", "missing-ref"));
        FleetException exception = Assert.Throws<FleetException>(
            () => GitRunner.Ensure(repository.Root, "rev-parse", "--verify", "missing-ref"));
        Assert.Equal("git_failed", exception.Code);
        Assert.True(GitRunner.IsInsideWorkTree(repository.Root));
        Assert.False(GitRunner.BranchExists(repository.Root, "missing-branch"));
        Assert.False(GitRunner.RefExists(repository.Root, "refs/heads/missing"));

        PathListing listing = GitRunner.ListPaths(repository.Root, 1);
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
            using IProcessSession session = new SystemProcessStarter().Create(startInfo);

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
        using IProcessSession session = new SystemProcessStarter().Create(startInfo);

        Assert.Throws<InvalidOperationException>(session.Kill);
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

    private sealed class FakeProcessSession : IProcessSession
    {
        private readonly Queue<bool> _exitResults;

        public FakeProcessSession(byte[] stdout, string stderr = "", int exitCode = 0, bool[]? exitResults = null)
        {
            Output = new StreamReader(new MemoryStream(stdout));
            Error = new StreamReader(new MemoryStream(Encoding.UTF8.GetBytes(stderr)));
            ExitCode = exitCode;
            _exitResults = new Queue<bool>(exitResults is { Length: > 0 } ? exitResults : SingleTrueResult);
        }

        public bool StartResult { get; init; } = true;

        public bool StartThrows { get; init; }

        public bool KillThrows { get; init; }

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
            return _exitResults.Count == 0 || _exitResults.Dequeue();
        }

        public void Kill()
        {
            Killed = true;
            if (KillThrows)
            {
                throw new InvalidOperationException("already exited");
            }
        }

        public void Dispose() => Disposed = true;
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
