using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace OcFleet.Tests;

/// <summary>
/// Enforce nullable reference types in every C# project (R-0017).
///
/// The repository enables nullable centrally in Directory.Build.props. These
/// guards read the real build files and source at test time so the setting
/// cannot silently regress:
/// - every project under src/ and tests/ inherits or restates
///   <c>&lt;Nullable&gt;enable&lt;/Nullable&gt;, never a weaker value;
/// - hand-written source never reintroduces the file-level disable directive;
/// - build files never hide nullable warnings through NoWarn or
///   WarningsNotAsErrors, and source never disables them through a pragma or
///   SuppressMessage.
///
/// EF Core compiled models under a <c>CompiledModels</c> directory remain the
/// only documented generated-code exception, and only while the file still
/// carries its auto-generated header; coverage already excludes that family.
/// The checks are textual and XML-based tripwires: they do not evaluate MSBuild
/// conditions or distinguish a directive from a string literal, so review
/// still owns those cases.
/// </summary>
public sealed class NullableConfigurationTests
{
    private static readonly Regex NullableDisableDirective = new(
        @"^\s*#nullable\s+disable", RegexOptions.Compiled);

    private static readonly Regex NullablePragmaSuppression = new(
        @"^\s*#pragma\s+warning\s+disable\b.*\b(?:CS)?8[6-8]\d\d\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex NullableSuppressMessage = new(
        @"\[\s*SuppressMessage\s*\([^)]*\b(?:CS)?8[6-8]\d\d\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex NullableWarningCode = new(
        @"\b(?:CS)?8[6-8]\d\d\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly string[] ExpectedNullableSetting = ["enable"];

    private static readonly string[] SourceDirectories = ["src", "tests"];

    [Fact]
    public void EveryProjectEnablesNullableReferenceTypes()
    {
        // Arrange
        var centralSettings = NullableSettings(
            XDocument.Load(Path.Combine(RepositoryRoot().FullName, "Directory.Build.props")));
        var projects = BuildFiles()
            .Where(path => path.EndsWith(".csproj", StringComparison.Ordinal))
            .Select(path => (Path: RelativePath(path), Settings: NullableSettings(XDocument.Load(path))))
            .ToArray();

        // Act
        var violations = projects
            .SelectMany(project => (project.Settings.Length == 0 ? centralSettings : project.Settings)
                .Where(setting => setting != "enable")
                .Select(setting => $"{project.Path}: Nullable={setting}"))
            .ToArray();

        // Assert
        Assert.Equal(ExpectedNullableSetting, centralSettings);
        Assert.NotEmpty(projects);
        Assert.Empty(violations);
    }

    [Fact]
    public void HandWrittenSourceDoesNotDisableNullable()
    {
        // Arrange
        var sourceFiles = SourceFiles().ToArray();

        // Act
        var violations = sourceFiles
            .Where(path => !IsGenerated(path))
            .SelectMany(path => MatchingLines(path, NullableDisableDirective))
            .ToArray();

        // Assert
        Assert.NotEmpty(sourceFiles);
        Assert.Empty(violations);
    }

    [Fact]
    public void NullableWarningsAreNotSuppressed()
    {
        // Arrange
        var buildFiles = BuildFiles().ToArray();
        var sourceFiles = SourceFiles().Where(path => !IsGenerated(path)).ToArray();

        // Act
        var buildViolations = buildFiles.SelectMany(SuppressedWarningCodes);
        var sourceViolations = sourceFiles
            .SelectMany(path => MatchingLines(path, NullablePragmaSuppression)
                .Concat(MatchingLines(path, NullableSuppressMessage)));
        var violations = buildViolations.Concat(sourceViolations).ToArray();

        // Assert
        Assert.NotEmpty(buildFiles);
        Assert.NotEmpty(sourceFiles);
        Assert.Empty(violations);
    }

    private static IEnumerable<string> SuppressedWarningCodes(string buildFile)
    {
        return XDocument.Load(buildFile)
            .Descendants()
            .Where(element => element.Name.LocalName is "NoWarn" or "WarningsNotAsErrors")
            .SelectMany(element => NullableWarningCode.Matches(element.Value)
                .Select(match =>
                    $"{RelativePath(buildFile)}: {element.Name.LocalName} suppresses {match.Value}"));
    }

    private static IEnumerable<string> MatchingLines(string sourceFile, Regex pattern)
    {
        return File.ReadLines(sourceFile)
            .Select((line, index) => (Line: line, Number: index + 1))
            .Where(entry => pattern.IsMatch(entry.Line))
            .Select(entry => $"{RelativePath(sourceFile)}:{entry.Number}");
    }

    private static string[] NullableSettings(XDocument document)
    {
        return document.Descendants()
            .Where(element => element.Name.LocalName == "Nullable")
            .Select(element => element.AncestorsAndSelf()
                .Any(node => node.Attribute("Condition") is not null)
                ? $"{element.Value.Trim()} (conditional)"
                : element.Value.Trim())
            .ToArray();
    }

    private static bool IsGenerated(string path)
    {
        var segments = RelativePath(path).Replace('\\', '/').Split('/');
        if (!segments.AsSpan(0, segments.Length - 1).Contains("CompiledModels", StringComparer.Ordinal))
        {
            return false;
        }

        return File.ReadLines(path)
            .Take(5)
            .Any(line => line.Contains("<auto-generated", StringComparison.Ordinal));
    }

    private static IEnumerable<string> BuildFiles()
    {
        var root = RepositoryRoot().FullName;
        var buildExtensions = new[] { ".csproj", ".props", ".targets" };
        var topLevel = Directory.EnumerateFiles(root, "Directory.*", SearchOption.TopDirectoryOnly);
        var projectFiles = SourceDirectories
            .SelectMany(directory => Directory.EnumerateFiles(
                Path.Combine(root, directory), "*", SearchOption.AllDirectories));

        return topLevel
            .Concat(projectFiles)
            .Where(path => buildExtensions.Any(
                extension => path.EndsWith(extension, StringComparison.Ordinal)))
            .Where(path => !IsBuildOutput(path));
    }

    private static IEnumerable<string> SourceFiles()
    {
        var root = RepositoryRoot().FullName;
        return SourceDirectories
            .SelectMany(directory => Directory.EnumerateFiles(
                Path.Combine(root, directory), "*.cs", SearchOption.AllDirectories))
            .Where(path => !IsBuildOutput(path));
    }

    private static bool IsBuildOutput(string path)
    {
        var segments = path.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        return segments.Contains("bin", StringComparer.Ordinal) || segments.Contains("obj", StringComparer.Ordinal);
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
