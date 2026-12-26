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
public sealed partial record LogPipelineOptions
{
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
        ValidateInstance();
        ValidateBuild();
        ValidateProcess();
        ValidateMinimumLevel();
        ValidateBatchMaxRecords();
        ValidateBatchMaxPayloadBytes();
        ValidateSinkRetryAttempts();
        ValidateSinkRetryDelay();
        ValidateSinkRetryBudget();
        ValidateSinkRetryDelayBudget();
        ValidateDrainTimeProvider();
        ValidateDrainTimeout();
    }

    private void ValidateInstance()
    {
        if (Instance is null || Instance.Length != 32 || !InstancePattern().IsMatch(Instance))
        {
            throw InvalidArgumentException(
                "instance must be a generated 32-character lowercase hexadecimal identifier",
                nameof(Instance));
        }
    }

    private void ValidateBuild()
    {
        if (string.IsNullOrEmpty(Build) || Build.Length > 64 || !BuildPattern().IsMatch(Build))
        {
            throw InvalidArgumentException(
                "build must be a semantic version with an optional alpha, beta, or rc prerelease and an optional lowercase hexadecimal build stamp",
                nameof(Build));
        }
    }

    private void ValidateProcess()
    {
        if (!Enum.IsDefined(Process))
        {
            throw OutOfRange(nameof(Process));
        }
    }

    private void ValidateMinimumLevel()
    {
        if (!Enum.IsDefined(MinimumLevel))
        {
            throw OutOfRange(nameof(MinimumLevel));
        }
    }

    private void ValidateBatchMaxRecords()
    {
        if (BatchMaxRecords <= 0 || BatchMaxRecords > LogLimits.BatchMaxRecords)
        {
            throw OutOfRange(nameof(BatchMaxRecords));
        }
    }

    private void ValidateBatchMaxPayloadBytes()
    {
        if (BatchMaxPayloadBytes < LogLimits.RecordMaxBytes
            || BatchMaxPayloadBytes > LogLimits.PayloadMaxBytes)
        {
            throw OutOfRange(nameof(BatchMaxPayloadBytes));
        }
    }

    private void ValidateSinkRetryAttempts()
    {
        if (SinkRetryAttempts < 1)
        {
            throw OutOfRange(nameof(SinkRetryAttempts));
        }
    }

    private void ValidateSinkRetryDelay()
    {
        if (SinkRetryDelay <= TimeSpan.Zero)
        {
            throw OutOfRange(nameof(SinkRetryDelay));
        }
    }

    private void ValidateSinkRetryBudget()
    {
        if (SinkRetryBudget <= TimeSpan.Zero
            || SinkRetryBudget > TimeSpan.FromSeconds(1))
        {
            throw OutOfRange(
                nameof(SinkRetryBudget),
                "the sink retry budget must be positive and must not exceed one second");
        }
    }

    private void ValidateSinkRetryDelayBudget()
    {
        if (SinkRetryDelay >= SinkRetryBudget)
        {
            throw OutOfRange(
                nameof(SinkRetryDelay),
                "the sink retry delay must be shorter than the retry budget");
        }
    }

    private void ValidateDrainTimeProvider()
    {
        if (DrainTimeProvider is null)
        {
            throw NullArgument(nameof(DrainTimeProvider));
        }
    }

    private void ValidateDrainTimeout()
    {
        if (DrainTimeout <= TimeSpan.Zero || DrainTimeout > TimeSpan.FromSeconds(5))
        {
            throw OutOfRange(
                nameof(DrainTimeout),
                "the drain timeout must be positive and must not exceed five seconds");
        }
    }

    [GeneratedRegex(
        @"\A[0-9a-f]{32}\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex InstancePattern();

    [GeneratedRegex(
        @"\A(?:0|[1-9][0-9]{0,3})\.(?:0|[1-9][0-9]{0,3})\.(?:0|[1-9][0-9]{0,3})(?:-(?:alpha|beta|rc)(?:\.[0-9]{1,4})?)?(?:\+[0-9a-f]{7,40})?\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex BuildPattern();

    private static ArgumentException InvalidArgumentException(string paramName, string message) =>
        new(message, paramName);

    private static ArgumentOutOfRangeException OutOfRange(string paramName) => new(paramName);

    private static ArgumentOutOfRangeException OutOfRange(string paramName, string message) =>
        new(paramName, message);

    private static ArgumentNullException NullArgument(string paramName) => new(paramName);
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
