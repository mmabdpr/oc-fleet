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
/// Deterministic clock that records sleeps and can be advanced by tests.
/// </summary>
internal sealed class TestClock(DateTimeOffset utcNow) : IClock
{
    public DateTimeOffset UtcNow { get; set; } = utcNow;

    public List<TimeSpan> Sleeps { get; } = [];

    public void Sleep(TimeSpan duration) => Sleeps.Add(duration);

    public void Advance(TimeSpan duration) => UtcNow += duration;
}
