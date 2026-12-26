using System.Text.Json;
using OcFleet.Core;

namespace OcFleet.Tests;

/// <summary>
/// Collaboration tests: a real <see cref="FleetLoop"/> over a temporary
/// workspace, an injected clock, and a stubbed board read model. They check
/// when a tick that required claims is flagged and that queries never write.
/// </summary>
public sealed class LoopClaimViolationTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "oc-fleet-claim-violation-" + Guid.NewGuid().ToString("N"));

    public LoopClaimViolationTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private sealed class StubBoard(int requiredClaims, Action? onStatus = null) : ILoopBoardReads
    {
        public BoardStatus StatusSummary()
        {
            onStatus?.Invoke();
            return new BoardStatus
            {
                Root = "/root",
                Counts = new StatusCounts(),
                Wip = new WipStatus(),
                NeedsTick = requiredClaims > 0,
                Reasons = requiredClaims > 0 ? ["ready task waiting"] : [],
                RequiredClaims = requiredClaims,
                GeneratedAt = "2026-01-01T00:00:00Z",
            };
        }

        public bool HasTasks() => false;
    }

    private FleetLoop NewLoop(IFleetFileSystem? files = null, TestClock? clock = null) =>
        new(_root, clock ?? TestClocks.Fixed("2026-01-05T12:00:00Z"), files ?? TestFiles.FileSystem);

    private static LoopObservation Idle => new();

    // Test kind: collaboration test.
    [Fact]
    public void TickWithRequiredClaimsAndNoAttemptIsFlagged()
    {
        // Arrange
        FleetLoop loop = NewLoop();
        var board = new StubBoard(2);
        _ = loop.Decide(Idle, new LoopPauseState(), board);

        // Act
        LoopStatusInfo info = loop.RecordTick(true, false, false, null, board);

        // Assert
        Assert.Equal(FleetLoop.ClaimNotAttempted, info.ClaimViolation);
        Assert.Equal("2026-01-05T12:00:00Z", info.ClaimViolationAt);
    }

    // Test kind: collaboration test.
    [Fact]
    public void AttemptThatEndedWithoutATaskOrWithAnErrorClearsTheRequirement()
    {
        // Arrange
        FleetLoop loop = NewLoop();
        var board = new StubBoard(1);
        _ = loop.Decide(Idle, new LoopPauseState(), board);
        loop.RecordClaimAttempt();

        // Act
        LoopStatusInfo info = loop.RecordTick(true, false, false, null, board);

        // Assert
        Assert.Null(info.ClaimViolation);
        Assert.Null(info.ClaimViolationAt);
    }

    // Test kind: collaboration test.
    [Fact]
    public void TickWithNoRequiredClaimsIsNeverFlagged()
    {
        // Arrange
        FleetLoop loop = NewLoop();
        var board = new StubBoard(0);
        _ = loop.Decide(Idle with { Force = true }, new LoopPauseState(), board);

        // Act
        LoopStatusInfo info = loop.RecordTick(true, false, false, null, board);

        // Assert
        Assert.Null(info.ClaimViolation);
    }

    // Test kind: collaboration test.
    [Fact]
    public void UnforcedPausedTickRequiresNoClaimsAndIsNeverFlagged()
    {
        // Arrange
        FleetLoop loop = NewLoop();
        var board = new StubBoard(3);
        var paused = new LoopPauseState { Paused = true, Reason = "maintenance" };
        LoopDecision decision = loop.Decide(Idle, paused, board);

        // Act
        LoopStatusInfo info = loop.RecordTick(true, false, false, null, board);

        // Assert
        Assert.Equal("wait", decision.Action);
        Assert.Null(info.ClaimViolation);
    }

    // Test kind: collaboration test.
    [Fact]
    public void AttemptFromAnEarlierTickDoesNotSatisfyTheNextTick()
    {
        // Arrange
        FleetLoop loop = NewLoop();
        var board = new StubBoard(1);
        _ = loop.Decide(Idle with { Force = true }, new LoopPauseState(), board);
        loop.RecordClaimAttempt();
        _ = loop.Decide(Idle with { Force = true }, new LoopPauseState(), board);

        // Act
        LoopStatusInfo info = loop.RecordTick(true, false, false, null, board);

        // Assert
        Assert.Equal(FleetLoop.ClaimNotAttempted, info.ClaimViolation);
    }

    // Test kind: collaboration test.
    [Fact]
    public void LateAttemptClearsARecordedViolation()
    {
        // Arrange
        FleetLoop loop = NewLoop();
        var board = new StubBoard(1);
        _ = loop.Decide(Idle, new LoopPauseState(), board);
        _ = loop.RecordTick(true, false, false, null, board);

        // Act
        loop.RecordClaimAttempt();
        LoopStatusInfo info = loop.StatusInfo();

        // Assert
        Assert.Null(info.ClaimViolation);
    }

    // Test kind: collaboration test.
    [Fact]
    public void AttemptRecordedWhileTheTickIsRecordedIsNotLost()
    {
        // Arrange
        FleetLoop loop = NewLoop();
        var racing = new StubBoard(1, () => loop.RecordClaimAttempt());
        _ = loop.Decide(Idle, new LoopPauseState(), new StubBoard(1));

        // Act
        LoopStatusInfo info = loop.RecordTick(true, false, false, null, racing);

        // Assert
        Assert.Null(info.ClaimViolation);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void StateFileWrittenBeforeTheViolationFieldsExistedReportsNoViolation()
    {
        // Arrange
        FleetLoop loop = NewLoop();
        var path = FleetRoot.LoopStatePath(_root);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, """{"schema":1,"ticks":4,"last_reason":"old"}""");

        // Act
        LoopStatusInfo info = loop.StatusInfo();

        // Assert
        Assert.Equal(4, info.Ticks);
        Assert.Null(info.ClaimViolation);
        Assert.Null(info.ClaimViolationAt);
    }

    // Test kind: collaboration test; guardrail that queries never take a write path.
    [Fact]
    public void QueriesPerformNoWrites()
    {
        // Arrange
        var files = new RecordingFileSystem();
        FleetLoop loop = NewLoop(files);
        var board = new StubBoard(1);
        var pause = new LoopPauseState();
        LoopObservation working = Idle with { SessionBusyAt = 200, SessionIdleAt = 100 };

        // Act
        _ = loop.StatusInfo();
        _ = loop.StatusInfo(working, pause);
        _ = loop.Status(false, board);
        LoopDecision decision = loop.Decide(working, pause, board);

        // Assert
        Assert.Equal("wait", decision.Action);
        Assert.DoesNotContain(
            files.Calls,
            call => call.StartsWith("write", StringComparison.Ordinal)
                    || call.StartsWith("move", StringComparison.Ordinal)
                    || call.StartsWith("delete", StringComparison.Ordinal)
                    || call.StartsWith("create", StringComparison.Ordinal)
                    || call.StartsWith("lock", StringComparison.Ordinal)
                    || call.StartsWith("append", StringComparison.Ordinal));
    }

    // Test kind: collaboration test.
    [Fact]
    public void ClaimViolationIsSerializedInTheStatusInfoContract()
    {
        // Arrange
        FleetLoop loop = NewLoop();
        var board = new StubBoard(1);
        _ = loop.Decide(Idle, new LoopPauseState(), board);
        LoopStatusInfo info = loop.RecordTick(true, false, false, null, board);

        // Act
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(info, FleetJson.Options));

        // Assert
        Assert.Equal("claim_not_attempted", json.RootElement.GetProperty("claim_violation").GetString());
        Assert.Equal("2026-01-05T12:00:00Z", json.RootElement.GetProperty("claim_violation_at").GetString());
    }
}
