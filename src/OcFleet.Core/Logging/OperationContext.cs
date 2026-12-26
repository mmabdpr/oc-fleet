using System.Text.RegularExpressions;

namespace OcFleet.Core.Logging;

/// <summary>
/// Immutable correlation and pseudonymous identity for one operation. Trace
/// and span values follow W3C trace context: 32 and 16 lowercase hexadecimal
/// characters. Workspace, task, and session references are installation-keyed
/// 128-bit pseudonyms, never raw identifiers.
/// </summary>
public sealed partial record OperationContext
{
    [GeneratedRegex(@"\A[0-9a-f]{32}\z", RegexOptions.CultureInvariant)]
    private static partial Regex TraceIdPattern();

    [GeneratedRegex(@"\A[0-9a-f]{16}\z", RegexOptions.CultureInvariant)]
    private static partial Regex SpanIdPattern();

    public OperationContext(
        string correlationId,
        string spanId,
        string? parentSpanId = null,
        string? workspaceRef = null,
        string? taskRef = null,
        string? sessionRef = null)
    {
        CorrelationId = ValidateCorrelation(correlationId, nameof(correlationId));
        SpanId = ValidateSpan(spanId, nameof(spanId));
        ParentSpanId = parentSpanId is null
            ? null
            : ValidateSpan(parentSpanId, nameof(parentSpanId));
        WorkspaceRef = workspaceRef is null
            ? null
            : ValidatePseudonym(workspaceRef, nameof(workspaceRef));
        TaskRef = taskRef is null
            ? null
            : ValidatePseudonym(taskRef, nameof(taskRef));
        SessionRef = sessionRef is null
            ? null
            : ValidatePseudonym(sessionRef, nameof(sessionRef));
    }

    public string CorrelationId { get; }

    public string SpanId { get; }

    public string? ParentSpanId { get; }

    public string? WorkspaceRef { get; }

    public string? TaskRef { get; }

    public string? SessionRef { get; }

    private static string ValidateCorrelation(string value, string name)
    {
        if (value is null || !TraceIdPattern().IsMatch(value) || IsAllZero(value))
        {
            throw new ArgumentException("correlation id must be 32 lowercase hex characters", name);
        }

        return value;
    }

    private static string ValidateSpan(string value, string name)
    {
        if (value is null || !SpanIdPattern().IsMatch(value) || IsAllZero(value))
        {
            throw new ArgumentException("span id must be 16 lowercase hex characters", name);
        }

        return value;
    }

    private static string ValidatePseudonym(string value, string name)
    {
        if (!TraceIdPattern().IsMatch(value) || IsAllZero(value))
        {
            throw new ArgumentException("pseudonym must be 32 lowercase hex characters", name);
        }

        return value;
    }

    private static bool IsAllZero(string value) => value.All(character => character == '0');
}
