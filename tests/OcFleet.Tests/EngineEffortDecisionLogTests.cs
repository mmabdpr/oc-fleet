using OcFleet.Core;
using OcFleet.Engine;

namespace OcFleet.Tests;

#pragma warning disable CA1707 // Test names use underscores as readable separators

/// <summary>Collaboration tests for the effort decision log adapter and the owned filesystem port.</summary>
public sealed class EngineEffortDecisionLogTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"fleet-effort-log-{Guid.NewGuid():N}");

    public EngineEffortDecisionLogTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void Record_AppendsStructuredLineWithoutModelIdentifiers()
    {
        // Arrange
        var log = new EngineEffortDecisionLog(TestFiles.FileSystem, TestClocks.Fixed("2026-12-08T00:00:00Z"));
        var decision = new EffortDecision { Role = "architect", Level = "high", Reason = "score=4;rework=0" };

        // Act
        log.Record(_root, "T-0001", decision);

        // Assert
        var line = Assert.Single(File.ReadAllLines(Path.Combine(_root, FleetRoot.FleetDir, "logs", "loading.jsonl")));
        Assert.Contains("\"event\":\"effort_decision\"", line, StringComparison.Ordinal);
        Assert.Contains("\"level\":\"high\"", line, StringComparison.Ordinal);
        Assert.Contains("\"role\":\"architect\"", line, StringComparison.Ordinal);
        Assert.Contains("\"task\":\"T-0001\"", line, StringComparison.Ordinal);
    }

    [Fact]
    public void Record_RotatesAnOversizedLogBeforeAppending()
    {
        // Arrange
        var logs = Path.Combine(_root, FleetRoot.FleetDir, "logs");
        Directory.CreateDirectory(logs);
        var target = Path.Combine(logs, "loading.jsonl");
        File.WriteAllText(target, new string('x', (5 * 1024 * 1024) + 1));
        var log = new EngineEffortDecisionLog(TestFiles.FileSystem, TestClocks.Fixed("2026-12-08T00:00:00Z"));
        var decision = new EffortDecision { Role = "architect", Level = "low", Reason = "pinned" };

        // Act
        log.Record(_root, "T-0001", decision);

        // Assert
        Assert.True(File.Exists(target + ".1"));
        Assert.Single(File.ReadAllLines(target));
    }

    [Fact]
    public void Record_SwallowsFilesystemFailures()
    {
        // Arrange
        File.WriteAllText(Path.Combine(_root, FleetRoot.FleetDir), "blocker");
        var log = new EngineEffortDecisionLog(TestFiles.FileSystem, TestClocks.Fixed("2026-12-08T00:00:00Z"));
        var decision = new EffortDecision { Role = "architect", Level = "low", Reason = "pinned" };

        // Act
        Exception exception = Record.Exception(() => log.Record(_root, null, decision));

        // Assert
        Assert.Null(exception);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // A leftover temporary directory is harmless.
        }
    }
}
