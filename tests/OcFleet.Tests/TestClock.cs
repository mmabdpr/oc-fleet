using OcFleet.Core;

namespace OcFleet.Tests;

/// <summary>
/// Shared clock helpers for tests that need an injected time source.
/// </summary>
internal static class TestClocks
{
    public static IClock Real() => new SystemClock();

    public static TestClock Fixed(DateTimeOffset utcNow) => new(utcNow);

    public static TestClock Fixed(string timestamp) =>
        new(FleetTime.Parse(timestamp) ?? throw new ArgumentException("invalid timestamp", nameof(timestamp)));
}

/// <summary>
/// Deterministic clock that records sleeps and advances its own time by the
/// slept duration, so a deadline loop driven by <see cref="TestClocks.Fixed"/>
/// terminates the same way it would against the real clock.
/// </summary>
internal sealed class TestClock(DateTimeOffset utcNow) : IClock
{
    public DateTimeOffset UtcNow { get; set; } = utcNow;

    public List<TimeSpan> Sleeps { get; } = [];

    public void Sleep(TimeSpan duration)
    {
        Sleeps.Add(duration);
        UtcNow += duration;
    }

    public void Advance(TimeSpan duration) => UtcNow += duration;
}

internal sealed class TestMonotonicClock : IMonotonicClock
{
    public TimeSpan Elapsed { get; set; }

    public void Advance(TimeSpan duration) => Elapsed += duration;
}

/// <summary>
/// Test kind: state-based unit test of the deterministic clock
/// test helper. A fixed clock that does not move on sleep would spin any
/// deadline loop under test.
/// </summary>
public sealed class TestClockTests
{
    [Fact]
    public void SleepAdvancesUtcNowByTheSleptDuration()
    {
        // Arrange
        var clock = TestClocks.Fixed("2026-01-02T03:04:05Z");
        var start = clock.UtcNow;

        // Act
        clock.Sleep(TimeSpan.FromSeconds(30));

        // Assert
        Assert.Equal(start.AddSeconds(30), clock.UtcNow);
        Assert.Equal([TimeSpan.FromSeconds(30)], clock.Sleeps);
    }
}
