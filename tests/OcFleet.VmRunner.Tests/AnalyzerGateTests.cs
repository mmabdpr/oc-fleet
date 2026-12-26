using System.Diagnostics;
using System.Xml.Linq;

namespace OcFleet.VmRunner.Tests;

public sealed class AnalyzerGateTests
{
    private const int BuildTimeoutMilliseconds = 180_000;

    private static readonly Dictionary<string, string> ExpectedRuleSeverities = new(StringComparer.Ordinal)
    {
        ["CA1502"] = "error",
        ["S134"] = "error",
        ["CA2011"] = "error",
        ["CA5394"] = "error",
        ["CA1822"] = "error",
        ["CA2000"] = "error",
        ["CA1051"] = "error",
        ["CA2208"] = "error",
        ["CA1508"] = "error",
        ["IDE0161"] = "error",
        ["CA2013"] = "warning",
        ["CA5350"] = "warning",
        ["CA1827"] = "warning",
        ["CA2016"] = "warning",
        ["CA2200"] = "warning",
        ["S1144"] = "warning",
        ["RCS1075"] = "warning",
    };

    private static readonly Dictionary<string, string> ExpectedAnalyzerPackages = new(StringComparer.Ordinal)
    {
        ["Roslynator.Analyzers"] = "5.0.1",
        ["SonarAnalyzer.CSharp"] = "9.32.0.97167",
    };

    private static readonly Dictionary<string, string> ExpectedBuildSettings = new(StringComparer.OrdinalIgnoreCase)
    {
        ["AnalysisLevel"] = "latest",
        ["AnalysisMode"] = "Recommended",
        ["EnableNETAnalyzers"] = "true",
        ["EnforceCodeStyleInBuild"] = "true",
        ["TreatWarningsAsErrors"] = "true",
    };

    private static readonly string[] PackageVersionFiles =
    [
        "Directory.Packages.props",
        "docs/examples/boundary-skeleton/csharp/Directory.Packages.props",
        "docs/examples/cqrs-skeleton/csharp/Directory.Packages.props",
    ];

    private static readonly string[] ProfileFiles =
    [
        "Directory.Build.props",
        "docs/examples/boundary-skeleton/csharp/Directory.Build.props",
        "docs/examples/cqrs-skeleton/csharp/Directory.Build.props",
    ];

    private static readonly string[] ExamplePropsFiles =
    [
        "docs/examples/boundary-skeleton/csharp/Directory.Build.props",
        "docs/examples/cqrs-skeleton/csharp/Directory.Build.props",
    ];

    private static readonly string[] SuppressionPrefixes =
    [
        "#pragma warning disable",
        "[SuppressMessage",
        "[assembly: SuppressMessage",
        "[System.Diagnostics.CodeAnalysis.SuppressMessage",
        "[assembly: System.Diagnostics.CodeAnalysis.SuppressMessage",
        "[ExcludeFromCodeCoverage",
        "[assembly: ExcludeFromCodeCoverage",
    ];

    private static readonly string[] ExcludedDirectories =
    [
        ".git",
        ".fleet",
        "artifacts",
        "bin",
        "dist",
        "node_modules",
        "obj",
    ];

    private static readonly string[] SourceRoots = ["src", "tests", "apps", "docs/examples"];

    [Fact]
    public void CleanControlBuildsWithoutWarnings()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var artifactsDirectory = workspace.PathFor("artifacts");

        // Act
        var result = Build(artifactsDirectory, analyzerCase: null);

        // Assert
        Assert.Equal(0, result.ExitCode);
        Assert.DoesNotContain(": warning ", result.Output, StringComparison.Ordinal);
        Assert.DoesNotContain(": error ", result.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("AD0001", result.Output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("CA1502")]
    [InlineData("S134")]
    [InlineData("CA2013")]
    [InlineData("CA5350")]
    [InlineData("CA1827")]
    [InlineData("CA2016")]
    [InlineData("CA1051")]
    [InlineData("CA2200")]
    [InlineData("S1144")]
    [InlineData("IDE0161")]
    [InlineData("RCS1075")]
    public void SeededViolationFailsTheBuildWithItsRuleId(string ruleId)
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var artifactsDirectory = workspace.PathFor("artifacts");

        // Act
        var result = Build(artifactsDirectory, analyzerCase: ruleId);

        // Assert
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains($": error {ruleId}:", result.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("AD0001", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void AnalyzerPackagesAreCentrallyPinnedWithPrivateAssets()
    {
        // Arrange
        var root = RepositoryRoot();

        // Act
        var violations = AnalyzerPackageViolations(root);

        // Assert
        Assert.Empty(violations);
    }

    [Fact]
    public void ComplexityAndNestingThresholdsMatchDocumentedLimits()
    {
        // Arrange
        var root = RepositoryRoot();

        // Act
        var thresholds = ReadThresholds(root);

        // Assert
        Assert.Equal("CA1502: 10", thresholds.Complexity);
        Assert.Equal("3", thresholds.NestingDepth);
    }

    [Fact]
    public void DocumentedRuleSeveritiesAreConfiguredInEditorConfig()
    {
        // Arrange
        var root = RepositoryRoot();

        // Act
        var violations = RuleSeverityViolations(root);

        // Assert
        Assert.Empty(violations);
    }

    [Fact]
    public void EditorConfigFilesDoNotLowerAnalyzerSeverities()
    {
        // Arrange
        var root = RepositoryRoot();

        // Act
        var violations = LoweredSeverityViolations(root);

        // Assert
        Assert.Empty(violations);
    }

    [Fact]
    public void FileScopedNamespaceStyleIsConfiguredAsError()
    {
        // Arrange
        var root = RepositoryRoot();

        // Act
        var value = ReadEditorConfigSetting(root, "csharp_style_namespace_declarations");

        // Assert
        Assert.Equal("file_scoped:error", value);
    }

    [Fact]
    public void BuildFilesDoNotSuppressWarnings()
    {
        // Arrange
        var root = RepositoryRoot();

        // Act
        var violations = SuppressionPropertyViolations(root);

        // Assert
        Assert.Empty(violations);
    }

    [Fact]
    public void BuildFilesDoNotLowerAnalyzerProfile()
    {
        // Arrange
        var root = RepositoryRoot();

        // Act
        var violations = AnalyzerProfileViolations(root);

        // Assert
        Assert.Empty(violations);
    }

    [Fact]
    public void ExampleProjectsImportSharedAnalyzerProfile()
    {
        // Arrange
        var root = RepositoryRoot();

        // Act
        var violations = ExampleImportViolations(root);

        // Assert
        Assert.Empty(violations);
    }

    [Fact]
    public void ExampleProjectsReferenceAnalyzersWhenStandalone()
    {
        // Arrange
        var root = RepositoryRoot();

        // Act
        var violations = StandaloneAnalyzerReferenceViolations(root);

        // Assert
        Assert.Empty(violations);
    }

    [Fact]
    public void HandWrittenSourcesDoNotSuppressAnalyzersOrCoverage()
    {
        // Arrange
        var root = RepositoryRoot();

        // Act
        var violations = SourceSuppressionViolations(root);

        // Assert
        Assert.Empty(violations);
    }

    private static string[] AnalyzerPackageViolations(string root)
    {
        var analyzerProps = XDocument.Load(Path.Combine(root, "Directory.Analyzers.props"));
        var references = analyzerProps.Descendants()
            .Where(element => element.Name.LocalName == "PackageReference")
            .ToArray();
        var additionalFiles = analyzerProps.Descendants()
            .Where(element => element.Name.LocalName == "AdditionalFiles")
            .Select(element => element.Attribute("Include")?.Value ?? string.Empty)
            .ToArray();
        var violations = ExpectedAnalyzerPackages
            .SelectMany(package => PackageReferenceViolations(references, package))
            .ToList();
        violations.AddRange(AdditionalFileViolations(additionalFiles));
        foreach (var propsPath in PackageVersionFiles)
        {
            var document = XDocument.Load(Path.Combine(root, propsPath));
            violations.AddRange(PackageVersionViolations(document, propsPath));
        }

        return [.. violations];
    }

    private static IEnumerable<string> PackageReferenceViolations(
        XElement[] references, KeyValuePair<string, string> package)
    {
        var reference = references.SingleOrDefault(element =>
            string.Equals(element.Attribute("Include")?.Value, package.Key, StringComparison.Ordinal));
        if (reference is null)
        {
            yield return $"Directory.Analyzers.props: missing PackageReference {package.Key}";
            yield break;
        }

        var privateAssets = reference.Attribute("PrivateAssets")?.Value;
        if (!string.Equals(privateAssets, "all", StringComparison.Ordinal))
        {
            yield return $"Directory.Analyzers.props: {package.Key} PrivateAssets={privateAssets ?? "<missing>"}";
        }
    }

    private static IEnumerable<string> AdditionalFileViolations(string[] includes)
    {
        foreach (var fileName in new[] { "CodeMetricsConfig.txt", "SonarLint.xml" })
        {
            if (!Array.Exists(includes, include => include.EndsWith(fileName, StringComparison.Ordinal)))
            {
                yield return $"Directory.Analyzers.props: missing AdditionalFiles {fileName}";
            }
        }
    }

    private static IEnumerable<string> PackageVersionViolations(XDocument document, string label)
    {
        var versions = document.Descendants()
            .Where(element => element.Name.LocalName == "PackageVersion")
            .ToArray();
        foreach (var package in ExpectedAnalyzerPackages)
        {
            var version = versions
                .SingleOrDefault(element => string.Equals(
                    element.Attribute("Include")?.Value, package.Key, StringComparison.Ordinal))
                ?.Attribute("Version")?.Value;
            if (!string.Equals(version, package.Value, StringComparison.Ordinal))
            {
                yield return $"{label}: {package.Key} version {version ?? "<missing>"}";
            }
        }
    }

    private static (string Complexity, string NestingDepth) ReadThresholds(string root)
    {
        var complexity = File.ReadAllText(Path.Combine(root, "CodeMetricsConfig.txt")).Trim();
        var sonarLint = XDocument.Load(Path.Combine(root, "SonarLint.xml"));
        var nesting = sonarLint.Descendants()
            .Single(element => element.Name.LocalName == "Parameter"
                && string.Equals(element.Element("Key")?.Value, "maximumNestingDepth", StringComparison.Ordinal))
            .Element("Value")?.Value ?? string.Empty;
        return (complexity, nesting);
    }

    private static string[] RuleSeverityViolations(string root)
    {
        var severities = ReadEditorConfigSeverities(Path.Combine(root, ".editorconfig"));
        var violations = new List<string>();
        foreach (var expected in ExpectedRuleSeverities)
        {
            if (!severities.TryGetValue(expected.Key, out var actual))
            {
                violations.Add($"{expected.Key}: missing severity");
                continue;
            }

            if (!string.Equals(actual, expected.Value, StringComparison.Ordinal))
            {
                violations.Add($"{expected.Key}: {actual} (expected {expected.Value})");
            }
        }

        return [.. violations];
    }

    private static Dictionary<string, string> ReadEditorConfigSeverities(string editorConfigPath)
    {
        const string prefix = "dotnet_diagnostic.";
        const string suffix = ".severity";
        return File.ReadLines(editorConfigPath)
            .Select(line => line.Trim())
            .Where(line => line.StartsWith(prefix, StringComparison.Ordinal))
            .Select(line => ParseSeverity(line, prefix, suffix))
            .ToDictionary(entry => entry.RuleId, entry => entry.Severity, StringComparer.Ordinal);
    }

    private static (string RuleId, string Severity) ParseSeverity(string line, string prefix, string suffix)
    {
        var separator = line.IndexOf('=');
        var key = line[prefix.Length..separator].Trim();
        var ruleId = key.EndsWith(suffix, StringComparison.Ordinal)
            ? key[..^suffix.Length]
            : key;
        var severity = line[(separator + 1)..].Trim();
        return (ruleId, severity);
    }

    private static string[] LoweredSeverityViolations(string root)
    {
        return EditorConfigFiles(root)
            .SelectMany(path => ReadEditorConfigSeverities(path)
                .Where(entry => IsLoweredSeverity(entry.Value))
                .Select(entry => $"{RelativePath(root, path)}: {entry.Key}={entry.Value}"))
            .ToArray();
    }

    private static bool IsLoweredSeverity(string severity)
    {
        return severity is "none" or "silent" or "suggestion";
    }

    private static string[] EditorConfigFiles(string root)
    {
        return Directory.EnumerateFiles(root, ".editorconfig", SearchOption.AllDirectories)
            .Where(path => !IsExcludedPath(RelativePath(root, path)))
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();
    }

    private static string ReadEditorConfigSetting(string root, string key)
    {
        var prefix = key + " =";
        var line = File.ReadLines(Path.Combine(root, ".editorconfig"))
            .Select(candidate => candidate.Trim())
            .Single(candidate => candidate.StartsWith(prefix, StringComparison.Ordinal));
        return line[prefix.Length..].Trim();
    }

    private static string[] SuppressionPropertyViolations(string root)
    {
        return BuildFiles(root)
            .SelectMany(path => SuppressionProperties(XDocument.Load(path))
                .Select(property => $"{RelativePath(root, path)}: {property}"))
            .ToArray();
    }

    private static IEnumerable<string> SuppressionProperties(XDocument document)
    {
        return document.Descendants()
            .Where(element => IsSuppressionProperty(element.Name.LocalName))
            .Select(element => $"{element.Name.LocalName}={element.Value.Trim()}");
    }

    private static bool IsSuppressionProperty(string name)
    {
        return name.Equals("NoWarn", StringComparison.OrdinalIgnoreCase)
            || name.Equals("WarningsNotAsErrors", StringComparison.OrdinalIgnoreCase);
    }

    private static string[] AnalyzerProfileViolations(string root)
    {
        var violations = BuildFiles(root)
            .SelectMany(path => ProfileSettingViolations(XDocument.Load(path), RelativePath(root, path)))
            .ToList();
        violations.AddRange(RequiredProfileViolations(root));
        return [.. violations];
    }

    private static IEnumerable<string> ProfileSettingViolations(XDocument document, string label)
    {
        return document.Descendants()
            .Where(element => ExpectedBuildSettings.ContainsKey(element.Name.LocalName))
            .Where(element => !string.Equals(
                element.Value.Trim(),
                ExpectedBuildSettings[element.Name.LocalName],
                StringComparison.OrdinalIgnoreCase))
            .Select(element => $"{label}: {element.Name.LocalName}={element.Value.Trim()}");
    }

    private static IEnumerable<string> RequiredProfileViolations(string root)
    {
        return ProfileFiles
            .SelectMany(path => RequiredSettingViolations(root, path));
    }

    private static IEnumerable<string> RequiredSettingViolations(string root, string relativePath)
    {
        var document = XDocument.Load(Path.Combine(root, relativePath));
        var settings = document.Descendants()
            .Where(element => ExpectedBuildSettings.ContainsKey(element.Name.LocalName))
            .Select(element => element.Name.LocalName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return ExpectedBuildSettings.Keys
            .Where(key => !settings.Contains(key))
            .Select(key => $"{relativePath}: missing {key}");
    }

    private static string[] ExampleImportViolations(string root)
    {
        return ExamplePropsFiles
            .SelectMany(path => ImportViolations(root, path))
            .ToArray();
    }

    private static IEnumerable<string> ImportViolations(string root, string relativePath)
    {
        var document = XDocument.Load(Path.Combine(root, relativePath));
        var hasImport = document.Descendants()
            .Where(element => element.Name.LocalName == "Import")
            .Select(element => element.Attribute("Project")?.Value ?? string.Empty)
            .Any(project => project.Contains("Directory.Analyzers.props", StringComparison.Ordinal));
        return hasImport
            ? []
            : [$"{relativePath}: missing Directory.Analyzers.props import"];
    }

    private static string[] StandaloneAnalyzerReferenceViolations(string root)
    {
        return ExamplePropsFiles
            .SelectMany(path => StandaloneReferenceViolations(root, path))
            .ToArray();
    }

    private static IEnumerable<string> StandaloneReferenceViolations(string root, string relativePath)
    {
        var document = XDocument.Load(Path.Combine(root, relativePath));
        var standaloneGroup = document.Descendants()
            .SingleOrDefault(element => element.Name.LocalName == "ItemGroup"
                && (element.Attribute("Condition")?.Value.Contains(
                    "Directory.Analyzers.props", StringComparison.Ordinal) ?? false));
        if (standaloneGroup is null)
        {
            yield return $"{relativePath}: missing standalone analyzer ItemGroup";
            yield break;
        }

        var references = standaloneGroup.Elements()
            .Where(element => element.Name.LocalName == "PackageReference")
            .ToArray();
        foreach (var package in ExpectedAnalyzerPackages.Keys)
        {
            var reference = references.SingleOrDefault(element =>
                string.Equals(element.Attribute("Include")?.Value, package, StringComparison.Ordinal));
            if (reference is null
                || !string.Equals(reference.Attribute("PrivateAssets")?.Value, "all", StringComparison.Ordinal))
            {
                yield return $"{relativePath}: standalone reference {package} missing PrivateAssets=all";
            }
        }
    }

    private static string[] SourceSuppressionViolations(string root)
    {
        return SourceFiles(root)
            .SelectMany(path => SuppressionLineViolations(root, path))
            .ToArray();
    }

    private static IEnumerable<string> SuppressionLineViolations(string root, string path)
    {
        return File.ReadLines(path)
            .Select((line, index) => (Line: line, Number: index + 1))
            .Where(entry => IsSuppressionLine(entry.Line))
            .Select(entry => $"{RelativePath(root, path)}:{entry.Number}");
    }

    private static bool IsSuppressionLine(string line)
    {
        var trimmed = line.TrimStart();
        return Array.Exists(
            SuppressionPrefixes,
            prefix => trimmed.StartsWith(prefix, StringComparison.Ordinal));
    }

    private static string[] SourceFiles(string root)
    {
        return SourceRoots
            .Select(directory => Path.Combine(root, directory))
            .Where(Directory.Exists)
            .SelectMany(directory => Directory.EnumerateFiles(directory, "*.cs", SearchOption.AllDirectories))
            .Where(path => !IsExcludedPath(RelativePath(root, path)))
            .Where(path => !RelativePath(root, path).StartsWith(
                "src/OcFleet.Core/CompiledModels/", StringComparison.Ordinal))
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();
    }

    private static string[] BuildFiles(string root)
    {
        var rootFiles = Directory.EnumerateFiles(root, "*.*", SearchOption.TopDirectoryOnly)
            .Where(IsBuildFile);
        var nestedFiles = SourceRoots
            .Select(directory => Path.Combine(root, directory))
            .Where(Directory.Exists)
            .SelectMany(directory => Directory.EnumerateFiles(directory, "*.*", SearchOption.AllDirectories))
            .Where(IsBuildFile);
        return rootFiles
            .Concat(nestedFiles)
            .Where(path => !IsExcludedPath(RelativePath(root, path)))
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();
    }

    private static bool IsBuildFile(string path)
    {
        return path.EndsWith(".props", StringComparison.Ordinal)
            || path.EndsWith(".targets", StringComparison.Ordinal)
            || path.EndsWith(".csproj", StringComparison.Ordinal);
    }

    private static bool IsExcludedPath(string relativePath)
    {
        return Array.Exists(
            relativePath.Split('/', StringSplitOptions.RemoveEmptyEntries),
            segment => Array.Exists(
                ExcludedDirectories,
                excluded => string.Equals(excluded, segment, StringComparison.Ordinal)));
    }

    private static string RelativePath(string root, string path)
    {
        return Path.GetRelativePath(root, path).Replace('\\', '/');
    }

    private static BuildResult Build(string artifactsDirectory, string? analyzerCase)
    {
        var startInfo = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = RepositoryRoot(),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        startInfo.ArgumentList.Add("build");
        startInfo.ArgumentList.Add("tests/AnalyzerGate/AnalyzerGate.csproj");
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add("Release");
        startInfo.ArgumentList.Add("--nologo");
        startInfo.ArgumentList.Add("-v:minimal");
        startInfo.ArgumentList.Add("--no-incremental");
        startInfo.ArgumentList.Add("-p:RestoreLockedMode=true");
        startInfo.ArgumentList.Add("--artifacts-path");
        startInfo.ArgumentList.Add(artifactsDirectory);
        if (analyzerCase is not null)
        {
            startInfo.ArgumentList.Add($"-p:AnalyzerCase={analyzerCase}");
        }

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("dotnet build did not start");
        Task<string> standardOutput = process.StandardOutput.ReadToEndAsync();
        Task<string> standardError = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(BuildTimeoutMilliseconds))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException("dotnet build timed out");
        }

        var output = standardOutput.GetAwaiter().GetResult()
            + Environment.NewLine
            + standardError.GetAwaiter().GetResult();
        return new BuildResult(process.ExitCode, output);
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "OcFleet.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("repository root was not found");
    }

    private sealed record BuildResult(int ExitCode, string Output);
}
