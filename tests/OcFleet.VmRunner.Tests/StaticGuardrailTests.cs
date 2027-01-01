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

    // Test kind: state-based unit test over the repository legacy-backend scanner source ordering.
    [Fact]
    public void LegacyBackendScannerReadsStoredLinkTextBeforeAttributeLookup()
    {
        // Arrange
        var source = File.ReadAllText(Path.Combine(
            RepositoryRoot(),
            "tests",
            "OcFleet.VmRunner.Tests",
            nameof(StaticGuardrailTests) + ".cs"));

        // Act
        var violation = LegacyBackendLinkReadOrderViolation(source);

        // Assert
        Assert.Null(violation);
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
        var process = new FakeProcessPort();

        // Act
        var detected = FindLegacyBackendReferences(workspace.Root, process);

        // Assert
        Assert.Equal([bigEndianHit + ":2", littleEndianHit + ":2"], detected);
    }

    // Test kind: true external-boundary integration test over the scanner filesystem traversal boundary.
    [Fact]
    public void LegacyBackendScannerPrunesExcludedDirectoriesAndDirectorySymlinksBeforeDescending()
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

    internal static string[] FindLegacyBackendReferences(string root) =>
        FindLegacyBackendReferences(root, new SystemProcessPort());

    internal static string[] FindLegacyBackendReferences(string root, IProcessPort process)
    {
        var fullRoot = Path.GetFullPath(root);
        HashSet<string> trackedPaths = GetTrackedLegacyBackendPaths(fullRoot, process);
        HashSet<string> trackedDirectories = GetTrackedLegacyBackendDirectories(trackedPaths);
        var violations = new List<string>();
        VisitLegacyBackendDirectory(fullRoot, fullRoot, trackedPaths, trackedDirectories, violations);
        return violations.OrderBy(value => value, StringComparer.Ordinal).ToArray();
    }

    private static HashSet<string> GetTrackedLegacyBackendDirectories(HashSet<string> trackedPaths)
    {
        var directories = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in trackedPaths)
        {
            var separator = path.LastIndexOf('/');
            while (separator > 0)
            {
                directories.Add(path[..separator]);
                separator = path.LastIndexOf('/', separator - 1);
            }
        }

        return directories;
    }

    private static void VisitLegacyBackendDirectory(
        string fullRoot,
        string directory,
        HashSet<string> trackedPaths,
        HashSet<string> trackedDirectories,
        List<string> violations)
    {
        foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
        {
            var relative = Path.GetRelativePath(fullRoot, entry);
            if (IsIgnoredLegacyBackendPath(relative))
            {
                continue;
            }

            string? linkTarget = new FileInfo(entry).LinkTarget;
            if (linkTarget is not null)
            {
                ScanLegacyBackendLink(relative, linkTarget, trackedPaths, violations);
                continue;
            }

            FileAttributes attributes = File.GetAttributes(entry);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new InvalidOperationException($"could not read stored link text for '{relative}'");
            }

            if ((attributes & FileAttributes.Directory) != 0)
            {
                VisitLegacyBackendSubdirectory(fullRoot, entry, relative, trackedPaths, trackedDirectories, violations);
                continue;
            }

            ScanLegacyBackendFile(entry, relative, trackedPaths, violations);
        }
    }

    private static void ScanLegacyBackendLink(
        string relative,
        string linkTarget,
        HashSet<string> trackedPaths,
        List<string> violations)
    {
        var normalized = NormalizeLegacyBackendPath(relative);
        if (IsGeneratedLegacyBackendPath(relative) && !trackedPaths.Contains(normalized))
        {
            return;
        }

        if (ContainsLegacyBackendToken(relative))
        {
            violations.Add(relative);
        }

        var linkLines = linkTarget.Split('\n');
        for (var index = 0; index < linkLines.Length; index++)
        {
            if (ContainsLegacyBackendToken(linkLines[index]))
            {
                violations.Add($"{relative}:{index + 1}");
            }
        }
    }

    private static void VisitLegacyBackendSubdirectory(
        string fullRoot,
        string entry,
        string relative,
        HashSet<string> trackedPaths,
        HashSet<string> trackedDirectories,
        List<string> violations)
    {
        var normalized = NormalizeLegacyBackendPath(relative);
        if (IsGeneratedLegacyBackendPath(relative) && !trackedDirectories.Contains(normalized))
        {
            return;
        }

        VisitLegacyBackendDirectory(fullRoot, entry, trackedPaths, trackedDirectories, violations);
    }

    private static void ScanLegacyBackendFile(
        string entry,
        string relative,
        HashSet<string> trackedPaths,
        List<string> violations)
    {
        var normalized = NormalizeLegacyBackendPath(relative);
        if (IsGeneratedLegacyBackendPath(relative) && !trackedPaths.Contains(normalized))
        {
            return;
        }

        if (ContainsLegacyBackendToken(relative))
        {
            violations.Add(relative);
        }

        string[]? lines = ReadLegacyBackendLines(File.ReadAllBytes(entry));
        if (lines is null)
        {
            return;
        }

        for (var index = 0; index < lines.Length; index++)
        {
            if (ContainsLegacyBackendToken(lines[index]))
            {
                violations.Add($"{relative}:{index + 1}");
            }
        }
    }

    private static string? LegacyBackendLinkReadOrderViolation(string source)
    {
        const string visitHeader = "\n    private static void VisitLegacyBackendDirectory(";
        var visitStart = source.IndexOf(visitHeader, StringComparison.Ordinal);
        if (visitStart < 0)
        {
            return "VisitLegacyBackendDirectory was not found";
        }

        var visitEnd = source.IndexOf("\n    private static ", visitStart + visitHeader.Length, StringComparison.Ordinal);
        var visit = visitEnd < 0 ? source[visitStart..] : source[visitStart..visitEnd];
        var linkTargetIndex = visit.IndexOf(".LinkTarget", StringComparison.Ordinal);
        if (linkTargetIndex < 0)
        {
            return "VisitLegacyBackendDirectory does not read stored link text before classifying entries";
        }

        foreach (var token in new[] { "File.GetAttributes", "File.Exists", "Directory.Exists", "File.Open", "File.Read" })
        {
            var tokenIndex = visit.IndexOf(token, StringComparison.Ordinal);
            if (tokenIndex >= 0 && tokenIndex < linkTargetIndex)
            {
                return $"VisitLegacyBackendDirectory calls {token} before reading stored link text";
            }
        }

        return null;
    }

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

    internal static bool IsIgnoredLegacyBackendPath(string relativePath)
    {
        var segments = relativePath.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);
        return Array.Exists(segments, segment => segment == ".git");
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

    private static HashSet<string> GetTrackedLegacyBackendPaths(string fullRoot, IProcessPort process)
    {
        const string command = "git ls-files -z";
        ProcessResult result = process.Run(
            new ProcessRequest("git", ["ls-files", "-z"], fullRoot, ScrubGitEnvironment: true));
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
