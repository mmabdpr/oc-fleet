namespace OcFleet.Core;

/// <summary>A user-facing, recoverable fleet error.</summary>
public sealed class FleetException(string message, string code = "error", IReadOnlyList<string>? alsoCodes = null)
    : Exception(message)
{
    /// <summary>The primary, long-standing machine-readable error code.</summary>
    public string Code { get; } = code;

    /// <summary>
    /// Additional codes emitted alongside <see cref="Code"/> while a code is being
    /// renamed, so clients can move to the new name before the old one is retired.
    /// </summary>
    public IReadOnlyList<string> AlsoCodes { get; } = alsoCodes ?? [];

    /// <summary>The error code of a task that is not in progress, under its status name.</summary>
    public const string TaskNotInProgress = "task_not_in_progress";

    /// <summary>Creates the error for an operation that needs a task in progress.</summary>
    public static FleetException NotInProgress(string taskId) =>
        new(
            $"{taskId} is not in progress (codes: not_in_progress, {TaskNotInProgress})",
            "not_in_progress",
            [TaskNotInProgress]);
}
