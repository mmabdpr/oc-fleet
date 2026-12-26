using System.Text.RegularExpressions;

namespace OcFleet.Tests;

public sealed partial class QuotaBoundaryGuardrailTests
{
    [GeneratedRegex(
        @"DateTime(?:Offset)?\.(?:Now|Today|UtcNow)\b|TimeZoneInfo|\.ToLocalTime\b|DateTimeKind\.Local|IsDaylightSavingTime|\.Local\b|IsDST",
        RegexOptions.CultureInvariant)]
    private static partial Regex LocalTimeApi();

    private static string[] LocalTimeViolations(IEnumerable<string> lines) =>
        [
            .. lines
                .Select(line => line.TrimStart())
                .Where(line =>
                    !line.StartsWith("//", StringComparison.Ordinal)
                    && LocalTimeApi().IsMatch(line)),
        ];

    // Test kind: state-based guardrail test over the pure schedule source.
    [Fact]
    public void PeakHourScheduleSourceUsesNoLocalTimeOrDaylightSavingApis()
    {
        // Arrange
        var source = Path.Combine(RepositoryRoot(), "src", "OcFleet.Core", "PeakHourSchedule.cs");

        // Act
        var violations = LocalTimeViolations(File.ReadLines(source));

        // Assert
        Assert.Empty(violations);
    }

    // Test kind: state-based guardrail regression test with a negative fixture.
    [Fact]
    public void LocalTimeGuardRejectsClockZoneAndDaylightSavingCalls()
    {
        // Arrange
        string[] fixture =
        [
            "var a = DateTime.UtcNow;",
            "var b = TimeZoneInfo.Local;",
            "var c = now.ToLocalTime();",
            "// DateTime.Now in a comment is ignored",
            "var d = utc.Hour;",
        ];

        // Act
        var violations = LocalTimeViolations(fixture);

        // Assert
        Assert.Equal(
            ["var a = DateTime.UtcNow;", "var b = TimeZoneInfo.Local;", "var c = now.ToLocalTime();"],
            violations);
    }
}
