using OcFleet.Core.Logging;

namespace OcFleet.Diagnostics;

/// <summary>Immutable pipeline configuration. Validate is called once by the composition root.</summary>
public sealed record LogPipelineOptions
{
    public string Instance { get; init; } = string.Empty;

    public LogProcess Process { get; init; } = LogProcess.Engine;

    public string Build { get; init; } = string.Empty;

    public LogLevel MinimumLevel { get; init; } = LogLevel.Debug;

    public int BatchMaxRecords { get; init; } = LogLimits.BatchMaxRecords;

    public int BatchMaxPayloadBytes { get; init; } = LogLimits.PayloadMaxBytes;

    public int SinkRetryAttempts { get; init; } = 20;

    public TimeSpan SinkRetryDelay { get; init; } = TimeSpan.FromMilliseconds(50);

    public TimeSpan DrainTimeout { get; init; } = TimeSpan.FromSeconds(1);

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Instance) || Instance.Length > 64)
        {
            throw new ArgumentException("instance must be a non-empty opaque identifier", nameof(Instance));
        }

        if (string.IsNullOrWhiteSpace(Build) || Build.Length > 64)
        {
            throw new ArgumentException("build must be a non-empty product version", nameof(Build));
        }

        if (!Enum.IsDefined(Process))
        {
            throw new ArgumentOutOfRangeException(nameof(Process));
        }

        if (!Enum.IsDefined(MinimumLevel))
        {
            throw new ArgumentOutOfRangeException(nameof(MinimumLevel));
        }

        if (BatchMaxRecords <= 0 || BatchMaxRecords > LogLimits.BatchMaxRecords)
        {
            throw new ArgumentOutOfRangeException(nameof(BatchMaxRecords));
        }

        if (BatchMaxPayloadBytes < LogLimits.RecordMaxBytes
            || BatchMaxPayloadBytes > LogLimits.PayloadMaxBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(BatchMaxPayloadBytes));
        }

        if (SinkRetryAttempts < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(SinkRetryAttempts));
        }

        if (SinkRetryDelay <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(SinkRetryDelay));
        }

        if (SinkRetryDelay * SinkRetryAttempts > TimeSpan.FromSeconds(1))
        {
            throw new ArgumentOutOfRangeException(
                nameof(SinkRetryAttempts),
                "the total sink retry budget must not exceed one second");
        }

        if (DrainTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(DrainTimeout));
        }
    }
}

/// <summary>Point-in-time pipeline accounting.</summary>
public sealed record LogPipelineStats(
    long Accepted,
    long Filtered,
    long Dropped,
    long Batches,
    long SinkFailures,
    LogQueueSnapshot Queue,
    LogDropTelemetry Drops);
