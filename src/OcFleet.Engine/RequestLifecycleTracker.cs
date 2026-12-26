using System.Diagnostics;
using System.Globalization;
using OcFleet.Core.Logging;

namespace OcFleet.Engine;

/// <summary>
/// The request that most recently held the engine loop: its logical method and
/// the monotonic timestamp at which it started dispatching.
/// </summary>
internal readonly record struct BusyRequest(string Method, long StartedAt);

/// <summary>Field values for the request-started event.</summary>
internal readonly record struct RequestStartTiming(
    long QueueWaitMs,
    string? BusyMethod,
    long? BusyAgeMs);

/// <summary>
/// Pure timing arithmetic and request-id allocation for the request lifecycle
/// events. All timestamps are <see cref="Stopwatch.GetTimestamp"/> values that
/// the caller supplies, so nothing here reads a clock or writes a log.
/// </summary>
/// <remarks>
/// Safe to share between requests served concurrently. A request is
/// "received" when the loop obtains its line, not when the client wrote it: time a line
/// spent in the operating-system pipe behind a running command is not visible
/// here. Queue wait therefore measures the in-loop time from receipt to the
/// start of dispatch, and the busy entry reports the previous request that
/// held the loop when that wait is longer than <see cref="BusyWaitThresholdMs"/>.
/// </remarks>
internal sealed class RequestLifecycleTracker
{
    /// <summary>
    /// A request whose receipt-to-start wait is longer than this many
    /// milliseconds reports the busy method and its age.
    /// </summary>
    internal const long BusyWaitThresholdMs = 50;

    private readonly object gate = new();
    private long sequence;
    private BusyRequest? busy;

    /// <summary>Starts tracking one received request.</summary>
    internal RequestLifecycle Begin(long receivedAt)
    {
        var id = string.Create(CultureInfo.InvariantCulture, $"r{Interlocked.Increment(ref sequence)}");
        return new RequestLifecycle(this, id, receivedAt);
    }

    /// <summary>The previous request that held the loop, if any.</summary>
    internal BusyRequest? Busy
    {
        get
        {
            lock (gate)
            {
                return busy;
            }
        }
    }

    internal void Remember(BusyRequest request)
    {
        lock (gate)
        {
            busy = request;
        }
    }

    /// <summary>
    /// Computes the request-started field values. Busy fields are present only
    /// when the wait exceeds <see cref="BusyWaitThresholdMs"/> and a busy entry
    /// exists.
    /// </summary>
    internal static RequestStartTiming MeasureStart(long receivedAt, long startedAt, BusyRequest? busy)
    {
        var wait = ElapsedMs(receivedAt, startedAt);
        return wait > BusyWaitThresholdMs && busy is { } entry
            ? new RequestStartTiming(wait, entry.Method, ElapsedMs(entry.StartedAt, startedAt))
            : new RequestStartTiming(wait, null, null);
    }

    /// <summary>Whole milliseconds between two monotonic timestamps, never negative.</summary>
    internal static long ElapsedMs(long from, long to) =>
        Math.Max(0L, (long)Stopwatch.GetElapsedTime(from, to).TotalMilliseconds);
}

/// <summary>
/// One request's lifecycle. Emits received, started and finished in that
/// order, each at most once; a request that fails before it starts still gets
/// its received and finished events so every received request finishes once.
/// </summary>
internal sealed class RequestLifecycle
{
    private readonly RequestLifecycleTracker tracker;
    private readonly long receivedAt;
    private bool receivedLogged;
    private bool finished;
    private BusyRequest? startedEntry;
    private long? queueWaitMs;

    internal RequestLifecycle(RequestLifecycleTracker tracker, string id, long receivedAt)
    {
        this.tracker = tracker;
        this.receivedAt = receivedAt;
        Id = id;
    }

    internal string Id { get; }

    /// <summary>Emits the received event once, as soon as an operation exists.</summary>
    internal void Received(IEngineLog log, OperationContext operation, string? method)
    {
        if (receivedLogged)
        {
            return;
        }

        receivedLogged = true;
        log.RequestReceived(operation, Id, method);
    }

    /// <summary>Emits the started event just before the engine dispatches.</summary>
    internal void Started(IEngineLog log, OperationContext operation, string method, long now)
    {
        startedEntry = new BusyRequest(method, now);
        RequestStartTiming timing = RequestLifecycleTracker.MeasureStart(receivedAt, now, tracker.Busy);
        queueWaitMs = timing.QueueWaitMs;
        log.RequestStarted(operation, Id, method, timing.QueueWaitMs, timing.BusyMethod, timing.BusyAgeMs);
    }

    /// <summary>
    /// Emits the finished event exactly once. Duration runs from dispatch start
    /// (or from receipt when the request failed before it started).
    /// </summary>
    internal void Finished(
        IEngineLog log,
        OperationContext operation,
        string? method,
        LogOutcome outcome,
        string? errorCode,
        long now)
    {
        if (finished)
        {
            return;
        }

        finished = true;
        Received(log, operation, method);
        log.RequestFinished(
            operation,
            Id,
            method,
            queueWaitMs,
            RequestLifecycleTracker.ElapsedMs(startedEntry?.StartedAt ?? receivedAt, now),
            outcome,
            errorCode);
        if (startedEntry is { } entry)
        {
            tracker.Remember(entry);
        }
    }
}
