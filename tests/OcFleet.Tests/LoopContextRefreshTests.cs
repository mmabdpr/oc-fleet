using OcFleet.Core;

namespace OcFleet.Tests;

// Test kind: state-based unit tests; the policy is pure and the tracker takes a fake clock.
public sealed class LoopContextRefreshTests
{
    private static readonly DateTimeOffset Start = new(2026, 1, 5, 12, 0, 0, TimeSpan.Zero);
    private static readonly LoopRefreshThresholds Limits = new(TimeSpan.FromHours(4), 150_000);

    private sealed class FakeClock(DateTimeOffset start) : IClock
    {
        public DateTimeOffset Now { get; set; } = start;

        public DateTimeOffset UtcNow => Now;

        public void Sleep(TimeSpan duration) => Now += duration;
    }

    private static LoopContextFacts Stale(
        TimeSpan? age = null,
        long? tokens = 10,
        bool? disagreement = false,
        int? workers = 0,
        int? reviewers = 0,
        int? architects = 0,
        int? deliveries = 0,
        int? merges = 0,
        bool? tool = false) =>
        new(age ?? TimeSpan.FromHours(5), tokens, disagreement, workers, reviewers, architects, deliveries, merges, tool);

    private sealed class LoopContextRows : IEnumerable<object[]>
    {
        public IEnumerator<object[]> GetEnumerator()
        {
            yield return [Stale(), LoopRefreshAction.Refresh, LoopRefreshReasons.ContextAge];
            yield return [Stale(age: TimeSpan.FromHours(4)), LoopRefreshAction.Refresh, LoopRefreshReasons.ContextAge];
            yield return [Stale(age: TimeSpan.FromHours(1), tokens: 150_000), LoopRefreshAction.Refresh, LoopRefreshReasons.ContextSize];
            yield return [Stale(age: TimeSpan.FromHours(1), disagreement: true), LoopRefreshAction.Refresh, LoopRefreshReasons.BlockDisagreement];
            yield return [Stale(age: TimeSpan.FromHours(1)), LoopRefreshAction.Keep, LoopRefreshReasons.Fresh];
            yield return [Stale(workers: 1), LoopRefreshAction.Defer, LoopRefreshReasons.WorkersInFlight];
            yield return [Stale(reviewers: 2), LoopRefreshAction.Defer, LoopRefreshReasons.ReviewersInFlight];
            yield return [Stale(architects: 1), LoopRefreshAction.Defer, LoopRefreshReasons.ArchitectsInFlight];
            yield return [Stale(deliveries: 1), LoopRefreshAction.Defer, LoopRefreshReasons.DeliveryPending];
            yield return [Stale(merges: 1), LoopRefreshAction.Defer, LoopRefreshReasons.MergePending];
            yield return [Stale(tool: true), LoopRefreshAction.Defer, LoopRefreshReasons.ToolInFlight];
            yield return [Stale(workers: null), LoopRefreshAction.Defer, LoopRefreshReasons.UnknownField];
            yield return [Stale(reviewers: null), LoopRefreshAction.Defer, LoopRefreshReasons.UnknownField];
            yield return [Stale(architects: null), LoopRefreshAction.Defer, LoopRefreshReasons.UnknownField];
            yield return [Stale(deliveries: null), LoopRefreshAction.Defer, LoopRefreshReasons.UnknownField];
            yield return [Stale(merges: null), LoopRefreshAction.Defer, LoopRefreshReasons.UnknownField];
            yield return [Stale(tool: null), LoopRefreshAction.Defer, LoopRefreshReasons.UnknownField];
            yield return [Stale(tokens: null), LoopRefreshAction.Defer, LoopRefreshReasons.UnknownField];
            yield return [Stale(disagreement: null), LoopRefreshAction.Defer, LoopRefreshReasons.UnknownField];
            yield return
            [
                new LoopContextFacts(null, 10, false, 0, 0, 0, 0, 0, false),
                LoopRefreshAction.Defer,
                LoopRefreshReasons.UnknownField,
            ];
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    [Theory]
    [ClassData(typeof(LoopContextRows))]
    public void PolicyDecidesFromTheFacts(LoopContextFacts facts, LoopRefreshAction action, string reason)
    {
        // Arrange
        var expected = new LoopRefreshDecision(action, reason);

        // Act
        LoopRefreshDecision decision = LoopContextRefreshPolicy.Decide(facts, Limits);

        // Assert
        Assert.Equal(expected, decision);
    }

    [Fact]
    public void ZeroLimitsDisableTheAgeAndSizeChecks()
    {
        // Arrange
        LoopContextFacts facts = Stale(age: TimeSpan.FromDays(9), tokens: 9_000_000);

        // Act
        LoopRefreshDecision decision = LoopContextRefreshPolicy.Decide(facts, new LoopRefreshThresholds(TimeSpan.Zero, 0));

        // Assert
        Assert.Equal(LoopRefreshAction.Keep, decision.Action);
    }

    [Fact]
    public void TrackerKeepsTheFirstDeferralTimeAndTheLatestReason()
    {
        // Arrange
        var clock = new FakeClock(Start);
        var tracker = new LoopRefreshTracker(clock);
        tracker.Record(new LoopRefreshDecision(LoopRefreshAction.Defer, LoopRefreshReasons.ToolInFlight));
        clock.Now = Start.AddMinutes(5);

        // Act
        tracker.Record(new LoopRefreshDecision(LoopRefreshAction.Defer, LoopRefreshReasons.WorkersInFlight));

        // Assert
        Assert.Equal(new LoopRefreshSnapshot(LoopRefreshReasons.WorkersInFlight, Start, false), tracker.Snapshot(60));
    }

    [Theory]
    [InlineData(LoopRefreshAction.Refresh)]
    [InlineData(LoopRefreshAction.Keep)]
    public void TrackerForgetsTheDeferralOnceItEnds(LoopRefreshAction ending)
    {
        // Arrange
        var tracker = new LoopRefreshTracker(new FakeClock(Start));
        tracker.Record(new LoopRefreshDecision(LoopRefreshAction.Defer, LoopRefreshReasons.ToolInFlight));

        // Act
        tracker.Record(new LoopRefreshDecision(ending, LoopRefreshReasons.ContextAge));

        // Assert
        Assert.Equal(new LoopRefreshSnapshot(null, null, false), tracker.Snapshot(60));
    }

    [Theory]
    [InlineData(59, 60, false)]
    [InlineData(60, 60, true)]
    [InlineData(600, 0, false)]
    [InlineData(600, -1, false)]
    public void TrackerWarnsOnlyAtOrPastTheLimit(int minutes, int limit, bool exceeded)
    {
        // Arrange
        var clock = new FakeClock(Start);
        var tracker = new LoopRefreshTracker(clock);
        tracker.Record(new LoopRefreshDecision(LoopRefreshAction.Defer, LoopRefreshReasons.ToolInFlight));
        clock.Now = Start.AddMinutes(minutes);

        // Act
        LoopRefreshSnapshot snapshot = tracker.Snapshot(limit);

        // Assert
        Assert.Equal(exceeded, snapshot.MaxDeferralExceeded);
    }

    [Fact]
    public void SnapshotNeverAdvancesTheTimer()
    {
        // Arrange
        var clock = new FakeClock(Start);
        var tracker = new LoopRefreshTracker(clock);
        clock.Now = Start.AddHours(3);

        // Act
        LoopRefreshSnapshot snapshot = tracker.Snapshot(60);

        // Assert
        Assert.Equal(new LoopRefreshSnapshot(null, null, false), snapshot);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    public void NoSessionHasNothingToCompareAgainst(string? session)
    {
        // Arrange
        var tracker = new LoopRefreshTracker(new FakeClock(Start));

        // Act
        var disagreement = tracker.BlockDisagreement(session, ["a"]);

        // Assert
        Assert.Null(disagreement);
    }

    [Fact]
    public void ABlockedSetThatChangedSinceTheSessionBeganDisagrees()
    {
        // Arrange
        var tracker = new LoopRefreshTracker(new FakeClock(Start));
        _ = tracker.BlockDisagreement("ses-1", ["b", "a"]);

        // Act
        var disagreement = tracker.BlockDisagreement("ses-1", ["a"]);

        // Assert
        Assert.True(disagreement);
    }

    [Fact]
    public void TheSameBlockedSetInAnyOrderAgrees()
    {
        // Arrange
        var tracker = new LoopRefreshTracker(new FakeClock(Start));
        _ = tracker.BlockDisagreement("ses-1", ["b", "a"]);

        // Act
        var disagreement = tracker.BlockDisagreement("ses-1", ["a", "b"]);

        // Assert
        Assert.False(disagreement);
    }

    [Fact]
    public void ANewSessionStartsFromItsOwnBaseline()
    {
        // Arrange
        var tracker = new LoopRefreshTracker(new FakeClock(Start));
        _ = tracker.BlockDisagreement("ses-1", ["a"]);

        // Act
        var disagreement = tracker.BlockDisagreement("ses-2", ["a", "b"]);

        // Assert
        Assert.False(disagreement);
    }
}
