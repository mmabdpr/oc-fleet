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

        var process = new SystemProcessPort();
        var root = new MainRootLocator(process).Find(Environment.CurrentDirectory);
        var policy = new PolicyGuard(new FileVmPolicyStore()).Require(root);
        var driver = new ParallelsDriver(policy, process);

        // Act
        driver.Check();
        driver.VerifyIsolation();
        var result = driver.Execute(new ExecCommand(["true"], string.Empty));

        // Assert
        Assert.True(result.Succeeded);
    }
}
