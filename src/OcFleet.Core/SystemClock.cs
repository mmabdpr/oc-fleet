namespace OcFleet.Core;

/// <summary>
/// The only adapter allowed to read the system wall clock or block the calling
/// thread. It is wired once at each composition root; everything else depends on
/// <see cref="IClock"/>.
/// </summary>
public sealed class SystemClock : IClock
{
    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;

    public void Sleep(TimeSpan duration) => Thread.Sleep(duration);
}
