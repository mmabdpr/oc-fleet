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
    // Test kind: state-based unit test. Public text comes only from structured
    // fields and never copies internal task text or template instructions.
    [Fact]
    public void ComposePublishesStructuredSectionsAndNeverCopiesBodyOrAcceptance()
    {
        // Arrange
        FleetTask task = MakeTask(
            body: "internal body with ses_synthetic1234 and [redacted]",
            acceptance: "internal acceptance with T-0042 and Intended touches (not a final diff)",
            touches: ["src/feature.cs"]);

        // Act
        PublicDeliveryText text = PublicDelivery.Compose(task);

        // Assert
        Assert.Contains("## Summary", text.Body, StringComparison.Ordinal);
        Assert.Contains("## Changes", text.Body, StringComparison.Ordinal);
        Assert.Contains("## Verification", text.Body, StringComparison.Ordinal);
        Assert.Contains("## Risk", text.Body, StringComparison.Ordinal);
        Assert.Contains("- src/feature.cs", text.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("internal body", text.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("internal acceptance", text.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("ses_synthetic", text.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("T-0042", text.Body, StringComparison.Ordinal);
        Assert.DoesNotContain(PublicDelivery.Redaction, text.Body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Intended touches", text.Body, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test. Literal placeholders and internal
    // values are removed rather than echoed into a public title or body.
    [Theory]
    [InlineData("[redacted]")]
    [InlineData("[REDACTED]")]
    [InlineData("[Redacted]")]
    [InlineData("<redacted>")]
    [InlineData("<REDACTED>")]
    [InlineData("<Redacted>")]
    public void ComposeRemovesLiteralPlaceholdersFromTheTitleAndBody(string placeholder)
    {
        // Arrange
        FleetTask task = MakeTask(
            title: "T-0001: Find and fix the source of " + placeholder
                    + " artifacts in commit messages and PR text");

        // Act
        PublicDeliveryText text = PublicDelivery.Compose(task);

        // Assert
        Assert.Equal(
            "chore: Find and fix the source of artifacts in commit messages and PR text",
            text.Title);
        Assert.DoesNotContain(placeholder, text.Title, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(PublicDelivery.Redaction, text.Title, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(PublicDelivery.Redaction, text.Body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<redacted>", text.Body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Intended touches", text.Body, StringComparison.Ordinal);
        Assert.Empty(PublicDelivery.Matches(text.Title));
    }

    // Test kind: state-based unit test. The legacy intended-touches template
    // instruction in a task title is stripped in any letter case instead of
    // being published verbatim.
    [Theory]
    [InlineData("T-0001: fix delivery Intended touches (not a final diff; the delivered diff may include different files): text")]
    [InlineData("T-0001: fix delivery intended touches (NOT A FINAL DIFF): text")]
    public void ComposeRemovesTheLegacyTemplateInstructionFromTheTitle(string title)
    {
        // Arrange
        FleetTask task = MakeTask(title: title);

        // Act
        PublicDeliveryText text = PublicDelivery.Compose(task);

        // Assert
        Assert.Equal("chore: fix delivery text", text.Title);
        Assert.DoesNotContain("Intended touches", text.Title, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("not a final diff", text.Title, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Intended touches", text.Body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("not a final diff", text.Body, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(PublicDelivery.Matches(text.Title));
    }

    // Test kind: state-based unit test. The deferred-details placeholder is
    // removed from generated public text instead of being published as a
    // commit or request body.
    [Theory]
    [InlineData("See pull request for details.")]
    [InlineData("see the pull request for details")]
    [InlineData("See PR for details.")]
    public void ComposeRemovesDeferredDetailsPlaceholderFromTheTitle(string placeholder)
    {
        // Arrange
        FleetTask task = MakeTask(title: "fix(delivery): add guard " + placeholder);

        // Act
        PublicDeliveryText text = PublicDelivery.Compose(task);

        // Assert
        Assert.Equal("fix(delivery): add guard", text.Title);
        Assert.DoesNotContain("pull request for details", text.Body, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(PublicDelivery.Matches(text.Title));
    }

    // Test kind: state-based unit test. A preserved title still gets a body
    // generated from structured task fields, never from existing request text.
    [Fact]
    public void ComposeBodyUsesStructuredTaskFieldsWithTheSuppliedTitle()
    {
        // Arrange
        FleetTask task = MakeTask(title: "original title", touches: ["src/feature.cs"]);
        const string title = "fix(delivery): preserved maintainer title";

        // Act
        var body = PublicDelivery.ComposeBody(task, title);

        // Assert
        Assert.Contains("## Summary\n\n" + title, body, StringComparison.Ordinal);
        Assert.Contains("- src/feature.cs", body, StringComparison.Ordinal);
        Assert.Contains("## Verification", body, StringComparison.Ordinal);
        Assert.Contains("## Risk", body, StringComparison.Ordinal);
        Assert.Empty(PublicDelivery.Matches(body));
    }

    // Test kind: state-based unit test. A title that still carries internal
    // metadata fails closed before it can reach a commit message.
    [Fact]
    public void ComposeBodyRejectsInternalMetadataInTheSuppliedTitle()
    {
        // Arrange
        FleetTask task = MakeTask();
        const string title = "fix(delivery): mention T-0042";

        // Act
        Exception exception = Xunit.Record.Exception(
            () => PublicDelivery.ComposeBody(task, title));

        // Assert
        FleetException error = Assert.IsType<FleetException>(exception);
        Assert.Equal("delivery_unsafe", error.Code);
    }

    // Test kind: state-based unit test. The clean-text check decides whether
    // an existing request field may be preserved across delivery operations.
    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("clean public text", true)]
    [InlineData("clean prose about intended touches", true)]
    [InlineData("title with [redacted] marker", false)]
    [InlineData("title with [REDACTED] marker", false)]
    [InlineData("title with [Redacted] marker", false)]
    [InlineData("title with <redacted> marker", false)]
    [InlineData("title with <REDACTED> marker", false)]
    [InlineData("title with <Redacted> marker", false)]
    [InlineData("## Changes\nIntended touches (not a final diff; the delivered diff may include different files):", false)]
    [InlineData("## Changes\nintended touches (NOT A FINAL DIFF; the delivered diff may include different files):", false)]
    [InlineData("title with T-0042", false)]
    [InlineData("See pull request for details.", false)]
    [InlineData("see the pull request for details", false)]
    [InlineData("See PR for details.", false)]
    [InlineData("## Summary\n\nSee pull request for details.", false)]
    public void IsCleanPublicTextRejectsMissingPlaceholdersTemplateTextAndInternalValues(
        string? text,
        bool expected)
    {
        // Arrange
        var input = text;

        // Act
        var clean = PublicDelivery.IsCleanPublicText(input);

        // Assert
        Assert.Equal(expected, clean);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void IsCleanPublicTextRejectsConfiguredModelValues()
    {
        // Arrange
        const string text = "public text naming artifact-name";
        string[] sensitive = ["artifact-name"];

        // Act
        var clean = PublicDelivery.IsCleanPublicText(text, sensitive);

        // Assert
        Assert.False(clean);
    }

    // Test kind: state-based unit test. Internal metadata is removed from the
    // title while repository-relative paths survive.
    [Fact]
    public void ComposeRemovesInternalMetadataFromTheTitleAndKeepsRepositoryPaths()
    {
        // Arrange
        FleetTask task = MakeTask(title: "T-0001: update src/feature without T-0042");

        // Act
        PublicDeliveryText text = PublicDelivery.Compose(task);

        // Assert
        Assert.Contains("src/feature", text.Title, StringComparison.Ordinal);
        Assert.DoesNotContain("T-0042", text.Title, StringComparison.Ordinal);
        Assert.DoesNotContain("T-0001", text.Title, StringComparison.Ordinal);
        Assert.DoesNotContain(PublicDelivery.Redaction, text.Title, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(PublicDelivery.Matches(text.Title));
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
    [InlineData("provider-alpha/artifact")]
    [InlineData("provider-alpha/artifact#tag-a")]
    [InlineData("provider-alpha/team-beta/artifact")]
    [InlineData("provider-alpha/team-beta/artifact#tag-b")]
    [InlineData("Provider-Alpha/Model-42")]
    [InlineData("PROVIDER-ALPHA/MODEL-42")]
    [InlineData("provider-alpha/team-beta/model-gamma/artifact-42")]
    [InlineData("Provider-Alpha/Team-Beta/Model-Gamma/Artifact-42")]
    [InlineData(@"C:\Users\researcher\project\file.cs")]
    [InlineData("/Users/researcher/project/file.cs")]
    [InlineData("/workspace/researcher/project/file.cs")]
    [InlineData("/Applications/Example.app/Contents/Info.plist")]
    [InlineData("/Library/Frameworks/Example.framework")]
    [InlineData("/usr/local/share/example.conf")]
    [InlineData("/etc/example.conf")]
    [InlineData(@"\\server\share\file.cs")]
    [InlineData("ses_synthetic1234")]
    [InlineData("session id: synthetic-value")]
    [InlineData("T-0042")]
    [InlineData("fleet/T-0042")]
    [InlineData("see .fleet/worktrees/T-0042")]
    [InlineData("task-42")]
    [InlineData("board-7")]
    [InlineData("fleet-12")]
    [InlineData("model: provider-alpha/artifact#tag-a")]
    public void RedactRemovesEveryCoveredInternalValue(string input)
    {
        // Arrange
        var text = input;

        // Act
        var redacted = PublicDelivery.Redact(text);

        // Assert
        Assert.Contains(PublicDelivery.Redaction, redacted, StringComparison.Ordinal);
        Assert.Empty(PublicDelivery.Matches(redacted));
    }

    [Theory]
    [InlineData("fleet board worktree kanban checkpoint lease")]
    [InlineData("chore: add board columns to the fleet UI")]
    [InlineData("docs: explain worktree and kanban settings for the board")]
    public void RedactKeepsOrdinaryProductWordsInProse(string input)
    {
        // Arrange
        var text = input;

        // Act
        var redacted = PublicDelivery.Redact(text);

        // Assert
        Assert.Equal(text, redacted);
        Assert.Empty(PublicDelivery.Matches(text));
    }

    [Theory]
    [InlineData("chore: add board columns to the fleet UI")]
    [InlineData("fix(ui): show checkpoint and lease status on the board")]
    [InlineData("docs: describe worktree and kanban settings")]
    public void ComposeKeepsOrdinaryProductWordsInTheTitle(string title)
    {
        // Arrange
        FleetTask task = MakeTask(title: title);

        // Act
        PublicDeliveryText text = PublicDelivery.Compose(task);

        // Assert
        Assert.Equal(title, text.Title);
        Assert.DoesNotContain(PublicDelivery.Redaction, text.Title, StringComparison.Ordinal);
        Assert.Empty(PublicDelivery.Matches(text.Title));
    }

    [Fact]
    public void ComposeDoesNotRedactHyphenatedSessionProseInTheTitle()
    {
        // Arrange
        FleetTask task = MakeTask(
            title: "chore: extract plugin server, session-state, and loop ports");

        // Act
        PublicDeliveryText text = PublicDelivery.Compose(task);

        // Assert
        Assert.Equal(
            "chore: extract plugin server, session-state, and loop ports",
            text.Title);
        Assert.DoesNotContain(PublicDelivery.Redaction, text.Title, StringComparison.Ordinal);
        Assert.Empty(PublicDelivery.Matches(text.Title));
    }

    [Theory]
    [InlineData("session-state")]
    [InlineData("session-aware")]
    [InlineData("session-timeout")]
    [InlineData("sessions-state")]
    public void RedactKeepsHyphenatedSessionProse(string input)
    {
        // Arrange
        var text = input;

        // Act
        var redacted = PublicDelivery.Redact(input);

        // Assert
        Assert.Equal(text, redacted);
        Assert.Empty(PublicDelivery.Matches(text));
    }

    [Theory]
    [InlineData("ses_synthetic1234")]
    [InlineData("sess_synthetic1234")]
    [InlineData("session_id: synthetic-value")]
    [InlineData("session_id=synthetic-value")]
    [InlineData("session id: synthetic-value")]
    public void RedactRemovesRealSessionIdShapes(string input)
    {
        // Arrange
        var text = input;

        // Act
        var redacted = PublicDelivery.Redact(text);

        // Assert
        Assert.Equal(PublicDelivery.Redaction, redacted);
        Assert.Empty(PublicDelivery.Matches(redacted));
    }

    // Test kind: state-based unit test. Internal paths in touches are omitted
    // instead of being published as placeholders.
    [Fact]
    public void ComposeOmitsUnsafeTouchesInsteadOfEmittingPlaceholders()
    {
        // Arrange
        FleetTask task = MakeTask(
            touches:
            [
                "src/feature.cs",
                "fleet/T-0042",
                "T-0042",
                ".fleet/config.json",
                @"C:\Users\researcher\project\file.cs",
                "[redacted]",
                "[Redacted]",
                "<redacted>",
                "<REDACTED>",
                "Intended touches (not a final diff)",
            ]);

        // Act
        PublicDeliveryText text = PublicDelivery.Compose(task);

        // Assert
        Assert.Contains("- src/feature.cs", text.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("fleet/T-0042", text.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("T-0042", text.Body, StringComparison.Ordinal);
        Assert.DoesNotContain(".fleet", text.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("researcher", text.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("redacted", text.Body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Intended touches", text.Body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("not a final diff", text.Body, StringComparison.OrdinalIgnoreCase);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ComposeListsTouchesWithoutTemplateInstructions()
    {
        // Arrange
        FleetTask task = MakeTask(touches: ["src/feature.cs"]);

        // Act
        PublicDeliveryText text = PublicDelivery.Compose(task);

        // Assert
        Assert.Contains("## Changes", text.Body, StringComparison.Ordinal);
        Assert.Contains("- src/feature.cs", text.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("Intended touches", text.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("not a final diff", text.Body, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ComposeLabelsAnEmptyChangesListCleanly()
    {
        // Arrange
        FleetTask task = MakeTask();

        // Act
        PublicDeliveryText text = PublicDelivery.Compose(task);

        // Assert
        Assert.Contains("## Changes", text.Body, StringComparison.Ordinal);
        Assert.Contains("No changed paths were reported.", text.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("Intended touches", text.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("No intended touches were reported.", text.Body, StringComparison.Ordinal);
    }

    [Fact]
    public void RedactAndComposePreserveRepositoryRelativePaths()
    {
        string[] paths =
        [
            "src/OcFleet.Core/PublicDelivery.cs",
            "tests/OcFleet.Tests/PublicDeliveryTests.cs",
            "docs/DELIVERY.md",
            "plugin/src",
            "config/example.json",
            "config/fleet.example.json",
        ];

        PublicDeliveryText text = PublicDelivery.Compose(MakeTask(touches: paths));

        foreach (var path in paths)
        {
            Assert.Contains("- " + path, text.Body, StringComparison.Ordinal);
        }

        Assert.Empty(PublicDelivery.Matches(string.Join('\n', paths)));
    }

    [Theory]
    [InlineData("config/fleet.example.json")]
    [InlineData("config/fleet.example.json,")]
    [InlineData("docs/fleet-guide.md")]
    [InlineData("docs/fleet/guide.md")]
    [InlineData("docs/fleet/guide.md!")]
    [InlineData("plugin/fleet-tools")]
    public void RedactKeepsPathComponentsThatContainProcessWords(string path)
    {
        // Arrange
        var text = path;

        // Act
        var redacted = PublicDelivery.Redact(text);

        // Assert
        Assert.Equal(path, redacted);
        Assert.Empty(PublicDelivery.Matches(path));
    }

    [Theory]
    [InlineData("fleet/release-notes.md", "[redacted]")]
    [InlineData("branch fleet/feature-notes.md is stale", "branch [redacted] is stale")]
    [InlineData("see x/fleet/notes here", "see x/[redacted] here")]
    public void RedactRemovesFleetPrefixedBranchLikeTokens(string input, string expected)
    {
        // Arrange
        var text = input;

        // Act
        var redacted = PublicDelivery.Redact(text);

        // Assert
        Assert.Equal(expected, redacted);
        Assert.Empty(PublicDelivery.Matches(redacted));
    }

    [Fact]
    public void DeliveryDocumentationMatchesTheProviderModelSegmentMatcher()
    {
        var document = File.ReadAllText(Path.Combine(RepositoryRoot(), "docs", "DELIVERY.md"));
        var normalized = string.Join(
            ' ',
            document.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

        Assert.Contains("with one or more segments", normalized, StringComparison.Ordinal);
        Assert.DoesNotContain("one to three", normalized, StringComparison.Ordinal);
    }

    [Fact]
    public void RedactUsesLegacyPerFamilyConfigValues()
    {
        // Arrange
        const string legacy =
            """
            {
              "schema": 1,
              "review_models": {
                "alpha": "vendor-beta/model-two#tag-b",
                "gamma": "artifact-name"
              },
              "agent_models": {
                "worker": "worker-model"
              },
              "base_branch": "dev"
            }
            """;

        // Act
        PublicDeliveryText text = PublicDelivery.Compose(
            MakeTask(
                title: "raise model-two and artifact-name and worker-model",
                body: "internal body leaks vendor-beta/model-two#tag-b"),
            new FleetConfig(),
            legacy);

        // Assert
        Assert.DoesNotContain("model-two", text.Title, StringComparison.Ordinal);
        Assert.DoesNotContain("artifact-name", text.Title, StringComparison.Ordinal);
        Assert.DoesNotContain("worker-model", text.Title, StringComparison.Ordinal);
        Assert.DoesNotContain("tag-b", text.Title, StringComparison.Ordinal);
        Assert.DoesNotContain("internal body", text.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("model-two", text.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("artifact-name", text.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("worker-model", text.Body, StringComparison.Ordinal);
        Assert.DoesNotContain(PublicDelivery.Redaction, text.Title, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(PublicDelivery.Redaction, text.Body, StringComparison.OrdinalIgnoreCase);
        Assert.NotEmpty(text.Title);

        IReadOnlyList<string> sensitive = PublicDelivery.SensitiveValues(new FleetConfig(), legacy);
        Assert.Contains("model-two", sensitive);
        Assert.Contains("artifact-name", sensitive);
        Assert.DoesNotContain("tag-b", sensitive);
    }

    [Fact]
    public void ComposeSanitizesTheRawTitleBeforeCommitMessageTruncates()
    {
        // Arrange
        var title = new string('a', FleetValues.CommitSubjectWidth - 18) + " artifact-name";

        // Act
        PublicDeliveryText text = PublicDelivery.Compose(
            MakeTask(title: title),
            new FleetConfig(),
            """{"review_models":{"alpha":"artifact-name"}}""");

        // Assert
        Assert.DoesNotContain("artifact", text.Title, StringComparison.Ordinal);
        Assert.DoesNotContain(PublicDelivery.Redaction, text.Title, StringComparison.OrdinalIgnoreCase);
        Assert.True(text.Title.Length <= FleetValues.CommitSubjectWidth);
    }

    [Fact]
    public void ComposeStripsALeadingTaskPrefixBeforeRedactingAndSanitizing()
    {
        // Arrange
        FleetTask task = MakeTask(title: "T-0042: raise artifact-name for delivery");

        // Act
        PublicDeliveryText text = PublicDelivery.Compose(
            task,
            new FleetConfig(),
            """{"review_models":{"alpha":"artifact-name"}}""");

        // Assert
        Assert.Equal("chore: raise for delivery", text.Title);
        Assert.DoesNotContain(PublicDelivery.Redaction, text.Title, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("artifact-name", text.Title, StringComparison.Ordinal);
        Assert.DoesNotContain("T-0042", text.Title, StringComparison.Ordinal);
        Assert.DoesNotContain("T-0042", text.Body, StringComparison.Ordinal);
    }

    [Fact]
    public void ComposeKeepsAConventionalSubjectAfterStrippingTheTaskPrefix()
    {
        PublicDeliveryText text = PublicDelivery.Compose(
            MakeTask(title: "T-0042: fix(delivery): sanitize reused request text"));

        Assert.Equal("fix(delivery): sanitize reused request text", text.Title);
        Assert.DoesNotContain("T-0042", text.Title, StringComparison.Ordinal);
        Assert.DoesNotContain("T-0042", text.Body, StringComparison.Ordinal);
    }

    [Fact]
    public void ConfigValuesHandlesMissingUnrelatedAndMalformedPayloads()
    {
        Assert.Empty(PublicDelivery.ConfigValues(null));
        Assert.Empty(PublicDelivery.ConfigValues("   "));
        Assert.Empty(PublicDelivery.ConfigValues("[]"));
        Assert.Empty(PublicDelivery.ConfigValues("""{"base_branch":"dev"}"""));

        IReadOnlyList<string> values = PublicDelivery.ConfigValues(
            """
            {
              "review_models": { "alpha": "one-model", "beta": ["two-model"] },
              "agent_models": { "worker": "three-model" }
            }
            """);

        Assert.Equal(3, values.Count);
        Assert.Contains("one-model", values);
        Assert.Contains("two-model", values);
        Assert.Contains("three-model", values);

        FleetException error = Assert.Throws<FleetException>(() => PublicDelivery.ConfigValues("{ not json"));
        Assert.Equal("delivery_unsafe", error.Code);
    }

    [Fact]
    public void RedactUsesConfiguredProviderAndModelValues()
    {
        // Arrange
        var config = new FleetConfig();
        config.ReviewModels.Primary = "provider-alpha/artifact-42";
        config.AgentModels.Scout = "scout-runner";

        // Act
        PublicDeliveryText text = PublicDelivery.Compose(
            MakeTask(
                title: "raise provider-alpha/artifact-42 and scout-runner",
                body: "provider-alpha/artifact-42 and scout-runner"),
            config);

        // Assert
        Assert.DoesNotContain("provider-alpha", text.Title, StringComparison.Ordinal);
        Assert.DoesNotContain("artifact-42", text.Title, StringComparison.Ordinal);
        Assert.DoesNotContain("scout-runner", text.Title, StringComparison.Ordinal);
        Assert.DoesNotContain("provider-alpha", text.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("artifact-42", text.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("scout-runner", text.Body, StringComparison.Ordinal);
        Assert.DoesNotContain(PublicDelivery.Redaction, text.Title, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(PublicDelivery.Redaction, text.Body, StringComparison.OrdinalIgnoreCase);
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
        IReadOnlyList<string> matches = PublicDelivery.Matches(
            "provider-alpha/artifact-42 and scout-runner",
            ["scout-runner", "absent"]);

        Assert.Contains("provider-alpha/artifact-42", matches);
        Assert.Contains("scout-runner", matches);
        Assert.DoesNotContain("absent", matches);
        Assert.Empty(PublicDelivery.Matches("clean text", []));
        Assert.Empty(PublicDelivery.Matches(null));
    }

    [Fact]
    public void RequireSafeRejectsInternalValues()
    {
        // Arrange
        const string internalText = "fleet/T-0042";

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => PublicDelivery.RequireSafe("pull request body", internalText));

        // Assert
        Assert.Equal("delivery_unsafe", error.Code);
        Assert.Contains("pull request body", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("clean text")]
    [InlineData(null)]
    public void RequireSafeAllowsCleanText(string? text)
    {
        // Arrange
        var input = text;

        // Act
        var safe = PublicDelivery.RequireSafe("body", input);

        // Assert
        Assert.Equal(text ?? string.Empty, safe);
    }

    [Fact]
    public void RequireSafeAllowsDescriptiveOrdinaryWords()
    {
        // Arrange
        const string text = "chore: add board columns to the fleet UI";

        // Act
        var safe = PublicDelivery.RequireSafe("pull request title", text);

        // Assert
        Assert.Equal(text, safe);
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null
               && !File.Exists(Path.Combine(directory.FullName, "OcFleet.slnx")))
        {
            directory = directory.Parent;
        }

        if (directory is null)
        {
            throw new InvalidOperationException("could not locate OcFleet.slnx");
        }

        return directory.FullName;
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
