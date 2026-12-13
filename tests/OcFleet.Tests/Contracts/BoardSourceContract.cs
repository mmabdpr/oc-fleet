using OcFleet.Core;

namespace OcFleet.Tests.Contracts;

/// <summary>
/// Reusable contract for <see cref="IBoardSource"/>: opening an initialized
/// board yields a usable board bound to the requested root, and opening a
/// missing board raises the not-initialized failure. Concrete suites arrange
/// the initialized board in the way their implementation can observe it.
/// </summary>
public abstract class BoardSourceContract : IDisposable
{
    private readonly ContractFixture _fixture = new();

    protected string Root => _fixture.Root;

    protected abstract IBoardSource CreateSource();

    protected abstract void ArrangeInitializedBoard(string root);

    protected abstract void ArrangeMissingBoard(string root);

    [Fact]
    public void OpensTheInitializedBoard()
    {
        // Arrange
        ArrangeInitializedBoard(Root);
        var source = CreateSource();

        // Act
        var board = source.Open(Root);

        // Assert
        Assert.Equal(Root, board.Root);
        Assert.Equal(FleetRoot.BoardPath(Root), board.DatabasePath);
    }

    [Fact]
    public void OpensAUsableBoard()
    {
        // Arrange
        ArrangeInitializedBoard(Root);
        var source = CreateSource();

        // Act
        var status = source.Open(Root).StatusSummary();

        // Assert
        Assert.Equal(Root, status.Root);
        Assert.NotNull(status.Counts);
    }

    [Fact]
    public void RejectsAMissingBoard()
    {
        // Arrange
        ArrangeMissingBoard(Root);
        var source = CreateSource();

        // Act
        var attempt = () => source.Open(Root);

        // Assert
        var error = Assert.Throws<FleetException>(attempt);
        Assert.Equal("not_initialized", error.Code);
    }

    public void Dispose()
    {
        _fixture.Dispose();
        GC.SuppressFinalize(this);
    }
}

/// <summary>
/// The production source used by the loop, reviews, sync, and entry points.
/// </summary>
public sealed class SqliteBoardSourceContract : BoardSourceContract
{
    protected override IBoardSource CreateSource() => new SqliteBoardSource(new SystemGitProbe());

    protected override void ArrangeInitializedBoard(string root) =>
        new SqliteBoardStore(root, create: true).EnsureCreated();

    protected override void ArrangeMissingBoard(string root)
    {
        // No file is created; absence is the state under test.
    }
}

/// <summary>
/// Spy source used by collaboration tests; it must satisfy the same contract as
/// the adapter it wraps.
/// </summary>
public sealed class RecordingBoardSourceContract : BoardSourceContract
{
    private readonly RecordingBoardSource _source = new(new SqliteBoardSource(new SystemGitProbe()));

    protected override IBoardSource CreateSource() => _source;

    protected override void ArrangeInitializedBoard(string root) =>
        new SqliteBoardStore(root, create: true).EnsureCreated();

    protected override void ArrangeMissingBoard(string root)
    {
        // No file is created; absence is the state under test.
    }
}

/// <summary>
/// Contract test for the crash-test double: it raises the same failure code the
/// real source raises for a missing board, so collaboration tests may rely on
/// it without contradicting the adapter.
/// </summary>
public sealed class CrashBoardSourceContract
{
    [Fact]
    public void RaisesTheNotInitializedFailure()
    {
        // Arrange
        var source = new CrashBoardSource();

        // Act
        var attempt = () => source.Open("/repo");

        // Assert
        var error = Assert.Throws<FleetException>(attempt);
        Assert.Equal("not_initialized", error.Code);
    }
}
