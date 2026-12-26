using System.Globalization;
using System.Security.Cryptography;

namespace OcFleet.VmRunner;

internal sealed class SystemClock : IClock
{
    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
}

internal sealed class GuidRunIdSource : IRunIdSource
{
    public string Next() => $"{DateTimeOffset.UtcNow:yyyyMMdd'T'HHmmss'Z'}-{Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture)[..12]}";
}

internal sealed class SecureNonceSource : INonceSource
{
    public string NextHex() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
}

internal enum LockPlatform
{
    Windows,
    Linux,
    MacOS,
}

/// <summary>
/// Host-local run ownership registry keyed by the selected VM identity. Each live run creates and
/// exclusively holds its own record under a per-VM directory, so distinct runs coexist on one VM
/// while a held record still marks its run active. A legacy single-run unsafe marker beside the
/// per-VM directory is classified by probing the old VM-global lock file while the marker is held:
/// a held old lock keeps that legacy run active, while an unheld leftover marker is a stale
/// candidate. A short-lived per-VM power gate serializes run start and stop power decisions.
/// </summary>
internal sealed class FileRunLock(
    string directory,
    LockPlatform? platform = null,
    int gateAttempts = 200,
    TimeSpan? gateDelay = null,
    Action<TimeSpan>? gateWait = null,
    Action<string>? deleteRecord = null,
    Action<FileStream, string>? writeGuestRoot = null,
    Func<FileStream, string?>? readGuestRoot = null) : IRunLock
{
    private readonly LockPlatform _platform =
        platform ?? Detect(OperatingSystem.IsWindows(), OperatingSystem.IsMacOS());

    private readonly TimeSpan _gateDelay = gateDelay ?? TimeSpan.FromMilliseconds(50);

    private readonly Action<string> _deleteRecord = deleteRecord ?? RunLockFiles.Delete;

    private readonly Action<FileStream, string> _writeGuestRoot =
        writeGuestRoot ?? RunLockFiles.WriteGuestRoot;

    private readonly Func<FileStream, string?> _readGuestRoot =
        readGuestRoot ?? RunLockFiles.ReadGuestRoot;

    public static string DefaultDirectory(string localAppData, string tempPath) =>
        Path.Combine(localAppData.Length > 0 ? localAppData : tempPath, "oc-fleet", "vm-locks");

    public static LockPlatform Detect(bool windows, bool macOS)
    {
        if (windows)
        {
            return LockPlatform.Windows;
        }

        return macOS ? LockPlatform.MacOS : LockPlatform.Linux;
    }

    /// <summary>
    /// True when the error from opening a record means another holder owns it: a sharing or
    /// lock violation on Windows, or a would-block result from the advisory lock on Unix.
    /// </summary>
    internal static bool IsContention(IOException error, LockPlatform platform) =>
        platform switch
        {
            LockPlatform.Windows => error.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021),
            LockPlatform.MacOS => error.HResult == 35,
            _ => error.HResult == 11,
        };

    /// <summary>True when creating a new record failed because a record with that identity exists.</summary>
    internal static bool IsAlreadyExists(IOException error) =>
        error.HResult is 17 or unchecked((int)0x80070050) or unchecked((int)0x800700B7);

    /// <summary>
    /// True when a failed record deletion is a proven race with another clearer or an already
    /// missing path, as opposed to a permission or real I/O failure.
    /// </summary>
    internal static bool IsClearRace(Exception error, LockPlatform platform) =>
        error is FileNotFoundException or DirectoryNotFoundException
        || (error is IOException io && IsContention(io, platform));

    public IRunLease Acquire(string vmId, string runId, string guestRoot)
    {
        if (!IsSafeRunId(runId))
        {
            throw new RunLockUnavailableException(
                "cannot create a run ownership record because the run identity is not a safe token");
        }

        var vmDirectory = VmDirectory(vmId);
        var path = RecordPath(vmId, runId);
        try
        {
            Directory.CreateDirectory(vmDirectory);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw Unavailable(error);
        }

        FileStream? stream = null;
        try
        {
            try
            {
                stream = RunLockFiles.CreateExclusive(path);
            }
            catch (IOException error) when (IsAlreadyExists(error))
            {
                throw new RunLockHeldException(
                    "a run with this identity already owns a record for the selected VM; use a fresh run identity and retry");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                throw Unavailable(error);
            }

            try
            {
                _writeGuestRoot(stream, guestRoot);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                stream.Dispose();
                stream = null;
                try
                {
                    _deleteRecord(path);
                }
                catch (Exception cleanupError) when (cleanupError is IOException or UnauthorizedAccessException)
                {
                    // The failed write is the error to report; removing the unusable record is best effort.
                }

                throw Unavailable(error);
            }

            Lease lease = new(this, stream, path, vmId, runId);
            stream = null;
            return lease;
        }
        finally
        {
            stream?.Dispose();
        }
    }

    public IReadOnlyList<RunCandidate> Inspect(string vmId)
    {
        var candidates = new List<RunCandidate>();
        foreach (var file in ListRecordFiles(vmId))
        {
            var name = Path.GetFileName(file);
            if (!name.StartsWith("run-", StringComparison.Ordinal) || !name.EndsWith(".lock", StringComparison.Ordinal))
            {
                continue;
            }

            var runId = name["run-".Length..^".lock".Length];
            if (runId.Length == 0)
            {
                continue;
            }

            var active = ClassifyExclusive(file);
            if (active is not null)
            {
                candidates.Add(new RunCandidate(runId, Legacy: false, Active: active.Value));
            }
        }

        var marker = MarkerPath(vmId);
        try
        {
            using FileStream probe = RunLockFiles.OpenExistingExclusive(marker);
            using var reader = new StreamReader(probe);
            var legacyRunId = reader.ReadToEnd();
            var legacyActive = IsLegacyLockHeld(vmId);
            candidates.Add(new RunCandidate(legacyRunId, Legacy: true, Active: legacyActive));
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            // No legacy marker exists for this selected VM.
        }
        catch (IOException error) when (IsContention(error, _platform))
        {
            candidates.Add(new RunCandidate("unknown", Legacy: true, Active: true));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw Unavailable(error);
        }

        return candidates;
    }

    public IRunLease? AcquireStale(string vmId, RunCandidate candidate)
    {
        var path = candidate.Legacy ? MarkerPath(vmId) : RecordPath(vmId, candidate.RunId);
        FileStream? stream = null;
        try
        {
            try
            {
                stream = RunLockFiles.OpenExistingExclusive(path);
            }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
            {
                return null;
            }
            catch (IOException error) when (IsContention(error, _platform))
            {
                return null;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                throw Unavailable(error);
            }

            if (candidate.Legacy && IsLegacyLockHeld(vmId))
            {
                stream.Dispose();
                stream = null;
                return null;
            }

            Lease lease = new(this, stream, path, vmId, candidate.RunId);
            stream = null;
            return lease;
        }
        finally
        {
            stream?.Dispose();
        }
    }

    public bool HasOtherActiveRuns(string vmId, string runId)
    {
        foreach (RunCandidate candidate in Inspect(vmId))
        {
            if (candidate.Active
                && (candidate.Legacy || !string.Equals(candidate.RunId, runId, StringComparison.Ordinal)))
            {
                return true;
            }
        }

        return false;
    }

    public IPowerGateLease AcquirePowerGate(string vmId)
    {
        var vmDirectory = VmDirectory(vmId);
        try
        {
            Directory.CreateDirectory(vmDirectory);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw Unavailable(error);
        }

        var path = PowerGatePath(vmId);
        for (var attempt = 0; attempt < gateAttempts; attempt++)
        {
            try
            {
                FileStream stream = RunLockFiles.OpenOrCreateExclusive(path);
                return new PowerGateLease(stream, vmId);
            }
            catch (IOException error) when (IsContention(error, _platform))
            {
                WaitForGate();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                throw Unavailable(error);
            }
        }

        throw new RunLockUnavailableException(
            "timed out waiting for the VM power gate; no power command was issued");
    }

    private void WaitForGate()
    {
        if (gateWait is not null)
        {
            gateWait(_gateDelay);
            return;
        }

        Thread.Sleep(_gateDelay);
    }

    private bool IsLegacyLockHeld(string vmId)
    {
        try
        {
            using FileStream probe = RunLockFiles.OpenExistingExclusive(LegacyLockPath(vmId));
            return false;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
        catch (IOException error) when (IsContention(error, _platform))
        {
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw Unavailable(error);
        }
    }

    private List<string> ListRecordFiles(string vmId)
    {
        try
        {
            return [.. Directory.EnumerateFiles(VmDirectory(vmId)).OrderBy(path => path, StringComparer.Ordinal)];
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return [];
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw Unavailable(error);
        }
    }

    private bool? ClassifyExclusive(string path)
    {
        try
        {
            using FileStream probe = RunLockFiles.OpenExistingExclusive(path);
            return false;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (IOException error) when (IsContention(error, _platform))
        {
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw Unavailable(error);
        }
    }

    private string VmDirectory(string vmId) => Path.Combine(directory, $"vm-{Sanitize(vmId)}");

    private string RecordPath(string vmId, string runId) =>
        Path.Combine(VmDirectory(vmId), $"run-{runId}.lock");

    private string PowerGatePath(string vmId) => Path.Combine(VmDirectory(vmId), "power.lock");

    private string MarkerPath(string vmId) => Path.Combine(directory, $"vm-{Sanitize(vmId)}.unsafe");

    private string LegacyLockPath(string vmId) => Path.Combine(directory, $"vm-{Sanitize(vmId)}.lock");

    private static string Sanitize(string vmId) =>
        new([.. vmId.Select(character => char.IsAsciiLetterOrDigit(character) || character == '-' ? character : '_')]);

    private static bool IsSafeRunId(string runId) =>
        runId.Length > 0 && runId.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-');

    private static RunLockUnavailableException Unavailable(Exception error) =>
        new($"cannot open the run ownership record for the selected VM because of a storage error: {error.Message}");

    private sealed class Lease(FileRunLock owner, FileStream stream, string path, string vmId, string runId) : IRunLease
    {
        private bool _cleared;

        public string VmId { get; } = vmId;

        public string RunId { get; } = runId;

        public string? ReadGuestRoot()
        {
            if (_cleared)
            {
                return null;
            }

            try
            {
                return owner._readGuestRoot(stream);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ObjectDisposedException)
            {
                return null;
            }
        }

        public void Clear()
        {
            if (_cleared)
            {
                return;
            }

            stream.Dispose();
            try
            {
                owner._deleteRecord(path);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                if (!IsClearRace(error, owner._platform))
                {
                    throw new RunLockUnavailableException(
                        $"cannot clear the run ownership record; later runs may treat it as stale until it is removed: {error.Message}");
                }
            }

            _cleared = true;
        }

        public void Dispose() => stream.Dispose();
    }

    private sealed class PowerGateLease(FileStream stream, string vmId) : IPowerGateLease
    {
        public string VmId { get; } = vmId;

        public void Dispose() => stream.Dispose();
    }
}
