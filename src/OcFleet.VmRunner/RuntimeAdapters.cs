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
