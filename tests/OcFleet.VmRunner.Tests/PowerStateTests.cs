namespace OcFleet.VmRunner.Tests;

public sealed class PowerStateTests
{
    private const string SelectedId = "11111111-2222-3333-4444-555555555555";

    // Test kind: state-based unit test for the pure status parser.
    [Theory]
    [InlineData("""[{"Status":"running"}]""", "Running")]
    [InlineData("""[{"Status":"stopped"}]""", "Stopped")]
    [InlineData("""[{"Status":"suspended"}]""", "Suspended")]
    [InlineData("""[{"Status":"paused"}]""", "Paused")]
    [InlineData("""[{"Status":"resuming"}]""", "Unknown")]
    [InlineData("""[{"Status":3}]""", "Unknown")]
    [InlineData("""[{"Other":"running"}]""", "Unknown")]
    [InlineData("""["running"]""", "Unknown")]
    [InlineData("""[{"Status":"running"},{"Status":"running"}]""", "Unknown")]
    [InlineData("""{"Status":"running"}""", "Unknown")]
    [InlineData("not json", "Unknown")]
    public void ParseMapsStatusAndFailsClosedOnAnythingElse(string json, string expectedName)
    {
        // Arrange
        // Act
        var state = ParallelsState.Parse(json);

        // Assert
        Assert.Equal(Enum.Parse<VmPowerState>(expectedName), state);
    }

    // Test kind: contract test for the query argv against the process port.
    [Fact]
    public void QueryStateListsOnlyThePinnedIdentityAndReturnsStatus()
    {
        // Arrange
        var (driver, process) = Verified();
        process.RunHandler = _ => new ProcessResult(0, System.Text.Encoding.UTF8.GetBytes("""[{"Status":"running"}]"""), []);

        // Act
        var state = driver.QueryState();

        // Assert
        Assert.Equal(VmPowerState.Running, state);
        Assert.Equal(["list", "--info", "--json", SelectedId], process.Requests[^1].Arguments);
        Assert.Equal("state", process.Requests[^1].AuditAction);
    }

    // Test kind: contract test for fail-closed state queries.
    [Fact]
    public void QueryStateFailsClosedOnUnrecognizedStatus()
    {
        // Arrange
        var (driver, process) = Verified();
        process.RunHandler = _ => new ProcessResult(0, System.Text.Encoding.UTF8.GetBytes("""[{"Status":"weird"}]"""), []);

        // Act
        var error = Assert.Throws<DriverUnavailableException>(() => driver.QueryState());

        // Assert
        Assert.Contains("not recognized", error.Message, StringComparison.Ordinal);
    }

    // Test kind: contract test for the resume argv.
    [Fact]
    public void ResumeTargetsPinnedIdentity()
    {
        // Arrange
        var (driver, process) = Verified();

        // Act
        driver.Resume();

        // Assert
        Assert.Equal(["resume", SelectedId], process.Requests[^1].Arguments);
        Assert.Equal("resume", process.Requests[^1].AuditAction);
    }

    // Test kind: contract test that unverified drivers refuse power queries.
    [Fact]
    public void QueryStateRefusesBeforeIsolationIsVerified()
    {
        // Arrange
        var policy = new VmPolicy("parallels", "selected-vm", SelectedId, ["selected-vm"]);
        var driver = new ParallelsDriver(policy, new FakeProcessPort());

        // Act
        var error = Assert.Throws<DriverUnavailableException>(() => driver.QueryState());

        // Assert
        Assert.Contains("not been verified", error.Message, StringComparison.Ordinal);
    }

    // Test kind: true external-boundary test for the file lock adapter.
    [Fact]
    public void FileRunLockRejectsSecondHolderUntilReleased()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var gate = new FileRunLock();
        var first = gate.Acquire(workspace.Root);

        // Act
        var error = Assert.Throws<RunLockHeldException>(() => gate.Acquire(workspace.Root));
        first.Dispose();
        using var second = gate.Acquire(workspace.Root);

        // Assert
        Assert.Contains("holds the run lock", error.Message, StringComparison.Ordinal);
        Assert.NotNull(second);
    }

    private static (ParallelsDriver Driver, FakeProcessPort Process) Verified() =>
        ProcessParallelsTests.CreateVerifiedDriver();
}
