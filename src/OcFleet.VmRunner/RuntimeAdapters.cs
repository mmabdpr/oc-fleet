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

/// <summary>
/// Host-local run lock keyed by the selected VM identity, so two checkouts that allowlist the
/// same VM can never use it at the same time. The lock files live outside any project root.
/// </summary>
internal sealed class FileRunLock(string directory) : IRunLock
{
    public static string DefaultDirectory(string localAppData, string tempPath) =>
        Path.Combine(localAppData.Length > 0 ? localAppData : tempPath, "oc-fleet", "vm-locks");

    public IDisposable Acquire(string vmId)
    {
        var name = new string([.. vmId.Select(character => char.IsAsciiLetterOrDigit(character) || character == '-' ? character : '_')]);
        var path = Path.Combine(directory, $"vm-{name}.lock");
        try
        {
            Directory.CreateDirectory(directory);
            return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException error) when (IsContention(error))
        {
            throw new RunLockHeldException(
                "another VM run holds the run lock for the selected VM; wait for it to finish and retry");
        }
        catch (IOException error)
        {
            throw new RunLockUnavailableException(
                $"cannot open the run lock for the selected VM because of a storage error: {error.Message}");
        }
    }

    /// <summary>
    /// True for the operating system codes that mean another holder owns the lock: a sharing or
    /// lock violation on Windows, or a would-block result from an advisory lock on Unix.
    /// </summary>
    internal static bool IsContention(IOException error) =>
        (error.HResult & 0xFFFF) is 32 or 33 or 11 or 35;
}
