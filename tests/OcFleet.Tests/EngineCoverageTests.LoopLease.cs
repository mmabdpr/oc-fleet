using System.Text.Json;
using OcFleet.Core;
using OcFleet.Engine;

namespace OcFleet.Tests;

public sealed partial class EngineCoverageTests
{
    private static readonly DateTimeOffset LeaseStart = new(2026, 1, 5, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan LeaseTtl = TimeSpan.FromMinutes(2);

    private sealed class SteppingClock(DateTimeOffset start) : IClock
    {
        public DateTimeOffset UtcNow { get; private set; } = start;

        public void Advance(TimeSpan by) => UtcNow += by;

        public void Sleep(TimeSpan duration) => Advance(duration);
    }

    private static readonly string[] LeaseMethods = ["loop_lease_status", "loop_lease_acquire", "loop_lease_release"];

    private static string LeaseOwner(string owner) => $$"""{"owner":"{{owner}}"}""";

    // Test kind: state-based unit test (pure arbiter table).
    [Fact]
    public void LoopLeaseArbiterGrantsAFreeLease()
    {
        // Act
        LoopLeaseDecision decision = LoopLeaseArbiter.Acquire(null, " a ", LeaseStart, LeaseTtl);

        // Assert
        Assert.Equal(LoopLeaseOutcome.Granted, decision.Outcome);
        Assert.Equal("a", decision.Lease!.Owner);
        Assert.Equal(LeaseStart + LeaseTtl, decision.Lease.ExpiresAt);
        Assert.False(decision.TookOver);
        Assert.Equal("granted", decision.Action);
    }

    // Test kind: state-based unit test (pure arbiter table).
    [Fact]
    public void LoopLeaseArbiterHoldsAgainstAnotherLiveOwner()
    {
        // Arrange
        var held = new LoopLease("a", LeaseStart + LeaseTtl);

        // Act
        LoopLeaseDecision decision = LoopLeaseArbiter.Acquire(held, "b", LeaseStart, LeaseTtl);

        // Assert
        Assert.Equal(LoopLeaseOutcome.Held, decision.Outcome);
        Assert.Equal("a", decision.Lease!.Owner);
        Assert.Equal("held", decision.Action);
    }

    // Test kind: state-based unit test (pure arbiter table).
    [Fact]
    public void LoopLeaseArbiterRenewsForTheSameOwner()
    {
        // Arrange
        var held = new LoopLease("a", LeaseStart + LeaseTtl);

        // Act
        LoopLeaseDecision decision = LoopLeaseArbiter.Acquire(held, "a", LeaseStart + TimeSpan.FromMinutes(1), LeaseTtl);

        // Assert
        Assert.Equal(LoopLeaseOutcome.Granted, decision.Outcome);
        Assert.False(decision.TookOver);
    }

    // Test kind: state-based unit test (pure arbiter table).
    [Fact]
    public void LoopLeaseArbiterTakesOverALapsedHolder()
    {
        // Arrange
        var held = new LoopLease("a", LeaseStart);

        // Act
        LoopLeaseDecision decision = LoopLeaseArbiter.Acquire(held, "b", LeaseStart, LeaseTtl);

        // Assert
        Assert.Equal(LoopLeaseOutcome.Granted, decision.Outcome);
        Assert.True(decision.TookOver);
    }

    // Test kind: state-based unit test (pure arbiter table).
    [Fact]
    public void LoopLeaseArbiterRegrantsALapsedLeaseToItsOwnerWithoutATakeover()
    {
        // Arrange
        var held = new LoopLease("a", LeaseStart);

        // Act
        LoopLeaseDecision decision = LoopLeaseArbiter.Acquire(held, "a", LeaseStart, LeaseTtl);

        // Assert
        Assert.Equal(LoopLeaseOutcome.Granted, decision.Outcome);
        Assert.False(decision.TookOver);
    }

    // Test kind: state-based unit test (pure arbiter table).
    [Fact]
    public void LoopLeaseArbiterReleasesOnlyForTheHolder()
    {
        // Arrange
        var held = new LoopLease("a", LeaseStart + LeaseTtl);

        // Act
        LoopLeaseDecision byHolder = LoopLeaseArbiter.Release(held, "a");
        LoopLeaseDecision byOther = LoopLeaseArbiter.Release(held, "b");
        LoopLeaseDecision whenFree = LoopLeaseArbiter.Release(null, "a");

        // Assert
        Assert.Equal(LoopLeaseOutcome.Released, byHolder.Outcome);
        Assert.Null(byHolder.Lease);
        Assert.Equal("released", byHolder.Action);
        Assert.Equal(LoopLeaseOutcome.NotHeld, byOther.Outcome);
        Assert.Equal("a", byOther.Lease!.Owner);
        Assert.Equal("not_held", byOther.Action);
        Assert.Equal(LoopLeaseOutcome.NotHeld, whenFree.Outcome);
    }

    // Test kind: state-based unit test (the engine's lease store).
    [Fact]
    public void LoopLeaseTrackerLapsesAfterTheTtl()
    {
        // Arrange
        var clock = new SteppingClock(LeaseStart);
        var tracker = new LoopLeaseTracker(clock, LeaseTtl);
        _ = tracker.Acquire("a");

        // Act
        clock.Advance(LeaseTtl);

        // Assert
        Assert.Null(tracker.Status());
        Assert.Equal(LoopLeaseOutcome.Granted, tracker.Acquire("b").Outcome);
    }

    // Test kind: concurrency test on the lease store: simultaneous acquires yield one grant.
    [Fact]
    public async Task LoopLeaseTrackerGrantsExactlyOneOfManyConcurrentAcquires()
    {
        // Arrange
        var tracker = new LoopLeaseTracker(new SteppingClock(LeaseStart), LeaseTtl);
        Task<LoopLeaseDecision>[] requests = Enumerable.Range(0, 16).Select(i => Task.Run(() => tracker.Acquire($"owner-{i}"))).ToArray();

        // Act
        LoopLeaseDecision[] decisions = await Task.WhenAll(requests);

        // Assert
        Assert.Equal(1, decisions.Count(d => d.Outcome == LoopLeaseOutcome.Granted));
        Assert.Equal(15, decisions.Count(d => d.Outcome == LoopLeaseOutcome.Held));
    }

    // Test kind: collaboration test through the engine dispatch.
    [Fact]
    public void LoopLeaseRpcsAcquireHoldAndReleaseTheLease()
    {
        // Arrange
        using var harness = new Harness();

        // Act
        JsonElement first = Json(harness.Dispatch("loop_lease_acquire", LeaseOwner("a")));
        JsonElement second = Json(harness.Dispatch("loop_lease_acquire", LeaseOwner("b")));
        JsonElement status = Json(harness.Dispatch("loop_lease_status"));
        JsonElement stale = Json(harness.Dispatch("loop_lease_release", LeaseOwner("b")));
        JsonElement released = Json(harness.Dispatch("loop_lease_release", LeaseOwner("a")));
        JsonElement freed = Json(harness.Dispatch("loop_lease_status"));

        // Assert
        Assert.Equal("granted", first.GetProperty("action").GetString());
        Assert.Equal("held", second.GetProperty("action").GetString());
        Assert.True(status.GetProperty("held").GetBoolean());
        Assert.Equal("a", status.GetProperty("owner").GetString());
        Assert.Equal("not_held", stale.GetProperty("action").GetString());
        Assert.Equal("released", released.GetProperty("action").GetString());
        Assert.False(freed.GetProperty("held").GetBoolean());
        Assert.Equal(JsonValueKind.Null, freed.GetProperty("owner").ValueKind);
    }

    // Test kind: state-based unit test (CQRS guardrail: status is a query, acquire and release are commands).
    [Fact]
    public void LoopLeaseStatusIsAQueryAndAcquireAndReleaseAreCommands()
    {
        // Act
        EngineDispatchKind[] kinds = LeaseMethods
            .Select(EngineMethods.Classify)
            .ToArray();

        // Assert
        Assert.Equal([EngineDispatchKind.Query, EngineDispatchKind.Command, EngineDispatchKind.Command], kinds);
    }
}
