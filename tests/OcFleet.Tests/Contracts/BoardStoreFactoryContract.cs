using OcFleet.Core;

namespace OcFleet.Tests.Contracts;

/// <summary>
/// Reusable contract for <see cref="IBoardStoreFactory"/>: creating a store is
/// enough to address the board path, and the returned store can initialize it.
/// </summary>
public abstract class BoardStoreFactoryContract : IDisposable
{
    private readonly ContractFixture _fixture = new();

    protected string Root => _fixture.Root;

    protected abstract IBoardStoreFactory CreateFactory();

    [Fact]
    public void CreateReturnsAStoreForTheRoot()
    {
        // Arrange
        IBoardStoreFactory factory = CreateFactory();

        // Act
        IBoardStore store = factory.Create(Root);

        // Assert
        Assert.Equal(FleetRoot.BoardPath(Root), store.DatabasePath);
    }

    [Fact]
    public void CreateReturnsAStoreThatInitializesTheBoard()
    {
        // Arrange
        IBoardStoreFactory factory = CreateFactory();
        IBoardStore store = factory.Create(Root);

        // Act
        store.EnsureCreated();

        // Assert
        Assert.True(FleetRoot.HasBoard(Root, TestFiles.FileSystem));
    }

    [Fact]
    public void CreateRaisesTheStorageFailureWhenTheRootIsBlocked()
    {
        // Arrange
        var blocked = Path.Combine(Root, "blocked");
        File.WriteAllText(blocked, "not a directory");
        IBoardStoreFactory factory = CreateFactory();

        // Act
        Func<IBoardStore> attempt = () => factory.Create(blocked);

        // Assert
        Assert.ThrowsAny<IOException>(attempt);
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
/// The production factory wired at the initializer composition root.
/// </summary>
public sealed class SqliteBoardStoreFactoryContract : BoardStoreFactoryContract
{
    protected override IBoardStoreFactory CreateFactory() => new SqliteBoardStoreFactory();
}

/// <summary>
/// Spy factory contract subject; it must satisfy the same contract as the
/// adapter it wraps.
/// </summary>
public sealed class RecordingBoardStoreFactoryContract : BoardStoreFactoryContract
{
    protected override IBoardStoreFactory CreateFactory() => new RecordingBoardStoreFactory();
}

/// <summary>
/// Contract test for the crash-test double: it raises the same failure class the
/// real factory raises for a blocked root, so collaboration tests may rely on
/// it without contradicting the adapter.
/// </summary>
public sealed class CrashBoardStoreFactoryContract
{
    [Fact]
    public void RaisesTheStorageFailureClass()
    {
        // Arrange
        var factory = new CrashBoardStoreFactory();

        // Act
        Func<IBoardStore> attempt = () => factory.Create("/repo");

        // Assert
        IOException error = Assert.ThrowsAny<IOException>(attempt);
        Assert.Contains("board storage unavailable", error.Message, StringComparison.Ordinal);
    }
}
