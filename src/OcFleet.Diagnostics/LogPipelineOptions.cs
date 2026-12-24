using System.Text.RegularExpressions;
using OcFleet.Core.Logging;

namespace OcFleet.Diagnostics;

/// <summary>
/// Immutable pipeline configuration. Validate is called once by the composition
/// root. Producer identity and build metadata are strict, opaque wire values:
/// instance identifiers are generated 32-character lowercase hex values and
/// build strings are semantic versions, so a path, credential, or free text can
/// never reach the default sink through configuration.
/// </summary>
public sealed record LogPipelineOptions
{
    private static readonly Regex InstancePattern = new(
        @"\A[0-9a-f]{32}\z",
        RegexOptions.CultureInvariant);

    private static readonly Regex BuildPattern = new(
        @"\A(?:0|[1-9][0-9]{0,3})\.(?:0|[1-9][0-9]{0,3})\.(?:0|[1-9][0-9]{0,3})(?:-(?:alpha|beta|rc)(?:\.[0-9]{1,4})?)?(?:\+[0-9a-f]{7,40})?\z",
        RegexOptions.CultureInvariant);

    /// <summary>Opaque installation instance identifier.</summary>
    public string Instance { get; init; } = string.Empty;

    public LogProcess Process { get; init; } = LogProcess.Engine;

    /// <summary>Product semantic version, for example 1.4.0 or 1.4.0-rc.1.</summary>
    public string Build { get; init; } = string.Empty;

    public LogLevel MinimumLevel { get; init; } = LogLevel.Debug;

    public int BatchMaxRecords { get; init; } = LogLimits.BatchMaxRecords;

    public int BatchMaxPayloadBytes { get; init; } = LogLimits.PayloadMaxBytes;

    public int SinkRetryAttempts { get; init; } = 20;

    public TimeSpan SinkRetryDelay { get; init; } = TimeSpan.FromMilliseconds(50);

    /// <summary>
    /// Elapsed-time ceiling for one batch, covering sink calls and retry delays.
    /// A batch that cannot complete inside the budget is dropped as a timeout.
    /// </summary>
    public TimeSpan SinkRetryBudget { get; init; } = TimeSpan.FromSeconds(1);

    public TimeSpan DrainTimeout { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Clock that starts the shutdown drain deadline. Production uses the
    /// system clock; tests supply a manual provider so the deadline fires only
    /// when the test releases it.
    /// </summary>
    public TimeProvider DrainTimeProvider { get; init; } = TimeProvider.System;

    /// <summary>Creates a new opaque installation identifier for fresh installs.</summary>
    public static string NewInstanceId() => Guid.NewGuid().ToString("n");

    public void Validate()
    {
        if (Instance is null || Instance.Length != 32 || !InstancePattern.IsMatch(Instance))
        {
            throw new ArgumentException(
                "instance must be a generated 32-character lowercase hexadecimal identifier",
                nameof(Instance));
        }

        if (Build is null
            || Build.Length == 0
            || Build.Length > 64
            || !BuildPattern.IsMatch(Build))
        {
            throw new ArgumentException(
                "build must be a semantic version with an optional alpha, beta, or rc prerelease and an optional lowercase hexadecimal build stamp",
                nameof(Build));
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

        if (SinkRetryBudget <= TimeSpan.Zero
            || SinkRetryBudget > TimeSpan.FromSeconds(1))
        {
            throw new ArgumentOutOfRangeException(
                nameof(SinkRetryBudget),
                "the sink retry budget must be positive and must not exceed one second");
        }

        if (SinkRetryDelay >= SinkRetryBudget)
        {
            throw new ArgumentOutOfRangeException(
                nameof(SinkRetryDelay),
                "the sink retry delay must be shorter than the retry budget");
        }

        if (DrainTimeProvider is null)
        {
            throw new ArgumentNullException(nameof(DrainTimeProvider));
        }

        if (DrainTimeout <= TimeSpan.Zero || DrainTimeout > TimeSpan.FromSeconds(5))
        {
            throw new ArgumentOutOfRangeException(
                nameof(DrainTimeout),
                "the drain timeout must be positive and must not exceed five seconds");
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
