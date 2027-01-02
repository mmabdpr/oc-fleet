using System.Text;
using Microsoft.Data.Sqlite;
using OcFleet.Core;
using OcFleet.Engine;
using Xunit.Sdk;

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
    public void ProbeReportsMissingBoard()
    {
        // Arrange
        var root = NewRoot();
        var probe = new SqliteBoardProbe(TestFiles.FileSystem);

        // Act
        var hasBoard = probe.HasBoard(root);

        // Assert
        Assert.False(hasBoard);
    }

    [Fact]
    public void ProbeReportsEmptyBoardFileAsNotInitialized()
    {
        // Arrange
        var root = NewRoot();
        var path = FleetRoot.BoardPath(root);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, string.Empty);
        var probe = new SqliteBoardProbe(TestFiles.FileSystem);

        // Act
        var hasBoard = probe.HasBoard(root);

        // Assert
        Assert.False(hasBoard);
    }

    [Fact]
    public void ProbeReportsInvalidBoardFileAsNotInitialized()
    {
        // Arrange
        var root = NewRoot();
        var path = FleetRoot.BoardPath(root);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "not a sqlite database");
        var probe = new SqliteBoardProbe(TestFiles.FileSystem);

        // Act
        var hasBoard = probe.HasBoard(root);

        // Assert
        Assert.False(hasBoard);
    }

    [Fact]
    public void ProbeReportsInitializedBoard()
    {
        // Arrange
        var root = NewRoot();
        CreateBoard(root);
        var probe = new SqliteBoardProbe(TestFiles.FileSystem);

        // Act
        var hasBoard = probe.HasBoard(root);

        // Assert
        Assert.True(hasBoard);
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

    // Test kind: collaboration test with real SQLite WAL workspace and owned filesystem double.
    [Fact]
    public void ProbeFailsClosedWithoutClearingPoolsOrMutatingALiveWalWorkspaceWhenTheWalReadFails()
    {
        // Arrange
        var root = NewRoot();
        var path = FleetRoot.BoardPath(root);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var connection = new SqliteConnection($"Data Source={path};Pooling=True");
        var walPath = path + "-wal";
        var shmPath = path + "-shm";
        var files = new TransientReadFailingFileSystem(TestFiles.FileSystem, walPath);
        var sharedFiles = new SystemFleetFileSystem();
        var probe = new SqliteBoardProbe(files);

        try
        {
            connection.Open();
            using SqliteCommand setup = connection.CreateCommand();
            setup.CommandText =
                "PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0; "
                + "CREATE TABLE tasks (id TEXT PRIMARY KEY); INSERT INTO tasks (id) VALUES ('t1');";
            setup.ExecuteNonQuery();
            var mainBefore = sharedFiles.ReadAllBytesShared(path);
            var walBefore = sharedFiles.ReadAllBytesShared(walPath);

            // Act
            var hasBoard = probe.HasBoard(root);

            // Assert
            Assert.False(hasBoard);
            Assert.True(files.Failed);
            Assert.Equal(1, files.ReadAttempts);
            Assert.True(File.Exists(walPath));
            Assert.True(File.Exists(shmPath));
            Assert.Equal(mainBefore, sharedFiles.ReadAllBytesShared(path));
            Assert.Equal(walBefore, sharedFiles.ReadAllBytesShared(walPath));
        }
        finally
        {
            connection.Close();
            SqliteConnection.ClearPool(connection);
        }
    }

    // Test kind: collaboration test with real SQLite WAL workspace and owned filesystem double.
    [Fact]
    public void ProbeRetriesATransientWalReadContention()
    {
        // Arrange
        var root = NewRoot();
        var path = FleetRoot.BoardPath(root);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            connection.Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = "CREATE TABLE tasks (id TEXT PRIMARY KEY)";
            command.ExecuteNonQuery();
        }

        var walPath = path + "-wal";
        File.WriteAllBytes(walPath, []);
        var files = new TransientReadFailingFileSystem(TestFiles.FileSystem, walPath)
        {
            MissingOnRetry = false,
            FailureHResult = 35,
        };
        var probe = new SqliteBoardProbe(files);

        // Act
        var hasBoard = probe.HasBoard(root);

        // Assert
        Assert.True(hasBoard);
        Assert.Equal(2, files.ReadAttempts);
    }

    // Test kind: collaboration test with real SQLite board and owned filesystem double.
    [Fact]
    public void ProbeRetriesATransientSnapshotReadContention()
    {
        // Arrange
        var root = NewRoot();
        CreateBoard(root);
        var path = FleetRoot.BoardPath(root);
        var files = new TransientReadFailingFileSystem(TestFiles.FileSystem, path)
        {
            MissingOnRetry = false,
            FailureHResult = 35,
        };
        var probe = new SqliteBoardProbe(files);

        // Act
        var hasBoard = probe.HasBoard(root);

        // Assert
        Assert.True(hasBoard);
        Assert.Equal(2, files.ReadAttempts);
    }

    // Test kind: collaboration test with real SQLite writer and owned filesystem double.
    [Fact]
    public void ProbeReadsTheDatabaseThroughASharedSnapshotWhileARealSqliteWriterHoldsTheDatabaseOpen()
    {
        // Arrange
        var root = NewRoot();
        CreateBoard(root);
        var path = FleetRoot.BoardPath(root);
        using var writer = OpenLiveWriter(path);
        var files = new SharingReadFailingFileSystem(TestFiles.FileSystem, path);
        var probe = new SqliteBoardProbe(files);

        // Act
        var hasBoard = probe.HasBoard(root);

        // Assert
        Assert.True(hasBoard);
        Assert.Equal(0, files.PlainReadAttempts);
        Assert.True(files.SharedReadAttempts >= 2);
    }

    // Test kind: contract test over real filesystem and SQLite boundaries.
    [Fact]
    public void SystemFileSystemReadsAllBytesSharedWhileARealSqliteWriterHoldsTheDatabaseOpen()
    {
        // Arrange
        var root = NewRoot();
        CreateBoard(root);
        var path = FleetRoot.BoardPath(root);
        using var writer = OpenLiveWriter(path);
        var files = new SystemFleetFileSystem();

        // Act
        byte[] actual;
        try
        {
            actual = files.ReadAllBytesShared(path);
        }
        catch (IOException error)
        {
            throw new XunitException(
                $"ReadAllBytesShared failed with IOException HResult 0x{error.HResult:X8}: {error.Message}");
        }

        // Assert
        Assert.Equal("SQLite format 3\0", Encoding.ASCII.GetString(actual, 0, 16));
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

    private sealed class TransientReadFailingFileSystem(IFleetFileSystem inner, string failingPath) : IFleetFileSystem
    {
        public bool Failed { get; private set; }

        public int ReadAttempts { get; private set; }

        public bool MissingOnRetry { get; set; } = true;

        public int? FailureHResult { get; set; }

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

        public byte[] ReadAllBytesShared(string path)
        {
            if (string.Equals(path, failingPath, StringComparison.Ordinal))
            {
                ReadAttempts++;
                if (!Failed)
                {
                    Failed = true;
                    throw FailureHResult is { } hresult
                        ? new IOException("transient read denied", hresult)
                        : new IOException("transient read denied");
                }

                if (MissingOnRetry)
                {
                    throw new FileNotFoundException("file disappeared after the failed read", path);
                }
            }

            return inner.ReadAllBytesShared(path);
        }

        public void WriteAllBytes(string path, byte[] content) => inner.WriteAllBytes(path, content);

        public void Move(string source, string destination) => inner.Move(source, destination);

        public void MoveWithoutOverwrite(string source, string destination) =>
            inner.MoveWithoutOverwrite(source, destination);

        public void MoveDirectory(string source, string destination) => inner.MoveDirectory(source, destination);

        public void DeleteFile(string path) => inner.DeleteFile(path);

        public void DeleteDirectory(string path, bool recursive) => inner.DeleteDirectory(path, recursive);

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

    private sealed class SharingReadFailingFileSystem(IFleetFileSystem inner, string blockedPath) : IFleetFileSystem
    {
        public int PlainReadAttempts { get; private set; }

        public int SharedReadAttempts { get; private set; }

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

        public byte[] ReadAllBytes(string path)
        {
            if (string.Equals(path, blockedPath, StringComparison.Ordinal))
            {
                PlainReadAttempts++;
                throw new IOException("file is in use", unchecked((int)0x80070020));
            }

            return inner.ReadAllBytes(path);
        }

        public byte[] ReadAllBytesShared(string path)
        {
            SharedReadAttempts++;
            return inner.ReadAllBytesShared(path);
        }

        public void WriteAllBytes(string path, byte[] content) => inner.WriteAllBytes(path, content);

        public void Move(string source, string destination) => inner.Move(source, destination);

        public void MoveWithoutOverwrite(string source, string destination) =>
            inner.MoveWithoutOverwrite(source, destination);

        public void MoveDirectory(string source, string destination) => inner.MoveDirectory(source, destination);

        public void DeleteFile(string path) => inner.DeleteFile(path);

        public void DeleteDirectory(string path, bool recursive) => inner.DeleteDirectory(path, recursive);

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

        public byte[] ReadAllBytesShared(string path) => inner.ReadAllBytesShared(path);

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

    private static SqliteConnection OpenLiveWriter(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false,
        }.ToString());
        connection.Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText =
            "INSERT INTO meta (key, value) VALUES ('live_writer', 'held') "
            + "ON CONFLICT(key) DO UPDATE SET value = excluded.value";
        command.ExecuteNonQuery();
        return connection;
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
