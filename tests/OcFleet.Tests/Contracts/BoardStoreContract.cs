using OcFleet.Core;

namespace OcFleet.Tests.Contracts;

/// <summary>
/// Reusable contract for <see cref="IBoardStore"/>: the behavior clients rely on
/// when they receive any store implementation. Concrete suites supply a store
/// whose database has not been created yet, so initialization stays observable.
/// </summary>
public abstract class BoardStoreContract : IDisposable
{
    private readonly ContractFixture _fixture = new();

    protected string Root => _fixture.Root;

    protected abstract IBoardStore CreateStore();

    [Fact]
    public void ReportsTheBoardPath()
    {
        // Arrange
        IBoardStore store = CreateStore();

        // Act
        var path = store.DatabasePath;

        // Assert
        Assert.Equal(FleetRoot.BoardPath(Root), path);
    }

    [Fact]
    public void EnsureCreatedInitializesTheBoard()
    {
        // Arrange
        IBoardStore store = CreateStore();

        // Act
        store.EnsureCreated();

        // Assert
        Assert.True(FleetRoot.HasBoard(Root, TestFiles.FileSystem));
    }

    [Fact]
    public void CreateReturnsAContextThatPersistsMeta()
    {
        // Arrange
        IBoardStore store = CreateStore();
        store.EnsureCreated();

        // Act
        using (FleetDbContext database = store.Create())
        {
            database.SetMeta("contract", "value");
            database.SaveChanges();
        }

        // Assert
        using FleetDbContext reopened = store.Create();
        Assert.Equal("value", reopened.GetMeta("contract"));
    }

    [Fact]
    public void CreateReadsTheBoardAnotherStoreOpened()
    {
        // Arrange
        IBoardStore store = CreateStore();
        store.EnsureCreated();
        using (FleetDbContext database = store.Create())
        {
            database.SetMeta("contract", "shared");
            database.SaveChanges();
        }
        IBoardStore reopened = CreateStore();

        // Act
        using FleetDbContext context = reopened.Create();

        // Assert
        Assert.Equal("shared", context.GetMeta("contract"));
    }

    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (disposing)
        {
            _fixture.Dispose();
        }
    }
}

/// <summary>
/// The production store used by the composition roots.
/// </summary>
public sealed class SqliteBoardStoreContract : BoardStoreContract
{
    protected override IBoardStore CreateStore() => new SqliteBoardStore(Root, create: true);

    [Fact]
    public void RejectsAMissingBoard()
    {
        // Arrange - the fixture root has no board database.

        // Act
        Func<SqliteBoardStore> attempt = () => new SqliteBoardStore(Root);

        // Assert
        FleetException error = Assert.Throws<FleetException>(attempt);
        Assert.Equal("not_initialized", error.Code);
    }
}

/// <summary>
/// The older factory adapter also implements the store port, so clients can
/// receive it too and it must satisfy the same semantic contract.
/// </summary>
public sealed class FleetDbContextFactoryBoardStoreContract : BoardStoreContract
{
    protected override IBoardStore CreateStore() => new FleetDbContextFactory(Root, create: true);
}
