using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace OcFleet.Core;

/// <summary>
/// Provides access to the board database without exposing how it is persisted.
/// </summary>
public interface IBoardStore
{
    string DatabasePath { get; }
    FleetDbContext Create();
    void EnsureCreated();
}

/// <summary>
/// SQLite-backed board store. Construction validates the existing board and
/// upgrades its schema; <see cref="IBoardStore.EnsureCreated"/> is only for
/// initializing a new board.
/// </summary>
public sealed class SqliteBoardStore : IBoardStore
{
    private readonly FleetDbContextFactory _factory;

    /// <summary>Opens the board database under a fleet root.</summary>
    /// <param name="root">The fleet root that owns the board database.</param>
    /// <param name="create">Whether the database may be created.</param>
    /// <param name="upgradeSchema">
    /// Whether opening applies the additive schema upgrade. The upgrade takes
    /// the database write lock, so a reader that must never wait on a writer
    /// opens with <see langword="false"/> after a writable open has already
    /// upgraded the board.
    /// </param>
    public SqliteBoardStore(string root, bool create = false, bool upgradeSchema = true)
    {
        _factory = new FleetDbContextFactory(root, create);
        if (upgradeSchema)
        {
            _factory.EnsureSchemaUpgraded();
        }
    }

    public string DatabasePath => _factory.DatabasePath;

    public FleetDbContext Create() => _factory.Create();

    public void EnsureCreated() => _factory.EnsureCreated();
}

/// <summary>
/// Creates a new board store for a root. Only the initializer needs to create
/// the database, so creation is a separate port from ordinary store access.
/// </summary>
public interface IBoardStoreFactory
{
    IBoardStore Create(string root);
}

public sealed class SqliteBoardStoreFactory : IBoardStoreFactory
{
    public IBoardStore Create(string root) => new SqliteBoardStore(root, create: true);
}

/// <summary>
/// Brings a staged board snapshot up to the current schema before a restore
/// swaps it into place.
/// </summary>
public interface IBackupStagedBoardMigrator
{
    void Migrate(string stagingRoot);
}

/// <summary>
/// SQLite-backed staged board migration.
/// </summary>
public sealed class SqliteBackupStagedBoardMigrator : IBackupStagedBoardMigrator
{
    public void Migrate(string stagingRoot) => SqliteBoardImportTarget.MigrateStagedBoard(stagingRoot);
}

/// <summary>
/// Releases pooled connections for a single board database so a restore or
/// temporary replacement can open the file fresh without affecting other roots.
/// </summary>
public interface IBoardConnectionPool
{
    void Clear(string root);
}

/// <summary>
/// SQLite-backed board connection pool cleanup. Clearing is scoped to the
/// board database under the supplied root.
/// </summary>
public sealed class SqliteBoardConnectionPool : IBoardConnectionPool
{
    public void Clear(string root)
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = FleetRoot.BoardPath(root),
            Mode = SqliteOpenMode.ReadWriteCreate,
            DefaultTimeout = 30,
            Pooling = true,
        }.ToString();
        using var connection = new SqliteConnection(connectionString);
        SqliteConnection.ClearPool(connection);
    }
}

/// <summary>
/// Detects whether a root has an initialized board without opening it.
/// </summary>
public interface IBoardProbe
{
    bool HasBoard(string root);
}

public sealed class SqliteBoardProbe(IFleetFileSystem files) : IBoardProbe
{
    private const int TransientReadRetryDelayMilliseconds = 50;

    private static readonly HashSet<int> TransientReadContentionHResults =
    [
        11,
        32,
        35,
        unchecked((int)0x80070020),
    ];

    public bool HasBoard(string root)
    {
        var path = FleetRoot.BoardPath(root);
        string? temporary = null;
        try
        {
            if (!files.FileExists(path) || files.GetFileLength(path) == 0) return false;
            var candidate = files.NewTemporaryPath("oc-fleet-board-probe-", string.Empty);
            files.CreatePrivateDirectory(candidate);
            temporary = candidate;
            var copy = Path.Combine(temporary, "board.sqlite3");
            files.WriteAllBytes(copy, ReadSnapshotFile(files, path));
            byte[]? wal = TryReadOptionalSnapshot(files, path + "-wal");
            if (wal is not null)
            {
                files.WriteAllBytes(copy + "-wal", wal);
            }

            var connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = copy,
                Mode = SqliteOpenMode.ReadWrite,
                Pooling = false,
            }.ToString();
            bool found;
            using (var connection = new SqliteConnection(connectionString))
            {
                connection.Open();
                using SqliteCommand command = connection.CreateCommand();
                command.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'tasks' LIMIT 1";
                found = command.ExecuteScalar() is not null;
            }

            var cleanup = temporary;
            temporary = null;
            files.DeleteDirectory(cleanup, recursive: true);
            return found;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (temporary is not null)
            {
                try
                {
                    files.DeleteDirectory(temporary, recursive: true);
                }
                catch
                {
                    // Cleanup must not mask the probe result or an earlier failure.
                }
            }
        }
    }

    private static byte[] ReadSnapshotFile(IFleetFileSystem files, string path)
    {
        try
        {
            return files.ReadAllBytesShared(path);
        }
        catch (IOException error) when (IsTransientReadContention(error))
        {
            Thread.Sleep(TransientReadRetryDelayMilliseconds);
            return files.ReadAllBytesShared(path);
        }
    }

    private static byte[]? TryReadOptionalSnapshot(IFleetFileSystem files, string path)
    {
        try
        {
            return files.ReadAllBytesShared(path);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (IOException error) when (IsTransientReadContention(error))
        {
            Thread.Sleep(TransientReadRetryDelayMilliseconds);
            return files.ReadAllBytesShared(path);
        }
    }

    private static bool IsTransientReadContention(IOException error) =>
        TransientReadContentionHResults.Contains(error.HResult);
}

/// <summary>
/// Opens a board for a root that is already known to be initialized.
/// </summary>
public interface IBoardSource
{
    FleetBoard Open(string root);
}

public sealed class SqliteBoardSource : IBoardSource
{
    private readonly IGit _git;
    private readonly IProcessRunner _processes;
    private readonly IDeliveryProcess _deliveryProcess;
    private readonly IFleetFileSystem _fileSystem;
    private readonly IClock _clock;
    private readonly Func<string, FleetConfig> _loadConfig;
    private readonly bool _upgradeSchema;
    private readonly IVmReceiptPin _receiptPin;

    public SqliteBoardSource(
        IGit git,
        IProcessRunner processes,
        IDeliveryProcess deliveryProcess,
        IFleetFileSystem fileSystem,
        IClock clock,
        Func<string, FleetConfig>? loadConfig = null,
        IVmReceiptPin? receiptPin = null)
        : this(git, processes, deliveryProcess, fileSystem, clock, loadConfig, upgradeSchema: true, receiptPin)
    {
    }

    private SqliteBoardSource(
        IGit git,
        IProcessRunner processes,
        IDeliveryProcess deliveryProcess,
        IFleetFileSystem fileSystem,
        IClock clock,
        Func<string, FleetConfig>? loadConfig,
        bool upgradeSchema,
        IVmReceiptPin? receiptPin)
    {
        _upgradeSchema = upgradeSchema;
        _loadConfig = loadConfig ?? (root => FleetConfig.Load(root, fileSystem));
        _receiptPin = receiptPin ?? new AbsentVmReceiptPin();
        _git = git;
        _processes = processes;
        _deliveryProcess = deliveryProcess;
        _fileSystem = fileSystem;
        _clock = clock;
    }

    /// <summary>
    /// A source over the same collaborators whose opens skip the schema
    /// upgrade (and so never take the database write lock). Use it only for a
    /// board a writable open has already upgraded.
    /// </summary>
    public SqliteBoardSource WithoutSchemaUpgrade() =>
        new(_git, _processes, _deliveryProcess, _fileSystem, _clock, _loadConfig, upgradeSchema: false, _receiptPin);

    public FleetBoard Open(string root)
    {
        var deliveries = new FleetDeliveries(root, _clock, _fileSystem);
        var store = new SqliteBoardStore(root, upgradeSchema: _upgradeSchema);
        return new(
            root,
            store,
            _clock,
            _loadConfig(root),
            new FileSystemAttachmentStore(root),
            _deliveryProcess,
            _processes,
            new DeliveryQueryHandler(deliveries),
            new DeliveryStateCommandHandler(deliveries),
            _git,
            _fileSystem,
            _receiptPin,
            new SqliteReceiptPreflightQuery(store.DatabasePath));
    }
}


internal interface IMonotonicClock
{
    TimeSpan Elapsed { get; }
}

internal sealed class SystemMonotonicClock : IMonotonicClock
{
    private readonly long _startedAt = Stopwatch.GetTimestamp();

    public TimeSpan Elapsed => Stopwatch.GetElapsedTime(_startedAt);
}

/// <summary>
/// Captures a consistent snapshot of the board database through SQLite's backup
/// API, then removes live coordination fields (owners, leases, sessions, and
/// worktree paths) from the snapshot copy. The source database is opened
/// read-only and is never modified.
/// </summary>
public sealed class SqliteBoardSnapshotPort : IBoardSnapshotPort
{
    private const int DefaultSnapshotBusyTimeoutSeconds = 30;
    private const int SharedReadOnlyBusyTimeoutSeconds = 5;
    private static readonly TimeSpan BackupRetryDelay = TimeSpan.FromMilliseconds(25);

    private readonly IBackupFileSystem _files;
    private readonly IClock _clock;
    private readonly IMonotonicClock _monotonicClock;
    private readonly int _busyTimeoutSeconds;

    public SqliteBoardSnapshotPort()
        : this(
            new SystemBackupFileSystem(),
            new SystemClock(),
            DefaultSnapshotBusyTimeoutSeconds,
            new SystemMonotonicClock())
    {
    }

    internal SqliteBoardSnapshotPort(IBackupFileSystem files, IClock clock, int busyTimeoutSeconds)
        : this(files, clock, busyTimeoutSeconds, new SystemMonotonicClock())
    {
    }

    internal SqliteBoardSnapshotPort(
        IBackupFileSystem files,
        IClock clock,
        int busyTimeoutSeconds,
        IMonotonicClock monotonicClock)
    {
        _files = files;
        _clock = clock;
        _busyTimeoutSeconds = busyTimeoutSeconds;
        _monotonicClock = monotonicClock;
    }

    private static readonly string[] SensitiveEventKeys =
    [
        "session",
        "session_id",
        "owner",
        "owner_session",
        "lease_until",
        "worktree",
        "worktree_path",
    ];

    public byte[] Capture(string root)
    {
        var sourcePath = FleetRoot.BoardPath(root);
        if (!_files.FileExists(sourcePath))
        {
            throw new FleetException(
                $"no fleet board at {sourcePath}; run `fleetctl init`",
                "not_initialized");
        }

        try
        {
            return FleetBoard.WriteWithRetry(_clock, () => CaptureAttempt(sourcePath));
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            throw new FleetException(
                $"cannot snapshot board: {exception.Message}",
                "backup_snapshot_failed");
        }
    }

    private byte[] CaptureAttempt(string sourcePath)
    {
        var temporary = _files.NewTemporaryPath("oc-fleet-snapshot-", ".sqlite3");
        try
        {
            CopySnapshot(sourcePath, temporary);
            SanitizeSnapshot(temporary, _busyTimeoutSeconds);
            return _files.ReadAllBytes(temporary);
        }
        finally
        {
            _files.DeleteFile(temporary);
        }
    }

    private void CopySnapshot(string sourcePath, string destinationPath)
    {
        var sourceConnectionString = ReadOnlyConnectionString(sourcePath, _busyTimeoutSeconds);
        var destinationConnectionString = new SqliteConnectionStringBuilder
        {
            DataSource = destinationPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            DefaultTimeout = _busyTimeoutSeconds,
            Pooling = false,
        }.ToString();
        using var source = new SqliteConnection(sourceConnectionString);
        source.Open();
        using var destination = new SqliteConnection(destinationConnectionString);
        destination.Open();
        CopyDatabaseWithBoundedWait(source, destination);
    }

    private void CopyDatabaseWithBoundedWait(SqliteConnection source, SqliteConnection destination)
    {
        if (_busyTimeoutSeconds <= 0)
        {
            source.BackupDatabase(destination);
            return;
        }

        var timeout = TimeSpan.FromSeconds(_busyTimeoutSeconds);
        TimeSpan startedAt = _monotonicClock.Elapsed;
        SqliteException? lastLock = null;
        while (true)
        {
            if (_monotonicClock.Elapsed - startedAt >= timeout)
            {
                throw BackupTimeout(lastLock);
            }

            try
            {
                source.BackupDatabase(destination);
                return;
            }
            catch (SqliteException exception) when (IsBusy(exception))
            {
                lastLock = exception;
                TimeSpan remaining = timeout - (_monotonicClock.Elapsed - startedAt);
                var delay = TimeSpan.FromTicks(Math.Clamp(remaining.Ticks, 0, BackupRetryDelay.Ticks));
                _clock.Sleep(delay);
            }
        }
    }

    private TimeoutException BackupTimeout(SqliteException? lastLock) =>
        lastLock is null
            ? new TimeoutException(
                $"SQLite backup timed out before the first attempt past the {_busyTimeoutSeconds}s timeout")
            : new TimeoutException(
                $"SQLite backup stayed locked past the {_busyTimeoutSeconds}s timeout: {lastLock.Message}",
                lastLock);

    private static bool IsBusy(SqliteException exception) => exception.SqliteErrorCode is 5 or 6;

    private static void SanitizeSnapshot(string path, int busyTimeoutSeconds)
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWrite,
            DefaultTimeout = busyTimeoutSeconds,
            Pooling = false,
        }.ToString();
        using var connection = new SqliteConnection(connectionString);
        connection.Open();
        Execute(connection, null, "PRAGMA journal_mode=DELETE");
        var sensitiveValues = new HashSet<string>(StringComparer.Ordinal);
        CollectValues(
            connection,
            "SELECT owner FROM tasks UNION ALL SELECT owner_session FROM tasks UNION ALL SELECT session FROM reviews UNION ALL SELECT session FROM verifications",
            sensitiveValues);
        using (SqliteTransaction transaction = connection.BeginTransaction())
        {
            Execute(
                connection,
                transaction,
                "UPDATE tasks SET owner = NULL, owner_session = NULL, lease_until = NULL, worktree = NULL");
            Execute(connection, transaction, "UPDATE reviews SET session = NULL");
            Execute(connection, transaction, "UPDATE verifications SET session = NULL");
            SanitizeEvents(connection, transaction, sensitiveValues);
            // Exporting a board that predates run receipts must still produce a current archive.
            // The table is added only to this private snapshot, never to the live board.
            Execute(connection, transaction, VmReceiptRows.CreateTableSql);
            transaction.Commit();
        }

        Execute(connection, null, "VACUUM");
    }

    private static void CollectValues(
        SqliteConnection connection,
        string sql,
        HashSet<string> values)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        using SqliteDataReader reader = command.ExecuteReader();
        while (reader.Read())
        {
            if (!reader.IsDBNull(0))
            {
                values.Add(reader.GetString(0));
            }
        }
    }

    private static readonly string[] OwnerBearingEventKinds =
    [
        "claimed",
        "promoted",
        "claim_reverted",
        "promotion_reverted",
        "promotion_blocked",
        "worktree_ready",
    ];

    private static void SanitizeEvents(
        SqliteConnection connection,
        SqliteTransaction transaction,
        HashSet<string> sensitiveValues)
    {
        var rows = new List<(long Id, string Kind, string? Actor, string Data)>();
        using (SqliteCommand select = connection.CreateCommand())
        {
            select.Transaction = transaction;
            select.CommandText = "SELECT id, kind, actor, data FROM events";
            using SqliteDataReader reader = select.ExecuteReader();
            while (reader.Read())
            {
                rows.Add((
                    reader.GetInt64(0),
                    reader.GetString(1),
                    reader.IsDBNull(2) ? null : reader.GetString(2),
                    reader.GetString(3)));
            }
        }

        // Owner identifiers and session handles live only in the coordination
        // columns of tasks, reviews, and verifications after sanitization, but
        // history rows keep the owner string they were recorded with. Collect
        // those historical actors before scrubbing so cleared owners do not
        // survive in event actor columns.
        foreach ((long Id, string Kind, string? Actor, string Data) row in rows)
        {
            if (row.Actor is not null && OwnerBearingEventKinds.Contains(row.Kind, StringComparer.Ordinal))
            {
                _ = sensitiveValues.Add(row.Actor);
            }
        }

        foreach ((long Id, string Kind, string? Actor, string Data) row in rows)
        {
            var sanitizedActor = row.Actor is not null && sensitiveValues.Contains(row.Actor) ? null : row.Actor;
            using SqliteCommand update = connection.CreateCommand();
            update.Transaction = transaction;
            update.CommandText = "UPDATE events SET actor = $actor, data = $data WHERE id = $id";
            update.Parameters.AddWithValue("$actor", (object?)sanitizedActor ?? DBNull.Value);
            update.Parameters.AddWithValue("$data", SanitizeEventData(row.Data));
            update.Parameters.AddWithValue("$id", row.Id);
            _ = update.ExecuteNonQuery();
        }
    }

    private static string SanitizeEventData(string json)
    {
        try
        {
            var node = JsonNode.Parse(json);
            if (node is not JsonObject root)
            {
                return "{}";
            }

            RemoveSensitiveProperties(root);
            return root.ToJsonString(FleetJson.Options);
        }
        catch (JsonException)
        {
            return "{}";
        }
    }

    private static void RemoveSensitiveProperties(JsonObject item)
    {
        foreach (KeyValuePair<string, JsonNode?> property in item.ToList())
        {
            if (SensitiveEventKeys.Contains(property.Key, StringComparer.OrdinalIgnoreCase))
            {
                _ = item.Remove(property.Key);
                continue;
            }

            if (property.Value is JsonObject child)
            {
                RemoveSensitiveProperties(child);
            }
            else if (property.Value is JsonArray array)
            {
                RemoveSensitiveArrayProperties(array);
            }
        }
    }

    private static void RemoveSensitiveArrayProperties(JsonArray array)
    {
        foreach (JsonNode? element in array)
        {
            if (element is JsonObject childObject)
            {
                RemoveSensitiveProperties(childObject);
            }
        }
    }

    internal static string ReadOnlyConnectionString(
        string path,
        int busyTimeoutSeconds = SharedReadOnlyBusyTimeoutSeconds) =>
        new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
            DefaultTimeout = busyTimeoutSeconds,
        }.ToString();

    private static void Execute(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string sql)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        _ = command.ExecuteNonQuery();
    }
}

/// <summary>
/// Reads every attachment record and its bytes through the existing attachment
/// store, verifying the expected storage path, byte size, and SHA-256 digest.
/// </summary>
public sealed class SqliteBackupAttachmentReader : IBackupAttachmentReader
{
    private readonly IBackupFileSystem _files;

    public SqliteBackupAttachmentReader()
        : this(new SystemBackupFileSystem())
    {
    }

    internal SqliteBackupAttachmentReader(IBackupFileSystem files) => _files = files;

    public IReadOnlyList<BackupArchiveEntry> ReadAll(string root, byte[] snapshot)
    {
        var temporary = _files.NewTemporaryPath("oc-fleet-attachments-", ".sqlite3");
        try
        {
            _files.WriteAllBytes(temporary, snapshot);
            using FleetDbContext database = OpenReadOnly(temporary);
            return FleetBoard.ReadAllAttachmentEntries(
                database,
                new FileSystemAttachmentStore(root));
        }
        finally
        {
            _files.DeleteFile(temporary);
        }
    }

    private static FleetDbContext OpenReadOnly(string path)
    {
        var connectionString = SqliteBoardSnapshotPort.ReadOnlyConnectionString(path);
        DbContextOptions<FleetDbContext> options = new DbContextOptionsBuilder<FleetDbContext>()
            .UseSqlite(connectionString)
            .Options;
        return new FleetDbContext(options);
    }
}

/// <summary>
/// Cross-process lock for imports into a root. Lock directories and marker
/// files live under the temporary directory and are never created inside the
/// target root. Marker files are intentionally not unlinked on release: every
/// process serializes on the same stable path, stale empty markers are
/// harmless, and unlinking would reintroduce an inode race with a concurrent
/// acquirer.
/// </summary>
public sealed class FileBackupLock : IBackupLock
{
    private readonly IFleetFileSystem _files;
    private readonly string _lockDirectory;
    private readonly bool _caseInsensitive;

    public FileBackupLock(IFleetFileSystem files)
        : this(files, FleetRoot.BackupLockDirectory, FleetRoot.CaseInsensitivePaths)
    {
    }

    internal FileBackupLock(IFleetFileSystem files, string lockDirectory)
        : this(files, lockDirectory, FleetRoot.CaseInsensitivePaths)
    {
    }

    internal FileBackupLock(IFleetFileSystem files, string lockDirectory, bool caseInsensitive)
    {
        _files = files;
        _lockDirectory = lockDirectory;
        _caseInsensitive = caseInsensitive;
    }

    public IDisposable Acquire(string root)
    {
        var lockPath = FleetRoot.BackupLockPath(root, _lockDirectory, _caseInsensitive);
        try
        {
            _files.CreatePrivateDirectory(_lockDirectory);
            Stream handle = _files.OpenExclusive(lockPath);
            return new Held(handle);
        }
        catch (IOException exception)
        {
            throw new FleetException($"backup lock is already held: {exception.Message}", "backup_locked");
        }
    }

    private sealed class Held(Stream handle) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            handle.Dispose();
        }
    }
}

/// <summary>
/// Read-only validation of the extracted staging tree. The SQLite snapshot is
/// opened read-only and checked for integrity, required tables, schema version,
/// and attachment rows aligned with the validated archive entries and staged
/// attachment files. It never mutates staging or the target.
/// </summary>
public sealed class SqliteBackupStagedBoardValidator : IBackupStagedBoardValidator
{
    private static readonly string[] RequiredTables =
        ["meta", "tasks", "deps", "events", "reviews", "verifications", "assumptions", VmReceiptRows.Table];

    private static readonly (string Table, string[] Columns)[] RequiredColumns =
    [
        ("meta", ["key", "value"]),
        (
            "tasks",
            [
                "id",
                "title",
                "body",
                "status",
                "priority",
                "size",
                "risk",
                "review_count",
                "verify_required",
                "iteration",
                "acceptance",
                "touches",
                "parent_id",
                "owner",
                "owner_session",
                "lease_until",
                "worktree",
                "branch",
                "head_sha",
                "checkpoint",
                "attempts",
                "blocked_reason",
                "integrated_at",
                "integration_sha",
                "created_at",
                "updated_at",
                "completed_at",
            ]
        ),
        ("deps", ["task_id", "depends_on"]),
        ("events", ["id", "task_id", "at", "kind", "actor", "data"]),
        (
            "reviews",
            [
                "id",
                "task_id",
                "at",
                "model_family",
                "model_id",
                "verdict",
                "summary",
                "findings",
                "session",
                "head_sha",
            ]
        ),
        ("verifications", ["id", "task_id", "at", "status", "evidence", "session", "head_sha"]),
        ("assumptions", ["id", "task_id", "at", "text", "rationale", "reversible", "status"]),
    ];

    private static readonly string[] RequiredAttachmentColumns =
    [
        "id",
        "task_id",
        "original_file_name",
        "display_name",
        "media_type",
        "byte_size",
        "sha256",
        "created_at",
        "storage_path",
    ];

    private static readonly (string Name, string Type, bool NotNull, long PrimaryKey)[] RequiredReceiptColumns =
    [
        ("attachment_id", "TEXT", true, 1),
        ("task_id", "TEXT", true, 0),
        ("artifact_name", "TEXT", true, 0),
        ("head_sha", "TEXT", true, 0),
        ("receipt", "BLOB", true, 0),
        ("signature", "BLOB", true, 0),
        ("selection", "BLOB", true, 0),
    ];

    private readonly IBackupFileSystem _files;
    private readonly IVmReceiptPin _receiptPin;

    public SqliteBackupStagedBoardValidator()
        : this(new SystemBackupFileSystem())
    {
    }

    public SqliteBackupStagedBoardValidator(IFleetFileSystem files)
        : this(new SystemBackupFileSystem(files))
    {
    }

    public SqliteBackupStagedBoardValidator(IFleetFileSystem files, IVmReceiptPin receiptPin)
        : this(new SystemBackupFileSystem(files), receiptPin)
    {
    }

    internal SqliteBackupStagedBoardValidator(IBackupFileSystem files)
        : this(files, new AbsentVmReceiptPin())
    {
    }

    private SqliteBackupStagedBoardValidator(IBackupFileSystem files, IVmReceiptPin receiptPin)
    {
        _files = files;
        _receiptPin = receiptPin;
    }

    public void Validate(string stagingRoot, BackupImportPlan plan) =>
        ValidateTree(_files, stagingRoot, plan, _receiptPin);

    internal static void ValidateTree(
        IBackupFileSystem files,
        string stagingRoot,
        BackupImportPlan plan,
        IVmReceiptPin receiptPin)
    {
        if (string.IsNullOrWhiteSpace(stagingRoot))
        {
            throw new FleetException("staging root is required", "invalid_params");
        }

        var boardPath = Path.Combine(stagingRoot, FleetBackupFormat.BoardSnapshotPath);
        if (!files.FileExists(boardPath))
        {
            throw InvalidBoard("staged board snapshot is missing");
        }

        try
        {
            var connectionString = SqliteBoardSnapshotPort.ReadOnlyConnectionString(boardPath);
            using var connection = new SqliteConnection(connectionString);
            connection.Open();
            ValidateIntegrity(connection);
            HashSet<string> tables = ReadTables(connection);
            foreach (var table in RequiredTables)
            {
                if (!tables.Contains(table))
                {
                    throw InvalidBoard($"staged board is missing table {table}");
                }
            }

            foreach ((string Table, string[] Columns) requirement in RequiredColumns)
            {
                ValidateRequiredColumns(connection, requirement.Table, requirement.Columns);
            }

            var schema = ReadSchemaVersion(connection);
            if (schema > FleetInitializer.SchemaVersion)
            {
                throw new FleetException(
                    $"backup board schema {schema} is newer than supported schema {FleetInitializer.SchemaVersion}",
                    "unsupported_board_schema");
            }

            DependencyEdgeReader.EnsureAcyclic(connection);

            BackupArchiveEntry[] attachments = plan.Entries
                .Where(static entry => BackupPaths.IsAttachmentEntryPath(entry.Path))
                .ToArray();
            if (!tables.Contains("attachments"))
            {
                if (attachments.Length > 0)
                {
                    throw InvalidAttachment("archive contains attachments but the staged board has no attachments table");
                }
            }
            else
            {
                ValidateRequiredColumns(connection, "attachments", RequiredAttachmentColumns);
                ValidateAttachmentRows(files, connection, stagingRoot, attachments);
            }

            ValidateRequiredReceiptColumns(connection);
            ValidateReceiptRows(connection, attachments, receiptPin);
        }
        catch (SqliteException exception)
        {
            throw InvalidBoard($"staged board database is invalid: {exception.Message}");
        }
    }

    private static void ValidateRequiredColumns(
        SqliteConnection connection,
        string table,
        IReadOnlyList<string> required)
    {
        HashSet<string> columns = ReadColumns(connection, table);
        foreach (var column in required)
        {
            if (!columns.Contains(column))
            {
                throw InvalidBoard($"staged board table {table} is missing column {column}");
            }
        }
    }

    private static HashSet<string> ReadColumns(SqliteConnection connection, string table)
    {
        var columns = new HashSet<string>(StringComparer.Ordinal);
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = $"PRAGMA table_info(\"{table}\")";
        using SqliteDataReader reader = command.ExecuteReader();
        while (reader.Read())
        {
            _ = columns.Add(reader.GetString(1));
        }

        return columns;
    }

    private static void ValidateRequiredReceiptColumns(SqliteConnection connection)
    {
        Dictionary<string, (string Type, bool NotNull, long PrimaryKey)> columns =
            ReadTableColumns(connection, VmReceiptRows.Table);
        foreach ((string name, string type, bool notNull, long primaryKey) in RequiredReceiptColumns)
        {
            if (!columns.TryGetValue(name, out (string Type, bool NotNull, long PrimaryKey) actual))
            {
                throw InvalidBoard($"staged board table {VmReceiptRows.Table} is missing column {name}");
            }

            if (!string.Equals(actual.Type, type, StringComparison.OrdinalIgnoreCase)
                || actual.NotNull != notNull
                || actual.PrimaryKey != primaryKey)
            {
                throw InvalidBoard($"staged board table {VmReceiptRows.Table} has an invalid definition for column {name}");
            }
        }

        if (columns.Count != RequiredReceiptColumns.Length)
        {
            throw InvalidBoard($"staged board table {VmReceiptRows.Table} has an unexpected column");
        }

        ValidateReceiptTableDefinition(connection);
        ValidateReceiptIndexes(connection);
    }

    // PRAGMA table_info ignores CHECK, UNIQUE, and generated constraints, so the canonical
    // CREATE TABLE text and index list are checked before a restored table replaces a board.
    private static void ValidateReceiptTableDefinition(SqliteConnection connection)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText =
            "SELECT coalesce(sql, '') FROM sqlite_master WHERE type = 'table' AND name = $table COLLATE NOCASE";
        _ = command.Parameters.Add("$table", SqliteType.Text).Value = VmReceiptRows.Table;
        var sql = (string)command.ExecuteScalar()!;
        if (!string.Equals(
                NormalizeSql(sql),
                NormalizeSql(VmReceiptRows.CanonicalTableSql),
                StringComparison.Ordinal))
        {
            throw InvalidBoard($"staged board table {VmReceiptRows.Table} has an unexpected definition");
        }
    }

    private static void ValidateReceiptIndexes(SqliteConnection connection)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = $"PRAGMA index_list(\"{VmReceiptRows.Table}\")";
        using SqliteDataReader reader = command.ExecuteReader();
        var indexes = 0;
        while (reader.Read())
        {
            indexes++;
        }

        if (indexes != 1)
        {
            throw InvalidBoard($"staged board table {VmReceiptRows.Table} has an unexpected index");
        }
    }

    private static string NormalizeSql(string sql) =>
        string.Join(' ', sql.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant();

    private static Dictionary<string, (string Type, bool NotNull, long PrimaryKey)> ReadTableColumns(
        SqliteConnection connection,
        string table)
    {
        var columns = new Dictionary<string, (string Type, bool NotNull, long PrimaryKey)>(StringComparer.Ordinal);
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = $"PRAGMA table_xinfo(\"{table}\")";
        using SqliteDataReader reader = command.ExecuteReader();
        while (reader.Read())
        {
            if (reader.GetInt64(6) != 0)
            {
                throw InvalidBoard($"staged board table {table} has a hidden or generated column");
            }

            columns[reader.GetString(1)] = (
                reader.GetString(2),
                reader.GetInt64(3) != 0,
                reader.GetInt64(5));
        }

        return columns;
    }

    private static void ValidateIntegrity(SqliteConnection connection)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "PRAGMA quick_check";
        var result = command.ExecuteScalar() as string;
        if (!string.Equals(result, "ok", StringComparison.Ordinal))
        {
            throw InvalidBoard("staged board failed its integrity check");
        }
    }

    // SQLite names ignore case, so the lookup does too. A view could stand in for a validated table
    // and a trigger could change validated rows during the migration, so a board holds neither.
    private static HashSet<string> ReadTables(SqliteConnection connection)
    {
        var tables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT type, name FROM sqlite_master WHERE type IN ('table', 'view', 'trigger')";
        using SqliteDataReader reader = command.ExecuteReader();
        while (reader.Read())
        {
            var type = reader.GetString(0);
            if (!string.Equals(type, "table", StringComparison.Ordinal))
            {
                throw InvalidBoard($"staged board must not contain the {type} {reader.GetString(1)}");
            }

            _ = tables.Add(reader.GetString(1));
        }

        return tables;
    }

    private static int ReadSchemaVersion(SqliteConnection connection)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM meta WHERE key = 'schema'";
        var raw = command.ExecuteScalar() as string;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return 0;
        }

        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var version) || version < 0)
        {
            throw InvalidBoard("staged board schema value is invalid");
        }

        return version;
    }

    private static void ValidateAttachmentRows(
        IBackupFileSystem files,
        SqliteConnection connection,
        string stagingRoot,
        IReadOnlyList<BackupArchiveEntry> attachments)
    {
        var expected = attachments.ToDictionary(static entry => entry.Path, StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText =
            "SELECT id, task_id, byte_size, sha256, storage_path FROM attachments ORDER BY task_id, id";
        try
        {
            using SqliteDataReader reader = command.ExecuteReader();
            while (reader.Read())
            {
                ValidateAttachmentRow(reader, expected, seen, files, stagingRoot);
            }
        }
        catch (InvalidCastException exception)
        {
            throw InvalidAttachment($"attachment row has an invalid field type: {exception.Message}");
        }

        if (seen.Count != expected.Count)
        {
            var missing = expected.Keys.First(path => !seen.Contains(path));
            throw InvalidAttachment($"staged board has no row for attachment {missing}");
        }
    }

    private static void ValidateAttachmentRow(
        SqliteDataReader reader,
        Dictionary<string, BackupArchiveEntry> expected,
        HashSet<string> seen,
        IBackupFileSystem files,
        string stagingRoot)
    {
        (var id, var taskId, var byteSize, var sha256, var storagePath) = ReadAttachmentRow(reader);
        ValidateAttachmentIdentity(id, taskId, storagePath);
        var archivePath = BackupPaths.AttachmentEntryPath(taskId, id);
        if (!expected.TryGetValue(archivePath, out BackupArchiveEntry? entry))
        {
            throw InvalidAttachment($"staged board references missing attachment {archivePath}");
        }

        _ = seen.Add(archivePath);
        ValidateAttachmentContent(files, stagingRoot, taskId, id, archivePath, entry, byteSize, sha256);
    }

    // Runs after the attachment rows are validated, so each archive entry holds the exact bytes of
    // the attachment row it belongs to.
    private static void ValidateReceiptRows(
        SqliteConnection connection,
        IReadOnlyList<BackupArchiveEntry> attachments,
        IVmReceiptPin receiptPin)
    {
        Dictionary<string, byte[]> contents = attachments.ToDictionary(
            static entry => entry.Path,
            static entry => entry.Content,
            StringComparer.Ordinal);
        List<StoredVmReceipt> rows = ReadReceiptRows(connection);
        using SqliteCommand ownerCommand = connection.CreateCommand();
        ownerCommand.CommandText = "SELECT 1 FROM tasks WHERE id = $taskId COLLATE BINARY";
        SqliteParameter taskId = ownerCommand.Parameters.Add("$taskId", SqliteType.Text);
        foreach (StoredVmReceipt row in rows)
        {
            if (!AttachmentRules.IsSafeSegment(row.TaskId)
                || !AttachmentRules.IsSafeSegment(row.AttachmentId)
                || !contents.TryGetValue(BackupPaths.AttachmentEntryPath(row.TaskId, row.AttachmentId), out var content))
            {
                throw InvalidAttachment("receipt row does not belong to an attachment of its task");
            }

            if (!HasStagedTask(ownerCommand, taskId, row.TaskId))
            {
                throw InvalidAttachment("receipt row names a task that is missing from the staged board");
            }

            VmReceiptRows.Require(row, content, receiptPin);
        }
    }

    private static List<StoredVmReceipt> ReadReceiptRows(SqliteConnection connection)
    {
        var rows = new List<StoredVmReceipt>();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = VmReceiptRows.SelectSql;
        using SqliteDataReader reader = command.ExecuteReader();
        while (reader.Read())
        {
            rows.Add(ReadReceiptRow(reader));
        }

        return rows;
    }

    private static bool HasStagedTask(SqliteCommand command, SqliteParameter taskId, string id)
    {
        taskId.Value = id;
        return command.ExecuteScalar() is not null;
    }

    private static StoredVmReceipt ReadReceiptRow(SqliteDataReader reader) =>
        reader.GetValue(0) is string id
        && reader.GetValue(1) is string taskId
        && reader.GetValue(2) is string artifactName
        && reader.GetValue(3) is string headSha
        && reader.GetValue(4) is byte[] receipt
        && reader.GetValue(5) is byte[] signature
        && reader.GetValue(6) is byte[] selection
            ? new StoredVmReceipt(id, taskId, artifactName, headSha, receipt, signature, selection)
            : throw InvalidAttachment("receipt row has a missing or mistyped field");

    private static (string Id, string TaskId, long ByteSize, string Sha256, string StoragePath) ReadAttachmentRow(
        SqliteDataReader reader)
    {
        if (reader.IsDBNull(0)
            || reader.IsDBNull(1)
            || reader.IsDBNull(2)
            || reader.IsDBNull(3)
            || reader.IsDBNull(4))
        {
            throw InvalidAttachment("attachment row is missing required fields");
        }

        return (
            (string)reader.GetValue(0),
            (string)reader.GetValue(1),
            (long)reader.GetValue(2),
            (string)reader.GetValue(3),
            (string)reader.GetValue(4));
    }

    private static void ValidateAttachmentIdentity(string id, string taskId, string storagePath)
    {
        if (!AttachmentRules.IsSafeSegment(taskId))
        {
            throw InvalidAttachment("attachment row has an invalid task id");
        }

        if (!AttachmentRules.IsSafeSegment(id))
        {
            throw InvalidAttachment("attachment row has an invalid attachment id");
        }

        if (!string.Equals(storagePath, AttachmentRules.StoragePath(taskId, id), StringComparison.Ordinal))
        {
            throw InvalidAttachment($"attachment {id} has an unexpected storage path");
        }
    }

    private static void ValidateAttachmentContent(
        IBackupFileSystem files,
        string stagingRoot,
        string taskId,
        string id,
        string archivePath,
        BackupArchiveEntry entry,
        long byteSize,
        string sha256)
    {
        if (byteSize != entry.Content.LongLength)
        {
            throw InvalidAttachment($"attachment {archivePath} size does not match its database row");
        }

        if (!string.Equals(sha256, AttachmentRules.ComputeSha256(entry.Content), StringComparison.Ordinal))
        {
            throw InvalidAttachment($"attachment {archivePath} checksum does not match its database row");
        }

        var stagedPath = Path.Combine(stagingRoot, "attachments", taskId, id);
        if (!files.FileExists(stagedPath))
        {
            throw InvalidAttachment($"staged attachment is missing: {archivePath}");
        }

        if (!files.ReadAllBytes(stagedPath).AsSpan().SequenceEqual(entry.Content))
        {
            throw InvalidAttachment($"staged attachment bytes do not match the archive: {archivePath}");
        }
    }

    private static FleetException InvalidBoard(string message) =>
        new(message, "invalid_backup_board");

    private static FleetException InvalidAttachment(string message) =>
        new(message, "invalid_backup_attachment");
}

/// <summary>
/// Target adapter for import. Inspection is read-only; apply migrates the
/// staged board (attachments schema, schema marker, and active lease reset)
/// and moves validated staged artifacts into place, rolling back every moved
/// artifact and created directory when a move fails.
/// </summary>
public sealed class SqliteBoardImportTarget : IBoardImportTarget, IBackupRestoreRecovery
{
    private const string CreateAttachmentsTableSql =
        """
        CREATE TABLE IF NOT EXISTS "attachments" (
            "id" TEXT NOT NULL CONSTRAINT "PK_attachments" PRIMARY KEY,
            "task_id" TEXT NOT NULL,
            "original_file_name" TEXT NOT NULL,
            "display_name" TEXT NOT NULL,
            "media_type" TEXT NOT NULL,
            "byte_size" INTEGER NOT NULL,
            "sha256" TEXT NOT NULL,
            "created_at" TEXT NOT NULL,
            "storage_path" TEXT NOT NULL
        )
        """;

    private const string CreateAttachmentsIndexSql =
        """CREATE INDEX IF NOT EXISTS "idx_attachments_task" ON "attachments" ("task_id")""";

    private const string ResetClaimsSql =
        """
        UPDATE tasks SET status = 'ready' WHERE status = 'doing';
        UPDATE tasks SET owner = NULL, owner_session = NULL, lease_until = NULL, worktree = NULL;
        UPDATE reviews SET session = NULL;
        UPDATE verifications SET session = NULL
        """;

    private readonly IBackupFileSystem _files;
    private readonly IBackupRestoreRecovery? _recovery;

    public SqliteBoardImportTarget()
        : this(new SystemBackupFileSystem(), null)
    {
    }

    public SqliteBoardImportTarget(IFleetFileSystem files)
        : this(new SystemBackupFileSystem(files), null)
    {
    }

    public SqliteBoardImportTarget(IFleetFileSystem files, IBackupRestoreRecovery recovery)
        : this(new SystemBackupFileSystem(files), recovery)
    {
    }

    internal SqliteBoardImportTarget(IBackupFileSystem files)
        : this(files, null)
    {
    }

    internal SqliteBoardImportTarget(IBackupFileSystem files, IBackupRestoreRecovery? recovery)
    {
        _files = files;
        _recovery = recovery;
    }

    public void RecoverInterruptedRestore(string root) =>
        _recovery?.RecoverInterruptedRestore(root);

    public BackupImportTargetState Inspect(string root)
    {
        var boardExists = _files.FileExists(FleetRoot.BoardPath(root));
        var attachmentsDirectory = Path.Combine(root, FleetRoot.FleetDir, AttachmentRules.DirectoryName);
        var attachmentsExist = _files.DirectoryExists(attachmentsDirectory)
                               && _files.GetFileSystemEntries(attachmentsDirectory).Count > 0;
        var durableStateExists = FleetBackupFormat.DurableFiles.Any(name =>
                                     _files.FileExists(TargetPath(root, name)))
                                 || _files.FileExists(FleetRoot.ConfigPath(root));
        return new BackupImportTargetState
        {
            BoardExists = boardExists,
            AttachmentsExist = attachmentsExist,
            DurableStateExists = durableStateExists,
        };
    }

    public void Apply(string root, string stagingRoot, BackupImportPlan plan)
    {
        if (!Inspect(root).IsEmpty)
        {
            throw new FleetException(
                "target fleet root is not empty; replace mode is not supported",
                "target_not_empty");
        }

        var moves = new List<(string Source, string Destination)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (BackupArchiveEntry entry in plan.Entries)
        {
            var path = BackupPaths.RequireAllowedEntryPath(entry.Path, plan.Manifest.IncludesConfig);
            if (!seen.Add(path))
            {
                throw new FleetException($"duplicate backup entry: {path}", "invalid_backup_entry");
            }

            var source = BackupPathResolver.RequireContainedPath(stagingRoot, path);
            if (!_files.FileExists(source))
            {
                throw new FleetException($"staged backup entry is missing: {path}", "backup_import_failed");
            }

            var destination = BackupPathResolver.RequireContainedPath(Path.Combine(root, FleetRoot.FleetDir), path);
            moves.Add((source, destination));
        }

        MigrateStagedBoard(stagingRoot);
        var moved = new List<string>();
        var createdDirectories = new List<string>();
        try
        {
            foreach ((string Source, string Destination) move in moves)
            {
                if (_files.FileExists(move.Destination) || _files.DirectoryExists(move.Destination))
                {
                    throw new IOException($"import destination already exists: {move.Destination}");
                }

                EnsureDirectory(Path.GetDirectoryName(move.Destination)!, createdDirectories);
                _files.Move(move.Source, move.Destination);
                moved.Add(move.Destination);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Rollback(moved, createdDirectories);
            throw new FleetException($"cannot apply backup import: {exception.Message}", "backup_import_failed");
        }
    }

    private void EnsureDirectory(string directory, List<string> createdDirectories)
    {
        var parent = Path.GetDirectoryName(directory);
        if (parent is not null && !_files.DirectoryExists(parent))
        {
            EnsureDirectory(parent, createdDirectories);
        }

        if (!_files.DirectoryExists(directory))
        {
            _files.CreateDirectory(directory);
            createdDirectories.Add(directory);
        }
    }

    private void Rollback(List<string> moved, List<string> createdDirectories)
    {
        foreach (var destination in moved)
        {
            TryDeleteFile(destination);
        }

        for (var index = createdDirectories.Count - 1; index >= 0; index--)
        {
            TryDeleteDirectory(createdDirectories[index]);
        }
    }

    private void TryDeleteFile(string destination)
    {
        try
        {
            _files.DeleteFile(destination);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Rollback is best effort and must not mask the original apply failure.
        }
    }

    private void TryDeleteDirectory(string destination)
    {
        try
        {
            _files.DeleteEmptyDirectory(destination);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Rollback is best effort and must not mask the original apply failure.
            // Empty-only deletion removes directories created by this apply without
            // ever touching files a concurrent writer placed inside them.
        }
    }

    internal static void MigrateStagedBoard(string stagingRoot)
    {
        var boardPath = Path.Combine(stagingRoot, FleetBackupFormat.BoardSnapshotPath);
        try
        {
            var connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = boardPath,
                Mode = SqliteOpenMode.ReadWrite,
                // Migration writes and validation share one transaction; foreign key actions
                // must not change the graph that validation inspects.
                ForeignKeys = false,
                Pooling = false,
            }.ToString();
            using var connection = new SqliteConnection(connectionString);
            connection.Open();
            using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
            // Validate the original staged graph inside the same write transaction
            // before any migration statement can alter it, so a migration cannot
            // hide a pre-existing cycle from the post-migration check.
            DependencyEdgeReader.EnsureAcyclic(connection, transaction);
            Execute(connection, transaction, CreateAttachmentsTableSql);
            Execute(connection, transaction, CreateAttachmentsIndexSql);
            TaskTagsColumn.Ensure(connection, transaction);
            Execute(connection, transaction, ResetClaimsSql);
            Execute(
                connection,
                transaction,
                $"INSERT INTO meta (key, value) VALUES ('schema', '{FleetInitializer.SchemaVersion.ToString(CultureInfo.InvariantCulture)}') ON CONFLICT(key) DO UPDATE SET value = excluded.value");
            DependencyEdgeReader.EnsureAcyclic(connection, transaction);
            transaction.Commit();
        }
        catch (SqliteException exception)
        {
            throw new FleetException($"cannot migrate staged board: {exception.Message}", "backup_import_failed");
        }
    }

    internal static void EnsureStagedBoardAcyclic(string stagingRoot)
    {
        var boardPath = Path.Combine(stagingRoot, FleetBackupFormat.BoardSnapshotPath);
        using var connection = new SqliteConnection(SqliteBoardSnapshotPort.ReadOnlyConnectionString(boardPath));
        connection.Open();
        DependencyEdgeReader.EnsureAcyclic(connection);
    }

    private static void Execute(SqliteConnection connection, SqliteTransaction transaction, string sql)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        _ = command.ExecuteNonQuery();
    }

    private static string TargetPath(string root, string archivePath) =>
        Path.Combine(root, FleetRoot.FleetDir, archivePath.Replace('/', Path.DirectorySeparatorChar));
}


public interface IBoardReplaceTarget : IBackupRestoreRecovery
{
    BackupImportTargetState Inspect(string root);

    void ApplyReplace(string root, string stagingRoot, BackupImportPlan plan);
}

/// <summary>
/// SQLite replacement adapter. It validates the replacement plan, migrates the
/// staged snapshot, journals every managed path, moves the live database,
/// attachments, and durable files into a rollback tree, installs the staged
/// artifacts, and probes the installed board through the staged-board
/// validator before committing. Any swap or verification failure restores the
/// journaled paths.
/// </summary>
public sealed class SqliteBoardReplaceTarget : IBoardReplaceTarget
{
    private readonly IFleetFileSystem _files;
    private readonly IBackupRestoreJournalStore _journal;
    private readonly IBackupStagedBoardValidator _validator;
    private readonly IBoardConnectionPool _connectionPool;
    private readonly IBackupStagedBoardMigrator _migrator;
    private readonly string? _restoreDirectory;
    private readonly bool _caseInsensitive;

    public SqliteBoardReplaceTarget(
        IBoardConnectionPool connectionPool,
        IBackupStagedBoardMigrator migrator)
        : this(new SystemFleetFileSystem(), connectionPool, migrator)
    {
    }

    public SqliteBoardReplaceTarget(
        IFleetFileSystem files,
        IBoardConnectionPool connectionPool,
        IBackupStagedBoardMigrator migrator)
        : this(
            files,
            new FileBackupRestoreJournalStore(files),
            new ReplaceStagedBoardValidator(new SystemBackupFileSystem(files)),
            null,
            FleetRoot.CaseInsensitivePaths,
            connectionPool,
            migrator)
    {
    }

    internal SqliteBoardReplaceTarget(
        IFleetFileSystem files,
        IBackupRestoreJournalStore journal,
        string restoreDirectory,
        bool caseInsensitive,
        IBoardConnectionPool connectionPool,
        IBackupStagedBoardMigrator migrator)
        : this(
            files,
            journal,
            new ReplaceStagedBoardValidator(new SystemBackupFileSystem(files)),
            restoreDirectory,
            caseInsensitive,
            connectionPool,
            migrator)
    {
    }

    public SqliteBoardReplaceTarget(
        IFleetFileSystem files,
        IBackupRestoreJournalStore journal,
        IBackupStagedBoardValidator validator,
        IBoardConnectionPool connectionPool,
        IBackupStagedBoardMigrator migrator)
        : this(
            files,
            journal,
            validator,
            null,
            FleetRoot.CaseInsensitivePaths,
            connectionPool,
            migrator)
    {
    }

    internal SqliteBoardReplaceTarget(
        IFleetFileSystem files,
        IBackupRestoreJournalStore journal,
        IBackupStagedBoardValidator validator,
        string? restoreDirectory,
        bool caseInsensitive,
        IBoardConnectionPool connectionPool,
        IBackupStagedBoardMigrator migrator)
    {
        _migrator = migrator;
        _files = files;
        _journal = journal;
        _validator = validator;
        _connectionPool = connectionPool;
        _restoreDirectory = restoreDirectory;
        _caseInsensitive = caseInsensitive;
    }

    public BackupImportTargetState Inspect(string root)
    {
        var boardExists = _files.FileExists(FleetRoot.BoardPath(root));
        var attachmentsDirectory = Path.Combine(root, FleetRoot.FleetDir, AttachmentRules.DirectoryName);
        var attachmentsExist = _files.DirectoryExists(attachmentsDirectory)
                               && _files.GetFileSystemEntries(attachmentsDirectory).Count > 0;
        var durableStateExists = FleetBackupFormat.DurableFiles.Any(name =>
                                     _files.FileExists(TargetPath(root, name)))
                                 || _files.FileExists(FleetRoot.ConfigPath(root));
        return new BackupImportTargetState
        {
            BoardExists = boardExists,
            AttachmentsExist = attachmentsExist,
            DurableStateExists = durableStateExists,
        };
    }

    public void RecoverInterruptedRestore(string root)
    {
        BackupRestoreJournal? journal;
        try
        {
            journal = _journal.Read(root);
        }
        catch (FleetException)
        {
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            throw new FleetException($"cannot read restore journal: {exception.Message}", "restore_failed");
        }

        var rollbackPath = RollbackPath(root);
        if (journal is null)
        {
            RecoverStaleRollback(rollbackPath);
            TryDeleteRestoreDirectory(root);
            return;
        }

        try
        {
            if (journal.Phase is RestorePhase.Committed or RestorePhase.RolledBack)
            {
                CleanupArtifacts(root, rollbackPath);
                return;
            }

            _connectionPool.Clear(root);
            RestoreBackups(root, journal, rollbackPath);
            BackupRestoreJournal rolledBack = journal.Advance(RestorePhase.RolledBack);
            _journal.Write(root, rolledBack);
            CleanupArtifacts(root, rollbackPath);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            throw new FleetException(
                $"cannot recover interrupted restore: {exception.Message}",
                "restore_failed");
        }
    }

    public void ApplyReplace(string root, string stagingRoot, BackupImportPlan plan)
    {
        List<(string Path, string Source)> entries = ValidatePlan(stagingRoot, plan);
        (string MigrationRoot, List<(string Path, string Source)> Entries) migrated =
            CreateMigratedStagingCopy(stagingRoot, entries);
        try
        {
            ApplyReplacement(root, plan, migrated.MigrationRoot, migrated.Entries);
        }
        finally
        {
            TryDeleteMigrationCopy(migrated.MigrationRoot);
        }
    }

    private void ApplyReplacement(
        string root,
        BackupImportPlan plan,
        string migrationRoot,
        List<(string Path, string Source)> entries)
    {
        var rollbackPath = RollbackPath(root);
        List<string> managedPaths = ManagedPaths(plan);
        var journal = new BackupRestoreJournal
        {
            Phase = RestorePhase.Prepared,
            Paths = managedPaths,
            BackedUpPaths = managedPaths
                .Where(path => PathExists(TargetPath(root, path)))
                .ToList(),
        };
        var journalWritten = false;
        var createdDirectories = new List<string>();
        try
        {
            _journal.Write(root, journal);
            journalWritten = true;
            _files.CreatePrivateDirectory(RestoreDirectory(root));
            _files.CreateDirectory(rollbackPath);
            _connectionPool.Clear(root);
            foreach (var path in journal.Paths)
            {
                var target = TargetPath(root, path);
                if (!PathExists(target))
                {
                    continue;
                }

                var backup = RollbackItemPath(rollbackPath, path);
                EnsureDirectory(Path.GetDirectoryName(backup)!, createdDirectories);
                MovePath(target, backup);
            }

            journal = AdvanceAndWrite(root, journal, RestorePhase.Stashed);
            Install(root, migrationRoot, entries, createdDirectories);
            journal = AdvanceAndWrite(root, journal, RestorePhase.Installed);
            _validator.Validate(FleetRoot.FleetDirPath(root), plan);
            journal = AdvanceAndWrite(root, journal, RestorePhase.Verified);
            journal = AdvanceAndWrite(root, journal, RestorePhase.Committed);
            _connectionPool.Clear(root);
            TryCleanupCommitted(root, rollbackPath);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (!journalWritten)
            {
                TryDeleteRestoreDirectory(root);
                throw RestoreFailed(exception);
            }

            try
            {
                _connectionPool.Clear(root);
                RestoreBackups(root, journal, rollbackPath);
                CleanupCreatedDirectories(createdDirectories);
                BackupRestoreJournal rolledBack = journal.Advance(RestorePhase.RolledBack);
                _journal.Write(root, rolledBack);
                CleanupArtifacts(root, rollbackPath);
            }
            catch (Exception rollbackException) when (rollbackException is not OutOfMemoryException)
            {
                throw new FleetException(
                    $"cannot replace fleet state: {exception.Message}; rollback failed: {rollbackException.Message}",
                    "restore_failed");
            }

            throw RestoreFailed(exception);
        }
    }

    private (string MigrationRoot, List<(string Path, string Source)> Entries) CreateMigratedStagingCopy(
        string stagingRoot,
        List<(string Path, string Source)> entries)
    {
        var migrationRoot = _files.NewTemporaryPath("oc-fleet-replace-staging-", string.Empty);
        try
        {
            SqliteBoardImportTarget.EnsureStagedBoardAcyclic(stagingRoot);
            _files.CreatePrivateDirectory(migrationRoot);
            foreach ((string path, string source) in entries)
            {
                var destination = BackupPathResolver.RequireContainedPath(migrationRoot, path);
                EnsureDirectory(Path.GetDirectoryName(destination)!);
                _files.WriteAllBytes(destination, _files.ReadAllBytes(source));
            }

            _migrator.Migrate(migrationRoot);
            SqliteBoardImportTarget.EnsureStagedBoardAcyclic(migrationRoot);
            return (
                migrationRoot,
                entries
                    .Select(entry => (entry.Path, BackupPathResolver.RequireContainedPath(migrationRoot, entry.Path)))
                    .ToList());
        }
        catch (FleetException exception) when (exception.Code == "dependency_cycle")
        {
            TryDeleteMigrationCopy(migrationRoot);
            throw;
        }
        catch (FleetException exception)
        {
            TryDeleteMigrationCopy(migrationRoot);
            throw new FleetException($"cannot migrate staged board: {exception.Message}", "restore_failed");
        }
        catch (SqliteException exception)
        {
            TryDeleteMigrationCopy(migrationRoot);
            throw new FleetException($"cannot migrate staged board: {exception.Message}", "restore_failed");
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            TryDeleteMigrationCopy(migrationRoot);
            throw new FleetException($"cannot migrate staged board: {exception.Message}", "restore_failed");
        }
    }

    private void TryDeleteMigrationCopy(string migrationRoot)
    {
        try
        {
            _files.DeleteDirectory(migrationRoot, recursive: true);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // A leftover private migration copy is harmless; never mask the restore result.
        }
    }

    private List<(string Path, string Source)> ValidatePlan(string stagingRoot, BackupImportPlan plan)
    {
        var entries = new List<(string Path, string Source)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (BackupArchiveEntry entry in plan.Entries)
        {
            var path = BackupPaths.RequireAllowedEntryPath(entry.Path, plan.Manifest.IncludesConfig);
            if (!seen.Add(path))
            {
                throw new FleetException($"duplicate backup entry: {path}", "invalid_backup_entry");
            }

            var source = BackupPathResolver.RequireContainedPath(stagingRoot, path);
            if (!_files.FileExists(source))
            {
                throw new FleetException($"staged backup entry is missing: {path}", "restore_failed");
            }

            entries.Add((path, source));
        }

        return entries;
    }

    private static List<string> ManagedPaths(BackupImportPlan plan)
    {
        var paths = new SortedSet<string>(StringComparer.Ordinal)
        {
            FleetBackupFormat.BoardSnapshotPath,
            $"{FleetBackupFormat.BoardSnapshotPath}-journal",
            $"{FleetBackupFormat.BoardSnapshotPath}-shm",
            $"{FleetBackupFormat.BoardSnapshotPath}-wal",
            AttachmentRules.DirectoryName,
        };
        foreach (var durable in FleetBackupFormat.DurableFiles)
        {
            if (!durable.StartsWith($"{FleetRoot.SyncDirName}/", StringComparison.Ordinal)
                || plan.Entries.Any(entry => string.Equals(entry.Path, durable, StringComparison.Ordinal)))
            {
                paths.Add(durable);
            }
        }

        if (plan.Entries.Any(static entry =>
                string.Equals(entry.Path, FleetBackupFormat.ConfigPath, StringComparison.Ordinal)))
        {
            paths.Add(FleetBackupFormat.ConfigPath);
        }

        return paths.ToList();
    }

    private void Install(
        string root,
        string stagingRoot,
        List<(string Path, string Source)> entries,
        List<string> createdDirectories)
    {
        var fleetDir = FleetRoot.FleetDirPath(root);
        EnsureDirectory(fleetDir, createdDirectories);
        if (entries.Exists(static entry => BackupPaths.IsAttachmentEntryPath(entry.Path)))
        {
            var stagedAttachments = Path.Combine(stagingRoot, AttachmentRules.DirectoryName);
            var targetAttachments = Path.Combine(fleetDir, AttachmentRules.DirectoryName);
            _files.MoveDirectory(stagedAttachments, targetAttachments);
        }

        foreach ((string Path, string Source) entry in entries)
        {
            if (BackupPaths.IsAttachmentEntryPath(entry.Path))
            {
                continue;
            }

            var destination = BackupPathResolver.RequireContainedPath(fleetDir, entry.Path);
            EnsureDirectory(Path.GetDirectoryName(destination)!, createdDirectories);
            _files.MoveWithoutOverwrite(entry.Source, destination);
        }
    }

    private void RestoreBackups(string root, BackupRestoreJournal journal, string rollbackPath)
    {
        var deleteUnbacked = journal.Phase != RestorePhase.Prepared;
        foreach (var path in journal.Paths)
        {
            var target = TargetPath(root, path);
            var backup = RollbackItemPath(rollbackPath, path);
            if (_files.DirectoryExists(backup) || _files.FileExists(backup))
            {
                EnsureDirectory(Path.GetDirectoryName(target)!);
                RemovePath(target);
                MovePath(backup, target);
            }
            else if (deleteUnbacked
                     && !journal.BackedUpPaths.Contains(path, StringComparer.Ordinal))
            {
                RemovePath(target);
            }
        }
    }

    private void EnsureDirectory(string directory)
    {
        if (!_files.DirectoryExists(directory))
        {
            _files.CreateDirectory(directory);
        }
    }

    private void EnsureDirectory(string directory, List<string> createdDirectories)
    {
        if (!_files.DirectoryExists(directory))
        {
            _files.CreateDirectory(directory);
            createdDirectories.Add(directory);
        }
    }

    private void MovePath(string source, string destination)
    {
        if (_files.DirectoryExists(source))
        {
            _files.MoveDirectory(source, destination);
            return;
        }

        _files.MoveWithoutOverwrite(source, destination);
    }

    private void RemovePath(string path)
    {
        if (_files.DirectoryExists(path))
        {
            _files.DeleteDirectory(path, recursive: true);
        }
        else if (_files.FileExists(path))
        {
            _files.DeleteFile(path);
        }
    }

    private BackupRestoreJournal AdvanceAndWrite(
        string root,
        BackupRestoreJournal journal,
        RestorePhase next)
    {
        BackupRestoreJournal advanced = journal.Advance(next);
        _journal.Write(root, advanced);
        return advanced;
    }

    private void RecoverStaleRollback(string rollbackPath)
    {
        if (!_files.DirectoryExists(rollbackPath))
        {
            return;
        }

        try
        {
            _files.DeleteDirectory(rollbackPath, recursive: true);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            throw new FleetException(
                $"cannot clean stale restore rollback: {exception.Message}",
                "restore_failed");
        }
    }

    private bool PathExists(string path) =>
        _files.DirectoryExists(path) || _files.FileExists(path);

    private void CleanupArtifacts(string root, string rollbackPath)
    {
        if (_files.DirectoryExists(rollbackPath))
        {
            _files.DeleteDirectory(rollbackPath, recursive: true);
        }

        _journal.Delete(root);
        TryDeleteRestoreDirectory(root);
    }

    private void TryDeleteRestoreDirectory(string root)
    {
        if (_restoreDirectory is not null)
        {
            return;
        }

        var restoreDirectory = FleetRoot.BackupRestoreDirectory(root);
        try
        {
            if (_files.DirectoryExists(restoreDirectory))
            {
                _files.DeleteDirectory(restoreDirectory, recursive: true);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // A leftover empty restore directory is harmless; never mask restore results.
        }
    }

    private void CleanupCreatedDirectories(List<string> createdDirectories)
    {
        for (var index = createdDirectories.Count - 1; index >= 0; index--)
        {
            try
            {
                _files.DeleteDirectory(createdDirectories[index], recursive: false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // Best effort: keep the replace failure when cleanup also fails.
            }
        }
    }

    private void TryCleanupCommitted(string root, string rollbackPath)
    {
        try
        {
            CleanupArtifacts(root, rollbackPath);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // A committed journal is cleaned on the next restore or export check.
        }
    }

    private string RestoreDirectory(string root) =>
        _restoreDirectory ?? FleetRoot.BackupRestoreDirectory(root);

    private string RollbackPath(string root) =>
        FleetRoot.BackupRollbackPath(root, RestoreDirectory(root), _caseInsensitive);

    private static FleetException RestoreFailed(Exception exception) =>
        new($"cannot replace fleet state: {exception.Message}", "restore_failed");

    private static string TargetPath(string root, string archivePath) =>
        Path.Combine(root, FleetRoot.FleetDir, archivePath.Replace('/', Path.DirectorySeparatorChar));
    private static string RollbackItemPath(string rollbackPath, string archivePath) =>
        Path.Combine(rollbackPath, archivePath.Replace('/', Path.DirectorySeparatorChar));

    private sealed class ReplaceStagedBoardValidator(IBackupFileSystem files) : IBackupStagedBoardValidator
    {
        public void Validate(string stagingRoot, BackupImportPlan plan) =>
            SqliteBackupStagedBoardValidator.ValidateTree(files, stagingRoot, plan, new AbsentVmReceiptPin());
    }

}

/// <summary>
/// Reads the persisted dependency graph without opening a writable board or
/// running schema changes. A missing or empty board is reported as absent;
/// unreadable data raises a rejection instead of looking like an empty graph.
/// </summary>
public interface IDependencyQuery
{
    /// <summary>
    /// Returns all persisted dependency edges, or <see langword="null"/> when
    /// the root has no board. Unreadable board data throws
    /// <see cref="FleetException"/> with code <c>board_unreadable</c>.
    /// </summary>
    IReadOnlyList<DependencyEdge>? Read(string root);
}

public sealed class SqliteDependencyQuery(IFleetFileSystem files) : IDependencyQuery
{
    public IReadOnlyList<DependencyEdge>? Read(string root)
    {
        var path = FleetRoot.BoardPath(root);
        try
        {
            if (files.GetFileLength(path) == 0)
            {
                return null;
            }

            return ReadEdges(path);
        }
        catch (Exception exception) when (IsMissing(exception))
        {
            return null;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            throw new FleetException($"cannot read board dependencies: {exception.Message}", "board_unreadable");
        }
    }

    private List<DependencyEdge>? ReadEdges(string path)
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            // Unpooled so a later replace import is never masked by a
            // cached handle on the previous file.
            Pooling = false,
        }.ToString();
        using var connection = new SqliteConnection(connectionString);
        try
        {
            connection.Open();
        }
        catch (SqliteException)
        {
            if (IsAbsentAfterOpenFailure(path))
            {
                return null;
            }

            throw;
        }

        return DependencyEdgeReader.Read(connection);
    }

    private bool IsAbsentAfterOpenFailure(string path)
    {
        try
        {
            _ = files.GetFileLength(path);
            return false;
        }
        catch (Exception exception) when (IsMissing(exception))
        {
            return true;
        }
    }

    private static bool IsMissing(Exception exception) =>
        exception is FileNotFoundException or DirectoryNotFoundException;
}

internal static class DependencyEdgeReader
{
    public static List<DependencyEdge> Read(
        SqliteConnection connection,
        SqliteTransaction? transaction = null)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT task_id, depends_on FROM deps ORDER BY task_id, depends_on";
        using SqliteDataReader reader = command.ExecuteReader();
        var edges = new List<DependencyEdge>();
        while (reader.Read())
        {
            edges.Add(new DependencyEdge(reader.GetString(0), reader.GetString(1)));
        }

        return edges;
    }

    public static void EnsureAcyclic(
        SqliteConnection connection,
        SqliteTransaction? transaction = null) =>
        DependencyGraph.EnsureAcyclic(Read(connection, transaction));
}

/// <summary>
/// Reports whether a root has any non-archived task without opening the
/// writable board, so a read-only caller never runs schema changes.
/// </summary>
public interface IBoardTaskProbe
{
    bool HasTasks(string root);
}

public sealed class SqliteBoardTaskProbe(IFleetFileSystem files, IClock clock) : IBoardTaskProbe
{
    public bool HasTasks(string root)
    {
        var path = FleetRoot.BoardPath(root);
        try
        {
            if (!files.FileExists(path) || files.GetFileLength(path) == 0) return false;
            var connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = SqliteOpenMode.ReadOnly,
                // Unpooled so a later replace import is never masked by a
                // cached handle on the previous file.
                Pooling = false,
            }.ToString();
            List<string> ids = ReadTaskIds(connectionString);
            IReadOnlySet<string> archived = new FleetArchives(root, clock, files).Ids();
            return ids.Exists(id => !archived.Contains(id));
        }
        catch (SqliteException)
        {
            return false;
        }
    }

    private static List<string> ReadTaskIds(string connectionString)
    {
        using var connection = new SqliteConnection(connectionString);
        connection.Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT id FROM tasks";
        using SqliteDataReader reader = command.ExecuteReader();
        var ids = new List<string>();
        while (reader.Read()) ids.Add(reader.GetString(0));
        return ids;
    }
}
