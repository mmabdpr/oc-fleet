using System.Diagnostics;
using OcFleet.Core.Logging;

namespace OcFleet.Diagnostics;

/// <summary>
/// The only adapter that reads the monotonic system clock or waits on a real
/// timer for the sink retry budget. It is wired once at the composition root;
/// the pipeline depends only on <see cref="ILogTimeSource"/>.
/// </summary>
public sealed class SystemLogTimeSource : ILogTimeSource
{
    public long GetTimestamp() => Stopwatch.GetTimestamp();

    public TimeSpan GetElapsedTime(long startTimestamp) => Stopwatch.GetElapsedTime(startTimestamp);

    public Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken) =>
        Task.Delay(delay, cancellationToken);
}
