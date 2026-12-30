using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace OcFleet.VmRunner;

internal sealed class CoverageCounts
{
    public int LinesCovered { get; set; }
    public int LinesTotal { get; set; }
    public int BranchesCovered { get; set; }
    public int BranchesTotal { get; set; }
    public int MethodsCovered { get; set; }
    public int MethodsTotal { get; set; }

    public void Add(CoverageCounts other)
    {
        LinesCovered += other.LinesCovered;
        LinesTotal += other.LinesTotal;
        BranchesCovered += other.BranchesCovered;
        BranchesTotal += other.BranchesTotal;
        MethodsCovered += other.MethodsCovered;
        MethodsTotal += other.MethodsTotal;
    }
}

internal static partial class CoverageChecker
{
    internal static readonly string[] ExpectedPackages =
    [
        "OcFleet.Core",
        "OcFleet.Diagnostics",
        "fleetctl",
        "fleetd",
        "oc-fleet-engine",
        "BoardPrototype.Core",
        "BoardPrototype",
        "BoardFixture",
        "OcFleet.VmRunner",
        "OcFleet.VmRunner.ReapProbe",
    ];

    [GeneratedRegex(@"^\s*(\d+)%\s*\((\d+)\s*/\s*(\d+)\)\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex ConditionPattern();

    public static int Run(string directory, TextWriter output, TextWriter error)
    {
        var failures = new List<string>();
        var reports = DiscoverReports(directory);
        if (reports.Length == 0)
        {
            error.WriteLine($"Coverage check failed: no *.cobertura.xml reports found under {directory}");
            return 1;
        }

        var packages = new SortedDictionary<string, CoverageCounts>(StringComparer.Ordinal);
        ReadReports(reports, packages, failures);
        CollectPackageFailures(packages, failures);
        var totals = new CoverageCounts();
        foreach (CoverageCounts counts in packages.Values)
        {
            totals.Add(counts);
        }

        output.WriteLine($"Coverage reports: {reports.Length}");
        PrintTable(packages, totals, output);
        if (failures.Count > 0)
        {
            error.WriteLine();
            error.WriteLine("Coverage check failed:");
            foreach (var failure in failures)
            {
                error.WriteLine($"  - {failure}");
            }

            return 1;
        }

        output.WriteLine();
        output.WriteLine("Coverage is 100% for every included package, class, and method.");
        return 0;
    }

    private static string[] DiscoverReports(string directory) =>
        Directory.Exists(directory)
            ? Directory.EnumerateFiles(directory, "*.cobertura.xml", SearchOption.AllDirectories)
                .OrderBy(path => path, StringComparer.Ordinal)
                .ToArray()
            : [];

    private static void ReadReports(
        string[] reports,
        SortedDictionary<string, CoverageCounts> packages,
        List<string> failures)
    {
        var classesSeen = 0;
        foreach (var report in reports)
        {
            ReadReport(report, packages, failures, ref classesSeen);
        }

        if (classesSeen == 0)
        {
            failures.Add("no packages or classes parsed from coverage reports");
        }
    }

    private static void CollectPackageFailures(
        SortedDictionary<string, CoverageCounts> packages,
        List<string> failures)
    {
        var measured = packages.Count == 0 ? "none" : string.Join(", ", packages.Keys);
        foreach (var expected in ExpectedPackages)
        {
            if (!packages.ContainsKey(expected))
            {
                failures.Add(
                    $"expected package {expected} missing from coverage reports; "
                    + $"the collector did not measure this assembly (measured: {measured})");
            }
        }

        foreach (var name in packages.Keys)
        {
            CoverageCounts counts = packages[name];
            var problems = new List<string>();
            if (counts.LinesCovered < counts.LinesTotal)
            {
                problems.Add($"line coverage {counts.LinesCovered}/{counts.LinesTotal}");
            }

            if (counts.BranchesCovered < counts.BranchesTotal)
            {
                problems.Add($"branch coverage {counts.BranchesCovered}/{counts.BranchesTotal}");
            }

            if (counts.MethodsCovered < counts.MethodsTotal)
            {
                problems.Add($"method coverage {counts.MethodsCovered}/{counts.MethodsTotal}");
            }

            if (problems.Count > 0)
            {
                failures.Add($"package {name}: {string.Join("; ", problems)}");
            }
        }
    }

    private static void ReadReport(
        string report,
        SortedDictionary<string, CoverageCounts> packages,
        List<string> failures,
        ref int classesSeen)
    {
        XDocument document;
        try
        {
            document = XDocument.Load(report);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Xml.XmlException)
        {
            failures.Add($"report {report}: cannot parse: {error.Message}");
            return;
        }

        foreach (XElement package in document.Root!.Elements("packages").Elements("package"))
        {
            var name = Attribute(package, "name", "<unnamed>");
            if (!packages.TryGetValue(name, out CoverageCounts? counts))
            {
                counts = new CoverageCounts();
                packages[name] = counts;
            }

            XElement[] classes = package.Elements("classes").Elements("class").ToArray();
            classesSeen += classes.Length;
            if (!Array.Exists(classes, cls => IsGenerated(Attribute(cls, "filename", string.Empty))))
            {
                List<string> packageProblems = DeclaredProblems(package);
                if (packageProblems.Count > 0)
                {
                    failures.Add($"package {name}: {string.Join("; ", packageProblems)}");
                }
            }

            foreach (XElement cls in classes)
            {
                counts.Add(CheckClass(cls, failures));
            }
        }
    }

    private static CoverageCounts CheckClass(XElement cls, List<string> failures)
    {
        var counts = new CoverageCounts();
        var filename = Attribute(cls, "filename", string.Empty);
        if (IsGenerated(filename))
        {
            return counts;
        }

        var name = Attribute(cls, "name", "<unnamed>");
        XElement[] lines = cls.Elements("lines").Elements("line").ToArray();
        LineTally lineCounts = LineCounts(lines);
        counts.LinesCovered = lineCounts.LinesCovered;
        counts.LinesTotal = lineCounts.LinesTotal;
        counts.BranchesCovered = lineCounts.BranchesCovered;
        counts.BranchesTotal = lineCounts.BranchesTotal;

        var problems = new List<string>();
        if (lineCounts.LinesCovered < lineCounts.LinesTotal)
        {
            problems.Add($"line coverage {lineCounts.LinesCovered}/{lineCounts.LinesTotal}");
        }

        if (lineCounts.BranchesCovered < lineCounts.BranchesTotal)
        {
            problems.Add($"branch coverage {lineCounts.BranchesCovered}/{lineCounts.BranchesTotal}");
        }

        problems.AddRange(DeclaredProblems(cls));
        AddProblems(failures, $"class {name} ({filename})", problems);

        foreach (XElement method in cls.Elements("methods").Elements("method"))
        {
            XElement[] methodLines = method.Elements("lines").Elements("line").ToArray();
            if (methodLines.Length == 0)
            {
                continue;
            }

            counts.MethodsTotal++;
            if (CheckMethod(cls, method, methodLines, failures))
            {
                counts.MethodsCovered++;
            }
        }

        return counts;
    }

    private static bool CheckMethod(
        XElement cls,
        XElement method,
        XElement[] lines,
        List<string> failures)
    {
        LineTally lineCounts = LineCounts(lines);
        var uncovered = lines
            .Where(line => IntAttribute(line, "hits", 0) == 0)
            .Select(line => Attribute(line, "number", "?"))
            .ToArray();
        var problems = new List<string>();
        if (lineCounts.LinesCovered < lineCounts.LinesTotal)
        {
            problems.Add($"uncovered line(s): {string.Join(", ", uncovered)}");
        }

        if (lineCounts.BranchesCovered < lineCounts.BranchesTotal)
        {
            problems.Add($"branch coverage {lineCounts.BranchesCovered}/{lineCounts.BranchesTotal}");
        }

        problems.AddRange(DeclaredProblems(method));
        var className = Attribute(cls, "name", "<unnamed>");
        var methodName = Attribute(method, "name", "<unnamed>");
        var filename = Attribute(cls, "filename", "<unknown>");
        AddProblems(failures, $"method {className}.{methodName} ({filename})", problems);

        return lineCounts.LinesCovered == lineCounts.LinesTotal;
    }

    private static void AddProblems(List<string> failures, string prefix, List<string> problems)
    {
        if (problems.Count > 0)
        {
            failures.Add($"{prefix}: {string.Join("; ", problems)}");
        }
    }

    private static List<string> DeclaredProblems(XElement element)
    {
        var problems = new List<string>();
        if (!IsFull(element.Attribute("line-rate")?.Value))
        {
            problems.Add($"declared line-rate={element.Attribute("line-rate")?.Value ?? "missing"}");
        }

        if (!IsFull(element.Attribute("branch-rate")?.Value))
        {
            problems.Add($"declared branch-rate={element.Attribute("branch-rate")?.Value ?? "missing"}");
        }

        return problems;
    }

    private static LineTally LineCounts(XElement[] lines)
    {
        var result = new LineTally();
        foreach (XElement line in lines)
        {
            result.LinesTotal++;
            if (IntAttribute(line, "hits", 0) > 0)
            {
                result.LinesCovered++;
            }

            var branch = string.Equals(line.Attribute("branch")?.Value, "true", StringComparison.OrdinalIgnoreCase);
            if (!branch)
            {
                continue;
            }

            Match match = ConditionPattern().Match(line.Attribute("condition-coverage")?.Value ?? string.Empty);
            if (match.Success)
            {
                result.BranchesCovered += int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
                result.BranchesTotal += int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture);
            }
            else
            {
                result.BranchesTotal++;
            }
        }

        return result;
    }

    private static bool IsFull(string? rate)
    {
        if (rate is null)
        {
            return false;
        }

        return double.TryParse(rate, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            && parsed >= 1.0 - 1e-9;
    }

    private static bool IsGenerated(string filename)
    {
        var path = filename.Replace('\\', '/');
        var parts = path.Split('/');
        return (parts.Length > 1 && HasCompiledModelsSegment(parts))
            || path.Contains("/obj/", StringComparison.Ordinal)
            || path.StartsWith("obj/", StringComparison.Ordinal);
    }

    private static bool HasCompiledModelsSegment(string[] parts)
    {
        for (var index = 0; index < parts.Length - 1; index++)
        {
            if (string.Equals(parts[index], "CompiledModels", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static string Attribute(XElement element, string name, string fallback) =>
        element.Attribute(name)?.Value ?? fallback;

    private static int IntAttribute(XElement element, string name, int fallback) =>
        int.TryParse(element.Attribute(name)?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value
            : fallback;

    private static void PrintTable(
        SortedDictionary<string, CoverageCounts> packages,
        CoverageCounts totals,
        TextWriter output)
    {
        output.WriteLine($"{"Package",-24}{"Line",22}{"Branch",22}{"Method",22}");
        output.WriteLine(new string('-', 90));
        foreach (var name in packages.Keys)
        {
            CoverageCounts counts = packages[name];
            output.WriteLine(
                $"{name,-24}{FormatMetric(counts.LinesCovered, counts.LinesTotal),22}"
                + $"{FormatMetric(counts.BranchesCovered, counts.BranchesTotal),22}"
                + $"{FormatMetric(counts.MethodsCovered, counts.MethodsTotal),22}");
        }

        output.WriteLine(new string('-', 90));
        output.WriteLine(
            $"{"Total",-24}{FormatMetric(totals.LinesCovered, totals.LinesTotal),22}"
            + $"{FormatMetric(totals.BranchesCovered, totals.BranchesTotal),22}"
            + $"{FormatMetric(totals.MethodsCovered, totals.MethodsTotal),22}");
    }

    private static string FormatMetric(int covered, int total)
    {
        var percent = total == 0 ? 100.0 : covered * 100.0 / total;
        return $"{percent.ToString("0.00", CultureInfo.InvariantCulture),8}% ({covered}/{total})";
    }

    private sealed class LineTally
    {
        public int LinesCovered { get; set; }
        public int LinesTotal { get; set; }
        public int BranchesCovered { get; set; }
        public int BranchesTotal { get; set; }
    }
}

internal static class TrxCounter
{
    private static readonly XNamespace TrxNamespace = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";

    public static int Count(string directory, TextWriter output, TextWriter error)
    {
        if (!Directory.Exists(directory))
        {
            error.WriteLine($"no .trx files found under {directory}");
            return 1;
        }

        var reports = Directory.EnumerateFiles(directory, "*.trx", SearchOption.AllDirectories).ToArray();
        if (reports.Length == 0)
        {
            error.WriteLine($"no .trx files found under {directory}");
            return 1;
        }

        var count = 0;
        foreach (var report in reports)
        {
            var document = XDocument.Load(report);
            XElement? counters = document.Descendants(TrxNamespace + "Counters").FirstOrDefault();
            var total = counters?.Attribute("total")?.Value;
            if (total is null || !int.TryParse(total, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            {
                throw new TrxInvalidException($"TRX file has no valid Counters total: {report}");
            }

            count += parsed;
        }

        output.WriteLine(count.ToString(CultureInfo.InvariantCulture));
        return count == 0 ? 1 : 0;
    }
}
