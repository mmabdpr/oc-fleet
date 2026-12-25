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
/// per-VM directory is reported as a stale candidate; the old VM-global lock file is ignored.
/// </summary>
internal sealed class FileRunLock(string directory, LockPlatform? platform = null) : IRunLock
{
    private readonly LockPlatform _platform =
        platform ?? Detect(OperatingSystem.IsWindows(), OperatingSystem.IsMacOS());

    public static string DefaultDirectory(string localAppData, string tempPath) =>
        Path.Combine(localAppData.Length > 0 ? localAppData : tempPath, "oc-fleet", "vm-locks");

    public static LockPlatform Detect(bool windows, bool macOS) =>
        windows ? LockPlatform.Windows : macOS ? LockPlatform.MacOS : LockPlatform.Linux;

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

    public IRunLease Acquire(string vmId, string runId)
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

        FileStream stream;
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

        return new Lease(stream, path, vmId, runId);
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
            using var probe = RunLockFiles.OpenExistingExclusive(marker);
            using var reader = new StreamReader(probe);
            candidates.Add(new RunCandidate(reader.ReadToEnd(), Legacy: true, Active: false));
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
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
        FileStream stream;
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

        return new Lease(stream, path, vmId, candidate.RunId);
    }

    public bool HasOtherActiveRuns(string vmId, string runId)
    {
        foreach (var candidate in Inspect(vmId))
        {
            if (candidate.Active && !string.Equals(candidate.RunId, runId, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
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
            using var probe = RunLockFiles.OpenExistingExclusive(path);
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

    private string MarkerPath(string vmId) => Path.Combine(directory, $"vm-{Sanitize(vmId)}.unsafe");

    private static string Sanitize(string vmId) =>
        new([.. vmId.Select(character => char.IsAsciiLetterOrDigit(character) || character == '-' ? character : '_')]);

    private static bool IsSafeRunId(string runId) =>
        runId.Length > 0 && runId.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-');

    private static RunLockUnavailableException Unavailable(Exception error) =>
        new($"cannot open the run ownership record for the selected VM because of a storage error: {error.Message}");

    private sealed class Lease(FileStream stream, string path, string vmId, string runId) : IRunLease
    {
        private bool _cleared;

        public string VmId { get; } = vmId;

        public string RunId { get; } = runId;

        public void Clear()
        {
            if (_cleared)
            {
                return;
            }

            stream.Dispose();
            try
            {
                File.Delete(path);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                throw new RunLockUnavailableException(
                    $"cannot clear the run ownership record; later runs may treat it as stale until it is removed: {error.Message}");
            }

            _cleared = true;
        }

        public void Dispose() => stream.Dispose();
    }
}
