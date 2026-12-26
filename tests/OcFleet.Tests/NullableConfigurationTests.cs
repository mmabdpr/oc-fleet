using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace OcFleet.Tests;

/// <summary>
/// Enforce nullable reference types in every C# project.
///
/// The repository enables nullable centrally in Directory.Build.props. These
/// guards read the real build files, source, and .editorconfig at test time so
/// the setting cannot silently regress:
/// - every build file that can affect a project - the root and nested
///   Directory.Build.props/targets, root-level project files, project files,
///   and recursively imported props/targets - inherits or restates
///   <c>&lt;Nullable&gt;enable&lt;/Nullable&gt;</c>, never a weaker value; an
///   import that uses an MSBuild property function is reported as unverifiable
///   instead of being skipped;
/// - hand-written source never reintroduces the file-level disable directive,
///   including the valid form with whitespace between <c>#</c> and the
///   directive;
/// - build files never hide nullable warnings through NoWarn or
///   WarningsNotAsErrors, source never disables them through a pragma (with,
///   without, or after a block comment, and with or without a warning-code
///   list) or any SuppressMessage attribute form (including one spread across
///   lines), and .editorconfig never lowers a nullable diagnostic below
///   warning - none, silent, or suggestion.
///
/// MSBuild property names are matched case-insensitively because MSBuild is
/// case-insensitive. Project roots come from OcFleet.slnx, including a project
/// at the repository root, so a new project is covered as soon as it joins the
/// solution. Violation labels are normalized to forward slashes so fixture
/// assertions compare the same text on every platform.
///
/// EF Core compiled models under a <c>CompiledModels</c> directory remain the
/// only documented generated-code exception, and only while the file still
/// carries its auto-generated header; coverage already excludes that family.
/// The checks are textual and XML-based tripwires: they do not evaluate MSBuild
/// conditions, expand property functions, or distinguish a directive from a
/// string literal, so review still owns those cases.
/// </summary>
/// <remarks>
/// Test kinds: the real-repository facts are contract tests. They assert the
/// semantic contract the build depends on - nullable is enabled for every
/// project and nullable diagnostics cannot be suppressed - by reading the
/// repository's own build files, source, and .editorconfig. The detector
/// theories and the synthetic build/source-tree fixtures are state-based unit
/// microtests of those rules. The filesystem reads are the fixture source, not
/// a mocked third-party boundary, and no unowned types are mocked.
/// </remarks>
public sealed partial class NullableConfigurationTests
{
    [GeneratedRegex(@"^\s*#\s*nullable\s+disable\b", RegexOptions.Compiled)]
    private static partial Regex NullableDisableDirective();

    private const string NullablePragmaSuppressionPattern =
        @"^\s*#\s*pragma\s+warning\s+disable\b.*\b(?:CS)?8[6-8]\d\d\b";

    private const string BarePragmaSuppressionPattern =
        @"^\s*#\s*pragma\s+warning\s+disable\s*(?:(?://|/\*).*)?$";

    // Applied to whole-file text, not one line at a time, so an attribute
    // whose arguments span several lines is still detected. A negated
    // character class already matches newlines.
    private const string NullableSuppressMessagePattern =
        @"\[\s*(?:assembly\s*:\s*)?(?:global\s*::\s*)?(?:System\s*\.\s*Diagnostics\s*\.\s*CodeAnalysis\s*\.\s*)?SuppressMessage(?:Attribute)?\s*\([^)]*\b(?:CS)?8[6-8]\d\d\b";

    // Every severity below warning weakens the nullable diagnostic: none and
    // silent hide it, and suggestion demotes it below the warning baseline.
    private const string EditorConfigNullableSeverityPattern =
        @"^\s*dotnet_diagnostic\.(?:CS)?8[6-8]\d\d\.severity\s*=\s*(?:none|silent|suggestion)\b";

    // Case-insensitive .NET regex casing depends on the culture captured when
    // the expression is constructed: the Turkic I family folds differently from
    // other cultures. Select one generated variant once at static initialization,
    // matching the original regexes that captured the current culture.
    //
    // The source generator deduplicates identical patterns and options across
    // cultures and would reuse the first casing table. ExplicitCapture is
    // behavior-neutral for these patterns because every group is non-capturing,
    // and it keeps the Turkic variant distinct so its casing table is generated.
    [GeneratedRegex(NullablePragmaSuppressionPattern, RegexOptions.Compiled | RegexOptions.IgnoreCase, "en-US")]
    private static partial Regex NullablePragmaSuppressionEnUsRegex();

    [GeneratedRegex(NullablePragmaSuppressionPattern, RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture, "tr-TR")]
    private static partial Regex NullablePragmaSuppressionTurkicRegex();

    [GeneratedRegex(NullablePragmaSuppressionPattern, RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NullablePragmaSuppressionInvariantRegex();

    private static readonly Regex NullablePragmaSuppression = SelectIgnoreCaseRegex(
        CultureInfo.CurrentCulture.Name,
        NullablePragmaSuppressionInvariantRegex(),
        NullablePragmaSuppressionEnUsRegex(),
        NullablePragmaSuppressionTurkicRegex());

    [GeneratedRegex(BarePragmaSuppressionPattern, RegexOptions.Compiled | RegexOptions.IgnoreCase, "en-US")]
    private static partial Regex BarePragmaSuppressionEnUsRegex();

    [GeneratedRegex(BarePragmaSuppressionPattern, RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture, "tr-TR")]
    private static partial Regex BarePragmaSuppressionTurkicRegex();

    [GeneratedRegex(BarePragmaSuppressionPattern, RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BarePragmaSuppressionInvariantRegex();

    private static readonly Regex BarePragmaSuppression = SelectIgnoreCaseRegex(
        CultureInfo.CurrentCulture.Name,
        BarePragmaSuppressionInvariantRegex(),
        BarePragmaSuppressionEnUsRegex(),
        BarePragmaSuppressionTurkicRegex());

    [GeneratedRegex(NullableSuppressMessagePattern, RegexOptions.Compiled | RegexOptions.IgnoreCase, "en-US")]
    private static partial Regex NullableSuppressMessageEnUsRegex();

    [GeneratedRegex(NullableSuppressMessagePattern, RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture, "tr-TR")]
    private static partial Regex NullableSuppressMessageTurkicRegex();

    [GeneratedRegex(NullableSuppressMessagePattern, RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NullableSuppressMessageInvariantRegex();

    private static readonly Regex NullableSuppressMessage = SelectIgnoreCaseRegex(
        CultureInfo.CurrentCulture.Name,
        NullableSuppressMessageInvariantRegex(),
        NullableSuppressMessageEnUsRegex(),
        NullableSuppressMessageTurkicRegex());

    // Warning codes contain only ASCII letters outside the Turkic I family, so
    // invariant ignore-case matching is equivalent for every runtime culture.
    [GeneratedRegex(@"\b(?:CS)?8[6-8]\d\d\b", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NullableWarningCodeRegex();

    private static readonly Regex NullableWarningCode = NullableWarningCodeRegex();

    [GeneratedRegex(EditorConfigNullableSeverityPattern, RegexOptions.Compiled | RegexOptions.IgnoreCase, "en-US")]
    private static partial Regex EditorConfigNullableSeverityEnUsRegex();

    [GeneratedRegex(EditorConfigNullableSeverityPattern, RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture, "tr-TR")]
    private static partial Regex EditorConfigNullableSeverityTurkicRegex();

    [GeneratedRegex(EditorConfigNullableSeverityPattern, RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EditorConfigNullableSeverityInvariantRegex();

    private static readonly Regex EditorConfigNullableSeverity = SelectIgnoreCaseRegex(
        CultureInfo.CurrentCulture.Name,
        EditorConfigNullableSeverityInvariantRegex(),
        EditorConfigNullableSeverityEnUsRegex(),
        EditorConfigNullableSeverityTurkicRegex());

    private static Regex SelectIgnoreCaseRegex(
        string cultureName, Regex invariant, Regex nonTurkic, Regex turkic)
    {
        if (cultureName.Length == 0)
        {
            return invariant;
        }

        return cultureName.Equals("tr", StringComparison.OrdinalIgnoreCase)
            || cultureName.Equals("az", StringComparison.OrdinalIgnoreCase)
            || cultureName.StartsWith("tr-", StringComparison.OrdinalIgnoreCase)
            || cultureName.StartsWith("az-", StringComparison.OrdinalIgnoreCase)
            ? turkic
            : nonTurkic;
    }

    // The guard scans this file too, so suppression text is assembled from a
    // constant and never appears as a literal attribute in the test source.
    private const string SuppressMessageAttributeName = "SuppressMessage";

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
        var violations = SourceDisableViolations(root);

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
        var violations = SuppressionViolations(root);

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

    [Fact]
    public void NestedTargetsAndRecursiveImportsAreScanned()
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
        fixture.Write("src/App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <Import Project="../../build/level1.targets" />
            </Project>
            """);
        fixture.Write("src/App/App.targets", """
            <Project>
              <PropertyGroup>
                <Nullable>disable</Nullable>
              </PropertyGroup>
            </Project>
            """);
        fixture.Write("build/level1.targets", """
            <Project>
              <Import Project="level2.targets" />
            </Project>
            """);
        fixture.Write("build/level2.targets", """
            <Project>
              <PropertyGroup>
                <Nullable>disable</Nullable>
              </PropertyGroup>
            </Project>
            """);

        // Act
        var violations = NullableSettingViolations(fixture.Root);

        // Assert
        Assert.Contains("src/App/App.targets: Nullable=disable", violations);
        Assert.Contains("build/level2.targets: Nullable=disable", violations);
    }

    [Fact]
    public void MultipleSolutionProjectsAreScanned()
    {
        // Arrange
        using var fixture = new BuildFileFixture();
        fixture.Write("OcFleet.slnx", """
            <Solution>
              <Project Path="src/App/App.csproj" />
              <Project Path="tests/App.Tests/App.Tests.csproj" />
            </Solution>
            """);
        fixture.Write("Directory.Build.props", """
            <Project>
              <PropertyGroup>
                <Nullable>enable</Nullable>
              </PropertyGroup>
            </Project>
            """);
        fixture.Write("src/App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk" />
            """);
        fixture.Write("tests/App.Tests/App.Tests.csproj", """
            <Project Sdk="Microsoft.NET.Sdk" />
            """);
        fixture.Write("tests/Directory.Build.props", """
            <Project>
              <PropertyGroup>
                <Nullable>disable</Nullable>
              </PropertyGroup>
            </Project>
            """);

        // Act
        var violations = NullableSettingViolations(fixture.Root);

        // Assert
        Assert.Contains("tests/Directory.Build.props: Nullable=disable", violations);
    }

    [Fact]
    public void RootLevelSolutionProjectIsScanned()
    {
        // Arrange
        using var fixture = new BuildFileFixture();
        fixture.Write("OcFleet.slnx", """
            <Solution>
              <Project Path="Root.csproj" />
            </Solution>
            """);
        fixture.Write("Directory.Build.props", """
            <Project>
              <PropertyGroup>
                <Nullable>enable</Nullable>
              </PropertyGroup>
            </Project>
            """);
        fixture.Write("Root.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <Nullable>disable</Nullable>
              </PropertyGroup>
            </Project>
            """);

        // Act
        var violations = NullableSettingViolations(fixture.Root);

        // Assert
        Assert.Contains("Root.csproj: Nullable=disable", violations);
    }

    [Theory]
    [InlineData("$(SharedBuildDirectory)/nullable.props")]
    [InlineData("$(MSBuildThisFileDirectory)nullable.props")]
    public void ImportsWithMsBuildPropertyFunctionsAreReported(string importProject)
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
        fixture.Write("src/App/App.csproj", $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <Import Project="{importProject}" />
            </Project>
            """);

        // Act
        var violations = NullableSettingViolations(fixture.Root);

        // Assert
        Assert.Contains(violations, violation =>
            violation.StartsWith("src/App/App.csproj:", StringComparison.Ordinal)
            && violation.Contains("$(", StringComparison.Ordinal));
    }

    [Fact]
    public void NestedEditorConfigDiscoveryIsScanned()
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
        fixture.Write("src/App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk" />
            """);
        fixture.Write("src/.editorconfig", """
            [*.cs]
            dotnet_diagnostic.CS8600.severity = suggestion
            """);
        fixture.Write("src/App/.editorconfig", """
            [*.cs]
            dotnet_diagnostic.CS8602.severity = none
            """);

        // Act
        var violations = SuppressionViolations(fixture.Root);

        // Assert
        Assert.Contains(violations, violation =>
            violation.StartsWith("src/.editorconfig:", StringComparison.Ordinal));
        Assert.Contains(violations, violation =>
            violation.StartsWith("src/App/.editorconfig:", StringComparison.Ordinal));
    }

    [Fact]
    public void SyntheticSourceTreePinsTheFullSuppressionScan()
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
        fixture.Write("src/App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <NoWarn>8600</NoWarn>
              </PropertyGroup>
            </Project>
            """);
        fixture.Write("src/App/Program.cs", "#pragma warning disable CS8600");
        fixture.Write("src/App/Bare.cs", "#pragma warning disable /* bare */");
        fixture.Write("src/.editorconfig", """
            [*.cs]
            dotnet_diagnostic.CS8602.severity = suggestion
            """);

        // Act
        var violations = SuppressionViolations(fixture.Root);

        // Assert
        Assert.Contains(violations, violation =>
            violation.StartsWith("src/App/App.csproj:", StringComparison.Ordinal));
        Assert.Contains(violations, violation =>
            violation.StartsWith("src/App/Program.cs:", StringComparison.Ordinal));
        Assert.Contains(violations, violation =>
            violation.StartsWith("src/App/Bare.cs:", StringComparison.Ordinal));
        Assert.Contains(violations, violation =>
            violation.StartsWith("src/.editorconfig:", StringComparison.Ordinal));
    }

    [Fact]
    public void SyntheticSourceTreePinsTheDisableDirectiveScan()
    {
        // Arrange
        using var fixture = new BuildFileFixture();
        fixture.Write("OcFleet.slnx", """
            <Solution>
              <Project Path="src/App/App.csproj" />
            </Solution>
            """);
        fixture.Write("src/App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk" />
            """);
        fixture.Write("src/App/Program.cs", "#nullable disable");

        // Act
        var violations = SourceDisableViolations(fixture.Root);

        // Assert
        Assert.Equal(["src/App/Program.cs:1"], violations);
    }

    [Fact]
    public void MultiLineSuppressMessageInSourceFileIsReported()
    {
        // Arrange
        using var fixture = new BuildFileFixture();
        fixture.Write("OcFleet.slnx", """
            <Solution>
              <Project Path="src/App/App.csproj" />
            </Solution>
            """);
        fixture.Write("src/App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk" />
            """);
        fixture.Write("src/App/Program.cs", $$"""
            using System.Diagnostics.CodeAnalysis;

            [{{SuppressMessageAttributeName}}(
                "Nullable",
                "CS8600",
                Justification = "test")]
            internal static class Program
            {
            }
            """);

        // Act
        var violations = SuppressionViolations(fixture.Root);

        // Assert
        Assert.Equal(["src/App/Program.cs:3"], violations);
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
    [InlineData("#pragma warning disable /* bare */")]
    [InlineData("#pragma warning disable /* bare")]
    public void PragmaWarningSuppressionIsDetected(string line)
    {
        // Arrange
        var sourceLine = line;

        // Act
        var detected = SuppressesNullablePragma(sourceLine);

        // Assert
        Assert.True(detected);
    }

    [Fact]
    public void MultiLineSuppressMessageAttributeIsDetected()
    {
        // Arrange
        var attribute = $$"""
            [{{SuppressMessageAttributeName}}(
                "Nullable",
                "CS8600",
                Justification = "test")]
            """;

        // Act
        var detected = ContainsNullableSuppressMessage(attribute);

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
        var detected = ContainsNullableSuppressMessage(sourceLine);

        // Assert
        Assert.True(detected);
    }

    [Theory]
    [InlineData("#pragma warning disable CS0168")]
    [InlineData("#pragma warning restore CS8600")]
    [InlineData("#pragma warning disable CS0168 /* comment */")]
    public void PragmaWarningSuppressionAllowsOtherDirectives(string line)
    {
        // Arrange
        var sourceLine = line;

        // Act
        var detected = SuppressesNullablePragma(sourceLine);

        // Assert
        Assert.False(detected);
    }

    [Fact]
    public void SuppressMessageAttributeAllowsNonNullableDiagnostics()
    {
        // Arrange
        const string sourceLine = "[SuppressMessage(\"Design\", \"CS0168\", Justification = \"test\")]";

        // Act
        var detected = ContainsNullableSuppressMessage(sourceLine);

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
    [InlineData("dotnet_diagnostic.CS8600.severity = suggestion")]
    [InlineData("DOTNET_DIAGNOSTIC.cs8600.SEVERITY = NONE")]
    [InlineData("dotnet_diagnostic.cs8618.severity = SUGGESTION")]
    public void EditorConfigNullableSeveritySuppressionIsDetected(string line)
    {
        // Arrange
        var editorConfigLine = line;
        const string uppercaseProbe = "DOTNET_DIAGNOSTIC.cs8600.SEVERITY = NONE";

        // Act
        var detected = SuppressesNullableSeverity(editorConfigLine);
        var nonTurkicDetected = SelectIgnoreCaseRegex(
            "en-US",
            EditorConfigNullableSeverityInvariantRegex(),
            EditorConfigNullableSeverityEnUsRegex(),
            EditorConfigNullableSeverityTurkicRegex()).IsMatch(uppercaseProbe);
        var turkicDetected = SelectIgnoreCaseRegex(
            "tr-TR",
            EditorConfigNullableSeverityInvariantRegex(),
            EditorConfigNullableSeverityEnUsRegex(),
            EditorConfigNullableSeverityTurkicRegex()).IsMatch(uppercaseProbe);

        // Assert
        Assert.True(detected);
        Assert.True(nonTurkicDetected);
        Assert.False(turkicDetected);
    }

    [Theory]
    [InlineData("dotnet_diagnostic.CS8600.severity = warning")]
    [InlineData("dotnet_diagnostic.CS8600.severity = error")]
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

    [Theory]
    [InlineData(@"src\App\App.csproj", "src/App/App.csproj")]
    [InlineData("src/App/App.csproj", "src/App/App.csproj")]
    [InlineData(@"tests\OcFleet.Tests\NullableConfigurationTests.cs", "tests/OcFleet.Tests/NullableConfigurationTests.cs")]
    public void PathSeparatorsAreNormalizedForAssertions(string path, string expected)
    {
        // Arrange
        var value = path;

        // Act
        var normalized = NormalizeSeparators(value);

        // Assert
        Assert.Equal(expected, normalized);
    }

    [Theory]
    [InlineData(@"src\App\App.cs", "src/App/App.cs")]
    [InlineData("src/App/App.cs", "src/App/App.cs")]
    public void RelativePathNormalizesSeparatorsForViolationLabels(string suffix, string expected)
    {
        // Arrange
        using var fixture = new BuildFileFixture();
        var path = Path.Combine(fixture.Root, suffix);

        // Act
        var relativePath = RelativePath(fixture.Root, path);

        // Assert
        Assert.Equal(expected, relativePath);
    }

    [Theory]
    [InlineData(@"src\App\bin\Release\App.props", true)]
    [InlineData("src/App/obj/Debug/App.props", true)]
    [InlineData(@"src\App\App.props", false)]
    public void BuildOutputPathsAreExcludedOnBothSeparatorStyles(string path, bool expected)
    {
        // Arrange
        var candidate = path;

        // Act
        var excluded = IsBuildOutput(candidate);

        // Assert
        Assert.Equal(expected, excluded);
    }

    private static bool DisablesNullable(string line)
    {
        return NullableDisableDirective().IsMatch(line);
    }

    private static bool SuppressesNullablePragma(string line)
    {
        return NullablePragmaSuppression.IsMatch(line)
            || BarePragmaSuppression.IsMatch(line);
    }

    private static bool ContainsNullableSuppressMessage(string text)
    {
        return NullableSuppressMessage.IsMatch(text);
    }

    private static bool SuppressesNullableSeverity(string line)
    {
        return EditorConfigNullableSeverity.IsMatch(line);
    }

    private static string[] SourceDisableViolations(string root)
    {
        return HandWrittenSourceFiles(root)
            .SelectMany(path => MatchingLines(root, path, NullableDisableDirective()))
            .ToArray();
    }

    private static string[] SuppressionViolations(string root)
    {
        var buildFiles = BuildFiles(root);
        var sourceFiles = HandWrittenSourceFiles(root);
        var editorConfigFiles = EditorConfigFiles(root);
        return buildFiles
            .SelectMany(path => SuppressedWarningCodes(
                XDocument.Load(path), RelativePath(root, path)))
            .Concat(sourceFiles.SelectMany(path => SourceSuppressionViolations(root, path)))
            .Concat(editorConfigFiles.SelectMany(path => EditorConfigSeveritySuppressions(root, path)))
            .ToArray();
    }

    private static string[] NullableSettingViolations(string root)
    {
        var buildFiles = BuildFiles(root);
        return buildFiles
            .SelectMany(path => NullableSettings(XDocument.Load(path))
                .Where(setting => setting != "enable")
                .Select(setting => $"{RelativePath(root, path)}: Nullable={setting}"))
            .Concat(buildFiles.SelectMany(path => UnresolvedImportViolations(root, path)))
            .ToArray();
    }

    private static IEnumerable<string> SourceSuppressionViolations(string root, string sourceFile)
    {
        var text = File.ReadAllText(sourceFile);
        return MatchingLines(root, sourceFile, NullablePragmaSuppression)
            .Concat(MatchingLines(root, sourceFile, BarePragmaSuppression))
            .Concat(SuppressMessageLines(root, sourceFile, text));
    }

    private static IEnumerable<string> SuppressMessageLines(
        string root, string sourceFile, string text)
    {
        return NullableSuppressMessage.Matches(text)
            .Select(match => $"{RelativePath(root, sourceFile)}:{LineNumberAt(text, match.Index)}");
    }

    private static int LineNumberAt(string text, int index)
    {
        var line = 1;
        for (var offset = 0; offset < index; offset++)
        {
            if (text[offset] == '\n')
            {
                line++;
            }
        }

        return line;
    }

    private static IEnumerable<string> SuppressedWarningCodes(XDocument document, string label)
    {
        return document.Descendants()
            .Where(element => Array.Exists(SuppressiblePropertyNames, name =>
                element.Name.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase)))
            .SelectMany(element => NullableWarningCode.Matches(element.Value)
                .Select(match => $"{label}: {element.Name.LocalName} suppresses {match.Value}"));
    }

    private static IEnumerable<string> UnresolvedImportViolations(string root, string buildFile)
    {
        return ImportElements(buildFile)
            .Select(element => element.Attribute("Project")?.Value)
            .Where(value => !string.IsNullOrWhiteSpace(value)
                && value.Contains("$(", StringComparison.Ordinal))
            .Select(value => $"{RelativePath(root, buildFile)}: Import Project=\"{value}\" "
                + "uses an MSBuild property function the guard cannot resolve");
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
        IEnumerable<string> scanDirectories = projectDirectories
            .SelectMany(directory => AncestorDirectories(root, directory))
            .Where(directory => !string.Equals(directory, root, StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal);
        IEnumerable<string> rootBuildFiles = Directory.EnumerateFiles(root, "Directory.*", SearchOption.TopDirectoryOnly)
            .Concat(Directory.EnumerateFiles(root, "*.props", SearchOption.TopDirectoryOnly))
            .Concat(Directory.EnumerateFiles(root, "*.targets", SearchOption.TopDirectoryOnly))
            .Concat(Directory.EnumerateFiles(root, "*.csproj", SearchOption.TopDirectoryOnly));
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
        var scheduled = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Queue<string>();
        foreach (var buildFile in buildFiles)
        {
            if (scheduled.Add(buildFile))
            {
                pending.Enqueue(buildFile);
            }
        }

        var imported = new List<string>();
        while (pending.Count > 0)
        {
            foreach (var import in ImportedPaths(pending.Dequeue()))
            {
                if (scheduled.Add(import))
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
        return ImportElements(buildFile)
            .Select(element => element.Attribute("Project")?.Value)
            .Where(value => !string.IsNullOrWhiteSpace(value)
                && !value.Contains("$(", StringComparison.Ordinal))
            .Select(value => Path.GetFullPath(Path.Combine(directory, value!)))
            .Where(File.Exists);
    }

    private static IEnumerable<XElement> ImportElements(string buildFile)
    {
        return XDocument.Load(buildFile)
            .Descendants()
            .Where(element => element.Name.LocalName.Equals(
                "Import", StringComparison.OrdinalIgnoreCase));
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
        IEnumerable<string> rootEditorConfigs = Directory.EnumerateFiles(
            root, ".editorconfig", SearchOption.TopDirectoryOnly);
        IEnumerable<string> nestedEditorConfigs = projectDirectories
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
        return Array.Exists(BuildFileExtensions, extension =>
            path.EndsWith(extension, StringComparison.Ordinal));
    }

    private static bool IsGenerated(string root, string path)
    {
        var segments = RelativePath(root, path).Split('/');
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
        var segments = path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        return segments.Contains("bin", StringComparer.Ordinal) || segments.Contains("obj", StringComparer.Ordinal);
    }

    private static string RelativePath(string root, string path)
    {
        return NormalizeSeparators(Path.GetRelativePath(root, path));
    }

    private static string NormalizeSeparators(string path)
    {
        return path.Replace('\\', '/');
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
