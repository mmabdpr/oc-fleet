using System.Security.Cryptography;
using OcFleet.Core.Logging;

namespace OcFleet.Diagnostics;

/// <summary>
/// Ambient operation context installed once at a composition root. An
/// instance-level <see cref="AsyncLocal{T}"/> flows across awaits without
/// leaking between parallel operations; begin scopes restore the previous
/// value on disposal.
/// </summary>
public sealed class LogContextAccessor
{
    private readonly AsyncLocal<OperationContext?> current = new();

    public OperationContext? Current => current.Value;

    public IDisposable Begin(OperationContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        OperationContext? previous = current.Value;
        current.Value = context;
        return new Scope(this, previous);
    }

    private sealed class Scope : IDisposable
    {
        private readonly LogContextAccessor accessor;
        private readonly OperationContext? previous;
        private int disposed;

        public Scope(LogContextAccessor accessor, OperationContext? previous)
        {
            this.accessor = accessor;
            this.previous = previous;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
            {
                return;
            }

            accessor.current.Value = previous;
        }
    }
}

/// <summary>Mints W3C-shaped trace and span identifiers for a new operation.</summary>
public static class LogCorrelation
{
    public static string NewTraceId() =>
        Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    public static string NewSpanId() =>
        Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();

    public static OperationContext NewRoot(
        string? workspaceRef = null,
        string? taskRef = null,
        string? sessionRef = null)
    {
        return new OperationContext(
            NewTraceId(),
            NewSpanId(),
            parentSpanId: null,
            workspaceRef,
            taskRef,
            sessionRef);
    }

    public static OperationContext Child(OperationContext parent)
    {
        ArgumentNullException.ThrowIfNull(parent);
        return new OperationContext(
            parent.CorrelationId,
            NewSpanId(),
            parent.SpanId,
            parent.WorkspaceRef,
            parent.TaskRef,
            parent.SessionRef);
    }

    /// <summary>
    /// Builds the context for an ingested record from optional client trace
    /// fields and already-hashed references. Missing or invalid trace fields
    /// start a fresh root with the same references.
    /// </summary>
    public static OperationContext FromIngress(
        string? correlationId,
        string? spanId,
        string? parentSpanId = null,
        string? workspaceRef = null,
        string? taskRef = null,
        string? sessionRef = null)
    {
        try
        {
            return new OperationContext(
                correlationId ?? string.Empty,
                spanId ?? string.Empty,
                parentSpanId,
                workspaceRef,
                taskRef,
                sessionRef);
        }
        catch (ArgumentException)
        {
            return NewRoot(workspaceRef, taskRef, sessionRef);
        }
    }
}
