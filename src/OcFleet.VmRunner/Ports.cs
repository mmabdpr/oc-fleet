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

/// <summary>Exports one pinned commit of a clean workspace checkout for guest staging.</summary>
internal interface IGitCandidateSource
{
    GitCandidate Export(string workspace, string commit);
}

internal interface IVmDriver
{
    void Check();

    void VerifyIsolation();

    VmPowerState QueryState();

    bool CloneExists();

    bool HasOwnedClone();
    bool HasCloneReceipt();

    void Start();

    void Stop();

    void Delete();

    ProcessResult Execute(ExecCommand command);

    ProcessResult ExecuteAsRoot(ExecCommand command);

    void CopyIn(string hostDirectory, string guestDirectory, IReadOnlyList<string> excludes);

    void CopyOut(string guestDirectory, string hostDirectory, string approvedRoot);

    bool PathExists(string guestPath);
}

/// <summary>
/// One run ownership record for a VM. Active means another holder currently has the record
/// exclusively open.
/// </summary>
internal sealed record RunCandidate(string RunId, bool Active);

internal interface IRunLease : IDisposable
{
    string VmId { get; }

    string RunId { get; }

    /// <summary>
    /// Reads the guest root recorded in this exclusively held record, or null when the record is
    /// not a well-formed single guest_root line, is already cleared, or cannot be read.
    /// </summary>
    string? ReadGuestRoot();

    /// <summary>
    /// Removes only this run's ownership record. Idempotent; throws when the record cannot be
    /// removed so a failed clear is never reported as success.
    /// </summary>
    void Clear();
}

internal interface IPowerGateLease : IDisposable
{
    string VmId { get; }
}

internal interface IRunLock
{
    /// <summary>
    /// Creates and exclusively holds a new ownership record for this run on the VM, recording its
    /// guest root in the held record. Distinct run identities coexist; a duplicate identity or a
    /// storage failure fails closed, and a write failure removes the new record.
    /// </summary>
    IRunLease Acquire(string vmId, string runId, string guestRoot);

    /// <summary>
    /// Read-only: lists ownership records for the VM and classifies each as active (its record is
    /// exclusively held by a live holder) or stale. Storage failures propagate.
    /// </summary>
    IReadOnlyList<RunCandidate> Inspect(string vmId);

    /// <summary>
    /// Exclusively acquires a stale record so only one recovery can mutate it. Returns null when
    /// the record became active or vanished in the meantime; storage failures propagate.
    /// </summary>
    IRunLease? AcquireStale(string vmId, RunCandidate candidate);

    /// <summary>Read-only: true when another run's record for the VM is active.</summary>
    bool HasOtherActiveRuns(string vmId, string runId);

    /// <summary>
    /// Exclusively acquires the short-lived per-VM power gate that serializes the start power
    /// decision and the post-clear stop decision. Fails closed after a bounded wait.
    /// </summary>
    IPowerGateLease AcquirePowerGate(string vmId);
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
