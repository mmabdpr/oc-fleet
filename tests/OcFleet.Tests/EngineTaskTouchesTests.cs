using System.Text.Json;
using OcFleet.Core;

namespace OcFleet.Tests;

/// <summary>
/// Collaboration and contract tests for the advisory bare-directory warning the
/// engine attaches to the fleet_add and fleet_refine tool responses. The real
/// board is the existing command port; the warning never reaches it.
/// </summary>
public sealed partial class EngineCoverageTests
{
    private static JsonElement ToolContent(object result)
    {
        return JsonElement.Parse(Json(result).GetProperty("content").GetString()!);
    }

    private static string ToolCall(string tool, string id, string? touches)
    {
        var input = new Dictionary<string, object?> { [tool == "fleet_add" ? "title" : "id"] = id, ["ready"] = false };
        if (touches is not null)
        {
            input["touches"] = JsonSerializer.Deserialize<string[]>(touches);
        }

        return JsonSerializer.Serialize(new { name = tool, input });
    }

    // Test kind: collaboration test.
    [Theory]
    [InlineData("""["src/OcFleet.Core","a.cs"]""", new[] { "src/OcFleet.Core" })]
    [InlineData("""["docs/"]""", new[] { "docs/" })]
    [InlineData("""["a.cs","tests","plugin/test/"]""", new[] { "tests", "plugin/test/" })]
    public void AddToolWarnsOnBareDirectoryTouchesAndStillPersistsThemUnchanged(string touches, string[] offenders)
    {
        // Arrange
        using var harness = new Harness();
        var expected = JsonSerializer.Deserialize<string[]>(touches)!;

        // Act
        JsonElement result = ToolContent(harness.Dispatch(
            "tool",
            ToolCall("fleet_add", "t", touches)));

        // Assert
        var warnings = result.GetProperty("warnings").EnumerateArray().Select(w => w.GetString()!).ToArray();
        Assert.Equal(offenders.Length, warnings.Length);
        for (var index = 0; index < offenders.Length; index++)
        {
            Assert.Contains($"'{offenders[index]}'", warnings[index], StringComparison.Ordinal);
            Assert.Contains("bare directory", warnings[index], StringComparison.Ordinal);
        }

        IReadOnlyList<string> stored = ((FleetTask)harness.Dispatch("show", $$"""{"id":"{{result.GetProperty("id").GetString()}}"}""")).Touches;
        Assert.Equal(FleetValues.NormalizeTouches(expected), stored);
    }

    // Test kind: collaboration test.
    [Theory]
    [InlineData("""["src/a.cs","docs/README.md"]""")]
    [InlineData("[]")]
    [InlineData(null)]
    public void AddToolOmitsTheWarningsFieldWhenTouchesAreFileLevelEmptyOrOmitted(string? touches)
    {
        // Arrange
        using var harness = new Harness();

        // Act
        JsonElement result = ToolContent(harness.Dispatch(
            "tool",
            ToolCall("fleet_add", "t", touches)));

        // Assert
        Assert.False(result.TryGetProperty("warnings", out _));
        Assert.Equal("t", result.GetProperty("title").GetString());
    }

    // Test kind: collaboration test.
    [Theory]
    [InlineData("""["src/OcFleet.Core","a.cs"]""", new[] { "src/OcFleet.Core" })]
    [InlineData("""["agents/"]""", new[] { "agents/" })]
    public void RefineToolWarnsOnBareDirectoryTouchesAndStillPersistsThemUnchanged(string touches, string[] offenders)
    {
        // Arrange
        using var harness = new Harness();
        var id = ((FleetTask)harness.Dispatch("add", """{"title":"t"}""")).Id;
        var expected = JsonSerializer.Deserialize<string[]>(touches)!;

        // Act
        JsonElement result = ToolContent(harness.Dispatch(
            "tool",
            ToolCall("fleet_refine", id, touches)));

        // Assert
        var warnings = result.GetProperty("warnings").EnumerateArray().Select(w => w.GetString()!).ToArray();
        Assert.Equal(offenders.Length, warnings.Length);
        for (var index = 0; index < offenders.Length; index++)
        {
            Assert.Contains($"'{offenders[index]}'", warnings[index], StringComparison.Ordinal);
        }

        Assert.Equal(FleetValues.NormalizeTouches(expected), ((FleetTask)harness.Dispatch("show", $$"""{"id":"{{id}}"}""")).Touches);
    }

    // Test kind: collaboration test.
    [Theory]
    [InlineData("""["src/a.cs"]""")]
    [InlineData("[]")]
    [InlineData(null)]
    public void RefineToolOmitsTheWarningsFieldWhenTouchesAreFileLevelEmptyOrOmitted(string? touches)
    {
        // Arrange
        using var harness = new Harness();
        var id = ((FleetTask)harness.Dispatch("add", """{"title":"t"}""")).Id;

        // Act
        JsonElement result = ToolContent(harness.Dispatch(
            "tool",
            ToolCall("fleet_refine", id, touches)));

        // Assert
        Assert.False(result.TryGetProperty("warnings", out _));
        Assert.Equal(id, result.GetProperty("id").GetString());
    }

    // Test kind: contract test.
    [Theory]
    [InlineData("add", """{"title":"t","touches":["src"]}""")]
    [InlineData("refine", """{"id":"T-0001","ready":false,"touches":["src"]}""")]
    public void DirectRpcResultsStayPlainTasksWithoutWarnings(string method, string parameters)
    {
        // Arrange
        using var harness = new Harness();
        _ = harness.Dispatch("add", """{"title":"seed"}""");

        // Act
        var result = harness.Dispatch(method, parameters);

        // Assert
        FleetTask task = Assert.IsType<FleetTask>(result);
        Assert.False(Json(task).TryGetProperty("warnings", out _));
    }
}
