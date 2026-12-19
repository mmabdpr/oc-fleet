namespace OcFleet.Diagnostics;

/// <summary>
/// Reported to flush callers when the logging pipeline could not prove that a
/// sink flush completed, either because the sink failed or because shutdown
/// abandoned the boundary. The failure never escapes the producer's write path.
/// </summary>
public sealed class LogFlushException : Exception
{
    public LogFlushException()
        : base("the logging pipeline could not complete a sink flush")
    {
    }

    public LogFlushException(string message)
        : base(message)
    {
    }

    public LogFlushException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
