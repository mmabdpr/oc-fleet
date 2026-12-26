using OcFleet.Core;
using OcFleet.Engine;

namespace OcFleet.Tests;

public sealed partial class EngineTests
{
    // Test kind: collaboration test. The host logs a peak-hour state only when
    // it changes for a root, so repeated preflight polls stay quiet.
    [Fact]
    public async Task HostPreflightLogsPeakHourTransitionsOnce()
    {
        // Arrange
        var harness = new HostHarness();
        var logging = new RecordingEngineLogging();
        harness.Logging = logging;
        var observations = new Queue<PeakHourObservation?>(
        [
            new PeakHourObservation(true, "01:00-04:00"),
            new PeakHourObservation(true, "01:00-04:00"),
            new PeakHourObservation(false, null),
        ]);
        harness.Factory.EngineFor("/cwd").Peak = observations.Dequeue;
        for (var index = 0; index < 3; index++)
        {
            harness.Console.Enqueue("{\"id\":\"x\",\"method\":\"loop_preflight\"}");
        }

        // Act
        var code = await harness.Run();

        // Assert
        Assert.Equal(0, code);
        Assert.Equal(
            ["paused:01:00-04:00", "running:"],
            logging.Events.Events.Where(call => call.Event == "peak_hours").Select(call => call.Detail));
    }

    // Test kind: collaboration test; the automatic admission path (any
    // dispatch that read the pause) is observed, not only preflight.
    [Fact]
    public async Task HostLogsAPeakHourPauseObservedOnAnyMethod()
    {
        // Arrange
        var harness = new HostHarness();
        var logging = new RecordingEngineLogging();
        harness.Logging = logging;
        harness.Factory.EngineFor("/cwd").Peak = () => new PeakHourObservation(true, "01:00-04:00");
        harness.Console.Enqueue("{\"id\":\"x\",\"method\":\"list\"}");

        // Act
        var code = await harness.Run();

        // Assert
        Assert.Equal(0, code);
        Assert.Equal(
            ["paused:01:00-04:00"],
            logging.Events.Events.Where(call => call.Event == "peak_hours").Select(call => call.Detail));
    }

    // Test kind: collaboration test; engines without a schedule report nothing.
    [Fact]
    public async Task HostEngineWithoutAnObservationLogsNothing()
    {
        // Arrange
        var harness = new HostHarness();
        var logging = new RecordingEngineLogging();
        harness.Logging = logging;
        harness.Console.Enqueue("{\"id\":\"x\",\"method\":\"loop_preflight\"}");

        // Act
        var code = await harness.Run();

        // Assert
        Assert.Equal(0, code);
        Assert.DoesNotContain(logging.Events.Events, call => call.Event == "peak_hours");
    }

    // Test kind: collaboration test; a schedule that never pauses logs nothing.
    [Fact]
    public async Task HostLogsNothingForAnAlwaysRunningSchedule()
    {
        // Arrange
        var harness = new HostHarness();
        var logging = new RecordingEngineLogging();
        harness.Logging = logging;
        harness.Factory.EngineFor("/cwd").Peak = () => new PeakHourObservation(false, null);
        harness.Console.Enqueue("{\"id\":\"x\",\"method\":\"loop_preflight\"}");
        harness.Console.Enqueue("{\"id\":\"y\",\"method\":\"loop_preflight\"}");

        // Act
        var code = await harness.Run();

        // Assert
        Assert.Equal(0, code);
        Assert.DoesNotContain(logging.Events.Events, call => call.Event == "peak_hours");
    }

    // Test kind: collaboration test; a stall decision observed on a dispatch reaches the log.
    [Fact]
    public async Task HostLogsALoopStallDecisionObservedOnADispatch()
    {
        // Arrange
        var harness = new HostHarness();
        var logging = new RecordingEngineLogging();
        harness.Logging = logging;
        harness.Factory.EngineFor("/cwd").Stall = () => new LoopStallLogEntry("restart", "stalled", 10, 700, null);
        harness.Console.Enqueue("{\"id\":\"x\",\"method\":\"list\"}");

        // Act
        var code = await harness.Run();

        // Assert
        Assert.Equal(0, code);
        EngineLogCall stall = Assert.Single(logging.Events.Events, call => call.Event == "loop_stall");
        Assert.Equal("restart", stall.Method);
        Assert.Equal("stalled:", stall.Detail);
    }
}
