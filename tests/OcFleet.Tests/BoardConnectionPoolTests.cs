using OcFleet.Core;

namespace OcFleet.Tests;

[CollectionDefinition(Name, DisableParallelization = true)]
public static class BoardConnectionPoolSuite
{
    public const string Name = "BoardConnectionPool";
}

/// <summary>
/// Real-boundary regression for the scoped board pool cleanup. It runs outside
/// the parallel test run because other suites clear every SQLite pool in the
/// process, which would invalidate the pooled-connection precondition.
/// </summary>
[Collection(BoardConnectionPoolSuite.Name)]
public sealed class BoardConnectionPoolTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "fleet-pool-" + Guid.NewGuid().ToString("N"));

    public BoardConnectionPoolTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // Best effort cleanup.
        }
        catch (UnauthorizedAccessException)
        {
            // Best effort cleanup.
        }
    }

    // Test kind: true external-boundary integration test.
    [Fact]
    public void ConnectionPoolClearReleasesThePooledBoardConnection()
    {
        // Arrange
        var fixture = new BoardPoolFixture(_root);
        fixture.PreparePooledWriteAheadLogBoard();

        // Act
        new SqliteBoardConnectionPool().Clear(_root);

        // Assert
        Assert.True(fixture.PreparedWithPooledConnection);
        Assert.False(fixture.HasPooledConnection());
    }
}
