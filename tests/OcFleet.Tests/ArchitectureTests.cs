using System.Reflection;
using System.Xml.Linq;

namespace OcFleet.Tests;

/// <summary>
/// Enforceable architecture guardrails for the doctrine in docs/TESTING.md.
///
/// Enforced here:
/// - the production project graph only points downward: Core references no
///   other project, and every entry point references Core only;
/// - production projects and assemblies never reference the test project or a
///   test framework;
/// - hand-written production code has no static mutable state;
/// - boundary singletons are immutable, explicitly allowlisted, and new ones
///   fail the guard;
/// - hand-written production classes are sealed; abstract classes remain the
///   only intentional inheritance point;
/// - production source does not reach for a service locator;
/// - direct OS moves and exclusive file locks stay inside the filesystem and
///   archive adapters, never in command or query stores;
/// - Core does not construct the external effect adapters directly. Git is a
///   narrow port (<c>IGit</c>/<c>IGitProbe</c>) wired once by each composition
///   root; Core has no default <c>SystemGitProbe</c> construction.
///
/// Documented exceptions and limitations:
/// - Generated <c>OcFleet.Core.CompiledModels</c> types are excluded from the
///   static-state and sealing checks. They are EF Core generated code, matching
///   the generated-code exclusion already documented in docs/COVERAGE.md;
///   hand-written code has no exclusion. Coverage instrumentation types injected
///   by coverlet at test time are excluded for the same reason: they are a
///   measurement shim, not production code the team writes or reviews.
/// - <c>KanbanProviders.Create</c> constructs <c>GithubKanbanProvider</c> and
///   <c>GitlabKanbanProvider</c> in Core, and their public constructors wrap the
///   injected <c>IProcessRunner</c> in <c>SyncCli</c>. That static factory is
///   Core's current composition point for sync providers, and moving it to an
///   entry point requires a production refactor beyond this guard's scope. The
///   direct-construction scan pins the known occurrences instead of ignoring
///   the types, so the deferral is visible and any additional construction
///   fails.
/// - Inheritance-based reuse cannot be inferred from metadata alone, so the
///   guard enforces the observable half: no unsealed hand-written class. An
///   inheritance relationship that still needs to be extracted can be probed in
///   an abstract class without tripping this guard.
/// - The service-locator and direct-construction checks are textual source
///   scans. They skip bin/obj and pin the file set with a non-empty assertion,
///   but they cannot distinguish code from a comment or string literal, follow
///   aliases or target-typed <c>new()</c>, see factories or reflection, or read
///   generated source. They are fast tripwires, not a compiler; review still
///   owns those cases.
/// - Mutation through a <c>static readonly</c> reference (arrays, dictionaries,
///   and serializer options) is not distinguishable from an immutable value by
///   reflection. The guard blocks non-readonly static fields and settable static
///   properties; review still owns the "readonly but mutable" case. The current
///   instances are lookup tables and serializer options populated once during
///   type initialization.
/// </summary>
public sealed class ArchitectureTests
{
    private const string WallClockAdapterPath = "src/OcFleet.Core/SystemClock.cs";

    // KanbanProviders.Create is Core's documented composition point for sync
    // providers. The two providers hold effectful gh/glab ports, but moving
    // their construction to an entry point is a production refactor beyond
    // this guard's scope. Pinning the exact file:adapter counts keeps the
    // deferral explicit: any additional direct construction fails the test.
    private static readonly string[] DeferredAdapterConstructions =
    [
        "src/OcFleet.Core/FleetSyncProviders.cs:GithubKanbanProvider=1",
        "src/OcFleet.Core/FleetSyncProviders.cs:GitlabKanbanProvider=1",
        "src/OcFleet.Core/FleetSyncProviders.cs:SyncCli=2",
    ];

    private static readonly string[] FilesystemAdapterPaths =
    [
        "src/OcFleet.Core/FleetFileSystem.cs",
        "src/OcFleet.Core/FleetBackupArchive.cs",
        "src/OcFleet.Daemon/Program.cs",
        "src/OcFleet.Diagnostics/LogStorage/JsonlSegmentSink.cs",
        "src/OcFleet.Diagnostics/LogStorage/FileLogSegmentReader.cs",
        "src/OcFleet.Diagnostics/LogStorage/LogStoreLock.cs",
        "src/OcFleet.Diagnostics/LogStorage/LogRefHasher.cs",
        "src/OcFleet.VmRunner/Audit.cs",
        "src/OcFleet.VmRunner/RunLockFiles.cs",
        "src/OcFleet.VmRunner/VmCapture.cs",
    ];

    private static readonly string[] DirectFilesystemMutationTokens =
    [
        "File.Move(",
        "Directory.Move(",
        "FileShare.None",
        "new FileStream(",
    ];

    // The engine wires the diagnostics composition root; the VM runner shares the
    // receipt contract with Core and builds the guest probe as a sidecar without
    // referencing its assembly at runtime.
    private static readonly IReadOnlyDictionary<string, string[]> EntryPointReferences =
        new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["OcFleet.Cli"] = ["OcFleet.Core.csproj"],
            ["OcFleet.Daemon"] = ["OcFleet.Core.csproj"],
            ["OcFleet.Engine"] = ["OcFleet.Core.csproj", "OcFleet.Diagnostics.csproj"],
            ["OcFleet.VmRunner"] = ["OcFleet.Core.csproj", "OcFleet.VmRunner.ReapProbe.csproj"],
            ["OcFleet.VmRunner.ReapProbe"] = [],
        };

    [Fact]
    public void CoreProjectReferencesNoOtherProject()
    {
        // Arrange
        var projectPath = ProjectPath("OcFleet.Core");

        // Act
        var references = ProjectReferences(projectPath);

        // Assert
        Assert.Empty(references);
    }

    // Test kind: contract test for the repository's executable dependency boundaries.
    [Fact]
    public void EntryPointProjectsReferenceOnlyApprovedProjects()
    {
        // Arrange
        var entryPoints = DiscoverEntryPointProjects();

        // Act
        (string Project, string[] References)[] references = entryPoints
            .Select(project => (Project: project, References: ProjectReferences(ProjectPath(project))))
            .ToArray();

        // Assert
        Assert.Equal(
            EntryPointReferences.Keys.Order(StringComparer.Ordinal).ToArray(),
            entryPoints);
        Assert.All(references, entry =>
            Assert.Equal(EntryPointReferences[entry.Project], entry.References));
    }

    // Test kind: contract test for the host-to-guest build dependency.
    [Fact]
    public void VmRunnerBuildsGuestProbeWithoutReferencingItsAssembly()
    {
        // Arrange
        var projectPath = ProjectPath("OcFleet.VmRunner");

        // Act
        var references = XDocument.Load(projectPath).Descendants("ProjectReference").ToArray();

        // Assert
        var probe = Assert.Single(references, reference =>
            ((string?)reference.Attribute("Include"))!.EndsWith("ReapProbe.csproj", StringComparison.Ordinal));
        Assert.Equal("false", (string?)probe.Attribute("ReferenceOutputAssembly"));
    }

    // Test kind: state-based unit test. The negative probe proves the entry
    // point rule rejects a diagnostics reference from any project other than
    // the approved engine composition root.
    [Fact]
    public void EntryPointReferenceGuardrailRejectsAnUnapprovedReference()
    {
        // Act
        var violations = EntryPointReferenceViolations(
            "OcFleet.Cli",
            ["OcFleet.Core.csproj", "OcFleet.Diagnostics.csproj"]);

        // Assert
        Assert.Equal(
            ["OcFleet.Cli references OcFleet.Diagnostics.csproj"],
            violations);
    }

    // Test kind: contract test for production projects' dependencies.
    [Fact]
    public void ProductionProjectsDoNotReferenceTestsOrTestFrameworks()
    {
        // Arrange
        var productionProjects = new[]
        {
            "OcFleet.Core",
            "OcFleet.Cli",
            "OcFleet.Daemon",
            "OcFleet.Diagnostics",
            "OcFleet.Engine",
            "OcFleet.VmRunner",
            "OcFleet.VmRunner.ReapProbe",
        };
        const string forbiddenProject = "OcFleet.Tests.csproj";
        var forbiddenPackagePrefixes = new[] { "xunit", "coverlet", "Microsoft.NET.Test", "Microsoft.Testing" };

        // Act
        var violations = productionProjects
            .SelectMany(project =>
            {
                var document = XDocument.Load(ProjectPath(project));
                IEnumerable<string> projectViolations = ProjectReferences(ProjectPath(project))
                    .Where(reference => reference == forbiddenProject)
                    .Select(reference => $"{project} references {reference}");
                IEnumerable<string> packageViolations = document.Descendants("PackageReference")
                    .Select(element => (string?)element.Attribute("Include"))
                    .OfType<string>()
                    .Where(package => Array.Exists(forbiddenPackagePrefixes,
                        prefix => package.StartsWith(prefix, StringComparison.Ordinal)))
                    .Select(package => $"{project} references package {package}");
                return projectViolations.Concat(packageViolations);
            })
            .ToArray();

        // Assert
        Assert.Empty(violations);
    }

    [Fact]
    public void ProductionAssembliesDoNotReferenceTestAssemblies()
    {
        // Arrange
        var testAssemblyName = typeof(ArchitectureTests).Assembly.GetName().Name!;
        var forbiddenPrefixes = new[]
        {
            testAssemblyName,
            "xunit",
            "coverlet",
            "Microsoft.NET.Test",
            "Microsoft.Testing",
        };

        // Act
        var violations = ProductionCode.Assemblies
            .SelectMany(assembly => assembly.GetReferencedAssemblies()
                .Where(reference => reference.Name is not null &&
                    Array.Exists(forbiddenPrefixes, prefix =>
                        reference.Name.StartsWith(prefix, StringComparison.Ordinal)))
                .Select(reference => $"{assembly.GetName().Name} references {reference.Name}"))
            .ToArray();

        // Assert
        Assert.Empty(violations);
    }

    [Fact]
    public void ProductionCodeHasNoStaticMutableState()
    {
        // Arrange
        IEnumerable<string> staticFields = ProductionCode.Types()
            .SelectMany(type => type.GetFields(
                    BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                .Where(field => !field.IsLiteral && !field.IsInitOnly)
                .Select(field => $"{type.FullName}.{field.Name} is a mutable static field"));
        IEnumerable<string> staticProperties = ProductionCode.Types()
            .SelectMany(type => type.GetProperties(
                    BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                .Where(property => property.GetSetMethod(nonPublic: true) is not null)
                .Select(property => $"{type.FullName}.{property.Name} has a static setter"));

        // Act
        var violations = staticFields.Concat(staticProperties).ToArray();

        // Assert
        Assert.Empty(violations);
    }

    [Fact]
    public void BoundarySingletonsAreImmutableAndAllowlisted()
    {
        // Arrange
        var allowed = Array.Empty<string>();

        // Act
        var actual = ProductionCode.Types()
            .SelectMany(type => type.GetProperties(
                    BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                .Where(property => property.Name == "Instance" && property.GetSetMethod(nonPublic: true) is null)
                .Select(property => $"{type.FullName}.{property.Name}"))
            .Order(StringComparer.Ordinal)
            .ToArray();

        // Assert
        Assert.Equal(allowed.Order(StringComparer.Ordinal), actual);
    }

    // Test kind: state-based unit test. It reads Core source text
    // and asserts wall-clock access stays behind the injected clock port. The
    // adapter at the exact repository-relative path src/OcFleet.Core/SystemClock.cs
    // is the only place allowed to read the system clock; everything else
    // receives IClock. A second file named SystemClock.cs elsewhere under Core
    // is not exempt.
    [Fact]
    public void CoreReadsWallTimeOnlyThroughTheInjectedClock()
    {
        // Arrange
        var tokens = WallClockTokens();
        (string RelativePath, string[] Lines)[] sources = ProductionSourceFiles("OcFleet.Core")
            .Select(ReadWallClockSource)
            .ToArray();

        // Act
        var violations = WallClockViolations(sources, tokens);

        // Assert
        Assert.NotEmpty(sources);
        Assert.Contains(
            sources,
            source => string.Equals(source.RelativePath, WallClockAdapterPath, StringComparison.Ordinal));
        Assert.Empty(violations);
    }

    // Test kind: state-based unit test. Direct OS moves and
    // exclusive lock streams must stay inside the filesystem and archive
    // adapters; command and query code uses the injected ports instead.
    [Fact]
    public void ProductionMovesAndExclusiveLocksStayBehindFilesystemAdapters()
    {
        // Arrange
        (string RelativePath, string[] Lines)[] sources = ProductionSourceFiles()
            .Select(path => (RelativePath: NormalizeRelativePath(RelativePath(path)), Lines: File.ReadLines(path).ToArray()))
            .ToArray();

        // Act
        var violations = DirectFilesystemMutationViolations(sources);

        // Assert
        Assert.NotEmpty(sources);
        Assert.Contains(sources, source => string.Equals(
            source.RelativePath,
            "src/OcFleet.Core/FleetFileSystem.cs",
            StringComparison.Ordinal));
        Assert.Empty(violations);
    }

    // Test kind: state-based unit test proving the guard rejects
    // direct moves and exclusive locks outside the allowlisted adapters.
    [Fact]
    public void DirectFilesystemMoveAndLockGuardRejectsCallsOutsideAdapters()
    {
        // Arrange
        (string RelativePath, string[] Lines)[] sources =
        [
            (
                "src/OcFleet.Core/FleetBackups.cs",
                new[]
                {
                    "File.Move(source, destination, overwrite: true);",
                    "Directory.Move(source, destination);",
                    "var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);",
                }),
            (
                "src/OcFleet.Core/FleetFileSystem.cs",
                new[] { "File.Move(source, destination, overwrite: true);" }),
        ];

        // Act
        var violations = DirectFilesystemMutationViolations(sources);

        // Assert
        Assert.Equal(
            [
                "src/OcFleet.Core/FleetBackups.cs:1",
                "src/OcFleet.Core/FleetBackups.cs:2",
                "src/OcFleet.Core/FleetBackups.cs:3",
            ],
            violations);
    }

    private static string[] DirectFilesystemMutationViolations(
        IEnumerable<(string RelativePath, string[] Lines)> sources)
    {
        return sources
            .Select(source => (RelativePath: NormalizeRelativePath(source.RelativePath), source.Lines))
            .Where(source => !FilesystemAdapterPaths.Contains(source.RelativePath, StringComparer.Ordinal))
            .SelectMany(source => source.Lines
                .Select((line, index) => (Line: line, Number: index + 1))
                .Where(entry => Array.Exists(DirectFilesystemMutationTokens,
                    token => entry.Line.Contains(token, StringComparison.Ordinal)))
                .Select(entry => $"{source.RelativePath}:{entry.Number}"))
            .ToArray();
    }

    // Test kind: state-based unit test of the guard's path pin. A
    // second file named SystemClock.cs under Core must not inherit the adapter
    // exemption, or a wall-clock read could hide behind a same-named file.
    [Fact]
    public void WallClockGuardDoesNotExemptASecondSystemClockFile()
    {
        // Arrange
        (string RelativePath, string[] Lines)[] sources = new[]
        {
            (RelativePath: WallClockAdapterPath, Lines: new[] { "var now = DateTimeOffset.UtcNow;" }),
            (RelativePath: "src/OcFleet.Core/Sync/SystemClock.cs", Lines: new[] { "var now = DateTimeOffset.UtcNow;" }),
        };

        // Act
        var violations = WallClockViolations(sources, WallClockTokens());

        // Assert
        Assert.Equal(["src/OcFleet.Core/Sync/SystemClock.cs:1"], violations);
    }

    [Fact]
    public void HandWrittenProductionClassesAreSealed()
    {
        // Arrange
        IEnumerable<Type> unsealed = ProductionCode.Types()
            .Where(type => type.IsClass && !type.IsAbstract && !type.IsSealed);

        // Act
        var violations = unsealed.Select(type => type.FullName ?? type.Name).ToArray();

        // Assert
        Assert.Empty(violations);
    }

    [Fact]
    public void ProductionSourceDoesNotReachForAServiceLocator()
    {
        // Arrange
        var tokens = new[] { ".GetService(", ".GetRequiredService(", "BuildServiceProvider(", "ServiceLocator" };
        var sourceFiles = ProductionSourceFiles().ToArray();

        // Act
        var violations = sourceFiles
            .SelectMany(path => File.ReadLines(path)
                .Select((line, index) => (Line: line, Number: index + 1))
                .Where(entry => Array.Exists(tokens, token => entry.Line.Contains(token, StringComparison.Ordinal)))
                .Select(entry => $"{RelativePath(path)}:{entry.Number}"))
            .ToArray();

        // Assert
        Assert.NotEmpty(sourceFiles);
        Assert.Empty(violations);
    }

    // Test kind: state-based unit test. It reads production
    // source text as an input and asserts the pinned construction counts; no
    // collaborator or external boundary is involved.
    [Fact]
    public void CoreDoesNotConstructExternalEffectAdaptersDirectly()
    {
        // Arrange
        var adapters = new[]
        {
            "GithubKanbanProvider",
            "GitlabKanbanProvider",
            "SyncCli",
            "SystemDeliveryProcess",
            "SystemGitProbe",
        };
        var sourceFiles = ProductionSourceFiles("OcFleet.Core").ToArray();

        // Act
        // Count occurrences per file rather than per matching line, so two
        // constructions of the same adapter on one line still count as two.
        var actual = sourceFiles
            .SelectMany(path => adapters
                .Select(adapter => (
                    Construction: $"{RelativePath(path).Replace(Path.DirectorySeparatorChar, '/')}:{adapter}",
                    Count: File.ReadLines(path).Sum(line => CountOccurrences(line, $"new {adapter}("))))
                .Where(entry => entry.Count > 0)
                .Select(entry => $"{entry.Construction}={entry.Count}"))
            .Order(StringComparer.Ordinal)
            .ToArray();

        // Assert
        Assert.NotEmpty(sourceFiles);
        Assert.Equal(DeferredAdapterConstructions.Order(StringComparer.Ordinal), actual);
    }

    /// <summary>
    /// Enumerates every executable project under <c>src/</c>. The guardrail
    /// must fail when an executable is added without an approved reference
    /// entry, so the discovered set, not the allowlist, drives the check.
    /// </summary>
    private static string[] DiscoverEntryPointProjects()
    {
        var sourceRoot = Path.Combine(RepositoryRoot().FullName, "src");
        return Directory.EnumerateFiles(sourceRoot, "*.csproj", SearchOption.AllDirectories)
            .Where(path => XDocument.Load(path)
                .Descendants("OutputType")
                .Any(element => string.Equals(
                    (string?)element,
                    "Exe",
                    StringComparison.OrdinalIgnoreCase)))
            .Select(path => Path.GetFileNameWithoutExtension(path)!)
            .Order(StringComparer.Ordinal)
            .ToArray();
    }

    private static string ProjectPath(string project)
    {
        DirectoryInfo root = RepositoryRoot();
        return Path.Combine(root.FullName, "src", project, $"{project}.csproj");
    }

    private static string[] ProjectReferences(string projectPath)
    {
        return XDocument.Load(projectPath)
            .Descendants("ProjectReference")
            .Select(element => (string?)element.Attribute("Include"))
            .OfType<string>()
            .Select(include => Path.GetFileName(include.Replace('\\', '/')))
            .ToArray();
    }

    private static string[] EntryPointReferenceViolations(
        string project,
        string[] references)
    {
        var approved = EntryPointReferences[project];
        return references
            .Where(reference => !approved.Contains(reference, StringComparer.Ordinal))
            .Select(reference => $"{project} references {reference}")
            .ToArray();
    }

    private static IEnumerable<string> ProductionSourceFiles(string project = "src")
    {
        DirectoryInfo root = RepositoryRoot();
        var directory = project == "src"
            ? Path.Combine(root.FullName, "src")
            : Path.Combine(root.FullName, "src", project);
        return Directory.EnumerateFiles(directory, "*.cs", SearchOption.AllDirectories)
            .Where(path => !IsBuildOutput(path));
    }

    private static bool IsBuildOutput(string path)
    {
        var segments = path.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        return segments.Contains("bin", StringComparer.Ordinal) || segments.Contains("obj", StringComparer.Ordinal);
    }

    private static int CountOccurrences(string line, string token)
    {
        return line.Split(token, StringSplitOptions.None).Length - 1;
    }

    private static string[] WallClockTokens() =>
    [
        "FleetTime.UtcNow",
        "FleetTime.MinutesFromNow",
        "DateTimeOffset.UtcNow",
        "DateTimeOffset.Now",
        "DateTime.UtcNow",
        "DateTime.Now",
        "TimeProvider.System",
    ];

    private static (string RelativePath, string[] Lines) ReadWallClockSource(string path) =>
        (NormalizeRelativePath(RelativePath(path)), File.ReadLines(path).ToArray());

    private static string[] WallClockViolations(
        IEnumerable<(string RelativePath, string[] Lines)> sources,
        string[] tokens)
    {
        return sources
            .Where(source => !string.Equals(
                NormalizeRelativePath(source.RelativePath),
                WallClockAdapterPath,
                StringComparison.Ordinal))
            .SelectMany(source => source.Lines
                .Select((line, index) => (Line: line, Number: index + 1))
                .Where(entry => Array.Exists(tokens, token => entry.Line.Contains(token, StringComparison.Ordinal)))
                .Select(entry => $"{NormalizeRelativePath(source.RelativePath)}:{entry.Number}"))
            .ToArray();
    }

    private static string NormalizeRelativePath(string path)
    {
        return path.Replace(Path.DirectorySeparatorChar, '/');
    }

    private static string RelativePath(string path)
    {
        return Path.GetRelativePath(RepositoryRoot().FullName, path);
    }

    private static DirectoryInfo RepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory);
             directory is not null;
             directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "OcFleet.slnx")))
            {
                return directory;
            }
        }

        throw new InvalidOperationException(
            $"Could not find OcFleet.slnx above {AppContext.BaseDirectory}.");
    }
}
