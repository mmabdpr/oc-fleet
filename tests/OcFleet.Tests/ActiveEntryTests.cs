using System.Text.Json;
using Microsoft.Data.Sqlite;
using OcFleet.Core;
using TaskStatus = OcFleet.Core.TaskStatus;

namespace OcFleet.Tests;

/// <summary>
/// State-based unit tests for the Active-entry declaration parser, runtime/shipped
/// policy, and config; collaboration tests for the gate and its decorators using
/// recording ports and process runners; contract tests for the diff adapter; and a
/// board-backed source test over real SQLite.
/// </summary>
public sealed class ActiveEntryTests
{
    // ------------------------------------------------------------ parser

    // Test kind: state-based unit test.
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("No declaration here.")]
    public void ParserReturnsMissingWhenNoDeclarationExists(string? body)
    {
        // Act
        ActiveEntryDeclaration declaration = ActiveEntryDeclarationParser.Parse(body);

        // Assert
        Assert.Equal(ActiveEntryDeclarationKind.Missing, declaration.Kind);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ParserReadsDeclaredEntryAndProofFromTaskBody()
    {
        // Arrange
        const string body =
            "Change the shipped GUI action.\n"
            + "Active-entry:\n"
            + "Keep the shipped entrypoint.\n"
            + "Entry: plugin/gui/init.js\n"
            + "Proof: node --test plugin/test/gui.test.mjs && node plugin/gui/init.js\n"
            + "\n"
            + "CQRS: not applicable — local behavior";

        // Act
        ActiveEntryDeclaration declaration = ActiveEntryDeclarationParser.Parse(body);

        // Assert
        Assert.Equal(ActiveEntryDeclarationKind.Declared, declaration.Kind);
        Assert.Equal("plugin/gui/init.js", declaration.Entry);
        Assert.Equal("node --test plugin/test/gui.test.mjs && node plugin/gui/init.js", declaration.Proof);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("Active-entry: not applicable — documentation only", "documentation only")]
    [InlineData("Active-entry: not applicable - mechanical rename", "mechanical rename")]
    [InlineData("Active-entry: not applicable: docs", "docs")]
    public void ParserReadsNotApplicableWithReason(string body, string expectedReason)
    {
        // Act
        ActiveEntryDeclaration declaration = ActiveEntryDeclarationParser.Parse(body);

        // Assert
        Assert.Equal(ActiveEntryDeclarationKind.NotApplicable, declaration.Kind);
        Assert.Equal(expectedReason, declaration.Detail);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("Active-entry: not applicable")]
    [InlineData("Active-entry: not applicable — ")]
    public void ParserRejectsNotApplicableWithoutReason(string body)
    {
        // Act
        ActiveEntryDeclaration declaration = ActiveEntryDeclarationParser.Parse(body);

        // Assert
        Assert.Equal(ActiveEntryDeclarationKind.Invalid, declaration.Kind);
        Assert.Contains("reason", declaration.Detail, StringComparison.OrdinalIgnoreCase);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ParserRejectsInlinePayloadOnTheMarkerLine()
    {
        // Arrange
        const string body = "Active-entry: Entry: plugin/gui/init.js";

        // Act
        ActiveEntryDeclaration declaration = ActiveEntryDeclarationParser.Parse(body);

        // Assert
        Assert.Equal(ActiveEntryDeclarationKind.Invalid, declaration.Kind);
        Assert.Contains("Entry:", declaration.Detail, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("Active-entry:\nEntry: plugin/gui/init.js", "Proof:")]
    [InlineData("Active-entry:\nProof: node plugin/gui/init.js", "Entry:")]
    [InlineData("Active-entry:\n\nCQRS: not applicable", "Entry: and Proof:")]
    public void ParserRejectsDeclaredBlockWithMissingFields(string body, string expectedMissing)
    {
        // Act
        ActiveEntryDeclaration declaration = ActiveEntryDeclarationParser.Parse(body);

        // Assert
        Assert.Equal(ActiveEntryDeclarationKind.Invalid, declaration.Kind);
        Assert.Contains(expectedMissing, declaration.Detail, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ParserStopsAtTheNextBlockMarker()
    {
        // Arrange
        const string body =
            "Active-entry:\n"
            + "Entry: dist/cli.js\n"
            + "Proof: node dist/cli.js --version\n"
            + "CQRS: not applicable — docs";

        // Act
        ActiveEntryDeclaration declaration = ActiveEntryDeclarationParser.Parse(body);

        // Assert
        Assert.Equal(ActiveEntryDeclarationKind.Declared, declaration.Kind);
        Assert.Equal("node dist/cli.js --version", declaration.Proof);
    }

    // ------------------------------------------------------------ policy

    // Test kind: state-based unit test.
    [Fact]
    public void RuntimeChangesMatchesConfiguredPatternsAndSkipsDocsAndTests()
    {
        // Arrange
        ActiveEntryConfig config = new();
        string[] changed =
        [
            "src/OcFleet.Core/ActiveEntryGate.cs",
            "plugin/src/gui.tsx",
            "docs/ACTIVE-ENTRY-PLAYBOOK.md",
            "tests/OcFleet.Tests/ActiveEntryTests.cs",
            "plugin/test/gui.test.mjs",
            "config/fleet.example.json",
        ];

        // Act
        IReadOnlyList<string> runtime = ActiveEntryPolicy.RuntimeChanges(changed, config);

        // Assert
        Assert.Equal(["plugin/src/gui.tsx", "src/OcFleet.Core/ActiveEntryGate.cs"], runtime);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("plugin/vitest.config.ts")]
    [InlineData("plugin/vitest.workspace.json")]
    [InlineData("src/web/jest.config.cjs")]
    [InlineData("apps/board/playwright.config.mjs")]
    [InlineData("packages/core/vitest.config.mts")]
    [InlineData("lib/jest.config.json")]
    public void RuntimeChangesIgnoresTestRunnerConfig(string path)
    {
        // Arrange
        ActiveEntryConfig config = new();

        // Act
        IReadOnlyList<string> runtime = ActiveEntryPolicy.RuntimeChanges([path], config);

        // Assert
        Assert.Empty(runtime);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("plugin/src/gui.tsx")]
    [InlineData("plugin/src/vitest-helpers.ts")]
    [InlineData("plugin/src/my-vitest.config.ts")]
    [InlineData("plugin/vite.config.ts")]
    [InlineData("plugin/package.json")]
    [InlineData("plugin/tsconfig.json")]
    [InlineData("src/OcFleet.Core/ActiveEntryGate.cs")]
    [InlineData("packages/core/index.ts")]
    public void RuntimeChangesKeepsRuntimeAndShippedFiles(string path)
    {
        // Arrange
        ActiveEntryConfig config = new();

        // Act
        IReadOnlyList<string> runtime = ActiveEntryPolicy.RuntimeChanges([path], config);

        // Assert
        Assert.Equal([path], runtime);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void RuntimeChangesHonorsCustomAndEmptyPatterns()
    {
        // Arrange
        ActiveEntryConfig custom = new() { RuntimePatterns = ["^tools/.*\\.cs$"] };
        ActiveEntryConfig none = new() { RuntimePatterns = [] };

        // Act
        IReadOnlyList<string> customRuntime = ActiveEntryPolicy.RuntimeChanges(["tools/Run.cs", "src/App.cs"], custom);
        IReadOnlyList<string> noRuntime = ActiveEntryPolicy.RuntimeChanges(["src/App.cs"], none);

        // Assert
        Assert.Equal(["tools/Run.cs"], customRuntime);
        Assert.Empty(noRuntime);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("plugin/gui/init.js", true)]
    [InlineData("./plugin/gui/init.js", true)]
    [InlineData("dist/cli.js", true)]
    [InlineData("src/OcFleet.Cli/bin/Release/net11.0/oc-fleet", true)]
    [InlineData("target/release/oc-fleet", true)]
    [InlineData("plugin/src/gui.tsx", false)]
    [InlineData("../plugin/gui/init.js", false)]
    [InlineData("src/OcFleet.Core/ActiveEntryGate.cs", false)]
    public void ShippedEntryMatchesConfiguredShippedPatterns(string entry, bool expected)
    {
        // Arrange
        ActiveEntryConfig config = new();

        // Act
        bool shipped = ActiveEntryPolicy.IsShippedEntry(entry, config);

        // Assert
        Assert.Equal(expected, shipped);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("plugin/gui/init.js", true)]
    [InlineData("./plugin/gui/init.js", true)]
    [InlineData("plugin\\gui\\init.js", true)]
    [InlineData("", false)]
    [InlineData("/abs/path.js", false)]
    [InlineData("C:/win/path.js", false)]
    [InlineData("a//b.js", false)]
    [InlineData("a/./b.js", false)]
    [InlineData("../escape.js", false)]
    public void EntryPathValidationRejectsUnsafePaths(string entry, bool expected)
    {
        // Act
        bool valid = ActiveEntryPolicy.IsValidEntryPath(entry, out string problem);

        // Assert
        Assert.Equal(expected, valid);
        if (expected)
        {
            Assert.Equal(string.Empty, problem);
        }
        else
        {
            Assert.NotEqual(string.Empty, problem);
        }
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("node --test plugin/test/gui.test.mjs && node plugin/gui/init.js", "plugin/gui/init.js", true)]
    [InlineData("node .\\dist\\cli.js --version", "dist/cli.js", true)]
    [InlineData("node --test plugin/test/other.test.mjs", "plugin/gui/init.js", false)]
    [InlineData("", "plugin/gui/init.js", false)]
    [InlineData("node plugin/gui/init.js", "", false)]
    public void ProofReferencesEntryRequiresTheExactDeclaredPath(string proof, string entry, bool expected)
    {
        // Act
        bool references = ActiveEntryPolicy.ProofReferencesEntry(proof, entry);

        // Assert
        Assert.Equal(expected, references);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("verified with node plugin/gui/init.js", "node plugin/gui/init.js", true)]
    [InlineData("verified with node plugin/gui/init.js", "node plugin/gui/init.js --help", false)]
    [InlineData(null, "node plugin/gui/init.js", false)]
    [InlineData("anything", "", false)]
    public void ContainsProofRequiresTheExactProofCommand(string? evidence, string proof, bool expected)
    {
        // Act
        bool contains = ActiveEntryPolicy.ContainsProof(evidence, proof);

        // Assert
        Assert.Equal(expected, contains);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void RecordedProofComesFromSubmittedEventsOrVerificationEvidence()
    {
        // Arrange
        const string proof = "node plugin/gui/init.js";
        FleetTask submitted = EntryTask(
            "Active-entry:\nEntry: plugin/gui/init.js\nProof: node plugin/gui/init.js",
            events: [SubmittedEvent("ran " + proof)]);
        FleetTask verified = EntryTask(
            "Active-entry:\nEntry: plugin/gui/init.js\nProof: node plugin/gui/init.js",
            verifications: [Verification("verified " + proof)]);
        FleetTask failedVerification = EntryTask(
            "Active-entry:\nEntry: plugin/gui/init.js\nProof: node plugin/gui/init.js",
            verifications: [Verification("verified " + proof, VerificationStatus.Fail)]);
        FleetTask none = EntryTask("Active-entry:\nEntry: plugin/gui/init.js\nProof: node plugin/gui/init.js");

        // Act
        bool fromEvent = ActiveEntryPolicy.HasRecordedProof(submitted, proof);
        bool fromVerification = ActiveEntryPolicy.HasRecordedProof(verified, proof);
        bool failed = ActiveEntryPolicy.HasRecordedProof(failedVerification, proof);
        bool missing = ActiveEntryPolicy.HasRecordedProof(none, proof);

        // Assert
        Assert.True(fromEvent);
        Assert.True(fromVerification);
        Assert.False(failed);
        Assert.False(missing);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("wrong")]
    [InlineData(null)]
    public void RecordedProofIgnoresMalformedSubmittedEvents(string? candidate)
    {
        // Arrange
        string data = candidate is null
            ? "{\"evidence\":42}"
            : $"{{\"evidence\":\"{candidate}\"}}";
        FleetTask task = EntryTask(
            "Active-entry:\nEntry: plugin/gui/init.js\nProof: node plugin/gui/init.js",
            events:
            [
                new TaskEventRecord { Id = 1, TaskId = "T-0001", At = "now", Kind = "claimed", Data = Json("{}") },
                new TaskEventRecord { Id = 2, TaskId = "T-0001", At = "now", Kind = "submitted", Data = Json("\"text\"") },
                new TaskEventRecord { Id = 3, TaskId = "T-0001", At = "now", Kind = "submitted", Data = Json("{}") },
                new TaskEventRecord { Id = 4, TaskId = "T-0001", At = "now", Kind = "submitted", Data = Json(data) },
            ]);

        // Act
        bool recorded = ActiveEntryPolicy.HasRecordedProof(task, "node plugin/gui/init.js");

        // Assert
        Assert.False(recorded);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void InvalidPatternFailsWithAStableConfigError()
    {
        // Arrange
        ActiveEntryConfig config = new() { RuntimePatterns = ["["] };

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => ActiveEntryPolicy.RuntimeChanges(["src/App.cs"], config));

        // Assert
        Assert.Equal("invalid_config", error.Code);
        Assert.Contains("pattern", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    // ------------------------------------------------------------ config

    // Test kind: state-based unit test.
    [Fact]
    public void ConfigDefaultsAndParsesActiveEntrySettings()
    {
        // Arrange
        const string json =
            "{\"active_entry\":{\"enabled\":false,\"runtime_patterns\":[\"^tools/\"],"
            + "\"shipped_patterns\":[\"^release/\"],\"proof_timeout_seconds\":45}}";

        // Act
        FleetConfig defaults = FleetConfig.Parse("{}", "config.json", TestFiles.FileSystem);
        FleetConfig parsed = FleetConfig.Parse(json, "config.json", TestFiles.FileSystem);

        // Assert
        Assert.True(defaults.ActiveEntry.Enabled);
        Assert.Equal(120, defaults.ActiveEntry.ProofTimeoutSeconds);
        Assert.Equal(ActiveEntryPolicy.DefaultRuntimePatterns, defaults.ActiveEntry.RuntimePatterns);
        Assert.Equal(ActiveEntryPolicy.DefaultShippedPatterns, defaults.ActiveEntry.ShippedPatterns);
        Assert.False(parsed.ActiveEntry.Enabled);
        Assert.Equal(["^tools/"], parsed.ActiveEntry.RuntimePatterns);
        Assert.Equal(["^release/"], parsed.ActiveEntry.ShippedPatterns);
        Assert.Equal(45, parsed.ActiveEntry.ProofTimeoutSeconds);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ConfigRestoresDefaultActiveEntryListsFromExplicitNulls()
    {
        // Arrange
        const string json =
            "{\"active_entry\":{\"runtime_patterns\":null,\"shipped_patterns\":null}}";

        // Act
        FleetConfig parsed = FleetConfig.Parse(json, "config.json", TestFiles.FileSystem);
        FleetConfig nullSection = FleetConfig.Parse("{\"active_entry\":null}", "config.json", TestFiles.FileSystem);

        // Assert
        Assert.Equal(ActiveEntryPolicy.DefaultRuntimePatterns, parsed.ActiveEntry.RuntimePatterns);
        Assert.Equal(ActiveEntryPolicy.DefaultShippedPatterns, parsed.ActiveEntry.ShippedPatterns);
        Assert.True(nullSection.ActiveEntry.Enabled);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ConfigParsesApprovedProofsAndPackageManifests()
    {
        // Arrange
        const string json =
            "{\"active_entry\":{\"proofs\":{\"gui-proof\":\"node plugin/gui/init.js\"},"
            + "\"approved_proofs\":[\"gui-proof\"],"
            + "\"package_manifests\":[\"plugin/package.json\"]}}";

        // Act
        FleetConfig parsed = FleetConfig.Parse(json, "config.json", TestFiles.FileSystem);

        // Assert
        Assert.Equal("node plugin/gui/init.js", parsed.ActiveEntry.Proofs["gui-proof"]);
        Assert.Equal(["gui-proof"], parsed.ActiveEntry.ApprovedProofs);
        Assert.Equal(["plugin/package.json"], parsed.ActiveEntry.PackageManifests);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ConfigRestoresDefaultProofAndManifestListsFromExplicitNulls()
    {
        // Arrange
        const string json =
            "{\"active_entry\":{\"proofs\":null,\"approved_proofs\":null,\"package_manifests\":null}}";

        // Act
        FleetConfig parsed = FleetConfig.Parse(json, "config.json", TestFiles.FileSystem);

        // Assert
        Assert.Empty(parsed.ActiveEntry.Proofs);
        Assert.Empty(parsed.ActiveEntry.ApprovedProofs);
        Assert.Empty(parsed.ActiveEntry.PackageManifests);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("{\"active_entry\":{\"proofs\":{\"\":\"echo x\"}}}", "identifiers")]
    [InlineData("{\"active_entry\":{\"proofs\":{\" gui\":\"echo x\"}}}", "identifiers")]
    [InlineData("{\"active_entry\":{\"proofs\":{\"gui\":\" \"}}}", "command")]
    [InlineData("{\"active_entry\":{\"proofs\":{\"gui\":\"echo gui\"},\"approved_proofs\":[\"\"]}}", "approved_proofs")]
    [InlineData("{\"active_entry\":{\"proofs\":{\"gui\":\"echo gui\"},\"approved_proofs\":[\" gui\"]}}", "approved_proofs")]
    [InlineData("{\"active_entry\":{\"proofs\":{\"gui\":\"echo gui\"},\"approved_proofs\":[\"gui\",\"gui\"]}}", "duplicate")]
    [InlineData("{\"active_entry\":{\"proofs\":{\"gui\":\"echo gui\"},\"approved_proofs\":[\"missing\"]}}", "not defined")]
    [InlineData("{\"active_entry\":{\"package_manifests\":[\"../package.json\"]}}", "package_manifests")]
    [InlineData("{\"active_entry\":{\"package_manifests\":[\"plugin/package.json\",\"./plugin/package.json\"]}}", "duplicate")]
    public void ConfigRejectsInvalidProofAndManifestSettings(string json, string expectedText)
    {
        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => FleetConfig.Parse(json, "config.json", TestFiles.FileSystem));

        // Assert
        Assert.Equal("invalid_config", error.Code);
        Assert.Contains(expectedText, error.Message, StringComparison.OrdinalIgnoreCase);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ApprovedProofCommandResolvesApprovedProofId()
    {
        // Arrange
        var config = new ActiveEntryConfig();
        config.Proofs["gui-proof"] = "  node plugin/gui/init.js  ";
        config.ApprovedProofs.Add("gui-proof");

        // Act
        string? resolved = ActiveEntryPolicy.ApprovedProofCommand(config, "gui-proof");

        // Assert
        Assert.Equal("node plugin/gui/init.js", resolved);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ApprovedProofCommandResolvesExactApprovedCommand()
    {
        // Arrange
        var config = new ActiveEntryConfig();
        config.Proofs["gui-proof"] = "node plugin/gui/init.js";
        config.ApprovedProofs.Add("gui-proof");

        // Act
        string? resolved = ActiveEntryPolicy.ApprovedProofCommand(config, "node plugin/gui/init.js");

        // Assert
        Assert.Equal("node plugin/gui/init.js", resolved);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("   ")]
    [InlineData("node other.js")]
    public void ApprovedProofCommandRejectsBlankOrUnapprovedProposals(string proposal)
    {
        // Arrange
        var config = new ActiveEntryConfig();
        config.Proofs["gui-proof"] = "node plugin/gui/init.js";
        config.ApprovedProofs.Add("gui-proof");

        // Act
        string? resolved = ActiveEntryPolicy.ApprovedProofCommand(config, proposal);

        // Assert
        Assert.Null(resolved);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ApprovedProofCommandReturnsNullWhenNothingIsApproved()
    {
        // Arrange
        var config = new ActiveEntryConfig();
        config.Proofs["gui-proof"] = "node plugin/gui/init.js";

        // Act
        string? resolved = ActiveEntryPolicy.ApprovedProofCommand(config, "gui-proof");

        // Assert
        Assert.Null(resolved);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("{bad", null)]
    [InlineData("\"text\"", null)]
    [InlineData("{}", null)]
    [InlineData("{\"evidence\":42}", null)]
    [InlineData("{\"evidence\":\"ok\"}", "ok")]
    public void SubmittedEvidenceParsesEventPayloadEvidence(string? dataJson, string? expected)
    {
        // Act
        string? evidence = ActiveEntryPolicy.SubmittedEvidence(dataJson);

        // Assert
        Assert.Equal(expected, evidence);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void RecordedProofAcceptsDirectSubmittedEvidence()
    {
        // Arrange
        const string proof = "node plugin/gui/init.js";
        string[] submitted = ["ran " + proof];

        // Act
        bool recorded = ActiveEntryPolicy.HasRecordedProof(submitted, null, proof);

        // Assert
        Assert.True(recorded);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void RecordedProofAcceptsPassingVerificationEvidence()
    {
        // Arrange
        const string proof = "node plugin/gui/init.js";
        VerificationRecord[] passing = [Verification("ran " + proof)];

        // Act
        bool recorded = ActiveEntryPolicy.HasRecordedProof([], passing, proof);

        // Assert
        Assert.True(recorded);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void RecordedProofRejectsFailedVerificationEvidence()
    {
        // Arrange
        const string proof = "node plugin/gui/init.js";
        VerificationRecord[] failing = [Verification("ran " + proof, VerificationStatus.Fail)];

        // Act
        bool recorded = ActiveEntryPolicy.HasRecordedProof([], failing, proof);

        // Assert
        Assert.False(recorded);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void RecordedProofRejectsMissingEvidence()
    {
        // Arrange
        const string proof = "node plugin/gui/init.js";

        // Act
        bool recorded = ActiveEntryPolicy.HasRecordedProof([], null, proof);

        // Assert
        Assert.False(recorded);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("{\"active_entry\":{\"proof_timeout_seconds\":0}}", "proof_timeout_seconds")]
    [InlineData("{\"active_entry\":{\"proof_timeout_seconds\":3601}}", "proof_timeout_seconds")]
    [InlineData("{\"active_entry\":{\"runtime_patterns\":[\"[\"]}}", "runtime_patterns")]
    [InlineData("{\"active_entry\":{\"shipped_patterns\":[\"(\"]}}", "shipped_patterns")]
    public void ConfigRejectsInvalidActiveEntrySettings(string json, string expectedField)
    {
        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => FleetConfig.Parse(json, "config.json", TestFiles.FileSystem));

        // Assert
        Assert.Equal("invalid_config", error.Code);
        Assert.Contains(expectedField, error.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ExampleConfigDocumentsEnabledActiveEntryPolicy()
    {
        // Arrange
        var path = Path.Combine(RepositoryRoot(), "config", "fleet.example.json");
        string json = File.ReadAllText(path);
        using var document = JsonDocument.Parse(json);

        // Act
        JsonElement active = document.RootElement.GetProperty("active_entry");
        ActiveEntryConfig parsed = JsonSerializer.Deserialize<ActiveEntryConfig>(
            active.GetRawText(),
            FleetJson.ConfigOptions)!;
        var runtimePatterns = active.GetProperty("runtime_patterns").EnumerateArray()
            .Select(element => element.GetString()!)
            .ToArray();

        // Assert
        Assert.True(parsed.Enabled);
        Assert.Equal(120, parsed.ProofTimeoutSeconds);
        Assert.Equal(ActiveEntryPolicy.DefaultRuntimePatterns, runtimePatterns);
        Assert.Contains("^plugin/gui/", parsed.ShippedPatterns);
    }

    // ------------------------------------------------------------ diff adapter

    // Test kind: contract test of the git diff adapter over a narrow fake.
    [Fact]
    public void DiffAdapterRunsNameOnlyDiffAgainstBaseAndRequestedHead()
    {
        // Arrange
        var git = new FakeGit(new GitResult(0, "src/A.cs\nplugin/gui/init.js\nsrc/A.cs\n\n", string.Empty));
        var source = new GitActiveEntryDiffSource(git, "root", () => "origin/main");

        // Act
        IReadOnlyList<string>? paths = source.ChangedPaths("T-1", "abc123");

        // Assert
        Assert.Equal(["src/A.cs", "plugin/gui/init.js"], paths);
        Assert.Equal(
            ["-c", "core.quotepath=off", "diff", "--name-only", "--no-renames", "--no-ext-diff", "origin/main...abc123"],
            git.Arguments);
    }

    // Test kind: contract test of the git diff adapter over a narrow fake.
    [Fact]
    public void DiffAdapterUsesTaskBranchWhenHeadIsAbsent()
    {
        // Arrange
        var git = new FakeGit(new GitResult(0, "src/A.cs\n", string.Empty));
        var source = new GitActiveEntryDiffSource(git, "root", () => "main");

        // Act
        IReadOnlyList<string>? paths = source.ChangedPaths("T-1", null);

        // Assert
        Assert.Equal(["src/A.cs"], paths);
        Assert.Equal("main...fleet/T-1", git.Arguments[^1]);
    }

    // Test kind: contract test of the git diff adapter over a narrow fake.
    [Fact]
    public void DiffAdapterReturnsNullWhenDiffFailsOrExceedsTheCap()
    {
        // Arrange
        var failed = new GitActiveEntryDiffSource(
            new FakeGit(new GitResult(128, string.Empty, "bad ref")),
            "root",
            () => "main");
        var oversized = new GitActiveEntryDiffSource(
            new FakeGit(new GitResult(0, "src/A.cs\nsrc/B.cs\n", string.Empty)),
            "root",
            () => "main",
            maxBytes: 5);

        // Act
        IReadOnlyList<string>? failedPaths = failed.ChangedPaths("T-1", "head");
        IReadOnlyList<string>? oversizedPaths = oversized.ChangedPaths("T-1", "head");

        // Assert
        Assert.Null(failedPaths);
        Assert.Null(oversizedPaths);
    }

    // ------------------------------------------------------------ gate

    // Test kind: collaboration test.
    [Fact]
    public void GateSkipsEveryReadWhenDisabled()
    {
        // Arrange
        var diffs = new FakeDiffs(["src/App.cs"]);
        var runner = new RecordingProcessRunner();
        var gate = Gate(
            new FakeSource(EntryTask("no declaration"), new ActiveEntryConfig { Enabled = false }),
            diffs,
            runner);

        // Act
        Exception? exception = Record.Exception(() => gate.Check("T-0001", "submit", "abc", "evidence"));

        // Assert
        Assert.Null(exception);
        Assert.Empty(diffs.Calls);
        Assert.Empty(runner.ShellCalls);
    }

    // Test kind: collaboration test.
    [Fact]
    public void GateSkipsNonRuntimeChangesWithoutADeclaration()
    {
        // Arrange
        var runner = new RecordingProcessRunner();
        var gate = Gate(
            new FakeSource(EntryTask("docs only")),
            new FakeDiffs(["docs/ACTIVE-ENTRY-PLAYBOOK.md"]),
            runner);

        // Act
        Exception? exception = Record.Exception(() => gate.Check("T-0001", "submit", "abc", "evidence"));

        // Assert
        Assert.Null(exception);
        Assert.Empty(runner.ShellCalls);
    }

    // Test kind: collaboration test.
    [Fact]
    public void GateAcceptsNotApplicableForTestRunnerConfigOnlyChange()
    {
        // Arrange
        var runner = new RecordingProcessRunner();
        var gate = Gate(
            new FakeSource(EntryTask("Active-entry: not applicable — test configuration only")),
            new FakeDiffs(["plugin/vitest.config.ts"]),
            runner);

        // Act
        Exception? exception = Record.Exception(() => gate.Check("T-0001", "submit", "abc", "evidence"));

        // Assert
        Assert.Null(exception);
        Assert.Empty(runner.ShellCalls);
    }

    // Test kind: collaboration test.
    [Theory]
    [InlineData("Active-entry: not applicable — test configuration only", "active_entry_not_applicable")]
    [InlineData("no declaration", "active_entry_declaration_missing")]
    public void GateRefusesRuntimeSourceChangedAlongsideTestRunnerConfig(string body, string expectedCode)
    {
        // Arrange
        var runner = new RecordingProcessRunner();
        var gate = Gate(
            new FakeSource(EntryTask(body)),
            new FakeDiffs(["plugin/vitest.config.ts", "plugin/src/gui.tsx"]),
            runner);

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => gate.Check("T-0001", "submit", "abc", "evidence"));

        // Assert
        Assert.Equal(expectedCode, error.Code);
        Assert.Empty(runner.ShellCalls);
    }

    // Test kind: collaboration test. Red-first target: a declared entry that
    // merely matches a shipped directory pattern is rejected when the resolved
    // artifact does not exist after the proof runs.
    [Fact]
    public void GateRejectsProofWhenDeclaredArtifactIsMissingAfterProof()
    {
        // Arrange
        using var worktree = new TempDirectory();
        const string json =
            "{\"active_entry\":{\"proofs\":{\"gui-proof\":\"node plugin/gui/init.js\"},"
            + "\"approved_proofs\":[\"gui-proof\"]}}";
        ActiveEntryConfig config = FleetConfig.Parse(json, "config.json", TestFiles.FileSystem)
            .ActiveEntry;
        var runner = new RecordingProcessRunner();
        var gate = Gate(
            new FakeSource(EntryTask(ValidBody, worktree: worktree.Path), config),
            new FakeDiffs(["plugin/gui/init.js"]),
            runner,
            new FakeArtifacts { ExistsResult = false });

        // Act
        FleetException? error = Record.Exception(
            () => gate.Check("T-0001", "submit", "abc", "node plugin/gui/init.js")) as FleetException;

        // Assert
        Assert.NotNull(error);
        Assert.Equal("active_entry_artifact_missing", error.Code);
        Assert.Single(runner.ShellCalls);
    }

    // Test kind: collaboration test. Red-first target: mutable task-body proof
    // text is only a proposal and cannot run without local config approval.
    [Fact]
    public void GateRejectsUnapprovedBodyProofBeforeRunningShell()
    {
        // Arrange
        var runner = new RecordingProcessRunner();
        var gate = Gate(
            new FakeSource(EntryTask(ValidBody)),
            new FakeDiffs(["plugin/gui/init.js"]),
            runner);

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => gate.Check("T-0001", "submit", "abc", "node plugin/gui/init.js"));

        // Assert
        Assert.Equal("active_entry_proof_unapproved", error.Code);
        Assert.Contains("approved", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(runner.ShellCalls);
    }

    // Test kind: collaboration test. Red-first target: a task body names an
    // approved proof identifier, and the gate runs the configured command.
    [Fact]
    public void GateRunsApprovedProofIdFromWorkspaceConfig()
    {
        // Arrange
        using var worktree = new TempDirectory();
        worktree.Write(
            "plugin/gui/init.js",
            "export const entry = true;\n");
        const string json =
            "{\"active_entry\":{\"proofs\":{\"gui-proof\":\"node plugin/gui/init.js\"},"
            + "\"approved_proofs\":[\"gui-proof\"]}}";
        ActiveEntryConfig config = FleetConfig.Parse(json, "config.json", TestFiles.FileSystem)
            .ActiveEntry;
        var runner = new RecordingProcessRunner();
        var body = "Active-entry:\nEntry: plugin/gui/init.js\nProof: gui-proof";
        var gate = Gate(
            new FakeSource(EntryTask(body, worktree: worktree.Path), config),
            new FakeDiffs(["plugin/gui/init.js"]),
            runner);

        // Act
        Exception? exception = Record.Exception(
            () => gate.Check("T-0001", "submit", "abc", "ran node plugin/gui/init.js => exit 0"));

        // Assert
        Assert.Null(exception);
        ShellRunCall call = Assert.Single(runner.ShellCalls);
        Assert.Equal("node plugin/gui/init.js", call.Command);
    }

    // Test kind: collaboration test. Red-first target: a package entry must be
    // exported by a configured package manifest before proof execution.
    [Fact]
    public void GateRejectsEntryNotExportedByConfiguredPackageManifestBeforeProof()
    {
        // Arrange
        using var worktree = new TempDirectory();
        worktree.Write(
            "plugin/gui/init.js",
            "export const entry = true;\n");
        worktree.Write(
            "plugin/package.json",
            "{\"name\":\"fixture\",\"exports\":{\".\":\"./src/server.js\"}}\n");
        const string json =
            "{\"active_entry\":{\"package_manifests\":[\"plugin/package.json\"],"
            + "\"proofs\":{\"gui-proof\":\"node plugin/gui/init.js\"},"
            + "\"approved_proofs\":[\"gui-proof\"]}}";
        ActiveEntryConfig config = FleetConfig.Parse(json, "config.json", TestFiles.FileSystem)
            .ActiveEntry;
        var runner = new RecordingProcessRunner();
        var gate = Gate(
            new FakeSource(EntryTask(ValidBody, worktree: worktree.Path), config),
            new FakeDiffs(["plugin/gui/init.js"]),
            runner,
            new FleetFileSystemActiveEntryArtifactSource(TestFiles.FileSystem));

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => gate.Check("T-0001", "submit", "abc", "node plugin/gui/init.js"));

        // Assert
        Assert.Equal(ActiveEntryPolicy.ErrorUnexported, error.Code);
        Assert.Contains("plugin/package.json", error.Message, StringComparison.Ordinal);
        Assert.Empty(runner.ShellCalls);
    }

    // Test kind: collaboration test. Red-first target: Submit without a head
    // diffs the pinned commit from the worktree preparation, not a branch name.
    [Fact]
    public void GateSubmitWithoutHeadDiffsThePinnedPreparedHead()
    {
        // Arrange
        var diffs = new HeadDependentDiffs(
            staleHead: "stale-sha",
            stalePaths: ["docs/ACTIVE-ENTRY-PLAYBOOK.md"],
            branchPaths: ["src/OcFleet.Core/ActiveEntryGate.cs"]);
        var gate = Gate(
            new FakeSource(EntryTask("Runtime change after rework.", headSha: "pinned-head")),
            diffs,
            new RecordingProcessRunner());

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => gate.Check("T-0001", "submit", null, "tests passed"));

        // Assert
        Assert.Equal(ActiveEntryPolicy.ErrorMissingDeclaration, error.Code);
        Assert.Equal(("T-0001", (string?)"pinned-head"), Assert.Single(diffs.Calls));
    }

    // Test kind: collaboration test. Red-first target: Submit passes the pinned
    // head returned by the gate to the inner write port.
    [Fact]
    public void BoardWritePortPinsPreparedHeadIntoSubmit()
    {
        // Arrange
        var inner = new RecordingWritePort();
        var gate = new RecordingGate { Result = "pinned-head" };
        var port = new ActiveEntryBoardWritePort(inner, gate);

        // Act
        _ = port.Submit("T-0001", "summary", null, "evidence", ["test => ok"]);

        // Assert
        Assert.Equal(
            ["submit:T-0001:summary:pinned-head:evidence:test => ok"],
            inner.Calls);
    }

    // Test kind: contract test over the real SQLite store and source adapter.
    // Red-first target: revalidation reads submitted proof evidence from the
    // event store directly so later delivery events cannot evict it.
    [Fact]
    public void FinishReadsSubmittedEvidenceBeyondProjectionWindow()
    {
        // Arrange
        var root = Path.Combine(Path.GetTempPath(), "oc-fleet-active-entry-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using var worktree = new TempDirectory();
        worktree.Write("plugin/gui/init.js", "export const entry = true;\n");
        try
        {
            new FleetDbContextFactory(root, create: true).EnsureCreated();
            FleetBoard board = TestBoards.Open(root);
            const string json =
                "{\"active_entry\":{\"proofs\":{\"gui-proof\":\"node plugin/gui/init.js\"},"
                + "\"approved_proofs\":[\"gui-proof\"]}}";
            board.BindConfig(FleetConfig.Parse(json, "config.json", TestFiles.FileSystem));
            FleetTask created = board.AddTask(new AddTaskRequest
            {
                Title = "runtime change",
                Body = ValidBody,
            });
            using (FleetDbContext database = board.NewContext())
            {
                TaskEntity entity = database.Tasks.Single(item => item.Id == created.Id);
                entity.Status = TaskStatus.Review;
                entity.HeadSha = "def456";
                entity.Worktree = worktree.Path;
                entity.Branch = "fleet/T-0001";
                database.LogEvent(
                    TestClocks.Real(),
                    created.Id,
                    "submitted",
                    "worker",
                    new { evidence = 42 });
                database.LogEvent(
                    TestClocks.Real(),
                    created.Id,
                    "submitted",
                    "worker",
                    new { evidence = "ran node plugin/gui/init.js => exit 0" });
                for (var index = 0; index < 40; index++)
                {
                    database.LogEvent(
                        TestClocks.Real(),
                        created.Id,
                        "delivery_event",
                        "fleet",
                        new { index });
                }

                database.SaveChanges();
            }

            var runner = new RecordingProcessRunner();
            var source = new FleetBoardActiveEntrySource(
                board,
                new SystemGitProbe(),
                TestFiles.FileSystem);
            var gate = Gate(
                source,
                new FakeDiffs(["plugin/gui/init.js"]),
                runner,
                new FleetFileSystemActiveEntryArtifactSource(TestFiles.FileSystem));

            // Act
            Exception? exception = Record.Exception(
                () => gate.Check(created.Id, "finish", null, null));

            // Assert
            Assert.Null(exception);
            ShellRunCall call = Assert.Single(runner.ShellCalls);
            Assert.Equal("node plugin/gui/init.js", call.Command);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    // Test kind: collaboration test.
    [Fact]
    public void GateRejectsRuntimeChangeWithoutDeclaration()
    {
        // Arrange
        var gate = Gate(
            new FakeSource(EntryTask("Change the GUI action.")),
            new FakeDiffs(["plugin/src/gui.tsx"]),
            new RecordingProcessRunner());

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => gate.Check("T-0001", "submit", "abc", "evidence"));

        // Assert
        Assert.Equal(ActiveEntryPolicy.ErrorMissingDeclaration, error.Code);
        Assert.Contains("plugin/src/gui.tsx", error.Message, StringComparison.Ordinal);
        Assert.Contains("Active-entry:", error.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test.
    [Fact]
    public void GateRejectsNotApplicableDeclarationForRuntimeChange()
    {
        // Arrange
        var gate = Gate(
            new FakeSource(EntryTask("Active-entry: not applicable — thought it was docs")),
            new FakeDiffs(["src/App.cs"]),
            new RecordingProcessRunner());

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => gate.Check("T-0001", "submit", "abc", "evidence"));

        // Assert
        Assert.Equal(ActiveEntryPolicy.ErrorNotApplicable, error.Code);
        Assert.Contains("thought it was docs", error.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test.
    [Fact]
    public void GateRejectsInvalidDeclarationForRuntimeChange()
    {
        // Arrange
        var gate = Gate(
            new FakeSource(EntryTask("Active-entry:\nEntry: plugin/gui/init.js")),
            new FakeDiffs(["plugin/gui/init.js"]),
            new RecordingProcessRunner());

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => gate.Check("T-0001", "submit", "abc", "evidence"));

        // Assert
        Assert.Equal(ActiveEntryPolicy.ErrorInvalidDeclaration, error.Code);
        Assert.Contains("Proof:", error.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test.
    [Fact]
    public void GateRejectsUnsafeEntryPath()
    {
        // Arrange
        var gate = Gate(
            new FakeSource(EntryTask(
                "Active-entry:\nEntry: ../plugin/gui/init.js\nProof: node ../plugin/gui/init.js")),
            new FakeDiffs(["plugin/gui/init.js"]),
            new RecordingProcessRunner());

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => gate.Check("T-0001", "submit", "abc", "evidence"));

        // Assert
        Assert.Equal(ActiveEntryPolicy.ErrorInvalidDeclaration, error.Code);
        Assert.Contains("repository-relative", error.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test.
    [Fact]
    public void GateRejectsUnexportedGuiSource()
    {
        // Arrange
        var gate = Gate(
            new FakeSource(EntryTask(
                "Active-entry:\nEntry: plugin/src/gui.tsx\nProof: node plugin/src/gui.tsx")),
            new FakeDiffs(["plugin/src/gui.tsx"]),
            new RecordingProcessRunner());

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => gate.Check("T-0001", "submit", "abc", "node plugin/src/gui.tsx"));

        // Assert
        Assert.Equal(ActiveEntryPolicy.ErrorUnexported, error.Code);
        Assert.Contains("plugin/src/gui.tsx", error.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test.
    [Fact]
    public void GateRejectsProofThatDoesNotResolveDeclaredEntry()
    {
        // Arrange
        var gate = Gate(
            new FakeSource(
                EntryTask(
                    "Active-entry:\nEntry: plugin/gui/init.js\nProof: node --test plugin/test/other.test.mjs"),
                ApprovedConfig(command: "node --test plugin/test/other.test.mjs")),
            new FakeDiffs(["plugin/gui/init.js"]),
            new RecordingProcessRunner());

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => gate.Check("T-0001", "submit", "abc", "node --test plugin/test/other.test.mjs"));

        // Assert
        Assert.Equal(ActiveEntryPolicy.ErrorProofMismatch, error.Code);
        Assert.Contains("plugin/gui/init.js", error.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test.
    [Fact]
    public void GateFailsClosedWhenDiffCannotBeRead()
    {
        // Arrange
        var gate = Gate(
            new FakeSource(EntryTask(
                "Active-entry:\nEntry: plugin/gui/init.js\nProof: node plugin/gui/init.js")),
            new FakeDiffs(null),
            new RecordingProcessRunner());

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => gate.Check("T-0001", "submit", "abc", "node plugin/gui/init.js"));

        // Assert
        Assert.Equal(ActiveEntryPolicy.ErrorDiffUnavailable, error.Code);
        Assert.Contains("base branch", error.Message, StringComparison.Ordinal);
        Assert.Contains("retry", error.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test.
    [Fact]
    public void GateSubmitRequiresProofCommandInEvidenceBeforeRunningIt()
    {
        // Arrange
        var runner = new RecordingProcessRunner();
        var gate = GateForValidDeclaration(runner, evidenceTask: EntryTask(ValidBody));

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => gate.Check("T-0001", "submit", "abc", "tests passed"));

        // Assert
        Assert.Equal(ActiveEntryPolicy.ErrorEvidenceMissing, error.Code);
        Assert.Contains("node plugin/gui/init.js", error.Message, StringComparison.Ordinal);
        Assert.Empty(runner.ShellCalls);
    }

    // Test kind: collaboration test.
    [Fact]
    public void GateSubmitRunsExactProofCommandInTaskWorktree()
    {
        // Arrange
        var runner = new RecordingProcessRunner();
        var diffs = new FakeDiffs(["plugin/gui/init.js"]);
        var gate = Gate(
            new FakeSource(EntryTask(ValidBody), ApprovedConfig(45)),
            diffs,
            runner);

        // Act
        Exception? exception = Record.Exception(
            () => gate.Check("T-0001", "submit", "abc", "proof: node plugin/gui/init.js => exit 0"));

        // Assert
        Assert.Null(exception);
        ShellRunCall call = Assert.Single(runner.ShellCalls);
        Assert.Equal("node plugin/gui/init.js", call.Command);
        Assert.Equal("/worktree", call.WorkingDirectory);
        Assert.Equal(45_000, call.TimeoutMilliseconds);
        Assert.Equal(("T-0001", "abc"), Assert.Single(diffs.Calls));
    }

    // Test kind: collaboration test.
    [Fact]
    public void GateSubmitRejectsFailingProofWithOutput()
    {
        // Arrange
        var runner = new RecordingProcessRunner(
            new ProcessResult(1, string.Empty, "failed " + new string('x', 2500)));
        var gate = GateForValidDeclaration(runner, evidenceTask: EntryTask(ValidBody));

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => gate.Check("T-0001", "submit", "abc", "node plugin/gui/init.js"));

        // Assert
        Assert.Equal(ActiveEntryPolicy.ErrorProofFailed, error.Code);
        Assert.Contains("exited 1", error.Message, StringComparison.Ordinal);
        Assert.Contains("failed", error.Message, StringComparison.Ordinal);
        Assert.Contains("…", error.Message, StringComparison.Ordinal);
        Assert.Single(runner.ShellCalls);
    }

    // Test kind: collaboration test.
    [Fact]
    public void GateSubmitRejectsTimedOutProof()
    {
        // Arrange
        var runner = new RecordingProcessRunner(new ProcessResult(-1, string.Empty, "timed", true));
        var gate = GateForValidDeclaration(runner, evidenceTask: EntryTask(ValidBody));

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => gate.Check("T-0001", "submit", "abc", "node plugin/gui/init.js"));

        // Assert
        Assert.Equal(ActiveEntryPolicy.ErrorProofFailed, error.Code);
        Assert.Contains("timed out", error.Message, StringComparison.Ordinal);
        Assert.Contains("timed", error.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test.
    [Fact]
    public void GateRejectsRuntimeTaskWithoutWorktree()
    {
        // Arrange
        var runner = new RecordingProcessRunner();
        var gate = Gate(
            new FakeSource(EntryTask(ValidBody, worktree: ""), ApprovedConfig()),
            new FakeDiffs(["plugin/gui/init.js"]),
            runner);

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => gate.Check("T-0001", "submit", "abc", "node plugin/gui/init.js"));

        // Assert
        Assert.Equal(ActiveEntryPolicy.ErrorWorktreeMissing, error.Code);
        Assert.Empty(runner.ShellCalls);
    }

    // Test kind: collaboration test.
    [Fact]
    public void GateFinishRequiresRecordedProofEvidence()
    {
        // Arrange
        var runner = new RecordingProcessRunner();
        var gate = GateForValidDeclaration(runner, evidenceTask: EntryTask(ValidBody));

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => gate.Check("T-0001", "finish", null, null));

        // Assert
        Assert.Equal(ActiveEntryPolicy.ErrorEvidenceMissing, error.Code);
        Assert.Contains("recorded", error.Message, StringComparison.Ordinal);
        Assert.Empty(runner.ShellCalls);
    }

    // Test kind: collaboration test.
    [Fact]
    public void GateFinishRunsProofWhenSubmittedEventRecordsIt()
    {
        // Arrange
        var runner = new RecordingProcessRunner();
        var diffs = new FakeDiffs(["plugin/gui/init.js"]);
        FleetTask task = EntryTask(
            ValidBody,
            headSha: "def456",
            events: [SubmittedEvent("node plugin/gui/init.js => exit 0")]);
        var gate = Gate(new FakeSource(task, ApprovedConfig()), diffs, runner);

        // Act
        Exception? exception = Record.Exception(
            () => gate.Check("T-0001", "finish", null, null));

        // Assert
        Assert.Null(exception);
        Assert.Single(runner.ShellCalls);
        Assert.Equal(("T-0001", "def456"), Assert.Single(diffs.Calls));
    }

    // Test kind: collaboration test.
    [Fact]
    public void GateFinishRejectsFailingProofEvenWithRecordedEvidence()
    {
        // Arrange
        var runner = new RecordingProcessRunner(new ProcessResult(2, "broken", string.Empty));
        FleetTask task = EntryTask(
            ValidBody,
            events: [SubmittedEvent("node plugin/gui/init.js")]);
        var gate = Gate(
            new FakeSource(task, ApprovedConfig()),
            new FakeDiffs(["plugin/gui/init.js"]),
            runner);

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => gate.Check("T-0001", "finish", null, null));

        // Assert
        Assert.Equal(ActiveEntryPolicy.ErrorProofFailed, error.Code);
        Assert.Contains("exited 2", error.Message, StringComparison.Ordinal);
    }

    // Test kind: collaboration test.
    [Fact]
    public void GateDeliverRequiresRecordedProofEvidence()
    {
        // Arrange
        var runner = new RecordingProcessRunner();
        var gate = GateForValidDeclaration(runner, evidenceTask: EntryTask(ValidBody));

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => gate.Check("T-0001", "deliver", null, null));

        // Assert
        Assert.Equal(ActiveEntryPolicy.ErrorEvidenceMissing, error.Code);
        Assert.Empty(runner.ShellCalls);
    }

    // Test kind: collaboration test.
    [Fact]
    public void GateDeliverAcceptsVerificationEvidenceAndRevalidatesProof()
    {
        // Arrange
        var runner = new RecordingProcessRunner();
        FleetTask task = EntryTask(
            ValidBody,
            headSha: "def456",
            verifications: [Verification("node plugin/gui/init.js => exit 0")]);
        var gate = Gate(
            new FakeSource(task, ApprovedConfig()),
            new FakeDiffs(["plugin/gui/init.js"]),
            runner);

        // Act
        Exception? exception = Record.Exception(
            () => gate.Check("T-0001", "deliver", null, null));

        // Assert
        Assert.Null(exception);
        Assert.Single(runner.ShellCalls);
    }

    // ------------------------------------------------------------ decorators

    // Test kind: collaboration test. Red-first target: a runtime change with no
    // Active-entry declaration is rejected before the board write port is called.
    [Fact]
    public void SubmitRejectsRuntimeChangeWithoutActiveEntry()
    {
        // Arrange
        var inner = new RecordingWritePort();
        var runner = new RecordingProcessRunner();
        var gate = Gate(
            new FakeSource(EntryTask("Change the shipped GUI behavior.")),
            new FakeDiffs(["plugin/gui/init.js"]),
            runner);
        var port = new ActiveEntryBoardWritePort(inner, gate);

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => port.Submit("T-0001", "summary", "abc", "tests passed", ["test => ok"]));

        // Assert
        Assert.Equal(ActiveEntryPolicy.ErrorMissingDeclaration, error.Code);
        Assert.Empty(inner.Calls);
        Assert.Empty(runner.ShellCalls);
    }

    // Test kind: collaboration test.
    [Fact]
    public void FinishRejectsMissingEvidenceAndForceCannotBypass()
    {
        // Arrange
        var inner = new RecordingWritePort();
        var gate = new RecordingGate { Error = new FleetException("no proof", ActiveEntryPolicy.ErrorEvidenceMissing) };
        var port = new ActiveEntryBoardWritePort(inner, gate);

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => port.Finish("T-0001", "done", null, force: true));

        // Assert
        Assert.Equal(ActiveEntryPolicy.ErrorEvidenceMissing, error.Code);
        Assert.Empty(inner.Calls);
        Assert.Equal(("T-0001", "finish", (string?)null, (string?)null), Assert.Single(gate.Calls));
    }

    // Test kind: collaboration test.
    [Fact]
    public void BoardWritePortForwardsSubmitAfterGateAllows()
    {
        // Arrange
        var inner = new RecordingWritePort();
        var gate = new RecordingGate();
        var port = new ActiveEntryBoardWritePort(inner, gate);

        // Act
        _ = port.Submit("T-0001", "summary", "abc", "node plugin/gui/init.js", ["test => ok"]);

        // Assert
        Assert.Equal(["submit:T-0001:summary:abc:node plugin/gui/init.js:test => ok"], inner.Calls);
        Assert.Equal(("T-0001", "submit", (string?)"abc", (string?)"node plugin/gui/init.js"), Assert.Single(gate.Calls));
    }

    // Test kind: collaboration test.
    [Fact]
    public void BoardWritePortForwardsFinishAfterGateAllows()
    {
        // Arrange
        var inner = new RecordingWritePort();
        var gate = new RecordingGate();
        var port = new ActiveEntryBoardWritePort(inner, gate);

        // Act
        _ = port.Finish("T-0001", "done", "degraded", force: false);

        // Assert
        Assert.Equal(["finish:T-0001:done:degraded:False"], inner.Calls);
        Assert.Equal(("T-0001", "finish", (string?)null, (string?)null), Assert.Single(gate.Calls));
    }

    // Test kind: collaboration test.
    [Theory]
    [InlineData("add")]
    [InlineData("update")]
    [InlineData("refine")]
    [InlineData("claimnext")]
    [InlineData("claim")]
    [InlineData("archive")]
    [InlineData("block")]
    public void BoardWritePortPassesOtherCommandsThroughWithoutGate(string command)
    {
        // Arrange
        var inner = new RecordingWritePort();
        var gate = new RecordingGate { Error = new FleetException("must not run", "unexpected") };
        var port = new ActiveEntryBoardWritePort(inner, gate);

        // Act
        _ = RunBoard(port, command);

        // Assert
        Assert.Equal([command], inner.Calls);
        Assert.Empty(gate.Calls);
    }

    // Test kind: collaboration test.
    [Fact]
    public void DeliverRejectsBeforeInnerPortAndForceCannotBypass()
    {
        // Arrange
        var inner = new RecordingDeliveryPort();
        var gate = new RecordingGate { Error = new FleetException("no proof", ActiveEntryPolicy.ErrorProofFailed) };
        var port = new ActiveEntryDeliveryPort(inner, gate);

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => port.Deliver("T-0001", "fleet", "body", "main"));

        // Assert
        Assert.Equal(ActiveEntryPolicy.ErrorProofFailed, error.Code);
        Assert.Empty(inner.Calls);
        Assert.Equal(("T-0001", "deliver", (string?)null, (string?)null), Assert.Single(gate.Calls));
    }

    // Test kind: collaboration test.
    [Fact]
    public void DeliveryPortForwardsDeliverAfterGateAllows()
    {
        // Arrange
        var inner = new RecordingDeliveryPort();
        var gate = new RecordingGate();
        var port = new ActiveEntryDeliveryPort(inner, gate);

        // Act
        _ = port.Deliver("T-0001", "fleet", "body", "main");

        // Assert
        Assert.Equal(["deliver:T-0001:fleet:body:main"], inner.Calls);
        Assert.Equal(("T-0001", "deliver", (string?)null, (string?)null), Assert.Single(gate.Calls));
    }

    // Test kind: collaboration test.
    [Fact]
    public void MergeRejectsBeforeInnerPortWhenGateRejects()
    {
        // Arrange
        var inner = new RecordingDeliveryPort();
        var gate = new RecordingGate
        {
            Error = new FleetException("no recorded proof", ActiveEntryPolicy.ErrorEvidenceMissing),
        };
        var port = new ActiveEntryDeliveryPort(inner, gate);

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => port.MergeDelivery("T-0001", "fleet"));

        // Assert
        Assert.Equal(ActiveEntryPolicy.ErrorEvidenceMissing, error.Code);
        Assert.Empty(inner.Calls);
        Assert.Equal(("T-0001", "merge", (string?)null, (string?)null), Assert.Single(gate.Calls));
    }

    // Test kind: collaboration test.
    [Fact]
    public void DeliveryPortForwardsMergeAfterGateAllows()
    {
        // Arrange
        var inner = new RecordingDeliveryPort();
        var gate = new RecordingGate();
        var port = new ActiveEntryDeliveryPort(inner, gate);

        // Act
        _ = port.MergeDelivery("T-0001", "fleet");

        // Assert
        Assert.Equal(["merge"], inner.Calls);
        Assert.Equal(("T-0001", "merge", (string?)null, (string?)null), Assert.Single(gate.Calls));
    }

    // Test kind: collaboration test.
    [Theory]
    [InlineData("refresh")]
    [InlineData("review")]
    public void DeliveryPortPassesOtherCommandsThroughWithoutGate(string command)
    {
        // Arrange
        var inner = new RecordingDeliveryPort();
        var gate = new RecordingGate { Error = new FleetException("must not run", "unexpected") };
        var port = new ActiveEntryDeliveryPort(inner, gate);

        // Act
        _ = RunDelivery(port, command);

        // Assert
        Assert.Equal([command], inner.Calls);
        Assert.Empty(gate.Calls);
    }

    // ------------------------------------------------------------ artifacts

    // Test kind: contract test of the filesystem artifact adapter over a real temporary directory.
    [Fact]
    public void ArtifactSourceResolvesPlainEntryAtItsRepositoryPath()
    {
        // Arrange
        using var worktree = new TempDirectory();
        var source = new FleetFileSystemActiveEntryArtifactSource(TestFiles.FileSystem);

        // Act
        ActiveEntryArtifact artifact = source.Resolve(
            worktree.Path,
            "./plugin/gui/init.js",
            new ActiveEntryConfig());

        // Assert
        Assert.Equal("plugin/gui/init.js", artifact.Entry);
        Assert.Equal("plugin/gui/init.js", artifact.Path);
    }

    // Test kind: contract test of the filesystem artifact adapter over a real temporary directory.
    [Fact]
    public void ArtifactSourceReportsMissingArtifact()
    {
        // Arrange
        using var worktree = new TempDirectory();
        var source = new FleetFileSystemActiveEntryArtifactSource(TestFiles.FileSystem);

        // Act
        bool exists = source.Exists(worktree.Path, "plugin/gui/init.js");

        // Assert
        Assert.False(exists);
    }

    // Test kind: contract test of the filesystem artifact adapter over a real temporary directory.
    [Fact]
    public void ArtifactSourceReportsExistingArtifact()
    {
        // Arrange
        using var worktree = new TempDirectory();
        worktree.Write("plugin/gui/init.js", "export const entry = true;\n");
        var source = new FleetFileSystemActiveEntryArtifactSource(TestFiles.FileSystem);

        // Act
        bool exists = source.Exists(worktree.Path, "plugin/gui/init.js");

        // Assert
        Assert.True(exists);
    }

    // Test kind: contract test of the filesystem artifact adapter over a real temporary directory.
    [Fact]
    public void ArtifactSourceResolvesEntryExportedThroughNestedPluginManifest()
    {
        // Arrange
        using var worktree = new TempDirectory();
        worktree.Write(
            "plugin/package.json",
            "{\"name\":\"fixture\",\"exports\":{\".\":\"./src/server.js\",\"./gui-experimental\":\"./gui/plugin.toml\"}}\n");
        worktree.Write("plugin/gui/plugin.toml", "id = \"fixture\"\nentry = \"init.js\"\n");
        worktree.Write("plugin/gui/init.js", "export const entry = true;\n");
        var config = new ActiveEntryConfig { PackageManifests = ["plugin/package.json"] };
        var source = new FleetFileSystemActiveEntryArtifactSource(TestFiles.FileSystem);

        // Act
        ActiveEntryArtifact artifact = source.Resolve(worktree.Path, "plugin/gui/init.js", config);

        // Assert
        Assert.Equal("plugin/gui/init.js", artifact.Path);
    }

    // Test kind: contract test of the filesystem artifact adapter over a real temporary directory.
    [Fact]
    public void ArtifactSourceResolvesRootManifestConditionalArrayExport()
    {
        // Arrange
        using var worktree = new TempDirectory();
        worktree.Write(
            "package.json",
            "{\"name\":\"fixture\",\"exports\":{\".\":[{\"browser\":\"./dist/cli.js\"},4]}}\n");
        worktree.Write("dist/cli.js", "console.log('ok');\n");
        var config = new ActiveEntryConfig { PackageManifests = ["package.json"] };
        var source = new FleetFileSystemActiveEntryArtifactSource(TestFiles.FileSystem);

        // Act
        ActiveEntryArtifact artifact = source.Resolve(worktree.Path, "dist/cli.js", config);

        // Assert
        Assert.Equal("dist/cli.js", artifact.Path);
    }

    // Test kind: contract test of the filesystem artifact adapter over a real temporary directory.
    [Fact]
    public void ArtifactSourceChoosesDeepestCoveringConfiguredManifest()
    {
        // Arrange
        using var worktree = new TempDirectory();
        worktree.Write(
            "plugin/package.json",
            "{\"name\":\"fixture\",\"exports\":{\"./gui-experimental\":\"./gui/init.js\"}}\n");
        worktree.Write("plugin/gui/init.js", "export const entry = true;\n");
        var config = new ActiveEntryConfig
        {
            PackageManifests = ["tools/package.json", "plugin/package.json", "package.json"],
        };
        var source = new FleetFileSystemActiveEntryArtifactSource(TestFiles.FileSystem);

        // Act
        ActiveEntryArtifact artifact = source.Resolve(worktree.Path, "plugin/gui/init.js", config);

        // Assert
        Assert.Equal("plugin/gui/init.js", artifact.Path);
    }

    // Test kind: contract test of the filesystem artifact adapter over a real temporary directory.
    [Fact]
    public void ArtifactSourceRejectsEntryNotExportedByCoveringManifest()
    {
        // Arrange
        using var worktree = new TempDirectory();
        worktree.Write(
            "plugin/package.json",
            "{\"name\":\"fixture\",\"exports\":{\".\":\"./src/server.js\"}}\n");
        worktree.Write("plugin/gui/init.js", "export const entry = true;\n");
        var config = new ActiveEntryConfig { PackageManifests = ["plugin/package.json"] };
        var source = new FleetFileSystemActiveEntryArtifactSource(TestFiles.FileSystem);

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => source.Resolve(worktree.Path, "plugin/gui/init.js", config));

        // Assert
        Assert.Equal(ActiveEntryPolicy.ErrorUnexported, error.Code);
        Assert.Contains("not exported", error.Message, StringComparison.Ordinal);
    }

    // Test kind: contract test of the filesystem artifact adapter over a real temporary directory.
    [Fact]
    public void ArtifactSourceRejectsMissingConfiguredManifest()
    {
        // Arrange
        using var worktree = new TempDirectory();
        var config = new ActiveEntryConfig { PackageManifests = ["plugin/package.json"] };
        var source = new FleetFileSystemActiveEntryArtifactSource(TestFiles.FileSystem);

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => source.Resolve(worktree.Path, "plugin/gui/init.js", config));

        // Assert
        Assert.Equal(ActiveEntryPolicy.ErrorUnexported, error.Code);
        Assert.Contains("does not exist", error.Message, StringComparison.Ordinal);
    }

    // Test kind: contract test of the filesystem artifact adapter over a real temporary directory.
    [Fact]
    public void ArtifactSourceRejectsMalformedJsonManifest()
    {
        // Arrange
        using var worktree = new TempDirectory();
        worktree.Write("plugin/package.json", "{not json");
        var config = new ActiveEntryConfig { PackageManifests = ["plugin/package.json"] };
        var source = new FleetFileSystemActiveEntryArtifactSource(TestFiles.FileSystem);

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => source.Resolve(worktree.Path, "plugin/gui/init.js", config));

        // Assert
        Assert.Equal(ActiveEntryPolicy.ErrorUnexported, error.Code);
        Assert.Contains("not valid JSON", error.Message, StringComparison.Ordinal);
    }

    // Test kind: contract test of the filesystem artifact adapter over a real temporary directory.
    [Fact]
    public void ArtifactSourceRejectsNonObjectJsonManifest()
    {
        // Arrange
        using var worktree = new TempDirectory();
        worktree.Write("plugin/package.json", "[]");
        var config = new ActiveEntryConfig { PackageManifests = ["plugin/package.json"] };
        var source = new FleetFileSystemActiveEntryArtifactSource(TestFiles.FileSystem);

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => source.Resolve(worktree.Path, "plugin/gui/init.js", config));

        // Assert
        Assert.Equal(ActiveEntryPolicy.ErrorUnexported, error.Code);
        Assert.Contains("JSON object", error.Message, StringComparison.Ordinal);
    }

    // Test kind: contract test of the filesystem artifact adapter over a real temporary directory.
    [Fact]
    public void ArtifactSourceRejectsManifestWithoutExports()
    {
        // Arrange
        using var worktree = new TempDirectory();
        worktree.Write("plugin/package.json", "{\"name\":\"fixture\"}\n");
        var config = new ActiveEntryConfig { PackageManifests = ["plugin/package.json"] };
        var source = new FleetFileSystemActiveEntryArtifactSource(TestFiles.FileSystem);

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => source.Resolve(worktree.Path, "plugin/gui/init.js", config));

        // Assert
        Assert.Equal(ActiveEntryPolicy.ErrorUnexported, error.Code);
        Assert.Contains("not exported", error.Message, StringComparison.Ordinal);
    }

    // Test kind: contract test of the filesystem artifact adapter over a real temporary directory.
    [Fact]
    public void ArtifactSourceRejectsInvalidExportTarget()
    {
        // Arrange
        using var worktree = new TempDirectory();
        worktree.Write("plugin/package.json", "{\"exports\":{\"./gui\":\"../escape.js\"}}\n");
        var config = new ActiveEntryConfig { PackageManifests = ["plugin/package.json"] };
        var source = new FleetFileSystemActiveEntryArtifactSource(TestFiles.FileSystem);

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => source.Resolve(worktree.Path, "plugin/gui/init.js", config));

        // Assert
        Assert.Equal(ActiveEntryPolicy.ErrorUnexported, error.Code);
        Assert.Contains("invalid target", error.Message, StringComparison.Ordinal);
    }

    // Test kind: contract test of the filesystem artifact adapter over a real temporary directory.
    [Fact]
    public void ArtifactSourceRejectsTomlManifestWithoutEntry()
    {
        // Arrange
        using var worktree = new TempDirectory();
        worktree.Write(
            "plugin/package.json",
            "{\"exports\":{\"./gui\":\"./gui/plugin.toml\"}}\n");
        worktree.Write("plugin/gui/plugin.toml", "id = \"fixture\"\n");
        var config = new ActiveEntryConfig { PackageManifests = ["plugin/package.json"] };
        var source = new FleetFileSystemActiveEntryArtifactSource(TestFiles.FileSystem);

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => source.Resolve(worktree.Path, "plugin/gui/init.js", config));

        // Assert
        Assert.Equal(ActiveEntryPolicy.ErrorUnexported, error.Code);
        Assert.Contains("not exported", error.Message, StringComparison.Ordinal);
    }

    // Test kind: contract test of the filesystem artifact adapter over a real temporary directory.
    [Fact]
    public void ArtifactSourceFollowsExistingManifestExportsOnly()
    {
        // Arrange
        using var worktree = new TempDirectory();
        worktree.Write(
            "plugin/package.json",
            "{\"exports\":{\"./gui\":\"./gui/plugin.toml\"}}\n");
        var config = new ActiveEntryConfig { PackageManifests = ["plugin/package.json"] };
        var source = new FleetFileSystemActiveEntryArtifactSource(TestFiles.FileSystem);

        // Act
        ActiveEntryArtifact artifact = source.Resolve(worktree.Path, "plugin/gui/plugin.toml", config);

        // Assert
        Assert.Equal("plugin/gui/plugin.toml", artifact.Path);
    }

    // Test kind: contract test of the filesystem artifact adapter over a real temporary directory.
    [Fact]
    public void ArtifactSourceStopsAtRevisitedManifestExport()
    {
        // Arrange
        using var worktree = new TempDirectory();
        worktree.Write("plugin/package.json", "{\"exports\":{\".\":\"./package.json\"}}\n");
        var config = new ActiveEntryConfig { PackageManifests = ["plugin/package.json"] };
        var source = new FleetFileSystemActiveEntryArtifactSource(TestFiles.FileSystem);

        // Act
        ActiveEntryArtifact artifact = source.Resolve(worktree.Path, "plugin/package.json", config);

        // Assert
        Assert.Equal("plugin/package.json", artifact.Path);
    }

    // ------------------------------------------------------------ preparation source

    // Test kind: contract test over the real SQLite board and temporary git repository.
    [Fact]
    public void SubmitSourceRejectsTaskNotInProgress()
    {
        // Arrange
        using var directory = new BoardDirectory();
        FleetTask created = directory.Board.AddTask(new AddTaskRequest
        {
            Title = "runtime change",
            Acceptance = "done",
            Body = ValidBody,
            Ready = true,
        });
        var source = new FleetBoardActiveEntrySource(
            directory.Board,
            new SystemGitProbe(),
            TestFiles.FileSystem);

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => source.Prepare(created.Id, "submit", "abc"));

        // Assert
        Assert.Equal("not_in_progress", error.Code);
    }

    // Test kind: contract test over the real SQLite board and temporary git repository.
    [Fact]
    public void SubmitSourcePinsActualWorktreeHeadUsingDefaultBranchName()
    {
        // Arrange
        using var directory = new BoardDirectory();
        FleetTask created = directory.Board.AddTask(new AddTaskRequest
        {
            Title = "runtime change",
            Body = ValidBody,
        });
        using var git = new GitWorktree(FleetBoard.BranchName(created.Id));
        SetTask(directory.Board, created.Id, TaskStatus.Doing, git.Path, branch: null);
        var source = new FleetBoardActiveEntrySource(
            directory.Board,
            new SystemGitProbe(),
            TestFiles.FileSystem);

        // Act
        ActiveEntryPreparation prepared = source.Prepare(created.Id, "submit", null);

        // Assert
        Assert.Equal(git.Head, prepared.EffectiveHead);
        Assert.Empty(prepared.SubmittedEvidence);
    }

    // Test kind: contract test over the real SQLite board and temporary git repository.
    [Fact]
    public void SubmitSourceAcceptsRecordedTaskBranchAndMatchingHead()
    {
        // Arrange
        using var directory = new BoardDirectory();
        FleetTask created = directory.Board.AddTask(new AddTaskRequest
        {
            Title = "runtime change",
            Body = ValidBody,
        });
        var branch = FleetBoard.BranchName(created.Id);
        using var git = new GitWorktree(branch);
        SetTask(directory.Board, created.Id, TaskStatus.Doing, git.Path, branch);
        var source = new FleetBoardActiveEntrySource(
            directory.Board,
            new SystemGitProbe(),
            TestFiles.FileSystem);

        // Act
        ActiveEntryPreparation prepared = source.Prepare(created.Id, "submit", git.Head);

        // Assert
        Assert.Equal(git.Head, prepared.EffectiveHead);
    }

    // Test kind: contract test over the real SQLite board and temporary git repository.
    [Fact]
    public void SubmitSourceWithoutWorktreeUsesSuppliedHead()
    {
        // Arrange
        using var directory = new BoardDirectory();
        FleetTask created = directory.Board.AddTask(new AddTaskRequest
        {
            Title = "runtime change",
            Body = ValidBody,
        });
        SetTask(directory.Board, created.Id, TaskStatus.Doing, worktree: null, branch: null);
        var source = new FleetBoardActiveEntrySource(
            directory.Board,
            new SystemGitProbe(),
            TestFiles.FileSystem);

        // Act
        ActiveEntryPreparation prepared = source.Prepare(created.Id, "submit", "abc");

        // Assert
        Assert.Equal("abc", prepared.EffectiveHead);
        Assert.Empty(prepared.SubmittedEvidence);
    }

    // Test kind: contract test over the real SQLite board and temporary git repository.
    [Fact]
    public void SubmitSourceRejectsMissingWorktreeDirectory()
    {
        // Arrange
        using var directory = new BoardDirectory();
        FleetTask created = directory.Board.AddTask(new AddTaskRequest
        {
            Title = "runtime change",
            Body = ValidBody,
        });
        SetTask(
            directory.Board,
            created.Id,
            TaskStatus.Doing,
            Path.Combine(directory.Root, "missing-worktree"),
            branch: null);
        var source = new FleetBoardActiveEntrySource(
            directory.Board,
            new SystemGitProbe(),
            TestFiles.FileSystem);

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => source.Prepare(created.Id, "submit", "abc"));

        // Assert
        Assert.Equal("worktree_error", error.Code);
        Assert.Contains("missing", error.Message, StringComparison.Ordinal);
    }

    // Test kind: contract test over the real SQLite board and temporary git repository.
    [Fact]
    public void SubmitSourceRejectsDirtyWorktree()
    {
        // Arrange
        using var directory = new BoardDirectory();
        FleetTask created = directory.Board.AddTask(new AddTaskRequest
        {
            Title = "runtime change",
            Body = ValidBody,
        });
        var branch = FleetBoard.BranchName(created.Id);
        using var git = new GitWorktree(branch);
        SetTask(directory.Board, created.Id, TaskStatus.Doing, git.Path, branch);
        File.WriteAllText(Path.Combine(git.Path, "README.md"), "dirty\n");
        var source = new FleetBoardActiveEntrySource(
            directory.Board,
            new SystemGitProbe(),
            TestFiles.FileSystem);

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => source.Prepare(created.Id, "submit", null));

        // Assert
        Assert.Equal("dirty_worktree", error.Code);
    }

    // Test kind: contract test over the real SQLite board and temporary git repository.
    [Fact]
    public void SubmitSourceRejectsSwitchedWorktreeBranch()
    {
        // Arrange
        using var directory = new BoardDirectory();
        FleetTask created = directory.Board.AddTask(new AddTaskRequest
        {
            Title = "runtime change",
            Body = ValidBody,
        });
        using var git = new GitWorktree("main");
        var expected = FleetBoard.BranchName(created.Id);
        SetTask(directory.Board, created.Id, TaskStatus.Doing, git.Path, expected);
        var source = new FleetBoardActiveEntrySource(
            directory.Board,
            new SystemGitProbe(),
            TestFiles.FileSystem);

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => source.Prepare(created.Id, "submit", null));

        // Assert
        Assert.Equal(ActiveEntryPolicy.ErrorWorktreeMismatch, error.Code);
        Assert.Contains("main", error.Message, StringComparison.Ordinal);
        Assert.Contains(expected, error.Message, StringComparison.Ordinal);
    }

    // Test kind: contract test over the real SQLite board and temporary git repository.
    [Fact]
    public void SubmitSourceRejectsDetachedWorktreeHead()
    {
        // Arrange
        using var directory = new BoardDirectory();
        FleetTask created = directory.Board.AddTask(new AddTaskRequest
        {
            Title = "runtime change",
            Body = ValidBody,
        });
        var branch = FleetBoard.BranchName(created.Id);
        using var git = new GitWorktree(branch);
        git.Run("checkout", "-q", "--detach", "HEAD");
        SetTask(directory.Board, created.Id, TaskStatus.Doing, git.Path, branch);
        var source = new FleetBoardActiveEntrySource(
            directory.Board,
            new SystemGitProbe(),
            TestFiles.FileSystem);

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => source.Prepare(created.Id, "submit", null));

        // Assert
        Assert.Equal(ActiveEntryPolicy.ErrorWorktreeMismatch, error.Code);
        Assert.Contains("(detached)", error.Message, StringComparison.Ordinal);
    }

    // Test kind: contract test over the real SQLite board and temporary git repository.
    [Fact]
    public void SubmitSourceRejectsSuppliedHeadThatDoesNotMatchWorktreeHead()
    {
        // Arrange
        using var directory = new BoardDirectory();
        FleetTask created = directory.Board.AddTask(new AddTaskRequest
        {
            Title = "runtime change",
            Body = ValidBody,
        });
        var branch = FleetBoard.BranchName(created.Id);
        using var git = new GitWorktree(branch);
        SetTask(directory.Board, created.Id, TaskStatus.Doing, git.Path, branch);
        var source = new FleetBoardActiveEntrySource(
            directory.Board,
            new SystemGitProbe(),
            TestFiles.FileSystem);

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => source.Prepare(created.Id, "submit", "different-head"));

        // Assert
        Assert.Equal("head_mismatch", error.Code);
    }

    // Test kind: contract test over the real SQLite board and event store.
    [Fact]
    public void RevalidationSourceReadsSubmittedEvidenceDirectly()
    {
        // Arrange
        using var directory = new BoardDirectory();
        FleetTask created = directory.Board.AddTask(new AddTaskRequest
        {
            Title = "runtime change",
            Body = ValidBody,
        });
        SetTask(directory.Board, created.Id, TaskStatus.Review, "worktree", "branch", headSha: "head");
        using (FleetDbContext database = directory.Board.NewContext())
        {
            database.LogEvent(TestClocks.Real(), created.Id, "submitted", "worker", new { evidence = 42 });
            database.LogEvent(
                TestClocks.Real(),
                created.Id,
                "submitted",
                "worker",
                new { evidence = "ran node plugin/gui/init.js => exit 0" });
            for (var index = 0; index < 40; index++)
            {
                database.LogEvent(
                    TestClocks.Real(),
                    created.Id,
                    "delivery",
                    "fleet",
                    new { index });
            }

            database.SaveChanges();
        }

        var source = new FleetBoardActiveEntrySource(
            directory.Board,
            new SystemGitProbe(),
            TestFiles.FileSystem);

        // Act
        ActiveEntryPreparation prepared = source.Prepare(created.Id, "finish", null);

        // Assert
        Assert.Equal("head", prepared.EffectiveHead);
        Assert.Equal(["ran node plugin/gui/init.js => exit 0"], prepared.SubmittedEvidence);
    }

    // ------------------------------------------------------------ board source

    // Test kind: contract test over the real SQLite board source.
    [Fact]
    public void BoardSourceReadsTaskBodyAndActiveEntryConfig()
    {
        // Arrange
        var root = Path.Combine(Path.GetTempPath(), "oc-fleet-active-entry-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            new FleetDbContextFactory(root, create: true).EnsureCreated();
            FleetBoard board = TestBoards.Open(root);
            board.BindConfig(new FleetConfig
            {
                ActiveEntry = new ActiveEntryConfig { ProofTimeoutSeconds = 45, Enabled = false },
            });
            FleetTask created = board.AddTask(new AddTaskRequest
            {
                Title = "runtime change",
                Body = ValidBody,
            });
            var source = new FleetBoardActiveEntrySource(
                board,
                new SystemGitProbe(),
                TestFiles.FileSystem);

            // Act
            ActiveEntryPreparation prepared = source.Prepare(created.Id, "finish", null);
            ActiveEntryConfig config = source.Config();

            // Assert
            Assert.Equal(ValidBody, prepared.Task.Body);
            Assert.Equal(45, config.ProofTimeoutSeconds);
            Assert.False(config.Enabled);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    // ------------------------------------------------------------ helpers

    private const string ValidBody =
        "Active-entry:\nEntry: plugin/gui/init.js\nProof: node plugin/gui/init.js";

    private static string RepositoryRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "OcFleet.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("repository root not found");
    }

    private static ActiveEntryGate Gate(
        IActiveEntrySource source,
        IActiveEntryDiffSource diffs,
        IProcessRunner runner,
        IActiveEntryArtifactSource? artifacts = null) =>
        new(source, diffs, artifacts ?? new FakeArtifacts(), runner);

    private static ActiveEntryConfig ApprovedConfig(
        int timeoutSeconds = 120,
        string command = "node plugin/gui/init.js")
    {
        var config = new ActiveEntryConfig { ProofTimeoutSeconds = timeoutSeconds };
        config.Proofs["fixture-proof"] = command;
        config.ApprovedProofs.Add("fixture-proof");
        return config;
    }

    private static ActiveEntryGate GateForValidDeclaration(
        RecordingProcessRunner runner,
        FleetTask evidenceTask) =>
        Gate(
            new FakeSource(evidenceTask, ApprovedConfig()),
            new FakeDiffs(["plugin/gui/init.js"]),
            runner);

    private static FleetTask EntryTask(
        string body,
        string? worktree = "/worktree",
        string? headSha = "abc123",
        TaskEventRecord[]? events = null,
        VerificationRecord[]? verifications = null) => new()
        {
            Id = "T-0001",
            Title = "Task",
            Status = TaskStatus.Doing,
            Priority = 50,
            Size = TaskSize.S,
            Risk = TaskRisk.Standard,
            ReviewCount = 1,
            VerifyRequired = false,
            Iteration = 1,
            Acceptance = "done",
            Body = body,
            Touches = [],
            Tags = [],
            Worktree = worktree,
            HeadSha = headSha,
            Events = events,
            Verifications = verifications,
            CreatedAt = "2026-01-01T00:00:00Z",
            UpdatedAt = "2026-01-01T00:00:00Z",
        };

    private static TaskEventRecord SubmittedEvent(string evidence) => new()
    {
        Id = 1,
        TaskId = "T-0001",
        At = "2026-01-01T00:00:00Z",
        Kind = "submitted",
        Actor = "worker",
        Data = JsonSerializer.SerializeToElement(new { evidence }),
    };

    private static VerificationRecord Verification(
        string evidence,
        VerificationStatus status = VerificationStatus.Pass) => new()
        {
            Id = 1,
            TaskId = "T-0001",
            At = "2026-01-01T00:00:00Z",
            Status = status,
            Evidence = evidence,
        };

    private static JsonElement Json(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private static FleetTask RunBoard(ActiveEntryBoardWritePort port, string command) =>
        command switch
        {
            "add" => port.AddTask(new AddTaskRequest { Title = "t" }),
            "update" => port.UpdateTask("T-0001", new UpdateTaskRequest()),
            "refine" => port.Refine("T-0001", true, "actor", new UpdateTaskRequest()),
            "claimnext" => port.ClaimNext("owner", null, null)!,
            "claim" => port.Claim("T-0001", "owner", null, null),
            "archive" => port.Archive("T-0001", "reason", "actor"),
            "block" => port.Block("T-0001", "reason", "actor"),
            _ => throw new ArgumentOutOfRangeException(nameof(command)),
        };

    private static DeliveryRecord RunDelivery(ActiveEntryDeliveryPort port, string command) =>
        command switch
        {
            "refresh" => port.RefreshDelivery("T-0001", "actor"),
            "review" => port.RecordDeliveryReview("T-0001", ReviewVerdict.Approve, "r", "s", "actor"),
            _ => throw new ArgumentOutOfRangeException(nameof(command)),
        };

    private static FleetTask PortTask() => EntryTask("");

    private sealed class FakeSource(FleetTask task, ActiveEntryConfig? config = null) : IActiveEntrySource
    {
        public ActiveEntryConfig Config() => config ?? new ActiveEntryConfig();

        public ActiveEntryPreparation Prepare(string taskId, string command, string? head)
        {
            IReadOnlyList<string> submitted =
            [
                .. (task.Events ?? [])
                    .Where(record => record.Kind == "submitted")
                    .Select(record => ActiveEntryPolicy.SubmittedEvidence(record.Data.GetRawText()))
                    .OfType<string>(),
            ];
            var effectiveHead = command.Equals("submit", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(head)
                    ? head
                    : task.HeadSha;
            return new ActiveEntryPreparation(task, effectiveHead, submitted);
        }
    }

    private sealed class FakeArtifacts : IActiveEntryArtifactSource
    {
        public bool ExistsResult { get; init; } = true;

        public List<(string Worktree, string Entry)> ResolveCalls { get; } = [];

        public List<string> ExistsCalls { get; } = [];

        public ActiveEntryArtifact Resolve(string worktree, string entry, ActiveEntryConfig config)
        {
            ResolveCalls.Add((worktree, entry));
            return new ActiveEntryArtifact(entry, entry);
        }

        public bool Exists(string worktree, string artifactPath)
        {
            ExistsCalls.Add(artifactPath);
            return ExistsResult;
        }
    }

    private static void SetTask(
        FleetBoard board,
        string taskId,
        TaskStatus status,
        string? worktree,
        string? branch,
        string? headSha = null)
    {
        using FleetDbContext database = board.NewContext();
        TaskEntity entity = database.Tasks.Single(item => item.Id == taskId);
        entity.Status = status;
        entity.Worktree = worktree;
        entity.Branch = branch;
        entity.HeadSha = headSha;
        database.SaveChanges();
    }

    private sealed class BoardDirectory : IDisposable
    {
        public BoardDirectory()
        {
            Root = Path.Combine(
                Path.GetTempPath(),
                "oc-fleet-active-entry-board-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            new FleetDbContextFactory(Root, create: true).EnsureCreated();
            Board = TestBoards.Open(Root);
        }

        public string Root { get; }

        public FleetBoard Board { get; }

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            try
            {
                Directory.Delete(Root, recursive: true);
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
    }

    private sealed class GitWorktree : IDisposable
    {
        public GitWorktree(string branch)
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "oc-fleet-active-entry-git-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
            GitRunner.Ensure(Path, "init", "-q", "--initial-branch=" + branch);
            GitRunner.Ensure(Path, "config", "user.email", "fleet@example.test");
            GitRunner.Ensure(Path, "config", "user.name", "Fleet Test");
            GitRunner.Ensure(Path, "config", "commit.gpgsign", "false");
            File.WriteAllText(System.IO.Path.Combine(Path, "README.md"), "test\n");
            GitRunner.Ensure(Path, "add", "README.md");
            GitRunner.Ensure(Path, "-c", "commit.gpgsign=false", "commit", "-q", "-m", "initial");
            Head = GitRunner.Out(Path, ["rev-parse", "HEAD"])
                ?? throw new InvalidOperationException("initial commit head is missing");
        }

        public string Path { get; }

        public string Head { get; }

        public void Run(params string[] arguments) => GitRunner.Ensure(Path, arguments);

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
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
    }

    private sealed class TempDirectory : IDisposable
    {
        public TempDirectory()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "oc-fleet-active-entry-worktree-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Write(string relativePath, string content)
        {
            var file = System.IO.Path.Combine(
                Path,
                relativePath.Replace('/', System.IO.Path.DirectorySeparatorChar));
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(file)!);
            File.WriteAllText(file, content);
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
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
    }

    private sealed class FakeDiffs(IReadOnlyList<string>? paths) : IActiveEntryDiffSource
    {
        public List<(string TaskId, string? Head)> Calls { get; } = [];

        public IReadOnlyList<string>? ChangedPaths(string taskId, string? head)
        {
            Calls.Add((taskId, head));
            return paths;
        }
    }

    private sealed class HeadDependentDiffs(
        string staleHead,
        IReadOnlyList<string> stalePaths,
        IReadOnlyList<string> branchPaths) : IActiveEntryDiffSource
    {
        public List<(string TaskId, string? Head)> Calls { get; } = [];

        public IReadOnlyList<string>? ChangedPaths(string taskId, string? head)
        {
            Calls.Add((taskId, head));
            return head == staleHead ? stalePaths : branchPaths;
        }
    }

    private sealed class RecordingGate : IActiveEntryGate
    {
        public FleetException? Error { get; init; }

        public string? Result { get; init; }

        public List<(string TaskId, string Command, string? Head, string? Evidence)> Calls { get; } = [];

        public string? Check(string taskId, string command, string? head, string? evidence = null)
        {
            Calls.Add((taskId, command, head, evidence));
            if (Error is not null)
            {
                throw Error;
            }

            return Result;
        }
    }

    private sealed class FakeGit(GitResult result) : IGit
    {
        public string[] Arguments { get; private set; } = [];

        public GitResult Run(string root, params string[] arguments)
        {
            Arguments = arguments;
            return result;
        }

        public string? Out(string root, IReadOnlyList<string> arguments, string? fallback = null) => fallback;

        public bool BranchExists(string root, string branch) => false;

        public bool RefExists(string root, string reference) => false;

        public string? CurrentBranch(string root) => null;

        public bool IsInsideWorkTree(string root) => false;

        public PathListing ListPaths(string root, int sampleLimit = 0, int timeoutMilliseconds = 60_000) => new(0, []);
    }

    private sealed class RecordingWritePort : IBoardWritePort
    {
        public List<string> Calls { get; } = [];

        public FleetTask AddTask(AddTaskRequest request) => Record("add");

        public FleetTask UpdateTask(string taskId, UpdateTaskRequest request) => Record("update");

        public FleetTask Refine(string taskId, bool ready, string actor, UpdateTaskRequest changes) => Record("refine");

        public FleetTask? ClaimNext(string owner, string? session, int? leaseMinutes) => Record("claimnext");

        public FleetTask Claim(string taskId, string owner, string? session, int? leaseMinutes) => Record("claim");

        public FleetTask Submit(
            string taskId,
            string summary,
            string? head,
            string evidence,
            IReadOnlyList<string> tests) =>
            Record($"submit:{taskId}:{summary}:{head}:{evidence}:{string.Join('|', tests)}");

        public FleetTask Finish(string taskId, string summary, string? degradedReview, bool force) =>
            Record($"finish:{taskId}:{summary}:{degradedReview}:{force}");

        public FleetTask Archive(string taskId, string reason, string actor) => Record("archive");

        public FleetTask Block(string taskId, string reason, string actor) => Record("block");

        private FleetTask Record(string call)
        {
            Calls.Add(call);
            return PortTask();
        }
    }

    private sealed class RecordingDeliveryPort : IDeliveryCommandPort
    {
        public List<string> Calls { get; } = [];

        public DeliveryRecord Deliver(
            string taskId,
            string actor,
            string? body = null,
            string? baseBranchOverride = null) =>
            Record($"deliver:{taskId}:{actor}:{body}:{baseBranchOverride}");

        public DeliveryRecord RefreshDelivery(string taskId, string actor) => Record("refresh");

        public DeliveryRecord RecordDeliveryReview(
            string taskId,
            ReviewVerdict verdict,
            string reviewer,
            string summary,
            string actor) => Record("review");

        public FleetTask MergeDelivery(string taskId, string actor)
        {
            Calls.Add("merge");
            return PortTask();
        }

        private DeliveryRecord Record(string call)
        {
            Calls.Add(call);
            return new DeliveryRecord { TaskId = "T-0001", Branch = "b" };
        }
    }
}
