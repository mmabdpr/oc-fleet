using OcFleet.Core;
using TaskStatus = OcFleet.Core.TaskStatus;

namespace OcFleet.Tests;

/// <summary>
/// State-based unit and collaboration coverage for public delivery text. The
/// task body and acceptance text are internal and must never reach a public
/// pull/merge request.
/// </summary>
public sealed class PublicDeliveryTests
{
    [Fact]
    public void ComposePublishesStructuredSectionsAndNeverCopiesBodyOrAcceptance()
    {
        var task = MakeTask(
            body: "internal body with ses_synthetic1234",
            acceptance: "internal acceptance with T-0042",
            touches: ["src/feature.cs"]);

        var text = PublicDelivery.Compose(task);

        Assert.Contains("## Summary", text.Body, StringComparison.Ordinal);
        Assert.Contains("## Changes", text.Body, StringComparison.Ordinal);
        Assert.Contains("## Verification", text.Body, StringComparison.Ordinal);
        Assert.Contains("## Risk", text.Body, StringComparison.Ordinal);
        Assert.Contains("- src/feature.cs", text.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("internal body", text.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("internal acceptance", text.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("ses_synthetic", text.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("T-0042", text.Body, StringComparison.Ordinal);
    }

    [Fact]
    public void ComposeCoversVerificationAndRiskStates()
    {
        Assert.Contains(
            "Automated verification passed.",
            PublicDelivery.Compose(MakeTask(verified: true)).Body,
            StringComparison.Ordinal);
        Assert.Contains(
            "Verification is required.",
            PublicDelivery.Compose(MakeTask(verifyRequired: true)).Body,
            StringComparison.Ordinal);
        Assert.Contains(
            "Verification was not required.",
            PublicDelivery.Compose(MakeTask()).Body,
            StringComparison.Ordinal);
        Assert.Contains(
            "Elevated risk",
            PublicDelivery.Compose(MakeTask(risk: TaskRisk.Risky)).Body,
            StringComparison.Ordinal);
        Assert.Contains(
            "Low risk",
            PublicDelivery.Compose(MakeTask(risk: TaskRisk.Trivial)).Body,
            StringComparison.Ordinal);
        Assert.Contains(
            "Standard risk",
            PublicDelivery.Compose(MakeTask(risk: TaskRisk.Standard)).Body,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("provider-alpha/artifact-42")]
    [InlineData(@"/Users/researcher/project/file.cs")]
    [InlineData(@"C:\Users\researcher\project\file.cs")]
    [InlineData("ses_synthetic1234")]
    [InlineData("session id: synthetic-value")]
    [InlineData("T-0042")]
    [InlineData("fleet/T-0042")]
    [InlineData("see .fleet/worktrees/T-0042")]
    [InlineData("worktree lease checkpoint kanban board")]
    [InlineData("model: provider-alpha/artifact-42")]
    public void RedactRemovesEveryCoveredInternalValue(string input)
    {
        var redacted = PublicDelivery.Redact(input);

        Assert.Contains(PublicDelivery.Redaction, redacted, StringComparison.Ordinal);
        Assert.Empty(PublicDelivery.Matches(redacted));
    }

    [Fact]
    public void RedactUsesConfiguredProviderAndModelValues()
    {
        var config = new FleetConfig();
        config.ReviewModels.Primary = "provider-alpha/artifact-42";
        config.AgentModels.Scout = "scout-runner";

        var text = PublicDelivery.Compose(
            MakeTask(
                title: "raise provider-alpha/artifact-42 and scout-runner",
                body: "provider-alpha/artifact-42 and scout-runner"),
            config);

        Assert.DoesNotContain("provider-alpha", text.Title, StringComparison.Ordinal);
        Assert.DoesNotContain("artifact-42", text.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("scout-runner", text.Body, StringComparison.Ordinal);
        Assert.Contains(PublicDelivery.Redaction, text.Title, StringComparison.Ordinal);
    }

    [Fact]
    public void RedactSkipsBlankAndShortConfiguredTokens()
    {
        Assert.Equal(string.Empty, PublicDelivery.Redact(null));

        var redacted = PublicDelivery.Redact("ab keep", ["", "  ", "ab", "keep", "keep"]);

        Assert.Equal("ab [redacted]", redacted);
    }

    [Fact]
    public void MatchesReportsStructuralAndConfiguredValues()
    {
        var matches = PublicDelivery.Matches(
            "provider-alpha/artifact-42 and scout-runner",
            ["scout-runner", "absent"]);

        Assert.Contains("provider-alpha/artifact-42", matches);
        Assert.Contains("scout-runner", matches);
        Assert.DoesNotContain("absent", matches);
        Assert.Empty(PublicDelivery.Matches("clean text", []));
        Assert.Empty(PublicDelivery.Matches(null));
    }

    [Fact]
    public void RequireSafeRejectsInternalValuesAndAllowsCleanText()
    {
        var error = Assert.Throws<FleetException>(
            () => PublicDelivery.RequireSafe("pull request body", "fleet/T-0042"));

        Assert.Equal("delivery_unsafe", error.Code);
        Assert.Contains("pull request body", error.Message, StringComparison.Ordinal);
        Assert.Equal("clean text", PublicDelivery.RequireSafe("body", "clean text"));
        Assert.Equal(string.Empty, PublicDelivery.RequireSafe("body", null));
    }

    private static FleetTask MakeTask(
        string title = "add sanitized delivery output",
        string body = "",
        string acceptance = "done",
        IReadOnlyList<string>? touches = null,
        TaskRisk risk = TaskRisk.Standard,
        bool verified = false,
        bool verifyRequired = false) =>
        new()
        {
            Id = "T-0001",
            Title = title,
            Body = body,
            Status = TaskStatus.Review,
            Priority = 50,
            Size = TaskSize.S,
            Risk = risk,
            ReviewCount = 0,
            VerifyRequired = verifyRequired,
            Iteration = 1,
            Acceptance = acceptance,
            Touches = touches ?? [],
            Verified = verified,
            CreatedAt = "2026-12-10T00:00:00Z",
            UpdatedAt = "2026-12-10T00:00:00Z",
        };
}
