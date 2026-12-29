namespace OcFleet.VmRunner.Tests;

/// <summary>
/// True external-boundary integration is opt-in and limited to the single
/// selected assigned VM from the local policy. It never provisions, clones,
/// deletes, or touches unassigned VMs and runs only when explicitly requested.
/// </summary>
public sealed class SelectedGuestIntegrationTests
{
    // Test kind: true external-boundary integration test (opt-in only).
    [Fact]
    public void SelectedAssignedGuestIsHeadlessAndAcceptsACommandWhenOptedIn()
    {
        // Arrange
        if (Environment.GetEnvironmentVariable("OC_FLEET_VM_INTEGRATION") != "1")
        {
            return;
        }

        string? tartHome = Environment.GetEnvironmentVariable("TART_HOME");
        var environment = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (tartHome is not null)
        {
            environment["TART_HOME"] = tartHome;
        }

        using var locks = new TestWorkspace();
        var process = new SystemProcessPort();
        var application = new CliApplication(
            process,
            new SystemClock(),
            new GuidRunIdSource(),
            new FileVmPolicyStore(),
            new ThreadWaiter(),
            new FileRunLock(locks.Root),
            new GuestGuard(
                new SystemChannelFacts(process),
                new UnixChannelClient(),
                new SystemGuestHostProbe(process),
                new SecureNonceSource(),
                new ProcessPathResolver(process)),
            null,
            Console.Out,
            Console.Error);

        // Act
        var exit = application.Run(
            ["exec", "--", "true"],
            environment,
            Environment.CurrentDirectory);

        // Assert
        Assert.Equal(0, exit);
    }
}
