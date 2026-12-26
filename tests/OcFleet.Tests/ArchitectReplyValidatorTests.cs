using OcFleet.Engine;

namespace OcFleet.Tests;

/// <summary>State-based unit tests for the pure architect reply validator.</summary>
public sealed class ArchitectReplyValidatorTests
{
    internal const string ValidDesign =
        "DECISION: DESIGN\n"
        + "WHY: Reject malformed replies before they are recorded.\n"
        + "BOUNDARIES/PORTS:\n"
        + "- Checkpoint RPC -> board command port.\n"
        + "CQRS:\n"
        + "- Read: queries unchanged.\n"
        + "- Write: rejection happens before the write port.\n"
        + "TESTS:\n"
        + "- verdicts: state-based unit\n"
        + "STATUS: DONE";

    private const string Header = "ARCHITECT DECIDED tok\n";

    [Fact]
    public void ValidDesignHasNoErrors()
    {
        // Arrange
        const string note = Header + ValidDesign;

        // Act
        IReadOnlyList<string> errors = ArchitectReplyValidator.Validate(note);

        // Assert
        Assert.Empty(errors);
    }

    [Fact]
    public void ValidNoDesignDecisionHasNoErrors()
    {
        // Arrange
        const string note = Header + "DECISION: NO_DESIGN_NEEDED\nWHY: A one-line doc fix.\nSTATUS: DONE\n\n";

        // Act
        IReadOnlyList<string> errors = ArchitectReplyValidator.Validate(note);

        // Assert
        Assert.Empty(errors);
    }

    [Fact]
    public void CrLfLineEndingsAreAccepted()
    {
        // Arrange
        var note = (Header + ValidDesign).Replace("\n", "\r\n", StringComparison.Ordinal);

        // Act
        IReadOnlyList<string> errors = ArchitectReplyValidator.Validate(note);

        // Assert
        Assert.Empty(errors);
    }

    [Fact]
    public void LimitTextStatesTheConstants()
    {
        // Arrange
        const string expected = "at most 40 lines and 3600 characters";

        // Act
        var actual = ArchitectReplyValidator.LimitText;

        // Assert
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData("ARCHITECT DECIDED x", true)]
    [InlineData("ARCHITECT RUNNING x", false)]
    [InlineData("plain note", false)]
    public void IsDecisionRecognizesOnlyDecidedNotes(string note, bool expected)
    {
        // Arrange / Act
        var actual = ArchitectReplyValidator.IsDecision(note);

        // Assert
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void HeaderOnlyNoteReportsMissingDecisionLine()
    {
        // Arrange
        const string note = "ARCHITECT DECIDED tok";

        // Act
        IReadOnlyList<string> errors = ArchitectReplyValidator.Validate(note);

        // Assert
        Assert.Contains("the first line must be 'DECISION: <token>' with one token of DESIGN, NO_DESIGN_NEEDED, SPLIT, NEEDS_DECISION", errors);
        Assert.Contains("WHY: is required and must hold one concrete sentence", errors);
        Assert.Contains("the last line must be exactly 'STATUS: DONE'", errors);
    }

    [Fact]
    public void UnknownTokenIsRejectedWithTheValue()
    {
        // Arrange
        var note = Header + ValidDesign.Replace("DECISION: DESIGN", "DECISION: MAYBE", StringComparison.Ordinal);

        // Act
        IReadOnlyList<string> errors = ArchitectReplyValidator.Validate(note);

        // Assert
        Assert.Equal(
            ["DECISION must be exactly one of DESIGN, NO_DESIGN_NEEDED, SPLIT, NEEDS_DECISION; got 'MAYBE'"],
            errors);
    }

    [Fact]
    public void TemplateAlternationIsRejected()
    {
        // Arrange
        var note = Header + ValidDesign.Replace(
            "DECISION: DESIGN",
            "DECISION: DESIGN | NO_DESIGN_NEEDED",
            StringComparison.Ordinal);

        // Act
        IReadOnlyList<string> errors = ArchitectReplyValidator.Validate(note);

        // Assert
        Assert.Contains(errors, error => error.StartsWith("DECISION must be exactly one of", StringComparison.Ordinal));
        Assert.Contains("line 1 still contains a pipe-separated choice list; keep one value", errors);
    }

    [Fact]
    public void EmptyWhyIsRejected()
    {
        // Arrange
        var note = Header + ValidDesign.Replace(
            "WHY: Reject malformed replies before they are recorded.",
            "WHY:",
            StringComparison.Ordinal);

        // Act
        IReadOnlyList<string> errors = ArchitectReplyValidator.Validate(note);

        // Assert
        Assert.Equal(["WHY: is required and must hold one concrete sentence"], errors);
    }

    [Fact]
    public void NotApplicableWhyIsRejectedForNoDesign()
    {
        // Arrange
        const string note = Header + "DECISION: NO_DESIGN_NEEDED\nWHY: Not applicable.\nSTATUS: DONE";

        // Act
        IReadOnlyList<string> errors = ArchitectReplyValidator.Validate(note);

        // Assert
        Assert.Equal(
            ["WHY: must give the concrete reason no design is needed, not 'not applicable'"],
            errors);
    }

    [Fact]
    public void DesignWithoutBoundariesIsRejected()
    {
        // Arrange
        var note = Header + ValidDesign.Replace(
            "BOUNDARIES/PORTS:\n- Checkpoint RPC -> board command port.\n",
            "BOUNDARIES/PORTS:\n",
            StringComparison.Ordinal);

        // Act
        IReadOnlyList<string> errors = ArchitectReplyValidator.Validate(note);

        // Assert
        Assert.Equal(
            ["a DESIGN decision needs a non-empty BOUNDARIES/PORTS: section (use 'not applicable — <reason>' when there is none)"],
            errors);
    }

    [Theory]
    [InlineData("- Read: queries unchanged.\n", "Read")]
    [InlineData("- Write: rejection happens before the write port.\n", "Write")]
    public void DesignWithoutCqrsLineIsRejected(string removed, string kind)
    {
        // Arrange
        var note = Header + ValidDesign.Replace(removed, string.Empty, StringComparison.Ordinal);

        // Act
        IReadOnlyList<string> errors = ArchitectReplyValidator.Validate(note);

        // Assert
        Assert.Equal(
            [$"a DESIGN decision needs a CQRS: section with a non-empty '{kind}:' line (use 'not applicable — <reason>' when there is none)"],
            errors);
    }

    [Fact]
    public void DesignWithoutCqrsSectionReportsBothLines()
    {
        // Arrange
        const string note = Header + "DECISION: DESIGN\nWHY: ok\nBOUNDARIES/PORTS: port\nSTATUS: DONE";

        // Act
        IReadOnlyList<string> errors = ArchitectReplyValidator.Validate(note);

        // Assert
        Assert.Equal(2, errors.Count);
    }

    [Fact]
    public void SplitDoesNotNeedDesignSections()
    {
        // Arrange
        const string note = Header + "DECISION: SPLIT\nWHY: Two independent slices.\nSTATUS: DONE";

        // Act
        IReadOnlyList<string> errors = ArchitectReplyValidator.Validate(note);

        // Assert
        Assert.Empty(errors);
    }

    [Fact]
    public void UnresolvedPlaceholderIsRejectedWithItsLine()
    {
        // Arrange
        var note = Header + ValidDesign.Replace("queries unchanged", "<query path>", StringComparison.Ordinal);

        // Act
        IReadOnlyList<string> errors = ArchitectReplyValidator.Validate(note);

        // Assert
        Assert.Equal(["line 6 still contains an unresolved <...> placeholder"], errors);
    }

    [Fact]
    public void GenericTypeNamesAreNotPlaceholders()
    {
        // Arrange
        var note = Header + ValidDesign.Replace("queries unchanged", "returns List<string>", StringComparison.Ordinal);

        // Act
        IReadOnlyList<string> errors = ArchitectReplyValidator.Validate(note);

        // Assert
        Assert.Empty(errors);
    }

    [Fact]
    public void MissingStatusLineIsRejected()
    {
        // Arrange
        var note = Header + ValidDesign.Replace("STATUS: DONE", "TESTS: more", StringComparison.Ordinal);

        // Act
        IReadOnlyList<string> errors = ArchitectReplyValidator.Validate(note);

        // Assert
        Assert.Equal(["the last line must be exactly 'STATUS: DONE'"], errors);
    }

    [Fact]
    public void TooManyLinesReportsTheOverage()
    {
        // Arrange
        var filler = string.Concat(Enumerable.Repeat("- x\n", 35));
        var note = Header + ValidDesign.Replace("STATUS: DONE", filler + "STATUS: DONE", StringComparison.Ordinal);

        // Act
        IReadOnlyList<string> errors = ArchitectReplyValidator.Validate(note);

        // Assert
        Assert.Equal(["decision has 45 lines; the limit is 40; remove 5 line(s)"], errors);
    }

    [Fact]
    public void ExactlyTheLineLimitIsAccepted()
    {
        // Arrange
        var filler = string.Concat(Enumerable.Repeat("- x\n", 30));
        var note = Header + ValidDesign.Replace("STATUS: DONE", filler + "STATUS: DONE", StringComparison.Ordinal);

        // Act
        IReadOnlyList<string> errors = ArchitectReplyValidator.Validate(note);

        // Assert
        Assert.Empty(errors);
    }

    [Fact]
    public void TooManyCharactersReportsTheOverage()
    {
        // Arrange
        var note = Header + ValidDesign.Replace("STATUS: DONE", new string('x', 3600) + "\nSTATUS: DONE", StringComparison.Ordinal);
        var length = note[Header.Length..].Length;

        // Act
        IReadOnlyList<string> errors = ArchitectReplyValidator.Validate(note);

        // Assert
        Assert.Equal(
            [$"decision has {length} characters; the limit is 3600; remove {length - 3600} character(s)"],
            errors);
    }

    [Fact]
    public void ExactlyTheCharacterLimitIsAccepted()
    {
        // Arrange
        var baseline = (ValidDesign.Replace("STATUS: DONE", "\nSTATUS: DONE", StringComparison.Ordinal)).Length;
        var padding = new string('x', ArchitectReplyValidator.MaxCharacters - baseline);
        var note = Header + ValidDesign.Replace("STATUS: DONE", padding + "\nSTATUS: DONE", StringComparison.Ordinal);

        // Act
        IReadOnlyList<string> errors = ArchitectReplyValidator.Validate(note);

        // Assert
        Assert.Empty(errors);
    }

    [Fact]
    public void TrimmedMarkerExemptsTheSizeLimitsOnly()
    {
        // Arrange
        var filler = string.Concat(Enumerable.Repeat("- x\n", 60));
        var note = "ARCHITECT DECIDED tok " + ArchitectReplyValidator.TrimmedMarker + " to fit)\n"
            + ValidDesign.Replace("STATUS: DONE", filler, StringComparison.Ordinal);

        // Act
        IReadOnlyList<string> errors = ArchitectReplyValidator.Validate(note);

        // Assert
        Assert.Equal(["the last line must be exactly 'STATUS: DONE'"], errors);
    }

    [Theory]
    [InlineData("src/OcFleet.Core/")]
    [InlineData("src/OcFleet.Core")]
    [InlineData("plugin/test")]
    [InlineData("agents")]
    [InlineData("a.cs, plugin/test")]
    [InlineData("`src/OcFleet.Core`")]
    public void BareDirectoryTouchIsRejected(string touches)
    {
        // Arrange
        var note = Header + ValidDesign.Replace("STATUS: DONE", "TOUCHES: " + touches + "\nSTATUS: DONE", StringComparison.Ordinal);

        // Act
        IReadOnlyList<string> errors = ArchitectReplyValidator.Validate(note);

        // Assert
        var error = Assert.Single(errors);
        Assert.Contains("bare directory", error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("src/OcFleet.Engine/ArchitectReplyValidator.cs")]
    [InlineData("src/a.cs, tests/b.cs.")]
    [InlineData("Makefile, Dockerfile, LICENSE, README")]
    [InlineData("src/*.cs")]
    [InlineData("plugin/test/**")]
    [InlineData("none")]
    [InlineData("n/a")]
    [InlineData("the validator and its test")]
    [InlineData("")]
    public void FileLevelAndProseTouchesAreAccepted(string touches)
    {
        // Arrange
        var note = Header + ValidDesign.Replace("STATUS: DONE", "TOUCHES: " + touches + "\nSTATUS: DONE", StringComparison.Ordinal);

        // Act
        IReadOnlyList<string> errors = ArchitectReplyValidator.Validate(note);

        // Assert
        Assert.Empty(errors);
    }

    [Theory]
    [InlineData("src/OcFleet.Core/", "src/OcFleet.Core/")]
    [InlineData("src/OcFleet.Core", "src/OcFleet.Core")]
    [InlineData("tests", "tests")]
    public void SharedDetectionReportsBareDirectoriesAndNamesThem(string entry, string offender)
    {
        // Arrange
        string[] entries = ["src/a.cs", entry];

        // Act
        IReadOnlyList<string> found = ArchitectReplyValidator.BareDirectoryTouches(entries);

        // Assert
        Assert.Equal([offender], found);
    }

    [Fact]
    public void SharedDetectionIgnoresFilesGlobsRecognizedExtensionlessFilesAndBlanks()
    {
        // Arrange
        string[] entries = ["a.cs", "Makefile", "src/Dockerfile", "src/*.cs", "", "  ", "two words", "n/a"];

        // Act
        IReadOnlyList<string> found = ArchitectReplyValidator.BareDirectoryTouches(entries);

        // Assert
        Assert.Empty(found);
    }

    [Fact]
    public void SharedAdviceNamesTheEntryAndSuggestsFileLevelPaths()
    {
        // Act
        var advice = ArchitectReplyValidator.BareDirectoryAdvice("src/x/");

        // Assert
        Assert.Contains("'src/x/' is a bare directory", advice, StringComparison.Ordinal);
        Assert.Contains("src/x/<file>.cs", advice, StringComparison.Ordinal);
    }

    [Fact]
    public void BulletedMultiLineTouchesAreJudgedPerEntry()
    {
        // Arrange
        var note = Header + ValidDesign.Replace("STATUS: DONE", "TOUCHES:\n- src/a.cs\n- tests\nSTATUS: DONE", StringComparison.Ordinal);

        // Act
        IReadOnlyList<string> errors = ArchitectReplyValidator.Validate(note);

        // Assert
        Assert.Contains("'tests'", Assert.Single(errors), StringComparison.Ordinal);
    }

    [Fact]
    public void NoDesignNeededAlsoRejectsBareDirectoryTouch()
    {
        // Arrange
        const string note = Header + "DECISION: NO_DESIGN_NEEDED\nWHY: A one-line doc fix.\nTOUCHES: docs/\nSTATUS: DONE";

        // Act
        IReadOnlyList<string> errors = ArchitectReplyValidator.Validate(note);

        // Assert
        Assert.Single(errors);
    }

    [Theory]
    [InlineData("SPLIT")]
    [InlineData("NEEDS_DECISION")]
    public void ExemptTokensMayListBareDirectories(string token)
    {
        // Arrange
        var note = Header + $"DECISION: {token}\nWHY: Too big.\nTOUCHES: src/OcFleet.Core\nSTATUS: DONE";

        // Act
        IReadOnlyList<string> errors = ArchitectReplyValidator.Validate(note);

        // Assert
        Assert.Empty(errors);
    }
}
