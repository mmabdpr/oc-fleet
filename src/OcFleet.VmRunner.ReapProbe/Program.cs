namespace OcFleet.VmRunner.ReapProbe;

internal static class Program
{
    public static int Main() => Run(
        Console.In,
        Console.Out,
        Environment.GetEnvironmentVariable("OC_REAP_MARKER"),
        Environment.GetEnvironmentVariable("OC_REAP_TEMP"),
        Environment.GetEnvironmentVariable("OC_REAP_GUEST"),
        Environment.GetEnvironmentVariable("OC_REAP_PROC") ?? "/proc");

    internal static int Run(
        TextReader input,
        TextWriter output,
        string? marker,
        string? temp,
        string? guest,
        string procRoot,
        IProcessMetadataAdapter? adapter = null,
        bool? linuxOverride = null,
        Func<bool>? isLinux = null)
    {
        IProcessMetadataAdapter metadata = adapter
            ?? ((linuxOverride ?? ((isLinux ?? OperatingSystem.IsLinux)() || !string.Equals(procRoot, "/proc", StringComparison.Ordinal)))
                ? new LinuxProcMetadata(procRoot)
                : new DarwinProcessMetadata());
        return ProcessOwnershipProbe.Run(input, output, marker, temp, guest, metadata);
    }
}
