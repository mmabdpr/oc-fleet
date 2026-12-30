using System.Security.Cryptography;

namespace OcFleet.VmRunner;

internal sealed record GuestProbeFile(string Name, byte[] Content, string Sha256);

internal sealed class GuestProbePayload(GuestProbeFile dll, GuestProbeFile runtimeConfig)
{
    internal const string ProbeDirectoryName = "reapprobe";
    internal const string DllFileName = "OcFleet.VmRunner.ReapProbe.dll";
    internal const string RuntimeConfigFileName = "OcFleet.VmRunner.ReapProbe.runtimeconfig.json";

    public GuestProbeFile Dll { get; } = dll;

    public GuestProbeFile RuntimeConfig { get; } = runtimeConfig;

    public IReadOnlyList<GuestProbeFile> Files => [Dll, RuntimeConfig];

    public static GuestProbePayload Load() => Load(AppContext.BaseDirectory);

    public static GuestProbePayload Load(string baseDirectory)
    {
        var directory = Path.Combine(baseDirectory, ProbeDirectoryName);
        return new GuestProbePayload(
            ReadFile(directory, DllFileName),
            ReadFile(directory, RuntimeConfigFileName));
    }

    internal static GuestProbeFile CreateFile(string name, byte[] content)
    {
        if (content.Length == 0)
        {
            throw new DriverUnavailableException($"the guest process ownership probe payload '{name}' is empty");
        }

        var hash = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();
        return new GuestProbeFile(name, content, hash);
    }

    internal static GuestProbePayload Create(byte[] dll, byte[] runtimeConfig) =>
        new(
            CreateFile(DllFileName, dll),
            CreateFile(RuntimeConfigFileName, runtimeConfig));

    private static GuestProbeFile ReadFile(string directory, string name)
    {
        var path = Path.Combine(directory, name);
        byte[] content;
        try
        {
            content = File.ReadAllBytes(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new DriverUnavailableException(
                $"cannot load the guest process ownership probe payload '{name}': {error.Message}");
        }

        return CreateFile(name, content);
    }
}
