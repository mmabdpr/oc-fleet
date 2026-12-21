namespace OcFleet.Core.Logging;

/// <summary>Kind of pseudonymous reference carried by an operation context.</summary>
public enum LogRefKind
{
    Workspace,
    Task,
    Session,
}

/// <summary>
/// Narrow port for installation-keyed pseudonymous references. Implementations
/// return a 32-character lowercase hexadecimal value or <see langword="null"/>
/// when no salt or identifier is available; they never return a raw identifier.
/// </summary>
public interface ILogRefHasher
{
    string? Hash(LogRefKind kind, string? identifier);
}
