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
        var factory = CreateFactory();

        // Act
        var store = factory.Create(Root);

        // Assert
        Assert.Equal(FleetRoot.BoardPath(Root), store.DatabasePath);
    }

    [Fact]
    public void CreateReturnsAStoreThatInitializesTheBoard()
    {
        // Arrange
        var factory = CreateFactory();
        var store = factory.Create(Root);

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
        var factory = CreateFactory();

        // Act
        var attempt = () => factory.Create(blocked);

        // Assert
        Assert.ThrowsAny<IOException>(attempt);
    }

    public void Dispose()
    {
        _fixture.Dispose();
        GC.SuppressFinalize(this);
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
        var attempt = () => factory.Create("/repo");

        // Assert
        var error = Assert.ThrowsAny<IOException>(attempt);
        Assert.Contains("board storage unavailable", error.Message, StringComparison.Ordinal);
    }
}
