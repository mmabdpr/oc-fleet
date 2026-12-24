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

internal sealed class FileRunLock : IRunLock
{
    public const string RelativePath = ".fleet/vm-run.lock";

    public IDisposable Acquire(string root)
    {
        var path = Path.Combine(root, RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException error)
        {
            throw new RunLockHeldException(
                $"another VM run holds the run lock ({RelativePath}); wait for it to finish and retry: {error.Message}");
        }
    }
}
