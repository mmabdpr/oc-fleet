using OcFleet.Core;

namespace OcFleet.Tests;

/// <summary>
/// Repository hygiene guardrail. Maintained test fixtures are intentional,
/// reviewed inputs to the test suite; transient output from running or
/// reviewing tests and reference design inputs are not repository content.
///
/// The guard rejects a tracked path when any of these rules matches:
///
/// - a path segment is an artifact or local-state directory (.fleet, captures,
///   recordings, review-captures, screenshots, verification, vm-audit, or a
///   standard test-output directory such as TestResults, test-results,
///   coverage, playwright-report, and test-output), or the file name contains
///   "mockup";
/// - the extension is a capture or reference-design type (including
///   screenshots, videos, .html, and mockup formats) or a test-output type
///   (.trx, .har, .log, .pdf, and .coverage), unless the path is an explicitly
///   listed maintained fixture;
/// - the path is under docs/design with a non-Markdown file, under the
///   reviewed baselines root with anything other than a JSON or TXT snapshot,
///   or a docs/spike-*.md report.
///
/// The classifier is exercised directly with representative rejected and
/// maintained paths, and the inventory test applies it to every path returned
/// by the repository's complete git listing.
/// </summary>
public sealed class RepositoryArtifactGuardrailTests
{
    private const string DocsRoot = "docs/";
    private const string DesignRoot = "docs/design/";
    private const string BaselinesRoot = "plugin/test/e2e/visual/baselines/";

    private static readonly string[] ArtifactDirectorySegments =
    [
        ".fleet",
        "artifacts",
        "captures",
        "coverage",
        "evidence",
        "playwright-report",
        "recordings",
        "review-captures",
        "screenshots",
        "spikes",
        "test-output",
        "test-results",
        "testresults",
        "verification",
        "vm-audit",
    ];

    private static readonly string[] CaptureOrImageExtensions =
    [
        ".png",
        ".jpg",
        ".jpeg",
        ".gif",
        ".webp",
        ".bmp",
        ".tif",
        ".tiff",
        ".heic",
        ".svg",
        ".mp4",
        ".mov",
        ".webm",
        ".mkv",
        ".avi",
        ".m4v",
    ];

    private static readonly string[] ReferenceDesignExtensions =
    [
        ".ai",
        ".drawio",
        ".fig",
        ".htm",
        ".html",
        ".penpot",
        ".psd",
        ".sketch",
        ".xd",
    ];

    private static readonly string[] TestOutputExtensions =
    [
        ".coverage",
        ".har",
        ".log",
        ".pdf",
        ".trx",
    ];

    private static readonly string[] MaintainedBaselineExtensions =
    [
        ".json",
        ".txt",
    ];

    // The only non-prose fixture asset that the extension rules would reject
    // and that is intentionally tracked outside the reviewed baseline and
    // fixture text trees. Adding another such fixture asset requires
    // classifying it here and documenting why it is a maintained test input
    // rather than a verification artifact.
    private static readonly string[] MaintainedAssetFixtures =
    [
        "plugin/test/e2e/fixtures/plugin-host.html",
    ];

    // Test kind: contract test. Reads the actual tracked-file inventory
    // through the production git listing and checks every path against the
    // repository artifact policy.
    [Fact]
    public void TrackedFilesContainNoArtifactsOrReferenceDesignInputs()
    {
        // Arrange
        string root = RepositoryRoot();

        // Act
        PathListing listing = GitRunner.ListPaths(root, int.MaxValue);
        string[] violations = listing.Sample
            .Where(IsArtifactOrReferenceDesignInput)
            .Order(StringComparer.Ordinal)
            .ToArray();

        // Assert
        Assert.Equal(listing.Count, listing.Sample.Length);
        Assert.Empty(violations);
    }

    // Test kind: state-based unit test. Pins each artifact directory rule
    // with a neutral .txt payload so removing any one directory segment fails
    // its own case, plus mockup names, reference design types, spike reports,
    // and capture/test-output files as rejected classifications. The
    // docs/design/tokens.json and docs/reference/panel-mockup.mjs cases each
    // match a single rule so the non-Markdown docs/design rule and the mockup
    // filename rule cannot hide one another.
    [Theory]
    [InlineData(".fleet/attachments/example/attachment-1")]
    [InlineData(".fleet/vm-audit/20261231T010500Z-0123456789ab.jsonl")]
    [InlineData("apps/board-prototype/evidence/ready.json")]
    [InlineData("apps/board-prototype/evidence/board-prototype.png")]
    [InlineData("artifacts/board-prototype/measurements.json")]
    [InlineData("captures/session.txt")]
    [InlineData("coverage/lcov.info")]
    [InlineData("docs/design/fleet-board-app-priority-action.html")]
    [InlineData("docs/design/fleet-panel-mockup.html")]
    [InlineData("docs/design/fleet-tui-mockup.html")]
    [InlineData("docs/design/fleet-tui-mockup.mjs")]
    [InlineData("docs/design/reference-panel.png")]
    [InlineData("docs/design/reference-flow.svg")]
    [InlineData("docs/design/source.fig")]
    [InlineData("docs/design/tokens.json")]
    [InlineData("docs/mockup.html")]
    [InlineData("docs/reference/panel-mockup.mjs")]
    [InlineData("docs/review-captures/before.png")]
    [InlineData("docs/screenshots/after.png")]
    [InlineData("docs/spike-console-candidate-capture.md")]
    [InlineData("docs/spike-vm-second-user-screen-recording.md")]
    [InlineData("docs/verification-report.pdf")]
    [InlineData("playwright-report/report.json")]
    [InlineData("plugin/test/e2e/fixtures/panel-mockup.html")]
    [InlineData("plugin/test/e2e/fixtures/panel.png")]
    [InlineData("plugin/test/e2e/session.har")]
    [InlineData("plugin/test/e2e/spikes/console-candidate-probe.sh")]
    [InlineData("plugin/test/e2e/verification.log")]
    [InlineData("plugin/test/e2e/visual/artifacts/gui/gui-popup.json")]
    [InlineData("plugin/test/e2e/visual/baselines/gui/gui-popup.png")]
    [InlineData("plugin/test/e2e/visual/baselines/notes.md")]
    [InlineData("plugin/test/e2e/visual/baselines/screenshots/gui/gui-popup.png")]
    [InlineData("plugin/test/e2e/visual/baselines/screenshots/tui/tui-popup.svg")]
    [InlineData("recordings/session.txt")]
    [InlineData("recordings/walkthrough.mp4")]
    [InlineData("review-captures/session.txt")]
    [InlineData("screenshots/session.txt")]
    [InlineData("test-output/results.json")]
    [InlineData("test-results/results.json")]
    [InlineData("tests/OcFleet.Tests/verification.coverage")]
    [InlineData("tests/TestResults/coverage.cobertura.xml")]
    [InlineData("tests/TestResults/results.trx")]
    [InlineData("tests/results.trx")]
    [InlineData("verification/session.txt")]
    [InlineData("vm-audit/session.txt")]
    public void ClassifierRejectsArtifactsAndReferenceDesignInputs(string path)
    {
        // Act
        bool rejected = IsArtifactOrReferenceDesignInput(path);

        // Assert
        Assert.True(rejected);
    }

    // Test kind: state-based unit test. Pins authored policy documents and
    // intentional maintained fixtures as accepted classifications.
    [Theory]
    [InlineData("docs/UI-DESIGN-EVIDENCE.md")]
    [InlineData("docs/design/README.md")]
    [InlineData("docs/design/flat-kanban-fleet.md")]
    [InlineData("plugin/test/e2e/fixtures/plugin-host.html")]
    [InlineData("plugin/test/e2e/fixtures/opencode-host/opencode-tui-host-2.5.1.tgz")]
    [InlineData("plugin/test/e2e/visual/baselines/gui/design-tokens.json")]
    [InlineData("plugin/test/e2e/visual/baselines/gui/gui-popup.json")]
    [InlineData("plugin/test/e2e/visual/baselines/review.json")]
    [InlineData("plugin/test/e2e/visual/baselines/tui/tui-popup.txt")]
    [InlineData("plugin/test/e2e/visual/fixtures/broken-tui-popup.txt")]
    [InlineData("plugin/src/server.ts")]
    [InlineData("spec/logging/golden-record.v1.json")]
    [InlineData("tests/OcFleet.Tests/golden-ingress-batch.v1.json")]
    public void ClassifierAllowsMaintainedFixturesAndAuthoredPolicy(string path)
    {
        // Act
        bool rejected = IsArtifactOrReferenceDesignInput(path);

        // Assert
        Assert.False(rejected);
    }

    private static bool IsArtifactOrReferenceDesignInput(string path)
    {
        string normalized = path.Replace('\\', '/');
        if (MaintainedAssetFixtures.Contains(normalized, StringComparer.Ordinal))
        {
            return false;
        }

        string[] segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        string fileName = segments[^1];
        string extension = Path.GetExtension(fileName);
        return HasArtifactLocation(segments, fileName)
            || HasCaptureOrReferenceDesignExtension(extension)
            || HasTestOutputExtension(extension)
            || IsUnsupportedDocumentPath(normalized, fileName, extension);
    }

    private static bool HasArtifactLocation(string[] segments, string fileName)
    {
        bool inArtifactDirectory = Array.Exists(
            segments,
            segment => ArtifactDirectorySegments.Contains(segment, StringComparer.OrdinalIgnoreCase));
        bool namedAsMockup = fileName.Contains("mockup", StringComparison.OrdinalIgnoreCase);
        return inArtifactDirectory || namedAsMockup;
    }

    private static bool HasCaptureOrReferenceDesignExtension(string extension)
    {
        return CaptureOrImageExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase)
            || ReferenceDesignExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase);
    }

    private static bool HasTestOutputExtension(string extension)
    {
        return TestOutputExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase);
    }

    private static bool IsUnsupportedDocumentPath(string normalized, string fileName, string extension)
    {
        bool designPathWithNonMarkdownFile = normalized.StartsWith(DesignRoot, StringComparison.Ordinal)
            && !string.Equals(extension, ".md", StringComparison.OrdinalIgnoreCase);
        bool baselineWithUnreviewedFileType = normalized.StartsWith(BaselinesRoot, StringComparison.Ordinal)
            && !MaintainedBaselineExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase);
        bool spikeReport = normalized.StartsWith(DocsRoot, StringComparison.Ordinal)
            && fileName.StartsWith("spike-", StringComparison.OrdinalIgnoreCase);
        return designPathWithNonMarkdownFile || baselineWithUnreviewedFileType || spikeReport;
    }

    private static string RepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory);
             directory is not null;
             directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "OcFleet.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException("cannot find the repository root");
    }
}
