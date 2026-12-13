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

    [Fact]
    public void ReportsAMissingBoardAsAbsent()
    {
        // Arrange
        ArrangeMissingBoard(Root);
        var probe = CreateProbe();

        // Act
        var present = probe.HasBoard(Root);

        // Assert
        Assert.False(present);
    }

    [Fact]
    public void ReportsAnEmptyBoardFileAsAbsent()
    {
        // Arrange
        ArrangeEmptyBoard(Root);
        var probe = CreateProbe();

        // Act
        var present = probe.HasBoard(Root);

        // Assert
        Assert.False(present);
    }

    [Fact]
    public void ReportsACorruptBoardFileAsAbsent()
    {
        // Arrange
        ArrangeCorruptBoard(Root);
        var probe = CreateProbe();

        // Act
        var present = probe.HasBoard(Root);

        // Assert
        Assert.False(present);
    }

    [Fact]
    public void ReportsAnInitializedBoardAsPresent()
    {
        // Arrange
        ArrangeInitializedBoard(Root);
        var probe = CreateProbe();

        // Act
        var present = probe.HasBoard(Root);

        // Assert
        Assert.True(present);
    }

    public void Dispose()
    {
        _fixture.Dispose();
        GC.SuppressFinalize(this);
    }
}

/// <summary>
/// The production probe, exercised at the real SQLite boundary.
/// </summary>
public sealed class SqliteBoardProbeContract : BoardProbeContract
{
    protected override IBoardProbe CreateProbe() => new SqliteBoardProbe();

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
}

/// <summary>
/// In-memory probe fake. Missing, empty, and corrupt all mean "not initialized"
/// to clients, so the fake models them with the same observable result.
/// </summary>
public sealed class MemoryBoardProbeContract : BoardProbeContract
{
    private readonly MemoryBoardProbe _probe = new();

    protected override IBoardProbe CreateProbe() => _probe;

    protected override void ArrangeMissingBoard(string root)
    {
        // The fake starts with no initialized roots.
    }

    protected override void ArrangeEmptyBoard(string root)
    {
        // An empty file is indistinguishable from a missing board to clients.
    }

    protected override void ArrangeCorruptBoard(string root)
    {
        // A corrupt file is indistinguishable from a missing board to clients.
    }

    protected override void ArrangeInitializedBoard(string root) => _probe.MarkInitialized(root);
}
