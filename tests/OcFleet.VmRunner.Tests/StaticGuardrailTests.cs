using System.Text;
using System.Text.RegularExpressions;

namespace OcFleet.VmRunner.Tests;

/// <summary>
/// Static guardrails for the selected-VM execution path. The active VM entry
/// points, workflows, and docs must invoke only the C# tool; unguarded process
/// calls stay in the single process adapter and the Tart adapter accepts only
/// typed selected-clone operations.
/// </summary>
public sealed partial class StaticGuardrailTests
{
    private static readonly string[] LegacyFiles =
    [
        "scripts/run_ui_tests_vm.py",
        "scripts/test_ui_vm.py",
        "scripts/check_dotnet_coverage.py",
        "scripts/check_ui_vm_coverage.sh",
        "scripts/requirements-ui-vm-test.txt",
        "scripts/start_ci_isolation_channel.sh",
        "scripts/ui_vm",
        "apps/board-prototype/scripts/isolation_guard.py",
        "apps/board-prototype/scripts/measure.py",
        "apps/board-prototype/scripts/package.py",
        "apps/board-prototype/scripts/test_isolation_guard.py",
        "apps/board-prototype/scripts/test_package.py",
    ];

    private static readonly string[] ForbiddenAdapterTokens = ["--dir", "--graphics", "--clipboard", "prl" + "ctl", "qemu", "Parallel" + "s"];

    private static readonly string[] RemovedDocsTokens = ["--apply", "legacy", "hypervisor vendor", "shutdown -h"];

    private static readonly string[] HostedGuardTokens =
    [
        "\"ci\"",
        "GITHUB_ACTIONS",
        "RUNNER_ENVIRONMENT",
        "GITHUB_RUN_ID",
        "GITHUB_WORKSPACE",
        "start_ci_isolation_channel",
    ];

    private static readonly string[] GuardSourcePaths =
    [
        "src/OcFleet.VmRunner/GuestGuard.cs",
        "plugin/test/e2e/harness/runtime-isolation.ts",
        "plugin/test/e2e/harness/ui-execution-guard.ts",
    ];

    // Test kind: state-based unit test over repository source text.
    [Fact]
    public void ActiveVmPathsContainNoPythonQemuDriverOrLegacyRunnerFiles()
    {
        // Arrange
        var root = RepositoryRoot();
        var activeDirectories = new[] { "scripts", "apps/board-prototype/scripts", ".github/workflows" };
        var activeFiles = new[]
        {
            "docs/TESTING.md",
            "docs/testing-e2e-workflow.md",
            "docs/testing-sources.md",
            "docs/testing-tui-harness.md",
            "docs/testing-visual-regression.md",
            "docs/testing-vm-runner.md",
            "docs/BOARD_APP.md",
            "docs/COVERAGE.md",
            "docs/LOGGING.md",
            "README.md",
            "CONTRIBUTING.md",
            "tests/OcFleet.Tests/Contracts/README.md",
            "plugin/test/contracts/README.md",
            "plugin/test/e2e/harness/ui-execution-guard.ts",
        };

        // Act
        var pythonFiles = FindRepoPythonFiles(root);
        var legacyFiles = LegacyFiles
            .Where(relative => File.Exists(Path.Combine(root, relative)) || Directory.Exists(Path.Combine(root, relative)))
            .ToArray();
        var textViolations = activeDirectories
            .SelectMany(directory => Directory.EnumerateFiles(Path.Combine(root, directory), "*", SearchOption.AllDirectories))
            .Concat(activeFiles.Select(relative => Path.Combine(root, relative)).Where(File.Exists))
            .SelectMany(path => File.ReadLines(path)
                .Select((line, index) => (Path: Path.GetRelativePath(root, path), Line: index + 1, Text: line))
                .Where(entry => ContainsForbiddenRuntime(entry.Text))
                .Select(entry => $"{entry.Path}:{entry.Line}"))
            .OrderBy(value => value, StringComparer.Ordinal)
            .ToArray();

        // Assert
        Assert.Empty(pythonFiles);
        Assert.Empty(legacyFiles);
        Assert.Empty(textViolations);
    }

    // Test kind: state-based unit test over active VM guard source.
    [Fact]
    public void ActiveVmGuardsDropLegacyHypervisorVendor()
    {
        // Arrange
        var root = RepositoryRoot();

        // Act
        var violations = GuardSourcePaths
            .Where(relative => File.ReadAllText(Path.Combine(root, relative)).Contains("parallel" + "s", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        // Assert
        Assert.Empty(violations);
    }

    // Test kind: state-based unit test over VM runner production source.
    [Fact]
    public void TartDriverReplacesLegacyDriver()
    {
        // Arrange
        var sourceDirectory = Path.Combine(RepositoryRoot(), "src", "OcFleet.VmRunner");

        // Act
        var legacyExists = File.Exists(Path.Combine(sourceDirectory, "Parallel" + "sDriver.cs"));
        var tartExists = File.Exists(Path.Combine(sourceDirectory, "TartDriver.cs"));

        // Assert
        Assert.False(legacyExists);
        Assert.True(tartExists);
    }

    // Test kind: state-based unit test over VM runner production source.
    [Fact]
    public void VmRunnerKeepsProcessSpawningAndTartUiInsideOwnedAdapters()
    {
        // Arrange
        var sourceDirectory = Path.Combine(RepositoryRoot(), "src", "OcFleet.VmRunner");

        // Act
        (string Path, string Text)[] sources = Directory.EnumerateFiles(sourceDirectory, "*.cs", SearchOption.TopDirectoryOnly)
            .Select(path => (Path: Path.GetFileName(path), Text: File.ReadAllText(path)))
            .ToArray();
        var processSpawners = sources
            .Where(source => source.Text.Contains("Process.Start(", StringComparison.Ordinal)
                || source.Text.Contains("new ProcessStartInfo", StringComparison.Ordinal)
                || source.Text.Contains("System.Diagnostics", StringComparison.Ordinal))
            .Select(source => source.Path)
            .OrderBy(value => value, StringComparer.Ordinal)
            .ToArray();
        var tartUiSources = sources
            .Where(source => source.Text.Contains("tart-ui", StringComparison.Ordinal))
            .Select(source => source.Path)
            .OrderBy(value => value, StringComparer.Ordinal)
            .ToArray();
        var legacySources = sources
            .Where(source => source.Text.Contains("prl" + "ctl", StringComparison.OrdinalIgnoreCase)
                || source.Text.Contains("Parallel" + "sDriver", StringComparison.OrdinalIgnoreCase))
            .Select(source => source.Path)
            .OrderBy(value => value, StringComparer.Ordinal)
            .ToArray();
        var adapter = sources.Single(source => source.Path == "TartDriver.cs").Text;
        var forbiddenAdapterTokens = ForbiddenAdapterTokens
            .Where(token => adapter.Contains(token, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var cliSource = sources.Single(source => source.Path == "Cli.cs").Text;

        // Assert
        Assert.Equal(["ProcessPort.cs"], processSpawners);
        Assert.Equal(["TartDriver.cs"], tartUiSources);
        Assert.Empty(legacySources);
        Assert.Empty(forbiddenAdapterTokens);
        Assert.DoesNotContain("ProcessRequest(\"tart", cliSource, StringComparison.Ordinal);
    }

    // Test kind: true external-boundary integration test (process/Git and filesystem boundaries): the scanner runs real Git to list tracked files and walks the repository checkout.
    [Fact]
    public void VmRunnerSourceAndDocsContainNoLegacyBackend()
    {
        // Arrange
        var root = RepositoryRoot();

        // Act
        var violations = FindLegacyBackendReferences(root);

        // Assert
        Assert.Empty(violations);
    }

    // Test kind: true external-boundary integration test: the scanner runs real Git to discover tracked files in a temporary repository.
    [Fact]
    public void LegacyBackendScannerDetectsTrackedNamesAndContentAndSkipsIgnoredPaths()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        GitCheckout.Git(workspace.Root, "init", "--quiet", "--initial-branch=main");
        Directory.CreateDirectory(workspace.PathFor("docs"));
        Directory.CreateDirectory(workspace.PathFor(".hidden"));
        var legacyCommand = "prl" + "ctl";
        var legacyDriver = "Parallel" + "s";
        var nameHit = Path.Combine("docs", legacyCommand + "-notes.txt");
        File.WriteAllText(workspace.PathFor(nameHit), "clean");
        File.WriteAllText(
            workspace.PathFor(Path.Combine(".hidden", "note.txt")),
            "line one\n" + legacyDriver + " driver\nline three\n");
        File.WriteAllBytes(workspace.PathFor("docs/blob.bin"), [.. Encoding.UTF8.GetBytes(legacyDriver), 0]);
        var ignoredDirectories = new[]
        {
            ".git",
            ".fleet",
            ".vscode",
            "bin",
            "obj",
            "node_modules",
            "artifacts",
            "coverage",
            "TestResults",
        };
        foreach (var directory in ignoredDirectories)
        {
            Directory.CreateDirectory(workspace.PathFor(directory));
            File.WriteAllText(
                workspace.PathFor(Path.Combine(directory, legacyCommand + "-leak.txt")),
                legacyDriver + "\n" + legacyCommand + "\n");
        }

        File.WriteAllText(workspace.PathFor(".DS_Store"), legacyCommand);
        GitCheckout.Git(workspace.Root, "add", "docs", ".hidden");

        // Act
        var detected = FindLegacyBackendReferences(workspace.Root);

        // Assert
        Assert.Equal([Path.Combine(".hidden", "note.txt") + ":2", nameHit], detected);
    }

    // Test kind: true external-boundary integration test: the scanner runs real Git to discover tracked files in a temporary repository.
    [Fact]
    public void LegacyBackendScannerDetectsTrackedFilesUnderGeneratedDirectories()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        GitCheckout.Git(workspace.Root, "init", "--quiet", "--initial-branch=main");
        var legacyCommand = "prl" + "ctl";
        var legacyDriver = "Parallel" + "s";
        Directory.CreateDirectory(workspace.PathFor("bin"));
        Directory.CreateDirectory(workspace.PathFor("obj"));
        var trackedContentHit = Path.Combine("bin", "fleetctl");
        File.WriteAllText(
            workspace.PathFor(trackedContentHit),
            "#!/bin/sh\n" + legacyDriver + " launch\n");
        var trackedNameHit = Path.Combine("bin", legacyCommand + "-launcher");
        File.WriteAllText(workspace.PathFor(trackedNameHit), "#!/bin/sh\n");
        GitCheckout.Git(workspace.Root, "add", "bin");
        GitCheckout.Git(
            workspace.Root,
            "-c", "user.name=fixture",
            "-c", "user.email=fixture@example.invalid",
            "-c", "commit.gpgsign=false",
            "commit", "--quiet", "-m", "fixture");
        File.WriteAllText(
            workspace.PathFor(Path.Combine("bin", "generated-leak.txt")),
            legacyDriver + "\n" + legacyCommand + "\n");
        File.WriteAllText(
            workspace.PathFor(Path.Combine("obj", "generated-leak.txt")),
            legacyDriver + "\n" + legacyCommand + "\n");

        // Act
        var detected = FindLegacyBackendReferences(workspace.Root);

        // Assert
        Assert.Equal([trackedContentHit + ":2", trackedNameHit], detected);
    }

    // Test kind: true external-boundary integration test (process/Git and filesystem boundaries): the scanner runs real Git to discover a tracked symlink and walks the temporary checkout without following link targets.
    [Fact]
    public void LegacyBackendScannerDetectsTrackedSymlinkNamesWithoutFollowingTargets()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var outside = Path.Combine(Path.GetTempPath(), "oc-fleet-vm-tests-symlink-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outside);
        GitCheckout.Git(workspace.Root, "init", "--quiet", "--initial-branch=main");
        var legacyCommand = "prl" + "ctl";
        var legacyDriver = "Parallel" + "s";
        Directory.CreateDirectory(workspace.PathFor("bin"));
        Directory.CreateDirectory(workspace.PathFor("docs"));
        Directory.CreateDirectory(workspace.PathFor("obj"));
        var cleanTarget = Path.Combine("bin", "fleetctl");
        File.WriteAllText(workspace.PathFor(cleanTarget), "#!/bin/sh\necho clean\n");
        var trackedLink = Path.Combine("bin", legacyCommand);
        File.CreateSymbolicLink(workspace.PathFor(trackedLink), "fleetctl");
        var outsideTarget = Path.Combine(outside, "target.txt");
        File.WriteAllText(outsideTarget, legacyDriver + "\n");
        File.CreateSymbolicLink(workspace.PathFor(Path.Combine("docs", "clean-link.txt")), outsideTarget);
        File.CreateSymbolicLink(workspace.PathFor(Path.Combine("obj", legacyCommand + "-untracked")), outsideTarget);
        GitCheckout.Git(workspace.Root, "add", "bin");
        GitCheckout.Git(
            workspace.Root,
            "-c", "user.name=fixture",
            "-c", "user.email=fixture@example.invalid",
            "-c", "commit.gpgsign=false",
            "commit", "--quiet", "-m", "fixture");

        try
        {
            // Act
            var detected = FindLegacyBackendReferences(workspace.Root);

            // Assert
            Assert.Equal([trackedLink], detected);
        }
        finally
        {
            Directory.Delete(outside, recursive: true);
        }
    }

    // Test kind: true external-boundary integration test (POSIX filesystem boundary): the scanner reads a real symlink's stored link text without resolving its target.
    [Fact]
    public void TrackedSymlinkWithForbiddenTargetIsReported()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        Directory.CreateDirectory(workspace.PathFor("bin"));
        var legacyCommand = "prl" + "ctl";
        var trackedLink = Path.Combine("bin", "launcher");
        var targetText = "missing-" + legacyCommand + ".target";
        File.CreateSymbolicLink(workspace.PathFor(trackedLink), targetText);
        var process = new FakeProcessPort
        {
            RunHandler = _ => new ProcessResult(0, Encoding.UTF8.GetBytes("bin/launcher\0"), []),
        };

        // Act
        var detected = FindLegacyBackendReferences(workspace.Root, process);

        // Assert
        Assert.Equal([trackedLink + ":1"], detected);
    }

    // Test kind: true external-boundary integration test (POSIX filesystem boundary): the scanner ignores a real symlink's referent content and reports only stored link text.
    [Fact]
    public void TrackedSymlinkWithCleanLinkAndForbiddenReferentIsNotReported()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var outside = Path.Combine(Path.GetTempPath(), "oc-fleet-vm-tests-symlink-referent-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outside);
        Directory.CreateDirectory(workspace.PathFor("bin"));
        var legacyDriver = "Parallel" + "s";
        var outsideTarget = Path.Combine(outside, "target.txt");
        File.WriteAllText(outsideTarget, legacyDriver + "\n");
        var trackedLink = Path.Combine("bin", "clean-link");
        File.CreateSymbolicLink(workspace.PathFor(trackedLink), outsideTarget);
        var process = new FakeProcessPort
        {
            RunHandler = _ => new ProcessResult(0, Encoding.UTF8.GetBytes("bin/clean-link\0"), []),
        };

        try
        {
            // Act
            var detected = FindLegacyBackendReferences(workspace.Root, process);

            // Assert
            Assert.Empty(detected);
        }
        finally
        {
            Directory.Delete(outside, recursive: true);
        }
    }

    // Test kind: true external-boundary integration test (POSIX filesystem boundary): the scanner reads a tracked symlink's stored link text from the Git path list without listing its directory or probing its unreadable referent.
    [Fact]
    public void LegacyBackendScannerReadsTrackedSymlinkWithoutListingDirectoryOrProbingReferent()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var outside = Path.Combine(Path.GetTempPath(), "oc-fleet-vm-tests-symlink-probe-" + Guid.NewGuid().ToString("N"));
        var locked = Path.Combine(outside, "locked");
        Directory.CreateDirectory(locked);
        File.SetUnixFileMode(locked, UnixFileMode.None);
        var legacyCommand = "prl" + "ctl";
        var linkDirectory = workspace.PathFor("bin");
        Directory.CreateDirectory(linkDirectory);
        var trackedLink = Path.Combine("bin", "launcher");
        var targetText = Path.Combine(locked, "missing-" + legacyCommand + ".target");
        File.CreateSymbolicLink(workspace.PathFor(trackedLink), targetText);
        File.SetUnixFileMode(linkDirectory, UnixFileMode.UserExecute);
        var process = new FakeProcessPort
        {
            RunHandler = _ => new ProcessResult(0, Encoding.UTF8.GetBytes("bin/launcher\0"), []),
        };

        try
        {
            // Act
            var detected = FindLegacyBackendReferences(workspace.Root, process);

            // Assert
            Assert.Equal([trackedLink + ":1"], detected);
        }
        finally
        {
            File.SetUnixFileMode(
                linkDirectory,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.SetUnixFileMode(
                locked,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Directory.Delete(outside, recursive: true);
        }
    }

    // Test kind: source contract test over the repository legacy-backend scanner's filesystem dispatch.
    [Fact]
    public void ScannerDoesNotProbeSymlinkReferents()
    {
        // Arrange
        var source = File.ReadAllText(
            Path.Combine(RepositoryRoot(), "tests", "OcFleet.VmRunner.Tests", "StaticGuardrailTests.cs"));
        var dispatch = ExtractScannerFilesystemDispatch(source);

        // Act
        var violations = FindScannerReferentProbeViolations(dispatch);

        // Assert
        Assert.Empty(violations);
    }

    // Test kind: source contract test over the repository legacy-backend scanner's executable ancestor walk.
    [Fact]
    public void ScannerChecksAncestorLinkTargetBeforeAttributes()
    {
        // Arrange
        var source = File.ReadAllText(
            Path.Combine(RepositoryRoot(), "tests", "OcFleet.VmRunner.Tests", "StaticGuardrailTests.cs"));
        var ancestorWalk = ExtractScannerAncestorWalk(source);

        // Act
        var violations = FindScannerAncestorLinkOrderViolations(ancestorWalk);

        // Assert
        Assert.Empty(violations);
    }

    // Test kind: state-based unit test over the scanner ancestor-walk source contract analyzer.
    [Fact]
    public void ScannerAncestorLinkOrderContractRejectsTokenCommentsAndOtherReceivers()
    {
        // Arrange
        (string Name, string Body)[] ancestorWalk =
        [
            ("comments", "var x = new DirectoryInfo(path).Attributes; // if (new DirectoryInfo(path).LinkTarget is not null) return false;"),
            ("tokens", "_ = \"if (new DirectoryInfo(path).LinkTarget is not null) return false;\"; var x = new DirectoryInfo(path).Attributes;"),
            ("otherReceiver", "if (new DirectoryInfo(other).LinkTarget is not null) { return false; } var x = new DirectoryInfo(path).Attributes;"),
            ("noSkip", "if (new DirectoryInfo(path).LinkTarget is not null) { _ = 1; } var x = new DirectoryInfo(path).Attributes;"),
            ("guarded", "if (new DirectoryInfo(path).LinkTarget is not null) { return false; } var x = new DirectoryInfo(path).Attributes;"),
        ];
        var expectedViolations = new Dictionary<string, bool>(StringComparer.Ordinal)
        {
            ["comments"] = true,
            ["tokens"] = true,
            ["otherReceiver"] = true,
            ["noSkip"] = true,
            ["guarded"] = false,
        };

        // Act
        Dictionary<string, bool> hasViolation = ancestorWalk.ToDictionary(
            entry => entry.Name,
            entry => FindScannerAncestorLinkOrderViolations([entry]).Length > 0,
            StringComparer.Ordinal);

        // Assert
        Assert.Equal(expectedViolations, hasViolation);
    }

    // Test kind: state-based unit test over the scanner ancestor-walk source contract analyzer.
    [Fact]
    public void ScannerAncestorLinkOrderContractRejectsConditionalGuards()
    {
        // Arrange
        (string Name, string Body)[] ancestorWalk =
        [
            ("conditionalBraced", "if (OperatingSystem.IsWindows()) { if (new DirectoryInfo(path).LinkTarget is not null) { return false; } } var x = new DirectoryInfo(path).Attributes;"),
            ("conditionalUnbraced", "if (OperatingSystem.IsWindows()) if (new DirectoryInfo(path).LinkTarget is not null) return false; var x = new DirectoryInfo(path).Attributes;"),
            ("elseBranch", "if (OperatingSystem.IsWindows()) { _ = 1; } else { if (new DirectoryInfo(path).LinkTarget is not null) { return false; } } var x = new DirectoryInfo(path).Attributes;"),
            ("sameConditionalBlock", "if (OperatingSystem.IsWindows()) { if (new DirectoryInfo(path).LinkTarget is not null) { return false; } var x = new DirectoryInfo(path).Attributes; }"),
        ];
        var expectedViolations = new Dictionary<string, bool>(StringComparer.Ordinal)
        {
            ["conditionalBraced"] = true,
            ["conditionalUnbraced"] = true,
            ["elseBranch"] = true,
            ["sameConditionalBlock"] = false,
        };

        // Act
        Dictionary<string, bool> hasViolation = ancestorWalk.ToDictionary(
            entry => entry.Name,
            entry => FindScannerAncestorLinkOrderViolations([entry]).Length > 0,
            StringComparer.Ordinal);

        // Assert
        Assert.Equal(expectedViolations, hasViolation);
    }

    // Test kind: state-based unit test over the scanner ancestor-walk source contract analyzer.
    [Fact]
    public void ScannerAncestorLinkOrderContractRejectsJumpBypasses()
    {
        // Arrange
        (string Name, string Body)[] ancestorWalk =
        [
            ("gotoBypass", "if (!OperatingSystem.IsWindows()) goto ReadAttributes; if (new DirectoryInfo(path).LinkTarget is not null) { return false; } ReadAttributes: var x = new DirectoryInfo(path).Attributes;"),
            ("gotoAfterGuard", "if (new DirectoryInfo(path).LinkTarget is not null) { return false; } goto Use; Use: var x = new DirectoryInfo(path).Attributes;"),
            ("gotoInComment", "// goto ReadAttributes\nif (new DirectoryInfo(path).LinkTarget is not null) { return false; } var x = new DirectoryInfo(path).Attributes;"),
            ("guarded", "if (new DirectoryInfo(path).LinkTarget is not null) { return false; } var x = new DirectoryInfo(path).Attributes;"),
        ];
        var expectedViolations = new Dictionary<string, bool>(StringComparer.Ordinal)
        {
            ["gotoBypass"] = true,
            ["gotoAfterGuard"] = true,
            ["gotoInComment"] = false,
            ["guarded"] = false,
        };

        // Act
        Dictionary<string, bool> hasViolation = ancestorWalk.ToDictionary(
            entry => entry.Name,
            entry => FindScannerAncestorLinkOrderViolations([entry]).Length > 0,
            StringComparer.Ordinal);

        // Assert
        Assert.Equal(expectedViolations, hasViolation);
    }

    // Test kind: state-based unit test over the scanner ancestor-walk source contract analyzer.
    [Fact]
    public void SymlinkParentSourceContractRejectsInactiveGuard()
    {
        // Arrange
        (string Name, string Body)[] ancestorWalk =
        [
            ("inactiveGuard", "#if false\n_ = path;\nif (new DirectoryInfo(path).LinkTarget is not null)\n{\n    return false;\n}\n#endif\nvar x = new DirectoryInfo(path).Attributes;"),
            ("inactiveGuardUnicodeLineSeparator", "_ = path;\u2028#if false\u2028_ = path;\u2028if (new DirectoryInfo(path).LinkTarget is not null)\u2028{\u2028    return false;\u2028}\u2028#endif\u2028var x = new DirectoryInfo(path).Attributes;"),
            ("unconditional", "_ = path;\nif (new DirectoryInfo(path).LinkTarget is not null)\n{\n    return false;\n}\nvar x = new DirectoryInfo(path).Attributes;"),
        ];
        var expectedViolations = new Dictionary<string, bool>(StringComparer.Ordinal)
        {
            ["inactiveGuard"] = true,
            ["inactiveGuardUnicodeLineSeparator"] = true,
            ["unconditional"] = false,
        };

        // Act
        Dictionary<string, bool> hasViolation = ancestorWalk.ToDictionary(
            entry => entry.Name,
            entry => FindScannerAncestorLinkOrderViolations([entry]).Length > 0,
            StringComparer.Ordinal);

        // Assert
        Assert.Equal(expectedViolations, hasViolation);
    }

    // Test kind: state-based unit test over the scanner ancestor-walk source contract analyzer.
    [Fact]
    public void ScannerAncestorLinkOrderContractRejectsConditionalCompilationDirectives()
    {
        // Arrange
        const string guarded = "if (new DirectoryInfo(path).LinkTarget is not null) { return false; } var x = new DirectoryInfo(path).Attributes;";
        (string Name, string Body)[] ancestorWalk =
        [
            ("leadingTrivia", "    #if false\n" + guarded + "\n#endif"),
            ("elifDirective", guarded + "\n#elif DEBUG\nvar y = 1;"),
            ("elseDirective", guarded + "\n#else\nvar y = 1;"),
            ("endifDirective", guarded + "\n#endif\nvar y = 1;"),
            ("unconditional", guarded),
        ];
        var expectedViolations = new Dictionary<string, bool>(StringComparer.Ordinal)
        {
            ["leadingTrivia"] = true,
            ["elifDirective"] = true,
            ["elseDirective"] = true,
            ["endifDirective"] = true,
            ["unconditional"] = false,
        };

        // Act
        Dictionary<string, bool> hasViolation = ancestorWalk.ToDictionary(
            entry => entry.Name,
            entry => FindScannerAncestorLinkOrderViolations([entry]).Length > 0,
            StringComparer.Ordinal);

        // Assert
        Assert.Equal(expectedViolations, hasViolation);
    }

    // Test kind: state-based unit test over the scanner ancestor-walk source contract analyzer and method extraction.
    [Fact]
    public void ScannerAncestorLinkOrderContractRejectsEnclosingConditionalDirectives()
    {
        // Arrange
        const string resolve = "    private static string? ResolveLegacyBackendEntry(string root, string relative)\n    {\n        _ = \"#if false\";\n        return root;\n    }";
        const string ancestor = "    private static bool IsLegacyBackendAncestorSafeDirectory(string path)\n    {\n        if (new DirectoryInfo(path).LinkTarget is not null)\n        {\n            return false;\n        }\n\n        var x = new DirectoryInfo(path).Attributes;\n        return true;\n    }";
        var sources = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["enclosed"] = "class Fixture\n{\n" + resolve + "\n#if DEBUG\n" + ancestor + "\n#endif\n}",
            ["unconditional"] = "class Fixture\n{\n    // #if false\n" + resolve + "\n" + ancestor + "\n}",
        };

        // Act
        Dictionary<string, string[]> violationsByCase = sources.ToDictionary(
            pair => pair.Key,
            pair => FindScannerAncestorLinkOrderViolations(ExtractScannerAncestorWalk(pair.Value)),
            StringComparer.Ordinal);

        // Assert
        var enclosed = Assert.Single(violationsByCase["enclosed"]);
        Assert.Contains("IsLegacyBackendAncestorSafeDirectory", enclosed, StringComparison.Ordinal);
        Assert.Contains("conditional compilation", enclosed, StringComparison.Ordinal);
        Assert.Empty(violationsByCase["unconditional"]);
    }

    // Test kind: state-based unit test over the scanner ancestor-walk source contract analyzer and method extraction.
    [Fact]
    public void ScannerAncestorLinkOrderContractRejectsFormFeedConditionalDirectives()
    {
        // Arrange
        const string resolve = "    private static string? ResolveLegacyBackendEntry(string root, string relative)\n    {\n        return root;\n    }";
        const string inactiveAncestor = "    private static bool IsLegacyBackendAncestorSafeDirectory(string path)\n    {\n\f#if false\n        _ = path;\n        if (new DirectoryInfo(path).LinkTarget is not null)\n        {\n            return false;\n        }\n\f#endif\n        var x = new DirectoryInfo(path).Attributes;\n        return true;\n    }";
        const string unconditionalAncestor = "    private static bool IsLegacyBackendAncestorSafeDirectory(string path)\n    {\n        _ = path;\n        if (new DirectoryInfo(path).LinkTarget is not null)\n        {\n            return false;\n        }\n        var x = new DirectoryInfo(path).Attributes;\n        return true;\n    }";
        var sources = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["formFeedInactive"] = "class Fixture\n{\n" + resolve + "\n" + inactiveAncestor + "\n}",
            ["unconditional"] = "class Fixture\n{\n" + resolve + "\n" + unconditionalAncestor + "\n}",
        };

        // Act
        Dictionary<string, string[]> violationsByCase = sources.ToDictionary(
            pair => pair.Key,
            pair => FindScannerAncestorLinkOrderViolations(ExtractScannerAncestorWalk(pair.Value)),
            StringComparer.Ordinal);

        // Assert
        var inactive = Assert.Single(violationsByCase["formFeedInactive"]);
        Assert.Contains("IsLegacyBackendAncestorSafeDirectory", inactive, StringComparison.Ordinal);
        Assert.Contains("conditional compilation", inactive, StringComparison.Ordinal);
        Assert.Empty(violationsByCase["unconditional"]);
    }

    // Test kind: state-based unit test over the scanner ancestor-walk source contract analyzer and method extraction.
    [Theory]
    [InlineData("// }", "line comment")]
    [InlineData("/* } */", "block comment")]
    public void ScannerAncestorLinkOrderContractRejectsInactiveGuardAfterBraceInCommentInFullSource(
        string braceComment,
        string name)
    {
        // Arrange
        const string resolve = "    private static string? ResolveLegacyBackendEntry(string root, string relative)\n    {\n        return root;\n    }";
        var ancestor = "    private static bool IsLegacyBackendAncestorSafeDirectory(string path)\n    {\n        "
            + braceComment + "\n"
            + "        #if false\n"
            + "        _ = path;\n"
            + "        if (new DirectoryInfo(path).LinkTarget is not null)\n"
            + "        {\n"
            + "            return false;\n"
            + "        }\n"
            + "        #endif\n"
            + "        var x = new DirectoryInfo(path).Attributes;\n"
            + "        return true;\n"
            + "    }";
        var source = "class Fixture\n{\n" + resolve + "\n" + ancestor + "\n}";

        // Act
        var violations = FindScannerAncestorLinkOrderViolations(ExtractScannerAncestorWalk(source));

        // Assert
        var violation = Assert.Single(violations);
        Assert.True(
            violation.Contains("IsLegacyBackendAncestorSafeDirectory", StringComparison.Ordinal),
            $"{name}: {violation}");
        Assert.True(
            violation.Contains("conditional compilation", StringComparison.Ordinal),
            $"{name}: {violation}");
    }

    // Test kind: state-based unit test over the scanner ancestor-walk source contract analyzer and method extraction.
    [Theory]
    [InlineData("\r", "CR")]
    [InlineData("\n", "LF")]
    [InlineData("\r\n", "CRLF")]
    [InlineData("\u0085", "NEL")]
    [InlineData("\u2028", "U+2028")]
    [InlineData("\u2029", "U+2029")]
    public void ScannerAncestorLinkOrderContractRejectsFullSourceConditionalDirectivesAfterEveryCSharpLineTerminator(
        string lineTerminator,
        string name)
    {
        // Arrange
        const string resolve = "    private static string? ResolveLegacyBackendEntry(string root, string relative)\n    {\n        return root;\n    }";
        var inactiveAncestor = "    private static bool IsLegacyBackendAncestorSafeDirectory(string path)\n    {\n        _ = path;"
            + lineTerminator + "#if false"
            + lineTerminator + "        _ = path;"
            + lineTerminator + "        if (new DirectoryInfo(path).LinkTarget is not null)"
            + lineTerminator + "        {"
            + lineTerminator + "            return false;"
            + lineTerminator + "        }"
            + lineTerminator + "#endif"
            + lineTerminator + "        var x = new DirectoryInfo(path).Attributes;\n        return true;\n    }";
        var source = "class Fixture\n{\n" + resolve + "\n" + inactiveAncestor + "\n}";

        // Act
        var violations = FindScannerAncestorLinkOrderViolations(ExtractScannerAncestorWalk(source));

        // Assert
        var violation = Assert.Single(violations);
        Assert.True(
            violation.Contains("IsLegacyBackendAncestorSafeDirectory", StringComparison.Ordinal),
            $"{name}: {violation}");
        Assert.True(
            violation.Contains("conditional compilation", StringComparison.Ordinal),
            $"{name}: {violation}");
    }

    // Test kind: state-based unit test over the scanner ancestor-walk source contract analyzer and comment masking.
    [Theory]
    [InlineData("\r", "CR")]
    [InlineData("\n", "LF")]
    [InlineData("\r\n", "CRLF")]
    [InlineData("\u0085", "NEL")]
    [InlineData("\u2028", "U+2028")]
    [InlineData("\u2029", "U+2029")]
    public void ScannerAncestorLinkOrderContractRejectsDirectiveAfterLineCommentEndedByEveryCSharpLineTerminator(
        string lineTerminator,
        string name)
    {
        // Arrange
        var body = "// comment"
            + lineTerminator + "#if false"
            + lineTerminator + "_ = path;"
            + lineTerminator + "if (new DirectoryInfo(path).LinkTarget is not null)"
            + lineTerminator + "{"
            + lineTerminator + "    return false;"
            + lineTerminator + "}"
            + lineTerminator + "var x = new DirectoryInfo(path).Attributes;";

        // Act
        var violations = FindScannerAncestorLinkOrderViolations([("lineComment", body)]);

        // Assert
        var violation = Assert.Single(violations);
        Assert.True(
            violation.Contains("lineComment", StringComparison.Ordinal),
            $"{name}: {violation}");
        Assert.True(
            violation.Contains("conditional compilation", StringComparison.Ordinal),
            $"{name}: {violation}");
    }

    // Test kind: state-based unit test over the scanner ancestor-walk source contract analyzer.
    [Fact]
    public void ScannerAncestorLinkOrderContractIgnoresDirectiveLookalikesInCommentsAndLiterals()
    {
        // Arrange
        const string guarded = "if (new DirectoryInfo(path).LinkTarget is not null) { return false; } var x = new DirectoryInfo(path).Attributes;";
        (string Name, string Body)[] ancestorWalk =
        [
            ("lineComment", "// #if false\n" + guarded),
            ("lineCommentCr", "// #if false\r" + guarded),
            ("lineCommentNel", "// #if false\u0085" + guarded),
            ("lineCommentUnicodeLineSeparator", "// #if false\u2028" + guarded),
            ("lineCommentUnicodeParagraphSeparator", "// #if false\u2029" + guarded),
            ("blockComment", "/* #if false #elif #else #endif */ " + guarded),
            ("stringLiteral", "_ = \"#if false\"; " + guarded),
            ("verbatimStringLiteral", "_ = @\"#if false\n#endif\"; " + guarded),
            ("interpolatedStringLiteral", "_ = $\"#if false\"; " + guarded),
            ("unconditional", guarded),
        ];
        var expectedViolations = new Dictionary<string, bool>(StringComparer.Ordinal)
        {
            ["lineComment"] = false,
            ["lineCommentCr"] = false,
            ["lineCommentNel"] = false,
            ["lineCommentUnicodeLineSeparator"] = false,
            ["lineCommentUnicodeParagraphSeparator"] = false,
            ["blockComment"] = false,
            ["stringLiteral"] = false,
            ["verbatimStringLiteral"] = false,
            ["interpolatedStringLiteral"] = false,
            ["unconditional"] = false,
        };

        // Act
        Dictionary<string, bool> hasViolation = ancestorWalk.ToDictionary(
            entry => entry.Name,
            entry => FindScannerAncestorLinkOrderViolations([entry]).Length > 0,
            StringComparer.Ordinal);

        // Assert
        Assert.Equal(expectedViolations, hasViolation);
    }

    // Test kind: true external-boundary integration test (process/Git and POSIX filesystem boundaries): the scanner stops at a symlinked parent component before accessing a tracked child.
    [Fact]
    public void ScannerSkipsTrackedFileUnderSymlinkedParent()
    {
        // Arrange
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var workspace = new TestWorkspace();
        var checkout = workspace.PathFor("checkout");
        Directory.CreateDirectory(checkout);
        GitCheckout.Git(checkout, "init", "--quiet", "--initial-branch=main");
        var legacyDriver = "Parallel" + "s";
        var trackedChild = Path.Combine("docs", "note.txt");
        Directory.CreateDirectory(Path.Combine(checkout, "docs"));
        File.WriteAllText(Path.Combine(checkout, trackedChild), "clean\n");
        GitCheckout.Git(checkout, "add", "docs");
        GitCheckout.Git(
            checkout,
            "-c", "user.name=fixture",
            "-c", "user.email=fixture@example.invalid",
            "-c", "commit.gpgsign=false",
            "commit", "--quiet", "-m", "fixture");
        var outside = workspace.PathFor("outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "note.txt"), legacyDriver + "\n");
        Directory.Delete(Path.Combine(checkout, "docs"), recursive: true);
        Directory.CreateSymbolicLink(Path.Combine(checkout, "docs"), outside);

        // Act
        var detected = FindLegacyBackendReferences(checkout);

        // Assert
        Assert.Empty(detected);
    }

    // Test kind: true external-boundary integration test (process/Git and POSIX filesystem boundaries): the scanner reports a forbidden tracked child name beneath a symlinked parent without reading through the link.
    [Fact]
    public void ScannerReportsTrackedForbiddenChildNameUnderSymlinkedParent()
    {
        // Arrange
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var workspace = new TestWorkspace();
        var checkout = workspace.PathFor("checkout");
        Directory.CreateDirectory(checkout);
        GitCheckout.Git(checkout, "init", "--quiet", "--initial-branch=main");
        var legacyCommand = "prl" + "ctl";
        var legacyDriver = "Parallel" + "s";
        var trackedChild = Path.Combine("docs", legacyCommand + "-note.txt");
        Directory.CreateDirectory(Path.Combine(checkout, "docs"));
        File.WriteAllText(Path.Combine(checkout, trackedChild), "clean\n");
        GitCheckout.Git(checkout, "add", "docs");
        GitCheckout.Git(
            checkout,
            "-c", "user.name=fixture",
            "-c", "user.email=fixture@example.invalid",
            "-c", "commit.gpgsign=false",
            "commit", "--quiet", "-m", "fixture");
        var outside = workspace.PathFor("outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, Path.GetFileName(trackedChild)), legacyDriver + "\n");
        Directory.Delete(Path.Combine(checkout, "docs"), recursive: true);
        Directory.CreateSymbolicLink(Path.Combine(checkout, "docs"), outside);

        // Act
        var detected = FindLegacyBackendReferences(checkout);

        // Assert
        Assert.Equal([trackedChild], detected);
    }

    // Test kind: state-based unit test over the repository legacy-backend scanner.
    [Fact]
    public void LegacyBackendScannerFailsWithGitDiagnosticWhenTrackedDiscoveryFails()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var diagnostic = "fatal: not a git repository (or any of the parent directories): .git";
        var process = new FakeProcessPort
        {
            RunHandler = _ => new ProcessResult(128, [], Encoding.UTF8.GetBytes(diagnostic + "\n")),
        };

        // Act
        var error = Assert.Throws<InvalidOperationException>(
            () => FindLegacyBackendReferences(workspace.Root, process));

        // Assert
        Assert.Contains("git ls-files -z", error.Message, StringComparison.Ordinal);
        Assert.Contains("128", error.Message, StringComparison.Ordinal);
        Assert.Contains(diagnostic, error.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test over the repository legacy-backend scanner.
    [Fact]
    public void LegacyBackendScannerReportsTimeoutWhenTrackedDiscoveryTimesOut()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var process = new FakeProcessPort
        {
            RunHandler = _ => new ProcessResult(124, [], Encoding.UTF8.GetBytes("git probe timed out"), TimedOut: true),
        };

        // Act
        var error = Assert.Throws<InvalidOperationException>(
            () => FindLegacyBackendReferences(workspace.Root, process));

        // Assert
        Assert.Contains("git ls-files -z", error.Message, StringComparison.Ordinal);
        Assert.Contains("timed out", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("git probe timed out", error.Message, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test over the repository legacy-backend scanner decoding with an owned process fake.
    [Fact]
    public void LegacyBackendScannerDetectsBomMarkedUtf16TextAndSkipsBinary()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        Directory.CreateDirectory(workspace.PathFor("docs"));
        var legacyCommand = "prl" + "ctl";
        var legacyDriver = "Parallel" + "s";
        var bigEndianHit = Path.Combine("docs", "utf16-be.txt");
        var littleEndianHit = Path.Combine("docs", "utf16-le.txt");
        File.WriteAllBytes(
            workspace.PathFor(littleEndianHit),
            [0xFF, 0xFE, .. Encoding.Unicode.GetBytes("line one\n" + legacyDriver + " driver\n")]);
        File.WriteAllBytes(
            workspace.PathFor(bigEndianHit),
            [0xFE, 0xFF, .. Encoding.BigEndianUnicode.GetBytes("line one\n" + legacyCommand + "\n")]);
        File.WriteAllBytes(
            workspace.PathFor(Path.Combine("docs", "binary.bin")),
            [.. Encoding.UTF8.GetBytes(legacyDriver), 0]);
        var process = new FakeProcessPort
        {
            RunHandler = _ => new ProcessResult(
                0,
                Encoding.UTF8.GetBytes("docs/utf16-be.txt\0docs/utf16-le.txt\0docs/binary.bin\0"),
                []),
        };

        // Act
        var detected = FindLegacyBackendReferences(workspace.Root, process);

        // Assert
        Assert.Equal([bigEndianHit + ":2", littleEndianHit + ":2"], detected);
    }

    // Test kind: true external-boundary integration test (filesystem boundary): tracked path discovery skips untracked excluded directories and directory symlinks without listing them.
    [Fact]
    public void LegacyBackendScannerSkipsExcludedDirectoriesAndDirectorySymlinksWithoutListingThem()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var workspace = new TestWorkspace();
        var outside = Path.Combine(Path.GetTempPath(), "oc-fleet-vm-tests-outside-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outside);
        var legacyDriver = "Parallel" + "s";
        var trackedHit = Path.Combine("bin", "fleetctl");
        Directory.CreateDirectory(workspace.PathFor("bin"));
        Directory.CreateDirectory(workspace.PathFor("docs"));
        Directory.CreateDirectory(workspace.PathFor(".git"));
        File.WriteAllText(workspace.PathFor(trackedHit), "line one\n" + legacyDriver + "\n");
        File.WriteAllText(workspace.PathFor(Path.Combine("docs", "clean.txt")), "clean\n");
        File.WriteAllText(Path.Combine(outside, "leak.txt"), legacyDriver + "\n");
        Directory.CreateSymbolicLink(workspace.PathFor(Path.Combine("docs", "linked")), outside);
        var lockedDirectories = new[]
        {
            workspace.PathFor(Path.Combine(".git", "locked")),
            workspace.PathFor(Path.Combine("bin", "untracked")),
            workspace.PathFor("coverage"),
        };
        foreach (var directory in lockedDirectories)
        {
            Directory.CreateDirectory(directory);
            File.SetUnixFileMode(directory, UnixFileMode.None);
        }

        var process = new FakeProcessPort
        {
            RunHandler = _ => new ProcessResult(0, Encoding.UTF8.GetBytes("bin/fleetctl\0"), []),
        };

        try
        {
            // Act
            var detected = FindLegacyBackendReferences(workspace.Root, process);

            // Assert
            Assert.Equal([trackedHit + ":2"], detected);
        }
        finally
        {
            foreach (var directory in lockedDirectories)
            {
                File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            Directory.Delete(outside, recursive: true);
        }
    }

    // Test kind: state-based unit test proving ignored-directory filtering is repo-relative.
    [Fact]
    public void PythonGuardrailDetectsTrackedPythonUnderWorktreeLikeAncestor()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var repo = Path.Combine(workspace.Root, ".fleet", "worktrees", "feature");
        Directory.CreateDirectory(Path.Combine(repo, "scripts"));
        Directory.CreateDirectory(Path.Combine(repo, ".fleet"));
        Directory.CreateDirectory(Path.Combine(repo, "obj"));
        File.WriteAllText(Path.Combine(repo, "scripts", "leak.py"), "print('x')");
        File.WriteAllText(Path.Combine(repo, ".fleet", "ignored.py"), "print('x')");
        File.WriteAllText(Path.Combine(repo, "obj", "ignored.py"), "print('x')");

        // Act
        var detected = FindRepoPythonFiles(repo);

        // Assert
        Assert.Equal([Path.Combine("scripts", "leak.py")], detected);
    }

    // Test kind: state-based unit test over active VM guard source.
    [Fact]
    public void ActiveVmGuardsDoNotAuthorizeHostedCiMarkerOrBootstrap()
    {
        // Arrange
        var root = RepositoryRoot();
        (string Path, string Text)[] sources = GuardSourcePaths
            .Select(relative => (Path: relative, Text: File.ReadAllText(Path.Combine(root, relative))))
            .ToArray();
        var hostedTokens = HostedGuardTokens;

        // Act
        var violations = sources
            .SelectMany(source => hostedTokens
                .Where(token => source.Text.Contains(token, StringComparison.Ordinal))
                .Select(token => $"{source.Path}:{token}"))
            .OrderBy(value => value, StringComparer.Ordinal)
            .ToArray();
        var bootstrapExists = File.Exists(Path.Combine(root, "scripts", "start_ci_isolation_channel.sh"));

        // Assert
        Assert.False(bootstrapExists);
        Assert.Empty(violations);
    }

    // Test kind: state-based unit test for board shell wrappers.
    [Fact]
    public void BoardWrappersInvokeOnlyTheCSharpVmTool()
    {
        // Arrange
        var root = RepositoryRoot();
        var wrappers = new[]
        {
            "apps/board-prototype/scripts/launch-check.sh",
            "apps/board-prototype/scripts/measure.sh",
            "apps/board-prototype/scripts/package.sh",
            "scripts/oc-fleet-vm.sh",
        };

        // Act
        Dictionary<string, string> contents = wrappers.ToDictionary(
            relative => relative,
            relative => File.ReadAllText(Path.Combine(root, relative)),
            StringComparer.Ordinal);

        // Assert
        Assert.All(wrappers, wrapper => Assert.Contains("OcFleet.VmRunner", contents[wrapper], StringComparison.Ordinal));
        Assert.All(wrappers, wrapper => Assert.DoesNotContain("prl" + "ctl", contents[wrapper], StringComparison.OrdinalIgnoreCase));
        Assert.All(wrappers, wrapper => Assert.DoesNotContain("python", contents[wrapper], StringComparison.OrdinalIgnoreCase));
    }

    // Test kind: state-based unit test over provisioning source.
    [Fact]
    public void ProvisioningSourceHasOnlyReadOnlyProbesAndNoInstallers()
    {
        // Arrange
        var root = RepositoryRoot();
        var provisioning = File.ReadAllText(Path.Combine(root, "src", "OcFleet.VmRunner", "Provisioning.cs"));
        ExecCommand[] probes = ProvisionCatalog.Steps.Select(step => step.Probe).ToArray();
        var driver = File.ReadAllText(Path.Combine(root, "src", "OcFleet.VmRunner", "TartDriver.cs"));
        var start = driver.IndexOf("public ProcessResult ExecuteAsRoot", StringComparison.Ordinal);
        var rootMethod = driver[start..driver.IndexOf("public void CopyIn", start, StringComparison.Ordinal)];
        var guestStart = driver.IndexOf("private ProcessResult RunGuest", StringComparison.Ordinal);
        var guestRunner = driver[guestStart..driver.IndexOf("private ProcessResult RunWithProbeRetry", guestStart, StringComparison.Ordinal)];

        // Act
        var hasInstaller = provisioning.Contains("apt-get", StringComparison.Ordinal)
            || provisioning.Contains("curl", StringComparison.Ordinal)
            || provisioning.Contains("visudo", StringComparison.Ordinal)
            || provisioning.Contains("ExecuteAsRoot", StringComparison.Ordinal)
            || provisioning.Contains("--apply", StringComparison.Ordinal);
        var hasLegacy = provisioning.Contains("prl" + "ctl", StringComparison.OrdinalIgnoreCase)
            || provisioning.Contains("Parallel" + "s", StringComparison.OrdinalIgnoreCase)
            || provisioning.Contains("python", StringComparison.OrdinalIgnoreCase);

        // Assert
        Assert.False(hasInstaller);
        Assert.False(hasLegacy);
        Assert.All(probes, probe => Assert.True(probe.ReadOnlyProbe));
        Assert.All(probes, probe => Assert.False(probe.AsRoot));
        Assert.Contains("RunGuest(", rootMethod, StringComparison.Ordinal);
        Assert.Contains("Target()", guestRunner, StringComparison.Ordinal);
        Assert.Contains("AsRoot = true", rootMethod, StringComparison.Ordinal);
        Assert.Contains("sudo", driver, StringComparison.Ordinal);
        Assert.Contains("-n", driver, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test over the sudo command-position matcher.
    [Theory]
    [InlineData("sudo -n id", true)]
    [InlineData("a && sudo id", true)]
    [InlineData("a; sudo id", true)]
    [InlineData("a | sudo id", true)]
    [InlineData("(sudo id)", true)]
    [InlineData("first\n  sudo id", true)]
    [InlineData("visudo -cf file", false)]
    [InlineData("/etc/sudoers.d/file", false)]
    [InlineData("apt-get install -y sudo", false)]
    public void SudoMatcherDetectsOnlyCommandPositionTokens(string text, bool expected)
    {
        // Arrange
        var input = text;

        // Act
        var detected = ContainsSudoCommand(input);

        // Assert
        Assert.Equal(expected, detected);
    }

    // Test kind: state-based unit test over VM runner documentation.
    [Fact]
    public void VmRunnerDocsOmitRemovedProvisionOptionsAndLegacyVendorGuidance()
    {
        // Arrange
        var docs = File.ReadAllText(Path.Combine(RepositoryRoot(), "docs", "testing-vm-runner.md"));

        // Act
        var violations = RemovedDocsTokens
            .Where(token => docs.Contains(token, StringComparison.OrdinalIgnoreCase))
            .ToArray();

        // Assert
        Assert.Empty(violations);
    }

    // Test kind: state-based unit test over VM runner documentation.
    [Theory]
    [InlineData(".fleet/vm-audit/")]
    [InlineData("run --keep")]
    [InlineData("stopped or absent")]
    [InlineData("only when the primary append fails")]
    [InlineData("OC_FLEET_VM_INTEGRATION")]
    public void VmRunnerDocsDocumentAuditLogLocationAndKeptRunProvisioning(string required)
    {
        // Arrange
        var docs = File.ReadAllText(Path.Combine(RepositoryRoot(), "docs", "testing-vm-runner.md"));

        // Act
        var present = docs.Contains(required, StringComparison.Ordinal);

        // Assert
        Assert.True(present);
    }

    // Test kind: state-based unit test over the raw-script catalog scan (regression: a script that starts with sudo).
    [Theory]
    [InlineData("sudo -n id", true)]
    [InlineData("id -u && sudo id", true)]
    [InlineData("visudo -cf f", false)]
    public void CatalogScanMatchesTheRawScriptArgumentPassedToTheShell(string script, bool expected)
    {
        // Arrange
        ExecCommand[] commands = new[] { new ExecCommand(["sh", "-c", script], string.Empty) };

        // Act
        var detected = ScriptsContainSudo(commands);

        // Assert
        Assert.Equal(expected, detected);
    }

    // Test kind: state-based unit test over the raw-script catalog scan for non-shell commands.
    [Fact]
    public void CatalogScanIgnoresCommandsThatAreNotShellScripts()
    {
        // Arrange
        ExecCommand[] commands = new[] { new ExecCommand(["sudo", "id"], string.Empty) };

        // Act
        var detected = ScriptsContainSudo(commands);

        // Assert
        Assert.False(detected);
    }

    // Test kind: contract test over the GUI harness browser discovery source.
    [Fact]
    public void BrowserProbeFollowsTheGuiHarnessDiscoveryOrder()
    {
        // Arrange
        var harness = File.ReadAllText(Path.Combine(RepositoryRoot(), "plugin", "test", "e2e", "harness", "chrome-host.ts"));
        var overrides = BrowserEnvRegex().Matches(harness)
            .Select(match => "$" + match.Groups[1].Value)
            .Distinct()
            .ToArray();
        var darwinBlock = DarwinBlockRegex().Match(harness).Groups["paths"].Value;
        var darwinPaths = PathRegex().Matches(darwinBlock).Select(match => match.Groups["path"].Value).ToArray();
        var linuxBlock = LinuxBlockRegex().Match(harness).Groups["paths"].Value;
        var linuxPaths = PathRegex().Matches(linuxBlock).Select(match => match.Groups["path"].Value).ToArray();
        var probe = ProvisionCatalog.Steps.Single(step => step.Id == "browser").Probe.Arguments[2];

        // Act
        var expectedOrder = overrides.Concat(darwinPaths).Concat(linuxPaths).ToArray();
        var positions = expectedOrder.Select(token => probe.IndexOf(token, StringComparison.Ordinal)).ToArray();

        // Assert
        Assert.Equal(["$OPENCODE_GUI_BROWSER", "$CHROME_PATH"], overrides);
        Assert.Equal(3, darwinPaths.Length);
        Assert.Equal(4, linuxPaths.Length);
        Assert.All(positions, position => Assert.True(position >= 0));
        Assert.Equal(positions.Order(), positions);
        Assert.DoesNotContain("command -v", probe, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test over repository source text.
    [Fact]
    public void RuntimeTouchedTestsAndDocsContainNoRemovedRunLockOrArchiveSymbols()
    {
        // Arrange
        var root = RepositoryRoot();
        var scanPaths = Directory
            .EnumerateFiles(Path.Combine(root, "src", "OcFleet.VmRunner"), "*.cs", SearchOption.TopDirectoryOnly)
            .Concat(Directory.EnumerateFiles(Path.Combine(root, "tests", "OcFleet.VmRunner.Tests"), "*.cs", SearchOption.TopDirectoryOnly))
            .Append(Path.Combine(root, "docs", "testing-vm-runner.md"));

        // Act
        var violations = scanPaths
            .SelectMany(path => File.ReadLines(path)
                .Select((line, index) => (Path: Path.GetRelativePath(root, path), Line: index + 1, Text: line))
                .Where(entry => ContainsRemovedRunLockOrArchiveSymbol(entry.Text))
                .Where(entry => !IsAllowedRemovedSymbolInput(entry.Path, entry.Text.Trim()))
                .Select(entry => $"{entry.Path}:{entry.Line}"))
            .OrderBy(value => value, StringComparer.Ordinal)
            .ToArray();

        // Assert
        Assert.Empty(violations);
    }

    internal static bool ContainsSudoCommand(string text) => SudoCommand.IsMatch(text);

    internal static bool ScriptsContainSudo(IEnumerable<ExecCommand> commands) =>
        commands.Any(command => command.Arguments is [_, "-c", var script, ..] && ContainsSudoCommand(script));

    [GeneratedRegex(@"env\.([A-Z_]+)\b")]
    private static partial Regex BrowserEnvRegex();

    [GeneratedRegex(@"darwin:\s*\[(?<paths>[^\]]*)\]")]
    private static partial Regex DarwinBlockRegex();

    [GeneratedRegex(@"linux:\s*\[(?<paths>[^\]]*)\]")]
    private static partial Regex LinuxBlockRegex();

    [GeneratedRegex("\"(?<path>/[^\"]+)\"")]
    private static partial Regex PathRegex();

    private static readonly Regex SudoCommand = new(
        @"(^|[;&|(])\s*sudo\b",
        RegexOptions.Multiline | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    private static readonly string[] RemovedRunLockOrArchiveFragments =
    [
        "candidate." + "Legacy",
        "RunCandidate." + "Legacy",
        "Legacy" + ":",
        "bool " + "Legacy",
        "legacy" + ":",
        ".un" + "safe",
        "Marker" + "Path",
        "LegacyLock" + "Path",
        "IsLegacy" + "LockHeld",
        "TarEntryFormat." + "V7",
        "V7" + "RegularFile",
        "V7" + "TarEntry",
    ];

    private static readonly Regex RemovedRunLockOrArchiveIdentifier = new(
        @"\b(?:Channel" + @"Socket|Channel" + @"Ready)\b",
        RegexOptions.CultureInvariant);

    private static readonly Regex OldVmGlobalLockLiteral = new(
        "vm-" + @"[^/\s""']*\.lock",
        RegexOptions.CultureInvariant);

    private static bool ContainsRemovedRunLockOrArchiveSymbol(string line) =>
        Array.Exists(RemovedRunLockOrArchiveFragments, fragment => line.Contains(fragment, StringComparison.Ordinal))
        || RemovedRunLockOrArchiveIdentifier.IsMatch(line)
        || OldVmGlobalLockLiteral.IsMatch(line);

    private static bool IsAllowedRemovedSymbolInput(string relativePath, string line)
    {
        (string Path, string Line)[] allowed =
        [
            ("tests/OcFleet.VmRunner.Tests/ArchiveTests.cs", "? new " + "V7" + "TarEntry(TarEntryType.Directory, \"old-dir/\")"),
            ("tests/OcFleet.VmRunner.Tests/ArchiveTests.cs", ": new " + "V7" + "TarEntry(TarEntryType.V7" + "RegularFile, \"old-file.txt\")"),
            ("tests/OcFleet.VmRunner.Tests/PowerStateTests.cs", "var marker = state.PathFor($\"vm-{SelectedId}.un" + "safe\");"),
            ("tests/OcFleet.VmRunner.Tests/PowerStateTests.cs", "var oldLock = state.PathFor($\"vm-{SelectedId}." + "lock\");"),
            ("tests/OcFleet.VmRunner.Tests/PowerStateTests.cs", "File.WriteAllText(state.PathFor($\"vm-{SelectedId}.un" + "safe\"), \"run-obsolete\");"),
            ("tests/OcFleet.VmRunner.Tests/RecoverTests.cs", "var marker = locks.PathFor($\"vm-{SelectedId}.un" + "safe\");"),
            ("tests/OcFleet.VmRunner.Tests/RecoverTests.cs", "var oldLock = locks.PathFor($\"vm-{SelectedId}." + "lock\");"),
        ];
        return Array.Exists(allowed, entry => entry.Path == relativePath && entry.Line == line);
    }

    private static bool ContainsForbiddenRuntime(string line)
    {
        var lowered = line.ToLowerInvariant();
        return lowered.Contains("python", StringComparison.Ordinal)
            || lowered.Contains("qemu-system", StringComparison.Ordinal)
            || lowered.Contains("qemu-img", StringComparison.Ordinal)
            || lowered.Contains(".qcow2", StringComparison.Ordinal)
            || lowered.Contains("run_ui_tests_vm", StringComparison.Ordinal)
            || lowered.Contains("isolation_guard.py", StringComparison.Ordinal)
            || lowered.Contains("check_dotnet_coverage", StringComparison.Ordinal)
            || lowered.Contains("check_ui_vm_coverage", StringComparison.Ordinal)
            || lowered.Contains("start_ci_isolation_channel", StringComparison.Ordinal);
    }

    internal static string[] FindRepoPythonFiles(string root)
    {
        var fullRoot = Path.GetFullPath(root);
        return Directory.EnumerateFiles(fullRoot, "*.py", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(fullRoot, path))
            .Where(relative => !IsIgnoredRelativePath(relative))
            .OrderBy(relative => relative, StringComparer.Ordinal)
            .ToArray();
    }

    internal static bool IsIgnoredRelativePath(string relativePath)
    {
        var segments = relativePath.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);
        return segments.Take(segments.Length - 1).Any(segment =>
            segment is ".git" or "node_modules" or "bin" or "obj" or "artifacts" or ".fleet");
    }

    private static readonly string[] LegacyBackendTokens = ["parallel" + "s", "prl" + "ctl"];

    private static readonly string[] AllowedScannerFilesystemOperations =
    [
        "DirectoryInfo.Attributes",
        "DirectoryInfo.LinkTarget",
        "FileInfo.LinkTarget",
        "File.ReadAllBytes",
        "Path.Combine",
    ];

    private static readonly string[] ScannerFilesystemDispatchSignatures =
    [
        "private static void ScanLegacyBackendPath(",
        "private static string? ResolveLegacyBackendEntry(",
        "private static bool IsLegacyBackendAncestorSafeDirectory(",
        "private static void AddLegacyBackendLinkViolations(",
    ];

    private static readonly Regex ScannerFilesystemStatic = new(
        @"\b(?<type>File|Directory|Path)\.(?<member>[A-Za-z_][A-Za-z0-9_]*)(?<call>\s*\()?",
        RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    private static readonly Regex ScannerFilesystemConstructor = new(
        @"\bnew\s+(?<type>FileInfo|DirectoryInfo|FileSystemInfo)\s*\(",
        RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    private static readonly Regex ScannerChainedMember = new(
        @"^\s*\.\s*(?<member>[A-Za-z_][A-Za-z0-9_]*)",
        RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    private static readonly Regex ScannerReferentIdentifier = new(
        @"\blinkTarget\b",
        RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    private static readonly string[] ScannerAncestorWalkSignatures =
    [
        "private static string? ResolveLegacyBackendEntry(",
        "private static bool IsLegacyBackendAncestorSafeDirectory(",
    ];

    private static readonly Regex ScannerDirectoryInfoAssignment = new(
        @"\b(?:DirectoryInfo\s+)?(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*=\s*new\s+DirectoryInfo\s*\(\s*(?<path>[^()]*?)\s*\)\s*;",
        RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    private static readonly Regex ScannerDirectoryInfoMember = new(
        @"(?:new\s+DirectoryInfo\s*\(\s*(?<newPath>[^()]*?)\s*\)|(?<variable>[A-Za-z_][A-Za-z0-9_]*))\s*\.\s*(?<member>[A-Za-z_][A-Za-z0-9_]*)",
        RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    private static readonly Regex ScannerLinkTargetGuard = new(
        @"\bif\s*\(\s*(?:new\s+DirectoryInfo\s*\(\s*(?<newPath>[^()]*?)\s*\)|(?<variable>[A-Za-z_][A-Za-z0-9_]*))\s*\.\s*LinkTarget\s+(?:is\s+not\s+null|!=\s*null)\s*\)\s*(?<body>\{[^{}]*\}|[^;{}]+;)",
        RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    private static readonly Regex ScannerImmediateSkip = new(
        @"^(?:return|continue|break|throw)\b",
        RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    private static readonly Regex ScannerAncestorJump = new(
        @"\b(?:goto|switch)\b",
        RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    private static readonly Regex ScannerConditionalDirective = new(
        @"(?:\A|(?<=[\r\n\u0085\u2028\u2029]))[ \t\v\f\p{Zs}]*#[ \t\v\f\p{Zs}]*(?<keyword>if|elif|else|endif)\b",
        RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    private readonly record struct ScannerConditionalDirectiveMatch(
        int Index,
        string Keyword);

    private readonly record struct ScannerAncestorMethod(
        string Name,
        string Body,
        bool EnclosedByConditionalDirective);

    private readonly record struct ScannerDirectoryInfoAccess(
        string Receiver,
        string ReceiverKey,
        string Member,
        int Index);

    private readonly record struct ScannerLinkGuard(
        string ReceiverKey,
        int StartIndex,
        int EndIndex,
        int EnclosingBlockEnd);

    internal static string[] FindLegacyBackendReferences(string root) =>
        FindLegacyBackendReferences(root, new SystemProcessPort());

    internal static string[] FindLegacyBackendReferences(string root, IProcessPort process)
    {
        var fullRoot = Path.GetFullPath(root);
        HashSet<string> trackedPaths = GetTrackedLegacyBackendPaths(fullRoot, process);
        HashSet<string> candidatePaths = GetLegacyBackendCandidatePaths(fullRoot, trackedPaths, process);
        var violations = new List<string>();
        foreach (var candidatePath in candidatePaths.OrderBy(value => value, StringComparer.Ordinal))
        {
            var relative = candidatePath.Replace('/', Path.DirectorySeparatorChar);
            var normalized = NormalizeLegacyBackendPath(relative);
            if (IsGeneratedLegacyBackendPath(relative) && !trackedPaths.Contains(normalized))
            {
                continue;
            }

            ScanLegacyBackendPath(fullRoot, relative, violations);
        }

        return violations.OrderBy(value => value, StringComparer.Ordinal).ToArray();
    }

    private static void ScanLegacyBackendPath(
        string root,
        string relative,
        List<string> violations)
    {
        AddLegacyBackendNameViolation(relative, violations);
        string? entry = ResolveLegacyBackendEntry(root, relative);
        if (entry is null)
        {
            return;
        }

        string? linkTarget = new FileInfo(entry).LinkTarget;
        if (linkTarget is not null)
        {
            AddLegacyBackendLinkViolations(relative, linkTarget, violations);
            return;
        }

        string[]? lines = ReadLegacyBackendLines(File.ReadAllBytes(entry));
        if (lines is not null)
        {
            AddLegacyBackendLineViolations(relative, lines, violations);
        }
    }

    private static string? ResolveLegacyBackendEntry(string root, string relative)
    {
        string[] segments = SplitLegacyBackendRelativePath(relative);
        var current = root;
        for (var index = 0; index < segments.Length - 1; index++)
        {
            current = Path.Combine(current, segments[index]);
            if (!IsLegacyBackendAncestorSafeDirectory(current))
            {
                return null;
            }
        }

        return Path.Combine(current, segments[^1]);
    }

    private static string[] SplitLegacyBackendRelativePath(string relative)
    {
        string[] segments = relative.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);
        if (Path.IsPathRooted(relative)
            || segments.Length == 0
            || Array.Exists(segments, segment => segment is "." or ".."))
        {
            throw new InvalidOperationException($"unsafe repository-relative path '{relative}'");
        }

        return segments;
    }

    private static bool IsLegacyBackendAncestorSafeDirectory(string path)
    {
        if (new DirectoryInfo(path).LinkTarget is not null)
        {
            return false;
        }

        FileAttributes attributes;
        try
        {
            attributes = new DirectoryInfo(path).Attributes;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }

        return attributes != (FileAttributes)(-1)
            && (attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) == FileAttributes.Directory;
    }

    private static void AddLegacyBackendLinkViolations(
        string relative,
        string linkTarget,
        List<string> violations)
    {
        AddLegacyBackendLineViolations(relative, linkTarget.Split('\n'), violations);
    }

    private static void AddLegacyBackendNameViolation(string relative, List<string> violations)
    {
        if (ContainsLegacyBackendToken(relative))
        {
            violations.Add(relative);
        }
    }

    private static void AddLegacyBackendLineViolations(
        string relative,
        string[] lines,
        List<string> violations)
    {
        for (var index = 0; index < lines.Length; index++)
        {
            if (ContainsLegacyBackendToken(lines[index]))
            {
                violations.Add($"{relative}:{index + 1}");
            }
        }
    }

    private static string ExtractScannerFilesystemDispatch(string source) =>
        string.Join(
            Environment.NewLine,
            ScannerFilesystemDispatchSignatures.Select(signature => ExtractMethodBody(source, signature)));

    private static string ExtractMethodBody(string source, string signature) =>
        ExtractMethodBodyRange(source, signature).Body;

    private static (string Body, int Start, int End) ExtractMethodBodyRange(
        string source,
        string signature)
    {
        var masked = MaskScannerCommentsAndLiterals(source);
        var start = masked.IndexOf("\n    " + signature, StringComparison.Ordinal);
        if (start < 0)
        {
            throw new InvalidOperationException($"{signature} was not found");
        }

        var open = masked.IndexOf('{', start);
        if (open < 0)
        {
            throw new InvalidOperationException($"{signature} body was not found");
        }

        var end = FindBraceBlockEnd(masked, open);
        return (source[open..(end + 1)], start, end);
    }

    private static string ExtractBraceBlock(string source, int open)
    {
        var end = FindBraceBlockEnd(MaskScannerCommentsAndLiterals(source), open);
        return source[open..(end + 1)];
    }

    private static int FindBraceBlockEnd(string maskedSource, int open)
    {
        var depth = 0;
        for (var index = open; index < maskedSource.Length; index++)
        {
            depth += maskedSource[index] switch
            {
                '{' => 1,
                '}' => -1,
                _ => 0,
            };
            if (depth == 0)
            {
                return index;
            }
        }

        throw new InvalidOperationException("brace block was not terminated");
    }

    private static string ExtractScannerLinkBranch(string dispatch)
    {
        const string marker = "if (linkTarget is not null)";
        var masked = MaskScannerCommentsAndLiterals(dispatch);
        var markerIndex = masked.IndexOf(marker, StringComparison.Ordinal);
        if (markerIndex < 0)
        {
            throw new InvalidOperationException("scanner link branch was not found");
        }

        var open = masked.IndexOf('{', markerIndex + marker.Length);
        if (open < 0)
        {
            throw new InvalidOperationException("scanner link branch body was not found");
        }

        return ExtractBraceBlock(dispatch, open);
    }

    private static ScannerAncestorMethod[] ExtractScannerAncestorWalk(string source)
    {
        ScannerConditionalDirectiveMatch[] directives = FindScannerConditionalDirectives(source);
        return ScannerAncestorWalkSignatures
            .Select(signature =>
            {
                var (body, start, end) = ExtractMethodBodyRange(source, signature);
                return new ScannerAncestorMethod(
                    SignatureMethodName(signature),
                    body,
                    IsSubjectToConditionalCompilation(directives, start, end));
            })
            .ToArray();
    }

    private static string SignatureMethodName(string signature)
    {
        var open = signature.IndexOf('(');
        var withoutParameters = open < 0 ? signature : signature[..open];
        var separator = withoutParameters.LastIndexOf(' ');
        return separator < 0 ? withoutParameters : withoutParameters[(separator + 1)..];
    }

    private static string[] FindScannerAncestorLinkOrderViolations((string Name, string Body)[] ancestorWalk) =>
        FindScannerAncestorLinkOrderViolations(
            ancestorWalk
                .Select(entry => new ScannerAncestorMethod(entry.Name, entry.Body, false))
                .ToArray());

    private static string[] FindScannerAncestorLinkOrderViolations(ScannerAncestorMethod[] ancestorWalk)
    {
        var violations = new List<string>();
        foreach (var method in ancestorWalk)
        {
            violations.AddRange(FindAncestorMethodLinkOrderViolations(method));
        }

        return violations
            .Distinct(StringComparer.Ordinal)
            .OrderBy(value => value, StringComparer.Ordinal)
            .ToArray();
    }

    private static string[] FindAncestorMethodLinkOrderViolations(ScannerAncestorMethod method)
    {
        if (method.EnclosedByConditionalDirective || ContainsConditionalDirective(method.Body))
        {
            return [$"{method.Name}: ancestor walk is subject to conditional compilation"];
        }

        var executable = MaskScannerCommentsAndLiterals(method.Body);
        if (ScannerAncestorJump.IsMatch(executable))
        {
            return [$"{method.Name}: ancestor walk contains a jump that can bypass the LinkTarget guard"];
        }

        Dictionary<string, string> variables = ReadDirectoryInfoVariables(executable);
        ScannerDirectoryInfoAccess[] accesses = ReadDirectoryInfoMemberAccesses(executable, variables);
        ScannerLinkGuard[] guards = ReadLinkTargetGuards(executable, variables);
        return accesses
            .Where(access => access.Member == "Attributes")
            .Where(access => !HasDominatingLinkTargetGuard(executable, access, guards))
            .Select(access => FormatLinkOrderViolation(method.Name, access, guards))
            .ToArray();
    }

    private static ScannerConditionalDirectiveMatch[] FindScannerConditionalDirectives(string source)
    {
        var masked = MaskScannerCommentsAndLiterals(source);
        return ScannerConditionalDirective.Matches(masked)
            .Select(match => new ScannerConditionalDirectiveMatch(
                match.Index,
                match.Groups["keyword"].Value))
            .ToArray();
    }

    private static bool IsSubjectToConditionalCompilation(
        ScannerConditionalDirectiveMatch[] directives,
        int start,
        int end)
    {
        var depth = 0;
        foreach (var directive in directives)
        {
            if (directive.Index >= start)
            {
                return directive.Index <= end || depth > 0;
            }

            depth = directive.Keyword switch
            {
                "if" => depth + 1,
                "endif" => Math.Max(0, depth - 1),
                _ => depth,
            };
        }

        return depth > 0;
    }

    private static bool ContainsConditionalDirective(string source) =>
        ScannerConditionalDirective.IsMatch(MaskScannerCommentsAndLiterals(source));

    private static bool HasDominatingLinkTargetGuard(
        string source,
        ScannerDirectoryInfoAccess access,
        ScannerLinkGuard[] guards) =>
        Array.Exists(
            guards,
            guard => guard.ReceiverKey == access.ReceiverKey
                && guard.EndIndex <= access.Index
                && IsStatementBoundary(source, guard.StartIndex)
                && guard.EnclosingBlockEnd > access.Index);

    private static string FormatLinkOrderViolation(
        string methodName,
        ScannerDirectoryInfoAccess access,
        ScannerLinkGuard[] guards)
    {
        ScannerLinkGuard[] matching = Array.FindAll(
            guards,
            guard => guard.ReceiverKey == access.ReceiverKey);
        if (matching.Length == 0)
        {
            return $"{methodName}: DirectoryInfo.Attributes on receiver '{access.Receiver}' has no LinkTarget guard";
        }

        return Array.Exists(matching, guard => guard.StartIndex < access.Index)
            ? $"{methodName}: DirectoryInfo.Attributes on receiver '{access.Receiver}' is not guarded by a dominating LinkTarget skip on every path"
            : $"{methodName}: DirectoryInfo.Attributes on receiver '{access.Receiver}' precedes LinkTarget guard";
    }

    private static bool IsStatementBoundary(string source, int index)
    {
        var cursor = index - 1;
        while (cursor >= 0 && char.IsWhiteSpace(source[cursor]))
        {
            cursor--;
        }

        return cursor < 0 || source[cursor] is '{' or '}' or ';';
    }

    private static int FindEnclosingBlockOpen(string source, int index)
    {
        var opens = new Stack<int>();
        for (var cursor = 0; cursor < index; cursor++)
        {
            if (source[cursor] == '{')
            {
                opens.Push(cursor);
            }
            else if (source[cursor] == '}' && opens.Count > 0)
            {
                opens.Pop();
            }
        }

        return opens.Count == 0 ? -1 : opens.Peek();
    }

    private static int FindEnclosingBlockEnd(string source, int index)
    {
        var open = FindEnclosingBlockOpen(source, index);
        if (open < 0)
        {
            return int.MaxValue;
        }

        var depth = 0;
        for (var cursor = open; cursor < source.Length; cursor++)
        {
            depth += source[cursor] switch
            {
                '{' => 1,
                '}' => -1,
                _ => 0,
            };
            if (depth == 0)
            {
                return cursor;
            }
        }

        return -1;
    }

    private static Dictionary<string, string> ReadDirectoryInfoVariables(string source)
    {
        var variables = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match match in ScannerDirectoryInfoAssignment.Matches(source))
        {
            variables[match.Groups["name"].Value] =
                NormalizeScannerPathExpression(match.Groups["path"].Value);
        }

        return variables;
    }

    private static ScannerDirectoryInfoAccess[] ReadDirectoryInfoMemberAccesses(
        string source,
        Dictionary<string, string> variables)
    {
        var accesses = new List<ScannerDirectoryInfoAccess>();
        foreach (Match match in ScannerDirectoryInfoMember.Matches(source))
        {
            var member = match.Groups["member"].Value;
            if (member is not ("LinkTarget" or "Attributes"))
            {
                continue;
            }

            var newPath = match.Groups["newPath"];
            var variable = match.Groups["variable"];
            var receiverKey = newPath.Success
                ? NormalizeScannerPathExpression(newPath.Value)
                : variables.GetValueOrDefault(variable.Value);
            if (receiverKey is null)
            {
                continue;
            }

            var receiver = newPath.Success ? $"new DirectoryInfo({receiverKey})" : variable.Value;
            accesses.Add(new ScannerDirectoryInfoAccess(receiver, receiverKey, member, match.Index));
        }

        return [.. accesses];
    }

    private static ScannerLinkGuard[] ReadLinkTargetGuards(
        string source,
        Dictionary<string, string> variables)
    {
        var guards = new List<ScannerLinkGuard>();
        foreach (Match match in ScannerLinkTargetGuard.Matches(source))
        {
            var newPath = match.Groups["newPath"];
            var variable = match.Groups["variable"];
            var receiverKey = newPath.Success
                ? NormalizeScannerPathExpression(newPath.Value)
                : variables.GetValueOrDefault(variable.Value);
            if (receiverKey is null || !IsImmediateSkipBody(match.Groups["body"].Value))
            {
                continue;
            }

            guards.Add(new ScannerLinkGuard(
                receiverKey,
                match.Index,
                match.Index + match.Length,
                FindEnclosingBlockEnd(source, match.Index)));
        }

        return [.. guards];
    }

    private static bool IsImmediateSkipBody(string body)
    {
        var trimmed = body.Trim();
        if (trimmed.StartsWith('{') && trimmed.EndsWith('}'))
        {
            trimmed = trimmed[1..^1].TrimStart();
        }

        return ScannerImmediateSkip.IsMatch(trimmed);
    }

    private static string NormalizeScannerPathExpression(string expression) =>
        string.Concat(expression.Where(character => !char.IsWhiteSpace(character)));

    private static string MaskScannerCommentsAndLiterals(string source)
    {
        var result = new StringBuilder(source.Length);
        var index = 0;
        while (index < source.Length)
        {
            var current = source[index];
            var next = index + 1 < source.Length ? source[index + 1] : '\0';
            if (current == '/' && next == '/')
            {
                index = SkipLineComment(source, index, result);
                continue;
            }

            if (current == '/' && next == '*')
            {
                index = SkipBlockComment(source, index, result);
                continue;
            }

            if (current == '"' || current == '\'')
            {
                index = SkipQuotedLiteral(source, index, result, current);
                continue;
            }

            result.Append(current);
            index++;
        }

        return result.ToString();
    }

    private static void AppendMaskedChar(StringBuilder result, char value) =>
        result.Append(IsCSharpLineTerminator(value) ? value : ' ');

    private static bool IsCSharpLineTerminator(char value) =>
        value is '\n' or '\r' or '\u0085' or '\u2028' or '\u2029';

    private static int SkipLineComment(string source, int start, StringBuilder result)
    {
        var index = start;
        while (index < source.Length && !IsCSharpLineTerminator(source[index]))
        {
            AppendMaskedChar(result, source[index]);
            index++;
        }

        if (index < source.Length)
        {
            AppendMaskedChar(result, source[index]);
            index++;
        }

        return index;
    }

    private static int SkipBlockComment(string source, int start, StringBuilder result)
    {
        result.Append("  ");
        var index = start + 2;
        while (index < source.Length && !IsBlockCommentEnd(source, index))
        {
            AppendMaskedChar(result, source[index]);
            index++;
        }

        var end = Math.Min(index + 2, source.Length);
        for (var cursor = index; cursor < end; cursor++)
        {
            result.Append(' ');
        }

        return end;
    }

    private static bool IsBlockCommentEnd(string source, int index) =>
        source[index] == '*' && index + 1 < source.Length && source[index + 1] == '/';

    private static int SkipQuotedLiteral(string source, int start, StringBuilder result, char quote)
    {
        var verbatim = IsVerbatimStringStart(source, start, quote);
        result.Append(' ');
        var index = start + 1;
        while (index < source.Length)
        {
            var current = source[index];
            if (IsQuotedLiteralTerminator(source, index, current, quote, verbatim))
            {
                result.Append(' ');
                return index + 1;
            }

            index = SkipQuotedLiteralStep(source, index, current, verbatim, result);
        }

        return index;
    }

    private static bool IsVerbatimStringStart(string source, int start, char quote) =>
        quote == '"'
        && start > 0
        && (source[start - 1] == '@'
            || (source[start - 1] == '$' && start > 1 && source[start - 2] == '@'));

    private static bool IsQuotedLiteralTerminator(
        string source,
        int index,
        char current,
        char quote,
        bool verbatim)
    {
        if (current != quote)
        {
            return false;
        }

        return !verbatim || index + 1 >= source.Length || source[index + 1] != '"';
    }

    private static int SkipQuotedLiteralStep(
        string source,
        int index,
        char current,
        bool verbatim,
        StringBuilder result)
    {
        if (verbatim && current == '"' && index + 1 < source.Length && source[index + 1] == '"')
        {
            result.Append("  ");
            return index + 2;
        }

        if (!verbatim && current == '\\' && index + 1 < source.Length)
        {
            result.Append(' ');
            AppendMaskedChar(result, source[index + 1]);
            return index + 2;
        }

        AppendMaskedChar(result, current);
        return index + 1;
    }

    private static string[] FindScannerReferentProbeViolations(string dispatch)
    {
        HashSet<string> allowed = new(AllowedScannerFilesystemOperations, StringComparer.Ordinal);
        var violations = new List<string>();
        violations.AddRange(FindScannerFilesystemOperations(dispatch)
            .Where(operation => !allowed.Contains(operation)));
        violations.AddRange(FindScannerFilesystemOperations(ExtractScannerLinkBranch(dispatch))
            .Select(operation => $"{operation} in link branch"));
        violations.AddRange(FindScannerUnsafeFilesystemArguments(dispatch));
        return violations
            .Distinct(StringComparer.Ordinal)
            .OrderBy(value => value, StringComparer.Ordinal)
            .ToArray();
    }

    private static string[] FindScannerFilesystemOperations(string dispatch)
    {
        var operations = new List<string>();
        foreach (Match match in ScannerFilesystemStatic.Matches(dispatch))
        {
            operations.Add($"{match.Groups["type"].Value}.{match.Groups["member"].Value}");
        }

        foreach (Match match in ScannerFilesystemConstructor.Matches(dispatch))
        {
            operations.Add(ReadScannerConstructorAccess(dispatch, match).Operation);
        }

        return operations
            .Distinct(StringComparer.Ordinal)
            .OrderBy(value => value, StringComparer.Ordinal)
            .ToArray();
    }

    private static string[] FindScannerUnsafeFilesystemArguments(string dispatch)
    {
        var violations = new List<string>();
        violations.AddRange(FindUnsafeStaticFilesystemArguments(dispatch));
        violations.AddRange(FindUnsafeConstructorFilesystemArguments(dispatch));
        return violations
            .Distinct(StringComparer.Ordinal)
            .OrderBy(value => value, StringComparer.Ordinal)
            .ToArray();
    }

    private static string[] FindUnsafeStaticFilesystemArguments(string dispatch)
    {
        var violations = new List<string>();
        foreach (Match match in ScannerFilesystemStatic.Matches(dispatch))
        {
            if (!match.Groups["call"].Success)
            {
                continue;
            }

            var open = match.Index + match.Length - 1;
            var (_, arguments) = ReadScannerCallArguments(dispatch, open);
            var operation = $"{match.Groups["type"].Value}.{match.Groups["member"].Value}";
            if (IsUnsafeStaticAccess(operation, arguments))
            {
                violations.Add($"{operation}({arguments})");
            }
        }

        return [.. violations];
    }

    private static bool IsUnsafeStaticAccess(string operation, string arguments) =>
        ReferencesReferent(arguments)
        || (operation == "File.ReadAllBytes" && arguments != "entry");

    private static string[] FindUnsafeConstructorFilesystemArguments(string dispatch)
    {
        var violations = new List<string>();
        foreach (Match match in ScannerFilesystemConstructor.Matches(dispatch))
        {
            var (type, _, arguments) = ReadScannerConstructorAccess(dispatch, match);
            if (IsUnsafeConstructorAccess(type, arguments))
            {
                violations.Add($"{type}({arguments})");
            }
        }

        return [.. violations];
    }

    private static bool IsUnsafeConstructorAccess(string type, string arguments) =>
        ReferencesReferent(arguments)
        || (type == "FileInfo" && arguments != "entry")
        || (type == "DirectoryInfo" && arguments != "path");

    private static (string Type, string Operation, string Arguments) ReadScannerConstructorAccess(
        string source,
        Match match)
    {
        var type = match.Groups["type"].Value;
        var open = match.Index + match.Length - 1;
        var (close, arguments) = ReadScannerCallArguments(source, open);
        var member = ScannerChainedMember.Match(source[(close + 1)..]);
        return member.Success
            ? (type, $"{type}.{member.Groups["member"].Value}", arguments)
            : (type, $"{type}.ctor", arguments);
    }

    private static (int CloseIndex, string Arguments) ReadScannerCallArguments(string source, int open)
    {
        var depth = 0;
        for (var index = open; index < source.Length; index++)
        {
            depth += source[index] switch
            {
                '(' => 1,
                ')' => -1,
                _ => 0,
            };
            if (depth == 0)
            {
                return (index, source[(open + 1)..index].Trim());
            }
        }

        throw new InvalidOperationException("scanner filesystem call was not terminated");
    }

    private static bool ReferencesReferent(string arguments) =>
        ScannerReferentIdentifier.IsMatch(arguments);

    private static bool ContainsLegacyBackendToken(string value) =>
        Array.Exists(LegacyBackendTokens, token => value.Contains(token, StringComparison.OrdinalIgnoreCase));

    private static string[]? ReadLegacyBackendLines(byte[] bytes)
    {
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2).Split('\n');
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2).Split('\n');
        }

        if (Array.IndexOf(bytes, (byte)0) >= 0)
        {
            return null;
        }

        return Encoding.UTF8.GetString(bytes).Split('\n');
    }

    internal static bool IsGeneratedLegacyBackendPath(string relativePath)
    {
        var segments = relativePath.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);
        return Array.Exists(segments, segment =>
            segment is ".fleet" or ".vscode" or "bin" or "obj" or "node_modules"
                or "artifacts" or "coverage" or "TestResults" or ".DS_Store");
    }

    private static HashSet<string> GetLegacyBackendCandidatePaths(
        string fullRoot,
        HashSet<string> trackedPaths,
        IProcessPort process)
    {
        var paths = new HashSet<string>(trackedPaths, StringComparer.Ordinal);
        foreach (var path in GetGitLegacyBackendPaths(
            fullRoot,
            process,
            ["ls-files", "-z", "--others", "--exclude-standard"],
            "git ls-files -z --others --exclude-standard"))
        {
            paths.Add(path);
        }

        return paths;
    }

    private static HashSet<string> GetTrackedLegacyBackendPaths(string fullRoot, IProcessPort process) =>
        GetGitLegacyBackendPaths(fullRoot, process, ["ls-files", "-z"], "git ls-files -z");

    private static HashSet<string> GetGitLegacyBackendPaths(
        string fullRoot,
        IProcessPort process,
        string[] arguments,
        string command)
    {
        ProcessResult result = process.Run(
            new ProcessRequest("git", arguments, fullRoot, ScrubGitEnvironment: true));
        if (!result.Succeeded)
        {
            var status = result.TimedOut ? "timed out" : $"exited with status {result.ExitCode}";
            var diagnostic = result.StdErr.Trim();
            if (diagnostic.Length == 0)
            {
                diagnostic = result.StdOut.Trim();
            }

            var message = diagnostic.Length == 0
                ? $"{command} failed in '{fullRoot}': {status}."
                : $"{command} failed in '{fullRoot}': {status}: {diagnostic}";
            throw new InvalidOperationException(message);
        }

        var paths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in Encoding.UTF8.GetString(result.StandardOutput).Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            paths.Add(NormalizeLegacyBackendPath(entry));
        }

        return paths;
    }

    private static string NormalizeLegacyBackendPath(string path) =>
        path.Replace(Path.DirectorySeparatorChar, '/').Replace(Path.AltDirectorySeparatorChar, '/');

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "OcFleet.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("repository root was not found");
    }
}
