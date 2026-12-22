using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using OcFleet.Core;

namespace OcFleet.Tests;

// This file is the single owned SQLite fixture adapter for the test project.
// It is the only place besides pre-existing provider-based boundary suites
// that touches Microsoft.Data.Sqlite for the board snapshot, lock, journal,
// and pool fixtures; it contains no test cases and exposes only owned
// operations and plain values.

/// <summary>
/// Owned fixture adapter operations shared by harnesses that must release
/// pooled board connections for a fixture root they created.
/// </summary>
internal static class SqliteFixtureAdapter
{
    public static void ReleaseBoardPool(string root) => new SqliteBoardConnectionPool().Clear(root);
}

/// <summary>
/// Owned fixture adapter that reads a captured board snapshot through the real
/// SQLite provider and exposes plain values to test cases.
/// </summary>
internal sealed class BoardSnapshotFixture : IDisposable
{
    private readonly string _directory;
    private readonly SqliteConnection _connection;

    private BoardSnapshotFixture(string directory, SqliteConnection connection)
    {
        _directory = directory;
        _connection = connection;
    }

    public sealed record SnapshotTask(string Id, string Title);

    public long TaskCount => (long)Scalar("SELECT COUNT(*) FROM tasks")!;

    public static BoardSnapshotFixture Open(byte[] snapshotBytes)
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "oc-fleet-snapshot-inspect-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "snapshot.sqlite3");
        File.WriteAllBytes(path, snapshotBytes);
        var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        connection.Open();
        return new BoardSnapshotFixture(directory, connection);
    }

    public SnapshotTask ReadTask(string id)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT id, title FROM tasks WHERE id = $id";
        command.Parameters.AddWithValue("$id", id);
        using var reader = command.ExecuteReader();
        if (!reader.Read())
        {
            throw new InvalidOperationException($"task {id} missing from snapshot");
        }

        return new SnapshotTask(reader.GetString(0), reader.GetString(1));
    }

    public string ReadMetaValue(string key)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT value FROM meta WHERE key = $key";
        command.Parameters.AddWithValue("$key", key);
        var value = command.ExecuteScalar();
        return value is null or DBNull
            ? throw new InvalidOperationException($"meta {key} missing from snapshot")
            : (string)value;
    }

    public void Dispose()
    {
        _connection.Dispose();
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // A leftover temporary directory is harmless.
        }
        catch (UnauthorizedAccessException)
        {
            // A leftover temporary directory is harmless.
        }
    }

    private object? Scalar(string sql)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }
}

/// <summary>
/// Owned fixture adapter that holds a write-ahead-log writer connection open
/// so committed rows remain outside the main database file during capture.
/// </summary>
internal sealed class BoardWalFixture : IDisposable
{
    private readonly SqliteConnection _connection;

    public BoardWalFixture(string root, string markerKey, string markerValue)
    {
        var databasePath = FleetRoot.BoardPath(root);
        _connection = new SqliteConnection($"Data Source={databasePath};Pooling=False");
        try
        {
            _connection.Open();
            using var command = _connection.CreateCommand();
            command.CommandText =
                """
                PRAGMA journal_mode=WAL;
                PRAGMA wal_autocheckpoint=0;
                INSERT OR REPLACE INTO meta (key, value) VALUES ($key, $value);
                """;
            command.Parameters.AddWithValue("$key", markerKey);
            command.Parameters.AddWithValue("$value", markerValue);
            _ = command.ExecuteNonQuery();
        }
        catch
        {
            _connection.Dispose();
            throw;
        }
    }

    public void Dispose() => _connection.Dispose();
}

/// <summary>
/// Owned SQLite fixture probe that prepares a pooled board connection and
/// reports whether that connection is still open through the write-ahead-log
/// sidecar files the provider keeps until the last connection closes.
/// </summary>
internal sealed class BoardPoolFixture
{
    private readonly string _root;
    private readonly string _databasePath;

    public BoardPoolFixture(string root)
    {
        _root = root;
        _databasePath = FleetRoot.BoardPath(root);
    }

    public bool PreparedWithPooledConnection { get; private set; }

    public void PreparePooledWriteAheadLogBoard()
    {
        var factory = new FleetDbContextFactory(_root, create: true);
        factory.EnsureCreated();
        using (var database = factory.Create())
        {
            database.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL");
            database.SetMeta("once", "old");
            database.SaveChanges();
        }

        PreparedWithPooledConnection = HasPooledConnection();
    }

    public bool HasPooledConnection() =>
        File.Exists(_databasePath + "-wal") || File.Exists(_databasePath + "-shm");
}

/// <summary>
/// Owned fixture adapter for real SQLite contention tests. It configures the
/// rollback journal and holds an exclusive write lock on a board fixture so
/// snapshot tests exercise retry behavior against the real provider without
/// exposing provider connections or handles to test cases.
/// </summary>
internal sealed class BoardLockFixture
{
    private readonly string _connectionString;

    public BoardLockFixture(string root)
    {
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = FleetRoot.BoardPath(root),
            Mode = SqliteOpenMode.ReadWrite,
            DefaultTimeout = 0,
            Pooling = false,
        }.ToString();
        using var journal = new SqliteConnection(_connectionString);
        journal.Open();
        using var journalCommand = journal.CreateCommand();
        journalCommand.CommandText = "PRAGMA journal_mode=DELETE";
        _ = journalCommand.ExecuteScalar();
    }

    public IBoardLockLease AcquireExclusive()
    {
        var connection = new SqliteConnection(_connectionString);
        try
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "BEGIN EXCLUSIVE";
            _ = command.ExecuteNonQuery();
            return new BoardLockLease(connection);
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }
}

internal interface IBoardLockLease : IDisposable
{
    void Release();
}

internal sealed class BoardLockLease : IBoardLockLease
{
    private SqliteConnection? _connection;

    internal BoardLockLease(SqliteConnection connection) => _connection = connection;

    public void Release()
    {
        var connection = Interlocked.Exchange(ref _connection, null);
        connection?.Dispose();
    }

    public void Dispose() => Release();
}
