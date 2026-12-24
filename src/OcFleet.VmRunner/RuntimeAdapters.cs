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
/// Host-local run lock keyed by the selected VM identity, so two checkouts that allowlist the
/// same VM can never use it at the same time. The lock files live outside any project root. An
/// in-use marker beside the lock file is persisted before the guest agent launches and removed
/// only after its exit is verified, so a crash or failure keeps later runs out.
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
    /// True when the error from opening the lock file means another holder owns it: a sharing or
    /// lock violation on Windows, or a would-block result from the advisory lock on Unix.
    /// </summary>
    internal static bool IsContention(IOException error, LockPlatform platform) =>
        platform switch
        {
            LockPlatform.Windows => error.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021),
            LockPlatform.MacOS => error.HResult == 35,
            _ => error.HResult == 11,
        };

    public IRunLease Acquire(string vmId) => Open(vmId, refuseWhenInUse: true);

    public IRunLease Recover(string vmId) => Open(vmId, refuseWhenInUse: false);

    private Lease Open(string vmId, bool refuseWhenInUse)
    {
        var name = new string([.. vmId.Select(character => char.IsAsciiLetterOrDigit(character) || character == '-' ? character : '_')]);
        var path = Path.Combine(directory, $"vm-{name}.lock");
        var marker = Path.Combine(directory, $"vm-{name}.unsafe");
        try
        {
            Directory.CreateDirectory(directory);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw Unavailable(error);
        }

        FileStream stream;
        try
        {
            stream = RunLockFiles.OpenExclusive(path);
        }
        catch (IOException error) when (IsContention(error, _platform))
        {
            throw new RunLockHeldException(
                "another VM run holds the run lock for the selected VM; wait for it to finish and retry");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw Unavailable(error);
        }

        bool inUse;
        try
        {
            inUse = MarkerPresent(marker);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            stream.Dispose();
            throw Unavailable(error);
        }

        if (inUse && refuseWhenInUse)
        {
            stream.Dispose();
            throw new RunLockUnavailableException(
                $"a previous run could not verify that its guest agent stopped; run the recover command to verify the guest and clear the record ({marker}) once no agent is alive");
        }

        return new Lease(stream, marker);
    }

    /// <summary>
    /// Opens the marker instead of testing for it first, so a concurrent removal reads as absence
    /// while permission and other storage errors propagate and make the VM unavailable.
    /// </summary>
    private static bool MarkerPresent(string marker)
    {
        try
        {
            using var probe = RunLockFiles.OpenMarkerProbe(marker);
            return true;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }

    private static RunLockUnavailableException Unavailable(Exception error) =>
        new($"cannot open the run lock for the selected VM because of a storage error: {error.Message}");

    private sealed class Lease(FileStream stream, string marker) : IRunLease
    {
        public void MarkAgentInUse(string reason)
        {
            try
            {
                File.WriteAllText(marker, reason);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                throw new RunLockUnavailableException(
                    $"cannot record that the guest agent is in use, so it will not be launched: {error.Message}");
            }
        }

        public string? AgentInUseReason
        {
            get
            {
                try
                {
                    return File.ReadAllText(marker);
                }
                catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
                {
                    return null;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    throw Unavailable(error);
                }
            }
        }

        public void ClearAgentInUse()
        {
            try
            {
                File.Delete(marker);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                throw new RunLockUnavailableException(
                    $"cannot clear the guest agent in-use record; later runs stay blocked until it is removed: {error.Message}");
            }
        }

        public void Dispose() => stream.Dispose();
    }
}
