using System.Collections;

namespace OcFleet.VmRunner;

internal static class Program
{
    public static int Main(string[] args)
    {
        var process = new SystemProcessPort();
        var clock = new SystemClock();
        var runIds = new GuidRunIdSource();
        var nonces = new SecureNonceSource();
        var waiter = new ThreadWaiter();
        var guard = new GuestGuard(
            new SystemChannelFacts(process),
            new UnixChannelClient(),
            new SystemGuestHostProbe(process),
            nonces,
            new ProcessPathResolver(process));
        var environment = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            environment[(string)entry.Key] = entry.Value as string;
        }

        var application = new CliApplication(
            process,
            clock,
            runIds,
            new FileVmPolicyStore(),
            waiter,
            new FileRunLock(FileRunLock.DefaultDirectory(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                Path.GetTempPath())),
            guard,
            null,
            Console.Out,
            Console.Error);
        return application.Run(args, environment, Directory.GetCurrentDirectory());
    }
}
