namespace BoardPrototype.Core;

/// <summary>
/// Owned native-host surface used by the framework-neutral host controller.
/// The controller decides when to render, capture evidence, or close; the
/// adapter owns the UI framework calls.
/// </summary>
public interface IBoardHostSurface
{
    void SetTitle(string title);

    void ShowView(BoardView view, BoardViewActions actions);

    void CaptureScreenshot(string path);

    void Close();
}

/// <summary>
/// Owned scheduling port for host timers and dispatcher work.
/// </summary>
public interface IBoardHostScheduler
{
    IBoardHostTimer Schedule(TimeSpan interval, Action tick);

    void Post(Action action);

    void RunOnce(TimeSpan delay, Action action);
}

/// <summary>
/// Owned timer handle returned by the host scheduler.
/// </summary>
public interface IBoardHostTimer
{
    void Start();

    void Halt();
}

/// <summary>
/// Owned process environment used for runtime evidence payloads.
/// </summary>
public interface IBoardHostEnvironment
{
    int ProcessId { get; }

    DateTimeOffset UtcNow { get; }
}

/// <summary>
/// Default host environment backed by the current process and UTC clock.
/// </summary>
public sealed class SystemBoardHostEnvironment : IBoardHostEnvironment
{
    public int ProcessId => Environment.ProcessId;

    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
}

/// <summary>
/// Owned diagnostics port for non-fatal host failures such as an unwritable
/// ready file or a failed screenshot capture.
/// </summary>
public interface IBoardHostDiagnostics
{
    void Report(string message, Exception exception);
}

/// <summary>
/// Diagnostics writer that reports host runtime failures to a supplied text
/// writer, usually standard error at the native composition root.
/// </summary>
public sealed class SystemBoardHostDiagnostics(TextWriter output) : IBoardHostDiagnostics
{
    public void Report(string message, Exception exception) =>
        output.WriteLine($"board host: {message}: {exception.Message}");
}
