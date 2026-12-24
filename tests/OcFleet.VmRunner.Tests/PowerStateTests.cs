namespace OcFleet.VmRunner.Tests;

using ServiceFixture = VmRunnerServiceTests.ServiceFixture;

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

    // Test kind: contract test that an unsupported status is reported with its sanitized text.
    [Fact]
    public void QueryStateNamesTheSanitizedUnsupportedStatus()
    {
        // Arrange
        var (driver, process) = Verified();
        var body = """[{"Status":"resuming\u001b[31m-now"}]""";
        process.RunHandler = _ => new ProcessResult(0, System.Text.Encoding.UTF8.GetBytes(body), []);

        // Act
        var error = Assert.Throws<DriverUnavailableException>(() => driver.QueryState());

        // Assert
        Assert.Contains("unsupported status 'resuming??31m-now'", error.Message, StringComparison.Ordinal);
    }

    // Test kind: contract test that an overlong unsupported status is truncated.
    [Fact]
    public void QueryStateTruncatesOverlongUnsupportedStatus()
    {
        // Arrange
        var (driver, process) = Verified();
        var body = $$"""[{"Status":"{{new string('x', 100)}}"}]""";
        process.RunHandler = _ => new ProcessResult(0, System.Text.Encoding.UTF8.GetBytes(body), []);

        // Act
        var error = Assert.Throws<DriverUnavailableException>(() => driver.QueryState());

        // Assert
        Assert.Contains($"unsupported status '{new string('x', 40)}'", error.Message, StringComparison.Ordinal);
    }

    // Test kind: contract test that malformed output is distinguished from an unsupported status.
    [Fact]
    public void QueryStateReportsMalformedOutputDistinctly()
    {
        // Arrange
        var (driver, process) = Verified();
        process.RunHandler = _ => new ProcessResult(0, System.Text.Encoding.UTF8.GetBytes("not json"), []);

        // Act
        var error = Assert.Throws<DriverUnavailableException>(() => driver.QueryState());

        // Assert
        Assert.Contains("output is malformed", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("unsupported status", error.Message, StringComparison.Ordinal);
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
    public void FileRunLockRejectsSecondHolderForTheSameVm()
    {
        // Arrange
        using var state = new TestWorkspace();
        var gate = new FileRunLock(state.Root);
        using var first = gate.Acquire(SelectedId);

        // Act
        var error = Assert.Throws<RunLockHeldException>(() => gate.Acquire(SelectedId));

        // Assert
        Assert.Contains("holds the run lock", error.Message, StringComparison.Ordinal);
    }

    // Test kind: true external-boundary test that a released lock can be taken again.
    [Fact]
    public void FileRunLockCanBeReacquiredAfterRelease()
    {
        // Arrange
        using var state = new TestWorkspace();
        var gate = new FileRunLock(state.Root);
        gate.Acquire(SelectedId).Dispose();

        // Act
        var second = gate.Acquire(SelectedId);

        // Assert
        using (second)
        {
            Assert.NotNull(second);
        }
    }

    // Test kind: collaboration test that two runners with distinct policy roots share one VM lock.
    [Fact]
    public void SecondRunnerWithAnotherPolicyRootFailsBeforeAnyDriverCallWhileTheFirstHoldsTheLock()
    {
        // Arrange
        using var locks = new TestWorkspace();
        var gate = new FileRunLock(locks.Root);
        var first = new ServiceFixture { Root = "/checkout-a", Lock = gate };
        var second = new ServiceFixture { Root = "/checkout-b", Lock = gate };
        Exception? contention = null;
        first.Driver.State = VmPowerState.Running;
        var inner = first.Driver.ExecuteHandler;
        first.Driver.ExecuteHandler = command =>
        {
            if (contention is null)
            {
                contention = Record.Exception(() => second.Build().Run(second.Request(skipSetup: true)));
            }

            return inner(command);
        };
        using var workspace = new TestWorkspace();
        var request = first.Request(skipSetup: true) with { Workspace = workspace.Root };

        // Act
        var exit = first.Build().Run(request);

        // Assert
        Assert.Equal(0, exit);
        Assert.IsType<RunLockHeldException>(contention);
        Assert.Empty(second.Driver.Operations);
        Assert.Empty(second.Driver.Executes);
        Assert.Empty(second.SeenPolicies);
    }

    // Test kind: true external-boundary test that different VMs do not contend.
    [Fact]
    public void FileRunLockAllowsDifferentVmsConcurrently()
    {
        // Arrange
        using var state = new TestWorkspace();
        var gate = new FileRunLock(state.Root);
        using var first = gate.Acquire(SelectedId);

        // Act
        var second = gate.Acquire("99999999-2222-3333-4444-555555555555");

        // Assert
        using (second)
        {
            Assert.NotNull(second);
        }
    }

    // Test kind: true external-boundary test that a storage failure is not reported as contention.
    [Fact]
    public void FileRunLockReportsStorageErrorsDistinctlyFromContention()
    {
        // Arrange
        using var state = new TestWorkspace();
        var blocker = state.PathFor("blocker");
        File.WriteAllText(blocker, "not a directory");
        var gate = new FileRunLock(blocker);

        // Act
        var error = Assert.Throws<RunLockUnavailableException>(() => gate.Acquire(SelectedId));

        // Assert
        Assert.Contains("storage error", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("holds the run lock", error.Message, StringComparison.Ordinal);
        Assert.Equal("run_lock_unavailable", error.Code);
    }

    // Test kind: state-based unit test for the operating system codes treated as contention.
    [Theory]
    [InlineData(unchecked((int)0x80070020), true)]
    [InlineData(unchecked((int)0x80070021), true)]
    [InlineData(11, true)]
    [InlineData(35, true)]
    [InlineData(unchecked((int)0x80070005), false)]
    [InlineData(2, false)]
    public void IsContentionRecognizesOnlySharingAndWouldBlockCodes(int hresult, bool expected)
    {
        // Arrange
        var error = new IOException("probe", hresult);

        // Act
        var contention = FileRunLock.IsContention(error);

        // Assert
        Assert.Equal(expected, contention);
    }

    // Test kind: state-based unit test for lock-file name sanitizing.
    [Fact]
    public void FileRunLockNeutralizesPathCharactersInTheVmId()
    {
        // Arrange
        using var state = new TestWorkspace();
        var gate = new FileRunLock(state.Root);

        // Act
        using var lease = gate.Acquire("../evil/id");

        // Assert
        Assert.Equal(["vm-___evil_id.lock"], Directory.GetFiles(state.Root).Select(Path.GetFileName));
    }

    // Test kind: state-based unit test for the default lock directory choice.
    [Theory]
    [InlineData("/data", "/tmp", "/data")]
    [InlineData("", "/tmp", "/tmp")]
    public void DefaultDirectoryPrefersUserStateThenTemp(string localAppData, string temp, string expectedBase)
    {
        // Arrange
        // Act
        var directory = FileRunLock.DefaultDirectory(localAppData, temp);

        // Assert
        Assert.Equal(Path.Combine(expectedBase, "oc-fleet", "vm-locks"), directory);
    }

    private static (ParallelsDriver Driver, FakeProcessPort Process) Verified() =>
        ProcessParallelsTests.CreateVerifiedDriver();
}
