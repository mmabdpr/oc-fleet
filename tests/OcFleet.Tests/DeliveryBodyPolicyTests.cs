using OcFleet.Core;

namespace OcFleet.Tests;

/// <summary>State-based unit tests for the pure delivery-body query.</summary>
public sealed class DeliveryBodyPolicyTests
{
    private const string Valid =
        "Reviewers could not tell why the delivery changed, so the gate now rejects bodies "
        + "that only list files. Delivery refuses them with a reason; very short notes are "
        + "also refused.";

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  \n ")]
    public void EmptyBodyIsRejected(string? body)
    {
        // Arrange
        var options = new DeliveryBodyConfig();

        // Act
        DeliveryBodyVerdict verdict = DeliveryBodyPolicy.Validate(body, options);

        // Assert
        Assert.False(verdict.Ok);
        Assert.StartsWith("body is empty", verdict.Reason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("See pull request for details.")]
    [InlineData("TBD")]
    [InlineData("## Summary\n\nn/a\n")]
    [InlineData("No description provided")]
    public void PlaceholderBodyIsRejected(string body)
    {
        // Arrange
        var options = new DeliveryBodyConfig();

        // Act
        DeliveryBodyVerdict verdict = DeliveryBodyPolicy.Validate(body, options);

        // Assert
        Assert.False(verdict.Ok);
        Assert.StartsWith("body is a placeholder", verdict.Reason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("- src/a.cs\n- src/b/c.cs\n- README.md")]
    [InlineData("## Changes\n\n- `agents/fleet.md`\n* docs/**\n1. tests/x.cs\n\n## Verification\n\nAll good here.")]
    [InlineData("## Summary\n\n## Changes\n\nsrc\\a.cs")]
    public void FileListOnlyBodyIsRejected(string body)
    {
        // Arrange
        var options = new DeliveryBodyConfig();

        // Act
        DeliveryBodyVerdict verdict = DeliveryBodyPolicy.Validate(body, options);

        // Assert
        Assert.False(verdict.Ok);
        Assert.StartsWith("body is a file list", verdict.Reason, StringComparison.Ordinal);
        Assert.Contains("why", verdict.Reason, StringComparison.Ordinal);
    }

    private const string Title = "docs(testing): split the testing guide into an index and focused pages";

    private static string EchoBody(string title) =>
        "## Summary\n\n" + title + "\n\n## Changes\n\n"
        + string.Join('\n', Enumerable.Range(1, 13).Select(n => $"- docs/testing/page-{n}.md"))
        + "\n\n## Verification\n\nVerification was not required.\n\n"
        + "## Risk\n\nStandard risk: reviewed before merge.";

    [Theory]
    [InlineData(Title)]
    [InlineData("  DOCS(testing):  split the testing guide into an index and focused PAGES ")]
    public void TitleEchoWithAChangesListAndBoilerplateIsRejected(string echoed)
    {
        // Arrange
        var body = EchoBody(echoed);

        // Act
        DeliveryBodyVerdict verdict = DeliveryBodyPolicy.Validate(body, new DeliveryBodyConfig(), [Title, null]);

        // Assert
        Assert.False(verdict.Ok);
        Assert.StartsWith("body is a file list", verdict.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void TitleEchoMatchesTheSecondTitleToo()
    {
        // Arrange
        var body = EchoBody("docs: edited request title");

        // Act
        DeliveryBodyVerdict verdict = DeliveryBodyPolicy.Validate(
            body,
            new DeliveryBodyConfig(),
            [Title, " ", "docs: edited request title"]);

        // Assert
        Assert.False(verdict.Ok);
    }

    [Fact]
    public void RealProseBesideTheTitleIsAccepted()
    {
        // Arrange
        const string body = "## Summary\n\n" + Title + "\n\n" + Valid;

        // Act
        DeliveryBodyVerdict verdict = DeliveryBodyPolicy.Validate(body, new DeliveryBodyConfig(), [Title]);

        // Assert
        Assert.True(verdict.Ok);
    }

    [Fact]
    public void ShortProseIsRejectedAsTooLittleExplanation()
    {
        // Arrange
        var options = new DeliveryBodyConfig();

        // Act
        DeliveryBodyVerdict verdict = DeliveryBodyPolicy.Validate("Fixes a bug.\n- src/a.cs", options);

        // Assert
        Assert.False(verdict.Ok);
        Assert.StartsWith("body has too little explanation", verdict.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void ExplanatoryBodyIsAccepted()
    {
        // Arrange
        var options = new DeliveryBodyConfig();

        // Act
        DeliveryBodyVerdict verdict = DeliveryBodyPolicy.Validate(Valid, options);

        // Assert
        Assert.True(verdict.Ok);
        Assert.Equal(string.Empty, verdict.Reason);
    }

    [Fact]
    public void ProseWithShortPathMentionIsAccepted()
    {
        // Arrange
        const string body = "## Summary\n\nThe gate in `src/Gate.cs` now checks every outgoing body so a "
            + "list of files can no longer be published as the explanation of a change.";

        // Act
        DeliveryBodyVerdict verdict = DeliveryBodyPolicy.Validate(body);

        // Assert
        Assert.True(verdict.Ok);
    }

    [Fact]
    public void VerificationAndRiskSectionsDoNotCountAsExplanation()
    {
        // Arrange
        const string body = "## Summary\n\nShort.\n\n## Verification\n\n" + Valid
            + "\n\n## Risk\n\n" + Valid;

        // Act
        DeliveryBodyVerdict verdict = DeliveryBodyPolicy.Validate(body);

        // Assert
        Assert.False(verdict.Ok);
    }

    [Fact]
    public void DisabledSwitchAcceptsAnyBody()
    {
        // Arrange
        var options = new DeliveryBodyConfig { Enabled = false };

        // Act
        DeliveryBodyVerdict verdict = DeliveryBodyPolicy.Validate(string.Empty, options);

        // Assert
        Assert.True(verdict.Ok);
    }

    [Fact]
    public void CustomPlaceholderPatternReplacesDefaults()
    {
        // Arrange
        var options = new DeliveryBodyConfig { PlaceholderPatterns = ["^forbidden"] };

        // Act
        DeliveryBodyVerdict custom = DeliveryBodyPolicy.Validate("forbidden " + Valid, options);
        DeliveryBodyVerdict builtIn = DeliveryBodyPolicy.Validate("TBD " + Valid, options);

        // Assert
        Assert.False(custom.Ok);
        Assert.True(builtIn.Ok);
    }

    [Fact]
    public void CustomPathPatternAndThresholdApply()
    {
        // Arrange
        var options = new DeliveryBodyConfig { PathPatterns = ["^item-\\d+$"], MinProseChars = 5 };

        // Act
        DeliveryBodyVerdict list = DeliveryBodyPolicy.Validate("- item-1\n- item-2", options);
        DeliveryBodyVerdict prose = DeliveryBodyPolicy.Validate("tiny note", options);

        // Assert
        Assert.False(list.Ok);
        Assert.True(prose.Ok);
    }

    [Fact]
    public void MalformedPatternsFallBackToBuiltInDefaults()
    {
        // Arrange
        var options = new DeliveryBodyConfig
        {
            PlaceholderPatterns = ["(unclosed"],
            PathPatterns = ["[bad"],
        };

        // Act
        DeliveryBodyVerdict placeholder = DeliveryBodyPolicy.Validate("TBD", options);
        DeliveryBodyVerdict files = DeliveryBodyPolicy.Validate("- src/a.cs", options);

        // Assert
        Assert.StartsWith("body is a placeholder", placeholder.Reason, StringComparison.Ordinal);
        Assert.StartsWith("body is a file list", files.Reason, StringComparison.Ordinal);
    }
}
