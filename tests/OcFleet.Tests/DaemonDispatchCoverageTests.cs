using OcFleet.Core;
using OcFleet.Daemon;

namespace OcFleet.Tests;

/// <summary>
/// Tests in this suite are split by kind:
/// - collaboration tests drive the daemon host with recording board and tick
///   ports and prove read commands use only the query side while tick commands
///   use only the command side; they also drive the status source with a
///   recording read port and prove status reads flow through the injected port;
/// - contract tests exercise the real board status query adapter over a SQLite
///   board and assert the read path leaves the board unchanged.
/// </summary>
public sealed partial class DaemonDispatchCoverageTests
{
    [Fact]
    public void StatusCommandQueriesTheBoardAndDoesNotRunTicks()
    {
        // Arrange
        var harness = new Harness();

        // Act
        var exitCode = harness.Host.Run(["status"]);

        // Assert
        Assert.Equal(0, exitCode);
        Assert.Equal(["/resolved"], harness.Boards.Calls);
        Assert.Empty(harness.Ticks.Calls);
    }

    [Fact]
    public void OnceCommandRunsTheTickCommandPortAndDoesNotQueryTheBoard()
    {
        // Arrange
        var harness = new Harness();

        // Act
        var exitCode = harness.Host.Run(["once"]);

        // Assert
        Assert.Equal(0, exitCode);
        Assert.Single(harness.Ticks.Calls);
        Assert.Empty(harness.Boards.Calls);
    }

    [Fact]
    public void BoardStatusSourceReadsThroughQueryHandlerWithoutMutatingTheBoard()
    {
        // Arrange
        using var repo = new TempRepo();
        FleetBoard board = TestBoards.Open(repo.Root);
        var before = board.ListTasks(null, false, null).Count;
        var source = new FleetBoardStatusSource(
            TestBoards.Source(new SystemGitProbe()),
            new FleetBoardStatusReadPort(TestBoards.Source(new SystemGitProbe())),
            TestFiles.FileSystem,
            new SystemClock());

        // Act
        BoardStatus status = source.Status(repo.Root);

        // Assert
        Assert.Equal(repo.Root, status.Root);
        Assert.Equal(before, board.ListTasks(null, false, null).Count);
    }

    [Fact]
    public void StatusSourceReadsThroughTheInjectedReadPort()
    {
        // Arrange
        using var repo = new TempRepo();
        var readPort = new RecordingBoardStatusReadPort(new BoardStatus
        {
            Root = repo.Root,
            Counts = new StatusCounts(),
            Wip = new WipStatus(),
            GeneratedAt = "2026-01-01T00:00:00Z",
        });
        var source = new FleetBoardStatusSource(
            TestBoards.Source(new SystemGitProbe()),
            readPort,
            TestFiles.FileSystem,
            new SystemClock());

        // Act
        BoardStatus status = source.Status(repo.Root);

        // Assert
        Assert.Equal([repo.Root], readPort.Roots);
        Assert.Equal(repo.Root, status.Root);
        Assert.Empty(status.Reasons);
    }

    [Fact]
    public void BoardStatusSourceKeepsPauseStateFromQueryResult()
    {
        // Arrange
        using var repo = new TempRepo();
        var loop = new FleetLoop(
            repo.Root,
            new SystemClock(),
            TestBoards.Source(new SystemGitProbe()),
            TestFiles.FileSystem);
        _ = loop.Pause("maintenance");
        var source = new FleetBoardStatusSource(
            TestBoards.Source(new SystemGitProbe()),
            new FleetBoardStatusReadPort(TestBoards.Source(new SystemGitProbe())),
            TestFiles.FileSystem,
            new SystemClock());

        // Act
        BoardStatus status = source.Status(repo.Root);

        // Assert
        Assert.True(status.Paused);
        Assert.Equal("maintenance", status.PausedReason);
        Assert.False(status.NeedsTick);
    }

    private sealed class Harness
    {
        public Harness()
        {
            Store = new DaemonStore(FileSystem, Clock);
            Host = new DaemonHost(
                Console,
                Environment,
                Roots,
                FileSystem,
                Processes,
                Clock,
                Stop,
                Signals,
                Configs,
                Boards,
                Ticks,
                Store);
        }

        public FakeConsole Console { get; } = new();

        public FakeEnvironment Environment { get; } = new();

        public FakeRoots Roots { get; } = new();

        public FakeFileSystem FileSystem { get; } = new();

        public FakeProcessPort Processes { get; } = new();

        public FakeClock Clock { get; } = new();

        public StopRequestState Stop { get; } = new();

        public FakeSignals Signals { get; } = new();

        public FakeConfigLoader Configs { get; } = new();

        public FakeBoardStatusSource Boards { get; } = new();

        public FakeTickRunner Ticks { get; } = new();

        public DaemonStore Store { get; }

        public DaemonHost Host { get; }
    }

    private sealed class FakeConsole : IDaemonConsole
    {
        public List<string> Lines { get; } = [];

        public List<string> Errors { get; } = [];

        public void WriteLine(string text) => Lines.Add(text);

        public void WriteErrorLine(string text) => Errors.Add(text);
    }

    private sealed class FakeEnvironment : IDaemonEnvironment
    {
        public string? ProcessPath => "/bin/fleetd";

        public int ProcessId => 1;
    }

    private sealed class FakeRoots : IRootLocator
    {
        public string Find(string? explicitRoot) => "/resolved";
    }

    private sealed class FakeFileSystem : IDaemonFileSystem
    {
        public bool FileExists(string path) => false;

        public bool DirectoryExists(string path) => false;

        public string ReadAllText(string path) => string.Empty;

        public void WriteAllText(string path, string contents)
        {
        }

        public void AppendAllText(string path, string contents)
        {
        }

        public void Delete(string path)
        {
        }

        public void Move(string source, string destination, bool overwrite)
        {
        }

        public void CreateDirectory(string path)
        {
        }

        public long FileLength(string path) => 0;

        public IReadOnlyList<string> GetFiles(string path, string pattern) => [];

        public Stream? TryOpenExclusiveLock(string path) => null;
    }

    private sealed class FakeProcessPort : IProcessPort
    {
        public IProcessHandle Start(ProcessRequest request) =>
            throw new InvalidOperationException("process start is not part of this test");

        public bool IsAlive(int pid) => false;

        public int Kill(int pid, int signal) => 0;
    }

    private sealed class FakeClock : IClock
    {
        public DateTimeOffset UtcNow => DateTimeOffset.UnixEpoch;

        public void Sleep(TimeSpan duration)
        {
        }
    }

    private sealed class FakeSignals : ISignalSource
    {
        public IDisposable Register(Action onStop) => new Registration();

        private sealed class Registration : IDisposable
        {
            public void Dispose()
            {
            }
        }
    }

    private sealed class FakeConfigLoader : IConfigLoader
    {
        public FleetConfig Load(string root) => new();
    }

    private sealed class FakeBoardStatusSource : IBoardStatusSource
    {
        public List<string> Calls { get; } = [];

        public BoardStatus Status(string root)
        {
            Calls.Add(root);
            return new BoardStatus
            {
                Root = root,
                Counts = new StatusCounts(),
                Wip = new WipStatus(),
                GeneratedAt = "2026-01-01T00:00:00Z",
            };
        }
    }

    private sealed class RecordingBoardStatusReadPort(BoardStatus status) : IBoardStatusReadPort
    {
        public BoardStatus Status { get; } = status;

        public List<string> Roots { get; } = [];

        public BoardStatusReadModel ReadStatus(string root)
        {
            Roots.Add(root);
            return new BoardStatusReadModel(Status);
        }
    }

    private sealed class FakeTickRunner : ITickRunner
    {
        public List<(string Root, TickOptions Options)> Calls { get; } = [];

        public TickResult Run(string root, TickOptions options)
        {
            Calls.Add((root, options));
            return new TickResult { Ran = true, ExitCode = 0 };
        }
    }

    private sealed class TempRepo : IDisposable
    {
        public TempRepo()
        {
            Root = Path.Combine(
                Path.GetTempPath(),
                "oc-fleet-daemon-dispatch-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            GitRunner.Ensure(Root, "init", "-q", "--initial-branch=main");
            GitRunner.Ensure(Root, "config", "user.email", "fleet@example.test");
            GitRunner.Ensure(Root, "config", "user.name", "Fleet Test");
            GitRunner.Ensure(Root, "config", "commit.gpgsign", "false");
            File.WriteAllText(Path.Combine(Root, "README.md"), "test\n");
            GitRunner.Ensure(Root, "add", "README.md");
            GitRunner.Ensure(Root, "-c", "commit.gpgsign=false", "commit", "-q", "-m", "initial");
            _ = FleetInitializer.Initialize(Root, TestClocks.Real(), new SystemGitProbe(), TestFiles.FileSystem);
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
                // A leftover temporary repository is harmless.
            }
            catch (UnauthorizedAccessException)
            {
                // A leftover temporary repository is harmless.
            }
        }
    }
}
