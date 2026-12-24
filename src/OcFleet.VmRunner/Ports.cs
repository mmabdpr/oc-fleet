namespace OcFleet.VmRunner;

internal interface IClock
{
    DateTimeOffset UtcNow { get; }
}

internal interface IRunIdSource
{
    string Next();
}

internal interface INonceSource
{
    string NextHex();
}

internal interface IAuditLog
{
    void Append(AuditRecord record);
}

internal interface IVmPolicyStore
{
    PolicyResult Load(string root);
}

internal interface IProcessHandle : IDisposable
{
    int Id { get; }

    bool HasExited { get; }

    int ExitCode { get; }

    string ReadStandardError();

    bool WaitForExit(int timeoutMilliseconds);

    void Kill();
}

internal interface IProcessPort
{
    ProcessResult Run(ProcessRequest request);

    IProcessHandle Start(ProcessRequest request);
}

internal interface IVmDriver
{
    void Check();

    void VerifyIsolation();

    VmPowerState QueryState();

    void Start();

    void Resume();

    void Stop();

    ProcessResult Execute(ExecCommand command);

    ProcessResult ExecuteAsRoot(ExecCommand command);

    void CopyIn(string hostDirectory, string guestDirectory, IReadOnlyList<string> excludes);

    void CopyOut(string guestDirectory, string hostDirectory, string approvedRoot);

    bool PathExists(string guestPath);
}

internal interface IRunLease : IDisposable
{
    /// <summary>
    /// Durably records, under the held lock, that a guest agent may be running. Throws when the
    /// record cannot be persisted so the caller never launches the agent.
    /// </summary>
    void MarkAgentInUse(string reason);

    /// <summary>
    /// Read-only: the reason recorded when the agent was marked in use, or null when no record
    /// exists. A record that exists but cannot be read throws instead of reading as absent.
    /// </summary>
    string? AgentInUseReason { get; }

    /// <summary>Removes the record after the agent exit is verified; throws if it cannot be removed.</summary>
    void ClearAgentInUse();
}

internal interface IRunLock
{
    IRunLease Acquire(string vmId);

    /// <summary>
    /// Takes the same exclusive lock as <see cref="Acquire"/> but does not refuse when an in-use
    /// record exists, so a recovery can inspect and, once the guest is verified, clear it. It
    /// throws when another run holds the lock.
    /// </summary>
    IRunLease Recover(string vmId);
}

internal interface IChannelFacts
{
    SocketInfo Lstat(string path);

    int? CurrentUid();

    bool CanWrite(string path);
}

internal interface IChannelClient
{
    string? ReadChannel(string path, string nonce);
}

internal interface IGuestHostProbe
{
    string SystemName { get; }

    string? ReadMacVirtualization();

    string? ReadTextFile(string path);
}

internal sealed record SocketInfo(bool Exists, bool IsSocket, int Uid);

internal interface IPathResolver
{
    string Canonical(string path);
}

internal interface IWaiter
{
    void Sleep(TimeSpan duration);
}

internal interface IHostGuard
{
    GuardResult Verify(string surface);
}
