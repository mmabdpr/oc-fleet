using BoardPrototype.Core;

namespace BoardPrototype.Tests;

/// <summary>
/// State-based unit tests for the read-only host option parser. Every switch
/// arm, missing/whitespace value path, non-numeric value path, non-positive
/// integer path, and success path is asserted directly.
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
        Assert.Equal(new BoardHostOptions(null, null, null, null, null), options);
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
        ];

        // Act
        var options = BoardHostOptions.Parse(args);

        // Assert
        Assert.Equal("board-root", options.Root);
        Assert.Equal("ready.json", options.ReadyFile);
        Assert.Equal("board.png", options.ScreenshotPath);
        Assert.Equal(250, options.RefreshMilliseconds);
        Assert.Equal(900, options.ExitAfterMilliseconds);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void ParseRejectsUnknownOption()
    {
        // Arrange
        string[] args = ["--unknown"];

        // Act
        var exception = Record.Exception(() => BoardHostOptions.Parse(args));

        // Assert
        var argument = Assert.IsType<ArgumentException>(exception);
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
        var exception = Record.Exception(() => BoardHostOptions.Parse(args));

        // Assert
        Assert.IsType<ArgumentNullException>(exception);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void ParseRejectsRootWithoutValue()
    {
        // Arrange
        string[] args = ["--root"];

        // Act
        var exception = Record.Exception(() => BoardHostOptions.Parse(args));

        // Assert
        var argument = Assert.IsType<ArgumentException>(exception);
        Assert.Contains("option '--root' needs a value", argument.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void ParseRejectsReadyFileWithoutValue()
    {
        // Arrange
        string[] args = ["--ready-file"];

        // Act
        var exception = Record.Exception(() => BoardHostOptions.Parse(args));

        // Assert
        var argument = Assert.IsType<ArgumentException>(exception);
        Assert.Contains("option '--ready-file' needs a value", argument.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void ParseRejectsScreenshotWithoutValue()
    {
        // Arrange
        string[] args = ["--screenshot"];

        // Act
        var exception = Record.Exception(() => BoardHostOptions.Parse(args));

        // Assert
        var argument = Assert.IsType<ArgumentException>(exception);
        Assert.Contains("option '--screenshot' needs a value", argument.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void ParseRejectsWhitespaceRootValue()
    {
        // Arrange
        string[] args = ["--root", "   "];

        // Act
        var exception = Record.Exception(() => BoardHostOptions.Parse(args));

        // Assert
        var argument = Assert.IsType<ArgumentException>(exception);
        Assert.Contains("option '--root' needs a value", argument.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void ParseRejectsRefreshWithoutValue()
    {
        // Arrange
        string[] args = ["--refresh-ms"];

        // Act
        var exception = Record.Exception(() => BoardHostOptions.Parse(args));

        // Assert
        var argument = Assert.IsType<ArgumentException>(exception);
        Assert.Contains("option '--refresh-ms' needs a value", argument.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void ParseRejectsNonNumericRefreshValue()
    {
        // Arrange
        string[] args = ["--refresh-ms", "fast"];

        // Act
        var exception = Record.Exception(() => BoardHostOptions.Parse(args));

        // Assert
        var argument = Assert.IsType<ArgumentException>(exception);
        Assert.Contains("option '--refresh-ms' needs a positive integer", argument.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void ParseRejectsZeroRefreshValue()
    {
        // Arrange
        string[] args = ["--refresh-ms", "0"];

        // Act
        var exception = Record.Exception(() => BoardHostOptions.Parse(args));

        // Assert
        var argument = Assert.IsType<ArgumentException>(exception);
        Assert.Contains("option '--refresh-ms' needs a positive integer", argument.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void ParseRejectsExitAfterWithoutValue()
    {
        // Arrange
        string[] args = ["--exit-after-ms"];

        // Act
        var exception = Record.Exception(() => BoardHostOptions.Parse(args));

        // Assert
        var argument = Assert.IsType<ArgumentException>(exception);
        Assert.Contains("option '--exit-after-ms' needs a value", argument.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void ParseRejectsNonNumericExitAfterValue()
    {
        // Arrange
        string[] args = ["--exit-after-ms", "soon"];

        // Act
        var exception = Record.Exception(() => BoardHostOptions.Parse(args));

        // Assert
        var argument = Assert.IsType<ArgumentException>(exception);
        Assert.Contains("option '--exit-after-ms' needs a positive integer", argument.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void ParseRejectsNegativeExitAfterValue()
    {
        // Arrange
        string[] args = ["--exit-after-ms", "-5"];

        // Act
        var exception = Record.Exception(() => BoardHostOptions.Parse(args));

        // Assert
        var argument = Assert.IsType<ArgumentException>(exception);
        Assert.Contains("option '--exit-after-ms' needs a positive integer", argument.Message, StringComparison.Ordinal);
    }
}
