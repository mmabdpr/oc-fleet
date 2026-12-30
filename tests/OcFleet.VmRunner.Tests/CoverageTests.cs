using System.Text;


namespace OcFleet.VmRunner.Tests;

public sealed class CoverageTests
{
    // Test kind: contract test for the Cobertura coverage checker.
    [Fact]
    public void CoverageCheckerAcceptsFullReportsForAllExpectedPackages()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        WriteReport(workspace, "report.cobertura.xml", AllPackages());
        using var output = new StringWriter();
        using var error = new StringWriter();

        // Act
        var exit = CoverageChecker.Run(workspace.Root, output, error);

        // Assert
        Assert.Equal(0, exit);
        Assert.Contains("Coverage reports: 1", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("Coverage is 100%", output.ToString(), StringComparison.Ordinal);
        Assert.Equal(string.Empty, error.ToString());
    }

    // Test kind: state-based unit test for generated-code exclusions.
    [Fact]
    public void CoverageCheckerSkipsOnlyDocumentedGeneratedCode()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var extraClasses =
            FullClass("Generated1", "src/CompiledModels/Model.cs")
            + FullClass("Generated2", "src/obj/Model.cs")
            + FullClass("Generated3", "obj/Model.cs")
            + FullClass("HandWritten", "src/MyCompiledModels/Foo.cs")
            + FullClass("HandWritten2", "CompiledModels");
        var reports = AllPackages() + Package("Extra", "1", "1", extraClasses);
        WriteReport(workspace, "report.cobertura.xml", reports);
        using var output = new StringWriter();
        using var error = new StringWriter();

        // Act
        var exit = CoverageChecker.Run(workspace.Root, output, error);

        // Assert
        Assert.Equal(0, exit);
        Assert.Contains("Extra", output.ToString(), StringComparison.Ordinal);
        Assert.Equal(string.Empty, error.ToString());
    }

    // Test kind: state-based unit test for generated-only package skipping.
    [Fact]
    public void CoverageCheckerSkipsDeclaredRatesForPackagesWithOnlyGeneratedClasses()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var extra = Package("GeneratedPackage", "0", "0", FullClass("Generated", "src/CompiledModels/Model.cs"));
        WriteReport(workspace, "report.cobertura.xml", AllPackages() + extra);
        using var output = new StringWriter();
        using var error = new StringWriter();

        // Act
        var exit = CoverageChecker.Run(workspace.Root, output, error);

        // Assert
        Assert.Equal(0, exit);
        Assert.Equal(string.Empty, error.ToString());
    }

    // Test kind: state-based unit test for the required guest ownership probe assembly.
    [Fact]
    public void CoverageCheckerFailsWhenProbeAssemblyIsMissing()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var packages = string.Concat(CoverageChecker.ExpectedPackages
            .Where(name => name != "OcFleet.VmRunner.ReapProbe")
            .Select(FullPackage));

        WriteReport(workspace, "report.cobertura.xml", packages);
        using var output = new StringWriter();
        using var error = new StringWriter();

        // Act
        var exit = CoverageChecker.Run(workspace.Root, output, error);

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains(
            "expected package OcFleet.VmRunner.ReapProbe missing from coverage reports",
            error.ToString(),
            StringComparison.Ordinal);
    }

    // Test kind: state-based unit test for package aggregation across reports.
    [Fact]
    public void CoverageCheckerMergesMultipleReportsForTheSamePackage()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        WriteReport(workspace, "one.cobertura.xml", AllPackages());
        WriteReport(workspace, "nested/two.cobertura.xml", Package("OcFleet.VmRunner", "1", "1", FullClass("ExtraClass", "src/Extra.cs")));
        using var output = new StringWriter();
        using var error = new StringWriter();

        // Act
        var exit = CoverageChecker.Run(workspace.Root, output, error);

        // Assert
        Assert.Equal(0, exit);
        Assert.Contains("Coverage reports: 2", output.ToString(), StringComparison.Ordinal);
        Assert.Equal(string.Empty, error.ToString());
    }

    // Test kind: state-based unit test.
    [Fact]
    public void CoverageCheckerFailsWhenNoReportsExist()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        using var output = new StringWriter();
        using var error = new StringWriter();

        // Act
        var exit = CoverageChecker.Run(workspace.PathFor("missing"), output, error);

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains("no *.cobertura.xml reports found", error.ToString(), StringComparison.Ordinal);
        Assert.Equal(string.Empty, output.ToString());
    }

    // Test kind: state-based unit test.
    [Fact]
    public void CoverageCheckerFailsWhenDirectoryContainsNoReports()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        using var output = new StringWriter();
        using var error = new StringWriter();

        // Act
        var exit = CoverageChecker.Run(workspace.Root, output, error);

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains("no *.cobertura.xml reports found", error.ToString(), StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void CoverageCheckerFailsWhenReportHasNoPackagesOrClasses()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        WriteReport(workspace, "empty.cobertura.xml", "");
        using var output = new StringWriter();
        using var error = new StringWriter();

        // Act
        var exit = CoverageChecker.Run(workspace.Root, output, error);

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains("no packages or classes parsed", error.ToString(), StringComparison.Ordinal);
        Assert.Contains("expected package OcFleet.Core missing", error.ToString(), StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void CoverageCheckerFailsWhenExpectedPackageIsMissing()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        WriteReport(workspace, "partial.cobertura.xml", Package("OcFleet.VmRunner", "1", "1", FullClass("C", "src/C.cs")));
        using var output = new StringWriter();
        using var error = new StringWriter();

        // Act
        var exit = CoverageChecker.Run(workspace.Root, output, error);

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains("expected package OcFleet.Core missing", error.ToString(), StringComparison.Ordinal);
        Assert.Contains("measured: OcFleet.VmRunner", error.ToString(), StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void CoverageCheckerReportsUnparseableAndUnreadableReports()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        File.WriteAllText(workspace.PathFor("broken.cobertura.xml"), "<coverage>");
        var unreadable = workspace.PathFor("unreadable.cobertura.xml");
        File.WriteAllText(unreadable, "<coverage/>");
        File.SetUnixFileMode(unreadable, UnixFileMode.None);
        using var output = new StringWriter();
        using var error = new StringWriter();

        // Act
        var exit = CoverageChecker.Run(workspace.Root, output, error);

        // Assert
        try
        {
            Assert.Equal(1, exit);
            Assert.Contains("cannot parse", error.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            File.SetUnixFileMode(unreadable, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    // Test kind: state-based unit test for line, branch, method, and declared-rate failures.
    [Fact]
    public void CoverageCheckerReportsEveryCoverageFailure()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        const string failingClass = """
            <class name="C" filename="src/C.cs" line-rate="0.5" branch-rate="bad">
              <methods>
                <method name="M" line-rate="0.5" branch-rate="missing">
                  <lines>
                    <line number="1" hits="0" branch="true" condition-coverage="0% (0/2)"/>
                  </lines>
                </method>
                <method name="NoLines" line-rate="1" branch-rate="1"><lines/></method>
              </methods>
              <lines>
                <line number="1" hits="0" branch="true" condition-coverage="0% (0/2)"/>
                <line number="2" hits="1" branch="true" condition-coverage="bogus"/>
              </lines>
            </class>
            """;
        var packages = string.Empty;
        foreach (var name in CoverageChecker.ExpectedPackages)
        {
            packages += name == "OcFleet.VmRunner"
                ? Package(name, "0.5", "bad", failingClass)
                : FullPackage(name);
        }

        WriteReport(workspace, "report.cobertura.xml", packages);
        using var output = new StringWriter();
        using var error = new StringWriter();

        // Act
        var exit = CoverageChecker.Run(workspace.Root, output, error);

        // Assert
        Assert.Equal(1, exit);
        var text = error.ToString();
        Assert.Contains("package OcFleet.VmRunner: declared line-rate=0.5; declared branch-rate=bad", text, StringComparison.Ordinal);
        Assert.Contains("class C (src/C.cs): line coverage 1/2; branch coverage 0/3; declared line-rate=0.5; declared branch-rate=bad", text, StringComparison.Ordinal);
        Assert.Contains("method C.M (src/C.cs): uncovered line(s): 1; branch coverage 0/2; declared line-rate=0.5; declared branch-rate=missing", text, StringComparison.Ordinal);
        Assert.Contains("package OcFleet.VmRunner: line coverage", text, StringComparison.Ordinal);
        Assert.Contains("branch coverage", text, StringComparison.Ordinal);
    }

    // Test kind: state-based unit test for missing declared rates and zero-line metrics.
    [Fact]
    public void CoverageCheckerReportsMissingRatesAndZeroMetricPackages()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        const string zeroClass = """
            <class name="Zero" filename="src/Zero.cs">
              <methods/>
              <lines/>
            </class>
            """;
        var packages = string.Empty;
        foreach (var name in CoverageChecker.ExpectedPackages)
        {
            packages += name == "OcFleet.VmRunner"
                ? Package(name, null, null, zeroClass)
                : FullPackage(name);
        }

        WriteReport(workspace, "report.cobertura.xml", packages);
        using var output = new StringWriter();
        using var error = new StringWriter();

        // Act
        var exit = CoverageChecker.Run(workspace.Root, output, error);

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains("class Zero (src/Zero.cs): declared line-rate=missing; declared branch-rate=missing", error.ToString(), StringComparison.Ordinal);
        Assert.Contains("package OcFleet.VmRunner: declared line-rate=missing; declared branch-rate=missing", error.ToString(), StringComparison.Ordinal);
        Assert.Contains("100.00% (0/0)", output.ToString(), StringComparison.Ordinal);
    }

    // Test kind: state-based unit test for class-only failures with branch-rate below 100.
    [Fact]
    public void CoverageCheckerReportsBranchOnlyFailureAndMethodWithoutLines()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        const string branchClass = """
            <class name="B" filename="src/B.cs" line-rate="1" branch-rate="0.5">
              <methods>
                <method name="M" line-rate="1" branch-rate="1">
                  <lines>
                    <line number="1" hits="1" branch="true" condition-coverage="50% (1/2)"/>
                    <line number="2" hits="1" branch="true"/>
                  </lines>
                </method>
                <method name="Empty" line-rate="1" branch-rate="1"><lines/></method>
              </methods>
              <lines>
                <line number="1" hits="1" branch="true" condition-coverage="50% (1/2)"/>
                <line number="2" hits="1" branch="true"/>
              </lines>
            </class>
            """;
        var packages = string.Empty;
        foreach (var name in CoverageChecker.ExpectedPackages)
        {
            packages += name == "OcFleet.VmRunner"
                ? Package(name, "1", "1", branchClass)
                : FullPackage(name);
        }

        WriteReport(workspace, "report.cobertura.xml", packages);
        using var output = new StringWriter();
        using var error = new StringWriter();

        // Act
        var exit = CoverageChecker.Run(workspace.Root, output, error);

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains("class B (src/B.cs): branch coverage 1/3; declared branch-rate=0.5", error.ToString(), StringComparison.Ordinal);
        Assert.Contains("method B.M (src/B.cs): branch coverage 1/3", error.ToString(), StringComparison.Ordinal);
    }

    // Test kind: state-based unit test for malformed report XML attributes.
    [Fact]
    public void CoverageCheckerUsesDefaultsForMissingAttributes()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        const string bare = """
            <package>
              <classes>
                <class>
                  <methods>
                    <method><lines><line/></lines></method>
                  </methods>
                  <lines><line/></lines>
                </class>
              </classes>
            </package>
            """;
        WriteReport(workspace, "report.cobertura.xml", bare);
        using var output = new StringWriter();
        using var error = new StringWriter();

        // Act
        var exit = CoverageChecker.Run(workspace.Root, output, error);

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains("<unnamed>", error.ToString(), StringComparison.Ordinal);
        Assert.Contains("line coverage 0/1", error.ToString(), StringComparison.Ordinal);
    }

    // Test kind: contract test for TRX total counting.
    [Fact]
    public void TrxCounterSumsTotalsAcrossReportFiles()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        Directory.CreateDirectory(workspace.PathFor("nested"));
        File.WriteAllText(workspace.PathFor("a.trx"), Trx(3));
        File.WriteAllText(workspace.PathFor("nested/b.trx"), Trx(4));
        using var output = new StringWriter();
        using var error = new StringWriter();

        // Act
        var exit = TrxCounter.Count(workspace.Root, output, error);

        // Assert
        Assert.Equal(0, exit);
        Assert.Equal("7", output.ToString().Trim());
        Assert.Equal(string.Empty, error.ToString());
    }

    // Test kind: state-based unit test.
    [Fact]
    public void TrxCounterFailsWhenDirectoryIsMissing()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        using var output = new StringWriter();
        using var error = new StringWriter();

        // Act
        var exit = TrxCounter.Count(workspace.PathFor("missing"), output, error);

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains("no .trx files found", error.ToString(), StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void TrxCounterFailsWhenNoReportsExist()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        using var output = new StringWriter();
        using var error = new StringWriter();

        // Act
        var exit = TrxCounter.Count(workspace.Root, output, error);

        // Assert
        Assert.Equal(1, exit);
        Assert.Contains("no .trx files found", error.ToString(), StringComparison.Ordinal);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void TrxCounterFailsWhenTotalIsZero()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        File.WriteAllText(workspace.PathFor("empty.trx"), Trx(0));
        using var output = new StringWriter();
        using var error = new StringWriter();

        // Act
        var exit = TrxCounter.Count(workspace.Root, output, error);

        // Assert
        Assert.Equal(1, exit);
        Assert.Equal("0", output.ToString().Trim());
    }

    // Test kind: state-based unit test.
    [Theory]
    [InlineData("<TestRun xmlns=\"http://microsoft.com/schemas/VisualStudio/TeamTest/2010\"><ResultSummary><Counters total=\"abc\"/></ResultSummary></TestRun>")]
    [InlineData("<TestRun xmlns=\"http://microsoft.com/schemas/VisualStudio/TeamTest/2010\"><ResultSummary/></TestRun>")]
    [InlineData("<TestRun xmlns=\"http://microsoft.com/schemas/VisualStudio/TeamTest/2010\"><ResultSummary><Counters/></ResultSummary></TestRun>")]
    public void TrxCounterRejectsInvalidCounters(string xml)
    {
        // Arrange
        using var workspace = new TestWorkspace();
        File.WriteAllText(workspace.PathFor("bad.trx"), xml);
        using var output = new StringWriter();
        using var error = new StringWriter();

        // Act
        TrxInvalidException exception = Assert.Throws<TrxInvalidException>(() => TrxCounter.Count(workspace.Root, output, error));

        // Assert
        Assert.Contains("no valid Counters total", exception.Message, StringComparison.Ordinal);
    }

    private static void WriteReport(TestWorkspace workspace, string relative, string packages)
    {
        var path = workspace.PathFor(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, $"<coverage><packages>{packages}</packages></coverage>", new UTF8Encoding(false));
    }

    private static string AllPackages() => string.Concat(CoverageChecker.ExpectedPackages.Select(FullPackage));

    private static string FullPackage(string name) => Package(name, "1", "1", FullClass("C", "src/C.cs"));

    private static string Package(string name, string? lineRate, string? branchRate, string classes)
    {
        var line = lineRate is null ? string.Empty : $" line-rate=\"{lineRate}\"";
        var branch = branchRate is null ? string.Empty : $" branch-rate=\"{branchRate}\"";
        return $"<package name=\"{name}\"{line}{branch}><classes>{classes}</classes></package>";
    }

    private static string FullClass(string name, string filename) =>
        $"<class name=\"{name}\" filename=\"{filename}\" line-rate=\"1\" branch-rate=\"1\">"
        + "<methods><method name=\"M\" line-rate=\"1\" branch-rate=\"1\"><lines>"
        + "<line number=\"1\" hits=\"1\"/><line number=\"2\" hits=\"1\" branch=\"TRUE\" condition-coverage=\"100% (2/2)\"/>"
        + "</lines></method></methods><lines>"
        + "<line number=\"1\" hits=\"1\"/><line number=\"2\" hits=\"1\" branch=\"true\" condition-coverage=\"100% (2/2)\"/>"
        + "</lines></class>";

    private static string Trx(int total) =>
        "<TestRun xmlns=\"http://microsoft.com/schemas/VisualStudio/TeamTest/2010\">"
        + $"<ResultSummary><Counters total=\"{total}\"/></ResultSummary></TestRun>";
}
