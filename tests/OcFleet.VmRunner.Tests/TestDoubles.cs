using System.Text;

namespace OcFleet.VmRunner.Tests;

internal sealed class TestWorkspace : IDisposable
{
    public TestWorkspace()
    {
        Root = Path.Combine(Path.GetTempPath(), "oc-fleet-vm-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
    }

    public string Root { get; }

    public string PathFor(string relative) => Path.Combine(Root, relative);

    public void Dispose()
    {
        if (Directory.Exists(Root))
        {
            Directory.Delete(Root, recursive: true);
        }
    }
}

internal sealed class FakeProcessPort : IProcessPort
{
    public List<ProcessRequest> Requests { get; } = [];

    public Func<ProcessRequest, ProcessResult> RunHandler { get; set; } =
        _ => new ProcessResult(0, [], []);

    public Func<ProcessRequest, IProcessHandle> StartHandler { get; set; } =
        _ => new FakeProcessHandle();

    public ProcessResult Run(ProcessRequest request)
    {
        Requests.Add(request);
        return RunHandler(request);
    }

    public IProcessHandle Start(ProcessRequest request)
    {
        Requests.Add(request);
        return StartHandler(request);
    }
}

internal sealed class FakeProcessHandle : IProcessHandle
{
    public int Id { get; set; } = 4242;

    public bool HasExited { get; set; }

    public int ExitCode { get; set; }

    public string Stderr { get; set; } = string.Empty;

    public bool WaitResult { get; set; } = true;

    public int WaitExitCode { get; set; }

    public int KillCount { get; private set; }

    public bool Disposed { get; private set; }

    public bool WaitForExit(int timeoutMilliseconds)
    {
        if (WaitResult)
        {
            ExitCode = WaitExitCode;
            HasExited = true;
        }

        return WaitResult;
    }

    public string ReadStandardError() => Stderr;

    public void Kill() => KillCount++;

    public void Dispose() => Disposed = true;
}

internal sealed class FakeClock : IClock
{
    public DateTimeOffset UtcNow { get; set; } = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
}

internal sealed class FakeWaiter : IWaiter
{
    public List<TimeSpan> Sleeps { get; } = [];

    public Action<TimeSpan>? OnSleep { get; set; }

    public void Sleep(TimeSpan duration)
    {
        Sleeps.Add(duration);
        OnSleep?.Invoke(duration);
    }
}

internal sealed class FakeRunIdSource : IRunIdSource
{
    public string Value { get; set; } = "run-001";

    public int Calls { get; private set; }

    public string Next()
    {
        Calls++;
        return Value;
    }
}

internal sealed class FakeNonceSource : INonceSource
{
    public string Value { get; set; } = "0123456789abcdef0123456789abcdef";

    public string NextHex() => Value;
}

internal sealed class FakePolicyStore(PolicyResult result) : IVmPolicyStore
{
    public PolicyResult Load(string root) => result;
}

internal sealed class FakeVmDriver : IVmDriver
{
    public List<string> Operations { get; } = [];

    public List<ExecCommand> Executes { get; } = [];

    public List<string> CopyIns { get; } = [];

    public List<string> CopyOuts { get; } = [];

    public List<string> CopyOutRoots { get; } = [];

    public Action? StartCallback { get; set; }

    public Action? QueryStateCallback { get; set; }

    public Action? StopCallback { get; set; }

    public Action? DeleteCallback { get; set; }

    public VmPowerState State { get; set; } = VmPowerState.Stopped;

    public bool CloneExistsValue { get; set; }

    public bool HasOwnedCloneValue { get; set; } = true;

    public bool? HasCloneReceiptValue { get; set; }

    public Func<bool>? HasCloneReceiptHandler { get; set; }

    public Exception? QueryStateError { get; set; }

    public Exception? CloneExistsError { get; set; }

    public Exception? HasOwnedCloneError { get; set; }

    public Func<ExecCommand, ProcessResult> ExecuteHandler { get; set; } =
        _ => new ProcessResult(0, [], []);

    public Func<bool> PathExistsHandler { get; set; } = () => false;

    public Exception? CheckError { get; set; }

    public Exception? StartError { get; set; }

    public Exception? StopError { get; set; }

    public Exception? DeleteError { get; set; }

    public Exception? VerifyIsolationError { get; set; }

    public Exception? CopyInError { get; set; }

    public Exception? CopyOutError { get; set; }

    public Exception? PathExistsError { get; set; }

    public void Check()
    {
        Operations.Add("check");
        if (CheckError is not null)
        {
            throw CheckError;
        }
    }

    public void VerifyIsolation()
    {
        Operations.Add("verify-isolation");
        if (VerifyIsolationError is not null)
        {
            throw VerifyIsolationError;
        }
    }

    public VmPowerState QueryState()
    {
        Operations.Add("query-state");
        QueryStateCallback?.Invoke();
        if (QueryStateError is not null)
        {
            throw QueryStateError;
        }

        return State;
    }

    public int CloneExistsCalls { get; private set; }

    public int HasOwnedCloneCalls { get; private set; }

    public int HasCloneReceiptCalls { get; private set; }

    public bool CloneExists()
    {
        CloneExistsCalls++;
        if (CloneExistsError is not null)
        {
            throw CloneExistsError;
        }

        return CloneExistsValue;
    }

    public bool HasOwnedClone()
    {
        HasOwnedCloneCalls++;
        if (HasOwnedCloneError is not null)
        {
            throw HasOwnedCloneError;
        }

        return HasOwnedCloneValue;
    }

    public bool HasCloneReceipt()
    {
        HasCloneReceiptCalls++;
        return HasCloneReceiptHandler?.Invoke() ?? HasCloneReceiptValue ?? HasOwnedCloneValue;
    }

    public void Start()
    {
        Operations.Add("start");
        StartCallback?.Invoke();
        if (StartError is not null)
        {
            throw StartError;
        }
    }

    public void Stop()
    {
        Operations.Add("stop");
        StopCallback?.Invoke();
        if (StopError is not null)
        {
            throw StopError;
        }
    }

    public void Delete()
    {
        Operations.Add("delete");
        DeleteCallback?.Invoke();
        if (DeleteError is not null)
        {
            throw DeleteError;
        }
    }

    public ProcessResult Execute(ExecCommand command)
    {
        Operations.Add("exec");
        Executes.Add(command);
        return ExecuteHandler(command);
    }

    public List<ExecCommand> RootExecutes { get; } = [];

    public Func<ExecCommand, ProcessResult> RootHandler { get; set; } =
        _ => new ProcessResult(0, [], []);

    public ProcessResult ExecuteAsRoot(ExecCommand command)
    {
        Operations.Add("exec-root");
        RootExecutes.Add(command);
        return RootHandler(command);
    }

    public void CopyIn(string hostDirectory, string guestDirectory, IReadOnlyList<string> excludes)
    {
        Operations.Add("copy-in");
        CopyIns.Add(hostDirectory + "->" + guestDirectory);
        if (CopyInError is not null)
        {
            throw CopyInError;
        }
    }

    public void CopyOut(string guestDirectory, string hostDirectory, string approvedRoot)
    {
        Operations.Add("copy-out");
        CopyOuts.Add(guestDirectory + "->" + hostDirectory);
        CopyOutRoots.Add(approvedRoot);
        if (CopyOutError is not null)
        {
            throw CopyOutError;
        }
    }

    public bool PathExists(string guestPath)
    {
        Operations.Add("path-exists");
        if (PathExistsError is not null)
        {
            throw PathExistsError;
        }

        return PathExistsHandler();
    }
}

internal sealed class TestAuditedVmDriver(
    IVmDriver inner,
    IAuditLog audit,
    string runId,
    string vmName) : IVmDriver
{
    public void Check() => Record("check", "tart-ui --help", inner.Check);

    public void VerifyIsolation() =>
        Record("isolation", "tart-ui status", inner.VerifyIsolation);

    public VmPowerState QueryState() => inner.QueryState();

    public bool CloneExists() => inner.CloneExists();

    public bool HasOwnedClone() => inner.HasOwnedClone();

    public bool HasCloneReceipt() => inner.HasCloneReceipt();

    public void Start() => Record("start", $"tart-ui new {vmName}", inner.Start, dispatchedOperation: true);

    public void Stop() => Record("stop", $"tart-ui stop {vmName}", inner.Stop);

    public void Delete() => Record("delete", $"tart-ui delete {vmName}", inner.Delete, dispatchedOperation: true);

    public ProcessResult Execute(ExecCommand command)
    {
        audit.Append(Record("intent", "exec", string.Join(' ', command.Arguments), null, null));
        ProcessResult result = inner.Execute(command);
        audit.Append(Record("result", "exec", string.Join(' ', command.Arguments), result.ExitCode, result.StdOut));
        return result;
    }

    public ProcessResult ExecuteAsRoot(ExecCommand command)
    {
        audit.Append(Record("intent", "exec-root", string.Join(' ', command.Arguments), null, null));
        ProcessResult result = inner.ExecuteAsRoot(command);
        audit.Append(Record("result", "exec-root", string.Join(' ', command.Arguments), result.ExitCode, result.StdOut));
        return result;
    }

    public void CopyIn(string hostDirectory, string guestDirectory, IReadOnlyList<string> excludes) =>
        Record("copy-in", $"{hostDirectory} -> {guestDirectory}", () => inner.CopyIn(hostDirectory, guestDirectory, excludes));

    public void CopyOut(string guestDirectory, string hostDirectory, string approvedRoot) =>
        Record("copy-out", $"{guestDirectory} -> {hostDirectory}", () => inner.CopyOut(guestDirectory, hostDirectory, approvedRoot));

    public bool PathExists(string guestPath)
    {
        audit.Append(Record("intent", "path-exists", guestPath, null, null));
        var exists = inner.PathExists(guestPath);
        audit.Append(Record("result", "path-exists", guestPath, exists ? 0 : 1, null));
        return exists;
    }

    private void Record(string action, string command, Action operation, bool dispatchedOperation = false)
    {
        audit.Append(Record("intent", action, command, null, null));
        operation();
        try
        {
            audit.Append(Record("result", action, command, 0, null));
        }
        catch (AuditFailedException error) when (dispatchedOperation)
        {
            throw new AuditFailedException(error.Message, dispatched: true);
        }
    }

    private AuditRecord Record(
        string phase,
        string action,
        string command,
        int? exitCode,
        string? output) =>
        new(
            "2026-01-01T12:00:00.0000000Z",
            runId,
            vmName,
            phase,
            action,
            command,
            exitCode,
            null,
            output,
            null);
}

internal sealed class FakeAuditLog : IAuditLog
{
    public List<AuditRecord> Records { get; } = [];

    public Exception? AppendError { get; set; }

    public int FailAfter { get; set; } = -1;

    public bool FailOnce { get; set; }

    public void Append(AuditRecord record)
    {
        if (AppendError is not null && (FailAfter < 0 || Records.Count >= FailAfter))
        {
            Exception error = AppendError;
            if (FailOnce)
            {
                AppendError = null;
            }

            throw error;
        }

        Records.Add(record);
    }
}

internal sealed class FakeChannelFacts : IChannelFacts
{
    public SocketInfo Info { get; set; } = new(true, true, 0);

    public int? Uid { get; set; } = 501;

    public bool Writable { get; set; }

    public SocketInfo Lstat(string path) => Info;

    public int? CurrentUid() => Uid;

    public bool CanWrite(string path) => Writable;
}

internal sealed class FakeChannelClient : IChannelClient
{
    public Func<string, string, string?> Handler { get; set; } = (_, _) => "{}";

    public string? ReadChannel(string path, string nonce) => Handler(path, nonce);
}

internal sealed class FakeGuestHostProbe : IGuestHostProbe
{
    public string SystemName { get; set; } = "Linux";

    public string? MacVirtualization { get; set; } = "hypervisor";

    public Func<string, string?> FileReader { get; set; } = _ => null;

    public string? ReadMacVirtualization() => MacVirtualization;

    public string? ReadTextFile(string path) => FileReader(path);
}

internal sealed class FakePathResolver : IPathResolver
{
    public Dictionary<string, string> Map { get; } = [with(StringComparer.Ordinal)];

    public string Canonical(string path) => Map.TryGetValue(path, out var value) ? value : path;
}

internal sealed class FakeHostGuard : IHostGuard
{
    public GuardResult Result { get; set; } = new(0, null, null);

    public string? Surface { get; private set; }

    public GuardResult Verify(string surface)
    {
        Surface = surface;
        return Result;
    }
}

internal static class TestOutput
{
    public static (StringWriter Output, StringWriter Error) Writers() => (new StringWriter(), new StringWriter());

    public static string ReadAll(byte[] bytes) => Encoding.UTF8.GetString(bytes);
}

internal sealed class FakeRunLock : IRunLock
{
    private readonly object _gate = new();
    private readonly HashSet<string> _activeRunIds = [with(StringComparer.Ordinal)];
    private readonly HashSet<string> _records = [with(StringComparer.Ordinal)];
    private bool _powerGateHeld;

    public bool FailAcquire { get; set; }

    public bool FailInspect { get; set; }

    public bool FailAcquireStale { get; set; }

    public bool FailClear { get; set; }

    public bool FailHasOtherActive { get; set; }

    public bool OtherActiveRuns { get; set; }

    public bool FailPowerGate { get; set; }

    public int Acquired { get; private set; }

    public int Released { get; private set; }

    public int Cleared { get; private set; }

    public int PowerGateAcquired { get; private set; }

    public int PowerGateReleased { get; private set; }

    public bool PowerGateHeld
    {
        get
        {
            lock (_gate)
            {
                return _powerGateHeld;
            }
        }
    }

    public bool? HasOtherActiveCheckedWhileGateHeld { get; private set; }

    public List<string> VmIds { get; } = [];

    public List<string> InspectVmIds { get; } = [];

    public List<string> AcquiredRunIds { get; } = [];

    public Dictionary<string, string> AcquiredGuestRoots { get; } = [with(StringComparer.Ordinal)];

    public Dictionary<string, string?> GuestRoots { get; } = [with(StringComparer.Ordinal)];

    public List<string> ClearedRunIds { get; } = [];

    public List<string> PowerGateVmIds { get; } = [];

    public List<RunCandidate> StaleAcquired { get; } = [];

    public List<RunCandidate> Candidates { get; } = [];

    public HashSet<string> UnacquirableRunIds { get; } = [with(StringComparer.Ordinal)];

    public IRunLease Acquire(string vmId, string runId, string guestRoot)
    {
        lock (_gate)
        {
            VmIds.Add(vmId);
            if (FailAcquire)
            {
                throw new RunLockUnavailableException("cannot create a run ownership record");
            }

            Acquired++;
            AcquiredRunIds.Add(runId);
            AcquiredGuestRoots[runId] = guestRoot;
            GuestRoots[runId] = guestRoot;
            _activeRunIds.Add(runId);
            _records.Add(runId);
            return new Lease(this, vmId, runId);
        }
    }

    public IReadOnlyList<RunCandidate> Inspect(string vmId)
    {
        lock (_gate)
        {
            InspectVmIds.Add(vmId);
            if (FailInspect)
            {
                throw new RunLockUnavailableException("cannot inspect the run ownership records");
            }

            var candidates = new List<RunCandidate>(Candidates);
            foreach (var active in _activeRunIds.OrderBy(id => id, StringComparer.Ordinal))
            {
                if (!candidates.Exists(candidate => candidate.RunId == active && candidate.Active))
                {
                    candidates.Add(new RunCandidate(active, Active: true));
                }
            }

            foreach (var record in _records.OrderBy(id => id, StringComparer.Ordinal))
            {
                if (!candidates.Exists(candidate => candidate.RunId == record))
                {
                    candidates.Add(new RunCandidate(record, Active: false));
                }
            }

            return candidates;
        }
    }

    public IRunLease? AcquireStale(string vmId, RunCandidate candidate)
    {
        lock (_gate)
        {
            if (FailAcquireStale)
            {
                throw new RunLockUnavailableException("cannot acquire the stale run ownership record");
            }

            if (UnacquirableRunIds.Contains(candidate.RunId))
            {
                return null;
            }

            StaleAcquired.Add(candidate);
            Candidates.Remove(candidate);
            _records.Add(candidate.RunId);
            _activeRunIds.Add(candidate.RunId);
            return new Lease(this, vmId, candidate.RunId);
        }
    }

    public bool HasOtherActiveRuns(string vmId, string runId)
    {
        lock (_gate)
        {
            if (FailHasOtherActive)
            {
                throw new RunLockUnavailableException("cannot inspect the run ownership records");
            }

            HasOtherActiveCheckedWhileGateHeld = _powerGateHeld;
            return OtherActiveRuns
                || _activeRunIds.Any(active => !string.Equals(active, runId, StringComparison.Ordinal))
                || Candidates.Exists(candidate => candidate.Active
                    && !string.Equals(candidate.RunId, runId, StringComparison.Ordinal));
        }
    }

    public IPowerGateLease AcquirePowerGate(string vmId)
    {
        lock (_gate)
        {
            PowerGateVmIds.Add(vmId);
            if (FailPowerGate)
            {
                throw new RunLockUnavailableException("cannot acquire the VM power gate");
            }

            if (_powerGateHeld)
            {
                throw new RunLockUnavailableException("the VM power gate is already held");
            }

            _powerGateHeld = true;
            PowerGateAcquired++;
            return new PowerGateLease(this, vmId);
        }
    }

    public bool HasActiveRun(string runId)
    {
        lock (_gate)
        {
            return _activeRunIds.Contains(runId);
        }
    }

    public bool HasRecord(string runId)
    {
        lock (_gate)
        {
            return _records.Contains(runId)
                || Candidates.Exists(candidate => string.Equals(candidate.RunId, runId, StringComparison.Ordinal));
        }
    }

    private sealed class Lease(FakeRunLock owner, string vmId, string runId) : IRunLease
    {
        private bool _cleared;

        public string VmId { get; } = vmId;

        public string RunId { get; } = runId;

        public string? ReadGuestRoot()
        {
            lock (owner._gate)
            {
                if (_cleared)
                {
                    return null;
                }

                return owner.GuestRoots.TryGetValue(RunId, out var guestRoot)
                    ? guestRoot
                    : null;
            }
        }

        public void Clear()
        {
            lock (owner._gate)
            {
                if (_cleared)
                {
                    return;
                }

                if (owner.FailClear)
                {
                    throw new RunLockUnavailableException("cannot clear the run ownership record");
                }

                owner.Cleared++;
                owner.ClearedRunIds.Add(RunId);
                owner._activeRunIds.Remove(RunId);
                owner._records.Remove(RunId);
                owner.GuestRoots.Remove(RunId);
                _cleared = true;
            }
        }

        public void Dispose()
        {
            lock (owner._gate)
            {
                owner.Released++;
                owner._activeRunIds.Remove(RunId);
            }
        }
    }

    private sealed class PowerGateLease(FakeRunLock owner, string vmId) : IPowerGateLease
    {
        private bool _disposed;

        public string VmId { get; } = vmId;

        public void Dispose()
        {
            lock (owner._gate)
            {
                if (_disposed)
                {
                    return;
                }

                owner._powerGateHeld = false;
                owner.PowerGateReleased++;
                _disposed = true;
            }
        }
    }
}
