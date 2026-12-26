using OcFleet.Core;
using TaskStatus = OcFleet.Core.TaskStatus;

namespace OcFleet.Tests;

/// <summary>
/// State-based unit tests for the mutation mode, diff parser, selector, and
/// filter grammar; collaboration tests for the gate decisions and the board
/// write-port decorator with recording fakes; contract tests for the git diff,
/// worktree fixture, and dotnet process adapters over narrow fakes. Real git and
/// dotnet boundary integration lives in <see cref="MutationGateIntegrationTests"/>.
/// </summary>
public sealed class MutationGateTests
{
    // ------------------------------------------------------------ state-based

    // Test kind: state-based unit test.
    [Theory]
    [InlineData(null, MutationGateMode.Off)]
    [InlineData("", MutationGateMode.Off)]
    [InlineData("off", MutationGateMode.Off)]
    [InlineData("OFF", MutationGateMode.Off)]
    [InlineData("warn", MutationGateMode.Off)]
    [InlineData("fail", MutationGateMode.Fail)]
    [InlineData(" fail ", MutationGateMode.Fail)]
    [InlineData("FAIL", MutationGateMode.Fail)]
    public void ModeParsesOnlyFailAsFail(string? value, MutationGateMode expected)
    {
        // Act
        MutationGateMode mode = MutationGateModes.Parse(value);

        // Assert
        Assert.Equal(expected, mode);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ConfigDefaultsMutationGateToOff()
    {
        // Act
        var config = FleetConfig.Parse("{}", "config.json", TestFiles.FileSystem);

        // Assert
        Assert.Equal("off", config.MutationGate);
        Assert.Equal(MutationGateMode.Off, MutationGateModes.Parse(config.MutationGate));
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("off", MutationGateMode.Off)]
    [InlineData("fail", MutationGateMode.Fail)]
    public void ConfigReadsMutationGateSetting(string value, MutationGateMode expected)
    {
        // Arrange
        var json = $"{{\"mutation_gate\":\"{value}\"}}";

        // Act
        var config = FleetConfig.Parse(json, "config.json", TestFiles.FileSystem);

        // Assert
        Assert.Equal(expected, MutationGateModes.Parse(config.MutationGate));
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ExampleConfigDocumentsMutationGateOff()
    {
        // Arrange
        var path = Path.Combine(RepositoryRoot(), "config", "fleet.example.json");
        using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));

        // Act
        var value = document.RootElement.GetProperty("mutation_gate").GetString();

        // Assert
        Assert.Equal("off", value);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ParserKeepsAddedLineNumbersAcrossHunks()
    {
        // Arrange
        const string diff =
            "diff --git a/src/A.cs b/src/A.cs\n--- a/src/A.cs\n+++ b/src/A.cs\n"
            + "@@ -1 +1,2 @@\n context\n+added two\n"
            + "@@ -4,2 +4,3 @@\n-removed\n+added four\n+added five\n+added six\n"
            + "@@ -10 +20 @@\n+added twenty\n\\ No newline at end of file\n";

        // Act
        IReadOnlyList<MutationFileLines> files = GitMutationDiffLines.Parse(diff);

        // Assert
        MutationFileLines file = Assert.Single(files);
        Assert.Equal("src/A.cs", file.Path);
        Assert.Equal(
            [(2, "added two"), (4, "added four"), (5, "added five"), (6, "added six"), (20, "added twenty")],
            file.Lines.Select(line => (line.Number, line.Text)));
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ParserHandlesQuotedPlainMergedAndDeletedPaths()
    {
        // Arrange
        const string diff =
            "diff --git a/src/A.cs b/src/A.cs\n--- a/src/A.cs\n+++ \"b/src/A.cs\"\n@@ -0,0 +1 @@\n+quoted\n"
            + "diff --git a/src/Plain.cs b/src/Plain.cs\n+++ src/Plain.cs\n@@ -0,0 +1 @@\n+++ looks like added\n"
            + "diff --git a/gone.cs b/gone.cs\n--- a/gone.cs\n+++ /dev/null\n@@ -1 +0,0 @@\n-gone\n"
            + "diff --git a/src/A.cs b/src/A.cs\n+++ b/src/A.cs\n@@ -2 +3 @@\n+merged\n";

        // Act
        IReadOnlyList<MutationFileLines> files = GitMutationDiffLines.Parse(diff);

        // Assert
        Assert.Equal(["src/A.cs", "src/Plain.cs"], files.Select(file => file.Path));
        Assert.Equal(
            [(1, "quoted"), (3, "merged")],
            files[0].Lines.Select(line => (line.Number, line.Text)));
        Assert.Equal(
            [(1, "++ looks like added")],
            files[1].Lines.Select(line => (line.Number, line.Text)));
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ParserIgnoresOrphanHunkLinesAndMalformedHeaders()
    {
        // Arrange
        const string diff =
            "@@ -0,0 +1 @@\n+orphan\n"
            + "diff --git a/src/A.cs b/src/A.cs\n+++ b/src/A.cs\n@@ broken\n+ignored\n"
            + "+++ b/src/After.cs\n@@ -0,0 +1 @@\n+after\n";

        // Act
        IReadOnlyList<MutationFileLines> files = GitMutationDiffLines.Parse(diff);

        // Assert
        Assert.Equal(["src/A.cs", "src/After.cs"], files.Select(file => file.Path));
        Assert.Empty(files[0].Lines);
        Assert.Equal([(1, "after")], files[1].Lines.Select(line => (line.Number, line.Text)));
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("var ok = a < b;", "var ok = a <= b;", "< to <=")]
    [InlineData("var ok = a <= b;", "var ok = a < b;", "<= to <")]
    [InlineData("var ok = a > b;", "var ok = a >= b;", "> to >=")]
    [InlineData("var ok = a >= b;", "var ok = a > b;", ">= to >")]
    [InlineData("var ok = a == b;", "var ok = a != b;", "== to !=")]
    [InlineData("var ok = a != b;", "var ok = a == b;", "!= to ==")]
    [InlineData("var ok = a && b;", "var ok = a || b;", "&& to ||")]
    [InlineData("var ok = a || b;", "var ok = a && b;", "|| to &&")]
    [InlineData("var ok = true;", "var ok = false;", "true to false")]
    [InlineData("var ok = false;", "var ok = true;", "false to true")]
    [InlineData("var ok = !flag;", "var ok = flag;", "remove !")]
    [InlineData("var ok = !_flag;", "var ok = _flag;", "remove !")]
    [InlineData("var ok = !(flag);", "var ok = (flag);", "remove !")]
    [InlineData("var ok = !!flag;", "var ok = !flag;", "remove !")]
    public void SelectorMutatesEachFixedOperator(string original, string mutated, string change)
    {
        // Arrange
        MutationFileLines[] files = new[] { DiffFile("src/A.cs", (7, original)) };

        // Act
        MutationSelection selection = MutationSelector.Select(files);

        // Assert
        MutationMutant mutant = Assert.Single(selection.Mutants);
        Assert.Equal("src/A.cs", mutant.File);
        Assert.Equal(7, mutant.LineNumber);
        Assert.Equal(original, mutant.OriginalLine);
        Assert.Equal(mutated, mutant.MutatedLine);
        Assert.Equal(change, mutant.Change);
        Assert.Equal(["src/A.cs"], selection.Files);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("var s = \"a < b\";")]
    [InlineData("var s = \"a \\\" < b\";")]
    [InlineData("var s = \"a // < b\";")]
    [InlineData("var s = \"unterminated < b")]
    [InlineData("var s = @\"a < b\";")]
    [InlineData("var s = $\"a < b\";")]
    [InlineData("var c = '<';")]
    [InlineData("var x = a / b;")]
    [InlineData("var x = a; /")]
    [InlineData("var x = a; // a < b")]
    [InlineData("var x = a; /* a < b */ var y = 1;")]
    [InlineData("var x = a; /* a < b")]
    [InlineData("var f = x => x;")]
    [InlineData("var p = x -> y;")]
    [InlineData("var x = a << b;")]
    [InlineData("var x = a >> b;")]
    [InlineData("var x = x!;")]
    [InlineData("var x = x! + y;")]
    [InlineData("var x = 1!y;")]
    [InlineData("var x = _!y;")]
    [InlineData("var x = (x)!y;")]
    [InlineData("var x = x[0]!y;")]
    [InlineData("var x = new { x }!y;")]
    [InlineData("var x = \"x\"!y;")]
    [InlineData("var x = 'x'!y;")]
    [InlineData("var @event = 1;")]
    [InlineData("var x = !")]
    [InlineData("var x = ! + y;")]
    public void SelectorIgnoresOperatorsOutsideCode(string line)
    {
        // Arrange
        MutationFileLines[] files = [DiffFile("src/A.cs", (1, line))];

        // Act
        MutationSelection selection = MutationSelector.Select(files);

        // Assert
        AssertNoMutations(selection);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("List<int> items = [];")]
    [InlineData("Dictionary<string, List<int>> map = [];")]
    [InlineData("var ok = a<b;")]
    [InlineData("var ok = a <b;")]
    [InlineData("var ok = a< b;")]
    [InlineData("var ok = a>b;")]
    public void SelectorIgnoresBareAngleBracketsWithoutWhitespaceOnBothSides(string line)
    {
        // Arrange
        MutationFileLines[] files =
        [
            DiffFile("src/A.cs", (1, "var before = 1;"), (2, line), (3, "var after = 2;")),
        ];

        // Act
        MutationSelection selection = MutationSelector.Select(files);

        // Assert
        AssertNoMutations(selection);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("< b", "<= b")]
    [InlineData("a >", "a >=")]
    public void SelectorMutatesBareAnglesAtLineEdges(string line, string mutated)
    {
        // Arrange
        MutationFileLines[] files = new[] { DiffFile("src/A.cs", (1, line)) };

        // Act
        MutationSelection selection = MutationSelector.Select(files);

        // Assert
        MutationMutant mutant = Assert.Single(selection.Mutants);
        Assert.Equal(mutated, mutant.MutatedLine);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void SelectorFindsOperatorAfterStringsAndComments()
    {
        // Arrange
        MutationFileLines[] files = new[]
        {
            DiffFile("src/A.cs", (1, "var x = \"a < b\"; /* < */ var ok = a < b;")),
        };

        // Act
        MutationSelection selection = MutationSelector.Select(files);

        // Assert
        MutationMutant mutant = Assert.Single(selection.Mutants);
        Assert.Equal("var x = \"a < b\"; /* < */ var ok = a <= b;", mutant.MutatedLine);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void SelectorSkipsUnsupportedAndGeneratedPaths()
    {
        // Arrange
        MutationFileLines[] files = new[]
        {
            DiffFile("tests/A.cs", (1, "var x = a < b;")),
            DiffFile("src/A.txt", (1, "var x = a < b;")),
            DiffFile("src/A.g.cs", (1, "var x = a < b;")),
            DiffFile("src/A.Designer.cs", (1, "var x = a < b;")),
            DiffFile("src/A.generated.cs", (1, "var x = a < b;")),
            DiffFile("src/obj/A.cs", (1, "var x = a < b;")),
            DiffFile("src/Foo/bin/A.cs", (1, "var x = a < b;")),
            DiffFile("docs/A.cs", (1, "var x = a < b;")),
        };

        // Act
        MutationSelection selection = MutationSelector.Select(files);

        // Assert
        Assert.Empty(selection.Mutants);
        Assert.Empty(selection.Files);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void SelectorSkipsBlankCommentsDirectivesAttributesAndStructuralLines()
    {
        // Arrange
        MutationFileLines[] files = new[]
        {
            DiffFile(
                "src/A.cs",
                (1, ""),
                (2, "   "),
                (3, "// a < b"),
                (4, "/* a < b"),
                (5, "* a < b"),
                (6, "using System;"),
                (7, "using static X;"),
                (8, "global using X;"),
                (9, "namespace Foo;"),
                (10, "[Attr(a < b)]"),
                (11, "{"),
                (12, "}"),
                (13, "();"),
                (14, "#if A && B"),
                (15, "var x = 1;"),
                (16, "{[()],};"),
                (17, "var ok = a < b;")),
        };

        // Act
        MutationSelection selection = MutationSelector.Select(files);

        // Assert
        MutationMutant mutant = Assert.Single(selection.Mutants);
        Assert.Equal(17, mutant.LineNumber);
        Assert.Equal("var ok = a <= b;", mutant.MutatedLine);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void SelectorKeepsUsingStatementsAndNonDirectiveLines()
    {
        // Arrange
        MutationFileLines[] files = new[]
        {
            DiffFile(
                "src/A.cs",
                (1, "using var x = a < b;"),
                (2, "using (var y = c < d)"),
                (3, "var z = e < f;")),
        };

        // Act
        MutationSelection selection = MutationSelector.Select(files);

        // Assert
        Assert.Equal(3, selection.Mutants.Count);
        Assert.Equal([1, 2, 3], selection.Mutants.Select(mutant => mutant.LineNumber));
    }

    // Test kind: state-based unit test.
    [Fact]
    public void SelectorUsesFirstOccurrencePerOperatorInFixedRuleOrder()
    {
        // Arrange
        MutationFileLines[] files = new[]
        {
            DiffFile("src/A.cs", (1, "var ok = a < b && c < d;")),
        };

        // Act
        MutationSelection selection = MutationSelector.Select(files);

        // Assert
        Assert.Equal(2, selection.Mutants.Count);
        Assert.Equal(["< to <=", "&& to ||"], selection.Mutants.Select(mutant => mutant.Change));
        Assert.Equal("var ok = a <= b && c < d;", selection.Mutants[0].MutatedLine);
        Assert.Equal("var ok = a < b || c < d;", selection.Mutants[1].MutatedLine);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void SelectorReturnsOperatorsInFixedRuleOrderBeforeAttemptCap()
    {
        // Arrange
        MutationFileLines[] files = new[] { DiffFile("src/A.cs", (5, "var ok = a < b && c == d;")) };

        // Act
        MutationSelection selection = MutationSelector.Select(files);

        // Assert
        Assert.Equal(3, selection.Mutants.Count);
        Assert.Equal(["< to <=", "== to !=", "&& to ||"], selection.Mutants.Select(mutant => mutant.Change));
        Assert.Equal([5, 5, 5], selection.Mutants.Select(mutant => mutant.LineNumber));
    }

    // Test kind: state-based unit test.
    [Fact]
    public void SelectorCapsAttemptsAtSixPerFileAndEighteenPerTask()
    {
        // Arrange
        MutationFileLines[] files = new[]
        {
            DiffFile(
                "src/A.cs",
                (1, "var a = x < y;"),
                (2, "var b = x < y;"),
                (3, "var c = x < y;"),
                (4, "var d = x < y;"),
                (5, "var e = x < y;"),
                (6, "var f = x < y;"),
                (7, "var g = x < y;"),
                (8, "var h = x < y;")),
            DiffFile("src/Empty.cs", (1, "var empty = 1;")),
            DiffFile(
                "src/B.cs",
                (1, "var a = x < y;"),
                (2, "var b = x < y;"),
                (3, "var c = x < y;"),
                (4, "var d = x < y;"),
                (5, "var e = x < y;"),
                (6, "var f = x < y;"),
                (7, "var g = x < y;"),
                (8, "var h = x < y;")),
            DiffFile(
                "src/C.cs",
                (1, "var a = x < y;"),
                (2, "var b = x < y;"),
                (3, "var c = x < y;"),
                (4, "var d = x < y;"),
                (5, "var e = x < y;"),
                (6, "var f = x < y;"),
                (7, "var g = x < y;"),
                (8, "var h = x < y;")),
            DiffFile("src/D.cs", (1, "var d = x < y;")),
        };

        // Act
        MutationSelection selection = MutationSelector.Select(files);

        // Assert
        Assert.Equal(18, selection.Mutants.Count);
        Assert.Equal(["src/A.cs", "src/B.cs", "src/C.cs"], selection.Files);
        Assert.Equal(6, selection.Mutants.Count(mutant => mutant.File == "src/A.cs"));
        Assert.Equal(6, selection.Mutants.Count(mutant => mutant.File == "src/B.cs"));
        Assert.Equal(6, selection.Mutants.Count(mutant => mutant.File == "src/C.cs"));
        Assert.DoesNotContain(selection.Mutants, mutant => mutant.File == "src/D.cs");
    }

    // Test kind: state-based unit test.
    [Fact]
    public void FilterBuildsFullyQualifiedNameFilterFromStrictNames()
    {
        // Arrange
        var longest = new string('A', 256);
        var names = new[] { "OcFleet.Tests.MutationGateTests", "A_1.b", longest };

        // Act
        var filter = MutationTestFilter.Build(names);

        // Assert
        Assert.Equal(
            $"FullyQualifiedName~OcFleet.Tests.MutationGateTests|FullyQualifiedName~A_1.b|FullyQualifiedName~{longest}",
            filter);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void FilterRejectsAnEmptyNameList()
    {
        // Act
        var filter = MutationTestFilter.Build([]);

        // Assert
        Assert.Null(filter);
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("")]
    [InlineData("1Bad")]
    [InlineData("Bad-Name")]
    [InlineData("Bad Name")]
    [InlineData("Bad~Name")]
    [InlineData("Bad|Name")]
    [InlineData("Bad\n")]
    [InlineData(" Bad")]
    public void FilterRejectsUnsafeNames(string name)
    {
        // Act
        var filter = MutationTestFilter.Build([name]);

        // Assert
        Assert.Null(filter);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void FilterRejectsANameLongerThanTheLimit()
    {
        // Arrange
        var name = new string('A', 257);

        // Act
        var filter = MutationTestFilter.Build([name]);

        // Assert
        Assert.Null(filter);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void MapRuleMatchesStemTestsCoverageAndIntegrationClassesOnly()
    {
        // Arrange
        const string testSource =
            "namespace OcFleet.Tests;\n"
            + "public sealed class GateTests { }\n"
            + "public sealed class RootGateTests { }\n"
            + "public sealed class GateCoverageTests { }\n"
            + "public sealed class GateIntegrationTests { }\n"
            + "public sealed class OtherTests { }\n";

        // Act
        IReadOnlyList<string> names = MutationTestMapRule.Match("src/OcFleet.Core/Gate.cs", testSource);

        // Assert
        Assert.Equal(
            [
                "OcFleet.Tests.GateTests.",
                "OcFleet.Tests.GateCoverageTests.",
                "OcFleet.Tests.GateIntegrationTests.",
            ],
            names);
        Assert.DoesNotContain("OcFleet.Tests.RootGateTests.", names);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void MapRuleUsesSourceStemBeforeFirstDot()
    {
        // Arrange
        const string testSource =
            "namespace Tests;\n"
            + "public sealed class FooTests { }\n"
            + "public sealed class BarTests { }\n"
            + "public sealed class FooCoverageTests { }\n"
            + "public sealed class FooIntegrationTests { }\n";

        // Act
        IReadOnlyList<string> names = MutationTestMapRule.Match("src/Foo.Bar.cs", testSource);

        // Assert
        Assert.Equal(
            [
                "Tests.FooTests.",
                "Tests.FooCoverageTests.",
                "Tests.FooIntegrationTests.",
            ],
            names);
        Assert.DoesNotContain("Tests.BarTests.", names);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void MapRuleQualifiesGlobalNamespaceClassesAndIgnoresComments()
    {
        // Arrange
        const string testSource =
            "// namespace Commented;\n"
            + "// public sealed class GateTests { }\n"
            + "* class GateTests { }\n"
            + "public sealed class RootGateTests { }\n"
            + "public sealed class GateTests { }\n";

        // Act
        IReadOnlyList<string> names = MutationTestMapRule.Match("src/Gate.cs", testSource);

        // Assert
        Assert.Equal(["GateTests."], names);
    }

    // ------------------------------------------------------------ collaboration

    // Test kind: collaboration test.
    [Fact]
    public void OffModeDoesNoReadsOrRuns()
    {
        // Arrange
        var harness = new Harness(MutationGateMode.Off, [DiffFile("src/A.cs", (1, "var x = a < b;"))]);

        // Act
        MutationGateReport? report = harness.Gate.Check("T-1", "head");

        // Assert
        Assert.Null(report);
        Assert.Equal(1, harness.Source.Reads);
        Assert.Equal(0, harness.Diffs.HeadReads);
        Assert.Equal(0, harness.Diffs.Reads);
        Assert.Empty(harness.Map.Calls);
        Assert.Equal(0, harness.Fixtures.Creates);
        Assert.Equal(0, harness.Process.AvailableCalls);
        Assert.Empty(harness.Process.Calls);
        Assert.Empty(harness.Reporter.Calls);
    }

    // Test kind: collaboration test.
    [Fact]
    public void UnreadableDiffFailsUnavailable()
    {
        // Arrange
        var harness = new Harness(MutationGateMode.Fail, null);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => harness.Gate.Check("T-1", "head"));

        // Assert
        Assert.Equal(MutationGateModes.Unavailable, error.Code);
        Assert.Contains("T-1", error.Message, StringComparison.Ordinal);
        Assert.Contains("diff", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, harness.Fixtures.Creates);
        Assert.Equal(0, harness.Process.AvailableCalls);
    }

    // Test kind: collaboration test.
    [Fact]
    public void NoMutantsPassesWithoutFixtureOrProcess()
    {
        // Arrange
        var harness = new Harness(MutationGateMode.Fail, [DiffFile("src/A.cs", (1, "var x = 1;"))]);

        // Act
        MutationGateReport? report = harness.Gate.Check("T-1", null);

        // Assert
        Assert.NotNull(report);
        Assert.Empty(report.Files);
        Assert.Equal(0, report.Selected);
        Assert.Equal(0, report.Killed);
        Assert.Equal(0, report.Discarded);
        Assert.Equal(0, report.ElapsedMilliseconds);
        Assert.Equal(0, harness.Fixtures.Creates);
        Assert.Equal(0, harness.Process.AvailableCalls);
        Assert.Single(harness.Reporter.Calls);
        Assert.Equal("T-1", harness.Reporter.Calls[0].TaskId);
        Assert.Equal(report, harness.Reporter.Calls[0].Report);
    }

    // Test kind: collaboration test.
    [Theory]
    [InlineData("")]
    [InlineData("dotnet test => exit 0")]
    [InlineData("1BadName")]
    public void UnsafeMappedTestNamesFailUnavailable(string testName)
    {
        // Arrange
        var harness = new Harness(MutationGateMode.Fail, [DiffFile("src/A.cs", (4, "var x = a < b;"))]);
        harness.Map.Results["src/A.cs"] = testName.Length == 0 ? [] : [testName];

        // Act
        FleetException error = Assert.Throws<FleetException>(() => harness.Gate.Check("T-1", "head"));

        // Assert
        Assert.Equal(MutationGateModes.Unavailable, error.Code);
        Assert.Contains("mapped test", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Single(harness.Map.Calls);
        Assert.Equal(0, harness.Fixtures.Creates);
        Assert.Equal(0, harness.Process.AvailableCalls);
    }

    // Test kind: collaboration test.
    [Fact]
    public void NullMappedTestsFailUnavailableBeforeAnyProcess()
    {
        // Arrange
        var harness = new Harness(
            MutationGateMode.Fail,
            [DiffFile("src/A.cs", (4, "var x = a < b;"), (5, "var y = c < d;"))]);
        harness.Map.Results["src/A.cs"] = null;

        // Act
        FleetException error = Assert.Throws<FleetException>(() => harness.Gate.Check("T-1", "head"));

        // Assert
        Assert.Equal(MutationGateModes.Unavailable, error.Code);
        Assert.Contains("src/A.cs", error.Message, StringComparison.Ordinal);
        Assert.Contains("mapped test", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, harness.Fixtures.Creates);
        Assert.Equal(0, harness.Process.AvailableCalls);
        Assert.Empty(harness.Process.Calls);
    }

    // Test kind: collaboration test.
    [Fact]
    public void UnresolvedTaskBranchHeadFailsUnavailableBeforeDiffOrMap()
    {
        // Arrange
        var harness = new Harness(MutationGateMode.Fail, [DiffFile("src/A.cs", (4, "var x = a < b;"))]);
        harness.Diffs.ResolvedHead = null;

        // Act
        FleetException error = Assert.Throws<FleetException>(() => harness.Gate.Check("T-1", "supplied"));

        // Assert
        Assert.Equal(MutationGateModes.Unavailable, error.Code);
        Assert.Contains("head", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("supplied", harness.Diffs.SuppliedHead);
        Assert.Equal(0, harness.Diffs.Reads);
        Assert.Empty(harness.Map.Calls);
        Assert.Equal(0, harness.Fixtures.Creates);
        Assert.Equal(0, harness.Process.AvailableCalls);
    }

    // Test kind: collaboration test.
    [Fact]
    public void AllDiscardedMutantsFailUnavailable()
    {
        // Arrange
        var harness = new Harness(MutationGateMode.Fail, [DiffFile("src/A.cs", (4, "var x = a < b;"))]);
        harness.Process.BuildResults.Enqueue(new MutationProcessResult(0, false));
        harness.Process.BuildResults.Enqueue(new MutationProcessResult(1, false));

        // Act
        FleetException error = Assert.Throws<FleetException>(() => harness.Gate.Check("T-1", "head"));

        // Assert
        Assert.Equal(MutationGateModes.Unavailable, error.Code);
        Assert.Contains("discarded", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(["build", "test", "build"], harness.Process.Calls.Select(call => call.Kind));
        Assert.Equal(1, harness.Fixtures.Fixture.Disposes);
        Assert.Empty(harness.Reporter.Calls);
    }

    // Test kind: collaboration test.
    [Fact]
    public void ProcessTimeoutIsClampedToRemainingWallClock()
    {
        // Arrange
        var harness = new Harness(MutationGateMode.Fail, [DiffFile("src/A.cs", (4, "var x = a < b;"))]);
        harness.Process.AdvancePerCall = TimeSpan.FromSeconds(400);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => harness.Gate.Check("T-1", "head"));

        // Assert
        Assert.Equal(MutationGateModes.Unavailable, error.Code);
        Assert.Contains("wall-clock", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(["build", "test"], harness.Process.Calls.Select(call => call.Kind));
        Assert.Equal(MutationGate.BaselineTimeoutMilliseconds, harness.Process.Calls[0].TimeoutMilliseconds);
        Assert.Equal(140_000, harness.Process.Calls[1].TimeoutMilliseconds);
        Assert.Equal(1, harness.Fixtures.Fixture.Disposes);
    }

    // Test kind: collaboration test.
    [Fact]
    public void MissingDotnetFailsUnavailable()
    {
        // Arrange
        var harness = new Harness(MutationGateMode.Fail, [DiffFile("src/A.cs", (4, "var x = a < b;"))]);
        harness.Process.AvailableResult = false;

        // Act
        FleetException error = Assert.Throws<FleetException>(() => harness.Gate.Check("T-1", "head"));

        // Assert
        Assert.Equal(MutationGateModes.Unavailable, error.Code);
        Assert.Contains("dotnet", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, harness.Process.AvailableCalls);
        Assert.Equal(0, harness.Fixtures.Creates);
    }

    // Test kind: collaboration test.
    [Fact]
    public void FixtureCreationFailureFailsUnavailable()
    {
        // Arrange
        var harness = new Harness(MutationGateMode.Fail, [DiffFile("src/A.cs", (4, "var x = a < b;"))]);
        harness.Fixtures.CreateException = new InvalidOperationException("no worktree");

        // Act
        FleetException error = Assert.Throws<FleetException>(() => harness.Gate.Check("T-1", "head"));

        // Assert
        Assert.Equal(MutationGateModes.Unavailable, error.Code);
        Assert.Contains("fixture", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("no worktree", error.Message, StringComparison.Ordinal);
        Assert.Equal(0, harness.Fixtures.Fixture.Disposes);
        Assert.Empty(harness.Process.Calls);
        Assert.Empty(harness.Reporter.Calls);
    }

    // Test kind: collaboration test.
    [Fact]
    public void BaselineBuildFailureFailsUnavailable()
    {
        // Arrange
        var harness = new Harness(MutationGateMode.Fail, [DiffFile("src/A.cs", (4, "var x = a < b;"))]);
        harness.Process.BuildResults.Enqueue(new MutationProcessResult(1, false));

        // Act
        FleetException error = Assert.Throws<FleetException>(() => harness.Gate.Check("T-1", "head"));

        // Assert
        Assert.Equal(MutationGateModes.Unavailable, error.Code);
        Assert.Contains("baseline build", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(["build"], harness.Process.Calls.Select(call => call.Kind));
        Assert.Equal(1, harness.Fixtures.Fixture.Disposes);
        Assert.Empty(harness.Reporter.Calls);
    }

    // Test kind: collaboration test.
    [Fact]
    public void BaselineBuildTimeoutFailsUnavailable()
    {
        // Arrange
        var harness = new Harness(MutationGateMode.Fail, [DiffFile("src/A.cs", (4, "var x = a < b;"))]);
        harness.Process.BuildResults.Enqueue(new MutationProcessResult(-1, true));

        // Act
        FleetException error = Assert.Throws<FleetException>(() => harness.Gate.Check("T-1", "head"));

        // Assert
        Assert.Equal(MutationGateModes.Unavailable, error.Code);
        Assert.Contains("baseline build", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("timed out", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, harness.Fixtures.Fixture.Disposes);
    }

    // Test kind: collaboration test.
    [Fact]
    public void BaselineTestFailureFailsUnavailable()
    {
        // Arrange
        var harness = new Harness(MutationGateMode.Fail, [DiffFile("src/A.cs", (4, "var x = a < b;"))]);
        harness.Process.TestResults.Enqueue(new MutationProcessResult(1, false));

        // Act
        FleetException error = Assert.Throws<FleetException>(() => harness.Gate.Check("T-1", "head"));

        // Assert
        Assert.Equal(MutationGateModes.Unavailable, error.Code);
        Assert.Contains("baseline test", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(["build", "test"], harness.Process.Calls.Select(call => call.Kind));
        Assert.Equal(1, harness.Fixtures.Fixture.Disposes);
    }

    // Test kind: collaboration test.
    [Fact]
    public void BaselineTestTimeoutFailsUnavailable()
    {
        // Arrange
        var harness = new Harness(MutationGateMode.Fail, [DiffFile("src/A.cs", (4, "var x = a < b;"))]);
        harness.Process.TestResults.Enqueue(new MutationProcessResult(-1, true));

        // Act
        FleetException error = Assert.Throws<FleetException>(() => harness.Gate.Check("T-1", "head"));

        // Assert
        Assert.Equal(MutationGateModes.Unavailable, error.Code);
        Assert.Contains("baseline test", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("timed out", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, harness.Fixtures.Fixture.Disposes);
    }

    // Test kind: collaboration test.
    [Fact]
    public void SurvivingMutantRejectsWithMutationSurvived()
    {
        // Arrange
        var harness = new Harness(
            MutationGateMode.Fail,
            [DiffFile("src/AttemptBudget.cs", (4, "    public static bool CanRetry(int attempt) => attempt < 3;"))]);

        // Act
        FleetException error = Assert.Throws<FleetException>(
            () => harness.Gate.Check("T-1", "head"));

        // Assert
        Assert.Equal(MutationGateModes.Survived, error.Code);
        Assert.Contains("T-1", error.Message, StringComparison.Ordinal);
        Assert.Contains("src/AttemptBudget.cs", error.Message, StringComparison.Ordinal);
        Assert.Contains("line 4", error.Message, StringComparison.Ordinal);
        Assert.Contains("< to <=", error.Message, StringComparison.Ordinal);
        Assert.Contains("Tests.AttemptBudgetTests.", error.Message, StringComparison.Ordinal);
        FakeFixture fixture = harness.Fixtures.Fixture;
        (string File, int Line, string Text) applied = Assert.Single(fixture.Applied);
        Assert.Equal(("src/AttemptBudget.cs", 4, "    public static bool CanRetry(int attempt) => attempt <= 3;"), applied);
        Assert.Equal(1, fixture.Restores);
        Assert.Equal(1, fixture.Disposes);
        Assert.Empty(harness.Reporter.Calls);
    }

    // Test kind: collaboration test.
    [Fact]
    public void KilledAndDiscardedMutantsAreReported()
    {
        // Arrange
        var harness = new Harness(
            MutationGateMode.Fail,
            [DiffFile("src/A.cs", (2, "var a = x < y;"), (3, "var b = x < y;"))]);
        harness.Process.AdvancePerCall = TimeSpan.FromSeconds(3);
        harness.Process.TestResults.Enqueue(new MutationProcessResult(0, false));
        harness.Process.TestResults.Enqueue(new MutationProcessResult(1, false));
        harness.Process.BuildResults.Enqueue(new MutationProcessResult(0, false));
        harness.Process.BuildResults.Enqueue(new MutationProcessResult(0, false));
        harness.Process.BuildResults.Enqueue(new MutationProcessResult(2, false));

        // Act
        MutationGateReport? report = harness.Gate.Check("T-1", "head");

        // Assert
        Assert.NotNull(report);
        Assert.Equal(["src/A.cs"], report.Files);
        Assert.Equal(2, report.Selected);
        Assert.Equal(1, report.Killed);
        Assert.Equal(1, report.Discarded);
        Assert.Equal(15_000, report.ElapsedMilliseconds);
        Assert.Equal(
            ["build", "test", "build", "test", "build"],
            harness.Process.Calls.Select(call => call.Kind));
        Assert.Equal(
            [MutationGate.BaselineTimeoutMilliseconds, MutationGate.BaselineTimeoutMilliseconds,
             MutationGate.MutantTimeoutMilliseconds, MutationGate.MutantTimeoutMilliseconds,
             MutationGate.MutantTimeoutMilliseconds],
            harness.Process.Calls.Select(call => call.TimeoutMilliseconds));
        Assert.Equal(
            ["FullyQualifiedName~Tests.ATests.", "FullyQualifiedName~Tests.ATests."],
            harness.Process.Calls.Where(call => call.Kind == "test").Select(call => call.Filter));
        Assert.All(harness.Process.Calls, call => Assert.Equal("fixture-root", call.Root));
        FakeFixture fixture = harness.Fixtures.Fixture;
        Assert.Equal(2, fixture.Applied.Count);
        Assert.Equal(2, fixture.Restores);
        Assert.Equal(1, fixture.Disposes);
        (string TaskId, MutationGateReport Report) reported = Assert.Single(harness.Reporter.Calls);
        Assert.Equal("T-1", reported.TaskId);
        Assert.Equal(report, reported.Report);
    }

    // Test kind: collaboration test.
    [Fact]
    public void DiscardedMutantsSpareTheCompiledCap()
    {
        // Arrange
        var harness = new Harness(
            MutationGateMode.Fail,
            [DiffFile(
                "src/A.cs",
                (2, "var a = x < y;"),
                (3, "var b = x < y;"),
                (4, "var c = x < y;"),
                (5, "var d = x < y;"))]);
        harness.Process.BuildResults.Enqueue(new MutationProcessResult(0, false));
        harness.Process.BuildResults.Enqueue(new MutationProcessResult(1, false));
        harness.Process.BuildResults.Enqueue(new MutationProcessResult(0, false));
        harness.Process.BuildResults.Enqueue(new MutationProcessResult(0, false));
        harness.Process.TestResults.Enqueue(new MutationProcessResult(0, false));
        harness.Process.TestResults.Enqueue(new MutationProcessResult(1, false));
        harness.Process.TestResults.Enqueue(new MutationProcessResult(1, false));

        // Act
        MutationGateReport? report = harness.Gate.Check("T-1", "head");

        // Assert
        Assert.NotNull(report);
        Assert.Equal(3, report.Selected);
        Assert.Equal(2, report.Killed);
        Assert.Equal(1, report.Discarded);
        Assert.Equal(
            ["build", "test", "build", "build", "test", "build", "test"],
            harness.Process.Calls.Select(call => call.Kind));
        Assert.Equal(3, harness.Fixtures.Fixture.Applied.Count);
    }

    // Test kind: collaboration test.
    [Fact]
    public void CompiledPerFileCapStopsAtTwoMutants()
    {
        // Arrange
        var harness = new Harness(
            MutationGateMode.Fail,
            [DiffFile("src/A.cs", (2, "var a = x < y;"), (3, "var b = x < y;"), (4, "var c = x < y;"))]);
        harness.Process.TestResults.Enqueue(new MutationProcessResult(0, false));
        harness.Process.TestResults.Enqueue(new MutationProcessResult(1, false));
        harness.Process.TestResults.Enqueue(new MutationProcessResult(1, false));

        // Act
        MutationGateReport? report = harness.Gate.Check("T-1", "head");

        // Assert
        Assert.NotNull(report);
        Assert.Equal(2, report.Selected);
        Assert.Equal(2, report.Killed);
        Assert.Equal(2, harness.Fixtures.Fixture.Applied.Count);
        Assert.Equal(
            ["build", "test", "build", "test", "build", "test"],
            harness.Process.Calls.Select(call => call.Kind));
    }

    // Test kind: collaboration test.
    [Fact]
    public void CompiledTaskCapStopsAtSixMutantsAcrossFiles()
    {
        // Arrange
        var harness = new Harness(
            MutationGateMode.Fail,
            [
                DiffFile("src/A.cs", (2, "var a = x < y;"), (3, "var b = x < y;")),
                DiffFile("src/B.cs", (2, "var a = x < y;"), (3, "var b = x < y;")),
                DiffFile("src/C.cs", (2, "var a = x < y;"), (3, "var b = x < y;")),
                DiffFile("src/D.cs", (2, "var a = x < y;"), (3, "var b = x < y;")),
            ]);
        for (var i = 0; i < 4; i++)
        {
            harness.Process.TestResults.Enqueue(new MutationProcessResult(0, false));
        }

        for (var i = 0; i < 6; i++)
        {
            harness.Process.TestResults.Enqueue(new MutationProcessResult(1, false));
        }

        // Act
        MutationGateReport? report = harness.Gate.Check("T-1", "head");

        // Assert
        Assert.NotNull(report);
        Assert.Equal(6, report.Selected);
        Assert.Equal(6, report.Killed);
        Assert.Equal(0, report.Discarded);
        Assert.Equal(7, harness.Process.Calls.Count(call => call.Kind == "build"));
        Assert.Equal(6, harness.Fixtures.Fixture.Applied.Count);
        Assert.Equal(3, harness.Process.Calls.Count(call => call.Kind == "test" && call.Filter == "FullyQualifiedName~Tests.ATests."));
    }

    // Test kind: collaboration test.
    [Fact]
    public void AttemptBoundStopsAtSixAttemptsPerFile()
    {
        // Arrange
        var harness = new Harness(
            MutationGateMode.Fail,
            [DiffFile(
                "src/A.cs",
                (2, "var a = x < y;"),
                (3, "var b = x < y;"),
                (4, "var c = x < y;"),
                (5, "var d = x < y;"),
                (6, "var e = x < y;"),
                (7, "var f = x < y;"),
                (8, "var g = x < y;"),
                (9, "var h = x < y;"))]);
        harness.Process.BuildResults.Enqueue(new MutationProcessResult(0, false));
        for (var i = 0; i < 6; i++)
        {
            harness.Process.BuildResults.Enqueue(new MutationProcessResult(1, false));
        }

        // Act
        FleetException error = Assert.Throws<FleetException>(() => harness.Gate.Check("T-1", "head"));

        // Assert
        Assert.Equal(MutationGateModes.Unavailable, error.Code);
        Assert.Equal(8, harness.Process.Calls.Count);
        Assert.Equal(6, harness.Fixtures.Fixture.Applied.Count);
        Assert.Equal(1, harness.Fixtures.Fixture.Disposes);
    }

    // Test kind: collaboration test.
    [Fact]
    public void AttemptBoundStopsAtEighteenAttemptsPerTask()
    {
        // Arrange
        var harness = new Harness(
            MutationGateMode.Fail,
            [
                DiffFile("src/A.cs", (2, "var a = x < y;"), (3, "var b = x < y;"), (4, "var c = x < y;"), (5, "var d = x < y;"), (6, "var e = x < y;")),
                DiffFile("src/B.cs", (2, "var a = x < y;"), (3, "var b = x < y;"), (4, "var c = x < y;"), (5, "var d = x < y;"), (6, "var e = x < y;")),
                DiffFile("src/C.cs", (2, "var a = x < y;"), (3, "var b = x < y;"), (4, "var c = x < y;"), (5, "var d = x < y;"), (6, "var e = x < y;")),
                DiffFile("src/D.cs", (2, "var a = x < y;"), (3, "var b = x < y;"), (4, "var c = x < y;"), (5, "var d = x < y;"), (6, "var e = x < y;")),
            ]);
        harness.Process.BuildResults.Enqueue(new MutationProcessResult(0, false));
        for (var i = 0; i < 18; i++)
        {
            harness.Process.BuildResults.Enqueue(new MutationProcessResult(1, false));
        }

        // Act
        FleetException error = Assert.Throws<FleetException>(() => harness.Gate.Check("T-1", "head"));

        // Assert
        Assert.Equal(MutationGateModes.Unavailable, error.Code);
        Assert.Equal(23, harness.Process.Calls.Count);
        Assert.Equal(18, harness.Fixtures.Fixture.Applied.Count);
    }

    // Test kind: collaboration test.
    [Fact]
    public void BaselineRunsEachDistinctFileFilter()
    {
        // Arrange
        var harness = new Harness(
            MutationGateMode.Fail,
            [DiffFile("src/A.cs", (2, "var a = x < y;")), DiffFile("src/B.cs", (2, "var b = x < y;"))]);
        harness.Process.TestResults.Enqueue(new MutationProcessResult(0, false));
        harness.Process.TestResults.Enqueue(new MutationProcessResult(0, false));
        harness.Process.TestResults.Enqueue(new MutationProcessResult(1, false));
        harness.Process.TestResults.Enqueue(new MutationProcessResult(1, false));

        // Act
        MutationGateReport? report = harness.Gate.Check("T-1", "head");

        // Assert
        Assert.NotNull(report);
        Assert.Equal(2, report.Killed);
        Assert.Equal(
            [
                "FullyQualifiedName~Tests.ATests.",
                "FullyQualifiedName~Tests.BTests.",
                "FullyQualifiedName~Tests.ATests.",
                "FullyQualifiedName~Tests.BTests.",
            ],
            harness.Process.Calls.Where(call => call.Kind == "test").Select(call => call.Filter));
        Assert.Equal(
            ["build", "test", "test", "build", "test", "build", "test"],
            harness.Process.Calls.Select(call => call.Kind));
    }

    // Test kind: collaboration test.
    [Fact]
    public void BaselineCollapsesDuplicateMappedFileFilters()
    {
        // Arrange
        var harness = new Harness(
            MutationGateMode.Fail,
            [DiffFile("src/A.cs", (2, "var a = x < y;")), DiffFile("src/B.cs", (2, "var b = x < y;"))]);
        harness.Map.Results["src/A.cs"] = ["Tests.SharedTests."];
        harness.Map.Results["src/B.cs"] = ["Tests.SharedTests."];
        harness.Process.TestResults.Enqueue(new MutationProcessResult(0, false));
        harness.Process.TestResults.Enqueue(new MutationProcessResult(1, false));
        harness.Process.TestResults.Enqueue(new MutationProcessResult(1, false));

        // Act
        MutationGateReport? report = harness.Gate.Check("T-1", "head");

        // Assert
        Assert.NotNull(report);
        Assert.Equal(2, report.Killed);
        Assert.Equal(
            [
                "FullyQualifiedName~Tests.SharedTests.",
                "FullyQualifiedName~Tests.SharedTests.",
                "FullyQualifiedName~Tests.SharedTests.",
            ],
            harness.Process.Calls.Where(call => call.Kind == "test").Select(call => call.Filter));
        Assert.Equal(
            ["build", "test", "build", "test", "build", "test"],
            harness.Process.Calls.Select(call => call.Kind));
    }

    // Test kind: collaboration test.
    [Fact]
    public void HeadDiffMapAndFixtureUseOnePinnedCommit()
    {
        // Arrange
        var harness = new Harness(MutationGateMode.Fail, [DiffFile("src/A.cs", (4, "var x = a < b;"))]);
        harness.Process.TestResults.Enqueue(new MutationProcessResult(0, false));
        harness.Process.TestResults.Enqueue(new MutationProcessResult(1, false));

        // Act
        MutationGateReport? report = harness.Gate.Check("T-1", "supplied");

        // Assert
        Assert.NotNull(report);
        Assert.Equal("supplied", harness.Diffs.SuppliedHead);
        Assert.Equal("abc123", harness.Diffs.LastHead);
        Assert.Equal(("abc123", "src/A.cs"), Assert.Single(harness.Map.Calls));
        Assert.Equal(("T-1", "abc123"), (harness.Fixtures.CreatedTaskId, harness.Fixtures.CreatedHead));
    }

    // Test kind: collaboration test.
    [Fact]
    public void MutantBuildTimeoutFailsUnavailable()
    {
        // Arrange
        var harness = new Harness(MutationGateMode.Fail, [DiffFile("src/A.cs", (2, "var a = x < y;"))]);
        harness.Process.BuildResults.Enqueue(new MutationProcessResult(0, false));
        harness.Process.TestResults.Enqueue(new MutationProcessResult(0, false));
        harness.Process.BuildResults.Enqueue(new MutationProcessResult(-1, true));

        // Act
        FleetException error = Assert.Throws<FleetException>(() => harness.Gate.Check("T-1", "head"));

        // Assert
        Assert.Equal(MutationGateModes.Unavailable, error.Code);
        Assert.Contains("mutant build", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("timed out", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, harness.Fixtures.Fixture.Restores);
        Assert.Equal(1, harness.Fixtures.Fixture.Disposes);
    }

    // Test kind: collaboration test.
    [Fact]
    public void MutantTestTimeoutFailsUnavailable()
    {
        // Arrange
        var harness = new Harness(MutationGateMode.Fail, [DiffFile("src/A.cs", (2, "var a = x < y;"))]);
        harness.Process.TestResults.Enqueue(new MutationProcessResult(0, false));
        harness.Process.TestResults.Enqueue(new MutationProcessResult(-1, true));

        // Act
        FleetException error = Assert.Throws<FleetException>(() => harness.Gate.Check("T-1", "head"));

        // Assert
        Assert.Equal(MutationGateModes.Unavailable, error.Code);
        Assert.Contains("mutant test", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("timed out", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, harness.Fixtures.Fixture.Restores);
        Assert.Equal(1, harness.Fixtures.Fixture.Disposes);
    }

    // Test kind: collaboration test.
    [Fact]
    public void ApplyFailureFailsUnavailable()
    {
        // Arrange
        var harness = new Harness(MutationGateMode.Fail, [DiffFile("src/A.cs", (2, "var a = x < y;"))]);
        harness.Fixtures.Fixture.ApplyException = new InvalidOperationException("write failed");

        // Act
        FleetException error = Assert.Throws<FleetException>(() => harness.Gate.Check("T-1", "head"));

        // Assert
        Assert.Equal(MutationGateModes.Unavailable, error.Code);
        Assert.Contains("write failed", error.Message, StringComparison.Ordinal);
        Assert.Equal(1, harness.Fixtures.Fixture.Restores);
        Assert.Equal(1, harness.Fixtures.Fixture.Disposes);
    }

    // Test kind: collaboration test.
    [Fact]
    public void RestoreFailureFailsUnavailable()
    {
        // Arrange
        var harness = new Harness(MutationGateMode.Fail, [DiffFile("src/A.cs", (2, "var a = x < y;"))]);
        harness.Process.TestResults.Enqueue(new MutationProcessResult(0, false));
        harness.Process.TestResults.Enqueue(new MutationProcessResult(1, false));
        harness.Fixtures.Fixture.RestoreException = new InvalidOperationException("restore failed");

        // Act
        FleetException error = Assert.Throws<FleetException>(() => harness.Gate.Check("T-1", "head"));

        // Assert
        Assert.Equal(MutationGateModes.Unavailable, error.Code);
        Assert.Contains("restore failed", error.Message, StringComparison.Ordinal);
        Assert.Equal(1, harness.Fixtures.Fixture.Disposes);
    }

    // Test kind: collaboration test.
    [Fact]
    public void CleanupFailureFailsUnavailable()
    {
        // Arrange
        var git = new FakeGit(
            new GitResult(0, string.Empty, string.Empty),
            new GitResult(1, string.Empty, "remove failed"));
        var files = new RecordingFileSystem();
        var fixturePort = new GitWorktreeMutationFixture(git, files, "repo");
        var root = string.Empty;
        git.OnRun = arguments =>
        {
            if (arguments.Length == 5
                && arguments[0] == "worktree"
                && arguments[1] == "add")
            {
                root = arguments[3];
                WriteFixtureFile(root, "src/A.cs", "line one\nvar a = x < y;\nline three\n");
            }
        };
        var harness = new Harness(
            MutationGateMode.Fail,
            [DiffFile("src/A.cs", (2, "var a = x < y;"))],
            fixturePort);
        harness.Process.TestResults.Enqueue(new MutationProcessResult(0, false));
        harness.Process.TestResults.Enqueue(new MutationProcessResult(1, false));
        try
        {
            // Act
            FleetException error = Assert.Throws<FleetException>(() => harness.Gate.Check("T-1", "head"));

            // Assert
            Assert.Equal(MutationGateModes.Unavailable, error.Code);
            Assert.Contains("clean up", error.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("remove failed", error.Message, StringComparison.Ordinal);
            Assert.Equal(["build", "test", "build", "test"], harness.Process.Calls.Select(call => call.Kind));
            Assert.Equal(3, git.Calls.Count);
            Assert.Equal(["worktree", "add", "--detach", root, "abc123"], git.Calls[0].Arguments);
            Assert.Equal(["worktree", "remove", "--force", root], git.Calls[1].Arguments);
            Assert.Equal(["worktree", "prune"], git.Calls[2].Arguments);
            Assert.Empty(harness.Reporter.Calls);
        }
        finally
        {
            DeleteFixtureRoot(root);
        }
    }

    // Test kind: collaboration test.
    [Fact]
    public void WallClockCapFailsUnavailableBeforeTheNextMutant()
    {
        // Arrange
        var harness = new Harness(
            MutationGateMode.Fail,
            [DiffFile("src/A.cs", (2, "var a = x < y;"), (3, "var b = x < y;"))]);
        harness.Process.AdvancePerCall = TimeSpan.FromSeconds(150);
        harness.Process.TestResults.Enqueue(new MutationProcessResult(0, false));
        harness.Process.TestResults.Enqueue(new MutationProcessResult(1, false));

        // Act
        FleetException error = Assert.Throws<FleetException>(() => harness.Gate.Check("T-1", "head"));

        // Assert
        Assert.Equal(MutationGateModes.Unavailable, error.Code);
        Assert.Contains("wall-clock", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(["build", "test", "build", "test"], harness.Process.Calls.Select(call => call.Kind));
        Assert.Single(harness.Fixtures.Fixture.Applied);
        Assert.Equal(1, harness.Fixtures.Fixture.Restores);
        Assert.Equal(1, harness.Fixtures.Fixture.Disposes);
        Assert.Empty(harness.Reporter.Calls);
    }

    // Test kind: collaboration test.
    [Fact]
    public void WallClockCapFailsUnavailableAfterTheLastMutant()
    {
        // Arrange
        var harness = new Harness(
            MutationGateMode.Fail,
            [DiffFile("src/A.cs", (2, "var a = x < y;"))]);
        harness.Process.AdvancePerCall = TimeSpan.FromSeconds(150);
        harness.Process.TestResults.Enqueue(new MutationProcessResult(0, false));
        harness.Process.TestResults.Enqueue(new MutationProcessResult(1, false));

        // Act
        FleetException error = Assert.Throws<FleetException>(() => harness.Gate.Check("T-1", "head"));

        // Assert
        Assert.Equal(MutationGateModes.Unavailable, error.Code);
        Assert.Contains("wall-clock", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(["build", "test", "build", "test"], harness.Process.Calls.Select(call => call.Kind));
        Assert.Equal(1, harness.Fixtures.Fixture.Restores);
        Assert.Equal(1, harness.Fixtures.Fixture.Disposes);
        Assert.Empty(harness.Reporter.Calls);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ReportLinesDescribeCountsElapsedAndSampledFiles()
    {
        // Arrange
        var lines = new List<string>();
        var reporter = new MutationGateReportLines(lines.Add);
        var report = new MutationGateReport(["src/A.cs", "src/B.cs"], 3, 2, 1, 1500);

        // Act
        reporter.Report("T-1", report);

        // Assert
        Assert.Equal(
            "mutation gate T-1: 3 mutant(s) selected, 2 killed, 1 discarded in 1500 ms; files: src/A.cs, src/B.cs",
            Assert.Single(lines));
    }

    // Test kind: state-based unit test.
    [Fact]
    public void ReportLinesDescribeAnEmptyRun()
    {
        // Arrange
        var lines = new List<string>();
        var reporter = new MutationGateReportLines(lines.Add);
        var report = new MutationGateReport([], 0, 0, 0, 0);

        // Act
        reporter.Report("T-1", report);

        // Assert
        Assert.Equal(
            "mutation gate T-1: 0 mutant(s) selected, 0 killed, 0 discarded in 0 ms; files: none",
            Assert.Single(lines));
    }

    // ------------------------------------------------------------ decorator

    // Test kind: collaboration test.
    [Fact]
    public void DecoratorSubmitCallsGateBeforeTheInnerWrite()
    {
        // Arrange
        var inner = new RecordingWritePort();
        var gate = new RecordingMutationGate();
        var port = new MutationBoardWritePort(inner, gate);
        var tests = new[] { "Tests.A" };

        // Act
        _ = port.Submit("T-1", "summary", "head", "evidence", tests);

        // Assert
        (string TaskId, string? Head) call = Assert.Single(gate.Calls);
        Assert.Equal("T-1", call.TaskId);
        Assert.Equal("head", call.Head);
        Assert.Equal(["submit"], inner.Calls);
        Assert.Equal("summary", inner.LastSubmit?.Summary);
        Assert.Equal("head", inner.LastSubmit?.Head);
        Assert.Equal("evidence", inner.LastSubmit?.Evidence);
        Assert.Equal(tests, inner.LastSubmit?.Tests);
    }

    // Test kind: collaboration test.
    [Theory]
    [InlineData(MutationGateModes.Survived)]
    [InlineData(MutationGateModes.Unavailable)]
    public void DecoratorSubmitRejectionReachesNoInnerWrite(string code)
    {
        // Arrange
        var inner = new RecordingWritePort();
        var gate = new RecordingMutationGate
        {
            Error = new FleetException($"rejected with {code}", code),
        };
        var port = new MutationBoardWritePort(inner, gate);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => port.Submit("T-1", "s", "h", "e", ["Tests.A"]));

        // Assert
        Assert.Equal(code, error.Code);
        Assert.Single(gate.Calls);
        Assert.Empty(inner.Calls);
    }

    // Test kind: collaboration test.
    [Fact]
    public void DecoratorPassesAddTaskThroughWithoutCallingGate()
    {
        // Arrange
        var inner = new RecordingWritePort();
        var gate = new RecordingMutationGate();
        var port = new MutationBoardWritePort(inner, gate);

        // Act
        _ = port.AddTask(new AddTaskRequest { Title = "x" });

        // Assert
        Assert.Equal(["add"], inner.Calls);
        Assert.Empty(gate.Calls);
    }

    // Test kind: collaboration test.
    [Fact]
    public void DecoratorPassesUpdateTaskThroughWithoutCallingGate()
    {
        // Arrange
        var inner = new RecordingWritePort();
        var gate = new RecordingMutationGate();
        var port = new MutationBoardWritePort(inner, gate);

        // Act
        _ = port.UpdateTask("T-1", new UpdateTaskRequest());

        // Assert
        Assert.Equal(["update"], inner.Calls);
        Assert.Empty(gate.Calls);
    }

    // Test kind: collaboration test.
    [Fact]
    public void DecoratorPassesRefineThroughWithoutCallingGate()
    {
        // Arrange
        var inner = new RecordingWritePort();
        var gate = new RecordingMutationGate();
        var port = new MutationBoardWritePort(inner, gate);

        // Act
        _ = port.Refine("T-1", true, "a", new UpdateTaskRequest());

        // Assert
        Assert.Equal(["refine"], inner.Calls);
        Assert.Empty(gate.Calls);
    }

    // Test kind: collaboration test.
    [Fact]
    public void DecoratorPassesClaimNextThroughWithoutCallingGate()
    {
        // Arrange
        var inner = new RecordingWritePort();
        var gate = new RecordingMutationGate();
        var port = new MutationBoardWritePort(inner, gate);

        // Act
        _ = port.ClaimNext("o", null, null);

        // Assert
        Assert.Equal(["claimnext"], inner.Calls);
        Assert.Empty(gate.Calls);
    }

    // Test kind: collaboration test.
    [Fact]
    public void DecoratorPassesClaimThroughWithoutCallingGate()
    {
        // Arrange
        var inner = new RecordingWritePort();
        var gate = new RecordingMutationGate();
        var port = new MutationBoardWritePort(inner, gate);

        // Act
        _ = port.Claim("T-1", "o", null, null);

        // Assert
        Assert.Equal(["claim"], inner.Calls);
        Assert.Empty(gate.Calls);
    }

    // Test kind: collaboration test.
    [Fact]
    public void DecoratorPassesFinishThroughWithoutCallingGate()
    {
        // Arrange
        var inner = new RecordingWritePort();
        var gate = new RecordingMutationGate();
        var port = new MutationBoardWritePort(inner, gate);

        // Act
        _ = port.Finish("T-1", "s", null, false);

        // Assert
        Assert.Equal(["finish"], inner.Calls);
        Assert.Empty(gate.Calls);
    }

    // Test kind: collaboration test.
    [Fact]
    public void DecoratorPassesArchiveThroughWithoutCallingGate()
    {
        // Arrange
        var inner = new RecordingWritePort();
        var gate = new RecordingMutationGate();
        var port = new MutationBoardWritePort(inner, gate);

        // Act
        _ = port.Archive("T-1", "r", "a");

        // Assert
        Assert.Equal(["archive"], inner.Calls);
        Assert.Empty(gate.Calls);
    }

    // Test kind: collaboration test.
    [Fact]
    public void DecoratorPassesBlockThroughWithoutCallingGate()
    {
        // Arrange
        var inner = new RecordingWritePort();
        var gate = new RecordingMutationGate();
        var port = new MutationBoardWritePort(inner, gate);

        // Act
        _ = port.Block("T-1", "r", "a");

        // Assert
        Assert.Equal(["block"], inner.Calls);
        Assert.Empty(gate.Calls);
    }

    // ------------------------------------------------------------ contract: diff

    // Test kind: contract test over the git diff adapter and a fake git.
    [Fact]
    public void DiffAdapterRunsUnifiedZeroDiffAgainstBaseAndPinnedHead()
    {
        // Arrange
        var git = new FakeGit(new GitResult(
            0,
            "diff --git a/src/A.cs b/src/A.cs\n+++ b/src/A.cs\n@@ -0,0 +4 @@\n+var x = a < b;\n",
            string.Empty));
        var source = new GitMutationDiffSource(git, "root", () => "origin/main");

        // Act
        IReadOnlyList<MutationFileLines>? files = source.AddedLines("T-1", "abc123");

        // Assert
        MutationLine line = Assert.Single(Assert.Single(files!).Lines);
        Assert.Equal(4, line.Number);
        Assert.Equal("var x = a < b;", line.Text);
        Assert.Equal(
            ["-c", "core.quotepath=off", "diff", "--unified=0", "--no-color", "--no-ext-diff", "origin/main...abc123"],
            git.Arguments);
        Assert.Equal("root", git.Root);
    }

    // Test kind: contract test over the git head adapter and a fake git.
    [Fact]
    public void DiffAdapterResolvesTaskBranchCommitWhenNoHeadIsSupplied()
    {
        // Arrange
        var git = new FakeGit(new GitResult(0, "abc123\n", string.Empty));
        var source = new GitMutationDiffSource(git, "root", () => "main");

        // Act
        var head = source.ResolveHead("T-1", null);

        // Assert
        Assert.Equal("abc123", head);
        Assert.Equal("root", git.Root);
        Assert.Equal(
            ["rev-parse", "--verify", "--quiet", "refs/heads/fleet/T-1^{commit}"],
            git.Arguments);
    }

    // Test kind: contract test over the git head adapter and a fake git.
    [Fact]
    public void DiffAdapterResolveHeadAcceptsMatchingSuppliedHead()
    {
        // Arrange
        var git = new FakeGit(new GitResult(0, " abc123 \n", string.Empty));
        var source = new GitMutationDiffSource(git, "root", () => "main");

        // Act
        var head = source.ResolveHead("T-1", "abc123");

        // Assert
        Assert.Equal("abc123", head);
    }

    // Test kind: contract test over the git head adapter and a fake git.
    [Fact]
    public void DiffAdapterResolveHeadRejectsMismatchedSuppliedHead()
    {
        // Arrange
        var git = new FakeGit(new GitResult(0, "abc123\n", string.Empty));
        var source = new GitMutationDiffSource(git, "root", () => "main");

        // Act
        var head = source.ResolveHead("T-1", "def456");

        // Assert
        Assert.Null(head);
    }

    // Test kind: contract test over the git head adapter and a fake git.
    [Fact]
    public void DiffAdapterResolveHeadReturnsNullWhenTaskBranchIsMissing()
    {
        // Arrange
        var git = new FakeGit(new GitResult(128, string.Empty, "missing"));
        var source = new GitMutationDiffSource(git, "root", () => "main");

        // Act
        var head = source.ResolveHead("T-1", null);

        // Assert
        Assert.Null(head);
    }

    // Test kind: contract test over the git head adapter and a fake git.
    [Fact]
    public void DiffAdapterResolveHeadReturnsNullWhenResolvedOutputIsBlank()
    {
        // Arrange
        var git = new FakeGit(new GitResult(0, "  \n", string.Empty));
        var source = new GitMutationDiffSource(git, "root", () => "main");

        // Act
        var head = source.ResolveHead("T-1", null);

        // Assert
        Assert.Null(head);
    }

    // Test kind: contract test over the git diff adapter and a fake git.
    [Fact]
    public void DiffAdapterReturnsNullWhenGitFails()
    {
        // Arrange
        var source = new GitMutationDiffSource(
            new FakeGit(new GitResult(128, string.Empty, "bad ref")),
            "root",
            () => "main");

        // Act
        IReadOnlyList<MutationFileLines>? files = source.AddedLines("T-1", "abc123");

        // Assert
        Assert.Null(files);
    }

    // Test kind: contract test over the git diff adapter and a fake git.
    [Fact]
    public void DiffAdapterReturnsNullWhenDiffExceedsTheCap()
    {
        // Arrange
        var source = new GitMutationDiffSource(
            new FakeGit(new GitResult(0, "0123456789", string.Empty)),
            "root",
            () => "main",
            5);

        // Act
        IReadOnlyList<MutationFileLines>? files = source.AddedLines("T-1", "abc123");

        // Assert
        Assert.Null(files);
    }

    // ------------------------------------------------------------ contract: test map

    // Test kind: contract test over the git test-map adapter and a fake git.
    [Fact]
    public void MapAdapterListsTestTreeReadsEachFileAndDeduplicatesMatches()
    {
        // Arrange
        var git = new FakeGit(
            new GitResult(
                0,
                "tests/OcFleet.Tests/AttemptBudgetTests.cs\n\ntests/OcFleet.Tests/Extra.cs\nREADME.md\n",
                string.Empty),
            new GitResult(
                0,
                "namespace FixtureTests;\npublic sealed class AttemptBudgetTests { }\n",
                string.Empty),
            new GitResult(
                0,
                "namespace FixtureTests;\npublic sealed partial class AttemptBudgetTests { }\npublic sealed class AttemptBudgetCoverageTests { }\n",
                string.Empty));
        var map = new GitMutationTestMap(git, "root");

        // Act
        IReadOnlyList<string>? names = map.MappedTests("abc123", "src/AttemptBudget.cs");

        // Assert
        Assert.Equal(
            ["FixtureTests.AttemptBudgetTests.", "FixtureTests.AttemptBudgetCoverageTests."],
            names);
        Assert.Equal(3, git.Calls.Count);
        Assert.Equal(
            ["ls-tree", "-r", "--name-only", "abc123", "--", "tests/OcFleet.Tests"],
            git.Calls[0].Arguments);
        Assert.Equal(
            ["show", "abc123:tests/OcFleet.Tests/AttemptBudgetTests.cs"],
            git.Calls[1].Arguments);
        Assert.Equal(
            ["show", "abc123:tests/OcFleet.Tests/Extra.cs"],
            git.Calls[2].Arguments);
    }

    // Test kind: contract test over the git test-map adapter and a fake git.
    [Fact]
    public void MapAdapterReturnsNullWhenTestTreeListingFails()
    {
        // Arrange
        var map = new GitMutationTestMap(
            new FakeGit(new GitResult(128, string.Empty, "bad tree")),
            "root");

        // Act
        IReadOnlyList<string>? names = map.MappedTests("abc123", "src/A.cs");

        // Assert
        Assert.Null(names);
    }

    // Test kind: contract test over the git test-map adapter and a fake git.
    [Fact]
    public void MapAdapterReturnsNullWhenTestFileReadFails()
    {
        // Arrange
        var git = new FakeGit(
            new GitResult(0, "tests/OcFleet.Tests/ATests.cs\n", string.Empty),
            new GitResult(128, string.Empty, "bad blob"));
        var map = new GitMutationTestMap(git, "root");

        // Act
        IReadOnlyList<string>? names = map.MappedTests("abc123", "src/A.cs");

        // Assert
        Assert.Null(names);
    }

    // Test kind: contract test over the git test-map adapter and a fake git.
    [Fact]
    public void MapAdapterDoesNotMapRootGateTestsFromGateStem()
    {
        // Arrange
        var git = new FakeGit(
            new GitResult(0, "tests/OcFleet.Tests/GateTests.cs\n", string.Empty),
            new GitResult(
                0,
                "namespace OcFleet.Tests;\npublic sealed class RootGateTests { }\npublic sealed class GateTests { }\n",
                string.Empty));
        var map = new GitMutationTestMap(git, "root");

        // Act
        IReadOnlyList<string>? names = map.MappedTests("abc123", "src/Gate.cs");

        // Assert
        Assert.Equal(["OcFleet.Tests.GateTests."], names);
    }

    // ------------------------------------------------------------ contract: fixture

    // Test kind: contract test over the worktree fixture and a fake git.
    [Fact]
    public void WorktreeFixtureCreatesDetachedWorktreeAtPinnedHead()
    {
        // Arrange
        var git = new FakeGit();
        var files = new RecordingFileSystem();
        var port = new GitWorktreeMutationFixture(git, files, "repo");

        // Act
        using IMutationFixture fixture = port.Create("T-1", "abc123");

        // Assert
        (string Root, string[] Arguments) call = Assert.Single(git.Calls);
        Assert.Equal("repo", call.Root);
        Assert.Equal(["worktree", "add", "--detach", fixture.Root, "abc123"], call.Arguments);
    }

    // Test kind: contract test over the worktree fixture and a fake git.
    [Fact]
    public void WorktreeFixtureThrowsWhenGitWorktreeAddFails()
    {
        // Arrange
        var git = new FakeGit(new GitResult(128, string.Empty, "bad commit"));
        var port = new GitWorktreeMutationFixture(git, new RecordingFileSystem(), "repo");

        // Act
        FleetException error = Assert.Throws<FleetException>(() => port.Create("T-1", "head"));

        // Assert
        Assert.Equal(GitWorktreeMutationFixture.FailureCode, error.Code);
        Assert.Contains("bad commit", error.Message, StringComparison.Ordinal);
        Assert.Equal(["worktree", "prune"], git.Calls[1].Arguments);
    }

    // Test kind: contract test over the worktree fixture and a fake git.
    [Fact]
    public void WorktreeFixtureApplyReplacesOnlyTheSelectedLine()
    {
        // Arrange
        var git = new FakeGit();
        var files = new RecordingFileSystem();
        var port = new GitWorktreeMutationFixture(git, files, "repo");
        using IMutationFixture fixture = port.Create("T-1", "head");
        var path = WriteFixtureFile(fixture.Root, "src/A.cs", "line one\nline two\nline three\n");
        try
        {
            // Act
            fixture.Apply("src/A.cs", 2, "changed two");

            // Assert
            Assert.Equal("line one\nchanged two\nline three\n", File.ReadAllText(path));
        }
        finally
        {
            DeleteFixtureRoot(fixture.Root);
        }
    }

    // Test kind: contract test over the worktree fixture and a fake git.
    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public void WorktreeFixtureApplyRejectsAnOutOfRangeLine(int lineNumber)
    {
        // Arrange
        var git = new FakeGit();
        var files = new RecordingFileSystem();
        var port = new GitWorktreeMutationFixture(git, files, "repo");
        using IMutationFixture fixture = port.Create("T-1", "head");
        var path = WriteFixtureFile(fixture.Root, "src/A.cs", "line one\nline two");
        try
        {
            // Act
            FleetException error = Assert.Throws<FleetException>(() => fixture.Apply("src/A.cs", lineNumber, "changed"));

            // Assert
            Assert.Equal(GitWorktreeMutationFixture.FailureCode, error.Code);
            Assert.Equal("line one\nline two", File.ReadAllText(path));
        }
        finally
        {
            DeleteFixtureRoot(fixture.Root);
        }
    }

    // Test kind: contract test over the worktree fixture and a fake git.
    [Fact]
    public void WorktreeFixtureRestoreRestoresTheOriginalLine()
    {
        // Arrange
        var git = new FakeGit();
        var files = new RecordingFileSystem();
        var port = new GitWorktreeMutationFixture(git, files, "repo");
        using IMutationFixture fixture = port.Create("T-1", "head");
        var path = WriteFixtureFile(fixture.Root, "src/A.cs", "line one\nline two\n");
        try
        {
            fixture.Apply("src/A.cs", 2, "changed two");

            // Act
            fixture.Restore();

            // Assert
            Assert.Equal("line one\nline two\n", File.ReadAllText(path));
        }
        finally
        {
            DeleteFixtureRoot(fixture.Root);
        }
    }

    // Test kind: contract test over the worktree fixture and a fake git.
    [Fact]
    public void WorktreeFixtureRestoreWithoutApplyIsANoOp()
    {
        // Arrange
        var git = new FakeGit();
        var files = new RecordingFileSystem();
        var port = new GitWorktreeMutationFixture(git, files, "repo");
        using IMutationFixture fixture = port.Create("T-1", "head");

        // Act
        Exception exception = Record.Exception(fixture.Restore);

        // Assert
        Assert.Null(exception);
    }

    // Test kind: contract test over the worktree fixture and a fake git.
    [Fact]
    public void WorktreeFixtureDisposeRemovesTheWorktree()
    {
        // Arrange
        var git = new FakeGit();
        var files = new RecordingFileSystem();
        var port = new GitWorktreeMutationFixture(git, files, "repo");
        IMutationFixture fixture = port.Create("T-1", "head");

        // Act
        fixture.Dispose();

        // Assert
        Assert.Equal(2, git.Calls.Count);
        Assert.Equal(["worktree", "remove", "--force", fixture.Root], git.Calls[1].Arguments);
    }

    // Test kind: contract test over the worktree fixture and a fake git.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WorktreeFixtureDisposeFailsAndPrunesWhenGitRemoveFails(bool directoryExists)
    {
        // Arrange
        var git = new FakeGit(
            new GitResult(0, string.Empty, string.Empty),
            new GitResult(1, string.Empty, "remove failed"));
        var files = new RecordingFileSystem();
        var port = new GitWorktreeMutationFixture(git, files, "repo");
        IMutationFixture fixture = port.Create("T-1", "head");
        if (directoryExists)
        {
            Directory.CreateDirectory(fixture.Root);
        }

        // Act
        FleetException error = Assert.Throws<FleetException>(fixture.Dispose);

        // Assert
        Assert.Equal(GitWorktreeMutationFixture.FailureCode, error.Code);
        Assert.Contains("remove failed", error.Message, StringComparison.Ordinal);
        Assert.Equal(
            ["worktree", "add", "--detach", fixture.Root, "head"],
            git.Calls[0].Arguments);
        Assert.Equal(["worktree", "remove", "--force", fixture.Root], git.Calls[1].Arguments);
        Assert.Equal(["worktree", "prune"], git.Calls[2].Arguments);
        Assert.False(Directory.Exists(fixture.Root));
    }

    // Test kind: contract test over the worktree fixture and a fake git.
    [Fact]
    public void WorktreeFixtureDisposeDeletesDirectoryBeforePruningRegistration()
    {
        // Arrange
        var git = new FakeGit(
            new GitResult(0, string.Empty, string.Empty),
            new GitResult(1, string.Empty, "remove failed"));
        var files = new RecordingFileSystem();
        var port = new GitWorktreeMutationFixture(git, files, "repo");
        IMutationFixture fixture = port.Create("T-1", "head");
        Directory.CreateDirectory(fixture.Root);
        var deletedBeforePrune = false;
        git.OnRun = arguments =>
        {
            if (arguments.SequenceEqual(["worktree", "prune"]))
            {
                deletedBeforePrune = files.Calls.Contains($"delete-directory:{fixture.Root}");
            }
        };

        // Act
        _ = Assert.Throws<FleetException>(fixture.Dispose);

        // Assert
        Assert.True(deletedBeforePrune);
        Assert.Contains($"delete-directory:{fixture.Root}", files.Calls);
    }

    // ------------------------------------------------------------ contract: dotnet

    // Test kind: contract test over the dotnet process adapter and a fake runner.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DotnetTestProcessChecksAvailability(bool available)
    {
        // Arrange
        var runner = new RecordingProcessRunner();
        if (!available)
        {
            runner.Missing("dotnet");
        }

        var process = new DotnetMutationTestProcess(runner);

        // Act
        var result = process.Available();

        // Assert
        Assert.Equal(available, result);
    }

    // Test kind: contract test over the dotnet process adapter and a fake runner.
    [Fact]
    public void DotnetTestProcessRunsFixedBuildArgumentsWithoutShell()
    {
        // Arrange
        var runner = new RecordingProcessRunner(new ProcessResult(0, string.Empty, string.Empty));
        var process = new DotnetMutationTestProcess(runner);

        // Act
        MutationProcessResult result = process.Build("fixture-root", 180_000);

        // Assert
        Assert.Equal(new MutationProcessResult(0, false), result);
        ProcessRunCall call = Assert.Single(runner.RunCalls);
        Assert.Equal("dotnet", call.FileName);
        Assert.Equal(["build", "tests/OcFleet.Tests/OcFleet.Tests.csproj", "-c", "Release"], call.Arguments);
        Assert.Equal("fixture-root", call.WorkingDirectory);
        Assert.Equal(180_000, call.TimeoutMilliseconds);
        Assert.Empty(runner.ShellCalls);
    }

    // Test kind: contract test over the dotnet process adapter and a fake runner.
    [Fact]
    public void DotnetTestProcessRunsFixedFilteredTestArgumentsWithoutShell()
    {
        // Arrange
        var runner = new RecordingProcessRunner(new ProcessResult(-1, string.Empty, string.Empty, TimedOut: true));
        var process = new DotnetMutationTestProcess(runner);

        // Act
        MutationProcessResult result = process.Test("fixture-root", "FullyQualifiedName~Tests.A", 60_000);

        // Assert
        Assert.Equal(new MutationProcessResult(-1, true), result);
        ProcessRunCall call = Assert.Single(runner.RunCalls);
        Assert.Equal("dotnet", call.FileName);
        Assert.Equal(
            ["test", "tests/OcFleet.Tests/OcFleet.Tests.csproj", "-c", "Release", "--no-build",
             "--filter", "FullyQualifiedName~Tests.A", "--", "RunConfiguration.TreatNoTestsAsError=true"],
            call.Arguments);
        Assert.Equal("fixture-root", call.WorkingDirectory);
        Assert.Equal(60_000, call.TimeoutMilliseconds);
        Assert.Empty(runner.ShellCalls);
    }

    // ------------------------------------------------------------ helpers

    private static MutationFileLines DiffFile(string path, params (int Number, string Text)[] lines) =>
        new(path, [.. lines.Select(line => new MutationLine(line.Number, line.Text))]);

    private static void AssertNoMutations(MutationSelection selection)
    {
        Assert.Empty(selection.Mutants);
        Assert.Empty(selection.Files);
    }

    private static string WriteFixtureFile(string root, string relativePath, string content)
    {
        var path = Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    private static void DeleteFixtureRoot(string root)
    {
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "OcFleet.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("could not locate OcFleet.slnx");
    }

    private sealed class Harness
    {
        public Harness(
            MutationGateMode mode,
            IReadOnlyList<MutationFileLines>? files,
            IMutationFixturePort? fixturePort = null)
        {
            Clock = TestClocks.Fixed("2026-01-01T00:00:00Z");
            Source = new FakeSource(mode);
            Diffs = new FakeDiffs(files);
            Map = new FakeTestMap();
            Fixtures = new FakeFixturePort();
            Process = new FakeTestProcess(Clock);
            Reporter = new FakeReporter();
            Gate = new MutationGate(Source, Diffs, Map, fixturePort ?? Fixtures, Process, Reporter, Clock);
        }

        public TestClock Clock { get; }

        public FakeSource Source { get; }

        public FakeDiffs Diffs { get; }

        public FakeTestMap Map { get; }

        public FakeFixturePort Fixtures { get; }

        public FakeTestProcess Process { get; }

        public FakeReporter Reporter { get; }

        public MutationGate Gate { get; }
    }

    private sealed class FakeSource(MutationGateMode mode) : IMutationGateSource
    {
        public int Reads { get; private set; }

        public MutationGateMode Mode()
        {
            Reads++;
            return mode;
        }
    }

    private sealed class FakeDiffs(IReadOnlyList<MutationFileLines>? files) : IMutationDiffSource
    {
        public string? ResolvedHead { get; set; } = "abc123";

        public string? SuppliedHead { get; private set; }

        public string? LastHead { get; private set; }

        public int Reads { get; private set; }

        public int HeadReads { get; private set; }

        public string? ResolveHead(string taskId, string? suppliedHead)
        {
            HeadReads++;
            SuppliedHead = suppliedHead;
            return ResolvedHead;
        }

        public IReadOnlyList<MutationFileLines>? AddedLines(string taskId, string head)
        {
            Reads++;
            LastHead = head;
            return files;
        }
    }

    private sealed class FakeTestMap : IMutationTestMap
    {
        public Dictionary<string, IReadOnlyList<string>?> Results { get; } = [with(StringComparer.Ordinal)];

        public List<(string Sha, string File)> Calls { get; } = [];

        public IReadOnlyList<string>? MappedTests(string sha, string file)
        {
            Calls.Add((sha, file));
            if (Results.TryGetValue(file, out IReadOnlyList<string>? names))
            {
                return names;
            }

            var name = file[(file.LastIndexOf('/') + 1)..].Split('.')[0];
            return [$"Tests.{name}Tests."];
        }
    }

    private sealed class FakeFixturePort : IMutationFixturePort
    {
        public FakeFixture Fixture { get; } = new();

        public Exception? CreateException { get; set; }

        public int Creates { get; private set; }

        public string? CreatedTaskId { get; private set; }

        public string? CreatedHead { get; private set; }

        public IMutationFixture Create(string taskId, string head)
        {
            Creates++;
            CreatedTaskId = taskId;
            CreatedHead = head;
            if (CreateException is not null)
            {
                throw CreateException;
            }

            return Fixture;
        }
    }

    private sealed class FakeFixture : IMutationFixture
    {
        public string Root => "fixture-root";

        public Exception? ApplyException { get; set; }

        public Exception? RestoreException { get; set; }

        public List<(string File, int Line, string Text)> Applied { get; } = [];

        public int Restores { get; private set; }

        public int Disposes { get; private set; }

        public void Apply(string file, int lineNumber, string line)
        {
            if (ApplyException is not null)
            {
                throw ApplyException;
            }

            Applied.Add((file, lineNumber, line));
        }

        public void Restore()
        {
            Restores++;
            if (RestoreException is not null)
            {
                throw RestoreException;
            }
        }

        public void Dispose()
        {
            Disposes++;
        }
    }

    private sealed class FakeTestProcess(TestClock clock) : IMutationTestProcess
    {
        public bool AvailableResult { get; set; } = true;

        public int AvailableCalls { get; private set; }

        public Queue<MutationProcessResult> BuildResults { get; } = new();

        public Queue<MutationProcessResult> TestResults { get; } = new();

        public List<MutationProcessCall> Calls { get; } = [];

        public TimeSpan AdvancePerCall { get; set; }

        public bool Available()
        {
            AvailableCalls++;
            return AvailableResult;
        }

        public MutationProcessResult Build(string root, int timeoutMilliseconds) =>
            Run("build", root, string.Empty, timeoutMilliseconds, BuildResults);

        public MutationProcessResult Test(string root, string filter, int timeoutMilliseconds) =>
            Run("test", root, filter, timeoutMilliseconds, TestResults);

        private MutationProcessResult Run(
            string kind,
            string root,
            string filter,
            int timeoutMilliseconds,
            Queue<MutationProcessResult> results)
        {
            Calls.Add(new MutationProcessCall(kind, root, filter, timeoutMilliseconds));
            if (AdvancePerCall > TimeSpan.Zero)
            {
                clock.Advance(AdvancePerCall);
            }

            return results.Count > 0 ? results.Dequeue() : new MutationProcessResult(0, false);
        }
    }

    private sealed record MutationProcessCall(
        string Kind,
        string Root,
        string Filter,
        int TimeoutMilliseconds);

    private sealed class FakeReporter : IMutationGateReporter
    {
        public List<(string TaskId, MutationGateReport Report)> Calls { get; } = [];

        public void Report(string taskId, MutationGateReport report) => Calls.Add((taskId, report));
    }

    private sealed class RecordingMutationGate : IMutationGate
    {
        public Exception? Error { get; set; }

        public List<(string TaskId, string? Head)> Calls { get; } = [];

        public MutationGateReport? Check(string taskId, string? head)
        {
            Calls.Add((taskId, head));
            if (Error is not null)
            {
                throw Error;
            }

            return null;
        }
    }

    private sealed class RecordingWritePort : IBoardWritePort
    {
        public List<string> Calls { get; } = [];

        public SubmitCall? LastSubmit { get; private set; }

        public FleetTask AddTask(AddTaskRequest request) => Record("add");

        public FleetTask UpdateTask(string taskId, UpdateTaskRequest request) => Record("update");

        public FleetTask Refine(string taskId, bool ready, string actor, UpdateTaskRequest changes) => Record("refine");

        public FleetTask? ClaimNext(string owner, string? session, int? leaseMinutes) => Record("claimnext");

        public FleetTask Claim(string taskId, string owner, string? session, int? leaseMinutes) => Record("claim");

        public FleetTask Submit(string taskId, string summary, string? head, string evidence, IReadOnlyList<string> tests)
        {
            Calls.Add("submit");
            LastSubmit = new SubmitCall(taskId, summary, head, evidence, [.. tests]);
            return Task();
        }

        public FleetTask Finish(string taskId, string summary, string? degradedReview, bool force) => Record("finish");

        public FleetTask Archive(string taskId, string reason, string actor) => Record("archive");

        public FleetTask Block(string taskId, string reason, string actor) => Record("block");

        private FleetTask Record(string call)
        {
            Calls.Add(call);
            return Task();
        }

        private static FleetTask Task() => new()
        {
            Id = "T-1",
            Title = "Task",
            Status = TaskStatus.Doing,
            Priority = 50,
            Size = TaskSize.S,
            Risk = TaskRisk.Standard,
            ReviewCount = 1,
            VerifyRequired = false,
            Iteration = 1,
            Acceptance = "done",
            Touches = [],
            Tags = [],
            CreatedAt = "2026-01-01T00:00:00Z",
            UpdatedAt = "2026-01-01T00:00:00Z",
        };
    }

    private sealed record SubmitCall(
        string TaskId,
        string Summary,
        string? Head,
        string Evidence,
        IReadOnlyList<string> Tests);

    private sealed class FakeGit(params GitResult[] results) : IGit
    {
        private readonly Queue<GitResult> _results = new(results);

        public List<(string Root, string[] Arguments)> Calls { get; } = [];

        public string Root { get; private set; } = string.Empty;

        public string[] Arguments { get; private set; } = [];

        public Action<string[]>? OnRun { get; set; }

        public GitResult Run(string root, params string[] arguments)
        {
            Root = root;
            Arguments = arguments;
            Calls.Add((root, arguments));
            OnRun?.Invoke(arguments);
            return _results.Count > 0 ? _results.Dequeue() : new GitResult(0, string.Empty, string.Empty);
        }

        public string? Out(string root, IReadOnlyList<string> arguments, string? fallback = null) => fallback;

        public bool BranchExists(string root, string branch) => false;

        public bool RefExists(string root, string reference) => false;

        public string? CurrentBranch(string root) => null;

        public bool IsInsideWorkTree(string root) => false;

        public PathListing ListPaths(string root, int sampleLimit = 0, int timeoutMilliseconds = 60_000) =>
            new(0, []);
    }
}
