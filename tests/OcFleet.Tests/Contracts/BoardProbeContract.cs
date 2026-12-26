using OcFleet.Core;

namespace OcFleet.Tests.Contracts;

/// <summary>
/// Reusable contract for <see cref="IBoardProbe"/>: the probe distinguishes an
/// initialized board from every state that cannot be opened, and it never
/// throws. Concrete suites arrange each state in the way their implementation
/// can observe it.
/// </summary>
public abstract class BoardProbeContract : IDisposable
{
    private readonly ContractFixture _fixture = new();

    protected string Root => _fixture.Root;

    protected abstract IBoardProbe CreateProbe();

    protected abstract void ArrangeMissingBoard(string root);

    protected abstract void ArrangeEmptyBoard(string root);

    protected abstract void ArrangeCorruptBoard(string root);

    protected abstract void ArrangeInitializedBoard(string root);

    /// <summary>
    /// The state the concrete fixture can observe for <paramref name="root"/>
    /// after arranging it. The SQLite suite classifies the file it created; the
    /// memory suite returns the state the fake recorded.
    /// </summary>
    protected abstract MemoryBoardState? ObservedState(string root);

    [Fact]
    public void ReportsAMissingBoardAsAbsent()
    {
        // Arrange
        ArrangeMissingBoard(Root);
        IBoardProbe probe = CreateProbe();

        // Act
        var present = probe.HasBoard(Root);

        // Assert
        Assert.False(present);
        Assert.Equal(MemoryBoardState.Missing, ObservedState(Root));
    }

    [Fact]
    public void ReportsAnEmptyBoardFileAsAbsent()
    {
        // Arrange
        ArrangeEmptyBoard(Root);
        IBoardProbe probe = CreateProbe();

        // Act
        var present = probe.HasBoard(Root);

        // Assert
        Assert.False(present);
        Assert.Equal(MemoryBoardState.Empty, ObservedState(Root));
    }

    [Fact]
    public void ReportsACorruptBoardFileAsAbsent()
    {
        // Arrange
        ArrangeCorruptBoard(Root);
        IBoardProbe probe = CreateProbe();

        // Act
        var present = probe.HasBoard(Root);

        // Assert
        Assert.False(present);
        Assert.Equal(MemoryBoardState.Corrupt, ObservedState(Root));
    }

    [Fact]
    public void ReportsAnInitializedBoardAsPresent()
    {
        // Arrange
        ArrangeInitializedBoard(Root);
        IBoardProbe probe = CreateProbe();

        // Act
        var present = probe.HasBoard(Root);

        // Assert
        Assert.True(present);
        Assert.Equal(MemoryBoardState.Initialized, ObservedState(Root));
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
/// The production probe, exercised at the real SQLite boundary.
/// </summary>
public sealed class SqliteBoardProbeContract : BoardProbeContract
{
    protected override IBoardProbe CreateProbe() => new SqliteBoardProbe(TestFiles.FileSystem);

    protected override void ArrangeMissingBoard(string root)
    {
        // No file is created; absence is the state under test.
    }

    protected override void ArrangeEmptyBoard(string root)
    {
        var path = FleetRoot.BoardPath(root);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, string.Empty);
    }

    protected override void ArrangeCorruptBoard(string root)
    {
        var path = FleetRoot.BoardPath(root);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "not a sqlite database");
    }

    protected override void ArrangeInitializedBoard(string root) =>
        new SqliteBoardStore(root, create: true).EnsureCreated();

    protected override MemoryBoardState? ObservedState(string root)
    {
        var path = FleetRoot.BoardPath(root);
        if (!File.Exists(path))
        {
            return MemoryBoardState.Missing;
        }
        if (new FileInfo(path).Length == 0)
        {
            return MemoryBoardState.Empty;
        }
        return FleetRoot.HasBoard(root, TestFiles.FileSystem) ? MemoryBoardState.Initialized : MemoryBoardState.Corrupt;
    }
}

/// <summary>
/// In-memory probe fake. Missing, empty, and corrupt all mean "not initialized"
/// to clients, so <see cref="MemoryBoardProbe.HasBoard"/> returns false for all
/// three; the fake records which state was arranged so the shared contract can
/// assert the distinction directly.
/// </summary>
public sealed class MemoryBoardProbeContract : BoardProbeContract
{
    private readonly MemoryBoardProbe _probe = new();

    protected override IBoardProbe CreateProbe() => _probe;

    protected override void ArrangeMissingBoard(string root) => _probe.MarkMissing(root);

    protected override void ArrangeEmptyBoard(string root) => _probe.MarkEmpty(root);

    protected override void ArrangeCorruptBoard(string root) => _probe.MarkCorrupt(root);

    protected override void ArrangeInitializedBoard(string root) => _probe.MarkInitialized(root);

    protected override MemoryBoardState? ObservedState(string root) => _probe.State(root);
}
