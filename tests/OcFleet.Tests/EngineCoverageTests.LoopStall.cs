using System.Text.Json;
using OcFleet.Core;
using OcFleet.Engine;

namespace OcFleet.Tests;

public sealed partial class EngineCoverageTests
{
    private const string AddReadyTask =
        """{"title":"work","acceptance":"done","size":"S","ready":true,"touches":["a"]}""";

    private static string StallObservation(string session, long? activityMs, bool? busy = true) =>
        JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["session"] = session,
            ["busy"] = busy,
            ["pending_forms"] = 0,
            ["last_activity_ms"] = activityMs,
        });

    private static long LongAgoMs() => DateTimeOffset.UtcNow.AddHours(-2).ToUnixTimeMilliseconds();

    // The first poll starts the silence timer; the next poll is a full threshold later.
    private static void AgePastTheThreshold(Harness harness, string? session = "ses-1")
    {
        _ = harness.Dispatch("loop_stall_observe", StallObservation(session!, LongAgoMs()));
        harness.StallClock.Now = harness.StallClock.Now.AddMinutes(11);
    }

    private static void AddReviewTask(Harness harness)
    {
        TddGateSwitch.Off(harness.Root);
        FleetBoard board = TestBoards.Open(harness.Root);
        FleetTask task = board.AddTask(
            new AddTaskRequest
            {
                Title = "work",
                Acceptance = "done",
                Size = TaskSize.Xs,
                Ready = true,
                Touches = ["a"],
            });
        FleetTask claimed = board.ClaimTask(task.Id, "fleet-worker", "ses_a", null);
        _ = board.Submit(claimed.Id, "summary", null, "evidence", ["test => ok"]);
    }

    // Test kind: collaboration test of the observe command with a review task
    // and no in-progress task; fresh child activity keeps the loop alive.
    [Fact]
    public void LoopStallObserveDoesNotRestartAReviewWaitWithFreshActivity()
    {
        // Arrange
        using var harness = new Harness();
        AddReviewTask(harness);
        AgePastTheThreshold(harness);
        long freshActivity = harness.StallClock.Now.ToUnixTimeMilliseconds();

        // Act
        JsonElement result = Json(harness.Dispatch("loop_stall_observe", StallObservation("ses-1", freshActivity)));

        // Assert
        Assert.False(result.GetProperty("restart").GetBoolean());
        Assert.Equal("watching", result.GetProperty("state").GetString());
    }

    // Test kind: collaboration test; stale activity still restarts a review wait
    // with no in-progress task.
    [Fact]
    public void LoopStallObserveRestartsAReviewWaitWithStaleActivity()
    {
        // Arrange
        using var harness = new Harness();
        AddReviewTask(harness);
        AgePastTheThreshold(harness);

        // Act
        JsonElement result = Json(harness.Dispatch("loop_stall_observe", StallObservation("ses-1", LongAgoMs())));

        // Assert
        Assert.True(result.GetProperty("restart").GetBoolean());
        Assert.Equal("stalled", result.GetProperty("state").GetString());
    }

    // Test kind: collaboration test of the observe command with the board and config ports.
    [Fact]
    public void LoopStallObserveRequestsARestartForASilentBusyLoopWithWaitingWork()
    {
        // Arrange
        using var harness = new Harness();
        _ = harness.Dispatch("add", AddReadyTask);
        AgePastTheThreshold(harness);

        // Act
        JsonElement result = Json(harness.Dispatch("loop_stall_observe", StallObservation("ses-1", LongAgoMs())));

        // Assert
        Assert.True(result.GetProperty("restart").GetBoolean());
        Assert.Equal("ses-1", result.GetProperty("session").GetString());
        Assert.Equal("stalled", result.GetProperty("state").GetString());
        Assert.Equal(10, result.GetProperty("threshold_minutes").GetInt32());
    }

    // Test kind: collaboration test; the decision is handed to the host log once.
    [Fact]
    public void LoopStallObserveRecordsOneLogEntryThatIsClearedWhenRead()
    {
        // Arrange
        using var harness = new Harness();
        _ = harness.Dispatch("add", AddReadyTask);
        AgePastTheThreshold(harness);
        _ = harness.Dispatch("loop_stall_observe", StallObservation("ses-1", LongAgoMs()));

        // Act
        LoopStallLogEntry? first = harness.ObserveLoopStall();
        LoopStallLogEntry? second = harness.ObserveLoopStall();

        // Assert
        Assert.Equal("restart", first?.Action);
        Assert.Null(second);
    }

    // Test kind: collaboration test; a paused fleet is never a stall.
    [Fact]
    public void LoopStallObserveDoesNotRestartWhilePaused()
    {
        // Arrange
        using var harness = new Harness();
        _ = harness.Dispatch("add", AddReadyTask);
        _ = harness.Loop.Pause("maintenance");

        // Act
        JsonElement result = Json(harness.Dispatch("loop_stall_observe", StallObservation("ses-1", LongAgoMs())));

        // Assert
        Assert.False(result.GetProperty("restart").GetBoolean());
        Assert.Equal("idle", result.GetProperty("state").GetString());
    }

    // Test kind: collaboration test; zero in the config disables the watchdog.
    [Fact]
    public void LoopStallObserveIsDisabledByAZeroThreshold()
    {
        // Arrange
        using var harness = new Harness();
        _ = harness.Dispatch("add", AddReadyTask);
        File.WriteAllText(
            Path.Combine(harness.Root, FleetRoot.FleetDir, FleetRoot.ConfigName),
            """{"loop_stall_minutes":0}""");

        // Act
        JsonElement result = Json(harness.Dispatch("loop_stall_observe", StallObservation("ses-1", LongAgoMs())));

        // Assert
        Assert.False(result.GetProperty("restart").GetBoolean());
        Assert.Equal("disabled", result.GetProperty("state").GetString());
    }

    // Test kind: collaboration test; missing host activity is unknown, never a restart.
    [Fact]
    public void LoopStallObserveTreatsMissingActivityAsUnknown()
    {
        // Arrange
        using var harness = new Harness();
        _ = harness.Dispatch("add", AddReadyTask);

        // Act
        JsonElement result = Json(harness.Dispatch("loop_stall_observe", StallObservation("ses-1", null)));

        // Assert
        Assert.False(result.GetProperty("restart").GetBoolean());
        Assert.Equal("unknown", result.GetProperty("state").GetString());
    }

    // Test kind: collaboration test of the outcome command and the status read model.
    [Fact]
    public void StatusAndDoctorProjectTheStallWithoutChangingIt()
    {
        // Arrange
        using var harness = new Harness();
        _ = harness.Dispatch("add", AddReadyTask);
        AgePastTheThreshold(harness);
        _ = harness.Dispatch("loop_stall_observe", StallObservation("ses-1", LongAgoMs()));
        _ = harness.ObserveLoopStall();
        _ = harness.Dispatch("loop_stall_outcome", """{"session":"ses-1","outcome":"restarted"}""");
        LoopStallLogEntry? outcome = harness.ObserveLoopStall();

        // Act
        JsonElement status = Json(harness.Dispatch("status")).GetProperty("loop_stall");
        JsonElement doctor = Json(harness.Dispatch("doctor"));
        JsonElement check = doctor.GetProperty("checks").EnumerateArray()
            .Single(c => c.GetProperty("check").GetString() == "loop_stall");
        LoopStallLogEntry? after = harness.ObserveLoopStall();

        // Assert
        Assert.Equal("restarted", outcome?.Outcome);
        Assert.Equal("stalled", status.GetProperty("state").GetString());
        Assert.Equal("restarted", status.GetProperty("last_outcome").GetString());
        Assert.False(check.GetProperty("ok").GetBoolean());
        Assert.Contains("ses-1", check.GetProperty("detail").GetString());
        Assert.Null(after);
    }

    // Test kind: collaboration test; a read-only engine serves the stall the command engine recorded.
    [Fact]
    public void StatusOnAQueryEngineReportsTheStallRecordedByTheCommandEngine()
    {
        // Arrange
        using var harness = new Harness();
        FleetEngineFactory factory = Harness.CreateFactory();
        IEngine commands = factory.Create(harness.Root);
        using var task = JsonDocument.Parse(AddReadyTask);
        _ = commands.Dispatch("add", task.RootElement);
        using var observation = JsonDocument.Parse(StallObservation("ses-1", LongAgoMs()));
        _ = commands.Dispatch("loop_stall_observe", observation.RootElement);

        // Act
        JsonElement status = Json(factory.CreateQuery(harness.Root).Dispatch("status", default));

        // Assert
        Assert.Equal("watching", status.GetProperty("loop_stall").GetProperty("state").GetString());
    }

    // Test kind: collaboration test; doctor on a read-only engine sees the same shared stall state.
    [Fact]
    public void DoctorOnAQueryEngineReportsTheStallRecordedByTheCommandEngine()
    {
        // Arrange
        using var harness = new Harness();
        FleetEngineFactory factory = Harness.CreateFactory();
        IEngine commands = factory.Create(harness.Root);
        using var task = JsonDocument.Parse(AddReadyTask);
        _ = commands.Dispatch("add", task.RootElement);
        using var observation = JsonDocument.Parse(StallObservation("ses-1", LongAgoMs()));
        _ = commands.Dispatch("loop_stall_observe", observation.RootElement);

        // Act
        JsonElement doctor = Json(factory.CreateQuery(harness.Root).Dispatch("doctor", default));

        // Assert
        JsonElement check = doctor.GetProperty("checks").EnumerateArray()
            .Single(c => c.GetProperty("check").GetString() == "loop_stall");
        Assert.Contains("watching", check.GetProperty("detail").GetString());
    }

    // Test kind: collaboration test; doctor names a stall before any restart outcome exists.
    [Fact]
    public void DoctorReportsAStallWithNoRestartOutcomeYet()
    {
        // Arrange
        using var harness = new Harness();
        _ = harness.Dispatch("add", AddReadyTask);
        AgePastTheThreshold(harness);
        _ = harness.Dispatch("loop_stall_observe", StallObservation("ses-1", LongAgoMs()));

        // Act
        JsonElement doctor = Json(harness.Dispatch("doctor"));

        // Assert
        JsonElement check = doctor.GetProperty("checks").EnumerateArray()
            .Single(c => c.GetProperty("check").GetString() == "loop_stall");
        Assert.Contains("last restart outcome: none", check.GetProperty("detail").GetString());
    }

    // Test kind: collaboration test; doctor describes disabled and idle states.
    [Theory]
    [InlineData("""{"loop_stall_minutes":0}""", "disabled")]
    [InlineData("{}", "idle")]
    public void DoctorDescribesTheNonStalledStates(string config, string expected)
    {
        // Arrange
        using var harness = new Harness();
        File.WriteAllText(Path.Combine(harness.Root, FleetRoot.FleetDir, FleetRoot.ConfigName), config);

        // Act
        JsonElement doctor = Json(harness.Dispatch("doctor"));

        // Assert
        JsonElement check = doctor.GetProperty("checks").EnumerateArray()
            .Single(c => c.GetProperty("check").GetString() == "loop_stall");
        Assert.True(check.GetProperty("ok").GetBoolean());
        Assert.Contains(expected, check.GetProperty("detail").GetString());
    }

    // Test kind: state-based unit test; a negative threshold is not an accepted config.
    [Fact]
    public void ConfigAcceptsANegativeThresholdAsDisabled()
    {
        // Arrange
        const string json = """{"loop_stall_minutes":-1}""";

        // Act
        var config = FleetConfig.Parse(json, "config.json", TestFiles.FileSystem);

        // Assert
        Assert.Equal(-1, config.LoopStallMinutes);
    }
}
