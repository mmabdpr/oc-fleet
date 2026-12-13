namespace CqrsSkeleton.Tests;

/// <summary>
/// Deliberate negative control: a read-side handler wired to a write port. The
/// architecture guard must reject it; if it ever stops doing so, this probe fails.
/// </summary>
public sealed class QueryHandlerDependingOnWriteStore(IOrderWriteStore writeStore)
{
    public IOrderWriteStore Store { get; } = writeStore;
}

/// <summary>
/// Deliberate negative control: a write-side handler with no write port. The
/// architecture guard must reject it.
/// </summary>
public sealed class CommandHandlerWithoutWriteStore(IOrderReadStore readStore)
{
    public IOrderReadStore Store { get; } = readStore;
}
