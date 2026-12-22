using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using OcFleet.Core;

namespace OcFleet.Tests;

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
