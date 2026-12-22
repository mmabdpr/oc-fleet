using Microsoft.Data.Sqlite;
using OcFleet.Core;

namespace OcFleet.Tests;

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
