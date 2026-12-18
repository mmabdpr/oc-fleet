using BoardPrototype.Desktop;

namespace BoardPrototype.Tests;

/// <summary>
/// State-based unit test proving the executable entry point keeps its error
/// mapping without opening a native window. Native launch success is covered
/// only by the documented external-boundary launch check.
/// </summary>
public sealed class BoardPrototypeProgramTests
{
    // Test kind: state-based unit/microtest.
    [Fact]
    public void MainReturnsTwoForInvalidArguments()
    {
        // Arrange
        string[] args = ["--unknown"];

        // Act
        var exitCode = Program.Main(args);

        // Assert
        Assert.Equal(2, exitCode);
    }
}
