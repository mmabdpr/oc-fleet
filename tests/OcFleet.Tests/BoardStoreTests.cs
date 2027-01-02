using System.Text;
using OcFleet.Core;
using OcFleet.Engine;

namespace OcFleet.Tests;

// State-based tests cover the store/probe/source values; collaboration tests
// drive the entry-point adapters with injected ports; the store and probe tests
// exercise the real SQLite boundary against a temporary database.
public sealed class BoardStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "fleet-store-" + Guid.NewGuid().ToString("N"));

    public BoardStoreTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (IOException)
        {
            // Best effort cleanup.
        }
        catch (UnauthorizedAccessException)
        {
            // Best effort cleanup.
        }
    }

    // Test kind: state-based unit test.
    [Fact]
    public void SnapshotReadOnlyConnectionStringKeepsTheSharedFiveSecondTimeoutDefault()
    {
        // Arrange
        var path = Path.Combine(_root, "shared.sqlite3");

        // Act
        var connectionString = SqliteBoardSnapshotPort.ReadOnlyConnectionString(path);

        // Assert
        Dictionary<string, string> settings = ParseConnectionString(connectionString);
        Assert.Equal(path, settings["Data Source"]);
        Assert.Equal("ReadOnly", settings["Mode"]);
        Assert.Equal("5", settings["Default Timeout"]);
        Assert.Equal("False", settings["Pooling"]);
    }

    private static Dictionary<string, string> ParseConnectionString(string connectionString)
    {
        var settings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var segment in connectionString.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = segment.IndexOf('=', StringComparison.Ordinal);
            Assert.True(separator > 0, $"invalid connection-string segment: {segment}");
            settings[segment[..separator].Trim()] = segment[(separator + 1)..].Trim();
        }

        return settings;
    }

    [Fact]
    public void StoreCreatesAndReopensTheBoardDatabase()
    {
        var root = NewRoot();
        var store = new SqliteBoardStore(root, create: true);

        Assert.False(FleetRoot.HasBoard(root, TestFiles.FileSystem));

        store.EnsureCreated();

        Assert.True(FleetRoot.HasBoard(root, TestFiles.FileSystem));
        Assert.Equal(FleetRoot.BoardPath(root), store.DatabasePath);

        using (FleetDbContext database = store.Create())
        {
            database.SetMeta("schema", "1");
            database.SaveChanges();
        }

        using FleetDbContext reopened = new SqliteBoardStore(root).Create();
        Assert.Equal("1", reopened.GetMeta("schema"));
    }

    [Fact]
    public void StoreRejectsAMissingBoard()
    {
        FleetException error = Assert.Throws<FleetException>(() => new SqliteBoardStore(NewRoot()));

        Assert.Equal("not_initialized", error.Code);
    }

    [Fact]
    public void ProbeDetectsMissingEmptyInvalidAndInitializedBoards()
    {
        var root = NewRoot();
        var probe = new SqliteBoardProbe(TestFiles.FileSystem);

        Assert.False(probe.HasBoard(root));

        var path = FleetRoot.BoardPath(root);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, string.Empty);
        Assert.False(probe.HasBoard(root));

        File.WriteAllText(path, "not a sqlite database");
        Assert.False(probe.HasBoard(root));

        File.Delete(path);
        CreateBoard(root);
        Assert.True(probe.HasBoard(root));
    }

    // Test kind: collaboration test with owned filesystem double.
    [Fact]
    public void ProbeReturnsFalseWithoutMaskingAFailedReadWhenCleanupAlsoFails()
    {
        // Arrange
        var root = NewRoot();
        var path = FleetRoot.BoardPath(root);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "not a sqlite database");
        var files = new CleanupFailingFileSystem(TestFiles.FileSystem);
        var probe = new SqliteBoardProbe(files);

        // Act
        var hasBoard = probe.HasBoard(root);

        // Assert
        Assert.False(hasBoard);
        Assert.Equal(1, files.CleanupAttempts);
    }

    [Fact]
    public void SourceOpensAnInitializedBoard()
    {
        var root = NewRoot();
        CreateBoard(root);

        FleetBoard board = TestBoards.Source(new SystemGitProbe()).Open(root);

        Assert.Equal(root, board.Root);
        Assert.Equal(FleetRoot.BoardPath(root), board.DatabasePath);
    }

    [Fact]
    public void RootHasBoardDelegatesToTheInjectedProbe()
    {
        var probe = new RecordingProbe { Result = true };

        Assert.True(FleetRoot.HasBoard(_root, probe));
        Assert.Equal(new[] { _root }, probe.Roots);
    }

    [Fact]
    public void BoardReviewsDoesNotOpenTheBoardWhenTheProbeReportsNone()
    {
        var source = new CountingSource(TestBoards.Source(new SystemGitProbe()));
        var reviews = new FleetBoardReviews(_root, TestClocks.Real(), source, new RecordingProbe { Result = false }, TestFiles.FileSystem);

        BoardReviewStatus status = reviews.Status();

        Assert.False(status.Due);
        Assert.Equal(0, source.Opened);
    }

    [Fact]
    public void BoardReviewsOpensTheInjectedSourceWhenTheProbeReportsABoard()
    {
        CreateBoard(_root);
        var source = new CountingSource(TestBoards.Source(new SystemGitProbe()));
        var reviews = new FleetBoardReviews(_root, TestClocks.Real(), source, new RecordingProbe { Result = true }, TestFiles.FileSystem);

        BoardReviewStatus status = reviews.Status();

        Assert.False(status.Due);
        Assert.Equal(1, source.Opened);
    }

    [Fact]
    public void LoopStatusUsesTheInjectedBoardSource()
    {
        CreateBoard(_root);
        var source = new CountingSource(TestBoards.Source(new SystemGitProbe()));
        var loop = new FleetLoop(_root, TestClocks.Real(), source, new RecordingProbe { Result = true }, TestFiles.FileSystem);

        _ = loop.Status();

        // The loop status and the board review status each open the board.
        Assert.Equal(2, source.Opened);
    }

    [Fact]
    public void OpenedBoardReadsReportNoTasksWithoutOpeningWhenTheProbeFindsNoBoard()
    {
        var source = new CountingSource(TestBoards.Source(new SystemGitProbe()));
        var reads = new OpenedBoardReads(_root, source, new RecordingProbe { Result = false });

        var hasTasks = reads.HasTasks();

        Assert.False(hasTasks);
        Assert.Equal(0, source.Opened);
    }

    [Fact]
    public void CliBoardSourceUsesTheInjectedCoreSource()
    {
        CreateBoard(_root);
        var source = new CountingSource(TestBoards.Source(new SystemGitProbe()));
        var cli = new OcFleet.Cli.FleetBoardSource(new FixedRootLocator(_root), source);

        Cli.IBoard board = cli.Open("ignored");

        Assert.Equal(_root, board.Root);
        Assert.Equal(1, source.Opened);
    }

    [Fact]
    public void DaemonStatusSourceUsesTheInjectedCoreSource()
    {
        CreateBoard(_root);
        var source = new CountingSource(TestBoards.Source(new SystemGitProbe()));
        var daemon = new OcFleet.Daemon.FleetBoardStatusSource(
            source,
            new OcFleet.Daemon.FleetBoardStatusReadPort(source),
            TestFiles.FileSystem,
            TestClocks.Real());

        _ = daemon.Status(_root);

        Assert.Equal(1, source.Opened);
    }

    [Fact]
    public void EngineBoardSourceUsesTheInjectedCoreSource()
    {
        CreateBoard(_root);
        var source = new CountingSource(TestBoards.Source(new SystemGitProbe()));
        var engine = new OcFleet.Engine.FleetBoardSource(
            new OcFleet.Engine.FleetRootPaths(TestFiles.FileSystem),
            source,
            TestClocks.Real(),
            TestFiles.FileSystem,
            new SystemGitProbe());

        IEngineBoard? board = engine.Open(_root);

        Assert.NotNull(board);
        Assert.Equal(1, source.Opened);
    }

    [Fact]
    public void BindConfigReplacesBoardPolicyWithoutReopeningTheStore()
    {
        // Arrange
        CreateBoard(_root);
        FleetBoard core = TestBoards.Source(new SystemGitProbe()).Open(_root);
        IEngineBoard engine = new OcFleet.Engine.FleetBoardSource(
            new OcFleet.Engine.FleetRootPaths(TestFiles.FileSystem),
            new FixedSource(core),
            TestClocks.Real(),
            TestFiles.FileSystem,
            new SystemGitProbe()).Open(_root)!;
        var edited = new FleetConfig { MaxAttempts = 9 };

        // Act
        engine.BindConfig(edited);

        // Assert
        Assert.Same(edited, core.Config);
    }

    private sealed class CleanupFailingFileSystem(IFleetFileSystem inner) : IFleetFileSystem
    {
        public int CleanupAttempts { get; private set; }

        public bool FileExists(string path) => inner.FileExists(path);

        public bool DirectoryExists(string path) => inner.DirectoryExists(path);

        public string ReadAllText(string path) => inner.ReadAllText(path);

        public string ReadAllText(string path, Encoding encoding) => inner.ReadAllText(path, encoding);

        public long GetFileLength(string path) => inner.GetFileLength(path);

        public void WriteAllText(string path, string contents) => inner.WriteAllText(path, contents);

        public void WriteAllText(string path, string contents, Encoding encoding) =>
            inner.WriteAllText(path, contents, encoding);

        public void AppendAllText(string path, string contents, Encoding encoding) =>
            inner.AppendAllText(path, contents, encoding);

        public byte[] ReadAllBytes(string path) => inner.ReadAllBytes(path);

        public void WriteAllBytes(string path, byte[] content) => inner.WriteAllBytes(path, content);

        public void Move(string source, string destination) => inner.Move(source, destination);

        public void MoveWithoutOverwrite(string source, string destination) =>
            inner.MoveWithoutOverwrite(source, destination);

        public void MoveDirectory(string source, string destination) => inner.MoveDirectory(source, destination);

        public void DeleteFile(string path) => inner.DeleteFile(path);

        public void DeleteDirectory(string path, bool recursive)
        {
            CleanupAttempts++;
            throw new IOException("cleanup denied");
        }

        public void CreateDirectory(string path) => inner.CreateDirectory(path);

        public string NewTemporaryPath(string prefix, string extension) =>
            inner.NewTemporaryPath(prefix, extension);

        public IReadOnlyList<string> GetFileSystemEntries(string path) => inner.GetFileSystemEntries(path);

        public void CreatePrivateDirectory(string path) => inner.CreatePrivateDirectory(path);

        public Stream OpenExclusive(string path) => inner.OpenExclusive(path);

        public int ProcessId => inner.ProcessId;

        public string NewLine => inner.NewLine;

        public string HomeDirectory => inner.HomeDirectory;
    }

    private sealed class FixedSource(FleetBoard board) : IBoardSource
    {
        public FleetBoard Open(string root) => board;
    }

    private string NewRoot()
    {
        var root = Path.Combine(_root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static void CreateBoard(string root) =>
        new SqliteBoardStore(root, create: true).EnsureCreated();

    private sealed class RecordingProbe : IBoardProbe
    {
        public bool Result { get; init; }

        public List<string> Roots { get; } = [];

        public bool HasBoard(string root)
        {
            Roots.Add(root);
            return Result;
        }
    }

    private sealed class CountingSource(IBoardSource inner) : IBoardSource
    {
        public int Opened { get; private set; }

        public FleetBoard Open(string root)
        {
            Opened++;
            return inner.Open(root);
        }
    }

    private sealed class FixedRootLocator(string root) : OcFleet.Cli.IRootLocator
    {
        public string Find(string? explicitRoot) => root;
    }
}
