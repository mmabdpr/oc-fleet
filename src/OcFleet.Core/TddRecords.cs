namespace OcFleet.Core;

/// <summary>The kind of test-first record a worker stores on a task.</summary>
public enum TddKind
{
    /// <summary>Tests were written first and fail for the expected reason.</summary>
    Red,

    /// <summary>The same tests pass after the implementation.</summary>
    Green,

    /// <summary>The task has no testable behavior; a reason is recorded instead.</summary>
    Skip,

    /// <summary>Maps one acceptance criterion (in the reason) to the tests that prove it.</summary>
    Map,

    /// <summary>The mapped tests fail when the production change is reverted.</summary>
    Revert,
}

/// <summary>
/// A worker's claim about one test run. The engine stores it and never runs the
/// command itself.
/// </summary>
public sealed record TddRecordRequest
{
    public required TddKind Kind { get; init; }

    /// <summary>The test command that was run (required for red and green).</summary>
    public string Command { get; init; } = string.Empty;

    /// <summary>Failing test names for red; the tests that passed for green.</summary>
    public IReadOnlyList<string> Tests { get; init; } = [];

    /// <summary>Failure reason for red, or the required skip reason.</summary>
    public string Reason { get; init; } = string.Empty;

    public string Actor { get; init; } = "worker";
}

/// <summary>Pure validation and phase derivation for test-first records.</summary>
public static class TddRules
{
    public const string NoPhase = "none";

    public static string EventKind(TddKind kind) => kind switch
    {
        TddKind.Red => "tdd_red",
        TddKind.Green => "tdd_green",
        TddKind.Skip => "tdd_skip",
        TddKind.Map => "tdd_map",
        TddKind.Revert => "tdd_revert",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "unknown tdd kind"),
    };

    /// <summary>The phase an event kind moves a task to, or none for other events.</summary>
    public static string PhaseOf(string eventKind) => eventKind switch
    {
        "tdd_red" => "red",
        "tdd_green" => "green",
        "tdd_skip" => "skipped",
        "tdd_map" => "mapped",
        "tdd_revert" => "reverted",
        _ => NoPhase,
    };

    /// <summary>Returns a description of what is missing, or null when the record is valid.</summary>
    public static string? Validate(TddRecordRequest request)
    {
        if (request.Kind == TddKind.Skip)
        {
            return string.IsNullOrWhiteSpace(request.Reason) ? "a skip needs a reason" : null;
        }

        if (request.Kind == TddKind.Map)
        {
            if (string.IsNullOrWhiteSpace(request.Reason))
            {
                return "a map needs the acceptance criterion in the reason";
            }

            return request.Tests.All(string.IsNullOrWhiteSpace) ? "a map needs the tests that prove the criterion" : null;
        }

        if (string.IsNullOrWhiteSpace(request.Command))
        {
            return "the test command is required";
        }

        return request.Kind switch
        {
            TddKind.Red when request.Tests.All(string.IsNullOrWhiteSpace) => "red needs the failing tests",
            TddKind.Revert when request.Tests.All(string.IsNullOrWhiteSpace) => "revert needs the tests that fail without the change",
            _ => null,
        };
    }
}
