using Microsoft.Data.Sqlite;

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

    public SqliteBoardStore(string root, bool create = false)
    {
        _factory = new FleetDbContextFactory(root, create);
        _factory.EnsureSchemaUpgraded();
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
/// Detects whether a root has an initialized board without opening it.
/// </summary>
public interface IBoardProbe
{
    bool HasBoard(string root);
}

public sealed class SqliteBoardProbe(IFleetFileSystem files) : IBoardProbe
{
    public SqliteBoardProbe()
        : this(new SystemFleetFileSystem())
    {
    }

    public bool HasBoard(string root)
    {
        var path = FleetRoot.BoardPath(root);
        try
        {
            if (!files.FileExists(path) || files.GetFileLength(path) == 0) return false;
            var connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = SqliteOpenMode.ReadOnly,
            }.ToString();
            using var connection = new SqliteConnection(connectionString);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'tasks' LIMIT 1";
            return command.ExecuteScalar() is not null;
        }
        catch
        {
            return false;
        }
    }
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

    public SqliteBoardSource(
        IGit git,
        IProcessRunner processes,
        IDeliveryProcess deliveryProcess,
        IFleetFileSystem fileSystem,
        IClock clock)
    {
        _git = git;
        _processes = processes;
        _deliveryProcess = deliveryProcess;
        _fileSystem = fileSystem;
        _clock = clock;
    }

    public FleetBoard Open(string root)
    {
        var deliveries = new FleetDeliveries(root, _clock);
        return new(
            root,
            new SqliteBoardStore(root),
            _clock,
            FleetConfig.Load(root),
            new FileSystemAttachmentStore(root),
            _deliveryProcess,
            _processes,
            new DeliveryQueryHandler(deliveries),
            new DeliveryStateCommandHandler(deliveries),
            _git,
            _fileSystem);
    }
}
