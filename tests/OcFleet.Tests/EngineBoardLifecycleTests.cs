using System.Text.Json;
using OcFleet.Core;
using OcFleet.Engine;

namespace OcFleet.Tests;

/// <summary>
/// Guardrail and collaboration tests for the engine's board lifecycle. Every
/// dispatch route is classified once in the route table; the lifecycle binds
/// the board before a non-exempt handler runs, and handlers can never open
/// the board writably on their own.
/// </summary>
public sealed partial class EngineTests
{
    private static readonly string[] ExemptRoutes =
    [
        "ping", "needs_tick", "loop_preflight", "loop_restart_plan", "loop_decision", "loop_tick",
        "loop_status", "loop_reset", "loop_pause", "loop_resume", "loop_ticker", "sync_plan",
        "sync_enable", "sync_status", "sync_now", "sync_disable", "tool", "rules", "rule_show",
        "rule_add", "rule_update", "rule_archive", "postmortems", "postmortem_show", "postmortem_add",
        "postmortem_update", "postmortem_close", "rules_review_status", "rules_review_complete",
        "board_review_complete", "export", "doctor",
    ];

    public static TheoryData<string> BoundRoutes() => RoutesWhere(BoardLifecycle.Bound);

    public static TheoryData<string> ExemptRouteNames()
    {
        var data = new TheoryData<string>();
        foreach (var route in ExemptRoutes)
        {
            data.Add(route);
        }

        return data;
    }

    // Test kind: contract (guardrail) test.
    [Fact]
    public void EveryDispatchRouteIsClassifiedAndOnlyDiagnosticsAreExempt()
    {
        // Arrange
        var lifecycles = new EngineHarness().CreateEngine().RouteLifecycles;

        // Act
        var exempt = lifecycles.Where(pair => pair.Value == BoardLifecycle.Exempt).Select(pair => pair.Key);

        // Assert
        Assert.DoesNotContain(BoardLifecycle.Unclassified, lifecycles.Values);
        Assert.Equal(ExemptRoutes.Order(StringComparer.Ordinal), exempt.Order(StringComparer.Ordinal));
        Assert.Equal(["import", "init"], NamesWhere(BoardLifecycle.Owner).Order(StringComparer.Ordinal));
        Assert.Equal(["quota"], NamesWhere(BoardLifecycle.BoundForTask));
    }

    // Test kind: contract (guardrail) test.
    [Fact]
    public void OnlyTheLifecycleBindingStepOpensTheBoardInProductionCode()
    {
        // Arrange
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(directory.FullName, "OcFleet.slnx")))
        {
            directory = directory.Parent ?? throw new InvalidOperationException("repository root not found");
        }

        var source = File.ReadAllText(Path.Combine(directory.FullName, "src", "OcFleet.Engine", "Program.cs"));

        // Act
        var opens = System.Text.RegularExpressions.Regex.Count(source, @"ports\.Boards\.Open\(");

        // Assert
        Assert.Equal(1, opens);
    }

    // Test kind: collaboration test.
    [Theory]
    [MemberData(nameof(BoundRoutes))]
    public void BoundRoutesBindTheBoardOnceBeforeTheHandlerTouchesIt(string method)
    {
        // Arrange
        var harness = new EngineHarness();
        var engine = harness.CreateEngine();
        using var parameters = JsonDocument.Parse("{}");

        // Act
        _ = Record.Exception(() => engine.Dispatch(method, parameters.RootElement));

        // Assert
        Assert.Equal(["/root"], harness.Boards.Opened);
        Assert.Equal([0], harness.Boards.CallsAtOpen);
    }

    // Test kind: collaboration test.
    [Theory]
    [MemberData(nameof(ExemptRouteNames))]
    public void ExemptRoutesNeverOpenTheBoard(string method)
    {
        // Arrange
        var harness = new EngineHarness();
        var engine = harness.CreateEngine();
        using var parameters = JsonDocument.Parse("{}");

        // Act
        _ = Record.Exception(() => engine.Dispatch(method, parameters.RootElement));

        // Assert
        Assert.Empty(harness.Boards.Opened);
    }

    // Test kind: collaboration test.
    [Theory]
    [InlineData("status")]
    [InlineData("delivery_list")]
    [InlineData("list")]
    public void QueryOnAnUninitializedRootReportsNotInitializedWithoutALazyOpen(string method)
    {
        // Arrange
        var harness = new EngineHarness();
        harness.Boards.Board = null;
        var engine = harness.CreateEngine();
        using var parameters = JsonDocument.Parse("{}");

        // Act
        var error = Assert.Throws<FleetException>(() => engine.Dispatch(method, parameters.RootElement));

        // Assert
        Assert.Equal("not_initialized", error.Code);
        Assert.Equal(["/root"], harness.Boards.Opened);
    }

    // Test kind: collaboration test.
    [Fact]
    public void QuotaWithoutATaskDoesNotBindTheBoard()
    {
        // Arrange
        var harness = new EngineHarness();
        var engine = harness.CreateEngine();
        using var parameters = JsonDocument.Parse("{}");

        // Act
        _ = Record.Exception(() => engine.Dispatch("quota", parameters.RootElement));

        // Assert
        Assert.Empty(harness.Boards.Opened);
    }

    // Test kind: collaboration test.
    [Fact]
    public void QuotaWithATaskBindsTheBoardBeforeReadingIt()
    {
        // Arrange
        var harness = new EngineHarness();
        var engine = harness.CreateEngine();
        using var parameters = JsonDocument.Parse("{\"task\":\"T-0001\"}");

        // Act
        _ = Record.Exception(() => engine.Dispatch("quota", parameters.RootElement));

        // Assert
        Assert.Equal(["/root"], harness.Boards.Opened);
    }

    private static List<string> NamesWhere(BoardLifecycle lifecycle) =>
        [.. new EngineHarness().CreateEngine().RouteLifecycles.Where(p => p.Value == lifecycle).Select(p => p.Key)];

    private static TheoryData<string> RoutesWhere(BoardLifecycle lifecycle)
    {
        var data = new TheoryData<string>();
        foreach (var name in NamesWhere(lifecycle))
        {
            data.Add(name);
        }

        return data;
    }
}
