namespace OcFleet.Core;

/// <summary>A user-facing, recoverable fleet error.</summary>
public sealed class FleetException(string message, string code = "error") : Exception(message)
{
    public string Code { get; } = code;
}
