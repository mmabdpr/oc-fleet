using BoardPrototype.Core;

namespace BoardPrototype.Tests;

/// <summary>
/// State-based unit tests for the read-only host option parser. Every switch
/// arm, missing/whitespace value path, non-numeric value path, non-positive
/// integer path, direction validation path, and success path is asserted
/// directly.
/// </summary>
public sealed class BoardHostOptionsTests
{
    // Test kind: state-based unit/microtest.
    [Fact]
    public void ParseWithNoArgumentsReturnsEmptyOptions()
    {
        // Arrange
        string[] args = [];

        // Act
        var options = BoardHostOptions.Parse(args);

        // Assert
        Assert.Equal(
            new BoardHostOptions(null, null, null, null, null, null, null, null, null),
            options);
        Assert.Equal(BoardHostOptions.DefaultRefreshMilliseconds, options.EffectiveRefreshMilliseconds);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void ParseReadsEverySupportedOption()
    {
        // Arrange
        string[] args =
        [
            "--root", "board-root",
            "--ready-file", "ready.json",
            "--screenshot", "board.png",
            "--refresh-ms", "250",
            "--exit-after-ms", "900",
            "--filter", "example-task",
            "--detail", "example-task-01",
            "--sort", "title",
            "--sort-direction", "desc",
        ];

        // Act
        var options = BoardHostOptions.Parse(args);

        // Assert
        Assert.Equal("board-root", options.Root);
        Assert.Equal("ready.json", options.ReadyFile);
        Assert.Equal("board.png", options.ScreenshotPath);
        Assert.Equal(250, options.RefreshMilliseconds);
        Assert.Equal(900, options.ExitAfterMilliseconds);
        Assert.Equal("example-task", options.Filter);
        Assert.Equal("example-task-01", options.DetailTaskId);
        Assert.Equal("title", options.SortChoice);
        Assert.Equal("desc", options.SortDirection);
        Assert.Equal(250, options.EffectiveRefreshMilliseconds);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void ParseRejectsUnknownOption()
    {
        // Arrange
        string[] args = ["--unknown"];

        // Act
        Exception exception = Record.Exception(() => BoardHostOptions.Parse(args));

        // Assert
        ArgumentException argument = Assert.IsType<ArgumentException>(exception);
        Assert.Contains("unknown option '--unknown'", argument.Message, StringComparison.Ordinal);
        Assert.Contains(BoardHostOptions.Usage, argument.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void ParseRejectsNullArguments()
    {
        // Arrange
        IReadOnlyList<string> args = null!;

        // Act
        Exception exception = Record.Exception(() => BoardHostOptions.Parse(args));

        // Assert
        Assert.IsType<ArgumentNullException>(exception);
    }

    // Test kind: state-based unit/microtest.
    [Theory]
    [InlineData("--root")]
    [InlineData("--ready-file")]
    [InlineData("--screenshot")]
    [InlineData("--refresh-ms")]
    [InlineData("--exit-after-ms")]
    [InlineData("--filter")]
    [InlineData("--detail")]
    [InlineData("--sort")]
    [InlineData("--sort-direction")]
    public void ParseRejectsOptionWithoutValue(string flag)
    {
        // Arrange
        string[] args = [flag];

        // Act
        Exception exception = Record.Exception(() => BoardHostOptions.Parse(args));

        // Assert
        ArgumentException argument = Assert.IsType<ArgumentException>(exception);
        Assert.Contains($"option '{flag}' needs a value", argument.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void ParseRejectsWhitespaceRootValue()
    {
        // Arrange
        string[] args = ["--root", "   "];

        // Act
        Exception exception = Record.Exception(() => BoardHostOptions.Parse(args));

        // Assert
        ArgumentException argument = Assert.IsType<ArgumentException>(exception);
        Assert.Contains("option '--root' needs a value", argument.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void ParseRejectsNonNumericRefreshValue()
    {
        // Arrange
        string[] args = ["--refresh-ms", "fast"];

        // Act
        Exception exception = Record.Exception(() => BoardHostOptions.Parse(args));

        // Assert
        ArgumentException argument = Assert.IsType<ArgumentException>(exception);
        Assert.Contains("option '--refresh-ms' needs a positive integer", argument.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void ParseRejectsZeroRefreshValue()
    {
        // Arrange
        string[] args = ["--refresh-ms", "0"];

        // Act
        Exception exception = Record.Exception(() => BoardHostOptions.Parse(args));

        // Assert
        ArgumentException argument = Assert.IsType<ArgumentException>(exception);
        Assert.Contains("option '--refresh-ms' needs a positive integer", argument.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void ParseRejectsNonNumericExitAfterValue()
    {
        // Arrange
        string[] args = ["--exit-after-ms", "soon"];

        // Act
        Exception exception = Record.Exception(() => BoardHostOptions.Parse(args));

        // Assert
        ArgumentException argument = Assert.IsType<ArgumentException>(exception);
        Assert.Contains("option '--exit-after-ms' needs a positive integer", argument.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void ParseRejectsNegativeExitAfterValue()
    {
        // Arrange
        string[] args = ["--exit-after-ms", "-5"];

        // Act
        Exception exception = Record.Exception(() => BoardHostOptions.Parse(args));

        // Assert
        ArgumentException argument = Assert.IsType<ArgumentException>(exception);
        Assert.Contains("option '--exit-after-ms' needs a positive integer", argument.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void ParseRejectsInvalidSortDirection()
    {
        // Arrange
        string[] args = ["--sort", "title", "--sort-direction", "sideways"];

        // Act
        Exception exception = Record.Exception(() => BoardHostOptions.Parse(args));

        // Assert
        ArgumentException argument = Assert.IsType<ArgumentException>(exception);
        Assert.Contains("option '--sort-direction' needs 'asc' or 'desc'", argument.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void ParseRejectsSortDirectionWithoutSortChoice()
    {
        // Arrange
        string[] args = ["--sort-direction", "asc"];

        // Act
        Exception exception = Record.Exception(() => BoardHostOptions.Parse(args));

        // Assert
        ArgumentException argument = Assert.IsType<ArgumentException>(exception);
        Assert.Contains("option '--sort-direction' needs '--sort'", argument.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void ParseAcceptsAscendingSortDirection()
    {
        // Arrange
        string[] args = ["--sort", "priority", "--sort-direction", "asc"];

        // Act
        var options = BoardHostOptions.Parse(args);

        // Assert
        Assert.Equal("priority", options.SortChoice);
        Assert.Equal("asc", options.SortDirection);
    }
}
