using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace OcFleet.Tests;

/// <summary>
/// Enforce nullable reference types in every C# project (R-0017).
///
/// The repository enables nullable centrally in Directory.Build.props. These
/// guards read the real build files, source, and .editorconfig at test time so
/// the setting cannot silently regress:
/// - every build file that can affect a project - the root and nested
///   Directory.Build.props/targets, project files, and recursively imported
///   props/targets - inherits or restates <c>&lt;Nullable&gt;enable&lt;/Nullable&gt;,
///   never a weaker value;
/// - hand-written source never reintroduces the file-level disable directive,
///   including the valid form with whitespace between <c>#</c> and the
///   directive;
/// - build files never hide nullable warnings through NoWarn or
///   WarningsNotAsErrors, source never disables them through a pragma (with or
///   without a warning-code list) or any SuppressMessage attribute form, and
///   .editorconfig never lowers a nullable diagnostic to none or silent.
///
/// MSBuild property names are matched case-insensitively because MSBuild is
/// case-insensitive. Project roots come from OcFleet.slnx, so a new project is
/// covered as soon as it joins the solution.
///
/// EF Core compiled models under a <c>CompiledModels</c> directory remain the
/// only documented generated-code exception, and only while the file still
/// carries its auto-generated header; coverage already excludes that family.
/// The checks are textual and XML-based tripwires: they do not evaluate MSBuild
/// conditions, expand property functions, or distinguish a directive from a
/// string literal, so review still owns those cases.
/// </summary>
/// <remarks>
/// R-0003 boundary kind: contract test. The real-repository facts assert the
/// semantic contract the build depends on - nullable is enabled for every
/// project and nullable diagnostics cannot be suppressed - by reading the
/// repository's own build files, source, and .editorconfig. The detector
/// theories and the synthetic build-file fixture are state-based unit
/// microtests of those rules. The filesystem reads are the fixture source, not
/// a mocked third-party boundary, and no unowned types are mocked.
/// </remarks>
public sealed class NullableConfigurationTests
{
    private static readonly Regex NullableDisableDirective = new(
        @"^\s*#\s*nullable\s+disable\b", RegexOptions.Compiled);

    private static readonly Regex NullablePragmaSuppression = new(
        @"^\s*#\s*pragma\s+warning\s+disable\b.*\b(?:CS)?8[6-8]\d\d\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex BarePragmaSuppression = new(
        @"^\s*#\s*pragma\s+warning\s+disable\s*(?://.*)?$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex NullableSuppressMessage = new(
        @"\[\s*(?:assembly\s*:\s*)?(?:global\s*::\s*)?(?:System\s*\.\s*Diagnostics\s*\.\s*CodeAnalysis\s*\.\s*)?SuppressMessage(?:Attribute)?\s*\([^)]*\b(?:CS)?8[6-8]\d\d\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex NullableWarningCode = new(
        @"\b(?:CS)?8[6-8]\d\d\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex EditorConfigNullableSeverity = new(
        @"^\s*dotnet_diagnostic\.(?:CS)?8[6-8]\d\d\.severity\s*=\s*(?:none|silent)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly string[] ExpectedNullableSetting = ["enable"];

    private static readonly string[] BuildFileExtensions = [".csproj", ".props", ".targets"];

    private static readonly string[] SuppressiblePropertyNames = ["NoWarn", "WarningsNotAsErrors"];

    [Fact]
    public void EveryBuildFileEnablesNullableReferenceTypes()
    {
        // Arrange
        var root = RepositoryRoot().FullName;
        var buildFiles = BuildFiles(root);
        var projectFiles = buildFiles
            .Where(path => path.EndsWith(".csproj", StringComparison.Ordinal))
            .ToArray();
        var centralSettings = NullableSettings(
            XDocument.Load(Path.Combine(root, "Directory.Build.props")));

        // Act
        var violations = NullableSettingViolations(root);

        // Assert
        Assert.Equal(ExpectedNullableSetting, centralSettings);
        Assert.NotEmpty(projectFiles);
        Assert.Empty(violations);
    }

    [Fact]
    public void HandWrittenSourceDoesNotDisableNullable()
    {
        // Arrange
        var root = RepositoryRoot().FullName;
        var sourceFiles = HandWrittenSourceFiles(root);

        // Act
        var violations = sourceFiles
            .SelectMany(path => MatchingLines(root, path, NullableDisableDirective))
            .ToArray();

        // Assert
        Assert.NotEmpty(sourceFiles);
        Assert.Empty(violations);
    }

    [Fact]
    public void NullableWarningsAreNotSuppressed()
    {
        // Arrange
        var root = RepositoryRoot().FullName;
        var buildFiles = BuildFiles(root);
        var sourceFiles = HandWrittenSourceFiles(root);
        var editorConfigFiles = EditorConfigFiles(root);

        // Act
        var violations = buildFiles
            .SelectMany(path => SuppressedWarningCodes(
                XDocument.Load(path), RelativePath(root, path)))
            .Concat(sourceFiles.SelectMany(path => MatchingLines(
                    root, path, NullablePragmaSuppression)
                .Concat(MatchingLines(root, path, BarePragmaSuppression))
                .Concat(MatchingLines(root, path, NullableSuppressMessage))))
            .Concat(editorConfigFiles.SelectMany(path => EditorConfigSeveritySuppressions(root, path)))
            .ToArray();

        // Assert
        Assert.NotEmpty(buildFiles);
        Assert.NotEmpty(sourceFiles);
        Assert.NotEmpty(editorConfigFiles);
        Assert.Empty(violations);
    }

    [Fact]
    public void NestedAndImportedBuildFilesAreScanned()
    {
        // Arrange
        using var fixture = new BuildFileFixture();
        fixture.Write("OcFleet.slnx", """
            <Solution>
              <Project Path="src/App/App.csproj" />
            </Solution>
            """);
        fixture.Write("Directory.Build.props", """
            <Project>
              <PropertyGroup>
                <Nullable>enable</Nullable>
              </PropertyGroup>
            </Project>
            """);
        fixture.Write("src/Directory.Build.props", """
            <Project>
              <PropertyGroup>
                <Nullable>disable</Nullable>
              </PropertyGroup>
            </Project>
            """);
        fixture.Write("build/shared.props", """
            <Project>
              <PropertyGroup>
                <Nullable>annotations</Nullable>
              </PropertyGroup>
            </Project>
            """);
        fixture.Write("src/App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <Import Project="../../build/shared.props" />
            </Project>
            """);

        // Act
        var violations = NullableSettingViolations(fixture.Root);

        // Assert
        Assert.Contains(violations, violation =>
            violation.StartsWith("src/Directory.Build.props:", StringComparison.Ordinal));
        Assert.Contains(violations, violation =>
            violation.StartsWith("build/shared.props:", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("#nullable disable")]
    [InlineData("# nullable disable")]
    [InlineData("#\tnullable disable")]
    [InlineData("  # nullable disable // evasion")]
    public void NullableDisableDirectiveIsDetected(string line)
    {
        // Arrange
        var sourceLine = line;

        // Act
        var detected = DisablesNullable(sourceLine);

        // Assert
        Assert.True(detected);
    }

    [Theory]
    [InlineData("#nullable enable")]
    [InlineData("// #nullable disable")]
    [InlineData("var text = \"#nullable disable\";")]
    public void NullableDisableDirectiveAllowsOtherLines(string line)
    {
        // Arrange
        var sourceLine = line;

        // Act
        var detected = DisablesNullable(sourceLine);

        // Assert
        Assert.False(detected);
    }

    [Theory]
    [InlineData("#pragma warning disable CS8600")]
    [InlineData("# pragma warning disable CS8600")]
    [InlineData("#pragma warning disable 8600, 8602")]
    [InlineData("#pragma warning disable")]
    [InlineData("# pragma warning disable // bare")]
    public void PragmaWarningSuppressionIsDetected(string line)
    {
        // Arrange
        var sourceLine = line;

        // Act
        var detected = SuppressesNullableWarning(sourceLine);

        // Assert
        Assert.True(detected);
    }

    [Theory]
    [InlineData("SuppressMessage(\"Nullable\", \"CS8600\", Justification = \"test\")")]
    [InlineData("assembly: SuppressMessage(\"Nullable\", \"CS8600\", Justification = \"test\")")]
    [InlineData("System.Diagnostics.CodeAnalysis.SuppressMessage(\"Nullable\", \"CS8600\", Justification = \"test\")")]
    [InlineData("assembly: System.Diagnostics.CodeAnalysis.SuppressMessage(\"Nullable\", \"CS8600\", Justification = \"test\")")]
    public void SuppressMessageAttributeIsDetected(string attributeBody)
    {
        // Arrange
        var sourceLine = $"[{attributeBody}]";

        // Act
        var detected = SuppressesNullableWarning(sourceLine);

        // Assert
        Assert.True(detected);
    }

    [Theory]
    [InlineData("#pragma warning disable CS0168")]
    [InlineData("#pragma warning restore CS8600")]
    public void PragmaWarningSuppressionAllowsOtherDirectives(string line)
    {
        // Arrange
        var sourceLine = line;

        // Act
        var detected = SuppressesNullableWarning(sourceLine);

        // Assert
        Assert.False(detected);
    }

    [Fact]
    public void SuppressMessageAttributeAllowsNonNullableDiagnostics()
    {
        // Arrange
        var sourceLine = "[SuppressMessage(\"Design\", \"CS0168\", Justification = \"test\")]";

        // Act
        var detected = SuppressesNullableWarning(sourceLine);

        // Assert
        Assert.False(detected);
    }

    [Theory]
    [InlineData("<Project><PropertyGroup><Nullable>enable</Nullable></PropertyGroup></Project>")]
    [InlineData("<Project><PropertyGroup><nullable>enable</nullable></PropertyGroup></Project>")]
    [InlineData("<Project><PropertyGroup><NULLABLE>enable</NULLABLE></PropertyGroup></Project>")]
    public void NullableSettingNamesAreMatchedCaseInsensitively(string xml)
    {
        // Arrange
        var document = XDocument.Parse(xml);

        // Act
        var settings = NullableSettings(document);

        // Assert
        Assert.Equal(ExpectedNullableSetting, settings);
    }

    [Theory]
    [InlineData("<NoWarn>8600</NoWarn>")]
    [InlineData("<nowarn>CS8600</nowarn>")]
    [InlineData("<NOWARN>8602</NOWARN>")]
    [InlineData("<WarningsNotAsErrors>8600</WarningsNotAsErrors>")]
    [InlineData("<warningsnotaserrors>CS8602</warningsnotaserrors>")]
    public void SuppressionPropertyNamesAreMatchedCaseInsensitively(string property)
    {
        // Arrange
        var document = XDocument.Parse(
            $"<Project><PropertyGroup>{property}</PropertyGroup></Project>");

        // Act
        var violations = SuppressedWarningCodes(document, "fixture").ToArray();

        // Assert
        Assert.Single(violations);
    }

    [Theory]
    [InlineData("dotnet_diagnostic.CS8600.severity = none")]
    [InlineData("dotnet_diagnostic.CS8602.severity=silent")]
    [InlineData("DOTNET_DIAGNOSTIC.cs8600.SEVERITY = NONE")]
    public void EditorConfigNullableSeveritySuppressionIsDetected(string line)
    {
        // Arrange
        var editorConfigLine = line;

        // Act
        var detected = SuppressesNullableSeverity(editorConfigLine);

        // Assert
        Assert.True(detected);
    }

    [Theory]
    [InlineData("dotnet_diagnostic.CS8600.severity = warning")]
    [InlineData("dotnet_diagnostic.CS0168.severity = none")]
    [InlineData("dotnet_diagnostic.CA2000.severity = none")]
    public void EditorConfigOtherSeveritiesAreAllowed(string line)
    {
        // Arrange
        var editorConfigLine = line;

        // Act
        var detected = SuppressesNullableSeverity(editorConfigLine);

        // Assert
        Assert.False(detected);
    }

    private static bool DisablesNullable(string line)
    {
        return NullableDisableDirective.IsMatch(line);
    }

    private static bool SuppressesNullableWarning(string line)
    {
        return NullablePragmaSuppression.IsMatch(line)
            || BarePragmaSuppression.IsMatch(line)
            || NullableSuppressMessage.IsMatch(line);
    }

    private static bool SuppressesNullableSeverity(string line)
    {
        return EditorConfigNullableSeverity.IsMatch(line);
    }

    private static string[] NullableSettingViolations(string root)
    {
        return BuildFiles(root)
            .SelectMany(path => NullableSettings(XDocument.Load(path))
                .Where(setting => setting != "enable")
                .Select(setting => $"{RelativePath(root, path)}: Nullable={setting}"))
            .ToArray();
    }

    private static IEnumerable<string> SuppressedWarningCodes(XDocument document, string label)
    {
        return document.Descendants()
            .Where(element => SuppressiblePropertyNames.Any(name =>
                element.Name.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase)))
            .SelectMany(element => NullableWarningCode.Matches(element.Value)
                .Select(match => $"{label}: {element.Name.LocalName} suppresses {match.Value}"));
    }

    private static IEnumerable<string> EditorConfigSeveritySuppressions(
        string root, string editorConfigFile)
    {
        return File.ReadLines(editorConfigFile)
            .Select((line, index) => (Line: line, Number: index + 1))
            .Where(entry => SuppressesNullableSeverity(entry.Line))
            .Select(entry => $"{RelativePath(root, editorConfigFile)}:{entry.Number}");
    }

    private static IEnumerable<string> MatchingLines(string root, string sourceFile, Regex pattern)
    {
        return File.ReadLines(sourceFile)
            .Select((line, index) => (Line: line, Number: index + 1))
            .Where(entry => pattern.IsMatch(entry.Line))
            .Select(entry => $"{RelativePath(root, sourceFile)}:{entry.Number}");
    }

    private static string[] NullableSettings(XDocument document)
    {
        return document.Descendants()
            .Where(element => element.Name.LocalName.Equals(
                "Nullable", StringComparison.OrdinalIgnoreCase))
            .Select(element => element.AncestorsAndSelf()
                .Any(node => node.Attribute("Condition") is not null)
                ? $"{element.Value.Trim()} (conditional)"
                : element.Value.Trim())
            .ToArray();
    }

    private static string[] BuildFiles(string root)
    {
        var projectDirectories = ProjectDirectories(root);
        var scanDirectories = projectDirectories
            .SelectMany(directory => AncestorDirectories(root, directory))
            .Where(directory => !string.Equals(directory, root, StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal);
        var rootBuildFiles = Directory.EnumerateFiles(root, "Directory.*", SearchOption.TopDirectoryOnly)
            .Concat(Directory.EnumerateFiles(root, "*.props", SearchOption.TopDirectoryOnly))
            .Concat(Directory.EnumerateFiles(root, "*.targets", SearchOption.TopDirectoryOnly));
        var discovered = rootBuildFiles
            .Concat(scanDirectories.SelectMany(directory =>
                Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)))
            .Where(IsBuildFile)
            .Where(path => !IsBuildOutput(path))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        return discovered
            .Concat(ImportedBuildFiles(discovered))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
    }

    private static string[] ImportedBuildFiles(IEnumerable<string> buildFiles)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Queue<string>(buildFiles);
        var imported = new List<string>();
        while (pending.Count > 0)
        {
            var path = pending.Dequeue();
            if (!visited.Add(path))
            {
                continue;
            }

            foreach (var import in ImportedPaths(path))
            {
                if (visited.Add(import))
                {
                    imported.Add(import);
                    pending.Enqueue(import);
                }
            }
        }

        return imported.ToArray();
    }

    private static IEnumerable<string> ImportedPaths(string buildFile)
    {
        var directory = Path.GetDirectoryName(buildFile)!;
        return XDocument.Load(buildFile)
            .Descendants()
            .Where(element => element.Name.LocalName.Equals(
                "Import", StringComparison.OrdinalIgnoreCase))
            .Select(element => element.Attribute("Project")?.Value)
            .Where(value => !string.IsNullOrWhiteSpace(value)
                && !value.Contains("$(", StringComparison.Ordinal))
            .Select(value => Path.GetFullPath(Path.Combine(directory, value!)))
            .Where(File.Exists);
    }

    private static string[] ProjectDirectories(string root)
    {
        return XDocument.Load(Path.Combine(root, "OcFleet.slnx"))
            .Descendants()
            .Where(element => element.Name.LocalName.Equals(
                "Project", StringComparison.OrdinalIgnoreCase))
            .Select(element => element.Attribute("Path")?.Value)
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => Path.GetDirectoryName(Path.Combine(root, path!))!)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }

    private static IEnumerable<string> AncestorDirectories(string root, string directory)
    {
        for (var current = new DirectoryInfo(directory);
             current is not null;
             current = current.Parent)
        {
            yield return current.FullName;
            if (string.Equals(current.FullName, root, StringComparison.Ordinal))
            {
                yield break;
            }
        }
    }

    private static string[] HandWrittenSourceFiles(string root)
    {
        return SourceFiles(root)
            .Where(path => !IsGenerated(root, path))
            .ToArray();
    }

    private static string[] SourceFiles(string root)
    {
        return ProjectDirectories(root)
            .SelectMany(directory => Directory.EnumerateFiles(
                directory, "*.cs", SearchOption.AllDirectories))
            .Where(path => !IsBuildOutput(path))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
    }

    private static string[] EditorConfigFiles(string root)
    {
        var projectDirectories = ProjectDirectories(root);
        var rootEditorConfigs = Directory.EnumerateFiles(
            root, ".editorconfig", SearchOption.TopDirectoryOnly);
        var nestedEditorConfigs = projectDirectories
            .SelectMany(directory => AncestorDirectories(root, directory))
            .Where(directory => !string.Equals(directory, root, StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .SelectMany(directory => Directory.EnumerateFiles(
                directory, ".editorconfig", SearchOption.AllDirectories));

        return rootEditorConfigs
            .Concat(nestedEditorConfigs)
            .Where(path => !IsBuildOutput(path))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
    }

    private static bool IsBuildFile(string path)
    {
        return BuildFileExtensions.Any(extension =>
            path.EndsWith(extension, StringComparison.Ordinal));
    }

    private static bool IsGenerated(string root, string path)
    {
        var segments = RelativePath(root, path).Replace('\\', '/').Split('/');
        if (!segments.AsSpan(0, segments.Length - 1).Contains("CompiledModels", StringComparer.Ordinal))
        {
            return false;
        }

        return File.ReadLines(path)
            .Take(5)
            .Any(line => line.Contains("<auto-generated", StringComparison.Ordinal));
    }

    private static bool IsBuildOutput(string path)
    {
        var segments = path.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        return segments.Contains("bin", StringComparer.Ordinal) || segments.Contains("obj", StringComparer.Ordinal);
    }

    private static string RelativePath(string root, string path)
    {
        return Path.GetRelativePath(root, path);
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

    private sealed class BuildFileFixture : IDisposable
    {
        public BuildFileFixture()
        {
            Root = Path.Combine(
                Path.GetTempPath(), $"oc-fleet-nullable-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Root);
        }

        public string Root { get; }

        public void Write(string relativePath, string contents)
        {
            var path = Path.Combine(Root, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, contents);
        }

        public void Dispose()
        {
            if (Directory.Exists(Root))
            {
                Directory.Delete(Root, recursive: true);
            }
        }
    }
}
