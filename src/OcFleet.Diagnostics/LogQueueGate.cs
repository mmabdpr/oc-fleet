namespace OcFleet.Diagnostics;

/// <summary>Narrow gate used by the bounded queue so admission can drop on contention.</summary>
public interface ILogQueueGate
{
    bool TryEnter();

    void Enter();

    void Release();
}

/// <summary>Production gate adapter. Dequeue and snapshots may block briefly; admission never does.</summary>
public sealed class MonitorLogQueueGate : ILogQueueGate
{
    private readonly object gate = new();

    public bool TryEnter() => Monitor.TryEnter(gate);

    public void Enter() => Monitor.Enter(gate);

    public void Release() => Monitor.Exit(gate);
}
